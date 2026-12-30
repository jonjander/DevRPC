using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DevRpc.Cli;
using DevRpc.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace DevRpc.IntegrationTests;

/// <summary>Requirements K1–K5 from the first consuming app: file download (K1), console stdin (K2), real file sizes (K3),
/// relative "command" (K4) and tunnels (K5).</summary>
[Collection("stack")]
public class RequirementTests(Stack stack, ITestOutputHelper output)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private Task WaitForApp() => Stack.WaitUntil(async () =>
        (await stack.Client.TargetsAsync(default)).Any(t => t.Name == Stack.TargetName && t.App?.Connected == true && t.Host?.Connected == true), 60, "app/host not connected");

    private async Task<LogEntry> WaitForEntry(Func<LogEntry, bool> match, long after, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var cursor = after;
        while (DateTime.UtcNow < deadline)
        {
            var r = await stack.Client.LogsAsync(new LogQueryArgs { Target = Stack.TargetName, After = cursor, Limit = 500, WaitSeconds = 2 }, Ct);
            cursor = r.Next;
            var hit = r.Entries.FirstOrDefault(match);
            if (hit != null) return hit;
        }
        Assert.Fail("No log entry: " + what + "\nHOST:\n" + stack.Host.Output);
        return null!;
    }

    [Fact]
    public async Task K1_K3_binary_file_that_is_being_written_is_pulled_to_disk_and_listed_with_its_real_size()
    {
        await WaitForApp();
        var dir = Path.Combine(stack.AppDir, "logs", "raw");
        Directory.CreateDirectory(dir);
        var data = RandomNumberGenerator.GetBytes(9 * 1024 * 1024 + 123); // several 4 MB chunks
        await using var writer = new FileStream(Path.Combine(dir, "rec1.sxraw"), FileMode.Create, FileAccess.Write, FileShare.Read);
        writer.Write(data);
        writer.Flush();

        // K3: the size of a file that is still open for writing.
        var list = await stack.Ops.ListFilesAsync(null, "logs/raw", null, false, Ct);
        output.WriteLine(list);
        Assert.Contains($"{data.Length} B", list);

        // K1: straight to a local file; only path, size and SHA-256 come back.
        var files = new AgentOpsFiles(stack.Client, stack.Ops);
        var localDir = Path.Combine(stack.WorkDir, "pulled");
        Directory.CreateDirectory(localDir);
        var result = await files.PullAsync(null, "logs/raw/rec1.sxraw", localDir, Ct);
        output.WriteLine(result);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(localDir, "rec1.sxraw")));
        Assert.Contains(Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), result);
        Assert.True(result.Length < 1000);

        // Pattern → one zip.
        await File.WriteAllBytesAsync(Path.Combine(dir, "rec2.sxraw"), new byte[] { 1, 2, 3 });
        var zipPath = Path.Combine(localDir, "raw.zip");
        output.WriteLine(await files.PullAsync(null, "logs/raw/*.sxraw", zipPath, Ct));
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            Assert.Equal(new[] { "rec1.sxraw", "rec2.sxraw" }, zip.Entries.Select(e => e.FullName).OrderBy(n => n).ToArray());
            await using var entry = zip.GetEntry("rec1.sxraw")!.Open();
            using var ms = new MemoryStream();
            await entry.CopyToAsync(ms);
            Assert.Equal(data, ms.ToArray());
        }

        // A whole directory → zip named after it.
        output.WriteLine(await files.PullAsync(null, "logs/raw", localDir + Path.DirectorySeparatorChar, Ct));
        Assert.True(File.Exists(Path.Combine(localDir, "raw.zip")));

        var missing = await Assert.ThrowsAsync<CcException>(() => files.PullAsync(null, "logs/raw/nope.bin", localDir, Ct));
        Assert.Contains("does not exist", missing.Message);
    }

    [Fact]
    public async Task K2_operator_lines_reach_the_app_and_the_timeline()
    {
        await WaitForApp();
        var cursor = (await stack.Client.InfoAsync(Ct)).LatestSeq;
        const string note = "vrider ett varv medurs nu åäö";
        stack.Host.WriteLine(note);

        var op = await WaitForEntry(e => e.Type == EntryTypes.Operator && e.Message == note, cursor, "operator entry");
        Assert.Equal("host", op.Origin);
        // The app received the line on stdin (as UTF-8) and logged it.
        await WaitForEntry(e => e.Message.Contains("Operator note: " + note), cursor, "the app's own note");
    }

    [Fact]
    public async Task K5_tunnel_reaches_a_tcp_service_seen_from_the_target()
    {
        await WaitForApp();
        // A "device" service on the target's network (here: the same machine).
        var device = new TcpListener(IPAddress.Loopback, 0);
        device.Start();
        var devicePort = ((IPEndPoint)device.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await device.AcceptTcpClientAsync(); } catch { return; }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var buffer = new byte[4096];
                        int n;
                        while ((n = await s.ReadAsync(buffer)) > 0) await s.WriteAsync(buffer.AsMemory(0, n));
                    }
                });
            }
        });

        using var tunnels = new TunnelManager(stack.Client);
        var t = tunnels.Open(Stack.TargetName, "127.0.0.1", devicePort, 0);
        for (int round = 0; round < 2; round++)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, t.LocalPort);
            var stream = client.GetStream();
            var message = Encoding.UTF8.GetBytes($"ping {round} åäö");
            await stream.WriteAsync(message);
            var echo = new byte[message.Length];
            var read = 0;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (read < echo.Length) read += await stream.ReadAsync(echo.AsMemory(read), cts.Token);
            Assert.Equal(message, echo);
        }
        output.WriteLine(tunnels.Describe());

        // Nothing listens there: the local connection is closed and the reason is reported.
        var closedPort = devicePort;
        device.Stop();
        var bad = tunnels.Open(Stack.TargetName, "127.0.0.1", closedPort, 0);
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, bad.LocalPort);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var n = await client.GetStream().ReadAsync(new byte[16], cts.Token);
            Assert.Equal(0, n);
        }
        await Stack.WaitUntil(() => Task.FromResult(bad.LastError != null), 10, "no tunnel error recorded");
        output.WriteLine(bad.LastError);
        Assert.Contains("cannot connect", bad.LastError);
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using DevRpc.Cli;
using Xunit;

namespace DevRpc.IntegrationTests;

/// <summary>Starts the whole DevRpc stack once for all end-to-end tests.</summary>
public sealed class Stack : IAsyncLifetime
{
    public const string ApiKey = "e2e-api-key-0123456789abcdef0123456789abcdef-xyz";
    public const string TargetKey = "e2e-target-key-0123456789abcdef0123456789abcdef-q";
    public const string TargetName = "e2e-plant";

    public static readonly string RepoRoot = Meta("RepoRoot");
    public static readonly string Configuration = Meta("Configuration");

    private readonly List<Proc> _procs = new();

    public string WorkDir { get; } = Path.Combine(Path.GetTempPath(), "devrpc-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    public string AppDir => Path.Combine(WorkDir, "app");
    public string FixedDir => Path.Combine(WorkDir, "fixed");
    public int ServerPort { get; private set; }
    public int DevicePort { get; private set; }
    public string Url => $"http://127.0.0.1:{ServerPort}";
    internal CcClient Client { get; private set; } = null!;
    internal AgentOps Ops { get; private set; } = null!;
    public Proc Server => _procs[0];
    public Proc Host => _procs[2];

    private static string Meta(string key) =>
        typeof(Stack).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == key).Value!.TrimEnd('\\', '/');

    public static string Bin(string project, string assembly) =>
        Path.Combine(RepoRoot, project, "bin", Configuration, "net10.0", assembly);

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(WorkDir);
        ServerPort = FreePort();
        DevicePort = FreePort();

        // The "deployed" app: a copy of the (buggy) sample build.
        CopyDir(Path.GetDirectoryName(Bin("samples/SampleDevice", "SampleDevice.dll"))!, AppDir);

        // The fixed build that the agent will deploy as a patch.
        var build = await Proc.RunToEndAsync("dotnet", new[]
        {
            "build", Path.Combine(RepoRoot, "samples", "SampleDevice", "SampleDevice.csproj"), "-c", Configuration, "--no-dependencies", "-nologo", "-v", "q",
            "-p:SampleFixed=true", "-p:IntermediateOutputPath=obj/fixed/", "-o", FixedDir,
        }, RepoRoot, TimeSpan.FromMinutes(3));
        Assert.True(build.ExitCode == 0, "building the fixed sample failed:\n" + build.Output);

        _procs.Add(Proc.Start("server", "dotnet", new[] { Bin("src/DevRpc.Server", "DevRpc.Server.dll"), "--urls", Url }, RepoRoot,
            new() { ["DevRpc__ApiKey"] = ApiKey, ["DevRpc__TargetKey"] = TargetKey, ["ASPNETCORE_ENVIRONMENT"] = "Production" }));
        _procs.Add(Proc.Start("device-z", "dotnet", new[] { Bin("samples/SampleDevice", "SampleDevice.dll"), "--simulator", DevicePort.ToString() }, RepoRoot, new()));

        Client = new CcClient(new ClientConfig { Url = Url, Key = ApiKey });
        Ops = new AgentOps(Client);
        await WaitUntil(async () => { try { await Client.InfoAsync(default); return true; } catch { return false; } }, 30, "server did not start\n" + Server.Output);

        _procs.Add(Proc.Start("host", "dotnet", new[]
        {
            Bin("src/DevRpc.Host", "devrpc-host.dll"), "--url", Url, "--key", TargetKey, "--name", TargetName, "--allow-shell",
            "--data-dir", Path.Combine(WorkDir, "data"), "--stop-timeout", "10", "--stdin", "console", "--", "dotnet", "SampleDevice.dll",
        }, AppDir, new() { ["DEVICE_Z_PORT"] = DevicePort.ToString() }, redirectStdin: true));

        await WaitUntil(async () =>
        {
            var t = (await Client.TargetsAsync(default)).FirstOrDefault(x => x.Name == TargetName);
            return t?.App?.Connected == true && t.Host?.Connected == true;
        }, 60, "target did not connect\nHOST:\n" + Host.Output + "\nSERVER:\n" + Server.Output);
    }

    public async Task DisposeAsync()
    {
        // Stop the host first so it can stop the app gracefully.
        foreach (var p in Enumerable.Reverse(_procs)) await p.StopAsync();
        Client?.Dispose();
        try { Directory.Delete(WorkDir, true); } catch { }
    }

    public static async Task WaitUntil(Func<Task<bool>> condition, int seconds, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(250);
        }
        Assert.Fail("Timed out after " + seconds + " s: " + failure);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static void CopyDir(string from, string to)
    {
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(to, Path.GetRelativePath(from, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, true);
        }
    }
}

[CollectionDefinition("stack")]
public sealed class StackCollection : ICollectionFixture<Stack>;

/// <summary>A child process with captured output.</summary>
public sealed class Proc
{
    private readonly Process _p;
    private readonly StringBuilder _out = new();

    private Proc(Process p) => _p = p;

    public string Output
    {
        get { lock (_out) return _out.ToString(); }
    }

    /// <summary>Types a line into the process (like an operator in its console window).</summary>
    public void WriteLine(string line)
    {
        _p.StandardInput.WriteLine(line);
        _p.StandardInput.Flush();
    }

    public static Proc Start(string name, string file, string[] args, string cwd, Dictionary<string, string> env, bool redirectStdin = false)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardInputEncoding = redirectStdin ? new UTF8Encoding(false) : null,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        var proc = new Proc(new Process { StartInfo = psi });
        proc._p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (proc._out) proc._out.AppendLine(e.Data); };
        proc._p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (proc._out) proc._out.AppendLine("ERR " + e.Data); };
        proc._p.Start();
        proc._p.BeginOutputReadLine();
        proc._p.BeginErrorReadLine();
        if (redirectStdin) proc._p.StandardInput.AutoFlush = true;
        return proc;
    }

    public static async Task<(int ExitCode, string Output)> RunToEndAsync(string file, string[] args, string cwd, TimeSpan timeout)
    {
        var p = Start("run", file, args, cwd, new());
        using var cts = new CancellationTokenSource(timeout);
        try { await p._p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { await p.StopAsync(); return (-1, p.Output + "\n(timed out)"); }
        return (p._p.ExitCode, p.Output);
    }

    public async Task StopAsync()
    {
        try
        {
            if (_p.HasExited) return;
            _p.Kill(entireProcessTree: true);
            await _p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch { }
    }
}

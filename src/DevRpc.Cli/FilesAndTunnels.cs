using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using DevRpc.Protocol;

namespace DevRpc.Cli;

internal sealed class AgentOpsFiles(CcClient cc, AgentOps ops)
{
    /// <summary>
    /// Fetches a file, directory or pattern (zipped) from the target machine straight into a local file. Only the
    /// path, size and SHA-256 come back: the content never passes through the caller (the agent's context).
    /// </summary>
    public async Task<string> PullAsync(string? target, string remotePath, string localPath, CancellationToken ct)
    {
        var name = await ops.ResolveTargetAsync(target, ct);
        var t = await cc.StartTransferAsync(name, remotePath, ct);
        try
        {
            // Wait for the target to finish sending (chunked; large files take a while on slow links).
            var deadline = DateTime.UtcNow.AddMinutes(60);
            var lastProgress = DateTime.UtcNow;
            long lastReceived = -1;
            while (t.State is "pending" or "uploading")
            {
                if (DateTime.UtcNow > deadline) throw new CcException("The transfer did not finish within 60 minutes.");
                if (t.Received != lastReceived) { lastReceived = t.Received; lastProgress = DateTime.UtcNow; }
                else if (DateTime.UtcNow - lastProgress > TimeSpan.FromMinutes(3)) throw new CcException($"The transfer stalled at {t.Received} of {t.Size} bytes.");
                await Task.Delay(t.Size > 20_000_000 ? 1000 : 300, ct);
                t = await cc.GetTransferAsync(t.Id, ct);
            }
            if (t.State != "complete") throw new CcException($"The target could not send {remotePath}: {t.Error ?? t.State}");

            var local = Path.GetFullPath(localPath);
            if (Directory.Exists(local) || localPath.EndsWith('/') || localPath.EndsWith('\\')) local = Path.Combine(local, t.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(local)!);
            var partial = local + ".part";
            string sha;
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous))
            {
                await cc.DownloadTransferAsync(t.Id, file, ct);
            }
            await using (var check = File.OpenRead(partial)) sha = Convert.ToHexString(await SHA256.HashDataAsync(check, ct)).ToLowerInvariant();
            if (!string.Equals(sha, t.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partial);
                throw new CcException($"Checksum mismatch after download (expected {t.Sha256}, got {sha}).");
            }
            File.Move(partial, local, overwrite: true);
            var what = t.Zip ? $"zip of {t.Files} file(s) from {name}:{remotePath}" : $"{name}:{remotePath}";
            return $"Saved {local}\n{new FileInfo(local).Length:N0} bytes, sha256 {sha}\n({what})";
        }
        finally
        {
            try { await cc.DeleteTransferAsync(t.Id, CancellationToken.None); } catch { }
        }
    }
}

/// <summary>
/// Local TCP listeners that forward each connection through the CC server to host:port as seen from the target
/// machine. Used by the MCP server (lives as long as the agent session) and by "devrpc tunnel".
/// </summary>
internal sealed class TunnelManager(CcClient cc) : IDisposable
{
    private readonly ConcurrentDictionary<int, Tunnel> _tunnels = new();

    internal sealed class Tunnel
    {
        public required string Target;
        public required string Host;
        public required int Port;
        public required TcpListener Listener;
        public readonly CancellationTokenSource Cts = new();
        public int Connections;
        public int Active;
        public long BytesUp;
        public long BytesDown;
        public string? LastError;
        public int LocalPort => ((IPEndPoint)Listener.LocalEndpoint).Port;
    }

    public event Action<string>? Log;

    public Tunnel Open(string target, string host, int port, int localPort)
    {
        var listener = new TcpListener(IPAddress.Loopback, localPort);
        try { listener.Start(); }
        catch (SocketException ex) { throw new CcException($"Cannot listen on 127.0.0.1:{localPort}: {ex.Message}"); }
        var t = new Tunnel { Target = target, Host = host, Port = port, Listener = listener };
        _tunnels[t.LocalPort] = t;
        _ = Task.Run(() => AcceptLoopAsync(t));
        return t;
    }

    public bool Close(int localPort)
    {
        if (!_tunnels.TryRemove(localPort, out var t)) return false;
        t.Cts.Cancel();
        try { t.Listener.Stop(); } catch { }
        return true;
    }

    public IReadOnlyCollection<Tunnel> List() => _tunnels.Values.ToList();

    private async Task AcceptLoopAsync(Tunnel t)
    {
        while (!t.Cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await t.Listener.AcceptTcpClientAsync(t.Cts.Token); }
            catch { break; }
            _ = Task.Run(() => ServeAsync(t, client));
        }
    }

    private async Task ServeAsync(Tunnel t, TcpClient client)
    {
        Interlocked.Increment(ref t.Connections);
        Interlocked.Increment(ref t.Active);
        client.NoDelay = true;
        ClientWebSocket? ws = null;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(t.Cts.Token);
            connectCts.CancelAfter(TimeSpan.FromSeconds(60));
            ws = await cc.ConnectTunnelAsync(t.Target, t.Host, t.Port, connectCts.Token);
            Log?.Invoke($"connection {t.Connections}: 127.0.0.1:{t.LocalPort} ⇄ {t.Host}:{t.Port} via {t.Target}");
            var stream = client.GetStream();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(t.Cts.Token);
            var socket = ws;
            var up = Task.Run(async () =>
            {
                var buffer = new byte[32 * 1024];
                int n;
                while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
                {
                    await socket.SendAsync(buffer.AsMemory(0, n), WebSocketMessageType.Binary, true, cts.Token);
                    Interlocked.Add(ref t.BytesUp, n);
                }
            });
            var down = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                while (true)
                {
                    var r = await socket.ReceiveAsync(buffer.AsMemory(), cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    await stream.WriteAsync(buffer.AsMemory(0, r.Count), cts.Token);
                    Interlocked.Add(ref t.BytesDown, r.Count);
                }
            });
            try { await Task.WhenAny(up, down); } catch { }
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", closeCts.Token);
            }
            catch { }
            cts.Cancel();
            try { await Task.WhenAll(up, down); } catch { }
        }
        catch (Exception ex)
        {
            t.LastError = ex.Message;
            Log?.Invoke($"connection {t.Connections} failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref t.Active);
            ws?.Dispose();
            client.Dispose();
        }
    }

    public string Describe()
    {
        var list = List();
        if (list.Count == 0) return "No tunnels are open.";
        var sb = new StringBuilder();
        foreach (var t in list.OrderBy(t => t.LocalPort))
        {
            sb.Append($"127.0.0.1:{t.LocalPort} → {t.Host}:{t.Port} via {t.Target}: {t.Connections} connection(s), {t.Active} open, {t.BytesUp:N0} B sent, {t.BytesDown:N0} B received");
            if (t.LastError != null) sb.Append(", last error: ").Append(t.LastError);
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    public void Dispose()
    {
        foreach (var port in _tunnels.Keys.ToList()) Close(port);
    }
}

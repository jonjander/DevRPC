using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DevRpc.Protocol;
using DevRpc.Runtime;

namespace DevRpc.Host;

internal static class ServerHttp
{
    /// <summary>HTTP client for the CC server's REST API, authenticated with this host's key.</summary>
    public static HttpClient Create(SidecarOptions o, TimeSpan timeout)
    {
        var baseUri = new Uri(CcConnection.ToHttpBase(o.Url).ToString().TrimEnd('/') + "/");
        var http = new HttpClient { BaseAddress = baseUri, Timeout = timeout };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", o.Key);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("devrpc-host/" + Sidecar.Version);
        return http;
    }

    /// <summary>wss://server[/base]/ws/tunnel/{id}</summary>
    public static Uri TunnelUri(SidecarOptions o, string id)
    {
        var ws = CcConnection.ToWebSocketUri(o.Url); // .../ws
        return new Uri(ws.ToString().TrimEnd('/') + "/tunnel/" + Uri.EscapeDataString(id));
    }
}

/// <summary>
/// download_file / devrpc pull: sends a file (or a zip of a directory or pattern) to the CC server in chunks.
/// Files are opened with full sharing, so logs that the app is writing can be fetched; the content up to the size
/// at the moment of the request is sent.
/// </summary>
internal sealed class Uploader
{
    private const int ChunkBytes = 4 * 1024 * 1024;
    private readonly SidecarOptions _o;
    private readonly HttpClient _http;
    private readonly Action<LogEntry> _emit;

    public Uploader(SidecarOptions options, Action<LogEntry> emit)
    {
        _o = options;
        _emit = emit;
        _http = ServerHttp.Create(options, TimeSpan.FromMinutes(2));
    }

    public async Task<JsonObject> StartAsync(JsonObject args, CancellationToken ct)
    {
        var id = Json.GetString(args, "transferId") ?? throw new RpcException("'transferId' is required.");
        var path = Json.GetString(args, "path") ?? throw new RpcException("'path' is required.");
        var maxBytes = args["maxBytes"] is JsonValue mv && mv.TryGetValue<long>(out var mb) ? mb : 1024L * 1024 * 1024;

        string name;
        Stream source;
        string? tempZip = null;
        int files = 1;
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var last = normalized.Contains('/') ? normalized[(normalized.LastIndexOf('/') + 1)..] : normalized;
        if (last.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            // Pattern in the last segment: matching files of that directory as a zip.
            var dirPart = normalized.Length > last.Length ? normalized[..(normalized.Length - last.Length - 1)] : ".";
            if (last.Contains("..")) throw new RpcException("Invalid pattern.");
            var dir = Files.Resolve(_o, dirPart);
            if (!Directory.Exists(dir)) throw new RpcException($"Directory '{dir}' does not exist.");
            var matches = Directory.EnumerateFiles(dir, last, new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).OrderBy(f => f).ToList();
            if (matches.Count == 0) throw new RpcException($"No files match '{last}' in {dir}.");
            name = SafeFileName(Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)) + "-" + last.Replace('*', 'x').Replace('?', 'x')) + ".zip";
            (tempZip, files) = await ZipAsync(id, dir, matches, maxBytes, ct);
            source = OpenShared(tempZip);
        }
        else
        {
            var full = Files.Resolve(_o, path);
            if (Directory.Exists(full))
            {
                var all = Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .OrderBy(f => f).ToList();
                if (all.Count == 0) throw new RpcException($"Directory '{full}' is empty.");
                name = SafeFileName(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar))) + ".zip";
                (tempZip, files) = await ZipAsync(id, full, all, maxBytes, ct);
                source = OpenShared(tempZip);
            }
            else if (File.Exists(full))
            {
                name = Path.GetFileName(full);
                source = OpenShared(full);
            }
            else throw new RpcException($"'{full}' does not exist.");
        }

        var size = source.Length; // snapshot: a file that is being written is sent up to this point
        if (size > maxBytes)
        {
            source.Dispose();
            if (tempZip != null) TryDelete(tempZip);
            throw new RpcException($"The file is {size / 1048576} MB; the server accepts at most {maxBytes / 1048576} MB.");
        }
        _ = Task.Run(() => UploadAsync(id, source, size, tempZip, path));
        return new JsonObject { ["name"] = name, ["size"] = size, ["zip"] = tempZip != null, ["files"] = files };
    }

    private static FileStream OpenShared(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

    private async Task<(string Path, int Files)> ZipAsync(string id, string root, List<string> sources, long maxBytes, CancellationToken ct)
    {
        long total = 0;
        foreach (var f in sources) total += Files.FileLength(new FileInfo(f));
        if (total > maxBytes) throw new RpcException($"The files total {total / 1048576} MB; the server accepts at most {maxBytes / 1048576} MB.");
        var dir = Path.Combine(_o.DataDir, "transfers");
        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, id + ".zip");
        int count = 0;
        await using (var output = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var f in sources)
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                entry.LastWriteTime = File.GetLastWriteTime(f);
                await using var input = OpenShared(f);
                await using var target = entry.Open();
                await input.CopyToAsync(target, ct);
                count++;
            }
        }
        return (zipPath, count);
    }

    private async Task UploadAsync(string id, Stream source, long size, string? tempZip, string path)
    {
        var url = "api/transfers/" + Uri.EscapeDataString(id);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[ChunkBytes];
            long offset = 0;
            while (offset < size)
            {
                var want = (int)Math.Min(ChunkBytes, size - offset);
                var n = 0;
                while (n < want)
                {
                    var r = await source.ReadAsync(buffer.AsMemory(n, want - n));
                    if (r == 0) throw new IOException("The file became shorter while it was being sent.");
                    n += r;
                }
                hash.AppendData(buffer, 0, n);
                await PutChunkAsync(url, offset, buffer, n);
                offset += n;
            }
            var sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            using var done = await _http.PostAsync(url + "/complete?sha256=" + sha, null);
            if (!done.IsSuccessStatusCode) throw new IOException("completing the transfer failed: " + await done.Content.ReadAsStringAsync());
        }
        catch (Exception ex)
        {
            _emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Warn, Source = "host", Message = $"sending {path} to the server failed: {ex.Message}" });
            try { using var _ = await _http.PostAsync(url + "/fail", new StringContent(ex.Message)); } catch { }
        }
        finally
        {
            source.Dispose();
            if (tempZip != null) TryDelete(tempZip);
        }
    }

    /// <summary>One chunk with retries; the server ignores a chunk it already has, so a retry after a lost answer is safe.</summary>
    private async Task PutChunkAsync(string url, long offset, byte[] buffer, int count)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new ByteArrayContent(buffer, 0, count);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var resp = await _http.PutAsync(url + "/content?offset=" + offset, content);
                if (resp.IsSuccessStatusCode) return;
                var body = await resp.Content.ReadAsStringAsync();
                if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized || attempt >= 6)
                    throw new IOException($"the server refused chunk at {offset}: {(int)resp.StatusCode} {body}");
            }
            catch (HttpRequestException) when (attempt < 6) { }
            catch (TaskCanceledException) when (attempt < 6) { }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(15, Math.Pow(2, attempt - 1))));
        }
    }

    private static string SafeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "files" : name;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}

/// <summary>
/// TCP tunnel endpoint on the target machine: connects to host:port in the local network and relays the bytes
/// over a WebSocket back to the CC server, which pairs it with the agent's side.
/// </summary>
internal static class Tunnels
{
    public static async Task<JsonObject> OpenAsync(SidecarOptions o, JsonObject args, CancellationToken ct)
    {
        if (!o.AllowShell && !o.AllowTunnel)
            throw new RpcException("Tunnels are disabled on this host. Start devrpc-host with --allow-tunnel (or --allow-shell, or \"allowTunnel\": true).");
        var id = Json.GetString(args, "id") ?? throw new RpcException("'id' is required.");
        var host = Json.GetString(args, "host") ?? throw new RpcException("'host' is required.");
        var port = Json.GetInt(args, "port") ?? throw new RpcException("'port' is required.");

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(host, port, connectCts.Token);
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            throw new RpcException($"{Environment.MachineName} cannot connect to {host}:{port}: {(ex is OperationCanceledException ? "timed out after 10 s" : ex.Message)}");
        }

        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + o.Key);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(15));
            await ws.ConnectAsync(ServerHttp.TunnelUri(o, id), connectCts.Token);
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            ws.Dispose();
            throw new RpcException("Connecting the tunnel back to the CC server failed: " + ex.Message);
        }

        var local = tcp.Client.LocalEndPoint?.ToString();
        _ = Task.Run(() => PumpAsync(tcp, ws));
        return new JsonObject { ["connected"] = true, ["remote"] = host + ":" + port, ["local"] = local };
    }

    private static async Task PumpAsync(TcpClient tcp, ClientWebSocket ws)
    {
        using var cts = new CancellationTokenSource();
        var stream = tcp.GetStream();
        var toServer = Task.Run(async () =>
        {
            var buffer = new byte[32 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
                await ws.SendAsync(buffer.AsMemory(0, n), WebSocketMessageType.Binary, true, cts.Token);
        });
        var toDevice = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            while (true)
            {
                var r = await ws.ReceiveAsync(buffer.AsMemory(), cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                await stream.WriteAsync(buffer.AsMemory(0, r.Count), cts.Token);
            }
        });
        try { await Task.WhenAny(toServer, toDevice); } catch { }
        try
        {
            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", closeCts.Token);
        }
        catch { }
        cts.Cancel();
        try { await Task.WhenAll(toServer, toDevice); } catch { }
        tcp.Dispose();
        ws.Dispose();
    }
}

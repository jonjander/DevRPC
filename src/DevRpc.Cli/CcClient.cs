using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DevRpc.Protocol;

namespace DevRpc.Cli;

/// <summary>Settings for reaching the CC server: --url/--key, DEVRPC_URL/DEVRPC_KEY, or ~/.devrpc/config.json.</summary>
internal sealed class ClientConfig
{
    public string Url { get; set; } = "";
    public string Key { get; set; } = "";

    public static string ConfigPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".devrpc", "config.json");

    public static ClientConfig Load(string? url = null, string? key = null)
    {
        ClientConfig? file = null;
        try
        {
            if (File.Exists(ConfigPath)) file = JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(ConfigPath), Json.Options);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Cannot read {ConfigPath}: {ex.Message}");
        }
        var cfg = new ClientConfig
        {
            Url = First(url, Environment.GetEnvironmentVariable("DEVRPC_URL"), file?.Url) ?? "",
            Key = First(key, Environment.GetEnvironmentVariable("DEVRPC_API_KEY"), Environment.GetEnvironmentVariable("DEVRPC_KEY"), file?.Key) ?? "",
        };
        return cfg;
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(this, Json.Indented));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Url) || string.IsNullOrWhiteSpace(Key))
            throw new InvalidOperationException("No CC server configured. Run 'devrpc login --url <url> --key <api-key>' or set DEVRPC_URL and DEVRPC_API_KEY.");
    }

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

internal sealed class CcException(string message, int statusCode = 0) : Exception(message)
{
    /// <summary>HTTP status when the failure came from the server (0 otherwise).</summary>
    public int StatusCode { get; } = statusCode;
}

/// <summary>REST client for the CC server's agent API.</summary>
internal sealed class CcClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string? _configError;
    private readonly string _key = "";

    public CcClient(ClientConfig config)
    {
        try { config.Validate(); }
        catch (InvalidOperationException ex)
        {
            // Stay constructible (the MCP server must start); every call reports the problem instead.
            _configError = ex.Message;
            _http = new HttpClient();
            BaseUrl = "";
            return;
        }
        var baseUrl = config.Url.TrimEnd('/') + "/";
        if (baseUrl.StartsWith("ws", StringComparison.OrdinalIgnoreCase)) baseUrl = "http" + baseUrl[2..];
        if (baseUrl.EndsWith("/ws/", StringComparison.OrdinalIgnoreCase)) baseUrl = baseUrl[..^3];
        BaseUrl = baseUrl;
        _key = config.Key;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.Key);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("devrpc-cli/" + Program.Version);
    }

    public string BaseUrl { get; }

    private void CheckConfigured()
    {
        if (_configError != null) throw new CcException(_configError);
    }

    public async Task<ServerInfo> InfoAsync(CancellationToken ct) => await GetAsync<ServerInfo>("api/info", ct);

    public async Task<List<TargetInfo>> TargetsAsync(CancellationToken ct) => await GetAsync<List<TargetInfo>>("api/targets", ct);

    public async Task<RpcResponse> RpcAsync(string target, string endpoint, string op, JsonObject? args, int? timeoutMs, CancellationToken ct)
    {
        CheckConfigured();
        var body = new RpcRequest { Op = op, Args = args, TimeoutMs = timeoutMs };
        using var resp = await _http.PostAsync($"api/targets/{Uri.EscapeDataString(target)}/{endpoint}/rpc",
            new StringContent(Json.Serialize(body), Encoding.UTF8, "application/json"), ct);
        await EnsureAuth(resp, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        try
        {
            return Json.Deserialize<RpcResponse>(text) ?? new RpcResponse { Ok = false, Error = "Empty response from server." };
        }
        catch (System.Text.Json.JsonException)
        {
            // Not our JSON: typically a proxy page (502/503 while the server restarts).
            throw new CcException($"CC server returned {(int)resp.StatusCode} {resp.ReasonPhrase}: {Snippet(text)}", (int)resp.StatusCode);
        }
    }

    private static string Snippet(string text)
    {
        var t = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", " ");
        t = System.Text.RegularExpressions.Regex.Replace(t, @"\s+", " ").Trim();
        return t.Length > 200 ? t[..200] + "…" : t;
    }

    // ---- transfers (download_file / devrpc pull) ----

    public async Task<TransferInfo> StartTransferAsync(string target, string path, CancellationToken ct)
    {
        CheckConfigured();
        using var resp = await _http.PostAsync("api/transfers",
            new StringContent(Json.Serialize(new TransferRequest { Target = target, Path = path }), Encoding.UTF8, "application/json"), ct);
        await EnsureSuccess(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<TransferInfo>(Json.Options, ct))!;
    }

    public Task<TransferInfo> GetTransferAsync(string id, CancellationToken ct) => GetAsync<TransferInfo>("api/transfers/" + Uri.EscapeDataString(id), ct);

    /// <summary>Streams a finished transfer into <paramref name="destination"/> (never through memory).</summary>
    public async Task DownloadTransferAsync(string id, Stream destination, CancellationToken ct)
    {
        CheckConfigured();
        using var resp = await _http.GetAsync("api/transfers/" + Uri.EscapeDataString(id) + "/content", HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccess(resp, ct);
        await using var body = await resp.Content.ReadAsStreamAsync(ct);
        await body.CopyToAsync(destination, 1 << 16, ct);
    }

    public async Task DeleteTransferAsync(string id, CancellationToken ct)
    {
        CheckConfigured();
        using var resp = await _http.DeleteAsync("api/transfers/" + Uri.EscapeDataString(id), ct);
    }

    // ---- tunnels ----

    /// <summary>Opens one tunneled TCP connection (as a WebSocket) to host:port seen from the target machine.</summary>
    public async Task<System.Net.WebSockets.ClientWebSocket> ConnectTunnelAsync(string target, string host, int port, CancellationToken ct)
    {
        CheckConfigured();
        var ws = new System.Net.WebSockets.ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + _key);
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ws.Options.CollectHttpResponseDetails = true;
        var uri = new Uri(("ws" + BaseUrl[4..]) + $"api/tunnel?target={Uri.EscapeDataString(target)}&host={Uri.EscapeDataString(host)}&port={port}");
        try
        {
            await ws.ConnectAsync(uri, ct);
            return ws;
        }
        catch (System.Net.WebSockets.WebSocketException ex)
        {
            string? reason = null;
            if (ws.HttpResponseHeaders != null && ws.HttpResponseHeaders.TryGetValue("X-DevRpc-Error", out var values)) reason = Uri.UnescapeDataString(string.Join(" ", values));
            var status = (int)ws.HttpStatusCode;
            ws.Dispose();
            if (status is 401 or 403) throw new CcException("The CC server rejected the API key.", status);
            throw new CcException(reason ?? ("Tunnel failed: " + ex.Message), status);
        }
    }

    public async Task<string> TargetKeyAsync(string target, CancellationToken ct)
    {
        var r = await GetAsync<JsonObject>($"api/targets/{Uri.EscapeDataString(target)}/key", ct);
        return r["key"]?.GetValue<string>() ?? throw new CcException("The server returned no key.");
    }

    /// <summary>Calls an operation and returns its result, throwing CcException with the target's error message.</summary>
    public async Task<JsonNode?> CallAsync(string target, string endpoint, string op, JsonObject? args, int? timeoutMs, CancellationToken ct)
    {
        var r = await RpcAsync(target, endpoint, op, args, timeoutMs, ct);
        if (!r.Ok) throw new CcException(r.Error ?? "Unknown error.");
        return r.Result;
    }

    public async Task<LogQueryResult> LogsAsync(LogQueryArgs q, CancellationToken ct)
    {
        CheckConfigured();
        var qs = new List<string>();
        void Add(string k, object? v)
        {
            if (v == null) return;
            var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(s)) qs.Add(k + "=" + Uri.EscapeDataString(s));
        }
        Add("target", q.Target);
        Add("after", q.After);
        Add("limit", q.Limit);
        Add("minLevel", q.MinLevel);
        Add("types", q.Types);
        Add("sources", q.Sources);
        Add("origin", q.Origin);
        Add("contains", q.Contains);
        Add("regex", q.Regex);
        Add("wait", q.WaitSeconds);
        if (q.Tail) Add("tail", "true");
        return await GetAsync<LogQueryResult>("api/logs?" + string.Join("&", qs), ct);
    }

    public async Task ClearLogsAsync(string? target, CancellationToken ct)
    {
        CheckConfigured();
        using var resp = await _http.DeleteAsync("api/logs" + (target != null ? "?target=" + Uri.EscapeDataString(target) : ""), ct);
        await EnsureSuccess(resp, ct);
    }

    public async Task<PatchInfo> UploadPatchAsync(Stream zip, string target, CancellationToken ct)
    {
        CheckConfigured();
        var content = new StreamContent(zip);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var resp = await _http.PostAsync("api/patches?target=" + Uri.EscapeDataString(target), content, ct);
        await EnsureSuccess(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<PatchInfo>(Json.Options, ct))!;
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct)
    {
        CheckConfigured();
        using var resp = await _http.GetAsync(path, ct);
        await EnsureSuccess(resp, ct);
        return (await resp.Content.ReadFromJsonAsync<T>(Json.Options, ct))!;
    }

    private static async Task EnsureAuth(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new CcException("The CC server rejected the API key (" + (int)resp.StatusCode + "). Check DEVRPC_API_KEY / devrpc login.", (int)resp.StatusCode);
        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
            throw new CcException("The CC server is temporarily blocking this IP after failed authentication attempts.", 429);
        await Task.CompletedTask;
    }

    private static async Task EnsureSuccess(HttpResponseMessage resp, CancellationToken ct)
    {
        await EnsureAuth(resp, ct);
        if (resp.IsSuccessStatusCode) return;
        var text = await resp.Content.ReadAsStringAsync(ct);
        string message = text;
        try { message = JsonNode.Parse(text)?["error"]?.GetValue<string>() ?? text; } catch { }
        throw new CcException($"CC server returned {(int)resp.StatusCode}: {Snippet(message)}", (int)resp.StatusCode);
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class LogQueryArgs
{
    public string? Target;
    public long? After;
    public int? Limit;
    public string? MinLevel;
    public string? Types;
    public string? Sources;
    public string? Origin;
    public string? Contains;
    public string? Regex;
    public double? WaitSeconds;
    public bool Tail;
}

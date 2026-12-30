using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using Xunit;

namespace DevRpc.IntegrationTests;

/// <summary>The CC server is internet-facing: check the key roles.</summary>
[Collection("stack")]
public class SecurityTests(Stack stack)
{
    private async Task<HttpStatusCode> Status(HttpMethod method, string path, string? key, string? body = null)
    {
        using var http = new HttpClient { BaseAddress = new Uri(stack.Url) };
        using var req = new HttpRequestMessage(method, path);
        if (key != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        return resp.StatusCode;
    }

    [Fact]
    public async Task Health_is_anonymous_api_is_not()
    {
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Get, "/health", null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Get, "/api/targets", null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Get, "/api/targets", "wrong-key-wrong-key-wrong-key-wrong-key"));
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Get, "/api/targets", Stack.ApiKey));
    }

    [Fact]
    public async Task Target_key_cannot_use_the_agent_api()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Get, "/api/targets", Stack.TargetKey));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Get, "/api/logs", Stack.TargetKey));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Post, $"/api/targets/{Stack.TargetName}/host/rpc", Stack.TargetKey, "{\"op\":\"shell\",\"args\":{\"command\":\"whoami\"}}"));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Post, "/api/patches", Stack.TargetKey, "x"));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Delete, "/api/logs", Stack.TargetKey));
        // ...but it may fetch patches (unknown id → 404, not 401/403).
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Get, "/api/patches/doesnotexist", Stack.TargetKey));
    }

    /// <summary>Connects as a target and sends a hello; returns the socket and the first answer (welcome or close).</summary>
    private async Task<(ClientWebSocket Ws, string Answer)> Hello(string key, string name, string kind = "app", string? instanceId = null)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + key);
        await ws.ConnectAsync(new Uri(stack.Url.Replace("http://", "ws://") + "/ws"), CancellationToken.None);
        var hello = $"{{\"t\":\"hello\",\"hello\":{{\"kind\":\"{kind}\",\"name\":\"{name}\",\"instanceId\":\"{instanceId ?? Guid.NewGuid().ToString("N")}\",\"pid\":1,\"machine\":\"test\"}}}}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, CancellationToken.None);
        var buffer = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var r = await ws.ReceiveAsync(buffer, cts.Token);
        var answer = r.MessageType == WebSocketMessageType.Close
            ? "close:" + ws.CloseStatusDescription
            : Encoding.UTF8.GetString(buffer, 0, r.Count);
        return (ws, answer);
    }

    private async Task<string> AgentGet(string path)
    {
        using var http = new HttpClient { BaseAddress = new Uri(stack.Url) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Stack.ApiKey);
        return await http.GetStringAsync(path);
    }

    [Fact]
    public async Task Bound_target_key_only_works_for_its_own_name()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(await AgentGet("/api/targets/bound-a/key"))!;
        var key = json["key"]!.GetValue<string>();
        Assert.StartsWith("dt1.", key);

        var (wrong, wrongAnswer) = await Hello(key, "bound-b");
        Assert.StartsWith("close:", wrongAnswer);
        Assert.Contains("not valid for this target name", wrongAnswer);
        wrong.Dispose();

        var (right, rightAnswer) = await Hello(key, "bound-a");
        Assert.Contains("\"welcome\"", rightAnswer);
        await right.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task A_connected_target_cannot_be_taken_over()
    {
        await Stack.WaitUntil(async () => (await stack.Client.TargetsAsync(default)).Any(t => t.Name == Stack.TargetName && t.Host?.Connected == true), 60, "host not connected");
        var (ws, answer) = await Hello(Stack.TargetKey, Stack.TargetName, kind: "host");
        Assert.StartsWith("close:", answer);
        Assert.Contains("already connected", answer);
        ws.Dispose();
        // The real host is still the one connected.
        var t = (await stack.Client.TargetsAsync(default)).Single(x => x.Name == Stack.TargetName);
        Assert.True(t.Host!.Connected);
        Assert.Equal("devrpc-host", t.Host.Hello.ProcessName);
    }

    [Fact]
    public async Task Targets_cannot_forge_audit_entries_or_send_huge_messages()
    {
        var (ws, answer) = await Hello(Stack.TargetKey, "forger");
        Assert.Contains("\"welcome\"", answer);
        var huge = new string('x', 100_000);
        var logs = $"{{\"t\":\"logs\",\"entries\":[{{\"type\":\"rpc\",\"level\":\"info\",\"source\":\"agent\",\"message\":\"agent → host: deploy → ok\"}},{{\"type\":\"log\",\"message\":\"{huge}\"}}]}}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(logs), WebSocketMessageType.Text, true, CancellationToken.None);
        await Task.Delay(500);
        var r = await stack.Client.LogsAsync(new DevRpc.Cli.LogQueryArgs { Target = "forger", Limit = 10 }, default);
        var forged = r.Entries.Single(e => e.Message.StartsWith("agent → host"));
        Assert.Equal("log", forged.Type);
        Assert.Equal("app", forged.Origin);
        Assert.True(r.Entries.Single(e => e.Message.StartsWith("xxx")).Message.Length < 20_000);
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task Dashboard_is_served_and_its_key_endpoint_needs_the_agent_key()
    {
        using var http = new HttpClient { BaseAddress = new Uri(stack.Url) };
        using var page = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("DevRpc", await page.Content.ReadAsStringAsync());
        Assert.Contains("frame-ancestors 'none'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/app.js")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Get, "/api/keys", null));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Get, "/api/keys", Stack.TargetKey));
        var keys = System.Text.Json.Nodes.JsonNode.Parse(await AgentGet("/api/keys"))!;
        Assert.Equal(Stack.TargetKey, keys["targetKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task Target_keys_cannot_fetch_files_or_open_tunnels()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Post, "/api/transfers", Stack.TargetKey, $"{{\"target\":\"{Stack.TargetName}\",\"path\":\"SampleDevice.dll\"}}"));
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Get, "/api/transfers/abc/content", Stack.TargetKey));
        // A target key may deliver chunks, but only to a transfer that exists.
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Put, "/api/transfers/abc/content?offset=0", Stack.TargetKey, "x"));

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", "Bearer " + Stack.TargetKey);
        var uri = new Uri(stack.Url.Replace("http://", "ws://") + $"/api/tunnel?target={Stack.TargetName}&host=127.0.0.1&port=80");
        var ex = await Assert.ThrowsAnyAsync<WebSocketException>(() => ws.ConnectAsync(uri, CancellationToken.None));
        Assert.Contains("403", ex.Message);
    }

    [Fact]
    public async Task WebSocket_requires_a_key()
    {
        using var ws = new ClientWebSocket();
        var uri = new Uri(stack.Url.Replace("http://", "ws://") + "/ws");
        var ex = await Assert.ThrowsAnyAsync<WebSocketException>(() => ws.ConnectAsync(uri, CancellationToken.None));
        Assert.Contains("401", ex.Message);
    }
}

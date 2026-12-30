using System.Text.Json;
using System.Text.Json.Nodes;
using DevRpc.Cli;
using DevRpc.Protocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace DevRpc.IntegrationTests;

/// <summary>
/// The scenario DevRpc exists for: an app on another network cannot reach device Z. The agent reads the
/// logs, changes the baud rate at runtime, re-runs Connect, finds the code bug, deploys a patch,
/// verifies, rolls back, and controls the process.
/// </summary>
[Collection("stack")]
public class ScenarioTests(Stack stack, ITestOutputHelper output)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private async Task<LogEntry> WaitForLog(Func<LogEntry, bool> match, long after, int seconds, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var cursor = after;
        var seen = new List<LogEntry>();
        while (DateTime.UtcNow < deadline)
        {
            var r = await stack.Client.LogsAsync(new LogQueryArgs { Target = Stack.TargetName, After = cursor, Limit = 500, WaitSeconds = 2 }, Ct);
            seen.AddRange(r.Entries);
            cursor = r.Next;
            var hit = r.Entries.FirstOrDefault(match);
            if (hit != null) return hit;
        }
        var dump = string.Join("\n", seen.TakeLast(60).Select(e => $"#{e.Seq} {e.Level} {e.Origin}/{e.Source}/{e.Type}: {e.Message}"));
        Assert.Fail($"No log entry: {what}. Last entries:\n{dump}\nHOST:\n{stack.Host.Output}");
        return null!;
    }

    private async Task<long> Cursor() => (await stack.Client.InfoAsync(Ct)).LatestSeq;

    private void Show(string title, string text) => output.WriteLine($"=== {title}\n{text}\n");

    [Fact]
    public async Task Agent_finds_and_fixes_the_device_bug()
    {
        var ops = stack.Ops;

        // 1. What is there?
        var targets = await ops.ListTargetsAsync(Ct);
        Show("targets", targets);
        Assert.Contains(Stack.TargetName, targets);
        var describe = await ops.DescribeAsync(null, null, true, Ct);
        Show("describe", describe);
        Assert.Contains("DeviceLink.ConnectAsync", describe);
        Assert.Contains("DeviceLink.BaudRate", describe);
        Assert.Contains("= 9600", describe);
        Assert.Contains("Protocol.Handshake", describe);

        // 2. The logs show that device Z does not answer (ILogger captured in-process).
        var noResponse = await WaitForLog(e => e.Message.Contains("No response from device Z"), 0, 30, "no-response warning");
        Assert.Equal("warn", noResponse.Level);
        Assert.Equal("ilogger", noResponse.Source);
        var logs = await ops.ReadLogsAsync(new LogQueryArgs { Target = Stack.TargetName, Limit = 30, Tail = true }, false, Ct);
        Show("logs", logs.Text);
        Assert.DoesNotContain("[DevRpc]", logs.Text);

        // 3. Experiment at runtime: fix the baud rate, trace Connect, call it.
        var set = await ops.SetAsync(null, "DeviceLink.BaudRate", JsonValue.Create(115200), null, Ct);
        Show("set", set);
        Assert.Contains("9600 → 115200", set);
        var watch = await ops.WatchAsync(null, "DeviceLink.ConnectAsync", true, null, Ct);
        Assert.Contains("trace calls ON", watch);
        var cursor = await Cursor();
        var invoke = await ops.InvokeAsync(null, "DeviceLink.ConnectAsync", null, null, 15, 3, Ct);
        Show("invoke ConnectAsync", invoke);
        Assert.Contains("result: false", invoke);
        await WaitForLog(e => e.Type == EntryTypes.Call && e.Message.Contains("DeviceLink.ConnectAsync") && e.Message.Contains("→ false"), cursor, 20, "traced ConnectAsync call");
        await WaitForLog(e => e.Type == EntryTypes.Rpc && e.Message.Contains("set DeviceLink.BaudRate = 115200"), 0, 10, "audited set");

        // The handshake builder reveals the bug: "\r" instead of "\n".
        var handshake = await ops.InvokeAsync(null, "Protocol.Handshake", JsonNode.Parse("{\"baud\":115200}"), null, 10, 3, Ct);
        Show("invoke Handshake", handshake);
        Assert.Contains("HELLO 115200\\r", handshake);

        // Value watch and event listening.
        await ops.WatchAsync(null, "DeviceLink.LastError", true, 100, Ct);
        await WaitForLog(e => e.Type == EntryTypes.Watch && e.Message.Contains("DeviceLink.LastError"), cursor, 10, "value watch");

        // Machine-side checks through the sidecar.
        var shell = await ops.RunCommandAsync(null, OperatingSystem.IsWindows() ? "Write-Output 'hello from target'" : "echo 'hello from target'", null, 30, null, Ct);
        Show("shell", shell);
        Assert.Contains("hello from target", shell);
        var files = await ops.ListFilesAsync(null, null, "SampleDevice*", false, Ct);
        Assert.Contains("SampleDevice.dll", files);
        var file = await ops.ReadFileAsync(null, "SampleDevice.runtimeconfig.json", null, null, null, Ct);
        Assert.Contains("net10.0", file);
        var process = await ops.ProcessInfoAsync(null, false, true, Ct);
        Assert.Contains("\"pid\"", process);
        Assert.DoesNotContain(Stack.TargetKey, process); // the key is removed from the app's environment after start

        // 4. Patch: deploy the fixed build. Only the changed files travel.
        var dry = await ops.DeployAsync(null, stack.FixedDir, "diff", true, false, null, false, null, 30, true, null, Ct);
        Show("deploy dry run", dry);
        Assert.Contains("SampleDevice.dll", dry);
        Assert.DoesNotContain("Microsoft.Extensions", dry);
        cursor = await Cursor();
        var deploy = await ops.DeployAsync(null, stack.FixedDir, "diff", true, false, null, false, null, 30, false, "fix handshake terminator and default baud", Ct);
        Show("deploy", deploy);
        Assert.Contains("App reconnected", deploy);
        var stopped = await WaitForLog(e => e.Type == EntryTypes.Lifecycle && e.Message.StartsWith("app stopped"), cursor, 30, "app stopped by deploy");
        Assert.Contains("graceful", stopped.Message);
        await WaitForLog(e => e.Message.Contains("Device service stopped gracefully"), cursor, 30, "graceful shutdown inside the app");
        await WaitForLog(e => e.Message.Contains("Connected to device Z (serial Z-4711)"), cursor, 30, "connection after the fix");
        await WaitForLog(e => e.Message.Contains("Temperature from Z"), cursor, 30, "temperature readings after the fix");

        // 5. Rollback restores the previous files exactly.
        cursor = await Cursor();
        var rollback = await ops.RollbackAsync(null, null, 30, Ct);
        Show("rollback", rollback);
        Assert.Contains("Rolled back", rollback);
        await WaitForLog(e => e.Message.Contains("No response from device Z"), cursor, 30, "buggy behavior after rollback");
        var history = await ops.DeploymentsAsync(null, Ct);
        Show("deployments", history);
        Assert.Contains("rolled back", history);

        // 6. Process control.
        var stop = await ops.AppControlAsync(null, "stop", 0, Ct);
        Show("stop", stop);
        Assert.Contains("graceful", stop);
        var start = await ops.AppControlAsync(null, "start", 30, Ct);
        Show("start", start);
        Assert.Contains("App reconnected", start);
    }

    [Fact]
    public async Task Duplicate_console_and_ilogger_lines_are_merged()
    {
        // The hosted app writes ILogger output to stdout (console logger) AND the in-process agent captures it.
        var r = await stack.Client.LogsAsync(new LogQueryArgs { Target = Stack.TargetName, Contains = "Device service starting", Limit = 50 }, Ct);
        Assert.NotEmpty(r.Entries);
        Assert.Single(r.Entries.GroupBy(e => e.Instance ?? "").First());
    }
}

[Collection("stack")]
public class McpTests(Stack stack)
{
    [Fact]
    public async Task Mcp_server_works_over_stdio()
    {
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "devrpc",
            Command = "dotnet",
            Arguments = new[] { Stack.Bin("src/DevRpc.Cli", "devrpc.dll"), "mcp" },
            EnvironmentVariables = new Dictionary<string, string?> { ["DEVRPC_URL"] = stack.Url, ["DEVRPC_API_KEY"] = Stack.ApiKey },
        });
        await using var client = await McpClient.CreateAsync(transport);
        Assert.Contains("DevRpc", client.ServerInstructions);

        var tools = await client.ListToolsAsync();
        var names = tools.Select(t => t.Name).ToHashSet();
        foreach (var expected in new[] { "list_targets", "describe_target", "invoke_method", "get_value", "set_value", "watch", "read_logs", "clear_logs",
                     "configure_capture", "process_info", "app_control", "deploy_patch", "rollback", "list_deployments", "run_command", "list_files", "read_file", "download_file", "tunnel" })
            Assert.Contains(expected, names);

        static string Text(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(c => c.Text));

        var list = await client.CallToolAsync("list_targets", new Dictionary<string, object?>());
        Assert.Contains(Stack.TargetName, Text(list));

        await Stack.WaitUntil(async () =>
            (await stack.Client.TargetsAsync(default)).Any(t => t.Name == Stack.TargetName && t.App?.Connected == true), 60, "app not connected");

        var invoke = await client.CallToolAsync("invoke_method", new Dictionary<string, object?>
        {
            ["member"] = "Protocol.Handshake",
            ["args"] = JsonDocument.Parse("{\"baud\":9600}").RootElement,
        });
        Assert.NotEqual(true, invoke.IsError);
        Assert.Contains("HELLO 9600", Text(invoke));

        var get = await client.CallToolAsync("get_value", new Dictionary<string, object?> { ["path"] = "DeviceLink.Port" });
        Assert.Contains(stack.DevicePort.ToString(), Text(get));

        var logs = await client.CallToolAsync("read_logs", new Dictionary<string, object?> { ["limit"] = 5 });
        Assert.Contains("next cursor", Text(logs));

        var bad = await client.CallToolAsync("invoke_method", new Dictionary<string, object?> { ["member"] = "Nope.Nothing" });
        Assert.True(bad.IsError);
        Assert.Contains("No exposed method", Text(bad));
    }
}

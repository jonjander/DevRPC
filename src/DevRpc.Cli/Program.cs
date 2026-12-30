using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DevRpc.Cli;
using DevRpc.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace DevRpc.Cli;

internal static class Program
{
    public static readonly string Version =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    private const string Usage = """
        devrpc — agent side of DevRpc (MCP server + CLI)

        For AI agents:
          devrpc mcp                               MCP server on stdio. Claude Code:
                                                   claude mcp add devrpc -- devrpc mcp

        Setup:
          devrpc login --url <cc-url> --key <api-key>   save to ~/.devrpc/config.json (verifies the connection)
          devrpc keygen                                  print a new random API key

        Commands (target is optional when only one is connected):
          devrpc targets
          devrpc describe [--target t] [--filter text]
          devrpc logs [--target t] [-f|--follow] [--min-level warn] [--types log,call] [--contains text] [--limit n] [--verbose]
          devrpc call <member> [json-args] [--target t] [--instance n] [--timeout sec]
          devrpc get <path> [--target t] [--instance n] [--depth n]
          devrpc set <path> <json-value> [--target t] [--instance n]
          devrpc watch [<member> [on|off]] [--target t]
          devrpc app <status|start|stop|restart> [--target t]
          devrpc deploy <path> [--target t] [--full] [--delete-extra] [--exclude a,b] [--send-config] [--no-restart] [--dry-run] [--note text]
          devrpc target-key <name>                 key that only works for that target name (give it to the target machine)
          devrpc rollback [deployment-id] [--target t]
          devrpc deployments [--target t]
          devrpc sh <command> [--target t]
          devrpc pull <remote-path> <local-path> [--target t]      file (also binary, also while written), directory or pattern (zip)
          devrpc tunnel <local-port> <host:port> [--target t]      forward 127.0.0.1:<local-port> to host:port on the target's network
          devrpc info

        Global options: --url <cc-url> --key <api-key>  (or DEVRPC_URL / DEVRPC_API_KEY)
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var a = new Args(args);
        var command = a.Positional(0)?.ToLowerInvariant();
        try
        {
            switch (command)
            {
                case null or "help" or "-h" or "--help":
                    Console.WriteLine(Usage);
                    return 0;
                case "--version" or "version":
                    Console.WriteLine(Version);
                    return 0;
                case "mcp":
                    await RunMcpAsync(a);
                    return 0;
                case "keygen":
                    Console.WriteLine(NewKey());
                    return 0;
                case "login":
                    return await LoginAsync(a);
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            using var cc = new CcClient(ClientConfig.Load(a.Option("url"), a.Option("key")));
            var ops = new AgentOps(cc);
            var ct = cts.Token;
            var target = a.Option("target");
            string output = command switch
            {
                "targets" => await ops.ListTargetsAsync(ct),
                "info" => Json.ToText(JsonSerializer.SerializeToNode(await cc.InfoAsync(ct), Json.Options)) + "\nserver: " + cc.BaseUrl,
                "describe" => await ops.DescribeAsync(target ?? a.Positional(1), a.Option("filter"), !a.Flag("no-values"), ct),
                "call" or "invoke" => await ops.InvokeAsync(target, Need(a.Positional(1), "member"), ParseJson(a.Positional(2)), a.Int("instance"), a.Int("timeout") ?? 30, a.Int("depth") ?? 3, ct),
                "get" => await ops.GetAsync(target, Need(a.Positional(1), "path"), a.Int("instance"), a.Int("depth") ?? 3, ct),
                "set" => await ops.SetAsync(target, Need(a.Positional(1), "path"), ParseJson(Need(a.Positional(2), "value")), a.Int("instance"), ct),
                "watch" => await ops.WatchAsync(target, a.Positional(1), a.Positional(2) is not ("off" or "false" or "0"), a.Int("interval"), ct),
                "app" => await ops.AppControlAsync(target, Need(a.Positional(1), "action"), a.Int("wait") ?? 20, ct),
                "deploy" => await ops.DeployAsync(target, Need(a.Positional(1), "path"), a.Flag("full") ? "full" : "diff", !a.Flag("no-restart"), a.Flag("delete-extra"),
                    a.Option("exclude")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), a.Flag("send-config"),
                    a.Option("sub-dir"), a.Int("wait") ?? 30, a.Flag("dry-run"), a.Option("note"), ct),
                "target-key" => "DEVRPC_KEY for target '" + Need(a.Positional(1), "target name") + "' (valid only for that name):" + Environment.NewLine + await cc.TargetKeyAsync(a.Positional(1)!, ct),
                "rollback" => await ops.RollbackAsync(target, a.Positional(1), a.Int("wait") ?? 30, ct),
                "deployments" => await ops.DeploymentsAsync(target, ct),
                "pull" => await new AgentOpsFiles(cc, ops).PullAsync(target, Need(a.Positional(1), "remote path"), Need(a.Positional(2), "local path"), ct),
                "tunnel" => await TunnelAsync(cc, ops, a, target, ct),
                "sh" or "shell" => await ops.RunCommandAsync(target, Need(a.Rest(1), "command"), a.Option("shell"), a.Int("timeout") ?? 60, a.Option("cwd"), ct),
                "logs" => await LogsAsync(ops, a, target, ct),
                _ => throw new CcException($"Unknown command '{command}'. Run devrpc help."),
            };
            Console.WriteLine(output);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception ex) when (ex is CcException or InvalidOperationException or HttpRequestException or ArgumentException or JsonException)
        {
            Console.Error.WriteLine("devrpc: " + ex.Message);
            return 1;
        }
    }

    private static async Task<string> LogsAsync(AgentOps ops, Args a, string? target, CancellationToken ct)
    {
        var q = new LogQueryArgs
        {
            Target = target ?? a.Positional(1),
            Limit = a.Int("limit") ?? 50,
            MinLevel = a.Option("min-level"),
            Types = a.Option("types"),
            Sources = a.Option("sources"),
            Contains = a.Option("contains"),
            Regex = a.Option("regex"),
            Tail = true,
        };
        var verbose = a.Flag("verbose");
        if (!a.Flag("follow") && !a.Flag("f")) return (await ops.ReadLogsAsync(q, verbose, ct)).Text;

        // Follow: print the tail, then long-poll for new entries until Ctrl+C. Survives server restarts.
        var (text, next) = await ops.ReadLogsAsync(q, verbose, ct);
        PrintEntries(text);
        q.Tail = false;
        q.Limit = 500;
        q.WaitSeconds = 30;
        while (!ct.IsCancellationRequested)
        {
            q.After = next;
            try
            {
                (text, next) = await ops.ReadLogsAsync(q, verbose, ct);
                PrintEntries(text);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested
                                       || ex is CcException { StatusCode: >= 500 or 0 })
            {
                Console.Error.WriteLine("devrpc: " + ex.Message + " (retrying)");
                await Task.Delay(3000, ct);
            }
        }
        return "";
    }

    private static async Task<string> TunnelAsync(CcClient cc, AgentOps ops, Args a, string? target, CancellationToken ct)
    {
        var localPort = int.TryParse(a.Positional(1), out var lp) ? lp : throw new ArgumentException("Missing local port. Run devrpc help.");
        var (host, port) = McpTools.ParseRemote(a.Positional(2));
        var name = await ops.ResolveTargetAsync(target, ct);
        using var tunnels = new TunnelManager(cc);
        tunnels.Log += line => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss ") + line);
        var t = tunnels.Open(name, host, port, localPort);
        Console.WriteLine($"Listening on 127.0.0.1:{t.LocalPort} → {host}:{port} from {name}. Ctrl+C to stop.");
        try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
        return tunnels.Describe();
    }

    private static void PrintEntries(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0 || line.StartsWith("-- ", StringComparison.Ordinal) || line.StartsWith("(no ", StringComparison.Ordinal)) continue;
            var color = line.Contains(" ERROR ") || line.Contains(" FATAL ") ? ConsoleColor.Red
                : line.Contains(" WARN ") ? ConsoleColor.Yellow
                : line.Contains(" DEBUG ") || line.Contains(" TRACE ") ? ConsoleColor.DarkGray
                : (ConsoleColor?)null;
            if (color.HasValue && !Console.IsOutputRedirected) Console.ForegroundColor = color.Value;
            Console.WriteLine(line);
            if (color.HasValue && !Console.IsOutputRedirected) Console.ResetColor();
        }
    }

    private static async Task<int> LoginAsync(Args a)
    {
        var cfg = new ClientConfig { Url = Need(a.Option("url"), "--url"), Key = Need(a.Option("key"), "--key") };
        using var cc = new CcClient(cfg);
        var info = await cc.InfoAsync(CancellationToken.None);
        cfg.Save();
        Console.WriteLine($"Connected to DevRpc CC server {info.Version} at {cc.BaseUrl} ({info.Targets} targets). Saved to {ClientConfig.ConfigPath}.");
        return 0;
    }

    private static async Task RunMcpAsync(Args a)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = Array.Empty<string>() });
        // stdout carries the MCP protocol: all logging goes to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var config = ClientConfig.Load(a.Option("url"), a.Option("key"));
        builder.Services.AddSingleton(_ => new CcClient(config));
        builder.Services.AddSingleton<AgentOps>();
        builder.Services.AddSingleton<AgentOpsFiles>();
        builder.Services.AddSingleton<TunnelManager>();
        builder.Services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = "devrpc", Title = "DevRpc remote debugging", Version = Version };
                o.ServerInstructions = McpTools.Instructions;
            })
            .WithStdioServerTransport()
            .WithTools<McpTools>();
        await builder.Build().RunAsync();
    }

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string Need(string? v, string what) => !string.IsNullOrWhiteSpace(v) ? v : throw new ArgumentException($"Missing {what}. Run devrpc help.");

    /// <summary>CLI values are JSON when they parse as JSON, otherwise plain strings ("COM4" without quotes works).</summary>
    private static JsonNode? ParseJson(string? text)
    {
        if (text == null) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }

    /// <summary>Minimal argument parser: --name value, --flag, positionals.</summary>
    private sealed class Args
    {
        private readonly List<string> _positional = new();
        private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase) { "follow", "f", "verbose", "full", "delete-extra", "no-restart", "dry-run", "no-values", "send-config" };

        public Args(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                var s = args[i];
                if (s.StartsWith("--") || (s.StartsWith('-') && s.Length == 2 && !char.IsDigit(s[1])))
                {
                    var name = s.TrimStart('-');
                    var eq = name.IndexOf('=');
                    if (eq > 0) _options[name[..eq]] = name[(eq + 1)..];
                    else if (Flags.Contains(name) || i + 1 >= args.Length) _options[name] = null;
                    else _options[name] = args[++i];
                }
                else _positional.Add(s);
            }
        }

        public string? Positional(int i) => i < _positional.Count ? _positional[i] : null;
        public string? Rest(int i) => i < _positional.Count ? string.Join(" ", _positional.Skip(i)) : null;
        public string? Option(string name) => _options.TryGetValue(name, out var v) ? v : null;
        public bool Flag(string name) => _options.ContainsKey(name);
        public int? Int(string name) => int.TryParse(Option(name), out var v) ? v : null;
    }
}

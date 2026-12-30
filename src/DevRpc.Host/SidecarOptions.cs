using System.Text.Json;
using System.Text.Json.Nodes;
using DevRpc.Runtime;

namespace DevRpc.Host;

internal enum RestartPolicy { Never, OnFailure, Always }

/// <summary>devrpc-host settings: command line, then devrpc-host.json, then DEVRPC_* environment variables.</summary>
internal sealed class SidecarOptions
{
    public string Url = "";
    public string Key = "";
    public string Name = "";
    public string? Command;
    public List<string> Args = new();
    public string AppDir = "";
    public string WorkDir = "";
    public string? Service;
    public RestartPolicy Restart = RestartPolicy.Never;
    public bool AllowShell;
    /// <summary>Lets the agent open TCP tunnels from this machine (also allowed with AllowShell).</summary>
    public bool AllowTunnel;
    /// <summary>"none" or "console": forward lines typed in the devrpc-host window to the app's stdin.</summary>
    public string Stdin = "none";
    public bool AutoStart = true;
    public string DataDir = "";
    public int KeepBackups = 10;
    public int StopTimeoutSeconds = 10;
    public Dictionary<string, string> Env = new(StringComparer.OrdinalIgnoreCase);
    public string? ConfigFile;

    public bool ServiceMode => Service != null;

    public const string Usage = """
        devrpc-host — DevRpc sidecar: runs your app, captures its output, receives patches from the agent.

        Usage:
          devrpc-host [options] -- <command> [args...]       launch and supervise a process
          devrpc-host [options] --service <name>             control an existing Windows service / systemd unit

        Options:
          --url <url>            CC server, e.g. https://my-devrpc.azurewebsites.net   (env DEVRPC_URL)
          --key <key>            target (or API) key                                     (env DEVRPC_KEY)
          --name <name>          target name shown to the agent (default: <app>@<machine>) (env DEVRPC_NAME)
          --config <file>        JSON settings (default: devrpc-host.json next to devrpc-host or in the current dir)
          --app-dir <dir>        directory that patches are applied to (default: directory of the app)
          --workdir <dir>        working directory of the app (default: app dir)
          --env KEY=VALUE        extra environment variable for the app (repeatable)
          --restart <policy>     never | on-failure | always   (default never; the agent restarts on demand)
          --no-autostart         do not start the app when devrpc-host starts
          --allow-shell          let the agent run shell commands, read/download files outside the app dir and open tunnels
          --allow-tunnel         let the agent open TCP tunnels from this machine (devrpc tunnel), without shell access
          --stdin console        lines typed in this window go to the app's stdin and are logged as operator notes
          --data-dir <dir>       where backups and the deployment history are kept
          --keep-backups <n>     backups to keep (default 10)
          --stop-timeout <sec>   graceful stop timeout before the process tree is killed (default 10)

        Examples:
          devrpc-host --url https://cc.example.net --key %DEVRPC_KEY% -- dotnet MyApp.dll --port 5000
          devrpc-host --config C:\apps\myapp\devrpc-host.json
        """;

    public static SidecarOptions Parse(string[] argv)
    {
        var o = new SidecarOptions();
        var cli = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var env = new List<string>();
        bool? allowShell = null, autoStart = null, allowTunnel = null;
        int i = 0;
        for (; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a == "--")
            {
                i++;
                break;
            }
            string Next() => i + 1 < argv.Length ? argv[++i] : throw new ArgumentException($"{a} needs a value.");
            switch (a)
            {
                case "--url": case "--key": case "--name": case "--config": case "--app-dir": case "--workdir": case "--service":
                case "--restart": case "--data-dir": case "--keep-backups": case "--stop-timeout":
                    cli[a.TrimStart('-')] = Next();
                    break;
                case "--env": env.Add(Next()); break;
                case "--allow-shell": allowShell = true; break;
                case "--allow-tunnel": allowTunnel = true; break;
                case "--stdin": cli["stdin"] = Next(); break;
                case "--no-autostart": autoStart = false; break;
                case "-h": case "--help": case "/?": throw new HelpRequested();
                default:
                    if (a.StartsWith('-')) throw new ArgumentException($"Unknown option '{a}'.");
                    // First positional argument starts the command (no "--" needed).
                    goto done;
            }
        }
        done:
        var command = argv.Skip(i).ToList();

        // Config file
        JsonObject? file = null;
        var configPath = cli.GetValueOrDefault("config")
                         ?? new[] { Path.Combine(AppContext.BaseDirectory, "devrpc-host.json"), Path.Combine(Environment.CurrentDirectory, "devrpc-host.json") }.FirstOrDefault(File.Exists);
        if (configPath != null)
        {
            if (!File.Exists(configPath)) throw new ArgumentException($"Config file '{configPath}' not found.");
            file = JsonNode.Parse(File.ReadAllText(configPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                   ?? throw new ArgumentException($"{configPath} must contain a JSON object.");
            o.ConfigFile = Path.GetFullPath(configPath);
        }
        var baseDir = o.ConfigFile != null ? Path.GetDirectoryName(o.ConfigFile)! : Environment.CurrentDirectory;

        string? Get(string cliName, string jsonName, string? envName = null)
            => cli.GetValueOrDefault(cliName) ?? Protocol.Json.GetString(file, jsonName) ?? (envName != null ? Environment.GetEnvironmentVariable(envName) : null);

        o.Url = Get("url", "url", "DEVRPC_URL") ?? "";
        o.Key = Get("key", "key", "DEVRPC_KEY") ?? "";
        o.Service = Get("service", "service");

        if (command.Count > 0)
        {
            o.Command = command[0];
            o.Args = command.Skip(1).ToList();
        }
        else if (file?["command"] is JsonNode cmd)
        {
            o.Command = cmd.GetValue<string>();
            // Like appDir: a command with a directory part is relative to the config file, not to the current directory.
            if (!Path.IsPathRooted(o.Command) && (o.Command.Contains('/') || o.Command.Contains('\\')))
                o.Command = Path.GetFullPath(Path.Combine(baseDir, o.Command));
            o.Args = (file["args"] as JsonArray)?.Select(n => n!.GetValue<string>()).ToList() ?? new List<string>();
        }

        if (o.Command == null && o.Service == null) throw new ArgumentException("Nothing to run: give a command after '--' or --service <name>.");
        if (o.Command != null && o.Service != null) throw new ArgumentException("Use either a command or --service, not both.");
        if (string.IsNullOrWhiteSpace(o.Url) || string.IsNullOrWhiteSpace(o.Key)) throw new ArgumentException("--url and --key (or DEVRPC_URL/DEVRPC_KEY) are required.");
        CcConnection.ToWebSocketUri(o.Url); // validates

        var appDir = Get("app-dir", "appDir");
        o.AppDir = Path.GetFullPath(appDir != null ? Path.Combine(baseDir, appDir) : GuessAppDir(o.Command, o.Args, baseDir));
        var workDir = Get("workdir", "workDir");
        o.WorkDir = Path.GetFullPath(workDir != null ? Path.Combine(baseDir, workDir) : o.AppDir);
        if (!Directory.Exists(o.AppDir)) throw new ArgumentException($"App directory '{o.AppDir}' does not exist.");

        var appName = o.Service ?? GuessAppName(o.Command!, o.Args);
        o.Name = AgentConfig.Sanitize(Get("name", "name", "DEVRPC_NAME") ?? appName + "@" + Environment.MachineName);

        var restart = Get("restart", "restart");
        if (restart != null)
        {
            o.Restart = restart.Replace("-", "").ToLowerInvariant() switch
            {
                "never" or "no" => RestartPolicy.Never,
                "onfailure" => RestartPolicy.OnFailure,
                "always" => RestartPolicy.Always,
                _ => throw new ArgumentException($"Unknown restart policy '{restart}'."),
            };
        }
        o.AllowShell = allowShell ?? Protocol.Json.GetBool(file, "allowShell") ?? false;
        o.AllowTunnel = allowTunnel ?? Protocol.Json.GetBool(file, "allowTunnel") ?? false;
        var stdin = (Get("stdin", "stdin") ?? "none").Trim().ToLowerInvariant();
        if (stdin is not ("none" or "console")) throw new ArgumentException($"--stdin must be 'none' or 'console', got '{stdin}'.");
        if (stdin == "console" && o.ServiceMode) throw new ArgumentException("--stdin console needs a launched process, not --service.");
        o.Stdin = stdin;
        o.AutoStart = autoStart ?? Protocol.Json.GetBool(file, "autoStart") ?? true;
        o.KeepBackups = int.TryParse(Get("keep-backups", "keepBackups"), out var kb) ? Math.Max(1, kb) : 10;
        o.StopTimeoutSeconds = int.TryParse(Get("stop-timeout", "stopTimeoutSeconds"), out var st) ? Math.Max(1, st) : 10;

        if (file?["env"] is JsonObject fileEnv)
            foreach (var kv in fileEnv) o.Env[kv.Key] = kv.Value?.ToString() ?? "";
        foreach (var e in env)
        {
            var eq = e.IndexOf('=');
            if (eq <= 0) throw new ArgumentException($"--env expects KEY=VALUE, got '{e}'.");
            o.Env[e[..eq]] = e[(eq + 1)..];
        }

        var dataDir = Get("data-dir", "dataDir");
        if (dataDir != null) o.DataDir = Path.GetFullPath(Path.Combine(baseDir, dataDir));
        else
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            o.DataDir = string.IsNullOrEmpty(local)
                ? Path.Combine(AppContext.BaseDirectory, "devrpc-data", o.Name)
                : Path.Combine(local, "DevRpc", "host", o.Name);
        }
        Directory.CreateDirectory(o.DataDir);
        if (IsInside(o.DataDir, o.AppDir)) throw new ArgumentException("--data-dir must not be inside the app directory (backups would be patched over).");
        return o;
    }

    private static string GuessAppDir(string? command, List<string> args, string baseDir)
    {
        if (command == null) return baseDir;
        foreach (var a in args.Prepend(command))
        {
            if (!(a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(baseDir, a)))) continue;
            var full = Path.GetFullPath(Path.Combine(baseDir, a));
            if (File.Exists(full)) return Path.GetDirectoryName(full)!;
        }
        return baseDir;
    }

    private static string GuessAppName(string command, List<string> args)
    {
        var dll = args.FirstOrDefault(a => a.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        var name = Path.GetFileNameWithoutExtension(Path.GetFileName(command).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                                                      || Path.GetFileName(command).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? dll ?? command
            : command);
        return name;
    }

    public static bool IsInside(string path, string dir)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.Equals(root, cmp) || full.StartsWith(root + Path.DirectorySeparatorChar, cmp);
    }

    /// <summary>
    /// Like <see cref="IsInside"/>, but also follows symbolic links and junctions on the way from <paramref name="dir"/>
    /// to <paramref name="path"/>: a link inside the app directory must not lead outside it.
    /// </summary>
    public static bool IsInsideReal(string path, string dir)
    {
        if (!IsInside(path, dir)) return false;
        var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rel = Path.GetRelativePath(root, Path.GetFullPath(path));
        var current = root;
        foreach (var part in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists) break; // the rest does not exist yet, so it cannot be a link
            if (info.LinkTarget == null) continue;
            var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            if (target == null || !IsInside(target, root)) return false;
        }
        return true;
    }

    public JsonObject Describe() => new()
    {
        ["mode"] = ServiceMode ? "service" : "exec",
        ["command"] = Command != null ? string.Join(" ", new[] { Command }.Concat(Args.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a))) : null,
        ["service"] = Service,
        ["appDir"] = AppDir,
        ["workDir"] = WorkDir,
        ["restart"] = Restart.ToString(),
        ["allowShell"] = AllowShell,
        ["allowTunnel"] = AllowTunnel || AllowShell,
        ["stdin"] = Stdin,
        ["dataDir"] = DataDir,
    };
}

internal sealed class HelpRequested : Exception;

using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using DevRpc.Protocol;
using DevRpc.Runtime;
using Microsoft.Extensions.Hosting;

namespace DevRpc.Host;

/// <summary>Connects to the CC server as the "host" endpoint of the target and serves its operations.</summary>
internal sealed class Sidecar : BackgroundService
{
    private readonly SidecarOptions _o;
    private readonly LogBuffer _logs = new(20000);
    private readonly string _instanceId = Guid.NewGuid().ToString("N"); // 128 bits: proves "same process" on reconnect
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private readonly IAppControl _app;
    private readonly Deployer _deployer;
    private readonly Uploader _uploader;
    private CcConnection? _conn;

    public static readonly string Version =
        typeof(Sidecar).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    public Sidecar(SidecarOptions options)
    {
        _o = options;
        _app = options.ServiceMode ? new ServiceApp(options, Emit) : new ExecApp(options, _instanceId, Emit);
        _deployer = new Deployer(options, _app, Emit);
        _uploader = new Uploader(options, Emit);
    }

    private void Emit(LogEntry e)
    {
        if (e.Ts == default) e.Ts = DateTimeOffset.Now;
        e.Origin = EndpointKinds.Host;
        e.Instance = _instanceId;
        _logs.Add(e);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Console.WriteLine($"[devrpc-host] {Version} '{_o.Name}' → {_o.Url} ({(_o.ServiceMode ? "service " + _o.Service : "exec")}, app dir {_o.AppDir})");
        _conn = new CcConnection(_o.Url, _o.Key, Hello, HandleAsync, _logs);
        _conn.StateChanged += connected => Console.WriteLine("[devrpc-host] " + (connected ? "connected to CC server" : "disconnected from CC server"));
        _conn.Start();
        Emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "host", Message = $"devrpc-host {Version} started on {Environment.MachineName} ({_o.Describe()["mode"]}, app dir {_o.AppDir})" });

        if (_o.Stdin == "console") StartOperatorInput();

        if (_o.AutoStart && !_app.IsRunning)
        {
            try { await _app.StartAsync(stoppingToken); }
            catch (Exception ex)
            {
                Emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Error, Source = "host", Message = "could not start the app: " + ex.Message });
                Console.Error.WriteLine("[devrpc-host] could not start the app: " + ex.Message);
            }
        }

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// --stdin console: every line typed in this window goes to the app's stdin and into the timeline as an
    /// operator note (with this machine's time), so the agent sees it even if the app does not read stdin.
    /// </summary>
    private void StartOperatorInput()
    {
        try { if (Console.IsInputRedirected) Console.InputEncoding = new System.Text.UTF8Encoding(false); } catch { }
        var thread = new Thread(() =>
        {
            Console.WriteLine("[devrpc-host] Type a note and press Enter: it goes to the app and is logged as an operator note.");
            while (true)
            {
                string? line;
                try { line = Console.ReadLine(); }
                catch { return; }
                if (line == null) return; // no console (service) or input closed
                if (line.Trim().Length == 0) continue;
                var delivered = (_app as ExecApp)?.WriteStdin(line) ?? false;
                Emit(new LogEntry
                {
                    Type = EntryTypes.Operator,
                    Level = Levels.Info,
                    Source = "operator",
                    Message = line,
                    Data = new JsonObject { ["machine"] = Environment.MachineName, ["deliveredToApp"] = delivered },
                });
                Console.WriteLine("[devrpc-host] operator note logged" + (delivered ? "" : " (the app is not running, so it did not receive it)"));
            }
        })
        { IsBackground = true, Name = "devrpc-operator-input" };
        thread.Start();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_o.ServiceMode && _app.IsRunning)
        {
            Emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "host", Message = "devrpc-host stopping; stopping the app" });
            try { await _app.StopAsync(CancellationToken.None); } catch { }
        }
        Emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "host", Message = "devrpc-host stopped" });
        if (_conn != null) await _conn.StopAsync(TimeSpan.FromSeconds(3));
        (_app as IDisposable)?.Dispose();
        await base.StopAsync(cancellationToken);
    }

    private HelloInfo Hello()
    {
        var caps = _o.Describe();
        caps["version"] = Version;
        return new HelloInfo
        {
            Kind = EndpointKinds.Host,
            Name = _o.Name,
            InstanceId = _instanceId,
            Machine = Environment.MachineName,
            User = Environment.UserName,
            Os = RuntimeInformation.OSDescription,
            Runtime = RuntimeInformation.FrameworkDescription,
            Arch = RuntimeInformation.ProcessArchitecture.ToString(),
            Pid = Environment.ProcessId,
            ProcessName = "devrpc-host",
            AppVersion = Version,
            DevRpcVersion = Version,
            WorkingDirectory = Environment.CurrentDirectory,
            StartedAt = _startedAt,
            Capabilities = caps,
        };
    }

    private async Task<JsonNode?> HandleAsync(string op, JsonObject args, CancellationToken ct)
    {
        switch (op)
        {
            case Ops.Ping:
                return new JsonObject { ["pong"] = true };
            case Ops.Status:
                return StatusJson();
            case Ops.Start:
                return await _deployer.ExclusiveAsync(() => _app.StartAsync(CancellationToken.None), ct);
            case Ops.Stop:
                return await _deployer.ExclusiveAsync(() => _app.StopAsync(CancellationToken.None), ct);
            case Ops.Restart:
                return await _deployer.ExclusiveAsync(async () =>
                {
                    await _app.StopAsync(CancellationToken.None);
                    return await _app.StartAsync(CancellationToken.None);
                }, ct);
            case Ops.Manifest:
                return await Task.Run(() => _deployer.Manifest(args), ct);
            case Ops.Deploy:
                return await _deployer.DeployAsync(args, ct);
            case Ops.Rollback:
                return await _deployer.RollbackAsync(args, ct);
            case Ops.Deployments:
                return _deployer.List();
            case Ops.Shell:
                return await Shell.RunAsync(_o, args, ct);
            case Ops.ListFiles:
                return Files.List(_o, args);
            case Ops.ReadFile:
                return await Files.ReadAsync(_o, args, ct);
            case Ops.Upload:
                return await _uploader.StartAsync(args, ct);
            case Ops.Tunnel:
                return await Tunnels.OpenAsync(_o, args, ct);
            default:
                throw new RpcException($"Unknown operation '{op}' for a host endpoint.");
        }
    }

    private JsonObject StatusJson()
    {
        var o = _o.Describe();
        o["version"] = Version;
        o["hostPid"] = Environment.ProcessId;
        o["hostUptime"] = (DateTimeOffset.Now - _startedAt).ToString(@"d\.hh\:mm\:ss");
        o["app"] = _app.Status();
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(_o.AppDir)!);
            o["diskFreeGb"] = Math.Round(drive.AvailableFreeSpace / 1073741824.0, 1);
        }
        catch { }
        return o;
    }
}

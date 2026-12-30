using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.Json.Nodes;
using DevRpc.Protocol;
using DevRpc.Runtime;

namespace DevRpc.Host;

/// <summary>Starts/stops the supervised app: a child process (exec mode) or an OS service (service mode).</summary>
internal interface IAppControl
{
    bool IsRunning { get; }
    Task<JsonObject> StartAsync(CancellationToken ct);
    Task<JsonObject> StopAsync(CancellationToken ct);
    JsonObject Status();
}

/// <summary>Launches the app as a child process, captures stdout/stderr and applies the restart policy.</summary>
internal sealed class ExecApp : IAppControl, IDisposable
{
    private readonly SidecarOptions _o;
    private readonly Action<LogEntry> _emit;
    private readonly string _hostInstanceId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConsoleLogParser _out;
    private readonly ConsoleLogParser _err;
    private readonly Timer _tick;
    private Process? _proc;
    private bool _wantRunning;
    private DateTimeOffset? _startedAt;
    private int? _lastExitCode;
    private DateTimeOffset? _lastExitAt;
    private int _starts;
    private int _crashStreak;
    private CancellationTokenSource? _restartCts;
    private Process? _expectedExit;
    private StreamWriter? _stdin;
    private readonly object _stdinLock = new();

    /// <summary>Writes a line to the running app's stdin (only with --stdin console). False when nothing received it.</summary>
    public bool WriteStdin(string line)
    {
        lock (_stdinLock)
        {
            if (_stdin == null || !IsRunning) return false;
            try
            {
                _stdin.WriteLine(line);
                return true;
            }
            catch (IOException) { return false; } // the app closed its stdin or exited
            catch (ObjectDisposedException) { return false; }
        }
    }

    public ExecApp(SidecarOptions options, string hostInstanceId, Action<LogEntry> emit)
    {
        _o = options;
        _hostInstanceId = hostInstanceId;
        _emit = emit;
        _out = new ConsoleLogParser(EndpointKinds.Host, "stdout", Levels.Info, emit);
        _err = new ConsoleLogParser(EndpointKinds.Host, "stderr", Levels.Error, emit);
        _tick = new Timer(_ => { _out.Tick(); _err.Tick(); }, null, 100, 100);
    }

    public bool IsRunning
    {
        get
        {
            var p = _proc;
            try { return p != null && !p.HasExited; } catch { return false; }
        }
    }

    public async Task<JsonObject> StartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _restartCts?.Cancel();
            _wantRunning = true;
            if (IsRunning) return Status("already running");
            StartProcess();
            return Status("started");
        }
        finally { _gate.Release(); }
    }

    private void StartProcess()
    {
        var psi = new ProcessStartInfo(_o.Command!)
        {
            WorkingDirectory = _o.WorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // --stdin console: the operator's lines are written to the app (UTF-8; DevRpc in the app reads stdin as UTF-8).
            RedirectStandardInput = _o.Stdin == "console",
        };
        if (psi.RedirectStandardInput) psi.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var a in _o.Args) psi.ArgumentList.Add(a);
        foreach (var kv in _o.Env) psi.Environment[kv.Key] = kv.Value;
        psi.Environment["DEVRPC_URL"] = _o.Url;
        psi.Environment["DEVRPC_KEY"] = _o.Key;
        psi.Environment["DEVRPC_NAME"] = _o.Name;
        psi.Environment["DEVRPC_HOSTED"] = "1";
        psi.Environment["DEVRPC_HOST_INSTANCE"] = _hostInstanceId;
        // Colored console output is noise in captured logs.
        psi.Environment["DOTNET_SYSTEM_CONSOLE_ALLOW_ANSI_COLOR_REDIRECTION"] = "0";

        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Exited += (_, _) => OnExited(p);
        if (!p.Start()) throw new InvalidOperationException("Process.Start returned false.");
        _proc = p;
        _stdin = psi.RedirectStandardInput ? p.StandardInput : null;
        if (_stdin != null) _stdin.AutoFlush = true;
        _startedAt = DateTimeOffset.Now;
        _starts++;
        _ = PumpAsync(p.StandardOutput.BaseStream, _out, Console.Out);
        _ = PumpAsync(p.StandardError.BaseStream, _err, Console.Error);
        Lifecycle(Levels.Info, $"app started: pid {p.Id}: {_o.Describe()["command"]}");
    }

    private void OnExited(Process p)
    {
        // A stop requested by devrpc-host is reported by StopAsync, in order; only unexpected exits are handled here.
        if (ReferenceEquals(p, Volatile.Read(ref _expectedExit))) return;
        int code;
        try { code = p.ExitCode; } catch { code = -1; }
        var ranFor = _startedAt.HasValue ? DateTimeOffset.Now - _startedAt.Value : TimeSpan.Zero;
        _lastExitCode = code;
        _lastExitAt = DateTimeOffset.Now;
        // Let the output pumps drain (crash output) before reporting.
        Thread.Sleep(200);
        _out.Flush();
        _err.Flush();
        Lifecycle(code == 0 ? Levels.Info : Levels.Error, $"app exited by itself with code {code} (0x{code:X8}) after {ranFor:hh\\:mm\\:ss\\.f}");
        if (!ReferenceEquals(p, _proc)) return; // an old process; a newer one is already running

        bool restart = _wantRunning && (_o.Restart == RestartPolicy.Always || (_o.Restart == RestartPolicy.OnFailure && code != 0));
        if (!restart)
        {
            _wantRunning = false;
            return;
        }
        _crashStreak = ranFor < TimeSpan.FromSeconds(30) ? _crashStreak + 1 : 0;
        var delay = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(_crashStreak, 6))));
        Lifecycle(Levels.Warn, $"restarting in {delay.TotalSeconds:0} s (restart policy {_o.Restart})");
        var cts = _restartCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token);
                await _gate.WaitAsync(cts.Token);
                try { if (_wantRunning && !IsRunning) StartProcess(); }
                finally { _gate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Lifecycle(Levels.Error, "restart failed: " + ex.Message); }
        });
    }

    public async Task<JsonObject> StopAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _restartCts?.Cancel();
            _wantRunning = false;
            var p = _proc;
            if (p == null || !IsRunning) return Status("not running");
            Volatile.Write(ref _expectedExit, p);
            var ranFor = _startedAt.HasValue ? DateTimeOffset.Now - _startedAt.Value : TimeSpan.Zero;
            var how = await StopProcessAsync(p, TimeSpan.FromSeconds(_o.StopTimeoutSeconds));
            int code;
            try { code = p.ExitCode; } catch { code = -1; }
            _lastExitCode = code;
            _lastExitAt = DateTimeOffset.Now;
            await Task.Delay(200, CancellationToken.None); // drain output
            _out.Flush();
            _err.Flush();
            Lifecycle(how == "graceful" ? Levels.Info : Levels.Warn, $"app stopped ({how}), exit code {code}, ran for {ranFor:hh\\:mm\\:ss\\.f}");
            return Status("stopped (" + how + ")");
        }
        finally { _gate.Release(); }
    }

    private async Task<string> StopProcessAsync(Process p, TimeSpan timeout)
    {
        string how = "graceful";
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow();
                else SendCtrlC(p.Id);
            }
            else
            {
                Native.kill(p.Id, Native.SIGTERM);
            }
        }
        catch (Exception ex)
        {
            Lifecycle(Levels.Warn, "graceful stop signal failed: " + ex.Message);
        }

        using var cts = new CancellationTokenSource(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            how = $"killed after {timeout.TotalSeconds:0} s";
            try { p.Kill(entireProcessTree: true); } catch { }
            try { await p.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        }
        return how;
    }

    /// <summary>Sends Ctrl+C to a console process via a short-lived helper (console attach is process-wide).</summary>
    private void SendCtrlC(int pid)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("cannot locate devrpc-host executable");
        var psi = new ProcessStartInfo(self) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // Running as "dotnet devrpc-host.dll": pass the dll first.
        // (Never true for the single-file build, where the host is its own executable.)
        var entry = Path.Combine(AppContext.BaseDirectory, "devrpc-host.dll");
        if (Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase) && File.Exists(entry)) psi.ArgumentList.Add(entry);
        psi.ArgumentList.Add("--send-ctrl-c");
        psi.ArgumentList.Add(pid.ToString(CultureInfo.InvariantCulture));
        using var helper = Process.Start(psi)!;
        helper.WaitForExit(5000);
    }

    public JsonObject Status() => Status(null);

    private JsonObject Status(string? action)
    {
        var p = _proc;
        var running = IsRunning;
        var o = new JsonObject
        {
            ["running"] = running,
            ["pid"] = running ? p!.Id : null,
            ["startedAt"] = running ? _startedAt?.ToString("o") : null,
            ["uptime"] = running && _startedAt.HasValue ? (DateTimeOffset.Now - _startedAt.Value).ToString(@"d\.hh\:mm\:ss") : null,
            ["starts"] = _starts,
            ["lastExitCode"] = _lastExitCode,
            ["lastExitAt"] = _lastExitAt?.ToString("o"),
            ["restartPolicy"] = _o.Restart.ToString(),
        };
        if (action != null) o["action"] = action;
        return o;
    }

    private async Task PumpAsync(Stream stream, ConsoleLogParser parser, TextWriter echo)
    {
        var buffer = new byte[16 * 1024];
        var line = new MemoryStream();
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (buffer[i] == (byte)'\n')
                    {
                        Emit(line, parser, echo);
                        line.SetLength(0);
                    }
                    else if (line.Length < 64 * 1024) line.WriteByte(buffer[i]);
                }
            }
        }
        catch { }
        if (line.Length > 0) Emit(line, parser, echo);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Encoding Oem = GetOemEncoding();

    private static Encoding GetOemEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch { return Encoding.Latin1; }
    }

    /// <summary>Child output is UTF-8 unless the app writes in the console's OEM code page (Windows default): detect per line.</summary>
    private void Emit(MemoryStream line, ConsoleLogParser parser, TextWriter echo)
    {
        var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
        string text;
        try { text = StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { text = Oem.GetString(bytes); }
        text = text.TrimEnd('\r');
        try { echo.WriteLine(text); } catch { }
        if (text.StartsWith("[DevRpc] ", StringComparison.Ordinal))
        {
            // The in-process agent's own diagnostics (e.g. it cannot reach the CC server).
            _emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Warn, Source = "devrpc", Message = "app agent: " + text[9..] });
            return;
        }
        parser.Line(text);
    }

    private void Lifecycle(string level, string message)
    {
        _emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = level, Source = "host", Message = message });
        Console.WriteLine("[devrpc-host] " + message);
    }

    public void Dispose()
    {
        _tick.Dispose();
    }
}

/// <summary>Controls an existing Windows service or systemd unit.</summary>
#pragma warning disable CA1416 // ServiceController calls are guarded by OperatingSystem.IsWindows()
internal sealed class ServiceApp : IAppControl
{
    private readonly SidecarOptions _o;
    private readonly Action<LogEntry> _emit;

    public ServiceApp(SidecarOptions options, Action<LogEntry> emit)
    {
        _o = options;
        _emit = emit;
    }

    public bool IsRunning => State() == "running";

    public async Task<JsonObject> StartAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            using var sc = new ServiceController(_o.Service!);
            if (sc.Status != ServiceControllerStatus.Running)
            {
                sc.Start();
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60)), ct);
            }
        }
        else await Systemctl("start", ct);
        _emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "host", Message = $"service {_o.Service} started" });
        return Status();
    }

    public async Task<JsonObject> StopAsync(CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            using var sc = new ServiceController(_o.Service!);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(Math.Max(30, _o.StopTimeoutSeconds * 3))), ct);
            }
        }
        else await Systemctl("stop", ct);
        _emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "host", Message = $"service {_o.Service} stopped" });
        return Status();
    }

    public JsonObject Status() => new() { ["service"] = _o.Service, ["state"] = State(), ["running"] = IsRunning };

    private string State()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var sc = new ServiceController(_o.Service!);
                return sc.Status.ToString().ToLowerInvariant();
            }
            var psi = new ProcessStartInfo("systemctl", new[] { "is-active", _o.Service! }) { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var s = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return s == "active" ? "running" : s;
        }
        catch (Exception ex) { return "unknown (" + ex.Message + ")"; }
    }

    private async Task Systemctl(string verb, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("systemctl", new[] { verb, _o.Service! }) { RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        var err = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        if (p.ExitCode != 0) throw new RpcException($"systemctl {verb} {_o.Service} failed: {err.Trim()}");
    }
}

#pragma warning restore CA1416

internal static class Native
{
    public const int SIGTERM = 15;

    [DllImport("libc", SetLastError = true)]
    public static extern int kill(int pid, int sig);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    /// <summary>
    /// "Ignore Ctrl+C" is inherited by child processes. When devrpc-host itself was started with it set
    /// (background jobs, some service wrappers), the app would ignore our graceful-stop Ctrl+C. Clear it so
    /// children start with normal Ctrl+C processing.
    /// </summary>
    public static void EnableCtrlCForChildren()
    {
        if (OperatingSystem.IsWindows()) SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    /// <summary>Helper mode (devrpc-host --send-ctrl-c PID): attach to the target's console and raise Ctrl+C there.</summary>
    public static int SendCtrlC(int pid)
    {
        FreeConsole();
        if (!AttachConsole((uint)pid)) return 2;
        SetConsoleCtrlHandler(IntPtr.Zero, true); // ignore it ourselves
        var ok = GenerateConsoleCtrlEvent(0, 0);
        Thread.Sleep(100);
        FreeConsole();
        return ok ? 0 : 3;
    }
}

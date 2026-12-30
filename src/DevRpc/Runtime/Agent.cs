using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>The in-process agent: one per process. Inert until configured.</summary>
    internal static class Agent
    {
        private const int StateNone = 0, StateStarted = 1, StateStopped = 2;

        private static readonly object Lock = new object();
        private static int s_state;
        private static int s_autoTried;
        private static int s_ticking;
        private static int s_watching;
        private static int s_tickCount;
        private static AgentConfig? s_config;
        private static CcConnection? s_conn;
        private static Timer? s_timer;
        private static bool s_exitHooked;

        public static readonly LogBuffer Buffer = new LogBuffer(20000);
        public static readonly string InstanceId = Guid.NewGuid().ToString("N"); // 128 bits: proves "same process" on reconnect
        public static readonly DateTimeOffset ProcessStart = GetProcessStart();

        public static bool Started => Volatile.Read(ref s_state) == StateStarted;

        public static AgentConfig? Config => s_config;

        public static bool IsConnected => s_conn?.IsConnected ?? false;

        public static string Version { get; } =
            typeof(Agent).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
            ?? typeof(Agent).Assembly.GetName().Version?.ToString() ?? "?";

        // ------------------------------------------------------------------------------ lifecycle

        /// <summary>Called from module initializers injected by the weaver.</summary>
        public static void RegisterModule(RuntimeTypeHandle anyType)
        {
            try
            {
                var t = Type.GetTypeFromHandle(anyType);
                if (t != null) Catalog.Register(t.Assembly);
            }
            catch { }
            TryAutoStart();
        }

        public static void TryAutoStart()
        {
            if (Interlocked.Exchange(ref s_autoTried, 1) == 1) return;
            try
            {
                var cfg = AgentConfig.Load();
                if (cfg != null) Start(cfg);
            }
            catch (Exception ex)
            {
                SelfLog.Write("auto-start failed: " + ex.Message);
            }
        }

        public static void StartExplicit(string url, string key, string? name)
        {
            try
            {
                var cfg = AgentConfig.Load(url, key, name);
                if (cfg == null)
                {
                    SelfLog.Write("not started: URL/key missing or DEVRPC_DISABLED is set.");
                    return;
                }
                if (Started)
                {
                    SelfLog.Write("already running as '" + s_config?.Name + "'; Start() ignored.");
                    return;
                }
                Start(cfg);
            }
            catch (Exception ex)
            {
                SelfLog.Write("start failed: " + ex.Message);
            }
        }

        private static void Start(AgentConfig cfg)
        {
            lock (Lock)
            {
                if (s_state == StateStarted) return;
                s_config = cfg;
                if (cfg.Console.HasValue) CaptureSettings.Console = cfg.Console.Value;
                if (cfg.LogLevel != null) CaptureSettings.MinLevel = Levels.Normalize(cfg.LogLevel);
                if (cfg.FirstChance.HasValue) CaptureSettings.FirstChance = cfg.FirstChance.Value;
                // Under devrpc-host the sidecar already captures stdout/stderr (including crash output).
                if (cfg.Hosted) CaptureSettings.Console = false;

                Buffer.Filter = Accept;
                Volatile.Write(ref s_state, StateStarted);
                SelfLog.Hosted = cfg.Hosted;
                AgentConfig.ScrubEnvironment();

                if (!cfg.Hosted) ConsoleCapture.Install();
                else UseUtf8ConsoleWhenRedirected();
                TraceCapture.Install();
                LoggingEventListener.Install();
                ExceptionCapture.Install();

                s_conn = new CcConnection(cfg.Url, cfg.Key, Hello, Operations.HandleAsync, Buffer);
                s_conn.StateChanged += connected =>
                {
                    if (connected) Listeners.ApplyStartupListeners();
                };
                s_timer = new Timer(Tick, null, 100, 100);
                if (!s_exitHooked)
                {
                    s_exitHooked = true;
                    AppDomain.CurrentDomain.ProcessExit += (_, __) => OnProcessExit();
                    Catalog.Changed += OnCatalogChanged;
                }

                Emit(new LogEntry
                {
                    Type = EntryTypes.Lifecycle,
                    Level = Levels.Info,
                    Source = "devrpc",
                    Message = "DevRpc " + Version + " started in " + AppName() + " (pid " + CurrentPid() + ") as '" + cfg.Name + "'" + (cfg.Hosted ? ", hosted by devrpc-host" : ""),
                });
                s_conn.Start();
                Task.Run(() =>
                {
                    try
                    {
                        Catalog.ScanLoaded();
                        Listeners.ApplyStartupListeners();
                    }
                    catch (Exception ex) { SelfLog.Write("catalog scan failed: " + ex.Message); }
                });
            }
        }

        public static void Stop()
        {
            CcConnection? conn;
            lock (Lock)
            {
                if (s_state != StateStarted) return;
                Emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "devrpc", Message = "DevRpc stopped by the application." });
                Listeners.StopAll();
                conn = s_conn;
                s_conn = null;
                s_timer?.Dispose();
                s_timer = null;
                TraceCapture.Uninstall();
                LoggingEventListener.Uninstall();
            }
            try { conn?.StopAsync(TimeSpan.FromSeconds(2)).Wait(TimeSpan.FromSeconds(3)); } catch { }
            Volatile.Write(ref s_state, StateStopped);
        }

        private static void OnCatalogChanged()
        {
            if (!Started) return;
            s_conn?.NotifyCatalogChanged();
            Task.Run(() =>
            {
                try { Listeners.ApplyStartupListeners(); } catch { }
            });
        }

        private static void OnProcessExit()
        {
            if (!Started) return;
            Emit(new LogEntry { Type = EntryTypes.Lifecycle, Level = Levels.Info, Source = "devrpc", Message = "Process exiting (exit code " + Environment.ExitCode + ")." });
            FlushBeforeExit(TimeSpan.FromSeconds(2));
        }

        public static void FlushBeforeExit(TimeSpan timeout)
        {
            try
            {
                ConsoleCapture.Flush();
                s_conn?.FlushAsync(timeout).Wait(timeout + TimeSpan.FromMilliseconds(500));
            }
            catch { }
        }

        private static void Tick(object? state)
        {
            if (Interlocked.Exchange(ref s_ticking, 1) == 1) return;
            try
            {
                ConsoleCapture.Tick();
                if (++s_tickCount % 3 == 0) Tracing.Tick();
                // Value watches may wait for a UI thread: never let them hold up the rest of the timer.
                if (Interlocked.CompareExchange(ref s_watching, 1, 0) == 0)
                {
                    Task.Run(() =>
                    {
                        try { Listeners.Tick(); }
                        catch (Exception ex) { SelfLog.Write("watch: " + ex.Message); }
                        finally { Volatile.Write(ref s_watching, 0); }
                    });
                }
            }
            catch (Exception ex)
            {
                SelfLog.Write("timer: " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref s_ticking, 0);
            }
        }

        // -------------------------------------------------------------------------------- logging

        public static void Emit(LogEntry entry)
        {
            if (!Started || entry == null) return;
            if (entry.Ts == default) entry.Ts = DateTimeOffset.Now;
            entry.Origin = EndpointKinds.App;
            entry.Instance = InstanceId;
            Buffer.Add(entry);
        }

        public static void Log(string level, string message, Exception? exception, object? data)
        {
            if (!Started) return;
            JsonNode? dump = null;
            if (data != null)
            {
                using (Tracing.Suppress()) dump = Dumper.Dump(data, 4);
            }
            Emit(new LogEntry
            {
                Type = EntryTypes.Log,
                Level = level,
                Source = "api",
                Message = message ?? "",
                Exception = exception?.ToString(),
                Data = dump,
                Thread = Thread.CurrentThread.ManagedThreadId,
            });
        }

        private static bool Accept(LogEntry e)
        {
            if (e.Type != EntryTypes.Log) return true;
            return Levels.Rank(e.Level) >= Levels.Rank(CaptureSettings.MinLevel);
        }

        // -------------------------------------------------------------------------------- hello

        private static HelloInfo Hello()
        {
            var cfg = s_config!;
            var entry = Assembly.GetEntryAssembly();
            return new HelloInfo
            {
                Kind = EndpointKinds.App,
                Name = cfg.Name,
                InstanceId = InstanceId,
                Machine = Safe(() => Environment.MachineName),
                User = Safe(() => Environment.UserName),
                Os = Safe(() => RuntimeInformation.OSDescription),
                Runtime = Safe(() => RuntimeInformation.FrameworkDescription),
                Arch = Safe(() => RuntimeInformation.ProcessArchitecture.ToString()),
                Pid = CurrentPid(),
                ProcessName = SafeProcessName(),
                AppVersion = entry == null ? null : entry.GetName().Name + " " + (entry.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? entry.GetName().Version?.ToString()),
                DevRpcVersion = Version,
                WorkingDirectory = Safe(() => Environment.CurrentDirectory),
                StartedAt = ProcessStart,
                Hosted = cfg.Hosted,
                HostInstanceId = cfg.HostInstanceId,
            };
        }

        internal static int CurrentPid()
        {
#if NET
            return Environment.ProcessId;
#else
            try { return Process.GetCurrentProcess().Id; } catch { return 0; }
#endif
        }

        /// <summary>
        /// Under devrpc-host stdout is a pipe that the sidecar decodes as UTF-8. .NET on Windows would otherwise
        /// write in the console's OEM code page and characters such as å, ä, ö and → would be lost.
        /// </summary>
        private static void UseUtf8ConsoleWhenRedirected()
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Console.IsOutputRedirected && Console.OutputEncoding.CodePage != 65001)
                    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            }
            catch { }
            try
            {
                // devrpc-host --stdin console forwards the operator's lines as UTF-8.
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Console.IsInputRedirected && Console.InputEncoding.CodePage != 65001)
                    Console.InputEncoding = new System.Text.UTF8Encoding(false);
            }
            catch { }
        }

        /// <summary>Entry assembly name ("MyApp"), falling back to the process name ("dotnet").</summary>
        internal static string AppName()
        {
            try { return Assembly.GetEntryAssembly()?.GetName().Name ?? SafeProcessName(); }
            catch { return SafeProcessName(); }
        }

        internal static string SafeProcessName()
        {
            try { return Process.GetCurrentProcess().ProcessName; } catch { return "?"; }
        }

        private static string? Safe(Func<string> f)
        {
            try { return f(); } catch { return null; }
        }

        private static DateTimeOffset GetProcessStart()
        {
            try { return new DateTimeOffset(Process.GetCurrentProcess().StartTime); }
            catch { return DateTimeOffset.Now; }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>Runtime-adjustable capture settings ("configure" operation).</summary>
    internal static class CaptureSettings
    {
        public static volatile string MinLevel = Levels.Debug;
        public static volatile bool Console = true;
        public static volatile bool ILogger = true;
        public static volatile string ILoggerLevel = Levels.Debug;
        public static volatile bool Trace = true;
        public static volatile bool FirstChance;

        public static JsonObject ToJson() => new JsonObject
        {
            ["minLevel"] = MinLevel,
            ["console"] = Console,
            ["ilogger"] = ILogger,
            ["iloggerLevel"] = ILoggerLevel,
            ["trace"] = Trace,
            ["firstChance"] = FirstChance,
        };
    }

    // ------------------------------------------------------------------------------------- console

    /// <summary>Tees Console.Out/Console.Error into the timeline while still writing to the real console.</summary>
    internal static class ConsoleCapture
    {
        private static readonly object Lock = new object();
        private static TeeWriter? s_out;
        private static TeeWriter? s_err;
        private static ConsoleLogParser? s_outParser;
        private static ConsoleLogParser? s_errParser;

        public static void Install()
        {
            lock (Lock)
            {
                if (s_out != null) return;
                try
                {
                    var origOut = System.Console.Out;
                    var origErr = System.Console.Error;
                    SelfLog.UseWriter(origErr);
                    s_outParser = new ConsoleLogParser(EndpointKinds.App, "console", Levels.Info, Agent.Emit);
                    s_errParser = new ConsoleLogParser(EndpointKinds.App, "stderr", Levels.Error, Agent.Emit);
                    s_out = new TeeWriter(origOut, s_outParser, isError: false);
                    s_err = new TeeWriter(origErr, s_errParser, isError: true);
                    System.Console.SetOut(TextWriter.Synchronized(s_out));
                    System.Console.SetError(TextWriter.Synchronized(s_err));
                }
                catch (Exception ex)
                {
                    SelfLog.Write("console capture unavailable: " + ex.Message);
                }
            }
        }

        public static void Tick()
        {
            s_outParser?.Tick();
            s_errParser?.Tick();
        }

        public static void Flush()
        {
            s_out?.FlushLine();
            s_err?.FlushLine();
            s_outParser?.Flush();
            s_errParser?.Flush();
        }

        private sealed class TeeWriter : TextWriter
        {
            private TextWriter _inner;
            private readonly ConsoleLogParser _parser;
            private readonly bool _isError;
            private readonly StringBuilder _line = new StringBuilder();
            private Encoding? _consoleEncoding;

            public TeeWriter(TextWriter inner, ConsoleLogParser parser, bool isError)
            {
                _inner = inner;
                _parser = parser;
                _isError = isError;
                try { _consoleEncoding = System.Console.OutputEncoding; } catch { }
            }

            public override Encoding Encoding => _inner.Encoding;

            public override IFormatProvider FormatProvider => _inner.FormatProvider;

            public override string NewLine
            {
                get => _inner.NewLine;
#pragma warning disable CS8765
                set => _inner.NewLine = value;
#pragma warning restore CS8765
            }

            /// <summary>
            /// Console.SetOut marks the stream as redirected, so a later Console.OutputEncoding change would no longer
            /// rebuild the console writer. Rebuild our inner writer ourselves to keep åäö etc. correct.
            /// </summary>
            private TextWriter Inner
            {
                get
                {
                    try
                    {
                        var enc = System.Console.OutputEncoding;
                        if (!ReferenceEquals(enc, _consoleEncoding) && _consoleEncoding != null && enc.CodePage != _consoleEncoding.CodePage)
                        {
                            _consoleEncoding = enc;
                            _inner.Flush();
                            var stream = _isError ? System.Console.OpenStandardError() : System.Console.OpenStandardOutput();
                            _inner = new StreamWriter(stream, new UTF8OrConsoleEncoding(enc).Value, 256) { AutoFlush = true };
                        }
                        else _consoleEncoding = enc;
                    }
                    catch { }
                    return _inner;
                }
            }

            public override void Write(char value)
            {
                Inner.Write(value);
                Capture(value);
            }

            public override void Write(string? value)
            {
                Inner.Write(value);
                if (value == null) return;
                foreach (var c in value) Capture(c);
            }

            public override void Write(char[] buffer, int index, int count)
            {
                Inner.Write(buffer, index, count);
                for (int i = index; i < index + count; i++) Capture(buffer[i]);
            }

            public override void WriteLine(string? value)
            {
                Inner.WriteLine(value);
                if (value != null) foreach (var c in value) Capture(c);
                Capture('\n');
            }

            public override void Flush() => _inner.Flush();

            private void Capture(char c)
            {
                if (!CaptureSettings.Console || !Agent.Started) return;
                if (c == '\n')
                {
                    FlushLine();
                    return;
                }
                if (_line.Length < 32000) _line.Append(c);
            }

            public void FlushLine()
            {
                if (_line.Length == 0) return;
                var s = _line.ToString();
                _line.Clear();
                try { _parser.Line(s); } catch { }
            }
        }

        private readonly struct UTF8OrConsoleEncoding
        {
            public UTF8OrConsoleEncoding(Encoding enc)
            {
                // Never write a BOM into the console stream.
                Value = enc.CodePage == 65001 ? new UTF8Encoding(false) : enc;
            }

            public Encoding Value { get; }
        }
    }

    // ------------------------------------------------------------------------------- trace / debug

    internal sealed class TraceCapture : TraceListener
    {
        private static TraceCapture? s_instance;
        private readonly StringBuilder _line = new StringBuilder();

        public static void Install()
        {
            if (s_instance != null) return;
            try
            {
                s_instance = new TraceCapture { Name = "DevRpc" };
                System.Diagnostics.Trace.Listeners.Add(s_instance);
            }
            catch (Exception ex)
            {
                SelfLog.Write("trace capture unavailable: " + ex.Message);
            }
        }

        public static void Uninstall()
        {
            if (s_instance == null) return;
            try { System.Diagnostics.Trace.Listeners.Remove(s_instance); } catch { }
            s_instance = null;
        }

        public override bool IsThreadSafe => true;

        public override void Write(string? message)
        {
            if (message == null) return;
            lock (_line) _line.Append(message);
        }

        public override void WriteLine(string? message)
        {
            string text;
            lock (_line)
            {
                _line.Append(message);
                text = _line.ToString();
                _line.Clear();
            }
            Emit(Levels.Debug, text, null);
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
        {
            Emit(Map(eventType), message ?? "", source);
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format, params object?[]? args)
        {
            string msg;
            try { msg = args != null && args.Length > 0 && format != null ? string.Format(format, args) : format ?? ""; }
            catch { msg = format ?? ""; }
            Emit(Map(eventType), msg, source);
        }

        public override void Fail(string? message, string? detailMessage)
        {
            Emit(Levels.Error, "Assertion failed: " + message + (detailMessage != null ? " " + detailMessage : ""), null);
        }

        private static string Map(TraceEventType t)
        {
            switch (t)
            {
                case TraceEventType.Critical: return Levels.Fatal;
                case TraceEventType.Error: return Levels.Error;
                case TraceEventType.Warning: return Levels.Warn;
                case TraceEventType.Information: return Levels.Info;
                default: return Levels.Debug;
            }
        }

        private static void Emit(string level, string message, string? category)
        {
            if (!CaptureSettings.Trace || string.IsNullOrEmpty(message)) return;
            Agent.Emit(new LogEntry
            {
                Type = EntryTypes.Log,
                Level = level,
                Source = "trace",
                Category = category,
                Message = message.TrimEnd('\r', '\n'),
                Thread = Thread.CurrentThread.ManagedThreadId,
            });
        }
    }

    // ------------------------------------------------------------------------------------- ILogger

    /// <summary>
    /// Captures Microsoft.Extensions.Logging output without a dependency: listens to the
    /// "Microsoft-Extensions-Logging" EventSource that Host.CreateDefaultBuilder / WebApplication
    /// register by default (AddEventSourceLogger).
    /// </summary>
    internal sealed class LoggingEventListener : EventListener
    {
        private const string SourceName = "Microsoft-Extensions-Logging";
        private const EventKeywords JsonMessage = (EventKeywords)8;
        private static LoggingEventListener? s_instance;
        private EventSource? _source;

        public static void Install()
        {
            if (s_instance != null) return;
            try { s_instance = new LoggingEventListener(); }
            catch (Exception ex) { SelfLog.Write("ILogger capture unavailable: " + ex.Message); }
        }

        public static void Uninstall()
        {
            var l = s_instance;
            s_instance = null;
            try { l?.Dispose(); } catch { }
        }

        /// <summary>Re-applies the level after a "configure" change.</summary>
        public static void Reconfigure()
        {
            var l = s_instance;
            if (l?._source != null) l.Enable(l._source);
        }

        // Called from the base constructor for sources that already exist: don't rely on instance fields here.
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name != SourceName) return;
            _source = eventSource;
            Enable(eventSource);
        }

        private void Enable(EventSource source)
        {
            // Without FilterSpecs the provider derives its level from the EventLevel (Verbose = Debug and up).
            // The app's own logging configuration (Logging:LogLevel) still applies on top of this.
            EnableEvents(source, MapLevel(CaptureSettings.ILoggerLevel), JsonMessage);
        }

        private static EventLevel MapLevel(string level)
        {
            switch (Levels.Rank(level))
            {
                case 0: case 1: return EventLevel.Verbose;
                case 2: return EventLevel.Informational;
                case 3: return EventLevel.Warning;
                case 4: return EventLevel.Error;
                default: return EventLevel.Critical;
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (!CaptureSettings.ILogger || e.EventName != "MessageJson" || e.Payload == null || e.PayloadNames == null) return;
            try
            {
                object? Get(string name)
                {
                    var i = e.PayloadNames.IndexOf(name);
                    return i >= 0 && i < e.Payload.Count ? e.Payload[i] : null;
                }

                var level = Get("Level") is int lv ? lv : Convert.ToInt32(Get("Level") ?? 2);
                var message = Get("FormattedMessage") as string ?? "";
                var exceptionJson = Get("ExceptionJson") as string;
                string? exception = null;
                if (!string.IsNullOrEmpty(exceptionJson) && exceptionJson != "{}")
                {
                    try
                    {
                        var ex = JsonNode.Parse(exceptionJson!) as JsonObject;
                        exception = ex != null
                            ? (Json.GetString(ex, "TypeName") + ": " + Json.GetString(ex, "Message") + "\n" + (Json.GetString(ex, "VerboseMessage") ?? "")).Trim()
                            : exceptionJson;
                    }
                    catch { exception = exceptionJson; }
                }
                JsonNode? data = null;
                var argsJson = Get("ArgumentsJson") as string;
                if (!string.IsNullOrEmpty(argsJson) && argsJson != "{}")
                {
                    try { data = JsonNode.Parse(argsJson!); } catch { }
                }
                var eventId = Get("EventId");
                Agent.Emit(new LogEntry
                {
                    Type = EntryTypes.Log,
                    Level = Levels.FromLogLevel(level),
                    Source = "ilogger",
                    Category = Get("LoggerName") as string,
                    Message = message,
                    Exception = exception,
                    Data = data,
                    Thread = Thread.CurrentThread.ManagedThreadId,
                });
            }
            catch (Exception ex)
            {
                SelfLog.Write("ILogger event dropped: " + ex.Message);
            }
        }
    }

    // ---------------------------------------------------------------------------------- exceptions

    internal static class ExceptionCapture
    {
        private static bool s_installed;
        [ThreadStatic] private static bool t_inHandler;

        public static void Install()
        {
            if (s_installed) return;
            s_installed = true;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            TaskScheduler.UnobservedTaskException += OnUnobserved;
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        }

        private static readonly RateLimiter FirstChanceLimiter = new RateLimiter(20, 50);

        private static void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            if (!CaptureSettings.FirstChance || t_inHandler || !Agent.Started) return;
            t_inHandler = true;
            try
            {
                if (!FirstChanceLimiter.TryTake()) return;
                var ex = e.Exception;
                // Skip exceptions thrown by DevRpc's own plumbing (socket churn etc.).
                var trace = new StackTrace(1, false);
                var frames = trace.GetFrames();
                if (frames != null)
                {
                    foreach (var f in frames)
                    {
                        var t = f.GetMethod()?.DeclaringType;
                        if (t != null && t.Assembly == typeof(ExceptionCapture).Assembly) return;
                    }
                }
                Agent.Emit(new LogEntry
                {
                    Type = EntryTypes.Exception,
                    Level = Levels.Debug,
                    Source = "firstchance",
                    Message = "First-chance " + ex.GetType().FullName + ": " + ex.Message,
                    Exception = Truncate(new StackTrace(1, true).ToString(), 4000),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                });
            }
            catch { }
            finally { t_inHandler = false; }
        }

        private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        {
            try
            {
                var ex = e.ExceptionObject as Exception;
                Agent.Emit(new LogEntry
                {
                    Type = EntryTypes.Exception,
                    Level = Levels.Fatal,
                    Source = "unhandled",
                    Message = "Unhandled exception" + (e.IsTerminating ? " (process terminating)" : "") + ": "
                              + (ex != null ? ex.GetType().FullName + ": " + ex.Message : e.ExceptionObject?.ToString()),
                    Exception = ex?.ToString(),
                    Thread = Thread.CurrentThread.ManagedThreadId,
                });
                if (e.IsTerminating) Agent.FlushBeforeExit(TimeSpan.FromSeconds(3));
            }
            catch { }
        }

        private static void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            try
            {
                var ex = e.Exception.InnerExceptions.Count == 1 ? e.Exception.InnerExceptions[0] : e.Exception;
                Agent.Emit(new LogEntry
                {
                    Type = EntryTypes.Exception,
                    Level = Levels.Error,
                    Source = "unobserved-task",
                    Message = "Unobserved task exception: " + ex.GetType().FullName + ": " + ex.Message,
                    Exception = ex.ToString(),
                });
            }
            catch { }
        }

        private static string Truncate(string s, int max) => s.Length > max ? s.Substring(0, max) + "…" : s;
    }
}

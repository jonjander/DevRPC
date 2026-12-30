using System;
using System.Text;
using System.Text.RegularExpressions;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Turns raw console lines into log entries. Folds the Microsoft.Extensions.Logging console
    /// format ("info: Category[0]" followed by 6-space indented lines) and exception stack traces
    /// into single entries with level and category. Used for in-process console capture and for the
    /// sidecar's stdout/stderr capture.
    /// </summary>
    internal sealed class ConsoleLogParser
    {
        private static readonly Regex Header = new Regex(@"^(trce|dbug|info|warn|fail|crit): (.+?)\[(-?\d+)\]\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex Ansi = new Regex(@"\x1B\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly Action<LogEntry> _emit;
        private readonly string _source;
        private readonly string _origin;
        private readonly string _defaultLevel;
        private readonly object _lock = new object();

        private LogEntry? _pending;
        private StringBuilder? _text;
        private bool _pendingIsHeader;
        private long _pendingAt;

        public ConsoleLogParser(string origin, string source, string defaultLevel, Action<LogEntry> emit)
        {
            _origin = origin;
            _source = source;
            _defaultLevel = defaultLevel;
            _emit = emit;
        }

        /// <summary>Maximum characters kept per entry.</summary>
        public int MaxEntryLength { get; set; } = 16000;

        public static string StripAnsi(string s) => s.IndexOf('\x1B') >= 0 ? Ansi.Replace(s, "") : s;

        public void Line(string raw)
        {
            if (raw == null) return;
            var line = StripAnsi(raw).TrimEnd('\r', '\n');
            LogEntry? ready = null;
            lock (_lock)
            {
                if (_pending != null && IsContinuation(line))
                {
                    var text = _pendingIsHeader && line.StartsWith("      ", StringComparison.Ordinal) ? line.Substring(6) : line;
                    if (_text!.Length > 0) _text.Append('\n');
                    if (_text.Length < MaxEntryLength) _text.Append(text);
                    _pendingAt = Environment.TickCount;
                    return;
                }

                ready = TakePendingLocked();

                var m = Header.Match(line);
                _pending = new LogEntry
                {
                    Ts = DateTimeOffset.Now,
                    Origin = _origin,
                    Type = EntryTypes.Log,
                    Source = _source,
                    Thread = System.Threading.Thread.CurrentThread.ManagedThreadId,
                };
                _text = new StringBuilder();
                if (m.Success)
                {
                    _pending.Level = Levels.Normalize(m.Groups[1].Value);
                    _pending.Category = m.Groups[2].Value;
                    _pendingIsHeader = true;
                }
                else
                {
                    _pending.Level = _defaultLevel;
                    _text.Append(line.Length > MaxEntryLength ? line.Substring(0, MaxEntryLength) : line);
                    _pendingIsHeader = false;
                }
                _pendingAt = Environment.TickCount;
            }
            if (ready != null) _emit(ready);
        }

        /// <summary>Emits a pending entry when no continuation line has arrived for a while.</summary>
        public void Tick(int quietMs = 150)
        {
            LogEntry? ready = null;
            lock (_lock)
            {
                if (_pending != null && unchecked(Environment.TickCount - _pendingAt) >= quietMs)
                    ready = TakePendingLocked();
            }
            if (ready != null) _emit(ready);
        }

        public void Flush()
        {
            LogEntry? ready;
            lock (_lock) ready = TakePendingLocked();
            if (ready != null) _emit(ready);
        }

        private bool IsContinuation(string line)
        {
            if (_pendingIsHeader && line.StartsWith("      ", StringComparison.Ordinal)) return true;
            // Stack traces and inner exception markers.
            if (line.StartsWith("   at ", StringComparison.Ordinal)) return true;
            if (line.StartsWith("   --- End of", StringComparison.Ordinal)) return true;
            if (line.StartsWith(" ---> ", StringComparison.Ordinal)) return true;
            if (line.StartsWith("--- End of", StringComparison.Ordinal)) return true;
            return false;
        }

        private LogEntry? TakePendingLocked()
        {
            if (_pending == null) return null;
            var e = _pending;
            var text = _text!.ToString();
            _pending = null;
            _text = null;

            // Split a trailing stack trace into the Exception field so messages stay short.
            var at = text.IndexOf("\n   at ", StringComparison.Ordinal);
            if (at > 0)
            {
                // Find the start of the exception block: the last line before the first "   at " line.
                var exStart = text.LastIndexOf('\n', at - 1);
                if (exStart > 0)
                {
                    e.Message = text.Substring(0, exStart);
                    e.Exception = text.Substring(exStart + 1);
                }
                else
                {
                    e.Message = text.Substring(0, at);
                    e.Exception = text.Substring(at + 1);
                }
                if (Levels.Rank(e.Level) < 4 && !_pendingIsHeader) e.Level = Levels.Error;
            }
            else
            {
                e.Message = text;
            }
            if (e.Message.Length == 0 && e.Exception == null) return _pendingIsHeader ? e : null;
            return e;
        }
    }
}

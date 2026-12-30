using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DevRpc.Protocol;
using Microsoft.Extensions.Options;

namespace DevRpc.Server;

internal sealed class LogQuery
{
    public string? Target { get; set; }
    public long After { get; set; }
    public int Limit { get; set; } = 100;
    public string? MinLevel { get; set; }
    public HashSet<string>? Types { get; set; }
    public HashSet<string>? Sources { get; set; }
    public string? Origin { get; set; }
    public string? Contains { get; set; }
    public Regex? Regex { get; set; }
    /// <summary>With no cursor: return the newest matching entries instead of the oldest.</summary>
    public bool Tail { get; set; }
}

/// <summary>
/// In-memory timeline. Entries get a global sequence number (cursor for paging and long-polling) but are kept
/// per target, each with its own entry and byte budget, so one noisy or hostile target cannot push the others out.
/// Entries from targets are size-capped and rate-limited. Cross-source duplicates (an ILogger message that also
/// arrives through the console pipe) are dropped so the agent sees each line once.
/// </summary>
internal sealed class LogStore
{
    private const int MaxMessage = 16 * 1024;
    private const int MaxException = 32 * 1024;
    private const int MaxData = 32 * 1024;
    private const double RatePerSecond = 1000;
    private const double RateBurst = 5000;
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QueryBudget = TimeSpan.FromSeconds(3);
    private static readonly HashSet<string> TargetTypes = new(StringComparer.Ordinal)
    {
        EntryTypes.Log, EntryTypes.Call, EntryTypes.Event, EntryTypes.Watch, EntryTypes.Exception, EntryTypes.Lifecycle, EntryTypes.Operator,
    };

    private readonly struct Stored(LogEntry entry, int size)
    {
        public readonly LogEntry Entry = entry;
        public readonly int Size = size;
    }

    private sealed class TargetLog
    {
        public readonly List<Stored> Items = new();
        public int Start;
        public long Bytes;
        public double Tokens = RateBurst;
        public long LastRefill = Stopwatch.GetTimestamp();
        public long Dropped;
        public long LastDropReport;

        public int Count => Items.Count - Start;

        public int RemoveFirst()
        {
            var size = Items[Start].Size;
            Bytes -= size;
            Items[Start] = default;
            Start++;
            if (Start > 1024 && Start > Items.Count / 2)
            {
                Items.RemoveRange(0, Start);
                Start = 0;
            }
            return size;
        }

        /// <summary>Index of the first entry with Seq &gt; seq.</summary>
        public int IndexAfter(long seq)
        {
            int lo = Start, hi = Items.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) >>> 1;
                if (Items[mid].Entry.Seq <= seq) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        public bool TakeToken()
        {
            var now = Stopwatch.GetTimestamp();
            Tokens = Math.Min(RateBurst, Tokens + (now - LastRefill) / (double)Stopwatch.Frequency * RatePerSecond);
            LastRefill = now;
            if (Tokens < 1) return false;
            Tokens -= 1;
            return true;
        }
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, TargetLog> _logs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string, string), (string SourceKey, DateTimeOffset At)> _recent = new();
    private readonly int _maxEntriesPerTarget;
    private readonly long _maxBytesPerTarget;
    private readonly long _maxBytes;
    private long _bytes;
    private long _nextSeq = 1;
    private DateTimeOffset _lastPrune = DateTimeOffset.UtcNow;
    private TaskCompletionSource _signal = NewSignal();

    public LogStore(IOptions<ServerOptions> options)
    {
        _maxEntriesPerTarget = options.Value.LogCapacity;
        _maxBytes = (long)options.Value.LogMaxMb * 1024 * 1024;
        _maxBytesPerTarget = Math.Max(_maxBytes / 4, 8L * 1024 * 1024);
    }

    /// <summary>Changes on every server start; clients use it to notice that older cursors are meaningless.</summary>
    public string Epoch { get; } = Guid.NewGuid().ToString("N")[..12];

    public int Capacity => _maxEntriesPerTarget;

    public long Latest
    {
        get { lock (_lock) return _nextSeq - 1; }
    }

    public DateTimeOffset? LastAt(string target)
    {
        lock (_lock)
            return _logs.TryGetValue(target, out var log) && log.Count > 0 ? log.Items[^1].Entry.Ts : null;
    }

    /// <summary>Entries produced by the server itself (lifecycle, audit). Not limited.</summary>
    public void Append(string target, string origin, LogEntry entry) => Append(target, origin, new[] { entry }, fromTarget: false);

    /// <summary>Appends entries; <paramref name="fromTarget"/> applies the limits for untrusted producers.</summary>
    public void Append(string target, string origin, IEnumerable<LogEntry> entries, bool fromTarget)
    {
        bool any = false;
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (!_logs.TryGetValue(target, out var log)) _logs[target] = log = new TargetLog();
            foreach (var e in entries)
            {
                if (e == null) continue;
                if (fromTarget)
                {
                    if (!log.TakeToken())
                    {
                        log.Dropped++;
                        continue;
                    }
                    Sanitize(e);
                }
                e.Target = target;
                e.Origin = origin;
                if (e.Ts == default) e.Ts = DateTimeOffset.Now;
                e.Message ??= "";
                if (IsDuplicate(target, e, now)) continue;
                Add(log, e);
                any = true;
            }
            if (log.Dropped > 0 && Stopwatch.GetTimestamp() - log.LastDropReport > Stopwatch.Frequency)
            {
                Add(log, new LogEntry
                {
                    Ts = DateTimeOffset.Now, Target = target, Origin = "server", Type = EntryTypes.Lifecycle, Level = Levels.Warn, Source = "server",
                    Message = $"{log.Dropped} entries from the {origin} were dropped (more than {RatePerSecond:0}/s).",
                });
                log.Dropped = 0;
                log.LastDropReport = Stopwatch.GetTimestamp();
                any = true;
            }
            // Global budget: trim the target that uses the most memory.
            while (_bytes > _maxBytes)
            {
                TargetLog? biggest = null;
                foreach (var l in _logs.Values)
                    if (l.Count > 0 && (biggest == null || l.Bytes > biggest.Bytes)) biggest = l;
                if (biggest == null) break;
                _bytes -= biggest.RemoveFirst();
            }
            if (now - _lastPrune > TimeSpan.FromSeconds(30) || _recent.Count > 20_000)
            {
                _lastPrune = now;
                foreach (var k in _recent.Where(kv => now - kv.Value.At > DedupeWindow).Select(kv => kv.Key).ToList()) _recent.Remove(k);
                foreach (var k in _logs.Where(kv => kv.Value.Count == 0 && kv.Value.Dropped == 0).Select(kv => kv.Key).ToList()) _logs.Remove(k);
            }
        }
        if (any) Interlocked.Exchange(ref _signal, NewSignal()).TrySetResult();
    }

    private void Add(TargetLog log, LogEntry e)
    {
        e.Seq = _nextSeq++;
        var size = Size(e);
        log.Items.Add(new Stored(e, size));
        log.Bytes += size;
        _bytes += size;
        while (log.Count > 1 && (log.Count > _maxEntriesPerTarget || log.Bytes > _maxBytesPerTarget)) _bytes -= log.RemoveFirst();
    }

    private static int Size(LogEntry e)
        => 200 + 2 * (e.Message.Length + (e.Exception?.Length ?? 0) + (e.Category?.Length ?? 0) + (e.Source?.Length ?? 0))
           + (e.Data != null ? 2 * Math.Min(e.Data.ToJsonString().Length, MaxData) : 0);

    private static void Sanitize(LogEntry e)
    {
        e.Message = Cap(e.Message ?? "", MaxMessage);
        e.Exception = e.Exception == null ? null : Cap(e.Exception, MaxException);
        e.Category = e.Category == null ? null : Cap(e.Category, 256);
        e.Source = e.Source == null ? null : Cap(e.Source, 64);
        e.Instance = e.Instance == null ? null : Cap(e.Instance, 64);
        e.Level = Levels.Normalize(e.Level);
        // Targets cannot produce audit entries or invent types.
        if (e.Type == null || !TargetTypes.Contains(e.Type)) e.Type = EntryTypes.Log;
        if (e.Data != null)
        {
            var length = e.Data.ToJsonString().Length;
            if (length > MaxData) e.Data = JsonValue.Create($"<data omitted: {length / 1024} KB>");
        }
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max] + $"…(+{s.Length - max} chars)";

    private bool IsDuplicate(string target, LogEntry e, DateTimeOffset now)
    {
        if (e.Type != EntryTypes.Log || e.Message.Length == 0) return false;
        var text = Normalize(e.Message);
        if (text.Length < 8) return false;
        var key = (target.ToLowerInvariant(), text);
        var sourceKey = e.Origin + "/" + e.Source;
        if (_recent.TryGetValue(key, out var prev) && now - prev.At < DedupeWindow && prev.SourceKey != sourceKey) return true;
        _recent[key] = (sourceKey, now);
        return false;
    }

    /// <summary>Letters and digits only: the same line seen through ILogger and through a console pipe may differ in symbols/encoding.</summary>
    private static string Normalize(string message)
    {
        var sb = new System.Text.StringBuilder(Math.Min(message.Length, 512));
        foreach (var c in message)
        {
            if (char.IsLetterOrDigit(c) && c < 128) sb.Append(c);
            if (sb.Length >= 512) break;
        }
        return sb.ToString();
    }

    public void Clear(string? target)
    {
        lock (_lock)
        {
            foreach (var kv in _logs.Where(kv => target == null || string.Equals(kv.Key, target, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _bytes -= kv.Value.Bytes;
                _logs.Remove(kv.Key);
            }
        }
    }

    public LogQueryResult Query(LogQuery q)
    {
        var limit = Math.Clamp(q.Limit, 1, 1000);
        var result = new LogQueryResult { Epoch = Epoch };
        var slices = new List<Stored[]>();
        long latest;
        lock (_lock)
        {
            latest = _nextSeq - 1;
            result.Latest = latest;
            long oldest = latest + 1;
            foreach (var l in _logs.Values)
                if (l.Count > 0) oldest = Math.Min(oldest, l.Items[l.Start].Entry.Seq);
            result.Oldest = oldest;
            if (q.After > latest)
            {
                // The server restarted (sequence numbers start over) or the cursor is invalid: start from the beginning.
                q.After = 0;
                result.CursorReset = true;
            }
            foreach (var kv in _logs)
            {
                if (q.Target != null && !string.Equals(kv.Key, q.Target, StringComparison.OrdinalIgnoreCase)) continue;
                var log = kv.Value;
                var from = q.Tail && q.After <= 0 ? log.Start : log.IndexAfter(q.After);
                if (from >= log.Items.Count) continue;
                slices.Add(log.Items.GetRange(from, log.Items.Count - from).ToArray());
            }
        }

        // Matching happens outside the lock with a time budget, so heavy queries never stall log intake.
        var sw = Stopwatch.StartNew();
        if (q.Tail && q.After <= 0)
        {
            var tail = new List<LogEntry>();
            foreach (var e in MergeDescending(slices))
            {
                if (Matches(e, q)) tail.Add(e);
                if (tail.Count >= limit || sw.Elapsed > QueryBudget) break;
            }
            tail.Reverse();
            result.Entries = tail;
            result.Next = latest;
            return result;
        }

        long lastScanned = q.After;
        bool stopped = false;
        foreach (var e in MergeAscending(slices))
        {
            lastScanned = e.Seq;
            if (Matches(e, q))
            {
                result.Entries.Add(e);
                if (result.Entries.Count >= limit) { stopped = true; break; }
            }
            if (sw.Elapsed > QueryBudget) { stopped = true; break; }
        }
        result.More = stopped && lastScanned < latest;
        result.Next = stopped ? lastScanned : Math.Max(q.After, latest);
        return result;
    }

    private static IEnumerable<LogEntry> MergeAscending(List<Stored[]> slices)
    {
        var idx = new int[slices.Count];
        var pq = new PriorityQueue<int, long>();
        for (int i = 0; i < slices.Count; i++) pq.Enqueue(i, slices[i][0].Entry.Seq);
        while (pq.TryDequeue(out var s, out _))
        {
            yield return slices[s][idx[s]].Entry;
            if (++idx[s] < slices[s].Length) pq.Enqueue(s, slices[s][idx[s]].Entry.Seq);
        }
    }

    private static IEnumerable<LogEntry> MergeDescending(List<Stored[]> slices)
    {
        var idx = slices.Select(s => s.Length - 1).ToArray();
        var pq = new PriorityQueue<int, long>();
        for (int i = 0; i < slices.Count; i++) pq.Enqueue(i, -slices[i][idx[i]].Entry.Seq);
        while (pq.TryDequeue(out var s, out _))
        {
            yield return slices[s][idx[s]].Entry;
            if (--idx[s] >= 0) pq.Enqueue(s, -slices[s][idx[s]].Entry.Seq);
        }
    }

    public async Task<LogQueryResult> QueryAsync(LogQuery q, TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + wait;
        var reset = false;
        while (true)
        {
            var signal = Volatile.Read(ref _signal).Task;
            var r = Query(q);
            reset |= r.CursorReset;
            r.CursorReset = reset;
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (r.Entries.Count > 0 || r.More || remaining <= TimeSpan.Zero || ct.IsCancellationRequested) return r;
            // Continue from where this scan ended so filtered-out entries are not rescanned.
            q.After = r.Next;
            q.Tail = false;
            try { await signal.WaitAsync(remaining, ct); }
            catch (TimeoutException) { }
            catch (OperationCanceledException)
            {
                var last = Query(q);
                last.CursorReset |= reset;
                return last;
            }
        }
    }

    private static bool Matches(LogEntry e, LogQuery q)
    {
        if (q.MinLevel != null && Levels.Rank(e.Level) < Levels.Rank(q.MinLevel)) return false;
        if (q.Types != null && !q.Types.Contains(e.Type)) return false;
        if (q.Sources != null && (e.Source == null || !q.Sources.Contains(e.Source))) return false;
        if (q.Origin != null && !string.Equals(e.Origin, q.Origin, StringComparison.OrdinalIgnoreCase)) return false;
        if (q.Contains != null && !ContainsText(e, q.Contains)) return false;
        if (q.Regex != null)
        {
            try
            {
                if (!(q.Regex.IsMatch(e.Message) || e.Exception != null && q.Regex.IsMatch(e.Exception) || e.Category != null && q.Regex.IsMatch(e.Category))) return false;
            }
            catch (RegexMatchTimeoutException) { return false; }
        }
        return true;
    }

    private static bool ContainsText(LogEntry e, string text)
        => e.Message.Contains(text, StringComparison.OrdinalIgnoreCase)
           || (e.Exception?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
           || (e.Category?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false);

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

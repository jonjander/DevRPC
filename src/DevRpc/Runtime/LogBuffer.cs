using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Bounded queue of entries waiting to be sent to the CC server. Keeps entries while disconnected
    /// (oldest are dropped when full, and the drop count is reported once the link is back).
    /// </summary>
    internal sealed class LogBuffer
    {
        private readonly object _lock = new object();
        private readonly LinkedList<LogEntry> _queue = new LinkedList<LogEntry>();
        private readonly int _capacity;
        private long _dropped;
        private TaskCompletionSource<bool> _signal = NewSignal();

        public LogBuffer(int capacity) { _capacity = Math.Max(100, capacity); }

        /// <summary>Optional filter applied on Add (returns false to discard).</summary>
        public Func<LogEntry, bool>? Filter { get; set; }

        public int Count { get { lock (_lock) return _queue.Count; } }

        public void Add(LogEntry entry)
        {
            if (entry == null) return;
            var filter = Filter;
            if (filter != null)
            {
                try { if (!filter(entry)) return; } catch { }
            }
            TaskCompletionSource<bool> signal;
            lock (_lock)
            {
                _queue.AddLast(entry);
                while (_queue.Count > _capacity)
                {
                    _queue.RemoveFirst();
                    _dropped++;
                }
                signal = _signal;
            }
            signal.TrySetResult(true);
        }

        public List<LogEntry> Take(int max)
        {
            var list = new List<LogEntry>();
            lock (_lock)
            {
                if (_dropped > 0)
                {
                    list.Add(new LogEntry
                    {
                        Ts = DateTimeOffset.Now,
                        Type = EntryTypes.Lifecycle,
                        Level = Levels.Warn,
                        Source = "devrpc",
                        Message = $"{_dropped} log entries were dropped while the connection to the CC server was down (buffer full).",
                    });
                    _dropped = 0;
                }
                while (list.Count < max && _queue.First != null)
                {
                    list.Add(_queue.First.Value);
                    _queue.RemoveFirst();
                }
                if (_queue.Count == 0 && _signal.Task.IsCompleted) _signal = NewSignal();
            }
            return list;
        }

        /// <summary>Puts entries back at the front (used when a send failed).</summary>
        public void Requeue(List<LogEntry> entries)
        {
            lock (_lock)
            {
                for (int i = entries.Count - 1; i >= 0; i--) _queue.AddFirst(entries[i]);
                while (_queue.Count > _capacity)
                {
                    _queue.RemoveFirst();
                    _dropped++;
                }
                _signal.TrySetResult(true);
            }
        }

        /// <summary>Completes when entries are available or the timeout elapses.</summary>
        public async Task WaitAsync(int timeoutMs, CancellationToken ct)
        {
            Task signal;
            lock (_lock)
            {
                if (_queue.Count > 0 || _dropped > 0) return;
                if (_signal.Task.IsCompleted) _signal = NewSignal();
                signal = _signal.Task;
            }
            var delay = Task.Delay(timeoutMs, ct);
            await Task.WhenAny(signal, delay).ConfigureAwait(false);
        }

        private static TaskCompletionSource<bool> NewSignal()
            => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

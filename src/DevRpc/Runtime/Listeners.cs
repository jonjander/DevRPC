using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>
    /// "Listen" for every member kind: methods → call tracing, events → raise logging,
    /// properties/fields → change detection by polling.
    /// </summary>
    internal static class Listeners
    {
        private static readonly object Lock = new object();
        private static readonly Dictionary<ExposedMember, EventSubscription> Events = new Dictionary<ExposedMember, EventSubscription>();
        private static readonly Dictionary<ExposedMember, ValueWatch> Watches = new Dictionary<ExposedMember, ValueWatch>();
        private static bool s_hooked;

        public static JsonObject Set(ExposedMember m, bool on, int? intervalMs)
        {
            switch (m.Kind)
            {
                case MemberKind.Method:
                    if (!m.Woven)
                        throw new RpcException(m.Id + " is not instrumented, so its calls cannot be traced. The DevRpc weaver did not process it "
                                               + "(weaving disabled, abstract/extern method, or an unsupported signature such as ref returns). Invoke still works.");
                    Tracing.SetEnabled(m.Method!, m.Id, on);
                    break;
                case MemberKind.Event:
                    var invoke = m.ValueType.GetMethod("Invoke");
                    if (on && invoke != null && invoke.ReturnType != typeof(void))
                        throw new RpcException(m.Id + " returns a value (" + Dumper.TypeName(invoke.ReturnType) + "); listening would change what raising it returns, so it is not supported.");
                    lock (Lock)
                    {
                        HookInstances();
                        if (on && !Events.ContainsKey(m)) Events[m] = new EventSubscription(m);
                        else if (!on && Events.TryGetValue(m, out var sub)) { sub.Dispose(); Events.Remove(m); }
                    }
                    break;
                default:
                    lock (Lock)
                    {
                        if (on)
                        {
                            if (Watches.TryGetValue(m, out var w)) w.IntervalMs = Clamp(intervalMs ?? w.IntervalMs);
                            else Watches[m] = new ValueWatch(m, Clamp(intervalMs ?? 250));
                        }
                        else Watches.Remove(m);
                    }
                    break;
            }
            return new JsonObject { ["member"] = m.Id, ["kind"] = KindText(m), ["listening"] = IsOn(m) };
        }

        private static int Clamp(int ms) => Math.Max(20, Math.Min(ms, 60000));

        public static string KindText(ExposedMember m)
        {
            switch (m.Kind)
            {
                case MemberKind.Method: return "trace calls";
                case MemberKind.Event: return "log raises";
                default: return "log changes";
            }
        }

        public static bool IsOn(ExposedMember m)
        {
            switch (m.Kind)
            {
                case MemberKind.Method: return m.Method != null && Tracing.IsEnabled(m.Method);
                case MemberKind.Event: lock (Lock) return Events.ContainsKey(m);
                default: lock (Lock) return Watches.ContainsKey(m);
            }
        }

        public static JsonArray List()
        {
            var arr = new JsonArray();
            foreach (var p in Tracing.EnabledProbes())
                arr.Add(new JsonObject { ["member"] = p.DisplayName, ["kind"] = "trace calls" });
            lock (Lock)
            {
                foreach (var e in Events.Keys) arr.Add(new JsonObject { ["member"] = e.Id, ["kind"] = "log raises" });
                foreach (var w in Watches.Values) arr.Add(new JsonObject { ["member"] = w.Member.Id, ["kind"] = "log changes", ["intervalMs"] = w.IntervalMs });
            }
            return arr;
        }

        private static readonly HashSet<string> StartupApplied = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Applies [DevRpc(Trace = true)] once per member (the agent may turn it off later).</summary>
        public static void ApplyStartupListeners()
        {
            foreach (var m in Catalog.Members.Where(m => m.ListenAtStart))
            {
                try
                {
                    lock (StartupApplied)
                        if (!StartupApplied.Add(m.Owner.FullDisplay + "." + m.Member.Name + ":" + m.Member.MetadataToken)) continue;
                    if (!IsOn(m) && (m.Kind != MemberKind.Method || m.Woven)) Set(m, true, null);
                }
                catch (Exception ex) { SelfLog.Write("cannot listen to " + m.Id + ": " + ex.Message); }
            }
        }

        public static void StopAll()
        {
            lock (Lock)
            {
                foreach (var s in Events.Values) s.Dispose();
                Events.Clear();
                Watches.Clear();
            }
            foreach (var p in Tracing.EnabledProbes()) Tracing.SetEnabled(p.Method, p.DisplayName, false);
        }

        private static void HookInstances()
        {
            if (s_hooked) return;
            s_hooked = true;
            InstanceRegistry.Tracked += obj =>
            {
                List<EventSubscription> subs;
                lock (Lock) subs = Events.Values.ToList();
                foreach (var s in subs) s.TryAttach(obj);
            };
        }

        /// <summary>Polls watched values; called from the agent's timer.</summary>
        public static void Tick()
        {
            List<ValueWatch> due;
            lock (Lock)
            {
                if (Watches.Count == 0) return;
                var now = Environment.TickCount;
                due = Watches.Values.Where(w => unchecked(now - w.LastPoll) >= w.IntervalMs).ToList();
                foreach (var w in due) w.LastPoll = now;
            }
            using (Tracing.Suppress())
            {
                foreach (var w in due)
                {
                    try { w.Poll(); }
                    catch (Exception ex) { SelfLog.Write("watch " + w.Member.Id + " failed: " + ex.Message); }
                }
            }
        }

        // -------------------------------------------------------------------------------------------

        private sealed class EventSubscription : IDisposable
        {
            private readonly ExposedMember _member;
            private readonly EventInfo _event;
            private readonly object _sync = new object();
            // Which instances already have our handler (weak keys: never keeps an instance alive).
            private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, Delegate> _handlers = new System.Runtime.CompilerServices.ConditionalWeakTable<object, Delegate>();
            private readonly List<WeakReference> _targets = new List<WeakReference>();
            private readonly Dictionary<Type, Func<WeakReference?, Delegate>> _factories = new Dictionary<Type, Func<WeakReference?, Delegate>>();
            private readonly RateLimiter _limiter = new RateLimiter(50, 100);
            private Delegate? _staticHandler;
            private int _pruneAt = 64;
            private long _suppressed;

            public EventSubscription(ExposedMember member)
            {
                _member = member;
                _event = (EventInfo)member.Member;
                if (member.IsStatic) Attach(null);
                else foreach (var kv in InstanceRegistry.Of(member.Owner.Type)) Attach(kv.Value);
            }

            /// <summary>Runs inside the constructors of tracked instances: must stay cheap.</summary>
            public void TryAttach(object instance)
            {
                if (_member.IsStatic || !InstanceRegistry.IsAssignable(_member.Owner.Type, instance.GetType())) return;
                if (_handlers.TryGetValue(instance, out _)) return;
                Attach(instance);
            }

            private void Attach(object? target)
            {
                try
                {
                    var ev = target != null ? (EventInfo)PathResolver.MapToRuntime(_event, target.GetType()) : _event;
                    var handler = Factory(ev.EventHandlerType!)(target != null ? new WeakReference(target) : null);
                    lock (_sync)
                    {
                        if (target == null)
                        {
                            if (_staticHandler != null) return;
                            _staticHandler = handler;
                        }
                        else
                        {
                            if (_handlers.TryGetValue(target, out _)) return;
                            _handlers.Add(target, handler);
                            _targets.Add(new WeakReference(target));
                            if (_targets.Count >= _pruneAt)
                            {
                                _targets.RemoveAll(w => !w.IsAlive);
                                _pruneAt = Math.Max(64, _targets.Count * 2);
                            }
                        }
                    }
                    ev.AddEventHandler(target, handler);
                }
                catch (Exception ex)
                {
                    SelfLog.Write("cannot subscribe to " + _member.Id + ": " + ex.Message);
                }
            }

            /// <summary>One compiled factory per delegate type; each instance only gets a closure over its weak reference.</summary>
            private Func<WeakReference?, Delegate> Factory(Type delegateType)
            {
                lock (_sync)
                {
                    if (_factories.TryGetValue(delegateType, out var existing)) return existing;
                }
                var invoke = delegateType.GetMethod("Invoke")!;
                var ps = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
                if (ps.Any(p => p.Type.IsByRef)) throw new NotSupportedException("events with ref/out parameters are not supported");
                var targetRef = Expression.Parameter(typeof(WeakReference), "target");
                var args = Expression.NewArrayInit(typeof(object), ps.Select(p => (Expression)Expression.Convert(p, typeof(object))));
                var onRaised = typeof(EventSubscription).GetMethod(nameof(OnRaised), BindingFlags.Instance | BindingFlags.NonPublic)!;
                var handler = Expression.Lambda(delegateType, Expression.Call(Expression.Constant(this), onRaised, targetRef, args), ps);
                var factory = Expression.Lambda<Func<WeakReference?, Delegate>>(Expression.Convert(handler, typeof(Delegate)), targetRef).Compile();
                lock (_sync) _factories[delegateType] = factory;
                return factory;
            }

            private void OnRaised(WeakReference? target, object?[] args)
            {
                using (Tracing.Suppress())
                {
                    try
                    {
                        if (!_limiter.TryTake())
                        {
                            Interlocked.Increment(ref _suppressed);
                            return;
                        }
                        var suppressed = Interlocked.Exchange(ref _suppressed, 0);
                        var instance = target?.Target;
                        var id = instance != null ? InstanceRegistry.IdOf(instance) : 0;
                        var ps = _event.EventHandlerType!.GetMethod("Invoke")!.GetParameters();
                        var parts = new List<string>();
                        var data = new JsonObject { ["member"] = _member.Id };
                        if (id > 0) data["instance"] = id;
                        var argData = new JsonObject();
                        for (int i = 0; i < args.Length; i++)
                        {
                            var name = i < ps.Length ? ps[i].Name ?? "arg" + i : "arg" + i;
                            // "sender" is the instance itself; keep it short.
                            if (i == 0 && instance != null && ReferenceEquals(args[i], instance))
                            {
                                parts.Add(name + ": #" + id);
                                continue;
                            }
                            parts.Add(name + ": " + Dumper.Brief(args[i], 120));
                            argData[name] = Dumper.Dump(args[i], 2, 20, 2000);
                        }
                        data["args"] = argData;
                        Agent.Emit(new LogEntry
                        {
                            Type = EntryTypes.Event,
                            Level = Levels.Info,
                            Source = "event",
                            Category = _member.Owner.Type.FullName,
                            Message = _member.Id + (id > 0 ? "#" + id : "") + " raised (" + string.Join(", ", parts) + ")"
                                      + (suppressed > 0 ? " [" + suppressed + " earlier raises not logged: rate limit]" : ""),
                            Data = data,
                            Thread = Thread.CurrentThread.ManagedThreadId,
                        });
                    }
                    catch (Exception ex)
                    {
                        SelfLog.Write("event log failed: " + ex.Message);
                    }
                }
            }

            public void Dispose()
            {
                List<WeakReference> targets;
                Delegate? staticHandler;
                lock (_sync)
                {
                    targets = _targets.ToList();
                    _targets.Clear();
                    staticHandler = _staticHandler;
                    _staticHandler = null;
                }
                if (staticHandler != null)
                {
                    try { _event.RemoveEventHandler(null, staticHandler); } catch { }
                }
                foreach (var wr in targets)
                {
                    var target = wr.Target;
                    if (target == null || !_handlers.TryGetValue(target, out var handler)) continue;
                    try { ((EventInfo)PathResolver.MapToRuntime(_event, target.GetType())).RemoveEventHandler(target, handler); } catch { }
                    _handlers.Remove(target);
                }
            }
        }

        private sealed class ValueWatch
        {
            public readonly ExposedMember Member;
            public int IntervalMs;
            public int LastPoll;
            private readonly Dictionary<int, string> _last = new Dictionary<int, string>();

            public ValueWatch(ExposedMember member, int intervalMs)
            {
                Member = member;
                IntervalMs = intervalMs;
                LastPoll = Environment.TickCount - intervalMs;
            }

            public void Poll()
            {
                if (Member.IsStatic)
                {
                    PollOne(null, 0);
                    return;
                }
                var live = InstanceRegistry.Of(Member.Owner.Type);
                foreach (var kv in live) PollOne(kv.Value, kv.Key);
                if (_last.Count > live.Count)
                {
                    var ids = new HashSet<int>(live.Select(kv => kv.Key));
                    foreach (var dead in _last.Keys.Where(k => !ids.Contains(k)).ToList()) _last.Remove(dead);
                }
            }

            private void PollOne(object? instance, int id)
            {
                var member = instance != null ? PathResolver.MapToRuntime(Member.Member, instance.GetType()) : Member.Member;
                object? value;
                try
                {
                    value = Affinity.RunSync(instance, () => member is PropertyInfo p ? p.GetValue(instance, null) : ((FieldInfo)member).GetValue(instance), 2000);
                }
                catch (Exception ex)
                {
                    value = "<" + (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message + ">";
                }
                var node = Dumper.Dump(value, 2, 20, 1000);
                var text = node?.ToJsonString(Json.Options) ?? "null";
                var had = _last.TryGetValue(id, out var previous);
                if (had && previous == text) return;
                _last[id] = text;
                var name = Member.Id + (id > 0 ? "#" + id : "");
                Agent.Emit(new LogEntry
                {
                    Type = EntryTypes.Watch,
                    Level = Levels.Info,
                    Source = "watch",
                    Category = Member.Owner.Type.FullName,
                    Message = had
                        ? name + ": " + ArgBinder.Shorten(previous!, 200) + " → " + ArgBinder.Shorten(text, 200)
                        : name + " = " + ArgBinder.Shorten(text, 300) + " (watching)",
                    Data = new JsonObject { ["member"] = Member.Id, ["instance"] = id > 0 ? id : (int?)null, ["value"] = node },
                });
            }
        }
    }
}

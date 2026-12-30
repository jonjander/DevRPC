using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using DevRpc.Protocol;
using DevRpc.Woven;

namespace DevRpc.Runtime
{
    /// <summary>Per-method tracing state, shared by all generic instantiations of the method.</summary>
    internal sealed class Probe
    {
        public Probe(Module module, int token, MethodBase method)
        {
            Module = module;
            Token = token;
            Method = method;
            Parameters = method.GetParameters();
            ReturnType = method is MethodInfo mi ? mi.ReturnType : typeof(void);
            DisplayName = Dumper.TypeName(method.DeclaringType) + "." + method.Name;
        }

        public readonly Module Module;
        public readonly int Token;
        public readonly MethodBase Method;
        public readonly ParameterInfo[] Parameters;
        public readonly Type ReturnType;
        public volatile bool Enabled;
        public string DisplayName;
        public readonly RateLimiter Limiter = new RateLimiter(50, 100);
        public long Suppressed;
    }

    internal sealed class RateLimiter
    {
        private readonly double _perSecond;
        private readonly double _burst;
        private double _tokens;
        private long _last;
        private readonly object _lock = new object();

        public RateLimiter(double perSecond, double burst)
        {
            _perSecond = perSecond;
            _burst = burst;
            _tokens = burst;
            _last = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        public bool TryTake()
        {
            lock (_lock)
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var elapsed = (now - _last) / (double)System.Diagnostics.Stopwatch.Frequency;
                _last = now;
                _tokens = Math.Min(_burst, _tokens + elapsed * _perSecond);
                if (_tokens < 1) return false;
                _tokens -= 1;
                return true;
            }
        }
    }

    /// <summary>Method call tracing for woven methods. Disabled methods cost one static bool read.</summary>
    internal static class Tracing
    {
        private static readonly ConcurrentDictionary<(Module, int), Probe> Probes = new ConcurrentDictionary<(Module, int), Probe>();
        private static readonly ConcurrentDictionary<IntPtr, Probe> ByHandle = new ConcurrentDictionary<IntPtr, Probe>();
        internal static readonly ConcurrentDictionary<int, CallScope> Pending = new ConcurrentDictionary<int, CallScope>();
        private static volatile bool s_active;
        private static readonly object Lock = new object();

        [ThreadStatic] private static int t_suppress;

        public static bool Active => s_active;

        /// <summary>Slow-call threshold: calls running longer than this are reported while still running.</summary>
        public static int SlowCallMs = 1000;

        public static CallScope? Enter(RuntimeMethodHandle mh, RuntimeTypeHandle th, object? instance)
        {
            if (!s_active || t_suppress > 0) return null;
            try
            {
                if (!ByHandle.TryGetValue(mh.Value, out var probe))
                {
                    probe = Resolve(mh, th);
                    if (probe == null) return null;
                    ByHandle[mh.Value] = probe;
                }
                if (!probe.Enabled || !Agent.Started) return null;
                if (!probe.Limiter.TryTake())
                {
                    Interlocked.Increment(ref probe.Suppressed);
                    return null;
                }
                return new CallScope(probe, instance);
            }
            catch
            {
                return null;
            }
        }

        private static Probe? Resolve(RuntimeMethodHandle mh, RuntimeTypeHandle th)
        {
            var mb = th.Value == IntPtr.Zero ? MethodBase.GetMethodFromHandle(mh) : MethodBase.GetMethodFromHandle(mh, th);
            if (mb == null) return null;
            return GetProbe(mb);
        }

        public static Probe GetProbe(MethodBase method)
        {
            var key = (method.Module, method.MetadataToken);
            return Probes.GetOrAdd(key, k =>
            {
                MethodBase def = method;
                try { def = k.Item1.ResolveMethod(k.Item2) ?? method; } catch { }
                return new Probe(k.Item1, k.Item2, def);
            });
        }

        public static bool IsEnabled(MethodBase method)
            => Probes.TryGetValue((method.Module, method.MetadataToken), out var p) && p.Enabled;

        public static void SetEnabled(MethodBase method, string displayName, bool enabled)
        {
            lock (Lock)
            {
                var probe = GetProbe(method);
                probe.DisplayName = displayName;
                probe.Enabled = enabled;
                s_active = Probes.Values.Any(p => p.Enabled);
            }
        }

        public static List<Probe> EnabledProbes() => Probes.Values.Where(p => p.Enabled).ToList();

        /// <summary>Runs DevRpc-internal work without tracing it (e.g. dumping an object whose getters are traced).</summary>
        public static IDisposable Suppress() => new SuppressScope();

        private sealed class SuppressScope : IDisposable
        {
            public SuppressScope() { t_suppress++; }
            public void Dispose() { t_suppress--; }
        }

        internal static void Report(CallScope scope, object? result, bool hasResult, Exception? error)
        {
            using (Suppress())
            {
                try
                {
                    var probe = scope.Probe;
                    var ms = scope.ElapsedMs;
                    var inst = scope.Instance != null ? InstanceRegistry.IdOf(scope.Instance) : 0;
                    var name = probe.DisplayName + (inst > 0 ? "#" + inst : "");
                    var sb = new StringBuilder();
                    sb.Append(name).Append('(').Append(FormatArgs(probe, scope.Args)).Append(')');
                    if (error != null) sb.Append(" threw ").Append(error.GetType().Name).Append(": ").Append(error.Message);
                    else if (hasResult) sb.Append(" → ").Append(Dumper.Brief(result));
                    var outs = FormatOuts(probe, scope.Outs);
                    if (outs.Length > 0) sb.Append(" out ").Append(outs);
                    sb.Append(" [").Append(ms.ToString(ms < 10 ? "0.00" : "0", System.Globalization.CultureInfo.InvariantCulture)).Append(" ms]");

                    var data = new JsonObject
                    {
                        ["callId"] = scope.CallId,
                        ["member"] = probe.DisplayName,
                        ["durationMs"] = Math.Round((decimal)ms, 3),
                        ["thread"] = scope.ThreadId,
                    };
                    if (inst > 0) data["instance"] = inst;
                    data["args"] = DumpArgs(probe, scope.Args, 2);
                    if (hasResult) data["result"] = Dumper.Dump(result, 2, 20, 2000);
                    if (scope.Outs != null) data["out"] = DumpArgs(probe, scope.Outs, 2);
                    if (error != null) data["exception"] = Dumper.Dump(error, 2);

                    Agent.Emit(new LogEntry
                    {
                        Type = EntryTypes.Call,
                        Level = error != null ? Levels.Error : Levels.Info,
                        Source = "trace",
                        Category = probe.Method.DeclaringType?.FullName,
                        Message = sb.ToString(),
                        Exception = error?.ToString(),
                        Data = data,
                        Thread = scope.ThreadId,
                    });
                }
                catch (Exception ex)
                {
                    SelfLog.Write("trace report failed: " + ex.Message);
                }
            }
        }

        /// <summary>Called periodically: reports calls that are still running and rate-limit suppressions.</summary>
        internal static void Tick()
        {
            if (Pending.IsEmpty && !s_active) return;
            using (Suppress())
            {
                foreach (var scope in Pending.Values)
                {
                    // Calls whose task never completes (abandoned TaskCompletionSource): stop tracking them after 10 minutes,
                    // so their instance and arguments are not kept alive by DevRpc.
                    if (scope.ElapsedMs > 600_000 || Pending.Count > 10_000 && scope.SlowReported == 1)
                    {
                        Pending.TryRemove(scope.CallId, out _);
                        continue;
                    }
                    if (scope.ElapsedMs < SlowCallMs) continue;
                    if (Interlocked.Exchange(ref scope.SlowReported, 1) == 1) continue;
                    var inst = scope.Instance != null ? InstanceRegistry.IdOf(scope.Instance) : 0;
                    Agent.Emit(new LogEntry
                    {
                        Type = EntryTypes.Call,
                        Level = Levels.Warn,
                        Source = "trace",
                        Category = scope.Probe.Method.DeclaringType?.FullName,
                        Message = scope.Probe.DisplayName + (inst > 0 ? "#" + inst : "") + "(" + FormatArgs(scope.Probe, scope.Args) + ") still running after "
                                  + (scope.ElapsedMs / 1000).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s (call " + scope.CallId + ")",
                        Data = new JsonObject { ["callId"] = scope.CallId, ["member"] = scope.Probe.DisplayName, ["running"] = true, ["thread"] = scope.ThreadId },
                        Thread = scope.ThreadId,
                    });
                }
                foreach (var probe in Probes.Values)
                {
                    var n = Interlocked.Exchange(ref probe.Suppressed, 0);
                    if (n <= 0) continue;
                    Agent.Emit(new LogEntry
                    {
                        Type = EntryTypes.Call,
                        Level = Levels.Warn,
                        Source = "trace",
                        Message = $"{n} calls to {probe.DisplayName} were not logged (rate limit 50/s).",
                    });
                }
            }
        }

        private static string FormatArgs(Probe probe, object?[]? args)
        {
            if (args == null || args.Length == 0) return "";
            var parts = new string[args.Length];
            for (int i = 0; i < args.Length; i++)
            {
                var p = i < probe.Parameters.Length ? probe.Parameters[i] : null;
                var isOut = p != null && p.IsOut && p.ParameterType.IsByRef && !p.IsIn;
                parts[i] = (p?.Name ?? "arg" + i) + ": " + (isOut ? "out" : Dumper.Brief(args[i], 80));
            }
            return string.Join(", ", parts);
        }

        private static string FormatOuts(Probe probe, object?[]? outs)
        {
            if (outs == null) return "";
            var parts = new List<string>();
            for (int i = 0; i < outs.Length && i < probe.Parameters.Length; i++)
            {
                if (!probe.Parameters[i].ParameterType.IsByRef) continue;
                parts.Add(probe.Parameters[i].Name + ": " + Dumper.Brief(outs[i], 80));
            }
            return string.Join(", ", parts);
        }

        private static JsonObject DumpArgs(Probe probe, object?[]? args, int depth)
        {
            var o = new JsonObject();
            if (args == null) return o;
            for (int i = 0; i < args.Length; i++)
            {
                var name = i < probe.Parameters.Length ? probe.Parameters[i].Name ?? "arg" + i : "arg" + i;
                o[name] = Dumper.Dump(args[i], depth, 20, 2000);
            }
            return o;
        }
    }
}

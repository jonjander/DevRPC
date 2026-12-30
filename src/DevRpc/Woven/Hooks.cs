using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DevRpc.Runtime;

// Entry points called by IL that the DevRpc build-time weaver injects into instrumented assemblies.
// They are public only so woven code in other assemblies can call them; do not call them directly.
namespace DevRpc.Woven
{
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class Hooks
    {
        /// <summary>Fast path check: false unless at least one method is being traced.</summary>
        public static bool Active => Tracing.Active;

        /// <summary>Returns a scope when this method is traced right now, otherwise null.</summary>
        public static CallScope? Enter(RuntimeMethodHandle method, RuntimeTypeHandle type, object? instance)
            => Tracing.Enter(method, type, instance);

        /// <summary>Injected at the end of constructors of [DevRpc] types.</summary>
        public static void Track(object instance) => InstanceRegistry.Track(instance);

        /// <summary>Injected into the module initializer of every instrumented assembly.</summary>
        public static void RegisterModule(RuntimeTypeHandle anyTypeInModule) => Agent.RegisterModule(anyTypeInModule);
    }

    /// <summary>One traced call. Created by <see cref="Hooks.Enter"/>.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public sealed class CallScope
    {
        private static int s_ids;

        internal readonly Probe Probe;
        internal readonly object? Instance;
        internal readonly int CallId;
        internal object?[]? Args;
        internal object?[]? Outs;
        internal long StartTimestamp;
        internal int ThreadId;
        internal int SlowReported;
        private int _done;

        internal CallScope(Probe probe, object? instance)
        {
            Probe = probe;
            Instance = instance;
            CallId = Interlocked.Increment(ref s_ids);
        }

        public void Begin(object?[] args)
        {
            try
            {
                Args = args;
                StartTimestamp = Stopwatch.GetTimestamp();
                ThreadId = Thread.CurrentThread.ManagedThreadId;
                Tracing.Pending[CallId] = this;
            }
            catch { }
        }

        public void SetOut(int index, object? value)
        {
            try
            {
                if (Outs == null) Outs = new object?[Math.Max(Args?.Length ?? 0, index + 1)];
                if (index < Outs.Length) Outs[index] = value;
            }
            catch { }
        }

        public void Return(object? value)
        {
            try
            {
                if (value is Task task && typeof(Task).IsAssignableFrom(Probe.ReturnType))
                {
                    WhenDone(task);
                    return;
                }
                if (value != null && ValueTasks.IsValueTask(value.GetType()))
                {
                    // Never read .Result here: it would block an unfinished ValueTask or consume a source-backed one.
                    var info = ValueTasks.Inspect(value);
                    if (info.Task != null) WhenDone(info.Task);
                    else if (info.Completed) Finish(info.Result, info.HasResult, null);
                    else Finish("<pending ValueTask backed by IValueTaskSource; completion is not observed>", true, null);
                    return;
                }
                Finish(value, Probe.ReturnType != typeof(void), null);
            }
            catch { }
        }

        /// <summary>Called from the wrapper's exception filter, before the stack unwinds (the exception keeps propagating).</summary>
        public void Throw(Exception? exception)
        {
            try
            {
                Finish(null, false, exception ?? new Exception("A non-Exception object was thrown."));
            }
            catch { }
        }

        private void WhenDone(Task task)
        {
            if (task.IsCompleted) Complete(task);
            else task.ContinueWith((t, s) => ((CallScope)s!).Complete(t), this, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Finish(object? result, bool hasResult, Exception? error)
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            Tracing.Pending.TryRemove(CallId, out _);
            Tracing.Report(this, result, hasResult, error);
        }

        internal double ElapsedMs => (Stopwatch.GetTimestamp() - StartTimestamp) * 1000.0 / Stopwatch.Frequency;

        private void Complete(Task t)
        {
            if (t.IsFaulted)
            {
                // Reading Exception marks the task observed; the fault is reported here instead of as an unobserved exception.
                var ex = t.Exception!.InnerExceptions.Count == 1 ? t.Exception.InnerExceptions[0] : t.Exception;
                Finish(null, false, ex);
            }
            else if (t.IsCanceled)
            {
                Finish(null, false, new TaskCanceledException(t));
            }
            else
            {
                var (hasResult, result) = TaskResult(t);
                Finish(result, hasResult, null);
            }
        }

        private static (bool, object?) TaskResult(Task t)
        {
            var type = t.GetType();
            while (type != null && !(type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))) type = type.BaseType;
            if (type == null) return (false, null);
            if (type.GetGenericArguments()[0].Name == "VoidTaskResult") return (false, null);
            try { return (true, type.GetProperty("Result")!.GetValue(t)); } catch { return (false, null); }
        }
    }

    /// <summary>Marks assemblies and methods processed by the DevRpc weaver.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class DevRpcWovenAttribute : Attribute
    {
        public DevRpcWovenAttribute() { }
        public DevRpcWovenAttribute(string version) { Version = version; }
        public string? Version { get; }
    }
}

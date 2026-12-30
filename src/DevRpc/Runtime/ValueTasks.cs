using System;
using System.Reflection;
using System.Threading.Tasks;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Inspects a boxed ValueTask/ValueTask&lt;T&gt; without consuming it. A ValueTask holds either nothing (completed
    /// synchronously, result inline), a Task, or an IValueTaskSource. Reading .Result on an unfinished one blocks,
    /// and on a source-backed one it consumes the operation, so only the first two cases are looked into.
    /// </summary>
    internal static class ValueTasks
    {
        internal struct Info
        {
            /// <summary>Set when the ValueTask wraps a Task (safe to observe and continue).</summary>
            public Task? Task;
            /// <summary>Completed synchronously; <see cref="Result"/> is valid when <see cref="HasResult"/>.</summary>
            public bool Completed;
            public bool HasResult;
            public object? Result;
        }

        public static bool IsValueTask(Type t)
            => t.FullName == "System.Threading.Tasks.ValueTask"
               || t.IsGenericType && t.GetGenericTypeDefinition().FullName == "System.Threading.Tasks.ValueTask`1";

        public static Info Inspect(object boxed)
        {
            try
            {
                var t = boxed.GetType();
                var objField = t.GetField("_obj", BindingFlags.Instance | BindingFlags.NonPublic);
                if (objField == null) return default; // unknown layout: treat as not inspectable
                var obj = objField.GetValue(boxed);
                if (obj is Task task) return new Info { Task = task };
                if (obj != null) return default; // IValueTaskSource: never touch
                var info = new Info { Completed = true };
                if (t.IsGenericType)
                {
                    var resultField = t.GetField("_result", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (resultField != null)
                    {
                        info.HasResult = true;
                        info.Result = resultField.GetValue(boxed);
                    }
                }
                return info;
            }
            catch
            {
                return default;
            }
        }
    }
}

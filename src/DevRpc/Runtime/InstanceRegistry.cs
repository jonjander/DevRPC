using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Weakly tracks live instances of [DevRpc] types so instance members can be reached remotely.
    /// The weaver calls <see cref="Track"/> at the end of their constructors. Ids are global and stable
    /// for the lifetime of the object ("SerialDevice#3").
    /// </summary>
    internal static class InstanceRegistry
    {
        private sealed class Holder
        {
            public Holder(int id) { Id = id; }
            public readonly int Id;
        }

        private struct Slot
        {
            public int Id;
            public WeakReference Ref;
        }

        private static readonly object Lock = new object();
        private static readonly ConditionalWeakTable<object, Holder> Ids = new ConditionalWeakTable<object, Holder>();
        private static readonly List<Slot> All = new List<Slot>();
        private static int s_next;
        private static int s_pruneAt = 256;

        /// <summary>Raised (outside the lock) for every newly tracked instance.</summary>
        public static event Action<object>? Tracked;

        public static void Track(object? instance)
        {
            if (instance == null || !Agent.Started) return;
            try
            {
                lock (Lock)
                {
                    if (Ids.TryGetValue(instance, out _)) return;
                    var id = ++s_next;
                    Ids.Add(instance, new Holder(id));
                    All.Add(new Slot { Id = id, Ref = new WeakReference(instance) });
                    if (All.Count >= s_pruneAt)
                    {
                        All.RemoveAll(s => !s.Ref.IsAlive);
                        s_pruneAt = Math.Max(256, All.Count * 2);
                    }
                }
                Tracked?.Invoke(instance);
            }
            catch
            {
                // Never let tracking break a constructor.
            }
        }

        public static int IdOf(object instance)
        {
            if (instance == null) return 0;
            lock (Lock) return Ids.TryGetValue(instance, out var h) ? h.Id : 0;
        }

        /// <summary>Live instances assignable to <paramref name="type"/>, oldest first.</summary>
        public static List<KeyValuePair<int, object>> Of(Type type)
        {
            var result = new List<KeyValuePair<int, object>>();
            lock (Lock)
            {
                for (int i = 0; i < All.Count; i++)
                {
                    var target = All[i].Ref.Target;
                    if (target == null) continue;
                    if (IsAssignable(type, target.GetType())) result.Add(new KeyValuePair<int, object>(All[i].Id, target));
                }
            }
            return result;
        }

        public static object? Get(int id)
        {
            lock (Lock)
            {
                foreach (var s in All)
                    if (s.Id == id) return s.Ref.Target;
            }
            return null;
        }

        public static List<KeyValuePair<int, object>> AllLive()
        {
            var result = new List<KeyValuePair<int, object>>();
            lock (Lock)
            {
                foreach (var s in All)
                {
                    var t = s.Ref.Target;
                    if (t != null) result.Add(new KeyValuePair<int, object>(s.Id, t));
                }
            }
            return result;
        }

        /// <summary>Handles open generic definitions: Foo&lt;T&gt; matches Foo&lt;int&gt; instances.</summary>
        internal static bool IsAssignable(Type declared, Type actual)
        {
            if (declared.IsAssignableFrom(actual)) return true;
            if (!declared.IsGenericTypeDefinition) return false;
            for (var t = actual; t != null; t = t.BaseType)
                if (t.IsGenericType && t.GetGenericTypeDefinition() == declared) return true;
            return false;
        }
    }
}

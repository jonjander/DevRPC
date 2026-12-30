using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DevRpc.Runtime
{
    /// <summary>
    /// Converts arbitrary objects into JSON for the agent. Unlike a serializer it never throws:
    /// it limits depth/items/string length, detects cycles, guards property getters and shows
    /// private state of user types (fields), which is what matters when debugging.
    /// </summary>
    internal static class Dumper
    {
        internal sealed class Options
        {
            public int MaxDepth = 3;
            public int MaxItems = 50;
            public int MaxString = 4000;
            public int MaxNodes = 5000;
        }

        private sealed class Ctx
        {
            public Options O = null!;
            public int Nodes;
            public readonly HashSet<object> Visiting = new HashSet<object>(RefEq.Instance);
        }

        private sealed class RefEq : IEqualityComparer<object>
        {
            public static readonly RefEq Instance = new RefEq();
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class Accessor
        {
            public string Name = "";
            public Func<object, object?> Get = null!;
        }

        private static readonly ConcurrentDictionary<Type, Accessor[]> AccessorCache = new ConcurrentDictionary<Type, Accessor[]>();
        private static readonly ConcurrentDictionary<Assembly, bool> FrameworkCache = new ConcurrentDictionary<Assembly, bool>();

        public static JsonNode? Dump(object? value, int maxDepth = 3, int maxItems = 50, int maxString = 4000)
        {
            var ctx = new Ctx { O = new Options { MaxDepth = Clamp(maxDepth, 0, 10), MaxItems = Clamp(maxItems, 1, 1000), MaxString = Clamp(maxString, 16, 1_000_000) } };
            try { return DumpCore(value, 0, ctx); }
            catch (Exception ex) { return "<dump failed: " + ex.GetType().Name + ": " + ex.Message + ">"; }
        }

        /// <summary>Short single-line rendering used in log messages ("Connect(baud: 9600) → true").</summary>
        public static string Brief(object? value, int maxLength = 200)
        {
            string s;
            try
            {
                switch (value)
                {
                    case null: s = "null"; break;
                    case string str: s = "\"" + str + "\""; break;
                    case char c: s = "'" + c + "'"; break;
                    case bool b: s = b ? "true" : "false"; break;
                    case Enum e: s = e.ToString(); break;
                    case IFormattable f when IsPrimitiveLike(value.GetType()): s = f.ToString(null, CultureInfo.InvariantCulture); break;
                    case Exception ex: s = ex.GetType().Name + ": " + ex.Message; break;
                    case Task t: s = TypeName(t.GetType()) + "(" + t.Status + ")"; break;
                    default:
                        var node = Dump(value, 1, 10, maxLength);
                        s = node == null ? "null" : node.ToJsonString(Protocol.Json.Options);
                        break;
                }
            }
            catch (Exception ex)
            {
                s = "<" + ex.GetType().Name + ">";
            }
            s = s.Replace("\r", "\\r").Replace("\n", "\\n");
            return s.Length > maxLength ? s.Substring(0, maxLength) + "…" : s;
        }

        /// <summary>One-line identification of an instance: its ToString() when overridden, else the type name.</summary>
        public static string Preview(object? value, int maxLength = 120)
        {
            if (value == null) return "null";
            var t = value.GetType();
            var s = OverridesToString(t) ? SafeToString(value) : null;
            if (string.IsNullOrEmpty(s)) return TypeName(t);
            s = s!.Replace('\r', ' ').Replace('\n', ' ');
            return s.Length > maxLength ? s.Substring(0, maxLength) + "…" : s;
        }

        public static string TypeName(Type? t)
        {
            if (t == null) return "null";
            if (t.IsArray) return TypeName(t.GetElementType()) + "[" + new string(',', t.GetArrayRank() - 1) + "]";
            if (t.IsByRef) return TypeName(t.GetElementType()) + "&";
            var u = Nullable.GetUnderlyingType(t);
            if (u != null) return TypeName(u) + "?";
            if (t == typeof(int)) return "int";
            if (t == typeof(string)) return "string";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(long)) return "long";
            if (t == typeof(double)) return "double";
            if (t == typeof(float)) return "float";
            if (t == typeof(decimal)) return "decimal";
            if (t == typeof(byte)) return "byte";
            if (t == typeof(short)) return "short";
            if (t == typeof(uint)) return "uint";
            if (t == typeof(ulong)) return "ulong";
            if (t == typeof(ushort)) return "ushort";
            if (t == typeof(sbyte)) return "sbyte";
            if (t == typeof(char)) return "char";
            if (t == typeof(object)) return "object";
            if (t == typeof(void)) return "void";
            var name = t.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            if (t.IsNested && !t.IsGenericParameter && t.DeclaringType != null) name = TypeName(t.DeclaringType) + "." + name;
            if (t.IsGenericType)
            {
                var args = t.GetGenericArguments();
                // Nested types repeat the outer type's arguments; show only this type's own.
                var own = t.IsNested && t.DeclaringType != null && t.DeclaringType.IsGenericType
                    ? args.Skip(t.DeclaringType.GetGenericArguments().Length).ToArray()
                    : args;
                if (own.Length > 0) name += "<" + string.Join(", ", own.Select(TypeName)) + ">";
            }
            return name;
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : v > max ? max : v;

        private static bool IsPrimitiveLike(Type t)
            => t.IsPrimitive || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateTimeOffset) || t == typeof(TimeSpan) || t == typeof(Guid);

        private static JsonNode? DumpCore(object? v, int depth, Ctx c)
        {
            if (v == null) return null;
            if (++c.Nodes > c.O.MaxNodes) return "<truncated: output too large>";

            switch (v)
            {
                case string s: return Trunc(s, c);
                case bool b: return b;
                case char ch: return ch.ToString();
                case byte n: return n;
                case sbyte n: return n;
                case short n: return n;
                case ushort n: return n;
                case int n: return n;
                case uint n: return n;
                case long n: return n;
                case ulong n: return n;
                case float f: return float.IsNaN(f) || float.IsInfinity(f) ? (JsonNode)f.ToString(CultureInfo.InvariantCulture) : f;
                case double d: return double.IsNaN(d) || double.IsInfinity(d) ? (JsonNode)d.ToString(CultureInfo.InvariantCulture) : d;
                case decimal m: return m;
                case Enum e: return e.ToString();
                case DateTime dt: return dt.ToString("o", CultureInfo.InvariantCulture);
                case DateTimeOffset dto: return dto.ToString("o", CultureInfo.InvariantCulture);
                case TimeSpan ts: return ts.ToString("c", CultureInfo.InvariantCulture);
                case Guid g: return g.ToString();
                case IntPtr p: return "0x" + p.ToInt64().ToString("X", CultureInfo.InvariantCulture);
                case UIntPtr up: return "0x" + up.ToUInt64().ToString("X", CultureInfo.InvariantCulture);
                case Type ty: return "Type " + TypeName(ty);
                case Delegate del: return "Delegate " + (del.Method.DeclaringType != null ? TypeName(del.Method.DeclaringType) + "." : "") + del.Method.Name;
                case MemberInfo mi: return mi.MemberType + " " + (mi.DeclaringType != null ? TypeName(mi.DeclaringType) + "." : "") + mi.Name;
                case Assembly asm: return "Assembly " + asm.FullName;
                case Uri uri: return uri.ToString();
                case Version ver: return ver.ToString();
                case IPAddress ip: return ip.ToString();
                case EndPoint ep: return ep.ToString();
                case CultureInfo ci: return "Culture " + ci.Name;
                case Encoding enc: return "Encoding " + enc.WebName;
                case StringBuilder sb: return Trunc(sb.ToString(), c);
                case CancellationToken tok: return tok.IsCancellationRequested ? "CancellationToken(cancelled)" : "CancellationToken";
                case JsonNode jn: return jn.DeepClone();
                case JsonElement je: return JsonNode.Parse(je.GetRawText());
                case Exception ex: return DumpException(ex, depth, c);
                case byte[] bytes: return DumpBytes(bytes, c);
                case Task task: return DumpTask(task, depth, c);
                case DBNull _: return "DBNull";
                case Pointer _: return "<pointer>";
            }

            var t = v.GetType();
            if (v is Stream stream) return DumpStream(stream);
            if (ValueTasks.IsValueTask(t)) return DumpValueTask(v, depth, c);
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Lazy<>)) return DumpLazy(v, t, depth, c);

            if (depth >= c.O.MaxDepth) return Summary(v, t, c);

            bool isRef = !t.IsValueType;
            if (isRef && !c.Visiting.Add(v)) return "<cycle: " + TypeName(t) + ">";
            try
            {
                if (v is IDictionary dict) return DumpDictionary(dict, t, depth, c);
                if (v is Array || v is ICollection || ImplementsGenericCollection(t)) return DumpEnumerable((IEnumerable)v, depth, c);
                if (v is IEnumerable && !(v is IDictionary)) return "<" + TypeName(t) + ": lazy sequence, not enumerated>";
                return DumpObject(v, t, depth, c);
            }
            finally
            {
                if (isRef) c.Visiting.Remove(v);
            }
        }

        private static JsonNode Trunc(string s, Ctx c)
            => s.Length > c.O.MaxString ? s.Substring(0, c.O.MaxString) + "…(+" + (s.Length - c.O.MaxString) + " chars)" : s;

        private static JsonNode Summary(object v, Type t, Ctx c)
        {
            if (v is ICollection col) return "<" + TypeName(t) + " Count=" + col.Count + ">";
            var ts = OverridesToString(t) ? SafeToString(v) : null;
            return ts != null ? (JsonNode)Trunc(ts, c) : "<" + TypeName(t) + ">";
        }

        private static bool OverridesToString(Type t)
        {
            try
            {
                var m = t.GetMethod("ToString", Type.EmptyTypes);
                return m != null && m.DeclaringType != typeof(object) && m.DeclaringType != typeof(ValueType);
            }
            catch { return false; }
        }

        private static string? SafeToString(object v)
        {
            try { return v.ToString(); } catch { return null; }
        }

        private static JsonNode DumpBytes(byte[] bytes, Ctx c)
        {
            int n = Math.Min(bytes.Length, 256);
            var sb = new StringBuilder(n * 3);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
            }
            if (bytes.Length > n) sb.Append(" …");
            var o = new JsonObject { ["$type"] = "byte[]", ["length"] = bytes.Length, ["hex"] = sb.ToString() };
            // Printable preview helps with text protocols.
            var ascii = new StringBuilder(n);
            for (int i = 0; i < n; i++) ascii.Append(bytes[i] >= 32 && bytes[i] < 127 ? (char)bytes[i] : '.');
            o["ascii"] = ascii.ToString();
            return o;
        }

        private static JsonNode DumpStream(Stream s)
        {
            var o = new JsonObject { ["$type"] = TypeName(s.GetType()) };
            try { o["canRead"] = s.CanRead; o["canWrite"] = s.CanWrite; o["canSeek"] = s.CanSeek; } catch { }
            try { if (s.CanSeek) { o["position"] = s.Position; o["length"] = s.Length; } } catch { }
            return o;
        }

        private static JsonNode DumpException(Exception ex, int depth, Ctx c)
        {
            var o = new JsonObject
            {
                ["$type"] = TypeName(ex.GetType()),
                ["message"] = Trunc(ex.Message ?? "", c),
            };
            if (ex.HResult != 0) o["hresult"] = "0x" + ex.HResult.ToString("X8", CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(ex.StackTrace)) o["stackTrace"] = Trunc(ex.StackTrace!, c);
            if (ex is AggregateException agg && agg.InnerExceptions.Count > 1 && depth < 4)
            {
                var arr = new JsonArray();
                foreach (var inner in agg.InnerExceptions.Take(5)) arr.Add(DumpException(inner, depth + 1, c));
                o["inner"] = arr;
            }
            else if (ex.InnerException != null && depth < 4)
            {
                o["inner"] = DumpException(ex.InnerException, depth + 1, c);
            }
            return o;
        }

        private static JsonNode DumpTask(Task task, int depth, Ctx c)
        {
            // Result is only read when already available (never blocks). Task.Exception is not read: that would mark
            // the task as observed and hide it from TaskScheduler.UnobservedTaskException.
            var o = new JsonObject { ["$type"] = TypeName(task.GetType()), ["status"] = task.Status.ToString() };
            if (task.Status == TaskStatus.RanToCompletion)
            {
                var t = task.GetType();
                while (t != null && !(t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Task<>))) t = t.BaseType;
                if (t != null)
                {
                    var arg = t.GetGenericArguments()[0];
                    if (arg.Name != "VoidTaskResult")
                    {
                        try { o["result"] = DumpCore(t.GetProperty("Result")!.GetValue(task), depth + 1, c); } catch { }
                    }
                }
            }
            return o;
        }

        private static JsonNode DumpValueTask(object boxed, int depth, Ctx c)
        {
            var info = ValueTasks.Inspect(boxed);
            if (info.Task != null)
            {
                var o = (JsonObject)DumpTask(info.Task, depth, c);
                o["$type"] = TypeName(boxed.GetType());
                return o;
            }
            var r = new JsonObject { ["$type"] = TypeName(boxed.GetType()) };
            if (info.Completed)
            {
                r["status"] = "RanToCompletion";
                if (info.HasResult) r["result"] = DumpCore(info.Result, depth + 1, c);
            }
            else r["status"] = "pending (backed by IValueTaskSource; not inspected)";
            return r;
        }

        private static JsonNode DumpLazy(object lazy, Type t, int depth, Ctx c)
        {
            // Never force the factory: it would run on our thread and a failure would be cached forever.
            var o = new JsonObject { ["$type"] = TypeName(t) };
            try
            {
                var created = (bool)t.GetProperty("IsValueCreated")!.GetValue(lazy)!;
                o["isValueCreated"] = created;
                if (created) o["value"] = DumpCore(t.GetProperty("Value")!.GetValue(lazy), depth + 1, c);
            }
            catch (Exception ex) { o["$error"] = ex.GetType().Name; }
            return o;
        }

        private static bool ImplementsGenericCollection(Type t)
        {
            foreach (var i in t.GetInterfaces())
            {
                if (!i.IsGenericType) continue;
                var d = i.GetGenericTypeDefinition();
                if (d == typeof(ICollection<>) || d == typeof(IReadOnlyCollection<>)) return true;
            }
            return false;
        }

        private static JsonNode DumpEnumerable(IEnumerable e, int depth, Ctx c)
        {
            var arr = new JsonArray();
            int i = 0;
            int total = e is ICollection col ? col.Count : -1;
            var en = e.GetEnumerator();
            try
            {
                while (en.MoveNext())
                {
                    if (i >= c.O.MaxItems)
                    {
                        arr.Add(total >= 0 ? "…(+" + (total - i) + " more)" : "…(more)");
                        break;
                    }
                    arr.Add(DumpCore(en.Current, depth + 1, c));
                    i++;
                }
            }
            catch (Exception ex)
            {
                arr.Add("<enumeration failed: " + ex.GetType().Name + ": " + ex.Message + ">");
            }
            finally
            {
                (en as IDisposable)?.Dispose();
            }
            return arr;
        }

        private static JsonNode DumpDictionary(IDictionary dict, Type t, int depth, Ctx c)
        {
            var o = new JsonObject { ["$type"] = TypeName(t), ["$count"] = SafeCount(dict) };
            int i = 0;
            try
            {
                foreach (DictionaryEntry kv in dict)
                {
                    if (i >= c.O.MaxItems) { o["…"] = "(more)"; break; }
                    var key = kv.Key is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : (kv.Key?.ToString() ?? "null");
                    if (o.ContainsKey(key)) key = key + "#" + i;
                    o[key] = DumpCore(kv.Value, depth + 1, c);
                    i++;
                }
            }
            catch (Exception ex)
            {
                o["$error"] = ex.GetType().Name + ": " + ex.Message;
            }
            return o;
        }

        private static int SafeCount(ICollection c)
        {
            try { return c.Count; } catch { return -1; }
        }

        private static JsonNode DumpObject(object v, Type t, int depth, Ctx c)
        {
            var o = new JsonObject { ["$type"] = TypeName(t) };
            foreach (var a in GetAccessors(t))
            {
                if (c.Nodes > c.O.MaxNodes) { o["…"] = "<truncated>"; break; }
                object? value;
                try { value = a.Get(v); }
                catch (TargetInvocationException tie) { o[a.Name] = "<" + (tie.InnerException ?? tie).GetType().Name + ": " + (tie.InnerException ?? tie).Message + ">"; continue; }
                catch (Exception ex) { o[a.Name] = "<" + ex.GetType().Name + ": " + ex.Message + ">"; continue; }
                o[a.Name] = DumpCore(value, depth + 1, c);
            }
            if (o.Count == 1)
            {
                var s = OverridesToString(t) ? SafeToString(v) : null;
                if (s != null) o["$value"] = Trunc(s, c);
            }
            return o;
        }

        internal static bool IsFrameworkAssembly(Assembly a)
        {
            return FrameworkCache.GetOrAdd(a, asm =>
            {
                var n = asm.GetName().Name ?? "";
                return n == "mscorlib" || n == "netstandard" || n == "System" || n == "WindowsBase" || n == "PresentationCore" || n == "PresentationFramework"
                    || n.StartsWith("System.", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal);
            });
        }

        private static Accessor[] GetAccessors(Type type) => AccessorCache.GetOrAdd(type, BuildAccessors);

        private static Accessor[] BuildAccessors(Type type)
        {
            var list = new List<Accessor>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

            // User types: all fields (incl. private) through the hierarchy, then public computed properties.
            // Framework types: public properties only (their private fields are noise).
            var chain = new List<Type>();
            for (var t = type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType) chain.Add(t);
            chain.Reverse();

            foreach (var t in chain)
            {
                if (IsFrameworkAssembly(t.Assembly)) continue;
                foreach (var f in t.GetFields(Inst))
                {
                    var name = f.Name;
                    if (name.StartsWith("<", StringComparison.Ordinal))
                    {
                        var end = name.IndexOf(">k__BackingField", StringComparison.Ordinal);
                        if (end <= 1) continue; // other compiler-generated fields
                        name = name.Substring(1, end - 1);
                    }
                    if (f.FieldType.IsPointer || IsByRefLike(f.FieldType)) continue;
                    if (!names.Add(name)) name = TypeName(t) + "." + name;
                    var field = f;
                    list.Add(new Accessor { Name = name, Get = o => field.GetValue(o) });
                }
            }

            foreach (var t in chain)
            {
                bool framework = IsFrameworkAssembly(t.Assembly);
                foreach (var p in t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
                    var getter = p.GetGetMethod();
                    if (getter == null) continue;
                    if (p.PropertyType.IsPointer || IsByRefLike(p.PropertyType)) continue;
                    if (!framework && IsAutoProperty(p)) continue; // already shown via its backing field
                    // Getters that hand out pending work (tasks, lazies, enumerators) are never called by the dumper.
                    if (IsDeferredType(p.PropertyType)) continue;
                    // Framework types: only simple values (Process.StandardOutput and the like have side effects).
                    if (framework && (UnsafeGetterNames.Contains(p.Name) || !IsSimpleValueType(p.PropertyType))) continue;
                    if (names.Contains(p.Name)) continue;
                    names.Add(p.Name);
                    var prop = p;
                    list.Add(new Accessor { Name = p.Name, Get = o => prop.GetValue(o, null) });
                }
            }
            return list.ToArray();
        }

        private static readonly HashSet<string> UnsafeGetterNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Result", "Value", "StandardOutput", "StandardError", "StandardInput", "BaseStream", "Exception", "AsyncWaitHandle", "WaitHandle",
        };

        /// <summary>Types whose getters would start or wait for work (tasks, lazies, enumerators).</summary>
        private static bool IsDeferredType(Type t)
        {
            if (typeof(Task).IsAssignableFrom(t) || ValueTasks.IsValueTask(t)) return true;
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Lazy<>)) return true;
            return typeof(System.Collections.IEnumerator).IsAssignableFrom(t);
        }

        private static bool IsSimpleValueType(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            return u.IsPrimitive || u.IsEnum || u == typeof(string) || u == typeof(decimal) || u == typeof(DateTime) || u == typeof(DateTimeOffset)
                   || u == typeof(TimeSpan) || u == typeof(Guid) || u == typeof(Uri) || u == typeof(Version) || typeof(EndPoint).IsAssignableFrom(u)
                   || u == typeof(IPAddress) || u == typeof(Encoding);
        }

        private static bool IsAutoProperty(PropertyInfo p)
        {
            var t = p.DeclaringType;
            if (t == null) return false;
            return t.GetField("<" + p.Name + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic) != null;
        }

        internal static bool IsByRefLike(Type t)
        {
            try
            {
                if (!t.IsValueType) return false;
                foreach (var a in t.GetCustomAttributesData())
                    if (a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute") return true;
            }
            catch { }
            return false;
        }
    }
}

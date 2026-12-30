using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using DevRpc.Protocol;

namespace DevRpc.Runtime
{
    /// <summary>Converts agent-supplied JSON into CLR values. Tolerant of common agent habits (numbers as strings, JSON inside strings).</summary>
    internal static class ArgBinder
    {
        internal static readonly JsonSerializerOptions Options = CreateOptions();

        private static JsonSerializerOptions CreateOptions()
        {
            var o = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                IncludeFields = true,
                AllowTrailingCommas = true,
                NumberHandling = JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.AllowNamedFloatingPointLiterals,
                ReadCommentHandling = JsonCommentHandling.Skip,
            };
            o.Converters.Add(new JsonStringEnumConverter());
            return o;
        }

        public static object? Convert(JsonNode? node, Type type, string what)
        {
            if (type.IsByRef) type = type.GetElementType()!;
            if (node == null)
            {
                if (!type.IsValueType || Nullable.GetUnderlyingType(type) != null) return null;
                throw new RpcException(what + ": null is not valid for " + Dumper.TypeName(type) + ".");
            }
            if (type == typeof(object)) return ToPlain(node);
            if (type == typeof(JsonNode) || type == typeof(JsonObject) || type == typeof(JsonArray)) return node.DeepClone();
            if (type == typeof(JsonElement)) return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();

            var str = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (str != null)
            {
                var special = ParseSpecial(str, type);
                if (special.Item1) return special.Item2;
            }
            try
            {
                return node.Deserialize(type, Options);
            }
            catch (Exception ex)
            {
                if (str != null && type != typeof(string))
                {
                    // JSON inside a string: "{\"a\":1}" or "[1,2]"
                    try
                    {
                        var parsed = JsonNode.Parse(str);
                        if (parsed != null) return parsed.Deserialize(type, Options);
                    }
                    catch { }
                    try
                    {
                        var conv = TypeDescriptor.GetConverter(type);
                        if (conv != null && conv.CanConvertFrom(typeof(string))) return conv.ConvertFromInvariantString(str);
                    }
                    catch { }
                }
                if (type == typeof(string)) return node.ToJsonString();
                throw new RpcException(what + ": cannot convert " + Shorten(node.ToJsonString()) + " to " + Dumper.TypeName(type) + " (" + ex.Message + ").");
            }
        }

        private static (bool, object?) ParseSpecial(string s, Type type)
        {
            try
            {
                if (type == typeof(IPAddress)) return (true, IPAddress.Parse(s));
                if (type == typeof(Uri)) return (true, new Uri(s, UriKind.RelativeOrAbsolute));
                if (type == typeof(Version)) return (true, Version.Parse(s));
                if (type == typeof(TimeSpan) || type == typeof(TimeSpan?)) return (true, TimeSpan.Parse(s, CultureInfo.InvariantCulture));
                if (type == typeof(Encoding)) return (true, Encoding.GetEncoding(s));
                if (type == typeof(byte[]))
                {
                    var hex = s.Replace(" ", "").Replace("-", "");
                    if (hex.Length % 2 == 0 && hex.All(Uri.IsHexDigit) && hex.Length > 0)
                    {
                        var bytes = new byte[hex.Length / 2];
                        for (int i = 0; i < bytes.Length; i++) bytes[i] = byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        return (true, bytes);
                    }
                }
            }
            catch (Exception ex)
            {
                throw new RpcException("cannot convert \"" + Shorten(s) + "\" to " + Dumper.TypeName(type) + ": " + ex.Message);
            }
            return (false, null);
        }

        /// <summary>For object-typed targets: JSON value → string/bool/int/long/double, containers stay JsonNode.</summary>
        public static object? ToPlain(JsonNode node)
        {
            if (node is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s)) return s;
                if (v.TryGetValue<bool>(out var b)) return b;
                if (v.TryGetValue<int>(out var i)) return i;
                if (v.TryGetValue<long>(out var l)) return l;
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<JsonElement>(out var e))
                {
                    switch (e.ValueKind)
                    {
                        case JsonValueKind.String: return e.GetString();
                        case JsonValueKind.True: return true;
                        case JsonValueKind.False: return false;
                        case JsonValueKind.Number:
                            if (e.TryGetInt32(out var ei)) return ei;
                            if (e.TryGetInt64(out var el)) return el;
                            return e.GetDouble();
                    }
                }
            }
            return node.DeepClone();
        }

        public static string Shorten(string s, int max = 120) => s.Length > max ? s.Substring(0, max) + "…" : s;
    }

    /// <summary>
    /// Runs code on the thread an object belongs to (WinForms controls, WPF dispatcher objects). Synchronous calls
    /// have a timeout and at most one call waits for a UI thread at a time, so a hung UI thread can never stall
    /// DevRpc's own timer or pile up blocked threads.
    /// </summary>
    internal static class Affinity
    {
        public const int DefaultTimeoutMs = 10_000;

        private static readonly object Lock = new object();
        private static Task? s_pendingUi;

        private sealed class Ui
        {
            public Func<bool> Required = null!;
            public Func<Func<object?>, object?> Invoke = null!;
        }

        public static Task<object?> Run(object? target, Func<object?> func)
        {
            var ui = Dispatcher(target);
            if (ui != null) return Task.Run(() => Unwrap(() => ui.Invoke(func)));
            return Task.Run(func);
        }

        public static object? RunSync(object? target, Func<object?> func, int timeoutMs = DefaultTimeoutMs)
        {
            var ui = Dispatcher(target);
            if (ui == null || !ui.Required()) return func();
            Task<object?> task;
            lock (Lock)
            {
                if (s_pendingUi != null && !s_pendingUi.IsCompleted)
                    throw new TimeoutException("The UI thread is busy: an earlier DevRpc call to it has not returned yet.");
                task = Task.Run(() => Unwrap(() => ui.Invoke(func)));
                s_pendingUi = task;
            }
            if (!task.Wait(timeoutMs))
                throw new TimeoutException("The UI thread did not run the call within " + timeoutMs + " ms (it may be blocked).");
            return task.GetAwaiter().GetResult();
        }

        private static object? Unwrap(Func<object?> f)
        {
            try { return f(); }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }

        private static Ui? Dispatcher(object? target)
        {
            if (target == null) return null;
            try
            {
                for (var t = target.GetType(); t != null; t = t.BaseType)
                {
                    if (t.FullName == "System.Windows.Forms.Control")
                    {
                        var invokeRequired = t.GetProperty("InvokeRequired");
                        var invoke = t.GetMethod("Invoke", new[] { typeof(Delegate) });
                        if (invokeRequired == null || invoke == null) return null;
                        return new Ui
                        {
                            Required = () => (bool)invokeRequired.GetValue(target)!,
                            Invoke = f => invoke.Invoke(target, new object[] { f }),
                        };
                    }
                    if (t.FullName == "System.Windows.Threading.DispatcherObject")
                    {
                        var dispatcher = t.GetProperty("Dispatcher")?.GetValue(target);
                        if (dispatcher == null) return null;
                        var dt = dispatcher.GetType();
                        var check = dt.GetMethod("CheckAccess", Type.EmptyTypes);
                        var invoke = dt.GetMethod("Invoke", new[] { typeof(Delegate), typeof(object[]) });
                        if (check == null || invoke == null) return null;
                        return new Ui
                        {
                            Required = () => !(bool)check.Invoke(dispatcher, null)!,
                            Invoke = f => invoke.Invoke(dispatcher, new object[] { f, Array.Empty<object>() }),
                        };
                    }
                }
            }
            catch { }
            return null;
        }
    }

    /// <summary>A readable (and possibly writable) location reached through a path.</summary>
    internal sealed class Slot
    {
        public string Path = "";
        public Type ValueType = typeof(object);
        public object? Owner;
        public Slot? Parent;
        public Func<object?, object?> Getter = _ => null;
        public Action<object?, object?>? Setter;
        public ExposedMember? Exposed;
        public string? ReadOnlyReason;

        /// <summary>Reads on the owner's UI thread when it has one (WinForms/WPF objects are thread-affine).</summary>
        public object? Get() => Affinity.RunSync(Owner, () => Getter(Owner));

        public void Set(object? value)
        {
            if (Setter == null) throw new RpcException(Path + " cannot be written" + (ReadOnlyReason != null ? ": " + ReadOnlyReason : "."));
            var setter = Setter;
            Affinity.RunSync(Owner, () => { setter(Owner, value); return null; });
            // Owner may be a boxed struct obtained from the parent: write the modified copy back.
            if (Owner != null && Owner.GetType().IsValueType && Parent != null) Parent.Set(Owner);
        }
    }

    /// <summary>
    /// Resolves "Type.Member.Sub[0].Field" paths. The root must be an exposed member or an exposed type
    /// (its instance); further segments may reach any field or property, public or not.
    /// </summary>
    internal static class PathResolver
    {
        private sealed class Segment
        {
            public string Name = "";
            public readonly List<string> Indexers = new List<string>();
        }

        public static Slot Resolve(string path, int? instanceId)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new RpcException("'path' is required.");
            var segments = Parse(path.Trim());

            Slot? slot = null;
            int used = 0;
            for (int k = segments.Count; k >= 1 && slot == null; k--)
            {
                if (segments.Take(k - 1).Any(s => s.Indexers.Count > 0)) continue;
                var name = string.Join(".", segments.Take(k).Select(s => s.Name));
                var members = Catalog.FindMembers(name).Where(m => m.Kind == MemberKind.Field || m.Kind == MemberKind.Property).ToList();
                if (members.Count > 1)
                    throw new RpcException("'" + name + "' is ambiguous: " + string.Join(", ", members.Select(m => m.Id)) + ".");
                if (members.Count == 1)
                {
                    slot = MemberSlot(members[0], instanceId);
                    used = k;
                    break;
                }
                var type = Catalog.FindType(name);
                if (type != null)
                {
                    slot = TypeSlot(type, instanceId);
                    used = k;
                }
            }
            if (slot == null)
            {
                var anyMember = Catalog.FindMembers(segments[0].Name);
                if (anyMember.Count > 0 && anyMember.All(m => m.Kind == MemberKind.Method || m.Kind == MemberKind.Event))
                    throw new RpcException("'" + anyMember[0].Id + "' is a " + anyMember[0].Kind.ToString().ToLowerInvariant() + "; use invoke/watch instead of get/set.");
                throw new RpcException("No exposed field, property or type matches '" + path + "'. Use the catalog to see what is exposed.");
            }

            foreach (var ix in segments[used - 1].Indexers) slot = IndexSlot(slot, ix);
            for (int i = used; i < segments.Count; i++)
            {
                slot = ChildSlot(slot, segments[i].Name);
                foreach (var ix in segments[i].Indexers) slot = IndexSlot(slot, ix);
            }
            return slot;
        }

        public static object? ResolveInstance(ExposedType type, int? instanceId)
        {
            if (instanceId.HasValue)
            {
                var obj = InstanceRegistry.Get(instanceId.Value);
                if (obj == null) throw new RpcException("Instance #" + instanceId + " does not exist (or was garbage collected).");
                if (!InstanceRegistry.IsAssignable(type.Type, obj.GetType()))
                    throw new RpcException("Instance #" + instanceId + " is a " + Dumper.TypeName(obj.GetType()) + ", not a " + type.Display + ".");
                return obj;
            }
            var live = InstanceRegistry.Of(type.Type);
            if (live.Count == 1) return live[0].Value;
            if (live.Count == 0)
                throw new RpcException("No live instance of " + type.Display + ". Instances are tracked when constructed after DevRpc started "
                                       + "(or registered with DevRpcAgent.Track(obj)).");
            throw new RpcException(live.Count + " live instances of " + type.Display + "; pass 'instance' with one of: "
                                   + string.Join(", ", live.Take(20).Select(kv => "#" + kv.Key + " " + Dumper.Preview(kv.Value, 60))) + ".");
        }

        private static Slot MemberSlot(ExposedMember m, int? instanceId)
        {
            object? owner = m.IsStatic ? null : ResolveInstance(m.Owner, instanceId);
            var slot = new Slot { Path = m.Id, Owner = owner, Exposed = m, ValueType = m.ValueType };
            var member = owner != null ? MapToRuntime(m.Member, owner.GetType()) : m.Member;
            Bind(slot, member);
            if (m.ReadOnly)
            {
                slot.Setter = null;
                slot.ReadOnlyReason = "marked [DevRpc(ReadOnly = true)]";
            }
            return slot;
        }

        private static Slot TypeSlot(ExposedType type, int? instanceId)
        {
            if (type.IsStaticClass || (!instanceId.HasValue && InstanceRegistry.Of(type.Type).Count == 0 && type.Members.All(m => m.IsStatic)))
            {
                // Static snapshot of the type's exposed state.
                return new Slot
                {
                    Path = type.Display,
                    ValueType = typeof(JsonObject),
                    Getter = _ => StaticSnapshot(type),
                    ReadOnlyReason = "a type is not assignable; target a member",
                };
            }
            var instance = ResolveInstance(type, instanceId);
            return new Slot
            {
                Path = type.Display + "#" + InstanceRegistry.IdOf(instance!),
                ValueType = instance!.GetType(),
                Getter = _ => instance,
                ReadOnlyReason = "an instance is not assignable; target a member",
            };
        }

        private static JsonObject StaticSnapshot(ExposedType type)
        {
            var o = new JsonObject { ["$type"] = type.Display };
            foreach (var f in type.Type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.Name.IndexOf('<') >= 0 && f.Name.IndexOf(">k__BackingField", StringComparison.Ordinal) < 0) continue;
                var name = f.Name.StartsWith("<", StringComparison.Ordinal) ? f.Name.Substring(1, f.Name.IndexOf('>') - 1) : f.Name;
                try { o[name] = Dumper.Dump(f.GetValue(null), 2); } catch (Exception ex) { o[name] = "<" + ex.GetType().Name + ">"; }
            }
            foreach (var m in type.Members.Where(m => m.IsStatic && m.Kind == MemberKind.Property))
            {
                if (o.ContainsKey(m.Name)) continue;
                try { o[m.Name] = Dumper.Dump(((PropertyInfo)m.Member).GetValue(null), 2); } catch (Exception ex) { o[m.Name] = "<" + ex.GetType().Name + ">"; }
            }
            return o;
        }

        /// <summary>Maps a member of an open generic definition to the closed runtime type of the instance.</summary>
        internal static MemberInfo MapToRuntime(MemberInfo member, Type runtimeType)
        {
            var declaring = member.DeclaringType;
            if (declaring == null || !declaring.IsGenericTypeDefinition) return member;
            for (var t = runtimeType; t != null; t = t.BaseType)
            {
                if (!t.IsGenericType || t.GetGenericTypeDefinition() != declaring) continue;
                foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (m.MetadataToken == member.MetadataToken && m.Module == member.Module) return m;
            }
            return member;
        }

        private static void Bind(Slot slot, MemberInfo member)
        {
            switch (member)
            {
                case FieldInfo f:
                    slot.ValueType = f.FieldType;
                    slot.Getter = o => f.GetValue(o);
                    if (f.IsLiteral) slot.ReadOnlyReason = "it is a constant";
                    else if (f.IsInitOnly && f.IsStatic) slot.Setter = (o, v) => SetStaticReadonly(f, v);
                    else slot.Setter = (o, v) => f.SetValue(o, v);
                    break;
                case PropertyInfo p:
                    slot.ValueType = p.PropertyType;
                    var getter = p.GetGetMethod(true);
                    if (getter != null) slot.Getter = o => p.GetValue(o, null);
                    else slot.Getter = _ => throw new RpcException(slot.Path + " has no getter.");
                    if (p.GetSetMethod(true) != null) slot.Setter = (o, v) => p.SetValue(o, v, null);
                    else
                    {
                        var backing = ExposedMember.BackingField(p);
                        if (backing != null) slot.Setter = (o, v) => backing.SetValue(o, v);
                        else slot.ReadOnlyReason = "the property has no setter";
                    }
                    break;
                default:
                    throw new RpcException(member.Name + " is not a field or property.");
            }
        }

        private static void SetStaticReadonly(FieldInfo f, object? v)
        {
            try { f.SetValue(null, v); }
            catch (FieldAccessException)
            {
                throw new RpcException("static readonly field " + f.Name + " cannot be changed after type initialization on this runtime.");
            }
        }

        private static Slot ChildSlot(Slot parent, string name)
        {
            var owner = parent.Get();
            if (owner == null) throw new RpcException(parent.Path + " is null; cannot read ." + name + ".");
            var type = owner.GetType();
            var member = FindMember(type, name, StringComparison.Ordinal) ?? FindMember(type, name, StringComparison.OrdinalIgnoreCase);
            if (member == null)
                throw new RpcException(Dumper.TypeName(type) + " has no field or property '" + name + "'. Available: "
                                       + string.Join(", ", AvailableMembers(type).Take(40)) + ".");
            var slot = new Slot { Path = parent.Path + "." + name, Owner = owner, Parent = parent };
            Bind(slot, member);
            return slot;
        }

        private static MemberInfo? FindMember(Type type, string name, StringComparison cmp)
        {
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = type; t != null && t != typeof(object); t = t.BaseType)
            {
                foreach (var p in t.GetProperties(F))
                    if (p.GetIndexParameters().Length == 0 && string.Equals(p.Name, name, cmp)) return p;
                foreach (var f in t.GetFields(F))
                    if (string.Equals(f.Name, name, cmp)) return f;
            }
            return null;
        }

        private static IEnumerable<string> AvailableMembers(Type type)
        {
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            return type.GetProperties(F).Where(p => p.GetIndexParameters().Length == 0).Select(p => p.Name)
                .Concat(type.GetFields(F).Where(f => f.Name.IndexOf('<') < 0).Select(f => f.Name))
                .Distinct();
        }

        private static Slot IndexSlot(Slot parent, string indexer)
        {
            var owner = parent.Get();
            if (owner == null) throw new RpcException(parent.Path + " is null; cannot index [" + indexer + "].");
            var key = indexer.Trim();
            var keyText = key.Length >= 2 && (key[0] == '"' && key[key.Length - 1] == '"' || key[0] == '\'' && key[key.Length - 1] == '\'')
                ? key.Substring(1, key.Length - 2)
                : key;
            var path = parent.Path + "[" + indexer + "]";

            if (owner is IDictionary dict)
            {
                var keyType = DictionaryKeyType(owner.GetType()) ?? typeof(string);
                var k = ArgBinder.Convert(JsonValue.Create(keyText), keyType, "key");
                if (k == null) throw new RpcException("Dictionary key cannot be null.");
                return new Slot
                {
                    Path = path, Owner = owner, Parent = parent, ValueType = DictionaryValueType(owner.GetType()) ?? typeof(object),
                    Getter = o => ((IDictionary)o!).Contains(k) ? ((IDictionary)o)[k] : throw new RpcException("Key '" + keyText + "' not found in " + parent.Path + "."),
                    Setter = (o, v) => ((IDictionary)o!)[k] = v,
                };
            }
            if (!int.TryParse(keyText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                throw new RpcException(path + ": index must be an integer for " + Dumper.TypeName(owner.GetType()) + ".");
            if (owner is Array arr)
            {
                if (arr.Rank != 1) throw new RpcException("Multi-dimensional arrays are not supported in paths.");
                if (index < 0 || index >= arr.Length) throw new RpcException(path + ": index out of range (length " + arr.Length + ").");
                return new Slot { Path = path, Owner = owner, Parent = parent, ValueType = owner.GetType().GetElementType()!, Getter = o => ((Array)o!).GetValue(index), Setter = (o, v) => ((Array)o!).SetValue(v, index) };
            }
            if (owner is IList list)
            {
                if (index < 0 || index >= list.Count) throw new RpcException(path + ": index out of range (count " + list.Count + ").");
                var elementType = owner.GetType().IsGenericType ? owner.GetType().GetGenericArguments().FirstOrDefault() ?? typeof(object) : typeof(object);
                return new Slot { Path = path, Owner = owner, Parent = parent, ValueType = elementType, Getter = o => ((IList)o!)[index], Setter = (o, v) => ((IList)o!)[index] = v };
            }
            if (owner is IEnumerable seq && !(owner is string))
            {
                return new Slot
                {
                    Path = path, Owner = owner, Parent = parent, ValueType = typeof(object),
                    Getter = o =>
                    {
                        int i = 0;
                        foreach (var item in (IEnumerable)o!) { if (i++ == index) return item; }
                        throw new RpcException(path + ": index out of range.");
                    },
                    ReadOnlyReason = "the sequence is not indexable",
                };
            }
            throw new RpcException(Dumper.TypeName(owner.GetType()) + " cannot be indexed.");
        }

        private static Type? DictionaryKeyType(Type t)
        {
            foreach (var i in t.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>)) return i.GetGenericArguments()[0];
            return null;
        }

        private static Type? DictionaryValueType(Type t)
        {
            foreach (var i in t.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDictionary<,>)) return i.GetGenericArguments()[1];
            return null;
        }

        private static List<Segment> Parse(string path)
        {
            var list = new List<Segment>();
            var cur = new Segment();
            var sb = new StringBuilder();
            int i = 0;
            while (i < path.Length)
            {
                var c = path[i];
                if (c == '.')
                {
                    cur.Name = sb.ToString();
                    list.Add(cur);
                    cur = new Segment();
                    sb.Clear();
                    i++;
                }
                else if (c == '[')
                {
                    int depth = 0, j = i;
                    bool inQuote = false;
                    char quote = '\0';
                    for (; j < path.Length; j++)
                    {
                        var d = path[j];
                        if (inQuote) { if (d == quote) inQuote = false; continue; }
                        if (d == '"' || d == '\'') { inQuote = true; quote = d; continue; }
                        if (d == '[') depth++;
                        else if (d == ']' && --depth == 0) break;
                    }
                    if (j >= path.Length) throw new RpcException("Unbalanced '[' in path '" + path + "'.");
                    cur.Indexers.Add(path.Substring(i + 1, j - i - 1));
                    i = j + 1;
                }
                else
                {
                    sb.Append(c);
                    i++;
                }
            }
            cur.Name = sb.ToString();
            list.Add(cur);
            if (list.Any(s => s.Name.Length == 0 && s.Indexers.Count == 0)) throw new RpcException("Invalid path '" + path + "'.");
            return list;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using DevRpc.Woven;

namespace DevRpc.Runtime
{
    internal enum MemberKind { Method, Property, Field, Event }

    internal sealed class ExposedMember
    {
        public string Id = "";
        public string Name = "";
        public MemberKind Kind;
        public MemberInfo Member = null!;
        public ExposedType Owner = null!;
        public bool IsStatic;
        public string? Description;
        public bool ReadOnly;
        public bool ListenAtStart;
        public bool Woven;
        public string Signature = "";
        public Type ValueType = typeof(void);

        public MethodInfo? Method => Member as MethodInfo;
        public bool CanWrite
        {
            get
            {
                if (ReadOnly) return false;
                switch (Member)
                {
                    case FieldInfo f: return !f.IsLiteral;
                    case PropertyInfo p: return p.CanWrite || BackingField(p) != null;
                    default: return false;
                }
            }
        }

        internal static FieldInfo? BackingField(PropertyInfo p)
            => p.DeclaringType?.GetField("<" + p.Name + ">k__BackingField", BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic);
    }

    internal sealed class ExposedType
    {
        public Type Type = null!;
        public string Display = "";
        public string FullDisplay = "";
        public string? Description;
        public bool Attributed;
        public bool IsStaticClass;
        public readonly List<ExposedMember> Members = new List<ExposedMember>();
    }

    /// <summary>Discovers [DevRpc] members in registered assemblies.</summary>
    internal static class Catalog
    {
        /// <summary>Methods never exposed implicitly by a class-level [DevRpc]. Must match the weaver.</summary>
        internal static readonly HashSet<string> ImplicitExclusions = new HashSet<string>(StringComparer.Ordinal)
        {
            "ToString", "Equals", "GetHashCode", "GetType", "Finalize", "Deconstruct", "PrintMembers", "MemberwiseClone",
        };

        private static readonly object Lock = new object();
        private static readonly HashSet<Assembly> Assemblies = new HashSet<Assembly>();
        private static List<ExposedType> s_types = new List<ExposedType>();
        private static List<ExposedMember> s_members = new List<ExposedMember>();
        private static bool s_dirty = true;
        private static bool s_loadHooked;

        /// <summary>Raised when an assembly with exposed members was added.</summary>
        public static event Action? Changed;

        public static void Register(Assembly assembly)
        {
            if (assembly == null || assembly == typeof(Catalog).Assembly) return;
            bool added;
            lock (Lock)
            {
                added = Assemblies.Add(assembly);
                if (added) s_dirty = true;
            }
            if (added)
            {
                try { Changed?.Invoke(); } catch { }
            }
        }

        /// <summary>Registers already loaded assemblies that reference DevRpc and watches for new ones.</summary>
        public static void ScanLoaded()
        {
            lock (Lock)
            {
                if (!s_loadHooked)
                {
                    s_loadHooked = true;
                    AppDomain.CurrentDomain.AssemblyLoad += (_, e) =>
                    {
                        try { if (ReferencesDevRpc(e.LoadedAssembly)) Register(e.LoadedAssembly); } catch { }
                    };
                }
            }
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { if (ReferencesDevRpc(a)) Register(a); } catch { }
            }
        }

        private static bool ReferencesDevRpc(Assembly a)
        {
            if (a.IsDynamic || a == typeof(Catalog).Assembly) return false;
            var own = typeof(Catalog).Assembly.GetName().Name;
            foreach (var r in a.GetReferencedAssemblies())
                if (string.Equals(r.Name, own, StringComparison.Ordinal)) return true;
            return false;
        }

        public static IReadOnlyList<ExposedType> Types
        {
            get { EnsureBuilt(); lock (Lock) return s_types; }
        }

        public static IReadOnlyList<ExposedMember> Members
        {
            get { EnsureBuilt(); lock (Lock) return s_members; }
        }

        public static void Invalidate()
        {
            lock (Lock) s_dirty = true;
        }

        /// <summary>
        /// Builds outside <see cref="Lock"/> (reflection can load assemblies, which re-enters Register), but under
        /// <see cref="BuildLock"/> so a reader never sees "built" while a build is still in progress.
        /// </summary>
        private static void EnsureBuilt()
        {
            lock (BuildLock)
            {
                Assembly[] assemblies;
                lock (Lock)
                {
                    if (!s_dirty) return;
                    assemblies = Assemblies.ToArray();
                    s_dirty = false;
                }
                var (types, members) = Build(assemblies);
                lock (Lock)
                {
                    s_types = types;
                    s_members = members;
                }
            }
        }

        private static readonly object BuildLock = new object();

        private static (List<ExposedType>, List<ExposedMember>) Build(Assembly[] assemblies)
        {
            var types = new List<ExposedType>();
            foreach (var asm in assemblies.OrderBy(a => a.FullName, StringComparer.Ordinal))
            {
                foreach (var type in SafeGetTypes(asm))
                {
                    try
                    {
                        var et = Describe(type);
                        if (et != null) types.Add(et);
                    }
                    catch (Exception ex)
                    {
                        SelfLog.Write("cannot inspect " + type.FullName + ": " + ex.Message);
                    }
                }
            }

            // Short names unless they collide across namespaces.
            var collisions = new HashSet<string>(types.GroupBy(t => t.Display, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            foreach (var t in types)
                if (collisions.Contains(t.Display)) t.Display = t.FullDisplay;

            var members = new List<ExposedMember>();
            foreach (var t in types)
            {
                foreach (var m in t.Members)
                {
                    m.Id = t.Display + "." + m.Name;
                    members.Add(m);
                }
            }
            return (types, members);
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t != null)!; }
            catch { return Array.Empty<Type>(); }
        }

        private static ExposedType? Describe(Type type)
        {
            if (type.IsInterface || type.Name.IndexOf('<') >= 0) return null;
            var tattr = type.GetCustomAttribute<DevRpcAttribute>(false);
            const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

            List<ExposedMember>? members = null;
            foreach (var m in type.GetMembers(All))
            {
                if (m is ConstructorInfo || m is Type || m.Name.IndexOf('<') >= 0) continue;
                var mattr = m.GetCustomAttribute<DevRpcAttribute>(false);
                if (mattr != null && mattr.Ignore) continue;
                if (mattr == null && (tattr == null || !IsImplicitlyExposed(m))) continue;
                var em = CreateMember(m, mattr);
                if (em == null) continue;
                (members ??= new List<ExposedMember>()).Add(em);
            }
            if (tattr == null && members == null) return null;

            var et = new ExposedType
            {
                Type = type,
                Display = DisplayName(type, full: false),
                FullDisplay = DisplayName(type, full: true),
                Description = tattr?.Description,
                Attributed = tattr != null,
                IsStaticClass = type.IsAbstract && type.IsSealed,
            };
            if (members != null)
            {
                foreach (var m in members.OrderBy(m => m.Kind).ThenBy(m => m.Name, StringComparer.Ordinal))
                {
                    m.Owner = et;
                    et.Members.Add(m);
                }
            }
            return et;
        }

        internal static bool IsImplicitlyExposed(MemberInfo m)
        {
            if (m.Name.IndexOf('<') >= 0) return false;
            switch (m)
            {
                case MethodInfo mi:
                    return mi.IsPublic && !mi.IsSpecialName && !ImplicitExclusions.Contains(mi.Name);
                case PropertyInfo pi:
                    return pi.GetIndexParameters().Length == 0 && ((pi.GetGetMethod() ?? pi.GetSetMethod()) != null);
                case FieldInfo fi:
                    return fi.IsPublic && !fi.IsSpecialName;
                case EventInfo ei:
                    return ei.GetAddMethod() != null;
                default:
                    return false;
            }
        }

        private static ExposedMember? CreateMember(MemberInfo m, DevRpcAttribute? attr)
        {
            var em = new ExposedMember
            {
                Member = m,
                Name = attr?.Name ?? m.Name,
                Description = attr?.Description,
                ReadOnly = attr?.ReadOnly ?? false,
                ListenAtStart = attr?.Trace ?? false,
            };
            switch (m)
            {
                case MethodInfo mi:
                    if (mi.IsSpecialName && attr == null) return null;
                    em.Kind = MemberKind.Method;
                    em.IsStatic = mi.IsStatic;
                    em.ValueType = mi.ReturnType;
                    em.Woven = mi.IsDefined(typeof(DevRpcWovenAttribute), false);
                    em.Signature = MethodSignature(mi);
                    break;
                case PropertyInfo pi:
                    if (pi.GetIndexParameters().Length > 0) return null;
                    var acc = pi.GetGetMethod(true) ?? pi.GetSetMethod(true);
                    em.Kind = MemberKind.Property;
                    em.IsStatic = acc != null && acc.IsStatic;
                    em.ValueType = pi.PropertyType;
                    var setter = pi.GetSetMethod(true);
                    em.Signature = Dumper.TypeName(pi.PropertyType) + " " + pi.Name + " { " + (pi.CanRead ? "get; " : "")
                                   + (setter != null && !em.ReadOnly ? (setter.IsPublic ? "set; " : "private set; ") : "") + "}";
                    break;
                case FieldInfo fi:
                    em.Kind = MemberKind.Field;
                    em.IsStatic = fi.IsStatic;
                    em.ValueType = fi.FieldType;
                    em.Signature = (fi.IsLiteral ? "const " : fi.IsInitOnly ? "readonly " : "") + Dumper.TypeName(fi.FieldType) + " " + fi.Name;
                    break;
                case EventInfo ei:
                    var add = ei.GetAddMethod(true);
                    em.Kind = MemberKind.Event;
                    em.IsStatic = add != null && add.IsStatic;
                    em.ValueType = ei.EventHandlerType ?? typeof(Delegate);
                    em.Signature = "event " + Dumper.TypeName(ei.EventHandlerType) + " " + ei.Name;
                    break;
                default:
                    return null;
            }
            if (em.IsStatic) em.Signature = "static " + em.Signature;
            return em;
        }

        internal static string MethodSignature(MethodInfo mi)
        {
            var sb = new StringBuilder();
            sb.Append(Dumper.TypeName(mi.ReturnType)).Append(' ').Append(mi.Name);
            if (mi.IsGenericMethodDefinition) sb.Append('<').Append(string.Join(", ", mi.GetGenericArguments().Select(a => a.Name))).Append('>');
            sb.Append('(');
            var ps = mi.GetParameters();
            for (int i = 0; i < ps.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                var p = ps[i];
                if (p.ParameterType.IsByRef) sb.Append(p.IsOut ? "out " : p.IsIn ? "in " : "ref ");
                sb.Append(Dumper.TypeName(p.ParameterType.IsByRef ? p.ParameterType.GetElementType() : p.ParameterType)).Append(' ').Append(p.Name);
                if (p.HasDefaultValue) sb.Append(" = ").Append(Dumper.Brief(p.DefaultValue is DBNull ? null : p.DefaultValue, 40));
            }
            sb.Append(')');
            return sb.ToString();
        }

        internal static string DisplayName(Type t, bool full)
        {
            var name = t.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            if (t.IsNested && t.DeclaringType != null) return DisplayName(t.DeclaringType, full) + "." + name;
            return full && !string.IsNullOrEmpty(t.Namespace) ? t.Namespace + "." + name : name;
        }

        // ---------------------------------------------------------------- lookup

        /// <summary>Finds members by id, full id, member name or suffix (case-insensitive fallbacks).</summary>
        public static List<ExposedMember> FindMembers(string query)
        {
            var members = Members;
            query = query.Trim();
            var exact = members.Where(m => string.Equals(m.Id, query, StringComparison.Ordinal)).ToList();
            if (exact.Count > 0) return exact;
            var ci = members.Where(m => string.Equals(m.Id, query, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(m.Owner.FullDisplay + "." + m.Name, query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (ci.Count > 0) return ci;
            var byName = members.Where(m => string.Equals(m.Name, query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byName.Count > 0 && byName.Select(m => m.Owner).Distinct().Count() == 1) return byName;
            var suffix = members.Where(m => (m.Owner.FullDisplay + "." + m.Name).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (suffix.Count > 0) return suffix;
            return byName; // possibly ambiguous across types; caller reports it
        }

        public static ExposedType? FindType(string query)
        {
            query = query.Trim();
            var types = Types;
            return types.FirstOrDefault(t => string.Equals(t.Display, query, StringComparison.Ordinal))
                   ?? types.FirstOrDefault(t => string.Equals(t.Display, query, StringComparison.OrdinalIgnoreCase)
                                                || string.Equals(t.FullDisplay, query, StringComparison.OrdinalIgnoreCase))
                   ?? Unique(types.Where(t => t.FullDisplay.EndsWith("." + query, StringComparison.OrdinalIgnoreCase)));
        }

        private static ExposedType? Unique(IEnumerable<ExposedType> list)
        {
            var l = list.Take(2).ToList();
            return l.Count == 1 ? l[0] : null;
        }

        /// <summary>A type that is exposed or declares an exposed member, found by its runtime type.</summary>
        public static ExposedType? ForType(Type t)
        {
            foreach (var et in Types)
                if (et.Type == t) return et;
            return null;
        }
    }
}

using Mono.Cecil;

namespace DevRpc.Weaver;

/// <summary>References to DevRpc.Woven members, imported into the module being woven.</summary>
internal sealed class Imports
{
    public Imports(ModuleDefinition module, ModuleDefinition runtime)
    {
        var hooks = Find(runtime, "DevRpc.Woven.Hooks");
        var scope = Find(runtime, "DevRpc.Woven.CallScope");
        var woven = Find(runtime, "DevRpc.Woven.DevRpcWovenAttribute");

        GetActive = module.ImportReference(hooks.Properties.Single(p => p.Name == "Active").GetMethod);
        Enter = module.ImportReference(Method(hooks, "Enter"));
        Track = module.ImportReference(Method(hooks, "Track"));
        RegisterModule = module.ImportReference(Method(hooks, "RegisterModule"));
        Begin = module.ImportReference(Method(scope, "Begin"));
        SetOut = module.ImportReference(Method(scope, "SetOut"));
        Return = module.ImportReference(Method(scope, "Return"));
        Throw = module.ImportReference(Method(scope, "Throw"));
        CallScope = module.ImportReference(scope);
        Exception = Throw.Parameters[0].ParameterType;
        Object = module.TypeSystem.Object;
        WovenAttribute = module.ImportReference(woven.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 0));
        WovenAttributeWithVersion = module.ImportReference(woven.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 1));
    }

    public MethodReference GetActive { get; }
    public MethodReference Enter { get; }
    public MethodReference Track { get; }
    public MethodReference RegisterModule { get; }
    public MethodReference Begin { get; }
    public MethodReference SetOut { get; }
    public MethodReference Return { get; }
    public MethodReference Throw { get; }
    public TypeReference CallScope { get; }
    public TypeReference Exception { get; }
    public TypeReference Object { get; }
    public MethodReference WovenAttribute { get; }
    public MethodReference WovenAttributeWithVersion { get; }

    private static TypeDefinition Find(ModuleDefinition runtime, string name)
        => runtime.GetType(name) ?? throw new InvalidOperationException($"{name} not found in {runtime.FileName}; the DevRpc runtime and weaver versions do not match.");

    private static MethodDefinition Method(TypeDefinition type, string name)
        => type.Methods.Single(m => m.Name == name);
}

/// <summary>
/// Imports reuse the module's existing assembly references by simple name. Without this, importing members of
/// DevRpc (built against System.Runtime 8.0) into a .NET 10 app would add a second System.Runtime reference.
/// </summary>
internal sealed class UnifyingImporterProvider : IMetadataImporterProvider
{
    public IMetadataImporter GetMetadataImporter(ModuleDefinition module) => new UnifyingImporter(module);

    private sealed class UnifyingImporter(ModuleDefinition module) : DefaultMetadataImporter(module)
    {
        public override AssemblyNameReference ImportReference(AssemblyNameReference name)
        {
            foreach (var existing in module.AssemblyReferences)
                if (string.Equals(existing.Name, name.Name, StringComparison.Ordinal)) return existing;
            return base.ImportReference(name);
        }
    }
}

/// <summary>Resolves assemblies from the project's compile references.</summary>
internal sealed class ReferenceResolver : BaseAssemblyResolver
{
    private readonly Dictionary<string, string> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AssemblyDefinition?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ReferenceResolver(IEnumerable<string> references)
    {
        foreach (var r in references)
        {
            var path = r.Trim();
            if (path.Length == 0) continue;
            _byName[Path.GetFileNameWithoutExtension(path)] = path;
        }
        foreach (var dir in _byName.Values.Select(Path.GetDirectoryName).Where(d => d != null).Distinct(StringComparer.OrdinalIgnoreCase))
            AddSearchDirectory(dir!);
    }

    public override AssemblyDefinition? Resolve(AssemblyNameReference name)
    {
        if (_cache.TryGetValue(name.Name, out var cached)) return cached;
        AssemblyDefinition? result = null;
        try
        {
            if (_byName.TryGetValue(name.Name, out var path) && File.Exists(path))
                result = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this, ReadingMode = ReadingMode.Deferred });
            else
                result = base.Resolve(name);
        }
        catch (AssemblyResolutionException)
        {
            result = null;
        }
        _cache[name.Name] = result;
        return result;
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var a in _cache.Values) a?.Dispose();
        _cache.Clear();
        base.Dispose(disposing);
    }
}

using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace DevRpc.Weaver;

/// <summary>
/// Instruments an assembly that references DevRpc:
/// <list type="bullet">
/// <item>Methods exposed with [DevRpc] get a tracing wrapper: the original body moves to a private
///   <c>&lt;Name&gt;devrpc</c> method and the original method (same token, attributes, virtual/override flags)
///   becomes a thin wrapper. When tracing is off the wrapper costs one static bool read.</item>
/// <item>Constructors of types with instance members exposed get <c>Hooks.Track(this)</c> before each return.</item>
/// <item>The module initializer calls <c>Hooks.RegisterModule</c> so the agent auto-starts when configured.</item>
/// </list>
/// The rules for which members are exposed must match DevRpc.Runtime.Catalog.
/// </summary>
internal sealed class ModuleWeaver
{
    private const string DevRpcAttribute = "DevRpc.DevRpcAttribute";
    private const string WovenAttribute = "DevRpc.Woven.DevRpcWovenAttribute";
    private const int AllowByRefLike = 0x0020; // GenericParameterAttributes.AllowByRefLike (C# 13 "allows ref struct")

    private static readonly HashSet<string> ImplicitExclusions = new(StringComparer.Ordinal)
    {
        "ToString", "Equals", "GetHashCode", "GetType", "Finalize", "Deconstruct", "PrintMembers", "MemberwiseClone",
    };

    private readonly string _assemblyPath;
    private readonly List<string> _references;
    private readonly string? _keyFile;
    private readonly bool _delaySign;
    private readonly bool _publicSign;
    private readonly bool _verbose;
    private int _wovenMethods;
    private int _trackedCtors;

    public ModuleWeaver(string assemblyPath, List<string> references, string? keyFile, bool delaySign, bool publicSign, bool verbose)
    {
        _publicSign = publicSign;
        _assemblyPath = Path.GetFullPath(assemblyPath);
        _references = references;
        _keyFile = keyFile;
        _delaySign = delaySign;
        _verbose = verbose;
    }

    public int Run()
    {
        var runtimePath = _references.FirstOrDefault(r => string.Equals(Path.GetFileName(r), "DevRpc.dll", StringComparison.OrdinalIgnoreCase) && File.Exists(r));
        if (runtimePath == null)
        {
            Warn("DRW001", "DevRpc.dll is not among the compile references; nothing was woven.");
            return 0;
        }

        var pdbPath = Path.ChangeExtension(_assemblyPath, ".pdb");
        var originalAssembly = File.ReadAllBytes(_assemblyPath);
        var originalPdb = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;

        using var resolver = new ReferenceResolver(_references);
        using var module = ReadModule(originalAssembly, originalPdb, resolver);

        if (module.Assembly.CustomAttributes.Any(a => a.AttributeType.FullName == WovenAttribute))
        {
            Info("already woven");
            return 0;
        }

        using var runtime = ModuleDefinition.ReadModule(runtimePath, new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Deferred });
        var imports = new Imports(module, runtime);

        foreach (var type in module.GetTypes().ToList())
        {
            if (type.Name == "<Module>" || type.IsInterface) continue;
            ProcessType(type, imports);
        }

        InjectModuleInitializer(module, imports);
        var version = runtime.Assembly.Name.Version?.ToString() ?? "";
        var marker = new CustomAttribute(imports.WovenAttributeWithVersion);
        marker.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, version));
        module.Assembly.CustomAttributes.Add(marker);

        Write(module, originalAssembly, originalPdb, pdbPath);
        Console.WriteLine($"DevRpc: wove {_wovenMethods} method(s) and {_trackedCtors} constructor(s) in {Path.GetFileName(_assemblyPath)}");
        return 0;
    }

    private ModuleDefinition ReadModule(byte[] assembly, byte[]? pdb, IAssemblyResolver resolver)
    {
        ReaderParameters Params(bool symbols) => new()
        {
            AssemblyResolver = resolver,
            MetadataImporterProvider = new UnifyingImporterProvider(),
            ReadingMode = ReadingMode.Immediate,
            ReadSymbols = symbols,
            SymbolStream = symbols && pdb != null ? new MemoryStream(pdb) : null,
            SymbolReaderProvider = symbols ? new DefaultSymbolReaderProvider(throwIfNoSymbol: false) : null,
        };
        try
        {
            return ModuleDefinition.ReadModule(new MemoryStream(assembly), Params(true));
        }
        catch (Exception ex) when (ex is SymbolsNotFoundException or SymbolsNotMatchingException or BadImageFormatException && pdb != null)
        {
            Warn("DRW002", $"debug symbols could not be read ({ex.Message}); weaving without them.");
            return ModuleDefinition.ReadModule(new MemoryStream(assembly), Params(false));
        }
    }

    private void Write(ModuleDefinition module, byte[] originalAssembly, byte[]? originalPdb, string pdbPath)
    {
        var parameters = new WriterParameters { DeterministicMvid = true };
        if (module.HasSymbols)
        {
            parameters.WriteSymbols = true;
            parameters.SymbolWriterProvider = module.SymbolReader.GetWriterProvider();
        }
        if (module.Assembly.Name.HasPublicKey && !_delaySign && !_publicSign)
        {
            if (string.IsNullOrEmpty(_keyFile) || !File.Exists(_keyFile))
                throw new InvalidOperationException("the assembly is strong-named but no key file was given (SignAssembly with a key container is not supported)");
            var blob = File.ReadAllBytes(_keyFile);
            // A public-key-only file (160 bytes) cannot sign: the build is public/delay signed, keep it that way.
            if (blob.Length > 300) parameters.StrongNameKeyBlob = blob;
        }

        // Everything was read into memory, so the files can be overwritten in place. Restore on failure.
        try
        {
            module.Write(_assemblyPath, parameters);
        }
        catch
        {
            File.WriteAllBytes(_assemblyPath, originalAssembly);
            if (originalPdb != null) File.WriteAllBytes(pdbPath, originalPdb);
            throw;
        }
    }

    // ------------------------------------------------------------------------------------------ types

    private void ProcessType(TypeDefinition type, Imports imports)
    {
        var typeAttr = GetDevRpc(type);
        bool typeExposed = typeAttr != null;
        bool hasInstanceExposure = typeExposed && !(type.IsAbstract && type.IsSealed);

        foreach (var method in type.Methods.ToList())
        {
            if (method.IsConstructor) continue;
            var attr = GetDevRpc(method);
            if (attr != null && IsIgnored(attr)) continue;
            bool explicitly = attr != null;
            if (!explicitly && !(typeExposed && method.IsPublic && !method.IsSpecialName && !ImplicitExclusions.Contains(method.Name))) continue;
            if (method.Name.Contains('<')) continue;
            if (!method.IsStatic) hasInstanceExposure = true;
            TryWeaveMethod(method, imports, explicitly);
        }

        foreach (var p in type.Properties)
        {
            var a = GetDevRpc(p);
            if (a == null || IsIgnored(a)) continue;
            var acc = p.GetMethod ?? p.SetMethod;
            if (acc != null && !acc.IsStatic) hasInstanceExposure = true;
        }
        foreach (var f in type.Fields)
        {
            var a = GetDevRpc(f);
            if (a != null && !IsIgnored(a) && !f.IsStatic) hasInstanceExposure = true;
        }
        foreach (var e in type.Events)
        {
            var a = GetDevRpc(e);
            if (a != null && !IsIgnored(a) && e.AddMethod != null && !e.AddMethod.IsStatic) hasInstanceExposure = true;
        }

        if (hasInstanceExposure && !type.IsValueType && !type.IsInterface)
        {
            foreach (var ctor in type.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody).ToList())
            {
                InjectTracking(ctor, imports);
                _trackedCtors++;
            }
        }
    }

    private static CustomAttribute? GetDevRpc(ICustomAttributeProvider provider)
        => provider.HasCustomAttributes ? provider.CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == DevRpcAttribute) : null;

    private static bool IsIgnored(CustomAttribute attr)
        => attr.Properties.Any(p => p.Name == "Ignore" && p.Argument.Value is bool b && b);

    // ---------------------------------------------------------------------------------------- methods

    private void TryWeaveMethod(MethodDefinition method, Imports imports, bool explicitly)
    {
        var reason = CannotWeave(method);
        if (reason != null)
        {
            if (explicitly) Warn("DRW010", $"{Describe(method)} is exposed but calls cannot be traced: {reason}. Invoke still works.", method);
            return;
        }
        WeaveMethod(method, imports);
        _wovenMethods++;
        if (_verbose) Info("woven " + Describe(method));
    }

    private static string? CannotWeave(MethodDefinition m)
    {
        if (m.IsAbstract || !m.HasBody) return "it has no body (abstract, extern or interface method)";
        if (m.IsPInvokeImpl || m.IsInternalCall || m.IsRuntime) return "it is implemented by the runtime";
        if (m.CallingConvention == MethodCallingConvention.VarArg) return "varargs methods are not supported";
        if (StripModifiers(m.ReturnType).IsByReference) return "ref returns are not supported";
        if (m.DeclaringType.IsInterface) return "interface methods are not supported";
        if (IsByRefLike(m.DeclaringType)) return "methods on ref structs are not supported";
        if (m.GenericParameters.Any(g => ((int)g.Attributes & AllowByRefLike) != 0)
            || m.DeclaringType.GenericParameters.Any(g => ((int)g.Attributes & AllowByRefLike) != 0))
            return "'allows ref struct' generic parameters are not supported";
        if (m.CustomAttributes.Any(a => a.AttributeType.FullName == WovenAttribute)) return "it was already woven";
        return null;
    }

    private static void WeaveMethod(MethodDefinition method, Imports im)
    {
        var type = method.DeclaringType;

        // 1. Private implementation method that receives the original body.
        var implAttributes = MethodAttributes.Private | MethodAttributes.HideBySig;
        if (method.IsStatic) implAttributes |= MethodAttributes.Static;
        var impl = new MethodDefinition("<" + method.Name + ">devrpc", implAttributes, method.ReturnType)
        {
            ImplAttributes = method.ImplAttributes & (MethodImplAttributes.NoOptimization | MethodImplAttributes.AggressiveInlining),
        };
        foreach (var gp in method.GenericParameters)
            impl.GenericParameters.Add(new GenericParameter(gp.Name, impl) { Attributes = gp.Attributes });
        for (int i = 0; i < method.GenericParameters.Count; i++)
            foreach (var c in method.GenericParameters[i].Constraints)
                impl.GenericParameters[i].Constraints.Add(new GenericParameterConstraint(c.ConstraintType));
        foreach (var p in method.Parameters)
            impl.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes & (ParameterAttributes.In | ParameterAttributes.Out), p.ParameterType));
        // The body moves, so debugger behavior attached to it moves too.
        foreach (var a in method.CustomAttributes.Where(a => a.AttributeType.FullName is "System.Diagnostics.DebuggerStepThroughAttribute"
                     or "System.Diagnostics.DebuggerHiddenAttribute" or "System.Diagnostics.DebuggerNonUserCodeAttribute").ToList())
            impl.CustomAttributes.Add(new CustomAttribute(a.Constructor));
        type.Methods.Add(impl);

        var oldBody = method.Body;
        var newBody = impl.Body;
        newBody.InitLocals = oldBody.InitLocals;
        newBody.MaxStackSize = oldBody.MaxStackSize;
        foreach (var v in oldBody.Variables.ToList()) newBody.Variables.Add(v);
        foreach (var ins in oldBody.Instructions.ToList()) newBody.Instructions.Add(ins);
        foreach (var eh in oldBody.ExceptionHandlers.ToList()) newBody.ExceptionHandlers.Add(eh);
        foreach (var ins in newBody.Instructions)
        {
            if (ins.Operand is not ParameterDefinition pd) continue;
            if (pd == oldBody.ThisParameter) ins.Operand = newBody.ThisParameter;
            else if (pd.Method == method) ins.Operand = impl.Parameters[pd.Index];
        }

        // Debug info (sequence points, local scopes, EnC data) follows the body.
        var oldDebug = method.DebugInformation;
        var newDebug = impl.DebugInformation;
        foreach (var sp in oldDebug.SequencePoints) newDebug.SequencePoints.Add(sp);
        newDebug.Scope = oldDebug.Scope;
        foreach (var cdi in oldDebug.CustomDebugInformations) newDebug.CustomDebugInformations.Add(cdi);
        oldDebug.SequencePoints.Clear();
        oldDebug.Scope = null;
        oldDebug.CustomDebugInformations.Clear();

        // 2. The original method becomes the wrapper.
        method.Body = new MethodBody(method);
        var body = method.Body;
        body.InitLocals = true;
        var il = body.GetILProcessor();

        bool isVoid = method.ReturnType.MetadataType == MetadataType.Void;
        bool instanceRef = method.HasThis && !type.IsValueType;
        var vScope = new VariableDefinition(im.CallScope);
        var vResult = isVoid ? null : new VariableDefinition(method.ReturnType);
        var vEx = new VariableDefinition(im.Exception);
        body.Variables.Add(vScope);
        if (vResult != null) body.Variables.Add(vResult);
        body.Variables.Add(vEx);

        var selfRef = SelfReference(method);
        var implRef = SelfReference(impl);
        var selfType = SelfType(type);

        var fast = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Call, im.GetActive);
        il.Emit(OpCodes.Brfalse, fast);
        il.Emit(OpCodes.Ldtoken, selfRef);
        il.Emit(OpCodes.Ldtoken, selfType);
        il.Emit(instanceRef ? OpCodes.Ldarg_0 : OpCodes.Ldnull);
        il.Emit(OpCodes.Call, im.Enter);
        il.Emit(OpCodes.Stloc, vScope);
        il.Emit(OpCodes.Ldloc, vScope);
        il.Emit(OpCodes.Brfalse, fast);

        // scope.Begin(new object[] { args... })
        il.Emit(OpCodes.Ldloc, vScope);
        il.Emit(OpCodes.Ldc_I4, method.Parameters.Count);
        il.Emit(OpCodes.Newarr, im.Object);
        for (int i = 0; i < method.Parameters.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            EmitBoxedArgument(il, method.Parameters[i], afterCall: false);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Callvirt, im.Begin);

        // try { result = impl(args); scope.SetOut(...); scope.Return(result); }
        var tryStart = il.Create(OpCodes.Nop);
        il.Append(tryStart);
        EmitLoadArguments(il, method);
        il.Emit(OpCodes.Call, implRef);
        if (vResult != null) il.Emit(OpCodes.Stloc, vResult);
        for (int i = 0; i < method.Parameters.Count; i++)
        {
            if (!StripModifiers(method.Parameters[i].ParameterType).IsByReference) continue;
            il.Emit(OpCodes.Ldloc, vScope);
            il.Emit(OpCodes.Ldc_I4, i);
            EmitBoxedArgument(il, method.Parameters[i], afterCall: true);
            il.Emit(OpCodes.Callvirt, im.SetOut);
        }
        il.Emit(OpCodes.Ldloc, vScope);
        if (vResult != null && IsBoxable(method.ReturnType))
        {
            il.Emit(OpCodes.Ldloc, vResult);
            il.Emit(OpCodes.Box, method.ReturnType);
        }
        else il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, im.Return);
        var after = vResult != null ? il.Create(OpCodes.Ldloc, vResult) : il.Create(OpCodes.Ret);
        il.Emit(OpCodes.Leave, after);

        // filter { scope.Throw(ex as Exception); return false; }: the exception is recorded during the first pass and
        // keeps propagating untouched (no unwinding here, original stack, caller's "when" filters and finally order unchanged).
        var filterStart = il.Create(OpCodes.Isinst, im.Exception);
        il.Append(filterStart);
        il.Emit(OpCodes.Stloc, vEx);
        il.Emit(OpCodes.Ldloc, vScope);
        il.Emit(OpCodes.Ldloc, vEx);
        il.Emit(OpCodes.Callvirt, im.Throw);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Endfilter);
        // Handler (never entered because the filter returns false).
        var handlerStart = il.Create(OpCodes.Pop);
        il.Append(handlerStart);
        il.Emit(OpCodes.Rethrow);

        il.Append(after);
        if (vResult != null) il.Emit(OpCodes.Ret);

        // Fast path: return impl(args);
        il.Append(fast);
        EmitLoadArguments(il, method);
        il.Emit(OpCodes.Call, implRef);
        il.Emit(OpCodes.Ret);

        body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Filter)
        {
            TryStart = tryStart,
            TryEnd = filterStart,
            FilterStart = filterStart,
            HandlerStart = handlerStart,
            HandlerEnd = after,
        });
        body.OptimizeMacros();

        method.CustomAttributes.Add(new CustomAttribute(im.WovenAttribute));
    }

    private static void EmitLoadArguments(ILProcessor il, MethodDefinition method)
    {
        if (method.HasThis) il.Emit(OpCodes.Ldarg_0);
        foreach (var p in method.Parameters) il.Emit(OpCodes.Ldarg, p);
    }

    /// <summary>"in" parameters of virtual methods are "T&amp; modreq(InAttribute)": look through the modifiers.</summary>
    private static TypeReference StripModifiers(TypeReference t)
    {
        while (t is IModifierType m) t = m.ElementType;
        return t;
    }

    private static void EmitBoxedArgument(ILProcessor il, ParameterDefinition p, bool afterCall)
    {
        var t = StripModifiers(p.ParameterType);
        if (t is ByReferenceType br)
        {
            bool outOnly = p.IsOut && !p.IsIn;
            var element = br.ElementType;
            if ((outOnly && !afterCall) || !IsBoxable(element))
            {
                il.Emit(OpCodes.Ldnull);
                return;
            }
            il.Emit(OpCodes.Ldarg, p);
            il.Emit(OpCodes.Ldobj, element);
            il.Emit(OpCodes.Box, element);
            return;
        }
        if (!IsBoxable(t))
        {
            il.Emit(OpCodes.Ldnull);
            return;
        }
        il.Emit(OpCodes.Ldarg, p);
        il.Emit(OpCodes.Box, t);
    }

    private static bool IsBoxable(TypeReference t)
    {
        if (t.IsPointer || t.IsFunctionPointer || t.IsByReference || t.IsPinned) return false;
        if (t is RequiredModifierType rm) return IsBoxable(rm.ElementType);
        if (t is OptionalModifierType om) return IsBoxable(om.ElementType);
        if (t is GenericParameter gp) return ((int)gp.Attributes & AllowByRefLike) == 0;
        switch (t.FullName)
        {
            case "System.TypedReference":
            case "System.ArgIterator":
            case "System.RuntimeArgumentHandle":
                return false;
        }
        return !IsByRefLike(t);
    }

    private static bool IsByRefLike(TypeReference t)
    {
        if (!t.IsValueType && t is not GenericInstanceType) return false;
        var name = (t is GenericInstanceType git ? git.ElementType : t).FullName;
        if (name is "System.Span`1" or "System.ReadOnlySpan`1") return true;
        try
        {
            var def = t.Resolve();
            return def != null && def.IsValueType && def.CustomAttributes.Any(a => a.AttributeType.FullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute");
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A reference to <paramref name="m"/> as seen from inside its own generic context.</summary>
    private static MethodReference SelfReference(MethodDefinition m)
    {
        var declaring = SelfType(m.DeclaringType);
        MethodReference r = m;
        if (declaring is GenericInstanceType)
        {
            r = new MethodReference(m.Name, m.ReturnType, declaring)
            {
                HasThis = m.HasThis,
                ExplicitThis = m.ExplicitThis,
                CallingConvention = m.CallingConvention,
            };
            foreach (var p in m.Parameters) r.Parameters.Add(new ParameterDefinition(p.ParameterType));
            foreach (var gp in m.GenericParameters) r.GenericParameters.Add(new GenericParameter(gp.Name, r));
        }
        if (!m.HasGenericParameters) return r;
        var gim = new GenericInstanceMethod(r);
        foreach (var gp in m.GenericParameters) gim.GenericArguments.Add(gp);
        return gim;
    }

    private static TypeReference SelfType(TypeDefinition t)
    {
        if (!t.HasGenericParameters) return t;
        var git = new GenericInstanceType(t);
        foreach (var gp in t.GenericParameters) git.GenericArguments.Add(gp);
        return git;
    }

    // ----------------------------------------------------------------------------------- ctor / init

    private static void InjectTracking(MethodDefinition ctor, Imports im)
    {
        var body = ctor.Body;
        body.SimplifyMacros();
        var il = body.GetILProcessor();
        foreach (var ret in body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
        {
            // Reuse the ret instruction object so branches and handler ends that target it now run the hook.
            ret.OpCode = OpCodes.Ldarg_0;
            ret.Operand = null;
            var call = il.Create(OpCodes.Call, im.Track);
            il.InsertAfter(ret, call);
            il.InsertAfter(call, il.Create(OpCodes.Ret));
        }
        body.OptimizeMacros();
    }

    private void InjectModuleInitializer(ModuleDefinition module, Imports im)
    {
        var moduleType = module.Types.FirstOrDefault(t => t.Name == "<Module>");
        var anchor = module.Types.FirstOrDefault(t => t.Name != "<Module>" && !t.HasGenericParameters && !t.Name.Contains('<'));
        if (moduleType == null || anchor == null)
        {
            Warn("DRW003", "no type to anchor the module initializer; DevRpc will not auto-start from this assembly.");
            return;
        }
        var cctor = moduleType.Methods.FirstOrDefault(m => m.IsConstructor && m.IsStatic);
        if (cctor == null)
        {
            cctor = new MethodDefinition(".cctor",
                MethodAttributes.Private | MethodAttributes.HideBySig | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                module.TypeSystem.Void);
            moduleType.Methods.Add(cctor);
            cctor.Body.GetILProcessor().Emit(OpCodes.Ret);
        }
        var il = cctor.Body.GetILProcessor();
        var first = cctor.Body.Instructions[0];
        il.InsertBefore(first, il.Create(OpCodes.Ldtoken, anchor));
        il.InsertBefore(first, il.Create(OpCodes.Call, im.RegisterModule));
    }

    // ---------------------------------------------------------------------------------------- output

    private static string Describe(MethodDefinition m) => m.DeclaringType.FullName + "." + m.Name;

    private void Warn(string code, string message, MethodDefinition? method = null)
    {
        var location = _assemblyPath;
        var sp = method?.DebugInformation?.SequencePoints.FirstOrDefault(s => !s.IsHidden);
        if (sp?.Document?.Url is { Length: > 0 } url) location = $"{url}({sp.StartLine},{sp.StartColumn})";
        Console.WriteLine($"{location} : warning {code}: {message}");
    }

    private void Info(string message) => Console.WriteLine("DevRpc: " + message);
}

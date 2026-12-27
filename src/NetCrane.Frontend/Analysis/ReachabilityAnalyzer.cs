// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NetCrane.Frontend.IL;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Analysis;

public sealed class ClosedWorld
{
    public required AssemblyUniverse Universe { get; init; }
    public required MethodDesc EntryPoint { get; init; }
    public required HashSet<TypeDesc> ReachableTypes { get; init; }
    public required HashSet<TypeDesc> AllocatedTypes { get; init; }
    public required HashSet<MethodDesc> ReachableMethods { get; init; }
    public required HashSet<FieldDesc> ReachableStaticFields { get; init; }
    public required HashSet<MethodDesc> VirtualCallTargets { get; init; }
    public required HashSet<MethodDesc> DelegateTargets { get; init; }
    /// <summary>Methods whose code address is taken with <c>&amp;Method</c> (as opposed to wrapped in a delegate).</summary>
    public required HashSet<MethodDesc> FunctionPointerTargets { get; init; }
    public required HashSet<string> StringLiterals { get; init; }
    public required HashSet<TypeDesc> TypeTokenTypes { get; init; }
    /// <summary>Map: virtual/interface declaration -> concrete (concreteType -> implMethod) targets among allocated types.</summary>
    public required Dictionary<MethodDesc, List<(TypeDesc ConcreteType, MethodDesc Impl)>> DispatchMap { get; init; }
    /// <summary>Reachable static constructors (.cctor) mapped by declaring type.</summary>
    public required Dictionary<DefinedTypeDesc, MethodDesc> StaticConstructors { get; init; }
    /// <summary>Reachable finalizers mapped by concrete type.</summary>
    public required Dictionary<DefinedTypeDesc, MethodDesc> Finalizers { get; init; }
    /// <summary>Assigns each delegate target method a stable 1-based MethodId.</summary>
    public required Dictionary<MethodDesc, int> DelegateMethodIds { get; init; }
    /// <summary>Shared CFG constant-folding & dead-branch trim results per reachable method.</summary>
    public Dictionary<MethodDesc, MethodTrimInfo> MethodTrimInfos { get; init; } = new();
    /// <summary>True only when RuntimeType objects / typeof / Object.GetType are reachable.</summary>
    public bool NeedsRuntimeTypeObjects { get; init; }
    /// <summary>True when entry point accepts string[] args and actually reads parameter 0.</summary>
    public bool EntryPointUsesArgs { get; init; }
    /// <summary>True only when Exception.StackTrace / Exception.ToString / Environment.StackTrace / StackTrace is reachable.</summary>
    public bool NeedsStackTraces { get; init; }
    /// <summary>True when System.Threading.Thread.Start is reachable (enables cooperative STW GC polls and thread-safe runtime paths).</summary>
    public bool IsMultithreaded { get; init; }
}

public sealed class ReachabilityAnalyzer
{
    private readonly AssemblyUniverse _u;
    private readonly TargetLayoutEngine _layout;
    private readonly GcKind _gc;
    private readonly HashSet<TypeDesc> _reachableTypes = new();
    private readonly HashSet<TypeDesc> _allocatedTypes = new();
    private readonly HashSet<MethodDesc> _reachableMethods = new();
    private readonly HashSet<FieldDesc> _reachableStaticFields = new();
    private readonly HashSet<MethodDesc> _virtualCallTargets = new();
    private readonly HashSet<MethodDesc> _delegateTargets = new();
    private readonly HashSet<string> _stringLiterals = new(StringComparer.Ordinal);
    private readonly HashSet<TypeDesc> _typeTokenTypes = new();
    private readonly HashSet<string> _seededCoreExceptions = new(StringComparer.Ordinal);
    private readonly Dictionary<DefinedTypeDesc, MethodDesc> _cctors = new();
    private readonly Dictionary<DefinedTypeDesc, MethodDesc> _finalizers = new();
    private readonly Dictionary<MethodDesc, MethodTrimInfo> _trimInfos = new();
    private bool _needsRuntimeTypeObjects;
    private bool _entryPointUsesArgs;
    private readonly HashSet<MethodDesc> _functionPointerTargets = new();
    private bool _needsStackTraces;
    private bool _exceptionToStringReachable;
    private bool _userHasCatchHandler;
    private bool _isMultithreaded;

    private readonly Queue<MethodDesc> _methodWorklist = new();
    private readonly Queue<TypeDesc> _allocatedWorklist = new();
    private readonly Queue<MethodDesc> _virtualWorklist = new();

    private readonly Dictionary<TypeDesc, List<MethodDesc>> _vcallsByDeclType = new();
    private readonly Dictionary<TypeDesc, List<TypeDesc>> _allocBySuper = new();
    private readonly List<TypeDesc> _allocatedArrays = new();
    private readonly List<MethodDesc> _arrayEligibleVcalls = new();

    private const int MaxGenericDepth = 10;

    private static int GetGenericDepth(TypeDesc t)
    {
        if (t is DefinedTypeDesc d)
        {
            if (d.TypeArgs.Length == 0) return 0;
            int max = 0;
            for (int i = 0; i < d.TypeArgs.Length; i++)
            {
                int cd = GetGenericDepth(d.TypeArgs[i]);
                if (cd > max) max = cd;
            }
            return 1 + max;
        }
        if (t is SzArrayTypeDesc sz) return 1 + GetGenericDepth(sz.ElementType);
        if (t is MdArrayTypeDesc md) return 1 + GetGenericDepth(md.ElementType);
        if (t is ByRefTypeDesc br) return GetGenericDepth(br.ElementType);
        if (t is PointerTypeDesc pt) return GetGenericDepth(pt.ElementType);
        return 0;
    }

    private bool IsArrayEligibleVCall(MethodDesc vcall)
    {
        var decl = vcall.DeclaringType;
        if (decl == _u.ObjectType || decl == _u.ArrayType || decl is SzArrayTypeDesc or MdArrayTypeDesc)
            return true;
        if (decl is DefinedTypeDesc dt && dt.IsInterface)
        {
            if (_u.GetAllInterfaces(_u.ArrayType).Contains(dt)) return true;
            if (dt.TypeArgs.Length == 1 && dt.BaseFullName is
                "System.Collections.Generic.IEnumerable`1"
                or "System.Collections.Generic.ICollection`1"
                or "System.Collections.Generic.IList`1"
                or "System.Collections.Generic.IReadOnlyCollection`1"
                or "System.Collections.Generic.IReadOnlyList`1")
                return true;
        }
        return false;
    }

    public ReachabilityAnalyzer(AssemblyUniverse universe)
        : this(universe, new TargetLayoutEngine(universe), GcKind.NetWasm) { }

    public ReachabilityAnalyzer(AssemblyUniverse universe, TargetLayoutEngine layout, GcKind gc = GcKind.NetWasm)
    {
        _u = universe;
        _layout = layout;
        _gc = gc;
    }

    public ClosedWorld Analyze(MethodDesc entryPoint)
    {
        // Seed minimal core runtime types; exceptions and RuntimeType are seeded on demand.
        SeedCoreRuntimeTypes();

        MarkMethodReachable(entryPoint);
        if (entryPoint.DeclaringType is DefinedTypeDesc epDecl) MarkTypeReachable(epDecl);

        // If entry point takes string[] AND actually reads args, seed Environment.GetCommandLineArgs
        if (entryPoint.ParamTypes.Length == 1 && entryPoint.ParamTypes[0] is SzArrayTypeDesc sza &&
            EntryPointReadsArg0(entryPoint))
        {
            _entryPointUsesArgs = true;
            MarkTypeAllocated(sza);
            MarkTypeAllocated(_u.StringType);
            // Also make Environment.GetCommandLineArgs reachable if needed
            var envType = _u.TryResolveCoreType("System.Environment");
            if (envType is not null)
            {
                var getArgs = _u.GetDeclaredMethods(envType).FirstOrDefault(m => m.Name == "GetCommandLineArgs" && m.ParamTypes.Length == 0);
                if (getArgs is not null) MarkMethodReachable(getArgs);
            }
        }

        // Fixed-point worklist
        while (_methodWorklist.Count > 0 || _allocatedWorklist.Count > 0 || _virtualWorklist.Count > 0)
        {
            while (_methodWorklist.Count > 0)
            {
                var m = _methodWorklist.Dequeue();
                ScanMethod(m);
            }

            while (_allocatedWorklist.Count > 0)
            {
                var allocType = _allocatedWorklist.Dequeue();
                if (allocType is DefinedTypeDesc dt)
                {
                    var fin = _u.FindFinalizer(dt);
                    if (fin is not null)
                    {
                        _finalizers[dt] = fin;
                        MarkMethodReachable(fin);
                    }
                    // Index dt under all its base classes and implemented interfaces
                    for (var cur = dt; cur is not null; cur = _u.GetBaseType(cur))
                    {
                        if (!_allocBySuper.TryGetValue(cur, out var list))
                            _allocBySuper[cur] = list = new();
                        list.Add(dt);
                        if (_vcallsByDeclType.TryGetValue(cur, out var vcs))
                        {
                            for (int i = 0; i < vcs.Count; i++)
                                ResolveAndMarkVirtualDispatch(dt, vcs[i]);
                        }
                    }
                    foreach (var iface in _u.GetAllInterfaces(dt))
                    {
                        if (!_allocBySuper.TryGetValue(iface, out var list))
                            _allocBySuper[iface] = list = new();
                        list.Add(dt);
                        if (_vcallsByDeclType.TryGetValue(iface, out var vcs))
                        {
                            for (int i = 0; i < vcs.Count; i++)
                                ResolveAndMarkVirtualDispatch(dt, vcs[i]);
                        }
                    }
                }
                else if (allocType is SzArrayTypeDesc or MdArrayTypeDesc)
                {
                    _allocatedArrays.Add(allocType);
                    for (int i = 0; i < _arrayEligibleVcalls.Count; i++)
                        ResolveAndMarkVirtualDispatch(allocType, _arrayEligibleVcalls[i]);
                }
            }

            while (_virtualWorklist.Count > 0)
            {
                var vcall = _virtualWorklist.Dequeue();
                if (_allocBySuper.TryGetValue(vcall.DeclaringType, out var candidates))
                {
                    for (int i = 0; i < candidates.Count; i++)
                        ResolveAndMarkVirtualDispatch(candidates[i], vcall);
                }
                if (IsArrayEligibleVCall(vcall))
                {
                    for (int i = 0; i < _allocatedArrays.Count; i++)
                        ResolveAndMarkVirtualDispatch(_allocatedArrays[i], vcall);
                }
            }
        }

        // Build final dispatch map for all virtual/interface call sites using indexed candidates
        var dispatchMap = new Dictionary<MethodDesc, List<(TypeDesc, MethodDesc)>>();
        foreach (var vcall in _virtualCallTargets)
        {
            var targets = new List<(TypeDesc, MethodDesc)>();
            if (_allocBySuper.TryGetValue(vcall.DeclaringType, out var candidates))
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    var allocType = candidates[i];
                    var impl = ResolveDispatchTarget(allocType, vcall);
                    if (impl is not null) targets.Add((allocType, impl));
                }
            }
            if (IsArrayEligibleVCall(vcall))
            {
                for (int i = 0; i < _allocatedArrays.Count; i++)
                {
                    var allocType = _allocatedArrays[i];
                    var impl = ResolveDispatchTarget(allocType, vcall);
                    if (impl is not null) targets.Add((allocType, impl));
                }
            }
            dispatchMap[vcall] = targets;
        }

        var delIds = new Dictionary<MethodDesc, int>();
        int nextDelId = 1;
        foreach (var dt in _delegateTargets)
        {
            delIds[dt] = nextDelId++;
        }

        return new ClosedWorld
        {
            Universe = _u,
            EntryPoint = entryPoint,
            ReachableTypes = _reachableTypes,
            AllocatedTypes = _allocatedTypes,
            ReachableMethods = _reachableMethods,
            ReachableStaticFields = _reachableStaticFields,
            VirtualCallTargets = _virtualCallTargets,
            DelegateTargets = _delegateTargets,
            FunctionPointerTargets = _functionPointerTargets,
            StringLiterals = _stringLiterals,
            TypeTokenTypes = _typeTokenTypes,
            DispatchMap = dispatchMap,
            StaticConstructors = _cctors,
            Finalizers = _finalizers,
            DelegateMethodIds = delIds,
            MethodTrimInfos = _trimInfos,
            NeedsRuntimeTypeObjects = _needsRuntimeTypeObjects,
            EntryPointUsesArgs = _entryPointUsesArgs,
            NeedsStackTraces = _needsStackTraces,
            IsMultithreaded = _isMultithreaded
        };
    }

    private bool EntryPointReadsArg0(MethodDesc entryPoint)
    {
        if (entryPoint.Handle.IsNil) return true;
        var md = entryPoint.Assembly.Reader.GetMethodDefinition(entryPoint.Handle);
        if (md.RelativeVirtualAddress == 0) return true;
        var insts = _u.GetDecodedIl(entryPoint.Assembly, entryPoint.Handle, md.RelativeVirtualAddress);
        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            if (ins.OpCode == IlOpCode.Ldarg_0) return true;
            if (ins.OpCode is IlOpCode.Ldarg_S or IlOpCode.Ldarg or IlOpCode.Ldarga_S or IlOpCode.Ldarga && ins.Int32Operand == 0)
                return true;
        }
        return false;
    }

    private void SeedCoreRuntimeTypes()
    {
        MarkTypeAllocated(_u.ObjectType);
        MarkTypeAllocated(_u.StringType);
        MarkTypeReachable(_u.ArrayType);
        MarkTypeReachable(_u.ValueTypeType);
        MarkTypeReachable(_u.EnumType);
        MarkTypeReachable(_u.DelegateType);
        MarkTypeReachable(_u.MulticastDelegateType);
    }

    private void MarkCoreExceptionReachable(string exName, bool includeCtor = true)
    {
        string key = includeCtor ? exName : exName + "#noctor";
        if (!_seededCoreExceptions.Add(key)) return;
        var exType = _u.TryResolveCoreType(exName);
        if (exType is null) return;
        MarkTypeAllocated(exType);
        if (includeCtor)
        {
            var ctor = _u.GetDeclaredMethods(exType).FirstOrDefault(m => m.IsConstructor && m.ParamTypes.Length == 0);
            if (ctor is not null) MarkMethodReachable(ctor);
        }
    }

    private void MarkRuntimeTypeObjectsNeeded()
    {
        if (_needsRuntimeTypeObjects) return;
        _needsRuntimeTypeObjects = true;
        MarkTypeAllocated(_u.RuntimeTypeType);
        MarkTypeReachable(_u.TypeType);
    }

    public void MarkTypeReachable(TypeDesc t)
    {
        if (t.ContainsGenericParameters) return;
        if (!_reachableTypes.Add(t)) return;

        if (t == _u.RuntimeTypeType)
        {
            MarkRuntimeTypeObjectsNeeded();
        }

        if (t is DefinedTypeDesc dt)
        {
            var bt = _u.GetBaseType(dt);
            if (bt is not null) MarkTypeReachable(bt);
            foreach (var iface in _u.GetDirectInterfaces(dt)) MarkTypeReachable(iface);
            foreach (var ga in dt.TypeArgs) MarkTypeReachable(ga);
            // Note: .cctor is marked when a static field/method/ctor of dt is actually touched (or allocated)
        }
        else if (t is SzArrayTypeDesc sz)
        {
            MarkTypeReachable(_u.ArrayType);
            MarkTypeReachable(sz.ElementType);
            foreach (var iface in _u.GetAllInterfaces(sz)) MarkTypeReachable(iface);
        }
        else if (t is MdArrayTypeDesc md)
        {
            MarkTypeReachable(_u.ArrayType);
            MarkTypeReachable(md.ElementType);
        }
        else if (t is ByRefTypeDesc br) MarkTypeReachable(br.ElementType);
        else if (t is PointerTypeDesc pt) MarkTypeReachable(pt.ElementType);
    }

    private void MarkTypeAllocated(TypeDesc t)
    {
        if (t.ContainsGenericParameters) return;
        MarkTypeReachable(t);
        if (t is DefinedTypeDesc dt && (dt.IsInterface || dt.IsAbstract)) return;
        if (_allocatedTypes.Add(t))
        {
            _allocatedWorklist.Enqueue(t);
            if (t is DefinedTypeDesc dt2)
            {
                MarkStaticConstructorIfPresent(dt2);
            }
        }
    }

    private void MarkStaticConstructorIfPresent(DefinedTypeDesc dt)
    {
        // System.SR..cctor only initializes s_usingResourceKeys via AppContext.TryGetSwitch;
        // System.SR.UsingResourceKeys() is compile-time folded to 0, so the .cctor is dead.
        if (dt.BaseFullName == "System.SR") return;
        if (_cctors.ContainsKey(dt)) return;
        var cctor = _u.FindStaticConstructor(dt);
        if (cctor is not null)
        {
            _cctors[dt] = cctor;
            MarkMethodReachable(cctor);
        }
    }

    private void MarkMethodReachable(MethodDesc m)
    {
        if (m.DeclaringType.ContainsGenericParameters || m.MethodTypeArgs.Any(t => t.ContainsGenericParameters))
            return;
        if (GetGenericDepth(m.DeclaringType) > MaxGenericDepth || m.MethodTypeArgs.Any(t => GetGenericDepth(t) > MaxGenericDepth))
            return;
        if (!_reachableMethods.Add(m)) return;

        string declName = m.DeclaringType is DefinedTypeDesc mdt ? mdt.BaseFullName : m.DeclaringType.FullName;
        if (!_needsStackTraces)
        {
            if ((declName == "System.Environment" && m.Name == "get_StackTrace") ||
                declName == "System.Diagnostics.StackTrace")
            {
                _needsStackTraces = true;
            }
            else if (declName == "System.Exception" && m.Name == "ToString")
            {
                _exceptionToStringReachable = true;
                if (_userHasCatchHandler) _needsStackTraces = true;
            }
        }
        if (!_isMultithreaded && declName == "System.Threading.Thread" && m.Name is "Start" or "StartCore" or "UnsafeStart")
        {
            _isMultithreaded = true;
            if (m.DeclaringType is DefinedTypeDesc threadType)
            {
                var tramp = _u.GetDeclaredMethods(threadType).FirstOrDefault(tm => tm.Name == "RunThreadByHandle");
                if (tramp is not null) MarkMethodReachable(tramp);
            }
        }

        MarkTypeReachable(m.DeclaringType);
        MarkTypeReachable(m.ReturnType);
        foreach (var p in m.ParamTypes) MarkTypeReachable(p);
        foreach (var ma in m.MethodTypeArgs) MarkTypeReachable(ma);

        if (m.DeclaringType is DefinedTypeDesc dt)
        {
            MarkStaticConstructorIfPresent(dt);
        }

        _methodWorklist.Enqueue(m);
    }

    private void MarkVirtualCall(MethodDesc m)
    {
        if (m.DeclaringType.ContainsGenericParameters || m.MethodTypeArgs.Any(t => t.ContainsGenericParameters))
            return;
        if (GetGenericDepth(m.DeclaringType) > MaxGenericDepth || m.MethodTypeArgs.Any(t => GetGenericDepth(t) > MaxGenericDepth))
            return;
        MarkTypeReachable(m.DeclaringType);
        MarkTypeReachable(m.ReturnType);
        foreach (var p in m.ParamTypes) MarkTypeReachable(p);
        if (_virtualCallTargets.Add(m))
        {
            if (!_vcallsByDeclType.TryGetValue(m.DeclaringType, out var list))
                _vcallsByDeclType[m.DeclaringType] = list = new();
            list.Add(m);
            if (IsArrayEligibleVCall(m))
                _arrayEligibleVcalls.Add(m);
            _virtualWorklist.Enqueue(m);
        }
        // Also mark the declaration itself if non-abstract (fallback / direct base)
        if (!m.IsAbstract && !m.DeclaringType.IsInterface && !m.IsSyntheticArrayMethod)
        {
            MarkMethodReachable(m);
        }
    }

    private void ResolveAndMarkVirtualDispatch(TypeDesc allocType, MethodDesc vcall)
    {
        var impl = ResolveDispatchTarget(allocType, vcall);
        if (impl is not null)
        {
            MarkMethodReachable(impl);
        }
    }

    private MethodDesc? ResolveDispatchTarget(TypeDesc allocType, MethodDesc vcall)
    {
        if (!_u.IsAssignableTo(allocType, vcall.DeclaringType)) return null;

        // Avoid O(N^3) static AOT transitive closure explosion from System.Linq Iterator<TSource>.Select<TResult>
        // selector-fusion overrides (CombineSelectors<A,B,C>): the non-abstract base Iterator<TSource>.Select<TResult>
        // wraps `this` in IEnumerableSelectIterator<TSource, TResult> with identical semantics.
        if (vcall.Name == "Select" && vcall.MethodTypeArgs.Length == 1 && !vcall.IsAbstract &&
            vcall.DeclaringType is DefinedTypeDesc vdt && vdt.BaseFullName == "System.Linq.Enumerable+Iterator`1")
        {
            return vcall;
        }

        if (allocType is DefinedTypeDesc dt)
        {
            var resolved = _u.ResolveVirtualMethod(dt, vcall);
            if (resolved is not null && !resolved.IsAbstract) return resolved;
        }
        else if (allocType is SzArrayTypeDesc sz)
        {
            // Array virtual calls on System.Array / System.Object
            if (vcall.DeclaringType == _u.ObjectType || vcall.DeclaringType == _u.ArrayType)
            {
                return _u.ResolveVirtualMethod(_u.ArrayType, vcall);
            }
            // Generic array interface helpers in NetWasm.CoreLib (System.Collections.Generic.SZArrayHelper)
            if (vcall.DeclaringType is DefinedTypeDesc ifaceDt && ifaceDt.TypeArgs.Length == 1 &&
                ifaceDt.BaseFullName is "System.Collections.Generic.IEnumerable`1"
                    or "System.Collections.Generic.ICollection`1"
                    or "System.Collections.Generic.IList`1"
                    or "System.Collections.Generic.IReadOnlyCollection`1"
                    or "System.Collections.Generic.IReadOnlyList`1")
            {
                var szHelper = _u.TryResolveCoreType("System.Collections.Generic.SZArrayHelper");
                if (szHelper is not null)
                {
                    string helperName = vcall.Name switch
                    {
                        "get_Count" => "GetCount",
                        "get_IsReadOnly" => "GetIsReadOnly",
                        "get_Item" => "GetItem",
                        "set_Item" => "SetItem",
                        _ => vcall.Name
                    };
                    var szReader = szHelper.Assembly.Reader;
                    foreach (var mh in szHelper.GetTypeDefinition().GetMethods())
                    {
                        var md = szReader.GetMethodDefinition(mh);
                        if (md.GetGenericParameters().Count != 1) continue;
                        if (szReader.GetString(md.Name) != helperName) continue;
                        var inst = _u.GetMethod(szHelper, mh, new[] { ifaceDt.TypeArgs[0] });
                        if (inst.ParamTypes.Length == vcall.ParamTypes.Length + 1)
                            return inst;
                    }
                }
            }
            var arrResolved = _u.ResolveVirtualMethod(_u.ArrayType, vcall);
            if (arrResolved is not null && !arrResolved.IsAbstract) return arrResolved;
        }
        else if (allocType is MdArrayTypeDesc)
        {
            var arrResolved = _u.ResolveVirtualMethod(_u.ArrayType, vcall);
            if (arrResolved is not null && !arrResolved.IsAbstract) return arrResolved;
        }
        return null;
    }

    private void ScanMethod(MethodDesc method)
    {
        if (method.IsSyntheticArrayMethod)
        {
            MarkCoreExceptionReachable("System.PlatformNotSupportedException");
            return;
        }
        if (method.Handle.IsNil || method.IsAbstract) return;

        // If this is a delegate Invoke / .ctor method, nothing in IL body to scan (runtime-implemented)
        if (method.DeclaringType.IsDelegate && method.IsRuntimeImpl)
        {
            if (method.IsConstructor) MarkTypeAllocated(method.DeclaringType);
            else if (method.Name is "BeginInvoke" or "EndInvoke")
                MarkCoreExceptionReachable("System.PlatformNotSupportedException");
            return;
        }

        // Special intrinsic reachability hooks!
        ScanIntrinsicDependencies(method);

        if (method.IsPInvoke)
        {
            if (Lowering.IntrinsicLowerer.IsNonTargetOsPInvoke(method, _u.CoreLib) || method.ReturnType.IsStruct)
            {
                MarkCoreExceptionReachable("System.PlatformNotSupportedException");
            }
            return;
        }
        if (method.IsInternalCall || method.IsRuntimeImpl) return;

        // Skip scanning body of methods completely replaced by intrinsics
        if (IsReplacedIntrinsic(method)) return;

        var r = method.Assembly.Reader;
        var md = r.GetMethodDefinition(method.Handle);
        if (md.RelativeVirtualAddress == 0)
        {
            MarkCoreExceptionReachable("System.PlatformNotSupportedException");
            return;
        }

        var body = method.Assembly.PeReader.GetMethodBody(md.RelativeVirtualAddress);
        var typeArgs = method.DeclaringType is DefinedTypeDesc dt ? dt.TypeArgs : Array.Empty<TypeDesc>();
        var ctx = new GenericContext(_u, typeArgs, method.MethodTypeArgs);

        var insts = _u.GetDecodedIl(method.Assembly, method.Handle, md.RelativeVirtualAddress);
        var trimInfo = CompileTimeConstants.AnalyzeMethodCfg(_u, _layout, _gc, method, insts, body.ExceptionRegions, ctx);
        _trimInfos[method] = trimInfo;

        // Scan local variable types
        if (!body.LocalSignature.IsNil)
        {
            var locals = _u.DecodeLocalVariables(method.Assembly, body.LocalSignature, ctx);
            foreach (var loc in locals) MarkTypeReachable(loc);
        }

        // Scan reachable exception clause catch types
        for (int ehi = 0; ehi < body.ExceptionRegions.Length; ehi++)
        {
            if (!trimInfo.ReachableExceptionRegions.Contains(ehi)) continue;
            var eh = body.ExceptionRegions[ehi];
            if (eh.Kind == ExceptionRegionKind.Catch && !eh.CatchType.IsNil)
            {
                var catchTy = _u.ResolveTypeEntity(method.Assembly, eh.CatchType, ctx);
                MarkTypeReachable(catchTy);
                if (method.Assembly != _u.CoreLib)
                {
                    _userHasCatchHandler = true;
                    if (_exceptionToStringReachable) _needsStackTraces = true;
                }
            }
        }

        TypeDesc? constrainedType = null;
        string callerDeclName = method.DeclaringType is DefinedTypeDesc callerDt ? callerDt.BaseFullName : method.DeclaringType.FullName;

        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            if (!trimInfo.ReachableOffsets.Contains(ins.Offset))
            {
                constrainedType = null;
                continue;
            }
            switch (ins.OpCode)
            {
                case IlOpCode.Constrained:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    constrainedType = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    MarkTypeReachable(constrainedType);
                    continue;
                }
                case IlOpCode.Call:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var target = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                    if (constrainedType is null)
                    {
                        if (CompileTimeConstants.TryEvalZeroArgConstantCall(_u, _layout, _gc, target, out _, method))
                            break;
                        if (CompileTimeConstants.TryEvalConstantStringCall(_u, _layout, _gc, target, out string constStr))
                        {
                            _stringLiterals.Add(constStr);
                            break;
                        }
                        if (!target.HasThis && target.Name == "GetExecutingAssembly" &&
                            target.DeclaringType.FullName == "System.Reflection.Assembly" && target.ParamTypes.Length == 0 &&
                            _u.TryResolveCoreType("System.Reflection.RuntimeAssembly") is { } rtAsm &&
                            _u.GetDeclaredMethods(rtAsm).FirstOrDefault(m => m.Name == "FromIndex" && m.ParamTypes.Length == 1) is { } fromIdx)
                        {
                            MarkMethodReachable(fromIdx);
                            break;
                        }
                    }
                    CheckExplicitStackTraceCall(callerDeclName, target);
                    if (constrainedType is not null && !target.HasThis && constrainedType is DefinedTypeDesc scdt)
                    {
                        var direct = _u.ResolveVirtualMethod(scdt, target);
                        if (direct is not null) MarkMethodReachable(direct);
                        else MarkMethodReachable(target);
                    }
                    else
                    {
                        MarkMethodReachable(target);
                    }
                    constrainedType = null;
                    break;
                }
                case IlOpCode.Callvirt:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var target = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                    if (constrainedType is null)
                    {
                        if (CompileTimeConstants.TryEvalZeroArgConstantCall(_u, _layout, _gc, target, out _, method))
                            break;
                        if (CompileTimeConstants.TryEvalConstantStringCall(_u, _layout, _gc, target, out string constStr))
                        {
                            _stringLiterals.Add(constStr);
                            break;
                        }
                        if (!target.HasThis && target.Name == "GetExecutingAssembly" &&
                            target.DeclaringType.FullName == "System.Reflection.Assembly" && target.ParamTypes.Length == 0 &&
                            _u.TryResolveCoreType("System.Reflection.RuntimeAssembly") is { } rtAsm &&
                            _u.GetDeclaredMethods(rtAsm).FirstOrDefault(m => m.Name == "FromIndex" && m.ParamTypes.Length == 1) is { } fromIdx)
                        {
                            MarkMethodReachable(fromIdx);
                            break;
                        }
                    }
                    CheckExplicitStackTraceCall(callerDeclName, target);
                    if (constrainedType is not null)
                    {
                        if (!target.HasThis && constrainedType is DefinedTypeDesc scdt)
                        {
                            var direct = _u.ResolveVirtualMethod(scdt, target);
                            if (direct is not null) MarkMethodReachable(direct);
                            else MarkMethodReachable(target);
                        }
                        else if (constrainedType.IsValueType && constrainedType is DefinedTypeDesc cdt)
                        {
                            var direct = _u.ResolveVirtualMethod(cdt, target);
                            if (direct is not null && direct.DeclaringType.Equals(cdt))
                            {
                                MarkMethodReachable(direct);
                            }
                            else
                            {
                                // Boxes the value type and dispatches virtually
                                MarkTypeAllocated(cdt);
                                MarkCoreExceptionReachable("System.OutOfMemoryException", includeCtor: false);
                                MarkVirtualCall(target);
                            }
                        }
                        else
                        {
                            if (target.HasThis) MarkCoreExceptionReachable("System.NullReferenceException");
                            if (target.IsVirtual) MarkVirtualCall(target);
                            else MarkMethodReachable(target);
                        }
                        constrainedType = null;
                    }
                    else
                    {
                        if (target.HasThis) MarkCoreExceptionReachable("System.NullReferenceException");
                        if (target.IsVirtual) MarkVirtualCall(target);
                        else MarkMethodReachable(target);
                    }
                    break;
                }
                case IlOpCode.Newobj:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var ctor = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                    if (ctor.DeclaringType == _u.StringType)
                    {
                        MarkTypeAllocated(_u.StringType);
                        MarkCoreExceptionReachable("System.OutOfMemoryException", includeCtor: false);
                        var helper = FindStringCtorHelper(_u, ctor);
                        if (helper is not null) MarkMethodReachable(helper);
                        break;
                    }
                    if (!ctor.DeclaringType.IsValueType)
                    {
                        MarkTypeAllocated(ctor.DeclaringType);
                        MarkCoreExceptionReachable("System.OutOfMemoryException", includeCtor: false);
                    }
                    else
                    {
                        MarkTypeReachable(ctor.DeclaringType);
                    }
                    MarkMethodReachable(ctor);
                    break;
                }
                case IlOpCode.Newarr:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var elemTy = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    var arrTy = _u.MakeSzArray(elemTy);
                    MarkTypeAllocated(arrTy);
                    MarkCoreExceptionReachable("System.OverflowException");
                    MarkCoreExceptionReachable("System.OutOfMemoryException", includeCtor: false);
                    break;
                }
                case IlOpCode.Box:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var boxTy = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    if (boxTy is DefinedTypeDesc bdt && bdt.IsNullable)
                    {
                        MarkTypeAllocated(bdt.TypeArgs[0]);
                    }
                    else
                    {
                        MarkTypeAllocated(boxTy);
                    }
                    MarkCoreExceptionReachable("System.OutOfMemoryException", includeCtor: false);
                    break;
                }
                case IlOpCode.Unbox:
                case IlOpCode.Unbox_Any:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var ty = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    MarkTypeReachable(ty);
                    MarkCoreExceptionReachable("System.NullReferenceException");
                    MarkCoreExceptionReachable("System.InvalidCastException");
                    break;
                }
                case IlOpCode.Castclass:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var ty = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    MarkTypeReachable(ty);
                    MarkCoreExceptionReachable("System.InvalidCastException");
                    break;
                }
                case IlOpCode.Ldelema:
                case IlOpCode.Ldelem:
                case IlOpCode.Stelem:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var ty = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    MarkTypeReachable(ty);
                    MarkCoreExceptionReachable("System.NullReferenceException");
                    MarkCoreExceptionReachable("System.IndexOutOfRangeException");
                    break;
                }
                case IlOpCode.Ldelem_I1:
                case IlOpCode.Ldelem_U1:
                case IlOpCode.Ldelem_I2:
                case IlOpCode.Ldelem_U2:
                case IlOpCode.Ldelem_I4:
                case IlOpCode.Ldelem_U4:
                case IlOpCode.Ldelem_I8:
                case IlOpCode.Ldelem_I:
                case IlOpCode.Ldelem_R4:
                case IlOpCode.Ldelem_R8:
                case IlOpCode.Ldelem_Ref:
                case IlOpCode.Stelem_I1:
                case IlOpCode.Stelem_I2:
                case IlOpCode.Stelem_I4:
                case IlOpCode.Stelem_I8:
                case IlOpCode.Stelem_I:
                case IlOpCode.Stelem_R4:
                case IlOpCode.Stelem_R8:
                case IlOpCode.Stelem_Ref:
                {
                    MarkCoreExceptionReachable("System.NullReferenceException");
                    MarkCoreExceptionReachable("System.IndexOutOfRangeException");
                    break;
                }
                case IlOpCode.Ldlen:
                case IlOpCode.Throw:
                {
                    MarkCoreExceptionReachable("System.NullReferenceException");
                    break;
                }
                case IlOpCode.Div:
                case IlOpCode.Rem:
                {
                    MarkCoreExceptionReachable("System.DivideByZeroException");
                    MarkCoreExceptionReachable("System.OverflowException");
                    break;
                }
                case IlOpCode.Div_Un:
                case IlOpCode.Rem_Un:
                {
                    MarkCoreExceptionReachable("System.DivideByZeroException");
                    break;
                }
                case IlOpCode.Add_Ovf:
                case IlOpCode.Add_Ovf_Un:
                case IlOpCode.Sub_Ovf:
                case IlOpCode.Sub_Ovf_Un:
                case IlOpCode.Mul_Ovf:
                case IlOpCode.Mul_Ovf_Un:
                case IlOpCode.Conv_Ovf_I1:
                case IlOpCode.Conv_Ovf_U1:
                case IlOpCode.Conv_Ovf_I2:
                case IlOpCode.Conv_Ovf_U2:
                case IlOpCode.Conv_Ovf_I4:
                case IlOpCode.Conv_Ovf_U4:
                case IlOpCode.Conv_Ovf_I8:
                case IlOpCode.Conv_Ovf_U8:
                case IlOpCode.Conv_Ovf_I:
                case IlOpCode.Conv_Ovf_U:
                case IlOpCode.Conv_Ovf_I1_Un:
                case IlOpCode.Conv_Ovf_U1_Un:
                case IlOpCode.Conv_Ovf_I2_Un:
                case IlOpCode.Conv_Ovf_U2_Un:
                case IlOpCode.Conv_Ovf_I4_Un:
                case IlOpCode.Conv_Ovf_U4_Un:
                case IlOpCode.Conv_Ovf_I8_Un:
                case IlOpCode.Conv_Ovf_U8_Un:
                case IlOpCode.Conv_Ovf_I_Un:
                case IlOpCode.Conv_Ovf_U_Un:
                {
                    MarkCoreExceptionReachable("System.OverflowException");
                    break;
                }
                case IlOpCode.Isinst:
                case IlOpCode.Ldobj:
                case IlOpCode.Stobj:
                case IlOpCode.Cpobj:
                case IlOpCode.Initobj:
                case IlOpCode.Sizeof:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var ty = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                    MarkTypeReachable(ty);
                    break;
                }
                case IlOpCode.Ldfld:
                case IlOpCode.Ldflda:
                case IlOpCode.Stfld:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var fld = _u.ResolveFieldEntity(method.Assembly, h, ctx);
                    MarkTypeReachable(fld.DeclaringType);
                    MarkTypeReachable(fld.FieldType);
                    if (!fld.DeclaringType.IsValueType && ins.OpCode != IlOpCode.Ldflda)
                    {
                        MarkCoreExceptionReachable("System.NullReferenceException");
                    }
                    break;
                }
                case IlOpCode.Ldsfld:
                case IlOpCode.Ldsflda:
                case IlOpCode.Stsfld:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var fld = _u.ResolveFieldEntity(method.Assembly, h, ctx);
                    if (ins.OpCode == IlOpCode.Ldsfld && CompileTimeConstants.TryEvalConstantStaticField(fld, out _))
                    {
                        break;
                    }
                    MarkTypeReachable(fld.DeclaringType);
                    MarkTypeReachable(fld.FieldType);
                    _reachableStaticFields.Add(fld);
                    MarkStaticConstructorIfPresent(fld.DeclaringType);
                    break;
                }
                case IlOpCode.Ldstr:
                {
                    var uh = MetadataTokens.UserStringHandle(ins.Token);
                    string s = r.GetUserString(uh);
                    _stringLiterals.Add(s);
                    break;
                }
                case IlOpCode.Ldtoken:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                    {
                        var ty = _u.ResolveTypeEntity(method.Assembly, h, ctx);
                        MarkTypeReachable(ty);
                        _typeTokenTypes.Add(ty);
                    }
                    else if (h.Kind is HandleKind.FieldDefinition or HandleKind.MemberReference)
                    {
                        // Field handle (e.g., RuntimeHelpers.InitializeArray)
                        try
                        {
                            var fld = _u.ResolveFieldEntity(method.Assembly, h, ctx);
                            MarkTypeReachable(fld.DeclaringType);
                            _reachableStaticFields.Add(fld);
                        }
                        catch
                        {
                            // MemberReference could be a method token
                            var mref = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                            MarkMethodReachable(mref);
                        }
                    }
                    else if (h.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification)
                    {
                        var mt = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                        MarkMethodReachable(mt);
                    }
                    break;
                }
                case IlOpCode.Ldftn:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var target = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                    MarkMethodReachable(target);
                    if (_u.IsDelegateLdftn(method.Assembly, insts, i, ctx)) _delegateTargets.Add(target);
                    else _functionPointerTargets.Add(target);
                    break;
                }
                case IlOpCode.Ldvirtftn:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    var target = _u.ResolveMethodEntity(method.Assembly, h, ctx);
                    MarkVirtualCall(target);
                    // Also mark any already-known or future implementations as delegate targets
                    _delegateTargets.Add(target);
                    break;
                }
                default:
                    if (ins.OpCode is not (IlOpCode.Volatile or IlOpCode.Unaligned or IlOpCode.Readonly or IlOpCode.Tail))
                    {
                        constrainedType = null;
                    }
                    break;
            }
        }
    }

    private void ScanIntrinsicDependencies(MethodDesc method)
    {
        if (method.DeclaringType == _u.DelegateType && method.Name == "CombineImpl")
        {
            MarkTypeAllocated(_u.MakeSzArray(_u.DelegateType));
        }
        if (method.DeclaringType == _u.StringType)
        {
            _stringLiterals.Add("");
            if (method.Name == "get_Chars")
            {
                MarkCoreExceptionReachable("System.NullReferenceException");
                MarkCoreExceptionReachable("System.IndexOutOfRangeException");
            }
            else if (method.Name is "get_Length" or "GetRawStringData")
            {
                MarkCoreExceptionReachable("System.NullReferenceException");
            }
            else if (method.Name == "FastAllocateString")
            {
                MarkCoreExceptionReachable("System.OutOfMemoryException", includeCtor: false);
            }
        }
        string decl = method.DeclaringType is DefinedTypeDesc d ? d.BaseFullName : method.DeclaringType.FullName;
        if (decl == "System.Object" && method.Name == "GetType")
        {
            MarkCoreExceptionReachable("System.NullReferenceException");
            MarkRuntimeTypeObjectsNeeded();
        }
        else if (decl == "System.Type" && method.Name is "GetTypeFromHandle" or "GetTypeFromSemanticId")
        {
            MarkRuntimeTypeObjectsNeeded();
        }
        else if (decl == "System.Array" && method.Name is "get_Length" or "get_NativeLength")
        {
            MarkCoreExceptionReachable("System.NullReferenceException");
        }
        else if (decl is "System.Span`1" or "System.ReadOnlySpan`1")
        {
            if (method.Name == "get_Item") MarkCoreExceptionReachable("System.IndexOutOfRangeException");
            else if (method.Name == "Slice") MarkCoreExceptionReachable("System.ArgumentOutOfRangeException");
        }
        if (decl == "System.Activator" && method.Name == "CreateDefaultInstance" && method.MethodTypeArgs.Length == 1)
        {
            var t = method.MethodTypeArgs[0];
            MarkTypeAllocated(t);
            if (t is DefinedTypeDesc tdt && !tdt.IsValueType && !tdt.IsAbstract && !tdt.IsInterface)
            {
                var ctor = _u.GetDeclaredMethods(tdt).FirstOrDefault(m => m.IsConstructor && m.ParamTypes.Length == 0);
                if (ctor is not null) MarkMethodReachable(ctor);
            }
        }
        var factoryTarget = ResolveGenericFactoryType(_u, method);
        if (factoryTarget is not null)
        {
            MarkTypeAllocated(factoryTarget);
            var ctor = _u.GetDeclaredMethods(factoryTarget).FirstOrDefault(m => m.IsConstructor && m.ParamTypes.Length == 0);
            if (ctor is not null) MarkMethodReachable(ctor);
        }
    }

    public static DefinedTypeDesc? ResolveGenericFactoryType(AssemblyUniverse u, MethodDesc method)
    {
        if (method.DeclaringType is not DefinedTypeDesc decl) return null;
        string baseName = decl.BaseFullName;

        if (baseName == "System.Collections.Generic.ArraySortHelper`1" && method.Name == "CreateArraySortHelper" && decl.TypeArgs.Length == 1)
        {
            var t = decl.TypeArgs[0];
            var icompDef = u.TryResolveCoreType("System.IComparable`1");
            bool isComparable = icompDef is not null && u.IsAssignableTo(t, u.MakeGenericType(icompDef, new[] { t }));
            var targetDef = u.TryResolveCoreType(isComparable
                ? "System.Collections.Generic.GenericArraySortHelper`1"
                : "System.Collections.Generic.ArraySortHelper`1");
            return targetDef is not null ? u.MakeGenericType(targetDef, new[] { t }) : null;
        }
        if (baseName == "System.Collections.Generic.ArraySortHelper`2" && method.Name == "CreateArraySortHelper" && decl.TypeArgs.Length == 2)
        {
            var tk = decl.TypeArgs[0];
            var tv = decl.TypeArgs[1];
            var icompDef = u.TryResolveCoreType("System.IComparable`1");
            bool isComparable = icompDef is not null && u.IsAssignableTo(tk, u.MakeGenericType(icompDef, new[] { tk }));
            var targetDef = u.TryResolveCoreType(isComparable
                ? "System.Collections.Generic.GenericArraySortHelper`2"
                : "System.Collections.Generic.ArraySortHelper`2");
            return targetDef is not null ? u.MakeGenericType(targetDef, new[] { tk, tv }) : null;
        }
        if (baseName == "System.Collections.Generic.EqualityComparer`1" && method.Name == "CreateDefaultComparer" && decl.TypeArgs.Length == 1)
        {
            var t = decl.TypeArgs[0];
            if (t.Primitive == PrimitiveKind.Byte)
            {
                return u.TryResolveCoreType("System.Collections.Generic.ByteEqualityComparer");
            }
            var ieqDef = u.TryResolveCoreType("System.IEquatable`1");
            bool isEquatable = ieqDef is not null && u.IsAssignableTo(t, u.MakeGenericType(ieqDef, new[] { t }));
            var targetDef = u.TryResolveCoreType(isEquatable
                ? "System.Collections.Generic.GenericEqualityComparer`1"
                : "System.Collections.Generic.ObjectEqualityComparer`1");
            return targetDef is not null ? u.MakeGenericType(targetDef, new[] { t }) : null;
        }
        if (baseName == "System.Collections.Generic.Comparer`1" && method.Name == "CreateDefaultComparer" && decl.TypeArgs.Length == 1)
        {
            var t = decl.TypeArgs[0];
            var icompDef = u.TryResolveCoreType("System.IComparable`1");
            bool isComparable = icompDef is not null && u.IsAssignableTo(t, u.MakeGenericType(icompDef, new[] { t }));
            var targetDef = u.TryResolveCoreType(isComparable
                ? "System.Collections.Generic.GenericComparer`1"
                : "System.Collections.Generic.ObjectComparer`1");
            return targetDef is not null ? u.MakeGenericType(targetDef, new[] { t }) : null;
        }
        return null;
    }

    public static MethodDesc? FindStringCtorHelper(AssemblyUniverse u, MethodDesc stringCtor)
    {
        foreach (var m in u.GetDeclaredMethods(u.StringType))
        {
            if (m.Name != "Ctor" || m.HasThis) continue;
            if (m.ParamTypes.Length != stringCtor.ParamTypes.Length) continue;
            bool match = true;
            for (int i = 0; i < m.ParamTypes.Length; i++)
            {
                if (!m.ParamTypes[i].Equals(stringCtor.ParamTypes[i])) { match = false; break; }
            }
            if (match) return m;
        }
        return null;
    }

    public static bool IsReplacedIntrinsic(MethodDesc method)
    {
        string decl = method.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : method.DeclaringType.FullName;
        if (decl == "System.Runtime.CompilerServices.Unsafe")
        {
            return method.Name is "As" or "AsPointer" or "AsRef" or "Add" or "AddByteOffset"
                or "Subtract" or "SubtractByteOffset" or "ByteOffset" or "SizeOf"
                or "Read" or "ReadUnaligned" or "Write" or "WriteUnaligned"
                or "Copy" or "CopyBlock" or "CopyBlockUnaligned"
                or "InitBlock" or "InitBlockUnaligned"
                or "IsNullRef" or "NullRef" or "AreSame"
                or "IsAddressGreaterThan" or "IsAddressLessThan"
                or "SkipInit" or "BitCast";
        }
        if (decl == "System.String" && method.Name is "get_Length" or "get_Chars" or "GetRawStringData" or "FastAllocateString")
            return true;
        if (decl == "System.Object" && method.Name is "GetType" or "MemberwiseClone")
            return true;
        if (decl == "System.Type" && method.Name is "GetTypeFromHandle" or "GetTypeFromSemanticId" or "get_Name" or "get_FullName")
            return true;
        if (decl == "System.Array" && method.Name is "get_Length" or "get_NativeLength" or "get_Rank" or "GetLength" or "GetLowerBound" or "InternalClone" or "InternalGetValue" or "InternalSetValue" or "InternalElementType")
            return true;
        if (decl == "System.IntPtr" && method.Name == "get_Size")
            return true;
        if (decl == "System.UIntPtr" && method.Name == "get_Size")
            return true;
        if (decl == "System.GCCollectionRuntime")
            return true;
        if (decl == "System.GC" && method.Name is "SuppressFinalize" or "ReRegisterForFinalize" or "get_HasGenerations" or "InternalAllocateUninitializedArray")
            return true;
        if (decl == "System.Activator" && method.Name is "HasDefaultConstructor" or "HasNonPublicDefaultConstructor" or "CreateDefaultInstance")
            return true;
        if (decl == "System.Runtime.CompilerServices.RuntimeHelpers" &&
            method.Name is "IsReferenceOrContainsReferences" or "InitializeArray" or "CreateSpan" or "GetRawData" or "GetRawArrayData"
                or "ObjectContainsReferences" or "CloneBoxedValue" or "AreEqual" or "AllocateUninitializedObject" or "RunClassConstructor")
            return true;
        if (decl == "System.Runtime.InteropServices.MemoryMarshal" &&
            method.Name is "GetArrayDataReference" or "GetReference")
            return true;
        if (decl == "System.Buffer" && method.Name is "Memmove" or "ZeroMemory" or "RecordReferenceWrites")
            return true;
        if (decl == "System.BitConverter" &&
            method.Name is "SingleToInt32Bits" or "Int32BitsToSingle" or "SingleToUInt32Bits" or "UInt32BitsToSingle"
                or "DoubleToInt64Bits" or "Int64BitsToDouble" or "DoubleToUInt64Bits" or "UInt64BitsToDouble")
            return true;
        if (decl == "System.Numerics.BitOperations" &&
            method.Name is "LeadingZeroCount" or "TrailingZeroCount" or "PopCount" or "RotateLeft" or "RotateRight")
            return true;
        if (decl == "System.Threading.Interlocked" &&
            method.Name is "CompareExchange" or "Exchange" or "Add" or "Increment" or "Decrement" or "And" or "Or" or "Read" or "MemoryBarrier" or "MemoryBarrierProcessWide")
            return true;
        if (decl == "System.Threading.Volatile" && method.Name is "Read" or "Write")
            return true;
        if (decl == "System.Runtime.InteropServices.WebAssembly.NetCraneNative" && method.Name == "ThreadStartManaged")
            return true;
        if (decl is "System.Collections.Generic.ArraySortHelper`1" or "System.Collections.Generic.ArraySortHelper`2" &&
            method.Name == "CreateArraySortHelper")
            return true;
        if (decl is "System.Collections.Generic.EqualityComparer`1" or "System.Collections.Generic.Comparer`1" &&
            method.Name == "CreateDefaultComparer")
            return true;
        if (decl == "System.Runtime.Intrinsics.Wasm.PackedSimd" && method.Name == "get_IsSupported")
            return true;
        if (decl == "System.Collections.Generic.WasmSimdSort" && method.Name == "TrySort")
            return true;
        if (Lowering.Vector128Intrinsics.CanHandle(method))
            return true;
        if (decl is "System.Runtime.Intrinsics.Vector64"
                or "System.Runtime.Intrinsics.Vector256" or "System.Runtime.Intrinsics.Vector512"
                or "System.Numerics.Vector" && method.Name == "get_IsHardwareAccelerated")
            return true;
        if (decl == "System.Runtime.Serialization.SerializationGuard" &&
            method.Name.Contains("ThrowIfDeserializationInProgress", StringComparison.Ordinal))
            return true;
        return false;
    }

    private void CheckExplicitStackTraceCall(string callerDeclName, MethodDesc target)
    {
        if (_needsStackTraces || callerDeclName == "System.Exception") return;
        string tDecl = target.DeclaringType is DefinedTypeDesc tdt ? tdt.BaseFullName : target.DeclaringType.FullName;
        if (tDecl == "System.Exception" && target.Name is "get_StackTrace" or "get_CapturedStackTrace" or "ToString")
        {
            _needsStackTraces = true;
        }
    }
}

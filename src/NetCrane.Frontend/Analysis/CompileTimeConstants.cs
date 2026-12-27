// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NetCrane.Frontend.IL;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Analysis;

public enum ConstKind : byte
{
    Unknown = 0,
    Int = 1,
    TypeToken = 2,
    Null = 3,
    NonNull = 4,
}

public readonly record struct ConstVal(ConstKind Kind, long IntValue, TypeDesc? TypeValue)
{
    public static readonly ConstVal Unknown = default;
    public static readonly ConstVal Null = new(ConstKind.Null, 0, null);
    public static readonly ConstVal NonNull = new(ConstKind.NonNull, 1, null);
    public static ConstVal FromInt(long v) => new(ConstKind.Int, v, null);
    public static ConstVal FromBool(bool b) => new(ConstKind.Int, b ? 1 : 0, null);
    public static ConstVal FromType(TypeDesc t) => new(ConstKind.TypeToken, 0, t);
    public bool IsInt => Kind == ConstKind.Int;
    public bool IsType => Kind == ConstKind.TypeToken && TypeValue is not null;
    public bool IsKnownTruthy(out bool truthy)
    {
        if (Kind == ConstKind.Int) { truthy = IntValue != 0; return true; }
        if (Kind == ConstKind.NonNull) { truthy = true; return true; }
        if (Kind == ConstKind.Null) { truthy = false; return true; }
        truthy = false;
        return false;
    }
}

public sealed class MethodTrimInfo
{
    public required HashSet<int> ReachableOffsets { get; init; }
    /// <summary>Maps conditional branch IL offset -> forced target IL offset (either branch target or fallthrough NextOffset).</summary>
    public required Dictionary<int, int> ForcedBranches { get; init; }
    public required HashSet<int> ReachableExceptionRegions { get; init; }
}

/// <summary>
/// Shared compile-time constant evaluator and CFG dead-branch folder used identically by
/// both <see cref="ReachabilityAnalyzer"/> and MethodLowerer so reachability pruning and
/// lowered Cranelift IR always agree 100%.
/// </summary>
public static class CompileTimeConstants
{
    public static bool TryEvalZeroArgConstantCall(
        AssemblyUniverse u,
        TargetLayoutEngine layout,
        GcKind gc,
        MethodDesc target,
        out long value,
        MethodDesc? caller = null)
    {
        value = 0;
        if (target.HasThis || target.ParamTypes.Length != 0) return false;
        string decl = target.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : target.DeclaringType.FullName;
        string name = target.Name;

        // 1. Hardware SIMD intrinsics: Vector128 is lowered directly to Cranelift v128 (SSE2+ / NEON).
        //    Vector64/128/256/512<T>.IsSupported, Scalar<T>.IsSupported, and System.Numerics.Vector<T>.IsSupported
        //    test whether element type T is one of the 12 supported numeric primitive types (not hardware support);
        //    only ISA-specific X86/Arm/Wasm classes and Vector64/256/512/Vector IsHardwareAccelerated fold to false.
        if (decl is "System.Runtime.Intrinsics.Vector64`1"
                or "System.Runtime.Intrinsics.Vector128`1"
                or "System.Runtime.Intrinsics.Vector256`1"
                or "System.Runtime.Intrinsics.Vector512`1"
                or "System.Runtime.Intrinsics.Scalar`1"
                or "System.Numerics.Vector`1" &&
            target.DeclaringType is DefinedTypeDesc vecDt && vecDt.TypeArgs.Length == 1)
        {
            if (name == "get_IsSupported")
            {
                value = Lowering.Vector128Intrinsics.TryGetLane(vecDt.TypeArgs[0], out _, out _, out _, out _) ? 1 : 0;
                return true;
            }
            if (name == "get_Count" &&
                Lowering.Vector128Intrinsics.TryGetLane(vecDt.TypeArgs[0], out _, out _, out int elemSize, out _))
            {
                int vecBytes = decl switch
                {
                    "System.Runtime.Intrinsics.Vector64`1" => 8,
                    "System.Runtime.Intrinsics.Vector128`1" => 16,
                    "System.Runtime.Intrinsics.Vector256`1" => 32,
                    "System.Runtime.Intrinsics.Vector512`1" => 64,
                    _ => 0,
                };
                if (vecBytes != 0)
                {
                    value = vecBytes / elemSize;
                    return true;
                }
            }
        }
        if (decl == "System.Runtime.Intrinsics.Vector128" && name == "get_IsHardwareAccelerated")
        {
            // CoreLib internal text/span helpers guard Sse2/AdvSimd/PackedSimd loops with Vector128.IsHardwareAccelerated
            // and throw PlatformNotSupportedException if none of those ISA-specific classes are enabled.
            // User assemblies and libraries get true (1), backed directly by Cranelift v128 SIMD.
            value = caller is not null && caller.Assembly == u.CoreLib ? 0 : 1;
            return true;
        }
        if (name == "get_IsSupported" &&
            (decl.StartsWith("System.Runtime.Intrinsics.X86.", StringComparison.Ordinal) ||
             decl.StartsWith("System.Runtime.Intrinsics.Arm.", StringComparison.Ordinal) ||
             decl.StartsWith("System.Runtime.Intrinsics.Wasm.", StringComparison.Ordinal)))
        {
            value = 0;
            return true;
        }
        if (name == "get_IsHardwareAccelerated" &&
            (decl is "System.Runtime.Intrinsics.Vector64"
                or "System.Runtime.Intrinsics.Vector256" or "System.Runtime.Intrinsics.Vector512"
                or "System.Numerics.Vector"))
        {
            value = 0;
            return true;
        }

        if (decl == "System.PackedSpanHelpers" && name == "get_PackedIndexOfIsSupported")
        {
            value = 0;
            return true;
        }

        // 2. NetWasm PlatformWorld & OS switches on native Linux x86_64
        if (decl == "System.Runtime.InteropServices.PlatformWorld" &&
            name is "ProvidesWasi" or "ImportsEventLoop" or "ImportsMonotonicClock"
                or "ImportsProcessExit" or "HasSynchronousExports" or "HasHostEventLoop")
        {
            value = 0;
            return true;
        }
        if (decl == "System.OperatingSystem")
        {
            if (name == "IsLinux") { value = OperatingSystem.IsLinux() ? 1 : 0; return true; }
            if (name == "IsMacOS") { value = OperatingSystem.IsMacOS() ? 1 : 0; return true; }
            if (name == "IsWindows") { value = OperatingSystem.IsWindows() ? 1 : 0; return true; }
            if (name is "IsBrowser" or "IsWasi" or "IsMacCatalyst"
                or "IsIOS" or "IsTvOS" or "IsWatchOS" or "IsAndroid" or "IsFreeBSD")
            {
                value = 0;
                return true;
            }
        }

        // 3. Target architecture & runtime constants
        if (decl is "System.IntPtr" or "System.UIntPtr" && name == "get_Size")
        {
            value = 8;
            return true;
        }
        if (decl == "System.Environment" && name is "get_Is64BitProcess" or "get_Is64BitOperatingSystem")
        {
            value = 1;
            return true;
        }
        if (decl == "System.GC" && name == "get_HasGenerations")
        {
            value = gc == GcKind.NetWasmGen ? 1 : 0;
            return true;
        }
        if (decl == "System.Runtime.CompilerServices.RuntimeHelpers" &&
            name == "IsReferenceOrContainsReferences" && target.MethodTypeArgs.Length == 1)
        {
            var t = target.MethodTypeArgs[0];
            bool hasRefs = t.IsReferenceType || t.IsByRef || (t.IsStruct && layout.GetLayout(t).ValueContainsReferences);
            value = hasRefs ? 1 : 0;
            return true;
        }
        if (decl == "System.SR" && name is "UsingResourceKeys" or "GetUsingResourceKeysSwitchValue")
        {
            // NetWasm.CoreLib embeds literal strings directly when UsingResourceKeys()==false (0);
            // upstream pure-IL framework assemblies (System.Linq, etc.) use ResourceManager unless UsingResourceKeys()==true (1).
            value = target.Assembly == u.CoreLib ? 0 : 1;
            return true;
        }
        if (decl == "System.Runtime.InteropServices.ProgramSidecars" && name == "get_TypeNamesSupported")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Runtime.InteropServices.NetWasmHost" && name == "get_IsJavaScriptHost")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Diagnostics.Tracing.EventSource" && name == "get_IsSupported")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Diagnostics.Debugger" && name == "get_IsSupported")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Diagnostics.Metrics.Meter" && name == "get_IsSupported")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Runtime.CompilerServices.RuntimeFeature" &&
            name is "get_IsDynamicCodeSupported" or "get_IsDynamicCodeCompiled")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Linq.Enumerable" && name == "get_IsSizeOptimized")
        {
            value = 1;
            return true;
        }
        if (decl == "System.Net.Http.GlobalHttpSettings+SocketsHttpHandler" && name == "get_AllowHttp3")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Net.Http.GlobalHttpSettings+DiagnosticsHandler" && name == "get_EnableActivityPropagation")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Net.Http.GlobalHttpSettings+MetricsHandler" && name == "get_IsGloballyEnabled")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Reflection.Metadata.MetadataUpdater" && name == "get_IsSupported")
        {
            value = 0;
            return true;
        }
        if (decl == "System.Runtime.CompilerServices.Unsafe" &&
            name == "SizeOf" && target.MethodTypeArgs.Length == 1)
        {
            value = layout.GetLayout(target.MethodTypeArgs[0]).StorageSize;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Evaluates parameterless System.SR.* resource getters (which branch on UsingResourceKeys() == false
    /// and return a constant literal) directly into the constant string literal, avoiding emitting
    /// hundreds of tiny SR getter functions and breaking the SR..cctor -> AppContext -> Dictionary cascade.
    /// </summary>
    public static bool TryEvalConstantStringCall(
        AssemblyUniverse u,
        TargetLayoutEngine layout,
        GcKind gc,
        MethodDesc target,
        out string value)
    {
        value = string.Empty;
        if (target.HasThis || target.ParamTypes.Length != 0 || target.MethodTypeArgs.Length != 0)
            return false;
        if (target.ReturnType != u.StringType || target.Handle.IsNil || target.IsAbstract || target.IsInternalCall)
            return false;
        string decl = target.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : target.DeclaringType.FullName;
        if (decl != "System.SR" && !decl.EndsWith(".SR", StringComparison.Ordinal))
            return false;

        var r = target.Assembly.Reader;
        var md = r.GetMethodDefinition(target.Handle);
        if (md.RelativeVirtualAddress == 0) return false;

        var body = target.Assembly.PeReader.GetMethodBody(md.RelativeVirtualAddress);
        if (body.ExceptionRegions.Length > 0) return false;

        var emptyCtx = GenericContext.Empty(u);
        var insts = u.GetDecodedIl(target.Assembly, target.Handle, md.RelativeVirtualAddress);
        var trim = AnalyzeMethodCfg(u, layout, gc, target, insts, body.ExceptionRegions, emptyCtx);

        string? found = null;
        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            if (!trim.ReachableOffsets.Contains(ins.Offset)) continue;
            switch (ins.OpCode)
            {
                case IlOpCode.Nop:
                case IlOpCode.Br:
                case IlOpCode.Br_S:
                case IlOpCode.Brtrue:
                case IlOpCode.Brtrue_S:
                case IlOpCode.Brfalse:
                case IlOpCode.Brfalse_S:
                case IlOpCode.Ret:
                    break;
                case IlOpCode.Call:
                {
                    var callee = u.ResolveMethodEntity(target.Assembly, MetadataTokens.EntityHandle(ins.Token), emptyCtx);
                    if (!TryEvalZeroArgConstantCall(u, layout, gc, callee, out _))
                        return false;
                    break;
                }
                case IlOpCode.Ldstr:
                {
                    if (found is not null) return false;
                    found = r.GetUserString(MetadataTokens.UserStringHandle(ins.Token));
                    break;
                }
                default:
                    return false;
            }
        }
        if (found is null) return false;
        value = found;
        return true;
    }

    public static bool TryEvalConstantStaticField(FieldDesc fld, out ConstVal val)
    {
        if (fld.DeclaringType.BaseFullName == "System.BitConverter" && fld.Name == "IsLittleEndian")
        {
            val = ConstVal.FromBool(true);
            return true;
        }
        val = ConstVal.Unknown;
        return false;
    }

    public static bool TryEvalTypeQueryCall(
        AssemblyUniverse u,
        MethodDesc target,
        ConstVal? thisVal,
        ConstVal[] args,
        out ConstVal result)
    {
        result = ConstVal.Unknown;
        string decl = target.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : target.DeclaringType.FullName;
        string name = target.Name;

        if (decl == "System.Collections.Generic.WasmSimdSort" && name == "TrySort")
        {
            result = ConstVal.FromBool(false);
            return true;
        }
        if (decl == "System.Diagnostics.Tracing.EventSource" && name == "IsEnabled")
        {
            result = ConstVal.FromBool(false);
            return true;
        }

        if (decl != "System.Type") return false;

        if (name == "GetTypeFromHandle" && args.Length == 1 && args[0].IsType)
        {
            result = args[0];
            return true;
        }
        if (name == "op_Equality" && args.Length == 2 && args[0].IsType && args[1].IsType)
        {
            result = ConstVal.FromBool(args[0].TypeValue!.Equals(args[1].TypeValue!));
            return true;
        }
        if (name == "op_Inequality" && args.Length == 2 && args[0].IsType && args[1].IsType)
        {
            result = ConstVal.FromBool(!args[0].TypeValue!.Equals(args[1].TypeValue!));
            return true;
        }
        if (thisVal is { IsType: true } tv)
        {
            var t = tv.TypeValue!;
            if (args.Length == 0)
            {
                switch (name)
                {
                    case "get_IsValueType": result = ConstVal.FromBool(t.IsValueType); return true;
                    case "get_IsEnum": result = ConstVal.FromBool(t.IsEnum); return true;
                    case "get_IsInterface": result = ConstVal.FromBool(t.IsInterface); return true;
                    case "get_IsArray": result = ConstVal.FromBool(t is SzArrayTypeDesc or MdArrayTypeDesc); return true;
                    case "get_IsSZArray": result = ConstVal.FromBool(t is SzArrayTypeDesc); return true;
                    case "get_IsByRef": result = ConstVal.FromBool(t.IsByRef); return true;
                    case "get_IsPointer": result = ConstVal.FromBool(t.IsPointer); return true;
                    case "get_IsPrimitive":
                        result = ConstVal.FromBool(t.Primitive is >= PrimitiveKind.Boolean and <= PrimitiveKind.UIntPtr);
                        return true;
                }
            }
            else if (args.Length == 1 && args[0].IsType)
            {
                if (name == "IsAssignableFrom")
                {
                    result = ConstVal.FromBool(u.IsAssignableTo(args[0].TypeValue!, t));
                    return true;
                }
                if (name == "IsAssignableTo")
                {
                    result = ConstVal.FromBool(u.IsAssignableTo(t, args[0].TypeValue!));
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Walks the IL CFG of a closed method from entry (IL_0000), evaluating compile-time constants
    /// and pruning provably untaken branches (SIMD feature guards, typeof(T) == typeof(...),
    /// IntPtr.Size, BitConverter.IsLittleEndian, PlatformWorld, etc.).
    /// </summary>
    public static MethodTrimInfo AnalyzeMethodCfg(
        AssemblyUniverse u,
        TargetLayoutEngine layout,
        GcKind gc,
        MethodDesc method,
        List<IlInstruction> insts,
        ImmutableArray<ExceptionRegion> ehRegions,
        GenericContext ctx)
    {
        var reachableOffsets = new HashSet<int>();
        var forcedBranches = new Dictionary<int, int>();
        var reachableEh = new HashSet<int>();

        if (insts.Count == 0)
        {
            return new MethodTrimInfo
            {
                ReachableOffsets = reachableOffsets,
                ForcedBranches = forcedBranches,
                ReachableExceptionRegions = reachableEh
            };
        }

        // Map IL offset -> instruction index and identify basic block leaders
        var offsetToIdx = new Dictionary<int, int>(insts.Count);
        for (int i = 0; i < insts.Count; i++) offsetToIdx[insts[i].Offset] = i;

        var leaders = new HashSet<int> { insts[0].Offset };
        foreach (var eh in ehRegions)
        {
            leaders.Add(eh.TryOffset);
            leaders.Add(eh.HandlerOffset);
            if (eh.Kind == ExceptionRegionKind.Filter && eh.FilterOffset >= 0) leaders.Add(eh.FilterOffset);
        }
        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            if (ins.BranchTarget >= 0)
            {
                leaders.Add(ins.BranchTarget);
                if (i + 1 < insts.Count) leaders.Add(insts[i + 1].Offset);
            }
            else if (ins.SwitchTargets is not null)
            {
                foreach (int t in ins.SwitchTargets) leaders.Add(t);
                if (i + 1 < insts.Count) leaders.Add(insts[i + 1].Offset);
            }
            else if (ins.OpCode is IlOpCode.Ret or IlOpCode.Throw or IlOpCode.Rethrow or IlOpCode.Endfinally or IlOpCode.Endfilter)
            {
                if (i + 1 < insts.Count) leaders.Add(insts[i + 1].Offset);
            }
        }

        // Per-block constant state (meet lattice: Unknown = Top/unknown, Const = specific value)
        // If a block is reached from multiple predecessors with differing values, we widen to Unknown and re-visit!
        var blockInStack = new Dictionary<int, List<ConstVal>>();
        var blockInLocals = new Dictionary<int, Dictionary<int, ConstVal>>();
        var worklist = new Queue<int>();

        void EnqueueBlock(int targetOff, List<ConstVal> inStack, Dictionary<int, ConstVal> inLocals)
        {
            if (!offsetToIdx.ContainsKey(targetOff)) return;
            if (!blockInStack.TryGetValue(targetOff, out var existingStack))
            {
                blockInStack[targetOff] = new List<ConstVal>(inStack);
                blockInLocals[targetOff] = new Dictionary<int, ConstVal>(inLocals);
                worklist.Enqueue(targetOff);
                return;
            }
            bool changed = false;
            int minLen = Math.Min(existingStack.Count, inStack.Count);
            for (int i = 0; i < minLen; i++)
            {
                if (existingStack[i].Kind != ConstKind.Unknown && !existingStack[i].Equals(inStack[i]))
                {
                    existingStack[i] = ConstVal.Unknown;
                    changed = true;
                }
            }
            var existingLocs = blockInLocals[targetOff];
            foreach (var key in existingLocs.Keys.ToList())
            {
                if (!inLocals.TryGetValue(key, out var incoming) || !existingLocs[key].Equals(incoming))
                {
                    existingLocs.Remove(key);
                    changed = true;
                }
            }
            if (changed) worklist.Enqueue(targetOff);
        }

        // Branch decision accumulator: if a branch is ever NOT forced (or forced two different ways across iterations), remove from forcedBranches!
        var unforcedBranches = new HashSet<int>();
        void RecordBranch(int brOff, int? forcedTarget)
        {
            if (unforcedBranches.Contains(brOff)) return;
            if (forcedTarget is null)
            {
                unforcedBranches.Add(brOff);
                forcedBranches.Remove(brOff);
            }
            else if (forcedBranches.TryGetValue(brOff, out int prev) && prev != forcedTarget.Value)
            {
                unforcedBranches.Add(brOff);
                forcedBranches.Remove(brOff);
            }
            else
            {
                forcedBranches[brOff] = forcedTarget.Value;
            }
        }

        EnqueueBlock(insts[0].Offset, new List<ConstVal>(), new Dictionary<int, ConstVal>());

        while (worklist.Count > 0)
        {
            int leaderOff = worklist.Dequeue();
            int idx = offsetToIdx[leaderOff];
            var stack = new List<ConstVal>(blockInStack[leaderOff]);
            var locals = new Dictionary<int, ConstVal>(blockInLocals[leaderOff]);
            var emptyLocals = new Dictionary<int, ConstVal>();

            ConstVal Pop()
            {
                if (stack.Count == 0) return ConstVal.Unknown;
                var v = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                return v;
            }

            while (idx < insts.Count)
            {
                var ins = insts[idx];
                if (ins.Offset != leaderOff && leaders.Contains(ins.Offset))
                {
                    EnqueueBlock(ins.Offset, stack, locals);
                    break;
                }

                reachableOffsets.Add(ins.Offset);

                // If this instruction is inside any try region, that try's handlers are reachable!
                for (int ehi = 0; ehi < ehRegions.Length; ehi++)
                {
                    if (reachableEh.Contains(ehi)) continue;
                    var eh = ehRegions[ehi];
                    if (ins.Offset >= eh.TryOffset && ins.Offset < eh.TryOffset + eh.TryLength)
                    {
                        reachableEh.Add(ehi);
                        var hStack = eh.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter
                            ? new List<ConstVal> { ConstVal.Unknown }
                            : new List<ConstVal>();
                        EnqueueBlock(eh.HandlerOffset, hStack, emptyLocals);
                        if (eh.Kind == ExceptionRegionKind.Filter && eh.FilterOffset >= 0)
                            EnqueueBlock(eh.FilterOffset, new List<ConstVal> { ConstVal.Unknown }, emptyLocals);
                    }
                }

                bool terminated = false;
                switch (ins.OpCode)
                {
                    case IlOpCode.Nop: case IlOpCode.Break: case IlOpCode.Volatile:
                    case IlOpCode.Unaligned: case IlOpCode.Readonly: case IlOpCode.Tail:
                    case IlOpCode.Constrained: case IlOpCode.Ckfinite:
                        break;

                    case IlOpCode.Ldc_I4_M1: stack.Add(ConstVal.FromInt(-1)); break;
                    case IlOpCode.Ldc_I4_0: stack.Add(ConstVal.FromInt(0)); break;
                    case IlOpCode.Ldc_I4_1: stack.Add(ConstVal.FromInt(1)); break;
                    case IlOpCode.Ldc_I4_2: stack.Add(ConstVal.FromInt(2)); break;
                    case IlOpCode.Ldc_I4_3: stack.Add(ConstVal.FromInt(3)); break;
                    case IlOpCode.Ldc_I4_4: stack.Add(ConstVal.FromInt(4)); break;
                    case IlOpCode.Ldc_I4_5: stack.Add(ConstVal.FromInt(5)); break;
                    case IlOpCode.Ldc_I4_6: stack.Add(ConstVal.FromInt(6)); break;
                    case IlOpCode.Ldc_I4_7: stack.Add(ConstVal.FromInt(7)); break;
                    case IlOpCode.Ldc_I4_8: stack.Add(ConstVal.FromInt(8)); break;
                    case IlOpCode.Ldc_I4_S: case IlOpCode.Ldc_I4: stack.Add(ConstVal.FromInt(ins.Int32Operand)); break;
                    case IlOpCode.Ldc_I8: stack.Add(ConstVal.FromInt(ins.Int64Operand)); break;
                    case IlOpCode.Ldnull: stack.Add(ConstVal.Null); break;
                    case IlOpCode.Ldstr: stack.Add(ConstVal.NonNull); break;
                    case IlOpCode.Ldc_R4: case IlOpCode.Ldc_R8:
                    case IlOpCode.Ldarg_0: case IlOpCode.Ldarg_1: case IlOpCode.Ldarg_2: case IlOpCode.Ldarg_3:
                    case IlOpCode.Ldarg_S: case IlOpCode.Ldarg: case IlOpCode.Ldarga_S: case IlOpCode.Ldarga:
                    case IlOpCode.Ldftn: case IlOpCode.Ldsflda:
                        stack.Add(ConstVal.Unknown); break;

                    case IlOpCode.Ldloc_0: stack.Add(locals.GetValueOrDefault(0, ConstVal.Unknown)); break;
                    case IlOpCode.Ldloc_1: stack.Add(locals.GetValueOrDefault(1, ConstVal.Unknown)); break;
                    case IlOpCode.Ldloc_2: stack.Add(locals.GetValueOrDefault(2, ConstVal.Unknown)); break;
                    case IlOpCode.Ldloc_3: stack.Add(locals.GetValueOrDefault(3, ConstVal.Unknown)); break;
                    case IlOpCode.Ldloc_S: case IlOpCode.Ldloc:
                        stack.Add(locals.GetValueOrDefault(ins.Int32Operand, ConstVal.Unknown)); break;
                    case IlOpCode.Ldloca_S: case IlOpCode.Ldloca:
                        locals.Remove(ins.Int32Operand);
                        stack.Add(ConstVal.Unknown);
                        break;

                    case IlOpCode.Stloc_0: SetLocal(locals, 0, Pop()); break;
                    case IlOpCode.Stloc_1: SetLocal(locals, 1, Pop()); break;
                    case IlOpCode.Stloc_2: SetLocal(locals, 2, Pop()); break;
                    case IlOpCode.Stloc_3: SetLocal(locals, 3, Pop()); break;
                    case IlOpCode.Stloc_S: case IlOpCode.Stloc: SetLocal(locals, ins.Int32Operand, Pop()); break;
                    case IlOpCode.Starg_S: case IlOpCode.Starg: Pop(); break;

                    case IlOpCode.Dup:
                        stack.Add(stack.Count > 0 ? stack[^1] : ConstVal.Unknown); break;
                    case IlOpCode.Pop:
                        Pop(); break;

                    case IlOpCode.Ldtoken:
                    {
                        var h = MetadataTokens.EntityHandle(ins.Token);
                        if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                        {
                            var ty = u.ResolveTypeEntity(method.Assembly, h, ctx);
                            stack.Add(ConstVal.FromType(ty));
                        }
                        else
                        {
                            stack.Add(ConstVal.Unknown);
                        }
                        break;
                    }
                    case IlOpCode.Sizeof:
                    {
                        var ty = u.ResolveTypeEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), ctx);
                        stack.Add(ConstVal.FromInt(layout.GetLayout(ty).StorageSize));
                        break;
                    }
                    case IlOpCode.Ldsfld:
                    {
                        var fld = u.ResolveFieldEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), ctx);
                        stack.Add(TryEvalConstantStaticField(fld, out var cv) ? cv : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Stsfld: Pop(); break;
                    case IlOpCode.Ldfld: case IlOpCode.Ldflda: Pop(); stack.Add(ConstVal.Unknown); break;
                    case IlOpCode.Stfld: Pop(); Pop(); break;

                    case IlOpCode.Ceq:
                    {
                        var b = Pop(); var a = Pop();
                        if (a.IsInt && b.IsInt) stack.Add(ConstVal.FromBool(a.IntValue == b.IntValue));
                        else if (a.IsType && b.IsType) stack.Add(ConstVal.FromBool(a.TypeValue!.Equals(b.TypeValue!)));
                        else if ((a.Kind == ConstKind.NonNull && b.Kind == ConstKind.Null) || (a.Kind == ConstKind.Null && b.Kind == ConstKind.NonNull))
                            stack.Add(ConstVal.FromBool(false));
                        else if (a.Kind == ConstKind.Null && b.Kind == ConstKind.Null)
                            stack.Add(ConstVal.FromBool(true));
                        else stack.Add(ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Cgt:
                    {
                        var b = Pop(); var a = Pop();
                        stack.Add(a.IsInt && b.IsInt ? ConstVal.FromBool(a.IntValue > b.IntValue) : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Cgt_Un:
                    {
                        var b = Pop(); var a = Pop();
                        if (a.IsInt && b.IsInt) stack.Add(ConstVal.FromBool((ulong)a.IntValue > (ulong)b.IntValue));
                        else if (a.Kind == ConstKind.NonNull && b.Kind == ConstKind.Null) stack.Add(ConstVal.FromBool(true));
                        else if (a.Kind == ConstKind.Null && b.Kind == ConstKind.Null) stack.Add(ConstVal.FromBool(false));
                        else stack.Add(ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Clt:
                    {
                        var b = Pop(); var a = Pop();
                        stack.Add(a.IsInt && b.IsInt ? ConstVal.FromBool(a.IntValue < b.IntValue) : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Clt_Un:
                    {
                        var b = Pop(); var a = Pop();
                        stack.Add(a.IsInt && b.IsInt ? ConstVal.FromBool((ulong)a.IntValue < (ulong)b.IntValue) : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.And:
                    {
                        var b = Pop(); var a = Pop();
                        if (a.IsInt && b.IsInt) stack.Add(ConstVal.FromInt(a.IntValue & b.IntValue));
                        else if ((a.IsInt && a.IntValue == 0) || (b.IsInt && b.IntValue == 0)) stack.Add(ConstVal.FromInt(0));
                        else stack.Add(ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Or:
                    {
                        var b = Pop(); var a = Pop();
                        stack.Add(a.IsInt && b.IsInt ? ConstVal.FromInt(a.IntValue | b.IntValue) : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Xor:
                    {
                        var b = Pop(); var a = Pop();
                        stack.Add(a.IsInt && b.IsInt ? ConstVal.FromInt(a.IntValue ^ b.IntValue) : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Add: case IlOpCode.Add_Ovf: case IlOpCode.Add_Ovf_Un:
                    case IlOpCode.Sub: case IlOpCode.Sub_Ovf: case IlOpCode.Sub_Ovf_Un:
                    case IlOpCode.Mul: case IlOpCode.Mul_Ovf: case IlOpCode.Mul_Ovf_Un:
                    case IlOpCode.Div: case IlOpCode.Div_Un: case IlOpCode.Rem: case IlOpCode.Rem_Un:
                    case IlOpCode.Shl: case IlOpCode.Shr: case IlOpCode.Shr_Un:
                        Pop(); Pop(); stack.Add(ConstVal.Unknown); break;
                    case IlOpCode.Neg: case IlOpCode.Not:
                        Pop(); stack.Add(ConstVal.Unknown); break;

                    case IlOpCode.Conv_I1: case IlOpCode.Conv_I2: case IlOpCode.Conv_I4:
                    case IlOpCode.Conv_U1: case IlOpCode.Conv_U2: case IlOpCode.Conv_U4:
                    case IlOpCode.Conv_I8: case IlOpCode.Conv_U8: case IlOpCode.Conv_I: case IlOpCode.Conv_U:
                    {
                        var v = Pop();
                        stack.Add(v.IsInt ? v : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Conv_R4: case IlOpCode.Conv_R8: case IlOpCode.Conv_R_Un:
                    case IlOpCode.Conv_Ovf_I1: case IlOpCode.Conv_Ovf_I2: case IlOpCode.Conv_Ovf_I4: case IlOpCode.Conv_Ovf_I8:
                    case IlOpCode.Conv_Ovf_U1: case IlOpCode.Conv_Ovf_U2: case IlOpCode.Conv_Ovf_U4: case IlOpCode.Conv_Ovf_U8:
                    case IlOpCode.Conv_Ovf_I: case IlOpCode.Conv_Ovf_U:
                    case IlOpCode.Conv_Ovf_I1_Un: case IlOpCode.Conv_Ovf_I2_Un: case IlOpCode.Conv_Ovf_I4_Un: case IlOpCode.Conv_Ovf_I8_Un:
                    case IlOpCode.Conv_Ovf_U1_Un: case IlOpCode.Conv_Ovf_U2_Un: case IlOpCode.Conv_Ovf_U4_Un: case IlOpCode.Conv_Ovf_U8_Un:
                    case IlOpCode.Conv_Ovf_I_Un: case IlOpCode.Conv_Ovf_U_Un:
                        Pop(); stack.Add(ConstVal.Unknown); break;

                    case IlOpCode.Call:
                    case IlOpCode.Callvirt:
                    {
                        var target = u.ResolveMethodEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), ctx);
                        var args = new ConstVal[target.ParamTypes.Length];
                        for (int a = args.Length - 1; a >= 0; a--) args[a] = Pop();
                        ConstVal? thisV = target.HasThis ? Pop() : null;

                        if (target.ReturnType.Primitive != PrimitiveKind.Void)
                        {
                            if (TryEvalZeroArgConstantCall(u, layout, gc, target, out long cv, method))
                                stack.Add(ConstVal.FromInt(cv));
                            else if (TryEvalTypeQueryCall(u, target, thisV, args, out var tv))
                                stack.Add(tv);
                            else
                                stack.Add(ConstVal.Unknown);
                        }
                        break;
                    }
                    case IlOpCode.Calli:
                    {
                        Pop();
                        var sig = u.DecodeStandaloneMethodSig(method.Assembly, (StandaloneSignatureHandle)MetadataTokens.EntityHandle(ins.Token), ctx);
                        for (int a = 0; a < sig.ParameterTypes.Length; a++) Pop();
                        if (sig.Header.IsInstance) Pop();
                        if (sig.ReturnType.Primitive != PrimitiveKind.Void) stack.Add(ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Newobj:
                    {
                        var ctor = u.ResolveMethodEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), ctx);
                        for (int a = 0; a < ctor.ParamTypes.Length; a++) Pop();
                        stack.Add(ConstVal.Unknown);
                        break;
                    }

                    case IlOpCode.Box:
                    {
                        Pop();
                        var boxTy = u.ResolveTypeEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), ctx);
                        bool nonNull = boxTy.IsValueType && !(boxTy is DefinedTypeDesc bdt && bdt.IsNullable);
                        stack.Add(nonNull ? ConstVal.NonNull : ConstVal.Unknown);
                        break;
                    }
                    case IlOpCode.Ldind_I1: case IlOpCode.Ldind_U1: case IlOpCode.Ldind_I2:
                    case IlOpCode.Ldind_U2: case IlOpCode.Ldind_I4: case IlOpCode.Ldind_U4:
                    case IlOpCode.Ldind_I8: case IlOpCode.Ldind_I: case IlOpCode.Ldind_R4:
                    case IlOpCode.Ldind_R8: case IlOpCode.Ldind_Ref: case IlOpCode.Ldobj:
                    case IlOpCode.Newarr: case IlOpCode.Ldlen: case IlOpCode.Unbox:
                    case IlOpCode.Unbox_Any: case IlOpCode.Castclass: case IlOpCode.Isinst:
                    case IlOpCode.Localloc: case IlOpCode.Ldvirtftn:
                        Pop(); stack.Add(ConstVal.Unknown); break;

                    case IlOpCode.Stind_I1: case IlOpCode.Stind_I2: case IlOpCode.Stind_I4:
                    case IlOpCode.Stind_I8: case IlOpCode.Stind_I: case IlOpCode.Stind_R4:
                    case IlOpCode.Stind_R8: case IlOpCode.Stind_Ref: case IlOpCode.Stobj: case IlOpCode.Cpobj:
                        Pop(); Pop(); break;
                    case IlOpCode.Initobj: Pop(); break;
                    case IlOpCode.Cpblk: case IlOpCode.Initblk:
                    case IlOpCode.Stelem_I1: case IlOpCode.Stelem_I2: case IlOpCode.Stelem_I4:
                    case IlOpCode.Stelem_I8: case IlOpCode.Stelem_I: case IlOpCode.Stelem_R4:
                    case IlOpCode.Stelem_R8: case IlOpCode.Stelem_Ref: case IlOpCode.Stelem:
                        Pop(); Pop(); Pop(); break;
                    case IlOpCode.Ldelema: case IlOpCode.Ldelem_I1: case IlOpCode.Ldelem_U1:
                    case IlOpCode.Ldelem_I2: case IlOpCode.Ldelem_U2: case IlOpCode.Ldelem_I4:
                    case IlOpCode.Ldelem_U4: case IlOpCode.Ldelem_I8: case IlOpCode.Ldelem_I:
                    case IlOpCode.Ldelem_R4: case IlOpCode.Ldelem_R8: case IlOpCode.Ldelem_Ref: case IlOpCode.Ldelem:
                        Pop(); Pop(); stack.Add(ConstVal.Unknown); break;

                    // --- Control Flow ---
                    case IlOpCode.Br: case IlOpCode.Br_S:
                        EnqueueBlock(ins.BranchTarget, stack, locals);
                        terminated = true;
                        break;
                    case IlOpCode.Leave: case IlOpCode.Leave_S:
                        stack.Clear();
                        EnqueueBlock(ins.BranchTarget, stack, locals);
                        terminated = true;
                        break;
                    case IlOpCode.Brfalse: case IlOpCode.Brfalse_S:
                    case IlOpCode.Brtrue: case IlOpCode.Brtrue_S:
                    {
                        var c = Pop();
                        if (c.IsKnownTruthy(out bool truthy))
                        {
                            bool take = (ins.OpCode is IlOpCode.Brtrue or IlOpCode.Brtrue_S) ? truthy : !truthy;
                            int dst = take ? ins.BranchTarget : ins.NextOffset;
                            RecordBranch(ins.Offset, dst);
                            EnqueueBlock(dst, stack, locals);
                        }
                        else
                        {
                            RecordBranch(ins.Offset, null);
                            EnqueueBlock(ins.BranchTarget, stack, locals);
                            EnqueueBlock(ins.NextOffset, stack, locals);
                        }
                        terminated = true;
                        break;
                    }
                    case IlOpCode.Beq: case IlOpCode.Beq_S: case IlOpCode.Bne_Un: case IlOpCode.Bne_Un_S:
                    case IlOpCode.Bge: case IlOpCode.Bge_S: case IlOpCode.Bgt: case IlOpCode.Bgt_S:
                    case IlOpCode.Ble: case IlOpCode.Ble_S: case IlOpCode.Blt: case IlOpCode.Blt_S:
                    case IlOpCode.Bge_Un: case IlOpCode.Bge_Un_S: case IlOpCode.Bgt_Un: case IlOpCode.Bgt_Un_S:
                    case IlOpCode.Ble_Un: case IlOpCode.Ble_Un_S: case IlOpCode.Blt_Un: case IlOpCode.Blt_Un_S:
                    {
                        var b = Pop(); var a = Pop();
                        bool? take = EvalConstBranchCmp(ins.OpCode, a, b);
                        if (take.HasValue)
                        {
                            int dst = take.Value ? ins.BranchTarget : ins.NextOffset;
                            RecordBranch(ins.Offset, dst);
                            EnqueueBlock(dst, stack, locals);
                        }
                        else
                        {
                            RecordBranch(ins.Offset, null);
                            EnqueueBlock(ins.BranchTarget, stack, locals);
                            EnqueueBlock(ins.NextOffset, stack, locals);
                        }
                        terminated = true;
                        break;
                    }
                    case IlOpCode.Switch:
                    {
                        Pop();
                        foreach (int t in ins.SwitchTargets!) EnqueueBlock(t, stack, locals);
                        EnqueueBlock(ins.NextOffset, stack, locals);
                        terminated = true;
                        break;
                    }
                    case IlOpCode.Ret:
                    case IlOpCode.Throw:
                    case IlOpCode.Rethrow:
                    case IlOpCode.Endfinally:
                    case IlOpCode.Endfilter:
                        terminated = true;
                        break;
                }

                if (terminated) break;
                idx++;
            }
        }

        return new MethodTrimInfo
        {
            ReachableOffsets = reachableOffsets,
            ForcedBranches = forcedBranches,
            ReachableExceptionRegions = reachableEh
        };
    }

    private static void SetLocal(Dictionary<int, ConstVal> locals, int slot, ConstVal val)
    {
        if (val.Kind == ConstKind.Unknown) locals.Remove(slot);
        else locals[slot] = val;
    }

    private static bool? EvalConstBranchCmp(IlOpCode op, ConstVal a, ConstVal b)
    {
        if (a.IsType && b.IsType)
        {
            return op switch
            {
                IlOpCode.Beq or IlOpCode.Beq_S => a.TypeValue!.Equals(b.TypeValue!),
                IlOpCode.Bne_Un or IlOpCode.Bne_Un_S => !a.TypeValue!.Equals(b.TypeValue!),
                _ => null
            };
        }
        if ((a.Kind == ConstKind.NonNull && b.Kind == ConstKind.Null) || (a.Kind == ConstKind.Null && b.Kind == ConstKind.NonNull))
        {
            return op switch
            {
                IlOpCode.Beq or IlOpCode.Beq_S => false,
                IlOpCode.Bne_Un or IlOpCode.Bne_Un_S => true,
                _ => null
            };
        }
        if (a.Kind == ConstKind.Null && b.Kind == ConstKind.Null)
        {
            return op switch
            {
                IlOpCode.Beq or IlOpCode.Beq_S => true,
                IlOpCode.Bne_Un or IlOpCode.Bne_Un_S => false,
                _ => null
            };
        }
        if (!a.IsInt || !b.IsInt) return null;
        long x = a.IntValue, y = b.IntValue;
        ulong ux = (ulong)x, uy = (ulong)y;
        return op switch
        {
            IlOpCode.Beq or IlOpCode.Beq_S => x == y,
            IlOpCode.Bne_Un or IlOpCode.Bne_Un_S => x != y,
            IlOpCode.Bge or IlOpCode.Bge_S => x >= y,
            IlOpCode.Bgt or IlOpCode.Bgt_S => x > y,
            IlOpCode.Ble or IlOpCode.Ble_S => x <= y,
            IlOpCode.Blt or IlOpCode.Blt_S => x < y,
            IlOpCode.Bge_Un or IlOpCode.Bge_Un_S => ux >= uy,
            IlOpCode.Bgt_Un or IlOpCode.Bgt_Un_S => ux > uy,
            IlOpCode.Ble_Un or IlOpCode.Ble_Un_S => ux <= uy,
            IlOpCode.Blt_Un or IlOpCode.Blt_Un_S => ux < uy,
            _ => null
        };
    }
}

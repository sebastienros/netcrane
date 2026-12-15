// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NetCrane.Frontend.IL;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Analysis;

/// <summary>
/// Result of intra-procedural escape analysis for a single method.
/// </summary>
public sealed class MethodEscapeInfo
{
    /// <summary>IL offsets of <c>newobj</c> sites proven non-escaping and safepoint-free across their lifetime.</summary>
    public HashSet<int> StackAllocOffsets { get; } = new();
    /// <summary>Local variable indices that exclusively hold stack-allocated objects (or null) and must NOT be placed in GC shadow root frames.</summary>
    public HashSet<int> StackOnlyLocals { get; } = new();
    /// <summary>True if at least one allocation site was approved for stack allocation.</summary>
    public bool HasStackAllocs => StackAllocOffsets.Count > 0;
}

/// <summary>
/// Intra-procedural escape analysis that identifies small fixed-size (<c>&lt;= 128 B</c>)
/// non-finalizable <c>newobj</c> allocations that never escape the method (never returned,
/// thrown, stored into heap fields/arrays/statics, address-taken, or passed to escaping calls)
/// and are never live across any GC safepoint, so they can be lowered directly onto Cranelift
/// stack slots with zero GC heap overhead and zero root-frame exposure.
/// </summary>
public static class EscapeAnalyzer
{
    public const int MaxStackAllocObjectBytes = 128;

    public static MethodEscapeInfo Analyze(
        CompilationContext ctx,
        MethodDesc method,
        IReadOnlyList<IlInstruction> insts,
        MethodTrimInfo trimInfo,
        TypeDesc[] argTypes,
        TypeDesc[] localTypes,
        GenericContext genCtx,
        bool hasExceptionRegions)
    {
        var result = new MethodEscapeInfo();
        if (hasExceptionRegions || insts.Count == 0) return result;

        var u = ctx.Universe;

        // 1. Find candidate newobj offsets (up to 62 candidates -> 1 ulong bitmask!)
        var offsetToBit = new Dictionary<int, int>();
        var bitToOffset = new List<int>();
        var bitToType = new List<TypeDesc>();

        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            if (!trimInfo.ReachableOffsets.Contains(ins.Offset)) continue;
            if (ins.OpCode != IlOpCode.Newobj) continue;

            var ctor = u.ResolveMethodEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
            var decl = ctor.DeclaringType;
            if (decl.IsValueType || decl == u.StringType || decl.IsDelegate) continue;
            if (decl is DefinedTypeDesc fdt && ctx.World.Finalizers.ContainsKey(fdt)) continue;

            var layout = ctx.Layout.GetLayout(decl);
            if (layout.ObjectSize <= 0 || layout.ObjectSize > MaxStackAllocObjectBytes) continue;

            // Constructor itself must be non-allocating (NoGc) and must not escape `this` (arg 0)!
            if (!ctx.NoGcMethods.Contains(ctor)) continue;
            if (!IsParamNonEscaping(ctx, ctor, 0)) continue;

            if (bitToOffset.Count >= 62) break;
            int bit = bitToOffset.Count;
            offsetToBit[ins.Offset] = bit;
            bitToOffset.Add(ins.Offset);
            bitToType.Add(decl);
        }

        if (bitToOffset.Count == 0) return result;

        // 2. Build basic block leaders and index map
        var offsetToIdx = new Dictionary<int, int>(insts.Count);
        for (int i = 0; i < insts.Count; i++) offsetToIdx[insts[i].Offset] = i;

        var leaders = new HashSet<int> { 0 };
        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            if (!trimInfo.ReachableOffsets.Contains(ins.Offset)) continue;
            if (ins.BranchTarget >= 0)
            {
                if (offsetToIdx.TryGetValue(ins.BranchTarget, out int ti)) leaders.Add(ti);
                if (i + 1 < insts.Count) leaders.Add(i + 1);
            }
            else if (ins.OpCode == IlOpCode.Switch && ins.SwitchTargets is not null)
            {
                foreach (int t in ins.SwitchTargets)
                    if (offsetToIdx.TryGetValue(t, out int ti)) leaders.Add(ti);
                if (i + 1 < insts.Count) leaders.Add(i + 1);
            }
            else if (ins.OpCode is IlOpCode.Ret or IlOpCode.Throw or IlOpCode.Rethrow)
            {
                if (i + 1 < insts.Count) leaders.Add(i + 1);
            }
        }

        // Bitmask convention:
        // bits 0..61 = candidate newobj allocations
        // bit 62     = NonNullOther (heap/arg/unknown non-null object)
        const ulong NonNullOtherBit = 1UL << 62;

        // Track escaped candidates and locals that ever hold non-stack objects
        ulong escapedMask = 0;
        var localMaskIn = new Dictionary<int, ulong[]>();
        var stackMaskIn = new Dictionary<int, ulong[]>();
        var localEverMask = new ulong[localTypes.Length];
        var worklist = new Queue<int>();
        var inWorklist = new HashSet<int>();

        void EnqueueState(int targetIdx, ulong[] locs, List<ulong> stk)
        {
            if (targetIdx < 0 || targetIdx >= insts.Count) return;
            if (!trimInfo.ReachableOffsets.Contains(insts[targetIdx].Offset)) return;

            bool changed = false;
            if (!localMaskIn.TryGetValue(targetIdx, out var exLocs))
            {
                localMaskIn[targetIdx] = (ulong[])locs.Clone();
                stackMaskIn[targetIdx] = stk.ToArray();
                changed = true;
            }
            else
            {
                for (int k = 0; k < locs.Length; k++)
                {
                    ulong merged = exLocs[k] | locs[k];
                    if (merged != exLocs[k]) { exLocs[k] = merged; changed = true; }
                }
                var exStk = stackMaskIn[targetIdx];
                if (exStk.Length != stk.Count)
                {
                    // Conservatively escape anything on mismatched stack merge
                    foreach (ulong m in stk) escapedMask |= m & ~NonNullOtherBit;
                    foreach (ulong m in exStk) escapedMask |= m & ~NonNullOtherBit;
                }
                else
                {
                    for (int k = 0; k < exStk.Length; k++)
                    {
                        ulong merged = exStk[k] | stk[k];
                        if (merged != exStk[k]) { exStk[k] = merged; changed = true; }
                    }
                }
            }
            if (changed && inWorklist.Add(targetIdx)) worklist.Enqueue(targetIdx);
        }

        EnqueueState(0, new ulong[localTypes.Length], new List<ulong>());

        ulong Pop(List<ulong> stk)
        {
            if (stk.Count == 0) return NonNullOtherBit;
            ulong v = stk[^1];
            stk.RemoveAt(stk.Count - 1);
            return v;
        }

        void Escape(ulong mask) => escapedMask |= (mask & ~NonNullOtherBit);

        void EscapeAllLive(ulong[] locs, List<ulong> stk)
        {
            for (int k = 0; k < locs.Length; k++) Escape(locs[k]);
            for (int k = 0; k < stk.Count; k++) Escape(stk[k]);
        }

        int steps = 0;
        const int MaxSteps = 8192;

        while (worklist.Count > 0 && steps++ < MaxSteps)
        {
            int startIdx = worklist.Dequeue();
            inWorklist.Remove(startIdx);

            var locs = (ulong[])localMaskIn[startIdx].Clone();
            var stk = new List<ulong>(stackMaskIn[startIdx]);
            TypeDesc? constrainedType = null;

            for (int i = startIdx; i < insts.Count; i++)
            {
                if (i > startIdx && leaders.Contains(i))
                {
                    EnqueueState(i, locs, stk);
                    break;
                }

                var ins = insts[i];
                if (!trimInfo.ReachableOffsets.Contains(ins.Offset)) break;

                switch (ins.OpCode)
                {
                    case IlOpCode.Nop:
                    case IlOpCode.Break:
                    case IlOpCode.Volatile:
                    case IlOpCode.Unaligned:
                    case IlOpCode.Readonly:
                    case IlOpCode.Tail:
                        break;

                    case IlOpCode.Constrained:
                        constrainedType = u.ResolveTypeEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        continue;

                    case IlOpCode.Ldnull:
                        stk.Add(0);
                        break;

                    case IlOpCode.Ldc_I4_M1: case IlOpCode.Ldc_I4_0: case IlOpCode.Ldc_I4_1: case IlOpCode.Ldc_I4_2:
                    case IlOpCode.Ldc_I4_3: case IlOpCode.Ldc_I4_4: case IlOpCode.Ldc_I4_5: case IlOpCode.Ldc_I4_6:
                    case IlOpCode.Ldc_I4_7: case IlOpCode.Ldc_I4_8: case IlOpCode.Ldc_I4_S: case IlOpCode.Ldc_I4:
                    case IlOpCode.Ldc_I8: case IlOpCode.Ldc_R4: case IlOpCode.Ldc_R8:
                    case IlOpCode.Ldstr: case IlOpCode.Ldtoken: case IlOpCode.Ldftn: case IlOpCode.Sizeof:
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Ldarg_0: case IlOpCode.Ldarg_1: case IlOpCode.Ldarg_2: case IlOpCode.Ldarg_3:
                    case IlOpCode.Ldarg_S: case IlOpCode.Ldarg: case IlOpCode.Ldarga_S: case IlOpCode.Ldarga:
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Starg_S: case IlOpCode.Starg:
                        Escape(Pop(stk));
                        break;

                    case IlOpCode.Ldloc_0: stk.Add(locs.Length > 0 ? locs[0] : NonNullOtherBit); break;
                    case IlOpCode.Ldloc_1: stk.Add(locs.Length > 1 ? locs[1] : NonNullOtherBit); break;
                    case IlOpCode.Ldloc_2: stk.Add(locs.Length > 2 ? locs[2] : NonNullOtherBit); break;
                    case IlOpCode.Ldloc_3: stk.Add(locs.Length > 3 ? locs[3] : NonNullOtherBit); break;
                    case IlOpCode.Ldloc_S: case IlOpCode.Ldloc:
                        stk.Add(ins.Int32Operand < locs.Length ? locs[ins.Int32Operand] : NonNullOtherBit);
                        break;

                    case IlOpCode.Ldloca_S: case IlOpCode.Ldloca:
                    {
                        int li = ins.Int32Operand;
                        if (li < locs.Length)
                        {
                            Escape(locs[li]);
                            localEverMask[li] |= NonNullOtherBit;
                        }
                        stk.Add(NonNullOtherBit);
                        break;
                    }

                    case IlOpCode.Stloc_0: StoreLoc(0); break;
                    case IlOpCode.Stloc_1: StoreLoc(1); break;
                    case IlOpCode.Stloc_2: StoreLoc(2); break;
                    case IlOpCode.Stloc_3: StoreLoc(3); break;
                    case IlOpCode.Stloc_S: case IlOpCode.Stloc: StoreLoc(ins.Int32Operand); break;

                    case IlOpCode.Dup:
                        stk.Add(stk.Count > 0 ? stk[^1] : NonNullOtherBit);
                        break;
                    case IlOpCode.Pop:
                        Pop(stk);
                        break;

                    case IlOpCode.Newobj:
                    {
                        var ctor = u.ResolveMethodEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        var argMasks = new ulong[ctor.ParamTypes.Length];
                        for (int a = argMasks.Length - 1; a >= 0; a--) argMasks[a] = Pop(stk);

                        if (offsetToBit.TryGetValue(ins.Offset, out int bit))
                        {
                            ulong bitMask = 1UL << bit;
                            // If the next instruction immediately overwrites local `overwrittenLoc` (e.g. `var c = new T();` in a loop),
                            // that local's old value from a previous iteration is dead and does NOT alias the new instance!
                            int overwrittenLoc = -1;
                            if (i + 1 < insts.Count && !leaders.Contains(i + 1))
                            {
                                var next = insts[i + 1];
                                overwrittenLoc = next.OpCode switch
                                {
                                    IlOpCode.Stloc_0 => 0,
                                    IlOpCode.Stloc_1 => 1,
                                    IlOpCode.Stloc_2 => 2,
                                    IlOpCode.Stloc_3 => 3,
                                    IlOpCode.Stloc_S or IlOpCode.Stloc => next.Int32Operand,
                                    _ => -1
                                };
                            }
                            bool alreadyLive = false;
                            for (int k = 0; k < locs.Length; k++)
                            {
                                if (k == overwrittenLoc) continue;
                                if ((locs[k] & bitMask) != 0) alreadyLive = true;
                            }
                            for (int k = 0; k < stk.Count; k++) if ((stk[k] & bitMask) != 0) alreadyLive = true;
                            if (alreadyLive) escapedMask |= bitMask;

                            // Check if any constructor arguments passed into this stack object are OTHER candidates
                            for (int a = 0; a < argMasks.Length; a++) Escape(argMasks[a]);

                            stk.Add(bitMask);
                        }
                        else
                        {
                            // Heap newobj is a GC safepoint (unless value type with NoGc ctor)
                            for (int a = 0; a < argMasks.Length; a++) Escape(argMasks[a]);
                            bool isSafepoint = !ctor.DeclaringType.IsValueType || !ctx.NoGcMethods.Contains(ctor);
                            if (isSafepoint) EscapeAllLive(locs, stk);
                            stk.Add(NonNullOtherBit);
                        }
                        break;
                    }

                    case IlOpCode.Newarr:
                        Pop(stk);
                        EscapeAllLive(locs, stk);
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Box:
                        Escape(Pop(stk));
                        EscapeAllLive(locs, stk);
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Ldfld:
                    {
                        // Reading a field of a candidate does NOT escape the candidate!
                        Pop(stk);
                        stk.Add(NonNullOtherBit);
                        break;
                    }
                    case IlOpCode.Ldflda:
                    {
                        // Taking interior ref to a field conservatively escapes the candidate
                        Escape(Pop(stk));
                        stk.Add(NonNullOtherBit);
                        break;
                    }
                    case IlOpCode.Stfld:
                    {
                        ulong valMask = Pop(stk);
                        ulong objMask = Pop(stk);
                        // Storing a candidate INTO any object field escapes the stored value,
                        // but storing a value INTO the candidate's own field does NOT escape objMask!
                        Escape(valMask);
                        _ = objMask;
                        break;
                    }
                    case IlOpCode.Ldsfld:
                    case IlOpCode.Ldsflda:
                    {
                        var fld = u.ResolveFieldEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        if (ins.OpCode == IlOpCode.Ldsfld && CompileTimeConstants.TryEvalConstantStaticField(fld, out _))
                        {
                            stk.Add(NonNullOtherBit);
                        }
                        else
                        {
                            if (ctx.World.StaticConstructors.TryGetValue(fld.DeclaringType, out var cctor) && !ctx.NoGcMethods.Contains(cctor))
                                EscapeAllLive(locs, stk);
                            stk.Add(NonNullOtherBit);
                        }
                        break;
                    }
                    case IlOpCode.Stsfld:
                    {
                        var fld = u.ResolveFieldEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        Escape(Pop(stk));
                        if (ctx.World.StaticConstructors.TryGetValue(fld.DeclaringType, out var cctor) && !ctx.NoGcMethods.Contains(cctor))
                            EscapeAllLive(locs, stk);
                        break;
                    }

                    case IlOpCode.Isinst:
                    case IlOpCode.Castclass:
                    {
                        // Type test/cast preserves provenance without escaping
                        ulong v = Pop(stk);
                        stk.Add(v);
                        break;
                    }

                    case IlOpCode.Call:
                    case IlOpCode.Callvirt:
                    {
                        var target = u.ResolveMethodEntity(method.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                        if (constrainedType is null &&
                            (CompileTimeConstants.TryEvalZeroArgConstantCall(u, ctx.Layout, ctx.Gc, target, out _) ||
                             CompileTimeConstants.TryEvalConstantStringCall(u, ctx.Layout, ctx.Gc, target, out _)))
                        {
                            stk.Add(NonNullOtherBit);
                            break;
                        }

                        var argMasks = new ulong[target.ParamTypes.Length];
                        for (int a = argMasks.Length - 1; a >= 0; a--) argMasks[a] = Pop(stk);
                        ulong thisMask = target.HasThis ? Pop(stk) : 0;

                        bool isVirtual = ins.OpCode == IlOpCode.Callvirt && target.IsVirtual;
                        if (constrainedType is not null)
                        {
                            if (!target.HasThis && constrainedType is DefinedTypeDesc scdt)
                            {
                                var direct = u.ResolveVirtualMethod(scdt, target);
                                if (direct is not null) target = direct;
                                isVirtual = false;
                            }
                            else if (constrainedType.IsValueType && constrainedType is DefinedTypeDesc cdt)
                            {
                                var direct = u.ResolveVirtualMethod(cdt, target);
                                if (direct is not null && direct.DeclaringType.Equals(cdt))
                                {
                                    target = direct;
                                    isVirtual = false;
                                }
                            }
                            constrainedType = null;
                        }

                        if (isVirtual && ctx.World.DispatchMap.TryGetValue(target, out var impls) &&
                            impls.Count >= 1 && impls.All(x => !x.ConcreteType.IsValueType && x.Impl.Equals(impls[0].Impl)))
                        {
                            target = impls[0].Impl;
                            isVirtual = false;
                        }

                        bool callIsSafepoint = isVirtual || !ctx.NoGcMethods.Contains(target);

                        // Check whether receiver / args escape into callee
                        if (target.HasThis)
                        {
                            if (isVirtual || !IsParamNonEscaping(ctx, target, 0))
                                Escape(thisMask);
                        }
                        int argBase = target.HasThis ? 1 : 0;
                        for (int a = 0; a < argMasks.Length; a++)
                        {
                            if (isVirtual || !IsParamNonEscaping(ctx, target, argBase + a))
                                Escape(argMasks[a]);
                        }

                        if (callIsSafepoint)
                        {
                            EscapeAllLive(locs, stk);
                        }

                        if (target.ReturnType.Primitive != PrimitiveKind.Void)
                        {
                            stk.Add(NonNullOtherBit);
                        }
                        break;
                    }

                    case IlOpCode.Calli:
                    {
                        Pop(stk); // fn ptr
                        var sig = u.DecodeStandaloneMethodSig(method.Assembly, (StandaloneSignatureHandle)MetadataTokens.EntityHandle(ins.Token), genCtx);
                        for (int a = 0; a < sig.ParameterTypes.Length; a++) Escape(Pop(stk));
                        if (sig.Header.IsInstance) Escape(Pop(stk));
                        EscapeAllLive(locs, stk);
                        if (sig.ReturnType.Primitive != PrimitiveKind.Void) stk.Add(NonNullOtherBit);
                        break;
                    }

                    case IlOpCode.Ret:
                    {
                        if (method.ReturnType.Primitive != PrimitiveKind.Void)
                            Escape(Pop(stk));
                        goto EndBlock;
                    }
                    case IlOpCode.Throw:
                    {
                        Escape(Pop(stk));
                        goto EndBlock;
                    }
                    case IlOpCode.Rethrow:
                        goto EndBlock;

                    case IlOpCode.Br:
                    case IlOpCode.Br_S:
                        if (offsetToIdx.TryGetValue(ins.BranchTarget, out int bt)) EnqueueState(bt, locs, stk);
                        goto EndBlock;

                    case IlOpCode.Brfalse:
                    case IlOpCode.Brfalse_S:
                    case IlOpCode.Brtrue:
                    case IlOpCode.Brtrue_S:
                    {
                        Pop(stk);
                        if (offsetToIdx.TryGetValue(ins.BranchTarget, out int bt1)) EnqueueState(bt1, locs, stk);
                        if (i + 1 < insts.Count) EnqueueState(i + 1, locs, stk);
                        goto EndBlock;
                    }

                    case IlOpCode.Beq: case IlOpCode.Beq_S: case IlOpCode.Bne_Un: case IlOpCode.Bne_Un_S:
                    case IlOpCode.Bge: case IlOpCode.Bge_S: case IlOpCode.Bge_Un: case IlOpCode.Bge_Un_S:
                    case IlOpCode.Bgt: case IlOpCode.Bgt_S: case IlOpCode.Bgt_Un: case IlOpCode.Bgt_Un_S:
                    case IlOpCode.Ble: case IlOpCode.Ble_S: case IlOpCode.Ble_Un: case IlOpCode.Ble_Un_S:
                    case IlOpCode.Blt: case IlOpCode.Blt_S: case IlOpCode.Blt_Un: case IlOpCode.Blt_Un_S:
                    {
                        Pop(stk); Pop(stk);
                        if (offsetToIdx.TryGetValue(ins.BranchTarget, out int bt2)) EnqueueState(bt2, locs, stk);
                        if (i + 1 < insts.Count) EnqueueState(i + 1, locs, stk);
                        goto EndBlock;
                    }

                    case IlOpCode.Switch:
                    {
                        Pop(stk);
                        if (ins.SwitchTargets is not null)
                            foreach (int t in ins.SwitchTargets)
                                if (offsetToIdx.TryGetValue(t, out int ti)) EnqueueState(ti, locs, stk);
                        if (i + 1 < insts.Count) EnqueueState(i + 1, locs, stk);
                        goto EndBlock;
                    }

                    case IlOpCode.Add: case IlOpCode.Sub: case IlOpCode.Mul: case IlOpCode.Div: case IlOpCode.Div_Un:
                    case IlOpCode.Rem: case IlOpCode.Rem_Un: case IlOpCode.And: case IlOpCode.Or: case IlOpCode.Xor:
                    case IlOpCode.Shl: case IlOpCode.Shr: case IlOpCode.Shr_Un:
                    case IlOpCode.Add_Ovf: case IlOpCode.Add_Ovf_Un: case IlOpCode.Sub_Ovf: case IlOpCode.Sub_Ovf_Un:
                    case IlOpCode.Mul_Ovf: case IlOpCode.Mul_Ovf_Un:
                    case IlOpCode.Ceq: case IlOpCode.Cgt: case IlOpCode.Cgt_Un: case IlOpCode.Clt: case IlOpCode.Clt_Un:
                        Pop(stk); Pop(stk);
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Neg: case IlOpCode.Not: case IlOpCode.Ldlen: case IlOpCode.Ldvirtftn:
                    case IlOpCode.Conv_I1: case IlOpCode.Conv_I2: case IlOpCode.Conv_I4: case IlOpCode.Conv_I8:
                    case IlOpCode.Conv_U1: case IlOpCode.Conv_U2: case IlOpCode.Conv_U4: case IlOpCode.Conv_U8:
                    case IlOpCode.Conv_I: case IlOpCode.Conv_U: case IlOpCode.Conv_R4: case IlOpCode.Conv_R8: case IlOpCode.Conv_R_Un:
                    case IlOpCode.Conv_Ovf_I1: case IlOpCode.Conv_Ovf_U1: case IlOpCode.Conv_Ovf_I2: case IlOpCode.Conv_Ovf_U2:
                    case IlOpCode.Conv_Ovf_I4: case IlOpCode.Conv_Ovf_U4: case IlOpCode.Conv_Ovf_I8: case IlOpCode.Conv_Ovf_U8:
                    case IlOpCode.Conv_Ovf_I: case IlOpCode.Conv_Ovf_U:
                    case IlOpCode.Conv_Ovf_I1_Un: case IlOpCode.Conv_Ovf_U1_Un: case IlOpCode.Conv_Ovf_I2_Un: case IlOpCode.Conv_Ovf_U2_Un:
                    case IlOpCode.Conv_Ovf_I4_Un: case IlOpCode.Conv_Ovf_U4_Un: case IlOpCode.Conv_Ovf_I8_Un: case IlOpCode.Conv_Ovf_U8_Un:
                    case IlOpCode.Conv_Ovf_I_Un: case IlOpCode.Conv_Ovf_U_Un:
                    case IlOpCode.Ldind_I1: case IlOpCode.Ldind_U1: case IlOpCode.Ldind_I2: case IlOpCode.Ldind_U2:
                    case IlOpCode.Ldind_I4: case IlOpCode.Ldind_U4: case IlOpCode.Ldind_I8: case IlOpCode.Ldind_I:
                    case IlOpCode.Ldind_R4: case IlOpCode.Ldind_R8: case IlOpCode.Ldind_Ref:
                    case IlOpCode.Ldobj: case IlOpCode.Unbox: case IlOpCode.Unbox_Any: case IlOpCode.Localloc:
                        Escape(Pop(stk));
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Ldelem_I1: case IlOpCode.Ldelem_U1: case IlOpCode.Ldelem_I2: case IlOpCode.Ldelem_U2:
                    case IlOpCode.Ldelem_I4: case IlOpCode.Ldelem_U4: case IlOpCode.Ldelem_I8: case IlOpCode.Ldelem_I:
                    case IlOpCode.Ldelem_R4: case IlOpCode.Ldelem_R8: case IlOpCode.Ldelem_Ref: case IlOpCode.Ldelem:
                    case IlOpCode.Ldelema:
                        Pop(stk); Pop(stk);
                        stk.Add(NonNullOtherBit);
                        break;

                    case IlOpCode.Stelem_I1: case IlOpCode.Stelem_I2: case IlOpCode.Stelem_I4: case IlOpCode.Stelem_I8:
                    case IlOpCode.Stelem_I: case IlOpCode.Stelem_R4: case IlOpCode.Stelem_R8:
                    case IlOpCode.Stelem_Ref: case IlOpCode.Stelem:
                        Escape(Pop(stk)); Pop(stk); Pop(stk);
                        break;

                    case IlOpCode.Stind_I1: case IlOpCode.Stind_I2: case IlOpCode.Stind_I4: case IlOpCode.Stind_I8:
                    case IlOpCode.Stind_I: case IlOpCode.Stind_R4: case IlOpCode.Stind_R8: case IlOpCode.Stind_Ref:
                    case IlOpCode.Stobj: case IlOpCode.Cpobj:
                        Escape(Pop(stk)); Escape(Pop(stk));
                        break;

                    case IlOpCode.Initobj:
                        Escape(Pop(stk));
                        break;

                    case IlOpCode.Cpblk: case IlOpCode.Initblk:
                        Pop(stk); Escape(Pop(stk)); Escape(Pop(stk));
                        break;

                    default:
                        // Conservatively bail out on unrecognized opcodes
                        return result;
                }

                constrainedType = null;
                continue;

                void StoreLoc(int li)
                {
                    ulong v = Pop(stk);
                    if (li < locs.Length)
                    {
                        locs[li] = v;
                        localEverMask[li] |= v;
                    }
                }
            }
            EndBlock:;
        }

        // If worklist didn't converge within budget, abort conservatively
        if (worklist.Count > 0) return result;

        // 3. Collect approved stack-alloc offsets!
        //    Also ensure any local that holds BOTH an approved stack-alloc AND a heap object
        //    (NonNullOtherBit) causes those candidates to escape (so a local is either 100% stack-only
        //    and NEVER rooted, or 100% heap-only and safely rooted!).
        bool refined = true;
        while (refined)
        {
            refined = false;
            for (int li = 0; li < localEverMask.Length; li++)
            {
                ulong m = localEverMask[li];
                ulong candBits = m & ~NonNullOtherBit & ~escapedMask;
                if (candBits != 0 && ((m & NonNullOtherBit) != 0 || (m & escapedMask) != 0))
                {
                    escapedMask |= candBits;
                    refined = true;
                }
            }
        }

        ulong approvedMask = 0;
        for (int b = 0; b < bitToOffset.Count; b++)
        {
            ulong bitMask = 1UL << b;
            if ((escapedMask & bitMask) == 0)
            {
                approvedMask |= bitMask;
                result.StackAllocOffsets.Add(bitToOffset[b]);
            }
        }

        if (approvedMask != 0)
        {
            for (int li = 0; li < localEverMask.Length; li++)
            {
                ulong m = localEverMask[li];
                if (m != 0 && (m & ~approvedMask) == 0)
                {
                    result.StackOnlyLocals.Add(li);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Proves whether parameter <paramref name="argIndex"/> (0 = <c>this</c> for instance methods)
    /// of <paramref name="callee"/> never escapes (never stored into fields/statics/arrays/returns/calls).
    /// Memoized per (MethodDesc, argIndex) in <see cref="CompilationContext.NonEscapingParamCache"/>.
    /// </summary>
    public static bool IsParamNonEscaping(CompilationContext ctx, MethodDesc callee, int argIndex)
    {
        var key = (callee, argIndex);
        if (ctx.NonEscapingParamCache.TryGetValue(key, out bool cached)) return cached;

        // Prevent infinite recursion on cycles
        ctx.NonEscapingParamCache[key] = false;

        bool nonEscaping = ComputeParamNonEscaping(ctx, callee, argIndex);
        ctx.NonEscapingParamCache[key] = nonEscaping;
        return nonEscaping;
    }

    private static bool ComputeParamNonEscaping(CompilationContext ctx, MethodDesc callee, int argIndex)
    {
        // Object..ctor is an empty no-op!
        if (callee.DeclaringType == ctx.Universe.ObjectType && callee.IsConstructor && callee.ParamTypes.Length == 0)
            return true;

        if (!ctx.NoGcMethods.Contains(callee)) return false;
        if (callee.Handle.IsNil || callee.IsAbstract || callee.IsInternalCall || callee.IsPInvoke || callee.IsRuntimeImpl)
            return false;
        if (ReachabilityAnalyzer.IsReplacedIntrinsic(callee)) return false;

        var u = ctx.Universe;
        var md = callee.Assembly.Reader.GetMethodDefinition(callee.Handle);
        if (md.RelativeVirtualAddress == 0) return false;
        var body = callee.Assembly.PeReader.GetMethodBody(md.RelativeVirtualAddress);
        if (body.ExceptionRegions.Length > 0) return false;

        var insts = u.GetDecodedIl(callee.Assembly, callee.Handle, md.RelativeVirtualAddress);
        if (insts.Count > 96) return false; // fast bounded scan for getters/setters/ctors/helpers

        var typeArgs = callee.DeclaringType is DefinedTypeDesc dt ? dt.TypeArgs : Array.Empty<TypeDesc>();
        var genCtx = new GenericContext(u, typeArgs, callee.MethodTypeArgs);

        // Simple abstract stack/local simulation tracking whether each slot might hold argIndex (bool)
        int numLocals = body.LocalSignature.IsNil ? 0 : u.DecodeLocalVariables(callee.Assembly, body.LocalSignature, genCtx).Length;
        var locs = new bool[numLocals];
        var stk = new List<bool>(8);

        bool PopB()
        {
            if (stk.Count == 0) return true;
            bool v = stk[^1];
            stk.RemoveAt(stk.Count - 1);
            return v;
        }

        // Single-pass linear/forward-only scan (if any backward branch exists, reject conservatively)
        for (int i = 0; i < insts.Count; i++)
        {
            var ins = insts[i];
            switch (ins.OpCode)
            {
                case IlOpCode.Nop: case IlOpCode.Volatile: case IlOpCode.Unaligned: case IlOpCode.Readonly: case IlOpCode.Tail:
                    break;
                case IlOpCode.Ldarg_0: stk.Add(argIndex == 0); break;
                case IlOpCode.Ldarg_1: stk.Add(argIndex == 1); break;
                case IlOpCode.Ldarg_2: stk.Add(argIndex == 2); break;
                case IlOpCode.Ldarg_3: stk.Add(argIndex == 3); break;
                case IlOpCode.Ldarg_S: case IlOpCode.Ldarg: stk.Add(ins.Int32Operand == argIndex); break;
                case IlOpCode.Ldarga_S: case IlOpCode.Ldarga:
                    if (ins.Int32Operand == argIndex) return false;
                    stk.Add(false);
                    break;
                case IlOpCode.Starg_S: case IlOpCode.Starg:
                    if (PopB()) return false;
                    break;

                case IlOpCode.Ldloc_0: stk.Add(locs.Length > 0 && locs[0]); break;
                case IlOpCode.Ldloc_1: stk.Add(locs.Length > 1 && locs[1]); break;
                case IlOpCode.Ldloc_2: stk.Add(locs.Length > 2 && locs[2]); break;
                case IlOpCode.Ldloc_3: stk.Add(locs.Length > 3 && locs[3]); break;
                case IlOpCode.Ldloc_S: case IlOpCode.Ldloc: stk.Add(ins.Int32Operand < locs.Length && locs[ins.Int32Operand]); break;
                case IlOpCode.Ldloca_S: case IlOpCode.Ldloca:
                    if (ins.Int32Operand < locs.Length && locs[ins.Int32Operand]) return false;
                    stk.Add(false);
                    break;

                case IlOpCode.Stloc_0: if (locs.Length > 0) locs[0] = PopB(); else PopB(); break;
                case IlOpCode.Stloc_1: if (locs.Length > 1) locs[1] = PopB(); else PopB(); break;
                case IlOpCode.Stloc_2: if (locs.Length > 2) locs[2] = PopB(); else PopB(); break;
                case IlOpCode.Stloc_3: if (locs.Length > 3) locs[3] = PopB(); else PopB(); break;
                case IlOpCode.Stloc_S: case IlOpCode.Stloc:
                {
                    bool v = PopB();
                    if (ins.Int32Operand < locs.Length) locs[ins.Int32Operand] = v;
                    break;
                }

                case IlOpCode.Ldnull:
                case IlOpCode.Ldc_I4_M1: case IlOpCode.Ldc_I4_0: case IlOpCode.Ldc_I4_1: case IlOpCode.Ldc_I4_2:
                case IlOpCode.Ldc_I4_3: case IlOpCode.Ldc_I4_4: case IlOpCode.Ldc_I4_5: case IlOpCode.Ldc_I4_6:
                case IlOpCode.Ldc_I4_7: case IlOpCode.Ldc_I4_8: case IlOpCode.Ldc_I4_S: case IlOpCode.Ldc_I4:
                case IlOpCode.Ldc_I8: case IlOpCode.Ldc_R4: case IlOpCode.Ldc_R8:
                case IlOpCode.Ldstr: case IlOpCode.Ldsfld: case IlOpCode.Sizeof:
                    stk.Add(false);
                    break;

                case IlOpCode.Dup: stk.Add(stk.Count > 0 && stk[^1]); break;
                case IlOpCode.Pop: PopB(); break;

                case IlOpCode.Ldfld:
                    PopB();
                    stk.Add(false);
                    break;
                case IlOpCode.Stfld:
                {
                    bool valHasArg = PopB();
                    PopB(); // receiver
                    if (valHasArg) return false;
                    break;
                }
                case IlOpCode.Stsfld:
                    if (PopB()) return false;
                    break;

                case IlOpCode.Call:
                case IlOpCode.Callvirt:
                {
                    var sub = u.ResolveMethodEntity(callee.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                    var subArgs = new bool[sub.ParamTypes.Length];
                    for (int a = subArgs.Length - 1; a >= 0; a--) subArgs[a] = PopB();
                    bool subThis = sub.HasThis && PopB();
                    if (sub.HasThis && subThis)
                    {
                        if (ins.OpCode == IlOpCode.Callvirt && sub.IsVirtual) return false;
                        if (!IsParamNonEscaping(ctx, sub, 0)) return false;
                    }
                    int aBase = sub.HasThis ? 1 : 0;
                    for (int a = 0; a < subArgs.Length; a++)
                    {
                        if (subArgs[a])
                        {
                            if (ins.OpCode == IlOpCode.Callvirt && sub.IsVirtual) return false;
                            if (!IsParamNonEscaping(ctx, sub, aBase + a)) return false;
                        }
                    }
                    if (sub.ReturnType.Primitive != PrimitiveKind.Void) stk.Add(false);
                    break;
                }

                case IlOpCode.Add: case IlOpCode.Sub: case IlOpCode.Mul: case IlOpCode.Div: case IlOpCode.Div_Un:
                case IlOpCode.Rem: case IlOpCode.Rem_Un: case IlOpCode.And: case IlOpCode.Or: case IlOpCode.Xor:
                case IlOpCode.Shl: case IlOpCode.Shr: case IlOpCode.Shr_Un:
                case IlOpCode.Ceq: case IlOpCode.Cgt: case IlOpCode.Cgt_Un: case IlOpCode.Clt: case IlOpCode.Clt_Un:
                    PopB(); PopB(); stk.Add(false); break;

                case IlOpCode.Neg: case IlOpCode.Not: case IlOpCode.Ldlen:
                case IlOpCode.Conv_I1: case IlOpCode.Conv_I2: case IlOpCode.Conv_I4: case IlOpCode.Conv_I8:
                case IlOpCode.Conv_U1: case IlOpCode.Conv_U2: case IlOpCode.Conv_U4: case IlOpCode.Conv_U8:
                case IlOpCode.Conv_I: case IlOpCode.Conv_U: case IlOpCode.Conv_R4: case IlOpCode.Conv_R8: case IlOpCode.Conv_R_Un:
                    PopB(); stk.Add(false); break;

                case IlOpCode.Br: case IlOpCode.Br_S:
                    if (ins.BranchTarget <= ins.Offset) return false;
                    break;
                case IlOpCode.Brfalse: case IlOpCode.Brfalse_S: case IlOpCode.Brtrue: case IlOpCode.Brtrue_S:
                    PopB();
                    if (ins.BranchTarget <= ins.Offset) return false;
                    break;
                case IlOpCode.Beq: case IlOpCode.Beq_S: case IlOpCode.Bne_Un: case IlOpCode.Bne_Un_S:
                case IlOpCode.Bge: case IlOpCode.Bge_S: case IlOpCode.Bge_Un: case IlOpCode.Bge_Un_S:
                case IlOpCode.Bgt: case IlOpCode.Bgt_S: case IlOpCode.Bgt_Un: case IlOpCode.Bgt_Un_S:
                case IlOpCode.Ble: case IlOpCode.Ble_S: case IlOpCode.Ble_Un: case IlOpCode.Ble_Un_S:
                case IlOpCode.Blt: case IlOpCode.Blt_S: case IlOpCode.Blt_Un: case IlOpCode.Blt_Un_S:
                    PopB(); PopB();
                    if (ins.BranchTarget <= ins.Offset) return false;
                    break;

                case IlOpCode.Ret:
                    if (callee.ReturnType.Primitive != PrimitiveKind.Void && PopB()) return false;
                    break;

                default:
                    return false;
            }
        }

        return true;
    }
}

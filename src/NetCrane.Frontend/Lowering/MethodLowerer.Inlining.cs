// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using NetCrane.Frontend.Analysis;
using NetCrane.Frontend.IL;
using NetCrane.Frontend.IR;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Lowering;

public sealed partial class MethodLowerer
{
    private const int MaxInlineDepth = 3;

    private enum PeepholeKind : byte
    {
        TypeCompare,
        TypeProp,
        BoxUnboxSame,
        BoxBranch,
        BoxNullCmp,
        BoxPop,
        ElideDefaultEqCmp
    }

    private readonly record struct PeepholeMatch(
        PeepholeKind Kind,
        int SkipCount,
        long IntVal = 0,
        int BranchTarget = -1,
        TypeDesc? TargetType = null);

    private readonly bool _isInlined;
    private readonly int _inlineDepth;
    private readonly HashSet<MethodDesc> _inlineStack;
    private readonly uint[]? _inlineArgVals;
    private readonly uint? _inlineSretAddr;
    private readonly NcirBlock? _inlineReturnBlock;
    private readonly uint? _inlineReturnVar;
    private readonly bool _inlineFreshNewObjThis;
    private uint? _inlineFreshThisVal;

    private readonly Dictionary<int, PeepholeMatch> _peepholes = new();
    private readonly HashSet<int> _peepholeSkippedOffsets = new();
    private readonly HashSet<int> _elidedEqCmpCallOffsets = new();

    private MethodLowerer(
        CompilationContext ctx,
        NcirFunction targetFn,
        MethodDesc callee,
        int rva,
        uint[] inlineArgVals,
        uint? inlineSretAddr,
        NcirBlock returnContinuationBlock,
        uint? returnResultVar,
        int inlineDepth,
        HashSet<MethodDesc> inlineStack,
        bool freshNewObjThis = false)
    {
        _ctx = ctx;
        _u = ctx.Universe;
        _method = callee;
        _fn = targetFn;
        _isInlined = true;
        _inlineDepth = inlineDepth;
        _inlineStack = inlineStack;
        _inlineArgVals = inlineArgVals;
        _inlineSretAddr = inlineSretAddr;
        _inlineReturnBlock = returnContinuationBlock;
        _inlineReturnVar = returnResultVar;
        _inlineFreshNewObjThis = freshNewObjThis;

        var typeArgs = callee.DeclaringType is DefinedTypeDesc dt ? dt.TypeArgs : Array.Empty<TypeDesc>();
        _genCtx = new GenericContext(_u, typeArgs, callee.MethodTypeArgs);

        var body = callee.Assembly.PeReader.GetMethodBody(rva);
        _insts = _u.GetDecodedIl(callee.Assembly, callee.Handle, rva);
        _trimInfo = ctx.World.MethodTrimInfos.GetValueOrDefault(callee);
        _ehRegions = ImmutableArray<ExceptionRegion>.Empty;

        var argList = new List<TypeDesc>();
        if (callee.HasThis)
        {
            var thisTy = callee.DeclaringType.IsValueType
                ? _u.MakeByRef(callee.DeclaringType)
                : callee.DeclaringType;
            argList.Add(thisTy);
        }
        argList.AddRange(callee.ParamTypes);
        _argTypes = argList.ToArray();

        _localTypes = body.LocalSignature.IsNil
            ? Array.Empty<TypeDesc>()
            : _u.DecodeLocalVariables(callee.Assembly, body.LocalSignature, _genCtx).ToArray();

        _paramVars = Array.Empty<uint>();
        _sretVar = null;
    }

    private void EmitInline()
    {
        BuildBasicBlocks();
        AnalyzeStackTypes();
        AnalyzeBasicBlockPeepholes();

        _hasSafepoints = false;
        ComputeSafepointsAndAllocateStorage(forceSafepointFree: true);
        CreateAllIlBlocks();

        // Check if arg 0 (fresh newobj `this`) is never modified or address-taken
        if (_inlineFreshNewObjThis && _argTypes.Length > 0 && !_argStorage[0].IsStackSlot && !_argTypes[0].IsStruct)
        {
            bool arg0Modified = false;
            foreach (var ins in _insts)
            {
                if ((ins.OpCode is IlOpCode.Starg or IlOpCode.Starg_S or IlOpCode.Ldarga or IlOpCode.Ldarga_S) &&
                    ins.Int32Operand == 0)
                {
                    arg0Modified = true;
                    break;
                }
            }
            if (!arg0Modified)
            {
                _inlineFreshThisVal = _inlineArgVals![0];
            }
        }

        // Copy-in inline argument values
        for (int i = 0; i < _argTypes.Length; i++)
        {
            var st = _argStorage[i];
            uint argVal = _inlineArgVals![i];
            if (st.Type.IsStruct)
            {
                uint dstAddr = GetStorageAddress(st);
                int sz = _ctx.Layout.GetLayout(st.Type).StorageSize;
                _fn.MemCopy(dstAddr, argVal, _fn.Icon(NcirType.Ptr, sz));
            }
            else if (st.IsStackSlot)
            {
                IntrinsicLowerer.EmitStoreTyped(_fn, st.Type, _fn.StackAddr(st.StackSlot), argVal);
            }
            else
            {
                _fn.DefVar(st.SsaVar, argVal);
            }
        }

        // Zero-initialize used locals
        for (int i = 0; i < _localTypes.Length; i++)
        {
            var st = _localStorage[i];
            if (st is null) continue;
            if (st.IsStackSlot)
            {
                int sz = st.Type.IsStruct ? TargetLayoutEngine.AlignUp(_ctx.Layout.GetLayout(st.Type).StorageSize, 8) : 8;
                EmitZeroBytes(_fn.StackAddr(st.StackSlot), sz);
            }
            else
            {
                _fn.DefVar(st.SsaVar, EmitZeroScalar(CompilationContext.ToNcirScalarType(st.Type)));
            }
        }

        // Ensure return variable is dominated even if all callee paths throw
        if (_inlineReturnVar.HasValue)
        {
            _fn.DefVar(_inlineReturnVar.Value, EmitZeroScalar(CompilationContext.ToNcirScalarType(_method.ReturnType)));
        }

        EmitTransitionToOffset(0, new List<StackItem>(), fromOffset: -1);

        foreach (int leader in _blockLeaders)
        {
            if (!_entryStackTypes.ContainsKey(leader)) continue;
            EmitIlBlock(leader);
        }

        _fn.SwitchToBlock(_inlineReturnBlock!);
    }

    private bool TryInlineCallee(
        MethodDesc callee,
        uint? thisVal,
        StackItem[] rawArgs,
        uint? sretAddr,
        out uint? returnVal,
        bool freshNewObjThis = false)
    {
        returnVal = null;
        if (!CanInlineAtCurrentDepth(callee)) return false;

        var md = callee.Assembly.Reader.GetMethodDefinition(callee.Handle);
        if (md.RelativeVirtualAddress == 0) return false;

        var argVals = new List<uint>(rawArgs.Length + (thisVal.HasValue ? 1 : 0));
        if (thisVal.HasValue) argVals.Add(thisVal.Value);
        for (int i = 0; i < rawArgs.Length; i++)
        {
            var pt = callee.ParamTypes[i];
            argVals.Add(pt.IsStruct ? rawArgs[i].Val : CoerceScalar(rawArgs[i].Val, rawArgs[i].Type, pt));
        }

        var retBlock = _fn.CreateBlock();
        uint? retVar = null;
        if (callee.ReturnType.Primitive != PrimitiveKind.Void && !callee.ReturnType.IsStruct)
        {
            retVar = _fn.DeclareVar(CompilationContext.ToNcirScalarType(callee.ReturnType));
        }

        _inlineStack.Add(callee);
        try
        {
            var child = new MethodLowerer(
                _ctx,
                _fn,
                callee,
                md.RelativeVirtualAddress,
                argVals.ToArray(),
                sretAddr,
                retBlock,
                retVar,
                _inlineDepth + 1,
                _inlineStack,
                freshNewObjThis);
            child.EmitInline();
        }
        finally
        {
            _inlineStack.Remove(callee);
        }

        if (callee.ReturnType.IsStruct)
            returnVal = sretAddr;
        else if (retVar.HasValue)
            returnVal = _fn.UseVar(retVar.Value);
        return true;
    }

    private bool CanInlineAtCurrentDepth(MethodDesc callee)
    {
        if (_inlineDepth >= MaxInlineDepth || _inlineStack.Contains(callee)) return false;
        if (_ctx.CanonicalGenerics.TryGetGroup(callee, out var cg) && (_canonGroup is not null || cg.NeedsDictionary))
            return false;
        int req = GetInlineRequiredDepth(_ctx, callee, _inlineStack);
        return req >= 0 && (_inlineDepth + 1 + req) <= MaxInlineDepth;
    }

    private static bool IsNeverReturningThrowHelper(MethodDesc target)
    {
        if (target.ReturnType.Primitive != PrimitiveKind.Void) return false;
        if (target.DeclaringType is not DefinedTypeDesc dt) return false;
        return dt.Name == "ThrowHelper" &&
               target.Name.StartsWith("Throw", StringComparison.Ordinal) &&
               !target.Name.StartsWith("ThrowIf", StringComparison.Ordinal);
    }

    private static bool IsNonNullableValueType(TypeDesc t) =>
        t.IsValueType && !(t is DefinedTypeDesc dt && dt.IsNullable);

    private static bool TryMatchTypeCompare(
        AssemblyUniverse u,
        LoadedAssembly asm,
        GenericContext genCtx,
        List<IlInstruction> insts,
        int i,
        out long result)
    {
        result = 0;
        if (i + 4 >= insts.Count) return false;
        if (insts[i].OpCode != IlOpCode.Ldtoken ||
            insts[i + 1].OpCode != IlOpCode.Call ||
            insts[i + 2].OpCode != IlOpCode.Ldtoken ||
            insts[i + 3].OpCode != IlOpCode.Call ||
            insts[i + 4].OpCode is not (IlOpCode.Call or IlOpCode.Callvirt))
            return false;

        var h1 = MetadataTokens.EntityHandle(insts[i].Token);
        var h2 = MetadataTokens.EntityHandle(insts[i + 2].Token);
        if (h1.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return false;
        if (h2.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return false;

        var m1 = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(insts[i + 1].Token), genCtx);
        var m2 = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(insts[i + 3].Token), genCtx);
        if (m1.DeclaringType != u.TypeType || m1.Name != "GetTypeFromHandle") return false;
        if (m2.DeclaringType != u.TypeType || m2.Name != "GetTypeFromHandle") return false;

        var cmp = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(insts[i + 4].Token), genCtx);
        if (cmp.DeclaringType != u.TypeType) return false;

        var t1 = u.ResolveTypeEntity(asm, h1, genCtx);
        var t2 = u.ResolveTypeEntity(asm, h2, genCtx);
        switch (cmp.Name)
        {
            case "op_Equality": result = t1.Equals(t2) ? 1 : 0; return true;
            case "op_Inequality": result = t1.Equals(t2) ? 0 : 1; return true;
            case "IsAssignableFrom": result = u.IsAssignableTo(t2, t1) ? 1 : 0; return true;
            case "IsAssignableTo": result = u.IsAssignableTo(t1, t2) ? 1 : 0; return true;
            default: return false;
        }
    }

    private static bool TryMatchTypeProp(
        AssemblyUniverse u,
        LoadedAssembly asm,
        GenericContext genCtx,
        List<IlInstruction> insts,
        int i,
        out long result)
    {
        result = 0;
        if (i + 2 >= insts.Count) return false;
        if (insts[i].OpCode != IlOpCode.Ldtoken ||
            insts[i + 1].OpCode != IlOpCode.Call ||
            insts[i + 2].OpCode is not (IlOpCode.Call or IlOpCode.Callvirt))
            return false;

        var h1 = MetadataTokens.EntityHandle(insts[i].Token);
        if (h1.Kind is not (HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)) return false;

        var m1 = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(insts[i + 1].Token), genCtx);
        if (m1.DeclaringType != u.TypeType || m1.Name != "GetTypeFromHandle") return false;

        var prop = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(insts[i + 2].Token), genCtx);
        if (prop.DeclaringType != u.TypeType || prop.ParamTypes.Length != 0) return false;

        var t = u.ResolveTypeEntity(asm, h1, genCtx);
        switch (prop.Name)
        {
            case "get_IsValueType": result = t.IsValueType ? 1 : 0; return true;
            case "get_IsEnum": result = t.IsEnum ? 1 : 0; return true;
            case "get_IsInterface": result = t.IsInterface ? 1 : 0; return true;
            case "get_IsArray": result = t is SzArrayTypeDesc or MdArrayTypeDesc ? 1 : 0; return true;
            case "get_IsSZArray": result = t is SzArrayTypeDesc ? 1 : 0; return true;
            case "get_IsByRef": result = t.IsByRef ? 1 : 0; return true;
            case "get_IsPointer": result = t.IsPointer ? 1 : 0; return true;
            case "get_IsPrimitive": result = t.Primitive is >= PrimitiveKind.Boolean and <= PrimitiveKind.UIntPtr ? 1 : 0; return true;
            default: return false;
        }
    }

    private static bool TryMatchBoxPeephole(
        AssemblyUniverse u,
        LoadedAssembly asm,
        GenericContext genCtx,
        List<IlInstruction> insts,
        int i,
        out PeepholeMatch match)
    {
        match = default;
        if (insts[i].OpCode != IlOpCode.Box || i + 1 >= insts.Count) return false;
        var boxTy = u.ResolveTypeEntity(asm, MetadataTokens.EntityHandle(insts[i].Token), genCtx);
        if (!IsNonNullableValueType(boxTy)) return false;

        var next = insts[i + 1];
        if (next.OpCode == IlOpCode.Unbox_Any)
        {
            var unboxTy = u.ResolveTypeEntity(asm, MetadataTokens.EntityHandle(next.Token), genCtx);
            if (boxTy.Equals(unboxTy))
            {
                match = new PeepholeMatch(PeepholeKind.BoxUnboxSame, SkipCount: 2, TargetType: boxTy);
                return true;
            }
        }
        else if (next.OpCode is IlOpCode.Brfalse or IlOpCode.Brfalse_S or IlOpCode.Brtrue or IlOpCode.Brtrue_S)
        {
            bool take = next.OpCode is IlOpCode.Brtrue or IlOpCode.Brtrue_S;
            int dst = take ? next.BranchTarget : next.NextOffset;
            match = new PeepholeMatch(PeepholeKind.BoxBranch, SkipCount: 2, BranchTarget: dst);
            return true;
        }
        else if (next.OpCode == IlOpCode.Pop)
        {
            match = new PeepholeMatch(PeepholeKind.BoxPop, SkipCount: 2);
            return true;
        }
        else if (next.OpCode == IlOpCode.Ldnull && i + 2 < insts.Count &&
                 insts[i + 2].OpCode is IlOpCode.Ceq or IlOpCode.Cgt_Un)
        {
            long val = insts[i + 2].OpCode == IlOpCode.Cgt_Un ? 1 : 0;
            match = new PeepholeMatch(PeepholeKind.BoxNullCmp, SkipCount: 3, IntVal: val);
            return true;
        }
        return false;
    }

    private static bool TryMatchDefaultEqCmpConsumer(
        AssemblyUniverse u,
        LoadedAssembly asm,
        GenericContext genCtx,
        List<IlInstruction> blockInsts,
        int startIdx,
        DefinedTypeDesc eqCmpType,
        out int consumerOffset)
    {
        consumerOffset = -1;
        // Stack depth above the get_Default() value (which sits at relative depth 0)
        int relDepth = 0;
        for (int j = startIdx + 1; j < blockInsts.Count; j++)
        {
            var ins = blockInsts[j];
            if (ins.OpCode == IlOpCode.Dup)
            {
                if (relDepth == 0) return false;
                relDepth++;
                continue;
            }
            if (!TryGetStackDelta(u, asm, genCtx, ins, out int pops, out int pushes, out bool isTerminator))
                return false;

            if (pops > relDepth)
            {
                // This instruction consumes our get_Default() value!
                if (pops == relDepth + 1 && ins.OpCode == IlOpCode.Callvirt)
                {
                    var callTarget = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(ins.Token), genCtx);
                    if (callTarget.HasThis && callTarget.DeclaringType.Equals(eqCmpType) &&
                        ((callTarget.Name == "Equals" && callTarget.ParamTypes.Length == 2) ||
                         (callTarget.Name == "GetHashCode" && callTarget.ParamTypes.Length == 1)))
                    {
                        consumerOffset = ins.Offset;
                        return true;
                    }
                }
                return false;
            }

            relDepth = relDepth - pops + pushes;
            if (isTerminator) return false;
        }
        return false;
    }

    private static bool TryGetStackDelta(
        AssemblyUniverse u,
        LoadedAssembly asm,
        GenericContext genCtx,
        IlInstruction ins,
        out int pops,
        out int pushes,
        out bool isTerminator)
    {
        pops = 0;
        pushes = 0;
        isTerminator = false;
        switch (ins.OpCode)
        {
            case IlOpCode.Nop: case IlOpCode.Break: case IlOpCode.Volatile:
            case IlOpCode.Unaligned: case IlOpCode.Readonly: case IlOpCode.Tail:
            case IlOpCode.Constrained: case IlOpCode.Ckfinite:
                return true;
            case IlOpCode.Ldarg_0: case IlOpCode.Ldarg_1: case IlOpCode.Ldarg_2: case IlOpCode.Ldarg_3:
            case IlOpCode.Ldarg_S: case IlOpCode.Ldarg: case IlOpCode.Ldarga_S: case IlOpCode.Ldarga:
            case IlOpCode.Ldloc_0: case IlOpCode.Ldloc_1: case IlOpCode.Ldloc_2: case IlOpCode.Ldloc_3:
            case IlOpCode.Ldloc_S: case IlOpCode.Ldloc: case IlOpCode.Ldloca_S: case IlOpCode.Ldloca:
            case IlOpCode.Ldnull: case IlOpCode.Ldstr: case IlOpCode.Ldsfld: case IlOpCode.Ldsflda:
            case IlOpCode.Ldc_I4_M1: case IlOpCode.Ldc_I4_0: case IlOpCode.Ldc_I4_1: case IlOpCode.Ldc_I4_2:
            case IlOpCode.Ldc_I4_3: case IlOpCode.Ldc_I4_4: case IlOpCode.Ldc_I4_5: case IlOpCode.Ldc_I4_6:
            case IlOpCode.Ldc_I4_7: case IlOpCode.Ldc_I4_8: case IlOpCode.Ldc_I4_S: case IlOpCode.Ldc_I4:
            case IlOpCode.Ldc_I8: case IlOpCode.Ldc_R4: case IlOpCode.Ldc_R8:
            case IlOpCode.Ldtoken: case IlOpCode.Sizeof: case IlOpCode.Ldftn:
                pushes = 1; return true;
            case IlOpCode.Pop: case IlOpCode.Starg_S: case IlOpCode.Starg:
            case IlOpCode.Stloc_0: case IlOpCode.Stloc_1: case IlOpCode.Stloc_2: case IlOpCode.Stloc_3:
            case IlOpCode.Stloc_S: case IlOpCode.Stloc: case IlOpCode.Stsfld: case IlOpCode.Initobj:
                pops = 1; return true;
            case IlOpCode.Ldfld: case IlOpCode.Ldflda: case IlOpCode.Ldlen:
            case IlOpCode.Ldind_I1: case IlOpCode.Ldind_U1: case IlOpCode.Ldind_I2: case IlOpCode.Ldind_U2:
            case IlOpCode.Ldind_I4: case IlOpCode.Ldind_U4: case IlOpCode.Ldind_I8: case IlOpCode.Ldind_I:
            case IlOpCode.Ldind_R4: case IlOpCode.Ldind_R8: case IlOpCode.Ldind_Ref: case IlOpCode.Ldobj:
            case IlOpCode.Conv_I1: case IlOpCode.Conv_I2: case IlOpCode.Conv_I4: case IlOpCode.Conv_I8:
            case IlOpCode.Conv_U1: case IlOpCode.Conv_U2: case IlOpCode.Conv_U4: case IlOpCode.Conv_U8:
            case IlOpCode.Conv_I: case IlOpCode.Conv_U: case IlOpCode.Conv_R4: case IlOpCode.Conv_R8: case IlOpCode.Conv_R_Un:
            case IlOpCode.Neg: case IlOpCode.Not: case IlOpCode.Box: case IlOpCode.Unbox:
            case IlOpCode.Unbox_Any: case IlOpCode.Castclass: case IlOpCode.Isinst: case IlOpCode.Newarr:
                pops = 1; pushes = 1; return true;
            case IlOpCode.Ldelema: case IlOpCode.Ldelem_I1: case IlOpCode.Ldelem_U1:
            case IlOpCode.Ldelem_I2: case IlOpCode.Ldelem_U2: case IlOpCode.Ldelem_I4: case IlOpCode.Ldelem_U4:
            case IlOpCode.Ldelem_I8: case IlOpCode.Ldelem_I: case IlOpCode.Ldelem_R4: case IlOpCode.Ldelem_R8:
            case IlOpCode.Ldelem_Ref: case IlOpCode.Ldelem:
            case IlOpCode.Add: case IlOpCode.Sub: case IlOpCode.Mul: case IlOpCode.Div: case IlOpCode.Div_Un:
            case IlOpCode.Rem: case IlOpCode.Rem_Un: case IlOpCode.And: case IlOpCode.Or: case IlOpCode.Xor:
            case IlOpCode.Shl: case IlOpCode.Shr: case IlOpCode.Shr_Un:
            case IlOpCode.Ceq: case IlOpCode.Cgt: case IlOpCode.Cgt_Un: case IlOpCode.Clt: case IlOpCode.Clt_Un:
                pops = 2; pushes = 1; return true;
            case IlOpCode.Stfld: case IlOpCode.Stind_I1: case IlOpCode.Stind_I2: case IlOpCode.Stind_I4:
            case IlOpCode.Stind_I8: case IlOpCode.Stind_I: case IlOpCode.Stind_R4: case IlOpCode.Stind_R8:
            case IlOpCode.Stind_Ref: case IlOpCode.Stobj: case IlOpCode.Cpobj:
                pops = 2; return true;
            case IlOpCode.Stelem_I1: case IlOpCode.Stelem_I2: case IlOpCode.Stelem_I4: case IlOpCode.Stelem_I8:
            case IlOpCode.Stelem_I: case IlOpCode.Stelem_R4: case IlOpCode.Stelem_R8: case IlOpCode.Stelem_Ref:
            case IlOpCode.Stelem: case IlOpCode.Cpblk: case IlOpCode.Initblk:
                pops = 3; return true;
            case IlOpCode.Call:
            case IlOpCode.Callvirt:
            {
                var m = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(ins.Token), genCtx);
                pops = m.ParamTypes.Length + (m.HasThis ? 1 : 0);
                pushes = m.ReturnType.Primitive == PrimitiveKind.Void ? 0 : 1;
                return true;
            }
            case IlOpCode.Newobj:
            {
                var ctor = u.ResolveMethodEntity(asm, MetadataTokens.EntityHandle(ins.Token), genCtx);
                pops = ctor.ParamTypes.Length;
                pushes = 1;
                return true;
            }
            case IlOpCode.Br: case IlOpCode.Br_S: case IlOpCode.Leave: case IlOpCode.Leave_S:
            case IlOpCode.Ret: case IlOpCode.Throw: case IlOpCode.Rethrow: case IlOpCode.Endfinally:
                isTerminator = true; return false;
            default:
                return false;
        }
    }

    private void AnalyzeBasicBlockPeepholes()
    {
        foreach (int leader in _blockLeaders)
        {
            if (!_entryStackTypes.ContainsKey(leader)) continue;
            var insts = _blockInsts[leader];
            for (int i = 0; i < insts.Count; i++)
            {
                var ins = insts[i];
                if (TryMatchTypeCompare(_u, _method.Assembly, _genCtx, insts, i, out long cmpVal))
                {
                    _peepholes[ins.Offset] = new PeepholeMatch(PeepholeKind.TypeCompare, SkipCount: 5, IntVal: cmpVal);
                    for (int k = 1; k < 5; k++) _peepholeSkippedOffsets.Add(insts[i + k].Offset);
                    i += 4;
                    continue;
                }
                if (TryMatchTypeProp(_u, _method.Assembly, _genCtx, insts, i, out long propVal))
                {
                    _peepholes[ins.Offset] = new PeepholeMatch(PeepholeKind.TypeProp, SkipCount: 3, IntVal: propVal);
                    for (int k = 1; k < 3; k++) _peepholeSkippedOffsets.Add(insts[i + k].Offset);
                    i += 2;
                    continue;
                }
                if (TryMatchBoxPeephole(_u, _method.Assembly, _genCtx, insts, i, out var boxMatch))
                {
                    _peepholes[ins.Offset] = boxMatch;
                    for (int k = 1; k < boxMatch.SkipCount; k++) _peepholeSkippedOffsets.Add(insts[i + k].Offset);
                    i += boxMatch.SkipCount - 1;
                    continue;
                }
                if (ins.OpCode == IlOpCode.Call)
                {
                    var target = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    if (!target.HasThis && target.Name == "get_Default" && target.ParamTypes.Length == 0 &&
                        target.DeclaringType is DefinedTypeDesc eqDt &&
                        eqDt.BaseFullName == "System.Collections.Generic.EqualityComparer`1" &&
                        eqDt.TypeArgs.Length == 1 && InlineIntrinsics.IsFastIntegerPrimitive(eqDt.TypeArgs[0]))
                    {
                        if (TryMatchDefaultEqCmpConsumer(_u, _method.Assembly, _genCtx, insts, i, eqDt, out int consumerOff))
                        {
                            _peepholes[ins.Offset] = new PeepholeMatch(PeepholeKind.ElideDefaultEqCmp, SkipCount: 1, TargetType: eqDt);
                            _elidedEqCmpCallOffsets.Add(consumerOff);
                        }
                    }
                }
            }
        }
    }

    private void ComputeSafepointsAndAllocateStorage(bool forceSafepointFree)
    {
        var addrTakenArgs = new HashSet<int>();
        var addrTakenLocals = new HashSet<int>();
        var usedLocals = new HashSet<int>();
        bool hasSafepoints = !forceSafepointFree && (_ehRegions.Length > 0 || _ctx.World.IsMultithreaded);

        foreach (int leader in _blockLeaders)
        {
            if (!_entryStackTypes.ContainsKey(leader)) continue;
            var insts = _blockInsts[leader];
            TypeDesc? constrainedType = null;

            for (int i = 0; i < insts.Count; i++)
            {
                var ins = insts[i];
                if (_peepholes.TryGetValue(ins.Offset, out var ph))
                {
                    constrainedType = null;
                    i += ph.SkipCount - 1;
                    continue;
                }
                if (ins.OpCode == IlOpCode.Constrained)
                {
                    constrainedType = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    continue;
                }
                if (ins.OpCode is IlOpCode.Volatile or IlOpCode.Unaligned or IlOpCode.Readonly or IlOpCode.Tail)
                {
                    continue;
                }

                switch (ins.OpCode)
                {
                    case IlOpCode.Ldarga: case IlOpCode.Ldarga_S:
                        addrTakenArgs.Add(ins.Int32Operand); break;
                    case IlOpCode.Ldloca: case IlOpCode.Ldloca_S:
                        addrTakenLocals.Add(ins.Int32Operand); usedLocals.Add(ins.Int32Operand); break;
                    case IlOpCode.Ldloc_0: case IlOpCode.Stloc_0: usedLocals.Add(0); break;
                    case IlOpCode.Ldloc_1: case IlOpCode.Stloc_1: usedLocals.Add(1); break;
                    case IlOpCode.Ldloc_2: case IlOpCode.Stloc_2: usedLocals.Add(2); break;
                    case IlOpCode.Ldloc_3: case IlOpCode.Stloc_3: usedLocals.Add(3); break;
                    case IlOpCode.Ldloc_S: case IlOpCode.Ldloc:
                    case IlOpCode.Stloc_S: case IlOpCode.Stloc:
                        usedLocals.Add(ins.Int32Operand); break;

                    case IlOpCode.Call:
                    case IlOpCode.Callvirt:
                    {
                        if (!forceSafepointFree && !hasSafepoints)
                        {
                            if (_elidedEqCmpCallOffsets.Contains(ins.Offset))
                            {
                                constrainedType = null;
                                break;
                            }
                            if (IsCallSafepoint(ins, constrainedType))
                                hasSafepoints = true;
                        }
                        constrainedType = null;
                        break;
                    }
                    case IlOpCode.Newobj:
                    {
                        if (!forceSafepointFree && !hasSafepoints)
                        {
                            bool stackAllocObj = _escapeInfo is not null && _escapeInfo.StackAllocOffsets.Contains(ins.Offset);
                            if (!stackAllocObj)
                            {
                                var ctor = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                                bool inlineVtCtor = ctor.DeclaringType.IsValueType &&
                                    (InlineIntrinsics.CanInlineDirect(_ctx, ctor) || CanInlineAtCurrentDepth(ctor) ||
                                     (_ehRegions.Length == 0 && _ctx.NoGcMethods.Contains(ctor)));
                                if (!inlineVtCtor) hasSafepoints = true;
                            }
                        }
                        constrainedType = null;
                        break;
                    }
                    case IlOpCode.Ldsfld:
                    case IlOpCode.Stsfld:
                    case IlOpCode.Ldsflda:
                    {
                        if (!forceSafepointFree && !hasSafepoints)
                        {
                            var f = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                            if (!(ins.OpCode == IlOpCode.Ldsfld && CompileTimeConstants.TryEvalConstantStaticField(f, out _)) &&
                                _ctx.World.StaticConstructors.TryGetValue(f.DeclaringType, out var cctor))
                            {
                                if (!(_ehRegions.Length == 0 && _ctx.NoGcMethods.Contains(cctor)))
                                    hasSafepoints = true;
                            }
                        }
                        constrainedType = null;
                        break;
                    }
                    case IlOpCode.Throw:
                    case IlOpCode.Rethrow:
                        if (!forceSafepointFree && _ehRegions.Length > 0) hasSafepoints = true;
                        constrainedType = null;
                        break;
                    case IlOpCode.Calli:
                    case IlOpCode.Newarr:
                    case IlOpCode.Box:
                    case IlOpCode.Localloc:
                        if (!forceSafepointFree) hasSafepoints = true;
                        constrainedType = null;
                        break;
                    default:
                        constrainedType = null;
                        break;
                }
            }
        }

        _hasSafepoints = !forceSafepointFree && hasSafepoints;

        _argStorage = new VarStorage[_argTypes.Length];
        for (int i = 0; i < _argTypes.Length; i++)
        {
            uint paramVar = _isInlined ? 0 : _paramVars[i];
            _argStorage[i] = AllocateStorage(_argTypes[i], isArg: !_isInlined, argParamVar: paramVar, addrTaken: addrTakenArgs.Contains(i));
        }

        _localStorage = new VarStorage?[_localTypes.Length];
        for (int i = 0; i < _localTypes.Length; i++)
        {
            if (usedLocals.Contains(i))
            {
                bool stackOnly = _escapeInfo is not null && _escapeInfo.StackOnlyLocals.Contains(i);
                _localStorage[i] = AllocateStorage(_localTypes[i], isArg: false, argParamVar: 0, addrTaken: addrTakenLocals.Contains(i), forceNoRoot: stackOnly);
            }
        }

        PreallocateTempStructBuffers();
    }

    private bool IsCallSafepoint(IlInstruction ins, TypeDesc? constrainedType)
    {
        var target = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
        if (constrainedType is null &&
            (CompileTimeConstants.TryEvalZeroArgConstantCall(_u, _ctx.Layout, _ctx.Gc, target, out _) ||
             CompileTimeConstants.TryEvalConstantStringCall(_u, _ctx.Layout, _ctx.Gc, target, out _)))
            return false;

        bool isVirtual = ins.OpCode == IlOpCode.Callvirt && target.IsVirtual;
        if (constrainedType is not null)
        {
            if (!target.HasThis)
            {
                if (constrainedType is DefinedTypeDesc scdt)
                {
                    var direct = _u.ResolveVirtualMethod(scdt, target);
                    if (direct is not null) target = direct;
                }
                isVirtual = false;
            }
            else if (constrainedType.IsValueType && constrainedType is DefinedTypeDesc cdt)
            {
                var direct = _u.ResolveVirtualMethod(cdt, target);
                if (direct is not null && direct.DeclaringType.Equals(cdt))
                {
                    target = direct;
                    isVirtual = false;
                }
                else
                {
                    // Boxes value type -> safepoint!
                    return true;
                }
            }
        }

        if (isVirtual)
        {
            if (_ctx.World.DispatchMap.TryGetValue(target, out var impls))
            {
                if (impls.Count == 1 && !impls[0].ConcreteType.IsValueType)
                {
                    target = impls[0].Impl;
                    isVirtual = false;
                }
                else if (_ehRegions.Length == 0 && impls.Count > 0 &&
                         impls.All(x => !x.ConcreteType.IsValueType && _ctx.NoGcMethods.Contains(x.Impl)))
                {
                    return false;
                }
                else if (_ehRegions.Length == 0 && impls.Count == 0)
                {
                    return false;
                }
                else
                {
                    return true;
                }
            }
            else
            {
                return _ehRegions.Length > 0;
            }
        }

        if (InlineIntrinsics.CanInlineDirect(_ctx, target)) return false;
        if (_ehRegions.Length == 0 && IsNeverReturningThrowHelper(target)) return false;

        // Static call with a .cctor guard can run arbitrary code unless the .cctor is also NoGc
        if (!target.HasThis && target.DeclaringType is DefinedTypeDesc tdt &&
            _ctx.World.StaticConstructors.TryGetValue(tdt, out var cctor))
        {
            if (!(_ehRegions.Length == 0 && _ctx.NoGcMethods.Contains(cctor)))
                return true;
        }

        if (_ehRegions.Length == 0 && _ctx.NoGcMethods.Contains(target)) return false;
        if (CanInlineAtCurrentDepth(target)) return false;
        return true;
    }

    private static int GetInlineRequiredDepth(CompilationContext ctx, MethodDesc callee, HashSet<MethodDesc> activeStack)
    {
        if (ctx.InlineDepthCache.TryGetValue(callee, out int cached))
            return cached;

        if (activeStack.Contains(callee))
            return -1; // recursive cycle (do not cache)

        int result = ComputeInlineRequiredDepth(ctx, callee, activeStack, out bool hitCycle);
        if (!hitCycle)
            ctx.InlineDepthCache[callee] = result;
        return result;
    }

    private static int ComputeInlineRequiredDepth(
        CompilationContext ctx,
        MethodDesc callee,
        HashSet<MethodDesc> activeStack,
        out bool hitCycle)
    {
        hitCycle = false;
        if (callee.IsSyntheticArrayMethod || callee.Handle.IsNil || callee.IsAbstract ||
            callee.IsInternalCall || callee.IsPInvoke || callee.IsRuntimeImpl ||
            (callee.ImplAttributes & MethodImplAttributes.NoInlining) != 0 ||
            ReachabilityAnalyzer.IsReplacedIntrinsic(callee))
            return -1;

        if (!callee.HasThis && callee.DeclaringType is DefinedTypeDesc tdt &&
            ctx.World.StaticConstructors.ContainsKey(tdt))
            return -1;

        var u = ctx.Universe;
        var md = callee.Assembly.Reader.GetMethodDefinition(callee.Handle);
        if (md.RelativeVirtualAddress == 0) return -1;

        if (!ctx.World.MethodTrimInfos.TryGetValue(callee, out var trimInfo))
            return -1;
        if (trimInfo.ReachableExceptionRegions.Count > 0)
            return -1;

        var insts = u.GetDecodedIl(callee.Assembly, callee.Handle, md.RelativeVirtualAddress);
        if (insts.Count == 0) return -1;

        var typeArgs = callee.DeclaringType is DefinedTypeDesc dt ? dt.TypeArgs : Array.Empty<TypeDesc>();
        var genCtx = new GenericContext(u, typeArgs, callee.MethodTypeArgs);

        bool aggressive = (callee.ImplAttributes & MethodImplAttributes.AggressiveInlining) != 0 ||
                          callee.IsConstructor ||
                          callee.Name is "LessThan" or "GreaterThan" or "SwapIfGreater" or "Swap" or "GetBucket" or "FastMod";
        int maxEffectiveInsts = aggressive ? 70 : 28;

        // Partition into basic blocks to ensure peepholes never cross block boundaries
        var leaders = new HashSet<int> { insts[0].Offset };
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
                return -1; // don't inline switch-heavy methods
            }
            else if (ins.OpCode is IlOpCode.Ret or IlOpCode.Throw or IlOpCode.Rethrow or IlOpCode.Endfinally or IlOpCode.Endfilter)
            {
                if (i + 1 < insts.Count) leaders.Add(insts[i + 1].Offset);
            }
        }

        // Build per-block lists for reachable blocks
        var blocks = new List<List<IlInstruction>>();
        var cur = new List<IlInstruction>();
        foreach (var ins in insts)
        {
            if (leaders.Contains(ins.Offset) && cur.Count > 0)
            {
                if (trimInfo.ReachableOffsets.Contains(cur[0].Offset)) blocks.Add(cur);
                cur = new List<IlInstruction>();
            }
            cur.Add(ins);
        }
        if (cur.Count > 0 && trimInfo.ReachableOffsets.Contains(cur[0].Offset)) blocks.Add(cur);

        int effectiveInsts = 0;
        int maxSubDepth = 0;
        var elidedCalls = new HashSet<int>();

        activeStack.Add(callee);
        try
        {
            foreach (var blk in blocks)
            {
                TypeDesc? constrainedType = null;
                for (int i = 0; i < blk.Count; i++)
                {
                    var ins = blk[i];
                    if (!trimInfo.ReachableOffsets.Contains(ins.Offset)) continue;

                    if (TryMatchTypeCompare(u, callee.Assembly, genCtx, blk, i, out _))
                    {
                        constrainedType = null;
                        i += 4;
                        continue;
                    }
                    if (TryMatchTypeProp(u, callee.Assembly, genCtx, blk, i, out _))
                    {
                        constrainedType = null;
                        i += 2;
                        continue;
                    }
                    if (TryMatchBoxPeephole(u, callee.Assembly, genCtx, blk, i, out var boxPh))
                    {
                        constrainedType = null;
                        i += boxPh.SkipCount - 1;
                        continue;
                    }

                    effectiveInsts++;
                    if (effectiveInsts > maxEffectiveInsts) return -1;

                    switch (ins.OpCode)
                    {
                        case IlOpCode.Constrained:
                            constrainedType = u.ResolveTypeEntity(callee.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                            continue;
                        case IlOpCode.Volatile: case IlOpCode.Unaligned: case IlOpCode.Readonly: case IlOpCode.Tail:
                            continue;

                        case IlOpCode.Call:
                        case IlOpCode.Callvirt:
                        {
                            if (elidedCalls.Contains(ins.Offset))
                            {
                                constrainedType = null;
                                break;
                            }
                            var target = u.ResolveMethodEntity(callee.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                            if (ins.OpCode == IlOpCode.Call && !target.HasThis && target.Name == "get_Default" &&
                                target.ParamTypes.Length == 0 && target.DeclaringType is DefinedTypeDesc eqDt &&
                                eqDt.BaseFullName == "System.Collections.Generic.EqualityComparer`1" &&
                                eqDt.TypeArgs.Length == 1 && InlineIntrinsics.IsFastIntegerPrimitive(eqDt.TypeArgs[0]) &&
                                TryMatchDefaultEqCmpConsumer(u, callee.Assembly, genCtx, blk, i, eqDt, out int cOff))
                            {
                                elidedCalls.Add(cOff);
                                constrainedType = null;
                                break;
                            }
                            if (constrainedType is null &&
                                (CompileTimeConstants.TryEvalZeroArgConstantCall(u, ctx.Layout, ctx.Gc, target, out _) ||
                                 CompileTimeConstants.TryEvalConstantStringCall(u, ctx.Layout, ctx.Gc, target, out _)))
                            {
                                break;
                            }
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
                                    else return -1;
                                }
                                constrainedType = null;
                            }
                            if (isVirtual)
                            {
                                if (ctx.World.DispatchMap.TryGetValue(target, out var impls) && impls.Count >= 1 &&
                                    impls.All(x => !x.ConcreteType.IsValueType && x.Impl.Equals(impls[0].Impl)))
                                {
                                    target = impls[0].Impl;
                                }
                                else return -1;
                            }
                            if (InlineIntrinsics.CanInlineDirect(ctx, target)) break;
                            if (IsNeverReturningThrowHelper(target)) break;

                            if (activeStack.Contains(target))
                            {
                                hitCycle = true;
                                return -1;
                            }
                            int sub = GetInlineRequiredDepth(ctx, target, activeStack);
                            if (sub < 0 || sub + 1 >= MaxInlineDepth) return -1;
                            if (sub + 1 > maxSubDepth) maxSubDepth = sub + 1;
                            break;
                        }
                        case IlOpCode.Newobj:
                        {
                            var ctor = u.ResolveMethodEntity(callee.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                            if (!ctor.DeclaringType.IsValueType) return -1;
                            if (InlineIntrinsics.CanInlineDirect(ctx, ctor)) break;
                            if (activeStack.Contains(ctor))
                            {
                                hitCycle = true;
                                return -1;
                            }
                            int sub = GetInlineRequiredDepth(ctx, ctor, activeStack);
                            if (sub < 0 || sub + 1 >= MaxInlineDepth) return -1;
                            if (sub + 1 > maxSubDepth) maxSubDepth = sub + 1;
                            break;
                        }
                        case IlOpCode.Ldsfld:
                        case IlOpCode.Stsfld:
                        case IlOpCode.Ldsflda:
                        {
                            var f = u.ResolveFieldEntity(callee.Assembly, MetadataTokens.EntityHandle(ins.Token), genCtx);
                            if (!(ins.OpCode == IlOpCode.Ldsfld && CompileTimeConstants.TryEvalConstantStaticField(f, out _)) &&
                                ctx.World.StaticConstructors.ContainsKey(f.DeclaringType))
                                return -1;
                            constrainedType = null;
                            break;
                        }
                        case IlOpCode.Calli:
                        case IlOpCode.Newarr:
                        case IlOpCode.Box:
                        case IlOpCode.Throw:
                        case IlOpCode.Rethrow:
                        case IlOpCode.Localloc:
                            return -1;
                        default:
                            constrainedType = null;
                            break;
                    }
                }
            }
        }
        finally
        {
            activeStack.Remove(callee);
        }

        return maxSubDepth;
    }
}

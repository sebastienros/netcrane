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

/// <summary>
/// Lowers a concrete ECMA-335 MethodDesc from CIL bytecode directly to NetCrane IR (for Cranelift),
/// emitting exact NetWasm GC shadow root frames, mapped value frames, generational write barriers,
/// and native setjmp/longjmp exception unwinding.
/// </summary>
public sealed partial class MethodLowerer
{
    private readonly CompilationContext _ctx;
    private readonly AssemblyUniverse _u;
    private readonly MethodDesc _method;
    private readonly GenericContext _genCtx;
    private readonly NcirFunction _fn;

    private readonly TypeDesc[] _argTypes; // includes `this` at index 0 if HasThis
    private readonly TypeDesc[] _localTypes;
    private readonly uint[] _paramVars;
    private readonly uint? _sretVar;

    private readonly List<IlInstruction> _insts;
    private readonly ImmutableArray<ExceptionRegion> _ehRegions;
    private readonly MethodTrimInfo? _trimInfo;

    // Storage for args & locals
    private VarStorage[] _argStorage = null!;
    private VarStorage?[] _localStorage = null!;

    // GC shadow root frame & mapped value frame
    private bool _hasSafepoints;
    private int _rootSlotCount;
    private int _tempRootBase;
    private uint? _rootFrameVar;
    private readonly List<(uint SsaVar, int RootSlot)> _ssaRootVars = new();

    private int _mappedVfBytes;
    private readonly List<int> _mappedVfRefWords = new();
    private uint? _mappedVfVar;

    // Per-instruction temp struct buffers (allocated once at prologue)
    private readonly Dictionary<int, StructBuf> _tempStructBufs = new();

    // Wave 3: Escape analysis stack allocations, fresh-young write-barrier tracking, and pay-for-play stack traces
    private MethodEscapeInfo? _escapeInfo;
    private readonly Dictionary<int, uint> _stackAllocSlots = new();
    private readonly HashSet<int> _freshYoungLocals = new();
    private int _stackTraceMethodId;

    // Wave 5: Canonical shared generics (__Canon)
    private readonly CanonicalMethodGroup? _canonGroup;
    private readonly uint? _canonDictParamVar;

    // Exception handling groups
    private readonly List<TryGroup> _tryGroups = new();
    private readonly Dictionary<int, List<TryGroup>> _tryEntriesByOffset = new();
    private readonly Dictionary<int, TryGroup> _finallyByHandlerOffset = new();
    private readonly Dictionary<int, ExceptionRegion> _catchByHandlerOffset = new();
    private readonly Dictionary<int, NcirBlock> _filterRejectBlocks = new();

    // Basic blocks & stack merging
    private readonly SortedSet<int> _blockLeaders = new();
    private readonly Dictionary<int, NcirBlock> _ilOffsetToBlock = new();
    private readonly Dictionary<int, List<TypeDesc>> _entryStackTypes = new();
    private readonly Dictionary<int, List<uint>> _entryStackVars = new();
    private readonly Dictionary<int, List<IlInstruction>> _blockInsts = new();
    private int _maxObservedStackDepth;
    private int _maxTempRootSlots;

    private sealed record StructBuf(bool InMappedVf, int VfOffset, uint StackSlot, int Size, bool HasRefs);

    private sealed class VarStorage
    {
        public required TypeDesc Type { get; init; }
        public bool IsRootSlot { get; init; }
        public int RootSlotIndex { get; init; }
        public bool IsStackSlot { get; init; }
        public uint StackSlot { get; init; }
        public bool IsMappedVf { get; init; }
        public int VfOffset { get; init; }
        public uint SsaVar { get; init; }
    }

    private sealed class TryGroup
    {
        public required int Id { get; init; }
        public required int TryOffset { get; init; }
        public required int TryEnd { get; init; }
        public required List<ExceptionRegion> Clauses { get; init; }
        public uint EhNodeSlot { get; set; }
        public NcirBlock BodyEntryBlock { get; set; } = null!;
        public NcirBlock DispatchBlock { get; set; } = null!;
        public bool HasFinally => Clauses.Any(c => c.Kind == ExceptionRegionKind.Finally);
        public bool HasFinallyOrFault => Clauses.Any(c => c.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault);
        public ExceptionRegion? FinallyClause => Clauses.FirstOrDefault(c => c.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault);
        // For finally resumption: 0 = normal leave, 1 = exceptional unwind
        public uint FinallyModeVar { get; set; }
        public uint FinallyTargetVar { get; set; }
        public List<int> FinallyLeaveTargets { get; } = new();
    }

    [Flags]
    private enum ValueHints : byte
    {
        None = 0,
        KnownNull = 1,
        ImmortalStatic = 2,
        FreshYoung = 4,
        StackAllocated = 8
    }

    private readonly record struct StackItem(uint Val, TypeDesc Type, long? ConstInt = null, ValueHints Hints = ValueHints.None);

    public static void LowerMethod(CompilationContext ctx, MethodDesc method)
    {
        if (ctx.CanonicalGenerics.IsSkippedDuplicate(method)) return;
        if (IntrinsicLowerer.TryEmitSpecialMethod(ctx, method)) return;
        if (method.Handle.IsNil || method.IsAbstract) return;

        var md = method.Assembly.Reader.GetMethodDefinition(method.Handle);
        if (md.RelativeVirtualAddress == 0)
        {
            // Empty stub for methods without body
            var (ps, rets) = ctx.GetManagedSignature(method);
            var stub = new NcirFunction { Name = ctx.GetMethodSymbol(method) };
            foreach (var p in ps) { stub.Params.Add(p); stub.DeclareVar(p); }
            foreach (var r in rets) stub.Returns.Add(r);
            stub.SwitchToBlock(stub.CreateBlock());
            stub.Call(ctx.GetColdThrowHelper("System.PlatformNotSupportedException"), false);
            stub.Trap(30);
            ctx.Module.Functions.Add(stub);
            return;
        }

        var lowerer = new MethodLowerer(ctx, method, md.RelativeVirtualAddress);
        lowerer.Emit();
    }

    private bool IsReachable(int ilOffset) => _trimInfo is null || _trimInfo.ReachableOffsets.Contains(ilOffset);

    private MethodLowerer(CompilationContext ctx, MethodDesc method, int rva)
    {
        _ctx = ctx;
        _u = ctx.Universe;
        _method = method;
        _isInlined = false;
        _inlineDepth = 0;
        _inlineStack = new HashSet<MethodDesc> { method };
        _canonGroup = ctx.CanonicalGenerics.TryGetGroup(method, out var cg) ? cg : null;

        var typeArgs = method.DeclaringType is DefinedTypeDesc dt ? dt.TypeArgs : Array.Empty<TypeDesc>();
        _genCtx = new GenericContext(_u, typeArgs, method.MethodTypeArgs);

        var body = method.Assembly.PeReader.GetMethodBody(rva);
        _insts = _u.GetDecodedIl(method.Assembly, method.Handle, rva);
        _trimInfo = ctx.World.MethodTrimInfos.GetValueOrDefault(method);
        if (_trimInfo is not null && body.ExceptionRegions.Length > 0)
        {
            var ehBuilder = ImmutableArray.CreateBuilder<ExceptionRegion>();
            for (int ehi = 0; ehi < body.ExceptionRegions.Length; ehi++)
            {
                if (_trimInfo.ReachableExceptionRegions.Contains(ehi))
                    ehBuilder.Add(body.ExceptionRegions[ehi]);
            }
            _ehRegions = ehBuilder.ToImmutable();
        }
        else
        {
            _ehRegions = body.ExceptionRegions;
        }

        // Build full argument type list (including `this`)
        var argList = new List<TypeDesc>();
        if (method.HasThis)
        {
            var thisTy = method.DeclaringType.IsValueType
                ? _u.MakeByRef(method.DeclaringType)
                : method.DeclaringType;
            argList.Add(thisTy);
        }
        argList.AddRange(method.ParamTypes);
        _argTypes = argList.ToArray();

        _localTypes = body.LocalSignature.IsNil
            ? Array.Empty<TypeDesc>()
            : _u.DecodeLocalVariables(method.Assembly, body.LocalSignature, _genCtx).ToArray();

        // Create NCIR function & params
        var (ps, rets) = _ctx.GetManagedSignature(method);
        _fn = new NcirFunction { Name = _canonGroup?.CanonicalSymbol ?? method.SymbolName };
        _paramVars = new uint[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            _fn.Params.Add(ps[i]);
            _paramVars[i] = _fn.DeclareVar(ps[i]);
        }
        foreach (var r in rets) _fn.Returns.Add(r);
        if (method.ReturnType.IsStruct)
        {
            _sretVar = _paramVars[^1];
        }
        if (_canonGroup is { NeedsDictionary: true, DictFromThis: false })
        {
            _canonDictParamVar = method.ReturnType.IsStruct ? _paramVars[^2] : _paramVars[^1];
        }
    }

    private uint EmitLoadCanonDictPtr()
    {
        if (_canonGroup!.DictFromThis)
        {
            uint thisPtr = LoadVarStorage(_argStorage[0]);
            uint tid = _fn.Load(NcirType.I32, thisPtr, 0, NcirMemFlags.ReadOnly);
            uint tid64 = _fn.Conv("u_extend", NcirType.Ptr, tid);
            uint table = _fn.GlobalAddr(CompilationContext.GenericDictByTypeSymbol);
            uint off = _fn.BinOp("ishl", tid64, _fn.Icon(NcirType.Ptr, 3));
            return _fn.Load(NcirType.Ptr, _fn.BinOp("i_add", table, off), 0, NcirMemFlags.RodataTable);
        }
        return _fn.UseVar(_canonDictParamVar!.Value);
    }

    private uint EmitLoadCanonDictSlotU32(int localSlot)
    {
        int slot = (_canonGroup!.DictFromThis ? _canonGroup.TypeDictBaseSlot : 0) + localSlot;
        uint dictPtr = EmitLoadCanonDictPtr();
        return _fn.Load(NcirType.I32, dictPtr, slot * 8, NcirMemFlags.RodataTable);
    }

    private uint EmitLoadCanonDictSlotPtr(int localSlot)
    {
        int slot = (_canonGroup!.DictFromThis ? _canonGroup.TypeDictBaseSlot : 0) + localSlot;
        uint dictPtr = EmitLoadCanonDictPtr();
        return _fn.Load(NcirType.Ptr, dictPtr, slot * 8, NcirMemFlags.RodataTable);
    }

    private VarStorage AllocateStorage(TypeDesc ty, bool isArg, uint argParamVar, bool addrTaken, bool forceNoRoot = false)
    {
        if (ty.IsStruct)
        {
            var buf = AllocStructBuf(ty);
            return new VarStorage
            {
                Type = ty,
                IsMappedVf = buf.InMappedVf,
                VfOffset = buf.VfOffset,
                IsStackSlot = !buf.InMappedVf,
                StackSlot = buf.StackSlot
            };
        }

        if (_hasSafepoints && !forceNoRoot && (ty.IsReferenceType || ty.IsByRef))
        {
            int slot = _rootSlotCount++;
            if (_ehRegions.Length == 0 && !addrTaken && !_ctx.World.IsMultithreaded)
            {
                uint ssaV = isArg ? argParamVar : _fn.DeclareVar(NcirType.Ptr);
                _ssaRootVars.Add((ssaV, slot));
                return new VarStorage { Type = ty, SsaVar = ssaV };
            }
            return new VarStorage { Type = ty, IsRootSlot = true, RootSlotIndex = slot };
        }

        if (addrTaken)
        {
            uint ss = _fn.CreateStackSlot(8, 3);
            return new VarStorage { Type = ty, IsStackSlot = true, StackSlot = ss };
        }

        uint v = isArg ? argParamVar : _fn.DeclareVar(CompilationContext.ToNcirScalarType(ty));
        return new VarStorage { Type = ty, SsaVar = v };
    }

    private StructBuf AllocStructBuf(TypeDesc ty)
    {
        var layout = _ctx.Layout.GetLayout(ty);
        int sz = Math.Max(1, layout.StorageSize);
        if (_hasSafepoints && layout.ValueContainsReferences)
        {
            int off = TargetLayoutEngine.AlignUp(_mappedVfBytes, TargetLayoutEngine.PointerSize);
            int baseWord = off / TargetLayoutEngine.PointerSize;
            for (int w = 0; w < layout.ValueRefBitmap.Length; w++)
            {
                if (layout.ValueRefBitmap[w]) _mappedVfRefWords.Add(baseWord + w);
            }
            _mappedVfBytes = TargetLayoutEngine.AlignUp(off + sz, TargetLayoutEngine.PointerSize);
            return new StructBuf(true, off, 0, sz, true);
        }
        else
        {
            uint ss = _fn.CreateStackSlot((uint)TargetLayoutEngine.AlignUp(sz, 8), 3);
            return new StructBuf(false, 0, ss, sz, false);
        }
    }

    private void Emit()
    {
        SetupExceptionGroups();
        BuildBasicBlocks();
        AnalyzeStackTypes();
        AnalyzeBasicBlockPeepholes();

        // Intra-procedural escape analysis for stack-allocating small non-escaping objects
        if (_ehRegions.Length == 0 && _trimInfo is not null && !_ctx.World.IsMultithreaded && _canonGroup is null)
        {
            _escapeInfo = EscapeAnalyzer.Analyze(_ctx, _method, _insts, _trimInfo, _argTypes, _localTypes, _genCtx, hasExceptionRegions: false);
            if (_escapeInfo.HasStackAllocs)
            {
                foreach (var ins in _insts)
                {
                    if (_escapeInfo.StackAllocOffsets.Contains(ins.Offset))
                    {
                        var ctor = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                        int alignedSz = TargetLayoutEngine.AlignUp(_ctx.Layout.GetLayout(ctor.DeclaringType).ObjectSize, 8);
                        _stackAllocSlots[ins.Offset] = _fn.CreateStackSlot((uint)alignedSz, 3);
                        _ctx.StackAllocatedObjectCount++;
                    }
                }
            }
        }

        // Pay-for-play stack trace frame ID (0 when stack traces are never observed)
        if (_ctx.World.NeedsStackTraces && !_isInlined)
        {
            _stackTraceMethodId = _ctx.GetOrAssignStackTraceMethodId(_method);
        }

        ComputeSafepointsAndAllocateStorage(forceSafepointFree: false);

        // Reserve exact temp root slots needed across safepoints
        _tempRootBase = _rootSlotCount;
        if (_hasSafepoints)
        {
            int extra = _ehRegions.Length > 0 ? Math.Max(1, _maxTempRootSlots) : _maxTempRootSlots;
            if (_ctx.World.IsMultithreaded)
            {
                extra = Math.Max(extra, _maxObservedStackDepth);
            }
            _rootSlotCount += extra;
        }

        // Create entry prologue block BEFORE IL block 0
        var bPrologue = _fn.CreateBlock();
        CreateAllIlBlocks();

        // Emit prologue: root frame, mapped value frame, copy-in args, zero locals
        _fn.SwitchToBlock(bPrologue);
        EmitPrologue();

        // Jump to IL offset 0 (which handles try-entry if offset 0 starts a try region!)
        EmitTransitionToOffset(0, new List<StackItem>(), fromOffset: -1);

        // Lower every IL basic block
        foreach (int leader in _blockLeaders)
        {
            if (!_entryStackTypes.ContainsKey(leader)) continue; // unreachable dead IL block
            EmitIlBlock(leader);
        }

        // Emit exception dispatch blocks for all TryGroups
        foreach (var tg in _tryGroups)
        {
            EmitTryDispatchBlock(tg);
        }

        _ctx.Module.Functions.Add(_fn);
    }

    private void SetupExceptionGroups()
    {
        if (_ehRegions.Length == 0) return;

        // Group regions with identical (TryOffset, TryLength) preserving ECMA-335 inner-to-outer order
        var byRange = new Dictionary<(int, int), TryGroup>();
        foreach (var eh in _ehRegions)
        {
            var key = (eh.TryOffset, eh.TryOffset + eh.TryLength);
            if (!byRange.TryGetValue(key, out var tg))
            {
                tg = new TryGroup
                {
                    Id = _tryGroups.Count,
                    TryOffset = eh.TryOffset,
                    TryEnd = eh.TryOffset + eh.TryLength,
                    Clauses = new List<ExceptionRegion>(),
                    EhNodeSlot = _fn.CreateStackSlot(512, 4) // >= sizeof(NetCraneEhNode) across Linux/macOS/Windows x64 & arm64
                };
                byRange[key] = tg;
                _tryGroups.Add(tg);
            }
            tg.Clauses.Add(eh);

            if (eh.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault)
            {
                tg.FinallyModeVar = _fn.DeclareVar(NcirType.I32);
                tg.FinallyTargetVar = _fn.DeclareVar(NcirType.I32);
                _finallyByHandlerOffset[eh.HandlerOffset] = tg;
            }
            else if (eh.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
            {
                _catchByHandlerOffset[eh.HandlerOffset] = eh;
            }
        }

        // Outer-to-inner ordering for pushing EH nodes when multiple try blocks share the same TryOffset!
        foreach (var tg in _tryGroups.OrderByDescending(g => g.TryEnd - g.TryOffset))
        {
            if (!_tryEntriesByOffset.TryGetValue(tg.TryOffset, out var list))
            {
                list = new List<TryGroup>();
                _tryEntriesByOffset[tg.TryOffset] = list;
            }
            list.Add(tg);
        }
    }

    private void BuildBasicBlocks()
    {
        if (_insts.Count == 0) return;
        _blockLeaders.Add(0);

        foreach (var eh in _ehRegions)
        {
            _blockLeaders.Add(eh.TryOffset);
            if (eh.TryOffset + eh.TryLength < _insts[^1].NextOffset)
                _blockLeaders.Add(eh.TryOffset + eh.TryLength);
            _blockLeaders.Add(eh.HandlerOffset);
            if (eh.HandlerOffset + eh.HandlerLength < _insts[^1].NextOffset)
                _blockLeaders.Add(eh.HandlerOffset + eh.HandlerLength);
            if (eh.Kind == ExceptionRegionKind.Filter && eh.FilterOffset >= 0)
                _blockLeaders.Add(eh.FilterOffset);
        }

        for (int i = 0; i < _insts.Count; i++)
        {
            var ins = _insts[i];
            if (ins.BranchTarget >= 0)
            {
                _blockLeaders.Add(ins.BranchTarget);
                if (i + 1 < _insts.Count) _blockLeaders.Add(_insts[i + 1].Offset);
            }
            else if (ins.SwitchTargets is not null)
            {
                foreach (int t in ins.SwitchTargets) _blockLeaders.Add(t);
                if (i + 1 < _insts.Count) _blockLeaders.Add(_insts[i + 1].Offset);
            }
            else if (ins.OpCode is IlOpCode.Ret or IlOpCode.Throw or IlOpCode.Rethrow or IlOpCode.Endfinally or IlOpCode.Endfilter)
            {
                if (i + 1 < _insts.Count) _blockLeaders.Add(_insts[i + 1].Offset);
            }
        }

        // Partition instructions into basic blocks
        int curLeader = 0;
        var curList = new List<IlInstruction>();
        foreach (var ins in _insts)
        {
            if (_blockLeaders.Contains(ins.Offset) && curList.Count > 0)
            {
                _blockInsts[curLeader] = curList;
                curLeader = ins.Offset;
                curList = new List<IlInstruction>();
            }
            else if (curList.Count == 0)
            {
                curLeader = ins.Offset;
            }
            curList.Add(ins);
        }
        if (curList.Count > 0) _blockInsts[curLeader] = curList;
    }

    private void CreateAllIlBlocks()
    {
        foreach (int leader in _blockLeaders)
        {
            if (_entryStackTypes.ContainsKey(leader))
            {
                _ilOffsetToBlock[leader] = _fn.CreateBlock();
            }
        }
        foreach (var tg in _tryGroups)
        {
            tg.DispatchBlock = _fn.CreateBlock();
            foreach (var c in tg.Clauses)
            {
                if (c.Kind == ExceptionRegionKind.Filter && !_filterRejectBlocks.ContainsKey(c.FilterOffset))
                    _filterRejectBlocks[c.FilterOffset] = _fn.CreateBlock();
            }
        }
    }

    private void AnalyzeStackTypes()
    {
        var worklist = new Queue<int>();
        void Seed(int off, List<TypeDesc> stack)
        {
            if (!_blockInsts.ContainsKey(off)) return;
            if (!_entryStackTypes.ContainsKey(off))
            {
                _entryStackTypes[off] = new List<TypeDesc>(stack);
                var vars = new List<uint>(stack.Count);
                foreach (var t in stack) vars.Add(_fn.DeclareVar(CompilationContext.ToNcirScalarType(t)));
                _entryStackVars[off] = vars;
                worklist.Enqueue(off);
            }
        }

        Seed(0, new List<TypeDesc>());
        foreach (var eh in _ehRegions)
        {
            if (eh.Kind == ExceptionRegionKind.Catch)
            {
                var cTy = !eh.CatchType.IsNil ? _u.ResolveTypeEntity(_method.Assembly, eh.CatchType, _genCtx) : _u.ExceptionType;
                Seed(eh.HandlerOffset, new List<TypeDesc> { cTy });
            }
            else if (eh.Kind == ExceptionRegionKind.Filter)
            {
                Seed(eh.FilterOffset, new List<TypeDesc> { _u.ExceptionType });
                Seed(eh.HandlerOffset, new List<TypeDesc> { _u.ExceptionType });
            }
            else
            {
                Seed(eh.HandlerOffset, new List<TypeDesc>());
            }
        }

        while (worklist.Count > 0)
        {
            int leader = worklist.Dequeue();
            var stack = new List<TypeDesc>(_entryStackTypes[leader]);
            var insts = _blockInsts[leader];

            bool terminated = false;
            bool sawConstrained = false;
            foreach (var ins in insts)
            {
                if (stack.Count > _maxObservedStackDepth) _maxObservedStackDepth = stack.Count;
                int preCount = stack.Count;
                int highPreRef = 0;
                for (int k = 0; k < preCount; k++)
                {
                    if (stack[k].IsReferenceType || stack[k].IsByRef) highPreRef = k + 1;
                }

                SimulateStackStep(ins, stack, out int[] targets, out bool fallsThrough);
                if (stack.Count > _maxObservedStackDepth) _maxObservedStackDepth = stack.Count;

                if (ins.OpCode == IlOpCode.Constrained)
                {
                    sawConstrained = true;
                }
                else
                {
                    int needed = 0;
                    switch (ins.OpCode)
                    {
                        case IlOpCode.Newobj:
                            // FlushLiveStackRoots(postPop) + FlushRootItems(rawArgs) + objSlot
                            needed = Math.Max(highPreRef, stack.Count);
                            break;
                        case IlOpCode.Box:
                            // FlushLiveStackRoots(postPop) + optional struct ptrSlot at postPop.Count
                            needed = Math.Max(highPreRef, preCount);
                            break;
                        case IlOpCode.Call:
                        case IlOpCode.Callvirt:
                        {
                            if (sawConstrained)
                            {
                                // Constrained value-type boxing can root rawArgs + struct ptrSlot
                                needed = preCount + 1;
                            }
                            else
                            {
                                var m = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                                int postPopLen = Math.Max(0, stack.Count - (m.ReturnType.Primitive == PrimitiveKind.Void ? 0 : 1));
                                int highPostRef = 0;
                                for (int k = 0; k < postPopLen; k++)
                                    if (stack[k].IsReferenceType || stack[k].IsByRef) highPostRef = k + 1;
                                // Static calls with .cctor guard flush pre-pop stack!
                                needed = (!m.HasThis && m.DeclaringType is DefinedTypeDesc mdt && _ctx.World.StaticConstructors.ContainsKey(mdt))
                                    ? Math.Max(highPreRef, highPostRef)
                                    : highPostRef;
                            }
                            break;
                        }
                        case IlOpCode.Calli:
                        {
                            var sig = _u.DecodeStandaloneMethodSig(_method.Assembly, (StandaloneSignatureHandle)MetadataTokens.EntityHandle(ins.Token), _genCtx);
                            int postPopLen = Math.Max(0, stack.Count - (sig.ReturnType.Primitive == PrimitiveKind.Void ? 0 : 1));
                            for (int k = 0; k < postPopLen; k++)
                                if (stack[k].IsReferenceType || stack[k].IsByRef) needed = k + 1;
                            break;
                        }
                        case IlOpCode.Newarr:
                        {
                            int postPopLen = Math.Max(0, stack.Count - 1);
                            for (int k = 0; k < postPopLen; k++)
                                if (stack[k].IsReferenceType || stack[k].IsByRef) needed = k + 1;
                            break;
                        }
                        case IlOpCode.Ldsfld:
                        case IlOpCode.Stsfld:
                        case IlOpCode.Ldsflda:
                        case IlOpCode.Throw:
                        case IlOpCode.Add_Ovf: case IlOpCode.Add_Ovf_Un:
                        case IlOpCode.Sub_Ovf: case IlOpCode.Sub_Ovf_Un:
                        case IlOpCode.Mul_Ovf: case IlOpCode.Mul_Ovf_Un:
                            needed = highPreRef;
                            break;
                    }
                    if (_ehRegions.Length > 0 && highPreRef > needed) needed = highPreRef;
                    if (needed > _maxTempRootSlots) _maxTempRootSlots = needed;
                    if (ins.OpCode is not (IlOpCode.Volatile or IlOpCode.Unaligned or IlOpCode.Readonly or IlOpCode.Tail))
                        sawConstrained = false;
                }
                foreach (int t in targets)
                {
                    if (ins.OpCode is IlOpCode.Leave or IlOpCode.Leave_S)
                    {
                        Seed(t, new List<TypeDesc>());
                        // Record leave targets for any finally blocks exited by this leave
                        foreach (var tg in GetExitedTryGroups(ins.Offset, t))
                        {
                            if (tg.HasFinally && !tg.FinallyLeaveTargets.Contains(t))
                                tg.FinallyLeaveTargets.Add(t);
                        }
                    }
                    else
                    {
                        Seed(t, stack);
                    }
                }
                if (!fallsThrough)
                {
                    terminated = true;
                    break;
                }
            }
            if (!terminated)
            {
                int nextOff = insts[^1].NextOffset;
                if (_blockInsts.ContainsKey(nextOff))
                    Seed(nextOff, stack);
            }
        }
    }

    private void SimulateStackStep(IlInstruction ins, List<TypeDesc> stack, out int[] targets, out bool fallsThrough)
    {
        targets = Array.Empty<int>();
        fallsThrough = true;
        TypeDesc Pop() => stack.Count > 0 ? PopAt(stack) : _u.Int32Type;
        void Push(TypeDesc t) => stack.Add(t);

        switch (ins.OpCode)
        {
            case IlOpCode.Nop: case IlOpCode.Break: case IlOpCode.Volatile:
            case IlOpCode.Unaligned: case IlOpCode.Readonly: case IlOpCode.Tail:
            case IlOpCode.Constrained:
                break;

            case IlOpCode.Ldarg_0: Push(_argTypes[0]); break;
            case IlOpCode.Ldarg_1: Push(_argTypes[1]); break;
            case IlOpCode.Ldarg_2: Push(_argTypes[2]); break;
            case IlOpCode.Ldarg_3: Push(_argTypes[3]); break;
            case IlOpCode.Ldarg_S: case IlOpCode.Ldarg: Push(_argTypes[ins.Int32Operand]); break;
            case IlOpCode.Ldarga_S: case IlOpCode.Ldarga: Push(_u.MakeByRef(_argTypes[ins.Int32Operand])); break;
            case IlOpCode.Starg_S: case IlOpCode.Starg: Pop(); break;

            case IlOpCode.Ldloc_0: Push(_localTypes[0]); break;
            case IlOpCode.Ldloc_1: Push(_localTypes[1]); break;
            case IlOpCode.Ldloc_2: Push(_localTypes[2]); break;
            case IlOpCode.Ldloc_3: Push(_localTypes[3]); break;
            case IlOpCode.Ldloc_S: case IlOpCode.Ldloc: Push(_localTypes[ins.Int32Operand]); break;
            case IlOpCode.Ldloca_S: case IlOpCode.Ldloca: Push(_u.MakeByRef(_localTypes[ins.Int32Operand])); break;
            case IlOpCode.Stloc_0: case IlOpCode.Stloc_1: case IlOpCode.Stloc_2: case IlOpCode.Stloc_3:
            case IlOpCode.Stloc_S: case IlOpCode.Stloc: Pop(); break;

            case IlOpCode.Ldnull: Push(_u.ObjectType); break;
            case IlOpCode.Ldc_I4_M1: case IlOpCode.Ldc_I4_0: case IlOpCode.Ldc_I4_1:
            case IlOpCode.Ldc_I4_2: case IlOpCode.Ldc_I4_3: case IlOpCode.Ldc_I4_4:
            case IlOpCode.Ldc_I4_5: case IlOpCode.Ldc_I4_6: case IlOpCode.Ldc_I4_7:
            case IlOpCode.Ldc_I4_8: case IlOpCode.Ldc_I4_S: case IlOpCode.Ldc_I4:
                Push(_u.Int32Type); break;
            case IlOpCode.Ldc_I8: Push(_u.Int64Type); break;
            case IlOpCode.Ldc_R4: Push(_u.SingleType); break;
            case IlOpCode.Ldc_R8: Push(_u.DoubleType); break;
            case IlOpCode.Ldstr: Push(_u.StringType); break;

            case IlOpCode.Dup:
                if (stack.Count > 0) Push(stack[^1]);
                break;
            case IlOpCode.Pop: Pop(); break;

            case IlOpCode.Br: case IlOpCode.Br_S:
                targets = new[] { ins.BranchTarget }; fallsThrough = false; break;
            case IlOpCode.Leave: case IlOpCode.Leave_S:
                stack.Clear(); targets = new[] { ins.BranchTarget }; fallsThrough = false; break;
            case IlOpCode.Brfalse: case IlOpCode.Brfalse_S:
            case IlOpCode.Brtrue: case IlOpCode.Brtrue_S:
                Pop();
                if (_trimInfo is not null && _trimInfo.ForcedBranches.TryGetValue(ins.Offset, out int forced1))
                {
                    if (forced1 == ins.NextOffset) { targets = Array.Empty<int>(); fallsThrough = true; }
                    else { targets = new[] { forced1 }; fallsThrough = false; }
                }
                else
                {
                    targets = new[] { ins.BranchTarget };
                }
                break;
            case IlOpCode.Beq: case IlOpCode.Beq_S: case IlOpCode.Bge: case IlOpCode.Bge_S:
            case IlOpCode.Bgt: case IlOpCode.Bgt_S: case IlOpCode.Ble: case IlOpCode.Ble_S:
            case IlOpCode.Blt: case IlOpCode.Blt_S: case IlOpCode.Bne_Un: case IlOpCode.Bne_Un_S:
            case IlOpCode.Bge_Un: case IlOpCode.Bge_Un_S: case IlOpCode.Bgt_Un: case IlOpCode.Bgt_Un_S:
            case IlOpCode.Ble_Un: case IlOpCode.Ble_Un_S: case IlOpCode.Blt_Un: case IlOpCode.Blt_Un_S:
                Pop(); Pop();
                if (_trimInfo is not null && _trimInfo.ForcedBranches.TryGetValue(ins.Offset, out int forced2))
                {
                    if (forced2 == ins.NextOffset) { targets = Array.Empty<int>(); fallsThrough = true; }
                    else { targets = new[] { forced2 }; fallsThrough = false; }
                }
                else
                {
                    targets = new[] { ins.BranchTarget };
                }
                break;
            case IlOpCode.Switch:
                Pop(); targets = ins.SwitchTargets!; break;

            case IlOpCode.Ret:
                if (_method.ReturnType.Primitive != PrimitiveKind.Void) Pop();
                fallsThrough = false; break;
            case IlOpCode.Throw:
                Pop(); fallsThrough = false; break;
            case IlOpCode.Rethrow: case IlOpCode.Endfinally:
                fallsThrough = false; break;
            case IlOpCode.Endfilter:
                Pop(); fallsThrough = false; break;

            case IlOpCode.Add: case IlOpCode.Sub: case IlOpCode.Mul: case IlOpCode.Div: case IlOpCode.Div_Un:
            case IlOpCode.Rem: case IlOpCode.Rem_Un: case IlOpCode.And: case IlOpCode.Or: case IlOpCode.Xor:
            case IlOpCode.Add_Ovf: case IlOpCode.Add_Ovf_Un: case IlOpCode.Sub_Ovf: case IlOpCode.Sub_Ovf_Un:
            case IlOpCode.Mul_Ovf: case IlOpCode.Mul_Ovf_Un:
            {
                var b = Pop(); var a = Pop();
                Push(MergeBinaryType(a, b));
                break;
            }
            case IlOpCode.Shl: case IlOpCode.Shr: case IlOpCode.Shr_Un:
            {
                Pop(); var a = Pop(); Push(a); break;
            }
            case IlOpCode.Neg: case IlOpCode.Not: case IlOpCode.Ckfinite:
                break;

            case IlOpCode.Ceq: case IlOpCode.Cgt: case IlOpCode.Cgt_Un: case IlOpCode.Clt: case IlOpCode.Clt_Un:
                Pop(); Pop(); Push(_u.Int32Type); break;

            case IlOpCode.Conv_I1: case IlOpCode.Conv_I2: case IlOpCode.Conv_I4:
            case IlOpCode.Conv_U1: case IlOpCode.Conv_U2: case IlOpCode.Conv_U4:
            case IlOpCode.Conv_Ovf_I1: case IlOpCode.Conv_Ovf_I2: case IlOpCode.Conv_Ovf_I4:
            case IlOpCode.Conv_Ovf_U1: case IlOpCode.Conv_Ovf_U2: case IlOpCode.Conv_Ovf_U4:
            case IlOpCode.Conv_Ovf_I1_Un: case IlOpCode.Conv_Ovf_I2_Un: case IlOpCode.Conv_Ovf_I4_Un:
            case IlOpCode.Conv_Ovf_U1_Un: case IlOpCode.Conv_Ovf_U2_Un: case IlOpCode.Conv_Ovf_U4_Un:
                Pop(); Push(_u.Int32Type); break;
            case IlOpCode.Conv_I8: case IlOpCode.Conv_U8:
            case IlOpCode.Conv_Ovf_I8: case IlOpCode.Conv_Ovf_U8:
            case IlOpCode.Conv_Ovf_I8_Un: case IlOpCode.Conv_Ovf_U8_Un:
                Pop(); Push(_u.Int64Type); break;
            case IlOpCode.Conv_I: case IlOpCode.Conv_U:
            case IlOpCode.Conv_Ovf_I: case IlOpCode.Conv_Ovf_U:
            case IlOpCode.Conv_Ovf_I_Un: case IlOpCode.Conv_Ovf_U_Un:
                Pop(); Push(_u.IntPtrType); break;
            case IlOpCode.Conv_R4:
                Pop(); Push(_u.SingleType); break;
            case IlOpCode.Conv_R8: case IlOpCode.Conv_R_Un:
                Pop(); Push(_u.DoubleType); break;

            case IlOpCode.Ldind_I1: case IlOpCode.Ldind_U1: case IlOpCode.Ldind_I2:
            case IlOpCode.Ldind_U2: case IlOpCode.Ldind_I4: case IlOpCode.Ldind_U4:
                Pop(); Push(_u.Int32Type); break;
            case IlOpCode.Ldind_I8: Pop(); Push(_u.Int64Type); break;
            case IlOpCode.Ldind_I: Pop(); Push(_u.IntPtrType); break;
            case IlOpCode.Ldind_R4: Pop(); Push(_u.SingleType); break;
            case IlOpCode.Ldind_R8: Pop(); Push(_u.DoubleType); break;
            case IlOpCode.Ldind_Ref: Pop(); Push(_u.ObjectType); break;
            case IlOpCode.Stind_I1: case IlOpCode.Stind_I2: case IlOpCode.Stind_I4:
            case IlOpCode.Stind_I8: case IlOpCode.Stind_I: case IlOpCode.Stind_R4:
            case IlOpCode.Stind_R8: case IlOpCode.Stind_Ref:
                Pop(); Pop(); break;

            case IlOpCode.Ldobj:
                Pop(); Push(_u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx)); break;
            case IlOpCode.Stobj: case IlOpCode.Cpobj:
                Pop(); Pop(); break;
            case IlOpCode.Initobj: Pop(); break;
            case IlOpCode.Cpblk: case IlOpCode.Initblk:
                Pop(); Pop(); Pop(); break;

            case IlOpCode.Ldfld:
            {
                Pop();
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(fld.FieldType); break;
            }
            case IlOpCode.Ldflda:
            {
                Pop();
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(_u.MakeByRef(fld.FieldType)); break;
            }
            case IlOpCode.Stfld: Pop(); Pop(); break;
            case IlOpCode.Ldsfld:
            {
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(fld.FieldType); break;
            }
            case IlOpCode.Ldsflda:
            {
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(_u.MakeByRef(fld.FieldType)); break;
            }
            case IlOpCode.Stsfld: Pop(); break;

            case IlOpCode.Newarr:
            {
                Pop();
                var el = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(_u.MakeSzArray(el)); break;
            }
            case IlOpCode.Ldlen: Pop(); Push(_u.IntPtrType); break;
            case IlOpCode.Ldelema:
            {
                Pop(); Pop();
                var el = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(_u.MakeByRef(el)); break;
            }
            case IlOpCode.Ldelem_I1: case IlOpCode.Ldelem_U1: case IlOpCode.Ldelem_I2:
            case IlOpCode.Ldelem_U2: case IlOpCode.Ldelem_I4: case IlOpCode.Ldelem_U4:
                Pop(); Pop(); Push(_u.Int32Type); break;
            case IlOpCode.Ldelem_I8: Pop(); Pop(); Push(_u.Int64Type); break;
            case IlOpCode.Ldelem_I: Pop(); Pop(); Push(_u.IntPtrType); break;
            case IlOpCode.Ldelem_R4: Pop(); Pop(); Push(_u.SingleType); break;
            case IlOpCode.Ldelem_R8: Pop(); Pop(); Push(_u.DoubleType); break;
            case IlOpCode.Ldelem_Ref: Pop(); Pop(); Push(_u.ObjectType); break;
            case IlOpCode.Ldelem:
                Pop(); Pop(); Push(_u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx)); break;
            case IlOpCode.Stelem_I1: case IlOpCode.Stelem_I2: case IlOpCode.Stelem_I4:
            case IlOpCode.Stelem_I8: case IlOpCode.Stelem_I: case IlOpCode.Stelem_R4:
            case IlOpCode.Stelem_R8: case IlOpCode.Stelem_Ref: case IlOpCode.Stelem:
                Pop(); Pop(); Pop(); break;

            case IlOpCode.Box: Pop(); Push(_u.ObjectType); break;
            case IlOpCode.Unbox:
                Pop(); Push(_u.MakeByRef(_u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx))); break;
            case IlOpCode.Unbox_Any:
                Pop(); Push(_u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx)); break;
            case IlOpCode.Castclass:
            case IlOpCode.Isinst:
            {
                Pop();
                var ct = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                Push(ct.IsValueType ? _u.ObjectType : ct);
                break;
            }

            case IlOpCode.Sizeof: Push(_u.Int32Type); break;
            case IlOpCode.Localloc: Pop(); Push(_u.IntPtrType); break;
            case IlOpCode.Ldftn: Push(_u.IntPtrType); break;
            case IlOpCode.Ldvirtftn: Pop(); Push(_u.IntPtrType); break;
            case IlOpCode.Ldtoken:
            {
                var h = MetadataTokens.EntityHandle(ins.Token);
                if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                    Push(_u.ResolveCoreType("System.RuntimeTypeHandle"));
                else if (h.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification)
                    Push(_u.ResolveCoreType("System.RuntimeMethodHandle"));
                else
                    Push(_u.ResolveCoreType("System.RuntimeFieldHandle"));
                break;
            }
            case IlOpCode.Newobj:
            {
                var ctor = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                for (int i = 0; i < ctor.ParamTypes.Length; i++) Pop();
                Push(ctor.DeclaringType);
                break;
            }
            case IlOpCode.Call:
            case IlOpCode.Callvirt:
            {
                var target = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                for (int i = 0; i < target.ParamTypes.Length; i++) Pop();
                if (target.HasThis) Pop();
                if (target.ReturnType.Primitive != PrimitiveKind.Void) Push(target.ReturnType);
                break;
            }
            case IlOpCode.Calli:
            {
                Pop(); // fn ptr
                var sig = _u.DecodeStandaloneMethodSig(_method.Assembly, (StandaloneSignatureHandle)MetadataTokens.EntityHandle(ins.Token), _genCtx);
                for (int i = 0; i < sig.ParameterTypes.Length; i++) Pop();
                if (sig.Header.IsInstance) Pop();
                if (sig.ReturnType.Primitive != PrimitiveKind.Void) Push(sig.ReturnType);
                break;
            }
        }
    }

    private TypeDesc MergeBinaryType(TypeDesc a, TypeDesc b)
    {
        if (a.IsByRef) return a;
        if (b.IsByRef) return b;
        if (a.IsPointer) return a;
        if (b.IsPointer) return b;
        var na = CompilationContext.ToNcirScalarType(a);
        var nb = CompilationContext.ToNcirScalarType(b);
        if (na == NcirType.F64 || nb == NcirType.F64) return _u.DoubleType;
        if (na == NcirType.F32 || nb == NcirType.F32) return _u.SingleType;
        if (na == NcirType.Ptr || nb == NcirType.Ptr) return _u.IntPtrType;
        if (na == NcirType.I64 || nb == NcirType.I64) return _u.Int64Type;
        return _u.Int32Type;
    }

    private static TypeDesc PopAt(List<TypeDesc> s) { var t = s[^1]; s.RemoveAt(s.Count - 1); return t; }

    private void PreallocateTempStructBuffers()
    {
        // Any reachable instruction that produces a struct value on the stack gets a preallocated buffer
        foreach (var ins in _insts)
        {
            if (!IsReachable(ins.Offset) || _peepholes.ContainsKey(ins.Offset) || _peepholeSkippedOffsets.Contains(ins.Offset))
                continue;
            TypeDesc? producedStruct = null;
            switch (ins.OpCode)
            {
                case IlOpCode.Call:
                case IlOpCode.Callvirt:
                {
                    var m = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    if (m.ReturnType.IsStruct) producedStruct = m.ReturnType;
                    break;
                }
                case IlOpCode.Calli:
                {
                    var sig = _u.DecodeStandaloneMethodSig(_method.Assembly, (StandaloneSignatureHandle)MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    if (sig.ReturnType.IsStruct) producedStruct = sig.ReturnType;
                    break;
                }
                case IlOpCode.Newobj:
                {
                    var ctor = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    if (ctor.DeclaringType.IsStruct) producedStruct = ctor.DeclaringType;
                    break;
                }
                case IlOpCode.Ldobj:
                case IlOpCode.Unbox_Any:
                case IlOpCode.Ldelem:
                {
                    var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    if (t.IsStruct) producedStruct = t;
                    break;
                }
                case IlOpCode.Ldfld:
                case IlOpCode.Ldsfld:
                {
                    var f = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                    if (f.FieldType.IsStruct) producedStruct = f.FieldType;
                    break;
                }
                case IlOpCode.Ldtoken:
                {
                    var h = MetadataTokens.EntityHandle(ins.Token);
                    if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                        producedStruct = _u.ResolveCoreType("System.RuntimeTypeHandle");
                    else if (h.Kind is HandleKind.MethodDefinition or HandleKind.MethodSpecification)
                        producedStruct = _u.ResolveCoreType("System.RuntimeMethodHandle");
                    else
                        producedStruct = _u.ResolveCoreType("System.RuntimeFieldHandle");
                    break;
                }
            }
            if (producedStruct is not null)
            {
                _tempStructBufs[ins.Offset] = AllocStructBuf(producedStruct);
            }
        }
    }

    private void EmitZeroBytes(uint addr, int bytes)
    {
        if (bytes <= 0) return;
        if (bytes <= 128 && (bytes % 8) == 0)
        {
            uint z = _fn.Icon(NcirType.I64, 0);
            for (int off = 0; off < bytes; off += 8)
                _fn.Store(z, addr, off);
        }
        else
        {
            _fn.MemSet(addr, _fn.Icon(NcirType.I32, 0), _fn.Icon(NcirType.Ptr, bytes));
        }
    }

    private void EmitPrologue()
    {
        // 0. Pay-for-play stack trace frame push (zero code emitted unless NeedsStackTraces is true)
        if (_stackTraceMethodId > 0)
        {
            _fn.Call("stack_trace_frame_enter", false, _fn.Icon(NcirType.I32, _stackTraceMethodId));
        }

        // 1. Enter shadow root frame if needed (inline arena bump fast path in single-threaded mode; per-thread call in multithreaded mode)
        if (_rootSlotCount > 0)
        {
            _rootFrameVar = _fn.DeclareVar(NcirType.Ptr);
            int slotBytes = _rootSlotCount * 8;
            if (_ctx.World.IsMultithreaded)
            {
                uint rf = _fn.Call("root_frame_enter", true, _fn.Icon(NcirType.I32, _rootSlotCount))!.Value;
                _fn.DefVar(_rootFrameVar.Value, rf);
            }
            else
            {
                uint arena = _fn.GlobalAddr("root_frame_arena");
                uint cur = _fn.Load(NcirType.Ptr, arena, 8, NcirMemFlags.NoTrap);
                uint lim = _fn.Load(NcirType.Ptr, arena, 16, NcirMemFlags.NoTrap);
                uint avail = _fn.BinOp("i_sub", lim, cur);
                var bFast = _fn.CreateBlock();
                var bSlow = _fn.CreateBlock();
                var bDone = _fn.CreateBlock();
                _fn.BrIf(_fn.ICmp("uge", avail, _fn.Icon(NcirType.Ptr, slotBytes)), bFast, bSlow);

                _fn.SwitchToBlock(bFast);
                _fn.Store(_fn.BinOp("i_add", cur, _fn.Icon(NcirType.Ptr, slotBytes)), arena, 8, NcirMemFlags.NoTrap);
                _fn.DefVar(_rootFrameVar.Value, cur);
                _fn.Jump(bDone);

                _fn.SwitchToBlock(bSlow);
                uint slowRf = _fn.Call("root_frame_enter", true, _fn.Icon(NcirType.I32, _rootSlotCount))!.Value;
                _fn.DefVar(_rootFrameVar.Value, slowRf);
                _fn.Jump(bDone);

                _fn.SwitchToBlock(bDone);
            }
            EmitZeroBytes(_fn.UseVar(_rootFrameVar.Value), slotBytes);
        }

        // 2. Enter mapped value frame if any ref-containing structs live in this function
        if (_mappedVfBytes > 0)
        {
            _mappedVfVar = _fn.DeclareVar(NcirType.Ptr);
            int totalWords = (_mappedVfBytes + 7) / 8;
            int bitmapWordCount = Math.Max(1, (totalWords + 63) / 64);
            var masks = new ulong[bitmapWordCount];
            foreach (int w in _mappedVfRefWords)
            {
                masks[w / 64] |= 1UL << (w % 64);
            }
            uint vf = _fn.Call("value_frame_enter_mapped", true,
                _fn.Icon(NcirType.Ptr, _mappedVfBytes),
                _fn.Icon(NcirType.I32, bitmapWordCount),
                _fn.Icon(NcirType.I64, unchecked((long)masks[0])))!.Value;
            _fn.DefVar(_mappedVfVar.Value, vf);

            // Store extra bitmap words if frame > 512 bytes (64 reference words)
            if (bitmapWordCount > 1)
            {
                int alignedBytes = TargetLayoutEngine.AlignUp(_mappedVfBytes, 16);
                for (int i = 1; i < bitmapWordCount; i++)
                {
                    if (masks[i] != 0)
                    {
                        _fn.Store(_fn.Icon(NcirType.I64, unchecked((long)masks[i])), vf, alignedBytes + i * 8);
                    }
                }
            }
            EmitZeroBytes(vf, _mappedVfBytes);
        }

        // 3. Initialize argument storage (copy-in structs, store ref args in root frame, store addr-taken args)
        for (int i = 0; i < _argTypes.Length; i++)
        {
            var st = _argStorage[i];
            uint paramVal = _fn.UseVar(_paramVars[i]);
            if (st.Type.IsStruct)
            {
                uint dstAddr = GetStorageAddress(st);
                int sz = _ctx.Layout.GetLayout(st.Type).StorageSize;
                _fn.MemCopy(dstAddr, paramVal, _fn.Icon(NcirType.Ptr, sz));
            }
            else if (st.IsRootSlot)
            {
                _fn.Store(paramVal, _fn.UseVar(_rootFrameVar!.Value), st.RootSlotIndex * 8, NcirMemFlags.NoTrap);
            }
            else if (st.IsStackSlot)
            {
                IntrinsicLowerer.EmitStoreTyped(_fn, st.Type, _fn.StackAddr(st.StackSlot), paramVal);
            }
        }

        // 4. Zero-initialize used locals (initlocals)
        for (int i = 0; i < _localTypes.Length; i++)
        {
            var st = _localStorage[i];
            if (st is null || st.IsRootSlot || st.IsMappedVf) continue; // unused or already zeroed in bulk!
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

        // 5. Cooperative GC safepoint poll at method entry in multithreaded builds
        if (_ctx.World.IsMultithreaded && !_isInlined)
        {
            EmitCooperativeSafepointPoll(null);
        }
    }

    private void EmitEpilogueFramesLeave()
    {
        if (_mappedVfVar.HasValue)
        {
            _fn.Call("value_frame_leave_mapped", false, _fn.UseVar(_mappedVfVar.Value));
        }
        if (_rootFrameVar.HasValue)
        {
            uint frame = _fn.UseVar(_rootFrameVar.Value);
            if (_ctx.World.IsMultithreaded)
            {
                _fn.Call("root_frame_leave", false, frame);
            }
            else
            {
                uint arena = _fn.GlobalAddr("root_frame_arena");
                uint begin = _fn.Load(NcirType.Ptr, arena, 24, NcirMemFlags.NoTrap);
                var bSlow = _fn.CreateBlock();
                var bFast = _fn.CreateBlock();
                var bDone = _fn.CreateBlock();
                _fn.BrIf(_fn.ICmp("eq", frame, begin), bSlow, bFast);

                _fn.SwitchToBlock(bFast);
                _fn.Store(frame, arena, 8, NcirMemFlags.NoTrap);
                _fn.Jump(bDone);

                _fn.SwitchToBlock(bSlow);
                _fn.Call("root_frame_leave", false, frame);
                _fn.Jump(bDone);

                _fn.SwitchToBlock(bDone);
            }
        }
        if (_stackTraceMethodId > 0)
        {
            _fn.Call("stack_trace_frame_leave", false, _fn.Icon(NcirType.I32, _stackTraceMethodId));
        }
    }

    private uint GetStorageAddress(VarStorage st)
    {
        if (st.IsRootSlot)
            return _fn.BinOp("i_add", _fn.UseVar(_rootFrameVar!.Value), _fn.Icon(NcirType.Ptr, st.RootSlotIndex * 8));
        if (st.IsMappedVf)
            return _fn.BinOp("i_add", _fn.UseVar(_mappedVfVar!.Value), _fn.Icon(NcirType.Ptr, st.VfOffset));
        if (st.IsStackSlot)
            return _fn.StackAddr(st.StackSlot);
        throw new InvalidOperationException("Cannot take address of pure SSA var");
    }

    private uint GetStructBufAddress(StructBuf buf) => buf.InMappedVf
        ? _fn.BinOp("i_add", _fn.UseVar(_mappedVfVar!.Value), _fn.Icon(NcirType.Ptr, buf.VfOffset))
        : _fn.StackAddr(buf.StackSlot);

    private uint EmitZeroScalar(NcirType ty) => ty switch
    {
        NcirType.F32 => _fn.F32Con(0),
        NcirType.F64 => _fn.F64Con(0),
        _ => _fn.Icon(ty, 0)
    };

    private List<TryGroup> GetExitedTryGroups(int fromOffset, int toOffset)
    {
        // Innermost to outermost TryGroups whose try block contains fromOffset and does NOT contain toOffset
        var result = new List<TryGroup>();
        foreach (var tg in _tryGroups)
        {
            if (fromOffset >= tg.TryOffset && fromOffset < tg.TryEnd &&
                !(toOffset >= tg.TryOffset && toOffset < tg.TryEnd))
            {
                result.Add(tg);
            }
        }
        return result;
    }

    private void EmitResumeAfterFinally(TryGroup completedGroup, int targetOffset, int fromOffset)
    {
        // Pop any enclosing outer TryGroups (strictly after completedGroup) exited by jumping to targetOffset
        bool seenCompleted = false;
        foreach (var outer in GetExitedTryGroups(completedGroup.TryOffset, targetOffset))
        {
            if (outer == completedGroup)
            {
                seenCompleted = true;
                continue;
            }
            if (!seenCompleted) continue;

            _fn.Call("netcrane_eh_pop", false, _fn.StackAddr(outer.EhNodeSlot));
            if (outer.HasFinally)
            {
                int targetIdx = outer.FinallyLeaveTargets.IndexOf(targetOffset);
                if (targetIdx < 0) { outer.FinallyLeaveTargets.Add(targetOffset); targetIdx = outer.FinallyLeaveTargets.Count - 1; }
                _fn.DefVar(outer.FinallyModeVar, _fn.Icon(NcirType.I32, 0));
                _fn.DefVar(outer.FinallyTargetVar, _fn.Icon(NcirType.I32, targetIdx));
                _fn.Jump(_ilOffsetToBlock[outer.FinallyClause!.Value.HandlerOffset]);
                return;
            }
        }
        EmitTransitionToOffset(targetOffset, new List<StackItem>(), fromOffset);
    }

    private bool IsInsideCatchHandler(int offset, out ExceptionRegion region)
    {
        foreach (var eh in _ehRegions)
        {
            if (eh.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter &&
                offset >= eh.HandlerOffset && offset < eh.HandlerOffset + eh.HandlerLength)
            {
                region = eh;
                return true;
            }
        }
        region = default;
        return false;
    }

    private void InvalidateFreshYoung(List<StackItem> stack)
    {
        _freshYoungLocals.Clear();
        for (int i = 0; i < stack.Count; i++)
        {
            var item = stack[i];
            if ((item.Hints & ValueHints.FreshYoung) != 0 && (item.Hints & ValueHints.StackAllocated) == 0)
            {
                stack[i] = item with { Hints = item.Hints & ~ValueHints.FreshYoung };
            }
        }
    }

    private void FlushLiveStackRoots(List<StackItem> stack, bool includeSsaRoots = true)
    {
        InvalidateFreshYoung(stack);
        if (!_rootFrameVar.HasValue) return;
        bool hasSsa = includeSsaRoots && _ssaRootVars.Count > 0;
        if (!hasSsa && stack.Count == 0) return;
        uint rf = _fn.UseVar(_rootFrameVar.Value);
        if (hasSsa)
        {
            for (int i = 0; i < _ssaRootVars.Count; i++)
            {
                var (ssaVar, slot) = _ssaRootVars[i];
                _fn.Store(_fn.UseVar(ssaVar), rf, slot * 8, NcirMemFlags.NoTrap);
            }
        }
        for (int i = 0; i < stack.Count; i++)
        {
            var t = stack[i].Type;
            if ((t.IsReferenceType || t.IsByRef) && (stack[i].Hints & ValueHints.StackAllocated) == 0)
            {
                _fn.Store(stack[i].Val, rf, (_tempRootBase + i) * 8, NcirMemFlags.NoTrap);
            }
        }
    }

    private void ReloadAndClearLiveStackRoots(List<StackItem> stack, bool includeSsaRoots = true)
    {
        if (!_rootFrameVar.HasValue) return;
        bool hasSsa = includeSsaRoots && _ssaRootVars.Count > 0;
        if (!hasSsa && stack.Count == 0) return;
        uint rf = _fn.UseVar(_rootFrameVar.Value);
        uint zero = _fn.Icon(NcirType.Ptr, 0);
        if (hasSsa)
        {
            for (int i = 0; i < _ssaRootVars.Count; i++)
            {
                var (ssaVar, slot) = _ssaRootVars[i];
                uint reloaded = _fn.Load(NcirType.Ptr, rf, slot * 8, NcirMemFlags.NoTrap);
                _fn.DefVar(ssaVar, reloaded);
                _fn.Store(zero, rf, slot * 8, NcirMemFlags.NoTrap);
            }
        }
        for (int i = 0; i < stack.Count; i++)
        {
            var t = stack[i].Type;
            if ((t.IsReferenceType || t.IsByRef) && (stack[i].Hints & ValueHints.StackAllocated) == 0)
            {
                uint reloaded = _fn.Load(NcirType.Ptr, rf, (_tempRootBase + i) * 8, NcirMemFlags.NoTrap);
                stack[i] = new StackItem(reloaded, t);
                _fn.Store(zero, rf, (_tempRootBase + i) * 8, NcirMemFlags.NoTrap);
            }
        }
    }

    private void FlushRootItems(StackItem[] items, int baseSlot)
    {
        if (!_rootFrameVar.HasValue || items.Length == 0) return;
        uint rf = _fn.UseVar(_rootFrameVar.Value);
        for (int i = 0; i < items.Length; i++)
        {
            var t = items[i].Type;
            if ((t.IsReferenceType || t.IsByRef) && (items[i].Hints & ValueHints.StackAllocated) == 0)
            {
                _fn.Store(items[i].Val, rf, (baseSlot + i) * 8, NcirMemFlags.NoTrap);
            }
        }
    }

    private void ReloadAndClearRootItems(StackItem[] items, int baseSlot)
    {
        if (!_rootFrameVar.HasValue || items.Length == 0) return;
        uint rf = _fn.UseVar(_rootFrameVar.Value);
        uint zero = _fn.Icon(NcirType.Ptr, 0);
        for (int i = 0; i < items.Length; i++)
        {
            var t = items[i].Type;
            if ((t.IsReferenceType || t.IsByRef) && (items[i].Hints & ValueHints.StackAllocated) == 0)
            {
                uint reloaded = _fn.Load(NcirType.Ptr, rf, (baseSlot + i) * 8, NcirMemFlags.NoTrap);
                items[i] = new StackItem(reloaded, t);
                _fn.Store(zero, rf, (baseSlot + i) * 8, NcirMemFlags.NoTrap);
            }
        }
    }

    private void EmitCooperativeSafepointPoll(List<StackItem>? stack)
    {
        List<(int StackIndex, uint TempVar)>? refSlots = null;
        if (stack is not null && stack.Count > 0 && _rootFrameVar.HasValue)
        {
            for (int i = 0; i < stack.Count; i++)
            {
                var t = stack[i].Type;
                if ((t.IsReferenceType || t.IsByRef) && (stack[i].Hints & ValueHints.StackAllocated) == 0)
                {
                    refSlots ??= new List<(int, uint)>();
                    uint tv = _fn.DeclareVar(NcirType.Ptr);
                    _fn.DefVar(tv, stack[i].Val);
                    refSlots.Add((i, tv));
                }
            }
        }

        uint flagAddr = _fn.GlobalAddr("netcrane_gc_stop_requested");
        uint flag = _fn.Load(NcirType.I32, flagAddr, 0, NcirMemFlags.NoTrap);
        var bSlow = _fn.CreateBlock();
        var bCont = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("ne", flag, _fn.Icon(NcirType.I32, 0)), bSlow, bCont);

        _fn.SwitchToBlock(bSlow);
        if (refSlots is not null)
        {
            uint rf = _fn.UseVar(_rootFrameVar!.Value);
            foreach (var (idx, tv) in refSlots)
            {
                _fn.Store(_fn.UseVar(tv), rf, (_tempRootBase + idx) * 8, NcirMemFlags.NoTrap);
            }
        }
        _fn.Call("netcrane_gc_safepoint_slow", false);
        if (refSlots is not null)
        {
            uint rf = _fn.UseVar(_rootFrameVar!.Value);
            uint zero = _fn.Icon(NcirType.Ptr, 0);
            foreach (var (idx, tv) in refSlots)
            {
                uint reloaded = _fn.Load(NcirType.Ptr, rf, (_tempRootBase + idx) * 8, NcirMemFlags.NoTrap);
                _fn.DefVar(tv, reloaded);
                _fn.Store(zero, rf, (_tempRootBase + idx) * 8, NcirMemFlags.NoTrap);
            }
        }
        _fn.Jump(bCont);

        _fn.SwitchToBlock(bCont);
        if (refSlots is not null && stack is not null)
        {
            foreach (var (idx, tv) in refSlots)
            {
                stack[idx] = new StackItem(_fn.UseVar(tv), stack[idx].Type);
            }
        }
    }

    private void EmitTransitionToOffset(int targetOffset, List<StackItem> stack, int fromOffset)
    {
        if (!_ilOffsetToBlock.TryGetValue(targetOffset, out var targetBlock))
        {
            _fn.Trap(31);
            return;
        }
        if (_ctx.World.IsMultithreaded && !_isInlined && fromOffset >= 0 && targetOffset <= fromOffset)
        {
            EmitCooperativeSafepointPoll(stack);
        }
        var dstVars = _entryStackVars[targetOffset];
        var dstTypes = _entryStackTypes[targetOffset];
        for (int i = 0; i < dstVars.Count && i < stack.Count; i++)
        {
            uint v = CoerceScalar(stack[i].Val, stack[i].Type, dstTypes[i]);
            _fn.DefVar(dstVars[i], v);
        }

        // Push EH node + _setjmp ONLY for TryGroups we are ENTERING from outside!
        // Loop back-edges inside a try block jumping back to TryOffset must NOT re-push the same node!
        if (_tryEntriesByOffset.TryGetValue(targetOffset, out var enteredGroups))
        {
            foreach (var tg in enteredGroups)
            {
                bool alreadyInside = fromOffset >= 0 && fromOffset >= tg.TryOffset && fromOffset < tg.TryEnd;
                if (!alreadyInside)
                {
                    uint nodeAddr = _fn.StackAddr(tg.EhNodeSlot);
                    uint envPtr = _fn.Call("netcrane_eh_push", true, nodeAddr)!.Value;
                    uint caught = OperatingSystem.IsWindows()
                        ? _fn.Call(CompilationContext.SetjmpSymbolName, true, envPtr, _fn.Icon(NcirType.Ptr, 0))!.Value
                        : _fn.Call(CompilationContext.SetjmpSymbolName, true, envPtr)!.Value;
                    var bContinue = _fn.CreateBlock();
                    _fn.BrIf(caught, tg.DispatchBlock, bContinue);
                    _fn.SwitchToBlock(bContinue);
                }
            }
        }

        _fn.Jump(targetBlock);
    }

    private void EmitIlBlock(int leader)
    {
        var blk = _ilOffsetToBlock[leader];
        _fn.SwitchToBlock(blk);
        _freshYoungLocals.Clear();

        // Reconstruct live evaluation stack from entry stack vars
        var stack = new List<StackItem>();
        var entryTypes = _entryStackTypes[leader];
        var entryVars = _entryStackVars[leader];
        for (int i = 0; i < entryTypes.Count; i++)
        {
            stack.Add(new StackItem(_fn.UseVar(entryVars[i]), entryTypes[i]));
        }

        var insts = _blockInsts[leader];
        TypeDesc? constrainedType = null;

        for (int idx = 0; idx < insts.Count; idx++)
        {
            if (_fn.CurrentBlock.IsTerminated) break;
            var ins = insts[idx];

            if (_peepholes.TryGetValue(ins.Offset, out var ph))
            {
                constrainedType = null;
                switch (ph.Kind)
                {
                    case PeepholeKind.TypeCompare:
                    case PeepholeKind.TypeProp:
                        stack.Add(new(_fn.Icon(NcirType.I32, ph.IntVal), _u.Int32Type));
                        break;
                    case PeepholeKind.BoxUnboxSame:
                    {
                        var top = Pop(stack);
                        stack.Add(new(top.Val, ph.TargetType!));
                        break;
                    }
                    case PeepholeKind.BoxBranch:
                    {
                        Pop(stack);
                        var brIns = insts[idx + 1];
                        if (ph.BranchTarget != brIns.NextOffset)
                            EmitTransitionToOffset(ph.BranchTarget, stack, brIns.Offset);
                        break;
                    }
                    case PeepholeKind.BoxNullCmp:
                        Pop(stack);
                        stack.Add(new(_fn.Icon(NcirType.I32, ph.IntVal), _u.Int32Type));
                        break;
                    case PeepholeKind.BoxPop:
                        Pop(stack);
                        break;
                    case PeepholeKind.ElideDefaultEqCmp:
                        stack.Add(new(_fn.Icon(NcirType.Ptr, 0), ph.TargetType!));
                        break;
                }
                idx += ph.SkipCount - 1;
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

            LowerInstruction(ins, stack, ref constrainedType);
        }

        // Fallthrough to next block if not terminated
        if (!_fn.CurrentBlock.IsTerminated)
        {
            int nextOff = insts[^1].NextOffset;
            if (_ilOffsetToBlock.ContainsKey(nextOff))
            {
                EmitTransitionToOffset(nextOff, stack, leader);
            }
            else
            {
                _fn.Trap(32);
            }
        }
    }

    private void EmitTryDispatchBlock(TryGroup tg)
    {
        _fn.SwitchToBlock(tg.DispatchBlock);
        uint exc = _fn.Call("exception_get_active", true)!.Value;
        // Root the active exception while checking clauses
        if (_rootFrameVar.HasValue)
            _fn.Store(exc, _fn.UseVar(_rootFrameVar.Value), _tempRootBase * 8);

        foreach (var clause in tg.Clauses)
        {
            if (clause.Kind == ExceptionRegionKind.Catch)
            {
                var cTy = !clause.CatchType.IsNil
                    ? _u.ResolveTypeEntity(_method.Assembly, clause.CatchType, _genCtx)
                    : _u.ExceptionType;
                int cTid = _ctx.TryGetTypeId(cTy);
                uint match = cTid == 0
                    ? _fn.Icon(NcirType.I32, 1)
                    : _fn.Call("is_assignable", true, exc, _fn.Icon(NcirType.I32, cTid))!.Value;

                var bEnterCatch = _fn.CreateBlock();
                var bNextClause = _fn.CreateBlock();
                _fn.BrIf(match, bEnterCatch, bNextClause);

                _fn.SwitchToBlock(bEnterCatch);
                var hVars = _entryStackVars[clause.HandlerOffset];
                if (hVars.Count > 0) _fn.DefVar(hVars[0], exc);
                _fn.Jump(_ilOffsetToBlock[clause.HandlerOffset]);

                _fn.SwitchToBlock(bNextClause);
            }
            else if (clause.Kind == ExceptionRegionKind.Filter)
            {
                var fVars = _entryStackVars[clause.FilterOffset];
                if (fVars.Count > 0) _fn.DefVar(fVars[0], exc);
                _fn.Jump(_ilOffsetToBlock[clause.FilterOffset]);

                _fn.SwitchToBlock(_filterRejectBlocks[clause.FilterOffset]);
                exc = _fn.Call("exception_get_active", true)!.Value;
                if (_rootFrameVar.HasValue)
                    _fn.Store(exc, _fn.UseVar(_rootFrameVar.Value), _tempRootBase * 8);
            }
            else if (clause.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault)
            {
                _fn.DefVar(tg.FinallyModeVar, _fn.Icon(NcirType.I32, 1)); // exceptional mode
                _fn.DefVar(tg.FinallyTargetVar, _fn.Icon(NcirType.I32, 0));
                _fn.Jump(_ilOffsetToBlock[clause.HandlerOffset]);
                return;
            }
        }

        // No clause matched: continue unwinding to enclosing handler
        _fn.Call("netcrane_rethrow_unwind", false);
        _fn.Trap(33);
    }

    private StackItem Pop(List<StackItem> stack)
    {
        var item = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return item;
    }

    private uint LoadVarStorage(VarStorage st)
    {
        if (st.Type.IsStruct) return GetStorageAddress(st);
        if (st.IsRootSlot) return _fn.Load(NcirType.Ptr, _fn.UseVar(_rootFrameVar!.Value), st.RootSlotIndex * 8, NcirMemFlags.NoTrap);
        if (st.IsStackSlot) return IntrinsicLowerer.EmitLoadTyped(_fn, st.Type, _fn.StackAddr(st.StackSlot));
        return _fn.UseVar(st.SsaVar);
    }

    private void StoreVarStorage(VarStorage st, StackItem val)
    {
        if (st.Type.IsStruct)
        {
            uint dst = GetStorageAddress(st);
            int sz = _ctx.Layout.GetLayout(st.Type).StorageSize;
            _fn.MemCopy(dst, val.Val, _fn.Icon(NcirType.Ptr, sz));
        }
        else if (st.IsRootSlot)
        {
            _fn.Store(CoerceScalar(val.Val, val.Type, st.Type), _fn.UseVar(_rootFrameVar!.Value), st.RootSlotIndex * 8, NcirMemFlags.NoTrap);
        }
        else if (st.IsStackSlot)
        {
            IntrinsicLowerer.EmitStoreTyped(_fn, st.Type, _fn.StackAddr(st.StackSlot), CoerceScalar(val.Val, val.Type, st.Type));
        }
        else
        {
            _fn.DefVar(st.SsaVar, CoerceScalar(val.Val, val.Type, st.Type));
        }
    }

    private StackItem LoadLocalWithHints(int index)
    {
        ValueHints hints = ValueHints.None;
        if (_freshYoungLocals.Contains(index)) hints |= ValueHints.FreshYoung;
        if (_escapeInfo is not null && _escapeInfo.StackOnlyLocals.Contains(index)) hints |= ValueHints.StackAllocated | ValueHints.FreshYoung;
        return new StackItem(LoadVarStorage(_localStorage[index]!), _localTypes[index], Hints: hints);
    }

    private void StoreLocalWithHints(int index, StackItem val)
    {
        StoreVarStorage(_localStorage[index]!, val);
        if ((val.Hints & (ValueHints.FreshYoung | ValueHints.StackAllocated)) != 0)
            _freshYoungLocals.Add(index);
        else
            _freshYoungLocals.Remove(index);
    }

    private uint CoerceScalar(uint val, TypeDesc fromTy, TypeDesc toTy)
    {
        var fromNc = CompilationContext.ToNcirScalarType(fromTy);
        var toNc = CompilationContext.ToNcirScalarType(toTy);
        if (fromNc == toNc) return val;
        if (fromNc == NcirType.I32 && toNc is NcirType.I64 or NcirType.Ptr)
        {
            bool unsigned = fromTy.Primitive is PrimitiveKind.Boolean or PrimitiveKind.Char or PrimitiveKind.Byte or PrimitiveKind.UInt16 or PrimitiveKind.UInt32;
            return _fn.Conv(unsigned ? "u_extend" : "s_extend", toNc, val);
        }
        if (fromNc is NcirType.I64 or NcirType.Ptr && toNc == NcirType.I32)
            return _fn.Conv("i_reduce", NcirType.I32, val);
        if (fromNc == NcirType.I64 && toNc == NcirType.Ptr) return val;
        if (fromNc == NcirType.Ptr && toNc == NcirType.I64) return val;
        if (fromNc == NcirType.F32 && toNc == NcirType.F64) return _fn.FPromote(val);
        if (fromNc == NcirType.F64 && toNc == NcirType.F32) return _fn.FDemote(val);
        return val;
    }

    private (uint A, uint B, TypeDesc ResTy) AlignBinaryOperands(StackItem a, StackItem b)
    {
        var resTy = MergeBinaryType(a.Type, b.Type);
        return (CoerceScalar(a.Val, a.Type, resTy), CoerceScalar(b.Val, b.Type, resTy), resTy);
    }

    private void LowerInstruction(IlInstruction ins, List<StackItem> stack, ref TypeDesc? constrainedType)
    {
        switch (ins.OpCode)
        {
            case IlOpCode.Nop:
            case IlOpCode.Break:
            case IlOpCode.Ckfinite:
                break;

            // --- Arguments & Locals ---
            case IlOpCode.Ldarg_0: stack.Add(new(_inlineFreshThisVal ?? LoadVarStorage(_argStorage[0]), _argTypes[0])); break;
            case IlOpCode.Ldarg_1: stack.Add(new(LoadVarStorage(_argStorage[1]), _argTypes[1])); break;
            case IlOpCode.Ldarg_2: stack.Add(new(LoadVarStorage(_argStorage[2]), _argTypes[2])); break;
            case IlOpCode.Ldarg_3: stack.Add(new(LoadVarStorage(_argStorage[3]), _argTypes[3])); break;
            case IlOpCode.Ldarg_S: case IlOpCode.Ldarg:
                stack.Add(new(ins.Int32Operand == 0 && _inlineFreshThisVal.HasValue
                    ? _inlineFreshThisVal.Value
                    : LoadVarStorage(_argStorage[ins.Int32Operand]), _argTypes[ins.Int32Operand])); break;
            case IlOpCode.Ldarga_S: case IlOpCode.Ldarga:
                stack.Add(new(GetStorageAddress(_argStorage[ins.Int32Operand]), _u.MakeByRef(_argTypes[ins.Int32Operand]))); break;
            case IlOpCode.Starg_S: case IlOpCode.Starg:
                StoreVarStorage(_argStorage[ins.Int32Operand], Pop(stack)); break;

            case IlOpCode.Ldloc_0: stack.Add(LoadLocalWithHints(0)); break;
            case IlOpCode.Ldloc_1: stack.Add(LoadLocalWithHints(1)); break;
            case IlOpCode.Ldloc_2: stack.Add(LoadLocalWithHints(2)); break;
            case IlOpCode.Ldloc_3: stack.Add(LoadLocalWithHints(3)); break;
            case IlOpCode.Ldloc_S: case IlOpCode.Ldloc:
                stack.Add(LoadLocalWithHints(ins.Int32Operand)); break;
            case IlOpCode.Ldloca_S: case IlOpCode.Ldloca:
                _freshYoungLocals.Remove(ins.Int32Operand);
                stack.Add(new(GetStorageAddress(_localStorage[ins.Int32Operand]!), _u.MakeByRef(_localTypes[ins.Int32Operand]))); break;
            case IlOpCode.Stloc_0: StoreLocalWithHints(0, Pop(stack)); break;
            case IlOpCode.Stloc_1: StoreLocalWithHints(1, Pop(stack)); break;
            case IlOpCode.Stloc_2: StoreLocalWithHints(2, Pop(stack)); break;
            case IlOpCode.Stloc_3: StoreLocalWithHints(3, Pop(stack)); break;
            case IlOpCode.Stloc_S: case IlOpCode.Stloc:
                StoreLocalWithHints(ins.Int32Operand, Pop(stack)); break;

            // --- Constants ---
            case IlOpCode.Ldnull: stack.Add(new(_fn.Icon(NcirType.Ptr, 0), _u.ObjectType, Hints: ValueHints.KnownNull)); break;
            case IlOpCode.Ldc_I4_M1: stack.Add(new(_fn.Icon(NcirType.I32, -1), _u.Int32Type, ConstInt: -1)); break;
            case IlOpCode.Ldc_I4_0: stack.Add(new(_fn.Icon(NcirType.I32, 0), _u.Int32Type, ConstInt: 0)); break;
            case IlOpCode.Ldc_I4_1: stack.Add(new(_fn.Icon(NcirType.I32, 1), _u.Int32Type, ConstInt: 1)); break;
            case IlOpCode.Ldc_I4_2: stack.Add(new(_fn.Icon(NcirType.I32, 2), _u.Int32Type, ConstInt: 2)); break;
            case IlOpCode.Ldc_I4_3: stack.Add(new(_fn.Icon(NcirType.I32, 3), _u.Int32Type, ConstInt: 3)); break;
            case IlOpCode.Ldc_I4_4: stack.Add(new(_fn.Icon(NcirType.I32, 4), _u.Int32Type, ConstInt: 4)); break;
            case IlOpCode.Ldc_I4_5: stack.Add(new(_fn.Icon(NcirType.I32, 5), _u.Int32Type, ConstInt: 5)); break;
            case IlOpCode.Ldc_I4_6: stack.Add(new(_fn.Icon(NcirType.I32, 6), _u.Int32Type, ConstInt: 6)); break;
            case IlOpCode.Ldc_I4_7: stack.Add(new(_fn.Icon(NcirType.I32, 7), _u.Int32Type, ConstInt: 7)); break;
            case IlOpCode.Ldc_I4_8: stack.Add(new(_fn.Icon(NcirType.I32, 8), _u.Int32Type, ConstInt: 8)); break;
            case IlOpCode.Ldc_I4_S: case IlOpCode.Ldc_I4:
                stack.Add(new(_fn.Icon(NcirType.I32, ins.Int32Operand), _u.Int32Type, ConstInt: ins.Int32Operand)); break;
            case IlOpCode.Ldc_I8:
                stack.Add(new(_fn.Icon(NcirType.I64, ins.Int64Operand), _u.Int64Type, ConstInt: ins.Int64Operand)); break;
            case IlOpCode.Ldc_R4:
                stack.Add(new(_fn.F32Con(ins.FloatOperand), _u.SingleType)); break;
            case IlOpCode.Ldc_R8:
                stack.Add(new(_fn.F64Con(ins.DoubleOperand), _u.DoubleType)); break;
            case IlOpCode.Ldstr:
            {
                string s = _method.Assembly.Reader.GetUserString(MetadataTokens.UserStringHandle(ins.Token));
                string sym = _ctx.InternStringLiteral(s);
                stack.Add(new(_fn.GlobalAddr(sym), _u.StringType, Hints: ValueHints.ImmortalStatic));
                break;
            }

            case IlOpCode.Dup: stack.Add(stack[^1]); break;
            case IlOpCode.Pop: Pop(stack); break;

            // --- Arithmetic & Bitwise ---
            case IlOpCode.Add:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                bool flt = rt.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
                stack.Add(new(_fn.BinOp(flt ? "f_add" : "i_add", va, vb), rt));
                break;
            }
            case IlOpCode.Sub:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                bool flt = rt.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
                stack.Add(new(_fn.BinOp(flt ? "f_sub" : "i_sub", va, vb), rt));
                break;
            }
            case IlOpCode.Mul:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                bool flt = rt.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
                stack.Add(new(_fn.BinOp(flt ? "f_mul" : "i_mul", va, vb), rt));
                break;
            }
            case IlOpCode.Div:
            case IlOpCode.Div_Un:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                bool flt = rt.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
                if (flt)
                {
                    stack.Add(new(_fn.BinOp("f_div", va, vb), rt));
                }
                else
                {
                    var nc = CompilationContext.ToNcirScalarType(rt);
                    EmitIntDivZeroAndOverflowCheck(va, vb, nc, signed: ins.OpCode == IlOpCode.Div, stack);
                    stack.Add(new(_fn.BinOp(ins.OpCode == IlOpCode.Div ? "s_div" : "u_div", va, vb), rt));
                }
                break;
            }
            case IlOpCode.Rem:
            case IlOpCode.Rem_Un:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                if (rt.Primitive == PrimitiveKind.Double)
                    stack.Add(new(_fn.Call("fmod", true, va, vb)!.Value, rt));
                else if (rt.Primitive == PrimitiveKind.Single)
                    stack.Add(new(_fn.Call("fmodf", true, va, vb)!.Value, rt));
                else
                {
                    var nc = CompilationContext.ToNcirScalarType(rt);
                    EmitIntDivZeroAndOverflowCheck(va, vb, nc, signed: ins.OpCode == IlOpCode.Rem, stack);
                    stack.Add(new(_fn.BinOp(ins.OpCode == IlOpCode.Rem ? "s_rem" : "u_rem", va, vb), rt));
                }
                break;
            }
            case IlOpCode.Add_Ovf: case IlOpCode.Add_Ovf_Un:
            case IlOpCode.Sub_Ovf: case IlOpCode.Sub_Ovf_Un:
            case IlOpCode.Mul_Ovf: case IlOpCode.Mul_Ovf_Un:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                string ovfOp = ins.OpCode switch
                {
                    IlOpCode.Add_Ovf => "s_add_ovf",
                    IlOpCode.Add_Ovf_Un => "u_add_ovf",
                    IlOpCode.Sub_Ovf => "s_sub_ovf",
                    IlOpCode.Sub_Ovf_Un => "u_sub_ovf",
                    IlOpCode.Mul_Ovf => "s_mul_ovf",
                    IlOpCode.Mul_Ovf_Un => "u_mul_ovf",
                    _ => "s_add_ovf"
                };
                var (res, ovf) = _fn.OvfOp(ovfOp, va, vb);
                var bOvf = _fn.CreateBlock();
                var bOk = _fn.CreateBlock();
                _fn.BrIf(ovf, bOvf, bOk);
                _fn.SwitchToBlock(bOvf);
                FlushLiveStackRoots(stack);
                _fn.Call(_ctx.GetColdThrowHelper("System.OverflowException"), false);
                _fn.Trap(34);
                _fn.SwitchToBlock(bOk);
                stack.Add(new(res, rt));
                break;
            }
            case IlOpCode.And:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                stack.Add(new(_fn.BinOp("band", va, vb), rt));
                break;
            }
            case IlOpCode.Or:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                stack.Add(new(_fn.BinOp("bor", va, vb), rt));
                break;
            }
            case IlOpCode.Xor:
            {
                var b = Pop(stack); var a = Pop(stack);
                var (va, vb, rt) = AlignBinaryOperands(a, b);
                stack.Add(new(_fn.BinOp("bxor", va, vb), rt));
                break;
            }
            case IlOpCode.Shl: case IlOpCode.Shr: case IlOpCode.Shr_Un:
            {
                var amt = Pop(stack); var a = Pop(stack);
                var aNc = CompilationContext.ToNcirScalarType(a.Type);
                uint vAmt = CoerceScalar(amt.Val, amt.Type, a.Type);
                string sop = ins.OpCode == IlOpCode.Shl ? "ishl" : (ins.OpCode == IlOpCode.Shr ? "s_shr" : "u_shr");
                stack.Add(new(_fn.BinOp(sop, a.Val, vAmt), a.Type));
                break;
            }
            case IlOpCode.Neg:
            {
                var a = Pop(stack);
                bool flt = a.Type.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
                stack.Add(new(_fn.UnOp(flt ? "f_neg" : "i_neg", a.Val), a.Type));
                break;
            }
            case IlOpCode.Not:
            {
                var a = Pop(stack);
                stack.Add(new(_fn.UnOp("bnot", a.Val), a.Type));
                break;
            }

            // --- Comparisons ---
            case IlOpCode.Ceq: case IlOpCode.Cgt: case IlOpCode.Cgt_Un: case IlOpCode.Clt: case IlOpCode.Clt_Un:
            {
                var b = Pop(stack); var a = Pop(stack);
                uint cmp = EmitComparison(ins.OpCode, a, b);
                stack.Add(new(cmp, _u.Int32Type));
                break;
            }

            // --- Conversions ---
            case IlOpCode.Conv_I1: case IlOpCode.Conv_I2: case IlOpCode.Conv_I4:
            case IlOpCode.Conv_U1: case IlOpCode.Conv_U2: case IlOpCode.Conv_U4:
            case IlOpCode.Conv_I8: case IlOpCode.Conv_U8:
            case IlOpCode.Conv_I: case IlOpCode.Conv_U:
            case IlOpCode.Conv_R4: case IlOpCode.Conv_R8: case IlOpCode.Conv_R_Un:
            case IlOpCode.Conv_Ovf_I1: case IlOpCode.Conv_Ovf_I2: case IlOpCode.Conv_Ovf_I4: case IlOpCode.Conv_Ovf_I8:
            case IlOpCode.Conv_Ovf_U1: case IlOpCode.Conv_Ovf_U2: case IlOpCode.Conv_Ovf_U4: case IlOpCode.Conv_Ovf_U8:
            case IlOpCode.Conv_Ovf_I: case IlOpCode.Conv_Ovf_U:
            case IlOpCode.Conv_Ovf_I1_Un: case IlOpCode.Conv_Ovf_I2_Un: case IlOpCode.Conv_Ovf_I4_Un: case IlOpCode.Conv_Ovf_I8_Un:
            case IlOpCode.Conv_Ovf_U1_Un: case IlOpCode.Conv_Ovf_U2_Un: case IlOpCode.Conv_Ovf_U4_Un: case IlOpCode.Conv_Ovf_U8_Un:
            case IlOpCode.Conv_Ovf_I_Un: case IlOpCode.Conv_Ovf_U_Un:
            {
                var src = Pop(stack);
                stack.Add(EmitConversion(ins.OpCode, src));
                break;
            }

            // --- Branches & Control Flow ---
            case IlOpCode.Br: case IlOpCode.Br_S:
                EmitTransitionToOffset(ins.BranchTarget, stack, ins.Offset);
                break;

            case IlOpCode.Brfalse: case IlOpCode.Brfalse_S:
            case IlOpCode.Brtrue: case IlOpCode.Brtrue_S:
            {
                var c = Pop(stack);
                if (_trimInfo is not null && _trimInfo.ForcedBranches.TryGetValue(ins.Offset, out int forced1))
                {
                    if (forced1 != ins.NextOffset) EmitTransitionToOffset(forced1, stack, ins.Offset);
                    break;
                }
                var cNc = CompilationContext.ToNcirScalarType(c.Type);
                uint cond = _fn.ICmp(ins.OpCode is IlOpCode.Brtrue or IlOpCode.Brtrue_S ? "ne" : "eq", c.Val, _fn.Icon(cNc, 0));
                var bTrue = _fn.CreateBlock();
                var bFalse = _fn.CreateBlock();
                _fn.BrIf(cond, bTrue, bFalse);

                _fn.SwitchToBlock(bTrue);
                EmitTransitionToOffset(ins.BranchTarget, stack, ins.Offset);

                _fn.SwitchToBlock(bFalse);
                break;
            }

            case IlOpCode.Beq: case IlOpCode.Beq_S: case IlOpCode.Bge: case IlOpCode.Bge_S:
            case IlOpCode.Bgt: case IlOpCode.Bgt_S: case IlOpCode.Ble: case IlOpCode.Ble_S:
            case IlOpCode.Blt: case IlOpCode.Blt_S: case IlOpCode.Bne_Un: case IlOpCode.Bne_Un_S:
            case IlOpCode.Bge_Un: case IlOpCode.Bge_Un_S: case IlOpCode.Bgt_Un: case IlOpCode.Bgt_Un_S:
            case IlOpCode.Ble_Un: case IlOpCode.Ble_Un_S: case IlOpCode.Blt_Un: case IlOpCode.Blt_Un_S:
            {
                var b = Pop(stack); var a = Pop(stack);
                if (_trimInfo is not null && _trimInfo.ForcedBranches.TryGetValue(ins.Offset, out int forced2))
                {
                    if (forced2 != ins.NextOffset) EmitTransitionToOffset(forced2, stack, ins.Offset);
                    break;
                }
                uint cond = EmitBranchComparison(ins.OpCode, a, b);
                var bTrue = _fn.CreateBlock();
                var bFalse = _fn.CreateBlock();
                _fn.BrIf(cond, bTrue, bFalse);

                _fn.SwitchToBlock(bTrue);
                EmitTransitionToOffset(ins.BranchTarget, stack, ins.Offset);

                _fn.SwitchToBlock(bFalse);
                break;
            }

            case IlOpCode.Switch:
            {
                var idxVal = Pop(stack);
                var bDefault = _fn.CreateBlock();
                var caseBlocks = new int[ins.SwitchTargets!.Length];
                for (int i = 0; i < ins.SwitchTargets.Length; i++)
                {
                    var cb = _fn.CreateBlock();
                    caseBlocks[i] = cb.Id;
                }
                _fn.BrTable(CoerceScalar(idxVal.Val, idxVal.Type, _u.Int32Type), bDefault, caseBlocks);
                for (int i = 0; i < ins.SwitchTargets.Length; i++)
                {
                    _fn.SwitchToBlock(_fn.Blocks[caseBlocks[i]]);
                    EmitTransitionToOffset(ins.SwitchTargets[i], stack, ins.Offset);
                }
                _fn.SwitchToBlock(bDefault);
                break;
            }

            case IlOpCode.Leave: case IlOpCode.Leave_S:
            {
                stack.Clear();
                int target = ins.BranchTarget;
                // If leaving a catch handler, end_catch
                if (IsInsideCatchHandler(ins.Offset, out var catchReg) &&
                    !(target >= catchReg.HandlerOffset && target < catchReg.HandlerOffset + catchReg.HandlerLength))
                {
                    _fn.Call("end_catch", false);
                }

                // Pop EH nodes for any try bodies we are exiting, and invoke innermost finally if any
                var exited = GetExitedTryGroups(ins.Offset, target);
                foreach (var tg in exited)
                {
                    _fn.Call("netcrane_eh_pop", false, _fn.StackAddr(tg.EhNodeSlot));
                    if (tg.HasFinally)
                    {
                        int targetIdx = tg.FinallyLeaveTargets.IndexOf(target);
                        if (targetIdx < 0) { tg.FinallyLeaveTargets.Add(target); targetIdx = tg.FinallyLeaveTargets.Count - 1; }
                        _fn.DefVar(tg.FinallyModeVar, _fn.Icon(NcirType.I32, 0));
                        _fn.DefVar(tg.FinallyTargetVar, _fn.Icon(NcirType.I32, targetIdx));
                        _fn.Jump(_ilOffsetToBlock[tg.FinallyClause!.Value.HandlerOffset]);
                        return;
                    }
                }
                EmitTransitionToOffset(target, stack, ins.Offset);
                break;
            }

            case IlOpCode.Endfinally:
            {
                // Find the TryGroup whose finally/fault handler contains this offset
                var tg = _tryGroups.FirstOrDefault(g =>
                    g.FinallyClause is { } fc && ins.Offset >= fc.HandlerOffset && ins.Offset < fc.HandlerOffset + fc.HandlerLength);
                if (tg is null)
                {
                    _fn.Trap(35);
                    break;
                }
                if (tg.FinallyClause!.Value.Kind == ExceptionRegionKind.Fault)
                {
                    _fn.Call("netcrane_rethrow_unwind", false);
                    _fn.Trap(36);
                    break;
                }
                var bUnwind = _fn.CreateBlock();
                var bNormal = _fn.CreateBlock();
                _fn.BrIf(_fn.UseVar(tg.FinallyModeVar), bUnwind, bNormal);

                _fn.SwitchToBlock(bUnwind);
                _fn.Call("netcrane_rethrow_unwind", false);
                _fn.Trap(36);

                _fn.SwitchToBlock(bNormal);
                if (tg.FinallyLeaveTargets.Count == 0)
                {
                    _fn.Trap(37);
                }
                else if (tg.FinallyLeaveTargets.Count == 1)
                {
                    EmitResumeAfterFinally(tg, tg.FinallyLeaveTargets[0], ins.Offset);
                }
                else
                {
                    var defBlk = _fn.CreateBlock();
                    var targetBlks = new NcirBlock[tg.FinallyLeaveTargets.Count];
                    for (int i = 0; i < targetBlks.Length; i++) targetBlks[i] = _fn.CreateBlock();
                    _fn.BrTable(_fn.UseVar(tg.FinallyTargetVar), defBlk, targetBlks.Select(b => b.Id).ToArray());
                    for (int i = 0; i < targetBlks.Length; i++)
                    {
                        _fn.SwitchToBlock(targetBlks[i]);
                        EmitResumeAfterFinally(tg, tg.FinallyLeaveTargets[i], ins.Offset);
                    }
                    _fn.SwitchToBlock(defBlk);
                    _fn.Trap(38);
                }
                break;
            }

            case IlOpCode.Endfilter:
            {
                var res = Pop(stack);
                var filterReg = _ehRegions.FirstOrDefault(r =>
                    r.Kind == ExceptionRegionKind.Filter &&
                    ins.Offset >= r.FilterOffset && ins.Offset < r.HandlerOffset);
                if (filterReg.HandlerLength == 0)
                {
                    _fn.Trap(39);
                    break;
                }
                uint cond = _fn.ICmp("ne", CoerceScalar(res.Val, res.Type, _u.Int32Type), _fn.Icon(NcirType.I32, 0));
                var bAccept = _fn.CreateBlock();
                var bReject = _filterRejectBlocks[filterReg.FilterOffset];
                _fn.BrIf(cond, bAccept, bReject);

                _fn.SwitchToBlock(bAccept);
                uint exc = _fn.Call("exception_get_active", true)!.Value;
                var hVars = _entryStackVars[filterReg.HandlerOffset];
                if (hVars.Count > 0) _fn.DefVar(hVars[0], exc);
                _fn.Jump(_ilOffsetToBlock[filterReg.HandlerOffset]);
                break;
            }

            case IlOpCode.Throw:
            {
                var exc = Pop(stack);
                EmitNullCheck(exc.Val, stack);
                FlushLiveStackRoots(stack);
                _fn.Call("netcrane_throw", false, exc.Val);
                _fn.Trap(39);
                break;
            }

            case IlOpCode.Rethrow:
            {
                uint exc = _fn.Call("exception_get_active", true)!.Value;
                _fn.Call("netcrane_rethrow", false, exc);
                _fn.Trap(40);
                break;
            }

            case IlOpCode.Ret:
            {
                if (_isInlined)
                {
                    if (_method.ReturnType.Primitive == PrimitiveKind.Void)
                    {
                        _fn.Jump(_inlineReturnBlock!);
                    }
                    else if (_method.ReturnType.IsStruct)
                    {
                        var retVal = Pop(stack);
                        int sz = _ctx.Layout.GetLayout(_method.ReturnType).StorageSize;
                        _fn.MemCopy(_inlineSretAddr!.Value, retVal.Val, _fn.Icon(NcirType.Ptr, sz));
                        _fn.Jump(_inlineReturnBlock!);
                    }
                    else
                    {
                        var retVal = Pop(stack);
                        uint rv = CoerceScalar(retVal.Val, retVal.Type, _method.ReturnType);
                        _fn.DefVar(_inlineReturnVar!.Value, rv);
                        _fn.Jump(_inlineReturnBlock!);
                    }
                    break;
                }
                if (_method.ReturnType.Primitive == PrimitiveKind.Void)
                {
                    EmitEpilogueFramesLeave();
                    _fn.Return();
                }
                else if (_method.ReturnType.IsStruct)
                {
                    var retVal = Pop(stack);
                    int sz = _ctx.Layout.GetLayout(_method.ReturnType).StorageSize;
                    _fn.MemCopy(_fn.UseVar(_sretVar!.Value), retVal.Val, _fn.Icon(NcirType.Ptr, sz));
                    EmitEpilogueFramesLeave();
                    _fn.Return();
                }
                else
                {
                    var retVal = Pop(stack);
                    uint rv = CoerceScalar(retVal.Val, retVal.Type, _method.ReturnType);
                    EmitEpilogueFramesLeave();
                    _fn.Return(rv);
                }
                break;
            }

            // --- Indirect Loads & Stores ---
            case IlOpCode.Ldind_I1: stack.Add(new(_fn.SLoad8(NcirType.I32, Pop(stack).Val), _u.Int32Type)); break;
            case IlOpCode.Ldind_U1: stack.Add(new(_fn.ULoad8(NcirType.I32, Pop(stack).Val), _u.Int32Type)); break;
            case IlOpCode.Ldind_I2: stack.Add(new(_fn.SLoad16(NcirType.I32, Pop(stack).Val), _u.Int32Type)); break;
            case IlOpCode.Ldind_U2: stack.Add(new(_fn.ULoad16(NcirType.I32, Pop(stack).Val), _u.Int32Type)); break;
            case IlOpCode.Ldind_I4: stack.Add(new(_fn.Load(NcirType.I32, Pop(stack).Val), _u.Int32Type)); break;
            case IlOpCode.Ldind_U4: stack.Add(new(_fn.Load(NcirType.I32, Pop(stack).Val), _u.Int32Type)); break;
            case IlOpCode.Ldind_I8: stack.Add(new(_fn.Load(NcirType.I64, Pop(stack).Val), _u.Int64Type)); break;
            case IlOpCode.Ldind_I: stack.Add(new(_fn.Load(NcirType.Ptr, Pop(stack).Val), _u.IntPtrType)); break;
            case IlOpCode.Ldind_R4: stack.Add(new(_fn.Load(NcirType.F32, Pop(stack).Val), _u.SingleType)); break;
            case IlOpCode.Ldind_R8: stack.Add(new(_fn.Load(NcirType.F64, Pop(stack).Val), _u.DoubleType)); break;
            case IlOpCode.Ldind_Ref: stack.Add(new(_fn.Load(NcirType.Ptr, Pop(stack).Val), _u.ObjectType)); break;

            case IlOpCode.Stind_I1: { var v = Pop(stack); var a = Pop(stack); _fn.Store8(v.Val, a.Val); break; }
            case IlOpCode.Stind_I2: { var v = Pop(stack); var a = Pop(stack); _fn.Store16(v.Val, a.Val); break; }
            case IlOpCode.Stind_I4: { var v = Pop(stack); var a = Pop(stack); _fn.Store32(v.Val, a.Val); break; }
            case IlOpCode.Stind_I8: { var v = Pop(stack); var a = Pop(stack); _fn.Store(CoerceScalar(v.Val, v.Type, _u.Int64Type), a.Val); break; }
            case IlOpCode.Stind_I: { var v = Pop(stack); var a = Pop(stack); _fn.Store(CoerceScalar(v.Val, v.Type, _u.IntPtrType), a.Val); break; }
            case IlOpCode.Stind_R4: { var v = Pop(stack); var a = Pop(stack); _fn.Store(CoerceScalar(v.Val, v.Type, _u.SingleType), a.Val); break; }
            case IlOpCode.Stind_R8: { var v = Pop(stack); var a = Pop(stack); _fn.Store(CoerceScalar(v.Val, v.Type, _u.DoubleType), a.Val); break; }
            case IlOpCode.Stind_Ref:
            {
                var v = Pop(stack); var a = Pop(stack);
                _fn.Store(v.Val, a.Val);
                if (_ctx.EmitWriteBarriers) CompilationContext.EmitInlineWriteBarrier(_ctx, _fn, a.Val);
                break;
            }

            case IlOpCode.Ldobj:
            {
                var addr = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (t.IsStruct)
                {
                    var buf = _tempStructBufs[ins.Offset];
                    uint dst = GetStructBufAddress(buf);
                    _fn.MemCopy(dst, addr.Val, _fn.Icon(NcirType.Ptr, buf.Size));
                    stack.Add(new(dst, t));
                }
                else
                {
                    stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, t, addr.Val), t));
                }
                break;
            }
            case IlOpCode.Stobj:
            {
                var val = Pop(stack); var addr = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (t.IsStruct)
                {
                    var l = _ctx.Layout.GetLayout(t);
                    _fn.MemCopy(addr.Val, val.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                    if (_ctx.EmitWriteBarriers && l.ValueContainsReferences)
                        _fn.Call("record_reference_writes", false, addr.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                }
                else
                {
                    IntrinsicLowerer.EmitStoreTyped(_fn, t, addr.Val, CoerceScalar(val.Val, val.Type, t));
                    if (_ctx.EmitWriteBarriers && (t.IsReferenceType || t.IsByRef))
                        CompilationContext.EmitInlineWriteBarrier(_ctx, _fn, addr.Val);
                }
                break;
            }
            case IlOpCode.Cpobj:
            {
                var src = Pop(stack); var dst = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                var l = _ctx.Layout.GetLayout(t);
                _fn.MemCopy(dst.Val, src.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                if (_ctx.EmitWriteBarriers && IntrinsicLowerer.TypeContainsRefs(_ctx, t))
                    _fn.Call("record_reference_writes", false, dst.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                break;
            }
            case IlOpCode.Initobj:
            {
                var addr = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                int sz = _ctx.Layout.GetLayout(t).StorageSize;
                _fn.MemSet(addr.Val, _fn.Icon(NcirType.I32, 0), _fn.Icon(NcirType.Ptr, sz));
                break;
            }
            case IlOpCode.Cpblk:
            {
                var len = Pop(stack); var src = Pop(stack); var dst = Pop(stack);
                _fn.Call("netcrane_memmove", false, dst.Val, src.Val, CoerceScalar(len.Val, len.Type, _u.IntPtrType));
                break;
            }
            case IlOpCode.Initblk:
            {
                var len = Pop(stack); var val = Pop(stack); var dst = Pop(stack);
                _fn.MemSet(dst.Val, val.Val, CoerceScalar(len.Val, len.Type, _u.IntPtrType));
                break;
            }
            case IlOpCode.Localloc:
            {
                var sz = Pop(stack);
                // Allocate unmanaged stack-like scratch via native_alloc (or value_frame_enter so it auto-rewinds on return/unwind!)
                uint byteCount = CoerceScalar(sz.Val, sz.Type, _u.IntPtrType);
                uint ptr = _fn.Call("value_frame_enter", true, byteCount)!.Value;
                _fn.MemSet(ptr, _fn.Icon(NcirType.I32, 0), byteCount);
                stack.Add(new(ptr, _u.IntPtrType));
                break;
            }

            // --- Fields ---
            case IlOpCode.Ldfld:
            {
                var obj = Pop(stack);
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (!fld.DeclaringType.IsValueType) EmitNullCheck(obj.Val, stack);
                int off = _ctx.Layout.GetLayout(fld.DeclaringType).GetFieldOffset(fld);
                if (fld.FieldType.IsStruct)
                {
                    var buf = _tempStructBufs[ins.Offset];
                    uint dst = GetStructBufAddress(buf);
                    uint src = off == 0 ? obj.Val : _fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, off));
                    _fn.MemCopy(dst, src, _fn.Icon(NcirType.Ptr, buf.Size));
                    stack.Add(new(dst, fld.FieldType));
                }
                else
                {
                    stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, fld.FieldType, obj.Val, off), fld.FieldType));
                }
                break;
            }
            case IlOpCode.Ldflda:
            {
                var obj = Pop(stack);
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (!fld.DeclaringType.IsValueType) EmitNullCheck(obj.Val, stack);
                int off = _ctx.Layout.GetLayout(fld.DeclaringType).GetFieldOffset(fld);
                uint addr = off == 0 ? obj.Val : _fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, off));
                stack.Add(new(addr, _u.MakeByRef(fld.FieldType)));
                break;
            }
            case IlOpCode.Stfld:
            {
                var val = Pop(stack); var obj = Pop(stack);
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                bool objIsStack = (obj.Hints & ValueHints.StackAllocated) != 0;
                if (!fld.DeclaringType.IsValueType && !objIsStack) EmitNullCheck(obj.Val, stack);
                int off = _ctx.Layout.GetLayout(fld.DeclaringType).GetFieldOffset(fld);
                bool elideBarrier = (_inlineFreshThisVal.HasValue && obj.Val == _inlineFreshThisVal.Value) ||
                    (obj.Hints & (ValueHints.FreshYoung | ValueHints.StackAllocated)) != 0;
                if (fld.FieldType.IsStruct)
                {
                    uint slotAddr = off == 0 ? obj.Val : _fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, off));
                    var l = _ctx.Layout.GetLayout(fld.FieldType);
                    _fn.MemCopy(slotAddr, val.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                    if (_ctx.EmitWriteBarriers && l.ValueContainsReferences && !elideBarrier)
                        _fn.Call("record_reference_writes", false, slotAddr, _fn.Icon(NcirType.Ptr, l.StorageSize));
                }
                else
                {
                    IntrinsicLowerer.EmitStoreTyped(_fn, fld.FieldType, obj.Val, CoerceScalar(val.Val, val.Type, fld.FieldType), off);
                    bool valNeedsBarrier = (val.Hints & (ValueHints.KnownNull | ValueHints.ImmortalStatic)) == 0;
                    if (_ctx.EmitWriteBarriers && (fld.FieldType.IsReferenceType || fld.FieldType.IsByRef) && !elideBarrier && valNeedsBarrier)
                    {
                        uint slotAddr = off == 0 ? obj.Val : _fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, off));
                        CompilationContext.EmitInlineWriteBarrier(_ctx, _fn, slotAddr);
                    }
                }
                break;
            }
            case IlOpCode.Ldsfld:
            {
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                uint addr;
                if (_canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out var sfSlot))
                {
                    addr = EmitLoadCanonDictSlotPtr(sfSlot.LocalSlotIndex);
                }
                else
                {
                    if (CompileTimeConstants.TryEvalConstantStaticField(fld, out var constFld))
                    {
                        stack.Add(new(_fn.Icon(NcirType.I32, constFld.IntValue), fld.FieldType));
                        break;
                    }
                    EmitCctorGuardIfNeeded(fld.DeclaringType, stack);
                    string sym = _ctx.EnsureStaticField(fld);
                    addr = _fn.GlobalAddr(sym);
                }
                if (fld.FieldType.IsStruct)
                {
                    var buf = _tempStructBufs[ins.Offset];
                    uint dst = GetStructBufAddress(buf);
                    _fn.MemCopy(dst, addr, _fn.Icon(NcirType.Ptr, buf.Size));
                    stack.Add(new(dst, fld.FieldType));
                }
                else
                {
                    stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, fld.FieldType, addr), fld.FieldType));
                }
                break;
            }
            case IlOpCode.Ldsflda:
            {
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                uint addr;
                if (_canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out var sfSlot))
                {
                    addr = EmitLoadCanonDictSlotPtr(sfSlot.LocalSlotIndex);
                }
                else
                {
                    EmitCctorGuardIfNeeded(fld.DeclaringType, stack);
                    string sym = _ctx.EnsureStaticField(fld);
                    addr = _fn.GlobalAddr(sym);
                }
                stack.Add(new(addr, _u.MakeByRef(fld.FieldType)));
                break;
            }
            case IlOpCode.Stsfld:
            {
                var fld = _u.ResolveFieldEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                bool hasCanonSlot = _canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out _);
                if (!hasCanonSlot) EmitCctorGuardIfNeeded(fld.DeclaringType, stack);
                var val = Pop(stack);
                uint addr = hasCanonSlot
                    ? EmitLoadCanonDictSlotPtr(_canonGroup!.DictSlotsByOffset[ins.Offset].LocalSlotIndex)
                    : _fn.GlobalAddr(_ctx.EnsureStaticField(fld));
                if (fld.FieldType.IsStruct)
                {
                    var l = _ctx.Layout.GetLayout(fld.FieldType);
                    _fn.MemCopy(addr, val.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                }
                else
                {
                    IntrinsicLowerer.EmitStoreTyped(_fn, fld.FieldType, addr, CoerceScalar(val.Val, val.Type, fld.FieldType));
                }
                break;
            }

            // --- Arrays ---
            case IlOpCode.Newarr:
            {
                var lenItem = Pop(stack);
                var el = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                var arrTy = _u.MakeSzArray(el);
                CanonDictSlot? arrDictSlot = null;
                bool hasCanonArr = _canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out arrDictSlot);
                uint arrTidVal = hasCanonArr
                    ? EmitLoadCanonDictSlotU32(arrDictSlot!.LocalSlotIndex)
                    : _fn.Icon(NcirType.I32, _ctx.GetTypeId(arrTy));
                uint elTidVal = hasCanonArr
                    ? EmitLoadCanonDictSlotU32(arrDictSlot!.LocalSlotIndex + 1)
                    : _fn.Icon(NcirType.I32, _ctx.GetTypeId(el));
                int elSz = el.IsValueType ? _ctx.Layout.GetLayout(el).StorageSize : TargetLayoutEngine.PointerSize;

                // Inline bump-run fast path for small fixed-length arrays (bytes < 256 -> zero runtime call, zero root spills!)
                if (_ctx.HasInlineAllocationRuns && lenItem.ConstInt is >= 0 and <= 224)
                {
                    int constLen = (int)lenItem.ConstInt.Value;
                    int bytes = TargetLayoutEngine.ArrayInlineDataOffset + constLen * elSz +
                        (constLen == 0 ? TargetLayoutEngine.PointerSize : 0);
                    int overhead = _ctx.Gc == GcKind.Compact ? 8 : 1;
                    int slot = (bytes + overhead + 15) & ~15;
                    if (bytes < 256 && slot <= 256)
                    {
                        bool containsRefs = constLen > 0 && (!el.IsValueType || _ctx.Layout.GetLayout(el).ValueContainsReferences);
                        int runIndex = (slot / 16 - 1) * 2 + (containsRefs ? 1 : 0);
                        int byteOffset = runIndex * 16;

                        uint arrVar = _fn.DeclareVar(NcirType.Ptr);
                        uint[]? stackVars = null;
                        for (int si = 0; si < stack.Count; si++)
                        {
                            if ((stack[si].Type.IsReferenceType || stack[si].Type.IsByRef) &&
                                (stack[si].Hints & ValueHints.StackAllocated) == 0)
                            {
                                stackVars ??= new uint[stack.Count];
                                uint v = _fn.DeclareVar(NcirType.Ptr);
                                _fn.DefVar(v, stack[si].Val);
                                stackVars[si] = v;
                            }
                        }

                        uint runsPtr = _fn.Load(NcirType.Ptr, _fn.GlobalAddr("collector_allocation_runs"), 0, NcirMemFlags.NoTrap);
                        uint cur = _fn.Load(NcirType.Ptr, runsPtr, byteOffset, NcirMemFlags.NoTrap);
                        uint end = _fn.Load(NcirType.Ptr, runsPtr, byteOffset + 8, NcirMemFlags.NoTrap);
                        uint avail = _fn.BinOp("i_sub", end, cur);

                        var bFast = _fn.CreateBlock();
                        var bSlow = _fn.CreateBlock();
                        var bDone = _fn.CreateBlock();
                        _fn.BrIf(_fn.ICmp("uge", avail, _fn.Icon(NcirType.Ptr, slot)), bFast, bSlow);

                        // Fast path: bump run cursor and write array header (elements are pre-zeroed by run allocator)
                        _fn.SwitchToBlock(bFast);
                        _fn.Store(_fn.BinOp("i_add", cur, _fn.Icon(NcirType.Ptr, slot)), runsPtr, byteOffset, NcirMemFlags.NoTrap);
                        _fn.Store32(arrTidVal, cur, 0, NcirMemFlags.NoTrap);
                        _fn.Store32(_fn.Icon(NcirType.I32, constLen), cur, TargetLayoutEngine.ArrayLengthOffset, NcirMemFlags.NoTrap);
                        _fn.Store(_fn.BinOp("i_add", cur, _fn.Icon(NcirType.Ptr, TargetLayoutEngine.ArrayInlineDataOffset)),
                            cur, TargetLayoutEngine.ArrayDataPointerOffset, NcirMemFlags.NoTrap);
                        _fn.Store32(elTidVal, cur, TargetLayoutEngine.ArrayElementTypeIdOffset, NcirMemFlags.NoTrap);
                        _fn.DefVar(arrVar, cur);
                        _fn.Jump(bDone);

                        // Cold slow path: flush live roots, call runtime array allocator, reload roots
                        _fn.SwitchToBlock(bSlow);
                        FlushLiveStackRoots(stack);
                        uint slowArr = el.IsValueType
                            ? _fn.Call("allocate_value_array", true, _fn.Icon(NcirType.I32, constLen),
                                arrTidVal, elTidVal, _fn.Icon(NcirType.I32, elSz))!.Value
                            : _fn.Call("allocate_reference_array", true, _fn.Icon(NcirType.I32, constLen),
                                arrTidVal, elTidVal)!.Value;
                        var bOomFast = _fn.CreateBlock();
                        var bSlowOk = _fn.CreateBlock();
                        _fn.BrIf(_fn.ICmp("eq", slowArr, _fn.Icon(NcirType.Ptr, 0)), bOomFast, bSlowOk);
                        _fn.SwitchToBlock(bOomFast);
                        _fn.Call(_ctx.GetColdThrowHelper("System.OutOfMemoryException"), false);
                        _fn.Trap(42);

                        _fn.SwitchToBlock(bSlowOk);
                        if (_rootFrameVar.HasValue)
                        {
                            uint rf = _fn.UseVar(_rootFrameVar.Value);
                            uint zero = _fn.Icon(NcirType.Ptr, 0);
                            for (int ri = 0; ri < _ssaRootVars.Count; ri++)
                            {
                                var (ssaVar, rslot) = _ssaRootVars[ri];
                                _fn.DefVar(ssaVar, _fn.Load(NcirType.Ptr, rf, rslot * 8, NcirMemFlags.NoTrap));
                                _fn.Store(zero, rf, rslot * 8, NcirMemFlags.NoTrap);
                            }
                            if (stackVars is not null)
                            {
                                for (int si = 0; si < stack.Count; si++)
                                {
                                    if ((stack[si].Type.IsReferenceType || stack[si].Type.IsByRef) &&
                                        (stack[si].Hints & ValueHints.StackAllocated) == 0)
                                    {
                                        _fn.DefVar(stackVars[si], _fn.Load(NcirType.Ptr, rf, (_tempRootBase + si) * 8, NcirMemFlags.NoTrap));
                                        _fn.Store(zero, rf, (_tempRootBase + si) * 8, NcirMemFlags.NoTrap);
                                    }
                                }
                            }
                        }
                        _fn.DefVar(arrVar, slowArr);
                        _fn.Jump(bDone);

                        _fn.SwitchToBlock(bDone);
                        if (stackVars is not null)
                        {
                            for (int si = 0; si < stack.Count; si++)
                            {
                                if ((stack[si].Type.IsReferenceType || stack[si].Type.IsByRef) &&
                                    (stack[si].Hints & ValueHints.StackAllocated) == 0)
                                {
                                    stack[si] = new StackItem(_fn.UseVar(stackVars[si]), stack[si].Type);
                                }
                            }
                        }
                        InvalidateFreshYoung(stack);
                        stack.Add(new(_fn.UseVar(arrVar), arrTy, Hints: ValueHints.FreshYoung));
                        break;
                    }
                }

                uint len32 = CoerceScalar(lenItem.Val, lenItem.Type, _u.Int32Type);
                FlushLiveStackRoots(stack);
                // Negative length -> OverflowException
                var bNeg = _fn.CreateBlock();
                var bOk = _fn.CreateBlock();
                _fn.BrIf(_fn.ICmp("slt", len32, _fn.Icon(NcirType.I32, 0)), bNeg, bOk);
                _fn.SwitchToBlock(bNeg);
                _fn.Call(_ctx.GetColdThrowHelper("System.OverflowException"), false);
                _fn.Trap(41);
                _fn.SwitchToBlock(bOk);

                uint arr;
                if (el.IsValueType)
                {
                    arr = _fn.Call("allocate_value_array", true, len32, arrTidVal,
                        elTidVal, _fn.Icon(NcirType.I32, elSz))!.Value;
                }
                else
                {
                    arr = _fn.Call("allocate_reference_array", true, len32, arrTidVal,
                        elTidVal)!.Value;
                }
                var bOom = _fn.CreateBlock();
                var bAllocated = _fn.CreateBlock();
                _fn.BrIf(_fn.ICmp("eq", arr, _fn.Icon(NcirType.Ptr, 0)), bOom, bAllocated);
                _fn.SwitchToBlock(bOom);
                _fn.Call(_ctx.GetColdThrowHelper("System.OutOfMemoryException"), false);
                _fn.Trap(42);
                _fn.SwitchToBlock(bAllocated);
                ReloadAndClearLiveStackRoots(stack);
                stack.Add(new(arr, arrTy, Hints: ValueHints.FreshYoung));
                break;
            }
            case IlOpCode.Ldlen:
            {
                var arr = Pop(stack);
                EmitNullCheck(arr.Val, stack);
                uint len = _fn.ULoad32(NcirType.Ptr, arr.Val, TargetLayoutEngine.ArrayLengthOffset, NcirMemFlags.ReadOnly);
                stack.Add(new(len, _u.IntPtrType));
                break;
            }
            case IlOpCode.Ldelema:
            {
                var idx = Pop(stack); var arr = Pop(stack);
                var el = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                uint elemAddr = EmitArrayElementAddress(arr.Val, idx, _ctx.Layout.GetLayout(el).StorageSize, stack);
                stack.Add(new(elemAddr, _u.MakeByRef(el)));
                break;
            }
            case IlOpCode.Ldelem_I1: EmitLdElemScalar(stack, _u.SByteType, 1); break;
            case IlOpCode.Ldelem_U1: EmitLdElemScalar(stack, _u.ByteType, 1); break;
            case IlOpCode.Ldelem_I2: EmitLdElemScalar(stack, _u.Int16Type, 2); break;
            case IlOpCode.Ldelem_U2: EmitLdElemScalar(stack, _u.UInt16Type, 2); break;
            case IlOpCode.Ldelem_I4: EmitLdElemScalar(stack, _u.Int32Type, 4); break;
            case IlOpCode.Ldelem_U4: EmitLdElemScalar(stack, _u.UInt32Type, 4); break;
            case IlOpCode.Ldelem_I8: EmitLdElemScalar(stack, _u.Int64Type, 8); break;
            case IlOpCode.Ldelem_I: EmitLdElemScalar(stack, _u.IntPtrType, 8); break;
            case IlOpCode.Ldelem_R4: EmitLdElemScalar(stack, _u.SingleType, 4); break;
            case IlOpCode.Ldelem_R8: EmitLdElemScalar(stack, _u.DoubleType, 8); break;
            case IlOpCode.Ldelem_Ref: EmitLdElemScalar(stack, _u.ObjectType, 8); break;
            case IlOpCode.Ldelem:
            {
                var idx = Pop(stack); var arr = Pop(stack);
                var el = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                int sz = _ctx.Layout.GetLayout(el).StorageSize;
                uint elemAddr = EmitArrayElementAddress(arr.Val, idx, sz, stack);
                if (el.IsStruct)
                {
                    var buf = _tempStructBufs[ins.Offset];
                    uint dst = GetStructBufAddress(buf);
                    _fn.MemCopy(dst, elemAddr, _fn.Icon(NcirType.Ptr, buf.Size));
                    stack.Add(new(dst, el));
                }
                else
                {
                    stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, el, elemAddr), el));
                }
                break;
            }
            case IlOpCode.Stelem_I1: EmitStElemScalar(stack, _u.ByteType, 1, isRef: false); break;
            case IlOpCode.Stelem_I2: EmitStElemScalar(stack, _u.Int16Type, 2, isRef: false); break;
            case IlOpCode.Stelem_I4: EmitStElemScalar(stack, _u.Int32Type, 4, isRef: false); break;
            case IlOpCode.Stelem_I8: EmitStElemScalar(stack, _u.Int64Type, 8, isRef: false); break;
            case IlOpCode.Stelem_I: EmitStElemScalar(stack, _u.IntPtrType, 8, isRef: false); break;
            case IlOpCode.Stelem_R4: EmitStElemScalar(stack, _u.SingleType, 4, isRef: false); break;
            case IlOpCode.Stelem_R8: EmitStElemScalar(stack, _u.DoubleType, 8, isRef: false); break;
            case IlOpCode.Stelem_Ref: EmitStElemScalar(stack, _u.ObjectType, 8, isRef: true); break;
            case IlOpCode.Stelem:
            {
                var val = Pop(stack); var idx = Pop(stack); var arr = Pop(stack);
                var el = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                var l = _ctx.Layout.GetLayout(el);
                uint elemAddr = EmitArrayElementAddress(arr.Val, idx, l.StorageSize, stack);
                if (el.IsStruct)
                {
                    _fn.MemCopy(elemAddr, val.Val, _fn.Icon(NcirType.Ptr, l.StorageSize));
                    if (_ctx.EmitWriteBarriers && l.ValueContainsReferences)
                        _fn.Call("record_reference_writes", false, elemAddr, _fn.Icon(NcirType.Ptr, l.StorageSize));
                }
                else
                {
                    IntrinsicLowerer.EmitStoreTyped(_fn, el, elemAddr, CoerceScalar(val.Val, val.Type, el));
                    if (_ctx.EmitWriteBarriers && el.IsReferenceType)
                        CompilationContext.EmitInlineWriteBarrier(_ctx, _fn, elemAddr);
                }
                break;
            }

            // --- Objects, Boxing, Casting ---
            case IlOpCode.Box:
            {
                var val = Pop(stack);
                var boxTy = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (!boxTy.IsValueType)
                {
                    stack.Add(new(val.Val, _u.ObjectType));
                    break;
                }
                // Handle Nullable<T> boxing!
                if (boxTy is DefinedTypeDesc bdt && bdt.IsNullable)
                {
                    var innerTy = bdt.TypeArgs[0];
                    var nl = _ctx.Layout.GetLayout(bdt);
                    int hasValOff = nl.InstanceFields.First(f => f.Field.Name == "hasValue").Offset;
                    int valOff = nl.InstanceFields.First(f => f.Field.Name == "value").Offset;
                    uint hasVal = _fn.ULoad8(NcirType.I32, val.Val, hasValOff);
                    FlushLiveStackRoots(stack);
                    uint resVar = _fn.DeclareVar(NcirType.Ptr);
                    var bNull = _fn.CreateBlock();
                    var bSome = _fn.CreateBlock();
                    var bDone = _fn.CreateBlock();
                    _fn.BrIf(hasVal, bSome, bNull);

                    _fn.SwitchToBlock(bNull);
                    _fn.DefVar(resVar, _fn.Icon(NcirType.Ptr, 0));
                    _fn.Jump(bDone);

                    _fn.SwitchToBlock(bSome);
                    uint innerAddr = _fn.BinOp("i_add", val.Val, _fn.Icon(NcirType.Ptr, valOff));
                    uint boxed = EmitBoxValueType(innerTy,
                        innerTy.IsStruct ? innerAddr : IntrinsicLowerer.EmitLoadTyped(_fn, innerTy, innerAddr),
                        new List<StackItem>(),
                        extraRootOffset: stack.Count,
                        includeSsaRoots: false);
                    _fn.DefVar(resVar, boxed);
                    _fn.Jump(bDone);

                    _fn.SwitchToBlock(bDone);
                    ReloadAndClearLiveStackRoots(stack);
                    stack.Add(new(_fn.UseVar(resVar), _u.ObjectType));
                }
                else
                {
                    uint boxed = EmitBoxValueType(boxTy, val.Val, stack);
                    stack.Add(new(boxed, _u.ObjectType));
                }
                break;
            }
            case IlOpCode.Unbox:
            {
                var obj = Pop(stack);
                var vt = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                EmitNullCheck(obj.Val, stack);
                EmitUnboxCheck(obj.Val, vt, stack);
                int payloadOff = _ctx.Layout.GetLayout(vt).BoxedPayloadOffset;
                stack.Add(new(_fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, payloadOff)), _u.MakeByRef(vt)));
                break;
            }
            case IlOpCode.Unbox_Any:
            {
                var obj = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (!t.IsValueType)
                {
                    if (_canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out var uaSlot))
                        EmitCastCheckDynamic(obj.Val, EmitLoadCanonDictSlotU32(uaSlot.LocalSlotIndex), stack);
                    else
                        EmitCastCheck(obj.Val, t, throwOnFail: true, stack);
                    stack.Add(new(obj.Val, t));
                }
                else if (t is DefinedTypeDesc ndt && ndt.IsNullable)
                {
                    var innerTy = ndt.TypeArgs[0];
                    var buf = _tempStructBufs[ins.Offset];
                    uint dst = GetStructBufAddress(buf);
                    var nl = _ctx.Layout.GetLayout(ndt);
                    int hasValOff = nl.InstanceFields.First(f => f.Field.Name == "hasValue").Offset;
                    int valOff = nl.InstanceFields.First(f => f.Field.Name == "value").Offset;
                    var bNull = _fn.CreateBlock();
                    var bNotNull = _fn.CreateBlock();
                    var bDone = _fn.CreateBlock();
                    _fn.BrIf(_fn.ICmp("eq", obj.Val, _fn.Icon(NcirType.Ptr, 0)), bNull, bNotNull);

                    _fn.SwitchToBlock(bNull);
                    _fn.MemSet(dst, _fn.Icon(NcirType.I32, 0), _fn.Icon(NcirType.Ptr, buf.Size));
                    _fn.Jump(bDone);

                    _fn.SwitchToBlock(bNotNull);
                    EmitUnboxCheck(obj.Val, innerTy, stack);
                    _fn.Store8(_fn.Icon(NcirType.I32, 1), dst, hasValOff);
                    var il = _ctx.Layout.GetLayout(innerTy);
                    uint srcPayload = _fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, il.BoxedPayloadOffset));
                    uint dstPayload = _fn.BinOp("i_add", dst, _fn.Icon(NcirType.Ptr, valOff));
                    _fn.MemCopy(dstPayload, srcPayload, _fn.Icon(NcirType.Ptr, il.StorageSize));
                    _fn.Jump(bDone);

                    _fn.SwitchToBlock(bDone);
                    stack.Add(new(dst, t));
                }
                else
                {
                    EmitNullCheck(obj.Val, stack);
                    EmitUnboxCheck(obj.Val, t, stack);
                    var vl = _ctx.Layout.GetLayout(t);
                    uint payload = _fn.BinOp("i_add", obj.Val, _fn.Icon(NcirType.Ptr, vl.BoxedPayloadOffset));
                    if (t.IsStruct)
                    {
                        var buf = _tempStructBufs[ins.Offset];
                        uint dst = GetStructBufAddress(buf);
                        _fn.MemCopy(dst, payload, _fn.Icon(NcirType.Ptr, buf.Size));
                        stack.Add(new(dst, t));
                    }
                    else
                    {
                        stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, t, payload), t));
                    }
                }
                break;
            }
            case IlOpCode.Castclass:
            {
                var obj = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (_canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out var ccSlot))
                    EmitCastCheckDynamic(obj.Val, EmitLoadCanonDictSlotU32(ccSlot.LocalSlotIndex), stack);
                else
                    EmitCastCheck(obj.Val, t, throwOnFail: true, stack);
                stack.Add(new(obj.Val, t.IsValueType ? _u.ObjectType : t));
                break;
            }
            case IlOpCode.Isinst:
            {
                var obj = Pop(stack);
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                uint res = _canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out var iiSlot)
                    ? EmitIsInstDynamic(obj.Val, EmitLoadCanonDictSlotU32(iiSlot.LocalSlotIndex))
                    : EmitIsInst(obj.Val, t);
                stack.Add(new(res, t.IsValueType ? _u.ObjectType : t));
                break;
            }
            case IlOpCode.Sizeof:
            {
                var t = _u.ResolveTypeEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                stack.Add(new(_fn.Icon(NcirType.I32, _ctx.Layout.GetLayout(t).StorageSize), _u.Int32Type));
                break;
            }
            case IlOpCode.Ldtoken:
            {
                var h = MetadataTokens.EntityHandle(ins.Token);
                var buf = _tempStructBufs[ins.Offset];
                uint dst = GetStructBufAddress(buf);
                if (h.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification)
                {
                    uint tidVal;
                    if (_canonGroup is not null && _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out var tokSlot))
                    {
                        tidVal = EmitLoadCanonDictSlotU32(tokSlot.LocalSlotIndex);
                    }
                    else
                    {
                        var t = _u.ResolveTypeEntity(_method.Assembly, h, _genCtx);
                        tidVal = _fn.Icon(NcirType.I32, _ctx.TryGetTypeId(t));
                    }
                    _fn.Store(tidVal, dst, 0);
                    stack.Add(new(dst, _u.ResolveCoreType("System.RuntimeTypeHandle")));
                }
                else if (h.Kind is HandleKind.FieldDefinition or HandleKind.MemberReference)
                {
                    var fld = _u.ResolveFieldEntity(_method.Assembly, h, _genCtx);
                    string descSym = _ctx.EnsureFieldHandleDescriptor(fld);
                    _fn.Store(_fn.GlobalAddr(descSym), dst, 0);
                    stack.Add(new(dst, _u.ResolveCoreType("System.RuntimeFieldHandle")));
                }
                else
                {
                    _fn.Store(_fn.Icon(NcirType.Ptr, ins.Token), dst, 0);
                    stack.Add(new(dst, _u.ResolveCoreType("System.RuntimeMethodHandle")));
                }
                break;
            }
            case IlOpCode.Ldftn:
            {
                var target = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                int index = _insts.FindIndex(i => i.Offset == ins.Offset);
                if (_u.IsDelegateLdftn(_method.Assembly, _insts, index, _genCtx))
                    stack.Add(new(_fn.Icon(NcirType.Ptr, _ctx.World.DelegateMethodIds[target]), _u.IntPtrType));
                else
                    stack.Add(new(_fn.FuncAddr(_ctx.GetMethodSymbol(target)), _u.IntPtrType));
                break;
            }
            case IlOpCode.Ldvirtftn:
            {
                Pop(stack); // receiver object (virtual dispatch happens inside the delegate trampoline!)
                var target = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                int mid = _ctx.World.DelegateMethodIds.GetValueOrDefault(target, 0);
                stack.Add(new(_fn.Icon(NcirType.Ptr, mid), _u.IntPtrType));
                break;
            }

            // --- Calls & Newobj ---
            case IlOpCode.Newobj:
            {
                var ctor = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);

                // Run .cctor guard BEFORE popping ctor args so all live stack args stay rooted & relocated!
                bool skipCctor = ctor.DeclaringType.IsStruct && InlineIntrinsics.CanInlineDirect(_ctx, ctor);
                if (!skipCctor && ctor.DeclaringType != _u.StringType && ctor.DeclaringType is DefinedTypeDesc cdt)
                {
                    EmitCctorGuardIfNeeded(cdt, stack);
                }

                var rawArgs = new StackItem[ctor.ParamTypes.Length];
                for (int i = rawArgs.Length - 1; i >= 0; i--) rawArgs[i] = Pop(stack);

                // Special-case String::.ctor(...) -> static String::Ctor(...)
                if (ctor.DeclaringType == _u.StringType)
                {
                    var helper = ReachabilityAnalyzer.FindStringCtorHelper(_u, ctor)
                        ?? throw new InvalidOperationException($"String.Ctor helper not found for {ctor}");
                    FlushLiveStackRoots(stack);
                    uint[] callArgs = BuildCallArgs(helper, null, rawArgs, null, ins.Offset);
                    uint str = _fn.Call(_ctx.GetMethodSymbol(helper), true, callArgs)!.Value;
                    ReloadAndClearLiveStackRoots(stack);
                    stack.Add(new(str, _u.StringType));
                    break;
                }

                if (ctor.DeclaringType.IsValueType)
                {
                    if (ctor.DeclaringType.IsStruct)
                    {
                        var buf = _tempStructBufs[ins.Offset];
                        uint dst = GetStructBufAddress(buf);
                        if (InlineIntrinsics.CanInlineDirect(_ctx, ctor))
                        {
                            uint[] inlineArgs = CoerceInlineArgs(ctor, rawArgs);
                            InlineIntrinsics.EmitInlineCall(_ctx, _fn, ctor, dst, inlineArgs, ctor.ParamTypes, null, emitNullCheckOnThis: false);
                            stack.Add(new(dst, ctor.DeclaringType));
                        }
                        else if (CanInlineAtCurrentDepth(ctor))
                        {
                            EmitZeroBytes(dst, TargetLayoutEngine.AlignUp(buf.Size, 8));
                            TryInlineCallee(ctor, dst, rawArgs, null, out _);
                            stack.Add(new(dst, ctor.DeclaringType));
                        }
                        else
                        {
                            EmitZeroBytes(dst, TargetLayoutEngine.AlignUp(buf.Size, 8));
                            FlushLiveStackRoots(stack);
                            uint[] callArgs = BuildCallArgs(ctor, dst, rawArgs, null, ins.Offset);
                            _fn.Call(_ctx.GetMethodSymbol(ctor), false, callArgs);
                            ReloadAndClearLiveStackRoots(stack);
                            stack.Add(new(dst, ctor.DeclaringType));
                        }
                    }
                    else
                    {
                        uint ss = _fn.CreateStackSlot(8, 3);
                        uint addr = _fn.StackAddr(ss);
                        _fn.Store(_fn.Icon(NcirType.I64, 0), addr);
                        if (CanInlineAtCurrentDepth(ctor))
                        {
                            TryInlineCallee(ctor, addr, rawArgs, null, out _);
                        }
                        else if (_ehRegions.Length == 0 && _ctx.NoGcMethods.Contains(ctor) &&
                                 (!_ctx.CanonicalGenerics.TryGetGroup(ctor, out var vcg) || vcg.Members.All(m => _ctx.NoGcMethods.Contains(m))))
                        {
                            uint[] callArgs = BuildCallArgs(ctor, addr, rawArgs, null, ins.Offset);
                            _fn.Call(_ctx.GetMethodSymbol(ctor), false, callArgs);
                        }
                        else
                        {
                            FlushLiveStackRoots(stack);
                            uint[] callArgs = BuildCallArgs(ctor, addr, rawArgs, null, ins.Offset);
                            _fn.Call(_ctx.GetMethodSymbol(ctor), false, callArgs);
                            ReloadAndClearLiveStackRoots(stack);
                        }
                        stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, ctor.DeclaringType, addr), ctor.DeclaringType));
                    }
                }
                else if (_stackAllocSlots.TryGetValue(ins.Offset, out uint stackSlot))
                {
                    // Escape-analysis-proven non-escaping, safepoint-free object: allocate directly on Cranelift stack!
                    var layout = _ctx.Layout.GetLayout(ctor.DeclaringType);
                    int tid = _ctx.GetTypeId(ctor.DeclaringType);
                    uint obj = _fn.StackAddr(stackSlot);
                    EmitZeroBytes(obj, TargetLayoutEngine.AlignUp(layout.ObjectSize, 8));
                    _fn.Store32(_fn.Icon(NcirType.I32, tid), obj, 0, NcirMemFlags.NoTrap);

                    if (CanInlineAtCurrentDepth(ctor))
                    {
                        TryInlineCallee(ctor, obj, rawArgs, null, out _, freshNewObjThis: true);
                    }
                    else
                    {
                        // EscapeAnalyzer guarantees ctor is in NoGcMethods and non-escaping
                        uint[] callArgs = BuildCallArgs(ctor, obj, rawArgs, null, ins.Offset);
                        _fn.Call(_ctx.GetMethodSymbol(ctor), false, callArgs);
                    }
                    stack.Add(new(obj, ctor.DeclaringType, Hints: ValueHints.StackAllocated | ValueHints.FreshYoung));
                }
                else
                {
                    var layout = _ctx.Layout.GetLayout(ctor.DeclaringType);
                    CanonDictSlot? newObjSlot = null;
                    bool hasCanonNewObj = _canonGroup is not null &&
                        _canonGroup.DictSlotsByOffset.TryGetValue(ins.Offset, out newObjSlot) &&
                        newObjSlot.Kind == CanonDictSlotKind.TypeId;
                    int tid = hasCanonNewObj ? 0 : _ctx.GetTypeId(ctor.DeclaringType);
                    uint? dynamicTidVal = hasCanonNewObj ? EmitLoadCanonDictSlotU32(newObjSlot!.LocalSlotIndex) : null;
                    bool hasFinalizer = !hasCanonNewObj && ctor.DeclaringType is DefinedTypeDesc fdt && _ctx.World.Finalizers.ContainsKey(fdt);
                    bool containsRefs = layout.ObjectRefBitmap.Any(b => b);

                    uint obj = EmitAllocObject(
                        layout.ObjectSize,
                        tid,
                        containsRefs,
                        hasFinalizer,
                        stack,
                        extraArgs: rawArgs,
                        includeSsaRoots: true,
                        extraRootOffset: 0,
                        structValPtr: null,
                        out _,
                        dynamicTidVal: dynamicTidVal);

                    ValueHints objHints = ValueHints.None;
                    string ctorSym = _ctx.GetMethodSymbol(ctor);
                    bool ctorNoGc = !hasCanonNewObj && _ehRegions.Length == 0 && _ctx.NoGcMethods.Contains(ctor) &&
                        (!_ctx.CanonicalGenerics.TryGetGroup(ctor, out var ccg) || ccg.Members.All(m => _ctx.NoGcMethods.Contains(m)));
                    if (!hasCanonNewObj && CanInlineAtCurrentDepth(ctor))
                    {
                        // Safepoint-free constructor inlined directly: zero call overhead, zero null checks on fresh `this`, and zero young-object barriers!
                        TryInlineCallee(ctor, obj, rawArgs, null, out _, freshNewObjThis: true);
                        objHints = ValueHints.FreshYoung;
                    }
                    else if (ctorNoGc)
                    {
                        // Constructor proven non-allocating on returning paths: no root spill/reload needed!
                        uint[] callArgs = BuildCallArgs(ctor, obj, rawArgs, null, ins.Offset);
                        _fn.Call(ctorSym, false, callArgs);
                        objHints = ValueHints.FreshYoung;
                    }
                    else
                    {
                        // Root deeper stack + newly allocated object while allocating constructor runs
                        FlushLiveStackRoots(stack);
                        int objSlot = _tempRootBase + stack.Count;
                        if (_rootFrameVar.HasValue) _fn.Store(obj, _fn.UseVar(_rootFrameVar.Value), objSlot * 8, NcirMemFlags.NoTrap);
                        uint[] callArgs = BuildCallArgs(ctor, obj, rawArgs, null, ins.Offset);
                        _fn.Call(ctorSym, false, callArgs);
                        if (_rootFrameVar.HasValue)
                        {
                            uint rf = _fn.UseVar(_rootFrameVar.Value);
                            obj = _fn.Load(NcirType.Ptr, rf, objSlot * 8, NcirMemFlags.NoTrap);
                            _fn.Store(_fn.Icon(NcirType.Ptr, 0), rf, objSlot * 8, NcirMemFlags.NoTrap);
                        }
                        ReloadAndClearLiveStackRoots(stack);
                    }
                    stack.Add(new(obj, ctor.DeclaringType, Hints: objHints));
                }
                break;
            }

            case IlOpCode.Call:
            case IlOpCode.Callvirt:
            {
                var target = _u.ResolveMethodEntity(_method.Assembly, MetadataTokens.EntityHandle(ins.Token), _genCtx);
                if (constrainedType is null && CompileTimeConstants.TryEvalZeroArgConstantCall(_u, _ctx.Layout, _ctx.Gc, target, out long constVal, _method))
                {
                    stack.Add(new(_fn.Icon(NcirType.I32, constVal), target.ReturnType, ConstInt: constVal));
                    break;
                }
                if (constrainedType is null && CompileTimeConstants.TryEvalConstantStringCall(_u, _ctx.Layout, _ctx.Gc, target, out string constStr))
                {
                    string strSym = _ctx.InternStringLiteral(constStr);
                    stack.Add(new(_fn.GlobalAddr(strSym), _u.StringType, Hints: ValueHints.ImmortalStatic));
                    break;
                }

                // Elided EqualityComparer<prim>.Default.Equals / GetHashCode!
                if (_elidedEqCmpCallOffsets.Contains(ins.Offset))
                {
                    constrainedType = null;
                    var eqArgs = new StackItem[target.ParamTypes.Length];
                    for (int i = eqArgs.Length - 1; i >= 0; i--) eqArgs[i] = Pop(stack);
                    Pop(stack); // dummy receiver pushed by ElideDefaultEqCmp
                    var eqDt = (DefinedTypeDesc)target.DeclaringType;
                    var prim = eqDt.TypeArgs[0].Primitive;
                    if (target.Name == "Equals")
                    {
                        uint a = CoerceScalar(eqArgs[0].Val, eqArgs[0].Type, target.ParamTypes[0]);
                        uint b = CoerceScalar(eqArgs[1].Val, eqArgs[1].Type, target.ParamTypes[1]);
                        stack.Add(new(_fn.ICmp("eq", a, b), _u.BooleanType));
                    }
                    else
                    {
                        uint a = CoerceScalar(eqArgs[0].Val, eqArgs[0].Type, target.ParamTypes[0]);
                        stack.Add(new(InlineIntrinsics.EmitPrimitiveHashCode(_fn, prim, a), _u.Int32Type));
                    }
                    break;
                }

                bool isVirtual = ins.OpCode == IlOpCode.Callvirt && target.IsVirtual;

                // Resolve constrained static virtual before running .cctor guard
                if (constrainedType is not null && !target.HasThis)
                {
                    if (constrainedType is DefinedTypeDesc scdt)
                    {
                        var direct = _u.ResolveVirtualMethod(scdt, target);
                        if (direct is not null) target = direct;
                    }
                    isVirtual = false;
                    constrainedType = null;
                }

                StackItem[] rawArgs;
                if (constrainedType is null && !target.HasThis && target.Name == "GetExecutingAssembly" &&
                    target.DeclaringType.FullName == "System.Reflection.Assembly" && target.ParamTypes.Length == 0 &&
                    _u.TryResolveCoreType("System.Reflection.RuntimeAssembly") is { } rtAsm &&
                    _u.GetDeclaredMethods(rtAsm).FirstOrDefault(m => m.Name == "FromIndex" && m.ParamTypes.Length == 1) is { } fromIdx)
                {
                    target = fromIdx;
                    isVirtual = false;
                    EmitCctorGuardIfNeeded(rtAsm, stack);
                    rawArgs = new[] { new StackItem(_fn.Icon(NcirType.I32, _method.Assembly.Index), _u.Int32Type, ConstInt: _method.Assembly.Index) };
                }
                else
                {
                    // Run .cctor guard BEFORE popping args so all live stack args stay rooted & relocated!
                    bool skipStaticCctor = !target.HasThis && constrainedType is null && InlineIntrinsics.CanInlineDirect(_ctx, target);
                    if (!skipStaticCctor && !target.HasThis && target.DeclaringType is DefinedTypeDesc tdt)
                    {
                        EmitCctorGuardIfNeeded(tdt, stack);
                    }

                    rawArgs = new StackItem[target.ParamTypes.Length];
                    for (int i = rawArgs.Length - 1; i >= 0; i--) rawArgs[i] = Pop(stack);
                }
                StackItem? thisItem = target.HasThis ? Pop(stack) : null;
                uint? thisVal = thisItem?.Val;
                bool needNullCheck = false;

                // Handle constrained. prefix on instance methods!
                if (constrainedType is not null)
                {
                    if (constrainedType.IsValueType && constrainedType is DefinedTypeDesc cdt)
                    {
                        var direct = _u.ResolveVirtualMethod(cdt, target);
                        if (direct is not null && direct.DeclaringType.Equals(cdt))
                        {
                            target = direct;
                            isVirtual = false;
                        }
                        else
                        {
                            // Box the value pointed to by thisVal! Root rawArgs across the box allocation!
                            int argsRootBase = _tempRootBase + stack.Count;
                            FlushRootItems(rawArgs, argsRootBase);
                            uint valToBox = cdt.IsStruct ? thisVal!.Value : IntrinsicLowerer.EmitLoadTyped(_fn, cdt, thisVal!.Value);
                            thisVal = EmitBoxValueType(cdt, valToBox, stack, extraRootOffset: rawArgs.Length);
                            ReloadAndClearRootItems(rawArgs, argsRootBase);
                        }
                    }
                    else
                    {
                        // Reference type: dereference managed pointer to get object reference
                        thisVal = _fn.Load(NcirType.Ptr, thisVal!.Value, 0);
                    }
                    constrainedType = null;
                }
                else if (ins.OpCode == IlOpCode.Callvirt && !isVirtual && thisVal.HasValue && !target.DeclaringType.IsValueType)
                {
                    // Non-virtual callvirt still requires null check!
                    needNullCheck = true;
                }

                // Devirtualize if all reachable concrete targets share a single non-value-type implementation!
                if (isVirtual && _ctx.World.DispatchMap.TryGetValue(target, out var impls) && impls.Count >= 1 &&
                    impls.All(x => !x.ConcreteType.IsValueType && x.Impl.Equals(impls[0].Impl)))
                {
                    target = impls[0].Impl;
                    isVirtual = false;
                    needNullCheck = true;
                }

                // Prepare sret buffer if return type is struct
                uint? sretAddr = null;
                if (target.ReturnType.IsStruct)
                {
                    sretAddr = GetStructBufAddress(_tempStructBufs[ins.Offset]);
                }

                // 1. Direct inline intrinsic lowering (Math, Unsafe, MemoryMarshal, Span, String, BitOperations, etc.)
                if (!isVirtual && InlineIntrinsics.CanInlineDirect(_ctx, target))
                {
                    uint[] inlineArgs = CoerceInlineArgs(target, rawArgs);
                    uint? rv = InlineIntrinsics.EmitInlineCall(_ctx, _fn, target, thisVal, inlineArgs, target.ParamTypes, sretAddr, emitNullCheckOnThis: needNullCheck);
                    if (target.ReturnType.IsStruct) stack.Add(new(sretAddr!.Value, target.ReturnType));
                    else if (rv.HasValue) stack.Add(new(rv.Value, target.ReturnType));
                    break;
                }

                // 2. General safepoint-free small-method IL inliner!
                if (!isVirtual && CanInlineAtCurrentDepth(target))
                {
                    if (needNullCheck && thisVal.HasValue && !target.DeclaringType.IsValueType)
                        EmitNullCheck(thisVal.Value, stack);
                    if (TryInlineCallee(target, thisVal, rawArgs, sretAddr, out uint? rv))
                    {
                        if (target.ReturnType.IsStruct) stack.Add(new(sretAddr!.Value, target.ReturnType));
                        else if (rv.HasValue) stack.Add(new(rv.Value, target.ReturnType));
                        break;
                    }
                }

                if (needNullCheck && thisVal.HasValue)
                {
                    EmitNullCheck(thisVal.Value, stack);
                }

                bool skipSafepoint = _ehRegions.Length == 0 && (
                    (!isVirtual && (_ctx.NoGcMethods.Contains(target) || IsNeverReturningThrowHelper(target))) ||
                    (isVirtual && _ctx.World.DispatchMap.TryGetValue(target, out var vImpls) &&
                     vImpls.All(x => !x.ConcreteType.IsValueType && _ctx.NoGcMethods.Contains(x.Impl))));

                // 3. Guarded inline bimorphic check when exactly 2 non-value-type concrete targets exist (eliminates stub hop)
                if (isVirtual && _ctx.Module.OptLevel != "speed_and_size" &&
                    thisVal.HasValue && !target.ReturnType.IsStruct &&
                    _ctx.World.DispatchMap.TryGetValue(target, out var biImpls) &&
                    biImpls.Count == 2 &&
                    !biImpls[0].ConcreteType.IsValueType && !biImpls[1].ConcreteType.IsValueType &&
                    !biImpls[0].Impl.Equals(biImpls[1].Impl))
                {
                    int cid0 = _ctx.TryGetTypeId(biImpls[0].ConcreteType);
                    int cid1 = _ctx.TryGetTypeId(biImpls[1].ConcreteType);
                    if (cid0 > 0 && cid1 > 0)
                    {
                        EmitNullCheck(thisVal.Value, stack);
                        if (!skipSafepoint) FlushLiveStackRoots(stack);
                        uint[] biArgs = BuildCallArgs(target, thisVal, rawArgs, sretAddr);
                        uint actualTid = _fn.Load(NcirType.I32, thisVal.Value, 0, NcirMemFlags.ReadOnly);
                        bool hasRet = target.ReturnType.Primitive != PrimitiveKind.Void;
                        uint? resVar = hasRet ? _fn.DeclareVar(CompilationContext.ToNcirScalarType(target.ReturnType)) : null;

                        var bT0 = _fn.CreateBlock();
                        var bChk1 = _fn.CreateBlock();
                        var bT1 = _fn.CreateBlock();
                        var bMiss = _fn.CreateBlock();
                        var bDone = _fn.CreateBlock();

                        _fn.BrIf(_fn.ICmp("eq", actualTid, _fn.Icon(NcirType.I32, cid0)), bT0, bChk1);

                        _fn.SwitchToBlock(bT0);
                        string biSym0 = _ctx.GetMethodSymbol(biImpls[0].Impl);
                        if (hasRet) _fn.DefVar(resVar!.Value, _fn.Call(biSym0, true, biArgs)!.Value);
                        else _fn.Call(biSym0, false, biArgs);
                        _fn.Jump(bDone);

                        _fn.SwitchToBlock(bChk1);
                        _fn.BrIf(_fn.ICmp("eq", actualTid, _fn.Icon(NcirType.I32, cid1)), bT1, bMiss);

                        _fn.SwitchToBlock(bT1);
                        string biSym1 = _ctx.GetMethodSymbol(biImpls[1].Impl);
                        if (hasRet) _fn.DefVar(resVar!.Value, _fn.Call(biSym1, true, biArgs)!.Value);
                        else _fn.Call(biSym1, false, biArgs);
                        _fn.Jump(bDone);

                        _fn.SwitchToBlock(bMiss);
                        _fn.Call("report_dispatch_miss", false);
                        _fn.Trap(11);

                        _fn.SwitchToBlock(bDone);
                        if (!skipSafepoint) ReloadAndClearLiveStackRoots(stack);
                        if (hasRet) stack.Add(new(_fn.UseVar(resVar!.Value), target.ReturnType));
                        break;
                    }
                }

                string calleeSym = isVirtual ? _ctx.GetVirtualDispatchStub(target) : _ctx.GetMethodSymbol(target);

                if (!skipSafepoint) FlushLiveStackRoots(stack);
                uint[] callArgs = BuildCallArgs(target, thisVal, rawArgs, sretAddr, ins.Offset);
                if (target.ReturnType.Primitive == PrimitiveKind.Void || target.ReturnType.IsStruct)
                {
                    _fn.Call(calleeSym, false, callArgs);
                    if (!skipSafepoint) ReloadAndClearLiveStackRoots(stack);
                    if (target.ReturnType.IsStruct) stack.Add(new(sretAddr!.Value, target.ReturnType));
                }
                else
                {
                    uint rv = _fn.Call(calleeSym, true, callArgs)!.Value;
                    if (!skipSafepoint) ReloadAndClearLiveStackRoots(stack);
                    stack.Add(new(rv, target.ReturnType));
                }
                break;
            }

            case IlOpCode.Calli:
            {
                var fnPtr = Pop(stack);
                var sig = _u.DecodeStandaloneMethodSig(_method.Assembly, (StandaloneSignatureHandle)MetadataTokens.EntityHandle(ins.Token), _genCtx);
                var rawArgs = new StackItem[sig.ParameterTypes.Length];
                for (int i = rawArgs.Length - 1; i >= 0; i--) rawArgs[i] = Pop(stack);
                StackItem? thisItem = sig.Header.IsInstance ? Pop(stack) : null;

                var paramNcir = new List<NcirType>();
                var callArgs = new List<uint>();
                if (thisItem.HasValue)
                {
                    paramNcir.Add(NcirType.Ptr);
                    callArgs.Add(thisItem.Value.Val);
                }
                for (int i = 0; i < sig.ParameterTypes.Length; i++)
                {
                    var pt = sig.ParameterTypes[i];
                    paramNcir.Add(CompilationContext.ToNcirScalarType(pt));
                    callArgs.Add(pt.IsStruct ? rawArgs[i].Val : CoerceScalar(rawArgs[i].Val, rawArgs[i].Type, pt));
                }
                uint? sretAddr = null;
                NcirType? retNcir = null;
                if (sig.ReturnType.IsStruct)
                {
                    sretAddr = GetStructBufAddress(_tempStructBufs[ins.Offset]);
                    paramNcir.Add(NcirType.Ptr);
                    callArgs.Add(sretAddr.Value);
                }
                else if (sig.ReturnType.Primitive != PrimitiveKind.Void)
                {
                    retNcir = CompilationContext.ToNcirScalarType(sig.ReturnType);
                }

                FlushLiveStackRoots(stack);
                uint? rv = _fn.CallIndirect(fnPtr.Val, paramNcir.ToArray(), retNcir, callArgs.ToArray());
                ReloadAndClearLiveStackRoots(stack);
                if (sig.ReturnType.IsStruct) stack.Add(new(sretAddr!.Value, sig.ReturnType));
                else if (rv.HasValue) stack.Add(new(rv.Value, sig.ReturnType));
                break;
            }

            default:
                throw new NotSupportedException($"Unsupported CIL opcode {ins.OpCode} at IL_{ins.Offset:X4} in {_method.FullDisplayName}");
        }
    }

    private uint[] CoerceInlineArgs(MethodDesc target, StackItem[] rawArgs)
    {
        if (rawArgs.Length == 0) return Array.Empty<uint>();
        var res = new uint[rawArgs.Length];
        for (int i = 0; i < rawArgs.Length; i++)
        {
            res[i] = target.ParamTypes[i].IsStruct
                ? rawArgs[i].Val
                : CoerceScalar(rawArgs[i].Val, rawArgs[i].Type, target.ParamTypes[i]);
        }
        return res;
    }

    private uint[] BuildCallArgs(MethodDesc target, uint? thisVal, StackItem[] rawArgs, uint? sretAddr, int callOffset = -1)
    {
        var list = new List<uint>();
        if (thisVal.HasValue) list.Add(thisVal.Value);
        for (int i = 0; i < rawArgs.Length; i++)
        {
            list.Add(target.ParamTypes[i].IsStruct
                ? rawArgs[i].Val
                : CoerceScalar(rawArgs[i].Val, rawArgs[i].Type, target.ParamTypes[i]));
        }
        if (_ctx.CanonicalGenerics.NeedsExplicitDictParam(target))
        {
            uint dictPtr = _canonGroup is not null && callOffset >= 0 &&
                           _canonGroup.DictSlotsByOffset.TryGetValue(callOffset, out var cslot) &&
                           cslot.Kind == CanonDictSlotKind.CalleeDictAddr
                ? EmitLoadCanonDictSlotPtr(cslot.LocalSlotIndex)
                : _fn.GlobalAddr(_ctx.CanonicalGenerics.ExplicitDictSymbols[target]);
            list.Add(dictPtr);
        }
        if (sretAddr.HasValue) list.Add(sretAddr.Value);
        return list.ToArray();
    }

    private void EmitCctorGuardIfNeeded(DefinedTypeDesc dt, List<StackItem> stack)
    {
        if (_method.IsStaticConstructor && _method.DeclaringType.Equals(dt)) return;
        var guard = _ctx.GetCctorGuardSymbol(dt);
        if (guard is null) return;
        FlushLiveStackRoots(stack);
        _fn.Call(guard, false);
        ReloadAndClearLiveStackRoots(stack);
    }

    private void EmitNullCheck(uint objPtr, List<StackItem> stack)
    {
        if (_inlineFreshThisVal.HasValue && objPtr == _inlineFreshThisVal.Value) return;
        var bNull = _fn.CreateBlock();
        var bOk = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", objPtr, _fn.Icon(NcirType.Ptr, 0)), bNull, bOk);
        _fn.SwitchToBlock(bNull);
        if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
        _fn.Call(_ctx.GetColdThrowHelper("System.NullReferenceException"), false);
        _fn.Trap(44);
        _fn.SwitchToBlock(bOk);
    }

    private void EmitIntDivZeroAndOverflowCheck(uint a, uint b, NcirType nc, bool signed, List<StackItem> stack)
    {
        var bZero = _fn.CreateBlock();
        var bNonZero = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", b, _fn.Icon(nc, 0)), bZero, bNonZero);
        _fn.SwitchToBlock(bZero);
        if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
        _fn.Call(_ctx.GetColdThrowHelper("System.DivideByZeroException"), false);
        _fn.Trap(45);
        _fn.SwitchToBlock(bNonZero);

        if (signed)
        {
            long minVal = nc == NcirType.I32 ? int.MinValue : long.MinValue;
            uint isMin = _fn.ICmp("eq", a, _fn.Icon(nc, minVal));
            uint isNeg1 = _fn.ICmp("eq", b, _fn.Icon(nc, -1));
            uint isOvf = _fn.BinOp("band", isMin, isNeg1);
            var bOvf = _fn.CreateBlock();
            var bOk = _fn.CreateBlock();
            _fn.BrIf(isOvf, bOvf, bOk);
            _fn.SwitchToBlock(bOvf);
            if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
            _fn.Call(_ctx.GetColdThrowHelper("System.OverflowException"), false);
            _fn.Trap(46);
            _fn.SwitchToBlock(bOk);
        }
    }

    private uint EmitArrayElementAddress(uint arr, StackItem idx, int elemSize, List<StackItem> stack)
    {
        EmitNullCheck(arr, stack);
        uint idx32 = CoerceScalar(idx.Val, idx.Type, _u.Int32Type);
        uint len = _fn.Load(NcirType.I32, arr, TargetLayoutEngine.ArrayLengthOffset, NcirMemFlags.ReadOnly);
        var bOob = _fn.CreateBlock();
        var bOk = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("uge", idx32, len), bOob, bOk);
        _fn.SwitchToBlock(bOob);
        if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
        _fn.Call(_ctx.GetColdThrowHelper("System.IndexOutOfRangeException"), false);
        _fn.Trap(47);
        _fn.SwitchToBlock(bOk);

        uint idx64 = _fn.Conv("u_extend", NcirType.Ptr, idx32);
        uint dataOff = _fn.BinOp("i_add",
            _fn.Icon(NcirType.Ptr, TargetLayoutEngine.ArrayInlineDataOffset),
            elemSize == 1 ? idx64 : _fn.BinOp("i_mul", idx64, _fn.Icon(NcirType.Ptr, elemSize)));
        return _fn.BinOp("i_add", arr, dataOff);
    }

    private void EmitLdElemScalar(List<StackItem> stack, TypeDesc elemType, int elemSize)
    {
        var idx = Pop(stack); var arr = Pop(stack);
        uint addr = EmitArrayElementAddress(arr.Val, idx, elemSize, stack);
        stack.Add(new(IntrinsicLowerer.EmitLoadTyped(_fn, elemType, addr), elemType));
    }

    private void EmitStElemScalar(List<StackItem> stack, TypeDesc elemType, int elemSize, bool isRef)
    {
        var val = Pop(stack); var idx = Pop(stack); var arr = Pop(stack);
        uint addr = EmitArrayElementAddress(arr.Val, idx, elemSize, stack);
        IntrinsicLowerer.EmitStoreTyped(_fn, elemType, addr, CoerceScalar(val.Val, val.Type, elemType));
        bool needsBarrier = isRef &&
            (arr.Hints & (ValueHints.FreshYoung | ValueHints.StackAllocated)) == 0 &&
            (val.Hints & (ValueHints.KnownNull | ValueHints.ImmortalStatic)) == 0;
        if (_ctx.EmitWriteBarriers && needsBarrier) CompilationContext.EmitInlineWriteBarrier(_ctx, _fn, addr);
    }

    /// <summary>
    /// Allocates a managed object of known compile-time size/type_id.
    /// For small non-finalizable types on run-based collectors (NetWasm, NetWasmGen, Compact),
    /// bumps collector_allocation_runs[runIndex] inline in 5 instructions without flushing live
    /// roots or making a runtime call; only the cold slow path flushes roots and invokes
    /// allocate_object_fallback.
    /// </summary>
    private uint EmitAllocObject(
        int size,
        int tid,
        bool containsRefs,
        bool hasFinalizer,
        List<StackItem> stack,
        StackItem[]? extraArgs,
        bool includeSsaRoots,
        int extraRootOffset,
        uint? structValPtr,
        out uint updatedStructValPtr,
        uint? dynamicTidVal = null)
    {
        updatedStructValPtr = structValPtr ?? 0;
        uint tidVal = dynamicTidVal ?? _fn.Icon(NcirType.I32, tid);

        if (_ctx.HasInlineAllocationRuns && !hasFinalizer && size > 0 && size < 256)
        {
            int overhead = _ctx.Gc == GcKind.Compact ? 8 : 1;
            int slot = (size + overhead + 15) & ~15;
            int runIndex = (slot / 16 - 1) * 2 + (containsRefs ? 1 : 0);
            int byteOffset = runIndex * 16;

            uint objVar = _fn.DeclareVar(NcirType.Ptr);
            uint[]? stackVars = null;
            for (int i = 0; i < stack.Count; i++)
            {
                if ((stack[i].Type.IsReferenceType || stack[i].Type.IsByRef) &&
                    (stack[i].Hints & ValueHints.StackAllocated) == 0)
                {
                    stackVars ??= new uint[stack.Count];
                    uint v = _fn.DeclareVar(NcirType.Ptr);
                    _fn.DefVar(v, stack[i].Val);
                    stackVars[i] = v;
                }
            }
            uint[]? argVars = null;
            if (extraArgs is not null)
            {
                for (int i = 0; i < extraArgs.Length; i++)
                {
                    if ((extraArgs[i].Type.IsReferenceType || extraArgs[i].Type.IsByRef) &&
                        (extraArgs[i].Hints & ValueHints.StackAllocated) == 0)
                    {
                        argVars ??= new uint[extraArgs.Length];
                        uint v = _fn.DeclareVar(NcirType.Ptr);
                        _fn.DefVar(v, extraArgs[i].Val);
                        argVars[i] = v;
                    }
                }
            }
            uint? ptrVar = null;
            if (structValPtr.HasValue)
            {
                ptrVar = _fn.DeclareVar(NcirType.Ptr);
                _fn.DefVar(ptrVar.Value, structValPtr.Value);
            }

            uint runsPtr = _fn.Load(NcirType.Ptr, _fn.GlobalAddr("collector_allocation_runs"), 0, NcirMemFlags.NoTrap);
            uint cur = _fn.Load(NcirType.Ptr, runsPtr, byteOffset, NcirMemFlags.NoTrap);
            uint end = _fn.Load(NcirType.Ptr, runsPtr, byteOffset + 8, NcirMemFlags.NoTrap);
            uint avail = _fn.BinOp("i_sub", end, cur);

            var bFast = _fn.CreateBlock();
            var bSlow = _fn.CreateBlock();
            var bDone = _fn.CreateBlock();
            _fn.BrIf(_fn.ICmp("uge", avail, _fn.Icon(NcirType.Ptr, slot)), bFast, bSlow);

            // Fast path: bump run cursor and write type_id; zero call, zero root spills!
            _fn.SwitchToBlock(bFast);
            _fn.Store(_fn.BinOp("i_add", cur, _fn.Icon(NcirType.Ptr, slot)), runsPtr, byteOffset, NcirMemFlags.NoTrap);
            _fn.Store32(tidVal, cur, 0, NcirMemFlags.NoTrap);
            _fn.DefVar(objVar, cur);
            _fn.Jump(bDone);

            // Cold slow path: publish all live roots, refill/GC via allocate_object_fallback, reload & clear
            _fn.SwitchToBlock(bSlow);
            FlushLiveStackRoots(stack, includeSsaRoots);
            int argsBase = _tempRootBase + stack.Count + extraRootOffset;
            if (extraArgs is not null) FlushRootItems(extraArgs, argsBase);
            int ptrSlot = argsBase + (extraArgs?.Length ?? 0);
            if (structValPtr.HasValue && _rootFrameVar.HasValue)
            {
                _fn.Store(structValPtr.Value, _fn.UseVar(_rootFrameVar.Value), ptrSlot * 8, NcirMemFlags.NoTrap);
            }

            uint slowObj = _fn.Call("allocate_object_fallback", true,
                _fn.Icon(NcirType.Ptr, size), tidVal)!.Value;

            var bOom = _fn.CreateBlock();
            var bSlowOk = _fn.CreateBlock();
            _fn.BrIf(_fn.ICmp("eq", slowObj, _fn.Icon(NcirType.Ptr, 0)), bOom, bSlowOk);
            _fn.SwitchToBlock(bOom);
            _fn.Call(_ctx.GetColdThrowHelper("System.OutOfMemoryException"), false);
            _fn.Trap(43);

            _fn.SwitchToBlock(bSlowOk);
            if (_rootFrameVar.HasValue)
            {
                uint rf = _fn.UseVar(_rootFrameVar.Value);
                uint zero = _fn.Icon(NcirType.Ptr, 0);
                if (ptrVar.HasValue)
                {
                    _fn.DefVar(ptrVar.Value, _fn.Load(NcirType.Ptr, rf, ptrSlot * 8, NcirMemFlags.NoTrap));
                    _fn.Store(zero, rf, ptrSlot * 8, NcirMemFlags.NoTrap);
                }
                if (argVars is not null && extraArgs is not null)
                {
                    for (int i = 0; i < extraArgs.Length; i++)
                    {
                        if ((extraArgs[i].Type.IsReferenceType || extraArgs[i].Type.IsByRef) &&
                            (extraArgs[i].Hints & ValueHints.StackAllocated) == 0)
                        {
                            _fn.DefVar(argVars[i], _fn.Load(NcirType.Ptr, rf, (argsBase + i) * 8, NcirMemFlags.NoTrap));
                            _fn.Store(zero, rf, (argsBase + i) * 8, NcirMemFlags.NoTrap);
                        }
                    }
                }
                if (includeSsaRoots && _ssaRootVars.Count > 0)
                {
                    for (int i = 0; i < _ssaRootVars.Count; i++)
                    {
                        var (ssaVar, rslot) = _ssaRootVars[i];
                        _fn.DefVar(ssaVar, _fn.Load(NcirType.Ptr, rf, rslot * 8, NcirMemFlags.NoTrap));
                        _fn.Store(zero, rf, rslot * 8, NcirMemFlags.NoTrap);
                    }
                }
                if (stackVars is not null)
                {
                    for (int i = 0; i < stack.Count; i++)
                    {
                        if ((stack[i].Type.IsReferenceType || stack[i].Type.IsByRef) &&
                            (stack[i].Hints & ValueHints.StackAllocated) == 0)
                        {
                            _fn.DefVar(stackVars[i], _fn.Load(NcirType.Ptr, rf, (_tempRootBase + i) * 8, NcirMemFlags.NoTrap));
                            _fn.Store(zero, rf, (_tempRootBase + i) * 8, NcirMemFlags.NoTrap);
                        }
                    }
                }
            }
            _fn.DefVar(objVar, slowObj);
            _fn.Jump(bDone);

            _fn.SwitchToBlock(bDone);
            if (stackVars is not null)
            {
                for (int i = 0; i < stack.Count; i++)
                {
                    if ((stack[i].Type.IsReferenceType || stack[i].Type.IsByRef) &&
                        (stack[i].Hints & ValueHints.StackAllocated) == 0)
                        stack[i] = new StackItem(_fn.UseVar(stackVars[i]), stack[i].Type);
                }
            }
            if (argVars is not null && extraArgs is not null)
            {
                for (int i = 0; i < extraArgs.Length; i++)
                {
                    if ((extraArgs[i].Type.IsReferenceType || extraArgs[i].Type.IsByRef) &&
                        (extraArgs[i].Hints & ValueHints.StackAllocated) == 0)
                        extraArgs[i] = new StackItem(_fn.UseVar(argVars[i]), extraArgs[i].Type);
                }
            }
            if (ptrVar.HasValue) updatedStructValPtr = _fn.UseVar(ptrVar.Value);
            InvalidateFreshYoung(stack);
            return _fn.UseVar(objVar);
        }

        // General / Bump / Finalizable / Large-object path
        FlushLiveStackRoots(stack, includeSsaRoots);
        int gArgsBase = _tempRootBase + stack.Count + extraRootOffset;
        if (extraArgs is not null) FlushRootItems(extraArgs, gArgsBase);
        int gPtrSlot = gArgsBase + (extraArgs?.Length ?? 0);
        if (structValPtr.HasValue && _rootFrameVar.HasValue)
        {
            _fn.Store(structValPtr.Value, _fn.UseVar(_rootFrameVar.Value), gPtrSlot * 8);
        }

        uint obj = hasFinalizer
            ? _fn.Call("allocate_finalizable", true, _fn.Icon(NcirType.Ptr, size), tidVal)!.Value
            : _fn.Call("allocate_object", true, _fn.Icon(NcirType.Ptr, size), tidVal,
                _fn.Icon(NcirType.I32, containsRefs ? 1 : 0))!.Value;
        var gbOom = _fn.CreateBlock();
        var gbOk = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", obj, _fn.Icon(NcirType.Ptr, 0)), gbOom, gbOk);
        _fn.SwitchToBlock(gbOom);
        _fn.Call(_ctx.GetColdThrowHelper("System.OutOfMemoryException"), false);
        _fn.Trap(43);
        _fn.SwitchToBlock(gbOk);

        if (structValPtr.HasValue && _rootFrameVar.HasValue)
        {
            uint rf = _fn.UseVar(_rootFrameVar.Value);
            updatedStructValPtr = _fn.Load(NcirType.Ptr, rf, gPtrSlot * 8);
            _fn.Store(_fn.Icon(NcirType.Ptr, 0), rf, gPtrSlot * 8);
        }
        if (extraArgs is not null) ReloadAndClearRootItems(extraArgs, gArgsBase);
        ReloadAndClearLiveStackRoots(stack, includeSsaRoots);
        return obj;
    }

    private uint EmitBoxValueType(TypeDesc vt, uint valOrPtr, List<StackItem> stack, int extraRootOffset = 0, bool includeSsaRoots = true)
    {
        var layout = _ctx.Layout.GetLayout(vt);
        int tid = _ctx.GetTypeId(vt);
        bool containsRefs = layout.ObjectRefBitmap.Any(b => b);

        uint obj = EmitAllocObject(
            layout.ObjectSize,
            tid,
            containsRefs,
            hasFinalizer: false,
            stack,
            extraArgs: null,
            includeSsaRoots,
            extraRootOffset,
            structValPtr: vt.IsStruct ? valOrPtr : null,
            out uint updatedPtr);
        if (vt.IsStruct) valOrPtr = updatedPtr;

        uint payload = _fn.BinOp("i_add", obj, _fn.Icon(NcirType.Ptr, layout.BoxedPayloadOffset));
        if (vt.IsStruct)
        {
            _fn.MemCopy(payload, valOrPtr, _fn.Icon(NcirType.Ptr, layout.StorageSize));
        }
        else
        {
            IntrinsicLowerer.EmitStoreTyped(_fn, vt, payload, valOrPtr);
        }
        return obj;
    }

    private void EmitCastCheck(uint objPtr, TypeDesc targetType, bool throwOnFail, List<StackItem> stack)
    {
        if (targetType is DefinedTypeDesc ndt && ndt.IsNullable) targetType = ndt.TypeArgs[0];
        int targetTid = _ctx.TryGetTypeId(targetType);
        if (targetTid == 0 || targetType == _u.ObjectType) return;

        var bNonNull = _fn.CreateBlock();
        var bDone = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", objPtr, _fn.Icon(NcirType.Ptr, 0)), bDone, bNonNull);

        _fn.SwitchToBlock(bNonNull);
        uint ok = _fn.Call("is_assignable", true, objPtr, _fn.Icon(NcirType.I32, targetTid))!.Value;
        var bFail = _fn.CreateBlock();
        _fn.BrIf(ok, bDone, bFail);

        _fn.SwitchToBlock(bFail);
        if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
        _fn.Call(_ctx.GetColdThrowHelper("System.InvalidCastException"), false);
        _fn.Trap(48);

        _fn.SwitchToBlock(bDone);
    }

    private void EmitUnboxCheck(uint objPtr, TypeDesc targetType, List<StackItem> stack)
    {
        if (targetType is DefinedTypeDesc ndt && ndt.IsNullable) targetType = ndt.TypeArgs[0];
        int targetTid = _ctx.TryGetTypeId(targetType);
        if (targetTid == 0 || targetType == _u.ObjectType) return;

        uint ok = _fn.Call("is_unbox_compatible", true, objPtr, _fn.Icon(NcirType.I32, targetTid))!.Value;
        var bDone = _fn.CreateBlock();
        var bFail = _fn.CreateBlock();
        _fn.BrIf(ok, bDone, bFail);

        _fn.SwitchToBlock(bFail);
        if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
        _fn.Call(_ctx.GetColdThrowHelper("System.InvalidCastException"), false);
        _fn.Trap(48);

        _fn.SwitchToBlock(bDone);
    }

    private uint EmitIsInst(uint objPtr, TypeDesc targetType)
    {
        if (targetType is DefinedTypeDesc ndt && ndt.IsNullable) targetType = ndt.TypeArgs[0];
        int targetTid = _ctx.TryGetTypeId(targetType);
        if (targetType == _u.ObjectType) return objPtr;
        if (targetTid == 0) return _fn.Icon(NcirType.Ptr, 0);

        uint resVar = _fn.DeclareVar(NcirType.Ptr);
        var bNull = _fn.CreateBlock();
        var bCheck = _fn.CreateBlock();
        var bDone = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", objPtr, _fn.Icon(NcirType.Ptr, 0)), bNull, bCheck);

        _fn.SwitchToBlock(bNull);
        _fn.DefVar(resVar, _fn.Icon(NcirType.Ptr, 0));
        _fn.Jump(bDone);

        _fn.SwitchToBlock(bCheck);
        uint ok = _fn.Call("is_assignable", true, objPtr, _fn.Icon(NcirType.I32, targetTid))!.Value;
        _fn.DefVar(resVar, _fn.Select(ok, objPtr, _fn.Icon(NcirType.Ptr, 0)));
        _fn.Jump(bDone);

        _fn.SwitchToBlock(bDone);
        return _fn.UseVar(resVar);
    }

    private void EmitCastCheckDynamic(uint objPtr, uint targetTidVal, List<StackItem> stack)
    {
        var bNonNull = _fn.CreateBlock();
        var bDone = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", objPtr, _fn.Icon(NcirType.Ptr, 0)), bDone, bNonNull);

        _fn.SwitchToBlock(bNonNull);
        var bCheck = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", targetTidVal, _fn.Icon(NcirType.I32, 0)), bDone, bCheck);

        _fn.SwitchToBlock(bCheck);
        uint ok = _fn.Call("is_assignable", true, objPtr, targetTidVal)!.Value;
        var bFail = _fn.CreateBlock();
        _fn.BrIf(ok, bDone, bFail);

        _fn.SwitchToBlock(bFail);
        if (_ehRegions.Length > 0) FlushLiveStackRoots(stack);
        _fn.Call(_ctx.GetColdThrowHelper("System.InvalidCastException"), false);
        _fn.Trap(48);

        _fn.SwitchToBlock(bDone);
    }

    private uint EmitIsInstDynamic(uint objPtr, uint targetTidVal)
    {
        uint resVar = _fn.DeclareVar(NcirType.Ptr);
        var bNull = _fn.CreateBlock();
        var bCheck = _fn.CreateBlock();
        var bDone = _fn.CreateBlock();
        _fn.BrIf(_fn.ICmp("eq", objPtr, _fn.Icon(NcirType.Ptr, 0)), bNull, bCheck);

        _fn.SwitchToBlock(bNull);
        _fn.DefVar(resVar, _fn.Icon(NcirType.Ptr, 0));
        _fn.Jump(bDone);

        _fn.SwitchToBlock(bCheck);
        uint ok = _fn.Call("is_assignable", true, objPtr, targetTidVal)!.Value;
        _fn.DefVar(resVar, _fn.Select(ok, objPtr, _fn.Icon(NcirType.Ptr, 0)));
        _fn.Jump(bDone);

        _fn.SwitchToBlock(bDone);
        return _fn.UseVar(resVar);
    }

    private uint EmitComparison(IlOpCode op, StackItem a, StackItem b)
    {
        var (va, vb, rt) = AlignBinaryOperands(a, b);
        bool flt = rt.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
        if (flt)
        {
            string fcc = op switch
            {
                IlOpCode.Ceq => "eq",
                IlOpCode.Cgt => "gt",
                IlOpCode.Cgt_Un => "ugt",
                IlOpCode.Clt => "lt",
                IlOpCode.Clt_Un => "ult",
                _ => "eq"
            };
            return _fn.FCmp(fcc, va, vb);
        }
        string icc = op switch
        {
            IlOpCode.Ceq => "eq",
            IlOpCode.Cgt => "sgt",
            IlOpCode.Cgt_Un => "ugt",
            IlOpCode.Clt => "slt",
            IlOpCode.Clt_Un => "ult",
            _ => "eq"
        };
        return _fn.ICmp(icc, va, vb);
    }

    private uint EmitBranchComparison(IlOpCode op, StackItem a, StackItem b)
    {
        var (va, vb, rt) = AlignBinaryOperands(a, b);
        bool flt = rt.Primitive is PrimitiveKind.Single or PrimitiveKind.Double;
        if (flt)
        {
            string fcc = op switch
            {
                IlOpCode.Beq or IlOpCode.Beq_S => "eq",
                IlOpCode.Bge or IlOpCode.Bge_S => "ge",
                IlOpCode.Bgt or IlOpCode.Bgt_S => "gt",
                IlOpCode.Ble or IlOpCode.Ble_S => "le",
                IlOpCode.Blt or IlOpCode.Blt_S => "lt",
                IlOpCode.Bne_Un or IlOpCode.Bne_Un_S => "ne",
                IlOpCode.Bge_Un or IlOpCode.Bge_Un_S => "uge",
                IlOpCode.Bgt_Un or IlOpCode.Bgt_Un_S => "ugt",
                IlOpCode.Ble_Un or IlOpCode.Ble_Un_S => "ule",
                IlOpCode.Blt_Un or IlOpCode.Blt_Un_S => "ult",
                _ => "eq"
            };
            return _fn.FCmp(fcc, va, vb);
        }
        string icc = op switch
        {
            IlOpCode.Beq or IlOpCode.Beq_S => "eq",
            IlOpCode.Bge or IlOpCode.Bge_S => "sge",
            IlOpCode.Bgt or IlOpCode.Bgt_S => "sgt",
            IlOpCode.Ble or IlOpCode.Ble_S => "sle",
            IlOpCode.Blt or IlOpCode.Blt_S => "slt",
            IlOpCode.Bne_Un or IlOpCode.Bne_Un_S => "ne",
            IlOpCode.Bge_Un or IlOpCode.Bge_Un_S => "uge",
            IlOpCode.Bgt_Un or IlOpCode.Bgt_Un_S => "ugt",
            IlOpCode.Ble_Un or IlOpCode.Ble_Un_S => "ule",
            IlOpCode.Blt_Un or IlOpCode.Blt_Un_S => "ult",
            _ => "eq"
        };
        return _fn.ICmp(icc, va, vb);
    }

    private StackItem EmitConversion(IlOpCode op, StackItem src)
    {
        var sNc = CompilationContext.ToNcirScalarType(src.Type);
        bool sFlt = sNc is NcirType.F32 or NcirType.F64;

        switch (op)
        {
            case IlOpCode.Conv_I1: case IlOpCode.Conv_Ovf_I1: case IlOpCode.Conv_Ovf_I1_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_s_int_sat", NcirType.I32, src.Val)
                    : (sNc == NcirType.I32 ? src.Val : _fn.Conv("i_reduce", NcirType.I32, src.Val));
                return new(_fn.Conv("s_extend", NcirType.I32, _fn.Conv("i_reduce", NcirType.I8, v)), _u.Int32Type);
            }
            case IlOpCode.Conv_U1: case IlOpCode.Conv_Ovf_U1: case IlOpCode.Conv_Ovf_U1_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_u_int_sat", NcirType.I32, src.Val)
                    : (sNc == NcirType.I32 ? src.Val : _fn.Conv("i_reduce", NcirType.I32, src.Val));
                return new(_fn.BinOp("band", v, _fn.Icon(NcirType.I32, 0xFF)), _u.Int32Type);
            }
            case IlOpCode.Conv_I2: case IlOpCode.Conv_Ovf_I2: case IlOpCode.Conv_Ovf_I2_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_s_int_sat", NcirType.I32, src.Val)
                    : (sNc == NcirType.I32 ? src.Val : _fn.Conv("i_reduce", NcirType.I32, src.Val));
                return new(_fn.Conv("s_extend", NcirType.I32, _fn.Conv("i_reduce", NcirType.I16, v)), _u.Int32Type);
            }
            case IlOpCode.Conv_U2: case IlOpCode.Conv_Ovf_U2: case IlOpCode.Conv_Ovf_U2_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_u_int_sat", NcirType.I32, src.Val)
                    : (sNc == NcirType.I32 ? src.Val : _fn.Conv("i_reduce", NcirType.I32, src.Val));
                return new(_fn.BinOp("band", v, _fn.Icon(NcirType.I32, 0xFFFF)), _u.Int32Type);
            }
            case IlOpCode.Conv_I4: case IlOpCode.Conv_Ovf_I4: case IlOpCode.Conv_Ovf_I4_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_s_int_sat", NcirType.I32, src.Val)
                    : (sNc == NcirType.I32 ? src.Val : _fn.Conv("i_reduce", NcirType.I32, src.Val));
                return new(v, _u.Int32Type);
            }
            case IlOpCode.Conv_U4: case IlOpCode.Conv_Ovf_U4: case IlOpCode.Conv_Ovf_U4_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_u_int_sat", NcirType.I32, src.Val)
                    : (sNc == NcirType.I32 ? src.Val : _fn.Conv("i_reduce", NcirType.I32, src.Val));
                return new(v, _u.UInt32Type);
            }
            case IlOpCode.Conv_I8: case IlOpCode.Conv_Ovf_I8:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_s_int_sat", NcirType.I64, src.Val)
                    : (sNc == NcirType.I32 ? _fn.Conv("s_extend", NcirType.I64, src.Val) : src.Val);
                return new(v, _u.Int64Type);
            }
            case IlOpCode.Conv_U8: case IlOpCode.Conv_Ovf_U8: case IlOpCode.Conv_Ovf_I8_Un: case IlOpCode.Conv_Ovf_U8_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_u_int_sat", NcirType.I64, src.Val)
                    : (sNc == NcirType.I32 ? _fn.Conv("u_extend", NcirType.I64, src.Val) : src.Val);
                return new(v, _u.UInt64Type);
            }
            case IlOpCode.Conv_I: case IlOpCode.Conv_Ovf_I:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_s_int_sat", NcirType.Ptr, src.Val)
                    : (sNc == NcirType.I32 ? _fn.Conv("s_extend", NcirType.Ptr, src.Val) : src.Val);
                return new(v, _u.IntPtrType);
            }
            case IlOpCode.Conv_U: case IlOpCode.Conv_Ovf_U: case IlOpCode.Conv_Ovf_I_Un: case IlOpCode.Conv_Ovf_U_Un:
            {
                uint v = sFlt ? _fn.Conv("f_convert_to_u_int_sat", NcirType.Ptr, src.Val)
                    : (sNc == NcirType.I32 ? _fn.Conv("u_extend", NcirType.Ptr, src.Val) : src.Val);
                return new(v, _u.UIntPtrType);
            }
            case IlOpCode.Conv_R4:
            {
                uint v = sNc == NcirType.F32 ? src.Val
                    : sNc == NcirType.F64 ? _fn.FDemote(src.Val)
                    : _fn.Conv("f_convert_from_s_int", NcirType.F32, src.Val);
                return new(v, _u.SingleType);
            }
            case IlOpCode.Conv_R8:
            {
                uint v = sNc == NcirType.F64 ? src.Val
                    : sNc == NcirType.F32 ? _fn.FPromote(src.Val)
                    : _fn.Conv("f_convert_from_s_int", NcirType.F64, src.Val);
                return new(v, _u.DoubleType);
            }
            case IlOpCode.Conv_R_Un:
            {
                uint v = sNc == NcirType.F64 ? src.Val
                    : sNc == NcirType.F32 ? _fn.FPromote(src.Val)
                    : _fn.Conv("f_convert_from_u_int", NcirType.F64, src.Val);
                return new(v, _u.DoubleType);
            }
            default:
                return src;
        }
    }
}

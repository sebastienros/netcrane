// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using NetCrane.Frontend.Analysis;
using NetCrane.Frontend.IR;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Lowering;

/// <summary>
/// Emits NCIR functions for CoreLib intrinsics, InternalCalls, P/Invokes, Delegates, and synthetic array methods.
/// </summary>
public static class IntrinsicLowerer
{
    public static bool TryEmitSpecialMethod(CompilationContext ctx, MethodDesc method)
    {
        if (method.IsSyntheticArrayMethod)
        {
            EmitSyntheticArrayMethod(ctx, method);
            return true;
        }
        if (method.DeclaringType.IsDelegate && method.IsRuntimeImpl)
        {
            EmitDelegateMethod(ctx, method);
            return true;
        }
        if (method.IsPInvoke)
        {
            EmitPInvokeWrapper(ctx, method);
            return true;
        }
        if (method.IsInternalCall || ReachabilityAnalyzer.IsReplacedIntrinsic(method))
        {
            EmitIntrinsicOrInternalCall(ctx, method);
            return true;
        }
        return false;
    }

    private static NcirFunction BeginFunction(CompilationContext ctx, MethodDesc method, out uint[] paramVars)
    {
        var (ps, rets) = ctx.GetManagedSignature(method);
        var fn = new NcirFunction { Name = method.SymbolName };
        paramVars = new uint[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            fn.Params.Add(ps[i]);
            paramVars[i] = fn.DeclareVar(ps[i]);
        }
        foreach (var r in rets) fn.Returns.Add(r);
        fn.SwitchToBlock(fn.CreateBlock());
        return fn;
    }

    public static bool IsNonTargetOsPInvoke(MethodDesc method, LoadedAssembly coreLib) =>
        IsNonTargetOsPInvoke(
            method.DllImportModule,
            isCoreLib: method.Assembly == coreLib,
            isLinux: OperatingSystem.IsLinux(),
            isMacOs: OperatingSystem.IsMacOS(),
            isWindows: OperatingSystem.IsWindows());

    public static bool IsNonTargetOsPInvoke(string? module, bool isCoreLib, bool isLinux, bool isMacOs, bool isWindows)
    {
        if (string.IsNullOrEmpty(module)) return true;
        if (string.Equals(module, "QCall", StringComparison.OrdinalIgnoreCase)) return true;
        if (isLinux)
        {
            if (module.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                module.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
                module.StartsWith("api-ms-", StringComparison.OrdinalIgnoreCase) ||
                module.StartsWith("/System/Library/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(module, "libproc", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(module, "libSystem", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        else if (isMacOs)
        {
            if (module.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                module.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                module.StartsWith("api-ms-", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        else if (isWindows)
        {
            // NetWasm.CoreLib declares standard C math functions (sin, cos, pow, ...) in RuntimeImports.Libm.cs
            // via [LibraryImport("libc")], which link directly against MSVC UCRT on Windows.
            if (module.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                module.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
                module.StartsWith("/System/Library/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(module, "libproc", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(module, "libSystem", StringComparison.OrdinalIgnoreCase) ||
                (!isCoreLib && string.Equals(module, "libc", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static void EmitPInvokeWrapper(CompilationContext ctx, MethodDesc method)
    {
        var fn = BeginFunction(ctx, method, out var pVars);

        if (IsNonTargetOsPInvoke(method, ctx.Universe.CoreLib) || method.ReturnType.IsStruct)
        {
            fn.Call(ctx.GetColdThrowHelper("System.PlatformNotSupportedException"), false);
            fn.Trap(11);
            ctx.Module.Functions.Add(fn);
            return;
        }

        bool sigMatches = ctx.EnsurePInvokeExtern(method);

        var cParamTypes = new NcirType[method.ParamTypes.Length];
        var cArgs = new uint[method.ParamTypes.Length];
        for (int i = 0; i < method.ParamTypes.Length; i++)
        {
            uint v = fn.UseVar(pVars[i]);
            var mTy = CompilationContext.ToNcirScalarType(method.ParamTypes[i]);
            var cTy = CompilationContext.ToPInvokeNcirType(method.ParamTypes[i]);
            cParamTypes[i] = cTy;
            if (mTy != cTy)
            {
                v = fn.Conv("i_reduce", cTy, v);
            }
            cArgs[i] = v;
        }

        string entry = method.DllImportEntryPoint!;
        if (method.DllImportSetLastError)
        {
            fn.Call("netcrane_set_errno", false, fn.Icon(NcirType.I32, 0));
        }

        if (method.ReturnType.Primitive == PrimitiveKind.Void)
        {
            if (sigMatches)
                fn.Call(entry, false, cArgs);
            else
                fn.CallIndirect(fn.FuncAddr(entry), cParamTypes, null, cArgs);
            if (method.DllImportSetLastError)
            {
                uint err = fn.Call("netcrane_get_errno", true)!.Value;
                fn.Call("netcrane_set_last_pinvoke_error", false, err);
            }
            fn.Return();
        }
        else
        {
            var mRet = CompilationContext.ToNcirScalarType(method.ReturnType);
            var cRet = CompilationContext.ToPInvokeNcirType(method.ReturnType);
            uint rv = sigMatches
                ? fn.Call(entry, true, cArgs)!.Value
                : fn.CallIndirect(fn.FuncAddr(entry), cParamTypes, cRet, cArgs)!.Value;
            if (method.DllImportSetLastError)
            {
                uint err = fn.Call("netcrane_get_errno", true)!.Value;
                fn.Call("netcrane_set_last_pinvoke_error", false, err);
            }
            if (cRet != mRet)
            {
                bool signed = method.ReturnType.Primitive is PrimitiveKind.SByte or PrimitiveKind.Int16;
                rv = fn.Conv(signed ? "s_extend" : "u_extend", mRet, rv);
            }
            fn.Return(rv);
        }

        ctx.Module.Functions.Add(fn);
    }

    private static void EmitDelegateMethod(CompilationContext ctx, MethodDesc method)
    {
        var fn = BeginFunction(ctx, method, out var pVars);
        var delLayout = ctx.Layout.GetLayout(ctx.Universe.DelegateType);
        int targetOff = delLayout.InstanceFields.First(f => f.Field.Name == "_target").Offset;
        int methodIdOff = delLayout.InstanceFields.First(f => f.Field.Name == "MethodId").Offset;
        int listOff = delLayout.InstanceFields.First(f => f.Field.Name == "_invocationList").Offset;
        int countOff = delLayout.InstanceFields.First(f => f.Field.Name == "_invocationCount").Offset;

        if (method.IsConstructor)
        {
            // .ctor(object target, IntPtr methodPtr) -> methodPtr carries 1-based MethodId!
            uint self = fn.UseVar(pVars[0]);
            uint target = fn.UseVar(pVars[1]);
            uint methodPtr = fn.UseVar(pVars[2]);
            fn.Store(target, self, targetOff);
            if (ctx.EmitWriteBarriers)
            {
                uint slotAddr = fn.BinOp("i_add", self, fn.Icon(NcirType.Ptr, targetOff));
                CompilationContext.EmitInlineWriteBarrier(ctx, fn, slotAddr);
            }
            uint mid32 = fn.Conv("i_reduce", NcirType.I32, methodPtr);
            fn.Store(mid32, self, methodIdOff);
            fn.Store(fn.Icon(NcirType.Ptr, 0), self, listOff);
            fn.Store(fn.Icon(NcirType.I32, 0), self, countOff);
            fn.Return();
            ctx.Module.Functions.Add(fn);
            return;
        }

        if (method.Name == "Invoke")
        {
            // Check _invocationList: if null, invoke single target; else loop through _invocationList[0..count-1]
            uint self = fn.UseVar(pVars[0]);
            uint invList = fn.Load(NcirType.Ptr, self, listOff);
            var (sigParams, sigRets) = ctx.GetManagedSignature(method);
            NcirType? retTy = sigRets.Length > 0 ? sigRets[0] : null;
            uint? retVar = retTy.HasValue ? fn.DeclareVar(retTy.Value) : null;

            var bSingle = fn.CreateBlock();
            var bMulti = fn.CreateBlock();
            var bLoop = fn.CreateBlock();
            var bBody = fn.CreateBlock();
            var bDone = fn.CreateBlock();

            uint isSingle = fn.ICmp("eq", invList, fn.Icon(NcirType.Ptr, 0));
            fn.BrIf(isSingle, bSingle, bMulti);

            // Helper to call one leaf delegate
            uint? EmitLeafCall(uint delObj)
            {
                uint targ = fn.Load(NcirType.Ptr, delObj, targetOff);
                uint mid = fn.ULoad32(NcirType.Ptr, delObj, methodIdOff);
                uint table = fn.GlobalAddr(CompilationContext.DelegateTableSymbol);
                uint off = fn.BinOp("i_mul", mid, fn.Icon(NcirType.Ptr, 8));
                uint fnPtr = fn.Load(NcirType.Ptr, fn.BinOp("i_add", table, off), 0);
                uint[] args = new uint[sigParams.Length];
                args[0] = targ;
                for (int i = 1; i < sigParams.Length; i++) args[i] = fn.UseVar(pVars[i]);
                return fn.CallIndirect(fnPtr, sigParams, retTy, args);
            }

            fn.SwitchToBlock(bSingle);
            uint? singleRes = EmitLeafCall(self);
            if (retVar.HasValue) fn.DefVar(retVar.Value, singleRes!.Value);
            fn.Jump(bDone);

            fn.SwitchToBlock(bMulti);
            uint idxVar = fn.DeclareVar(NcirType.I32);
            uint cntVar = fn.DeclareVar(NcirType.I32);
            fn.DefVar(idxVar, fn.Icon(NcirType.I32, 0));
            fn.DefVar(cntVar, fn.Load(NcirType.I32, self, countOff));
            fn.Jump(bLoop);

            fn.SwitchToBlock(bLoop);
            uint idx = fn.UseVar(idxVar);
            uint cnt = fn.UseVar(cntVar);
            uint cond = fn.ICmp("slt", idx, cnt);
            fn.BrIf(cond, bBody, bDone);

            fn.SwitchToBlock(bBody);
            uint idx64 = fn.Conv("u_extend", NcirType.Ptr, fn.UseVar(idxVar));
            uint elemOff = fn.BinOp("i_add", fn.Icon(NcirType.Ptr, TargetLayoutEngine.ArrayInlineDataOffset),
                fn.BinOp("i_mul", idx64, fn.Icon(NcirType.Ptr, 8)));
            uint leaf = fn.Load(NcirType.Ptr, fn.BinOp("i_add", invList, elemOff), 0);
            uint? multiRes = EmitLeafCall(leaf);
            if (retVar.HasValue) fn.DefVar(retVar.Value, multiRes!.Value);
            fn.DefVar(idxVar, fn.BinOp("i_add", fn.UseVar(idxVar), fn.Icon(NcirType.I32, 1)));
            fn.Jump(bLoop);

            fn.SwitchToBlock(bDone);
            if (retVar.HasValue) fn.Return(fn.UseVar(retVar.Value));
            else fn.Return();

            ctx.Module.Functions.Add(fn);
            return;
        }

        // BeginInvoke/EndInvoke not supported
        fn.Call(ctx.GetColdThrowHelper("System.PlatformNotSupportedException"), false);
        fn.Trap(12);
        ctx.Module.Functions.Add(fn);
    }

    private static void EmitSyntheticArrayMethod(CompilationContext ctx, MethodDesc method)
    {
        // Multi-dimensional array .ctor / Get / Set / Address
        var fn = BeginFunction(ctx, method, out var pVars);
        fn.Call(ctx.GetColdThrowHelper("System.PlatformNotSupportedException"), false);
        fn.Trap(13);
        ctx.Module.Functions.Add(fn);
    }

    private static void EmitIntrinsicOrInternalCall(CompilationContext ctx, MethodDesc method)
    {
        var fn = BeginFunction(ctx, method, out var pVars);
        string decl = method.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : method.DeclaringType.FullName;
        string name = method.Name;

        // 1. System.Runtime.CompilerServices.Unsafe
        if (decl == "System.Runtime.CompilerServices.Unsafe")
        {
            EmitUnsafeIntrinsic(ctx, fn, method, pVars);
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 2. System.String intrinsics
        if (decl == "System.String")
        {
            switch (name)
            {
                case "get_Length":
                    fn.Return(fn.Load(NcirType.I32, fn.UseVar(pVars[0]), TargetLayoutEngine.StringLengthOffset, NcirMemFlags.ReadOnly));
                    break;
                case "get_Chars":
                {
                    uint str = fn.UseVar(pVars[0]);
                    uint idx = fn.UseVar(pVars[1]);
                    uint len = fn.Load(NcirType.I32, str, TargetLayoutEngine.StringLengthOffset, NcirMemFlags.ReadOnly);
                    var bOk = fn.CreateBlock();
                    var bOob = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("ult", idx, len), bOk, bOob);
                    fn.SwitchToBlock(bOob);
                    fn.Call(ctx.GetColdThrowHelper("System.IndexOutOfRangeException"), false);
                    fn.Trap(14);
                    fn.SwitchToBlock(bOk);
                    uint off = fn.BinOp("i_add", fn.Icon(NcirType.Ptr, TargetLayoutEngine.StringDataOffset),
                        fn.BinOp("i_mul", fn.Conv("u_extend", NcirType.Ptr, idx), fn.Icon(NcirType.Ptr, 2)));
                    fn.Return(fn.ULoad16(NcirType.I32, fn.BinOp("i_add", str, off), 0));
                    break;
                }
                case "GetRawStringData":
                    fn.Return(fn.BinOp("i_add", fn.UseVar(pVars[0]), fn.Icon(NcirType.Ptr, TargetLayoutEngine.StringDataOffset)));
                    break;
                case "FastAllocateString":
                {
                    uint len = fn.UseVar(pVars[0]);
                    int strTid = ctx.GetTypeId(ctx.Universe.StringType);
                    if (ctx.HasInlineAllocationRuns)
                    {
                        // Inline bump-run fast path for small strings (len <= 112 -> bytes <= 238, slot <= 256):
                        // runs are pre-zeroed by the collector so trailing NUL is already 0!
                        int overhead = ctx.Gc == GcKind.Compact ? 8 : 1;
                        var bCheckRun = fn.CreateBlock();
                        var bFast = fn.CreateBlock();
                        var bSlow = fn.CreateBlock();
                        fn.BrIf(fn.ICmp("ule", len, fn.Icon(NcirType.I32, 112)), bCheckRun, bSlow);

                        fn.SwitchToBlock(bCheckRun);
                        uint len64 = fn.Conv("u_extend", NcirType.Ptr, len);
                        uint bytes = fn.BinOp("i_add", fn.BinOp("ishl", len64, fn.Icon(NcirType.Ptr, 1)),
                            fn.Icon(NcirType.Ptr, TargetLayoutEngine.StringDataOffset + 2));
                        uint slot = fn.BinOp("band", fn.BinOp("i_add", bytes, fn.Icon(NcirType.Ptr, overhead + 15)), fn.Icon(NcirType.Ptr, ~15L));
                        // containsRefs == false -> runIndex = (slot / 16 - 1) * 2; byteOffset = runIndex * 16 = (slot - 16) * 2
                        uint byteOffset = fn.BinOp("ishl", fn.BinOp("i_sub", slot, fn.Icon(NcirType.Ptr, 16)), fn.Icon(NcirType.Ptr, 1));
                        uint runsPtr = fn.Load(NcirType.Ptr, fn.GlobalAddr("collector_allocation_runs"), 0, NcirMemFlags.NoTrap);
                        uint runEntry = fn.BinOp("i_add", runsPtr, byteOffset);
                        uint cur = fn.Load(NcirType.Ptr, runEntry, 0, NcirMemFlags.NoTrap);
                        uint end = fn.Load(NcirType.Ptr, runEntry, 8, NcirMemFlags.NoTrap);
                        uint avail = fn.BinOp("i_sub", end, cur);
                        fn.BrIf(fn.ICmp("uge", avail, slot), bFast, bSlow);

                        fn.SwitchToBlock(bFast);
                        fn.Store(fn.BinOp("i_add", cur, slot), runEntry, 0, NcirMemFlags.NoTrap);
                        fn.Store32(fn.Icon(NcirType.I32, strTid), cur, 0, NcirMemFlags.NoTrap);
                        fn.Store32(len, cur, TargetLayoutEngine.StringLengthOffset, NcirMemFlags.NoTrap);
                        fn.Return(cur);

                        fn.SwitchToBlock(bSlow);
                    }
                    uint str = fn.Call("allocate_string", true,
                        fn.Icon(NcirType.I32, 0),
                        len,
                        fn.Icon(NcirType.I32, strTid))!.Value;
                    var bOk = fn.CreateBlock();
                    var bOom = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("ne", str, fn.Icon(NcirType.Ptr, 0)), bOk, bOom);
                    fn.SwitchToBlock(bOom);
                    fn.Call(ctx.GetColdThrowHelper("System.OutOfMemoryException"), false);
                    fn.Trap(15);
                    fn.SwitchToBlock(bOk);
                    fn.Return(str);
                    break;
                }
                default:
                    fn.Call(ctx.GetColdThrowHelper("System.PlatformNotSupportedException"), false);
                    fn.Trap(16);
                    break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 3. System.Object
        if (decl == "System.Object")
        {
            if (name == "GetType")
            {
                uint obj = fn.UseVar(pVars[0]);
                uint tid = fn.Load(NcirType.I32, obj, 0, NcirMemFlags.ReadOnly);
                uint typeObj = fn.Call("get_type_object", true, tid, fn.Icon(NcirType.I32, ctx.GetTypeId(ctx.Universe.RuntimeTypeType)))!.Value;
                fn.Return(typeObj);
            }
            else if (name == "MemberwiseClone")
            {
                uint cloned = fn.Call("object_clone", true, fn.UseVar(pVars[0]))!.Value;
                fn.Return(cloned);
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 4. System.Type
        if (decl == "System.Type")
        {
            switch (name)
            {
                case "GetTypeFromHandle":
                case "GetTypeFromSemanticId":
                {
                    // RuntimeTypeHandle is a 4-byte struct passed by ptr, OR int semanticId!
                    uint tid = method.ParamTypes[0].IsStruct
                        ? fn.Load(NcirType.I32, fn.UseVar(pVars[0]), 0)
                        : fn.UseVar(pVars[0]);
                    var bZero = fn.CreateBlock();
                    var bValid = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("eq", tid, fn.Icon(NcirType.I32, 0)), bZero, bValid);
                    fn.SwitchToBlock(bZero);
                    fn.Return(fn.Icon(NcirType.Ptr, 0));
                    fn.SwitchToBlock(bValid);
                    uint typeObj = fn.Call("get_type_object", true, tid, fn.Icon(NcirType.I32, ctx.GetTypeId(ctx.Universe.RuntimeTypeType)))!.Value;
                    fn.Return(typeObj);
                    break;
                }
                case "InternalGetFacts":
                    fn.Return(fn.GlobalAddr(CompilationContext.TypeTableSymbol));
                    break;
                case "InternalGetBaseTypeId":
                    fn.Return(fn.Call("type_base_id", true, fn.UseVar(pVars[0]))!.Value);
                    break;
                case "InternalIsTypeAssignable":
                    fn.Return(fn.Call("type_is_assignable", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value);
                    break;
                case "get_Name":
                case "get_FullName":
                {
                    uint thisObj = fn.UseVar(pVars[0]);
                    uint tid = fn.Load(NcirType.I32, thisObj, TargetLayoutEngine.ObjectHeaderSize, NcirMemFlags.ReadOnly);
                    string tbl = name == "get_Name" ? ctx.EnsureTypeNameTable() : ctx.EnsureTypeFullNameTable();
                    uint off = fn.BinOp("i_mul", fn.Conv("u_extend", NcirType.Ptr, tid), fn.Icon(NcirType.Ptr, 8));
                    uint strPtr = fn.Load(NcirType.Ptr, fn.BinOp("i_add", fn.GlobalAddr(tbl), off), 0, NcirMemFlags.RodataTable);
                    fn.Return(strPtr);
                    break;
                }
                default:
                    fn.Return(fn.Icon(NcirType.I32, 0));
                    break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 5. IntPtr / UIntPtr Size
        if (decl is "System.IntPtr" or "System.UIntPtr" && name == "get_Size")
        {
            fn.Return(fn.Icon(NcirType.I32, 8));
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 6. RuntimeHelpers
        if (decl == "System.Runtime.CompilerServices.RuntimeHelpers")
        {
            EmitRuntimeHelpersIntrinsic(ctx, fn, method, pVars);
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 7. MemoryMarshal
        if (decl == "System.Runtime.InteropServices.MemoryMarshal")
        {
            if (name == "GetArrayDataReference")
            {
                uint arr = fn.UseVar(pVars[0]);
                fn.Return(fn.Load(NcirType.Ptr, arr, TargetLayoutEngine.ArrayDataPointerOffset));
            }
            else if (name == "GetReference")
            {
                // Span<T>/ReadOnlySpan<T> first field is ref T _reference!
                uint spanPtr = fn.UseVar(pVars[0]);
                fn.Return(fn.Load(NcirType.Ptr, spanPtr, 0));
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 8. Buffer
        if (decl == "System.Buffer")
        {
            if (name == "Memmove")
            {
                uint dst = fn.UseVar(pVars[0]);
                uint src = fn.UseVar(pVars[1]);
                uint len = fn.UseVar(pVars[2]);
                if (method.MethodTypeArgs.Length == 1)
                {
                    int elemSz = ctx.Layout.GetLayout(method.MethodTypeArgs[0]).StorageSize;
                    len = fn.BinOp("i_mul", len, fn.Icon(NcirType.Ptr, elemSz));
                }
                fn.Call("netcrane_memmove", false, dst, src, len);
                if (ctx.EmitWriteBarriers && method.MethodTypeArgs.Length == 1 && TypeContainsRefs(ctx, method.MethodTypeArgs[0]))
                {
                    fn.Call("record_reference_writes", false, dst, len);
                }
                fn.Return();
            }
            else if (name == "ZeroMemory")
            {
                fn.Call("netcrane_memzero", false, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]));
                fn.Return();
            }
            else if (name == "RecordReferenceWrites")
            {
                if (ctx.EmitWriteBarriers)
                    fn.Call("record_reference_writes", false, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]));
                fn.Return();
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 9. Array InternalCalls & intrinsics
        if (decl == "System.Array")
        {
            switch (name)
            {
                case "get_Length":
                    fn.Return(fn.Load(NcirType.I32, fn.UseVar(pVars[0]), TargetLayoutEngine.ArrayLengthOffset));
                    break;
                case "get_NativeLength":
                    fn.Return(fn.Conv("u_extend", NcirType.Ptr, fn.Load(NcirType.I32, fn.UseVar(pVars[0]), TargetLayoutEngine.ArrayLengthOffset)));
                    break;
                case "get_Rank":
                    fn.Return(fn.Call("array_rank", true, fn.UseVar(pVars[0]))!.Value);
                    break;
                case "GetLength":
                    fn.Return(fn.Call("array_get_length", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value);
                    break;
                case "GetLowerBound":
                    fn.Return(fn.Call("array_get_lower_bound", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value);
                    break;
                case "InternalClone":
                    fn.Return(fn.Call("array_clone", true,
                        fn.UseVar(pVars[0]),
                        fn.Icon(NcirType.I32, 0),
                        fn.Icon(NcirType.I32, -1))!.Value);
                    break;
                case "InternalCopy":
                    fn.Return(fn.Call("array_copy", true,
                        fn.UseVar(pVars[0]), fn.UseVar(pVars[1]),
                        fn.UseVar(pVars[2]), fn.UseVar(pVars[3]),
                        fn.UseVar(pVars[4]))!.Value);
                    break;
                case "InternalClear":
                    fn.Call("array_clear", false, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]), fn.UseVar(pVars[2]));
                    fn.Return();
                    break;
                case "InternalGetValue":
                    fn.Return(fn.Call("array_get_value", true,
                        fn.UseVar(pVars[0]), fn.UseVar(pVars[1]),
                        fn.Icon(NcirType.I32, 0), fn.Icon(NcirType.Ptr, 0))!.Value);
                    break;
                case "InternalSetValue":
                    fn.Return(fn.Call("array_set_value", true,
                        fn.UseVar(pVars[0]), fn.UseVar(pVars[1]), fn.UseVar(pVars[2]),
                        fn.Icon(NcirType.I32, 0), fn.Icon(NcirType.Ptr, 0))!.Value);
                    break;
                case "InternalElementType":
                {
                    uint elemTid = fn.Load(NcirType.I32, fn.UseVar(pVars[0]), TargetLayoutEngine.ArrayElementTypeIdOffset, NcirMemFlags.ReadOnly);
                    uint typeObj = fn.Call("get_type_object", true, elemTid, fn.Icon(NcirType.I32, ctx.GetTypeId(ctx.Universe.RuntimeTypeType)))!.Value;
                    fn.Return(typeObj);
                    break;
                }
                case "InternalCreateInstance":
                {
                    uint elemTid = fn.UseVar(pVars[0]);
                    uint len = fn.UseVar(pVars[1]);
                    string tblSym = ctx.EnsureSzArrayMetaByElemTable();
                    uint elemTid64 = fn.Conv("u_extend", NcirType.Ptr, elemTid);
                    uint entryAddr = fn.BinOp("i_add", fn.GlobalAddr(tblSym), fn.BinOp("ishl", elemTid64, fn.Icon(NcirType.Ptr, 3)));
                    uint arrTid = fn.Load(NcirType.I32, entryAddr, 0, NcirMemFlags.RodataTable);
                    uint elemSz = fn.Load(NcirType.I32, entryAddr, 4, NcirMemFlags.RodataTable);
                    var bNull = fn.CreateBlock();
                    var bHasArr = fn.CreateBlock();
                    var bRef = fn.CreateBlock();
                    var bVal = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("eq", arrTid, fn.Icon(NcirType.I32, 0)), bNull, bHasArr);
                    fn.SwitchToBlock(bNull);
                    fn.Return(fn.Icon(NcirType.Ptr, 0));
                    fn.SwitchToBlock(bHasArr);
                    fn.BrIf(fn.ICmp("eq", elemSz, fn.Icon(NcirType.I32, 0)), bRef, bVal);
                    fn.SwitchToBlock(bRef);
                    fn.Return(fn.Call("allocate_reference_array", true, len, arrTid, elemTid)!.Value);
                    fn.SwitchToBlock(bVal);
                    fn.Return(fn.Call("allocate_value_array", true, len, arrTid, elemTid, elemSz)!.Value);
                    break;
                }
                default:
                    fn.Return(fn.Icon(NcirType.Ptr, 0));
                    break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 9b. System.ValueType & System.Enum runtime hooks
        if (decl == "System.ValueType")
        {
            if (name == "Equals")
            {
                fn.Return(fn.Call("runtime_helpers_equals", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value);
                ctx.Module.Functions.Add(fn);
                return;
            }
            if (name == "GetHashCode")
            {
                fn.Return(fn.Call("value_type_hash_code", true, fn.UseVar(pVars[0]))!.Value);
                ctx.Module.Functions.Add(fn);
                return;
            }
        }
        if (decl == "System.Enum")
        {
            if (name == "InternalGetMetadata")
            {
                if (method.MethodTypeArgs.Length == 1)
                {
                    if (method.MethodTypeArgs[0] is DefinedTypeDesc enumDt && enumDt.IsEnum)
                    {
                        string metaSym = ctx.EnsureEnumMetadata(enumDt);
                        fn.Return(fn.GlobalAddr(metaSym));
                    }
                    else
                    {
                        fn.Return(fn.Icon(NcirType.Ptr, 0));
                    }
                    ctx.Module.Functions.Add(fn);
                    return;
                }
                if (method.ParamTypes.Length == 1)
                {
                    uint enumTypeObj = fn.UseVar(pVars[0]);
                    uint tid = fn.Load(NcirType.I32, enumTypeObj, TargetLayoutEngine.ObjectHeaderSize, NcirMemFlags.ReadOnly);
                    string tblSym = ctx.EnsureEnumMetadataTable();
                    uint off = fn.BinOp("ishl", fn.Conv("u_extend", NcirType.Ptr, tid), fn.Icon(NcirType.Ptr, 3));
                    uint metaPtr = fn.Load(NcirType.Ptr, fn.BinOp("i_add", fn.GlobalAddr(tblSym), off), 0, NcirMemFlags.RodataTable);
                    fn.Return(metaPtr);
                    ctx.Module.Functions.Add(fn);
                    return;
                }
            }
            if (name == "InternalBoxEnum" && method.ParamTypes.Length == 2)
            {
                uint enumTypeObj = fn.UseVar(pVars[0]);
                uint rawVal = fn.UseVar(pVars[1]);
                uint tid = fn.Load(NcirType.I32, enumTypeObj, TargetLayoutEngine.ObjectHeaderSize, NcirMemFlags.ReadOnly);
                uint obj = fn.Call("allocate_object", true,
                    fn.Icon(NcirType.Ptr, 16),
                    tid,
                    fn.Icon(NcirType.I32, 0))!.Value;
                fn.Store(rawVal, obj, TargetLayoutEngine.ObjectHeaderSize);
                fn.Return(obj);
                ctx.Module.Functions.Add(fn);
                return;
            }
        }

        // 10. GC & Lifetime Runtime Hooks
        if (decl == "System.GCCollectionRuntime")
        {
            switch (name)
            {
                case "Collect": fn.Call("collect", false); fn.Return(); break;
                case "CollectYoung": fn.Call("gc_collect_young", false); fn.Return(); break;
                case "CollectWhenIdle": fn.Return(fn.Icon(NcirType.I32, 0)); break;
                case "CollectWhenQuiet": fn.Return(fn.Icon(NcirType.I32, 0)); break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.GC")
        {
            switch (name)
            {
                case "SuppressFinalize":
                    fn.Call("suppress_finalize", false, fn.UseVar(pVars[0]));
                    fn.Return();
                    break;
                case "ReRegisterForFinalize":
                    fn.Call("reregister_for_finalize", false, fn.UseVar(pVars[0]));
                    fn.Return();
                    break;
                case "get_HasGenerations":
                    fn.Return(fn.Icon(NcirType.I32, ctx.Gc == GcKind.NetWasmGen ? 1 : 0));
                    break;
                case "InternalAllocateUninitializedArray":
                {
                    var elem = method.MethodTypeArgs[0];
                    var arrTy = ctx.Universe.MakeSzArray(elem);
                    int arrTid = ctx.TryGetTypeId(arrTy);
                    int elemTid = ctx.TryGetTypeId(elem);
                    int elemSz = ctx.Layout.GetLayout(elem).StorageSize;
                    uint res = fn.Call("allocate_uninitialized_value_array", true,
                        fn.UseVar(pVars[0]), fn.Icon(NcirType.I32, arrTid),
                        fn.Icon(NcirType.I32, elemTid), fn.Icon(NcirType.I32, elemSz))!.Value;
                    fn.Return(res);
                    break;
                }
            }
            ctx.Module.Functions.Add(fn);
            return;
        }

        if (decl == "System.ObjectIdentityRuntime" && name == "GetHashCode")
        {
            fn.Return(fn.Call("object_identity_hash", true, fn.UseVar(pVars[0]))!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.MarvinSeedRuntime")
        {
            fn.Return(fn.Call("runtime_random_seed", true)!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.GCMetricRuntime")
        {
            fn.Return(fn.Call("gc_get_metric", true, fn.UseVar(pVars[0]))!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.GCMetricSupportRuntime")
        {
            fn.Return(fn.Call("gc_metric_is_supported", true, fn.UseVar(pVars[0]))!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.GCGenerationRuntime")
        {
            fn.Return(fn.Call("gc_object_generation", true, fn.UseVar(pVars[0]))!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.GCFinalizerRuntime")
        {
            if (name == "WaitForPending")
            {
                fn.Call("gc_wait_for_pending_finalizers", false);
                fn.Return();
            }
            else
            {
                fn.Call("finalizer_safepoint", true);
                fn.Return(fn.Icon(NcirType.Ptr, 0));
            }
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.WeakReferenceRuntime")
        {
            switch (name)
            {
                case "Create": fn.Return(fn.Call("weak_handle_new", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value); break;
                case "Get": fn.Return(fn.Call("weak_handle_get", true, fn.UseVar(pVars[0]))!.Value); break;
                case "Set": fn.Call("weak_handle_set", false, fn.UseVar(pVars[0]), fn.UseVar(pVars[1])); fn.Return(); break;
                case "Release": fn.Call("weak_handle_release", false, fn.UseVar(pVars[0])); fn.Return(); break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.GCHandleRuntime")
        {
            switch (name)
            {
                case "Create": fn.Return(fn.Call("gc_handle_new", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value); break;
                case "Get": fn.Return(fn.Call("gc_handle_get", true, fn.UseVar(pVars[0]))!.Value); break;
                case "Set": fn.Call("gc_handle_set", false, fn.UseVar(pVars[0]), fn.UseVar(pVars[1])); fn.Return(); break;
                case "Release": fn.Call("gc_handle_release", false, fn.UseVar(pVars[0])); fn.Return(); break;
                case "Address": fn.Return(fn.Call("gc_handle_address", true, fn.UseVar(pVars[0]))!.Value); break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Runtime.CompilerServices.ConditionalWeakTableRuntime")
        {
            switch (name)
            {
                case "Create": fn.Return(fn.Call("ephemeron_handle_new", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value); break;
                case "GetKey": fn.Return(fn.Call("ephemeron_handle_get_key", true, fn.UseVar(pVars[0]))!.Value); break;
                case "GetValue": fn.Return(fn.Call("ephemeron_handle_get_value", true, fn.UseVar(pVars[0]))!.Value); break;
                case "SetTargetToNull": fn.Call("ephemeron_handle_set_target_to_null", false, fn.UseVar(pVars[0])); fn.Return(); break;
                case "SetValue": fn.Call("ephemeron_handle_set_value", false, fn.UseVar(pVars[0]), fn.UseVar(pVars[1])); fn.Return(); break;
                case "Release": fn.Call("ephemeron_handle_release", false, fn.UseVar(pVars[0])); fn.Return(); break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Runtime.InteropServices.NativeMemory")
        {
            switch (name)
            {
                case "Alloc": fn.Return(fn.Call("native_alloc", true, fn.UseVar(pVars[0]))!.Value); break;
                case "Free": fn.Call("native_free", false, fn.UseVar(pVars[0])); fn.Return(); break;
                case "Realloc": fn.Return(fn.Call("native_realloc", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value); break;
                case "AlignedFree": fn.Call("native_aligned_free", false, fn.UseVar(pVars[0])); fn.Return(); break;
                case "AlignedAllocCore": fn.Return(fn.Call("native_aligned_alloc", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value); break;
                case "AlignedReallocCore": fn.Return(fn.Call("native_aligned_realloc", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]), fn.UseVar(pVars[2]))!.Value); break;
                default: fn.Return(fn.Icon(NcirType.Ptr, 0)); break;
            }
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.PreallocatedOutOfMemoryException" && name == "GetInstance")
        {
            fn.Return(fn.GlobalAddr(CompilationContext.PreallocatedOomSymbol));
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Runtime.ExceptionServices.ExceptionDispatchInfo" && name == "InternalThrow")
        {
            fn.Call("netcrane_rethrow", false, fn.UseVar(pVars[0]));
            fn.Trap(17);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.DispatchMissRuntime")
        {
            fn.Call("report_dispatch_miss", false);
            fn.Trap(18);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.DelegateRuntime" && name == "Clone")
        {
            fn.Return(fn.Call("object_clone", true, fn.UseVar(pVars[0]))!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 10b. Generic AOT factories (ArraySortHelper<T>, Comparer<T>, EqualityComparer<T>)
        var factoryTarget = ReachabilityAnalyzer.ResolveGenericFactoryType(ctx.Universe, method);
        if (factoryTarget is not null)
        {
            var layout = ctx.Layout.GetLayout(factoryTarget);
            int tid = ctx.GetTypeId(factoryTarget);
            uint rf = fn.Call("root_frame_enter", true, fn.Icon(NcirType.I32, 1))!.Value;
            fn.Store(fn.Icon(NcirType.Ptr, 0), rf);
            uint obj = fn.Call("allocate_object", true,
                fn.Icon(NcirType.Ptr, layout.ObjectSize),
                fn.Icon(NcirType.I32, tid),
                fn.Icon(NcirType.I32, layout.ObjectRefBitmap.Any(b => b) ? 1 : 0))!.Value;
            fn.Store(obj, rf);
            var ctor = ctx.Universe.GetDeclaredMethods(factoryTarget)
                .FirstOrDefault(m => m.IsConstructor && m.ParamTypes.Length == 0 && ctx.World.ReachableMethods.Contains(m));
            if (ctor is not null)
                fn.Call(ctx.GetMethodSymbol(ctor), false, obj);
            uint res = fn.Load(NcirType.Ptr, rf);
            fn.Call("root_frame_leave", false, rf);
            fn.Return(res);
            ctx.Module.Functions.Add(fn);
            return;
        }

        if (Vector128Intrinsics.CanHandle(method))
        {
            int argCount = method.ParamTypes.Length;
            var args = new uint[argCount];
            for (int i = 0; i < argCount; i++) args[i] = fn.UseVar(pVars[i]);
            uint? sretAddr = method.ReturnType.IsStruct ? fn.UseVar(pVars[^1]) : null;
            uint? rv = Vector128Intrinsics.Emit(ctx, fn, method, args, sretAddr);
            if (method.ReturnType.Primitive == PrimitiveKind.Void || method.ReturnType.IsStruct)
                fn.Return();
            else
                fn.Return(rv!.Value);
            ctx.Module.Functions.Add(fn);
            return;
        }

        if (decl == "System.Runtime.Serialization.SerializationGuard" &&
            name.Contains("ThrowIfDeserializationInProgress", StringComparison.Ordinal))
        {
            fn.Return();
            ctx.Module.Functions.Add(fn);
            return;
        }

        if ((decl == "System.Runtime.Intrinsics.Wasm.PackedSimd" && name == "get_IsSupported") ||
            (decl == "System.Collections.Generic.WasmSimdSort" && name == "TrySort") ||
            (decl is "System.Runtime.Intrinsics.Vector64"
                or "System.Runtime.Intrinsics.Vector256" or "System.Runtime.Intrinsics.Vector512"
                or "System.Numerics.Vector" && name == "get_IsHardwareAccelerated"))
        {
            fn.Return(fn.Icon(NcirType.I32, 0));
            ctx.Module.Functions.Add(fn);
            return;
        }

        // 11. BitConverter & BitOperations & Interlocked & Volatile & Activator
        if (decl == "System.BitConverter")
        {
            NcirType dstTy = CompilationContext.ToNcirScalarType(method.ReturnType);
            fn.Return(fn.Conv("bitcast", dstTy, fn.UseVar(pVars[0])));
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Numerics.BitOperations")
        {
            EmitBitOperationsIntrinsic(fn, method, pVars);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Threading.Interlocked")
        {
            EmitInterlockedIntrinsic(ctx, fn, method, pVars);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Threading.Volatile")
        {
            EmitVolatileIntrinsic(ctx, fn, method, pVars);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Runtime.InteropServices.WebAssembly.NetCraneNative" && name == "ThreadStartManaged")
        {
            var threadType = ctx.Universe.TryResolveCoreType("System.Threading.Thread")
                ?? throw new InvalidOperationException("System.Threading.Thread not found in CoreLib");
            var tramp = ctx.Universe.GetDeclaredMethods(threadType).FirstOrDefault(m => m.Name == "RunThreadByHandle")
                ?? throw new InvalidOperationException("System.Threading.Thread.RunThreadByHandle not found in CoreLib");
            uint trampAddr = fn.FuncAddr(tramp.SymbolName);
            uint osHandle = fn.Call("netcrane_thread_start", true, trampAddr, fn.UseVar(pVars[0]))!.Value;
            fn.Return(osHandle);
            ctx.Module.Functions.Add(fn);
            return;
        }
        if (decl == "System.Activator")
        {
            EmitActivatorIntrinsic(ctx, fn, method, pVars);
            ctx.Module.Functions.Add(fn);
            return;
        }

        // Fallback for unreached/rare InternalCalls (e.g. Enum reflection metadata): throw PlatformNotSupportedException
        fn.Call(ctx.GetColdThrowHelper("System.PlatformNotSupportedException"), false);
        fn.Trap(19);
        ctx.Module.Functions.Add(fn);
    }

    private static void EmitUnsafeIntrinsic(CompilationContext ctx, NcirFunction fn, MethodDesc method, uint[] pVars)
    {
        switch (method.Name)
        {
            case "As":
            case "AsPointer":
            case "AsRef":
                fn.Return(fn.UseVar(pVars[0]));
                return;
            case "NullRef":
                fn.Return(fn.Icon(NcirType.Ptr, 0));
                return;
            case "IsNullRef":
                fn.Return(fn.ICmp("eq", fn.UseVar(pVars[0]), fn.Icon(NcirType.Ptr, 0)));
                return;
            case "AreSame":
                fn.Return(fn.ICmp("eq", fn.UseVar(pVars[0]), fn.UseVar(pVars[1])));
                return;
            case "IsAddressGreaterThan":
                fn.Return(fn.ICmp("ugt", fn.UseVar(pVars[0]), fn.UseVar(pVars[1])));
                return;
            case "IsAddressLessThan":
                fn.Return(fn.ICmp("ult", fn.UseVar(pVars[0]), fn.UseVar(pVars[1])));
                return;
            case "SizeOf":
            {
                int sz = ctx.Layout.GetLayout(method.MethodTypeArgs[0]).StorageSize;
                fn.Return(fn.Icon(NcirType.I32, sz));
                return;
            }
            case "ByteOffset":
                fn.Return(fn.BinOp("i_sub", fn.UseVar(pVars[1]), fn.UseVar(pVars[0])));
                return;
            case "AddByteOffset":
            {
                uint ptr = fn.UseVar(pVars[0]);
                uint off = fn.UseVar(pVars[1]);
                if (CompilationContext.ToNcirScalarType(method.ParamTypes[1]) == NcirType.I32)
                    off = fn.Conv("s_extend", NcirType.Ptr, off);
                fn.Return(fn.BinOp("i_add", ptr, off));
                return;
            }
            case "SubtractByteOffset":
            {
                uint ptr = fn.UseVar(pVars[0]);
                uint off = fn.UseVar(pVars[1]);
                if (CompilationContext.ToNcirScalarType(method.ParamTypes[1]) == NcirType.I32)
                    off = fn.Conv("s_extend", NcirType.Ptr, off);
                fn.Return(fn.BinOp("i_sub", ptr, off));
                return;
            }
            case "Add":
            {
                int elemSz = ctx.Layout.GetLayout(method.MethodTypeArgs[0]).StorageSize;
                uint ptr = fn.UseVar(pVars[0]);
                uint count = fn.UseVar(pVars[1]);
                var cTy = CompilationContext.ToNcirScalarType(method.ParamTypes[1]);
                if (cTy == NcirType.I32) count = fn.Conv("s_extend", NcirType.Ptr, count);
                uint byteOff = fn.BinOp("i_mul", count, fn.Icon(NcirType.Ptr, elemSz));
                fn.Return(fn.BinOp("i_add", ptr, byteOff));
                return;
            }
            case "Subtract":
            {
                int elemSz = ctx.Layout.GetLayout(method.MethodTypeArgs[0]).StorageSize;
                uint ptr = fn.UseVar(pVars[0]);
                uint count = fn.UseVar(pVars[1]);
                var cTy = CompilationContext.ToNcirScalarType(method.ParamTypes[1]);
                if (cTy == NcirType.I32) count = fn.Conv("s_extend", NcirType.Ptr, count);
                uint byteOff = fn.BinOp("i_mul", count, fn.Icon(NcirType.Ptr, elemSz));
                fn.Return(fn.BinOp("i_sub", ptr, byteOff));
                return;
            }
            case "Read":
            case "ReadUnaligned":
            {
                var t = method.MethodTypeArgs[0];
                uint addr = fn.UseVar(pVars[0]);
                if (t.IsStruct)
                {
                    uint sret = fn.UseVar(pVars[^1]);
                    int sz = ctx.Layout.GetLayout(t).StorageSize;
                    fn.MemCopy(sret, addr, fn.Icon(NcirType.Ptr, sz));
                    fn.Return();
                }
                else
                {
                    fn.Return(EmitLoadTyped(fn, t, addr));
                }
                return;
            }
            case "Write":
            case "WriteUnaligned":
            {
                var t = method.MethodTypeArgs[0];
                uint addr = fn.UseVar(pVars[0]);
                uint val = fn.UseVar(pVars[1]);
                if (t.IsStruct)
                {
                    int sz = ctx.Layout.GetLayout(t).StorageSize;
                    fn.MemCopy(addr, val, fn.Icon(NcirType.Ptr, sz));
                    if (ctx.EmitWriteBarriers && ctx.Layout.GetLayout(t).ValueContainsReferences)
                        fn.Call("record_reference_writes", false, addr, fn.Icon(NcirType.Ptr, sz));
                }
                else
                {
                    EmitStoreTyped(fn, t, addr, val);
                    if (ctx.EmitWriteBarriers && (t.IsReferenceType || t.IsByRef))
                        CompilationContext.EmitInlineWriteBarrier(ctx, fn, addr);
                }
                fn.Return();
                return;
            }
            case "Copy":
            {
                var t = method.MethodTypeArgs[0];
                int sz = ctx.Layout.GetLayout(t).StorageSize;
                uint dst = fn.UseVar(pVars[0]);
                uint src = fn.UseVar(pVars[1]);
                fn.MemCopy(dst, src, fn.Icon(NcirType.Ptr, sz));
                if (ctx.EmitWriteBarriers && TypeContainsRefs(ctx, t))
                    fn.Call("record_reference_writes", false, dst, fn.Icon(NcirType.Ptr, sz));
                fn.Return();
                return;
            }
            case "CopyBlock":
            case "CopyBlockUnaligned":
            {
                uint dst = fn.UseVar(pVars[0]);
                uint src = fn.UseVar(pVars[1]);
                uint len = fn.Conv("u_extend", NcirType.Ptr, fn.UseVar(pVars[2]));
                fn.Call("netcrane_memmove", false, dst, src, len);
                fn.Return();
                return;
            }
            case "InitBlock":
            case "InitBlockUnaligned":
            {
                uint dst = fn.UseVar(pVars[0]);
                uint val = fn.UseVar(pVars[1]);
                uint len = fn.Conv("u_extend", NcirType.Ptr, fn.UseVar(pVars[2]));
                fn.MemSet(dst, val, len);
                fn.Return();
                return;
            }
            case "SkipInit":
                fn.Return();
                return;
            case "BitCast":
            {
                var tFrom = method.MethodTypeArgs[0];
                var tTo = method.MethodTypeArgs[1];
                int sz = ctx.Layout.GetLayout(tTo).StorageSize;
                uint slot = fn.CreateStackSlot((uint)Math.Max(8, sz), 3);
                uint addr = fn.StackAddr(slot);
                uint src = fn.UseVar(pVars[0]);
                if (tFrom.IsStruct) fn.MemCopy(addr, src, fn.Icon(NcirType.Ptr, sz));
                else EmitStoreTyped(fn, tFrom, addr, src);
                if (tTo.IsStruct)
                {
                    fn.MemCopy(fn.UseVar(pVars[^1]), addr, fn.Icon(NcirType.Ptr, sz));
                    fn.Return();
                }
                else
                {
                    fn.Return(EmitLoadTyped(fn, tTo, addr));
                }
                return;
            }
        }
        fn.Trap(20);
    }

    private static void EmitRuntimeHelpersIntrinsic(CompilationContext ctx, NcirFunction fn, MethodDesc method, uint[] pVars)
    {
        switch (method.Name)
        {
            case "IsReferenceOrContainsReferences":
            {
                bool hasRefs = TypeContainsRefs(ctx, method.MethodTypeArgs[0]);
                fn.Return(fn.Icon(NcirType.I32, hasRefs ? 1 : 0));
                return;
            }
            case "GetRawData":
                fn.Return(fn.BinOp("i_add", fn.UseVar(pVars[0]), fn.Icon(NcirType.Ptr, TargetLayoutEngine.ObjectHeaderSize)));
                return;
            case "GetRawArrayData":
                fn.Return(fn.Load(NcirType.Ptr, fn.UseVar(pVars[0]), TargetLayoutEngine.ArrayDataPointerOffset));
                return;
            case "InitializeArray":
            {
                // InitializeArray(Array array, RuntimeFieldHandle fldHandle)
                // RuntimeFieldHandle._value points to { void* data_ptr; int64_t byte_len; }
                uint arr = fn.UseVar(pVars[0]);
                uint fldHandlePtr = fn.UseVar(pVars[1]);
                uint descPtr = fn.Load(NcirType.Ptr, fldHandlePtr, 0);
                uint srcAddr = fn.Load(NcirType.Ptr, descPtr, 0);
                fn.Call("netcrane_init_array", false, arr, srcAddr);
                fn.Return();
                return;
            }
            case "CreateSpan":
            {
                // ReadOnlySpan<T> CreateSpan<T>(RuntimeFieldHandle fldHandle) -> sret
                var elemTy = method.MethodTypeArgs[0];
                int elemSz = Math.Max(1, ctx.Layout.GetLayout(elemTy).StorageSize);
                var spanLayout = ctx.Layout.GetLayout(method.ReturnType);
                int refOff = spanLayout.InstanceFields.First(f => f.Field.Name == "_reference").Offset;
                int lenOff = spanLayout.InstanceFields.First(f => f.Field.Name == "_length").Offset;

                uint fldHandlePtr = fn.UseVar(pVars[0]);
                uint sret = fn.UseVar(pVars[^1]);
                uint descPtr = fn.Load(NcirType.Ptr, fldHandlePtr, 0);
                uint dataPtr = fn.Load(NcirType.Ptr, descPtr, 0);
                uint byteLen = fn.Load(NcirType.I64, descPtr, 8);
                uint count64 = elemSz == 1 ? byteLen : fn.BinOp("u_div", byteLen, fn.Icon(NcirType.I64, elemSz));
                uint count32 = fn.Conv("i_reduce", NcirType.I32, count64);
                fn.Store(dataPtr, sret, refOff);
                fn.Store32(count32, sret, lenOff);
                fn.Return();
                return;
            }
            case "ObjectContainsReferences":
                fn.Return(fn.Call("object_contains_references", true, fn.UseVar(pVars[0]))!.Value);
                return;
            case "CloneBoxedValue":
                fn.Return(fn.Call("boxed_value_clone", true, fn.UseVar(pVars[0]))!.Value);
                return;
            case "AreEqual":
                fn.Return(fn.Call("runtime_helpers_equals", true, fn.UseVar(pVars[0]), fn.UseVar(pVars[1]))!.Value);
                return;
            case "AllocateUninitializedObject":
            {
                uint tid = fn.UseVar(pVars[0]);
                // Fallback allocate via type_id (runtime allocates using registered descriptor size)
                fn.Return(fn.Icon(NcirType.Ptr, 0));
                return;
            }
            case "RunClassConstructor":
                fn.Return();
                return;
        }
        fn.Trap(21);
    }

    private static void EmitBitOperationsIntrinsic(NcirFunction fn, MethodDesc method, uint[] pVars)
    {
        uint a = fn.UseVar(pVars[0]);
        bool is64 = CompilationContext.ToNcirScalarType(method.ParamTypes[0]) == NcirType.I64 ||
                    CompilationContext.ToNcirScalarType(method.ParamTypes[0]) == NcirType.Ptr;
        switch (method.Name)
        {
            case "LeadingZeroCount":
            {
                uint res = fn.UnOp("clz", a);
                fn.Return(is64 ? fn.Conv("i_reduce", NcirType.I32, res) : res);
                return;
            }
            case "TrailingZeroCount":
            {
                uint res = fn.UnOp("ctz", a);
                fn.Return(is64 ? fn.Conv("i_reduce", NcirType.I32, res) : res);
                return;
            }
            case "PopCount":
            {
                uint res = fn.UnOp("popcnt", a);
                fn.Return(is64 ? fn.Conv("i_reduce", NcirType.I32, res) : res);
                return;
            }
            case "RotateLeft":
            {
                uint b = fn.UseVar(pVars[1]);
                if (is64) b = fn.Conv("u_extend", NcirType.I64, b);
                fn.Return(fn.BinOp("rotl", a, b));
                return;
            }
            case "RotateRight":
            {
                uint b = fn.UseVar(pVars[1]);
                if (is64) b = fn.Conv("u_extend", NcirType.I64, b);
                fn.Return(fn.BinOp("rotr", a, b));
                return;
            }
        }
        fn.Trap(22);
    }

    private static void EmitInterlockedIntrinsic(CompilationContext ctx, NcirFunction fn, MethodDesc method, uint[] pVars)
    {
        if (method.Name is "MemoryBarrier" or "MemoryBarrierProcessWide") { fn.Fence(); fn.Return(); return; }
        uint loc = fn.UseVar(pVars[0]);
        var valTy = method.ReturnType;
        var ncTy = CompilationContext.ToNcirScalarType(valTy);
        bool isRef = valTy.IsReferenceType;
        bool isFloat = ncTy is NcirType.F32 or NcirType.F64;
        PrimitiveKind pk = valTy is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : valTy.Primitive;
        NcirType atomTy = isRef || valTy.IsByRef || valTy.IsPointer
            ? NcirType.Ptr
            : pk switch
            {
                PrimitiveKind.Boolean or PrimitiveKind.Byte or PrimitiveKind.SByte => NcirType.I8,
                PrimitiveKind.Char or PrimitiveKind.Int16 or PrimitiveKind.UInt16 => NcirType.I16,
                PrimitiveKind.Int32 or PrimitiveKind.UInt32 or PrimitiveKind.Single => NcirType.I32,
                PrimitiveKind.Int64 or PrimitiveKind.UInt64 or PrimitiveKind.Double => NcirType.I64,
                PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr => NcirType.Ptr,
                _ => ncTy
            };
        uint NarrowIfNeeded(uint v) => atomTy is NcirType.I8 or NcirType.I16 ? fn.Conv("i_reduce", atomTy, v) : v;
        uint WidenResult(uint v)
        {
            if (isFloat) return fn.Conv("bitcast", ncTy, v);
            if (atomTy is NcirType.I8 or NcirType.I16)
            {
                bool signed = pk is PrimitiveKind.SByte or PrimitiveKind.Int16;
                return fn.Conv(signed ? "s_extend" : "u_extend", NcirType.I32, v);
            }
            return v;
        }

        switch (method.Name)
        {
            case "Read":
                fn.Return(WidenResult(fn.AtomicLoad(atomTy, loc)));
                return;
            case "Exchange":
            {
                uint rawVal = fn.UseVar(pVars[1]);
                uint bitsVal = isFloat ? fn.Conv("bitcast", atomTy, rawVal) : NarrowIfNeeded(rawVal);
                uint oldBits = fn.AtomicRmw(NcirAtomicOp.Xchg, atomTy, loc, bitsVal);
                if (ctx.EmitWriteBarriers && isRef) CompilationContext.EmitInlineWriteBarrier(ctx, fn, loc);
                fn.Return(WidenResult(oldBits));
                return;
            }
            case "CompareExchange":
            {
                uint rawNew = fn.UseVar(pVars[1]);
                uint rawCmp = fn.UseVar(pVars[2]);
                uint newBits = isFloat ? fn.Conv("bitcast", atomTy, rawNew) : NarrowIfNeeded(rawNew);
                uint cmpBits = isFloat ? fn.Conv("bitcast", atomTy, rawCmp) : NarrowIfNeeded(rawCmp);
                uint oldBits = fn.AtomicCas(atomTy, loc, cmpBits, newBits);
                if (ctx.EmitWriteBarriers && isRef)
                {
                    var bWb = fn.CreateBlock();
                    var bDone = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("eq", oldBits, cmpBits), bWb, bDone);
                    fn.SwitchToBlock(bWb);
                    CompilationContext.EmitInlineWriteBarrier(ctx, fn, loc);
                    fn.Jump(bDone);
                    fn.SwitchToBlock(bDone);
                }
                fn.Return(WidenResult(oldBits));
                return;
            }
            case "Add":
            {
                uint delta = NarrowIfNeeded(fn.UseVar(pVars[1]));
                uint oldVal = fn.AtomicRmw(NcirAtomicOp.Add, atomTy, loc, delta);
                fn.Return(WidenResult(fn.BinOp("i_add", oldVal, delta)));
                return;
            }
            case "Increment":
            {
                uint one = fn.Icon(atomTy, 1);
                uint oldVal = fn.AtomicRmw(NcirAtomicOp.Add, atomTy, loc, one);
                fn.Return(WidenResult(fn.BinOp("i_add", oldVal, one)));
                return;
            }
            case "Decrement":
            {
                uint one = fn.Icon(atomTy, 1);
                uint oldVal = fn.AtomicRmw(NcirAtomicOp.Sub, atomTy, loc, one);
                fn.Return(WidenResult(fn.BinOp("i_sub", oldVal, one)));
                return;
            }
            case "And":
            {
                uint oldVal = fn.AtomicRmw(NcirAtomicOp.And, atomTy, loc, NarrowIfNeeded(fn.UseVar(pVars[1])));
                fn.Return(WidenResult(oldVal));
                return;
            }
            case "Or":
            {
                uint oldVal = fn.AtomicRmw(NcirAtomicOp.Or, atomTy, loc, NarrowIfNeeded(fn.UseVar(pVars[1])));
                fn.Return(WidenResult(oldVal));
                return;
            }
        }
        fn.Trap(23);
    }

    private static void EmitVolatileIntrinsic(CompilationContext ctx, NcirFunction fn, MethodDesc method, uint[] pVars)
    {
        uint loc = fn.UseVar(pVars[0]);
        if (method.Name == "Read")
        {
            var t = method.ReturnType;
            if (t.IsReferenceType || t.IsByRef || t.IsPointer)
            {
                fn.Return(fn.AtomicLoad(NcirType.Ptr, loc));
                return;
            }
            PrimitiveKind pk = t is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : t.Primitive;
            switch (pk)
            {
                case PrimitiveKind.Boolean or PrimitiveKind.Byte:
                    fn.Return(fn.Conv("u_extend", NcirType.I32, fn.AtomicLoad(NcirType.I8, loc))); return;
                case PrimitiveKind.SByte:
                    fn.Return(fn.Conv("s_extend", NcirType.I32, fn.AtomicLoad(NcirType.I8, loc))); return;
                case PrimitiveKind.Char or PrimitiveKind.UInt16:
                    fn.Return(fn.Conv("u_extend", NcirType.I32, fn.AtomicLoad(NcirType.I16, loc))); return;
                case PrimitiveKind.Int16:
                    fn.Return(fn.Conv("s_extend", NcirType.I32, fn.AtomicLoad(NcirType.I16, loc))); return;
                case PrimitiveKind.Int32 or PrimitiveKind.UInt32:
                    fn.Return(fn.AtomicLoad(NcirType.I32, loc)); return;
                case PrimitiveKind.Int64 or PrimitiveKind.UInt64:
                    fn.Return(fn.AtomicLoad(NcirType.I64, loc)); return;
                case PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr:
                    fn.Return(fn.AtomicLoad(NcirType.Ptr, loc)); return;
                case PrimitiveKind.Single:
                    fn.Return(fn.Conv("bitcast", NcirType.F32, fn.AtomicLoad(NcirType.I32, loc))); return;
                case PrimitiveKind.Double:
                    fn.Return(fn.Conv("bitcast", NcirType.F64, fn.AtomicLoad(NcirType.I64, loc))); return;
                default:
                    uint v = EmitLoadTyped(fn, t, loc);
                    fn.Fence();
                    fn.Return(v);
                    return;
            }
        }
        else if (method.Name == "Write")
        {
            var t = method.ParamTypes[1];
            uint val = fn.UseVar(pVars[1]);
            if (t.IsReferenceType || t.IsByRef || t.IsPointer)
            {
                fn.AtomicStore(NcirType.Ptr, val, loc);
                if (ctx.EmitWriteBarriers && t.IsReferenceType) CompilationContext.EmitInlineWriteBarrier(ctx, fn, loc);
                fn.Return();
                return;
            }
            PrimitiveKind pk = t is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : t.Primitive;
            switch (pk)
            {
                case PrimitiveKind.Boolean or PrimitiveKind.Byte or PrimitiveKind.SByte:
                    fn.AtomicStore(NcirType.I8, val, loc); break;
                case PrimitiveKind.Char or PrimitiveKind.Int16 or PrimitiveKind.UInt16:
                    fn.AtomicStore(NcirType.I16, val, loc); break;
                case PrimitiveKind.Int32 or PrimitiveKind.UInt32:
                    fn.AtomicStore(NcirType.I32, val, loc); break;
                case PrimitiveKind.Int64 or PrimitiveKind.UInt64:
                    fn.AtomicStore(NcirType.I64, val, loc); break;
                case PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr:
                    fn.AtomicStore(NcirType.Ptr, val, loc); break;
                case PrimitiveKind.Single:
                    fn.AtomicStore(NcirType.I32, fn.Conv("bitcast", NcirType.I32, val), loc); break;
                case PrimitiveKind.Double:
                    fn.AtomicStore(NcirType.I64, fn.Conv("bitcast", NcirType.I64, val), loc); break;
                default:
                    fn.Fence();
                    EmitStoreTyped(fn, t, loc, val);
                    break;
            }
            fn.Return();
        }
    }

    private static void EmitActivatorIntrinsic(CompilationContext ctx, NcirFunction fn, MethodDesc method, uint[] pVars)
    {
        var t = method.MethodTypeArgs[0];
        if (method.Name == "HasDefaultConstructor")
        {
            bool has = t.IsValueType || (t is DefinedTypeDesc dt && !dt.IsAbstract && !dt.IsInterface &&
                ctx.Universe.GetDeclaredMethods(dt).Any(m => m.IsConstructor && m.ParamTypes.Length == 0 && (m.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public));
            fn.Return(fn.Icon(NcirType.I32, has ? 1 : 0));
            return;
        }
        if (method.Name == "HasNonPublicDefaultConstructor")
        {
            bool has = !t.IsValueType && t is DefinedTypeDesc dt && !dt.IsAbstract && !dt.IsInterface &&
                ctx.Universe.GetDeclaredMethods(dt).Any(m => m.IsConstructor && m.ParamTypes.Length == 0 && (m.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public);
            fn.Return(fn.Icon(NcirType.I32, has ? 1 : 0));
            return;
        }
        if (method.Name == "CreateDefaultInstance")
        {
            if (t.IsStruct)
            {
                uint sret = fn.UseVar(pVars[^1]);
                int sz = ctx.Layout.GetLayout(t).StorageSize;
                fn.MemSet(sret, fn.Icon(NcirType.I32, 0), fn.Icon(NcirType.Ptr, sz));
                fn.Return();
            }
            else if (t.IsValueType)
            {
                var nt = CompilationContext.ToNcirScalarType(t);
                fn.Return(nt switch
                {
                    NcirType.F32 => fn.F32Con(0),
                    NcirType.F64 => fn.F64Con(0),
                    _ => fn.Icon(nt, 0)
                });
            }
            else if (t is DefinedTypeDesc dt)
            {
                var l = ctx.Layout.GetLayout(dt);
                int tid = ctx.GetTypeId(dt);
                uint obj = fn.Call("allocate_object", true,
                    fn.Icon(NcirType.Ptr, l.ObjectSize),
                    fn.Icon(NcirType.I32, tid),
                    fn.Icon(NcirType.I32, l.ObjectRefBitmap.Any(b => b) ? 1 : 0))!.Value;
                var ctor = ctx.Universe.GetDeclaredMethods(dt).FirstOrDefault(m => m.IsConstructor && m.ParamTypes.Length == 0 && ctx.World.ReachableMethods.Contains(m));
                if (ctor is not null) fn.Call(ctx.GetMethodSymbol(ctor), false, obj);
                fn.Return(obj);
            }
            return;
        }
        fn.Trap(24);
    }

    public static bool TypeContainsRefs(CompilationContext ctx, TypeDesc t)
    {
        if (t.IsReferenceType || t.IsByRef) return true;
        if (t.IsPointer || t.IsPrimitiveScalar || t.IsEnum) return false;
        return ctx.Layout.GetLayout(t).ValueContainsReferences;
    }

    public static uint EmitLoadTyped(NcirFunction fn, TypeDesc t, uint addr, int offset = 0)
    {
        if (t.IsReferenceType || t.IsByRef || t.IsPointer) return fn.Load(NcirType.Ptr, addr, offset);
        PrimitiveKind pk = t is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : t.Primitive;
        return pk switch
        {
            PrimitiveKind.Boolean or PrimitiveKind.Byte => fn.ULoad8(NcirType.I32, addr, offset),
            PrimitiveKind.SByte => fn.SLoad8(NcirType.I32, addr, offset),
            PrimitiveKind.Char or PrimitiveKind.UInt16 => fn.ULoad16(NcirType.I32, addr, offset),
            PrimitiveKind.Int16 => fn.SLoad16(NcirType.I32, addr, offset),
            PrimitiveKind.Int32 or PrimitiveKind.UInt32 => fn.Load(NcirType.I32, addr, offset),
            PrimitiveKind.Int64 or PrimitiveKind.UInt64 => fn.Load(NcirType.I64, addr, offset),
            PrimitiveKind.Single => fn.Load(NcirType.F32, addr, offset),
            PrimitiveKind.Double => fn.Load(NcirType.F64, addr, offset),
            PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr => fn.Load(NcirType.Ptr, addr, offset),
            _ => fn.Load(NcirType.Ptr, addr, offset)
        };
    }

    public static void EmitStoreTyped(NcirFunction fn, TypeDesc t, uint addr, uint val, int offset = 0)
    {
        if (t.IsReferenceType || t.IsByRef || t.IsPointer) { fn.Store(val, addr, offset); return; }
        PrimitiveKind pk = t is DefinedTypeDesc dt && dt.IsEnum ? dt.EnumUnderlyingType!.Primitive : t.Primitive;
        switch (pk)
        {
            case PrimitiveKind.Boolean:
            case PrimitiveKind.SByte:
            case PrimitiveKind.Byte:
                fn.Store8(val, addr, offset);
                break;
            case PrimitiveKind.Char:
            case PrimitiveKind.Int16:
            case PrimitiveKind.UInt16:
                fn.Store16(val, addr, offset);
                break;
            case PrimitiveKind.Int32:
            case PrimitiveKind.UInt32:
                fn.Store32(val, addr, offset);
                break;
            default:
                fn.Store(val, addr, offset);
                break;
        }
    }
}

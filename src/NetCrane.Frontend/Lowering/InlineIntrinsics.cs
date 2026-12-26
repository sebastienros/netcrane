// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using NetCrane.Frontend.IR;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Lowering;

/// <summary>
/// Direct call-site inline lowering for hot CoreLib intrinsics (Math/MathF, Unsafe, MemoryMarshal,
/// Span/ReadOnlySpan, String, Array, BitOperations, BitConverter, Buffer, primitive Comparer/EqualityComparer).
/// All methods lowered here perform zero GC allocations on returning paths, enabling safepoint & root-frame elision.
/// </summary>
public static class InlineIntrinsics
{
    public static bool IsFastIntegerPrimitive(TypeDesc t) =>
        t.Primitive is PrimitiveKind.Boolean or PrimitiveKind.Char or PrimitiveKind.SByte or PrimitiveKind.Byte
            or PrimitiveKind.Int16 or PrimitiveKind.UInt16 or PrimitiveKind.Int32 or PrimitiveKind.UInt32
            or PrimitiveKind.Int64 or PrimitiveKind.UInt64 or PrimitiveKind.IntPtr or PrimitiveKind.UIntPtr;

    /// <summary>
    /// Returns true if a call to <paramref name="target"/> (non-virtual, or already devirtualized)
    /// is lowered inline by <see cref="TryEmitInlineCall"/> without any returning GC safepoint.
    /// </summary>
    public static bool CanInlineDirect(CompilationContext ctx, MethodDesc target)
    {
        string decl = target.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : target.DeclaringType.FullName;
        string name = target.Name;

        // 1. Math / MathF floating-point hardware instructions
        if (decl is "System.Math" or "System.MathF")
        {
            if (target.ParamTypes.Length == 1 &&
                target.ParamTypes[0].Primitive is PrimitiveKind.Double or PrimitiveKind.Single &&
                name is "Sqrt" or "Abs" or "Floor" or "Ceiling" or "Truncate")
            {
                return true;
            }
            if (target.ParamTypes.Length == 2 &&
                target.ParamTypes[0].Primitive is PrimitiveKind.Double or PrimitiveKind.Single &&
                target.ParamTypes[1].Primitive == target.ParamTypes[0].Primitive &&
                name == "CopySign")
            {
                return true;
            }
            return false;
        }

        // 2. System.Runtime.CompilerServices.Unsafe
        if (decl == "System.Runtime.CompilerServices.Unsafe")
        {
            return name switch
            {
                "As" or "AsPointer" or "AsRef" or "NullRef" or "IsNullRef" or "AreSame"
                    or "IsAddressGreaterThan" or "IsAddressLessThan"
                    or "IsAddressGreaterThanOrEqualTo" or "IsAddressLessThanOrEqualTo"
                    or "ByteOffset" or "AddByteOffset" or "SubtractByteOffset"
                    or "Add" or "Subtract" or "Read" or "ReadUnaligned"
                    or "Write" or "WriteUnaligned" or "SkipInit" => true,
                "BitCast" when target.MethodTypeArgs.Length == 2 &&
                    !target.MethodTypeArgs[0].IsStruct && !target.MethodTypeArgs[1].IsStruct &&
                    ctx.Layout.GetLayout(target.MethodTypeArgs[0]).StorageSize == ctx.Layout.GetLayout(target.MethodTypeArgs[1]).StorageSize => true,
                _ => false
            };
        }

        // 3. System.Runtime.InteropServices.MemoryMarshal
        if (decl == "System.Runtime.InteropServices.MemoryMarshal")
        {
            if (name == "GetArrayDataReference" && target.ParamTypes.Length == 1) return true;
            if (name == "GetReference" && target.ParamTypes.Length == 1 &&
                target.ParamTypes[0] is DefinedTypeDesc pd &&
                pd.BaseFullName is "System.Span`1" or "System.ReadOnlySpan`1")
                return true;
            return false;
        }

        // 4. Span<T> / ReadOnlySpan<T>
        if (decl is "System.Span`1" or "System.ReadOnlySpan`1" && target.HasThis)
        {
            if (name is "get_Length" or "get_IsEmpty" && target.ParamTypes.Length == 0) return true;
            if (name == "get_Item" && target.ParamTypes.Length == 1 && target.ParamTypes[0].Primitive == PrimitiveKind.Int32) return true;
            if (name == "Slice" && (target.ParamTypes.Length == 1 || target.ParamTypes.Length == 2) &&
                target.ParamTypes.All(p => p.Primitive == PrimitiveKind.Int32))
                return true;
            if (name == ".ctor" && target.ParamTypes.Length == 2 &&
                target.ParamTypes[0].IsByRef && target.ParamTypes[1].Primitive == PrimitiveKind.Int32)
                return true;
            if (name == ".ctor" && target.ParamTypes.Length == 1 && target.ParamTypes[0] is SzArrayTypeDesc arr &&
                (decl == "System.ReadOnlySpan`1" || arr.ElementType.IsValueType))
                return true;
            return false;
        }

        // 5. String
        if (decl == "System.String" && target.HasThis)
        {
            if (name is "get_Length" or "GetRawStringData" && target.ParamTypes.Length == 0) return true;
            if (name == "get_Chars" && target.ParamTypes.Length == 1 && target.ParamTypes[0].Primitive == PrimitiveKind.Int32) return true;
            return false;
        }

        // 6. Array
        if (decl == "System.Array" && target.HasThis && name is "get_Length" or "get_NativeLength" && target.ParamTypes.Length == 0)
            return true;

        // 7. BitOperations
        if (decl == "System.Numerics.BitOperations")
        {
            if (name is "LeadingZeroCount" or "TrailingZeroCount" or "PopCount" or "Log2" && target.ParamTypes.Length == 1 &&
                target.ParamTypes[0].Primitive is PrimitiveKind.UInt32 or PrimitiveKind.Int32 or PrimitiveKind.UInt64 or PrimitiveKind.Int64 or PrimitiveKind.UIntPtr or PrimitiveKind.IntPtr)
                return true;
            if (name is "RotateLeft" or "RotateRight" && target.ParamTypes.Length == 2 &&
                target.ParamTypes[0].Primitive is PrimitiveKind.UInt32 or PrimitiveKind.UInt64 or PrimitiveKind.UIntPtr)
                return true;
            return false;
        }

        // 8. BitConverter
        if (decl == "System.BitConverter" && target.ParamTypes.Length == 1 &&
            name is "SingleToInt32Bits" or "Int32BitsToSingle" or "SingleToUInt32Bits" or "UInt32BitsToSingle"
                or "DoubleToInt64Bits" or "Int64BitsToDouble" or "DoubleToUInt64Bits" or "UInt64BitsToDouble")
            return true;

        // 9. Buffer.RecordReferenceWrites no-op when write barriers disabled
        if (decl == "System.Buffer" && name == "RecordReferenceWrites" && !ctx.EmitWriteBarriers)
            return true;

        // 10. GenericEqualityComparer<prim>.Equals / GetHashCode & GenericComparer<prim>.Compare
        if (decl == "System.Collections.Generic.GenericEqualityComparer`1" && target.DeclaringType is DefinedTypeDesc eqDt &&
            eqDt.TypeArgs.Length == 1 && IsFastIntegerPrimitive(eqDt.TypeArgs[0]))
        {
            if (name == "Equals" && target.ParamTypes.Length == 2) return true;
            if (name == "GetHashCode" && target.ParamTypes.Length == 1) return true;
        }
        if (decl == "System.Collections.Generic.GenericComparer`1" && target.DeclaringType is DefinedTypeDesc cmpDt &&
            cmpDt.TypeArgs.Length == 1 && IsFastIntegerPrimitive(cmpDt.TypeArgs[0]))
        {
            if (name == "Compare" && target.ParamTypes.Length == 2) return true;
        }

        // 11. Hardware Cranelift v128 SIMD (Vector128 / Vector128<T>)
        if (Vector128Intrinsics.CanHandle(target))
            return true;

        return false;
    }

    /// <summary>
    /// Emits inline NCIR for <paramref name="target"/>. Caller guarantees <see cref="CanInlineDirect"/> returned true.
    /// Returns the result SSA value (or null for void methods; for struct returns, writes into <paramref name="sretAddr"/> and returns sretAddr).
    /// </summary>
    public static uint? EmitInlineCall(
        CompilationContext ctx,
        NcirFunction fn,
        MethodDesc target,
        uint? thisVal,
        uint[] args,
        TypeDesc[] argTypes,
        uint? sretAddr,
        bool emitNullCheckOnThis)
    {
        string decl = target.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : target.DeclaringType.FullName;
        string name = target.Name;

        // 1. Math / MathF
        if (decl is "System.Math" or "System.MathF")
        {
            return name switch
            {
                "Sqrt" => fn.UnOp("f_sqrt", args[0]),
                "Abs" => fn.UnOp("f_abs", args[0]),
                "Floor" => fn.UnOp("f_floor", args[0]),
                "Ceiling" => fn.UnOp("f_ceil", args[0]),
                "Truncate" => fn.UnOp("f_trunc", args[0]),
                "CopySign" => fn.BinOp("f_copysign", args[0], args[1]),
                _ => throw new InvalidOperationException($"Unexpected inline Math op {name}")
            };
        }

        // 2. Unsafe
        if (decl == "System.Runtime.CompilerServices.Unsafe")
        {
            switch (name)
            {
                case "As":
                case "AsPointer":
                case "AsRef":
                    return args[0];
                case "NullRef":
                    return fn.Icon(NcirType.Ptr, 0);
                case "IsNullRef":
                    return fn.ICmp("eq", args[0], fn.Icon(NcirType.Ptr, 0));
                case "AreSame":
                    return fn.ICmp("eq", args[0], args[1]);
                case "IsAddressGreaterThan":
                    return fn.ICmp("ugt", args[0], args[1]);
                case "IsAddressLessThan":
                    return fn.ICmp("ult", args[0], args[1]);
                case "IsAddressGreaterThanOrEqualTo":
                    return fn.ICmp("uge", args[0], args[1]);
                case "IsAddressLessThanOrEqualTo":
                    return fn.ICmp("ule", args[0], args[1]);
                case "ByteOffset":
                    return fn.BinOp("i_sub", args[1], args[0]);
                case "AddByteOffset":
                {
                    uint off = CompilationContext.ToNcirScalarType(argTypes[1]) == NcirType.I32
                        ? fn.Conv("s_extend", NcirType.Ptr, args[1])
                        : args[1];
                    return fn.BinOp("i_add", args[0], off);
                }
                case "SubtractByteOffset":
                {
                    uint off = CompilationContext.ToNcirScalarType(argTypes[1]) == NcirType.I32
                        ? fn.Conv("s_extend", NcirType.Ptr, args[1])
                        : args[1];
                    return fn.BinOp("i_sub", args[0], off);
                }
                case "Add":
                {
                    int elemSz = ctx.Layout.GetLayout(target.MethodTypeArgs[0]).StorageSize;
                    uint count = CompilationContext.ToNcirScalarType(argTypes[1]) == NcirType.I32
                        ? fn.Conv("s_extend", NcirType.Ptr, args[1])
                        : args[1];
                    uint byteOff = elemSz == 1 ? count : fn.BinOp("i_mul", count, fn.Icon(NcirType.Ptr, elemSz));
                    return fn.BinOp("i_add", args[0], byteOff);
                }
                case "Subtract":
                {
                    int elemSz = ctx.Layout.GetLayout(target.MethodTypeArgs[0]).StorageSize;
                    uint count = CompilationContext.ToNcirScalarType(argTypes[1]) == NcirType.I32
                        ? fn.Conv("s_extend", NcirType.Ptr, args[1])
                        : args[1];
                    uint byteOff = elemSz == 1 ? count : fn.BinOp("i_mul", count, fn.Icon(NcirType.Ptr, elemSz));
                    return fn.BinOp("i_sub", args[0], byteOff);
                }
                case "Read":
                case "ReadUnaligned":
                {
                    var t = target.MethodTypeArgs[0];
                    if (t.IsStruct)
                    {
                        int sz = ctx.Layout.GetLayout(t).StorageSize;
                        fn.MemCopy(sretAddr!.Value, args[0], fn.Icon(NcirType.Ptr, sz));
                        return sretAddr.Value;
                    }
                    return IntrinsicLowerer.EmitLoadTyped(fn, t, args[0]);
                }
                case "Write":
                case "WriteUnaligned":
                {
                    var t = target.MethodTypeArgs[0];
                    if (t.IsStruct)
                    {
                        int sz = ctx.Layout.GetLayout(t).StorageSize;
                        fn.MemCopy(args[0], args[1], fn.Icon(NcirType.Ptr, sz));
                        if (ctx.EmitWriteBarriers && ctx.Layout.GetLayout(t).ValueContainsReferences)
                            fn.Call("record_reference_writes", false, args[0], fn.Icon(NcirType.Ptr, sz));
                    }
                    else
                    {
                        IntrinsicLowerer.EmitStoreTyped(fn, t, args[0], args[1]);
                        if (ctx.EmitWriteBarriers && (t.IsReferenceType || t.IsByRef))
                            CompilationContext.EmitInlineWriteBarrier(ctx, fn, args[0]);
                    }
                    return null;
                }
                case "SkipInit":
                    return null;
                case "BitCast":
                {
                    var dstNc = CompilationContext.ToNcirScalarType(target.MethodTypeArgs[1]);
                    var srcNc = CompilationContext.ToNcirScalarType(target.MethodTypeArgs[0]);
                    return dstNc == srcNc ? args[0] : fn.Conv("bitcast", dstNc, args[0]);
                }
            }
        }

        // 3. MemoryMarshal
        if (decl == "System.Runtime.InteropServices.MemoryMarshal")
        {
            if (name == "GetArrayDataReference")
            {
                return fn.Load(NcirType.Ptr, args[0], TargetLayoutEngine.ArrayDataPointerOffset);
            }
            if (name == "GetReference")
            {
                var spanLayout = ctx.Layout.GetLayout(target.ParamTypes[0]);
                int refOff = spanLayout.InstanceFields.First(f => f.Field.Name == "_reference").Offset;
                return fn.Load(NcirType.Ptr, args[0], refOff);
            }
        }

        // 4. Span<T> / ReadOnlySpan<T>
        if (decl is "System.Span`1" or "System.ReadOnlySpan`1")
        {
            var spanDt = (DefinedTypeDesc)target.DeclaringType;
            var elemTy = spanDt.TypeArgs[0];
            int elemSz = ctx.Layout.GetLayout(elemTy).StorageSize;
            var spanLayout = ctx.Layout.GetLayout(spanDt);
            int refOff = spanLayout.InstanceFields.First(f => f.Field.Name == "_reference").Offset;
            int lenOff = spanLayout.InstanceFields.First(f => f.Field.Name == "_length").Offset;
            uint self = thisVal!.Value;

            switch (name)
            {
                case "get_Length":
                    return fn.Load(NcirType.I32, self, lenOff);
                case "get_IsEmpty":
                    return fn.ICmp("eq", fn.Load(NcirType.I32, self, lenOff), fn.Icon(NcirType.I32, 0));
                case "get_Item":
                {
                    uint idx = args[0];
                    uint len = fn.Load(NcirType.I32, self, lenOff);
                    var bOk = fn.CreateBlock();
                    var bOob = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("ult", idx, len), bOk, bOob);
                    fn.SwitchToBlock(bOob);
                    fn.Call(ctx.GetColdThrowHelper("System.IndexOutOfRangeException"), false);
                    fn.Trap(61);
                    fn.SwitchToBlock(bOk);
                    uint refPtr = fn.Load(NcirType.Ptr, self, refOff);
                    uint idx64 = fn.Conv("u_extend", NcirType.Ptr, idx);
                    uint byteOff = elemSz == 1 ? idx64 : fn.BinOp("i_mul", idx64, fn.Icon(NcirType.Ptr, elemSz));
                    return fn.BinOp("i_add", refPtr, byteOff);
                }
                case "Slice":
                {
                    uint len = fn.Load(NcirType.I32, self, lenOff);
                    uint start = args[0];
                    uint newLen;
                    var bOk = fn.CreateBlock();
                    var bOob = fn.CreateBlock();
                    if (args.Length == 1)
                    {
                        newLen = fn.BinOp("i_sub", len, start);
                        fn.BrIf(fn.ICmp("ule", start, len), bOk, bOob);
                    }
                    else
                    {
                        uint reqLen = args[1];
                        uint start64 = fn.Conv("u_extend", NcirType.I64, start);
                        uint req64 = fn.Conv("u_extend", NcirType.I64, reqLen);
                        uint len64 = fn.Conv("u_extend", NcirType.I64, len);
                        uint end64 = fn.BinOp("i_add", start64, req64);
                        newLen = reqLen;
                        fn.BrIf(fn.ICmp("ule", end64, len64), bOk, bOob);
                    }
                    fn.SwitchToBlock(bOob);
                    fn.Call(ctx.GetColdThrowHelper("System.ArgumentOutOfRangeException"), false);
                    fn.Trap(62);
                    fn.SwitchToBlock(bOk);
                    uint refPtr = fn.Load(NcirType.Ptr, self, refOff);
                    uint startOff = elemSz == 1
                        ? fn.Conv("u_extend", NcirType.Ptr, start)
                        : fn.BinOp("i_mul", fn.Conv("u_extend", NcirType.Ptr, start), fn.Icon(NcirType.Ptr, elemSz));
                    uint newRef = fn.BinOp("i_add", refPtr, startOff);
                    fn.Store(newRef, sretAddr!.Value, refOff);
                    fn.Store32(newLen, sretAddr.Value, lenOff);
                    return sretAddr.Value;
                }
                case ".ctor":
                {
                    if (args.Length == 2)
                    {
                        fn.Store(args[0], self, refOff);
                        fn.Store32(args[1], self, lenOff);
                    }
                    else
                    {
                        uint arr = args[0];
                        var bNull = fn.CreateBlock();
                        var bNonNull = fn.CreateBlock();
                        var bDone = fn.CreateBlock();
                        fn.BrIf(fn.ICmp("eq", arr, fn.Icon(NcirType.Ptr, 0)), bNull, bNonNull);
                        fn.SwitchToBlock(bNull);
                        fn.Store(fn.Icon(NcirType.Ptr, 0), self, refOff);
                        fn.Store32(fn.Icon(NcirType.I32, 0), self, lenOff);
                        fn.Jump(bDone);
                        fn.SwitchToBlock(bNonNull);
                        fn.Store(fn.Load(NcirType.Ptr, arr, TargetLayoutEngine.ArrayDataPointerOffset, NcirMemFlags.ReadOnly), self, refOff);
                        fn.Store32(fn.Load(NcirType.I32, arr, TargetLayoutEngine.ArrayLengthOffset, NcirMemFlags.ReadOnly), self, lenOff);
                        fn.Jump(bDone);
                        fn.SwitchToBlock(bDone);
                    }
                    return null;
                }
            }
        }

        // 5. String
        if (decl == "System.String")
        {
            uint str = thisVal!.Value;
            if (emitNullCheckOnThis) EmitInlineNullCheck(ctx, fn, str);
            switch (name)
            {
                case "get_Length":
                    return fn.Load(NcirType.I32, str, TargetLayoutEngine.StringLengthOffset, NcirMemFlags.ReadOnly);
                case "GetRawStringData":
                    return fn.BinOp("i_add", str, fn.Icon(NcirType.Ptr, TargetLayoutEngine.StringDataOffset));
                case "get_Chars":
                {
                    uint idx = args[0];
                    uint len = fn.Load(NcirType.I32, str, TargetLayoutEngine.StringLengthOffset, NcirMemFlags.ReadOnly);
                    var bOk = fn.CreateBlock();
                    var bOob = fn.CreateBlock();
                    fn.BrIf(fn.ICmp("ult", idx, len), bOk, bOob);
                    fn.SwitchToBlock(bOob);
                    fn.Call(ctx.GetColdThrowHelper("System.IndexOutOfRangeException"), false);
                    fn.Trap(63);
                    fn.SwitchToBlock(bOk);
                    uint off = fn.BinOp("i_add", fn.Icon(NcirType.Ptr, TargetLayoutEngine.StringDataOffset),
                        fn.BinOp("i_mul", fn.Conv("u_extend", NcirType.Ptr, idx), fn.Icon(NcirType.Ptr, 2)));
                    return fn.ULoad16(NcirType.I32, fn.BinOp("i_add", str, off), 0);
                }
            }
        }

        // 6. Array
        if (decl == "System.Array" && name is "get_Length" or "get_NativeLength")
        {
            uint arr = thisVal!.Value;
            if (emitNullCheckOnThis) EmitInlineNullCheck(ctx, fn, arr);
            uint len32 = fn.Load(NcirType.I32, arr, TargetLayoutEngine.ArrayLengthOffset, NcirMemFlags.ReadOnly);
            return name == "get_NativeLength" ? fn.Conv("u_extend", NcirType.Ptr, len32) : len32;
        }

        // 7. BitOperations
        if (decl == "System.Numerics.BitOperations")
        {
            uint a = args[0];
            bool is64 = CompilationContext.ToNcirScalarType(target.ParamTypes[0]) is NcirType.I64 or NcirType.Ptr;
            switch (name)
            {
                case "LeadingZeroCount":
                {
                    uint res = fn.UnOp("clz", a);
                    return is64 ? fn.Conv("i_reduce", NcirType.I32, res) : res;
                }
                case "TrailingZeroCount":
                {
                    uint res = fn.UnOp("ctz", a);
                    return is64 ? fn.Conv("i_reduce", NcirType.I32, res) : res;
                }
                case "PopCount":
                {
                    uint res = fn.UnOp("popcnt", a);
                    return is64 ? fn.Conv("i_reduce", NcirType.I32, res) : res;
                }
                case "Log2":
                {
                    if (is64)
                    {
                        uint or1 = fn.BinOp("bor", a, fn.Icon(NcirType.I64, 1));
                        uint clz = fn.Conv("i_reduce", NcirType.I32, fn.UnOp("clz", or1));
                        return fn.BinOp("i_sub", fn.Icon(NcirType.I32, 63), clz);
                    }
                    else
                    {
                        uint or1 = fn.BinOp("bor", a, fn.Icon(NcirType.I32, 1));
                        uint clz = fn.UnOp("clz", or1);
                        return fn.BinOp("i_sub", fn.Icon(NcirType.I32, 31), clz);
                    }
                }
                case "RotateLeft":
                {
                    uint b = is64 ? fn.Conv("u_extend", NcirType.I64, args[1]) : args[1];
                    return fn.BinOp("rotl", a, b);
                }
                case "RotateRight":
                {
                    uint b = is64 ? fn.Conv("u_extend", NcirType.I64, args[1]) : args[1];
                    return fn.BinOp("rotr", a, b);
                }
            }
        }

        // 8. BitConverter
        if (decl == "System.BitConverter")
        {
            return fn.Conv("bitcast", CompilationContext.ToNcirScalarType(target.ReturnType), args[0]);
        }

        // 9. Buffer.RecordReferenceWrites no-op
        if (decl == "System.Buffer" && name == "RecordReferenceWrites")
        {
            return null;
        }

        // 10. Primitive GenericEqualityComparer<T> / GenericComparer<T>
        if (decl == "System.Collections.Generic.GenericEqualityComparer`1" && target.DeclaringType is DefinedTypeDesc eqDt)
        {
            if (emitNullCheckOnThis && thisVal.HasValue) EmitInlineNullCheck(ctx, fn, thisVal.Value);
            var prim = eqDt.TypeArgs[0].Primitive;
            if (name == "Equals")
            {
                return fn.ICmp("eq", args[0], args[1]);
            }
            if (name == "GetHashCode")
            {
                return EmitPrimitiveHashCode(fn, prim, args[0]);
            }
        }
        if (decl == "System.Collections.Generic.GenericComparer`1" && target.DeclaringType is DefinedTypeDesc cmpDt && name == "Compare")
        {
            if (emitNullCheckOnThis && thisVal.HasValue) EmitInlineNullCheck(ctx, fn, thisVal.Value);
            var prim = cmpDt.TypeArgs[0].Primitive;
            bool unsigned = prim is PrimitiveKind.Boolean or PrimitiveKind.Char or PrimitiveKind.Byte or PrimitiveKind.UInt16 or PrimitiveKind.UInt32 or PrimitiveKind.UInt64 or PrimitiveKind.UIntPtr;
            uint gt = fn.ICmp(unsigned ? "ugt" : "sgt", args[0], args[1]);
            uint lt = fn.ICmp(unsigned ? "ult" : "slt", args[0], args[1]);
            return fn.BinOp("i_sub", gt, lt);
        }

        // 11. Hardware Cranelift v128 SIMD (Vector128 / Vector128<T>)
        if (Vector128Intrinsics.CanHandle(target))
        {
            return Vector128Intrinsics.Emit(ctx, fn, target, args, sretAddr);
        }

        throw new InvalidOperationException($"InlineIntrinsics mismatch for {target}");
    }

    public static uint EmitPrimitiveHashCode(NcirFunction fn, PrimitiveKind prim, uint val)
    {
        switch (prim)
        {
            case PrimitiveKind.Char:
            {
                uint shifted = fn.BinOp("ishl", val, fn.Icon(NcirType.I32, 16));
                return fn.BinOp("bor", val, shifted);
            }
            case PrimitiveKind.Int64:
            case PrimitiveKind.UInt64:
            case PrimitiveKind.IntPtr:
            case PrimitiveKind.UIntPtr:
            {
                uint lo = fn.Conv("i_reduce", NcirType.I32, val);
                uint hi = fn.Conv("i_reduce", NcirType.I32, fn.BinOp("u_shr", val, fn.Icon(NcirType.I64, 32)));
                return fn.BinOp("bxor", lo, hi);
            }
            default:
                return val;
        }
    }

    private static void EmitInlineNullCheck(CompilationContext ctx, NcirFunction fn, uint ptr)
    {
        var bNull = fn.CreateBlock();
        var bOk = fn.CreateBlock();
        fn.BrIf(fn.ICmp("eq", ptr, fn.Icon(NcirType.Ptr, 0)), bNull, bOk);
        fn.SwitchToBlock(bNull);
        fn.Call(ctx.GetColdThrowHelper("System.NullReferenceException"), false);
        fn.Trap(64);
        fn.SwitchToBlock(bOk);
    }
}

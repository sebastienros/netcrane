// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using NetCrane.Frontend.IR;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend.Lowering;

/// <summary>
/// Hardware SIMD lowering for <c>System.Runtime.Intrinsics.Vector128</c> and <c>Vector128&lt;T&gt;</c>
/// directly to Cranelift 128-bit vector IR (x86-64 SSE2+ / ARM64 NEON).
/// Shared across <see cref="InlineIntrinsics"/> (zero-call direct inline lowering),
/// <see cref="IntrinsicLowerer"/> (standalone fallback bodies), and ReachabilityAnalyzer.
/// </summary>
public static class Vector128Intrinsics
{
    public static bool TryGetLane(
        TypeDesc elemType,
        out NcirV128Lane lane,
        out bool isSigned,
        out int elemSize,
        out int laneCount)
    {
        switch (elemType.Primitive)
        {
            case PrimitiveKind.Byte:
                lane = NcirV128Lane.I8x16; isSigned = false; elemSize = 1; laneCount = 16; return true;
            case PrimitiveKind.SByte:
                lane = NcirV128Lane.I8x16; isSigned = true; elemSize = 1; laneCount = 16; return true;
            case PrimitiveKind.UInt16:
                lane = NcirV128Lane.I16x8; isSigned = false; elemSize = 2; laneCount = 8; return true;
            case PrimitiveKind.Int16:
                lane = NcirV128Lane.I16x8; isSigned = true; elemSize = 2; laneCount = 8; return true;
            case PrimitiveKind.UInt32:
                lane = NcirV128Lane.I32x4; isSigned = false; elemSize = 4; laneCount = 4; return true;
            case PrimitiveKind.Int32:
                lane = NcirV128Lane.I32x4; isSigned = true; elemSize = 4; laneCount = 4; return true;
            case PrimitiveKind.UInt64:
            case PrimitiveKind.UIntPtr:
                lane = NcirV128Lane.I64x2; isSigned = false; elemSize = 8; laneCount = 2; return true;
            case PrimitiveKind.Int64:
            case PrimitiveKind.IntPtr:
                lane = NcirV128Lane.I64x2; isSigned = true; elemSize = 8; laneCount = 2; return true;
            case PrimitiveKind.Single:
                lane = NcirV128Lane.F32x4; isSigned = true; elemSize = 4; laneCount = 4; return true;
            case PrimitiveKind.Double:
                lane = NcirV128Lane.F64x2; isSigned = true; elemSize = 8; laneCount = 2; return true;
            default:
                lane = default; isSigned = false; elemSize = 0; laneCount = 0; return false;
        }
    }

    public static bool IsVector128Type(TypeDesc t, out TypeDesc elemType)
    {
        if (t is DefinedTypeDesc dt &&
            dt.BaseFullName == "System.Runtime.Intrinsics.Vector128`1" &&
            dt.TypeArgs.Length == 1)
        {
            elemType = dt.TypeArgs[0];
            return true;
        }
        elemType = null!;
        return false;
    }

    private static bool TryResolveElementType(MethodDesc m, out TypeDesc elemType, out NcirV128Lane lane, out bool isSigned, out int elemSize, out int laneCount)
    {
        elemType = null!;
        lane = default; isSigned = false; elemSize = 0; laneCount = 0;

        if (m.DeclaringType is DefinedTypeDesc dt && dt.BaseFullName == "System.Runtime.Intrinsics.Vector128`1" && dt.TypeArgs.Length == 1)
        {
            elemType = dt.TypeArgs[0];
        }
        else if (m.MethodTypeArgs.Length == 1)
        {
            elemType = m.MethodTypeArgs[0];
        }
        else if (IsVector128Type(m.ReturnType, out var retEl))
        {
            elemType = retEl;
        }
        else if (m.ParamTypes.Length > 0 && IsVector128Type(m.ParamTypes[0], out var p0El))
        {
            elemType = p0El;
        }
        else
        {
            return false;
        }

        return TryGetLane(elemType, out lane, out isSigned, out elemSize, out laneCount);
    }

    public static bool CanHandle(MethodDesc m)
    {
        if (m.HasThis) return false;
        string decl = m.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : m.DeclaringType.FullName;
        if (decl is not ("System.Runtime.Intrinsics.Vector128" or "System.Runtime.Intrinsics.Vector128`1"))
            return false;

        string name = m.Name;
        int argc = m.ParamTypes.Length;

        if (decl == "System.Runtime.Intrinsics.Vector128" && name == "get_IsHardwareAccelerated" && argc == 0)
            return true;

        // Bitcast reinterprets: Vector128.As<TFrom, TTo>, Vector128.AsByte/AsInt32/AsSingle/...
        if (decl == "System.Runtime.Intrinsics.Vector128" && argc == 1 &&
            IsVector128Type(m.ParamTypes[0], out _) && IsVector128Type(m.ReturnType, out _))
        {
            if (name is "As" or "AsByte" or "AsSByte" or "AsInt16" or "AsUInt16"
                or "AsInt32" or "AsUInt32" or "AsInt64" or "AsUInt64"
                or "AsNInt" or "AsNUInt" or "AsSingle" or "AsDouble")
                return true;
        }

        if (!TryResolveElementType(m, out var elemType, out var lane, out _, out _, out int laneCount))
            return false;

        if (decl == "System.Runtime.Intrinsics.Vector128`1")
        {
            return name switch
            {
                "get_IsSupported" or "get_Count" or "get_Zero" or "get_AllBitsSet" or "get_One" when argc == 0 => true,
                "op_Addition" or "op_Subtraction" or "op_BitwiseAnd" or "op_BitwiseOr" or "op_ExclusiveOr"
                    or "op_Equality" or "op_Inequality"
                    when argc == 2 && IsVector128Type(m.ParamTypes[0], out _) && IsVector128Type(m.ParamTypes[1], out _) => true,
                "op_Multiply" when argc == 2 && lane != NcirV128Lane.I8x16 &&
                    ((IsVector128Type(m.ParamTypes[0], out _) && (IsVector128Type(m.ParamTypes[1], out _) || m.ParamTypes[1].Equals(elemType))) ||
                     (m.ParamTypes[0].Equals(elemType) && IsVector128Type(m.ParamTypes[1], out _))) => true,
                "op_Division" when argc == 2 && lane is NcirV128Lane.F32x4 or NcirV128Lane.F64x2 &&
                    IsVector128Type(m.ParamTypes[0], out _) && (IsVector128Type(m.ParamTypes[1], out _) || m.ParamTypes[1].Equals(elemType)) => true,
                "op_UnaryNegation" or "op_OnesComplement" when argc == 1 && IsVector128Type(m.ParamTypes[0], out _) => true,
                _ => false
            };
        }

        // decl == "System.Runtime.Intrinsics.Vector128"
        switch (name)
        {
            case "Create":
                if (argc == 1 && m.ParamTypes[0].Equals(elemType)) return true;
                if (argc == laneCount && m.ParamTypes.All(p => p.Equals(elemType))) return true;
                return false;
            case "CreateScalar":
            case "CreateScalarUnsafe":
                return argc == 1 && m.ParamTypes[0].Equals(elemType);
            case "LoadUnsafe":
                if (argc == 1 && m.ParamTypes[0].IsByRef) return true;
                if (argc == 2 && m.ParamTypes[0].IsByRef && m.ParamTypes[1].Primitive == PrimitiveKind.UIntPtr) return true;
                return false;
            case "Load":
            case "LoadAligned":
            case "LoadAlignedNonTemporal":
                return argc == 1 && m.ParamTypes[0].IsPointer;
            case "StoreUnsafe":
                if (argc == 2 && IsVector128Type(m.ParamTypes[0], out _) && m.ParamTypes[1].IsByRef) return true;
                if (argc == 3 && IsVector128Type(m.ParamTypes[0], out _) && m.ParamTypes[1].IsByRef && m.ParamTypes[2].Primitive == PrimitiveKind.UIntPtr) return true;
                return false;
            case "Store":
            case "StoreAligned":
            case "StoreAlignedNonTemporal":
                return argc == 2 && IsVector128Type(m.ParamTypes[0], out _) && m.ParamTypes[1].IsPointer;
            case "Add":
            case "Subtract":
            case "BitwiseAnd":
            case "BitwiseOr":
            case "Xor":
            case "AndNot":
            case "Min":
            case "Max":
            case "Equals":
            case "EqualsAll":
            case "EqualsAny":
            case "LessThan":
            case "LessThanAll":
            case "LessThanAny":
            case "LessThanOrEqual":
            case "LessThanOrEqualAll":
            case "LessThanOrEqualAny":
            case "GreaterThan":
            case "GreaterThanAll":
            case "GreaterThanAny":
            case "GreaterThanOrEqual":
            case "GreaterThanOrEqualAll":
            case "GreaterThanOrEqualAny":
                return argc == 2 && IsVector128Type(m.ParamTypes[0], out _) && IsVector128Type(m.ParamTypes[1], out _);
            case "Multiply":
                if (lane == NcirV128Lane.I8x16) return false;
                return argc == 2 &&
                    ((IsVector128Type(m.ParamTypes[0], out _) && (IsVector128Type(m.ParamTypes[1], out _) || m.ParamTypes[1].Equals(elemType))) ||
                     (m.ParamTypes[0].Equals(elemType) && IsVector128Type(m.ParamTypes[1], out _)));
            case "Divide":
                return argc == 2 && lane is NcirV128Lane.F32x4 or NcirV128Lane.F64x2 &&
                    IsVector128Type(m.ParamTypes[0], out _) && (IsVector128Type(m.ParamTypes[1], out _) || m.ParamTypes[1].Equals(elemType));
            case "Negate":
            case "Abs":
            case "OnesComplement":
            case "ExtractMostSignificantBits":
            case "ToScalar":
            case "Sum":
                return argc == 1 && IsVector128Type(m.ParamTypes[0], out _);
            case "Sqrt":
                return argc == 1 && lane is NcirV128Lane.F32x4 or NcirV128Lane.F64x2 && IsVector128Type(m.ParamTypes[0], out _);
            case "ConditionalSelect":
                return argc == 3 && IsVector128Type(m.ParamTypes[0], out _) && IsVector128Type(m.ParamTypes[1], out _) && IsVector128Type(m.ParamTypes[2], out _);
            case "Dot":
                return argc == 2 && lane != NcirV128Lane.I8x16 && IsVector128Type(m.ParamTypes[0], out _) && IsVector128Type(m.ParamTypes[1], out _);
            case "GetElementUnsafe":
                return argc == 2 && IsVector128Type(m.ParamTypes[0], out _) && m.ParamTypes[1].Primitive == PrimitiveKind.Int32;
            case "SetElementUnsafe":
                return argc == 3 && m.ParamTypes[0].IsByRef && m.ParamTypes[1].Primitive == PrimitiveKind.Int32 && m.ParamTypes[2].Equals(elemType);
            default:
                return false;
        }
    }

    /// <summary>
    /// Emits hardware Cranelift v128 SIMD NCIR for <paramref name="m"/>.
    /// For struct returns (<c>Vector128&lt;T&gt;</c>), writes 16 bytes into <paramref name="sretAddr"/> and returns <paramref name="sretAddr"/>.
    /// </summary>
    public static uint? Emit(
        CompilationContext ctx,
        NcirFunction fn,
        MethodDesc m,
        uint[] args,
        uint? sretAddr)
    {
        string decl = m.DeclaringType is DefinedTypeDesc dt ? dt.BaseFullName : m.DeclaringType.FullName;
        string name = m.Name;

        if (decl == "System.Runtime.Intrinsics.Vector128" && name == "get_IsHardwareAccelerated")
            return fn.Icon(NcirType.I32, 1);

        // Reinterpret casts (As / AsByte / AsSingle / ...)
        if (decl == "System.Runtime.Intrinsics.Vector128" && args.Length == 1 &&
            name is "As" or "AsByte" or "AsSByte" or "AsInt16" or "AsUInt16"
                or "AsInt32" or "AsUInt32" or "AsInt64" or "AsUInt64"
                or "AsNInt" or "AsNUInt" or "AsSingle" or "AsDouble")
        {
            uint v = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            fn.VStore(v, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }

        TryResolveElementType(m, out var elemType, out var lane, out bool isSigned, out int elemSize, out int laneCount);
        bool isFloat = lane is NcirV128Lane.F32x4 or NcirV128Lane.F64x2;

        // Constant properties on Vector128<T>
        if (name == "get_IsSupported") return fn.Icon(NcirType.I32, 1);
        if (name == "get_Count") return fn.Icon(NcirType.I32, laneCount);
        if (name == "get_Zero")
        {
            uint v = fn.VSplat(NcirV128Lane.I64x2, fn.Icon(NcirType.I64, 0));
            fn.VStore(v, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "get_AllBitsSet")
        {
            uint v = fn.VSplat(NcirV128Lane.I64x2, fn.Icon(NcirType.I64, -1));
            fn.VStore(v, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "get_One")
        {
            uint one = lane switch
            {
                NcirV128Lane.F32x4 => fn.F32Con(1.0f),
                NcirV128Lane.F64x2 => fn.F64Con(1.0),
                NcirV128Lane.I64x2 => fn.Icon(NcirType.I64, 1),
                _ => fn.Icon(NcirType.I32, 1)
            };
            fn.VStore(fn.VSplat(lane, one), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }

        // Create / CreateScalar / Load / Store
        if (name == "Create")
        {
            if (args.Length == 1)
            {
                uint v = fn.VSplat(lane, args[0]);
                fn.VStore(v, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
                return sretAddr.Value;
            }
            for (int i = 0; i < args.Length; i++)
            {
                uint elemAddr = i == 0 ? sretAddr!.Value : fn.BinOp("i_add", sretAddr!.Value, fn.Icon(NcirType.Ptr, i * elemSize));
                IntrinsicLowerer.EmitStoreTyped(fn, elemType, elemAddr, args[i]);
            }
            return sretAddr!.Value;
        }
        if (name is "CreateScalar" or "CreateScalarUnsafe")
        {
            if (name == "CreateScalar")
            {
                fn.VStore(fn.VSplat(NcirV128Lane.I64x2, fn.Icon(NcirType.I64, 0)), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            }
            IntrinsicLowerer.EmitStoreTyped(fn, elemType, sretAddr!.Value, args[0]);
            return sretAddr.Value;
        }
        if (name is "LoadUnsafe" or "Load" or "LoadAligned" or "LoadAlignedNonTemporal")
        {
            uint addr = args[0];
            if (args.Length == 2)
            {
                uint byteOff = elemSize == 1 ? args[1] : fn.BinOp("i_mul", args[1], fn.Icon(NcirType.Ptr, elemSize));
                addr = fn.BinOp("i_add", addr, byteOff);
            }
            uint v = fn.VLoad(lane, addr);
            fn.VStore(v, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "StoreUnsafe" or "Store" or "StoreAligned" or "StoreAlignedNonTemporal")
        {
            uint v = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint addr = args[1];
            if (args.Length == 3)
            {
                uint byteOff = elemSize == 1 ? args[2] : fn.BinOp("i_mul", args[2], fn.Icon(NcirType.Ptr, elemSize));
                addr = fn.BinOp("i_add", addr, byteOff);
            }
            fn.VStore(v, addr);
            return null;
        }

        // Element accessors
        if (name == "ToScalar")
        {
            uint v = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint raw = fn.VExtractLane(lane, v, 0);
            return ExtendExtractedLane(fn, elemType, raw);
        }
        if (name == "GetElementUnsafe")
        {
            uint idx64 = fn.Conv("u_extend", NcirType.Ptr, args[1]);
            uint byteOff = elemSize == 1 ? idx64 : fn.BinOp("i_mul", idx64, fn.Icon(NcirType.Ptr, elemSize));
            uint addr = fn.BinOp("i_add", args[0], byteOff);
            return IntrinsicLowerer.EmitLoadTyped(fn, elemType, addr);
        }
        if (name == "SetElementUnsafe")
        {
            uint idx64 = fn.Conv("u_extend", NcirType.Ptr, args[1]);
            uint byteOff = elemSize == 1 ? idx64 : fn.BinOp("i_mul", idx64, fn.Icon(NcirType.Ptr, elemSize));
            uint addr = fn.BinOp("i_add", args[0], byteOff);
            IntrinsicLowerer.EmitStoreTyped(fn, elemType, addr, args[2]);
            return null;
        }

        // Arithmetic & bitwise binary ops
        if (name is "Add" or "op_Addition")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VAdd(lane, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "Subtract" or "op_Subtraction")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VSub(lane, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "Multiply" or "op_Multiply")
        {
            uint va = IsVector128Type(m.ParamTypes[0], out _) ? fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap) : fn.VSplat(lane, args[0]);
            uint vb = IsVector128Type(m.ParamTypes[1], out _) ? fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap) : fn.VSplat(lane, args[1]);
            fn.VStore(fn.VMul(lane, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "Divide" or "op_Division")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = IsVector128Type(m.ParamTypes[1], out _) ? fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap) : fn.VSplat(lane, args[1]);
            fn.VStore(fn.VDiv(lane, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "Negate" or "op_UnaryNegation")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VNeg(lane, va), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "Abs")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint res = (isSigned || isFloat) ? fn.VAbs(lane, va) : va;
            fn.VStore(res, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "Sqrt")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VSqrt(lane, va), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "BitwiseAnd" or "op_BitwiseAnd")
        {
            uint va = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(NcirV128Lane.I8x16, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VBand(va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "BitwiseOr" or "op_BitwiseOr")
        {
            uint va = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(NcirV128Lane.I8x16, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VBor(va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "Xor" or "op_ExclusiveOr")
        {
            uint va = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(NcirV128Lane.I8x16, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VBxor(va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name is "OnesComplement" or "op_OnesComplement")
        {
            uint va = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VBnot(va), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "AndNot")
        {
            uint va = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(NcirV128Lane.I8x16, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VBand(va, fn.VBnot(vb)), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "ConditionalSelect")
        {
            uint vc = fn.VLoad(NcirV128Lane.I8x16, args[0], 0, NcirMemFlags.NoTrap);
            uint va = fn.VLoad(NcirV128Lane.I8x16, args[1], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(NcirV128Lane.I8x16, args[2], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VBitselect(vc, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "Min")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VMin(lane, isSigned, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }
        if (name == "Max")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap);
            fn.VStore(fn.VMax(lane, isSigned, va, vb), sretAddr!.Value, 0, NcirMemFlags.NoTrap);
            return sretAddr.Value;
        }

        // Comparisons & bitmasks
        if (name == "ExtractMostSignificantBits")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            return fn.VBitmask(lane, va);
        }
        if (name is "op_Equality" or "op_Inequality")
        {
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap);
            uint eqMask = fn.VCmp(lane, 0 /* eq */, va, vb);
            uint allEq = fn.VAllTrue(lane, eqMask);
            return name == "op_Inequality" ? fn.BinOp("bxor", allEq, fn.Icon(NcirType.I32, 1)) : allEq;
        }
        if (TryGetComparisonOp(name, isFloat, isSigned, out byte cmpCc, out int cmpMode))
        {
            // cmpMode: 0 = vector mask, 1 = All, 2 = Any
            uint va = fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            uint vb = fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap);
            uint mask = fn.VCmp(lane, cmpCc, va, vb);
            if (cmpMode == 0)
            {
                fn.VStore(mask, sretAddr!.Value, 0, NcirMemFlags.NoTrap);
                return sretAddr.Value;
            }
            return cmpMode == 1 ? fn.VAllTrue(lane, mask) : fn.VAnyTrue(mask);
        }

        // Horizontal reductions: Sum & Dot
        if (name is "Sum" or "Dot")
        {
            uint vec = name == "Dot"
                ? fn.VMul(lane, fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap), fn.VLoad(lane, args[1], 0, NcirMemFlags.NoTrap))
                : fn.VLoad(lane, args[0], 0, NcirMemFlags.NoTrap);
            string addOp = isFloat ? "f_add" : "i_add";
            uint acc = ExtendExtractedLane(fn, elemType, fn.VExtractLane(lane, vec, 0));
            for (byte i = 1; i < laneCount; i++)
            {
                uint elem = ExtendExtractedLane(fn, elemType, fn.VExtractLane(lane, vec, i));
                acc = fn.BinOp(addOp, acc, elem);
            }
            return TruncateToElement(fn, elemType, acc);
        }

        throw new InvalidOperationException($"Unhandled Vector128 intrinsic {m.FullDisplayName}");
    }

    private static bool TryGetComparisonOp(string name, bool isFloat, bool isSigned, out byte cc, out int mode)
    {
        cc = 0; mode = 0;
        string core;
        if (name.EndsWith("All", StringComparison.Ordinal)) { mode = 1; core = name[..^3]; }
        else if (name.EndsWith("Any", StringComparison.Ordinal)) { mode = 2; core = name[..^3]; }
        else { mode = 0; core = name; }

        if (isFloat)
        {
            // FloatCC: 0=eq, 2=lt, 3=le, 4=gt, 5=ge
            cc = core switch
            {
                "Equals" => 0,
                "LessThan" => 2,
                "LessThanOrEqual" => 3,
                "GreaterThan" => 4,
                "GreaterThanOrEqual" => 5,
                _ => (byte)255
            };
        }
        else
        {
            // IntCC: 0=eq, 2=slt, 3=sle, 4=sgt, 5=sge, 6=ult, 7=ule, 8=ugt, 9=uge
            cc = core switch
            {
                "Equals" => 0,
                "LessThan" => isSigned ? (byte)2 : (byte)6,
                "LessThanOrEqual" => isSigned ? (byte)3 : (byte)7,
                "GreaterThan" => isSigned ? (byte)4 : (byte)8,
                "GreaterThanOrEqual" => isSigned ? (byte)5 : (byte)9,
                _ => (byte)255
            };
        }
        return cc != 255;
    }

    private static uint ExtendExtractedLane(NcirFunction fn, TypeDesc elemType, uint raw) => elemType.Primitive switch
    {
        PrimitiveKind.Byte => fn.Conv("u_extend", NcirType.I32, raw),
        PrimitiveKind.SByte => fn.Conv("s_extend", NcirType.I32, raw),
        PrimitiveKind.UInt16 => fn.Conv("u_extend", NcirType.I32, raw),
        PrimitiveKind.Int16 => fn.Conv("s_extend", NcirType.I32, raw),
        _ => raw
    };

    private static uint TruncateToElement(NcirFunction fn, TypeDesc elemType, uint val) => elemType.Primitive switch
    {
        PrimitiveKind.Byte => fn.BinOp("band", val, fn.Icon(NcirType.I32, 0xFF)),
        PrimitiveKind.SByte => fn.Conv("s_extend", NcirType.I32, fn.Conv("i_reduce", NcirType.I8, val)),
        PrimitiveKind.UInt16 => fn.BinOp("band", val, fn.Icon(NcirType.I32, 0xFFFF)),
        PrimitiveKind.Int16 => fn.Conv("s_extend", NcirType.I32, fn.Conv("i_reduce", NcirType.I16, val)),
        _ => val
    };
}

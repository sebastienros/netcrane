// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;

namespace NetCrane.Frontend.IR;

public enum NcirType : byte
{
    I8 = 0,
    I16 = 1,
    I32 = 2,
    I64 = 3,
    F32 = 4,
    F64 = 5,
    Ptr = 6,
    V128 = 7
}

public enum NcirV128Lane : byte
{
    I8x16 = 0,
    I16x8 = 1,
    I32x4 = 2,
    I64x2 = 3,
    F32x4 = 4,
    F64x2 = 5
}

[Flags]
public enum NcirMemFlags : byte
{
    None = 0,
    /// <summary>Memory location is immutable; enables Cranelift GVN/CSE across intervening stores.</summary>
    ReadOnly = 1,
    /// <summary>Address is guaranteed valid and will not trap (stack slots, globals, rodata tables).</summary>
    NoTrap = 2,
    /// <summary>Memory op may be moved across control flow/traps (use only on unconditionally valid rodata/globals).</summary>
    CanMove = 4,
    /// <summary>Shortcut for unconditionally valid read-only static tables (vtables, delegate tables).</summary>
    RodataTable = ReadOnly | NoTrap | CanMove
}

public static class NcirTypeExtensions
{
    public static string ToWireName(this NcirType ty) => ty switch
    {
        NcirType.I8 => "i8",
        NcirType.I16 => "i16",
        NcirType.I32 => "i32",
        NcirType.I64 => "i64",
        NcirType.F32 => "f32",
        NcirType.F64 => "f64",
        NcirType.Ptr => "ptr",
        NcirType.V128 => "v128",
        _ => throw new ArgumentOutOfRangeException(nameof(ty))
    };
}

public enum NcirOp : byte
{
    Icon = 0,
    F32Con = 1,
    F64Con = 2,
    UseVar = 3,
    DefVar = 4,
    StackAddr = 5,
    GlobalAddr = 6,
    FuncAddr = 7,
    Load = 8,
    SLoad8 = 9,
    ULoad8 = 10,
    SLoad16 = 11,
    ULoad16 = 12,
    SLoad32 = 13,
    ULoad32 = 14,
    Store = 15,
    Store8 = 16,
    Store16 = 17,
    Store32 = 18,
    IAdd = 19,
    ISub = 20,
    IMul = 21,
    SDiv = 22,
    UDiv = 23,
    SRem = 24,
    URem = 25,
    INeg = 26,
    Band = 27,
    Bor = 28,
    Bxor = 29,
    Bnot = 30,
    Ishl = 31,
    SShr = 32,
    UShr = 33,
    Rotl = 34,
    Rotr = 35,
    Clz = 36,
    Ctz = 37,
    Popcnt = 38,
    Bswap = 39,
    SAddOvf = 40,
    UAddOvf = 41,
    SSubOvf = 42,
    USubOvf = 43,
    SMulOvf = 44,
    UMulOvf = 45,
    FAdd = 46,
    FSub = 47,
    FMul = 48,
    FDiv = 49,
    FNeg = 50,
    FAbs = 51,
    FSqrt = 52,
    FMin = 53,
    FMax = 54,
    FCeil = 55,
    FFloor = 56,
    FTrunc = 57,
    FNearest = 58,
    FCopysign = 59,
    ICmp = 60,
    FCmp = 61,
    SExtend = 62,
    UExtend = 63,
    IReduce = 64,
    FConvertFromSInt = 65,
    FConvertFromUInt = 66,
    FConvertToSIntSat = 67,
    FConvertToUIntSat = 68,
    FPromote = 69,
    FDemote = 70,
    Bitcast = 71,
    Select = 72,
    Call = 73,
    CallIndirect = 74,
    MemCopy = 75,
    MemSet = 76,
    Jump = 77,
    BrIf = 78,
    BrTable = 79,
    Return = 80,
    Trap = 81,
    AtomicRmw = 82,
    AtomicCas = 83,
    Fence = 84,
    AtomicLoad = 85,
    AtomicStore = 86,
    VLoad = 87,
    VStore = 88,
    VSplat = 89,
    VAdd = 90,
    VSub = 91,
    VMul = 92,
    VDiv = 93,
    VNeg = 94,
    VAbs = 95,
    VSqrt = 96,
    VBand = 97,
    VBor = 98,
    VBxor = 99,
    VBnot = 100,
    VMin = 101,
    VMax = 102,
    VCmp = 103,
    VBitselect = 104,
    VExtractLane = 105,
    VInsertLane = 106,
    VBitmask = 107,
    VAllTrue = 108,
    VAnyTrue = 109,
    VBitcast = 110
}

public enum NcirAtomicOp : byte
{
    Add = 0,
    Sub = 1,
    Xchg = 2,
    And = 3,
    Or = 4,
    Xor = 5
}

public struct NcirInst
{
    public NcirOp Op;
    public NcirType Type;
    public byte Aux;
    public uint A;
    public uint B;
    public uint C;
    public uint D;
    public long Imm64;
    public string? Str;
    public uint[]? U32Array;
    public NcirType[]? TypeArray;
}

public sealed record NcirExternFunc(string Name, NcirType[] Params, NcirType[] Returns);

public sealed record NcirDataReloc(uint Offset, string Kind, string Target, long Addend = 0);

public sealed class NcirDataObject
{
    public required string Name { get; init; }
    public bool Writable { get; init; }
    public bool Imported { get; init; }
    public ulong Align { get; init; } = 8;
    public byte[]? Bytes { get; init; }
    public ulong ZeroSize { get; init; }
    public List<NcirDataReloc> Relocs { get; } = new();
}

public sealed record NcirStackSlot(uint Size, byte AlignShift = 4);

public sealed class NcirBlock
{
    public int Id { get; }
    public List<NcirInst> Insts { get; } = new();
    public bool IsTerminated { get; set; }

    public NcirBlock(int id) => Id = id;
}

public sealed class NcirFunction
{
    public required string Name { get; init; }
    public bool Exported { get; init; }
    public List<NcirType> Params { get; } = new();
    public List<NcirType> Returns { get; } = new();
    public List<NcirType> Vars { get; } = new();
    public List<NcirStackSlot> StackSlots { get; } = new();
    public List<NcirBlock> Blocks { get; } = new();

    private uint _nextVal;
    public NcirBlock CurrentBlock { get; private set; } = null!;

    public uint NextVal() => _nextVal++;

    public uint DeclareVar(NcirType ty)
    {
        uint id = (uint)Vars.Count;
        Vars.Add(ty);
        return id;
    }

    public uint CreateStackSlot(uint size, byte alignShift = 4)
    {
        uint id = (uint)StackSlots.Count;
        StackSlots.Add(new NcirStackSlot(Math.Max(1u, size), alignShift));
        return id;
    }

    public NcirBlock CreateBlock()
    {
        var blk = new NcirBlock(Blocks.Count);
        Blocks.Add(blk);
        CurrentBlock ??= blk;
        return blk;
    }

    public void SwitchToBlock(NcirBlock blk) => CurrentBlock = blk;

    private void Emit(in NcirInst inst, bool terminates = false)
    {
        if (CurrentBlock.IsTerminated) return;
        CurrentBlock.Insts.Add(inst);
        if (terminates) CurrentBlock.IsTerminated = true;
    }

    // --- Ergonomic Instruction Builders (zero closure allocation!) ---

    public uint Icon(NcirType ty, long val)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.Icon, Type = ty, A = d, Imm64 = val });
        return d;
    }

    public uint F32Con(float val)
    {
        uint d = NextVal();
        uint bits = BitConverter.SingleToUInt32Bits(val);
        Emit(new NcirInst { Op = NcirOp.F32Con, A = d, B = bits });
        return d;
    }

    public uint F64Con(double val)
    {
        uint d = NextVal();
        ulong bits = BitConverter.DoubleToUInt64Bits(val);
        Emit(new NcirInst { Op = NcirOp.F64Con, A = d, Imm64 = unchecked((long)bits) });
        return d;
    }

    public uint UseVar(uint varId)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.UseVar, A = d, B = varId });
        return d;
    }

    public void DefVar(uint varId, uint src)
    {
        Emit(new NcirInst { Op = NcirOp.DefVar, A = varId, B = src });
    }

    public uint StackAddr(uint slot, int offset = 0)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.StackAddr, A = d, B = slot, C = unchecked((uint)offset) });
        return d;
    }

    public uint GlobalAddr(string name)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.GlobalAddr, A = d, Str = name });
        return d;
    }

    public uint FuncAddr(string name)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.FuncAddr, A = d, Str = name });
        return d;
    }

    public uint Load(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.Load, ty, addr, offset, flags);
    public uint SLoad8(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.SLoad8, ty, addr, offset, flags);
    public uint ULoad8(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.ULoad8, ty, addr, offset, flags);
    public uint SLoad16(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.SLoad16, ty, addr, offset, flags);
    public uint ULoad16(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.ULoad16, ty, addr, offset, flags);
    public uint SLoad32(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.SLoad32, ty, addr, offset, flags);
    public uint ULoad32(NcirType ty, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitLoad(NcirOp.ULoad32, ty, addr, offset, flags);

    private uint EmitLoad(NcirOp op, NcirType ty, uint addr, int offset, NcirMemFlags flags)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = op, Type = ty, Aux = (byte)flags, A = d, B = addr, C = unchecked((uint)offset) });
        return d;
    }

    public void Store(uint val, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitStore(NcirOp.Store, val, addr, offset, flags);
    public void Store8(uint val, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitStore(NcirOp.Store8, val, addr, offset, flags);
    public void Store16(uint val, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitStore(NcirOp.Store16, val, addr, offset, flags);
    public void Store32(uint val, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None) => EmitStore(NcirOp.Store32, val, addr, offset, flags);

    private void EmitStore(NcirOp op, uint val, uint addr, int offset, NcirMemFlags flags)
    {
        Emit(new NcirInst { Op = op, Aux = (byte)flags, A = val, B = addr, C = unchecked((uint)offset) });
    }

    public uint BinOp(string op, uint a, uint b)
    {
        uint d = NextVal();
        NcirOp code = op switch
        {
            "i_add" => NcirOp.IAdd,
            "i_sub" => NcirOp.ISub,
            "i_mul" => NcirOp.IMul,
            "s_div" => NcirOp.SDiv,
            "u_div" => NcirOp.UDiv,
            "s_rem" => NcirOp.SRem,
            "u_rem" => NcirOp.URem,
            "band" => NcirOp.Band,
            "bor" => NcirOp.Bor,
            "bxor" => NcirOp.Bxor,
            "ishl" => NcirOp.Ishl,
            "s_shr" => NcirOp.SShr,
            "u_shr" => NcirOp.UShr,
            "rotl" => NcirOp.Rotl,
            "rotr" => NcirOp.Rotr,
            "f_add" => NcirOp.FAdd,
            "f_sub" => NcirOp.FSub,
            "f_mul" => NcirOp.FMul,
            "f_div" => NcirOp.FDiv,
            "f_min" => NcirOp.FMin,
            "f_max" => NcirOp.FMax,
            "f_copysign" => NcirOp.FCopysign,
            _ => throw new ArgumentException($"Unknown BinOp '{op}'")
        };
        Emit(new NcirInst { Op = code, A = d, B = a, C = b });
        return d;
    }

    public uint UnOp(string op, uint a)
    {
        uint d = NextVal();
        NcirOp code = op switch
        {
            "i_neg" => NcirOp.INeg,
            "bnot" => NcirOp.Bnot,
            "clz" => NcirOp.Clz,
            "ctz" => NcirOp.Ctz,
            "popcnt" => NcirOp.Popcnt,
            "bswap" => NcirOp.Bswap,
            "f_neg" => NcirOp.FNeg,
            "f_abs" => NcirOp.FAbs,
            "f_sqrt" => NcirOp.FSqrt,
            "f_ceil" => NcirOp.FCeil,
            "f_floor" => NcirOp.FFloor,
            "f_trunc" => NcirOp.FTrunc,
            "f_nearest" => NcirOp.FNearest,
            _ => throw new ArgumentException($"Unknown UnOp '{op}'")
        };
        Emit(new NcirInst { Op = code, A = d, B = a });
        return d;
    }

    public (uint Result, uint Overflow) OvfOp(string op, uint a, uint b)
    {
        uint d = NextVal();
        uint ovf = NextVal();
        NcirOp code = op switch
        {
            "s_add_ovf" => NcirOp.SAddOvf,
            "u_add_ovf" => NcirOp.UAddOvf,
            "s_sub_ovf" => NcirOp.SSubOvf,
            "u_sub_ovf" => NcirOp.USubOvf,
            "s_mul_ovf" => NcirOp.SMulOvf,
            "u_mul_ovf" => NcirOp.UMulOvf,
            _ => throw new ArgumentException($"Unknown OvfOp '{op}'")
        };
        Emit(new NcirInst { Op = code, A = d, B = ovf, C = a, D = b });
        return (d, ovf);
    }

    public uint ICmp(string cc, uint a, uint b)
    {
        uint d = NextVal();
        byte ccCode = cc switch
        {
            "eq" => 0, "ne" => 1, "slt" => 2, "sle" => 3, "sgt" => 4,
            "sge" => 5, "ult" => 6, "ule" => 7, "ugt" => 8, "uge" => 9,
            _ => throw new ArgumentException($"Unknown IntCC '{cc}'")
        };
        Emit(new NcirInst { Op = NcirOp.ICmp, Aux = ccCode, A = d, B = a, C = b });
        return d;
    }

    public uint FCmp(string cc, uint a, uint b)
    {
        uint d = NextVal();
        byte ccCode = cc switch
        {
            "eq" => 0, "ne" => 1, "lt" => 2, "le" => 3, "gt" => 4,
            "ge" => 5, "ord" => 6, "uno" => 7, "ueq" => 8, "one" => 9,
            "ult" => 10, "ule" => 11, "ugt" => 12, "uge" => 13,
            _ => throw new ArgumentException($"Unknown FloatCC '{cc}'")
        };
        Emit(new NcirInst { Op = NcirOp.FCmp, Aux = ccCode, A = d, B = a, C = b });
        return d;
    }

    public uint Conv(string op, NcirType ty, uint src)
    {
        uint d = NextVal();
        NcirOp code = op switch
        {
            "s_extend" => NcirOp.SExtend,
            "u_extend" => NcirOp.UExtend,
            "i_reduce" => NcirOp.IReduce,
            "f_convert_from_s_int" => NcirOp.FConvertFromSInt,
            "f_convert_from_u_int" => NcirOp.FConvertFromUInt,
            "f_convert_to_s_int_sat" => NcirOp.FConvertToSIntSat,
            "f_convert_to_u_int_sat" => NcirOp.FConvertToUIntSat,
            "bitcast" => NcirOp.Bitcast,
            _ => throw new ArgumentException($"Unknown Conv '{op}'")
        };
        Emit(new NcirInst { Op = code, Type = ty, A = d, B = src });
        return d;
    }

    public uint FPromote(uint src)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.FPromote, A = d, B = src });
        return d;
    }

    public uint FDemote(uint src)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.FDemote, A = d, B = src });
        return d;
    }

    public uint Select(uint cond, uint thenVal, uint elseVal)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.Select, A = d, B = cond, C = thenVal, D = elseVal });
        return d;
    }

    public uint? Call(string func, bool hasReturn, params uint[] args)
    {
        uint? d = hasReturn ? NextVal() : null;
        uint[] argCopy = args.Length == 0 ? Array.Empty<uint>() : (uint[])args.Clone();
        Emit(new NcirInst
        {
            Op = NcirOp.Call,
            Aux = hasReturn ? (byte)1 : (byte)0,
            A = d ?? 0,
            Str = func,
            U32Array = argCopy
        });
        return d;
    }

    public uint? CallIndirect(uint callee, NcirType[] paramTypes, NcirType? retType, params uint[] args)
    {
        uint? d = retType.HasValue ? NextVal() : null;
        uint[] argCopy = args.Length == 0 ? Array.Empty<uint>() : (uint[])args.Clone();
        NcirType[] pCopy = paramTypes.Length == 0 ? Array.Empty<NcirType>() : (NcirType[])paramTypes.Clone();
        Emit(new NcirInst
        {
            Op = NcirOp.CallIndirect,
            Type = retType ?? NcirType.I32,
            Aux = retType.HasValue ? (byte)1 : (byte)0,
            A = d ?? 0,
            B = callee,
            TypeArray = pCopy,
            U32Array = argCopy
        });
        return d;
    }

    public void MemCopy(uint dstAddr, uint srcAddr, uint len)
    {
        Emit(new NcirInst { Op = NcirOp.MemCopy, A = dstAddr, B = srcAddr, C = len });
    }

    public void MemSet(uint dstAddr, uint valByte, uint len)
    {
        Emit(new NcirInst { Op = NcirOp.MemSet, A = dstAddr, B = valByte, C = len });
    }

    public uint AtomicRmw(NcirAtomicOp op, NcirType ty, uint addr, uint val)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.AtomicRmw, Type = ty, Aux = (byte)op, A = d, B = addr, C = val });
        return d;
    }

    public uint AtomicCas(NcirType ty, uint addr, uint expected, uint replacement)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.AtomicCas, Type = ty, A = d, B = addr, C = expected, D = replacement });
        return d;
    }

    public void Fence()
    {
        Emit(new NcirInst { Op = NcirOp.Fence });
    }

    public uint AtomicLoad(NcirType ty, uint addr)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.AtomicLoad, Type = ty, A = d, B = addr });
        return d;
    }

    public void AtomicStore(NcirType ty, uint val, uint addr)
    {
        Emit(new NcirInst { Op = NcirOp.AtomicStore, Type = ty, A = val, B = addr });
    }

    // --- 128-bit SIMD Builders ---

    public uint VLoad(NcirV128Lane lane, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VLoad, Type = (NcirType)(byte)lane, Aux = (byte)flags, A = d, B = addr, C = unchecked((uint)offset) });
        return d;
    }

    public void VStore(uint val, uint addr, int offset = 0, NcirMemFlags flags = NcirMemFlags.None)
    {
        Emit(new NcirInst { Op = NcirOp.VStore, Aux = (byte)flags, A = val, B = addr, C = unchecked((uint)offset) });
    }

    public uint VSplat(NcirV128Lane lane, uint src)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VSplat, Aux = (byte)lane, A = d, B = src });
        return d;
    }

    public uint VAdd(NcirV128Lane lane, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VAdd, Aux = (byte)lane, A = d, B = a, C = b });
        return d;
    }

    public uint VSub(NcirV128Lane lane, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VSub, Aux = (byte)lane, A = d, B = a, C = b });
        return d;
    }

    public uint VMul(NcirV128Lane lane, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VMul, Aux = (byte)lane, A = d, B = a, C = b });
        return d;
    }

    public uint VDiv(NcirV128Lane lane, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VDiv, Aux = (byte)lane, A = d, B = a, C = b });
        return d;
    }

    public uint VNeg(NcirV128Lane lane, uint a)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VNeg, Aux = (byte)lane, A = d, B = a });
        return d;
    }

    public uint VAbs(NcirV128Lane lane, uint a)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VAbs, Aux = (byte)lane, A = d, B = a });
        return d;
    }

    public uint VSqrt(NcirV128Lane lane, uint a)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VSqrt, Aux = (byte)lane, A = d, B = a });
        return d;
    }

    public uint VBand(uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBand, A = d, B = a, C = b });
        return d;
    }

    public uint VBor(uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBor, A = d, B = a, C = b });
        return d;
    }

    public uint VBxor(uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBxor, A = d, B = a, C = b });
        return d;
    }

    public uint VBnot(uint a)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBnot, A = d, B = a });
        return d;
    }

    public uint VMin(NcirV128Lane lane, bool signed, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VMin, Type = (NcirType)(byte)lane, Aux = signed ? (byte)1 : (byte)0, A = d, B = a, C = b });
        return d;
    }

    public uint VMax(NcirV128Lane lane, bool signed, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VMax, Type = (NcirType)(byte)lane, Aux = signed ? (byte)1 : (byte)0, A = d, B = a, C = b });
        return d;
    }

    public uint VCmp(NcirV128Lane lane, byte cc, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VCmp, Type = (NcirType)(byte)lane, Aux = cc, A = d, B = a, C = b });
        return d;
    }

    public uint VBitselect(uint cond, uint a, uint b)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBitselect, A = d, B = cond, C = a, D = b });
        return d;
    }

    public uint VExtractLane(NcirV128Lane lane, uint vec, byte idx)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VExtractLane, Type = (NcirType)(byte)lane, Aux = idx, A = d, B = vec });
        return d;
    }

    public uint VInsertLane(NcirV128Lane lane, uint vec, uint val, byte idx)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VInsertLane, Type = (NcirType)(byte)lane, Aux = idx, A = d, B = vec, C = val });
        return d;
    }

    public uint VBitmask(NcirV128Lane lane, uint vec)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBitmask, Aux = (byte)lane, A = d, B = vec });
        return d;
    }

    public uint VAllTrue(NcirV128Lane lane, uint vec)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VAllTrue, Aux = (byte)lane, A = d, B = vec });
        return d;
    }

    public uint VAnyTrue(uint vec)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VAnyTrue, A = d, B = vec });
        return d;
    }

    public uint VBitcast(NcirV128Lane lane, uint src)
    {
        uint d = NextVal();
        Emit(new NcirInst { Op = NcirOp.VBitcast, Aux = (byte)lane, A = d, B = src });
        return d;
    }

    public void Jump(NcirBlock target)
    {
        Emit(new NcirInst { Op = NcirOp.Jump, A = (uint)target.Id }, terminates: true);
    }

    public void BrIf(uint cond, NcirBlock thenBlk, NcirBlock elseBlk)
    {
        Emit(new NcirInst { Op = NcirOp.BrIf, A = cond, B = (uint)thenBlk.Id, C = (uint)elseBlk.Id }, terminates: true);
    }

    public void BrTable(uint index, NcirBlock defaultBlk, int[] targetIds)
    {
        uint[] copy = new uint[targetIds.Length];
        for (int i = 0; i < targetIds.Length; i++) copy[i] = (uint)targetIds[i];
        Emit(new NcirInst { Op = NcirOp.BrTable, A = index, B = (uint)defaultBlk.Id, U32Array = copy }, terminates: true);
    }

    public void Return(uint? val = null)
    {
        Emit(new NcirInst { Op = NcirOp.Return, Aux = val.HasValue ? (byte)1 : (byte)0, A = val ?? 0 }, terminates: true);
    }

    public void Trap(byte code = 1)
    {
        Emit(new NcirInst { Op = NcirOp.Trap, Aux = code }, terminates: true);
    }
}

public sealed class NcirModule
{
    public byte PointerSize { get; init; } = 8;
    public string OptLevel { get; set; } = "speed";
    public Dictionary<string, NcirExternFunc> ExternFuncs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, NcirDataObject> DataObjects { get; } = new(StringComparer.Ordinal);
    public List<NcirFunction> Functions { get; } = new();

    private Stream? _funcStream;
    private BinaryWriter? _funcStreamWriter;
    private Dictionary<string, uint>? _streamStrToIdx;
    private List<string>? _streamStrings;
    private int _streamedFuncCount;

    public int TotalFunctionCount => _streamedFuncCount + Functions.Count;

    public void EnableFunctionStreaming(Stream funcTempStream)
    {
        _funcStream = funcTempStream;
        _funcStreamWriter = new BinaryWriter(funcTempStream, Encoding.UTF8, leaveOpen: true);
        _streamStrToIdx = new Dictionary<string, uint>(StringComparer.Ordinal);
        _streamStrings = new List<string>();
        _streamedFuncCount = 0;
    }

    private uint InternStreamString(string s)
    {
        if (_streamStrToIdx!.TryGetValue(s, out uint idx)) return idx;
        idx = (uint)_streamStrings!.Count;
        _streamStrToIdx[s] = idx;
        _streamStrings.Add(s);
        return idx;
    }

    public void FlushFunctions()
    {
        if (_funcStreamWriter is null || Functions.Count == 0) return;
        for (int f = 0; f < Functions.Count; f++)
        {
            WriteFunctionBinary(_funcStreamWriter, Functions[f], InternStreamString);
            _streamedFuncCount++;
        }
        Functions.Clear();
    }

    public void DeclareExtern(string name, NcirType[] paramTypes, NcirType[] returnTypes)
    {
        if (!ExternFuncs.ContainsKey(name))
        {
            ExternFuncs[name] = new NcirExternFunc(name, paramTypes, returnTypes);
        }
    }

    public void AddData(NcirDataObject obj)
    {
        DataObjects[obj.Name] = obj;
    }

    public void DeclareExternData(string name, bool writable = true)
    {
        if (!DataObjects.ContainsKey(name))
        {
            DataObjects[name] = new NcirDataObject
            {
                Name = name,
                Writable = writable,
                Imported = true,
                Align = 8,
                ZeroSize = 0
            };
        }
    }

    /// <summary>
    /// Writes compact binary NCIR v2 ("NCIR\x02") with interned symbol table and raw data blobs.
    /// </summary>
    public void WriteBinary(Stream stream)
    {
        Dictionary<string, uint> strToIdx;
        List<string> strings;
        Func<string, uint> intern;

        if (_funcStream is not null && _funcStreamWriter is not null)
        {
            FlushFunctions();
            _funcStreamWriter.Flush();
            strToIdx = _streamStrToIdx!;
            strings = _streamStrings!;
            intern = InternStreamString;
        }
        else
        {
            strToIdx = new Dictionary<string, uint>(StringComparer.Ordinal);
            strings = new List<string>();
            intern = s =>
            {
                if (strToIdx.TryGetValue(s, out uint idx)) return idx;
                idx = (uint)strings.Count;
                strToIdx[s] = idx;
                strings.Add(s);
                return idx;
            };
        }

        foreach (var ext in ExternFuncs.Values) intern(ext.Name);
        foreach (var d in DataObjects.Values)
        {
            intern(d.Name);
            foreach (var r in d.Relocs) intern(r.Target);
        }
        if (_funcStream is null)
        {
            foreach (var fn in Functions)
            {
                intern(fn.Name);
                foreach (var blk in fn.Blocks)
                {
                    var insts = blk.Insts;
                    for (int i = 0; i < insts.Count; i++)
                    {
                        if (insts[i].Str is string sym) intern(sym);
                    }
                }
            }
        }

        using var bw = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        // Header: magic "NCIR", version 2, pointer_size, opt_level
        bw.Write((byte)'N');
        bw.Write((byte)'C');
        bw.Write((byte)'I');
        bw.Write((byte)'R');
        bw.Write((byte)2);
        bw.Write(PointerSize);
        byte optCode = OptLevel switch
        {
            "none" or "O0" or "0" => 0,
            "speed_and_size" or "Oz" or "Os" => 2,
            _ => 1
        };
        bw.Write(optCode);

        // String table
        bw.Write((uint)strings.Count);
        foreach (var s in strings)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            bw.Write((uint)utf8.Length);
            bw.Write(utf8);
        }

        // Extern funcs
        bw.Write((uint)ExternFuncs.Count);
        foreach (var ext in ExternFuncs.Values)
        {
            bw.Write(strToIdx[ext.Name]);
            bw.Write((ushort)ext.Params.Length);
            foreach (var p in ext.Params) bw.Write((byte)p);
            bw.Write((ushort)ext.Returns.Length);
            foreach (var r in ext.Returns) bw.Write((byte)r);
        }

        // Data objects
        bw.Write((uint)DataObjects.Count);
        foreach (var d in DataObjects.Values)
        {
            bw.Write(strToIdx[d.Name]);
            byte flags = (byte)((d.Writable ? 1 : 0) | (d.Bytes is not null ? 2 : 0) | (d.Imported ? 4 : 0));
            bw.Write(flags);
            bw.Write(d.Align);
            if (d.Bytes is not null)
            {
                bw.Write((uint)d.Bytes.Length);
                bw.Write(d.Bytes);
            }
            else
            {
                bw.Write(d.ZeroSize);
            }
            bw.Write((uint)d.Relocs.Count);
            foreach (var r in d.Relocs)
            {
                bw.Write(r.Offset);
                bw.Write((byte)(r.Kind == "func" ? 0 : 1));
                bw.Write(strToIdx[r.Target]);
                bw.Write(r.Addend);
            }
        }

        // Functions
        if (_funcStream is not null)
        {
            bw.Write((uint)_streamedFuncCount);
            bw.Flush();
            _funcStream.Position = 0;
            _funcStream.CopyTo(stream);
        }
        else
        {
            bw.Write((uint)Functions.Count);
            foreach (var fn in Functions)
            {
                WriteFunctionBinary(bw, fn, intern);
            }
            bw.Flush();
        }
    }

    private static void WriteFunctionBinary(BinaryWriter bw, NcirFunction fn, Func<string, uint> intern)
    {
        bw.Write(intern(fn.Name));
        bw.Write((byte)(fn.Exported ? 1 : 0));
        bw.Write((ushort)fn.Params.Count);
        foreach (var p in fn.Params) bw.Write((byte)p);
        bw.Write((ushort)fn.Returns.Count);
        foreach (var r in fn.Returns) bw.Write((byte)r);
        bw.Write((uint)fn.Vars.Count);
        foreach (var v in fn.Vars) bw.Write((byte)v);
        bw.Write((uint)fn.StackSlots.Count);
        foreach (var s in fn.StackSlots)
        {
            bw.Write(s.Size);
            bw.Write(s.AlignShift);
        }
        bw.Write((uint)fn.Blocks.Count);
        foreach (var blk in fn.Blocks)
        {
            var insts = blk.Insts;
            bw.Write((uint)insts.Count);
            for (int i = 0; i < insts.Count; i++)
            {
                ref readonly var ins = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(insts)[i];
                bw.Write((byte)ins.Op);
                switch (ins.Op)
                {
                    case NcirOp.Icon:
                        bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.Imm64); break;
                    case NcirOp.F32Con:
                        bw.Write(ins.A); bw.Write(ins.B); break;
                    case NcirOp.F64Con:
                        bw.Write(ins.A); bw.Write(unchecked((ulong)ins.Imm64)); break;
                    case NcirOp.UseVar:
                    case NcirOp.DefVar:
                        bw.Write(ins.A); bw.Write(ins.B); break;
                    case NcirOp.StackAddr:
                        bw.Write(ins.A); bw.Write(ins.B); bw.Write(unchecked((int)ins.C)); break;
                    case NcirOp.GlobalAddr:
                    case NcirOp.FuncAddr:
                        bw.Write(ins.A); bw.Write(intern(ins.Str!)); break;
                        case NcirOp.Load:
                        case NcirOp.SLoad8:
                        case NcirOp.ULoad8:
                        case NcirOp.SLoad16:
                        case NcirOp.ULoad16:
                        case NcirOp.SLoad32:
                        case NcirOp.ULoad32:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); bw.Write(unchecked((int)ins.C)); bw.Write(ins.Aux); break;
                        case NcirOp.Store:
                        case NcirOp.Store8:
                        case NcirOp.Store16:
                        case NcirOp.Store32:
                            bw.Write(ins.A); bw.Write(ins.B); bw.Write(unchecked((int)ins.C)); bw.Write(ins.Aux); break;
                        case NcirOp.IAdd: case NcirOp.ISub: case NcirOp.IMul:
                        case NcirOp.SDiv: case NcirOp.UDiv: case NcirOp.SRem: case NcirOp.URem:
                        case NcirOp.Band: case NcirOp.Bor: case NcirOp.Bxor:
                        case NcirOp.Ishl: case NcirOp.SShr: case NcirOp.UShr:
                        case NcirOp.Rotl: case NcirOp.Rotr:
                        case NcirOp.FAdd: case NcirOp.FSub: case NcirOp.FMul: case NcirOp.FDiv:
                        case NcirOp.FMin: case NcirOp.FMax: case NcirOp.FCopysign:
                        case NcirOp.MemCopy: case NcirOp.MemSet:
                        case NcirOp.BrIf:
                            bw.Write(ins.A); bw.Write(ins.B); bw.Write(ins.C); break;
                        case NcirOp.INeg: case NcirOp.Bnot: case NcirOp.Clz: case NcirOp.Ctz:
                        case NcirOp.Popcnt: case NcirOp.Bswap:
                        case NcirOp.FNeg: case NcirOp.FAbs: case NcirOp.FSqrt:
                        case NcirOp.FCeil: case NcirOp.FFloor: case NcirOp.FTrunc: case NcirOp.FNearest:
                        case NcirOp.FPromote: case NcirOp.FDemote:
                            bw.Write(ins.A); bw.Write(ins.B); break;
                        case NcirOp.SAddOvf: case NcirOp.UAddOvf:
                        case NcirOp.SSubOvf: case NcirOp.USubOvf:
                        case NcirOp.SMulOvf: case NcirOp.UMulOvf:
                        case NcirOp.Select:
                            bw.Write(ins.A); bw.Write(ins.B); bw.Write(ins.C); bw.Write(ins.D); break;
                        case NcirOp.ICmp:
                        case NcirOp.FCmp:
                            bw.Write(ins.A); bw.Write(ins.Aux); bw.Write(ins.B); bw.Write(ins.C); break;
                        case NcirOp.SExtend: case NcirOp.UExtend: case NcirOp.IReduce:
                        case NcirOp.FConvertFromSInt: case NcirOp.FConvertFromUInt:
                        case NcirOp.FConvertToSIntSat: case NcirOp.FConvertToUIntSat:
                        case NcirOp.Bitcast:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); break;
                        case NcirOp.Call:
                            bw.Write(ins.Aux);
                            if (ins.Aux != 0) bw.Write(ins.A);
                            bw.Write(intern(ins.Str!));
                            bw.Write((ushort)ins.U32Array!.Length);
                            foreach (uint a in ins.U32Array) bw.Write(a);
                            break;
                        case NcirOp.CallIndirect:
                            bw.Write(ins.Aux);
                            if (ins.Aux != 0) { bw.Write(ins.A); bw.Write((byte)ins.Type); }
                            bw.Write(ins.B);
                            bw.Write((ushort)ins.TypeArray!.Length);
                            foreach (var pt in ins.TypeArray) bw.Write((byte)pt);
                            bw.Write((ushort)ins.U32Array!.Length);
                            foreach (uint a in ins.U32Array) bw.Write(a);
                            break;
                        case NcirOp.Jump:
                            bw.Write(ins.A); break;
                        case NcirOp.BrTable:
                            bw.Write(ins.A); bw.Write(ins.B);
                            bw.Write((uint)ins.U32Array!.Length);
                            foreach (uint t in ins.U32Array) bw.Write(t);
                            break;
                        case NcirOp.Return:
                            bw.Write(ins.Aux);
                            if (ins.Aux != 0) bw.Write(ins.A);
                            break;
                        case NcirOp.Trap:
                            bw.Write(ins.Aux); break;
                        case NcirOp.AtomicRmw:
                            bw.Write(ins.A); bw.Write(ins.Aux); bw.Write((byte)ins.Type); bw.Write(ins.B); bw.Write(ins.C); break;
                        case NcirOp.AtomicCas:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); bw.Write(ins.C); bw.Write(ins.D); break;
                        case NcirOp.Fence:
                            break;
                        case NcirOp.AtomicLoad:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); break;
                        case NcirOp.AtomicStore:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); break;
                        case NcirOp.VLoad:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); bw.Write(unchecked((int)ins.C)); bw.Write(ins.Aux); break;
                        case NcirOp.VStore:
                            bw.Write(ins.A); bw.Write(ins.B); bw.Write(unchecked((int)ins.C)); bw.Write(ins.Aux); break;
                        case NcirOp.VSplat: case NcirOp.VNeg: case NcirOp.VAbs: case NcirOp.VSqrt:
                        case NcirOp.VBitmask: case NcirOp.VAllTrue: case NcirOp.VBitcast:
                            bw.Write(ins.A); bw.Write(ins.Aux); bw.Write(ins.B); break;
                        case NcirOp.VAdd: case NcirOp.VSub: case NcirOp.VMul: case NcirOp.VDiv:
                            bw.Write(ins.A); bw.Write(ins.Aux); bw.Write(ins.B); bw.Write(ins.C); break;
                        case NcirOp.VBand: case NcirOp.VBor: case NcirOp.VBxor:
                            bw.Write(ins.A); bw.Write(ins.B); bw.Write(ins.C); break;
                        case NcirOp.VBnot: case NcirOp.VAnyTrue:
                            bw.Write(ins.A); bw.Write(ins.B); break;
                        case NcirOp.VMin: case NcirOp.VMax: case NcirOp.VCmp:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.Aux); bw.Write(ins.B); bw.Write(ins.C); break;
                        case NcirOp.VBitselect:
                            bw.Write(ins.A); bw.Write(ins.B); bw.Write(ins.C); bw.Write(ins.D); break;
                        case NcirOp.VExtractLane:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); bw.Write(ins.Aux); break;
                        case NcirOp.VInsertLane:
                            bw.Write(ins.A); bw.Write((byte)ins.Type); bw.Write(ins.B); bw.Write(ins.C); bw.Write(ins.Aux); break;
                    }
                }
            }
    }

    private static readonly string[] IntCcNames = { "eq", "ne", "slt", "sle", "sgt", "sge", "ult", "ule", "ugt", "uge" };
    private static readonly string[] FloatCcNames = { "eq", "ne", "lt", "le", "gt", "ge", "ord", "uno", "ueq", "one", "ult", "ule", "ugt", "uge" };

    private static string OpJsonName(NcirOp op) => op switch
    {
        NcirOp.Icon => "icon", NcirOp.F32Con => "f32_con", NcirOp.F64Con => "f64_con",
        NcirOp.UseVar => "use_var", NcirOp.DefVar => "def_var",
        NcirOp.StackAddr => "stack_addr", NcirOp.GlobalAddr => "global_addr", NcirOp.FuncAddr => "func_addr",
        NcirOp.Load => "load", NcirOp.SLoad8 => "s_load8", NcirOp.ULoad8 => "u_load8",
        NcirOp.SLoad16 => "s_load16", NcirOp.ULoad16 => "u_load16",
        NcirOp.SLoad32 => "s_load32", NcirOp.ULoad32 => "u_load32",
        NcirOp.Store => "store", NcirOp.Store8 => "store8", NcirOp.Store16 => "store16", NcirOp.Store32 => "store32",
        NcirOp.IAdd => "i_add", NcirOp.ISub => "i_sub", NcirOp.IMul => "i_mul",
        NcirOp.SDiv => "s_div", NcirOp.UDiv => "u_div", NcirOp.SRem => "s_rem", NcirOp.URem => "u_rem",
        NcirOp.INeg => "i_neg", NcirOp.Band => "band", NcirOp.Bor => "bor", NcirOp.Bxor => "bxor", NcirOp.Bnot => "bnot",
        NcirOp.Ishl => "ishl", NcirOp.SShr => "s_shr", NcirOp.UShr => "u_shr",
        NcirOp.Rotl => "rotl", NcirOp.Rotr => "rotr", NcirOp.Clz => "clz", NcirOp.Ctz => "ctz",
        NcirOp.Popcnt => "popcnt", NcirOp.Bswap => "bswap",
        NcirOp.SAddOvf => "s_add_ovf", NcirOp.UAddOvf => "u_add_ovf",
        NcirOp.SSubOvf => "s_sub_ovf", NcirOp.USubOvf => "u_sub_ovf",
        NcirOp.SMulOvf => "s_mul_ovf", NcirOp.UMulOvf => "u_mul_ovf",
        NcirOp.FAdd => "f_add", NcirOp.FSub => "f_sub", NcirOp.FMul => "f_mul", NcirOp.FDiv => "f_div",
        NcirOp.FNeg => "f_neg", NcirOp.FAbs => "f_abs", NcirOp.FSqrt => "f_sqrt",
        NcirOp.FMin => "f_min", NcirOp.FMax => "f_max", NcirOp.FCeil => "f_ceil",
        NcirOp.FFloor => "f_floor", NcirOp.FTrunc => "f_trunc", NcirOp.FNearest => "f_nearest",
        NcirOp.FCopysign => "f_copysign", NcirOp.ICmp => "i_cmp", NcirOp.FCmp => "f_cmp",
        NcirOp.SExtend => "s_extend", NcirOp.UExtend => "u_extend", NcirOp.IReduce => "i_reduce",
        NcirOp.FConvertFromSInt => "f_convert_from_s_int", NcirOp.FConvertFromUInt => "f_convert_from_u_int",
        NcirOp.FConvertToSIntSat => "f_convert_to_s_int_sat", NcirOp.FConvertToUIntSat => "f_convert_to_u_int_sat",
        NcirOp.FPromote => "f_promote", NcirOp.FDemote => "f_demote", NcirOp.Bitcast => "bitcast",
        NcirOp.Select => "select", NcirOp.Call => "call", NcirOp.CallIndirect => "call_indirect",
        NcirOp.MemCopy => "mem_copy", NcirOp.MemSet => "mem_set",
        NcirOp.Jump => "jump", NcirOp.BrIf => "br_if", NcirOp.BrTable => "br_table",
        NcirOp.Return => "return", NcirOp.Trap => "trap",
        NcirOp.AtomicRmw => "atomic_rmw", NcirOp.AtomicCas => "atomic_cas",
        NcirOp.Fence => "fence", NcirOp.AtomicLoad => "atomic_load", NcirOp.AtomicStore => "atomic_store",
        NcirOp.VLoad => "v_load", NcirOp.VStore => "v_store", NcirOp.VSplat => "v_splat",
        NcirOp.VAdd => "v_add", NcirOp.VSub => "v_sub", NcirOp.VMul => "v_mul", NcirOp.VDiv => "v_div",
        NcirOp.VNeg => "v_neg", NcirOp.VAbs => "v_abs", NcirOp.VSqrt => "v_sqrt",
        NcirOp.VBand => "v_band", NcirOp.VBor => "v_bor", NcirOp.VBxor => "v_bxor", NcirOp.VBnot => "v_bnot",
        NcirOp.VMin => "v_min", NcirOp.VMax => "v_max", NcirOp.VCmp => "v_cmp",
        NcirOp.VBitselect => "v_bitselect", NcirOp.VExtractLane => "v_extract_lane",
        NcirOp.VInsertLane => "v_insert_lane", NcirOp.VBitmask => "v_bitmask",
        NcirOp.VAllTrue => "v_all_true", NcirOp.VAnyTrue => "v_any_true", NcirOp.VBitcast => "v_bitcast",
        _ => throw new ArgumentOutOfRangeException(nameof(op))
    };

    private static void WriteInstJson(Utf8JsonWriter w, in NcirInst ins)
    {
        w.WriteStartObject();
        w.WriteString("op", OpJsonName(ins.Op));
        switch (ins.Op)
        {
            case NcirOp.Icon:
                w.WriteNumber("dst", ins.A); w.WriteString("ty", ins.Type.ToWireName()); w.WriteNumber("val", ins.Imm64); break;
            case NcirOp.F32Con:
                w.WriteNumber("dst", ins.A); w.WriteNumber("bits", ins.B); break;
            case NcirOp.F64Con:
                w.WriteNumber("dst", ins.A); w.WriteNumber("bits", unchecked((ulong)ins.Imm64)); break;
            case NcirOp.UseVar:
                w.WriteNumber("dst", ins.A); w.WriteNumber("var", ins.B); break;
            case NcirOp.DefVar:
                w.WriteNumber("var", ins.A); w.WriteNumber("src", ins.B); break;
            case NcirOp.StackAddr:
                w.WriteNumber("dst", ins.A); w.WriteNumber("slot", ins.B);
                if (ins.C != 0) w.WriteNumber("offset", unchecked((int)ins.C));
                break;
            case NcirOp.GlobalAddr:
            case NcirOp.FuncAddr:
                w.WriteNumber("dst", ins.A); w.WriteString("name", ins.Str!); break;
            case NcirOp.Load: case NcirOp.SLoad8: case NcirOp.ULoad8:
            case NcirOp.SLoad16: case NcirOp.ULoad16: case NcirOp.SLoad32: case NcirOp.ULoad32:
                w.WriteNumber("dst", ins.A); w.WriteString("ty", ins.Type.ToWireName()); w.WriteNumber("addr", ins.B);
                if (ins.C != 0) w.WriteNumber("offset", unchecked((int)ins.C));
                if (ins.Aux != 0) w.WriteNumber("flags", ins.Aux);
                break;
            case NcirOp.Store: case NcirOp.Store8: case NcirOp.Store16: case NcirOp.Store32:
                w.WriteNumber("val", ins.A); w.WriteNumber("addr", ins.B);
                if (ins.C != 0) w.WriteNumber("offset", unchecked((int)ins.C));
                if (ins.Aux != 0) w.WriteNumber("flags", ins.Aux);
                break;
            case NcirOp.IAdd: case NcirOp.ISub: case NcirOp.IMul:
            case NcirOp.SDiv: case NcirOp.UDiv: case NcirOp.SRem: case NcirOp.URem:
            case NcirOp.Band: case NcirOp.Bor: case NcirOp.Bxor:
            case NcirOp.Ishl: case NcirOp.SShr: case NcirOp.UShr:
            case NcirOp.Rotl: case NcirOp.Rotr:
            case NcirOp.FAdd: case NcirOp.FSub: case NcirOp.FMul: case NcirOp.FDiv:
            case NcirOp.FMin: case NcirOp.FMax: case NcirOp.FCopysign:
                w.WriteNumber("dst", ins.A); w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.INeg: case NcirOp.Bnot: case NcirOp.Clz: case NcirOp.Ctz:
            case NcirOp.Popcnt: case NcirOp.Bswap:
            case NcirOp.FNeg: case NcirOp.FAbs: case NcirOp.FSqrt:
            case NcirOp.FCeil: case NcirOp.FFloor: case NcirOp.FTrunc: case NcirOp.FNearest:
                w.WriteNumber("dst", ins.A); w.WriteNumber("a", ins.B); break;
            case NcirOp.SAddOvf: case NcirOp.UAddOvf:
            case NcirOp.SSubOvf: case NcirOp.USubOvf:
            case NcirOp.SMulOvf: case NcirOp.UMulOvf:
                w.WriteNumber("dst", ins.A); w.WriteNumber("ovf", ins.B); w.WriteNumber("a", ins.C); w.WriteNumber("b", ins.D); break;
            case NcirOp.ICmp:
                w.WriteNumber("dst", ins.A); w.WriteString("cc", IntCcNames[ins.Aux]); w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.FCmp:
                w.WriteNumber("dst", ins.A); w.WriteString("cc", FloatCcNames[ins.Aux]); w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.SExtend: case NcirOp.UExtend: case NcirOp.IReduce:
            case NcirOp.FConvertFromSInt: case NcirOp.FConvertFromUInt:
            case NcirOp.FConvertToSIntSat: case NcirOp.FConvertToUIntSat:
            case NcirOp.Bitcast:
                w.WriteNumber("dst", ins.A); w.WriteString("ty", ins.Type.ToWireName()); w.WriteNumber("src", ins.B); break;
            case NcirOp.FPromote: case NcirOp.FDemote:
                w.WriteNumber("dst", ins.A); w.WriteNumber("src", ins.B); break;
            case NcirOp.Select:
                w.WriteNumber("dst", ins.A); w.WriteNumber("cond", ins.B); w.WriteNumber("then_val", ins.C); w.WriteNumber("else_val", ins.D); break;
            case NcirOp.Call:
                if (ins.Aux != 0) w.WriteNumber("dst", ins.A);
                w.WriteString("func", ins.Str!);
                if (ins.U32Array!.Length > 0)
                {
                    w.WriteStartArray("args");
                    foreach (uint a in ins.U32Array) w.WriteNumberValue(a);
                    w.WriteEndArray();
                }
                break;
            case NcirOp.CallIndirect:
                if (ins.Aux != 0) w.WriteNumber("dst", ins.A);
                w.WriteNumber("callee", ins.B);
                if (ins.TypeArray!.Length > 0)
                {
                    w.WriteStartArray("params");
                    foreach (var p in ins.TypeArray) w.WriteStringValue(p.ToWireName());
                    w.WriteEndArray();
                }
                if (ins.Aux != 0) w.WriteString("ret", ins.Type.ToWireName());
                if (ins.U32Array!.Length > 0)
                {
                    w.WriteStartArray("args");
                    foreach (uint a in ins.U32Array) w.WriteNumberValue(a);
                    w.WriteEndArray();
                }
                break;
            case NcirOp.MemCopy:
                w.WriteNumber("dst_addr", ins.A); w.WriteNumber("src_addr", ins.B); w.WriteNumber("len", ins.C); break;
            case NcirOp.MemSet:
                w.WriteNumber("dst_addr", ins.A); w.WriteNumber("val_byte", ins.B); w.WriteNumber("len", ins.C); break;
            case NcirOp.Jump:
                w.WriteNumber("target", ins.A); break;
            case NcirOp.BrIf:
                w.WriteNumber("cond", ins.A); w.WriteNumber("then_block", ins.B); w.WriteNumber("else_block", ins.C); break;
            case NcirOp.BrTable:
                w.WriteNumber("index", ins.A); w.WriteNumber("default_block", ins.B);
                w.WriteStartArray("targets");
                foreach (uint t in ins.U32Array!) w.WriteNumberValue(t);
                w.WriteEndArray();
                break;
            case NcirOp.Return:
                if (ins.Aux != 0) w.WriteNumber("val", ins.A);
                break;
            case NcirOp.Trap:
                w.WriteNumber("code", ins.Aux); break;
            case NcirOp.AtomicRmw:
                w.WriteNumber("dst", ins.A); w.WriteNumber("atomic_op", ins.Aux); w.WriteString("ty", ins.Type.ToWireName());
                w.WriteNumber("addr", ins.B); w.WriteNumber("val", ins.C); break;
            case NcirOp.AtomicCas:
                w.WriteNumber("dst", ins.A); w.WriteString("ty", ins.Type.ToWireName());
                w.WriteNumber("addr", ins.B); w.WriteNumber("expected", ins.C); w.WriteNumber("replacement", ins.D); break;
            case NcirOp.Fence:
                break;
            case NcirOp.AtomicLoad:
                w.WriteNumber("dst", ins.A); w.WriteString("ty", ins.Type.ToWireName()); w.WriteNumber("addr", ins.B); break;
            case NcirOp.AtomicStore:
                w.WriteNumber("val", ins.A); w.WriteString("ty", ins.Type.ToWireName()); w.WriteNumber("addr", ins.B); break;
            case NcirOp.VLoad:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", (byte)ins.Type); w.WriteNumber("addr", ins.B);
                if (ins.C != 0) w.WriteNumber("offset", unchecked((int)ins.C));
                if (ins.Aux != 0) w.WriteNumber("flags", ins.Aux);
                break;
            case NcirOp.VStore:
                w.WriteNumber("val", ins.A); w.WriteNumber("addr", ins.B);
                if (ins.C != 0) w.WriteNumber("offset", unchecked((int)ins.C));
                if (ins.Aux != 0) w.WriteNumber("flags", ins.Aux);
                break;
            case NcirOp.VSplat: case NcirOp.VBitcast:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", ins.Aux); w.WriteNumber("src", ins.B); break;
            case NcirOp.VNeg: case NcirOp.VAbs: case NcirOp.VSqrt:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", ins.Aux); w.WriteNumber("a", ins.B); break;
            case NcirOp.VAdd: case NcirOp.VSub: case NcirOp.VMul: case NcirOp.VDiv:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", ins.Aux); w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.VBand: case NcirOp.VBor: case NcirOp.VBxor:
                w.WriteNumber("dst", ins.A); w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.VBnot:
                w.WriteNumber("dst", ins.A); w.WriteNumber("a", ins.B); break;
            case NcirOp.VMin: case NcirOp.VMax:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", (byte)ins.Type); w.WriteNumber("signed", ins.Aux);
                w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.VCmp:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", (byte)ins.Type); w.WriteNumber("cc", ins.Aux);
                w.WriteNumber("a", ins.B); w.WriteNumber("b", ins.C); break;
            case NcirOp.VBitselect:
                w.WriteNumber("dst", ins.A); w.WriteNumber("cond", ins.B); w.WriteNumber("a", ins.C); w.WriteNumber("b", ins.D); break;
            case NcirOp.VExtractLane:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", (byte)ins.Type); w.WriteNumber("vec", ins.B); w.WriteNumber("idx", ins.Aux); break;
            case NcirOp.VInsertLane:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", (byte)ins.Type); w.WriteNumber("vec", ins.B); w.WriteNumber("val", ins.C); w.WriteNumber("idx", ins.Aux); break;
            case NcirOp.VBitmask: case NcirOp.VAllTrue:
                w.WriteNumber("dst", ins.A); w.WriteNumber("lane", ins.Aux); w.WriteNumber("vec", ins.B); break;
            case NcirOp.VAnyTrue:
                w.WriteNumber("dst", ins.A); w.WriteNumber("vec", ins.B); break;
        }
        w.WriteEndObject();
    }

    public void WriteJson(Stream stream)
    {
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
        w.WriteStartObject();
        w.WriteNumber("pointer_size", PointerSize);
        w.WriteString("opt_level", OptLevel);

        w.WriteStartArray("extern_funcs");
        foreach (var ext in ExternFuncs.Values)
        {
            w.WriteStartObject();
            w.WriteString("name", ext.Name);
            w.WriteStartArray("params");
            foreach (var p in ext.Params) w.WriteStringValue(p.ToWireName());
            w.WriteEndArray();
            w.WriteStartArray("returns");
            foreach (var r in ext.Returns) w.WriteStringValue(r.ToWireName());
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("data_objects");
        foreach (var d in DataObjects.Values)
        {
            w.WriteStartObject();
            w.WriteString("name", d.Name);
            w.WriteBoolean("writable", d.Writable);
            if (d.Imported) w.WriteBoolean("imported", true);
            w.WriteNumber("align", d.Align);
            if (d.Bytes is not null)
            {
                w.WriteString("bytes_b64", Convert.ToBase64String(d.Bytes));
            }
            else
            {
                w.WriteNumber("zero_size", d.ZeroSize);
            }
            if (d.Relocs.Count > 0)
            {
                w.WriteStartArray("relocs");
                foreach (var r in d.Relocs)
                {
                    w.WriteStartObject();
                    w.WriteNumber("offset", r.Offset);
                    w.WriteString("kind", r.Kind);
                    w.WriteString("target", r.Target);
                    if (r.Addend != 0) w.WriteNumber("addend", r.Addend);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("functions");
        foreach (var fn in Functions)
        {
            w.WriteStartObject();
            w.WriteString("name", fn.Name);
            if (fn.Exported) w.WriteBoolean("exported", true);
            w.WriteStartArray("params");
            foreach (var p in fn.Params) w.WriteStringValue(p.ToWireName());
            w.WriteEndArray();
            w.WriteStartArray("returns");
            foreach (var r in fn.Returns) w.WriteStringValue(r.ToWireName());
            w.WriteEndArray();
            w.WriteStartArray("vars");
            foreach (var v in fn.Vars) w.WriteStringValue(v.ToWireName());
            w.WriteEndArray();
            if (fn.StackSlots.Count > 0)
            {
                w.WriteStartArray("stack_slots");
                foreach (var s in fn.StackSlots)
                {
                    w.WriteStartObject();
                    w.WriteNumber("size", s.Size);
                    w.WriteNumber("align_shift", s.AlignShift);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            w.WriteStartArray("blocks");
            foreach (var blk in fn.Blocks)
            {
                w.WriteStartObject();
                w.WriteStartArray("insts");
                var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(blk.Insts);
                for (int i = 0; i < span.Length; i++) WriteInstJson(w, in span[i]);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteEndObject();
        w.Flush();
    }
}

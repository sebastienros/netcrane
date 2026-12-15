// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Reflection.Metadata;

namespace NetCrane.Frontend.IL;

public enum IlOpCode : ushort
{
    Nop = 0x00, Break = 0x01,
    Ldarg_0 = 0x02, Ldarg_1 = 0x03, Ldarg_2 = 0x04, Ldarg_3 = 0x05,
    Ldloc_0 = 0x06, Ldloc_1 = 0x07, Ldloc_2 = 0x08, Ldloc_3 = 0x09,
    Stloc_0 = 0x0A, Stloc_1 = 0x0B, Stloc_2 = 0x0C, Stloc_3 = 0x0D,
    Ldarg_S = 0x0E, Ldarga_S = 0x0F, Starg_S = 0x10,
    Ldloc_S = 0x11, Ldloca_S = 0x12, Stloc_S = 0x13,
    Ldnull = 0x14,
    Ldc_I4_M1 = 0x15, Ldc_I4_0 = 0x16, Ldc_I4_1 = 0x17, Ldc_I4_2 = 0x18,
    Ldc_I4_3 = 0x19, Ldc_I4_4 = 0x1A, Ldc_I4_5 = 0x1B, Ldc_I4_6 = 0x1C,
    Ldc_I4_7 = 0x1D, Ldc_I4_8 = 0x1E,
    Ldc_I4_S = 0x1F, Ldc_I4 = 0x20, Ldc_I8 = 0x21, Ldc_R4 = 0x22, Ldc_R8 = 0x23,
    Dup = 0x25, Pop = 0x26, Jmp = 0x27, Call = 0x28, Calli = 0x29, Ret = 0x2A,
    Br_S = 0x2B, Brfalse_S = 0x2C, Brtrue_S = 0x2D, Beq_S = 0x2E, Bge_S = 0x2F,
    Bgt_S = 0x30, Ble_S = 0x31, Blt_S = 0x32, Bne_Un_S = 0x33, Bge_Un_S = 0x34,
    Bgt_Un_S = 0x35, Ble_Un_S = 0x36, Blt_Un_S = 0x37,
    Br = 0x38, Brfalse = 0x39, Brtrue = 0x3A, Beq = 0x3B, Bge = 0x3C,
    Bgt = 0x3D, Ble = 0x3E, Blt = 0x3F, Bne_Un = 0x40, Bge_Un = 0x41,
    Bgt_Un = 0x42, Ble_Un = 0x43, Blt_Un = 0x44,
    Switch = 0x45,
    Ldind_I1 = 0x46, Ldind_U1 = 0x47, Ldind_I2 = 0x48, Ldind_U2 = 0x49,
    Ldind_I4 = 0x4A, Ldind_U4 = 0x4B, Ldind_I8 = 0x4C, Ldind_I = 0x4D,
    Ldind_R4 = 0x4E, Ldind_R8 = 0x4F, Ldind_Ref = 0x50,
    Stind_Ref = 0x51, Stind_I1 = 0x52, Stind_I2 = 0x53, Stind_I4 = 0x54,
    Stind_I8 = 0x55, Stind_R4 = 0x56, Stind_R8 = 0x57,
    Add = 0x58, Sub = 0x59, Mul = 0x5A, Div = 0x5B, Div_Un = 0x5C,
    Rem = 0x5D, Rem_Un = 0x5E, And = 0x5F, Or = 0x60, Xor = 0x61,
    Shl = 0x62, Shr = 0x63, Shr_Un = 0x64, Neg = 0x65, Not = 0x66,
    Conv_I1 = 0x67, Conv_I2 = 0x68, Conv_I4 = 0x69, Conv_I8 = 0x6A,
    Conv_R4 = 0x6B, Conv_R8 = 0x6C, Conv_U4 = 0x6D, Conv_U8 = 0x6E,
    Callvirt = 0x6F, Cpobj = 0x70, Ldobj = 0x71, Ldstr = 0x72, Newobj = 0x73,
    Castclass = 0x74, Isinst = 0x75, Conv_R_Un = 0x76, Unbox = 0x79, Throw = 0x7A,
    Ldfld = 0x7B, Ldflda = 0x7C, Stfld = 0x7D, Ldsfld = 0x7E, Ldsflda = 0x7F, Stsfld = 0x80,
    Stobj = 0x81,
    Conv_Ovf_I1_Un = 0x82, Conv_Ovf_I2_Un = 0x83, Conv_Ovf_I4_Un = 0x84, Conv_Ovf_I8_Un = 0x85,
    Conv_Ovf_U1_Un = 0x86, Conv_Ovf_U2_Un = 0x87, Conv_Ovf_U4_Un = 0x88, Conv_Ovf_U8_Un = 0x89,
    Conv_Ovf_I_Un = 0x8A, Conv_Ovf_U_Un = 0x8B,
    Box = 0x8C, Newarr = 0x8D, Ldlen = 0x8E, Ldelema = 0x8F,
    Ldelem_I1 = 0x90, Ldelem_U1 = 0x91, Ldelem_I2 = 0x92, Ldelem_U2 = 0x93,
    Ldelem_I4 = 0x94, Ldelem_U4 = 0x95, Ldelem_I8 = 0x96, Ldelem_I = 0x97,
    Ldelem_R4 = 0x98, Ldelem_R8 = 0x99, Ldelem_Ref = 0x9A,
    Stelem_I = 0x9B, Stelem_I1 = 0x9C, Stelem_I2 = 0x9D, Stelem_I4 = 0x9E,
    Stelem_I8 = 0x9F, Stelem_R4 = 0xA0, Stelem_R8 = 0xA1, Stelem_Ref = 0xA2,
    Ldelem = 0xA3, Stelem = 0xA4, Unbox_Any = 0xA5,
    Conv_Ovf_I1 = 0xB3, Conv_Ovf_U1 = 0xB4, Conv_Ovf_I2 = 0xB5, Conv_Ovf_U2 = 0xB6,
    Conv_Ovf_I4 = 0xB7, Conv_Ovf_U4 = 0xB8, Conv_Ovf_I8 = 0xB9, Conv_Ovf_U8 = 0xBA,
    Refanyval = 0xC2, Ckfinite = 0xC3, Mkrefany = 0xC6, Ldtoken = 0xD0,
    Conv_U2 = 0xD1, Conv_U1 = 0xD2, Conv_I = 0xD3, Conv_Ovf_I = 0xD4, Conv_Ovf_U = 0xD5,
    Add_Ovf = 0xD6, Add_Ovf_Un = 0xD7, Mul_Ovf = 0xD8, Mul_Ovf_Un = 0xD9,
    Sub_Ovf = 0xDA, Sub_Ovf_Un = 0xDB,
    Endfinally = 0xDC, Leave = 0xDD, Leave_S = 0xDE, Stind_I = 0xDF, Conv_U = 0xE0,

    // Two-byte 0xFE opcodes
    Arglist = 0xFE00, Ceq = 0xFE01, Cgt = 0xFE02, Cgt_Un = 0xFE03, Clt = 0xFE04, Clt_Un = 0xFE05,
    Ldftn = 0xFE06, Ldvirtftn = 0xFE07,
    Ldarg = 0xFE09, Ldarga = 0xFE0A, Starg = 0xFE0B,
    Ldloc = 0xFE0C, Ldloca = 0xFE0D, Stloc = 0xFE0E,
    Localloc = 0xFE0F, Endfilter = 0xFE11, Unaligned = 0xFE12, Volatile = 0xFE13,
    Tail = 0xFE14, Initobj = 0xFE15, Constrained = 0xFE16, Cpblk = 0xFE17,
    Initblk = 0xFE18, Rethrow = 0xFE1A, Sizeof = 0xFE1C, Refanytype = 0xFE1D, Readonly = 0xFE1E
}

public sealed class IlInstruction
{
    public int Offset { get; init; }
    public int NextOffset { get; init; }
    public IlOpCode OpCode { get; init; }
    public int Int32Operand { get; init; }
    public long Int64Operand { get; init; }
    public float FloatOperand { get; init; }
    public double DoubleOperand { get; init; }
    public int Token { get; init; }
    public int BranchTarget { get; init; } = -1;
    public int[]? SwitchTargets { get; init; }
}

public static class IlDecoder
{
    public static List<IlInstruction> Decode(ReadOnlySpan<byte> il)
    {
        var list = new List<IlInstruction>(il.Length / 2 + 4);
        int pos = 0;
        while (pos < il.Length)
        {
            int start = pos;
            byte b = il[pos++];
            IlOpCode op = b == 0xFE ? (IlOpCode)(0xFE00 | il[pos++]) : (IlOpCode)b;

            int i32 = 0;
            long i64 = 0;
            float f32 = 0;
            double f64 = 0;
            int token = 0;
            int target = -1;
            int[]? switchTargets = null;

            switch (op)
            {
                // InlineI8
                case IlOpCode.Ldc_I8:
                    i64 = BinaryPrimitives.ReadInt64LittleEndian(il.Slice(pos, 8));
                    pos += 8;
                    break;
                // InlineR
                case IlOpCode.Ldc_R8:
                    f64 = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(il.Slice(pos, 8)));
                    pos += 8;
                    break;
                // ShortInlineR
                case IlOpCode.Ldc_R4:
                    f32 = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4)));
                    pos += 4;
                    break;
                // InlineI
                case IlOpCode.Ldc_I4:
                    i32 = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                    pos += 4;
                    break;
                // ShortInlineI (signed)
                case IlOpCode.Ldc_I4_S:
                    i32 = (sbyte)il[pos++];
                    break;
                // ShortInlineVar / unsigned byte
                case IlOpCode.Ldarg_S:
                case IlOpCode.Ldarga_S:
                case IlOpCode.Starg_S:
                case IlOpCode.Ldloc_S:
                case IlOpCode.Ldloca_S:
                case IlOpCode.Stloc_S:
                case IlOpCode.Unaligned:
                    i32 = il[pos++];
                    break;
                // InlineVar (uint16)
                case IlOpCode.Ldarg:
                case IlOpCode.Ldarga:
                case IlOpCode.Starg:
                case IlOpCode.Ldloc:
                case IlOpCode.Ldloca:
                case IlOpCode.Stloc:
                    i32 = BinaryPrimitives.ReadUInt16LittleEndian(il.Slice(pos, 2));
                    pos += 2;
                    break;
                // ShortInlineBrTarget
                case IlOpCode.Br_S:
                case IlOpCode.Brfalse_S:
                case IlOpCode.Brtrue_S:
                case IlOpCode.Beq_S:
                case IlOpCode.Bge_S:
                case IlOpCode.Bgt_S:
                case IlOpCode.Ble_S:
                case IlOpCode.Blt_S:
                case IlOpCode.Bne_Un_S:
                case IlOpCode.Bge_Un_S:
                case IlOpCode.Bgt_Un_S:
                case IlOpCode.Ble_Un_S:
                case IlOpCode.Blt_Un_S:
                case IlOpCode.Leave_S:
                {
                    sbyte delta = (sbyte)il[pos++];
                    target = pos + delta;
                    break;
                }
                // InlineBrTarget
                case IlOpCode.Br:
                case IlOpCode.Brfalse:
                case IlOpCode.Brtrue:
                case IlOpCode.Beq:
                case IlOpCode.Bge:
                case IlOpCode.Bgt:
                case IlOpCode.Ble:
                case IlOpCode.Blt:
                case IlOpCode.Bne_Un:
                case IlOpCode.Bge_Un:
                case IlOpCode.Bgt_Un:
                case IlOpCode.Ble_Un:
                case IlOpCode.Blt_Un:
                case IlOpCode.Leave:
                {
                    int delta = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                    pos += 4;
                    target = pos + delta;
                    break;
                }
                // InlineSwitch
                case IlOpCode.Switch:
                {
                    int count = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                    pos += 4;
                    int baseOff = pos + count * 4;
                    switchTargets = new int[count];
                    for (int i = 0; i < count; i++)
                    {
                        int delta = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                        pos += 4;
                        switchTargets[i] = baseOff + delta;
                    }
                    break;
                }
                // InlineTok / InlineMethod / InlineField / InlineType / InlineSig / InlineString
                case IlOpCode.Call:
                case IlOpCode.Callvirt:
                case IlOpCode.Calli:
                case IlOpCode.Jmp:
                case IlOpCode.Newobj:
                case IlOpCode.Ldstr:
                case IlOpCode.Ldfld:
                case IlOpCode.Ldflda:
                case IlOpCode.Stfld:
                case IlOpCode.Ldsfld:
                case IlOpCode.Ldsflda:
                case IlOpCode.Stsfld:
                case IlOpCode.Castclass:
                case IlOpCode.Isinst:
                case IlOpCode.Unbox:
                case IlOpCode.Unbox_Any:
                case IlOpCode.Box:
                case IlOpCode.Newarr:
                case IlOpCode.Ldelema:
                case IlOpCode.Ldelem:
                case IlOpCode.Stelem:
                case IlOpCode.Ldobj:
                case IlOpCode.Stobj:
                case IlOpCode.Cpobj:
                case IlOpCode.Initobj:
                case IlOpCode.Constrained:
                case IlOpCode.Sizeof:
                case IlOpCode.Ldtoken:
                case IlOpCode.Ldftn:
                case IlOpCode.Ldvirtftn:
                case IlOpCode.Mkrefany:
                case IlOpCode.Refanyval:
                    token = BinaryPrimitives.ReadInt32LittleEndian(il.Slice(pos, 4));
                    pos += 4;
                    break;
                default:
                    // InlineNone
                    break;
            }

            list.Add(new IlInstruction
            {
                Offset = start,
                NextOffset = pos,
                OpCode = op,
                Int32Operand = i32,
                Int64Operand = i64,
                FloatOperand = f32,
                DoubleOperand = f64,
                Token = token,
                BranchTarget = target,
                SwitchTargets = switchTargets
            });
        }
        return list;
    }
}

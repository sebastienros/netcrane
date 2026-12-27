// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

use serde::Deserialize;

#[derive(Debug, Clone, Deserialize)]
pub struct NcirModule {
    #[allow(dead_code)]
    pub pointer_size: u8,
    #[serde(default = "default_opt_level")]
    pub opt_level: String,
    #[serde(default)]
    pub extern_funcs: Vec<NcirExternFunc>,
    #[serde(default)]
    pub data_objects: Vec<NcirDataObject>,
    #[serde(default)]
    pub functions: Vec<NcirFunction>,
}

fn default_opt_level() -> String {
    "speed".to_string()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum NcirType {
    I8,
    I16,
    I32,
    I64,
    F32,
    F64,
    Ptr,
    V128,
}

#[derive(Debug, Clone, Deserialize)]
pub struct NcirExternFunc {
    pub name: String,
    #[serde(default)]
    pub params: Vec<NcirType>,
    #[serde(default)]
    pub returns: Vec<NcirType>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct NcirDataObject {
    pub name: String,
    #[serde(default)]
    pub writable: bool,
    #[serde(default)]
    pub imported: bool,
    #[serde(default = "default_align")]
    pub align: u64,
    #[serde(default)]
    pub bytes_b64: Option<String>,
    #[serde(skip)]
    pub bytes_raw: Option<Vec<u8>>,
    #[serde(default)]
    pub zero_size: u64,
    #[serde(default)]
    pub relocs: Vec<NcirDataReloc>,
}

fn default_align() -> u64 {
    8
}

#[derive(Debug, Clone, Deserialize)]
pub struct NcirDataReloc {
    pub offset: u32,
    pub kind: String, // "func" | "data"
    pub target: String,
    #[serde(default)]
    pub addend: i64,
}

#[derive(Debug, Clone, Deserialize)]
pub struct NcirFunction {
    pub name: String,
    #[serde(default)]
    pub exported: bool,
    #[serde(default)]
    pub params: Vec<NcirType>,
    #[serde(default)]
    pub returns: Vec<NcirType>,
    #[serde(default)]
    pub vars: Vec<NcirType>,
    #[serde(default)]
    pub stack_slots: Vec<NcirStackSlot>,
    pub blocks: Vec<NcirBlock>,
}

#[derive(Debug, Clone, Deserialize)]
pub struct NcirStackSlot {
    pub size: u32,
    #[serde(default = "default_slot_align")]
    pub align_shift: u8, // log2(align), e.g., 4 => 16-byte aligned
}

fn default_slot_align() -> u8 {
    4
}

#[derive(Debug, Clone, Deserialize)]
pub struct NcirBlock {
    pub insts: Vec<NcirInst>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(tag = "op", rename_all = "snake_case")]
pub enum NcirInst {
    // Constants
    Icon { dst: u32, ty: NcirType, val: i64 },
    F32Con { dst: u32, bits: u32 },
    F64Con { dst: u32, bits: u64 },

    // Variables, stack slots, and addresses
    UseVar { dst: u32, var: u32 },
    DefVar { var: u32, src: u32 },
    StackAddr { dst: u32, slot: u32, #[serde(default)] offset: i32 },
    GlobalAddr { dst: u32, name: String },
    FuncAddr { dst: u32, name: String },

    // Memory loads & stores (flags: bit 0 = readonly, bit 1 = notrap, bit 2 = can_move)
    Load { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    SLoad8 { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    ULoad8 { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    SLoad16 { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    ULoad16 { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    SLoad32 { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    ULoad32 { dst: u32, ty: NcirType, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    Store { val: u32, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    Store8 { val: u32, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    Store16 { val: u32, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    Store32 { val: u32, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },

    // Integer arithmetic & bitwise
    IAdd { dst: u32, a: u32, b: u32 },
    ISub { dst: u32, a: u32, b: u32 },
    IMul { dst: u32, a: u32, b: u32 },
    SDiv { dst: u32, a: u32, b: u32 },
    UDiv { dst: u32, a: u32, b: u32 },
    SRem { dst: u32, a: u32, b: u32 },
    URem { dst: u32, a: u32, b: u32 },
    INeg { dst: u32, a: u32 },
    Band { dst: u32, a: u32, b: u32 },
    Bor { dst: u32, a: u32, b: u32 },
    Bxor { dst: u32, a: u32, b: u32 },
    Bnot { dst: u32, a: u32 },
    Ishl { dst: u32, a: u32, b: u32 },
    SShr { dst: u32, a: u32, b: u32 },
    UShr { dst: u32, a: u32, b: u32 },
    Rotl { dst: u32, a: u32, b: u32 },
    Rotr { dst: u32, a: u32, b: u32 },
    Clz { dst: u32, a: u32 },
    Ctz { dst: u32, a: u32 },
    Popcnt { dst: u32, a: u32 },
    Bswap { dst: u32, a: u32 },

    // Overflow-checking integer arithmetic (produces result + i32 overflow flag 0/1)
    SAddOvf { dst: u32, ovf: u32, a: u32, b: u32 },
    UAddOvf { dst: u32, ovf: u32, a: u32, b: u32 },
    SSubOvf { dst: u32, ovf: u32, a: u32, b: u32 },
    USubOvf { dst: u32, ovf: u32, a: u32, b: u32 },
    SMulOvf { dst: u32, ovf: u32, a: u32, b: u32 },
    UMulOvf { dst: u32, ovf: u32, a: u32, b: u32 },

    // Floating-point arithmetic
    FAdd { dst: u32, a: u32, b: u32 },
    FSub { dst: u32, a: u32, b: u32 },
    FMul { dst: u32, a: u32, b: u32 },
    FDiv { dst: u32, a: u32, b: u32 },
    FNeg { dst: u32, a: u32 },
    FAbs { dst: u32, a: u32 },
    FSqrt { dst: u32, a: u32 },
    FMin { dst: u32, a: u32, b: u32 },
    FMax { dst: u32, a: u32, b: u32 },
    FCeil { dst: u32, a: u32 },
    FFloor { dst: u32, a: u32 },
    FTrunc { dst: u32, a: u32 },
    FNearest { dst: u32, a: u32 },
    FCopysign { dst: u32, a: u32, b: u32 },

    // Comparisons (dst is i32: 0 or 1)
    ICmp { dst: u32, cc: String, a: u32, b: u32 },
    FCmp { dst: u32, cc: String, a: u32, b: u32 },

    // Conversions
    SExtend { dst: u32, ty: NcirType, src: u32 },
    UExtend { dst: u32, ty: NcirType, src: u32 },
    IReduce { dst: u32, ty: NcirType, src: u32 },
    FConvertFromSInt { dst: u32, ty: NcirType, src: u32 },
    FConvertFromUInt { dst: u32, ty: NcirType, src: u32 },
    FConvertToSIntSat { dst: u32, ty: NcirType, src: u32 },
    FConvertToUIntSat { dst: u32, ty: NcirType, src: u32 },
    FPromote { dst: u32, src: u32 },
    FDemote { dst: u32, src: u32 },
    Bitcast { dst: u32, ty: NcirType, src: u32 },
    Select { dst: u32, cond: u32, then_val: u32, else_val: u32 },

    // Calls
    Call { #[serde(default)] dst: Option<u32>, func: String, #[serde(default)] args: Vec<u32> },
    CallIndirect {
        #[serde(default)]
        dst: Option<u32>,
        callee: u32,
        #[serde(default)]
        params: Vec<NcirType>,
        #[serde(default)]
        ret: Option<NcirType>,
        #[serde(default)]
        args: Vec<u32>,
    },

    // Bulk memory ops
    MemCopy { dst_addr: u32, src_addr: u32, len: u32 },
    MemSet { dst_addr: u32, val_byte: u32, len: u32 },

    // Hardware atomics & memory ordering (atomic_op: 0=add, 1=sub, 2=xchg, 3=and, 4=or, 5=xor)
    AtomicRmw { dst: u32, atomic_op: u8, ty: NcirType, addr: u32, val: u32 },
    AtomicCas { dst: u32, ty: NcirType, addr: u32, expected: u32, replacement: u32 },
    Fence,
    AtomicLoad { dst: u32, ty: NcirType, addr: u32 },
    AtomicStore { val: u32, ty: NcirType, addr: u32 },

    // 128-bit SIMD (lane: 0=i8x16, 1=i16x8, 2=i32x4, 3=i64x2, 4=f32x4, 5=f64x2)
    VLoad { dst: u32, lane: u8, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    VStore { val: u32, addr: u32, #[serde(default)] offset: i32, #[serde(default)] flags: u8 },
    VSplat { dst: u32, lane: u8, src: u32 },
    VAdd { dst: u32, lane: u8, a: u32, b: u32 },
    VSub { dst: u32, lane: u8, a: u32, b: u32 },
    VMul { dst: u32, lane: u8, a: u32, b: u32 },
    VDiv { dst: u32, lane: u8, a: u32, b: u32 },
    VNeg { dst: u32, lane: u8, a: u32 },
    VAbs { dst: u32, lane: u8, a: u32 },
    VSqrt { dst: u32, lane: u8, a: u32 },
    VBand { dst: u32, a: u32, b: u32 },
    VBor { dst: u32, a: u32, b: u32 },
    VBxor { dst: u32, a: u32, b: u32 },
    VBnot { dst: u32, a: u32 },
    VMin { dst: u32, lane: u8, signed: u8, a: u32, b: u32 },
    VMax { dst: u32, lane: u8, signed: u8, a: u32, b: u32 },
    VCmp { dst: u32, lane: u8, cc: u8, a: u32, b: u32 },
    VBitselect { dst: u32, cond: u32, a: u32, b: u32 },
    VExtractLane { dst: u32, lane: u8, vec: u32, idx: u8 },
    VInsertLane { dst: u32, lane: u8, vec: u32, val: u32, idx: u8 },
    VBitmask { dst: u32, lane: u8, vec: u32 },
    VAllTrue { dst: u32, lane: u8, vec: u32 },
    VAnyTrue { dst: u32, vec: u32 },
    VBitcast { dst: u32, lane: u8, src: u32 },

    // Terminators
    Jump { target: u32 },
    BrIf { cond: u32, then_block: u32, else_block: u32 },
    BrTable { index: u32, default_block: u32, targets: Vec<u32> },
    Return { #[serde(default)] val: Option<u32> },
    Trap { #[serde(default = "default_trap_code")] code: u8 },
}

fn default_trap_code() -> u8 {
    1
}

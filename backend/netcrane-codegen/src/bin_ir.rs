// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

use crate::ir::{
    NcirBlock, NcirDataObject, NcirDataReloc, NcirExternFunc, NcirFunction, NcirInst, NcirModule,
    NcirStackSlot, NcirType,
};

struct Cursor<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> Cursor<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self { data, pos: 0 }
    }

    #[inline]
    fn read_bytes(&mut self, n: usize) -> Result<&'a [u8], String> {
        let end = self.pos.checked_add(n).ok_or("binary NCIR overflow")?;
        if end > self.data.len() {
            return Err(format!(
                "unexpected EOF in binary NCIR at offset {} (needed {n} bytes)",
                self.pos
            ));
        }
        let slice = &self.data[self.pos..end];
        self.pos = end;
        Ok(slice)
    }

    #[inline]
    fn read_u8(&mut self) -> Result<u8, String> {
        Ok(self.read_bytes(1)?[0])
    }

    #[inline]
    fn read_u16(&mut self) -> Result<u16, String> {
        Ok(u16::from_le_bytes(self.read_bytes(2)?.try_into().unwrap()))
    }

    #[inline]
    fn read_u32(&mut self) -> Result<u32, String> {
        Ok(u32::from_le_bytes(self.read_bytes(4)?.try_into().unwrap()))
    }

    #[inline]
    fn read_i32(&mut self) -> Result<i32, String> {
        Ok(i32::from_le_bytes(self.read_bytes(4)?.try_into().unwrap()))
    }

    #[inline]
    fn read_u64(&mut self) -> Result<u64, String> {
        Ok(u64::from_le_bytes(self.read_bytes(8)?.try_into().unwrap()))
    }

    #[inline]
    fn read_i64(&mut self) -> Result<i64, String> {
        Ok(i64::from_le_bytes(self.read_bytes(8)?.try_into().unwrap()))
    }

    #[inline]
    fn read_type(&mut self) -> Result<NcirType, String> {
        match self.read_u8()? {
            0 => Ok(NcirType::I8),
            1 => Ok(NcirType::I16),
            2 => Ok(NcirType::I32),
            3 => Ok(NcirType::I64),
            4 => Ok(NcirType::F32),
            5 => Ok(NcirType::F64),
            6 => Ok(NcirType::Ptr),
            7 => Ok(NcirType::V128),
            other => Err(format!("invalid NcirType byte {other}")),
        }
    }

    fn read_types_u16(&mut self) -> Result<Vec<NcirType>, String> {
        let n = self.read_u16()? as usize;
        let mut out = Vec::with_capacity(n);
        for _ in 0..n {
            out.push(self.read_type()?);
        }
        Ok(out)
    }

    fn read_types_u32(&mut self) -> Result<Vec<NcirType>, String> {
        let n = self.read_u32()? as usize;
        let mut out = Vec::with_capacity(n);
        for _ in 0..n {
            out.push(self.read_type()?);
        }
        Ok(out)
    }

    fn read_u32s_u16(&mut self) -> Result<Vec<u32>, String> {
        let n = self.read_u16()? as usize;
        let mut out = Vec::with_capacity(n);
        for _ in 0..n {
            out.push(self.read_u32()?);
        }
        Ok(out)
    }
}

fn int_cc_str(code: u8) -> Result<String, String> {
    match code {
        0 => Ok("eq".into()),
        1 => Ok("ne".into()),
        2 => Ok("slt".into()),
        3 => Ok("sle".into()),
        4 => Ok("sgt".into()),
        5 => Ok("sge".into()),
        6 => Ok("ult".into()),
        7 => Ok("ule".into()),
        8 => Ok("ugt".into()),
        9 => Ok("uge".into()),
        other => Err(format!("invalid IntCC code {other}")),
    }
}

fn float_cc_str(code: u8) -> Result<String, String> {
    match code {
        0 => Ok("eq".into()),
        1 => Ok("ne".into()),
        2 => Ok("lt".into()),
        3 => Ok("le".into()),
        4 => Ok("gt".into()),
        5 => Ok("ge".into()),
        6 => Ok("ord".into()),
        7 => Ok("uno".into()),
        8 => Ok("ueq".into()),
        9 => Ok("one".into()),
        10 => Ok("ult".into()),
        11 => Ok("ule".into()),
        12 => Ok("ugt".into()),
        13 => Ok("uge".into()),
        other => Err(format!("invalid FloatCC code {other}")),
    }
}

#[inline]
fn lookup_str(strings: &[String], idx: u32) -> Result<String, String> {
    strings
        .get(idx as usize)
        .cloned()
        .ok_or_else(|| format!("string table index {idx} out of bounds"))
}

pub fn parse_binary(bytes: &[u8]) -> Result<NcirModule, String> {
    let mut c = Cursor::new(bytes);
    let magic = c.read_bytes(4)?;
    if magic != b"NCIR" {
        return Err("invalid NCIR binary magic".into());
    }
    let version = c.read_u8()?;
    if version != 1 && version != 2 {
        return Err(format!("unsupported NCIR binary version {version}"));
    }
    let has_mem_flags = version >= 2;
    let pointer_size = c.read_u8()?;
    let opt_level = match c.read_u8()? {
        0 => "none".to_string(),
        2 => "speed_and_size".to_string(),
        _ => "speed".to_string(),
    };

    // 1. String table
    let str_count = c.read_u32()? as usize;
    let mut strings = Vec::with_capacity(str_count);
    for _ in 0..str_count {
        let len = c.read_u32()? as usize;
        let raw = c.read_bytes(len)?;
        let s = std::str::from_utf8(raw)
            .map_err(|e| format!("invalid UTF-8 in NCIR string table: {e}"))?
            .to_owned();
        strings.push(s);
    }

    // 2. Extern funcs
    let ext_count = c.read_u32()? as usize;
    let mut extern_funcs = Vec::with_capacity(ext_count);
    for _ in 0..ext_count {
        let name = lookup_str(&strings, c.read_u32()?)?;
        let params = c.read_types_u16()?;
        let returns = c.read_types_u16()?;
        extern_funcs.push(NcirExternFunc { name, params, returns });
    }

    // 3. Data objects
    let data_count = c.read_u32()? as usize;
    let mut data_objects = Vec::with_capacity(data_count);
    for _ in 0..data_count {
        let name = lookup_str(&strings, c.read_u32()?)?;
        let flags = c.read_u8()?;
        let writable = (flags & 1) != 0;
        let has_bytes = (flags & 2) != 0;
        let imported = (flags & 4) != 0;
        let align = c.read_u64()?;
        let (bytes_raw, zero_size) = if has_bytes {
            let blen = c.read_u32()? as usize;
            let raw = c.read_bytes(blen)?.to_vec();
            (Some(raw), 0u64)
        } else {
            (None, c.read_u64()?)
        };
        let reloc_count = c.read_u32()? as usize;
        let mut relocs = Vec::with_capacity(reloc_count);
        for _ in 0..reloc_count {
            let offset = c.read_u32()?;
            let kind = match c.read_u8()? {
                0 => "func".to_string(),
                _ => "data".to_string(),
            };
            let target = lookup_str(&strings, c.read_u32()?)?;
            let addend = c.read_i64()?;
            relocs.push(NcirDataReloc { offset, kind, target, addend });
        }
        data_objects.push(NcirDataObject {
            name,
            writable,
            imported,
            align,
            bytes_b64: None,
            bytes_raw,
            zero_size,
            relocs,
        });
    }

    // 4. Functions
    let fn_count = c.read_u32()? as usize;
    let mut functions = Vec::with_capacity(fn_count);
    for _ in 0..fn_count {
        let name = lookup_str(&strings, c.read_u32()?)?;
        let exported = c.read_u8()? != 0;
        let params = c.read_types_u16()?;
        let returns = c.read_types_u16()?;
        let vars = c.read_types_u32()?;
        let slot_count = c.read_u32()? as usize;
        let mut stack_slots = Vec::with_capacity(slot_count);
        for _ in 0..slot_count {
            let size = c.read_u32()?;
            let align_shift = c.read_u8()?;
            stack_slots.push(NcirStackSlot { size, align_shift });
        }
        let blk_count = c.read_u32()? as usize;
        let mut blocks = Vec::with_capacity(blk_count);
        for _ in 0..blk_count {
            let inst_count = c.read_u32()? as usize;
            let mut insts = Vec::with_capacity(inst_count);
            for _ in 0..inst_count {
                let op = c.read_u8()?;
                let inst = match op {
                    0 => NcirInst::Icon { dst: c.read_u32()?, ty: c.read_type()?, val: c.read_i64()? },
                    1 => NcirInst::F32Con { dst: c.read_u32()?, bits: c.read_u32()? },
                    2 => NcirInst::F64Con { dst: c.read_u32()?, bits: c.read_u64()? },
                    3 => NcirInst::UseVar { dst: c.read_u32()?, var: c.read_u32()? },
                    4 => NcirInst::DefVar { var: c.read_u32()?, src: c.read_u32()? },
                    5 => NcirInst::StackAddr { dst: c.read_u32()?, slot: c.read_u32()?, offset: c.read_i32()? },
                    6 => NcirInst::GlobalAddr { dst: c.read_u32()?, name: lookup_str(&strings, c.read_u32()?)? },
                    7 => NcirInst::FuncAddr { dst: c.read_u32()?, name: lookup_str(&strings, c.read_u32()?)? },
                    8 => NcirInst::Load { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    9 => NcirInst::SLoad8 { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    10 => NcirInst::ULoad8 { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    11 => NcirInst::SLoad16 { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    12 => NcirInst::ULoad16 { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    13 => NcirInst::SLoad32 { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    14 => NcirInst::ULoad32 { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    15 => NcirInst::Store { val: c.read_u32()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    16 => NcirInst::Store8 { val: c.read_u32()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    17 => NcirInst::Store16 { val: c.read_u32()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    18 => NcirInst::Store32 { val: c.read_u32()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: if has_mem_flags { c.read_u8()? } else { 0 } },
                    19 => NcirInst::IAdd { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    20 => NcirInst::ISub { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    21 => NcirInst::IMul { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    22 => NcirInst::SDiv { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    23 => NcirInst::UDiv { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    24 => NcirInst::SRem { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    25 => NcirInst::URem { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    26 => NcirInst::INeg { dst: c.read_u32()?, a: c.read_u32()? },
                    27 => NcirInst::Band { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    28 => NcirInst::Bor { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    29 => NcirInst::Bxor { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    30 => NcirInst::Bnot { dst: c.read_u32()?, a: c.read_u32()? },
                    31 => NcirInst::Ishl { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    32 => NcirInst::SShr { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    33 => NcirInst::UShr { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    34 => NcirInst::Rotl { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    35 => NcirInst::Rotr { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    36 => NcirInst::Clz { dst: c.read_u32()?, a: c.read_u32()? },
                    37 => NcirInst::Ctz { dst: c.read_u32()?, a: c.read_u32()? },
                    38 => NcirInst::Popcnt { dst: c.read_u32()?, a: c.read_u32()? },
                    39 => NcirInst::Bswap { dst: c.read_u32()?, a: c.read_u32()? },
                    40 => NcirInst::SAddOvf { dst: c.read_u32()?, ovf: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    41 => NcirInst::UAddOvf { dst: c.read_u32()?, ovf: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    42 => NcirInst::SSubOvf { dst: c.read_u32()?, ovf: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    43 => NcirInst::USubOvf { dst: c.read_u32()?, ovf: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    44 => NcirInst::SMulOvf { dst: c.read_u32()?, ovf: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    45 => NcirInst::UMulOvf { dst: c.read_u32()?, ovf: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    46 => NcirInst::FAdd { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    47 => NcirInst::FSub { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    48 => NcirInst::FMul { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    49 => NcirInst::FDiv { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    50 => NcirInst::FNeg { dst: c.read_u32()?, a: c.read_u32()? },
                    51 => NcirInst::FAbs { dst: c.read_u32()?, a: c.read_u32()? },
                    52 => NcirInst::FSqrt { dst: c.read_u32()?, a: c.read_u32()? },
                    53 => NcirInst::FMin { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    54 => NcirInst::FMax { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    55 => NcirInst::FCeil { dst: c.read_u32()?, a: c.read_u32()? },
                    56 => NcirInst::FFloor { dst: c.read_u32()?, a: c.read_u32()? },
                    57 => NcirInst::FTrunc { dst: c.read_u32()?, a: c.read_u32()? },
                    58 => NcirInst::FNearest { dst: c.read_u32()?, a: c.read_u32()? },
                    59 => NcirInst::FCopysign { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    60 => NcirInst::ICmp { dst: c.read_u32()?, cc: int_cc_str(c.read_u8()?)?, a: c.read_u32()?, b: c.read_u32()? },
                    61 => NcirInst::FCmp { dst: c.read_u32()?, cc: float_cc_str(c.read_u8()?)?, a: c.read_u32()?, b: c.read_u32()? },
                    62 => NcirInst::SExtend { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    63 => NcirInst::UExtend { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    64 => NcirInst::IReduce { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    65 => NcirInst::FConvertFromSInt { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    66 => NcirInst::FConvertFromUInt { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    67 => NcirInst::FConvertToSIntSat { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    68 => NcirInst::FConvertToUIntSat { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    69 => NcirInst::FPromote { dst: c.read_u32()?, src: c.read_u32()? },
                    70 => NcirInst::FDemote { dst: c.read_u32()?, src: c.read_u32()? },
                    71 => NcirInst::Bitcast { dst: c.read_u32()?, ty: c.read_type()?, src: c.read_u32()? },
                    72 => NcirInst::Select { dst: c.read_u32()?, cond: c.read_u32()?, then_val: c.read_u32()?, else_val: c.read_u32()? },
                    73 => {
                        let has_dst = c.read_u8()? != 0;
                        let dst = if has_dst { Some(c.read_u32()?) } else { None };
                        let func = lookup_str(&strings, c.read_u32()?)?;
                        let args = c.read_u32s_u16()?;
                        NcirInst::Call { dst, func, args }
                    }
                    74 => {
                        let has_dst = c.read_u8()? != 0;
                        let (dst, ret) = if has_dst {
                            (Some(c.read_u32()?), Some(c.read_type()?))
                        } else {
                            (None, None)
                        };
                        let callee = c.read_u32()?;
                        let params = c.read_types_u16()?;
                        let args = c.read_u32s_u16()?;
                        NcirInst::CallIndirect { dst, callee, params, ret, args }
                    }
                    75 => NcirInst::MemCopy { dst_addr: c.read_u32()?, src_addr: c.read_u32()?, len: c.read_u32()? },
                    76 => NcirInst::MemSet { dst_addr: c.read_u32()?, val_byte: c.read_u32()?, len: c.read_u32()? },
                    77 => NcirInst::Jump { target: c.read_u32()? },
                    78 => NcirInst::BrIf { cond: c.read_u32()?, then_block: c.read_u32()?, else_block: c.read_u32()? },
                    79 => {
                        let index = c.read_u32()?;
                        let default_block = c.read_u32()?;
                        let tc = c.read_u32()? as usize;
                        let mut targets = Vec::with_capacity(tc);
                        for _ in 0..tc {
                            targets.push(c.read_u32()?);
                        }
                        NcirInst::BrTable { index, default_block, targets }
                    }
                    80 => {
                        let has_val = c.read_u8()? != 0;
                        let val = if has_val { Some(c.read_u32()?) } else { None };
                        NcirInst::Return { val }
                    }
                    81 => NcirInst::Trap { code: c.read_u8()? },
                    82 => NcirInst::AtomicRmw { dst: c.read_u32()?, atomic_op: c.read_u8()?, ty: c.read_type()?, addr: c.read_u32()?, val: c.read_u32()? },
                    83 => NcirInst::AtomicCas { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()?, expected: c.read_u32()?, replacement: c.read_u32()? },
                    84 => NcirInst::Fence,
                    85 => NcirInst::AtomicLoad { dst: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()? },
                    86 => NcirInst::AtomicStore { val: c.read_u32()?, ty: c.read_type()?, addr: c.read_u32()? },
                    87 => NcirInst::VLoad { dst: c.read_u32()?, lane: c.read_u8()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: c.read_u8()? },
                    88 => NcirInst::VStore { val: c.read_u32()?, addr: c.read_u32()?, offset: c.read_i32()?, flags: c.read_u8()? },
                    89 => NcirInst::VSplat { dst: c.read_u32()?, lane: c.read_u8()?, src: c.read_u32()? },
                    90 => NcirInst::VAdd { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    91 => NcirInst::VSub { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    92 => NcirInst::VMul { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    93 => NcirInst::VDiv { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    94 => NcirInst::VNeg { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()? },
                    95 => NcirInst::VAbs { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()? },
                    96 => NcirInst::VSqrt { dst: c.read_u32()?, lane: c.read_u8()?, a: c.read_u32()? },
                    97 => NcirInst::VBand { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    98 => NcirInst::VBor { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    99 => NcirInst::VBxor { dst: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    100 => NcirInst::VBnot { dst: c.read_u32()?, a: c.read_u32()? },
                    101 => NcirInst::VMin { dst: c.read_u32()?, lane: c.read_u8()?, signed: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    102 => NcirInst::VMax { dst: c.read_u32()?, lane: c.read_u8()?, signed: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    103 => NcirInst::VCmp { dst: c.read_u32()?, lane: c.read_u8()?, cc: c.read_u8()?, a: c.read_u32()?, b: c.read_u32()? },
                    104 => NcirInst::VBitselect { dst: c.read_u32()?, cond: c.read_u32()?, a: c.read_u32()?, b: c.read_u32()? },
                    105 => NcirInst::VExtractLane { dst: c.read_u32()?, lane: c.read_u8()?, vec: c.read_u32()?, idx: c.read_u8()? },
                    106 => NcirInst::VInsertLane { dst: c.read_u32()?, lane: c.read_u8()?, vec: c.read_u32()?, val: c.read_u32()?, idx: c.read_u8()? },
                    107 => NcirInst::VBitmask { dst: c.read_u32()?, lane: c.read_u8()?, vec: c.read_u32()? },
                    108 => NcirInst::VAllTrue { dst: c.read_u32()?, lane: c.read_u8()?, vec: c.read_u32()? },
                    109 => NcirInst::VAnyTrue { dst: c.read_u32()?, vec: c.read_u32()? },
                    110 => NcirInst::VBitcast { dst: c.read_u32()?, lane: c.read_u8()?, src: c.read_u32()? },
                    other => return Err(format!("invalid NCIR binary opcode {other}")),
                };
                insts.push(inst);
            }
            blocks.push(NcirBlock { insts });
        }
        functions.push(NcirFunction {
            name,
            exported,
            params,
            returns,
            vars,
            stack_slots,
            blocks,
        });
    }

    Ok(NcirModule {
        pointer_size,
        opt_level,
        extern_funcs,
        data_objects,
        functions,
    })
}

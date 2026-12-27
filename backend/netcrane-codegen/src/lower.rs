// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

use std::collections::HashMap;
use std::fmt::Write as _;

use base64::Engine as _;
use cranelift_codegen::control::ControlPlane;
use cranelift_codegen::ir::condcodes::{FloatCC, IntCC};
use cranelift_codegen::ir::{
    self, types, AbiParam, AtomicRmwOp, Block, BlockCall, InstBuilder, JumpTableData, MemFlagsData,
    Signature, StackSlot, StackSlotData, StackSlotKind, TrapCode, Type, Value,
};
use cranelift_codegen::isa::TargetFrontendConfig;
use cranelift_codegen::settings::{self, Configurable};
use cranelift_codegen::Context;
use cranelift_frontend::{FunctionBuilder, FunctionBuilderContext, Variable};
use cranelift_module::{
    DataDescription, DataId, FuncId, Linkage, Module, ModuleDeclarations, ModuleReloc,
};
use cranelift_object::{ObjectBuilder, ObjectModule};
use rayon::prelude::*;

use crate::ir::{NcirFunction, NcirInst, NcirModule, NcirType};

pub struct CompileOutput {
    pub object_bytes: Vec<u8>,
    pub clif_text: Option<String>,
}

fn to_clif_type(ty: NcirType, ptr_ty: Type) -> Type {
    match ty {
        NcirType::I8 => types::I8,
        NcirType::I16 => types::I16,
        NcirType::I32 => types::I32,
        NcirType::I64 => types::I64,
        NcirType::F32 => types::F32,
        NcirType::F64 => types::F64,
        NcirType::Ptr => ptr_ty,
        NcirType::V128 => types::I8X16,
    }
}

fn lane_to_clif_vec(lane: u8) -> Result<Type, String> {
    match lane {
        0 => Ok(types::I8X16),
        1 => Ok(types::I16X8),
        2 => Ok(types::I32X4),
        3 => Ok(types::I64X2),
        4 => Ok(types::F32X4),
        5 => Ok(types::F64X2),
        other => Err(format!("invalid v128 lane type {other}")),
    }
}

fn ensure_vec_type(builder: &mut FunctionBuilder<'_>, val: Value, target: Type) -> Value {
    let cur = builder.func.dfg.value_type(val);
    if cur == target {
        val
    } else {
        builder
            .ins()
            .bitcast(target, MemFlagsData::new().with_endianness(ir::Endianness::Little), val)
    }
}

#[inline]
fn decode_mem_flags(flags: u8) -> MemFlagsData {
    let mut mf = MemFlagsData::new();
    if (flags & 1) != 0 {
        mf.set_readonly(true);
    }
    if (flags & 2) != 0 {
        mf.set_notrap();
    }
    if (flags & 4) != 0 {
        mf.set_can_move(true);
    }
    mf
}

fn parse_int_cc(cc: &str) -> Result<IntCC, String> {
    match cc {
        "eq" => Ok(IntCC::Equal),
        "ne" => Ok(IntCC::NotEqual),
        "slt" => Ok(IntCC::SignedLessThan),
        "sle" => Ok(IntCC::SignedLessThanOrEqual),
        "sgt" => Ok(IntCC::SignedGreaterThan),
        "sge" => Ok(IntCC::SignedGreaterThanOrEqual),
        "ult" => Ok(IntCC::UnsignedLessThan),
        "ule" => Ok(IntCC::UnsignedLessThanOrEqual),
        "ugt" => Ok(IntCC::UnsignedGreaterThan),
        "uge" => Ok(IntCC::UnsignedGreaterThanOrEqual),
        other => Err(format!("Unknown IntCC: {other}")),
    }
}

fn parse_float_cc(cc: &str) -> Result<FloatCC, String> {
    match cc {
        "eq" => Ok(FloatCC::Equal),
        "ne" => Ok(FloatCC::NotEqual),
        "lt" => Ok(FloatCC::LessThan),
        "le" => Ok(FloatCC::LessThanOrEqual),
        "gt" => Ok(FloatCC::GreaterThan),
        "ge" => Ok(FloatCC::GreaterThanOrEqual),
        "ord" => Ok(FloatCC::Ordered),
        "uno" => Ok(FloatCC::Unordered),
        "ueq" => Ok(FloatCC::UnorderedOrEqual),
        "one" => Ok(FloatCC::OrderedNotEqual),
        "ult" => Ok(FloatCC::UnorderedOrLessThan),
        "ule" => Ok(FloatCC::UnorderedOrLessThanOrEqual),
        "ugt" => Ok(FloatCC::UnorderedOrGreaterThan),
        "uge" => Ok(FloatCC::UnorderedOrGreaterThanOrEqual),
        other => Err(format!("Unknown FloatCC: {other}")),
    }
}

fn declare_func_in_func_ro(
    decls: &ModuleDeclarations,
    func_id: FuncId,
    func: &mut ir::Function,
    allow_colocated: bool,
) -> ir::FuncRef {
    let decl = decls.get_function_decl(func_id);
    let signature = func.import_signature(decl.signature.clone());
    let user_name_ref = func.declare_imported_user_function(ir::UserExternalName {
        namespace: 0,
        index: func_id.as_u32(),
    });
    let colocated = allow_colocated && decl.linkage.is_final();
    func.import_function(ir::ExtFuncData {
        name: ir::ExternalName::user(user_name_ref),
        signature,
        colocated,
        patchable: false,
    })
}

fn declare_data_in_func_ro(
    decls: &ModuleDeclarations,
    data_id: DataId,
    func: &mut ir::Function,
    allow_colocated: bool,
) -> ir::GlobalValue {
    let decl = decls.get_data_decl(data_id);
    let colocated = allow_colocated && decl.linkage.is_final();
    let user_name_ref = func.declare_imported_user_function(ir::UserExternalName {
        namespace: 1,
        index: data_id.as_u32(),
    });
    func.create_global_value(ir::GlobalValueData::Symbol {
        name: ir::ExternalName::user(user_name_ref),
        offset: ir::immediates::Imm64::new(0),
        colocated,
        tls: decl.tls,
    })
}

struct CompiledFunc {
    fid: FuncId,
    name: String,
    alignment: u64,
    bytes: Vec<u8>,
    relocs: Vec<ModuleReloc>,
    clif: Option<String>,
}

pub fn compile_module(
    mut ncir: NcirModule,
    opt_override: Option<&str>,
    emit_clif: bool,
    target_triple: Option<&str>,
) -> Result<CompileOutput, String> {
    let isa_builder = match target_triple {
        Some(triple) => cranelift_codegen::isa::lookup_by_name(triple)
            .map_err(|e| format!("Unsupported target triple '{triple}': {e}"))?,
        None => cranelift_native::builder()
            .map_err(|e| format!("Host machine is not supported by Cranelift: {e}"))?,
    };
    let is_windows = matches!(
        isa_builder.triple().operating_system,
        target_lexicon::OperatingSystem::Windows
    );
    let is_windows_arm64 = is_windows
        && matches!(
            isa_builder.triple().architecture,
            target_lexicon::Architecture::Aarch64(_)
        );
    let allow_colocated = !is_windows_arm64;

    let mut flag_builder = settings::builder();
    let opt = opt_override.unwrap_or(&ncir.opt_level);
    let clif_opt = match opt {
        "none" | "O0" | "0" => "none",
        "speed_and_size" | "Oz" | "Os" => "speed_and_size",
        _ => "speed",
    };
    flag_builder
        .set("opt_level", clif_opt)
        .map_err(|e| format!("Failed to set opt_level: {e}"))?;
    // Windows COFF lacks GOT / AArch64 ADRP relocations in cranelift-object; use non-PIC on Windows
    // and far Abs8 relocations on Windows ARM64 (IMAGE_REL_AMD64_ADDR64 / IMAGE_REL_ARM64_ADDR64).
    flag_builder
        .set("is_pic", if is_windows { "false" } else { "true" })
        .map_err(|e| format!("Failed to set is_pic: {e}"))?;
    if is_windows_arm64 {
        flag_builder
            .set("use_colocated_libcalls", "false")
            .map_err(|e| format!("Failed to set use_colocated_libcalls: {e}"))?;
    }
    flag_builder
        .set("preserve_frame_pointers", "true")
        .map_err(|e| format!("Failed to set preserve_frame_pointers: {e}"))?;

    let isa = isa_builder
        .finish(settings::Flags::new(flag_builder))
        .map_err(|e| format!("Failed to finish ISA: {e}"))?;

    let ptr_ty = isa.pointer_type();
    let default_cc = isa.default_call_conv();
    let frontend_config = isa.frontend_config();

    let mut obj_builder = ObjectBuilder::new(
        isa.clone(),
        "netcrane_module",
        cranelift_module::default_libcall_names(),
    )
    .map_err(|e| format!("Failed to create ObjectBuilder: {e}"))?;
    obj_builder
        .per_function_section(true)
        .per_data_object_section(true);
    let mut module = ObjectModule::new(obj_builder);

    // 1. Declare all extern functions
    let mut func_ids: HashMap<String, FuncId> = HashMap::with_capacity(ncir.extern_funcs.len() + ncir.functions.len());
    for ext in &ncir.extern_funcs {
        let mut sig = Signature::new(default_cc);
        for &p in &ext.params {
            sig.params.push(AbiParam::new(to_clif_type(p, ptr_ty)));
        }
        for &r in &ext.returns {
            sig.returns.push(AbiParam::new(to_clif_type(r, ptr_ty)));
        }
        let id = module
            .declare_function(&ext.name, Linkage::Import, &sig)
            .map_err(|e| format!("Failed to declare extern func '{}': {e}", ext.name))?;
        func_ids.insert(ext.name.clone(), id);
    }
    // Extern declarations are no longer needed once registered in the module
    ncir.extern_funcs = Vec::new();

    // 2. Declare all defined functions
    for f in &ncir.functions {
        let mut sig = Signature::new(default_cc);
        for &p in &f.params {
            sig.params.push(AbiParam::new(to_clif_type(p, ptr_ty)));
        }
        for &r in &f.returns {
            sig.returns.push(AbiParam::new(to_clif_type(r, ptr_ty)));
        }
        let linkage = if f.exported {
            Linkage::Export
        } else {
            Linkage::Local
        };
        let id = module
            .declare_function(&f.name, linkage, &sig)
            .map_err(|e| format!("Failed to declare func '{}': {e}", f.name))?;
        func_ids.insert(f.name.clone(), id);
    }

    // 3. Declare all data objects first so cross-references & relocations resolve cleanly
    let mut data_ids: HashMap<String, DataId> = HashMap::with_capacity(ncir.data_objects.len());
    for d in &ncir.data_objects {
        let linkage = if d.imported {
            Linkage::Import
        } else {
            Linkage::Local
        };
        let id = module
            .declare_data(&d.name, linkage, d.writable, false)
            .map_err(|e| format!("Failed to declare data '{}': {e}", d.name))?;
        data_ids.insert(d.name.clone(), id);
    }

    // 4. Define data objects with contents and relocations
    let mut data_desc = DataDescription::new();
    for d in std::mem::take(&mut ncir.data_objects) {
        if d.imported {
            continue;
        }
        data_desc.clear();
        data_desc.set_align(d.align.max(1));
        if let Some(raw) = d.bytes_raw {
            data_desc.define(raw.into_boxed_slice());
        } else if let Some(ref b64) = d.bytes_b64 {
            let bytes = base64::engine::general_purpose::STANDARD
                .decode(b64)
                .map_err(|e| format!("Invalid base64 in data '{}': {e}", d.name))?;
            data_desc.define(bytes.into_boxed_slice());
        } else {
            data_desc.define_zeroinit(d.zero_size as usize);
        }
        for reloc in &d.relocs {
            match reloc.kind.as_str() {
                "func" => {
                    let &fid = func_ids.get(&reloc.target).ok_or_else(|| {
                        format!(
                            "Data '{}' reloc targets unknown func '{}'",
                            d.name, reloc.target
                        )
                    })?;
                    let fref = module.declare_func_in_data(fid, &mut data_desc);
                    data_desc.write_function_addr(reloc.offset, fref);
                }
                "data" => {
                    let &did = data_ids.get(&reloc.target).ok_or_else(|| {
                        format!(
                            "Data '{}' reloc targets unknown data '{}'",
                            d.name, reloc.target
                        )
                    })?;
                    let gv = module.declare_data_in_data(did, &mut data_desc);
                    data_desc.write_data_addr(reloc.offset, gv, reloc.addend);
                }
                other => {
                    return Err(format!("Unknown reloc kind '{other}' in data '{}'", d.name));
                }
            }
        }
        let did = data_ids[&d.name];
        module
            .define_data(did, &data_desc)
            .map_err(|e| format!("Failed to define data '{}': {e}", d.name))?;
    }

    // 5. Lower and compile functions in bounded chunks across CPU cores via rayon so peak RAM stays low
    let mut clif_out = if emit_clif {
        Some(String::with_capacity(64 * 1024))
    } else {
        None
    };

    const CHUNK_SIZE: usize = 8192;
    let mut remaining = std::mem::take(&mut ncir.functions);
    remaining.reverse();
    while !remaining.is_empty() {
        let split_idx = remaining.len().saturating_sub(CHUNK_SIZE);
        let mut chunk = remaining.split_off(split_idx);
        chunk.reverse();

        let compiled_chunk: Vec<CompiledFunc> = {
            let decls = module.declarations();
            let func_ids_ref = &func_ids;
            let data_ids_ref = &data_ids;
            let isa_ref = &*isa;

            chunk
                .par_iter()
                .map_init(
                    || (Context::new(), FunctionBuilderContext::new(), ControlPlane::default()),
                    |(ctx, fb_ctx, ctrl_plane), f| -> Result<CompiledFunc, String> {
                        ctx.clear();
                        ctx.func.signature = Signature::new(default_cc);
                        let fid = func_ids_ref[&f.name];
                        for &p in &f.params {
                            ctx.func
                                .signature
                                .params
                                .push(AbiParam::new(to_clif_type(p, ptr_ty)));
                        }
                        for &r in &f.returns {
                            ctx.func
                                .signature
                                .returns
                                .push(AbiParam::new(to_clif_type(r, ptr_ty)));
                        }

                        lower_function(
                            f,
                            decls,
                            frontend_config,
                            ctx,
                            fb_ctx,
                            func_ids_ref,
                            data_ids_ref,
                            ptr_ty,
                            default_cc,
                            allow_colocated,
                        )?;

                        let clif = if emit_clif {
                            let mut s = String::new();
                            let _ = writeln!(s, "; function {}", f.name);
                            let _ = writeln!(s, "{}", ctx.func.display());
                            Some(s)
                        } else {
                            None
                        };

                        ctx.compile(isa_ref, ctrl_plane)
                            .map_err(|e| format!("Cranelift compilation failed for '{}': {e:?}", f.name))?;
                        let compiled = ctx.compiled_code().unwrap();
                        let alignment = compiled.buffer.min_alignment as u64;
                        let buffer = &compiled.buffer;
                        let relocs = buffer
                            .relocs()
                            .iter()
                            .map(|reloc| ModuleReloc::from_mach_reloc(reloc, &ctx.func, fid))
                            .collect::<Vec<_>>();
                        let bytes = buffer.data().to_vec();

                        Ok(CompiledFunc {
                            fid,
                            name: f.name.clone(),
                            alignment,
                            bytes,
                            relocs,
                            clif,
                        })
                    },
                )
                .collect::<Result<Vec<_>, String>>()?
        };
        drop(chunk);

        for cf in compiled_chunk {
            if let (Some(buf), Some(txt)) = (clif_out.as_mut(), cf.clif) {
                buf.push_str(&txt);
            }
            module
                .define_function_bytes(cf.fid, cf.alignment, &cf.bytes, &cf.relocs)
                .map_err(|e| format!("Failed to emit object bytes for '{}': {e:?}", cf.name))?;
        }
    }
    drop(remaining);
    drop(func_ids);
    drop(data_ids);

    let product = module.finish();
    let object_bytes = product
        .emit()
        .map_err(|e| format!("Failed to emit object file: {e}"))?;

    Ok(CompileOutput {
        object_bytes,
        clif_text: clif_out,
    })
}

#[allow(clippy::too_many_arguments)]
fn lower_function(
    f: &NcirFunction,
    decls: &ModuleDeclarations,
    frontend_config: TargetFrontendConfig,
    ctx: &mut Context,
    fb_ctx: &mut FunctionBuilderContext,
    func_ids: &HashMap<String, FuncId>,
    data_ids: &HashMap<String, DataId>,
    ptr_ty: Type,
    default_cc: cranelift_codegen::isa::CallConv,
    allow_colocated: bool,
) -> Result<(), String> {
    let mut builder = FunctionBuilder::new(&mut ctx.func, fb_ctx);

    // Create all blocks upfront
    let mut blocks: Vec<Block> = Vec::with_capacity(f.blocks.len());
    for _ in 0..f.blocks.len() {
        blocks.push(builder.create_block());
    }
    if blocks.is_empty() {
        return Err(format!("Function '{}' has no blocks", f.name));
    }

    // Declare Cranelift variables (SSA constructed automatically by FunctionBuilder!)
    let mut vars: Vec<Variable> = Vec::with_capacity(f.vars.len());
    for &vty in &f.vars {
        vars.push(builder.declare_var(to_clif_type(vty, ptr_ty)));
    }

    // Declare native stack slots
    let mut slots: Vec<StackSlot> = Vec::with_capacity(f.stack_slots.len());
    for s in &f.stack_slots {
        let ss = builder.create_sized_stack_slot(StackSlotData::new(
            StackSlotKind::ExplicitSlot,
            s.size,
            s.align_shift,
        ));
        slots.push(ss);
    }

    // Bind function parameters into entry block + initial variables 0..params.len()
    builder.append_block_params_for_function_params(blocks[0]);
    builder.switch_to_block(blocks[0]);
    let entry_params: Vec<Value> = builder.block_params(blocks[0]).to_vec();
    for (i, &val) in entry_params.iter().enumerate() {
        if i < vars.len() {
            builder.def_var(vars[i], val);
        }
    }

    // Cache func_refs and global_values per function
    let mut local_func_refs: HashMap<String, cranelift_codegen::ir::FuncRef> = HashMap::new();
    let mut local_data_gvs: HashMap<String, cranelift_codegen::ir::GlobalValue> = HashMap::new();

    // SSA value table (indexed by dst id)
    let mut vals: HashMap<u32, Value> = HashMap::new();
    let mem_flags = MemFlagsData::new();

    for (bi, blk) in f.blocks.iter().enumerate() {
        if bi > 0 {
            builder.switch_to_block(blocks[bi]);
        }

        let mut terminated = false;
        for inst in &blk.insts {
            if terminated {
                break;
            }
            match inst {
                NcirInst::Icon { dst, ty, val } => {
                    let t = to_clif_type(*ty, ptr_ty);
                    let v = match t {
                        types::I8 => builder.ins().iconst(t, (*val as u8) as i64),
                        types::I16 => builder.ins().iconst(t, (*val as u16) as i64),
                        types::I32 => builder.ins().iconst(t, (*val as u32) as i64),
                        types::I64 => builder.ins().iconst(t, *val),
                        _ => {
                            return Err(format!(
                                "Fn '{}': Icon with non-integer type {t:?} (val={val})",
                                f.name
                            ));
                        }
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::F32Con { dst, bits } => {
                    let v = builder.ins().f32const(f32::from_bits(*bits));
                    vals.insert(*dst, v);
                }
                NcirInst::F64Con { dst, bits } => {
                    let v = builder.ins().f64const(f64::from_bits(*bits));
                    vals.insert(*dst, v);
                }
                NcirInst::UseVar { dst, var } => {
                    let vr = *vars
                        .get(*var as usize)
                        .ok_or_else(|| format!("Fn '{}': invalid var {var}", f.name))?;
                    let v = builder.use_var(vr);
                    vals.insert(*dst, v);
                }
                NcirInst::DefVar { var, src } => {
                    let vr = *vars
                        .get(*var as usize)
                        .ok_or_else(|| format!("Fn '{}': invalid var {var}", f.name))?;
                    let raw = get_val(&vals, *src, &f.name)?;
                    let dst_ty = to_clif_type(f.vars[*var as usize], ptr_ty);
                    let v = coerce_to(&mut builder, raw, dst_ty);
                    builder.def_var(vr, v);
                }
                NcirInst::StackAddr { dst, slot, offset } => {
                    let ss = *slots
                        .get(*slot as usize)
                        .ok_or_else(|| format!("Fn '{}': invalid stack slot {slot}", f.name))?;
                    let v = builder.ins().stack_addr(ptr_ty, ss, *offset);
                    vals.insert(*dst, v);
                }
                NcirInst::GlobalAddr { dst, name } => {
                    let gv = if let Some(&existing) = local_data_gvs.get(name) {
                        existing
                    } else {
                        let &did = data_ids.get(name).ok_or_else(|| {
                            format!("Fn '{}': unknown data symbol '{name}'", f.name)
                        })?;
                        let gv = declare_data_in_func_ro(decls, did, builder.func, allow_colocated);
                        local_data_gvs.insert(name.clone(), gv);
                        gv
                    };
                    let v = builder.ins().symbol_value(ptr_ty, gv);
                    vals.insert(*dst, v);
                }
                NcirInst::FuncAddr { dst, name } => {
                    let fref = if let Some(&existing) = local_func_refs.get(name) {
                        existing
                    } else {
                        let &fid = func_ids.get(name).ok_or_else(|| {
                            format!("Fn '{}': unknown func symbol '{name}'", f.name)
                        })?;
                        let fr = declare_func_in_func_ro(decls, fid, builder.func, allow_colocated);
                        local_func_refs.insert(name.clone(), fr);
                        fr
                    };
                    let v = builder.ins().func_addr(ptr_ty, fref);
                    vals.insert(*dst, v);
                }

                // Memory ops (flags: bit 0 = readonly, bit 1 = notrap, bit 2 = can_move)
                NcirInst::Load { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let v = builder.ins().load(to_clif_type(*ty, ptr_ty), mf, a, *offset);
                    vals.insert(*dst, v);
                }
                NcirInst::SLoad8 { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let t = to_clif_type(*ty, ptr_ty);
                    let v = if t == types::I8 {
                        builder.ins().load(types::I8, mf, a, *offset)
                    } else {
                        builder.ins().sload8(t, mf, a, *offset)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::ULoad8 { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let t = to_clif_type(*ty, ptr_ty);
                    let v = if t == types::I8 {
                        builder.ins().load(types::I8, mf, a, *offset)
                    } else {
                        builder.ins().uload8(t, mf, a, *offset)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::SLoad16 { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let t = to_clif_type(*ty, ptr_ty);
                    let v = if t == types::I16 {
                        builder.ins().load(types::I16, mf, a, *offset)
                    } else {
                        builder.ins().sload16(t, mf, a, *offset)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::ULoad16 { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let t = to_clif_type(*ty, ptr_ty);
                    let v = if t == types::I16 {
                        builder.ins().load(types::I16, mf, a, *offset)
                    } else {
                        builder.ins().uload16(t, mf, a, *offset)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::SLoad32 { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let target_ty = to_clif_type(*ty, ptr_ty);
                    let v = if target_ty == types::I32 {
                        builder.ins().load(types::I32, mf, a, *offset)
                    } else {
                        builder.ins().sload32(mf, a, *offset)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::ULoad32 { dst, ty, addr, offset, flags } => {
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let target_ty = to_clif_type(*ty, ptr_ty);
                    let v = if target_ty == types::I32 {
                        builder.ins().load(types::I32, mf, a, *offset)
                    } else {
                        builder.ins().uload32(mf, a, *offset)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::Store { val, addr, offset, flags } => {
                    let v = get_val(&vals, *val, &f.name)?;
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    builder.ins().store(mf, v, a, *offset);
                }
                NcirInst::Store8 { val, addr, offset, flags } => {
                    let v = get_val(&vals, *val, &f.name)?;
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    if builder.func.dfg.value_type(v) == types::I8 {
                        builder.ins().store(mf, v, a, *offset);
                    } else {
                        builder.ins().istore8(mf, v, a, *offset);
                    }
                }
                NcirInst::Store16 { val, addr, offset, flags } => {
                    let v = get_val(&vals, *val, &f.name)?;
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    if builder.func.dfg.value_type(v) == types::I16 {
                        builder.ins().store(mf, v, a, *offset);
                    } else {
                        builder.ins().istore16(mf, v, a, *offset);
                    }
                }
                NcirInst::Store32 { val, addr, offset, flags } => {
                    let v = get_val(&vals, *val, &f.name)?;
                    let a = get_val(&vals, *addr, &f.name)?;
                    let mf = decode_mem_flags(*flags);
                    let vt = builder.func.dfg.value_type(v);
                    if vt == types::I32 {
                        builder.ins().store(mf, v, a, *offset);
                    } else if vt == types::I64 {
                        builder.ins().istore32(mf, v, a, *offset);
                    } else {
                        let w = builder.ins().uextend(types::I32, v);
                        builder.ins().store(mf, w, a, *offset);
                    }
                }

                // Integer arithmetic & bitwise
                NcirInst::IAdd { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    vals.insert(*dst, builder.ins().iadd(va, vb));
                }
                NcirInst::ISub { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    vals.insert(*dst, builder.ins().isub(va, vb));
                }
                NcirInst::IMul { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    vals.insert(*dst, builder.ins().imul(va, vb));
                }
                NcirInst::SDiv { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    vals.insert(*dst, builder.ins().sdiv(va, vb));
                }
                NcirInst::UDiv { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    vals.insert(*dst, builder.ins().udiv(va, vb));
                }
                NcirInst::SRem { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    vals.insert(*dst, builder.ins().srem(va, vb));
                }
                NcirInst::URem { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    vals.insert(*dst, builder.ins().urem(va, vb));
                }
                NcirInst::INeg { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().ineg(va));
                }
                NcirInst::Band { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    vals.insert(*dst, builder.ins().band(va, vb));
                }
                NcirInst::Bor { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    vals.insert(*dst, builder.ins().bor(va, vb));
                }
                NcirInst::Bxor { dst, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    vals.insert(*dst, builder.ins().bxor(va, vb));
                }
                NcirInst::Bnot { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().bnot(va));
                }
                NcirInst::Ishl { dst, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().ishl(va, vb));
                }
                NcirInst::SShr { dst, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().sshr(va, vb));
                }
                NcirInst::UShr { dst, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().ushr(va, vb));
                }
                NcirInst::Rotl { dst, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().rotl(va, vb));
                }
                NcirInst::Rotr { dst, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().rotr(va, vb));
                }
                NcirInst::Clz { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().clz(va));
                }
                NcirInst::Ctz { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().ctz(va));
                }
                NcirInst::Popcnt { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().popcnt(va));
                }
                NcirInst::Bswap { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().bswap(va));
                }

                // Overflow arithmetic
                NcirInst::SAddOvf { dst, ovf, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    let (res, of) = builder.ins().sadd_overflow(va, vb);
                    let of32 = builder.ins().uextend(types::I32, of);
                    vals.insert(*dst, res);
                    vals.insert(*ovf, of32);
                }
                NcirInst::UAddOvf { dst, ovf, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    let (res, of) = builder.ins().uadd_overflow(va, vb);
                    let of32 = builder.ins().uextend(types::I32, of);
                    vals.insert(*dst, res);
                    vals.insert(*ovf, of32);
                }
                NcirInst::SSubOvf { dst, ovf, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    let (res, of) = builder.ins().ssub_overflow(va, vb);
                    let of32 = builder.ins().uextend(types::I32, of);
                    vals.insert(*dst, res);
                    vals.insert(*ovf, of32);
                }
                NcirInst::USubOvf { dst, ovf, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    let (res, of) = builder.ins().usub_overflow(va, vb);
                    let of32 = builder.ins().uextend(types::I32, of);
                    vals.insert(*dst, res);
                    vals.insert(*ovf, of32);
                }
                NcirInst::SMulOvf { dst, ovf, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, false);
                    let (res, of) = builder.ins().smul_overflow(va, vb);
                    let of32 = builder.ins().uextend(types::I32, of);
                    vals.insert(*dst, res);
                    vals.insert(*ovf, of32);
                }
                NcirInst::UMulOvf { dst, ovf, a, b } => {
                    let (va, vb) = align_int_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?, true);
                    let (res, of) = builder.ins().umul_overflow(va, vb);
                    let of32 = builder.ins().uextend(types::I32, of);
                    vals.insert(*dst, res);
                    vals.insert(*ovf, of32);
                }

                // Float ops
                NcirInst::FAdd { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fadd(va, vb));
                }
                NcirInst::FSub { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fsub(va, vb));
                }
                NcirInst::FMul { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fmul(va, vb));
                }
                NcirInst::FDiv { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fdiv(va, vb));
                }
                NcirInst::FNeg { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().fneg(va));
                }
                NcirInst::FAbs { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().fabs(va));
                }
                NcirInst::FSqrt { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().sqrt(va));
                }
                NcirInst::FMin { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fmin(va, vb));
                }
                NcirInst::FMax { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fmax(va, vb));
                }
                NcirInst::FCeil { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().ceil(va));
                }
                NcirInst::FFloor { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().floor(va));
                }
                NcirInst::FTrunc { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().trunc(va));
                }
                NcirInst::FNearest { dst, a } => {
                    let va = get_val(&vals, *a, &f.name)?;
                    vals.insert(*dst, builder.ins().nearest(va));
                }
                NcirInst::FCopysign { dst, a, b } => {
                    let (va, vb) = align_float_pair(&mut builder, get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    vals.insert(*dst, builder.ins().fcopysign(va, vb));
                }

                // Comparisons -> I32 (0 or 1)
                NcirInst::ICmp { dst, cc, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    let unsigned = cc.starts_with('u');
                    let (va, vb) = align_int_pair(&mut builder, va, vb, unsigned);
                    let c = builder.ins().icmp(parse_int_cc(cc)?, va, vb);
                    let c32 = builder.ins().uextend(types::I32, c);
                    vals.insert(*dst, c32);
                }
                NcirInst::FCmp { dst, cc, a, b } => {
                    let (va, vb) = (get_val(&vals, *a, &f.name)?, get_val(&vals, *b, &f.name)?);
                    let (va, vb) = align_float_pair(&mut builder, va, vb);
                    let c = builder.ins().fcmp(parse_float_cc(cc)?, va, vb);
                    let c32 = builder.ins().uextend(types::I32, c);
                    vals.insert(*dst, c32);
                }

                // Conversions
                NcirInst::SExtend { dst, ty, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    let t = to_clif_type(*ty, ptr_ty);
                    let vt = builder.func.dfg.value_type(v);
                    let res = if vt == t {
                        v
                    } else if vt.bits() < t.bits() {
                        builder.ins().sextend(t, v)
                    } else {
                        builder.ins().ireduce(t, v)
                    };
                    vals.insert(*dst, res);
                }
                NcirInst::UExtend { dst, ty, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    let t = to_clif_type(*ty, ptr_ty);
                    let vt = builder.func.dfg.value_type(v);
                    let res = if vt == t {
                        v
                    } else if vt.bits() < t.bits() {
                        builder.ins().uextend(t, v)
                    } else {
                        builder.ins().ireduce(t, v)
                    };
                    vals.insert(*dst, res);
                }
                NcirInst::IReduce { dst, ty, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    let t = to_clif_type(*ty, ptr_ty);
                    let vt = builder.func.dfg.value_type(v);
                    let res = if vt == t {
                        v
                    } else if vt.bits() > t.bits() {
                        builder.ins().ireduce(t, v)
                    } else {
                        builder.ins().uextend(t, v)
                    };
                    vals.insert(*dst, res);
                }
                NcirInst::FConvertFromSInt { dst, ty, src } => {
                    let mut v = get_val(&vals, *src, &f.name)?;
                    let vt = builder.func.dfg.value_type(v);
                    if vt.is_int() && vt.bits() < 32 {
                        v = builder.ins().sextend(types::I32, v);
                    }
                    vals.insert(*dst, builder.ins().fcvt_from_sint(to_clif_type(*ty, ptr_ty), v));
                }
                NcirInst::FConvertFromUInt { dst, ty, src } => {
                    let mut v = get_val(&vals, *src, &f.name)?;
                    let vt = builder.func.dfg.value_type(v);
                    if vt.is_int() && vt.bits() < 32 {
                        v = builder.ins().uextend(types::I32, v);
                    }
                    vals.insert(*dst, builder.ins().fcvt_from_uint(to_clif_type(*ty, ptr_ty), v));
                }
                NcirInst::FConvertToSIntSat { dst, ty, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    vals.insert(*dst, builder.ins().fcvt_to_sint_sat(to_clif_type(*ty, ptr_ty), v));
                }
                NcirInst::FConvertToUIntSat { dst, ty, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    vals.insert(*dst, builder.ins().fcvt_to_uint_sat(to_clif_type(*ty, ptr_ty), v));
                }
                NcirInst::FPromote { dst, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    let res = if builder.func.dfg.value_type(v) == types::F64 { v } else { builder.ins().fpromote(types::F64, v) };
                    vals.insert(*dst, res);
                }
                NcirInst::FDemote { dst, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    let res = if builder.func.dfg.value_type(v) == types::F32 { v } else { builder.ins().fdemote(types::F32, v) };
                    vals.insert(*dst, res);
                }
                NcirInst::Bitcast { dst, ty, src } => {
                    let v = get_val(&vals, *src, &f.name)?;
                    let t = to_clif_type(*ty, ptr_ty);
                    let res = if builder.func.dfg.value_type(v) == t {
                        v
                    } else {
                        builder.ins().bitcast(t, mem_flags, v)
                    };
                    vals.insert(*dst, res);
                }
                NcirInst::Select { dst, cond, then_val, else_val } => {
                    let c = get_val(&vals, *cond, &f.name)?;
                    let t = get_val(&vals, *then_val, &f.name)?;
                    let e = get_val(&vals, *else_val, &f.name)?;
                    let (t, e) = align_int_pair(&mut builder, t, e, false);
                    vals.insert(*dst, builder.ins().select(c, t, e));
                }

                // Direct & Indirect Calls
                NcirInst::Call { dst, func, args } => {
                    let fref = if let Some(&existing) = local_func_refs.get(func) {
                        existing
                    } else {
                        let &fid = func_ids.get(func).ok_or_else(|| {
                            format!("Fn '{}': call to unknown func '{func}'", f.name)
                        })?;
                        let fr = declare_func_in_func_ro(decls, fid, builder.func, allow_colocated);
                        local_func_refs.insert(func.clone(), fr);
                        fr
                    };
                    let sig_ref = builder.func.dfg.ext_funcs[fref].signature;
                    let expected_params: Vec<Type> = builder.func.dfg.signatures[sig_ref]
                        .params
                        .iter()
                        .map(|p| p.value_type)
                        .collect();
                    let mut arg_vals = Vec::with_capacity(args.len());
                    for (i, &a) in args.iter().enumerate() {
                        let raw = get_val(&vals, a, &f.name)?;
                        let coerced = if i < expected_params.len() {
                            coerce_to(&mut builder, raw, expected_params[i])
                        } else {
                            raw
                        };
                        arg_vals.push(coerced);
                    }
                    let call = builder.ins().call(fref, &arg_vals);
                    if let Some(d) = dst {
                        let results = builder.inst_results(call);
                        if results.is_empty() {
                            return Err(format!(
                                "Fn '{}': call to '{func}' expected return value but got void",
                                f.name
                            ));
                        }
                        vals.insert(*d, results[0]);
                    }
                }
                NcirInst::CallIndirect { dst, callee, params, ret, args } => {
                    let callee_val = get_val(&vals, *callee, &f.name)?;
                    let mut sig = Signature::new(default_cc);
                    let mut expected_params = Vec::with_capacity(params.len());
                    for &p in params {
                        let pt = to_clif_type(p, ptr_ty);
                        expected_params.push(pt);
                        sig.params.push(AbiParam::new(pt));
                    }
                    if let Some(r) = ret {
                        sig.returns.push(AbiParam::new(to_clif_type(*r, ptr_ty)));
                    }
                    let sig_ref = builder.import_signature(sig);
                    let mut arg_vals = Vec::with_capacity(args.len());
                    for (i, &a) in args.iter().enumerate() {
                        let raw = get_val(&vals, a, &f.name)?;
                        let coerced = if i < expected_params.len() {
                            coerce_to(&mut builder, raw, expected_params[i])
                        } else {
                            raw
                        };
                        arg_vals.push(coerced);
                    }
                    let call = builder.ins().call_indirect(sig_ref, callee_val, &arg_vals);
                    if let Some(d) = dst {
                        let results = builder.inst_results(call);
                        if results.is_empty() {
                            return Err(format!(
                                "Fn '{}': indirect call expected return value",
                                f.name
                            ));
                        }
                        vals.insert(*d, results[0]);
                    }
                }

                // Bulk memory ops
                NcirInst::MemCopy { dst_addr, src_addr, len } => {
                    let d = coerce_to(&mut builder, get_val(&vals, *dst_addr, &f.name)?, ptr_ty);
                    let s = coerce_to(&mut builder, get_val(&vals, *src_addr, &f.name)?, ptr_ty);
                    let l = coerce_to(&mut builder, get_val(&vals, *len, &f.name)?, ptr_ty);
                    builder.call_memcpy(frontend_config, d, s, l);
                }
                NcirInst::MemSet { dst_addr, val_byte, len } => {
                    let d = coerce_to(&mut builder, get_val(&vals, *dst_addr, &f.name)?, ptr_ty);
                    let vb = coerce_to(&mut builder, get_val(&vals, *val_byte, &f.name)?, types::I8);
                    let l = coerce_to(&mut builder, get_val(&vals, *len, &f.name)?, ptr_ty);
                    builder.call_memset(frontend_config, d, vb, l);
                }

                // Hardware atomics & memory ordering
                NcirInst::AtomicRmw { dst, atomic_op, ty, addr, val } => {
                    let t = to_clif_type(*ty, ptr_ty);
                    let a = coerce_to(&mut builder, get_val(&vals, *addr, &f.name)?, ptr_ty);
                    let v = coerce_to(&mut builder, get_val(&vals, *val, &f.name)?, t);
                    let rmw_op = match *atomic_op {
                        0 => AtomicRmwOp::Add,
                        1 => AtomicRmwOp::Sub,
                        2 => AtomicRmwOp::Xchg,
                        3 => AtomicRmwOp::And,
                        4 => AtomicRmwOp::Or,
                        5 => AtomicRmwOp::Xor,
                        other => return Err(format!("Fn '{}': invalid AtomicRmw op {other}", f.name)),
                    };
                    let old = builder.ins().atomic_rmw(t, mem_flags, rmw_op, a, v);
                    vals.insert(*dst, old);
                }
                NcirInst::AtomicCas { dst, ty, addr, expected, replacement } => {
                    let t = to_clif_type(*ty, ptr_ty);
                    let a = coerce_to(&mut builder, get_val(&vals, *addr, &f.name)?, ptr_ty);
                    let e = coerce_to(&mut builder, get_val(&vals, *expected, &f.name)?, t);
                    let r = coerce_to(&mut builder, get_val(&vals, *replacement, &f.name)?, t);
                    let old = builder.ins().atomic_cas(mem_flags, a, e, r);
                    vals.insert(*dst, old);
                }
                NcirInst::Fence => {
                    builder.ins().fence();
                }
                NcirInst::AtomicLoad { dst, ty, addr } => {
                    let t = to_clif_type(*ty, ptr_ty);
                    let a = coerce_to(&mut builder, get_val(&vals, *addr, &f.name)?, ptr_ty);
                    let v = builder.ins().atomic_load(t, mem_flags, a);
                    vals.insert(*dst, v);
                }
                NcirInst::AtomicStore { val, ty, addr } => {
                    let t = to_clif_type(*ty, ptr_ty);
                    let a = coerce_to(&mut builder, get_val(&vals, *addr, &f.name)?, ptr_ty);
                    let v = coerce_to(&mut builder, get_val(&vals, *val, &f.name)?, t);
                    builder.ins().atomic_store(mem_flags, v, a);
                }

                // 128-bit SIMD
                NcirInst::VLoad { dst, lane, addr, offset, flags } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let a = coerce_to(&mut builder, get_val(&vals, *addr, &f.name)?, ptr_ty);
                    let v = builder.ins().load(vty, decode_mem_flags(*flags), a, *offset);
                    vals.insert(*dst, v);
                }
                NcirInst::VStore { val, addr, offset, flags } => {
                    let v = get_val(&vals, *val, &f.name)?;
                    let a = coerce_to(&mut builder, get_val(&vals, *addr, &f.name)?, ptr_ty);
                    builder.ins().store(decode_mem_flags(*flags), v, a, *offset);
                }
                NcirInst::VSplat { dst, lane, src } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let elem_ty = vty.lane_type();
                    let s = coerce_to(&mut builder, get_val(&vals, *src, &f.name)?, elem_ty);
                    let v = builder.ins().splat(vty, s);
                    vals.insert(*dst, v);
                }
                NcirInst::VAdd { dst, lane, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fadd(va, vb)
                    } else {
                        builder.ins().iadd(va, vb)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VSub { dst, lane, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fsub(va, vb)
                    } else {
                        builder.ins().isub(va, vb)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VMul { dst, lane, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fmul(va, vb)
                    } else {
                        builder.ins().imul(va, vb)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VDiv { dst, lane, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = builder.ins().fdiv(va, vb);
                    vals.insert(*dst, v);
                }
                NcirInst::VNeg { dst, lane, a } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fneg(va)
                    } else {
                        builder.ins().ineg(va)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VAbs { dst, lane, a } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fabs(va)
                    } else {
                        builder.ins().iabs(va)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VSqrt { dst, lane, a } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let v = builder.ins().sqrt(va);
                    vals.insert(*dst, v);
                }
                NcirInst::VBand { dst, a, b } => {
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, types::I8X16);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, types::I8X16);
                    let v = builder.ins().band(va, vb);
                    vals.insert(*dst, v);
                }
                NcirInst::VBor { dst, a, b } => {
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, types::I8X16);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, types::I8X16);
                    let v = builder.ins().bor(va, vb);
                    vals.insert(*dst, v);
                }
                NcirInst::VBxor { dst, a, b } => {
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, types::I8X16);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, types::I8X16);
                    let v = builder.ins().bxor(va, vb);
                    vals.insert(*dst, v);
                }
                NcirInst::VBnot { dst, a } => {
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, types::I8X16);
                    let v = builder.ins().bnot(va);
                    vals.insert(*dst, v);
                }
                NcirInst::VMin { dst, lane, signed, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fmin(va, vb)
                    } else if vty == types::I64X2 {
                        let cc = if *signed != 0 { IntCC::SignedLessThan } else { IntCC::UnsignedLessThan };
                        let mask = builder.ins().icmp(cc, va, vb);
                        builder.ins().bitselect(mask, va, vb)
                    } else if *signed != 0 {
                        builder.ins().smin(va, vb)
                    } else {
                        builder.ins().umin(va, vb)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VMax { dst, lane, signed, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        builder.ins().fmax(va, vb)
                    } else if vty == types::I64X2 {
                        let cc = if *signed != 0 { IntCC::SignedGreaterThan } else { IntCC::UnsignedGreaterThan };
                        let mask = builder.ins().icmp(cc, va, vb);
                        builder.ins().bitselect(mask, va, vb)
                    } else if *signed != 0 {
                        builder.ins().smax(va, vb)
                    } else {
                        builder.ins().umax(va, vb)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VCmp { dst, lane, cc, a, b } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, vty);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, vty);
                    let v = if vty.lane_type().is_float() {
                        let fcc = match *cc {
                            0 => FloatCC::Equal,
                            1 => FloatCC::NotEqual,
                            2 => FloatCC::LessThan,
                            3 => FloatCC::LessThanOrEqual,
                            4 => FloatCC::GreaterThan,
                            5 => FloatCC::GreaterThanOrEqual,
                            6 => FloatCC::Ordered,
                            7 => FloatCC::Unordered,
                            8 => FloatCC::UnorderedOrEqual,
                            9 => FloatCC::OrderedNotEqual,
                            10 => FloatCC::UnorderedOrLessThan,
                            11 => FloatCC::UnorderedOrLessThanOrEqual,
                            12 => FloatCC::UnorderedOrGreaterThan,
                            13 => FloatCC::UnorderedOrGreaterThanOrEqual,
                            other => return Err(format!("Fn '{}': invalid VCmp FloatCC {other}", f.name)),
                        };
                        builder.ins().fcmp(fcc, va, vb)
                    } else {
                        let icc = match *cc {
                            0 => IntCC::Equal,
                            1 => IntCC::NotEqual,
                            2 => IntCC::SignedLessThan,
                            3 => IntCC::SignedLessThanOrEqual,
                            4 => IntCC::SignedGreaterThan,
                            5 => IntCC::SignedGreaterThanOrEqual,
                            6 => IntCC::UnsignedLessThan,
                            7 => IntCC::UnsignedLessThanOrEqual,
                            8 => IntCC::UnsignedGreaterThan,
                            9 => IntCC::UnsignedGreaterThanOrEqual,
                            other => return Err(format!("Fn '{}': invalid VCmp IntCC {other}", f.name)),
                        };
                        builder.ins().icmp(icc, va, vb)
                    };
                    vals.insert(*dst, v);
                }
                NcirInst::VBitselect { dst, cond, a, b } => {
                    let c = ensure_vec_type(&mut builder, get_val(&vals, *cond, &f.name)?, types::I8X16);
                    let va = ensure_vec_type(&mut builder, get_val(&vals, *a, &f.name)?, types::I8X16);
                    let vb = ensure_vec_type(&mut builder, get_val(&vals, *b, &f.name)?, types::I8X16);
                    let v = builder.ins().bitselect(c, va, vb);
                    vals.insert(*dst, v);
                }
                NcirInst::VExtractLane { dst, lane, vec, idx } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let vv = ensure_vec_type(&mut builder, get_val(&vals, *vec, &f.name)?, vty);
                    let v = builder.ins().extractlane(vv, *idx);
                    vals.insert(*dst, v);
                }
                NcirInst::VInsertLane { dst, lane, vec, val, idx } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let vv = ensure_vec_type(&mut builder, get_val(&vals, *vec, &f.name)?, vty);
                    let elem = coerce_to(&mut builder, get_val(&vals, *val, &f.name)?, vty.lane_type());
                    let v = builder.ins().insertlane(vv, elem, *idx);
                    vals.insert(*dst, v);
                }
                NcirInst::VBitmask { dst, lane, vec } => {
                    let int_vty = match *lane {
                        0 => types::I8X16,
                        1 => types::I16X8,
                        2 | 4 => types::I32X4,
                        3 | 5 => types::I64X2,
                        other => return Err(format!("Fn '{}': invalid VBitmask lane {other}", f.name)),
                    };
                    let vv = ensure_vec_type(&mut builder, get_val(&vals, *vec, &f.name)?, int_vty);
                    let v = builder.ins().vhigh_bits(types::I32, vv);
                    vals.insert(*dst, v);
                }
                NcirInst::VAllTrue { dst, lane, vec } => {
                    let int_vty = match *lane {
                        0 => types::I8X16,
                        1 => types::I16X8,
                        2 | 4 => types::I32X4,
                        3 | 5 => types::I64X2,
                        other => return Err(format!("Fn '{}': invalid VAllTrue lane {other}", f.name)),
                    };
                    let vv = ensure_vec_type(&mut builder, get_val(&vals, *vec, &f.name)?, int_vty);
                    let b = builder.ins().vall_true(vv);
                    let v = builder.ins().uextend(types::I32, b);
                    vals.insert(*dst, v);
                }
                NcirInst::VAnyTrue { dst, vec } => {
                    let vv = ensure_vec_type(&mut builder, get_val(&vals, *vec, &f.name)?, types::I8X16);
                    let b = builder.ins().vany_true(vv);
                    let v = builder.ins().uextend(types::I32, b);
                    vals.insert(*dst, v);
                }
                NcirInst::VBitcast { dst, lane, src } => {
                    let vty = lane_to_clif_vec(*lane)?;
                    let v = ensure_vec_type(&mut builder, get_val(&vals, *src, &f.name)?, vty);
                    vals.insert(*dst, v);
                }

                // Terminators
                NcirInst::Jump { target } => {
                    let tb = *blocks
                        .get(*target as usize)
                        .ok_or_else(|| format!("Fn '{}': invalid jump target {target}", f.name))?;
                    builder.ins().jump(tb, &[]);
                    terminated = true;
                }
                NcirInst::BrIf { cond, then_block, else_block } => {
                    let c = get_val(&vals, *cond, &f.name)?;
                    let tb = *blocks.get(*then_block as usize).ok_or_else(|| {
                        format!("Fn '{}': invalid then_block {then_block}", f.name)
                    })?;
                    let eb = *blocks.get(*else_block as usize).ok_or_else(|| {
                        format!("Fn '{}': invalid else_block {else_block}", f.name)
                    })?;
                    builder.ins().brif(c, tb, &[], eb, &[]);
                    terminated = true;
                }
                NcirInst::BrTable { index, default_block, targets } => {
                    let idx = coerce_to(&mut builder, get_val(&vals, *index, &f.name)?, types::I32);
                    let def_blk = *blocks.get(*default_block as usize).ok_or_else(|| {
                        format!("Fn '{}': invalid default_block {default_block}", f.name)
                    })?;
                    let def_call = BlockCall::new(def_blk, [], &mut builder.func.dfg.value_lists);
                    let mut target_calls = Vec::with_capacity(targets.len());
                    for &t in targets {
                        let tb = *blocks.get(t as usize).ok_or_else(|| {
                            format!("Fn '{}': invalid br_table target {t}", f.name)
                        })?;
                        target_calls.push(BlockCall::new(
                            tb,
                            [],
                            &mut builder.func.dfg.value_lists,
                        ));
                    }
                    let jt = builder.create_jump_table(JumpTableData::new(def_call, &target_calls));
                    builder.ins().br_table(idx, jt);
                    terminated = true;
                }
                NcirInst::Return { val } => {
                    if let Some(v) = val {
                        let raw = get_val(&vals, *v, &f.name)?;
                        let rv = if let Some(ret_ty) = f.returns.first() {
                            coerce_to(&mut builder, raw, to_clif_type(*ret_ty, ptr_ty))
                        } else {
                            raw
                        };
                        builder.ins().return_(&[rv]);
                    } else {
                        builder.ins().return_(&[]);
                    }
                    terminated = true;
                }
                NcirInst::Trap { code } => {
                    builder
                        .ins()
                        .trap(TrapCode::user(*code).unwrap_or(TrapCode::unwrap_user(1)));
                    terminated = true;
                }
            }
        }

        if !terminated {
            builder.ins().trap(TrapCode::unwrap_user(2));
        }
    }

    builder.seal_all_blocks();
    builder.finalize(frontend_config);
    Ok(())
}

fn coerce_to(builder: &mut FunctionBuilder<'_>, val: Value, target: Type) -> Value {
    let cur = builder.func.dfg.value_type(val);
    if cur == target {
        return val;
    }
    if cur.is_int() && target.is_int() {
        if cur.bits() < target.bits() {
            return builder.ins().sextend(target, val);
        } else {
            return builder.ins().ireduce(target, val);
        }
    }
    if cur == types::F32 && target == types::F64 {
        return builder.ins().fpromote(types::F64, val);
    }
    if cur == types::F64 && target == types::F32 {
        return builder.ins().fdemote(types::F32, val);
    }
    val
}

fn align_int_pair(builder: &mut FunctionBuilder<'_>, a: Value, b: Value, unsigned: bool) -> (Value, Value) {
    let ta = builder.func.dfg.value_type(a);
    let tb = builder.func.dfg.value_type(b);
    if ta == tb || !ta.is_int() || !tb.is_int() {
        return (a, b);
    }
    if ta.bits() < tb.bits() {
        let a2 = if unsigned { builder.ins().uextend(tb, a) } else { builder.ins().sextend(tb, a) };
        (a2, b)
    } else {
        let b2 = if unsigned { builder.ins().uextend(ta, b) } else { builder.ins().sextend(ta, b) };
        (a, b2)
    }
}

fn align_float_pair(builder: &mut FunctionBuilder<'_>, a: Value, b: Value) -> (Value, Value) {
    let ta = builder.func.dfg.value_type(a);
    let tb = builder.func.dfg.value_type(b);
    if ta == tb {
        return (a, b);
    }
    if ta == types::F32 && tb == types::F64 {
        (builder.ins().fpromote(types::F64, a), b)
    } else if ta == types::F64 && tb == types::F32 {
        (a, builder.ins().fpromote(types::F64, b))
    } else {
        (a, b)
    }
}

fn get_val(vals: &HashMap<u32, Value>, id: u32, fn_name: &str) -> Result<Value, String> {
    vals.get(&id)
        .copied()
        .ok_or_else(|| format!("Fn '{fn_name}': undefined SSA value v{id}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ir::*;

    fn sample_module() -> NcirModule {
        NcirModule {
            pointer_size: 8,
            opt_level: "speed".to_string(),
            extern_funcs: vec![NcirExternFunc {
                name: "ext_helper".to_string(),
                params: vec![NcirType::Ptr, NcirType::I32],
                returns: vec![NcirType::Ptr],
            }],
            data_objects: vec![
                NcirDataObject {
                    name: "ext_global".to_string(),
                    writable: true,
                    imported: true,
                    align: 8,
                    bytes_b64: None,
                    bytes_raw: None,
                    zero_size: 0,
                    relocs: vec![],
                },
                NcirDataObject {
                    name: "local_table".to_string(),
                    writable: false,
                    imported: false,
                    align: 8,
                    bytes_b64: None,
                    bytes_raw: Some(vec![0u8; 16]),
                    zero_size: 0,
                    relocs: vec![
                        NcirDataReloc {
                            offset: 0,
                            kind: "func".to_string(),
                            target: "test_entry".to_string(),
                            addend: 0,
                        },
                        NcirDataReloc {
                            offset: 8,
                            kind: "data".to_string(),
                            target: "ext_global".to_string(),
                            addend: 0,
                        },
                    ],
                },
            ],
            functions: vec![NcirFunction {
                name: "test_entry".to_string(),
                exported: true,
                params: vec![NcirType::I32],
                returns: vec![NcirType::I64],
                vars: vec![NcirType::I32],
                stack_slots: vec![NcirStackSlot {
                    size: 64,
                    align_shift: 4,
                }],
                blocks: vec![NcirBlock {
                    insts: vec![
                        NcirInst::UseVar { dst: 0, var: 0 },
                        NcirInst::GlobalAddr {
                            dst: 1,
                            name: "ext_global".to_string(),
                        },
                        NcirInst::Load {
                            dst: 2,
                            ty: NcirType::Ptr,
                            addr: 1,
                            offset: 0,
                            flags: 7,
                        },
                        NcirInst::Call {
                            dst: Some(3),
                            func: "ext_helper".to_string(),
                            args: vec![2, 0],
                        },
                        NcirInst::FuncAddr {
                            dst: 4,
                            name: "test_entry".to_string(),
                        },
                        NcirInst::IAdd {
                            dst: 5,
                            a: 3,
                            b: 4,
                        },
                        NcirInst::Return { val: Some(5) },
                    ],
                }],
            }],
        }
    }

    #[test]
    fn compiles_for_all_six_release_targets() {
        let ncir = sample_module();
        let targets = [
            ("x86_64-unknown-linux-gnu", &[0x7f, b'E', b'L', b'F'][..]),
            ("aarch64-unknown-linux-gnu", &[0x7f, b'E', b'L', b'F'][..]),
            ("x86_64-apple-darwin", &[0xcf, 0xfa, 0xed, 0xfe][..]),
            ("aarch64-apple-darwin", &[0xcf, 0xfa, 0xed, 0xfe][..]),
            ("x86_64-pc-windows-msvc", &[0x64, 0x86][..]),
            ("aarch64-pc-windows-msvc", &[0x64, 0xaa][..]),
        ];
        for (triple, expected_magic) in targets {
            let out = compile_module(ncir.clone(), Some("speed"), true, Some(triple))
                .unwrap_or_else(|e| panic!("Failed to compile for {triple}: {e}"));
            assert!(
                out.object_bytes.starts_with(expected_magic),
                "Unexpected object magic for {triple}: got {:02x?}",
                &out.object_bytes[..out.object_bytes.len().min(8)]
            );
            let clif = out.clif_text.as_deref().unwrap_or("");
            assert!(clif.contains("test_entry"));
            assert!(clif.contains("readonly"), "missing readonly MemFlags in CLIF for {triple}");
            assert!(clif.contains("notrap"), "missing notrap MemFlags in CLIF for {triple}");
            assert!(clif.contains("can_move"), "missing can_move MemFlags in CLIF for {triple}");
        }
    }

    #[test]
    fn compiles_hardware_atomics_for_all_six_release_targets() {
        let ncir = NcirModule {
            pointer_size: 8,
            opt_level: "speed".to_string(),
            extern_funcs: vec![],
            data_objects: vec![],
            functions: vec![NcirFunction {
                name: "atomic_test".to_string(),
                exported: true,
                params: vec![NcirType::Ptr, NcirType::I64],
                returns: vec![NcirType::I64],
                vars: vec![NcirType::Ptr, NcirType::I64],
                stack_slots: vec![],
                blocks: vec![NcirBlock {
                    insts: vec![
                        NcirInst::UseVar { dst: 0, var: 0 },
                        NcirInst::UseVar { dst: 1, var: 1 },
                        NcirInst::AtomicStore { val: 1, ty: NcirType::I64, addr: 0 },
                        NcirInst::Fence,
                        NcirInst::AtomicLoad { dst: 2, ty: NcirType::I64, addr: 0 },
                        NcirInst::AtomicRmw { dst: 3, atomic_op: 0, ty: NcirType::I64, addr: 0, val: 1 },
                        NcirInst::AtomicCas { dst: 4, ty: NcirType::I64, addr: 0, expected: 3, replacement: 2 },
                        NcirInst::Return { val: Some(4) },
                    ],
                }],
            }],
        };
        let targets = [
            "x86_64-unknown-linux-gnu",
            "aarch64-unknown-linux-gnu",
            "x86_64-apple-darwin",
            "aarch64-apple-darwin",
            "x86_64-pc-windows-msvc",
            "aarch64-pc-windows-msvc",
        ];
        for triple in targets {
            let out = compile_module(ncir.clone(), Some("speed"), true, Some(triple))
                .unwrap_or_else(|e| panic!("Atomics failed for {triple}: {e}"));
            let clif = out.clif_text.as_deref().unwrap_or("");
            assert!(clif.contains("atomic_rmw"), "missing atomic_rmw for {triple}");
            assert!(clif.contains("atomic_cas"), "missing atomic_cas for {triple}");
            assert!(clif.contains("fence"), "missing fence for {triple}");
            assert!(clif.contains("atomic_load"), "missing atomic_load for {triple}");
            assert!(clif.contains("atomic_store"), "missing atomic_store for {triple}");
        }
    }

    #[test]
    fn compiles_v128_simd_for_all_six_release_targets() {
        let ncir = NcirModule {
            pointer_size: 8,
            opt_level: "speed".to_string(),
            extern_funcs: vec![],
            data_objects: vec![],
            functions: vec![NcirFunction {
                name: "simd_test".to_string(),
                exported: true,
                params: vec![NcirType::Ptr, NcirType::Ptr, NcirType::Ptr, NcirType::F32],
                returns: vec![NcirType::I32],
                vars: vec![NcirType::Ptr, NcirType::Ptr, NcirType::Ptr, NcirType::F32],
                stack_slots: vec![],
                blocks: vec![NcirBlock {
                    insts: vec![
                        NcirInst::UseVar { dst: 0, var: 0 },
                        NcirInst::UseVar { dst: 1, var: 1 },
                        NcirInst::UseVar { dst: 2, var: 2 },
                        NcirInst::UseVar { dst: 3, var: 3 },
                        // f32x4 load, splat, mul, add, fmin, fmax, fdiv, fneg, fabs, sqrt, fcmp, store
                        NcirInst::VLoad { dst: 4, lane: 4, addr: 0, offset: 0, flags: 0 },
                        NcirInst::VLoad { dst: 5, lane: 4, addr: 1, offset: 0, flags: 0 },
                        NcirInst::VSplat { dst: 6, lane: 4, src: 3 },
                        NcirInst::VMul { dst: 7, lane: 4, a: 4, b: 6 },
                        NcirInst::VAdd { dst: 8, lane: 4, a: 7, b: 5 },
                        NcirInst::VSub { dst: 9, lane: 4, a: 8, b: 5 },
                        NcirInst::VDiv { dst: 10, lane: 4, a: 9, b: 6 },
                        NcirInst::VMin { dst: 11, lane: 4, signed: 1, a: 10, b: 4 },
                        NcirInst::VMax { dst: 12, lane: 4, signed: 1, a: 11, b: 5 },
                        NcirInst::VAbs { dst: 13, lane: 4, a: 12 },
                        NcirInst::VSqrt { dst: 14, lane: 4, a: 13 },
                        NcirInst::VNeg { dst: 15, lane: 4, a: 14 },
                        NcirInst::VStore { val: 15, addr: 2, offset: 0, flags: 0 },
                        // i32x4 ops + i8x16 cmp + bitmask + all_true + any_true + extract/insert
                        NcirInst::VLoad { dst: 16, lane: 2, addr: 0, offset: 0, flags: 0 },
                        NcirInst::VLoad { dst: 17, lane: 2, addr: 1, offset: 0, flags: 0 },
                        NcirInst::VAdd { dst: 18, lane: 2, a: 16, b: 17 },
                        NcirInst::VMul { dst: 19, lane: 2, a: 18, b: 17 },
                        NcirInst::VMin { dst: 20, lane: 2, signed: 1, a: 19, b: 16 },
                        NcirInst::VMax { dst: 21, lane: 2, signed: 0, a: 20, b: 17 },
                        NcirInst::VBand { dst: 22, a: 21, b: 16 },
                        NcirInst::VBor { dst: 23, a: 22, b: 17 },
                        NcirInst::VBxor { dst: 24, a: 23, b: 16 },
                        NcirInst::VBnot { dst: 25, a: 24 },
                        NcirInst::VCmp { dst: 26, lane: 0, cc: 0, a: 25, b: 16 },
                        NcirInst::VBitselect { dst: 27, cond: 26, a: 16, b: 17 },
                        NcirInst::VExtractLane { dst: 28, lane: 2, vec: 27, idx: 1 },
                        NcirInst::VInsertLane { dst: 29, lane: 2, vec: 27, val: 28, idx: 2 },
                        NcirInst::VBitmask { dst: 30, lane: 0, vec: 26 },
                        NcirInst::VAllTrue { dst: 31, lane: 0, vec: 26 },
                        NcirInst::VAnyTrue { dst: 32, vec: 29 },
                        // f64x2 + i16x8 + i64x2 + i8x16 coverage
                        NcirInst::VLoad { dst: 35, lane: 5, addr: 0, offset: 0, flags: 0 },
                        NcirInst::VLoad { dst: 36, lane: 5, addr: 1, offset: 0, flags: 0 },
                        NcirInst::VAdd { dst: 37, lane: 5, a: 35, b: 36 },
                        NcirInst::VMul { dst: 38, lane: 5, a: 37, b: 36 },
                        NcirInst::VDiv { dst: 39, lane: 5, a: 38, b: 35 },
                        NcirInst::VSqrt { dst: 40, lane: 5, a: 39 },
                        NcirInst::VMin { dst: 41, lane: 3, signed: 1, a: 40, b: 35 },
                        NcirInst::VMax { dst: 42, lane: 3, signed: 0, a: 41, b: 36 },
                        NcirInst::VMul { dst: 43, lane: 1, a: 42, b: 16 },
                        NcirInst::VMul { dst: 44, lane: 3, a: 43, b: 17 },
                        NcirInst::VAbs { dst: 45, lane: 3, a: 44 },
                        NcirInst::VBitmask { dst: 46, lane: 1, vec: 45 },
                        NcirInst::VBitmask { dst: 47, lane: 2, vec: 45 },
                        NcirInst::VBitmask { dst: 48, lane: 3, vec: 45 },
                        NcirInst::IAdd { dst: 33, a: 30, b: 31 },
                        NcirInst::IAdd { dst: 49, a: 33, b: 32 },
                        NcirInst::IAdd { dst: 50, a: 49, b: 46 },
                        NcirInst::IAdd { dst: 51, a: 50, b: 47 },
                        NcirInst::IAdd { dst: 34, a: 51, b: 48 },
                        NcirInst::Return { val: Some(34) },
                    ],
                }],
            }],
        };
        let targets = [
            "x86_64-unknown-linux-gnu",
            "aarch64-unknown-linux-gnu",
            "x86_64-apple-darwin",
            "aarch64-apple-darwin",
            "x86_64-pc-windows-msvc",
            "aarch64-pc-windows-msvc",
        ];
        for triple in targets {
            let out = compile_module(ncir.clone(), Some("speed"), true, Some(triple))
                .unwrap_or_else(|e| panic!("v128 SIMD failed for {triple}: {e}"));
            let clif = out.clif_text.as_deref().unwrap_or("");
            assert!(clif.contains("f32x4"), "missing f32x4 for {triple}");
            assert!(clif.contains("splat"), "missing splat for {triple}");
            assert!(clif.contains("vhigh_bits"), "missing vhigh_bits for {triple}");
        }
    }
}


// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

mod bin_ir;
mod ir;
mod lower;

use std::env;
use std::fs;
use std::path::PathBuf;
use std::process;

fn main() {
    let args: Vec<String> = env::args().collect();
    let mut input_path: Option<PathBuf> = None;
    let mut output_obj: Option<PathBuf> = None;
    let mut emit_clif: Option<PathBuf> = None;
    let mut opt_override: Option<String> = None;
    let mut target_triple: Option<String> = None;

    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "-o" | "--output" => {
                i += 1;
                output_obj = args.get(i).map(PathBuf::from);
            }
            "--emit-clif" => {
                i += 1;
                emit_clif = args.get(i).map(PathBuf::from);
            }
            "--opt" => {
                i += 1;
                opt_override = args.get(i).cloned();
            }
            "--target" => {
                i += 1;
                target_triple = args.get(i).cloned();
            }
            "-h" | "--help" => {
                eprintln!(
                    "Usage: netcrane-codegen <input.ncir|.ncir.json> -o <output.o> [--opt O0|O2|O3|Oz] [--target <triple>] [--emit-clif <out.clif>]"
                );
                process::exit(0);
            }
            other if !other.starts_with('-') => {
                input_path = Some(PathBuf::from(other));
            }
            other => {
                eprintln!("Unknown argument: {other}");
                process::exit(2);
            }
        }
        i += 1;
    }

    let input_path = match input_path {
        Some(p) => p,
        None => {
            eprintln!("Error: missing input NCIR file");
            process::exit(2);
        }
    };
    let output_obj = match output_obj {
        Some(p) => p,
        None => {
            eprintln!("Error: missing -o <output.o>");
            process::exit(2);
        }
    };

    let ncir: ir::NcirModule = {
        let raw_bytes = match fs::read(&input_path) {
            Ok(b) => b,
            Err(e) => {
                eprintln!("Error reading '{}': {e}", input_path.display());
                process::exit(1);
            }
        };

        if raw_bytes.starts_with(b"NCIR") {
            match bin_ir::parse_binary(&raw_bytes) {
                Ok(m) => m,
                Err(e) => {
                    eprintln!("Error parsing binary NCIR '{}': {e}", input_path.display());
                    process::exit(1);
                }
            }
        } else {
            match serde_json::from_slice(&raw_bytes) {
                Ok(m) => m,
                Err(e) => {
                    eprintln!("Error parsing NCIR JSON '{}': {e}", input_path.display());
                    process::exit(1);
                }
            }
        }
    };

    let compiled = match lower::compile_module(
        ncir,
        opt_override.as_deref(),
        emit_clif.is_some(),
        target_triple.as_deref(),
    ) {
        Ok(c) => c,
        Err(e) => {
            eprintln!("Cranelift codegen error: {e}");
            process::exit(1);
        }
    };

    if let Some(clif_path) = emit_clif {
        if let Some(clif_text) = compiled.clif_text {
            if let Err(e) = fs::write(&clif_path, clif_text) {
                eprintln!("Error writing CLIF to '{}': {e}", clif_path.display());
                process::exit(1);
            }
        }
    }

    if let Err(e) = fs::write(&output_obj, &compiled.object_bytes) {
        eprintln!("Error writing object file '{}': {e}", output_obj.display());
        process::exit(1);
    }
}

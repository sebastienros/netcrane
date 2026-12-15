#!/usr/bin/env bash
# Copyright (c) 2026 NetCrane contributors.
# SPDX-License-Identifier: MIT
# Builds native static archives of NetWasm's MIT/Apache-2.0 Runtime + Precise GC + NetCrane POSIX shim.

set -euo pipefail

is_windows=0
case "$(uname -s 2>/dev/null || echo unknown)" in
    MINGW*|MSYS*|CYGWIN*|Windows_NT) is_windows=1 ;;
esac

if [ "$is_windows" -eq 1 ]; then
    script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && (pwd -W 2>/dev/null || pwd))"
else
    script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
fi
netwasm_dir="$script_dir/netwasm"
native_dir="$script_dir/native"
out_root="$script_dir/prebuilt"

CC="${CC:-clang}"
if [ -z "${AR:-}" ]; then
    cc_path="$(command -v "$CC" 2>/dev/null || true)"
    cc_dir="${cc_path%/*}"
    if [ -n "$cc_dir" ] && [ -x "$cc_dir/llvm-ar" ]; then
        AR="$cc_dir/llvm-ar"
    elif [ -n "$cc_dir" ] && [ -x "$cc_dir/llvm-ar.exe" ]; then
        AR="$cc_dir/llvm-ar.exe"
    elif command -v llvm-ar >/dev/null 2>&1; then
        AR="llvm-ar"
    else
        AR="ar"
    fi
fi
OPT="${OPT:--O3}"

mkdir -p "$out_root"

build_collector() {
    local gc="$1"
    local gc_out="$out_root/$gc"
    local work="$gc_out/obj"
    rm -rf "$gc_out"
    mkdir -p "$work"

    local defines=(-DNETWASM_RUNTIME_PACK -DNDEBUG)
    if [ "$is_windows" -eq 1 ]; then
        defines+=(-D_CRT_SECURE_NO_WARNINGS)
    fi
    local gc_dir="$netwasm_dir/collector/netwasm"
    local collector_sources=()
    local runtime_sources=(
        "$netwasm_dir/native_runtime.c"
        "$netwasm_dir/object_data_address_resolver.c"
        "$netwasm_dir/gc_metric_reader.c"
        "$netwasm_dir/runtime_finalizer_safepoint.c"
        "$netwasm_dir/ephemeron_runtime.c"
        "$netwasm_dir/collector/weak_handle_table.c"
        "$netwasm_dir/collector/strong_handle_table.c"
        "$netwasm_dir/collector/gc_handle_table.c"
        "$netwasm_dir/collector/ephemeron_handle_table.c"
        "$netwasm_dir/collector/identity_hash.c"
        "$netwasm_dir/collector/reference_store.c"
        "$netwasm_dir/collector/pinning.c"
    )

    case "$gc" in
        compact)
            defines+=(-DNETWASM_GC_COMPACT)
            for adapter in weak_reference metadata roots allocation lifecycle collection finalization ephemeron; do
                runtime_sources+=("$gc_dir/$adapter.c")
            done
            collector_sources=("$gc_dir/compact_gc.c" "$gc_dir/lifetime.c" "$gc_dir/address_index.c")
            ;;
        netwasm)
            for adapter in weak_reference metadata roots allocation lifecycle collection finalization ephemeron; do
                runtime_sources+=("$gc_dir/$adapter.c")
            done
            collector_sources=("$gc_dir/netwasm_gc.c" "$gc_dir/lifetime.c" "$gc_dir/address_index.c")
            ;;
        netwasmgen)
            defines+=(-DNETWASM_GC_GENERATIONAL)
            for adapter in weak_reference metadata roots allocation lifecycle collection finalization ephemeron; do
                runtime_sources+=("$gc_dir/$adapter.c")
            done
            collector_sources=("$gc_dir/generational_gc.c" "$gc_dir/lifetime.c" "$gc_dir/address_index.c" "$gc_dir/missed_reference_write.c")
            ;;
        bump)
            defines+=(-DNETWASM_BUMP_COLLECTOR)
            gc_dir="$netwasm_dir/collector/bump"
            runtime_sources+=("$netwasm_dir/collector/bump_runtime.c")
            collector_sources=("$gc_dir/bump_arena.c")
            ;;
        *)
            echo "Unknown GC: $gc" >&2
            exit 2
            ;;
    esac

    local cflags=(-std=c11 $OPT -fno-omit-frame-pointer -ffunction-sections -fdata-sections -ftrivial-auto-var-init=zero -I"$netwasm_dir" -I"$gc_dir" -I"$native_dir" "${defines[@]}")
    if [ "$is_windows" -eq 0 ]; then
        cflags+=(-fPIC -fstack-protector-strong)
        if [ "$(uname -s 2>/dev/null || echo unknown)" = "Linux" ]; then
            cflags+=(-fstack-clash-protection -U_FORTIFY_SOURCE -D_FORTIFY_SOURCE=3)
        fi
    fi

    local rt_objs=()
    for src in "${runtime_sources[@]}"; do
        local obj="$work/rt-$(basename "${src%.c}").o"
        "$CC" "${cflags[@]}" -c "$src" -o "$obj"
        rt_objs+=("$obj")
    done

    local gc_objs=()
    for src in "${collector_sources[@]}"; do
        local obj="$work/gc-$(basename "${src%.c}").o"
        "$CC" "${cflags[@]}" -c "$src" -o "$obj"
        gc_objs+=("$obj")
    done

    local native_objs=()
    for src in "$native_dir/netcrane_native.c" "$native_dir/netcrane_stub_filter.c" "$native_dir/netcrane_stub_finalize.c"; do
        local obj="$work/$(basename "${src%.c}").o"
        "$CC" "${cflags[@]}" -c "$src" -o "$obj"
        native_objs+=("$obj")
    done

    "$AR" rcs "$gc_out/libnetwasm-runtime.a" "${rt_objs[@]}"
    "$AR" rcs "$gc_out/libgc.a" "${gc_objs[@]}"
    "$AR" rcs "$gc_out/libnetcrane-native.a" "${native_objs[@]}"
    rm -rf "$work"
    echo "Built native runtime + GC [$gc] -> $gc_out"
}

for gc in compact netwasm netwasmgen bump; do
    build_collector "$gc"
done

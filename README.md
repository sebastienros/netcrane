# NetCrane

**NetCrane** is a direct **CIL / .NET IL → Cranelift IR (CLIF) → Native Executable** ahead-of-time (AOT) compiler inspired by [NetWasm](https://github.com/zion-sati/NetWasm). Instead of compiling .NET to WebAssembly first, NetCrane compiles ECMA-335 IL directly into Cranelift IR and links against NetWasm's permissively licensed `CoreLib`, C `Runtime`, and four **Precise Garbage Collectors** (`NetWasmGC`, `NetWasmGen`, `CompactGC`, `Bump`) to produce fast, compact standalone native binaries on **Linux, macOS, and Windows (x64 & arm64)**.

## How It Works

### Logical Components

```
  C# (.cs / .csproj) or .NET Assembly (.dll + NuGet dependencies)
                                │
                                ▼
   ┌──────────────────────────────────────────────────────────────┐
   │  1. C# Compiler Frontend  (src/NetCrane.Frontend, .NET 10)   │
   │  • ECMA-335 IL & Metadata decoder + .deps.json & selective   │
   │    upstream pure-IL framework loading (System.Linq, etc.)    │
   │  • Demand-driven trimming, SR.* folding & CFG dead-branch    │
   │    elimination                                               │
   │  • Canonical shared generics (__Canon) + runtime dicts       │
   │  • O(1) indexed vtable[slot] dispatch, devirtualization &    │
   │    guarded bimorphic call sites                              │
   │  • Interprocedural safepoint analysis (NoGc) & intra-        │
   │    procedural EscapeAnalyzer (stack-allocated newobj)        │
   │  • Inline intrinsics (v128 SIMD, hardware atomics, Unsafe,   │
   │    Span, Math), box peepholes & small-method inlining        │
   │  • Pay-for-play RuntimeType metadata & managed stack traces  │
   │  • SSA-with-safepoint-spill root frames & TLS EH unwinding   │
   └────────────────────────────┬─────────────────────────────────┘
                                │  2. Binary NCIR v2 (NCIR\x02;
                                │     MemFlags, atomics, v128 SIMD;
                                │     optional JSON via --emit-ncir)
                                ▼
   ┌──────────────────────────────────────────────────────────────┐
   │  3. Rust Cranelift Backend  (backend/netcrane-codegen)       │
   │  • cranelift-codegen / frontend / module / object 0.138      │
   │  • Parallel per-function lowering & codegen (rayon)          │
   │  • MemFlags hints (readonly/notrap/can_move), hardware       │
   │    atomics, and 128-bit SIMD (SSE2+ / NEON)                  │
   │  • Per-function & per-data object sections + --emit-clif     │
   │  • Targets Linux ELF, macOS Mach-O & Windows COFF (x64/arm64)│
   └────────────────────────────┬─────────────────────────────────┘
                                │  Native object (.o / .obj)
                                ▼
   ┌──────────────────────────────────────────────────────────────┐
   │  4. Hardened Native Runtime, Precise GCs & Link (clang/lld)  │
   │  • libnetwasm-runtime.a  (MIT: per-thread GC state, STW      │
   │                           safepoints, pay-for-play traces)   │
   │  • libgc.a               (Apache-2.0: netwasm / netwasmgen / │
   │                           compact / bump)                    │
   │  • libnetcrane-native.a  (MIT: Linux/macOS/Windows Console,  │
   │                           Clock, CSPRNG, Env, FS, TLS EH,    │
   │                           OS Thread & recursive Monitor)     │
   │  • Hardened link: stripped by default, PIE, NX stack, Full   │
   │    RELRO, lld ICF / relr (Linux), /OPT:REF /OPT:ICF (Win)    │
   └────────────────────────────┬─────────────────────────────────┘
                                │
                                ▼
               Standalone Native Executable (ELF / Mach-O / PE)
```

1. **CLI & Compilation Driver (`src/NetCrane.Cli`, `src/NetCrane.Frontend`)**: Accepts a single `.cs` file (compiled via `dotnet build` against `NetWasm.CoreLib`), a `.csproj` (compiled with `dotnet build` so `.deps.json`, NuGet packages, project references, and pure-IL upstream framework assemblies such as `System.Linq` are resolved automatically), or a prebuilt `.dll` assembly.
2. **NetWasm CoreLib (`corelib/NetWasm.CoreLib`)**: Vendored MIT-licensed .NET BCL compiled with `#if NETCRANE` to route `Console`, `Environment`, `DateTime`, `Stopwatch`, `Random`, `System.IO`, OS `Thread`, and recursive `Monitor` (`Wait`/`Pulse`/`PulseAll`) directly through `NativePosixPlatform` to native OS syscalls/APIs.
3. **Binary NCIR v2 Interchange (`NCIR\x02`)**: A compact, strongly typed SSA/variable intermediate representation supporting memory-flag hints (`readonly`, `notrap`, `can_move`), hardware atomics (`atomic_rmw`, `atomic_cas`, `fence`, `atomic_load`/`store`), and 128-bit SIMD (`v128` across `i8x16`–`f64x2`), with optional human-readable JSON export via `--emit-ncir`.
4. **Cranelift Codegen Backend (`backend/netcrane-codegen`)**: A Rust binary powered by Cranelift `0.138` that lowers NCIR functions in parallel with `rayon` into native machine code for x86_64 and AArch64 across ELF, Mach-O, and COFF object formats.
5. **Hardened Native Runtime & Precise Collectors (`runtime/netwasm`, `runtime/native`)**: Four pluggable static GC libraries compiled with `-ffunction-sections -fdata-sections` and stack/auto-init hardening, plus a portable C11 OS shim (`netcrane_native.c`) providing thread-local `_setjmp`/`_longjmp` exception unwinding, POSIX/Win32 OS threads, recursive condition-variable monitors, and cooperative stop-the-world (STW) multi-thread root scanning on Linux, macOS, and Windows.

### Optimizations Applied

NetCrane applies **AOT compiler optimizations**, **runtime fast paths**, and **modern linker hardening**:

- **Closed-World Demand-Driven Trimming & CFG Constant Folding (`CompileTimeConstants`, `ReachabilityAnalyzer`)**: Seeds core exceptions and `Main(string[] args)` only when actually used, folds `System.SR.UsingResourceKeys()` and `SR.*` resource getters directly to string literals, folds disabled CoreLib feature switches (`EventSource`, `Debugger`, `Meter`, `PlatformWorld`), evaluates compile-time type/target constants (`OperatingSystem.Is*`, `IntPtr.Size`, `GC.HasGenerations`, `RuntimeHelpers.IsReferenceOrContainsReferences<T>`, `Unsafe.SizeOf<T>`, `typeof(T)` queries), and prunes provably unreachable basic blocks and exception regions identically during reachability analysis and lowering. Minimal `Main() => 42` compiles to **30.3 KB** (2 methods).
- **Pay-for-Play Runtime Metadata & Stack Traces**: `nc_static_type_objects` and `register_type_objects` are emitted only when `RuntimeType` / `typeof` / `GetType` is reachable; managed stack-trace symbol tables and frame hooks (`stack_trace_frame_enter`/`leave`) are emitted only when `Exception.StackTrace`, `Environment.StackTrace`, `StackTrace`, or a user `catch` + `Exception.ToString()` is reachable (0 B otherwise).
- **Canonical Shared Generics (`__Canon`, `CanonicalGenericsPass`)**: Groups reference-type generic instantiations with ≥ 2 reachable members into a single shared NCIR function (while keeping value-type instantiations monomorphized at full speed). Context-free methods share with zero overhead; runtime-type-dependent methods (`typeof(T)`, `new T[]`, `is`/`as`/`castclass`, `new Box<T>`, generic static fields) load from compact read-only per-type (`nc_generic_dict_by_type`) or per-method (`nc_mdict_*`) dictionaries.
- **O(1) Indexed VTable Dispatch, Devirtualization & Guarded Bimorphic Calls**: Virtual and interface call sites with a single allocated concrete implementation across the closed world are devirtualized into direct calls; 2-target sites emit guarded inline bimorphic checks; polymorphic sites dispatch in O(1) via `nc_vtable_by_type[type_id][slot]` with deduplicated per-type vtables and boxed value-type unbox thunks.
- **Cranelift `MemFlags` Hints**: Annotates immutable metadata loads (`Array.Length`, `Array.DataPointer`, `String.Length`, object `type_id`, rodata dispatch/dictionary tables) with `readonly` / `notrap` / `can_move` so Cranelift can hoist and CSE loads across loops and intervening stores.
- **Interprocedural Safepoint Analysis (`SafepointAnalyzer`) & Escape Analysis (`EscapeAnalyzer`)**: Runs an optimistic backward fixed-point analysis to identify GC-free `NoGcMethods` (skipping root-frame setup and spilling completely) and stack-allocates small non-escaping safepoint-free `newobj` allocations (≤ 128 B) directly onto Cranelift stack slots with zero heap or GC traffic.
- **SSA-with-Safepoint-Spill Root Tracking**: Managed object references live in Cranelift SSA registers across basic blocks and loops, spilling to shadow GC root slots only around live safepoints.
- **Inline Intrinsics (`InlineIntrinsics`, `Vector128Intrinsics`) & Small-Method Inlining**: Directly lowers `Vector128<T>` SIMD (`SSE2+` / `NEON`), `Interlocked` / `Volatile` hardware atomics, `Math`/`MathF`, `BitOperations`, `BitConverter`, `Unsafe.*`, `MemoryMarshal.*`, `Span<T>`, `String`, and `Array` to Cranelift instructions, folds value-type boxing peepholes, and recursively inlines small safepoint-free helpers.
- **Inline Bump-Run Allocation & Broad Write-Barrier Elision**: Small `newobj`, small fixed-length `newarr` (< 256 B), and `String.FastAllocateString` (≤ 112 chars) bump `collector_allocation_runs` inline in Cranelift IR on single-threaded builds with zero runtime calls or root spills; `netwasmgen` card-table barriers are elided when storing `null`/immortal literals or writing into freshly allocated young or stack-allocated objects/arrays.
- **Parallel Codegen & Hardened Stripped Linking**: Cranelift compiles functions concurrently across CPU cores via `rayon` with per-function/per-data sections. Binaries are stripped by default (`--keep-symbols` opt-in) with `--gc-sections`, PIE, NX stack (`-z,noexecstack`), Full RELRO (`-z,relro,-z,now`), auto-detected `lld` (`--icf=safe`, `--pack-dyn-relocs=relr`), ARM64 4 KiB page separation, and `/OPT:REF /OPT:ICF` on Windows.

## Benchmarks vs .NET 10 NativeAOT

Measured on Linux x86_64 comparing **NetCrane** (`--opt speed`, stripped hardened standalone ELF) against **`.NET 10 NativeAOT`** (`PublishAot=true`, `StripSymbols=true`, `linux-x64`, `--no-restore`).

### Compile Time, Startup Latency & Executable Size

| Sample / Mode | Compile Time | Startup / Run Time | Stripped Size |
| --- | ---: | ---: | ---: |
| **Minimal `Main() => 42`** — NetCrane (`netwasm`, `speed`) | **0.42 s** (AOT) | < 1 ms | **30.3 KB** (31,072 B) |
| **Minimal `Console.WriteLine`** — NetCrane (`netwasm`, `speed`) | **1.69 s** (AOT) | ~3 ms | **345.2 KB** (353,456 B) |
| **HelloWorld** — NetCrane (`netwasm`, `speed`, AOT / incl. Roslyn) | **1.85 s** / **4.44 s** | **3.23 ms** (10-run median) | **421.2 KB** (431,288 B) |
| **HelloWorld** — NativeAOT (`Speed`) | 6.33 s | 9.32 ms (20-run avg) | 1,377 KB |
| **HelloWorld** — NativeAOT (`Size` + Invariant + NoStack) | 4.83 s | 4.49 ms (20-run avg) | 984 KB |
| **Benchmarks** — NetCrane (`netwasm` / `netwasmgen`) | **2.16 s** (AOT) | **269 ms** (`netwasmgen`) | **608.1 KB** / **628.1 KB** |
| **Benchmarks** — NativeAOT (`Speed`) | 6.31 s | 281.5 ms | 1,401 KB |

### Compute & GC Benchmark Suite (`samples/Benchmarks`)

| Metric / Workload | NativeAOT (`Speed`) | NetCrane (`netwasmgen`) |
| --- | ---: | ---: |
| **Executable size (stripped)** | 1,401 KB | **628.1 KB** |
| **BinaryTrees (depth 14, GC)** | 83 ms (6 GCs) | **66 ms** (6 GCs) |
| **Sieve of Eratosthenes (2M)** | **13 ms** | 20 ms |
| **Array.Sort (200k ints)** | 29 ms | **22 ms** |
| **N-Body physics (1M steps)** | **132 ms** | 147 ms |
| **Dictionary\<int,int\> (100k)** | **8 ms** | 14 ms |

All workloads produce bit-for-bit identical checksums (`treeCheck=3156655`, `primes=148933`, `sortCheck=-750438`, `energy=-0.169086185`, `dictSum=34999950000`) across NativeAOT and every NetCrane GC backend.

## CLI Usage

### Using Prebuilt Release Binaries

Download the archive for your platform (`linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, or `win-arm64`) from [GitHub Releases](https://github.com/sebastienros/netcrane/releases) and extract it. Each archive bundles `netcrane`, `netcrane-codegen`, `corelib/NetWasm.CoreLib.dll`, and the prebuilt static GC libraries (`runtime/prebuilt/`). Ensure `clang` is available on your `PATH` for native linking (plus the `.NET 10` SDK when compiling `.cs` or `.csproj` sources directly).

### Examples

```bash
# Compile a standalone C# file (default GC: netwasm, opt: speed, stripped)
netcrane samples/HelloWorld/Program.cs -o ./hello
./hello

# Compile a .csproj (resolves .deps.json, NuGet packages, and upstream pure-IL System.Linq automatically)
netcrane path/to/MyApp.csproj -o ./myapp

# Compile a prebuilt .NET assembly (.dll) with extra assembly references
netcrane MyApp.dll -r MyLibrary.dll -o ./myapp

# Select GC backend: netwasm | netwasmgen | compact | bump
netcrane samples/Benchmarks/Program.cs --gc netwasmgen --opt speed -o ./bench_gen
netcrane samples/GcStress/Program.cs --gc compact -o ./gcstress_compact

# Keep debug/symbol tables for profiling or gdb, or inspect CLIF / NCIR
netcrane samples/HelloWorld/Program.cs -o ./hello --keep-symbols --emit-clif ./hello.clif --emit-ncir ./hello.ncir.json -v
```

### Options Reference

| Option | Description | Default |
| --- | --- | --- |
| `<input>` | Input `.cs`, `.csproj`, or `.dll` file | *(required)* |
| `-o, --output <path>` | Output native executable path (`.exe` appended automatically on Windows) | Input stem in current directory |
| `--gc <kind>` | Garbage collector: `netwasm` (precise mark-sweep), `netwasmgen` (generational mark-sweep), `compact` (size-first mark-sweep), or `bump` (arena) | `netwasm` |
| `--opt <level>` | Cranelift optimization level: `none`, `speed`, `speed_and_size` | `speed` |
| `-r, --reference <dll>` | Additional `.dll` assembly reference (repeatable) | — |
| `--keep-symbols` | Preserve native symbol tables (disable default release stripping) | Off (stripped) |
| `--emit-clif <path>` | Dump generated Cranelift IR (`.clif`) | — |
| `--emit-ncir <path>` | Dump intermediate NCIR (JSON if ending in `.json`, binary otherwise) | — |
| `--corelib <path>` | Override `NetWasm.CoreLib.dll` path | Auto-discovered |
| `--codegen <path>` | Override `netcrane-codegen` binary path | Auto-discovered |
| `--runtime-root <dir>` | Override `runtime/prebuilt` directory | Auto-discovered |
| `-v, --verbose` | Print phase timings, trimming counts, and object/binary sizes | Off |
| `-V, --version` | Print NetCrane version and exit | — |
| `-h, --help` | Print CLI usage summary and exit | — |

### Sample Emitted Cranelift IR (`--emit-clif`)

```clif
; function nc_cctor_guard_441
function u0:0() fast {
    gv0 = symbol colocated userextname0
    sig0 = () system_v
    fn0 = colocated u0:108 sig0

block0:
    v0 = symbol_value.i64 gv0
    v1 = load.i32 v0
    brif v1, block2, block1

block1:
    v2 = iconst.i32 1
    store v2, v0  ; v2 = 1
    call fn0()
    jump block2

block2:
    return
}
```

## Developing & Compiling from Source

### Prerequisites

- **All platforms**:
  - [.NET 10 SDK](https://dotnet.microsoft.com/download) (`dotnet`)
  - [Rust toolchain](https://rustup.rs/) (`cargo` / `rustc`)
  - `clang` (and `llvm-ar` or `ar`)
- **Linux**: `sudo apt-get install clang` (optionally `lld` for ICF/RELR and `valgrind` for deterministic `callgrind` instruction counting)
- **macOS**: Xcode Command Line Tools (`xcode-select --install`)
- **Windows**: Visual Studio C++ Build Tools (with LLVM/Clang component or standalone LLVM on `PATH`) and Git Bash (`bash`)

### Build Steps

```bash
# 1. Build the hardened native C runtime + all 4 Precise GC static libraries
./runtime/build-runtime.sh

# 2. Build NetWasm.CoreLib with NativePosixPlatform enabled
dotnet build corelib/NetWasm.CoreLib/NetWasm.CoreLib.csproj -c Release

# 3. Build the Rust Cranelift codegen backend
cargo build --release --manifest-path backend/netcrane-codegen/Cargo.toml

# 4. Build the NetCrane frontend, CLI, and test projects
dotnet build NetCrane.sln -c Release
```

### Running Tests & CI Quality Gates

```bash
# Rust Cranelift backend unit tests (verifies ELF/Mach-O/COFF, MemFlags, hardware atomics & v128 SIMD across all 6 release targets)
cargo test --manifest-path backend/netcrane-codegen/Cargo.toml

# .NET frontend unit tests, end-to-end native tests, and CoreCLR differential oracle suite
dotnet test NetCrane.sln -c Release

# Linux ELF hardening check (PIE, NX stack, Full RELRO, default strip) & binary-size regression budgets
./scripts/checksec.sh
./scripts/size-check.sh

# Optional: deterministic callgrind instruction counts (requires valgrind)
./scripts/bench-instructions.sh
```

The automated test suite validates:
- **Backend multi-target tests**: Cranelift object generation (`ELF`, `Mach-O`, `COFF`), `MemFlags`, hardware atomics, and `v128` SIMD for `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, and `win-arm64`.
- **Frontend unit & regression tests**: 64-bit object/array/string layout invariants, `Span<T>` GC bitmaps, 21-word bit-packed `RuntimeTypeTable` encoding, binary `NCIR\x02` serialization round-trips, `CompileTimeConstants` folding, demand-driven trimming, O(1) vtable emission, `EscapeAnalyzer` stack allocation, barrier elision, pay-for-play stack traces, hardware atomics, canonical shared generics (`__Canon`), and `Vector128<T>` SIMD lowering.
- **End-to-end native tests**: `HelloWorld` (+ `--emit-clif`), `GcStress` (`netwasm`, `compact`, `netwasmgen`), the 72-check `Features` suite (all 4 GCs), `Benchmarks` checksums, managed stack traces, true OS multithreading + recursive `Monitor` + concurrent STW GC (across `netwasm`, `netwasmgen`, `compact`), canonical shared generics, `Vector128<T>` SIMD, and upstream `System.Linq` via `.deps.json`.
- **CoreCLR differential oracle (`DifferentialOracleTests`)**: Builds IL once with `dotnet` and asserts identical exit code and byte-for-byte identical stdout between CoreCLR and NetCrane native executables.
- **Linux CI gates**: `scripts/checksec.sh` enforces PIE/NX/Full-RELRO/stripped binaries and `scripts/size-check.sh` enforces strict binary-size regression budgets.

### Syncing Upstream NetWasm (`CoreLib` & `collector/`)

NetCrane pins its vendored MIT/Apache-2.0 baseline in [`UPSTREAM_NETWASM.txt`](UPSTREAM_NETWASM.txt). To pull a newer NetWasm release (strictly allowlisted to `src/NetWasm.CoreLib/` and `src/NetWasm.Runtime/collector/`, never touching Community-licensed compiler/SDK files):

```bash
./scripts/sync-netwasm.sh v0.18.0 --dry-run
./scripts/sync-netwasm.sh v0.18.0
```

Changes to `runtime/netwasm/native_runtime.c` are reported rather than overwritten by default so NetCrane's OS multithreading and STW GC hooks stay intact for manual cherry-picking.

## Supported .NET Features

- **Type System & OOP**: Classes, inheritance, O(1) indexed virtual/interface dispatch (with devirtualization and guarded bimorphic sites), canonical shared generics (`__Canon`) + value-type monomorphization, explicit interface implementations, Default Interface Methods, static abstract/virtual generic math, `is`/`as`/`castclass`, `typeof(T)`/`GetType()`/`Type.Name`/`IsAssignableFrom`, `MemberwiseClone`.
- **Concurrency & Hardware SIMD**: True OS multithreading (`System.Threading.Thread`), hardware Cranelift atomics (`Interlocked.*`, `Volatile.Read`/`Write`), recursive `Monitor` (`lock`, `Monitor.Enter`/`Exit`/`TryEnter`/`Wait`/`Pulse`/`PulseAll`), TLS exceptions, cooperative STW multi-thread precise GC, and hardware 128-bit SIMD (`System.Runtime.Intrinsics.Vector128<T>` -> Cranelift `v128` SSE2+ / NEON).
- **Value Types & Memory**: Unmanaged structs (native Cranelift stack slots), ref-containing structs (native stack slots in safepoint-free methods; GC-traced mapped value frames via `value_frame_enter_mapped` across safepoints), stack-allocated non-escaping classes (`EscapeAnalyzer`), `Span<T>`, `ReadOnlySpan<T>`, `stackalloc`, `Nullable<T>` boxing/unboxing, `ValueTuple`, `decimal`, `Unsafe.*`, `MemoryMarshal.*`, `RuntimeHelpers.InitializeArray` & `CreateSpan<T>`.
- **BCL, Upstream Pure-IL & NuGet**: `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `StringBuilder`, `Array.Sort`, `Math`, `BitOperations`, `BitConverter`; resolves `.deps.json` NuGet packages and selectively loads upstream pure-IL .NET framework libraries (such as `System.Linq`) with `ExportedTypes` forwarding and generic `SZArrayHelper<T>` dispatch.
- **Exceptions & Stack Traces**: `try`/`catch`/`finally`/`fault`, C# exception filters (`when` / `endfilter`), `throw` / `rethrow`, thread-local cross-frame unwinding with exact root/value-frame rewind, runtime checks (`NullReferenceException`, `IndexOutOfRangeException`, `DivideByZeroException`, `InvalidCastException`, `OverflowException`), and pay-for-play managed stack traces (`ex.StackTrace`, `Environment.StackTrace`).
- **Delegates & GC**: Static, instance, virtual (`ldvirtftn`), closure-capturing, and multicast delegates (`+`/`-`); `GC.Collect`, `GC.CollectionCount`, `GC.GetTotalMemory`, `WeakReference`, `GCHandle`, `ConditionalWeakTable` (ephemerons), finalizers + `GC.SuppressFinalize` + `GC.WaitForPendingFinalizers`.
- **Native Platform**: `Console`, `Environment` (`GetCommandLineArgs`, `GetEnvironmentVariable`, `CurrentDirectory`, `Exit`), `DateTime.UtcNow`, `Stopwatch`, `Random.Shared`, and `System.IO.File` / `Directory` via `NativePosixPlatform` across Linux, macOS, and Windows.

## License Boundary

NetCrane is clean-room MIT-licensed compiler software. Only permissively licensed runtime/library components from NetWasm are vendored — **zero code** from NetWasm's Community-Licensed compiler (`NetWasm.Compiler*`) is included.

| Directory | Contents | License |
| --- | --- | --- |
| `src/` | NetCrane C# IL frontend & CLI (`netcrane`) | MIT |
| `backend/netcrane-codegen/` | Rust Cranelift codegen backend | MIT |
| `runtime/native/` | Cross-platform native OS shim & `_setjmp`/`_longjmp` EH unwind bridge | MIT |
| `runtime/netwasm/` | Vendored NetWasm C runtime & `collector/` (`NetWasmGC`, `Compact`, `NetWasmGen`, `Bump`) | MIT / Apache-2.0 |
| `corelib/NetWasm.CoreLib/` | Vendored NetWasm CoreLib + `NativePosixPlatform` (`#if NETCRANE`) | MIT |
| `tests/`, `samples/` | Automated unit/E2E test suite, feature suite, and benchmarks | MIT |

See [`LICENSE`](LICENSE) and [`THIRD-PARTY-NOTICES.TXT`](THIRD-PARTY-NOTICES.TXT) for complete notices.

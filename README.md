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
   │  • ECMA-335 IL & Metadata decoder (decoded IL cached)        │
   │  • CFG constant folding, dead-branch elimination &           │
   │    closed-world reachability + generic monomorphization      │
   │  • Closed-world virtual/interface devirtualization           │
   │  • Interprocedural safepoint analysis (NoGc call-graph)      │
   │  • Inline intrinsics, box peepholes & small-method inlining  │
   │  • Exact 64-bit object/struct/array layout & GC bitmaps      │
   │  • 21-word bit-packed RuntimeTypeTable encoder               │
   │  • SSA-with-safepoint-spill root frames & EH unwinding       │
   └────────────────────────────┬─────────────────────────────────┘
                                │  2. Binary NCIR (NCIR\x01;
                                │     optional JSON via --emit-ncir)
                                ▼
   ┌──────────────────────────────────────────────────────────────┐
   │  3. Rust Cranelift Backend  (backend/netcrane-codegen)       │
   │  • cranelift-codegen / frontend / module / object 0.138      │
   │  • Parallel per-function lowering & codegen (rayon)          │
   │  • Per-function & per-data object sections + --emit-clif     │
   │  • Targets Linux ELF, macOS Mach-O & Windows COFF (x64/arm64)│
   └────────────────────────────┬─────────────────────────────────┘
                                │  Native object (.o / .obj)
                                ▼
   ┌──────────────────────────────────────────────────────────────┐
   │  4. Native Runtime, Precise GCs & Link (clang)               │
   │  • libnetwasm-runtime.a  (MIT, NetWasm C runtime)            │
   │  • libgc.a               (Apache-2.0: netwasm / netwasmgen / │
   │                           compact / bump)                    │
   │  • libnetcrane-native.a  (MIT: Linux/macOS/Windows Console,  │
   │                           Clock, CSPRNG, Env, FS, _setjmp EH)│
   └────────────────────────────┬─────────────────────────────────┘
                                │
                                ▼
               Standalone Native Executable (ELF / Mach-O / PE)
```

1. **CLI & Compilation Driver (`src/NetCrane.Cli`, `src/NetCrane.Frontend`)**: Accepts a single `.cs` file (compiled via `dotnet build` against `NetWasm.CoreLib`), a `.csproj` (compiled with `dotnet build` so NuGet packages and project references are resolved automatically), or a prebuilt `.dll` assembly.
2. **NetWasm CoreLib (`corelib/NetWasm.CoreLib`)**: Vendored MIT-licensed .NET BCL compiled with `#if NETCRANE` to route `Console`, `Environment`, `DateTime`, `Stopwatch`, `Random`, and `System.IO` directly through `NativePosixPlatform` to native OS syscalls/APIs.
3. **Binary NCIR Interchange (`NCIR\x01`)**: A compact, strongly typed SSA/variable intermediate representation serialized directly from the C# frontend to the Rust backend (with optional human-readable JSON export via `--emit-ncir`).
4. **Cranelift Codegen Backend (`backend/netcrane-codegen`)**: A Rust binary powered by Cranelift `0.138` that lowers NCIR functions in parallel with `rayon` into native machine code for x86_64 and AArch64 across ELF, Mach-O, and COFF object formats.
5. **Native Runtime & Precise Collectors (`runtime/netwasm`, `runtime/native`)**: Four pluggable static GC libraries plus a portable C11 OS shim (`netcrane_native.c`) providing zero-overhead `_setjmp`/`_longjmp` exception unwinding and OS services on Linux, macOS, and Windows.

### Optimizations Applied

NetCrane applies both **AOT compiler optimizations** and **GC / runtime fast paths**:

- **Closed-World Trimming & CFG Constant Folding (`CompileTimeConstants`, `ReachabilityAnalyzer`)**: Evaluates compile-time constants (`Vector*.IsHardwareAccelerated`, `PlatformWorld.*`, `OperatingSystem.Is*`, `IntPtr.Size`, `GC.HasGenerations`, `RuntimeHelpers.IsReferenceOrContainsReferences<T>`, `Unsafe.SizeOf<T>`, `BitConverter.IsLittleEndian`, `typeof(T)` identity/assignability queries) and prunes provably unreachable basic blocks and exception regions identically during both reachability analysis and IR lowering.
- **Generic Monomorphization & Devirtualization**: Specializes all reachable generic types and methods; virtual and interface call sites with a single allocated concrete implementation in the closed world are devirtualized into direct calls.
- **Interprocedural Safepoint Analysis (`SafepointAnalyzer`)**: Runs an optimistic backward fixed-point analysis over the closed-world call graph to identify `NoGcMethods` guaranteed never to trigger GC on any returning path (including pure recursive cycles such as tree traversals). GC-free methods skip root-frame setup, root spilling, and mapped value frames completely.
- **SSA-with-Safepoint-Spill Root Tracking**: Managed object references live in Cranelift SSA registers across basic blocks and loops, spilling to shadow GC root slots only around live safepoints instead of keeping every local in memory.
- **Inline Intrinsics & Box Peepholes (`InlineIntrinsics`)**: Directly lowers hot BCL primitives (`Math`/`MathF`, `BitOperations`, `BitConverter`, `Unsafe.*`, `MemoryMarshal.*`, `Span<T>`/`ReadOnlySpan<T>`, `String`, `Array`) to Cranelift instructions, folds value-type `box` + `GetType`/`Equals`/interface sequences without heap allocation, and elides `EqualityComparer<T>.Default` indirection for primitive types.
- **Safepoint-Free Small-Method IL Inlining**: Recursively inlines small, GC-free helper methods (property accessors, comparers, value-type operators) directly during IL lowering.
- **Inline Bump Allocation Fast Paths**: For `netwasm`, `netwasmgen`, and `compact`, object allocation emits an inline bump-pointer check against the active size-class run or nursery cursor right in Cranelift IR, invoking the C allocator only when a run is exhausted.
- **Inline Shadow Root-Frame & Generational Write-Barrier Fast Paths**: Root-frame push/pop and `netwasmgen` card-table write barriers execute inline in Cranelift IR without C call overhead on the fast path, paired with tuned nursery and heap-growth thresholds.
- **Parallel Codegen & Linker Dead-Stripping**: Cranelift compiles functions concurrently across CPU cores via `rayon`, emitting per-function and per-data sections stripped at link time (`-Wl,--gc-sections` on Linux, `-Wl,-dead_strip` on macOS).

## Benchmarks vs .NET 10 NativeAOT

Measured head-to-head on Linux x86_64 comparing **NetCrane** (`--opt speed`, stripped standalone ELF) against **`.NET 10 NativeAOT`** (`PublishAot=true`, `StripSymbols=true`, `linux-x64`, `--no-restore`).

### Compile Time, Startup Latency & Executable Size

| Sample / Mode | Compile Time | Startup / Run Time | Stripped Size |
| --- | ---: | ---: | ---: |
| **HelloWorld** — NetCrane `.dll` (`netwasm`, `speed`) | **2.25 s** | **3.11 ms** (20-run avg) | **486 KB** (597 KB raw) |
| **HelloWorld** — NetCrane `.cs` (`netwasm`, incl. Roslyn) | **4.29 s** | **3.37 ms** (20-run avg) | **486 KB** |
| **HelloWorld** — NativeAOT (`Speed`) | 6.33 s | 9.32 ms (20-run avg) | 1,377 KB |
| **HelloWorld** — NativeAOT (`Size` + Invariant + NoStack) | 4.83 s | 4.49 ms (20-run avg) | 984 KB |
| **Features (72 checks)** — NetCrane `.dll` (`netwasm`) | **3.58 s** | **4.4 ms** (5-run avg) | **1,522 KB** |
| **Features (72 checks)** — NativeAOT (`Speed`) | 6.88 s | 14.4 ms (5-run avg) | 1,873 KB |
| **GcStress** — NetCrane `.dll` (`netwasm` / `compact`) | **1.69 s** / **1.82 s** | **23.1 ms** / **14.4 ms** | **446 KB** / **442 KB** |
| **GcStress** — NativeAOT (`Speed`) | 6.95 s | 28.3 ms | 1,377 KB |

### Compute & GC Benchmark Suite (`samples/Benchmarks`, warm median of 3 runs)

| Metric / Workload | NativeAOT (`Speed`) | NetCrane (`netwasmgen`) | NetCrane (`netwasm`) | NetCrane (`compact`) | NetCrane (`bump`) |
| --- | ---: | ---: | ---: | ---: | ---: |
| **Compile time (`.dll` / AOT publish)** | 6.31 s | 2.39 s | 2.42 s | **2.36 s** | 2.51 s |
| **Executable size (stripped)** | 1,401 KB | 692 KB | 668 KB | 668 KB | **648 KB** |
| **BinaryTrees (depth 14, GC)** | 83 ms (6 GCs) | **67 ms** (6 GCs) | 73 ms (6 GCs) | 85 ms (20 GCs) | 145 ms (0 GCs) |
| **Sieve of Eratosthenes (2M)** | **13 ms** | 17 ms | 17 ms | 17 ms | 20 ms |
| **Array.Sort (200k ints)** | 29 ms | **22 ms** | 24 ms | 24 ms | 23 ms |
| **N-Body physics (1M steps)** | **132 ms** | 144 ms | 144 ms | 142 ms | 156 ms |
| **Dictionary\<int,int\> (100k)** | **8 ms** | 15 ms | 15 ms | 15 ms | 14 ms |
| **Total wall time** | 281.5 ms | **274.2 ms** | 283.2 ms | 291.2 ms | 372.5 ms |

All workloads produce bit-for-bit identical checksums (`treeCheck=3156655`, `primes=148933`, `sortCheck=-750438`, `energy=-0.169086185`, `dictSum=34999950000`) across NativeAOT and every NetCrane GC backend.

## CLI Usage

### Using Prebuilt Release Binaries

Download the archive for your platform (`linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, or `win-arm64`) from [GitHub Releases](https://github.com/sebastienros/netcrane/releases) and extract it. Each archive bundles `netcrane`, `netcrane-codegen`, `corelib/NetWasm.CoreLib.dll`, and the prebuilt static GC libraries (`runtime/prebuilt/`). Ensure `clang` is available on your `PATH` for native linking (plus the `.NET 10` SDK when compiling `.cs` or `.csproj` sources directly).

### Examples

```bash
# Compile a standalone C# file (default GC: netwasm, opt: speed)
netcrane samples/HelloWorld/Program.cs -o ./hello
./hello

# Compile a .csproj (resolves NuGet PackageReferences & ProjectReferences automatically)
netcrane path/to/MyApp.csproj -o ./myapp

# Compile a prebuilt .NET assembly (.dll) with extra assembly references
netcrane MyApp.dll -r MyLibrary.dll -o ./myapp

# Select GC backend: netwasm | netwasmgen | compact | bump
netcrane samples/Benchmarks/Program.cs --gc netwasmgen --opt speed -o ./bench_gen
netcrane samples/GcStress/Program.cs --gc compact -o ./gcstress_compact

# Inspect emitted Cranelift IR (CLIF) or NCIR (binary or .json)
netcrane samples/HelloWorld/Program.cs -o ./hello --emit-clif ./hello.clif --emit-ncir ./hello.ncir.json -v
```

### Options Reference

| Option | Description | Default |
| --- | --- | --- |
| `<input>` | Input `.cs`, `.csproj`, or `.dll` file | *(required)* |
| `-o, --output <path>` | Output native executable path (`.exe` appended automatically on Windows) | Input stem in current directory |
| `--gc <kind>` | Garbage collector: `netwasm` (precise mark-sweep), `netwasmgen` (generational mark-sweep), `compact` (size-first mark-sweep), or `bump` (arena) | `netwasm` |
| `--opt <level>` | Cranelift optimization level: `none`, `speed`, `speed_and_size` | `speed` |
| `-r, --reference <dll>` | Additional `.dll` assembly reference (repeatable) | — |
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
- **Linux**: `sudo apt-get install clang` (or distro equivalent)
- **macOS**: Xcode Command Line Tools (`xcode-select --install`)
- **Windows**: Visual Studio C++ Build Tools (with LLVM/Clang component or standalone LLVM on `PATH`) and Git Bash (`bash`)

### Build Steps

```bash
# 1. Build the native C runtime + all 4 Precise GC static libraries
./runtime/build-runtime.sh

# 2. Build NetWasm.CoreLib with NativePosixPlatform enabled
dotnet build corelib/NetWasm.CoreLib/NetWasm.CoreLib.csproj -c Release

# 3. Build the Rust Cranelift codegen backend
cargo build --release --manifest-path backend/netcrane-codegen/Cargo.toml

# 4. Build the NetCrane frontend, CLI, and test projects
dotnet build NetCrane.sln -c Release
```

### Running Tests

```bash
# Rust Cranelift backend unit tests (verifies ELF/Mach-O/COFF emission across all 6 release targets)
cargo test --manifest-path backend/netcrane-codegen/Cargo.toml

# .NET frontend unit tests + end-to-end native compile-and-run suite across all 4 GCs
dotnet test NetCrane.sln -c Release
```

The automated test suite validates:
- **Backend multi-target tests**: Cranelift object generation (`ELF`, `Mach-O`, `COFF`) for `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, `win-x64`, and `win-arm64`.
- **Frontend unit & regression tests**: 64-bit object/array/string layout invariants, `Span<T>` GC reference bitmaps, 21-word bit-packed `RuntimeTypeTable` encoding, JSON & binary `NCIR\x01` serialization round-trips, `CompileTimeConstants` folding, closed-world dead-branch trimming bounds, and interprocedural `SafepointAnalyzer` (`NoGcMethods`) precision/soundness.
- **End-to-end native tests**: Compiles and executes `HelloWorld` (+ `--emit-clif` verification), `GcStress` (`netwasm`, `compact`, `netwasmgen`), the 72-check `Features` suite (all 4 GCs), and `Benchmarks` checksums (`compact`, `netwasmgen`).

## Supported .NET Features

- **Type System & OOP**: Classes, inheritance, abstract/virtual/interface dispatch (with closed-world devirtualization), explicit interface implementations, Default Interface Methods, static abstract/virtual generic math, `is`/`as`/`castclass`, `typeof(T)`/`GetType()`/`Type.Name`/`IsAssignableFrom`, `MemberwiseClone`.
- **Value Types & Memory**: Unmanaged structs (native Cranelift stack slots), ref-containing structs (native stack slots in safepoint-free methods; GC-traced mapped value frames via `value_frame_enter_mapped` across safepoints), `Span<T>`, `ReadOnlySpan<T>`, `stackalloc`, `Nullable<T>` boxing/unboxing, `ValueTuple`, `decimal`, `Unsafe.*`, `MemoryMarshal.*`, `RuntimeHelpers.InitializeArray` & `CreateSpan<T>`.
- **BCL & NuGet**: `List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Queue<T>`, `StringBuilder`, `Array.Sort`, `Math`, `BitOperations`, `BitConverter`; supports pure-IL NuGet packages targeting standard .NET APIs via `.csproj` builds.
- **Exceptions**: `try`/`catch`/`finally`/`fault`, C# exception filters (`when` / `endfilter`), `throw` / `rethrow`, cross-frame unwinding with exact root/value-frame rewind, runtime checks (`NullReferenceException`, `IndexOutOfRangeException`, `DivideByZeroException`, `InvalidCastException`, `OverflowException`).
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

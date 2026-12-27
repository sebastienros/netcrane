// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using NetCrane.Frontend.Analysis;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;

namespace NetCrane.Frontend;

public sealed class CompileOptions
{
    public required string InputAssemblyPath { get; init; }
    public required string CoreLibPath { get; init; }
    public required string OutputPath { get; init; }
    public required string CodegenBinaryPath { get; init; }
    public required string RuntimePrebuiltRoot { get; init; }
    public GcKind Gc { get; init; } = GcKind.NetWasm;
    public string OptLevel { get; init; } = "speed";
    public string? EmitClifPath { get; init; }
    public string? EmitNcirPath { get; init; }
    public bool Verbose { get; init; }
    public bool KeepSymbols { get; init; }
    public List<string> ExtraAssemblies { get; } = new();
}

public sealed record CompileReport(
    int ReachableTypes,
    int AllocatedTypes,
    int ReachableMethods,
    int EmittedFunctions,
    int StringLiterals,
    long OutputBytes,
    TimeSpan FrontendTime,
    TimeSpan CraneliftTime,
    TimeSpan LinkTime);

public static class CompilerDriver
{
    private static readonly Lazy<bool> HasLld = new(DetectLld);

    private static bool DetectLld()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var psi = new ProcessStartInfo("ld.lld", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(2000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private sealed record FrontendSummary(
        int ReachableTypes,
        int AllocatedTypes,
        int ReachableMethods,
        int EmittedFunctions,
        int StringLiterals,
        string? SharedFrameworkDir,
        List<string> ReferencedPInvokeModules,
        TimeSpan FrontendTime);

    private static FrontendSummary RunFrontend(CompileOptions options, string workDir, string ncirPath)
    {
        var swFront = Stopwatch.StartNew();

        using var universe = new AssemblyUniverse();
        universe.Load(options.CoreLibPath, options.InputAssemblyPath, options.ExtraAssemblies);

        var entryPoint = universe.ResolveEntryPoint();
        var layoutEngine = new TargetLayoutEngine(universe);
        var analyzer = new ReachabilityAnalyzer(universe, layoutEngine, options.Gc);
        var swPhase = Stopwatch.StartNew();
        var world = analyzer.Analyze(entryPoint);
        if (options.Verbose)
            Console.Error.WriteLine($"[netcrane] Reachability: {world.ReachableTypes.Count} types ({world.AllocatedTypes.Count} alloc), {world.ReachableMethods.Count} methods, {world.VirtualCallTargets.Count} vcalls ({swPhase.ElapsedMilliseconds} ms)");

        swPhase.Restart();
        var typeTable = RuntimeTypeTableBuilder.Build(universe, layoutEngine, world.ReachableTypes);
        if (options.Verbose)
            Console.Error.WriteLine($"[netcrane] TypeTable: {typeTable.Capacity} types, {typeTable.TableBytes.Length:N0} B ({swPhase.ElapsedMilliseconds} ms)");

        swPhase.Restart();
        var ctx = new CompilationContext(universe, world, layoutEngine, typeTable, options.Gc, options.OptLevel);
        if (options.Verbose)
            Console.Error.WriteLine($"[netcrane] Context (NoGc={ctx.NoGcMethods.Count}, CanonGroups={ctx.CanonicalGenerics.Groups.Count}, Dedup={ctx.CanonicalGenerics.DeduplicatedMethodCount}) ({swPhase.ElapsedMilliseconds} ms)");

        FileStream? funcStream = null;
        try
        {
            bool wantJson = !string.IsNullOrEmpty(options.EmitNcirPath) &&
                options.EmitNcirPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

            if (!wantJson)
            {
                funcStream = File.Create(Path.Combine(workDir, "funcs.ncir.tmp"));
                ctx.Module.EnableFunctionStreaming(funcStream);
            }

            swPhase.Restart();
            int lowered = 0;
            foreach (var method in world.ReachableMethods)
            {
                MethodLowerer.LowerMethod(ctx, method);
                lowered++;
                if (funcStream is not null && lowered % 1024 == 0)
                    ctx.Module.FlushFunctions();
                if (options.Verbose && lowered % 25000 == 0)
                    Console.Error.WriteLine($"[netcrane] Lowered {lowered}/{world.ReachableMethods.Count} methods ({swPhase.ElapsedMilliseconds} ms)...");
            }
            if (options.Verbose)
                Console.Error.WriteLine($"[netcrane] Lowered all {lowered} methods -> {ctx.Module.TotalFunctionCount} NCIR funcs ({swPhase.ElapsedMilliseconds} ms)");

            swPhase.Restart();
            ctx.EmitGlobalTablesAndStartup();
            if (options.Verbose)
                Console.Error.WriteLine($"[netcrane] Global tables & startup ({swPhase.ElapsedMilliseconds} ms)");

            swPhase.Restart();
            using (var fs = File.Create(ncirPath))
            {
                ctx.Module.WriteBinary(fs);
            }
            funcStream?.Dispose();
            funcStream = null;
            if (options.Verbose)
                Console.Error.WriteLine($"[netcrane] Wrote NCIR {new FileInfo(ncirPath).Length:N0} B ({swPhase.ElapsedMilliseconds} ms)");
            if (!string.IsNullOrEmpty(options.EmitNcirPath))
            {
                string emitFull = Path.GetFullPath(options.EmitNcirPath);
                Directory.CreateDirectory(Path.GetDirectoryName(emitFull)!);
                if (wantJson)
                {
                    using var efs = File.Create(emitFull);
                    ctx.Module.WriteJson(efs);
                }
                else
                {
                    File.Copy(ncirPath, emitFull, overwrite: true);
                }
            }
            swFront.Stop();

            int emittedFunctions = ctx.Module.TotalFunctionCount;
            if (options.Verbose)
            {
                Console.Error.WriteLine(
                    $"[netcrane] Frontend: {world.ReachableTypes.Count} types ({world.AllocatedTypes.Count} allocated), " +
                    $"{world.ReachableMethods.Count} methods -> {emittedFunctions} NCIR functions, " +
                    $"{world.StringLiterals.Count} strings ({swFront.ElapsedMilliseconds} ms)");
            }

            return new FrontendSummary(
                world.ReachableTypes.Count,
                world.AllocatedTypes.Count,
                world.ReachableMethods.Count,
                emittedFunctions,
                world.StringLiterals.Count,
                universe.SharedFrameworkDir,
                ctx.ReferencedPInvokeModules.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                swFront.Elapsed);
        }
        finally
        {
            try { funcStream?.Dispose(); } catch { }
            try { File.Delete(Path.Combine(workDir, "funcs.ncir.tmp")); } catch { }
        }
    }

    public static CompileReport Compile(CompileOptions options)
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"netcrane-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            string ncirPath = Path.Combine(workDir, "module.ncir");
            var front = RunFrontend(options, workDir, ncirPath);

            // Release frontend object graphs before launching the Rust Cranelift codegen backend
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();

            // Step 2: Run Rust Cranelift codegen backend (NCIR -> CLIF -> native object)
            var swClif = Stopwatch.StartNew();
            string objPath = Path.Combine(workDir, OperatingSystem.IsWindows() ? "app.obj" : "app.o");
            var cgArgs = new List<string> { ncirPath, "-o", objPath, "--opt", options.OptLevel };
            if (!string.IsNullOrEmpty(options.EmitClifPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.EmitClifPath))!);
                cgArgs.Add("--emit-clif");
                cgArgs.Add(options.EmitClifPath);
            }
            RunTool(options.CodegenBinaryPath, cgArgs, "netcrane-codegen");
            swClif.Stop();

            if (options.Verbose)
            {
                Console.Error.WriteLine($"[netcrane] Cranelift codegen: {new FileInfo(objPath).Length:N0} B object ({swClif.ElapsedMilliseconds} ms)");
            }

            // Step 3: Link native object + NetWasm Runtime + Precise GC + Native shim -> executable!
            var swLink = Stopwatch.StartNew();
            string gcDirName = options.Gc switch
            {
                GcKind.Compact => "compact",
                GcKind.NetWasm => "netwasm",
                GcKind.NetWasmGen => "netwasmgen",
                GcKind.Bump => "bump",
                _ => "netwasm"
            };
            string gcDir = Path.Combine(options.RuntimePrebuiltRoot, gcDirName);
            string libRt = Path.Combine(gcDir, "libnetwasm-runtime.a");
            string libGc = Path.Combine(gcDir, "libgc.a");
            string libNative = Path.Combine(gcDir, "libnetcrane-native.a");

            string outFull = Path.GetFullPath(options.OutputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outFull)!);

            List<string> linkArgs;
            if (OperatingSystem.IsMacOS())
            {
                linkArgs = new List<string>
                {
                    "-Wl,-dead_strip"
                };
                if (!options.KeepSymbols)
                {
                    linkArgs.Add("-Wl,-S");
                }
                linkArgs.AddRange(new[]
                {
                    objPath,
                    libRt,
                    libGc,
                    libNative,
                    "-lm",
                    "-o", outFull
                });
            }
            else if (OperatingSystem.IsWindows())
            {
                linkArgs = new List<string>
                {
                    "-Wl,/OPT:REF",
                    "-Wl,/OPT:ICF",
                    objPath,
                    libRt,
                    libGc,
                    libNative,
                    "-lbcrypt",
                    "-o", outFull
                };
            }
            else
            {
                linkArgs = new List<string>
                {
                    "-Wl,--gc-sections",
                    "-Wl,-z,relro,-z,now",
                    "-Wl,-z,noexecstack"
                };
                if (!options.KeepSymbols)
                {
                    linkArgs.Add("-Wl,-s");
                }
                if (HasLld.Value)
                {
                    linkArgs.Add("-fuse-ld=lld");
                    linkArgs.Add("-Wl,--icf=safe");
                    linkArgs.Add("-Wl,-z,pack-relative-relocs");
                }
                if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64)
                {
                    linkArgs.Add("-Wl,-z,common-page-size=4096");
                }
                linkArgs.AddRange(new[]
                {
                    objPath,
                    "-Wl,--start-group",
                    libRt,
                    libGc,
                    libNative,
                    "-Wl,--end-group"
                });

                // Auto-link .NET shared framework native PAL libraries (libSystem.Native.so, OpenSsl, Compression, etc.) when referenced by P/Invokes
                if (!string.IsNullOrEmpty(front.SharedFrameworkDir) && front.ReferencedPInvokeModules.Count > 0)
                {
                    var extraPalLibs = new List<string>();
                    foreach (var mod in front.ReferencedPInvokeModules)
                    {
                        if (mod.Equals("libc", StringComparison.OrdinalIgnoreCase) ||
                            mod.Equals("libm", StringComparison.OrdinalIgnoreCase) ||
                            mod.Equals("netcrane_native", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string baseName = mod.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ? mod : mod + ".so";
                        string candidate = Path.Combine(front.SharedFrameworkDir, baseName);
                        if (!File.Exists(candidate) && !baseName.StartsWith("lib", StringComparison.OrdinalIgnoreCase))
                            candidate = Path.Combine(front.SharedFrameworkDir, "lib" + baseName);
                        if (File.Exists(candidate))
                            extraPalLibs.Add(candidate);
                    }
                    if (extraPalLibs.Count > 0)
                    {
                        linkArgs.Add($"-Wl,-rpath,{front.SharedFrameworkDir}");
                        if (!HasLld.Value)
                        {
                            linkArgs.Add("-Wl,--copy-dt-needed-entries");
                        }
                        linkArgs.AddRange(extraPalLibs);
                        linkArgs.AddRange(ResolveTransitivePalLibs(extraPalLibs));
                    }
                }

                linkArgs.AddRange(new[]
                {
                    "-lm",
                    "-lpthread",
                    "-o", outFull
                });
            }
            RunTool("clang", linkArgs, "clang link");
            swLink.Stop();

            long outBytes = new FileInfo(outFull).Length;
            if (options.Verbose)
            {
                Console.Error.WriteLine($"[netcrane] Linked native binary: {outFull} ({outBytes:N0} B, link {swLink.ElapsedMilliseconds} ms)");
            }

            return new CompileReport(
                front.ReachableTypes,
                front.AllocatedTypes,
                front.ReachableMethods,
                front.EmittedFunctions,
                front.StringLiterals,
                outBytes,
                front.FrontendTime,
                swClif.Elapsed,
                swLink.Elapsed);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    public static void RunTool(string exe, IReadOnlyList<string> args, string label)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (string.Equals(exe, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment.Remove("Platform");
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {label} ({exe})");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"{label} failed (exit {proc.ExitCode}):\n{stderr}\n{stdout}");
        }
    }

    private static List<string> ResolveTransitivePalLibs(List<string> palLibs)
    {
        var seen = new HashSet<string>(palLibs, StringComparer.Ordinal);
        var result = new List<string>();
        try
        {
            var psi = new ProcessStartInfo("ldd")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var lib in palLibs) psi.ArgumentList.Add(lib);
            using var proc = Process.Start(psi);
            if (proc is null) return result;
            string stdout = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(5000);
            foreach (var line in stdout.Split('\n'))
            {
                int arrow = line.IndexOf("=>", StringComparison.Ordinal);
                if (arrow < 0) continue;
                int paren = line.IndexOf('(', arrow + 2);
                string path = (paren > arrow ? line.Substring(arrow + 2, paren - arrow - 2) : line.Substring(arrow + 2)).Trim();
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                string fileName = Path.GetFileName(path);
                if (fileName.StartsWith("libc.so", StringComparison.Ordinal) ||
                    fileName.StartsWith("libm.so", StringComparison.Ordinal) ||
                    fileName.StartsWith("libpthread.so", StringComparison.Ordinal) ||
                    fileName.StartsWith("libdl.so", StringComparison.Ordinal) ||
                    fileName.StartsWith("librt.so", StringComparison.Ordinal) ||
                    fileName.StartsWith("ld-linux", StringComparison.Ordinal))
                    continue;
                if (seen.Add(path))
                    result.Add(path);
            }
        }
        catch
        {
            // Best-effort; --copy-dt-needed-entries covers GNU ld fallback
        }
        return result;
    }
}

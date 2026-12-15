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

    public static CompileReport Compile(CompileOptions options)
    {
        var swTotal = Stopwatch.StartNew();
        var swFront = Stopwatch.StartNew();

        using var universe = new AssemblyUniverse();
        universe.Load(options.CoreLibPath, options.InputAssemblyPath, options.ExtraAssemblies);

        var entryPoint = universe.ResolveEntryPoint();
        var layoutEngine = new TargetLayoutEngine(universe);
        var analyzer = new ReachabilityAnalyzer(universe, layoutEngine, options.Gc);
        var world = analyzer.Analyze(entryPoint);

        var typeTable = RuntimeTypeTableBuilder.Build(universe, layoutEngine, world.ReachableTypes);

        var ctx = new CompilationContext(universe, world, layoutEngine, typeTable, options.Gc, options.OptLevel);

        foreach (var method in world.ReachableMethods)
        {
            MethodLowerer.LowerMethod(ctx, method);
        }

        ctx.EmitGlobalTablesAndStartup();

        string workDir = Path.Combine(Path.GetTempPath(), $"netcrane-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            string ncirPath = Path.Combine(workDir, "module.ncir");
            using (var fs = File.Create(ncirPath))
            {
                ctx.Module.WriteBinary(fs);
            }
            if (!string.IsNullOrEmpty(options.EmitNcirPath))
            {
                string emitFull = Path.GetFullPath(options.EmitNcirPath);
                Directory.CreateDirectory(Path.GetDirectoryName(emitFull)!);
                using var efs = File.Create(emitFull);
                if (emitFull.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    ctx.Module.WriteJson(efs);
                else
                    ctx.Module.WriteBinary(efs);
            }
            swFront.Stop();

            if (options.Verbose)
            {
                Console.Error.WriteLine(
                    $"[netcrane] Frontend: {world.ReachableTypes.Count} types ({world.AllocatedTypes.Count} allocated), " +
                    $"{world.ReachableMethods.Count} methods -> {ctx.Module.Functions.Count} NCIR functions, " +
                    $"{world.StringLiterals.Count} strings ({swFront.ElapsedMilliseconds} ms)");
            }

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
                    "-Wl,--end-group",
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
                world.ReachableTypes.Count,
                world.AllocatedTypes.Count,
                world.ReachableMethods.Count,
                ctx.Module.Functions.Count,
                world.StringLiterals.Count,
                outBytes,
                swFront.Elapsed,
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
}

// Copyright (c) 2026 NetCrane contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using NetCrane.Frontend;
using NetCrane.Frontend.Lowering;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    PrintHelp();
    return 0;
}

if (args[0] is "--version" or "-V")
{
    var ver = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
        ?? "0.1.0";
    Console.WriteLine($"netcrane {ver}");
    return 0;
}

string command = args[0];
int idx = command is "build" or "compile" ? 1 : 0;

string? input = null;
string? output = null;
string? coreLibPath = null;
string? codegenPath = null;
string? runtimeRoot = null;
string? emitClif = null;
string? emitNcir = null;
string opt = "speed";
GcKind gc = GcKind.NetWasm;
bool verbose = false;
bool keepSymbols = false;
var extraDlls = new List<string>();

while (idx < args.Length)
{
    switch (args[idx])
    {
        case "-o": case "--output":
            output = args[++idx]; break;
        case "--gc":
            gc = args[++idx].ToLowerInvariant() switch
            {
                "compact" => GcKind.Compact,
                "netwasm" => GcKind.NetWasm,
                "netwasmgen" or "gen" => GcKind.NetWasmGen,
                "bump" => GcKind.Bump,
                var other => throw new ArgumentException($"Unknown GC '{other}' (expected compact|netwasm|netwasmgen|bump)")
            };
            break;
        case "--opt":
            opt = args[++idx]; break;
        case "--corelib":
            coreLibPath = args[++idx]; break;
        case "--codegen":
            codegenPath = args[++idx]; break;
        case "--runtime-root":
            runtimeRoot = args[++idx]; break;
        case "--emit-clif":
            emitClif = args[++idx]; break;
        case "--emit-ncir":
            emitNcir = args[++idx]; break;
        case "-r": case "--reference":
            extraDlls.Add(args[++idx]); break;
        case "-v": case "--verbose":
            verbose = true; break;
        case "--keep-symbols":
            keepSymbols = true; break;
        default:
            if (args[idx].StartsWith('-'))
                throw new ArgumentException($"Unknown flag: {args[idx]}");
            input = args[idx];
            break;
    }
    idx++;
}

if (string.IsNullOrEmpty(input))
{
    Console.Error.WriteLine("Error: missing input .dll, .csproj, or .cs file.");
    return 2;
}

string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
string baseDir = AppContext.BaseDirectory;
string repoRoot = FindRepoRoot();

coreLibPath ??= FirstExisting(
    Path.Combine(baseDir, "corelib", "NetWasm.CoreLib.dll"),
    Path.Combine(repoRoot, "corelib", "NetWasm.CoreLib", "bin", "Release", "net10.0", "NetWasm.CoreLib.dll"));

codegenPath ??= FirstExisting(
    Path.Combine(baseDir, "netcrane-codegen" + exeExt),
    Path.Combine(repoRoot, "backend", "netcrane-codegen", "target", "release", "netcrane-codegen" + exeExt));

runtimeRoot ??= FirstExistingDir(
    Path.Combine(baseDir, "runtime", "prebuilt"),
    Path.Combine(repoRoot, "runtime", "prebuilt"));

string inputFull = Path.GetFullPath(input);
string assemblyPath = inputFull;
string? tempBuildDir = null;

try
{
    // If input is a .cs file, compile it directly against NetWasm.CoreLib using Roslyn via dotnet build!
    if (inputFull.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
    {
        tempBuildDir = Path.Combine(Path.GetTempPath(), $"netcrane-cs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBuildDir);
        string asmName = Path.GetFileNameWithoutExtension(inputFull);
        string csprojPath = Path.Combine(tempBuildDir, $"{asmName}.csproj");
        File.WriteAllText(csprojPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <UseAppHost>false</UseAppHost>
                <TargetFramework>net10.0</TargetFramework>
                <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                <NoStandardLibraries>true</NoStandardLibraries>
                <NoStdLib>true</NoStdLib>
                <ImplicitUsings>disable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
                <GenerateTargetFrameworkAttribute>false</GenerateTargetFrameworkAttribute>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="{inputFull}" />
                <Reference Include="{coreLibPath}" />
              </ItemGroup>
            </Project>
            """);
        CompilerDriver.RunTool("dotnet", new[] { "build", csprojPath, "-c", "Release", "-v", "quiet" }, "dotnet build");
        assemblyPath = Path.Combine(tempBuildDir, "bin", "Release", "net10.0", $"{asmName}.dll");
    }
    else if (inputFull.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
    {
        CompilerDriver.RunTool("dotnet", new[] { "build", inputFull, "-c", "Release", "-v", "quiet" }, "dotnet build");
        string projDir = Path.GetDirectoryName(inputFull)!;
        string asmName = Path.GetFileNameWithoutExtension(inputFull);
        assemblyPath = Path.Combine(projDir, "bin", "Release", "net10.0", $"{asmName}.dll");
    }

    output ??= Path.Combine(Environment.CurrentDirectory, Path.GetFileNameWithoutExtension(assemblyPath) + exeExt);
    if (OperatingSystem.IsWindows() && !output.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
    {
        output += ".exe";
    }

    var opts = new CompileOptions
    {
        InputAssemblyPath = assemblyPath,
        CoreLibPath = coreLibPath,
        OutputPath = output,
        CodegenBinaryPath = codegenPath,
        RuntimePrebuiltRoot = runtimeRoot,
        Gc = gc,
        OptLevel = opt,
        EmitClifPath = emitClif,
        EmitNcirPath = emitNcir,
        Verbose = verbose,
        KeepSymbols = keepSymbols
    };
    opts.ExtraAssemblies.AddRange(extraDlls);

    var report = CompilerDriver.Compile(opts);
    Console.WriteLine(
        $"Built {Path.GetFullPath(output)} ({report.OutputBytes:N0} B) " +
        $"[{gc}, {report.ReachableMethods} methods -> {report.EmittedFunctions} CLIF funcs, " +
        $"frontend {report.FrontendTime.TotalMilliseconds:F0}ms + cranelift {report.CraneliftTime.TotalMilliseconds:F0}ms + link {report.LinkTime.TotalMilliseconds:F0}ms]");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    if (verbose) Console.Error.WriteLine(ex.StackTrace);
    return 1;
}
finally
{
    if (tempBuildDir is not null)
    {
        try { Directory.Delete(tempBuildDir, recursive: true); } catch { }
    }
}

static string FirstExisting(params string[] candidates)
{
    foreach (var c in candidates)
    {
        if (File.Exists(c)) return c;
    }
    return candidates[^1];
}

static string FirstExistingDir(params string[] candidates)
{
    foreach (var c in candidates)
    {
        if (Directory.Exists(c)) return c;
    }
    return candidates[^1];
}

static string FindRepoRoot()
{
    string? cur = AppContext.BaseDirectory;
    while (!string.IsNullOrEmpty(cur))
    {
        if (Directory.Exists(Path.Combine(cur, "runtime", "prebuilt")) &&
            Directory.Exists(Path.Combine(cur, "corelib", "NetWasm.CoreLib")))
            return cur;
        cur = Directory.GetParent(cur)?.FullName;
    }
    return Environment.CurrentDirectory;
}

static void PrintHelp()
{
    Console.WriteLine("""
        NetCrane — Direct .NET IL -> Cranelift IR (CLIF) -> Native compiler
        Reusing NetWasm's MIT/Apache-2.0 CoreLib, Runtime, and Precise GC.

        Usage:
          netcrane build <app.cs|app.csproj|app.dll> -o <output-exe> [options]

        Options:
          --gc <compact|netwasm|netwasmgen|bump>  Select Precise GC (default: netwasm)
          --opt <O0|O2|O3|Oz>                     Cranelift optimization level (default: speed)
          --emit-clif <file.clif>                 Dump generated Cranelift IR (CLIF)
          --emit-ncir <file.json|.ncir>           Dump intermediate NetCrane IR
          --corelib <path>                        Path to NetWasm.CoreLib.dll
          --codegen <path>                        Path to netcrane-codegen binary
          --runtime-root <dir>                    Path to prebuilt runtime/GC archives
          -r, --reference <dll>                   Additional managed assembly
          --keep-symbols                          Keep symbol table (do not strip output binary)
          -v, --verbose                           Verbose build stats
          -V, --version                           Print compiler version
        """);
}

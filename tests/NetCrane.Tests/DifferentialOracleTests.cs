using System.Diagnostics;
using Xunit;

namespace NetCrane.Tests;

/// <summary>
/// Differential oracle tests: compile the exact same C# source to IL once, run on CoreCLR (<c>dotnet</c>),
/// compile with NetCrane to a native executable, and assert identical exit code and byte-for-byte stdout.
/// </summary>
public class DifferentialOracleTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "runtime", "build-runtime.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate NetCrane repository root");
    }

    private static string ResolveCliPath(string root)
    {
        string exeName = OperatingSystem.IsWindows() ? "netcrane.exe" : "netcrane";
        string rel = Path.Combine(root, "src", "NetCrane.Cli", "bin", "Release", "net10.0", exeName);
        if (File.Exists(rel)) return rel;
        string dbg = Path.Combine(root, "src", "NetCrane.Cli", "bin", "Debug", "net10.0", exeName);
        if (File.Exists(dbg)) return dbg;
        throw new FileNotFoundException($"Could not locate built netcrane CLI at {rel} or {dbg}");
    }

    private static (int ExitCode, string StdOut, string StdErr) Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string stdout = p.StandardOutput.ReadToEnd();
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, stdout, stderr);
    }

    private static string NormalizeLineEndings(string s) => s.Replace("\r\n", "\n");

    private static void AssertMatchesDotNet(string testName, string sourceCode, string[] runArgs, string gc = "netwasmgen")
    {
        string root = FindRepoRoot();
        string cli = ResolveCliPath(root);
        string tmpDir = Path.Combine(Path.GetTempPath(), $"netcrane_diff_{testName}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string csprojPath = Path.Combine(tmpDir, $"{testName}.csproj");
            string srcPath = Path.Combine(tmpDir, "Program.cs");
            string nativeBin = Path.Combine(tmpDir, OperatingSystem.IsWindows() ? $"{testName}.exe" : testName);

            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(srcPath, sourceCode);

            // 1. Build once with standard .NET 10 SDK
            var (brc, bOut, bErr) = Run("dotnet", "build", csprojPath, "-c", "Release", "-v", "quiet");
            Assert.True(brc == 0, $"dotnet build failed ({brc}):\n{bOut}\n{bErr}");
            string managedDll = Path.Combine(tmpDir, "bin", "Release", "net10.0", $"{testName}.dll");
            Assert.True(File.Exists(managedDll), $"Missing built assembly {managedDll}");

            // 2. Run on CoreCLR reference oracle
            var dotnetArgs = new List<string> { managedDll };
            dotnetArgs.AddRange(runArgs);
            var (refRc, refOut, refErr) = Run("dotnet", dotnetArgs.ToArray());

            // 3. Compile the exact same IL assembly with NetCrane
            var (crc, cOut, cErr) = Run(cli, managedDll, "--gc", gc, "-o", nativeBin);
            Assert.True(crc == 0, $"netcrane compile failed ({crc}):\n{cOut}\n{cErr}");

            // 4. Run NetCrane native binary
            var (ncRc, ncOut, ncErr) = Run(nativeBin, runArgs);

            Assert.Equal(refRc, ncRc);
            Assert.Equal(NormalizeLineEndings(refOut), NormalizeLineEndings(ncOut));
            Assert.True(string.IsNullOrEmpty(ncErr), $"Unexpected native stderr: {ncErr}");
            Assert.True(string.IsNullOrEmpty(refErr), $"Unexpected CoreCLR stderr: {refErr}");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DifferentialOracle_HelloWorld_MatchesCoreClrByteForByte()
    {
        string src = File.ReadAllText(Path.Combine(FindRepoRoot(), "samples", "HelloWorld", "Program.cs"));
        AssertMatchesDotNet("DiffHelloWorld", src, new[] { "alpha", "beta" });
    }

    [Fact]
    public void DifferentialOracle_Features72Checks_MatchesCoreClrByteForByte()
    {
        string src = File.ReadAllText(Path.Combine(FindRepoRoot(), "samples", "Features", "Program.cs"));
        AssertMatchesDotNet("DiffFeatures", src, new[] { "hello", "cranelift" });
    }

    [Fact]
    public void DifferentialOracle_ArithmeticGenericsLinqSimdExceptions_MatchesCoreClrByteForByte()
    {
        const string src = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Runtime.Intrinsics;
            using System.Threading;

            class Wrapper<T> where T : class
            {
                public T Value;
                public Wrapper(T v) { Value = v; }
                public string Kind() => typeof(T).Name;
                public T[] Pair() => new[] { Value, Value };
            }

            class ItemA { public int X; public ItemA(int x) { X = x; } }
            class ItemB { public int Y; public ItemB(int y) { Y = y; } }
            class ItemC { public int Z; public ItemC(int z) { Z = z; } }

            class Program
            {
                static int Main(string[] args)
                {
                    // 1. Checked overflow & bitwise edge cases
                    int ovfCount = 0;
                    try { checked { int m = int.MaxValue; _ = m + args.Length + 1; } }
                    catch (OverflowException) { ovfCount++; }
                    unchecked
                    {
                        uint u = 0xDEADBEEFu;
                        Console.WriteLine($"bits={(u >> 16):X4},{(u & 0xFFFFu):X4},ovf={ovfCount}");
                    }

                    // 2. Canonical shared generics across 3 reference types
                    var wa = new Wrapper<ItemA>(new ItemA(11));
                    var wb = new Wrapper<ItemB>(new ItemB(22));
                    var wc = new Wrapper<ItemC>(new ItemC(33));
                    Console.WriteLine($"gen={wa.Kind()}:{wa.Pair().Length},{wb.Kind()}:{wb.Pair().Length},{wc.Kind()}:{wc.Pair().Length}");

                    // 3. Upstream System.Linq pipeline
                    var linq = Enumerable.Range(1, 15)
                        .Where(n => n % 3 != 0)
                        .Select(n => n * 2 + 1)
                        .OrderByDescending(n => n)
                        .Take(4)
                        .ToArray();
                    Console.WriteLine("linq=" + string.Join("|", linq) + ":" + linq.Sum());

                    // 4. Hardware Vector128<T> SIMD math
                    var vf = Vector128.Create(1.5f, 2.5f, 3.5f, 4.5f);
                    var vg = Vector128.Create(2.0f);
                    var vr = Vector128.Add(Vector128.Multiply(vf, vg), Vector128.Create(1.0f));
                    int ivSum = Vector128.Sum(Vector128.Max(Vector128.Create(3, 9, 2, 7), Vector128.Create(5, 4, 8, 1)));
                    Console.WriteLine($"simd={(int)Vector128.Sum(vr)},{ivSum}");

                    // 5. Multithreaded Interlocked counter
                    int acc = 0;
                    var t1 = new Thread(() => { for (int i = 0; i < 500; i++) Interlocked.Add(ref acc, 2); });
                    var t2 = new Thread(() => { for (int i = 0; i < 500; i++) Interlocked.Add(ref acc, 3); });
                    t1.Start(); t2.Start();
                    t1.Join(); t2.Join();
                    Console.WriteLine($"mt={acc},args={string.Join(",", args)}");

                    return 0;
                }
            }
            """;

        AssertMatchesDotNet("DiffCombo", src, new[] { "x", "y" });
    }
}

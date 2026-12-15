using System.Diagnostics;
using Xunit;

namespace NetCrane.Tests;

public class EndToEndTests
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

    private static string ResolveCliPath(string root)
    {
        string exeName = OperatingSystem.IsWindows() ? "netcrane.exe" : "netcrane";
        string rel = Path.Combine(root, "src", "NetCrane.Cli", "bin", "Release", "net10.0", exeName);
        if (File.Exists(rel)) return rel;
        string dbg = Path.Combine(root, "src", "NetCrane.Cli", "bin", "Debug", "net10.0", exeName);
        if (File.Exists(dbg)) return dbg;
        throw new FileNotFoundException($"Could not locate built netcrane CLI at {rel} or {dbg}");
    }

    private static string CompileSample(string sampleRelPath, string gc, string opt = "speed", string? emitClifPath = null)
    {
        string root = FindRepoRoot();
        string cli = ResolveCliPath(root);
        string src = Path.Combine(root, sampleRelPath);
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string outBin = Path.Combine(Path.GetTempPath(), $"nc_e2e_{Path.GetFileNameWithoutExtension(Path.GetDirectoryName(src))}_{gc}_{Guid.NewGuid():N}{exeExt}");

        var args = new List<string> { src, "--gc", gc, "--opt", opt, "-o", outBin };
        if (emitClifPath is not null)
        {
            args.Add("--emit-clif");
            args.Add(emitClifPath);
        }
        var (rc, stdout, stderr) = Run(cli, args.ToArray());
        Assert.True(rc == 0, $"netcrane failed ({rc}):\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.True(File.Exists(outBin), $"Expected native binary at {outBin}");
        return outBin;
    }

    [Fact]
    public void Cli_VersionFlag_PrintsVersion()
    {
        string cli = ResolveCliPath(FindRepoRoot());
        var (rc, stdout, stderr) = Run(cli, "--version");
        Assert.True(rc == 0, $"netcrane --version failed ({rc}): {stderr}");
        Assert.Contains("netcrane", stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HelloWorld_EmitsClifAndRunsNatively()
    {
        string clifPath = Path.Combine(Path.GetTempPath(), $"nc_hello_{Guid.NewGuid():N}.clif");
        string bin = CompileSample("samples/HelloWorld/Program.cs", "netwasm", emitClifPath: clifPath);
        try
        {
            // Verify emitted Cranelift IR
            Assert.True(File.Exists(clifPath));
            string clif = File.ReadAllText(clifPath);
            Assert.Contains("; function netcrane_managed_main", clif);
            Assert.Contains("function u0:0", clif);

            var (rc, stdout, stderr) = Run(bin, "arg1", "arg2");
            Assert.True(rc == 0, $"HelloWorld exited {rc}: {stderr}");
            Assert.Contains("Hello from NetCrane (IL -> Cranelift -> Native)!", stdout);
            Assert.Contains("42", stdout);
            Assert.Contains("Sum 1..100 = 5050", stdout);
            Assert.Contains("IntPtr.Size = 8", stdout);
            Assert.Contains("Args count = 2", stdout);
        }
        finally
        {
            if (File.Exists(bin)) File.Delete(bin);
            if (File.Exists(clifPath)) File.Delete(clifPath);
        }
    }

    [Theory]
    [InlineData("netwasm")]
    [InlineData("compact")]
    [InlineData("netwasmgen")]
    public void GcStress_PreciseCollectors_ReclaimAndPreserveLiveGraph(string gc)
    {
        string bin = CompileSample("samples/GcStress/Program.cs", gc);
        try
        {
            var (rc, stdout, stderr) = Run(bin);
            Assert.True(rc == 0, $"GcStress ({gc}) exited {rc}:\n{stdout}\n{stderr}");
            Assert.Contains("LongLived checksum match: True (55911766)", stdout);
            Assert.Contains("Churn checksum: 1174282020", stdout);
            Assert.Contains("WeakReference cleared: True", stdout);
        }
        finally
        {
            if (File.Exists(bin)) File.Delete(bin);
        }
    }

    [Theory]
    [InlineData("netwasm")]
    [InlineData("compact")]
    [InlineData("netwasmgen")]
    [InlineData("bump")]
    public void Features_AllFourCollectors_PassAll72Checks(string gc)
    {
        string bin = CompileSample("samples/Features/Program.cs", gc);
        try
        {
            var (rc, stdout, stderr) = Run(bin, "hello", "cranelift");
            Assert.True(rc == 0, $"Features ({gc}) exited {rc}:\n{stdout}\n{stderr}");
            Assert.Contains("Features test summary: 72 passed, 0 failed", stdout);
        }
        finally
        {
            if (File.Exists(bin)) File.Delete(bin);
        }
    }

    [Theory]
    [InlineData("compact")]
    [InlineData("netwasmgen")]
    public void Benchmarks_ExactResultsUnderMovingAndGenerationalGcs(string gc)
    {
        string bin = CompileSample("samples/Benchmarks/Program.cs", gc);
        try
        {
            var (rc, stdout, stderr) = Run(bin);
            Assert.True(rc == 0, $"Benchmarks ({gc}) exited {rc}:\n{stdout}\n{stderr}");
            Assert.Contains("check=3156655", stdout);
            Assert.Contains("primes=148933", stdout);
            Assert.Contains("check=-750438", stdout);
            Assert.Contains("energy=-0.169086185", stdout);
            Assert.Contains("sum=34999950000", stdout);
        }
        finally
        {
            if (File.Exists(bin)) File.Delete(bin);
        }
    }

    [Fact]
    public void StackTracesAndEscapeAnalysis_WorkEndToEnd()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"nc_w3_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string srcPath = Path.Combine(tmpDir, "Program.cs");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string binPath = Path.Combine(tmpDir, "app" + exeExt);
        try
        {
            File.WriteAllText(srcPath, """
                using System;
                using System.Runtime.CompilerServices;

                sealed class Pair { public int X; public int Y; public Pair(int x, int y) { X = x; Y = y; } public int Sum() => X + Y; }

                class Program
                {
                    [MethodImpl(MethodImplOptions.NoInlining)]
                    static void DeepThrower() => throw new InvalidOperationException("boom-w3");

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    static void MiddleFrame() => DeepThrower();

                    static int Main()
                    {
                        long total = 0;
                        for (int i = 0; i < 10000; i++)
                        {
                            var p = new Pair(i, i + 1);
                            total += p.Sum();
                        }
                        var arr = new int[4];
                        arr[0] = 10; arr[1] = 20; arr[2] = 30; arr[3] = 40;
                        string s = "sum=" + total + ",arr=" + (arr[0] + arr[1] + arr[2] + arr[3]);
                        Console.WriteLine(s);
                        try
                        {
                            MiddleFrame();
                        }
                        catch (InvalidOperationException ex)
                        {
                            Console.WriteLine("TRACE:" + ex.StackTrace);
                        }
                        return 0;
                    }
                }
                """);

            string cli = ResolveCliPath(FindRepoRoot());
            var (crc, cstdout, cstderr) = Run(cli, srcPath, "--gc", "netwasmgen", "-o", binPath);
            Assert.True(crc == 0, $"Compile failed ({crc}):\n{cstdout}\n{cstderr}");

            var (rc, stdout, stderr) = Run(binPath);
            Assert.True(rc == 0, $"Run failed ({rc}):\n{stdout}\n{stderr}");
            Assert.Contains("sum=100000000,arr=100", stdout);
            Assert.Contains("DeepThrower", stdout);
            Assert.Contains("MiddleFrame", stdout);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}

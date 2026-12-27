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
    public void FunctionPointers_AreCallable()
    {
        string bin = CompileSample("samples/FunctionPointers/Program.cs", "netwasm");
        try
        {
            var (rc, stdout, stderr) = Run(bin);
            Assert.True(rc == 0, $"FunctionPointers failed ({rc}): {stderr}");
            Assert.Equal("pointer 5\nconstructor 5\ndelegate 9\ngeneric String Object\n", stdout.Replace("\r\n", "\n"));
        }
        finally
        {
            File.Delete(bin);
        }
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

    [Theory]
    [InlineData("netwasm")]
    [InlineData("netwasmgen")]
    [InlineData("compact")]
    public void Multithreading_ThreadsAtomicsMonitorAndConcurrentGc_WorksEndToEnd(string gc)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"nc_w4_mt_{gc}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        string srcPath = Path.Combine(tmpDir, "Program.cs");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string binPath = Path.Combine(tmpDir, "app" + exeExt);
        try
        {
            File.WriteAllText(srcPath, """
                using System;
                using System.Collections.Generic;
                using System.Threading;

                sealed class Node
                {
                    public int Value;
                    public string Tag;
                    public Node? Next;
                    public Node(int v, string tag, Node? next) { Value = v; Tag = tag; Next = next; }
                }

                class Program
                {
                    static int s_atomicSum;
                    static int s_lockedSum;
                    static int s_caughtExceptions;
                    static readonly object s_sumLock = new object();

                    static readonly object s_queueLock = new object();
                    static readonly Queue<int> s_queue = new Queue<int>();
                    static bool s_producerDone;
                    static long s_consumedSum;
                    static int s_consumedCount;

                    static int Main()
                    {
                        int mainTid = Environment.CurrentManagedThreadId;
                        int[] workerTids = new int[4];

                        // 1. Concurrent OS threads: hardware Interlocked + Monitor lock + concurrent GC allocations + TLS EH
                        var workers = new Thread[4];
                        for (int w = 0; w < 4; w++)
                        {
                            int workerIdx = w;
                            workers[w] = new Thread(() =>
                            {
                                workerTids[workerIdx] = Environment.CurrentManagedThreadId;
                                Node? head = null;
                                for (int i = 1; i <= 4000; i++)
                                {
                                    Interlocked.Increment(ref s_atomicSum);
                                    if ((i & 7) == 0)
                                    {
                                        lock (s_sumLock)
                                        {
                                            s_lockedSum++;
                                        }
                                    }
                                    if ((i & 15) == 0)
                                    {
                                        head = new Node(i, "w" + workerIdx, head);
                                        if ((i & 255) == 0)
                                        {
                                            head = new Node(i, "keep" + workerIdx, null);
                                        }
                                    }
                                    if (i == 500 || i == 2500)
                                    {
                                        try
                                        {
                                            throw new InvalidOperationException("thread-ex-" + workerIdx);
                                        }
                                        catch (InvalidOperationException)
                                        {
                                            Interlocked.Increment(ref s_caughtExceptions);
                                        }
                                    }
                                    if (workerIdx == 0 && (i % 1000) == 0)
                                    {
                                        GC.Collect();
                                    }
                                }
                                if (head == null || head.Value != 4000)
                                    throw new Exception("Corrupted thread-local heap node!");
                            });
                            workers[w].Start();
                        }
                        for (int w = 0; w < 4; w++)
                        {
                            workers[w].Join();
                        }

                        // Verify distinct OS thread IDs
                        int distinctTids = 1;
                        for (int i = 0; i < 4; i++)
                        {
                            bool unique = workerTids[i] != mainTid && workerTids[i] > 0;
                            for (int j = 0; j < i; j++)
                                if (workerTids[i] == workerTids[j]) unique = false;
                            if (unique) distinctTids++;
                        }

                        // 2. Monitor.Wait / Monitor.Pulse producer-consumer bounded queue
                        var consumer = new Thread(() =>
                        {
                            while (true)
                            {
                                int item;
                                lock (s_queueLock)
                                {
                                    while (s_queue.Count == 0 && !s_producerDone)
                                    {
                                        Monitor.Wait(s_queueLock);
                                    }
                                    if (s_queue.Count == 0 && s_producerDone)
                                        break;
                                    item = s_queue.Dequeue();
                                    Monitor.PulseAll(s_queueLock);
                                }
                                s_consumedSum += item;
                                s_consumedCount++;
                            }
                        });
                        consumer.Start();

                        for (int i = 1; i <= 200; i++)
                        {
                            lock (s_queueLock)
                            {
                                while (s_queue.Count >= 8)
                                {
                                    Monitor.Wait(s_queueLock);
                                }
                                s_queue.Enqueue(i);
                                Monitor.Pulse(s_queueLock);
                            }
                        }
                        lock (s_queueLock)
                        {
                            s_producerDone = true;
                            Monitor.PulseAll(s_queueLock);
                        }
                        consumer.Join();

                        Console.WriteLine("tids=" + distinctTids +
                            ",atomic=" + s_atomicSum +
                            ",locked=" + s_lockedSum +
                            ",caught=" + s_caughtExceptions +
                            ",qcount=" + s_consumedCount +
                            ",qsum=" + s_consumedSum);
                        return 0;
                    }
                }
                """);

            string cli = ResolveCliPath(FindRepoRoot());
            var (crc, cstdout, cstderr) = Run(cli, srcPath, "--gc", gc, "-o", binPath);
            Assert.True(crc == 0, $"Compile ({gc}) failed ({crc}):\n{cstdout}\n{cstderr}");

            var (rc, stdout, stderr) = Run(binPath);
            Assert.True(rc == 0, $"Run ({gc}) failed ({rc}):\n{stdout}\n{stderr}");
            Assert.Contains("tids=5,atomic=16000,locked=2000,caught=8,qcount=200,qsum=20100", stdout);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CanonicalSharedGenerics_EndToEnd_WorksForTypeofArraysCastsStaticFieldsAndSubclasses()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"netcrane_e2e_canon_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcPath = Path.Combine(tmpDir, "CanonTest.cs");
            string binPath = Path.Combine(tmpDir, OperatingSystem.IsWindows() ? "CanonTest.exe" : "CanonTest");
            File.WriteAllText(srcPath, """
                using System;
                using System.Collections.Generic;
                using System.Runtime.CompilerServices;

                class Alpha { public string Name; public Alpha(string n) { Name = n; } }
                class Beta  { public string Name; public Beta(string n)  { Name = n; } }
                class Gamma { public string Name; public Gamma(string n) { Name = n; } }

                class Box<T> where T : class
                {
                    public static int Counter;
                    private T _val;

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public Box(T v) { _val = v; Counter++; }

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public T Get() => _val;

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public void Set(T v) { _val = v; }

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public string ElementTypeName() => typeof(T).Name;

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public T[] MakeArray(int n)
                    {
                        var arr = new T[n];
                        arr[0] = _val;
                        return arr;
                    }

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public T? TryCast(object o) => o as T;

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public T ExactCast(object o) => (T)o;

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public Box<T> Clone() => new Box<T>(_val);

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public int GetCounter() => Counter;
                }

                class SubBox<T> : Box<T> where T : class
                {
                    public SubBox(T v) : base(v) { }
                }

                static class GenericHelpers
                {
                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public static T[] AllocStatic<T>(int n, T first)
                    {
                        var arr = new T[n];
                        arr[0] = first;
                        return arr;
                    }

                    [MethodImpl(MethodImplOptions.NoInlining)]
                    public static string StaticTypeName<T>() => typeof(T).Name;
                }

                class Program
                {
                    static int Main()
                    {
                        var a = new Alpha("a1");
                        var b = new Beta("b1");
                        var g = new Gamma("g1");

                        var ba = new Box<Alpha>(a);
                        var bb = new Box<Beta>(b);
                        var bg = new Box<Gamma>(g);
                        var sb = new SubBox<Alpha>(new Alpha("a2"));

                        // Check typeof(T) through canonical DictFromThis
                        string names = ba.ElementTypeName() + "," + bb.ElementTypeName() + "," + bg.ElementTypeName() + "," + sb.ElementTypeName();

                        // Check new T[] runtime array type
                        var aa = ba.MakeArray(3);
                        var ab = bb.MakeArray(2);
                        var ag = bg.MakeArray(4);
                        string arrTypes = aa.GetType().Name + "," + ab.GetType().Name + "," + ag.GetType().Name;

                        // Check isinst / as
                        bool castsOk = ba.TryCast(a) == a && ba.TryCast(b) == null &&
                                       bb.TryCast(b) == b && bb.TryCast(g) == null &&
                                       bg.TryCast(g) == g && bg.TryCast(a) == null;

                        // Check exact castclass positive & negative (InvalidCastException)
                        bool caughtBadCast = false;
                        try { _ = ba.ExactCast(b); }
                        catch (InvalidCastException) { caughtBadCast = true; }
                        bool exactOk = ba.ExactCast(a) == a && bb.ExactCast(b) == b && caughtBadCast;

                        // Check new Box<T> preserves exact runtime type & per-instantiation static field Counter
                        var cloneA = ba.Clone();
                        var cloneB = bb.Clone();
                        bool cloneOk = cloneA.GetType() == typeof(Box<Alpha>) &&
                                       cloneB.GetType() == typeof(Box<Beta>) &&
                                       cloneA.GetType() != cloneB.GetType();
                        // Box<Alpha>.Counter: ba (1), sb (2), cloneA (3) = 3; Box<Beta>.Counter: bb (1), cloneB (2) = 2; Box<Gamma>.Counter: bg (1) = 1
                        string counters = ba.GetCounter() + "," + bb.GetCounter() + "," + bg.GetCounter();

                        // Check static generic explicit dictionary methods
                        var sa = GenericHelpers.AllocStatic(2, a);
                        var sbArr = GenericHelpers.AllocStatic(3, b);
                        var sg = GenericHelpers.AllocStatic(4, g);
                        string staticInfo = GenericHelpers.StaticTypeName<Alpha>() + "/" + sa.GetType().Name + "," +
                                            GenericHelpers.StaticTypeName<Beta>() + "/" + sbArr.GetType().Name + "," +
                                            GenericHelpers.StaticTypeName<Gamma>() + "/" + sg.GetType().Name;

                        // Check CoreLib List<T> across 3 reference instantiations
                        var la = new List<Alpha> { a, new Alpha("a3") };
                        var lb = new List<Beta> { b };
                        var lg = new List<Gamma> { g, new Gamma("g2"), new Gamma("g3") };
                        string listCounts = la.Count + "," + lb.Count + "," + lg.Count;

                        Console.WriteLine("names=" + names);
                        Console.WriteLine("arrs=" + arrTypes);
                        Console.WriteLine("casts=" + castsOk + ",exact=" + exactOk + ",clone=" + cloneOk);
                        Console.WriteLine("counters=" + counters);
                        Console.WriteLine("static=" + staticInfo);
                        Console.WriteLine("lists=" + listCounts);
                        return 0;
                    }
                }
                """);

            string cli = ResolveCliPath(FindRepoRoot());
            var (crc, cstdout, cstderr) = Run(cli, srcPath, "--gc", "netwasmgen", "-o", binPath);
            Assert.True(crc == 0, $"Compile failed ({crc}):\n{cstdout}\n{cstderr}");

            var (rc, stdout, stderr) = Run(binPath);
            Assert.True(rc == 0, $"Run failed ({rc}):\n{stdout}\n{stderr}");
            Assert.Contains("names=Alpha,Beta,Gamma,Alpha", stdout);
            Assert.Contains("arrs=Alpha[],Beta[],Gamma[]", stdout);
            Assert.Contains("casts=True,exact=True,clone=True", stdout);
            Assert.Contains("counters=3,2,1", stdout);
            Assert.Contains("static=Alpha/Alpha[],Beta/Beta[],Gamma/Gamma[]", stdout);
            Assert.Contains("lists=2,1,3", stdout);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Vector128Simd_EndToEnd_ComputesFloatDoubleIntAndByteVectorsNatively()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"netcrane_e2e_simd_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcPath = Path.Combine(tmpDir, "SimdTest.cs");
            string binPath = Path.Combine(tmpDir, OperatingSystem.IsWindows() ? "SimdTest.exe" : "SimdTest");
            File.WriteAllText(srcPath, """
                using System;
                using System.Runtime.Intrinsics;

                class Program
                {
                    static int Main()
                    {
                        bool accel = Vector128.IsHardwareAccelerated;
                        bool fSup = Vector128<float>.IsSupported;
                        int fCount = Vector128<float>.Count;

                        // Float32x4 FMA-style array loop + Dot + Min/Max/Abs/Sqrt
                        float[] a = { 1f, -2f, 3f, -4f, 5f, 6f, 7f, 8f };
                        float[] b = { 2f, 3f, 4f, 5f, 1f, 2f, 3f, 4f };
                        float[] dst = new float[8];
                        var vScale = Vector128.Create(2.0f);
                        for (int i = 0; i < 8; i += 4)
                        {
                            var va = Vector128.LoadUnsafe(ref a[0], (nuint)i);
                            var vb = Vector128.LoadUnsafe(ref b[0], (nuint)i);
                            var vr = Vector128.Add(Vector128.Multiply(Vector128.Abs(va), vScale), vb);
                            Vector128.StoreUnsafe(vr, ref dst[0], (nuint)i);
                        }
                        // dst = { 4, 7, 10, 13, 11, 14, 17, 20 }, sum = 96
                        float sumDst = Vector128.Sum(Vector128.LoadUnsafe(ref dst[0], 0)) +
                                       Vector128.Sum(Vector128.LoadUnsafe(ref dst[0], 4));

                        float dotF = Vector128.Dot(Vector128.Create(1f, 2f, 3f, 4f), Vector128.Create(5f, 6f, 7f, 8f));
                        // 5 + 12 + 21 + 32 = 70

                        var sqrtV = Vector128.Sqrt(Vector128.Create(4.0, 9.0));
                        double sqrtSum = Vector128.Sum(sqrtV); // 2 + 3 = 5

                        // Int32x4 arithmetic, comparisons, ConditionalSelect, bitmask
                        var i1 = Vector128.Create(10, 20, 30, 40);
                        var i2 = Vector128.Create(15, 10, 30, 50);
                        var iMin = Vector128.Min(i1, i2); // 10, 10, 30, 40 -> sum 90
                        var iMax = Vector128.Max(i1, i2); // 15, 20, 30, 50 -> sum 115
                        var gtMask = Vector128.GreaterThan(i1, i2); // [0, -1, 0, 0] -> bitmask 0b0010 = 2
                        uint gtBits = Vector128.ExtractMostSignificantBits(gtMask);
                        var sel = Vector128.ConditionalSelect(gtMask, i1, i2); // [15, 20, 30, 50] -> sum 115

                        // Byte16 equality + bitmask
                        var b1 = Vector128.Create((byte)7);
                        var b2 = Vector128.Create((byte)7);
                        bool eqAll = b1 == b2;
                        uint eqBits = Vector128.ExtractMostSignificantBits(Vector128.Equals(b1, b2)); // 0xFFFF = 65535

                        Console.WriteLine($"accel={accel},sup={fSup},cnt={fCount},sumDst={(int)sumDst},dot={(int)dotF},sqrt={(int)sqrtSum}");
                        Console.WriteLine($"imin={Vector128.Sum(iMin)},imax={Vector128.Sum(iMax)},gtBits={gtBits},sel={Vector128.Sum(sel)},eqAll={eqAll},eqBits={eqBits}");
                        return 0;
                    }
                }
                """);

            string cli = ResolveCliPath(FindRepoRoot());
            var (crc, cstdout, cstderr) = Run(cli, srcPath, "--gc", "netwasm", "-o", binPath);
            Assert.True(crc == 0, $"Compile failed ({crc}):\n{cstdout}\n{cstderr}");

            var (rc, stdout, stderr) = Run(binPath);
            Assert.True(rc == 0, $"Run failed ({rc}):\n{stdout}\n{stderr}");
            Assert.Contains("accel=True,sup=True,cnt=4,sumDst=96,dot=70,sqrt=5", stdout);
            Assert.Contains("imin=90,imax=115,gtBits=2,sel=115,eqAll=True,eqBits=65535", stdout);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UpstreamSystemLinq_ViaDepsJson_CompilesAndRunsNatively()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"netcrane_e2e_linq_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string csprojPath = Path.Combine(tmpDir, "LinqApp.csproj");
            string srcPath = Path.Combine(tmpDir, "Program.cs");
            string binPath = Path.Combine(tmpDir, OperatingSystem.IsWindows() ? "LinqApp.exe" : "LinqApp");

            File.WriteAllText(csprojPath, """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            File.WriteAllText(srcPath, """
                using System;
                using System.Linq;

                class Program
                {
                    static int Main()
                    {
                        var top5 = Enumerable.Range(1, 20)
                            .Where(x => x % 2 == 0)
                            .Select(x => x * x)
                            .OrderByDescending(x => x)
                            .Take(5)
                            .ToArray();
                        int evenCount = top5.Count(x => x >= 200);
                        Console.WriteLine("top5=" + string.Join(",", top5) + ",sum=" + top5.Sum() + ",ge200=" + evenCount);
                        return 0;
                    }
                }
                """);

            string cli = ResolveCliPath(FindRepoRoot());
            var (crc, cstdout, cstderr) = Run(cli, csprojPath, "--gc", "netwasmgen", "-o", binPath);
            Assert.True(crc == 0, $"Compile failed ({crc}):\n{cstdout}\n{cstderr}");

            var (rc, stdout, stderr) = Run(binPath);
            Assert.True(rc == 0, $"Run failed ({rc}):\n{stdout}\n{stderr}");
            Assert.Contains("top5=400,324,256,196,144,sum=1320,ge200=3", stdout);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DouzeRegressionFixes_FaultIteratorEnumUnboxVectorCloneNullable_EndToEnd()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"netcrane_e2e_douze_fixes_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string srcPath = Path.Combine(tmpDir, "DouzeFixes.cs");
            string binPath = Path.Combine(tmpDir, OperatingSystem.IsWindows() ? "DouzeFixes.exe" : "DouzeFixes");
            File.WriteAllText(srcPath, """
                using System;
                using System.Collections.Generic;
                using System.Numerics;
                using System.Reflection;
                using System.Runtime.InteropServices;
                using System.Runtime.Intrinsics;

                [Flags]
                enum Perms : ushort { None = 0, Read = 1, Write = 2, Exec = 4 }

                class Program
                {
                    static bool s_iterFinallyRan;

                    static IEnumerable<int> YieldWithTryFinally()
                    {
                        try
                        {
                            yield return 10;
                            yield return 20;
                            yield return 30;
                        }
                        finally
                        {
                            s_iterFinallyRan = true;
                        }
                    }

                    static int Main()
                    {
                        // 1. Fault-protected yield return iterator
                        var items = new List<int>();
                        foreach (int x in YieldWithTryFinally()) items.Add(x);
                        Console.WriteLine("iter=" + string.Join(",", items) + ",fin=" + s_iterFinallyRan);

                        // 2. Enum metadata + HasFlag + ToString + TryParse + ECMA-335 enum<->underlying unbox
                        Perms p = Perms.Read | Perms.Write;
                        bool hasW = p.HasFlag(Perms.Write);
                        bool hasE = p.HasFlag(Perms.Exec);
                        bool parsed = Enum.TryParse<Perms>("Read, Exec", out var p2);
                        object boxedEnum = Perms.Write;
                        ushort unboxedRaw = (ushort)boxedEnum;
                        object boxedRaw = (ushort)4;
                        Perms unboxedEnum = (Perms)boxedRaw;
                        bool enumIsUShort = boxedEnum is ushort; // must stay false for isinst
                        Console.WriteLine($"enum={p}|{hasW}|{hasE}|{parsed}:{p2}|unbox={unboxedRaw}:{unboxedEnum}|is={enumIsUShort}|under={Enum.GetUnderlyingType(typeof(Perms)) == typeof(ushort)}");

                        // 3. Vector64/256/512 and System.Numerics.Vector<T>.IsSupported
                        bool vSup = Vector64<byte>.IsSupported && Vector256<byte>.IsSupported &&
                                    Vector512<byte>.IsSupported && Vector<byte>.IsSupported &&
                                    !Vector256<string>.IsSupported;
                        var v256 = Vector256.Create((byte)42);
                        Console.WriteLine($"vec={vSup}:{v256.GetElement(31)}");

                        // 4. Array.Clone
                        string[] orig = { "a", "b", "c" };
                        string[] cloned = (string[])orig.Clone();
                        cloned[1] = "z";
                        Console.WriteLine($"clone={string.Join("", orig)}/{string.Join("", cloned)}");

                        // 5. Nullable.GetUnderlyingType + custom attributes + Console/PosixSignal/ProcessId
                        bool nulOk = Nullable.GetUnderlyingType(typeof(int?)) == typeof(int) &&
                                     Nullable.GetUnderlyingType(typeof(string)) == null;
                        int attrLen = typeof(int).GetCustomAttributes(false).Length;
                        ConsoleCancelEventHandler handler = (_, _) => { };
                        Console.CancelKeyPress += handler;
                        Console.CancelKeyPress -= handler;
                        using var sig = PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => { });
                        bool pidOk = Environment.ProcessId > 0;
                        Console.WriteLine($"misc={nulOk}|{attrLen}|{pidOk}");
                        return 0;
                    }
                }
                """);

            string cli = ResolveCliPath(FindRepoRoot());
            var (crc, cstdout, cstderr) = Run(cli, srcPath, "--gc", "netwasmgen", "-o", binPath);
            Assert.True(crc == 0, $"Compile failed ({crc}):\n{cstdout}\n{cstderr}");

            var (rc, stdout, stderr) = Run(binPath);
            Assert.True(rc == 0, $"Run failed ({rc}):\n{stdout}\n{stderr}");
            Assert.Contains("iter=10,20,30,fin=True", stdout);
            Assert.Contains("enum=Read, Write|True|False|True:Read, Exec|unbox=2:Exec|is=False|under=True", stdout);
            Assert.Contains("vec=True:42", stdout);
            Assert.Contains("clone=abc/azc", stdout);
            Assert.Contains("misc=True|0|True", stdout);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}

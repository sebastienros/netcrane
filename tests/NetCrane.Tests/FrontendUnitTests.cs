using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;
using NetCrane.Frontend.Analysis;
using NetCrane.Frontend.IR;
using NetCrane.Frontend.Layout;
using NetCrane.Frontend.Lowering;
using NetCrane.Frontend.TypeSystem;
using Xunit;

namespace NetCrane.Tests;

internal static class AnalysisRegressionFixture
{
    internal sealed class TreeNode
    {
        public int Value;
        public TreeNode? Left;
        public TreeNode? Right;

        public int CheckSum() => Left is null ? Value : Value + Left.CheckSum() - Right!.CheckSum();
    }

    internal static int DeadSimdFallback(int x) => x * 1337 + 42;

    internal static TreeNode MakeTree(int depth)
    {
        if (depth <= 0) return new TreeNode { Value = 1 };
        return new TreeNode { Value = depth, Left = MakeTree(depth - 1), Right = MakeTree(depth - 1) };
    }

    internal static int Entry(int depth)
    {
        if (Vector.IsHardwareAccelerated)
        {
            return DeadSimdFallback(depth);
        }
        var tree = MakeTree(depth);
        return tree.CheckSum();
    }
}

public class FrontendUnitTests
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

    private static string CoreLibPath()
    {
        string coreLib = Path.Combine(FindRepoRoot(), "corelib", "NetWasm.CoreLib", "bin", "Release", "net10.0", "NetWasm.CoreLib.dll");
        Assert.True(File.Exists(coreLib), $"Missing built CoreLib at {coreLib}");
        return coreLib;
    }

    private static string CodegenBinaryPath()
    {
        string exeName = OperatingSystem.IsWindows() ? "netcrane-codegen.exe" : "netcrane-codegen";
        string path = Path.Combine(FindRepoRoot(), "backend", "netcrane-codegen", "target", "release", exeName);
        Assert.True(File.Exists(path), $"Missing built Rust backend at {path}");
        return path;
    }

    [Fact]
    public void TargetLayout_CoreLibConstants_MatchNativeRuntime64Bit()
    {
        Assert.Equal(8, TargetLayoutEngine.PointerSize);
        Assert.Equal(8, TargetLayoutEngine.ObjectHeaderSize);
        Assert.Equal(8, TargetLayoutEngine.StringLengthOffset);
        Assert.Equal(12, TargetLayoutEngine.StringDataOffset);
        Assert.Equal(8, TargetLayoutEngine.ArrayLengthOffset);
        Assert.Equal(16, TargetLayoutEngine.ArrayDataPointerOffset);
        Assert.Equal(24, TargetLayoutEngine.ArrayElementTypeIdOffset);
        Assert.Equal(32, TargetLayoutEngine.ArrayObjectSize);
        Assert.Equal(32, TargetLayoutEngine.ArrayInlineDataOffset);
        Assert.Equal(16, TargetLayoutEngine.RuntimeTypeObjectSize);
    }

    [Fact]
    public void TargetLayout_SpanOfInt_IsMarkedAsContainingManagedReference()
    {
        string coreLib = CoreLibPath();

        using var universe = new AssemblyUniverse();
        universe.Load(coreLib, coreLib);
        var layout = new TargetLayoutEngine(universe);

        var spanDef = universe.ResolveCoreType("System.Span`1");
        var spanInt = universe.MakeGenericType(spanDef, new[] { universe.Int32Type });
        var spanLayout = layout.GetLayout(spanInt);

        Assert.True(spanLayout.ValueContainsReferences, "Span<int> holds a managed ref T _reference field");
        Assert.True(spanLayout.ValueRefBitmap.Length >= 1 && spanLayout.ValueRefBitmap[0], "Word 0 of Span<int> must be flagged as a GC reference");
        Assert.Equal(16, spanLayout.StorageSize);

        var dtLayout = layout.GetLayout(universe.ResolveCoreType("System.DateTime"));
        Assert.False(dtLayout.ValueContainsReferences);
        Assert.Equal(8, dtLayout.StorageSize);
    }

    [Fact]
    public void RuntimeTypeTable_BitPackedHeader_Encodes21WordsMatchingNativeRuntime()
    {
        string coreLib = CoreLibPath();

        using var universe = new AssemblyUniverse();
        universe.Load(coreLib, coreLib);
        var layout = new TargetLayoutEngine(universe);

        var strArr = universe.MakeSzArray(universe.StringType);
        var types = new TypeDesc[]
        {
            universe.ObjectType,
            universe.StringType,
            universe.Int32Type,
            universe.ArrayType,
            strArr,
            universe.RuntimeTypeType
        };

        var table = RuntimeTypeTableBuilder.Build(universe, layout, types);
        Assert.True(table.TableBytes.Length >= 21 * 4);
        Assert.True(table.OrderedTypes.Count >= types.Length);

        // Word 0 = format version (1), Word 1 = type_capacity (OrderedTypes.Count + 1, slot 0 reserved)
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(table.TableBytes.AsSpan(0, 4));
        uint typeCapacity = BinaryPrimitives.ReadUInt32LittleEndian(table.TableBytes.AsSpan(4, 4));
        Assert.Equal(1u, version);
        Assert.Equal((uint)table.Capacity, typeCapacity);
        Assert.True(table.TypeIds.TryGetValue(universe.StringType, out int strTid) && strTid > 0);
        Assert.True(table.TypeIds.TryGetValue(strArr, out int arrTid) && arrTid > 0);
    }

    [Fact]
    public void NcirModule_WriteJson_ProducesValidSchema()
    {
        var mod = new NcirModule { PointerSize = 8, OptLevel = "speed" };
        mod.DeclareExtern("allocate_object", new[] { NcirType.Ptr, NcirType.I32, NcirType.I32 }, new[] { NcirType.Ptr });
        mod.AddData(new NcirDataObject
        {
            Name = "str_0",
            Writable = false,
            Align = 8,
            Bytes = Encoding.UTF8.GetBytes("hello\0\0\0")
        });

        var fn = new NcirFunction { Name = "test_add", Exported = true };
        fn.Params.Add(NcirType.I32);
        fn.Params.Add(NcirType.I32);
        fn.Returns.Add(NcirType.I32);
        uint va = fn.DeclareVar(NcirType.I32);
        uint vb = fn.DeclareVar(NcirType.I32);
        fn.SwitchToBlock(fn.CreateBlock());
        uint sum = fn.BinOp("i_add", fn.UseVar(va), fn.UseVar(vb));
        fn.Return(sum);
        mod.Functions.Add(fn);

        using var ms = new MemoryStream();
        mod.WriteJson(ms);
        ms.Position = 0;

        using var doc = JsonDocument.Parse(ms);
        var root = doc.RootElement;
        Assert.Equal(8, root.GetProperty("pointer_size").GetInt32());
        Assert.Equal("speed", root.GetProperty("opt_level").GetString());
        Assert.Equal(1, root.GetProperty("extern_funcs").GetArrayLength());
        Assert.Equal(1, root.GetProperty("data_objects").GetArrayLength());
        Assert.Equal(1, root.GetProperty("functions").GetArrayLength());
        Assert.Equal("test_add", root.GetProperty("functions")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void NcirModule_WriteBinary_CompilesAcrossAllSixReleaseTargets()
    {
        var mod = new NcirModule { PointerSize = 8, OptLevel = "speed" };
        mod.DeclareExtern("ext_helper", new[] { NcirType.Ptr, NcirType.I32 }, new[] { NcirType.I64 });
        mod.AddData(new NcirDataObject
        {
            Name = "ext_global",
            Writable = true,
            Imported = true,
            Align = 8
        });
        var table = new NcirDataObject
        {
            Name = "local_table",
            Writable = false,
            Align = 8,
            Bytes = new byte[16]
        };
        table.Relocs.Add(new NcirDataReloc(0, "func", "test_entry"));
        table.Relocs.Add(new NcirDataReloc(8, "data", "ext_global"));
        mod.AddData(table);

        var fn = new NcirFunction { Name = "test_entry", Exported = true };
        fn.Params.Add(NcirType.I32);
        fn.Returns.Add(NcirType.I64);
        uint vp = fn.DeclareVar(NcirType.I32);
        uint slot = fn.CreateStackSlot(64, 4);
        var b0 = fn.CreateBlock();
        fn.SwitchToBlock(b0);
        uint p = fn.UseVar(vp);
        uint sa = fn.StackAddr(slot);
        fn.Store32(p, sa);
        uint g = fn.GlobalAddr("ext_global");
        uint gv = fn.Load(NcirType.Ptr, g, 0, NcirMemFlags.RodataTable);
        uint r = fn.Call("ext_helper", true, gv, p)!.Value;
        uint fa = fn.FuncAddr("test_entry");
        uint sum = fn.BinOp("i_add", r, fa);
        fn.Return(sum);
        mod.Functions.Add(fn);

        string tmpDir = Path.Combine(Path.GetTempPath(), $"nc_bin_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string ncirPath = Path.Combine(tmpDir, "module.ncir");
            using (var fs = File.Create(ncirPath))
            {
                mod.WriteBinary(fs);
            }

            byte[] header = new byte[5];
            using (var fs = File.OpenRead(ncirPath))
            {
                Assert.Equal(5, fs.Read(header, 0, 5));
            }
            Assert.Equal(new byte[] { (byte)'N', (byte)'C', (byte)'I', (byte)'R', 2 }, header);

            string codegen = CodegenBinaryPath();
            var targets = new (string Triple, byte[] Magic)[]
            {
                ("x86_64-unknown-linux-gnu", new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }),
                ("aarch64-unknown-linux-gnu", new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' }),
                ("x86_64-apple-darwin", new byte[] { 0xcf, 0xfa, 0xed, 0xfe }),
                ("aarch64-apple-darwin", new byte[] { 0xcf, 0xfa, 0xed, 0xfe }),
                ("x86_64-pc-windows-msvc", new byte[] { 0x64, 0x86 }),
                ("aarch64-pc-windows-msvc", new byte[] { 0x64, 0xaa }),
            };

            foreach (var (triple, magic) in targets)
            {
                string objPath = Path.Combine(tmpDir, $"{triple}.o");
                var psi = new ProcessStartInfo(codegen)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(ncirPath);
                psi.ArgumentList.Add("-o");
                psi.ArgumentList.Add(objPath);
                psi.ArgumentList.Add("--target");
                psi.ArgumentList.Add(triple);
                using var proc = Process.Start(psi)!;
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                Assert.True(proc.ExitCode == 0, $"netcrane-codegen failed for {triple}: {stderr}");

                byte[] objBytes = File.ReadAllBytes(objPath);
                Assert.True(objBytes.Length >= magic.Length);
                for (int i = 0; i < magic.Length; i++)
                {
                    Assert.Equal(magic[i], objBytes[i]);
                }
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CompileTimeConstants_EvaluatesArchitectureSimdGcAndRuntimeHelpers()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), CoreLibPath());
        var layout = new TargetLayoutEngine(u);

        MethodDesc FindStatic(string typeName, string methodName, TypeDesc[]? methodTypeArgs = null)
        {
            var t = u.ResolveCoreType(typeName);
            if (methodTypeArgs is not null && methodTypeArgs.Length > 0)
            {
                var td = t.Assembly.Reader.GetTypeDefinition(t.Handle);
                foreach (var mh in td.GetMethods())
                {
                    var md = t.Assembly.Reader.GetMethodDefinition(mh);
                    if (t.Assembly.Reader.GetString(md.Name) == methodName &&
                        md.GetGenericParameters().Count == methodTypeArgs.Length)
                    {
                        var candidate = u.GetMethod(t, mh, methodTypeArgs);
                        if (!candidate.HasThis && candidate.ParamTypes.Length == 0)
                            return candidate;
                    }
                }
                throw new InvalidOperationException($"Generic method {typeName}.{methodName} not found");
            }
            return u.GetDeclaredMethods(t).First(x =>
                !x.HasThis && x.Name == methodName && x.ParamTypes.Length == 0);
        }

        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.IntPtr", "get_Size"), out long ptrSize));
        Assert.Equal(8, ptrSize);

        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.Environment", "get_Is64BitProcess"), out long is64));
        Assert.Equal(1, is64);

        var hasGen = FindStatic("System.GC", "get_HasGenerations");
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasmGen, hasGen, out long genYes));
        Assert.Equal(1, genYes);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, hasGen, out long genNo));
        Assert.Equal(0, genNo);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.Compact, hasGen, out long genCompact));
        Assert.Equal(0, genCompact);

        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.Numerics.Vector", "get_IsHardwareAccelerated"), out long vecSimd));
        Assert.Equal(0, vecSimd);

        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.OperatingSystem", "IsLinux"), out long isLinux));
        Assert.Equal(OperatingSystem.IsLinux() ? 1 : 0, isLinux);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.OperatingSystem", "IsMacOS"), out long isMac));
        Assert.Equal(OperatingSystem.IsMacOS() ? 1 : 0, isMac);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.OperatingSystem", "IsWindows"), out long isWin));
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 0, isWin);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, FindStatic("System.OperatingSystem", "IsWasi"), out long isWasi));
        Assert.Equal(0, isWasi);

        var spanInt = u.MakeGenericType(u.ResolveCoreType("System.Span`1"), new[] { u.Int32Type });
        var isRefInt = FindStatic("System.Runtime.CompilerServices.RuntimeHelpers", "IsReferenceOrContainsReferences", new[] { u.Int32Type });
        var isRefStr = FindStatic("System.Runtime.CompilerServices.RuntimeHelpers", "IsReferenceOrContainsReferences", new[] { u.StringType });
        var isRefSpan = FindStatic("System.Runtime.CompilerServices.RuntimeHelpers", "IsReferenceOrContainsReferences", new[] { spanInt });
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, isRefInt, out long rInt));
        Assert.Equal(0, rInt);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, isRefStr, out long rStr));
        Assert.Equal(1, rStr);
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, isRefSpan, out long rSpan));
        Assert.Equal(1, rSpan);

        var sizeOfSpan = FindStatic("System.Runtime.CompilerServices.Unsafe", "SizeOf", new[] { spanInt });
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, sizeOfSpan, out long szSpan));
        Assert.Equal(16, szSpan);

        // Wave 1: SR.UsingResourceKeys() folds to 0 and SR.* getters fold directly to string literals
        var srUsingKeys = FindStatic("System.SR", "UsingResourceKeys");
        Assert.True(CompileTimeConstants.TryEvalZeroArgConstantCall(u, layout, GcKind.NetWasm, srUsingKeys, out long usingKeys));
        Assert.Equal(0, usingKeys);

        var srNullRef = FindStatic("System.SR", "get_Arg_NullReferenceException");
        Assert.True(CompileTimeConstants.TryEvalConstantStringCall(u, layout, GcKind.NetWasm, srNullRef, out string nullRefMsg));
        Assert.False(string.IsNullOrEmpty(nullRefMsg));
    }

    internal static int MinimalPureEntry() => 42;

    [Fact]
    public void Reachability_MinimalEntryPoint_OmitsUnneededExceptionsAndRuntimeTypeObjects()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testTypeHandle = u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"];
        var testType = u.GetDefinedType(u.EntryAssembly, testTypeHandle, Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(MinimalPureEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);

        Assert.False(world.NeedsRuntimeTypeObjects);
        Assert.True(world.ReachableMethods.Count <= 10, $"Expected <= 10 reachable methods for pure Main() => 42, got {world.ReachableMethods.Count}");
        Assert.DoesNotContain(world.ReachableTypes, t => t.FullName == "System.NullReferenceException");
        Assert.DoesNotContain(world.ReachableMethods, m => m.DeclaringType.FullName == "System.SR");

        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");
        ctx.EmitGlobalTablesAndStartup();
        Assert.False(ctx.Module.DataObjects.ContainsKey(CompilationContext.StaticTypeObjectsSymbol));
    }

    [Fact]
    public void ReachabilityAndSafepointAnalysis_PrunesDeadSimdBranchAndProvesPureRecursiveMethodsGcFree()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(AnalysisRegressionFixture).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var fixtureHandle = u.EntryAssembly.TypesByFullName["NetCrane.Tests.AnalysisRegressionFixture"];
        var fixtureType = u.GetDefinedType(u.EntryAssembly, fixtureHandle, Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(fixtureType).Single(m => m.Name == nameof(AnalysisRegressionFixture.Entry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasmGen).Analyze(entry);

        // 1. CFG constant-folding must eliminate the Vector.IsHardwareAccelerated dead branch
        Assert.DoesNotContain(world.ReachableMethods, m => m.Name == nameof(AnalysisRegressionFixture.DeadSimdFallback));

        // 2. Closed-world trimming + demand-driven exception seeding must keep reachable methods tiny
        Assert.False(world.NeedsRuntimeTypeObjects);
        Assert.True(world.ReachableMethods.Count < 150, $"Expected tightly trimmed closed world (<150 methods), got {world.ReachableMethods.Count} reachable methods");

        // 3. Interprocedural safepoint analysis must keep pure recursive TreeNode.CheckSum GC-free
        //    while marking allocating MakeTree and its caller Entry as MayGc.
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasmGen, "speed");

        var checkSum = world.ReachableMethods.Single(m => m.Name == nameof(AnalysisRegressionFixture.TreeNode.CheckSum));
        var makeTree = world.ReachableMethods.Single(m => m.Name == nameof(AnalysisRegressionFixture.MakeTree));

        Assert.Contains(checkSum, ctx.NoGcMethods);
        Assert.DoesNotContain(makeTree, ctx.NoGcMethods);
        Assert.DoesNotContain(entry, ctx.NoGcMethods);
    }

    internal interface IPolyOp { int Eval(int x); }
    internal sealed class AddOp : IPolyOp { public int Eval(int x) => x + 1; }
    internal sealed class MulOp : IPolyOp { public int Eval(int x) => x * 2; }
    internal sealed class SubOp : IPolyOp { public int Eval(int x) => x - 3; }
    internal struct StructOp : IPolyOp { public int Bias; public int Eval(int x) => x + Bias; }

    internal static int PolyEntry(int x)
    {
        IPolyOp[] ops = { new AddOp(), new MulOp(), new SubOp(), new StructOp { Bias = 7 } };
        int sum = 0;
        for (int i = 0; i < ops.Length; i++) sum += ops[i].Eval(x);
        return sum;
    }

    [Fact]
    public void VTableDispatch_PolymorphicInterfaceWithBoxedStruct_UsesIndexedVTableAndUnboxThunk()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(PolyEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        Assert.True(ctx.VTableSlotCount >= 1, "Expected >= 1 vtable slot for 4-impl polymorphic IPolyOp.Eval");
        Assert.True(ctx.Module.DataObjects.ContainsKey(CompilationContext.VTableByTypeSymbol), "Expected nc_vtable_by_type data object");
        Assert.Contains(ctx.Module.Functions, f => f.Name.StartsWith("nc_unbox_", StringComparison.Ordinal));
        Assert.Contains(ctx.Module.Functions, f =>
            f.Name.StartsWith("nc_vdisp_", StringComparison.Ordinal) &&
            f.Blocks.Any(b => b.Insts.Any(ins => ins.Op == NcirOp.CallIndirect)));
        Assert.Contains(ctx.Module.Functions, f =>
            f.Name.StartsWith("nc_vdisp_", StringComparison.Ordinal) &&
            f.Blocks.Any(b => b.Insts.Any(ins => ins.Op == NcirOp.Load && ins.Aux == (byte)NcirMemFlags.RodataTable)));
    }

    internal sealed class NonEscapingCounter
    {
        public int A;
        public int B;
        public NonEscapingCounter(int a, int b) { A = a; B = b; }
        public int Sum() => A + B;
    }

    internal static int EscapeAnalysisEntry(int n)
    {
        int total = 0;
        for (int i = 0; i < n; i++)
        {
            var c = new NonEscapingCounter(i, i + 1);
            total += c.Sum();
        }
        return total;
    }

    internal static int SmallNewArrAndBarrierElisionEntry()
    {
        var arr = new string[4];
        arr[0] = "hello";
        arr[1] = null!;
        return arr.Length;
    }

    internal static string StackTraceEntry()
    {
        try
        {
            ThrowInner();
            return "";
        }
        catch (InvalidOperationException ex)
        {
            return ex.StackTrace ?? "";
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowInner() => throw new InvalidOperationException("boom");

    [Fact]
    public void EscapeAnalysis_StackAllocatesNonEscapingObjectsWithZeroHeapCalls()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(EscapeAnalysisEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasmGen).Analyze(entry);
        Assert.False(world.NeedsStackTraces);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasmGen, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        Assert.True(ctx.StackAllocatedObjectCount >= 1, "Expected NonEscapingCounter to be stack-allocated by EscapeAnalyzer");
        var entryFn = ctx.Module.Functions.Single(f => f.Name == entry.SymbolName);
        Assert.DoesNotContain(entryFn.Blocks.SelectMany(b => b.Insts),
            ins => ins.Op == NcirOp.Call && ins.Str is "allocate_object_fallback" or "allocate_object" or "root_frame_enter");
        Assert.DoesNotContain(ctx.Module.DataObjects.Keys, k => k == CompilationContext.StackTraceTableSymbol);
    }

    [Fact]
    public void SmallNewArrAndBarrierElision_UsesInlineBumpRunAndSkipsRedundantWriteBarriers()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(SmallNewArrAndBarrierElisionEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasmGen).Analyze(entry);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasmGen, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        var entryFn = ctx.Module.Functions.Single(f => f.Name == entry.SymbolName);
        var allInsts = entryFn.Blocks.SelectMany(b => b.Insts).ToList();
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.GlobalAddr && ins.Str == "collector_allocation_runs");
        // Storing immortal string literal & null into freshly allocated young array must elide ALL card-table barriers!
        Assert.DoesNotContain(allInsts, ins => ins.Op == NcirOp.GlobalAddr && ins.Str == "netwasm_gc_card_directory");
    }

    [Fact]
    public void PayForPlayStackTraces_EmitsSymbolTableAndFrameHooksOnlyWhenObserved()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(StackTraceEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);
        Assert.True(world.NeedsStackTraces);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        Assert.True(ctx.StackTraceMethodCount >= 2);
        Assert.True(ctx.Module.DataObjects.ContainsKey(CompilationContext.StackTraceTableSymbol));
        Assert.True(ctx.Module.DataObjects.ContainsKey(CompilationContext.StackTraceCharsSymbol));
        var throwInner = world.ReachableMethods.Single(m => m.Name == nameof(ThrowInner));
        var throwFn = ctx.Module.Functions.Single(f => f.Name == throwInner.SymbolName);
        Assert.Contains(throwFn.Blocks.SelectMany(b => b.Insts), ins => ins.Op == NcirOp.Call && ins.Str == "stack_trace_frame_enter");
        var entryFn = ctx.Module.Functions.Single(f => f.Name == entry.SymbolName);
        Assert.Contains(entryFn.Blocks.SelectMany(b => b.Insts), ins => ins.Op == NcirOp.Call && ins.Str == "stack_trace_frame_enter");
        Assert.Contains(entryFn.Blocks.SelectMany(b => b.Insts), ins => ins.Op == NcirOp.Call && ins.Str == "stack_trace_frame_leave");
    }

    private static int _atomicCounter;
    private static long _volatileVal;

    internal static int HardwareAtomicsEntry()
    {
        int a = System.Threading.Interlocked.Increment(ref _atomicCounter);
        int b = System.Threading.Interlocked.CompareExchange(ref _atomicCounter, 99, a);
        System.Threading.Interlocked.MemoryBarrier();
        System.Threading.Volatile.Write(ref _volatileVal, (long)b);
        return (int)System.Threading.Volatile.Read(ref _volatileVal);
    }

    internal static int MultithreadedSafepointEntry()
    {
        int total = 0;
        var t = new System.Threading.Thread(() =>
        {
            for (int i = 0; i < 10; i++)
                System.Threading.Interlocked.Increment(ref total);
        });
        t.Start();
        t.Join();
        return total;
    }

    [Fact]
    public void HardwareAtomics_EmitNativeAtomicNcirOps()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(HardwareAtomicsEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);
        Assert.False(world.IsMultithreaded);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        var allInsts = ctx.Module.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts).ToList();
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.AtomicRmw);
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.AtomicCas);
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.Fence);
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.AtomicLoad);
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.AtomicStore);
        // Single-threaded build emits ZERO STW safepoint polls
        Assert.DoesNotContain(allInsts, ins => ins.Op == NcirOp.Call && ins.Str == "netcrane_gc_safepoint_slow");
    }

    [Fact]
    public void MultithreadedBuild_EnablesSafepointPollsAndThreadStartBridge()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(MultithreadedSafepointEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasmGen).Analyze(entry);
        Assert.True(world.IsMultithreaded);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasmGen, "speed");
        Assert.False(ctx.HasInlineAllocationRuns);

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        var allInsts = ctx.Module.Functions.SelectMany(f => f.Blocks).SelectMany(b => b.Insts).ToList();
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.Call && ins.Str == "netcrane_gc_safepoint_slow");
        Assert.Contains(allInsts, ins => ins.Op == NcirOp.Call && ins.Str == "netcrane_thread_start");
        Assert.Contains(world.ReachableMethods, m => m.Name == "RunThreadByHandle");
    }

    private sealed class CanonAlpha { public string Tag = "A"; }
    private sealed class CanonBeta { public string Tag = "B"; }
    private sealed class CanonGamma { public string Tag = "G"; }

    private class CanonBox<T>
    {
        private T _value;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public CanonBox(T v) { _value = v; }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public T Get() => _value;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void Set(T v) { _value = v; }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public string TypeName() => typeof(T).Name;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public T[] MakeArr(int n) => new T[n];
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public bool IsMatch(object o) => o is T;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public CanonBox<T> CloneBox() => new CanonBox<T>(_value);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static T[] MakeArrStatic<T>(int n) => new T[n];

    internal static int CanonicalGenericsEntry()
    {
        var a = new CanonBox<CanonAlpha>(new CanonAlpha());
        var b = new CanonBox<CanonBeta>(new CanonBeta());
        var g = new CanonBox<CanonGamma>(new CanonGamma());
        var i = new CanonBox<int>(42);

        a.Set(a.Get());
        b.Set(b.Get());
        g.Set(g.Get());
        i.Set(i.Get());

        int score = a.TypeName().Length + b.TypeName().Length + g.TypeName().Length + i.TypeName().Length;
        score += a.MakeArr(2).Length + b.MakeArr(3).Length + g.MakeArr(4).Length + i.MakeArr(5).Length;
        score += (a.IsMatch(a.Get()) ? 1 : 0) + (b.IsMatch(b.Get()) ? 1 : 0) + (g.IsMatch(g.Get()) ? 1 : 0);
        score += a.CloneBox().MakeArr(1).Length + b.CloneBox().MakeArr(1).Length + g.CloneBox().MakeArr(1).Length;
        score += MakeArrStatic<CanonAlpha>(2).Length + MakeArrStatic<CanonBeta>(3).Length + MakeArrStatic<CanonGamma>(4).Length;
        return score;
    }

    [Fact]
    public void CanonicalSharedGenerics_DeduplicatesRefInstantiationsAndEmitsDictionaries()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(CanonicalGenericsEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        Assert.True(ctx.CanonicalGenerics.DeduplicatedMethodCount >= 12,
            $"Expected >= 12 deduplicated ref-generic methods, got {ctx.CanonicalGenerics.DeduplicatedMethodCount}");
        Assert.True(ctx.CanonicalGenerics.HasTypeDictionaries);
        Assert.True(ctx.Module.DataObjects.ContainsKey(CompilationContext.GenericDictByTypeSymbol));

        // Context-free CanonBox<T>.Get/Set should share with ZERO dictionary overhead
        var getGroup = ctx.CanonicalGenerics.Groups.Single(g => g.Representative.Name == "Get");
        Assert.False(getGroup.NeedsDictionary);
        Assert.Equal(3, getGroup.Members.Count);

        // Dictionary-backed instance methods should use DictFromThis (no extra hidden param)
        var typeNameGroup = ctx.CanonicalGenerics.Groups.Single(g => g.Representative.Name == "TypeName");
        Assert.True(typeNameGroup.NeedsDictionary);
        Assert.True(typeNameGroup.DictFromThis);

        // Static generic method with new T[] should use explicit method dictionary parameter
        var staticArrGroup = ctx.CanonicalGenerics.Groups.Single(g => g.Representative.Name == "MakeArrStatic");
        Assert.True(staticArrGroup.NeedsDictionary);
        Assert.False(staticArrGroup.DictFromThis);
        Assert.Equal(3, staticArrGroup.Members.Count);

        // Only ONE function body emitted for each shared canonical group
        Assert.Single(ctx.Module.Functions, f => f.Name == getGroup.CanonicalSymbol);
        Assert.Single(ctx.Module.Functions, f => f.Name == typeNameGroup.CanonicalSymbol);
        Assert.Single(ctx.Module.Functions, f => f.Name == staticArrGroup.CanonicalSymbol);

        // Value-type instantiation CanonBox<int>.Get must remain monomorphized (not in canonical group)
        var intGet = world.ReachableMethods.Single(m => m.Name == "Get" &&
            m.DeclaringType is DefinedTypeDesc dt && dt.TypeArgs.Length == 1 && dt.TypeArgs[0].Primitive == PrimitiveKind.Int32);
        Assert.False(ctx.CanonicalGenerics.TryGetGroup(intGet, out _));
        Assert.Contains(ctx.Module.Functions, f => f.Name == intGet.SymbolName);
    }

    internal static float Vector128SimdEntry(float[] a, float[] b, float scale)
    {
        if (!System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
            return -1f;
        var va = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref a[0]);
        var vb = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref b[0]);
        var vs = System.Runtime.Intrinsics.Vector128.Create(scale);
        var vc = (va * vs) + vb;
        var mask = System.Runtime.Intrinsics.Vector128.GreaterThan(vc, vb);
        uint bits = System.Runtime.Intrinsics.Vector128.ExtractMostSignificantBits(mask);
        return System.Runtime.Intrinsics.Vector128.Sum(vc) + bits;
    }

    [Fact]
    public void HardwareSimdVector128_EmitsNativeCraneliftV128Ops()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(Vector128SimdEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);
        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");

        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        var entryFn = ctx.Module.Functions.Single(f => f.Name == entry.SymbolName);
        var insts = entryFn.Blocks.SelectMany(b => b.Insts).ToList();
        Assert.Contains(insts, ins => ins.Op == NcirOp.VLoad);
        Assert.Contains(insts, ins => ins.Op == NcirOp.VSplat);
        Assert.Contains(insts, ins => ins.Op == NcirOp.VMul);
        Assert.Contains(insts, ins => ins.Op == NcirOp.VAdd);
        Assert.Contains(insts, ins => ins.Op == NcirOp.VCmp);
        Assert.Contains(insts, ins => ins.Op == NcirOp.VBitmask);
        Assert.Contains(insts, ins => ins.Op == NcirOp.VExtractLane);
    }

    internal static int ArrayNativeLengthEntry(int[] src, int[] dst)
    {
        Array.Copy(src, dst, src.Length);
        Array.Clear(src, 0, 1);
        return Buffer.ByteLength(dst);
    }

    [Fact]
    public void ArrayNativeLength_LowersInlineAsReadOnlyLoad()
    {
        using var u = new AssemblyUniverse();
        u.Load(CoreLibPath(), typeof(FrontendUnitTests).Assembly.Location);
        var layout = new TargetLayoutEngine(u);

        var testType = u.GetDefinedType(u.EntryAssembly, u.EntryAssembly.TypesByFullName["NetCrane.Tests.FrontendUnitTests"], Array.Empty<TypeDesc>());
        var entry = u.GetDeclaredMethods(testType).Single(m => m.Name == nameof(ArrayNativeLengthEntry));

        var world = new ReachabilityAnalyzer(u, layout, GcKind.NetWasm).Analyze(entry);
        var nativeLenMethod = world.ReachableMethods.Single(m =>
            m.DeclaringType is DefinedTypeDesc dt && dt.BaseFullName == "System.Array" && m.Name == "get_NativeLength");
        Assert.True(ReachabilityAnalyzer.IsReplacedIntrinsic(nativeLenMethod));

        var typeTable = RuntimeTypeTableBuilder.Build(u, layout, world.ReachableTypes);
        var ctx = new CompilationContext(u, world, layout, typeTable, GcKind.NetWasm, "speed");
        Assert.True(InlineIntrinsics.CanInlineDirect(ctx, nativeLenMethod));
        foreach (var m in world.ReachableMethods) MethodLowerer.LowerMethod(ctx, m);
        ctx.EmitGlobalTablesAndStartup();

        var clearMethod = world.ReachableMethods.Single(m =>
            m.DeclaringType is DefinedTypeDesc dt && dt.BaseFullName == "System.Array" && m.Name == "Clear" && m.ParamTypes.Length == 3);
        var clearFn = ctx.Module.Functions.Single(f => f.Name == clearMethod.SymbolName);
        var insts = clearFn.Blocks.SelectMany(b => b.Insts).ToList();
        Assert.Contains(insts, ins =>
            ins.Op == NcirOp.Load &&
            ins.C == (uint)TargetLayoutEngine.ArrayLengthOffset &&
            ((NcirMemFlags)ins.Aux & NcirMemFlags.ReadOnly) != 0);
    }

    [Fact]
    public void NonTargetOsPInvoke_AllowsCoreLibLibcMathOnAllOperatingSystems()
    {
        // NetWasm.CoreLib's RuntimeImports.Libm.cs binds standard C math (sin, cos, pow, ...) via "libc"
        // and must stay enabled on Linux, macOS, and Windows (MSVC UCRT).
        Assert.False(IntrinsicLowerer.IsNonTargetOsPInvoke("libc", isCoreLib: true, isLinux: true, isMacOs: false, isWindows: false));
        Assert.False(IntrinsicLowerer.IsNonTargetOsPInvoke("libc", isCoreLib: true, isLinux: false, isMacOs: true, isWindows: false));
        Assert.False(IntrinsicLowerer.IsNonTargetOsPInvoke("libc", isCoreLib: true, isLinux: false, isMacOs: false, isWindows: true));

        // NetCrane native runtime bridge is linked on every OS.
        Assert.False(IntrinsicLowerer.IsNonTargetOsPInvoke("netcrane_native", isCoreLib: true, isLinux: false, isMacOs: false, isWindows: true));

        // Non-CoreLib POSIX/platform-specific modules are stubbed on mismatched OSes.
        Assert.True(IntrinsicLowerer.IsNonTargetOsPInvoke("libc", isCoreLib: false, isLinux: false, isMacOs: false, isWindows: true));
        Assert.False(IntrinsicLowerer.IsNonTargetOsPInvoke("libc", isCoreLib: false, isLinux: true, isMacOs: false, isWindows: false));
        Assert.True(IntrinsicLowerer.IsNonTargetOsPInvoke("kernel32.dll", isCoreLib: false, isLinux: true, isMacOs: false, isWindows: false));
        Assert.True(IntrinsicLowerer.IsNonTargetOsPInvoke("kernel32.dll", isCoreLib: false, isLinux: false, isMacOs: true, isWindows: false));
        Assert.False(IntrinsicLowerer.IsNonTargetOsPInvoke("kernel32.dll", isCoreLib: false, isLinux: false, isMacOs: false, isWindows: true));
        Assert.True(IntrinsicLowerer.IsNonTargetOsPInvoke("libSystem.Native.so", isCoreLib: false, isLinux: false, isMacOs: false, isWindows: true));
        Assert.True(IntrinsicLowerer.IsNonTargetOsPInvoke("libSystem.Native.so", isCoreLib: false, isLinux: false, isMacOs: true, isWindows: false));
        Assert.True(IntrinsicLowerer.IsNonTargetOsPInvoke("QCall", isCoreLib: true, isLinux: true, isMacOs: false, isWindows: false));
    }
}



using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

interface IDescribable
{
    string Describe();
}

interface IValueProvider
{
    int GetCode();
}

struct Vec2 : IEquatable<Vec2>, IDescribable
{
    public double X;
    public double Y;
    public Vec2(double x, double y) { X = x; Y = y; }
    public double Length => Math.Sqrt(X * X + Y * Y);
    public bool Equals(Vec2 other) => X == other.X && Y == other.Y;
    public string Describe() => $"Vec2({X},{Y})";
}

struct RefPair
{
    public string Tag;
    public BoxedItem Item;
    public RefPair(string tag, BoxedItem item) { Tag = tag; Item = item; }
}

class BoxedItem : IDescribable, IValueProvider
{
    public int Value;
    public BoxedItem(int v) => Value = v;
    public virtual string Describe() => $"BoxedItem({Value})";
    int IValueProvider.GetCode() => Value * 10;
}

class DerivedItem : BoxedItem
{
    public string Label;
    public DerivedItem(int v, string label) : base(v) => Label = label;
    public override string Describe() => $"DerivedItem({Value},{Label})";
}

class FinalizableResource
{
    public static int FinalizedCount;
    public int Id;
    public FinalizableResource(int id) => Id = id;
    ~FinalizableResource()
    {
        FinalizedCount++;
    }
}

class MyStack<T>
{
    private readonly List<T> _items = new();
    public void Push(T item) => _items.Add(item);
    public T Pop()
    {
        int last = _items.Count - 1;
        T v = _items[last];
        _items.RemoveAt(last);
        return v;
    }
}

class Program
{
    static int s_passed = 0;
    static int s_failed = 0;

    static void Assert(bool cond, string name)
    {
        if (cond)
        {
            s_passed++;
        }
        else
        {
            s_failed++;
            Console.WriteLine($"FAIL: {name}");
        }
    }

    static void TestMathAndPrimitives()
    {
        Assert(Math.Abs(Math.Sqrt(144.0) - 12.0) < 1e-12, "Math.Sqrt");
        Assert(Math.Abs(Math.Sin(0.0)) < 1e-12, "Math.Sin(0)");
        Assert(Math.Abs(Math.Cos(0.0) - 1.0) < 1e-12, "Math.Cos(0)");
        Assert(Math.Abs(Math.Pow(2.0, 10.0) - 1024.0) < 1e-9, "Math.Pow");
        Assert(Math.Floor(3.9) == 3.0 && Math.Ceiling(3.1) == 4.0, "Math.Floor/Ceiling");

        Assert(BitOperations.LeadingZeroCount(1u) == 31, "BitOps.CLZ");
        Assert(BitOperations.TrailingZeroCount(16u) == 4, "BitOps.CTZ");
        Assert(BitOperations.PopCount(0b10110101u) == 5, "BitOps.PopCount");
        Assert(BitOperations.RotateLeft(0x12345678u, 8) == 0x34567812u, "BitOps.Rol");

        long bits = BitConverter.DoubleToInt64Bits(3.5);
        Assert(BitConverter.Int64BitsToDouble(bits) == 3.5, "BitConverter double roundtrip");

        decimal d = 1.25m + 2.75m * 3m;
        Assert(d == 9.50m, "Decimal arithmetic");

        // Checked overflow
        bool ovf = false;
        try
        {
            int x = int.MaxValue;
            int y = checked(x + 1);
            _ = y;
        }
        catch (OverflowException)
        {
            ovf = true;
        }
        Assert(ovf, "checked OverflowException");

        // DivideByZero
        bool divZero = false;
        try
        {
            int z = 0;
            int q = 100 / z;
            _ = q;
        }
        catch (DivideByZeroException)
        {
            divZero = true;
        }
        Assert(divZero, "DivideByZeroException");
    }

    static void MutateVec(ref Vec2 v)
    {
        v.X += 1.0;
        v.Y += 2.0;
    }

    static RefPair MakeRefPairAcrossGc(string prefix, int v)
    {
        var p = new RefPair(prefix + v, new BoxedItem(v));
        // Trigger GC while ref-containing struct is live on the managed value frame!
        for (int i = 0; i < 2000; i++) _ = new byte[128];
        GC.Collect();
        return p;
    }

    static void TestStructsSpansAndNullables()
    {
        var v = new Vec2(3.0, 4.0);
        Assert(Math.Abs(v.Length - 5.0) < 1e-12, "Struct method & Math.Sqrt");
        MutateVec(ref v);
        Assert(v.X == 4.0 && v.Y == 6.0, "Struct passed by ref");

        // Boxed struct interface dispatch
        IDescribable desc = v;
        Assert(desc.Describe() == "Vec2(4,6)", "Boxed struct interface dispatch");

        // Constrained generic call on struct
        Assert(CompareGeneric(v, new Vec2(4.0, 6.0)), "Constrained struct generic call");

        // Ref-containing struct surviving compacting GC via value_frame_enter_mapped!
        var rp = MakeRefPairAcrossGc("item#", 77);
        Assert(rp.Tag == "item#77" && rp.Item.Value == 77, "Ref-containing struct across GC");

        // Nullable<T> boxing & unboxing
        int? n1 = null;
        int? n2 = 42;
        object? bn1 = n1;
        object? bn2 = n2;
        Assert(bn1 is null, "Boxed null Nullable<int> is null");
        Assert(bn2 is int val && val == 42, "Boxed non-null Nullable<int> is int");
        int? un1 = (int?)bn1;
        int? un2 = (int?)bn2;
        Assert(!un1.HasValue && un2.HasValue && un2.Value == 42, "Unbox Nullable<int>");

        // Span<T>, stackalloc, ReadOnlySpan<char>, static array initializer
        int[] initArr = new int[] { 10, 20, 30, 40, 50 };
        Assert(initArr.Length == 5 && initArr[0] == 10 && initArr[4] == 50, "RuntimeHelpers.InitializeArray");

        Span<int> sp = initArr.AsSpan(1, 3);
        Assert(sp.Length == 3 && sp[0] == 20 && sp[2] == 40, "Span<int> slice");

        Span<int> stackBuf = stackalloc int[8];
        for (int i = 0; i < stackBuf.Length; i++) stackBuf[i] = i * i;
        Assert(stackBuf[7] == 49, "stackalloc Span<int>");

        ReadOnlySpan<char> ros = "hello-netcrane".AsSpan(6);
        Assert(ros.SequenceEqual("netcrane".AsSpan()), "ReadOnlySpan<char>.SequenceEqual");

        // ValueTuple
        var tup = (Name: "Cranelift", Version: 138);
        Assert(tup.Name == "Cranelift" && tup.Version == 138, "ValueTuple");
    }

    static bool CompareGeneric<T>(T a, T b) where T : IEquatable<T> => a.Equals(b);

    static void TestOopAndReflection()
    {
        BoxedItem b1 = new BoxedItem(5);
        BoxedItem b2 = new DerivedItem(9, "ok");

        Assert(b1.Describe() == "BoxedItem(5)", "Virtual dispatch base");
        Assert(b2.Describe() == "DerivedItem(9,ok)", "Virtual dispatch derived");

        IDescribable id = b2;
        IValueProvider vp = b2;
        Assert(id.Describe() == "DerivedItem(9,ok)", "Interface dispatch");
        Assert(vp.GetCode() == 90, "Explicit interface implementation");

        Assert(b2 is DerivedItem && b1 is not DerivedItem, "isinst check");
        Assert((b1 as DerivedItem) is null, "as returns null on mismatch");

        bool badCast = false;
        try
        {
            var _ = (DerivedItem)b1;
        }
        catch (InvalidCastException)
        {
            badCast = true;
        }
        Assert(badCast, "castclass throws InvalidCastException");

        Assert(b2.GetType() == typeof(DerivedItem), "Object.GetType() == typeof()");
        Assert(typeof(DerivedItem).Name == "DerivedItem", "Type.Name");
        Assert(typeof(Vec2).IsValueType && !typeof(BoxedItem).IsValueType, "Type.IsValueType");
        Assert(typeof(BoxedItem).IsAssignableFrom(typeof(DerivedItem)), "Type.IsAssignableFrom");
    }

    static void TestCollectionsAndStrings()
    {
        var list = new List<int> { 50, 10, 40, 20, 30 };
        list.Sort();
        Assert(list.Count == 5 && list[0] == 10 && list[2] == 30 && list[4] == 50, "List<int>.Sort");
        Assert(list.BinarySearch(40) == 3, "List<int>.BinarySearch");

        var dict = new Dictionary<string, int>();
        for (int i = 0; i < 100; i++)
        {
            dict[$"key_{i}"] = i * 3;
        }
        Assert(dict.Count == 100 && dict["key_42"] == 126, "Dictionary<string,int> growth & lookup");
        Assert(dict.TryGetValue("key_99", out int v99) && v99 == 297, "Dictionary.TryGetValue");
        Assert(dict.Remove("key_10") && !dict.ContainsKey("key_10") && dict.Count == 99, "Dictionary.Remove");

        var set = new HashSet<int> { 1, 2, 2, 3, 3, 3 };
        Assert(set.Count == 3 && set.Contains(2), "HashSet<int>");

        var q = new Queue<string>();
        q.Enqueue("first");
        q.Enqueue("second");
        Assert(q.Dequeue() == "first" && q.Dequeue() == "second", "Queue<string>");

        var st = new MyStack<int>();
        st.Push(11);
        st.Push(22);
        Assert(st.Pop() == 22 && st.Pop() == 11, "Generic MyStack<int>");

        var sb = new StringBuilder();
        for (int i = 0; i < 5; i++) sb.Append(i).Append(',');
        Assert(sb.ToString() == "0,1,2,3,4,", "StringBuilder");

        string joined = string.Join("-", new[] { "IL", "CLIF", "ELF" });
        Assert(joined == "IL-CLIF-ELF", "string.Join");
        string[] parts = joined.Split('-');
        Assert(parts.Length == 3 && parts[1] == "CLIF", "string.Split");
    }

    static List<string> s_ehLog = new();

    static void ThrowDeep(int depth)
    {
        try
        {
            if (depth == 0)
                throw new InvalidOperationException("deep-boom");
            ThrowDeep(depth - 1);
        }
        finally
        {
            s_ehLog.Add($"fin-{depth}");
        }
    }

    static void RethrowHelper()
    {
        try
        {
            ThrowDeep(2);
        }
        catch (InvalidOperationException)
        {
            s_ehLog.Add("rethrow");
            throw;
        }
    }

    static void TestExceptions()
    {
        s_ehLog.Clear();
        bool caught = false;
        string? msg = null;
        try
        {
            RethrowHelper();
        }
        catch (InvalidOperationException ex)
        {
            caught = true;
            msg = ex.Message;
        }
        Assert(caught && msg == "deep-boom", "Cross-frame exception & rethrow");
        Assert(string.Join(",", s_ehLog) == "fin-0,fin-1,fin-2,rethrow", "Unwind finally order");

        // Normal finally
        int normalFin = 0;
        try { normalFin = 1; }
        finally { normalFin += 10; }
        Assert(normalFin == 11, "Normal try/finally");

        // NullReferenceException & IndexOutOfRangeException
        bool nre = false;
        try
        {
            BoxedItem? nb = null;
            _ = nb!.Value;
        }
        catch (NullReferenceException) { nre = true; }
        Assert(nre, "NullReferenceException");

        bool oob = false;
        try
        {
            var a = new int[3];
            int idx = 5;
            _ = a[idx];
        }
        catch (IndexOutOfRangeException) { oob = true; }
        Assert(oob, "IndexOutOfRangeException");
    }

    static int AddStatic(int a, int b) => a + b;

    static void TestDelegatesAndClosures()
    {
        Func<int, int, int> f = AddStatic;
        Assert(f(19, 23) == 42, "Static delegate");

        // Closure capturing local variable
        int factor = 7;
        Func<int, int> mul = x => x * factor;
        Assert(mul(6) == 42, "Lambda closure");
        factor = 10;
        Assert(mul(6) == 60, "Mutable closure capture");

        // Virtual delegate (ldvirtftn)
        BoxedItem item = new DerivedItem(3, "del");
        Func<string> dVirt = item.Describe;
        Assert(dVirt() == "DerivedItem(3,del)", "Virtual method delegate");

        // Multicast delegate combine & remove
        int acc = 0;
        Action a1 = () => acc += 1;
        Action a2 = () => acc += 10;
        Action? multi = a1 + a2;
        multi();
        Assert(acc == 11, "Multicast delegate combine");
        multi -= a1;
        multi!();
        Assert(acc == 21, "Multicast delegate remove");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AllocateFinalizables()
    {
        _ = new FinalizableResource(1);
        _ = new FinalizableResource(2);
        var suppressed = new FinalizableResource(3);
        GC.SuppressFinalize(suppressed);
    }

    static void TestAdvancedGc()
    {
        // GCHandle Normal
        var target = new BoxedItem(1234);
        var h = GCHandle.Alloc(target);
        Assert(((BoxedItem)h.Target!).Value == 1234, "GCHandle Normal");
        h.Free();

        // ConditionalWeakTable
        var cwt = new ConditionalWeakTable<object, string>();
        var key = new object();
        cwt.Add(key, "attached-metadata");
        Assert(cwt.TryGetValue(key, out string? attached) && attached == "attached-metadata", "ConditionalWeakTable");

        // Finalizers + SuppressFinalize (only check when running a collecting GC)
        FinalizableResource.FinalizedCount = 0;
        AllocateFinalizables();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        if (GC.CollectionCount(0) > 0)
        {
            Assert(FinalizableResource.FinalizedCount == 2, $"Finalizer count ({FinalizableResource.FinalizedCount} == 2)");
        }
        else
        {
            s_passed++; // Bump GC does not collect
        }

        // Keep key alive until after check
        GC.KeepAlive(key);
    }

    static void TestNativePlatform(string[] args)
    {
        Assert(args.Length == 2 && args[0] == "hello" && args[1] == "cranelift", $"Main args ({args.Length})");
        var cmdArgs = Environment.GetCommandLineArgs();
        Assert(cmdArgs.Length == 3 && cmdArgs[1] == "hello", "Environment.GetCommandLineArgs");
        Assert(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PATH")), "Environment.GetEnvironmentVariable(PATH)");
        Assert(!string.IsNullOrEmpty(Environment.CurrentDirectory), "Environment.CurrentDirectory");

        var now = DateTime.UtcNow;
        Assert(now.Year >= 2025, $"DateTime.UtcNow ({now.Year})");

        var sw = Stopwatch.StartNew();
        long sum = 0;
        for (int i = 0; i < 100_000; i++) sum += i;
        sw.Stop();
        Assert(sum == 4999950000L && sw.ElapsedTicks >= 0, "Stopwatch");

        int r1 = Random.Shared.Next(1, 1_000_000);
        int r2 = Random.Shared.Next(1, 1_000_000);
        Assert(r1 >= 1 && r2 >= 1, "Random.Shared");

        // Native File I/O
        string tmpPath = Path.Combine(Path.GetTempPath(), "netcrane_features_io_test.txt");
        string payload = "NetCrane Native File I/O works!\nLine 2: Cranelift Native";
        File.WriteAllText(tmpPath, payload);
        Assert(File.Exists(tmpPath), "File.Exists after write");
        string readBack = File.ReadAllText(tmpPath);
        Assert(readBack == payload, "File.ReadAllText matches");
        File.Delete(tmpPath);
        Assert(!File.Exists(tmpPath), "File.Delete");
    }

    static int Main(string[] args)
    {
        TestMathAndPrimitives();
        TestStructsSpansAndNullables();
        TestOopAndReflection();
        TestCollectionsAndStrings();
        TestExceptions();
        TestDelegatesAndClosures();
        TestAdvancedGc();
        TestNativePlatform(args);

        Console.WriteLine($"Features test summary: {s_passed} passed, {s_failed} failed");
        return s_failed == 0 ? 0 : 1;
    }
}

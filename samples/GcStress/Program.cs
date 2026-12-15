using System;

class TreeNode
{
    public TreeNode? Left;
    public TreeNode? Right;
    public int Value;

    public TreeNode(int value, TreeNode? left = null, TreeNode? right = null)
    {
        Value = value;
        Left = left;
        Right = right;
    }

    public int CheckSum()
    {
        int sum = Value;
        if (Left is not null) sum += Left.CheckSum();
        if (Right is not null) sum += Right.CheckSum();
        return sum;
    }
}

class Program
{
    static TreeNode BuildTree(int depth, int seed)
    {
        if (depth <= 0) return new TreeNode(seed);
        return new TreeNode(seed, BuildTree(depth - 1, seed * 2 + 1), BuildTree(depth - 1, seed * 2 + 2));
    }

    static WeakReference MakeGarbage(int count)
    {
        object? last = null;
        for (int i = 0; i < count; i++)
        {
            var arr = new int[32];
            arr[0] = i;
            last = new TreeNode(i);
        }
        return new WeakReference(last);
    }

    static int Main()
    {
        var longLived = BuildTree(12, 1);
        int expected = longLived.CheckSum();

        var wr = MakeGarbage(50_000);

        // Churn short-lived trees while keeping longLived alive
        long churnCheck = 0;
        for (int i = 0; i < 40; i++)
        {
            var tmp = BuildTree(10, i);
            churnCheck += tmp.CheckSum();
        }

        GC.Collect();
        GC.Collect();

        int actual = longLived.CheckSum();
        int collections = GC.CollectionCount(0);
        long liveBytes = GC.GetTotalMemory(false);
        bool weakCleared = !wr.IsAlive;

        Console.WriteLine($"LongLived checksum match: {actual == expected} ({actual})");
        Console.WriteLine($"Churn checksum: {churnCheck}");
        Console.WriteLine($"GC collections: {collections}");
        Console.WriteLine($"Live bytes: {liveBytes}");
        Console.WriteLine($"WeakReference cleared: {weakCleared}");

        return (actual == expected && collections > 0) ? 0 : 1;
    }
}

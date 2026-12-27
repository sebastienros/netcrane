using System;

public static unsafe class Program
{
    private static int Add(int a, int b) => a + b;
    private static string NameOf<T>() => typeof(T).Name;

    private sealed class Applier
    {
        private readonly delegate*<int, int, int> _op;
        // `new Applier(&Add)` compiles to ldftn + newobj, the same shape as creating a delegate.
        public Applier(delegate*<int, int, int> op) => _op = op;
        public int Apply(int a, int b) => _op(a, b);
    }

    public static int Main()
    {
        delegate*<int, int, int> pointer = &Add;
        Console.WriteLine($"pointer {pointer(2, 3)}");
        Console.WriteLine($"constructor {new Applier(&Add).Apply(2, 3)}");
        Func<int, int, int> asDelegate = Add; // the same method as a delegate and as a pointer
        Console.WriteLine($"delegate {asDelegate(4, 5)}");
        delegate*<string> a = &NameOf<string>, b = &NameOf<object>;
        Console.WriteLine($"generic {a()} {b()}");
        return 0;
    }
}

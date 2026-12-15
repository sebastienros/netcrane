using System;

class Program
{
    static int Main(string[] args)
    {
        Console.WriteLine("Hello from NetCrane (IL -> Cranelift -> Native)!");
        Console.WriteLine(42);
        int sum = 0;
        for (int i = 1; i <= 100; i++) sum += i;
        Console.WriteLine($"Sum 1..100 = {sum}");
        Console.WriteLine($"IntPtr.Size = {IntPtr.Size}");
        Console.WriteLine($"Args count = {args.Length}");
        return 0;
    }
}

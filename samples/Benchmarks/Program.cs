using System;
using System.Collections.Generic;
using System.Diagnostics;

class BenchNode
{
    public BenchNode? Left;
    public BenchNode? Right;
    public BenchNode(BenchNode? left, BenchNode? right) { Left = left; Right = right; }
    public int Check() => Left is null ? 1 : 1 + Left.Check() + Right!.Check();
}

struct Body
{
    public double X, Y, Z, Vx, Vy, Vz, Mass;
}

class Benchmarks
{
    static BenchNode MakeTree(int depth)
    {
        if (depth <= 0) return new BenchNode(null, null);
        return new BenchNode(MakeTree(depth - 1), MakeTree(depth - 1));
    }

    static long BenchBinaryTrees(int maxDepth, out int checkSum)
    {
        var sw = Stopwatch.StartNew();
        var longLived = MakeTree(maxDepth);
        int sum = 0;
        for (int depth = 4; depth <= maxDepth; depth += 2)
        {
            int iterations = 1 << (maxDepth - depth + 4);
            for (int i = 0; i < iterations; i++)
            {
                sum += MakeTree(depth).Check();
            }
        }
        sum += longLived.Check();
        sw.Stop();
        checkSum = sum;
        return sw.ElapsedMilliseconds;
    }

    static long BenchSieve(int limit, out int primeCount)
    {
        var sw = Stopwatch.StartNew();
        var isComposite = new byte[limit + 1];
        int count = 0;
        for (int p = 2; p <= limit; p++)
        {
            if (isComposite[p] == 0)
            {
                count++;
                if ((long)p * p <= limit)
                {
                    for (int m = p * p; m <= limit; m += p)
                        isComposite[m] = 1;
                }
            }
        }
        sw.Stop();
        primeCount = count;
        return sw.ElapsedMilliseconds;
    }

    static long BenchSort(int n, out long checkSum)
    {
        var arr = new int[n];
        uint state = 0x12345678u;
        for (int i = 0; i < n; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            arr[i] = (int)state;
        }
        var sw = Stopwatch.StartNew();
        Array.Sort(arr);
        sw.Stop();
        checkSum = (long)arr[0] + arr[n / 2] + arr[n - 1];
        return sw.ElapsedMilliseconds;
    }

    static long BenchNBody(int steps, out double finalEnergy)
    {
        const double Pi = 3.141592653589793;
        const double SolarMass = 4 * Pi * Pi;
        const double DaysPerYear = 365.24;

        var bodies = new Body[]
        {
            new Body { Mass = SolarMass },
            new Body { X = 4.84143144246472090e+00, Y = -1.16032004402742839e+00, Z = -1.03622044471123109e-01, Vx = 1.66007664274403694e-03 * DaysPerYear, Vy = 7.69901118419740425e-03 * DaysPerYear, Vz = -6.90460016972063023e-05 * DaysPerYear, Mass = 9.54791938424326609e-04 * SolarMass },
            new Body { X = 8.34336671824457987e+00, Y = 4.12479856412430479e+00, Z = -4.03523417114321381e-01, Vx = -2.76742510726862411e-03 * DaysPerYear, Vy = 4.99852801234917238e-03 * DaysPerYear, Vz = 2.30417297573763929e-05 * DaysPerYear, Mass = 2.85885980666130812e-04 * SolarMass },
            new Body { X = 1.28943695621391310e+01, Y = -1.51111514016986312e+01, Z = -2.23307578892655734e-01, Vx = 2.96460137564761618e-03 * DaysPerYear, Vy = 2.37847173959480950e-03 * DaysPerYear, Vz = -2.96589568540237556e-05 * DaysPerYear, Mass = 4.36624404335156298e-05 * SolarMass },
            new Body { X = 1.53796971148509165e+01, Y = -2.59193146099879641e+01, Z = 1.79258772950371181e-01, Vx = 2.68067772490389322e-03 * DaysPerYear, Vy = 1.62824170038242295e-03 * DaysPerYear, Vz = -9.51592254519715870e-05 * DaysPerYear, Mass = 5.15138902046611451e-05 * SolarMass },
        };

        double px = 0, py = 0, pz = 0;
        for (int i = 0; i < bodies.Length; i++)
        {
            px += bodies[i].Vx * bodies[i].Mass;
            py += bodies[i].Vy * bodies[i].Mass;
            pz += bodies[i].Vz * bodies[i].Mass;
        }
        bodies[0].Vx = -px / SolarMass;
        bodies[0].Vy = -py / SolarMass;
        bodies[0].Vz = -pz / SolarMass;

        var sw = Stopwatch.StartNew();
        const double dt = 0.01;
        for (int s = 0; s < steps; s++)
        {
            for (int i = 0; i < bodies.Length; i++)
            {
                ref Body bi = ref bodies[i];
                for (int j = i + 1; j < bodies.Length; j++)
                {
                    ref Body bj = ref bodies[j];
                    double dx = bi.X - bj.X;
                    double dy = bi.Y - bj.Y;
                    double dz = bi.Z - bj.Z;
                    double d2 = dx * dx + dy * dy + dz * dz;
                    double mag = dt / (d2 * Math.Sqrt(d2));
                    bi.Vx -= dx * bj.Mass * mag;
                    bi.Vy -= dy * bj.Mass * mag;
                    bi.Vz -= dz * bj.Mass * mag;
                    bj.Vx += dx * bi.Mass * mag;
                    bj.Vy += dy * bi.Mass * mag;
                    bj.Vz += dz * bi.Mass * mag;
                }
            }
            for (int i = 0; i < bodies.Length; i++)
            {
                ref Body b = ref bodies[i];
                b.X += dt * b.Vx;
                b.Y += dt * b.Vy;
                b.Z += dt * b.Vz;
            }
        }

        double e = 0.0;
        for (int i = 0; i < bodies.Length; i++)
        {
            ref Body bi = ref bodies[i];
            e += 0.5 * bi.Mass * (bi.Vx * bi.Vx + bi.Vy * bi.Vy + bi.Vz * bi.Vz);
            for (int j = i + 1; j < bodies.Length; j++)
            {
                ref Body bj = ref bodies[j];
                double dx = bi.X - bj.X;
                double dy = bi.Y - bj.Y;
                double dz = bi.Z - bj.Z;
                e -= (bi.Mass * bj.Mass) / Math.Sqrt(dx * dx + dy * dy + dz * dz);
            }
        }
        sw.Stop();
        finalEnergy = e;
        return sw.ElapsedMilliseconds;
    }

    static long BenchDictionary(int count, out long sum)
    {
        var sw = Stopwatch.StartNew();
        var dict = new Dictionary<int, int>(16);
        for (int i = 0; i < count; i++)
        {
            dict[i] = i * 7 + 3;
        }
        long acc = 0;
        for (int i = 0; i < count; i++)
        {
            acc += dict[i];
        }
        sw.Stop();
        sum = acc;
        return sw.ElapsedMilliseconds;
    }

    static int Main()
    {
        long tTree = BenchBinaryTrees(14, out int treeCheck);
        long tSieve = BenchSieve(2_000_000, out int primes);
        long tSort = BenchSort(200_000, out long sortCheck);
        long tNBody = BenchNBody(1_000_000, out double energy);
        long tDict = BenchDictionary(100_000, out long dictSum);

        Console.WriteLine($"BinaryTrees(14):   {tTree,5} ms  (check={treeCheck}, gc={GC.CollectionCount(0)})");
        Console.WriteLine($"Sieve(2M):         {tSieve,5} ms  (primes={primes})");
        Console.WriteLine($"Array.Sort(200k):  {tSort,5} ms  (check={sortCheck})");
        Console.WriteLine($"N-Body(1M steps):  {tNBody,5} ms  (energy={energy:F9})");
        Console.WriteLine($"Dictionary(100k):  {tDict,5} ms  (sum={dictSum})");
        return (primes == 148933 && treeCheck == 3156655) ? 0 : 1;
    }
}

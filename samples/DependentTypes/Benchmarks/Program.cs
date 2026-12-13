using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Tensors;

// These calls are intentionally out of line for optional JIT inspection.
if (Dimensions.Read<123456789>() != 123456789 || Dimensions.Rank<[2, 3, 4]>() != 3)
    throw new InvalidOperationException("Unexpected dimension or rank.");

Console.WriteLine(Vector.IsHardwareAccelerated
    ? $"SIMD enabled ({Vector<float>.Count} floats per vector)"
    : "Scalar fallback");
Console.WriteLine("    M    K    N      ns/op      B/op");
Run<4, 4, 4>(200_000);
Run<9, 13, 7>(40_000);
Run<32, 32, 32>(2_500);
Run<64, 64, 64>(300);
Run<128, 128, 128>(50);
Run<72, 150, 257>(30);

static void Run<const int M, const int K, const int N>(int iterations)
    where M > 0 where K > 0 where N > 0
{
    var a = new Tensor<float, [M, K]>(Input(M * K));
    var b = new Tensor<float, [K, N]>(Input(K * N));

    // Warm up all closed types and check a result independently.
    float expected = 0;
    for (int k = 0; k < K; k++)
        expected += a.Values[k] * b.Values[k * N];
    for (int i = 0; i < 16; i++)
        if ((a * b).Values[0] != expected)
            throw new InvalidOperationException("Incorrect matrix product.");

    // Time the public operation, including the output tensor and its storage.
    Span<double> times = stackalloc double[7];
    long bytes = 0;
    for (int sample = 0; sample < times.Length; sample++)
    {
        double sum = 0;
        long startBytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < iterations; i++)
            sum += (a * b).Values[0];
        times[sample] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
        bytes += GC.GetAllocatedBytesForCurrentThread() - startBytes;
        if (sum != expected * (double)iterations)
            throw new InvalidOperationException("Incorrect checksum.");
    }
    times.Sort();
    Console.WriteLine($"{M,5}{K,5}{N,5}{times[times.Length / 2],11:F0}{bytes / times.Length / iterations,10}");

    static float[] Input(int count)
    {
        var data = new float[count];
        for (int i = 0; i < count; i++)
            data[i] = i % 7 + 1;
        return data;
    }
}

static class Dimensions
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Read<const int N>() => N;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Rank<const int[] Shape>() => Shape.Length;
}

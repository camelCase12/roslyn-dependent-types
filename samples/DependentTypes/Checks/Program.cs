using System.Runtime.CompilerServices;
using DependentTypes;
using Tensors;

// Compare the library with an independent loop order on rectangular, batched
// and empty inputs. Both operands and the result remain generic in this code.
Product<1, 2, 3, 4>();
Product<3, 4, 2, 7>();
Product<2, 9, 13, 5>();
Product<3, 5, 6, 64>();
Product<2, 7, 13, 65>();
Product<2, 3, 0, 4>();
Product<2, 0, 2, 4>();
Product<2, 3, 4, 0>();
Product<0, 2, 4, 3>();

Tensor<int, [2, 3]> matrix = [1, 2, 3, 4, 5, 6];
Require(matrix.At<0, 0>() == 1 && matrix.At<1, 2>() == 6);
Require(matrix.Values.Overlaps(matrix.Flatten().Values));
Require(matrix.Values.Overlaps(matrix.Reshape<[1, 3, 2]>().Values));
Require(matrix.Values.SequenceEqual(matrix.Transpose().Transpose().Values));
Require(matrix.Transpose().Values.SequenceEqual([1, 4, 2, 5, 3, 6]));
Tensor<int, [0]> empty = [];
Tensor<int, [6]> vector = matrix.Flatten().Concat(empty);
Require(vector.Dot(vector) == 91);
Require(empty.Dot(empty) == 0);
Tensor<decimal, [1, 2]> a = [1.5m, 2m];
Tensor<decimal, [2, 1]> b = [2m, 7m];
Require((a * b).At<0, 0>() == 17m);
Tensor<float, [1, 2]> coefficients = [0.5f, -1f];
var rows = new Tensor<float, [2, 33]>(Enumerable.Range(0, 66).Select(x => (float)x).ToArray());
var difference = coefficients * rows;
for (int i = 0; i < 33; i++)
    Require(difference.Values[i] == 0.5f * i - (i + 33));
Tensor<double, []> scalar = [1.25];
Require(scalar.Flatten().Values.SequenceEqual([1.25]));
Require(Tensor<int, [50000, 50000, 0]>.Length == 0);
Require(Tensor<int, [0, 50000, 50000]>.Length == 0);

int[] data = [1, 2, 3];
Tensor<int, [3]> copied = [..data];
data[0] = 0;
Require(copied.Values[0] == 1);
Throws<ArgumentException>(() => { Tensor<int, [2]> bad = [..data]; });
Throws<ArgumentException>(() => _ = new Tensor<int, [3]>(1, 2));

var read = new ReadDimension();
foreach (int size in new[] { 0, 1, 9, 10, 42, 128, 1_000_000, int.MaxValue })
    Require(Dimension.With(size, read) == size);
Throws<ArgumentOutOfRangeException>(() => Dimension.With(-1, read));
Require(Dimension.With(104, new ReadType()) == typeof(Tensor<int, [1, 104]>));

for (int i = 0; i < 1000; i++)
    Require(ShapeRead() == 6 && Rank<[2, 3]>() == 2 && Read<128>() == 128);

long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 10000; i++)
    Require(ShapeRead() == 6 && Rank<[2, 3]>() == 2 && Read<128>() == 128);
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
Require(allocated == 0);
Console.WriteLine("Tensor checks passed. Warmed dimension and shape reads allocated 0 bytes.");

static void Product<const int B, const int M, const int K, const int N>()
    where B >= 0 where M >= 0 where K >= 0 where N >= 0
{
    var random = new Random(42);
    var lhs = new int[B * M * K];
    var rhs = new int[B * K * N];
    for (int i = 0; i < lhs.Length; i++) lhs[i] = random.Next(-8, 9);
    for (int i = 0; i < rhs.Length; i++) rhs[i] = random.Next(-8, 9);

    var left = new Tensor<int, [B, M, K]>(lhs);
    var right = new Tensor<int, [B, K, N]>(rhs);
    Tensor<int, [B, M, N]> output = left * right;
    Require(output.Values.Length == B * M * N);
    Require(output.Values.SequenceEqual(left.MatMul(right).Values));
    for (int batch = 0; batch < B; batch++)
        for (int row = 0; row < M; row++)
            for (int col = 0; col < N; col++)
            {
                int total = 0;
                for (int k = 0; k < K; k++)
                    total += lhs[batch * (M * K) + row * K + k] * rhs[batch * (K * N) + k * N + col];

                Require(output.Values[batch * (M * N) + row * N + col] == total);
            }
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int ShapeRead()
{
    var s = Tensor<int, [2, 3]>.Dimensions;
    return s[0] * s[1];
}

[MethodImpl(MethodImplOptions.NoInlining)]
static int Rank<const int[] S>() => S.Length;

[MethodImpl(MethodImplOptions.NoInlining)]
static int Read<const int N>() => N;

static void Require(bool condition, [CallerArgumentExpression(nameof(condition))] string? test = null)
{
    if (!condition) throw new InvalidOperationException(test);
}

static void Throws<T>(Action operation) where T : Exception
{
    try { operation(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

sealed class ReadDimension : IDimensionAction<int>
{
    public int Invoke<const int N>() where N >= 0 => N;
}

sealed class ReadType : IDimensionAction<Type>
{
    public Type Invoke<const int N>() where N >= 0 => typeof(Tensor<int, [1, N]>);
}

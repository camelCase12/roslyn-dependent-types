using System.Numerics;
using System.Runtime.CompilerServices;

namespace Tensors;

/// <summary>A dense row-major tensor with a statically known shape.</summary>
[CollectionBuilder(typeof(Tensor), nameof(Tensor.Create))]
public sealed class Tensor<T, const int[] Shape> where T : INumber<T>
{
    private readonly T[] _values;

    public static ReadOnlySpan<int> Dimensions => Shape;
    public static int Length { get; } = Tensor.ElementCount(Shape);
    public ReadOnlySpan<T> Values => _values;
    internal Span<T> Destination => _values;
    public ReadOnlySpan<T>.Enumerator GetEnumerator() => Values.GetEnumerator();

    public Tensor()
    {
        _values = new T[Length];
        if (!EqualityComparer<T>.Default.Equals(T.Zero, default))
            _values.AsSpan().Fill(T.Zero);
    }

    public Tensor(params ReadOnlySpan<T> values)
    {
        // Validate incoming untyped data just once, at the boundary.
        if (values.Length != Length)
            throw new ArgumentException($"Expected {Length} elements, received {values.Length}.", nameof(values));

        _values = values.ToArray();
    }

    // Views share the original storage. The where clauses are checked by the
    // caller's compiler, including when this library is a separate assembly.
    private Tensor(T[] storage) => _values = storage;

    public Tensor<T, NewShape> Reshape<const int[] NewShape>()
        where NewShape.Product() == Shape.Product()
        => new(_values);

    public Tensor<T, [Size]> Flatten<const int Size>()
        where Size == Shape.Product()
        => new(_values);

    public override string ToString() =>
        $"[{string.Join(", ", Shape.ToArray())}]  [{string.Join(", ", _values)}]";
}

public static class Tensor
{
    // The extra const argument is inferred from the literal's element count.
    public static Tensor<T, Shape> Create<T, const int[] Shape, const int Count>(ReadOnlySpan<T> values)
        where T : INumber<T> where Count == Shape.Product() => new(values);

    // A spread may only have a runtime length. Validate it on entry.
    public static Tensor<T, Shape> Create<T, const int[] Shape>(ReadOnlySpan<T> values)
        where T : INumber<T> => new(values);

    internal static int ElementCount(ReadOnlySpan<int> shape)
    {
        if (shape.Contains(0))
            return 0;
        int product = 1;
        foreach (int size in shape)
            product = checked(product * size);
        return product;
    }

    extension<T, const int[] Batch, const int M, const int N, const int P>(Tensor<T, [..Batch, M, N]>)
        where T : INumber<T>
    {
        public static Tensor<T, [..Batch, M, P]> operator *(
            Tensor<T, [..Batch, M, N]> left,
            Tensor<T, [..Batch, N, P]> right) => MatMul(left, right);
    }

    extension<T, const int M, const int N>(Tensor<T, [M, N]> matrix) where T : INumber<T>
    {
        public T At<const int Row, const int Column>()
            where Row >= 0 where Row < M
            where Column >= 0 where Column < N
            => matrix.Values[Row * N + Column];
    }

    public static Tensor<T, [Length]> Concat<T, const int M, const int N, const int Length>(
        this Tensor<T, [M]> left, Tensor<T, [N]> right)
        where T : INumber<T>
        where Length == M + N
    {
        var result = new Tensor<T, [Length]>();
        left.Values.CopyTo(result.Destination);
        right.Values.CopyTo(result.Destination[M..]);
        return result;
    }

    public static T Dot<T, const int N>(this Tensor<T, [N]> left, Tensor<T, [N]> right)
        where T : INumber<T>
    {
        T sum = T.Zero;
        for (int i = 0; i < N; i++)
            sum += left.Values[i] * right.Values[i];
        return sum;
    }

    public static Tensor<T, [..Batch, M, P]> MatMul<T, const int[] Batch, const int M, const int N, const int P>(
        this Tensor<T, [..Batch, M, N]> left,
        Tensor<T, [..Batch, N, P]> right)
        where T : INumber<T>
    {
        var result = new Tensor<T, [..Batch, M, P]>();
        var destination = result.Destination;
        if (destination.IsEmpty || N == 0)
            return result;

        var lhs = left.Values;
        var rhs = right.Values;
        int batches = destination.Length / (M * P);
        for (int b = 0; b < batches; b++)
        {
            for (int i = 0; i < M; i++)
            {
                var output = destination.Slice((b * M + i) * P, P);
                var row = lhs.Slice((b * M + i) * N, N);
                for (int k = 0; k < N; k++)
                {
                    T scale = row[k];
                    var input = rhs.Slice((b * N + k) * P, P);
                    // A closed P and T let the JIT discard the vector path
                    // for short rows and unsupported numbers such as decimal.
                    int j = 0;
                    if (Vector.IsHardwareAccelerated && Vector<T>.IsSupported && P >= Vector<T>.Count)
                    {
                        var factor = new Vector<T>(scale);
                        for (; j <= P - Vector<T>.Count; j += Vector<T>.Count)
                        {
                            var addend = new Vector<T>(input[j..]);
                            var prior = new Vector<T>(output[j..]);
                            (prior + factor * addend).CopyTo(output[j..]);
                        }
                    }
                    for (; j < P; j++)
                        output[j] += scale * input[j];
                }
            }
        }
        return result;
    }

    public static Tensor<T, [..Batch, N, M]> Transpose<T, const int[] Batch, const int M, const int N>(
        this Tensor<T, [..Batch, M, N]> source)
        where T : INumber<T>
    {
        var result = new Tensor<T, [..Batch, N, M]>();
        var input = source.Values;
        var output = result.Destination;
        if (output.IsEmpty)
            return result;

        int batches = output.Length / (M * N);
        for (int b = 0; b < batches; b++)
            for (int i = 0; i < M; i++)
                for (int j = 0; j < N; j++)
                    output[(b * N + j) * M + i] = input[(b * M + i) * N + j];

        return result;
    }
}

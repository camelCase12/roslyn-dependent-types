using DependentTypes;
using Tensors;

Tensor<int, [2, 3]> a =
[
    1, 2, 3,
    4, 5, 6
];

Tensor<int, [3, 2]> b =
[
    7,  8,
    9, 10,
   11, 12
];

Tensor<int, [2, 2]> c = a * b;
Console.WriteLine($"a * b       = {c}");
Check(c, [58, 64, 139, 154]);
if (c.At<1, 0>() != 139)
    throw new InvalidOperationException("Unexpected matrix element.");

var gram = a * a.Transpose();
Console.WriteLine($"a * aᵀ      = {gram}");
Check(gram, [14, 32, 32, 77]);

var left = new Tensor<int, [2, 1, 3]>(1, 2, 3, 4, 5, 6);
var right = new Tensor<int, [2, 3, 1]>(1, 1, 1, 2, 2, 2);
var batched = left.MatMul(right);
Console.WriteLine($"batched     = {batched}");
Check(batched, [6, 30]);

var reshaped = a.Reshape<[3, 2]>();
Console.WriteLine($"reshaped    = {reshaped}");
Tensor<int, [6]> vector = reshaped.Flatten();
Console.WriteLine($"flattened   = {vector}");
Check(vector, [1, 2, 3, 4, 5, 6]);

Tensor<int, [12]> combined = vector.Concat(b.Flatten());
Console.WriteLine($"concatenated = {combined}");
Check(combined, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]);

var empty = new Tensor<int, [2, 0]>() * new Tensor<int, [0, 3]>();
Check(empty, [0, 0, 0, 0, 0, 0]);

// The length of a row can also come from outside the program. Bind it
// once, then the same static rules apply inside the operation.
int[] row = args.Length == 0 ? [1, 2, 3] : Array.ConvertAll(args, int.Parse);
var squaredNorm = Dimension.With(row.Length, new SquaredNorm(row));
Console.WriteLine($"row * rowᵀ  = {squaredNorm}");
if (squaredNorm != row.Aggregate(0, (sum, x) => sum + x * x))
    throw new InvalidOperationException("Wrong squared norm.");

static void Check<const int[] Shape>(Tensor<int, Shape> actual, ReadOnlySpan<int> expected)
{
    if (!actual.Values.SequenceEqual(expected))
        throw new InvalidOperationException($"Unexpected result {actual}.");
}

sealed class SquaredNorm(int[] row) : IDimensionAction<int>
{
    public int Invoke<const int N>() where N >= 0
    {
        var vector = new Tensor<int, [1, N]>(row);
        Tensor<int, [1, 1]> product = vector * vector.Transpose();
        return product.Values[0];
    }
}

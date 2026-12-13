using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// Compare generic proofs with exhaustive evaluation over small, disjoint
// intervals. Include both ends of Int32 so overflow isn't a rare random event.
internal static class ProofChecks
{
    public static void Run(CSharpCompilation baseline, CSharpParseOptions options)
    {
        int[][] values =
        [
            [int.MinValue, int.MinValue + 1], [-46341, -46340], [-3, -2, -1],
            [-1, 0, 1], [0], [1, 2, 3], [46340, 46341], [int.MaxValue - 1, int.MaxValue]
        ];
        int[][] ranks = [[0], [0, 1], [1, 2], [2, 3], [31, 32]];
        int total = 0, proven = 0;
        foreach (string op in new[] { "+", "-", "*", "/", "%" })
        {
            string term = $"A {op} B";
            Check($"{term} == {term}", values, (a, b) => Compute(a, b) is not null, exact: true);
            Check($"{term} >= 0", values, (a, b) => Compute(a, b) is >= 0);
            Check($"{term} < 10", values, (a, b) => Compute(a, b) is < 10);
            Check($"{term} != 0", values, (a, b) => Compute(a, b) is int result && result != 0);

            int? Compute(int a, int b)
            {
                try
                {
                    return checked(op switch
                    {
                        "+" => a + b,
                        "-" => a - b,
                        "*" => a * b,
                        "/" => a / b,
                        "%" => a % b,
                        _ => throw new InvalidOperationException()
                    });
                }
                catch (ArithmeticException)
                {
                    return null;
                }
            }
        }
        Check("A[B] >= 0", ranks, (rank, axis) => axis >= 0 && axis < rank, exact: true, shape: true);
        Check("A[^B] >= 0", ranks, (rank, axis) => axis > 0 && axis <= rank, exact: true, shape: true);
        Console.WriteLine($"Cross-checked {total} generic obligations against concrete inputs. {proven} proven.");

        void Check(string predicate, int[][] first, Func<int, int, bool> valid, bool exact = false, bool shape = false)
        {
            string type = shape ? "int[]" : "int";
            string bound = shape ? "X.Length" : "X";
            var source = new StringBuilder();
            source.AppendLine($"class Require<const {type} A, const int B> where {predicate} {{ }}");
            source.AppendLine("class Caller {");
            var cases = new List<(string Method, bool Valid)>();
            foreach (var xs in first)
            {
                foreach (var ys in values)
                {
                    var method = $"static Require<X, Y> F{cases.Count}<const {type} X, const int Y>() " +
                        $"where {bound} >= {xs[0]} where {bound} <= {xs[^1]} " +
                        $"where Y >= {ys[0]} where Y <= {ys[^1]} => new();";
                    cases.Add((method, xs.All(x => ys.All(y => valid(x, y)))));
                    source.AppendLine(method);
                }
            }
            source.AppendLine("}");

            var tree = CSharpSyntaxTree.ParseText(source.ToString(), options);
            var rejected = new HashSet<int>();
            foreach (var diagnostic in baseline.AddSyntaxTrees(tree).GetDiagnostics())
            {
                if (diagnostic.Severity != DiagnosticSeverity.Error)
                    continue;
                int index = diagnostic.Location.GetLineSpan().StartLinePosition.Line - 2;
                if (diagnostic.Id != "CS9417" || (uint)index >= (uint)cases.Count)
                    throw new InvalidOperationException($"{predicate}\n{diagnostic}");
                rejected.Add(index);
            }

            for (int i = 0; i < cases.Count; i++)
            {
                bool accepted = !rejected.Contains(i);
                // Interval arithmetic can conservatively decline to prove a
                // predicate, but every accepted instantiation must be safe.
                if ((accepted || exact) && accepted != cases[i].Valid)
                    throw new InvalidOperationException($"Unexpected proof result ({accepted}) for {predicate}\n{cases[i].Method}");
                total++;
                if (accepted)
                    proven++;
            }
        }
    }
}

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

internal static class ConcurrencyChecks
{
    public static void Run(CSharpCompilation baseline, CSharpParseOptions options)
    {
        const string library = """
            public sealed class Width<const int N> where N >= 0 { public int Size => N; }
            public sealed class Grid<const int[] S>
            {
                public Width<N> Row<const int N>() where N == S[^1] => new();
                public int Rank => S.Length;
            }
            public static class Ops
            {
                public static Grid<[..B, M, P]> Multiply<const int[] B, const int M, const int N, const int P>(
                    Grid<[..B, M, N]> a, Grid<[..B, N, P]> b) => new();
            }
            """;
        var trees = Enumerable.Range(1, 32).Select(i => CSharpSyntaxTree.ParseText($$"""
            public static class User{{i}}
            {
                const int K = {{i * 101}};
                public static Grid<[3, {{i}}, 12]> Product(Grid<[3, {{i}}, K]> x, Grid<[3, K, 12]> y)
                    => Ops.Multiply(x, y);
                public static Width<12> Row(Grid<[3, {{i}}, 12]> matrix) => matrix.Row();
            }
            """, options, path: $"User{i}.cs")).ToArray();

        var compilation = baseline.WithOptions(baseline.Options.WithConcurrentBuild(true).WithDeterministic(true))
            .AddSyntaxTrees(CSharpSyntaxTree.ParseText(library, options, path: "Library.cs"))
            .AddSyntaxTrees(trees);
        var emissions = new ConcurrentBag<string>();
        var parallelism = new ParallelOptions { MaxDegreeOfParallelism = 8 };

        // Race lazy symbol completion and emission against IDE-style queries.
        Parallel.For(0, trees.Length * 4, parallelism, i =>
        {
            if (i % 17 == 0)
            {
                using var image = new MemoryStream();
                var result = compilation.Emit(image);
                if (!result.Success)
                    throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
                emissions.Add(Convert.ToHexString(SHA256.HashData(image.ToArray())));
            }
            var tree = trees[i % trees.Length];
            var model = compilation.GetSemanticModel(tree);
            foreach (var call in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method ||
                    model.GetTypeInfo(call).Type is not INamedTypeSymbol result ||
                    !SymbolEqualityComparer.Default.Equals(method.ReturnType, result))
                    throw new InvalidOperationException($"Inconsistent binding for {call}");
            }
        });
        if (emissions.Distinct().Count() != 1)
            throw new InvalidOperationException("Concurrent deterministic emissions differ.");

        // Edit only one occurrence of K. A stale type argument in a reused
        // subtree could either hide this conflict or leave it after undo.
        Parallel.ForEach(trees, parallelism, tree =>
        {
            var text = tree.GetText();
            var span = new TextSpan(text.ToString().IndexOf("K, 12", StringComparison.Ordinal), 1);
            foreach (var replacement in new[] { "K + 1", "K +", "(K)", "K /* same */" })
            {
                var editedText = text.WithChanges(new TextChange(span, replacement));
                var edited = tree.WithChangedText(editedText);
                var fresh = CSharpSyntaxTree.ParseText(editedText, options, tree.FilePath);
                if (!edited.GetRoot().IsEquivalentTo(fresh.GetRoot()) || edited.GetRoot().ToFullString() != editedText.ToString())
                    throw new InvalidOperationException($"Incremental parse mismatch for {replacement}");

                var updated = compilation.ReplaceSyntaxTree(tree, edited);
                var errors = updated.GetSemanticModel(edited).GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
                bool expected = replacement switch
                {
                    "K + 1" => errors is [{ Id: "CS9413" }],
                    "K +" => errors.Length > 0,
                    _ => errors.Length == 0
                };
                if (!expected)
                    throw new InvalidOperationException($"Unexpected diagnostics for {replacement}\n{string.Join<Diagnostic>("\n", errors)}");

                var restored = edited.WithChangedText(text);
                if (updated.ReplaceSyntaxTree(edited, restored).GetSemanticModel(restored).GetDiagnostics()
                    .Any(d => d.Severity == DiagnosticSeverity.Error))
                    throw new InvalidOperationException("A diagnostic survived undo.");
            }
        });
        Console.WriteLine($"{emissions.Count} byte-identical assemblies from {trees.Length} clients and {trees.Length * 4} edit/undo cycles passed.");
    }
}

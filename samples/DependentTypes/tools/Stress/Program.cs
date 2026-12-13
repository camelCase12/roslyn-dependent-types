using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// A Debug assertion should identify its input just like any other failure.
Trace.Listeners.Clear();
Trace.Listeners.Add(new ThrowingTraceListener());

var options = new CSharpParseOptions(LanguageVersion.Preview)
    .WithFeatures([new KeyValuePair<string, string>("dependent-types", "true")]);
var referenceDirectory = Path.GetDirectoryName(typeof(int).Assembly.Location)!;
var baseline = CSharpCompilation.Create(
    "Stress",
    references:
    [
        MetadataReference.CreateFromFile(typeof(int).Assembly.Location),
        MetadataReference.CreateFromFile(Path.Combine(referenceDirectory, "System.Runtime.dll")),
        MetadataReference.CreateFromFile(Path.Combine(referenceDirectory, "System.Console.dll")),
        MetadataReference.CreateFromFile(typeof(DependentTypes.Dimension).Assembly.Location)
    ],
    options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, concurrentBuild: false));

ProofChecks.Run(baseline, options);
ConcurrencyChecks.Run(baseline, options);

int total = 0, emitted = 0, failures = 0;
foreach (var (text, isSeed) in Inputs(options))
{
    total++;
    try
    {
        var tree = CSharpSyntaxTree.ParseText(text, options);
        var root = tree.GetRoot();
        if (root.ToFullString() != text)
            throw new InvalidOperationException("Syntax tree did not preserve the input.");
        var normalized = root.NormalizeWhitespace();
        if (isSeed)
        {
            var formatted = normalized.ToFullString();
            var reparsed = CSharpSyntaxTree.ParseText(formatted, options).GetRoot();
            if (!SyntaxFactory.AreEquivalent(root, reparsed) || reparsed.NormalizeWhitespace().ToFullString() != formatted)
                throw new InvalidOperationException("Whitespace normalization changed the program or was unstable.");
        }

        var compilation = baseline.AddSyntaxTrees(tree);
        var diagnostics = compilation.GetDiagnostics();
        foreach (var diagnostic in diagnostics)
            _ = diagnostic.ToString();

        // IDEs ask about incomplete expressions, including broken type arguments.
        var model = compilation.GetSemanticModel(tree);
        foreach (var expression in root.DescendantNodes().OfType<ExpressionSyntax>())
        {
            _ = model.GetTypeInfo(expression).Type?.ToDisplayString();
            _ = model.GetSymbolInfo(expression).Symbol?.ToDisplayString();
            _ = model.GetConstantValue(expression);
            _ = model.GetOperation(expression);
        }

        var result = compilation.Emit(Stream.Null);
        if (result.Success)
            emitted++;
        else if (isSeed)
            throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Input {total} failed\n{text}\n{exception}");
        if (++failures == 10)
            break;
    }
}
Console.WriteLine($"Tested {total} programs. {emitted} compiled successfully. {failures} unexpected failures.");
return failures == 0 ? 0 : 1;

static IEnumerable<(string Source, bool IsSeed)> Inputs(CSharpParseOptions options)
{
    // Exercise type, expression, base-list and predicate contexts separately.
    string[] expressions =
    [
        "(2>>3)", "(4 << 3)", "(-1 >>> 1)", "(1 | 2)", "(10 & 3)", "~1", "(3 ^ 1)", "(~-1)", "(int)(2.5)",
        "sizeof(int)", "sizeof(string)", "sizeof(N)", "sizeof(C)", "default(int)", "default(N)",
        "checked(2 + 1)", "checked(N + 1)", "checked(C.M())", "unchecked(int.MaxValue + 1)",
        "checked(2147483647+1)", "N.Name", "'a'", "char.MaxValue", "int.MaxValue + 1", "byte.MaxValue",
        "D.Field", "(N.M)", "S[^1]", "S[0]", "[checked(N + 1)]", "S.Length", "S.Product()", "[S.Product()]",
        "((true ? 1 : 2))", "[N = N]", "[throw null]", "(stackalloc int[1])", "(unchecked(4))", "0", "-1", "N",
        "null", "3 + N", "1+", "---3", "[1,2]", "[]", "[1, ..S]", "[..S,1]", "N * N", "(C.M())", "(N)",
        "((byte)1)", "[this.X]", "[()=>0]", "(true ? 3 : 4)", "0xFF", "-2147483648", "[default]", "(1 << 3)",
        "int.MaxValue", "C.Count", "C.Count + 1", "1/0", "2147483648", "[0, -1]", "[3, 4, 5]", "[..]",
        "[2,3,]", "[M(2)]", "[new object()]", "([1])", "(nameof(M))", "[a?.b]", "..", "[...S,1]", "[N + 1]",
        "int", "[][,]", "[]/", "[", "[,]", "..S", "[0..]", "[n]", "[S.Length]", "[S[0]]", "[ref T]",
        "global::C.Count", "dynamic", "[stackalloc int[1]]", "[sizeof(int)]", "(checked(1+2))", "C<int>.Count",
        "A.B.C", "(x=>x)"
    ];
    foreach (string e in expressions)
    {
        yield return ($"class V<const int Size>{{}} class C<const int N,const int[] S> {{ const int Count=2; public V<{e}> F() => new(); }}", false);
        yield return ($"class C {{ static int M<const int N>()=>N; int F(int n)=>M<{e}>(); }}", false);
        yield return ($"class D : V<{e}> {{}} class V<const int N> {{}}", false);
        yield return ($"class C<const int N, const int[] S> where N == {e} {{}}", false);
        yield return ($"class C<const int N, const int[] S> where S[{e}] >= 0 {{}}", false);
        yield return ($"class V<const int Size>{{}} class C<const int N> {{ V<{e}> x = new(); }}", false);
        yield return ($"class S<const int[] T>{{}} class C {{ object F(int n)=>new S<{e}>(); }}", false);
    }

    // Each seed must compile. Its mutations may fail with ordinary diagnostics.
    string[] seeds =
    [
        "class B<const int N> { } class D : B<D.Width+1> { public const int Width = 3; }",
        "class C<const int N> where N > 0 { public int M() => N; } class D { void F() { var x = new C<checked(3 + 5)>(); } }",
        "class V<const int[] S> where S.Length == 2 where S[0] == S[1] { public int Count => S.Length; }",
        "class V<const int[] S>{ } class D { V<[1,2]> F<const int N>() where N == 0 => new V<[1,2]>(); }",
        "interface I { void F<const int X>() where X > 0; } class D : I { public void F<const int Size>() where Size > 0 {} }",
        "class A<const int N> { public virtual int M<const int X>() where X > N => X; } class B : A<5> { public override int M<const int X>() => X; }",
        "class C<const int N> { public int F() { const byte count = 4; var other = new C<count>(); return other.F() + N; } }",
        "class M<const int[] S> {} static class E { extension<const int X, const int Y>(M<[X, Y]> m) { public int At<const int I>() where I < X => Y; } }",
        "class T<const int[] S> { public int N => S.Length; } class C { public T<[..B,M,N]> F<const int[] B, const int M, const int N>(T<[..B,M,N]> x) where M > 0 => x; }",
        "class C<const int N> where N >= 0 { public C<Size> M<const int Size>() where Size == N * 2 where Size >= 0 => new(); }",
        "class X<T, const int[] S> where T : struct { public X<T, Z> M<const int[] Z>() where Z.Product() == S.Product() => new(); }",
        "class C<const int N> { public int M() { const int Y = 3; C<Y> x = new(); return N + x.M(); } }",
        "class Row<const int[] S> where S[^1] >= 0 { public int N => S[^1]; }",
        "class C { static int F<const int N>() => N; public int G() => F<3>(); }"
    ];
    string[] replacements = ["", " ", ",", ">", "[", "const", "N"];
    foreach (var source in seeds)
    {
        yield return (source, true);
        var root = CSharpSyntaxTree.ParseText(source, options).GetRoot();
        foreach (var token in root.DescendantTokens().Where(token => !token.Span.IsEmpty))
            foreach (var replacement in replacements)
                yield return (source.Remove(token.SpanStart, token.Span.Length).Insert(token.SpanStart, replacement), false);
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Test.Utilities;
using Microsoft.CodeAnalysis.Test.Utilities;
using Roslyn.Test.Utilities;
using Xunit;

namespace Microsoft.CodeAnalysis.CSharp.UnitTests;

public sealed class DependentTypesTests : CSharpTestBase
{
    private static readonly CSharpParseOptions s_options =
        TestOptions.RegularPreview.WithFeature(Feature.DependentTypes);

    private static readonly Lazy<MetadataReference> s_runtime = new(() =>
    {
        using var reader = new StreamReader(typeof(DependentTypesTests).Assembly.GetManifestResourceStream("ValueArguments.cs")!);
        var runtime = CreateCompilation(reader.ReadToEnd(), targetFramework: TargetFramework.NetCoreApp,
            options: TestOptions.ReleaseDll, assemblyName: "ValueArguments");
        runtime.VerifyEmitDiagnostics();
        return runtime.EmitToImageReference();
    });

    private static CSharpCompilation Compile(string source, bool exe = false, params MetadataReference[] references)
        => CreateCompilation(source, references: [s_runtime.Value, .. references],
            options: exe ? TestOptions.ReleaseExe : TestOptions.ReleaseDll,
            parseOptions: s_options, targetFramework: TargetFramework.NetCoreApp);

    private const string TensorLibrary = """
        public sealed class Tensor<T, const int[] Shape>
        {
            public int Rank => Shape.Length;
            public int Dimension(int axis) => Shape[axis];
            public override string ToString() => string.Join(", ", Shape.ToArray());
        }

        public static class Operators
        {
            public static Tensor<T, [..Batch, M, P]> Multiply<T, const int[] Batch, const int M, const int N, const int P>(
                Tensor<T, [..Batch, M, N]> left, Tensor<T, [..Batch, N, P]> right) => new();

            extension<T, const int[] Batch, const int M, const int N, const int P>(Tensor<T, [..Batch, M, N]>)
            {
                public static Tensor<T, [..Batch, M, P]> operator *(
                    Tensor<T, [..Batch, M, N]> left, Tensor<T, [..Batch, N, P]> right)
                    => Multiply(left, right);
            }
        }
        """;

    [Fact]
    public void RequiresPreviewAndOptIn()
    {
        const string source = "class Buffer<const int N> { Buffer<4> Create() => new(); }";
        Assert.NotEmpty(SyntaxFactory.ParseSyntaxTree(source, TestOptions.RegularPreview).GetDiagnostics());
        Assert.NotEmpty(SyntaxFactory.ParseSyntaxTree(source, s_options.WithLanguageVersion(LanguageVersion.CSharp15)).GetDiagnostics());
        var tree = SyntaxFactory.ParseSyntaxTree(source, s_options);
        Assert.Empty(tree.GetDiagnostics());
        Assert.Equal(source, tree.GetRoot().ToFullString());
        var parameter = tree.GetRoot().DescendantNodes().OfType<TypeParameterSyntax>().Single();
        Assert.Equal(SyntaxKind.ConstKeyword, parameter.ConstKeyword.Kind());
        Assert.Equal("int", parameter.Type!.ToString());
        Assert.Equal("N", parameter.Identifier.ValueText);
        var argument = tree.GetRoot().DescendantNodes().OfType<ValueTypeArgumentSyntax>().Single();
        Assert.Equal(SyntaxKind.NumericLiteralExpression, argument.Expression.Kind());
    }

    [Fact]
    public void ConstantsCanonicalizeAndExecute()
    {
        const string source = """
            using System;
            readonly struct Buffer<T, const int N>
            {
                public int Size => N;
            }
            class C
            {
                const int Width = 0x10;
                static int Read<const int N>() => N;
                static void Main()
                {
                    const int height = 3;
                    Buffer<byte, 48> b = new Buffer<byte, Width * height>();
                    Console.WriteLine(b.Size);
                    Console.WriteLine(Read<height>());
                    Console.WriteLine(Read<C.Width>());
                    Console.WriteLine(Read<-2147483648>());
                    Console.WriteLine(Read<2147483647>());
                    Console.WriteLine(Read<1 + 2 * 3>());
                    Console.WriteLine(Read<0>());
                }
            }
            """;
        CompileAndVerify(Compile(source, exe: true), expectedOutput: """
            48
            3
            16
            -2147483648
            2147483647
            7
            0
            """, verify: Verification.Fails with
        {
            // The test verifier does not understand the constrained static
            // interface calls that implement a read of N.
            ILVerifyMessage = """
                    [get_Size]: Call not allowed on abstract methods. { Offset = 0x6 }
                    [get_Size]: Missing callvirt following constrained prefix. { Offset = 0x6 }
                    [Read]: Call not allowed on abstract methods. { Offset = 0x6 }
                    [Read]: Missing callvirt following constrained prefix. { Offset = 0x6 }
                    """
        }).VerifyDiagnostics();
    }

    [Fact]
    public void BatchedOperatorAcrossMetadataBoundary()
    {
        var library = Compile(TensorLibrary).EmitToImageReference();
        const string source = """
            using System;
            class C
            {
                static void Main()
                {
                    var x = new Tensor<float, [8, 16, 2, 3]>();
                    var y = new Tensor<float, [8, 16, 3, 5]>();
                    Tensor<float, [8, 16, 2, 5]> product = x * y;
                    Console.WriteLine(product);
                    Console.WriteLine(product.Rank);
                    Console.WriteLine(product.Dimension(2));
                    Console.WriteLine(Operators.Multiply(new Tensor<int, [3, 2]>(), new Tensor<int, [2, 4]>()));
                    Console.WriteLine(new Tensor<int, []>().Rank);
                }
            }
            """;
        CompileAndVerify(Compile(source, true, library), expectedOutput: """
            8, 16, 2, 5
            4
            2
            3, 4
            0
            """).VerifyDiagnostics();
    }

    [Fact]
    public void ConflictingDimensionIsNamed()
    {
        var library = Compile(TensorLibrary).EmitToImageReference();
        const string source = """
            class C
            {
                void F(Tensor<double, [4, 7]> left, Tensor<double, [8, 3]> right)
                {
                    _ = Operators.Multiply(left, right);
                }
            }
            """;
        Compile(source, false, library).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_InconsistentDimension, "Multiply").WithArguments("N", "7", "8"));
    }

    [Fact]
    public void ConflictingBatchIsNamed()
    {
        var library = Compile(TensorLibrary).EmitToImageReference();
        const string source = """
            class C
            {
                void F(Tensor<double, [2, 4, 7]> left, Tensor<double, [5, 7, 3]> right)
                {
                    _ = Operators.Multiply(left, right);
                }
            }
            """;
        Compile(source, false, library).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_InconsistentDimension, "Multiply").WithArguments("Batch", "[2]", "[5]"));
    }

    [Fact]
    public void WrongAssignmentDisplaysShape()
    {
        const string source = """
            class Tensor<T, const int[] Shape> { }
            class C
            {
                static Tensor<byte, [4, 3]> F(Tensor<byte, [3, 4]> tensor) => tensor;
            }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_NoImplicitConv, "tensor").WithArguments("Tensor<byte, [3, 4]>", "Tensor<byte, [4, 3]>"));
    }

    [Fact]
    public void SymbolDisplayAndTypeIdentity()
    {
        const string source = """
            class Buffer<const int N> { }
            class C
            {
                public Buffer<2 + 3> A => new();
                public Buffer<5> B => new();
                public Buffer<6> Cc => new();
            }
            """;
        var comp = Compile(source);
        comp.VerifyEmitDiagnostics();
        var properties = comp.GetTypeByMetadataName("C")!.GetMembers().OfType<Symbols.PropertySymbol>().ToArray();
        Assert.Equal("Buffer<5>", properties[0].Type.ToDisplayString());
        Assert.Equal(properties[0].Type, properties[1].Type);
        Assert.NotEqual(properties[0].Type, properties[2].Type);
    }

    [Fact]
    public void ConstantArgumentRequired()
    {
        const string source = """
            class Tensor<const int[] Shape> { }
            class C
            {
                object F(int n) => new Tensor<[n, 2]>();
            }
            """;
        Compile(source).VerifyEmitDiagnostics(Diagnostic(ErrorCode.ERR_ValueArgumentRequired, "n").WithArguments("n"));
    }

    [Fact]
    public void NegativeDimension()
    {
        const string source = """
            class Tensor<const int[] Shape> { }
            class C { Tensor<[-1]> F() => new(); }
            """;
        Compile(source).VerifyEmitDiagnostics(Diagnostic(ErrorCode.ERR_InvalidShapeDimension, "-1").WithArguments("-1"));
    }

    [Fact]
    public void MissingRuntime()
    {
        const string source = "class C<const int N> { }";
        CreateCompilation(source, parseOptions: s_options).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_DependentTypesRuntime, "const int N")
                .WithArguments("System.Runtime.CompilerServices.DependentTypes.IInt32"));
    }

    [Fact]
    public void NumericComparisonsAndTuplesKeepTheirMeaning()
    {
        const string source = """
            using System;
            class C
            {
                static bool F(int a, int b) => a < 3 && b > 4;
                static int G<T>(int x) => x;
                static void Main()
                {
                    Console.WriteLine(F(2, 9));
                    Console.WriteLine(G<(int, string)>(2));
                    Console.WriteLine(5 < 8 && 16 >> 1 > 3);
                }
            }
            """;
        CompileAndVerify(Compile(source, exe: true), expectedOutput: "True\n2\nTrue").VerifyDiagnostics();
    }

    private const string ShapeOperations = """
        public sealed class Tensor<const int[] Shape>
        {
            public Tensor<NewShape> Reshape<const int[] NewShape>()
                where NewShape.Product() == Shape.Product() => new();

            public Vector<Size> Flatten<const int Size>()
                where Size == Shape.Product() => new();

            public int Rank => Shape.Length;
        }

        public sealed class Vector<const int Length>
        {
            public int Size => Length;
            public Vector<Sum> Concat<const int Other, const int Sum>(Vector<Other> right)
                where Sum == Length + Other => new();
        }
        """;

    [Fact]
    public void ResultInferenceAcrossMetadataBoundary()
    {
        var reference = Compile(ShapeOperations).EmitToImageReference();
        const string source = """
            class C
            {
                static void Main()
                {
                    var t = new Tensor<[2, 3, 4]>();
                    var view = t.Reshape<[4, 6]>();
                    Vector<24> flat = view.Flatten();
                    Vector<28> combined = flat.Concat(new Vector<4>());
                    System.Console.WriteLine(view.Rank);
                    System.Console.WriteLine(combined.Size);
                }
            }
            """;
        CompileAndVerify(Compile(source, true, reference), expectedOutput: "2\n28").VerifyDiagnostics();
    }

    [Fact]
    public void ReshapeMismatchAcrossMetadataBoundary()
    {
        var reference = Compile(ShapeOperations).EmitToImageReference();
        const string source = """
            class C
            {
                object F(Tensor<[2, 3, 4]> value) => value.Reshape<[5, 5]>();
            }
            """;
        Compile(source, false, reference).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Reshape<[5, 5]>")
                .WithArguments("NewShape.Product() == Shape.Product()", "25", "24"));
    }

    [Fact]
    public void ResultLengthCannotBeForged()
    {
        const string source = """
            class C
            {
                object F(Vector<3> value) => value.Concat<2, 8>(new Vector<2>());
            }
            """;
        Compile(ShapeOperations + Environment.NewLine + source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Concat<2, 8>")
                .WithArguments("Sum == (Length + Other)", "8", "5"));
    }

    [Fact]
    public void ConstraintOnGenericTypeCanBeForwarded()
    {
        const string source = """
            class Positive<const int Size> where Size > 0 { }
            class C
            {
                static Positive<N> Forward<const int N>() where N > 0 => new();
                static Positive<1> Test() => Forward<1>();
            }
            """;
        Compile(source).VerifyEmitDiagnostics();
    }

    [Fact]
    public void ConstraintMustBeProvenInOpenCode()
    {
        const string source = """
            class Positive<const int Size> where Size > 0 { }
            class C
            {
                static Positive<N> F<const int N>() => new();
            }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "N").WithArguments("Size > 0"));
    }

    [Fact]
    public void RepeatedPredicatesAndTypeConstraint()
    {
        const string source = """
            class C<T, const int N> where T : struct where N > 0 where N <= 32
            {
                public int Length => N;
            }
            class D
            {
                C<int, 32> A() => new();
                C<byte, 33> B() => new();
            }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "33").WithArguments("N <= 32", "33", "32"));
    }

    [Fact]
    public void ProductOnLeft()
    {
        const string source = """
            class Matrix<const int M, const int N>
            {
                public Matrix<R, C> Reshape<const int R, const int C>() where R * C == M * N => new();
                object F(Matrix<2, 6> value) => value.Reshape<3, 5>();
            }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Reshape<3, 5>")
                .WithArguments("(R * C) == (M * N)", "15", "12"));
    }

    [Fact]
    public void ConstraintArithmeticIsChecked()
    {
        const string source = """
            class Square<const int N> where N * N > 0 { }
            class C { Square<50000> F() => new(); }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintEvaluation, "50000").WithArguments("(N * N) > 0"));
    }

    [Fact]
    public void NoArbitraryCallsInConstraints()
    {
        const string source = """
            class C<const int N> where N == F() { static int F() => 2; }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_InvalidValueConstraint, "where N == F()"));
    }

    [Fact]
    public void ValueParametersAreImmutable()
    {
        const string source = """
            class C<const int N> { void F() { N++; } }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_AssgReadonlyLocal, "N").WithArguments("N"));
    }

    [Fact]
    public void ValueReadResolvesToParameter()
    {
        var compilation = Compile("class C<const int N> { int F() => N; }");
        compilation.VerifyEmitDiagnostics();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var parameter = tree.GetRoot().DescendantNodes().OfType<TypeParameterSyntax>().Single();
        var read = tree.GetRoot().DescendantNodes().OfType<ArrowExpressionClauseSyntax>().Single().Expression;
        Assert.Equal(model.GetDeclaredSymbol(parameter), model.GetSymbolInfo(read).Symbol);
        Assert.Equal(SpecialType.System_Int32, model.GetTypeInfo(read).Type!.SpecialType);
    }

    [Fact]
    public void CollidingKindsAreRejected()
    {
        const string source = """
            class Box<T> { }
            class Length<const int N> { }
            class Shape<const int[] S> { }
            class C
            {
                Box<1> A() => new();
                Length<int> B() => new();
                Shape<2> D() => new();
                Length<[3]> E() => new();
            }
            """;
        Compile(source).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueArgumentKind, "1").WithArguments("1", "T", "type"),
            Diagnostic(ErrorCode.ERR_ValueArgumentKind, "int").WithArguments("int", "N", "const int"),
            Diagnostic(ErrorCode.ERR_ValueArgumentKind, "2").WithArguments("2", "S", "const int[]"),
            Diagnostic(ErrorCode.ERR_ValueArgumentKind, "[3]").WithArguments("[3]", "N", "const int"));
    }

    [Fact]
    public void OpenDimensionsAreValidatedAtTheCallSite()
    {
        var library = Compile("""
            public class Tensor<const int[] Shape> { }
            public static class Factory
            {
                public static Tensor<[N]> Make<const int N>() => new();
                public static Tensor<[..Batch, 2, 3]> Batched<const int[] Batch>() => new();
                public static int Scalar<const int N>() => N;
            }
            """).EmitToImageReference();

        Compile("""
            class C
            {
                int Read() => Factory.Scalar<-1>();
                object Good() => Factory.Make<0>();
                object Bad() => Factory.Make<-1>();
                object TooMany() => Factory.Batched<[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]>();
            }
            """, false, library).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Make<-1>").WithArguments("N >= 0", "-1", "0"),
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Batched<[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]>")
                .WithArguments("Batch.Length <= 30", "31", "30"));
    }

    [Fact]
    public void ShapeInMethodBodyRequiresProof()
    {
        Compile("""
            class Tensor<const int[] Shape> { }
            class C
            {
                object Good<const int N>() where N > 0 => new Tensor<[N]>();
                object Bad<const int N>() => new Tensor<[N]>();
                object TooMany<const int[] S>() => new Tensor<[..S, 1]>();
                object Bounded<const int[] S>() where S.Length < 30 => new Tensor<[..S, 1]>();
            }
            """).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "N").WithArguments("N >= 0"),
            Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "..S").WithArguments("S.Length <= 31"));
    }

    [Fact]
    public void MethodTypeConstraintsMayBeStrengthened()
    {
        Compile("""
            class Small<const int N> where N >= 0 where N < 128 { }
            class C
            {
                static Small<N> Good<const int N>() where N > 0 where N <= 32 => new();
                static Small<N> Bad<const int N>() where N >= 0 where N <= 256 => new();
            }
            """).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "N").WithArguments("N < 128"));
    }

    [Fact]
    public void OverrideInheritsConstraintsWithEnclosingSubstitution()
    {
        var contract = Compile("""
            public abstract class Base<const int Minimum>
            {
                public abstract int Size<const int N>() where N >= Minimum;
            }
            """).EmitToImageReference();

        var implementation = Compile("""
            public sealed class Derived : Base<5>
            {
                public override int Size<const int Length>() => Length;
            }
            """, false, contract).EmitToImageReference();

        Compile("""
            class C
            {
                int F(Derived x) => x.Size<4>();
                int G(Derived x) => x.Size<5>();
            }
            """, false, contract, implementation).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Size<4>").WithArguments("Length >= 5", "4", "5"));
    }

    [Fact]
    public void InterfaceConstraintCannotBeStrengthened()
    {
        var contract = Compile("""
            public interface ISize
            {
                int Size<const int N>() where N >= 0;
            }
            """).EmitToImageReference();

        Compile("""
            class Good : ISize
            {
                public int Size<const int Length>() where Length >= 0 => Length;
            }
            class Explicit : ISize
            {
                int ISize.Size<const int Length>() => Length;
            }
            class Bad : ISize
            {
                public int Size<const int Length>() where Length >= 1 => Length;
            }
            """, false, contract).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ImplBadConstraints, "Size").WithArguments("Length", "Bad.Size<const int Length>()", "N", "ISize.Size<const int N>()"));
    }

    [Fact]
    public void OverrideMustDeclareTheSameKind()
    {
        Compile("""
            abstract class Base { public abstract void M<const int N>(); }
            class D : Base { public override void M<T>() { } }
            """).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueOverrideMismatch, "T").WithArguments("T", "N", "Base.M<const int N>()"));
    }

    [Fact]
    public void ShapeProductWithAZeroIsOrderIndependent()
    {
        Compile(ShapeOperations + Environment.NewLine + """
            class C
            {
                Vector<0> F(Tensor<[50000, 50000, 0]> t) => t.Flatten();
                Vector<0> G(Tensor<[0, 50000, 50000]> t) => t.Flatten();
            }
            """).VerifyEmitDiagnostics();
    }

    [Fact]
    public void IncompatibleOperatorReportsTheConflictingDimension()
    {
        var reference = Compile(TensorLibrary).EmitToImageReference();
        Compile("""
            class C
            {
                object F(Tensor<float, [2, 3]> a, Tensor<float, [4, 5]> b) => a * b;
                object G(Tensor<float, [2, 3]> a, Tensor<float, [3, 5]> b) => a * b;
                object H(Tensor<float, [2, 3]> a) => a * "invalid";
            }
            """, false, reference).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_OperatorDimensionMismatch, "*")
                .WithArguments("*", "Tensor<float, [2, 3]>", "Tensor<float, [4, 5]>", "N", "3", "4"),
            Diagnostic(ErrorCode.ERR_BadBinaryOps, "a * \"invalid\"").WithArguments("*", "Tensor<float, [2, 3]>", "string"));
    }

    [Fact]
    public void ExplicitExtensionValuesInferTheReceiverShape()
    {
        var library = Compile("""
            public class Matrix<T, const int[] S> { }
            public static class Access
            {
                extension<T, const int Rows, const int Columns>(Matrix<T, [Rows, Columns]> matrix)
                {
                    public int Offset<const int I, const int J>()
                        where I >= 0 where I < Rows
                        where J >= 0 where J < Columns => I * Columns + J;
                }
            }
            """).EmitToImageReference();

        CompileAndVerify(Compile("""
            class C
            {
                static void Main()
                {
                    var a = new Matrix<int, [2, 3]>();
                    System.Console.WriteLine(a.Offset<1, 2>());
                    System.Console.WriteLine(a.Offset<int, 2, 3, 1, 2>());
                }
            }
            """, true, library), expectedOutput: "5\n5").VerifyDiagnostics();

        Compile("""
            class C
            {
                void F(Matrix<int, [2, 3]> a)
                {
                    _ = a.Offset<2, 0>();
                    _ = a.Offset<1, -1>();
                }
            }
            """, false, library).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Offset<2, 0>").WithArguments("I < Rows", "2", "2"),
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Offset<1, -1>").WithArguments("J >= 0", "-1", "0"));
    }

    [Fact]
    public void ShapeIndicesInConstraintsAreCheckedAcrossAssemblies()
    {
        var library = Compile("""
            public class Square<const int[] Shape> where Shape.Length == 2 where Shape[0] == Shape[1] { }
            public class Row<const int Size> { }
            public class Tensor<const int[] S>
            {
                public Row<Width> FirstRow<const int Width>() where Width == S[1] => new();
                public void Check<const int Index, const int Expected>() where Expected == S[Index] { }
            }
            """).EmitToImageReference();
        Compile("""
            class C
            {
                Square<[3, 3]> A() => new();
                Square<[2, 4]> B() => new();
                Row<4> F(Tensor<[2, 4]> t) => t.FirstRow();
                void G(Tensor<[2, 4]> t)
                {
                    t.Check<0, 2>();
                    t.Check<1, 4>();
                    t.Check<1, 3>();
                    t.Check<2, 4>();
                }
            }
            """, false, library).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "[2, 4]").WithArguments("Shape[0] == Shape[1]", "2", "4"),
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Check<1, 3>").WithArguments("Expected == S[Index]", "3", "4"),
            Diagnostic(ErrorCode.ERR_ShapeIndexOutOfRange, "Check<2, 4>").WithArguments("2", "Expected == S[Index]"));
    }

    [Fact]
    public void InvalidExpressionsInSignaturesHaveDiagnostics()
    {
        Compile("""
            class Buffer<const int N> { }
            class C
            {
                Buffer<(nameof(C))> Bad() => new();
                Buffer<int.MaxValue> Good() => new();
            }
            """).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueArgumentRequired, "(nameof(C))").WithArguments("(nameof(C))"));
    }

    [Fact]
    public void IncompleteClausesSurviveSemanticQueries()
    {
        const string source = """
            class X<T, const int[] S> where T : struct
                public X<T, Z> M<const int[] Z>() where Z.Product() == S.Product() => new();
            }
            """;
        var compilation = Compile(source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        Assert.NotEmpty(compilation.GetDiagnostics());
        foreach (var expression in tree.GetRoot().DescendantNodes().OfType<ExpressionSyntax>())
        {
            _ = model.GetSymbolInfo(expression);
            _ = model.GetTypeInfo(expression);
            _ = model.GetOperation(expression);
        }
    }

    [Fact]
    public void AnalyzerCanReadValueArgumentsFromSourceAndMetadata()
    {
        var library = Compile("""
            public class Buffer<T, const int N, const int[] S> { }
            public class C
            {
                public Buffer<string, -42, [2, 128, 3]> Data => new();
                public Buffer<int, 0, []> Scalar => new();
            }
            """);

        CheckSymbols(library);
        CheckSymbols(Compile("", false, library.EmitToImageReference()));

        static void CheckSymbols(Compilation compilation)
        {
            var buffer = compilation.GetTypeByMetadataName("Buffer`3")!;
            Assert.Equal(ValueParameterKind.None, buffer.TypeParameters[0].GetValueParameterKind());
            Assert.Equal(ValueParameterKind.Integer, buffer.TypeParameters[1].GetValueParameterKind());
            Assert.Equal(ValueParameterKind.Shape, buffer.TypeParameters[2].GetValueParameterKind());
            Assert.False(buffer.TypeParameters[1].TryGetIntegerValue(out _));
            Assert.False(buffer.TypeParameters[2].TryGetShapeValue(out _));

            var container = compilation.GetTypeByMetadataName("C")!;
            var property = (IPropertySymbol)container.GetMembers("Data").Single();
            var arguments = ((INamedTypeSymbol)property.Type).TypeArguments;
            Assert.False(arguments[0].TryGetShapeValue(out _));
            Assert.True(arguments[1].TryGetIntegerValue(out int n));
            Assert.Equal(-42, n);
            Assert.True(arguments[2].TryGetShapeValue(out var shape));
            AssertEx.Equal(new[] { 2, 128, 3 }, shape);

            var scalar = (IPropertySymbol)container.GetMembers("Scalar").Single();
            Assert.True(((INamedTypeSymbol)scalar.Type).TypeArguments[2].TryGetShapeValue(out var empty));
            Assert.True(empty.IsEmpty);
        }
    }

    [Fact]
    public void CollectionBuilderReceivesLiteralCountAndFallsBackForSpread()
    {
        var reference = Compile("""
            using System;
            using System.Runtime.CompilerServices;
            [CollectionBuilder(typeof(Factory), nameof(Factory.Create))]
            public class Vector<T, const int Length>
            {
                public Vector(int count) => Count = count;
                public int Count { get; }
                public ReadOnlySpan<T>.Enumerator GetEnumerator() => ReadOnlySpan<T>.Empty.GetEnumerator();
            }
            public static class Factory
            {
                public static Vector<T, Length> Create<T, const int Length>(ReadOnlySpan<T> values) => new(-1);
                public static Vector<T, Length> Create<T, const int Length, const int Count>(ReadOnlySpan<T> values)
                    where Count == Length => new(Count);
            }
            """ + Environment.NewLine + CollectionBuilderAttributeDefinition).EmitToImageReference();

        CompileAndVerify(Compile("""
            #nullable enable
            class Program
            {
                static void Main()
                {
                    Vector<string?, 2> words = [null, "hi"];
                    Vector<int, 0> empty = [];
                    var items = new[] { 7, 8 };
                    Vector<int, 2> spread = [..items];
                    System.Console.WriteLine(words.Count);
                    System.Console.WriteLine(empty.Count);
                    System.Console.WriteLine(spread.Count);
                }
            }
            """, true, reference), expectedOutput: "2\n0\n-1").VerifyDiagnostics();

        Compile("""
            class C
            {
                Vector<int, 3> OneShort() => [1, 2];
            }
            """, false, reference).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "[1, 2]").WithArguments("Count == Length", "2", "3"));
    }

    [Fact]
    public void AConsumerMustOptInEvenForImplicitArguments()
    {
        var reference = Compile("""
            public class V<const int N> { }
            public static class Api
            {
                public static V<0> Zero => new();
                public static int RequirePositive<const int N>(V<N> input) where N > 0 => N;
            }
            """).EmitToImageReference();
        const string consumer = "class C { int F() => Api.RequirePositive(Api.Zero); }";
        Compile(consumer, false, reference).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "RequirePositive").WithArguments("N > 0", "0", "0"));
        var disabled = CreateCompilation(consumer, references: [s_runtime.Value, reference], parseOptions: TestOptions.RegularPreview,
            targetFramework: TargetFramework.NetCoreApp, options: TestOptions.ReleaseDll);
        disabled.VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_FeatureIsExperimental, "RequirePositive").WithArguments("dependent types", "dependent-types"));

        var parameter = disabled.GetTypeByMetadataName("V`1")!.TypeParameters.Single();
        Assert.Contains(parameter.GetAttributes(), a => a.AttributeClass?.Name == "CompilerFeatureRequiredAttribute" &&
            a.ConstructorArguments.Single().Value is "DependentTypes");
    }

    [Fact]
    public void MalformedMetadataPredicatesAreRejected()
    {
        var reference = CreateCompilation("""
            using System.Runtime.CompilerServices.DependentTypes;
            public class V<[ValueConstraint("1 bogus #7 ==")] T> where T : struct, IInt32 { }
            """, references: [s_runtime.Value], targetFramework: TargetFramework.NetCoreApp, options: TestOptions.ReleaseDll).EmitToImageReference();

        Compile("class C { object F() => new V<3>(); }", false, reference).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_InvalidValueConstraintMetadata, "3").WithArguments("T"));
    }

    [Fact]
    public void SemanticModelBindsIntegralConstantsInTypeArguments()
    {
        var compilation = Compile("""
            class Buffer<const int Size> { }
            class C
            {
                const ushort Statics = 5;
                Buffer<2 + 3> Sum() => new Buffer<C.Statics>();
                void M()
                {
                    const byte n = 5;
                    Buffer<n> local = Sum();
                    _ = local;
                }
            }
            """);
        compilation.VerifyEmitDiagnostics();
        var tree = compilation.SyntaxTrees.Single();
        var root = tree.GetRoot();
        var model = compilation.GetSemanticModel(tree);
        var argument = root.DescendantNodes().OfType<ValueTypeArgumentSyntax>().Single();
        Assert.Equal(5, model.GetConstantValue(argument.Expression).Value);
        Assert.Equal(SpecialType.System_Int32, model.GetTypeInfo(argument.Expression).Type!.SpecialType);
        Assert.True(model.GetTypeInfo(argument).Type!.TryGetIntegerValue(out int value));
        Assert.Equal(5, value);

        var name = root.DescendantNodes().OfType<IdentifierNameSyntax>().Single(n => n.Identifier.ValueText == "n");
        var local = root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(n => n.Identifier.ValueText == "n");
        Assert.Equal(model.GetDeclaredSymbol(local), model.GetSymbolInfo(name).Symbol);
        Assert.Equal(SpecialType.System_Byte, model.GetTypeInfo(name).Type!.SpecialType);
        Assert.Equal((byte)5, model.GetConstantValue(name).Value);
        var field = root.DescendantNodes().OfType<QualifiedNameSyntax>().Single();
        Assert.Equal(SymbolKind.Field, model.GetSymbolInfo(field).Symbol!.Kind);
        Assert.Equal((ushort)5, model.GetConstantValue(field).Value);
    }

    [Fact]
    public void OpenArithmeticHasAnActionableDiagnostic()
    {
        Compile("""
            class V<const int Size> { }
            class C
            {
                V<N + 1> F<const int N>() => new();
                V<(N)> G<const int N>() => new V<N>();
                V<Result> H<const int N, const int Result>(V<N> a) where Result == N + 1 => new();
                V<5> M() => H(new V<4>());
                object D(int size) => new V<size>();
            }
            """).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_OpenValueExpression, "N + 1").WithArguments("N + 1"),
                Diagnostic(ErrorCode.ERR_ValueArgumentRequired, "size").WithArguments("size"));
    }

    [Fact]
    public void ParenthesesPreserveImplicitShapeRequirements()
    {
        var lib = Compile("""
            public class Tensor<const int[] S> { }
            public class C
            {
                public static Tensor<[(N)]> F<const int N>() => new();
            }
            """).EmitToImageReference();
        Compile("class D { object M() => C.F<-1>(); }", false, lib).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "F<-1>").WithArguments("N >= 0", "-1", "0"));
    }

    [Fact]
    public void InferredResultsReportTheUnderlyingInvalidOperation()
    {
        var reference = Compile(ShapeOperations + Environment.NewLine + """
            public class Matrix<const int[] S>
            {
                public Vector<N> Row<const int N>() where N == S[1] => new();
                public Vector<N> Bad<const int N>() where N == S[-1] => new();
            }
            """).EmitToImageReference();
        Compile("""
            class C
            {
                object F(Tensor<[50000, 50000]> t) => t.Flatten();
                object G(Matrix<[2]> m) => m.Row();
                object H(Matrix<[2]> m) => m.Bad();
            }
            """, false, reference).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintEvaluation, "Flatten").WithArguments("Size == Shape.Product()"),
                Diagnostic(ErrorCode.ERR_ShapeIndexOutOfRange, "Row").WithArguments("1", "N == S[1]"),
                Diagnostic(ErrorCode.ERR_ShapeIndexOutOfRange, "Bad").WithArguments("-1", "N == S[(0 - 1)]"));
    }

    [Fact]
    public void ValueAndRankReadsEmitTheSameILAsOrdinaryStaticInterfaceCalls()
    {
        var compilation = Compile("""
            using System.Runtime.CompilerServices.DependentTypes;
            public static class C
            {
                public static int Read<const int N>() => N;
                public static int ControlRead<N>() where N : struct, IInt32 => N.Value;
                public static int Rank<const int[] S>() => S.Length;
                public static int ControlRank<S>() where S : struct, IShape => S.Rank;
            }
            """);
        compilation.VerifyEmitDiagnostics();

        // Compare actual method bodies, including the constrained type and method
        // tokens. Both pairs use !!0 in the same module. No boxing, shape storage,
        // reflection or dynamic dispatch helper should be necessary.
        using var pe = new PEReader(compilation.EmitToArray());
        var metadata = pe.GetMetadataReader();
        var type = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Single(t => metadata.GetString(t.Name) == "C");
        var methods = type.GetMethods().Select(metadata.GetMethodDefinition)
            .ToDictionary(m => metadata.GetString(m.Name), m => pe.GetMethodBody(m.RelativeVirtualAddress).GetILBytes()!);
        AssertEx.Equal(methods["ControlRead"], methods["Read"]);
        AssertEx.Equal(methods["ControlRank"], methods["Rank"]);
        Assert.Equal(12, methods["Read"].Length); // constrained. !!0; call getter; ret
        Assert.Equal(12, methods["Rank"].Length);
    }

    [Fact]
    public void OpenParameterIsNotALocalConstant()
    {
        Compile("""
            class C<const int N>
            {
                public int M() { const int Y = N; return Y; }
            }
            """).VerifyEmitDiagnostics(Diagnostic(ErrorCode.ERR_NotConstantExpression, "N").WithArguments("Y"));
    }

    [Fact]
    public void MalformedArgumentIsNotExecutedByTheSemanticModel()
    {
        var compilation = Compile("class C { static int M<const int N>() => N; int F() => M<(nameof(M))>(); }");
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var argument = tree.GetRoot().DescendantNodes().OfType<ValueTypeArgumentSyntax>().Single();
        Assert.Null(model.GetSymbolInfo(argument).Symbol);
        Assert.False(model.GetConstantValue(argument).HasValue);
        compilation.VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_ValueArgumentRequired, "(nameof(M))").WithArguments("(nameof(M))"));
    }

    [Fact]
    public void RuntimeTypesCannotBypassOpenDimensionProofs()
    {
        Compile("""
            using System.Runtime.CompilerServices.DependentTypes;
            using Start = System.Runtime.CompilerServices.DependentTypes.Empty;
            class S<const int[] Shape> { }
            class C<const int M>
            {
                S<Append<Start, M>> Unsafe() => new();
                S<Start> Alias() => new();
                S<[]> Valid() => new();
            }
            """).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ExplicitValueRepresentation, "Start").WithArguments("Start"),
                Diagnostic(ErrorCode.ERR_ExplicitValueRepresentation, "Append<Start, M>").WithArguments("Append<Start, M>"),
                Diagnostic(ErrorCode.ERR_ExplicitValueRepresentation, "Start").WithArguments("Start"));
    }

    [Fact]
    public void OrdinaryInterfaceConstraintsDoNotDeclareValueParameters()
    {
        var library = Compile("""
            using System.Runtime.CompilerServices.DependentTypes;
            public struct Custom : IInt32 { public static int Value => 42; }
            public class Normal<T> where T : struct, IInt32 { }
            public class Bounded<const int N> where N > 0 { }
            """);

        foreach (var reference in new MetadataReference[] { library.ToMetadataReference(), library.EmitToImageReference() })
        {
            var consumer = Compile("""
                class C
                {
                    Normal<Custom> A() => new();
                    Bounded<0> B() => new();
                }
                """, false, reference);
            consumer.VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "0").WithArguments("N > 0", "0", "0"));
            Assert.Equal(ValueParameterKind.None, ((Compilation)consumer).GetTypeByMetadataName("Normal`1")!.TypeParameters.Single().GetValueParameterKind());
        }
    }

    [Fact]
    public void BoundOnWrongMetadataParameterIsRejected()
    {
        var reference = CreateCompilation("""
            using System.Runtime.CompilerServices.DependentTypes;
            public class V<[ValueConstraint("1 v0:1 #0 >=")] A, [ValueConstraint("1 v0:1 #0 >=")] B>
                where A : struct, IInt32 where B : struct, IInt32 { }
            """, references: [s_runtime.Value], targetFramework: TargetFramework.NetCoreApp, options: TestOptions.ReleaseDll).EmitToImageReference();
        Compile("class C { object F() => new V<-1, 2>(); }", false, reference).VerifyEmitDiagnostics(
            Diagnostic(ErrorCode.ERR_InvalidValueConstraintMetadata, "-1").WithArguments("A"));
    }

    [Fact]
    public void PreserveUnknownButIdenticalDimensionsAcrossMetadata()
    {
        var library = Compile("""
            public class Square<const int[] S> where S.Length == 2 where S[0] == S[1] { }
            public class Vector<const int N>
            {
                public int Size => N;
                public int At<const int I>() where I >= 0 where I < N => I;
                public Vector<Same> Copy<const int Same>() where Same == N => new();
            }
            public class Tensor<const int[] S>
            {
                public Vector<W> Row<const int W>() where W == S[1] => new();
                public Vector<N> Flatten<const int N>() where N == S.Product() => new();
            }
            """).EmitToImageReference();

        CompileAndVerify(Compile("""
            class Program
            {
                static Square<[N, N]> AsSquare<const int N>() => new();
                static int First<const int N>(Vector<N> input) where N > 0 => input.At<0>();
                static Vector<N> Row<const int N>(Tensor<[2, N]> m) => m.Row();
                static Vector<N> Flatten<const int N>(Tensor<[1, N, 1]> m) => m.Flatten();
                static Vector<N> Copy<const int N>(Vector<N> v) => v.Copy();

                static void Main()
                {
                    _ = AsSquare<7>();
                    System.Console.WriteLine(First(new Vector<1>()));
                    System.Console.WriteLine(Copy(Row(new Tensor<[2, 8]>())).Size);
                    System.Console.WriteLine(Flatten(new Tensor<[1, 5, 1]>()).Size);
                }
            }
            """, true, library), expectedOutput: "0\n8\n5").VerifyDiagnostics();

        Compile("""
            class C
            {
                static Square<[M, N]> Unknown<const int M, const int N>() => new();
                static int Bad<const int N>(Vector<N> input) where N >= 0 => input.At<0>();
            }
            """, false, library).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "[M, N]").WithArguments("S[0] == S[1]"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "At<0>").WithArguments("I < N"));
    }

    [Fact]
    public void CyclicEqualitiesAreNotEvidenceForInference()
    {
        Compile("""
            class C
            {
                static int F<const int A>() where A == A => A;
                static int G<const int A, const int B>() where A == B where B == A => A;
                static int Run() => F() + G();
            }
            """).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_CantInferMethTypeArgs, "F").WithArguments("C.F<const int A>()"),
                Diagnostic(ErrorCode.ERR_CantInferMethTypeArgs, "G").WithArguments("C.G<const int A, const int B>()"));
    }

    [Fact]
    public void BaseConstantLookupUsesCycleDetection()
    {
        Compile("""
            class Buffer<const int Size> { }
            static class Limits { public const int Width = 4; }
            class External : Buffer<Limits.Width> { }
            class Local : Buffer<Local.Width> { public const int Width = 4; }
            class Outer<T> { }
            class Nested : Outer<Buffer<Limits.Width>> { }
            class Cyclic : Buffer<Cyclic.Missing + 1> { }
            """).VerifyEmitDiagnostics(Diagnostic(ErrorCode.ERR_CircularBase, "Missing").WithArguments("Cyclic", "Cyclic"));
    }

    [Fact]
    public void ConstantFoldingInSignaturesAndNestedArguments()
    {
        var compilation = Compile("""
            class Buffer<const int Size> { }
            class Outer<T> { }
            class C
            {
                static Buffer<4> A() => new Buffer<sizeof(int)>();
                static Buffer<65> B() => new Buffer<'A'>();
                static Buffer<0> Cc() => new Buffer<default(int)>();
                static Buffer<255> D() => new Buffer<byte.MaxValue>();
                static Buffer<6> E() => new Buffer<checked(2 * 3)>();
                static Buffer<int.MinValue> F() => new Buffer<unchecked(int.MaxValue + 1)>();
                static Buffer<8> G() => new Buffer<(1 << 3)>();
                static Buffer<2> H() => new Buffer<(8 >> 2)>();
                static Outer<Outer<Buffer<5>>> I() => new Outer<Outer<Buffer<2 + 3>>>();
                static Buffer<checked(2 + 3)> J() => new Buffer<5>();
                static Buffer<unchecked(int.MaxValue + 1)> K() => new Buffer<int.MinValue>();
            }
            """);
        compilation.VerifyEmitDiagnostics();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        foreach (var argument in tree.GetRoot().DescendantNodes().OfType<ValueTypeArgumentSyntax>())
        {
            Assert.True(model.GetTypeInfo(argument).Type!.TryGetIntegerValue(out _));
            Assert.True(model.GetConstantValue(argument.Expression).HasValue);
        }
    }

    [Fact]
    public void ExtensionReceiverCanUseAConstantFromItsContainer()
    {
        var library = Compile("""
            public class Matrix<const int[] Shape> { }
            public static class Extensions
            {
                private const int Width = 3;
                extension<const int Rows>(Matrix<[Rows, Width]> matrix)
                {
                    public int Height() => Rows;
                }
            }
            """).EmitToImageReference();

        CompileAndVerify(Compile("""
            class Program
            {
                static void Main() => System.Console.WriteLine(new Matrix<[7, 3]>().Height());
            }
            """, true, library), expectedOutput: "7").VerifyDiagnostics();

        Compile("""
            class Matrix<const int[] S> { }
            static class E
            {
                extension<const int X>(Matrix<[X, Missing]> m)
                {
                    public int Height() => X;
                }
            }
            """).VerifyEmitDiagnostics(Diagnostic(ErrorCode.ERR_NameNotInContext, "Missing").WithArguments("Missing"));
    }

    [Fact]
    public void RecursiveDeclarationsAreDiagnosed()
    {
        Compile("""
            class Buffer<const int Size> { }
            class C
            {
                public static Buffer<Field> Field = null;
                public static Buffer<Property> Property => new();
            }
            """).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_CircConstValue, "Field").WithArguments("Field"),
                Diagnostic(ErrorCode.ERR_ValueArgumentRequired, "Property").WithArguments("Property"));
    }

    [Theory]
    [InlineData("class V<const int[] S> { } class D N V<[1,2]> F<const int N>() where N == 0 => new V<[1,2]>(); }")]
    [InlineData("class D : V<D.Width + 1> { public const Missing Width = 3; } class V<const int Size> { }")]
    [InlineData("class D : V<D.Width + 1> { public const int Width = Missing; } class V<const int Size> { }")]
    public void InvalidDeclarationsSurviveSemanticAnalysis(string source)
    {
        var compilation = Compile(source);
        Assert.Equal(source, compilation.SyntaxTrees.Single().GetRoot().ToFullString());
        Assert.Contains(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        Assert.False(compilation.Emit(stream).Success);
    }

    [Fact]
    public void EqualityCannotConcealAnUndefinedExpression()
    {
        var library = Compile("""
            public class First<const int[] T> where T[0] == T[0] { }
            public class Product<const int[] T> where T.Product() == T.Product() { }
            public class Increment<const int X> where X + 1 == X + 1 { }
            public class Quotient<const int X> where X / X == X / X { }
            """).EmitToImageReference();

        // These obligations must be rejected at the generic definition, even
        // if no code instantiates it with [], [50000, 50000], int.MaxValue or 0.
        Compile("""
            class C
            {
                static First<S> A<const int[] S>() => new();
                static Product<S> B<const int[] S>() => new();
                static Increment<N> C1<const int N>() => new();
                static Quotient<N> D<const int N>() => new();
                static Product<[N, N]> E<const int N>() where N <= 46341 => new();
            }
            """, false, library).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "S").WithArguments("T[0] == T[0]"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "S").WithArguments("T.Product() == T.Product()"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "N").WithArguments("(X + 1) == (X + 1)"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "N").WithArguments("(X / X) == (X / X)"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "[N, N]").WithArguments("T.Product() == T.Product()"));

        Compile("""
            class C
            {
                static First<S> A<const int[] S>() where S.Length > 0 => new();
                static Product<S> B<const int[] S>() where S.Length <= 1 => new();
                static Increment<N> C1<const int N>() where N < int.MaxValue => new();
                static Quotient<N> D<const int N>() where N > 0 => new();
                static Product<[N, N]> E<const int N>() where N <= 46340 => new();
                static Product<S> F<const int[] S>() where S.Product() >= 0 => new();
                static First<S> G<const int[] S>() where S[0] == S[0] => new();
            }
            """, false, library).VerifyEmitDiagnostics();
    }

    [Fact]
    public void BoundedProofsRespectSignsAndCheckedArithmetic()
    {
        var library = Compile("""
            public class Bounded<const int X>
                where X * X <= 100
                where X / 2 >= -5
                where X % 3 >= -2
                where X - 1 < 10 { }
            public class Matrix<const int[] S> where S.Length >= 2 where S[1] >= 0 { }
            """).EmitToImageReference();

        Compile("""
            class C
            {
                static Bounded<N> A<const int N>() where N >= -10 where N <= 10 => new();
                static Matrix<[..S, M, N]> B<const int[] S, const int M, const int N>() => new();
            }
            """, false, library).VerifyEmitDiagnostics();
        Compile("""
            class C
            {
                static Bounded<N> A<const int N>() where N >= -11 where N <= 10 => new();
                static Matrix<[..S, N]> B<const int[] S, const int N>() => new();
            }
            """, false, library).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "N").WithArguments("(X * X) <= 100"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "[..S, N]").WithArguments("S.Length >= 2"));
    }

    [Fact]
    public void PreserveSuffixDimensionsWithAnUnknownBatch()
    {
        var library = Compile("""
            public class Vector<const int N> { public int Length => N; }
            public class Tensor<const int[] S>
            {
                public Vector<Width> Row<const int Width>() where Width == S[^1] => new();
            }
            public class Pair<const int[] T> where T[T.Length - 2] == 2 { }
            """).EmitToImageReference();
        CompileAndVerify(Compile("""
            class Program
            {
                static Vector<N> Row<const int[] B, const int N>(Tensor<[..B, 2, N]> t) => t.Row();
                static Pair<[..B, 2, N]> Make<const int[] B, const int N>() => new();
                static void Main()
                {
                    System.Console.WriteLine(Row(new Tensor<[3, 4, 2, 9]>()).Length);
                    _ = Make<[], 9>();
                }
            }
            """, true, library), expectedOutput: "9").VerifyDiagnostics();

        Compile("""
            class C
            {
                static Pair<[..B, 2]> Bad<const int[] B>() => new();
            }
            """, false, library).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "[..B, 2]").WithArguments("T[^2] == 2"));
    }

    [Fact]
    public void FromEndIndexingUsesTheSameContractAsSubtractingFromRank()
    {
        var library = Compile("""
            public class V<const int[] Shape> where Shape[^1] >= 0 { }
            public class Inspector<const int[] S>
            {
                public int Read<const int I, const int N>() where N == S[^I] => N;
            }
            public interface I { void F<const int[] T>() where T[T.Length - 1] == 3; }
            """).EmitToImageReference();
        Compile("""
            class C : I
            {
                public void F<const int[] U>() where U[^1] == 3 { }
                static V<S> Forward<const int[] S>() where S.Length > 0 => new();
                static int M() => new Inspector<[2, 3]>().Read<2, 2>();
            }
            """, false, library).VerifyEmitDiagnostics();

        Compile("""
            class C
            {
                static V<[]> Empty() => new();
                static int Bad() => new Inspector<[2, 3]>().Read<0, 2>();
                static int Wrong() => new Inspector<[2, 3]>().Read<1, 2>();
                static V<S> Unchecked<const int[] S>() => new();
            }
            """, false, library).VerifyEmitDiagnostics(
                Diagnostic(ErrorCode.ERR_ShapeIndexOutOfRange, "[]").WithArguments("-1", "Shape[^1] >= 0"),
                Diagnostic(ErrorCode.ERR_ShapeIndexOutOfRange, "Read<0, 2>").WithArguments("2", "N == S[^I]"),
                Diagnostic(ErrorCode.ERR_ValueConstraintNotSatisfied, "Read<1, 2>").WithArguments("N == S[^I]", "2", "3"),
                Diagnostic(ErrorCode.ERR_ValueConstraintUnknown, "S").WithArguments("Shape[^1] >= 0"));
    }

    [Fact]
    public void NormalizeValueConstraintsLikeBinaryExpressions()
    {
        const string source = """
            class Matrix<const int[] S> where S.Length==2 where S[^1]>=1
            {
                public Matrix<[M,N]> Make<const int M,const int N>() where M*N<16=>new();
                public Matrix<[N]> Flatten<const int N>() where N==S.Product()=>new();
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, s_options);
        Assert.Empty(tree.GetDiagnostics());
        var normalized = tree.GetRoot().NormalizeWhitespace().ToFullString();
        Assert.Contains("class Matrix<const int[] S>", normalized);
        Assert.Contains("where S.Length == 2", normalized);
        Assert.Contains("where S[^1] >= 1", normalized);
        Assert.Contains("Matrix<[M, N]> Make<const int M, const int N>()", normalized);
        Assert.Contains("where M * N < 16", normalized);
        Assert.Contains("where N == S.Product()", normalized);
        var reparsed = CSharpSyntaxTree.ParseText(normalized, s_options);
        Assert.True(SyntaxFactory.AreEquivalent(tree.GetRoot(), reparsed.GetRoot()));
        Assert.Equal(normalized, reparsed.GetRoot().NormalizeWhitespace().ToFullString());
    }
}

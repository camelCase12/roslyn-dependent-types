# Integer and shape parameters in C#

This fork experiments with a restricted form of dependent typing. A value can determine a type, and a generic declaration can place requirements on the values its caller supplies. The implementation targets dimensions, indexing and shape transformations. It is opt-in and has no assigned C# release.

Use `/langversion:preview /features:dependent-types` with this compiler. Reference a single assembly built from [ValueArguments.cs](../../src/Compilers/CSharp/ValueArguments/ValueArguments.cs) in every participating project. The runtime uses static abstract interface members and the compiler requires `CompilerFeatureRequiredAttribute`. The samples use .NET 10 and 11.

## A motivating example

```csharp
public sealed class Tensor<T, const int[] Shape>
{
    public static int Rank => Shape.Length;
    public static System.ReadOnlySpan<int> Dimensions => Shape;

    public Tensor<T, NewShape> Reshape<const int[] NewShape>()
        where NewShape.Product() == Shape.Product()
        => new();
}

public static class Algebra
{
    public static Tensor<T, [..Batch, M, P]> Multiply<T, const int[] Batch, const int M, const int N, const int P>(
        Tensor<T, [..Batch, M, N]> left,
        Tensor<T, [..Batch, N, P]> right)
        => new();
}
```

The example omits storage to show the type rules. Calling `Multiply` with shapes `[8, 2, 3]` and `[8, 3, 5]` fixes `Batch = [8]`, `M = 2`, `N = 3`, and `P = 5`. The return type is `Tensor<T, [8, 2, 5]>`. Both operands must agree on the contracted dimension and the leading axes. This choice gives exact batched multiplication. A library would need separate rules for broadcasting.

All shape-specific behavior in the example comes from the declarations. The compiler has no knowledge of the name `Tensor` or the meaning of multiplication. An extension block can put the same pattern on an operator.

## Declarations and arguments

| Declaration | Examples of arguments | Expression inside a generic body |
| --- | --- | --- |
| `T` | `float`, `List<string>` | An ordinary type |
| `const int N` | `3`, `-1`, `2 * 4`, `Limits.Width`, `N` | A read-only `int` |
| `const int[] S` | `[]`, `[2, 3]`, `[..Batch, M, N]`, `S` | A `ReadOnlySpan<int>` |

The three kinds occupy slots in the existing generic parameter list. A value parameter is invariant and cannot be used as a variable type or assigned to. `nameof(N)` refers to the declared parameter. An open `N` has no single enclosing-compilation constant value, so it cannot initialize an ordinary C# `const` local.

**Integers.** Closed arguments use C# integer constant folding and implicit integral conversions to `int`. Decimal, binary and hexadecimal spellings and equivalent folded expressions have identical type identity. Smaller integral constants such as `byte` are accepted. Negative scalars are legal. Shape dimensions must be nonnegative. A runtime local or a property cannot supply a constant. Existing type lookup wins for a bare or qualified name that can also denote a type. Parenthesize a constant to select expression syntax explicitly.

**Shapes.** A list may have one spread, in first position, naming a shape parameter. The remaining elements are dimensions. The rank limit is 32. An empty shape has rank zero and product one. A zero dimension gives product zero, including when a partial product of the remaining dimensions would overflow. `[..S]` and `S` have the same identity.

**Ambiguities.** The parser scans a generic argument list without consuming a closing `>` as a comparison. Tuples, pointer types, empty generic slots and the token after the list retain their roles in disambiguation. Parenthesize bitwise operations and shifts, as in `Buffer<(1 << 8)>`. The scanner recognizes a subset of constant expression syntax. Unsupported expressions produce diagnostics. Plain `preview` and stable language versions retain the ordinary parser.

## Predicates and inference

Ordinary type constraints and value predicates can occur together. Each predicate starts with a value parameter of the declaration. Repeat `where` for conjunction.

```csharp
public sealed class Vector<const int Size> where Size >= 0
{
    public int Offset<const int I>() where I >= 0 where I < Size => I;

    public Vector<Total> Concat<const int Other, const int Total>(Vector<Other> other)
        where Other >= 0
        where Total == Size + Other
        where Total >= 0
        => new();
}
```

The checker supports `==`, `!=`, `<`, `<=`, `>` and `>=`. The left side starts with an integer or a shape projection and can have one arithmetic operation, as in `where Rows * Columns == Elements`. Use parentheses for a compound operand. The right side supports integer literals, enclosing value parameters, `int.MinValue`, `int.MaxValue`, unary minus, parentheses, and `+`, `-`, `*`, `/`, `%`. Evaluation uses checked 32-bit arithmetic. Division by zero and overflow are diagnostics.

Three projections work inside predicates. `S.Length` is the rank, `S[i]` selects a zero-based axis, and `S.Product()` is the element count. Indexing from the end uses the familiar `S[^1]` spelling. It is encoded as `S[S.Length - 1]` and can recover the last dimension even when the rank of a leading batch is unknown. `S.Product()` is an intrinsic in the predicate grammar. It does not introduce a general method on spans. No user method executes during predicate checking. The binder limits the number of terms it traverses, and metadata decoding has separate size and operand checks.

**Signature requirements.** When a parameter occurs as a dimension in its owner's signature, the compiler adds a nonnegative bound. A spread with two trailing dimensions similarly requires a prefix rank of at most 30. These requirements are part of the metadata contract. Uses exclusively inside the body must be justified by the declaration, for example `where N >= 0`. Changing a method body cannot change its public contract.

**Inference.** Existing generic inference matches shape suffixes and repeated parameters structurally. An extension method like `matrix.At<1, 2>()` can supply its own value arguments while inferring the extension block parameters from the receiver. If a result integer remains unfixed and has no argument bounds, an equality such as `where Total == Size + Other` can fix it once its inputs are known. A shape projection can also preserve an enclosing parameter, as when `[1, N]` flattens to `[N]`. Cyclic equalities alone never fix a result.

**Proof in generic code.** The checker compares repeated parameters and identity-preserving projections, forwards matching assumptions and propagates integer ranges through checked arithmetic and projections. For instance, `where N > 0` suffices for an index of zero in a length-`N` vector. A square requirement `where S[0] == S[1]` holds for `[N, N]`. Identical terms also have to be defined. For instance, `S[0] == S[0]` requires proof that `S` is nonempty. A bound of `0 <= N <= 46340` lets the checker prove that `N * N` fits in an integer. Raising that upper bound to 46341 invalidates the proof. Two independently named dimensions need evidence of equality. The checker does not implement arbitrary algebra, induction or branch-sensitive refinement. Unproved requirements are errors. Two distinct CLR generic arguments cannot be converted into each other by assuming an equality.

**Computed results.** A closed expression such as `Buffer<2 + 3>` has a canonical identity. An open expression such as `Buffer<N + 1>` has no canonical CLR argument until substitution. Use a parameter `Result` and `where Result == N + 1`, then let inference determine the closed result. This keeps `Buffer<5>` identical across assemblies regardless of how the value was computed.

**Collection builders.** For a collection expression with a statically known count, a compatible `CollectionBuilder` method may have one extra trailing `const int Count` parameter. The compiler supplies the number of elements and prefers that builder over the ordinary arity. A predicate such as `where Count == Shape.Product()` checks the initializer. An expression containing a spread uses the ordinary builder. A builder accepting arbitrary spans must validate their lengths, since callers can also invoke the builder directly.

## Runtime representation and metadata

The CLR sees normal constructed generic types. A value parameter is a struct-constrained generic parameter implementing `System.Runtime.CompilerServices.DependentTypes.IInt32` or `IShape`. The compiler emits `CompilerFeatureRequired("DependentTypes")` on the parameter so an unaware compiler can diagnose a feature-dependent API. Ordinary interfaces with the same CLR constraints keep ordinary type semantics. The supplied runtime can also mark a parameter using a reserved predicate attribute for the runtime-size callback.

The encoding is canonical within the shared runtime assembly. Positive integers are decimal digits. For example, `42` is `Digit<D4, D2>`. `Negative<T>` represents negatives and `Minimum` handles `int.MinValue`. A shape is `Empty` followed by zero or more `Append<Prefix, Last>` constructions, so `[2, 3]` becomes `Append<Append<Empty, D2>, D3>`. A batch prefix is an ordinary inference variable. Spelling representation types directly as generic arguments is reserved. Changing this encoding or the runtime assembly identity changes the ABI.

Each predicate is stored in a `ValueConstraintAttribute` on its leftmost parameter. Version 1 uses space-separated postfix terms. A reference contains its owner depth and zero-based generic ordinal. The codes `v`, `l`, `p` and `s` mean integer value, length, product and shape operand. A literal starts with `#`. The operator `@` indexes a shape. For example, `1 v0:0 #0 >=` requires the first parameter of the current owner to be nonnegative. The reader validates the version, size, stack, ordinals, kinds and predicate owner. It never parses arbitrary C# from another assembly. Overrides inherit predicates with ordinal remapping and enclosing substitutions. Interface implementations are checked for matching constraints.

Value reads lower to constrained static interface calls. Reading `S.Length` targets the rank getter directly. Reading the whole span initializes a shared dimension array for that closed shape on demand. No dimension field is added to an instance. Each distinct struct argument may produce a separate JIT specialization. Per-compilation caches hold the scalar encodings, runtime definitions and bound predicates.

The predicate system is enforced by the compiler. The runtime assembly is trusted. Reflection, hand-written IL and other compilers that ignore the attributes can bypass language-level predicates. Untrusted input still needs validation. Static shape compatibility does not guarantee an allocation will fit, prevent a null reference or prove all accesses in an arbitrary loop.

## Compiler and tooling

- [Parsing](../../src/Compilers/CSharp/Portable/Parser/LanguageParser_ValueArguments.cs) and [syntax definitions](../../src/Compilers/CSharp/Portable/Syntax/Syntax.xml) introduce `ValueTypeArgumentSyntax` and `ValueConstraintSyntax`. A simple argument name stays a name until binding.
- [Value binding](../../src/Compilers/CSharp/Portable/Binder/Binder_ValueArguments.cs), [canonical types](../../src/Compilers/CSharp/Portable/Symbols/ValueArgumentTypes.cs) and [predicates](../../src/Compilers/CSharp/Portable/Symbols/ValueConstraint.cs) implement the value rules. [Method inference](../../src/Compilers/CSharp/Portable/Binder/Semantics/OverloadResolution/MethodTypeInference.cs) handles result equalities and conflicting bounds.
- An analyzer can call `ITypeParameterSymbol.GetValueParameterKind()`, `ITypeSymbol.TryGetIntegerValue(out int)` and `ITypeSymbol.TryGetShapeValue(out ImmutableArray<int>)` through the C# extensions. The last two require closed arguments. Constant argument expressions support semantic queries. There is no separate executable operation for a type argument.
- [DependentTypesTests.cs](../../src/Compilers/CSharp/Test/CSharp16/DependentTypesTests.cs) exercises syntax, binding, diagnostics, source and PE references, execution and IL. The test assembly embeds the same runtime source used by clients. The pinned IL verifier flags constrained static interface calls. The execution test records its exact diagnostics, and a separate test compares emitted method bodies to ordinary C# calls.

## Before a language release

The syntax and ABI need language and runtime review. Shipping would also require an agreed compatibility policy, full editor support including formatting, completion and refactorings, more coverage of malformed and cross-language metadata, localization, and performance and code-size measurements across runtimes and architectures. The implementation has no general solution for Native AOT specialization of new runtime dimensions.

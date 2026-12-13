# Shape-checked tensors in C#

This sample uses the experimental Roslyn compiler from this repository. An integer or an immutable list of dimensions can participate in the identity of a type. The compiler checks the relationships in signatures when it binds a call, even if the tensor library is in another assembly.

```csharp
using Tensors;

Tensor<int, [2, 3]> a = [1, 2, 3, 4, 5, 6];
Tensor<int, [3, 2]> b = [7, 8, 9, 10, 11, 12];

var c = a * b;                      // Tensor<int, [2, 2]>
int entry = c.At<1, 0>();           // 139
Tensor<int, [4]> flat = c.Flatten();
var column = c.Reshape<[4, 1]>();
```

Change the second shape to `[2, 3]` and `a * b` fails at the `*` token. The compiler says why.

```text
CS9421: Operator '*' cannot combine 'Tensor<int, [2, 3]>' and 'Tensor<int, [2, 3]>'. Dimension 'N' would have to be both '3' and '2'.
```

## Run it

From the repository root, change into `samples/DependentTypes`. The scripts below use Linux, Bash, Python 3 and curl. On the first run they look for a compatible .NET toolchain and install any missing SDK and runtime in the sample's ignored `.cache/` directory. The version requirements come from [global.json](../../global.json). The first restore needs network access. Allow several GB for the SDK, dependencies and build products.

```bash
./demo.sh                 # Build and run the example
./demo.sh 1 2 3 4         # Also multiply a runtime-sized row by its transpose
./test.sh                 # Check the demo, tensor operations, expected errors and CSharp16 tests
./test.sh --full          # Run all twelve included Roslyn suites and check the scalar fallback
./selfhost.sh             # Bootstrap twice, compare compiler DLLs, build and run checks with the result
./stress.sh               # Check proofs, concurrent queries, edit/undo and malformed inputs
./benchmark.sh            # Compare the same matrix products with and without hardware intrinsics
```

The full run covers the eleven C# test projects targeting .NET 10 and the shared compiler core suite. The Windows Runtime project targets .NET Framework only. Syntax and Emit use a 1 MiB stack so the existing deep-recursion tests reliably exercise insufficient-stack diagnostics on Linux. The other processes inherit the shell's normal stack size. Core's temporary-path helper runs on the installed JIT with Native AOT downloads disabled. The scripts leave build and test logs in `.logs/`. Some upstream test dependencies currently trigger NuGet audit warnings. See the test build logs for package versions and advisory links.

For an additional compatibility check, pass `./selfhost.sh --compare /path/to/compiler` the directory containing a trusted upstream build of `csc.dll` from the same base revision. It compares the output of compiling the same sources with upstream, the fork with the feature disabled, the fork with the feature enabled and the compiler rebuilt by the fork.

See the [working example](Demo/Program.cs), [examples that must fail](Invalid/Program.cs), [numerical checks](Checks/Program.cs) and [tensor library](Tensors/Tensor.cs). To see the actual errors, use the following commands. The second command is expected to fail.

```bash
source env.sh
dotnet build Invalid --source "$NUGET_PACKAGES" -c Release
```

The [benchmark](Benchmarks/Program.cs) reports the median of seven warmed samples, including allocation of each output tensor. It disables tiered compilation in the benchmark process. Results depend on CPU, runtime and system load. To inspect the code the JIT emits for `Read<123456789>()` and `Rank<[2, 3, 4]>()`, run this after the benchmark.

```bash
source env.sh
DOTNET_TieredCompilation=0 DOTNET_JitDisasm='Dimensions:*' dotnet Benchmarks/bin/Release/net11.0/Benchmarks.dll
```

## How the compiler knows

```csharp
static Tensor<T, [..Batch, M, P]> MatMul<T, const int[] Batch, const int M, const int N, const int P>(
    Tensor<T, [..Batch, M, N]> left,
    Tensor<T, [..Batch, N, P]> right)
    where T : System.Numerics.INumber<T>
```

This is the method signature with its body omitted. Both inputs have to infer the same `N` and the same leading axes `Batch`. An empty prefix handles ordinary matrices. The output type keeps the leading axes and replaces the last two with `M, P`. There is no dimension compatibility test inside the multiplication kernel. It uses vector operations on supported hardware and element types, with a scalar loop for the remainder.

The same shape can be queried in a `where` clause. For example, `where Width == Shape[^1]` infers the last dimension, and `where NewShape.Product() == Shape.Product()` requires a reshape to preserve the element count. The compiler checks that operations are defined, including valid axes, nonzero divisors and checked integer arithmetic.

The feature also works without tensors. For example, a library can require positive lengths or infer the length of a concatenated buffer.

```csharp
public sealed class Buffer<const int Size> where Size >= 0
{
    public int Length => Size;
    public byte[] Data { get; } = new byte[Size];

    public Buffer<Total> Concat<const int Other, const int Total>(Buffer<Other> right)
        where Other >= 0
        where Total == Size + Other
        where Total >= 0
    {
        var result = new Buffer<Total>();
        Data.CopyTo(result.Data, 0);
        right.Data.CopyTo(result.Data, Size);
        return result;
    }
}

public static class Example
{
    public static Buffer<7> Make() => new Buffer<3>().Concat(new Buffer<4>());
}
```

## Use the compiler in another project

Run `./build.sh` and source `env.sh` in the shell that will run the SDK. In an SDK-style .NET 10 or 11 project, import [DependentTypes.props](DependentTypes.props) using a path relative to the project file. Reference the tensor project if you want the sample API. The tensor project targets .NET 11. This example assumes your project folder sits alongside your clone of `roslyn-dependent-types`.

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <OutputType>Exe</OutputType>
  </PropertyGroup>
  <Import Project="../roslyn-dependent-types/samples/DependentTypes/DependentTypes.props" />
  <ItemGroup>
    <ProjectReference Include="../roslyn-dependent-types/samples/DependentTypes/Tensors/Tensors.csproj" />
  </ItemGroup>
</Project>
```

The import selects the local Release compiler, sets `/langversion:preview /features:dependent-types`, disables the shared compiler server and references [the runtime](runtime/DependentTypes.Runtime.csproj). The included examples already import these settings. Stock IDE language services still use their own parser and can flag the new syntax.

## Scope

- The language extension supports signed `const int` parameters and `const int[]` shapes with up to 32 nonnegative dimensions. It has a bounded checker for integer and shape predicates. A computed open result such as `M + N` needs a named parameter with `where Total == M + N`.
- Collection literals with a known element count are checked at compile time through a collection builder. Arrays, spans and spreads coming from outside the typed API still need a length check. The runtime also enforces ordinary memory safety and allocation limits.
- [Dimension.With](runtime/Dimension.cs) takes a nonnegative runtime size into a generic callback. It specializes code for each distinct size. Use this for a bounded set of sizes on a JIT runtime. Varying sizes without a limit can consume substantial memory.
- This is a research implementation for evaluating a possible C# feature. It has no official language version assignment or release approval. Full dependent type theory, automatic proofs of arbitrary index expressions, CLR enforcement of predicates, IDE integration and an AOT deployment story are outside this implementation.

See the [language and implementation notes](../../docs/compilers/dependent-types.md) and [compiler tests](../../src/Compilers/CSharp/Test/CSharp16/DependentTypesTests.cs) for the exact rules, limitations and diagnostic examples.

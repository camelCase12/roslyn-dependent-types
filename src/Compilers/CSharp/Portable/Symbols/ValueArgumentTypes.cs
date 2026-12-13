// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using Microsoft.CodeAnalysis.CSharp.Symbols.Retargeting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.PooledObjects;

namespace Microsoft.CodeAnalysis.CSharp.Symbols
{
    /// <summary>
    /// Maps values to ordinary, invariant CLR type arguments. A single canonical encoding
    /// is shared by all assemblies referencing the same runtime. Normal generic inference,
    /// substitution, overload resolution and metadata emission then preserve value identity.
    /// </summary>
    internal sealed class ValueArgumentTypes
    {
        internal const string NamespaceName = "System.Runtime.CompilerServices.DependentTypes.";
        internal const int MaxRank = 32;

        private readonly CSharpCompilation _compilation;
        private readonly ConcurrentDictionary<string, NamedTypeSymbol> _definitions = new();
        private readonly ConcurrentDictionary<int, NamedTypeSymbol> _integers = new();
        private readonly ConcurrentDictionary<TypeParameterSymbol, ImmutableArray<ValueConstraint>> _constraints = new();
        private static readonly string[] s_digits = { "D0", "D1", "D2", "D3", "D4", "D5", "D6", "D7", "D8", "D9" };

        internal ValueArgumentTypes(CSharpCompilation compilation)
        {
            _compilation = compilation;
        }

        internal MethodSymbol? ConstraintConstructor
        {
            get
            {
                var attribute = _compilation.GetTypeByMetadataName(NamespaceName + "ValueConstraintAttribute");
                return attribute is
                {
                    DeclaredAccessibility: Accessibility.Public, TypeKind: TypeKind.Class,
                    InstanceConstructors: [{ DeclaredAccessibility: Accessibility.Public, Parameters: [{ Type.SpecialType: SpecialType.System_String }] } constructor]
                }
                    ? constructor : null;
            }
        }

        internal ImmutableArray<ValueConstraint> GetConstraints(TypeParameterSymbol parameter)
            => _constraints.GetOrAdd(parameter.OriginalDefinition, static p => ValueConstraint.GetConstraints(p));

        internal static ValueParameterKind GetKind(TypeParameterSyntax syntax)
            => syntax.Type switch
            {
                PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.IntKeyword } => ValueParameterKind.Integer,
                ArrayTypeSyntax
                {
                    ElementType: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.IntKeyword },
                    RankSpecifiers: [{ Sizes: [OmittedArraySizeExpressionSyntax] }]
                } => ValueParameterKind.Shape,
                _ => ValueParameterKind.None,
            };

        internal static ValueParameterKind GetParameterKind(TypeParameterSymbol parameter)
        {
            parameter = parameter.OriginalDefinition;
            if (parameter is SourceTypeParameterSymbol source)
            {
                return source.ValueParameterKind;
            }

            if (parameter is RetargetingTypeParameterSymbol retargeted)
                return GetParameterKind(retargeted.UnderlyingTypeParameter);

            // Ordinary APIs can use the same interfaces as CLR constraints.
            // Only a compiler-marked parameter or a runtime contract carrying a
            // predicate has the stronger language semantics of a value parameter.
            if (parameter.HasValueTypeConstraint)
            {
                foreach (var constraint in parameter.ConstraintTypesNoUseSiteDiagnostics)
                {
                    if (constraint.Type is NamedTypeSymbol { Name: "IInt32" or "IShape", Arity: 0 } type && IsRuntimeType(type))
                    {
                        foreach (var attribute in parameter.GetAttributes())
                        {
                            if ((attribute.IsTargetAttribute(AttributeDescription.CompilerFeatureRequiredAttribute) &&
                                attribute.CommonConstructorArguments is [{ Value: nameof(CompilerFeatureRequiredFeatures.DependentTypes) }]) ||
                                (attribute.AttributeClass is { Name: "ValueConstraintAttribute" } predicate && IsRuntimeType(predicate)))
                            {
                                return type.Name == "IInt32" ? ValueParameterKind.Integer : ValueParameterKind.Shape;
                            }
                        }
                    }
                }
            }

            return ValueParameterKind.None;
        }

        internal static bool IsRuntimeType(NamedTypeSymbol type)
            => type.ContainingType is null &&
                type.ContainingNamespace is
                {
                    Name: "DependentTypes",
                    ContainingNamespace:
                    {
                        Name: "CompilerServices",
                        ContainingNamespace:
                        {
                            Name: "Runtime",
                            ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                        }
                    }
                };

        internal static bool IsRepresentationName(string name)
            => name is "Append" or "Empty" or "Digit" or "Minimum" or "Negative" or ['D', >= '0' and <= '9'];

        internal static ValueParameterKind GetArgumentKind(TypeSymbol type)
        {
            if (type is TypeParameterSymbol parameter)
                return GetParameterKind(parameter);

            if (type is not NamedTypeSymbol named || !IsRepresentationName(named.Name))
                return ValueParameterKind.None;

            if (named.Name is not ("Append" or "Empty"))
                return TryGetInteger(type, out _) ? ValueParameterKind.Integer : ValueParameterKind.None;

            int rank = 0;
            while (type is NamedTypeSymbol { Name: "Append", Arity: 2 } append && IsRuntimeType(append))
            {
                if (++rank > MaxRank)
                    return ValueParameterKind.None;
                var arguments = append.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                var dimension = arguments[1].Type;
                if (dimension is TypeParameterSymbol variable
                    ? GetParameterKind(variable) != ValueParameterKind.Integer
                    : !TryGetInteger(dimension, out int size) || size < 0)
                {
                    return ValueParameterKind.None;
                }

                type = arguments[0].Type;
            }

            return type is NamedTypeSymbol { Name: "Empty", Arity: 0 } empty && IsRuntimeType(empty) ||
                type is TypeParameterSymbol batch && GetParameterKind(batch) == ValueParameterKind.Shape
                ? ValueParameterKind.Shape : ValueParameterKind.None;
        }

        internal static bool TryGetShape(TypeSymbol type, out ImmutableArray<int> dimensions)
        {
            dimensions = default;
            if (type is not NamedTypeSymbol { Name: "Append" or "Empty" })
                return false;

            using var _ = ArrayBuilder<int>.GetInstance(out var values);
            while (type is NamedTypeSymbol { Name: "Append", Arity: 2 } append && IsRuntimeType(append))
            {
                var arguments = append.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                if (values.Count >= MaxRank || !TryGetInteger(arguments[1].Type, out int dimension) || dimension < 0)
                    return false;

                values.Add(dimension);
                type = arguments[0].Type;
            }

            if (type is not NamedTypeSymbol { Name: "Empty", Arity: 0 } empty || !IsRuntimeType(empty))
                return false;

            values.ReverseContents();
            dimensions = values.ToImmutable();
            return true;
        }

        // Decode only canonical encodings. A type from user metadata can have an
        // arbitrarily deep (or malformed) argument list, even in a diagnostic.
        internal static bool TryGetInteger(TypeSymbol type, out int value)
        {
            value = 0;
            if (type is not NamedTypeSymbol named || !IsRuntimeType(named))
                return false;

            if (named is { Name: "Minimum", Arity: 0 })
            {
                value = int.MinValue;
                return true;
            }

            bool negative = named is { Name: "Negative", Arity: 1 };
            if (negative)
                type = named.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics[0].Type;

            long multiplier = 1;
            long number = 0;
            while (type is NamedTypeSymbol { Name: "Digit", Arity: 2 } digit && IsRuntimeType(digit))
            {
                var arguments = digit.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                if (multiplier >= 1_000_000_000 || !tryDigit(arguments[1].Type, out var last))
                    return false;

                number += last * multiplier;
                multiplier *= 10;
                type = arguments[0].Type;
            }

            if (!tryDigit(type, out var first) || (first == 0 && (negative || multiplier > 1)))
                return false;

            number += first * multiplier;
            if (number > int.MaxValue)
                return false;

            value = negative ? -(int)number : (int)number;
            return true;

            static bool tryDigit(TypeSymbol type, out int digit)
            {
                if (type is NamedTypeSymbol { Name: ['D', >= '0' and <= '9'], Arity: 0 } named && IsRuntimeType(named))
                {
                    digit = named.Name[1] - '0';
                    return true;
                }

                digit = 0;
                return false;
            }
        }

        internal NamedTypeSymbol GetDefinition(string name, SyntaxNode syntax, BindingDiagnosticBag diagnostics)
        {
            if (_definitions.TryGetValue(name, out var cached))
            {
                diagnostics.AddDependency(cached.ContainingAssembly);
                return cached;
            }

            var metadataName = NamespaceName + name;
            var type = _compilation.GetTypeByMetadataName(metadataName);
            bool isInterface = name is "IInt32" or "IShape";
            if (type is null || type.DeclaredAccessibility != Accessibility.Public ||
                type.TypeKind != (isInterface ? TypeKind.Interface : TypeKind.Struct))
            {
                var info = diagnostics.Add(ErrorCode.ERR_DependentTypesRuntime, syntax.Location, metadataName);
                return new ExtendedErrorTypeSymbol(_compilation, name, 0, info);
            }

            diagnostics.AddDependency(type.ContainingAssembly);
            return _definitions.GetOrAdd(name, type);
        }

        internal NamedTypeSymbol GetInterface(ValueParameterKind kind, SyntaxNode syntax, BindingDiagnosticBag diagnostics)
        {
            Debug.Assert(kind != ValueParameterKind.None);
            return GetDefinition(kind == ValueParameterKind.Integer ? "IInt32" : "IShape", syntax, diagnostics);
        }

        internal NamedTypeSymbol GetInteger(int value, SyntaxNode syntax, BindingDiagnosticBag diagnostics)
        {
            if (_integers.TryGetValue(value, out var cached))
            {
                diagnostics.AddDependency(cached.ContainingAssembly);
                return cached;
            }

            NamedTypeSymbol type;
            if (value == int.MinValue)
            {
                type = GetDefinition("Minimum", syntax, diagnostics);
            }
            else if (value < 0)
            {
                var negative = GetDefinition("Negative`1", syntax, diagnostics);
                if (negative.IsErrorType())
                    return negative;

                var magnitude = GetInteger(-value, syntax, diagnostics);
                type = magnitude.IsErrorType() ? magnitude : negative.Construct(magnitude);
            }
            else if (value < 10)
            {
                type = GetDefinition(s_digits[value], syntax, diagnostics);
            }
            else
            {
                var digit = GetDefinition("Digit`2", syntax, diagnostics);
                if (digit.IsErrorType())
                    return digit;

                var prefix = GetInteger(value / 10, syntax, diagnostics);
                if (prefix.IsErrorType())
                    return prefix;

                var last = GetInteger(value % 10, syntax, diagnostics);
                type = last.IsErrorType() ? last : digit.Construct(prefix, last);
            }

            return type.IsErrorType() ? type : _integers.GetOrAdd(value, type);
        }
    }
}

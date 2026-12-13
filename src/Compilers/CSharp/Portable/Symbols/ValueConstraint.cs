// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis.CSharp.Symbols.Retargeting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.PooledObjects;

namespace Microsoft.CodeAnalysis.CSharp.Symbols
{
    /// <summary>
    /// A closed language of integer predicates. Never run source code or re-bind C#
    /// supplied by a referenced assembly. Operands refer to generic parameters by
    /// owner depth and ordinal, so metadata parameter renames do not affect meaning.
    /// </summary>
    internal sealed class ValueConstraint
    {
        private const int MaxTerms = 64;
        private readonly Term _left;
        private readonly string _comparison;
        private readonly Term _right;

        private ValueConstraint(Term left, string comparison, Term right)
        {
            _left = left;
            _comparison = comparison;
            _right = right;
        }

        public override string ToString() => $"{_left} {_comparison} {_right}";

        internal static ImmutableArray<ValueConstraint> GetConstraints(TypeParameterSymbol parameter)
        {
            if (parameter is SourceOverridingMethodTypeParameterSymbol { OverriddenTypeParameter: { } overridden } implementation)
                return ForImplementation(implementation.DeclaringCompilation, overridden, implementation);

            using var _ = ArrayBuilder<ValueConstraint>.GetInstance(out var predicates);
            if (parameter is RetargetingTypeParameterSymbol retargeted)
            {
                // Synthesized attributes of a source compilation reference are
                // unavailable until emit. Remap ordinal references to the new owner.
                var underlying = GetConstraints(retargeted.UnderlyingTypeParameter);
                if (underlying.IsDefaultOrEmpty)
                    return underlying;

                foreach (var predicate in underlying)
                {
                    if (!TryDecode(parameter, predicate.Encode(), out var constraint))
                        return default;
                    predicates.Add(constraint);
                }
            }
            else if (parameter is SourceTypeParameterSymbol source)
            {
                int? shapeLimit = null;
                foreach (var reference in source.SyntaxReferences)
                {
                    var declaration = reference.GetSyntax().Parent?.Parent;
                    var clauses = declaration switch
                    {
                        TypeDeclarationSyntax type => type.ConstraintClauses,
                        DelegateDeclarationSyntax @delegate => @delegate.ConstraintClauses,
                        MethodDeclarationSyntax method => method.ConstraintClauses,
                        LocalFunctionStatementSyntax function => function.ConstraintClauses,
                        _ => default,
                    };

                    foreach (var clause in clauses)
                    {
                        if (clause.Constraints is [ValueConstraintSyntax predicate] &&
                            clause.Name.Identifier.ValueText == parameter.Name &&
                            TryBind(parameter, predicate, out var constraint))
                        {
                            predicates.Add(constraint);
                        }
                    }

                    if (declaration is not null)
                        AddShapeRestrictions(declaration, source, ref shapeLimit);
                }

                // A dimension in a signature implies a nonnegative integer. A spread
                // followed by k axes similarly reserves k slots in the rank budget.
                // Emit these requirements so explicit or inferred substitutions in
                // another assembly are subject to exactly the same checks.
                if (shapeLimit is int limit)
                    predicates.Add(ShapeRestriction(source, limit));
            }
            else
            {
                foreach (var attribute in parameter.GetAttributes())
                {
                    if (attribute.AttributeClass is { Name: "ValueConstraintAttribute" } type &&
                        ValueArgumentTypes.IsRuntimeType(type))
                    {
                        if (attribute.CommonConstructorArguments is not [{ Kind: TypedConstantKind.Primitive, Value: string encoding }] ||
                            !TryDecode(parameter, encoding, out var constraint))
                        {
                            return default;
                        }

                        predicates.Add(constraint);
                    }
                }
            }

            return predicates.ToImmutable();
        }

        // Rename method parameters by ordinal, and apply the substitution of the
        // declaring type (e.g. a bound that refers to Base<42>'s size parameter).
        private static ImmutableArray<ValueConstraint> ForImplementation(
            CSharpCompilation compilation, TypeParameterSymbol inherited, TypeParameterSymbol implementation)
        {
            var predicates = compilation.ValueArguments.GetConstraints(inherited);
            if (predicates.IsDefaultOrEmpty)
                return predicates;

            var owner = implementation.ContainingSymbol;
            var from = inherited.OriginalDefinition.ContainingSymbol.GetMemberTypeParameters();
            var to = owner.GetMemberTypeParameters();
            if (from.Length != to.Length)
                return default;

            var substitution = new TypeMap(inherited.ContainingType, from, TypeMap.TypeParametersAsTypeSymbolsWithAnnotations(to));
            using var _ = ArrayBuilder<ValueConstraint>.GetInstance(out var result);
            foreach (var predicate in predicates)
            {
                var left = predicate._left.Rebind(substitution, owner);
                var right = predicate._right.Rebind(substitution, owner);
                if (left is null || right is null)
                    return default;

                result.Add(new ValueConstraint(left, predicate._comparison, right));
            }

            return result.ToImmutable();
        }

        internal static bool HaveSameConstraints(CSharpCompilation? compilation, TypeParameterSymbol original, TypeParameterSymbol implementation)
        {
            if (compilation?.SupportsDependentTypes != true)
                return true;

            var kind = ValueArgumentTypes.GetParameterKind(original);
            if (kind != ValueArgumentTypes.GetParameterKind(implementation))
                return false;
            if (kind == ValueParameterKind.None)
                return true;

            var expected = ForImplementation(compilation, original, implementation);
            var actual = compilation.ValueArguments.GetConstraints(implementation);
            if (expected.IsDefault || actual.IsDefault)
                return false;
            if (expected.IsEmpty || actual.IsEmpty)
                return expected.IsEmpty == actual.IsEmpty;

            // As with ordinary constraints, order and duplicate clauses are immaterial.
            using var _ = PooledHashSet<string>.GetInstance(out var clauses);
            foreach (var constraint in expected)
                clauses.Add(constraint.Encode());
            using var __ = PooledHashSet<string>.GetInstance(out var other);
            foreach (var constraint in actual)
                other.Add(constraint.Encode());
            return clauses.SetEquals(other);
        }

        private static void AddShapeRestrictions(SyntaxNode declaration, SourceTypeParameterSymbol parameter, ref int? limit)
        {
            // An implementation change must never change a public signature. Look
            // only at declarative types and skip initializers, bodies and nested
            // declarations. Extension members share the block's type parameters.
            bool isExtension = declaration is ExtensionBlockDeclarationSyntax;
            foreach (var node in declaration.DescendantNodes(n =>
                n == declaration ||
                (n is not (BlockSyntax or ArrowExpressionClauseSyntax or EqualsValueClauseSyntax
                    or AttributeListSyntax or TypeParameterConstraintClauseSyntax or BaseTypeDeclarationSyntax)
                && (n is not MemberDeclarationSyntax || isExtension))))
            {
                if (node is not ValueTypeArgumentSyntax { Expression: CollectionExpressionSyntax shape })
                    continue;

                if (parameter.ValueParameterKind == ValueParameterKind.Shape)
                {
                    if (shape.Elements is [SpreadElementSyntax prefix, ..] &&
                        prefix.Expression.SkipParens() is IdentifierNameSyntax spread &&
                        spread.Identifier.ValueText == parameter.Name)
                    {
                        limit = Math.Min(limit ?? ValueArgumentTypes.MaxRank, ValueArgumentTypes.MaxRank - (shape.Elements.Count - 1));
                    }
                }
                else
                {
                    foreach (var element in shape.Elements)
                    {
                        if (element is ExpressionElementSyntax axis &&
                            axis.Expression.SkipParens() is IdentifierNameSyntax name &&
                            name.Identifier.ValueText == parameter.Name)
                        {
                            limit = 0;
                            return;
                        }
                    }
                }
            }
        }

        private static ValueConstraint ShapeRestriction(SourceTypeParameterSymbol parameter, int limit)
            => parameter.ValueParameterKind == ValueParameterKind.Shape
                ? new ValueConstraint(Term.ParameterReference(parameter, 0, "l")!, "<=", new Term(limit))
                : new ValueConstraint(Term.ParameterReference(parameter, 0, "v")!, ">=", new Term(0));

        internal static bool CheckShapeRestriction(CSharpCompilation compilation, SourceTypeParameterSymbol parameter,
            int limit, SyntaxNode syntax, BindingDiagnosticBag diagnostics)
        {
            // The override target is only known once signature binding is complete.
            // Its signature must match this one, including these dimension positions.
            if (parameter is SourceOverridingMethodTypeParameterSymbol &&
                syntax.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } method &&
                (method.ReturnType.Span.Contains(syntax.Span) || method.ParameterList.Span.Contains(syntax.Span)))
            {
                return true;
            }

            var required = ShapeRestriction(parameter, limit);
            if (!required.IsProven(compilation, parameter, TypeMap.Empty, required._left.Evaluate(TypeMap.Empty), new Evaluation(limit)))
            {
                diagnostics.Add(ErrorCode.ERR_ValueConstraintUnknown, syntax.Location, required.ToString());
                return false;
            }

            if (compilation.ValueArguments.ConstraintConstructor is null)
            {
                diagnostics.Add(ErrorCode.ERR_DependentTypesRuntime, syntax.Location, ValueArgumentTypes.NamespaceName + "ValueConstraintAttribute");
                return false;
            }

            return true;
        }

        internal static bool TryBind(TypeParameterSymbol parameter, ValueConstraintSyntax syntax, [NotNullWhen(true)] out ValueConstraint? result)
        {
            result = null;
            int budget = MaxTerms;
            var left = (syntax.MemberName.ValueText, syntax.ArgumentList) switch
            {
                ("", null) => Term.ParameterReference(parameter, 0, "v"),
                ("", BracketedArgumentListSyntax args) => index(Term.ParameterReference(parameter, 0, "s"), args),
                ("Length", null) => Term.ParameterReference(parameter, 0, "l"),
                ("Product", ArgumentListSyntax { Arguments.Count: 0 }) => Term.ParameterReference(parameter, 0, "p"),
                _ => null,
            };
            if (left is null)
                return false;

            if (syntax.Operand is { } operand)
            {
                var term = bind(operand);
                if (term is null)
                    return false;
                left = new Term(syntax.ArithmeticOperatorToken.Text, left, term);
            }

            var right = bind(syntax.Right);
            if (right is null)
                return false;

            result = new ValueConstraint(left, syntax.OperatorToken.Text, right);
            return true;

            Term? bind(ExpressionSyntax expression)
            {
                if (--budget < 0)
                    return null;

                switch (expression)
                {
                    case LiteralExpressionSyntax { Token.Value: int n }:
                        return new Term(n);
                    case ParenthesizedExpressionSyntax group:
                        return bind(group.Expression);
                    case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.UnaryMinusExpression } minus:
                        if (minus.Operand is LiteralExpressionSyntax { Token.Value: 2147483648U })
                            return new Term(int.MinValue);
                        return bind(minus.Operand) is { } negative ? new Term("-", new Term(0), negative) : null;
                    case BinaryExpressionSyntax binary when IsArithmetic(binary.OperatorToken.Text):
                        return bind(binary.Left) is { } x && bind(binary.Right) is { } y
                            ? new Term(binary.OperatorToken.Text, x, y)
                            : null;
                    case IdentifierNameSyntax name:
                        return lookup(name, "v");
                    case ElementAccessExpressionSyntax { Expression: IdentifierNameSyntax shape } access:
                        return index(lookup(shape, "s"), access.ArgumentList);
                    case MemberAccessExpressionSyntax { Expression: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.IntKeyword }, Name: IdentifierNameSyntax name }:
                        return name.Identifier.ValueText switch
                        {
                            "MaxValue" => new Term(int.MaxValue),
                            "MinValue" => new Term(int.MinValue),
                            _ => null,
                        };
                    case MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax shape, Name: IdentifierNameSyntax { Identifier.ValueText: "Length" } }:
                        return lookup(shape, "l");
                    case InvocationExpressionSyntax
                    {
                        Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax shape, Name.Identifier.ValueText: "Product" },
                        ArgumentList.Arguments.Count: 0
                    }:
                        return lookup(shape, "p");
                    default:
                        return null;
                }
            }

            Term? index(Term? shape, BracketedArgumentListSyntax args)
            {
                if (shape is null || args.Arguments is not [{ NameColon: null, RefKindKeyword.RawKind: 0 } argument])
                    return null;

                if (argument.Expression.SkipParens() is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.IndexExpression } fromEnd)
                {
                    budget -= 2; // S[^i] is encoded as S[S.Length - i].
                    return bind(fromEnd.Operand) is { } offset ? shape.IndexFromEnd(offset) : null;
                }

                return bind(argument.Expression) is { } axis ? new Term("@", shape, axis) : null;
            }

            Term? lookup(IdentifierNameSyntax id, string op)
            {
                Symbol? owner = parameter.ContainingSymbol;
                for (int depth = 0; owner is NamedTypeSymbol or MethodSymbol; depth++, owner = owner.ContainingSymbol)
                {
                    foreach (var candidate in owner.GetMemberTypeParameters())
                    {
                        if (id.Identifier.ValueText == candidate.Name)
                            return Term.ParameterReference(candidate, depth, op);
                    }
                }

                return null;
            }
        }

        internal static bool Check(
            CSharpCompilation compilation, TypeParameterSymbol parameter, TypeMap substitution,
            ArrayBuilder<TypeParameterDiagnosticInfo> diagnostics)
        {
            var constraints = compilation.ValueArguments.GetConstraints(parameter);
            if (constraints.IsDefault)
                return fail(new CSDiagnosticInfo(ErrorCode.ERR_InvalidValueConstraintMetadata, parameter.Name));

            foreach (var predicate in constraints)
            {
                var left = predicate._left.Evaluate(substitution);
                var right = predicate._right.Evaluate(substitution);
                if (predicate.EvaluationError(left, right) is { } error)
                    return fail(error);

                if (left.Value is int x && right.Value is int y)
                {
                    bool satisfied = predicate._comparison switch
                    {
                        "==" => x == y,
                        "!=" => x != y,
                        "<" => x < y,
                        "<=" => x <= y,
                        ">" => x > y,
                        ">=" => x >= y,
                        _ => false,
                    };

                    if (!satisfied)
                        return fail(new CSDiagnosticInfo(ErrorCode.ERR_ValueConstraintNotSatisfied, predicate.ToString(), x, y));
                }
                else if (!predicate.IsProven(compilation, parameter, substitution, left, right))
                {
                    return fail(new CSDiagnosticInfo(ErrorCode.ERR_ValueConstraintUnknown, predicate.ToString()));
                }
            }

            return true;

            bool fail(CSDiagnosticInfo error)
            {
                diagnostics.Add(new TypeParameterDiagnosticInfo(parameter, new UseSiteInfo<AssemblySymbol>(error)));
                return false;
            }
        }

        private bool IsProven(CSharpCompilation compilation, TypeParameterSymbol parameter, TypeMap substitution,
            Evaluation left, Evaluation right)
        {
            // Projections that have simplified to the very same scalar are total.
            if (_comparison is "==" or "<=" or ">=" &&
                left.Variable is { } variable && variable == (object?)right.Variable)
            {
                return true;
            }

            // Forward an identical obligation from the caller, without recursively
            // trying to prove any of the caller's own assumptions.
            if (substitution.SubstituteType(parameter).Type is TypeParameterSymbol actual)
            {
                var assumptions = compilation.ValueArguments.GetConstraints(actual);
                if (!assumptions.IsDefault)
                {
                    foreach (var assumption in assumptions)
                    {
                        if (_comparison == assumption._comparison &&
                            _left.Equivalent(assumption._left, substitution, TypeMap.Empty) &&
                            _right.Equivalent(assumption._right, substitution, TypeMap.Empty))
                        {
                            return true;
                        }
                    }
                }
            }

            // Reflexivity alone is unsound for partial operations. S[0] == S[0]
            // requires a nonempty S, and N + 1 == N + 1 requires N < int.MaxValue.
            if (_left.GetBounds(compilation, substitution, left) is not { } x)
                return false;
            if (_comparison is "==" or "<=" or ">=" && _left.Equivalent(_right, substitution, substitution))
                return true;

            return _right.GetBounds(compilation, substitution, right) is { } y && _comparison switch
            {
                ">=" => x.Lower >= y.Upper,
                ">" => x.Lower > y.Upper,
                "<=" => x.Upper <= y.Lower,
                "<" => x.Upper < y.Lower,
                "==" => x.Lower == x.Upper && x.Lower == y.Lower && y.Lower == y.Upper,
                "!=" => x.Upper < y.Lower || x.Lower > y.Upper,
                _ => false,
            };
        }

        // A bound is a proof that the term is defined for every admissible
        // substitution. Widen intermediate endpoints to long, and discard the
        // proof if even one result might not fit in a checked Int32.
        private readonly record struct Bounds(long Lower, long Upper)
        {
            internal static Bounds? ForParameter(CSharpCompilation compilation, TypeParameterSymbol parameter, string op)
            {
                long lower = op == "v" ? int.MinValue : 0;
                long upper = op == "l" ? ValueArgumentTypes.MaxRank : int.MaxValue;
                // An arbitrary product may overflow. A caller predicate evaluating
                // that product guarantees that it is representable.
                bool representable = op != "p";
                var assumptions = compilation.ValueArguments.GetConstraints(parameter);
                if (assumptions.IsDefault)
                    return null;

                foreach (var assumption in assumptions)
                {
                    if (assumption._left.Op != op)
                        continue;

                    representable = true;
                    if (assumption._right.Evaluate(TypeMap.Empty).Value is int value)
                    {
                        switch (assumption._comparison)
                        {
                            case "==": lower = Math.Max(lower, value); upper = Math.Min(upper, value); break;
                            case ">": lower = Math.Max(lower, (long)value + 1); break;
                            case ">=": lower = Math.Max(lower, value); break;
                            case "<": upper = Math.Min(upper, (long)value - 1); break;
                            case "<=": upper = Math.Min(upper, value); break;
                        }
                    }
                    else if (assumption._right.Op is "l" or "p" or "@" && assumption._comparison is "==" or ">=" or ">")
                    {
                        lower = Math.Max(lower, assumption._comparison == ">" ? 1 : 0);
                    }
                }

                if (!representable && ForParameter(compilation, parameter, "l") is { Upper: <= 1 } rank)
                    return rank.Upper == 0 ? new Bounds(1, 1) : new Bounds(0, int.MaxValue);

                return representable && lower <= upper ? new Bounds(lower, upper) : null;
            }

            internal static Bounds? Combine(string op, Bounds x, Bounds y)
            {
                if (op is "/" or "%" &&
                    ((y.Lower <= 0 && y.Upper >= 0) ||
                     (x.Lower == int.MinValue && y.Lower <= -1 && y.Upper >= -1)))
                {
                    return null;
                }

                Bounds result;
                switch (op)
                {
                    case "+": result = new Bounds(x.Lower + y.Lower, x.Upper + y.Upper); break;
                    case "-": result = new Bounds(x.Lower - y.Upper, x.Upper - y.Lower); break;
                    case "*":
                    case "/":
                        long a = apply(x.Lower, y.Lower), b = apply(x.Lower, y.Upper);
                        long c = apply(x.Upper, y.Lower), d = apply(x.Upper, y.Upper);
                        result = new Bounds(Math.Min(Math.Min(a, b), Math.Min(c, d)), Math.Max(Math.Max(a, b), Math.Max(c, d)));
                        break;
                    case "%":
                        long magnitude = Math.Max(Math.Abs(y.Lower), Math.Abs(y.Upper)) - 1;
                        result = new Bounds(x.Lower >= 0 ? 0 : -magnitude, x.Upper <= 0 ? 0 : magnitude);
                        break;
                    default: return null;
                }

                return result.Lower >= int.MinValue && result.Upper <= int.MaxValue ? result : null;

                long apply(long first, long second) => op == "*" ? first * second : first / second;
            }
        }

        internal (int? Constant, TypeParameterSymbol? Variable) InferValue(TypeMap substitution)
        {
            if (_comparison != "==" || _left.Op != "v")
                return default;

            var value = _right.Evaluate(substitution);
            return (value.Value, value.Variable);
        }

        internal CSDiagnosticInfo? GetInferenceError(TypeMap substitution)
            => _comparison == "==" && _left.Op == "v" ? EvaluationError(default, _right.Evaluate(substitution)) : null;

        private CSDiagnosticInfo? EvaluationError(Evaluation left, Evaluation right)
        {
            if ((left.InvalidIndex ?? right.InvalidIndex) is int axis)
                return new CSDiagnosticInfo(ErrorCode.ERR_ShapeIndexOutOfRange, axis, ToString());

            return left.Invalid || right.Invalid ? new CSDiagnosticInfo(ErrorCode.ERR_ValueConstraintEvaluation, ToString()) : null;
        }

        private static bool IsArithmetic(string op) => op is "+" or "-" or "*" or "/" or "%";

        private readonly record struct Evaluation(
            int? Value, bool Invalid = false, int? InvalidIndex = null, TypeParameterSymbol? Variable = null)
        {
            internal static Evaluation Scalar(TypeSymbol type)
                => ValueArgumentTypes.TryGetInteger(type, out int value) ? new Evaluation(value)
                    : type is TypeParameterSymbol parameter && ValueArgumentTypes.GetParameterKind(parameter) == ValueParameterKind.Integer
                        ? new Evaluation(null, Variable: parameter)
                        : default;
        }

        private sealed class Term
        {
            internal readonly string Op;
            private readonly int _number;
            private readonly TypeParameterSymbol? _parameter;
            private readonly Term? _left;
            private readonly Term? _right;

            internal bool RefersTo(TypeParameterSymbol parameter) => _parameter == (object)parameter;
            internal bool StartsWith(TypeParameterSymbol parameter) => _left?.StartsWith(parameter) ?? RefersTo(parameter);

            internal Term(int value) => (Op, _number) = ("#", value);

            internal Term(string op, Term left, Term right)
                => (Op, _left, _right) = (op, left, right);

            private Term(string op, TypeParameterSymbol parameter, int depth)
                => (Op, _parameter, _number) = (op, parameter, depth);

            internal static Term? ParameterReference(TypeParameterSymbol parameter, int depth, string? op)
                => (ValueArgumentTypes.GetParameterKind(parameter), op) switch
                {
                    (ValueParameterKind.Integer, "v") or (ValueParameterKind.Shape, "p" or "l" or "s")
                        => new Term(op, parameter, depth),
                    _ => null,
                };

            internal Term IndexFromEnd(Term offset)
                => new Term("@", this, new Term("-", new Term("l", _parameter!, _number), offset));

            private Term? OffsetFromEnd(TypeMap? map = null)
            {
                if (Op != "@" || _right is not { Op: "-", _left: { Op: "l" } length, _right: { } offset })
                    return null;

                return _left!._parameter == (object?)length._parameter ||
                    (map is not null && TypeSymbol.Equals(map.SubstituteType(_left._parameter!).Type,
                        map.SubstituteType(length._parameter!).Type, TypeCompareKind.ConsiderEverything))
                    ? offset : null;
            }

            public override string ToString() => Op switch
            {
                "#" => _number.ToString(CultureInfo.InvariantCulture),
                "v" or "s" => _parameter!.Name,
                "@" when OffsetFromEnd() is { } offset => $"{_left}[^{offset}]",
                "@" => $"{_left}[{_right}]",
                "l" => _parameter!.Name + ".Length",
                "p" => _parameter!.Name + ".Product()",
                _ => $"({_left} {Op} {_right})",
            };

            internal Term? Rebind(TypeMap substitution, Symbol owner)
            {
                if (Op == "#")
                    return this;
                if (Op == "@" && Evaluate(substitution).Value is int dimension)
                    return new Term(dimension);

                if (_parameter is not null)
                {
                    if (substitution.SubstituteType(_parameter).Type is TypeParameterSymbol renamed)
                    {
                        Symbol? current = owner;
                        for (int depth = 0; current is MethodSymbol or NamedTypeSymbol; depth++, current = current.ContainingSymbol)
                        {
                            if (renamed.ContainingSymbol == current)
                                return ParameterReference(renamed, depth, Op);
                        }

                        return null;
                    }

                    return Op != "s" && Evaluate(substitution).Value is int value ? new Term(value) : null;
                }

                return _left!.Rebind(substitution, owner) is { } x && _right!.Rebind(substitution, owner) is { } y
                    ? new Term(Op, x, y)
                    : null;
            }

            internal string Encode()
            {
                if (_parameter is not null)
                    return FormattableString.Invariant($"{Op}{_number}:{_parameter.Ordinal}");
                if (Op == "#")
                    return "#" + _number.ToString(CultureInfo.InvariantCulture);
                return $"{_left!.Encode()} {_right!.Encode()} {Op}";
            }

            internal bool Equivalent(Term other, TypeMap current, TypeMap otherMap)
            {
                if (Op != other.Op)
                    return false;

                if (_parameter is not null)
                    return TypeSymbol.Equals(current.SubstituteType(_parameter).Type,
                        otherMap.SubstituteType(other._parameter!).Type, TypeCompareKind.ConsiderEverything);

                if (Op == "#")
                    return _number == other._number;

                return _left!.Equivalent(other._left!, current, otherMap) && _right!.Equivalent(other._right!, current, otherMap);
            }

            internal Bounds? GetBounds(CSharpCompilation compilation, TypeMap map, Evaluation evaluation = default)
            {
                if (evaluation.Invalid)
                    return null;
                if (evaluation.Value is int value)
                    return new Bounds(value, value);
                if (evaluation.Variable is { } variable)
                    return Bounds.ForParameter(compilation, variable, "v");

                if (Op == "#")
                    return new Bounds(_number, _number);
                if (_parameter is not null)
                {
                    var type = map.SubstituteType(_parameter).Type;
                    return Op == "v" ? scalar(type) : shape(type);
                }

                var offset = OffsetFromEnd(map);
                if (_left!.GetBounds(compilation, map) is not { } x || (offset ?? _right!).GetBounds(compilation, map) is not { } y)
                    return null;

                if (Op == "@")
                {
                    bool valid = offset is null ? y.Lower >= 0 && y.Upper < x.Lower : y.Lower > 0 && y.Upper <= x.Lower;
                    return valid ? new Bounds(0, int.MaxValue) : null;
                }

                return Bounds.Combine(Op, x, y);

                Bounds? scalar(TypeSymbol type) => type is TypeParameterSymbol p
                    ? Bounds.ForParameter(compilation, p, "v")
                    : ValueArgumentTypes.TryGetInteger(type, out int n) ? new Bounds(n, n) : null;

                Bounds? shape(TypeSymbol type)
                {
                    bool product = Op == "p";
                    Bounds suffix = product ? new Bounds(1, 1) : new Bounds(0, 0);
                    int count = 0;
                    while (type is NamedTypeSymbol { Name: "Append", Arity: 2 } append && ValueArgumentTypes.IsRuntimeType(append))
                    {
                        if (++count > ValueArgumentTypes.MaxRank)
                            return null;
                        var args = append.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                        if (product)
                        {
                            if (scalar(args[1].Type) is not { Lower: >= 0 } factor ||
                                Bounds.Combine("*", suffix, factor) is not { } combined)
                            {
                                return null;
                            }
                            suffix = combined;
                        }
                        type = args[0].Type;
                    }

                    if (!product)
                        suffix = new Bounds(count, count);
                    if (type is NamedTypeSymbol { Name: "Empty", Arity: 0 } empty && ValueArgumentTypes.IsRuntimeType(empty))
                        return suffix;
                    if (type is TypeParameterSymbol parameter &&
                        Bounds.ForParameter(compilation, parameter, product ? "p" : "l") is { } prefix)
                    {
                        return Bounds.Combine(product ? "*" : "+", prefix, suffix);
                    }

                    return null;
                }
            }

            internal Evaluation Evaluate(TypeMap map)
            {
                if (Op == "#")
                    return new Evaluation(_number);

                if (_parameter is not null)
                {
                    var type = map.SubstituteType(_parameter).Type;
                    if (Op == "v")
                        return Evaluation.Scalar(type);

                    int length = 0;
                    long product = 1;
                    bool known = true;
                    TypeParameterSymbol? factor = null;
                    while (type is NamedTypeSymbol { Name: "Append", Arity: 2 } append && ValueArgumentTypes.IsRuntimeType(append))
                    {
                        if (++length > ValueArgumentTypes.MaxRank)
                            return new Evaluation(null, Invalid: true);

                        var args = append.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                        if (Op == "p")
                        {
                            var size = Evaluation.Scalar(args[1].Type);
                            if (size.Value is not int dimension)
                            {
                                if (factor is not null || size.Variable is null)
                                    known = false;
                                factor = size.Variable;
                            }
                            else if (dimension < 0)
                                return new Evaluation(null, Invalid: true);
                            else if (dimension == 0)
                                return new Evaluation(0);
                            else if (product <= int.MaxValue)
                                product *= dimension; // A remaining zero may still make the product representable.
                        }

                        type = args[0].Type;
                    }

                    if (!known || type is not NamedTypeSymbol { Name: "Empty", Arity: 0 } empty || !ValueArgumentTypes.IsRuntimeType(empty))
                        return default;

                    // The product of [1, N] is N. A nontrivial coefficient
                    // would require a new value identity, which we cannot invent.
                    if (factor is not null)
                        return product == 1 ? new Evaluation(null, Variable: factor) : default;

                    return product > int.MaxValue ? new Evaluation(null, Invalid: true)
                        : new Evaluation(Op == "p" ? (int)product : length);
                }

                var left = _left!.Evaluate(map);
                var right = _right!.Evaluate(map);
                if (left.Invalid || right.Invalid)
                    return left.Invalid ? left : right;
                if (Op is "/" or "%" && (right.Value == 0 || (left.Value == int.MinValue && right.Value == -1)))
                    return new Evaluation(null, Invalid: true);
                if (left.Value is not int x || right.Value is not int y)
                {
                    // With an unknown prefix, the absolute axis is unknown too.
                    // A suffix projection like S[S.Length - 1] can still select
                    // the last type argument of [..Batch, Rows, Columns].
                    if (OffsetFromEnd(map) is { Op: "#" or "v" } offset &&
                        offset.Evaluate(map).Value is int fromEnd && fromEnd is > 0 and <= ValueArgumentTypes.MaxRank)
                    {
                        var shape = map.SubstituteType(_left._parameter!).Type;
                        while (shape is NamedTypeSymbol { Name: "Append", Arity: 2 } append && ValueArgumentTypes.IsRuntimeType(append))
                        {
                            var args = append.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                            if (--fromEnd == 0)
                                return Evaluation.Scalar(args[1].Type);
                            shape = args[0].Type;
                        }
                    }

                    return default;
                }

                if (Op == "@")
                {
                    // The shape is represented from the last dimension inwards.
                    // Its rank was validated by the left operand above.
                    if ((uint)y >= (uint)x)
                        return new Evaluation(null, Invalid: true, InvalidIndex: y);

                    var shape = map.SubstituteType(_left._parameter!).Type;
                    for (int i = x - 1; i >= y; i--)
                    {
                        var args = ((NamedTypeSymbol)shape).TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                        if (i == y)
                            return Evaluation.Scalar(args[1].Type);
                        shape = args[0].Type;
                    }
                }

                long result = Op switch
                {
                    "+" => (long)x + y,
                    "-" => (long)x - y,
                    "*" => (long)x * y,
                    "/" => (long)x / y,
                    "%" => (long)x % y,
                    _ => long.MaxValue,
                };

                return result is >= int.MinValue and <= int.MaxValue
                    ? new Evaluation((int)result) : new Evaluation(null, Invalid: true);
            }
        }

        // Postfix order makes the format independent of syntax trivia, parser versions
        // and operator precedence. Both the length and stack size are bounded on import.
        internal string Encode() => $"1 {_left.Encode()} {_right.Encode()} {_comparison}";

        private static bool TryDecode(TypeParameterSymbol parameter, string encoding, [NotNullWhen(true)] out ValueConstraint? result)
        {
            result = null;
            if (encoding.Length is 0 or > 4096)
                return false;
            var tokens = encoding.Split(' ');
            if (tokens.Length < 4 || tokens.Length > 2 * MaxTerms + 5 || tokens[0] != "1" ||
                tokens[tokens.Length - 1] is not ("==" or "!=" or "<" or ">" or "<=" or ">="))
            {
                return false;
            }

            using var _ = ArrayBuilder<Term>.GetInstance(out var stack);
            for (int i = 1; i < tokens.Length - 1; i++)
            {
                var token = tokens[i];
                if (IsArithmetic(token) || token == "@")
                {
                    if (stack.Count < 2)
                        return false;
                    var right = stack.Pop();
                    var left = stack.Pop();
                    if (right.Op == "s" || (token == "@") != (left.Op == "s"))
                        return false;
                    stack.Push(new Term(token, left, right));
                    continue;
                }

                if (token.Length < 2)
                    return false;
                if (token[0] == '#')
                {
                    if (!int.TryParse(token.Substring(1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int constant))
                        return false;
                    stack.Push(new Term(constant));
                    continue;
                }

                int separator = token.IndexOf(':');
                if (separator < 2 ||
                    !int.TryParse(token.Substring(1, separator - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int depth) ||
                    !int.TryParse(token.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
                    return false;

                Symbol? owner = parameter.ContainingSymbol;
                for (int j = 0; j < depth && owner is not null; j++)
                    owner = owner.ContainingSymbol;

                if (owner is not (NamedTypeSymbol or MethodSymbol))
                    return false;
                var parameters = owner.GetMemberTypeParameters();
                if (ordinal >= parameters.Length || Term.ParameterReference(parameters[ordinal], depth, token.Substring(0, 1)) is not { } term)
                    return false;
                stack.Push(term);
            }

            // As in source, a predicate must be attached to its leftmost
            // parameter. Assuming a different parameter's bounds is unsound.
            if (stack.Count != 2 || stack[0].Op == "s" || stack[1].Op == "s" || !stack[0].StartsWith(parameter))
                return false;

            result = new ValueConstraint(stack[0], tokens[tokens.Length - 1], stack[1]);
            return true;
        }
    }
}

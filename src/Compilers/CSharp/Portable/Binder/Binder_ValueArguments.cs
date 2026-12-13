// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.PooledObjects;
using Microsoft.CodeAnalysis.Text;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal partial class Binder
    {
        // Ordinary expression lookup does not take a basesBeingResolved argument.
        // Retain it for the duration of constant binding in a base list, including
        // any nested checked/unchecked binders. Otherwise D.Missing in
        // "class D : Buffer<D.Missing + 1>" recursively looks up D's base.
        private sealed class BaseValueArgumentBinder(Binder next, ConsList<TypeSymbol> bases)
            : Binder(next, next.Flags | BinderFlags.SuppressConstraintChecks)
        {
            internal readonly ConsList<TypeSymbol> Bases = bases;
        }

        private Binder WithValueArgumentBases(ConsList<TypeSymbol>? bases)
            => bases is null ? this : new BaseValueArgumentBinder(this, bases);

        private ConsList<TypeSymbol>? GetValueArgumentBases()
        {
            for (Binder? binder = this; binder is not null && binder.Flags.Includes(BinderFlags.SuppressConstraintChecks); binder = binder.Next)
            {
                if (binder is BaseValueArgumentBinder argument)
                    return argument.Bases;
            }

            return null;
        }

        // Binding a constant can demand a fresh binder for its own declaration,
        // for example "static Buffer<F> F". That path does not carry a binder's
        // normal recursion state. As with local type inference, track only the
        // expressions on the current stack, and return the set even on cancellation.
        [ThreadStatic]
        private static PooledHashSet<(SyntaxTree Tree, TextSpan Span)>? s_valueArgumentsInProgress;

        private BoundExpression? BindValueArgumentConstant(ExpressionSyntax expression, BindingDiagnosticBag diagnostics)
        {
            if (expression is LiteralExpressionSyntax)
                return BindExpression(expression, diagnostics);

            var inProgress = s_valueArgumentsInProgress ??= PooledHashSet<(SyntaxTree, TextSpan)>.GetInstance();
            var key = (expression.SyntaxTree, expression.Span);
            if (!inProgress.Add(key))
            {
                diagnostics.Add(ErrorCode.ERR_CircConstValue, expression.Location, expression);
                return null;
            }

            try
            {
                return BindExpression(expression, diagnostics);
            }
            finally
            {
                inProgress.Remove(key);
                if (inProgress.Count == 0)
                {
                    s_valueArgumentsInProgress = null;
                    inProgress.Free();
                }
            }
        }

        private static bool IsBindingValueArgument(SyntaxNode node)
        {
            if (s_valueArgumentsInProgress is { } expressions)
            {
                foreach (var (tree, span) in expressions)
                {
                    if (tree == node.SyntaxTree && span.Contains(node.Span))
                        return true;
                }
            }

            return false;
        }

        private BoundExpression BindValueParameter(
            SyntaxNode syntax, SourceTypeParameterSymbol parameter, BindingDiagnosticBag diagnostics, bool hasErrors)
        {
            var contract = Compilation.ValueArguments.GetInterface(parameter.ValueParameterKind, syntax, diagnostics);
            var receiver = new BoundTypeExpression(syntax, isInUnsafeRegion: InUnsafeRegion, null, parameter).MakeCompilerGenerated();
            if (contract.GetMembers("Value") is [PropertySymbol
                {
                    IsStatic: true, IsAbstract: true, RefKind: RefKind.None,
                    GetMethod.DeclaredAccessibility: Accessibility.Public, SetMethod: null
                } property] &&
                (parameter.ValueParameterKind == ValueParameterKind.Integer
                    ? property.Type.SpecialType == SpecialType.System_Int32
                    : property.Type is NamedTypeSymbol { TypeArgumentsWithAnnotationsNoUseSiteDiagnostics: [{ Type.SpecialType: SpecialType.System_Int32 }] } span &&
                      span.IsReadOnlySpan()))
            {
                CheckReceiverAndRuntimeSupportForSymbolAccess(syntax, receiver, property, diagnostics);
                return BindPropertyAccess(syntax, receiver, property, diagnostics, LookupResultKind.Viable, hasErrors);
            }

            if (!contract.IsErrorType())
                diagnostics.Add(ErrorCode.ERR_DependentTypesRuntime, syntax.Location, contract.Name + ".Value");

            return ToBadExpression(receiver);
        }

        private TypeWithAnnotations BindValueTypeArgument(ExpressionSyntax expression, BindingDiagnosticBag diagnostics)
        {
            TypeSymbol result = expression is CollectionExpressionSyntax collection
                ? BindShapeArgument(collection, diagnostics)
                : BindIntegerArgument(expression, diagnostics, isDimension: false);

            return TypeWithAnnotations.Create(result);
        }

        private SourceTypeParameterSymbol? LookupValueParameter(ExpressionSyntax expression)
        {
            if (expression.SkipParens() is not IdentifierNameSyntax identifier)
                return null;

            // A method's type parameters are in scope in its signature, even though
            // executable expression lookup there normally excludes them.
            var result = LookupResult.GetInstance();
            var useSiteInfo = CompoundUseSiteInfo<AssemblySymbol>.Discarded;
            LookupSymbolsWithFallback(result, identifier.Identifier.ValueText, 0, ref useSiteInfo,
                options: LookupOptions.NamespacesOrTypesOnly);
            var parameter = result.IsSingleViable ? result.SingleSymbolOrDefault as SourceTypeParameterSymbol : null;
            result.Free();
            return parameter;
        }

        private TypeSymbol BindIntegerArgument(ExpressionSyntax expression, BindingDiagnosticBag diagnostics, bool isDimension)
        {
            if (LookupValueParameter(expression) is { ValueParameterKind: ValueParameterKind.Integer } parameter)
            {
                if (isDimension && !ValueConstraint.CheckShapeRestriction(Compilation, parameter, 0, expression, diagnostics))
                    return CreateErrorType(expression.ToString());

                return parameter;
            }

            // Do not bind calls, lambdas or executable constructs in a type
            // signature. They require an executable binder and cannot provide
            // an integer constant. Ordinary numeric expressions still use the
            // C# constant folder, including its checked arithmetic rules.
            if (expression is not LiteralExpressionSyntax && !IsConstantSyntax(expression))
            {
                diagnostics.Add(ErrorCode.ERR_ValueArgumentRequired, expression.Location, expression);
                return CreateErrorType(expression.ToString());
            }

            if (expression.SkipParens() is BinaryExpressionSyntax or PrefixUnaryExpressionSyntax)
            {
                foreach (var node in expression.DescendantNodes())
                {
                    if (node is IdentifierNameSyntax id &&
                        id.Parent is not MemberAccessExpressionSyntax &&
                        LookupValueParameter(id) is { ValueParameterKind: ValueParameterKind.Integer })
                    {
                        diagnostics.Add(ErrorCode.ERR_OpenValueExpression, expression.Location, expression);
                        return CreateErrorType(expression.ToString());
                    }
                }
            }

            var bound = BindValueArgumentConstant(expression, diagnostics);
            if (bound is { HasErrors: false })
            {
                if (GetIntegerConstant(bound) is int value)
                {
                    NoteValueArgumentReads(bound);
                    if (!isDimension || value >= 0)
                        return Compilation.ValueArguments.GetInteger(value, expression, diagnostics);

                    diagnostics.Add(ErrorCode.ERR_InvalidShapeDimension, expression.Location, value);
                }
                else
                {
                    diagnostics.Add(ErrorCode.ERR_ValueArgumentRequired, expression.Location, expression);
                }
            }

            return CreateErrorType(expression.ToString());
        }

        // Apply the standard implicit integral conversions to int. In particular,
        // an enum constant with an int underlying type is not itself an int.
        private static int? GetIntegerConstant(BoundExpression expression)
            => expression.ConstantValueOpt is { IsBad: false } constant ? expression.Type?.SpecialType switch
            {
                SpecialType.System_Int32 => constant.Int32Value,
                SpecialType.System_Byte => constant.ByteValue,
                SpecialType.System_SByte => constant.SByteValue,
                SpecialType.System_Int16 => constant.Int16Value,
                SpecialType.System_UInt16 => constant.UInt16Value,
                SpecialType.System_Char => constant.CharValue,
                _ => null,
            } : null;

        internal BoundExpression? BindValueArgumentForSemanticModel(ExpressionSyntax expression)
        {
            if (expression is ValueTypeArgumentSyntax)
                return BindExpression(expression, BindingDiagnosticBag.Discarded);

            if (expression.Parent is TypeArgumentListSyntax)
            {
                // Preserve the same type-before-value lookup order as BindTypeArgument.
                if (expression is not (IdentifierNameSyntax or QualifiedNameSyntax) ||
                    !BindType(expression, BindingDiagnosticBag.Discarded).Type.IsErrorType())
                    return null;
            }
            else if (LookupValueParameter(expression) is { ValueParameterKind: not ValueParameterKind.None } parameter)
            {
                return BindValueParameter(expression, parameter, BindingDiagnosticBag.Discarded, hasErrors: false);
            }

            // A member being invoked or indexed is not a constant reference.
            // This also covers the Product() intrinsic of a shape constraint.
            if (SyntaxFacts.IsInvoked(expression) || SyntaxFacts.IsIndexed(expression) || !IsConstantSyntax(expression))
                return null;

            var bound = BindValueArgumentConstant(expression, BindingDiagnosticBag.Discarded);
            return bound is not null && GetIntegerConstant(bound) is not null ? bound : null;
        }

        private static bool IsConstantSyntax(ExpressionSyntax expression)
        {
            foreach (var node in expression.DescendantNodesAndSelf())
            {
                if (node is not (LiteralExpressionSyntax or NameSyntax or PredefinedTypeSyntax or MemberAccessExpressionSyntax
                    or ParenthesizedExpressionSyntax or PrefixUnaryExpressionSyntax or BinaryExpressionSyntax
                    or CastExpressionSyntax or CheckedExpressionSyntax or ConditionalExpressionSyntax
                    or DefaultExpressionSyntax or SizeOfExpressionSyntax))
                {
                    return false;
                }
            }

            return true;
        }

        private void NoteValueArgumentReads(BoundExpression bound)
        {
            // SourceMemberContainerTypeSymbol excludes const fields from unused
            // field diagnostics. Only locals need an explicit read before erasure.
            if (!IsSemanticModelBinder && bound is not (BoundLiteral or BoundFieldAccess))
                new ValueArgumentReadWalker().Visit(bound);
        }

        private sealed class ValueArgumentReadWalker : BoundTreeWalkerWithStackGuardWithoutRecursionOnTheLeftOfBinaryOperator
        {
            public override BoundNode? VisitLocal(BoundLocal node)
            {
                if (node.LocalSymbol is SourceLocalSymbol { IsConst: true } local)
                    local.ReadInValueArgument = true;
                return null;
            }
        }

        private TypeSymbol BindShapeArgument(CollectionExpressionSyntax collection, BindingDiagnosticBag diagnostics)
        {
            var elements = collection.Elements;
            var types = Compilation.ValueArguments;
            TypeSymbol prefix;
            int index = 0;

            if (elements.Count > 0 && elements[0] is SpreadElementSyntax spread)
            {
                if (LookupValueParameter(spread.Expression) is not { ValueParameterKind: ValueParameterKind.Shape } parameter)
                {
                    diagnostics.Add(ErrorCode.ERR_ShapePrefix, spread.Location);
                    return CreateErrorType(collection.ToString());
                }

                prefix = parameter;
                index++;
            }
            else
            {
                prefix = types.GetDefinition("Empty", collection, diagnostics);
            }

            if (elements.Count - index > ValueArgumentTypes.MaxRank)
            {
                diagnostics.Add(ErrorCode.ERR_ShapeRank, collection.Location, ValueArgumentTypes.MaxRank);
                return CreateErrorType(collection.ToString());
            }

            if (index == elements.Count || prefix.IsErrorType())
                return prefix;

            if (prefix is SourceTypeParameterSymbol batch &&
                !ValueConstraint.CheckShapeRestriction(Compilation, batch, ValueArgumentTypes.MaxRank - (elements.Count - index), elements[0], diagnostics))
            {
                return CreateErrorType(collection.ToString());
            }

            var append = types.GetDefinition("Append`2", collection, diagnostics);
            if (append.IsErrorType())
                return append;

            for (; index < elements.Count; index++)
            {
                if (elements[index] is not ExpressionElementSyntax element)
                {
                    diagnostics.Add(ErrorCode.ERR_ShapePrefix, elements[index].Location);
                    return CreateErrorType(collection.ToString());
                }

                var dimension = BindIntegerArgument(element.Expression, diagnostics, isDimension: true);
                if (dimension.IsErrorType())
                    return dimension;

                prefix = append.Construct(prefix, dimension);
            }

            return prefix;
        }
    }
}

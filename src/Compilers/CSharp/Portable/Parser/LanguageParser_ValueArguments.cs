// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.Syntax.InternalSyntax;

namespace Microsoft.CodeAnalysis.CSharp.Syntax.InternalSyntax
{
    internal sealed partial class LanguageParser
    {
        private static bool IsValueComparison(SyntaxKind kind)
            => kind is SyntaxKind.EqualsEqualsToken or SyntaxKind.ExclamationEqualsToken or SyntaxKind.LessThanToken
                or SyntaxKind.LessThanEqualsToken or SyntaxKind.GreaterThanToken or SyntaxKind.GreaterThanEqualsToken;

        private static bool IsValueArithmetic(SyntaxKind kind)
            => kind is SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.AsteriskToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken;

        private static bool IsValueConstraintStart(SyntaxKind kind)
            => IsValueComparison(kind) || IsValueArithmetic(kind) || kind is SyntaxKind.DotToken or SyntaxKind.OpenBracketToken;

        private TypeParameterConstraintClauseSyntax ParseValueConstraint(SyntaxToken where, IdentifierNameSyntax name)
        {
            // A projection belongs to the named parameter of the clause. It is
            // not a conditional-access expression, even during error recovery.
            var dot = CurrentToken.Kind == SyntaxKind.DotToken ? EatToken() : null;
            var member = dot is null ? null : ParseIdentifierToken();
            BaseArgumentListSyntax? arguments = CurrentToken.Kind switch
            {
                SyntaxKind.OpenParenToken when member is not null => ParseParenthesizedArgumentList(),
                SyntaxKind.OpenBracketToken when member is null => ParseBracketedArgumentList(),
                _ => null,
            };

            var arithmetic = IsValueArithmetic(CurrentToken.Kind) ? EatToken() : null;
            var operand = arithmetic is null ? null : ParseSubExpression(Precedence.Multiplicative);
            var comparison = IsValueComparison(CurrentToken.Kind) ? EatToken() : EatToken(SyntaxKind.EqualsEqualsToken);
            var right = ParseSubExpression(Precedence.Relational);
            var value = _syntaxFactory.ValueConstraint(dot, member, arguments, arithmetic, operand, comparison, right);
            var constraints = _pool.AllocateSeparated<TypeParameterConstraintSyntax>();
            constraints.Add(value);
            return _syntaxFactory.TypeParameterConstraintClause(where, name, colonToken: null, _pool.ToListAndFree(constraints));
        }

        // Simple names stay as IdentifierNameSyntax. Only binding can tell whether N in
        // Buffer<N> denotes a type, a constant, or a value parameter.
        private bool IsValueTypeArgumentStart()
        {
            switch (CurrentToken.Kind)
            {
                case SyntaxKind.OpenBracketToken:
                case SyntaxKind.NumericLiteralToken:
                case SyntaxKind.CharacterLiteralToken:
                case SyntaxKind.SizeOfKeyword:
                case SyntaxKind.CheckedKeyword:
                case SyntaxKind.UncheckedKeyword:
                case SyntaxKind.DefaultKeyword:
                case SyntaxKind.TildeToken:
                case SyntaxKind.MinusToken:
                case SyntaxKind.PlusToken:
                    return true;
                case var kind when IsPredefinedType(kind):
                    return PeekToken(1).Kind == SyntaxKind.DotToken;
                case SyntaxKind.IdentifierToken:
                    int offset = 1;
                    while (PeekToken(offset).Kind == SyntaxKind.DotToken && PeekToken(offset + 1).Kind == SyntaxKind.IdentifierToken)
                        offset += 2;
                    return IsArithmeticOperator(offset);
                case SyntaxKind.OpenParenToken:
                    // A tuple type always has a comma at the outermost level.
                    using (GetDisposableResetPoint(resetOnDispose: true))
                    {
                        return ScanValueTypeArgument();
                    }
                default:
                    return false;
            }
        }

        private bool IsArithmeticOperator(int offset)
        {
            return PeekToken(offset).Kind switch
            {
                SyntaxKind.PlusToken or SyntaxKind.MinusToken or SyntaxKind.SlashToken or SyntaxKind.PercentToken => true,
                // Preserve pointer types, including nested pointers.
                SyntaxKind.AsteriskToken => PeekToken(offset + 1).Kind is SyntaxKind.NumericLiteralToken
                    or SyntaxKind.IdentifierToken or SyntaxKind.OpenParenToken or SyntaxKind.MinusToken or SyntaxKind.PlusToken,
                _ => false
            };
        }

        // Look ahead without constructing syntax, recursively scanning types, or interpreting
        // '>' as a relational operator. As with T in M<T>, use the token following the list
        // to distinguish invocation from a comparison in an expression context.
        private bool ScanValueTypeArgument()
        {
            int parentheses = 0;
            int brackets = 0;
            do
            {
                switch (CurrentToken.Kind)
                {
                    case SyntaxKind.OpenParenToken:
                        parentheses++;
                        break;
                    case SyntaxKind.CloseParenToken:
                        if (--parentheses < 0)
                            return false;
                        break;
                    case SyntaxKind.OpenBracketToken:
                        brackets++;
                        break;
                    case SyntaxKind.CloseBracketToken:
                        if (--brackets < 0)
                            return false;
                        break;
                    case SyntaxKind.CommaToken when brackets > 0:
                    case SyntaxKind.DotDotToken when brackets > 0:
                    case SyntaxKind.DotToken:
                    case SyntaxKind.IdentifierToken:
                    case var kind when IsPredefinedType(kind):
                    case SyntaxKind.CharacterLiteralToken:
                    case SyntaxKind.SizeOfKeyword:
                    case SyntaxKind.CheckedKeyword:
                    case SyntaxKind.UncheckedKeyword:
                    case SyntaxKind.DefaultKeyword:
                    case SyntaxKind.TildeToken:
                    case SyntaxKind.LessThanLessThanToken when parentheses > 0 || brackets > 0:
                    case SyntaxKind.GreaterThanToken when parentheses > 0 || brackets > 0:
                    case SyntaxKind.AmpersandToken when parentheses > 0 || brackets > 0:
                    case SyntaxKind.BarToken when parentheses > 0 || brackets > 0:
                    case SyntaxKind.CaretToken when parentheses > 0 || brackets > 0:
                    case SyntaxKind.NumericLiteralToken:
                    case SyntaxKind.PlusToken:
                    case SyntaxKind.MinusToken:
                    case SyntaxKind.AsteriskToken:
                    case SyntaxKind.SlashToken:
                    case SyntaxKind.PercentToken:
                        break;
                    default:
                        return false;
                }

                EatToken();
            }
            while (parentheses != 0 || brackets != 0 || CurrentToken.Kind is not (SyntaxKind.CommaToken or SyntaxKind.GreaterThanToken));

            return true;
        }
    }
}

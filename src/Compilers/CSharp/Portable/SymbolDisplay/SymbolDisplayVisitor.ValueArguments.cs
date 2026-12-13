// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.PooledObjects;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal partial class SymbolDisplayVisitor
    {
        private void AddValueParameterType(TypeParameterSymbol parameter)
        {
            var kind = ValueArgumentTypes.GetParameterKind(parameter);
            if (kind == ValueParameterKind.None)
                return;

            AddKeyword(SyntaxKind.ConstKeyword);
            AddSpace();
            AddKeyword(SyntaxKind.IntKeyword);
            if (kind == ValueParameterKind.Shape)
            {
                AddPunctuation(SyntaxKind.OpenBracketToken);
                AddPunctuation(SyntaxKind.CloseBracketToken);
            }

            AddSpace();
        }

        private bool TryAddValueArgument(NamedTypeSymbol symbol)
        {
            if (ValueArgumentTypes.TryGetInteger(symbol, out int number))
            {
                AddLiteralValue(SpecialType.System_Int32, number);
                return true;
            }

            if (symbol.Name is not ("Append" or "Empty") || !ValueArgumentTypes.IsRuntimeType(symbol))
                return false;

            using var _ = ArrayBuilder<TypeSymbol>.GetInstance(out var dimensions);
            TypeSymbol prefix = symbol;
            while (prefix is NamedTypeSymbol { Name: "Append", Arity: 2 } append &&
                   ValueArgumentTypes.IsRuntimeType(append))
            {
                if (dimensions.Count == ValueArgumentTypes.MaxRank)
                    return false;

                var args = append.TypeArgumentsWithAnnotationsNoUseSiteDiagnostics;
                dimensions.Add(args[1].Type);
                prefix = args[0].Type;
            }

            if (prefix is not TypeParameterSymbol &&
                !(prefix is NamedTypeSymbol { Name: "Empty", Arity: 0 } empty && ValueArgumentTypes.IsRuntimeType(empty)))
            {
                return false;
            }

            AddPunctuation(SyntaxKind.OpenBracketToken);
            bool needsSeparator = false;
            if (prefix is TypeParameterSymbol)
            {
                AddPunctuation(SyntaxKind.DotDotToken);
                prefix.GetPublicSymbol().Accept(NotFirstVisitor);
                needsSeparator = true;
            }

            for (int i = dimensions.Count - 1; i >= 0; i--)
            {
                if (needsSeparator)
                {
                    AddPunctuation(SyntaxKind.CommaToken);
                    AddSpace();
                }

                dimensions[i].GetPublicSymbol().Accept(NotFirstVisitor);
                needsSeparator = true;
            }

            AddPunctuation(SyntaxKind.CloseBracketToken);
            return true;
        }
    }
}

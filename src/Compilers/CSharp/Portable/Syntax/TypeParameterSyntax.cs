// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.CodeAnalysis.CSharp
{
    public partial class SyntaxFactory
    {
        public static TypeParameterConstraintClauseSyntax TypeParameterConstraintClause(IdentifierNameSyntax name, SeparatedSyntaxList<TypeParameterConstraintSyntax> constraints)
            => TypeParameterConstraintClause(Token(SyntaxKind.WhereKeyword), name,
                constraints is [ValueConstraintSyntax] ? default : Token(SyntaxKind.ColonToken), constraints);

        public static TypeParameterConstraintClauseSyntax TypeParameterConstraintClause(IdentifierNameSyntax name)
            => TypeParameterConstraintClause(name, default);

        public static TypeParameterConstraintClauseSyntax TypeParameterConstraintClause(string name)
            => TypeParameterConstraintClause(IdentifierName(name));

        public static TypeParameterSyntax TypeParameter(SyntaxList<AttributeListSyntax> attributeLists, SyntaxToken varianceKeyword, SyntaxToken identifier)
            => TypeParameter(attributeLists, varianceKeyword, default, null, identifier);
    }
}

namespace Microsoft.CodeAnalysis.CSharp.Syntax
{
    public partial class TypeParameterSyntax
    {
        public TypeParameterSyntax Update(SyntaxList<AttributeListSyntax> attributeLists, SyntaxToken varianceKeyword, SyntaxToken identifier)
            => Update(attributeLists, varianceKeyword, ConstKeyword, Type, identifier);
    }
}

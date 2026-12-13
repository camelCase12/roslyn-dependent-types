// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.CodeAnalysis.CSharp
{
    /// <summary>Kind of generic parameter declared in C# or imported from metadata.</summary>
    public enum ValueParameterKind : byte
    {
        /// <summary>An ordinary type parameter.</summary>
        None = 0,

        /// <summary>A signed 32-bit integer parameter declared with <c>const int</c>.</summary>
        Integer = 1,

        /// <summary>A shape parameter declared with <c>const int[]</c>.</summary>
        Shape = 2,
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// Shared by libraries and their callers. Changing a representation here also changes
// generic identity in CLR metadata. These types have no instance state.
namespace System.Runtime.CompilerServices.DependentTypes;

/// <summary>A compiler-checked predicate on a generic value, encoded independently of parameter names.</summary>
[AttributeUsage(AttributeTargets.GenericParameter, AllowMultiple = true)]
public sealed class ValueConstraintAttribute(string condition) : Attribute
{
    public string Condition { get; } = condition;
}

public interface IInt32
{
    static abstract int Value { get; }
}

public readonly struct D0 : IInt32 { public static int Value => 0; }
public readonly struct D1 : IInt32 { public static int Value => 1; }
public readonly struct D2 : IInt32 { public static int Value => 2; }
public readonly struct D3 : IInt32 { public static int Value => 3; }
public readonly struct D4 : IInt32 { public static int Value => 4; }
public readonly struct D5 : IInt32 { public static int Value => 5; }
public readonly struct D6 : IInt32 { public static int Value => 6; }
public readonly struct D7 : IInt32 { public static int Value => 7; }
public readonly struct D8 : IInt32 { public static int Value => 8; }
public readonly struct D9 : IInt32 { public static int Value => 9; }

public readonly struct Digit<TPrefix, TLast> : IInt32
    where TPrefix : struct, IInt32
    where TLast : struct, IInt32
{
    public static int Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => checked(TPrefix.Value * 10 + TLast.Value);
    }
}

public readonly struct Negative<T> : IInt32 where T : struct, IInt32
{
    public static int Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => checked(-T.Value);
    }
}

public readonly struct Minimum : IInt32
{
    public static int Value => int.MinValue;
}

public interface IShape
{
    static abstract ReadOnlySpan<int> Value { get; }
    static abstract int Rank { get; }
    static abstract void CopyTo(Span<int> destination);
}

public readonly struct Empty : IShape
{
    public static ReadOnlySpan<int> Value => [];
    public static int Rank => 0;
    public static void CopyTo(Span<int> destination) { }
}

// The last dimension is outermost so inference can match [..Batch, M, N]
// without enumerating a batch or creating any per-tensor shape objects.
public readonly struct Append<TPrefix, TLast> : IShape
    where TPrefix : struct, IShape
    where TLast : struct, IInt32
{
    public static int Rank
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => TPrefix.Rank + 1;
    }
    public static ReadOnlySpan<int> Value => Storage.Dimensions;

    public static void CopyTo(Span<int> destination)
    {
        TPrefix.CopyTo(destination);
        destination[TPrefix.Rank] = TLast.Value;
    }

    // Lazily allocate one array for a *read* of this shape, never for its prefixes.
    private static class Storage
    {
        public static readonly int[] Dimensions = Create();

        private static int[] Create()
        {
            var result = new int[Rank];
            CopyTo(result);
            return result;
        }
    }
}

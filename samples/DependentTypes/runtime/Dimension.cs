using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices.DependentTypes;

namespace DependentTypes;

/// <summary>
/// Code that runs with one statically identified, nonnegative dimension.
/// A client built with the fork implements Invoke&lt;const int N&gt;() where N &gt;= 0.
/// </summary>
public interface IDimensionAction<out TResult>
{
    TResult Invoke<[ValueConstraint("1 v0:0 #0 >=")] N>() where N : struct, IInt32;
}

/// <summary>Brings a runtime size into the scope of a generic operation.</summary>
public static class Dimension
{
    private const string NeedsJit = "The JIT specializes the operation for each distinct dimension.";

    /// <summary>
    /// Dispatch once at the input boundary. The action gets the same CLR generic
    /// identity as a source literal of this size, without reflection or global state.
    /// Prefer a small, recurring set of sizes to bound the number of specializations.
    /// </summary>
    [RequiresDynamicCode(NeedsJit)]
    public static TResult With<TResult>(int size, IDimensionAction<TResult> action)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        ArgumentNullException.ThrowIfNull(action);

        // Separate the leading digit so zero and multi-digit sizes are canonical.
        int place = 1;
        while (size / place >= 10)
            place *= 10;

        return (size / place) switch
        {
            0 => action.Invoke<D0>(),
            1 => Append<D1, TResult>(size, place / 10, action),
            2 => Append<D2, TResult>(size, place / 10, action),
            3 => Append<D3, TResult>(size, place / 10, action),
            4 => Append<D4, TResult>(size, place / 10, action),
            5 => Append<D5, TResult>(size, place / 10, action),
            6 => Append<D6, TResult>(size, place / 10, action),
            7 => Append<D7, TResult>(size, place / 10, action),
            8 => Append<D8, TResult>(size, place / 10, action),
            _ => Append<D9, TResult>(size, place / 10, action)
        };
    }

    [RequiresDynamicCode(NeedsJit)]
    private static TResult Append<TPrefix, TResult>(int size, int place, IDimensionAction<TResult> action)
        where TPrefix : struct, IInt32
    {
        if (place == 0)
            return action.Invoke<TPrefix>();

        return (size / place % 10) switch
        {
            0 => Append<Digit<TPrefix, D0>, TResult>(size, place / 10, action),
            1 => Append<Digit<TPrefix, D1>, TResult>(size, place / 10, action),
            2 => Append<Digit<TPrefix, D2>, TResult>(size, place / 10, action),
            3 => Append<Digit<TPrefix, D3>, TResult>(size, place / 10, action),
            4 => Append<Digit<TPrefix, D4>, TResult>(size, place / 10, action),
            5 => Append<Digit<TPrefix, D5>, TResult>(size, place / 10, action),
            6 => Append<Digit<TPrefix, D6>, TResult>(size, place / 10, action),
            7 => Append<Digit<TPrefix, D7>, TResult>(size, place / 10, action),
            8 => Append<Digit<TPrefix, D8>, TResult>(size, place / 10, action),
            _ => Append<Digit<TPrefix, D9>, TResult>(size, place / 10, action)
        };
    }
}

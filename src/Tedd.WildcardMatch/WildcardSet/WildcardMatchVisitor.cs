#if NET10_0_OR_GREATER
using System;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace Tedd;

/// <summary>
/// Zero-allocation callback visitor for <see cref="WildcardSet.MatchAll{TVisitor}(ReadOnlySpan{byte}, ref TVisitor)"/>.
/// Implementations may be <see langword="struct"/> or <see langword="ref struct"/> types; CoreCLR specializes
/// and devirtualizes each visitor type at Tier 1 with zero boxing or heap allocation.
/// </summary>
public interface IWildcardMatchVisitor
{
    /// <summary>
    /// Invoked for each matching pattern ID. Return <see langword="true"/> to continue matching,
    /// or <see langword="false"/> to stop early (e.g., top-K matching).
    /// </summary>
    bool Visit(int patternId);
}

/// <summary>
/// Zero-allocation callback visitor for <see cref="WildcardSet{TValue}.MatchAll{TVisitor}(ReadOnlySpan{byte}, ref TVisitor)"/>.
/// Implementations may be <see langword="struct"/> or <see langword="ref struct"/> types.
/// </summary>
public interface IWildcardMatchVisitor<TValue>
{
    /// <summary>
    /// Invoked for each matching pattern ID and its associated value. Return <see langword="true"/>
    /// to continue matching, or <see langword="false"/> to stop early.
    /// </summary>
    bool Visit(int patternId, TValue value);
}

/// <summary>
/// Zero-allocation stack-only enumerator returned by <see cref="WildcardSet.EnumerateMatches(ReadOnlySpan{byte})"/>
/// and <see cref="WildcardSet.EnumerateMatches(ReadOnlySpan{char})"/>.
/// Stores up to 16 matches inline on the stack (0 B heap allocation) and spills to <see cref="ArrayPool{T}.Shared"/>
/// when more than 16 patterns match, automatically returning the rented buffer when <see cref="Dispose"/> is called
/// by <see langword="foreach"/>.
/// </summary>
public ref struct WildcardMatchEnumerator : IWildcardMatchVisitor
{
    private const int InlineCapacity = 16;

    [InlineArray(InlineCapacity)]
    private struct InlineBuffer
    {
        private int _element0;
    }

    private InlineBuffer _inline;
    private int[]? _rented;
    private int _count;
    private int _index;

    /// <summary>Total number of matching pattern IDs collected for this input.</summary>
    public readonly int Count => _count;

    /// <summary>Current matching pattern ID.</summary>
    public readonly int Current
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _rented != null ? _rented[_index] : _inline[_index];
    }

    /// <summary>Returns this enumerator for <see langword="foreach"/> consumption.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly WildcardMatchEnumerator GetEnumerator() => this;

    /// <summary>Advances to the next matching pattern ID.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MoveNext()
    {
        int next = _index + 1;
        if ((uint)next < (uint)_count)
        {
            _index = next;
            return true;
        }
        return false;
    }

    /// <summary>Returns any pooled overflow buffer to <see cref="ArrayPool{T}.Shared"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dispose()
    {
        int[]? rented = _rented;
        if (rented != null)
        {
            _rented = null;
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void InitializeEmpty()
    {
        _rented = null;
        _count = 0;
        _index = -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    bool IWildcardMatchVisitor.Visit(int patternId)
    {
        int c = _count;
        if (_rented == null)
        {
            if ((uint)c < InlineCapacity)
            {
                _inline[c] = patternId;
                _count = c + 1;
                return true;
            }
            PromoteToPooled(patternId);
            return true;
        }

        if ((uint)c >= (uint)_rented.Length)
            GrowPooled(c);
        _rented[c] = patternId;
        _count = c + 1;
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PromoteToPooled(int nextId)
    {
        int[] arr = ArrayPool<int>.Shared.Rent(InlineCapacity * 2);
        for (int i = 0; i < InlineCapacity; i++)
            arr[i] = _inline[i];
        arr[InlineCapacity] = nextId;
        _rented = arr;
        _count = InlineCapacity + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowPooled(int currentCount)
    {
        int[] old = _rented!;
        int[] next = ArrayPool<int>.Shared.Rent(old.Length * 2);
        Array.Copy(old, 0, next, 0, currentCount);
        ArrayPool<int>.Shared.Return(old);
        _rented = next;
    }
}

internal ref struct ValueMatchVisitorAdapter<TValue, TVisitor> : IWildcardMatchVisitor
    where TVisitor : struct, IWildcardMatchVisitor<TValue>, allows ref struct
{
    private readonly TValue[] _values;
    internal TVisitor Inner;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ValueMatchVisitorAdapter(TValue[] values, TVisitor inner)
    {
        _values = values;
        Inner = inner;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Visit(int patternId) => Inner.Visit(patternId, _values[patternId]);
}
#endif

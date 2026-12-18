using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace Tedd;

/// <summary>
/// Immutable, thread-safe, batch-compiled multi-pattern wildcard matcher backed by a zero-GC
/// chunked byte[] arena, SwissTable exact index, compressed ART forward/reversed radix trees,
/// and statistical rarest-anchor prefiltering.
/// </summary>
public sealed unsafe class WildcardSet
{
    private readonly int _count;
    private readonly WildcardOptions _options;
    private readonly bool _singleline;
    private readonly bool _asciiIgnoreCase;
    private readonly bool _anyContainsLf;
    private readonly SlabArena? _arena;
    private readonly ExactHashIndex? _exact;
    private readonly RadixIndex? _suffix;
    private readonly RadixIndex? _prefix;
    private readonly GeneralPatternIndex? _general;
    private readonly delegate* managed<WildcardSet, ReadOnlySpan<byte>, out int, bool> _tryMatchCore;
    private readonly delegate* managed<WildcardSet, ReadOnlySpan<byte>, ref SpanMatchCollector, void> _matchAllCore;

    internal WildcardSet(
        int count,
        WildcardOptions options,
        bool singleline,
        bool asciiIgnoreCase,
        bool anyContainsLf,
        SlabArena? arena,
        ExactHashIndex? exact,
        RadixIndex? suffix,
        RadixIndex? prefix,
        GeneralPatternIndex? general)
    {
        _count = count;
        _options = options;
        _singleline = singleline;
        _asciiIgnoreCase = asciiIgnoreCase;
        _anyContainsLf = anyContainsLf;
        _arena = arena;
        _exact = exact;
        _suffix = suffix;
        _prefix = prefix;
        _general = general;

        if (count == 0)
        {
            _tryMatchCore = null;
            _matchAllCore = null;
        }
        else if (!asciiIgnoreCase)
        {
            if (!singleline)
            {
                _tryMatchCore = &TryMatchCore<OrdinalCasePolicy, DefaultLinePolicy>;
                _matchAllCore = &MatchAllCore<OrdinalCasePolicy, DefaultLinePolicy>;
            }
            else
            {
                _tryMatchCore = &TryMatchCore<OrdinalCasePolicy, SingleLinePolicy>;
                _matchAllCore = &MatchAllCore<OrdinalCasePolicy, SingleLinePolicy>;
            }
        }
        else
        {
            if (!singleline)
            {
                _tryMatchCore = &TryMatchCore<AsciiIgnoreCasePolicy, DefaultLinePolicy>;
                _matchAllCore = &MatchAllCore<AsciiIgnoreCasePolicy, DefaultLinePolicy>;
            }
            else
            {
                _tryMatchCore = &TryMatchCore<AsciiIgnoreCasePolicy, SingleLinePolicy>;
                _matchAllCore = &MatchAllCore<AsciiIgnoreCasePolicy, SingleLinePolicy>;
            }
        }
    }

    internal static WildcardSet CreateEmpty(WildcardOptions options) =>
        new WildcardSet(0, options, (options & WildcardOptions.Singleline) != 0, false, false, null, null, null, null, null);

    /// <summary>Total number of compiled patterns in this set.</summary>
    public int Count => _count;

    /// <summary>Options used to compile this set.</summary>
    public WildcardOptions Options => _options;

    /// <summary>Compiles an array of pattern strings into an immutable <see cref="WildcardSet"/>.</summary>
    public static WildcardSet Create(string[] patterns, WildcardOptions options = WildcardOptions.None)
    {
        ThrowIfNull(patterns, nameof(patterns));
        return Create(patterns.AsSpan(), options);
    }

    /// <summary>Compiles a sequence of pattern strings into an immutable <see cref="WildcardSet"/>.</summary>
    public static WildcardSet Create(IEnumerable<string> patterns, WildcardOptions options = WildcardOptions.None)
    {
        var builder = new WildcardSetBuilder(options);
        builder.AddRange(patterns);
        return builder.Compile();
    }

    /// <summary>Compiles a span of pattern strings into an immutable <see cref="WildcardSet"/>.</summary>
    public static WildcardSet Create(ReadOnlySpan<string> patterns, WildcardOptions options = WildcardOptions.None)
    {
        return WildcardSetBuilder.CompileStrings(patterns, options);
    }

    /// <summary>
    /// Compiles a delimited UTF-8 buffer (e.g., '\n' or '\0' terminated patterns) directly
    /// into an immutable <see cref="WildcardSet"/> without allocating per-pattern strings.
    /// </summary>
    public static WildcardSet CreateDelimited(ReadOnlySpan<byte> utf8Patterns, byte delimiter = (byte)'\n', WildcardOptions options = WildcardOptions.None)
    {
        return WildcardSetBuilder.CompileDelimited(utf8Patterns, delimiter, options);
    }

    /// <summary>Compiles a sequence of pattern/value pairs into an immutable <see cref="WildcardSet{TValue}"/>.</summary>
    public static WildcardSet<TValue> Create<TValue>(IEnumerable<KeyValuePair<string, TValue>> entries, WildcardOptions options = WildcardOptions.None)
    {
        ThrowIfNull(entries, nameof(entries));
        var builder = new WildcardSetBuilder<TValue>(options);
        foreach (KeyValuePair<string, TValue> entry in entries)
            builder.Add(entry.Key, entry.Value);
        return builder.Compile();
    }

    /// <summary>Returns true if any pattern in the set matches <paramref name="input"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(string input)
    {
        ThrowIfNull(input, nameof(input));
        return TryMatch(input.AsSpan(), out _);
    }

    /// <summary>Returns true if any pattern in the set matches <paramref name="input"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<char> input) => TryMatch(input, out _);

    /// <summary>Returns true if any pattern in the set matches the UTF-8 <paramref name="utf8Input"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<byte> utf8Input) => TryMatch(utf8Input, out _);

    /// <summary>
    /// Returns true if any pattern matches <paramref name="input"/> and outputs the matched
    /// pattern ID (0..Count-1). Order is unspecified for fastest early exit.
    /// </summary>
    public bool TryMatch(string input, out int patternId)
    {
        ThrowIfNull(input, nameof(input));
        return TryMatch(input.AsSpan(), out patternId);
    }

    /// <summary>
    /// Returns true if any pattern matches <paramref name="input"/> and outputs the matched
    /// pattern ID (0..Count-1). Order is unspecified for fastest early exit.
    /// </summary>
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    public bool TryMatch(ReadOnlySpan<char> input, out int patternId)
    {
        if (_count == 0)
        {
            patternId = -1;
            return false;
        }
        if (input.IsEmpty)
            return TryMatch(ReadOnlySpan<byte>.Empty, out patternId);

#if NET10_0_OR_GREATER
        if (input.Length <= 256)
        {
            Span<byte> asciiBuf = stackalloc byte[256];
            if (Ascii.FromUtf16(input, asciiBuf, out int written) == OperationStatus.Done)
                return TryMatch(asciiBuf.Slice(0, written), out patternId);
        }
#endif

        return TryMatchUtf16Fallback(input, out patternId);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchUtf16Fallback(ReadOnlySpan<char> input, out int patternId)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(input.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512
            ? stackalloc byte[maxBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan(0, maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(input, buf);
            return TryMatch(buf.Slice(0, written), out patternId);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Returns true if any pattern matches the UTF-8 <paramref name="utf8Input"/> and outputs
    /// the matched pattern ID (0..Count-1). Order is unspecified for fastest early exit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryMatch(ReadOnlySpan<byte> utf8Input, out int patternId)
    {
        if (_count == 0)
        {
            patternId = -1;
            return false;
        }

        if (!_singleline && !_anyContainsLf)
        {
            if (_asciiIgnoreCase)
            {
                if (utf8Input.Length <= 256)
                    return TryMatchAsciiIgnoreCaseFast(utf8Input, out patternId);
            }
            else
            {
                return TryMatchOrdinalFast(utf8Input, out patternId);
            }
        }

        return TryMatchSlow(utf8Input, out patternId);
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchAsciiIgnoreCaseFast(ReadOnlySpan<byte> utf8Input, out int patternId)
    {
        Span<byte> foldedBuf = stackalloc byte[256];
        if (utf8Input.Length > 0)
            GeneralPatternIndex.FoldAsciiToBuffer(utf8Input, foldedBuf);
        ReadOnlySpan<byte> folded = foldedBuf.Slice(0, utf8Input.Length);
        ReadOnlySpan<byte> window = folded.Length > 0 && folded[folded.Length - 1] == (byte)'\n'
            ? folded.Slice(0, folded.Length - 1)
            : folded;

        SlabArena arena = _arena!;
        if (_exact != null && _exact.TryMatch<OrdinalCasePolicy>(arena, window, out patternId))
            return true;
        if (_suffix != null && _suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_prefix != null && _prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_general != null)
            return _general.TryMatchPreFolded(arena, utf8Input, folded, out patternId);

        patternId = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchOrdinalFast(ReadOnlySpan<byte> utf8Input, out int patternId)
    {
        ReadOnlySpan<byte> window = utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
            ? utf8Input.Slice(0, utf8Input.Length - 1)
            : utf8Input;

        SlabArena arena = _arena!;
        if (_exact != null && _exact.TryMatch<OrdinalCasePolicy>(arena, window, out patternId))
            return true;
        if (_suffix != null && _suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_prefix != null && _prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_general != null)
            return _general.TryMatch<OrdinalCasePolicy>(arena, utf8Input, out patternId);

        patternId = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchSlow(ReadOnlySpan<byte> utf8Input, out int patternId)
    {
        if (!_singleline && !_anyContainsLf)
        {
            ReadOnlySpan<byte> window = utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
                ? utf8Input.Slice(0, utf8Input.Length - 1)
                : utf8Input;
            if (_tryMatchCore(this, window, out patternId))
                return true;
        }
        else
        {
            if (_tryMatchCore(this, utf8Input, out patternId))
                return true;
            if (utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
                && _tryMatchCore(this, utf8Input.Slice(0, utf8Input.Length - 1), out patternId))
                return true;
        }

        if (_general != null)
            return TryMatchGeneral(utf8Input, out patternId);

        patternId = -1;
        return false;
    }

    /// <summary>
    /// Finds all matching pattern IDs for <paramref name="input"/> and writes up to
    /// <paramref name="destination"/>.Length IDs without allocating.
    /// Returns the total number of matches found (which may exceed <paramref name="destination"/>.Length).
    /// </summary>
    public int MatchAll(ReadOnlySpan<char> input, Span<int> destination)
    {
        if (_count == 0) return 0;
        if (input.IsEmpty)
            return MatchAll(ReadOnlySpan<byte>.Empty, destination);

        int maxBytes = Encoding.UTF8.GetMaxByteCount(input.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512
            ? stackalloc byte[maxBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan(0, maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(input, buf);
            return MatchAll(buf.Slice(0, written), destination);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Finds all matching pattern IDs for UTF-8 <paramref name="utf8Input"/> and writes up to
    /// <paramref name="destination"/>.Length IDs without allocating.
    /// Returns the total number of matches found.
    /// </summary>
    public int MatchAll(ReadOnlySpan<byte> utf8Input, Span<int> destination)
    {
        if (_count == 0) return 0;

        if (!_singleline && !_anyContainsLf)
        {
            ReadOnlySpan<byte> window = utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
                ? utf8Input.Slice(0, utf8Input.Length - 1)
                : utf8Input;
            var collector = new SpanMatchCollector(destination);
            _matchAllCore(this, window, ref collector);
            if (_general != null)
                MatchAllGeneral(utf8Input, ref collector);
            return collector.Count;
        }

        if (utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n')
        {
            // Both full input and input[..^1] can match in Exact/Radix; deduplicate IDs across windows.
            var seen = new HashSet<int>();
            var temp = new List<int>();
            CollectWindow(utf8Input, seen, temp);
            CollectWindow(utf8Input.Slice(0, utf8Input.Length - 1), seen, temp);
            if (_general != null)
                CollectGeneral(utf8Input, seen, temp);
            int toCopy = Math.Min(temp.Count, destination.Length);
            for (int i = 0; i < toCopy; i++)
                destination[i] = temp[i];
            return temp.Count;
        }

        var singleCollector = new SpanMatchCollector(destination);
        _matchAllCore(this, utf8Input, ref singleCollector);
        if (_general != null)
            MatchAllGeneral(utf8Input, ref singleCollector);
        return singleCollector.Count;
    }

    /// <summary>Returns all matching pattern IDs for <paramref name="input"/>.</summary>
    public IEnumerable<int> EnumerateMatches(string input)
    {
        ThrowIfNull(input, nameof(input));
        if (_count == 0) return Array.Empty<int>();

        int[] buf = new int[Math.Min(_count, 64)];
        int total = MatchAll(input.AsSpan(), buf);
        if (total == 0) return Array.Empty<int>();
        if (total <= buf.Length)
        {
            var result = new int[total];
            Array.Copy(buf, result, total);
            return result;
        }

        var full = new int[total];
        MatchAll(input.AsSpan(), full);
        return full;
    }

    private void CollectWindow(ReadOnlySpan<byte> window, HashSet<int> seen, List<int> output)
    {
        int[] rented = ArrayPool<int>.Shared.Rent(Math.Min(Math.Max(_count, 16), 256));
        try
        {
            var collector = new SpanMatchCollector(rented);
            _matchAllCore(this, window, ref collector);
            int total = collector.Count;
            if (total > rented.Length)
            {
                ArrayPool<int>.Shared.Return(rented);
                rented = ArrayPool<int>.Shared.Rent(total);
                collector = new SpanMatchCollector(rented);
                _matchAllCore(this, window, ref collector);
            }
            for (int i = 0; i < total; i++)
            {
                int id = rented[i];
                if (seen.Add(id)) output.Add(id);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryMatchGeneral(ReadOnlySpan<byte> utf8Input, out int patternId) =>
        _asciiIgnoreCase
            ? _general!.TryMatch<AsciiIgnoreCasePolicy>(_arena!, utf8Input, out patternId)
            : _general!.TryMatch<OrdinalCasePolicy>(_arena!, utf8Input, out patternId);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MatchAllGeneral(ReadOnlySpan<byte> utf8Input, ref SpanMatchCollector collector)
    {
        if (_asciiIgnoreCase)
            _general!.MatchAll<AsciiIgnoreCasePolicy>(_arena!, utf8Input, ref collector);
        else
            _general!.MatchAll<OrdinalCasePolicy>(_arena!, utf8Input, ref collector);
    }

    private void CollectGeneral(ReadOnlySpan<byte> utf8Input, HashSet<int> seen, List<int> output)
    {
        int[] rented = ArrayPool<int>.Shared.Rent(Math.Min(Math.Max(_count, 16), 256));
        try
        {
            var collector = new SpanMatchCollector(rented);
            MatchAllGeneral(utf8Input, ref collector);
            int total = collector.Count;
            if (total > rented.Length)
            {
                ArrayPool<int>.Shared.Return(rented);
                rented = ArrayPool<int>.Shared.Rent(total);
                collector = new SpanMatchCollector(rented);
                MatchAllGeneral(utf8Input, ref collector);
            }
            for (int i = 0; i < total; i++)
            {
                int id = rented[i];
                if (seen.Add(id)) output.Add(id);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static bool TryMatchCore<TCase, TLine>(WildcardSet set, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        SlabArena arena = set._arena!;
        if (set._exact != null && set._exact.TryMatch<TCase>(arena, input, out patternId))
            return true;
        if (set._suffix != null && set._suffix.TryMatch<ReverseDirection, TCase, TLine>(arena, input, out patternId))
            return true;
        if (set._prefix != null && set._prefix.TryMatch<ForwardDirection, TCase, TLine>(arena, input, out patternId))
            return true;
        patternId = -1;
        return false;
    }

    private static void MatchAllCore<TCase, TLine>(WildcardSet set, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        SlabArena arena = set._arena!;
        if (set._exact != null)
            set._exact.MatchAll<TCase>(arena, input, ref collector);
        if (set._suffix != null)
            set._suffix.MatchAll<ReverseDirection, TCase, TLine>(arena, input, ref collector);
        if (set._prefix != null)
            set._prefix.MatchAll<ForwardDirection, TCase, TLine>(arena, input, ref collector);
    }
    internal static void ThrowIfNull(object? value, string paramName)
    {
#if NET10_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(value, paramName);
#else
        if (value is null) throw new ArgumentNullException(paramName);
#endif
    }
}

/// <summary>
/// Immutable multi-pattern wildcard set associating a <typeparamref name="TValue"/> payload
/// with each pattern, backed directly by <see cref="WildcardSet"/>.
/// </summary>
public sealed class WildcardSet<TValue>
{
    private readonly WildcardSet _inner;
    private readonly TValue[] _values;

    internal WildcardSet(WildcardSet inner, TValue[] values)
    {
        _inner = inner;
        _values = values;
    }

    /// <summary>Total number of compiled entries in this set.</summary>
    public int Count => _inner.Count;

    /// <summary>Options used to compile this set.</summary>
    public WildcardOptions Options => _inner.Options;

    /// <summary>Returns true if any pattern in the set matches <paramref name="input"/>.</summary>
    public bool IsMatch(string input) => _inner.IsMatch(input);

    /// <summary>Returns true if any pattern in the set matches <paramref name="input"/>.</summary>
    public bool IsMatch(ReadOnlySpan<char> input) => _inner.IsMatch(input);

    /// <summary>Returns true if any pattern in the set matches the UTF-8 <paramref name="utf8Input"/>.</summary>
    public bool IsMatch(ReadOnlySpan<byte> utf8Input) => _inner.IsMatch(utf8Input);

    /// <summary>Returns true if any pattern matches <paramref name="input"/> and outputs its associated value.</summary>
    public bool TryMatch(string input, [MaybeNullWhen(false)] out TValue value)
    {
        if (_inner.TryMatch(input, out int id))
        {
            value = _values[id];
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Returns true if any pattern matches <paramref name="input"/> and outputs its associated value.</summary>
    public bool TryMatch(ReadOnlySpan<char> input, [MaybeNullWhen(false)] out TValue value)
    {
        if (_inner.TryMatch(input, out int id))
        {
            value = _values[id];
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>Returns true if any pattern matches UTF-8 <paramref name="utf8Input"/> and outputs its associated value.</summary>
    public bool TryMatch(ReadOnlySpan<byte> utf8Input, [MaybeNullWhen(false)] out TValue value)
    {
        if (_inner.TryMatch(utf8Input, out int id))
        {
            value = _values[id];
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>
    /// Finds all matching entries for <paramref name="input"/> and writes up to
    /// <paramref name="destination"/>.Length values. Returns the total number of matches found.
    /// </summary>
    public int MatchAll(ReadOnlySpan<char> input, Span<TValue> destination)
    {
        if (destination.IsEmpty)
            return _inner.MatchAll(input, Span<int>.Empty);

        int[]? rented = null;
        Span<int> ids = destination.Length <= 64
            ? stackalloc int[destination.Length]
            : (rented = ArrayPool<int>.Shared.Rent(destination.Length)).AsSpan(0, destination.Length);
        try
        {
            int total = _inner.MatchAll(input, ids);
            int copied = Math.Min(total, destination.Length);
            for (int i = 0; i < copied; i++)
                destination[i] = _values[ids[i]];
            return total;
        }
        finally
        {
            if (rented != null) ArrayPool<int>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Finds all matching entries for UTF-8 <paramref name="utf8Input"/> and writes up to
    /// <paramref name="destination"/>.Length values. Returns the total number of matches found.
    /// </summary>
    public int MatchAll(ReadOnlySpan<byte> utf8Input, Span<TValue> destination)
    {
        if (destination.IsEmpty)
            return _inner.MatchAll(utf8Input, Span<int>.Empty);

        int[]? rented = null;
        Span<int> ids = destination.Length <= 64
            ? stackalloc int[destination.Length]
            : (rented = ArrayPool<int>.Shared.Rent(destination.Length)).AsSpan(0, destination.Length);
        try
        {
            int total = _inner.MatchAll(utf8Input, ids);
            int copied = Math.Min(total, destination.Length);
            for (int i = 0; i < copied; i++)
                destination[i] = _values[ids[i]];
            return total;
        }
        finally
        {
            if (rented != null) ArrayPool<int>.Shared.Return(rented);
        }
    }
}

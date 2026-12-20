using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics.X86;
#endif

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
    private readonly bool _exactOnly;
    private readonly bool _pureExactOnly;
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
        _exactOnly = exact != null && suffix == null && prefix == null && general == null;
        _pureExactOnly = _exactOnly && !exact!.HasDelimSuffix;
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
        return IsMatch(input.AsSpan());
    }

    /// <summary>Returns true if any pattern in the set matches <paramref name="input"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<char> input)
    {
#if NET10_0_OR_GREATER
        if (_exactOnly && !_singleline && !_anyContainsLf && _asciiIgnoreCase)
        {
            ReadOnlySpan<char> window = input.Length > 0 && input[input.Length - 1] == '\n'
                ? input.Slice(0, input.Length - 1)
                : input;
            int pid = _pureExactOnly
                ? _exact!.MatchExactUtf16AsciiIgnoreCase(_arena!, window, isSuffix: false)
                : _exact!.MatchUtf16AsciiIgnoreCase(_arena!, window);
            if (pid != -2) return pid >= 0;
            return TryMatchUtf16Fallback(input, out _);
        }
#endif
        return TryMatch(input, out _);
    }

    /// <summary>Returns true if any pattern in the set matches the UTF-8 <paramref name="utf8Input"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<byte> utf8Input)
    {
        if (_exactOnly && !_singleline && !_anyContainsLf)
        {
            ReadOnlySpan<byte> window = utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
                ? utf8Input.Slice(0, utf8Input.Length - 1)
                : utf8Input;
            if (_pureExactOnly)
            {
                return (_asciiIgnoreCase
                    ? _exact!.MatchExactOnly<AsciiIgnoreCasePolicy>(_arena!, window)
                    : _exact!.MatchExactOnly<OrdinalCasePolicy>(_arena!, window)) >= 0;
            }
            return (_asciiIgnoreCase
                ? _exact!.Match<AsciiIgnoreCasePolicy, DefaultLinePolicy>(_arena!, window)
                : _exact!.Match<OrdinalCasePolicy, DefaultLinePolicy>(_arena!, window)) >= 0;
        }
        return TryMatch(utf8Input, out _);
    }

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
        if (_exactOnly && !_singleline && !_anyContainsLf && _asciiIgnoreCase)
        {
            ReadOnlySpan<char> window = input[input.Length - 1] == '\n'
                ? input.Slice(0, input.Length - 1)
                : input;
            int pid = _pureExactOnly
                ? _exact!.MatchExactUtf16AsciiIgnoreCase(_arena!, window, isSuffix: false)
                : _exact!.MatchUtf16AsciiIgnoreCase(_arena!, window);
            if (pid != -2)
            {
                patternId = pid;
                return pid >= 0;
            }
            return TryMatchUtf16Fallback(input, out patternId);
        }

        if (input.Length <= 256)
        {
            Span<byte> buf = stackalloc byte[256];
            if (_asciiIgnoreCase && !_singleline && !_anyContainsLf)
            {
                if (GeneralPatternIndex.TryUtf16ToFoldedAscii(input, buf))
                    return TryMatchPreFoldedAscii(buf.Slice(0, input.Length), out patternId);
            }
            else if (Ascii.FromUtf16(input, buf, out int written) == OperationStatus.Done)
            {
                return TryMatch(buf.Slice(0, written), out patternId);
            }
        }
#endif

        return TryMatchUtf16Fallback(input, out patternId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryMatchPreFoldedAscii(ReadOnlySpan<byte> folded, out int patternId)
    {
        ReadOnlySpan<byte> window = folded.Length > 0 && folded[folded.Length - 1] == (byte)'\n'
            ? folded.Slice(0, folded.Length - 1)
            : folded;

        SlabArena arena = _arena!;
        if (_exact != null && _exact.TryMatch<OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_suffix != null && _suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_prefix != null && _prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
            return true;
        if (_general != null)
            return _general.TryMatchPreFolded(arena, folded, folded, out patternId);

        patternId = -1;
        return false;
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
        if (_exactOnly && !_singleline && !_anyContainsLf)
        {
            ReadOnlySpan<byte> window = utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
                ? utf8Input.Slice(0, utf8Input.Length - 1)
                : utf8Input;
            if (_pureExactOnly)
            {
                return _asciiIgnoreCase
                    ? _exact!.TryMatchExact<AsciiIgnoreCasePolicy>(_arena!, window, out patternId)
                    : _exact!.TryMatchExact<OrdinalCasePolicy>(_arena!, window, out patternId);
            }
            return _asciiIgnoreCase
                ? _exact!.TryMatch<AsciiIgnoreCasePolicy, DefaultLinePolicy>(_arena!, window, out patternId)
                : _exact!.TryMatch<OrdinalCasePolicy, DefaultLinePolicy>(_arena!, window, out patternId);
        }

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

    /// <summary>
    /// Matches a batch of strings against this set, writing the matched pattern ID (or -1 if no match)
    /// into <paramref name="patternIds"/> for each input and returning the total number of matches.
    /// Amortizes per-call setup, uses single-pass UTF-16 ASCII folding, and prefetches hash slots across inputs.
    /// </summary>
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    public int TryMatchBatch(ReadOnlySpan<string> inputs, Span<int> patternIds)
    {
        int n = inputs.Length;
        if (patternIds.Length < n)
            throw new ArgumentException("Destination span is shorter than the input span.", nameof(patternIds));
        if (n == 0)
            return 0;
        if (_count == 0)
        {
            for (int i = 0; i < n; i++)
            {
                ThrowIfNull(inputs[i], nameof(inputs));
                patternIds[i] = -1;
            }
            return 0;
        }

        if (_singleline || _anyContainsLf || !_asciiIgnoreCase)
        {
            int hits = 0;
            for (int i = 0; i < n; i++)
            {
                string s = inputs[i];
                ThrowIfNull(s, nameof(inputs));
                if (TryMatch(s.AsSpan(), out int pid))
                {
                    patternIds[i] = pid;
                    hits++;
                }
                else
                {
                    patternIds[i] = -1;
                }
            }
            return hits;
        }

#if NET10_0_OR_GREATER
        if (_exactOnly)
            return _pureExactOnly
                ? TryMatchBatchPureExactUtf16AsciiIgnoreCase(inputs, patternIds)
                : TryMatchBatchExactUtf16AsciiIgnoreCase(inputs, patternIds);
#endif
        return TryMatchBatchUtf16AsciiIgnoreCase(inputs, patternIds);
    }

    /// <summary>
    /// Matches a batch of UTF-8 byte arrays against this set, writing the matched pattern ID (or -1 if no match)
    /// into <paramref name="patternIds"/> for each input and returning the total number of matches.
    /// </summary>
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    public int TryMatchBatch(ReadOnlySpan<byte[]> utf8Inputs, Span<int> patternIds)
    {
        int n = utf8Inputs.Length;
        if (patternIds.Length < n)
            throw new ArgumentException("Destination span is shorter than the input span.", nameof(patternIds));
        if (n == 0)
            return 0;
        if (_count == 0)
        {
            for (int i = 0; i < n; i++)
            {
                ThrowIfNull(utf8Inputs[i], nameof(utf8Inputs));
                patternIds[i] = -1;
            }
            return 0;
        }

        if (_singleline || _anyContainsLf)
        {
            int hits = 0;
            for (int i = 0; i < n; i++)
            {
                byte[] b = utf8Inputs[i];
                ThrowIfNull(b, nameof(utf8Inputs));
                if (TryMatch(b.AsSpan(), out int pid))
                {
                    patternIds[i] = pid;
                    hits++;
                }
                else
                {
                    patternIds[i] = -1;
                }
            }
            return hits;
        }

        if (_asciiIgnoreCase)
        {
            if (_exactOnly)
                return _pureExactOnly
                    ? TryMatchBatchPureExactUtf8ArrayAsciiIgnoreCase(utf8Inputs, patternIds)
                    : TryMatchBatchExactUtf8ArrayAsciiIgnoreCase(utf8Inputs, patternIds);
            return TryMatchBatchUtf8ArrayAsciiIgnoreCase(utf8Inputs, patternIds);
        }

        return TryMatchBatchUtf8ArrayOrdinal(utf8Inputs, patternIds);
    }

    /// <summary>
    /// Matches a batch of UTF-8 memory slices against this set, writing the matched pattern ID (or -1 if no match)
    /// into <paramref name="patternIds"/> for each input and returning the total number of matches.
    /// </summary>
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    public int TryMatchBatch(ReadOnlySpan<ReadOnlyMemory<byte>> utf8Inputs, Span<int> patternIds)
    {
        int n = utf8Inputs.Length;
        if (patternIds.Length < n)
            throw new ArgumentException("Destination span is shorter than the input span.", nameof(patternIds));
        if (n == 0)
            return 0;
        if (_count == 0)
        {
            patternIds.Slice(0, n).Fill(-1);
            return 0;
        }

        if (_singleline || _anyContainsLf)
        {
            int hits = 0;
            for (int i = 0; i < n; i++)
            {
                if (TryMatch(utf8Inputs[i].Span, out int pid))
                {
                    patternIds[i] = pid;
                    hits++;
                }
                else
                {
                    patternIds[i] = -1;
                }
            }
            return hits;
        }

        if (_asciiIgnoreCase)
        {
            if (_exactOnly)
                return TryMatchBatchExactUtf8MemoryAsciiIgnoreCase(utf8Inputs, patternIds);
            return TryMatchBatchUtf8MemoryAsciiIgnoreCase(utf8Inputs, patternIds);
        }

        return TryMatchBatchUtf8MemoryOrdinal(utf8Inputs, patternIds);
    }

    /// <summary>
    /// Matches a batch of strings in parallel across CPU cores using cache-line-aligned query partitions.
    /// </summary>
    public int TryMatchBatchParallel(string[] inputs, int[] patternIds, int maxDegreeOfParallelism = -1)
    {
        ThrowIfNull(inputs, nameof(inputs));
        ThrowIfNull(patternIds, nameof(patternIds));
        int n = inputs.Length;
        if (patternIds.Length < n)
            throw new ArgumentException("Destination array is shorter than the input array.", nameof(patternIds));
        if (n == 0)
            return 0;

        int dop = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        if (dop <= 1 || n < 256 || _count == 0)
            return TryMatchBatch(inputs.AsSpan(), patternIds.AsSpan());

        // Align chunk size to 16 ints (64-byte cache line) to prevent false sharing on patternIds[].
        int chunk = ((n + dop - 1) / dop + 15) & ~15;
        int chunks = (n + chunk - 1) / chunk;
        int totalMatches = 0;

        try
        {
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = dop }, c =>
            {
                int start = c * chunk;
                int len = Math.Min(chunk, n - start);
                int local = TryMatchBatch(inputs.AsSpan(start, len), patternIds.AsSpan(start, len));
                if (local != 0)
                    Interlocked.Add(ref totalMatches, local);
            });
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
        }

        return totalMatches;
    }

    /// <summary>
    /// Matches a batch of UTF-8 byte arrays in parallel across CPU cores using cache-line-aligned query partitions.
    /// </summary>
    [CLSCompliant(false)]
    public int TryMatchBatchParallel(byte[][] utf8Inputs, int[] patternIds, int maxDegreeOfParallelism = -1)
    {
        ThrowIfNull(utf8Inputs, nameof(utf8Inputs));
        ThrowIfNull(patternIds, nameof(patternIds));
        int n = utf8Inputs.Length;
        if (patternIds.Length < n)
            throw new ArgumentException("Destination array is shorter than the input array.", nameof(patternIds));
        if (n == 0)
            return 0;

        int dop = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        if (dop <= 1 || n < 256 || _count == 0)
            return TryMatchBatch(utf8Inputs.AsSpan(), patternIds.AsSpan());

        int chunk = ((n + dop - 1) / dop + 15) & ~15;
        int chunks = (n + chunk - 1) / chunk;
        int totalMatches = 0;

        try
        {
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = dop }, c =>
            {
                int start = c * chunk;
                int len = Math.Min(chunk, n - start);
                int local = TryMatchBatch(utf8Inputs.AsSpan(start, len), patternIds.AsSpan(start, len));
                if (local != 0)
                    Interlocked.Add(ref totalMatches, local);
            });
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
        }

        return totalMatches;
    }

    /// <summary>
    /// Matches a batch of UTF-8 memory slices in parallel across CPU cores using cache-line-aligned query partitions.
    /// </summary>
    [CLSCompliant(false)]
    public int TryMatchBatchParallel(ReadOnlyMemory<byte>[] utf8Inputs, int[] patternIds, int maxDegreeOfParallelism = -1)
    {
        ThrowIfNull(utf8Inputs, nameof(utf8Inputs));
        ThrowIfNull(patternIds, nameof(patternIds));
        int n = utf8Inputs.Length;
        if (patternIds.Length < n)
            throw new ArgumentException("Destination array is shorter than the input array.", nameof(patternIds));
        if (n == 0)
            return 0;

        int dop = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Environment.ProcessorCount;
        if (dop <= 1 || n < 256 || _count == 0)
            return TryMatchBatch(utf8Inputs.AsSpan(), patternIds.AsSpan());

        int chunk = ((n + dop - 1) / dop + 15) & ~15;
        int chunks = (n + chunk - 1) / chunk;
        int totalMatches = 0;

        try
        {
            Parallel.For(0, chunks, new ParallelOptions { MaxDegreeOfParallelism = dop }, c =>
            {
                int start = c * chunk;
                int len = Math.Min(chunk, n - start);
                int local = TryMatchBatch(utf8Inputs.AsSpan(start, len), patternIds.AsSpan(start, len));
                if (local != 0)
                    Interlocked.Add(ref totalMatches, local);
            });
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
        }

        return totalMatches;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchUtf16AsciiIgnoreCase(ReadOnlySpan<string> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 8;
        const int Stride = 256;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        ExactHashIndex? exact = _exact;
        RadixIndex? suffix = _suffix;
        RadixIndex? prefix = _prefix;
        GeneralPatternIndex? general = _general;

        Span<byte> batchBuf = stackalloc byte[BatchWidth * Stride];
        Span<int> lengths = stackalloc int[BatchWidth];
        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];

        fixed (byte* exactRaw = exact?.BucketsRaw)
        {
            byte* exactBase = exactRaw != null ? exactRaw + exact!.BucketBaseOffset : null;
            int exactMask = exact != null ? exact.BucketMask : 0;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint activeMask = 0;
                uint exactActive = 0;

                // Stage 1: Fused UTF-16 -> lowercase ASCII + Exact hash & software prefetch
                for (int k = 0; k < bCount; k++)
                {
                    string s = inputs[baseIdx + k];
                    ThrowIfNull(s, nameof(inputs));
                    int len = s.Length;
                    if (len <= Stride && GeneralPatternIndex.TryUtf16ToFoldedAscii(s.AsSpan(), batchBuf.Slice(k * Stride, Stride)))
                    {
                        lengths[k] = len;
                        int wLen = len > 0 && batchBuf[k * Stride + len - 1] == (byte)'\n' ? len - 1 : len;
                        winLengths[k] = wLen;
                        uint bit = 1u << k;
                        activeMask |= bit;

                        if (exact != null && exact.MatchesLength(wLen))
                        {
                            ulong h = exact.HashOrdinal(batchBuf.Slice(k * Stride, wLen));
                            hashes[k] = h;
                            exactActive |= bit;
#if NET10_0_OR_GREATER
                            if (Sse.IsSupported)
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                        }
                    }
                    else
                    {
                        if (TryMatchUtf16Fallback(s.AsSpan(), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                        else
                        {
                            patternIds[baseIdx + k] = -1;
                        }
                    }
                }

                // Stage 2: Exact index probe (prefetched in parallel)
                if (exactActive != 0)
                {
                    uint m = exactActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact!.TryMatchOrdinalWithHash(arena, batchBuf.Slice(k * Stride, winLengths[k]), hashes[k], out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                // Stage 2b: Delimited suffix probe (unified in ExactHashIndex)
                if (exact != null && exact.HasDelimSuffix && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact.TryMatchDelimSuffix<OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                // Stage 3: Suffix radix probe
                if (suffix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                // Stage 4: Prefix radix probe
                if (prefix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                // Stage 5: General quadgram prefilter + verification
                if (general != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        ReadOnlySpan<byte> folded = batchBuf.Slice(k * Stride, lengths[k]);
                        if (general.TryMatchPreFolded(arena, folded, folded, out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                // Mark remaining misses as -1
                while (activeMask != 0)
                {
                    int k = TrailingZeroCount32(activeMask);
                    activeMask &= activeMask - 1;
                    patternIds[baseIdx + k] = -1;
                }
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
    private int TryMatchBatchPureExactUtf16AsciiIgnoreCase(ReadOnlySpan<string> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 16;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        byte[]? singleSlab = arena.SingleSlab;
        ExactHashIndex exact = _exact!;
        bool allAscii = exact.AllAscii;
        ulong[]? bloom = exact.Bloom;
        int bloomShift = exact.BloomShift;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];
        Span<uint> addrs = stackalloc uint[BatchWidth];

        fixed (byte* exactRaw = exact.BucketsRaw)
        fixed (ulong* bloomPtr = bloom)
        fixed (byte* slabPtr = singleSlab)
        {
            byte* exactBase = exactRaw + exact.BucketBaseOffset;
            int exactMask = exact.BucketMask;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint active = 0;
                for (int k = 0; k < bCount; k++)
                {
                    string s = inputs[baseIdx + k];
                    ThrowIfNull(s, nameof(inputs));
                    int len = s.Length;
                    int wLen = len > 0 && s[len - 1] == '\n' ? len - 1 : len;
                    patternIds[baseIdx + k] = -1;

                    if (allAscii ? exact.MatchesLength(wLen) : true)
                    {
                        if (exact.TryHashUtf16AsciiIgnoreCaseForSet(s.AsSpan(0, wLen), out ulong h))
                        {
                            winLengths[k] = wLen;
                            hashes[k] = h;
                            active |= 1u << k;
                            if (Sse.IsSupported)
                            {
                                if (bloomPtr != null)
                                    Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                                else
                                    Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                            }
                        }
                        else if (!allAscii && TryMatchUtf16Fallback(s.AsSpan(), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                    }
                }

                if (active == 0) continue;

                uint bucketActive = active;
                if (bloomPtr != null)
                {
                    bucketActive = 0;
                    uint bm = active;
                    while (bm != 0)
                    {
                        int k = TrailingZeroCount32(bm);
                        bm &= bm - 1;
                        ulong h = hashes[k];
                        ulong mask = ExactHashIndex.BloomMask2(h);
                        if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                        {
                            bucketActive |= 1u << k;
                            if (Sse.IsSupported)
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                        }
                    }
                    if (bucketActive == 0) continue;
                }

                uint verifyActive = 0;
                uint m = bucketActive;
                while (m != 0)
                {
                    int k = TrailingZeroCount32(m);
                    m &= m - 1;
                    int probe = exact.ProbeFirstBucket(hashes[k], winLengths[k], isSuffix: false, out uint addr);
                    if (probe == 1)
                    {
                        addrs[k] = addr;
                        verifyActive |= 1u << k;
                        if (Sse.IsSupported && slabPtr != null)
                            Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                    }
                    else if (probe < 0)
                    {
                        int pid = exact.ProbeBucketsUtf16WithHash(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), hashes[k], isSuffix: false);
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                    }
                }

                uint v = verifyActive;
                while (v != 0)
                {
                    int k = TrailingZeroCount32(v);
                    v &= v - 1;
                    ReadOnlySpan<char> span = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                    int pid = exact.VerifyMatchUtf16AsciiIgnoreCase(arena, singleSlab, addrs[k], span, isSuffix: false);
                    if (pid < 0)
                        pid = exact.ProbeBucketsUtf16WithHash(arena, span, hashes[k], isSuffix: false);
                    if (pid >= 0)
                    {
                        patternIds[baseIdx + k] = pid;
                        matchCount++;
                    }
                }
            }
        }

        return matchCount;
    }

    [SkipLocalsInit]
    private int TryMatchBatchExactUtf16AsciiIgnoreCase(ReadOnlySpan<string> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 16;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        byte[]? singleSlab = arena.SingleSlab;
        ExactHashIndex exact = _exact!;
        bool hasExact = exact.HasExact;
        bool hasDelim = exact.HasDelimSuffix;
        bool allAscii = exact.AllAscii;
        ulong[]? bloom = exact.Bloom;
        int bloomShift = exact.BloomShift;
        byte delim = exact.Delimiter;
        int minBodyDelims = exact.MinBodyDelims;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];
        Span<uint> addrs = stackalloc uint[BatchWidth];
        Span<ulong> delimMasks = stackalloc ulong[BatchWidth];
        Span<int> dotPositions = stackalloc int[BatchWidth];

        fixed (byte* exactRaw = exact.BucketsRaw)
        fixed (ulong* bloomPtr = bloom)
        fixed (byte* slabPtr = singleSlab)
        {
            byte* exactBase = exactRaw + exact.BucketBaseOffset;
            int exactMask = exact.BucketMask;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint remaining = 0;
                uint exactActive = 0;

                for (int k = 0; k < bCount; k++)
                {
                    string s = inputs[baseIdx + k];
                    ThrowIfNull(s, nameof(inputs));
                    int len = s.Length;
                    int wLen = len > 0 && s[len - 1] == '\n' ? len - 1 : len;
                    winLengths[k] = wLen;
                    patternIds[baseIdx + k] = -1;
                    uint bit = 1u << k;

                    if (hasExact && (allAscii ? exact.MatchesLength(wLen) : wLen <= exact.BucketMask + 65536))
                    {
                        if (exact.TryHashUtf16AsciiIgnoreCaseForSet(s.AsSpan(0, wLen), out ulong h))
                        {
                            hashes[k] = h;
                            exactActive |= bit;
                            remaining |= bit;
                            if (Sse.IsSupported)
                            {
                                if (bloomPtr != null)
                                    Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                                else
                                    Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                            }
                        }
                        else if (!allAscii)
                        {
                            if (TryMatchUtf16Fallback(s.AsSpan(), out int pid))
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                            }
                        }
                        else if (hasDelim)
                        {
                            remaining |= bit;
                        }
                    }
                    else if (hasDelim)
                    {
                        remaining |= bit;
                    }
                }

                // Exact Phase (3-stage Bloom -> Bucket64 -> SlabArena prefetch)
                if (exactActive != 0)
                {
                    uint bucketActive = exactActive;
                    if (bloomPtr != null)
                    {
                        bucketActive = 0;
                        uint bm = exactActive;
                        while (bm != 0)
                        {
                            int k = TrailingZeroCount32(bm);
                            bm &= bm - 1;
                            ulong h = hashes[k];
                            ulong mask = ExactHashIndex.BloomMask2(h);
                            if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                            {
                                bucketActive |= 1u << k;
                                if (Sse.IsSupported)
                                    Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                            }
                        }
                    }

                    uint verifyActive = 0;
                    uint m = bucketActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        int probe = exact.ProbeFirstBucket(hashes[k], winLengths[k], isSuffix: false, out uint addr);
                        if (probe == 1)
                        {
                            addrs[k] = addr;
                            verifyActive |= 1u << k;
                            if (Sse.IsSupported && slabPtr != null)
                                Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                        }
                        else if (probe < 0)
                        {
                            int pid = exact.ProbeBucketsUtf16WithHash(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), hashes[k], isSuffix: false);
                            if (pid >= 0)
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                                remaining &= ~(1u << k);
                            }
                        }
                    }

                    uint v = verifyActive;
                    while (v != 0)
                    {
                        int k = TrailingZeroCount32(v);
                        v &= v - 1;
                        ReadOnlySpan<char> span = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                        int pid = exact.VerifyMatchUtf16AsciiIgnoreCase(arena, singleSlab, addrs[k], span, isSuffix: false);
                        if (pid < 0)
                            pid = exact.ProbeBucketsUtf16WithHash(arena, span, hashes[k], isSuffix: false);
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            remaining &= ~(1u << k);
                        }
                    }
                }

                // Delimited Suffix Phase (lockstep 3-stage Bloom -> Bucket64 -> SlabArena prefetch across active inputs!)
                if (hasDelim && remaining != 0)
                {
                    uint suffixActive = 0;
                    uint m = remaining;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        int wLen = winLengths[k];
                        string s = inputs[baseIdx + k];
                        if (wLen <= 64)
                        {
                            ulong dm = ExactHashIndex.ExtractDelimMaskUtf16(s.AsSpan(0, wLen), delim);
                            for (int skip = 0; skip < minBodyDelims && dm != 0; skip++)
                                dm ^= 1UL << (63 - BitOperations.LeadingZeroCount(dm));
                            if (dm != 0)
                            {
                                delimMasks[k] = dm;
                                suffixActive |= 1u << k;
                            }
                        }
                        else
                        {
                            int pid = exact.MatchUtf16AsciiIgnoreCase(arena, s.AsSpan(0, wLen));
                            if (pid == -2)
                            {
                                if (TryMatchUtf16Fallback(s.AsSpan(), out pid))
                                {
                                    patternIds[baseIdx + k] = pid;
                                    matchCount++;
                                }
                            }
                            else if (pid >= 0)
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                            }
                        }
                    }

                    while (suffixActive != 0)
                    {
                        uint roundActive = 0;
                        uint r = suffixActive;
                        while (r != 0)
                        {
                            int k = TrailingZeroCount32(r);
                            r &= r - 1;
                            ulong dm = delimMasks[k];
                            int wLen = winLengths[k];
                            ReadOnlySpan<char> full = inputs[baseIdx + k].AsSpan(0, wLen);
                            bool queued = false;
                            while (dm != 0)
                            {
                                int d = 63 - BitOperations.LeadingZeroCount(dm);
                                dm ^= 1UL << d;
                                int subLen = wLen - (d + 1);
                                if (allAscii && !exact.MatchesSuffixLength(subLen))
                                    continue;
                                if (exact.TryHashUtf16AsciiIgnoreCaseForSet(full.Slice(d + 1, subLen), out ulong h))
                                {
                                    dotPositions[k] = d;
                                    hashes[k] = h;
                                    roundActive |= 1u << k;
                                    if (Sse.IsSupported)
                                    {
                                        if (bloomPtr != null)
                                            Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                                        else
                                            Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                                    }
                                    queued = true;
                                    break;
                                }
                                else if (!allAscii)
                                {
                                    if (TryMatchUtf16Fallback(inputs[baseIdx + k].AsSpan(), out int pid))
                                    {
                                        patternIds[baseIdx + k] = pid;
                                        matchCount++;
                                    }
                                    dm = 0;
                                    break;
                                }
                            }
                            delimMasks[k] = dm;
                            if (!queued)
                                suffixActive &= ~(1u << k);
                        }

                        if (roundActive == 0) break;

                        uint bucketActive = roundActive;
                        if (bloomPtr != null)
                        {
                            bucketActive = 0;
                            uint bm = roundActive;
                            while (bm != 0)
                            {
                                int k = TrailingZeroCount32(bm);
                                bm &= bm - 1;
                                ulong h = hashes[k];
                                ulong mask = ExactHashIndex.BloomMask2(h);
                                if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                                {
                                    bucketActive |= 1u << k;
                                    if (Sse.IsSupported)
                                        Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                                }
                                else if (delimMasks[k] == 0)
                                {
                                    suffixActive &= ~(1u << k);
                                }
                            }
                        }

                        uint verifyActive = 0;
                        uint pm = bucketActive;
                        while (pm != 0)
                        {
                            int k = TrailingZeroCount32(pm);
                            pm &= pm - 1;
                            int d = dotPositions[k];
                            int subLen = winLengths[k] - (d + 1);
                            int probe = exact.ProbeFirstBucket(hashes[k], subLen, isSuffix: true, out uint addr);
                            if (probe == 1)
                            {
                                addrs[k] = addr;
                                verifyActive |= 1u << k;
                                if (Sse.IsSupported && slabPtr != null)
                                    Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                            }
                            else if (probe < 0)
                            {
                                ReadOnlySpan<char> full = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                                int pid = exact.ProbeBucketsUtf16WithHash(arena, full.Slice(d + 1, subLen), hashes[k], isSuffix: true);
                                if (pid >= 0 && (d == 0 || full.Slice(0, d).IndexOf('\n') < 0))
                                {
                                    patternIds[baseIdx + k] = pid;
                                    matchCount++;
                                    suffixActive &= ~(1u << k);
                                }
                                else if (delimMasks[k] == 0)
                                {
                                    suffixActive &= ~(1u << k);
                                }
                            }
                            else if (delimMasks[k] == 0)
                            {
                                suffixActive &= ~(1u << k);
                            }
                        }

                        uint vm = verifyActive;
                        while (vm != 0)
                        {
                            int k = TrailingZeroCount32(vm);
                            vm &= vm - 1;
                            int d = dotPositions[k];
                            int subLen = winLengths[k] - (d + 1);
                            ReadOnlySpan<char> full = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                            ReadOnlySpan<char> sub = full.Slice(d + 1, subLen);
                            int pid = exact.VerifyMatchUtf16AsciiIgnoreCase(arena, singleSlab, addrs[k], sub, isSuffix: true);
                            if (pid < 0)
                                pid = exact.ProbeBucketsUtf16WithHash(arena, sub, hashes[k], isSuffix: true);
                            if (pid >= 0 && (d == 0 || full.Slice(0, d).IndexOf('\n') < 0))
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                                suffixActive &= ~(1u << k);
                            }
                            else if (delimMasks[k] == 0)
                            {
                                suffixActive &= ~(1u << k);
                            }
                        }
                    }
                }
            }
        }

        return matchCount;
    }
#endif

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchPureExactUtf8ArrayAsciiIgnoreCase(ReadOnlySpan<byte[]> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 16;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        byte[]? singleSlab = arena.SingleSlab;
        ExactHashIndex exact = _exact!;
        ulong[]? bloom = exact.Bloom;
        int bloomShift = exact.BloomShift;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];
        Span<uint> addrs = stackalloc uint[BatchWidth];

        fixed (byte* exactRaw = exact.BucketsRaw)
        fixed (ulong* bloomPtr = bloom)
        fixed (byte* slabPtr = singleSlab)
        {
            byte* exactBase = exactRaw + exact.BucketBaseOffset;
            int exactMask = exact.BucketMask;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint active = 0;
                for (int k = 0; k < bCount; k++)
                {
                    byte[] arr = inputs[baseIdx + k];
                    ThrowIfNull(arr, nameof(inputs));
                    int len = arr.Length;
                    int wLen = len > 0 && arr[len - 1] == (byte)'\n' ? len - 1 : len;
                    patternIds[baseIdx + k] = -1;

                    if (exact.MatchesLength(wLen))
                    {
                        winLengths[k] = wLen;
                        ulong h = exact.HashAsciiIgnoreCase(arr.AsSpan(0, wLen));
                        hashes[k] = h;
                        active |= 1u << k;
#if NET10_0_OR_GREATER
                        if (Sse.IsSupported)
                        {
                            if (bloomPtr != null)
                                Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                            else
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                        }
#endif
                    }
                }

                if (active == 0) continue;

                uint bucketActive = active;
                if (bloomPtr != null)
                {
                    bucketActive = 0;
                    uint bm = active;
                    while (bm != 0)
                    {
                        int k = TrailingZeroCount32(bm);
                        bm &= bm - 1;
                        ulong h = hashes[k];
                        ulong mask = ExactHashIndex.BloomMask2(h);
                        if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                        {
                            bucketActive |= 1u << k;
#if NET10_0_OR_GREATER
                            if (Sse.IsSupported)
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                        }
                    }
                    if (bucketActive == 0) continue;
                }

#if NET10_0_OR_GREATER
                uint verifyActive = 0;
#endif
                uint m = bucketActive;
                while (m != 0)
                {
                    int k = TrailingZeroCount32(m);
                    m &= m - 1;
#if NET10_0_OR_GREATER
                    int probe = exact.ProbeFirstBucket(hashes[k], winLengths[k], isSuffix: false, out uint addr);
                    if (probe == 1)
                    {
                        addrs[k] = addr;
                        verifyActive |= 1u << k;
                        if (Sse.IsSupported && slabPtr != null)
                            Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                    }
                    else if (probe < 0)
#endif
                    {
                        int pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), hashes[k], isSuffix: false);
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                    }
                }

#if NET10_0_OR_GREATER
                uint v = verifyActive;
                while (v != 0)
                {
                    int k = TrailingZeroCount32(v);
                    v &= v - 1;
                    ReadOnlySpan<byte> span = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                    int pid = exact.VerifyMatch<AsciiIgnoreCasePolicy>(arena, singleSlab, addrs[k], span, isSuffix: false);
                    if (pid < 0)
                        pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, span, hashes[k], isSuffix: false);
                    if (pid >= 0)
                    {
                        patternIds[baseIdx + k] = pid;
                        matchCount++;
                    }
                }
#endif
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchExactUtf8ArrayAsciiIgnoreCase(ReadOnlySpan<byte[]> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 16;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        byte[]? singleSlab = arena.SingleSlab;
        ExactHashIndex exact = _exact!;
        bool hasExact = exact.HasExact;
        bool hasDelim = exact.HasDelimSuffix;
        ulong[]? bloom = exact.Bloom;
        int bloomShift = exact.BloomShift;
        byte delim = exact.Delimiter;
        int minBodyDelims = exact.MinBodyDelims;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];
        Span<uint> addrs = stackalloc uint[BatchWidth];
        Span<ulong> delimMasks = stackalloc ulong[BatchWidth];
        Span<int> dotPositions = stackalloc int[BatchWidth];

        fixed (byte* exactRaw = exact.BucketsRaw)
        fixed (ulong* bloomPtr = bloom)
        fixed (byte* slabPtr = singleSlab)
        {
            byte* exactBase = exactRaw + exact.BucketBaseOffset;
            int exactMask = exact.BucketMask;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint remaining = 0;
                uint exactActive = 0;

                // Stage 1: Hash in registers + Prefetch Bloom (or Bucket64 if no Bloom) in parallel (MLP=16)
                for (int k = 0; k < bCount; k++)
                {
                    byte[] arr = inputs[baseIdx + k];
                    ThrowIfNull(arr, nameof(inputs));
                    int len = arr.Length;
                    int wLen = len > 0 && arr[len - 1] == (byte)'\n' ? len - 1 : len;
                    winLengths[k] = wLen;
                    patternIds[baseIdx + k] = -1;
                    uint bit = 1u << k;

                    if (hasExact && exact.MatchesLength(wLen))
                    {
                        ulong h = exact.HashAsciiIgnoreCase(arr.AsSpan(0, wLen));
                        hashes[k] = h;
                        exactActive |= bit;
                        remaining |= bit;
#if NET10_0_OR_GREATER
                        if (Sse.IsSupported)
                        {
                            if (bloomPtr != null)
                                Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                            else
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                        }
#endif
                    }
                    else if (hasDelim)
                    {
                        remaining |= bit;
                    }
                }

                // Exact Phase (3-stage Bloom -> Bucket64 -> SlabArena)
                if (exactActive != 0)
                {
                    uint bucketActive = exactActive;
                    if (bloomPtr != null)
                    {
                        bucketActive = 0;
                        uint bm = exactActive;
                        while (bm != 0)
                        {
                            int k = TrailingZeroCount32(bm);
                            bm &= bm - 1;
                            ulong h = hashes[k];
                            ulong mask = ExactHashIndex.BloomMask2(h);
                            if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                            {
                                bucketActive |= 1u << k;
#if NET10_0_OR_GREATER
                                if (Sse.IsSupported)
                                    Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                            }
                        }
                    }

#if NET10_0_OR_GREATER
                    uint verifyActive = 0;
#endif
                    uint m = bucketActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
#if NET10_0_OR_GREATER
                        int probe = exact.ProbeFirstBucket(hashes[k], winLengths[k], isSuffix: false, out uint addr);
                        if (probe == 1)
                        {
                            addrs[k] = addr;
                            verifyActive |= 1u << k;
                            if (Sse.IsSupported && slabPtr != null)
                                Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                        }
                        else if (probe < 0)
#endif
                        {
                            int pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), hashes[k], isSuffix: false);
                            if (pid >= 0)
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                                remaining &= ~(1u << k);
                            }
                        }
                    }

#if NET10_0_OR_GREATER
                    uint v = verifyActive;
                    while (v != 0)
                    {
                        int k = TrailingZeroCount32(v);
                        v &= v - 1;
                        ReadOnlySpan<byte> span = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                        int pid = exact.VerifyMatch<AsciiIgnoreCasePolicy>(arena, singleSlab, addrs[k], span, isSuffix: false);
                        if (pid < 0)
                            pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, span, hashes[k], isSuffix: false);
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            remaining &= ~(1u << k);
                        }
                    }
#endif
                }

                // Delimited Suffix Phase (lockstep 3-stage Bloom -> Bucket64 -> SlabArena)
                if (hasDelim && remaining != 0)
                {
#if NET10_0_OR_GREATER
                    uint suffixActive = 0;
                    uint m = remaining;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        int wLen = winLengths[k];
                        byte[] arr = inputs[baseIdx + k];
                        if (wLen <= 64)
                        {
                            ulong dm = ExactHashIndex.ExtractDelimMaskUtf8(arr.AsSpan(0, wLen), delim);
                            for (int skip = 0; skip < minBodyDelims && dm != 0; skip++)
                                dm ^= 1UL << (63 - BitOperations.LeadingZeroCount(dm));
                            if (dm != 0)
                            {
                                delimMasks[k] = dm;
                                suffixActive |= 1u << k;
                            }
                        }
                        else
                        {
                            int pid = exact.MatchDelimSuffix<AsciiIgnoreCasePolicy, DefaultLinePolicy>(arena, arr.AsSpan(0, wLen));
                            if (pid >= 0)
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                            }
                        }
                    }

                    while (suffixActive != 0)
                    {
                        uint roundActive = 0;
                        uint r = suffixActive;
                        while (r != 0)
                        {
                            int k = TrailingZeroCount32(r);
                            r &= r - 1;
                            ulong dm = delimMasks[k];
                            int wLen = winLengths[k];
                            ReadOnlySpan<byte> full = inputs[baseIdx + k].AsSpan(0, wLen);
                            bool queued = false;
                            while (dm != 0)
                            {
                                int d = 63 - BitOperations.LeadingZeroCount(dm);
                                dm ^= 1UL << d;
                                int subLen = wLen - (d + 1);
                                if (!exact.MatchesSuffixLength(subLen))
                                    continue;
                                ulong h = exact.HashAsciiIgnoreCase(full.Slice(d + 1, subLen));
                                dotPositions[k] = d;
                                hashes[k] = h;
                                roundActive |= 1u << k;
                                if (Sse.IsSupported)
                                {
                                    if (bloomPtr != null)
                                        Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                                    else
                                        Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                                }
                                queued = true;
                                break;
                            }
                            delimMasks[k] = dm;
                            if (!queued)
                                suffixActive &= ~(1u << k);
                        }

                        if (roundActive == 0) break;

                        uint bucketActive = roundActive;
                        if (bloomPtr != null)
                        {
                            bucketActive = 0;
                            uint bm = roundActive;
                            while (bm != 0)
                            {
                                int k = TrailingZeroCount32(bm);
                                bm &= bm - 1;
                                ulong h = hashes[k];
                                ulong mask = ExactHashIndex.BloomMask2(h);
                                if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                                {
                                    bucketActive |= 1u << k;
                                    if (Sse.IsSupported)
                                        Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                                }
                                else if (delimMasks[k] == 0)
                                {
                                    suffixActive &= ~(1u << k);
                                }
                            }
                        }

                        uint verifyActive = 0;
                        uint pm = bucketActive;
                        while (pm != 0)
                        {
                            int k = TrailingZeroCount32(pm);
                            pm &= pm - 1;
                            int d = dotPositions[k];
                            int subLen = winLengths[k] - (d + 1);
                            int probe = exact.ProbeFirstBucket(hashes[k], subLen, isSuffix: true, out uint addr);
                            if (probe == 1)
                            {
                                addrs[k] = addr;
                                verifyActive |= 1u << k;
                                if (Sse.IsSupported && slabPtr != null)
                                    Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                            }
                            else if (probe < 0)
                            {
                                ReadOnlySpan<byte> full = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                                int pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, full.Slice(d + 1, subLen), hashes[k], isSuffix: true);
                                if (pid >= 0 && (d == 0 || full.Slice(0, d).IndexOf((byte)'\n') < 0))
                                {
                                    patternIds[baseIdx + k] = pid;
                                    matchCount++;
                                    suffixActive &= ~(1u << k);
                                }
                                else if (delimMasks[k] == 0)
                                {
                                    suffixActive &= ~(1u << k);
                                }
                            }
                            else if (delimMasks[k] == 0)
                            {
                                suffixActive &= ~(1u << k);
                            }
                        }

                        uint vm = verifyActive;
                        while (vm != 0)
                        {
                            int k = TrailingZeroCount32(vm);
                            vm &= vm - 1;
                            int d = dotPositions[k];
                            int subLen = winLengths[k] - (d + 1);
                            ReadOnlySpan<byte> full = inputs[baseIdx + k].AsSpan(0, winLengths[k]);
                            ReadOnlySpan<byte> sub = full.Slice(d + 1, subLen);
                            int pid = exact.VerifyMatch<AsciiIgnoreCasePolicy>(arena, singleSlab, addrs[k], sub, isSuffix: true);
                            if (pid < 0)
                                pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, sub, hashes[k], isSuffix: true);
                            if (pid >= 0 && (d == 0 || full.Slice(0, d).IndexOf((byte)'\n') < 0))
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                                suffixActive &= ~(1u << k);
                            }
                            else if (delimMasks[k] == 0)
                            {
                                suffixActive &= ~(1u << k);
                            }
                        }
                    }
#else
                    uint m = remaining;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        int pid = exact.MatchDelimSuffix<AsciiIgnoreCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]));
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                    }
#endif
                }
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchUtf8ArrayAsciiIgnoreCase(ReadOnlySpan<byte[]> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 8;
        const int Stride = 256;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        ExactHashIndex? exact = _exact;
        RadixIndex? suffix = _suffix;
        RadixIndex? prefix = _prefix;
        GeneralPatternIndex? general = _general;

        Span<byte> batchBuf = stackalloc byte[BatchWidth * Stride];
        Span<int> lengths = stackalloc int[BatchWidth];
        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];

        fixed (byte* exactRaw = exact?.BucketsRaw)
        {
            byte* exactBase = exactRaw != null ? exactRaw + exact!.BucketBaseOffset : null;
            int exactMask = exact != null ? exact.BucketMask : 0;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint activeMask = 0;
                uint exactActive = 0;

                for (int k = 0; k < bCount; k++)
                {
                    byte[] arr = inputs[baseIdx + k];
                    ThrowIfNull(arr, nameof(inputs));
                    int len = arr.Length;
                    if (len <= Stride)
                    {
                        if (len > 0)
                            GeneralPatternIndex.FoldAsciiToBuffer(arr.AsSpan(), batchBuf.Slice(k * Stride, Stride));

                        lengths[k] = len;
                        int wLen = len > 0 && batchBuf[k * Stride + len - 1] == (byte)'\n' ? len - 1 : len;
                        winLengths[k] = wLen;
                        uint bit = 1u << k;
                        activeMask |= bit;

                        if (exact != null && exact.MatchesLength(wLen))
                        {
                            ulong h = exact.HashOrdinal(batchBuf.Slice(k * Stride, wLen));
                            hashes[k] = h;
                            exactActive |= bit;
#if NET10_0_OR_GREATER
                            if (Sse.IsSupported)
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                        }
                    }
                    else
                    {
                        if (TryMatchSlow(arr.AsSpan(), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                        else
                        {
                            patternIds[baseIdx + k] = -1;
                        }
                    }
                }

                if (exactActive != 0)
                {
                    uint m = exactActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact!.TryMatchOrdinalWithHash(arena, batchBuf.Slice(k * Stride, winLengths[k]), hashes[k], out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (exact != null && exact.HasDelimSuffix && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact.TryMatchDelimSuffix<OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (suffix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (prefix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (general != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (general.TryMatchPreFolded(arena, inputs[baseIdx + k].AsSpan(), batchBuf.Slice(k * Stride, lengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                while (activeMask != 0)
                {
                    int k = TrailingZeroCount32(activeMask);
                    activeMask &= activeMask - 1;
                    patternIds[baseIdx + k] = -1;
                }
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchUtf8ArrayOrdinal(ReadOnlySpan<byte[]> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 8;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        ExactHashIndex? exact = _exact;
        RadixIndex? suffix = _suffix;
        RadixIndex? prefix = _prefix;
        GeneralPatternIndex? general = _general;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];

        fixed (byte* exactRaw = exact?.BucketsRaw)
        {
            byte* exactBase = exactRaw != null ? exactRaw + exact!.BucketBaseOffset : null;
            int exactMask = exact != null ? exact.BucketMask : 0;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint activeMask = (1u << bCount) - 1u;
                uint exactActive = 0;

                for (int k = 0; k < bCount; k++)
                {
                    byte[] arr = inputs[baseIdx + k];
                    ThrowIfNull(arr, nameof(inputs));
                    int len = arr.Length;
                    int wLen = len > 0 && arr[len - 1] == (byte)'\n' ? len - 1 : len;
                    winLengths[k] = wLen;

                    if (exact != null && exact.MatchesLength(wLen))
                    {
                        ulong h = exact.HashOrdinal(arr.AsSpan(0, wLen));
                        hashes[k] = h;
                        exactActive |= 1u << k;
#if NET10_0_OR_GREATER
                        if (Sse.IsSupported)
                            Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                    }
                }

                if (exactActive != 0)
                {
                    uint m = exactActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact!.TryMatchOrdinalWithHash(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), hashes[k], out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (exact != null && exact.HasDelimSuffix && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact.TryMatchDelimSuffix<OrdinalCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (suffix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (prefix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].AsSpan(0, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (general != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (general.TryMatch<OrdinalCasePolicy>(arena, inputs[baseIdx + k].AsSpan(), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                while (activeMask != 0)
                {
                    int k = TrailingZeroCount32(activeMask);
                    activeMask &= activeMask - 1;
                    patternIds[baseIdx + k] = -1;
                }
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchExactUtf8MemoryAsciiIgnoreCase(ReadOnlySpan<ReadOnlyMemory<byte>> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 16;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        byte[]? singleSlab = arena.SingleSlab;
        ExactHashIndex exact = _exact!;
        bool hasExact = exact.HasExact;
        bool hasDelim = exact.HasDelimSuffix;
        ulong[]? bloom = exact.Bloom;
        int bloomShift = exact.BloomShift;
        byte delim = exact.Delimiter;
        int minBodyDelims = exact.MinBodyDelims;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];
        Span<uint> addrs = stackalloc uint[BatchWidth];
        Span<ulong> delimMasks = stackalloc ulong[BatchWidth];
        Span<int> dotPositions = stackalloc int[BatchWidth];

        fixed (byte* exactRaw = exact.BucketsRaw)
        fixed (ulong* bloomPtr = bloom)
        fixed (byte* slabPtr = singleSlab)
        {
            byte* exactBase = exactRaw + exact.BucketBaseOffset;
            int exactMask = exact.BucketMask;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint remaining = 0;
                uint exactActive = 0;

                for (int k = 0; k < bCount; k++)
                {
                    ReadOnlySpan<byte> span = inputs[baseIdx + k].Span;
                    int len = span.Length;
                    int wLen = len > 0 && span[len - 1] == (byte)'\n' ? len - 1 : len;
                    winLengths[k] = wLen;
                    patternIds[baseIdx + k] = -1;
                    uint bit = 1u << k;

                    if (hasExact && exact.MatchesLength(wLen))
                    {
                        ulong h = exact.HashAsciiIgnoreCase(span.Slice(0, wLen));
                        hashes[k] = h;
                        exactActive |= bit;
                        remaining |= bit;
#if NET10_0_OR_GREATER
                        if (Sse.IsSupported)
                        {
                            if (bloomPtr != null)
                                Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                            else
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                        }
#endif
                    }
                    else if (hasDelim)
                    {
                        remaining |= bit;
                    }
                }

                if (exactActive != 0)
                {
                    uint bucketActive = exactActive;
                    if (bloomPtr != null)
                    {
                        bucketActive = 0;
                        uint bm = exactActive;
                        while (bm != 0)
                        {
                            int k = TrailingZeroCount32(bm);
                            bm &= bm - 1;
                            ulong h = hashes[k];
                            ulong mask = ExactHashIndex.BloomMask2(h);
                            if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                            {
                                bucketActive |= 1u << k;
#if NET10_0_OR_GREATER
                                if (Sse.IsSupported)
                                    Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                            }
                        }
                    }

#if NET10_0_OR_GREATER
                    uint verifyActive = 0;
#endif
                    uint m = bucketActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
#if NET10_0_OR_GREATER
                        int probe = exact.ProbeFirstBucket(hashes[k], winLengths[k], isSuffix: false, out uint addr);
                        if (probe == 1)
                        {
                            addrs[k] = addr;
                            verifyActive |= 1u << k;
                            if (Sse.IsSupported && slabPtr != null)
                                Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                        }
                        else if (probe < 0)
#endif
                        {
                            int pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, inputs[baseIdx + k].Span.Slice(0, winLengths[k]), hashes[k], isSuffix: false);
                            if (pid >= 0)
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                                remaining &= ~(1u << k);
                            }
                        }
                    }

#if NET10_0_OR_GREATER
                    uint v = verifyActive;
                    while (v != 0)
                    {
                        int k = TrailingZeroCount32(v);
                        v &= v - 1;
                        ReadOnlySpan<byte> span = inputs[baseIdx + k].Span.Slice(0, winLengths[k]);
                        int pid = exact.VerifyMatch<AsciiIgnoreCasePolicy>(arena, singleSlab, addrs[k], span, isSuffix: false);
                        if (pid < 0)
                            pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, span, hashes[k], isSuffix: false);
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            remaining &= ~(1u << k);
                        }
                    }
#endif
                }

                if (hasDelim && remaining != 0)
                {
#if NET10_0_OR_GREATER
                    uint suffixActive = 0;
                    uint m = remaining;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        int wLen = winLengths[k];
                        ReadOnlySpan<byte> span = inputs[baseIdx + k].Span.Slice(0, wLen);
                        if (wLen <= 64)
                        {
                            ulong dm = ExactHashIndex.ExtractDelimMaskUtf8(span, delim);
                            for (int skip = 0; skip < minBodyDelims && dm != 0; skip++)
                                dm ^= 1UL << (63 - BitOperations.LeadingZeroCount(dm));
                            if (dm != 0)
                            {
                                delimMasks[k] = dm;
                                suffixActive |= 1u << k;
                            }
                        }
                        else
                        {
                            int pid = exact.MatchDelimSuffix<AsciiIgnoreCasePolicy, DefaultLinePolicy>(arena, span);
                            if (pid >= 0)
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                            }
                        }
                    }

                    while (suffixActive != 0)
                    {
                        uint roundActive = 0;
                        uint r = suffixActive;
                        while (r != 0)
                        {
                            int k = TrailingZeroCount32(r);
                            r &= r - 1;
                            ulong dm = delimMasks[k];
                            int wLen = winLengths[k];
                            ReadOnlySpan<byte> full = inputs[baseIdx + k].Span.Slice(0, wLen);
                            bool queued = false;
                            while (dm != 0)
                            {
                                int d = 63 - BitOperations.LeadingZeroCount(dm);
                                dm ^= 1UL << d;
                                int subLen = wLen - (d + 1);
                                if (!exact.MatchesSuffixLength(subLen))
                                    continue;
                                ulong h = exact.HashAsciiIgnoreCase(full.Slice(d + 1, subLen));
                                dotPositions[k] = d;
                                hashes[k] = h;
                                roundActive |= 1u << k;
                                if (Sse.IsSupported)
                                {
                                    if (bloomPtr != null)
                                        Sse.Prefetch0(bloomPtr + (((int)h & exactMask) >> bloomShift));
                                    else
                                        Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                                }
                                queued = true;
                                break;
                            }
                            delimMasks[k] = dm;
                            if (!queued)
                                suffixActive &= ~(1u << k);
                        }

                        if (roundActive == 0) break;

                        uint bucketActive = roundActive;
                        if (bloomPtr != null)
                        {
                            bucketActive = 0;
                            uint bm = roundActive;
                            while (bm != 0)
                            {
                                int k = TrailingZeroCount32(bm);
                                bm &= bm - 1;
                                ulong h = hashes[k];
                                ulong mask = ExactHashIndex.BloomMask2(h);
                                if ((bloomPtr[((int)h & exactMask) >> bloomShift] & mask) == mask)
                                {
                                    bucketActive |= 1u << k;
                                    if (Sse.IsSupported)
                                        Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
                                }
                                else if (delimMasks[k] == 0)
                                {
                                    suffixActive &= ~(1u << k);
                                }
                            }
                        }

                        uint verifyActive = 0;
                        uint pm = bucketActive;
                        while (pm != 0)
                        {
                            int k = TrailingZeroCount32(pm);
                            pm &= pm - 1;
                            int d = dotPositions[k];
                            int subLen = winLengths[k] - (d + 1);
                            int probe = exact.ProbeFirstBucket(hashes[k], subLen, isSuffix: true, out uint addr);
                            if (probe == 1)
                            {
                                addrs[k] = addr;
                                verifyActive |= 1u << k;
                                if (Sse.IsSupported && slabPtr != null)
                                    Sse.Prefetch0(slabPtr + ((nint)addr << 2));
                            }
                            else if (probe < 0)
                            {
                                ReadOnlySpan<byte> full = inputs[baseIdx + k].Span.Slice(0, winLengths[k]);
                                int pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, full.Slice(d + 1, subLen), hashes[k], isSuffix: true);
                                if (pid >= 0 && (d == 0 || full.Slice(0, d).IndexOf((byte)'\n') < 0))
                                {
                                    patternIds[baseIdx + k] = pid;
                                    matchCount++;
                                    suffixActive &= ~(1u << k);
                                }
                                else if (delimMasks[k] == 0)
                                {
                                    suffixActive &= ~(1u << k);
                                }
                            }
                            else if (delimMasks[k] == 0)
                            {
                                suffixActive &= ~(1u << k);
                            }
                        }

                        uint vm = verifyActive;
                        while (vm != 0)
                        {
                            int k = TrailingZeroCount32(vm);
                            vm &= vm - 1;
                            int d = dotPositions[k];
                            int subLen = winLengths[k] - (d + 1);
                            ReadOnlySpan<byte> full = inputs[baseIdx + k].Span.Slice(0, winLengths[k]);
                            ReadOnlySpan<byte> sub = full.Slice(d + 1, subLen);
                            int pid = exact.VerifyMatch<AsciiIgnoreCasePolicy>(arena, singleSlab, addrs[k], sub, isSuffix: true);
                            if (pid < 0)
                                pid = exact.ProbeBucketsWithHash<AsciiIgnoreCasePolicy>(arena, sub, hashes[k], isSuffix: true);
                            if (pid >= 0 && (d == 0 || full.Slice(0, d).IndexOf((byte)'\n') < 0))
                            {
                                patternIds[baseIdx + k] = pid;
                                matchCount++;
                                suffixActive &= ~(1u << k);
                            }
                            else if (delimMasks[k] == 0)
                            {
                                suffixActive &= ~(1u << k);
                            }
                        }
                    }
#else
                    uint m = remaining;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        int pid = exact.MatchDelimSuffix<AsciiIgnoreCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].Span.Slice(0, winLengths[k]));
                        if (pid >= 0)
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                    }
#endif
                }
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchUtf8MemoryAsciiIgnoreCase(ReadOnlySpan<ReadOnlyMemory<byte>> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 8;
        const int Stride = 256;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        ExactHashIndex? exact = _exact;
        RadixIndex? suffix = _suffix;
        RadixIndex? prefix = _prefix;
        GeneralPatternIndex? general = _general;

        Span<byte> batchBuf = stackalloc byte[BatchWidth * Stride];
        Span<int> lengths = stackalloc int[BatchWidth];
        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];

        fixed (byte* exactRaw = exact?.BucketsRaw)
        {
            byte* exactBase = exactRaw != null ? exactRaw + exact!.BucketBaseOffset : null;
            int exactMask = exact != null ? exact.BucketMask : 0;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint activeMask = 0;
                uint exactActive = 0;

                for (int k = 0; k < bCount; k++)
                {
                    ReadOnlySpan<byte> span = inputs[baseIdx + k].Span;
                    int len = span.Length;
                    if (len <= Stride)
                    {
                        if (len > 0)
                            GeneralPatternIndex.FoldAsciiToBuffer(span, batchBuf.Slice(k * Stride, Stride));

                        lengths[k] = len;
                        int wLen = len > 0 && batchBuf[k * Stride + len - 1] == (byte)'\n' ? len - 1 : len;
                        winLengths[k] = wLen;
                        uint bit = 1u << k;
                        activeMask |= bit;

                        if (exact != null && exact.MatchesLength(wLen))
                        {
                            ulong h = exact.HashOrdinal(batchBuf.Slice(k * Stride, wLen));
                            hashes[k] = h;
                            exactActive |= bit;
#if NET10_0_OR_GREATER
                            if (Sse.IsSupported)
                                Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                        }
                    }
                    else
                    {
                        if (TryMatchSlow(span, out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                        }
                        else
                        {
                            patternIds[baseIdx + k] = -1;
                        }
                    }
                }

                if (exactActive != 0)
                {
                    uint m = exactActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact!.TryMatchOrdinalWithHash(arena, batchBuf.Slice(k * Stride, winLengths[k]), hashes[k], out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (exact != null && exact.HasDelimSuffix && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact.TryMatchDelimSuffix<OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (suffix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (prefix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, batchBuf.Slice(k * Stride, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (general != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (general.TryMatchPreFolded(arena, inputs[baseIdx + k].Span, batchBuf.Slice(k * Stride, lengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                while (activeMask != 0)
                {
                    int k = TrailingZeroCount32(activeMask);
                    activeMask &= activeMask - 1;
                    patternIds[baseIdx + k] = -1;
                }
            }
        }

        return matchCount;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    private int TryMatchBatchUtf8MemoryOrdinal(ReadOnlySpan<ReadOnlyMemory<byte>> inputs, Span<int> patternIds)
    {
        const int BatchWidth = 8;

        int n = inputs.Length;
        int matchCount = 0;
        SlabArena arena = _arena!;
        ExactHashIndex? exact = _exact;
        RadixIndex? suffix = _suffix;
        RadixIndex? prefix = _prefix;
        GeneralPatternIndex? general = _general;

        Span<int> winLengths = stackalloc int[BatchWidth];
        Span<ulong> hashes = stackalloc ulong[BatchWidth];

        fixed (byte* exactRaw = exact?.BucketsRaw)
        {
            byte* exactBase = exactRaw != null ? exactRaw + exact!.BucketBaseOffset : null;
            int exactMask = exact != null ? exact.BucketMask : 0;

            for (int baseIdx = 0; baseIdx < n; baseIdx += BatchWidth)
            {
                int bCount = n - baseIdx;
                if (bCount > BatchWidth) bCount = BatchWidth;

                uint activeMask = (1u << bCount) - 1u;
                uint exactActive = 0;

                for (int k = 0; k < bCount; k++)
                {
                    ReadOnlySpan<byte> span = inputs[baseIdx + k].Span;
                    int len = span.Length;
                    int wLen = len > 0 && span[len - 1] == (byte)'\n' ? len - 1 : len;
                    winLengths[k] = wLen;

                    if (exact != null && exact.MatchesLength(wLen))
                    {
                        ulong h = exact.HashOrdinal(span.Slice(0, wLen));
                        hashes[k] = h;
                        exactActive |= 1u << k;
#if NET10_0_OR_GREATER
                        if (Sse.IsSupported)
                            Sse.Prefetch0(exactBase + (((nint)(int)h & exactMask) << 6));
#endif
                    }
                }

                if (exactActive != 0)
                {
                    uint m = exactActive;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact!.TryMatchOrdinalWithHash(arena, inputs[baseIdx + k].Span.Slice(0, winLengths[k]), hashes[k], out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (exact != null && exact.HasDelimSuffix && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (exact.TryMatchDelimSuffix<OrdinalCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].Span.Slice(0, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (suffix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (suffix.TryMatch<ReverseDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].Span.Slice(0, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (prefix != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (prefix.TryMatch<ForwardDirection, OrdinalCasePolicy, DefaultLinePolicy>(arena, inputs[baseIdx + k].Span.Slice(0, winLengths[k]), out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                if (general != null && activeMask != 0)
                {
                    uint m = activeMask;
                    while (m != 0)
                    {
                        int k = TrailingZeroCount32(m);
                        m &= m - 1;
                        if (general.TryMatch<OrdinalCasePolicy>(arena, inputs[baseIdx + k].Span, out int pid))
                        {
                            patternIds[baseIdx + k] = pid;
                            matchCount++;
                            activeMask &= ~(1u << k);
                        }
                    }
                }

                while (activeMask != 0)
                {
                    int k = TrailingZeroCount32(activeMask);
                    activeMask &= activeMask - 1;
                    patternIds[baseIdx + k] = -1;
                }
            }
        }

        return matchCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TrailingZeroCount32(uint value)
    {
#if NET10_0_OR_GREATER
        return BitOperations.TrailingZeroCount(value);
#else
        int c = 0;
        while ((value & 1u) == 0) { value >>= 1; c++; }
        return c;
#endif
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
        if (_exact != null && _exact.TryMatch<OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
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
        if (_exact != null && _exact.TryMatch<OrdinalCasePolicy, DefaultLinePolicy>(arena, window, out patternId))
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
#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    public int MatchAll(ReadOnlySpan<char> input, Span<int> destination)
    {
        if (_count == 0) return 0;
        if (input.IsEmpty)
            return MatchAll(ReadOnlySpan<byte>.Empty, destination);

#if NET10_0_OR_GREATER
        if (input.Length <= 256)
        {
            Span<byte> asciiBuf = stackalloc byte[256];
            if (Ascii.FromUtf16(input, asciiBuf, out int asciiWritten) == OperationStatus.Done)
                return MatchAll(asciiBuf.Slice(0, asciiWritten), destination);
        }
#endif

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

#if NET10_0_OR_GREATER
    /// <summary>
    /// Invokes <paramref name="visitor"/> for every matching pattern ID for UTF-8 <paramref name="utf8Input"/>
    /// with zero heap allocation and zero intermediate buffer. Supports <see langword="ref struct"/> visitors
    /// and early exit when <see cref="IWildcardMatchVisitor.Visit(int)"/> returns <see langword="false"/>.
    /// </summary>
    public void MatchAll<TVisitor>(scoped ReadOnlySpan<byte> utf8Input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        if (_count == 0) return;

        if (!_singleline && !_anyContainsLf)
        {
            ReadOnlySpan<byte> window = utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n'
                ? utf8Input.Slice(0, utf8Input.Length - 1)
                : utf8Input;

            if (_exactOnly)
            {
                if (_asciiIgnoreCase)
                    _exact!.MatchAll<AsciiIgnoreCasePolicy, DefaultLinePolicy, TVisitor>(_arena!, window, ref visitor);
                else
                    _exact!.MatchAll<OrdinalCasePolicy, DefaultLinePolicy, TVisitor>(_arena!, window, ref visitor);
                return;
            }

            if (_asciiIgnoreCase)
            {
                if (!MatchAllCoreVisitor<AsciiIgnoreCasePolicy, DefaultLinePolicy, TVisitor>(window, ref visitor))
                    return;
                if (_general != null)
                    _general.MatchAll<AsciiIgnoreCasePolicy, TVisitor>(_arena!, utf8Input, ref visitor);
            }
            else
            {
                if (!MatchAllCoreVisitor<OrdinalCasePolicy, DefaultLinePolicy, TVisitor>(window, ref visitor))
                    return;
                if (_general != null)
                    _general.MatchAll<OrdinalCasePolicy, TVisitor>(_arena!, utf8Input, ref visitor);
            }
            return;
        }

        MatchAllSinglelineOrLfVisitor(utf8Input, ref visitor);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void MatchAllSinglelineOrLfVisitor<TVisitor>(scoped ReadOnlySpan<byte> utf8Input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        if (utf8Input.Length > 0 && utf8Input[utf8Input.Length - 1] == (byte)'\n')
        {
            var seen = new HashSet<int>();
            var temp = new List<int>();
            CollectWindow(utf8Input, seen, temp);
            CollectWindow(utf8Input.Slice(0, utf8Input.Length - 1), seen, temp);
            if (_general != null)
                CollectGeneral(utf8Input, seen, temp);
            for (int i = 0; i < temp.Count; i++)
                if (!visitor.Visit(temp[i])) return;
            return;
        }

        if (_asciiIgnoreCase)
        {
            if (_singleline)
            {
                if (!MatchAllCoreVisitor<AsciiIgnoreCasePolicy, SingleLinePolicy, TVisitor>(utf8Input, ref visitor))
                    return;
            }
            else
            {
                if (!MatchAllCoreVisitor<AsciiIgnoreCasePolicy, DefaultLinePolicy, TVisitor>(utf8Input, ref visitor))
                    return;
            }
            if (_general != null)
                _general.MatchAll<AsciiIgnoreCasePolicy, TVisitor>(_arena!, utf8Input, ref visitor);
        }
        else
        {
            if (_singleline)
            {
                if (!MatchAllCoreVisitor<OrdinalCasePolicy, SingleLinePolicy, TVisitor>(utf8Input, ref visitor))
                    return;
            }
            else
            {
                if (!MatchAllCoreVisitor<OrdinalCasePolicy, DefaultLinePolicy, TVisitor>(utf8Input, ref visitor))
                    return;
            }
            if (_general != null)
                _general.MatchAll<OrdinalCasePolicy, TVisitor>(_arena!, utf8Input, ref visitor);
        }
    }

    /// <summary>
    /// Invokes <paramref name="visitor"/> for every matching pattern ID for <paramref name="input"/>
    /// with zero heap allocation (for ASCII inputs ≤ 256 chars) and early-exit support.
    /// </summary>
    [SkipLocalsInit]
    public void MatchAll<TVisitor>(scoped ReadOnlySpan<char> input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        if (_count == 0) return;
        if (input.IsEmpty)
        {
            MatchAll(ReadOnlySpan<byte>.Empty, ref visitor);
            return;
        }

        if (input.Length <= 256)
        {
            Span<byte> asciiBuf = stackalloc byte[256];
            if (Ascii.FromUtf16(input, asciiBuf, out int asciiWritten) == OperationStatus.Done)
            {
                MatchAll(asciiBuf.Slice(0, asciiWritten), ref visitor);
                return;
            }
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(input.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512
            ? stackalloc byte[maxBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan(0, maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(input, buf);
            MatchAll(buf.Slice(0, written), ref visitor);
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Invokes <paramref name="visitor"/> for every matching pattern ID for <paramref name="input"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MatchAll<TVisitor>(string input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        ThrowIfNull(input, nameof(input));
        MatchAll(input.AsSpan(), ref visitor);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchAllCoreVisitor<TCase, TLine, TVisitor>(scoped ReadOnlySpan<byte> input, ref TVisitor visitor)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        SlabArena arena = _arena!;
        if (_exact != null && !_exact.MatchAll<TCase, TLine, TVisitor>(arena, input, ref visitor))
            return false;
        if (_suffix != null && !_suffix.MatchAll<ReverseDirection, TCase, TLine, TVisitor>(arena, input, ref visitor))
            return false;
        if (_prefix != null && !_prefix.MatchAll<ForwardDirection, TCase, TLine, TVisitor>(arena, input, ref visitor))
            return false;
        return true;
    }

    /// <summary>
    /// Returns a zero-allocation stack-only <see cref="WildcardMatchEnumerator"/> over all matching pattern IDs
    /// for UTF-8 <paramref name="utf8Input"/>. Use with <see langword="foreach"/> so any pooled overflow buffer
    /// (&gt; 16 matches) is automatically returned on disposal.
    /// </summary>
    public WildcardMatchEnumerator EnumerateMatches(ReadOnlySpan<byte> utf8Input)
    {
        var enumerator = new WildcardMatchEnumerator();
        enumerator.InitializeEmpty();
        if (_count != 0)
            MatchAll(utf8Input, ref enumerator);
        return enumerator;
    }

    /// <summary>
    /// Returns a zero-allocation stack-only <see cref="WildcardMatchEnumerator"/> over all matching pattern IDs
    /// for <paramref name="input"/>. Use with <see langword="foreach"/> so any pooled overflow buffer
    /// (&gt; 16 matches) is automatically returned on disposal.
    /// </summary>
    public WildcardMatchEnumerator EnumerateMatches(ReadOnlySpan<char> input)
    {
        var enumerator = new WildcardMatchEnumerator();
        enumerator.InitializeEmpty();
        if (_count != 0)
            MatchAll(input, ref enumerator);
        return enumerator;
    }
#endif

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
#if NET10_0_OR_GREATER
    [OverloadResolutionPriority(1)]
#endif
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
        if (set._exact != null && set._exact.TryMatch<TCase, TLine>(arena, input, out patternId))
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
            set._exact.MatchAll<TCase, TLine>(arena, input, ref collector);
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

#if NET10_0_OR_GREATER
    /// <summary>
    /// Invokes <paramref name="visitor"/> for every matching entry for UTF-8 <paramref name="utf8Input"/>
    /// with zero heap allocation and early-exit support.
    /// </summary>
    public void MatchAll<TVisitor>(scoped ReadOnlySpan<byte> utf8Input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor<TValue>, allows ref struct
    {
        var adapter = new ValueMatchVisitorAdapter<TValue, TVisitor>(_values, visitor);
        _inner.MatchAll(utf8Input, ref adapter);
        visitor = adapter.Inner;
    }

    /// <summary>
    /// Invokes <paramref name="visitor"/> for every matching entry for <paramref name="input"/>
    /// with zero heap allocation and early-exit support.
    /// </summary>
    public void MatchAll<TVisitor>(scoped ReadOnlySpan<char> input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor<TValue>, allows ref struct
    {
        var adapter = new ValueMatchVisitorAdapter<TValue, TVisitor>(_values, visitor);
        _inner.MatchAll(input, ref adapter);
        visitor = adapter.Inner;
    }

    /// <summary>
    /// Invokes <paramref name="visitor"/> for every matching entry for <paramref name="input"/>
    /// with zero heap allocation and early-exit support.
    /// </summary>
    public void MatchAll<TVisitor>(string input, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor<TValue>, allows ref struct
    {
        WildcardSet.ThrowIfNull(input, nameof(input));
        MatchAll(input.AsSpan(), ref visitor);
    }
#endif
}

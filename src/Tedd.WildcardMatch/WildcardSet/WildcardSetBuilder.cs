using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Tedd;

/// <summary>
/// Streaming builder that stages UTF-8 patterns directly into chunked byte[] slabs
/// (zero per-pattern string allocations) before compiling an immutable <see cref="WildcardSet"/>.
/// </summary>
public sealed class WildcardSetBuilder
{
    private readonly struct StagedPattern
    {
        internal readonly uint Addr;
        internal readonly int Length;

        internal StagedPattern(uint addr, int length)
        {
            Addr = addr;
            Length = length;
        }
    }

    private struct PooledList<T>
    {
        private T[]? _array;
        internal int Count;

        internal PooledList(int initialCapacity)
        {
            _array = initialCapacity > 0 ? ArrayPool<T>.Shared.Rent(initialCapacity) : null;
            Count = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void Add(T item)
        {
            T[]? arr = _array;
            int c = Count;
            if (arr == null || (uint)c >= (uint)arr.Length)
                Grow(c);
            _array![c] = item;
            Count = c + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Grow(int currentCount)
        {
            int nextCap = _array == null ? 64 : _array.Length * 2;
            if (nextCap <= currentCount) nextCap = currentCount + 64;
            T[] next = ArrayPool<T>.Shared.Rent(nextCap);
            if (_array != null)
            {
                Array.Copy(_array, 0, next, 0, currentCount);
                ArrayPool<T>.Shared.Return(_array);
            }
            _array = next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ReadOnlySpan<T> AsSpan() => _array == null ? ReadOnlySpan<T>.Empty : _array.AsSpan(0, Count);

        internal readonly T[]? RawArray => _array;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ref T ItemRef(int index) => ref _array![index];

        internal void Dispose()
        {
            if (_array != null)
            {
                ArrayPool<T>.Shared.Return(_array);
                _array = null;
            }
            Count = 0;
        }
    }

    private struct ChunkBucket
    {
        internal PooledList<(uint SrcAddr, int Length, int PatternId)> Exact;
        internal PooledList<RadixIndex.BuildItem> Prefix;
        internal PooledList<RadixIndex.BuildItem> Suffix;
        internal PooledList<(uint SrcAddr, int PrefixOffset, int PrefixLen, int SuffixOffset, int SuffixLen, int PatternId)> PrefixSuffix;
        internal PooledList<(uint SrcAddr, int Length, int PatternId, int MinLength)> General;
        internal List<(int PatternId, WildcardMatch Matcher)>? UnicodeFallback;
        internal int PatternCount;
        internal long ExactBytes;
        internal long PrefixBytes;
        internal long SuffixBytes;
        internal long GeneralBytes;
        internal bool AnyContainsLf;

        internal void Dispose()
        {
            Exact.Dispose();
            Prefix.Dispose();
            Suffix.Dispose();
            PrefixSuffix.Dispose();
            General.Dispose();
        }
    }

#if NET10_0_OR_GREATER
    private static readonly SearchValues<byte> s_specialBytes = SearchValues.Create("*?\n"u8);
#endif

    private readonly WildcardOptions _options;
    private readonly SlabArenaWriter _staging = new SlabArenaWriter();
    private readonly List<StagedPattern> _staged = new List<StagedPattern>();

    /// <summary>Creates a new builder using the specified <see cref="WildcardOptions"/>.</summary>
    public WildcardSetBuilder(WildcardOptions options = WildcardOptions.None)
    {
        WildcardEngine.ValidateOptions(options);
        _options = options;
    }

    /// <summary>Number of patterns currently staged in this builder.</summary>
    public int Count => _staged.Count;

    /// <summary>Options configured for the compiled set.</summary>
    public WildcardOptions Options => _options;

    /// <summary>Stages a single UTF-16 pattern string and returns its assigned pattern ID (0..Count-1).</summary>
    public int Add(string pattern)
    {
        WildcardSet.ThrowIfNull(pattern, nameof(pattern));
        return Add(pattern.AsSpan());
    }

    /// <summary>Stages a single UTF-16 pattern span and returns its assigned pattern ID (0..Count-1).</summary>
    public int Add(ReadOnlySpan<char> pattern)
    {
        if (pattern.IsEmpty)
            return Add(ReadOnlySpan<byte>.Empty);

        int maxBytes = Encoding.UTF8.GetMaxByteCount(pattern.Length);
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 512
            ? stackalloc byte[maxBytes]
            : (rented = ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan(0, maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(pattern, buf);
            return Add(buf.Slice(0, written));
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Stages a single UTF-8 pattern span and returns its assigned pattern ID (0..Count-1).</summary>
    public int Add(ReadOnlySpan<byte> utf8Pattern)
    {
        int id = _staged.Count;
        uint addr = utf8Pattern.IsEmpty ? SlabArena.NullAddress : _staging.WriteBytes(utf8Pattern);
        _staged.Add(new StagedPattern(addr, utf8Pattern.Length));
        return id;
    }

    /// <summary>
    /// Stages all patterns from a delimited UTF-8 buffer (e.g. '\n' or '\0' terminated).
    /// A final trailing pattern without a trailing delimiter is also added if non-empty.
    /// When <paramref name="delimiter"/> is '\n', a preceding '\r' (CRLF) is trimmed.
    /// </summary>
    /// <returns>The number of patterns added.</returns>
    public int AddDelimited(ReadOnlySpan<byte> utf8Patterns, byte delimiter = (byte)'\n')
    {
        int added = AddDelimited(utf8Patterns, delimiter, out int consumed);
        if (consumed < utf8Patterns.Length)
        {
            ReadOnlySpan<byte> tail = utf8Patterns.Slice(consumed);
            if (delimiter == (byte)'\n' && tail.Length > 0 && tail[tail.Length - 1] == (byte)'\r')
                tail = tail.Slice(0, tail.Length - 1);
            Add(tail);
            added++;
        }
        return added;
    }

    /// <summary>
    /// Streaming overload: stages every complete <paramref name="delimiter"/>-terminated pattern
    /// and outputs <paramref name="bytesConsumed"/> so the caller can carry any partial trailing
    /// pattern into the next read buffer.
    /// </summary>
    /// <returns>The number of complete patterns added.</returns>
    public int AddDelimited(ReadOnlySpan<byte> utf8Patterns, byte delimiter, out int bytesConsumed)
    {
        int added = 0;
        int offset = 0;
        bool trimCr = delimiter == (byte)'\n';

        while (offset < utf8Patterns.Length)
        {
            int rel = utf8Patterns.Slice(offset).IndexOf(delimiter);
            if (rel < 0) break;

            ReadOnlySpan<byte> slice = utf8Patterns.Slice(offset, rel);
            if (trimCr && slice.Length > 0 && slice[slice.Length - 1] == (byte)'\r')
                slice = slice.Slice(0, slice.Length - 1);

            Add(slice);
            added++;
            offset += rel + 1;
        }

        bytesConsumed = offset;
        return added;
    }

    /// <summary>Stages a sequence of pattern strings.</summary>
    public void AddRange(IEnumerable<string> patterns)
    {
        WildcardSet.ThrowIfNull(patterns, nameof(patterns));
        foreach (string pattern in patterns)
            Add(pattern);
    }

    /// <summary>Stages a span of pattern strings.</summary>
    public void AddRange(ReadOnlySpan<string> patterns)
    {
        for (int i = 0; i < patterns.Length; i++)
            Add(patterns[i]);
    }

    /// <summary>
    /// Zero-staging fast path for <see cref="WildcardSet.CreateDelimited"/>: classifies and compiles
    /// directly from the caller's contiguous UTF-8 buffer without copying into staging slabs.
    /// </summary>
    internal static unsafe WildcardSet CompileDelimited(ReadOnlySpan<byte> utf8Patterns, byte delimiter, WildcardOptions options)
    {
        WildcardEngine.ValidateOptions(options);
        if (utf8Patterns.IsEmpty)
            return WildcardSet.CreateEmpty(options);

        fixed (byte* flatPtr = &MemoryMarshal.GetReference(utf8Patterns))
        {
            int totalLen = utf8Patterns.Length;
            if (totalLen >= 65536 && Environment.ProcessorCount > 1)
            {
                return CompileDelimitedParallel(flatPtr, totalLen, delimiter, options);
            }

            // Estimate pattern count (assume ~16 bytes/pattern minimum to avoid initial resizes)
            int estCount = Math.Max(64, totalLen >> 4);
            var slices = new PooledList<StagedPattern>(estCount);
            try
            {
                int offset = 0;
                bool trimCr = delimiter == (byte)'\n';

                while (offset < totalLen)
                {
                    int rel = utf8Patterns.Slice(offset).IndexOf(delimiter);
                    if (rel < 0)
                    {
                        int tailLen = totalLen - offset;
                        if (trimCr && tailLen > 0 && utf8Patterns[totalLen - 1] == (byte)'\r')
                            tailLen--;
                        slices.Add(new StagedPattern((uint)offset, tailLen));
                        break;
                    }

                    int sliceLen = rel;
                    if (trimCr && sliceLen > 0 && utf8Patterns[offset + sliceLen - 1] == (byte)'\r')
                        sliceLen--;

                    slices.Add(new StagedPattern((uint)offset, sliceLen));
                    offset += rel + 1;
                }

                return CompileFromSource(new PatternSource(flatPtr, totalLen), slices.AsSpan(), options);
            }
            finally
            {
                slices.Dispose();
            }
        }
    }

    private static unsafe WildcardSet CompileDelimitedParallel(byte* flatPtr, int totalLen, byte delimiter, WildcardOptions options)
    {
        int caseBehavior = WildcardEngine.GetCaseBehavior(options);
        bool singleline = (options & WildcardOptions.Singleline) != 0;
        bool rareOptions = ((int)options & 0x802) != 0;
        bool canUseAsciiIgnoreCase = (caseBehavior == 1 || caseBehavior == 2) && !rareOptions;
        bool canUseFastBuckets = !rareOptions && (caseBehavior == 0 || canUseAsciiIgnoreCase);
        bool foldAscii = canUseAsciiIgnoreCase;
        bool trimCr = delimiter == (byte)'\n';

        int maxChunks = Math.Min(Environment.ProcessorCount, 16);
        var chunkStarts = new int[maxChunks + 1];
        int actualChunks = 0;
        chunkStarts[0] = 0;
        int targetChunkBytes = totalLen / maxChunks;

        for (int c = 1; c < maxChunks; c++)
        {
            int pos = Math.Max(chunkStarts[actualChunks], c * targetChunkBytes);
            if (pos >= totalLen) break;
            int rel = new ReadOnlySpan<byte>(flatPtr + pos, totalLen - pos).IndexOf(delimiter);
            if (rel < 0) break;
            int nextStart = pos + rel + 1;
            if (nextStart >= totalLen) break;
            if (nextStart > chunkStarts[actualChunks])
            {
                actualChunks++;
                chunkStarts[actualChunks] = nextStart;
            }
        }
        actualChunks++;
        chunkStarts[actualChunks] = totalLen;

        var chunks = new ChunkBucket[actualChunks];
        nint flatAddr = (nint)flatPtr;

        try
        {
            // Parallel Pass 1: fused delimiter scan + pattern classification per chunk (zero locks, zero intermediate StagedPattern[]).
            Parallel.For(0, actualChunks, c =>
            {
                byte* pBuf = (byte*)flatAddr;
                int start = chunkStarts[c];
                int end = chunkStarts[c + 1];
                int estPatterns = Math.Max(32, (end - start) >> 5);
                var bucket = new ChunkBucket
                {
                    Exact = new PooledList<(uint, int, int)>(estPatterns),
                    Prefix = new PooledList<RadixIndex.BuildItem>(estPatterns),
                    Suffix = new PooledList<RadixIndex.BuildItem>(estPatterns),
                    PrefixSuffix = new PooledList<(uint, int, int, int, int, int)>(Math.Max(16, estPatterns >> 2)),
                    General = new PooledList<(uint, int, int, int)>(Math.Max(16, estPatterns >> 2))
                };

                int offset = start;
                int localId = 0;
                bool chunkIsAscii = caseBehavior == 0 || IsAsciiFast(new ReadOnlySpan<byte>(pBuf + start, end - start));
                bool cannotContainLf = delimiter == (byte)'\n';

                while (offset < end)
                {
                    ReadOnlySpan<byte> rem = new ReadOnlySpan<byte>(pBuf + offset, end - offset);
                    int rel = rem.IndexOf(delimiter);
                    int sliceLen;
                    int nextOffset;
                    if (rel < 0)
                    {
                        sliceLen = end - offset;
                        nextOffset = end;
                    }
                    else
                    {
                        sliceLen = rel;
                        nextOffset = offset + rel + 1;
                    }

                    if (trimCr && sliceLen > 0 && pBuf[offset + sliceLen - 1] == (byte)'\r')
                        sliceLen--;

                    ReadOnlySpan<byte> raw = sliceLen == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(pBuf + offset, sliceLen);
                    ClassifyPattern(raw, (uint)offset, localId, caseBehavior, canUseFastBuckets, chunkIsAscii, cannotContainLf, options, ref bucket);
                    localId++;
                    offset = nextOffset;
                }

                bucket.PatternCount = localId;
                chunks[c] = bucket;
            });

            return MergeAndBuildParallelChunks(new PatternSource(flatPtr, totalLen), chunks, options, singleline, foldAscii);
        }
        finally
        {
            for (int c = 0; c < actualChunks; c++)
                chunks[c].Dispose();
        }
    }

    /// <summary>
    /// Fast path for <see cref="WildcardSet.Create(ReadOnlySpan{string}, WildcardOptions)"/>:
    /// transcodes all strings once into a single pooled UTF-8 buffer and compiles directly.
    /// </summary>
    internal static unsafe WildcardSet CompileStrings(ReadOnlySpan<string> patterns, WildcardOptions options)
    {
        WildcardEngine.ValidateOptions(options);
        int count = patterns.Length;
        if (count == 0)
            return WildcardSet.CreateEmpty(options);

        // First validate non-null and compute exact UTF-16 char total.
        long totalChars = 0;
        for (int i = 0; i < count; i++)
        {
            string p = patterns[i];
            WildcardSet.ThrowIfNull(p, nameof(patterns));
            totalChars += p.Length;
        }

        if (count >= 4096 && Environment.ProcessorCount > 1 && totalChars <= (int.MaxValue / 3))
        {
            return CompileStringsParallel(patterns, (int)totalChars, options);
        }

        // Fast path: most patterns are ASCII (1 byte/char); reserve extra headroom or grow if non-ASCII.
        int initialBufSize = (int)Math.Min(int.MaxValue - 16, Math.Max(256L, totalChars + 64));
        byte[] flatBuf = ArrayPool<byte>.Shared.Rent(initialBufSize);
        StagedPattern[] slices = ArrayPool<StagedPattern>.Shared.Rent(count);

        try
        {
            int pos = 0;
            for (int i = 0; i < count; i++)
            {
                string p = patterns[i];
                int charLen = p.Length;
                if (charLen == 0)
                {
                    slices[i] = new StagedPattern(0, 0);
                    continue;
                }

                int maxBytes = charLen * 3;
                if (pos + maxBytes > flatBuf.Length)
                {
                    int needed = pos + maxBytes;
                    int nextSize = flatBuf.Length;
                    while (nextSize < needed) nextSize = Math.Min(int.MaxValue - 16, nextSize * 2);
                    byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                    Buffer.BlockCopy(flatBuf, 0, grown, 0, pos);
                    ArrayPool<byte>.Shared.Return(flatBuf);
                    flatBuf = grown;
                }

                int written;
#if NET10_0_OR_GREATER
                if (System.Text.Ascii.FromUtf16(p.AsSpan(), flatBuf.AsSpan(pos, charLen), out written) != OperationStatus.Done)
                    written = Encoding.UTF8.GetBytes(p.AsSpan(), flatBuf.AsSpan(pos));
#else
                written = Encoding.UTF8.GetBytes(p.AsSpan(), flatBuf.AsSpan(pos));
#endif
                slices[i] = new StagedPattern((uint)pos, written);
                pos += written;
            }

            fixed (byte* flatPtr = flatBuf)
            {
                return CompileFromSource(new PatternSource(flatPtr, pos), slices.AsSpan(0, count), options);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(flatBuf);
            ArrayPool<StagedPattern>.Shared.Return(slices);
        }
    }

    private static unsafe WildcardSet CompileStringsParallel(ReadOnlySpan<string> patterns, int totalChars, WildcardOptions options)
    {
        int count = patterns.Length;
        int caseBehavior = WildcardEngine.GetCaseBehavior(options);
        bool singleline = (options & WildcardOptions.Singleline) != 0;
        bool rareOptions = ((int)options & 0x802) != 0;
        bool canUseAsciiIgnoreCase = (caseBehavior == 1 || caseBehavior == 2) && !rareOptions;
        bool canUseFastBuckets = !rareOptions && (caseBehavior == 0 || canUseAsciiIgnoreCase);
        bool foldAscii = canUseAsciiIgnoreCase;

        int numChunks = Math.Min(Environment.ProcessorCount, 16);
        int chunkSize = (count + numChunks - 1) / numChunks;
        int actualChunks = (count + chunkSize - 1) / chunkSize;

        // Pre-allocate worst-case 3 bytes/char only if needed? Better: allocate totalChars * 3 / 2?
        // Actually each chunk gets a disjoint slice of flatBuf sized by its own exact char count * 3 (or 1x with fallback).
        // Compute exact char totals per chunk in < 0.05 ms so every chunk writes to its own disjoint region of flatBuf!
        var chunkCharOffsets = new int[actualChunks + 1];
        int runningChars = 0;
        for (int c = 0; c < actualChunks; c++)
        {
            chunkCharOffsets[c] = runningChars;
            int s = c * chunkSize;
            int e = Math.Min(count, s + chunkSize);
            int sum = 0;
            for (int i = s; i < e; i++) sum += patterns[i].Length;
            runningChars += sum * 3;
        }
        chunkCharOffsets[actualChunks] = runningChars;

        byte[] flatBuf = ArrayPool<byte>.Shared.Rent(Math.Max(256, runningChars));
        string[] patCopy = ArrayPool<string>.Shared.Rent(count);
        patterns.CopyTo(patCopy);
        var chunks = new ChunkBucket[actualChunks];

        try
        {
            fixed (byte* flatPtr = flatBuf)
            {
                nint flatAddr = (nint)flatPtr;
                Parallel.For(0, actualChunks, c =>
                {
                    int s = c * chunkSize;
                    int e = Math.Min(count, s + chunkSize);
                    int n = e - s;
                    int est = Math.Max(32, n >> 2);
                    var bucket = new ChunkBucket
                    {
                        Exact = new PooledList<(uint, int, int)>(est),
                        Prefix = new PooledList<RadixIndex.BuildItem>(est),
                        Suffix = new PooledList<RadixIndex.BuildItem>(est),
                        PrefixSuffix = new PooledList<(uint, int, int, int, int, int)>(0),
                        General = new PooledList<(uint, int, int, int)>(0)
                    };

                    int pos = chunkCharOffsets[c];
                    byte* pBuf = (byte*)flatAddr;
                    for (int i = 0; i < n; i++)
                    {
                        string p = patCopy[s + i];
                        int charLen = p.Length;
                        int written = 0;
                        bool knownAscii = true;
                        if (charLen > 0)
                        {
#if NET10_0_OR_GREATER
                            if (System.Text.Ascii.FromUtf16(p.AsSpan(), new Span<byte>(pBuf + pos, charLen), out written) != OperationStatus.Done)
                            {
                                written = Encoding.UTF8.GetBytes(p.AsSpan(), new Span<byte>(pBuf + pos, charLen * 3));
                                knownAscii = false;
                            }
#else
                            written = Encoding.UTF8.GetBytes(p.AsSpan(), new Span<byte>(pBuf + pos, charLen * 3));
                            knownAscii = caseBehavior == 0;
#endif
                        }
                        ReadOnlySpan<byte> raw = written == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(pBuf + pos, written);
                        ClassifyPattern(raw, (uint)pos, i, caseBehavior, canUseFastBuckets, knownAscii, cannotContainLf: false, options, ref bucket);
                        pos += written;
                    }

                    bucket.PatternCount = n;
                    chunks[c] = bucket;
                });

                return MergeAndBuildParallelChunks(new PatternSource(flatPtr, runningChars), chunks, options, singleline, foldAscii);
            }
        }
        finally
        {
            for (int c = 0; c < actualChunks; c++)
                chunks[c].Dispose();
            ArrayPool<byte>.Shared.Return(flatBuf);
            ArrayPool<string>.Shared.Return(patCopy, clearArray: true);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClassifyPattern(
        ReadOnlySpan<byte> raw,
        uint srcAddr,
        int localId,
        int caseBehavior,
        bool canUseFastBuckets,
        bool knownAscii,
        bool cannotContainLf,
        WildcardOptions options,
        ref ChunkBucket bucket)
    {
        if (!canUseFastBuckets || (caseBehavior != 0 && !knownAscii && !IsAsciiFast(raw)))
        {
            if (!cannotContainLf && raw.IndexOf((byte)'\n') >= 0) bucket.AnyContainsLf = true;
            bucket.UnicodeFallback ??= new List<(int, WildcardMatch)>();
            string decoded = raw.IsEmpty ? string.Empty : Encoding.UTF8.GetString(raw);
            bucket.UnicodeFallback.Add((localId, new WildcardMatch(decoded, options)));
            return;
        }

        int firstWild;
        if (cannotContainLf)
        {
            firstWild = raw.IndexOfAny((byte)'*', (byte)'?');
            if (firstWild < 0)
            {
                bucket.Exact.Add((srcAddr, raw.Length, localId));
                bucket.ExactBytes += raw.Length;
                return;
            }
        }
        else
        {
#if NET10_0_OR_GREATER
            int firstSpecial = raw.IndexOfAny(s_specialBytes);
            if (firstSpecial < 0)
            {
                bucket.Exact.Add((srcAddr, raw.Length, localId));
                bucket.ExactBytes += raw.Length;
                return;
            }

            if (raw[firstSpecial] == (byte)'\n')
            {
                bucket.AnyContainsLf = true;
                firstWild = raw.Slice(firstSpecial + 1).IndexOfAny((byte)'*', (byte)'?');
                if (firstWild < 0)
                {
                    bucket.Exact.Add((srcAddr, raw.Length, localId));
                    bucket.ExactBytes += raw.Length;
                    return;
                }
                firstWild += firstSpecial + 1;
            }
            else
            {
                firstWild = firstSpecial;
                if (!bucket.AnyContainsLf && raw.Slice(firstSpecial + 1).IndexOf((byte)'\n') >= 0)
                    bucket.AnyContainsLf = true;
            }
#else
            if (!bucket.AnyContainsLf && raw.IndexOf((byte)'\n') >= 0) bucket.AnyContainsLf = true;
            firstWild = raw.IndexOfAny((byte)'*', (byte)'?');
            if (firstWild < 0)
            {
                bucket.Exact.Add((srcAddr, raw.Length, localId));
                bucket.ExactBytes += raw.Length;
                return;
            }
#endif
        }

        bool hasQuestion = raw[firstWild] == (byte)'?' || raw.Slice(firstWild + 1).IndexOf((byte)'?') >= 0;
        if (!hasQuestion)
        {
            int firstNonStar = firstWild == 0 ? 1 : 0;
            if (firstWild == 0)
            {
                while (firstNonStar < raw.Length && raw[firstNonStar] == (byte)'*') firstNonStar++;
            }
            if (firstNonStar == raw.Length)
            {
                bucket.General.Add((srcAddr, raw.Length, localId, 0));
                bucket.GeneralBytes += raw.Length;
                return;
            }

            int lastNonStar = raw.Length - 1;
            while (lastNonStar >= 0 && raw[lastNonStar] == (byte)'*') lastNonStar--;

            int coreLen = lastNonStar - firstNonStar + 1;
            ReadOnlySpan<byte> core = raw.Slice(firstNonStar, coreLen);
            int interiorStar = firstWild > firstNonStar && firstWild <= lastNonStar
                ? firstWild - firstNonStar
                : core.IndexOf((byte)'*');

            if (interiorStar < 0)
            {
                bool leadingStar = firstNonStar > 0;
                bool trailingStar = lastNonStar < raw.Length - 1;
                if (leadingStar && !trailingStar)
                {
                    bucket.Suffix.Add(new RadixIndex.BuildItem(srcAddr, firstNonStar, coreLen, localId));
                    bucket.SuffixBytes += coreLen;
                    return;
                }
                if (!leadingStar && trailingStar)
                {
                    bucket.Prefix.Add(new RadixIndex.BuildItem(srcAddr, firstNonStar, coreLen, localId));
                    bucket.PrefixBytes += coreLen;
                    return;
                }
            }
            else if (firstNonStar == 0 && lastNonStar == raw.Length - 1)
            {
                int starEnd = interiorStar + 1;
                while (starEnd < coreLen && core[starEnd] == (byte)'*') starEnd++;
                ReadOnlySpan<byte> suffixPart = core.Slice(starEnd);
                if (suffixPart.IndexOf((byte)'*') < 0)
                {
                    bucket.PrefixSuffix.Add((srcAddr, 0, interiorStar, starEnd, suffixPart.Length, localId));
                    bucket.PrefixBytes += interiorStar;
                    bucket.SuffixBytes += suffixPart.Length;
                    return;
                }
            }
        }

        int minLen = ComputeMinByteLength(raw);
        bucket.General.Add((srcAddr, raw.Length, localId, minLen));
        bucket.GeneralBytes += raw.Length;
    }

    private static WildcardSet MergeAndBuildParallelChunks(
        PatternSource source,
        ChunkBucket[] chunks,
        WildcardOptions options,
        bool singleline,
        bool foldAscii)
    {
        int numChunks = chunks.Length;
        var baseIds = new int[numChunks];
        var exactOffs = new int[numChunks];
        var prefixOffs = new int[numChunks];
        var suffixOffs = new int[numChunks];
        var psOffs = new int[numChunks];
        var genOffs = new int[numChunks];

        int totalCount = 0;
        int totalExact = 0, totalPrefix = 0, totalSuffix = 0, totalPs = 0, totalGen = 0;
        long exactBytes = 0, prefixBytes = 0, suffixBytes = 0, generalBytes = 0;
        bool anyContainsLf = false;
        List<(int PatternId, WildcardMatch Matcher)>? unicodeFallback = null;

        for (int c = 0; c < numChunks; c++)
        {
            ref readonly ChunkBucket b = ref chunks[c];
            baseIds[c] = totalCount;
            exactOffs[c] = totalExact;
            prefixOffs[c] = totalPrefix;
            suffixOffs[c] = totalSuffix;
            psOffs[c] = totalPs;
            genOffs[c] = totalGen;

            totalCount += b.PatternCount;
            totalExact += b.Exact.Count;
            totalPrefix += b.Prefix.Count;
            totalSuffix += b.Suffix.Count;
            totalPs += b.PrefixSuffix.Count;
            totalGen += b.General.Count;

            exactBytes += b.ExactBytes;
            prefixBytes += b.PrefixBytes;
            suffixBytes += b.SuffixBytes;
            generalBytes += b.GeneralBytes;
            if (b.AnyContainsLf) anyContainsLf = true;

            if (b.UnicodeFallback != null)
            {
                unicodeFallback ??= new List<(int, WildcardMatch)>();
                int baseId = baseIds[c];
                for (int i = 0; i < b.UnicodeFallback.Count; i++)
                {
                    var (lid, m) = b.UnicodeFallback[i];
                    unicodeFallback.Add((baseId + lid, m));
                }
            }
        }

        if (totalCount == 0)
            return WildcardSet.CreateEmpty(options);

        (uint SrcAddr, int Length, int PatternId)[]? exactArr = totalExact > 0 ? ArrayPool<(uint, int, int)>.Shared.Rent(totalExact) : null;
        RadixIndex.BuildItem[]? prefixArr = (totalPrefix + totalPs) > 0 ? ArrayPool<RadixIndex.BuildItem>.Shared.Rent(totalPrefix + totalPs) : null;
        RadixIndex.BuildItem[]? suffixArr = (totalSuffix + totalPs) > 0 ? ArrayPool<RadixIndex.BuildItem>.Shared.Rent(totalSuffix + totalPs) : null;
        (uint SrcAddr, int PrefixOffset, int PrefixLen, int SuffixOffset, int SuffixLen, int PatternId)[]? psArr = totalPs > 0 ? ArrayPool<(uint, int, int, int, int, int)>.Shared.Rent(totalPs) : null;
        (uint SrcAddr, int Length, int PatternId, int MinLength)[]? genPendingArr = totalGen > 0 ? ArrayPool<(uint, int, int, int)>.Shared.Rent(totalGen) : null;
        GeneralPatternIndex.BuildItem[]? genItemsArr = totalGen > 0 ? ArrayPool<GeneralPatternIndex.BuildItem>.Shared.Rent(totalGen) : null;
        int[]? bigramFreq = null;
        int[]? unigramFreq = null;

        try
        {
            // Parallel merge & PatternId fixup across chunks.
            Parallel.For(0, numChunks, c =>
            {
                ref readonly ChunkBucket b = ref chunks[c];
                int baseId = baseIds[c];

                if (b.Exact.Count > 0)
                {
                    var src = b.Exact.RawArray!;
                    int dstOff = exactOffs[c];
                    for (int i = 0; i < b.Exact.Count; i++)
                    {
                        var item = src[i];
                        exactArr![dstOff + i] = (item.SrcAddr, item.Length, baseId + item.PatternId);
                    }
                }

                if (b.Prefix.Count > 0)
                {
                    var src = b.Prefix.RawArray!;
                    int dstOff = prefixOffs[c];
                    for (int i = 0; i < b.Prefix.Count; i++)
                    {
                        var item = src[i];
                        prefixArr![dstOff + i] = new RadixIndex.BuildItem(item.SrcAddr, item.SrcOffset, item.Length, baseId + item.PatternId);
                    }
                }

                if (b.Suffix.Count > 0)
                {
                    var src = b.Suffix.RawArray!;
                    int dstOff = suffixOffs[c];
                    for (int i = 0; i < b.Suffix.Count; i++)
                    {
                        var item = src[i];
                        suffixArr![dstOff + i] = new RadixIndex.BuildItem(item.SrcAddr, item.SrcOffset, item.Length, baseId + item.PatternId);
                    }
                }

                if (b.PrefixSuffix.Count > 0)
                {
                    var src = b.PrefixSuffix.RawArray!;
                    int dstOff = psOffs[c];
                    for (int i = 0; i < b.PrefixSuffix.Count; i++)
                    {
                        var item = src[i];
                        psArr![dstOff + i] = (item.SrcAddr, item.PrefixOffset, item.PrefixLen, item.SuffixOffset, item.SuffixLen, baseId + item.PatternId);
                    }
                }

                if (b.General.Count > 0)
                {
                    var src = b.General.RawArray!;
                    int dstOff = genOffs[c];
                    for (int i = 0; i < b.General.Count; i++)
                    {
                        var item = src[i];
                        genPendingArr![dstOff + i] = (item.SrcAddr, item.Length, baseId + item.PatternId, item.MinLength);
                    }
                }
            });

            // Sample frequencies ONLY from PrefixSuffix and General (only when needed).
            if (totalPs > 0)
            {
                int stride = totalPs > 2048 ? ((totalPs >> 11) | 1) : 1;
                for (int i = 0; i < totalPs; i += stride)
                {
                    var (srcAddr, pOff, pLen, sOff, sLen, _) = psArr![i];
                    RecordFrequencies(source.GetSpan(srcAddr, pOff, pLen), foldAscii, ref bigramFreq, ref unigramFreq);
                    RecordFrequencies(source.GetSpan(srcAddr, sOff, sLen), foldAscii, ref bigramFreq, ref unigramFreq);
                }

                if (totalPs >= 2048)
                {
                    bool[] routeToPrefix = ArrayPool<bool>.Shared.Rent(totalPs);
                    try
                    {
                        int[]? bf = bigramFreq;
                        int[]? uf = unigramFreq;
                        Parallel.For(0, totalPs, i =>
                        {
                            var (srcAddr, pOff, pLen, sOff, sLen, _) = psArr![i];
                            long pScore = ScoreSelectivity(source.GetSpan(srcAddr, pOff, pLen), foldAscii, bf, uf);
                            long sScore = ScoreSelectivity(source.GetSpan(srcAddr, sOff, sLen), foldAscii, bf, uf);
                            routeToPrefix[i] = pScore < sScore || (pScore == sScore && pLen > sLen);
                        });

                        for (int i = 0; i < totalPs; i++)
                        {
                            var (srcAddr, pOff, pLen, sOff, sLen, pid) = psArr![i];
                            if (routeToPrefix[i])
                                prefixArr![totalPrefix++] = new RadixIndex.BuildItem(srcAddr, pOff, pLen, pid, srcAddr, sOff, sLen);
                            else
                                suffixArr![totalSuffix++] = new RadixIndex.BuildItem(srcAddr, sOff, sLen, pid, srcAddr, pOff, pLen);
                        }
                    }
                    finally
                    {
                        ArrayPool<bool>.Shared.Return(routeToPrefix);
                    }
                }
                else
                {
                    for (int i = 0; i < totalPs; i++)
                    {
                        var (srcAddr, pOff, pLen, sOff, sLen, pid) = psArr![i];
                        ReadOnlySpan<byte> pSpan = source.GetSpan(srcAddr, pOff, pLen);
                        ReadOnlySpan<byte> sSpan = source.GetSpan(srcAddr, sOff, sLen);

                        long pScore = ScoreSelectivity(pSpan, foldAscii, bigramFreq, unigramFreq);
                        long sScore = ScoreSelectivity(sSpan, foldAscii, bigramFreq, unigramFreq);

                        if (pScore < sScore || (pScore == sScore && pLen > sLen))
                            prefixArr![totalPrefix++] = new RadixIndex.BuildItem(srcAddr, pOff, pLen, pid, srcAddr, sOff, sLen);
                        else
                            suffixArr![totalSuffix++] = new RadixIndex.BuildItem(srcAddr, sOff, sLen, pid, srcAddr, pOff, pLen);
                    }
                }
            }

            if (totalGen > 0)
            {
                // GeneralPatternIndex uses 4-byte quadgrams for any pattern with a >=4-byte literal run,
                // so SelectRarestAnchor (2-byte/1-byte fallback) can short-circuit immediately on any >=4-byte run!
                int numGenChunks = Math.Min(Environment.ProcessorCount, Math.Max(2, (totalGen + 511) >> 9));
                int genChunkSize = (totalGen + numGenChunks - 1) / numGenChunks;
                int actualGenChunks = (totalGen + genChunkSize - 1) / genChunkSize;
                int[]? bf = bigramFreq;
                int[]? uf = unigramFreq;

                Parallel.For(0, actualGenChunks, c =>
                {
                    int s = c * genChunkSize;
                    int e = Math.Min(totalGen, s + genChunkSize);
                    for (int i = s; i < e; i++)
                    {
                        var (srcAddr, len, pid, minLen) = genPendingArr![i];
                        ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, 0, len);
                        if (HasFourByteLiteralRun(raw))
                        {
                            genItemsArr![i] = new GeneralPatternIndex.BuildItem(srcAddr, len, pid, minLen, 0, 0, 0);
                        }
                        else
                        {
                            SelectRarestAnchor(raw, foldAscii, bf, uf, out byte anchorLen, out byte a0, out byte a1);
                            genItemsArr![i] = new GeneralPatternIndex.BuildItem(srcAddr, len, pid, minLen, anchorLen, a0, a1);
                        }
                    }
                });
            }

            int remainingSuffix = totalSuffix;
            ExactHashIndex.BuildItem[]? exactBuildArr = null;
            int exactBuildCount = 0;
            byte suffixDelim = 0;
            bool hasDelimSuffix = false;

            if (totalSuffix >= 64 && TryDetectSuffixDelimiter(source, suffixArr.AsSpan(0, totalSuffix), out suffixDelim))
            {
                exactBuildArr = ArrayPool<ExactHashIndex.BuildItem>.Shared.Rent(totalExact + totalSuffix);
                for (int i = 0; i < totalExact; i++)
                {
                    var (srcAddr, len, pid) = exactArr![i];
                    exactBuildArr[exactBuildCount++] = new ExactHashIndex.BuildItem(srcAddr, 0, len, pid, 0);
                }

                int writeSuffix = 0;
                for (int i = 0; i < totalSuffix; i++)
                {
                    RadixIndex.BuildItem item = suffixArr![i];
                    if (item.OtherLength == 0 && item.Length >= 2 && source.GetSpan(item.SrcAddr, item.SrcOffset, 1)[0] == suffixDelim)
                    {
                        exactBuildArr[exactBuildCount++] = new ExactHashIndex.BuildItem(item.SrcAddr, item.SrcOffset + 1, item.Length - 1, item.PatternId, 1);
                        hasDelimSuffix = true;
                    }
                    else
                    {
                        suffixArr[writeSuffix++] = item;
                    }
                }
                remainingSuffix = writeSuffix;
            }
            else if (totalExact > 0)
            {
                exactBuildArr = ArrayPool<ExactHashIndex.BuildItem>.Shared.Rent(totalExact);
                for (int i = 0; i < totalExact; i++)
                {
                    var (srcAddr, len, pid) = exactArr![i];
                    exactBuildArr[exactBuildCount++] = new ExactHashIndex.BuildItem(srcAddr, 0, len, pid, 0);
                }
            }

            try
            {
                bool hasExact = totalExact > 0;
                long exactAndDelimBytes = hasDelimSuffix ? (exactBytes + suffixBytes) : exactBytes;
                long estArena = exactAndDelimBytes + exactBuildCount * (hasExact && hasDelimSuffix ? 12L : 9L)
                    + generalBytes + totalGen * 5L
                    + prefixBytes + (hasDelimSuffix ? 0L : suffixBytes) + (totalPrefix + remainingSuffix) * 12L
                    + 4096L;
                int slabShift = SlabArena.ChooseSlabByteShift(estArena);
                long slabMax = 1L << slabShift;
                int initialArenaCap = estArena >= slabMax ? (int)slabMax : (int)estArena;

                var finalArenaWriter = new SlabArenaWriter(slabByteShift: slabShift, initialCapacity: initialArenaCap);

                ExactHashIndex? exactIndex = exactBuildCount > 0
                    ? ExactHashIndex.Build(finalArenaWriter, exactBuildArr.AsSpan(0, exactBuildCount), hasExact, hasDelimSuffix, suffixDelim, foldAscii, singleline, source)
                    : null;

                RadixIndex? suffixIndex = remainingSuffix > 0
                    ? RadixIndex.Build(finalArenaWriter, suffixArr.AsSpan(0, remainingSuffix), reversed: true, foldAscii, source)
                    : null;

                RadixIndex? prefixIndex = totalPrefix > 0
                    ? RadixIndex.Build(finalArenaWriter, prefixArr.AsSpan(0, totalPrefix), reversed: false, foldAscii, source)
                    : null;

                GeneralPatternIndex? generalIndex = (totalGen > 0 || (unicodeFallback != null && unicodeFallback.Count > 0))
                    ? GeneralPatternIndex.Build(finalArenaWriter, totalGen > 0 ? genItemsArr.AsSpan(0, totalGen) : ReadOnlySpan<GeneralPatternIndex.BuildItem>.Empty, unicodeFallback, options, source)
                    : null;

                SlabArena arena = finalArenaWriter.Build();

                return new WildcardSet(
                    totalCount,
                    options,
                    singleline,
                    foldAscii,
                    anyContainsLf,
                    arena,
                    exactIndex,
                    suffixIndex,
                    prefixIndex,
                    generalIndex);
            }
            finally
            {
                if (exactBuildArr != null) ArrayPool<ExactHashIndex.BuildItem>.Shared.Return(exactBuildArr);
            }
        }
        finally
        {
            if (exactArr != null) ArrayPool<(uint, int, int)>.Shared.Return(exactArr);
            if (prefixArr != null) ArrayPool<RadixIndex.BuildItem>.Shared.Return(prefixArr);
            if (suffixArr != null) ArrayPool<RadixIndex.BuildItem>.Shared.Return(suffixArr);
            if (psArr != null) ArrayPool<(uint, int, int, int, int, int)>.Shared.Return(psArr);
            if (genPendingArr != null) ArrayPool<(uint, int, int, int)>.Shared.Return(genPendingArr);
            if (genItemsArr != null) ArrayPool<GeneralPatternIndex.BuildItem>.Shared.Return(genItemsArr);
            if (bigramFreq != null) ArrayPool<int>.Shared.Return(bigramFreq);
            if (unigramFreq != null) ArrayPool<int>.Shared.Return(unigramFreq);
        }
    }

    /// <summary>
    /// Runs Pass 1 statistical analysis and Pass 2 slab packing to build an immutable,
    /// thread-safe <see cref="WildcardSet"/>.
    /// </summary>
    public WildcardSet Compile()
    {
        int count = _staged.Count;
        if (count == 0)
            return WildcardSet.CreateEmpty(_options);

        return CompileFromSource(new PatternSource(_staging), ListAsSpan(_staged), _options);
    }

    private static WildcardSet CompileFromSource(PatternSource source, ReadOnlySpan<StagedPattern> staged, WildcardOptions options)
    {
        int count = staged.Length;
        if (count == 0)
            return WildcardSet.CreateEmpty(options);

        int caseBehavior = WildcardEngine.GetCaseBehavior(options);
        bool singleline = (options & WildcardOptions.Singleline) != 0;
        bool rareOptions = ((int)options & 0x802) != 0;
        bool canUseAsciiIgnoreCase = (caseBehavior == 1 || caseBehavior == 2) && !rareOptions;
        bool canUseFastBuckets = !rareOptions && (caseBehavior == 0 || canUseAsciiIgnoreCase);
        bool foldAscii = canUseAsciiIgnoreCase;

        int initialCap = count < 64 ? count : Math.Min(count, 256);
        var exactItems = new PooledList<(uint SrcAddr, int Length, int PatternId)>(initialCap);
        var prefixItems = new PooledList<RadixIndex.BuildItem>(initialCap);
        var suffixItems = new PooledList<RadixIndex.BuildItem>(initialCap);
        var prefixSuffixPending = new PooledList<(uint SrcAddr, int PrefixOffset, int PrefixLen, int SuffixOffset, int SuffixLen, int PatternId)>(0);
        var generalPending = new PooledList<(uint SrcAddr, int Length, int PatternId, int MinLength)>(0);
        List<(int PatternId, WildcardMatch Matcher)>? unicodeFallback = null;

        int[]? bigramFreq = null;
        int[]? unigramFreq = null;
        bool anyContainsLf = false;

        // For large sets (> 4096), sample ~2048-4096 patterns for frequency statistics (statistically equivalent, ~25x faster).
        int sampleMask = count > 4096 ? (1 << (BitOpsLog2((uint)count) - 11)) - 1 : 0;

        long exactBytes = 0;
        long prefixBytes = 0;
        long suffixBytes = 0;
        long generalBytes = 0;

        try
        {
            for (int i = 0; i < count; i++)
            {
                StagedPattern sp = staged[i];
                ReadOnlySpan<byte> raw = source.GetSpan(sp.Addr, 0, sp.Length);

                if (caseBehavior != 0 && (!canUseFastBuckets || !IsAsciiFast(raw)))
                {
                    if (raw.IndexOf((byte)'\n') >= 0) anyContainsLf = true;
                    unicodeFallback ??= new List<(int, WildcardMatch)>();
                    string decoded = raw.IsEmpty ? string.Empty : Encoding.UTF8.GetString(raw);
                    unicodeFallback.Add((i, new WildcardMatch(decoded, options)));
                    continue;
                }

                if (!canUseFastBuckets)
                {
                    if (raw.IndexOf((byte)'\n') >= 0) anyContainsLf = true;
                    unicodeFallback ??= new List<(int, WildcardMatch)>();
                    string decoded = raw.IsEmpty ? string.Empty : Encoding.UTF8.GetString(raw);
                    unicodeFallback.Add((i, new WildcardMatch(decoded, options)));
                    continue;
                }

                // Single vectorized scan for '*', '?', or '\n'.
#if NET10_0_OR_GREATER
                int firstSpecial = raw.IndexOfAny(s_specialBytes);
                if (firstSpecial < 0)
                {
                    // Exact literal with no '\n'
                    exactItems.Add((sp.Addr, sp.Length, i));
                    exactBytes += sp.Length;
                    continue;
                }

                int firstWild;
                if (raw[firstSpecial] == (byte)'\n')
                {
                    anyContainsLf = true;
                    firstWild = raw.Slice(firstSpecial + 1).IndexOfAny((byte)'*', (byte)'?');
                    if (firstWild < 0)
                    {
                        exactItems.Add((sp.Addr, sp.Length, i));
                        exactBytes += sp.Length;
                        continue;
                    }
                    firstWild += firstSpecial + 1;
                }
                else
                {
                    firstWild = firstSpecial;
                    if (!anyContainsLf && raw.Slice(firstSpecial + 1).IndexOf((byte)'\n') >= 0)
                        anyContainsLf = true;
                }
#else
                if (!anyContainsLf && raw.IndexOf((byte)'\n') >= 0) anyContainsLf = true;
                int firstWild = raw.IndexOfAny((byte)'*', (byte)'?');
                if (firstWild < 0)
                {
                    exactItems.Add((sp.Addr, sp.Length, i));
                    exactBytes += sp.Length;
                    continue;
                }
#endif

                bool recordFreq = (i & sampleMask) == 0;
                bool hasQuestion = raw[firstWild] == (byte)'?' || raw.Slice(firstWild + 1).IndexOf((byte)'?') >= 0;
                if (!hasQuestion)
                {
                    int firstNonStar = firstWild == 0 ? 1 : 0;
                    if (firstWild == 0)
                    {
                        while (firstNonStar < raw.Length && raw[firstNonStar] == (byte)'*') firstNonStar++;
                    }
                    if (firstNonStar == raw.Length)
                    {
                        generalPending.Add((sp.Addr, sp.Length, i, 0));
                        generalBytes += sp.Length;
                        continue;
                    }

                    int lastNonStar = raw.Length - 1;
                    while (lastNonStar >= 0 && raw[lastNonStar] == (byte)'*') lastNonStar--;

                    int coreLen = lastNonStar - firstNonStar + 1;
                    ReadOnlySpan<byte> core = raw.Slice(firstNonStar, coreLen);
                    int interiorStar = firstWild > firstNonStar && firstWild <= lastNonStar
                        ? firstWild - firstNonStar
                        : core.IndexOf((byte)'*');

                    if (interiorStar < 0)
                    {
                        bool leadingStar = firstNonStar > 0;
                        bool trailingStar = lastNonStar < raw.Length - 1;
                        if (leadingStar && !trailingStar)
                        {
                            suffixItems.Add(new RadixIndex.BuildItem(sp.Addr, firstNonStar, coreLen, i));
                            suffixBytes += coreLen;
                            if (recordFreq) RecordFrequencies(core, foldAscii, ref bigramFreq, ref unigramFreq);
                            continue;
                        }
                        if (!leadingStar && trailingStar)
                        {
                            prefixItems.Add(new RadixIndex.BuildItem(sp.Addr, firstNonStar, coreLen, i));
                            prefixBytes += coreLen;
                            if (recordFreq) RecordFrequencies(core, foldAscii, ref bigramFreq, ref unigramFreq);
                            continue;
                        }
                        // *literal* -> falls through to General
                    }
                    else if (firstNonStar == 0 && lastNonStar == raw.Length - 1)
                    {
                        int starEnd = interiorStar + 1;
                        while (starEnd < coreLen && core[starEnd] == (byte)'*') starEnd++;
                        ReadOnlySpan<byte> suffixPart = core.Slice(starEnd);
                        if (suffixPart.IndexOf((byte)'*') < 0)
                        {
                            ReadOnlySpan<byte> prefixPart = core.Slice(0, interiorStar);
                            prefixSuffixPending.Add((sp.Addr, 0, interiorStar, starEnd, suffixPart.Length, i));
                            prefixBytes += interiorStar;
                            suffixBytes += suffixPart.Length;
                            if (recordFreq)
                            {
                                RecordFrequencies(prefixPart, foldAscii, ref bigramFreq, ref unigramFreq);
                                RecordFrequencies(suffixPart, foldAscii, ref bigramFreq, ref unigramFreq);
                            }
                            continue;
                        }
                    }
                }

                int minLen = ComputeMinByteLength(raw);
                generalPending.Add((sp.Addr, sp.Length, i, minLen));
                generalBytes += sp.Length;
                if (recordFreq) RecordLiteralRunFrequencies(raw, foldAscii, ref bigramFreq, ref unigramFreq);
            }

            // Ensure frequency tables exist if we have prefixSuffixPending or generalPending and sampling skipped them.
            if (prefixSuffixPending.Count > 0 && unigramFreq == null)
            {
                for (int i = 0; i < prefixSuffixPending.Count; i++)
                {
                    var item = prefixSuffixPending.ItemRef(i);
                    RecordFrequencies(source.GetSpan(item.SrcAddr, item.PrefixOffset, item.PrefixLen), foldAscii, ref bigramFreq, ref unigramFreq);
                    RecordFrequencies(source.GetSpan(item.SrcAddr, item.SuffixOffset, item.SuffixLen), foldAscii, ref bigramFreq, ref unigramFreq);
                }
            }

            // Route PrefixAndSuffix patterns to the statistically rarer side (lower frequency score).
            if (prefixSuffixPending.Count > 0)
            {
                ReadOnlySpan<(uint SrcAddr, int PrefixOffset, int PrefixLen, int SuffixOffset, int SuffixLen, int PatternId)> psSpan = prefixSuffixPending.AsSpan();
                for (int i = 0; i < psSpan.Length; i++)
                {
                    var (srcAddr, pOff, pLen, sOff, sLen, pid) = psSpan[i];
                    ReadOnlySpan<byte> pSpan = source.GetSpan(srcAddr, pOff, pLen);
                    ReadOnlySpan<byte> sSpan = source.GetSpan(srcAddr, sOff, sLen);

                    long pScore = ScoreSelectivity(pSpan, foldAscii, bigramFreq, unigramFreq);
                    long sScore = ScoreSelectivity(sSpan, foldAscii, bigramFreq, unigramFreq);

                    if (pScore < sScore || (pScore == sScore && pLen > sLen))
                        prefixItems.Add(new RadixIndex.BuildItem(srcAddr, pOff, pLen, pid, srcAddr, sOff, sLen));
                    else
                        suffixItems.Add(new RadixIndex.BuildItem(srcAddr, sOff, sLen, pid, srcAddr, pOff, pLen));
                }
            }

            // Select rarest anchor for each General pattern using the corpus frequency histograms.
            GeneralPatternIndex.BuildItem[]? generalItemsRented = null;
            int generalCount = generalPending.Count;
            if (generalCount > 0)
            {
                if (unigramFreq == null)
                {
                    ReadOnlySpan<(uint SrcAddr, int Length, int PatternId, int MinLength)> gpSpanInit = generalPending.AsSpan();
                    for (int i = 0; i < gpSpanInit.Length; i++)
                    {
                        var (srcAddr, len, _, _) = gpSpanInit[i];
                        RecordLiteralRunFrequencies(source.GetSpan(srcAddr, 0, len), foldAscii, ref bigramFreq, ref unigramFreq);
                    }
                }

                generalItemsRented = ArrayPool<GeneralPatternIndex.BuildItem>.Shared.Rent(generalCount);
                ReadOnlySpan<(uint SrcAddr, int Length, int PatternId, int MinLength)> gpSpan = generalPending.AsSpan();
                for (int i = 0; i < generalCount; i++)
                {
                    var (srcAddr, len, pid, minLen) = gpSpan[i];
                    ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, 0, len);
                    SelectRarestAnchor(raw, foldAscii, bigramFreq, unigramFreq, out byte anchorLen, out byte a0, out byte a1);
                    generalItemsRented[i] = new GeneralPatternIndex.BuildItem(srcAddr, len, pid, minLen, anchorLen, a0, a1);
                }
            }

            ExactHashIndex.BuildItem[]? exactBuildArr = null;
            try
            {
                int totalExact = exactItems.Count;
                int totalSuffix = suffixItems.Count;
                int remainingSuffix = totalSuffix;
                int exactBuildCount = 0;
                byte suffixDelim = 0;
                bool hasDelimSuffix = false;

                if (totalSuffix >= 64 && TryDetectSuffixDelimiter(source, suffixItems.AsSpan(), out suffixDelim))
                {
                    exactBuildArr = ArrayPool<ExactHashIndex.BuildItem>.Shared.Rent(totalExact + totalSuffix);
                    ReadOnlySpan<(uint SrcAddr, int Length, int PatternId)> exSpan = exactItems.AsSpan();
                    for (int i = 0; i < totalExact; i++)
                        exactBuildArr[exactBuildCount++] = new ExactHashIndex.BuildItem(exSpan[i].SrcAddr, 0, exSpan[i].Length, exSpan[i].PatternId, 0);

                    RadixIndex.BuildItem[] sufRaw = suffixItems.RawArray!;
                    int writeSuffix = 0;
                    for (int i = 0; i < totalSuffix; i++)
                    {
                        RadixIndex.BuildItem item = sufRaw[i];
                        if (item.OtherLength == 0 && item.Length >= 2 && source.GetSpan(item.SrcAddr, item.SrcOffset, 1)[0] == suffixDelim)
                        {
                            exactBuildArr[exactBuildCount++] = new ExactHashIndex.BuildItem(item.SrcAddr, item.SrcOffset + 1, item.Length - 1, item.PatternId, 1);
                            hasDelimSuffix = true;
                        }
                        else
                        {
                            sufRaw[writeSuffix++] = item;
                        }
                    }
                    remainingSuffix = writeSuffix;
                }
                else if (totalExact > 0)
                {
                    exactBuildArr = ArrayPool<ExactHashIndex.BuildItem>.Shared.Rent(totalExact);
                    ReadOnlySpan<(uint SrcAddr, int Length, int PatternId)> exSpan = exactItems.AsSpan();
                    for (int i = 0; i < totalExact; i++)
                        exactBuildArr[exactBuildCount++] = new ExactHashIndex.BuildItem(exSpan[i].SrcAddr, 0, exSpan[i].Length, exSpan[i].PatternId, 0);
                }

                bool hasExact = totalExact > 0;
                // Pre-size finalArenaWriter to eliminate geometric doubling copies and keep large sets in a single slab.
                long estArena = (hasDelimSuffix ? exactBytes + suffixBytes : exactBytes) + exactBuildCount * (hasExact && hasDelimSuffix ? 12L : 9L)
                    + generalBytes + generalCount * 5L
                    + prefixBytes + (hasDelimSuffix ? 0L : suffixBytes) + (prefixItems.Count + remainingSuffix) * 12L
                    + 4096L;
                int slabShift = SlabArena.ChooseSlabByteShift(estArena);
                long slabMax = 1L << slabShift;
                int initialArenaCap = estArena >= slabMax ? (int)slabMax : (int)estArena;

                var finalArenaWriter = new SlabArenaWriter(slabByteShift: slabShift, initialCapacity: initialArenaCap);

                ExactHashIndex? exactIndex = exactBuildCount > 0
                    ? ExactHashIndex.Build(finalArenaWriter, exactBuildArr.AsSpan(0, exactBuildCount), hasExact, hasDelimSuffix, suffixDelim, foldAscii, singleline, source)
                    : null;

                RadixIndex? suffixIndex = remainingSuffix > 0
                    ? RadixIndex.Build(finalArenaWriter, suffixItems.RawArray.AsSpan(0, remainingSuffix), reversed: true, foldAscii, source)
                    : null;

                RadixIndex? prefixIndex = prefixItems.Count > 0
                    ? RadixIndex.Build(finalArenaWriter, prefixItems.AsSpan(), reversed: false, foldAscii, source)
                    : null;

                GeneralPatternIndex? generalIndex = (generalCount > 0 || (unicodeFallback != null && unicodeFallback.Count > 0))
                    ? GeneralPatternIndex.Build(finalArenaWriter, generalCount > 0 ? generalItemsRented.AsSpan(0, generalCount) : ReadOnlySpan<GeneralPatternIndex.BuildItem>.Empty, unicodeFallback, options, source)
                    : null;

                SlabArena arena = finalArenaWriter.Build();

                return new WildcardSet(
                    count,
                    options,
                    singleline,
                    foldAscii,
                    anyContainsLf,
                    arena,
                    exactIndex,
                    suffixIndex,
                    prefixIndex,
                    generalIndex);
            }
            finally
            {
                if (exactBuildArr != null) ArrayPool<ExactHashIndex.BuildItem>.Shared.Return(exactBuildArr);
                if (generalItemsRented != null) ArrayPool<GeneralPatternIndex.BuildItem>.Shared.Return(generalItemsRented);
            }
        }
        finally
        {
            exactItems.Dispose();
            prefixItems.Dispose();
            suffixItems.Dispose();
            prefixSuffixPending.Dispose();
            generalPending.Dispose();
            if (bigramFreq != null) ArrayPool<int>.Shared.Return(bigramFreq);
            if (unigramFreq != null) ArrayPool<int>.Shared.Return(unigramFreq);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCandidateSuffixDelimiter(byte b) =>
        b == (byte)'.' || b == (byte)'/' || b == (byte)'\\' || b == (byte)':' || b == (byte)'-' || b == (byte)'_' || b == (byte)'@';

    private static bool TryDetectSuffixDelimiter(PatternSource source, ReadOnlySpan<RadixIndex.BuildItem> suffixItems, out byte bestDelim)
    {
        bestDelim = 0;
        int n = suffixItems.Length;
        if (n < 64) return false;

        int stride = n > 1024 ? (n / 1024) | 1 : 1;
        Span<int> counts = stackalloc int[128];
        counts.Clear();
        int sampledPure = 0;
        for (int i = 0; i < n; i += stride)
        {
            RadixIndex.BuildItem item = suffixItems[i];
            if (item.OtherLength != 0 || item.Length < 2) continue;
            sampledPure++;
            byte b0 = source.GetSpan(item.SrcAddr, item.SrcOffset, 1)[0];
            if (b0 < 128 && IsCandidateSuffixDelimiter(b0))
                counts[b0]++;
        }

        if (sampledPure == 0) return false;
        int bestCount = 0;
        byte bestByte = 0;
        ReadOnlySpan<byte> candidates = stackalloc byte[] { (byte)'.', (byte)'/', (byte)'\\', (byte)':', (byte)'-', (byte)'_', (byte)'@' };
        for (int i = 0; i < candidates.Length; i++)
        {
            byte c = candidates[i];
            if (counts[c] > bestCount)
            {
                bestCount = counts[c];
                bestByte = c;
            }
        }

        if (bestCount * 2 >= sampledPure && (long)bestCount * stride >= 64)
        {
            bestDelim = bestByte;
            return true;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiFast(ReadOnlySpan<byte> data)
    {
#if NET10_0_OR_GREATER
        return Ascii.IsValid(data);
#else
        return ByteWildcardEngine.IsAscii(data);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BitOpsLog2(uint value)
    {
#if NET10_0_OR_GREATER
        return System.Numerics.BitOperations.Log2(value);
#else
        int log = 0;
        while ((value >>= 1) != 0) log++;
        return log;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte FoldIfNeeded(byte c, bool foldAscii) =>
        foldAscii && (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;

    private static void RecordFrequencies(ReadOnlySpan<byte> literal, bool foldAscii, ref int[]? bigramFreq, ref int[]? unigramFreq)
    {
        if (literal.IsEmpty) return;
        if (unigramFreq == null)
        {
            unigramFreq = ArrayPool<int>.Shared.Rent(256);
            Array.Clear(unigramFreq, 0, 256);
        }
        byte prev = FoldIfNeeded(literal[0], foldAscii);
        unigramFreq[prev]++;
        if (literal.Length >= 2)
        {
            if (bigramFreq == null)
            {
                bigramFreq = ArrayPool<int>.Shared.Rent(4096);
                Array.Clear(bigramFreq, 0, 4096);
            }
            for (int i = 1; i < literal.Length; i++)
            {
                byte curr = FoldIfNeeded(literal[i], foldAscii);
                unigramFreq[curr]++;
                bigramFreq[GeneralPatternIndex.HashBigram(prev, curr)]++;
                prev = curr;
            }
        }
    }

    private static void RecordLiteralRunFrequencies(ReadOnlySpan<byte> pattern, bool foldAscii, ref int[]? bigramFreq, ref int[]? unigramFreq)
    {
        int i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == (byte)'*' || pattern[i] == (byte)'?') { i++; continue; }
            int start = i++;
            while (i < pattern.Length && pattern[i] != (byte)'*' && pattern[i] != (byte)'?') i++;
            RecordFrequencies(pattern.Slice(start, i - start), foldAscii, ref bigramFreq, ref unigramFreq);
        }
    }

    private static long ScoreSelectivity(ReadOnlySpan<byte> literal, bool foldAscii, int[]? bigramFreq, int[]? unigramFreq)
    {
        if (literal.Length >= 2 && bigramFreq != null)
        {
            long minFreq = long.MaxValue;
            byte prev = FoldIfNeeded(literal[0], foldAscii);
            for (int i = 1; i < literal.Length; i++)
            {
                byte curr = FoldIfNeeded(literal[i], foldAscii);
                long f = bigramFreq[GeneralPatternIndex.HashBigram(prev, curr)];
                if (f < minFreq) minFreq = f;
                prev = curr;
            }
            return minFreq;
        }
        return unigramFreq![FoldIfNeeded(literal[0], foldAscii)] * 16L;
    }

    private static void SelectRarestAnchor(
        ReadOnlySpan<byte> pattern,
        bool foldAscii,
        int[]? bigramFreq,
        int[]? unigramFreq,
        out byte anchorLen,
        out byte anchor0,
        out byte anchor1)
    {
        anchorLen = 0;
        anchor0 = 0;
        anchor1 = 0;

        int bestBigramFreq = int.MaxValue;
        int bestUnigramFreq = int.MaxValue;
        byte bestU0 = 0;
        bool hasUnigram = false;

        int i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == (byte)'*' || pattern[i] == (byte)'?') { i++; continue; }
            int start = i++;
            while (i < pattern.Length && pattern[i] != (byte)'*' && pattern[i] != (byte)'?') i++;

            int runLen = i - start;
            if (runLen >= 2 && bigramFreq != null)
            {
                byte prev = FoldIfNeeded(pattern[start], foldAscii);
                for (int k = start + 1; k < i; k++)
                {
                    byte curr = FoldIfNeeded(pattern[k], foldAscii);
                    int freq = bigramFreq[GeneralPatternIndex.HashBigram(prev, curr)];
                    if (freq < bestBigramFreq)
                    {
                        bestBigramFreq = freq;
                        anchorLen = 2;
                        anchor0 = prev;
                        anchor1 = curr;
                    }
                    prev = curr;
                }
            }
            else if (runLen == 1 && anchorLen < 2 && unigramFreq != null)
            {
                byte b = FoldIfNeeded(pattern[start], foldAscii);
                int freq = unigramFreq[b];
                if (freq < bestUnigramFreq)
                {
                    bestUnigramFreq = freq;
                    bestU0 = b;
                    hasUnigram = true;
                }
            }
        }

        if (anchorLen == 0 && hasUnigram)
        {
            anchorLen = 1;
            anchor0 = bestU0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasFourByteLiteralRun(ReadOnlySpan<byte> pattern)
    {
        int runStart = 0;
        int len = pattern.Length;
        while (runStart + 4 <= len)
        {
            int rel = pattern.Slice(runStart).IndexOfAny((byte)'*', (byte)'?');
            int runEnd = rel < 0 ? len : runStart + rel;
            if (runEnd - runStart >= 4) return true;
            runStart = runEnd + 1;
        }
        return false;
    }

    private static int ComputeMinByteLength(ReadOnlySpan<byte> pattern)
    {
        int min = 0;
        for (int i = 0; i < pattern.Length; i++)
            if (pattern[i] != (byte)'*') min++;
        return min;
    }

    private static ReadOnlySpan<T> ListAsSpan<T>(List<T> list)
    {
#if NET10_0_OR_GREATER
        return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);
#else
        return list.ToArray();
#endif
    }
}

/// <summary>
/// Streaming builder for <see cref="WildcardSet{TValue}"/> associating a payload with each pattern.
/// </summary>
public sealed class WildcardSetBuilder<TValue>
{
    private readonly WildcardSetBuilder _inner;
    private readonly List<TValue> _values = new List<TValue>();

    /// <summary>Creates a new builder using the specified <see cref="WildcardOptions"/>.</summary>
    public WildcardSetBuilder(WildcardOptions options = WildcardOptions.None)
    {
        _inner = new WildcardSetBuilder(options);
    }

    /// <summary>Number of entries currently staged in this builder.</summary>
    public int Count => _values.Count;

    /// <summary>Options configured for the compiled set.</summary>
    public WildcardOptions Options => _inner.Options;

    /// <summary>Stages a UTF-16 pattern string and its associated value.</summary>
    public int Add(string pattern, TValue value)
    {
        int id = _inner.Add(pattern);
        _values.Add(value);
        return id;
    }

    /// <summary>Stages a UTF-16 pattern span and its associated value.</summary>
    public int Add(ReadOnlySpan<char> pattern, TValue value)
    {
        int id = _inner.Add(pattern);
        _values.Add(value);
        return id;
    }

    /// <summary>Stages a UTF-8 pattern span and its associated value.</summary>
    public int Add(ReadOnlySpan<byte> utf8Pattern, TValue value)
    {
        int id = _inner.Add(utf8Pattern);
        _values.Add(value);
        return id;
    }

    /// <summary>Compiles all staged entries into an immutable <see cref="WildcardSet{TValue}"/>.</summary>
    public WildcardSet<TValue> Compile()
    {
        return new WildcardSet<TValue>(_inner.Compile(), _values.ToArray());
    }
}

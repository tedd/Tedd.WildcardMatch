using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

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
    /// Runs Pass 1 statistical analysis and Pass 2 slab packing to build an immutable,
    /// thread-safe <see cref="WildcardSet"/>.
    /// </summary>
    public WildcardSet Compile()
    {
        int count = _staged.Count;
        if (count == 0)
            return WildcardSet.CreateEmpty(_options);

        int caseBehavior = WildcardEngine.GetCaseBehavior(_options);
        bool singleline = (_options & WildcardOptions.Singleline) != 0;
        bool rareOptions = ((int)_options & 0x802) != 0;
        bool canUseAsciiIgnoreCase = (caseBehavior == 1 || caseBehavior == 2) && !rareOptions;
        bool canUseFastBuckets = !rareOptions && (caseBehavior == 0 || canUseAsciiIgnoreCase);
        bool foldAscii = canUseAsciiIgnoreCase;

        // Pass 1: Classify every pattern and collect 2-byte n-gram & 1-byte frequencies.
        var exactItems = new List<(uint SrcAddr, int Length, int PatternId)>();
        var prefixItems = new List<RadixIndex.BuildItem>();
        var suffixItems = new List<RadixIndex.BuildItem>();
        var prefixSuffixPending = new List<(uint PrefixAddr, int PrefixLen, uint SuffixAddr, int SuffixLen, int PatternId)>();
        var generalPending = new List<(uint SrcAddr, int Length, int PatternId, int MinLength)>();
        List<(int PatternId, WildcardMatch Matcher)>? unicodeFallback = null;

        int[]? bigramFreq = null;
        int[]? unigramFreq = null;
        bool anyContainsLf = false;

        // Temporary staging for collapsed/sliced keys (when collapsing consecutive "**" -> "*").
        var keyStaging = new SlabArenaWriter();

        for (int i = 0; i < count; i++)
        {
            StagedPattern sp = _staged[i];
            ReadOnlySpan<byte> raw = sp.Length == 0 ? ReadOnlySpan<byte>.Empty : _staging.GetStagingSpan(sp.Addr, sp.Length);

            if (raw.IndexOf((byte)'\n') >= 0) anyContainsLf = true;

            bool isAscii = ByteWildcardEngine.IsAscii(raw);
            if (!canUseFastBuckets || (caseBehavior != 0 && !isAscii))
            {
                unicodeFallback ??= new List<(int, WildcardMatch)>();
                string decoded = raw.IsEmpty ? string.Empty : Encoding.UTF8.GetString(raw);
                unicodeFallback.Add((i, new WildcardMatch(decoded, _options)));
                continue;
            }

            // Classify pattern shape after inspecting '*' and '?'.
            int firstWild = raw.IndexOfAny((byte)'*', (byte)'?');
            if (firstWild < 0)
            {
                // Exact literal
                exactItems.Add((sp.Addr, sp.Length, i));
                continue;
            }

            bool hasQuestion = raw[firstWild] == (byte)'?' || raw.Slice(firstWild + 1).IndexOf((byte)'?') >= 0;
            if (!hasQuestion)
            {
                // Only '*' wildcards! Check simple shapes:
                // 1. All '*' -> wildcard-only
                // 2. Leading '*' only (*suffix)
                // 3. Trailing '*' only (prefix*)
                // 4. Single interior '*' run (prefix*suffix)
                int firstNonStar = 0;
                while (firstNonStar < raw.Length && raw[firstNonStar] == (byte)'*') firstNonStar++;
                if (firstNonStar == raw.Length)
                {
                    // Pure "*" (matches everything without '\n' unless singleline)
                    generalPending.Add((sp.Addr, sp.Length, i, 0));
                    continue;
                }

                int lastNonStar = raw.Length - 1;
                while (lastNonStar >= 0 && raw[lastNonStar] == (byte)'*') lastNonStar--;

                ReadOnlySpan<byte> core = raw.Slice(firstNonStar, lastNonStar - firstNonStar + 1);
                int interiorStar = core.IndexOf((byte)'*');

                if (interiorStar < 0)
                {
                    bool leadingStar = firstNonStar > 0;
                    bool trailingStar = lastNonStar < raw.Length - 1;
                    if (leadingStar && !trailingStar)
                    {
                        uint addr = keyStaging.WriteBytes(core);
                        suffixItems.Add(new RadixIndex.BuildItem(addr, core.Length, i));
                        RecordFrequencies(core, foldAscii, ref bigramFreq, ref unigramFreq);
                        continue;
                    }
                    if (!leadingStar && trailingStar)
                    {
                        uint addr = keyStaging.WriteBytes(core);
                        prefixItems.Add(new RadixIndex.BuildItem(addr, core.Length, i));
                        RecordFrequencies(core, foldAscii, ref bigramFreq, ref unigramFreq);
                        continue;
                    }
                    // *literal* -> falls through to General (rarest-anchor prefilter!)
                }
                else if (firstNonStar == 0 && lastNonStar == raw.Length - 1)
                {
                    // Starts and ends with literals; check if there is only ONE contiguous '*' run in the middle.
                    int starEnd = interiorStar;
                    while (starEnd < core.Length && core[starEnd] == (byte)'*') starEnd++;
                    ReadOnlySpan<byte> suffixPart = core.Slice(starEnd);
                    if (suffixPart.IndexOf((byte)'*') < 0)
                    {
                        ReadOnlySpan<byte> prefixPart = core.Slice(0, interiorStar);
                        uint pAddr = keyStaging.WriteBytes(prefixPart);
                        uint sAddr = keyStaging.WriteBytes(suffixPart);
                        prefixSuffixPending.Add((pAddr, prefixPart.Length, sAddr, suffixPart.Length, i));
                        RecordFrequencies(prefixPart, foldAscii, ref bigramFreq, ref unigramFreq);
                        RecordFrequencies(suffixPart, foldAscii, ref bigramFreq, ref unigramFreq);
                        continue;
                    }
                }
            }

            // General / Fixed / *literal* pattern: compute minLength and record literal frequencies.
            int minLen = ComputeMinByteLength(raw);
            generalPending.Add((sp.Addr, sp.Length, i, minLen));
            RecordLiteralRunFrequencies(raw, foldAscii, ref bigramFreq, ref unigramFreq);
        }

        // Route PrefixAndSuffix patterns to the statistically rarer side (lower frequency score).
        if (prefixSuffixPending.Count > 0)
        {
            for (int i = 0; i < prefixSuffixPending.Count; i++)
            {
                var (pAddr, pLen, sAddr, sLen, pid) = prefixSuffixPending[i];
                ReadOnlySpan<byte> pSpan = keyStaging.GetStagingSpan(pAddr, pLen);
                ReadOnlySpan<byte> sSpan = keyStaging.GetStagingSpan(sAddr, sLen);

                long pScore = ScoreSelectivity(pSpan, foldAscii, bigramFreq, unigramFreq);
                long sScore = ScoreSelectivity(sSpan, foldAscii, bigramFreq, unigramFreq);

                // Lower score = rarer = better primary index. Tie-break: prefer longer side, or suffix if equal.
                if (pScore < sScore || (pScore == sScore && pLen > sLen))
                    prefixItems.Add(new RadixIndex.BuildItem(pAddr, pLen, pid, sAddr, sLen));
                else
                    suffixItems.Add(new RadixIndex.BuildItem(sAddr, sLen, pid, pAddr, pLen));
            }
        }

        // Select rarest anchor for each General pattern using the corpus frequency histograms.
        var generalItems = generalPending.Count > 0
            ? new GeneralPatternIndex.BuildItem[generalPending.Count]
            : Array.Empty<GeneralPatternIndex.BuildItem>();

        for (int i = 0; i < generalPending.Count; i++)
        {
            var (srcAddr, len, pid, minLen) = generalPending[i];
            ReadOnlySpan<byte> raw = len == 0 ? ReadOnlySpan<byte>.Empty : _staging.GetStagingSpan(srcAddr, len);
            SelectRarestAnchor(raw, foldAscii, bigramFreq, unigramFreq, out byte anchorLen, out byte a0, out byte a1);
            generalItems[i] = new GeneralPatternIndex.BuildItem(srcAddr, len, pid, minLen, anchorLen, a0, a1);
        }

        // Pass 2: Pack all active indexes into the final immutable SlabArena.
        var finalArenaWriter = new SlabArenaWriter();

        ExactHashIndex? exactIndex = exactItems.Count > 0
            ? ExactHashIndex.Build(finalArenaWriter, ListAsSpan(exactItems), foldAscii, _staging)
            : null;

        RadixIndex? suffixIndex = suffixItems.Count > 0
            ? RadixIndex.Build(finalArenaWriter, ListAsSpan(suffixItems), reversed: true, foldAscii, keyStaging)
            : null;

        RadixIndex? prefixIndex = prefixItems.Count > 0
            ? RadixIndex.Build(finalArenaWriter, ListAsSpan(prefixItems), reversed: false, foldAscii, keyStaging)
            : null;

        GeneralPatternIndex? generalIndex = (generalItems.Length > 0 || (unicodeFallback != null && unicodeFallback.Count > 0))
            ? GeneralPatternIndex.Build(finalArenaWriter, generalItems, unicodeFallback, _options, _staging)
            : null;

        SlabArena arena = finalArenaWriter.Build();

        return new WildcardSet(
            count,
            _options,
            singleline,
            foldAscii,
            anyContainsLf,
            arena,
            exactIndex,
            suffixIndex,
            prefixIndex,
            generalIndex);
    }

    private static byte FoldIfNeeded(byte c, bool foldAscii) =>
        foldAscii && (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;

    private static void RecordFrequencies(ReadOnlySpan<byte> literal, bool foldAscii, ref int[]? bigramFreq, ref int[]? unigramFreq)
    {
        if (literal.IsEmpty) return;
        unigramFreq ??= new int[256];
        byte prev = FoldIfNeeded(literal[0], foldAscii);
        unigramFreq[prev]++;
        if (literal.Length >= 2)
        {
            bigramFreq ??= new int[4096];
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
        // Score is the minimum n-gram frequency observed in this literal (lower = rarer = more selective).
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

    private static int ComputeMinByteLength(ReadOnlySpan<byte> pattern)
    {
        // Each literal byte requires 1 byte; each '?' requires at least 1 byte in UTF-8; '*' requires 0.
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

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Tedd;

/// <summary>
/// Rarest-anchor prefilter + SlabArena verification for Fixed, General (*foo*bar*),
/// WildcardOnly, and non-ASCII culture-sensitive IgnoreCase fallback patterns.
/// </summary>
internal sealed class GeneralPatternIndex
{
    private const int BigramBuckets = 4096;
    private const int BigramMask = BigramBuckets - 1;

    internal readonly struct PatternRecord
    {
        internal readonly uint ArenaAddr;
        internal readonly int Length;
        internal readonly int PatternId;
        internal readonly int MinLength;

        internal PatternRecord(uint arenaAddr, int length, int patternId, int minLength)
        {
            ArenaAddr = arenaAddr;
            Length = length;
            PatternId = patternId;
            MinLength = minLength;
        }
    }

    internal readonly struct BuildItem
    {
        internal readonly uint SrcAddr;
        internal readonly int Length;
        internal readonly int PatternId;
        internal readonly int MinLength;
        internal readonly byte AnchorLen; // 0 = unanchored, 1 = 1-byte, 2 = 2-byte
        internal readonly byte Anchor0;
        internal readonly byte Anchor1;

        internal BuildItem(uint srcAddr, int length, int patternId, int minLength, byte anchorLen, byte anchor0, byte anchor1)
        {
            SrcAddr = srcAddr;
            Length = length;
            PatternId = patternId;
            MinLength = minLength;
            AnchorLen = anchorLen;
            Anchor0 = anchor0;
            Anchor1 = anchor1;
        }
    }

    private readonly WildcardOptions _options;
    private readonly PatternRecord[] _records;

    // 2-byte rarest-anchor postings (indexed by 12-bit hash of (b0, b1))
    private readonly int[]? _bigramStarts; // length BigramBuckets + 1
    private readonly int[]? _bigramPostings; // indices into _records

    // 1-byte rarest-anchor postings (indexed by byte 0..255)
    private readonly int[]? _unigramStarts; // length 257
    private readonly int[]? _unigramPostings; // indices into _records

    // Wildcard-only patterns (e.g. "*", "???")
    private readonly int[]? _unanchored; // indices into _records

    // Rare non-ASCII patterns under IgnoreCase (full Unicode/culture parity via WildcardMatch)
    private readonly (int PatternId, WildcardMatch Matcher)[]? _unicodeFallback;

    private GeneralPatternIndex(
        WildcardOptions options,
        PatternRecord[] records,
        int[]? bigramStarts,
        int[]? bigramPostings,
        int[]? unigramStarts,
        int[]? unigramPostings,
        int[]? unanchored,
        (int PatternId, WildcardMatch Matcher)[]? unicodeFallback)
    {
        _options = options;
        _records = records;
        _bigramStarts = bigramStarts;
        _bigramPostings = bigramPostings;
        _unigramStarts = unigramStarts;
        _unigramPostings = unigramPostings;
        _unanchored = unanchored;
        _unicodeFallback = unicodeFallback;
    }

    internal static GeneralPatternIndex Build(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        List<(int PatternId, WildcardMatch Matcher)>? unicodeFallback,
        WildcardOptions options,
        PatternSource source)
    {
        var records = new PatternRecord[items.Length];
        int[]? bigramCounts = null;
        int[]? unigramCounts = null;
        int bigramTotal = 0;
        int unigramTotal = 0;
        int unanchoredTotal = 0;

        try
        {
            for (int i = 0; i < items.Length; i++)
            {
                BuildItem item = items[i];
                ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, 0, item.Length);
                uint addr = arena.WriteBytes(raw);
                records[i] = new PatternRecord(addr, item.Length, item.PatternId, item.MinLength);

                if (item.AnchorLen == 2)
                {
                    if (bigramCounts == null)
                    {
                        bigramCounts = ArrayPool<int>.Shared.Rent(BigramBuckets);
                        Array.Clear(bigramCounts, 0, BigramBuckets);
                    }
                    bigramCounts[HashBigram(item.Anchor0, item.Anchor1)]++;
                    bigramTotal++;
                }
                else if (item.AnchorLen == 1)
                {
                    if (unigramCounts == null)
                    {
                        unigramCounts = ArrayPool<int>.Shared.Rent(256);
                        Array.Clear(unigramCounts, 0, 256);
                    }
                    unigramCounts[item.Anchor0]++;
                    unigramTotal++;
                }
                else
                {
                    unanchoredTotal++;
                }
            }

            int[]? bigramStarts = null;
            int[]? bigramPostings = null;
            if (bigramTotal > 0)
            {
                bigramStarts = new int[BigramBuckets + 1];
                for (int b = 0; b < BigramBuckets; b++)
                    bigramStarts[b + 1] = bigramStarts[b] + bigramCounts![b];
                bigramPostings = new int[bigramTotal];
                int[] cursors = ArrayPool<int>.Shared.Rent(BigramBuckets);
                try
                {
                    Array.Copy(bigramStarts, cursors, BigramBuckets);
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (items[i].AnchorLen == 2)
                        {
                            int h = HashBigram(items[i].Anchor0, items[i].Anchor1);
                            bigramPostings[cursors[h]++] = i;
                        }
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(cursors);
                }
            }

            int[]? unigramStarts = null;
            int[]? unigramPostings = null;
            if (unigramTotal > 0)
            {
                unigramStarts = new int[257];
                for (int b = 0; b < 256; b++)
                    unigramStarts[b + 1] = unigramStarts[b] + unigramCounts![b];
                unigramPostings = new int[unigramTotal];
                Span<int> cursors = stackalloc int[256];
                unigramStarts.AsSpan(0, 256).CopyTo(cursors);
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i].AnchorLen == 1)
                    {
                        byte b0 = items[i].Anchor0;
                        unigramPostings[cursors[b0]++] = i;
                    }
                }
            }

            int[]? unanchored = null;
            if (unanchoredTotal > 0)
            {
                unanchored = new int[unanchoredTotal];
                int idx = 0;
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i].AnchorLen == 0)
                        unanchored[idx++] = i;
                }
            }

            return new GeneralPatternIndex(
                options,
                records,
                bigramStarts,
                bigramPostings,
                unigramStarts,
                unigramPostings,
                unanchored,
                unicodeFallback != null && unicodeFallback.Count > 0 ? unicodeFallback.ToArray() : null);
        }
        finally
        {
            if (bigramCounts != null) ArrayPool<int>.Shared.Return(bigramCounts);
            if (unigramCounts != null) ArrayPool<int>.Shared.Return(unigramCounts);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int HashBigram(byte b0, byte b1) => (((b0 * 257) ^ (b1 * 31)) + (b0 << 4)) & BigramMask;

    internal bool TryMatch<TCase>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
    {
        TCase casePolicy = default;

        // 1. Unanchored patterns (usually 0 or very few, e.g., "*")
        if (_unanchored != null)
        {
            for (int i = 0; i < _unanchored.Length; i++)
            {
                ref readonly PatternRecord rec = ref _records[_unanchored[i]];
                if (MatchesRecord(arena, input, in rec))
                {
                    patternId = rec.PatternId;
                    return true;
                }
            }
        }

        // 2. 2-byte rarest-anchor prefilter
        if (_bigramStarts != null && input.Length >= 2)
        {
            Span<ulong> seen = stackalloc ulong[BigramBuckets / 64]; // 512 bytes on stack
            byte prev = casePolicy.Fold(input[0]);
            for (int i = 1; i < input.Length; i++)
            {
                byte curr = casePolicy.Fold(input[i]);
                int h = HashBigram(prev, curr);
                prev = curr;

                int start = _bigramStarts[h];
                int end = _bigramStarts[h + 1];
                if (start == end) continue;

                int word = h >> 6;
                ulong bit = 1UL << (h & 63);
                if ((seen[word] & bit) != 0) continue;
                seen[word] |= bit;

                for (int p = start; p < end; p++)
                {
                    ref readonly PatternRecord rec = ref _records[_bigramPostings![p]];
                    if (MatchesRecord(arena, input, in rec))
                    {
                        patternId = rec.PatternId;
                        return true;
                    }
                }
            }
        }

        // 3. 1-byte rarest-anchor prefilter
        if (_unigramStarts != null && input.Length >= 1)
        {
            Span<ulong> seen = stackalloc ulong[4]; // 32 bytes on stack (256 bits)
            for (int i = 0; i < input.Length; i++)
            {
                byte b = casePolicy.Fold(input[i]);
                int start = _unigramStarts[b];
                int end = _unigramStarts[b + 1];
                if (start == end) continue;

                int word = b >> 6;
                ulong bit = 1UL << (b & 63);
                if ((seen[word] & bit) != 0) continue;
                seen[word] |= bit;

                for (int p = start; p < end; p++)
                {
                    ref readonly PatternRecord rec = ref _records[_unigramPostings![p]];
                    if (MatchesRecord(arena, input, in rec))
                    {
                        patternId = rec.PatternId;
                        return true;
                    }
                }
            }
        }

        // 4. Unicode culture-sensitive IgnoreCase fallback
        if (_unicodeFallback != null)
        {
            for (int i = 0; i < _unicodeFallback.Length; i++)
            {
                var (pid, matcher) = _unicodeFallback[i];
                if (matcher.IsMatch(input, WildcardEncoding.Utf8))
                {
                    patternId = pid;
                    return true;
                }
            }
        }

        patternId = -1;
        return false;
    }

    internal void MatchAll<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
    {
        TCase casePolicy = default;

        if (_unanchored != null)
        {
            for (int i = 0; i < _unanchored.Length; i++)
            {
                ref readonly PatternRecord rec = ref _records[_unanchored[i]];
                if (MatchesRecord(arena, input, in rec))
                    collector.Add(rec.PatternId);
            }
        }

        if (_bigramStarts != null && input.Length >= 2)
        {
            Span<ulong> seen = stackalloc ulong[BigramBuckets / 64];
            byte prev = casePolicy.Fold(input[0]);
            for (int i = 1; i < input.Length; i++)
            {
                byte curr = casePolicy.Fold(input[i]);
                int h = HashBigram(prev, curr);
                prev = curr;

                int start = _bigramStarts[h];
                int end = _bigramStarts[h + 1];
                if (start == end) continue;

                int word = h >> 6;
                ulong bit = 1UL << (h & 63);
                if ((seen[word] & bit) != 0) continue;
                seen[word] |= bit;

                for (int p = start; p < end; p++)
                {
                    ref readonly PatternRecord rec = ref _records[_bigramPostings![p]];
                    if (MatchesRecord(arena, input, in rec))
                        collector.Add(rec.PatternId);
                }
            }
        }

        if (_unigramStarts != null && input.Length >= 1)
        {
            Span<ulong> seen = stackalloc ulong[4];
            for (int i = 0; i < input.Length; i++)
            {
                byte b = casePolicy.Fold(input[i]);
                int start = _unigramStarts[b];
                int end = _unigramStarts[b + 1];
                if (start == end) continue;

                int word = b >> 6;
                ulong bit = 1UL << (b & 63);
                if ((seen[word] & bit) != 0) continue;
                seen[word] |= bit;

                for (int p = start; p < end; p++)
                {
                    ref readonly PatternRecord rec = ref _records[_unigramPostings![p]];
                    if (MatchesRecord(arena, input, in rec))
                        collector.Add(rec.PatternId);
                }
            }
        }

        if (_unicodeFallback != null)
        {
            for (int i = 0; i < _unicodeFallback.Length; i++)
            {
                var (pid, matcher) = _unicodeFallback[i];
                if (matcher.IsMatch(input, WildcardEncoding.Utf8))
                    collector.Add(pid);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesRecord(SlabArena arena, ReadOnlySpan<byte> input, in PatternRecord rec)
    {
        if (input.Length < rec.MinLength) return false;
        ReadOnlySpan<byte> pattern = arena.GetSpan(rec.ArenaAddr, rec.Length);
        return ByteWildcardEngine.IsMatchStatic(input, pattern, _options, WildcardEncoding.Utf8);
    }
}

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

/// <summary>
/// Rarest-anchor prefilter + SlabArena verification for Fixed, General (*foo*bar*),
/// WildcardOnly, and non-ASCII culture-sensitive IgnoreCase fallback patterns.
/// Uses a 4-byte quadgram rarest-anchor tier (L1 occupancy bitset + exact uint open-addressed table)
/// for all patterns with a literal run >= 4 bytes, falling back to 2-byte/1-byte/unanchored only
/// for shorter patterns.
/// </summary>
internal sealed class GeneralPatternIndex
{
    private const int BigramBuckets = 4096;
    private const int BigramMask = BigramBuckets - 1;
    private const int QuadFreqBucketsSmall = 4096;
    private const int QuadFreqBucketsLarge = 65536;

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

    private struct QuadBucket
    {
        internal uint Key;
        internal int Start;
        internal int Count;
    }

    private readonly struct QuadPosting
    {
        internal readonly ulong Anchor8;
        internal readonly int RecordIndex;
        internal readonly byte AnchorBackOffset;
        internal readonly byte HasAnchor8;
        // 0xFF = general pattern; < 0xFF = pure *<literal>* pattern with indexed quad starting at this offset inside <literal>
        internal readonly byte PureContainsQuadOffset;

        internal QuadPosting(int recordIndex, ulong anchor8, byte anchorBackOffset, byte hasAnchor8, byte pureContainsQuadOffset)
        {
            RecordIndex = recordIndex;
            Anchor8 = anchor8;
            AnchorBackOffset = anchorBackOffset;
            HasAnchor8 = hasAnchor8;
            PureContainsQuadOffset = pureContainsQuadOffset;
        }
    }

    private readonly WildcardOptions _options;
    private readonly bool _singleline;
    private readonly int _caseBehavior;
    private readonly bool _useStaticFallback;
    private readonly PatternRecord[] _records;

    // 4-byte rarest-anchor tier (primary fast path for patterns with any literal run >= 4 bytes)
    private readonly ulong[]? _quadBitset;
    private readonly uint _quadBitMask;
    private readonly ulong[]? _quadTier2;
    private readonly uint _quadTier2Mask;
    private readonly QuadBucket[]? _quadTable;
    private readonly uint _quadTableMask;
    private readonly QuadPosting[]? _quadPostings;

    // 2-byte rarest-anchor postings (only for patterns whose longest literal run is 2-3 bytes)
    private readonly int[]? _bigramStarts; // length BigramBuckets + 1
    private readonly int[]? _bigramPostings; // indices into _records

    // 1-byte rarest-anchor postings (only for patterns whose longest literal run is 1 byte)
    private readonly int[]? _unigramStarts; // length 257
    private readonly int[]? _unigramPostings; // indices into _records

    // Wildcard-only patterns (e.g. "*", "???")
    private readonly int[]? _unanchored; // indices into _records

    // Rare non-ASCII patterns under IgnoreCase (full Unicode/culture parity via WildcardMatch)
    private readonly (int PatternId, WildcardMatch Matcher)[]? _unicodeFallback;

    private GeneralPatternIndex(
        WildcardOptions options,
        PatternRecord[] records,
        ulong[]? quadBitset,
        uint quadBitMask,
        ulong[]? quadTier2,
        uint quadTier2Mask,
        QuadBucket[]? quadTable,
        uint quadTableMask,
        QuadPosting[]? quadPostings,
        int[]? bigramStarts,
        int[]? bigramPostings,
        int[]? unigramStarts,
        int[]? unigramPostings,
        int[]? unanchored,
        (int PatternId, WildcardMatch Matcher)[]? unicodeFallback)
    {
        _options = options;
        _singleline = (options & WildcardOptions.Singleline) != 0;
        _caseBehavior = WildcardEngine.GetCaseBehavior(options);
        _useStaticFallback = ((int)options & 0x822) != 0;
        _records = records;
        _quadBitset = quadBitset;
        _quadBitMask = quadBitMask;
        _quadTier2 = quadTier2;
        _quadTier2Mask = quadTier2Mask;
        _quadTable = quadTable;
        _quadTableMask = quadTableMask;
        _quadPostings = quadPostings;
        _bigramStarts = bigramStarts;
        _bigramPostings = bigramPostings;
        _unigramStarts = unigramStarts;
        _unigramPostings = unigramPostings;
        _unanchored = unanchored;
        _unicodeFallback = unicodeFallback;
    }

    internal static unsafe GeneralPatternIndex Build(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        List<(int PatternId, WildcardMatch Matcher)>? unicodeFallback,
        WildcardOptions options,
        PatternSource source)
    {
        int itemCount = items.Length;
#if NET10_0_OR_GREATER
        var records = itemCount > 0 ? GC.AllocateUninitializedArray<PatternRecord>(itemCount) : Array.Empty<PatternRecord>();
#else
        var records = itemCount > 0 ? new PatternRecord[itemCount] : Array.Empty<PatternRecord>();
#endif

        int caseBehavior = WildcardEngine.GetCaseBehavior(options);
        bool foldAscii = caseBehavior == 1 || caseBehavior == 2;

        bool[]? hasQuad = itemCount > 0 ? ArrayPool<bool>.Shared.Rent(itemCount) : null;
        uint[]? chosenQuads = itemCount > 0 ? ArrayPool<uint>.Shared.Rent(itemCount) : null;
        ulong[]? chosenAnchor8 = itemCount > 0 ? ArrayPool<ulong>.Shared.Rent(itemCount) : null;
        byte[]? chosenAnchorBack = itemCount > 0 ? ArrayPool<byte>.Shared.Rent(itemCount) : null;
        byte[]? chosenPureOff = itemCount > 0 ? ArrayPool<byte>.Shared.Rent(itemCount) : null;
        int[]? chosenSlots = null;
        ushort[]? rentedQuadFreq = null;
        int quadTotal = 0;
        int bigramTotal = 0;
        int unigramTotal = 0;
        int unanchoredTotal = 0;
        int[]? bigramCounts = null;
        int[]? unigramCounts = null;

        try
        {
            int quadFreqLen = itemCount > 1024 ? QuadFreqBucketsLarge : (itemCount > 16 ? QuadFreqBucketsSmall : 0);
            if (quadFreqLen > 0)
            {
                rentedQuadFreq = ArrayPool<ushort>.Shared.Rent(quadFreqLen);
                Array.Clear(rentedQuadFreq, 0, quadFreqLen);
            }
            uint quadFreqMask = quadFreqLen > 0 ? (uint)(quadFreqLen - 1) : 0u;

            if (itemCount >= 2048 && Environment.ProcessorCount > 1)
            {
                // Compute exact quad frequencies up to 131,072 patterns so common substrings never slip through!
                int stride = itemCount > 131072 ? ((itemCount >> 17) | 1) : 1;
                if (quadFreqLen > 0)
                {
                    Span<ushort> qfSpan = rentedQuadFreq.AsSpan(0, quadFreqLen);
                    for (int i = 0; i < itemCount; i += stride)
                    {
                        ReadOnlySpan<byte> raw = source.GetSpan(items[i].SrcAddr, 0, items[i].Length);
                        RecordQuadFrequencies(raw, foldAscii, qfSpan, quadFreqMask);
                    }
                }
                bool exactFreqs = stride == 1;

                // Parallel Pass 1: Reserve contiguous arena slice, copy pattern bytes, populate records, and pick rarest quad + Anchor8 in ONE scan!
                int numChunks = Math.Min(Environment.ProcessorCount, Math.Max(2, (itemCount + 511) >> 9));
                int chunkSize = (itemCount + numChunks - 1) / numChunks;
                int actualChunks = (itemCount + chunkSize - 1) / chunkSize;
                var chunkArenaBytes = new int[actualChunks + 1];

                fixed (BuildItem* itemsPtr = &MemoryMarshal.GetReference(items))
                {
                    nint itemsAddr = (nint)itemsPtr;
                    for (int c = 0; c < actualChunks; c++)
                    {
                        int s = c * chunkSize;
                        int e = Math.Min(itemCount, s + chunkSize);
                        int sum = 0;
                        for (int i = s; i < e; i++)
                        {
                            int aligned = (itemsPtr[i].Length + 3) & ~3;
                            if (aligned == 0) aligned = 4;
                            sum += aligned;
                        }
                        chunkArenaBytes[c + 1] = chunkArenaBytes[c] + sum;
                    }

                    int totalArenaBytes = chunkArenaBytes[actualChunks];
                    bool contiguous = arena.TryReserveContiguous(totalArenaBytes, out uint baseAddr, out byte[] slab, out int slabBase);
                    if (!contiguous)
                    {
                        for (int i = 0; i < itemCount; i++)
                        {
                            BuildItem item = itemsPtr[i];
                            uint addr = arena.WriteBytes(source.GetSpan(item.SrcAddr, 0, item.Length));
                            records[i] = new PatternRecord(addr, item.Length, item.PatternId, item.MinLength);
                        }
                    }

                    var chunkQuadTotals = new int[actualChunks];
                    ushort[]? qfArr = rentedQuadFreq;

                    Parallel.For(0, actualChunks, c =>
                    {
                        int s = c * chunkSize;
                        int e = Math.Min(itemCount, s + chunkSize);
                        BuildItem* pItems = (BuildItem*)itemsAddr;
                        ReadOnlySpan<ushort> qf = qfLenOrEmpty(qfArr, quadFreqLen);
                        int localOff = chunkArenaBytes[c];
                        int localQuads = 0;

                        for (int i = s; i < e; i++)
                        {
                            BuildItem item = pItems[i];
                            ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, 0, item.Length);
                            if (contiguous)
                            {
                                if (item.Length > 0)
                                    raw.CopyTo(slab.AsSpan(slabBase + localOff, item.Length));
                                uint addr = baseAddr + ((uint)localOff >> 2);
                                records[i] = new PatternRecord(addr, item.Length, item.PatternId, item.MinLength);
                                int aligned = (item.Length + 3) & ~3;
                                if (aligned == 0) aligned = 4;
                                localOff += aligned;
                            }

                            if (TryPickRarestQuad(raw, foldAscii, qf, quadFreqMask, exactFreqs, out uint bestQ, out ulong bestA8, out byte bestBack, out byte bestPureOff))
                            {
                                hasQuad![i] = true;
                                chosenQuads![i] = bestQ;
                                chosenAnchor8![i] = bestA8;
                                chosenAnchorBack![i] = bestBack;
                                chosenPureOff![i] = bestPureOff;
                                localQuads++;
                            }
                            else
                            {
                                hasQuad![i] = false;
                            }
                        }

                        chunkQuadTotals[c] = localQuads;
                    });

                    for (int c = 0; c < actualChunks; c++)
                        quadTotal += chunkQuadTotals[c];

                    // Count any non-quad fallback items (rare when quadTotal ~ itemCount).
                    if (quadTotal < itemCount)
                    {
                        for (int i = 0; i < itemCount; i++)
                        {
                            if (hasQuad![i]) continue;
                            BuildItem item = itemsPtr[i];
                            if (item.AnchorLen == 2)
                            {
                                bigramCounts ??= new int[BigramBuckets];
                                bigramCounts[HashBigram(item.Anchor0, item.Anchor1)]++;
                                bigramTotal++;
                            }
                            else if (item.AnchorLen == 1)
                            {
                                unigramCounts ??= new int[256];
                                unigramCounts[item.Anchor0]++;
                                unigramTotal++;
                            }
                            else
                            {
                                unanchoredTotal++;
                            }
                        }
                    }
                }
            }
            else
            {
                Span<ushort> quadFreq = quadFreqLen > 0 ? rentedQuadFreq.AsSpan(0, quadFreqLen) : Span<ushort>.Empty;
                for (int i = 0; i < itemCount; i++)
                {
                    BuildItem item = items[i];
                    ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, 0, item.Length);
                    uint addr = arena.WriteBytes(raw);
                    records[i] = new PatternRecord(addr, item.Length, item.PatternId, item.MinLength);

                    if (HasQuadLiteralRun(raw, foldAscii, quadFreq, quadFreqMask))
                    {
                        hasQuad![i] = true;
                        quadTotal++;
                    }
                    else
                    {
                        hasQuad![i] = false;
                        if (item.AnchorLen == 2)
                        {
                            bigramCounts ??= new int[BigramBuckets];
                            bigramCounts[HashBigram(item.Anchor0, item.Anchor1)]++;
                            bigramTotal++;
                        }
                        else if (item.AnchorLen == 1)
                        {
                            unigramCounts ??= new int[256];
                            unigramCounts[item.Anchor0]++;
                            unigramTotal++;
                        }
                        else
                        {
                            unanchoredTotal++;
                        }
                    }
                }

                if (quadTotal > 0)
                {
                    ReadOnlySpan<ushort> qfRead = quadFreq;
                    for (int i = 0; i < itemCount; i++)
                    {
                        if (!hasQuad![i]) continue;
                        ReadOnlySpan<byte> raw = source.GetSpan(items[i].SrcAddr, 0, items[i].Length);
                        TryPickRarestQuad(raw, foldAscii, qfRead, quadFreqMask, exactFreqs: true, out chosenQuads![i], out chosenAnchor8![i], out chosenAnchorBack![i], out chosenPureOff![i]);
                    }
                }
            }

            // Build 4-byte quadgram table & L1/L2 occupancy bitset (+ L2 Tier-2 filter when >= 64k distinct quads).
            ulong[]? quadBitset = null;
            uint quadBitMask = 0;
            ulong[]? quadTier2 = null;
            uint quadTier2Mask = 0;
            QuadBucket[]? quadTable = null;
            uint quadTableMask = 0;
            QuadPosting[]? quadPostings = null;

            if (quadTotal > 0)
            {
                chosenSlots = ArrayPool<int>.Shared.Rent(itemCount);

                // Size open-addressed table to at least 2x quadTotal (upper bound on distinct quads).
                int tableCap = 16;
                while (tableCap < quadTotal * 2) tableCap <<= 1;
                quadTableMask = (uint)(tableCap - 1);
                quadTable = new QuadBucket[tableCap];

                int distinctQuads = 0;
                for (int i = 0; i < itemCount; i++)
                {
                    if (!hasQuad![i]) continue;
                    uint bestQ = chosenQuads![i];

                    uint slot = TableHash(MixQuad(bestQ)) & quadTableMask;
                    while (true)
                    {
                        ref QuadBucket b = ref quadTable[slot];
                        if (b.Count == 0)
                        {
                            b.Key = bestQ;
                            b.Count = 1;
                            distinctQuads++;
                            chosenSlots[i] = (int)slot;
                            break;
                        }
                        if (b.Key == bestQ)
                        {
                            b.Count++;
                            chosenSlots[i] = (int)slot;
                            break;
                        }
                        slot = (slot + 1) & quadTableMask;
                    }
                }

                // Scale 2-bit register-blocked Bloom up to 256 KiB (L2-resident) so even 50k+ distinct quads stay <4% fill (<0.15% FPR/window)!
                int maxBits = distinctQuads >= 8192 ? 2097152 : 262144;
                int bitCount = 4096;
                while (bitCount < maxBits && bitCount < distinctQuads * 32) bitCount <<= 1;
                int wordCount = bitCount >> 6;
                quadBitMask = (uint)(wordCount - 1);
                quadBitset = new ulong[wordCount];

                if (distinctQuads >= 65536)
                {
                    int tier2Words = 16384;
                    while (tier2Words < 65536 && tier2Words * 4 < distinctQuads) tier2Words <<= 1;
                    quadTier2Mask = (uint)(tier2Words - 1);
                    quadTier2 = new ulong[tier2Words];
                }

                int running = 0;
                for (int s = 0; s < tableCap; s++)
                {
                    ref QuadBucket b = ref quadTable[s];
                    if (b.Count != 0)
                    {
                        b.Start = running;
                        running += b.Count;
                        b.Count = 0; // Reuse Count as write cursor below

                        uint bh = MixQuad(b.Key);
                        uint bw = (bh >> 12) & quadBitMask;
                        quadBitset[bw] |= (1UL << (int)(bh & 63)) | (1UL << (int)((bh >> 6) & 63));

                        if (quadTier2 != null)
                        {
                            uint h2 = MixQuad2(b.Key);
                            uint w2 = (h2 >> 12) & quadTier2Mask;
                            quadTier2[w2] |= (1UL << (int)(h2 & 63)) | (1UL << (int)((h2 >> 6) & 63));
                        }
                    }
                }

#if NET10_0_OR_GREATER
                quadPostings = GC.AllocateUninitializedArray<QuadPosting>(quadTotal);
#else
                quadPostings = new QuadPosting[quadTotal];
#endif
                for (int i = 0; i < itemCount; i++)
                {
                    if (!hasQuad![i]) continue;
                    ref QuadBucket b = ref quadTable[chosenSlots[i]];
                    byte backOff = chosenAnchorBack![i];
                    byte hasA8 = backOff != 0xFF ? (byte)1 : (byte)0;
                    quadPostings[b.Start + b.Count] = new QuadPosting(i, chosenAnchor8![i], hasA8 != 0 ? backOff : (byte)0, hasA8, chosenPureOff![i]);
                    b.Count++;
                }
            }

            // Build fallback 2-byte bigram postings (only for patterns without a 4-byte literal run)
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
                    for (int i = 0; i < itemCount; i++)
                    {
                        if (!hasQuad![i] && items[i].AnchorLen == 2)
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

            // Build fallback 1-byte unigram postings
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
                for (int i = 0; i < itemCount; i++)
                {
                    if (!hasQuad![i] && items[i].AnchorLen == 1)
                    {
                        byte b0 = items[i].Anchor0;
                        unigramPostings[cursors[b0]++] = i;
                    }
                }
            }

            // Build unanchored list
            int[]? unanchored = null;
            if (unanchoredTotal > 0)
            {
                unanchored = new int[unanchoredTotal];
                int idx = 0;
                for (int i = 0; i < itemCount; i++)
                {
                    if (!hasQuad![i] && items[i].AnchorLen == 0)
                        unanchored[idx++] = i;
                }
            }

            return new GeneralPatternIndex(
                options,
                records,
                quadBitset,
                quadBitMask,
                quadTier2,
                quadTier2Mask,
                quadTable,
                quadTableMask,
                quadPostings,
                bigramStarts,
                bigramPostings,
                unigramStarts,
                unigramPostings,
                unanchored,
                unicodeFallback != null && unicodeFallback.Count > 0 ? unicodeFallback.ToArray() : null);
        }
        finally
        {
            if (hasQuad != null) ArrayPool<bool>.Shared.Return(hasQuad);
            if (chosenQuads != null) ArrayPool<uint>.Shared.Return(chosenQuads);
            if (chosenAnchor8 != null) ArrayPool<ulong>.Shared.Return(chosenAnchor8);
            if (chosenAnchorBack != null) ArrayPool<byte>.Shared.Return(chosenAnchorBack);
            if (chosenPureOff != null) ArrayPool<byte>.Shared.Return(chosenPureOff);
            if (chosenSlots != null) ArrayPool<int>.Shared.Return(chosenSlots);
            if (rentedQuadFreq != null) ArrayPool<ushort>.Shared.Return(rentedQuadFreq);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<ushort> qfLenOrEmpty(ushort[]? arr, int len) =>
        arr != null && len > 0 ? arr.AsSpan(0, len) : ReadOnlySpan<ushort>.Empty;

    private static void RecordQuadFrequencies(ReadOnlySpan<byte> raw, bool foldAscii, Span<ushort> quadFreq, uint quadFreqMask)
    {
        int runStart = 0;
        int len = raw.Length;
        while (runStart < len)
        {
            int rel = raw.Slice(runStart).IndexOfAny((byte)'*', (byte)'?');
            int runEnd = rel < 0 ? len : runStart + rel;
            if (runEnd - runStart >= 4)
            {
                uint q = (uint)FoldByte(raw[runStart], foldAscii)
                    | ((uint)FoldByte(raw[runStart + 1], foldAscii) << 8)
                    | ((uint)FoldByte(raw[runStart + 2], foldAscii) << 16);
                for (int k = runStart + 3; k < runEnd; k++)
                {
                    q = (q & 0x00FFFFFFu) | ((uint)FoldByte(raw[k], foldAscii) << 24);
                    int h = (int)(MixQuad(q) & quadFreqMask);
                    ushort cur = quadFreq[h];
                    if (cur < ushort.MaxValue) quadFreq[h] = (ushort)(cur + 1);
                    q >>= 8;
                }
            }
            runStart = runEnd + 1;
        }
    }

    private static bool TryPickRarestQuad(
        ReadOnlySpan<byte> raw,
        bool foldAscii,
        ReadOnlySpan<ushort> quadFreq,
        uint quadFreqMask,
        bool exactFreqs,
        out uint bestQ,
        out ulong bestAnchor8,
        out byte bestAnchorBackOffset,
        out byte pureContainsQuadOffset)
    {
        bestQ = 0;
        bestAnchor8 = 0;
        bestAnchorBackOffset = 0xFF;
        pureContainsQuadOffset = 0xFF;
        bool found = false;
        int bestScore = int.MaxValue;
        int bestRunStart = 0;
        int bestRunEnd = 0;
        int bestQOff = 0;
        int runStart = 0;
        int len = raw.Length;
        while (runStart < len)
        {
            int rel = raw.Slice(runStart).IndexOfAny((byte)'*', (byte)'?');
            int runEnd = rel < 0 ? len : runStart + rel;
            if (runEnd - runStart >= 4)
            {
                found = true;
                uint q = (uint)FoldByte(raw[runStart], foldAscii)
                    | ((uint)FoldByte(raw[runStart + 1], foldAscii) << 8)
                    | ((uint)FoldByte(raw[runStart + 2], foldAscii) << 16);
                for (int k = runStart + 3; k < runEnd; k++)
                {
                    q = (q & 0x00FFFFFFu) | ((uint)FoldByte(raw[k], foldAscii) << 24);
                    int qOff = k - 3;
                    if (quadFreq.IsEmpty)
                    {
                        bestQ = q;
                        bestRunStart = runStart;
                        bestRunEnd = runEnd;
                        bestQOff = qOff;
                        goto DonePick;
                    }
                    int score = quadFreq[(int)(MixQuad(q) & quadFreqMask)];
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestQ = q;
                        bestRunStart = runStart;
                        bestRunEnd = runEnd;
                        bestQOff = qOff;
                        if (exactFreqs && score <= 1 && (runEnd - runStart) >= 8)
                            goto DonePick;
                    }
                    q >>= 8;
                }
            }
            runStart = runEnd + 1;
        }

    DonePick:
        if (found)
        {
            if (bestRunEnd - bestRunStart >= 8)
            {
                int a8Start = bestQOff;
                if (a8Start + 8 > bestRunEnd) a8Start = bestRunEnd - 8;
                if (a8Start < bestRunStart) a8Start = bestRunStart;
                ulong a8 = 0;
                for (int j = 0; j < 8; j++)
                    a8 |= (ulong)FoldByte(raw[a8Start + j], foldAscii) << (j << 3);
                bestAnchor8 = a8;
                bestAnchorBackOffset = (byte)(bestQOff - a8Start);
            }

            if (bestRunStart == 1 && bestRunEnd == len - 1 && raw[0] == (byte)'*' && raw[len - 1] == (byte)'*' && (bestQOff - 1) < 255)
            {
                bool okAscii = !foldAscii;
                if (foldAscii)
                {
#if NET10_0_OR_GREATER
                    okAscii = System.Text.Ascii.IsValid(raw);
#else
                    okAscii = true;
                    for (int j = 1; j < len - 1; j++)
                        if (raw[j] >= 0x80) { okAscii = false; break; }
#endif
                }
                if (okAscii)
                    pureContainsQuadOffset = (byte)(bestQOff - 1);
            }
        }
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte FoldByte(byte b, bool foldAscii) =>
        foldAscii && (uint)(b - 'A') <= 25u ? (byte)(b | 0x20) : b;

    private static bool HasQuadLiteralRun(ReadOnlySpan<byte> raw, bool foldAscii, Span<ushort> quadFreq, uint quadFreqMask)
    {
        bool found = false;
        int runStart = 0;
        int len = raw.Length;
        while (runStart < len)
        {
            int rel = raw.Slice(runStart).IndexOfAny((byte)'*', (byte)'?');
            int runEnd = rel < 0 ? len : runStart + rel;
            int runLen = runEnd - runStart;
            if (runLen >= 4)
            {
                found = true;
                if (!quadFreq.IsEmpty)
                {
                    uint q = (uint)FoldByte(raw[runStart], foldAscii)
                        | ((uint)FoldByte(raw[runStart + 1], foldAscii) << 8)
                        | ((uint)FoldByte(raw[runStart + 2], foldAscii) << 16);
                    for (int k = runStart + 3; k < runEnd; k++)
                    {
                        q = (q & 0x00FFFFFFu) | ((uint)FoldByte(raw[k], foldAscii) << 24);
                        int h = (int)(MixQuad(q) & quadFreqMask);
                        ushort cur = quadFreq[h];
                        if (cur < ushort.MaxValue) quadFreq[h] = (ushort)(cur + 1);
                        q >>= 8;
                    }
                }
                else
                {
                    return true;
                }
            }
            runStart = runEnd + 1;
        }
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MixQuad(uint key)
    {
        uint h = key * 0x9E3779B1u;
        return h ^ (h >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MixQuad2(uint key)
    {
        uint h = key * 0x85EBCA6Bu;
        return h ^ (h >> 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint TableHash(uint mixed) => mixed ^ (mixed >> 13);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int HashBigram(byte b0, byte b1) => (((b0 * 257) ^ (b1 * 31)) + (b0 << 4)) & BigramMask;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryUtf16ToFoldedAscii(ReadOnlySpan<char> src, Span<byte> dst)
    {
        int len = src.Length;
#if NET10_0_OR_GREATER
        ref ushort s = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(src));
        ref byte d = ref MemoryMarshal.GetReference(dst);
        nuint i = 0;
        nuint n = (nuint)len;

        if (Vector128.IsHardwareAccelerated && n >= 16)
        {
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> upperA = Vector128.Create((byte)'A');
            Vector128<byte> range25 = Vector128.Create((byte)25);
            Vector128<byte> bit20 = Vector128.Create((byte)0x20);
            nuint last = n - 16;
            while (i < last)
            {
                Vector128<ushort> lo = Vector128.LoadUnsafe(ref s, i);
                Vector128<ushort> hi = Vector128.LoadUnsafe(ref s, i + 8);
                if (((lo | hi) & nonAsciiMask) != Vector128<ushort>.Zero)
                    return false;
                Vector128<byte> v = Vector128.Narrow(lo, hi);
                Vector128<byte> mask = Vector128.LessThanOrEqual(v - upperA, range25);
                Vector128.StoreUnsafe(v | (mask & bit20), ref d, i);
                i += 16;
            }
            Vector128<ushort> loLast = Vector128.LoadUnsafe(ref s, last);
            Vector128<ushort> hiLast = Vector128.LoadUnsafe(ref s, last + 8);
            if (((loLast | hiLast) & nonAsciiMask) != Vector128<ushort>.Zero)
                return false;
            Vector128<byte> vLast = Vector128.Narrow(loLast, hiLast);
            Vector128<byte> mLast = Vector128.LessThanOrEqual(vLast - upperA, range25);
            Vector128.StoreUnsafe(vLast | (mLast & bit20), ref d, last);
            return true;
        }
        for (; i < n; i++)
        {
            ushort c = Unsafe.Add(ref s, i);
            if (c > 0x7Fu) return false;
            Unsafe.Add(ref d, i) = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : (byte)c;
        }
        return true;
#else
        for (int i = 0; i < len; i++)
        {
            char c = src[i];
            if (c > 0x7F) return false;
            dst[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : (byte)c;
        }
        return true;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FoldAsciiToBuffer(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int len = src.Length;
#if NET10_0_OR_GREATER
        ref byte s = ref MemoryMarshal.GetReference(src);
        ref byte d = ref MemoryMarshal.GetReference(dst);
        nuint i = 0;
        nuint n = (nuint)len;

        if (Vector256.IsHardwareAccelerated && n >= 32)
        {
            Vector256<byte> upperA = Vector256.Create((byte)'A');
            Vector256<byte> range25 = Vector256.Create((byte)25);
            Vector256<byte> bit20 = Vector256.Create((byte)0x20);
            nuint last = n - 32;
            while (i < last)
            {
                Vector256<byte> v = Vector256.LoadUnsafe(ref s, i);
                Vector256<byte> mask = Vector256.LessThanOrEqual(v - upperA, range25);
                Vector256.StoreUnsafe(v | (mask & bit20), ref d, i);
                i += 32;
            }
            Vector256<byte> vLast = Vector256.LoadUnsafe(ref s, last);
            Vector256<byte> mLast = Vector256.LessThanOrEqual(vLast - upperA, range25);
            Vector256.StoreUnsafe(vLast | (mLast & bit20), ref d, last);
            return;
        }
        if (Vector128.IsHardwareAccelerated && n >= 16)
        {
            Vector128<byte> upperA = Vector128.Create((byte)'A');
            Vector128<byte> range25 = Vector128.Create((byte)25);
            Vector128<byte> bit20 = Vector128.Create((byte)0x20);
            nuint last = n - 16;
            while (i < last)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref s, i);
                Vector128<byte> mask = Vector128.LessThanOrEqual(v - upperA, range25);
                Vector128.StoreUnsafe(v | (mask & bit20), ref d, i);
                i += 16;
            }
            Vector128<byte> vLast = Vector128.LoadUnsafe(ref s, last);
            Vector128<byte> mLast = Vector128.LessThanOrEqual(vLast - upperA, range25);
            Vector128.StoreUnsafe(vLast | (mLast & bit20), ref d, last);
            return;
        }
        for (; i < n; i++)
        {
            byte c = Unsafe.Add(ref s, i);
            Unsafe.Add(ref d, i) = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
        }
#else
        for (int i = 0; i < len; i++)
        {
            byte c = src[i];
            dst[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
        }
#endif
    }

    internal bool TryMatchPreFolded(SlabArena arena, ReadOnlySpan<byte> originalInput, ReadOnlySpan<byte> foldedInput, out int patternId)
    {
        int asciiState = 0;

        if (_unanchored != null)
        {
            for (int i = 0; i < _unanchored.Length; i++)
            {
                ref readonly PatternRecord rec = ref _records[_unanchored[i]];
                if (MatchesRecord(arena, originalInput, in rec, ref asciiState))
                {
                    patternId = rec.PatternId;
                    return true;
                }
            }
        }

        if (_quadBitset != null && foldedInput.Length >= 4)
        {
            if (TryMatchQuad(arena, originalInput, foldedInput, ref asciiState, out patternId))
                return true;
        }

        if (_bigramStarts != null && foldedInput.Length >= 2 && TryMatchBigram<OrdinalCasePolicy>(arena, foldedInput, ref asciiState, out patternId))
            return true;

        if (_unigramStarts != null && foldedInput.Length >= 1 && TryMatchUnigram<OrdinalCasePolicy>(arena, foldedInput, ref asciiState, out patternId))
            return true;

        if (_unicodeFallback != null)
            return TryMatchUnicodeFallback(originalInput, out patternId);

        patternId = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchUnicodeFallback(ReadOnlySpan<byte> input, out int patternId)
    {
        var fallback = _unicodeFallback!;
        for (int i = 0; i < fallback.Length; i++)
        {
            var (pid, matcher) = fallback[i];
            if (matcher.IsMatch(input, WildcardEncoding.Utf8))
            {
                patternId = pid;
                return true;
            }
        }
        patternId = -1;
        return false;
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
#endif
    internal bool TryMatch<TCase>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
    {
        int asciiState = 0; // 0 = unknown, 1 = ascii, -1 = non-ascii

        // 1. Unanchored patterns (usually null; e.g., "*")
        if (_unanchored != null)
        {
            for (int i = 0; i < _unanchored.Length; i++)
            {
                ref readonly PatternRecord rec = ref _records[_unanchored[i]];
                if (MatchesRecord(arena, input, in rec, ref asciiState))
                {
                    patternId = rec.PatternId;
                    return true;
                }
            }
        }

        // 2. 4-byte quadgram rarest-anchor prefilter (primary fast path)
        if (_quadBitset != null && input.Length >= 4)
        {
            if (typeof(TCase) == typeof(OrdinalCasePolicy))
            {
                if (TryMatchQuad(arena, input, input, ref asciiState, out patternId))
                    return true;
            }
            else if (input.Length <= 256)
            {
                Span<byte> folded = stackalloc byte[256];
                FoldAsciiToBuffer(input, folded);
                if (TryMatchQuad(arena, input, folded.Slice(0, input.Length), ref asciiState, out patternId))
                    return true;
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(input.Length);
                try
                {
                    Span<byte> folded = rented.AsSpan(0, input.Length);
                    FoldAsciiToBuffer(input, folded);
                    if (TryMatchQuad(arena, input, folded, ref asciiState, out patternId))
                        return true;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        // 3. 2-byte rarest-anchor prefilter (cold helper so stackalloc stays out of hot frame)
        if (_bigramStarts != null && input.Length >= 2 && TryMatchBigram<TCase>(arena, input, ref asciiState, out patternId))
            return true;

        // 4. 1-byte rarest-anchor prefilter (cold helper)
        if (_unigramStarts != null && input.Length >= 1 && TryMatchUnigram<TCase>(arena, input, ref asciiState, out patternId))
            return true;

        // 5. Unicode culture-sensitive IgnoreCase fallback
        if (_unicodeFallback != null)
            return TryMatchUnicodeFallback(input, out patternId);

        patternId = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchBigram<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref int asciiState, out int patternId)
        where TCase : struct, ICasePolicy
    {
        TCase casePolicy = default;
        Span<ulong> seen = stackalloc ulong[BigramBuckets / 64];
        seen.Clear();
        byte prev = casePolicy.Fold(input[0]);
        for (int i = 1; i < input.Length; i++)
        {
            byte curr = casePolicy.Fold(input[i]);
            int h = HashBigram(prev, curr);
            prev = curr;

            int start = _bigramStarts![h];
            int end = _bigramStarts[h + 1];
            if (start == end) continue;

            int word = h >> 6;
            ulong bit = 1UL << (h & 63);
            if ((seen[word] & bit) != 0) continue;
            seen[word] |= bit;

            for (int p = start; p < end; p++)
            {
                ref readonly PatternRecord rec = ref _records[_bigramPostings![p]];
                if (MatchesRecord(arena, input, in rec, ref asciiState))
                {
                    patternId = rec.PatternId;
                    return true;
                }
            }
        }
        patternId = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryMatchUnigram<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref int asciiState, out int patternId)
        where TCase : struct, ICasePolicy
    {
        TCase casePolicy = default;
        Span<ulong> seen = stackalloc ulong[4];
        seen.Clear();
        for (int i = 0; i < input.Length; i++)
        {
            byte b = casePolicy.Fold(input[i]);
            int start = _unigramStarts![b];
            int end = _unigramStarts[b + 1];
            if (start == end) continue;

            int word = b >> 6;
            ulong bit = 1UL << (b & 63);
            if ((seen[word] & bit) != 0) continue;
            seen[word] |= bit;

            for (int p = start; p < end; p++)
            {
                ref readonly PatternRecord rec = ref _records[_unigramPostings![p]];
                if (MatchesRecord(arena, input, in rec, ref asciiState))
                {
                    patternId = rec.PatternId;
                    return true;
                }
            }
        }
        patternId = -1;
        return false;
    }

    private bool TryMatchQuad(SlabArena arena, ReadOnlySpan<byte> originalInput, ReadOnlySpan<byte> scanInput, ref int asciiState, out int patternId)
    {
        ulong[] bitset = _quadBitset!;
        uint wordMask = _quadBitMask;
#if NET10_0_OR_GREATER
        ref ulong bitRef = ref MemoryMarshal.GetArrayDataReference(bitset);
        ref byte srcRef = ref MemoryMarshal.GetReference(scanInput);
        nuint end = (nuint)(scanInput.Length - 3);
        nuint i = 0;

        // 4-way ILP unrolled scan over 4-byte windows with 2-bit register-blocked Bloom filter (1 load/window).
        // Re-read q/h only inside the cold hit path so the hot loop stays spill-free.
        if (scanInput.Length >= 8)
        {
            nuint unrollEnd = (nuint)(scanInput.Length - 7);
            for (; i < unrollEnd; i += 4)
            {
                ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, i));

                uint h0 = MixQuad((uint)w);
                uint h1 = MixQuad((uint)(w >> 8));
                uint h2 = MixQuad((uint)(w >> 16));
                uint h3 = MixQuad((uint)(w >> 24));

                ulong k0 = (1UL << (int)h0) | (1UL << (int)(h0 >> 6));
                ulong k1 = (1UL << (int)h1) | (1UL << (int)(h1 >> 6));
                ulong k2 = (1UL << (int)h2) | (1UL << (int)(h2 >> 6));
                ulong k3 = (1UL << (int)h3) | (1UL << (int)(h3 >> 6));

                ulong d0 = ~Unsafe.Add(ref bitRef, (nuint)((h0 >> 12) & wordMask)) & k0;
                ulong d1 = ~Unsafe.Add(ref bitRef, (nuint)((h1 >> 12) & wordMask)) & k1;
                ulong d2 = ~Unsafe.Add(ref bitRef, (nuint)((h2 >> 12) & wordMask)) & k2;
                ulong d3 = ~Unsafe.Add(ref bitRef, (nuint)((h3 >> 12) & wordMask)) & k3;

                if (d0 != 0 && d1 != 0 && d2 != 0 && d3 != 0)
                    continue;

                if (ProbeQuadWindow4(arena, originalInput, scanInput, ref srcRef, i, d0 == 0, d1 == 0, d2 == 0, d3 == 0, ref asciiState, out patternId))
                    return true;
            }
        }

        for (; i < end; i++)
        {
            uint q = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, i));
            uint h = MixQuad(q);
            ulong k = (1UL << (int)h) | (1UL << (int)(h >> 6));
            if ((Unsafe.Add(ref bitRef, (nuint)((h >> 12) & wordMask)) & k) == k)
            {
                if (ProbeQuadBucket(arena, originalInput, scanInput, (int)i, q, h, ref asciiState, out patternId))
                    return true;
            }
        }
#else
        int end = scanInput.Length - 3;
        for (int i = 0; i < end; i++)
        {
            uint q = BinaryPrimitives.ReadUInt32LittleEndian(scanInput.Slice(i));
            uint h = MixQuad(q);
            ulong k = (1UL << (int)(h & 63)) | (1UL << (int)((h >> 6) & 63));
            if ((bitset[(h >> 12) & wordMask] & k) == k)
            {
                if (ProbeQuadBucket(arena, originalInput, scanInput, i, q, h, ref asciiState, out patternId))
                    return true;
            }
        }
#endif

        patternId = -1;
        return false;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ProbeQuadWindow4(
        SlabArena arena,
        ReadOnlySpan<byte> originalInput,
        ReadOnlySpan<byte> scanInput,
        ref byte srcRef,
        nuint i,
        bool hit0,
        bool hit1,
        bool hit2,
        bool hit3,
        ref int asciiState,
        out int patternId)
    {
        ulong w = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref srcRef, i));
        if (hit0)
        {
            uint q0 = (uint)w;
            if (ProbeQuadBucket(arena, originalInput, scanInput, (int)i, q0, MixQuad(q0), ref asciiState, out patternId))
                return true;
        }
        if (hit1)
        {
            uint q1 = (uint)(w >> 8);
            if (ProbeQuadBucket(arena, originalInput, scanInput, (int)i + 1, q1, MixQuad(q1), ref asciiState, out patternId))
                return true;
        }
        if (hit2)
        {
            uint q2 = (uint)(w >> 16);
            if (ProbeQuadBucket(arena, originalInput, scanInput, (int)i + 2, q2, MixQuad(q2), ref asciiState, out patternId))
                return true;
        }
        if (hit3)
        {
            uint q3 = (uint)(w >> 24);
            if (ProbeQuadBucket(arena, originalInput, scanInput, (int)i + 3, q3, MixQuad(q3), ref asciiState, out patternId))
                return true;
        }
        patternId = -1;
        return false;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ProbeQuadBucket(SlabArena arena, ReadOnlySpan<byte> originalInput, ReadOnlySpan<byte> scanInput, int matchPos, uint key, uint mixedHash, ref int asciiState, out int patternId)
    {
        ulong[]? tier2 = _quadTier2;
        if (tier2 != null)
        {
            uint h2 = MixQuad2(key);
            uint w2 = (h2 >> 12) & _quadTier2Mask;
            ulong mask2 = (1UL << (int)(h2 & 63)) | (1UL << (int)((h2 >> 6) & 63));
#if NET10_0_OR_GREATER
            if ((Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tier2), (nuint)w2) & mask2) != mask2)
#else
            if ((tier2[w2] & mask2) != mask2)
#endif
            {
                patternId = -1;
                return false;
            }
        }

        QuadBucket[] table = _quadTable!;
        uint tableMask = _quadTableMask;
        uint slot = TableHash(mixedHash) & tableMask;

        while (true)
        {
#if NET10_0_OR_GREATER
            ref readonly QuadBucket bucket = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(table), (nuint)slot);
#else
            ref readonly QuadBucket bucket = ref table[slot];
#endif
            int count = bucket.Count;
            if (count == 0)
            {
                patternId = -1;
                return false;
            }
            if (bucket.Key == key)
            {
                int start = bucket.Start;
                int end = start + count;
                QuadPosting[] postings = _quadPostings!;
                PatternRecord[] records = _records;
                int scanLen = scanInput.Length;
#if NET10_0_OR_GREATER
                ref byte scanRef = ref MemoryMarshal.GetReference(scanInput);
#endif
                for (int p = start; p < end; p++)
                {
                    ref readonly QuadPosting posting = ref postings[p];
                    if (posting.HasAnchor8 != 0)
                    {
                        int a8Pos = matchPos - posting.AnchorBackOffset;
                        if (a8Pos < 0 || a8Pos + 8 > scanLen)
                            continue;
#if NET10_0_OR_GREATER
                        if (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref scanRef, (nuint)a8Pos)) != posting.Anchor8)
                            continue;
#else
                        if (BinaryPrimitives.ReadUInt64LittleEndian(scanInput.Slice(a8Pos)) != posting.Anchor8)
                            continue;
#endif
                    }
                    ref readonly PatternRecord rec = ref records[posting.RecordIndex];
                    if (posting.PureContainsQuadOffset != 0xFF && !_useStaticFallback)
                    {
                        int litLen = rec.Length - 2;
                        int litStart = matchPos - posting.PureContainsQuadOffset;
                        if (litStart < 0 || litStart + litLen > scanLen)
                            continue;

                        ReadOnlySpan<byte> patSpan = arena.GetSpan(rec.ArenaAddr, rec.Length).Slice(1, litLen);
                        ReadOnlySpan<byte> inSlice = scanInput.Slice(litStart, litLen);
                        bool litEq = _caseBehavior != 0
                            ? default(AsciiIgnoreCasePolicy).SequenceEqual(patSpan, inSlice)
                            : inSlice.SequenceEqual(patSpan);
                        if (!litEq)
                            continue;

                        if (_singleline || originalInput.IndexOf((byte)'\n') < 0)
                        {
                            patternId = rec.PatternId;
                            return true;
                        }
                    }
                    if (MatchesRecord(arena, originalInput, in rec, ref asciiState))
                    {
                        patternId = rec.PatternId;
                        return true;
                    }
                }
                patternId = -1;
                return false;
            }
            slot = (slot + 1) & tableMask;
        }
    }

#if NET10_0_OR_GREATER
    [SkipLocalsInit]
    internal bool MatchAll<TCase, TVisitor>(SlabArena arena, scoped ReadOnlySpan<byte> input, ref TVisitor visitor)
        where TCase : struct, ICasePolicy
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        TCase casePolicy = default;
        int asciiState = 0;

        if (_unanchored != null)
        {
            for (int i = 0; i < _unanchored.Length; i++)
            {
                ref readonly PatternRecord rec = ref _records[_unanchored[i]];
                if (MatchesRecord(arena, input, in rec, ref asciiState) && !visitor.Visit(rec.PatternId))
                    return false;
            }
        }

        if (_quadBitset != null && input.Length >= 4)
        {
            if (typeof(TCase) == typeof(OrdinalCasePolicy))
            {
                if (!MatchAllQuad(arena, input, input, ref asciiState, ref visitor))
                    return false;
            }
            else if (input.Length <= 256)
            {
                Span<byte> folded = stackalloc byte[256];
                FoldAsciiToBuffer(input, folded);
                if (!MatchAllQuad(arena, input, folded.Slice(0, input.Length), ref asciiState, ref visitor))
                    return false;
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(input.Length);
                try
                {
                    Span<byte> folded = rented.AsSpan(0, input.Length);
                    FoldAsciiToBuffer(input, folded);
                    if (!MatchAllQuad(arena, input, folded, ref asciiState, ref visitor))
                        return false;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        if (_bigramStarts != null && input.Length >= 2)
        {
            Span<ulong> seen = stackalloc ulong[BigramBuckets / 64];
            seen.Clear();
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
                    if (MatchesRecord(arena, input, in rec, ref asciiState) && !visitor.Visit(rec.PatternId))
                        return false;
                }
            }
        }

        if (_unigramStarts != null && input.Length >= 1)
        {
            Span<ulong> seen = stackalloc ulong[4];
            seen.Clear();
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
                    if (MatchesRecord(arena, input, in rec, ref asciiState) && !visitor.Visit(rec.PatternId))
                        return false;
                }
            }
        }

        if (_unicodeFallback != null)
        {
            for (int i = 0; i < _unicodeFallback.Length; i++)
            {
                var (pid, matcher) = _unicodeFallback[i];
                if (matcher.IsMatch(input, WildcardEncoding.Utf8) && !visitor.Visit(pid))
                    return false;
            }
        }

        return true;
    }

    internal void MatchAll<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy =>
        MatchAll<TCase, SpanMatchCollector>(arena, input, ref collector);

    [SkipLocalsInit]
    private bool MatchAllQuad<TVisitor>(SlabArena arena, scoped ReadOnlySpan<byte> originalInput, scoped ReadOnlySpan<byte> scanInput, ref int asciiState, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        ulong[] bitset = _quadBitset!;
        uint wordMask = _quadBitMask;

        Span<uint> seenInline = stackalloc uint[16];
        int seenCount = 0;
        HashSet<uint>? seenOverflow = null;

        ref ulong bitRef = ref MemoryMarshal.GetArrayDataReference(bitset);
        ref byte srcRef = ref MemoryMarshal.GetReference(scanInput);
        nuint end = (nuint)(scanInput.Length - 3);

        for (nuint i = 0; i < end; i++)
        {
            uint q = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, i));
            uint h = MixQuad(q);
            ulong k = (1UL << (int)h) | (1UL << (int)(h >> 6));
            if ((Unsafe.Add(ref bitRef, (nuint)((h >> 12) & wordMask)) & k) != k)
                continue;

            if (!ProbeQuadBucketAll(arena, originalInput, q, h, ref asciiState, seenInline, ref seenCount, ref seenOverflow, ref visitor))
                return false;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ProbeQuadBucketAll<TVisitor>(
        SlabArena arena,
        scoped ReadOnlySpan<byte> originalInput,
        uint key,
        uint mixedHash,
        ref int asciiState,
        scoped Span<uint> seenInline,
        ref int seenCount,
        ref HashSet<uint>? seenOverflow,
        ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        ulong[]? tier2 = _quadTier2;
        if (tier2 != null)
        {
            uint h2 = MixQuad2(key);
            uint w2 = (h2 >> 12) & _quadTier2Mask;
            ulong mask2 = (1UL << (int)(h2 & 63)) | (1UL << (int)((h2 >> 6) & 63));
            if ((Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(tier2), (nuint)w2) & mask2) != mask2)
                return true;
        }

        QuadBucket[] table = _quadTable!;
        uint tableMask = _quadTableMask;
        uint slot = TableHash(mixedHash) & tableMask;

        while (true)
        {
            ref readonly QuadBucket bucket = ref table[slot];
            int count = bucket.Count;
            if (count == 0) return true;
            if (bucket.Key == key)
            {
                if (seenOverflow != null)
                {
                    if (!seenOverflow.Add(key)) return true;
                }
                else
                {
                    for (int s = 0; s < seenCount; s++)
                        if (seenInline[s] == key) return true;
                    if (seenCount < seenInline.Length)
                    {
                        seenInline[seenCount++] = key;
                    }
                    else
                    {
                        seenOverflow = new HashSet<uint>(seenCount + 4);
                        for (int s = 0; s < seenCount; s++) seenOverflow.Add(seenInline[s]);
                        seenOverflow.Add(key);
                    }
                }

                int start = bucket.Start;
                int end = start + count;
                QuadPosting[] postings = _quadPostings!;
                PatternRecord[] records = _records;
                for (int p = start; p < end; p++)
                {
                    ref readonly PatternRecord rec = ref records[postings[p].RecordIndex];
                    if (MatchesRecord(arena, originalInput, in rec, ref asciiState) && !visitor.Visit(rec.PatternId))
                        return false;
                }
                return true;
            }
            slot = (slot + 1) & tableMask;
        }
    }
#else
    internal void MatchAll<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
    {
        TCase casePolicy = default;
        int asciiState = 0;

        if (_unanchored != null)
        {
            for (int i = 0; i < _unanchored.Length; i++)
            {
                ref readonly PatternRecord rec = ref _records[_unanchored[i]];
                if (MatchesRecord(arena, input, in rec, ref asciiState))
                    collector.Add(rec.PatternId);
            }
        }

        if (_quadBitset != null && input.Length >= 4)
        {
            if (typeof(TCase) == typeof(OrdinalCasePolicy))
            {
                MatchAllQuad(arena, input, input, ref asciiState, ref collector);
            }
            else if (input.Length <= 256)
            {
                Span<byte> folded = stackalloc byte[256];
                FoldAsciiToBuffer(input, folded);
                MatchAllQuad(arena, input, folded.Slice(0, input.Length), ref asciiState, ref collector);
            }
            else
            {
                byte[] rented = ArrayPool<byte>.Shared.Rent(input.Length);
                try
                {
                    Span<byte> folded = rented.AsSpan(0, input.Length);
                    FoldAsciiToBuffer(input, folded);
                    MatchAllQuad(arena, input, folded, ref asciiState, ref collector);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        if (_bigramStarts != null && input.Length >= 2)
        {
            Span<ulong> seen = stackalloc ulong[BigramBuckets / 64];
            seen.Clear();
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
                    if (MatchesRecord(arena, input, in rec, ref asciiState))
                        collector.Add(rec.PatternId);
                }
            }
        }

        if (_unigramStarts != null && input.Length >= 1)
        {
            Span<ulong> seen = stackalloc ulong[4];
            seen.Clear();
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
                    if (MatchesRecord(arena, input, in rec, ref asciiState))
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

    private void MatchAllQuad(SlabArena arena, ReadOnlySpan<byte> originalInput, scoped ReadOnlySpan<byte> scanInput, ref int asciiState, ref SpanMatchCollector collector)
    {
        ulong[] bitset = _quadBitset!;
        uint wordMask = _quadBitMask;

        Span<uint> seenInline = stackalloc uint[16];
        int seenCount = 0;
        HashSet<uint>? seenOverflow = null;

        int end = scanInput.Length - 3;
        for (int i = 0; i < end; i++)
        {
            uint q = BinaryPrimitives.ReadUInt32LittleEndian(scanInput.Slice(i));
            uint h = MixQuad(q);
            ulong k = (1UL << (int)(h & 63)) | (1UL << (int)((h >> 6) & 63));
            if ((bitset[(h >> 12) & wordMask] & k) != k)
                continue;

            ProbeQuadBucketAll(arena, originalInput, q, h, ref asciiState, seenInline, ref seenCount, ref seenOverflow, ref collector);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ProbeQuadBucketAll(
        SlabArena arena,
        ReadOnlySpan<byte> originalInput,
        uint key,
        uint mixedHash,
        ref int asciiState,
        scoped Span<uint> seenInline,
        ref int seenCount,
        ref HashSet<uint>? seenOverflow,
        ref SpanMatchCollector collector)
    {
        ulong[]? tier2 = _quadTier2;
        if (tier2 != null)
        {
            uint h2 = MixQuad2(key);
            uint w2 = (h2 >> 12) & _quadTier2Mask;
            ulong mask2 = (1UL << (int)(h2 & 63)) | (1UL << (int)((h2 >> 6) & 63));
            if ((tier2[w2] & mask2) != mask2)
                return;
        }

        QuadBucket[] table = _quadTable!;
        uint tableMask = _quadTableMask;
        uint slot = TableHash(mixedHash) & tableMask;

        while (true)
        {
            ref readonly QuadBucket bucket = ref table[slot];
            int count = bucket.Count;
            if (count == 0) return;
            if (bucket.Key == key)
            {
                if (seenOverflow != null)
                {
                    if (!seenOverflow.Add(key)) return;
                }
                else
                {
                    for (int s = 0; s < seenCount; s++)
                        if (seenInline[s] == key) return;
                    if (seenCount < seenInline.Length)
                    {
                        seenInline[seenCount++] = key;
                    }
                    else
                    {
                        seenOverflow = new HashSet<uint>(seenCount + 4);
                        for (int s = 0; s < seenCount; s++) seenOverflow.Add(seenInline[s]);
                        seenOverflow.Add(key);
                    }
                }

                int start = bucket.Start;
                int end = start + count;
                QuadPosting[] postings = _quadPostings!;
                PatternRecord[] records = _records;
                for (int p = start; p < end; p++)
                {
                    ref readonly PatternRecord rec = ref records[postings[p].RecordIndex];
                    if (MatchesRecord(arena, originalInput, in rec, ref asciiState))
                        collector.Add(rec.PatternId);
                }
                return;
            }
            slot = (slot + 1) & tableMask;
        }
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool MatchesRecord(SlabArena arena, ReadOnlySpan<byte> input, in PatternRecord rec, ref int asciiState)
    {
        if (input.Length < rec.MinLength) return false;
        ReadOnlySpan<byte> pattern = arena.GetSpan(rec.ArenaAddr, rec.Length);
        if (_useStaticFallback)
            return ByteWildcardEngine.IsMatchStatic(input, pattern, _options, WildcardEncoding.Utf8);

        if (asciiState == 0)
            asciiState = ByteWildcardEngine.IsAscii(input) ? 1 : -1;

        return asciiState > 0
            ? ByteWildcardEngine.MatchAsciiCore(input, pattern, _singleline, _caseBehavior)
            : ByteWildcardEngine.MatchUtf8Core(input, pattern, _singleline, _caseBehavior);
    }
}

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
#endif

namespace Tedd;

/// <summary>
/// Cache-line-colocated open-addressed hash table for exact literals and optional delimiter-anchored
/// suffix wildcards (*&lt;delim&gt;&lt;body&gt;, e.g. *.example.com or */api/v1) stored in SlabArena.
/// Each 64-byte bucket holds 7 1-byte SWAR tags + 1 overflow byte + 7 packed 8-byte entries
/// (ArenaAddr32 | Len16 | H3_14 | FlagExact | FlagSuffix).
/// Identical normalized keys share one Bucket64 slot and SlabArena string; duplicate PatternIds
/// are stored in a GC-free sorted ulong[] side table consulted only by MatchAll.
/// </summary>
internal sealed class ExactHashIndex
{
    private const ulong HashMul1 = 0x9E3779B185EBCA87UL;
    private const ulong HashMul2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong HashMul3 = 0x165667B19E3779F9UL;
#if NET10_0_OR_GREATER
    private const ulong OverflowFlag = 0x0100000000000000UL;
#endif
    private const int SlotsPerBucket = 7;
    private const int LongLengthSentinel = 65535;
    private const int BuildPartitions = 16;

    // High 32 bits of packed Bucket64 entry: [Len16 (0..15)][H3_14 (16..29)][FlagExact (30)][FlagSuffix (31)]
    private const uint FlagExactMeta = 0x40000000u;
    private const uint FlagSuffixMeta = 0x80000000u;
    private const uint ExactMatchMask = 0x7FFFFFFFu;  // masks out FlagSuffixMeta; requires FlagExactMeta == 1
    private const uint SuffixMatchMask = 0xBFFFFFFFu; // masks out FlagExactMeta; requires FlagSuffixMeta == 1
    private const ulong FlagExactPacked = (ulong)FlagExactMeta << 32;
    private const ulong FlagSuffixPacked = (ulong)FlagSuffixMeta << 32;

    internal readonly struct BuildItem
    {
        internal readonly uint SrcAddr;
        internal readonly int SrcOffset;
        internal readonly int Length;
        internal readonly int PatternId;
        internal readonly byte Kind; // 0 = Exact, 1 = DelimitedSuffix (stripped of leading delimiter)

        internal BuildItem(uint srcAddr, int srcOffset, int length, int patternId, byte kind)
        {
            SrcAddr = srcAddr;
            SrcOffset = srcOffset;
            Length = length;
            PatternId = patternId;
            Kind = kind;
        }
    }

    private readonly byte[] _bucketsRaw;
    private readonly int _bucketBaseOffset;
    private readonly int _bucketMask;
    private readonly ulong[]? _bloom;
    private readonly int _bloomShift;
    private readonly bool _hasExact;
    private readonly bool _hasDelimSuffix;
    private readonly bool _dualHeader; // true when both Exact and DelimSuffix exist -> 8-byte [ExactPid][SuffixPid] header
    private readonly byte _delimiter;
    private readonly int _minBodyDelims;
    private readonly int _exactMinLen;
    private readonly int _exactMaxLen;
    private readonly ulong _exactLenMask;
    private readonly int _suffixMinLen;
    private readonly int _suffixMaxLen;
    private readonly ulong _suffixLenMask;
    private readonly bool _usePartialHash;
    private readonly bool _allAscii;
    // Sorted pairs: (primaryPatternId << 32) | dupPatternId. Zero GC references!
    private readonly ulong[]? _duplicatePairs;
    // Subsumed exact/suffix entries (strict subdomains of a *.parent suffix in this primary index).
    // Never touched by IsMatch/TryMatch/TryMatchBatch; consulted only by MatchAll after a primary suffix hit!
    private ExactHashIndex? _subsumed;

    private ExactHashIndex(
        byte[] bucketsRaw,
        int bucketBaseOffset,
        int bucketMask,
        ulong[]? bloom,
        int bloomShift,
        bool hasExact,
        bool hasDelimSuffix,
        byte delimiter,
        int minBodyDelims,
        int exactMinLen,
        int exactMaxLen,
        ulong exactLenMask,
        int suffixMinLen,
        int suffixMaxLen,
        ulong suffixLenMask,
        bool usePartialHash,
        bool allAscii,
        ulong[]? duplicatePairs)
    {
        _bucketsRaw = bucketsRaw;
        _bucketBaseOffset = bucketBaseOffset;
        _bucketMask = bucketMask;
        _bloom = bloom;
        _bloomShift = bloomShift;
        _hasExact = hasExact;
        _hasDelimSuffix = hasDelimSuffix;
        _dualHeader = hasExact && hasDelimSuffix;
        _delimiter = delimiter;
        _minBodyDelims = minBodyDelims;
        _exactMinLen = exactMinLen;
        _exactMaxLen = exactMaxLen;
        _exactLenMask = exactLenMask;
        _suffixMinLen = suffixMinLen;
        _suffixMaxLen = suffixMaxLen;
        _suffixLenMask = suffixLenMask;
        _usePartialHash = usePartialHash;
        _allAscii = allAscii;
        _duplicatePairs = duplicatePairs;
    }

    private readonly struct PartitionEntry
    {
        internal readonly ulong Hash;
        internal readonly int ItemIndex;

        internal PartitionEntry(ulong hash, int itemIndex)
        {
            Hash = hash;
            ItemIndex = itemIndex;
        }
    }

    private struct UniqueRecord
    {
        internal int SlotByteOffset;
        internal int PrimaryItemIndex; // index of item providing key bytes
        internal int ExactPatternId;   // -1 if none
        internal int SuffixPatternId;  // -1 if none
    }

    internal static unsafe ExactHashIndex Build(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        bool hasExact,
        bool hasDelimSuffix,
        byte delimiter,
        bool asciiIgnoreCase,
        bool singleline,
        PatternSource source)
    {
        int n = items.Length;
        if (n == 0)
            return new ExactHashIndex(new byte[2 << 6], 0, 1, null, 0, false, false, 0, 0, int.MaxValue, -1, 0, int.MaxValue, -1, 0, true, true, null);

        bool usePartialHash = ShouldUsePartialHash(items, asciiIgnoreCase, source);
        return BuildCore(arena, items, hasExact, hasDelimSuffix, delimiter, asciiIgnoreCase, singleline, usePartialHash, enableSubsumption: true, buildBloom: true, source, null, 0, false, 0);
    }

    private static unsafe ExactHashIndex BuildCore(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        bool hasExact,
        bool hasDelimSuffix,
        byte delimiter,
        bool asciiIgnoreCase,
        bool singleline,
        bool usePartialHash,
        bool enableSubsumption,
        bool buildBloom,
        PatternSource source,
        ulong[]? precomputedHashes,
        int precomputedUniqueCount,
        bool precomputedAllAscii,
        int precomputedMinBodyDelims)
    {
        int n = items.Length;
        if (n == 0)
            return new ExactHashIndex(new byte[2 << 6], 0, 1, null, 0, false, false, 0, 0, int.MaxValue, -1, 0, int.MaxValue, -1, 0, true, true, null);

        if (n >= 4096 && Environment.ProcessorCount > 1)
        {
            fixed (BuildItem* itemsPtr = &MemoryMarshal.GetReference(items))
            {
                return BuildParallel(arena, itemsPtr, n, hasExact, hasDelimSuffix, delimiter, asciiIgnoreCase, singleline, usePartialHash, enableSubsumption, buildBloom, source, precomputedHashes, precomputedUniqueCount, precomputedAllAscii, precomputedMinBodyDelims, forceFullSizing: false);
            }
        }

        return BuildSequential(arena, items, hasExact, hasDelimSuffix, delimiter, asciiIgnoreCase, usePartialHash, buildBloom, source);
    }

    private static unsafe ExactHashIndex BuildParallel(
        SlabArenaWriter arena,
        BuildItem* itemsPtr,
        int n,
        bool hasExact,
        bool hasDelimSuffix,
        byte delimiter,
        bool asciiIgnoreCase,
        bool singleline,
        bool usePartialHash,
        bool enableSubsumption,
        bool buildBloom,
        PatternSource source,
        ulong[]? precomputedHashes,
        int precomputedUniqueCount,
        bool precomputedAllAscii,
        int precomputedMinBodyDelims,
        bool forceFullSizing)
    {
        bool dualHeader = hasExact && hasDelimSuffix;
        int baseHeaderSize = dualHeader ? 8 : 4;

        int numChunks = Math.Min(Environment.ProcessorCount, Math.Max(2, (n + 1023) >> 10));
        int chunkSize = (n + numChunks - 1) / numChunks;
        int actualChunks = (n + chunkSize - 1) / chunkSize;

        nint itemsAddr = (nint)itemsPtr;
        bool ownsHashes = precomputedHashes == null;
        ulong[] hashes = precomputedHashes ?? ArrayPool<ulong>.Shared.Rent(n);
        var chunkExMin = new int[actualChunks];
        var chunkExMax = new int[actualChunks];
        var chunkExMask = new ulong[actualChunks];
        var chunkSfMin = new int[actualChunks];
        var chunkSfMax = new int[actualChunks];
        var chunkSfMask = new ulong[actualChunks];
        var chunkMinBodyDelims = new int[actualChunks];
        var chunkAllAscii = new bool[actualChunks];
        var chunkSampleEntries = ownsHashes ? new List<(ulong Hash, int ItemIndex)>[actualChunks] : null;
        int retryMode = 0; // 1 = retry full hash, 2 = retry full sizing + full hash

        try
        {
            int exMinLen = int.MaxValue, exMaxLen = -1;
            ulong exLenMask = 0;
            int sfMinLen = int.MaxValue, sfMaxLen = -1;
            ulong sfLenMask = 0;
            int minBodyDelims = precomputedMinBodyDelims;
            bool allAscii = precomputedAllAscii;
            int sizingCount;

            if (ownsHashes)
            {
                // Pass 1: Parallel hash + length/delimiter metadata + 1-in-256 cardinality sample directly from source.
                Parallel.For(0, actualChunks, c =>
                {
                    int s = c * chunkSize;
                    int e = Math.Min(n, s + chunkSize);
                    BuildItem* pItems = (BuildItem*)itemsAddr;
                    int exMin = int.MaxValue, exMax = -1;
                    ulong exMask = 0;
                    int sfMin = int.MaxValue, sfMax = -1;
                    ulong sfMask = 0;
                    int minDelims = int.MaxValue;
                    bool cAscii = true;
                    var samples = new List<(ulong Hash, int ItemIndex)>(Math.Max(8, (e - s) >> 8));
                    ulong emptyHash = HashOrdinalBytes(ReadOnlySpan<byte>.Empty, usePartialHash);

                    for (int i = s; i < e; i++)
                    {
                        BuildItem item = pItems[i];
                        int length = item.Length;
                        if (item.Kind == 0)
                        {
                            if (length < exMin) exMin = length;
                            if (length > exMax) exMax = length;
                            if (length < 64) exMask |= 1UL << length;
                        }
                        else
                        {
                            if (length < sfMin) sfMin = length;
                            if (length > sfMax) sfMax = length;
                            if (length < 64) sfMask |= 1UL << length;
                        }

                        ulong h;
                        if (length == 0)
                        {
                            h = emptyHash;
                            if (item.Kind != 0) minDelims = 0;
                        }
                        else
                        {
                            ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, length);
                            h = asciiIgnoreCase
                                ? HashAsciiIgnoreCaseBytes(raw, usePartialHash)
                                : HashOrdinalBytes(raw, usePartialHash);
#if NET10_0_OR_GREATER
                            if (cAscii && !Ascii.IsValid(raw)) cAscii = false;
#else
                            cAscii = false;
#endif
                            if (item.Kind != 0 && minDelims > 0)
                            {
                                int dc = CountByte(raw, delimiter);
                                if (dc < minDelims) minDelims = dc;
                            }
                        }

                        hashes[i] = h;
                        if ((h & 255UL) == 0)
                            samples.Add((h, i));
                    }

                    chunkExMin[c] = exMin;
                    chunkExMax[c] = exMax;
                    chunkExMask[c] = exMask;
                    chunkSfMin[c] = sfMin;
                    chunkSfMax[c] = sfMax;
                    chunkSfMask[c] = sfMask;
                    chunkMinBodyDelims[c] = minDelims;
                    chunkAllAscii[c] = cAscii;
                    chunkSampleEntries![c] = samples;
                });

                minBodyDelims = int.MaxValue;
                allAscii = true;
                int sampleTotal = 0;
                for (int c = 0; c < actualChunks; c++)
                {
                    if (chunkExMin[c] < exMinLen) exMinLen = chunkExMin[c];
                    if (chunkExMax[c] > exMaxLen) exMaxLen = chunkExMax[c];
                    exLenMask |= chunkExMask[c];
                    if (chunkSfMin[c] < sfMinLen) sfMinLen = chunkSfMin[c];
                    if (chunkSfMax[c] > sfMaxLen) sfMaxLen = chunkSfMax[c];
                    sfLenMask |= chunkSfMask[c];
                    if (chunkMinBodyDelims[c] < minBodyDelims) minBodyDelims = chunkMinBodyDelims[c];
                    allAscii &= chunkAllAscii[c];
                    sampleTotal += chunkSampleEntries![c].Count;
                }
                if (!hasDelimSuffix || minBodyDelims == int.MaxValue) minBodyDelims = 0;

                sizingCount = n;
                if (!forceFullSizing && sampleTotal >= 64)
                {
                    // Distinguish true duplicate keys from partial-hash collisions!
                    var sampleSeen = new Dictionary<ulong, int>(sampleTotal);
                    int uniqueKeySamples = 0;
                    int sampleHashCollisions = 0;
                    for (int c = 0; c < actualChunks; c++)
                    {
                        var list = chunkSampleEntries![c];
                        for (int i = 0; i < list.Count; i++)
                        {
                            var (sh, itemIdx) = list[i];
                            if (sampleSeen.TryGetValue(sh, out int prevIdx))
                            {
                                BuildItem a = itemsPtr[prevIdx];
                                BuildItem b = itemsPtr[itemIdx];
                                if (!KeysEqual(a.SrcAddr, a.SrcOffset, a.Length, b.SrcAddr, b.SrcOffset, b.Length, asciiIgnoreCase, source))
                                {
                                    sampleHashCollisions++;
                                    uniqueKeySamples++;
                                }
                            }
                            else
                            {
                                sampleSeen.Add(sh, itemIdx);
                                uniqueKeySamples++;
                            }
                        }
                    }

                    // If partial hashing exhibits > 5% true collisions across the dataset, fall back to full hashing immediately.
                    if (usePartialHash && sampleHashCollisions * 20 > sampleTotal)
                    {
                        retryMode = 1;
                        goto CleanupAndRetry;
                    }

                    if (uniqueKeySamples * 100 < sampleTotal * 95)
                    {
                        long estUnique = (long)uniqueKeySamples * 256L;
                        long padded = (estUnique * 108L) / 100L;
                        sizingCount = (int)Math.Min(n, Math.Max(64L, padded));
                    }
                }
            }
            else
            {
                // Fast metadata-only scan when hashes and cardinality are already computed (subsumption split!).
                for (int i = 0; i < n; i++)
                {
                    BuildItem item = itemsPtr[i];
                    int length = item.Length;
                    if (item.Kind == 0)
                    {
                        if (length < exMinLen) exMinLen = length;
                        if (length > exMaxLen) exMaxLen = length;
                        if (length < 64) exLenMask |= 1UL << length;
                    }
                    else
                    {
                        if (length < sfMinLen) sfMinLen = length;
                        if (length > sfMaxLen) sfMaxLen = length;
                        if (length < 64) sfLenMask |= 1UL << length;
                    }
                }
                if (!hasDelimSuffix) minBodyDelims = 0;
                sizingCount = forceFullSizing ? n : (precomputedUniqueCount > 0 ? precomputedUniqueCount : n);
            }

            int bucketCount = BuildPartitions;
            long targetBuckets = ((long)sizingCount * 100 + (65 * SlotsPerBucket - 1)) / (65 * SlotsPerBucket);
            while (bucketCount < targetBuckets) bucketCount <<= 1;

            int bucketMask = bucketCount - 1;
            int bucketBits = Log2Pow2(bucketCount);
            int partShift = bucketBits - 4; // BuildPartitions == 16
            int bucketsPerPart = bucketCount >> 4;

            AllocateBuckets(bucketCount, out byte[] bucketsRaw, out int bucketBaseOffset);

            ulong[]? bloom = null;
            int bloomShift = 0;
            if (buildBloom && sizingCount >= 16384)
            {
                int bloomWords = 2048;
                long targetWords = ((long)sizingCount * 10 + 63) >> 6;
                while (bloomWords < targetWords && bloomWords < (1 << 20)) bloomWords <<= 1;
                if (bloomWords > bucketCount) bloomWords = bucketCount;
                bloom = new ulong[bloomWords];
                bloomShift = bucketBits - Log2Pow2(bloomWords);
            }

            // Pass 2: Parallel 16-way partition scatter by top 4 bits of bucketIdx!
            int[] chunkHist = ArrayPool<int>.Shared.Rent(actualChunks * BuildPartitions);
            PartitionEntry[] partEntries = ArrayPool<PartitionEntry>.Shared.Rent(n);
            UniqueRecord[] uniqueRecs = ArrayPool<UniqueRecord>.Shared.Rent(n);
            uint[]? itemToUnique = (enableSubsumption && hasDelimSuffix) ? ArrayPool<uint>.Shared.Rent(n) : null;
            try
            {
                Array.Clear(chunkHist, 0, actualChunks * BuildPartitions);

                Parallel.For(0, actualChunks, c =>
                {
                    int s = c * chunkSize;
                    int e = Math.Min(n, s + chunkSize);
                    int hBase = c * BuildPartitions;
                    for (int i = s; i < e; i++)
                    {
                        int p = ((int)hashes[i] & bucketMask) >> partShift;
                        chunkHist[hBase + p]++;
                    }
                });

                var partStarts = new int[BuildPartitions + 1];
                int running = 0;
                for (int p = 0; p < BuildPartitions; p++)
                {
                    partStarts[p] = running;
                    for (int c = 0; c < actualChunks; c++)
                    {
                        int idx = c * BuildPartitions + p;
                        int cnt = chunkHist[idx];
                        chunkHist[idx] = running;
                        running += cnt;
                    }
                }
                partStarts[BuildPartitions] = running;

                Parallel.For(0, actualChunks, c =>
                {
                    int s = c * chunkSize;
                    int e = Math.Min(n, s + chunkSize);
                    int hBase = c * BuildPartitions;
                    for (int i = s; i < e; i++)
                    {
                        ulong h = hashes[i];
                        int p = ((int)h & bucketMask) >> partShift;
                        partEntries[chunkHist[hBase + p]++] = new PartitionEntry(h, i);
                    }
                });

                // Pass 3: Parallel per-partition Bucket64 insert + deduplication + Exact/Suffix merging + Bloom!
                var partUniqueCounts = new int[BuildPartitions];
                var partArenaBytes = new int[BuildPartitions + 1];
                var partOverflows = new List<PartitionEntry>?[BuildPartitions];
                var partDuplicates = new List<ulong>?[BuildPartitions];

                fixed (byte* rawPtr = bucketsRaw)
                {
                    nint baseAddrPtr = (nint)(rawPtr + bucketBaseOffset);

                    Parallel.For(0, BuildPartitions, p =>
                    {
                        byte* basePtr = (byte*)baseAddrPtr;
                        BuildItem* pItems = (BuildItem*)itemsAddr;
                        int pStart = partStarts[p];
                        int pEnd = partStarts[p + 1];
                        int bucketEndExclusive = (p + 1) * bucketsPerPart;
                        int recWrite = pStart;
                        int arenaBytes = 0;
                        List<PartitionEntry>? overflows = null;
                        List<ulong>? dups = null;

                        for (int idx = pStart; idx < pEnd; idx++)
                        {
                            PartitionEntry pe = partEntries[idx];
                            ulong h = pe.Hash;
                            int itemIdx = pe.ItemIndex;
                            BuildItem item = pItems[itemIdx];
                            int length = item.Length;

                            int bIdx = (int)h & bucketMask;
                            byte h2 = (byte)(0x80u | ((uint)(h >> 57) & 0x7Fu));
                            uint storedLen = (uint)(length < LongLengthSentinel ? length : LongLengthSentinel);
                            uint h3 = (uint)((h >> 41) & 0x3FFFUL);
                            uint baseMeta = storedLen | (h3 << 16);
                            uint kindFlag = item.Kind == 0 ? FlagExactMeta : FlagSuffixMeta;

                            bool handled = false;
                            while (bIdx < bucketEndExclusive)
                            {
                                byte* b = basePtr + ((nint)bIdx << 6);
                                ulong* slots = (ulong*)b;

                                for (int s = 0; s < SlotsPerBucket; s++)
                                {
                                    byte t = b[s];
                                    if (t == 0)
                                    {
                                        int uIdx = recWrite++;
                                        b[s] = h2;
                                        slots[s + 1] = (uint)uIdx | ((ulong)(baseMeta | kindFlag) << 32);
                                        if (itemToUnique != null) itemToUnique[itemIdx] = (uint)uIdx;
                                        uniqueRecs[uIdx] = new UniqueRecord
                                        {
                                            SlotByteOffset = (bIdx << 6) + ((s + 1) << 3),
                                            PrimaryItemIndex = itemIdx,
                                            ExactPatternId = item.Kind == 0 ? item.PatternId : -1,
                                            SuffixPatternId = item.Kind != 0 ? item.PatternId : -1,
                                        };
                                        int headerBytes = length < LongLengthSentinel ? baseHeaderSize : baseHeaderSize + 4;
                                        arenaBytes += (headerBytes + length + 3) & ~3;
                                        if (bloom != null)
                                        {
                                            int bw = ((int)h & bucketMask) >> bloomShift;
                                            bloom[bw] |= BloomMask2(h);
                                        }
                                        handled = true;
                                        break;
                                    }

                                    if (t == h2)
                                    {
                                        ulong existing = slots[s + 1];
                                        if (((uint)(existing >> 32) & 0x3FFFFFFFu) == baseMeta)
                                        {
                                            int existingUIdx = (int)(uint)existing;
                                            ref UniqueRecord urec = ref uniqueRecs[existingUIdx];
                                            BuildItem exItem = pItems[urec.PrimaryItemIndex];
                                            if (KeysEqual(exItem.SrcAddr, exItem.SrcOffset, exItem.Length, item.SrcAddr, item.SrcOffset, length, asciiIgnoreCase, source))
                                            {
                                                if (itemToUnique != null) itemToUnique[itemIdx] = (uint)existingUIdx;
                                                if (item.Kind == 0)
                                                {
                                                    if (urec.ExactPatternId < 0)
                                                    {
                                                        urec.ExactPatternId = item.PatternId;
                                                        slots[s + 1] = existing | FlagExactPacked;
                                                    }
                                                    else
                                                    {
                                                        dups ??= new List<ulong>();
                                                        dups.Add(((ulong)(uint)urec.ExactPatternId << 32) | (uint)item.PatternId);
                                                    }
                                                }
                                                else
                                                {
                                                    if (urec.SuffixPatternId < 0)
                                                    {
                                                        urec.SuffixPatternId = item.PatternId;
                                                        slots[s + 1] = existing | FlagSuffixPacked;
                                                    }
                                                    else
                                                    {
                                                        dups ??= new List<ulong>();
                                                        dups.Add(((ulong)(uint)urec.SuffixPatternId << 32) | (uint)item.PatternId);
                                                    }
                                                }
                                                handled = true;
                                                break;
                                            }
                                        }
                                    }
                                }

                                if (handled) break;
                                b[7] = 1;
                                bIdx++;
                            }

                            if (!handled)
                            {
                                overflows ??= new List<PartitionEntry>();
                                overflows.Add(pe);
                            }
                        }

                        partUniqueCounts[p] = recWrite - pStart;
                        partArenaBytes[p + 1] = arenaBytes;
                        partOverflows[p] = overflows;
                        partDuplicates[p] = dups;
                    });

                    // Sequential fixup for rare partition-boundary overflows (can merge with slots in neighboring partitions!).
                    List<UniqueRecord>? overflowRecs = null;
                    int overflowArenaBytes = 0;
                    int totalDupCount = 0;
                    int totalPlaced = 0;
                    for (int p = 0; p < BuildPartitions; p++)
                    {
                        if (partDuplicates[p] != null) totalDupCount += partDuplicates[p]!.Count;
                        totalPlaced += partUniqueCounts[p];
                    }

                    // Hard capacity invariant: never allow the table to exceed 87.5% load or spin infinitely if
                    // cardinality estimation under-predicted on an adversarial or high-collision input.
                    int maxLoadSlots = (int)(((long)bucketCount * SlotsPerBucket * 7L) / 8L);
                    if (totalPlaced >= maxLoadSlots)
                    {
                        retryMode = 2;
                        goto CleanupAndRetry;
                    }

                    List<ulong>? overflowDups = null;
                    byte* basePtrSeq = rawPtr + bucketBaseOffset;

                    for (int p = 0; p < BuildPartitions; p++)
                    {
                        var ovf = partOverflows[p];
                        if (ovf == null) continue;
                        int startBucket = ((p + 1) * bucketsPerPart) & bucketMask;

                        for (int oi = 0; oi < ovf.Count; oi++)
                        {
                            PartitionEntry pe = ovf[oi];
                            ulong h = pe.Hash;
                            int itemIdx = pe.ItemIndex;
                            BuildItem item = itemsPtr[itemIdx];
                            int length = item.Length;

                            byte h2 = (byte)(0x80u | ((uint)(h >> 57) & 0x7Fu));
                            uint storedLen = (uint)(length < LongLengthSentinel ? length : LongLengthSentinel);
                            uint h3 = (uint)((h >> 41) & 0x3FFFUL);
                            uint baseMeta = storedLen | (h3 << 16);
                            uint kindFlag = item.Kind == 0 ? FlagExactMeta : FlagSuffixMeta;

                            int bIdx = startBucket;
                            bool done = false;
                            for (int probes = 0; probes < bucketCount; probes++)
                            {
                                byte* b = basePtrSeq + ((nint)bIdx << 6);
                                ulong* slots = (ulong*)b;
                                for (int s = 0; s < SlotsPerBucket; s++)
                                {
                                    byte t = b[s];
                                    if (t == 0)
                                    {
                                        if (++totalPlaced >= maxLoadSlots)
                                        {
                                            retryMode = 2;
                                            goto CleanupAndRetry;
                                        }
                                        overflowRecs ??= new List<UniqueRecord>();
                                        int ovfTag = overflowRecs.Count;
                                        // Distinguish overflow UniqueRecord indices with high bit (bit 31) of low 32-bit slot!
                                        uint encodedIdx = 0x80000000u | (uint)ovfTag;
                                        b[s] = h2;
                                        slots[s + 1] = encodedIdx | ((ulong)(baseMeta | kindFlag) << 32);
                                        if (itemToUnique != null) itemToUnique[itemIdx] = encodedIdx;
                                        overflowRecs.Add(new UniqueRecord
                                        {
                                            SlotByteOffset = (bIdx << 6) + ((s + 1) << 3),
                                            PrimaryItemIndex = itemIdx,
                                            ExactPatternId = item.Kind == 0 ? item.PatternId : -1,
                                            SuffixPatternId = item.Kind != 0 ? item.PatternId : -1,
                                        });
                                        int headerBytes = length < LongLengthSentinel ? baseHeaderSize : baseHeaderSize + 4;
                                        overflowArenaBytes += (headerBytes + length + 3) & ~3;
                                        if (bloom != null)
                                        {
                                            int bw = ((int)h & bucketMask) >> bloomShift;
                                            bloom[bw] |= BloomMask2(h);
                                        }
                                        done = true;
                                        break;
                                    }
                                    if (t == h2)
                                    {
                                        ulong existing = slots[s + 1];
                                        if (((uint)(existing >> 32) & 0x3FFFFFFFu) == baseMeta)
                                        {
                                            uint rawIdx = (uint)existing;
                                            bool isOvf = (rawIdx & 0x80000000u) != 0;
                                            int eIdx = (int)(rawIdx & 0x7FFFFFFFu);
                                            UniqueRecord urec = isOvf ? overflowRecs![eIdx] : uniqueRecs[eIdx];
                                            BuildItem exItem = itemsPtr[urec.PrimaryItemIndex];
                                            if (KeysEqual(exItem.SrcAddr, exItem.SrcOffset, exItem.Length, item.SrcAddr, item.SrcOffset, length, asciiIgnoreCase, source))
                                            {
                                                if (itemToUnique != null) itemToUnique[itemIdx] = rawIdx;
                                                if (item.Kind == 0)
                                                {
                                                    if (urec.ExactPatternId < 0)
                                                    {
                                                        urec.ExactPatternId = item.PatternId;
                                                        if (isOvf) overflowRecs![eIdx] = urec; else uniqueRecs[eIdx] = urec;
                                                        slots[s + 1] = existing | FlagExactPacked;
                                                    }
                                                    else
                                                    {
                                                        overflowDups ??= new List<ulong>();
                                                        overflowDups.Add(((ulong)(uint)urec.ExactPatternId << 32) | (uint)item.PatternId);
                                                    }
                                                }
                                                else
                                                {
                                                    if (urec.SuffixPatternId < 0)
                                                    {
                                                        urec.SuffixPatternId = item.PatternId;
                                                        if (isOvf) overflowRecs![eIdx] = urec; else uniqueRecs[eIdx] = urec;
                                                        slots[s + 1] = existing | FlagSuffixPacked;
                                                    }
                                                    else
                                                    {
                                                        overflowDups ??= new List<ulong>();
                                                        overflowDups.Add(((ulong)(uint)urec.SuffixPatternId << 32) | (uint)item.PatternId);
                                                    }
                                                }
                                                done = true;
                                                break;
                                            }
                                        }
                                    }
                                }
                                if (done) break;
                                b[7] = 1;
                                bIdx = (bIdx + 1) & bucketMask;
                            }
                            if (!done)
                            {
                                retryMode = 2;
                                goto CleanupAndRetry;
                            }
                        }
                    }

                    // Pass 3b: Subsumption pruning for delimited suffix sets (e.g. *.sub.example.com / sub.example.com
                    // subsumed by *.example.com). Moves subsumed entries to a cold MatchAll-only side index so hot
                    // IsMatch/TryMatch/TryMatchBatch stays L3-resident!
                    if (itemToUnique != null)
                    {
                        int totalUnique = overflowRecs?.Count ?? 0;
                        for (int p = 0; p < BuildPartitions; p++)
                            totalUnique += partUniqueCounts[p];

                        if (totalUnique >= 2048)
                        {
                            byte[] uniqueSubsumed = ArrayPool<byte>.Shared.Rent(n);
                            byte[]? ovfSubsumed = overflowRecs != null && overflowRecs.Count > 0 ? new byte[overflowRecs.Count] : null;
                            var partSubCounts = new int[BuildPartitions];
                            try
                            {
                                Parallel.For(0, BuildPartitions, p =>
                                {
                                    byte* basePtr = (byte*)baseAddrPtr;
                                    BuildItem* pItems = (BuildItem*)itemsAddr;
                                    int recStart = partStarts[p];
                                    int recEnd = recStart + partUniqueCounts[p];
                                    int localSub = 0;
                                    for (int k = recStart; k < recEnd; k++)
                                    {
                                        BuildItem item = pItems[uniqueRecs[k].PrimaryItemIndex];
                                        if (item.Length >= sfMinLen + 1)
                                        {
                                            ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, item.Length);
                                            if (HasSuffixParentInBuildTable(
                                                basePtr, bucketMask, bloom, bloomShift, uniqueRecs, overflowRecs, pItems,
                                                raw, delimiter, minBodyDelims, sfMinLen, sfMaxLen, sfLenMask,
                                                singleline, asciiIgnoreCase, usePartialHash, source))
                                            {
                                                uniqueSubsumed[k] = 1;
                                                localSub++;
                                            }
                                            else
                                            {
                                                uniqueSubsumed[k] = 0;
                                            }
                                        }
                                        else
                                        {
                                            uniqueSubsumed[k] = 0;
                                        }
                                    }
                                    partSubCounts[p] = localSub;
                                });

                                int subsumedUnique = 0;
                                for (int p = 0; p < BuildPartitions; p++)
                                    subsumedUnique += partSubCounts[p];

                                if (ovfSubsumed != null)
                                {
                                    for (int k = 0; k < overflowRecs!.Count; k++)
                                    {
                                        BuildItem item = itemsPtr[overflowRecs[k].PrimaryItemIndex];
                                        if (item.Length >= sfMinLen + 1)
                                        {
                                            ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, item.Length);
                                            if (HasSuffixParentInBuildTable(
                                                basePtrSeq, bucketMask, bloom, bloomShift, uniqueRecs, overflowRecs, itemsPtr,
                                                raw, delimiter, minBodyDelims, sfMinLen, sfMaxLen, sfLenMask,
                                                singleline, asciiIgnoreCase, usePartialHash, source))
                                            {
                                                ovfSubsumed[k] = 1;
                                                subsumedUnique++;
                                            }
                                        }
                                    }
                                }

                                // Worth splitting when >= 25% of unique keys are subsumed (e.g. 47.9% on real DNS blocklists!).
                                if (subsumedUnique > 0 && subsumedUnique * 4 >= totalUnique)
                                {
                                    BuildItem[] primaryItems = ArrayPool<BuildItem>.Shared.Rent(n);
                                    BuildItem[] subsumedItems = ArrayPool<BuildItem>.Shared.Rent(n);
                                    ulong[] primaryHashes = ArrayPool<ulong>.Shared.Rent(n);
                                    ulong[] subsumedHashes = ArrayPool<ulong>.Shared.Rent(n);
                                    try
                                    {
                                        int priCount = 0;
                                        int subCount = 0;
                                        bool priHasExact = false, priHasDelim = false;
                                        bool subHasExact = false, subHasDelim = false;
                                        for (int i = 0; i < n; i++)
                                        {
                                            uint uCode = itemToUnique[i];
                                            bool isSub = (uCode & 0x80000000u) != 0
                                                ? ovfSubsumed![(int)(uCode & 0x7FFFFFFFu)] != 0
                                                : uniqueSubsumed[(int)uCode] != 0;
                                            BuildItem it = itemsPtr[i];
                                            ulong h = hashes[i];
                                            if (isSub)
                                            {
                                                subsumedItems[subCount] = it;
                                                subsumedHashes[subCount] = h;
                                                subCount++;
                                                if (it.Kind == 0) subHasExact = true; else subHasDelim = true;
                                            }
                                            else
                                            {
                                                primaryItems[priCount] = it;
                                                primaryHashes[priCount] = h;
                                                priCount++;
                                                if (it.Kind == 0) priHasExact = true; else priHasDelim = true;
                                            }
                                        }

                                        // Write hot primary records FIRST so they pack tightly at the front of SlabArena (L3-resident)!
                                        ExactHashIndex primary = BuildCore(
                                            arena, primaryItems.AsSpan(0, priCount), priHasExact, priHasDelim,
                                            delimiter, asciiIgnoreCase, singleline, usePartialHash,
                                            enableSubsumption: false, buildBloom: true, source,
                                            primaryHashes, totalUnique - subsumedUnique, allAscii, minBodyDelims);
                                        // Write cold subsumed records AFTER primary (zero Bloom, never touched by IsMatch/TryMatch/Batch).
                                        ExactHashIndex subsumed = BuildCore(
                                            arena, subsumedItems.AsSpan(0, subCount), subHasExact, subHasDelim,
                                            delimiter, asciiIgnoreCase, singleline, usePartialHash,
                                            enableSubsumption: false, buildBloom: false, source,
                                            subsumedHashes, subsumedUnique, allAscii, minBodyDelims);
                                        primary._subsumed = subsumed;
                                        return primary;
                                    }
                                    finally
                                    {
                                        ArrayPool<BuildItem>.Shared.Return(primaryItems);
                                        ArrayPool<BuildItem>.Shared.Return(subsumedItems);
                                        ArrayPool<ulong>.Shared.Return(primaryHashes);
                                        ArrayPool<ulong>.Shared.Return(subsumedHashes);
                                    }
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(uniqueSubsumed);
                            }
                        }
                    }

                    // Prefix-sum unique arena bytes across partitions.
                    for (int p = 1; p <= BuildPartitions; p++)
                        partArenaBytes[p] += partArenaBytes[p - 1];

                    int totalArenaBytes = partArenaBytes[BuildPartitions] + overflowArenaBytes;
                    uint baseArenaAddr = 0;
                    byte[] slab = Array.Empty<byte>();
                    int slabBase = 0;
                    bool contiguous = totalArenaBytes == 0 || arena.TryReserveContiguous(totalArenaBytes, out baseArenaAddr, out slab, out slabBase);

                    // Pass 4: Write unique records to SlabArena (parallel when contiguous) and patch ArenaAddr32!
                    if (contiguous && totalArenaBytes > 0)
                    {
                        Parallel.For(0, BuildPartitions, p =>
                        {
                            byte* basePtr = (byte*)baseAddrPtr;
                            BuildItem* pItems = (BuildItem*)itemsAddr;
                            int recStart = partStarts[p];
                            int recEnd = recStart + partUniqueCounts[p];
                            int localOff = partArenaBytes[p];

                            for (int k = recStart; k < recEnd; k++)
                            {
                                ref readonly UniqueRecord urec = ref uniqueRecs[k];
                                BuildItem item = pItems[urec.PrimaryItemIndex];
                                int length = item.Length;
                                int headerBytes = length < LongLengthSentinel ? baseHeaderSize : baseHeaderSize + 4;
                                Span<byte> rec = slab.AsSpan(slabBase + localOff, headerBytes + length);

                                if (dualHeader)
                                {
                                    BinaryPrimitives.WriteInt32LittleEndian(rec, urec.ExactPatternId);
                                    BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), urec.SuffixPatternId);
                                    if (length >= LongLengthSentinel)
                                        BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(8), length);
                                }
                                else
                                {
                                    int pid = hasExact ? urec.ExactPatternId : urec.SuffixPatternId;
                                    BinaryPrimitives.WriteInt32LittleEndian(rec, pid);
                                    if (length >= LongLengthSentinel)
                                        BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), length);
                                }

                                if (length > 0)
                                {
                                    ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, length);
                                    Span<byte> dest = rec.Slice(headerBytes, length);
                                    if (asciiIgnoreCase)
                                        GeneralPatternIndex.FoldAsciiToBuffer(raw, dest);
                                    else
                                        raw.CopyTo(dest);
                                }

                                uint dstAddr = baseArenaAddr + ((uint)localOff >> 2);
                                ulong* slotPtr = (ulong*)(basePtr + urec.SlotByteOffset);
                                *slotPtr = (*slotPtr & 0xFFFFFFFF00000000UL) | dstAddr;
                                localOff += (headerBytes + length + 3) & ~3;
                            }
                        });

                        if (overflowRecs != null)
                        {
                            int localOff = partArenaBytes[BuildPartitions];
                            for (int k = 0; k < overflowRecs.Count; k++)
                            {
                                UniqueRecord urec = overflowRecs[k];
                                BuildItem item = itemsPtr[urec.PrimaryItemIndex];
                                int length = item.Length;
                                int headerBytes = length < LongLengthSentinel ? baseHeaderSize : baseHeaderSize + 4;
                                Span<byte> rec = slab.AsSpan(slabBase + localOff, headerBytes + length);
                                if (dualHeader)
                                {
                                    BinaryPrimitives.WriteInt32LittleEndian(rec, urec.ExactPatternId);
                                    BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), urec.SuffixPatternId);
                                    if (length >= LongLengthSentinel)
                                        BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(8), length);
                                }
                                else
                                {
                                    BinaryPrimitives.WriteInt32LittleEndian(rec, hasExact ? urec.ExactPatternId : urec.SuffixPatternId);
                                    if (length >= LongLengthSentinel)
                                        BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), length);
                                }
                                if (length > 0)
                                {
                                    ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, length);
                                    Span<byte> dest = rec.Slice(headerBytes, length);
                                    if (asciiIgnoreCase) GeneralPatternIndex.FoldAsciiToBuffer(raw, dest);
                                    else raw.CopyTo(dest);
                                }
                                uint dstAddr = baseArenaAddr + ((uint)localOff >> 2);
                                ulong* slotPtr = (ulong*)(basePtrSeq + urec.SlotByteOffset);
                                *slotPtr = (*slotPtr & 0xFFFFFFFF00000000UL) | dstAddr;
                                localOff += (headerBytes + length + 3) & ~3;
                            }
                        }
                    }
                    else if (totalArenaBytes > 0)
                    {
                        for (int p = 0; p < BuildPartitions; p++)
                        {
                            int recStart = partStarts[p];
                            int recEnd = recStart + partUniqueCounts[p];
                            for (int k = recStart; k < recEnd; k++)
                            {
                                ref readonly UniqueRecord urec = ref uniqueRecs[k];
                                BuildItem item = itemsPtr[urec.PrimaryItemIndex];
                                uint dstAddr = WriteRecord(arena, source, item.SrcAddr, item.SrcOffset, item.Length, urec.ExactPatternId, urec.SuffixPatternId, dualHeader, hasExact, asciiIgnoreCase);
                                ulong* slotPtr = (ulong*)(basePtrSeq + urec.SlotByteOffset);
                                *slotPtr = (*slotPtr & 0xFFFFFFFF00000000UL) | dstAddr;
                            }
                        }
                        if (overflowRecs != null)
                        {
                            for (int k = 0; k < overflowRecs.Count; k++)
                            {
                                UniqueRecord urec = overflowRecs[k];
                                BuildItem item = itemsPtr[urec.PrimaryItemIndex];
                                uint dstAddr = WriteRecord(arena, source, item.SrcAddr, item.SrcOffset, item.Length, urec.ExactPatternId, urec.SuffixPatternId, dualHeader, hasExact, asciiIgnoreCase);
                                ulong* slotPtr = (ulong*)(basePtrSeq + urec.SlotByteOffset);
                                *slotPtr = (*slotPtr & 0xFFFFFFFF00000000UL) | dstAddr;
                            }
                        }
                    }

                    // Build flat GC-free sorted ulong[] of duplicate pairs (zero per-key int[] allocations!).
                    if (overflowDups != null) totalDupCount += overflowDups.Count;
                    ulong[]? duplicatePairs = null;
                    if (totalDupCount > 0)
                    {
#if NET10_0_OR_GREATER
                        duplicatePairs = GC.AllocateUninitializedArray<ulong>(totalDupCount);
#else
                        duplicatePairs = new ulong[totalDupCount];
#endif
                        int dst = 0;
                        for (int p = 0; p < BuildPartitions; p++)
                        {
                            var dl = partDuplicates[p];
                            if (dl != null)
                            {
                                dl.CopyTo(duplicatePairs, dst);
                                dst += dl.Count;
                            }
                        }
                        if (overflowDups != null)
                            overflowDups.CopyTo(duplicatePairs, dst);
                        Array.Sort(duplicatePairs);
                    }

                    return new ExactHashIndex(
                        bucketsRaw, bucketBaseOffset, bucketMask, bloom, bloomShift,
                        hasExact, hasDelimSuffix, delimiter, minBodyDelims,
                        exMinLen, exMaxLen, exLenMask, sfMinLen, sfMaxLen, sfLenMask,
                        usePartialHash, allAscii, duplicatePairs);
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(chunkHist);
                ArrayPool<PartitionEntry>.Shared.Return(partEntries);
                ArrayPool<UniqueRecord>.Shared.Return(uniqueRecs);
                if (itemToUnique != null) ArrayPool<uint>.Shared.Return(itemToUnique);
            }
        CleanupAndRetry: ;
        }
        finally
        {
            if (ownsHashes) ArrayPool<ulong>.Shared.Return(hashes);
        }

        if (retryMode == 1)
        {
            return BuildParallel(
                arena, itemsPtr, n, hasExact, hasDelimSuffix, delimiter, asciiIgnoreCase, singleline,
                usePartialHash: false, enableSubsumption, buildBloom, source,
                precomputedHashes: null, precomputedUniqueCount: 0, precomputedAllAscii: false, precomputedMinBodyDelims: 0,
                forceFullSizing: forceFullSizing);
        }

        return BuildParallel(
            arena, itemsPtr, n, hasExact, hasDelimSuffix, delimiter, asciiIgnoreCase, singleline,
            usePartialHash: false, enableSubsumption, buildBloom, source,
            precomputedHashes: null, precomputedUniqueCount: n, precomputedAllAscii: precomputedAllAscii, precomputedMinBodyDelims: precomputedMinBodyDelims,
            forceFullSizing: true);
    }

    private static unsafe bool HasSuffixParentInBuildTable(
        byte* basePtr,
        int bucketMask,
        ulong[]? bloom,
        int bloomShift,
        UniqueRecord[] uniqueRecs,
        List<UniqueRecord>? overflowRecs,
        BuildItem* pItems,
        ReadOnlySpan<byte> raw,
        byte delim,
        int minBodyDelims,
        int sfMinLen,
        int sfMaxLen,
        ulong sfLenMask,
        bool singleline,
        bool asciiIgnoreCase,
        bool usePartialHash,
        PatternSource source)
    {
        int len = raw.Length;
        int end = len;
        int delimsSeen = 0;

        while (end > 0)
        {
            int d = raw.Slice(0, end).LastIndexOf(delim);
            if (d < 0) break;

            if (delimsSeen >= minBodyDelims)
            {
                int subStart = d + 1;
                int subLen = len - subStart;
                if (subLen > sfMaxLen) break;
                if (subLen >= sfMinLen && (subLen >= 64 || (sfLenMask & (1UL << subLen)) != 0))
                {
                    if (singleline || d == 0 || raw.Slice(0, d).IndexOf((byte)'\n') < 0)
                    {
                        ReadOnlySpan<byte> parent = raw.Slice(subStart, subLen);
                        ulong ph = asciiIgnoreCase
                            ? HashAsciiIgnoreCaseBytes(parent, usePartialHash)
                            : HashOrdinalBytes(parent, usePartialHash);

                        bool mayExist = true;
                        if (bloom != null)
                        {
                            ulong bMask = BloomMask2(ph);
                            mayExist = (bloom[((int)ph & bucketMask) >> bloomShift] & bMask) == bMask;
                        }

                        if (mayExist)
                        {
                            byte h2 = (byte)(0x80u | ((uint)(ph >> 57) & 0x7Fu));
                            uint expectedMeta = (uint)(subLen < LongLengthSentinel ? subLen : LongLengthSentinel)
                                | ((uint)((ph >> 41) & 0x3FFFUL) << 16)
                                | FlagSuffixMeta;
                            int bIdx = (int)ph & bucketMask;
                            while (true)
                            {
                                byte* b = basePtr + ((nint)bIdx << 6);
                                ulong* slots = (ulong*)b;
                                for (int s = 0; s < SlotsPerBucket; s++)
                                {
                                    byte t = b[s];
                                    if (t == 0) goto NextParent;
                                    if (t == h2)
                                    {
                                        ulong existing = slots[s + 1];
                                        if (((uint)(existing >> 32) & SuffixMatchMask) == expectedMeta)
                                        {
                                            uint rawIdx = (uint)existing;
                                            UniqueRecord urec = (rawIdx & 0x80000000u) != 0
                                                ? overflowRecs![(int)(rawIdx & 0x7FFFFFFFu)]
                                                : uniqueRecs[(int)rawIdx];
                                            BuildItem exItem = pItems[urec.PrimaryItemIndex];
                                            if (exItem.Length == subLen)
                                            {
                                                ReadOnlySpan<byte> exSpan = source.GetSpan(exItem.SrcAddr, exItem.SrcOffset, exItem.Length);
                                                bool eq = asciiIgnoreCase
                                                    ? default(AsciiIgnoreCasePolicy).SequenceEqual(parent, exSpan)
                                                    : parent.SequenceEqual(exSpan);
                                                if (eq) return true;
                                            }
                                        }
                                    }
                                }
                                if (b[7] == 0) break;
                                bIdx = (bIdx + 1) & bucketMask;
                            }
                        }
                    }
                }
            }
        NextParent:
            delimsSeen++;
            end = d;
        }
        return false;
    }

    private static unsafe ExactHashIndex BuildSequential(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        bool hasExact,
        bool hasDelimSuffix,
        byte delimiter,
        bool asciiIgnoreCase,
        bool usePartialHash,
        bool buildBloom,
        PatternSource source)
    {
        bool dualHeader = hasExact && hasDelimSuffix;
        int n = items.Length;
        int bucketCount = 2;
        long targetBuckets = ((long)n * 100 + (65 * SlotsPerBucket - 1)) / (65 * SlotsPerBucket);
        while (bucketCount < targetBuckets) bucketCount <<= 1;

        int bucketMask = bucketCount - 1;
        int bucketBits = Log2Pow2(bucketCount);
        AllocateBuckets(bucketCount, out byte[] bucketsRaw, out int bucketBaseOffset);

        ulong[]? bloom = null;
        int bloomShift = 0;
        if (buildBloom && n >= 16384)
        {
            int bloomWords = 2048;
            long targetWords = ((long)n * 10 + 63) >> 6;
            while (bloomWords < targetWords && bloomWords < (1 << 20)) bloomWords <<= 1;
            if (bloomWords > bucketCount) bloomWords = bucketCount;
            bloom = new ulong[bloomWords];
            bloomShift = bucketBits - Log2Pow2(bloomWords);
        }

        int exMinLen = int.MaxValue, exMaxLen = -1;
        ulong exLenMask = 0;
        int sfMinLen = int.MaxValue, sfMaxLen = -1;
        ulong sfLenMask = 0;
        int minBodyDelims = int.MaxValue;
        bool allAscii = true;
        List<ulong>? duplicates = null;

        fixed (byte* rawPtr = bucketsRaw)
        {
            byte* basePtr = rawPtr + bucketBaseOffset;
            for (int i = 0; i < n; i++)
            {
                BuildItem item = items[i];
                int length = item.Length;
                if (item.Kind == 0)
                {
                    if (length < exMinLen) exMinLen = length;
                    if (length > exMaxLen) exMaxLen = length;
                    if (length < 64) exLenMask |= 1UL << length;
                }
                else
                {
                    if (length < sfMinLen) sfMinLen = length;
                    if (length > sfMaxLen) sfMaxLen = length;
                    if (length < 64) sfLenMask |= 1UL << length;
                }

                ReadOnlySpan<byte> raw = length == 0 ? ReadOnlySpan<byte>.Empty : source.GetSpan(item.SrcAddr, item.SrcOffset, length);
#if NET10_0_OR_GREATER
                if (allAscii && length > 0 && !Ascii.IsValid(raw)) allAscii = false;
#else
                allAscii = false;
#endif
                if (item.Kind != 0 && minBodyDelims > 0)
                {
                    int dc = length == 0 ? 0 : CountByte(raw, delimiter);
                    if (dc < minBodyDelims) minBodyDelims = dc;
                }

                ulong hash = length == 0
                    ? HashOrdinalBytes(ReadOnlySpan<byte>.Empty, usePartialHash)
                    : (asciiIgnoreCase ? HashAsciiIgnoreCaseBytes(raw, usePartialHash) : HashOrdinalBytes(raw, usePartialHash));

                byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
                uint storedLen = (uint)(length < LongLengthSentinel ? length : LongLengthSentinel);
                uint h3 = (uint)((hash >> 41) & 0x3FFFUL);
                uint baseMeta = storedLen | (h3 << 16);
                uint kindFlag = item.Kind == 0 ? FlagExactMeta : FlagSuffixMeta;

                int bIdx = (int)hash & bucketMask;
                while (true)
                {
                    byte* b = basePtr + ((nint)bIdx << 6);
                    ulong* slots = (ulong*)b;
                    bool done = false;
                    for (int s = 0; s < SlotsPerBucket; s++)
                    {
                        byte t = b[s];
                        if (t == 0)
                        {
                            int exPid = item.Kind == 0 ? item.PatternId : -1;
                            int sfPid = item.Kind != 0 ? item.PatternId : -1;
                            uint dstAddr = WriteRecord(arena, source, item.SrcAddr, item.SrcOffset, length, exPid, sfPid, dualHeader, hasExact, asciiIgnoreCase);
                            b[s] = h2;
                            slots[s + 1] = dstAddr | ((ulong)(baseMeta | kindFlag) << 32);
                            if (bloom != null)
                            {
                                int bw = ((int)hash & bucketMask) >> bloomShift;
                                bloom[bw] |= BloomMask2(hash);
                            }
                            done = true;
                            break;
                        }
                        if (t == h2)
                        {
                            ulong existing = slots[s + 1];
                            if (((uint)(existing >> 32) & 0x3FFFFFFFu) == baseMeta)
                            {
                                uint existingAddr = (uint)existing;
                                if (ArenaKeyEquals(arena, existingAddr, raw, dualHeader, asciiIgnoreCase))
                                {
                                    int baseHdr = dualHeader ? 8 : 4;
                                    Span<byte> hdr = arena.GetWritableSpan(existingAddr, baseHdr);
                                    if (dualHeader)
                                    {
                                        int pidOff = item.Kind == 0 ? 0 : 4;
                                        int exPid = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(pidOff));
                                        if (exPid < 0)
                                        {
                                            BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(pidOff), item.PatternId);
                                            slots[s + 1] = existing | (item.Kind == 0 ? FlagExactPacked : FlagSuffixPacked);
                                        }
                                        else
                                        {
                                            duplicates ??= new List<ulong>();
                                            duplicates.Add(((ulong)(uint)exPid << 32) | (uint)item.PatternId);
                                        }
                                    }
                                    else
                                    {
                                        int exPid = BinaryPrimitives.ReadInt32LittleEndian(hdr);
                                        duplicates ??= new List<ulong>();
                                        duplicates.Add(((ulong)(uint)exPid << 32) | (uint)item.PatternId);
                                    }
                                    done = true;
                                    break;
                                }
                            }
                        }
                    }
                    if (done) break;
                    b[7] = 1;
                    bIdx = (bIdx + 1) & bucketMask;
                }
            }
        }

        if (!hasDelimSuffix || minBodyDelims == int.MaxValue) minBodyDelims = 0;
        ulong[]? dupPairs = null;
        if (duplicates != null && duplicates.Count > 0)
        {
            dupPairs = duplicates.ToArray();
            Array.Sort(dupPairs);
        }

        return new ExactHashIndex(
            bucketsRaw, bucketBaseOffset, bucketMask, bloom, bloomShift,
            hasExact, hasDelimSuffix, delimiter, minBodyDelims,
            exMinLen, exMaxLen, exLenMask, sfMinLen, sfMaxLen, sfLenMask,
            usePartialHash, allAscii, dupPairs);
    }

    private static int CountByte(ReadOnlySpan<byte> span, byte needle)
    {
        int count = 0;
        int pos = 0;
        while (pos < span.Length)
        {
            int rel = span.Slice(pos).IndexOf(needle);
            if (rel < 0) break;
            count++;
            pos += rel + 1;
        }
        return count;
    }

    private static unsafe void AllocateBuckets(int bucketCount, out byte[] bucketsRaw, out int bucketBaseOffset)
    {
        int totalBucketBytes = bucketCount << 6;
        bucketBaseOffset = 0;
#if NET10_0_OR_GREATER
        if (totalBucketBytes >= 131072)
        {
            bucketsRaw = GC.AllocateArray<byte>(totalBucketBytes + 64, pinned: true);
            nuint rawAddr = (nuint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(bucketsRaw));
            bucketBaseOffset = (int)((64u - (rawAddr & 63u)) & 63u);
            return;
        }
#endif
        bucketsRaw = new byte[totalBucketBytes];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Log2Pow2(int powerOfTwo)
    {
#if NET10_0_OR_GREATER
        return BitOperations.TrailingZeroCount((uint)powerOfTwo);
#else
        int bits = 0;
        uint v = (uint)powerOfTwo;
        while ((v >>= 1) != 0) bits++;
        return bits;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong BloomMask2(ulong hash) =>
        (1UL << ((int)(hash >> 24) & 63))
        | (1UL << ((int)(hash >> 30) & 63));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool KeysEqual(uint addrA, int offA, int lenA, uint addrB, int offB, int lenB, bool asciiIgnoreCase, PatternSource source)
    {
        if (lenA != lenB) return false;
        if (lenA == 0) return true;
        ReadOnlySpan<byte> a = source.GetSpan(addrA, offA, lenA);
        ReadOnlySpan<byte> b = source.GetSpan(addrB, offB, lenB);
        if (!asciiIgnoreCase)
            return a.SequenceEqual(b);
#if NET10_0_OR_GREATER
        return Ascii.EqualsIgnoreCase(a, b);
#else
        for (int i = 0; i < lenA; i++)
        {
            byte ca = a[i];
            byte cb = b[i];
            if ((uint)(ca - 'A') <= 25u) ca |= 0x20;
            if ((uint)(cb - 'A') <= 25u) cb |= 0x20;
            if (ca != cb) return false;
        }
        return true;
#endif
    }

    private static bool ArenaKeyEquals(SlabArenaWriter arena, uint addr, ReadOnlySpan<byte> raw, bool dualHeader, bool asciiIgnoreCase)
    {
        int len = raw.Length;
        int baseHdr = dualHeader ? 8 : 4;
        int headerBytes = len < LongLengthSentinel ? baseHdr : baseHdr + 4;
        if (len >= LongLengthSentinel)
        {
            ReadOnlySpan<byte> hdr = arena.GetStagingSpan(addr, headerBytes);
            if (BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(baseHdr)) != len)
                return false;
        }
        ReadOnlySpan<byte> rec = arena.GetStagingSpan(addr, headerBytes + len);
        ReadOnlySpan<byte> stored = rec.Slice(headerBytes, len);
        return len == 0 || (asciiIgnoreCase
            ? default(AsciiIgnoreCasePolicy).SequenceEqual(raw, stored)
            : raw.SequenceEqual(stored));
    }

    private static uint WriteRecord(
        SlabArenaWriter arena,
        PatternSource source,
        uint srcAddr,
        int srcOffset,
        int length,
        int exactPid,
        int suffixPid,
        bool dualHeader,
        bool hasExact,
        bool asciiIgnoreCase)
    {
        int baseHdr = dualHeader ? 8 : 4;
        int headerBytes = length < LongLengthSentinel ? baseHdr : baseHdr + 4;
        uint dstAddr = arena.Allocate(headerBytes + length, out Span<byte> rec);
        if (dualHeader)
        {
            BinaryPrimitives.WriteInt32LittleEndian(rec, exactPid);
            BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), suffixPid);
            if (length >= LongLengthSentinel)
                BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(8), length);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(rec, hasExact ? exactPid : suffixPid);
            if (length >= LongLengthSentinel)
                BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), length);
        }
        if (length > 0)
        {
            ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, srcOffset, length);
            Span<byte> dest = rec.Slice(headerBytes, length);
            if (asciiIgnoreCase)
                GeneralPatternIndex.FoldAsciiToBuffer(raw, dest);
            else
                raw.CopyTo(dest);
        }
        return dstAddr;
    }

    private static bool ShouldUsePartialHash(ReadOnlySpan<BuildItem> items, bool asciiIgnoreCase, PatternSource source)
    {
        int n = items.Length;
        int distinctLong = 0;
        int trueCollisions = 0;
        Dictionary<ulong, (uint SrcAddr, int SrcOffset, int Length)>? seen = null;

        void SampleIndex(int idx, ReadOnlySpan<BuildItem> arr)
        {
            BuildItem item = arr[idx];
            if (item.Length <= 16) return;
            seen ??= new Dictionary<ulong, (uint, int, int)>(256);
            ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, item.Length);
            ulong h = asciiIgnoreCase
                ? HashAsciiIgnoreCaseBytes(raw, usePartialHash: true)
                : HashOrdinalBytes(raw, usePartialHash: true);
            if (seen.TryGetValue(h, out var prev))
            {
                if (!KeysEqual(prev.SrcAddr, prev.SrcOffset, prev.Length, item.SrcAddr, item.SrcOffset, item.Length, asciiIgnoreCase, source))
                {
                    trueCollisions++;
                    distinctLong++;
                }
            }
            else
            {
                seen.Add(h, (item.SrcAddr, item.SrcOffset, item.Length));
                distinctLong++;
            }
        }

        // Sample both local contiguous clusters (catches sequential numbering like *.host0..host199999.example.com
        // where fixed-stride sampling aliases with prefix groups) and global strided points across the full set.
        if (n > 512)
        {
            const int window = 32;
            int w0 = 0;
            int w1 = n >> 2;
            int w2 = n >> 1;
            int w3 = n - window;
            for (int j = 0; j < window; j++) SampleIndex(w0 + j, items);
            for (int j = 0; j < window; j++) SampleIndex(w1 + j, items);
            for (int j = 0; j < window; j++) SampleIndex(w2 + j, items);
            for (int j = 0; j < window; j++) SampleIndex(w3 + j, items);
        }

        int stride = n > 1920 ? (n / 1920) | 1 : 1;
        for (int i = 0; i < n && distinctLong < 2048; i += stride)
            SampleIndex(i, items);

        return distinctLong < 16 || trueCollisions * 20 <= distinctLong;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix64(ulong x)
    {
        x ^= x >> 33;
        x *= 0xff51afd7ed558ccdUL;
        x ^= x >> 33;
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong HashOrdinal(ReadOnlySpan<byte> data) => HashOrdinalBytes(data, _usePartialHash);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong HashAsciiIgnoreCase(ReadOnlySpan<byte> data) => HashAsciiIgnoreCaseBytes(data, _usePartialHash);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong HashOrdinalBytes(ReadOnlySpan<byte> data, bool usePartialHash = false)
    {
        int len = data.Length;

#if NET10_0_OR_GREATER
        ref byte p = ref MemoryMarshal.GetReference(data);
        if (Sse42.X64.IsSupported)
        {
            ulong c0 = (uint)len;
            ulong c1 = 0x9E3779B1UL ^ (uint)len;
            if (len >= 8 && (usePartialHash || len < 16))
            {
                c0 = Sse42.X64.Crc32(c0, Unsafe.ReadUnaligned<ulong>(ref p));
                c1 = Sse42.X64.Crc32(c1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (nuint)(len - 8))));
                return Mix64(c0 | (c1 << 32));
            }
            if (len >= 16)
            {
                nuint i = 0;
                nuint last16 = (nuint)(len - 16);
                while (i < last16)
                {
                    c0 = Sse42.X64.Crc32(c0, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i)));
                    c1 = Sse42.X64.Crc32(c1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i + 8)));
                    i += 16;
                }
                c0 = Sse42.X64.Crc32(c0, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, last16)));
                c1 = Sse42.X64.Crc32(c1, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, last16 + 8)));
                return Mix64(c0 | (c1 << 32));
            }
            if (len >= 4)
            {
                c0 = Sse42.Crc32((uint)c0, Unsafe.ReadUnaligned<uint>(ref p));
                c1 = Sse42.Crc32((uint)c1, Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, (nuint)(len - 4))));
                return Mix64(c0 | (c1 << 32));
            }
            if (len > 0)
            {
                uint v = p;
                if (len >= 2) v |= (uint)Unsafe.Add(ref p, 1) << 8;
                if (len == 3) v |= (uint)Unsafe.Add(ref p, 2) << 16;
                c0 = Sse42.Crc32((uint)c0, v);
                c1 = Sse42.Crc32((uint)c1, v ^ 0x517CC1B7u);
            }
            return Mix64(c0 | (c1 << 32));
        }

        ulong h = HashMul1 ^ ((ulong)(uint)len * HashMul2);
        if (len >= 8)
        {
            if (usePartialHash)
            {
                h = BitOperations.RotateLeft(h ^ (Unsafe.ReadUnaligned<ulong>(ref p) * HashMul2), 27) * HashMul1;
                h = BitOperations.RotateLeft(h ^ (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (nuint)(len - 8))) * HashMul3), 27) * HashMul1;
                return Mix64(h);
            }
            nuint i = 0;
            nuint last = (nuint)(len - 8);
            while (i < last)
            {
                h = BitOperations.RotateLeft(h ^ (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i)) * HashMul2), 27) * HashMul1;
                i += 8;
            }
            h = BitOperations.RotateLeft(h ^ (Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, last)) * HashMul3), 27) * HashMul1;
            return Mix64(h);
        }
        if (len >= 4)
        {
            ulong lo = Unsafe.ReadUnaligned<uint>(ref p);
            ulong hi = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, (nuint)(len - 4)));
            h ^= (lo | (hi << 32)) * HashMul2;
            return Mix64(h);
        }
        if (len > 0)
        {
            ulong v = p;
            if (len >= 2) v |= (ulong)Unsafe.Add(ref p, 1) << 8;
            if (len == 3) v |= (ulong)Unsafe.Add(ref p, 2) << 16;
            h ^= v * HashMul3;
        }
        return Mix64(h);
#else
        ulong h = HashMul1 ^ ((ulong)(uint)len * HashMul2);
        if (len >= 8)
        {
            if (usePartialHash)
            {
                ulong x0 = h ^ (BinaryPrimitives.ReadUInt64LittleEndian(data) * HashMul2);
                h = ((x0 << 27) | (x0 >> 37)) * HashMul1;
                ulong x1 = h ^ (BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(len - 8)) * HashMul3);
                h = ((x1 << 27) | (x1 >> 37)) * HashMul1;
                return Mix64(h);
            }
            int i = 0;
            int last = len - 8;
            while (i < last)
            {
                ulong chunk = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i));
                ulong x = h ^ (chunk * HashMul2);
                h = ((x << 27) | (x >> 37)) * HashMul1;
                i += 8;
            }
            ulong tail = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(last));
            ulong xt = h ^ (tail * HashMul3);
            h = ((xt << 27) | (xt >> 37)) * HashMul1;
            return Mix64(h);
        }
        if (len >= 4)
        {
            ulong lo = BinaryPrimitives.ReadUInt32LittleEndian(data);
            ulong hi = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(len - 4));
            h ^= (lo | (hi << 32)) * HashMul2;
            return Mix64(h);
        }
        if (len > 0)
        {
            ulong v = data[0];
            if (len >= 2) v |= (ulong)data[1] << 8;
            if (len == 3) v |= (ulong)data[2] << 16;
            h ^= v * HashMul3;
        }
        return Mix64(h);
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong FoldAscii64(ulong v)
    {
        ulong lo = v & 0x7F7F7F7F7F7F7F7FUL;
        ulong upper = (lo + 0x3F3F3F3F3F3F3F3FUL) & ~(lo + 0x2525252525252525UL) & ~v & 0x8080808080808080UL;
        return v | (upper >> 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint FoldAscii32(uint v)
    {
        uint lo = v & 0x7F7F7F7Fu;
        uint upper = (lo + 0x3F3F3F3Fu) & ~(lo + 0x25252525u) & ~v & 0x80808080u;
        return v | (upper >> 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ulong HashBytes<TCase>(ReadOnlySpan<byte> data) where TCase : struct, ICasePolicy
    {
        if (typeof(TCase) == typeof(OrdinalCasePolicy))
            return HashOrdinalBytes(data, _usePartialHash);
        return HashAsciiIgnoreCaseBytes(data, _usePartialHash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong HashAsciiIgnoreCaseBytes(ReadOnlySpan<byte> data, bool usePartialHash = false)
    {
        int len = data.Length;

#if NET10_0_OR_GREATER
        ref byte p = ref MemoryMarshal.GetReference(data);
        if (Sse42.X64.IsSupported)
        {
            ulong c0 = (uint)len;
            ulong c1 = 0x9E3779B1UL ^ (uint)len;
            if (len >= 8 && (usePartialHash || len < 16))
            {
                Vector128<byte> v = Vector128.Create(
                    Unsafe.ReadUnaligned<ulong>(ref p),
                    Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (nuint)(len - 8)))).AsByte();
                Vector128<byte> sub = v - Vector128.Create((byte)'A');
                Vector128<ulong> q = (v | (Vector128.Equals(Vector128.Min(sub, Vector128.Create((byte)25)), sub) & Vector128.Create((byte)0x20))).AsUInt64();
                c0 = Sse42.X64.Crc32(c0, q.GetElement(0));
                c1 = Sse42.X64.Crc32(c1, q.GetElement(1));
                return Mix64(c0 | (c1 << 32));
            }
            if (len >= 16)
            {
                Vector128<byte> vA = Vector128.Create((byte)'A');
                Vector128<byte> v25 = Vector128.Create((byte)25);
                Vector128<byte> v20 = Vector128.Create((byte)0x20);
                nuint i = 0;
                nuint last16 = (nuint)(len - 16);
                while (i < last16)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref p, i);
                    Vector128<byte> sub = v - vA;
                    Vector128<ulong> q = (v | (Vector128.Equals(Vector128.Min(sub, v25), sub) & v20)).AsUInt64();
                    c0 = Sse42.X64.Crc32(c0, q.GetElement(0));
                    c1 = Sse42.X64.Crc32(c1, q.GetElement(1));
                    i += 16;
                }
                Vector128<byte> vt = Vector128.LoadUnsafe(ref p, last16);
                Vector128<byte> subt = vt - vA;
                Vector128<ulong> qt = (vt | (Vector128.Equals(Vector128.Min(subt, v25), subt) & v20)).AsUInt64();
                c0 = Sse42.X64.Crc32(c0, qt.GetElement(0));
                c1 = Sse42.X64.Crc32(c1, qt.GetElement(1));
                return Mix64(c0 | (c1 << 32));
            }
            if (len >= 4)
            {
                c0 = Sse42.Crc32((uint)c0, FoldAscii32(Unsafe.ReadUnaligned<uint>(ref p)));
                c1 = Sse42.Crc32((uint)c1, FoldAscii32(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, (nuint)(len - 4)))));
                return Mix64(c0 | (c1 << 32));
            }
            if (len > 0)
            {
                uint v = p;
                if (len >= 2) v |= (uint)Unsafe.Add(ref p, 1) << 8;
                if (len == 3) v |= (uint)Unsafe.Add(ref p, 2) << 16;
                v = FoldAscii32(v);
                c0 = Sse42.Crc32((uint)c0, v);
                c1 = Sse42.Crc32((uint)c1, v ^ 0x517CC1B7u);
            }
            return Mix64(c0 | (c1 << 32));
        }

        ulong h = HashMul1 ^ ((ulong)(uint)len * HashMul2);
        if (len >= 8)
        {
            if (usePartialHash)
            {
                h = BitOperations.RotateLeft(h ^ (FoldAscii64(Unsafe.ReadUnaligned<ulong>(ref p)) * HashMul2), 27) * HashMul1;
                h = BitOperations.RotateLeft(h ^ (FoldAscii64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (nuint)(len - 8)))) * HashMul3), 27) * HashMul1;
                return Mix64(h);
            }
            nuint i = 0;
            nuint last = (nuint)(len - 8);
            while (i < last)
            {
                h = BitOperations.RotateLeft(h ^ (FoldAscii64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, i))) * HashMul2), 27) * HashMul1;
                i += 8;
            }
            h = BitOperations.RotateLeft(h ^ (FoldAscii64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, last))) * HashMul3), 27) * HashMul1;
            return Mix64(h);
        }
        if (len >= 4)
        {
            ulong lo = FoldAscii32(Unsafe.ReadUnaligned<uint>(ref p));
            ulong hi = FoldAscii32(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, (nuint)(len - 4))));
            h ^= (lo | (hi << 32)) * HashMul2;
            return Mix64(h);
        }
        if (len > 0)
        {
            uint v = p;
            if (len >= 2) v |= (uint)Unsafe.Add(ref p, 1) << 8;
            if (len == 3) v |= (uint)Unsafe.Add(ref p, 2) << 16;
            h ^= (ulong)FoldAscii32(v) * HashMul3;
        }
        return Mix64(h);
#else
        ulong h = HashMul1 ^ ((ulong)(uint)len * HashMul2);
        if (len >= 8)
        {
            if (usePartialHash)
            {
                ulong x0 = h ^ (FoldAscii64(BinaryPrimitives.ReadUInt64LittleEndian(data)) * HashMul2);
                h = ((x0 << 27) | (x0 >> 37)) * HashMul1;
                ulong x1 = h ^ (FoldAscii64(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(len - 8))) * HashMul3);
                h = ((x1 << 27) | (x1 >> 37)) * HashMul1;
                return Mix64(h);
            }
            int i = 0;
            int last = len - 8;
            while (i < last)
            {
                ulong chunk = FoldAscii64(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(i)));
                ulong x = h ^ (chunk * HashMul2);
                h = ((x << 27) | (x >> 37)) * HashMul1;
                i += 8;
            }
            ulong tail = FoldAscii64(BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(last)));
            ulong xt = h ^ (tail * HashMul3);
            h = ((xt << 27) | (xt >> 37)) * HashMul1;
            return Mix64(h);
        }
        if (len >= 4)
        {
            ulong lo = FoldAscii32(BinaryPrimitives.ReadUInt32LittleEndian(data));
            ulong hi = FoldAscii32(BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(len - 4)));
            h ^= (lo | (hi << 32)) * HashMul2;
            return Mix64(h);
        }
        if (len > 0)
        {
            uint v = data[0];
            if (len >= 2) v |= (uint)data[1] << 8;
            if (len == 3) v |= (uint)data[2] << 16;
            h ^= (ulong)FoldAscii32(v) * HashMul3;
        }
        return Mix64(h);
#endif
    }

    internal byte[] BucketsRaw => _bucketsRaw;
    internal int BucketBaseOffset => _bucketBaseOffset;
    internal int BucketMask => _bucketMask;
    internal ulong[]? Bloom => _bloom;
    internal int BloomShift => _bloomShift;
    internal bool HasExact => _hasExact;
    internal bool HasDelimSuffix => _hasDelimSuffix;
    internal bool DualHeader => _dualHeader;
    internal byte Delimiter => _delimiter;
    internal int MinBodyDelims => _minBodyDelims;
    internal bool AllAscii => _allAscii;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool MatchesLength(int len) =>
        _hasExact && (uint)(len - _exactMinLen) <= (uint)(_exactMaxLen - _exactMinLen) && (len >= 64 || (_exactLenMask & (1UL << len)) != 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool MatchesSuffixLength(int len) =>
        (uint)(len - _suffixMinLen) <= (uint)(_suffixMaxLen - _suffixMinLen) && (len >= 64 || (_suffixLenMask & (1UL << len)) != 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int VerifyMatch<TCase>(SlabArena arena, byte[]? singleSlab, uint addr, ReadOnlySpan<byte> input, bool isSuffix)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        int baseHdr = _dualHeader ? 8 : 4;
        int pidOffset = _dualHeader && isSuffix ? 4 : 0;
#if NET10_0_OR_GREATER
        if (singleSlab != null && len < LongLengthSentinel)
        {
            TCase policy = default;
            ref byte rec = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(singleSlab), (nuint)addr << 2);
            if (len == 0 || policy.SequenceEqual(input, MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref rec, (nuint)baseHdr), len)))
                return Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref rec, (nuint)pidOffset));
            return -1;
        }
#endif
        return VerifyMatchSlow<TCase>(arena, singleSlab, addr, input, len, baseHdr, pidOffset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VerifyMatchSlow<TCase>(SlabArena arena, byte[]? singleSlab, uint addr, ReadOnlySpan<byte> input, int len, int baseHdr, int pidOffset)
        where TCase : struct, ICasePolicy
    {
        TCase policy = default;
        if (len < LongLengthSentinel)
        {
            ReadOnlySpan<byte> rec = singleSlab != null
                ? new ReadOnlySpan<byte>(singleSlab, (int)(addr << 2), baseHdr + len)
                : arena.GetSpan(addr, baseHdr + len);
            if (len == 0 || policy.SequenceEqual(input, rec.Slice(baseHdr)))
                return BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(pidOffset));
            return -1;
        }

        ReadOnlySpan<byte> hdr = arena.GetSpan(addr, baseHdr + 4);
        int fullLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(baseHdr));
        if (fullLen == len)
        {
            ReadOnlySpan<byte> fullRec = arena.GetSpan(addr, baseHdr + 4 + len);
            if (policy.SequenceEqual(input, fullRec.Slice(baseHdr + 4)))
                return BinaryPrimitives.ReadInt32LittleEndian(fullRec.Slice(pidOffset));
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatchOrdinalWithHash(SlabArena arena, ReadOnlySpan<byte> input, ulong hash, out int patternId)
    {
        patternId = MatchWithHash<OrdinalCasePolicy>(arena, input, hash, isSuffix: false);
        return patternId >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatchWithHash<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ulong hash, out int patternId)
        where TCase : struct, ICasePolicy
    {
        patternId = MatchWithHash<TCase>(arena, input, hash, isSuffix: false);
        return patternId >= 0;
    }

#if NET10_0_OR_GREATER
    /// <summary>
    /// Probes the first Bucket64 for a single metadata match (used by batch prefetching).
    /// Returns: 1 = unique candidate found in <paramref name="arenaAddr"/>; 0 = definite miss; -1 = overflow/multi-match.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ProbeFirstBucket(ulong hash, int len, bool isSuffix, out uint arenaAddr)
    {
        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint kindMask = isSuffix ? SuffixMatchMask : ExactMatchMask;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel)
            | ((uint)((hash >> 41) & 0x3FFFUL) << 16)
            | (isSuffix ? FlagSuffixMeta : FlagExactMeta);
        int bucketIdx = (int)hash & _bucketMask;
        ref byte baseRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bucketsRaw), (nuint)_bucketBaseOffset);
        ref ulong bucket = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref baseRef, (nuint)bucketIdx << 6));
        ulong tags = bucket;
        ulong diff = tags ^ h2Broadcast;
        ulong matchBits = (diff - 0x0101010101010101UL) & ~diff & 0x8080808080808080UL;

        uint foundAddr = 0;
        int foundCount = 0;
        while (matchBits != 0)
        {
            int slot = (BitOperations.TrailingZeroCount(matchBits) >> 3) + 1;
            ulong packed = Unsafe.Add(ref bucket, (nuint)slot);
            if (((uint)(packed >> 32) & kindMask) == expectedMeta)
            {
                foundAddr = (uint)packed;
                foundCount++;
            }
            matchBits &= matchBits - 1;
        }
        if (foundCount == 1)
        {
            arenaAddr = foundAddr;
            return 1;
        }
        if (foundCount == 0 && tags < OverflowFlag)
        {
            arenaAddr = 0;
            return 0;
        }
        arenaAddr = 0;
        return -1;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool MayContainBloom(ulong hash)
    {
        ulong[]? bloom = _bloom;
        if (bloom == null) return true;
        ulong mask = BloomMask2(hash);
        int w = ((int)hash & _bucketMask) >> _bloomShift;
#if NET10_0_OR_GREATER
        ulong word = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bloom), (nuint)w);
#else
        ulong word = bloom[w];
#endif
        return (word & mask) == mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int MatchWithHash<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ulong hash, bool isSuffix = false)
        where TCase : struct, ICasePolicy
    {
        if (!MayContainBloom(hash))
            return -1;

        int len = input.Length;
        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint kindMask = isSuffix ? SuffixMatchMask : ExactMatchMask;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel)
            | ((uint)((hash >> 41) & 0x3FFFUL) << 16)
            | (isSuffix ? FlagSuffixMeta : FlagExactMeta);
        int bucketMask = _bucketMask;
        int bucketIdx = (int)hash & bucketMask;
        byte[]? singleSlab = arena.SingleSlab;

#if NET10_0_OR_GREATER
        ref byte baseRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bucketsRaw), (nuint)_bucketBaseOffset);
        while (true)
        {
            ref ulong bucket = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref baseRef, (nuint)bucketIdx << 6));
            ulong tags = bucket;
            ulong diff = tags ^ h2Broadcast;
            ulong matchBits = (diff - 0x0101010101010101UL) & ~diff & 0x8080808080808080UL;
            while (matchBits != 0)
            {
                int slot = (BitOperations.TrailingZeroCount(matchBits) >> 3) + 1;
                ulong packed = Unsafe.Add(ref bucket, (nuint)slot);
                if (((uint)(packed >> 32) & kindMask) == expectedMeta)
                {
                    int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input, isSuffix);
                    if (pid >= 0) return pid;
                }
                matchBits &= matchBits - 1;
            }
            if (tags < OverflowFlag)
                return -1;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
#else
        byte[] raw = _bucketsRaw;
        int baseOff = _bucketBaseOffset;
        byte h2Byte = (byte)h2;
        while (true)
        {
            int bOff = baseOff + (bucketIdx << 6);
            for (int s = 0; s < SlotsPerBucket; s++)
            {
                byte t = raw[bOff + s];
                if (t == 0)
                    return -1;
                if (t == h2Byte)
                {
                    ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(bOff + ((s + 1) << 3), 8));
                    if (((uint)(packed >> 32) & kindMask) == expectedMeta)
                    {
                        int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input, isSuffix);
                        if (pid >= 0) return pid;
                    }
                }
            }
            if (raw[bOff + 7] == 0)
                return -1;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
#endif
    }

    internal int MatchExactOnly<TCase>(SlabArena arena, ReadOnlySpan<byte> input)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        if ((uint)(len - _exactMinLen) > (uint)(_exactMaxLen - _exactMinLen) || (len < 64 && (_exactLenMask & (1UL << len)) == 0))
            return -1;

        ulong hash = HashBytes<TCase>(input);
        return MatchWithHash<TCase>(arena, input, hash, isSuffix: false);
    }

    /// <summary>
    /// Matches both exact literals and delimiter-anchored suffixes (*&lt;delim&gt;&lt;body&gt;) in one unified call.
    /// Keeps the dispatcher compact and delegates dual-mode MLP=2 Bloom overlapping to a dedicated helper.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Match<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
#if NET10_0_OR_GREATER
        if (_hasExact && _hasDelimSuffix && _bloom != null && input.Length <= 64 && input.Length >= _suffixMinLen + 1)
            return MatchDualOverlapped<TCase, TLine>(arena, input);
#endif
        if (_hasExact)
        {
            int pid = MatchExactOnly<TCase>(arena, input);
            if (pid >= 0) return pid;
        }
        if (_hasDelimSuffix)
            return MatchDelimSuffix<TCase, TLine>(arena, input);
        return -1;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int MatchDualOverlapped<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        int len = input.Length;
        ulong[] bloom = _bloom!;
        bool exLenOk = (uint)(len - _exactMinLen) <= (uint)(_exactMaxLen - _exactMinLen) && (len >= 64 || (_exactLenMask & (1UL << len)) != 0);
        ulong hEx = exLenOk ? HashBytes<TCase>(input) : 0UL;
        int bMask = _bucketMask;
        int bShift = _bloomShift;
        ref ulong bloomRef = ref MemoryMarshal.GetArrayDataReference(bloom);

        // Issue exact Bloom load early (no branch yet so OoO engine overlaps with delimiter scan + suffix hash!)
        ulong wEx = exLenOk ? Unsafe.Add(ref bloomRef, (nuint)(((int)hEx & bMask) >> bShift)) : 0UL;

        byte delim = _delimiter;
        ulong delimMask = ExtractDelimMaskUtf8(input, delim);
        int minDelims = _minBodyDelims;
        for (int skip = 0; skip < minDelims && delimMask != 0; skip++)
        {
            int topBit = 63 - BitOperations.LeadingZeroCount(delimMask);
            delimMask ^= 1UL << topBit;
        }

        // Overlap first suffix hash + Bloom load with exact Bloom load!
        int firstD = -1;
        int firstSubLen = 0;
        ulong hSf0 = 0UL;
        ulong wSf0 = 0UL;
        bool sf0LenOk = false;
        if (delimMask != 0)
        {
            firstD = 63 - BitOperations.LeadingZeroCount(delimMask);
            delimMask ^= 1UL << firstD;
            firstSubLen = len - (firstD + 1);
            sf0LenOk = (uint)(firstSubLen - _suffixMinLen) <= (uint)(_suffixMaxLen - _suffixMinLen) && (firstSubLen >= 64 || (_suffixLenMask & (1UL << firstSubLen)) != 0);
            if (sf0LenOk)
            {
                hSf0 = HashBytes<TCase>(input.Slice(firstD + 1, firstSubLen));
                wSf0 = Unsafe.Add(ref bloomRef, (nuint)(((int)hSf0 & bMask) >> bShift));
            }
        }

        // Check exact Bloom result
        if (exLenOk)
        {
            ulong mEx = BloomMask2(hEx);
            if ((wEx & mEx) == mEx)
            {
                int pid = ProbeBucketsWithHash<TCase>(arena, input, hEx, isSuffix: false);
                if (pid >= 0) return pid;
            }
        }

        TLine linePolicy = default;

        // Check first suffix Bloom result
        if (sf0LenOk)
        {
            ulong mSf0 = BloomMask2(hSf0);
            if ((wSf0 & mSf0) == mSf0)
            {
                int pid = ProbeBucketsWithHash<TCase>(arena, input.Slice(firstD + 1, firstSubLen), hSf0, isSuffix: true);
                if (pid >= 0 && (linePolicy.Singleline || firstD == 0 || input.Slice(0, firstD).IndexOf((byte)'\n') < 0))
                    return pid;
            }
        }

        // Remaining delimiter positions (only for 4+ label domains)
        while (delimMask != 0)
        {
            int d = 63 - BitOperations.LeadingZeroCount(delimMask);
            delimMask ^= 1UL << d;
            int subStart = d + 1;
            int subLen = len - subStart;
            if ((uint)(subLen - _suffixMinLen) > (uint)(_suffixMaxLen - _suffixMinLen) || (subLen < 64 && (_suffixLenMask & (1UL << subLen)) == 0))
                continue;

            ReadOnlySpan<byte> sub = input.Slice(subStart, subLen);
            ulong h = HashBytes<TCase>(sub);
            ulong m = BloomMask2(h);
            if ((Unsafe.Add(ref bloomRef, (nuint)(((int)h & bMask) >> bShift)) & m) == m)
            {
                int pid = ProbeBucketsWithHash<TCase>(arena, sub, h, isSuffix: true);
                if (pid >= 0 && (linePolicy.Singleline || d == 0 || input.Slice(0, d).IndexOf((byte)'\n') < 0))
                    return pid;
            }
        }
        return -1;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int ProbeBucketsWithHash<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ulong hash, bool isSuffix)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint kindMask = isSuffix ? SuffixMatchMask : ExactMatchMask;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel)
            | ((uint)((hash >> 41) & 0x3FFFUL) << 16)
            | (isSuffix ? FlagSuffixMeta : FlagExactMeta);
        int bucketMask = _bucketMask;
        int bucketIdx = (int)hash & bucketMask;
        byte[]? singleSlab = arena.SingleSlab;

#if NET10_0_OR_GREATER
        ref byte baseRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bucketsRaw), (nuint)_bucketBaseOffset);
        while (true)
        {
            ref ulong bucket = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref baseRef, (nuint)bucketIdx << 6));
            ulong tags = bucket;
            ulong diff = tags ^ h2Broadcast;
            ulong matchBits = (diff - 0x0101010101010101UL) & ~diff & 0x8080808080808080UL;
            while (matchBits != 0)
            {
                int slot = (BitOperations.TrailingZeroCount(matchBits) >> 3) + 1;
                ulong packed = Unsafe.Add(ref bucket, (nuint)slot);
                if (((uint)(packed >> 32) & kindMask) == expectedMeta)
                {
                    int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input, isSuffix);
                    if (pid >= 0) return pid;
                }
                matchBits &= matchBits - 1;
            }
            if (tags < OverflowFlag)
                return -1;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
#else
        byte[] raw = _bucketsRaw;
        int baseOff = _bucketBaseOffset;
        byte h2Byte = (byte)h2;
        while (true)
        {
            int bOff = baseOff + (bucketIdx << 6);
            for (int s = 0; s < SlotsPerBucket; s++)
            {
                byte t = raw[bOff + s];
                if (t == 0)
                    return -1;
                if (t == h2Byte)
                {
                    ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(bOff + ((s + 1) << 3), 8));
                    if (((uint)(packed >> 32) & kindMask) == expectedMeta)
                    {
                        int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input, isSuffix);
                        if (pid >= 0) return pid;
                    }
                }
            }
            if (raw[bOff + 7] == 0)
                return -1;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatch<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        patternId = Match<TCase, TLine>(arena, input);
        return patternId >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatchExact<TCase>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
    {
        patternId = MatchExactOnly<TCase>(arena, input);
        return patternId >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatchDelimSuffix<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        patternId = MatchDelimSuffix<TCase, TLine>(arena, input);
        return patternId >= 0;
    }

    internal int MatchDelimSuffix<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        int len = input.Length;
        int minTotal = _suffixMinLen + 1;
        if (len < minTotal) return -1;

        byte delim = _delimiter;
        int minDelims = _minBodyDelims;

#if NET10_0_OR_GREATER
        TLine linePolicy = default;
        if (len <= 64)
        {
            ulong delimMask = ExtractDelimMaskUtf8(input, delim);
            if (delimMask == 0) return -1;

            // Skip the rightmost minBodyDelims delimiters (their suffixes have too few delimiters to match any pattern).
            for (int skip = 0; skip < minDelims; skip++)
            {
                int topBit = 63 - BitOperations.LeadingZeroCount(delimMask);
                delimMask ^= 1UL << topBit;
                if (delimMask == 0) return -1;
            }

            // Probe from shortest suffix (highest delimiter index) to longest so parent domains hit on 1st probe!
            while (delimMask != 0)
            {
                int d = 63 - BitOperations.LeadingZeroCount(delimMask);
                delimMask ^= 1UL << d;
                int subStart = d + 1;
                int subLen = len - subStart;
                if ((uint)(subLen - _suffixMinLen) > (uint)(_suffixMaxLen - _suffixMinLen) || (subLen < 64 && (_suffixLenMask & (1UL << subLen)) == 0))
                    continue;

                ReadOnlySpan<byte> sub = input.Slice(subStart, subLen);
                ulong h = HashBytes<TCase>(sub);
                int pid = MatchWithHash<TCase>(arena, sub, h, isSuffix: true);
                if (pid >= 0)
                {
                    if (linePolicy.Singleline || d == 0 || input.Slice(0, d).IndexOf((byte)'\n') < 0)
                        return pid;
                }
            }
            return -1;
        }
#endif
        return MatchDelimSuffixLong<TCase, TLine>(arena, input, delim, minDelims);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int MatchDelimSuffixLong<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, byte delim, int minDelims)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        TLine linePolicy = default;
        int len = input.Length;
        int end = len;
        int delimsSeen = 0;

        while (end > 0)
        {
            int d = input.Slice(0, end).LastIndexOf(delim);
            if (d < 0) break;

            if (delimsSeen >= minDelims)
            {
                int subStart = d + 1;
                int subLen = len - subStart;
                if (subLen > _suffixMaxLen) break;
                if (MatchesSuffixLength(subLen))
                {
                    ReadOnlySpan<byte> sub = input.Slice(subStart, subLen);
                    ulong h = HashBytes<TCase>(sub);
                    int pid = MatchWithHash<TCase>(arena, sub, h, isSuffix: true);
                    if (pid >= 0 && (linePolicy.Singleline || d == 0 || input.Slice(0, d).IndexOf((byte)'\n') < 0))
                        return pid;
                }
            }

            delimsSeen++;
            end = d;
        }
        return -1;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ExtractDelimMaskUtf8(ReadOnlySpan<byte> input, byte delim)
    {
        int len = input.Length;
        ref byte p = ref MemoryMarshal.GetReference(input);

        if (Vector256.IsHardwareAccelerated && len >= 32)
        {
            Vector256<byte> vDelim = Vector256.Create(delim);
            ulong lo = Vector256.Equals(Vector256.LoadUnsafe(ref p), vDelim).ExtractMostSignificantBits();
            if (len == 32) return lo;
            int tailShift = len - 32;
            ulong hi = Vector256.Equals(Vector256.LoadUnsafe(ref p, (nuint)tailShift), vDelim).ExtractMostSignificantBits();
            return lo | (hi << tailShift);
        }

        if (Vector128.IsHardwareAccelerated && len >= 16)
        {
            Vector128<byte> vDelim = Vector128.Create(delim);
            ulong lo = Vector128.Equals(Vector128.LoadUnsafe(ref p), vDelim).ExtractMostSignificantBits();
            if (len == 16) return lo;
            if (len <= 32)
            {
                int tailShift = len - 16;
                ulong hi = Vector128.Equals(Vector128.LoadUnsafe(ref p, (nuint)tailShift), vDelim).ExtractMostSignificantBits();
                return lo | (hi << tailShift);
            }
            ulong m1 = Vector128.Equals(Vector128.LoadUnsafe(ref p, 16), vDelim).ExtractMostSignificantBits();
            ulong m2 = len >= 48
                ? Vector128.Equals(Vector128.LoadUnsafe(ref p, 32), vDelim).ExtractMostSignificantBits()
                : 0UL;
            int lastShift = len - 16;
            ulong m3 = Vector128.Equals(Vector128.LoadUnsafe(ref p, (nuint)lastShift), vDelim).ExtractMostSignificantBits();
            return lo | (m1 << 16) | (m2 << 32) | (m3 << lastShift);
        }

        ulong mask = 0;
        for (int i = 0; i < len; i++)
            if (Unsafe.Add(ref p, (nuint)i) == delim) mask |= 1UL << i;
        return mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ExtractDelimMaskUtf16(ReadOnlySpan<char> input, byte delim)
    {
        int len = input.Length;
        ref ushort p = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));

        if (Vector256.IsHardwareAccelerated && len >= 16)
        {
            Vector256<ushort> vDelim = Vector256.Create((ushort)delim);
            ulong m0 = Vector256.Equals(Vector256.LoadUnsafe(ref p), vDelim).ExtractMostSignificantBits();
            if (len == 16) return m0;
            if (len <= 32)
            {
                int s1 = len - 16;
                ulong m1 = Vector256.Equals(Vector256.LoadUnsafe(ref p, (nuint)s1), vDelim).ExtractMostSignificantBits();
                return m0 | (m1 << s1);
            }
            ulong m16 = Vector256.Equals(Vector256.LoadUnsafe(ref p, 16), vDelim).ExtractMostSignificantBits();
            ulong m32 = len >= 48 ? Vector256.Equals(Vector256.LoadUnsafe(ref p, 32), vDelim).ExtractMostSignificantBits() : 0UL;
            int sLast = len - 16;
            ulong mLast = Vector256.Equals(Vector256.LoadUnsafe(ref p, (nuint)sLast), vDelim).ExtractMostSignificantBits();
            return m0 | (m16 << 16) | (m32 << 32) | (mLast << sLast);
        }

        if (Vector128.IsHardwareAccelerated && len >= 8)
        {
            Vector128<ushort> vDelim = Vector128.Create((ushort)delim);
            ulong mask = 0;
            int i = 0;
            while (i + 8 <= len)
            {
                mask |= (ulong)Vector128.Equals(Vector128.LoadUnsafe(ref p, (nuint)i), vDelim).ExtractMostSignificantBits() << i;
                i += 8;
            }
            if (i < len)
            {
                int sLast = len - 8;
                mask |= (ulong)Vector128.Equals(Vector128.LoadUnsafe(ref p, (nuint)sLast), vDelim).ExtractMostSignificantBits() << sLast;
            }
            return mask;
        }

        ulong scalar = 0;
        for (int i = 0; i < len; i++)
            if (Unsafe.Add(ref p, (nuint)i) == delim) scalar |= 1UL << i;
        return scalar;
    }

    /// <summary>
    /// Zero-stackalloc UTF-16 ASCII case-insensitive lookup (exact and/or delimited suffix).
    /// Returns: >= 0 = matched patternId; -1 = definite miss; -2 = non-ASCII encountered in a non-ASCII set.
    /// </summary>
    internal int MatchUtf16AsciiIgnoreCase(SlabArena arena, ReadOnlySpan<char> input)
    {
        if (_hasExact && _hasDelimSuffix && _allAscii && _bloom != null && input.Length <= 64 && input.Length >= _suffixMinLen + 1)
            return MatchDualUtf16Overlapped(arena, input);

        if (_hasExact)
        {
            int pid = MatchExactUtf16AsciiIgnoreCase(arena, input, isSuffix: false);
            if (pid >= 0 || pid == -2) return pid;
        }

        if (_hasDelimSuffix)
            return MatchDelimSuffixUtf16AsciiIgnoreCase(arena, input);

        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int MatchDualUtf16Overlapped(SlabArena arena, ReadOnlySpan<char> input)
    {
        int len = input.Length;
        ulong[] bloom = _bloom!;
        bool exLenOk = (uint)(len - _exactMinLen) <= (uint)(_exactMaxLen - _exactMinLen) && (len >= 64 || (_exactLenMask & (1UL << len)) != 0);
        ulong hEx = 0UL;
        if (exLenOk && !TryHashUtf16AsciiIgnoreCase(input, _usePartialHash, out hEx))
            exLenOk = false; // Non-ASCII prefix can still match an ASCII *.suffix!

        int bMask = _bucketMask;
        int bShift = _bloomShift;
        ref ulong bloomRef = ref MemoryMarshal.GetArrayDataReference(bloom);
        ulong wEx = exLenOk ? Unsafe.Add(ref bloomRef, (nuint)(((int)hEx & bMask) >> bShift)) : 0UL;

        byte delim = _delimiter;
        ulong delimMask = ExtractDelimMaskUtf16(input, delim);
        int minDelims = _minBodyDelims;
        for (int skip = 0; skip < minDelims && delimMask != 0; skip++)
        {
            int topBit = 63 - BitOperations.LeadingZeroCount(delimMask);
            delimMask ^= 1UL << topBit;
        }

        int firstD = -1;
        int firstSubLen = 0;
        ulong hSf0 = 0UL;
        ulong wSf0 = 0UL;
        bool sf0LenOk = false;
        if (delimMask != 0)
        {
            firstD = 63 - BitOperations.LeadingZeroCount(delimMask);
            delimMask ^= 1UL << firstD;
            firstSubLen = len - (firstD + 1);
            sf0LenOk = (uint)(firstSubLen - _suffixMinLen) <= (uint)(_suffixMaxLen - _suffixMinLen) && (firstSubLen >= 64 || (_suffixLenMask & (1UL << firstSubLen)) != 0);
            if (sf0LenOk)
            {
                if (!TryHashUtf16AsciiIgnoreCase(input.Slice(firstD + 1, firstSubLen), _usePartialHash, out hSf0))
                    sf0LenOk = false;
                else
                    wSf0 = Unsafe.Add(ref bloomRef, (nuint)(((int)hSf0 & bMask) >> bShift));
            }
        }

        if (exLenOk)
        {
            ulong mEx = BloomMask2(hEx);
            if ((wEx & mEx) == mEx)
            {
                int pid = ProbeBucketsUtf16WithHash(arena, input, hEx, isSuffix: false);
                if (pid >= 0) return pid;
            }
        }

        if (sf0LenOk)
        {
            ulong mSf0 = BloomMask2(hSf0);
            if ((wSf0 & mSf0) == mSf0)
            {
                int pid = ProbeBucketsUtf16WithHash(arena, input.Slice(firstD + 1, firstSubLen), hSf0, isSuffix: true);
                if (pid >= 0 && (firstD == 0 || input.Slice(0, firstD).IndexOf('\n') < 0))
                    return pid;
            }
        }

        while (delimMask != 0)
        {
            int d = 63 - BitOperations.LeadingZeroCount(delimMask);
            delimMask ^= 1UL << d;
            int subStart = d + 1;
            int subLen = len - subStart;
            if ((uint)(subLen - _suffixMinLen) > (uint)(_suffixMaxLen - _suffixMinLen) || (subLen < 64 && (_suffixLenMask & (1UL << subLen)) == 0))
                continue;

            ReadOnlySpan<char> sub = input.Slice(subStart, subLen);
            if (TryHashUtf16AsciiIgnoreCase(sub, _usePartialHash, out ulong h))
            {
                ulong m = BloomMask2(h);
                if ((Unsafe.Add(ref bloomRef, (nuint)(((int)h & bMask) >> bShift)) & m) == m)
                {
                    int pid = ProbeBucketsUtf16WithHash(arena, sub, h, isSuffix: true);
                    if (pid >= 0 && (d == 0 || input.Slice(0, d).IndexOf('\n') < 0))
                        return pid;
                }
            }
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int ProbeBucketsUtf16WithHash(SlabArena arena, ReadOnlySpan<char> input, ulong hash, bool isSuffix)
    {
        int len = input.Length;
        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint kindMask = isSuffix ? SuffixMatchMask : ExactMatchMask;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel)
            | ((uint)((hash >> 41) & 0x3FFFUL) << 16)
            | (isSuffix ? FlagSuffixMeta : FlagExactMeta);
        int bucketMask = _bucketMask;
        int bucketIdx = (int)hash & bucketMask;
        byte[]? singleSlab = arena.SingleSlab;
        ref byte baseRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bucketsRaw), (nuint)_bucketBaseOffset);

        while (true)
        {
            ref ulong bucket = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref baseRef, (nuint)bucketIdx << 6));
            ulong tags = bucket;
            ulong diff = tags ^ h2Broadcast;
            ulong matchBits = (diff - 0x0101010101010101UL) & ~diff & 0x8080808080808080UL;
            while (matchBits != 0)
            {
                int slot = (BitOperations.TrailingZeroCount(matchBits) >> 3) + 1;
                ulong packed = Unsafe.Add(ref bucket, (nuint)slot);
                if (((uint)(packed >> 32) & kindMask) == expectedMeta)
                {
                    int pid = VerifyMatchUtf16AsciiIgnoreCase(arena, singleSlab, (uint)packed, input, isSuffix);
                    if (pid >= 0) return pid;
                }
                matchBits &= matchBits - 1;
            }
            if (tags < OverflowFlag)
                return -1;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
    }

    private int MatchDelimSuffixUtf16AsciiIgnoreCase(SlabArena arena, ReadOnlySpan<char> input)
    {
        int len = input.Length;
        if (len < _suffixMinLen + 1) return -1;

        byte delim = _delimiter;
        int minDelims = _minBodyDelims;

        if (len <= 64)
        {
            ulong delimMask = ExtractDelimMaskUtf16(input, delim);
            if (delimMask == 0) return -1;

            for (int skip = 0; skip < minDelims; skip++)
            {
                int topBit = 63 - BitOperations.LeadingZeroCount(delimMask);
                delimMask ^= 1UL << topBit;
                if (delimMask == 0) return -1;
            }

            while (delimMask != 0)
            {
                int d = 63 - BitOperations.LeadingZeroCount(delimMask);
                delimMask ^= 1UL << d;
                int subStart = d + 1;
                int subLen = len - subStart;
                if (_allAscii && ((uint)(subLen - _suffixMinLen) > (uint)(_suffixMaxLen - _suffixMinLen) || (subLen < 64 && (_suffixLenMask & (1UL << subLen)) == 0)))
                    continue;

                int pid = MatchExactUtf16AsciiIgnoreCase(arena, input.Slice(subStart, subLen), isSuffix: true);
                if (pid == -2) return -2;
                if (pid >= 0 && (d == 0 || input.Slice(0, d).IndexOf('\n') < 0))
                    return pid;
            }
            return -1;
        }

        int end = len;
        int delimsSeen = 0;
        char delimChar = (char)delim;
        while (end > 0)
        {
            int d = input.Slice(0, end).LastIndexOf(delimChar);
            if (d < 0) break;
            if (delimsSeen >= minDelims)
            {
                int subStart = d + 1;
                int subLen = len - subStart;
                if (_allAscii && subLen > _suffixMaxLen) break;
                if (!_allAscii || MatchesSuffixLength(subLen))
                {
                    int pid = MatchExactUtf16AsciiIgnoreCase(arena, input.Slice(subStart, subLen), isSuffix: true);
                    if (pid == -2) return -2;
                    if (pid >= 0 && (d == 0 || input.Slice(0, d).IndexOf('\n') < 0))
                        return pid;
                }
            }
            delimsSeen++;
            end = d;
        }
        return -1;
    }

    internal int MatchExactUtf16AsciiIgnoreCase(SlabArena arena, ReadOnlySpan<char> input, bool isSuffix)
    {
        int len = input.Length;
        if (_allAscii)
        {
            if (isSuffix)
            {
                if ((uint)(len - _suffixMinLen) > (uint)(_suffixMaxLen - _suffixMinLen) || (len < 64 && (_suffixLenMask & (1UL << len)) == 0))
                    return -1;
            }
            else
            {
                if ((uint)(len - _exactMinLen) > (uint)(_exactMaxLen - _exactMinLen) || (len < 64 && (_exactLenMask & (1UL << len)) == 0))
                    return -1;
            }
        }
        else if (len > (isSuffix ? _suffixMaxLen : _exactMaxLen))
        {
            return -1;
        }

        if (!TryHashUtf16AsciiIgnoreCase(input, _usePartialHash, out ulong hash))
            return _allAscii ? -1 : -2;

        if (!MayContainBloom(hash))
            return -1;

        if (!_allAscii && !(isSuffix ? MatchesSuffixLength(len) : MatchesLength(len)))
            return -1;

        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint kindMask = isSuffix ? SuffixMatchMask : ExactMatchMask;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel)
            | ((uint)((hash >> 41) & 0x3FFFUL) << 16)
            | (isSuffix ? FlagSuffixMeta : FlagExactMeta);
        int bucketMask = _bucketMask;
        int bucketIdx = (int)hash & bucketMask;
        byte[]? singleSlab = arena.SingleSlab;
        ref byte baseRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bucketsRaw), (nuint)_bucketBaseOffset);

        while (true)
        {
            ref ulong bucket = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref baseRef, (nuint)bucketIdx << 6));
            ulong tags = bucket;
            ulong diff = tags ^ h2Broadcast;
            ulong matchBits = (diff - 0x0101010101010101UL) & ~diff & 0x8080808080808080UL;
            while (matchBits != 0)
            {
                int slot = (BitOperations.TrailingZeroCount(matchBits) >> 3) + 1;
                ulong packed = Unsafe.Add(ref bucket, (nuint)slot);
                if (((uint)(packed >> 32) & kindMask) == expectedMeta)
                {
                    int pid = VerifyMatchUtf16AsciiIgnoreCase(arena, singleSlab, (uint)packed, input, isSuffix);
                    if (pid >= 0) return pid;
                }
                matchBits &= matchBits - 1;
            }
            if (tags < OverflowFlag)
                return -1;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryHashUtf16AsciiIgnoreCaseForSet(ReadOnlySpan<char> input, out ulong hash) =>
        TryHashUtf16AsciiIgnoreCase(input, _usePartialHash, out hash);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryHashUtf16AsciiIgnoreCase(ReadOnlySpan<char> input, bool usePartialHash, out ulong hash)
    {
        int len = input.Length;
        if (!Sse42.X64.IsSupported || !Sse2.IsSupported)
        {
            hash = 0;
            return false;
        }

        ref ushort p = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
        ulong c0 = (uint)len;
        ulong c1 = 0x9E3779B1UL ^ (uint)len;
        Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);

        if (len >= 8 && (usePartialHash || len < 16))
        {
            Vector128<ushort> u0 = Vector128.LoadUnsafe(ref p);
            Vector128<ushort> u1 = Vector128.LoadUnsafe(ref p, (nuint)(len - 8));
            if (((u0 | u1) & nonAsciiMask) != Vector128<ushort>.Zero) { hash = 0; return false; }
            Vector128<byte> b = Sse2.PackUnsignedSaturate(u0.AsInt16(), u1.AsInt16());
            Vector128<byte> sub = b - Vector128.Create((byte)'A');
            Vector128<ulong> q = (b | (Vector128.Equals(Vector128.Min(sub, Vector128.Create((byte)25)), sub) & Vector128.Create((byte)0x20))).AsUInt64();
            c0 = Sse42.X64.Crc32(c0, q.GetElement(0));
            c1 = Sse42.X64.Crc32(c1, q.GetElement(1));
            hash = Mix64(c0 | (c1 << 32));
            return true;
        }
        if (len >= 16)
        {
            Vector128<byte> vA = Vector128.Create((byte)'A');
            Vector128<byte> v25 = Vector128.Create((byte)25);
            Vector128<byte> v20 = Vector128.Create((byte)0x20);
            nuint i = 0;
            nuint last16 = (nuint)(len - 16);
            while (i < last16)
            {
                Vector128<ushort> u0 = Vector128.LoadUnsafe(ref p, i);
                Vector128<ushort> u1 = Vector128.LoadUnsafe(ref p, i + 8);
                if (((u0 | u1) & nonAsciiMask) != Vector128<ushort>.Zero) { hash = 0; return false; }
                Vector128<byte> b = Sse2.PackUnsignedSaturate(u0.AsInt16(), u1.AsInt16());
                Vector128<byte> sub = b - vA;
                Vector128<ulong> q = (b | (Vector128.Equals(Vector128.Min(sub, v25), sub) & v20)).AsUInt64();
                c0 = Sse42.X64.Crc32(c0, q.GetElement(0));
                c1 = Sse42.X64.Crc32(c1, q.GetElement(1));
                i += 16;
            }
            Vector128<ushort> t0 = Vector128.LoadUnsafe(ref p, last16);
            Vector128<ushort> t1 = Vector128.LoadUnsafe(ref p, last16 + 8);
            if (((t0 | t1) & nonAsciiMask) != Vector128<ushort>.Zero) { hash = 0; return false; }
            Vector128<byte> bt = Sse2.PackUnsignedSaturate(t0.AsInt16(), t1.AsInt16());
            Vector128<byte> subt = bt - vA;
            Vector128<ulong> qt = (bt | (Vector128.Equals(Vector128.Min(subt, v25), subt) & v20)).AsUInt64();
            c0 = Sse42.X64.Crc32(c0, qt.GetElement(0));
            c1 = Sse42.X64.Crc32(c1, qt.GetElement(1));
            hash = Mix64(c0 | (c1 << 32));
            return true;
        }
        if (len >= 4)
        {
            ulong u0 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref p));
            ulong u1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<ushort, byte>(ref Unsafe.Add(ref p, (nuint)(len - 4))));
            if (((u0 | u1) & 0xFF80FF80FF80FF80UL) != 0) { hash = 0; return false; }
            uint b0 = (uint)((u0 & 0xFF) | ((u0 >> 8) & 0xFF00) | ((u0 >> 16) & 0xFF0000) | ((u0 >> 24) & 0xFF000000));
            uint b1 = (uint)((u1 & 0xFF) | ((u1 >> 8) & 0xFF00) | ((u1 >> 16) & 0xFF0000) | ((u1 >> 24) & 0xFF000000));
            c0 = Sse42.Crc32((uint)c0, FoldAscii32(b0));
            c1 = Sse42.Crc32((uint)c1, FoldAscii32(b1));
            hash = Mix64(c0 | (c1 << 32));
            return true;
        }
        if (len > 0)
        {
            ushort ch0 = p;
            ushort ch1 = len >= 2 ? Unsafe.Add(ref p, 1) : (ushort)0;
            ushort ch2 = len == 3 ? Unsafe.Add(ref p, 2) : (ushort)0;
            if (((ch0 | ch1 | ch2) & 0xFF80) != 0) { hash = 0; return false; }
            uint v = FoldAscii32((uint)ch0 | ((uint)ch1 << 8) | ((uint)ch2 << 16));
            c0 = Sse42.Crc32((uint)c0, v);
            c1 = Sse42.Crc32((uint)c1, v ^ 0x517CC1B7u);
        }
        hash = Mix64(c0 | (c1 << 32));
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int VerifyMatchUtf16AsciiIgnoreCase(SlabArena arena, byte[]? singleSlab, uint addr, ReadOnlySpan<char> input, bool isSuffix)
    {
        int len = input.Length;
        int baseHdr = _dualHeader ? 8 : 4;
        int pidOffset = _dualHeader && isSuffix ? 4 : 0;
        if (singleSlab != null && len < LongLengthSentinel)
        {
            ref byte rec = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(singleSlab), (nuint)addr << 2);
            if (len == 0 || EqualsUtf16AsciiLowercase(input, ref Unsafe.Add(ref rec, (nuint)baseHdr), len))
                return Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref rec, (nuint)pidOffset));
            return -1;
        }
        return VerifyMatchUtf16Slow(arena, addr, input, len, baseHdr, pidOffset);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VerifyMatchUtf16Slow(SlabArena arena, uint addr, ReadOnlySpan<char> input, int len, int baseHdr, int pidOffset)
    {
        int headerBytes = len < LongLengthSentinel ? baseHdr : baseHdr + 4;
        ReadOnlySpan<byte> rec = arena.GetSpan(addr, headerBytes + len);
        if (len >= LongLengthSentinel && BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(baseHdr)) != len)
            return -1;
        if (len == 0 || EqualsUtf16AsciiLowercase(input, ref Unsafe.Add(ref MemoryMarshal.GetReference(rec), (nuint)headerBytes), len))
            return BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(pidOffset));
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EqualsUtf16AsciiLowercase(ReadOnlySpan<char> input, ref byte pPat, int len)
    {
        ref ushort pIn = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
        if (len >= 16 && Sse2.IsSupported)
        {
            Vector128<ushort> nonAsciiMask = Vector128.Create((ushort)0xFF80);
            Vector128<byte> vA = Vector128.Create((byte)'A');
            Vector128<byte> v25 = Vector128.Create((byte)25);
            Vector128<byte> v20 = Vector128.Create((byte)0x20);
            nuint i = 0;
            nuint last = (nuint)(len - 16);
            while (i < last)
            {
                Vector128<ushort> u0 = Vector128.LoadUnsafe(ref pIn, i);
                Vector128<ushort> u1 = Vector128.LoadUnsafe(ref pIn, i + 8);
                if (((u0 | u1) & nonAsciiMask) != Vector128<ushort>.Zero) return false;
                Vector128<byte> b = Sse2.PackUnsignedSaturate(u0.AsInt16(), u1.AsInt16());
                Vector128<byte> sub = b - vA;
                Vector128<byte> folded = b | (Vector128.Equals(Vector128.Min(sub, v25), sub) & v20);
                if (folded != Vector128.LoadUnsafe(ref pPat, i))
                    return false;
                i += 16;
            }
            Vector128<ushort> t0 = Vector128.LoadUnsafe(ref pIn, last);
            Vector128<ushort> t1 = Vector128.LoadUnsafe(ref pIn, last + 8);
            if (((t0 | t1) & nonAsciiMask) != Vector128<ushort>.Zero) return false;
            Vector128<byte> bt = Sse2.PackUnsignedSaturate(t0.AsInt16(), t1.AsInt16());
            Vector128<byte> subt = bt - vA;
            Vector128<byte> foldedt = bt | (Vector128.Equals(Vector128.Min(subt, v25), subt) & v20);
            return foldedt == Vector128.LoadUnsafe(ref pPat, last);
        }
        for (int i = 0; i < len; i++)
        {
            ushort ch = Unsafe.Add(ref pIn, (nuint)i);
            if (ch >= 0x80) return false;
            byte folded = (uint)(ch - 'A') <= 25u ? (byte)(ch | 0x20) : (byte)ch;
            if (folded != Unsafe.Add(ref pPat, (nuint)i)) return false;
        }
        return true;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int FindFirstDuplicateIndex(int primaryPid)
    {
        ulong[] pairs = _duplicatePairs!;
        ulong key = (ulong)(uint)primaryPid << 32;
        int lo = 0, hi = pairs.Length - 1;
        int found = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ulong v = pairs[mid];
            if (v >= key)
            {
                if ((v >> 32) == (uint)primaryPid) found = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return found;
    }

#if NET10_0_OR_GREATER
    private bool VisitWithDuplicates<TVisitor>(int pid, ref TVisitor visitor)
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        if (!visitor.Visit(pid))
            return false;
        ulong[]? pairs = _duplicatePairs;
        if (pairs != null)
        {
            int idx = FindFirstDuplicateIndex(pid);
            if (idx >= 0)
            {
                uint target = (uint)pid;
                while (idx < pairs.Length && (pairs[idx] >> 32) == target)
                {
                    if (!visitor.Visit((int)(uint)pairs[idx]))
                        return false;
                    idx++;
                }
            }
        }
        return true;
    }

    internal bool MatchAll<TCase, TLine, TVisitor>(SlabArena arena, scoped ReadOnlySpan<byte> input, ref TVisitor visitor)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        if (_hasExact && MatchesLength(input.Length))
        {
            ulong hash = HashBytes<TCase>(input);
            int pid = MatchWithHash<TCase>(arena, input, hash, isSuffix: false);
            if (pid >= 0 && !VisitWithDuplicates(pid, ref visitor))
                return false;
        }

        bool matchedAnySuffix = false;
        if (_hasDelimSuffix)
        {
            int len = input.Length;
            if (len >= _suffixMinLen + 1)
            {
                TLine linePolicy = default;
                byte delim = _delimiter;
                int minDelims = _minBodyDelims;
                int end = len;
                int delimsSeen = 0;
                while (end > 0)
                {
                    int d = input.Slice(0, end).LastIndexOf(delim);
                    if (d < 0) break;
                    if (delimsSeen >= minDelims)
                    {
                        int subStart = d + 1;
                        int subLen = len - subStart;
                        if (subLen > _suffixMaxLen) break;
                        if (MatchesSuffixLength(subLen))
                        {
                            ReadOnlySpan<byte> sub = input.Slice(subStart, subLen);
                            ulong h = HashBytes<TCase>(sub);
                            int pid = MatchWithHash<TCase>(arena, sub, h, isSuffix: true);
                            if (pid >= 0 && (linePolicy.Singleline || d == 0 || input.Slice(0, d).IndexOf((byte)'\n') < 0))
                            {
                                matchedAnySuffix = true;
                                if (!VisitWithDuplicates(pid, ref visitor))
                                    return false;
                            }
                        }
                    }
                    delimsSeen++;
                    end = d;
                }
            }
        }

        if (matchedAnySuffix && _subsumed != null)
            return _subsumed.MatchAll<TCase, TLine, TVisitor>(arena, input, ref visitor);

        return true;
    }

    internal void MatchAll<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy =>
        MatchAll<TCase, TLine, SpanMatchCollector>(arena, input, ref collector);
#else
    private void CollectWithDuplicates(int pid, ref SpanMatchCollector collector)
    {
        collector.Add(pid);
        ulong[]? pairs = _duplicatePairs;
        if (pairs != null)
        {
            int idx = FindFirstDuplicateIndex(pid);
            if (idx >= 0)
            {
                uint target = (uint)pid;
                while (idx < pairs.Length && (pairs[idx] >> 32) == target)
                {
                    collector.Add((int)(uint)pairs[idx]);
                    idx++;
                }
            }
        }
    }

    internal void MatchAll<TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        if (_hasExact && MatchesLength(input.Length))
        {
            ulong hash = HashBytes<TCase>(input);
            int pid = MatchWithHash<TCase>(arena, input, hash, isSuffix: false);
            if (pid >= 0)
                CollectWithDuplicates(pid, ref collector);
        }

        bool matchedAnySuffix = false;
        if (_hasDelimSuffix)
        {
            int len = input.Length;
            if (len >= _suffixMinLen + 1)
            {
                TLine linePolicy = default;
                byte delim = _delimiter;
                int minDelims = _minBodyDelims;
                int end = len;
                int delimsSeen = 0;
                while (end > 0)
                {
                    int d = input.Slice(0, end).LastIndexOf(delim);
                    if (d < 0) break;
                    if (delimsSeen >= minDelims)
                    {
                        int subStart = d + 1;
                        int subLen = len - subStart;
                        if (subLen > _suffixMaxLen) break;
                        if (MatchesSuffixLength(subLen))
                        {
                            ReadOnlySpan<byte> sub = input.Slice(subStart, subLen);
                            ulong h = HashBytes<TCase>(sub);
                            int pid = MatchWithHash<TCase>(arena, sub, h, isSuffix: true);
                            if (pid >= 0 && (linePolicy.Singleline || d == 0 || input.Slice(0, d).IndexOf((byte)'\n') < 0))
                            {
                                matchedAnySuffix = true;
                                CollectWithDuplicates(pid, ref collector);
                            }
                        }
                    }
                    delimsSeen++;
                    end = d;
                }
            }
        }

        if (matchedAnySuffix && _subsumed != null)
            _subsumed.MatchAll<TCase, TLine>(arena, input, ref collector);
    }
#endif
}

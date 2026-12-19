using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

/// <summary>
/// Compressed Adaptive Radix Tree (ART: Node0/Node4/Node16/Node48/Node256) serialized
/// in BFS order into a SlabArena. Supports both forward (prefix*) and reversed (*suffix)
/// matching via JIT-specialized policy structs, plus attached PrefixAndSuffix verifications.
/// </summary>
internal sealed class RadixIndex
{
    private const byte KindMask = 0x07;
    private const byte KindNode0 = 0;
    private const byte KindNode4 = 1;
    private const byte KindNode16 = 2;
    private const byte KindNode48 = 3;
    private const byte KindNode256 = 4;

    private const byte FlagWildcardTerminal = 1 << 3;
    private const byte FlagMultipleWildcardIds = 1 << 4;
    private const byte FlagVerifyList = 1 << 5;
    private const byte FlagExtendedPrefixLen = 1 << 6;
    private const byte FlagHasPrefix = 1 << 7;

    // Each VerifyEntry in SlabArena: [i32 patternId][u32 otherAddr][i32 otherLen] = 12 bytes
    private const int VerifyEntrySize = 12;

    private readonly uint _rootAddress;
    private readonly uint[]? _rootChildren;

    private RadixIndex(uint rootAddress, SlabArenaWriter arena)
    {
        _rootAddress = rootAddress;
        _rootChildren = TryBuildRootTable(rootAddress, arena);
    }

    private static uint[]? TryBuildRootTable(uint rootAddress, SlabArenaWriter arena)
    {
        ReadOnlySpan<byte> root = arena.GetStagingSpan(rootAddress, 1);
        byte header = root[0];
        if ((header & (FlagHasPrefix | FlagWildcardTerminal | FlagVerifyList)) != 0)
            return null;

        byte kind = (byte)(header & KindMask);
        if (kind == KindNode0)
            return null;

        var table = new uint[256];
        switch (kind)
        {
            case KindNode4:
            {
                int count = arena.GetStagingSpan(rootAddress, 2)[1];
                ReadOnlySpan<byte> node = arena.GetStagingSpan(rootAddress, 2 + count + count * 4);
                for (int i = 0; i < count; i++)
                    table[node[2 + i]] = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(2 + count + i * 4));
                return table;
            }
            case KindNode16:
            {
                int count = arena.GetStagingSpan(rootAddress, 2)[1];
                ReadOnlySpan<byte> node = arena.GetStagingSpan(rootAddress, 2 + 16 + count * 4);
                for (int i = 0; i < count; i++)
                    table[node[2 + i]] = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(2 + 16 + i * 4));
                return table;
            }
            case KindNode48:
            {
                int count = arena.GetStagingSpan(rootAddress, 2)[1];
                ReadOnlySpan<byte> node = arena.GetStagingSpan(rootAddress, 2 + 256 + count * 4);
                for (int b = 0; b < 256; b++)
                {
                    byte slot = node[2 + b];
                    if (slot != 0)
                        table[b] = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(2 + 256 + (slot - 1) * 4));
                }
                return table;
            }
            default: // KindNode256
            {
                ReadOnlySpan<byte> node = arena.GetStagingSpan(rootAddress, 1 + 256 * 4);
                for (int b = 0; b < 256; b++)
                    table[b] = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(1 + b * 4));
                return table;
            }
        }
    }

    internal readonly struct BuildItem
    {
        internal readonly uint SrcAddr;
        internal readonly int SrcOffset;
        internal readonly int Length;
        internal readonly int PatternId;
        internal readonly uint OtherSrcAddr;
        internal readonly int OtherSrcOffset;
        internal readonly int OtherLength;

        internal BuildItem(uint srcAddr, int srcOffset, int length, int patternId, uint otherSrcAddr = 0, int otherSrcOffset = 0, int otherLength = 0)
        {
            SrcAddr = srcAddr;
            SrcOffset = srcOffset;
            Length = length;
            PatternId = patternId;
            OtherSrcAddr = otherSrcAddr;
            OtherSrcOffset = otherSrcOffset;
            OtherLength = otherLength;
        }
    }

    private readonly struct KeyEntry
    {
        internal readonly int KeyOffset;
        internal readonly int KeyLen;
        internal readonly int PatternId;
        internal readonly uint OtherArenaAddr;
        internal readonly int OtherLen;

        internal KeyEntry(int keyOffset, int keyLen, int patternId, uint otherArenaAddr, int otherLen)
        {
            KeyOffset = keyOffset;
            KeyLen = keyLen;
            PatternId = patternId;
            OtherArenaAddr = otherArenaAddr;
            OtherLen = otherLen;
        }
    }

    private struct FlatNode
    {
        internal int PrefixOffset;
        internal int PrefixLen;
        internal int TermStart;
        internal int WildcardCount;
        internal int VerifyCount;
        internal int EdgeStart;
        internal int ChildCount;
        internal int SerializedSize;
        internal uint AllocatedAddr;

        internal FlatNode(int prefixOffset, int prefixLen, int termStart, int wildcardCount, int verifyCount, int edgeStart, int childCount)
        {
            PrefixOffset = prefixOffset;
            PrefixLen = prefixLen;
            TermStart = termStart;
            WildcardCount = wildcardCount;
            VerifyCount = verifyCount;
            EdgeStart = edgeStart;
            ChildCount = childCount;
            SerializedSize = ComputeNodeSize(prefixLen, wildcardCount, verifyCount, childCount);
            AllocatedAddr = 0;
        }
    }

    private readonly struct ChildEdge
    {
        internal readonly byte Key;
        internal readonly int ChildNodeIdx;

        internal ChildEdge(byte key, int childNodeIdx)
        {
            Key = key;
            ChildNodeIdx = childNodeIdx;
        }
    }

    private readonly struct BfsWork
    {
        internal readonly int NodeIdx;
        internal readonly int Start;
        internal readonly int End;
        internal readonly int Depth;

        internal BfsWork(int nodeIdx, int start, int end, int depth)
        {
            NodeIdx = nodeIdx;
            Start = start;
            End = end;
            Depth = depth;
        }
    }

    private struct SubtreeBuildResult
    {
        internal int NodeBase;
        internal int EdgeBase;
        internal int BfsBase;
        internal int BfsCount;
        internal int TotalAlignedBytes;
        internal uint BaseAddr;
        internal byte[]? Slab;
        internal int SlabByteOffset;
        internal bool Contiguous;
    }

    private const int ParallelThreshold = 4096;

    internal static unsafe RadixIndex Build(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        bool reversed,
        bool asciiIgnoreCase,
        PatternSource source)
    {
        int n = items.Length;
        if (n == 0)
        {
            uint emptyRoot = arena.Allocate(1, out Span<byte> emptyDst);
            emptyDst[0] = KindNode0;
            return new RadixIndex(emptyRoot, arena);
        }

        if (n >= ParallelThreshold && Environment.ProcessorCount > 1)
        {
            fixed (BuildItem* itemsPtr = &MemoryMarshal.GetReference(items))
            {
                return BuildParallel(arena, itemsPtr, n, reversed, asciiIgnoreCase, source);
            }
        }

        return BuildSequential(arena, items, reversed, asciiIgnoreCase, source);
    }

    private static unsafe RadixIndex BuildParallel(
        SlabArenaWriter arena,
        BuildItem* itemsPtr,
        int n,
        bool reversed,
        bool asciiIgnoreCase,
        PatternSource source)
    {
        int numChunks = Math.Min(Environment.ProcessorCount, Math.Max(2, (n + 1023) >> 10));
        int chunkSize = (n + numChunks - 1) / numChunks;
        int actualChunks = (n + chunkSize - 1) / chunkSize;

        nint itemsAddr = (nint)itemsPtr;
        var chunkKeyBytes = new int[actualChunks + 1];
        var chunkOtherBytes = new int[actualChunks + 1];

        // Pass A: Parallel sum of key bytes and aligned other-side bytes per chunk.
        Parallel.For(0, actualChunks, c =>
        {
            int cStart = c * chunkSize;
            int cEnd = Math.Min(n, cStart + chunkSize);
            BuildItem* pItems = (BuildItem*)itemsAddr;
            int kb = 0;
            int ob = 0;
            for (int i = cStart; i < cEnd; i++)
            {
                kb += pItems[i].Length;
                int ol = pItems[i].OtherLength;
                if (ol > 0)
                    ob += (ol + 3) & ~3;
            }
            chunkKeyBytes[c + 1] = kb;
            chunkOtherBytes[c + 1] = ob;
        });

        for (int c = 1; c <= actualChunks; c++)
        {
            chunkKeyBytes[c] += chunkKeyBytes[c - 1];
            chunkOtherBytes[c] += chunkOtherBytes[c - 1];
        }

        int totalKeyBytes = chunkKeyBytes[actualChunks];
        int totalOtherBytes = chunkOtherBytes[actualChunks];

        bool parallelOther = false;
        uint otherBaseAddr = 0;
        byte[]? otherSlab = null;
        int otherSlabBase = 0;
        if (totalOtherBytes > 0)
        {
            parallelOther = arena.TryReserveContiguous(totalOtherBytes, out otherBaseAddr, out otherSlab, out otherSlabBase);
        }

        int maxSharedNodes = n * 2 + 4;
        byte[] keyBuf = ArrayPool<byte>.Shared.Rent(totalKeyBytes > 0 ? totalKeyBytes : 1);
        KeyEntry[] rawEntries = ArrayPool<KeyEntry>.Shared.Rent(n);
        KeyEntry[] entries = ArrayPool<KeyEntry>.Shared.Rent(n);
        KeyEntry[] sharedScratch = ArrayPool<KeyEntry>.Shared.Rent(n);
        byte[] sharedBranchBytes = ArrayPool<byte>.Shared.Rent(n);
        FlatNode[] sharedNodes = ArrayPool<FlatNode>.Shared.Rent(maxSharedNodes);
        ChildEdge[] sharedEdges = ArrayPool<ChildEdge>.Shared.Rent(maxSharedNodes);
        BfsWork[] sharedStack = ArrayPool<BfsWork>.Shared.Rent(maxSharedNodes);
        int[] sharedBfs = ArrayPool<int>.Shared.Rent(maxSharedNodes);
        int[] chunkHist = ArrayPool<int>.Shared.Rent(actualChunks * 256);
        var chunkTermCounts = new int[actualChunks];

        const int MaxTopNodes = 4352;
        FlatNode[] topNodes = ArrayPool<FlatNode>.Shared.Rent(MaxTopNodes);
        ChildEdge[] topEdges = ArrayPool<ChildEdge>.Shared.Rent(MaxTopNodes);
        BfsWork[] topQueue = ArrayPool<BfsWork>.Shared.Rent(MaxTopNodes);
        BfsWork[] parallelTasks = ArrayPool<BfsWork>.Shared.Rent(MaxTopNodes);
        int[] topBfsOrder = ArrayPool<int>.Shared.Rent(MaxTopNodes);

        try
        {
            Array.Clear(chunkHist, 0, actualChunks * 256);

            // If Other > SlabSize, write Other sequentially first into rawEntries[i].OtherArenaAddr (rare >16MB case).
            uint[]? seqOtherAddrs = null;
            if (totalOtherBytes > 0 && !parallelOther)
            {
                seqOtherAddrs = ArrayPool<uint>.Shared.Rent(n);
                for (int i = 0; i < n; i++)
                {
                    BuildItem item = itemsPtr[i];
                    seqOtherAddrs[i] = item.OtherLength > 0
                        ? WriteNormalizedOther(arena, source.GetSpan(item.OtherSrcAddr, item.OtherSrcOffset, item.OtherLength), asciiIgnoreCase)
                        : 0u;
                }
            }

            try
            {
                // Pass B: Parallel SIMD key normalization + parallel Other writes + Level-0 256-way histogram!
                Parallel.For(0, actualChunks, c =>
                {
                    int cStart = c * chunkSize;
                    int cEnd = Math.Min(n, cStart + chunkSize);
                    BuildItem* pItems = (BuildItem*)itemsAddr;
                    int kPos = chunkKeyBytes[c];
                    int oPos = chunkOtherBytes[c];
                    int histBase = c * 256;
                    int termCount = 0;

                    for (int i = cStart; i < cEnd; i++)
                    {
                        BuildItem item = pItems[i];
                        int len = item.Length;
                        if (len > 0)
                        {
                            ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, len);
                            NormalizeKeyInto(raw, keyBuf.AsSpan(kPos, len), reversed, asciiIgnoreCase);
                            chunkHist[histBase + keyBuf[kPos]]++;
                        }
                        else
                        {
                            termCount++;
                        }

                        uint otherAddr = 0;
                        int ol = item.OtherLength;
                        if (ol > 0)
                        {
                            if (parallelOther)
                            {
                                ReadOnlySpan<byte> rawOther = source.GetSpan(item.OtherSrcAddr, item.OtherSrcOffset, ol);
                                NormalizeKeyInto(rawOther, otherSlab!.AsSpan(otherSlabBase + oPos, ol), reversed: false, asciiIgnoreCase);
                                otherAddr = otherBaseAddr + ((uint)oPos >> 2);
                                oPos += (ol + 3) & ~3;
                            }
                            else
                            {
                                otherAddr = seqOtherAddrs![i];
                            }
                        }

                        rawEntries[i] = new KeyEntry(kPos, len, item.PatternId, otherAddr, ol);
                        kPos += len;
                    }

                    chunkTermCounts[c] = termCount;
                });
            }
            finally
            {
                if (seqOtherAddrs != null) ArrayPool<uint>.Shared.Return(seqOtherAddrs);
            }

            // Check Level-0 histogram across chunks: if >= 2 distinct first bytes, rootLcp == 0 and we scatter in PARALLEL!
            Span<int> totalHist = stackalloc int[256];
            totalHist.Clear();
            int totalTerms = 0;
            for (int c = 0; c < actualChunks; c++)
            {
                totalTerms += chunkTermCounts[c];
                int hBase = c * 256;
                for (int b = 0; b < 256; b++)
                    totalHist[b] += chunkHist[hBase + b];
            }

            int distinctFirstBytes = 0;
            for (int b = 0; b < 256; b++)
                if (totalHist[b] > 0) distinctFirstBytes++;

            int splitThreshold = Math.Max(1024, n >> 4);
            int topNodeCount = 1;
            int topEdgeCount = 0;
            int tqHead = 0;
            int tqTail = 0;
            int taskCount = 0;

            if (distinctFirstBytes >= 2)
            {
                // Parallel Level-0 scatter from rawEntries -> entries!
                var chunkTermOffsets = new int[actualChunks];
                int tOff = 0;
                for (int c = 0; c < actualChunks; c++)
                {
                    chunkTermOffsets[c] = tOff;
                    tOff += chunkTermCounts[c];
                }

                // Prefix-sum chunkHist column-wise into per-chunk scatter offsets, and create root's children.
                int running = totalTerms;
                int rootChildCount = 0;
                for (int b = 0; b < 256; b++)
                {
                    int tot = totalHist[b];
                    if (tot == 0) continue;

                    int bucketStart = running;
                    for (int c = 0; c < actualChunks; c++)
                    {
                        int idx = c * 256 + b;
                        int cnt = chunkHist[idx];
                        chunkHist[idx] = running;
                        running += cnt;
                    }

                    int childIdx = topNodeCount++;
                    topEdges[topEdgeCount++] = new ChildEdge((byte)b, childIdx);
                    topQueue[tqTail++] = new BfsWork(childIdx, bucketStart, bucketStart + tot, 1);
                    rootChildCount++;
                }

                // Parallel scatter!
                Parallel.For(0, actualChunks, c =>
                {
                    int cStart = c * chunkSize;
                    int cEnd = Math.Min(n, cStart + chunkSize);
                    int tw = chunkTermOffsets[c];
                    int hBase = c * 256;
                    for (int i = cStart; i < cEnd; i++)
                    {
                        KeyEntry ei = rawEntries[i];
                        if (ei.KeyLen == 0)
                            entries[tw++] = ei;
                        else
                            entries[chunkHist[hBase + keyBuf[ei.KeyOffset]]++] = ei;
                    }
                });

                int rootWc = 0, rootVc = 0;
                for (int i = 0; i < totalTerms; i++)
                {
                    if (entries[i].OtherLen == 0) rootWc++;
                    else rootVc++;
                }
                topNodes[0] = new FlatNode(0, 0, 0, rootWc, rootVc, 0, rootChildCount);
            }
            else
            {
                // All keys share the same first byte (rootLcp > 0) or are empty: copy rawEntries -> entries and expand from root.
                Array.Copy(rawEntries, 0, entries, 0, n);
                topQueue[tqTail++] = new BfsWork(0, 0, n, 0);
            }

            // Expand any Level-0 buckets larger than splitThreshold IN PARALLEL (each bucket owns disjoint entries/scratch/branchBytes!).
            if (distinctFirstBytes >= 2 && tqTail > 0)
            {
                int level0Count = tqTail;
                var l1Children = new BfsWork[level0Count][];
                var l1EdgeBytes = new byte[level0Count][];
                var l1Expanded = new bool[level0Count];

                Parallel.For(0, level0Count, qIdx =>
                {
                    BfsWork w = topQueue[qIdx];
                    int start = w.Start;
                    int end = w.End;
                    int depth = w.Depth;
                    int count = end - start;
                    if (count <= splitThreshold)
                        return;

                    ref readonly KeyEntry e0 = ref entries[start];
                    int lcp = e0.KeyLen - depth;
                    int refOff = e0.KeyOffset + depth;
                    if (lcp > 0)
                    {
                        lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[end - 1], depth);
                        if (lcp > 0 && count > 2)
                            lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[start + (count >> 1)], depth);
                        if (lcp > 0)
                        {
                            for (int i = start + 1; i < end - 1; i++)
                            {
                                lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[i], depth);
                                if (lcp == 0) break;
                            }
                        }
                    }

                    int nextDepth = depth + lcp;
                    int termWrite = start;
                    int nonTermCount = 0;
                    int wildcardCount = 0;
                    int verifyCount = 0;
                    int minByte = 255;
                    int maxByte = 0;
                    Span<int> lCounts = stackalloc int[256];
                    lCounts.Clear();
                    Span<int> lOffsets = stackalloc int[256];

                    for (int i = start; i < end; i++)
                    {
                        KeyEntry ei = entries[i];
                        if (ei.KeyLen == nextDepth)
                        {
                            entries[termWrite++] = ei;
                            if (ei.OtherLen == 0) wildcardCount++;
                            else verifyCount++;
                        }
                        else
                        {
                            int b = keyBuf[ei.KeyOffset + nextDepth];
                            lCounts[b]++;
                            if (b < minByte) minByte = b;
                            if (b > maxByte) maxByte = b;
                            sharedBranchBytes[start + nonTermCount] = (byte)b;
                            sharedScratch[start + nonTermCount] = ei;
                            nonTermCount++;
                        }
                    }

                    int cc = 0;
                    if (nonTermCount > 0)
                    {
                        for (int b = minByte; b <= maxByte; b++)
                            if (lCounts[b] > 0) cc++;

                        var childWorks = new BfsWork[cc];
                        var childBytes = new byte[cc];
                        int running = termWrite;
                        int ci = 0;
                        for (int b = minByte; b <= maxByte; b++)
                        {
                            int cnt = lCounts[b];
                            if (cnt > 0)
                            {
                                lOffsets[b] = running;
                                childBytes[ci] = (byte)b;
                                childWorks[ci] = new BfsWork(-1, running, running + cnt, nextDepth + 1);
                                ci++;
                                running += cnt;
                            }
                        }

                        for (int i = 0; i < nonTermCount; i++)
                        {
                            int b = sharedBranchBytes[start + i];
                            entries[lOffsets[b]++] = sharedScratch[start + i];
                        }

                        l1Children[qIdx] = childWorks;
                        l1EdgeBytes[qIdx] = childBytes;
                    }

                    topNodes[w.NodeIdx] = new FlatNode(refOff, lcp, start, wildcardCount, verifyCount, 0, cc);
                    l1Expanded[qIdx] = true;
                });

                // Wire expanded Level-1 nodes into topNodes/topEdges and collect all parallelTasks (< 0.01 ms).
                for (int qIdx = 0; qIdx < level0Count; qIdx++)
                {
                    if (!l1Expanded[qIdx])
                    {
                        parallelTasks[taskCount++] = topQueue[qIdx];
                        continue;
                    }

                    BfsWork w = topQueue[qIdx];
                    var childWorks = l1Children[qIdx];
                    if (childWorks != null)
                    {
                        var childBytes = l1EdgeBytes[qIdx];
                        int edgeStart = topEdgeCount;
                        topNodes[w.NodeIdx].EdgeStart = edgeStart;
                        for (int ci = 0; ci < childWorks.Length; ci++)
                        {
                            int childIdx = topNodeCount++;
                            topEdges[topEdgeCount++] = new ChildEdge(childBytes[ci], childIdx);
                            BfsWork cw = childWorks[ci];
                            parallelTasks[taskCount++] = new BfsWork(childIdx, cw.Start, cw.End, cw.Depth);
                        }
                    }
                }
                tqHead = tqTail;
            }

            // Fallback sequential expansion (only used when distinctFirstBytes < 2, i.e., rootLcp > 0).
            Span<int> counts = stackalloc int[256];
            counts.Clear();
            Span<int> offsets = stackalloc int[256];

            while (tqHead < tqTail)
            {
                BfsWork w = topQueue[tqHead++];
                int start = w.Start;
                int end = w.End;
                int depth = w.Depth;
                int count = end - start;

                if (w.NodeIdx != 0 && (count <= splitThreshold || topNodeCount + 256 >= MaxTopNodes))
                {
                    parallelTasks[taskCount++] = w;
                    continue;
                }

                ref readonly KeyEntry e0 = ref entries[start];
                int lcp = e0.KeyLen - depth;
                int refOff = e0.KeyOffset + depth;
                if (lcp > 0)
                {
                    lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[end - 1], depth);
                    if (lcp > 0 && count > 2)
                        lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[start + (count >> 1)], depth);
                    if (lcp > 0)
                    {
                        for (int i = start + 1; i < end - 1; i++)
                        {
                            lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[i], depth);
                            if (lcp == 0) break;
                        }
                    }
                }

                int nextDepth = depth + lcp;
                int termWrite = start;
                int nonTermCount = 0;
                int wildcardCount = 0;
                int verifyCount = 0;
                int minByte = 255;
                int maxByte = 0;

                for (int i = start; i < end; i++)
                {
                    KeyEntry ei = entries[i];
                    if (ei.KeyLen == nextDepth)
                    {
                        entries[termWrite++] = ei;
                        if (ei.OtherLen == 0) wildcardCount++;
                        else verifyCount++;
                    }
                    else
                    {
                        int b = keyBuf[ei.KeyOffset + nextDepth];
                        counts[b]++;
                        if (b < minByte) minByte = b;
                        if (b > maxByte) maxByte = b;
                        sharedBranchBytes[nonTermCount] = (byte)b;
                        sharedScratch[nonTermCount++] = ei;
                    }
                }

                int edgeStart = topEdgeCount;
                int childCount = 0;

                if (nonTermCount > 0)
                {
                    int running = termWrite;
                    for (int b = minByte; b <= maxByte; b++)
                    {
                        int c = counts[b];
                        if (c > 0)
                        {
                            offsets[b] = running;
                            int childIdx = topNodeCount++;
                            topEdges[topEdgeCount++] = new ChildEdge((byte)b, childIdx);
                            topQueue[tqTail++] = new BfsWork(childIdx, running, running + c, nextDepth + 1);
                            childCount++;
                            running += c;
                            counts[b] = 0;
                        }
                    }

                    for (int i = 0; i < nonTermCount; i++)
                    {
                        int b = sharedBranchBytes[i];
                        entries[offsets[b]++] = sharedScratch[i];
                    }
                }

                topNodes[w.NodeIdx] = new FlatNode(refOff, lcp, start, wildcardCount, verifyCount, edgeStart, childCount);
            }

            // Step 3: Build all balanced subtrees in parallel using ZERO-CONTENTION disjoint slices (0 ArrayPool calls!).
            var results = taskCount > 0 ? new SubtreeBuildResult[taskCount] : Array.Empty<SubtreeBuildResult>();
            if (taskCount > 0)
            {
                Parallel.For(0, taskCount, tIdx =>
                {
                    BfsWork task = parallelTasks[tIdx];
                    results[tIdx] = BuildSubtreeDisjoint(
                        keyBuf,
                        entries,
                        sharedScratch,
                        sharedBranchBytes,
                        sharedNodes,
                        sharedEdges,
                        sharedStack,
                        sharedBfs,
                        task.Start,
                        task.End,
                        task.Depth);
                });
            }

            // Step 4: Reserve top-level internal nodes (in BFS order) and one contiguous slab slice per parallel subtree.
            int[] nodeToTask = ArrayPool<int>.Shared.Rent(topNodeCount);
            try
            {
                nodeToTask.AsSpan(0, topNodeCount).Fill(-1);
                for (int tIdx = 0; tIdx < taskCount; tIdx++)
                    nodeToTask[parallelTasks[tIdx].NodeIdx] = tIdx;

                int topBfsHead = 0;
                int topBfsTail = 0;
                topBfsOrder[topBfsTail++] = 0;
                while (topBfsHead < topBfsTail)
                {
                    int idx = topBfsOrder[topBfsHead++];
                    int tIdx = nodeToTask[idx];
                    if (tIdx >= 0)
                    {
                        ref SubtreeBuildResult res = ref results[tIdx];
                        if (arena.TryReserveContiguous(res.TotalAlignedBytes, out uint baseAddr, out byte[] slab, out int slabByteOffset))
                        {
                            res.BaseAddr = baseAddr;
                            res.Slab = slab;
                            res.SlabByteOffset = slabByteOffset;
                            res.Contiguous = true;
                            topNodes[idx].AllocatedAddr = baseAddr;
                        }
                        else
                        {
                            res.Contiguous = false;
                            int bfsBase = res.BfsBase;
                            for (int i = 0; i < res.BfsCount; i++)
                            {
                                ref FlatNode fn = ref sharedNodes[sharedBfs[bfsBase + i]];
                                fn.AllocatedAddr = arena.Allocate(fn.SerializedSize, out _);
                            }
                            topNodes[idx].AllocatedAddr = sharedNodes[res.NodeBase].AllocatedAddr;
                        }
                    }
                    else
                    {
                        ref FlatNode fn = ref topNodes[idx];
                        fn.AllocatedAddr = arena.Allocate(fn.SerializedSize, out _);
                        int cc = fn.ChildCount;
                        int es = fn.EdgeStart;
                        for (int j = 0; j < cc; j++)
                            topBfsOrder[topBfsTail++] = topEdges[es + j].ChildNodeIdx;
                    }
                }

                // Serialize top-level internal nodes.
                for (int i = 0; i < topBfsTail; i++)
                {
                    int idx = topBfsOrder[i];
                    if (nodeToTask[idx] >= 0) continue;
                    ref readonly FlatNode fn = ref topNodes[idx];
                    SerializeFlatNode(in fn, keyBuf, entries, topNodes, topEdges, arena.GetWritableSpan(fn.AllocatedAddr, fn.SerializedSize));
                }
            }
            finally
            {
                ArrayPool<int>.Shared.Return(nodeToTask);
            }

            // Step 5: Serialize all parallel subtrees into their disjoint slab slices in parallel!
            if (taskCount > 0)
            {
                Parallel.For(0, taskCount, tIdx =>
                {
                    ref SubtreeBuildResult res = ref results[tIdx];
                    int bfsBase = res.BfsBase;
                    int bfsCount = res.BfsCount;

                    if (res.Contiguous)
                    {
                        uint baseAddr = res.BaseAddr;
                        byte[] slab = res.Slab!;
                        int slabBase = res.SlabByteOffset;

                        for (int i = 0; i < bfsCount; i++)
                        {
                            ref FlatNode fn = ref sharedNodes[sharedBfs[bfsBase + i]];
                            uint localByteOff = fn.AllocatedAddr;
                            fn.AllocatedAddr = baseAddr + (localByteOff >> 2);
                        }

                        int localOff = 0;
                        for (int i = 0; i < bfsCount; i++)
                        {
                            ref readonly FlatNode fn = ref sharedNodes[sharedBfs[bfsBase + i]];
                            int sz = fn.SerializedSize;
                            SerializeFlatNode(in fn, keyBuf, entries, sharedNodes, sharedEdges, slab.AsSpan(slabBase + localOff, sz));
                            int aligned = (sz + 3) & ~3;
                            if (aligned == 0) aligned = 4;
                            localOff += aligned;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < bfsCount; i++)
                        {
                            ref readonly FlatNode fn = ref sharedNodes[sharedBfs[bfsBase + i]];
                            SerializeFlatNode(in fn, keyBuf, entries, sharedNodes, sharedEdges, arena.GetWritableSpan(fn.AllocatedAddr, fn.SerializedSize));
                        }
                    }
                });
            }

            return new RadixIndex(topNodes[0].AllocatedAddr, arena);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(keyBuf);
            ArrayPool<KeyEntry>.Shared.Return(rawEntries);
            ArrayPool<KeyEntry>.Shared.Return(entries);
            ArrayPool<KeyEntry>.Shared.Return(sharedScratch);
            ArrayPool<byte>.Shared.Return(sharedBranchBytes);
            ArrayPool<FlatNode>.Shared.Return(sharedNodes);
            ArrayPool<ChildEdge>.Shared.Return(sharedEdges);
            ArrayPool<BfsWork>.Shared.Return(sharedStack);
            ArrayPool<int>.Shared.Return(sharedBfs);
            ArrayPool<int>.Shared.Return(chunkHist);
            ArrayPool<FlatNode>.Shared.Return(topNodes);
            ArrayPool<ChildEdge>.Shared.Return(topEdges);
            ArrayPool<BfsWork>.Shared.Return(topQueue);
            ArrayPool<BfsWork>.Shared.Return(parallelTasks);
            ArrayPool<int>.Shared.Return(topBfsOrder);
        }
    }

    private static SubtreeBuildResult BuildSubtreeDisjoint(
        byte[] keyBuf,
        KeyEntry[] entries,
        KeyEntry[] scratch,
        byte[] branchBytes,
        FlatNode[] nodes,
        ChildEdge[] edges,
        BfsWork[] stack,
        int[] bfsOrder,
        int rangeStart,
        int rangeEnd,
        int initialDepth)
    {
        int nodeBase = rangeStart * 2;
        int edgeBase = rangeStart * 2;
        int stackBase = rangeStart * 2;
        int bfsBase = rangeStart * 2;

        Span<int> counts = stackalloc int[256];
        counts.Clear();
        Span<int> offsets = stackalloc int[256];
        Span<byte> sortedBytes = stackalloc byte[16];

        int nodeCount = nodeBase + 1;
        int edgeCount = edgeBase;
        int sp = stackBase;
        stack[sp++] = new BfsWork(nodeBase, rangeStart, rangeEnd, initialDepth);

        while (sp > stackBase)
        {
            BfsWork w = stack[--sp];
            int start = w.Start;
            int end = w.End;
            int depth = w.Depth;
            int count = end - start;

            if (count == 1)
            {
                ref readonly KeyEntry e = ref entries[start];
                int prefLen = e.KeyLen - depth;
                int wc = e.OtherLen == 0 ? 1 : 0;
                int vc = e.OtherLen > 0 ? 1 : 0;
                nodes[w.NodeIdx] = new FlatNode(e.KeyOffset + depth, prefLen, start, wc, vc, 0, 0);
                continue;
            }

            ref readonly KeyEntry e0 = ref entries[start];
            int lcp = e0.KeyLen - depth;
            int refOff = e0.KeyOffset + depth;
            if (lcp > 0)
            {
                lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[end - 1], depth);
                if (lcp > 0 && count > 2)
                    lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[start + (count >> 1)], depth);
                if (lcp > 0)
                {
                    for (int i = start + 1; i < end - 1; i++)
                    {
                        lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[i], depth);
                        if (lcp == 0) break;
                    }
                }
            }

            int nextDepth = depth + lcp;
            int termWrite = start;
            int nonTermCount = 0;
            int wildcardCount = 0;
            int verifyCount = 0;
            int edgeStart = edgeCount;
            int childCount = 0;

            if (count <= 16)
            {
                for (int i = start; i < end; i++)
                {
                    KeyEntry ei = entries[i];
                    if (ei.KeyLen == nextDepth)
                    {
                        entries[termWrite++] = ei;
                        if (ei.OtherLen == 0) wildcardCount++;
                        else verifyCount++;
                    }
                    else
                    {
                        branchBytes[rangeStart + nonTermCount] = keyBuf[ei.KeyOffset + nextDepth];
                        scratch[rangeStart + nonTermCount] = ei;
                        nonTermCount++;
                    }
                }

                if (nonTermCount == 1)
                {
                    entries[termWrite] = scratch[rangeStart];
                    byte b = branchBytes[rangeStart];
                    int childIdx = nodeCount++;
                    edges[edgeCount++] = new ChildEdge(b, childIdx);
                    stack[sp++] = new BfsWork(childIdx, termWrite, termWrite + 1, nextDepth + 1);
                    childCount = 1;
                }
                else if (nonTermCount > 1)
                {
                    for (int i = 0; i < nonTermCount; i++)
                    {
                        KeyEntry cur = scratch[rangeStart + i];
                        byte curByte = branchBytes[rangeStart + i];
                        int j = i - 1;
                        while (j >= 0 && sortedBytes[j] > curByte)
                        {
                            sortedBytes[j + 1] = sortedBytes[j];
                            entries[termWrite + j + 1] = entries[termWrite + j];
                            j--;
                        }
                        sortedBytes[j + 1] = curByte;
                        entries[termWrite + j + 1] = cur;
                    }

                    int pos = 0;
                    while (pos < nonTermCount)
                    {
                        byte b = sortedBytes[pos];
                        int runEnd = pos + 1;
                        while (runEnd < nonTermCount && sortedBytes[runEnd] == b)
                            runEnd++;

                        int childIdx = nodeCount++;
                        edges[edgeCount++] = new ChildEdge(b, childIdx);
                        stack[sp++] = new BfsWork(childIdx, termWrite + pos, termWrite + runEnd, nextDepth + 1);
                        childCount++;
                        pos = runEnd;
                    }
                }
            }
            else
            {
                int minByte = 255;
                int maxByte = 0;
                for (int i = start; i < end; i++)
                {
                    KeyEntry ei = entries[i];
                    if (ei.KeyLen == nextDepth)
                    {
                        entries[termWrite++] = ei;
                        if (ei.OtherLen == 0) wildcardCount++;
                        else verifyCount++;
                    }
                    else
                    {
                        int b = keyBuf[ei.KeyOffset + nextDepth];
                        counts[b]++;
                        if (b < minByte) minByte = b;
                        if (b > maxByte) maxByte = b;
                        branchBytes[rangeStart + nonTermCount] = (byte)b;
                        scratch[rangeStart + nonTermCount] = ei;
                        nonTermCount++;
                    }
                }

                if (nonTermCount == 1)
                {
                    counts[minByte] = 0;
                    entries[termWrite] = scratch[rangeStart];
                    int childIdx = nodeCount++;
                    edges[edgeCount++] = new ChildEdge((byte)minByte, childIdx);
                    stack[sp++] = new BfsWork(childIdx, termWrite, termWrite + 1, nextDepth + 1);
                    childCount = 1;
                }
                else if (nonTermCount > 1)
                {
                    int running = termWrite;
                    for (int b = minByte; b <= maxByte; b++)
                    {
                        int c = counts[b];
                        if (c > 0)
                        {
                            offsets[b] = running;
                            int childIdx = nodeCount++;
                            edges[edgeCount++] = new ChildEdge((byte)b, childIdx);
                            stack[sp++] = new BfsWork(childIdx, running, running + c, nextDepth + 1);
                            childCount++;
                            running += c;
                            counts[b] = 0;
                        }
                    }

                    for (int i = 0; i < nonTermCount; i++)
                    {
                        int b = branchBytes[rangeStart + i];
                        entries[offsets[b]++] = scratch[rangeStart + i];
                    }
                }
            }

            nodes[w.NodeIdx] = new FlatNode(refOff, lcp, start, wildcardCount, verifyCount, edgeStart, childCount);
        }

        // Compute local BFS order and local 4-byte-aligned byte offsets (stored temporarily in AllocatedAddr).
        int bfsHead = bfsBase;
        int bfsTail = bfsBase;
        int totalAligned = 0;
        bfsOrder[bfsTail++] = nodeBase;
        while (bfsHead < bfsTail)
        {
            int idx = bfsOrder[bfsHead++];
            ref FlatNode node = ref nodes[idx];
            node.AllocatedAddr = (uint)totalAligned;
            int aligned = (node.SerializedSize + 3) & ~3;
            if (aligned == 0) aligned = 4;
            totalAligned += aligned;

            int cc = node.ChildCount;
            if (cc > 0)
            {
                int es = node.EdgeStart;
                for (int j = 0; j < cc; j++)
                    bfsOrder[bfsTail++] = edges[es + j].ChildNodeIdx;
            }
        }

        return new SubtreeBuildResult
        {
            NodeBase = nodeBase,
            EdgeBase = edgeBase,
            BfsBase = bfsBase,
            BfsCount = bfsTail - bfsBase,
            TotalAlignedBytes = totalAligned
        };
    }

    private static RadixIndex BuildSequential(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        bool reversed,
        bool asciiIgnoreCase,
        PatternSource source)
    {
        int n = items.Length;

        int totalKeyBytes = 0;
        for (int i = 0; i < n; i++)
            totalKeyBytes += items[i].Length;

        int maxNodes = n * 2 + 2;
        byte[] keyBuf = ArrayPool<byte>.Shared.Rent(totalKeyBytes > 0 ? totalKeyBytes : 1);
        KeyEntry[] entries = ArrayPool<KeyEntry>.Shared.Rent(n);
        KeyEntry[] scratch = ArrayPool<KeyEntry>.Shared.Rent(n);
        FlatNode[] nodes = ArrayPool<FlatNode>.Shared.Rent(maxNodes);
        ChildEdge[] edges = ArrayPool<ChildEdge>.Shared.Rent(maxNodes);
        BfsWork[] stack = ArrayPool<BfsWork>.Shared.Rent(maxNodes);
        int[] bfsOrder = ArrayPool<int>.Shared.Rent(maxNodes);

        try
        {
            // Step 1: Normalize all keys into a single contiguous buffer and write verified other-sides to arena.
            int keyPos = 0;
            for (int i = 0; i < n; i++)
            {
                BuildItem item = items[i];
                int len = item.Length;
                if (len > 0)
                {
                    ReadOnlySpan<byte> raw = source.GetSpan(item.SrcAddr, item.SrcOffset, len);
                    NormalizeKeyInto(raw, keyBuf.AsSpan(keyPos, len), reversed, asciiIgnoreCase);
                }

                uint otherArenaAddr = 0;
                if (item.OtherLength > 0)
                {
                    ReadOnlySpan<byte> rawOther = source.GetSpan(item.OtherSrcAddr, item.OtherSrcOffset, item.OtherLength);
                    otherArenaAddr = WriteNormalizedOther(arena, rawOther, asciiIgnoreCase);
                }

                entries[i] = new KeyEntry(keyPos, len, item.PatternId, otherArenaAddr, item.OtherLength);
                keyPos += len;
            }

            // Step 2: L1-resident DFS MSD-radix partitioning into FlatNode[].
            Span<int> counts = stackalloc int[256];
            counts.Clear();
            Span<int> offsets = stackalloc int[256];
            Span<byte> sortedBytes = stackalloc byte[16];

            int nodeCount = 1;
            int edgeCount = 0;
            int sp = 0;
            stack[sp++] = new BfsWork(0, 0, n, 0);

            while (sp > 0)
            {
                BfsWork w = stack[--sp];
                int start = w.Start;
                int end = w.End;
                int depth = w.Depth;
                int count = end - start;

                if (count == 1)
                {
                    ref readonly KeyEntry e = ref entries[start];
                    int prefLen = e.KeyLen - depth;
                    int wc = e.OtherLen == 0 ? 1 : 0;
                    int vc = e.OtherLen > 0 ? 1 : 0;
                    nodes[w.NodeIdx] = new FlatNode(e.KeyOffset + depth, prefLen, start, wc, vc, 0, 0);
                    continue;
                }

                // Compute longest common prefix across entries[start..end] with 3-point early-shrink.
                ref readonly KeyEntry e0 = ref entries[start];
                int lcp = e0.KeyLen - depth;
                int refOff = e0.KeyOffset + depth;
                if (lcp > 0)
                {
                    // Probe last and middle elements first to shrink lcp (usually to 0) in 2 checks.
                    lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[end - 1], depth);
                    if (lcp > 0 && count > 2)
                        lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[start + (count >> 1)], depth);
                    if (lcp > 0)
                    {
                        for (int i = start + 1; i < end - 1; i++)
                        {
                            lcp = ShrinkLcp(keyBuf, refOff, lcp, in entries[i], depth);
                            if (lcp == 0) break;
                        }
                    }
                }

                int nextDepth = depth + lcp;
                int termWrite = start;
                int nonTermCount = 0;
                int wildcardCount = 0;
                int verifyCount = 0;
                int edgeStart = edgeCount;
                int childCount = 0;

                if (count <= 16)
                {
                    // Small range: separate terminals, insertion-sort non-terminals by branch byte (no 256-bin histogram).
                    for (int i = start; i < end; i++)
                    {
                        KeyEntry ei = entries[i];
                        if (ei.KeyLen == nextDepth)
                        {
                            entries[termWrite++] = ei;
                            if (ei.OtherLen == 0) wildcardCount++;
                            else verifyCount++;
                        }
                        else
                        {
                            scratch[nonTermCount++] = ei;
                        }
                    }

                    if (nonTermCount == 1)
                    {
                        entries[termWrite] = scratch[0];
                        byte b = keyBuf[scratch[0].KeyOffset + nextDepth];
                        int childIdx = nodeCount++;
                        edges[edgeCount++] = new ChildEdge(b, childIdx);
                        stack[sp++] = new BfsWork(childIdx, termWrite, termWrite + 1, nextDepth + 1);
                        childCount = 1;
                    }
                    else if (nonTermCount > 1)
                    {
                        for (int i = 0; i < nonTermCount; i++)
                        {
                            KeyEntry cur = scratch[i];
                            byte curByte = keyBuf[cur.KeyOffset + nextDepth];
                            int j = i - 1;
                            while (j >= 0 && keyBuf[entries[termWrite + j].KeyOffset + nextDepth] > curByte)
                            {
                                entries[termWrite + j + 1] = entries[termWrite + j];
                                j--;
                            }
                            entries[termWrite + j + 1] = cur;
                        }

                        int pos = termWrite;
                        while (pos < end)
                        {
                            byte b = keyBuf[entries[pos].KeyOffset + nextDepth];
                            int runEnd = pos + 1;
                            while (runEnd < end && keyBuf[entries[runEnd].KeyOffset + nextDepth] == b)
                                runEnd++;

                            int childIdx = nodeCount++;
                            edges[edgeCount++] = new ChildEdge(b, childIdx);
                            stack[sp++] = new BfsWork(childIdx, pos, runEnd, nextDepth + 1);
                            childCount++;
                            pos = runEnd;
                        }
                    }
                }
                else
                {
                    // Large range: FUSED terminal separation + 256-way histogram counting in a single pass.
                    int minByte = 255;
                    int maxByte = 0;
                    for (int i = start; i < end; i++)
                    {
                        KeyEntry ei = entries[i];
                        if (ei.KeyLen == nextDepth)
                        {
                            entries[termWrite++] = ei;
                            if (ei.OtherLen == 0) wildcardCount++;
                            else verifyCount++;
                        }
                        else
                        {
                            int b = keyBuf[ei.KeyOffset + nextDepth];
                            counts[b]++;
                            if (b < minByte) minByte = b;
                            if (b > maxByte) maxByte = b;
                            scratch[nonTermCount++] = ei;
                        }
                    }

                    if (nonTermCount == 1)
                    {
                        counts[minByte] = 0;
                        entries[termWrite] = scratch[0];
                        int childIdx = nodeCount++;
                        edges[edgeCount++] = new ChildEdge((byte)minByte, childIdx);
                        stack[sp++] = new BfsWork(childIdx, termWrite, termWrite + 1, nextDepth + 1);
                        childCount = 1;
                    }
                    else if (nonTermCount > 1)
                    {
                        int running = termWrite;
                        for (int b = minByte; b <= maxByte; b++)
                        {
                            int c = counts[b];
                            if (c > 0)
                            {
                                offsets[b] = running;
                                int childIdx = nodeCount++;
                                edges[edgeCount++] = new ChildEdge((byte)b, childIdx);
                                stack[sp++] = new BfsWork(childIdx, running, running + c, nextDepth + 1);
                                childCount++;
                                running += c;
                                counts[b] = 0;
                            }
                        }

                        for (int i = 0; i < nonTermCount; i++)
                        {
                            KeyEntry ei = scratch[i];
                            int b = keyBuf[ei.KeyOffset + nextDepth];
                            entries[offsets[b]++] = ei;
                        }
                    }
                }

                nodes[w.NodeIdx] = new FlatNode(refOff, lcp, start, wildcardCount, verifyCount, edgeStart, childCount);
            }

            // Compute BFS emission order over FlatNode[] so upper hot levels stay contiguous in L1/L2 during lookup.
            int bfsHead = 0;
            int bfsTail = 0;
            bfsOrder[bfsTail++] = 0;
            while (bfsHead < bfsTail)
            {
                int idx = bfsOrder[bfsHead++];
                ref FlatNode node = ref nodes[idx];
                node.AllocatedAddr = arena.Allocate(node.SerializedSize, out _);
                int cc = node.ChildCount;
                if (cc > 0)
                {
                    int es = node.EdgeStart;
                    for (int j = 0; j < cc; j++)
                        bfsOrder[bfsTail++] = edges[es + j].ChildNodeIdx;
                }
            }

            // Serialize every node into its allocated arena span in BFS order.
            for (int i = 0; i < bfsTail; i++)
            {
                ref readonly FlatNode node = ref nodes[bfsOrder[i]];
                SerializeFlatNode(in node, keyBuf, entries, nodes, edges, arena.GetWritableSpan(node.AllocatedAddr, node.SerializedSize));
            }

            return new RadixIndex(nodes[0].AllocatedAddr, arena);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(keyBuf);
            ArrayPool<KeyEntry>.Shared.Return(entries);
            ArrayPool<KeyEntry>.Shared.Return(scratch);
            ArrayPool<FlatNode>.Shared.Return(nodes);
            ArrayPool<ChildEdge>.Shared.Return(edges);
            ArrayPool<BfsWork>.Shared.Return(stack);
            ArrayPool<int>.Shared.Return(bfsOrder);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ShrinkLcp(byte[] keyBuf, int refOff, int lcp, in KeyEntry ei, int depth)
    {
        int rem = ei.KeyLen - depth;
        if (rem < lcp) lcp = rem;
        if (lcp == 0) return 0;

        int curOff = ei.KeyOffset + depth;
        if (keyBuf[refOff] != keyBuf[curOff]) return 0;
        if (lcp == 1) return 1;

#if NET10_0_OR_GREATER
        return keyBuf.AsSpan(refOff, lcp).CommonPrefixLength(keyBuf.AsSpan(curOff, lcp));
#else
        int k = 1;
        while (k < lcp && keyBuf[refOff + k] == keyBuf[curOff + k]) k++;
        return k;
#endif
    }

    private static void NormalizeKeyInto(ReadOnlySpan<byte> raw, Span<byte> dst, bool reversed, bool asciiIgnoreCase)
    {
        int len = raw.Length;
        if (reversed)
        {
            int last = len - 1;
            if (asciiIgnoreCase)
            {
#if NET10_0_OR_GREATER
                int i = 0;
                if (Vector128.IsHardwareAccelerated && len >= 16)
                {
                    Vector128<byte> vA = Vector128.Create((byte)'A');
                    Vector128<byte> v25 = Vector128.Create((byte)25);
                    Vector128<byte> v20 = Vector128.Create((byte)0x20);
                    Vector128<byte> revMask = Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0);
                    ref byte srcRef = ref MemoryMarshal.GetReference(raw);
                    ref byte dstRef = ref MemoryMarshal.GetReference(dst);
                    int end = len - 16;
                    while (i <= end)
                    {
                        Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)(len - 16 - i));
                        Vector128<byte> isUpper = Vector128.LessThanOrEqual(v - vA, v25);
                        Vector128<byte> folded = v | (isUpper & v20);
                        Vector128.Shuffle(folded, revMask).StoreUnsafe(ref dstRef, (nuint)i);
                        i += 16;
                    }
                }
                for (; i < len; i++)
                {
                    byte c = raw[last - i];
                    dst[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
                }
#else
                for (int i = 0; i < len; i++)
                {
                    byte c = raw[last - i];
                    dst[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
                }
#endif
            }
            else
            {
#if NET10_0_OR_GREATER
                int i = 0;
                if (Vector128.IsHardwareAccelerated && len >= 16)
                {
                    Vector128<byte> revMask = Vector128.Create((byte)15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1, 0);
                    ref byte srcRef = ref MemoryMarshal.GetReference(raw);
                    ref byte dstRef = ref MemoryMarshal.GetReference(dst);
                    int end = len - 16;
                    while (i <= end)
                    {
                        Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)(len - 16 - i));
                        Vector128.Shuffle(v, revMask).StoreUnsafe(ref dstRef, (nuint)i);
                        i += 16;
                    }
                }
                for (; i < len; i++)
                    dst[i] = raw[last - i];
#else
                for (int i = 0; i < len; i++)
                    dst[i] = raw[last - i];
#endif
            }
        }
        else if (asciiIgnoreCase)
        {
#if NET10_0_OR_GREATER
            int i = 0;
            if (Vector128.IsHardwareAccelerated && len >= 16)
            {
                Vector128<byte> vA = Vector128.Create((byte)'A');
                Vector128<byte> v25 = Vector128.Create((byte)25);
                Vector128<byte> v20 = Vector128.Create((byte)0x20);
                ref byte srcRef = ref MemoryMarshal.GetReference(raw);
                ref byte dstRef = ref MemoryMarshal.GetReference(dst);
                int end = len - 16;
                while (i <= end)
                {
                    Vector128<byte> v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                    Vector128<byte> isUpper = Vector128.LessThanOrEqual(v - vA, v25);
                    (v | (isUpper & v20)).StoreUnsafe(ref dstRef, (nuint)i);
                    i += 16;
                }
            }
            for (; i < len; i++)
            {
                byte c = raw[i];
                dst[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            }
#else
            for (int i = 0; i < len; i++)
            {
                byte c = raw[i];
                dst[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            }
#endif
        }
        else
        {
            raw.CopyTo(dst);
        }
    }

    private static uint WriteNormalizedOther(SlabArenaWriter arena, ReadOnlySpan<byte> rawOther, bool asciiIgnoreCase)
    {
        if (!asciiIgnoreCase) return arena.WriteBytes(rawOther);
        uint addr = arena.Allocate(rawOther.Length, out Span<byte> dest);
        for (int i = 0; i < rawOther.Length; i++)
        {
            byte c = rawOther[i];
            dest[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
        }
        return addr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetNodeKind(int childCount) =>
        childCount == 0 ? KindNode0 :
        childCount <= 4 ? KindNode4 :
        childCount <= 16 ? KindNode16 :
        childCount <= 48 ? KindNode48 :
        KindNode256;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeNodeSize(int prefixLen, int wildcardCount, int verifyCount, int childCount)
    {
        int size = 1;
        if (prefixLen > 0)
            size += (prefixLen <= 255 ? 1 : 2) + prefixLen;

        if (wildcardCount > 0)
            size += wildcardCount == 1 ? 4 : 2 + 4 * wildcardCount;

        if (verifyCount > 0)
            size += 2 + VerifyEntrySize * verifyCount;

        switch (GetNodeKind(childCount))
        {
            case KindNode0:
                break;
            case KindNode4:
                size += 1 + childCount + 4 * childCount;
                break;
            case KindNode16:
                size += 1 + 16 + 4 * childCount;
                break;
            case KindNode48:
                size += 1 + 256 + 4 * childCount;
                break;
            case KindNode256:
                size += 4 * 256;
                break;
        }
        return size;
    }

    private static void SerializeFlatNode(
        in FlatNode node,
        byte[] keyBuf,
        KeyEntry[] entries,
        FlatNode[] nodes,
        ChildEdge[] edges,
        Span<byte> dst)
    {
        int childCount = node.ChildCount;
        byte kind = GetNodeKind(childCount);
        byte header = kind;

        int prefixLen = node.PrefixLen;
        if (prefixLen > 0)
        {
            header |= FlagHasPrefix;
            if (prefixLen > 255) header |= FlagExtendedPrefixLen;
        }

        int wildcardCount = node.WildcardCount;
        if (wildcardCount > 0)
        {
            header |= FlagWildcardTerminal;
            if (wildcardCount > 1) header |= FlagMultipleWildcardIds;
        }

        int verifyCount = node.VerifyCount;
        if (verifyCount > 0) header |= FlagVerifyList;

        int pos = 0;
        dst[pos++] = header;

        if (prefixLen > 0)
        {
            if (prefixLen <= 255)
            {
                dst[pos++] = (byte)prefixLen;
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos), (ushort)prefixLen);
                pos += 2;
            }
            keyBuf.AsSpan(node.PrefixOffset, prefixLen).CopyTo(dst.Slice(pos, prefixLen));
            pos += prefixLen;
        }

        int termEnd = node.TermStart + wildcardCount + verifyCount;
        if (wildcardCount == 1)
        {
            for (int i = node.TermStart; i < termEnd; i++)
            {
                if (entries[i].OtherLen == 0)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos), entries[i].PatternId);
                    pos += 4;
                    break;
                }
            }
        }
        else if (wildcardCount > 1)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos), (ushort)wildcardCount);
            pos += 2;
            for (int i = node.TermStart; i < termEnd; i++)
            {
                if (entries[i].OtherLen == 0)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos), entries[i].PatternId);
                    pos += 4;
                }
            }
        }

        if (verifyCount > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos), (ushort)verifyCount);
            pos += 2;
            for (int i = node.TermStart; i < termEnd; i++)
            {
                ref readonly KeyEntry e = ref entries[i];
                if (e.OtherLen > 0)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos), e.PatternId);
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + 4), e.OtherArenaAddr);
                    BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos + 8), e.OtherLen);
                    pos += VerifyEntrySize;
                }
            }
        }

        if (childCount == 0) return;

        int edgeStart = node.EdgeStart;
        switch (kind)
        {
            case KindNode4:
                dst[pos++] = (byte)childCount;
                for (int i = 0; i < childCount; i++) dst[pos++] = edges[edgeStart + i].Key;
                for (int i = 0; i < childCount; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos), nodes[edges[edgeStart + i].ChildNodeIdx].AllocatedAddr);
                    pos += 4;
                }
                break;

            case KindNode16:
                dst[pos++] = (byte)childCount;
                dst.Slice(pos, 16).Clear();
                for (int i = 0; i < childCount; i++) dst[pos + i] = edges[edgeStart + i].Key;
                pos += 16;
                for (int i = 0; i < childCount; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos), nodes[edges[edgeStart + i].ChildNodeIdx].AllocatedAddr);
                    pos += 4;
                }
                break;

            case KindNode48:
                dst[pos++] = (byte)childCount;
                dst.Slice(pos, 256).Clear();
                for (int i = 0; i < childCount; i++)
                    dst[pos + edges[edgeStart + i].Key] = (byte)(i + 1);
                pos += 256;
                for (int i = 0; i < childCount; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos), nodes[edges[edgeStart + i].ChildNodeIdx].AllocatedAddr);
                    pos += 4;
                }
                break;

            case KindNode256:
                dst.Slice(pos, 256 * 4).Clear();
                for (int i = 0; i < childCount; i++)
                {
                    ChildEdge edge = edges[edgeStart + i];
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + edge.Key * 4), nodes[edge.ChildNodeIdx].AllocatedAddr);
                }
                break;
        }
    }

    internal bool TryMatch<TDirection, TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
#if NET10_0_OR_GREATER
        byte[]? singleSlab = arena.SingleSlab;
        if (singleSlab != null)
            return TryMatchSingleSlab<TDirection, TCase, TLine>(arena, singleSlab, input, out patternId);
#endif
        return TryMatchMultiSlab<TDirection, TCase, TLine>(arena, input, out patternId);
    }

#if NET10_0_OR_GREATER
    private bool TryMatchSingleSlab<TDirection, TCase, TLine>(SlabArena arena, byte[] singleSlab, ReadOnlySpan<byte> input, out int patternId)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        TDirection dir = default;
        TCase casePolicy = default;
        TLine linePolicy = default;

        ref byte arenaBase = ref MemoryMarshal.GetArrayDataReference(singleSlab);
        ref byte inputRef = ref MemoryMarshal.GetReference(input);
        uint nodeAddr = _rootAddress;
        int matched = 0;
        int inputLen = input.Length;

        uint[]? rootChildren = _rootChildren;
        if (rootChildren != null)
        {
            if (inputLen == 0)
            {
                patternId = -1;
                return false;
            }
            byte rawFirst = dir.IsReversed
                ? Unsafe.Add(ref inputRef, (nuint)(inputLen - 1))
                : inputRef;
            nodeAddr = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rootChildren), (nuint)casePolicy.Fold(rawFirst));
            if (nodeAddr == SlabArena.NullAddress)
            {
                patternId = -1;
                return false;
            }
            matched = 1;
        }

        while (true)
        {
            ref byte nodeRef = ref Unsafe.Add(ref arenaBase, (nuint)nodeAddr << 2);
            byte header = nodeRef;
            nuint pos = 1;

            if ((header & FlagHasPrefix) != 0)
            {
                int prefixLen;
                if ((header & FlagExtendedPrefixLen) == 0)
                {
                    prefixLen = Unsafe.Add(ref nodeRef, pos++);
                }
                else
                {
                    prefixLen = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref nodeRef, pos));
                    pos += 2;
                }

                if (matched + prefixLen > inputLen || !MatchPrefixUnsafe<TDirection, TCase>(ref inputRef, inputLen, matched, ref Unsafe.Add(ref nodeRef, pos), prefixLen))
                {
                    patternId = -1;
                    return false;
                }

                matched += prefixLen;
                pos += (nuint)prefixLen;
            }

            if ((header & FlagWildcardTerminal) != 0)
            {
                int firstPid;
                if ((header & FlagMultipleWildcardIds) == 0)
                {
                    firstPid = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref nodeRef, pos));
                    pos += 4;
                }
                else
                {
                    int wCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref nodeRef, pos));
                    firstPid = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref nodeRef, pos + 2));
                    pos += (nuint)(2 + 4 * wCount);
                }

                if (linePolicy.Singleline || !RemainingContainsLf<TDirection>(input, matched))
                {
                    patternId = firstPid;
                    return true;
                }
            }

            if ((header & FlagVerifyList) != 0)
            {
                int vCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref nodeRef, pos));
                pos += 2;
                for (int i = 0; i < vCount; i++)
                {
                    int pid = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref nodeRef, pos));
                    uint otherAddr = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, pos + 4));
                    int otherLen = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref nodeRef, pos + 8));
                    pos += VerifyEntrySize;

                    if (VerifyOppositeEnd<TDirection, TCase, TLine>(arena, input, matched, otherAddr, otherLen))
                    {
                        patternId = pid;
                        return true;
                    }
                }
            }

            if (matched == inputLen)
            {
                patternId = -1;
                return false;
            }

            byte rawNext = dir.IsReversed
                ? Unsafe.Add(ref inputRef, (nuint)(inputLen - 1 - matched))
                : Unsafe.Add(ref inputRef, (nuint)matched);
            byte nextKey = casePolicy.Fold(rawNext);

            uint childAddr = FindChildUnsafe(ref nodeRef, pos, (byte)(header & KindMask), nextKey);
            if (childAddr == SlabArena.NullAddress)
            {
                patternId = -1;
                return false;
            }

            matched++;
            nodeAddr = childAddr;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchPrefixUnsafe<TDirection, TCase>(ref byte inputRef, int inputLen, int matched, ref byte prefixRef, int prefixLen)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
    {
        TDirection dir = default;
        TCase casePolicy = default;
        if (dir.IsReversed)
        {
            int endIdx = inputLen - 1 - matched;
            for (int i = 0; i < prefixLen; i++)
            {
                if (casePolicy.Fold(Unsafe.Add(ref inputRef, (nuint)(endIdx - i))) != Unsafe.Add(ref prefixRef, (nuint)i))
                    return false;
            }
            return true;
        }
        else if (typeof(TCase) == typeof(OrdinalCasePolicy))
        {
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref inputRef, (nuint)matched), prefixLen)
                .SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref prefixRef, prefixLen));
        }
        else
        {
            for (int i = 0; i < prefixLen; i++)
            {
                if (casePolicy.Fold(Unsafe.Add(ref inputRef, (nuint)(matched + i))) != Unsafe.Add(ref prefixRef, (nuint)i))
                    return false;
            }
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FindChildUnsafe(ref byte nodeRef, nuint pos, byte kind, byte key)
    {
        switch (kind)
        {
            case KindNode0:
                return SlabArena.NullAddress;

            case KindNode4:
            {
                nuint count = Unsafe.Add(ref nodeRef, pos);
                nuint keysStart = pos + 1;
                for (nuint i = 0; i < count; i++)
                {
                    if (Unsafe.Add(ref nodeRef, keysStart + i) == key)
                        return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, keysStart + count + (i << 2)));
                }
                return SlabArena.NullAddress;
            }

            case KindNode16:
            {
                int count = Unsafe.Add(ref nodeRef, pos);
                nuint keysStart = pos + 1;
                Vector128<byte> vKeys = Vector128.LoadUnsafe(ref Unsafe.Add(ref nodeRef, keysStart));
                uint mask = Vector128.Equals(vKeys, Vector128.Create(key)).ExtractMostSignificantBits();
                mask &= (1u << count) - 1u;
                if (mask == 0) return SlabArena.NullAddress;
                nuint idx = (nuint)BitOperations.TrailingZeroCount(mask);
                return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, keysStart + 16 + (idx << 2)));
            }

            case KindNode48:
            {
                byte slot = Unsafe.Add(ref nodeRef, pos + 1 + key);
                if (slot == 0) return SlabArena.NullAddress;
                return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, pos + 1 + 256 + ((nuint)(slot - 1) << 2)));
            }

            default: // KindNode256
                return Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref nodeRef, pos + ((nuint)key << 2)));
        }
    }
#endif

    private bool TryMatchMultiSlab<TDirection, TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        TDirection dir = default;
        TCase casePolicy = default;
        TLine linePolicy = default;

        uint nodeAddr = _rootAddress;
        int matched = 0;
        int inputLen = input.Length;

        while (true)
        {
            ReadOnlySpan<byte> node = arena.GetTailSpan(nodeAddr);
            byte header = node[0];
            int pos = 1;

            if ((header & FlagHasPrefix) != 0)
            {
                int prefixLen;
                if ((header & FlagExtendedPrefixLen) == 0)
                {
                    prefixLen = node[pos++];
                }
                else
                {
                    prefixLen = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                    pos += 2;
                }

                if (matched + prefixLen > inputLen || !MatchPrefix<TDirection, TCase>(input, matched, node.Slice(pos, prefixLen)))
                {
                    patternId = -1;
                    return false;
                }

                matched += prefixLen;
                pos += prefixLen;
            }

            if ((header & FlagWildcardTerminal) != 0)
            {
                int firstPid;
                if ((header & FlagMultipleWildcardIds) == 0)
                {
                    firstPid = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos));
                    pos += 4;
                }
                else
                {
                    int wCount = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                    firstPid = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos + 2));
                    pos += 2 + 4 * wCount;
                }

                if (linePolicy.Singleline || !RemainingContainsLf<TDirection>(input, matched))
                {
                    patternId = firstPid;
                    return true;
                }
            }

            if ((header & FlagVerifyList) != 0)
            {
                int vCount = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                pos += 2;
                for (int i = 0; i < vCount; i++)
                {
                    int pid = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos));
                    uint otherAddr = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(pos + 4));
                    int otherLen = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos + 8));
                    pos += VerifyEntrySize;

                    if (VerifyOppositeEnd<TDirection, TCase, TLine>(arena, input, matched, otherAddr, otherLen))
                    {
                        patternId = pid;
                        return true;
                    }
                }
            }

            if (matched == inputLen)
            {
                patternId = -1;
                return false;
            }

            byte rawNext = dir.IsReversed ? input[inputLen - 1 - matched] : input[matched];
            byte nextKey = casePolicy.Fold(rawNext);

            uint childAddr = FindChild(node, pos, (byte)(header & KindMask), nextKey);
            if (childAddr == SlabArena.NullAddress)
            {
                patternId = -1;
                return false;
            }

            matched++;
            nodeAddr = childAddr;
        }
    }

#if NET10_0_OR_GREATER
    internal bool MatchAll<TDirection, TCase, TLine, TVisitor>(SlabArena arena, scoped ReadOnlySpan<byte> input, ref TVisitor visitor)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        TDirection dir = default;
        TCase casePolicy = default;
        TLine linePolicy = default;

        uint nodeAddr = _rootAddress;
        int matched = 0;
        int inputLen = input.Length;

        while (true)
        {
            ReadOnlySpan<byte> node = arena.GetTailSpan(nodeAddr);
            byte header = node[0];
            int pos = 1;

            if ((header & FlagHasPrefix) != 0)
            {
                int prefixLen;
                if ((header & FlagExtendedPrefixLen) == 0)
                {
                    prefixLen = node[pos++];
                }
                else
                {
                    prefixLen = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                    pos += 2;
                }

                if (matched + prefixLen > inputLen || !MatchPrefix<TDirection, TCase>(input, matched, node.Slice(pos, prefixLen)))
                    return true;

                matched += prefixLen;
                pos += prefixLen;
            }

            if ((header & FlagWildcardTerminal) != 0)
            {
                bool lineOk = linePolicy.Singleline || !RemainingContainsLf<TDirection>(input, matched);
                if ((header & FlagMultipleWildcardIds) == 0)
                {
                    if (lineOk && !visitor.Visit(BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos))))
                        return false;
                    pos += 4;
                }
                else
                {
                    int wCount = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                    pos += 2;
                    if (lineOk)
                    {
                        for (int i = 0; i < wCount; i++)
                            if (!visitor.Visit(BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos + i * 4))))
                                return false;
                    }
                    pos += 4 * wCount;
                }
            }

            if ((header & FlagVerifyList) != 0)
            {
                int vCount = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                pos += 2;
                for (int i = 0; i < vCount; i++)
                {
                    int pid = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos));
                    uint otherAddr = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(pos + 4));
                    int otherLen = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos + 8));
                    pos += VerifyEntrySize;

                    if (VerifyOppositeEnd<TDirection, TCase, TLine>(arena, input, matched, otherAddr, otherLen) && !visitor.Visit(pid))
                        return false;
                }
            }

            if (matched == inputLen) return true;

            byte rawNext = dir.IsReversed ? input[inputLen - 1 - matched] : input[matched];
            byte nextKey = casePolicy.Fold(rawNext);

            uint childAddr = FindChild(node, pos, (byte)(header & KindMask), nextKey);
            if (childAddr == SlabArena.NullAddress) return true;

            matched++;
            nodeAddr = childAddr;
        }
    }

    internal void MatchAll<TDirection, TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy =>
        MatchAll<TDirection, TCase, TLine, SpanMatchCollector>(arena, input, ref collector);
#else
    internal void MatchAll<TDirection, TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        TDirection dir = default;
        TCase casePolicy = default;
        TLine linePolicy = default;

        uint nodeAddr = _rootAddress;
        int matched = 0;
        int inputLen = input.Length;

        while (true)
        {
            ReadOnlySpan<byte> node = arena.GetTailSpan(nodeAddr);
            byte header = node[0];
            int pos = 1;

            if ((header & FlagHasPrefix) != 0)
            {
                int prefixLen;
                if ((header & FlagExtendedPrefixLen) == 0)
                {
                    prefixLen = node[pos++];
                }
                else
                {
                    prefixLen = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                    pos += 2;
                }

                if (matched + prefixLen > inputLen || !MatchPrefix<TDirection, TCase>(input, matched, node.Slice(pos, prefixLen)))
                    return;

                matched += prefixLen;
                pos += prefixLen;
            }

            if ((header & FlagWildcardTerminal) != 0)
            {
                bool lineOk = linePolicy.Singleline || !RemainingContainsLf<TDirection>(input, matched);
                if ((header & FlagMultipleWildcardIds) == 0)
                {
                    if (lineOk) collector.Add(BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos)));
                    pos += 4;
                }
                else
                {
                    int wCount = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                    pos += 2;
                    if (lineOk)
                    {
                        for (int i = 0; i < wCount; i++)
                            collector.Add(BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos + i * 4)));
                    }
                    pos += 4 * wCount;
                }
            }

            if ((header & FlagVerifyList) != 0)
            {
                int vCount = BinaryPrimitives.ReadUInt16LittleEndian(node.Slice(pos));
                pos += 2;
                for (int i = 0; i < vCount; i++)
                {
                    int pid = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos));
                    uint otherAddr = BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(pos + 4));
                    int otherLen = BinaryPrimitives.ReadInt32LittleEndian(node.Slice(pos + 8));
                    pos += VerifyEntrySize;

                    if (VerifyOppositeEnd<TDirection, TCase, TLine>(arena, input, matched, otherAddr, otherLen))
                        collector.Add(pid);
                }
            }

            if (matched == inputLen) return;

            byte rawNext = dir.IsReversed ? input[inputLen - 1 - matched] : input[matched];
            byte nextKey = casePolicy.Fold(rawNext);

            uint childAddr = FindChild(node, pos, (byte)(header & KindMask), nextKey);
            if (childAddr == SlabArena.NullAddress) return;

            matched++;
            nodeAddr = childAddr;
        }
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MatchPrefix<TDirection, TCase>(ReadOnlySpan<byte> input, int matched, ReadOnlySpan<byte> prefix)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
    {
        TDirection dir = default;
        TCase casePolicy = default;
        if (dir.IsReversed)
        {
            int endIdx = input.Length - 1 - matched;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (casePolicy.Fold(input[endIdx - i]) != prefix[i])
                    return false;
            }
            return true;
        }
        else
        {
            for (int i = 0; i < prefix.Length; i++)
            {
                if (casePolicy.Fold(input[matched + i]) != prefix[i])
                    return false;
            }
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RemainingContainsLf<TDirection>(ReadOnlySpan<byte> input, int matched)
        where TDirection : struct, IDirectionPolicy
    {
        TDirection dir = default;
        int remaining = input.Length - matched;
        if (remaining <= 0) return false;
        ReadOnlySpan<byte> slice = dir.IsReversed
            ? input.Slice(0, remaining)
            : input.Slice(matched, remaining);
        return slice.IndexOf((byte)'\n') >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool VerifyOppositeEnd<TDirection, TCase, TLine>(
        SlabArena arena, ReadOnlySpan<byte> input, int matched, uint otherAddr, int otherLen)
        where TDirection : struct, IDirectionPolicy
        where TCase : struct, ICasePolicy
        where TLine : struct, ILinePolicy
    {
        TDirection dir = default;
        TCase casePolicy = default;
        TLine linePolicy = default;

        if (input.Length < matched + otherLen) return false;

        ReadOnlySpan<byte> otherPattern = arena.GetSpan(otherAddr, otherLen);
        ReadOnlySpan<byte> otherInput;
        ReadOnlySpan<byte> middle;

        if (dir.IsReversed)
        {
            otherInput = input.Slice(0, otherLen);
            middle = input.Slice(otherLen, input.Length - matched - otherLen);
        }
        else
        {
            int suffixStart = input.Length - otherLen;
            otherInput = input.Slice(suffixStart, otherLen);
            middle = input.Slice(matched, suffixStart - matched);
        }

        if (!casePolicy.SequenceEqual(otherInput, otherPattern)) return false;
        return linePolicy.Singleline || middle.IndexOf((byte)'\n') < 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FindChild(ReadOnlySpan<byte> node, int pos, byte kind, byte key)
    {
        switch (kind)
        {
            case KindNode0:
                return SlabArena.NullAddress;

            case KindNode4:
            {
                int count = node[pos];
                int keysStart = pos + 1;
                for (int i = 0; i < count; i++)
                {
                    if (node[keysStart + i] == key)
                        return BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(keysStart + count + i * 4));
                }
                return SlabArena.NullAddress;
            }

            case KindNode16:
            {
                int count = node[pos];
                int keysStart = pos + 1;
#if NET10_0_OR_GREATER
                ref byte keysRef = ref Unsafe.Add(ref MemoryMarshal.GetReference(node), keysStart);
                Vector128<byte> vKeys = Vector128.LoadUnsafe(ref keysRef);
                uint mask = Vector128.Equals(vKeys, Vector128.Create(key)).ExtractMostSignificantBits();
                mask &= (1u << count) - 1u;
                if (mask == 0) return SlabArena.NullAddress;
                int idx = BitOperations.TrailingZeroCount(mask);
                return BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(keysStart + 16 + idx * 4));
#else
                for (int i = 0; i < count; i++)
                {
                    if (node[keysStart + i] == key)
                        return BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(keysStart + 16 + i * 4));
                }
                return SlabArena.NullAddress;
#endif
            }

            case KindNode48:
            {
                byte slot = node[pos + 1 + key];
                if (slot == 0) return SlabArena.NullAddress;
                return BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(pos + 1 + 256 + (slot - 1) * 4));
            }

            default: // KindNode256
                return BinaryPrimitives.ReadUInt32LittleEndian(node.Slice(pos + key * 4));
        }
    }
}

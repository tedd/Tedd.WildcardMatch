using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.InteropServices;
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

    private RadixIndex(uint rootAddress)
    {
        _rootAddress = rootAddress;
    }

    internal readonly struct BuildItem
    {
        internal readonly uint SrcAddr;
        internal readonly int Length;
        internal readonly int PatternId;
        internal readonly uint OtherSrcAddr;
        internal readonly int OtherLength;

        internal BuildItem(uint srcAddr, int length, int patternId, uint otherSrcAddr = 0, int otherLength = 0)
        {
            SrcAddr = srcAddr;
            Length = length;
            PatternId = patternId;
            OtherSrcAddr = otherSrcAddr;
            OtherLength = otherLength;
        }
    }

    private sealed class BuildNode
    {
        internal byte[] Prefix;
        internal List<int>? WildcardIds;
        internal List<(int PatternId, uint OtherAddr, int OtherLen)>? VerifyEntries;
        internal Dictionary<byte, BuildNode>? Children;
        internal uint AllocatedAddr;

        internal BuildNode(byte[] prefix)
        {
            Prefix = prefix;
        }
    }

    internal static RadixIndex Build(
        SlabArenaWriter arena,
        ReadOnlySpan<BuildItem> items,
        bool reversed,
        bool asciiIgnoreCase,
        SlabArenaWriter staging)
    {
        var root = new BuildNode(Array.Empty<byte>());

        for (int i = 0; i < items.Length; i++)
        {
            BuildItem item = items[i];
            ReadOnlySpan<byte> raw = staging.GetStagingSpan(item.SrcAddr, item.Length);
            byte[] key = NormalizeKey(raw, reversed, asciiIgnoreCase);

            uint otherArenaAddr = 0;
            if (item.OtherLength > 0)
            {
                ReadOnlySpan<byte> rawOther = staging.GetStagingSpan(item.OtherSrcAddr, item.OtherLength);
                otherArenaAddr = WriteNormalizedOther(arena, rawOther, asciiIgnoreCase);
            }

            Insert(root, key, item.PatternId, otherArenaAddr, item.OtherLength);
        }

        // BFS ordering so upper hot levels sit contiguously in L1/L2 cache.
        var bfs = new List<BuildNode>();
        bfs.Add(root);
        for (int i = 0; i < bfs.Count; i++)
        {
            BuildNode node = bfs[i];
            if (node.Children != null && node.Children.Count > 0)
            {
                byte[] keys = new byte[node.Children.Count];
                int k = 0;
                foreach (byte key in node.Children.Keys) keys[k++] = key;
                Array.Sort(keys);
                for (int j = 0; j < keys.Length; j++)
                    bfs.Add(node.Children[keys[j]]);
            }
        }

        // Pass 1: allocate every node's arena address up front (no backpatching needed).
        for (int i = 0; i < bfs.Count; i++)
        {
            BuildNode node = bfs[i];
            int size = ComputeNodeSize(node);
            node.AllocatedAddr = arena.Allocate(size, out _);
        }

        // Pass 2: serialize every node into its allocated arena span.
        for (int i = 0; i < bfs.Count; i++)
        {
            BuildNode node = bfs[i];
            int size = ComputeNodeSize(node);
            SerializeNode(node, arena.GetWritableSpan(node.AllocatedAddr, size));
        }

        return new RadixIndex(root.AllocatedAddr);
    }

    private static byte[] NormalizeKey(ReadOnlySpan<byte> raw, bool reversed, bool asciiIgnoreCase)
    {
        var key = new byte[raw.Length];
        if (reversed)
        {
            for (int i = 0; i < raw.Length; i++)
            {
                byte c = raw[raw.Length - 1 - i];
                key[i] = asciiIgnoreCase && (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            }
        }
        else if (asciiIgnoreCase)
        {
            for (int i = 0; i < raw.Length; i++)
            {
                byte c = raw[i];
                key[i] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            }
        }
        else
        {
            raw.CopyTo(key);
        }
        return key;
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

    private static void Insert(BuildNode root, byte[] key, int patternId, uint otherArenaAddr, int otherLen)
    {
        BuildNode current = root;
        int pos = 0;

        while (true)
        {
            if (pos == key.Length)
            {
                AttachTerminal(current, patternId, otherArenaAddr, otherLen);
                return;
            }

            byte nextByte = key[pos];
            if (current.Children == null || !current.Children.TryGetValue(nextByte, out BuildNode? child))
            {
                int rem = key.Length - pos - 1;
                byte[] remPrefix = rem == 0 ? Array.Empty<byte>() : key.AsSpan(pos + 1, rem).ToArray();
                var leaf = new BuildNode(remPrefix);
                AttachTerminal(leaf, patternId, otherArenaAddr, otherLen);
                current.Children ??= new Dictionary<byte, BuildNode>();
                current.Children[nextByte] = leaf;
                return;
            }

            pos++;
            byte[] childPrefix = child.Prefix;
            int common = 0;
            int maxCommon = Math.Min(childPrefix.Length, key.Length - pos);
            while (common < maxCommon && childPrefix[common] == key[pos + common])
                common++;

            if (common == childPrefix.Length)
            {
                pos += common;
                current = child;
                continue;
            }

            // Split child at `common`.
            var split = new BuildNode(common == 0 ? Array.Empty<byte>() : childPrefix.AsSpan(0, common).ToArray());
            split.Children = new Dictionary<byte, BuildNode>(2);

            byte oldBranchByte = childPrefix[common];
            int oldRem = childPrefix.Length - common - 1;
            child.Prefix = oldRem == 0 ? Array.Empty<byte>() : childPrefix.AsSpan(common + 1, oldRem).ToArray();
            split.Children[oldBranchByte] = child;
            current.Children[nextByte] = split;

            pos += common;
            if (pos == key.Length)
            {
                AttachTerminal(split, patternId, otherArenaAddr, otherLen);
                return;
            }

            byte newBranchByte = key[pos];
            int newRem = key.Length - pos - 1;
            var newLeaf = new BuildNode(newRem == 0 ? Array.Empty<byte>() : key.AsSpan(pos + 1, newRem).ToArray());
            AttachTerminal(newLeaf, patternId, otherArenaAddr, otherLen);
            split.Children[newBranchByte] = newLeaf;
            return;
        }
    }

    private static void AttachTerminal(BuildNode node, int patternId, uint otherArenaAddr, int otherLen)
    {
        if (otherLen > 0)
        {
            node.VerifyEntries ??= new List<(int, uint, int)>(1);
            node.VerifyEntries.Add((patternId, otherArenaAddr, otherLen));
        }
        else
        {
            node.WildcardIds ??= new List<int>(1);
            node.WildcardIds.Add(patternId);
        }
    }

    private static byte GetNodeKind(int childCount) =>
        childCount == 0 ? KindNode0 :
        childCount <= 4 ? KindNode4 :
        childCount <= 16 ? KindNode16 :
        childCount <= 48 ? KindNode48 :
        KindNode256;

    private static int ComputeNodeSize(BuildNode node)
    {
        int size = 1;
        int prefixLen = node.Prefix.Length;
        if (prefixLen > 0)
            size += (prefixLen <= 255 ? 1 : 2) + prefixLen;

        if (node.WildcardIds != null && node.WildcardIds.Count > 0)
            size += node.WildcardIds.Count == 1 ? 4 : 2 + 4 * node.WildcardIds.Count;

        if (node.VerifyEntries != null && node.VerifyEntries.Count > 0)
            size += 2 + VerifyEntrySize * node.VerifyEntries.Count;

        int childCount = node.Children?.Count ?? 0;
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

    private static void SerializeNode(BuildNode node, Span<byte> dst)
    {
        int childCount = node.Children?.Count ?? 0;
        byte kind = GetNodeKind(childCount);
        byte header = kind;

        int prefixLen = node.Prefix.Length;
        if (prefixLen > 0)
        {
            header |= FlagHasPrefix;
            if (prefixLen > 255) header |= FlagExtendedPrefixLen;
        }

        int wildcardCount = node.WildcardIds?.Count ?? 0;
        if (wildcardCount > 0)
        {
            header |= FlagWildcardTerminal;
            if (wildcardCount > 1) header |= FlagMultipleWildcardIds;
        }

        int verifyCount = node.VerifyEntries?.Count ?? 0;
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
            node.Prefix.AsSpan().CopyTo(dst.Slice(pos, prefixLen));
            pos += prefixLen;
        }

        if (wildcardCount == 1)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos), node.WildcardIds![0]);
            pos += 4;
        }
        else if (wildcardCount > 1)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos), (ushort)wildcardCount);
            pos += 2;
            for (int i = 0; i < wildcardCount; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos), node.WildcardIds![i]);
                pos += 4;
            }
        }

        if (verifyCount > 0)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(pos), (ushort)verifyCount);
            pos += 2;
            for (int i = 0; i < verifyCount; i++)
            {
                var (pid, otherAddr, otherLen) = node.VerifyEntries![i];
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos), pid);
                BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + 4), otherAddr);
                BinaryPrimitives.WriteInt32LittleEndian(dst.Slice(pos + 8), otherLen);
                pos += VerifyEntrySize;
            }
        }

        if (childCount == 0) return;

        byte[] keys = new byte[childCount];
        int k = 0;
        foreach (byte key in node.Children!.Keys) keys[k++] = key;
        Array.Sort(keys);

        switch (kind)
        {
            case KindNode4:
                dst[pos++] = (byte)childCount;
                for (int i = 0; i < childCount; i++) dst[pos++] = keys[i];
                for (int i = 0; i < childCount; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos), node.Children[keys[i]].AllocatedAddr);
                    pos += 4;
                }
                break;

            case KindNode16:
                dst[pos++] = (byte)childCount;
                dst.Slice(pos, 16).Clear();
                for (int i = 0; i < childCount; i++) dst[pos + i] = keys[i];
                pos += 16;
                for (int i = 0; i < childCount; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos), node.Children[keys[i]].AllocatedAddr);
                    pos += 4;
                }
                break;

            case KindNode48:
                dst[pos++] = (byte)childCount;
                dst.Slice(pos, 256).Clear();
                for (int i = 0; i < childCount; i++)
                    dst[pos + keys[i]] = (byte)(i + 1);
                pos += 256;
                for (int i = 0; i < childCount; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos), node.Children[keys[i]].AllocatedAddr);
                    pos += 4;
                }
                break;

            case KindNode256:
                dst.Slice(pos, 256 * 4).Clear();
                for (int i = 0; i < childCount; i++)
                {
                    byte key = keys[i];
                    BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(pos + key * 4), node.Children[key].AllocatedAddr);
                }
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatch<TDirection, TCase, TLine>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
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

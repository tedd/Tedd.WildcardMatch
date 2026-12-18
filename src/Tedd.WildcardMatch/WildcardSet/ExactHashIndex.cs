using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

/// <summary>
/// Flat open-addressed hash table for exact literal patterns stored in SlabArena.
/// Uses 1-byte SwissTable-style control metadata (16-wide Vector128 probe on .NET 10+),
/// an 8-byte wide chunk hash, and a 64-bit length bitmask for 1-cycle length rejection.
/// </summary>
internal sealed class ExactHashIndex
{
    private const byte EmptyCtrl = 0;
    private const ulong HashMul1 = 0x9E3779B185EBCA87UL;
    private const ulong HashMul2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong HashMul3 = 0x165667B19E3779F9UL;

    private readonly struct Entry
    {
        internal readonly uint ArenaAddr;
        internal readonly int Length;
        internal readonly int PatternId;

        internal Entry(uint arenaAddr, int length, int patternId)
        {
            ArenaAddr = arenaAddr;
            Length = length;
            PatternId = patternId;
        }
    }

    private readonly byte[] _control;
    private readonly Entry[] _entries;
    private readonly int _mask;
    private readonly int _minLength;
    private readonly int _maxLength;
    private readonly ulong _lengthMask;

    private ExactHashIndex(byte[] control, Entry[] entries, int mask, int minLength, int maxLength, ulong lengthMask)
    {
        _control = control;
        _entries = entries;
        _mask = mask;
        _minLength = minLength;
        _maxLength = maxLength;
        _lengthMask = lengthMask;
    }

    internal static ExactHashIndex Build(SlabArenaWriter arena, ReadOnlySpan<(uint SrcAddr, int Length, int PatternId)> items, bool asciiIgnoreCase, PatternSource source)
    {
        int capacity = 16;
        int target = (int)(((long)items.Length * 4 + 2) / 3);
        if (target < 16) target = 16;
        while (capacity < target) capacity <<= 1;

        int mask = capacity - 1;
        // +16 mirrored tail bytes so Vector128.LoadUnsafe at any index in [0..mask] is always in-bounds.
        var control = new byte[capacity + 16];
        var entries = new Entry[capacity];

        int minLen = int.MaxValue;
        int maxLen = 0;
        ulong lenMask = 0;

        for (int i = 0; i < items.Length; i++)
        {
            var (srcAddr, length, patternId) = items[i];
            if (length < minLen) minLen = length;
            if (length > maxLen) maxLen = length;
            if (length < 64) lenMask |= 1UL << length;

            ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, 0, length);

            uint dstAddr;
            ulong hash;
            if (length == 0)
            {
                dstAddr = SlabArena.NullAddress;
                hash = HashOrdinalBytes(ReadOnlySpan<byte>.Empty);
            }
            else if (asciiIgnoreCase)
            {
                dstAddr = arena.Allocate(length, out Span<byte> dest);
                GeneralPatternIndex.FoldAsciiToBuffer(raw, dest);
                hash = HashOrdinalBytes(dest);
            }
            else
            {
                dstAddr = arena.WriteBytes(raw);
                hash = HashOrdinalBytes(raw);
            }

            byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
            int slot = (int)hash & mask;
            while (control[slot] != EmptyCtrl)
                slot = (slot + 1) & mask;

            control[slot] = h2;
            if (slot < 16) control[capacity + slot] = h2;
            entries[slot] = new Entry(dstAddr, length, patternId);
        }

        if (items.Length == 0) minLen = 0;
        return new ExactHashIndex(control, entries, mask, minLen, maxLen, lenMask);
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
    internal static ulong HashOrdinalBytes(ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        ulong h = HashMul1 ^ ((ulong)(uint)len * HashMul2);

#if NET10_0_OR_GREATER
        ref byte p = ref MemoryMarshal.GetReference(data);
        if (len >= 8)
        {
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
        if (len >= 8)
        {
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
    private static ulong HashBytes<TCase>(ReadOnlySpan<byte> data) where TCase : struct, ICasePolicy
    {
        if (typeof(TCase) == typeof(OrdinalCasePolicy))
            return HashOrdinalBytes(data);
        return HashAsciiIgnoreCaseBytes(data);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong HashAsciiIgnoreCaseBytes(ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        if (len <= 256)
        {
            Span<byte> folded = stackalloc byte[256];
            if (len > 0) GeneralPatternIndex.FoldAsciiToBuffer(data, folded);
            return HashOrdinalBytes(folded.Slice(0, len));
        }

        // Exact same chunking as HashOrdinalBytes, folding each 8-byte chunk on stack.
        Span<byte> chunkBuf = stackalloc byte[8];
        ulong h = HashMul1 ^ ((ulong)(uint)len * HashMul2);
        int i = 0;
        int last = len - 8;
        while (i < last)
        {
            GeneralPatternIndex.FoldAsciiToBuffer(data.Slice(i, 8), chunkBuf);
            ulong chunk = BinaryPrimitives.ReadUInt64LittleEndian(chunkBuf);
            ulong x = h ^ (chunk * HashMul2);
            h = ((x << 27) | (x >> 37)) * HashMul1;
            i += 8;
        }
        GeneralPatternIndex.FoldAsciiToBuffer(data.Slice(last, 8), chunkBuf);
        ulong tail = BinaryPrimitives.ReadUInt64LittleEndian(chunkBuf);
        ulong xt = h ^ (tail * HashMul3);
        h = ((xt << 27) | (xt >> 37)) * HashMul1;
        return Mix64(h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatch<TCase>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        if ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0))
        {
            patternId = -1;
            return false;
        }

        TCase policy = default;
        ulong hash = HashBytes<TCase>(input);
        byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
        int mask = _mask;
        int slot = (int)hash & mask;
        byte[] control = _control;
        Entry[] entries = _entries;

#if NET10_0_OR_GREATER
        Vector128<byte> needle = Vector128.Create(h2);
        Vector128<byte> empty = Vector128<byte>.Zero;
        ref byte ctrlRef = ref MemoryMarshal.GetArrayDataReference(control);
        ref Entry entryRef = ref MemoryMarshal.GetArrayDataReference(entries);
        while (true)
        {
            Vector128<byte> group = Vector128.LoadUnsafe(ref ctrlRef, (nuint)slot);
            uint matches = Vector128.Equals(group, needle).ExtractMostSignificantBits();
            while (matches != 0)
            {
                int bit = BitOperations.TrailingZeroCount(matches);
                int idx = (slot + bit) & mask;
                ref readonly Entry e = ref Unsafe.Add(ref entryRef, (nuint)idx);
                if (e.Length == len && (len == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, len))))
                {
                    patternId = e.PatternId;
                    return true;
                }
                matches &= matches - 1;
            }
            if (Vector128.Equals(group, empty).ExtractMostSignificantBits() != 0)
            {
                patternId = -1;
                return false;
            }
            slot = (slot + 16) & mask;
        }
#else
        while (true)
        {
            byte ctrl = control[slot];
            if (ctrl == EmptyCtrl)
            {
                patternId = -1;
                return false;
            }
            if (ctrl == h2)
            {
                ref readonly Entry e = ref entries[slot];
                if (e.Length == len && (len == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, len))))
                {
                    patternId = e.PatternId;
                    return true;
                }
            }
            slot = (slot + 1) & mask;
        }
#endif
    }

    internal void MatchAll<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        if ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0))
            return;

        TCase policy = default;
        ulong hash = HashBytes<TCase>(input);
        byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
        int mask = _mask;
        int slot = (int)hash & mask;
        byte[] control = _control;
        Entry[] entries = _entries;

#if NET10_0_OR_GREATER
        Vector128<byte> needle = Vector128.Create(h2);
        Vector128<byte> empty = Vector128<byte>.Zero;
        ref byte ctrlRef = ref MemoryMarshal.GetArrayDataReference(control);
        ref Entry entryRef = ref MemoryMarshal.GetArrayDataReference(entries);
        while (true)
        {
            Vector128<byte> group = Vector128.LoadUnsafe(ref ctrlRef, (nuint)slot);
            uint matches = Vector128.Equals(group, needle).ExtractMostSignificantBits();
            uint emptyMask = Vector128.Equals(group, empty).ExtractMostSignificantBits();
            if (emptyMask != 0)
            {
                // Only inspect matching slots BEFORE the first empty slot in this group.
                int firstEmpty = BitOperations.TrailingZeroCount(emptyMask);
                matches &= (1u << firstEmpty) - 1u;
            }
            while (matches != 0)
            {
                int bit = BitOperations.TrailingZeroCount(matches);
                int idx = (slot + bit) & mask;
                ref readonly Entry e = ref Unsafe.Add(ref entryRef, (nuint)idx);
                if (e.Length == len && (len == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, len))))
                    collector.Add(e.PatternId);
                matches &= matches - 1;
            }
            if (emptyMask != 0) return;
            slot = (slot + 16) & mask;
        }
#else
        while (true)
        {
            byte ctrl = control[slot];
            if (ctrl == EmptyCtrl) return;
            if (ctrl == h2)
            {
                ref readonly Entry e = ref entries[slot];
                if (e.Length == len && (len == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, len))))
                    collector.Add(e.PatternId);
            }
            slot = (slot + 1) & mask;
        }
#endif
    }
}

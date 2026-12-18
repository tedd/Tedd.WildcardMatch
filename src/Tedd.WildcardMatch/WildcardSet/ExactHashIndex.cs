using System;
using System.Runtime.CompilerServices;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

/// <summary>
/// Flat open-addressed hash table for exact literal patterns stored in SlabArena.
/// Uses 1-byte SwissTable-style control metadata (16-wide Vector128 probe on .NET 10+).
/// </summary>
internal sealed class ExactHashIndex
{
    private const byte EmptyCtrl = 0;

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

    private ExactHashIndex(byte[] control, Entry[] entries, int mask)
    {
        _control = control;
        _entries = entries;
        _mask = mask;
    }

    internal static ExactHashIndex Build(SlabArenaWriter arena, ReadOnlySpan<(uint SrcAddr, int Length, int PatternId)> items, bool asciiIgnoreCase, SlabArenaWriter staging)
    {
        int capacity = 16;
        int target = (int)(((long)items.Length * 4 + 2) / 3);
        if (target < 16) target = 16;
        while (capacity < target) capacity <<= 1;

        int mask = capacity - 1;
        // +16 mirrored tail bytes so Vector128.LoadUnsafe at any index in [0..mask] is always in-bounds.
        var control = new byte[capacity + 16];
        var entries = new Entry[capacity];

        for (int i = 0; i < items.Length; i++)
        {
            var (srcAddr, length, patternId) = items[i];
            ReadOnlySpan<byte> raw = length == 0 ? ReadOnlySpan<byte>.Empty : staging.GetStagingSpan(srcAddr, length);

            uint dstAddr;
            ulong hash;
            if (length == 0)
            {
                dstAddr = SlabArena.NullAddress;
                hash = HashBytes<OrdinalCasePolicy>(ReadOnlySpan<byte>.Empty);
            }
            else if (asciiIgnoreCase)
            {
                dstAddr = arena.Allocate(length, out Span<byte> dest);
                for (int b = 0; b < length; b++)
                {
                    byte c = raw[b];
                    dest[b] = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
                }
                hash = HashBytes<OrdinalCasePolicy>(dest);
            }
            else
            {
                dstAddr = arena.WriteBytes(raw);
                hash = HashBytes<OrdinalCasePolicy>(raw);
            }

            byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
            int slot = (int)hash & mask;
            while (control[slot] != EmptyCtrl)
                slot = (slot + 1) & mask;

            control[slot] = h2;
            if (slot < 16) control[capacity + slot] = h2;
            entries[slot] = new Entry(dstAddr, length, patternId);
        }

        return new ExactHashIndex(control, entries, mask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong HashBytes<TCase>(ReadOnlySpan<byte> data) where TCase : struct, ICasePolicy
    {
        TCase policy = default;
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < data.Length; i++)
        {
            hash ^= policy.Fold(data[i]);
            hash *= 1099511628211UL;
        }
        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        return hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatch<TCase>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
    {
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
        while (true)
        {
            Vector128<byte> group = Vector128.LoadUnsafe(ref ctrlRef, (nuint)slot);
            uint matches = Vector128.Equals(group, needle).ExtractMostSignificantBits();
            while (matches != 0)
            {
                int bit = BitOperations.TrailingZeroCount(matches);
                int idx = (slot + bit) & mask;
                ref readonly Entry e = ref entries[idx];
                if (e.Length == input.Length && (e.Length == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, e.Length))))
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
                if (e.Length == input.Length && (e.Length == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, e.Length))))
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
        TCase policy = default;
        ulong hash = HashBytes<TCase>(input);
        byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
        int mask = _mask;
        int slot = (int)hash & mask;
        byte[] control = _control;
        Entry[] entries = _entries;

        while (true)
        {
            byte ctrl = control[slot];
            if (ctrl == EmptyCtrl) return;
            if (ctrl == h2)
            {
                ref readonly Entry e = ref entries[slot];
                if (e.Length == input.Length && (e.Length == 0 || policy.SequenceEqual(input, arena.GetSpan(e.ArenaAddr, e.Length))))
                    collector.Add(e.PatternId);
            }
            slot = (slot + 1) & mask;
        }
    }
}

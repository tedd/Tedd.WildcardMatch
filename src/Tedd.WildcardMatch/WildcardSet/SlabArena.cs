using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Tedd;

/// <summary>
/// Immutable, GC-free chunked byte[] arena using 32-bit 4-byte-aligned addresses (up to 16 GiB).
/// Address 0 is reserved as null.
/// </summary>
internal sealed class SlabArena
{
    internal const uint NullAddress = 0;

    // Default slab size: 16 MiB (1 << 24 bytes = 1 << 22 aligned 4-byte words).
    internal const int DefaultSlabByteShift = 24;
    // Maximum dynamic slab size: 256 MiB (1 << 28 bytes = 1 << 26 aligned 4-byte words; up to 64 slabs = 16 GiB).
    internal const int MaxSlabByteShift = 28;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ChooseSlabByteShift(long estimatedBytes)
    {
        if (estimatedBytes <= (1L << DefaultSlabByteShift))
            return DefaultSlabByteShift;
        int shift = DefaultSlabByteShift + 1;
        while (shift < MaxSlabByteShift && estimatedBytes > (1L << shift))
            shift++;
        return shift;
    }

    private readonly byte[][] _slabs;
    internal readonly byte[]? SingleSlab;
    private readonly int _wordShift;
    private readonly uint _wordMask;

    internal SlabArena(byte[][] slabs, int slabByteShift)
    {
        _slabs = slabs;
        SingleSlab = slabs.Length == 1 ? slabs[0] : null;
        _wordShift = slabByteShift - 2;
        _wordMask = (1u << _wordShift) - 1u;
    }

    internal int SlabCount => _slabs.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetSpan(uint address, int length)
    {
        byte[]? single = SingleSlab;
        if (single != null)
            return new ReadOnlySpan<byte>(single, (int)(address << 2), length);
        int slabIndex = (int)(address >> _wordShift);
        int byteOffset = (int)((address & _wordMask) << 2);
        return new ReadOnlySpan<byte>(_slabs[slabIndex], byteOffset, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetTailSpan(uint address)
    {
        byte[]? single = SingleSlab;
        if (single != null)
        {
            int offset = (int)(address << 2);
            return new ReadOnlySpan<byte>(single, offset, single.Length - offset);
        }
        int slabIndex = (int)(address >> _wordShift);
        int byteOffset = (int)((address & _wordMask) << 2);
        byte[] slab = _slabs[slabIndex];
        return new ReadOnlySpan<byte>(slab, byteOffset, slab.Length - byteOffset);
    }
}

/// <summary>
/// Append-only builder that packs variable-width records into 4-byte-aligned power-of-2 slabs
/// and trims the final slab on Build().
/// </summary>
internal sealed class SlabArenaWriter
{
    private readonly List<byte[]> _slabs = new List<byte[]>();
    private readonly int _slabByteShift;
    private readonly int _slabSize;
    private readonly int _wordShift;
    private byte[] _current;
    private int _offset;

    internal int SlabSize => _slabSize;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] AllocateSlabBytes(int length)
    {
#if NET10_0_OR_GREATER
        return GC.AllocateUninitializedArray<byte>(length);
#else
        return new byte[length];
#endif
    }

    internal SlabArenaWriter(int slabByteShift = SlabArena.DefaultSlabByteShift, int initialCapacity = 4096)
    {
        _slabByteShift = slabByteShift;
        _slabSize = 1 << slabByteShift;
        _wordShift = slabByteShift - 2;

        int firstSize = initialCapacity < 64 ? 64 : initialCapacity;
        if (firstSize > _slabSize) firstSize = _slabSize;
        _current = AllocateSlabBytes(firstSize);
        _slabs.Add(_current);
        // Reserve address 0 as NullAddress (first 4 bytes of slab 0).
        _current[0] = 0; _current[1] = 0; _current[2] = 0; _current[3] = 0;
        _offset = 4;
    }

    internal uint Allocate(int byteCount, out Span<byte> span)
    {
        int aligned = (byteCount + 3) & ~3;
        if (aligned == 0) aligned = 4;

        if (_offset + aligned > _current.Length)
        {
            EnsureSpace(aligned);
        }

        int slabIndex = _slabs.Count - 1;
        int byteOffset = _offset;
        _offset += aligned;
        span = new Span<byte>(_current, byteOffset, byteCount);
        return ((uint)slabIndex << _wordShift) | ((uint)byteOffset >> 2);
    }

    /// <summary>
    /// Reserves a single contiguous 4-byte-aligned block within one slab for lock-free parallel serialization.
    /// Caller must ensure <paramref name="alignedBytes"/> is a positive multiple of 4 and &lt;= <see cref="SlabSize"/>.
    /// </summary>
    internal bool TryReserveContiguous(int alignedBytes, out uint baseAddr, out byte[] slab, out int byteOffset)
    {
        if (alignedBytes <= 0 || alignedBytes > _slabSize)
        {
            baseAddr = 0;
            slab = Array.Empty<byte>();
            byteOffset = 0;
            return false;
        }

        if (_offset + alignedBytes > _current.Length)
        {
            EnsureSpace(alignedBytes);
        }

        int slabIndex = _slabs.Count - 1;
        byteOffset = _offset;
        _offset += alignedBytes;
        slab = _current;
        baseAddr = ((uint)slabIndex << _wordShift) | ((uint)byteOffset >> 2);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnsureSpace(int aligned)
    {
        if (_slabs.Count == 1 && _current.Length < _slabSize)
        {
            // Grow single first slab geometrically up to _slabSize so small sets stay in 1 slab.
            int nextSize = _current.Length;
            while (nextSize < _offset + aligned && nextSize < _slabSize)
                nextSize = Math.Min(nextSize * 2, _slabSize);

            if (nextSize >= _offset + aligned)
            {
                var grown = AllocateSlabBytes(nextSize);
                Buffer.BlockCopy(_current, 0, grown, 0, _offset);
                _current = grown;
                _slabs[0] = grown;
            }
            else
            {
                var full = AllocateSlabBytes(_slabSize);
                Buffer.BlockCopy(_current, 0, full, 0, _offset);
                _slabs[0] = full;
                StartNewSlab(aligned);
            }
        }
        else
        {
            StartNewSlab(aligned);
        }
    }

    internal uint WriteBytes(ReadOnlySpan<byte> data)
    {
        uint addr = Allocate(data.Length, out Span<byte> dest);
        data.CopyTo(dest);
        return addr;
    }

    private void StartNewSlab(int requiredBytes)
    {
        if (requiredBytes > _slabSize)
            throw new ArgumentOutOfRangeException(nameof(requiredBytes), "Single record exceeds maximum slab size.");
        _current = AllocateSlabBytes(_slabSize);
        _slabs.Add(_current);
        _offset = 0;
    }

    internal SlabArena Build()
    {
        int lastIdx = _slabs.Count - 1;
        // Skip trim-copy when unused tail is <= 25% of slab (saves a full LOH allocation + copy on pre-sized arenas).
        if (_offset < _current.Length && (_current.Length - _offset) > (_current.Length >> 2))
        {
            var trimmed = AllocateSlabBytes(_offset);
            Buffer.BlockCopy(_current, 0, trimmed, 0, _offset);
            _slabs[lastIdx] = trimmed;
            _current = trimmed;
        }
        return new SlabArena(_slabs.ToArray(), _slabByteShift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetStagingSpan(uint address, int length)
    {
        int slabIndex = (int)(address >> _wordShift);
        int byteOffset = (int)((address & ((1u << _wordShift) - 1u)) << 2);
        return new ReadOnlySpan<byte>(_slabs[slabIndex], byteOffset, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetStagingSpan(uint address, int offset, int length)
    {
        int slabIndex = (int)(address >> _wordShift);
        int byteOffset = (int)((address & ((1u << _wordShift) - 1u)) << 2) + offset;
        return new ReadOnlySpan<byte>(_slabs[slabIndex], byteOffset, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> GetWritableSpan(uint address, int length)
    {
        int slabIndex = (int)(address >> _wordShift);
        int byteOffset = (int)((address & ((1u << _wordShift) - 1u)) << 2);
        return new Span<byte>(_slabs[slabIndex], byteOffset, length);
    }
}

/// <summary>
/// Zero-overhead view over either a SlabArenaWriter or a pinned flat byte buffer
/// so index builders (including parallel workers) read source slices without intermediate staging copies.
/// </summary>
internal readonly unsafe struct PatternSource
{
    private readonly SlabArenaWriter? _staging;
    private readonly byte* _flatPtr;
    private readonly int _flatLen;

    internal PatternSource(SlabArenaWriter staging)
    {
        _staging = staging;
        _flatPtr = null;
        _flatLen = 0;
    }

    internal PatternSource(byte* flatPtr, int flatLen)
    {
        _staging = null;
        _flatPtr = flatPtr;
        _flatLen = flatLen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> GetSpan(uint addrOrOffset, int byteOffset, int length)
    {
        if (length == 0) return ReadOnlySpan<byte>.Empty;
        return _staging != null
            ? _staging.GetStagingSpan(addrOrOffset, byteOffset, length)
            : new ReadOnlySpan<byte>(_flatPtr + (int)addrOrOffset + byteOffset, length);
    }
}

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
/// Cache-line-colocated open-addressed hash table for exact literal patterns stored in SlabArena.
/// Each 64-byte bucket holds 7 1-byte SWAR tags + 1 overflow byte + 7 packed 8-byte entries
/// (ArenaAddr32 | Len16 | H3_16), so tags and entry metadata share a single cache line while
/// PatternId sits inline immediately before the pattern bytes in SlabArena (2 cache lines on hit,
/// 1 cache line on miss, ~1/8M false-positive rate before touching SlabArena).
/// </summary>
internal sealed class ExactHashIndex
{
    private const ulong HashMul1 = 0x9E3779B185EBCA87UL;
    private const ulong HashMul2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong HashMul3 = 0x165667B19E3779F9UL;
    private const ulong OverflowFlag = 0x0100000000000000UL;
    private const int SlotsPerBucket = 7;
    private const int LongLengthSentinel = 65535;

    private readonly byte[] _bucketsRaw;
    private readonly int _bucketBaseOffset;
    private readonly int _bucketMask;
    private readonly ulong[]? _bloom;
    private readonly int _bloomMask;
    private readonly int _minLength;
    private readonly int _maxLength;
    private readonly ulong _lengthMask;
    private readonly bool _usePartialHash;
    private readonly bool _allAscii;

    private ExactHashIndex(byte[] bucketsRaw, int bucketBaseOffset, int bucketMask, ulong[]? bloom, int bloomMask, int minLength, int maxLength, ulong lengthMask, bool usePartialHash, bool allAscii)
    {
        _bucketsRaw = bucketsRaw;
        _bucketBaseOffset = bucketBaseOffset;
        _bucketMask = bucketMask;
        _bloom = bloom;
        _bloomMask = bloomMask;
        _minLength = minLength;
        _maxLength = maxLength;
        _lengthMask = lengthMask;
        _usePartialHash = usePartialHash;
        _allAscii = allAscii;
    }

    internal static unsafe ExactHashIndex Build(SlabArenaWriter arena, ReadOnlySpan<(uint SrcAddr, int Length, int PatternId)> items, bool asciiIgnoreCase, PatternSource source)
    {
        int n = items.Length;
        int bucketCount = 2;
        if (n > 0)
        {
            // Target <= ~65% load across 7-slot buckets (for 100k items: 32768 buckets = 2.0 MiB, 43.6% load).
            long targetBuckets = ((long)n * 100 + (65 * SlotsPerBucket - 1)) / (65 * SlotsPerBucket);
            while (bucketCount < targetBuckets) bucketCount <<= 1;
        }

        int bucketMask = bucketCount - 1;
        int totalBucketBytes = bucketCount << 6;
        byte[] bucketsRaw;
        int bucketBaseOffset = 0;

#if NET10_0_OR_GREATER
        if (totalBucketBytes >= 131072)
        {
            // Large tables (>=128 KiB, already LOH-sized) go on POH so every 64-byte bucket stays 64-byte aligned.
            bucketsRaw = GC.AllocateArray<byte>(totalBucketBytes + 64, pinned: true);
            nuint rawAddr = (nuint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(bucketsRaw));
            bucketBaseOffset = (int)((64u - (rawAddr & 63u)) & 63u);
        }
        else
        {
            bucketsRaw = new byte[totalBucketBytes];
        }
#else
        bucketsRaw = new byte[totalBucketBytes];
#endif

        if (n == 0)
            return new ExactHashIndex(bucketsRaw, bucketBaseOffset, bucketMask, null, 0, 0, 0, 0, true, true);

        ulong[]? bloom = null;
        int bloomMask = 0;
        if (n >= 16384)
        {
            // ~10 bits/key -> 16384 ulongs (128 KiB, L2-resident) for 100k keys (~3% FPR with 2 bits/word).
            int bloomWords = 2048;
            long targetWords = ((long)n * 10 + 63) >> 6;
            while (bloomWords < targetWords && bloomWords < (1 << 20)) bloomWords <<= 1;
            bloom = new ulong[bloomWords];
            bloomMask = bloomWords - 1;
        }

        bool usePartialHash = ShouldUsePartialHash(items, asciiIgnoreCase, source);
        bool allAscii = true;

        int minLen = int.MaxValue;
        int maxLen = 0;
        ulong lenMask = 0;

        if (n >= 4096 && Environment.ProcessorCount > 1)
        {
            int numChunks = Math.Min(Environment.ProcessorCount, Math.Max(2, (n + 1023) >> 10));
            int chunkSize = (n + numChunks - 1) / numChunks;
            int actualChunks = (n + chunkSize - 1) / chunkSize;
            var chunkArenaBytes = new int[actualChunks + 1];
            var chunkMinLen = new int[actualChunks];
            var chunkMaxLen = new int[actualChunks];
            var chunkLenMask = new ulong[actualChunks];
            var chunkAllAscii = new bool[actualChunks];

            ulong[] hashes = ArrayPool<ulong>.Shared.Rent(n);
            uint[] dstAddrs = ArrayPool<uint>.Shared.Rent(n);

            try
            {
                fixed ((uint SrcAddr, int Length, int PatternId)* itemsPtr = &MemoryMarshal.GetReference(items))
                {
                    nint itemsAddr = (nint)itemsPtr;
                    for (int c = 0; c < actualChunks; c++)
                    {
                        int s = c * chunkSize;
                        int e = Math.Min(n, s + chunkSize);
                        int sum = 0;
                        for (int i = s; i < e; i++)
                        {
                            int len = itemsPtr[i].Length;
                            int headerBytes = len < LongLengthSentinel ? 4 : 8;
                            sum += (headerBytes + len + 3) & ~3;
                        }
                        chunkArenaBytes[c + 1] = chunkArenaBytes[c] + sum;
                    }

                    int totalArenaBytes = chunkArenaBytes[actualChunks];
                    uint baseAddr = 0;
                    byte[] slab = Array.Empty<byte>();
                    int slabBase = 0;
                    bool contiguous = totalArenaBytes == 0 || arena.TryReserveContiguous(totalArenaBytes, out baseAddr, out slab, out slabBase);

                    if (!contiguous)
                    {
                        for (int i = 0; i < n; i++)
                        {
                            var (srcAddr, length, patternId) = itemsPtr[i];
                            hashes[i] = WriteRecordAndHash(arena, source, srcAddr, length, patternId, asciiIgnoreCase, usePartialHash, out dstAddrs[i], ref allAscii);
                            if (length < minLen) minLen = length;
                            if (length > maxLen) maxLen = length;
                            if (length < 64) lenMask |= 1UL << length;
                        }
                    }
                    else
                    {
                        ulong emptyHash = HashOrdinalBytes(ReadOnlySpan<byte>.Empty, usePartialHash);
                        Parallel.For(0, actualChunks, c =>
                        {
                            int s = c * chunkSize;
                            int e = Math.Min(n, s + chunkSize);
                            var pItems = ((uint SrcAddr, int Length, int PatternId)*)itemsAddr;
                            int localOff = chunkArenaBytes[c];
                            int cMin = int.MaxValue;
                            int cMax = 0;
                            ulong cMask = 0;
                            bool cAscii = true;

                            for (int i = s; i < e; i++)
                            {
                                var (srcAddr, length, patternId) = pItems[i];
                                if (length < cMin) cMin = length;
                                if (length > cMax) cMax = length;
                                if (length < 64) cMask |= 1UL << length;

                                int headerBytes = length < LongLengthSentinel ? 4 : 8;
                                Span<byte> rec = slab.AsSpan(slabBase + localOff, headerBytes + length);
                                BinaryPrimitives.WriteInt32LittleEndian(rec, patternId);
                                if (headerBytes == 8)
                                    BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), length);

                                if (length == 0)
                                {
                                    hashes[i] = emptyHash;
                                }
                                else
                                {
                                    ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, 0, length);
                                    Span<byte> dest = rec.Slice(headerBytes, length);
                                    if (asciiIgnoreCase)
                                    {
                                        GeneralPatternIndex.FoldAsciiToBuffer(raw, dest);
                                        hashes[i] = HashOrdinalBytes(dest, usePartialHash);
                                    }
                                    else
                                    {
                                        raw.CopyTo(dest);
                                        hashes[i] = HashOrdinalBytes(raw, usePartialHash);
                                    }
#if NET10_0_OR_GREATER
                                    if (cAscii && !Ascii.IsValid(dest)) cAscii = false;
#else
                                    cAscii = false;
#endif
                                }

                                dstAddrs[i] = baseAddr + ((uint)localOff >> 2);
                                localOff += (headerBytes + length + 3) & ~3;
                            }

                            chunkMinLen[c] = cMin;
                            chunkMaxLen[c] = cMax;
                            chunkLenMask[c] = cMask;
                            chunkAllAscii[c] = cAscii;
                        });

                        for (int c = 0; c < actualChunks; c++)
                        {
                            if (chunkMinLen[c] < minLen) minLen = chunkMinLen[c];
                            if (chunkMaxLen[c] > maxLen) maxLen = chunkMaxLen[c];
                            lenMask |= chunkLenMask[c];
                            allAscii &= chunkAllAscii[c];
                        }
                    }

                    fixed (byte* rawPtr = bucketsRaw)
                    {
                        byte* basePtr = rawPtr + bucketBaseOffset;
                        for (int i = 0; i < n; i++)
                        {
                            ulong h = hashes[i];
                            InsertIntoBuckets(basePtr, bucketMask, h, dstAddrs[i], itemsPtr[i].Length);
                            if (bloom != null)
                            {
                                int w = (int)(h >> 20) & bloomMask;
                                bloom[w] |= (1UL << ((int)(h >> 34) & 63)) | (1UL << ((int)(h >> 40) & 63));
                            }
                        }
                    }
                }

                return new ExactHashIndex(bucketsRaw, bucketBaseOffset, bucketMask, bloom, bloomMask, minLen, maxLen, lenMask, usePartialHash, allAscii);
            }
            finally
            {
                ArrayPool<ulong>.Shared.Return(hashes);
                ArrayPool<uint>.Shared.Return(dstAddrs);
            }
        }

        fixed (byte* rawPtr = bucketsRaw)
        {
            byte* basePtr = rawPtr + bucketBaseOffset;
            for (int i = 0; i < n; i++)
            {
                var (srcAddr, length, patternId) = items[i];
                if (length < minLen) minLen = length;
                if (length > maxLen) maxLen = length;
                if (length < 64) lenMask |= 1UL << length;

                ulong hash = WriteRecordAndHash(arena, source, srcAddr, length, patternId, asciiIgnoreCase, usePartialHash, out uint dstAddr, ref allAscii);
                InsertIntoBuckets(basePtr, bucketMask, hash, dstAddr, length);
                if (bloom != null)
                {
                    int w = (int)(hash >> 20) & bloomMask;
                    bloom[w] |= (1UL << ((int)(hash >> 34) & 63)) | (1UL << ((int)(hash >> 40) & 63));
                }
            }
        }

        return new ExactHashIndex(bucketsRaw, bucketBaseOffset, bucketMask, bloom, bloomMask, minLen, maxLen, lenMask, usePartialHash, allAscii);
    }

    private static bool ShouldUsePartialHash(ReadOnlySpan<(uint SrcAddr, int Length, int PatternId)> items, bool asciiIgnoreCase, PatternSource source)
    {
        int n = items.Length;
        int stride = n > 512 ? (n / 512) | 1 : 1;
        int longSampled = 0;
        HashSet<ulong>? seen = null;
        for (int i = 0; i < n && longSampled < 512; i += stride)
        {
            var (srcAddr, length, _) = items[i];
            if (length <= 16) continue;
            longSampled++;
            seen ??= new HashSet<ulong>(512);
            ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, 0, length);
            ulong h = asciiIgnoreCase
                ? HashAsciiIgnoreCaseBytes(raw, usePartialHash: true)
                : HashOrdinalBytes(raw, usePartialHash: true);
            seen.Add(h);
        }
        return longSampled < 16 || (seen != null && seen.Count * 100 >= longSampled * 95);
    }

    private static ulong WriteRecordAndHash(SlabArenaWriter arena, PatternSource source, uint srcAddr, int length, int patternId, bool asciiIgnoreCase, bool usePartialHash, out uint dstAddr, ref bool allAscii)
    {
        int headerBytes = length < LongLengthSentinel ? 4 : 8;
        dstAddr = arena.Allocate(headerBytes + length, out Span<byte> rec);
        BinaryPrimitives.WriteInt32LittleEndian(rec, patternId);
        if (headerBytes == 8)
            BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(4), length);

        if (length == 0)
            return HashOrdinalBytes(ReadOnlySpan<byte>.Empty, usePartialHash);

        ReadOnlySpan<byte> raw = source.GetSpan(srcAddr, 0, length);
        Span<byte> dest = rec.Slice(headerBytes, length);
        ulong h;
        if (asciiIgnoreCase)
        {
            GeneralPatternIndex.FoldAsciiToBuffer(raw, dest);
            h = HashOrdinalBytes(dest, usePartialHash);
        }
        else
        {
            raw.CopyTo(dest);
            h = HashOrdinalBytes(raw, usePartialHash);
        }
#if NET10_0_OR_GREATER
        if (allAscii && !Ascii.IsValid(dest)) allAscii = false;
#else
        allAscii = false;
#endif
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void InsertIntoBuckets(byte* basePtr, int bucketMask, ulong hash, uint dstAddr, int length)
    {
        byte h2 = (byte)(0x80u | ((uint)(hash >> 57) & 0x7Fu));
        uint storedLen = (uint)(length < LongLengthSentinel ? length : LongLengthSentinel);
        ulong h3 = (hash >> 41) & 0xFFFFUL;
        ulong packed = dstAddr | ((ulong)storedLen << 32) | (h3 << 48);

        int bIdx = (int)hash & bucketMask;
        while (true)
        {
            byte* b = basePtr + ((nint)bIdx << 6);
            for (int s = 0; s < SlotsPerBucket; s++)
            {
                if (b[s] == 0)
                {
                    b[s] = h2;
                    ((ulong*)b)[s + 1] = packed;
                    return;
                }
            }
            b[7] = 1; // Mark overflow to next bucket
            bIdx = (bIdx + 1) & bucketMask;
        }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool MatchesLength(int len) =>
        (uint)(len - _minLength) <= (uint)(_maxLength - _minLength) && (len >= 64 || (_lengthMask & (1UL << len)) != 0);

    internal int MaxLength => _maxLength;

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int VerifyMatch<TCase>(SlabArena arena, byte[]? singleSlab, uint addr, ReadOnlySpan<byte> input)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
#if NET10_0_OR_GREATER
        if (singleSlab != null && len < LongLengthSentinel)
        {
            TCase policy = default;
            ref byte rec = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(singleSlab), (nuint)addr << 2);
            if (len == 0 || policy.SequenceEqual(input, MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref rec, 4), len)))
                return Unsafe.ReadUnaligned<int>(ref rec);
            return -1;
        }
#endif
        return VerifyMatchSlow<TCase>(arena, singleSlab, addr, input, len);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VerifyMatchSlow<TCase>(SlabArena arena, byte[]? singleSlab, uint addr, ReadOnlySpan<byte> input, int len)
        where TCase : struct, ICasePolicy
    {
        TCase policy = default;
        if (len < LongLengthSentinel)
        {
            ReadOnlySpan<byte> rec = singleSlab != null
                ? new ReadOnlySpan<byte>(singleSlab, (int)(addr << 2), 4 + len)
                : arena.GetSpan(addr, 4 + len);
            if (len == 0 || policy.SequenceEqual(input, rec.Slice(4)))
                return BinaryPrimitives.ReadInt32LittleEndian(rec);
            return -1;
        }

        ReadOnlySpan<byte> hdr = arena.GetSpan(addr, 8);
        int fullLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(4));
        if (fullLen == len)
        {
            ReadOnlySpan<byte> fullRec = arena.GetSpan(addr, 8 + len);
            if (policy.SequenceEqual(input, fullRec.Slice(8)))
                return BinaryPrimitives.ReadInt32LittleEndian(fullRec);
        }
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatchOrdinalWithHash(SlabArena arena, ReadOnlySpan<byte> input, ulong hash, out int patternId)
    {
        patternId = MatchWithHash<OrdinalCasePolicy>(arena, input, hash);
        return patternId >= 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatchWithHash<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ulong hash, out int patternId)
        where TCase : struct, ICasePolicy
    {
        patternId = MatchWithHash<TCase>(arena, input, hash);
        return patternId >= 0;
    }

    /// <summary>
    /// Probes the first Bucket64 for a single metadata match (used by 2-stage batch prefetching).
    /// Returns: 1 = unique candidate found in <paramref name="arenaAddr"/>; 0 = definite miss; -1 = overflow/multi-match (use full MatchWithHash).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int ProbeFirstBucket(ulong hash, int len, out uint arenaAddr)
    {
#if NET10_0_OR_GREATER
        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel) | ((uint)((hash >> 41) & 0xFFFFUL) << 16);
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
            if ((uint)(packed >> 32) == expectedMeta)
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
#endif
        arenaAddr = 0;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MayContainBloom(ulong hash)
    {
        ulong[]? bloom = _bloom;
        if (bloom == null) return true;
        ulong mask = (1UL << ((int)(hash >> 34) & 63)) | (1UL << ((int)(hash >> 40) & 63));
#if NET10_0_OR_GREATER
        ulong word = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bloom), (nuint)((int)(hash >> 20) & _bloomMask));
#else
        ulong word = bloom[(int)(hash >> 20) & _bloomMask];
#endif
        return (word & mask) == mask;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int MatchWithHash<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ulong hash)
        where TCase : struct, ICasePolicy
    {
        if (!MayContainBloom(hash))
            return -1;

        int len = input.Length;
        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel) | ((uint)((hash >> 41) & 0xFFFFUL) << 16);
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
                if ((uint)(packed >> 32) == expectedMeta)
                {
                    int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input);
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
                    if ((uint)(packed >> 32) == expectedMeta)
                    {
                        int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input);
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

    internal int Match<TCase>(SlabArena arena, ReadOnlySpan<byte> input)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        if ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0))
            return -1;

        ulong hash = HashBytes<TCase>(input);
        return MatchWithHash<TCase>(arena, input, hash);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryMatch<TCase>(SlabArena arena, ReadOnlySpan<byte> input, out int patternId)
        where TCase : struct, ICasePolicy
    {
        patternId = Match<TCase>(arena, input);
        return patternId >= 0;
    }

#if NET10_0_OR_GREATER
    /// <summary>
    /// Zero-stackalloc UTF-16 ASCII case-insensitive exact lookup.
    /// Returns: >= 0 = matched patternId; -1 = definite miss; -2 = non-ASCII encountered in a non-ASCII set (fall back to UTF-8).
    /// </summary>
    internal int MatchUtf16AsciiIgnoreCase(SlabArena arena, ReadOnlySpan<char> input)
    {
        int len = input.Length;
        if (_allAscii)
        {
            if ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0))
                return -1;
        }
        else if (len > _maxLength)
        {
            return -1;
        }

        if (!TryHashUtf16AsciiIgnoreCase(input, _usePartialHash, out ulong hash))
            return _allAscii ? -1 : -2;

        if (!MayContainBloom(hash))
            return -1;

        if (!_allAscii && ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0)))
            return -1;

        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel) | ((uint)((hash >> 41) & 0xFFFFUL) << 16);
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
                if ((uint)(packed >> 32) == expectedMeta)
                {
                    int pid = VerifyMatchUtf16AsciiIgnoreCase(arena, singleSlab, (uint)packed, input);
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
    private static int VerifyMatchUtf16AsciiIgnoreCase(SlabArena arena, byte[]? singleSlab, uint addr, ReadOnlySpan<char> input)
    {
        int len = input.Length;
        if (singleSlab != null && len < LongLengthSentinel)
        {
            ref byte rec = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(singleSlab), (nuint)addr << 2);
            if (len == 0 || EqualsUtf16AsciiLowercase(input, ref Unsafe.Add(ref rec, 4), len))
                return Unsafe.ReadUnaligned<int>(ref rec);
            return -1;
        }
        return VerifyMatchUtf16Slow(arena, addr, input, len);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int VerifyMatchUtf16Slow(SlabArena arena, uint addr, ReadOnlySpan<char> input, int len)
    {
        int headerBytes = len < LongLengthSentinel ? 4 : 8;
        ReadOnlySpan<byte> rec = arena.GetSpan(addr, headerBytes + len);
        if (headerBytes == 8 && BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(4)) != len)
            return -1;
        if (len == 0 || EqualsUtf16AsciiLowercase(input, ref Unsafe.Add(ref MemoryMarshal.GetReference(rec), (nuint)headerBytes), len))
            return BinaryPrimitives.ReadInt32LittleEndian(rec);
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

#if NET10_0_OR_GREATER
    internal bool MatchAll<TCase, TVisitor>(SlabArena arena, scoped ReadOnlySpan<byte> input, ref TVisitor visitor)
        where TCase : struct, ICasePolicy
        where TVisitor : struct, IWildcardMatchVisitor, allows ref struct
    {
        int len = input.Length;
        if ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0))
            return true;

        ulong hash = HashBytes<TCase>(input);
        if (!MayContainBloom(hash))
            return true;

        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        ulong h2Broadcast = h2 * 0x0101010101010101UL;
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel) | ((uint)((hash >> 41) & 0xFFFFUL) << 16);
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
                if ((uint)(packed >> 32) == expectedMeta)
                {
                    int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input);
                    if (pid >= 0 && !visitor.Visit(pid))
                        return false;
                }
                matchBits &= matchBits - 1;
            }
            if (tags < OverflowFlag)
                return true;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
    }

    internal void MatchAll<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy =>
        MatchAll<TCase, SpanMatchCollector>(arena, input, ref collector);
#else
    internal void MatchAll<TCase>(SlabArena arena, ReadOnlySpan<byte> input, ref SpanMatchCollector collector)
        where TCase : struct, ICasePolicy
    {
        int len = input.Length;
        if ((uint)(len - _minLength) > (uint)(_maxLength - _minLength) || (len < 64 && (_lengthMask & (1UL << len)) == 0))
            return;

        ulong hash = HashBytes<TCase>(input);
        if (!MayContainBloom(hash))
            return;

        ulong h2 = 0x80UL | ((hash >> 57) & 0x7FUL);
        uint expectedMeta = (uint)(len < LongLengthSentinel ? len : LongLengthSentinel) | ((uint)((hash >> 41) & 0xFFFFUL) << 16);
        int bucketMask = _bucketMask;
        int bucketIdx = (int)hash & bucketMask;
        byte[]? singleSlab = arena.SingleSlab;

        byte[] raw = _bucketsRaw;
        int baseOff = _bucketBaseOffset;
        byte h2Byte = (byte)h2;
        while (true)
        {
            int bOff = baseOff + (bucketIdx << 6);
            for (int s = 0; s < SlotsPerBucket; s++)
            {
                byte t = raw[bOff + s];
                if (t == 0) return;
                if (t == h2Byte)
                {
                    ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(bOff + ((s + 1) << 3), 8));
                    if ((uint)(packed >> 32) == expectedMeta)
                    {
                        int pid = VerifyMatch<TCase>(arena, singleSlab, (uint)packed, input);
                        if (pid >= 0) collector.Add(pid);
                    }
                }
            }
            if (raw[bOff + 7] == 0) return;
            bucketIdx = (bucketIdx + 1) & bucketMask;
        }
    }
#endif
}

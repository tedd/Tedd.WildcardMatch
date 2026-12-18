using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text;
#endif

namespace Tedd;

internal sealed class FixedBytePattern
{
    private readonly byte[] _pattern;
    private readonly bool _singleline, _ignoreCaseAscii;
#if NET10_0_OR_GREATER
    private const ulong Lf8 = 0x0A0A_0A0A_0A0A_0A0AUL;
    private const ulong Low7_8 = 0x7F7F_7F7F_7F7F_7F7FUL;
    private const ulong High8 = 0x8080_8080_8080_8080UL;
    private const uint Lf4 = 0x0A0A_0A0AU;
    private const uint Low7_4 = 0x7F7F_7F7FU;
    private const uint High4 = 0x8080_8080U;

    private readonly Vector128<byte> _p0, _p1, _m0, _m1, _q0, _q1;
    private readonly ulong _swarPat0, _swarPat1, _swarMask0, _swarMask1, _swarQHigh0, _swarQHigh1;
    private readonly Block[]? _blocks;

    private readonly struct Block
    {
        internal readonly Vector256<byte> Pattern, Mask, QuestionMask;
        internal Block(Vector256<byte> pattern, Vector256<byte> mask, Vector256<byte> questionMask)
        {
            Pattern = pattern;
            Mask = mask;
            QuestionMask = questionMask;
        }
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte GetLaneMask(byte c, bool ignoreCaseAscii) =>
        c == (byte)'?' ? (byte)0 : (ignoreCaseAscii && (uint)((c | 0x20) - (byte)'a') <= 25u) ? (byte)0xDF : (byte)0xFF;

    internal FixedBytePattern(byte[] pattern, bool singleline, bool ignoreCaseAscii)
    {
        _pattern = pattern;
        _singleline = singleline;
        _ignoreCaseAscii = ignoreCaseAscii;
#if NET10_0_OR_GREATER
        int length = pattern.Length;
        if (Vector256.IsHardwareAccelerated && length > 32 && length <= 8192)
        {
            int count = (length + 31) / 32;
            _blocks = new Block[count];
            Span<byte> mask = stackalloc byte[32];
            Span<byte> qmask = stackalloc byte[32];
            ref byte p = ref MemoryMarshal.GetArrayDataReference(pattern);
            for (int block = 0; block < count; block++)
            {
                int offset = Math.Min(block * 32, length - 32);
                for (int lane = 0; lane < 32; lane++)
                {
                    byte c = pattern[offset + lane];
                    mask[lane] = GetLaneMask(c, ignoreCaseAscii);
                    qmask[lane] = c == (byte)'?' ? (byte)0xFF : (byte)0;
                }
                _blocks[block] = new Block(
                    Vector256.LoadUnsafe(ref p, (nuint)offset),
                    Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(mask)),
                    Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(qmask)));
            }
        }
        else if (Vector128.IsHardwareAccelerated && length >= 16 && length <= 32)
        {
            Span<byte> mask = stackalloc byte[length];
            Span<byte> qmask = stackalloc byte[length];
            for (int i = 0; i < length; i++)
            {
                byte c = pattern[i];
                mask[i] = GetLaneMask(c, ignoreCaseAscii);
                qmask[i] = c == (byte)'?' ? (byte)0xFF : (byte)0;
            }
            ref byte p = ref MemoryMarshal.GetArrayDataReference(pattern);
            nuint last = (nuint)(length - 16);
            _p0 = Vector128.LoadUnsafe(ref p);
            _p1 = Vector128.LoadUnsafe(ref p, last);
            _m0 = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask));
            _m1 = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask), last);
            _q0 = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(qmask));
            _q1 = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(qmask), last);
        }
        else if (BitConverter.IsLittleEndian && length >= 8 && length <= 15)
        {
            ref byte p = ref MemoryMarshal.GetArrayDataReference(pattern);
            _swarPat0 = Unsafe.ReadUnaligned<ulong>(ref p);
            _swarPat1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (nuint)(length - 8)));
            ulong m0 = 0, m1 = 0, q0 = 0, q1 = 0;
            for (int i = 0; i < 8; i++)
            {
                int shift = i * 8;
                byte c0 = pattern[i];
                if (c0 == (byte)'?') q0 |= 0x80UL << shift;
                else m0 |= (ulong)GetLaneMask(c0, ignoreCaseAscii) << shift;
                byte c1 = pattern[length - 8 + i];
                if (c1 == (byte)'?') q1 |= 0x80UL << shift;
                else m1 |= (ulong)GetLaneMask(c1, ignoreCaseAscii) << shift;
            }
            _swarMask0 = m0; _swarMask1 = m1; _swarQHigh0 = q0; _swarQHigh1 = q1;
        }
        else if (BitConverter.IsLittleEndian && length >= 4 && length <= 7)
        {
            ref byte p = ref MemoryMarshal.GetArrayDataReference(pattern);
            _swarPat0 = Unsafe.ReadUnaligned<uint>(ref p);
            _swarPat1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, (nuint)(length - 4)));
            uint m0 = 0, m1 = 0, q0 = 0, q1 = 0;
            for (int i = 0; i < 4; i++)
            {
                int shift = i * 8;
                byte c0 = pattern[i];
                if (c0 == (byte)'?') q0 |= 0x80U << shift;
                else m0 |= (uint)GetLaneMask(c0, ignoreCaseAscii) << shift;
                byte c1 = pattern[length - 4 + i];
                if (c1 == (byte)'?') q1 |= 0x80U << shift;
                else m1 |= (uint)GetLaneMask(c1, ignoreCaseAscii) << shift;
            }
            _swarMask0 = m0; _swarMask1 = m1; _swarQHigh0 = q0; _swarQHigh1 = q1;
        }
#endif
    }

    // Returns: 1 = match, 0 = definite mismatch (ASCII proven or ASCII mode), -1 = needs UTF-8 rune fallback.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int TryMatch(ReadOnlySpan<byte> input, bool utf8Mode)
    {
        int length = _pattern.Length;
        uint diff = (uint)(input.Length - length);
        if (diff != 0 && (diff != 1 || input[length] != (byte)'\n'))
        {
            if (!utf8Mode || input.Length < length) return 0;
            return ByteWildcardEngine.IsAscii(input) ? 0 : -1;
        }
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated && _blocks != null)
        {
            ref byte text = ref MemoryMarshal.GetReference(input);
            Block[] blocks = _blocks;
            ref Block bRef = ref MemoryMarshal.GetArrayDataReference(blocks);
            nuint nonAscii = 0;
            for (int i = 0; i < blocks.Length; i++)
            {
                int offset = Math.Min(i * 32, length - 32);
                Vector256<byte> a = Vector256.LoadUnsafe(ref text, (nuint)offset);
                if (utf8Mode) nonAscii |= a.ExtractMostSignificantBits();
                ref readonly Block plan = ref Unsafe.Add(ref bRef, (nuint)i);
                Vector256<byte> bad = (a ^ plan.Pattern) & plan.Mask;
                if (!_singleline) bad |= Vector256.Equals(a, Vector256.Create((byte)'\n')) & plan.QuestionMask;
                if (!Vector256.EqualsAll(bad, Vector256<byte>.Zero))
                    return (utf8Mode && (nonAscii != 0 || !Ascii.IsValid(input.Slice(offset)))) ? -1 : 0;
            }
            return (utf8Mode && nonAscii != 0) ? -1 : 1;
        }
        if (Vector128.IsHardwareAccelerated && length >= 16 && length <= 32)
        {
            ref byte text = ref MemoryMarshal.GetReference(input);
            Vector128<byte> a = Vector128.LoadUnsafe(ref text);
            Vector128<byte> b = Vector128.LoadUnsafe(ref text, (nuint)(length - 16));
            if (utf8Mode && (a | b).ExtractMostSignificantBits() != 0)
                return -1;
            Vector128<byte> bad = ((a ^ _p0) & _m0) | ((b ^ _p1) & _m1);
            if (!_singleline)
            {
                Vector128<byte> lf = Vector128.Create((byte)'\n');
                bad |= (Vector128.Equals(a, lf) & _q0) | (Vector128.Equals(b, lf) & _q1);
            }
            return Vector128.EqualsAll(bad, Vector128<byte>.Zero) ? 1 : 0;
        }
        if (BitConverter.IsLittleEndian && length >= 8 && length <= 15)
        {
            ref byte text = ref MemoryMarshal.GetReference(input);
            ulong a = Unsafe.ReadUnaligned<ulong>(ref text);
            ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref text, (nuint)(length - 8)));
            if (utf8Mode && ((a | b) & High8) != 0)
                return -1;
            ulong bad = ((a ^ _swarPat0) & _swarMask0) | ((b ^ _swarPat1) & _swarMask1);
            if (!_singleline)
            {
                ulong xa = a ^ Lf8, xb = b ^ Lf8;
                ulong lfA = ~(((xa & Low7_8) + Low7_8) | xa) & _swarQHigh0;
                ulong lfB = ~(((xb & Low7_8) + Low7_8) | xb) & _swarQHigh1;
                bad |= lfA | lfB;
            }
            return bad == 0 ? 1 : 0;
        }
        if (BitConverter.IsLittleEndian && length >= 4 && length <= 7)
        {
            ref byte text = ref MemoryMarshal.GetReference(input);
            uint a = Unsafe.ReadUnaligned<uint>(ref text);
            uint b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref text, (nuint)(length - 4)));
            if (utf8Mode && ((a | b) & High4) != 0)
                return -1;
            uint bad = ((a ^ (uint)_swarPat0) & (uint)_swarMask0) | ((b ^ (uint)_swarPat1) & (uint)_swarMask1);
            if (!_singleline)
            {
                uint xa = a ^ Lf4, xb = b ^ Lf4;
                uint lfA = ~(((xa & Low7_4) + Low7_4) | xa) & (uint)_swarQHigh0;
                uint lfB = ~(((xb & Low7_4) + Low7_4) | xb) & (uint)_swarQHigh1;
                bad |= lfA | lfB;
            }
            return bad == 0 ? 1 : 0;
        }
#endif
        if (utf8Mode && !ByteWildcardEngine.IsAscii(input.Slice(0, length)))
            return -1;
        for (int i = 0; i < length; i++)
        {
            byte token = _pattern[i];
            byte val = input[i];
            if (token == (byte)'?')
            {
                if (!_singleline && val == (byte)'\n') return 0;
            }
            else if (token != val && (!_ignoreCaseAscii || (uint)((token | 0x20) - (byte)'a') > 25u || (token | 0x20) != (val | 0x20)))
                return 0;
        }
        return 1;
    }
}

internal sealed class ShortBytePattern
{
    private readonly ulong[] _asciiMasks;
    private readonly ulong _stars, _questions, _accept;
    private readonly int _minimum;
    private readonly bool _singleline, _containsLf;
    private readonly ulong _packedValue, _packedMask;
    private readonly int _packedLength;
    private readonly byte _packedTail;

    private ShortBytePattern(ulong[] asciiMasks, ulong stars, ulong questions, ulong accept, int minimum, bool singleline, bool containsLf)
    {
        _asciiMasks = asciiMasks;
        _stars = stars;
        _questions = questions;
        _accept = accept;
        _minimum = minimum;
        _singleline = singleline;
        _containsLf = containsLf;
    }

    private ShortBytePattern(ulong packedValue, ulong packedMask, int packedLength, byte packedTail, bool singleline)
    {
        _asciiMasks = Array.Empty<ulong>();
        _packedValue = packedValue;
        _packedMask = packedMask;
        _packedLength = packedLength;
        _packedTail = packedTail;
        _singleline = singleline;
    }

    private static ShortBytePattern? CreatePacked(byte[] pattern, bool singleline)
    {
        if (!BitConverter.IsLittleEndian || pattern.Length < 5 || pattern[0] != (byte)'*'
            || pattern[pattern.Length - 1] != (byte)'*' || pattern.AsSpan().IndexOf((byte)'\n') >= 0)
            return null;
        int start = 0;
        while (start < pattern.Length && pattern[start] == (byte)'*') start++;
        int end = start;
        while (end < pattern.Length && pattern[end] != (byte)'*') end++;
        int length = end - start;
        if (length < 2 || length > 8) return null;
        int next = end;
        while (next < pattern.Length && pattern[next] == (byte)'*') next++;
        if (next >= pattern.Length || pattern[next] == (byte)'?') return null;
        byte tail = pattern[next++];
        if (next >= pattern.Length) return null;
        while (next < pattern.Length && pattern[next] == (byte)'*') next++;
        if (next != pattern.Length) return null;

        ulong value = 0, mask = 0;
        for (int i = 0; i < length; i++)
        {
            byte c = pattern[start + i];
            if (c >= 128) return null;
            if (c != (byte)'?')
            {
                value |= (ulong)c << (8 * i);
                mask |= 0xFFUL << (8 * i);
            }
        }
        if (tail >= 128) return null;
        return new ShortBytePattern(value, mask, length, tail, singleline);
    }

    internal static ShortBytePattern? Create(byte[] pattern, bool singleline, bool ignoreCaseAscii)
    {
        if (pattern.Length > 63) return null;
        if (!ignoreCaseAscii)
        {
            var packed = CreatePacked(pattern, singleline);
            if (packed != null) return packed;
        }
        var ascii = new ulong[128];
        int tokenIndex = 0, minimum = 0;
        ulong stars = 0, questions = 0;
        bool previousStar = false, containsLf = false;

        for (int i = 0; i < pattern.Length; i++)
        {
            byte token = pattern[i];
            if (token >= 128) return null;
            if (token == (byte)'\n') containsLf = true;
            if (token == (byte)'*' && previousStar) continue;
            previousStar = token == (byte)'*';
            ulong bit = 1UL << tokenIndex++;
            if (token == (byte)'*') stars |= bit;
            else if (token == (byte)'?') { questions |= bit; minimum++; }
            else
            {
                minimum++;
                ascii[token] |= bit;
                if (ignoreCaseAscii && (uint)((token | 0x20) - (byte)'a') <= 25u)
                    ascii[token ^ 0x20] |= bit;
            }
        }
        if (questions != 0)
        {
            for (int i = 0; i < 128; i++) ascii[i] |= questions;
        }
        return new ShortBytePattern(ascii, stars, questions, 1UL << tokenIndex, minimum, singleline, containsLf);
    }

    // Returns: 1 = match, 0 = definite mismatch, -1 = needs UTF-8 rune fallback.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int TryMatch(ReadOnlySpan<byte> input, bool utf8NeedsAsciiCheck)
    {
        if (_packedLength != 0)
            return TryMatchPacked(input, utf8NeedsAsciiCheck);
        if (input.Length < _minimum) return 0;
        if (!_singleline && !_containsLf)
        {
            if (input.Length > 0 && input[input.Length - 1] == (byte)'\n')
                input = input.Slice(0, input.Length - 1);
            int res = MatchWithoutLineChecks(input, utf8NeedsAsciiCheck);
            if (res <= 0) return res;
            return input.IndexOf((byte)'\n') < 0 ? 1 : 0;
        }
        ulong active = 1UL | ((1UL & _stars) << 1);
        ulong[] ascii = _asciiMasks;
        for (int i = 0; i < input.Length; i++)
        {
            byte value = input[i];
            if (value >= 128 && utf8NeedsAsciiCheck) return -1;
            if (i == input.Length - 1 && value == (byte)'\n' && (active & _accept) != 0) return 1;
            bool canConsume = _singleline || value != (byte)'\n';
            ulong m = value < 128 ? ascii[value] : _questions;
            ulong mask = canConsume ? m : (m & ~_questions);
            active = ((active & mask) << 1) | (canConsume ? active & _stars : 0);
            active |= (active & _stars) << 1;
            if (active == 0) return 0;
        }
        return (active & _accept) != 0 ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MatchWithoutLineChecks(ReadOnlySpan<byte> input, bool utf8NeedsAsciiCheck)
    {
        ulong stars = _stars, questions = _questions;
        ulong active = 1UL | ((1UL & stars) << 1);
        ulong[] ascii = _asciiMasks;
#if NET10_0_OR_GREATER
        ref ulong asciiRef = ref MemoryMarshal.GetArrayDataReference(ascii);
        ref byte textRef = ref MemoryMarshal.GetReference(input);
        nuint length = (nuint)input.Length;
        for (nuint i = 0; i < length; i++)
        {
            byte value = Unsafe.Add(ref textRef, i);
            if (value >= 128)
            {
                if (utf8NeedsAsciiCheck) return -1;
                active = ((active & questions) << 1) | (active & stars);
            }
            else
            {
                ulong mask = Unsafe.Add(ref asciiRef, value);
                active = ((active & mask) << 1) | (active & stars);
            }
            active |= (active & stars) << 1;
            if (active == 0) return 0;
        }
#else
        for (int i = 0; i < input.Length; i++)
        {
            byte value = input[i];
            if (value >= 128)
            {
                if (utf8NeedsAsciiCheck) return -1;
                active = ((active & questions) << 1) | (active & stars);
            }
            else
            {
                ulong mask = ascii[value];
                active = ((active & mask) << 1) | (active & stars);
            }
            active |= (active & stars) << 1;
            if (active == 0) return 0;
        }
#endif
        return (active & _accept) != 0 ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int TryMatchPacked(ReadOnlySpan<byte> input, bool utf8NeedsAsciiCheck)
    {
        int length = input.Length;
        if (!_singleline && length > 0 && input[length - 1] == (byte)'\n') length--;
        if (length <= _packedLength) return 0;
#if NET10_0_OR_GREATER
        if (Vector128.IsHardwareAccelerated && _packedLength >= 3 && _packedLength <= 4 && length >= 8 && length <= 16)
        {
            // Two overlapping 8-byte loads cover 8..16 bytes exactly.
            // Upper half maps lane i (8..15) to input index i + length - 16.
            ref byte textRef = ref MemoryMarshal.GetReference(input);
            ulong w0 = Unsafe.ReadUnaligned<ulong>(ref textRef);
            ulong w1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref textRef, (nuint)(length - 8)));
            if (utf8NeedsAsciiCheck && ((w0 | w1) & 0x8080_8080_8080_8080UL) != 0)
                return -1;
            Vector128<byte> data = Vector128.Create(w0, w1).AsByte();
            uint bits = Vector128.Equals(data, Vector128.Create(_packedTail)).ExtractMostSignificantBits();
            if (bits == 0) return 0;
            int slot = 31 - BitOperations.LeadingZeroCount(bits);
            int tail = slot >= 8 ? slot + length - 16 : slot;
            int last = tail - _packedLength;
            if (last < 0) return 0;
            uint m32 = (uint)_packedMask, v32 = (uint)_packedValue;
            // _packedLength >= 3 and tail <= length - 1 proves last <= length - 4, so every 4-byte load is in-bounds.
            for (nuint i = 0; i <= (nuint)last; i++)
                if ((Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref textRef, i)) & m32) == v32)
                    return _singleline || !Vector128.EqualsAny(data, Vector128.Create((byte)'\n')) ? 1 : 0;
            return 0;
        }
#endif
        return TryMatchPackedScalar(input, length, utf8NeedsAsciiCheck);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int TryMatchPackedScalar(ReadOnlySpan<byte> input, int length, bool utf8NeedsAsciiCheck)
    {
        ReadOnlySpan<byte> slice = input.Slice(0, length);
        if (utf8NeedsAsciiCheck && !ByteWildcardEngine.IsAscii(slice)) return -1;
        int finalTail = slice.LastIndexOf(_packedTail);
        int finalStart = finalTail - _packedLength;
        if (finalStart < 0) return 0;
        ulong packedMask = _packedMask, packedValue = _packedValue;
#if NET10_0_OR_GREATER
        ref byte textRef = ref MemoryMarshal.GetReference(slice);
        if (_packedLength <= 4)
        {
            uint m32 = (uint)packedMask, v32 = (uint)packedValue;
            if (length >= 4)
            {
                int safeLimit = Math.Min(finalStart, length - 4);
                for (nuint i = 0; i <= (nuint)safeLimit; i++)
                    if ((Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref textRef, i)) & m32) == v32)
                        return _singleline || slice.IndexOf((byte)'\n') < 0 ? 1 : 0;
                for (int i = safeLimit + 1; i <= finalStart; i++)
                {
                    bool ok = true;
                    for (int k = 0; k < _packedLength; k++)
                    {
                        byte m = (byte)(packedMask >> (8 * k));
                        if ((Unsafe.Add(ref textRef, (nuint)(i + k)) & m) != (byte)(packedValue >> (8 * k))) { ok = false; break; }
                    }
                    if (ok) return _singleline || slice.IndexOf((byte)'\n') < 0 ? 1 : 0;
                }
                return 0;
            }
        }
        else if (length >= 8)
        {
            int safeLimit = Math.Min(finalStart, length - 8);
            for (nuint i = 0; i <= (nuint)safeLimit; i++)
                if ((Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref textRef, i)) & packedMask) == packedValue)
                    return _singleline || slice.IndexOf((byte)'\n') < 0 ? 1 : 0;
            for (int i = safeLimit + 1; i <= finalStart; i++)
            {
                bool ok = true;
                for (int k = 0; k < _packedLength; k++)
                {
                    byte m = (byte)(packedMask >> (8 * k));
                    if ((Unsafe.Add(ref textRef, (nuint)(i + k)) & m) != (byte)(packedValue >> (8 * k))) { ok = false; break; }
                }
                if (ok) return _singleline || slice.IndexOf((byte)'\n') < 0 ? 1 : 0;
            }
            return 0;
        }
#endif
        for (int i = 0; i <= finalStart; i++)
        {
            bool ok = true;
            for (int k = 0; k < _packedLength; k++)
            {
                byte m = (byte)(packedMask >> (8 * k));
                if ((slice[i + k] & m) != (byte)(packedValue >> (8 * k))) { ok = false; break; }
            }
            if (ok) return _singleline || slice.IndexOf((byte)'\n') < 0 ? 1 : 0;
        }
        return 0;
    }
}

internal sealed class CompiledByteSegments
{
    private readonly byte[] _pattern;
    private readonly Segment[] _segments;
    private readonly bool _singleline, _startsStar, _endsStar, _containsLf, _ignoreCaseAscii;
    private readonly int _minimum;

    private readonly struct Segment
    {
        internal readonly int Offset, Length, Anchor, AnchorLength, Remaining, Second;
        internal readonly byte AnchorByte, AnchorAlt, SecondByte, SecondAlt;
        internal readonly bool AnchorIsLetter, QuestionsOnlyOutside;

        internal Segment(int offset, int length, int anchor, int anchorLength, int remaining, int second,
            byte anchorByte, byte anchorAlt, bool anchorIsLetter, byte secondByte, byte secondAlt, bool questionsOnlyOutside)
        {
            Offset = offset;
            Length = length;
            Anchor = anchor;
            AnchorLength = anchorLength;
            Remaining = remaining;
            Second = second;
            AnchorByte = anchorByte;
            AnchorAlt = anchorAlt;
            AnchorIsLetter = anchorIsLetter;
            SecondByte = secondByte;
            SecondAlt = secondAlt;
            QuestionsOnlyOutside = questionsOnlyOutside;
        }
    }

    private CompiledByteSegments(byte[] pattern, bool singleline, bool ignoreCaseAscii, int count, int minimum)
    {
        _pattern = pattern;
        _singleline = singleline;
        _ignoreCaseAscii = ignoreCaseAscii;
        _startsStar = pattern[0] == (byte)'*';
        _endsStar = pattern[pattern.Length - 1] == (byte)'*';
        _containsLf = pattern.AsSpan().IndexOf((byte)'\n') >= 0;
        _minimum = minimum;
        _segments = count == 0 ? Array.Empty<Segment>() : new Segment[count];

        int segmentIndex = 0;
        for (int offset = 0; offset < pattern.Length;)
        {
            if (pattern[offset] == (byte)'*') { offset++; continue; }
            int end = offset;
            while (end < pattern.Length && pattern[end] != (byte)'*') end++;
            int anchor = -1, anchorLength = 0;
            for (int i = offset; i < end;)
            {
                if (pattern[i] == (byte)'?') { i++; continue; }
                int start = i++;
                while (i < end && pattern[i] != (byte)'?') i++;
                if (i - start > anchorLength) { anchor = start - offset; anchorLength = i - start; }
            }
            int second = -1;
            if (anchorLength == 1)
                for (int i = end - 1; i >= offset; i--)
                    if (pattern[i] != (byte)'?' && i - offset != anchor) { second = i - offset; break; }
            byte anchorByte = anchor >= 0 ? pattern[offset + anchor] : (byte)0;
            bool anchorIsLetter = (uint)((anchorByte | 0x20) - (byte)'a') <= 25u;
            byte anchorAlt = anchorIsLetter ? (byte)(anchorByte ^ 0x20) : anchorByte;
            byte secondByte = second >= 0 ? pattern[offset + second] : (byte)0;
            bool secondIsLetter = (uint)((secondByte | 0x20) - (byte)'a') <= 25u;
            byte secondAlt = secondIsLetter ? (byte)(secondByte ^ 0x20) : secondByte;

            bool questionsOnlyOutside = anchor >= 0;
            if (questionsOnlyOutside)
            {
                for (int i = 0; i < anchor; i++) if (pattern[offset + i] != (byte)'?') { questionsOnlyOutside = false; break; }
                for (int i = anchor + anchorLength; questionsOnlyOutside && i < end - offset; i++) if (pattern[offset + i] != (byte)'?') { questionsOnlyOutside = false; break; }
            }
            _segments[segmentIndex++] = new Segment(offset, end - offset, anchor, anchorLength, 0, second,
                anchorByte, anchorAlt, anchorIsLetter, secondByte, secondAlt, questionsOnlyOutside);
            offset = end;
        }
        int remaining = 0;
        for (int i = _segments.Length - 1; i >= 0; i--)
        {
            Segment s = _segments[i];
            _segments[i] = new Segment(s.Offset, s.Length, s.Anchor, s.AnchorLength, remaining, s.Second,
                s.AnchorByte, s.AnchorAlt, s.AnchorIsLetter, s.SecondByte, s.SecondAlt, s.QuestionsOnlyOutside);
            remaining += s.Length;
        }
    }

    internal static CompiledByteSegments? Create(byte[] pattern, bool singleline, bool ignoreCaseAscii)
    {
        if (pattern.Length > 8192) return null;
        int count = 0, minimum = 0;
        for (int i = 0; i < pattern.Length;)
        {
            if (pattern[i] == (byte)'*') { i++; continue; }
            int start = i++;
            while (i < pattern.Length && pattern[i] != (byte)'*') i++;
            if (++count > 64) return null;
            minimum += i - start;
        }
        return new CompiledByteSegments(pattern, singleline, ignoreCaseAscii, count, minimum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsMatch(ReadOnlySpan<byte> input)
    {
        if (!_singleline && !_containsLf)
        {
            if (input.Length > 0 && input[input.Length - 1] == (byte)'\n')
                input = input.Slice(0, input.Length - 1);
            return _ignoreCaseAscii ? WindowIgnoreCase(input) : WindowOrdinal(input);
        }
        return _ignoreCaseAscii
            ? (WindowIgnoreCase(input) || (input.Length > 0 && input[input.Length - 1] == (byte)'\n' && WindowIgnoreCase(input.Slice(0, input.Length - 1))))
            : (WindowOrdinal(input) || (input.Length > 0 && input[input.Length - 1] == (byte)'\n' && WindowOrdinal(input.Slice(0, input.Length - 1))));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AsciiByteEqualsIgnoreCase(byte token, byte value) =>
        token == value || ((uint)((token | 0x20) - (byte)'a') <= 25u && (token | 0x20) == (value | 0x20));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesOrdinal(ReadOnlySpan<byte> input, in Segment segment, int position)
    {
        if (segment.Anchor < 0) return _singleline || input.Slice(position, segment.Length).IndexOf((byte)'\n') < 0;
        if (segment.AnchorLength == segment.Length)
            return input.Slice(position, segment.Length).SequenceEqual(_pattern.AsSpan(segment.Offset, segment.Length));
        for (int i = 0; i < segment.Length; i++)
        {
            byte token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == (byte)'?' ? !_singleline && value == (byte)'\n' : token != value) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesOutsideAnchorOrdinal(ReadOnlySpan<byte> input, in Segment segment, int position)
    {
        if (segment.QuestionsOnlyOutside)
        {
            if (_singleline) return true;
            for (int i = 0; i < segment.Anchor; i++)
                if (input[position + i] == (byte)'\n') return false;
            for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
                if (input[position + i] == (byte)'\n') return false;
            return true;
        }
        for (int i = 0; i < segment.Anchor; i++)
        {
            byte token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == (byte)'?' ? !_singleline && value == (byte)'\n' : token != value) return false;
        }
        for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
        {
            byte token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == (byte)'?' ? !_singleline && value == (byte)'\n' : token != value) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WindowOrdinal(ReadOnlySpan<byte> input)
    {
        if (input.Length < _minimum) return false;
        Segment[] segments = _segments;
        int first = 0, last = segments.Length, position = 0, limit = input.Length;
        if (!_startsStar)
        {
            ref readonly Segment prefix = ref segments[first++];
            if (!MatchesOrdinal(input, in prefix, position)) return false;
            position += prefix.Length;
        }
        if (!_endsStar)
        {
            ref readonly Segment suffix = ref segments[--last];
            limit -= suffix.Length;
            if (limit < position || !MatchesOrdinal(input, in suffix, limit)) return false;
        }
#if NET10_0_OR_GREATER
        ref Segment segRef = ref MemoryMarshal.GetArrayDataReference(segments);
#endif
        for (int i = first; i < last; i++)
        {
#if NET10_0_OR_GREATER
            ref readonly Segment segment = ref Unsafe.Add(ref segRef, (nuint)i);
#else
            ref readonly Segment segment = ref segments[i];
#endif
            int max = input.Length - segment.Remaining - segment.Length;
            int candidate = position;
            int checkedUntil = position;
            while (true)
            {
                if (candidate > max) return false;
                if (segment.Anchor >= 0)
                {
                    int searchStart = candidate + segment.Anchor;
                    int searchLength = max - candidate + segment.AnchorLength;
                    int found;
#if NET10_0_OR_GREATER
                    if (Vector128.IsHardwareAccelerated && segment.Second >= 0 && max - candidate >= 15)
                        found = FindDualAnchorOrdinal(input, candidate, max, in segment);
                    else
#endif
                        found = segment.AnchorLength == 1
                            ? input.Slice(searchStart, searchLength).IndexOf(segment.AnchorByte)
                            : FindAnchorOrdinal(input, searchStart, max + segment.Anchor, _pattern.AsSpan(segment.Offset + segment.Anchor, segment.AnchorLength), segment.AnchorByte);
                    if (found < 0) return false;
                    candidate += found;
                }
                if (!_singleline && candidate > checkedUntil && input.Slice(checkedUntil, candidate - checkedUntil).IndexOf((byte)'\n') >= 0) return false;
                checkedUntil = candidate;
                if (segment.AnchorLength == segment.Length ||
                    ((segment.Second < 0 || input[candidate + segment.Second] == segment.SecondByte) &&
                     (segment.Anchor < 0 ? MatchesOrdinal(input, in segment, candidate) : MatchesOutsideAnchorOrdinal(input, in segment, candidate)))) break;
                if (segment.Anchor < 0) return false;
                candidate++;
            }
            position = candidate + segment.Length;
        }
        return _singleline || limit <= position || input.Slice(position, limit - position).IndexOf((byte)'\n') < 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindAnchorOrdinal(ReadOnlySpan<byte> input, int searchStart, int searchEnd, ReadOnlySpan<byte> needle, byte firstByte)
    {
        int pos = searchStart;
        int len = needle.Length;
        for (int tries = 0; tries < 2 && pos <= searchEnd; tries++)
        {
            int idx = input.Slice(pos, searchEnd - pos + 1).IndexOf(firstByte);
            if (idx < 0) return -1;
            int hit = pos + idx;
            if (input.Slice(hit + 1, len - 1).SequenceEqual(needle.Slice(1)))
                return hit - searchStart;
            pos = hit + 1;
        }
        if (pos > searchEnd) return -1;
        int rem = input.Slice(pos, searchEnd - pos + len).IndexOf(needle);
        return rem < 0 ? -1 : (pos + rem) - searchStart;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FindDualAnchorOrdinal(ReadOnlySpan<byte> input, int candidate, int max, in Segment segment)
    {
        ref byte text = ref MemoryMarshal.GetReference(input);
        int next = candidate;
        int anchorOff = segment.Anchor, secondOff = segment.Second;
        if (Vector256.IsHardwareAccelerated && max - next >= 31)
        {
            Vector256<byte> va256 = Vector256.Create(segment.AnchorByte);
            Vector256<byte> vb256 = Vector256.Create(segment.SecondByte);
            while (max - next >= 31)
            {
                Vector256<byte> a = Vector256.LoadUnsafe(ref text, (nuint)(next + anchorOff));
                Vector256<byte> b = Vector256.LoadUnsafe(ref text, (nuint)(next + secondOff));
                uint bits = (Vector256.Equals(a, va256) & Vector256.Equals(b, vb256)).ExtractMostSignificantBits();
                if (bits != 0) return next - candidate + BitOperations.TrailingZeroCount(bits);
                next += 32;
            }
        }
        if (max - next >= 15)
        {
            Vector128<byte> va128 = Vector128.Create(segment.AnchorByte);
            Vector128<byte> vb128 = Vector128.Create(segment.SecondByte);
            while (max - next >= 15)
            {
                Vector128<byte> a = Vector128.LoadUnsafe(ref text, (nuint)(next + anchorOff));
                Vector128<byte> b = Vector128.LoadUnsafe(ref text, (nuint)(next + secondOff));
                uint bits = (Vector128.Equals(a, va128) & Vector128.Equals(b, vb128)).ExtractMostSignificantBits();
                if (bits != 0) return next - candidate + BitOperations.TrailingZeroCount(bits);
                next += 16;
            }
        }
        int tail = input.Slice(next + anchorOff, max - next + segment.AnchorLength).IndexOf(segment.AnchorByte);
        return tail >= 0 ? next - candidate + tail : -1;
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WindowIgnoreCase(ReadOnlySpan<byte> input)
    {
        if (input.Length < _minimum) return false;
        Segment[] segments = _segments;
        int first = 0, last = segments.Length, position = 0, limit = input.Length;
        if (!_startsStar)
        {
            ref readonly Segment prefix = ref segments[first++];
            if (!MatchesIgnoreCase(input, in prefix, position)) return false;
            position += prefix.Length;
        }
        if (!_endsStar)
        {
            ref readonly Segment suffix = ref segments[--last];
            limit -= suffix.Length;
            if (limit < position || !MatchesIgnoreCase(input, in suffix, limit)) return false;
        }
        for (int i = first; i < last; i++)
        {
            ref readonly Segment segment = ref segments[i];
            int max = input.Length - segment.Remaining - segment.Length;
            int candidate = position;
            int checkedUntil = position;
            while (true)
            {
                if (candidate > max) return false;
                if (segment.Anchor >= 0)
                {
                    int found = FindAnchorIgnoreCase(input, candidate, max, in segment);
                    if (found < 0) return false;
                    candidate += found;
                }
                if (!_singleline && candidate > checkedUntil && input.Slice(checkedUntil, candidate - checkedUntil).IndexOf((byte)'\n') >= 0) return false;
                checkedUntil = candidate;
                if (segment.AnchorLength == segment.Length ||
                    ((segment.Second < 0 || AsciiByteEqualsIgnoreCase(segment.SecondByte, input[candidate + segment.Second])) &&
                     (segment.Anchor < 0 ? MatchesIgnoreCase(input, in segment, candidate) : MatchesOutsideAnchorIgnoreCase(input, in segment, candidate)))) break;
                if (segment.Anchor < 0) return false;
                candidate++;
            }
            position = candidate + segment.Length;
        }
        return _singleline || limit <= position || input.Slice(position, limit - position).IndexOf((byte)'\n') < 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindAnchorIgnoreCase(ReadOnlySpan<byte> input, int candidate, int max, in Segment segment)
    {
        int searchStart = candidate + segment.Anchor;
        int searchEnd = max + segment.Anchor;
        int len = segment.AnchorLength;
        ReadOnlySpan<byte> needle = _pattern.AsSpan(segment.Offset + segment.Anchor, len);
        int pos = searchStart;
        while (pos <= searchEnd)
        {
            ReadOnlySpan<byte> hay = input.Slice(pos, searchEnd - pos + 1);
            int idx = segment.AnchorIsLetter
                ? hay.IndexOfAny(segment.AnchorByte, segment.AnchorAlt)
                : hay.IndexOf(segment.AnchorByte);
            if (idx < 0) return -1;
            int hit = pos + idx;
            if (len == 1) return hit - searchStart;
#if NET10_0_OR_GREATER
            if (Ascii.EqualsIgnoreCase(input.Slice(hit + 1, len - 1), needle.Slice(1)))
                return hit - searchStart;
#else
            bool eq = true;
            for (int k = 1; k < len; k++)
                if (!AsciiByteEqualsIgnoreCase(needle[k], input[hit + k])) { eq = false; break; }
            if (eq) return hit - searchStart;
#endif
            pos = hit + 1;
        }
        return -1;
    }

    private bool MatchesIgnoreCase(ReadOnlySpan<byte> input, in Segment segment, int position)
    {
        if (segment.Anchor < 0) return _singleline || input.Slice(position, segment.Length).IndexOf((byte)'\n') < 0;
        if (segment.AnchorLength == segment.Length)
        {
#if NET10_0_OR_GREATER
            return Ascii.EqualsIgnoreCase(input.Slice(position, segment.Length), _pattern.AsSpan(segment.Offset, segment.Length));
#else
            ReadOnlySpan<byte> slice = input.Slice(position, segment.Length);
            ReadOnlySpan<byte> pat = _pattern.AsSpan(segment.Offset, segment.Length);
            for (int i = 0; i < segment.Length; i++)
                if (!AsciiByteEqualsIgnoreCase(pat[i], slice[i])) return false;
            return true;
#endif
        }
        for (int i = 0; i < segment.Length; i++)
        {
            byte token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == (byte)'?' ? !_singleline && value == (byte)'\n' : !AsciiByteEqualsIgnoreCase(token, value)) return false;
        }
        return true;
    }

    private bool MatchesOutsideAnchorIgnoreCase(ReadOnlySpan<byte> input, in Segment segment, int position)
    {
        if (segment.QuestionsOnlyOutside)
        {
            if (_singleline) return true;
            for (int i = 0; i < segment.Anchor; i++)
                if (input[position + i] == (byte)'\n') return false;
            for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
                if (input[position + i] == (byte)'\n') return false;
            return true;
        }
        for (int i = 0; i < segment.Anchor; i++)
        {
            byte token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == (byte)'?' ? !_singleline && value == (byte)'\n' : !AsciiByteEqualsIgnoreCase(token, value)) return false;
        }
        for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
        {
            byte token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == (byte)'?' ? !_singleline && value == (byte)'\n' : !AsciiByteEqualsIgnoreCase(token, value)) return false;
        }
        return true;
    }
}

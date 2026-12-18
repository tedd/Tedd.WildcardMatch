using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

internal static class ByteWildcardEngine
{
    private const byte Star = (byte)'*';
    private const byte Question = (byte)'?';
    private const byte LineFeed = (byte)'\n';
    private const byte VerticalTab = (byte)'\v';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ValidateEncoding(WildcardEncoding encoding)
    {
        if ((uint)encoding > (uint)WildcardEncoding.Utf16BigEndian)
            ThrowInvalidEncoding(encoding);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool ThrowInvalidEncoding(WildcardEncoding encoding) =>
        throw new ArgumentOutOfRangeException(nameof(encoding));

    internal static string DecodePattern(ReadOnlySpan<byte> wildcard, WildcardEncoding encoding)
    {
        ValidateEncoding(encoding);
        if (wildcard.IsEmpty) return string.Empty;
        switch (encoding)
        {
            case WildcardEncoding.Utf8:
                return Encoding.UTF8.GetString(wildcard);
            case WildcardEncoding.Ascii:
                return DecodeSingleByte(wildcard);
            case WildcardEncoding.Utf16:
                if (BitConverter.IsLittleEndian && (wildcard.Length & 1) == 0)
                    return new string(MemoryMarshal.Cast<byte, char>(wildcard));
                return Encoding.Unicode.GetString(wildcard);
            case WildcardEncoding.Utf16BigEndian:
                return Encoding.BigEndianUnicode.GetString(wildcard);
            default:
                throw new ArgumentOutOfRangeException(nameof(encoding));
        }
    }

    private static string DecodeSingleByte(ReadOnlySpan<byte> bytes)
    {
        char[]? rented = null;
        Span<char> chars = bytes.Length <= 256
            ? stackalloc char[bytes.Length]
            : (rented = ArrayPool<char>.Shared.Rent(bytes.Length)).AsSpan(0, bytes.Length);
        try
        {
            for (int i = 0; i < bytes.Length; i++)
                chars[i] = (char)bytes[i];
            return new string(chars);
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsAscii(ReadOnlySpan<byte> span)
    {
#if NET10_0_OR_GREATER
        return Ascii.IsValid(span);
#else
        for (int i = 0; i < span.Length; i++)
            if (span[i] >= 128) return false;
        return true;
#endif
    }

    internal static bool IsMatchStatic(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options, WildcardEncoding encoding)
    {
        ValidateEncoding(encoding);
        WildcardEngine.ValidateOptions(options);

        if (encoding == WildcardEncoding.Utf16)
            return MatchUtf16Static(input, wildcard, options);
        if (encoding == WildcardEncoding.Utf16BigEndian)
            return MatchUtf16BigEndianStatic(input, wildcard, options);

        // Rare modes: Multiline (0x0002), AnyNewLine (0x0800), or .NET 11 x-mode VT normalization (0x0020).
        if (((int)options & 0x802) != 0 || (((int)options & 0x20) != 0 && wildcard.IndexOf(VerticalTab) >= 0))
            return MatchViaDecodedCharsStatic(input, wildcard, options, encoding);

        bool singleline = (options & WildcardOptions.Singleline) != 0;
        int behavior = WildcardEngine.GetCaseBehavior(options);

        if (encoding == WildcardEncoding.Ascii)
            return MatchAsciiCore(input, wildcard, singleline, behavior);

        // UTF-8 default path
        return MatchUtf8Core(input, wildcard, singleline, behavior);
    }

    internal static bool MatchUtf16Static(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options)
    {
        if (BitConverter.IsLittleEndian && (input.Length & 1) == 0 && (wildcard.Length & 1) == 0)
            return WildcardMatch.IsMatch(MemoryMarshal.Cast<byte, char>(input), MemoryMarshal.Cast<byte, char>(wildcard), options);
        return MatchViaDecodedCharsStatic(input, wildcard, options, WildcardEncoding.Utf16);
    }

    internal static bool MatchUtf16BigEndianStatic(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options)
    {
        if (!BitConverter.IsLittleEndian && (input.Length & 1) == 0 && (wildcard.Length & 1) == 0)
            return WildcardMatch.IsMatch(MemoryMarshal.Cast<byte, char>(input), MemoryMarshal.Cast<byte, char>(wildcard), options);
        return MatchViaDecodedCharsStatic(input, wildcard, options, WildcardEncoding.Utf16BigEndian);
    }

    internal static bool MatchUtf16Instance(WildcardMatch matcher, ReadOnlySpan<byte> input)
    {
        if (BitConverter.IsLittleEndian && (input.Length & 1) == 0)
            return matcher.IsMatch(MemoryMarshal.Cast<byte, char>(input));
        return MatchViaDecodedCharsInstance(matcher, input, WildcardEncoding.Utf16);
    }

    internal static bool MatchUtf16BigEndianInstance(WildcardMatch matcher, ReadOnlySpan<byte> input)
    {
        if (!BitConverter.IsLittleEndian && (input.Length & 1) == 0)
            return matcher.IsMatch(MemoryMarshal.Cast<byte, char>(input));
        return MatchViaDecodedCharsInstance(matcher, input, WildcardEncoding.Utf16BigEndian);
    }

    internal static bool MatchViaDecodedCharsInstance(WildcardMatch matcher, ReadOnlySpan<byte> input, WildcardEncoding encoding)
    {
        if (input.IsEmpty) return matcher.IsMatch(ReadOnlySpan<char>.Empty);
        int charCount = GetDecodedCharCount(input, encoding);
        char[]? rented = null;
        Span<char> chars = charCount <= 256
            ? stackalloc char[charCount]
            : (rented = ArrayPool<char>.Shared.Rent(charCount)).AsSpan(0, charCount);
        try
        {
            int written = DecodeToChars(input, chars, encoding);
            return matcher.IsMatch(chars.Slice(0, written));
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static bool MatchViaDecodedCharsStatic(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options, WildcardEncoding encoding)
    {
        int inputCount = GetDecodedCharCount(input, encoding);
        int patternCount = GetDecodedCharCount(wildcard, encoding);
        char[]? rentedInput = null, rentedPattern = null;
        Span<char> inputChars = inputCount <= 256
            ? stackalloc char[inputCount]
            : (rentedInput = ArrayPool<char>.Shared.Rent(inputCount)).AsSpan(0, inputCount);
        Span<char> patternChars = patternCount <= 256
            ? stackalloc char[patternCount]
            : (rentedPattern = ArrayPool<char>.Shared.Rent(patternCount)).AsSpan(0, patternCount);
        try
        {
            int inLen = DecodeToChars(input, inputChars, encoding);
            int patLen = DecodeToChars(wildcard, patternChars, encoding);
            return WildcardMatch.IsMatch(inputChars.Slice(0, inLen), patternChars.Slice(0, patLen), options);
        }
        finally
        {
            if (rentedInput != null) ArrayPool<char>.Shared.Return(rentedInput);
            if (rentedPattern != null) ArrayPool<char>.Shared.Return(rentedPattern);
        }
    }

    private static int GetDecodedCharCount(ReadOnlySpan<byte> bytes, WildcardEncoding encoding)
    {
        if (bytes.IsEmpty) return 0;
        return encoding switch
        {
            WildcardEncoding.Utf8 => Encoding.UTF8.GetCharCount(bytes),
            WildcardEncoding.Ascii => bytes.Length,
            WildcardEncoding.Utf16 => Encoding.Unicode.GetCharCount(bytes),
            WildcardEncoding.Utf16BigEndian => Encoding.BigEndianUnicode.GetCharCount(bytes),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
        };
    }

    private static int DecodeToChars(ReadOnlySpan<byte> bytes, Span<char> destination, WildcardEncoding encoding)
    {
        if (bytes.IsEmpty) return 0;
        switch (encoding)
        {
            case WildcardEncoding.Utf8:
                return Encoding.UTF8.GetChars(bytes, destination);
            case WildcardEncoding.Ascii:
                for (int i = 0; i < bytes.Length; i++)
                    destination[i] = (char)bytes[i];
                return bytes.Length;
            case WildcardEncoding.Utf16:
                return Encoding.Unicode.GetChars(bytes, destination);
            case WildcardEncoding.Utf16BigEndian:
                if (BitConverter.IsLittleEndian && (bytes.Length & 1) == 0)
                {
                    ReadOnlySpan<ushort> src = MemoryMarshal.Cast<byte, ushort>(bytes);
                    Span<ushort> dst = MemoryMarshal.Cast<char, ushort>(destination.Slice(0, src.Length));
#if NET10_0_OR_GREATER
                    BinaryPrimitives.ReverseEndianness(src, dst);
#else
                    for (int i = 0; i < src.Length; i++)
                        dst[i] = BinaryPrimitives.ReverseEndianness(src[i]);
#endif
                    return src.Length;
                }
                return Encoding.BigEndianUnicode.GetChars(bytes, destination);
            default:
                throw new ArgumentOutOfRangeException(nameof(encoding));
        }
    }

    // ---- ASCII / Single-Byte Engine ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchAsciiCore(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline, int behavior)
    {
        int firstWild = pattern.IndexOfAny(Star, Question);
        if (firstWild < 0)
            return MatchAsciiLiteral(input, pattern, behavior);
        if (pattern[firstWild] != Star && pattern.Slice(firstWild + 1).IndexOf(Star) < 0)
            return MatchAsciiFixed(input, pattern, singleline, behavior);
        return MatchAsciiWindow(input, pattern, singleline, behavior)
            || (input.Length > 0 && input[input.Length - 1] == LineFeed && MatchAsciiWindow(input.Slice(0, input.Length - 1), pattern, singleline, behavior));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchAsciiLiteral(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, int behavior)
    {
        int length = pattern.Length;
        uint diff = (uint)(input.Length - length);
        if (diff != 0 && (diff != 1 || input[length] != LineFeed))
            return false;
        ReadOnlySpan<byte> slice = input.Slice(0, length);
        if (behavior == 0)
            return slice.SequenceEqual(pattern);
#if NET10_0_OR_GREATER
        if (behavior != 3)
        {
            if (Ascii.EqualsIgnoreCase(slice, pattern)) return true;
            if (Ascii.IsValid(slice) && Ascii.IsValid(pattern)) return false;
        }
#endif
        for (int i = 0; i < length; i++)
            if (!ByteEqualsIgnoreCase(pattern[i], slice[i], behavior)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ByteEqualsIgnoreCase(byte a, byte b, int behavior)
    {
        if (a == b) return true;
        if (behavior == 0) return false;
        byte la = (byte)(a | 0x20);
        if ((uint)(la - (byte)'a') > 25u) return false;
        if (behavior == 3 && la == (byte)'i') return false;
        return la == (byte)(b | 0x20);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AcceptByte(byte token, byte value, bool singleline, int behavior) =>
        token == Question
            ? singleline || value != LineFeed
            : (behavior == 0 ? token == value : ByteEqualsIgnoreCase(token, value, behavior));

    internal static bool MatchAsciiFixed(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline, int behavior)
    {
        int length = pattern.Length;
        uint diff = (uint)(input.Length - length);
        if (diff != 0 && (diff != 1 || input[length] != LineFeed))
            return false;

#if NET10_0_OR_GREATER
        if (behavior == 0)
        {
            if (Vector256.IsHardwareAccelerated && length >= 32)
            {
                ref byte p = ref MemoryMarshal.GetReference(pattern);
                ref byte t = ref MemoryMarshal.GetReference(input);
                Vector256<byte> q = Vector256.Create(Question);
                Vector256<byte> lf = Vector256.Create(LineFeed);
                nuint last = (nuint)(length - 32);
                nuint offset = 0;
                while (offset < last)
                {
                    Vector256<byte> pv = Vector256.LoadUnsafe(ref p, offset);
                    Vector256<byte> tv = Vector256.LoadUnsafe(ref t, offset);
                    Vector256<byte> qm = Vector256.Equals(pv, q);
                    Vector256<byte> bad = (tv ^ pv) & ~qm;
                    if (!singleline) bad |= Vector256.Equals(tv, lf) & qm;
                    if (!Vector256.EqualsAll(bad, Vector256<byte>.Zero)) return false;
                    offset += 32;
                }
                Vector256<byte> pLast = Vector256.LoadUnsafe(ref p, last);
                Vector256<byte> tLast = Vector256.LoadUnsafe(ref t, last);
                Vector256<byte> qLast = Vector256.Equals(pLast, q);
                Vector256<byte> badLast = (tLast ^ pLast) & ~qLast;
                if (!singleline) badLast |= Vector256.Equals(tLast, lf) & qLast;
                return Vector256.EqualsAll(badLast, Vector256<byte>.Zero);
            }
            if (Vector128.IsHardwareAccelerated && length >= 16)
            {
                ref byte p = ref MemoryMarshal.GetReference(pattern);
                ref byte t = ref MemoryMarshal.GetReference(input);
                nuint last = (nuint)(length - 16);
                Vector128<byte> q = Vector128.Create(Question);
                Vector128<byte> p0 = Vector128.LoadUnsafe(ref p);
                Vector128<byte> p1 = Vector128.LoadUnsafe(ref p, last);
                Vector128<byte> t0 = Vector128.LoadUnsafe(ref t);
                Vector128<byte> t1 = Vector128.LoadUnsafe(ref t, last);
                Vector128<byte> q0 = Vector128.Equals(p0, q);
                Vector128<byte> q1 = Vector128.Equals(p1, q);
                Vector128<byte> bad = ((t0 ^ p0) & ~q0) | ((t1 ^ p1) & ~q1);
                if (!singleline)
                {
                    Vector128<byte> lf = Vector128.Create(LineFeed);
                    bad |= (Vector128.Equals(t0, lf) & q0) | (Vector128.Equals(t1, lf) & q1);
                }
                return Vector128.EqualsAll(bad, Vector128<byte>.Zero);
            }
        }
        else if (behavior != 3)
        {
            if (Vector256.IsHardwareAccelerated && length >= 32)
            {
                ref byte p = ref MemoryMarshal.GetReference(pattern);
                ref byte t = ref MemoryMarshal.GetReference(input);
                Vector256<byte> q = Vector256.Create(Question);
                Vector256<byte> lf = Vector256.Create(LineFeed);
                Vector256<byte> v20 = Vector256.Create((byte)0x20);
                Vector256<byte> va = Vector256.Create((byte)'a');
                Vector256<byte> v26 = Vector256.Create((byte)26);
                Vector256<byte> vDF = Vector256.Create((byte)0xDF);
                nuint last = (nuint)(length - 32);
                nuint offset = 0;
                while (offset < last)
                {
                    Vector256<byte> pv = Vector256.LoadUnsafe(ref p, offset);
                    Vector256<byte> tv = Vector256.LoadUnsafe(ref t, offset);
                    Vector256<byte> qm = Vector256.Equals(pv, q);
                    Vector256<byte> isLetter = Vector256.LessThan((pv | v20) - va, v26);
                    Vector256<byte> mask = Vector256.ConditionalSelect(isLetter, vDF, Vector256<byte>.AllBitsSet) & ~qm;
                    Vector256<byte> bad = (tv ^ pv) & mask;
                    if (!singleline) bad |= Vector256.Equals(tv, lf) & qm;
                    if (!Vector256.EqualsAll(bad, Vector256<byte>.Zero)) return false;
                    offset += 32;
                }
                Vector256<byte> pLast = Vector256.LoadUnsafe(ref p, last);
                Vector256<byte> tLast = Vector256.LoadUnsafe(ref t, last);
                Vector256<byte> qLast = Vector256.Equals(pLast, q);
                Vector256<byte> isLetterLast = Vector256.LessThan((pLast | v20) - va, v26);
                Vector256<byte> maskLast = Vector256.ConditionalSelect(isLetterLast, vDF, Vector256<byte>.AllBitsSet) & ~qLast;
                Vector256<byte> badLast = (tLast ^ pLast) & maskLast;
                if (!singleline) badLast |= Vector256.Equals(tLast, lf) & qLast;
                return Vector256.EqualsAll(badLast, Vector256<byte>.Zero);
            }
            if (Vector128.IsHardwareAccelerated && length >= 16)
            {
                ref byte p = ref MemoryMarshal.GetReference(pattern);
                ref byte t = ref MemoryMarshal.GetReference(input);
                nuint last = (nuint)(length - 16);
                Vector128<byte> q = Vector128.Create(Question);
                Vector128<byte> v20 = Vector128.Create((byte)0x20);
                Vector128<byte> va = Vector128.Create((byte)'a');
                Vector128<byte> v26 = Vector128.Create((byte)26);
                Vector128<byte> vDF = Vector128.Create((byte)0xDF);
                Vector128<byte> p0 = Vector128.LoadUnsafe(ref p);
                Vector128<byte> p1 = Vector128.LoadUnsafe(ref p, last);
                Vector128<byte> t0 = Vector128.LoadUnsafe(ref t);
                Vector128<byte> t1 = Vector128.LoadUnsafe(ref t, last);
                Vector128<byte> q0 = Vector128.Equals(p0, q);
                Vector128<byte> q1 = Vector128.Equals(p1, q);
                Vector128<byte> m0 = Vector128.ConditionalSelect(Vector128.LessThan((p0 | v20) - va, v26), vDF, Vector128<byte>.AllBitsSet) & ~q0;
                Vector128<byte> m1 = Vector128.ConditionalSelect(Vector128.LessThan((p1 | v20) - va, v26), vDF, Vector128<byte>.AllBitsSet) & ~q1;
                Vector128<byte> bad = ((t0 ^ p0) & m0) | ((t1 ^ p1) & m1);
                if (!singleline)
                {
                    Vector128<byte> lf = Vector128.Create(LineFeed);
                    bad |= (Vector128.Equals(t0, lf) & q0) | (Vector128.Equals(t1, lf) & q1);
                }
                return Vector128.EqualsAll(bad, Vector128<byte>.Zero);
            }
        }
#endif
        for (int i = 0; i < length; i++)
            if (!AcceptByte(pattern[i], input[i], singleline, behavior)) return false;
        return true;
    }

    private static int FindLiteralByte(ReadOnlySpan<byte> input, int start, int end, ReadOnlySpan<byte> pattern, int token, int patternEnd)
    {
        int next = token + 1;
        while (next < patternEnd && pattern[next] != Star && pattern[next] != Question) next++;
        int len = next - token;
        int offset = len == 1
            ? input.Slice(start, end - start).IndexOf(pattern[token])
            : input.Slice(start, end - start).IndexOf(pattern.Slice(token, len));
        return offset < 0 ? -1 : start + offset;
    }

    private static int FindLiteralByteIgnoreCase(ReadOnlySpan<byte> input, int start, int end, ReadOnlySpan<byte> pattern, int token, int patternEnd)
    {
        int next = token + 1;
        while (next < patternEnd && pattern[next] != Star && pattern[next] != Question) next++;
        int len = next - token;
        ReadOnlySpan<byte> needle = pattern.Slice(token, len);
        byte first = needle[0];
        byte lower = (byte)(first | 0x20);
        bool isLetter = (uint)(lower - (byte)'a') <= 25u;
        byte alt = isLetter ? (byte)(first ^ 0x20) : first;

        int pos = start;
        int limit = end - len;
        while (pos <= limit)
        {
            ReadOnlySpan<byte> haystack = input.Slice(pos, limit - pos + 1);
            int idx = isLetter ? haystack.IndexOfAny(first, alt) : haystack.IndexOf(first);
            if (idx < 0) return -1;
            int candidate = pos + idx;
            if (len == 1) return candidate;
#if NET10_0_OR_GREATER
            if (Ascii.EqualsIgnoreCase(input.Slice(candidate + 1, len - 1), needle.Slice(1)))
                return candidate;
#else
            bool match = true;
            for (int k = 1; k < len; k++)
            {
                if (!ByteEqualsIgnoreCase(needle[k], input[candidate + k], 1)) { match = false; break; }
            }
            if (match) return candidate;
#endif
            pos = candidate + 1;
        }
        return -1;
    }

    internal static bool MatchAsciiWindow(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline, int behavior)
    {
        int text = 0, token = 0, end = input.Length, patternEnd = pattern.Length;
        if (behavior == 0 && patternEnd >= 32)
        {
            int prefix = pattern.IndexOfAny(Star, Question);
            if (prefix > 0)
            {
                if (prefix > end || !input.Slice(0, prefix).SequenceEqual(pattern.Slice(0, prefix))) return false;
                text = token = prefix;
            }
            int suffix = patternEnd - pattern.LastIndexOfAny(Star, Question) - 1;
            if (suffix > 0)
            {
                if (suffix > end - text || !input.Slice(end - suffix, suffix).SequenceEqual(pattern.Slice(patternEnd - suffix, suffix))) return false;
                patternEnd -= suffix;
                end -= suffix;
            }
        }
        while (token < patternEnd && pattern[token] != Star)
        {
            if (text == end || !AcceptByte(pattern[token], input[text], singleline, behavior)) return false;
            token++;
            text++;
        }
        if (token == patternEnd) return text == end;
        while (pattern[patternEnd - 1] != Star)
        {
            if (text == end || !AcceptByte(pattern[patternEnd - 1], input[end - 1], singleline, behavior)) return false;
            patternEnd--;
            end--;
        }

        int retryToken = -1, retryText = 0;
        while (text < end)
        {
            if (token < patternEnd && pattern[token] == Star)
            {
                do { token++; } while (token < patternEnd && pattern[token] == Star);
                if (token == patternEnd) return singleline || input.Slice(text, end - text).IndexOf(LineFeed) < 0;
                if ((end - text >= 16 || pattern.Length >= 16) && pattern[token] != Question)
                {
                    if (behavior == 0)
                    {
                        int found = FindLiteralByte(input, text, end, pattern, token, patternEnd);
                        if (found < 0 || (!singleline && found > text && input.Slice(text, found - text).IndexOf(LineFeed) >= 0)) return false;
                        text = found;
                    }
                    else if (behavior != 3)
                    {
                        int found = FindLiteralByteIgnoreCase(input, text, end, pattern, token, patternEnd);
                        if (found < 0 || (!singleline && found > text && input.Slice(text, found - text).IndexOf(LineFeed) >= 0)) return false;
                        text = found;
                    }
                }
                retryToken = token;
                retryText = text;
            }
            else if (token < patternEnd && AcceptByte(pattern[token], input[text], singleline, behavior))
            {
                token++;
                text++;
            }
            else if (retryToken >= 0 && retryText < end && (singleline || input[retryText] != LineFeed))
            {
                if ((end - retryText >= 16 || pattern.Length >= 16) && pattern[retryToken] != Question)
                {
                    if (behavior == 0)
                    {
                        int found = FindLiteralByte(input, retryText + 1, end, pattern, retryToken, patternEnd);
                        if (found < 0 || (!singleline && found > retryText && input.Slice(retryText, found - retryText).IndexOf(LineFeed) >= 0)) return false;
                        text = retryText = found;
                    }
                    else if (behavior != 3)
                    {
                        int found = FindLiteralByteIgnoreCase(input, retryText + 1, end, pattern, retryToken, patternEnd);
                        if (found < 0 || (!singleline && found > retryText && input.Slice(retryText, found - retryText).IndexOf(LineFeed) >= 0)) return false;
                        text = retryText = found;
                    }
                    else
                    {
                        text = ++retryText;
                    }
                }
                else
                {
                    text = ++retryText;
                }
                token = retryToken;
            }
            else return false;
        }
        while (token < patternEnd && pattern[token] == Star) token++;
        return token == patternEnd;
    }

    // ---- UTF-8 Engine ----

    private static ReadOnlySpan<byte> Utf8ReplacementBytes => new byte[] { 0xEF, 0xBF, 0xBD };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool MatchUtf8Core(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline, int behavior)
    {
        if (behavior == 0)
        {
            int firstWild = pattern.IndexOfAny(Star, Question);
            if (firstWild < 0)
            {
                if (IsAscii(pattern) || pattern.IndexOf(Utf8ReplacementBytes) < 0)
                    return MatchAsciiLiteral(input, pattern, 0);
                return MatchUtf8Runes(input, pattern, singleline, 0);
            }
            if (pattern[firstWild] == Question && pattern.Slice(firstWild + 1).IndexOf(Star) < 0)
            {
                // Fixed-length pattern (contains '?', no '*')
                int res = TryMatchUtf8FixedStatic(input, pattern, singleline);
                if (res >= 0) return res != 0;
                return MatchUtf8Runes(input, pattern, singleline, 0);
            }
            bool hasQuestion = pattern[firstWild] == Question || pattern.Slice(firstWild + 1).IndexOf(Question) >= 0;
            if (!hasQuestion)
            {
                if (IsAscii(pattern) || pattern.IndexOf(Utf8ReplacementBytes) < 0)
                {
                    return MatchAsciiWindow(input, pattern, singleline, 0)
                        || (input.Length > 0 && input[input.Length - 1] == LineFeed
                            && MatchAsciiWindow(input.Slice(0, input.Length - 1), pattern, singleline, 0));
                }
                return MatchUtf8Runes(input, pattern, singleline, 0);
            }
            if (IsAscii(input) && IsAscii(pattern))
            {
                return MatchAsciiWindow(input, pattern, singleline, 0)
                    || (input.Length > 0 && input[input.Length - 1] == LineFeed
                        && MatchAsciiWindow(input.Slice(0, input.Length - 1), pattern, singleline, 0));
            }
            return MatchUtf8Runes(input, pattern, singleline, 0);
        }

        if (IsAscii(input) && IsAscii(pattern))
            return MatchAsciiCore(input, pattern, singleline, behavior);

        return MatchUtf8Runes(input, pattern, singleline, behavior);
    }

    // Returns: 1 = match, 0 = definite mismatch, -1 = needs UTF-8 rune fallback.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TryMatchUtf8FixedStatic(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline)
    {
        int length = pattern.Length;
        uint diff = (uint)(input.Length - length);
        if (diff != 0 && (diff != 1 || input[length] != LineFeed))
            return (IsAscii(pattern) && (input.Length < length || IsAscii(input))) ? 0 : -1;
#if NET10_0_OR_GREATER
        if (Vector128.IsHardwareAccelerated && length >= 16 && length <= 32)
        {
            ref byte p = ref MemoryMarshal.GetReference(pattern);
            ref byte t = ref MemoryMarshal.GetReference(input);
            nuint last = (nuint)(length - 16);
            Vector128<byte> p0 = Vector128.LoadUnsafe(ref p);
            Vector128<byte> p1 = Vector128.LoadUnsafe(ref p, last);
            Vector128<byte> t0 = Vector128.LoadUnsafe(ref t);
            Vector128<byte> t1 = Vector128.LoadUnsafe(ref t, last);
            if (((p0 | p1) | (t0 | t1)).ExtractMostSignificantBits() != 0)
                return -1;
            Vector128<byte> q = Vector128.Create(Question);
            Vector128<byte> q0 = Vector128.Equals(p0, q);
            Vector128<byte> q1 = Vector128.Equals(p1, q);
            Vector128<byte> bad = ((t0 ^ p0) & ~q0) | ((t1 ^ p1) & ~q1);
            if (!singleline)
            {
                Vector128<byte> lf = Vector128.Create(LineFeed);
                bad |= (Vector128.Equals(t0, lf) & q0) | (Vector128.Equals(t1, lf) & q1);
            }
            return Vector128.EqualsAll(bad, Vector128<byte>.Zero) ? 1 : 0;
        }
#endif
        if (!IsAscii(pattern) || !IsAscii(input.Slice(0, length)))
            return -1;
        return MatchAsciiFixed(input, pattern, singleline, 0) ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint DecodeUtf8Scalar(ReadOnlySpan<byte> bytes, out int consumed)
    {
#if NET10_0_OR_GREATER
        OperationStatus status = Rune.DecodeFromUtf8(bytes, out Rune rune, out consumed);
        return status == OperationStatus.Done ? (uint)rune.Value : 0xFFFDu;
#else
        byte b0 = bytes[0];
        if (b0 < 0x80)
        {
            consumed = 1;
            return b0;
        }
        if (b0 < 0xC2 || b0 > 0xF4)
        {
            consumed = 1;
            return 0xFFFDu;
        }
        if (b0 < 0xE0)
        {
            if (bytes.Length >= 2)
            {
                byte b1 = bytes[1];
                if ((b1 & 0xC0) == 0x80)
                {
                    consumed = 2;
                    return ((uint)(b0 & 0x1F) << 6) | (uint)(b1 & 0x3F);
                }
            }
            consumed = 1;
            return 0xFFFDu;
        }
        if (b0 < 0xF0)
        {
            if (bytes.Length >= 2)
            {
                byte b1 = bytes[1];
                bool validB1 = b0 == 0xE0 ? (b1 >= 0xA0 && b1 <= 0xBF)
                    : b0 == 0xED ? (b1 >= 0x80 && b1 <= 0x9F)
                    : (b1 & 0xC0) == 0x80;
                if (validB1)
                {
                    if (bytes.Length >= 3)
                    {
                        byte b2 = bytes[2];
                        if ((b2 & 0xC0) == 0x80)
                        {
                            consumed = 3;
                            return ((uint)(b0 & 0x0F) << 12) | ((uint)(b1 & 0x3F) << 6) | (uint)(b2 & 0x3F);
                        }
                    }
                    consumed = 2;
                    return 0xFFFDu;
                }
            }
            consumed = 1;
            return 0xFFFDu;
        }
        if (bytes.Length >= 2)
        {
            byte b1 = bytes[1];
            bool validB1 = b0 == 0xF0 ? (b1 >= 0x90 && b1 <= 0xBF)
                : b0 == 0xF4 ? (b1 >= 0x80 && b1 <= 0x8F)
                : (b1 & 0xC0) == 0x80;
            if (validB1)
            {
                if (bytes.Length >= 3)
                {
                    byte b2 = bytes[2];
                    if ((b2 & 0xC0) == 0x80)
                    {
                        if (bytes.Length >= 4)
                        {
                            byte b3 = bytes[3];
                            if ((b3 & 0xC0) == 0x80)
                            {
                                consumed = 4;
                                return ((uint)(b0 & 0x07) << 18) | ((uint)(b1 & 0x3F) << 12) | ((uint)(b2 & 0x3F) << 6) | (uint)(b3 & 0x3F);
                            }
                        }
                        consumed = 3;
                        return 0xFFFDu;
                    }
                }
                consumed = 2;
                return 0xFFFDu;
            }
        }
        consumed = 1;
        return 0xFFFDu;
#endif
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint FoldScalar(uint scalar, int behavior)
    {
        if (scalar <= 0xFFFFu)
            return WildcardEngine.Fold((char)scalar, behavior);
#if NET10_0_OR_GREATER
        if (Rune.TryCreate(scalar, out Rune r))
            return (uint)Rune.ToLowerInvariant(r).Value;
#endif
        return scalar;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AcceptScalar(uint token, uint value, bool singleline, int behavior) =>
        token == '?'
            ? singleline || value != '\n'
            : token == value || (behavior != 0 && FoldScalar(token, behavior) == FoldScalar(value, behavior));

    internal static bool MatchUtf8Runes(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline, int behavior)
    {
        return MatchUtf8RunesWindow(input, pattern, singleline, behavior)
            || (input.Length > 0 && input[input.Length - 1] == LineFeed
                && MatchUtf8RunesWindow(input.Slice(0, input.Length - 1), pattern, singleline, behavior));
    }

    private static bool MatchUtf8RunesWindow(ReadOnlySpan<byte> input, ReadOnlySpan<byte> pattern, bool singleline, int behavior)
    {
        int text = 0, token = 0, end = input.Length, patternEnd = pattern.Length;
        if (behavior == 0 && patternEnd > 0)
        {
            int firstWild = pattern.IndexOfAny(Star, Question);
            int prefixLen = firstWild < 0 ? patternEnd : firstWild;
            if (prefixLen > 0 && IsAscii(pattern.Slice(0, prefixLen)))
            {
                if (prefixLen > end || !input.Slice(0, prefixLen).SequenceEqual(pattern.Slice(0, prefixLen))) return false;
                token = text = prefixLen;
                if (token == patternEnd) return text == end;
            }
            if (firstWild >= 0)
            {
                int lastWild = pattern.LastIndexOfAny(Star, Question);
                int suffixLen = patternEnd - lastWild - 1;
                if (suffixLen > 0 && IsAscii(pattern.Slice(lastWild + 1, suffixLen)))
                {
                    if (suffixLen > end - text || !input.Slice(end - suffixLen, suffixLen).SequenceEqual(pattern.Slice(lastWild + 1, suffixLen))) return false;
                    patternEnd -= suffixLen;
                    end -= suffixLen;
                }
            }
        }
        int retryToken = -1, retryText = 0;

        while (text < end)
        {
            if (token < patternEnd)
            {
                byte pb = pattern[token];
                if (pb == Star)
                {
                    do { token++; } while (token < patternEnd && pattern[token] == Star);
                    if (token == patternEnd)
                        return singleline || input.Slice(text, end - text).IndexOf(LineFeed) < 0;
                    retryToken = token;
                    retryText = text;
                    continue;
                }
                byte tb = input[text];
                if (pb < 0x80 && tb < 0x80)
                {
                    if (AcceptByte(pb, tb, singleline, behavior))
                    {
                        token++;
                        text++;
                        continue;
                    }
                }
                else
                {
                    int patConsumed = 1;
                    uint patScalar = pb < 0x80 ? pb : DecodeUtf8Scalar(pattern.Slice(token), out patConsumed);
                    int txtConsumed = 1;
                    uint txtScalar = tb < 0x80 ? tb : DecodeUtf8Scalar(input.Slice(text), out txtConsumed);
                    if (AcceptScalar(patScalar, txtScalar, singleline, behavior))
                    {
                        token += patConsumed;
                        text += txtConsumed;
                        continue;
                    }
                }
            }
            if (retryToken >= 0 && retryText < end)
            {
                byte rb = input[retryText];
                if (rb < 0x80)
                {
                    if (!singleline && rb == LineFeed) return false;
                    retryText++;
                }
                else
                {
                    DecodeUtf8Scalar(input.Slice(retryText), out int retryConsumed);
                    retryText += retryConsumed;
                }
                text = retryText;
                token = retryToken;
                continue;
            }
            return false;
        }
        while (token < patternEnd && pattern[token] == Star) token++;
        return token == patternEnd;
    }
}

/// <summary>Lazily initialized byte-level plan attached to reusable <see cref="WildcardMatch"/> instances.</summary>
internal sealed class ByteMatcher
{
    private readonly byte[] _utf8Pattern;
    private readonly byte[]? _asciiPattern;
    private readonly FixedBytePattern? _fixed;
    private readonly ShortBytePattern? _short;
    private readonly CompiledByteSegments? _segments;
    private readonly bool _isAsciiPattern;
    private readonly bool _hasNonByteLiteral;
    private readonly bool _hasReplacementChar;
    private readonly bool _literal;
    private readonly bool _hasQuestion;
    private readonly bool _singleline;
    private readonly int _caseBehavior;
    private readonly bool _useFallback;

    internal ByteMatcher(string matchPattern, WildcardOptions options, int caseBehavior, TimeSpan timeout)
    {
        _singleline = (options & WildcardOptions.Singleline) != 0;
        _caseBehavior = caseBehavior;
        _useFallback = ((int)options & 0x802) != 0 || timeout != WildcardEngine.InfiniteTimeout;

        bool isAscii = true;
        bool hasNonByte = false;
        for (int i = 0; i < matchPattern.Length; i++)
        {
            char c = matchPattern[i];
            if (c >= 128)
            {
                isAscii = false;
                if (c > 255) hasNonByte = true;
            }
        }
        _isAsciiPattern = isAscii;
        _hasNonByteLiteral = hasNonByte;
        _utf8Pattern = Encoding.UTF8.GetBytes(matchPattern);
        _hasReplacementChar = !isAscii && _utf8Pattern.AsSpan().IndexOf(new byte[] { 0xEF, 0xBF, 0xBD }) >= 0;
        if (!isAscii && !hasNonByte)
        {
            byte[] latin1 = new byte[matchPattern.Length];
            for (int i = 0; i < matchPattern.Length; i++)
                latin1[i] = (byte)matchPattern[i];
            _asciiPattern = latin1;
        }

        ReadOnlySpan<byte> pat = _utf8Pattern;
        int firstWild = pat.IndexOfAny((byte)'*', (byte)'?');
        _literal = firstWild < 0;
        bool hasStar = !_literal && (pat[firstWild] == (byte)'*' || pat.Slice(firstWild + 1).IndexOf((byte)'*') >= 0);
        _hasQuestion = !_literal && (pat[firstWild] == (byte)'?' || pat.Slice(firstWild + 1).IndexOf((byte)'?') >= 0);

        if (!_useFallback && !_literal)
        {
            bool fastCase = caseBehavior == 0 || ((caseBehavior == 1 || caseBehavior == 2) && isAscii);
            if (fastCase)
            {
                if (!hasStar)
                {
                    if (isAscii)
                        _fixed = new FixedBytePattern(_utf8Pattern, _singleline, caseBehavior != 0);
                }
                else
                {
                    if (isAscii)
                    {
                        _short = ShortBytePattern.Create(_utf8Pattern, _singleline, caseBehavior != 0);
                        _segments = CompiledByteSegments.Create(_utf8Pattern, _singleline, caseBehavior != 0);
                    }
                    else if (caseBehavior == 0 && !_hasQuestion && !_hasReplacementChar)
                    {
                        _segments = CompiledByteSegments.Create(_utf8Pattern, _singleline, false);
                    }
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsMatch(WildcardMatch owner, ReadOnlySpan<byte> input, WildcardEncoding encoding)
    {
        if (_useFallback)
            return ByteWildcardEngine.MatchViaDecodedCharsInstance(owner, input, encoding);

        if (encoding == WildcardEncoding.Ascii)
            return MatchAscii(input);

        return MatchUtf8(input);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchUtf8(ReadOnlySpan<byte> input)
    {
        if (_literal)
        {
            if (_caseBehavior == 0 && (_isAsciiPattern || !_hasReplacementChar))
                return ByteWildcardEngine.MatchAsciiLiteral(input, _utf8Pattern, 0);
            if (_caseBehavior != 3 && _isAsciiPattern)
            {
                if (ByteWildcardEngine.MatchAsciiLiteral(input, _utf8Pattern, _caseBehavior))
                    return true;
                if (ByteWildcardEngine.IsAscii(input))
                    return false;
            }
            return ByteWildcardEngine.MatchUtf8Runes(input, _utf8Pattern, _singleline, _caseBehavior);
        }
        if (_fixed != null)
        {
            int res = _fixed.TryMatch(input, utf8Mode: true);
            if (res >= 0) return res != 0;
            return ByteWildcardEngine.MatchUtf8Runes(input, _utf8Pattern, _singleline, _caseBehavior);
        }
        if (_short != null && input.Length <= 64)
        {
            int res = _short.TryMatch(input, utf8NeedsAsciiCheck: _hasQuestion || _caseBehavior != 0);
            if (res >= 0) return res != 0;
            return ByteWildcardEngine.MatchUtf8Runes(input, _utf8Pattern, _singleline, _caseBehavior);
        }
        if (_segments != null)
        {
            if ((!_hasQuestion && _caseBehavior == 0 && !_hasReplacementChar) || ByteWildcardEngine.IsAscii(input))
                return _segments.IsMatch(input);
            return ByteWildcardEngine.MatchUtf8Runes(input, _utf8Pattern, _singleline, _caseBehavior);
        }
        return ByteWildcardEngine.MatchUtf8Core(input, _utf8Pattern, _singleline, _caseBehavior);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchAscii(ReadOnlySpan<byte> input)
    {
        if (_hasNonByteLiteral) return false;
        if (_literal)
            return ByteWildcardEngine.MatchAsciiLiteral(input, _isAsciiPattern ? _utf8Pattern : _asciiPattern!, _caseBehavior);
        if (_fixed != null)
            return _fixed.TryMatch(input, utf8Mode: false) != 0;
        if (_short != null && input.Length <= 64)
            return _short.TryMatch(input, utf8NeedsAsciiCheck: false) != 0;
        if (_segments != null)
            return _segments.IsMatch(input);
        return ByteWildcardEngine.MatchAsciiCore(input, _isAsciiPattern ? _utf8Pattern : _asciiPattern!, _singleline, _caseBehavior);
    }
}

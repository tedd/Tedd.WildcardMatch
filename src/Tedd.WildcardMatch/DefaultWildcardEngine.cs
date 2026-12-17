using System;
using System.Runtime.CompilerServices;

#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;
#endif
namespace Tedd;

// H-032/H-037: no clock dispatch for infinite-timeout, ordinal calls.
// Range-checked spans preserve UTF-16, embedded NUL, and final-LF semantics.
internal static class DefaultWildcardEngine
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsMatch(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool singleline, bool literal, int prefix = -1, int suffix = -1)
    {
        if (literal)
            return (input.Length == pattern.Length || (input.Length > 0 && input.Length - 1 == pattern.Length && input[input.Length - 1] == '\n'))
                && input.Slice(0, pattern.Length).SequenceEqual(pattern);
        if (pattern.IndexOf('*') < 0) return Fixed(input, pattern, singleline);
        if (!singleline && pattern.IndexOf('\n') < 0)
        {
            if (input.Length > 0 && input[input.Length - 1] == '\n') input = input.Slice(0, input.Length - 1);
            return Window(input, pattern, true, prefix, suffix) && input.IndexOf('\n') < 0;
        }
        return Window(input, pattern, singleline, prefix, suffix)
            || (input.Length > 0 && input[input.Length - 1] == '\n' && Window(input.Slice(0, input.Length - 1), pattern, singleline, prefix, suffix));
    }


    private static bool Fixed(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool singleline)
    {
        int length = pattern.Length;
        if (input.Length != length && !(input.Length == length + 1 && input[length] == '\n')) return false;
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated && length > 16)
        {
            ref ushort p = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(pattern));
            ref ushort text = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
            Vector256<ushort> q = Vector256.Create((ushort)'?');
            Vector256<ushort> lf = Vector256.Create((ushort)'\n');
            nuint last = (nuint)(length - 16);
            nuint offset = 0;
            while (offset < last)
            {
                Vector256<ushort> pv = Vector256.LoadUnsafe(ref p, offset);
                Vector256<ushort> tv = Vector256.LoadUnsafe(ref text, offset);
                Vector256<ushort> qm = Vector256.Equals(pv, q);
                Vector256<ushort> bad = (tv ^ pv) & ~qm;
                if (!singleline) bad |= Vector256.Equals(tv, lf) & qm;
                if (!Vector256.EqualsAll(bad, Vector256<ushort>.Zero)) return false;
                offset += 16;
            }
            Vector256<ushort> pLast = Vector256.LoadUnsafe(ref p, last);
            Vector256<ushort> tLast = Vector256.LoadUnsafe(ref text, last);
            Vector256<ushort> qLast = Vector256.Equals(pLast, q);
            Vector256<ushort> badLast = (tLast ^ pLast) & ~qLast;
            if (!singleline) badLast |= Vector256.Equals(tLast, lf) & qLast;
            return Vector256.EqualsAll(badLast, Vector256<ushort>.Zero);
        }
        if (Vector128.IsHardwareAccelerated && length >= 8 && length <= 16)
        {
            // H-037: two overlapping 8-lane loads cover widths 8..16 exactly.
            // The width check dominates both loads; no padding is read.
            ref ushort p = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(pattern));
            ref ushort text = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
            Vector128<ushort> p0 = Vector128.LoadUnsafe(ref p), p1 = Vector128.LoadUnsafe(ref p, (nuint)(length - 8));
            Vector128<ushort> q = Vector128.Create((ushort)'?');
            Vector128<ushort> m0 = Vector128.Equals(p0, q), m1 = Vector128.Equals(p1, q);
            Vector128<ushort> a = Vector128.LoadUnsafe(ref text), b = Vector128.LoadUnsafe(ref text, (nuint)(length - 8));
            Vector128<ushort> bad = ((a ^ p0) & ~m0) | ((b ^ p1) & ~m1);
            if (!singleline)
                bad |= (Vector128.Equals(a, Vector128.Create((ushort)'\n')) & m0)
                    | (Vector128.Equals(b, Vector128.Create((ushort)'\n')) & m1);
            return Vector128.EqualsAll(bad, Vector128<ushort>.Zero);
        }
#endif
        // Preserve H-020: bulk-test a long leading question run, including LF.
        int start = 0;
        if (length >= 32 && pattern[0] == '?' && pattern[1] == '?')
        {
            start = 2;
            while (start < length && pattern[start] == '?') start++;
            if (!singleline && input.Slice(0, start).IndexOf('\n') >= 0) return false;
        }
        for (int i = start; i < length; i++) if (!Accept(pattern[i], input[i], singleline)) return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Accept(char token, char value, bool singleline) => token == '?' ? singleline || value != '\n' : token == value;

    private static int FindLiteral(ReadOnlySpan<char> input, int start, int end, ReadOnlySpan<char> pattern, int token, int patternEnd)
    {
        int next = token + 1;
        while (next < patternEnd && pattern[next] != '*' && pattern[next] != '?') next++;
        int len = next - token;
        int offset = len == 1
            ? input.Slice(start, end - start).IndexOf(pattern[token])
            : input.Slice(start, end - start).IndexOf(pattern.Slice(token, len));
        return offset < 0 ? -1 : start + offset;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Window(ReadOnlySpan<char> input, ReadOnlySpan<char> pattern, bool singleline, int prefix, int suffix)
    {
        int text = 0, token = 0, end = input.Length, patternEnd = pattern.Length;
        if (patternEnd >= 32)
        {
            if (prefix < 0) prefix = pattern.IndexOfAny('*', '?');
            if (prefix > 0)
            {
                if (prefix > end || !input.Slice(0, prefix).SequenceEqual(pattern.Slice(0, prefix))) return false;
                text = token = prefix;
            }
            if (suffix < 0) suffix = patternEnd - pattern.LastIndexOfAny('*', '?') - 1;
            if (suffix > 0)
            {
                if (suffix > end - text || !input.Slice(end - suffix, suffix).SequenceEqual(pattern.Slice(patternEnd - suffix, suffix))) return false;
                patternEnd -= suffix; end -= suffix;
            }
            if (token == 0 && patternEnd >= 32 && pattern[0] == '?' && pattern[1] == '?')
            {
                int run = 2;
                while (run < patternEnd && pattern[run] == '?') run++;
                if (run > end || (!singleline && input.Slice(0, run).IndexOf('\n') >= 0)) return false;
                token = text = run;
            }
        }
        while (token < patternEnd && pattern[token] != '*')
        {
            if (text == end || !Accept(pattern[token], input[text], singleline)) return false;
            token++; text++;
        }
        if (token == patternEnd) return text == end;
        while (pattern[patternEnd - 1] != '*')
        {
            if (text == end || !Accept(pattern[patternEnd - 1], input[end - 1], singleline)) return false;
            patternEnd--; end--;
        }
        int retryToken = -1, retryText = 0;
        while (text < end)
        {
            if (token < patternEnd && pattern[token] == '*')
            {
                do { token++; } while (token < patternEnd && pattern[token] == '*');
                if (token == patternEnd) return singleline || input.Slice(text, end - text).IndexOf('\n') < 0;
                if ((end - text >= 16 || pattern.Length >= 16) && pattern[token] != '?')
                {
                    int found = FindLiteral(input, text, end, pattern, token, patternEnd);
                    if (found < 0 || (!singleline && found > text && input.Slice(text, found - text).IndexOf('\n') >= 0)) return false;
                    text = found;
                }
                retryToken = token; retryText = text;
            }
            else if (token < patternEnd && Accept(pattern[token], input[text], singleline)) { token++; text++; }
            else if (retryToken >= 0 && retryText < end && (singleline || input[retryText] != '\n'))
            {
                if ((end - retryText >= 16 || pattern.Length >= 16) && pattern[retryToken] != '?')
                {
                    int found = FindLiteral(input, retryText + 1, end, pattern, retryToken, patternEnd);
                    if (found < 0 || (!singleline && found > retryText && input.Slice(retryText, found - retryText).IndexOf('\n') >= 0)) return false;
                    text = retryText = found;
                }
                else text = ++retryText;
                token = retryToken;
            }
            else return false;
        }
        while (token < patternEnd && pattern[token] == '*') token++;
        return token == patternEnd;
    }
}

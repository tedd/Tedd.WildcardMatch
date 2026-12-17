using System;
using System.Runtime.CompilerServices;

#if NET10_0_OR_GREATER
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Numerics;
using System.Text;
#endif
namespace Tedd;

internal sealed class CompiledSegments
{
    private readonly string _pattern;
    private readonly Segment[] _segments;
    private readonly bool _singleline, _startsStar, _endsStar, _containsLf, _ignoreCaseAscii;
    private readonly int _minimum;
    private readonly struct Segment
    {
        internal readonly int Offset, Length, Anchor, AnchorLength, Remaining, Second;
        internal readonly char AnchorChar, SecondChar;
        internal readonly bool QuestionsOnlyOutside;
        internal Segment(int offset, int length, int anchor, int anchorLength, int remaining, int second, char anchorChar, char secondChar, bool questionsOnlyOutside)
        { Second = second; Offset = offset; Length = length; Anchor = anchor; AnchorLength = anchorLength; Remaining = remaining; AnchorChar = anchorChar; SecondChar = secondChar; QuestionsOnlyOutside = questionsOnlyOutside; }
    }

    private CompiledSegments(string pattern, bool singleline, bool ignoreCaseAscii, int count, int minimum)
    {
        _pattern = pattern; _singleline = singleline; _ignoreCaseAscii = ignoreCaseAscii;
        _startsStar = pattern[0] == '*'; _endsStar = pattern[pattern.Length - 1] == '*';
        _containsLf = pattern.IndexOf('\n') >= 0;
        _minimum = minimum;
        _segments = count == 0 ? Array.Empty<Segment>() : new Segment[count];
        int segmentIndex = 0;
        for (int offset = 0; offset < pattern.Length;)
        {
            if (pattern[offset] == '*') { offset++; continue; }
            int end = offset;
            while (end < pattern.Length && pattern[end] != '*') end++;
            int anchor = -1, anchorLength = 0;
            for (int i = offset; i < end;)
            {
                if (pattern[i] == '?') { i++; continue; }
                int start = i++;
                while (i < end && pattern[i] != '?') i++;
                if (i - start > anchorLength) { anchor = start - offset; anchorLength = i - start; }
            }
            int second = -1;
            if (anchorLength == 1)
                for (int i = end - 1; i >= offset; i--) if (pattern[i] != '?' && i - offset != anchor) { second = i - offset; break; }
            char anchorChar = anchor >= 0 ? pattern[offset + anchor] : '\0';
            char secondChar = second >= 0 ? pattern[offset + second] : '\0';
            bool questionsOnlyOutside = anchor >= 0;
            if (questionsOnlyOutside)
            {
                for (int i = 0; i < anchor; i++) if (pattern[offset + i] != '?') { questionsOnlyOutside = false; break; }
                for (int i = anchor + anchorLength; questionsOnlyOutside && i < end - offset; i++) if (pattern[offset + i] != '?') { questionsOnlyOutside = false; break; }
            }
            _segments[segmentIndex++] = new Segment(offset, end - offset, anchor, anchorLength, 0, second, anchorChar, secondChar, questionsOnlyOutside);
            offset = end;
        }
        int remaining = 0;
        for (int i = _segments.Length - 1; i >= 0; i--)
        {
            Segment s = _segments[i];
            _segments[i] = new Segment(s.Offset, s.Length, s.Anchor, s.AnchorLength, remaining, s.Second, s.AnchorChar, s.SecondChar, s.QuestionsOnlyOutside);
            remaining += s.Length;
        }
    }

    internal static CompiledSegments? Create(string pattern, bool singleline, bool ignoreCaseAscii = false, bool knownHasStar = false)
    {
        if (pattern.Length > 8192 || (pattern.Length >= 32 && pattern[0] == '?' && pattern[1] == '?')
            || (!knownHasStar && pattern.IndexOf('*') < 0))
            return null;
        int count = 0, minimum = 0;
        for (int i = 0; i < pattern.Length;)
        {
            if (pattern[i] == '*') { i++; continue; }
            int start = i++;
            while (i < pattern.Length && pattern[i] != '*') i++;
            if (++count > 64) return null;
            minimum += i - start;
        }
        return new CompiledSegments(pattern, singleline, ignoreCaseAscii, count, minimum);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsMatch(ReadOnlySpan<char> input)
    {
        if (!_singleline && !_containsLf)
        {
            if (input.Length > 0 && input[input.Length - 1] == '\n') input = input.Slice(0, input.Length - 1);
            return _ignoreCaseAscii ? WindowIgnoreCase(input) : Window(input);
        }
        return _ignoreCaseAscii
            ? (WindowIgnoreCase(input) || (input.Length > 0 && input[input.Length - 1] == '\n' && WindowIgnoreCase(input.Slice(0, input.Length - 1))))
            : (Window(input) || (input.Length > 0 && input[input.Length - 1] == '\n' && Window(input.Slice(0, input.Length - 1))));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AsciiCharEqualsIgnoreCase(char token, char value) =>
        token == value || ((uint)((token | 32) - 'a') <= 25 && (token | 32) == (value | 32));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Matches(ReadOnlySpan<char> input, in Segment segment, int position)
    {
        // H-020: an all-question segment needs only a bulk LF test, not token dispatch.
        if (segment.Anchor < 0) return _singleline || input.Slice(position, segment.Length).IndexOf('\n') < 0;
        if (segment.AnchorLength == segment.Length)
            return input.Slice(position, segment.Length).SequenceEqual(_pattern.AsSpan(segment.Offset, segment.Length));
        for (int i = 0; i < segment.Length; i++)
        {
            char token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == '?' ? !_singleline && value == '\n' : token != value) return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchesOutsideAnchor(ReadOnlySpan<char> input, in Segment segment, int position)
    {
        // IndexOf proved the complete literal anchor. Verify the surrounding
        // positions, including question marks that must reject interior LF.
        if (segment.QuestionsOnlyOutside)
        {
            if (_singleline) return true;
            for (int i = 0; i < segment.Anchor; i++)
                if (input[position + i] == '\n') return false;
            for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
                if (input[position + i] == '\n') return false;
            return true;
        }
        for (int i = 0; i < segment.Anchor; i++)
        {
            char token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == '?' ? !_singleline && value == '\n' : token != value) return false;
        }
        for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
        {
            char token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == '?' ? !_singleline && value == '\n' : token != value) return false;
        }
        return true;
    }

    private bool Window(ReadOnlySpan<char> input)
    {
        if (input.Length < _minimum) return false;
        Segment[] segments = _segments;
        int first = 0, last = segments.Length, position = 0, limit = input.Length;
        if (!_startsStar)
        {
            ref readonly Segment prefix = ref segments[first++];
            if (!Matches(input, in prefix, position)) return false;
            position += prefix.Length;
        }
        if (!_endsStar)
        {
            ref readonly Segment suffix = ref segments[--last];
            limit -= suffix.Length;
            if (limit < position || !Matches(input, in suffix, limit)) return false;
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
            // Rejected anchors advance monotonically; check each star-consumed
            // interval once, including the previous candidate when it is skipped.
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
                    if (Vector128.IsHardwareAccelerated && segment.Second >= 0 && max - candidate >= 7)
                    {
                        // H-048+: 16-lane AVX2 + 8-lane SSE2 dual-anchor SIMD scan with hoisted broadcasts.
                        ref ushort text = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
                        ushort anchorChar = segment.AnchorChar;
                        ushort secondChar = segment.SecondChar;
                        int next = candidate;
                        found = -1;
                        if (Vector256.IsHardwareAccelerated && max - next >= 15)
                        {
                            Vector256<ushort> va256 = Vector256.Create(anchorChar);
                            Vector256<ushort> vb256 = Vector256.Create(secondChar);
                            int anchorOff = segment.Anchor, secondOff = segment.Second;
                            while (max - next >= 15)
                            {
                                Vector256<ushort> a = Vector256.LoadUnsafe(ref text, (nuint)(next + anchorOff));
                                Vector256<ushort> b = Vector256.LoadUnsafe(ref text, (nuint)(next + secondOff));
                                uint bits = (Vector256.Equals(a, va256) & Vector256.Equals(b, vb256)).ExtractMostSignificantBits();
                                if (bits != 0) { found = next - candidate + BitOperations.TrailingZeroCount(bits); break; }
                                next += 16;
                            }
                        }
                        if (found < 0 && max - next >= 7)
                        {
                            Vector128<ushort> va128 = Vector128.Create(anchorChar);
                            Vector128<ushort> vb128 = Vector128.Create(secondChar);
                            int anchorOff = segment.Anchor, secondOff = segment.Second;
                            while (max - next >= 7)
                            {
                                Vector128<ushort> a = Vector128.LoadUnsafe(ref text, (nuint)(next + anchorOff));
                                Vector128<ushort> b = Vector128.LoadUnsafe(ref text, (nuint)(next + secondOff));
                                uint bits = (Vector128.Equals(a, va128) & Vector128.Equals(b, vb128)).ExtractMostSignificantBits();
                                if (bits != 0) { found = next - candidate + BitOperations.TrailingZeroCount(bits); break; }
                                next += 8;
                            }
                        }
                        if (found < 0)
                        {
                            int tail = input.Slice(next + segment.Anchor, max - next + segment.AnchorLength).IndexOf(segment.AnchorChar);
                            if (tail >= 0) found = next - candidate + tail;
                        }
                    }
                    else
#endif
                        found = segment.AnchorLength == 1
                            ? input.Slice(searchStart, searchLength).IndexOf(segment.AnchorChar)
                            : input.Slice(searchStart, searchLength).IndexOf(_pattern.AsSpan(segment.Offset + segment.Anchor, segment.AnchorLength));
                    if (found < 0) return false;
                    candidate += found;
                }
                if (!_singleline && candidate > checkedUntil && input.Slice(checkedUntil, candidate - checkedUntil).IndexOf('\n') >= 0) return false;
                checkedUntil = candidate;
                // A complete literal anchor has already been compared by IndexOf.
                if (segment.AnchorLength == segment.Length ||
                    ((segment.Second < 0 || input[candidate + segment.Second] == segment.SecondChar) &&
                     (segment.Anchor < 0 ? Matches(input, in segment, candidate) : MatchesOutsideAnchor(input, in segment, candidate)))) break;
                if (segment.Anchor < 0) return false;
                candidate++;
            }
            position = candidate + segment.Length;
        }
        return _singleline || limit <= position || input.Slice(position, limit - position).IndexOf('\n') < 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool WindowIgnoreCase(ReadOnlySpan<char> input)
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
                    int searchStart = candidate + segment.Anchor;
                    int searchLength = max - candidate + segment.AnchorLength;
                    int found = input.Slice(searchStart, searchLength).IndexOf(_pattern.AsSpan(segment.Offset + segment.Anchor, segment.AnchorLength), StringComparison.OrdinalIgnoreCase);
                    if (found < 0) return false;
                    candidate += found;
                }
                if (!_singleline && candidate > checkedUntil && input.Slice(checkedUntil, candidate - checkedUntil).IndexOf('\n') >= 0) return false;
                checkedUntil = candidate;
                if (segment.AnchorLength == segment.Length ||
                    ((segment.Second < 0 || AsciiCharEqualsIgnoreCase(segment.SecondChar, input[candidate + segment.Second])) &&
                     (segment.Anchor < 0 ? MatchesIgnoreCase(input, in segment, candidate) : MatchesOutsideAnchorIgnoreCase(input, in segment, candidate)))) break;
                if (segment.Anchor < 0) return false;
                candidate++;
            }
            position = candidate + segment.Length;
        }
        return _singleline || limit <= position || input.Slice(position, limit - position).IndexOf('\n') < 0;
    }

    private bool MatchesIgnoreCase(ReadOnlySpan<char> input, in Segment segment, int position)
    {
        if (segment.Anchor < 0) return _singleline || input.Slice(position, segment.Length).IndexOf('\n') < 0;
        if (segment.AnchorLength == segment.Length)
        {
#if NET10_0_OR_GREATER
            return Ascii.EqualsIgnoreCase(input.Slice(position, segment.Length), _pattern.AsSpan(segment.Offset, segment.Length));
#else
            return input.Slice(position, segment.Length).Equals(_pattern.AsSpan(segment.Offset, segment.Length), StringComparison.OrdinalIgnoreCase);
#endif
        }
        for (int i = 0; i < segment.Length; i++)
        {
            char token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == '?' ? !_singleline && value == '\n' : !AsciiCharEqualsIgnoreCase(token, value)) return false;
        }
        return true;
    }

    private bool MatchesOutsideAnchorIgnoreCase(ReadOnlySpan<char> input, in Segment segment, int position)
    {
        for (int i = 0; i < segment.Anchor; i++)
        {
            char token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == '?' ? !_singleline && value == '\n' : !AsciiCharEqualsIgnoreCase(token, value)) return false;
        }
        for (int i = segment.Anchor + segment.AnchorLength; i < segment.Length; i++)
        {
            char token = _pattern[segment.Offset + i], value = input[position + i];
            if (token == '?' ? !_singleline && value == '\n' : !AsciiCharEqualsIgnoreCase(token, value)) return false;
        }
        return true;
    }
}

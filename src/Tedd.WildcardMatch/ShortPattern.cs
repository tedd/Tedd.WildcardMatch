using System;
using System.Runtime.CompilerServices;
#if NET10_0_OR_GREATER
using System.Runtime.InteropServices;
#endif

namespace Tedd;

internal sealed partial class ShortPattern
{
    private readonly Entry[] _literals;
    private readonly ulong[]? _asciiMasks;
    private readonly ulong _stars, _questions, _accept;
    private readonly int _minimum;
    private readonly bool _singleline, _containsLf;
    private readonly struct Entry
    {
        internal readonly char Code;
        internal readonly ulong Mask;
        internal Entry(char code, ulong mask) { Code = code; Mask = mask; }
    }
    private ShortPattern(Entry[] literals, ulong[]? asciiMasks, ulong stars, ulong questions, ulong accept, int minimum, bool singleline, bool containsLf)
    { _literals = literals; _asciiMasks = asciiMasks; _stars = stars; _questions = questions; _accept = accept; _minimum = minimum; _singleline = singleline; _containsLf = containsLf; }

    internal static ShortPattern? Create(string pattern, bool singleline, bool knownHasStar = false, bool ignoreCaseAscii = false)
    {
        if (pattern.Length > 63 || (!knownHasStar && pattern.IndexOf('*') < 0)) return null;
        if (!ignoreCaseAscii)
        {
            var packed = CreatePacked(pattern, singleline);
            if (packed != null) return packed;
        }
        // H-055: bounded initialized scratch and collision-free low-bit buckets.
        // Exact Code verification handles arbitrary UTF-16, including NUL collisions.
        Span<char> codes = stackalloc char[63];
        Span<ulong> masks = stackalloc ulong[63];
        int count = 0, tokenIndex = 0, minimum = 0;
        ulong stars = 0, questions = 0;
        bool previousStar = false, containsLf = false;
        bool allAscii = true;
        foreach (char token in pattern)
        {
            if (token == '\n') containsLf = true;
            if (token == '*' && previousStar) continue;
            previousStar = token == '*';
            ulong bit = 1UL << tokenIndex++;
            if (token == '*') stars |= bit;
            else if (token == '?') { questions |= bit; minimum++; }
            else
            {
                minimum++;
                if (token >= 128) allAscii = false;
                int index = 0;
                while (index < count && codes[index] != token) index++;
                if (index == count) { codes[count] = token; masks[count++] = 0; }
                masks[index] |= bit;
            }
        }
        if (allAscii)
        {
            var ascii = new ulong[128];
            if (questions != 0) Array.Fill(ascii, questions);
            for (int i = 0; i < count; i++)
            {
                char c = codes[i];
                ulong m = masks[i];
                ascii[c] |= m;
                if (ignoreCaseAscii && (uint)((c | 32) - 'a') <= 25)
                    ascii[c ^ 32] |= m;
            }
            return new ShortPattern(Array.Empty<Entry>(), ascii, stars, questions, 1UL << tokenIndex, minimum, singleline, containsLf);
        }
        if (ignoreCaseAscii) return null;
        int size = 1;
        while (size <= 64)
        {
            bool collision = count > size;
            for (int i = 0; i < count && !collision; i++)
                for (int j = 0; j < i; j++)
                    if ((codes[i] & (size - 1)) == (codes[j] & (size - 1))) { collision = true; break; }
            if (!collision) break;
            size *= 2;
        }
        if (size > 64) return null;
        var entries = new Entry[size];
        for (int i = 0; i < count; i++) entries[codes[i] & (size - 1)] = new Entry(codes[i], masks[i]);
        return new ShortPattern(entries, null, stars, questions, 1UL << tokenIndex, minimum, singleline, containsLf);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsMatch(ReadOnlySpan<char> input)
    {
        if (_packedLength != 0) return MatchPacked(input);
        if (input.Length < _minimum) return false;
        if (!_singleline && !_containsLf)
        {
            // Without a literal LF, interior LF can only be consumed by a
            // wildcard. Reject it after acceptance, outside the recurrence.
            if (input.Length > 0 && input[input.Length - 1] == '\n') input = input.Slice(0, input.Length - 1);
            return MatchWithoutLineChecks(input) && input.IndexOf('\n') < 0;
        }
        ulong active = 1 | ((1 & _stars) << 1);
        ulong[]? ascii = _asciiMasks;
        for (int i = 0; i < input.Length; i++)
        {
            char value = input[i];
            if (i == input.Length - 1 && value == '\n' && (active & _accept) != 0) return true;
            bool canConsume = _singleline || value != '\n';
            ulong mask;
            if (ascii != null)
            {
                ulong m = value < 128 ? ascii[value] : _questions;
                mask = canConsume ? m : (m & ~_questions);
            }
            else
            {
                ref readonly Entry entry = ref _literals[value & (_literals.Length - 1)];
                ulong literals = entry.Code == value ? entry.Mask : 0;
                mask = literals | (canConsume ? _questions : 0);
            }
            active = ((active & mask) << 1) | (canConsume ? active & _stars : 0);
            // Consecutive stars were collapsed: one epsilon step closes every state.
            // At most 63 tokens leave bit 63 for acceptance; no shift by 64 occurs.
            active |= (active & _stars) << 1;
            if (active == 0) return false;
        }
        return (active & _accept) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchWithoutLineChecks(ReadOnlySpan<char> input)
    {
        ulong stars = _stars, questions = _questions;
        ulong active = 1 | ((1 & stars) << 1);
        ulong[]? ascii = _asciiMasks;
        if (ascii != null)
        {
#if NET10_0_OR_GREATER
            ref ulong asciiRef = ref MemoryMarshal.GetArrayDataReference(ascii);
            ref char textRef = ref MemoryMarshal.GetReference(input);
            nuint length = (nuint)input.Length;
            for (nuint i = 0; i < length; i++)
            {
                char value = Unsafe.Add(ref textRef, i);
                ulong mask = value < 128 ? Unsafe.Add(ref asciiRef, (nuint)value) : questions;
                active = ((active & mask) << 1) | (active & stars);
                active |= (active & stars) << 1;
                if (active == 0) return false;
            }
#else
            for (int i = 0; i < input.Length; i++)
            {
                char value = input[i];
                ulong mask = value < 128 ? ascii[value] : questions;
                active = ((active & mask) << 1) | (active & stars);
                active |= (active & stars) << 1;
                if (active == 0) return false;
            }
#endif
            return (active & _accept) != 0;
        }
        Entry[] table = _literals;
        int tableMask = table.Length - 1;
        for (int i = 0; i < input.Length; i++)
        {
            char value = input[i];
            ref readonly Entry entry = ref table[value & tableMask];
            ulong literals = entry.Code == value ? entry.Mask : 0;
            active = ((active & (literals | questions)) << 1) | (active & stars);
            active |= (active & stars) << 1;
            if (active == 0) return false;
        }
        return (active & _accept) != 0;
    }
}

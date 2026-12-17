using System;
using System.Runtime.CompilerServices;
#if NET10_0_OR_GREATER
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

internal sealed class FixedPattern
{
    private readonly string _pattern;
    private readonly bool _singleline, _ignoreCaseAscii;
    private readonly int _leadingQuestions;
#if NET10_0_OR_GREATER
    private const ulong Lf4 = 0x000A_000A_000A_000AUL;
    private const ulong Low15_4 = 0x7FFF_7FFF_7FFF_7FFFUL;
    private const uint Lf2 = 0x000A_000AU;
    private const uint Low15_2 = 0x7FFF_7FFFU;
    private readonly Vector128<ushort> _pattern0, _pattern1, _mask0, _mask1;
    private readonly ulong _swarPat0, _swarPat1, _swarMask0, _swarMask1, _swarQHigh0, _swarQHigh1;
    private readonly Block[]? _blocks;
    private readonly struct Block
    {
        internal readonly Vector256<ushort> Pattern, Mask;
        internal Block(Vector256<ushort> pattern, Vector256<ushort> mask) { Pattern = pattern; Mask = mask; }
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort GetLaneMask(char c, bool ignoreCaseAscii) =>
        c == '?' ? (ushort)0 : (ignoreCaseAscii && (uint)((c | 32) - 'a') <= 25) ? (ushort)0xFFDF : ushort.MaxValue;

    private FixedPattern(string pattern, bool singleline, bool ignoreCaseAscii = false)
    {
        _pattern = pattern;
        _singleline = singleline;
        _ignoreCaseAscii = ignoreCaseAscii;
        if (pattern.Length >= 32 && pattern[0] == '?' && pattern[1] == '?')
        {
            int run = 2;
            while (run < pattern.Length && pattern[run] == '?') run++;
            _leadingQuestions = run;
        }
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated && pattern.Length > 16 && pattern.Length <= 8192 && _leadingQuestions != pattern.Length)
        {
            int count = (pattern.Length + 15) / 16;
            _blocks = new Block[count];
            // H-054: one immutable array pairs masks with values; cap payload at 32 KiB.
            // Every lane is initialized and each overlapping tail load ends at Length.
            Span<ushort> mask = stackalloc ushort[16];
            ref ushort p = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(pattern.AsSpan()));
            for (int block = 0; block < count; block++)
            {
                int offset = Math.Min(block * 16, pattern.Length - 16);
                for (int lane = 0; lane < 16; lane++) mask[lane] = GetLaneMask(pattern[offset + lane], ignoreCaseAscii);
                _blocks[block] = new Block(Vector256.LoadUnsafe(ref p, (nuint)offset), Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(mask)));
            }
        }
        if (Vector128.IsHardwareAccelerated && pattern.Length >= 8 && pattern.Length <= 16)
        {
            Span<ushort> mask = stackalloc ushort[pattern.Length];
            for (int i = 0; i < mask.Length; i++) mask[i] = GetLaneMask(pattern[i], ignoreCaseAscii);
            ref ushort p = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(pattern.AsSpan()));
            _pattern0 = Vector128.LoadUnsafe(ref p);
            _pattern1 = Vector128.LoadUnsafe(ref p, (nuint)(pattern.Length - 8));
            _mask0 = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask));
            _mask1 = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(mask), (nuint)(pattern.Length - 8));
        }
        else if (BitConverter.IsLittleEndian && pattern.Length >= 4 && pattern.Length <= 7)
        {
            ref byte p = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(pattern.AsSpan()));
            _swarPat0 = Unsafe.ReadUnaligned<ulong>(ref p);
            _swarPat1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref p, (pattern.Length - 4) * 2));
            ulong m0 = 0, m1 = 0, q0 = 0, q1 = 0;
            for (int i = 0; i < 4; i++)
            {
                int shift = i * 16;
                char c0 = pattern[i];
                if (c0 == '?') q0 |= 0x8000UL << shift;
                else m0 |= (ulong)GetLaneMask(c0, ignoreCaseAscii) << shift;
                char c1 = pattern[pattern.Length - 4 + i];
                if (c1 == '?') q1 |= 0x8000UL << shift;
                else m1 |= (ulong)GetLaneMask(c1, ignoreCaseAscii) << shift;
            }
            _swarMask0 = m0; _swarMask1 = m1; _swarQHigh0 = q0; _swarQHigh1 = q1;
        }
        else if (BitConverter.IsLittleEndian && (pattern.Length == 2 || pattern.Length == 3))
        {
            ref byte p = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(pattern.AsSpan()));
            _swarPat0 = Unsafe.ReadUnaligned<uint>(ref p);
            _swarPat1 = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref p, (pattern.Length - 2) * 2));
            uint m0 = 0, m1 = 0, q0 = 0, q1 = 0;
            for (int i = 0; i < 2; i++)
            {
                int shift = i * 16;
                char c0 = pattern[i];
                if (c0 == '?') q0 |= 0x8000U << shift;
                else m0 |= (uint)GetLaneMask(c0, ignoreCaseAscii) << shift;
                char c1 = pattern[pattern.Length - 2 + i];
                if (c1 == '?') q1 |= 0x8000U << shift;
                else m1 |= (uint)GetLaneMask(c1, ignoreCaseAscii) << shift;
            }
            _swarMask0 = m0; _swarMask1 = m1; _swarQHigh0 = q0; _swarQHigh1 = q1;
        }
#endif
    }

    internal static FixedPattern CreateKnown(string pattern, bool singleline, bool ignoreCaseAscii = false) =>
        new FixedPattern(pattern, singleline, ignoreCaseAscii);

    internal static FixedPattern? Create(string pattern, bool singleline) =>
        pattern.IndexOf('*') < 0 && pattern.IndexOf('?') >= 0 ? new FixedPattern(pattern, singleline) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsMatch(ReadOnlySpan<char> input)
    {
        int length = _pattern.Length;
        if (input.Length != length && !(input.Length == length + 1 && input[length] == '\n')) return false;
#if NET10_0_OR_GREATER
        if (Vector256.IsHardwareAccelerated && _blocks != null)
        {
            // H-035: fuse literal mismatch and wildcard LF errors before reduction.
            // Only the logical input prefix is loaded; literal LF remains literal.
            ref ushort text = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
            for (int block = 0; block < _blocks!.Length; block++)
            {
                int offset = Math.Min(block * 16, length - 16);
                Vector256<ushort> a = Vector256.LoadUnsafe(ref text, (nuint)offset);
                ref readonly Block plan = ref _blocks[block];
                Vector256<ushort> mask = plan.Mask;
                Vector256<ushort> bad = (a ^ plan.Pattern) & mask;
                if (!_singleline) bad |= Vector256.Equals(a, Vector256.Create((ushort)'\n')) & ~mask;
                if (!Vector256.EqualsAll(bad, Vector256<ushort>.Zero)) return false;
            }
            return true;
        }
        if (Vector128.IsHardwareAccelerated && length >= 8 && length <= 16)
        {
            // H-035: fuse literal mismatch and wildcard LF errors before reduction.
            // Only the logical input prefix is loaded; literal LF remains literal.
            ref ushort text = ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(input));
            Vector128<ushort> a = Vector128.LoadUnsafe(ref text);
            Vector128<ushort> b = Vector128.LoadUnsafe(ref text, (nuint)(length - 8));
            Vector128<ushort> bad = ((a ^ _pattern0) & _mask0) | ((b ^ _pattern1) & _mask1);
            if (!_singleline)
            {
                Vector128<ushort> lf = Vector128.Create((ushort)'\n');
                bad |= (Vector128.Equals(a, lf) & ~_mask0) | (Vector128.Equals(b, lf) & ~_mask1);
            }
            return Vector128.EqualsAll(bad, Vector128<ushort>.Zero);
        }
        if (BitConverter.IsLittleEndian && length <= 7)
        {
            if (length >= 4)
            {
                ref byte text = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(input));
                ulong a = Unsafe.ReadUnaligned<ulong>(ref text);
                ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref text, (nuint)(length - 4) * 2));
                ulong bad = ((a ^ _swarPat0) & _swarMask0) | ((b ^ _swarPat1) & _swarMask1);
                if (!_singleline)
                {
                    ulong xa = a ^ Lf4, xb = b ^ Lf4;
                    ulong lfA = ~(((xa & Low15_4) + Low15_4) | xa) & _swarQHigh0;
                    ulong lfB = ~(((xb & Low15_4) + Low15_4) | xb) & _swarQHigh1;
                    bad |= lfA | lfB;
                }
                return bad == 0;
            }
            if (length >= 2)
            {
                ref byte text = ref Unsafe.As<char, byte>(ref MemoryMarshal.GetReference(input));
                uint a = Unsafe.ReadUnaligned<uint>(ref text);
                uint b = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref text, (nuint)(length - 2) * 2));
                uint bad = ((a ^ (uint)_swarPat0) & (uint)_swarMask0) | ((b ^ (uint)_swarPat1) & (uint)_swarMask1);
                if (!_singleline)
                {
                    uint xa = a ^ Lf2, xb = b ^ Lf2;
                    uint lfA = ~(((xa & Low15_2) + Low15_2) | xa) & (uint)_swarQHigh0;
                    uint lfB = ~(((xb & Low15_2) + Low15_2) | xb) & (uint)_swarQHigh1;
                    bad |= lfA | lfB;
                }
                return bad == 0;
            }
            return _singleline || input[0] != '\n';
        }
#endif
        // H-020 portable fallback also bounds the plan footprint for huge patterns.
        if (!_singleline && input.Slice(0, _leadingQuestions).IndexOf('\n') >= 0) return false;
        for (int i = _leadingQuestions; i < length; i++)
        {
            char token = _pattern[i];
            if (token == '?')
            {
                if (!_singleline && input[i] == '\n') return false;
            }
            else if (token != input[i] && (!_ignoreCaseAscii || (uint)((token | 32) - 'a') > 25 || (token | 32) != (input[i] | 32)))
                return false;
        }
        return true;
    }
}

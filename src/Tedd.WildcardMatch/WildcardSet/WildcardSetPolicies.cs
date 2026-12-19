using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET10_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Tedd;

/// <summary>
/// Generic value-type policy interfaces for JIT constant folding (works on netstandard2.1, net10.0, net11.0).
/// </summary>
internal interface IDirectionPolicy
{
    bool IsReversed { get; }
}

internal readonly struct ForwardDirection : IDirectionPolicy
{
    public bool IsReversed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => false;
    }
}

internal readonly struct ReverseDirection : IDirectionPolicy
{
    public bool IsReversed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => true;
    }
}

internal interface ICasePolicy
{
    byte Fold(byte value);
    bool SequenceEqual(ReadOnlySpan<byte> input, ReadOnlySpan<byte> normalizedPattern);
}

internal readonly struct OrdinalCasePolicy : ICasePolicy
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Fold(byte value) => value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SequenceEqual(ReadOnlySpan<byte> input, ReadOnlySpan<byte> normalizedPattern) =>
        input.SequenceEqual(normalizedPattern);
}

internal readonly struct AsciiIgnoreCasePolicy : ICasePolicy
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte Fold(byte value) => (uint)(value - 'A') <= 25u ? (byte)(value | 0x20) : value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SequenceEqual(ReadOnlySpan<byte> input, ReadOnlySpan<byte> normalizedPattern)
    {
        int len = input.Length;
        if (len != normalizedPattern.Length) return false;
#if NET10_0_OR_GREATER
        ref byte pIn = ref MemoryMarshal.GetReference(input);
        ref byte pPat = ref MemoryMarshal.GetReference(normalizedPattern);
        if (len >= 16)
        {
            Vector128<byte> vA = Vector128.Create((byte)'A');
            Vector128<byte> v25 = Vector128.Create((byte)25);
            Vector128<byte> v20 = Vector128.Create((byte)0x20);
            nuint i = 0;
            nuint last = (nuint)(len - 16);
            while (i < last)
            {
                Vector128<byte> v = Vector128.LoadUnsafe(ref pIn, i);
                Vector128<byte> sub = v - vA;
                Vector128<byte> folded = v | (Vector128.Equals(Vector128.Min(sub, v25), sub) & v20);
                if (folded != Vector128.LoadUnsafe(ref pPat, i))
                    return false;
                i += 16;
            }
            Vector128<byte> vt = Vector128.LoadUnsafe(ref pIn, last);
            Vector128<byte> subt = vt - vA;
            Vector128<byte> foldedt = vt | (Vector128.Equals(Vector128.Min(subt, v25), subt) & v20);
            return foldedt == Vector128.LoadUnsafe(ref pPat, last);
        }
        if (len >= 8)
        {
            if (ExactHashIndex.FoldAscii64(Unsafe.ReadUnaligned<ulong>(ref pIn)) != Unsafe.ReadUnaligned<ulong>(ref pPat))
                return false;
            nuint tail = (nuint)(len - 8);
            return ExactHashIndex.FoldAscii64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pIn, tail)))
                == Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pPat, tail));
        }
        if (len >= 4)
        {
            if (ExactHashIndex.FoldAscii32(Unsafe.ReadUnaligned<uint>(ref pIn)) != Unsafe.ReadUnaligned<uint>(ref pPat))
                return false;
            nuint tail = (nuint)(len - 4);
            return ExactHashIndex.FoldAscii32(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pIn, tail)))
                == Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref pPat, tail));
        }
        for (int i = 0; i < len; i++)
        {
            byte c = Unsafe.Add(ref pIn, (nuint)i);
            byte folded = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            if (folded != Unsafe.Add(ref pPat, (nuint)i)) return false;
        }
        return true;
#else
        for (int i = 0; i < len; i++)
        {
            byte c = input[i];
            byte folded = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            if (folded != normalizedPattern[i]) return false;
        }
        return true;
#endif
    }
}

internal interface ILinePolicy
{
    bool Singleline { get; }
}

internal readonly struct DefaultLinePolicy : ILinePolicy
{
    public bool Singleline
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => false;
    }
}

internal readonly struct SingleLinePolicy : ILinePolicy
{
    public bool Singleline
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => true;
    }
}

internal ref struct SpanMatchCollector
#if NET10_0_OR_GREATER
    : IWildcardMatchVisitor
#endif
{
    private readonly Span<int> _destination;
    internal int Count;

    internal SpanMatchCollector(Span<int> destination)
    {
        _destination = destination;
        Count = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(int patternId)
    {
        if (Count < _destination.Length)
            _destination[Count] = patternId;
        Count++;
    }

#if NET10_0_OR_GREATER
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Visit(int patternId)
    {
        if (Count < _destination.Length)
            _destination[Count] = patternId;
        Count++;
        return true;
    }
#endif
}

using System;
using System.Runtime.CompilerServices;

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
        if (input.Length != normalizedPattern.Length) return false;
        for (int i = 0; i < input.Length; i++)
        {
            byte c = input[i];
            byte folded = (uint)(c - 'A') <= 25u ? (byte)(c | 0x20) : c;
            if (folded != normalizedPattern[i]) return false;
        }
        return true;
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
}

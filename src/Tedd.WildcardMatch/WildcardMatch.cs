using System;
using System.Buffers;
#if NET10_0_OR_GREATER
using System.Text;
#endif
using System.Threading;
using System.Runtime.CompilerServices;

[assembly: CLSCompliant(true)]
namespace Tedd;

/// <summary>Matches literal UTF-16 characters, '*' and '?' without a regular expression engine.</summary>
public unsafe class WildcardMatch
{
    private readonly delegate* managed<WildcardMatch, string, bool> _stringMatch;
    private readonly ShortPattern? _packed;
    private readonly FixedPattern? _fixed;
    private readonly ShortPattern? _short;
    private readonly CompiledSegments? _segments;
    private readonly bool _fast;
    private readonly WildcardOptions _options;
    private readonly TimeSpan _timeout;
    private readonly int _caseBehavior;
    private readonly bool _literal;
    private readonly int _leadingQuestions;
    private readonly int _prefix = -1, _suffix = -1;
    private readonly string _matchPattern;
    private string? _wildcardRegex;
    private ByteMatcher? _byteMatcher;

    /// <summary>The original wildcard pattern.</summary>
    public string Wildcard { get; private set; }

    /// <summary>The equivalent anchored Regex pattern, generated lazily for inspection.</summary>
    public string WildcardRegex
    {
        get
        {
            string? value = Volatile.Read(ref _wildcardRegex);
            if (value != null) return value;
            value = InternalUtils.StringToWildcard(Wildcard);
            return Interlocked.CompareExchange(ref _wildcardRegex, value, null) ?? value;
        }
        private set => _wildcardRegex = value;
    }

    /// <summary>Matches using the calling thread's culture when ignoring case.</summary>
    public static bool IsMatch(string input, string wildcard, bool ignoreCase = false) =>
        IsMatch(input, wildcard, ignoreCase ? WildcardOptions.IgnoreCase : WildcardOptions.None);

    /// <summary>Matches without constructing a matcher or translating the pattern.</summary>
    public static bool IsMatch(string input, string wildcard, WildcardOptions options)
    {
        WildcardEngine.ValidatePattern(wildcard);
        WildcardEngine.ValidateOptions(options);
        string pattern = WildcardEngine.GetMatchingPattern(wildcard, options);
        if (((int)options & 0x803) == 0)
        {
            if (input is null) throw new ArgumentNullException(nameof(input));
            return DefaultWildcardEngine.IsMatch(input.AsSpan(), pattern.AsSpan(), (options & WildcardOptions.Singleline) != 0, WildcardEngine.IsLiteral(pattern));
        }
        return WildcardEngine.IsMatch(input, pattern, options, WildcardEngine.GetCaseBehavior(options),
            WildcardEngine.IsLiteral(pattern), WildcardEngine.InfiniteTimeout, wildcard);
    }

    /// <summary>Matches borrowed UTF-16 input and pattern slices without copying them.</summary>
    public static bool IsMatch(ReadOnlySpan<char> input, ReadOnlySpan<char> wildcard, bool ignoreCase = false) =>
        IsMatch(input, wildcard, ignoreCase ? WildcardOptions.IgnoreCase : WildcardOptions.None);

    /// <summary>Matches borrowed slices using the calling thread's case culture.</summary>
    /// <remarks>Default and empty spans are empty text. Neither span is retained.</remarks>
    public static bool IsMatch(ReadOnlySpan<char> input, ReadOnlySpan<char> wildcard, WildcardOptions options)
    {
        WildcardEngine.ValidateOptions(options);
        if (WildcardEngine.RequiresNormalization(wildcard, options))
            return MatchNormalized(input, wildcard, options);
        if (((int)options & 0x803) == 0)
            return DefaultWildcardEngine.IsMatch(input, wildcard, (options & WildcardOptions.Singleline) != 0, wildcard.IndexOfAny('*', '?') < 0);
        return WildcardEngine.IsMatch(input, wildcard, options, WildcardEngine.GetCaseBehavior(options),
            wildcard.IndexOfAny('*', '?') < 0, WildcardEngine.InfiniteTimeout, null);
    }

    /// <summary>Matches borrowed byte slices using the specified encoding (UTF-8 by default).</summary>
    public static bool IsMatch(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, bool ignoreCase = false, WildcardEncoding encoding = WildcardEncoding.Utf8) =>
        ByteWildcardEngine.IsMatchStatic(input, wildcard, ignoreCase ? WildcardOptions.IgnoreCase : WildcardOptions.None, encoding);

    /// <summary>Matches borrowed byte slices using the specified encoding.</summary>
    public static bool IsMatch(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardEncoding encoding) =>
        ByteWildcardEngine.IsMatchStatic(input, wildcard, WildcardOptions.None, encoding);

    /// <summary>Matches borrowed byte slices with explicit options and encoding (UTF-8 by default).</summary>
    public static bool IsMatch(ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options, WildcardEncoding encoding = WildcardEncoding.Utf8) =>
        ByteWildcardEngine.IsMatchStatic(input, wildcard, options, encoding);

    private static bool MatchNormalized(ReadOnlySpan<char> input, ReadOnlySpan<char> wildcard, WildcardOptions options)
    {
        // .NET 11 x-mode ignores VT. Bound stack use to 512 bytes; larger
        // patterns borrow pooled storage and expose only the initialized prefix.
        char[]? rented = null;
        Span<char> normalized = wildcard.Length <= 256 ? stackalloc char[wildcard.Length] :
            (rented = ArrayPool<char>.Shared.Rent(wildcard.Length)).AsSpan(0, wildcard.Length);
        try
        {
            int length = 0;
            foreach (char token in wildcard)
                if (token != '\v') normalized[length++] = token;
            ReadOnlySpan<char> pattern = normalized.Slice(0, length);
            return WildcardEngine.IsMatch(input, pattern, options, WildcardEngine.GetCaseBehavior(options),
                pattern.IndexOfAny('*', '?') < 0, WildcardEngine.InfiniteTimeout, null);
        }
        finally
        {
            if (rented != null) ArrayPool<char>.Shared.Return(rented);
        }
    }

    /// <summary>Creates a reusable, thread-safe matcher.</summary>
    public WildcardMatch(string wildcard) : this(wildcard, WildcardOptions.None, WildcardEngine.InfiniteTimeout) { }

    /// <summary>Creates a matcher that captures the construction-time case culture.</summary>
    public WildcardMatch(string wildcard, WildcardOptions options) : this(wildcard, options, WildcardEngine.InfiniteTimeout) { }

    /// <summary>Creates a reusable matcher with an owned copy of the pattern slice.</summary>
    public WildcardMatch(ReadOnlySpan<char> wildcard) : this(wildcard.ToString()) { }

    /// <summary>Copies the pattern slice and captures the construction-time case culture.</summary>
    public WildcardMatch(ReadOnlySpan<char> wildcard, WildcardOptions options) : this(wildcard.ToString(), options) { }

    /// <summary>Copies the pattern slice and configures a cooperative per-call timeout.</summary>
    public WildcardMatch(ReadOnlySpan<char> wildcard, WildcardOptions options, TimeSpan timeout) : this(wildcard.ToString(), options, timeout) { }

    /// <summary>Creates a reusable matcher from an encoded byte pattern slice (UTF-8 by default).</summary>
    public WildcardMatch(ReadOnlySpan<byte> wildcard, WildcardEncoding encoding = WildcardEncoding.Utf8)
        : this(ByteWildcardEngine.DecodePattern(wildcard, encoding), WildcardOptions.None, WildcardEngine.InfiniteTimeout) { }

    /// <summary>Creates a reusable matcher from an encoded byte pattern slice with explicit options (UTF-8 by default).</summary>
    public WildcardMatch(ReadOnlySpan<byte> wildcard, WildcardOptions options, WildcardEncoding encoding = WildcardEncoding.Utf8)
        : this(ByteWildcardEngine.DecodePattern(wildcard, encoding), options, WildcardEngine.InfiniteTimeout) { }

    /// <summary>Creates a reusable matcher from an encoded byte pattern slice with explicit options and cooperative timeout (UTF-8 by default).</summary>
    public WildcardMatch(ReadOnlySpan<byte> wildcard, WildcardOptions options, TimeSpan timeout, WildcardEncoding encoding = WildcardEncoding.Utf8)
        : this(ByteWildcardEngine.DecodePattern(wildcard, encoding), options, timeout) { }

    /// <summary>Creates a matcher with a cooperative per-call timeout.</summary>
    /// <remarks>Compiled and RightToLeft preserve Boolean results without changing execution strategy.</remarks>
    public WildcardMatch(string wildcard, WildcardOptions options, TimeSpan timeout)
    {
        WildcardEngine.ValidatePattern(wildcard);
        WildcardEngine.ValidateOptions(options);
        WildcardEngine.ValidateTimeout(timeout);
        Wildcard = wildcard;
        _options = options;
        _timeout = timeout;
        _caseBehavior = WildcardEngine.GetCaseBehavior(options);
        _matchPattern = WildcardEngine.GetMatchingPattern(wildcard, options);
        int firstWild = _matchPattern.AsSpan().IndexOfAny('*', '?');
        _literal = firstWild < 0;
        _fast = _caseBehavior == 0 && timeout == WildcardEngine.InfiniteTimeout && ((int)options & 0x802) == 0;
        bool hasStar = false;
        // H-035/H-054/H-055/H-057: immutable pattern plans; never cache inputs.
        if (!_literal)
        {
            hasStar = _matchPattern[firstWild] == '*' || _matchPattern.AsSpan(firstWild + 1).IndexOf('*') >= 0;
            if (_fast)
            {
                bool singleline = (options & WildcardOptions.Singleline) != 0;
                if (!hasStar)
                    _fixed = FixedPattern.CreateKnown(_matchPattern, singleline);
                else
                {
                    _short = ShortPattern.Create(_matchPattern, singleline, knownHasStar: true);
                    _segments = CompiledSegments.Create(_matchPattern, singleline, knownHasStar: true);
                }
            }
        }
        // H-020: the normalized pattern is immutable; prepare the question run
        // once so reusable matches pay only the input bounds/newline check.
        if (!_literal && _matchPattern.Length >= 32 && _matchPattern[0] == '?' && _matchPattern[1] == '?')
        {
            int length = 2;
            while (length < _matchPattern.Length && _matchPattern[length] == '?') length++;
            _leadingQuestions = length;
        }
        // H-016: capture fixed-run offsets once without copying the pattern.
        // Static calls compute them locally. See Research/2026-10-02 wildcard-engine-1.
        if (!_literal && _caseBehavior == 0 && _matchPattern.Length >= 32 && ((int)options & 0x802) == 0)
        {
            _prefix = firstWild;
            _suffix = WildcardEngine.GetSuffix(_matchPattern);
        }
        _packed = _short != null && _short.IsPacked ? _short : null;
        // Bind the fallback once; common direct paths remain visible to callers
        // that inline IsMatch, without inlining the full option engine.
#if NET10_0_OR_GREATER
        bool asciiIgnoreCase = (_caseBehavior == 1 || _caseBehavior == 2)
            && timeout == WildcardEngine.InfiniteTimeout && ((int)options & 0x802) == 0
            && Ascii.IsValid(_matchPattern.AsSpan());
        bool asciiIgnoreCaseLiteral = asciiIgnoreCase && _literal;
        if (asciiIgnoreCase && !_literal)
        {
            bool singleline = (options & WildcardOptions.Singleline) != 0;
            if (!hasStar)
                _fixed = FixedPattern.CreateKnown(_matchPattern, singleline, ignoreCaseAscii: true);
            else
            {
                _short = ShortPattern.Create(_matchPattern, singleline, knownHasStar: true, ignoreCaseAscii: true);
                _segments = CompiledSegments.Create(_matchPattern, singleline, ignoreCaseAscii: true, knownHasStar: true);
            }
        }
#else
        bool asciiIgnoreCaseLiteral = false;
#endif
        _stringMatch = !_fast ? (asciiIgnoreCaseLiteral ? &MatchAsciiIgnoreCaseLiteralString
            : _fixed != null ? &MatchAsciiIgnoreCaseFixedString
            : _short != null ? &MatchAsciiIgnoreCaseShortString
            : _segments != null ? &MatchAsciiIgnoreCaseSegmentsString : &MatchSlowString)
            : _literal ? &MatchLiteralString
            : _fixed != null ? &MatchFixedString
            : _short != null ? (_short.IsPacked ? &MatchPackedString : &MatchShortString)
            : _segments != null ? &MatchSegmentsString : &MatchGeneralString;
    }

    /// <summary>Matches using call-local state; concurrent calls may reuse this instance.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(string input)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        if (_fast)
        {
            if (_literal) return DefaultWildcardEngine.IsMatch(input.AsSpan(), _matchPattern.AsSpan(), false, true);
            if (_fixed != null) return _fixed.IsMatch(input.AsSpan());
            if (input.Length <= 32 && _packed != null) return _packed.MatchPacked(input.AsSpan());
        }
        return _stringMatch(this, input);
    }

    private static bool MatchLiteralString(WildcardMatch matcher, string input)
    {
        string pattern = matcher._matchPattern;
        if (input.Length == pattern.Length) return string.Equals(input, pattern, StringComparison.Ordinal);
        return input.Length == pattern.Length + 1 && input[pattern.Length] == '\n'
            && input.AsSpan(0, pattern.Length).SequenceEqual(pattern.AsSpan());
    }
    private static bool MatchFixedString(WildcardMatch matcher, string input) => matcher._fixed!.IsMatch(input.AsSpan());
    // Packed shapes always have a segment plan for inputs beyond the short cap.
    private static bool MatchPackedString(WildcardMatch matcher, string input) => input.Length <= 32
        ? matcher._short!.MatchPacked(input.AsSpan()) : MatchSegmentsString(matcher, input);
    private static bool MatchShortString(WildcardMatch matcher, string input) => input.Length <= 32
        ? matcher._short!.IsMatch(input.AsSpan()) : matcher.MatchFast(input.AsSpan());
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool MatchSegmentsString(WildcardMatch matcher, string input) => matcher._segments!.IsMatch(input.AsSpan());
    private static bool MatchGeneralString(WildcardMatch matcher, string input) => DefaultWildcardEngine.IsMatch(input.AsSpan(),
        matcher._matchPattern.AsSpan(), (matcher._options & WildcardOptions.Singleline) != 0, false, matcher._prefix, matcher._suffix);
    private static bool MatchSlowString(WildcardMatch matcher, string input) => WildcardEngine.IsMatch(input, matcher._matchPattern,
        matcher._options, matcher._caseBehavior, matcher._literal, matcher._timeout, matcher.Wildcard,
        matcher._prefix, matcher._suffix, matcher._leadingQuestions);

#if NET10_0_OR_GREATER
    private static bool MatchAsciiIgnoreCaseLiteralString(WildcardMatch matcher, string input)
    {
        string pattern = matcher._matchPattern;
        int length = pattern.Length;
        uint diff = (uint)(input.Length - length);
        if (diff != 0 && (diff != 1 || input[length] != '\n')) return false;
        ReadOnlySpan<char> inputSpan = input.AsSpan(0, length);
        if (Ascii.EqualsIgnoreCase(inputSpan, pattern.AsSpan())) return true;
        if (Ascii.IsValid(inputSpan)) return false;
        return MatchSlowString(matcher, input);
    }

    private static bool MatchAsciiIgnoreCaseFixedString(WildcardMatch matcher, string input)
    {
        ReadOnlySpan<char> span = input.AsSpan();
        if (matcher._fixed!.IsMatch(span)) return true;
        return Ascii.IsValid(span) ? false : MatchSlowString(matcher, input);
    }

    private static bool MatchAsciiIgnoreCaseShortString(WildcardMatch matcher, string input)
    {
        ReadOnlySpan<char> span = input.AsSpan();
        if (!Ascii.IsValid(span)) return MatchSlowString(matcher, input);
        if (input.Length <= 32) return matcher._short!.IsMatch(span);
        return matcher._segments != null ? matcher._segments.IsMatch(span) : MatchSlowString(matcher, input);
    }

    private static bool MatchAsciiIgnoreCaseSegmentsString(WildcardMatch matcher, string input)
    {
        ReadOnlySpan<char> span = input.AsSpan();
        return Ascii.IsValid(span) ? matcher._segments!.IsMatch(span) : MatchSlowString(matcher, input);
    }
#else
    private static bool MatchAsciiIgnoreCaseLiteralString(WildcardMatch matcher, string input) => MatchSlowString(matcher, input);
    private static bool MatchAsciiIgnoreCaseFixedString(WildcardMatch matcher, string input) => MatchSlowString(matcher, input);
    private static bool MatchAsciiIgnoreCaseShortString(WildcardMatch matcher, string input) => MatchSlowString(matcher, input);
    private static bool MatchAsciiIgnoreCaseSegmentsString(WildcardMatch matcher, string input) => MatchSlowString(matcher, input);
#endif

    /// <summary>Matches a borrowed input slice without copying or retaining it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<char> input)
    {
        if (_fast) return MatchFast(input);
#if NET10_0_OR_GREATER
        if (_fixed != null)
        {
            if (_fixed.IsMatch(input)) return true;
            if (Ascii.IsValid(input)) return false;
        }
        else if ((_short != null || _segments != null) && Ascii.IsValid(input))
        {
            if (_short != null && input.Length <= 32) return _short.IsMatch(input);
            if (_segments != null) return _segments.IsMatch(input);
        }
#endif
        return WildcardEngine.IsMatch(input, _matchPattern.AsSpan(), _options, _caseBehavior, _literal, _timeout,
            Wildcard, _prefix, _suffix, _leadingQuestions);
    }

    /// <summary>Matches a borrowed byte slice using the specified encoding (UTF-8 by default).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMatch(ReadOnlySpan<byte> input, WildcardEncoding encoding = WildcardEncoding.Utf8)
    {
        if ((uint)encoding <= (uint)WildcardEncoding.Ascii)
            return GetByteMatcher().IsMatch(this, input, encoding);
        if (encoding == WildcardEncoding.Utf16)
            return ByteWildcardEngine.MatchUtf16Instance(this, input);
        if (encoding == WildcardEncoding.Utf16BigEndian)
            return ByteWildcardEngine.MatchUtf16BigEndianInstance(this, input);
        return ByteWildcardEngine.ThrowInvalidEncoding(encoding);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ByteMatcher GetByteMatcher() => Volatile.Read(ref _byteMatcher) ?? InitializeByteMatcher();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ByteMatcher InitializeByteMatcher()
    {
        var created = new ByteMatcher(_matchPattern, _options, _caseBehavior, _timeout);
        return Interlocked.CompareExchange(ref _byteMatcher, created, null) ?? created;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MatchFast(ReadOnlySpan<char> input)
    {
        if (_literal)
        {
            ReadOnlySpan<char> pattern = _matchPattern.AsSpan();
            if (input.Length == pattern.Length) return input.SequenceEqual(pattern);
            return input.Length == pattern.Length + 1 && input[pattern.Length] == '\n' && input.Slice(0, pattern.Length).SequenceEqual(pattern);
        }
        if (_fixed != null) return _fixed.IsMatch(input);
        if (input.Length <= 32)
        {
            if (_packed != null) return _packed.MatchPacked(input);
            if (_short != null) return _short.IsMatch(input);
        }
        if (_segments != null) return _segments.IsMatch(input);
        return DefaultWildcardEngine.IsMatch(input, _matchPattern.AsSpan(), (_options & WildcardOptions.Singleline) != 0, false, _prefix, _suffix);
    }
}

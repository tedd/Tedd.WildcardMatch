using System.Runtime.CompilerServices;

using System;

namespace Tedd;

    public static class WildcardMatchExtensions
    {
        /// <summary>
        /// Check if wildcard string matches input string.
        /// </summary>
        /// <param name="input">The string to search.</param>
        /// <param name="wildcard">The wildcard pattern to search for.</param>
        /// <param name="ignoreCase">Ignore casing.</param>
        /// <returns>True if wildcard pattern matches input string.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsWildcardMatch(this string input, string wildcard, bool ignoreCase = false) => WildcardMatch.IsMatch(input, wildcard, ignoreCase);

        /// <summary>Matches borrowed input and pattern slices without copying them.</summary>
        public static bool IsWildcardMatch(this ReadOnlySpan<char> input, ReadOnlySpan<char> wildcard, bool ignoreCase = false) => WildcardMatch.IsMatch(input, wildcard, ignoreCase);

        /// <summary>Matches borrowed slices with explicit matching options.</summary>
        public static bool IsWildcardMatch(this ReadOnlySpan<char> input, ReadOnlySpan<char> wildcard, WildcardOptions options) => WildcardMatch.IsMatch(input, wildcard, options);

        /// <summary>Matches a mutable input slice without changing its contents.</summary>
        public static bool IsWildcardMatch(this Span<char> input, ReadOnlySpan<char> wildcard, bool ignoreCase = false) => WildcardMatch.IsMatch(input, wildcard, ignoreCase);

        /// <summary>Matches a mutable input slice with explicit matching options.</summary>
        public static bool IsWildcardMatch(this Span<char> input, ReadOnlySpan<char> wildcard, WildcardOptions options) => WildcardMatch.IsMatch(input, wildcard, options);

        /// <summary>Matches borrowed byte slices using the specified encoding (UTF-8 by default).</summary>
        public static bool IsWildcardMatch(this ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, bool ignoreCase = false, WildcardEncoding encoding = WildcardEncoding.Utf8) =>
            WildcardMatch.IsMatch(input, wildcard, ignoreCase, encoding);

        /// <summary>Matches borrowed byte slices using the specified encoding.</summary>
        public static bool IsWildcardMatch(this ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardEncoding encoding) =>
            WildcardMatch.IsMatch(input, wildcard, encoding);

        /// <summary>Matches borrowed byte slices with explicit matching options and encoding (UTF-8 by default).</summary>
        public static bool IsWildcardMatch(this ReadOnlySpan<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options, WildcardEncoding encoding = WildcardEncoding.Utf8) =>
            WildcardMatch.IsMatch(input, wildcard, options, encoding);

        /// <summary>Matches a mutable byte slice without changing its contents (UTF-8 by default).</summary>
        public static bool IsWildcardMatch(this Span<byte> input, ReadOnlySpan<byte> wildcard, bool ignoreCase = false, WildcardEncoding encoding = WildcardEncoding.Utf8) =>
            WildcardMatch.IsMatch(input, wildcard, ignoreCase, encoding);

        /// <summary>Matches a mutable byte slice using the specified encoding.</summary>
        public static bool IsWildcardMatch(this Span<byte> input, ReadOnlySpan<byte> wildcard, WildcardEncoding encoding) =>
            WildcardMatch.IsMatch(input, wildcard, encoding);

        /// <summary>Matches a mutable byte slice with explicit matching options and encoding (UTF-8 by default).</summary>
        public static bool IsWildcardMatch(this Span<byte> input, ReadOnlySpan<byte> wildcard, WildcardOptions options, WildcardEncoding encoding = WildcardEncoding.Utf8) =>
            WildcardMatch.IsMatch(input, wildcard, options, encoding);

        /// <summary>Matches using the Regex-backed engine.</summary>
        public static bool IsWildcardMatchRegex(this string input, string wildcard, bool ignoreCase = false) => WildcardMatchRegex.IsMatch(input, wildcard, ignoreCase);
    }

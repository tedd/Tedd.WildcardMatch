using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace Tedd.WildcardMatchTests;

public class ByteSpanTest
{
    private static byte[] Encode(string text, WildcardEncoding encoding) => encoding switch
    {
        WildcardEncoding.Utf8 => Encoding.UTF8.GetBytes(text),
        WildcardEncoding.Ascii => text.Select(c => (byte)c).ToArray(),
        WildcardEncoding.Utf16 => Encoding.Unicode.GetBytes(text),
        WildcardEncoding.Utf16BigEndian => Encoding.BigEndianUnicode.GetBytes(text),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    [Fact]
    public void UnicodeIsAliasForUtf16()
    {
        Assert.Equal(WildcardEncoding.Utf16, WildcardEncoding.Unicode);
        Assert.Equal((int)WildcardEncoding.Utf16, (int)WildcardEncoding.Unicode);
    }

    [Fact]
    public void DefaultEncodingIsUtf8()
    {
        byte[] input = Encoding.UTF8.GetBytes("café-æøå-😀.txt");
        byte[] pattern = Encoding.UTF8.GetBytes("café-???-?.txt");

        Assert.True(WildcardMatch.IsMatch(input, pattern));
        Assert.True(WildcardMatch.IsMatch(input.AsSpan(), pattern.AsSpan(), ignoreCase: false));
        Assert.True(WildcardMatch.IsMatch(input.AsSpan(), pattern.AsSpan(), WildcardOptions.None));
        Assert.True(input.AsSpan().IsWildcardMatch(pattern));
        Assert.True(((ReadOnlySpan<byte>)input).IsWildcardMatch(pattern));

        var matcher = new WildcardMatch(pattern);
        Assert.Equal("café-???-?.txt", matcher.Wildcard);
        Assert.True(matcher.IsMatch(input));

        // Same bytes interpreted as ASCII should NOT match because UTF-8 multi-byte chars are multiple bytes.
        Assert.False(WildcardMatch.IsMatch(input, pattern, WildcardEncoding.Ascii));
        Assert.False(matcher.IsMatch(input, WildcardEncoding.Ascii));
    }

    [Theory]
    [InlineData(WildcardEncoding.Utf8)]
    [InlineData(WildcardEncoding.Ascii)]
    [InlineData(WildcardEncoding.Utf16)]
    [InlineData(WildcardEncoding.Utf16BigEndian)]
    public void DefaultAndEmptyByteSpansMatchEmptyText(WildcardEncoding encoding)
    {
        byte[] stars = Encode("***", encoding);
        byte[] q = Encode("?", encoding);
        byte[] x = Encode("x", encoding);

        Assert.True(WildcardMatch.IsMatch(default(ReadOnlySpan<byte>), default(ReadOnlySpan<byte>), encoding));
        Assert.True(new WildcardMatch(ReadOnlySpan<byte>.Empty, encoding).IsMatch(ReadOnlySpan<byte>.Empty, encoding));
        Assert.True(WildcardMatch.IsMatch(ReadOnlySpan<byte>.Empty, stars, encoding));
        Assert.False(WildcardMatch.IsMatch(ReadOnlySpan<byte>.Empty, q, encoding));
        Assert.False(WildcardMatch.IsMatch(x, ReadOnlySpan<byte>.Empty, encoding));
        Assert.True(ReadOnlySpan<byte>.Empty.IsWildcardMatch(stars, encoding));
        Assert.True(Span<byte>.Empty.IsWildcardMatch(stars, encoding));
    }

    [Fact]
    public void InvalidEncodingOptionsAndTimeoutsThrow()
    {
        byte[] a = "a"u8.ToArray();
        byte[] star = "*"u8.ToArray();
        var badEncoding = (WildcardEncoding)99;
        var negEncoding = (WildcardEncoding)(-1);

        Assert.Throws<ArgumentOutOfRangeException>(() => WildcardMatch.IsMatch(a, star, badEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => WildcardMatch.IsMatch(a, star, negEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => WildcardMatch.IsMatch(a, star, true, badEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => WildcardMatch.IsMatch(a, star, WildcardOptions.None, badEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch(star, badEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch(star, WildcardOptions.None, badEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch(star, WildcardOptions.None, TimeSpan.FromSeconds(1), badEncoding));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch("*").IsMatch(a, badEncoding));

        Assert.Throws<ArgumentOutOfRangeException>(() => WildcardMatch.IsMatch(a, star, (WildcardOptions)(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch(star, (WildcardOptions)(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch(star, WildcardOptions.None, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardMatch(star, WildcardOptions.None, TimeSpan.FromMilliseconds(-2)));
    }

    [Theory]
    [InlineData(WildcardEncoding.Utf8)]
    [InlineData(WildcardEncoding.Ascii)]
    [InlineData(WildcardEncoding.Utf16)]
    [InlineData(WildcardEncoding.Utf16BigEndian)]
    public void AllOverloadsAgreeOnStandardAsciiPatterns(WildcardEncoding encoding)
    {
        (string input, string pattern, WildcardOptions options, bool expected)[] cases =
        {
            ("report-01.txt", "report-??.txt", WildcardOptions.None, true),
            ("report-01.txt", "report-?.txt", WildcardOptions.None, false),
            ("REPORT-01.TXT", "report-??.txt", WildcardOptions.None, false),
            ("REPORT-01.TXT", "report-??.txt", WildcardOptions.IgnoreCase, true),
            ("REPORT-01.TXT", "report-??.txt", WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant, true),
            ("hello\nworld", "hello*world", WildcardOptions.None, false),
            ("hello\nworld", "hello*world", WildcardOptions.Singleline, true),
            ("hello\nworld", "hello?world", WildcardOptions.None, false),
            ("hello\nworld", "hello?world", WildcardOptions.Singleline, true),
            ("report-01.txt\n", "report-??.txt", WildcardOptions.None, true),
            ("report-01.txt\n\n", "report-??.txt", WildcardOptions.None, false),
            ("report-01.txt\n", "report-01.txt", WildcardOptions.None, true),
            ("REPORT-01.TXT\n", "report-01.txt", WildcardOptions.IgnoreCase, true),
            ("alpha_middle_beta12_tail_omega", "*alpha*beta??*omega*", WildcardOptions.None, true),
            ("ALPHA_middle_BETA12_tail_OMEGA", "*alpha*beta??*omega*", WildcardOptions.IgnoreCase, true),
            ("abcde", "*a?c*e*", WildcardOptions.None, true),
            ("a\nce", "*a?c*e*", WildcardOptions.None, false),
            ("a\nce", "*a?c*e*", WildcardOptions.Singleline, true),
            ("a\0b", "a?b", WildcardOptions.None, true),
            ("a\0b", "a\0b", WildcardOptions.None, true),
        };

        foreach (var (inputStr, patternStr, options, expected) in cases)
        {
            byte[] input = Encode(inputStr, encoding);
            byte[] pattern = Encode(patternStr, encoding);
            Span<byte> mutableInput = input.ToArray();
            byte[] snapshot = input.ToArray();

            Assert.Equal(expected, WildcardMatch.IsMatch(input, pattern, options, encoding));
            Assert.Equal(expected, mutableInput.IsWildcardMatch(pattern, options, encoding));
            Assert.Equal(expected, ((ReadOnlySpan<byte>)input).IsWildcardMatch(pattern, options, encoding));
            if (options == WildcardOptions.None)
            {
                Assert.Equal(expected, WildcardMatch.IsMatch(input, pattern, encoding));
                Assert.Equal(expected, WildcardMatch.IsMatch(input, pattern, false, encoding));
                Assert.Equal(expected, mutableInput.IsWildcardMatch(pattern, encoding));
                Assert.Equal(expected, ((ReadOnlySpan<byte>)input).IsWildcardMatch(pattern, encoding));
            }
            if (options == WildcardOptions.IgnoreCase)
            {
                Assert.Equal(expected, WildcardMatch.IsMatch(input, pattern, true, encoding));
                Assert.Equal(expected, mutableInput.IsWildcardMatch(pattern, true, encoding));
            }

            var fromBytes = new WildcardMatch(pattern, options, encoding);
            var fromString = new WildcardMatch(patternStr, options);
            Assert.Equal(expected, fromBytes.IsMatch(input, encoding));
            Assert.Equal(expected, fromString.IsMatch(input, encoding));
            Assert.Equal(snapshot, mutableInput.ToArray());
        }
    }

    [Fact]
    public void AsciiHighBitBytesMatchExactlyWithoutBecomingWildcards()
    {
        byte[] input = { 0x41, 0x80, 0xFF, 0x42 };
        byte[] exactPattern = { 0x41, 0x80, 0xFF, 0x42 };
        byte[] wrongPattern = { 0x41, 0x81, 0xFF, 0x42 };
        byte[] qPattern = { 0x41, (byte)'?', (byte)'?', 0x42 };
        byte[] starPattern = { 0x41, (byte)'*', 0x42 };

        Assert.True(WildcardMatch.IsMatch(input, exactPattern, WildcardEncoding.Ascii));
        Assert.False(WildcardMatch.IsMatch(input, wrongPattern, WildcardEncoding.Ascii));
        Assert.True(WildcardMatch.IsMatch(input, qPattern, WildcardEncoding.Ascii));
        Assert.True(WildcardMatch.IsMatch(input, starPattern, WildcardEncoding.Ascii));
        Assert.True(WildcardMatch.IsMatch(input, new byte[] { (byte)'a', 0x80, 0xFF, (byte)'b' }, true, WildcardEncoding.Ascii));

        var matcher = new WildcardMatch(exactPattern, WildcardEncoding.Ascii);
        Assert.True(matcher.IsMatch(input, WildcardEncoding.Ascii));
        Assert.False(matcher.IsMatch(wrongPattern, WildcardEncoding.Ascii));

        // A matcher with a literal > 0xFF cannot match any single-byte ASCII input.
        var euroMatcher = new WildcardMatch("€");
        Assert.False(euroMatcher.IsMatch(new byte[] { 0x80 }, WildcardEncoding.Ascii));
        Assert.False(euroMatcher.IsMatch(Encoding.UTF8.GetBytes("€"), WildcardEncoding.Ascii));
        Assert.True(euroMatcher.IsMatch(Encoding.UTF8.GetBytes("€"), WildcardEncoding.Utf8));
    }

    [Fact]
    public void Utf8MultiByteBmpAndAstralCharactersMatchByScalar()
    {
        // 2-byte UTF-8: é (C3 A9), Æ/æ (C3 86 / C3 A6)
        Assert.True(WildcardMatch.IsMatch("café"u8, "caf?"u8));
        Assert.False(WildcardMatch.IsMatch("café"u8, "caf??"u8));
        Assert.True(WildcardMatch.IsMatch("ÆØÅ"u8, "æøå"u8, ignoreCase: true));
        Assert.True(WildcardMatch.IsMatch("ÆØÅ"u8, "*ø*"u8, ignoreCase: true));
        Assert.False(WildcardMatch.IsMatch("ÆØÅ"u8, "æøå"u8, ignoreCase: false));

        // 3-byte UTF-8: € (E2 82 AC), 日本語
        Assert.True(WildcardMatch.IsMatch("price:100€"u8, "price:100?"u8));
        Assert.True(WildcardMatch.IsMatch("日本語テスト"u8, "???テスト"u8));
        Assert.True(WildcardMatch.IsMatch("日本語テスト"u8, "*語*"u8));
        Assert.False(WildcardMatch.IsMatch("日本語"u8, "??"u8));

        // 4-byte UTF-8: 😀 (F0 9F 98 80) is 1 Unicode scalar (Rune)
        Assert.True(WildcardMatch.IsMatch("a😀b"u8, "a?b"u8));
        Assert.False(WildcardMatch.IsMatch("a😀b"u8, "a??b"u8));
        Assert.True(WildcardMatch.IsMatch("a😀b"u8, "*😀*"u8));
        Assert.True(new WildcardMatch("a?b"u8).IsMatch("a😀b"u8));

        // Case-insensitive star + multi-byte
        Assert.True(WildcardMatch.IsMatch("hello Σ world"u8, "*σ*"u8, ignoreCase: true));
        Assert.True(new WildcardMatch("*σ*"u8, WildcardOptions.IgnoreCase).IsMatch("hello Σ world"u8));
    }

    [Fact]
    public void Utf8InvalidByteSequencesAreHandledSafely()
    {
        byte[][] invalidInputs =
        {
            new byte[] { 0x80 },                         // lone continuation
            new byte[] { 0xC0, 0xAF },                   // overlong '/'
            new byte[] { 0xE0, 0x80, 0xAF },             // overlong 3-byte
            new byte[] { 0xED, 0xA0, 0x80 },             // UTF-16 surrogate in UTF-8
            new byte[] { 0xF0, 0x82, 0x82, 0xAC },       // overlong 4-byte
            new byte[] { 0xF4, 0x90, 0x80, 0x80 },       // > U+10FFFF
            new byte[] { 0xFF, 0xFE },                   // invalid lead bytes
            new byte[] { (byte)'a', 0xC3, (byte)'b' },   // truncated 2-byte
            new byte[] { (byte)'a', 0xE2, 0x82, (byte)'b' }, // truncated 3-byte
        };

        foreach (byte[] bad in invalidInputs)
        {
            Assert.True(WildcardMatch.IsMatch(bad, "*"u8));
            Assert.True(new WildcardMatch("*").IsMatch(bad));
            // Must not match literal ASCII '/' even for overlong 0xC0 0xAF.
            Assert.False(WildcardMatch.IsMatch(bad, "/"u8));
        }

        // Truncated 2-byte between 'a' and 'b' decodes to 1 replacement char -> matches "a?b"
        Assert.True(WildcardMatch.IsMatch(new byte[] { (byte)'a', 0xC3, (byte)'b' }, "a?b"u8));
        // Pattern containing U+FFFD matches invalid byte via replacement char decoding
        Assert.True(WildcardMatch.IsMatch(new byte[] { 0xFF }, "\uFFFD"u8));
        Assert.True(WildcardMatch.IsMatch(new byte[] { (byte)'a', 0xFF, (byte)'b' }, "a\uFFFDb"u8));
    }

    [Fact]
    public void Utf16OddLengthAndBigEndianAgreeWithEncoding()
    {
        // Odd-length UTF-16LE buffer (trailing unpaired byte decodes to U+FFFD)
        byte[] oddLe = { (byte)'a', 0x00, 0x42 };
        string decodedLe = Encoding.Unicode.GetString(oddLe);
        Assert.True(WildcardMatch.IsMatch(oddLe, Encoding.Unicode.GetBytes("a?"), WildcardEncoding.Utf16));
        Assert.True(WildcardMatch.IsMatch(oddLe, Encoding.Unicode.GetBytes(decodedLe), WildcardEncoding.Utf16));
        Assert.True(new WildcardMatch("a?").IsMatch(oddLe, WildcardEncoding.Utf16));
        Assert.True(new WildcardMatch(oddLe, WildcardEncoding.Utf16).IsMatch(oddLe, WildcardEncoding.Utf16));

        // UTF-16BE even and odd length
        byte[] evenBe = Encoding.BigEndianUnicode.GetBytes("café-01");
        byte[] patBe = Encoding.BigEndianUnicode.GetBytes("caf?-??");
        Assert.True(WildcardMatch.IsMatch(evenBe, patBe, WildcardEncoding.Utf16BigEndian));
        Assert.True(new WildcardMatch(patBe, WildcardEncoding.Utf16BigEndian).IsMatch(evenBe, WildcardEncoding.Utf16BigEndian));

        byte[] oddBe = { 0x00, (byte)'a', 0x42 };
        Assert.True(WildcardMatch.IsMatch(oddBe, Encoding.BigEndianUnicode.GetBytes("a?"), WildcardEncoding.Utf16BigEndian));
        Assert.True(new WildcardMatch("a?").IsMatch(oddBe, WildcardEncoding.Utf16BigEndian));

        // Large UTF-16BE (> 256 chars, exercises ArrayPool path)
        string longText = new string('x', 400) + "abc" + new string('y', 400);
        byte[] longBe = Encoding.BigEndianUnicode.GetBytes(longText);
        byte[] longPatBe = Encoding.BigEndianUnicode.GetBytes("*a?c*");
        Assert.True(WildcardMatch.IsMatch(longBe, longPatBe, WildcardEncoding.Utf16BigEndian));
        Assert.True(new WildcardMatch("*a?c*").IsMatch(longBe, WildcardEncoding.Utf16BigEndian));
    }

    [Theory]
    [InlineData(WildcardEncoding.Utf8)]
    [InlineData(WildcardEncoding.Ascii)]
    [InlineData(WildcardEncoding.Utf16)]
    [InlineData(WildcardEncoding.Utf16BigEndian)]
    public void CultureCaptureAndTurkicIgnoreCase(WildcardEncoding encoding)
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            byte[] pattern = Encode("I*", encoding);
            byte[] lowerI = Encode("ix", encoding);
            byte[] upperI = Encode("Ix", encoding);

            // In tr-TR, 'I' does not match 'i'
            Assert.False(WildcardMatch.IsMatch(lowerI, pattern, WildcardOptions.IgnoreCase, encoding));
            Assert.True(WildcardMatch.IsMatch(upperI, pattern, WildcardOptions.IgnoreCase, encoding));
            // With CultureInvariant, 'I' matches 'i'
            Assert.True(WildcardMatch.IsMatch(lowerI, pattern, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant, encoding));

            var cultured = new WildcardMatch(pattern, WildcardOptions.IgnoreCase, encoding);
            var invariant = new WildcardMatch(pattern, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant, encoding);

            // Switch thread culture after construction; instances must retain construction-time culture.
            CultureInfo.CurrentCulture = new CultureInfo("en-US");
            Assert.False(cultured.IsMatch(lowerI, encoding));
            Assert.True(cultured.IsMatch(upperI, encoding));
            Assert.True(invariant.IsMatch(lowerI, encoding));

            if (encoding != WildcardEncoding.Ascii)
            {
                byte[] dotlessI = Encode("ıx", encoding);
                Assert.True(cultured.IsMatch(dotlessI, encoding));
                Assert.False(invariant.IsMatch(dotlessI, encoding));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(WildcardEncoding.Utf8)]
    [InlineData(WildcardEncoding.Ascii)]
    [InlineData(WildcardEncoding.Utf16)]
    [InlineData(WildcardEncoding.Utf16BigEndian)]
    public void SliceBoundariesAndLengthSweepAgreeWithRegex(WildcardEncoding encoding)
    {
        int[] lengths = { 0, 1, 2, 3, 4, 7, 8, 15, 16, 17, 31, 32, 33, 63, 64, 65, 128 };
        int[] offsets = { 0, 1, 7, 16, 32 };
        WildcardOptions[] optionSet =
        {
            WildcardOptions.None,
            WildcardOptions.Singleline,
            WildcardOptions.IgnoreCase,
            WildcardOptions.IgnoreCase | WildcardOptions.Singleline,
            (WildcardOptions)2,  // Multiline
        };

        foreach (int length in lengths)
        {
            string aRun = new string('a', length);
            string[] inputs = { aRun, aRun + "\n", length > 0 ? "A" + aRun.Substring(1) : "" };
            string[] patterns =
            {
                "*",
                "?",
                new string('?', length),
                aRun,
                "*" + aRun + "*",
                length >= 2 ? "a" + new string('?', length - 2) + "a" : "?",
                "*A*",
                "*a?*"
            };

            foreach (WildcardOptions options in optionSet)
            {
                foreach (string inputStr in inputs)
                {
                    byte[] rawIn = Encode(inputStr, encoding);
                    foreach (string patternStr in patterns)
                    {
                        byte[] rawPat = Encode(patternStr, encoding);
                        bool expected = WildcardMatchRegex.IsMatch(inputStr, patternStr, options);

                        int offset = offsets[(length + patternStr.Length) % offsets.Length];
                        byte[] guardedIn = new byte[offset + rawIn.Length + 17];
                        Array.Fill(guardedIn, (byte)'\n');
                        rawIn.CopyTo(guardedIn, offset);

                        byte[] guardedPat = new byte[offset + rawPat.Length + 17];
                        Array.Fill(guardedPat, (byte)'?');
                        rawPat.CopyTo(guardedPat, offset);

                        ReadOnlySpan<byte> inSlice = guardedIn.AsSpan(offset, rawIn.Length);
                        ReadOnlySpan<byte> patSlice = guardedPat.AsSpan(offset, rawPat.Length);

                        Assert.Equal(expected, WildcardMatch.IsMatch(inSlice, patSlice, options, encoding));
                        Assert.Equal(expected, new WildcardMatch(patSlice, options, encoding).IsMatch(inSlice, encoding));
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(WildcardEncoding.Utf8)]
    [InlineData(WildcardEncoding.Ascii)]
    [InlineData(WildcardEncoding.Utf16)]
    [InlineData(WildcardEncoding.Utf16BigEndian)]
    public void TimeoutThrowsRegexMatchTimeoutException(WildcardEncoding encoding)
    {
        string pattern = "*" + new string('a', 10000) + "b*";
        string input = new string('a', 200000);
        byte[] patBytes = Encode(pattern, encoding);
        byte[] inBytes = Encode(input, encoding);

        var limit = TimeSpan.FromMilliseconds(1);
        var matcher = new WildcardMatch(patBytes, WildcardOptions.IgnoreCase, limit, encoding);
        Assert.Throws<RegexMatchTimeoutException>(() => matcher.IsMatch(inBytes, encoding));
    }

    [Theory]
    [InlineData(WildcardEncoding.Utf8)]
    [InlineData(WildcardEncoding.Ascii)]
    [InlineData(WildcardEncoding.Utf16)]
    public void SteadyStateByteSpanCallsAllocateZeroBytes(WildcardEncoding encoding)
    {
        byte[] patternLiteral = Encode("report-2026.txt", encoding);
        byte[] inputLiteral = Encode("report-2026.txt", encoding);
        byte[] patternFixed = Encode("report-????.txt", encoding);
        byte[] patternStar = Encode("*alpha*beta??*omega*", encoding);
        byte[] inputStar = Encode("prefix_alpha_middle_beta12_tail_omega_end", encoding);

        var mLit = new WildcardMatch(patternLiteral, encoding);
        var mFix = new WildcardMatch(patternFixed, encoding);
        var mFixIc = new WildcardMatch(patternFixed, WildcardOptions.IgnoreCase, encoding);
        var mStar = new WildcardMatch(patternStar, encoding);
        var mStarIc = new WildcardMatch(patternStar, WildcardOptions.IgnoreCase, encoding);

        // Warmup (also triggers lazy ByteMatcher init once)
        for (int i = 0; i < 1000; i++)
        {
            mLit.IsMatch(inputLiteral, encoding);
            mFix.IsMatch(inputLiteral, encoding);
            mFixIc.IsMatch(inputLiteral, encoding);
            mStar.IsMatch(inputStar, encoding);
            mStarIc.IsMatch(inputStar, encoding);
            WildcardMatch.IsMatch(inputLiteral, patternFixed, encoding);
            WildcardMatch.IsMatch(inputStar, patternStar, encoding);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool acc = false;
        for (int i = 0; i < 5000; i++)
        {
            acc ^= mLit.IsMatch(inputLiteral, encoding);
            acc ^= mFix.IsMatch(inputLiteral, encoding);
            acc ^= mFixIc.IsMatch(inputLiteral, encoding);
            acc ^= mStar.IsMatch(inputStar, encoding);
            acc ^= mStarIc.IsMatch(inputStar, encoding);
            acc ^= WildcardMatch.IsMatch(inputLiteral, patternFixed, encoding);
            acc ^= WildcardMatch.IsMatch(inputStar, patternStar, encoding);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        _ = acc;
    }

    [Fact]
    public void ConcurrentReuseAcrossByteEncodingsIsThreadSafe()
    {
        var matcher = new WildcardMatch("report-??-*.txt", WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        byte[] utf8Match = Encoding.UTF8.GetBytes("REPORT-01-summary.txt");
        byte[] utf8Miss = Encoding.UTF8.GetBytes("REPORT-01-summary.log");
        byte[] asciiMatch = Encoding.ASCII.GetBytes("report-99-data.TXT");
        byte[] utf16Match = Encoding.Unicode.GetBytes("RePoRt-42-final.txt");
        byte[] utf16BeMatch = Encoding.BigEndianUnicode.GetBytes("report-00-be.txt");

        Parallel.For(0, 4000, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            Assert.True(matcher.IsMatch(utf8Match, WildcardEncoding.Utf8));
            Assert.False(matcher.IsMatch(utf8Miss, WildcardEncoding.Utf8));
            Assert.True(matcher.IsMatch(asciiMatch, WildcardEncoding.Ascii));
            Assert.True(matcher.IsMatch(utf16Match, WildcardEncoding.Utf16));
            Assert.True(matcher.IsMatch(utf16BeMatch, WildcardEncoding.Utf16BigEndian));
        });
    }

    [Theory]
    [InlineData(11037, "")]
    [InlineData(29013, "en-US")]
    [InlineData(47119, "tr-TR")]
    public void SeededFuzzUtf8AndUtf16AgainstRegexOracle(int seed, string culture)
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var random = new Random(seed);
            // BMP alphabet including ASCII, Turkish I/i/İ/ı, Greek, Euro, CJK, whitespace, NUL, regex metachars
            const string alphabet = "abcABCiIİıéÉæÆ€日Σσ\\[](){}.+^$|# \t\r\n\0";
            for (int trial = 0; trial < 1500; trial++)
            {
                string input = new string(Enumerable.Range(0, random.Next(48))
                    .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
                string pattern = string.Concat(input.Select(c => random.Next(7) == 0 ? "*" : random.Next(4) == 0 ? "?" : c.ToString()));
                if (trial % 3 == 0) pattern += "Z";
                if (trial % 5 == 0) pattern = "*" + pattern + "*";

                int flags = (random.Next(2) * 1) | (random.Next(2) * 16) | (random.Next(2) * 512);
                var options = (WildcardOptions)flags;
                bool expected = WildcardMatchRegex.IsMatch(input, pattern, options);

                byte[] utf8In = Encoding.UTF8.GetBytes(input);
                byte[] utf8Pat = Encoding.UTF8.GetBytes(pattern);
                Assert.True(expected == WildcardMatch.IsMatch(utf8In, utf8Pat, options, WildcardEncoding.Utf8),
                    $"UTF-8 static mismatch: seed={seed}, trial={trial}, flags={flags}, pat={pattern}, in={input}");
                Assert.True(expected == new WildcardMatch(utf8Pat, options, WildcardEncoding.Utf8).IsMatch(utf8In, WildcardEncoding.Utf8),
                    $"UTF-8 instance mismatch: seed={seed}, trial={trial}, flags={flags}");

                byte[] utf16In = Encoding.Unicode.GetBytes(input);
                byte[] utf16Pat = Encoding.Unicode.GetBytes(pattern);
                Assert.True(expected == WildcardMatch.IsMatch(utf16In, utf16Pat, options, WildcardEncoding.Utf16),
                    $"UTF-16 static mismatch: seed={seed}, trial={trial}, flags={flags}");
                Assert.True(expected == new WildcardMatch(utf16Pat, options, WildcardEncoding.Utf16).IsMatch(utf16In, WildcardEncoding.Utf16),
                    $"UTF-16 instance mismatch: seed={seed}, trial={trial}, flags={flags}");

                byte[] utf16BeIn = Encoding.BigEndianUnicode.GetBytes(input);
                byte[] utf16BePat = Encoding.BigEndianUnicode.GetBytes(pattern);
                Assert.True(expected == WildcardMatch.IsMatch(utf16BeIn, utf16BePat, options, WildcardEncoding.Utf16BigEndian),
                    $"UTF-16BE static mismatch: seed={seed}, trial={trial}, flags={flags}");
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(55109, "")]
    [InlineData(77311, "tr-TR")]
    public void SeededFuzzAsciiAgainstRegexOracle(int seed, string culture)
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var random = new Random(seed);
            const string alphabet = "abcABCiIxXyZ019-_./\\[](){}.+^$| \t\r\n\0";
            for (int trial = 0; trial < 1500; trial++)
            {
                string input = new string(Enumerable.Range(0, random.Next(65))
                    .Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
                string pattern = string.Concat(input.Select(c => random.Next(7) == 0 ? "*" : random.Next(4) == 0 ? "?" : c.ToString()));
                if (trial % 3 == 0) pattern += "Z";
                if (trial % 5 == 0) pattern = "*" + pattern + "*";

                int flags = (random.Next(2) * 1) | (random.Next(2) * 16) | (random.Next(2) * 512);
                var options = (WildcardOptions)flags;
                bool expected = WildcardMatchRegex.IsMatch(input, pattern, options);

                byte[] asciiIn = Encoding.ASCII.GetBytes(input);
                byte[] asciiPat = Encoding.ASCII.GetBytes(pattern);
                Assert.True(expected == WildcardMatch.IsMatch(asciiIn, asciiPat, options, WildcardEncoding.Ascii),
                    $"ASCII static mismatch: seed={seed}, trial={trial}, flags={flags}");
                Assert.True(expected == new WildcardMatch(asciiPat, options, WildcardEncoding.Ascii).IsMatch(asciiIn, WildcardEncoding.Ascii),
                    $"ASCII instance mismatch: seed={seed}, trial={trial}, flags={flags}");
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Xunit;

namespace Tedd.WildcardMatchTests;

public class WildcardSetTest
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    // -------------------------------------------------------------------------
    // 1. SlabArena & SlabArenaWriter unit tests
    // -------------------------------------------------------------------------

    [Fact]
    public void SlabArena_SingleSlabGrowthAndTrim()
    {
        // Small initial capacity (< 64 clamps to 64), grows geometrically within slab 0.
        var writer = new SlabArenaWriter(slabByteShift: 10, initialCapacity: 16);
        uint a1 = writer.WriteBytes("hello"u8);
        uint a2 = writer.Allocate(0, out Span<byte> emptySpan); // 0-byte allocation aligns to 4
        Assert.Equal(0, emptySpan.Length);

        byte[] big = new byte[200];
        for (int i = 0; i < big.Length; i++) big[i] = (byte)(i & 0xFF);
        uint a3 = writer.WriteBytes(big);

        Assert.Equal("hello", Encoding.UTF8.GetString(writer.GetStagingSpan(a1, 5)));

        SlabArena arena = writer.Build();
        Assert.Equal(1, arena.SlabCount);
        Assert.Equal("hello", Encoding.UTF8.GetString(arena.GetSpan(a1, 5)));
        Assert.True(arena.GetSpan(a3, big.Length).SequenceEqual(big));
        Assert.True(arena.GetTailSpan(a1).Length >= 5);
        Assert.NotEqual(SlabArena.NullAddress, a2);
    }

    [Fact]
    public void SlabArena_MultiSlabSpilloverAndInitialCapacityClamp()
    {
        // Slab size = 1 << 8 = 256 bytes. Initial capacity > slabSize clamps to slabSize.
        var writer = new SlabArenaWriter(slabByteShift: 8, initialCapacity: 1024);
        var addrs = new List<(uint Addr, byte Fill)>();

        for (int i = 0; i < 10; i++)
        {
            byte[] block = new byte[60];
            Array.Fill(block, (byte)(i + 1));
            addrs.Add((writer.WriteBytes(block), (byte)(i + 1)));
        }

        SlabArena arena = writer.Build();
        Assert.True(arena.SlabCount >= 3);
        foreach (var (addr, fill) in addrs)
        {
            ReadOnlySpan<byte> span = arena.GetSpan(addr, 60);
            for (int i = 0; i < 60; i++)
                Assert.Equal(fill, span[i]);
        }
    }

    [Fact]
    public void SlabArena_SmallFirstSlabSpillsToSecondSlabWhenRecordExceedsRemaining()
    {
        // Slab size = 256 bytes, initialCapacity = 64. Write 180 bytes (grows slab 0 to 256),
        // then write 120 bytes (cannot fit in 256 -> spills to slab 1).
        var writer = new SlabArenaWriter(slabByteShift: 8, initialCapacity: 64);
        uint a1 = writer.WriteBytes(new byte[180]);
        uint a2 = writer.WriteBytes(new byte[120]);
        SlabArena arena = writer.Build();
        Assert.Equal(2, arena.SlabCount);
        Assert.Equal(180, arena.GetSpan(a1, 180).Length);
        Assert.Equal(120, arena.GetSpan(a2, 120).Length);
    }

    [Fact]
    public void SlabArena_SmallFirstSlabExceedingSlabSizeOnSingleGrowthSpillsToSecondSlab()
    {
        // Slab size = 128 bytes, initialCapacity = 64.
        // Write 56 bytes (offset = 4 + 56 = 60 <= 64). Next write 100 bytes: 60 + 100 = 160 > 128!
        // Forces slab 0 to resize to 128 and starts slab 1.
        var writer = new SlabArenaWriter(slabByteShift: 7, initialCapacity: 64);
        uint a1 = writer.WriteBytes(new byte[56]);
        uint a2 = writer.WriteBytes(new byte[100]);
        SlabArena arena = writer.Build();
        Assert.Equal(2, arena.SlabCount);
        Assert.Equal(56, arena.GetSpan(a1, 56).Length);
        Assert.Equal(100, arena.GetSpan(a2, 100).Length);
    }

    [Fact]
    public void SlabArena_ExactFullLastSlabRequiresNoTrim()
    {
        // Slab size = 64 bytes. Reserve 4 bytes -> 60 bytes remaining. Write 60 bytes -> offset == 64.
        var writer = new SlabArenaWriter(slabByteShift: 6, initialCapacity: 64);
        uint a1 = writer.WriteBytes(new byte[60]);
        SlabArena arena = writer.Build();
        Assert.Equal(1, arena.SlabCount);
        Assert.Equal(60, arena.GetSpan(a1, 60).Length);
    }

    [Fact]
    public void SlabArena_OversizedRecordThrows()
    {
        var writer = new SlabArenaWriter(slabByteShift: 7, initialCapacity: 64);
        Assert.Throws<ArgumentOutOfRangeException>(() => writer.Allocate(200, out _));
    }

    // -------------------------------------------------------------------------
    // 2. Empty set, argument validation, and builder streaming APIs
    // -------------------------------------------------------------------------

    [Fact]
    public void EmptySet_AllLookupsReturnFalseOrEmpty()
    {
        var builder = new WildcardSetBuilder();
        Assert.Equal(0, builder.Count);
        Assert.Equal(WildcardOptions.None, builder.Options);

        WildcardSet set = builder.Compile();
        Assert.Equal(0, set.Count);
        Assert.Equal(WildcardOptions.None, set.Options);

        Assert.False(set.IsMatch("anything"));
        Assert.False(set.IsMatch("anything".AsSpan()));
        Assert.False(set.IsMatch("anything"u8));

        Assert.False(set.TryMatch("anything", out int id1));
        Assert.Equal(-1, id1);
        Assert.False(set.TryMatch("anything".AsSpan(), out int id2));
        Assert.Equal(-1, id2);
        Assert.False(set.TryMatch("anything"u8, out int id3));
        Assert.Equal(-1, id3);

        Span<int> dest = stackalloc int[4];
        Assert.Equal(0, set.MatchAll("anything".AsSpan(), dest));
        Assert.Equal(0, set.MatchAll("anything"u8, dest));
        Assert.Empty(set.EnumerateMatches("anything"));
    }

    [Fact]
    public void ArgumentValidation_NullAndInvalidOptionsThrow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WildcardSetBuilder((WildcardOptions)0x10000));

        var builder = new WildcardSetBuilder();
        Assert.Throws<ArgumentNullException>(() => builder.Add((string)null!));
        Assert.Throws<ArgumentNullException>(() => builder.AddRange((IEnumerable<string>)null!));
        Assert.Throws<ArgumentNullException>(() => WildcardSet.Create((IEnumerable<string>)null!));
        Assert.Throws<ArgumentNullException>(() => WildcardSet.Create<int>(null!));

        WildcardSet set = WildcardSet.Create(new[] { "abc" });
        Assert.Throws<ArgumentNullException>(() => set.IsMatch((string)null!));
        Assert.Throws<ArgumentNullException>(() => set.TryMatch((string)null!, out _));
        Assert.Throws<ArgumentNullException>(() => set.EnumerateMatches(null!));
    }

    [Fact]
    public void Builder_AddDelimitedLfCrLfAndNullTerminated()
    {
        byte[] lfBuf = Utf8("exact.com\n*.ads.com\r\ntracker.*\nfinal-no-newline\r");
        WildcardSet set = WildcardSet.CreateDelimited(lfBuf, (byte)'\n');
        Assert.Equal(4, set.Count);
        Assert.True(set.IsMatch("exact.com"));
        Assert.True(set.IsMatch("sub.ads.com"));
        Assert.True(set.IsMatch("tracker.io"));
        Assert.True(set.IsMatch("final-no-newline"));
        Assert.False(set.IsMatch("safe.org"));

        byte[] nullBuf = Utf8("one.com\0*.two.com\0three.*\0");
        WildcardSet nullSet = WildcardSet.CreateDelimited(nullBuf, (byte)'\0');
        Assert.Equal(3, nullSet.Count);
        Assert.True(nullSet.IsMatch("one.com"));
        Assert.True(nullSet.IsMatch("a.two.com"));
        Assert.True(nullSet.IsMatch("three.net"));
        Assert.False(nullSet.IsMatch("four.net"));
    }

    [Fact]
    public void Builder_MultiRoundStreamingChunksWithPartialLines()
    {
        string allLines = "alpha.com\r\n*.beta.com\ngamma.*\n*delta*\nepsilon\n";
        byte[] full = Utf8(allLines);

        var builder = new WildcardSetBuilder();
        // Feed in tiny 7-byte chunks, carrying leftover partial bytes into the next chunk.
        byte[] carry = Array.Empty<byte>();
        int pos = 0;
        while (pos < full.Length)
        {
            int take = Math.Min(7, full.Length - pos);
            byte[] chunk = new byte[carry.Length + take];
            Buffer.BlockCopy(carry, 0, chunk, 0, carry.Length);
            Buffer.BlockCopy(full, pos, chunk, carry.Length, take);
            pos += take;

            builder.AddDelimited(chunk, (byte)'\n', out int consumed);
            int rem = chunk.Length - consumed;
            carry = rem > 0 ? chunk.AsSpan(consumed, rem).ToArray() : Array.Empty<byte>();
        }
        Assert.Empty(carry);
        Assert.Equal(5, builder.Count);

        WildcardSet set = builder.Compile();
        Assert.True(set.IsMatch("alpha.com"));
        Assert.True(set.IsMatch("x.beta.com"));
        Assert.True(set.IsMatch("gamma.org"));
        Assert.True(set.IsMatch("pre-delta-post"));
        Assert.True(set.IsMatch("epsilon"));
        Assert.False(set.IsMatch("omega"));
    }

    [Fact]
    public void Builder_AddSpanAndLongPatternsExceedingStackBuffer()
    {
        string longExact = new string('a', 700);
        string longPrefix = new string('b', 600) + "*";
        string longSuffix = "*" + new string('c', 600);

        var builder = new WildcardSetBuilder();
        Assert.Equal(0, builder.Add(ReadOnlySpan<char>.Empty));
        Assert.Equal(1, builder.Add(longExact.AsSpan()));
        Assert.Equal(2, builder.Add(longPrefix.AsSpan()));
        Assert.Equal(3, builder.Add(longSuffix.AsSpan()));

        WildcardSet set = builder.Compile();
        Assert.True(set.IsMatch(string.Empty));
        Assert.True(set.IsMatch(ReadOnlySpan<char>.Empty));
        Assert.True(set.IsMatch(ReadOnlySpan<byte>.Empty));
        Assert.True(set.IsMatch(longExact));
        Assert.True(set.IsMatch(longPrefix.TrimEnd('*') + "xyz"));
        Assert.True(set.IsMatch("xyz" + longSuffix.TrimStart('*')));
        Assert.False(set.IsMatch(new string('z', 700)));

        Span<int> hits = stackalloc int[4];
        Assert.Equal(1, set.MatchAll(ReadOnlySpan<char>.Empty, hits));
        Assert.Equal(0, hits[0]);
        Assert.Equal(1, set.MatchAll(longExact.AsSpan(), hits));
        Assert.Equal(1, hits[0]);
    }

    [Fact]
    public void Create_SpanOfStringsOverload()
    {
        string[] patterns = { "foo", "bar*", "*baz" };
        WildcardSet set = WildcardSet.Create(patterns.AsSpan());
        Assert.Equal(3, set.Count);
        Assert.True(set.IsMatch("foo"));
        Assert.True(set.IsMatch("bar123"));
        Assert.True(set.IsMatch("123baz"));
        Assert.False(set.IsMatch("qux"));
    }

    // -------------------------------------------------------------------------
    // 3. ExactHashIndex: resizing, collisions, duplicates, IgnoreCase
    // -------------------------------------------------------------------------

    [Fact]
    public void ExactIndex_ManyEntriesDuplicatesAndIgnoreCase()
    {
        var patterns = new List<string>();
        for (int i = 0; i < 200; i++)
            patterns.Add($"Host-{i}.Example.COM");
        // Add duplicate exact pattern with different casing
        patterns.Add("host-42.example.com");
        // Empty literal
        patterns.Add("");

        WildcardSet ordinal = WildcardSet.Create(patterns, WildcardOptions.None);
        Assert.True(ordinal.TryMatch("Host-42.Example.COM", out int idOrd));
        Assert.Equal(42, idOrd);
        Assert.True(ordinal.TryMatch("host-42.example.com", out int idLower));
        Assert.Equal(200, idLower);
        Assert.False(ordinal.IsMatch("HOST-42.EXAMPLE.COM"));
        Assert.True(ordinal.IsMatch(""));

        WildcardSet ci = WildcardSet.Create(patterns, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        Assert.True(ci.IsMatch("HOST-42.EXAMPLE.COM"));
        Assert.False(ci.IsMatch("HOST-999.EXAMPLE.COM"));
        Assert.False(ci.IsMatch("HOST-42.EXAMPLE.CO")); // length mismatch

        int[] all = ci.EnumerateMatches("host-42.example.com").OrderBy(x => x).ToArray();
        Assert.Equal(new[] { 42, 200 }, all);

        // 20 identical exact patterns fill >16 consecutive slots -> exercises multi-group SIMD probe wrap
        var crowded = Enumerable.Repeat("same-key", 20).Append("other-key").ToArray();
        WildcardSet crowdedSet = WildcardSet.Create(crowded);
        Assert.True(crowdedSet.IsMatch("same-key"));
        Assert.True(crowdedSet.IsMatch("other-key"));
        for (int i = 0; i < 40; i++)
            Assert.False(crowdedSet.IsMatch($"missing-key-{i}"));
        Assert.Equal(20, crowdedSet.EnumerateMatches("same-key").Count());
    }

    // -------------------------------------------------------------------------
    // 4. RadixIndex: ALL 5 ART node kinds (Node0, Node4, Node16, Node48, Node256)
    //    + splits, extended prefix > 255, duplicates, nested wildcards, PrefixAndSuffix
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(false)] // Forward (prefix*)
    [InlineData(true)]  // Reverse (*suffix)
    public void RadixIndex_AllNodeKindsAndSplits(bool reverse)
    {
        var builder = new WildcardSetBuilder();

        // Build a radix tree that exercises:
        // - Node256 at root: 60 distinct first bytes (bytes 48..107)
        // - Node48 under '0': 25 distinct second bytes
        // - Node16 under '1': 10 distinct second bytes
        // - Node4 under '2': 3 distinct second bytes
        // - Node0 (leaves) everywhere
        // - Prefix split: "3abcdef" + "3abcxyz" + "3abc"
        // - Extended prefix > 255 bytes: "4" + 300 'x's
        // - Duplicate wildcard terminal on same node: "5dup" twice
        var expected = new List<string>();
        void AddPat(string literal)
        {
            expected.Add(literal);
            builder.Add(reverse ? "*" + literal : literal + "*");
        }

        // 60 distinct outer chars -> Node256 at root
        for (int b = 48; b < 108; b++)
        {
            char c = (char)b;
            if (c == '*' || c == '?') continue;
            AddPat(c + "_root");
        }

        // 25 distinct children under '0' -> Node48
        for (int b = 65; b < 90; b++)
            AddPat(reverse ? ((char)b).ToString() + "0" : "0" + (char)b);

        // 10 distinct children under '1' -> Node16
        for (int b = 65; b < 75; b++)
            AddPat(reverse ? ((char)b).ToString() + "1" : "1" + (char)b);

        // 3 distinct children under '2' -> Node4
        foreach (char c in new[] { 'A', 'B', 'C' })
            AddPat(reverse ? c + "2" : "2" + c);

        // Prefix splits: deep leaf, shorter key ending exactly at split point, and branch split
        AddPat(reverse ? "fedcba3" : "3abcdef");
        AddPat(reverse ? "cba3" : "3abc");
        AddPat(reverse ? "zyxcba3" : "3abcxyz");

        // Extended prefix (> 255 bytes)
        string longLit = new string('q', 300);
        AddPat(reverse ? longLit + "4" : "4" + longLit);

        // Duplicate wildcard terminals on same node
        AddPat(reverse ? "pud5" : "5dup");
        AddPat(reverse ? "pud5" : "5dup");

        WildcardSet set = builder.Compile();

        // Verify every pattern matches with extra wildcard payload
        foreach (string lit in expected)
        {
            string input = reverse ? "EXTRA_" + lit : lit + "_EXTRA";
            Assert.True(set.IsMatch(input), $"Expected match for '{input}'");
        }

        // Verify misses across all node kinds (Node4, Node16, Node48, Node256, prefix mismatch, short input)
        Assert.False(set.IsMatch(reverse ? "Z2" : "2Z")); // Node4 miss
        Assert.False(set.IsMatch(reverse ? "Z1" : "1Z")); // Node16 miss
        Assert.False(set.IsMatch(reverse ? "~0" : "0~")); // Node48 miss
        Assert.False(set.IsMatch(reverse ? "~" : "~"));   // Node256 miss
        Assert.False(set.IsMatch(reverse ? "xba3" : "3abx")); // prefix mismatch
        Assert.False(set.IsMatch(reverse ? "a3" : "3a")); // shorter than prefix
        Assert.False(set.IsMatch(reverse ? new string('q', 50) + "4" : "4" + new string('q', 50))); // shorter than extended prefix
        Assert.False(set.IsMatch(reverse ? "z" + new string('q', 299) + "4" : "4" + new string('q', 299) + "z")); // extended prefix mismatch

        // Verify MatchAll finds nested + duplicate matches
        string nestedInput = reverse ? "fedcba3" : "3abcdef";
        int[] nestedHits = set.EnumerateMatches(nestedInput).ToArray();
        Assert.Equal(2, nestedHits.Length); // matches both "3abc*" and "3abcdef*"

        string dupInput = reverse ? "xx_pud5" : "5dup_xx";
        int[] dupHits = set.EnumerateMatches(dupInput).ToArray();
        Assert.Equal(2, dupHits.Length);
        Assert.True(set.TryMatch(dupInput, out _));

        // MatchAll on extended prefix (>255 bytes)
        string extInput = reverse ? "z" + longLit + "4" : "4" + longLit + "z";
        Assert.Single(set.EnumerateMatches(extInput));
    }

    [Fact]
    public void RadixIndex_PrefixAndSuffixRoutedToRarerSideAndVerified()
    {
        // Make ".com" very common so "https://rare-*.com" routes to Forward radix,
        // and make "https://" very common so "https://*.unique-tld" routes to Reverse radix!
        var builder = new WildcardSetBuilder();
        for (int i = 0; i < 30; i++)
        {
            builder.Add($"*.common{i}.com");
            builder.Add($"https://common{i}/*");
        }
        int fwdId = builder.Add("rare-prefix-*.com");
        int revId = builder.Add("https://*.rare-suffix");
        // Two PrefixAndSuffix sharing the exact same prefix key -> multi-entry VerifyList
        int fwdId2 = builder.Add("rare-prefix-*.org");
        // Single-byte prefix/suffix to exercise unigram selectivity scoring
        int shortId = builder.Add("x*y");

        WildcardSet set = builder.Compile();

        Assert.True(set.TryMatch("rare-prefix-123.com", out int m1));
        Assert.Equal(fwdId, m1);
        Assert.True(set.TryMatch("rare-prefix-123.org", out int m2));
        Assert.Equal(fwdId2, m2);
        Assert.False(set.IsMatch("rare-prefix-123.net")); // opposite end mismatch
        Assert.False(set.IsMatch("rare-prefix-.co")); // too short for prefix + suffix

        Assert.True(set.TryMatch("https://sub.rare-suffix", out int m3));
        Assert.Equal(revId, m3);
        Assert.False(set.IsMatch("http://sub.rare-suffix")); // opposite end mismatch

        Assert.True(set.TryMatch("x_middle_y", out int m4));
        Assert.Equal(shortId, m4);
        Assert.False(set.IsMatch("x_middle_\n_y")); // '\n' rejected in default mode

        // Verify MatchAll also runs VerifyList
        int[] all = set.EnumerateMatches("rare-prefix-123.com").ToArray();
        Assert.Contains(fwdId, all);
    }

    [Fact]
    public void RadixIndex_PrefixAndSuffixIgnoreCaseAndSingleline()
    {
        WildcardSet set = WildcardSet.Create(
            new[] { "PRE*SUF", "*.END", "START*" },
            WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant | WildcardOptions.Singleline);

        Assert.True(set.IsMatch("pre\nmiddle\nsuf"));
        Assert.True(set.IsMatch("line1\nline2.end"));
        Assert.True(set.IsMatch("start\nline2"));
        Assert.False(set.IsMatch("pre\nmiddle\nwrong"));

        int[] hits = set.EnumerateMatches("start\n.end").ToArray();
        Assert.Equal(2, hits.Length);
    }

    // -------------------------------------------------------------------------
    // 5. GeneralPatternIndex: unanchored, bigram, unigram, Unicode fallback
    // -------------------------------------------------------------------------

    [Fact]
    public void GeneralIndex_BigramUnigramUnanchoredAndDeduplication()
    {
        var builder = new WildcardSetBuilder();
        int idUnanchored = builder.Add("???");           // unanchored (no literal bytes)
        int idBigram = builder.Add("*track*pixel*");     // 2-byte rarest anchor
        int idUnigram = builder.Add("?z?q?");            // 1-byte rarest anchor
        int idStarLitStar = builder.Add("*needle*");     // 2-byte anchor

        WildcardSet set = builder.Compile();

        // Unanchored hit & miss
        Assert.True(set.TryMatch("abc", out int m0));
        Assert.Equal(idUnanchored, m0);
        Assert.False(set.IsMatch("ab"));

        // Repeated bigrams in input ("needle_needle") must NOT report duplicate PatternId in MatchAll
        int[] needleHits = set.EnumerateMatches("xx_needle_needle_yy").ToArray();
        Assert.Equal(new[] { idStarLitStar }, needleHits);

        // Bigram match
        Assert.True(set.TryMatch("a_track_b_pixel_c", out int m1));
        Assert.Equal(idBigram, m1);
        Assert.False(set.IsMatch("a_track_only"));

        // Repeated unigrams ("z") must NOT report duplicate PatternId in MatchAll
        int[] uniHits = set.EnumerateMatches("azbqz").ToArray();
        Assert.Equal(new[] { idUnigram }, uniHits);
        Assert.True(set.TryMatch("azbqz", out int m2));
        Assert.Equal(idUnigram, m2);
        Assert.False(set.IsMatch("zzzzzz")); // wrong length/pattern despite having 'z'
    }

    [Fact]
    public void GeneralIndex_UnicodeIgnoreCaseAndTurkicCultureFallback()
    {
        // Non-ASCII pattern under IgnoreCase routes to Unicode fallback
        WildcardSet unicodeSet = WildcardSet.Create(
            new[] { "*café*", "ÆØÅ*" },
            WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        Assert.True(unicodeSet.IsMatch("my CAFÉ shop"));
        Assert.True(unicodeSet.IsMatch("æøå123"));
        Assert.False(unicodeSet.IsMatch("coffee"));
        Assert.Single(unicodeSet.EnumerateMatches("my CAFÉ shop"));

        // Turkic culture (tr-TR) under IgnoreCase (without CultureInvariant) routes to fallback
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
            WildcardSet trSet = WildcardSet.Create(new[] { "I*", "*i" }, WildcardOptions.IgnoreCase);
            Assert.True(trSet.IsMatch("\u0131bc")); // dotless ı matches I in tr-TR
            Assert.False(trSet.IsMatch("ibc"));     // ASCII i does NOT match I in tr-TR
            Assert.True(trSet.IsMatch("abc\u0130")); // dotted İ matches i in tr-TR
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    // -------------------------------------------------------------------------
    // 6. Trailing '\n', literal '\n' patterns, Singleline, and >64 MatchAll resize
    // -------------------------------------------------------------------------

    [Fact]
    public void NewlineSemantics_DefaultVsSinglelineVsLiteralLf()
    {
        // Default mode without LF in patterns: trailing '\n' stripped once
        WildcardSet defSet = WildcardSet.Create(new[] { "hello", "*.com", "pre*" });
        Assert.True(defSet.IsMatch("hello\n"));
        Assert.True(defSet.IsMatch("a.com\n"));
        Assert.False(defSet.IsMatch("a\nb.com"));
        Assert.False(defSet.IsMatch("pre\nb"));
        Assert.Single(defSet.EnumerateMatches("hello\n"));

        // Pattern containing literal '\n' -> dual-window check + dedup in MatchAll
        WildcardSet lfPatSet = WildcardSet.Create(new[] { "a\nb", "a\nb\n", "a\n*" });
        Assert.True(lfPatSet.IsMatch("a\nb"));
        Assert.True(lfPatSet.IsMatch("a\nb\n"));
        Assert.False(lfPatSet.IsMatch("a\nc\nd"));
        int[] lfHits = lfPatSet.EnumerateMatches("a\nb\n").OrderBy(x => x).ToArray();
        Assert.Equal(new[] { 0, 1, 2 }, lfHits);

        // Singleline mode with trailing '\n': "*" matches both full and stripped, must NOT duplicate!
        WildcardSet slSet = WildcardSet.Create(new[] { "*", "abc", "a*c" }, WildcardOptions.Singleline);
        Assert.True(slSet.IsMatch("abc\n"));
        int[] slHits = slSet.EnumerateMatches("abc\n").OrderBy(x => x).ToArray();
        Assert.Equal(new[] { 0, 1, 2 }, slHits);
    }

    [Fact]
    public void MatchAll_ExceedsInitialBufferAndCollectWindowResize()
    {
        // > 260 matching patterns to exercise EnumerateMatches (>64) and CollectWindow (>256) growth.
        var patterns = new List<string>();
        for (int i = 0; i < 270; i++)
            patterns.Add("same");

        WildcardSet set = WildcardSet.Create(patterns, WildcardOptions.Singleline);
        int[] all = set.EnumerateMatches("same\n").ToArray();
        Assert.Equal(270, all.Length);

        // Also test MatchAll with small destination buffer returning total count > destination.Length
        Span<int> small = stackalloc int[5];
        int total = set.MatchAll("same\n".AsSpan(), small);
        Assert.Equal(270, total);

        // > 260 matching general patterns in Singleline mode with trailing '\n' (exercises CollectGeneral growth)
        var generalPatterns = new List<string>();
        for (int i = 0; i < 270; i++)
            generalPatterns.Add("*ab*");
        WildcardSet generalSet = WildcardSet.Create(generalPatterns, WildcardOptions.Singleline);
        Assert.Equal(270, generalSet.EnumerateMatches("xxab\n").Count());
    }

    // -------------------------------------------------------------------------
    // 7. WildcardSet<TValue> tests (all overloads)
    // -------------------------------------------------------------------------

    [Fact]
    public void WildcardSetGeneric_AllOverloadsAndLargeDestination()
    {
        var entries = new List<KeyValuePair<string, string>>();
        for (int i = 0; i < 70; i++)
            entries.Add(new KeyValuePair<string, string>("*.evil.com", $"rule-{i}"));
        entries.Add(new KeyValuePair<string, string>("exact.io", "exact-rule"));

        WildcardSet<string> set = WildcardSet.Create(entries, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        Assert.Equal(71, set.Count);
        Assert.Equal(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant, set.Options);

        Assert.True(set.IsMatch("EXACT.IO"));
        Assert.True(set.IsMatch("EXACT.IO".AsSpan()));
        Assert.True(set.IsMatch("EXACT.IO"u8));
        Assert.False(set.IsMatch("nope.io"));

        Assert.True(set.TryMatch("exact.io", out string? v1));
        Assert.Equal("exact-rule", v1);
        Assert.True(set.TryMatch("exact.io".AsSpan(), out string? v2));
        Assert.Equal("exact-rule", v2);
        Assert.True(set.TryMatch("exact.io"u8, out string? v3));
        Assert.Equal("exact-rule", v3);

        Assert.False(set.TryMatch("miss", out string? m1));
        Assert.Null(m1);
        Assert.False(set.TryMatch("miss".AsSpan(), out string? m2));
        Assert.Null(m2);
        Assert.False(set.TryMatch("miss"u8, out string? m3));
        Assert.Null(m3);

        // Empty destination returns count without copying
        Assert.Equal(70, set.MatchAll("sub.evil.com".AsSpan(), Span<string>.Empty));
        Assert.Equal(70, set.MatchAll("sub.evil.com"u8, Span<string>.Empty));

        // Small destination (<= 64, stackalloc)
        string[] smallDest = new string[4];
        Assert.Equal(70, set.MatchAll("sub.evil.com".AsSpan(), smallDest));
        Assert.All(smallDest, s => Assert.StartsWith("rule-", s, StringComparison.Ordinal));

        // Large destination (> 64, ArrayPool) for both char and byte overloads
        string[] bigDestChars = new string[80];
        Assert.Equal(70, set.MatchAll("sub.evil.com".AsSpan(), bigDestChars));
        Assert.Equal(70, bigDestChars.Count(s => s != null));

        string[] bigDestBytes = new string[80];
        Assert.Equal(70, set.MatchAll("sub.evil.com"u8, bigDestBytes));
        Assert.Equal(70, bigDestBytes.Count(s => s != null));

        // Builder<TValue> direct span overloads
        var b = new WildcardSetBuilder<int>();
        Assert.Equal(0, b.Count);
        Assert.Equal(WildcardOptions.None, b.Options);
        Assert.Equal(0, b.Add("a*".AsSpan(), 10));
        Assert.Equal(1, b.Add("*b"u8, 20));
        WildcardSet<int> built = b.Compile();
        Assert.True(built.TryMatch("ax", out int iv1));
        Assert.Equal(10, iv1);
        Assert.True(built.TryMatch("xb"u8, out int iv2));
        Assert.Equal(20, iv2);
    }

    // -------------------------------------------------------------------------
    // 8. Differential Fuzz Test against WildcardMatch (100% behavioral parity)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(WildcardOptions.None)]
    [InlineData(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant)]
    [InlineData(WildcardOptions.Singleline)]
    [InlineData(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant | WildcardOptions.Singleline)]
    public void DifferentialFuzz_MatchesWildcardMatchExactly(WildcardOptions options)
    {
        var rng = new Random(12345 + (int)options);
        char[] alphabet = { 'a', 'b', 'c', 'A', 'B', '.', '-', '\n', '*', '?' };
        char[] inputAlphabet = { 'a', 'b', 'c', 'A', 'B', '.', '-', '\n' };

        for (int trial = 0; trial < 40; trial++)
        {
            int patternCount = rng.Next(1, 35);
            var patterns = new string[patternCount];
            var matchers = new WildcardMatch[patternCount];
            for (int i = 0; i < patternCount; i++)
            {
                int len = rng.Next(0, 10);
                var chars = new char[len];
                for (int j = 0; j < len; j++)
                    chars[j] = alphabet[rng.Next(alphabet.Length)];
                patterns[i] = new string(chars);
                matchers[i] = new WildcardMatch(patterns[i], options);
            }

            WildcardSet set = WildcardSet.Create(patterns, options);

            for (int t = 0; t < 40; t++)
            {
                int len = rng.Next(0, 12);
                var chars = new char[len];
                for (int j = 0; j < len; j++)
                    chars[j] = inputAlphabet[rng.Next(inputAlphabet.Length)];
                string input = new string(chars);

                var expectedIds = new List<int>();
                for (int i = 0; i < patternCount; i++)
                {
                    if (matchers[i].IsMatch(input))
                        expectedIds.Add(i);
                }

                bool expectedAny = expectedIds.Count > 0;
                Assert.Equal(expectedAny, set.IsMatch(input));
                Assert.Equal(expectedAny, set.IsMatch(Utf8(input)));

                bool gotTry = set.TryMatch(input, out int matchedId);
                Assert.Equal(expectedAny, gotTry);
                if (expectedAny)
                    Assert.Contains(matchedId, expectedIds);
                else
                    Assert.Equal(-1, matchedId);

                int[] actualIds = set.EnumerateMatches(input).OrderBy(x => x).ToArray();
                Assert.Equal(expectedIds.ToArray(), actualIds);
            }
        }
    }

    // -------------------------------------------------------------------------
    // 9. Realistic DNS Blacklist Scale Test (50,000 rules streamed as UTF-8)
    // -------------------------------------------------------------------------

    [Fact]
    public void ScaleTest_50kDnsBlacklistStreamedAsUtf8()
    {
        var sb = new StringBuilder(50_000 * 26);
        for (int i = 0; i < 25_000; i++)
            sb.Append("*.ads-").Append(i).Append(".tracker.com\n");
        for (int i = 0; i < 25_000; i++)
            sb.Append("exact-").Append(i).Append(".malware.net\n");

        byte[] utf8File = Utf8(sb.ToString());
        var builder = new WildcardSetBuilder(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        // Stream in 4 KiB chunks (zero List<string>)
        byte[] carry = Array.Empty<byte>();
        int offset = 0;
        while (offset < utf8File.Length)
        {
            int take = Math.Min(4096, utf8File.Length - offset);
            byte[] chunk = new byte[carry.Length + take];
            Buffer.BlockCopy(carry, 0, chunk, 0, carry.Length);
            Buffer.BlockCopy(utf8File, offset, chunk, carry.Length, take);
            offset += take;

            builder.AddDelimited(chunk, (byte)'\n', out int consumed);
            int rem = chunk.Length - consumed;
            carry = rem > 0 ? chunk.AsSpan(consumed, rem).ToArray() : Array.Empty<byte>();
        }
        Assert.Empty(carry);
        Assert.Equal(50_000, builder.Count);

        WildcardSet set = builder.Compile();
        Assert.Equal(50_000, set.Count);

        Assert.True(set.IsMatch("cdn.ADS-12345.tracker.com"u8));
        Assert.True(set.IsMatch("EXACT-24999.MALWARE.NET"u8));
        Assert.False(set.IsMatch("www.google.com"u8));
        Assert.False(set.IsMatch("ads-99999.tracker.com"u8));
    }

    // -------------------------------------------------------------------------
    // 10. TryMatchBatch & Adaptive Tier-2 Quadgram Filter Tests
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(WildcardOptions.None)]
    [InlineData(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant)]
    [InlineData(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant | WildcardOptions.Singleline)]
    public void TryMatchBatch_MatchesSingleItemParity_AllOverloadsAndOptions(WildcardOptions options)
    {
        string[] patterns =
        [
            "exact.example.com",
            "*.suffix-rule.net",
            "prefix-rule.*",
            "*mid-token*tail.org",
            "café-*.no",
            new string('a', 300) + "*end"
        ];
        WildcardSet set = WildcardSet.Create(patterns, options);

        string[] inputs =
        [
            "exact.example.com",
            "EXACT.EXAMPLE.COM",
            "sub.SUFFIX-RULE.net",
            "prefix-rule.anything.io",
            "xx-MID-TOKEN-yy-TAIL.org",
            "café-oslo.no",
            "CAFÉ-OSLO.NO",
            new string('A', 300) + "xyzend",
            "exact.example.com\n",
            "no-match-at-all.dev",
            ""
        ];

        byte[][] utf8Arrays = new byte[inputs.Length][];
        ReadOnlyMemory<byte>[] utf8Mems = new ReadOnlyMemory<byte>[inputs.Length];
        int[] expectedIds = new int[inputs.Length];
        int expectedHits = 0;

        for (int i = 0; i < inputs.Length; i++)
        {
            utf8Arrays[i] = Utf8(inputs[i]);
            utf8Mems[i] = utf8Arrays[i];
            if (set.TryMatch(inputs[i], out int pid))
            {
                expectedIds[i] = pid;
                expectedHits++;
            }
            else
            {
                expectedIds[i] = -1;
            }
        }

        int[] strIds = new int[inputs.Length];
        int strHits = set.TryMatchBatch(inputs, strIds);
        Assert.Equal(expectedHits, strHits);
        Assert.Equal(expectedIds, strIds);

        int[] arrIds = new int[inputs.Length];
        int arrHits = set.TryMatchBatch(utf8Arrays, arrIds);
        Assert.Equal(expectedHits, arrHits);
        Assert.Equal(expectedIds, arrIds);

        int[] memIds = new int[inputs.Length];
        int memHits = set.TryMatchBatch(utf8Mems, memIds);
        Assert.Equal(expectedHits, memHits);
        Assert.Equal(expectedIds, memIds);
    }

    [Fact]
    public void TryMatchBatch_EdgeCasesAndValidation()
    {
        WildcardSet empty = WildcardSet.Create(Array.Empty<string>(), WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        int[] ids = [99, 99];
        Assert.Equal(0, empty.TryMatchBatch(["a", "b"], ids));
        Assert.Equal([-1, -1], ids);
        Assert.Equal(0, empty.TryMatchBatch(ReadOnlySpan<string>.Empty, Span<int>.Empty));

        WildcardSet set = WildcardSet.Create(["foo*"], WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        Assert.Throws<ArgumentException>(() => set.TryMatchBatch(["foo", "bar"], new int[1]));
        Assert.Throws<ArgumentException>(() => set.TryMatchBatch(new byte[][] { Utf8("foo"), Utf8("bar") }, new int[1]));
        Assert.Throws<ArgumentException>(() => set.TryMatchBatch(new ReadOnlyMemory<byte>[] { Utf8("foo"), Utf8("bar") }, new int[1]));
        Assert.Throws<ArgumentNullException>(() => set.TryMatchBatch(new string[] { "foo", null! }, new int[2]));
        Assert.Throws<ArgumentNullException>(() => set.TryMatchBatch(new byte[][] { Utf8("foo"), null! }, new int[2]));
    }

    [Fact]
    public void TryMatchBatchParallel_LargeBatch_MatchesTryMatchExactly()
    {
        string[] patterns =
        [
            "exact.example.com",
            "*.blocked.net",
            "prefix-*",
            "head-*.tail.org",
            "*mid-token*end.io"
        ];
        WildcardSet set = WildcardSet.Create(patterns, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        const int n = 1500;
        var inputs = new string[n];
        var utf8Arrays = new byte[n][];
        var utf8Mems = new ReadOnlyMemory<byte>[n];
        var expectedIds = new int[n];
        int expectedHits = 0;

        for (int i = 0; i < n; i++)
        {
            string s = (i % 6) switch
            {
                0 => "EXACT.EXAMPLE.COM",
                1 => $"sub{i}.BLOCKED.net",
                2 => $"PREFIX-{i}.test",
                3 => $"head-{i}.mid.TAIL.org",
                4 => $"a.MID-TOKEN.{i}.END.io",
                _ => $"clean-host-{i}.safe.dev"
            };
            inputs[i] = s;
            utf8Arrays[i] = Utf8(s);
            utf8Mems[i] = utf8Arrays[i];
            if (set.TryMatch(s, out int pid))
            {
                expectedIds[i] = pid;
                expectedHits++;
            }
            else
            {
                expectedIds[i] = -1;
            }
        }

        int[] strIds = new int[n];
        Assert.Equal(expectedHits, set.TryMatchBatchParallel(inputs, strIds));
        Assert.Equal(expectedIds, strIds);

        int[] arrIds = new int[n];
        Assert.Equal(expectedHits, set.TryMatchBatchParallel(utf8Arrays, arrIds));
        Assert.Equal(expectedIds, arrIds);

        int[] memIds = new int[n];
        Assert.Equal(expectedHits, set.TryMatchBatchParallel(utf8Mems, memIds, maxDegreeOfParallelism: 4));
        Assert.Equal(expectedIds, memIds);
    }

    [Fact]
    public void GeneralPatternIndex_Tier2Filter_30kPatternsParity()
    {
        var patterns = new string[30_000];
        for (int i = 0; i < patterns.Length; i++)
            patterns[i] = $"*tok{i:D5}-mid*.example.com";

        WildcardSet set = WildcardSet.Create(patterns, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        string[] queries =
        [
            "a.TOK00000-MID.z.example.com",
            "a.tok14999-mid.z.example.com",
            "a.TOK29999-MID.z.example.com",
            "a.tok99999-mid.z.example.com",
            "unrelated.domain.org"
        ];

        int[] batchIds = new int[queries.Length];
        int hits = set.TryMatchBatch(queries, batchIds);
        Assert.Equal(3, hits);
        Assert.Equal(0, batchIds[0]);
        Assert.Equal(14999, batchIds[1]);
        Assert.Equal(29999, batchIds[2]);
        Assert.Equal(-1, batchIds[3]);
        Assert.Equal(-1, batchIds[4]);

        int[] all = new int[4];
        int allCount = set.MatchAll("a.TOK14999-MID.z.example.com", all);
        Assert.Equal(1, allCount);
        Assert.Equal(14999, all[0]);
    }

#if NET10_0_OR_GREATER
    private ref struct SpanCollectingVisitor : IWildcardMatchVisitor
    {
        private readonly Span<int> _dest;
        public int Count;
        private readonly int _limit;

        public SpanCollectingVisitor(Span<int> dest, int limit = int.MaxValue)
        {
            _dest = dest;
            Count = 0;
            _limit = limit;
        }

        public bool Visit(int patternId)
        {
            if (Count < _dest.Length)
                _dest[Count] = patternId;
            Count++;
            return Count < _limit;
        }
    }

    private ref struct ValueSumVisitor : IWildcardMatchVisitor<int>
    {
        public int Sum;
        public int Count;
        private readonly int _limit;

        public ValueSumVisitor(int limit = int.MaxValue)
        {
            Sum = 0;
            Count = 0;
            _limit = limit;
        }

        public bool Visit(int patternId, int value)
        {
            Sum += value;
            Count++;
            return Count < _limit;
        }
    }

    [Fact]
    public void MatchAll_RefStructVisitor_AllIndexShapesAndEarlyExit()
    {
        string[] patterns =
        [
            "sub.example.com",
            "*.example.com",
            "sub.*",
            "sub.*.com",
            "*example*"
        ];
        WildcardSet set = WildcardSet.Create(patterns, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        Span<int> buf = stackalloc int[16];
        var visitor = new SpanCollectingVisitor(buf);
        set.MatchAll("SUB.EXAMPLE.COM"u8, ref visitor);
        Assert.Equal(5, visitor.Count);
        int[] actualUtf8 = buf.Slice(0, visitor.Count).ToArray();
        Array.Sort(actualUtf8);
        Assert.Equal([0, 1, 2, 3, 4], actualUtf8);

        var charVisitor = new SpanCollectingVisitor(buf);
        set.MatchAll("SUB.EXAMPLE.COM".AsSpan(), ref charVisitor);
        Assert.Equal(5, charVisitor.Count);

        // Early exit (top-2)
        var top2 = new SpanCollectingVisitor(buf, limit: 2);
        set.MatchAll("SUB.EXAMPLE.COM"u8, ref top2);
        Assert.Equal(2, top2.Count);

        // Generic WildcardSet<TValue> ref struct visitor
        var valued = WildcardSet.Create(
        [
            new KeyValuePair<string, int>("sub.example.com", 10),
            new KeyValuePair<string, int>("*.example.com", 20),
            new KeyValuePair<string, int>("sub.*", 30),
        ], WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        var valVisitor = new ValueSumVisitor(int.MaxValue);
        valued.MatchAll("sub.example.com"u8, ref valVisitor);
        Assert.Equal(3, valVisitor.Count);
        Assert.Equal(60, valVisitor.Sum);

        var valEarly = new ValueSumVisitor(limit: 1);
        valued.MatchAll("sub.example.com", ref valEarly);
        Assert.Equal(1, valEarly.Count);
    }

    [Fact]
    public void EnumerateMatches_RefStructEnumerator_InlineAndPooledOverflow()
    {
        // 40 patterns that all match "target.example.com" -> exercises both inline (<=16) and pooled (>16) paths
        var patterns = new string[40];
        for (int i = 0; i < 40; i++)
            patterns[i] = i < 20 ? "target.example.com" : "*.example.com";

        WildcardSet set = WildcardSet.Create(patterns, WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);

        // 0 matches
        int zeroCount = 0;
        foreach (int _ in set.EnumerateMatches("nope.other.org"u8))
            zeroCount++;
        Assert.Equal(0, zeroCount);

        // Pooled overflow (> 16 matches) via UTF-8
        var idsUtf8 = new List<int>();
        foreach (int id in set.EnumerateMatches("TARGET.EXAMPLE.COM"u8))
            idsUtf8.Add(id);
        idsUtf8.Sort();
        Assert.Equal(40, idsUtf8.Count);
        for (int i = 0; i < 40; i++)
            Assert.Equal(i, idsUtf8[i]);

        // Pooled overflow via UTF-16 span
        var idsUtf16 = new List<int>();
        foreach (int id in set.EnumerateMatches("TARGET.EXAMPLE.COM".AsSpan()))
            idsUtf16.Add(id);
        idsUtf16.Sort();
        Assert.Equal(40, idsUtf16.Count);

        // Inline (<= 16 matches, 0 heap allocations)
        WildcardSet small = WildcardSet.Create(["a.com", "*.com", "a.*"], WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        var smallIds = new List<int>();
        foreach (int id in small.EnumerateMatches("A.COM"u8))
            smallIds.Add(id);
        smallIds.Sort();
        Assert.Equal([0, 1, 2], smallIds);
    }
#endif

    [Theory]
    [InlineData(WildcardOptions.None)]
    [InlineData(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant)]
    [InlineData(WildcardOptions.Singleline | WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant)]
    public void DelimitedSuffix_UnifiedIndex_FullApiParity(WildcardOptions options)
    {
        // >= 64 delimited *.domain patterns triggers unified ExactHashIndex delimited suffix mode,
        // plus one non-delimited suffix (*special-tail) that routes to RadixIndex.
        var patterns = new List<string>(90);
        for (int i = 0; i < 80; i++)
            patterns.Add($"*.blocked{i:D2}.example.com");
        patterns.Add("*special-tail");
        patterns.Add("exact.only.org");

        WildcardSet set = WildcardSet.Create(patterns, options);
        bool ignoreCase = (options & WildcardOptions.IgnoreCase) != 0;
        bool singleline = (options & WildcardOptions.Singleline) != 0;

        string longPrefix = new string('a', 70);
        string[] queries =
        [
            "sub.blocked00.example.com",
            "SUB.BLOCKED00.EXAMPLE.COM",
            "deep.nested.blocked79.example.com",
            $"{longPrefix}.blocked42.example.com", // > 64 bytes -> MatchDelimSuffixLong
            "caf\u00e9.blocked15.example.com",     // non-ASCII UTF-16 prefix matching ASCII *.suffix
            "bad\nline.blocked10.example.com",     // embedded LF before delimiter
            "blocked00.example.com",               // missing leading dot -> miss
            "foo.special-tail",                    // routed to RadixIndex
            "exact.only.org",
            "EXACT.ONLY.ORG",
            "benign.google.com",
            "short",
            ""
        ];

        byte[][] utf8Queries = queries.Select(Utf8).ToArray();
        ReadOnlyMemory<byte>[] memQueries = utf8Queries.Select(b => (ReadOnlyMemory<byte>)b).ToArray();

        int[] batchStr = new int[queries.Length];
        int[] batchArr = new int[queries.Length];
        int[] batchMem = new int[queries.Length];
        int hitsStr = set.TryMatchBatch(queries, batchStr);
        int hitsArr = set.TryMatchBatch(utf8Queries, batchArr);
        int hitsMem = set.TryMatchBatch(memQueries, batchMem);

        int expectedHits = 0;
        int[] allBuf = new int[16];
        for (int q = 0; q < queries.Length; q++)
        {
            string input = queries[q];
            var expected = new List<int>();
            for (int p = 0; p < patterns.Count; p++)
            {
                if (WildcardMatch.IsMatch(input, patterns[p], options))
                    expected.Add(p);
            }

            bool shouldMatch = expected.Count > 0;
            if (shouldMatch) expectedHits++;

            Assert.Equal(shouldMatch, set.IsMatch(input));
            Assert.Equal(shouldMatch, set.IsMatch(utf8Queries[q]));
            Assert.Equal(shouldMatch, set.TryMatch(input, out int pidStr));
            Assert.Equal(shouldMatch, set.TryMatch(utf8Queries[q], out int pidUtf8));

            if (shouldMatch)
            {
                Assert.Contains(pidStr, expected);
                Assert.Contains(pidUtf8, expected);
                Assert.Contains(batchStr[q], expected);
                Assert.Contains(batchArr[q], expected);
                Assert.Contains(batchMem[q], expected);
            }
            else
            {
                Assert.Equal(-1, pidStr);
                Assert.Equal(-1, pidUtf8);
                Assert.Equal(-1, batchStr[q]);
                Assert.Equal(-1, batchArr[q]);
                Assert.Equal(-1, batchMem[q]);
            }

            int allCount = set.MatchAll(input, allBuf);
            Assert.Equal(expected.Count, allCount);
            int[] actual = allBuf.Take(allCount).OrderBy(x => x).ToArray();
            Assert.Equal(expected, actual);

            // Explicitly verify embedded LF behavior
            if (q == 5)
                Assert.Equal(singleline, shouldMatch);
            if (q == 1)
                Assert.Equal(ignoreCase, shouldMatch);
        }

        Assert.Equal(expectedHits, hitsStr);
        Assert.Equal(expectedHits, hitsArr);
        Assert.Equal(expectedHits, hitsMem);
    }

    [Fact]
    public void UnifiedExactAndDelimitedSuffix_OverlappingKeysAndDuplicates_Parity()
    {
        var patterns = new List<string>(200);
        for (int i = 0; i < 80; i++)
        {
            patterns.Add($"host{i:D2}.example.com");
            patterns.Add($"*.host{i:D2}.example.com");
        }
        // Add duplicate exact and duplicate suffix entries
        patterns.Add("host05.example.com");
        patterns.Add("HOST05.EXAMPLE.COM");
        patterns.Add("*.host05.example.com");
        patterns.Add("*.HOST05.EXAMPLE.COM");
        patterns.Add("*.example.com");

        var opts = WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant;
        WildcardSet set = WildcardSet.Create(patterns, opts);

        string[] queries =
        [
            "host05.example.com",
            "HOST05.EXAMPLE.COM",
            "sub.host05.example.com",
            "a.b.host05.example.com",
            "other.example.com",
            "caf\u00e9.host05.example.com",
            "clean.unrelated.org"
        ];

        int[] allBuf = new int[32];
        byte[][] utf8 = queries.Select(Utf8).ToArray();
        int[] bStr = new int[queries.Length];
        int[] bArr = new int[queries.Length];
        set.TryMatchBatch(queries, bStr);
        set.TryMatchBatch(utf8, bArr);

        for (int q = 0; q < queries.Length; q++)
        {
            var expected = new List<int>();
            for (int p = 0; p < patterns.Count; p++)
                if (WildcardMatch.IsMatch(queries[q], patterns[p], opts))
                    expected.Add(p);

            Assert.Equal(expected.Count > 0, set.IsMatch(queries[q]));
            Assert.Equal(expected.Count > 0, set.IsMatch(utf8[q]));

            if (expected.Count > 0)
            {
                Assert.Contains(bStr[q], expected);
                Assert.Contains(bArr[q], expected);
            }
            else
            {
                Assert.Equal(-1, bStr[q]);
                Assert.Equal(-1, bArr[q]);
            }

            int cnt = set.MatchAll(queries[q], allBuf);
            Assert.Equal(expected.Count, cnt);
            Assert.Equal(expected, allBuf.Take(cnt).OrderBy(x => x).ToArray());

            int cntUtf8 = set.MatchAll(utf8[q], allBuf);
            Assert.Equal(expected.Count, cntUtf8);
            Assert.Equal(expected, allBuf.Take(cntUtf8).OrderBy(x => x).ToArray());
        }
    }

    [Fact]
    public void DelimitedSuffix_SubsumptionPruning_5kPatterns_MatchAllParity()
    {
        // Build >= 4,096 patterns where > 50% are nested subdomains of listed *.parent patterns,
        // triggering parallel Pass 3b subsumption pruning + _subsumed MatchAll side table.
        var patterns = new List<string>(6000);
        for (int i = 0; i < 1500; i++)
        {
            string root = $"dom{i:D4}.example.com";
            patterns.Add(root);
            patterns.Add($"*.{root}");
            patterns.Add($"sub.{root}");
            patterns.Add($"*.sub.{root}");
        }
        // Add duplicates on both primary and subsumed entries + an embedded-LF exact entry (must NOT be subsumed!)
        patterns.Add("*.dom0001.example.com");
        patterns.Add("sub.dom0001.example.com");
        patterns.Add("*.sub.dom0001.example.com");
        patterns.Add("bad\nprefix.dom0001.example.com");

        var opts = WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant;
        WildcardSet set = WildcardSet.Create(patterns, opts);

        string[] queries =
        [
            "dom0001.example.com",
            "sub.dom0001.example.com",
            "deep.sub.dom0001.example.com",
            "x.y.sub.dom1499.example.com",
            "bad\nprefix.dom0001.example.com",
            "bad\nother.dom0001.example.com",
            "caf\u00e9.dom0001.example.com",
            "clean.benign.org"
        ];

        byte[][] utf8 = queries.Select(Utf8).ToArray();
        int[] batchStr = new int[queries.Length];
        int[] batchArr = new int[queries.Length];
        set.TryMatchBatch(queries, batchStr);
        set.TryMatchBatch(utf8, batchArr);

        int[] allBuf = new int[32];
        for (int q = 0; q < queries.Length; q++)
        {
            var expected = new List<int>();
            for (int p = 0; p < patterns.Count; p++)
                if (WildcardMatch.IsMatch(queries[q], patterns[p], opts))
                    expected.Add(p);

            Assert.Equal(expected.Count > 0, set.IsMatch(queries[q]));
            Assert.Equal(expected.Count > 0, set.IsMatch(utf8[q]));

            if (expected.Count > 0)
            {
                Assert.Contains(batchStr[q], expected);
                Assert.Contains(batchArr[q], expected);
            }
            else
            {
                Assert.Equal(-1, batchStr[q]);
                Assert.Equal(-1, batchArr[q]);
            }

            int cnt = set.MatchAll(queries[q], allBuf);
            Assert.Equal(expected.Count, cnt);
            Assert.Equal(expected, allBuf.Take(cnt).OrderBy(x => x).ToArray());

#if NET10_0_OR_GREATER
            var enumIds = new List<int>();
            foreach (int id in set.EnumerateMatches(utf8[q]))
                enumIds.Add(id);
            enumIds.Sort();
            Assert.Equal(expected, enumIds);
#endif
        }
    }

    [Fact]
    public void ExactDeduplication_ParallelBuild_8kWithDuplicates_MatchAllParity()
    {
        var patterns = new List<string>(8000);
        for (int i = 0; i < 5000; i++)
            patterns.Add($"exact-host-{i:D5}.example.net");
        // 3,000 duplicates with mixed casing
        for (int i = 0; i < 3000; i++)
            patterns.Add(i % 2 == 0 ? $"EXACT-HOST-{i:D5}.EXAMPLE.NET" : $"exact-host-{i:D5}.example.net");

        var opts = WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant;
        WildcardSet set = WildcardSet.Create(patterns, opts);

        string[] queries = new string[64];
        for (int i = 0; i < 32; i++) queries[i] = $"exact-host-{i * 100:D5}.example.net";
        for (int i = 32; i < 64; i++) queries[i] = $"missing-host-{i:D5}.example.org";
        byte[][] utf8 = queries.Select(Utf8).ToArray();

        int[] bStr = new int[queries.Length];
        int[] bArr = new int[queries.Length];
        int hitsStr = set.TryMatchBatch(queries, bStr);
        int hitsArr = set.TryMatchBatch(utf8, bArr);
        Assert.Equal(32, hitsStr);
        Assert.Equal(32, hitsArr);

        int[] allBuf = new int[8];
        // Index 0..2999 appear twice (at i and 5000 + i)
        int c0 = set.MatchAll("EXACT-HOST-00000.EXAMPLE.NET", allBuf);
        Assert.Equal(2, c0);
        Assert.Equal([0, 5000], allBuf.Take(2).OrderBy(x => x).ToArray());

        // Index 4500 appears once
        int c4500 = set.MatchAll("exact-host-04500.example.net", allBuf);
        Assert.Equal(1, c4500);
        Assert.Equal(4500, allBuf[0]);
    }

    [Theory]
    [InlineData(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant)]
    [InlineData(WildcardOptions.None)]
    [InlineData(WildcardOptions.Singleline | WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant)]
    public void GeneralPatternIndex_PureContainsAndAnchor8_EdgeCases(WildcardOptions options)
    {
        string[] patterns =
        [
            "*abcd*",                     // 4-char literal (no Anchor8, PureContains active)
            "*wxyz123*",                  // 7-char literal (no Anchor8, PureContains active)
            "*tracker-analytics-v2*",     // >= 8-char literal (Anchor8 + PureContains active)
            "*prefix-run*suffix-run*",    // multi-star (Anchor8 active, PureContains inactive)
        ];

        WildcardSet set = WildcardSet.Create(patterns, options);
        string[] queries =
        [
            "xxABCDyy",
            "xxabcdyy",
            "a-wxyz123-b",
            "tracker-wrong-then-tracker-analytics-v2-end", // repeated quadgram, 2nd occurrence matches!
            "TRACKER-ANALYTICS-V2",
            "first\ntracker-analytics-v2\nlast",           // LF tests Singleline vs default
            "xx-prefix-run-middle-suffix-run-yy",
            "completely-unrelated-string"
        ];

        int[] allBuf = new int[8];
        for (int q = 0; q < queries.Length; q++)
        {
            string input = queries[q];
            var expected = new List<int>();
            for (int p = 0; p < patterns.Length; p++)
                if (WildcardMatch.IsMatch(input, patterns[p], options))
                    expected.Add(p);

            Assert.Equal(expected.Count > 0, set.IsMatch(input));
            Assert.Equal(expected.Count > 0, set.IsMatch(Utf8(input)));

            int cnt = set.MatchAll(input, allBuf);
            Assert.Equal(expected.Count, cnt);
            Assert.Equal(expected, allBuf.Take(cnt).OrderBy(x => x).ToArray());
        }
    }

    [Fact]
    public void LargeSequentialSuffixPatterns_SharedCommonSuffix_NoHangAndZeroAlloc()
    {
        // Regression test for v2.8.0 hang when 200,000 sequential *.host{i}.example.com patterns share
        // the same 8-byte prefix+suffix partial hash groups.
        var builder = new WildcardSetBuilder(WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant);
        for (int i = 0; i < 200_000; i++)
            builder.Add(Encoding.UTF8.GetBytes($"*.host{i}.example.com"));
        builder.Add("plain.example.com"u8);

        WildcardSet set = builder.Compile();

        Assert.True(set.IsMatch("a.b.host199999.example.com".AsSpan()));
        Assert.True(set.IsMatch("A.B.HOST0.EXAMPLE.COM".AsSpan()));
        Assert.True(set.IsMatch("sub.host100042.example.com".AsSpan()));
        Assert.True(set.IsMatch("plain.example.com".AsSpan()));
        Assert.True(set.IsMatch("PLAIN.EXAMPLE.COM".AsSpan()));
        Assert.False(set.IsMatch("host199999.example.com".AsSpan()));
        Assert.False(set.IsMatch("a.host200000.example.com".AsSpan()));
        Assert.False(set.IsMatch("sub.plain.example.com".AsSpan()));
        Assert.False(set.IsMatch("unrelated.domain.org".AsSpan()));

        // Verify UTF-8 parity too
        Assert.True(set.IsMatch("a.b.host199999.example.com"u8));
        Assert.False(set.IsMatch("host199999.example.com"u8));
        Assert.False(set.IsMatch("a.host200000.example.com"u8));

        // Verify zero-allocation IsMatch(ReadOnlySpan<char>) after JIT warmup
        ReadOnlySpan<char> hitSpan = "a.b.host199999.example.com".AsSpan();
        ReadOnlySpan<char> missSpan = "a.host200000.example.com".AsSpan();
        for (int i = 0; i < 64; i++)
        {
            _ = set.IsMatch(hitSpan);
            _ = set.IsMatch(missSpan);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Assert.True(set.IsMatch(hitSpan));
            Assert.False(set.IsMatch(missSpan));
        }
        long after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, after - before);
    }
}

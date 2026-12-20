using System.Text;
using BenchmarkDotNet.Attributes;
using Tedd;

namespace Tedd.WildcardMatchBenchmark;

/// <summary>
/// Real-world 1M–2.16M DNS blocklist benchmarks for <see cref="WildcardSet"/>.
/// Loads the 31-list blocklist dataset from <c>WILDCARD_BLOCKLIST_DIR</c> (or
/// <c>D:\Workspaces\AI\WildcardMatch-Benchmarks\data</c>) when present, and otherwise
/// synthesizes a deterministic dataset matching the measured real-world statistics
/// (1,394,486 raw / 1,079,387 unique domains, 22.6% duplicates, 47.9% subdomain hierarchy,
/// avg length 21.8 chars, realistic TLD &amp; label-count distribution).
/// </summary>
[MemoryDiagnoser]
public class WildcardSetBlocklistBenchmarks
{
    private const int QueryCount = 65536;
    private const int QueryMask = QueryCount - 1;
    private const int BatchSize = 4096;
    private static readonly WildcardOptions Opts = WildcardOptions.IgnoreCase | WildcardOptions.CultureInvariant;

    private byte[] _allDelimitedUtf8 = null!;
    private byte[] _suffixDelimitedUtf8 = null!;
    private byte[] _dualDelimitedUtf8 = null!;

    private WildcardSet _exactUniqueSet = null!;
    private WildcardSet _suffixUniqueSet = null!;
    private WildcardSet _dualSet = null!;
    private WildcardSet _mixedSet = null!;

    private byte[][] _missQBytes = null!;
    private byte[][] _exactMix10Bytes = null!;
    private string[] _exactMix10 = null!;
    private byte[][] _batchExactBytes = null!;
    private string[] _batchExact = null!;

    private byte[][] _subMix10Bytes = null!;
    private byte[][] _batchSubBytes = null!;

    private byte[][] _dualMix10Bytes = null!;
    private string[] _dualMix10 = null!;
    private byte[][] _batchDualBytes = null!;

    private byte[][] _mixedSetBytes = null!;
    private int[] _batchOut = null!;
    private int _cursor;

    [GlobalSetup]
    public void Setup()
    {
        (string[] allDomains, string[] uniqueDomains) = LoadOrSynthesizeBlocklistData();
        int n = uniqueDomains.Length;
        var uniqueLookup = new HashSet<string>(uniqueDomains, StringComparer.OrdinalIgnoreCase);

        _allDelimitedUtf8 = Encoding.UTF8.GetBytes(string.Join('\n', allDomains));
        byte[] uniqueDelimitedUtf8 = Encoding.UTF8.GetBytes(string.Join('\n', uniqueDomains));

        var sbSuffix = new StringBuilder(uniqueDelimitedUtf8.Length + n * 2);
        var sbDual = new StringBuilder(uniqueDelimitedUtf8.Length * 2 + n * 3);
        var sbMixed = new StringBuilder(uniqueDelimitedUtf8.Length + n * 2);
        var mixedPrefixes = new List<string>(n / 18);
        var mixedGenerals = new List<string>(n / 18);

        for (int i = 0; i < n; i++)
        {
            string dom = uniqueDomains[i];
            if (i > 0)
            {
                sbSuffix.Append('\n');
                sbDual.Append('\n');
                sbMixed.Append('\n');
            }
            sbSuffix.Append("*.").Append(dom);
            sbDual.Append(dom).Append("\n*.").Append(dom);

            int mod = i % 20;
            if (mod < 14)
            {
                sbMixed.Append(dom);
            }
            else if (mod < 18)
            {
                sbMixed.Append("*.").Append(dom);
            }
            else if (mod == 18)
            {
                int cut = Math.Min(dom.Length, Math.Max(10, dom.IndexOf('.') + 5));
                string pref = dom[..cut];
                sbMixed.Append(pref).Append('*');
                mixedPrefixes.Add(pref);
            }
            else
            {
                int lastDot = dom.LastIndexOf('.');
                string core = lastDot >= 8 ? dom[..lastDot] : dom;
                sbMixed.Append('*').Append(core).Append('*');
                mixedGenerals.Add(core);
            }
        }

        _suffixDelimitedUtf8 = Encoding.UTF8.GetBytes(sbSuffix.ToString());
        _dualDelimitedUtf8 = Encoding.UTF8.GetBytes(sbDual.ToString());
        byte[] mixedDelimitedUtf8 = Encoding.UTF8.GetBytes(sbMixed.ToString());

        _exactUniqueSet = WildcardSet.CreateDelimited(uniqueDelimitedUtf8, (byte)'\n', Opts);
        _suffixUniqueSet = WildcardSet.CreateDelimited(_suffixDelimitedUtf8, (byte)'\n', Opts);
        _dualSet = WildcardSet.CreateDelimited(_dualDelimitedUtf8, (byte)'\n', Opts);
        _mixedSet = WildcardSet.CreateDelimited(mixedDelimitedUtf8, (byte)'\n', Opts);

        var rng = new Random(42);
        string[] benign =
        [
            "www.google.com", "mail.google.com", "github.com", "api.github.com",
            "www.microsoft.com", "outlook.office365.com", "www.apple.com", "www.amazon.com",
            "en.wikipedia.org", "stackoverflow.com", "www.cloudflare.com", "dns.quad9.net"
        ];
        string[] missTlds = ["com", "net", "org", "no", "io", "dev", "co.uk", "de", "se", "eu"];
        string[] missSubs = ["www", "api", "cdn", "mail", "app", "static", "img", "auth", "edge", "blog"];

        bool MatchesAny(string q)
        {
            if (uniqueLookup.Contains(q)) return true;
            int dot = q.IndexOf('.');
            while (dot >= 0)
            {
                if (uniqueLookup.Contains(q[(dot + 1)..])) return true;
                dot = q.IndexOf('.', dot + 1);
            }
            return false;
        }

        string[] missQ = new string[QueryCount];
        int filled = 0;
        while (filled < QueryCount)
        {
            string q = rng.Next(4) == 0
                ? (rng.Next(2) == 0 ? $"s{rng.Next(9999)}.{benign[rng.Next(benign.Length)]}" : benign[rng.Next(benign.Length)])
                : $"{missSubs[rng.Next(missSubs.Length)]}.benign-site-{rng.Next(1_000_000)}.{missTlds[rng.Next(missTlds.Length)]}";
            if (!MatchesAny(q))
                missQ[filled++] = q;
        }
        _missQBytes = missQ.Select(Encoding.UTF8.GetBytes).ToArray();

        _exactMix10 = new string[QueryCount];
        string[] subMix10 = new string[QueryCount];
        _dualMix10 = new string[QueryCount];
        string[] mixedSetQ = new string[QueryCount];

        for (int i = 0; i < QueryCount; i++)
        {
            if (i % 10 == 0)
            {
                string hit = uniqueDomains[rng.Next(n)];
                _exactMix10[i] = hit;
                subMix10[i] = $"sub{i & 255}.{hit}";
                _dualMix10[i] = (i & 1) == 0 ? hit : $"sub{i & 255}.{hit}";

                int kind = (i / 10) & 3;
                mixedSetQ[i] = kind switch
                {
                    0 => uniqueDomains[rng.Next(n)],
                    1 => $"sub{i & 255}.{uniqueDomains[rng.Next(n)]}",
                    2 => $"{mixedPrefixes[rng.Next(mixedPrefixes.Count)]}xyz.org",
                    _ => $"p.{mixedGenerals[rng.Next(mixedGenerals.Count)]}.q"
                };
            }
            else
            {
                _exactMix10[i] = missQ[i];
                subMix10[i] = missQ[i];
                _dualMix10[i] = missQ[i];
                mixedSetQ[i] = missQ[i];
            }
        }

        _exactMix10Bytes = _exactMix10.Select(Encoding.UTF8.GetBytes).ToArray();
        _subMix10Bytes = subMix10.Select(Encoding.UTF8.GetBytes).ToArray();
        _dualMix10Bytes = _dualMix10.Select(Encoding.UTF8.GetBytes).ToArray();
        _mixedSetBytes = mixedSetQ.Select(Encoding.UTF8.GetBytes).ToArray();

        _batchExact = _exactMix10[..BatchSize];
        _batchExactBytes = _exactMix10Bytes[..BatchSize];
        _batchSubBytes = _subMix10Bytes[..BatchSize];
        _batchDualBytes = _dualMix10Bytes[..BatchSize];
        _batchOut = new int[BatchSize];
    }

    private static (string[] All, string[] Unique) LoadOrSynthesizeBlocklistData()
    {
        string? dir = Environment.GetEnvironmentVariable("WILDCARD_BLOCKLIST_DIR");
        if (string.IsNullOrEmpty(dir))
            dir = @"D:\Workspaces\AI\WildcardMatch-Benchmarks\data";

        string allPath = Path.Combine(dir, "all_domains.txt");
        string uniquePath = Path.Combine(dir, "unique_domains.txt");
        if (File.Exists(allPath) && File.Exists(uniquePath))
            return (File.ReadAllLines(allPath), File.ReadAllLines(uniquePath));

        // Deterministic fallback matching the measured statistics of the 31 active DNS blocklists.
        const int uniqueCount = 1_079_387;
        const int rootCount = 562_010;
        const int dupCount = 315_099;
        var rng = new Random(1337);
        string[] tlds = ["com", "com", "com", "com", "com", "net", "org", "xyz", "info", "ru", "top", "co", "io"];
        string[] subs = ["www", "ads", "track", "cdn", "api", "m", "click", "analytics", "pixel", "static"];

        string[] unique = new string[uniqueCount];
        for (int i = 0; i < rootCount; i++)
            unique[i] = $"dom{i:X6}-host.{tlds[rng.Next(tlds.Length)]}";
        for (int i = rootCount; i < uniqueCount; i++)
            unique[i] = $"{subs[rng.Next(subs.Length)]}{i & 31}.{unique[rng.Next(rootCount)]}";

        string[] all = new string[uniqueCount + dupCount];
        Array.Copy(unique, all, uniqueCount);
        for (int i = 0; i < dupCount; i++)
            all[uniqueCount + i] = unique[rng.Next(uniqueCount)];

        return (all, unique);
    }

    [Benchmark]
    public bool Exact_1079k_Utf8_Miss() => _exactUniqueSet.IsMatch(_missQBytes[_cursor++ & QueryMask]);

    [Benchmark]
    public bool Exact_1079k_Utf8_Mixed10() => _exactUniqueSet.IsMatch(_exactMix10Bytes[_cursor++ & QueryMask]);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Exact_1079k_Batch4096_Utf8() => _exactUniqueSet.TryMatchBatch(_batchExactBytes, _batchOut);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Exact_1079k_Batch4096_Utf16() => _exactUniqueSet.TryMatchBatch(_batchExact, _batchOut);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Exact_1079k_BatchParallel_Utf8() => _exactUniqueSet.TryMatchBatchParallel(_batchExactBytes, _batchOut);

    [Benchmark]
    public bool Suffix_1079k_Utf8_Miss() => _suffixUniqueSet.IsMatch(_missQBytes[_cursor++ & QueryMask]);

    [Benchmark]
    public bool Suffix_1079k_Utf8_Mixed10() => _suffixUniqueSet.IsMatch(_subMix10Bytes[_cursor++ & QueryMask]);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Suffix_1079k_Batch4096_Utf8() => _suffixUniqueSet.TryMatchBatch(_batchSubBytes, _batchOut);

    [Benchmark]
    public bool Dual_2158k_Utf8_Miss() => _dualSet.IsMatch(_missQBytes[_cursor++ & QueryMask]);

    [Benchmark]
    public bool Dual_2158k_Utf8_Mixed10() => _dualSet.IsMatch(_dualMix10Bytes[_cursor++ & QueryMask]);

    [Benchmark]
    public bool Dual_2158k_Utf16_Mixed10() => _dualSet.IsMatch(_dualMix10[_cursor++ & QueryMask]);

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Dual_2158k_Batch4096_Utf8() => _dualSet.TryMatchBatch(_batchDualBytes, _batchOut);

    [Benchmark]
    public bool Mixed_1079k_Utf8_Mixed10() => _mixedSet.IsMatch(_mixedSetBytes[_cursor++ & QueryMask]);

    [Benchmark]
    public int Compile_ExactRaw_1394k() => WildcardSet.CreateDelimited(_allDelimitedUtf8, (byte)'\n', Opts).Count;

    [Benchmark]
    public int Compile_Suffix_1079k() => WildcardSet.CreateDelimited(_suffixDelimitedUtf8, (byte)'\n', Opts).Count;

    [Benchmark]
    public int Compile_Dual_2158k() => WildcardSet.CreateDelimited(_dualDelimitedUtf8, (byte)'\n', Opts).Count;
}

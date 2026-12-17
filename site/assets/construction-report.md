```

BenchmarkDotNet v0.15.8, Windows 11 (10.0.26200.10251/25H2/2025Update/HudsonValley2)
AMD Ryzen 9 5950X 3.40GHz, 1 CPU, 32 logical and 16 physical cores
.NET SDK 11.0.101
  [Host]     : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3
  Job-ZMHJYT : .NET 10.0.16 (10.0.16, 10.0.1626.57010), X64 RyuJIT x86-64-v3

Affinity=01000000000000000000000000000000  EnvironmentVariables=DOTNET_TieredCompilation=0  IterationCount=10
IterationTime=100ms  LaunchCount=3  WarmupCount=3

```
| Method            | Pattern       | Mean         | Error        | StdDev       | Ratio  | RatioSD | Gen0   | Allocated | Alloc Ratio |
|------------------ |-------------- |-------------:|-------------:|-------------:|-------:|--------:|-------:|----------:|------------:|
| **TeddDirectReused**  | ***a?c*e***       |    **151.00 ns** |    **10.244 ns** |    **15.333 ns** |   **1.01** |    **0.14** | **0.0191** |     **336 B** |        **1.00** |
| TeddRegexReused   | *a?c*e*       |  2,774.25 ns |   196.057 ns |   293.449 ns |  18.56 |    2.69 | 0.0950 |    1944 B |        5.79 |
| TeddRegexCompiled | *a?c*e*       | 20,972.20 ns | 1,693.570 ns | 2,534.856 ns | 140.28 |   21.86 | 0.6260 |   12640 B |       37.62 |
| DotNetGlob        | *a?c*e*       |  1,095.24 ns |    94.869 ns |   139.057 ns |   7.33 |    1.18 | 0.0979 |    1792 B |        5.33 |
|                   |               |              |              |              |        |         |        |           |             |
| **TeddDirectReused**  | **report-??.txt** |     **80.06 ns** |     **6.059 ns** |     **9.069 ns** |   **1.01** |    **0.16** | **0.0157** |     **272 B** |        **1.00** |
| TeddRegexReused   | report-??.txt |  2,406.10 ns |   201.449 ns |   295.281 ns |  30.42 |    4.99 | 0.1102 |    1944 B |        7.15 |
| TeddRegexCompiled | report-??.txt | 13,400.80 ns | 1,039.285 ns | 1,555.552 ns | 169.45 |   27.01 | 0.4688 |    8368 B |       30.76 |
| DotNetGlob        | report-??.txt |    875.91 ns |    63.406 ns |    92.939 ns |  11.08 |    1.69 | 0.0544 |     976 B |        3.59 |

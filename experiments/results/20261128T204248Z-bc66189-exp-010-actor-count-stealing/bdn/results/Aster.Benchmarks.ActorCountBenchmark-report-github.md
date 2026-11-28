```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-YZPFYX : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0,ASTER_WORKERS=4,ASTER_THROUGHPUT=1,ASTER_SCHEDULER=WorkStealing  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method | Actors | Mean      | Error     | StdDev    | Median    | Allocated |
|------- |------- |----------:|----------:|----------:|----------:|----------:|
| **Hop**    | **10**     | **171.72 ns** | **14.402 ns** | **21.111 ns** | **167.09 ns** |         **-** |
| **Hop**    | **100**    |  **84.15 ns** |  **7.740 ns** | **11.585 ns** |  **80.42 ns** |         **-** |
| **Hop**    | **1000**   |  **42.99 ns** |  **3.868 ns** |  **5.670 ns** |  **40.35 ns** |         **-** |
| **Hop**    | **10000**  |  **52.87 ns** |  **5.499 ns** |  **7.886 ns** |  **48.48 ns** |         **-** |
| **Hop**    | **100000** |  **76.50 ns** |  **2.356 ns** |  **3.303 ns** |  **75.42 ns** |         **-** |

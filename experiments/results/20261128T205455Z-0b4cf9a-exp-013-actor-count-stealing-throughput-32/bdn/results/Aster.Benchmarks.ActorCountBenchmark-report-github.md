```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-XWOMHV : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0,ASTER_WORKERS=4,ASTER_THROUGHPUT=32,ASTER_SCHEDULER=WorkStealing  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method | Actors | Mean     | Error     | StdDev    | Allocated |
|------- |------- |---------:|----------:|----------:|----------:|
| **Hop**    | **10**     | **76.54 ns** | **10.353 ns** | **15.175 ns** |         **-** |
| **Hop**    | **100**    | **66.35 ns** |  **2.007 ns** |  **2.942 ns** |         **-** |
| **Hop**    | **1000**   | **45.61 ns** |  **2.437 ns** |  **3.495 ns** |         **-** |
| **Hop**    | **10000**  | **37.68 ns** |  **0.921 ns** |  **1.291 ns** |         **-** |
| **Hop**    | **100000** | **76.15 ns** |  **5.076 ns** |  **7.115 ns** |         **-** |

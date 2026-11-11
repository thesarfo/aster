```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-NMITHA : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0,ASTER_WORKERS=4,ASTER_THROUGHPUT=1  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method | Actors | Mean     | Error    | StdDev   | Allocated |
|------- |------- |---------:|---------:|---------:|----------:|
| **Hop**    | **10**     | **306.0 ns** |  **4.78 ns** |  **7.15 ns** |         **-** |
| **Hop**    | **100**    | **352.1 ns** |  **3.90 ns** |  **5.59 ns** |         **-** |
| **Hop**    | **1000**   | **372.6 ns** | **11.78 ns** | **17.27 ns** |         **-** |
| **Hop**    | **10000**  | **378.3 ns** | **26.06 ns** | **36.54 ns** |         **-** |
| **Hop**    | **100000** | **354.0 ns** |  **1.75 ns** |  **2.45 ns** |         **-** |

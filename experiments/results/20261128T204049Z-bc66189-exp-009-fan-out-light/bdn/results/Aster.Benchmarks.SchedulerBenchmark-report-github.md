```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-NMITHA : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0,ASTER_WORKERS=4,ASTER_THROUGHPUT=1  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method      | Scheduler    | Mean     | Error    | StdDev   | Allocated |
|------------ |------------- |---------:|---------:|---------:|----------:|
| **FanOutLight** | **SharedQueue**  | **333.5 ns** | **38.07 ns** | **52.11 ns** |         **-** |
| **FanOutLight** | **WorkStealing** | **273.5 ns** | **11.91 ns** | **17.09 ns** |         **-** |

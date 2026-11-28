```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-BNMUGL : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0,ASTER_WORKERS=4,ASTER_THROUGHPUT=32  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method      | Scheduler    | Mean     | Error   | StdDev  | Allocated |
|------------ |------------- |---------:|--------:|--------:|----------:|
| **FanOutLight** | **SharedQueue**  | **209.0 ns** | **3.71 ns** | **5.32 ns** |         **-** |
| **FanOutLight** | **WorkStealing** | **213.9 ns** | **5.48 ns** | **7.31 ns** |         **-** |

```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-LPFAQU : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method     | Mean      | Error    | StdDev   | Median   | Gen0   | Gen1   | Allocated |
|----------- |----------:|---------:|---------:|---------:|-------:|-------:|----------:|
| One        | 20.882 μs | 2.990 μs | 4.289 μs | 20.91 μs | 0.0388 |      - |     474 B |
| Concurrent |  8.306 μs | 3.291 μs | 4.823 μs | 10.50 μs | 0.0521 | 0.0104 |     483 B |

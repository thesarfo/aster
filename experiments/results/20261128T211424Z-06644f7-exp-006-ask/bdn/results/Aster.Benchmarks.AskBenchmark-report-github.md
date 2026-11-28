```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-LPFAQU : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method     | Mean     | Error    | StdDev   | Gen0   | Gen1   | Allocated |
|----------- |---------:|---------:|---------:|-------:|-------:|----------:|
| One        | 37.84 μs | 2.582 μs | 3.785 μs | 0.0332 |      - |     435 B |
| Concurrent | 12.76 μs | 0.966 μs | 1.446 μs | 0.0500 | 0.0125 |     443 B |

```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-WEVCOT : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0  IterationCount=15  IterationTime=1s  
LaunchCount=5  WarmupCount=5  

```
| Method    | Mean     | Error    | StdDev   | Allocated |
|---------- |---------:|---------:|---------:|----------:|
| RoundTrip | 93.85 ns | 3.903 ns | 9.574 ns |         - |

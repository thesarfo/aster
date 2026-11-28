```

BenchmarkDotNet v0.15.8, macOS Tahoe 26.6 (25G72) [Darwin 25.6.0]
Apple M5, 1 CPU, 10 logical and 10 physical cores
.NET SDK 10.0.403
  [Host]     : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a
  Job-LPFAQU : .NET 10.0.14 (10.0.14, 10.0.1426.52326), Arm64 RyuJIT armv8.0-a

EnvironmentVariables=DOTNET_gcServer=0,DOTNET_gcConcurrent=0  IterationCount=10  IterationTime=1s  
LaunchCount=3  WarmupCount=5  

```
| Method | Store      | Load    | Clients | Mean        | Error     | StdDev    | Gen0   | Gen1   | Gen2   | Allocated |
|------- |----------- |-------- |-------- |------------:|----------:|----------:|-------:|-------:|-------:|----------:|
| **Run**    | **KvStore**    | **Uniform** | **4**       |   **873.82 ns** |  **6.272 ns** |  **8.995 ns** | **0.0880** | **0.0190** | **0.0020** |     **732 B** |
| **Run**    | **KvStore**    | **Uniform** | **256**     |   **713.00 ns** | **66.496 ns** | **95.367 ns** | **0.0883** | **0.0350** | **0.0017** |     **732 B** |
| **Run**    | **KvStore**    | **HotKeys** | **4**       | **1,836.99 ns** | **51.415 ns** | **76.956 ns** | **0.0875** | **0.0025** |      **-** |     **732 B** |
| **Run**    | **KvStore**    | **HotKeys** | **256**     |   **850.97 ns** | **27.683 ns** | **40.577 ns** | **0.0882** | **0.0300** |      **-** |     **732 B** |
| **Run**    | **ShardedMap** | **Uniform** | **4**       |    **40.23 ns** |  **1.594 ns** |  **2.234 ns** | **0.0048** | **0.0016** |      **-** |      **40 B** |
| **Run**    | **ShardedMap** | **Uniform** | **256**     |    **45.15 ns** |  **0.354 ns** |  **0.508 ns** | **0.0048** | **0.0024** |      **-** |      **40 B** |
| **Run**    | **ShardedMap** | **HotKeys** | **4**       |    **47.85 ns** |  **0.706 ns** |  **0.966 ns** | **0.0048** |      **-** |      **-** |      **40 B** |
| **Run**    | **ShardedMap** | **HotKeys** | **256**     |    **76.34 ns** |  **0.364 ns** |  **0.534 ns** | **0.0048** | **0.0005** |      **-** |      **40 B** |

using BenchmarkDotNet.Attributes;

namespace Aster.Benchmarks;

// Measures BenchmarkDotNet's own call overhead on this machine. Every later result sits on top of
// this floor, so it gets recorded for each hardware setup.
[MemoryDiagnoser]
public class EmptyBenchmark
{
    [Benchmark]
    public void Empty()
    {
    }
}

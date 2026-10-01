# Aster

A single-node actor runtime in C#, built to measure how actor scheduling, mailbox design and
allocation affect throughput and tail latency.

## Build

Needs the .NET 10 SDK.

```bash
dotnet build -c Release
```

## Run a benchmark

```bash
scripts/bench.sh experiments/configs/m0-empty.conf
```

Each run writes its config, a machine description and the BenchmarkDotNet results to
`experiments/results/<time>-<commit>-<config>/`. Commit that folder with the experiment entry.

## Layout

- `src/Aster/` the runtime library
- `bench/Aster.Benchmarks/` BenchmarkDotNet benchmarks
- `experiments/configs/` run configs, one per experiment
- `experiments/results/` raw results, committed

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

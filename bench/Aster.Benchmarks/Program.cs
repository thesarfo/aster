using Aster.Benchmarks;
using BenchmarkDotNet.Running;

if (args is ["overload", .. var rest])
{
    OverloadExperiment.Run(rest);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

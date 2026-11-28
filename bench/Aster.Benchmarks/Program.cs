using Aster.Benchmarks;
using BenchmarkDotNet.Running;

if (args is ["overload", .. var rest])
{
    OverloadExperiment.Run(rest);
    return;
}

if (args is ["locality", .. var localityArgs])
{
    LocalityExperiment.Run(localityArgs);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

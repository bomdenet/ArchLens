using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;

namespace ArchLens.Benchmarks;

internal static class Program
{
    private static void Main(string[] args)
    {
        var skipInProcessDefault = args.Any(a =>
            a.Equals("--inProcess", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--toolchain", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--list", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("-h", StringComparison.OrdinalIgnoreCase));
        var effectiveArgs = skipInProcessDefault ? args : [.. args, "--inProcess"];
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(effectiveArgs, DefaultConfig.Instance);
    }
}

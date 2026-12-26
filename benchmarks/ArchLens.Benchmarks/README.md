# ArchLens Benchmarks

BenchmarkDotNet suite for tracking CPU and memory regressions across large solution graphs (`60` projects, `1,200` types by default) and IL/metadata extraction.

## Running

```bash
# Run synthetic 60-project analysis, cycle, dead-code, rule-check, and diff benchmarks
dotnet run -c Release --project benchmarks/ArchLens.Benchmarks -- --filter "*SyntheticGraphBenchmarks*"

# Run IL/metadata extraction benchmark on the compiled output directory
dotnet run -c Release --project benchmarks/ArchLens.Benchmarks -- --filter "*MetadataExtractionBenchmarks*"

# Quick smoke check (dry job)
dotnet run -c Release --project benchmarks/ArchLens.Benchmarks -- --job dry --filter "*PublicApiBreakingDiff*"
```

`Program.cs` enables `--inProcess` by default because `BenchmarkDotNet 0.15.8` does not yet recognize the `net11.0` runtime moniker in its out-of-process `CsProjCoreToolchain` validator.

For ad-hoc CLI phase timings (resolve, workspace load, compile, extraction, cache lookup/persist, finalize), pass `--verbose` to any `archlens` command; timing lines are printed to `stderr` so `stdout` JSON/SARIF/text payloads remain clean.

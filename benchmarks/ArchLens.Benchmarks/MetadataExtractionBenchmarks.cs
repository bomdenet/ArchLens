using ArchLens.Extraction.Metadata;
using ArchLens.Model;
using BenchmarkDotNet.Attributes;

namespace ArchLens.Benchmarks;

[MemoryDiagnoser]
public class MetadataExtractionBenchmarks
{
    private string _targetDir = null!;
    private MetadataCodeGraphExtractor _extractor = null!;

    [GlobalSetup]
    public void Setup()
    {
        _targetDir = AppContext.BaseDirectory;
        _extractor = new MetadataCodeGraphExtractor();
    }

    [Benchmark]
    public Task<ArchitectureSnapshot> ExtractCurrentBinDirectory() =>
        _extractor.ExtractAsync(_targetDir, new ExtractionOptions(IncludeMethods: true));
}

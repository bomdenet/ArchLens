using System.Diagnostics;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ModelContextProtocol.Protocol;
using TypeKind = ArchLens.Model.TypeKind;


namespace ArchLens.Tests;

internal static class EvaluationTestHelpers
{
    internal static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "archlens-eval-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    internal static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

internal sealed class ThrowingTestRule : IArchitectureRule
{
    public string Id => "THROW-1";
    public string Name => "Throwing test rule";
    public string Description => "Always throws";
    public RuleSeverity Severity => RuleSeverity.Error;
    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics) =>
        throw new InvalidOperationException("boom");
}

internal sealed class ConcurrencyTrackingExtractor(CodeGraph graph) : ICodeGraphExtractor
{
    private int _active;
    public int MaxConcurrent { get; private set; }
    public string Name => "Stub";
    public bool CanHandle(string targetPath) => true;
    public async Task<ArchitectureSnapshot> ExtractAsync(string targetPath, ExtractionOptions? options = null, CancellationToken cancellationToken = default)
    {
        var current = Interlocked.Increment(ref _active);
        if (current > MaxConcurrent) MaxConcurrent = current;
        try
        {
            await Task.Delay(80, cancellationToken);
            return new ArchitectureSnapshot("conc-snap", targetPath, DateTimeOffset.UtcNow, graph);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }
}

internal sealed class FixedMethodCustomMetricCalculator : ICustomMetricCalculator
{
    public string MetricName => "custom_score";
    public string Description => "Test custom metric";
    public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph) =>
        graph.GetNodes(NodeKind.Method).ToDictionary(m => m.Id, _ => 42.0, StringComparer.Ordinal);
}

internal sealed class StubGraphExtractor(CodeGraph graph, string name = "Stub") : ICodeGraphExtractor
{
    public string Name => name;
    public bool CanHandle(string targetPath) => true;
    public Task<ArchitectureSnapshot> ExtractAsync(string targetPath, ExtractionOptions? options = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ArchitectureSnapshot("stub-snap", targetPath, DateTimeOffset.UtcNow, graph));
}

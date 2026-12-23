using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class RuleCheckCoordinator
{
    public static RuleCheckReport CheckRules(
        MetricsEngine metricsEngine,
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        CodeGraph graph,
        IEnumerable<IArchitectureRule> rules,
        int maxViolations = 100,
        bool includeAnalyzerDiagnostics = false,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        bool excludeDegradedProjects = true,
        string? rootNamespace = null,
        RuleSeverity? minAnalyzerSeverity = null)
    {
        var mergedDetectors = MergeDetectors(baseDetectors, extraEntryPointDetectors);
        return RuleCheckPipeline.Run(
            metricsEngine,
            mergedDetectors,
            graph,
            rules,
            maxViolations,
            includeAnalyzerDiagnostics,
            extraMetricCalculators,
            excludeDegradedProjects,
            rootNamespace,
            minAnalyzerSeverity);
    }

    public static IReadOnlyList<IEntryPointDetector>? MergeDetectors(
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        IEnumerable<IEntryPointDetector>? extraDetectors)
    {
        var extraList = extraDetectors?.ToList();
        if ((extraList is null || extraList.Count == 0) && baseDetectors.Count == 0)
        {
            return null;
        }

        if (extraList is null || extraList.Count == 0)
        {
            return baseDetectors;
        }

        if (baseDetectors.Count == 0)
        {
            return extraList;
        }

        return [.. baseDetectors, .. extraList];
    }

    public static string? ValidateRootNamespace(CodeGraph graph, string? rootNamespace) =>
        RuleCheckAdvisoryBuilder.ValidateRootNamespace(graph, rootNamespace);

    public static List<string> ResolveViolationProjects(CodeGraph graph, RuleViolation v) =>
        RuleCheckAdvisoryBuilder.ResolveViolationProjects(graph, v);
}

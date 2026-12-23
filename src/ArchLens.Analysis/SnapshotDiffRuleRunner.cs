using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class SnapshotDiffRuleRunner
{
    public static (RuleCheckReport? BaseReport, RuleCheckReport? CurrentReport) EvaluateReports(
        MetricsEngine metricsEngine,
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        List<IArchitectureRule> ruleList,
        List<ICustomMetricCalculator>? extraCalcs,
        List<IEntryPointDetector>? extraDetectors,
        bool excludeDegradedProjects,
        string? rootNamespace,
        bool emptyBaseline)
    {
        var baseReport = ruleList.Count > 0
            ? RuleCheckCoordinator.CheckRules(metricsEngine, baseDetectors, baseline.Graph, ruleList, int.MaxValue,
                includeAnalyzerDiagnostics: false, extraMetricCalculators: extraCalcs, extraEntryPointDetectors: extraDetectors,
                excludeDegradedProjects: excludeDegradedProjects, rootNamespace: emptyBaseline ? null : rootNamespace)
            : null;
        var currReport = ruleList.Count > 0
            ? RuleCheckCoordinator.CheckRules(metricsEngine, baseDetectors, current.Graph, ruleList, int.MaxValue,
                includeAnalyzerDiagnostics: false, extraMetricCalculators: extraCalcs, extraEntryPointDetectors: extraDetectors,
                excludeDegradedProjects: excludeDegradedProjects, rootNamespace: rootNamespace)
            : null;
        return (baseReport, currReport);
    }
}

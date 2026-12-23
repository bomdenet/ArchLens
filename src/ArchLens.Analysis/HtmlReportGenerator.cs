using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Generates a self-contained static HTML architecture report featuring KPI cards,
/// a Dependency Structure Matrix (DSM), sortable hotspots, inline SVG metrics trends,
/// rule violations, Roslyn analyzers summary, DI analysis, dead code, and acknowledgements.
/// </summary>
public static class HtmlReportGenerator
{
    public static string Generate(
        ArchitectureSnapshot snapshot,
        RuleCheckReport? rulesReport = null,
        DiAnalysisReport? diReport = null,
        DeadCodeReport? deadCodeReport = null,
        ArchitectureSnapshot? baselineSnapshot = null,
        IReadOnlyList<IArchitectureRule>? rulesForDiff = null,
        NodeKind matrixScope = NodeKind.Namespace,
        int maxMatrixNodes = 35,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        AnalyzerDiagnosticsReport? analyzerReport = null) =>
        HtmlReportPageBuilder.Render(
            snapshot,
            rulesReport,
            diReport,
            deadCodeReport,
            baselineSnapshot,
            rulesForDiff,
            matrixScope,
            maxMatrixNodes,
            extraMetricCalculators,
            extraEntryPointDetectors,
            analyzerReport);
}

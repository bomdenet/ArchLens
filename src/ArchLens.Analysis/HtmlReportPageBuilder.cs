using System.Text;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportPageBuilder
{
    public static string Render(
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
        AnalyzerDiagnosticsReport? analyzerReport = null)
    {
        var extraCalcs = extraMetricCalculators?.ToList();
        var extraDetectors = extraEntryPointDetectors?.ToList();
        var analyzer = new ArchitectureAnalyzerService();
        var overview = analyzer.GetOverview(snapshot);
        var hotspots = analyzer.GetHotspots(
            snapshot.Graph,
            sortBy: HtmlReportPageBuilderResolver.GetHotspotSortBy(snapshot),
            scope: NodeKind.Type,
            topN: 25,
            extraMetricCalculators: extraCalcs);
        var effectiveAnalyzerReport = HtmlReportPageBuilderResolver.ResolveAnalyzerReport(analyzer, snapshot, analyzerReport);
        var effectiveRulesReport = HtmlReportPageBuilderResolver.ResolveRulesReport(rulesReport, effectiveAnalyzerReport);
        var (dsmScope, adj, matrixNodes, cycleEdgeSet, totalNodes) =
            HtmlReportMatrixBuilder.Prepare(snapshot, matrixScope, maxMatrixNodes);

        var diff = baselineSnapshot is not null
            ? analyzer.DiffSnapshots(baselineSnapshot, snapshot, rulesForDiff, extraCalcs, extraDetectors)
            : null;

        var titleTarget = HtmlReportDocumentShell.ExtractTargetBasename(snapshot.TargetPath);
        var sb = new StringBuilder(16384);
        HtmlReportDocumentShell.AppendDocumentStart(sb, titleTarget, snapshot);

        HtmlReportSections.AppendKpiGrid(sb, overview, effectiveRulesReport, diReport, deadCodeReport, effectiveAnalyzerReport);
        HtmlReportPageBuilderResolver.AppendTrendSectionIfPresent(sb, baselineSnapshot, snapshot, diff);
        HtmlReportSections.AppendDependencyMatrix(sb, dsmScope, matrixNodes, adj, cycleEdgeSet, totalNodes);
        HtmlReportSections.AppendHotspotsTable(sb, hotspots);
        HtmlReportPageBuilderResolver.AppendViolationsSectionIfPresent(sb, effectiveRulesReport, snapshot);
        HtmlReportPageBuilderResolver.AppendAnalyzersSectionIfPresent(sb, effectiveAnalyzerReport);
        HtmlReportPageBuilderResolver.AppendDiSectionIfPresent(sb, diReport);
        HtmlReportPageBuilderResolver.AppendDeadCodeSectionIfPresent(sb, deadCodeReport);
        HtmlReportPageBuilderResolver.AppendSuppressedAndAcknowledgedSection(sb, overview, rulesReport, deadCodeReport);

        HtmlReportDocumentShell.AppendDocumentEnd(sb);
        return sb.ToString();
    }
}

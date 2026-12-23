using System.Text;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportPageBuilderResolver
{
    public static string GetHotspotSortBy(ArchitectureSnapshot snapshot) =>
        snapshot.Graph.LoadStatus?.Approximate == true ? "complexity" : "cognitive";

    public static AnalyzerDiagnosticsReport? ResolveAnalyzerReport(
        ArchitectureAnalyzerService analyzer,
        ArchitectureSnapshot snapshot,
        AnalyzerDiagnosticsReport? analyzerReport) =>
        analyzerReport ??
        (snapshot.Graph.AnalyzerDiagnostics.Count > 0
            ? analyzer.GetAnalyzerDiagnostics(snapshot.Graph)
            : null);

    public static RuleCheckReport? ResolveRulesReport(
        RuleCheckReport? rulesReport,
        AnalyzerDiagnosticsReport? effectiveAnalyzerReport) =>
        rulesReport is not null && effectiveAnalyzerReport is not null
            ? HtmlReportAnalyzerFilter.ExcludeAnalyzerBridgeViolations(rulesReport, effectiveAnalyzerReport)
            : rulesReport;

    public static void AppendTrendSectionIfPresent(
        StringBuilder sb,
        ArchitectureSnapshot? baselineSnapshot,
        ArchitectureSnapshot snapshot,
        SnapshotDiffResult? diff)
    {
        if (diff is not null && baselineSnapshot is not null)
        {
            HtmlReportSections.AppendTrendSvgSection(sb, baselineSnapshot, snapshot, diff);
        }
    }

    public static void AppendViolationsSectionIfPresent(
        StringBuilder sb,
        RuleCheckReport? effectiveRulesReport,
        ArchitectureSnapshot snapshot)
    {
        if (effectiveRulesReport is not null)
        {
            HtmlReportFindingsSections.AppendViolationsSection(
                sb,
                effectiveRulesReport,
                snapshot.Graph.LoadStatus is { Degraded: true });
        }
    }

    public static void AppendAnalyzersSectionIfPresent(StringBuilder sb, AnalyzerDiagnosticsReport? effectiveAnalyzerReport)
    {
        if (effectiveAnalyzerReport is { TotalDiagnostics: > 0 })
        {
            HtmlReportFindingsSections.AppendAnalyzersSection(sb, effectiveAnalyzerReport);
        }
    }

    public static void AppendDiSectionIfPresent(StringBuilder sb, DiAnalysisReport? diReport)
    {
        if (diReport is not null &&
            (diReport.CaptiveDependencyCount > 0 || diReport.SingleImplementationCount > 0 || diReport.RegistrationCount > 0))
        {
            HtmlReportFindingsSections.AppendDiSection(sb, diReport);
        }
    }

    public static void AppendDeadCodeSectionIfPresent(StringBuilder sb, DeadCodeReport? deadCodeReport)
    {
        if (deadCodeReport is not null &&
            (deadCodeReport.UnreferencedCount > 0 ||
             (deadCodeReport.TestOnlyCount ?? 0) > 0 ||
             !string.IsNullOrWhiteSpace(deadCodeReport.Note)))
        {
            HtmlReportFindingsSections.AppendDeadCodeSection(sb, deadCodeReport);
        }
    }

    public static void AppendSuppressedAndAcknowledgedSection(
        StringBuilder sb,
        SolutionOverviewReport overview,
        RuleCheckReport? rulesReport,
        DeadCodeReport? deadCodeReport)
    {
        HtmlReportFindingsSections.AppendSuppressedAndAcknowledgedSection(sb, overview, rulesReport, deadCodeReport);
    }
}

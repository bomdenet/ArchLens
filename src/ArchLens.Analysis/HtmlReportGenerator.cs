using System.Globalization;
using System.Text;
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
        AnalyzerDiagnosticsReport? analyzerReport = null)
    {
        var extraCalcs = extraMetricCalculators?.ToList();
        var extraDetectors = extraEntryPointDetectors?.ToList();
        var analyzer = new ArchitectureAnalyzerService();
        var overview = analyzer.GetOverview(snapshot);
        var hotspotSortBy = snapshot.Graph.LoadStatus?.Approximate == true ? "complexity" : "cognitive";
        var hotspots = analyzer.GetHotspots(snapshot.Graph, sortBy: hotspotSortBy, scope: NodeKind.Type, topN: 25, extraMetricCalculators: extraCalcs);
        var effectiveAnalyzerReport = analyzerReport ??
            (snapshot.Graph.AnalyzerDiagnostics.Count > 0
                ? analyzer.GetAnalyzerDiagnostics(snapshot.Graph)
                : null);
        var effectiveRulesReport = rulesReport is not null && effectiveAnalyzerReport is not null
            ? HtmlReportAnalyzerFilter.ExcludeAnalyzerBridgeViolations(rulesReport, effectiveAnalyzerReport)
            : rulesReport;

        var dsmScope = matrixScope is NodeKind.Project or NodeKind.Namespace or NodeKind.Type ? matrixScope : NodeKind.Namespace;
        var adj = snapshot.Graph.BuildAdjacency(dsmScope);
        var rawCycles = CycleDetector.FindCycles(snapshot.Graph, dsmScope);
        var cycles = dsmScope == NodeKind.Namespace
            ? rawCycles.Where(c => CycleDetector.GetDefaultNamespaceSuppressionReason(c, adj) is null).ToList()
            : rawCycles;

        var matrixNodes = adj.Keys
            .OrderByDescending(k => adj[k].Count)
            .ThenBy(k => k, StringComparer.Ordinal)
            .Take(Math.Max(1, maxMatrixNodes))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var cycleEdgeSet = CollectCycleEdges(cycles, matrixNodes, adj);

        SnapshotDiffResult? diff = baselineSnapshot is not null
            ? analyzer.DiffSnapshots(baselineSnapshot, snapshot, rulesForDiff, extraCalcs, extraDetectors)
            : null;

        var titleTarget = ExtractTargetBasename(snapshot.TargetPath);
        var sb = new StringBuilder(16384);
        AppendDocumentStart(sb, titleTarget, snapshot);

        HtmlReportSections.AppendKpiGrid(sb, overview, effectiveRulesReport, diReport, deadCodeReport, effectiveAnalyzerReport);

        if (diff is not null && baselineSnapshot is not null)
        {
            HtmlReportSections.AppendTrendSvgSection(sb, baselineSnapshot, snapshot, diff);
        }

        HtmlReportSections.AppendDependencyMatrix(sb, dsmScope, matrixNodes, adj, cycleEdgeSet, adj.Count);
        HtmlReportSections.AppendHotspotsTable(sb, hotspots);

        if (effectiveRulesReport is not null)
        {
            HtmlReportFindingsSections.AppendViolationsSection(sb, effectiveRulesReport, snapshot.Graph.LoadStatus is { Degraded: true });
        }

        if (effectiveAnalyzerReport is { TotalDiagnostics: > 0 })
        {
            HtmlReportFindingsSections.AppendAnalyzersSection(sb, effectiveAnalyzerReport);
        }

        if (diReport is not null &&
            (diReport.CaptiveDependencyCount > 0 || diReport.SingleImplementationCount > 0 || diReport.RegistrationCount > 0))
        {
            HtmlReportFindingsSections.AppendDiSection(sb, diReport);
        }

        if (deadCodeReport is not null &&
            (deadCodeReport.UnreferencedCount > 0 ||
             (deadCodeReport.TestOnlyCount ?? 0) > 0 ||
             !string.IsNullOrWhiteSpace(deadCodeReport.Note)))
        {
            HtmlReportFindingsSections.AppendDeadCodeSection(sb, deadCodeReport);
        }

        HtmlReportFindingsSections.AppendSuppressedAndAcknowledgedSection(sb, overview, rulesReport, deadCodeReport);

        sb.AppendLine("</main>");
        HtmlReportAssets.AppendClientScript(sb);
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static HashSet<(string, string)> CollectCycleEdges(
        IReadOnlyList<CycleInfo> cycles,
        List<string> matrixNodes,
        Dictionary<string, HashSet<string>> adj)
    {
        var cycleEdgeSet = new HashSet<(string, string)>();
        foreach (var c in cycles)
        {
            var members = c.Nodes.ToHashSet(StringComparer.Ordinal);
            foreach (var from in matrixNodes.Where(members.Contains))
            {
                foreach (var to in adj[from].Where(members.Contains))
                {
                    cycleEdgeSet.Add((from, to));
                }
            }
        }
        return cycleEdgeSet;
    }

    private static void AppendDocumentStart(StringBuilder sb, string titleTarget, ArchitectureSnapshot snapshot)
    {
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"UTF-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />");
        sb.AppendLine("  <meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;\" />");
        sb.AppendLine($"  <title>ArchLens Architecture Report — {HtmlReportAssets.Esc(titleTarget)}</title>");
        HtmlReportAssets.AppendStyles(sb);
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<main class=\"container\">");
        sb.AppendLine("  <header>");
        sb.AppendLine("    <h1>ArchLens Architecture Report</h1>");
        sb.AppendLine($"    <p class=\"meta\">Target: <code>{HtmlReportAssets.Esc(titleTarget)}</code> &bull; Snapshot: <code>{HtmlReportAssets.Esc(snapshot.SnapshotId)}</code> &bull; Captured: {HtmlReportAssets.Esc(snapshot.CapturedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture))}</p>");
        sb.AppendLine("  </header>");

        if (snapshot.Graph.LoadStatus is { Degraded: true } loadStatus)
        {
            var degradedProjPart = loadStatus.DegradedProjects is { Count: > 0 }
                ? $" ({string.Join(", ", loadStatus.DegradedProjects)})"
                : string.Empty;
            sb.AppendLine("  <section class=\"degraded-banner\" role=\"alert\">");
            sb.AppendLine($"    <strong>Degraded Workspace ({loadStatus.ProjectsLoaded}/{loadStatus.ProjectsExpected} projects loaded cleanly{HtmlReportAssets.Esc(degradedProjPart)})</strong>");
            if (!string.IsNullOrWhiteSpace(loadStatus.Note))
            {
                sb.AppendLine($"    <p>{HtmlReportAssets.Esc(loadStatus.Note)}</p>");
            }
            sb.AppendLine("  </section>");
        }
    }

    private static string ExtractTargetBasename(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return "(unknown)";
        }

        var trimmed = targetPath.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return targetPath;
        }

        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        var basename = lastSep >= 0 && lastSep < trimmed.Length - 1
            ? trimmed[(lastSep + 1)..]
            : trimmed;
        return string.IsNullOrWhiteSpace(basename) ? targetPath : basename;
    }
}

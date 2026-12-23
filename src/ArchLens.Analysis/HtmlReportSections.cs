using System.Globalization;
using System.Text;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportSections
{
    private static string Esc(string text) => HtmlReportAssets.Esc(text);

    public static void AppendKpiGrid(
        StringBuilder sb,
        SolutionOverviewReport overview,
        RuleCheckReport? rules,
        DiAnalysisReport? di,
        DeadCodeReport? dead,
        AnalyzerDiagnosticsReport? analyzers)
    {
        sb.AppendLine("  <section class=\"kpi-grid\">");
        AppendKpiCard(sb, "Projects", overview.ProjectCount.ToString(CultureInfo.InvariantCulture), "neutral");
        AppendKpiCard(sb, "Namespaces", overview.NamespaceCount.ToString(CultureInfo.InvariantCulture), "neutral");
        AppendKpiCard(sb, "Types", overview.TypeCount.ToString(CultureInfo.InvariantCulture), "neutral");
        AppendKpiCard(sb, "Edges", overview.DependencyEdgeCount.ToString(CultureInfo.InvariantCulture), "neutral");
        var totalCycles = overview.ProjectCycleCount + overview.NamespaceCycleCount;
        AppendKpiCard(sb, "Cycles", totalCycles.ToString(CultureInfo.InvariantCulture), totalCycles > 0 ? "danger" : "ok");
        if (rules is not null)
        {
            AppendKpiCard(sb, "Rule Errors", rules.ErrorCount.ToString(CultureInfo.InvariantCulture), rules.ErrorCount > 0 ? "danger" : "ok");
            AppendKpiCard(sb, "Rule Warnings", rules.WarningCount.ToString(CultureInfo.InvariantCulture), rules.WarningCount > 0 ? "warn" : "ok");
            if (rules.InfoCount > 0)
            {
                AppendKpiCard(sb, "Rule Info", rules.InfoCount.ToString(CultureInfo.InvariantCulture), "ok");
            }
        }
        if (analyzers is not null)
        {
            var tone = analyzers.ErrorCount > 0 ? "danger" : analyzers.WarningCount > 0 ? "warn" : "ok";
            AppendKpiCard(sb, "Analyzers", analyzers.TotalDiagnostics.ToString(CultureInfo.InvariantCulture), tone);
        }
        if (di is not null)
        {
            AppendKpiCard(sb, "Captive DI", di.CaptiveDependencyCount.ToString(CultureInfo.InvariantCulture), di.CaptiveDependencyCount > 0 ? "danger" : "ok");
        }
        if (dead is not null)
        {
            AppendKpiCard(sb, "Dead Code", dead.UnreferencedCount.ToString(CultureInfo.InvariantCulture), dead.UnreferencedCount > 0 ? "warn" : "ok");
        }
        sb.AppendLine("  </section>");
    }

    private static void AppendKpiCard(StringBuilder sb, string label, string value, string tone) =>
        sb.AppendLine($"    <div class=\"kpi-card {tone}\"><div class=\"kpi-val\">{Esc(value)}</div><div class=\"kpi-label\">{Esc(label)}</div></div>");

    public static void AppendTrendSvgSection(
        StringBuilder sb,
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        SnapshotDiffResult diff)
    {
        var baseTypes = baseline.Graph.GetNodes(NodeKind.Type).Count();
        var currTypes = current.Graph.GetNodes(NodeKind.Type).Count();
        var baseEdges = baseline.Graph.Edges.Count;
        var currEdges = current.Graph.Edges.Count;
        var useCyclomatic = baseline.Graph.LoadStatus?.Approximate == true || current.Graph.LoadStatus?.Approximate == true;
        var baseAvgComp = baseline.Graph.GetNodes(NodeKind.Type)
            .Select(t => useCyclomatic ? t.CyclomaticComplexity : t.CognitiveComplexity)
            .DefaultIfEmpty(0).Average();
        var currAvgComp = current.Graph.GetNodes(NodeKind.Type)
            .Select(t => useCyclomatic ? t.CyclomaticComplexity : t.CognitiveComplexity)
            .DefaultIfEmpty(0).Average();

        var bars = new (string Label, double BaseVal, double CurrVal)[]
        {
            ("Types", baseTypes, currTypes),
            ("Edges", baseEdges, currEdges),
            (useCyclomatic ? "Avg Cyclomatic" : "Avg Cognitive", Math.Round(baseAvgComp, 1), Math.Round(currAvgComp, 1))
        };

        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine($"    <h2>Metrics Trend vs Baseline (<code>{Esc(baseline.SnapshotId)}</code> &rarr; <code>{Esc(current.SnapshotId)}</code>)</h2>");
        sb.AppendLine("    <div class=\"trend-wrap\">");
        sb.AppendLine("      <svg viewBox=\"0 0 640 180\" width=\"640\" height=\"180\" role=\"img\" aria-label=\"Metrics trend comparison\">");

        for (var i = 0; i < bars.Length; i++)
        {
            var pairMax = Math.Max(1.0, Math.Max(bars[i].BaseVal, bars[i].CurrVal));
            var x = 40 + i * 200;
            var h1 = Math.Max(2, (int)Math.Round(bars[i].BaseVal / pairMax * 110));
            var h2 = Math.Max(2, (int)Math.Round(bars[i].CurrVal / pairMax * 110));
            var baseLabel = bars[i].BaseVal.ToString("0.#", CultureInfo.InvariantCulture);
            var currLabel = bars[i].CurrVal.ToString("0.#", CultureInfo.InvariantCulture);
            sb.AppendLine($"        <rect x=\"{x}\" y=\"{140 - h1}\" width=\"36\" height=\"{h1}\" fill=\"#94a3b8\" rx=\"3\" />");
            sb.AppendLine($"        <rect x=\"{x + 42}\" y=\"{140 - h2}\" width=\"36\" height=\"{h2}\" fill=\"#2563eb\" rx=\"3\" />");
            sb.AppendLine($"        <text x=\"{x + 39}\" y=\"162\" text-anchor=\"middle\" font-size=\"12\" fill=\"#334155\">{Esc(bars[i].Label)}</text>");
            sb.AppendLine($"        <text x=\"{x + 18}\" y=\"{134 - h1}\" text-anchor=\"middle\" font-size=\"10\" fill=\"#475569\">{baseLabel}</text>");
            sb.AppendLine($"        <text x=\"{x + 60}\" y=\"{134 - h2}\" text-anchor=\"middle\" font-size=\"10\" fill=\"#1d4ed8\">{currLabel}</text>");
        }

        sb.AppendLine("      </svg>");
        sb.AppendLine($"      <p class=\"meta\">Types: <strong>{diff.TypeCountDelta.ToString("+#;-#;0", CultureInfo.InvariantCulture)}</strong> &bull; Edges: <strong>{diff.EdgeCountDelta.ToString("+#;-#;0", CultureInfo.InvariantCulture)}</strong> &bull; Cycles: <strong>{diff.CycleCountDelta.ToString("+#;-#;0", CultureInfo.InvariantCulture)}</strong> &bull; Violations: <strong>{diff.ViolationCountDelta.ToString("+#;-#;0", CultureInfo.InvariantCulture)}</strong></p>");
        sb.AppendLine("    </div>");
        sb.AppendLine("  </section>");
    }

    public static void AppendDependencyMatrix(
        StringBuilder sb,
        NodeKind scope,
        List<string> matrixNodes,
        Dictionary<string, HashSet<string>> adj,
        HashSet<(string, string)> cycleEdges,
        int totalNodesInScope)
    {
        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine($"    <h2>Dependency Structure Matrix ({Esc(scope.ToString())} — {matrixNodes.Count} nodes)</h2>");
        sb.AppendLine("    <p class=\"meta\">Rows depend on Columns. Red cells indicate cyclic dependencies. Hover any cell to cross-highlight row and column.</p>");
        if (totalNodesInScope > matrixNodes.Count)
        {
            sb.AppendLine($"    <p class=\"note-banner\">Matrix truncated: showing top {matrixNodes.Count} of {totalNodesInScope} {Esc(scope.ToString().ToLowerInvariant())} nodes ranked by efferent dependency degree.</p>");
        }
        sb.AppendLine("    <div class=\"table-scroll dsm-scroll\"><table id=\"dsmTable\" class=\"dsm\">");
        sb.Append("      <thead><tr><th class=\"corner\">From \\ To</th>");
        for (var col = 0; col < matrixNodes.Count; col++)
        {
            sb.Append($"<th data-col=\"{col}\" title=\"{Esc(matrixNodes[col])}\">{col + 1}</th>");
        }
        sb.AppendLine("</tr></thead>");
        sb.AppendLine("      <tbody>");

        for (var row = 0; row < matrixNodes.Count; row++)
        {
            var from = matrixNodes[row];
            var targets = adj.GetValueOrDefault(from);
            sb.Append($"        <tr data-row=\"{row}\"><th class=\"row-hdr\" title=\"{Esc(from)}\">{row + 1}. {Esc(from)}</th>");
            for (var col = 0; col < matrixNodes.Count; col++)
            {
                var to = matrixNodes[col];
                if (row == col)
                {
                    sb.Append($"<td class=\"diag\" data-col=\"{col}\" title=\"{Esc(from)}\">&middot;</td>");
                }
                else if (targets is not null && targets.Contains(to))
                {
                    var isCycle = cycleEdges.Contains((from, to));
                    var cls = isCycle ? "dep cycle" : "dep";
                    sb.Append($"<td class=\"{cls}\" data-col=\"{col}\" title=\"{Esc(from)} -> {Esc(to)}{(isCycle ? " (CYCLE)" : "")}\">&#9679;</td>");
                }
                else
                {
                    sb.Append($"<td data-col=\"{col}\" title=\"{Esc(from)} -> {Esc(to)}\"></td>");
                }
            }
            sb.AppendLine("</tr>");
        }

        sb.AppendLine("      </tbody></table></div>");
        sb.AppendLine("  </section>");
    }

    public static void AppendHotspotsTable(StringBuilder sb, HotspotsReport hotspots)
    {
        var hasAnyPeakMethod = hotspots.Items.Any(item =>
            !string.IsNullOrWhiteSpace(item.PeakCognitiveMethodName ?? item.PeakComplexityMethodName));
        var filterPlaceholder = hasAnyPeakMethod ? "Filter types or peak methods..." : "Filter types...";

        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine("    <h2>Top Architectural Hotspots</h2>");
        sb.AppendLine($"    <input id=\"hotspotFilter\" type=\"search\" placeholder=\"{filterPlaceholder}\" class=\"search\" />");
        sb.AppendLine("    <div class=\"table-scroll\"><table id=\"hotspotsTable\" class=\"data sortable\">");
        var peakHeader = hasAnyPeakMethod ? "<th data-sort=\"text\">Peak Method</th>" : string.Empty;
        sb.AppendLine($"      <thead><tr><th data-sort=\"text\">Type</th><th data-sort=\"num\">Max CC</th><th data-sort=\"num\">Max Cognitive</th>{peakHeader}<th data-sort=\"num\">LCOM4</th><th data-sort=\"num\">Ce</th><th data-sort=\"num\">Ca</th><th data-sort=\"num\">Instability</th><th data-sort=\"num\">LOC</th><th data-sort=\"text\">Location</th></tr></thead>");
        sb.AppendLine("      <tbody>");
        foreach (var item in hotspots.Items)
        {
            var inst = item.Instability.ToString("0.00", CultureInfo.InvariantCulture);
            var peakCell = hasAnyPeakMethod
                ? $"<td><code>{Esc(item.PeakCognitiveMethodName ?? item.PeakComplexityMethodName ?? string.Empty)}</code></td>"
                : string.Empty;
            sb.AppendLine($"        <tr><td><code>{Esc(item.Name)}</code></td><td>{item.MaxMethodComplexity}</td><td>{item.MaxMethodCognitiveComplexity}</td>{peakCell}<td>{item.Lcom4}</td><td>{item.EfferentCoupling}</td><td>{item.AfferentCoupling}</td><td>{inst}</td><td>{item.LineCount}</td><td><code>{Esc(item.Location?.ToShortString() ?? "")}</code></td></tr>");
        }
        sb.AppendLine("      </tbody></table></div>");
        sb.AppendLine("  </section>");
    }
}

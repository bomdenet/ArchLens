using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Generates a self-contained static HTML architecture report featuring:
/// - KPI summary cards
/// - Dependency Structure Matrix (DSM) with sticky headers, hover cross-hair, and cycle highlighting
/// - Sortable top hotspots table (Cyclomatic, Cognitive, Peak Method, LCOM4, Coupling, LOC)
/// - Inline SVG metrics trend comparison (when a baseline snapshot is provided)
/// - Rule violations, Roslyn analyzers summary, DI analysis, dead code candidates, and suppressed/acknowledged findings.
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
            ? ExcludeAnalyzerBridgeViolations(rulesReport, effectiveAnalyzerReport)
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

        SnapshotDiffResult? diff = baselineSnapshot is not null
            ? analyzer.DiffSnapshots(baselineSnapshot, snapshot, rulesForDiff, extraCalcs, extraDetectors)
            : null;

        var titleTarget = ExtractTargetBasename(snapshot.TargetPath);

        var sb = new StringBuilder(16384);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"UTF-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />");
        sb.AppendLine("  <meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;\" />");
        sb.AppendLine($"  <title>ArchLens Architecture Report — {Esc(titleTarget)}</title>");
        AppendStyles(sb);
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<main class=\"container\">");

        var isDegraded = snapshot.Graph.LoadStatus is { Degraded: true };
        sb.AppendLine("  <header>");
        sb.AppendLine("    <h1>ArchLens Architecture Report</h1>");
        sb.AppendLine($"    <p class=\"meta\">Target: <code>{Esc(titleTarget)}</code> &bull; Snapshot: <code>{Esc(snapshot.SnapshotId)}</code> &bull; Captured: {Esc(snapshot.CapturedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture))}</p>");
        sb.AppendLine("  </header>");

        if (snapshot.Graph.LoadStatus is { Degraded: true } loadStatus)
        {
            var degradedProjPart = loadStatus.DegradedProjects is { Count: > 0 }
                ? $" ({string.Join(", ", loadStatus.DegradedProjects)})"
                : string.Empty;
            sb.AppendLine("  <section class=\"degraded-banner\" role=\"alert\">");
            sb.AppendLine($"    <strong>Degraded Workspace ({loadStatus.ProjectsLoaded}/{loadStatus.ProjectsExpected} projects loaded cleanly{Esc(degradedProjPart)})</strong>");
            if (!string.IsNullOrWhiteSpace(loadStatus.Note))
            {
                sb.AppendLine($"    <p>{Esc(loadStatus.Note)}</p>");
            }
            sb.AppendLine("  </section>");
        }

        AppendKpiGrid(sb, overview, effectiveRulesReport, diReport, deadCodeReport, effectiveAnalyzerReport);

        if (diff is not null && baselineSnapshot is not null)
        {
            AppendTrendSvgSection(sb, baselineSnapshot, snapshot, diff);
        }

        AppendDependencyMatrix(sb, dsmScope, matrixNodes, adj, cycleEdgeSet, adj.Count);
        AppendHotspotsTable(sb, hotspots);

        if (effectiveRulesReport is not null)
        {
            AppendViolationsSection(sb, effectiveRulesReport, isDegraded);
        }

        if (effectiveAnalyzerReport is { TotalDiagnostics: > 0 })
        {
            AppendAnalyzersSection(sb, effectiveAnalyzerReport);
        }

        if (diReport is not null &&
            (diReport.CaptiveDependencyCount > 0 || diReport.SingleImplementationCount > 0 || diReport.RegistrationCount > 0))
        {
            AppendDiSection(sb, diReport);
        }

        if (deadCodeReport is not null &&
            (deadCodeReport.UnreferencedCount > 0 ||
             (deadCodeReport.TestOnlyCount ?? 0) > 0 ||
             !string.IsNullOrWhiteSpace(deadCodeReport.Note)))
        {
            AppendDeadCodeSection(sb, deadCodeReport);
        }

        AppendSuppressedAndAcknowledgedSection(sb, overview, rulesReport, deadCodeReport);

        sb.AppendLine("</main>");
        AppendClientScript(sb);
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static RuleCheckReport ExcludeAnalyzerBridgeViolations(
        RuleCheckReport rulesReport,
        AnalyzerDiagnosticsReport analyzerReport)
    {
        var analyzerRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in analyzerReport.Diagnostics)
        {
            if (!string.IsNullOrWhiteSpace(d.Id)) analyzerRuleIds.Add(d.Id);
        }
        if (analyzerReport.RuleSummary is { Count: > 0 })
        {
            foreach (var rs in analyzerReport.RuleSummary)
            {
                if (!string.IsNullOrWhiteSpace(rs.Id)) analyzerRuleIds.Add(rs.Id);
            }
        }

        bool IsAnalyzerViolation(RuleViolation v) =>
            (v.Details is not null && v.Details.TryGetValue("source", out var src) &&
             string.Equals(src, "analyzer", StringComparison.OrdinalIgnoreCase)) ||
            v.RuleId.StartsWith("analyzer:", StringComparison.OrdinalIgnoreCase) ||
            analyzerRuleIds.Contains(v.RuleId) ||
            IsRoslynAnalyzerRuleId(v.RuleId);

        bool IsAnalyzerEvaluatedRule(EvaluatedRuleSummary r) =>
            r.Id.StartsWith("analyzer:", StringComparison.OrdinalIgnoreCase) ||
            r.Name.EndsWith(" [analyzer]", StringComparison.Ordinal) ||
            analyzerRuleIds.Contains(r.Id) ||
            IsRoslynAnalyzerRuleId(r.Id);

        var keptViolations = new List<RuleViolation>(rulesReport.Violations.Count);
        var removedErrors = 0;
        var removedWarnings = 0;
        var removedInfo = 0;
        foreach (var v in rulesReport.Violations)
        {
            if (IsAnalyzerViolation(v))
            {
                switch (v.Severity)
                {
                    case RuleSeverity.Error: removedErrors++; break;
                    case RuleSeverity.Warning: removedWarnings++; break;
                    default: removedInfo++; break;
                }
            }
            else
            {
                keptViolations.Add(v);
            }
        }

        List<EvaluatedRuleSummary>? keptEvaluatedRules = null;
        var evalRemovedErrors = 0;
        var evalRemovedWarnings = 0;
        var evalRemovedInfo = 0;
        var evalRemovedRuleCount = 0;
        if (rulesReport.EvaluatedRules is not null)
        {
            keptEvaluatedRules = new List<EvaluatedRuleSummary>(rulesReport.EvaluatedRules.Count);
            foreach (var r in rulesReport.EvaluatedRules)
            {
                if (IsAnalyzerEvaluatedRule(r))
                {
                    evalRemovedRuleCount++;
                    switch (r.Severity)
                    {
                        case RuleSeverity.Error: evalRemovedErrors += r.ViolationCount; break;
                        case RuleSeverity.Warning: evalRemovedWarnings += r.ViolationCount; break;
                        default: evalRemovedInfo += r.ViolationCount; break;
                    }
                }
                else
                {
                    keptEvaluatedRules.Add(r);
                }
            }
        }

        if (removedErrors == 0 && removedWarnings == 0 && removedInfo == 0 && evalRemovedRuleCount == 0)
        {
            return rulesReport;
        }

        int newErrors;
        int newWarnings;
        int newInfo;
        int newTotal;
        bool newTruncated;

        if (!rulesReport.Truncated)
        {
            newErrors = keptViolations.Count(v => v.Severity == RuleSeverity.Error);
            newWarnings = keptViolations.Count(v => v.Severity == RuleSeverity.Warning);
            newInfo = keptViolations.Count(v => v.Severity == RuleSeverity.Info);
            newTotal = keptViolations.Count;
            newTruncated = false;
        }
        else if (keptEvaluatedRules is not null)
        {
            newErrors = Math.Max(keptViolations.Count(v => v.Severity == RuleSeverity.Error), rulesReport.ErrorCount - Math.Max(removedErrors, evalRemovedErrors));
            newWarnings = Math.Max(keptViolations.Count(v => v.Severity == RuleSeverity.Warning), rulesReport.WarningCount - Math.Max(removedWarnings, evalRemovedWarnings));
            newInfo = Math.Max(keptViolations.Count(v => v.Severity == RuleSeverity.Info), rulesReport.InfoCount - Math.Max(removedInfo, evalRemovedInfo));
            newTotal = Math.Max(keptViolations.Count, keptEvaluatedRules.Sum(r => r.ViolationCount));
            newTruncated = newTotal > keptViolations.Count;
        }
        else
        {
            newErrors = Math.Max(0, rulesReport.ErrorCount - removedErrors);
            newWarnings = Math.Max(0, rulesReport.WarningCount - removedWarnings);
            newInfo = Math.Max(0, rulesReport.InfoCount - removedInfo);
            newTotal = Math.Max(keptViolations.Count, newErrors + newWarnings + newInfo);
            newTruncated = newTotal > keptViolations.Count;
        }

        var newRulesEvaluated = keptEvaluatedRules?.Count ?? Math.Max(0, rulesReport.RulesEvaluated - evalRemovedRuleCount);
        return rulesReport with
        {
            RulesEvaluated = newRulesEvaluated,
            TotalViolations = newTotal,
            ErrorCount = newErrors,
            WarningCount = newWarnings,
            InfoCount = newInfo,
            Truncated = newTruncated,
            Violations = keptViolations,
            EvaluatedRules = keptEvaluatedRules ?? rulesReport.EvaluatedRules
        };
    }

    private static bool IsRoslynAnalyzerRuleId(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId)) return false;
        string[] prefixes = ["CA", "IDE", "CS", "RS", "RCS", "SA"];
        foreach (var prefix in prefixes)
        {
            if (ruleId.Length > prefix.Length &&
                ruleId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                char.IsAsciiDigit(ruleId[prefix.Length]))
            {
                return true;
            }
        }
        return false;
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

    private static void AppendKpiGrid(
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

    private static void AppendTrendSvgSection(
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

    private static void AppendDependencyMatrix(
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

    private static void AppendHotspotsTable(StringBuilder sb, HotspotsReport hotspots)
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

    private static void AppendViolationsSection(StringBuilder sb, RuleCheckReport report, bool isDegraded)
    {
        sb.AppendLine("  <section class=\"card\">");
        var infoPart = report.InfoCount > 0 ? $", {report.InfoCount} info" : "";
        sb.AppendLine($"    <h2>Architecture Rule Check ({report.RulesEvaluated} rules: {report.ErrorCount} errors, {report.WarningCount} warnings{infoPart})</h2>");
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            sb.AppendLine($"    <p class=\"note-banner\">{Esc(report.Note)}</p>");
        }
        if (report.Violations.Count == 0)
        {
            if (isDegraded)
            {
                sb.AppendLine("    <p class=\"warn-text\">Workspace load was degraded — 0 violations reported on partial results (failed/degraded projects were excluded or incomplete).</p>");
            }
            else
            {
                sb.AppendLine("    <p class=\"ok-text\">All architecture rules passed with 0 violations.</p>");
            }
        }
        else
        {
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Severity</th><th>Rule</th><th>Message</th><th>Location</th></tr></thead><tbody>");
            foreach (var v in report.Violations)
            {
                var badge = v.Severity.ToString().ToLowerInvariant();
                sb.AppendLine($"      <tr><td><span class=\"badge {badge}\">{Esc(v.Severity.ToString())}</span></td><td><code>{Esc(v.RuleId)}</code></td><td>{Esc(v.Message)}</td><td><code>{Esc(v.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (report.Truncated)
            {
                sb.AppendLine($"    <p class=\"meta\">Showing {report.Violations.Count} of {report.TotalViolations} total violations.</p>");
            }
        }
        sb.AppendLine("  </section>");
    }

    private static readonly Regex MinSeverityPrefixRegex = new(
        @"\bby minSeverity=([A-Za-z]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MinSeverityCliHintRegex = new(
        @"(?:Pass|Lower)\s+--min-severity\s+\S+(?:\s*\(MCP:\s*minSeverity\s*=\s*[^)]+\))?\s+to include them",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex StandaloneMinSeverityFlagRegex = new(
        @"(?:Pass|Lower)\s+--min-severity(?:\s+\S+)?(?:\s*\(MCP:\s*minSeverity[^)]*\))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ElevateWarningsMcpHintRegex = new(
        @"--elevate-warnings\s*\(MCP:\s*elevateToWarning:\s*true\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string SanitizeAnalyzerNoteForHtml(string note)
    {
        var sanitized = MinSeverityPrefixRegex.Replace(note, "by minimum severity threshold ($1)");
        sanitized = MinSeverityCliHintRegex.Replace(
            sanitized,
            "Run 'archlens analyzers --min-severity info' to inspect lower-severity diagnostics");
        sanitized = StandaloneMinSeverityFlagRegex.Replace(
            sanitized,
            "Run 'archlens analyzers --min-severity info' to inspect lower-severity diagnostics");
        sanitized = ElevateWarningsMcpHintRegex.Replace(sanitized, "--elevate-warnings");
        return sanitized;
    }

    private static void AppendAnalyzersSection(StringBuilder sb, AnalyzerDiagnosticsReport report)
    {
        sb.AppendLine("  <section class=\"card\">");
        var profilePart = !string.IsNullOrWhiteSpace(report.Profile) ? $" &bull; profile: {Esc(report.Profile)}" : string.Empty;
        sb.AppendLine($"    <h2>Roslyn Analyzers ({report.TotalDiagnostics} diagnostics: {report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info{profilePart})</h2>");
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            sb.AppendLine($"    <p class=\"note-banner\">{Esc(SanitizeAnalyzerNoteForHtml(report.Note))}</p>");
        }

        if (report.RuleSummary is { Count: > 0 })
        {
            sb.AppendLine("    <h3>Rule Summary</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Rule</th><th>Title</th><th>Category</th><th>Severity</th><th>Count</th><th>Projects</th><th>Sample Locations</th></tr></thead><tbody>");
            foreach (var rs in report.RuleSummary.Take(50))
            {
                var badge = rs.Severity.ToString().ToLowerInvariant();
                var samples = string.Join(", ", rs.SampleLocations.Select(l => l.ToShortString()));
                sb.AppendLine($"      <tr><td><code>{Esc(rs.Id)}</code></td><td>{Esc(rs.Title)}</td><td>{Esc(rs.Category)}</td><td><span class=\"badge {badge}\">{Esc(rs.Severity.ToString())}</span></td><td>{rs.Count}</td><td>{rs.ProjectCount}</td><td><code>{Esc(samples)}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
        }

        if (report.Diagnostics.Count > 0)
        {
            sb.AppendLine("    <h3>Top Diagnostics</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Severity</th><th>Rule</th><th>Category</th><th>Project</th><th>Message</th><th>Location</th></tr></thead><tbody>");
            foreach (var d in report.Diagnostics.Take(100))
            {
                var badge = d.Severity.ToString().ToLowerInvariant();
                sb.AppendLine($"      <tr><td><span class=\"badge {badge}\">{Esc(d.Severity.ToString())}</span></td><td><code>{Esc(d.Id)}</code></td><td>{Esc(d.Category)}</td><td><code>{Esc(d.ProjectName ?? "")}</code></td><td>{Esc(d.Message)}</td><td><code>{Esc(d.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (report.Truncated || report.Diagnostics.Count > 100)
            {
                var shown = Math.Min(report.Diagnostics.Count, 100);
                sb.AppendLine($"    <p class=\"meta\">Showing {shown} of {report.TotalDiagnostics} analyzer diagnostics.</p>");
            }
        }
        sb.AppendLine("  </section>");
    }

    private static void AppendDiSection(StringBuilder sb, DiAnalysisReport di)
    {
        sb.AppendLine("  <section class=\"card\">");
        if (di.CaptiveDependencyCount > 0)
        {
            sb.AppendLine($"    <h2>DI Captive Dependencies ({di.CaptiveDependencyCount}) &amp; DI Analysis</h2>");
        }
        else
        {
            sb.AppendLine($"    <h2>DI Analysis ({di.RegistrationCount} registrations)</h2>");
        }

        sb.AppendLine($"    <p class=\"meta\">Registrations: <strong>{di.RegistrationCount}</strong> &bull; Captive dependencies: <strong>{di.CaptiveDependencyCount}</strong> &bull; Single-implementation interfaces: <strong>{di.SingleImplementationCount}</strong></p>");

        if (di.CaptiveDependencyCount > 0)
        {
            sb.AppendLine("    <h3>Captive Dependencies</h3>");
            sb.AppendLine("    <ul>");
            foreach (var issue in di.CaptiveDependencies)
            {
                sb.AppendLine($"      <li><code>{Esc(issue.DependencyPath)}</code> <span class=\"meta\">{Esc(issue.Location?.ToShortString() ?? "")}</span></li>");
            }
            sb.AppendLine("    </ul>");
        }

        if (di.SingleImplementationInterfaces.Count > 0)
        {
            sb.AppendLine($"    <h3>Single-Implementation Interfaces ({di.SingleImplementationCount})</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Interface</th><th>Implementation</th><th>DI Registered</th><th>Consumers</th><th>Cross-Project</th></tr></thead><tbody>");
            foreach (var s in di.SingleImplementationInterfaces.Take(50))
            {
                var crossLabel = s.IsCrossProject ? "Yes" : "No";
                sb.AppendLine($"      <tr><td><code>{Esc(s.InterfaceTypeId)}</code></td><td><code>{Esc(s.ImplementationTypeId)}</code></td><td>{(s.IsDiRegistered ? "Yes" : "No")}</td><td>{s.ConsumerCount}</td><td>{crossLabel}</td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (di.SingleImplementationInterfaces.Count > 50)
            {
                sb.AppendLine($"    <p class=\"meta\">Showing 50 of {di.SingleImplementationCount} single-implementation interfaces.</p>");
            }
        }

        sb.AppendLine("  </section>");
    }

    private static void AppendDeadCodeSection(StringBuilder sb, DeadCodeReport dead)
    {
        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine($"    <h2>Dead Code Candidates ({dead.UnreferencedCount})</h2>");
        if (!string.IsNullOrWhiteSpace(dead.Note))
        {
            sb.AppendLine($"    <p class=\"note-banner\">{Esc(dead.Note)}</p>");
        }
        if (dead.TestOnlyCount is > 0)
        {
            sb.AppendLine($"    <p class=\"note-banner\">Test-only references: <strong>{dead.TestOnlyCount.Value}</strong> symbol(s) are referenced exclusively by test projects and excluded from unreferenced dead code candidates.</p>");
        }
        if (dead.Candidates.Count > 0)
        {
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Symbol</th><th>Accessibility</th><th>Reason</th><th>Location</th></tr></thead><tbody>");
            foreach (var c in dead.Candidates.Take(100))
            {
                sb.AppendLine($"      <tr><td><code>{Esc(c.FullName)}</code></td><td>{Esc(c.Accessibility.ToString())}</td><td>{Esc(c.Reason)}</td><td><code>{Esc(c.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (dead.Candidates.Count > 100 || dead.Truncated)
            {
                var shown = Math.Min(dead.Candidates.Count, 100);
                sb.AppendLine($"    <p class=\"meta\">Showing {shown} of {dead.UnreferencedCount} dead code candidates.</p>");
            }
        }
        else if (dead.UnreferencedCount == 0)
        {
            sb.AppendLine("    <p class=\"ok-text\">0 unreferenced dead code candidates detected.</p>");
        }

        if (dead.TestOnlyCandidates is { Count: > 0 })
        {
            sb.AppendLine($"    <details><summary>Test-Only Referenced Symbols ({dead.TestOnlyCount ?? dead.TestOnlyCandidates.Count})</summary>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Symbol</th><th>Project</th><th>Location</th></tr></thead><tbody>");
            foreach (var tc in dead.TestOnlyCandidates.Take(50))
            {
                sb.AppendLine($"      <tr><td><code>{Esc(tc.FullName)}</code></td><td><code>{Esc(tc.ProjectName)}</code></td><td><code>{Esc(tc.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div></details>");
        }
        sb.AppendLine("  </section>");
    }

    private static void AppendSuppressedAndAcknowledgedSection(
        StringBuilder sb,
        SolutionOverviewReport overview,
        RuleCheckReport? rulesReport,
        DeadCodeReport? deadCodeReport)
    {
        var suppressedCycles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (rulesReport?.SuppressedCycles is { Count: > 0 } ruleSuppressed)
        {
            foreach (var (reason, count) in ruleSuppressed) suppressedCycles[reason] = count;
        }
        else if (overview.SuppressedNamespaceCycles is { Count: > 0 } overviewSuppressed)
        {
            foreach (var (reason, count) in overviewSuppressed) suppressedCycles[reason] = count;
        }

        var ackViolations = rulesReport?.AcknowledgedViolations ?? [];
        var ackDeadCode = new List<DeadCodeAcknowledgement>();
        if (rulesReport?.AcknowledgedDeadCode is { Count: > 0 } rAck) ackDeadCode.AddRange(rAck);
        if (deadCodeReport?.Acknowledged is { Count: > 0 } dAck)
        {
            var seenSymbols = ackDeadCode.Select(a => a.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var a in dAck)
            {
                if (seenSymbols.Add(a.Symbol)) ackDeadCode.Add(a);
            }
        }

        if (suppressedCycles.Count == 0 && ackViolations.Count == 0 && ackDeadCode.Count == 0)
        {
            return;
        }

        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine("    <h2>Suppressed Cycles &amp; Acknowledged Findings</h2>");

        if (suppressedCycles.Count > 0)
        {
            sb.AppendLine("    <h3>Suppressed Cycles</h3>");
            sb.AppendLine("    <ul>");
            foreach (var (reason, count) in suppressedCycles.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine($"      <li><code>{Esc(reason)}</code>: <strong>{count}</strong></li>");
            }
            sb.AppendLine("    </ul>");
        }

        if (ackViolations.Count > 0)
        {
            sb.AppendLine($"    <h3>Acknowledged Rule Violations ({ackViolations.Count})</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Rule</th><th>Symbol</th><th>Reason</th></tr></thead><tbody>");
            foreach (var a in ackViolations)
            {
                sb.AppendLine($"      <tr><td><code>{Esc(a.Violation.RuleId)}</code></td><td><code>{Esc(a.Symbol)}</code></td><td>{Esc(a.Reason)}</td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
        }

        if (ackDeadCode.Count > 0)
        {
            sb.AppendLine($"    <h3>Acknowledged Dead Code ({ackDeadCode.Count})</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Symbol</th><th>Reason</th></tr></thead><tbody>");
            foreach (var a in ackDeadCode)
            {
                sb.AppendLine($"      <tr><td><code>{Esc(a.Symbol)}</code></td><td>{Esc(a.Reason)}</td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
        }

        sb.AppendLine("  </section>");
    }

    private static void AppendStyles(StringBuilder sb) => sb.AppendLine("""
          <style>
            :root { --bg: #f8fafc; --card: #ffffff; --text: #0f172a; --muted: #475569; --border: #e2e8f0; }
            body { font-family: system-ui, -apple-system, Segoe UI, Roboto, sans-serif; background: var(--bg); color: var(--text); margin: 0; padding: 24px; }
            .container { max-width: 1280px; margin: 0 auto; }
            h1 { margin: 0 0 6px; font-size: 1.75rem; }
            h2 { margin: 0 0 12px; font-size: 1.2rem; }
            h3 { margin: 14px 0 8px; font-size: 1rem; color: #334155; }
            .meta { color: var(--muted); font-size: 0.9rem; margin: 0 0 16px; }
            .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(130px, 1fr)); gap: 12px; margin-bottom: 20px; }
            .kpi-card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 14px; text-align: center; }
            .kpi-card.danger { border-color: #ef4444; background: #fef2f2; }
            .kpi-card.warn { border-color: #f59e0b; background: #fffbeb; }
            .kpi-card.ok { border-color: #22c55e; background: #f0fdf4; }
            .kpi-val { font-size: 1.6rem; font-weight: 700; }
            .kpi-label { font-size: 0.8rem; color: var(--muted); text-transform: uppercase; letter-spacing: .04em; }
            .card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 18px; margin-bottom: 20px; }
            .table-scroll { overflow-x: auto; }
            .dsm-scroll { max-height: 70vh; overflow: auto; }
            table { border-collapse: separate; border-spacing: 0; width: 100%; font-size: 0.88rem; }
            th, td { border-right: 1px solid var(--border); border-bottom: 1px solid var(--border); padding: 6px 8px; text-align: left; }
            tr th:first-child, tr td:first-child { border-left: 1px solid var(--border); }
            thead tr:first-child th { border-top: 1px solid var(--border); }
            th { background: #f1f5f9; }
            .dsm thead th { position: sticky; top: 0; z-index: 2; }
            .dsm thead th.corner { left: 0; z-index: 3; }
            .dsm th, .dsm td { text-align: center; min-width: 26px; padding: 4px; }
            .dsm th.row-hdr { position: sticky; left: 0; z-index: 1; background: #f8fafc; text-align: left; white-space: nowrap; max-width: 300px; overflow: hidden; text-overflow: ellipsis; }
            .dsm td.diag { background: #f1f5f9; color: #94a3b8; }
            .dsm td.dep { color: #2563eb; font-weight: bold; }
            .dsm td.dep.cycle { background: #fee2e2; color: #dc2626; }
            .dsm tbody tr:hover td:not(.cycle), .dsm tbody tr:hover th.row-hdr, .dsm .dsm-hl:not(.cycle) { background: #eff6ff; }
            .dsm thead th.dsm-hl { background: #dbeafe; }
            .sortable thead th { cursor: pointer; user-select: none; white-space: nowrap; }
            .sortable thead th:hover { background: #e2e8f0; }
            .sortable thead th[data-dir="asc"]::after { content: " \25B2"; font-size: 0.7rem; }
            .sortable thead th[data-dir="desc"]::after { content: " \25BC"; font-size: 0.7rem; }
            .search { padding: 6px 10px; border: 1px solid var(--border); border-radius: 6px; margin-bottom: 10px; width: 280px; }
            .badge { padding: 2px 8px; border-radius: 999px; font-size: 0.78rem; font-weight: 600; }
            .badge.error { background: #fee2e2; color: #b91c1c; }
            .badge.warning { background: #fef3c7; color: #b45309; }
            .badge.info { background: #e0f2fe; color: #0369a1; }
            .ok-text { color: #15803d; font-weight: 600; }
            .warn-text { color: #b45309; font-weight: 600; }
            .note-banner { background: #f0f9ff; border: 1px solid #bae6fd; border-left: 4px solid #0284c7; border-radius: 6px; padding: 8px 12px; margin: 0 0 12px; color: #0c4a6e; font-size: 0.88rem; }
            .degraded-banner { background: #fef2f2; border: 1px solid #ef4444; border-left: 4px solid #dc2626; border-radius: 8px; padding: 12px 16px; margin-bottom: 18px; color: #991b1b; }
            .degraded-banner p { margin: 6px 0 0; font-size: 0.9rem; color: #7f1d1d; }
            details { margin-top: 10px; }
            summary { cursor: pointer; font-weight: 600; color: #334155; margin-bottom: 8px; }
            code { font-family: ui-monospace, SFMono-Regular, Consolas, monospace; font-size: 0.85em; }
          </style>
        """);

    private static void AppendClientScript(StringBuilder sb) => sb.AppendLine("""
        <script>
          const input = document.getElementById('hotspotFilter');
          if (input) {
            input.addEventListener('input', () => {
              const q = input.value.toLowerCase();
              for (const row of document.querySelectorAll('#hotspotsTable tbody tr')) {
                row.style.display = row.textContent.toLowerCase().includes(q) ? '' : 'none';
              }
            });
          }

          const hotspotsTable = document.getElementById('hotspotsTable');
          if (hotspotsTable) {
            const headers = hotspotsTable.querySelectorAll('thead th');
            headers.forEach((th, colIdx) => {
              th.addEventListener('click', () => {
                const tbody = hotspotsTable.querySelector('tbody');
                const rows = Array.from(tbody.querySelectorAll('tr'));
                const isNum = th.dataset.sort === 'num';
                const nextDir = th.dataset.dir === 'desc' ? 'asc' : 'desc';
                headers.forEach(h => h.removeAttribute('data-dir'));
                th.dataset.dir = nextDir;
                rows.sort((a, b) => {
                  const av = (a.children[colIdx]?.textContent || '').trim();
                  const bv = (b.children[colIdx]?.textContent || '').trim();
                  const cmp = isNum ? (parseFloat(av) || 0) - (parseFloat(bv) || 0) : av.localeCompare(bv);
                  return nextDir === 'asc' ? cmp : -cmp;
                });
                rows.forEach(r => tbody.appendChild(r));
              });
            });
          }

          const dsm = document.getElementById('dsmTable');
          if (dsm) {
            let activeCol = null;
            const clearCol = () => {
              if (activeCol === null) return;
              dsm.querySelectorAll('[data-col="' + activeCol + '"]').forEach(el => el.classList.remove('dsm-hl'));
              activeCol = null;
            };
            dsm.addEventListener('mouseover', e => {
              const cell = e.target.closest('td[data-col], th[data-col]');
              const col = cell ? cell.dataset.col : null;
              if (col === activeCol) return;
              clearCol();
              if (col !== null) {
                activeCol = col;
                dsm.querySelectorAll('[data-col="' + col + '"]').forEach(el => el.classList.add('dsm-hl'));
              }
            });
            dsm.addEventListener('mouseleave', clearCol);
          }
        </script>
        """);

    private static string Esc(string text) => WebUtility.HtmlEncode(text);
}

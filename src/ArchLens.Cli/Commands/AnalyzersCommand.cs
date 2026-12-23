using System.Globalization;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class AnalyzersCommand
{
    public static int Run(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;

        // Gate degraded workspaces BEFORE printing misleading "0 diagnostics" output.
        var degradedExit = ctx.CheckDegradedGate(
            snapshot.Graph.LoadStatus,
            req.IncludeDegraded,
            "Roslyn analyzer run");
        if (degradedExit.HasValue) return degradedExit.Value;

        var top = int.TryParse(req.Options.GetValueOrDefault("top"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 100;
        var effectiveMax = req.Options.ContainsKey("top") ? top : (req.SarifOutput ? int.MaxValue : top);
        var minSev = CliOptionsParser.ParseSeverity(req.Options.GetValueOrDefault("min-severity") ?? "warning");
        var filter = req.Options.GetValueOrDefault("filter");
        int? maxPerRule = int.TryParse(req.Options.GetValueOrDefault("max-per-rule"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mpr)
            ? mpr
            : null;
        var excludeList = CliOptionsParser.ParseCommaList(req.Options.GetValueOrDefault("exclude-rules"));
        HashSet<string>? excludeSet = excludeList is { Count: > 0 }
            ? new HashSet<string>(excludeList, StringComparer.OrdinalIgnoreCase)
            : null;

        var report = ctx.Analyzer.GetAnalyzerDiagnostics(
            snapshot.Graph,
            req.AnalyzerCategories,
            effectiveMax,
            minSeverity: minSev,
            filterPattern: filter,
            excludeDegradedProjects: !req.IncludeDegraded,
            elevated: req.ElevateWarnings,
            maxPerRule: maxPerRule,
            excludeRules: excludeSet,
            profile: req.AnalyzerProfile);

        if (req.SarifOutput)
        {
            List<string>? sarifWarnings = snapshot.Graph.LoadStatus is { Degraded: true } deg
                ? [deg.Note ?? $"Degraded workspace ({deg.ProjectsLoaded}/{deg.ProjectsExpected} projects loaded cleanly)."]
                : null;
            ctx.WriteOutput(
                SarifExporter.Export(
                    analyzerDiagnostics: report.Diagnostics,
                    toolWarnings: sarifWarnings,
                    executionSuccessful: true,
                    rootPath: snapshot.Graph.RootPath),
                req.OutputFile);
        }
        else if (req.JsonOutput)
        {
            object reportPayload = req.SummaryOnly
                ? new
                {
                    report.AnalyzersLoaded,
                    report.TotalDiagnostics,
                    report.ErrorCount,
                    report.WarningCount,
                    report.InfoCount,
                    report.Truncated,
                    report.Categories,
                    report.Note,
                    report.HiddenBySeverityCount,
                    report.RuleSummary,
                    report.ByCategory,
                    report.ByProject,
                    report.Profile
                }
                : report;
            ctx.WriteOutput(JsonSerializer.Serialize(new
            {
                snapshotId = snapshot.SnapshotId,
                capturedAt = snapshot.CapturedAt,
                loadStatus = snapshot.Graph.LoadStatus,
                report = reportPayload
            }, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, snapshot, report, req.SummaryOnly), req.OutputFile);
        }

        return report.ErrorCount > 0 ? 1 : 0;
    }

    internal static void RenderText(TextWriter w, ArchitectureSnapshot snapshot, AnalyzerDiagnosticsReport report, bool summaryOnly = false)
    {
        RenderHeader(w, snapshot, report);
        RenderRuleSummary(w, report);
        RenderCategorySummary(w, report);
        RenderProjectSummary(w, report);

        if (summaryOnly)
        {
            return;
        }

        RenderDiagnostics(w, report);
        RenderTruncatedNotice(w, report);
    }

    private static void RenderHeader(TextWriter w, ArchitectureSnapshot snapshot, AnalyzerDiagnosticsReport report)
    {
        var profilePart = !string.IsNullOrWhiteSpace(report.Profile) ? $", profile={report.Profile}" : string.Empty;
        w.WriteLine($"Roslyn Analyzers [snapshot: {snapshot.SnapshotId}{profilePart}]: {report.TotalDiagnostics} diagnostics ({report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info)");
        CliFormatting.WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            w.WriteLine($"Note: {report.Note}");
        }
    }

    private static void RenderRuleSummary(TextWriter w, AnalyzerDiagnosticsReport report)
    {
        if (report.RuleSummary is not { Count: > 0 }) return;
        w.WriteLine("\nRule Summary:");
        w.WriteLine("  Rule       | Severity | Count | Projects | Category        | Title");
        w.WriteLine("  -----------|----------|-------|----------|-----------------|----------------------------------------");
        foreach (var rs in report.RuleSummary)
        {
            w.WriteLine($"  {rs.Id,-10} | {rs.Severity,-8} | {rs.Count,5} | {rs.ProjectCount,8} | {rs.Category,-15} | {rs.Title}");
        }
    }

    private static void RenderCategorySummary(TextWriter w, AnalyzerDiagnosticsReport report)
    {
        if (report.ByCategory is not { Count: > 0 }) return;
        var catParts = report.ByCategory
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}={kv.Value}");
        w.WriteLine($"\nBy Category: {string.Join(", ", catParts)}");
    }

    private static void RenderProjectSummary(TextWriter w, AnalyzerDiagnosticsReport report)
    {
        if (report.ByProject is not { Count: > 0 }) return;
        var projParts = report.ByProject
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{kv.Key}={kv.Value}");
        w.WriteLine($"By Project: {string.Join(", ", projParts)}");
    }

    private static void RenderDiagnostics(TextWriter w, AnalyzerDiagnosticsReport report)
    {
        if (report.Diagnostics.Count == 0) return;
        var showProjectTag = (report.ByProject is { Count: > 1 }) ||
            report.Diagnostics
                .Select(d => d.ProjectName)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Skip(1)
                .Any();
        w.WriteLine("\nDiagnostics:");
        foreach (var d in report.Diagnostics)
        {
            var projTag = showProjectTag && !string.IsNullOrWhiteSpace(d.ProjectName)
                ? $"[{d.ProjectName}] "
                : string.Empty;
            var loc = d.Location is not null ? $" at {d.Location.ToShortString()}" : string.Empty;
            w.WriteLine($"  [{d.Severity}] {projTag}{d.Id} ({d.Category}): {d.Message}{loc}");
        }
    }

    private static void RenderTruncatedNotice(TextWriter w, AnalyzerDiagnosticsReport report)
    {
        if (report.Truncated || report.TotalDiagnostics > report.Diagnostics.Count)
        {
            w.WriteLine($"  ... ({report.TotalDiagnostics - report.Diagnostics.Count} more diagnostic(s) truncated; showing {report.Diagnostics.Count} of {report.TotalDiagnostics}; pass --top or --max-per-rule to adjust)");
        }
    }
}

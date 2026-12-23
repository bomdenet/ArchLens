using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal static class CheckOutputWriter
{
    public static (IReadOnlyList<AnalyzerDiagnostic> Diagnostics, List<string>? SkippedProjects) FilterAnalyzerDiagnosticsForCheck(
        CodeGraph graph,
        bool includeAnalyzers,
        bool includeDegraded)
    {
        IReadOnlyList<AnalyzerDiagnostic> filtered = graph.AnalyzerDiagnostics
            .Where(d => d.Severity >= RuleSeverity.Warning)
            .ToList();

        if (!includeAnalyzers || includeDegraded ||
            graph.LoadStatus is not { Degraded: true, DegradedProjects: { Count: > 0 } degProjs } ||
            filtered.Count == 0)
        {
            return (filtered, null);
        }

        var degSet = degProjs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = new List<AnalyzerDiagnostic>(filtered.Count);
        var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in filtered)
        {
            if (!string.IsNullOrWhiteSpace(d.ProjectName) && degSet.Contains(d.ProjectName))
            {
                skipped.Add(d.ProjectName);
                continue;
            }
            kept.Add(d);
        }
        return (kept, skipped.Count > 0 ? skipped.ToList() : null);
    }

    public static List<string> BuildWorkspaceWarnings(
        CliContext ctx,
        CodeGraph graph,
        IReadOnlyList<IArchitectureRule> rules,
        Dictionary<string, string> options,
        string targetPath)
    {
        var warnings = CliFormatting.CollectWorkspaceSelectionWarnings(graph);
        var ackRulesFile = options.GetValueOrDefault("rules")?.Trim()
            ?? (options.ContainsKey("preset")
                ? null
                : (YamlRuleSetProvider.DiscoverConfigFile(targetPath)
                   ?? YamlRuleSetProvider.DiscoverConfigFile(graph.RootPath)));
        if (!string.IsNullOrWhiteSpace(ackRulesFile) && ctx.YamlProvider.CanLoad(ackRulesFile) &&
            !rules.OfType<NoDeadCodeRule>().Any() &&
            ctx.YamlProvider.LoadDeadCodeAcknowledgements(ackRulesFile).Count > 0)
        {
            warnings.Add("Advisory: top-level 'acknowledge:' entries apply only to 'no_dead_code' rules, but no 'no_dead_code' rule is active.");
        }
        return warnings;
    }

    public static void WriteSarif(
        CliContext ctx,
        CodeGraph graph,
        RuleCheckReport ruleOnlyReport,
        RuleCheckReport report,
        IReadOnlyList<AnalyzerDiagnostic> filteredAnalyzerDiagnostics,
        List<string> workspaceWarnings)
    {
        var sarifWarnings = new List<string>(workspaceWarnings);
        var sarifErrors = new List<string>();
        var configExit2 = report.VacuousConfiguration || report.ConfigurationError;

        if (graph.LoadStatus is { Degraded: true } degSarif)
            sarifWarnings.Add(degSarif.Note ?? $"Degraded workspace ({degSarif.ProjectsLoaded}/{degSarif.ProjectsExpected} projects loaded cleanly).");
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            if (configExit2) sarifErrors.Add(report.Note);
            else sarifWarnings.Add(report.Note);
        }

        ctx.WriteOutput(
            SarifExporter.Export(
                violations: ruleOnlyReport.Violations,
                analyzerDiagnostics: ctx.Request.IncludeAnalyzers ? filteredAnalyzerDiagnostics : null,
                toolWarnings: sarifWarnings.Count > 0 ? sarifWarnings : null,
                toolErrors: sarifErrors.Count > 0 ? sarifErrors : null,
                executionSuccessful: !configExit2,
                rootPath: graph.RootPath),
            ctx.Request.OutputFile);
    }

    public static void WriteJson(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        string rulesSource,
        List<string> workspaceWarnings,
        LoadedPlugins plugins,
        RuleCheckReport report)
    {
        ctx.WriteOutput(JsonSerializer.Serialize(new
        {
            snapshotId = snapshot.SnapshotId,
            targetPath = snapshot.TargetPath,
            capturedAt = snapshot.CapturedAt,
            rulesSource,
            loadStatus = snapshot.Graph.LoadStatus,
            warnings = workspaceWarnings.Count > 0 ? workspaceWarnings : null,
            loadedPlugins = plugins.LoadedPluginFiles.Count > 0 ? plugins.LoadedPluginFiles : null,
            pluginDiagnostics = plugins.Diagnostics.Count > 0 ? plugins.Diagnostics : null,
            evaluatedRules = report.EvaluatedRules,
            report = BuildReportPayload(report, ctx.Request.SummaryOnly)
        }, ctx.JsonOpts), ctx.Request.OutputFile);
    }

    public static object BuildReportPayload(RuleCheckReport report, bool summaryOnly) =>
        summaryOnly
            ? new
            {
                report.RulesEvaluated,
                report.TotalViolations,
                report.ErrorCount,
                report.WarningCount,
                report.InfoCount,
                report.Truncated,
                report.SkippedDegradedProjects,
                report.SuppressedCycles,
                report.EvaluatedRules,
                report.Note,
                report.VacuousConfiguration,
                report.AcknowledgedDeadCode,
                report.AcknowledgedViolationCount,
                report.ConfigurationError
            }
            : report;

    public static void RenderText(
        TextWriter w,
        ArchitectureSnapshot snapshot,
        string rulesSource,
        List<string> workspaceWarnings,
        RuleCheckReport report,
        bool summaryOnly)
    {
        w.WriteLine($"Rules Check ({rulesSource}) [snapshot: {snapshot.SnapshotId}]: {report.RulesEvaluated} rules | {report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info");
        foreach (var wsWarn in workspaceWarnings)
            w.WriteLine($"  Warning: {wsWarn}");

        RenderLoadStatus(w, snapshot);
        RenderReportMetadata(w, report);

        if (summaryOnly) return;

        RenderViolations(w, report);
    }

    private static void RenderLoadStatus(TextWriter w, ArchitectureSnapshot snapshot)
    {
        if (snapshot.Graph.LoadStatus is { Degraded: true } degradedLs)
        {
            w.WriteLine($"  Load Status: backend={degradedLs.Backend}, projectsLoaded={degradedLs.ProjectsLoaded}/{degradedLs.ProjectsExpected}, degraded=True");
            if (!string.IsNullOrWhiteSpace(degradedLs.Note))
                w.WriteLine($"  Warning: {degradedLs.Note}");
        }
        else if (snapshot.Graph.LoadStatus is { Approximate: true } approxLs && !string.IsNullOrWhiteSpace(approxLs.Note))
        {
            w.WriteLine($"  Note: {approxLs.Note}");
        }
    }

    private static void RenderReportMetadata(TextWriter w, RuleCheckReport report)
    {
        if (!string.IsNullOrWhiteSpace(report.Note))
            w.WriteLine($"  Warning: {report.Note}");
        if (report.SkippedDegradedProjects is { Count: > 0 })
            w.WriteLine($"  Skipped degraded projects (pass --include-degraded to include): {string.Join(", ", report.SkippedDegradedProjects)}");
        if (report.SuppressedCycles is { Count: > 0 })
        {
            var parts = report.SuppressedCycles
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}");
            w.WriteLine($"  Hidden cycles (filtered by rule options): {string.Join(", ", parts)}");
        }
        if (report.AcknowledgedDeadCode is { Count: > 0 })
        {
            w.WriteLine($"  Acknowledged dead-code exclusions ({report.AcknowledgedDeadCode.Count}):");
            foreach (var ack in report.AcknowledgedDeadCode)
            {
                var reasonPart = !string.IsNullOrWhiteSpace(ack.Reason) ? $" — {ack.Reason}" : string.Empty;
                w.WriteLine($"    - {ack.Symbol}{reasonPart}");
            }
        }
        if (report.AcknowledgedViolationCount > 0)
            w.WriteLine($"  Acknowledged metric violations: {report.AcknowledgedViolationCount}");
    }

    private static void RenderViolations(TextWriter w, RuleCheckReport report)
    {
        foreach (var ack in report.AcknowledgedViolations ?? [])
            w.WriteLine($"  Acknowledged [{ack.Violation.RuleId}] {ack.Violation.Message} Reason: {ack.Reason}");
        foreach (var v in report.Violations)
        {
            var loc = v.Location is not null ? $" at {v.Location.ToShortString()}" : string.Empty;
            w.WriteLine($"  [{v.Severity}] {v.RuleId}: {v.Message}{loc}");
        }
    }

    public static string ExtractConfigErrorMessage(RuleCheckReport checkRes)
    {
        if (!string.IsNullOrWhiteSpace(checkRes.Note)) return checkRes.Note;
        var cfgViolations = checkRes.Violations
            .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var flag) && flag == "true")
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return cfgViolations.Count > 0 ? string.Join(" ", cfgViolations) : "Invalid or vacuous rule configuration.";
    }

    public static RuleCheckReport MergeAnalyzerDiagnostics(RuleCheckReport baseReport, IReadOnlyList<AnalyzerDiagnostic> diagnostics)
    {
        var evaluatedRules = baseReport.EvaluatedRules is { Count: > 0 }
            ? baseReport.EvaluatedRules.ToList()
            : new List<EvaluatedRuleSummary>();
        var existingRuleIds = evaluatedRules
            .Select(r => r.Id)
            .Concat(baseReport.Violations.Select(v => v.RuleId))
            .ToHashSet(StringComparer.Ordinal);

        var combined = baseReport.Violations.ToList();
        foreach (var diag in diagnostics)
        {
            var effectiveRuleId = existingRuleIds.Contains(diag.Id) ? $"analyzer:{diag.Id}" : diag.Id;
            var baseName = string.IsNullOrWhiteSpace(diag.Title) ? diag.Id : diag.Title;
            var displayName = existingRuleIds.Contains(diag.Id) ? $"{baseName} [analyzer]" : baseName;
            combined.Add(new RuleViolation(
                RuleId: effectiveRuleId,
                RuleName: displayName,
                Severity: diag.Severity,
                Message: $"[{diag.Category}] {diag.Message}",
                NodeId: diag.ProjectName,
                Location: diag.Location,
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = "analyzer" }));
        }

        var ordered = combined
            .OrderByDescending(v => v.Severity)
            .ThenBy(v => v.RuleId, StringComparer.Ordinal)
            .ThenBy(v => v.NodeId, StringComparer.Ordinal)
            .ToList();

        foreach (var diagGroup in diagnostics.GroupBy(d => d.Id, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var first = diagGroup.First();
            var effectiveRuleId = existingRuleIds.Contains(diagGroup.Key) ? $"analyzer:{diagGroup.Key}" : diagGroup.Key;
            var baseName = string.IsNullOrWhiteSpace(first.Title) ? diagGroup.Key : first.Title;
            var displayName = existingRuleIds.Contains(diagGroup.Key) ? $"{baseName} [analyzer]" : baseName;
            evaluatedRules.Add(new EvaluatedRuleSummary(effectiveRuleId, displayName, diagGroup.Max(d => d.Severity), diagGroup.Count()));
        }

        return new RuleCheckReport(
            RulesEvaluated: evaluatedRules.Count > 0 ? evaluatedRules.Count : baseReport.RulesEvaluated,
            TotalViolations: ordered.Count,
            ErrorCount: ordered.Count(v => v.Severity == RuleSeverity.Error),
            WarningCount: ordered.Count(v => v.Severity == RuleSeverity.Warning),
            InfoCount: ordered.Count(v => v.Severity == RuleSeverity.Info),
            Truncated: false,
            Violations: ordered,
            SkippedDegradedProjects: baseReport.SkippedDegradedProjects,
            SuppressedCycles: baseReport.SuppressedCycles,
            EvaluatedRules: evaluatedRules.Count > 0 ? evaluatedRules : baseReport.EvaluatedRules,
            Note: baseReport.Note,
            VacuousConfiguration: baseReport.VacuousConfiguration,
            AcknowledgedDeadCode: baseReport.AcknowledgedDeadCode,
            ConfigurationError: baseReport.ConfigurationError,
            AcknowledgedViolations: baseReport.AcknowledgedViolations);
    }
}

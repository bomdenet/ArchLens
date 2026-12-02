using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal sealed record BatchCheckOutcome(object Payload, int ExitCode, string? ErrorMessage);

internal static class CheckCommand
{
    public static int Run(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        LoadedRuleBundle preloaded)
    {
        var req = ctx.Request;

        // Gate degraded workspaces BEFORE printing a misleading "0 errors, 0 warnings" headline.
        var degradedExit = ctx.CheckDegradedGate(
            snapshot.Graph.LoadStatus,
            req.IncludeDegraded,
            "rules check",
            allowCompleteIl: true);
        if (degradedExit.HasValue) return degradedExit.Value;

        var rules = CliRuleLoader.CombineAndValidate(preloaded.Rules, plugins.Rules);
        var rulesSource = preloaded.Source;
        var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;

        var ruleOnlyReport = ctx.Analyzer.CheckRules(
            snapshot.Graph,
            rules,
            maxViolations: int.MaxValue,
            includeAnalyzerDiagnostics: false,
            extraMetricCalculators: plugins.MetricCalculators,
            extraEntryPointDetectors: extraDetectors,
            excludeDegradedProjects: !req.IncludeDegraded,
            rootNamespace: preloaded.EffectiveRootNamespace);

        var (filteredAnalyzerDiagnostics, skippedAnalyzerDegraded) = FilterAnalyzerDiagnosticsForCheck(
            snapshot.Graph, req.IncludeAnalyzers, req.IncludeDegraded);

        var report = req.IncludeAnalyzers && filteredAnalyzerDiagnostics.Count > 0
            ? MergeAnalyzerDiagnostics(ruleOnlyReport, filteredAnalyzerDiagnostics)
            : ruleOnlyReport;

        if (skippedAnalyzerDegraded is { Count: > 0 })
        {
            var mergedSkipped = new HashSet<string>(report.SkippedDegradedProjects ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var s in skippedAnalyzerDegraded) mergedSkipped.Add(s);
            report = report with { SkippedDegradedProjects = mergedSkipped.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() };
        }

        var workspaceWarnings = BuildWorkspaceWarnings(ctx, snapshot.Graph, rules, req.Options, req.TargetPath);

        if (req.SarifOutput)
        {
            WriteSarifCheckOutput(ctx, snapshot.Graph, ruleOnlyReport, report, filteredAnalyzerDiagnostics, workspaceWarnings);
        }
        else if (req.JsonOutput)
        {
            WriteJsonCheckOutput(ctx, snapshot, rulesSource, workspaceWarnings, plugins, report);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, snapshot, rulesSource, workspaceWarnings, report, req.SummaryOnly), req.OutputFile);
        }

        if (report.VacuousConfiguration || report.ConfigurationError)
        {
            return 2;
        }
        if (report.ErrorCount > 0 || (req.Options.ContainsKey("fail-on-warning") && report.WarningCount > 0))
        {
            return 1;
        }
        return 0;
    }

    public static BatchCheckOutcome ExecuteForBatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        LoadedRuleBundle? preloaded,
        Dictionary<string, string> subOpts,
        string resultKey)
    {
        var req = ctx.Request;
        var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;
        var (subRules, subRootNs) = ResolveBatchRules(ctx, plugins, preloaded, subOpts);

        var subIncludeDegraded = req.IncludeDegraded || subOpts.ContainsKey("include-degraded");
        var subIncludeAnalyzers = req.IncludeAnalyzers || subOpts.ContainsKey("include-analyzers");

        var checkRes = ctx.Analyzer.CheckRules(
            snapshot.Graph,
            subRules,
            int.MaxValue,
            subIncludeAnalyzers,
            plugins.MetricCalculators,
            extraDetectors,
            !subIncludeDegraded,
            subRootNs,
            minAnalyzerSeverity: RuleSeverity.Warning);

        var payload = BuildReportPayload(checkRes, subOpts.ContainsKey("summary-only"));
        var failWarn = req.Options.ContainsKey("fail-on-warning") || subOpts.ContainsKey("fail-on-warning");

        if (checkRes.VacuousConfiguration || checkRes.ConfigurationError)
        {
            var cfgMsg = ExtractConfigErrorMessage(checkRes);
            return new BatchCheckOutcome(payload, 2, $"[{resultKey}] {cfgMsg}");
        }

        if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
        {
            return new BatchCheckOutcome(payload, 2, $"[{resultKey}] No analyzable projects were loaded in this workspace.");
        }

        if (snapshot.Graph.LoadStatus is { Degraded: true } degChk && !subIncludeDegraded)
        {
            return new BatchCheckOutcome(
                payload,
                2,
                $"[{resultKey}] Degraded workspace ({degChk.ProjectsLoaded}/{degChk.ProjectsExpected} projects loaded cleanly). Pass --include-degraded to allow partial checks.");
        }

        var exitCode = checkRes.ErrorCount > 0 || (failWarn && checkRes.WarningCount > 0) ? 1 : 0;
        return new BatchCheckOutcome(payload, exitCode, null);
    }

    private static (IReadOnlyList<IArchitectureRule> Rules, string? RootNamespace) ResolveBatchRules(
        CliContext ctx,
        LoadedPlugins plugins,
        LoadedRuleBundle? preloaded,
        Dictionary<string, string> subOpts)
    {
        var req = ctx.Request;
        var subPreset = subOpts.GetValueOrDefault("preset");
        var subRulesPath = subOpts.GetValueOrDefault("rules");
        var explicitSubRootNs = subOpts.GetValueOrDefault("root-namespace");
        var rootNamespaceOption = req.Options.GetValueOrDefault("root-namespace");
        var subRootNsDiffers = !string.IsNullOrWhiteSpace(explicitSubRootNs) &&
            !string.Equals(explicitSubRootNs.Trim(), rootNamespaceOption?.Trim(), StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(subPreset) && string.IsNullOrWhiteSpace(subRulesPath) && !subRootNsDiffers)
        {
            IReadOnlyList<IArchitectureRule> baseRules = preloaded?.Rules ??
            [
                new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project),
                new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace)
            ];
            return (CliRuleLoader.CombineAndValidate(baseRules, plugins.Rules), preloaded?.EffectiveRootNamespace);
        }

        var mergedOpts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var isStandaloneSubPreset = !string.IsNullOrWhiteSpace(subPreset) && string.IsNullOrWhiteSpace(subRulesPath);
        if (!string.IsNullOrWhiteSpace(subPreset))
        {
            mergedOpts["preset"] = subPreset;
        }
        else if (req.Options.TryGetValue("preset", out var topPreset))
        {
            mergedOpts["preset"] = topPreset;
        }

        if (!string.IsNullOrWhiteSpace(subRulesPath))
        {
            mergedOpts["rules"] = subRulesPath;
        }
        else if (!isStandaloneSubPreset && req.Options.TryGetValue("rules", out var topRules))
        {
            mergedOpts["rules"] = topRules;
        }

        var effRootOpt = !string.IsNullOrWhiteSpace(explicitSubRootNs) ? explicitSubRootNs : rootNamespaceOption;
        if (!string.IsNullOrWhiteSpace(effRootOpt))
        {
            mergedOpts["root-namespace"] = effRootOpt;
        }

        var bundle = CliRuleLoader.LoadRules(ctx.YamlProvider, mergedOpts, req.TargetPath);
        return (CliRuleLoader.CombineAndValidate(bundle.Rules, plugins.Rules), bundle.EffectiveRootNamespace);
    }

    private static (IReadOnlyList<AnalyzerDiagnostic> Diagnostics, List<string>? SkippedProjects) FilterAnalyzerDiagnosticsForCheck(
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

    private static List<string> BuildWorkspaceWarnings(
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

    private static void WriteSarifCheckOutput(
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
        {
            sarifWarnings.Add(degSarif.Note ?? $"Degraded workspace ({degSarif.ProjectsLoaded}/{degSarif.ProjectsExpected} projects loaded cleanly).");
        }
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

    private static void WriteJsonCheckOutput(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        string rulesSource,
        List<string> workspaceWarnings,
        LoadedPlugins plugins,
        RuleCheckReport report)
    {
        var reportPayload = BuildReportPayload(report, ctx.Request.SummaryOnly);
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
            report = reportPayload
        }, ctx.JsonOpts), ctx.Request.OutputFile);
    }

    private static object BuildReportPayload(RuleCheckReport report, bool summaryOnly) =>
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

    private static void RenderText(
        TextWriter w,
        ArchitectureSnapshot snapshot,
        string rulesSource,
        List<string> workspaceWarnings,
        RuleCheckReport report,
        bool summaryOnly)
    {
        w.WriteLine($"Rules Check ({rulesSource}) [snapshot: {snapshot.SnapshotId}]: {report.RulesEvaluated} rules | {report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info");
        foreach (var wsWarn in workspaceWarnings)
        {
            w.WriteLine($"  Warning: {wsWarn}");
        }

        if (snapshot.Graph.LoadStatus is { Degraded: true } degradedLs)
        {
            w.WriteLine($"  Load Status: backend={degradedLs.Backend}, projectsLoaded={degradedLs.ProjectsLoaded}/{degradedLs.ProjectsExpected}, degraded=True");
            if (!string.IsNullOrWhiteSpace(degradedLs.Note))
            {
                w.WriteLine($"  Warning: {degradedLs.Note}");
            }
        }
        else if (snapshot.Graph.LoadStatus is { Approximate: true } approxLs && !string.IsNullOrWhiteSpace(approxLs.Note))
        {
            w.WriteLine($"  Note: {approxLs.Note}");
        }

        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            w.WriteLine($"  Warning: {report.Note}");
        }
        if (report.SkippedDegradedProjects is { Count: > 0 })
        {
            w.WriteLine($"  Skipped degraded projects (pass --include-degraded to include): {string.Join(", ", report.SkippedDegradedProjects)}");
        }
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
        {
            w.WriteLine($"  Acknowledged metric violations: {report.AcknowledgedViolationCount}");
        }

        if (!summaryOnly)
        {
            foreach (var ack in report.AcknowledgedViolations ?? [])
            {
                w.WriteLine($"  Acknowledged [{ack.Violation.RuleId}] {ack.Violation.Message} Reason: {ack.Reason}");
            }
            foreach (var v in report.Violations)
            {
                var loc = v.Location is not null ? $" at {v.Location.ToShortString()}" : string.Empty;
                w.WriteLine($"  [{v.Severity}] {v.RuleId}: {v.Message}{loc}");
            }
        }
    }

    private static string ExtractConfigErrorMessage(RuleCheckReport checkRes)
    {
        if (!string.IsNullOrWhiteSpace(checkRes.Note))
        {
            return checkRes.Note;
        }
        var cfgViolations = checkRes.Violations
            .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var flag) && flag == "true")
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return cfgViolations.Count > 0 ? string.Join(" ", cfgViolations) : "Invalid or vacuous rule configuration.";
    }

    internal static RuleCheckReport MergeAnalyzerDiagnostics(RuleCheckReport baseReport, IReadOnlyList<AnalyzerDiagnostic> diagnostics)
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

        foreach (var diagGroup in diagnostics
            .GroupBy(d => d.Id, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var first = diagGroup.First();
            var effectiveRuleId = existingRuleIds.Contains(diagGroup.Key) ? $"analyzer:{diagGroup.Key}" : diagGroup.Key;
            var baseName = string.IsNullOrWhiteSpace(first.Title) ? diagGroup.Key : first.Title;
            var displayName = existingRuleIds.Contains(diagGroup.Key) ? $"{baseName} [analyzer]" : baseName;
            evaluatedRules.Add(new EvaluatedRuleSummary(
                Id: effectiveRuleId,
                Name: displayName,
                Severity: diagGroup.Max(d => d.Severity),
                ViolationCount: diagGroup.Count()));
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

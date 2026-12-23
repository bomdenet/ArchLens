using ArchLens.Analysis;
using ArchLens.Model;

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

        var degradedExit = ctx.CheckDegradedGate(
            snapshot.Graph.LoadStatus, req.IncludeDegraded, "rules check", allowCompleteIl: true);
        if (degradedExit.HasValue) return degradedExit.Value;

        var rules = CliRuleLoader.CombineAndValidate(preloaded.Rules, plugins.Rules);
        var rulesSource = preloaded.Source;
        var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;

        var ruleOnlyReport = ctx.Analyzer.CheckRules(
            snapshot.Graph, rules, maxViolations: int.MaxValue, includeAnalyzerDiagnostics: false,
            extraMetricCalculators: plugins.MetricCalculators, extraEntryPointDetectors: extraDetectors,
            excludeDegradedProjects: !req.IncludeDegraded, rootNamespace: preloaded.EffectiveRootNamespace);

        var (filteredAnalyzerDiagnostics, skippedAnalyzerDegraded) =
            CheckOutputWriter.FilterAnalyzerDiagnosticsForCheck(snapshot.Graph, req.IncludeAnalyzers, req.IncludeDegraded);

        var report = req.IncludeAnalyzers && filteredAnalyzerDiagnostics.Count > 0
            ? CheckOutputWriter.MergeAnalyzerDiagnostics(ruleOnlyReport, filteredAnalyzerDiagnostics)
            : ruleOnlyReport;

        if (skippedAnalyzerDegraded is { Count: > 0 })
        {
            var mergedSkipped = new HashSet<string>(report.SkippedDegradedProjects ?? [], StringComparer.OrdinalIgnoreCase);
            foreach (var s in skippedAnalyzerDegraded) mergedSkipped.Add(s);
            report = report with { SkippedDegradedProjects = mergedSkipped.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() };
        }

        var workspaceWarnings = CheckOutputWriter.BuildWorkspaceWarnings(ctx, snapshot.Graph, rules, req.Options, req.TargetPath);

        if (req.SarifOutput)
            CheckOutputWriter.WriteSarif(ctx, snapshot.Graph, ruleOnlyReport, report, filteredAnalyzerDiagnostics, workspaceWarnings);
        else if (req.JsonOutput)
            CheckOutputWriter.WriteJson(ctx, snapshot, rulesSource, workspaceWarnings, plugins, report);
        else
            ctx.WriteTextOutput(w => CheckOutputWriter.RenderText(w, snapshot, rulesSource, workspaceWarnings, report, req.SummaryOnly), req.OutputFile);

        if (report.VacuousConfiguration || report.ConfigurationError) return 2;
        if (report.ErrorCount > 0 || (req.Options.ContainsKey("fail-on-warning") && report.WarningCount > 0)) return 1;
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
            snapshot.Graph, subRules, int.MaxValue, subIncludeAnalyzers,
            plugins.MetricCalculators, extraDetectors, !subIncludeDegraded, subRootNs,
            minAnalyzerSeverity: RuleSeverity.Warning);

        var payload = CheckOutputWriter.BuildReportPayload(checkRes, subOpts.ContainsKey("summary-only"));
        var failWarn = req.Options.ContainsKey("fail-on-warning") || subOpts.ContainsKey("fail-on-warning");

        if (checkRes.VacuousConfiguration || checkRes.ConfigurationError)
            return new BatchCheckOutcome(payload, 2, $"[{resultKey}] {CheckOutputWriter.ExtractConfigErrorMessage(checkRes)}");
        if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
            return new BatchCheckOutcome(payload, 2, $"[{resultKey}] No analyzable projects were loaded in this workspace.");
        if (snapshot.Graph.LoadStatus is { Degraded: true } degChk && !subIncludeDegraded)
            return new BatchCheckOutcome(payload, 2, $"[{resultKey}] Degraded workspace ({degChk.ProjectsLoaded}/{degChk.ProjectsExpected} projects loaded cleanly). Pass --include-degraded to allow partial checks.");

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
        var subRootNsDiffers = HasDifferentRootNamespace(explicitSubRootNs, rootNamespaceOption);

        if (IsDefaultBatchRuleRequest(subPreset, subRulesPath, subRootNsDiffers))
        {
            return ResolveDefaultBatchRules(plugins, preloaded);
        }

        var mergedOpts = BuildMergedBatchRuleOptions(req.Options, subPreset, subRulesPath, explicitSubRootNs, rootNamespaceOption);
        var bundle = CliRuleLoader.LoadRules(ctx.YamlProvider, mergedOpts, req.TargetPath);
        return (CliRuleLoader.CombineAndValidate(bundle.Rules, plugins.Rules), bundle.EffectiveRootNamespace);
    }

    private static bool HasDifferentRootNamespace(string? explicitSubRootNs, string? rootNamespaceOption) =>
        !string.IsNullOrWhiteSpace(explicitSubRootNs) &&
        !string.Equals(explicitSubRootNs.Trim(), rootNamespaceOption?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsDefaultBatchRuleRequest(string? subPreset, string? subRulesPath, bool subRootNsDiffers) =>
        string.IsNullOrWhiteSpace(subPreset) && string.IsNullOrWhiteSpace(subRulesPath) && !subRootNsDiffers;

    private static (IReadOnlyList<IArchitectureRule> Rules, string? RootNamespace) ResolveDefaultBatchRules(
        LoadedPlugins plugins,
        LoadedRuleBundle? preloaded)
    {
        IReadOnlyList<IArchitectureRule> baseRules = preloaded?.Rules ??
        [
            new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project),
            new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace)
        ];
        return (CliRuleLoader.CombineAndValidate(baseRules, plugins.Rules), preloaded?.EffectiveRootNamespace);
    }

    private static Dictionary<string, string> BuildMergedBatchRuleOptions(
        Dictionary<string, string> topOptions,
        string? subPreset,
        string? subRulesPath,
        string? explicitSubRootNs,
        string? rootNamespaceOption)
    {
        var mergedOpts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var isStandaloneSubPreset = !string.IsNullOrWhiteSpace(subPreset) && string.IsNullOrWhiteSpace(subRulesPath);
        if (!string.IsNullOrWhiteSpace(subPreset)) mergedOpts["preset"] = subPreset;
        else if (topOptions.TryGetValue("preset", out var topPreset)) mergedOpts["preset"] = topPreset;

        if (!string.IsNullOrWhiteSpace(subRulesPath)) mergedOpts["rules"] = subRulesPath;
        else if (!isStandaloneSubPreset && topOptions.TryGetValue("rules", out var topRules)) mergedOpts["rules"] = topRules;

        var effRootOpt = !string.IsNullOrWhiteSpace(explicitSubRootNs) ? explicitSubRootNs : rootNamespaceOption;
        if (!string.IsNullOrWhiteSpace(effRootOpt)) mergedOpts["root-namespace"] = effRootOpt;

        return mergedOpts;
    }

    internal static RuleCheckReport MergeAnalyzerDiagnostics(RuleCheckReport baseReport, IReadOnlyList<AnalyzerDiagnostic> diagnostics) =>
        CheckOutputWriter.MergeAnalyzerDiagnostics(baseReport, diagnostics);
}

using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class RuleCheckPipeline
{
    public static RuleCheckReport Run(
        MetricsEngine metricsEngine,
        IReadOnlyList<IEntryPointDetector>? mergedDetectors,
        CodeGraph graph,
        IEnumerable<IArchitectureRule> rules,
        int maxViolations,
        bool includeAnalyzerDiagnostics,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators,
        bool excludeDegradedProjects,
        string? rootNamespace,
        RuleSeverity? minAnalyzerSeverity)
    {
        var ruleList = rules.ToList();
        var typeMetrics = metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators);
        var allViolations = new List<RuleViolation>();
        var suppressedCycles = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenSuppressed = new HashSet<(string Reason, string CycleKey)>();
        var acknowledgedDeadCode = new List<DeadCodeAcknowledgement>();
        var acknowledgedViolations = new List<AcknowledgedRuleViolation>();

        EvaluateRules(
            ruleList,
            graph,
            typeMetrics,
            mergedDetectors,
            allViolations,
            suppressedCycles,
            seenSuppressed,
            acknowledgedDeadCode,
            acknowledgedViolations,
            extraMetricCalculators,
            metricsEngine);

        RuleViolationProjectDisambiguator.DisambiguateDuplicateProjectViolations(graph, allViolations, acknowledgedViolations);
        AppendAnalyzerDiagnostics(graph, ruleList, includeAnalyzerDiagnostics, minAnalyzerSeverity, allViolations);

        string? configNote = RuleCheckAdvisoryBuilder.ValidateRootNamespace(graph, rootNamespace);
        var vacuousConfiguration = configNote is not null;
        if (vacuousConfiguration)
        {
            allViolations.Add(new RuleViolation(
                RuleId: "ARCHLENS-CONFIG-001",
                RuleName: "Vacuous rootNamespace configuration",
                Severity: RuleSeverity.Error,
                Message: configNote!));
        }

        var skippedDegradedProjects = FilterDegradedProjects(
            excludeDegradedProjects,
            graph,
            allViolations,
            acknowledgedViolations);

        if (configNote is null)
        {
            configNote = RuleCheckAdvisoryBuilder.BuildUnmatchedSelectorAdvisory(graph, ruleList, typeMetrics);
        }

        configNote = AppendDegradedSkipNotice(configNote, skippedDegradedProjects, graph);
        var configurationError = HasConfigurationError(vacuousConfiguration, allViolations);
        var ordered = OrderViolations(allViolations);

        return RuleCheckReportAssembler.Build(
            ruleList,
            ordered,
            includeAnalyzerDiagnostics && graph.AnalyzerDiagnostics.Count > 0,
            maxViolations,
            skippedDegradedProjects,
            suppressedCycles,
            configNote,
            vacuousConfiguration,
            acknowledgedDeadCode,
            configurationError,
            acknowledgedViolations);
    }

    private static void EvaluateRules(
        List<IArchitectureRule> ruleList,
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> typeMetrics,
        IReadOnlyList<IEntryPointDetector>? mergedDetectors,
        List<RuleViolation> allViolations,
        Dictionary<string, int> suppressedCycles,
        HashSet<(string Reason, string CycleKey)> seenSuppressed,
        List<DeadCodeAcknowledgement> acknowledgedDeadCode,
        List<AcknowledgedRuleViolation> acknowledgedViolations,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators,
        MetricsEngine metricsEngine)
    {
        foreach (var rule in ruleList)
        {
            try
            {
                var violations = rule switch
                {
                    NoDeadCodeRule deadCodeRule => deadCodeRule.Evaluate(graph, typeMetrics, mergedDetectors, acknowledgedDeadCode),
                    NoCyclesRule noCyclesRule => noCyclesRule.EvaluateWithSuppressed(graph, typeMetrics, suppressedCycles, seenSuppressed),
                    MaxMetricRule metric => metric.Evaluate(graph, typeMetrics, acknowledgedViolations, extraMetricCalculators, metricsEngine),
                    GodClassRule godClass => godClass.Evaluate(graph, typeMetrics, acknowledgedViolations),
                    _ => rule.Evaluate(graph, typeMetrics)
                };
                allViolations.AddRange(violations);
            }
            catch (Exception ex)
            {
                allViolations.Add(new RuleViolation(
                    RuleId: rule.Id,
                    RuleName: rule.Name,
                    Severity: RuleSeverity.Error,
                    Message: $"Rule '{rule.Id}' failed during evaluation: {ex.Message}",
                    Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" }));
            }
        }
    }

    private static void AppendAnalyzerDiagnostics(
        CodeGraph graph,
        List<IArchitectureRule> ruleList,
        bool includeAnalyzerDiagnostics,
        RuleSeverity? minAnalyzerSeverity,
        List<RuleViolation> allViolations)
    {
        if (!includeAnalyzerDiagnostics || graph.AnalyzerDiagnostics.Count == 0)
        {
            return;
        }

        var configuredRuleIds = ruleList.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var diag in graph.AnalyzerDiagnostics)
        {
            if (minAnalyzerSeverity.HasValue && diag.Severity < minAnalyzerSeverity.Value)
            {
                continue;
            }

            var effectiveRuleId = configuredRuleIds.Contains(diag.Id) ? $"analyzer:{diag.Id}" : diag.Id;
            allViolations.Add(new RuleViolation(
                RuleId: effectiveRuleId,
                RuleName: string.IsNullOrWhiteSpace(diag.Title) ? diag.Id : diag.Title,
                Severity: diag.Severity,
                Message: $"[{diag.Category}] {diag.Message}",
                NodeId: diag.ProjectName,
                Location: diag.Location,
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = "analyzer" }));
        }
    }

    private static IReadOnlyList<string>? FilterDegradedProjects(
        bool excludeDegradedProjects,
        CodeGraph graph,
        List<RuleViolation> allViolations,
        List<AcknowledgedRuleViolation> acknowledgedViolations)
    {
        if (!excludeDegradedProjects ||
            graph.LoadStatus is not { Degraded: true, DegradedProjects: { Count: > 0 } degradedList })
        {
            return null;
        }

        var degradedSet = degradedList.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var skippedDegradedProjects = degradedList
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        allViolations.RemoveAll(v => IsExcludedDegradedViolation(graph, v, degradedSet));
        acknowledgedViolations.RemoveAll(a =>
            IsExcludedDegradedViolation(graph, a.Violation, degradedSet));
        return skippedDegradedProjects;
    }

    private static bool IsExcludedDegradedViolation(
        CodeGraph graph,
        RuleViolation violation,
        HashSet<string> degradedSet)
    {
        var projectNames = RuleCheckAdvisoryBuilder.ResolveViolationProjects(graph, violation);
        return projectNames.Count > 0 && projectNames.All(degradedSet.Contains);
    }

    private static string? AppendDegradedSkipNotice(
        string? configNote,
        IReadOnlyList<string>? skippedDegradedProjects,
        CodeGraph graph)
    {
        if (skippedDegradedProjects is not { Count: > 0 })
        {
            return configNote;
        }

        var loadedPart = graph.LoadStatus is { } loadStatus
            ? $" ({loadStatus.ProjectsLoaded}/{loadStatus.ProjectsExpected} projects loaded cleanly)"
            : string.Empty;
        var skipNotice = $"Partial evaluation: excluded {skippedDegradedProjects.Count} degraded project(s){loadedPart} ({string.Join(", ", skippedDegradedProjects)}). Fix compile/restore errors or pass --include-degraded (MCP: includeDegraded: true).";
        return string.IsNullOrWhiteSpace(configNote) ? skipNotice : $"{configNote} {skipNotice}";
    }

    private static bool HasConfigurationError(bool vacuousConfiguration, List<RuleViolation> allViolations) =>
        vacuousConfiguration || allViolations.Any(IsConfigErrorViolation);

    private static bool IsConfigErrorViolation(RuleViolation violation) =>
        violation.Details is not null &&
        violation.Details.TryGetValue("configError", out var ce) &&
        ce == "true";

    private static List<RuleViolation> OrderViolations(List<RuleViolation> allViolations) =>
        allViolations
            .OrderByDescending(v => v.Severity)
            .ThenBy(v => v.RuleId, StringComparer.Ordinal)
            .ThenBy(v => v.NodeId, StringComparer.Ordinal)
            .ToList();
}

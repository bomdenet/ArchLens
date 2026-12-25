using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class RuleCheckReportAssembler
{
    public static RuleCheckReport Build(
        List<IArchitectureRule> ruleList,
        List<RuleViolation> ordered,
        bool includeAnalyzerSummaries,
        int maxViolations,
        IReadOnlyList<string>? skippedDegradedProjects,
        Dictionary<string, int> suppressedCycles,
        string? configNote,
        bool vacuousConfiguration,
        List<DeadCodeAcknowledgement> acknowledgedDeadCode,
        bool configurationError,
        List<AcknowledgedRuleViolation> acknowledgedViolations)
    {
        var ruleViolationCountByRule = CountRuleViolationsByRule(ordered);
        var evaluatedRules = BuildEvaluatedRules(ruleList, ruleViolationCountByRule);
        var knownRuleIds = evaluatedRules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        InsertConfigRuleSummary(evaluatedRules, knownRuleIds, ruleViolationCountByRule);
        if (includeAnalyzerSummaries)
        {
            AppendAnalyzerSummaries(evaluatedRules, knownRuleIds, ordered);
        }

        var distinctAcknowledged = BuildDistinctAcknowledged(acknowledgedDeadCode);
        var clampedMax = Math.Max(1, maxViolations);
        return new RuleCheckReport(
            RulesEvaluated: evaluatedRules.Count,
            TotalViolations: ordered.Count,
            ErrorCount: ordered.Count(v => v.Severity == RuleSeverity.Error),
            WarningCount: ordered.Count(v => v.Severity == RuleSeverity.Warning),
            InfoCount: ordered.Count(v => v.Severity == RuleSeverity.Info),
            Truncated: ordered.Count > clampedMax,
            Violations: ordered.Take(clampedMax).ToList(),
            SkippedDegradedProjects: skippedDegradedProjects,
            SuppressedCycles: suppressedCycles.Count > 0 ? suppressedCycles : null,
            EvaluatedRules: evaluatedRules,
            Note: configNote,
            VacuousConfiguration: vacuousConfiguration,
            AcknowledgedDeadCode: distinctAcknowledged,
            ConfigurationError: configurationError,
            AcknowledgedViolations: acknowledgedViolations.Count == 0
                ? null
                : BuildAcknowledgedViolations(acknowledgedViolations));
    }

    private static Dictionary<string, int> CountRuleViolationsByRule(List<RuleViolation> ordered) =>
        ordered
            .Where(v => !IsAnalyzerViolation(v))
            .GroupBy(v => v.RuleId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    private static bool IsAnalyzerViolation(RuleViolation violation) =>
        violation.Details is not null && violation.Details.TryGetValue("source", out var source) && source == "analyzer";

    private static List<EvaluatedRuleSummary> BuildEvaluatedRules(
        List<IArchitectureRule> ruleList,
        Dictionary<string, int> ruleViolationCountByRule) =>
        ruleList
            .Select(r => new EvaluatedRuleSummary(r.Id, r.Name, r.Severity, ruleViolationCountByRule.GetValueOrDefault(r.Id, 0)))
            .ToList();

    private static void InsertConfigRuleSummary(
        List<EvaluatedRuleSummary> evaluatedRules,
        HashSet<string> knownRuleIds,
        Dictionary<string, int> ruleViolationCountByRule)
    {
        if (ruleViolationCountByRule.TryGetValue("ARCHLENS-CONFIG-001", out var configCount) &&
            configCount > 0 &&
            knownRuleIds.Add("ARCHLENS-CONFIG-001"))
        {
            evaluatedRules.Insert(0, new EvaluatedRuleSummary(
                "ARCHLENS-CONFIG-001", "Vacuous rootNamespace configuration", RuleSeverity.Error, configCount));
        }
    }

    private static void AppendAnalyzerSummaries(
        List<EvaluatedRuleSummary> evaluatedRules,
        HashSet<string> knownRuleIds,
        List<RuleViolation> ordered)
    {
        foreach (var group in ordered.Where(IsAnalyzerViolation).GroupBy(v => v.RuleId, StringComparer.Ordinal))
        {
            var maxSeverity = group.Max(v => v.Severity);
            var sampleName = group.First().RuleName;
            var displayName = group.Key.StartsWith("analyzer:", StringComparison.Ordinal) || knownRuleIds.Contains(group.Key)
                ? $"{sampleName} [analyzer]"
                : sampleName;
            evaluatedRules.Add(new EvaluatedRuleSummary(group.Key, displayName, maxSeverity, group.Count()));
        }
    }

    private static List<DeadCodeAcknowledgement>? BuildDistinctAcknowledged(
        List<DeadCodeAcknowledgement> acknowledgedDeadCode) =>
        acknowledgedDeadCode.Count > 0
            ? acknowledgedDeadCode
                .GroupBy(a => a.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(a => a.Symbol, StringComparer.Ordinal)
                .ToList()
            : null;

    private static List<AcknowledgedRuleViolation> BuildAcknowledgedViolations(
        List<AcknowledgedRuleViolation> acknowledgedViolations) =>
        acknowledgedViolations
            .OrderBy(a => a.Violation.RuleId, StringComparer.Ordinal)
            .ThenBy(a => a.Symbol, StringComparer.Ordinal)
            .ThenBy(a => a.Violation.NodeId, StringComparer.Ordinal)
            .ToList();

    internal static RuleViolation CreateRuleEvaluationFailure(IArchitectureRule rule, Exception ex)
    {
        ArchLensDiagnostics.Report("rules", $"Rule '{rule.Id}' failed during evaluation.", ex);
        return new RuleViolation(
            RuleId: rule.Id,
            RuleName: rule.Name,
            Severity: RuleSeverity.Error,
            Message: $"Rule '{rule.Id}' failed during evaluation: {ex.Message}",
            Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
    }
}

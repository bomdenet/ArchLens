using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class SnapshotDiffNotesBuilder
{
    public static (List<string> Notes, bool? BaselineRulesDiffer, bool IncompatibleMethodBaseline) Build(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        List<IArchitectureRule> ruleList,
        bool emptyBaseline,
        RuleCheckReport? currReport,
        IReadOnlyList<RuleViolation> currViolations)
    {
        var diffNotes = new List<string>();
        var baselineRulesDiffer = CompareRuleFingerprints(baseline, current, ruleList, diffNotes);
        if (emptyBaseline)
        {
            diffNotes.Add("Warning: baseline graph contains 0 nodes; diff deltas compare against an empty baseline.");
        }

        var incompatibleMethodBaseline = IsIncompatibleMethodBaseline(baseline, current, ruleList);
        if (incompatibleMethodBaseline)
        {
            diffNotes.Add(
                $"Baseline was captured with includeMethods={baseline.Graph.MethodsIncluded.ToString().ToLowerInvariant()}, which is incompatible with active method-scoped rules (current includeMethods={current.Graph.MethodsIncluded.ToString().ToLowerInvariant()}). Re-create the baseline with '--include-methods' (MCP: includeMethods: true).");
        }

        if (!string.IsNullOrWhiteSpace(currReport?.Note))
        {
            diffNotes.Add(currReport.Note);
        }

        AppendConfigErrorNotes(currViolations, diffNotes);
        return (diffNotes, baselineRulesDiffer, incompatibleMethodBaseline);
    }

    private static bool? CompareRuleFingerprints(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        List<IArchitectureRule> ruleList,
        List<string> diffNotes)
    {
        bool? baselineRulesDiffer = null;
        if (baseline.RuleConfigurationFingerprint is { } baselineFingerprint &&
            current.RuleConfigurationFingerprint is { } currentFingerprint)
        {
            baselineRulesDiffer = !string.Equals(baselineFingerprint, currentFingerprint, StringComparison.Ordinal);
        }
        if (baselineRulesDiffer == true)
        {
            diffNotes.Add("Rule configuration changed since the baseline. Both graphs were evaluated with the current rules.");
        }
        else if (baselineRulesDiffer is null && ruleList.Count > 0)
        {
            diffNotes.Add("Baseline rule configuration is unavailable. Both graphs were evaluated with the current rules.");
        }
        return baselineRulesDiffer;
    }

    private static bool IsIncompatibleMethodBaseline(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        List<IArchitectureRule> ruleList) =>
        baseline.Graph.MethodsIncluded != current.Graph.MethodsIncluded &&
        (ruleList.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
         ruleList.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
         ruleList.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method));

    private static void AppendConfigErrorNotes(
        IReadOnlyList<RuleViolation> currViolations,
        List<string> diffNotes)
    {
        var configErrorMessages = currViolations
            .Where(IsConfigErrorViolation)
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (configErrorMessages.Count > 0)
        {
            diffNotes.Add($"Configuration/evaluation error: {string.Join(" | ", configErrorMessages)}");
        }
    }

    private static bool IsConfigErrorViolation(RuleViolation violation) =>
        violation.Details is not null &&
        violation.Details.TryGetValue("configError", out var ce) &&
        ce == "true";
}

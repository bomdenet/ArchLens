using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportAnalyzerFilter
{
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

    public static RuleCheckReport ExcludeAnalyzerBridgeViolations(
        RuleCheckReport rulesReport,
        AnalyzerDiagnosticsReport analyzerReport)
    {
        var analyzerRuleIds = CollectAnalyzerRuleIds(analyzerReport);
        var (keptViolations, removedErrors, removedWarnings, removedInfo) =
            FilterViolations(rulesReport.Violations, analyzerRuleIds);

        List<EvaluatedRuleSummary>? keptEvaluatedRules = null;
        var evalRemovedErrors = 0;
        var evalRemovedWarnings = 0;
        var evalRemovedInfo = 0;
        var evalRemovedRuleCount = 0;
        if (rulesReport.EvaluatedRules is not null)
        {
            (keptEvaluatedRules, evalRemovedRuleCount, evalRemovedErrors, evalRemovedWarnings, evalRemovedInfo) =
                FilterEvaluatedRules(rulesReport.EvaluatedRules, analyzerRuleIds);
        }

        if (removedErrors == 0 && removedWarnings == 0 && removedInfo == 0 && evalRemovedRuleCount == 0)
        {
            return rulesReport;
        }

        var (newErrors, newWarnings, newInfo, newTotal, newTruncated) = RecomputeTotals(
            rulesReport,
            keptViolations,
            keptEvaluatedRules,
            removedErrors,
            removedWarnings,
            removedInfo,
            evalRemovedErrors,
            evalRemovedWarnings,
            evalRemovedInfo);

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

    private static HashSet<string> CollectAnalyzerRuleIds(AnalyzerDiagnosticsReport analyzerReport)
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
        return analyzerRuleIds;
    }

    private static bool IsAnalyzerViolation(RuleViolation v, HashSet<string> analyzerRuleIds) =>
        (v.Details is not null && v.Details.TryGetValue("source", out var src) &&
         string.Equals(src, "analyzer", StringComparison.OrdinalIgnoreCase)) ||
        v.RuleId.StartsWith("analyzer:", StringComparison.OrdinalIgnoreCase) ||
        analyzerRuleIds.Contains(v.RuleId) ||
        IsRoslynAnalyzerRuleId(v.RuleId);

    private static bool IsAnalyzerEvaluatedRule(EvaluatedRuleSummary r, HashSet<string> analyzerRuleIds) =>
        r.Id.StartsWith("analyzer:", StringComparison.OrdinalIgnoreCase) ||
        r.Name.EndsWith(" [analyzer]", StringComparison.Ordinal) ||
        analyzerRuleIds.Contains(r.Id) ||
        IsRoslynAnalyzerRuleId(r.Id);

    private static (List<RuleViolation> Kept, int RemovedErrors, int RemovedWarnings, int RemovedInfo) FilterViolations(
        IReadOnlyList<RuleViolation> violations,
        HashSet<string> analyzerRuleIds)
    {
        var kept = new List<RuleViolation>(violations.Count);
        var removedErrors = 0;
        var removedWarnings = 0;
        var removedInfo = 0;
        foreach (var v in violations)
        {
            if (!IsAnalyzerViolation(v, analyzerRuleIds))
            {
                kept.Add(v);
                continue;
            }

            switch (v.Severity)
            {
                case RuleSeverity.Error: removedErrors++; break;
                case RuleSeverity.Warning: removedWarnings++; break;
                default: removedInfo++; break;
            }
        }
        return (kept, removedErrors, removedWarnings, removedInfo);
    }

    private static (List<EvaluatedRuleSummary> Kept, int RemovedRuleCount, int RemovedErrors, int RemovedWarnings, int RemovedInfo) FilterEvaluatedRules(
        IReadOnlyList<EvaluatedRuleSummary> evaluatedRules,
        HashSet<string> analyzerRuleIds)
    {
        var kept = new List<EvaluatedRuleSummary>(evaluatedRules.Count);
        var removedErrors = 0;
        var removedWarnings = 0;
        var removedInfo = 0;
        var removedRuleCount = 0;
        foreach (var r in evaluatedRules)
        {
            if (!IsAnalyzerEvaluatedRule(r, analyzerRuleIds))
            {
                kept.Add(r);
                continue;
            }

            removedRuleCount++;
            switch (r.Severity)
            {
                case RuleSeverity.Error: removedErrors += r.ViolationCount; break;
                case RuleSeverity.Warning: removedWarnings += r.ViolationCount; break;
                default: removedInfo += r.ViolationCount; break;
            }
        }
        return (kept, removedRuleCount, removedErrors, removedWarnings, removedInfo);
    }

    private static (int Errors, int Warnings, int Info, int Total, bool Truncated) RecomputeTotals(
        RuleCheckReport report,
        List<RuleViolation> keptViolations,
        List<EvaluatedRuleSummary>? keptEvaluatedRules,
        int removedErrors,
        int removedWarnings,
        int removedInfo,
        int evalRemovedErrors,
        int evalRemovedWarnings,
        int evalRemovedInfo)
    {
        if (!report.Truncated)
        {
            return (
                keptViolations.Count(v => v.Severity == RuleSeverity.Error),
                keptViolations.Count(v => v.Severity == RuleSeverity.Warning),
                keptViolations.Count(v => v.Severity == RuleSeverity.Info),
                keptViolations.Count,
                false);
        }

        if (keptEvaluatedRules is not null)
        {
            return RecomputeTruncatedWithRules(
                report,
                keptViolations,
                keptEvaluatedRules,
                removedErrors,
                removedWarnings,
                removedInfo,
                evalRemovedErrors,
                evalRemovedWarnings,
                evalRemovedInfo);
        }

        return RecomputeTruncated(report, keptViolations, removedErrors, removedWarnings, removedInfo);
    }

    private static (int Errors, int Warnings, int Info, int Total, bool Truncated) RecomputeTruncatedWithRules(
        RuleCheckReport report,
        List<RuleViolation> keptViolations,
        List<EvaluatedRuleSummary> keptEvaluatedRules,
        int removedErrors,
        int removedWarnings,
        int removedInfo,
        int evalRemovedErrors,
        int evalRemovedWarnings,
        int evalRemovedInfo)
    {
        var errors = Math.Max(
            keptViolations.Count(v => v.Severity == RuleSeverity.Error),
            report.ErrorCount - Math.Max(removedErrors, evalRemovedErrors));
        var warnings = Math.Max(
            keptViolations.Count(v => v.Severity == RuleSeverity.Warning),
            report.WarningCount - Math.Max(removedWarnings, evalRemovedWarnings));
        var info = Math.Max(
            keptViolations.Count(v => v.Severity == RuleSeverity.Info),
            report.InfoCount - Math.Max(removedInfo, evalRemovedInfo));
        var total = Math.Max(keptViolations.Count, keptEvaluatedRules.Sum(r => r.ViolationCount));
        return (errors, warnings, info, total, total > keptViolations.Count);
    }

    private static (int Errors, int Warnings, int Info, int Total, bool Truncated) RecomputeTruncated(
        RuleCheckReport report,
        List<RuleViolation> keptViolations,
        int removedErrors,
        int removedWarnings,
        int removedInfo)
    {
        var errors = Math.Max(0, report.ErrorCount - removedErrors);
        var warnings = Math.Max(0, report.WarningCount - removedWarnings);
        var info = Math.Max(0, report.InfoCount - removedInfo);
        var total = Math.Max(keptViolations.Count, errors + warnings + info);
        return (errors, warnings, info, total, total > keptViolations.Count);
    }

    public static string SanitizeAnalyzerNoteForHtml(string note)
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
}

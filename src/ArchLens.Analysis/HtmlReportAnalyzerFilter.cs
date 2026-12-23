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

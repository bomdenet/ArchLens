using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static class McpRulesAndDiffFormatter
{
    public static object FormatCheckRules(
        string rulesSource,
        IReadOnlyList<string> loadedPlugins,
        IReadOnlyList<string> pluginDiagnostics,
        RuleCheckReport report,
        GraphLoadStatus? loadStatus,
        int offset,
        int maxViolations,
        bool summaryOnly,
        string? snapshotId = null,
        DateTimeOffset? capturedAt = null,
        string? note = null)
    {
        var safeOffset = Math.Max(0, offset);
        var paged = summaryOnly ? [] : report.Violations.Skip(safeOffset).Take(maxViolations).ToList();
        var violationsTruncated = !summaryOnly && (safeOffset + paged.Count < report.TotalViolations);
        var acknowledged = summaryOnly ? null : report.AcknowledgedViolations?.Skip(safeOffset).Take(maxViolations).ToList();
        var acknowledgedNextOffset = acknowledged is not null && safeOffset + acknowledged.Count < report.AcknowledgedViolationCount
            ? (int?)(safeOffset + acknowledged.Count)
            : null;
        var truncated = violationsTruncated || acknowledgedNextOffset is not null;

        var ruleNames = paged.Count > 0
            ? paged
                .GroupBy(v => v.RuleId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().RuleName, StringComparer.Ordinal)
            : null;

        var evaluatedRules = report.EvaluatedRules is { Count: > 0 }
            ? report.EvaluatedRules.Select(r => new
            {
                id = r.Id,
                name = r.Name,
                severity = r.Severity,
                violations = r.ViolationCount
            }).ToList()
            : null;

        var violations = summaryOnly
            ? null
            : paged.Select(v => new
            {
                ruleId = v.RuleId,
                severity = v.Severity,
                message = v.Message,
                nodeId = v.NodeId,
                targetNodeId = v.TargetNodeId,
                location = v.Location?.ToShortString(),
                approximate = v.Details?.TryGetValue("approximate", out var approx) == true && approx == "true" ? (bool?)true : null
            }).ToList();

        return new
        {
            snapshotId,
            capturedAt,
            rulesSource,
            loadedPlugins = loadedPlugins.Count > 0 ? loadedPlugins : null,
            pluginDiagnostics = pluginDiagnostics.Count > 0 ? pluginDiagnostics : null,
            loadStatus = McpFormattingHelpers.ShouldIncludeLoadStatus(loadStatus) ? loadStatus : null,
            partial = report.SkippedDegradedProjects is { Count: > 0 } ? (bool?)true : null,
            skippedDegradedProjects = report.SkippedDegradedProjects is { Count: > 0 } ? report.SkippedDegradedProjects : null,
            suppressedCycles = report.SuppressedCycles is { Count: > 0 } ? report.SuppressedCycles : null,
            acknowledgedDeadCode = report.AcknowledgedDeadCode is { Count: > 0 } ? report.AcknowledgedDeadCode : null,
            acknowledgedViolationCount = report.AcknowledgedViolationCount,
            acknowledgedViolations = acknowledged?.Select(a => new
            {
                ruleId = a.Violation.RuleId,
                severity = a.Violation.Severity,
                message = a.Violation.Message,
                nodeId = a.Violation.NodeId,
                location = a.Violation.Location?.ToShortString(),
                symbol = a.Symbol,
                reason = a.Reason
            }),
            acknowledgedViolationsNextOffset = acknowledgedNextOffset,
            vacuousConfiguration = report.VacuousConfiguration ? (bool?)true : null,
            configurationError = report.ConfigurationError ? (bool?)true : null,
            note = note ?? report.Note,
            rulesEvaluated = report.RulesEvaluated,
            evaluatedRules,
            totalViolations = report.TotalViolations,
            errorCount = report.ErrorCount,
            warningCount = report.WarningCount,
            infoCount = report.InfoCount,
            returnedCount = summaryOnly ? (int?)null : paged.Count,
            offset = safeOffset > 0 ? (int?)safeOffset : null,
            nextOffset = violationsTruncated ? (int?)(safeOffset + paged.Count) : null,
            truncated,
            ruleNames,
            violations
        };
    }

    public static object FormatDiff(
        string rulesSource,
        string baselineSource,
        bool identicalSnapshot,
        IReadOnlyList<string> pluginDiagnostics,
        SnapshotDiffResult diff,
        GraphLoadStatus? loadStatus = null,
        string? scopeWarning = null,
        int offset = 0,
        int maxViolations = 50,
        bool summaryOnly = false)
    {
        static object ProjectViolation(RuleViolation v) => new
        {
            ruleId = v.RuleId,
            ruleName = string.Equals(v.RuleName, v.RuleId, StringComparison.Ordinal) ? null : v.RuleName,
            severity = v.Severity,
            message = v.Message,
            nodeId = v.NodeId,
            targetNodeId = v.TargetNodeId,
            location = v.Location?.ToShortString()
        };

        var safeOffset = Math.Max(0, offset);
        var safeMax = Math.Clamp(maxViolations, 1, 200);
        var newPaged = summaryOnly ? null : diff.NewViolations.Skip(safeOffset).Take(safeMax).Select(ProjectViolation).ToList();
        var resolvedPaged = summaryOnly ? null : diff.ResolvedViolations.Skip(safeOffset).Take(safeMax).Select(ProjectViolation).ToList();
        var newTrunc = newPaged is not null && (safeOffset + newPaged.Count < diff.NewViolations.Count);
        var resolvedTrunc = resolvedPaged is not null && (safeOffset + resolvedPaged.Count < diff.ResolvedViolations.Count);
        var anyTrunc = newTrunc || resolvedTrunc;

        var notes = new List<string>();
        if (identicalSnapshot)
        {
            var isIl = string.Equals(loadStatus?.Backend, "il", StringComparison.OrdinalIgnoreCase);
            notes.Add(isIl
                ? "Baseline and current point to the same compiled-assembly snapshot (no rebuilt binary changes detected since baseline; unbuilt C# source edits require rebuilding or targeting the .slnx/.csproj source path)."
                : "Baseline and current point to the same code snapshot (no C# source changes detected since baseline). Edit files and re-run diff, or pass baselineFile to compare against an earlier saved baseline.");
            if (diff.CurrentViolationCount is > 0)
            {
                notes.Add($"Active rules report {diff.CurrentViolationCount} pre-existing violation(s) on this snapshot (diff evaluates the active ruleset on both baseline and current graphs to measure code deltas; call check_rules to inspect all active violations after policy-only YAML edits).");
            }
        }
        if (!string.IsNullOrWhiteSpace(scopeWarning)) notes.Add(scopeWarning);
        if (!string.IsNullOrWhiteSpace(diff.Note)) notes.Add(diff.Note);

        return new
        {
            rulesSource,
            baselineSource,
            baselineRulesDiffer = diff.BaselineRulesDiffer,
            identicalSnapshot = identicalSnapshot ? (bool?)true : null,
            vacuousConfiguration = diff.VacuousConfiguration ? (bool?)true : null,
            configurationError = diff.ConfigurationError ? (bool?)true : null,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            note = notes.Count > 0 ? string.Join(" ", notes) : null,
            pluginDiagnostics = pluginDiagnostics.Count > 0 ? pluginDiagnostics : null,
            diff = new
            {
                baselineSnapshotId = diff.BaselineSnapshotId,
                currentSnapshotId = diff.CurrentSnapshotId,
                typeCountDelta = diff.TypeCountDelta,
                edgeCountDelta = diff.EdgeCountDelta,
                cycleCountDelta = diff.CycleCountDelta,
                violationCountDelta = diff.ViolationCountDelta,
                totalComplexityDelta = diff.TotalComplexityDelta,
                totalCognitiveDelta = diff.TotalCognitiveDelta,
                deadCodeCountDelta = diff.DeadCodeCountDelta,
                baselineViolationCount = diff.BaselineViolationCount,
                currentViolationCount = diff.CurrentViolationCount,
                totalAddedCycles = diff.AddedCycles.Count,
                totalResolvedCycles = diff.ResolvedCycles.Count,
                totalNewViolations = diff.NewViolations.Count,
                totalResolvedViolations = diff.ResolvedViolations.Count,
                offset = safeOffset > 0 ? (int?)safeOffset : null,
                nextOffset = anyTrunc ? (int?)(safeOffset + safeMax) : null,
                truncated = anyTrunc ? (bool?)true : null,
                addedCycles = summaryOnly ? null : diff.AddedCycles,
                resolvedCycles = summaryOnly ? null : diff.ResolvedCycles,
                newViolations = newPaged,
                resolvedViolations = resolvedPaged
            }
        };
    }

    public static object FormatAnalyzerDiagnostics(
        AnalyzerDiagnosticsReport report,
        GraphLoadStatus? loadStatus,
        int offset,
        int maxItems,
        bool summaryOnly,
        string? snapshotId = null,
        DateTimeOffset? capturedAt = null)
    {
        var safeOffset = Math.Max(0, offset);
        var paged = summaryOnly ? [] : report.Diagnostics.Skip(safeOffset).Take(maxItems).ToList();
        var hasNextPage = !summaryOnly && (safeOffset + paged.Count < report.Diagnostics.Count);
        var truncated = !summaryOnly && (hasNextPage || report.Truncated || safeOffset + paged.Count < report.TotalDiagnostics);

        var ruleTitles = paged.Count > 0
            ? paged
                .GroupBy(d => d.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Title, StringComparer.Ordinal)
            : null;

        var ruleSummary = (report.RuleSummary ?? [])
            .Select(s => new
            {
                id = s.Id,
                title = s.Title,
                category = s.Category,
                severity = s.Severity,
                count = s.Count,
                projectCount = s.ProjectCount,
                sampleLocations = s.SampleLocations.Count > 0
                    ? s.SampleLocations.Select(l => l.ToShortString()).ToList()
                    : null
            })
            .ToList();

        var diagnostics = summaryOnly
            ? null
            : paged.Select(d => new
            {
                id = d.Id,
                category = d.Category,
                severity = d.Severity,
                message = d.Message,
                project = d.ProjectName,
                location = d.Location?.ToShortString()
            }).ToList();

        return new
        {
            snapshotId,
            capturedAt,
            profile = report.Profile,
            analyzersLoaded = report.AnalyzersLoaded,
            totalDiagnostics = report.TotalDiagnostics,
            errorCount = report.ErrorCount,
            warningCount = report.WarningCount,
            infoCount = report.InfoCount,
            hiddenBySeverityCount = report.HiddenBySeverityCount,
            returnedCount = summaryOnly ? (int?)null : paged.Count,
            offset = safeOffset > 0 ? (int?)safeOffset : null,
            nextOffset = hasNextPage ? (int?)(safeOffset + paged.Count) : null,
            truncated,
            categories = report.Categories,
            byCategory = report.ByCategory ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            byProject = report.ByProject ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            ruleSummary,
            note = report.Note,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            ruleTitles,
            diagnostics
        };
    }
}

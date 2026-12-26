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
        var acknowledgedNextOffset = ResolvePageNextOffset(acknowledged, safeOffset, report.AcknowledgedViolationCount);
        var truncated = violationsTruncated || acknowledgedNextOffset is not null;

        var ruleNames = BuildRuleNameMap(paged);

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
                approximate = ApproximateFlag(v)
            }).ToList();

        return new
        {
            snapshotId,
            capturedAt,
            rulesSource,
            loadedPlugins = NonEmpty(loadedPlugins),
            pluginDiagnostics = NonEmpty(pluginDiagnostics),
            loadStatus = McpFormattingHelpers.ShouldIncludeLoadStatus(loadStatus) ? loadStatus : null,
            partial = TrueOrNull(report.SkippedDegradedProjects is { Count: > 0 }),
            skippedDegradedProjects = NonEmpty(report.SkippedDegradedProjects),
            suppressedCycles = NonEmpty(report.SuppressedCycles),
            acknowledgedDeadCode = NonEmpty(report.AcknowledgedDeadCode),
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
            vacuousConfiguration = TrueOrNull(report.VacuousConfiguration),
            configurationError = TrueOrNull(report.ConfigurationError),
            note = note ?? report.Note,
            rulesEvaluated = report.RulesEvaluated,
            evaluatedRules,
            totalViolations = report.TotalViolations,
            errorCount = report.ErrorCount,
            warningCount = report.WarningCount,
            infoCount = report.InfoCount,
            returnedCount = summaryOnly ? (int?)null : paged.Count,
            offset = OffsetOrNull(safeOffset),
            nextOffset = NextOffsetOrNull(violationsTruncated, safeOffset, paged.Count),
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
        var safeOffset = Math.Max(0, offset);
        var safeMax = Math.Clamp(maxViolations, 1, 200);
        var newPaged = summaryOnly ? null : diff.NewViolations.Skip(safeOffset).Take(safeMax).Select(ProjectViolation).ToList();
        var resolvedPaged = summaryOnly ? null : diff.ResolvedViolations.Skip(safeOffset).Take(safeMax).Select(ProjectViolation).ToList();
        var breakingAll = diff.BreakingChanges ?? [];
        var breakingPaged = summaryOnly ? null : breakingAll.Skip(safeOffset).Take(safeMax).Select(ProjectBreakingChange).ToList();
        var newTrunc = IsPageTruncated(newPaged, safeOffset, diff.NewViolations.Count);
        var resolvedTrunc = IsPageTruncated(resolvedPaged, safeOffset, diff.ResolvedViolations.Count);
        var breakingTrunc = IsPageTruncated(breakingPaged, safeOffset, breakingAll.Count);
        var anyTrunc = newTrunc || resolvedTrunc || breakingTrunc;
        var notes = BuildDiffNotes(identicalSnapshot, loadStatus, diff, scopeWarning);

        return new
        {
            rulesSource,
            baselineSource,
            baselineRulesDiffer = diff.BaselineRulesDiffer,
            identicalSnapshot = TrueOrNull(identicalSnapshot),
            vacuousConfiguration = TrueOrNull(diff.VacuousConfiguration),
            configurationError = TrueOrNull(diff.ConfigurationError),
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            note = notes,
            pluginDiagnostics = NonEmpty(pluginDiagnostics),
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
                totalBreakingChanges = breakingAll.Count,
                offset = OffsetOrNull(safeOffset),
                nextOffset = NextOffsetOrNull(anyTrunc, safeOffset, safeMax),
                truncated = TrueOrNull(anyTrunc),
                addedCycles = summaryOnly ? null : diff.AddedCycles,
                resolvedCycles = summaryOnly ? null : diff.ResolvedCycles,
                newViolations = newPaged,
                resolvedViolations = resolvedPaged,
                breakingChanges = breakingPaged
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
            returnedCount = ReturnedCountOrNull(summaryOnly, paged.Count),
            offset = OffsetOrNull(safeOffset),
            nextOffset = NextOffsetOrNull(hasNextPage, safeOffset, paged.Count),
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

    private static object ProjectViolation(RuleViolation v) => new
    {
        ruleId = v.RuleId,
        ruleName = string.Equals(v.RuleName, v.RuleId, StringComparison.Ordinal) ? null : v.RuleName,
        severity = v.Severity,
        message = v.Message,
        nodeId = v.NodeId,
        targetNodeId = v.TargetNodeId,
        location = v.Location?.ToShortString()
    };

    private static object ProjectBreakingChange(PublicApiBreakingChange change) => new
    {
        kind = change.Kind,
        scope = change.Scope,
        symbol = change.Symbol,
        message = change.Message,
        previousAccessibility = change.PreviousAccessibility,
        currentAccessibility = change.CurrentAccessibility,
        previousSignature = change.PreviousSignature,
        currentSignature = change.CurrentSignature,
        project = change.ProjectName,
        location = change.Location?.ToShortString()
    };

    private static bool? ApproximateFlag(RuleViolation v) =>
        v.Details?.TryGetValue("approximate", out var approx) == true && approx == "true"
            ? (bool?)true
            : null;

    private static Dictionary<string, string>? BuildRuleNameMap(IReadOnlyList<RuleViolation>? violations) =>
        violations is { Count: > 0 }
            ? violations
                .GroupBy(v => v.RuleId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().RuleName, StringComparer.Ordinal)
            : null;

    private static string? BuildDiffNotes(
        bool identicalSnapshot,
        GraphLoadStatus? loadStatus,
        SnapshotDiffResult diff,
        string? scopeWarning)
    {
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
        return notes.Count > 0 ? string.Join(" ", notes) : null;
    }

    private static bool? TrueOrNull(bool value) => value ? true : null;

    private static IReadOnlyList<T>? NonEmpty<T>(IReadOnlyList<T>? items) =>
        items is { Count: > 0 } ? items : null;

    private static IReadOnlyDictionary<string, int>? NonEmpty(IReadOnlyDictionary<string, int>? items) =>
        items is { Count: > 0 } ? items : null;

    private static int? OffsetOrNull(int offset) => offset > 0 ? (int?)offset : null;

    private static int? NextOffsetOrNull(bool hasMore, int offset, int count) =>
        hasMore ? (int?)(offset + count) : null;

    private static int? ResolvePageNextOffset<T>(IReadOnlyList<T>? page, int offset, int totalCount) =>
        page is not null && offset + page.Count < totalCount ? (int?)(offset + page.Count) : null;

    private static int? ReturnedCountOrNull(bool summaryOnly, int count) =>
        summaryOnly ? (int?)null : count;

    private static bool IsPageTruncated<T>(IReadOnlyList<T>? page, int offset, int totalCount) =>
        page is not null && (offset + page.Count < totalCount);
}

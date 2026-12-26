using System.Globalization;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class DiffOutputWriter
{
    public static void WriteSarif(
        CliContext ctx,
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot snapshot,
        SnapshotDiffResult diff,
        bool usesDefaultCycleDiff,
        string? scopeWarning,
        List<string> workspaceWarnings)
    {
        var sarifViolations = new List<RuleViolation>(diff.NewViolations);
        if (usesDefaultCycleDiff)
        {
            AddCycleViolations(sarifViolations, diff.AddedCycles);
        }
        if (diff.BreakingChanges is { Count: > 0 } breakingChanges)
        {
            AddBreakingChangeViolations(sarifViolations, breakingChanges, ctx.Request.Options.ContainsKey("fail-on-breaking"));
        }

        if (!string.IsNullOrWhiteSpace(scopeWarning))
        {
            Console.Error.WriteLine(scopeWarning);
        }

        var sarifWarnings = new List<string>(workspaceWarnings);
        var sarifErrors = new List<string>();
        if (!string.IsNullOrWhiteSpace(scopeWarning))
        {
            sarifWarnings.Add(scopeWarning);
        }

        var configExit2 = diff.VacuousConfiguration || diff.ConfigurationError;
        CollectDiffNotes(diff, configExit2, sarifWarnings, sarifErrors);
        CollectWorkspaceLoadWarnings(baseline, snapshot, sarifWarnings);

        ctx.WriteOutput(
            SarifExporter.Export(
                violations: sarifViolations,
                toolWarnings: sarifWarnings.Count > 0 ? sarifWarnings : null,
                toolErrors: sarifErrors.Count > 0 ? sarifErrors : null,
                executionSuccessful: !configExit2,
                rootPath: snapshot.Graph.RootPath),
            ctx.Request.OutputFile);
    }

    private static void AddCycleViolations(List<RuleViolation> violations, IReadOnlyList<CycleInfo> cycles)
    {
        foreach (var c in cycles)
        {
            var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
            violations.Add(new RuleViolation(
                RuleId: "ARCHLENS-CYCLE-DIFF",
                RuleName: "New dependency cycle introduced",
                Severity: RuleSeverity.Error,
                Message: $"New {c.Scope} cycle detected ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges): {display}",
                NodeId: c.Nodes.FirstOrDefault(),
                Location: c.SampleEdges?.FirstOrDefault()?.Location));
        }
    }

    private static void AddBreakingChangeViolations(
        List<RuleViolation> violations,
        IReadOnlyList<PublicApiBreakingChange> breakingChanges,
        bool asError)
    {
        var severity = asError ? RuleSeverity.Error : RuleSeverity.Warning;
        foreach (var change in breakingChanges)
        {
            violations.Add(new RuleViolation(
                RuleId: "ARCHLENS-API-BREAKING",
                RuleName: "Public API breaking change",
                Severity: severity,
                Message: $"[{change.Kind}] {change.Message}",
                NodeId: change.Symbol,
                Location: change.Location));
        }
    }

    private static void CollectDiffNotes(
        SnapshotDiffResult diff,
        bool configExit2,
        List<string> warnings,
        List<string> errors)
    {
        if (configExit2)
        {
            errors.Add(ResolveConfigErrorMessage(diff));
        }
        else if (!string.IsNullOrWhiteSpace(diff.Note))
        {
            warnings.Add(diff.Note);
        }
    }

    private static string ResolveConfigErrorMessage(SnapshotDiffResult diff)
    {
        if (!string.IsNullOrWhiteSpace(diff.Note))
        {
            return diff.Note;
        }
        var cfgMsgs = diff.NewViolations
            .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var flag) && flag == "true")
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return cfgMsgs.Count > 0 ? string.Join(" ", cfgMsgs) : "Invalid or vacuous rule configuration.";
    }

    private static void CollectWorkspaceLoadWarnings(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot snapshot,
        List<string> warnings)
    {
        if (baseline.Graph.LoadStatus is { Degraded: true } degBase)
        {
            warnings.Add($"Degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly).");
        }
        if (snapshot.Graph.LoadStatus is { Degraded: true } degCur)
        {
            warnings.Add(degCur.Note ?? $"Degraded workspace during diff ({degCur.ProjectsLoaded}/{degCur.ProjectsExpected} projects loaded cleanly).");
        }
    }

    public static void RenderText(
        TextWriter w,
        ArchitectureSnapshot snapshot,
        SnapshotDiffResult diff,
        string? scopeWarning,
        List<string> workspaceWarnings)
    {
        w.WriteLine($"Architecture Diff ({diff.BaselineSnapshotId} -> {diff.CurrentSnapshotId}):");
        if (!string.IsNullOrWhiteSpace(diff.BaselineSource))
            w.WriteLine($"  Baseline source: {diff.BaselineSource}");
        foreach (var wsWarn in workspaceWarnings)
            w.WriteLine($"  Warning: {wsWarn}");
        if (snapshot.Graph.LoadStatus is { } diffTextLs && (diffTextLs.Degraded || diffTextLs.Approximate))
            CliFormatting.WriteLoadStatusTextNotice(w, diffTextLs);
        if (!string.IsNullOrWhiteSpace(scopeWarning))
            w.WriteLine($"  {scopeWarning}");
        if (!string.IsNullOrWhiteSpace(diff.Note))
            w.WriteLine($"  Warning: {diff.Note}");

        w.WriteLine($"  Types delta: {FormatDelta(diff.TypeCountDelta)} | Edges delta: {FormatDelta(diff.EdgeCountDelta)} | Cycles delta: {FormatDelta(diff.CycleCountDelta)} | Violations delta: {FormatDelta(diff.ViolationCountDelta)}");

        var metricDeltas = new List<string>(4);
        if (diff.TotalComplexityDelta.HasValue)
            metricDeltas.Add($"Total complexity delta: {FormatDelta(diff.TotalComplexityDelta.Value)}");
        if (diff.TotalCognitiveDelta.HasValue)
            metricDeltas.Add($"Total cognitive delta: {FormatDelta(diff.TotalCognitiveDelta.Value)}");
        if (diff.DeadCodeCountDelta.HasValue)
            metricDeltas.Add($"Dead-code delta: {FormatDelta(diff.DeadCodeCountDelta.Value)}");
        if (diff.BreakingChanges is { Count: > 0 } breaking)
            metricDeltas.Add($"Breaking changes: {breaking.Count}");
        if (metricDeltas.Count > 0)
            w.WriteLine($"  {string.Join(" | ", metricDeltas)}");

        RenderDiffCyclesAndViolations(w, diff);
    }

    private static void RenderDiffCyclesAndViolations(TextWriter w, SnapshotDiffResult diff)
    {
        if (diff.AddedCycles.Count > 0)
        {
            w.WriteLine($"\nAdded Cycles ({diff.AddedCycles.Count}):");
            foreach (var c in diff.AddedCycles)
            {
                var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                w.WriteLine($"  + {c.Scope} ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display}");
            }
        }
        if (diff.ResolvedCycles.Count > 0)
        {
            w.WriteLine($"\nResolved Cycles ({diff.ResolvedCycles.Count}):");
            foreach (var c in diff.ResolvedCycles)
            {
                var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                w.WriteLine($"  - ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display}");
            }
        }
        if (diff.NewViolations.Count > 0)
        {
            w.WriteLine($"\nNew Violations ({diff.NewViolations.Count}):");
            foreach (var v in diff.NewViolations)
            {
                var loc = v.Location is not null ? $" at {v.Location.ToShortString()}" : string.Empty;
                w.WriteLine($"  + [{v.Severity}] {v.RuleId}: {v.Message}{loc}");
            }
        }
        if (diff.ResolvedViolations.Count > 0)
        {
            w.WriteLine($"\nResolved Violations ({diff.ResolvedViolations.Count}):");
            foreach (var v in diff.ResolvedViolations)
            {
                w.WriteLine($"  - [{v.Severity}] {v.RuleId}: {v.Message}");
            }
        }
        if (diff.BreakingChanges is { Count: > 0 } breakingChanges)
        {
            w.WriteLine($"\nPublic API Breaking Changes ({breakingChanges.Count}):");
            foreach (var change in breakingChanges)
            {
                var loc = change.Location is not null ? $" at {change.Location.ToShortString()}" : string.Empty;
                w.WriteLine($"  ! [{change.Kind}] {change.Message}{loc}");
            }
        }
    }

    private static string FormatDelta(int delta) => delta.ToString("+#;-#;0", CultureInfo.InvariantCulture);
}

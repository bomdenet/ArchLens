using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class SnapshotDiffGraphComparer
{
    public static (IReadOnlyList<RuleViolation> Base, IReadOnlyList<RuleViolation> Current) ExcludeUnionDegradedProjects(
        CodeGraph baseGraph,
        CodeGraph currGraph,
        IReadOnlyList<RuleViolation> baseViolations,
        IReadOnlyList<RuleViolation> currViolations)
    {
        var unionDegraded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (baseGraph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } bDeg })
            unionDegraded.UnionWith(bDeg);
        if (currGraph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } cDeg })
            unionDegraded.UnionWith(cDeg);

        if (unionDegraded.Count == 0)
        {
            return (baseViolations, currViolations);
        }

        return (
            baseViolations.Where(v =>
            {
                var projs = RuleCheckCoordinator.ResolveViolationProjects(baseGraph, v);
                return projs.Count == 0 || !projs.All(unionDegraded.Contains);
            }).ToList(),
            currViolations.Where(v =>
            {
                var projs = RuleCheckCoordinator.ResolveViolationProjects(currGraph, v);
                return projs.Count == 0 || !projs.All(unionDegraded.Contains);
            }).ToList());
    }

    public static (int CycleCountDelta, List<CycleInfo> AddedCycles, List<CycleInfo> ResolvedCycles) ComputeCycleDiff(
        CodeGraph baseGraph,
        CodeGraph currentGraph,
        List<IArchitectureRule> ruleList,
        IReadOnlyList<RuleViolation> baseViolations,
        IReadOnlyList<RuleViolation> currViolations)
    {
        var cycleScopes = ruleList.OfType<NoCyclesRule>().Select(r => r.Scope).Distinct().Order().ToList();
        var baseCycles = FindDiffCycles(baseGraph, baseViolations, cycleScopes);
        var currCycles = FindDiffCycles(currentGraph, currViolations, cycleScopes);
        var baseCycleKeys = baseCycles.Select(CycleDetector.GetCycleKey).ToHashSet(StringComparer.Ordinal);
        var currCycleKeys = currCycles.Select(CycleDetector.GetCycleKey).ToHashSet(StringComparer.Ordinal);
        var currCycleNodeSets = currCycles
            .Select(c => (c.Scope, Nodes: c.Nodes.ToHashSet(StringComparer.Ordinal)))
            .ToList();
        var addedCycles = currCycles.Where(c => !baseCycleKeys.Contains(CycleDetector.GetCycleKey(c))).ToList();
        var resolvedCycles = baseCycles
            .Where(c => !currCycleKeys.Contains(CycleDetector.GetCycleKey(c)) &&
                        !currCycleNodeSets.Any(curr => curr.Scope == c.Scope && c.Nodes.All(curr.Nodes.Contains)))
            .ToList();
        return (currCycles.Count - baseCycles.Count, addedCycles, resolvedCycles);
    }

    public static bool ComputeConfigurationError(
        bool incompatibleMethodBaseline,
        RuleCheckReport? baseReport,
        RuleCheckReport? currReport) =>
        incompatibleMethodBaseline ||
        (baseReport?.ConfigurationError ?? false) ||
        (currReport?.ConfigurationError ?? false);

    public static bool ResolveVacuousConfiguration(RuleCheckReport? currReport) =>
        currReport?.VacuousConfiguration ?? false;

    public static SnapshotDiffResult AttachBreakingChanges(
        SnapshotDiffResult result,
        CodeGraph baseline,
        CodeGraph current,
        bool excludeDegradedProjects,
        bool emptyBaseline)
    {
        var breakingChanges = PublicApiDiffAnalyzer.Diff(baseline, current, excludeDegradedProjects);
        var note = result.Note;
        if (!emptyBaseline && baseline.MethodsIncluded != current.MethodsIncluded)
        {
            const string skipNote = "Member-level public API breaking-change diff was skipped because only one snapshot includes method nodes (pass --include-methods / includeMethods: true on both snapshots).";
            note = string.IsNullOrWhiteSpace(note) ? skipNote : $"{note} {skipNote}";
        }
        return result with
        {
            BreakingChanges = breakingChanges,
            Note = note
        };
    }

    private static IReadOnlyList<CycleInfo> FindDiffCycles(
        CodeGraph graph,
        IReadOnlyList<RuleViolation> violations,
        IReadOnlyList<NodeKind> configuredScopes)
    {
        if (configuredScopes.Count == 0)
        {
            var cycles = CycleDetector.FindCycles(graph, NodeKind.Namespace);
            if (cycles.Count == 0) return [];
            var nsAdj = graph.BuildAdjacency(NodeKind.Namespace);
            return cycles
                .Where(c => !CycleDetector.IsMigrationNamespaceCycle(c.Nodes, nsAdj) &&
                            !CycleDetector.IsParentChildNamespaceCycle(c.Nodes, nsAdj))
                .ToList();
        }

        var reportedKeys = violations
            .Select(v => v.Details?.GetValueOrDefault("cycleKey"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return configuredScopes
            .Where(scope => reportedKeys.Any(key => key.StartsWith($"{scope}:", StringComparison.Ordinal)))
            .SelectMany(scope => CycleDetector.FindCycles(graph, scope))
            .Where(c => reportedKeys.Contains(CycleDetector.GetCycleKey(c)))
            .ToList();
    }
}

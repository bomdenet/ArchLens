using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class SnapshotDiffer
{
    public static SnapshotDiffResult Diff(
        MetricsEngine metricsEngine,
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        DeadCodeAnalyzer deadCodeAnalyzer,
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        IEnumerable<IArchitectureRule>? rules = null,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        bool excludeDegradedProjects = true,
        string? rootNamespace = null,
        string? baselineSource = null,
        bool includeDeadCodeDelta = true)
    {
        var baseTypeNodes = baseline.Graph.GetNodes(NodeKind.Type).ToList();
        var currTypeNodes = current.Graph.GetNodes(NodeKind.Type).ToList();
        var totalComplexityDelta = currTypeNodes.Sum(t => t.CyclomaticComplexity) - baseTypeNodes.Sum(t => t.CyclomaticComplexity);
        var totalCognitiveDelta = ComputeCognitiveDelta(baseline, current, baseTypeNodes, currTypeNodes);

        var ruleList = rules?.ToList() ?? [];
        var extraCalcs = extraMetricCalculators?.ToList();
        var extraDetectors = extraEntryPointDetectors?.ToList();
        var emptyBaseline = baseline.Graph.Nodes.Count == 0 && current.Graph.Nodes.Count > 0;

        var (baseReport, currReport) = SnapshotDiffRuleRunner.EvaluateReports(
            metricsEngine,
            baseDetectors,
            baseline,
            current,
            ruleList,
            extraCalcs,
            extraDetectors,
            excludeDegradedProjects,
            rootNamespace,
            emptyBaseline);

        var (baseViolations, currViolations) = ResolveRuleViolations(
            baseline,
            current,
            baseReport,
            currReport,
            excludeDegradedProjects);

        var (cycleCountDelta, addedCycles, resolvedCycles) = SnapshotDiffGraphComparer.ComputeCycleDiff(
            baseline.Graph,
            current.Graph,
            ruleList,
            baseViolations,
            currViolations);
        var (newViolations, resolvedViolations) = ComputeViolationDiff(baseViolations, currViolations);

        var (diffNotes, baselineRulesDiffer, incompatibleMethodBaseline) = SnapshotDiffNotesBuilder.Build(
            baseline,
            current,
            ruleList,
            emptyBaseline,
            currReport,
            currViolations);

        var deadCodeCountDelta = ComputeDeadCodeDelta(
            includeDeadCodeDelta,
            emptyBaseline,
            deadCodeAnalyzer,
            baseDetectors,
            extraDetectors,
            baseline,
            current);

        var result = new SnapshotDiffResult
        {
            BaselineSnapshotId = baseline.SnapshotId,
            CurrentSnapshotId = current.SnapshotId,
            TypeCountDelta = currTypeNodes.Count - baseTypeNodes.Count,
            EdgeCountDelta = current.Graph.Edges.Count - baseline.Graph.Edges.Count,
            CycleCountDelta = cycleCountDelta,
            ViolationCountDelta = currViolations.Count - baseViolations.Count,
            AddedCycles = addedCycles,
            ResolvedCycles = resolvedCycles,
            NewViolations = newViolations,
            ResolvedViolations = resolvedViolations,
            VacuousConfiguration = SnapshotDiffGraphComparer.ResolveVacuousConfiguration(currReport),
            Note = diffNotes.Count > 0 ? string.Join(" ", diffNotes) : null,
            BaselineViolationCount = baseViolations.Count,
            CurrentViolationCount = currViolations.Count,
            ConfigurationError = SnapshotDiffGraphComparer.ComputeConfigurationError(
                incompatibleMethodBaseline,
                baseReport,
                currReport),
            BaselineRulesDiffer = baselineRulesDiffer,
            TotalComplexityDelta = totalComplexityDelta,
            TotalCognitiveDelta = totalCognitiveDelta,
            DeadCodeCountDelta = deadCodeCountDelta,
            BaselineSource = baselineSource
        };
        return SnapshotDiffGraphComparer.AttachBreakingChanges(
            result, baseline.Graph, current.Graph, excludeDegradedProjects, emptyBaseline);
    }

    private static int? ComputeCognitiveDelta(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        List<CodeNode> baseTypeNodes,
        List<CodeNode> currTypeNodes)
    {
        if (baseline.Graph.LoadStatus?.Approximate == true ||
            current.Graph.LoadStatus?.Approximate == true)
        {
            return null;
        }

        return currTypeNodes.Sum(t => t.CognitiveComplexity) - baseTypeNodes.Sum(t => t.CognitiveComplexity);
    }

    private static (IReadOnlyList<RuleViolation> BaseViolations, IReadOnlyList<RuleViolation> CurrentViolations) ResolveRuleViolations(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        RuleCheckReport? baseReport,
        RuleCheckReport? currReport,
        bool excludeDegradedProjects)
    {
        IReadOnlyList<RuleViolation> baseViolations = baseReport?.Violations ?? [];
        IReadOnlyList<RuleViolation> currViolations = currReport?.Violations ?? [];

        if (excludeDegradedProjects)
        {
            (baseViolations, currViolations) = SnapshotDiffGraphComparer.ExcludeUnionDegradedProjects(
                baseline.Graph,
                current.Graph,
                baseViolations,
                currViolations);
        }

        return (baseViolations, currViolations);
    }

    private static int? ComputeDeadCodeDelta(
        bool includeDeadCodeDelta,
        bool emptyBaseline,
        DeadCodeAnalyzer deadCodeAnalyzer,
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        List<IEntryPointDetector>? extraDetectors,
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current)
    {
        if (!includeDeadCodeDelta || emptyBaseline)
        {
            return null;
        }

        var effectiveDeadCodeAnalyzer = extraDetectors is null
            ? deadCodeAnalyzer
            : new DeadCodeAnalyzer(RuleCheckCoordinator.MergeDetectors(baseDetectors, extraDetectors));
        var baseDead = effectiveDeadCodeAnalyzer.Analyze(baseline.Graph, NodeKind.Type, maxItems: 1, profile: "auto").UnreferencedCount;
        var currDead = effectiveDeadCodeAnalyzer.Analyze(current.Graph, NodeKind.Type, maxItems: 1, profile: "auto").UnreferencedCount;
        return currDead - baseDead;
    }

    private static (List<RuleViolation> NewViolations, List<RuleViolation> ResolvedViolations) ComputeViolationDiff(
        IReadOnlyList<RuleViolation> baseViolations,
        IReadOnlyList<RuleViolation> currViolations)
    {
        var baseVKeys = baseViolations.Select(ViolationKey).ToHashSet(StringComparer.Ordinal);
        var currVKeys = currViolations.Select(ViolationKey).ToHashSet(StringComparer.Ordinal);
        var newViolations = currViolations.Where(v => !baseVKeys.Contains(ViolationKey(v))).ToList();
        var resolvedViolations = baseViolations
            .Where(v => !IsConfigErrorViolation(v) && !currVKeys.Contains(ViolationKey(v)))
            .ToList();
        return (newViolations, resolvedViolations);
    }

    private static string ViolationKey(RuleViolation v)
    {
        if (v.Details is not null && v.Details.TryGetValue("cycleKey", out var cycleKey) && !string.IsNullOrEmpty(cycleKey))
            return $"{v.RuleId}|{cycleKey}";
        if (v.Details is not null && v.Details.TryGetValue("dependencyTypeId", out var depTypeId) && !string.IsNullOrEmpty(depTypeId))
            return $"{v.RuleId}|{v.NodeId}|{depTypeId}|{v.TargetNodeId}";
        if (!string.IsNullOrEmpty(v.NodeId) && !string.IsNullOrEmpty(v.TargetNodeId))
            return $"{v.RuleId}|{v.NodeId}|{v.TargetNodeId}";
        if (!string.IsNullOrEmpty(v.NodeId) &&
            (v.Message.StartsWith("Metric '", StringComparison.Ordinal) ||
             v.Message.StartsWith("God class candidate '", StringComparison.Ordinal) ||
             v.Message.StartsWith("Potentially dead ", StringComparison.Ordinal)))
            return $"{v.RuleId}|{v.NodeId}";
        return $"{v.RuleId}|{v.NodeId}|{v.TargetNodeId}|{v.Message}";
    }

    private static bool IsConfigErrorViolation(RuleViolation v) =>
        v.Details is not null && v.Details.TryGetValue("configError", out var ce) && ce == "true";
}

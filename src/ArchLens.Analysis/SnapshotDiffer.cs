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
        int? totalCognitiveDelta = (baseline.Graph.LoadStatus?.Approximate == true || current.Graph.LoadStatus?.Approximate == true)
            ? null
            : currTypeNodes.Sum(t => t.CognitiveComplexity) - baseTypeNodes.Sum(t => t.CognitiveComplexity);

        var ruleList = rules?.ToList() ?? [];
        var cycleScopes = ruleList.OfType<NoCyclesRule>().Select(r => r.Scope).Distinct().Order().ToList();
        var extraCalcs = extraMetricCalculators?.ToList();
        var extraDetectors = extraEntryPointDetectors?.ToList();
        var emptyBaseline = baseline.Graph.Nodes.Count == 0 && current.Graph.Nodes.Count > 0;

        var baseReport = ruleList.Count > 0
            ? RuleCheckCoordinator.CheckRules(metricsEngine, baseDetectors, baseline.Graph, ruleList, int.MaxValue,
                includeAnalyzerDiagnostics: false, extraMetricCalculators: extraCalcs, extraEntryPointDetectors: extraDetectors,
                excludeDegradedProjects: excludeDegradedProjects, rootNamespace: emptyBaseline ? null : rootNamespace)
            : null;
        var currReport = ruleList.Count > 0
            ? RuleCheckCoordinator.CheckRules(metricsEngine, baseDetectors, current.Graph, ruleList, int.MaxValue,
                includeAnalyzerDiagnostics: false, extraMetricCalculators: extraCalcs, extraEntryPointDetectors: extraDetectors,
                excludeDegradedProjects: excludeDegradedProjects, rootNamespace: rootNamespace)
            : null;

        IReadOnlyList<RuleViolation> baseViolations = baseReport?.Violations ?? [];
        IReadOnlyList<RuleViolation> currViolations = currReport?.Violations ?? [];

        if (excludeDegradedProjects)
        {
            (baseViolations, currViolations) = ExcludeUnionDegradedProjects(baseline.Graph, current.Graph, baseViolations, currViolations);
        }

        var baseCycles = FindDiffCycles(baseline.Graph, baseViolations, cycleScopes);
        var currCycles = FindDiffCycles(current.Graph, currViolations, cycleScopes);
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

        var baseVKeys = baseViolations.Select(ViolationKey).ToHashSet(StringComparer.Ordinal);
        var currVKeys = currViolations.Select(ViolationKey).ToHashSet(StringComparer.Ordinal);
        var newViolations = currViolations.Where(v => !baseVKeys.Contains(ViolationKey(v))).ToList();
        var resolvedViolations = baseViolations.Where(v => !IsConfigErrorViolation(v) && !currVKeys.Contains(ViolationKey(v))).ToList();

        var (diffNotes, baselineRulesDiffer, incompatibleMethodBaseline) = BuildDiffNotes(
            baseline, current, ruleList, emptyBaseline, currReport, currViolations);

        int? deadCodeCountDelta = null;
        if (includeDeadCodeDelta && !emptyBaseline)
        {
            var effectiveDeadCodeAnalyzer = extraDetectors is null
                ? deadCodeAnalyzer
                : new DeadCodeAnalyzer(RuleCheckCoordinator.MergeDetectors(baseDetectors, extraDetectors));
            var baseDead = effectiveDeadCodeAnalyzer.Analyze(baseline.Graph, NodeKind.Type, maxItems: 1, profile: "auto").UnreferencedCount;
            var currDead = effectiveDeadCodeAnalyzer.Analyze(current.Graph, NodeKind.Type, maxItems: 1, profile: "auto").UnreferencedCount;
            deadCodeCountDelta = currDead - baseDead;
        }

        return new SnapshotDiffResult(
            BaselineSnapshotId: baseline.SnapshotId,
            CurrentSnapshotId: current.SnapshotId,
            TypeCountDelta: currTypeNodes.Count - baseTypeNodes.Count,
            EdgeCountDelta: current.Graph.Edges.Count - baseline.Graph.Edges.Count,
            CycleCountDelta: currCycles.Count - baseCycles.Count,
            ViolationCountDelta: currViolations.Count - baseViolations.Count,
            AddedCycles: addedCycles,
            ResolvedCycles: resolvedCycles,
            NewViolations: newViolations,
            ResolvedViolations: resolvedViolations,
            VacuousConfiguration: currReport?.VacuousConfiguration ?? false,
            Note: diffNotes.Count > 0 ? string.Join(" ", diffNotes) : null,
            BaselineViolationCount: baseViolations.Count,
            CurrentViolationCount: currViolations.Count,
            ConfigurationError: incompatibleMethodBaseline || (baseReport?.ConfigurationError ?? false) || (currReport?.ConfigurationError ?? false),
            BaselineRulesDiffer: baselineRulesDiffer,
            TotalComplexityDelta: totalComplexityDelta,
            TotalCognitiveDelta: totalCognitiveDelta,
            DeadCodeCountDelta: deadCodeCountDelta,
            BaselineSource: baselineSource);
    }

    private static (IReadOnlyList<RuleViolation> Base, IReadOnlyList<RuleViolation> Current) ExcludeUnionDegradedProjects(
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

    private static (List<string> Notes, bool? BaselineRulesDiffer, bool IncompatibleMethodBaseline) BuildDiffNotes(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        List<IArchitectureRule> ruleList,
        bool emptyBaseline,
        RuleCheckReport? currReport,
        IReadOnlyList<RuleViolation> currViolations)
    {
        var diffNotes = new List<string>();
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
        if (emptyBaseline)
        {
            diffNotes.Add("Warning: baseline graph contains 0 nodes; diff deltas compare against an empty baseline.");
        }

        var incompatibleMethodBaseline = baseline.Graph.MethodsIncluded != current.Graph.MethodsIncluded &&
            (ruleList.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
             ruleList.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
             ruleList.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method));
        if (incompatibleMethodBaseline)
        {
            diffNotes.Add(
                $"Baseline was captured with includeMethods={baseline.Graph.MethodsIncluded.ToString().ToLowerInvariant()}, which is incompatible with active method-scoped rules (current includeMethods={current.Graph.MethodsIncluded.ToString().ToLowerInvariant()}). Re-create the baseline with '--include-methods' (MCP: includeMethods: true).");
        }
        if (!string.IsNullOrWhiteSpace(currReport?.Note))
        {
            diffNotes.Add(currReport.Note);
        }

        var configErrorMessages = currViolations
            .Where(IsConfigErrorViolation)
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (configErrorMessages.Count > 0)
        {
            diffNotes.Add($"Configuration/evaluation error: {string.Join(" | ", configErrorMessages)}");
        }

        return (diffNotes, baselineRulesDiffer, incompatibleMethodBaseline);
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

using System.Globalization;
using ArchLens.Model;

namespace ArchLens.Analysis;

public sealed class ForbidDependencyRule : IArchitectureRule
{
    private readonly IReadOnlyList<string> _fromPatterns;
    private readonly IReadOnlyList<string> _forbiddenTargets;
    private readonly IReadOnlyList<string>? _excludeFromPatterns;
    private readonly IReadOnlyList<string>? _excludeToPatterns;
    private readonly IReadOnlyList<string>? _fromProjectPatterns;
    private readonly IReadOnlyList<string>? _toProjectPatterns;
    private readonly IReadOnlyList<string>? _excludeFromProjectPatterns;

    public ForbidDependencyRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        string fromPattern,
        IReadOnlyList<string> forbiddenTargets,
        IReadOnlyList<string>? excludeFromPatterns = null,
        IReadOnlyList<string>? fromProjectPatterns = null,
        IReadOnlyList<string>? toProjectPatterns = null,
        IReadOnlyList<string>? excludeFromProjectPatterns = null,
        IReadOnlyList<string>? excludeToPatterns = null)
        : this(id, name, description, severity, [fromPattern], forbiddenTargets, excludeFromPatterns,
            fromProjectPatterns, toProjectPatterns, excludeFromProjectPatterns, excludeToPatterns)
    {
    }

    public ForbidDependencyRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        IReadOnlyList<string> fromPatterns,
        IReadOnlyList<string> forbiddenTargets,
        IReadOnlyList<string>? excludeFromPatterns = null,
        IReadOnlyList<string>? fromProjectPatterns = null,
        IReadOnlyList<string>? toProjectPatterns = null,
        IReadOnlyList<string>? excludeFromProjectPatterns = null,
        IReadOnlyList<string>? excludeToPatterns = null)
    {
        Id = id;
        Name = name;
        Description = description;
        Severity = severity;
        _fromPatterns = fromPatterns;
        _forbiddenTargets = forbiddenTargets;
        _excludeFromPatterns = excludeFromPatterns;
        _excludeToPatterns = excludeToPatterns;
        _fromProjectPatterns = fromProjectPatterns;
        _toProjectPatterns = toProjectPatterns;
        _excludeFromProjectPatterns = excludeFromProjectPatterns;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public RuleSeverity Severity { get; }

    internal int CountMatchedSourceSymbols(CodeGraph graph) =>
        graph.GetNodes(NodeKind.Type).Count(MatchesSourceNode);

    internal int CountMatchedTargetSymbols(CodeGraph graph)
    {
        var hasTargetNamespaces = _forbiddenTargets.Count > 0;
        var hasTargetProjects = _toProjectPatterns is { Count: > 0 };
        if (!hasTargetNamespaces && !hasTargetProjects)
        {
            return 0;
        }

        var count = CountMatchedTypeTargets(graph, hasTargetNamespaces, hasTargetProjects);
        if (hasTargetNamespaces)
        {
            count += CountMatchedExternalTargets(graph);
        }
        return count;
    }

    private int CountMatchedTypeTargets(CodeGraph graph, bool hasTargetNamespaces, bool hasTargetProjects)
    {
        var count = 0;
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (hasTargetNamespaces && !GlobMatcher.MatchesAny(node.FullName, _forbiddenTargets)) continue;
            if (hasTargetProjects && !GlobMatcher.MatchesAny(node.ProjectName, _toProjectPatterns!)) continue;
            if (_excludeToPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, _excludeToPatterns)) continue;
            count++;
        }
        return count;
    }

    private int CountMatchedExternalTargets(CodeGraph graph)
    {
        var externalTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dependency in graph.ExternalDependencies)
        {
            if (_excludeToPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(dependency.TargetFullName, _excludeToPatterns))
            {
                continue;
            }
            if (!GlobMatcher.MatchesAny(dependency.TargetFullName, _forbiddenTargets))
            {
                continue;
            }

            var source = ResolveExternalSourceType(graph, dependency.FromNodeId);
            if (source is null || !MatchesSourceNode(source))
            {
                continue;
            }

            externalTargets.Add(dependency.TargetFullName);
        }
        return externalTargets.Count;
    }

    private bool MatchesSourceNode(CodeNode from)
    {
        if (_fromPatterns.Count > 0 && !GlobMatcher.MatchesAny(from.FullName, _fromPatterns))
        {
            return false;
        }
        if (_fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(from.ProjectName, _fromProjectPatterns))
        {
            return false;
        }
        if (_excludeFromPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(from.FullName, _excludeFromPatterns))
        {
            return false;
        }
        if (_excludeFromProjectPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(from.ProjectName, _excludeFromProjectPatterns))
        {
            return false;
        }
        return true;
    }

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics)
    {
        var hasTargetNamespaces = _forbiddenTargets.Count > 0;
        var hasTargetProjects = _toProjectPatterns is { Count: > 0 };
        if (!hasTargetNamespaces && !hasTargetProjects)
        {
            yield break;
        }

        var seenPairs = new HashSet<(string From, string To)>();
        foreach (var violation in EvaluateGraphEdges(graph, hasTargetNamespaces, hasTargetProjects, seenPairs))
        {
            yield return violation;
        }

        if (!hasTargetNamespaces)
        {
            yield break;
        }

        foreach (var violation in EvaluateExternalDependencies(graph, seenPairs))
        {
            yield return violation;
        }
    }

    private IEnumerable<RuleViolation> EvaluateGraphEdges(
        CodeGraph graph,
        bool hasTargetNamespaces,
        bool hasTargetProjects,
        HashSet<(string From, string To)> seenPairs)
    {
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind == DependencyKind.ProjectReference)
            {
                if (TryCreateProjectReferenceViolation(graph, edge, hasTargetNamespaces, hasTargetProjects, seenPairs) is { } projectViolation)
                {
                    yield return projectViolation;
                }
                continue;
            }

            var from = graph.FindNode(edge.FromId);
            var to = graph.FindNode(edge.ToId);
            if (!IsRelevantTypeEdge(from, to))
            {
                continue;
            }

            if (!MatchesSourceNode(from!))
            {
                continue;
            }

            if (_excludeToPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(to!.FullName, _excludeToPatterns))
            {
                continue;
            }

            if (!MatchesTargetForEdge(from!, to!, hasTargetNamespaces, hasTargetProjects))
            {
                continue;
            }

            if (!seenPairs.Add((from!.Id, to!.Id)))
            {
                continue;
            }

            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Forbidden dependency: '{from.FullName}' depends on '{to.FullName}' ({edge.Kind}).",
                NodeId: from.Id,
                TargetNodeId: to.Id,
                Location: edge.Location ?? from.Location);
        }
    }

    private RuleViolation? TryCreateProjectReferenceViolation(
        CodeGraph graph,
        DependencyEdge edge,
        bool hasTargetNamespaces,
        bool hasTargetProjects,
        HashSet<(string From, string To)> seenPairs)
    {
        if (!AppliesToProjectReferenceRule(hasTargetNamespaces, hasTargetProjects))
        {
            return null;
        }

        var fromProj = graph.FindNode(edge.FromId);
        var toProj = graph.FindNode(edge.ToId);
        if (fromProj is not { Kind: NodeKind.Project } || toProj is not { Kind: NodeKind.Project })
        {
            return null;
        }

        if (_fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(fromProj.ProjectName, _fromProjectPatterns))
        {
            return null;
        }
        if (_excludeFromProjectPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(fromProj.ProjectName, _excludeFromProjectPatterns))
        {
            return null;
        }
        if (!MatchesForbiddenOutsideSelf(fromProj.ProjectName, toProj.ProjectName, _fromProjectPatterns, _toProjectPatterns!))
        {
            return null;
        }
        if (!seenPairs.Add((fromProj.Id, toProj.Id)))
        {
            return null;
        }

        return new RuleViolation(
            RuleId: Id,
            RuleName: Name,
            Severity: Severity,
            Message: $"Forbidden project dependency: '{fromProj.ProjectName}' references '{toProj.ProjectName}' (ProjectReference).",
            NodeId: fromProj.Id,
            TargetNodeId: toProj.Id,
            Location: edge.Location ?? fromProj.Location);
    }

    private bool AppliesToProjectReferenceRule(bool hasTargetNamespaces, bool hasTargetProjects) =>
        !hasTargetNamespaces &&
        hasTargetProjects &&
        (_fromPatterns.Count == 0 || _fromPatterns.All(p => p.Trim() is "*" or "**")) &&
        (_excludeFromPatterns is null || _excludeFromPatterns.Count == 0);

    private static bool IsRelevantTypeEdge(CodeNode? from, CodeNode? to) =>
        from is not null && to is not null && from.Kind == NodeKind.Type && to.Kind == NodeKind.Type;

    private bool MatchesTargetForEdge(CodeNode from, CodeNode to, bool hasTargetNamespaces, bool hasTargetProjects)
    {
        if (hasTargetNamespaces &&
            !MatchesForbiddenOutsideSelf(from.FullName, to.FullName, _fromPatterns, _forbiddenTargets))
        {
            return false;
        }

        if (!hasTargetProjects)
        {
            return true;
        }

        if (hasTargetNamespaces)
        {
            return GlobMatcher.MatchesAny(to.ProjectName, _toProjectPatterns!);
        }
        return MatchesForbiddenOutsideSelf(from.ProjectName, to.ProjectName, _fromProjectPatterns, _toProjectPatterns!);
    }

    private IEnumerable<RuleViolation> EvaluateExternalDependencies(
        CodeGraph graph,
        HashSet<(string From, string To)> seenPairs)
    {
        foreach (var dependency in graph.ExternalDependencies)
        {
            var from = ResolveExternalSourceType(graph, dependency.FromNodeId);
            if (from is null || !MatchesSourceNode(from))
            {
                continue;
            }

            if (_excludeToPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(dependency.TargetFullName, _excludeToPatterns))
            {
                continue;
            }

            if (!GlobMatcher.MatchesAny(dependency.TargetFullName, _forbiddenTargets))
            {
                continue;
            }

            if (!seenPairs.Add((from.Id, $"external:{dependency.TargetFullName}")))
            {
                continue;
            }

            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Forbidden dependency: '{from.FullName}' depends on external type '{dependency.TargetFullName}' ({dependency.Kind}).",
                NodeId: from.Id,
                TargetNodeId: null,
                Location: dependency.Location ?? from.Location);
        }
    }

    private static CodeNode? ResolveExternalSourceType(CodeGraph graph, string sourceNodeId)
    {
        var node = graph.FindNode(sourceNodeId);
        if (node is null)
        {
            return null;
        }

        if (node.Kind == NodeKind.Type)
        {
            return node;
        }

        if (node.Kind == NodeKind.Method && !string.IsNullOrWhiteSpace(node.ContainingTypeId))
        {
            var containingType = graph.FindNode(node.ContainingTypeId);
            return containingType is { Kind: NodeKind.Type } ? containingType : null;
        }

        return null;
    }

    private static bool MatchesForbiddenOutsideSelf(
        string fromValue,
        string toValue,
        IReadOnlyList<string>? fromPatterns,
        IReadOnlyList<string> toPatterns)
    {
        var toMatchesSource = fromPatterns is null || fromPatterns.Count == 0 || GlobMatcher.MatchesAny(toValue, fromPatterns);
        foreach (var pattern in toPatterns)
        {
            if (!GlobMatcher.IsMatch(toValue, pattern))
            {
                continue;
            }

            // Internal edge only when source also matches this forbidden target AND target also resides in 'from'
            if (GlobMatcher.IsMatch(fromValue, pattern) && toMatchesSource)
            {
                continue;
            }

            return true;
        }
        return false;
    }
}

public sealed class AllowOnlyDependenciesRule(
    string id,
    string name,
    string description,
    RuleSeverity severity,
    string fromPattern,
    IReadOnlyList<string> allowedTargets,
    IReadOnlyList<string>? fromProjectPatterns = null,
    IReadOnlyList<string>? excludeFromPatterns = null) : IArchitectureRule
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public RuleSeverity Severity { get; } = severity;

    internal int CountMatchedSourceSymbols(CodeGraph graph)
    {
        var count = 0;
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (!GlobMatcher.IsMatch(node.FullName, fromPattern)) continue;
            if (fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(node.ProjectName, fromProjectPatterns)) continue;
            if (excludeFromPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludeFromPatterns)) continue;
            count++;
        }
        return count;
    }

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics)
    {
        var seenPairs = new HashSet<(string From, string To)>();

        foreach (var edge in graph.Edges)
        {
            if (edge.Kind == DependencyKind.ProjectReference)
            {
                continue;
            }

            var from = graph.FindNode(edge.FromId);
            var to = graph.FindNode(edge.ToId);
            if (!IsRelevantTypeEdge(from, to))
            {
                continue;
            }

            if (!MatchesSourceNode(from!))
            {
                continue;
            }

            // Allow self-layer / same-project dependencies matching a scoped 'from' selector,
            // but never treat a universal wildcard (`from: "*"`) as a same-layer exemption.
            if (IsSameSourceLayerOrAllowedTarget(from!, to!))
            {
                continue;
            }

            if (!seenPairs.Add((from!.Id, to!.Id)))
            {
                continue;
            }

            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Disallowed dependency: '{from.FullName}' may only depend on [{string.Join(", ", allowedTargets)}], but depends on '{to.FullName}' ({edge.Kind}).",
                NodeId: from.Id,
                TargetNodeId: to.Id,
                Location: edge.Location ?? from.Location);
        }
    }

    private static bool IsRelevantTypeEdge(CodeNode? from, CodeNode? to) =>
        from is not null && to is not null && from.Kind == NodeKind.Type && to.Kind == NodeKind.Type;

    private bool MatchesSourceNode(CodeNode node)
    {
        if (!GlobMatcher.IsMatch(node.FullName, fromPattern))
        {
            return false;
        }

        if (fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(node.ProjectName, fromProjectPatterns))
        {
            return false;
        }

        if (excludeFromPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludeFromPatterns))
        {
            return false;
        }
        return true;
    }

    private bool IsSameSourceLayerOrAllowedTarget(CodeNode from, CodeNode to)
    {
        var fromIsWildcardAll = IsUniversalWildcard(fromPattern);
        var hasScopedProjectFilter = fromProjectPatterns is { Count: > 0 } && !fromProjectPatterns.Any(IsUniversalWildcard);
        var isSameSourceLayer = hasScopedProjectFilter
            ? GlobMatcher.MatchesAny(to.ProjectName, fromProjectPatterns!) &&
              (fromIsWildcardAll || GlobMatcher.IsMatch(to.FullName, fromPattern))
            : !fromIsWildcardAll && GlobMatcher.IsMatch(to.FullName, fromPattern);
        return isSameSourceLayer || GlobMatcher.MatchesAny(to.FullName, allowedTargets);
    }

    private static bool IsUniversalWildcard(string pattern)
    {
        var trimmed = pattern.Trim();
        return trimmed.Length > 0 && trimmed.All(c => c == '*');
    }
}

public sealed class NoCyclesRule(
    string id,
    string name,
    string description,
    RuleSeverity severity,
    NodeKind scope,
    string? targetPattern = null,
    bool excludeMigrations = true,
    bool crossProjectOnly = false,
    bool excludeParentChild = true) : IArchitectureRule
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public RuleSeverity Severity { get; } = severity;
    public NodeKind Scope { get; } = scope;
    public string? TargetPattern => targetPattern;
    public bool ExcludeMigrations => excludeMigrations;
    public bool CrossProjectOnly => crossProjectOnly;
    public bool ExcludeParentChild => excludeParentChild;

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics) =>
        EvaluateWithSuppressed(graph, metrics, suppressedCounts: null);

    public IEnumerable<RuleViolation> EvaluateWithSuppressed(
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> metrics,
        Dictionary<string, int>? suppressedCounts,
        HashSet<(string Reason, string CycleKey)>? seenSuppressed = null)
    {
        var namespaceAdjacency = (excludeParentChild || excludeMigrations) && Scope == NodeKind.Namespace
            ? graph.BuildAdjacency(NodeKind.Namespace)
            : null;

        foreach (var cycle in CycleDetector.FindCycles(graph, Scope))
        {
            var suppressionReason = GetEarlySuppressionReason(cycle, graph, namespaceAdjacency);
            if (suppressionReason is not null)
            {
                RecordSuppressed(suppressedCounts, seenSuppressed, suppressionReason, cycle);
                continue;
            }

            var participatingProjects = CollectCycleParticipatingProjects(graph, Scope, cycle);
            if (crossProjectOnly && Scope != NodeKind.Project && participatingProjects.Count <= 1)
            {
                RecordSuppressed(suppressedCounts, seenSuppressed, "intra_project", cycle);
                continue;
            }

            yield return CreateCycleViolation(cycle, participatingProjects);
        }
    }

    private static void RecordSuppressed(
        Dictionary<string, int>? suppressedCounts,
        HashSet<(string Reason, string CycleKey)>? seenSuppressed,
        string reason,
        CycleInfo cycle)
    {
        if (suppressedCounts is null)
        {
            return;
        }
        var cycleKey = CycleDetector.GetCycleKey(cycle);
        if (seenSuppressed is not null && !seenSuppressed.Add((reason, cycleKey)))
        {
            return;
        }
        suppressedCounts[reason] = suppressedCounts.GetValueOrDefault(reason, 0) + 1;
    }

    private string? GetEarlySuppressionReason(
        CycleInfo cycle,
        CodeGraph graph,
        Dictionary<string, HashSet<string>>? namespaceAdjacency)
    {
        if (excludeMigrations && Scope == NodeKind.Namespace &&
            CycleDetector.IsMigrationNamespaceCycle(cycle.Nodes, namespaceAdjacency))
        {
            return "migrations";
        }

        if (excludeParentChild && Scope == NodeKind.Namespace &&
            CycleDetector.IsParentChildNamespaceCycle(cycle.Nodes, namespaceAdjacency))
        {
            return "parent_child";
        }

        if (excludeParentChild && Scope == NodeKind.Type &&
            CycleDetector.IsNestedTypeCycle(graph, cycle.Nodes))
        {
            return "nested_type";
        }

        if (!string.IsNullOrWhiteSpace(targetPattern) &&
            !cycle.Nodes.Any(n => GlobMatcher.IsMatch(n, targetPattern)))
        {
            return "out_of_scope";
        }

        return null;
    }

    private RuleViolation CreateCycleViolation(CycleInfo cycle, HashSet<string> participatingProjects)
    {
        var pathDisplay = FormatCyclePath(cycle);
        var pathDistinctCount = CountDistinctPathNodes(cycle);
        var allNodesSummary = BuildAllNodesSummary(cycle, pathDistinctCount);
        var edgeSummary = BuildEdgeSummary(cycle);
        var firstLoc = cycle.SampleEdges?.FirstOrDefault(e => e.Location is not null)?.Location;
        var details = BuildCycleDetails(cycle, participatingProjects, pathDisplay, pathDistinctCount);

        return new RuleViolation(
            RuleId: Id,
            RuleName: Name,
            Severity: Severity,
            Message: $"{Scope} cycle detected ({cycle.Nodes.Count} nodes, {cycle.InternalEdgeCount} edges): {pathDisplay}{allNodesSummary}{edgeSummary}",
            NodeId: cycle.CyclePath?.FirstOrDefault() ?? cycle.Nodes.FirstOrDefault(),
            Location: firstLoc,
            Details: details);
    }

    private static string FormatCyclePath(CycleInfo cycle) =>
        cycle.CyclePath is { Count: >= 2 }
            ? string.Join(" -> ", cycle.CyclePath)
            : string.Join(" -> ", cycle.Nodes);

    private static int CountDistinctPathNodes(CycleInfo cycle) =>
        cycle.CyclePath is { Count: >= 2 }
            ? cycle.CyclePath.Distinct(StringComparer.Ordinal).Count()
            : cycle.Nodes.Count;

    private static string BuildAllNodesSummary(CycleInfo cycle, int pathDistinctCount) =>
        cycle.Nodes.Count > pathDistinctCount
            ? $" | All nodes: {string.Join(", ", cycle.Nodes.Take(8))}{(cycle.Nodes.Count > 8 ? $", +{cycle.Nodes.Count - 8} more" : string.Empty)}"
            : string.Empty;

    private static string BuildEdgeSummary(CycleInfo cycle) =>
        cycle.SampleEdges is { Count: > 0 }
            ? " | Edges: " + string.Join("; ", cycle.SampleEdges.Take(4).Select(e =>
                e.Location is not null
                    ? $"{e.FromType} -> {e.ToType} ({e.Location.ToShortString()})"
                    : $"{e.FromType} -> {e.ToType}"))
            : string.Empty;

    private static Dictionary<string, string> BuildCycleDetails(
        CycleInfo cycle,
        HashSet<string> participatingProjects,
        string pathDisplay,
        int pathDistinctCount)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["nodeCount"] = cycle.Nodes.Count.ToString(CultureInfo.InvariantCulture),
            ["internalEdges"] = cycle.InternalEdgeCount.ToString(CultureInfo.InvariantCulture),
            ["cycleKey"] = CycleDetector.GetCycleKey(cycle)
        };
        if (participatingProjects.Count > 0)
        {
            details["projects"] = string.Join(";", participatingProjects.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        }
        if (cycle.CyclePath is { Count: >= 2 })
        {
            details["cyclePath"] = pathDisplay;
        }
        if (cycle.Nodes.Count > pathDistinctCount)
        {
            details["allNodes"] = string.Join(", ", cycle.Nodes);
        }
        if (cycle.SampleEdges is { Count: > 0 })
        {
            var encodedEdges = cycle.SampleEdges
                .Where(e => e.Location is not null && !string.IsNullOrWhiteSpace(e.Location.FilePath))
                .Take(8)
                .Select(e => $"{e.FromType}->{e.ToType}@{e.Location!.FilePath}|{e.Location.Line}|{e.Location.Column}")
                .ToList();
            if (encodedEdges.Count > 0)
            {
                details["sampleEdges"] = string.Join("\n", encodedEdges);
            }
        }
        return details;
    }

    private static HashSet<string> CollectCycleParticipatingProjects(CodeGraph graph, NodeKind scope, CycleInfo cycle)
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scope == NodeKind.Project)
        {
            projects.UnionWith(cycle.Nodes);
            return projects;
        }

        if (scope == NodeKind.Namespace)
        {
            CollectNamespaceCycleProjects(graph, cycle, projects);
        }
        else
        {
            CollectNodeIdCycleProjects(graph, cycle, projects);
        }

        if (projects.Count == 0 && cycle.SampleEdges is { Count: > 0 })
        {
            CollectSampleEdgeProjects(graph, cycle, projects);
        }
        return projects;
    }

    private static void CollectNamespaceCycleProjects(CodeGraph graph, CycleInfo cycle, HashSet<string> projects)
    {
        var memberSet = cycle.Nodes.ToHashSet(StringComparer.Ordinal);
        foreach (var edge in graph.Edges)
        {
            if (!TryGetNamespaceCycleEdgeProjects(graph, edge, memberSet, out var fromProject, out var toProject))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(fromProject)) projects.Add(fromProject);
            if (!string.IsNullOrWhiteSpace(toProject)) projects.Add(toProject);
        }
    }

    private static bool TryGetNamespaceCycleEdgeProjects(
        CodeGraph graph,
        DependencyEdge edge,
        HashSet<string> memberSet,
        out string fromProject,
        out string toProject)
    {
        fromProject = string.Empty;
        toProject = string.Empty;
        if (edge.Kind == DependencyKind.ProjectReference) return false;
        var from = graph.FindNode(edge.FromId);
        var to = graph.FindNode(edge.ToId);
        if (from is not { Kind: NodeKind.Type } || to is not { Kind: NodeKind.Type }) return false;
        if (string.IsNullOrWhiteSpace(from.Namespace) || string.IsNullOrWhiteSpace(to.Namespace)) return false;
        if (string.Equals(from.Namespace, to.Namespace, StringComparison.Ordinal)) return false;
        if (!memberSet.Contains(from.Namespace) || !memberSet.Contains(to.Namespace)) return false;

        fromProject = from.ProjectName;
        toProject = to.ProjectName;
        return true;
    }

    private static void CollectNodeIdCycleProjects(CodeGraph graph, CycleInfo cycle, HashSet<string> projects)
    {
        foreach (var nodeId in cycle.Nodes)
        {
            if (graph.FindNode(nodeId)?.ProjectName is { Length: > 0 } projectName)
            {
                projects.Add(projectName);
            }
        }
    }

    private static void CollectSampleEdgeProjects(CodeGraph graph, CycleInfo cycle, HashSet<string> projects)
    {
        foreach (var sampleEdge in cycle.SampleEdges!)
        {
            if (graph.FindNode(sampleEdge.FromType)?.ProjectName is { Length: > 0 } fromProject) projects.Add(fromProject);
            if (graph.FindNode(sampleEdge.ToType)?.ProjectName is { Length: > 0 } toProject) projects.Add(toProject);
        }
    }
}

public sealed record MetricAcknowledgement(
    string Symbol,
    string Reason,
    double? MaxValue = null,
    int? MaxLines = null,
    int? MaxComplexity = null,
    int? MaxCoupling = null);

public sealed record AcknowledgedRuleViolation(RuleViolation Violation, string Symbol, string Reason);

public sealed class MaxMetricRule : IArchitectureRule
{
    private static readonly HashSet<string> MethodOnlyTypeMetrics = new(StringComparer.Ordinal)
    {
        "lcom4", "cohesion", "constructor_params", "ctor_params", "ctor"
    };

    private static readonly HashSet<string> CognitiveMetricAliases = new(StringComparer.Ordinal)
    {
        "cognitive_complexity", "max_method_cognitive_complexity", "total_cognitive_complexity"
    };

    private static readonly HashSet<string> IlApproximateMetricAliases = new(StringComparer.Ordinal)
    {
        "cyclomatic_complexity", "max_method_cyclomatic_complexity", "total_cyclomatic_complexity"
    };

    private static readonly Dictionary<string, Func<NodeMetrics, double?>> BuiltInMetricSelectors = new(StringComparer.Ordinal)
    {
        ["cyclomatic_complexity"] = m => m.MaxMethodComplexity,
        ["max_method_cyclomatic_complexity"] = m => m.MaxMethodComplexity,
        ["total_cyclomatic_complexity"] = m => m.CyclomaticComplexity,
        ["cognitive_complexity"] = m => m.MaxMethodCognitiveComplexity,
        ["max_method_cognitive_complexity"] = m => m.MaxMethodCognitiveComplexity,
        ["total_cognitive_complexity"] = m => m.CognitiveComplexity,
        ["lcom4"] = m => m.Lcom4,
        ["cohesion"] = m => m.Lcom4,
        ["efferent_coupling"] = m => m.EfferentCoupling,
        ["ce"] = m => m.EfferentCoupling,
        ["afferent_coupling"] = m => m.AfferentCoupling,
        ["ca"] = m => m.AfferentCoupling,
        ["instability"] = m => m.Instability,
        ["line_count"] = m => m.LineCount,
        ["loc"] = m => m.LineCount,
        ["constructor_params"] = m => m.ConstructorParameterCount,
        ["ctor_params"] = m => m.ConstructorParameterCount,
        ["ctor"] = m => m.ConstructorParameterCount
    };

    private readonly string _metricName;
    private readonly double _threshold;
    private readonly IReadOnlyList<string>? _targetPatterns;
    private readonly IReadOnlyList<string>? _excludePatterns;
    private readonly NodeKind _scope;
    private readonly bool _excludeEfAndGenerated;

    public MaxMetricRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        string metricName,
        double threshold,
        string? targetPattern = null,
        NodeKind scope = NodeKind.Type,
        bool excludeEfAndGenerated = true,
        IReadOnlyList<string>? excludePatterns = null)
        : this(id, name, description, severity, metricName, threshold,
            string.IsNullOrWhiteSpace(targetPattern) ? null : [targetPattern], scope, excludeEfAndGenerated, excludePatterns)
    {
    }

    public MaxMetricRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        string metricName,
        double threshold,
        IReadOnlyList<string>? targetPatterns,
        NodeKind scope = NodeKind.Type,
        bool excludeEfAndGenerated = true,
        IReadOnlyList<string>? excludePatterns = null)
    {
        Id = id;
        Name = name;
        Description = description;
        Severity = severity;
        _metricName = metricName;
        _threshold = threshold;
        _targetPatterns = targetPatterns;
        _scope = scope;
        _excludeEfAndGenerated = excludeEfAndGenerated;
        _excludePatterns = excludePatterns;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public RuleSeverity Severity { get; }
    public NodeKind Scope => _scope;
    public IReadOnlyList<MetricAcknowledgement> Acknowledgements { get; init; } = [];

    internal bool HasUnmatchedTargetSelector(CodeGraph graph)
    {
        if (_targetPatterns is not { Count: > 0 }) return false;
        var nodes = _scope switch
        {
            NodeKind.Method => graph.GetNodes(NodeKind.Method),
            NodeKind.Namespace => graph.GetNodes(NodeKind.Namespace),
            _ => graph.GetNodes(NodeKind.Type)
        };
        return !nodes.Any(n => GlobMatcher.MatchesAny(n.FullName, _targetPatterns));
    }

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics) =>
        Evaluate(graph, metrics, null, null);

    internal IEnumerable<RuleViolation> Evaluate(
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> metrics,
        List<AcknowledgedRuleViolation>? acknowledged,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        MetricsEngine? metricsEngine = null)
    {
        var normalizedMetric = _metricName.ToLowerInvariant();
        var isApproximateIl = graph.LoadStatus?.Approximate == true;

        if (TryCreatePreconditionViolation(normalizedMetric, isApproximateIl, graph.MethodsIncluded) is { } preconditionViolation)
        {
            yield return preconditionViolation;
            yield break;
        }

        var effectiveMetricsEngine = metricsEngine ?? new MetricsEngine();
        var sourceList = ResolveSourceMetrics(graph, metrics, effectiveMetricsEngine, extraMetricCalculators);
        if (!BuiltInMetricSelectors.ContainsKey(normalizedMetric) &&
            !IsKnownMetric(sourceList, effectiveMetricsEngine, extraMetricCalculators))
        {
            yield return CreateUnknownMetricViolation();
            yield break;
        }

        var canonicalDisplayName = ResolveCanonicalDisplayName(normalizedMetric);
        var isIlApproximateMetric = isApproximateIl && IlApproximateMetricAliases.Contains(normalizedMetric);

        foreach (var m in sourceList)
        {
            if (!MatchesMetricSelectors(graph, m, normalizedMetric))
            {
                continue;
            }

            var value = ResolveMetricValue(m, normalizedMetric);
            if (!IsViolationValue(value))
            {
                continue;
            }

            var violation = CreateMetricViolation(m, value!.Value, canonicalDisplayName, isIlApproximateMetric);
            var acknowledgement = FindAcknowledgement(m, value.Value);
            if (acknowledgement is null)
            {
                yield return violation;
            }
            else
            {
                acknowledged?.Add(new AcknowledgedRuleViolation(violation, m.Name, acknowledgement.Reason));
            }
        }
    }

    private RuleViolation? TryCreatePreconditionViolation(
        string normalizedMetric,
        bool isApproximateIl,
        bool methodsIncluded)
    {
        if (_scope == NodeKind.Method && !methodsIncluded)
        {
            return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: RuleSeverity.Error,
                Message: $"Rule '{Id}' targets scope='method' for metric '{_metricName}', but the loaded graph does not include method nodes. Re-run with --include-methods (or includeMethods: true) or refresh the baseline with method nodes.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
        }

        if (_scope == NodeKind.Method && MethodOnlyTypeMetrics.Contains(normalizedMetric))
        {
            return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: RuleSeverity.Error,
                Message: $"Metric '{_metricName}' in rule '{Id}' is only defined at type scope (not scope='method'). Change scope to 'type'.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
        }

        // IL backend cannot compute cognitive complexity (always 0); surface an explicit config-error violation rather than silently passing.
        if (isApproximateIl && CognitiveMetricAliases.Contains(normalizedMetric))
        {
            return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Cannot evaluate metric '{_metricName}' with IL backend: cognitive complexity requires Roslyn source extraction. Use --backend roslyn.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
        }

        return null;
    }

    private List<NodeMetrics> ResolveSourceMetrics(
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> metrics,
        MetricsEngine effectiveMetricsEngine,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators)
    {
        IEnumerable<NodeMetrics> sourceMetrics = metrics.Values;
        if (_scope == NodeKind.Method && graph.MethodsIncluded)
        {
            sourceMetrics = effectiveMetricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators).Values;
        }
        else if (_scope == NodeKind.Namespace)
        {
            sourceMetrics = effectiveMetricsEngine.CalculateNamespaceMetrics(graph, extraMetricCalculators).Values;
        }
        return sourceMetrics.ToList();
    }

    private bool IsKnownMetric(
        List<NodeMetrics> sourceList,
        MetricsEngine effectiveMetricsEngine,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators)
    {
        var registeredCustomNames = effectiveMetricsEngine.GetRegisteredCustomMetricNames(extraMetricCalculators);
        return registeredCustomNames.Contains(_metricName) ||
               sourceList.Any(m => m.CustomMetrics is not null && m.CustomMetrics.ContainsKey(_metricName));
    }

    private RuleViolation CreateUnknownMetricViolation() =>
        new(
            RuleId: Id,
            RuleName: Name,
            Severity: RuleSeverity.Error,
            Message: $"Unknown metric '{_metricName}' in rule '{Id}' (not a built-in metric and not provided by any loaded plugin). Supported built-in metrics: max_method_cyclomatic_complexity, total_cyclomatic_complexity, max_method_cognitive_complexity, total_cognitive_complexity, lcom4, efferent_coupling, afferent_coupling, instability, line_count, constructor_params.",
            Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });

    private string ResolveCanonicalDisplayName(string normalizedMetric) =>
        (_scope, normalizedMetric) switch
        {
            (NodeKind.Type, "cyclomatic_complexity") => "max_method_cyclomatic_complexity",
            (NodeKind.Type, "cognitive_complexity") => "max_method_cognitive_complexity",
            _ => _metricName
        };

    private bool MatchesMetricSelectors(CodeGraph graph, NodeMetrics m, string normalizedMetric)
    {
        if (_targetPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(m.Name, _targetPatterns))
        {
            return false;
        }

        if (_excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(m.Name, _excludePatterns))
        {
            return false;
        }

        if (_excludeEfAndGenerated && ShouldExcludeEfOrGeneratedNode(graph, m, normalizedMetric))
        {
            return false;
        }
        return true;
    }

    private double? ResolveMetricValue(NodeMetrics m, string normalizedMetric)
    {
        if (BuiltInMetricSelectors.TryGetValue(normalizedMetric, out var selector))
        {
            return selector(m);
        }
        return m.CustomMetrics is not null && m.CustomMetrics.TryGetValue(_metricName, out var customValue)
            ? customValue
            : null;
    }

    private bool IsViolationValue(double? value) =>
        value is not null && !double.IsNaN(value.Value) && value.Value > _threshold;

    private RuleViolation CreateMetricViolation(
        NodeMetrics m,
        double value,
        string canonicalDisplayName,
        bool isIlApproximateMetric)
    {
        Dictionary<string, string>? details = null;
        if (isIlApproximateMetric)
        {
            details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["approximate"] = "true",
                ["backend"] = "il"
            };
        }

        var valueText = value.ToString("0.##", CultureInfo.InvariantCulture);
        var thresholdText = _threshold.ToString("0.##", CultureInfo.InvariantCulture);
        return new RuleViolation(
            RuleId: Id,
            RuleName: Name,
            Severity: Severity,
            Message: $"Metric '{canonicalDisplayName}' on '{m.Name}' is {valueText}, exceeding threshold {thresholdText}.",
            NodeId: m.NodeId,
            Location: m.Location,
            Details: details);
    }

    private MetricAcknowledgement? FindAcknowledgement(NodeMetrics m, double value) =>
        Acknowledgements.FirstOrDefault(a =>
            GlobMatcher.IsMatch(m.Name, a.Symbol) && (a.MaxValue is null || value <= a.MaxValue));

    internal static bool ShouldExcludeEfOrGeneratedNode(CodeGraph graph, NodeMetrics m, string normalizedMetric)
    {
        var rawNode = graph.FindNode(m.NodeId);
        var node = ResolveOwningNode(graph, rawNode);
        var normPath = ResolveNormalizedFilePath(m, rawNode, node);

        if (IsMigrationOrGenerated(node, normPath, m.Name)) return true;
        if (IsJsonSerializerContextNode(node)) return true;
        if ((normalizedMetric is "lcom4" or "cohesion") && IsLcom4ExcludedNode(node, m.Name)) return true;
        if ((normalizedMetric is "constructor_params" or "ctor_params" or "ctor") && IsRecordOrDataTypeNode(node)) return true;
        return false;
    }

    private static CodeNode? ResolveOwningNode(CodeGraph graph, CodeNode? rawNode) =>
        rawNode is { Kind: NodeKind.Method, ContainingTypeId: { Length: > 0 } ownerId }
            ? graph.FindNode(ownerId) ?? rawNode
            : rawNode;

    private static string ResolveNormalizedFilePath(NodeMetrics m, CodeNode? rawNode, CodeNode? node)
    {
        var filePath = m.Location?.FilePath ?? rawNode?.Location?.FilePath ?? node?.Location?.FilePath ?? string.Empty;
        return filePath.Replace('\\', '/');
    }

    private static bool IsMigrationOrGenerated(CodeNode? node, string normPath, string name) =>
        (node is not null && EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsMigration)) ||
        normPath.Contains("/Migrations/", StringComparison.OrdinalIgnoreCase) ||
        normPath.StartsWith("Migrations/", StringComparison.OrdinalIgnoreCase) ||
        normPath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".Migrations.", StringComparison.OrdinalIgnoreCase);

    private static bool IsJsonSerializerContextNode(CodeNode? node) =>
        node is not null &&
        (EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsJsonSerializerContext) ||
         EntryPointDetectors.HasAnyBaseTypeContaining(node, ["JsonSerializerContext"]));

    private static bool IsLcom4ExcludedNode(CodeNode? node, string name) =>
        (node is not null &&
         (EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsDbContext) ||
          EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsXamlClass) ||
          EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsRazorComponent) ||
          EntryPointDetectors.HasAnyBaseTypeContaining(node, ["Microsoft.EntityFrameworkCore.DbContext", "IdentityDbContext", "Microsoft.AspNetCore.Components.ComponentBase"]))) ||
        name.EndsWith("DbContext", StringComparison.Ordinal) ||
        name.EndsWith("Options", StringComparison.Ordinal);

    private static bool IsRecordOrDataTypeNode(CodeNode? node) =>
        node is not null && (node.TypeKind == TypeKind.Record || EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsDataType));
}

public sealed class GodClassRule(
    string id,
    string name,
    string description,
    RuleSeverity severity,
    int maxLines = 500,
    int maxComplexity = 50,
    int maxCoupling = 20,
    int minConditions = 3,
    IReadOnlyList<string>? targetPatterns = null,
    IReadOnlyList<string>? excludePatterns = null,
    bool excludeEfAndGenerated = true) : IArchitectureRule
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public RuleSeverity Severity { get; } = severity;
    public IReadOnlyList<MetricAcknowledgement> Acknowledgements { get; init; } = [];

    internal bool HasUnmatchedTargetSelector(CodeGraph graph) =>
        targetPatterns is { Count: > 0 } &&
        !graph.GetNodes(NodeKind.Type).Any(n => GlobMatcher.MatchesAny(n.FullName, targetPatterns));

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics) =>
        Evaluate(graph, metrics, null);

    internal IEnumerable<RuleViolation> Evaluate(
        CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics, List<AcknowledgedRuleViolation>? acknowledged)
    {
        var required = Math.Clamp(minConditions, 1, 3);
        foreach (var m in metrics.Values)
        {
            if (!IsCandidateType(graph, m))
            {
                continue;
            }

            var count = CountBreaches(m, out var hitLines, out var hitCc, out var hitCe);
            if (count < required)
            {
                continue;
            }

            var violation = CreateViolation(m, hitLines, hitCc, hitCe);
            var acknowledgement = FindAcknowledgement(m);
            if (acknowledgement is null)
            {
                yield return violation;
            }
            else
            {
                acknowledged?.Add(new AcknowledgedRuleViolation(violation, m.Name, acknowledgement.Reason));
            }
        }
    }

    private bool IsCandidateType(CodeGraph graph, NodeMetrics m)
    {
        if (m.Kind != NodeKind.Type) return false;
        if (targetPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(m.Name, targetPatterns)) return false;
        if (excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(m.Name, excludePatterns)) return false;
        if (excludeEfAndGenerated && MaxMetricRule.ShouldExcludeEfOrGeneratedNode(graph, m, "god_class")) return false;
        return true;
    }

    private int CountBreaches(NodeMetrics m, out bool hitLines, out bool hitCc, out bool hitCe)
    {
        hitLines = m.LineCount > maxLines;
        hitCc = m.CyclomaticComplexity > maxComplexity;
        hitCe = m.EfferentCoupling > maxCoupling;
        return (hitLines ? 1 : 0) + (hitCc ? 1 : 0) + (hitCe ? 1 : 0);
    }

    private RuleViolation CreateViolation(NodeMetrics m, bool hitLines, bool hitCc, bool hitCe)
    {
        var locPart = hitLines ? $"LOC={m.LineCount} (>{maxLines})" : $"LOC={m.LineCount}";
        var ccPart = hitCc ? $"total CC={m.CyclomaticComplexity} (>{maxComplexity})" : $"total CC={m.CyclomaticComplexity}";
        var cePart = hitCe ? $"Ce={m.EfferentCoupling} (>{maxCoupling})" : $"Ce={m.EfferentCoupling}";
        return new RuleViolation(
            RuleId: Id,
            RuleName: Name,
            Severity: Severity,
            Message: $"God class candidate '{m.Name}': {locPart}, {ccPart}, {cePart}.",
            NodeId: m.NodeId,
            Location: m.Location);
    }

    private MetricAcknowledgement? FindAcknowledgement(NodeMetrics m) =>
        Acknowledgements.FirstOrDefault(a =>
            GlobMatcher.IsMatch(m.Name, a.Symbol) &&
            (a.MaxLines is null || m.LineCount <= a.MaxLines) &&
            (a.MaxComplexity is null || m.CyclomaticComplexity <= a.MaxComplexity) &&
            (a.MaxCoupling is null || m.EfferentCoupling <= a.MaxCoupling));
}

public sealed class NamingConventionRule : IArchitectureRule
{
    private readonly IReadOnlyList<string> _targetPatterns;
    private readonly string _requiredNamePattern;
    private readonly TypeKind? _typeKind;
    private readonly IReadOnlyList<string>? _excludePatterns;

    public NamingConventionRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        string targetPattern,
        string requiredNamePattern,
        TypeKind? typeKind = null,
        IReadOnlyList<string>? excludePatterns = null)
        : this(id, name, description, severity, [targetPattern], requiredNamePattern, typeKind, excludePatterns)
    {
    }

    public NamingConventionRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        IReadOnlyList<string> targetPatterns,
        string requiredNamePattern,
        TypeKind? typeKind = null,
        IReadOnlyList<string>? excludePatterns = null)
    {
        Id = id;
        Name = name;
        Description = description;
        Severity = severity;
        _targetPatterns = targetPatterns;
        _requiredNamePattern = requiredNamePattern;
        _typeKind = typeKind;
        _excludePatterns = excludePatterns;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public RuleSeverity Severity { get; }

    internal bool HasUnmatchedTargetSelector(CodeGraph graph) =>
        _targetPatterns.Count > 0 &&
        !graph.GetNodes(NodeKind.Type).Any(n =>
            (!_typeKind.HasValue || n.TypeKind == _typeKind.Value) &&
            GlobMatcher.MatchesAny(n.FullName, _targetPatterns));

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics)
    {
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (_typeKind.HasValue && node.TypeKind != _typeKind.Value)
            {
                continue;
            }

            if (_targetPatterns.Count > 0 && !GlobMatcher.MatchesAny(node.FullName, _targetPatterns))
            {
                continue;
            }

            if (_excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, _excludePatterns))
            {
                continue;
            }

            if (!GlobMatcher.IsMatch(node.Name, _requiredNamePattern))
            {
                yield return new RuleViolation(
                    RuleId: Id,
                    RuleName: Name,
                    Severity: Severity,
                    Message: $"Type '{node.FullName}' violates naming pattern '{_requiredNamePattern}'.",
                    NodeId: node.Id,
                    Location: node.Location);
            }
        }
    }
}

public sealed class NoCaptiveDependenciesRule(
    string id,
    string name,
    string description,
    RuleSeverity severity) : IArchitectureRule
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public RuleSeverity Severity { get; } = severity;

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics)
    {
        if (string.Equals(graph.LoadStatus?.Backend, "il", StringComparison.OrdinalIgnoreCase) &&
            graph.DiRegistrations.Count == 0)
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: "Cannot evaluate 'no_captive_dependencies' with IL backend: IL metadata does not extract IServiceCollection registrations. Use --backend roslyn.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
            yield break;
        }

        var report = DiGraphAnalyzer.Analyze(graph);
        foreach (var issue in report.CaptiveDependencies)
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Captive dependency: {issue.DependencyPath}",
                NodeId: issue.ConsumerTypeId,
                TargetNodeId: issue.ResolvedImplementationTypeId,
                Location: issue.Location,
                Details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["dependencyTypeId"] = issue.DependencyTypeId,
                    ["dependencyPath"] = issue.DependencyPath
                });
        }
    }
}

public sealed class NoDeadCodeRule(
    string id,
    string name,
    string description,
    RuleSeverity severity,
    NodeKind scope = NodeKind.Type,
    bool treatPublicApiAsEntryPoint = true,
    string? targetPattern = null,
    string? profile = null,
    IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null,
    IReadOnlyList<string>? excludePatterns = null,
    bool? treatPublicApiOverride = null) : IArchitectureRule
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Description { get; } = description;
    public RuleSeverity Severity { get; } = severity;
    public NodeKind Scope { get; } = scope;
    public bool TreatPublicApiAsEntryPoint { get; } = treatPublicApiAsEntryPoint;
    public string? TargetPattern { get; } = targetPattern;
    public string? Profile { get; } = profile;
    public IReadOnlyList<DeadCodeAcknowledgement>? Acknowledgements { get; } = acknowledged;
    public IReadOnlyList<string>? ExcludePatterns { get; } = excludePatterns;
    public bool? TreatPublicApiOverride { get; } = treatPublicApiOverride;

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics) =>
        Evaluate(graph, metrics, extraDetectors: null);

    public IEnumerable<RuleViolation> Evaluate(
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> metrics,
        IEnumerable<IEntryPointDetector>? extraDetectors,
        List<DeadCodeAcknowledgement>? acknowledgedCollector = null)
    {
        var analyzer = new DeadCodeAnalyzer(extraDetectors);
        var report = analyzer.Analyze(graph, Scope, TreatPublicApiAsEntryPoint, TargetPattern, int.MaxValue, profile: Profile, acknowledged: Acknowledgements, treatPublicApiOverride: TreatPublicApiOverride, excludePatterns: ExcludePatterns);
        if (acknowledgedCollector is not null && report.Acknowledged is { Count: > 0 })
        {
            acknowledgedCollector.AddRange(report.Acknowledged);
        }
        foreach (var candidate in report.Candidates)
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Potentially dead {candidate.Kind.ToString().ToLowerInvariant()} '{candidate.FullName}': {candidate.Reason}",
                NodeId: candidate.NodeId,
                Location: candidate.Location);
        }
    }
}

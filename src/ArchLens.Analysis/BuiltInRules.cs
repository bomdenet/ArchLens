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

    internal int CountMatchedSourceSymbols(CodeGraph graph)
    {
        var count = 0;
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (_fromPatterns.Count > 0 && !GlobMatcher.MatchesAny(node.FullName, _fromPatterns)) continue;
            if (_fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(node.ProjectName, _fromProjectPatterns)) continue;
            if (_excludeFromPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, _excludeFromPatterns)) continue;
            if (_excludeFromProjectPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.ProjectName, _excludeFromProjectPatterns)) continue;
            count++;
        }
        return count;
    }

    internal int CountMatchedTargetSymbols(CodeGraph graph)
    {
        var hasTargetNamespaces = _forbiddenTargets.Count > 0;
        var hasTargetProjects = _toProjectPatterns is { Count: > 0 };
        if (!hasTargetNamespaces && !hasTargetProjects)
        {
            return 0;
        }

        var count = 0;
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (hasTargetNamespaces && !GlobMatcher.MatchesAny(node.FullName, _forbiddenTargets)) continue;
            if (hasTargetProjects && !GlobMatcher.MatchesAny(node.ProjectName, _toProjectPatterns!)) continue;
            if (_excludeToPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, _excludeToPatterns)) continue;
            count++;
        }

        if (hasTargetNamespaces)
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
            count += externalTargets.Count;
        }

        return count;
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

        foreach (var edge in graph.Edges)
        {
            if (edge.Kind == DependencyKind.ProjectReference)
            {
                if (!hasTargetNamespaces && hasTargetProjects &&
                    (_fromPatterns.Count == 0 || _fromPatterns.All(p => p.Trim() is "*" or "**")) &&
                    (_excludeFromPatterns is null || _excludeFromPatterns.Count == 0))
                {
                    var fromProj = graph.FindNode(edge.FromId);
                    var toProj = graph.FindNode(edge.ToId);
                    if (fromProj is { Kind: NodeKind.Project } && toProj is { Kind: NodeKind.Project })
                    {
                        if (_fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(fromProj.ProjectName, _fromProjectPatterns)) continue;
                        if (_excludeFromProjectPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(fromProj.ProjectName, _excludeFromProjectPatterns)) continue;
                        if (!MatchesForbiddenOutsideSelf(fromProj.ProjectName, toProj.ProjectName, _fromProjectPatterns, _toProjectPatterns!)) continue;
                        if (!seenPairs.Add((fromProj.Id, toProj.Id))) continue;

                        yield return new RuleViolation(
                            RuleId: Id,
                            RuleName: Name,
                            Severity: Severity,
                            Message: $"Forbidden project dependency: '{fromProj.ProjectName}' references '{toProj.ProjectName}' (ProjectReference).",
                            NodeId: fromProj.Id,
                            TargetNodeId: toProj.Id,
                            Location: edge.Location ?? fromProj.Location);
                    }
                }
                continue;
            }

            var from = graph.FindNode(edge.FromId);
            var to = graph.FindNode(edge.ToId);
            if (from is null || to is null || from.Kind != NodeKind.Type || to.Kind != NodeKind.Type)
            {
                continue;
            }

            if (_fromPatterns.Count > 0 && !GlobMatcher.MatchesAny(from.FullName, _fromPatterns))
            {
                continue;
            }

            if (_fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(from.ProjectName, _fromProjectPatterns))
            {
                continue;
            }

            if (_excludeFromPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(from.FullName, _excludeFromPatterns))
            {
                continue;
            }

            if (_excludeFromProjectPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(from.ProjectName, _excludeFromProjectPatterns))
            {
                continue;
            }

            if (_excludeToPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(to.FullName, _excludeToPatterns))
            {
                continue;
            }

            // Exclude internal edges where BOTH source and target stay inside the overlapping source/target zone.
            // When both namespace and project target selectors are set, require both to match the target and only exempt
            // an internal edge when the namespace check itself stays inside the overlapping zone.
            if (hasTargetNamespaces && !MatchesForbiddenOutsideSelf(from.FullName, to.FullName, _fromPatterns, _forbiddenTargets))
            {
                continue;
            }

            if (hasTargetProjects)
            {
                if (hasTargetNamespaces)
                {
                    if (!GlobMatcher.MatchesAny(to.ProjectName, _toProjectPatterns!))
                    {
                        continue;
                    }
                }
                else if (!MatchesForbiddenOutsideSelf(from.ProjectName, to.ProjectName, _fromProjectPatterns, _toProjectPatterns!))
                {
                    continue;
                }
            }

            if (!seenPairs.Add((from.Id, to.Id)))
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

        if (!hasTargetNamespaces)
        {
            yield break;
        }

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
            if (from is null || to is null || from.Kind != NodeKind.Type || to.Kind != NodeKind.Type)
            {
                continue;
            }

            if (!GlobMatcher.IsMatch(from.FullName, fromPattern))
            {
                continue;
            }

            if (fromProjectPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(from.ProjectName, fromProjectPatterns))
            {
                continue;
            }

            if (excludeFromPatterns is { Count: > 0 } && GlobMatcher.MatchesAny(from.FullName, excludeFromPatterns))
            {
                continue;
            }

            // Allow self-layer / same-project dependencies matching a scoped 'from' selector,
            // but never treat a universal wildcard (`from: "*"`) as a same-layer exemption.
            var fromIsWildcardAll = IsUniversalWildcard(fromPattern);
            var hasScopedProjectFilter = fromProjectPatterns is { Count: > 0 } && !fromProjectPatterns.Any(IsUniversalWildcard);
            var isSameSourceLayer = hasScopedProjectFilter
                ? GlobMatcher.MatchesAny(to.ProjectName, fromProjectPatterns!) &&
                  (fromIsWildcardAll || GlobMatcher.IsMatch(to.FullName, fromPattern))
                : !fromIsWildcardAll && GlobMatcher.IsMatch(to.FullName, fromPattern);
            if (isSameSourceLayer || GlobMatcher.MatchesAny(to.FullName, allowedTargets))
            {
                continue;
            }

            if (!seenPairs.Add((from.Id, to.Id)))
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
        void RecordSuppressed(string reason, CycleInfo cycle)
        {
            if (suppressedCounts is null) return;
            var cycleKey = CycleDetector.GetCycleKey(cycle);
            if (seenSuppressed is not null && !seenSuppressed.Add((reason, cycleKey)))
            {
                return;
            }
            suppressedCounts[reason] = suppressedCounts.GetValueOrDefault(reason, 0) + 1;
        }

        var namespaceAdjacency = (excludeParentChild || excludeMigrations) && Scope == NodeKind.Namespace
            ? graph.BuildAdjacency(NodeKind.Namespace)
            : null;

        foreach (var cycle in CycleDetector.FindCycles(graph, Scope))
        {
            if (excludeMigrations && Scope == NodeKind.Namespace &&
                CycleDetector.IsMigrationNamespaceCycle(cycle.Nodes, namespaceAdjacency))
            {
                RecordSuppressed("migrations", cycle);
                continue;
            }

            if (excludeParentChild && Scope == NodeKind.Namespace &&
                CycleDetector.IsParentChildNamespaceCycle(cycle.Nodes, namespaceAdjacency))
            {
                RecordSuppressed("parent_child", cycle);
                continue;
            }

            if (excludeParentChild && Scope == NodeKind.Type &&
                CycleDetector.IsNestedTypeCycle(graph, cycle.Nodes))
            {
                RecordSuppressed("nested_type", cycle);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(targetPattern) &&
                !cycle.Nodes.Any(n => GlobMatcher.IsMatch(n, targetPattern)))
            {
                RecordSuppressed("out_of_scope", cycle);
                continue;
            }

            var participatingProjects = CollectCycleParticipatingProjects(graph, Scope, cycle);

            if (crossProjectOnly && Scope != NodeKind.Project && participatingProjects.Count <= 1)
            {
                RecordSuppressed("intra_project", cycle);
                continue;
            }

            var pathDisplay = cycle.CyclePath is { Count: >= 2 }
                ? string.Join(" -> ", cycle.CyclePath)
                : string.Join(" -> ", cycle.Nodes);

            var pathDistinctCount = cycle.CyclePath is { Count: >= 2 }
                ? cycle.CyclePath.Distinct(StringComparer.Ordinal).Count()
                : cycle.Nodes.Count;
            var allNodesSummary = cycle.Nodes.Count > pathDistinctCount
                ? $" | All nodes: {string.Join(", ", cycle.Nodes.Take(8))}{(cycle.Nodes.Count > 8 ? $", +{cycle.Nodes.Count - 8} more" : string.Empty)}"
                : string.Empty;

            var edgeSummary = cycle.SampleEdges is { Count: > 0 }
                ? " | Edges: " + string.Join("; ", cycle.SampleEdges.Take(4).Select(e =>
                    e.Location is not null
                        ? $"{e.FromType} -> {e.ToType} ({e.Location.ToShortString()})"
                        : $"{e.FromType} -> {e.ToType}"))
                : string.Empty;

            var firstLoc = cycle.SampleEdges?.FirstOrDefault(e => e.Location is not null)?.Location;
            var cycleKey = CycleDetector.GetCycleKey(cycle);
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["nodeCount"] = cycle.Nodes.Count.ToString(CultureInfo.InvariantCulture),
                ["internalEdges"] = cycle.InternalEdgeCount.ToString(CultureInfo.InvariantCulture),
                ["cycleKey"] = cycleKey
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

            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"{Scope} cycle detected ({cycle.Nodes.Count} nodes, {cycle.InternalEdgeCount} edges): {pathDisplay}{allNodesSummary}{edgeSummary}",
                NodeId: cycle.CyclePath?.FirstOrDefault() ?? cycle.Nodes.FirstOrDefault(),
                Location: firstLoc,
                Details: details);
        }
    }

    private static HashSet<string> CollectCycleParticipatingProjects(CodeGraph graph, NodeKind scope, CycleInfo cycle)
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scope == NodeKind.Project)
        {
            projects.UnionWith(cycle.Nodes);
            return projects;
        }

        var memberSet = cycle.Nodes.ToHashSet(StringComparer.Ordinal);
        if (scope == NodeKind.Namespace)
        {
            foreach (var edge in graph.Edges)
            {
                if (edge.Kind == DependencyKind.ProjectReference) continue;
                var from = graph.FindNode(edge.FromId);
                var to = graph.FindNode(edge.ToId);
                if (from is not { Kind: NodeKind.Type } || to is not { Kind: NodeKind.Type }) continue;
                if (string.IsNullOrWhiteSpace(from.Namespace) || string.IsNullOrWhiteSpace(to.Namespace)) continue;
                if (string.Equals(from.Namespace, to.Namespace, StringComparison.Ordinal)) continue;
                if (!memberSet.Contains(from.Namespace) || !memberSet.Contains(to.Namespace)) continue;

                if (!string.IsNullOrWhiteSpace(from.ProjectName)) projects.Add(from.ProjectName);
                if (!string.IsNullOrWhiteSpace(to.ProjectName)) projects.Add(to.ProjectName);
            }
        }
        else
        {
            foreach (var nodeId in cycle.Nodes)
            {
                if (graph.FindNode(nodeId)?.ProjectName is { Length: > 0 } p)
                {
                    projects.Add(p);
                }
            }
        }

        if (projects.Count == 0 && cycle.SampleEdges is { Count: > 0 })
        {
            foreach (var se in cycle.SampleEdges)
            {
                if (graph.FindNode(se.FromType)?.ProjectName is { Length: > 0 } fp) projects.Add(fp);
                if (graph.FindNode(se.ToType)?.ProjectName is { Length: > 0 } tp) projects.Add(tp);
            }
        }

        return projects;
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

        if (_scope == NodeKind.Method && !graph.MethodsIncluded)
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: RuleSeverity.Error,
                Message: $"Rule '{Id}' targets scope='method' for metric '{_metricName}', but the loaded graph does not include method nodes. Re-run with --include-methods (or includeMethods: true) or refresh the baseline with method nodes.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
            yield break;
        }

        if (_scope == NodeKind.Method && normalizedMetric is "lcom4" or "cohesion" or "constructor_params" or "ctor_params" or "ctor")
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: RuleSeverity.Error,
                Message: $"Metric '{_metricName}' in rule '{Id}' is only defined at type scope (not scope='method'). Change scope to 'type'.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
            yield break;
        }

        // IL backend cannot compute cognitive complexity (always 0); surface an explicit config-error violation rather than silently passing.
        if (isApproximateIl && normalizedMetric is "cognitive_complexity" or "max_method_cognitive_complexity" or "total_cognitive_complexity")
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Cannot evaluate metric '{_metricName}' with IL backend: cognitive complexity requires Roslyn source extraction. Use --backend roslyn.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
            yield break;
        }

        var effectiveMetricsEngine = metricsEngine ?? new MetricsEngine();
        IEnumerable<NodeMetrics> sourceMetrics = metrics.Values;
        if (_scope == NodeKind.Method && graph.MethodsIncluded)
        {
            sourceMetrics = effectiveMetricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators).Values;
        }
        else if (_scope == NodeKind.Namespace)
        {
            sourceMetrics = effectiveMetricsEngine.CalculateNamespaceMetrics(graph, extraMetricCalculators).Values;
        }

        var sourceList = sourceMetrics.ToList();
        var isBuiltInMetric = normalizedMetric is
            "cyclomatic_complexity" or "max_method_cyclomatic_complexity" or "total_cyclomatic_complexity" or
            "cognitive_complexity" or "max_method_cognitive_complexity" or "total_cognitive_complexity" or
            "lcom4" or "cohesion" or "efferent_coupling" or "ce" or "afferent_coupling" or "ca" or
            "instability" or "line_count" or "loc" or "constructor_params" or "ctor_params" or "ctor";

        var registeredCustomNames = effectiveMetricsEngine.GetRegisteredCustomMetricNames(extraMetricCalculators);
        if (!isBuiltInMetric &&
            !registeredCustomNames.Contains(_metricName) &&
            !sourceList.Any(m => m.CustomMetrics is not null && m.CustomMetrics.ContainsKey(_metricName)))
        {
            yield return new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: RuleSeverity.Error,
                Message: $"Unknown metric '{_metricName}' in rule '{Id}' (not a built-in metric and not provided by any loaded plugin). Supported built-in metrics: max_method_cyclomatic_complexity, total_cyclomatic_complexity, max_method_cognitive_complexity, total_cognitive_complexity, lcom4, efferent_coupling, afferent_coupling, instability, line_count, constructor_params.",
                Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" });
            yield break;
        }

        var canonicalDisplayName = (_scope, normalizedMetric) switch
        {
            (NodeKind.Type, "cyclomatic_complexity") => "max_method_cyclomatic_complexity",
            (NodeKind.Type, "cognitive_complexity") => "max_method_cognitive_complexity",
            _ => _metricName
        };

        var isIlApproximateMetric = isApproximateIl &&
            normalizedMetric is "cyclomatic_complexity" or "max_method_cyclomatic_complexity" or "total_cyclomatic_complexity";

        foreach (var m in sourceList)
        {
            if (_targetPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(m.Name, _targetPatterns))
            {
                continue;
            }

            if (_excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(m.Name, _excludePatterns))
            {
                continue;
            }

            if (_excludeEfAndGenerated && ShouldExcludeEfOrGeneratedNode(graph, m, normalizedMetric))
            {
                continue;
            }

            double? value = normalizedMetric switch
            {
                "cyclomatic_complexity" or "max_method_cyclomatic_complexity" => m.MaxMethodComplexity,
                "total_cyclomatic_complexity" => m.CyclomaticComplexity,
                "cognitive_complexity" or "max_method_cognitive_complexity" => m.MaxMethodCognitiveComplexity,
                "total_cognitive_complexity" => m.CognitiveComplexity,
                "lcom4" or "cohesion" => m.Lcom4,
                "efferent_coupling" or "ce" => m.EfferentCoupling,
                "afferent_coupling" or "ca" => m.AfferentCoupling,
                "instability" => m.Instability,
                "line_count" or "loc" => m.LineCount,
                "constructor_params" or "ctor_params" or "ctor" => m.ConstructorParameterCount,
                _ => m.CustomMetrics is not null && m.CustomMetrics.TryGetValue(_metricName, out var customVal)
                    ? customVal
                    : null
            };

            if (value is null || double.IsNaN(value.Value) || value.Value <= _threshold)
            {
                continue;
            }

            Dictionary<string, string>? details = null;
            if (isIlApproximateMetric)
            {
                details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["approximate"] = "true",
                    ["backend"] = "il"
                };
            }

            var valueText = value.Value.ToString("0.##", CultureInfo.InvariantCulture);
            var thresholdText = _threshold.ToString("0.##", CultureInfo.InvariantCulture);
            var violation = new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"Metric '{canonicalDisplayName}' on '{m.Name}' is {valueText}, exceeding threshold {thresholdText}.",
                NodeId: m.NodeId,
                Location: m.Location,
                Details: details);
            var acknowledgement = Acknowledgements.FirstOrDefault(a =>
                GlobMatcher.IsMatch(m.Name, a.Symbol) && (a.MaxValue is null || value.Value <= a.MaxValue));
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

    internal static bool ShouldExcludeEfOrGeneratedNode(CodeGraph graph, NodeMetrics m, string normalizedMetric)
    {
        var rawNode = graph.FindNode(m.NodeId);
        var node = rawNode is { Kind: NodeKind.Method, ContainingTypeId: { Length: > 0 } ownerId }
            ? graph.FindNode(ownerId) ?? rawNode
            : rawNode;
        var filePath = m.Location?.FilePath ?? rawNode?.Location?.FilePath ?? node?.Location?.FilePath ?? string.Empty;
        var normPath = filePath.Replace('\\', '/');

        if ((node is not null && EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsMigration)) ||
            normPath.Contains("/Migrations/", StringComparison.OrdinalIgnoreCase) ||
            normPath.StartsWith("Migrations/", StringComparison.OrdinalIgnoreCase) ||
            normPath.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase) ||
            m.Name.Contains(".Migrations.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if ((node is not null && EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsJsonSerializerContext)) ||
            (node is not null && EntryPointDetectors.HasAnyBaseTypeContaining(node, ["JsonSerializerContext"])))
        {
            return true;
        }

        if (normalizedMetric is "lcom4" or "cohesion" &&
            ((node is not null && EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsDbContext)) ||
             (node is not null && EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsXamlClass)) ||
             (node is not null && EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsRazorComponent)) ||
             (node is not null && EntryPointDetectors.HasAnyBaseTypeContaining(node, ["Microsoft.EntityFrameworkCore.DbContext", "IdentityDbContext", "Microsoft.AspNetCore.Components.ComponentBase"])) ||
             m.Name.EndsWith("DbContext", StringComparison.Ordinal) ||
             m.Name.EndsWith("Options", StringComparison.Ordinal)))
        {
            return true;
        }

        if (normalizedMetric is "constructor_params" or "ctor_params" or "ctor" &&
            node is not null &&
            (node.TypeKind == TypeKind.Record || EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsDataType)))
        {
            return true;
        }

        return false;
    }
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
            if (m.Kind != NodeKind.Type) continue;
            if (targetPatterns is { Count: > 0 } && !GlobMatcher.MatchesAny(m.Name, targetPatterns)) continue;
            if (excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(m.Name, excludePatterns)) continue;
            if (excludeEfAndGenerated && MaxMetricRule.ShouldExcludeEfOrGeneratedNode(graph, m, "god_class")) continue;

            var hitLines = m.LineCount > maxLines;
            var hitCc = m.CyclomaticComplexity > maxComplexity;
            var hitCe = m.EfferentCoupling > maxCoupling;
            var count = (hitLines ? 1 : 0) + (hitCc ? 1 : 0) + (hitCe ? 1 : 0);

            if (count < required) continue;

            var locPart = hitLines ? $"LOC={m.LineCount} (>{maxLines})" : $"LOC={m.LineCount}";
            var ccPart = hitCc ? $"total CC={m.CyclomaticComplexity} (>{maxComplexity})" : $"total CC={m.CyclomaticComplexity}";
            var cePart = hitCe ? $"Ce={m.EfferentCoupling} (>{maxCoupling})" : $"Ce={m.EfferentCoupling}";

            var violation = new RuleViolation(
                RuleId: Id,
                RuleName: Name,
                Severity: Severity,
                Message: $"God class candidate '{m.Name}': {locPart}, {ccPart}, {cePart}.",
                NodeId: m.NodeId,
                Location: m.Location);
            var acknowledgement = Acknowledgements.FirstOrDefault(a =>
                GlobMatcher.IsMatch(m.Name, a.Symbol) &&
                (a.MaxLines is null || m.LineCount <= a.MaxLines) &&
                (a.MaxComplexity is null || m.CyclomaticComplexity <= a.MaxComplexity) &&
                (a.MaxCoupling is null || m.EfferentCoupling <= a.MaxCoupling));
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

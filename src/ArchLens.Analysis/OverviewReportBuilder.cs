using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class OverviewReportBuilder
{
    public static SolutionOverviewReport GetOverview(ArchitectureSnapshot snapshot, int topNamespacesLimit = 25)
    {
        var graph = snapshot.Graph;
        var types = graph.GetNodes(NodeKind.Type).ToList();
        var methods = graph.GetNodes(NodeKind.Method).ToList();
        var namespaces = graph.GetNodes(NodeKind.Namespace).ToList();
        var projectCycles = CycleDetector.FindCycles(graph, NodeKind.Project);
        var namespaceCycles = CycleDetector.FindCycles(graph, NodeKind.Namespace);
        var namespaceAdjacency = namespaceCycles.Count > 0 ? graph.BuildAdjacency(NodeKind.Namespace) : null;
        var suppressedNamespaceCycles = new Dictionary<string, int>(StringComparer.Ordinal);
        var actionableNamespaceCycleCount = 0;
        foreach (var cycle in namespaceCycles)
        {
            var reason = CycleDetector.GetDefaultNamespaceSuppressionReason(cycle, namespaceAdjacency);
            if (reason is not null)
            {
                suppressedNamespaceCycles[reason] = suppressedNamespaceCycles.GetValueOrDefault(reason, 0) + 1;
            }
            else
            {
                actionableNamespaceCycleCount++;
            }
        }

        var allNamespaces = types
            .Where(t => !string.IsNullOrWhiteSpace(t.Namespace))
            .GroupBy(t => t.Namespace!, StringComparer.Ordinal)
            .Select(g => new NamespaceSummary(g.Key, g.Count(), g.Sum(t => t.LineCount)))
            .OrderByDescending(n => n.TypeCount)
            .ToList();

        var clampedNsLimit = Math.Max(1, topNamespacesLimit);
        var topNamespaces = allNamespaces.Take(clampedNsLimit).ToList();
        var topNamespacesTruncated = allNamespaces.Count > topNamespaces.Count;

        return new SolutionOverviewReport(
            SnapshotId: snapshot.SnapshotId,
            TargetPath: snapshot.TargetPath,
            CapturedAt: snapshot.CapturedAt,
            ProjectCount: graph.Projects.Count,
            NamespaceCount: namespaces.Count,
            TypeCount: types.Count,
            DependencyEdgeCount: graph.Edges.Count,
            ProjectCycleCount: projectCycles.Count,
            NamespaceCycleCount: actionableNamespaceCycleCount,
            Projects: graph.Projects,
            TopNamespaces: topNamespaces,
            Diagnostics: graph.Diagnostics,
            MethodCount: graph.MethodsIncluded ? methods.Count : null,
            MethodsIncluded: graph.MethodsIncluded,
            TopNamespacesTruncated: topNamespacesTruncated,
            LoadStatus: graph.LoadStatus,
            NamespaceCycleCountRaw: suppressedNamespaceCycles.Count > 0 ? namespaceCycles.Count : null,
            SuppressedNamespaceCycles: suppressedNamespaceCycles.Count > 0 ? suppressedNamespaceCycles : null);
    }

    public static DependencyGraphReport GetDependencyGraph(
        CodeGraph graph,
        NodeKind scope = NodeKind.Namespace,
        string? filterPattern = null,
        int maxNodes = 60,
        int? maxEdges = null,
        bool includeCycles = true,
        int maxCycles = 20,
        bool includeSuppressedCycles = false)
    {
        var adj = graph.BuildAdjacency(scope);
        var rawCycles = CycleDetector.FindCycles(graph, scope);

        var filteredNodes = RankFilteredNodes(adj, filterPattern);
        var filteredSet = filteredNodes.ToHashSet(StringComparer.Ordinal);
        var scopedCycles = FilterCyclesByNodes(rawCycles, filterPattern, filteredSet);
        var allCycles = ResolveCycles(
            graph, scope, scopedCycles, adj, includeSuppressedCycles, out var suppressedCycles);

        var clampedNodes = Math.Max(1, maxNodes);
        var nodesTruncated = filteredNodes.Count > clampedNodes;
        var selectedSet = filteredNodes.Take(clampedNodes).ToHashSet(StringComparer.Ordinal);

        var totalEdgesInScope = CountEdgesInScope(filteredSet, adj);
        var allSelectedEdges = BuildSelectedEdges(selectedSet, adj);
        var (returnedEdges, edgesTruncated) = TruncateEdges(allSelectedEdges, totalEdgesInScope, maxEdges);

        var returnedCycles = includeCycles
            ? allCycles.Take(Math.Max(0, maxCycles)).ToList()
            : [];
        var cyclesTruncated = includeCycles && allCycles.Count > returnedCycles.Count;
        var isFiltered = !string.IsNullOrWhiteSpace(filterPattern);
        var hasCrossBoundaryCycle = isFiltered && returnedCycles.Any(c => c.Nodes.Any(n => !selectedSet.Contains(n)));
        var graphNote = hasCrossBoundaryCycle
            ? "Cycles include all cycles touching filtered nodes (some cycle members lie outside the filtered node list)."
            : null;

        return new DependencyGraphReport(
            Scope: scope,
            TotalNodesInScope: filteredNodes.Count,
            ReturnedNodeCount: selectedSet.Count,
            Truncated: nodesTruncated || edgesTruncated || cyclesTruncated,
            Cycles: returnedCycles,
            Nodes: selectedSet.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Edges: returnedEdges,
            TotalEdgeCount: totalEdgesInScope,
            ReturnedEdgeCount: returnedEdges.Count,
            EdgesTruncated: edgesTruncated,
            TotalCycleCount: allCycles.Count,
            SuppressedCycles: suppressedCycles,
            TotalNodesBeforeFilter: isFiltered && filteredNodes.Count != adj.Count ? adj.Count : null,
            Note: graphNote);
    }

    private static List<string> RankFilteredNodes(
        Dictionary<string, HashSet<string>> adjacency,
        string? filterPattern) =>
        adjacency.Keys
            .Where(k => GlobMatcher.IsMatch(k, filterPattern))
            .OrderByDescending(k => adjacency[k].Count)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();

    private static IReadOnlyList<CycleInfo> FilterCyclesByNodes(
        IReadOnlyList<CycleInfo> rawCycles,
        string? filterPattern,
        HashSet<string> filteredSet) =>
        string.IsNullOrWhiteSpace(filterPattern)
            ? rawCycles
            : rawCycles.Where(c => c.Nodes.Any(filteredSet.Contains)).ToList();

    private static IReadOnlyList<CycleInfo> ResolveCycles(
        CodeGraph graph,
        NodeKind scope,
        IReadOnlyList<CycleInfo> scopedCycles,
        Dictionary<string, HashSet<string>> adjacency,
        bool includeSuppressedCycles,
        out Dictionary<string, int>? suppressedCycles)
    {
        suppressedCycles = null;
        if (includeSuppressedCycles || scope is not (NodeKind.Namespace or NodeKind.Type))
        {
            return scopedCycles;
        }

        var actionable = new List<CycleInfo>(scopedCycles.Count);
        var suppressed = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var cycle in scopedCycles)
        {
            var reason = CycleDetector.GetDefaultSuppressionReason(graph, cycle, adjacency);
            if (reason is not null)
            {
                suppressed[reason] = suppressed.GetValueOrDefault(reason, 0) + 1;
            }
            else
            {
                actionable.Add(cycle);
            }
        }
        if (suppressed.Count > 0) suppressedCycles = suppressed;
        return actionable;
    }

    private static int CountEdgesInScope(
        HashSet<string> filteredSet,
        Dictionary<string, HashSet<string>> adjacency)
    {
        var total = 0;
        foreach (var from in filteredSet)
        {
            foreach (var to in adjacency[from])
            {
                if (filteredSet.Contains(to))
                {
                    total++;
                }
            }
        }
        return total;
    }

    private static List<DependencyGraphEdgeDto> BuildSelectedEdges(
        HashSet<string> selectedSet,
        Dictionary<string, HashSet<string>> adjacency)
    {
        var edges = new List<DependencyGraphEdgeDto>();
        foreach (var from in selectedSet.OrderBy(x => x, StringComparer.Ordinal))
        {
            foreach (var to in adjacency[from].OrderBy(x => x, StringComparer.Ordinal))
            {
                if (selectedSet.Contains(to))
                {
                    edges.Add(new DependencyGraphEdgeDto(from, to));
                }
            }
        }
        return edges;
    }

    private static (List<DependencyGraphEdgeDto> ReturnedEdges, bool EdgesTruncated) TruncateEdges(
        List<DependencyGraphEdgeDto> allSelectedEdges,
        int totalEdgesInScope,
        int? maxEdges)
    {
        var maxAllowed = maxEdges.HasValue ? Math.Max(0, maxEdges.Value) : 0;
        var exceedsLimit = maxEdges.HasValue && allSelectedEdges.Count > maxAllowed;
        var edgesTruncated = exceedsLimit || allSelectedEdges.Count < totalEdgesInScope;
        var returnedEdges = exceedsLimit
            ? allSelectedEdges.Take(maxAllowed).ToList()
            : allSelectedEdges;
        return (returnedEdges, edgesTruncated);
    }

    public static SymbolInspectionReport? InspectSymbol(
        MetricsEngine metricsEngine,
        CodeGraph graph,
        string symbolQuery,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null)
    {
        var target = SymbolResolver.ResolveNode(graph, symbolQuery);
        if (target is null)
        {
            return null;
        }

        var metrics = target.Kind == NodeKind.Method
            ? metricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators).GetValueOrDefault(target.Id)
            : metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators).GetValueOrDefault(target.Id);

        var outgoing = graph.GetOutgoing(target.Id)
            .Where(e => e.Kind != DependencyKind.ProjectReference && graph.FindNode(e.ToId)?.Kind == target.Kind)
            .GroupBy(e => e.ToId, StringComparer.Ordinal)
            .Select(g => new SymbolDependencyDto(
                g.Key,
                g.Select(e => e.Kind.ToString()).Distinct().OrderBy(x => x).ToList(),
                g.Sum(e => e.Weight),
                g.FirstOrDefault(e => e.Location is not null)?.Location))
            .OrderBy(d => d.TargetId, StringComparer.Ordinal)
            .ToList();

        var incoming = graph.GetIncoming(target.Id)
            .Where(e => e.Kind != DependencyKind.ProjectReference && graph.FindNode(e.FromId)?.Kind == target.Kind)
            .GroupBy(e => e.FromId, StringComparer.Ordinal)
            .Select(g => new SymbolDependencyDto(
                g.Key,
                g.Select(e => e.Kind.ToString()).Distinct().OrderBy(x => x).ToList(),
                g.Sum(e => e.Weight),
                g.FirstOrDefault(e => e.Location is not null)?.Location))
            .OrderBy(d => d.TargetId, StringComparer.Ordinal)
            .ToList();

        return new SymbolInspectionReport(target, metrics, outgoing, incoming);
    }
}

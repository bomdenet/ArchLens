using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Finds strongly connected components (dependency cycles) using Tarjan's algorithm in O(V + E).
/// </summary>
public static class CycleDetector
{
    internal static string GetCycleKey(CycleInfo cycle) =>
        $"{cycle.Scope}:{string.Join("|", cycle.Nodes.Order(StringComparer.Ordinal))}";

    public static IReadOnlyList<CycleInfo> FindCycles(
        CodeGraph graph,
        NodeKind scope,
        bool includeParentChild = false)
    {
        var adjacency = BuildCycleAdjacency(graph, scope);
        var index = 0;
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowLink = new Dictionary<string, int>(StringComparer.Ordinal);
        var cycles = new List<CycleInfo>();

        void StrongConnect(string startNode)
        {
            var dfsStack = new Stack<(string Node, IEnumerator<string>? Neighbors)>();
            indices[startNode] = index;
            lowLink[startNode] = index;
            index++;
            stack.Push(startNode);
            onStack.Add(startNode);
            dfsStack.Push((startNode, adjacency.TryGetValue(startNode, out var startNb) ? startNb.GetEnumerator() : null));

            while (dfsStack.Count > 0)
            {
                var (v, neighbors) = dfsStack.Peek();
                if (neighbors is not null && neighbors.MoveNext())
                {
                    var w = neighbors.Current;
                    if (!indices.ContainsKey(w))
                    {
                        indices[w] = index;
                        lowLink[w] = index;
                        index++;
                        stack.Push(w);
                        onStack.Add(w);
                        dfsStack.Push((w, adjacency.TryGetValue(w, out var wNb) ? wNb.GetEnumerator() : null));
                    }
                    else if (onStack.Contains(w))
                    {
                        lowLink[v] = Math.Min(lowLink[v], indices[w]);
                    }
                }
                else
                {
                    neighbors?.Dispose();
                    dfsStack.Pop();

                    if (dfsStack.Count > 0)
                    {
                        var parent = dfsStack.Peek().Node;
                        lowLink[parent] = Math.Min(lowLink[parent], lowLink[v]);
                    }

                    if (lowLink[v] == indices[v])
                    {
                        var component = new List<string>();
                        string w;
                        do
                        {
                            w = stack.Pop();
                            onStack.Remove(w);
                            component.Add(w);
                        } while (!string.Equals(w, v, StringComparison.Ordinal));

                        if (component.Count > 1)
                        {
                            component.Sort(StringComparer.Ordinal);
                            var normalizedComponent = component
                                .Select(NormalizeCycleNamespaceDisplay)
                                .Distinct(StringComparer.Ordinal)
                                .OrderBy(n => n, StringComparer.Ordinal)
                                .ToList();

                            // Skip phantom self-cycles produced when two distinct (global)::* buckets collapse to "(global)".
                            if (normalizedComponent.Count <= 1)
                            {
                                continue;
                            }

                            if (!includeParentChild &&
                                scope == NodeKind.Type &&
                                IsNestedTypeCycle(graph, normalizedComponent, adjacency))
                            {
                                continue;
                            }

                            var memberSet = component.ToHashSet(StringComparer.Ordinal);
                            var internalEdges = component.Sum(n =>
                                adjacency.TryGetValue(n, out var adj)
                                    ? adj.Count(t => memberSet.Contains(t) &&
                                                     !string.Equals(NormalizeCycleNamespaceDisplay(n), NormalizeCycleNamespaceDisplay(t), StringComparison.Ordinal))
                                    : 0);

                            var preferNonParentChild = scope == NodeKind.Namespace && !includeParentChild;
                            var cyclePath = FindShortestDirectedCyclePath(component, memberSet, adjacency, preferNonParentChild);
                            var sampleEdges = FindRepresentativeCycleEdges(graph, scope, cyclePath);

                            List<string>? normalizedPath = null;
                            if (cyclePath is not null)
                            {
                                normalizedPath = [];
                                foreach (var step in cyclePath)
                                {
                                    var disp = NormalizeCycleNamespaceDisplay(step);
                                    if (normalizedPath.Count == 0 || !string.Equals(normalizedPath[^1], disp, StringComparison.Ordinal))
                                    {
                                        normalizedPath.Add(disp);
                                    }
                                }
                            }

                            cycles.Add(new CycleInfo(scope, normalizedComponent, internalEdges, normalizedPath, sampleEdges));
                        }
                    }
                }
            }
        }

        foreach (var node in adjacency.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!indices.ContainsKey(node))
            {
                StrongConnect(node);
            }
        }

        return cycles
            .OrderByDescending(c => c.Nodes.Count)
            .ThenBy(c => c.Nodes[0], StringComparer.Ordinal)
            .ToList();
    }

    public static (IReadOnlyList<CycleInfo> Cycles, IReadOnlyDictionary<string, int> SuppressedCounts) FindCyclesWithSuppression(
        CodeGraph graph,
        NodeKind scope,
        bool includeParentChild = false,
        bool includeMigrations = false)
    {
        // For Type scope, retrieve all SCCs so nested-type cycles can be counted in SuppressedCounts.
        // For Namespace scope, FindCycles already preserves all SCCs while computing the preferred CyclePath.
        var rawCycles = scope == NodeKind.Type
            ? FindCycles(graph, scope, includeParentChild: true)
            : FindCycles(graph, scope, includeParentChild);
        var adjacency = rawCycles.Count > 0 ? graph.BuildAdjacency(scope) : null;
        var kept = new List<CycleInfo>(rawCycles.Count);
        var suppressed = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var cycle in rawCycles)
        {
            var reason = GetDefaultSuppressionReason(graph, cycle, adjacency);
            var shouldSuppress = reason switch
            {
                "migrations" => !includeMigrations,
                "parent_child" or "nested_type" => !includeParentChild,
                _ => false
            };

            if (shouldSuppress && reason is not null)
            {
                suppressed[reason] = suppressed.GetValueOrDefault(reason, 0) + 1;
            }
            else
            {
                kept.Add(cycle);
            }
        }

        return (kept, suppressed);
    }

    private static Dictionary<string, HashSet<string>> BuildCycleAdjacency(CodeGraph graph, NodeKind scope)
    {
        if (scope != NodeKind.Namespace)
        {
            return graph.BuildAdjacency(scope);
        }

        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in graph.GetNodes(NodeKind.Type))
        {
            if (!string.IsNullOrWhiteSpace(type.Namespace))
            {
                adjacency.TryAdd(GetCycleNamespaceBucket(type), new HashSet<string>(StringComparer.Ordinal));
            }
        }

        foreach (var edge in graph.Edges)
        {
            var from = graph.FindNode(edge.FromId);
            var to = graph.FindNode(edge.ToId);
            if (from is null || to is null ||
                string.IsNullOrWhiteSpace(from.Namespace) ||
                string.IsNullOrWhiteSpace(to.Namespace))
            {
                continue;
            }

            var fromBucket = GetCycleNamespaceBucket(from);
            var toBucket = GetCycleNamespaceBucket(to);
            if (string.Equals(fromBucket, toBucket, StringComparison.Ordinal))
            {
                continue;
            }

            adjacency.TryAdd(fromBucket, new HashSet<string>(StringComparer.Ordinal));
            adjacency.TryAdd(toBucket, new HashSet<string>(StringComparer.Ordinal));
            adjacency[fromBucket].Add(toBucket);
        }

        return adjacency;
    }

    private static string GetCycleNamespaceBucket(CodeNode node)
    {
        if (!string.Equals(node.Namespace, "(global)", StringComparison.Ordinal))
        {
            return node.Namespace!;
        }

        if (string.Equals(node.Name, "Program", StringComparison.Ordinal) &&
            EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsEntryPointMain))
        {
            return $"(global)::Program::{node.ProjectName}";
        }

        return string.IsNullOrWhiteSpace(node.ProjectName)
            ? "(global)"
            : $"(global)::{node.ProjectName}";
    }

    private static string NormalizeCycleNamespaceDisplay(string bucket) =>
        bucket.StartsWith("(global)::", StringComparison.Ordinal) ? "(global)" : bucket;

    private static List<string>? FindShortestDirectedCyclePath(
        List<string> sortedComponent,
        HashSet<string> memberSet,
        Dictionary<string, HashSet<string>> adjacency,
        bool preferNonParentChild = false)
    {
        if (preferNonParentChild)
        {
            var nonParentChildPath = FindShortestCycleInSubgraph(
                sortedComponent, memberSet, adjacency, skipAncestorDescendantEdges: true);
            if (nonParentChildPath is not null)
            {
                return nonParentChildPath;
            }
        }

        return FindShortestCycleInSubgraph(
            sortedComponent, memberSet, adjacency, skipAncestorDescendantEdges: false);
    }

    private static List<string>? FindShortestCycleInSubgraph(
        List<string> sortedComponent,
        HashSet<string> memberSet,
        Dictionary<string, HashSet<string>> adjacency,
        bool skipAncestorDescendantEdges)
    {
        List<string>? bestPath = null;
        var bestEdgeCount = int.MaxValue;

        foreach (var start in sortedComponent)
        {
            if (!adjacency.TryGetValue(start, out var startNeighbors) || startNeighbors.Count == 0)
            {
                continue;
            }

            var parent = new Dictionary<string, string>(StringComparer.Ordinal);
            var distance = new Dictionary<string, int>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            var startDisplay = NormalizeCycleNamespaceDisplay(start);

            foreach (var next in startNeighbors.Where(memberSet.Contains).OrderBy(x => x, StringComparer.Ordinal))
            {
                var nextDisplay = NormalizeCycleNamespaceDisplay(next);
                if (string.Equals(startDisplay, nextDisplay, StringComparison.Ordinal))
                {
                    continue;
                }
                if (skipAncestorDescendantEdges && IsAncestorOrDescendant(startDisplay, nextDisplay))
                {
                    continue;
                }

                parent[next] = start;
                distance[next] = 1;
                queue.Enqueue(next);
            }

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                var currentDist = distance[current];
                // Any cycle closing from `current` has length currentDist + 1; prune if it cannot beat bestEdgeCount.
                if (currentDist + 1 >= bestEdgeCount)
                {
                    break;
                }

                if (!adjacency.TryGetValue(current, out var neighbors))
                {
                    continue;
                }

                var currentDisplay = NormalizeCycleNamespaceDisplay(current);
                var foundForStart = false;

                foreach (var next in neighbors.Where(memberSet.Contains).OrderBy(x => x, StringComparer.Ordinal))
                {
                    var nextDisplay = NormalizeCycleNamespaceDisplay(next);
                    if (string.Equals(currentDisplay, nextDisplay, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (skipAncestorDescendantEdges && IsAncestorOrDescendant(currentDisplay, nextDisplay))
                    {
                        continue;
                    }

                    if (string.Equals(next, start, StringComparison.Ordinal))
                    {
                        var path = new List<string> { start };
                        var cursor = current;
                        while (!string.Equals(cursor, start, StringComparison.Ordinal))
                        {
                            path.Add(cursor);
                            cursor = parent[cursor];
                        }
                        path.Add(start);
                        path.Reverse();

                        bestPath = path;
                        bestEdgeCount = currentDist + 1;
                        foundForStart = true;
                        break;
                    }

                    if (!parent.ContainsKey(next) && currentDist + 2 < bestEdgeCount)
                    {
                        parent[next] = current;
                        distance[next] = currentDist + 1;
                        queue.Enqueue(next);
                    }
                }

                if (foundForStart)
                {
                    break;
                }
            }

            if (bestEdgeCount == 2)
            {
                break;
            }
        }

        return bestPath;
    }

    private static List<CycleEdgeSample>? FindRepresentativeCycleEdges(
        CodeGraph graph,
        NodeKind scope,
        List<string>? cyclePath)
    {
        if (cyclePath is null || cyclePath.Count < 2)
        {
            return null;
        }

        var samples = new List<CycleEdgeSample>();
        for (var i = 0; i < cyclePath.Count - 1; i++)
        {
            var fromBucket = cyclePath[i];
            var toBucket = cyclePath[i + 1];

            DependencyEdge? best = null;
            foreach (var edge in graph.Edges)
            {
                var fromNode = graph.FindNode(edge.FromId);
                var toNode = graph.FindNode(edge.ToId);
                if (fromNode is null || toNode is null)
                {
                    continue;
                }

                var matches = scope switch
                {
                    NodeKind.Project =>
                        (edge.Kind == DependencyKind.ProjectReference && fromNode.ProjectName == fromBucket && toNode.ProjectName == toBucket) ||
                        (fromNode.Kind == NodeKind.Type && toNode.Kind == NodeKind.Type && fromNode.ProjectName == fromBucket && toNode.ProjectName == toBucket),
                    NodeKind.Namespace =>
                        fromNode.Kind == NodeKind.Type && toNode.Kind == NodeKind.Type &&
                        !string.IsNullOrWhiteSpace(fromNode.Namespace) && !string.IsNullOrWhiteSpace(toNode.Namespace) &&
                        GetCycleNamespaceBucket(fromNode) == fromBucket && GetCycleNamespaceBucket(toNode) == toBucket,
                    _ =>
                        fromNode.Id == fromBucket && toNode.Id == toBucket
                };

                if (!matches)
                {
                    continue;
                }

                // Prefer a concrete type-level edge with source location over a bare ProjectReference edge
                if (best is null ||
                    (best.Kind == DependencyKind.ProjectReference && edge.Kind != DependencyKind.ProjectReference) ||
                    (best.Location is null && edge.Location is not null))
                {
                    best = edge;
                    if (best.Kind != DependencyKind.ProjectReference && best.Location is not null)
                    {
                        break;
                    }
                }
            }

            if (best is not null)
            {
                samples.Add(new CycleEdgeSample(best.FromId, best.ToId, best.Kind, best.Location ?? graph.FindNode(best.FromId)?.Location));
            }
        }

        return samples.Count > 0 ? samples : null;
    }

    private static bool IsMigrationNamespaceName(string ns) =>
        ns.EndsWith(".Migrations", StringComparison.Ordinal) ||
        ns.Contains(".Migrations.", StringComparison.Ordinal);

    // Only suppress cycles where at least one node is a *.Migrations namespace, every non-migration node
    // in the cycle is a parent/ancestor of a migration namespace in the cycle, AND (when adjacency is provided)
    // every internal edge is ancestor/descendant (never sibling edges like Migrations.First -> Migrations.Second).
    internal static bool IsMigrationNamespaceCycle(
        IReadOnlyList<string> nodes,
        Dictionary<string, HashSet<string>>? namespaceAdjacency = null)
    {
        var migrationNodes = nodes.Where(IsMigrationNamespaceName).ToList();
        if (migrationNodes.Count == 0) return false;

        foreach (var node in nodes)
        {
            if (IsMigrationNamespaceName(node)) continue;
            var prefix = node + ".";
            if (!migrationNodes.Any(m => m.StartsWith(prefix, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        if (namespaceAdjacency is not null)
        {
            var memberSet = nodes.ToHashSet(StringComparer.Ordinal);
            foreach (var from in nodes)
            {
                if (!namespaceAdjacency.TryGetValue(from, out var targets)) continue;
                foreach (var to in targets)
                {
                    if (!memberSet.Contains(to) || string.Equals(from, to, StringComparison.Ordinal)) continue;
                    if (!IsAncestorOrDescendant(from, to))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    // Suppresses namespace SCCs where all nodes share a common ancestor root R in the SCC AND removing
    // ancestor-descendant edges leaves a DAG (allowing one-way acyclic sibling edges while preserving real sibling cycles).
    internal static bool IsParentChildNamespaceCycle(
        IReadOnlyList<string> nodes,
        Dictionary<string, HashSet<string>>? namespaceAdjacency = null)
    {
        if (nodes.Count < 2) return false;
        var root = nodes[0];
        for (var i = 1; i < nodes.Count; i++)
        {
            if (nodes[i].Length < root.Length)
            {
                root = nodes[i];
            }
        }

        var prefix = root + ".";
        for (var i = 0; i < nodes.Count; i++)
        {
            if (string.Equals(nodes[i], root, StringComparison.Ordinal)) continue;
            if (!nodes[i].StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        if (namespaceAdjacency is null)
        {
            return true;
        }

        return IsAcyclicWithoutFilteredEdges(nodes, namespaceAdjacency, IsAncestorOrDescendant);
    }

    // Suppresses type-scope SCCs where all types belong to a single enclosing type in the SCC
    // (via ContainingTypeId or nested-type prefix match within the same project/namespace)
    // and removing enclosing<->nested edges leaves a DAG.
    public static bool IsNestedTypeCycle(
        CodeGraph graph,
        IReadOnlyList<string> nodeIds,
        Dictionary<string, HashSet<string>>? typeAdjacency = null)
    {
        if (nodeIds.Count < 2) return false;

        var typeNodes = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
        foreach (var id in nodeIds)
        {
            var node = graph.FindNode(id);
            if (node is null || node.Kind != NodeKind.Type)
            {
                return false;
            }
            typeNodes[id] = node;
        }

        // Find the outermost enclosing type present inside this SCC.
        string? rootId = null;
        foreach (var id in nodeIds)
        {
            var isEnclosingAll = true;
            foreach (var otherId in nodeIds)
            {
                if (string.Equals(id, otherId, StringComparison.Ordinal)) continue;
                if (!IsNestedInside(graph, typeNodes[otherId], typeNodes[id]))
                {
                    isEnclosingAll = false;
                    break;
                }
            }
            if (isEnclosingAll)
            {
                rootId = id;
                break;
            }
        }

        if (rootId is null)
        {
            return false;
        }

        if (typeAdjacency is null)
        {
            return true;
        }

        return IsAcyclicWithoutFilteredEdges(
            nodeIds,
            typeAdjacency,
            (a, b) => IsNestedInside(graph, typeNodes[a], typeNodes[b]) ||
                      IsNestedInside(graph, typeNodes[b], typeNodes[a]));
    }

    private static bool IsNestedInside(CodeGraph graph, CodeNode inner, CodeNode outer)
    {
        if (string.Equals(inner.Id, outer.Id, StringComparison.Ordinal))
        {
            return false;
        }

        var currentId = inner.ContainingTypeId;
        var guard = 0;
        while (!string.IsNullOrEmpty(currentId) && guard++ < 16)
        {
            if (string.Equals(currentId, outer.Id, StringComparison.Ordinal))
            {
                return true;
            }
            currentId = graph.FindNode(currentId)?.ContainingTypeId;
        }

        if (string.Equals(inner.ProjectName, outer.ProjectName, StringComparison.Ordinal) &&
            string.Equals(inner.Namespace, outer.Namespace, StringComparison.Ordinal))
        {
            if (inner.FullName.StartsWith(outer.FullName + ".", StringComparison.Ordinal) ||
                inner.FullName.StartsWith(outer.FullName + "+", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAcyclicWithoutFilteredEdges(
        IReadOnlyList<string> nodes,
        Dictionary<string, HashSet<string>> adjacency,
        Func<string, string, bool> shouldSkipEdge)
    {
        var memberSet = nodes.ToHashSet(StringComparer.Ordinal);
        var inDegree = new Dictionary<string, int>(memberSet.Count, StringComparer.Ordinal);
        var keptNeighbors = new Dictionary<string, List<string>>(memberSet.Count, StringComparer.Ordinal);

        foreach (var node in memberSet)
        {
            inDegree[node] = 0;
            keptNeighbors[node] = [];
        }

        foreach (var from in memberSet)
        {
            if (!adjacency.TryGetValue(from, out var targets)) continue;
            foreach (var to in targets)
            {
                if (!memberSet.Contains(to) || string.Equals(from, to, StringComparison.Ordinal)) continue;
                if (shouldSkipEdge(from, to)) continue;

                keptNeighbors[from].Add(to);
                inDegree[to]++;
            }
        }

        var queue = new Queue<string>();
        foreach (var (node, deg) in inDegree)
        {
            if (deg == 0) queue.Enqueue(node);
        }

        var visited = 0;
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            visited++;
            foreach (var next in keptNeighbors[current])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        return visited == memberSet.Count;
    }

    private static bool IsAncestorOrDescendant(string a, string b) =>
        a.StartsWith(b + ".", StringComparison.Ordinal) ||
        b.StartsWith(a + ".", StringComparison.Ordinal);

    internal static string? GetDefaultNamespaceSuppressionReason(
        CycleInfo cycle,
        Dictionary<string, HashSet<string>>? namespaceAdjacency = null)
    {
        if (cycle.Scope != NodeKind.Namespace) return null;
        if (IsMigrationNamespaceCycle(cycle.Nodes, namespaceAdjacency)) return "migrations";
        if (IsParentChildNamespaceCycle(cycle.Nodes, namespaceAdjacency)) return "parent_child";
        return null;
    }

    public static string? GetDefaultSuppressionReason(
        CodeGraph graph,
        CycleInfo cycle,
        Dictionary<string, HashSet<string>>? adjacency = null)
    {
        if (cycle.Scope == NodeKind.Namespace)
        {
            return GetDefaultNamespaceSuppressionReason(cycle, adjacency);
        }

        if (cycle.Scope == NodeKind.Type && IsNestedTypeCycle(graph, cycle.Nodes, adjacency))
        {
            return "nested_type";
        }

        return null;
    }
}

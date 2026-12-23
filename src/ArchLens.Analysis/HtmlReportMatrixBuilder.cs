using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportMatrixBuilder
{
    public static (
        NodeKind Scope,
        Dictionary<string, HashSet<string>> Adjacency,
        List<string> MatrixNodes,
        HashSet<(string, string)> CycleEdges,
        int TotalNodes) Prepare(
        ArchitectureSnapshot snapshot,
        NodeKind matrixScope,
        int maxMatrixNodes)
    {
        var dsmScope = matrixScope is NodeKind.Project or NodeKind.Namespace or NodeKind.Type ? matrixScope : NodeKind.Namespace;
        var adj = snapshot.Graph.BuildAdjacency(dsmScope);
        var rawCycles = CycleDetector.FindCycles(snapshot.Graph, dsmScope);
        var cycles = dsmScope == NodeKind.Namespace
            ? rawCycles.Where(c => CycleDetector.GetDefaultNamespaceSuppressionReason(c, adj) is null).ToList()
            : rawCycles;

        var matrixNodes = adj.Keys
            .OrderByDescending(k => adj[k].Count)
            .ThenBy(k => k, StringComparer.Ordinal)
            .Take(Math.Max(1, maxMatrixNodes))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();

        var cycleEdgeSet = CollectCycleEdges(cycles, matrixNodes, adj);
        return (dsmScope, adj, matrixNodes, cycleEdgeSet, adj.Count);
    }

    private static HashSet<(string, string)> CollectCycleEdges(
        IReadOnlyList<CycleInfo> cycles,
        List<string> matrixNodes,
        Dictionary<string, HashSet<string>> adj)
    {
        var cycleEdgeSet = new HashSet<(string, string)>();
        foreach (var c in cycles)
        {
            var members = c.Nodes.ToHashSet(StringComparer.Ordinal);
            foreach (var from in matrixNodes.Where(members.Contains))
            {
                foreach (var to in adj[from].Where(members.Contains))
                {
                    cycleEdgeSet.Add((from, to));
                }
            }
        }
        return cycleEdgeSet;
    }
}

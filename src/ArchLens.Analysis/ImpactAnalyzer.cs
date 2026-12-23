using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Computes the transitive "blast radius" (dependents) of modifying a given type.
/// </summary>
public static class ImpactAnalyzer
{
    private static readonly HashSet<DependencyKind> StrictDependencyKinds =
    [
        DependencyKind.MethodCall,
        DependencyKind.FieldOrProperty,
        DependencyKind.Inherits,
        DependencyKind.Implements,
        DependencyKind.ObjectCreation
    ];

    public static ImpactAnalysisResult Analyze(
        CodeGraph graph,
        CodeNode targetNode,
        int maxDepth = 4,
        int maxItems = 50,
        bool excludeRegistrations = true,
        bool includeTests = false,
        bool strict = false)
    {
        var targetKind = targetNode.Kind;
        var duplicateFullNames = FindDuplicateFullNamesAcrossProjects(graph, targetKind);
        if (targetKind == NodeKind.Type && targetNode.ContainingTypeId is null)
        {
            graph = CollapseNestedTypes(graph);
        }
        var diRegistrationPairs = BuildDiRegistrationPairs(graph);
        var diRegistrarTypes = BuildDiRegistrarTypes(graph);
        var edgesByPair = BuildEdgesByPair(graph, targetKind);
        var maps = BuildReverseAdjacencyMaps(
            graph,
            targetNode,
            targetKind,
            edgesByPair,
            diRegistrationPairs,
            diRegistrarTypes,
            includeTests,
            excludeRegistrations,
            strict);
        var (implementingMethodsByContract, methodsByContractKey) = BuildMethodContractIndex(graph, targetKind);
        var visited = TraverseImpacted(
            graph,
            targetNode,
            targetKind,
            maxDepth,
            includeTests,
            maps.ReverseAdj,
            maps.ContractConsumerReverseAdj,
            maps.BaseClassConsumerReverseAdj,
            maps.MethodCallerReverseAdj,
            methodsByContractKey,
            implementingMethodsByContract,
            maps.ExcludedTestIds);

        visited.Remove(targetNode.Id);
        var allImpacted = BuildImpactedNodes(graph, visited, duplicateFullNames);
        var directCount = allImpacted.Count(n => n.Distance == 1);
        var affectedProjects = allImpacted
            .Select(n => n.ProjectName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        var notes = BuildNotes(maps.ExcludedRegistrationIds, maps.ExcludedTestIds);
        var clamped = Math.Max(1, maxItems);
        var returned = allImpacted.Take(clamped).ToList();
        var isTruncated = allImpacted.Count > returned.Count;
        var topDirectDependents = BuildTopDirectDependents(isTruncated, allImpacted, edgesByPair, maps.ReverseAdj);

        return new ImpactAnalysisResult(
            TargetNodeId: targetNode.Id,
            TargetFullName: FormatDisambiguatedFullName(targetNode, duplicateFullNames),
            DirectDependentsCount: directCount,
            TotalTransitiveDependentsCount: allImpacted.Count,
            AffectedProjects: affectedProjects,
            ImpactedNodes: returned,
            Truncated: isTruncated,
            ReturnedCount: returned.Count,
            ExcludedRegistrationCount: maps.ExcludedRegistrationIds.Count > 0 ? maps.ExcludedRegistrationIds.Count : null,
            ExcludedTestCount: maps.ExcludedTestIds.Count > 0 ? maps.ExcludedTestIds.Count : null,
            Note: notes.Count > 0 ? string.Join(" ", notes) : null,
            TopDirectDependents: topDirectDependents);
    }

    private sealed class ReverseAdjacencyMaps
    {
        public Dictionary<string, List<(string DependentId, string Category)>> ReverseAdj { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<(string DependentId, string Category)>>? ContractConsumerReverseAdj { get; init; }
        public Dictionary<string, List<(string DependentId, string Category)>>? BaseClassConsumerReverseAdj { get; init; }
        public Dictionary<string, List<(string DependentId, string Category)>>? MethodCallerReverseAdj { get; init; }
        public HashSet<string> ExcludedRegistrationIds { get; init; } = new(StringComparer.Ordinal);
        public HashSet<string> ExcludedTestIds { get; init; } = new(StringComparer.Ordinal);
    }

    private static ReverseAdjacencyMaps CreateReverseAdjacencyMaps(NodeKind targetKind) =>
        new()
        {
            ContractConsumerReverseAdj = targetKind == NodeKind.Type
                ? new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal)
                : null,
            BaseClassConsumerReverseAdj = targetKind == NodeKind.Type
                ? new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal)
                : null,
            MethodCallerReverseAdj = targetKind == NodeKind.Method
                ? new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal)
                : null
        };

    private static HashSet<string> BuildDiRegistrarTypes(CodeGraph graph) =>
        graph.DiRegistrations
            .Where(r => !string.IsNullOrWhiteSpace(r.RegisteredByTypeId))
            .Select(r => r.RegisteredByTypeId!)
            .ToHashSet(StringComparer.Ordinal);

    private static Dictionary<(string From, string To), HashSet<DependencyKind>> BuildEdgesByPair(
        CodeGraph graph,
        NodeKind targetKind)
    {
        var edgesByPair = new Dictionary<(string From, string To), HashSet<DependencyKind>>();
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind == DependencyKind.ProjectReference ||
                string.Equals(edge.FromId, edge.ToId, StringComparison.Ordinal))
            {
                continue;
            }

            if (graph.FindNode(edge.FromId)?.Kind != targetKind ||
                graph.FindNode(edge.ToId)?.Kind != targetKind)
            {
                continue;
            }

            var key = (edge.FromId, edge.ToId);
            if (!edgesByPair.TryGetValue(key, out var kinds))
            {
                kinds = [];
                edgesByPair[key] = kinds;
            }
            kinds.Add(edge.Kind);
        }
        return edgesByPair;
    }

    private static ReverseAdjacencyMaps BuildReverseAdjacencyMaps(
        CodeGraph graph,
        CodeNode targetNode,
        NodeKind targetKind,
        Dictionary<(string From, string To), HashSet<DependencyKind>> edgesByPair,
        HashSet<(string RegistrarId, string TargetId)> diRegistrationPairs,
        HashSet<string> diRegistrarTypes,
        bool includeTests,
        bool excludeRegistrations,
        bool strict)
    {
        var maps = CreateReverseAdjacencyMaps(targetKind);
        foreach (var ((fromId, toId), kinds) in edgesByPair)
        {
            if (strict && !kinds.Any(StrictDependencyKinds.Contains))
            {
                continue;
            }

            var fromNode = graph.FindNode(fromId);
            if (fromNode is null)
            {
                continue;
            }

            ProcessEdgeForReverseMaps(
                targetKind,
                targetNode,
                fromId,
                toId,
                fromNode,
                kinds,
                includeTests,
                excludeRegistrations,
                diRegistrationPairs,
                diRegistrarTypes,
                maps);
        }
        return maps;
    }

    private static void ProcessEdgeForReverseMaps(
        NodeKind targetKind,
        CodeNode targetNode,
        string fromId,
        string toId,
        CodeNode fromNode,
        HashSet<DependencyKind> kinds,
        bool includeTests,
        bool excludeRegistrations,
        HashSet<(string RegistrarId, string TargetId)> diRegistrationPairs,
        HashSet<string> diRegistrarTypes,
        ReverseAdjacencyMaps maps)
    {
        var isTestNode = IsTestOrSupportNode(fromNode);
        if (isTestNode && !includeTests)
        {
            if (IsTargetEdge(toId, targetNode))
            {
                maps.ExcludedTestIds.Add(fromId);
            }
            return;
        }

        var isRegistrationEdge = targetKind == NodeKind.Type &&
                                 IsDiRegistrationEdge(fromNode, toId, kinds, diRegistrationPairs, diRegistrarTypes);
        if (isRegistrationEdge && excludeRegistrations)
        {
            if (IsTargetEdge(toId, targetNode))
            {
                maps.ExcludedRegistrationIds.Add(fromId);
            }
            return;
        }

        var category = isTestNode ? "test" : isRegistrationEdge ? "registration" : "consumer";
        AddReverseDependent(maps.ReverseAdj, toId, fromId, category);

        if (maps.ContractConsumerReverseAdj is not null && maps.BaseClassConsumerReverseAdj is not null)
        {
            AddPolymorphicTypeConsumers(kinds, maps, toId, fromId, category);
        }

        if (maps.MethodCallerReverseAdj is not null)
        {
            AddMethodCallerDependent(kinds, maps.MethodCallerReverseAdj, toId, fromId, category);
        }
    }

    private static bool IsTargetEdge(string toId, CodeNode targetNode) =>
        string.Equals(toId, targetNode.Id, StringComparison.Ordinal);

    private static void AddReverseDependent(
        Dictionary<string, List<(string DependentId, string Category)>> map,
        string key,
        string fromId,
        string category)
    {
        if (!map.TryGetValue(key, out var dependents))
        {
            dependents = [];
            map[key] = dependents;
        }
        dependents.Add((fromId, category));
    }

    private static void AddPolymorphicTypeConsumers(
        HashSet<DependencyKind> kinds,
        ReverseAdjacencyMaps maps,
        string toId,
        string fromId,
        string category)
    {
        var isImplementor = kinds.Contains(DependencyKind.Implements);
        var hasPolymorphicInterfaceUsage = !isImplementor && HasAnyKind(
            kinds,
            DependencyKind.MethodCall,
            DependencyKind.Parameter,
            DependencyKind.ReturnType,
            DependencyKind.FieldOrProperty);
        if (hasPolymorphicInterfaceUsage)
        {
            AddReverseDependent(maps.ContractConsumerReverseAdj!, toId, fromId, category);
        }

        var isSubclass = kinds.Contains(DependencyKind.Inherits);
        var hasPolymorphicBaseUsage = !isSubclass && HasAnyKind(
            kinds,
            DependencyKind.MethodCall,
            DependencyKind.Parameter,
            DependencyKind.ReturnType);
        if (hasPolymorphicBaseUsage)
        {
            AddReverseDependent(maps.BaseClassConsumerReverseAdj!, toId, fromId, category);
        }
    }

    private static bool HasAnyKind(HashSet<DependencyKind> kinds, params DependencyKind[] expected) =>
        expected.Any(kinds.Contains);

    private static void AddMethodCallerDependent(
        HashSet<DependencyKind> kinds,
        Dictionary<string, List<(string DependentId, string Category)>> methodCallerReverseAdj,
        string toId,
        string fromId,
        string category)
    {
        if (!kinds.Any(k => k is not (DependencyKind.Implements or DependencyKind.Inherits)))
        {
            return;
        }
        AddReverseDependent(methodCallerReverseAdj, toId, fromId, category);
    }

    private static (
        Dictionary<string, List<string>>? ImplementingMethodsByContract,
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>? MethodsByContractKey)
        BuildMethodContractIndex(CodeGraph graph, NodeKind targetKind)
    {
        if (targetKind != NodeKind.Method)
        {
            return (null, null);
        }

        var methodsByContractKey = new Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>();
        foreach (var m in graph.GetNodes(NodeKind.Method))
        {
            if (string.IsNullOrWhiteSpace(m.ContainingTypeId)) continue;
            var mPrefix = m.ContainingTypeId + ".";
            if (!m.Id.StartsWith(mPrefix, StringComparison.Ordinal)) continue;
            var mSuffix = m.Id[mPrefix.Length..];
            var mParen = mSuffix.IndexOf('(');
            var mName = mParen > 0 ? mSuffix[..mParen] : mSuffix;
            var key = (StripGenericArgs(m.ContainingTypeId), StripGenericArgs(mName), CountTopLevelParameters(mSuffix));
            if (!methodsByContractKey.TryGetValue(key, out var list))
            {
                list = [];
                methodsByContractKey[key] = list;
            }
            list.Add(m);
        }

        var implementingMethodsByContract = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var methodNode in graph.GetNodes(NodeKind.Method))
        {
            foreach (var contractId in FindImplementedContractMethods(graph, methodNode, methodsByContractKey))
            {
                if (!implementingMethodsByContract.TryGetValue(contractId, out var impls))
                {
                    impls = [];
                    implementingMethodsByContract[contractId] = impls;
                }
                impls.Add(methodNode.Id);
            }
        }
        return (implementingMethodsByContract, methodsByContractKey);
    }

    private static Dictionary<string, (int Distance, string Category)> TraverseImpacted(
        CodeGraph graph,
        CodeNode targetNode,
        NodeKind targetKind,
        int maxDepth,
        bool includeTests,
        Dictionary<string, List<(string DependentId, string Category)>> reverseAdj,
        Dictionary<string, List<(string DependentId, string Category)>>? contractConsumerReverseAdj,
        Dictionary<string, List<(string DependentId, string Category)>>? baseClassConsumerReverseAdj,
        Dictionary<string, List<(string DependentId, string Category)>>? methodCallerReverseAdj,
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>? methodsByContractKey,
        Dictionary<string, List<string>>? implementingMethodsByContract,
        HashSet<string> excludedTestIds)
    {
        var visited = new Dictionary<string, (int Distance, string Category)>(StringComparer.Ordinal);
        var expandedContracts = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<(string NodeId, int Depth)>();
        visited.TryAdd(targetNode.Id, (0, "target"));
        queue.Enqueue((targetNode.Id, 0));

        while (queue.Count > 0)
        {
            var (current, depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            if (targetKind == NodeKind.Type &&
                contractConsumerReverseAdj is not null &&
                baseClassConsumerReverseAdj is not null &&
                expandedContracts.Add(current))
            {
                ExpandTypeAncestors(
                    graph,
                    current,
                    depth,
                    contractConsumerReverseAdj,
                    baseClassConsumerReverseAdj,
                    visited,
                    queue);
            }

            if (targetKind == NodeKind.Method)
            {
                ExpandMethodContracts(
                    graph,
                    current,
                    depth,
                    includeTests,
                    expandedContracts,
                    methodCallerReverseAdj,
                    reverseAdj,
                    methodsByContractKey,
                    implementingMethodsByContract,
                    excludedTestIds,
                    visited,
                    queue);
            }

            if (!reverseAdj.TryGetValue(current, out var dependents))
            {
                continue;
            }

            EnqueueDependents(dependents, depth, visited, queue);
        }

        return visited;
    }

    private static void ExpandTypeAncestors(
        CodeGraph graph,
        string current,
        int depth,
        Dictionary<string, List<(string DependentId, string Category)>> contractConsumerReverseAdj,
        Dictionary<string, List<(string DependentId, string Category)>> baseClassConsumerReverseAdj,
        Dictionary<string, (int Distance, string Category)> visited,
        Queue<(string NodeId, int Depth)> queue)
    {
        // Walk direct AND transitive Inherits/Implements ancestors so polymorphic consumers of
        // grand-base classes or super-interfaces are included in the blast radius.
        var visitedAncestors = new HashSet<string>(StringComparer.Ordinal) { current };
        var ancestorQueue = new Queue<string>();
        ancestorQueue.Enqueue(current);
        while (ancestorQueue.Count > 0)
        {
            var ancSource = ancestorQueue.Dequeue();
            foreach (var edge in graph.GetOutgoing(ancSource))
            {
                if (edge.Kind is not (DependencyKind.Implements or DependencyKind.Inherits))
                {
                    continue;
                }
                if (!visitedAncestors.Add(edge.ToId))
                {
                    continue;
                }
                ancestorQueue.Enqueue(edge.ToId);

                var contractNode = graph.FindNode(edge.ToId);
                if (ShouldSkipContractAncestor(edge.Kind, contractNode))
                {
                    continue;
                }

                var consumerMap = edge.Kind == DependencyKind.Inherits
                    ? baseClassConsumerReverseAdj
                    : contractConsumerReverseAdj;
                if (consumerMap.TryGetValue(edge.ToId, out var polyTypeConsumers))
                {
                    EnqueueDependents(polyTypeConsumers, depth, visited, queue);
                }
            }
        }
    }

    private static bool ShouldSkipContractAncestor(DependencyKind kind, CodeNode? contractNode)
    {
        var isExtractedContract = contractNode is not null &&
                                  (contractNode.LineCount > 0 || contractNode.Location is not null);
        if (!isExtractedContract)
        {
            return false;
        }
        // Skip marker interfaces (0 members) and pure data base classes (isDataType with 0 complexity, e.g. BaseEntity { int Id }),
        // while preserving pure abstract polymorphic base classes (e.g. abstract class PaymentStrategy { abstract Task ChargeAsync(); }).
        if (kind == DependencyKind.Implements &&
            contractNode!.TypeKind == TypeKind.Interface &&
            contractNode.MemberCount == 0)
        {
            return true;
        }
        if (kind == DependencyKind.Inherits &&
            contractNode!.CyclomaticComplexity == 0 &&
            (EntryPointDetectors.HasMetadataFlag(contractNode, MetadataKeys.IsDataType) ||
             (!contractNode.IsAbstract && contractNode.MemberCount == 0)))
        {
            return true;
        }
        return false;
    }

    private static void ExpandMethodContracts(
        CodeGraph graph,
        string current,
        int depth,
        bool includeTests,
        HashSet<string> expandedContracts,
        Dictionary<string, List<(string DependentId, string Category)>>? methodCallerReverseAdj,
        Dictionary<string, List<(string DependentId, string Category)>> reverseAdj,
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>? methodsByContractKey,
        Dictionary<string, List<string>>? implementingMethodsByContract,
        HashSet<string> excludedTestIds,
        Dictionary<string, (int Distance, string Category)> visited,
        Queue<(string NodeId, int Depth)> queue)
    {
        BridgeToContractCallers(
            graph,
            current,
            depth,
            expandedContracts,
            methodCallerReverseAdj,
            reverseAdj,
            methodsByContractKey,
            visited,
            queue);
        IncludeImplementingMethods(
            graph,
            current,
            depth,
            includeTests,
            implementingMethodsByContract,
            excludedTestIds,
            visited,
            queue);
    }

    private static void BridgeToContractCallers(
        CodeGraph graph,
        string current,
        int depth,
        HashSet<string> expandedContracts,
        Dictionary<string, List<(string DependentId, string Category)>>? methodCallerReverseAdj,
        Dictionary<string, List<(string DependentId, string Category)>> reverseAdj,
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>? methodsByContractKey,
        Dictionary<string, (int Distance, string Category)> visited,
        Queue<(string NodeId, int Depth)> queue)
    {
        // Bridge any implementation/override method to its interface/base contract callers without enqueuing
        // the contract itself (and excluding pure override links), so sibling implementations are not falsely marked impacted.
        if (!expandedContracts.Add(current) || graph.FindNode(current) is not { } currentNode)
        {
            return;
        }

        var contractCallerMap = methodCallerReverseAdj ?? reverseAdj;
        foreach (var contractMethodId in FindImplementedContractMethods(graph, currentNode, methodsByContractKey))
        {
            if (contractCallerMap.TryGetValue(contractMethodId, out var polyDependents))
            {
                EnqueueDependents(polyDependents, depth, visited, queue);
            }
        }
    }

    private static void IncludeImplementingMethods(
        CodeGraph graph,
        string current,
        int depth,
        bool includeTests,
        Dictionary<string, List<string>>? implementingMethodsByContract,
        HashSet<string> excludedTestIds,
        Dictionary<string, (int Distance, string Category)> visited,
        Queue<(string NodeId, int Depth)> queue)
    {
        // When the current node is itself a contract method (target or reached via contract inheritance),
        // include its implementing/overriding methods so signature changes propagate to implementors and their callers.
        if (implementingMethodsByContract is null ||
            !implementingMethodsByContract.TryGetValue(current, out var implMethodIds))
        {
            return;
        }

        foreach (var implId in implMethodIds)
        {
            var implNode = graph.FindNode(implId);
            if (implNode is null) continue;
            var isTestNode = IsTestOrSupportNode(implNode);
            if (isTestNode && !includeTests)
            {
                if (depth == 0)
                {
                    excludedTestIds.Add(implId);
                }
                continue;
            }

            var category = isTestNode ? "test" : "consumer";
            if (visited.TryAdd(implId, (depth + 1, category)))
            {
                queue.Enqueue((implId, depth + 1));
            }
        }
    }

    private static void EnqueueDependents(
        IEnumerable<(string DependentId, string Category)> dependents,
        int depth,
        Dictionary<string, (int Distance, string Category)> visited,
        Queue<(string NodeId, int Depth)> queue)
    {
        foreach (var (dep, category) in dependents)
        {
            if (visited.TryAdd(dep, (depth + 1, category)))
            {
                queue.Enqueue((dep, depth + 1));
            }
        }
    }

    private static List<ImpactNode> BuildImpactedNodes(
        CodeGraph graph,
        Dictionary<string, (int Distance, string Category)> visited,
        HashSet<string> duplicateFullNames) =>
        visited
            .Select(kvp => (Node: graph.FindNode(kvp.Key), kvp.Value.Distance, kvp.Value.Category))
            .Where(x => x.Node is not null)
            .Select(x => new ImpactNode(
                x.Node!.Id,
                FormatDisambiguatedFullName(x.Node, duplicateFullNames),
                x.Node.ProjectName,
                x.Distance,
                x.Node.Location,
                x.Category))
            .OrderBy(n => n.Distance)
            .ThenBy(n => n.FullName, StringComparer.Ordinal)
            .ToList();

    private static List<string> BuildNotes(
        HashSet<string> excludedRegistrationIds,
        HashSet<string> excludedTestIds)
    {
        var notes = new List<string>();
        if (excludedRegistrationIds.Count > 0)
        {
            notes.Add($"{excludedRegistrationIds.Count} direct DI registration edge(s) excluded by default.");
        }
        if (excludedTestIds.Count > 0)
        {
            notes.Add($"{excludedTestIds.Count} test/test-support dependent(s) excluded by default.");
        }
        return notes;
    }

    private static IReadOnlyList<ImpactNode>? BuildTopDirectDependents(
        bool isTruncated,
        List<ImpactNode> allImpacted,
        Dictionary<(string From, string To), HashSet<DependencyKind>> edgesByPair,
        Dictionary<string, List<(string DependentId, string Category)>> reverseAdj)
    {
        if (!isTruncated && allImpacted.Count <= 20)
        {
            return null;
        }

        var outgoingCouplingByNode = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (fromId, _) in edgesByPair.Keys)
        {
            outgoingCouplingByNode[fromId] = outgoingCouplingByNode.GetValueOrDefault(fromId, 0) + 1;
        }

        var topDirect = allImpacted
            .Where(n => n.Distance == 1 && string.Equals(n.Category, "consumer", StringComparison.Ordinal))
            .OrderByDescending(n => GetIncomingFanIn(n.NodeId, reverseAdj))
            .ThenByDescending(n => GetTotalCoupling(n.NodeId, reverseAdj, outgoingCouplingByNode))
            .ThenBy(n => n.FullName, StringComparer.Ordinal)
            .ThenBy(n => n.NodeId, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        return topDirect.Count > 0 ? topDirect : null;
    }

    private static int GetIncomingFanIn(
        string nodeId,
        Dictionary<string, List<(string DependentId, string Category)>> reverseAdj) =>
        reverseAdj.TryGetValue(nodeId, out var deps) ? deps.Count : 0;

    private static int GetTotalCoupling(
        string nodeId,
        Dictionary<string, List<(string DependentId, string Category)>> reverseAdj,
        Dictionary<string, int> outgoingCouplingByNode) =>
        GetIncomingFanIn(nodeId, reverseAdj) + outgoingCouplingByNode.GetValueOrDefault(nodeId, 0);

    private static HashSet<string> FindDuplicateFullNamesAcrossProjects(CodeGraph graph, NodeKind kind)
    {
        var firstProjectByFullName = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.GetNodes(kind))
        {
            if (string.IsNullOrWhiteSpace(node.ProjectName))
            {
                continue;
            }
            if (!firstProjectByFullName.TryGetValue(node.FullName, out var firstProject))
            {
                firstProjectByFullName[node.FullName] = node.ProjectName;
            }
            else if (!string.Equals(firstProject, node.ProjectName, StringComparison.Ordinal))
            {
                duplicates.Add(node.FullName);
            }
        }
        return duplicates;
    }

    private static string FormatDisambiguatedFullName(CodeNode node, HashSet<string> duplicateFullNames) =>
        duplicateFullNames.Contains(node.FullName) &&
        !string.IsNullOrWhiteSpace(node.ProjectName) &&
        !node.FullName.StartsWith(node.ProjectName + "::", StringComparison.Ordinal)
            ? $"{node.ProjectName}::{node.FullName}"
            : node.FullName;

    private static CodeGraph CollapseNestedTypes(CodeGraph graph)
    {
        var types = graph.GetNodes(NodeKind.Type).ToList();
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            if (type.ContainingTypeId is null) continue;

            var seen = new HashSet<string>(StringComparer.Ordinal) { type.Id };
            var owner = type;
            while (owner.ContainingTypeId is { } parentId &&
                   graph.FindNode(parentId) is { Kind: NodeKind.Type } parent &&
                   seen.Add(parentId))
            {
                owner = parent;
            }
            if (owner.Id != type.Id && owner.ContainingTypeId is null)
            {
                owners[type.Id] = owner.Id;
            }
        }
        if (owners.Count == 0) return graph;

        string OwnerOf(string id) => owners.GetValueOrDefault(id, id);

        // Project the edges before traversal so crossing a type's own containment boundary costs no hop.
        var edges = graph.Edges
            .Where(e => graph.FindNode(e.FromId)?.Kind == NodeKind.Type &&
                        graph.FindNode(e.ToId)?.Kind == NodeKind.Type)
            .Select(e => e with { FromId = OwnerOf(e.FromId), ToId = OwnerOf(e.ToId) })
            .Where(e => e.FromId != e.ToId);
        var registrations = graph.DiRegistrations.Select(r => r with
        {
            ServiceTypeId = OwnerOf(r.ServiceTypeId),
            ImplementationTypeId = OwnerOf(r.ImplementationTypeId),
            RegisteredByTypeId = r.RegisteredByTypeId is { } registrarId ? OwnerOf(registrarId) : null
        });
        return new CodeGraph(
            graph.RootPath,
            types.Where(t => !owners.ContainsKey(t.Id)),
            edges,
            new CodeGraphOptions { DiRegistrations = registrations });
    }

    private static HashSet<(string RegistrarId, string TargetId)> BuildDiRegistrationPairs(CodeGraph graph)
    {
        var pairs = new HashSet<(string, string)>();
        foreach (var reg in graph.DiRegistrations)
        {
            if (string.IsNullOrWhiteSpace(reg.RegisteredByTypeId))
            {
                continue;
            }

            pairs.Add((reg.RegisteredByTypeId, StripGenericArgs(reg.ServiceTypeId)));
            pairs.Add((reg.RegisteredByTypeId, reg.ServiceTypeId));
            pairs.Add((reg.RegisteredByTypeId, StripGenericArgs(reg.ImplementationTypeId)));
            pairs.Add((reg.RegisteredByTypeId, reg.ImplementationTypeId));
        }
        return pairs;
    }

    private static bool IsDiRegistrationEdge(
        CodeNode fromNode,
        string toId,
        HashSet<DependencyKind> kinds,
        HashSet<(string RegistrarId, string TargetId)> diPairs,
        HashSet<string> diRegistrarTypes)
    {
        var hasDirectConsumerUsage = HasDirectConsumerUsage(kinds);
        var strippedTo = StripGenericArgs(toId);
        var isKnownPair = diPairs.Contains((fromNode.Id, toId)) || diPairs.Contains((fromNode.Id, strippedTo));
        if (isKnownPair)
        {
            // If the registrar also constructs, invokes, inherits, implements, or exposes the target, treat it as a real consumer
            return !hasDirectConsumerUsage;
        }

        // Heuristic fallback for DI composition roots (e.g. *ServiceCollectionExtensions, Program)
        return IsCompositionRootRegistrar(fromNode, diRegistrarTypes) && !hasDirectConsumerUsage;
    }

    private static bool HasDirectConsumerUsage(HashSet<DependencyKind> kinds) =>
        kinds.Contains(DependencyKind.Inherits) ||
        kinds.Contains(DependencyKind.Implements) ||
        kinds.Contains(DependencyKind.FieldOrProperty) ||
        kinds.Contains(DependencyKind.ObjectCreation) ||
        kinds.Contains(DependencyKind.MethodCall) ||
        kinds.Contains(DependencyKind.Parameter) ||
        kinds.Contains(DependencyKind.ReturnType);

    private static bool IsCompositionRootRegistrar(CodeNode fromNode, HashSet<string> diRegistrarTypes)
    {
        if (!diRegistrarTypes.Contains(fromNode.Id))
        {
            return false;
        }
        return (fromNode.IsStatic &&
                (fromNode.Name.Contains("ServiceCollection", StringComparison.OrdinalIgnoreCase) ||
                 fromNode.Name.Contains("DependencyInjection", StringComparison.OrdinalIgnoreCase))) ||
               fromNode.Name.Equals("Program", StringComparison.Ordinal);
    }

    private static bool IsTestOrSupportNode(CodeNode node)
    {
        if (EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsTestProject) ||
            EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsTestSupportProject))
        {
            return true;
        }

        var proj = node.ProjectName;
        return proj.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".Test", StringComparison.OrdinalIgnoreCase) ||
               proj.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
               proj.Contains(".Test.", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".TestSupport", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".IntegrationTests", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> FindImplementedContractMethods(
        CodeGraph graph,
        CodeNode methodNode,
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>? methodsByContractKey = null)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(methodNode.ContainingTypeId) ||
            graph.FindNode(methodNode.ContainingTypeId) is not { } ownerType)
        {
            return result;
        }

        var contractTypeIds = CollectContractTypeIds(graph, ownerType);
        if (contractTypeIds.Count == 0)
        {
            return result;
        }

        // Extract method signature suffix after "ContainingType." (e.g. "ApplyMove(Move)")
        if (!TryParseContractLookupSignature(
                methodNode,
                ownerType,
                out var unqualifiedSuffix,
                out var unqualifiedNameNoGeneric,
                out var targetParamCount))
        {
            return result;
        }

        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contractId in contractTypeIds)
        {
            if (TryAddExactContractMatch(graph, contractId, unqualifiedSuffix, methodNode.Id, matched, result))
            {
                continue;
            }

            // Generic interface / base class contract fallback: implementation has closed parameter types
            // (e.g. Execute(int, string)) while contract method has open type parameters (e.g. Execute(T, U)).
            var strippedContractId = StripGenericArgs(contractId);
            if (methodsByContractKey is not null)
            {
                AddGenericContractFallbackMatches(
                    methodsByContractKey,
                    strippedContractId,
                    unqualifiedNameNoGeneric,
                    targetParamCount,
                    methodNode.Id,
                    matched,
                    result);
                continue;
            }

            AddScannedContractFallbackMatches(
                graph,
                contractId,
                strippedContractId,
                unqualifiedNameNoGeneric,
                targetParamCount,
                methodNode.Id,
                matched,
                result);
        }

        return result;
    }

    private static HashSet<string> CollectContractTypeIds(CodeGraph graph, CodeNode ownerType)
    {
        var contractTypeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in graph.GetOutgoing(ownerType.Id))
        {
            if (e.Kind is DependencyKind.Implements or DependencyKind.Inherits)
            {
                contractTypeIds.Add(e.ToId);
            }
        }
        foreach (var bt in EntryPointDetectors.SplitMetadataList(ownerType, MetadataKeys.BaseTypes))
        {
            contractTypeIds.Add(StripGenericArgs(bt));
            contractTypeIds.Add(bt);
        }
        return contractTypeIds;
    }

    private static bool TryParseContractLookupSignature(
        CodeNode methodNode,
        CodeNode ownerType,
        out string unqualifiedSuffix,
        out string unqualifiedNameNoGeneric,
        out int targetParamCount)
    {
        unqualifiedSuffix = string.Empty;
        unqualifiedNameNoGeneric = string.Empty;
        targetParamCount = 0;

        var prefix = ownerType.Id + ".";
        var suffix = methodNode.Id.StartsWith(prefix, StringComparison.Ordinal)
            ? methodNode.Id[prefix.Length..]
            : null;
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return false;
        }

        // Handle explicit interface implementations like "IGameEngine.ApplyMove(Move)" while ignoring dots inside generic args (<Ns.Foo>)
        var parenIdx = suffix.IndexOf('(');
        var namePart = parenIdx > 0 ? suffix[..parenIdx] : suffix;
        var lastDot = FindLastTopLevelDot(namePart);
        unqualifiedSuffix = lastDot >= 0 ? suffix[(lastDot + 1)..] : suffix;
        var unqualifiedParen = unqualifiedSuffix.IndexOf('(');
        var unqualifiedName = unqualifiedParen > 0 ? unqualifiedSuffix[..unqualifiedParen] : unqualifiedSuffix;
        unqualifiedNameNoGeneric = StripGenericArgs(unqualifiedName);
        targetParamCount = CountTopLevelParameters(unqualifiedSuffix);
        return true;
    }

    private static int FindLastTopLevelDot(string namePart)
    {
        var lastDot = -1;
        var angleDepth = 0;
        for (var i = 0; i < namePart.Length; i++)
        {
            if (namePart[i] == '<') angleDepth++;
            else if (namePart[i] == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (namePart[i] == '.' && angleDepth == 0) lastDot = i;
        }
        return lastDot;
    }

    private static bool TryAddExactContractMatch(
        CodeGraph graph,
        string contractId,
        string unqualifiedSuffix,
        string methodNodeId,
        HashSet<string> matched,
        List<string> result)
    {
        var candidateId = $"{contractId}.{unqualifiedSuffix}";
        if (!string.Equals(candidateId, methodNodeId, StringComparison.Ordinal) &&
            graph.FindNode(candidateId) is { Kind: NodeKind.Method } &&
            matched.Add(candidateId))
        {
            result.Add(candidateId);
            return true;
        }
        return false;
    }

    private static void AddGenericContractFallbackMatches(
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>> methodsByContractKey,
        string strippedContractId,
        string unqualifiedNameNoGeneric,
        int targetParamCount,
        string methodNodeId,
        HashSet<string> matched,
        List<string> result)
    {
        if (!methodsByContractKey.TryGetValue(
                (strippedContractId, unqualifiedNameNoGeneric, targetParamCount),
                out var bucket))
        {
            return;
        }

        foreach (var m in bucket)
        {
            if (!string.Equals(m.Id, methodNodeId, StringComparison.Ordinal) && matched.Add(m.Id))
            {
                result.Add(m.Id);
            }
        }
    }

    private static void AddScannedContractFallbackMatches(
        CodeGraph graph,
        string contractId,
        string strippedContractId,
        string unqualifiedNameNoGeneric,
        int targetParamCount,
        string methodNodeId,
        HashSet<string> matched,
        List<string> result)
    {
        foreach (var m in graph.GetNodes(NodeKind.Method))
        {
            if (!IsScannedContractCandidate(
                    m,
                    methodNodeId,
                    contractId,
                    strippedContractId,
                    unqualifiedNameNoGeneric,
                    targetParamCount))
            {
                continue;
            }
            if (matched.Add(m.Id))
            {
                result.Add(m.Id);
            }
        }
    }

    private static bool IsScannedContractCandidate(
        CodeNode candidate,
        string methodNodeId,
        string contractId,
        string strippedContractId,
        string unqualifiedNameNoGeneric,
        int targetParamCount)
    {
        if (string.Equals(candidate.Id, methodNodeId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(candidate.ContainingTypeId))
        {
            return false;
        }

        if (!string.Equals(candidate.ContainingTypeId, contractId, StringComparison.Ordinal) &&
            !string.Equals(StripGenericArgs(candidate.ContainingTypeId), strippedContractId, StringComparison.Ordinal))
        {
            return false;
        }

        var mPrefix = candidate.ContainingTypeId + ".";
        if (!candidate.Id.StartsWith(mPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var mSuffix = candidate.Id[mPrefix.Length..];
        var mParen = mSuffix.IndexOf('(');
        var mName = mParen > 0 ? mSuffix[..mParen] : mSuffix;
        if (!string.Equals(StripGenericArgs(mName), unqualifiedNameNoGeneric, StringComparison.Ordinal))
        {
            return false;
        }

        return CountTopLevelParameters(mSuffix) == targetParamCount;
    }

    private static int CountTopLevelParameters(string methodSuffix)
    {
        var open = methodSuffix.IndexOf('(');
        var close = methodSuffix.LastIndexOf(')');
        if (open < 0 || close <= open) return 0;
        var inner = methodSuffix.AsSpan(open + 1, close - open - 1).Trim();
        if (inner.IsEmpty) return 0;
        var count = 1;
        var depth = 0;
        foreach (var ch in inner)
        {
            if (ch is '<' or '(' or '[') depth++;
            else if (ch is '>' or ')' or ']') { if (depth > 0) depth--; }
            else if (ch == ',' && depth == 0) count++;
        }
        return count;
    }

    private static string StripGenericArgs(string typeId)
    {
        if (!typeId.Contains('<'))
        {
            return typeId;
        }

        var sb = new System.Text.StringBuilder(typeId.Length);
        var depth = 0;
        foreach (var ch in typeId)
        {
            if (ch == '<')
            {
                depth++;
                continue;
            }
            if (ch == '>')
            {
                if (depth > 0) depth--;
                continue;
            }
            if (depth == 0)
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }
}

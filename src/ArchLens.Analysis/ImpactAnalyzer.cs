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
        var diRegistrarTypes = graph.DiRegistrations
            .Where(r => !string.IsNullOrWhiteSpace(r.RegisteredByTypeId))
            .Select(r => r.RegisteredByTypeId!)
            .ToHashSet(StringComparer.Ordinal);

        // Group edges by (FromId, ToId) so we can classify each reverse dependency as consumer / registration / test
        var edgesByPair = new Dictionary<(string From, string To), HashSet<DependencyKind>>();
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind == DependencyKind.ProjectReference || string.Equals(edge.FromId, edge.ToId, StringComparison.Ordinal))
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

        var reverseAdj = new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal);
        var contractConsumerReverseAdj = targetKind == NodeKind.Type
            ? new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal)
            : null;
        var baseClassConsumerReverseAdj = targetKind == NodeKind.Type
            ? new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal)
            : null;
        var methodCallerReverseAdj = targetKind == NodeKind.Method
            ? new Dictionary<string, List<(string DependentId, string Category)>>(StringComparer.Ordinal)
            : null;
        var excludedRegistrationIds = new HashSet<string>(StringComparer.Ordinal);
        var excludedTestIds = new HashSet<string>(StringComparer.Ordinal);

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

            var isTestNode = IsTestOrSupportNode(fromNode);
            if (isTestNode && !includeTests)
            {
                if (string.Equals(toId, targetNode.Id, StringComparison.Ordinal))
                {
                    excludedTestIds.Add(fromId);
                }
                continue;
            }

            var isRegistrationEdge = targetKind == NodeKind.Type &&
                                     IsDiRegistrationEdge(fromNode, toId, kinds, diRegistrationPairs, diRegistrarTypes);
            if (isRegistrationEdge && excludeRegistrations)
            {
                if (string.Equals(toId, targetNode.Id, StringComparison.Ordinal))
                {
                    excludedRegistrationIds.Add(fromId);
                }
                continue;
            }

            var category = isTestNode ? "test" : isRegistrationEdge ? "registration" : "consumer";
            if (!reverseAdj.TryGetValue(toId, out var dependents))
            {
                dependents = [];
                reverseAdj[toId] = dependents;
            }
            dependents.Add((fromId, category));

            // Track non-implementor polymorphic consumers of interfaces/base types without leaking into
            // sibling implementations or pure generic-constraint/typeof TypeReference usages.
            if (contractConsumerReverseAdj is not null && baseClassConsumerReverseAdj is not null)
            {
                var isImplementor = kinds.Contains(DependencyKind.Implements);
                var hasPolymorphicInterfaceUsage = !isImplementor && kinds.Any(k => k is
                    DependencyKind.MethodCall or
                    DependencyKind.Parameter or
                    DependencyKind.ReturnType or
                    DependencyKind.FieldOrProperty);
                if (hasPolymorphicInterfaceUsage)
                {
                    if (!contractConsumerReverseAdj.TryGetValue(toId, out var contractDeps))
                    {
                        contractDeps = [];
                        contractConsumerReverseAdj[toId] = contractDeps;
                    }
                    contractDeps.Add((fromId, category));
                }

                // For base classes, exclude subclasses (which emit Inherits + base..ctor() MethodCall)
                // and lone FieldOrProperty edges (e.g., accessing sibling.Id inherited from BaseEntity).
                var isSubclass = kinds.Contains(DependencyKind.Inherits);
                var hasPolymorphicBaseUsage = !isSubclass && kinds.Any(k => k is
                    DependencyKind.MethodCall or
                    DependencyKind.Parameter or
                    DependencyKind.ReturnType);
                if (hasPolymorphicBaseUsage)
                {
                    if (!baseClassConsumerReverseAdj.TryGetValue(toId, out var baseDeps))
                    {
                        baseDeps = [];
                        baseClassConsumerReverseAdj[toId] = baseDeps;
                    }
                    baseDeps.Add((fromId, category));
                }
            }

            // Track actual callers of contract/base methods (excluding pure override Inherits/Implements links)
            if (methodCallerReverseAdj is not null &&
                kinds.Any(k => k is not (DependencyKind.Implements or DependencyKind.Inherits)))
            {
                if (!methodCallerReverseAdj.TryGetValue(toId, out var callerDeps))
                {
                    callerDeps = [];
                    methodCallerReverseAdj[toId] = callerDeps;
                }
                callerDeps.Add((fromId, category));
            }
        }

        Dictionary<string, List<string>>? implementingMethodsByContract = null;
        Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>? methodsByContractKey = null;
        if (targetKind == NodeKind.Method)
        {
            methodsByContractKey = new Dictionary<(string StrippedTypeId, string StrippedName, int ParamCount), List<CodeNode>>();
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

            implementingMethodsByContract = new Dictionary<string, List<string>>(StringComparer.Ordinal);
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
        }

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
                        var isExtractedContract = contractNode is not null && (contractNode.LineCount > 0 || contractNode.Location is not null);
                        // Skip marker interfaces (0 members) and pure data base classes (isDataType with 0 complexity, e.g. BaseEntity { int Id }),
                        // while preserving pure abstract polymorphic base classes (e.g. abstract class PaymentStrategy { abstract Task ChargeAsync(); }).
                        if (isExtractedContract && edge.Kind == DependencyKind.Implements &&
                            contractNode!.TypeKind == TypeKind.Interface && contractNode.MemberCount == 0)
                        {
                            continue;
                        }
                        if (isExtractedContract && edge.Kind == DependencyKind.Inherits &&
                            contractNode!.CyclomaticComplexity == 0 &&
                            (EntryPointDetectors.HasMetadataFlag(contractNode, MetadataKeys.IsDataType) ||
                             (!contractNode.IsAbstract && contractNode.MemberCount == 0)))
                        {
                            continue;
                        }

                        var consumerMap = edge.Kind == DependencyKind.Inherits
                            ? baseClassConsumerReverseAdj
                            : contractConsumerReverseAdj;
                        if (consumerMap.TryGetValue(edge.ToId, out var polyTypeConsumers))
                        {
                            foreach (var (dep, category) in polyTypeConsumers)
                            {
                                if (visited.TryAdd(dep, (depth + 1, category)))
                                {
                                    queue.Enqueue((dep, depth + 1));
                                }
                            }
                        }
                    }
                }
            }

            if (targetKind == NodeKind.Method)
            {
                // Bridge any implementation/override method to its interface/base contract callers without enqueuing
                // the contract itself (and excluding pure override links), so sibling implementations are not falsely marked impacted.
                if (expandedContracts.Add(current) && graph.FindNode(current) is { } currentNode)
                {
                    var contractCallerMap = methodCallerReverseAdj ?? reverseAdj;
                    foreach (var contractMethodId in FindImplementedContractMethods(graph, currentNode, methodsByContractKey))
                    {
                        if (contractCallerMap.TryGetValue(contractMethodId, out var polyDependents))
                        {
                            foreach (var (dep, category) in polyDependents)
                            {
                                if (visited.TryAdd(dep, (depth + 1, category)))
                                {
                                    queue.Enqueue((dep, depth + 1));
                                }
                            }
                        }
                    }
                }

                // When the current node is itself a contract method (target or reached via contract inheritance),
                // include its implementing/overriding methods so signature changes propagate to implementors and their callers.
                if (implementingMethodsByContract is not null &&
                    implementingMethodsByContract.TryGetValue(current, out var implMethodIds))
                {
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
            }

            if (!reverseAdj.TryGetValue(current, out var dependents))
            {
                continue;
            }

            foreach (var (dep, category) in dependents)
            {
                if (visited.TryAdd(dep, (depth + 1, category)))
                {
                    queue.Enqueue((dep, depth + 1));
                }
            }
        }

        visited.Remove(targetNode.Id);

        var allImpacted = visited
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

        var directCount = allImpacted.Count(n => n.Distance == 1);
        var affectedProjects = allImpacted
            .Select(n => n.ProjectName)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var notes = new List<string>();
        if (excludedRegistrationIds.Count > 0)
        {
            notes.Add($"{excludedRegistrationIds.Count} direct DI registration edge(s) excluded by default.");
        }
        if (excludedTestIds.Count > 0)
        {
            notes.Add($"{excludedTestIds.Count} test/test-support dependent(s) excluded by default.");
        }

        var clamped = Math.Max(1, maxItems);
        var returned = allImpacted.Take(clamped).ToList();
        var isTruncated = allImpacted.Count > returned.Count;
        IReadOnlyList<ImpactNode>? topDirectDependents = null;
        if (isTruncated || allImpacted.Count > 20)
        {
            var outgoingCouplingByNode = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (fromId, _) in edgesByPair.Keys)
            {
                outgoingCouplingByNode[fromId] = outgoingCouplingByNode.GetValueOrDefault(fromId, 0) + 1;
            }

            int GetIncomingFanIn(string nodeId) =>
                reverseAdj.TryGetValue(nodeId, out var deps) ? deps.Count : 0;

            int GetTotalCoupling(string nodeId) =>
                GetIncomingFanIn(nodeId) + outgoingCouplingByNode.GetValueOrDefault(nodeId, 0);

            var topDirect = allImpacted
                .Where(n => n.Distance == 1 && string.Equals(n.Category, "consumer", StringComparison.Ordinal))
                .OrderByDescending(n => GetIncomingFanIn(n.NodeId))
                .ThenByDescending(n => GetTotalCoupling(n.NodeId))
                .ThenBy(n => n.FullName, StringComparer.Ordinal)
                .ThenBy(n => n.NodeId, StringComparer.Ordinal)
                .Take(5)
                .ToList();
            if (topDirect.Count > 0)
            {
                topDirectDependents = topDirect;
            }
        }

        return new ImpactAnalysisResult(
            TargetNodeId: targetNode.Id,
            TargetFullName: FormatDisambiguatedFullName(targetNode, duplicateFullNames),
            DirectDependentsCount: directCount,
            TotalTransitiveDependentsCount: allImpacted.Count,
            AffectedProjects: affectedProjects,
            ImpactedNodes: returned,
            Truncated: isTruncated,
            ReturnedCount: returned.Count,
            ExcludedRegistrationCount: excludedRegistrationIds.Count > 0 ? excludedRegistrationIds.Count : null,
            ExcludedTestCount: excludedTestIds.Count > 0 ? excludedTestIds.Count : null,
            Note: notes.Count > 0 ? string.Join(" ", notes) : null,
            TopDirectDependents: topDirectDependents);
    }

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
        return new CodeGraph(graph.RootPath, types.Where(t => !owners.ContainsKey(t.Id)), edges, diRegistrations: registrations);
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
        var hasDirectConsumerUsage =
            kinds.Contains(DependencyKind.Inherits) ||
            kinds.Contains(DependencyKind.Implements) ||
            kinds.Contains(DependencyKind.FieldOrProperty) ||
            kinds.Contains(DependencyKind.ObjectCreation) ||
            kinds.Contains(DependencyKind.MethodCall) ||
            kinds.Contains(DependencyKind.Parameter) ||
            kinds.Contains(DependencyKind.ReturnType);

        var strippedTo = StripGenericArgs(toId);
        var isKnownPair = diPairs.Contains((fromNode.Id, toId)) || diPairs.Contains((fromNode.Id, strippedTo));
        if (isKnownPair)
        {
            // If the registrar also constructs, invokes, inherits, implements, or exposes the target, treat it as a real consumer
            return !hasDirectConsumerUsage;
        }

        // Heuristic fallback for DI composition roots (e.g. *ServiceCollectionExtensions, Program)
        if (diRegistrarTypes.Contains(fromNode.Id) &&
            ((fromNode.IsStatic &&
              (fromNode.Name.Contains("ServiceCollection", StringComparison.OrdinalIgnoreCase) ||
               fromNode.Name.Contains("DependencyInjection", StringComparison.OrdinalIgnoreCase))) ||
             fromNode.Name.Equals("Program", StringComparison.Ordinal)) &&
            !hasDirectConsumerUsage)
        {
            return true;
        }

        return false;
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

        if (contractTypeIds.Count == 0)
        {
            return result;
        }

        // Extract method signature suffix after "ContainingType." (e.g. "ApplyMove(Move)")
        var prefix = ownerType.Id + ".";
        var suffix = methodNode.Id.StartsWith(prefix, StringComparison.Ordinal)
            ? methodNode.Id[prefix.Length..]
            : null;
        if (string.IsNullOrWhiteSpace(suffix))
        {
            return result;
        }

        // Handle explicit interface implementations like "IGameEngine.ApplyMove(Move)" while ignoring dots inside generic args (<Ns.Foo>)
        var parenIdx = suffix.IndexOf('(');
        var namePart = parenIdx > 0 ? suffix[..parenIdx] : suffix;
        var lastDot = -1;
        var angleDepth = 0;
        for (var i = 0; i < namePart.Length; i++)
        {
            if (namePart[i] == '<') angleDepth++;
            else if (namePart[i] == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (namePart[i] == '.' && angleDepth == 0) lastDot = i;
        }
        var unqualifiedSuffix = lastDot >= 0 ? suffix[(lastDot + 1)..] : suffix;
        var unqualifiedParen = unqualifiedSuffix.IndexOf('(');
        var unqualifiedName = unqualifiedParen > 0 ? unqualifiedSuffix[..unqualifiedParen] : unqualifiedSuffix;
        var unqualifiedNameNoGeneric = StripGenericArgs(unqualifiedName);
        var targetParamCount = CountTopLevelParameters(unqualifiedSuffix);

        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var contractId in contractTypeIds)
        {
            var candidateId = $"{contractId}.{unqualifiedSuffix}";
            if (!string.Equals(candidateId, methodNode.Id, StringComparison.Ordinal) &&
                graph.FindNode(candidateId) is { Kind: NodeKind.Method } &&
                matched.Add(candidateId))
            {
                result.Add(candidateId);
                continue;
            }

            // Generic interface / base class contract fallback: implementation has closed parameter types
            // (e.g. Execute(int, string)) while contract method has open type parameters (e.g. Execute(T, U)).
            var strippedContractId = StripGenericArgs(contractId);
            if (methodsByContractKey is not null)
            {
                if (methodsByContractKey.TryGetValue((strippedContractId, unqualifiedNameNoGeneric, targetParamCount), out var bucket))
                {
                    foreach (var m in bucket)
                    {
                        if (!string.Equals(m.Id, methodNode.Id, StringComparison.Ordinal) && matched.Add(m.Id))
                        {
                            result.Add(m.Id);
                        }
                    }
                }
                continue;
            }

            foreach (var m in graph.GetNodes(NodeKind.Method))
            {
                if (string.Equals(m.Id, methodNode.Id, StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(m.ContainingTypeId))
                {
                    continue;
                }

                if (!string.Equals(m.ContainingTypeId, contractId, StringComparison.Ordinal) &&
                    !string.Equals(StripGenericArgs(m.ContainingTypeId), strippedContractId, StringComparison.Ordinal))
                {
                    continue;
                }

                var mPrefix = m.ContainingTypeId + ".";
                if (!m.Id.StartsWith(mPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var mSuffix = m.Id[mPrefix.Length..];
                var mParen = mSuffix.IndexOf('(');
                var mName = mParen > 0 ? mSuffix[..mParen] : mSuffix;
                if (!string.Equals(StripGenericArgs(mName), unqualifiedNameNoGeneric, StringComparison.Ordinal))
                {
                    continue;
                }

                if (CountTopLevelParameters(mSuffix) == targetParamCount && matched.Add(m.Id))
                {
                    result.Add(m.Id);
                }
            }
        }

        return result;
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

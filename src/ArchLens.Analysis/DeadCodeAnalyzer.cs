using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Detects dead code and unreferenced symbols using reachability BFS starting from detected entry points.
/// Finds both zero-incoming-reference symbols and unreachable islands (dead cycles).
/// </summary>
public sealed class DeadCodeAnalyzer
{
    private readonly IReadOnlyList<IEntryPointDetector> _customDetectors;

    public DeadCodeAnalyzer(IEnumerable<IEntryPointDetector>? customDetectors = null)
    {
        _customDetectors = customDetectors?.ToList() ?? [];
    }

    public DeadCodeReport Analyze(
        CodeGraph graph,
        NodeKind scope = NodeKind.Type,
        bool treatPublicApiAsEntryPoint = true,
        string? filterPattern = null,
        int maxItems = 100,
        IEnumerable<IEntryPointDetector>? overrideDetectors = null,
        bool? testsExcluded = null,
        string? profile = null,
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null,
        bool? treatPublicApiOverride = null,
        IReadOnlyList<string>? excludePatterns = null,
        bool includeTestOnly = false)
    {
        var effectiveScope = scope == NodeKind.Method ? NodeKind.Method : NodeKind.Type;
        var (effectiveProfile, resolvedTreatPublicApi, includeDiRegistrations, treatReusableLibraryPublicApi) =
            ResolveProfile(graph, profile, treatPublicApiAsEntryPoint);
        if (treatPublicApiOverride.HasValue)
        {
            resolvedTreatPublicApi = treatPublicApiOverride.Value;
            if (!treatPublicApiOverride.Value)
            {
                treatReusableLibraryPublicApi = false;
            }
        }

        var detectors = overrideDetectors?.ToList()
            ?? [.. EntryPointDetectors.CreateBuiltIn(resolvedTreatPublicApi, includeDiRegistrations, treatReusableLibraryPublicApi), .. _customDetectors];

        var nodes = graph.GetNodes(effectiveScope).ToList();
        var adjacency = graph.BuildAdjacency(effectiveScope);

        HashSet<string>? reachableTypes = null;
        HashSet<string>? inSolutionContractImplMethodIds = null;
        Dictionary<string, HashSet<string>>? contractToImpls = null;
        Dictionary<string, HashSet<string>>? implToContracts = null;
        HashSet<string>? diRegisteredTypeIds = null;
        if (effectiveScope == NodeKind.Method)
        {
            reachableTypes = ComputeReachableSet(graph, NodeKind.Type, detectors, acknowledged, excludePatterns);
            (inSolutionContractImplMethodIds, contractToImpls, implToContracts, diRegisteredTypeIds) =
                WireInSolutionContractToImplEdges(graph, nodes, adjacency, reachableTypes, includeDiRegistrations);
        }

        var entryPoints = new HashSet<string>(StringComparer.Ordinal);
        var skippedImplicitConstructors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (IsDetectedEntryPoint(detectors, node, graph))
            {
                entryPoints.Add(node.Id);
            }
            else if (effectiveScope == NodeKind.Method &&
                     IsReachableMethodEntryPoint(node, graph, reachableTypes!, inSolutionContractImplMethodIds!))
            {
                entryPoints.Add(node.Id);
            }
            else if (effectiveScope == NodeKind.Method &&
                     EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsCompilerSynthesizedCtor))
            {
                skippedImplicitConstructors.Add(node.Id);
            }
        }

        var reachable = RunReachabilityBfs(entryPoints, adjacency);

        var methodById = effectiveScope == NodeKind.Method
            ? nodes.ToDictionary(n => n.Id, StringComparer.Ordinal)
            : null;

        if (effectiveScope == NodeKind.Method)
        {
            PropagateLiveContractReachability(
                nodes,
                methodById!,
                reachable,
                entryPoints,
                adjacency,
                reachableTypes!,
                diRegisteredTypeIds!,
                contractToImpls!,
                implToContracts!);
        }

        var matchedAcks = new List<DeadCodeAcknowledgement>();
        var acknowledgedRoots = new HashSet<string>(StringComparer.Ordinal);
        if (acknowledged is { Count: > 0 })
        {
            // Seed acknowledged reachability over the full non-excluded graph before applying filterPattern,
            // so filtering to a sub-namespace preserves transitive reachability from acknowledged roots outside the filter.
            foreach (var node in nodes)
            {
                if (reachable.Contains(node.Id) || skippedImplicitConstructors.Contains(node.Id))
                {
                    continue;
                }
                if (excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludePatterns))
                {
                    continue;
                }

                var ack = FindMatchingAcknowledgement(node, acknowledged);
                if (ack is not null)
                {
                    acknowledgedRoots.Add(node.Id);
                    if (GlobMatcher.IsMatch(node.FullName, filterPattern))
                    {
                        matchedAcks.Add(new DeadCodeAcknowledgement(node.FullName, ack.Reason));
                    }
                }
            }

            if (acknowledgedRoots.Count > 0)
            {
                foreach (var reachedId in RunReachabilityBfs(acknowledgedRoots, adjacency))
                {
                    reachable.Add(reachedId);
                }

                if (effectiveScope == NodeKind.Method)
                {
                    PropagateLiveContractReachability(
                        nodes,
                        methodById!,
                        reachable,
                        entryPoints,
                        adjacency,
                        reachableTypes!,
                        diRegisteredTypeIds!,
                        contractToImpls!,
                        implToContracts!,
                        acknowledgedRoots);
                }
            }
        }

        if (effectiveScope == NodeKind.Method)
        {
            PropagatePairedOperators(nodes, reachable, adjacency);
        }

        var testReferencesScanned = graph.Nodes.Any(n =>
            EntryPointDetectors.HasMetadataFlag(n, MetadataKeys.TestReferencesScanned) ||
            EntryPointDetectors.HasMetadataFlag(n, "referencedByTests"));

        var directTestOnlyRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (reachable.Contains(node.Id) || skippedImplicitConstructors.Contains(node.Id))
            {
                continue;
            }
            if (excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludePatterns))
            {
                continue;
            }
            if (EntryPointDetectors.HasMetadataFlag(node, "referencedByTests"))
            {
                directTestOnlyRoots.Add(node.Id);
            }
        }

        var testOnlyReachable = directTestOnlyRoots.Count > 0
            ? RunReachabilityBfs(directTestOnlyRoots, adjacency)
            : new HashSet<string>(StringComparer.Ordinal);

        // Propagate test-only classification bidirectionally between interface/base contracts and their
        // concrete implementations/overrides so test-exercised contracts do not leak into dead candidates.
        if (effectiveScope == NodeKind.Method && testOnlyReachable.Count > 0)
        {
            PropagateTestOnlyContractReachability(
                testOnlyReachable,
                reachable,
                skippedImplicitConstructors,
                adjacency,
                contractToImpls!,
                implToContracts!);
        }

        var duplicateFullNames = FindDuplicateFullNamesAcrossProjects(nodes);

        var unreachableIncomingCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (fromId, targets) in adjacency)
        {
            if (reachable.Contains(fromId) || skippedImplicitConstructors.Contains(fromId)) continue;
            foreach (var target in targets)
            {
                unreachableIncomingCounts[target] = unreachableIncomingCounts.GetValueOrDefault(target, 0) + 1;
            }
        }

        var candidates = new List<DeadCodeCandidate>();
        var testOnlyCandidates = new List<DeadCodeCandidate>();
        var testOnlyInCandidatesCount = 0;
        foreach (var node in nodes)
        {
            if (reachable.Contains(node.Id) || skippedImplicitConstructors.Contains(node.Id))
            {
                continue;
            }

            if (!GlobMatcher.IsMatch(node.FullName, filterPattern))
            {
                continue;
            }

            if (excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludePatterns))
            {
                continue;
            }

            var displayFullName = FormatDisambiguatedFullName(node, duplicateFullNames);
            if (testOnlyReachable.Contains(node.Id))
            {
                var testOnlyReason = directTestOnlyRoots.Contains(node.Id)
                    ? "Referenced only by test projects (not reachable from production entry points)."
                    : "Referenced only transitively by test projects (not reachable from production entry points).";

                var testOnlyCandidate = new DeadCodeCandidate(
                    NodeId: node.Id,
                    FullName: displayFullName,
                    Kind: node.Kind,
                    ProjectName: node.ProjectName,
                    Accessibility: node.Accessibility,
                    Reason: testOnlyReason,
                    Location: node.Location);

                if (includeTestOnly)
                {
                    candidates.Add(testOnlyCandidate);
                    testOnlyInCandidatesCount++;
                }
                else
                {
                    testOnlyCandidates.Add(testOnlyCandidate);
                }
                continue;
            }

            var unreachableIncoming = unreachableIncomingCounts.GetValueOrDefault(node.Id, 0);
            var reason = unreachableIncoming == 0
                ? "Unreferenced (0 incoming references and not a detected entry point)."
                : $"Unreachable island (referenced only by {unreachableIncoming} other unreachable symbol(s)).";

            candidates.Add(new DeadCodeCandidate(
                NodeId: node.Id,
                FullName: displayFullName,
                Kind: node.Kind,
                ProjectName: node.ProjectName,
                Accessibility: node.Accessibility,
                Reason: reason,
                Location: node.Location));
        }

        var ordered = candidates
            .OrderBy(c => c.ProjectName, StringComparer.Ordinal)
            .ThenBy(c => c.FullName, StringComparer.Ordinal)
            .ToList();

        var orderedTestOnly = testOnlyCandidates
            .OrderBy(c => c.ProjectName, StringComparer.Ordinal)
            .ThenBy(c => c.FullName, StringComparer.Ordinal)
            .ToList();

        var clampedMax = Math.Max(1, maxItems);
        var hasFilter = !string.IsNullOrWhiteSpace(filterPattern);
        var hasExcludes = excludePatterns is { Count: > 0 };
        bool IsInEvaluationScope(CodeNode n) =>
            (!hasFilter || GlobMatcher.IsMatch(n.FullName, filterPattern)) &&
            (!hasExcludes || !GlobMatcher.MatchesAny(n.FullName, excludePatterns!));

        var totalEvaluated = hasFilter || hasExcludes ? nodes.Count(IsInEvaluationScope) : nodes.Count;
        var entryPointCount = hasFilter || hasExcludes
            ? nodes.Count(n => entryPoints.Contains(n.Id) && IsInEvaluationScope(n))
            : entryPoints.Count;

        var excludedTestsCount = graph.ExcludedTestProjectCount;
        var refsFromTestsExcluded = testsExcluded ?? (excludedTestsCount > 0 ? true : (bool?)null);
        var noteParts = new List<string>();
        if (refsFromTestsExcluded == true && excludedTestsCount > 0)
        {
            if (testReferencesScanned)
            {
                if (!includeTestOnly && orderedTestOnly.Count > 0)
                {
                    noteParts.Add($"{excludedTestsCount} test project(s) excluded; {orderedTestOnly.Count} symbol(s) referenced only by tests were separated into testOnlyCandidates.");
                }
                else if (includeTestOnly && testOnlyInCandidatesCount > 0)
                {
                    noteParts.Add($"{excludedTestsCount} test project(s) excluded; {testOnlyInCandidatesCount} symbol(s) referenced only by tests are included in candidates.");
                }
            }
            else
            {
                noteParts.Add($"{excludedTestsCount} test project(s) excluded; symbols referenced only by tests may appear unreferenced. Pass --include-tests (MCP: includeTests: true) to include test references.");
            }
        }
        else if (!includeTestOnly && orderedTestOnly.Count > 0)
        {
            noteParts.Add($"{orderedTestOnly.Count} symbol(s) referenced only by tests were separated into testOnlyCandidates.");
        }

        if (string.Equals(effectiveProfile, "app", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(profile, "auto", StringComparison.OrdinalIgnoreCase) &&
            totalEvaluated >= 20 &&
            ordered.Count > totalEvaluated * 0.4 &&
            graph.GetNodes(NodeKind.Project).Any(p => p.Metadata?.GetValueOrDefault(MetadataKeys.OutputKind)?.Equals("DynamicallyLinkedLibrary", StringComparison.OrdinalIgnoreCase) == true))
        {
            noteParts.Add("High unreferenced ratio under auto-selected 'app' profile; if this is primarily a class-library solution, try profile='lib'.");
        }

        if (string.Equals(graph.LoadStatus?.Backend, "il", StringComparison.OrdinalIgnoreCase))
        {
            noteParts.Add("IL backend does not extract DI registrations, Minimal API handlers, XAML/Razor handlers, or reflection targets; dead-code candidates under IL may include live framework-invoked symbols (use --backend roslyn for authoritative dead-code analysis).");
        }

        var note = noteParts.Count > 0 ? string.Join(" ", noteParts) : null;
        var reportedTestOnlyCount = includeTestOnly
            ? (testOnlyInCandidatesCount > 0 ? testOnlyInCandidatesCount : (testReferencesScanned ? 0 : (int?)null))
            : (orderedTestOnly.Count > 0 ? orderedTestOnly.Count : (testReferencesScanned ? 0 : (int?)null));

        return new DeadCodeReport(
            Scope: effectiveScope,
            TotalEvaluated: totalEvaluated,
            EntryPointCount: entryPointCount,
            UnreferencedCount: ordered.Count,
            Truncated: ordered.Count > clampedMax,
            ActiveDetectors: detectors.Select(d => d.Name).Distinct(StringComparer.Ordinal).ToList(),
            Candidates: ordered.Take(clampedMax).ToList(),
            ReferencesFromTestsExcluded: refsFromTestsExcluded,
            ExcludedTestProjectCount: excludedTestsCount > 0 ? excludedTestsCount : null,
            Note: note,
            Profile: effectiveProfile,
            AcknowledgedCount: matchedAcks.Count > 0 ? matchedAcks.Count : null,
            Acknowledged: matchedAcks.Count > 0 ? matchedAcks.OrderBy(a => a.Symbol, StringComparer.Ordinal).ToList() : null,
            TestOnlyCount: reportedTestOnlyCount,
            TestOnlyCandidates: !includeTestOnly && orderedTestOnly.Count > 0 ? orderedTestOnly.Take(clampedMax).ToList() : null,
            TestReferencesScanned: testReferencesScanned ? true : null);
    }

    private static HashSet<string> FindDuplicateFullNamesAcrossProjects(List<CodeNode> nodes)
    {
        var firstProjectByFullName = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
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

    internal static string FormatDisambiguatedFullName(CodeNode node, IReadOnlySet<string> duplicateFullNames)
    {
        if (duplicateFullNames.Contains(node.FullName) &&
            !string.IsNullOrWhiteSpace(node.ProjectName) &&
            !node.FullName.StartsWith(node.ProjectName + "::", StringComparison.Ordinal))
        {
            return $"{node.ProjectName}::{node.FullName}";
        }
        return node.FullName;
    }

    private static (
        HashSet<string> InSolutionOnlyImpls,
        Dictionary<string, HashSet<string>> ContractToImpls,
        Dictionary<string, HashSet<string>> ImplToContracts,
        HashSet<string> DiRegisteredTypeIds) WireInSolutionContractToImplEdges(
        CodeGraph graph,
        List<CodeNode> methodNodes,
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string> reachableTypes,
        bool includeDiRegistrations)
    {
        var methodIdsByOwnerAndSig = new Dictionary<(string OwnerId, string Sig), List<string>>();
        var methodIdsByOwnerAndNormNameArity = new Dictionary<(string OwnerId, string NormName, int ParamCount), List<string>>();
        foreach (var m in methodNodes)
        {
            if (string.IsNullOrEmpty(m.ContainingTypeId)) continue;
            var sig = ExtractMethodSignatureSuffix(m);
            var sigKey = (m.ContainingTypeId, sig);
            if (!methodIdsByOwnerAndSig.TryGetValue(sigKey, out var sigList))
            {
                sigList = [];
                methodIdsByOwnerAndSig[sigKey] = sigList;
            }
            sigList.Add(m.Id);

            var (normName, paramCount) = ExtractNormalizedNameAndArity(sig);
            var nameArityKey = (m.ContainingTypeId, normName, paramCount);
            if (!methodIdsByOwnerAndNormNameArity.TryGetValue(nameArityKey, out var nameList))
            {
                nameList = [];
                methodIdsByOwnerAndNormNameArity[nameArityKey] = nameList;
            }
            nameList.Add(m.Id);
        }

        var typeNodes = graph.GetNodes(NodeKind.Type).ToList();
        var typeIdsByStrippedName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var t in typeNodes)
        {
            void IndexTypeKey(string key)
            {
                if (!typeIdsByStrippedName.TryGetValue(key, out var list))
                {
                    list = [];
                    typeIdsByStrippedName[key] = list;
                }
                if (!list.Contains(t.Id, StringComparer.Ordinal))
                {
                    list.Add(t.Id);
                }
            }

            IndexTypeKey(StripGenericArguments(t.Id));
            IndexTypeKey(StripGenericArguments(t.FullName));
        }

        // Collect direct contract edges per type, then close transitively so Derived : Base : IInterface
        // and Concrete : ISubInterface : IBaseInterface both propagate polymorphic dispatch.
        var directContractsByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var rawExternalContractsByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var t in typeNodes)
        {
            var direct = new HashSet<string>(StringComparer.Ordinal);
            var external = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in graph.GetOutgoing(t.Id))
            {
                if (e.Kind is DependencyKind.Implements or DependencyKind.Inherits)
                {
                    if (graph.FindNode(e.ToId) is not null)
                    {
                        direct.Add(e.ToId);
                    }
                    else
                    {
                        external.Add(e.ToId);
                    }
                }
            }
            foreach (var bt in EntryPointDetectors.SplitMetadataList(t, MetadataKeys.BaseTypes))
            {
                if (graph.FindNode(bt) is not null)
                {
                    direct.Add(bt);
                }
                else if (typeIdsByStrippedName.TryGetValue(StripGenericArguments(bt), out var resolvedIds))
                {
                    foreach (var rid in resolvedIds)
                    {
                        if (!string.Equals(rid, t.Id, StringComparison.Ordinal))
                        {
                            direct.Add(rid);
                        }
                    }
                }
                else
                {
                    external.Add(bt);
                }
            }
            if (direct.Count > 0) directContractsByType[t.Id] = direct;
            if (external.Count > 0) rawExternalContractsByType[t.Id] = external;
        }

        var contractsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var t in typeNodes)
        {
            if (!directContractsByType.ContainsKey(t.Id) && !rawExternalContractsByType.ContainsKey(t.Id))
            {
                continue;
            }

            var allContracts = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            if (directContractsByType.TryGetValue(t.Id, out var seed))
            {
                foreach (var c in seed)
                {
                    if (allContracts.Add(c)) queue.Enqueue(c);
                }
            }
            while (queue.Count > 0)
            {
                var curr = queue.Dequeue();
                if (directContractsByType.TryGetValue(curr, out var parents))
                {
                    foreach (var p in parents)
                    {
                        if (!string.Equals(p, t.Id, StringComparison.Ordinal) && allContracts.Add(p))
                        {
                            queue.Enqueue(p);
                        }
                    }
                }
            }
            if (rawExternalContractsByType.TryGetValue(t.Id, out var ext))
            {
                foreach (var e in ext) allContracts.Add(e);
            }
            if (allContracts.Count > 0)
            {
                contractsByType[t.Id] = [.. allContracts];
            }
        }

        var diRegisteredTypeIds = new HashSet<string>(StringComparer.Ordinal);
        if (includeDiRegistrations && graph.DiRegistrations.Count > 0)
        {
            foreach (var reg in graph.DiRegistrations)
            {
                diRegisteredTypeIds.Add(reg.ImplementationTypeId);
                if (typeIdsByStrippedName.TryGetValue(StripGenericArguments(reg.ImplementationTypeId), out var resolved))
                {
                    foreach (var id in resolved) diRegisteredTypeIds.Add(id);
                }
            }
        }

        bool IsReachableOrDiRegisteredType(string typeId) =>
            reachableTypes.Contains(typeId) || diRegisteredTypeIds.Contains(typeId);

        var contractToImpls = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var implToContracts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        void RecordContractPair(string contractMethodId, string implMethodId)
        {
            if (string.Equals(contractMethodId, implMethodId, StringComparison.Ordinal))
            {
                return;
            }
            if (!contractToImpls.TryGetValue(contractMethodId, out var impls))
            {
                impls = new HashSet<string>(StringComparer.Ordinal);
                contractToImpls[contractMethodId] = impls;
            }
            impls.Add(implMethodId);

            if (!implToContracts.TryGetValue(implMethodId, out var contracts))
            {
                contracts = new HashSet<string>(StringComparer.Ordinal);
                implToContracts[implMethodId] = contracts;
            }
            contracts.Add(contractMethodId);
        }

        void AddDispatchEdge(string contractMethodId, string implMethodId)
        {
            if (string.Equals(contractMethodId, implMethodId, StringComparison.Ordinal))
            {
                return;
            }
            if (!adjacency.TryGetValue(contractMethodId, out var targets))
            {
                targets = new HashSet<string>(StringComparer.Ordinal);
                adjacency[contractMethodId] = targets;
            }
            targets.Add(implMethodId);
        }

        // Propagate direct method-level override/implements edges (implMethod -> baseOrInterfaceMethod)
        // in reverse so reachable base/interface methods dispatch to overrides on reachable/DI types.
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind is not (DependencyKind.Inherits or DependencyKind.Implements))
            {
                continue;
            }
            var fromNode = graph.FindNode(edge.FromId);
            var toNode = graph.FindNode(edge.ToId);
            if (fromNode is { Kind: NodeKind.Method, ContainingTypeId: not null } &&
                toNode is { Kind: NodeKind.Method })
            {
                RecordContractPair(toNode.Id, fromNode.Id);
                if (IsReachableOrDiRegisteredType(fromNode.ContainingTypeId))
                {
                    AddDispatchEdge(toNode.Id, fromNode.Id);
                }
            }
        }

        // Track methods whose ONLY interface/override contracts exist inside this solution graph.
        // External framework contracts (IDisposable, object.ToString, IHostedService, etc.) are NOT in the graph,
        // so methods implementing/overriding external contracts stay automatic entry points.
        var inSolutionOnlyImpls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in methodNodes)
        {
            if (string.IsNullOrEmpty(m.ContainingTypeId)) continue;
            var methodKind = m.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind);
            if (methodKind is "Constructor" or "StaticConstructor" ||
                string.Equals(m.Name, ".ctor", StringComparison.Ordinal) ||
                string.Equals(m.Name, ".cctor", StringComparison.Ordinal))
            {
                continue;
            }
            if (!contractsByType.TryGetValue(m.ContainingTypeId, out var contracts)) continue;

            var isImplOrOverride = EntryPointDetectors.HasMetadataFlag(m, MetadataKeys.ImplementsInterface) ||
                                   EntryPointDetectors.HasMetadataFlag(m, MetadataKeys.IsOverride);
            var sig = ExtractMethodSignatureSuffix(m);
            var isExplicitInterfaceImpl = IsExplicitInterfaceSignature(sig);
            if (!isImplOrOverride && !isExplicitInterfaceImpl &&
                (m.Accessibility == AccessibilityKind.Private || m.IsStatic))
            {
                continue;
            }

            var explicitExternal = m.Metadata?.GetValueOrDefault(MetadataKeys.ImplementsExternalContract);
            var hasExternalContract = string.Equals(explicitExternal, "true", StringComparison.OrdinalIgnoreCase);
            var hasExplicitExternalFlag = explicitExternal is not null;
            var matchedContractMethods = new List<string>();
            foreach (var contractTypeId in contracts)
            {
                if (graph.FindNode(contractTypeId) is null)
                {
                    if (!hasExplicitExternalFlag && !contractTypeId.Equals("System.Object", StringComparison.Ordinal))
                    {
                        hasExternalContract = true;
                    }
                    continue;
                }

                if (methodIdsByOwnerAndSig.TryGetValue((contractTypeId, sig), out var exactMatches))
                {
                    matchedContractMethods.AddRange(exactMatches);
                }
                else
                {
                    var (mNormName, mParamCount) = ExtractNormalizedNameAndArity(sig);
                    if (methodIdsByOwnerAndNormNameArity.TryGetValue((contractTypeId, mNormName, mParamCount), out var nameMatches))
                    {
                        matchedContractMethods.AddRange(nameMatches);
                    }
                }
            }

            if (matchedContractMethods.Count > 0)
            {
                foreach (var contractMethodId in matchedContractMethods)
                {
                    RecordContractPair(contractMethodId, m.Id);
                    // Only propagate polymorphic contract calls into implementations whose owning type is reachable or DI-registered;
                    // methods on dead/uninstantiated types stay dead even if they implement a live interface method.
                    if (IsReachableOrDiRegisteredType(m.ContainingTypeId))
                    {
                        AddDispatchEdge(contractMethodId, m.Id);
                    }
                }

                if (isImplOrOverride && !hasExternalContract)
                {
                    inSolutionOnlyImpls.Add(m.Id);
                }
            }
        }

        return (inSolutionOnlyImpls, contractToImpls, implToContracts, diRegisteredTypeIds);
    }

    private static void PropagateLiveContractReachability(
        List<CodeNode> methodNodes,
        Dictionary<string, CodeNode> methodById,
        HashSet<string> reachable,
        HashSet<string> entryPoints,
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string> reachableTypes,
        HashSet<string> diRegisteredTypeIds,
        Dictionary<string, HashSet<string>> contractToImpls,
        Dictionary<string, HashSet<string>> implToContracts,
        HashSet<string>? acknowledgedRoots = null)
    {
        if (contractToImpls.Count == 0 && implToContracts.Count == 0)
        {
            return;
        }

        var incomingByTarget = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (fromId, targets) in adjacency)
        {
            foreach (var target in targets)
            {
                if (!incomingByTarget.TryGetValue(target, out var callers))
                {
                    callers = [];
                    incomingByTarget[target] = callers;
                }
                callers.Add(fromId);
            }
        }

        var liveOwners = new HashSet<string>(reachableTypes, StringComparer.Ordinal);
        liveOwners.UnionWith(diRegisteredTypeIds);

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var m in methodNodes)
            {
                if (m.ContainingTypeId is not null && reachable.Contains(m.Id))
                {
                    liveOwners.Add(m.ContainingTypeId);
                }
            }

            var newlySeeded = new HashSet<string>(StringComparer.Ordinal);

            // Concrete -> contract: when an implementation/override is invoked directly from live code,
            // mark the corresponding interface/base declaration reachable so it is not falsely flagged dead.
            foreach (var (implId, contracts) in implToContracts)
            {
                if (!reachable.Contains(implId)) continue;
                var invokedDirectly = entryPoints.Contains(implId) ||
                    (acknowledgedRoots is not null && acknowledgedRoots.Contains(implId)) ||
                    (incomingByTarget.TryGetValue(implId, out var callers) &&
                     callers.Any(c => reachable.Contains(c) && !contracts.Contains(c)));
                if (!invokedDirectly) continue;

                foreach (var contractId in contracts)
                {
                    if (!reachable.Contains(contractId))
                    {
                        newlySeeded.Add(contractId);
                    }
                }
            }

            // Contract -> concrete: when an interface/base method is reachable AND the implementing type is live
            // (reachable at type-scope, DI-registered, or has any reachable method), dispatch to its implementation.
            foreach (var (contractId, impls) in contractToImpls)
            {
                if (!reachable.Contains(contractId)) continue;
                foreach (var implId in impls)
                {
                    if (reachable.Contains(implId)) continue;
                    if (methodById.TryGetValue(implId, out var implNode) &&
                        implNode.ContainingTypeId is not null &&
                        liveOwners.Contains(implNode.ContainingTypeId))
                    {
                        newlySeeded.Add(implId);
                    }
                }
            }

            if (newlySeeded.Count > 0)
            {
                foreach (var id in RunReachabilityBfs(newlySeeded, adjacency))
                {
                    if (reachable.Add(id))
                    {
                        changed = true;
                    }
                }
            }
        }
    }

    private static void PropagateTestOnlyContractReachability(
        HashSet<string> testOnlyReachable,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        Dictionary<string, HashSet<string>> adjacency,
        Dictionary<string, HashSet<string>> contractToImpls,
        Dictionary<string, HashSet<string>> implToContracts)
    {
        if (contractToImpls.Count == 0 && implToContracts.Count == 0)
        {
            return;
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            var newlyTestOnly = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in testOnlyReachable)
            {
                if (implToContracts.TryGetValue(id, out var contracts))
                {
                    foreach (var contractId in contracts)
                    {
                        if (!reachable.Contains(contractId) &&
                            !skippedImplicitConstructors.Contains(contractId) &&
                            !testOnlyReachable.Contains(contractId))
                        {
                            newlyTestOnly.Add(contractId);
                        }
                    }
                }

                if (contractToImpls.TryGetValue(id, out var impls))
                {
                    foreach (var implId in impls)
                    {
                        if (!reachable.Contains(implId) &&
                            !skippedImplicitConstructors.Contains(implId) &&
                            !testOnlyReachable.Contains(implId))
                        {
                            newlyTestOnly.Add(implId);
                        }
                    }
                }
            }

            if (newlyTestOnly.Count > 0)
            {
                foreach (var reachedId in RunReachabilityBfs(newlyTestOnly, adjacency))
                {
                    if (!reachable.Contains(reachedId) &&
                        !skippedImplicitConstructors.Contains(reachedId) &&
                        testOnlyReachable.Add(reachedId))
                    {
                        changed = true;
                    }
                }
            }
        }
    }

    private static bool IsExplicitInterfaceSignature(string sigSuffix)
    {
        var openParen = sigSuffix.IndexOf('(');
        var namePart = openParen >= 0 ? sigSuffix[..openParen] : sigSuffix;
        var angleDepth = 0;
        for (var i = 0; i < namePart.Length; i++)
        {
            if (namePart[i] == '<') angleDepth++;
            else if (namePart[i] == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (namePart[i] == '.' && angleDepth == 0) return true;
        }
        return false;
    }

    private static string StripGenericArguments(string typeName)
    {
        var lt = typeName.IndexOf('<');
        return lt > 0 ? typeName[..lt] : typeName;
    }

    private static bool IsReachableMethodEntryPoint(
        CodeNode node,
        CodeGraph graph,
        HashSet<string> reachableTypes,
        HashSet<string> inSolutionContractImplMethodIds)
    {
        if (EntryPointDetectors.SplitMetadataList(node, MetadataKeys.CalledFromMemberBodyBy).Any(reachableTypes.Contains))
        {
            return true;
        }

        if (node.ContainingTypeId is null || !reachableTypes.Contains(node.ContainingTypeId))
        {
            return false;
        }

        var isContractImpl = EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsOverride) ||
                             EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.ImplementsInterface);
        if ((isContractImpl && !inSolutionContractImplMethodIds.Contains(node.Id)) ||
            EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.CalledFromMemberBody) ||
            EntryPointDetectors.HasMetadataFlag(node, "referencedByDebuggerDisplay") ||
            EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsXamlEventHandler) ||
            EntryPointDetectors.HasMetadataFlag(node, "isDelegateInvoke") ||
            node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "StaticConstructor" ||
            string.Equals(node.Name, ".cctor", StringComparison.Ordinal))
        {
            return true;
        }

        if (node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor")
        {
            // Parameterless constructors on reachable types (default/empty, serializer/EF, or private factory/union guards)
            // are not actionable dead code.
            if (node.ConstructorParameterCount == 0 ||
                EntryPointDetectors.HasMetadataFlag(node, "isEmptyConstructor") ||
                EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsCompilerSynthesizedCtor))
            {
                return true;
            }

            // Primary/public constructors of reachable records and pure data/DTO types are commonly invoked via
            // JSON/config/ORM deserialization rather than direct `new` calls.
            var containingType = graph.FindNode(node.ContainingTypeId);
            if (containingType is not null &&
                (containingType.TypeKind == TypeKind.Record || EntryPointDetectors.HasMetadataFlag(containingType, MetadataKeys.IsDataType)) &&
                (EntryPointDetectors.HasMetadataFlag(node, "isPrimaryConstructor") ||
                 (containingType.TypeKind != TypeKind.Record && node.Accessibility == AccessibilityKind.Public)))
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractMethodSignatureSuffix(CodeNode method)
    {
        if (method.ContainingTypeId is { Length: > 0 } owner)
        {
            if (method.FullName.StartsWith(owner + ".", StringComparison.Ordinal))
            {
                return method.FullName[(owner.Length + 1)..];
            }
            if (method.Id.StartsWith(owner + ".", StringComparison.Ordinal))
            {
                return method.Id[(owner.Length + 1)..];
            }
            var sep = owner.IndexOf("::", StringComparison.Ordinal);
            if (sep >= 0 && sep + 2 < owner.Length)
            {
                var unprefixedOwner = owner[(sep + 2)..];
                if (method.FullName.StartsWith(unprefixedOwner + ".", StringComparison.Ordinal))
                {
                    return method.FullName[(unprefixedOwner.Length + 1)..];
                }
            }
        }
        return method.Name;
    }

    private static (string NormName, int ParamCount) ExtractNormalizedNameAndArity(string sigSuffix)
    {
        var openParen = sigSuffix.IndexOf('(');
        var namePart = openParen >= 0 ? sigSuffix[..openParen] : sigSuffix;
        var closeParen = openParen >= 0 ? sigSuffix.LastIndexOf(')') : -1;

        var paramCount = 0;
        if (openParen >= 0 && closeParen > openParen + 1)
        {
            var inner = sigSuffix.AsSpan(openParen + 1, closeParen - openParen - 1).Trim();
            if (inner.Length > 0)
            {
                paramCount = 1;
                var depth = 0;
                foreach (var ch in inner)
                {
                    if (ch is '<' or '(' or '[') depth++;
                    else if (ch is '>' or ')' or ']') depth = Math.Max(0, depth - 1);
                    else if (ch == ',' && depth == 0) paramCount++;
                }
            }
        }

        // Strip explicit interface qualification (e.g. "IAddable<T>.op_Addition" -> "op_Addition")
        var lastDot = -1;
        var angleDepth = 0;
        for (var i = 0; i < namePart.Length; i++)
        {
            if (namePart[i] == '<') angleDepth++;
            else if (namePart[i] == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (namePart[i] == '.' && angleDepth == 0) lastDot = i;
        }
        var simple = lastDot >= 0 ? namePart[(lastDot + 1)..] : namePart;
        var lt = simple.IndexOf('<');
        if (lt > 0) simple = simple[..lt];
        return (simple, paramCount);
    }

    private static DeadCodeAcknowledgement? FindMatchingAcknowledgement(
        CodeNode node,
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged)
    {
        if (acknowledged is null || acknowledged.Count == 0)
        {
            return null;
        }

        foreach (var ack in acknowledged)
        {
            if (string.IsNullOrWhiteSpace(ack.Symbol)) continue;
            if (string.Equals(node.Id, ack.Symbol, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(node.FullName, ack.Symbol, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(node.Name, ack.Symbol, StringComparison.OrdinalIgnoreCase) ||
                GlobMatcher.IsMatch(node.FullName, ack.Symbol))
            {
                return ack;
            }
        }

        return null;
    }

    private static (string EffectiveProfile, bool TreatPublicApiAsEntryPoint, bool IncludeDiRegistrations, bool TreatReusableLibraryPublicApiAsEntryPoint) ResolveProfile(
        CodeGraph graph,
        string? profile,
        bool treatPublicApiFallback)
    {
        if (string.IsNullOrWhiteSpace(profile))
        {
            return (treatPublicApiFallback ? "lib" : "app", treatPublicApiFallback, true, false);
        }

        var normalized = profile.Trim().ToLowerInvariant();
        if (normalized == "app")
        {
            return ("app", false, true, false);
        }

        if (normalized == "lib" || normalized == "library")
        {
            return ("lib", true, true, false);
        }

        if (normalized == "strict")
        {
            return ("strict", false, false, false);
        }

        if (normalized != "auto")
        {
            throw new ArgumentException($"Unknown dead_code profile '{profile}'. Supported profiles: 'auto', 'app', 'lib', 'strict'.");
        }

        // "auto": treat a solution as "app" when it has a production executable project (excluding
        // test/playground/sample/benchmark harnesses that live alongside reusable class libraries),
        // while still exempting public APIs of reusable libraries inside hybrid solutions.
        // Multi-package reusable library suites whose only EXE(s) are companion CLI tools
        // (<PackAsTool>true</PackAsTool> or *.Tool/*.Tools) resolve to "lib" (PublicLibraryApi still
        // skips ConsoleApplication EXEs, so dead code in the companion tool itself is still detected).
        var projectNodes = graph.GetNodes(NodeKind.Project).ToList();
        var nonAuxProjects = projectNodes.Where(p => !IsAuxiliaryExecutableProject(p)).ToList();
        var exeProjects = nonAuxProjects.Where(IsExecutableProjectNode).ToList();
        var hasExecutableProject = exeProjects.Count > 0;

        if (hasExecutableProject && exeProjects.All(IsCompanionToolProjectNode))
        {
            var reusableLibCount = nonAuxProjects.Count(p =>
                !IsExecutableProjectNode(p) &&
                EntryPointDetectors.HasMetadataFlag(p, MetadataKeys.IsReusableLibrary));
            if (reusableLibCount > 0 && reusableLibCount * 2 >= nonAuxProjects.Count)
            {
                return ("lib", true, true, false);
            }
        }

        if (!hasExecutableProject && projectNodes.Count == 0)
        {
            hasExecutableProject = graph.GetNodes(NodeKind.Type).Any(t =>
                EntryPointDetectors.HasMetadataFlag(t, MetadataKeys.IsEntryPointMain) ||
                (t.Metadata is not null &&
                 t.Metadata.TryGetValue(MetadataKeys.OutputKind, out var ok) &&
                 (ok.Equals("ConsoleApplication", StringComparison.OrdinalIgnoreCase) ||
                  ok.Equals("WindowsApplication", StringComparison.OrdinalIgnoreCase))));
        }

        return hasExecutableProject
            ? ("app", false, true, true)
            : ("lib", true, true, false);
    }

    private static bool IsExecutableProjectNode(CodeNode projectNode) =>
        projectNode.Metadata is not null &&
        projectNode.Metadata.TryGetValue(MetadataKeys.OutputKind, out var ok) &&
        (ok.Equals("ConsoleApplication", StringComparison.OrdinalIgnoreCase) ||
         ok.Equals("WindowsApplication", StringComparison.OrdinalIgnoreCase));

    private static bool IsCompanionToolProjectNode(CodeNode projectNode) =>
        EntryPointDetectors.HasMetadataFlag(projectNode, MetadataKeys.IsPackAsTool) ||
        projectNode.Name.EndsWith(".Tool", StringComparison.OrdinalIgnoreCase) ||
        projectNode.Name.EndsWith(".Tools", StringComparison.OrdinalIgnoreCase) ||
        projectNode.Name.Equals("Tool", StringComparison.OrdinalIgnoreCase) ||
        projectNode.Name.Equals("Tools", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuxiliaryExecutableProject(CodeNode projectNode)
    {
        if (EntryPointDetectors.HasMetadataFlag(projectNode, MetadataKeys.IsTestProject) ||
            EntryPointDetectors.HasMetadataFlag(projectNode, MetadataKeys.IsTestSupportProject))
        {
            return true;
        }

        var relPath = (projectNode.Location?.FilePath ?? string.Empty).Replace('\\', '/');
        if (relPath.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
            relPath.StartsWith("test/", StringComparison.OrdinalIgnoreCase) ||
            relPath.StartsWith("samples/", StringComparison.OrdinalIgnoreCase) ||
            relPath.StartsWith("examples/", StringComparison.OrdinalIgnoreCase) ||
            relPath.StartsWith("benchmarks/", StringComparison.OrdinalIgnoreCase) ||
            relPath.StartsWith("benchmark/", StringComparison.OrdinalIgnoreCase) ||
            relPath.StartsWith("tools/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/tests/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/samples/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/examples/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/benchmarks/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/benchmark/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/tools/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var name = projectNode.Name;
        return name.Equals("Benchmarks", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Benchmark", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Samples", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Sample", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Examples", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Example", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("Playground", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Sample.", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Samples.", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Example.", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Examples.", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Playground", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Demo", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Sample", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Samples", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Example", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Examples", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Benchmark", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".Benchmarks", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> ComputeReachableSet(
        CodeGraph graph,
        NodeKind scope,
        IReadOnlyList<IEntryPointDetector> detectors,
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null,
        IReadOnlyList<string>? excludePatterns = null)
    {
        var nodes = graph.GetNodes(scope).ToList();
        var adjacency = graph.BuildAdjacency(scope);
        var seeds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in nodes)
        {
            if (IsDetectedEntryPoint(detectors, node, graph))
            {
                seeds.Add(node.Id);
                continue;
            }

            if (acknowledged is { Count: > 0 } &&
                !(excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludePatterns)) &&
                FindMatchingAcknowledgement(node, acknowledged) is not null)
            {
                seeds.Add(node.Id);
            }
        }

        return RunReachabilityBfs(seeds, adjacency);
    }

    private static bool IsDetectedEntryPoint(
        IReadOnlyList<IEntryPointDetector> detectors,
        CodeNode node,
        CodeGraph graph)
    {
        foreach (var detector in detectors)
        {
            try
            {
                if (detector.IsEntryPoint(node, graph))
                {
                    return true;
                }
            }
            catch
            {
                // Isolate buggy plugin entry-point detectors so built-in analysis continues.
            }
        }

        return false;
    }

    private static HashSet<string> RunReachabilityBfs(
        HashSet<string> seeds,
        Dictionary<string, HashSet<string>> adjacency)
    {
        var visited = new HashSet<string>(seeds, StringComparer.Ordinal);
        var queue = new Queue<string>(seeds);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!adjacency.TryGetValue(current, out var neighbors))
            {
                continue;
            }

            foreach (var next in neighbors)
            {
                if (visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return visited;
    }

    private static readonly Dictionary<string, string> PairedOperators = new(StringComparer.Ordinal)
    {
        ["operator =="] = "operator !=",
        ["operator !="] = "operator ==",
        ["op_Equality"] = "op_Inequality",
        ["op_Inequality"] = "op_Equality",
        ["operator <"] = "operator >",
        ["operator >"] = "operator <",
        ["op_LessThan"] = "op_GreaterThan",
        ["op_GreaterThan"] = "op_LessThan",
        ["operator <="] = "operator >=",
        ["operator >="] = "operator <=",
        ["op_LessThanOrEqual"] = "op_GreaterThanOrEqual",
        ["op_GreaterThanOrEqual"] = "op_LessThanOrEqual",
        ["operator true"] = "operator false",
        ["operator false"] = "operator true",
        ["op_True"] = "op_False",
        ["op_False"] = "op_True"
    };

    private static void PropagatePairedOperators(
        List<CodeNode> methodNodes,
        HashSet<string> reachable,
        Dictionary<string, HashSet<string>> adjacency)
    {
        var reachablePairs = new HashSet<(string OwnerId, string OpName, string Params)>();
        foreach (var m in methodNodes)
        {
            if (m.ContainingTypeId is null || !reachable.Contains(m.Id)) continue;
            if (!PairedOperators.ContainsKey(m.Name)) continue;
            var paramList = ExtractParameterList(m.FullName);
            reachablePairs.Add((m.ContainingTypeId, m.Name, paramList));
        }

        if (reachablePairs.Count == 0) return;

        var newlySeeded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in methodNodes)
        {
            if (m.ContainingTypeId is null || reachable.Contains(m.Id)) continue;
            if (!PairedOperators.TryGetValue(m.Name, out var counterpart)) continue;
            var paramList = ExtractParameterList(m.FullName);
            if (reachablePairs.Contains((m.ContainingTypeId, counterpart, paramList)))
            {
                newlySeeded.Add(m.Id);
            }
        }

        if (newlySeeded.Count > 0)
        {
            foreach (var id in RunReachabilityBfs(newlySeeded, adjacency))
            {
                reachable.Add(id);
            }
        }
    }

    private static string ExtractParameterList(string fullName)
    {
        var openParen = fullName.LastIndexOf('(');
        return openParen >= 0 ? fullName[openParen..] : string.Empty;
    }
}

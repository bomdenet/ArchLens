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
        var (effectiveScope, detectors, effectiveProfile, includeDiRegistrations) = ResolveAnalysisOptions(
            graph,
            scope,
            treatPublicApiAsEntryPoint,
            overrideDetectors,
            treatPublicApiOverride,
            profile);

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
        CollectEntryPoints(
            nodes,
            graph,
            detectors,
            effectiveScope,
            reachableTypes,
            inSolutionContractImplMethodIds,
            entryPoints,
            skippedImplicitConstructors);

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

        var matchedAcks = ApplyAcknowledgements(
            nodes,
            reachable,
            skippedImplicitConstructors,
            acknowledged,
            excludePatterns,
            filterPattern,
            effectiveScope,
            methodById,
            entryPoints,
            adjacency,
            reachableTypes,
            diRegisteredTypeIds,
            contractToImpls,
            implToContracts);

        if (effectiveScope == NodeKind.Method)
        {
            PropagatePairedOperators(nodes, reachable, adjacency);
        }

        var testReferencesScanned = WasTestReferencesScanned(graph);

        var directTestOnlyRoots = new HashSet<string>(StringComparer.Ordinal);
        CollectDirectTestOnlyRoots(nodes, reachable, skippedImplicitConstructors, excludePatterns, directTestOnlyRoots);

        var testOnlyReachable = ComputeTestOnlyReachable(directTestOnlyRoots, adjacency);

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
        var unreachableIncomingCounts = ComputeUnreachableIncomingCounts(adjacency, reachable, skippedImplicitConstructors);

        var (candidates, testOnlyCandidates, testOnlyInCandidatesCount) = BuildCandidates(
            nodes,
            reachable,
            skippedImplicitConstructors,
            filterPattern,
            excludePatterns,
            duplicateFullNames,
            testOnlyReachable,
            directTestOnlyRoots,
            unreachableIncomingCounts,
            includeTestOnly);

        var ordered = OrderCandidates(candidates);
        var orderedTestOnly = OrderCandidates(testOnlyCandidates);

        var clampedMax = Math.Max(1, maxItems);
        var (totalEvaluated, entryPointCount) = ComputeEvaluationCounts(nodes, filterPattern, excludePatterns, entryPoints);

        var excludedTestsCount = graph.ExcludedTestProjectCount;
        var refsFromTestsExcluded = testsExcluded ?? (excludedTestsCount > 0 ? true : (bool?)null);
        var noteParts = new List<string>();
        AppendTestExclusionNotes(
            excludedTestsCount,
            refsFromTestsExcluded,
            testReferencesScanned,
            includeTestOnly,
            orderedTestOnly.Count,
            testOnlyInCandidatesCount,
            noteParts);

        if (ShouldWarnAutoAppProfile(effectiveProfile, profile, totalEvaluated, ordered.Count, graph))
        {
            noteParts.Add("High unreferenced ratio under auto-selected 'app' profile; if this is primarily a class-library solution, try profile='lib'.");
        }

        if (IsIlBackend(graph))
        {
            noteParts.Add("IL backend does not extract DI registrations, Minimal API handlers, XAML/Razor handlers, or reflection targets; dead-code candidates under IL may include live framework-invoked symbols (use --backend roslyn for authoritative dead-code analysis).");
        }

        var note = noteParts.Count > 0 ? string.Join(" ", noteParts) : null;
        var reportedTestOnlyCount = ComputeReportedTestOnlyCount(
            includeTestOnly,
            testOnlyInCandidatesCount,
            orderedTestOnly.Count,
            testReferencesScanned);

        return BuildReport(
            effectiveScope,
            totalEvaluated,
            entryPointCount,
            ordered,
            clampedMax,
            detectors,
            refsFromTestsExcluded,
            excludedTestsCount,
            note,
            effectiveProfile,
            matchedAcks,
            reportedTestOnlyCount,
            includeTestOnly,
            orderedTestOnly,
            testReferencesScanned);
    }

    private (NodeKind EffectiveScope, List<IEntryPointDetector> Detectors, string EffectiveProfile, bool IncludeDiRegistrations)
        ResolveAnalysisOptions(
            CodeGraph graph,
            NodeKind scope,
            bool treatPublicApiAsEntryPoint,
            IEnumerable<IEntryPointDetector>? overrideDetectors,
            bool? treatPublicApiOverride,
            string? profile)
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
        return (effectiveScope, detectors, effectiveProfile, includeDiRegistrations);
    }

    private static void CollectEntryPoints(
        List<CodeNode> nodes,
        CodeGraph graph,
        IReadOnlyList<IEntryPointDetector> detectors,
        NodeKind effectiveScope,
        HashSet<string>? reachableTypes,
        HashSet<string>? inSolutionContractImplMethodIds,
        HashSet<string> entryPoints,
        HashSet<string> skippedImplicitConstructors)
    {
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
    }

    private static List<DeadCodeAcknowledgement> ApplyAcknowledgements(
        List<CodeNode> nodes,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged,
        IReadOnlyList<string>? excludePatterns,
        string? filterPattern,
        NodeKind effectiveScope,
        Dictionary<string, CodeNode>? methodById,
        HashSet<string> entryPoints,
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string>? reachableTypes,
        HashSet<string>? diRegisteredTypeIds,
        Dictionary<string, HashSet<string>>? contractToImpls,
        Dictionary<string, HashSet<string>>? implToContracts)
    {
        var matchedAcks = new List<DeadCodeAcknowledgement>();
        if (acknowledged is not { Count: > 0 })
        {
            return matchedAcks;
        }

        var acknowledgedRoots = new HashSet<string>(StringComparer.Ordinal);
        CollectAcknowledgedRoots(
            nodes,
            reachable,
            skippedImplicitConstructors,
            acknowledged,
            excludePatterns,
            filterPattern,
            acknowledgedRoots,
            matchedAcks);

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

        return matchedAcks;
    }

    private static void CollectAcknowledgedRoots(
        List<CodeNode> nodes,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        IReadOnlyList<DeadCodeAcknowledgement> acknowledged,
        IReadOnlyList<string>? excludePatterns,
        string? filterPattern,
        HashSet<string> acknowledgedRoots,
        List<DeadCodeAcknowledgement> matchedAcks)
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
    }

    private static bool WasTestReferencesScanned(CodeGraph graph) =>
        graph.Nodes.Any(n =>
            EntryPointDetectors.HasMetadataFlag(n, MetadataKeys.TestReferencesScanned) ||
            EntryPointDetectors.HasMetadataFlag(n, MetadataKeys.ReferencedByTests));

    private static void CollectDirectTestOnlyRoots(
        List<CodeNode> nodes,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        IReadOnlyList<string>? excludePatterns,
        HashSet<string> directTestOnlyRoots)
    {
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
            if (EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.ReferencedByTests))
            {
                directTestOnlyRoots.Add(node.Id);
            }
        }
    }

    private static HashSet<string> ComputeTestOnlyReachable(
        HashSet<string> directTestOnlyRoots,
        Dictionary<string, HashSet<string>> adjacency)
    {
        if (directTestOnlyRoots.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
        return RunReachabilityBfs(directTestOnlyRoots, adjacency);
    }

    private static Dictionary<string, int> ComputeUnreachableIncomingCounts(
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors)
    {
        var unreachableIncomingCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (fromId, targets) in adjacency)
        {
            if (reachable.Contains(fromId) || skippedImplicitConstructors.Contains(fromId)) continue;
            foreach (var target in targets)
            {
                unreachableIncomingCounts[target] = unreachableIncomingCounts.GetValueOrDefault(target, 0) + 1;
            }
        }
        return unreachableIncomingCounts;
    }

    private static (
        List<DeadCodeCandidate> Candidates,
        List<DeadCodeCandidate> TestOnlyCandidates,
        int TestOnlyInCandidatesCount)
        BuildCandidates(
            List<CodeNode> nodes,
            HashSet<string> reachable,
            HashSet<string> skippedImplicitConstructors,
            string? filterPattern,
            IReadOnlyList<string>? excludePatterns,
            HashSet<string> duplicateFullNames,
            HashSet<string> testOnlyReachable,
            HashSet<string> directTestOnlyRoots,
            Dictionary<string, int> unreachableIncomingCounts,
            bool includeTestOnly)
    {
        var candidates = new List<DeadCodeCandidate>();
        var testOnlyCandidates = new List<DeadCodeCandidate>();
        var testOnlyInCandidatesCount = 0;
        foreach (var node in nodes)
        {
            ClassifyCandidateNode(
                node,
                reachable,
                skippedImplicitConstructors,
                filterPattern,
                excludePatterns,
                duplicateFullNames,
                testOnlyReachable,
                directTestOnlyRoots,
                unreachableIncomingCounts,
                includeTestOnly,
                candidates,
                testOnlyCandidates,
                ref testOnlyInCandidatesCount);
        }
        return (candidates, testOnlyCandidates, testOnlyInCandidatesCount);
    }

    private static void ClassifyCandidateNode(
        CodeNode node,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        string? filterPattern,
        IReadOnlyList<string>? excludePatterns,
        HashSet<string> duplicateFullNames,
        HashSet<string> testOnlyReachable,
        HashSet<string> directTestOnlyRoots,
        Dictionary<string, int> unreachableIncomingCounts,
        bool includeTestOnly,
        List<DeadCodeCandidate> candidates,
        List<DeadCodeCandidate> testOnlyCandidates,
        ref int testOnlyInCandidatesCount)
    {
        if (reachable.Contains(node.Id) || skippedImplicitConstructors.Contains(node.Id))
        {
            return;
        }

        if (!GlobMatcher.IsMatch(node.FullName, filterPattern))
        {
            return;
        }

        if (excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(node.FullName, excludePatterns))
        {
            return;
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
            return;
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

    private static List<DeadCodeCandidate> OrderCandidates(List<DeadCodeCandidate> candidates) =>
        candidates
            .OrderBy(c => c.ProjectName, StringComparer.Ordinal)
            .ThenBy(c => c.FullName, StringComparer.Ordinal)
            .ToList();

    private static (int TotalEvaluated, int EntryPointCount) ComputeEvaluationCounts(
        List<CodeNode> nodes,
        string? filterPattern,
        IReadOnlyList<string>? excludePatterns,
        HashSet<string> entryPoints)
    {
        var hasFilter = !string.IsNullOrWhiteSpace(filterPattern);
        var hasExcludes = excludePatterns is { Count: > 0 };
        var scoped = hasFilter || hasExcludes;
        var totalEvaluated = scoped
            ? nodes.Count(n => IsInEvaluationScope(n, hasFilter, filterPattern, hasExcludes, excludePatterns))
            : nodes.Count;
        var entryPointCount = scoped
            ? nodes.Count(n => entryPoints.Contains(n.Id) &&
                               IsInEvaluationScope(n, hasFilter, filterPattern, hasExcludes, excludePatterns))
            : entryPoints.Count;
        return (totalEvaluated, entryPointCount);
    }

    private static bool IsInEvaluationScope(
        CodeNode node,
        bool hasFilter,
        string? filterPattern,
        bool hasExcludes,
        IReadOnlyList<string>? excludePatterns) =>
        (!hasFilter || GlobMatcher.IsMatch(node.FullName, filterPattern)) &&
        (!hasExcludes || !GlobMatcher.MatchesAny(node.FullName, excludePatterns!));

    private static void AppendTestExclusionNotes(
        int excludedTestsCount,
        bool? refsFromTestsExcluded,
        bool testReferencesScanned,
        bool includeTestOnly,
        int orderedTestOnlyCount,
        int testOnlyInCandidatesCount,
        List<string> noteParts)
    {
        if (refsFromTestsExcluded == true && excludedTestsCount > 0)
        {
            if (testReferencesScanned)
            {
                if (!includeTestOnly && orderedTestOnlyCount > 0)
                {
                    noteParts.Add($"{excludedTestsCount} test project(s) excluded; {orderedTestOnlyCount} symbol(s) referenced only by tests were separated into testOnlyCandidates.");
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
        else if (!includeTestOnly && orderedTestOnlyCount > 0)
        {
            noteParts.Add($"{orderedTestOnlyCount} symbol(s) referenced only by tests were separated into testOnlyCandidates.");
        }
    }

    private static bool ShouldWarnAutoAppProfile(
        string effectiveProfile,
        string? profile,
        int totalEvaluated,
        int orderedCount,
        CodeGraph graph)
    {
        if (!string.Equals(effectiveProfile, "app", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(profile, "auto", StringComparison.OrdinalIgnoreCase)) return false;
        if (totalEvaluated < 20) return false;
        if (orderedCount <= totalEvaluated * 0.4) return false;
        return graph.GetNodes(NodeKind.Project).Any(IsDynamicLibraryProject);
    }

    private static bool IsDynamicLibraryProject(CodeNode project) =>
        project.Metadata?.GetValueOrDefault(MetadataKeys.OutputKind)?.Equals("DynamicallyLinkedLibrary", StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsIlBackend(CodeGraph graph) =>
        string.Equals(graph.LoadStatus?.Backend, "il", StringComparison.OrdinalIgnoreCase);

    private static int? ComputeReportedTestOnlyCount(
        bool includeTestOnly,
        int testOnlyInCandidatesCount,
        int orderedTestOnlyCount,
        bool testReferencesScanned)
    {
        if (includeTestOnly)
        {
            if (testOnlyInCandidatesCount > 0)
            {
                return testOnlyInCandidatesCount;
            }
            return testReferencesScanned ? 0 : null;
        }
        if (orderedTestOnlyCount > 0)
        {
            return orderedTestOnlyCount;
        }
        return testReferencesScanned ? 0 : null;
    }

    private static DeadCodeReport BuildReport(
        NodeKind effectiveScope,
        int totalEvaluated,
        int entryPointCount,
        List<DeadCodeCandidate> ordered,
        int clampedMax,
        IReadOnlyList<IEntryPointDetector> detectors,
        bool? refsFromTestsExcluded,
        int excludedTestsCount,
        string? note,
        string effectiveProfile,
        List<DeadCodeAcknowledgement> matchedAcks,
        int? reportedTestOnlyCount,
        bool includeTestOnly,
        List<DeadCodeCandidate> orderedTestOnly,
        bool testReferencesScanned) =>
        new(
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
        var (methodIdsByOwnerAndSig, methodIdsByOwnerAndNormNameArity) = BuildMethodSignatureIndexes(methodNodes);
        var typeNodes = graph.GetNodes(NodeKind.Type).ToList();
        var typeIdsByStrippedName = BuildTypeIdsByStrippedName(typeNodes);

        // Collect direct contract edges per type, then close transitively so Derived : Base : IInterface
        // and Concrete : ISubInterface : IBaseInterface both propagate polymorphic dispatch.
        var (directContractsByType, rawExternalContractsByType) =
            CollectDirectContractEdges(graph, typeNodes, typeIdsByStrippedName);
        var contractsByType = BuildContractsByType(typeNodes, directContractsByType, rawExternalContractsByType);
        var diRegisteredTypeIds = BuildDiRegisteredTypeIds(graph, includeDiRegistrations, typeIdsByStrippedName);

        var contractToImpls = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var implToContracts = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        AddDirectMethodContractDispatchEdges(
            graph,
            adjacency,
            contractToImpls,
            implToContracts,
            reachableTypes,
            diRegisteredTypeIds);

        // Track methods whose ONLY interface/override contracts exist inside this solution graph.
        // External framework contracts (IDisposable, object.ToString, IHostedService, etc.) are NOT in the graph,
        // so methods implementing/overriding external contracts stay automatic entry points.
        var inSolutionOnlyImpls = CollectInSolutionOnlyImpls(
            graph,
            methodNodes,
            contractsByType,
            methodIdsByOwnerAndSig,
            methodIdsByOwnerAndNormNameArity,
            adjacency,
            reachableTypes,
            diRegisteredTypeIds,
            contractToImpls,
            implToContracts);

        return (inSolutionOnlyImpls, contractToImpls, implToContracts, diRegisteredTypeIds);
    }

    private static (
        Dictionary<(string OwnerId, string Sig), List<string>> ByOwnerAndSig,
        Dictionary<(string OwnerId, string NormName, int ParamCount), List<string>> ByOwnerAndNormNameArity)
        BuildMethodSignatureIndexes(List<CodeNode> methodNodes)
    {
        var methodIdsByOwnerAndSig = new Dictionary<(string OwnerId, string Sig), List<string>>();
        var methodIdsByOwnerAndNormNameArity = new Dictionary<(string OwnerId, string NormName, int ParamCount), List<string>>();
        foreach (var m in methodNodes)
        {
            if (string.IsNullOrEmpty(m.ContainingTypeId)) continue;
            var sig = ExtractMethodSignatureSuffix(m);
            AddToLookup(methodIdsByOwnerAndSig, (m.ContainingTypeId, sig), m.Id);

            var (normName, paramCount) = ExtractNormalizedNameAndArity(sig);
            AddToLookup(methodIdsByOwnerAndNormNameArity, (m.ContainingTypeId, normName, paramCount), m.Id);
        }
        return (methodIdsByOwnerAndSig, methodIdsByOwnerAndNormNameArity);
    }

    private static void AddToLookup<TKey>(Dictionary<TKey, List<string>> lookup, TKey key, string id)
        where TKey : notnull
    {
        if (!lookup.TryGetValue(key, out var list))
        {
            list = [];
            lookup[key] = list;
        }
        list.Add(id);
    }

    private static Dictionary<string, List<string>> BuildTypeIdsByStrippedName(List<CodeNode> typeNodes)
    {
        var typeIdsByStrippedName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var t in typeNodes)
        {
            IndexTypeKey(typeIdsByStrippedName, StripGenericArguments(t.Id), t.Id);
            IndexTypeKey(typeIdsByStrippedName, StripGenericArguments(t.FullName), t.Id);
        }
        return typeIdsByStrippedName;
    }

    private static void IndexTypeKey(Dictionary<string, List<string>> typeIdsByStrippedName, string key, string typeId)
    {
        if (!typeIdsByStrippedName.TryGetValue(key, out var list))
        {
            list = [];
            typeIdsByStrippedName[key] = list;
        }
        if (!list.Contains(typeId, StringComparer.Ordinal))
        {
            list.Add(typeId);
        }
    }

    private static (
        Dictionary<string, HashSet<string>> DirectContractsByType,
        Dictionary<string, HashSet<string>> RawExternalContractsByType)
        CollectDirectContractEdges(
            CodeGraph graph,
            List<CodeNode> typeNodes,
            Dictionary<string, List<string>> typeIdsByStrippedName)
    {
        var directContractsByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var rawExternalContractsByType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var t in typeNodes)
        {
            CollectDirectContractsForType(
                graph,
                t,
                typeIdsByStrippedName,
                directContractsByType,
                rawExternalContractsByType);
        }
        return (directContractsByType, rawExternalContractsByType);
    }

    private static void CollectDirectContractsForType(
        CodeGraph graph,
        CodeNode type,
        Dictionary<string, List<string>> typeIdsByStrippedName,
        Dictionary<string, HashSet<string>> directContractsByType,
        Dictionary<string, HashSet<string>> rawExternalContractsByType)
    {
        var direct = new HashSet<string>(StringComparer.Ordinal);
        var external = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in graph.GetOutgoing(type.Id))
        {
            if (e.Kind is not (DependencyKind.Implements or DependencyKind.Inherits))
            {
                continue;
            }
            if (graph.FindNode(e.ToId) is not null)
            {
                direct.Add(e.ToId);
            }
            else
            {
                external.Add(e.ToId);
            }
        }
        foreach (var bt in EntryPointDetectors.SplitMetadataList(type, MetadataKeys.BaseTypes))
        {
            AddBaseTypeContract(graph, type, bt, typeIdsByStrippedName, direct, external);
        }
        if (direct.Count > 0) directContractsByType[type.Id] = direct;
        if (external.Count > 0) rawExternalContractsByType[type.Id] = external;
    }

    private static void AddBaseTypeContract(
        CodeGraph graph,
        CodeNode type,
        string baseType,
        Dictionary<string, List<string>> typeIdsByStrippedName,
        HashSet<string> direct,
        HashSet<string> external)
    {
        if (graph.FindNode(baseType) is not null)
        {
            direct.Add(baseType);
            return;
        }
        if (!typeIdsByStrippedName.TryGetValue(StripGenericArguments(baseType), out var resolvedIds))
        {
            external.Add(baseType);
            return;
        }
        foreach (var rid in resolvedIds)
        {
            if (!string.Equals(rid, type.Id, StringComparison.Ordinal))
            {
                direct.Add(rid);
            }
        }
    }

    private static Dictionary<string, List<string>> BuildContractsByType(
        List<CodeNode> typeNodes,
        Dictionary<string, HashSet<string>> directContractsByType,
        Dictionary<string, HashSet<string>> rawExternalContractsByType)
    {
        var contractsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var t in typeNodes)
        {
            if (!directContractsByType.ContainsKey(t.Id) && !rawExternalContractsByType.ContainsKey(t.Id))
            {
                continue;
            }

            var allContracts = ComputeAllContracts(t.Id, directContractsByType, rawExternalContractsByType);
            if (allContracts.Count > 0)
            {
                contractsByType[t.Id] = [.. allContracts];
            }
        }
        return contractsByType;
    }

    private static HashSet<string> ComputeAllContracts(
        string typeId,
        Dictionary<string, HashSet<string>> directContractsByType,
        Dictionary<string, HashSet<string>> rawExternalContractsByType)
    {
        var allContracts = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        if (directContractsByType.TryGetValue(typeId, out var seed))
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
                    if (!string.Equals(p, typeId, StringComparison.Ordinal) && allContracts.Add(p))
                    {
                        queue.Enqueue(p);
                    }
                }
            }
        }
        if (rawExternalContractsByType.TryGetValue(typeId, out var external))
        {
            foreach (var e in external) allContracts.Add(e);
        }
        return allContracts;
    }

    private static HashSet<string> BuildDiRegisteredTypeIds(
        CodeGraph graph,
        bool includeDiRegistrations,
        Dictionary<string, List<string>> typeIdsByStrippedName)
    {
        var diRegisteredTypeIds = new HashSet<string>(StringComparer.Ordinal);
        if (!includeDiRegistrations || graph.DiRegistrations.Count == 0)
        {
            return diRegisteredTypeIds;
        }
        foreach (var reg in graph.DiRegistrations)
        {
            diRegisteredTypeIds.Add(reg.ImplementationTypeId);
            if (typeIdsByStrippedName.TryGetValue(StripGenericArguments(reg.ImplementationTypeId), out var resolved))
            {
                foreach (var id in resolved) diRegisteredTypeIds.Add(id);
            }
        }
        return diRegisteredTypeIds;
    }

    private static bool IsReachableOrDiRegisteredType(
        string typeId,
        HashSet<string> reachableTypes,
        HashSet<string> diRegisteredTypeIds) =>
        reachableTypes.Contains(typeId) || diRegisteredTypeIds.Contains(typeId);

    private static void RecordContractPair(
        Dictionary<string, HashSet<string>> contractToImpls,
        Dictionary<string, HashSet<string>> implToContracts,
        string contractMethodId,
        string implMethodId)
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

    private static void AddDispatchEdge(
        Dictionary<string, HashSet<string>> adjacency,
        string contractMethodId,
        string implMethodId)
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

    private static void AddDirectMethodContractDispatchEdges(
        CodeGraph graph,
        Dictionary<string, HashSet<string>> adjacency,
        Dictionary<string, HashSet<string>> contractToImpls,
        Dictionary<string, HashSet<string>> implToContracts,
        HashSet<string> reachableTypes,
        HashSet<string> diRegisteredTypeIds)
    {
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
                RecordContractPair(contractToImpls, implToContracts, toNode.Id, fromNode.Id);
                if (IsReachableOrDiRegisteredType(fromNode.ContainingTypeId, reachableTypes, diRegisteredTypeIds))
                {
                    AddDispatchEdge(adjacency, toNode.Id, fromNode.Id);
                }
            }
        }
    }

    private static HashSet<string> CollectInSolutionOnlyImpls(
        CodeGraph graph,
        List<CodeNode> methodNodes,
        Dictionary<string, List<string>> contractsByType,
        Dictionary<(string OwnerId, string Sig), List<string>> methodIdsByOwnerAndSig,
        Dictionary<(string OwnerId, string NormName, int ParamCount), List<string>> methodIdsByOwnerAndNormNameArity,
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string> reachableTypes,
        HashSet<string> diRegisteredTypeIds,
        Dictionary<string, HashSet<string>> contractToImpls,
        Dictionary<string, HashSet<string>> implToContracts)
    {
        var inSolutionOnlyImpls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in methodNodes)
        {
            if (!IsContractImplCandidate(m, contractsByType, out var contracts, out var sig, out var isImplOrOverride))
            {
                continue;
            }

            var (hasExternalContract, hasExplicitExternalFlag) = GetExternalContractFlags(m);
            var (matchedContractMethods, hasExternalAfterMatch) = MatchContractMethods(
                graph,
                contracts,
                sig,
                methodIdsByOwnerAndSig,
                methodIdsByOwnerAndNormNameArity,
                hasExternalContract,
                hasExplicitExternalFlag);
            if (matchedContractMethods.Count == 0)
            {
                continue;
            }

            var ownerIsLive = IsReachableOrDiRegisteredType(m.ContainingTypeId!, reachableTypes, diRegisteredTypeIds);
            foreach (var contractMethodId in matchedContractMethods)
            {
                RecordContractPair(contractToImpls, implToContracts, contractMethodId, m.Id);
                // Only propagate polymorphic contract calls into implementations whose owning type is reachable or DI-registered;
                // methods on dead/uninstantiated types stay dead even if they implement a live interface method.
                if (ownerIsLive)
                {
                    AddDispatchEdge(adjacency, contractMethodId, m.Id);
                }
            }

            if (isImplOrOverride && !hasExternalAfterMatch)
            {
                inSolutionOnlyImpls.Add(m.Id);
            }
        }
        return inSolutionOnlyImpls;
    }

    private static bool IsContractImplCandidate(
        CodeNode method,
        Dictionary<string, List<string>> contractsByType,
        out List<string> contracts,
        out string sig,
        out bool isImplOrOverride)
    {
        contracts = null!;
        sig = string.Empty;
        isImplOrOverride = false;
        if (string.IsNullOrEmpty(method.ContainingTypeId)) return false;
        if (IsConstructorLikeMethod(method)) return false;
        if (!contractsByType.TryGetValue(method.ContainingTypeId, out var foundContracts)) return false;
        contracts = foundContracts;

        isImplOrOverride = EntryPointDetectors.HasMetadataFlag(method, MetadataKeys.ImplementsInterface) ||
                           EntryPointDetectors.HasMetadataFlag(method, MetadataKeys.IsOverride);
        sig = ExtractMethodSignatureSuffix(method);
        var isExplicitInterfaceImpl = IsExplicitInterfaceSignature(sig);
        if (!isImplOrOverride && !isExplicitInterfaceImpl &&
            (method.Accessibility == AccessibilityKind.Private || method.IsStatic))
        {
            return false;
        }
        return true;
    }

    private static bool IsConstructorLikeMethod(CodeNode method)
    {
        var methodKind = method.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind);
        return methodKind is "Constructor" or "StaticConstructor" ||
               string.Equals(method.Name, ".ctor", StringComparison.Ordinal) ||
               string.Equals(method.Name, ".cctor", StringComparison.Ordinal);
    }

    private static (bool HasExternalContract, bool HasExplicitExternalFlag) GetExternalContractFlags(CodeNode method)
    {
        var explicitExternal = method.Metadata?.GetValueOrDefault(MetadataKeys.ImplementsExternalContract);
        var hasExternalContract = string.Equals(explicitExternal, "true", StringComparison.OrdinalIgnoreCase);
        var hasExplicitExternalFlag = explicitExternal is not null;
        return (hasExternalContract, hasExplicitExternalFlag);
    }

    private static (List<string> MatchedMethods, bool HasExternalContract) MatchContractMethods(
        CodeGraph graph,
        List<string> contracts,
        string sig,
        Dictionary<(string OwnerId, string Sig), List<string>> methodIdsByOwnerAndSig,
        Dictionary<(string OwnerId, string NormName, int ParamCount), List<string>> methodIdsByOwnerAndNormNameArity,
        bool hasExternalContract,
        bool hasExplicitExternalFlag)
    {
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
        return (matchedContractMethods, hasExternalContract);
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

        var incomingByTarget = BuildIncomingByTarget(adjacency);
        var liveOwners = new HashSet<string>(reachableTypes, StringComparer.Ordinal);
        liveOwners.UnionWith(diRegisteredTypeIds);

        var changed = true;
        while (changed)
        {
            changed = false;
            AddReachableMethodOwners(methodNodes, reachable, liveOwners);
            var newlySeeded = new HashSet<string>(StringComparer.Ordinal);

            // Concrete -> contract: when an implementation/override is invoked directly from live code,
            // mark the corresponding interface/base declaration reachable so it is not falsely flagged dead.
            SeedContractsFromInvokedImplementations(
                implToContracts,
                reachable,
                entryPoints,
                acknowledgedRoots,
                incomingByTarget,
                newlySeeded);

            // Contract -> concrete: when an interface/base method is reachable AND the implementing type is live
            // (reachable at type-scope, DI-registered, or has any reachable method), dispatch to its implementation.
            SeedImplementationsFromLiveContracts(
                contractToImpls,
                reachable,
                methodById,
                liveOwners,
                newlySeeded);

            if (newlySeeded.Count > 0 && AddReachableSeeds(newlySeeded, adjacency, reachable))
            {
                changed = true;
            }
        }
    }

    private static Dictionary<string, List<string>> BuildIncomingByTarget(
        Dictionary<string, HashSet<string>> adjacency)
    {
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
        return incomingByTarget;
    }

    private static void AddReachableMethodOwners(
        List<CodeNode> methodNodes,
        HashSet<string> reachable,
        HashSet<string> liveOwners)
    {
        foreach (var m in methodNodes)
        {
            if (m.ContainingTypeId is not null && reachable.Contains(m.Id))
            {
                liveOwners.Add(m.ContainingTypeId);
            }
        }
    }

    private static void SeedContractsFromInvokedImplementations(
        Dictionary<string, HashSet<string>> implToContracts,
        HashSet<string> reachable,
        HashSet<string> entryPoints,
        HashSet<string>? acknowledgedRoots,
        Dictionary<string, List<string>> incomingByTarget,
        HashSet<string> newlySeeded)
    {
        foreach (var (implId, contracts) in implToContracts)
        {
            if (!reachable.Contains(implId)) continue;
            if (!IsImplementationInvokedDirectly(
                    implId,
                    contracts,
                    reachable,
                    entryPoints,
                    acknowledgedRoots,
                    incomingByTarget))
            {
                continue;
            }

            foreach (var contractId in contracts)
            {
                if (!reachable.Contains(contractId))
                {
                    newlySeeded.Add(contractId);
                }
            }
        }
    }

    private static bool IsImplementationInvokedDirectly(
        string implId,
        HashSet<string> contracts,
        HashSet<string> reachable,
        HashSet<string> entryPoints,
        HashSet<string>? acknowledgedRoots,
        Dictionary<string, List<string>> incomingByTarget)
    {
        if (entryPoints.Contains(implId)) return true;
        if (acknowledgedRoots is not null && acknowledgedRoots.Contains(implId)) return true;
        return incomingByTarget.TryGetValue(implId, out var callers) &&
               callers.Any(c => reachable.Contains(c) && !contracts.Contains(c));
    }

    private static void SeedImplementationsFromLiveContracts(
        Dictionary<string, HashSet<string>> contractToImpls,
        HashSet<string> reachable,
        Dictionary<string, CodeNode> methodById,
        HashSet<string> liveOwners,
        HashSet<string> newlySeeded)
    {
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
    }

    private static bool AddReachableSeeds(
        HashSet<string> seeds,
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string> reachable)
    {
        var changed = false;
        foreach (var id in RunReachabilityBfs(seeds, adjacency))
        {
            if (reachable.Add(id))
            {
                changed = true;
            }
        }
        return changed;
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

            CollectRelatedTestOnlyCandidates(
                testOnlyReachable,
                reachable,
                skippedImplicitConstructors,
                implToContracts,
                contractToImpls,
                newlyTestOnly);

            if (newlyTestOnly.Count > 0 &&
                AddTestOnlyReachableFromSeeds(
                    newlyTestOnly,
                    adjacency,
                    reachable,
                    skippedImplicitConstructors,
                    testOnlyReachable))
            {
                changed = true;
            }
        }
    }

    private static void CollectRelatedTestOnlyCandidates(
        HashSet<string> testOnlyReachable,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        Dictionary<string, HashSet<string>> implToContracts,
        Dictionary<string, HashSet<string>> contractToImpls,
        HashSet<string> newlyTestOnly)
    {
        foreach (var id in testOnlyReachable)
        {
            if (implToContracts.TryGetValue(id, out var contracts))
            {
                AddRelatedTestOnlyTargets(
                    contracts,
                    reachable,
                    skippedImplicitConstructors,
                    testOnlyReachable,
                    newlyTestOnly);
            }

            if (contractToImpls.TryGetValue(id, out var impls))
            {
                AddRelatedTestOnlyTargets(
                    impls,
                    reachable,
                    skippedImplicitConstructors,
                    testOnlyReachable,
                    newlyTestOnly);
            }
        }
    }

    private static void AddRelatedTestOnlyTargets(
        IEnumerable<string> relatedIds,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        HashSet<string> testOnlyReachable,
        HashSet<string> newlyTestOnly)
    {
        foreach (var relatedId in relatedIds)
        {
            if (!reachable.Contains(relatedId) &&
                !skippedImplicitConstructors.Contains(relatedId) &&
                !testOnlyReachable.Contains(relatedId))
            {
                newlyTestOnly.Add(relatedId);
            }
        }
    }

    private static bool AddTestOnlyReachableFromSeeds(
        HashSet<string> seeds,
        Dictionary<string, HashSet<string>> adjacency,
        HashSet<string> reachable,
        HashSet<string> skippedImplicitConstructors,
        HashSet<string> testOnlyReachable)
    {
        var changed = false;
        foreach (var reachedId in RunReachabilityBfs(seeds, adjacency))
        {
            if (!reachable.Contains(reachedId) &&
                !skippedImplicitConstructors.Contains(reachedId) &&
                testOnlyReachable.Add(reachedId))
            {
                changed = true;
            }
        }
        return changed;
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

        if (IsAutomaticReachableMemberEntryPoint(node, inSolutionContractImplMethodIds))
        {
            return true;
        }

        if (node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor")
        {
            return IsReachableConstructorEntryPoint(node, graph);
        }

        return false;
    }

    private static bool IsAutomaticReachableMemberEntryPoint(
        CodeNode node,
        HashSet<string> inSolutionContractImplMethodIds)
    {
        var isContractImpl = EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsOverride) ||
                             EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.ImplementsInterface);
        return (isContractImpl && !inSolutionContractImplMethodIds.Contains(node.Id)) ||
               EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.CalledFromMemberBody) ||
               EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.ReferencedByDebuggerDisplay) ||
               EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsXamlEventHandler) ||
               EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsDelegateInvoke) ||
               node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "StaticConstructor" ||
               string.Equals(node.Name, ".cctor", StringComparison.Ordinal);
    }

    private static bool IsReachableConstructorEntryPoint(CodeNode node, CodeGraph graph)
    {
        // Parameterless constructors on reachable types (default/empty, serializer/EF, or private factory/union guards)
        // are not actionable dead code.
        if (node.ConstructorParameterCount == 0 ||
            EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsEmptyConstructor) ||
            EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsCompilerSynthesizedCtor))
        {
            return true;
        }

        // Primary/public constructors of reachable records and pure data/DTO types are commonly invoked via
        // JSON/config/ORM deserialization rather than direct `new` calls.
        var containingType = string.IsNullOrEmpty(node.ContainingTypeId) ? null : graph.FindNode(node.ContainingTypeId);
        return containingType is not null &&
               (containingType.TypeKind == TypeKind.Record || EntryPointDetectors.HasMetadataFlag(containingType, MetadataKeys.IsDataType)) &&
               (EntryPointDetectors.HasMetadataFlag(node, MetadataKeys.IsPrimaryConstructor) ||
                (containingType.TypeKind != TypeKind.Record && node.Accessibility == AccessibilityKind.Public));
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
        var paramCount = CountSignatureParameters(sigSuffix, openParen, closeParen);

        // Strip explicit interface qualification (e.g. "IAddable<T>.op_Addition" -> "op_Addition")
        var simple = ExtractSimpleName(namePart);
        return (simple, paramCount);
    }

    private static int CountSignatureParameters(string sigSuffix, int openParen, int closeParen)
    {
        if (openParen < 0 || closeParen <= openParen + 1)
        {
            return 0;
        }
        var inner = sigSuffix.AsSpan(openParen + 1, closeParen - openParen - 1).Trim();
        if (inner.Length == 0)
        {
            return 0;
        }

        var paramCount = 1;
        var depth = 0;
        foreach (var ch in inner)
        {
            if (ch is '<' or '(' or '[') depth++;
            else if (ch is '>' or ')' or ']')
            {
                if (depth > 0) depth--;
            }
            else if (ch == ',' && depth == 0)
            {
                paramCount++;
            }
        }
        return paramCount;
    }

    private static string ExtractSimpleName(string namePart)
    {
        var lastDot = FindLastTopLevelDot(namePart);
        var simple = lastDot >= 0 ? namePart[(lastDot + 1)..] : namePart;
        var lt = simple.IndexOf('<');
        return lt > 0 ? simple[..lt] : simple;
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

        return ResolveAutoProfile(graph);
    }

    private static (string EffectiveProfile, bool TreatPublicApiAsEntryPoint, bool IncludeDiRegistrations, bool TreatReusableLibraryPublicApiAsEntryPoint) ResolveAutoProfile(
        CodeGraph graph)
    {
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

        if (hasExecutableProject && exeProjects.All(IsCompanionToolProjectNode) &&
            IsReusableLibraryMajority(nonAuxProjects))
        {
            return ("lib", true, true, false);
        }

        if (!hasExecutableProject && projectNodes.Count == 0)
        {
            hasExecutableProject = HasExecutableTypeFallback(graph);
        }

        return hasExecutableProject
            ? ("app", false, true, true)
            : ("lib", true, true, false);
    }

    private static bool IsReusableLibraryMajority(List<CodeNode> nonAuxProjects)
    {
        var reusableLibCount = nonAuxProjects.Count(p =>
            !IsExecutableProjectNode(p) &&
            EntryPointDetectors.HasMetadataFlag(p, MetadataKeys.IsReusableLibrary));
        return reusableLibCount > 0 && reusableLibCount * 2 >= nonAuxProjects.Count;
    }

    private static bool HasExecutableTypeFallback(CodeGraph graph) =>
        graph.GetNodes(NodeKind.Type).Any(t =>
            EntryPointDetectors.HasMetadataFlag(t, MetadataKeys.IsEntryPointMain) ||
            (t.Metadata is not null &&
             t.Metadata.TryGetValue(MetadataKeys.OutputKind, out var ok) &&
             (ok.Equals("ConsoleApplication", StringComparison.OrdinalIgnoreCase) ||
              ok.Equals("WindowsApplication", StringComparison.OrdinalIgnoreCase))));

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
        if (IsAuxiliaryPath(relPath))
        {
            return true;
        }

        return IsAuxiliaryProjectName(projectNode.Name);
    }

    private static bool IsAuxiliaryPath(string relPath) =>
        HasAuxiliaryPathPrefix(relPath) || HasAuxiliaryPathSegment(relPath);

    private static bool HasAuxiliaryPathPrefix(string relPath) =>
        relPath.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith("test/", StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith("samples/", StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith("examples/", StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith("benchmarks/", StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith("benchmark/", StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith("tools/", StringComparison.OrdinalIgnoreCase);

    private static bool HasAuxiliaryPathSegment(string relPath) =>
        relPath.Contains("/tests/", StringComparison.OrdinalIgnoreCase) ||
        relPath.Contains("/samples/", StringComparison.OrdinalIgnoreCase) ||
        relPath.Contains("/examples/", StringComparison.OrdinalIgnoreCase) ||
        relPath.Contains("/benchmarks/", StringComparison.OrdinalIgnoreCase) ||
        relPath.Contains("/benchmark/", StringComparison.OrdinalIgnoreCase) ||
        relPath.Contains("/tools/", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuxiliaryProjectName(string name) =>
        IsNamedAuxiliaryProject(name) ||
        IsPrefixedAuxiliaryProject(name) ||
        IsSuffixedAuxiliaryProject(name);

    private static bool IsNamedAuxiliaryProject(string name) =>
        name.Equals("Benchmarks", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Benchmark", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Samples", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Sample", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Examples", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Example", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Playground", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrefixedAuxiliaryProject(string name) =>
        name.StartsWith("Sample.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Samples.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Example.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Examples.", StringComparison.OrdinalIgnoreCase);

    private static bool IsSuffixedAuxiliaryProject(string name) =>
        name.EndsWith(".Playground", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Demo", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Sample", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Samples", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Example", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Examples", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Benchmark", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Benchmarks", StringComparison.OrdinalIgnoreCase);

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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("dead-code", $"Entry point detector '{detector.GetType().FullName}' failed.", ex);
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

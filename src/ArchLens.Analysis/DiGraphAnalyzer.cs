using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Analyzes Microsoft.Extensions.DependencyInjection registrations to detect captive dependencies
/// (direct or transitive Scoped dependencies captured by Singletons) and single-implementation interfaces.
/// </summary>
public static class DiGraphAnalyzer
{
    private static readonly HashSet<string> ScopeSafeServiceTypes = new(StringComparer.Ordinal)
    {
        "System.IServiceProvider",
        "Microsoft.Extensions.DependencyInjection.IServiceScopeFactory",
        "Microsoft.Extensions.DependencyInjection.IServiceProviderFactory"
    };

    private sealed class CaptiveSearchContext
    {
        public CodeGraph Graph { get; }
        public string? ContainerScope { get; }
        public string ConsumerImplId { get; }
        public SourceLocation? RootLocation { get; }
        public Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> RegsByService { get; }
        public Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> OpenGenericRegs { get; }
        public List<CaptiveDependencyIssue> Issues { get; }
        public HashSet<(string Consumer, string Dep, string? ServiceKey, string Impl)> SeenIssues { get; }
        public HashSet<(string ResolvedImplId, string? ServiceTypeId, string? ServiceKey, bool IsFactory, string? LocFile, int LocLine)> VisitedImpls { get; } = new();
        public HashSet<string> VisitedActivated { get; } = new(StringComparer.Ordinal);
        public Queue<(string CurrentImplId, string Path, IReadOnlyList<string>? FactoryDeps, bool IsFactoryOrInstance, bool ViaActivatorUtilities, HashSet<string>? SuppliedArgTypes, IReadOnlyDictionary<string, string>? GenericSubst)> Queue { get; } = new();

        public CaptiveSearchContext(
            CodeGraph graph,
            string? containerScope,
            string consumerImplId,
            DiRegistration rootReg,
            string resolvedRootImplId,
            Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
            Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
            List<CaptiveDependencyIssue> issues,
            HashSet<(string Consumer, string Dep, string? ServiceKey, string Impl)> seenIssues,
            IReadOnlyDictionary<string, string>? rootSubst)
        {
            Graph = graph;
            ContainerScope = containerScope;
            ConsumerImplId = consumerImplId;
            RootLocation = rootReg.Location;
            RegsByService = regsByService;
            OpenGenericRegs = openGenericRegs;
            Issues = issues;
            SeenIssues = seenIssues;
            VisitedImpls.Add((resolvedRootImplId, rootReg.ServiceTypeId, rootReg.ServiceKey, rootReg.IsFactoryOrInstance, rootReg.Location?.FilePath, rootReg.Location?.Line ?? 0));
            Queue.Enqueue((consumerImplId, $"{resolvedRootImplId} (Singleton)", rootReg.FactoryDependencyTypeIds, rootReg.IsFactoryOrInstance, false, null, rootSubst));
        }
    }

    public static DiAnalysisReport Analyze(CodeGraph graph, bool sameProjectOnly = false)
    {
        var registrations = graph.DiRegistrations;
        var captiveIssues = DetectCaptiveDependencies(graph, registrations);
        var singleImpls = DetectSingleImplementationInterfaces(graph, registrations, sameProjectOnly);

        return new DiAnalysisReport(
            RegistrationCount: registrations.Count,
            CaptiveDependencyCount: captiveIssues.Count,
            SingleImplementationCount: singleImpls.Count,
            Registrations: registrations,
            CaptiveDependencies: captiveIssues,
            SingleImplementationInterfaces: singleImpls);
    }

    private static List<CaptiveDependencyIssue> DetectCaptiveDependencies(
        CodeGraph graph,
        IReadOnlyList<DiRegistration> registrations)
    {
        if (registrations.Count == 0)
        {
            return [];
        }

        var regsByService = new Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>>();
        var openGenericRegs = new Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>>();

        foreach (var reg in registrations)
        {
            IndexRegistration(graph, regsByService, openGenericRegs, reg);
        }

        var issues = new List<CaptiveDependencyIssue>();
        var seenIssues = new HashSet<(string Consumer, string Dep, string? ServiceKey, string Impl)>();

        foreach (var rootReg in registrations.Where(r => r.Lifetime == ServiceLifetimeKind.Singleton))
        {
            TraceSingletonRoot(graph, rootReg, regsByService, openGenericRegs, issues, seenIssues);
        }

        return issues
            .OrderBy(i => i.ConsumerTypeId, StringComparer.Ordinal)
            .ThenBy(i => i.DependencyTypeId, StringComparer.Ordinal)
            .ToList();
    }

    private static void IndexRegistration(
        CodeGraph graph,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        DiRegistration reg)
    {
        AddToBucket(regsByService, (reg.ServiceTypeId, reg.ServiceKey, reg.ContainerScope), reg);
        if (TryParseOpenGenericSignature(reg.ServiceTypeId, graph, out var openKey))
        {
            AddToBucket(openGenericRegs, (openKey.BaseName, openKey.Arity, reg.ServiceKey, reg.ContainerScope), reg);
        }
    }

    private static void TraceSingletonRoot(
        CodeGraph graph,
        DiRegistration rootReg,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        List<CaptiveDependencyIssue> issues,
        HashSet<(string Consumer, string Dep, string? ServiceKey, string Impl)> seenIssues)
    {
        var consumerImplId = rootReg.ImplementationTypeId;
        var rootSubst = BuildGenericSubstitutionForImpl(rootReg.ServiceTypeId, consumerImplId, graph);
        var resolvedRootImplId = rootSubst is { Count: > 0 }
            ? SubstituteTypeArguments(consumerImplId, rootSubst)
            : consumerImplId;
        var context = new CaptiveSearchContext(
            graph,
            rootReg.ContainerScope,
            consumerImplId,
            rootReg,
            resolvedRootImplId,
            regsByService,
            openGenericRegs,
            issues,
            seenIssues,
            rootSubst);
        RunCaptiveSearch(context);
    }

    private static void RunCaptiveSearch(CaptiveSearchContext context)
    {
        while (context.Queue.Count > 0)
        {
            var (currentImpl, currentPath, factoryDeps, isFactoryOrInstance, viaActivatorUtilities, suppliedArgTypes, genericSubst) = context.Queue.Dequeue();
            var deps = GetCurrentDependencies(context, currentImpl, factoryDeps, isFactoryOrInstance, viaActivatorUtilities, suppliedArgTypes, genericSubst);
            foreach (var dependency in deps)
            {
                HandleDependency(context, dependency, currentPath, genericSubst);
            }
        }
    }

    private static IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> GetCurrentDependencies(
        CaptiveSearchContext context,
        string currentImpl,
        IReadOnlyList<string>? factoryDeps,
        bool isFactoryOrInstance,
        bool viaActivatorUtilities,
        HashSet<string>? suppliedArgTypes,
        IReadOnlyDictionary<string, string>? genericSubst)
    {
        // For factory-lambda or pre-constructed instance registrations, DI does NOT resolve the implementation's
        // constructor parameters — only explicit IServiceProvider.GetService/GetRequiredService calls inside the factory.
        var parsedFactoryDeps = factoryDeps is { Count: > 0 }
            ? factoryDeps.Select(ParseCtorParamEntry).Select(p => ApplyGenericSubstitution(p, genericSubst))
            : Enumerable.Empty<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)>();
        if (isFactoryOrInstance)
        {
            return parsedFactoryDeps;
        }

        var constructorDeps = GetConstructorDependencies(
            context.Graph,
            currentImpl,
            context.ContainerScope,
            context.RegsByService,
            context.OpenGenericRegs,
            viaActivatorUtilities,
            suppliedArgTypes,
            genericSubst);
        return factoryDeps is { Count: > 0 }
            ? constructorDeps.Concat(parsedFactoryDeps)
            : constructorDeps;
    }

    private static void HandleDependency(
        CaptiveSearchContext context,
        (string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional) dependency,
        string currentPath,
        IReadOnlyDictionary<string, string>? genericSubst)
    {
        var (paramTypeId, isCollection, serviceKey, _) = dependency;
        if (paramTypeId.StartsWith("activate:", StringComparison.Ordinal))
        {
            ProcessActivatedDependency(context, paramTypeId, currentPath, genericSubst);
            return;
        }

        if (serviceKey is null && ScopeSafeServiceTypes.Contains(paramTypeId))
        {
            return;
        }

        var targetRegs = ResolveRegistrations(paramTypeId, isCollection, serviceKey, context.ContainerScope, context.RegsByService, context.OpenGenericRegs);
        foreach (var targetReg in targetRegs)
        {
            ProcessTargetRegistration(context, targetReg, paramTypeId, serviceKey, currentPath, genericSubst);
        }
    }

    private static void ProcessActivatedDependency(
        CaptiveSearchContext context,
        string paramTypeId,
        string currentPath,
        IReadOnlyDictionary<string, string>? genericSubst)
    {
        var activatePayload = paramTypeId["activate:".Length..];
        ParseActivatedPayload(activatePayload, genericSubst, out var activatedTypeId, out var nextSupplied);

        var activateKey = nextSupplied is { Count: > 0 }
            ? $"{activatedTypeId}|supplied:{string.Join(",", nextSupplied.OrderBy(x => x, StringComparer.Ordinal))}"
            : activatedTypeId;
        if (!context.VisitedActivated.Add(activateKey))
        {
            return;
        }

        var activatedNode = FindTypeNode(context.Graph, activatedTypeId);
        var activatedImplId = activatedNode?.Id ?? activatedTypeId;
        var activateSubst = BuildGenericSubstitutionForImpl(activatedTypeId, activatedImplId, context.Graph);
        var nextPath = $"{currentPath} -> ActivatorUtilities.CreateInstance<{activatedTypeId}>()";
        context.Queue.Enqueue((activatedImplId, nextPath, null, false, true, nextSupplied, activateSubst));
    }

    private static void ParseActivatedPayload(
        string activatePayload,
        IReadOnlyDictionary<string, string>? genericSubst,
        out string activatedTypeId,
        out HashSet<string>? nextSupplied)
    {
        var suppliedIdx = activatePayload.IndexOf("|supplied:", StringComparison.Ordinal);
        if (suppliedIdx >= 0)
        {
            activatedTypeId = activatePayload[..suppliedIdx];
            var rawSupplied = activatePayload[(suppliedIdx + "|supplied:".Length)..];
            nextSupplied = rawSupplied
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => SubstituteTypeArguments(t, genericSubst))
                .ToHashSet(StringComparer.Ordinal);
        }
        else
        {
            activatedTypeId = activatePayload;
            nextSupplied = null;
        }

        activatedTypeId = SubstituteTypeArguments(activatedTypeId, genericSubst);
    }

    private static void ProcessTargetRegistration(
        CaptiveSearchContext context,
        DiRegistration targetReg,
        string paramTypeId,
        string? serviceKey,
        string currentPath,
        IReadOnlyDictionary<string, string>? genericSubst)
    {
        var childSubst = BuildGenericSubstitution(paramTypeId, targetReg.ServiceTypeId, targetReg.ImplementationTypeId, context.Graph)
            ?? BuildGenericSubstitutionForImpl(paramTypeId, targetReg.ImplementationTypeId, context.Graph)
            ?? BuildGenericSubstitutionForImpl(targetReg.ServiceTypeId, targetReg.ImplementationTypeId, context.Graph);
        var resolvedImplId = childSubst is { Count: > 0 }
            ? SubstituteTypeArguments(targetReg.ImplementationTypeId, childSubst)
            : targetReg.ImplementationTypeId;
        var depLabel = serviceKey is not null ? $"{paramTypeId}[key={serviceKey}]" : paramTypeId;

        if (targetReg.Lifetime == ServiceLifetimeKind.Scoped)
        {
            RecordCaptiveIssue(context, targetReg, paramTypeId, serviceKey, resolvedImplId, depLabel, currentPath);
        }
        else if (targetReg.Lifetime is ServiceLifetimeKind.Transient or ServiceLifetimeKind.Singleton)
        {
            EnqueueTransitiveRegistration(context, targetReg, childSubst, resolvedImplId, depLabel, currentPath);
        }
    }

    private static void RecordCaptiveIssue(
        CaptiveSearchContext context,
        DiRegistration targetReg,
        string paramTypeId,
        string? serviceKey,
        string resolvedImplId,
        string depLabel,
        string currentPath)
    {
        if (!context.SeenIssues.Add((context.ConsumerImplId, paramTypeId, serviceKey, resolvedImplId)))
        {
            return;
        }

        var consumerNode = context.Graph.FindNode(context.ConsumerImplId);
        var fullPath = $"{currentPath} -> {depLabel} => {resolvedImplId} (Scoped)";
        var location = context.RootLocation ?? consumerNode?.Location;
        context.Issues.Add(new CaptiveDependencyIssue(
            ConsumerTypeId: context.ConsumerImplId,
            ConsumerLifetime: ServiceLifetimeKind.Singleton,
            DependencyTypeId: paramTypeId,
            DependencyLifetime: ServiceLifetimeKind.Scoped,
            ResolvedImplementationTypeId: resolvedImplId,
            DependencyPath: fullPath,
            Location: location));
    }

    private static void EnqueueTransitiveRegistration(
        CaptiveSearchContext context,
        DiRegistration targetReg,
        IReadOnlyDictionary<string, string>? childSubst,
        string resolvedImplId,
        string depLabel,
        string currentPath)
    {
        var stateKey = targetReg.IsFactoryOrInstance
            ? (resolvedImplId, targetReg.ServiceTypeId, targetReg.ServiceKey, true, targetReg.Location?.FilePath, targetReg.Location?.Line ?? 0)
            : (resolvedImplId, (string?)null, (string?)null, false, (string?)null, 0);
        if (!context.VisitedImpls.Add(stateKey))
        {
            return;
        }

        var nextPath = $"{currentPath} -> {depLabel} => {resolvedImplId} ({targetReg.Lifetime})";
        context.Queue.Enqueue((targetReg.ImplementationTypeId, nextPath, targetReg.FactoryDependencyTypeIds, targetReg.IsFactoryOrInstance, false, null, childSubst));
    }

    private static IReadOnlyList<DiRegistration> ResolveRegistrations(
        string paramTypeId,
        bool isCollection,
        string? serviceKey,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs)
    {
        if (string.Equals(serviceKey, "<any-key>", StringComparison.Ordinal))
        {
            return ResolveAnyKeyRegistrations(paramTypeId, isCollection, containerScope, regsByService, openGenericRegs);
        }

        if (isCollection)
        {
            return ResolveCollectionRegistrations(paramTypeId, serviceKey, containerScope, regsByService, openGenericRegs);
        }

        return ResolveSingleRegistration(paramTypeId, serviceKey, containerScope, regsByService, openGenericRegs);
    }

    private static IReadOnlyList<DiRegistration> ResolveAnyKeyRegistrations(
        string paramTypeId,
        bool isCollection,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs)
    {
        var keyedMatches = regsByService
            .Where(kv => string.Equals(kv.Key.ServiceTypeId, paramTypeId, StringComparison.Ordinal) &&
                         kv.Key.ServiceKey is not null &&
                         string.Equals(kv.Key.ContainerScope, containerScope, StringComparison.Ordinal))
            .SelectMany(kv => kv.Value)
            .ToList();

        List<DiRegistration>? openKeyedMatches = null;
        if (TryParseGenericSignature(paramTypeId, out var anyGenericKey))
        {
            openKeyedMatches = openGenericRegs
                .Where(kv => string.Equals(kv.Key.BaseName, anyGenericKey.BaseName, StringComparison.Ordinal) &&
                             kv.Key.Arity == anyGenericKey.Arity &&
                             kv.Key.ServiceKey is not null &&
                             string.Equals(kv.Key.ContainerScope, containerScope, StringComparison.Ordinal))
                .SelectMany(kv => kv.Value)
                .ToList();
        }

        if (isCollection)
        {
            if (openKeyedMatches is { Count: > 0 })
            {
                keyedMatches.AddRange(openKeyedMatches);
            }
            return keyedMatches;
        }

        if (keyedMatches.Count > 0) return [keyedMatches[^1]];
        if (openKeyedMatches is { Count: > 0 }) return [openKeyedMatches[^1]];
        return [];
    }

    private static IReadOnlyList<DiRegistration> ResolveCollectionRegistrations(
        string paramTypeId,
        string? serviceKey,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs)
    {
        var combined = new List<DiRegistration>();
        if (regsByService.TryGetValue((paramTypeId, serviceKey, containerScope), out var exactCol))
        {
            combined.AddRange(exactCol);
        }
        if (serviceKey is not null && regsByService.TryGetValue((paramTypeId, "<any-key>", containerScope), out var anyKeyExactCol))
        {
            combined.AddRange(anyKeyExactCol);
        }
        if (TryParseGenericSignature(paramTypeId, out var genColKey))
        {
            if (openGenericRegs.TryGetValue((genColKey.BaseName, genColKey.Arity, serviceKey, containerScope), out var openCol))
            {
                combined.AddRange(openCol);
            }
            if (serviceKey is not null &&
                openGenericRegs.TryGetValue((genColKey.BaseName, genColKey.Arity, "<any-key>", containerScope), out var anyKeyOpenCol))
            {
                combined.AddRange(anyKeyOpenCol);
            }
        }
        return combined;
    }

    private static IReadOnlyList<DiRegistration> ResolveSingleRegistration(
        string paramTypeId,
        string? serviceKey,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs)
    {
        if (regsByService.TryGetValue((paramTypeId, serviceKey, containerScope), out var exact))
        {
            return SelectEffectiveRegistrations(exact, false);
        }

        // KeyedService.AnyKey matches keyed requests only, never unkeyed requests
        if (serviceKey is not null && regsByService.TryGetValue((paramTypeId, "<any-key>", containerScope), out var anyKeyExact))
        {
            return SelectEffectiveRegistrations(anyKeyExact, false);
        }

        // Fall back to open generic registration (e.g. typeof(IRepository<>) for IRepository<Order>)
        if (TryParseGenericSignature(paramTypeId, out var genericKey))
        {
            if (openGenericRegs.TryGetValue((genericKey.BaseName, genericKey.Arity, serviceKey, containerScope), out var openMatches))
            {
                return SelectEffectiveRegistrations(openMatches, false);
            }

            if (serviceKey is not null &&
                openGenericRegs.TryGetValue((genericKey.BaseName, genericKey.Arity, "<any-key>", containerScope), out var anyKeyOpen))
            {
                return SelectEffectiveRegistrations(anyKeyOpen, false);
            }
        }

        return [];
    }

    private static IReadOnlyList<DiRegistration> SelectEffectiveRegistrations(List<DiRegistration> bucket, bool isCollection)
    {
        if (isCollection || bucket.Count <= 1)
        {
            return bucket;
        }

        // Find the last unconditional non-TryAdd registration: it overrides everything before it (last-wins),
        // and once unconditionally registered, any later TryAdd (conditional or unconditional) is a no-op.
        var lastUnconditionalAddIdx = FindLastUnconditionalAddIndex(bucket);
        if (lastUnconditionalAddIdx >= 0)
        {
            return ResolveAfterUnconditionalRegistration(bucket, lastUnconditionalAddIdx);
        }

        return ResolveWithoutUnconditionalRegistration(bucket);
    }

    private static int FindLastUnconditionalAddIndex(List<DiRegistration> bucket)
    {
        for (var i = bucket.Count - 1; i >= 0; i--)
        {
            if (bucket[i].BranchScope is null && !bucket[i].IsTryAdd)
            {
                return i;
            }
        }
        return -1;
    }

    private static IReadOnlyList<DiRegistration> ResolveAfterUnconditionalRegistration(
        List<DiRegistration> bucket,
        int lastUnconditionalAddIdx)
    {
        if (lastUnconditionalAddIdx == bucket.Count - 1)
        {
            return [bucket[^1]];
        }

        var priorUnconditional = bucket[lastUnconditionalAddIdx];
        var trailingBranches = BuildTrailingBranches(bucket, lastUnconditionalAddIdx);
        if (trailingBranches.Count == 0)
        {
            return [priorUnconditional];
        }

        var result = trailingBranches.Values.ToList();
        if (!HasExhaustiveIfElsePair(trailingBranches.Keys))
        {
            result.Add(priorUnconditional);
        }
        return result;
    }

    private static Dictionary<string, DiRegistration> BuildTrailingBranches(
        List<DiRegistration> bucket,
        int lastUnconditionalAddIdx)
    {
        var trailingBranches = new Dictionary<string, DiRegistration>(StringComparer.Ordinal);
        for (var i = lastUnconditionalAddIdx + 1; i < bucket.Count; i++)
        {
            var r = bucket[i];
            if (r.IsTryAdd)
            {
                continue;
            }
            if (r.BranchScope is not null)
            {
                trailingBranches[r.BranchScope] = r;
            }
        }
        return trailingBranches;
    }

    private static IReadOnlyList<DiRegistration> ResolveWithoutUnconditionalRegistration(List<DiRegistration> bucket)
    {
        // No unconditional non-TryAdd registration exists. Evaluate forward:
        // conditional branches accumulate independently; the first unconditional TryAdd acts as fallback
        // for paths where no prior branch executed, and blocks all subsequent TryAdd calls.
        var byBranch = new Dictionary<string, DiRegistration>(StringComparer.Ordinal);
        DiRegistration? firstUnconditionalTryAdd = null;
        AccumulateBranchRegistrations(bucket, byBranch, ref firstUnconditionalTryAdd);

        var selected = byBranch.Values.ToList();
        if (firstUnconditionalTryAdd is not null)
        {
            selected.Add(firstUnconditionalTryAdd);
        }
        return selected.Count > 0 ? selected : [bucket[^1]];
    }

    private static void AccumulateBranchRegistrations(
        List<DiRegistration> bucket,
        Dictionary<string, DiRegistration> byBranch,
        ref DiRegistration? firstUnconditionalTryAdd)
    {
        for (var i = 0; i < bucket.Count; i++)
        {
            var r = bucket[i];
            if (r.BranchScope is null)
            {
                if (r.IsTryAdd)
                {
                    if (firstUnconditionalTryAdd is null)
                    {
                        firstUnconditionalTryAdd = r;
                    }
                    continue;
                }
            }
            else
            {
                if (r.IsTryAdd && (firstUnconditionalTryAdd is not null || byBranch.ContainsKey(r.BranchScope)))
                {
                    continue;
                }
                byBranch[r.BranchScope] = r;
            }
        }
    }

    private static IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> GetConstructorDependencies(
        CodeGraph graph,
        string typeId,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        bool viaActivatorUtilities = false,
        HashSet<string>? suppliedArgTypes = null,
        IReadOnlyDictionary<string, string>? genericSubst = null)
    {
        var node = FindTypeNode(graph, typeId);
        // [ActivatorUtilitiesConstructor] applies ONLY to ActivatorUtilities.CreateInstance, NOT standard ServiceProvider activation.
        if (TryGetActivatorCtorDependencies(node, viaActivatorUtilities, genericSubst, suppliedArgTypes, out var activatorDeps))
        {
            return activatorDeps;
        }

        if (node?.Metadata is not null && node.Metadata.TryGetValue(MetadataKeys.CtorParamSets, out var rawSets))
        {
            if (TryResolveCtorParamSets(rawSets, graph, containerScope, regsByService, openGenericRegs, suppliedArgTypes, genericSubst, out var setDeps))
            {
                return setDeps;
            }
        }

        if (node?.Metadata is not null && node.Metadata.TryGetValue(MetadataKeys.CtorParamTypes, out var raw))
        {
            return ResolveSingleCtorDependencies(raw, graph, containerScope, regsByService, openGenericRegs, viaActivatorUtilities, suppliedArgTypes, genericSubst);
        }

        return ResolveFallbackCtorDependencies(graph, node, typeId, genericSubst, suppliedArgTypes);
    }

    private static bool IsExplicitlySupplied(string paramTypeId, string? serviceKey, HashSet<string>? supplied) =>
        serviceKey is null && supplied is { Count: > 0 } && supplied.Contains(paramTypeId);

    private static IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> FilterSuppliedParameters(
        IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> parameters,
        HashSet<string>? suppliedArgTypes)
    {
        if (suppliedArgTypes is not { Count: > 0 })
        {
            return parameters;
        }
        return parameters.Where(p => !IsExplicitlySupplied(p.TypeId, p.ServiceKey, suppliedArgTypes));
    }

    private static List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> ApplyGenericSubstitutionToList(
        List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> parameters,
        IReadOnlyDictionary<string, string>? genericSubst)
    {
        if (genericSubst is not { Count: > 0 })
        {
            return parameters;
        }
        return parameters.Select(p => ApplyGenericSubstitution(p, genericSubst)).ToList();
    }

    private static bool TryGetActivatorCtorDependencies(
        CodeNode? node,
        bool viaActivatorUtilities,
        IReadOnlyDictionary<string, string>? genericSubst,
        HashSet<string>? suppliedArgTypes,
        out IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> dependencies)
    {
        if (!viaActivatorUtilities ||
            node?.Metadata is null ||
            !node.Metadata.TryGetValue(MetadataKeys.ActivatorCtorParamTypes, out var activatorRaw))
        {
            dependencies = [];
            return false;
        }

        dependencies = FilterSuppliedParameters(
            ApplyGenericSubstitutionToList(ParseCtorParamList(activatorRaw), genericSubst),
            suppliedArgTypes);
        return true;
    }

    private static bool TryResolveCtorParamSets(
        string rawSets,
        CodeGraph graph,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        HashSet<string>? suppliedArgTypes,
        IReadOnlyDictionary<string, string>? genericSubst,
        out IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> dependencies)
    {
        var ctorCandidates = rawSets.Split("||", StringSplitOptions.None)
            .Select(s => ApplyGenericSubstitutionToList(ParseCtorParamList(s), genericSubst))
            .ToList();

        // Select the longest constructor whose non-optional in-graph parameters can all be satisfied by the container (or explicit ActivatorUtilities args)
        foreach (var candidate in ctorCandidates)
        {
            if (IsCtorCandidateSatisfiable(candidate, graph, containerScope, regsByService, openGenericRegs, suppliedArgTypes))
            {
                dependencies = FilterSuppliedParameters(candidate, suppliedArgTypes);
                return true;
            }
        }

        if (ctorCandidates.Count > 0)
        {
            // If EVERY constructor requires an unresolvable CLR primitive/scalar/array (e.g. string, int)
            // that is not registered in DI, MS.DI cannot activate this type at all — do not emit a false captive.
            var allBlockedByUnresolvableScalar = ctorCandidates.All(c =>
                HasUnresolvableScalarParam(FilterSuppliedParameters(c, suppliedArgTypes).ToList(), containerScope, regsByService, openGenericRegs));
            if (allBlockedByUnresolvableScalar)
            {
                dependencies = [];
            }
            else
            {
                dependencies = FilterSuppliedParameters(ctorCandidates[0], suppliedArgTypes);
            }
            return true;
        }

        dependencies = [];
        return false;
    }

    private static bool IsCtorCandidateSatisfiable(
        List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> candidate,
        CodeGraph graph,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        HashSet<string>? suppliedArgTypes)
    {
        foreach (var (paramTypeId, isCollection, serviceKey, isOptional) in candidate)
        {
            if (!IsCtorParameterSatisfiable(paramTypeId, isCollection, serviceKey, isOptional, graph, containerScope, regsByService, openGenericRegs, suppliedArgTypes))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsCtorParameterSatisfiable(
        string paramTypeId,
        bool isCollection,
        string? serviceKey,
        bool isOptional,
        CodeGraph graph,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        HashSet<string>? suppliedArgTypes)
    {
        if (isOptional || isCollection ||
            (serviceKey is null && ScopeSafeServiceTypes.Contains(paramTypeId)) ||
            IsExplicitlySupplied(paramTypeId, serviceKey, suppliedArgTypes))
        {
            return true;
        }

        if (ResolveRegistrations(paramTypeId, isCollection, serviceKey, containerScope, regsByService, openGenericRegs).Count > 0)
        {
            return true;
        }

        // Solution types present in the graph that are NOT registered, or CLR primitive/scalar/array types
        // that MS.DI never provides unless explicitly registered, cannot be satisfied by the container.
        return graph.FindNode(paramTypeId) is null && !IsUnresolvablePrimitiveOrScalarType(paramTypeId);
    }

    private static IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> ResolveSingleCtorDependencies(
        string raw,
        CodeGraph graph,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs,
        bool viaActivatorUtilities,
        HashSet<string>? suppliedArgTypes,
        IReadOnlyDictionary<string, string>? genericSubst)
    {
        // Key is present (even if empty "") -> exact Roslyn constructor metadata; never fall back to method parameters
        var singleCtor = FilterSuppliedParameters(
            ApplyGenericSubstitutionToList(ParseCtorParamList(raw), genericSubst),
            suppliedArgTypes).ToList();
        if (!viaActivatorUtilities && HasUnresolvableScalarParam(singleCtor, containerScope, regsByService, openGenericRegs))
        {
            return [];
        }
        return singleCtor;
    }

    private static IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> ResolveFallbackCtorDependencies(
        CodeGraph graph,
        CodeNode? node,
        string typeId,
        IReadOnlyDictionary<string, string>? genericSubst,
        HashSet<string>? suppliedArgTypes)
    {
        // Fallback for synthetic graphs without ctorParamTypes metadata
        List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> parameters = graph.GetOutgoing(node?.Id ?? typeId)
            .Where(e => e.Kind == DependencyKind.Parameter)
            .Select(e => e.ToId)
            .Distinct(StringComparer.Ordinal)
            .Select(id => (id, false, (string?)null, false))
            .ToList();
        return FilterSuppliedParameters(
            ApplyGenericSubstitutionToList(parameters, genericSubst),
            suppliedArgTypes);
    }

    private static List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> ParseCtorParamList(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var delimiter = raw.Contains(';', StringComparison.Ordinal) ||
                        raw.Contains('<', StringComparison.Ordinal) ||
                        raw.Contains('|', StringComparison.Ordinal)
            ? ';'
            : ',';

        return raw.Split(delimiter, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseCtorParamEntry)
            .ToList();
    }

    private static (string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional) ParseCtorParamEntry(string entry)
    {
        var isOptional = false;
        var isCollection = false;
        var span = entry;
        if (span.StartsWith("opt:", StringComparison.Ordinal))
        {
            isOptional = true;
            span = span[4..];
        }
        if (span.StartsWith("many:", StringComparison.Ordinal))
        {
            isCollection = true;
            span = span[5..];
        }

        string? serviceKey = null;
        if (span.StartsWith("key:", StringComparison.Ordinal))
        {
            var sep = span.IndexOf('|');
            if (sep > 4)
            {
                serviceKey = span[4..sep]
                    .Replace("%7C", "|", StringComparison.Ordinal)
                    .Replace("%3B", ";", StringComparison.Ordinal)
                    .Replace("%25", "%", StringComparison.Ordinal);
                span = span[(sep + 1)..];
            }
        }

        return (span, isCollection, serviceKey, isOptional);
    }

    private static List<SingleImplementationInterfaceInfo> DetectSingleImplementationInterfaces(
        CodeGraph graph,
        IReadOnlyList<DiRegistration> registrations,
        bool sameProjectOnly = false)
    {
        var interfaces = graph.GetNodes(NodeKind.Type)
            .Where(n => n.TypeKind == TypeKind.Interface)
            .ToDictionary(n => n.Id, StringComparer.Ordinal);

        if (interfaces.Count == 0)
        {
            return [];
        }

        var implsByInterface = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        RecordDirectInterfaceImplementations(graph, interfaces, implsByInterface);
        RecordMetadataInterfaceImplementations(graph, interfaces, implsByInterface);
        BuildInheritanceMaps(graph, out var inheritsMap, out var directImplementsMap);
        RecordTransitiveInterfaceImplementations(graph, interfaces, directImplementsMap, inheritsMap, implsByInterface);

        var diRegisteredServices = registrations
            .Select(r => r.ServiceTypeId)
            .ToHashSet(StringComparer.Ordinal);
        var registrarsByService = BuildDiRegistrarsByService(registrations);
        AddDiWiringRegistrars(graph, registrarsByService);

        return BuildSingleImplementationResults(
            graph,
            interfaces,
            implsByInterface,
            inheritsMap,
            diRegisteredServices,
            registrarsByService,
            sameProjectOnly);
    }

    private static void RecordDirectInterfaceImplementations(
        CodeGraph graph,
        Dictionary<string, CodeNode> interfaces,
        Dictionary<string, HashSet<string>> implsByInterface)
    {
        // 1. Direct Implements edges
        foreach (var edge in graph.Edges)
        {
            if (edge.Kind != DependencyKind.Implements || !interfaces.ContainsKey(edge.ToId))
            {
                continue;
            }

            var fromNode = graph.FindNode(edge.FromId);
            if (fromNode is { Kind: NodeKind.Type, IsAbstract: false } && fromNode.TypeKind != TypeKind.Interface)
            {
                RecordInterfaceImplementation(implsByInterface, interfaces, edge.ToId, fromNode.Id);
            }
        }
    }

    private static void RecordMetadataInterfaceImplementations(
        CodeGraph graph,
        Dictionary<string, CodeNode> interfaces,
        Dictionary<string, HashSet<string>> implsByInterface)
    {
        // 2. Transitive interface implementations via baseTypes metadata (e.g. Concrete : AbstractBase : IService)
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (node.IsAbstract || node.TypeKind == TypeKind.Interface)
            {
                continue;
            }

            foreach (var baseTypeId in EntryPointDetectors.SplitMetadataList(node, MetadataKeys.BaseTypes))
            {
                RecordInterfaceImplementation(implsByInterface, interfaces, baseTypeId, node.Id);
            }
        }
    }

    private static void RecordInterfaceImplementation(
        Dictionary<string, HashSet<string>> implsByInterface,
        Dictionary<string, CodeNode> interfaces,
        string ifaceId,
        string concreteId)
    {
        if (!interfaces.ContainsKey(ifaceId))
        {
            return;
        }
        if (!implsByInterface.TryGetValue(ifaceId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            implsByInterface[ifaceId] = set;
        }
        set.Add(concreteId);
    }

    private static void BuildInheritanceMaps(
        CodeGraph graph,
        out Dictionary<string, List<string>> inheritsMap,
        out Dictionary<string, List<string>> directImplementsMap)
    {
        // 3. Fallback transitive resolution via Inherits + Implements edges (for synthetic graphs without baseTypes metadata)
        inheritsMap = graph.Edges
            .Where(e => e.Kind == DependencyKind.Inherits)
            .GroupBy(e => e.FromId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.ToId).ToList(), StringComparer.Ordinal);
        directImplementsMap = graph.Edges
            .Where(e => e.Kind == DependencyKind.Implements)
            .GroupBy(e => e.FromId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.ToId).ToList(), StringComparer.Ordinal);
    }

    private static void RecordTransitiveInterfaceImplementations(
        CodeGraph graph,
        Dictionary<string, CodeNode> interfaces,
        Dictionary<string, List<string>> directImplementsMap,
        Dictionary<string, List<string>> inheritsMap,
        Dictionary<string, HashSet<string>> implsByInterface)
    {
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (node.IsAbstract || node.TypeKind == TypeKind.Interface)
            {
                continue;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal) { node.Id };
            var queue = new Queue<string>();
            queue.Enqueue(node.Id);
            while (queue.Count > 0)
            {
                var curr = queue.Dequeue();
                RecordDirectImplementationsForType(directImplementsMap, interfaces, implsByInterface, curr, node.Id);
                EnqueueInheritedTypes(inheritsMap, curr, visited, queue);
            }
        }
    }

    private static void RecordDirectImplementationsForType(
        Dictionary<string, List<string>> directImplementsMap,
        Dictionary<string, CodeNode> interfaces,
        Dictionary<string, HashSet<string>> implsByInterface,
        string currentTypeId,
        string concreteTypeId)
    {
        if (!directImplementsMap.TryGetValue(currentTypeId, out var ifaces))
        {
            return;
        }
        foreach (var ifaceId in ifaces)
        {
            RecordInterfaceImplementation(implsByInterface, interfaces, ifaceId, concreteTypeId);
        }
    }

    private static void EnqueueInheritedTypes(
        Dictionary<string, List<string>> inheritsMap,
        string currentTypeId,
        HashSet<string> visited,
        Queue<string> queue)
    {
        if (!inheritsMap.TryGetValue(currentTypeId, out var bases))
        {
            return;
        }
        foreach (var b in bases)
        {
            if (visited.Add(b))
            {
                queue.Enqueue(b);
            }
        }
    }

    private static Dictionary<string, HashSet<string>> BuildDiRegistrarsByService(
        IReadOnlyList<DiRegistration> registrations)
    {
        var registrarsByService = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var reg in registrations)
        {
            var registeredByTypeId = reg.RegisteredByTypeId;
            if (string.IsNullOrWhiteSpace(registeredByTypeId)) continue;
            AddRegistrarByService(registrarsByService, reg, registeredByTypeId);
        }
        return registrarsByService;
    }

    private static void AddRegistrarByService(
        Dictionary<string, HashSet<string>> registrarsByService,
        DiRegistration reg,
        string registeredByTypeId)
    {
        if (!registrarsByService.TryGetValue(reg.ServiceTypeId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            registrarsByService[reg.ServiceTypeId] = set;
        }
        set.Add(registeredByTypeId);
        if (!string.IsNullOrWhiteSpace(reg.ProjectName))
        {
            if (!registeredByTypeId.Contains('.', StringComparison.Ordinal))
            {
                set.Add($"{reg.ProjectName}.{registeredByTypeId}");
            }
            else if (registeredByTypeId.StartsWith(reg.ProjectName + ".", StringComparison.Ordinal))
            {
                var stripped = registeredByTypeId[(reg.ProjectName.Length + 1)..];
                if (!stripped.Contains('.', StringComparison.Ordinal))
                {
                    set.Add(stripped);
                }
            }
        }
    }

    private static void AddDiWiringRegistrars(
        CodeGraph graph,
        Dictionary<string, HashSet<string>> registrarsByService)
    {
        // Also include DI wiring types that only called RemoveAll<T>() / Clear() on a service
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            foreach (var wiredSvc in EntryPointDetectors.SplitMetadataList(node, MetadataKeys.DiWiringServices))
            {
                if (!registrarsByService.TryGetValue(wiredSvc, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    registrarsByService[wiredSvc] = set;
                }
                set.Add(node.Id);
            }
        }
    }

    private static List<SingleImplementationInterfaceInfo> BuildSingleImplementationResults(
        CodeGraph graph,
        Dictionary<string, CodeNode> interfaces,
        Dictionary<string, HashSet<string>> implsByInterface,
        Dictionary<string, List<string>> inheritsMap,
        HashSet<string> diRegisteredServices,
        Dictionary<string, HashSet<string>> registrarsByService,
        bool sameProjectOnly)
    {
        var results = new List<SingleImplementationInterfaceInfo>();
        foreach (var (ifaceId, implSet) in implsByInterface)
        {
            if (implSet.Count != 1)
            {
                continue;
            }

            var implId = implSet.First();
            var excludedHierarchyTypes = BuildExcludedHierarchyTypes(graph, ifaceId, implId, inheritsMap);
            registrarsByService.TryGetValue(ifaceId, out var registrars);
            var consumerCount = CountInterfaceConsumers(graph, ifaceId, registrars, excludedHierarchyTypes);
            var isRegistered = IsDiRegisteredInterface(ifaceId, diRegisteredServices);
            var (info, isCrossProject) = BuildSingleImplementationInfo(
                graph,
                interfaces[ifaceId],
                implId,
                isRegistered,
                consumerCount);
            if (sameProjectOnly && isCrossProject)
            {
                continue;
            }

            results.Add(info);
        }

        return results
            .OrderByDescending(r => r.ConsumerCount)
            .ThenBy(r => r.InterfaceTypeId, StringComparer.Ordinal)
            .ToList();
    }

    private static HashSet<string> BuildExcludedHierarchyTypes(
        CodeGraph graph,
        string ifaceId,
        string implId,
        Dictionary<string, List<string>> inheritsMap)
    {
        // Exclude derived interfaces and base types in the implementation's inheritance chain from consumer counts
        var excludedHierarchyTypes = new HashSet<string>(StringComparer.Ordinal) { implId };
        foreach (var e in graph.GetIncoming(ifaceId))
        {
            if (e.Kind == DependencyKind.Implements)
            {
                excludedHierarchyTypes.Add(e.FromId);
            }
        }
        if (graph.FindNode(implId) is { } implNode)
        {
            foreach (var bt in EntryPointDetectors.SplitMetadataList(implNode, MetadataKeys.BaseTypes))
            {
                excludedHierarchyTypes.Add(bt);
            }
        }
        if (inheritsMap.TryGetValue(implId, out var directBases))
        {
            var baseQueue = new Queue<string>(directBases);
            while (baseQueue.Count > 0)
            {
                var b = baseQueue.Dequeue();
                if (excludedHierarchyTypes.Add(b) && inheritsMap.TryGetValue(b, out var nextBases))
                {
                    foreach (var nb in nextBases) baseQueue.Enqueue(nb);
                }
            }
        }
        return excludedHierarchyTypes;
    }

    private static int CountInterfaceConsumers(
        CodeGraph graph,
        string ifaceId,
        HashSet<string>? registrars,
        HashSet<string> excludedHierarchyTypes)
    {
        return graph.GetIncoming(ifaceId)
            .Where(e => e.Kind != DependencyKind.Implements && e.Kind != DependencyKind.ProjectReference)
            .Where(e => !(registrars is not null &&
                          registrars.Contains(e.FromId) &&
                          e.Kind is DependencyKind.GenericArgument or DependencyKind.TypeReference))
            .Select(e => e.FromId)
            .Where(from => !excludedHierarchyTypes.Contains(from))
            .Distinct(StringComparer.Ordinal)
            .Count();
    }

    private static bool IsDiRegisteredInterface(string ifaceId, HashSet<string> diRegisteredServices)
    {
        if (diRegisteredServices.Contains(ifaceId))
        {
            return true;
        }
        return TryParseGenericSignature(ifaceId, out var ifaceGen) &&
               diRegisteredServices.Any(s => TryParseGenericSignature(s, out var sg) && sg == ifaceGen);
    }

    private static (SingleImplementationInterfaceInfo Info, bool IsCrossProject) BuildSingleImplementationInfo(
        CodeGraph graph,
        CodeNode ifaceNode,
        string implId,
        bool isRegistered,
        int consumerCount)
    {
        var implNodeForProject = graph.FindNode(implId);
        var ifaceProject = string.IsNullOrWhiteSpace(ifaceNode.ProjectName) ? null : ifaceNode.ProjectName;
        var implProject = implNodeForProject is not null && !string.IsNullOrWhiteSpace(implNodeForProject.ProjectName)
            ? implNodeForProject.ProjectName
            : null;
        var isCrossProject = ifaceProject is not null &&
                             implProject is not null &&
                             !string.Equals(ifaceProject, implProject, StringComparison.OrdinalIgnoreCase);

        var info = new SingleImplementationInterfaceInfo(
            InterfaceTypeId: ifaceNode.Id,
            ImplementationTypeId: implId,
            IsDiRegistered: isRegistered,
            ConsumerCount: consumerCount,
            Location: ifaceNode.Location,
            IsCrossProject: isCrossProject,
            InterfaceProjectName: ifaceProject,
            ImplementationProjectName: implProject);
        return (info, isCrossProject);
    }

    private static readonly HashSet<string> UnresolvableScalarTypes = new(StringComparer.Ordinal)
    {
        "System.String", "string",
        "System.Object", "object",
        "System.Boolean", "bool",
        "System.Byte", "byte",
        "System.SByte", "sbyte",
        "System.Int16", "short",
        "System.UInt16", "ushort",
        "System.Int32", "int",
        "System.UInt32", "uint",
        "System.Int64", "long",
        "System.UInt64", "ulong",
        "System.IntPtr", "nint",
        "System.UIntPtr", "nuint",
        "System.Half",
        "System.Single", "float",
        "System.Double", "double",
        "System.Decimal", "decimal",
        "System.Char", "char",
        "System.Guid",
        "System.DateTime",
        "System.DateTimeOffset",
        "System.TimeSpan",
        "System.DateOnly",
        "System.TimeOnly",
        "System.Uri",
        "System.Type",
        "System.Version"
    };

    private static bool HasUnresolvableScalarParam(
        List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> candidate,
        string? containerScope,
        Dictionary<(string ServiceTypeId, string? ServiceKey, string? ContainerScope), List<DiRegistration>> regsByService,
        Dictionary<(string BaseName, int Arity, string? ServiceKey, string? ContainerScope), List<DiRegistration>> openGenericRegs)
    {
        foreach (var (paramTypeId, isCollection, serviceKey, isOptional) in candidate)
        {
            if (isOptional || isCollection || (serviceKey is null && ScopeSafeServiceTypes.Contains(paramTypeId)))
            {
                continue;
            }
            if (ResolveRegistrations(paramTypeId, isCollection, serviceKey, containerScope, regsByService, openGenericRegs).Count > 0)
            {
                continue;
            }
            if (IsUnresolvablePrimitiveOrScalarType(paramTypeId))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsUnresolvablePrimitiveOrScalarType(string typeId)
    {
        if (string.IsNullOrWhiteSpace(typeId)) return false;
        var clean = typeId.TrimEnd('?');
        if (clean.EndsWith("[]", StringComparison.Ordinal))
        {
            return true;
        }
        if (UnresolvableScalarTypes.Contains(clean))
        {
            return true;
        }
        if (clean.StartsWith("System.Nullable<", StringComparison.Ordinal) && clean.EndsWith('>'))
        {
            var inner = clean["System.Nullable<".Length..^1].Trim();
            return UnresolvableScalarTypes.Contains(inner);
        }
        return false;
    }

    private static void AddToBucket<TKey>(Dictionary<TKey, List<DiRegistration>> map, TKey key, DiRegistration reg) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(reg);
    }

    private static readonly HashSet<string> BuiltInPrimitiveKeywords = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "char", "decimal", "double", "float",
        "int", "uint", "long", "ulong", "short", "ushort", "nint", "nuint",
        "object", "string", "void", "dynamic"
    };

    private static bool TryParseOpenGenericSignature(string typeId, CodeGraph graph, out (string BaseName, int Arity) key)
    {
        if (!TryParseGenericSignature(typeId, out key))
        {
            return false;
        }

        // Open generic parameters are empty (<,>) or unqualified type parameters (T, TKey, TValue) —
        // never dotted types, C# built-in keywords (int, string), arrays/nullables, or concrete global-namespace types in the graph.
        var lt = typeId.IndexOf('<');
        var gt = typeId.LastIndexOf('>');
        var inner = typeId[(lt + 1)..gt];
        var args = SplitTopLevelGenericArgs(inner);
        return args.All(a =>
            string.IsNullOrEmpty(a) ||
            (!a.Contains('.', StringComparison.Ordinal) &&
             !a.Contains('<', StringComparison.Ordinal) &&
             !a.EndsWith(']') &&
             !a.EndsWith('?') &&
             !BuiltInPrimitiveKeywords.Contains(a) &&
             graph.FindNode(a) is null));
    }

    private static bool TryParseGenericSignature(string typeId, out (string BaseName, int Arity) key)
    {
        var lt = typeId.IndexOf('<');
        var gt = typeId.LastIndexOf('>');
        if (lt > 0 && gt > lt)
        {
            var baseName = typeId[..lt];
            var inner = typeId[(lt + 1)..gt];
            var arity = SplitTopLevelGenericArgs(inner).Count;
            key = (baseName, arity);
            return true;
        }

        key = default;
        return false;
    }

    private static List<string> SplitTopLevelGenericArgs(string inner)
    {
        var result = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '<') depth++;
            else if (inner[i] == '>') depth--;
            else if (inner[i] == ',' && depth == 0)
            {
                result.Add(inner[start..i].Trim());
                start = i + 1;
            }
        }
        result.Add(inner[start..].Trim());
        return result;
    }

    private static CodeNode? FindTypeNode(CodeGraph graph, string typeId)
    {
        var exact = graph.FindNode(typeId);
        if (exact is not null)
        {
            return exact;
        }

        if (TryParseGenericSignature(typeId, out var sig))
        {
            foreach (var n in graph.GetNodes(NodeKind.Type))
            {
                if (TryParseGenericSignature(n.Id, out var nodeSig) && nodeSig == sig)
                {
                    return n;
                }
            }
        }

        return null;
    }

    private static (string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional) ApplyGenericSubstitution(
        (string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional) entry,
        IReadOnlyDictionary<string, string>? subst) =>
        subst is { Count: > 0 }
            ? (SubstituteTypeArguments(entry.TypeId, subst), entry.IsCollection, entry.ServiceKey, entry.IsOptional)
            : entry;

    private static bool HasExhaustiveIfElsePair(IEnumerable<string> branchScopes)
    {
        var seenTrue = new HashSet<string>(StringComparer.Ordinal);
        var seenElse = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scope in branchScopes)
        {
            var bar = scope.IndexOf('|');
            if (bar < 0) continue;
            var remainder = scope[(bar + 1)..];
            // Only direct top-level if/else pairs (no nested '/') guarantee full execution coverage
            if (remainder.Contains('/', StringComparison.Ordinal) || !remainder.StartsWith("if:", StringComparison.Ordinal))
            {
                continue;
            }

            var filePrefix = scope[..(bar + 1)];
            if (remainder.EndsWith(":T", StringComparison.Ordinal))
            {
                var key = filePrefix + remainder[..^2];
                if (seenElse.Contains(key)) return true;
                seenTrue.Add(key);
            }
            else if (remainder.EndsWith(":E", StringComparison.Ordinal))
            {
                var key = filePrefix + remainder[..^2];
                if (seenTrue.Contains(key)) return true;
                seenElse.Add(key);
            }
        }
        return false;
    }

    private static Dictionary<string, string>? BuildGenericSubstitutionForImpl(
        string closedSourceTypeId,
        string implTypeId,
        CodeGraph graph)
    {
        if (!TryParseGenericSignature(closedSourceTypeId, out _) ||
            TryParseOpenGenericSignature(closedSourceTypeId, graph, out _))
        {
            return null;
        }

        var concreteArgs = ExtractConcreteGenericArgs(closedSourceTypeId);
        if (concreteArgs is null)
        {
            return null;
        }

        var implArgs = ResolveImplGenericArgs(implTypeId, graph, requireOpenGeneric: true);
        return BuildGenericParameterMap(implArgs, concreteArgs);
    }

    private static Dictionary<string, string>? BuildGenericSubstitution(
        string requestedTypeId,
        string registeredServiceTypeId,
        string registeredImplTypeId,
        CodeGraph graph)
    {
        if (!TryParseOpenGenericSignature(registeredServiceTypeId, graph, out var openSvcSig) ||
            !TryParseGenericSignature(requestedTypeId, out var reqSig) ||
            reqSig != openSvcSig)
        {
            return null;
        }

        var concreteArgs = ExtractConcreteGenericArgs(requestedTypeId);
        if (concreteArgs is null)
        {
            return null;
        }

        // Resolve implementation type parameter names from the implementation type ID (or its graph node if unbound `Impl<>`)
        var implArgs = ResolveImplGenericArgs(registeredImplTypeId, graph, requireOpenGeneric: false);
        return BuildGenericParameterMap(implArgs, concreteArgs);
    }

    private static List<string>? ExtractConcreteGenericArgs(string typeId)
    {
        var args = ExtractGenericArgs(typeId);
        if (args.Count == 0 || args.Any(string.IsNullOrEmpty))
        {
            return null;
        }
        return args;
    }

    private static List<string> ResolveImplGenericArgs(string implTypeId, CodeGraph graph, bool requireOpenGeneric)
    {
        var implArgs = ExtractGenericArgs(implTypeId);
        var needsFallback = implArgs.Count == 0 || implArgs.All(string.IsNullOrEmpty);
        if (requireOpenGeneric && !needsFallback && !TryParseOpenGenericSignature(implTypeId, graph, out _))
        {
            needsFallback = true;
        }
        if (needsFallback)
        {
            var implNode = FindTypeNode(graph, implTypeId);
            if (implNode is not null)
            {
                implArgs = ExtractGenericArgs(implNode.Id);
            }
        }
        return implArgs;
    }

    private static Dictionary<string, string>? BuildGenericParameterMap(List<string> implArgs, List<string> concreteArgs)
    {
        if (implArgs.Count != concreteArgs.Count)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < implArgs.Count; i++)
        {
            var paramName = implArgs[i];
            if (!string.IsNullOrEmpty(paramName) &&
                !string.Equals(paramName, concreteArgs[i], StringComparison.Ordinal))
            {
                map[paramName] = concreteArgs[i];
            }
        }

        return map.Count > 0 ? map : null;
    }

    private static List<string> ExtractGenericArgs(string typeId)
    {
        var lt = typeId.IndexOf('<');
        var gt = typeId.LastIndexOf('>');
        if (lt <= 0 || gt <= lt)
        {
            return [];
        }
        return SplitTopLevelGenericArgs(typeId[(lt + 1)..gt]);
    }

    private static string SubstituteTypeArguments(string typeId, IReadOnlyDictionary<string, string>? subst)
    {
        if (subst is null || subst.Count == 0 || string.IsNullOrWhiteSpace(typeId))
        {
            return typeId;
        }

        if (typeId.EndsWith("[]", StringComparison.Ordinal))
        {
            return SubstituteTypeArguments(typeId[..^2], subst) + "[]";
        }
        if (typeId.EndsWith('?'))
        {
            return SubstituteTypeArguments(typeId[..^1], subst) + "?";
        }

        if (subst.TryGetValue(typeId, out var direct))
        {
            return direct;
        }

        var lt = typeId.IndexOf('<');
        var gt = typeId.LastIndexOf('>');
        if (lt > 0 && gt > lt)
        {
            var args = SplitTopLevelGenericArgs(typeId[(lt + 1)..gt]);
            var changed = false;
            for (var i = 0; i < args.Count; i++)
            {
                var next = SubstituteTypeArguments(args[i], subst);
                if (!string.Equals(next, args[i], StringComparison.Ordinal))
                {
                    args[i] = next;
                    changed = true;
                }
            }
            if (changed)
            {
                return $"{typeId[..lt]}<{string.Join(", ", args)}>{typeId[(gt + 1)..]}";
            }
        }

        return typeId;
    }
}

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
            AddToBucket(regsByService, (reg.ServiceTypeId, reg.ServiceKey, reg.ContainerScope), reg);
            if (TryParseOpenGenericSignature(reg.ServiceTypeId, graph, out var openKey))
            {
                AddToBucket(openGenericRegs, (openKey.BaseName, openKey.Arity, reg.ServiceKey, reg.ContainerScope), reg);
            }
        }

        var issues = new List<CaptiveDependencyIssue>();
        var seenIssues = new HashSet<(string Consumer, string Dep, string? ServiceKey, string Impl)>();

        foreach (var rootReg in registrations.Where(r => r.Lifetime == ServiceLifetimeKind.Singleton))
        {
            var containerScope = rootReg.ContainerScope;
            var consumerImplId = rootReg.ImplementationTypeId;
            var rootSubst = BuildGenericSubstitutionForImpl(rootReg.ServiceTypeId, consumerImplId, graph);
            var resolvedRootImplId = rootSubst is { Count: > 0 }
                ? SubstituteTypeArguments(consumerImplId, rootSubst)
                : consumerImplId;
            var visitedImpls = new HashSet<(string ResolvedImplId, string? ServiceTypeId, string? ServiceKey, bool IsFactory, string? LocFile, int LocLine)>
            {
                (resolvedRootImplId, rootReg.ServiceTypeId, rootReg.ServiceKey, rootReg.IsFactoryOrInstance, rootReg.Location?.FilePath, rootReg.Location?.Line ?? 0)
            };
            var visitedActivated = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<(string CurrentImplId, string Path, IReadOnlyList<string>? FactoryDeps, bool IsFactoryOrInstance, bool ViaActivatorUtilities, HashSet<string>? SuppliedArgTypes, IReadOnlyDictionary<string, string>? GenericSubst)>();
            queue.Enqueue((consumerImplId, $"{resolvedRootImplId} (Singleton)", rootReg.FactoryDependencyTypeIds, rootReg.IsFactoryOrInstance, false, null, rootSubst));

            while (queue.Count > 0)
            {
                var (currentImpl, currentPath, factoryDeps, isFactoryOrInstance, viaActivatorUtilities, suppliedArgTypes, genericSubst) = queue.Dequeue();
                // For factory-lambda or pre-constructed instance registrations, DI does NOT resolve the implementation's
                // constructor parameters — only explicit IServiceProvider.GetService/GetRequiredService calls inside the factory.
                var parsedFactoryDeps = factoryDeps is { Count: > 0 }
                    ? factoryDeps.Select(ParseCtorParamEntry).Select(p => ApplyGenericSubstitution(p, genericSubst))
                    : Enumerable.Empty<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)>();
                var deps = isFactoryOrInstance
                    ? parsedFactoryDeps
                    : (factoryDeps is { Count: > 0 }
                        ? GetConstructorDependencies(graph, currentImpl, containerScope, regsByService, openGenericRegs, viaActivatorUtilities, suppliedArgTypes, genericSubst).Concat(parsedFactoryDeps)
                        : GetConstructorDependencies(graph, currentImpl, containerScope, regsByService, openGenericRegs, viaActivatorUtilities, suppliedArgTypes, genericSubst));

                foreach (var (paramTypeId, isCollection, serviceKey, _) in deps)
                {
                    if (paramTypeId.StartsWith("activate:", StringComparison.Ordinal))
                    {
                        var activatePayload = paramTypeId["activate:".Length..];
                        string activatedTypeId;
                        HashSet<string>? nextSupplied = null;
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
                        }
                        activatedTypeId = SubstituteTypeArguments(activatedTypeId, genericSubst);

                        var activateKey = nextSupplied is { Count: > 0 }
                            ? $"{activatedTypeId}|supplied:{string.Join(",", nextSupplied.OrderBy(x => x, StringComparer.Ordinal))}"
                            : activatedTypeId;
                        if (visitedActivated.Add(activateKey))
                        {
                            var activatedNode = FindTypeNode(graph, activatedTypeId);
                            var activatedImplId = activatedNode?.Id ?? activatedTypeId;
                            var activateSubst = BuildGenericSubstitutionForImpl(activatedTypeId, activatedImplId, graph);
                            var nextPath = $"{currentPath} -> ActivatorUtilities.CreateInstance<{activatedTypeId}>()";
                            queue.Enqueue((activatedImplId, nextPath, null, false, true, nextSupplied, activateSubst));
                        }
                        continue;
                    }

                    if (serviceKey is null && ScopeSafeServiceTypes.Contains(paramTypeId))
                    {
                        continue;
                    }

                    var targetRegs = ResolveRegistrations(paramTypeId, isCollection, serviceKey, containerScope, regsByService, openGenericRegs);
                    foreach (var targetReg in targetRegs)
                    {
                        var childSubst = BuildGenericSubstitution(paramTypeId, targetReg.ServiceTypeId, targetReg.ImplementationTypeId, graph)
                            ?? BuildGenericSubstitutionForImpl(paramTypeId, targetReg.ImplementationTypeId, graph)
                            ?? BuildGenericSubstitutionForImpl(targetReg.ServiceTypeId, targetReg.ImplementationTypeId, graph);
                        var resolvedImplId = childSubst is { Count: > 0 }
                            ? SubstituteTypeArguments(targetReg.ImplementationTypeId, childSubst)
                            : targetReg.ImplementationTypeId;
                        var depLabel = serviceKey is not null ? $"{paramTypeId}[key={serviceKey}]" : paramTypeId;
                        if (targetReg.Lifetime == ServiceLifetimeKind.Scoped)
                        {
                            if (seenIssues.Add((consumerImplId, paramTypeId, serviceKey, resolvedImplId)))
                            {
                                var consumerNode = graph.FindNode(consumerImplId);
                                var fullPath = $"{currentPath} -> {depLabel} => {resolvedImplId} (Scoped)";
                                issues.Add(new CaptiveDependencyIssue(
                                    ConsumerTypeId: consumerImplId,
                                    ConsumerLifetime: ServiceLifetimeKind.Singleton,
                                    DependencyTypeId: paramTypeId,
                                    DependencyLifetime: ServiceLifetimeKind.Scoped,
                                    ResolvedImplementationTypeId: resolvedImplId,
                                    DependencyPath: fullPath,
                                    Location: rootReg.Location ?? consumerNode?.Location));
                            }
                        }
                        else if (targetReg.Lifetime is ServiceLifetimeKind.Transient or ServiceLifetimeKind.Singleton)
                        {
                            var stateKey = targetReg.IsFactoryOrInstance
                                ? (resolvedImplId, targetReg.ServiceTypeId, targetReg.ServiceKey, true, targetReg.Location?.FilePath, targetReg.Location?.Line ?? 0)
                                : (resolvedImplId, (string?)null, (string?)null, false, (string?)null, 0);
                            if (visitedImpls.Add(stateKey))
                            {
                                var nextPath = $"{currentPath} -> {depLabel} => {resolvedImplId} ({targetReg.Lifetime})";
                                queue.Enqueue((targetReg.ImplementationTypeId, nextPath, targetReg.FactoryDependencyTypeIds, targetReg.IsFactoryOrInstance, false, null, childSubst));
                            }
                        }
                    }
                }
            }
        }

        return issues
            .OrderBy(i => i.ConsumerTypeId, StringComparer.Ordinal)
            .ThenBy(i => i.DependencyTypeId, StringComparer.Ordinal)
            .ToList();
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

        if (isCollection)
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

        if (regsByService.TryGetValue((paramTypeId, serviceKey, containerScope), out var exact))
        {
            return SelectEffectiveRegistrations(exact, isCollection);
        }

        // KeyedService.AnyKey matches keyed requests only, never unkeyed requests
        if (serviceKey is not null && regsByService.TryGetValue((paramTypeId, "<any-key>", containerScope), out var anyKeyExact))
        {
            return SelectEffectiveRegistrations(anyKeyExact, isCollection);
        }

        // Fall back to open generic registration (e.g. typeof(IRepository<>) for IRepository<Order>)
        if (TryParseGenericSignature(paramTypeId, out var genericKey))
        {
            if (openGenericRegs.TryGetValue((genericKey.BaseName, genericKey.Arity, serviceKey, containerScope), out var openMatches))
            {
                return SelectEffectiveRegistrations(openMatches, isCollection);
            }

            if (serviceKey is not null &&
                openGenericRegs.TryGetValue((genericKey.BaseName, genericKey.Arity, "<any-key>", containerScope), out var anyKeyOpen))
            {
                return SelectEffectiveRegistrations(anyKeyOpen, isCollection);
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
        var lastUnconditionalAddIdx = -1;
        for (var i = bucket.Count - 1; i >= 0; i--)
        {
            if (bucket[i].BranchScope is null && !bucket[i].IsTryAdd)
            {
                lastUnconditionalAddIdx = i;
                break;
            }
        }

        if (lastUnconditionalAddIdx >= 0)
        {
            if (lastUnconditionalAddIdx == bucket.Count - 1)
            {
                return [bucket[^1]];
            }

            var priorUnconditional = bucket[lastUnconditionalAddIdx];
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

        // No unconditional non-TryAdd registration exists. Evaluate forward:
        // conditional branches accumulate independently; the first unconditional TryAdd acts as fallback
        // for paths where no prior branch executed, and blocks all subsequent TryAdd calls.
        var byBranch = new Dictionary<string, DiRegistration>(StringComparer.Ordinal);
        DiRegistration? firstUnconditionalTryAdd = null;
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

        var selected = byBranch.Values.ToList();
        if (firstUnconditionalTryAdd is not null)
        {
            selected.Add(firstUnconditionalTryAdd);
        }
        return selected.Count > 0 ? selected : [bucket[^1]];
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
        static bool IsExplicitlySupplied(string paramTypeId, string? serviceKey, HashSet<string>? supplied) =>
            serviceKey is null && supplied is { Count: > 0 } && supplied.Contains(paramTypeId);

        IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> FilterSupplied(
            IEnumerable<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> parameters) =>
            suppliedArgTypes is { Count: > 0 }
                ? parameters.Where(p => !IsExplicitlySupplied(p.TypeId, p.ServiceKey, suppliedArgTypes))
                : parameters;

        List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> ApplySubst(
            List<(string TypeId, bool IsCollection, string? ServiceKey, bool IsOptional)> parameters) =>
            genericSubst is { Count: > 0 }
                ? parameters.Select(p => ApplyGenericSubstitution(p, genericSubst)).ToList()
                : parameters;

        var node = FindTypeNode(graph, typeId);
        // [ActivatorUtilitiesConstructor] applies ONLY to ActivatorUtilities.CreateInstance, NOT standard ServiceProvider activation.
        if (viaActivatorUtilities && node?.Metadata is not null && node.Metadata.TryGetValue(MetadataKeys.ActivatorCtorParamTypes, out var activatorRaw))
        {
            return FilterSupplied(ApplySubst(ParseCtorParamList(activatorRaw)));
        }

        if (node?.Metadata is not null && node.Metadata.TryGetValue(MetadataKeys.CtorParamSets, out var rawSets))
        {
            var ctorCandidates = rawSets.Split("||", StringSplitOptions.None)
                .Select(s => ApplySubst(ParseCtorParamList(s)))
                .ToList();

            // Select the longest constructor whose non-optional in-graph parameters can all be satisfied by the container (or explicit ActivatorUtilities args)
            foreach (var candidate in ctorCandidates)
            {
                var allSatisfiable = true;
                foreach (var (paramTypeId, isCollection, serviceKey, isOptional) in candidate)
                {
                    if (isOptional || isCollection ||
                        (serviceKey is null && ScopeSafeServiceTypes.Contains(paramTypeId)) ||
                        IsExplicitlySupplied(paramTypeId, serviceKey, suppliedArgTypes))
                    {
                        continue;
                    }

                    if (ResolveRegistrations(paramTypeId, isCollection, serviceKey, containerScope, regsByService, openGenericRegs).Count > 0)
                    {
                        continue;
                    }

                    // Solution types present in the graph that are NOT registered, or CLR primitive/scalar/array types
                    // that MS.DI never provides unless explicitly registered, cannot be satisfied by the container.
                    if (graph.FindNode(paramTypeId) is not null || IsUnresolvablePrimitiveOrScalarType(paramTypeId))
                    {
                        allSatisfiable = false;
                        break;
                    }
                }

                if (allSatisfiable)
                {
                    return FilterSupplied(candidate);
                }
            }

            if (ctorCandidates.Count > 0)
            {
                // If EVERY constructor requires an unresolvable CLR primitive/scalar/array (e.g. string, int)
                // that is not registered in DI, MS.DI cannot activate this type at all — do not emit a false captive.
                var allBlockedByUnresolvableScalar = ctorCandidates.All(c =>
                    HasUnresolvableScalarParam(FilterSupplied(c).ToList(), containerScope, regsByService, openGenericRegs));
                return allBlockedByUnresolvableScalar ? [] : FilterSupplied(ctorCandidates[0]);
            }
        }

        if (node?.Metadata is not null && node.Metadata.TryGetValue(MetadataKeys.CtorParamTypes, out var raw))
        {
            // Key is present (even if empty "") -> exact Roslyn constructor metadata; never fall back to method parameters
            var singleCtor = FilterSupplied(ApplySubst(ParseCtorParamList(raw))).ToList();
            if (!viaActivatorUtilities && HasUnresolvableScalarParam(singleCtor, containerScope, regsByService, openGenericRegs))
            {
                return [];
            }
            return singleCtor;
        }

        // Fallback for synthetic graphs without ctorParamTypes metadata
        return FilterSupplied(ApplySubst(graph.GetOutgoing(node?.Id ?? typeId)
            .Where(e => e.Kind == DependencyKind.Parameter)
            .Select(e => e.ToId)
            .Distinct(StringComparer.Ordinal)
            .Select(id => (id, false, (string?)null, false))
            .ToList()));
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

        void RecordImpl(string ifaceId, string concreteId)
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
                RecordImpl(edge.ToId, fromNode.Id);
            }
        }

        // 2. Transitive interface implementations via baseTypes metadata (e.g. Concrete : AbstractBase : IService)
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (node.IsAbstract || node.TypeKind == TypeKind.Interface)
            {
                continue;
            }

            foreach (var baseTypeId in EntryPointDetectors.SplitMetadataList(node, MetadataKeys.BaseTypes))
            {
                RecordImpl(baseTypeId, node.Id);
            }
        }

        // 3. Fallback transitive resolution via Inherits + Implements edges (for synthetic graphs without baseTypes metadata)
        var inheritsMap = graph.Edges
            .Where(e => e.Kind == DependencyKind.Inherits)
            .GroupBy(e => e.FromId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.ToId).ToList(), StringComparer.Ordinal);
        var directImplementsMap = graph.Edges
            .Where(e => e.Kind == DependencyKind.Implements)
            .GroupBy(e => e.FromId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(e => e.ToId).ToList(), StringComparer.Ordinal);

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
                if (directImplementsMap.TryGetValue(curr, out var ifaces))
                {
                    foreach (var ifaceId in ifaces)
                    {
                        RecordImpl(ifaceId, node.Id);
                    }
                }
                if (inheritsMap.TryGetValue(curr, out var bases))
                {
                    foreach (var b in bases)
                    {
                        if (visited.Add(b))
                        {
                            queue.Enqueue(b);
                        }
                    }
                }
            }
        }

        var diRegisteredServices = registrations
            .Select(r => r.ServiceTypeId)
            .ToHashSet(StringComparer.Ordinal);
        var registrarsByService = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var reg in registrations)
        {
            if (string.IsNullOrWhiteSpace(reg.RegisteredByTypeId)) continue;
            if (!registrarsByService.TryGetValue(reg.ServiceTypeId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                registrarsByService[reg.ServiceTypeId] = set;
            }
            set.Add(reg.RegisteredByTypeId);
            if (!string.IsNullOrWhiteSpace(reg.ProjectName))
            {
                if (!reg.RegisteredByTypeId.Contains('.', StringComparison.Ordinal))
                {
                    set.Add($"{reg.ProjectName}.{reg.RegisteredByTypeId}");
                }
                else if (reg.RegisteredByTypeId.StartsWith(reg.ProjectName + ".", StringComparison.Ordinal))
                {
                    var stripped = reg.RegisteredByTypeId[(reg.ProjectName.Length + 1)..];
                    if (!stripped.Contains('.', StringComparison.Ordinal))
                    {
                        set.Add(stripped);
                    }
                }
            }
        }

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

        var results = new List<SingleImplementationInterfaceInfo>();
        foreach (var (ifaceId, implSet) in implsByInterface)
        {
            if (implSet.Count != 1)
            {
                continue;
            }

            var implId = implSet.First();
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

            registrarsByService.TryGetValue(ifaceId, out var registrars);
            var consumerCount = graph.GetIncoming(ifaceId)
                .Where(e => e.Kind != DependencyKind.Implements && e.Kind != DependencyKind.ProjectReference)
                .Where(e => !(registrars is not null &&
                              registrars.Contains(e.FromId) &&
                              e.Kind is DependencyKind.GenericArgument or DependencyKind.TypeReference))
                .Select(e => e.FromId)
                .Where(from => !excludedHierarchyTypes.Contains(from))
                .Distinct(StringComparer.Ordinal)
                .Count();

            var isRegistered = diRegisteredServices.Contains(ifaceId) ||
                (TryParseGenericSignature(ifaceId, out var ifaceGen) &&
                 diRegisteredServices.Any(s => TryParseGenericSignature(s, out var sg) && sg == ifaceGen));

            var ifaceNode = interfaces[ifaceId];
            var implNodeForProject = graph.FindNode(implId);
            var ifaceProject = string.IsNullOrWhiteSpace(ifaceNode.ProjectName) ? null : ifaceNode.ProjectName;
            var implProject = implNodeForProject is not null && !string.IsNullOrWhiteSpace(implNodeForProject.ProjectName)
                ? implNodeForProject.ProjectName
                : null;
            var isCrossProject = ifaceProject is not null &&
                                 implProject is not null &&
                                 !string.Equals(ifaceProject, implProject, StringComparison.OrdinalIgnoreCase);

            if (sameProjectOnly && isCrossProject)
            {
                continue;
            }

            results.Add(new SingleImplementationInterfaceInfo(
                InterfaceTypeId: ifaceId,
                ImplementationTypeId: implId,
                IsDiRegistered: isRegistered,
                ConsumerCount: consumerCount,
                Location: ifaceNode.Location,
                IsCrossProject: isCrossProject,
                InterfaceProjectName: ifaceProject,
                ImplementationProjectName: implProject));
        }

        return results
            .OrderByDescending(r => r.ConsumerCount)
            .ThenBy(r => r.InterfaceTypeId, StringComparer.Ordinal)
            .ToList();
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
        if (!TryParseGenericSignature(closedSourceTypeId, out var closedSig) ||
            TryParseOpenGenericSignature(closedSourceTypeId, graph, out _))
        {
            return null;
        }

        var concreteArgs = ExtractGenericArgs(closedSourceTypeId);
        if (concreteArgs.Count == 0 || concreteArgs.Any(string.IsNullOrEmpty))
        {
            return null;
        }

        var implArgs = ExtractGenericArgs(implTypeId);
        if (implArgs.Count == 0 || implArgs.All(string.IsNullOrEmpty) || !TryParseOpenGenericSignature(implTypeId, graph, out _))
        {
            var implNode = FindTypeNode(graph, implTypeId);
            if (implNode is not null)
            {
                implArgs = ExtractGenericArgs(implNode.Id);
            }
        }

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

        var concreteArgs = ExtractGenericArgs(requestedTypeId);
        if (concreteArgs.Count == 0 || concreteArgs.Any(string.IsNullOrEmpty))
        {
            return null;
        }

        // Resolve implementation type parameter names from the implementation type ID (or its graph node if unbound `Impl<>`)
        var implArgs = ExtractGenericArgs(registeredImplTypeId);
        if (implArgs.Count == 0 || implArgs.All(string.IsNullOrEmpty))
        {
            var implNode = FindTypeNode(graph, registeredImplTypeId);
            if (implNode is not null)
            {
                implArgs = ExtractGenericArgs(implNode.Id);
            }
        }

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

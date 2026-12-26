using System.Globalization;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Extracts ASP.NET / Microsoft.Extensions.DependencyInjection registrations (AddSingleton/AddScoped/AddTransient/AddHostedService)
/// and Minimal API handler references (MapGet/MapPost/etc.) from Roslyn compilations.
/// </summary>
internal static class DiRegistrationExtractor
{
    private static readonly Dictionary<string, ServiceLifetimeKind> LifetimeByMethod = new(StringComparer.Ordinal)
    {
        ["AddSingleton"] = ServiceLifetimeKind.Singleton,
        ["TryAddSingleton"] = ServiceLifetimeKind.Singleton,
        ["AddKeyedSingleton"] = ServiceLifetimeKind.Singleton,
        ["TryAddKeyedSingleton"] = ServiceLifetimeKind.Singleton,
        ["AddHostedService"] = ServiceLifetimeKind.Singleton,
        ["AddExceptionHandler"] = ServiceLifetimeKind.Singleton,
        ["AddDbContextFactory"] = ServiceLifetimeKind.Singleton,
        ["AddPooledDbContextFactory"] = ServiceLifetimeKind.Singleton,
        ["AddScoped"] = ServiceLifetimeKind.Scoped,
        ["TryAddScoped"] = ServiceLifetimeKind.Scoped,
        ["AddKeyedScoped"] = ServiceLifetimeKind.Scoped,
        ["TryAddKeyedScoped"] = ServiceLifetimeKind.Scoped,
        ["AddDbContext"] = ServiceLifetimeKind.Scoped,
        ["AddDbContextPool"] = ServiceLifetimeKind.Scoped,
        ["AddClaimsPrincipalFactory"] = ServiceLifetimeKind.Scoped,
        ["AddTransient"] = ServiceLifetimeKind.Transient,
        ["TryAddTransient"] = ServiceLifetimeKind.Transient,
        ["AddKeyedTransient"] = ServiceLifetimeKind.Transient,
        ["TryAddKeyedTransient"] = ServiceLifetimeKind.Transient,
        ["AddHttpClient"] = ServiceLifetimeKind.Transient
    };

    private static readonly HashSet<string> SelfRegisteredGenericMethods = new(StringComparer.Ordinal)
    {
        "AddDbContext", "AddDbContextPool", "AddDbContextFactory", "AddPooledDbContextFactory", "AddExceptionHandler", "AddClaimsPrincipalFactory"
    };

    private static readonly HashSet<string> MinimalApiMethods = new(StringComparer.Ordinal)
    {
        "Map", "MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapMethods", "MapFallback",
        "MapHub", "MapGrpcService", "UseMiddleware"
    };

    private static readonly HashSet<string> DescriptorContainerMethods = new(StringComparer.Ordinal)
    {
        "Add", "TryAdd", "Replace", "TryAddEnumerable"
    };

    private static readonly Dictionary<string, ServiceLifetimeKind> DescriptorFactoryLifetimes = new(StringComparer.Ordinal)
    {
        ["Singleton"] = ServiceLifetimeKind.Singleton,
        ["KeyedSingleton"] = ServiceLifetimeKind.Singleton,
        ["Scoped"] = ServiceLifetimeKind.Scoped,
        ["KeyedScoped"] = ServiceLifetimeKind.Scoped,
        ["Transient"] = ServiceLifetimeKind.Transient,
        ["KeyedTransient"] = ServiceLifetimeKind.Transient,
        ["Describe"] = ServiceLifetimeKind.Transient,
        ["DescribeKeyed"] = ServiceLifetimeKind.Transient
    };

    public static (List<DiRegistration> Registrations, HashSet<string> MinimalApiHandlerIds, Dictionary<string, HashSet<string>> WiringServicesByRegistrar) Extract(
        Compilation compilation,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var state = new DiExtractionState();

        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
            {
                continue;
            }
            CollectStepsFromSyntaxTree(tree, projectName, rootDir, getSemanticModel, state);
        }

        // First emit root entry points/callers (inlining called DI helpers at their exact call sites),
        // then emit any uncalled helpers (e.g. library Add* extension methods).
        EmitRootOwners(state);
        EmitUnvisitedOwners(state);

        ExternalDiContainerExtractor.AppendAll(compilation, projectName, rootDir, getSemanticModel, includeGenerated, state.Registrations);

        return (state.Registrations, state.MinimalApiHandlers, state.WiringServicesByRegistrar);
    }

    private sealed class DiExtractionState
    {
        public List<DiRegistration> Registrations { get; } = [];
        public HashSet<(string Service, string Impl, ServiceLifetimeKind Lifetime, string? ServiceKey, string? ContainerScope, string? BranchScope, string? FilePath, int Line, int Column)> SeenRegistrations { get; } = [];
        public Dictionary<(string Service, string? ServiceKey, string? ContainerScope), List<string>> RegisteredBranchesByService { get; } = [];
        public Dictionary<(string Service, string Impl, string? ServiceKey, string? ContainerScope), List<string>> RegisteredBranchesByServiceImpl { get; } = [];
        public HashSet<string> MinimalApiHandlers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> WiringServicesByRegistrar { get; } = new(StringComparer.Ordinal);

        // Group DI registrations and in-source IServiceCollection helper invocations by enclosing method/top-level unit
        // so interprocedural call order (e.g. Program.cs calling AddScoped then services.AddInfra()) matches runtime order.
        public List<object> OwnerOrder { get; } = [];
        public Dictionary<object, List<DiOwnerStep>> OwnerSteps { get; } = new(DiOwnerComparer.Instance);
        public HashSet<ISymbol> CalledHelpers { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<(object Owner, string? Scope)> VisitedOwners { get; } = new(DiOwnerScopeComparer.Instance);
        public HashSet<object> VisitingOwners { get; } = new(DiOwnerComparer.Instance);
    }

    private static void CollectStepsFromSyntaxTree(
        SyntaxTree tree,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        DiExtractionState state)
    {
        var root = tree.GetRoot();
        var semanticModel = getSemanticModel(tree);

        foreach (var invocation in CollectInvocationsInExecutionOrder(root))
        {
            var methodName = DiSyntaxHelpers.GetInvokedMethodName(invocation);
            if (methodName is null)
            {
                continue;
            }

            if (DiBranchScopeAnalyzer.IsInUnreachableConstantBranch(invocation, semanticModel))
            {
                continue;
            }

            CollectInvocationStep(invocation, methodName, tree, semanticModel, projectName, rootDir, getSemanticModel, state);
        }
    }

    private static void CollectInvocationStep(
        InvocationExpressionSyntax invocation,
        string methodName,
        SyntaxTree tree,
        SemanticModel semanticModel,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        DiExtractionState state)
    {
        if (LifetimeByMethod.TryGetValue(methodName, out var lifetime))
        {
            CollectDiRegistrationSteps(invocation, methodName, lifetime, tree, semanticModel, projectName, rootDir, getSemanticModel, state);
            return;
        }

        if (DescriptorContainerMethods.Contains(methodName))
        {
            CollectServiceDescriptorStep(invocation, methodName, tree, semanticModel, projectName, rootDir, getSemanticModel, state);
            return;
        }

        if (methodName is "RemoveAll" or "Clear")
        {
            CollectRemoveStep(invocation, methodName, tree, semanticModel, projectName, rootDir, state);
            return;
        }

        if (MinimalApiMethods.Contains(methodName))
        {
            CollectMinimalApiHandlers(invocation, semanticModel, state.MinimalApiHandlers);
            return;
        }

        CollectHelperCallStep(invocation, tree, semanticModel, state);
    }

    private static void CollectDiRegistrationSteps(
        InvocationExpressionSyntax invocation,
        string methodName,
        ServiceLifetimeKind lifetime,
        SyntaxTree tree,
        SemanticModel semanticModel,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        DiExtractionState state)
    {
        var extractedRegs = TryExtractDiRegistrations(invocation, methodName, lifetime, projectName, semanticModel, getSemanticModel, rootDir);
        if (extractedRegs.Count == 0)
        {
            return;
        }

        var isTryAdd = methodName.StartsWith("TryAdd", StringComparison.Ordinal);
        var branchScope = DiBranchScopeAnalyzer.GetBranchScopeKey(tree.FilePath, rootDir, invocation);
        var owner = GetEnclosingDiOwner(invocation, tree, semanticModel);
        if (methodName == "AddHttpClient")
        {
            AddHttpClientSteps(extractedRegs, branchScope, isTryAdd, owner, state);
            return;
        }
        GetOrCreateSteps(owner, state).Add(new DiOwnerStep(extractedRegs, branchScope, isTryAdd, IsReplace: false, HelperTarget: null));
    }

    private static void AddHttpClientSteps(
        List<DiRegistration> extractedRegs,
        string branchScope,
        bool isTryAdd,
        object owner,
        DiExtractionState state)
    {
        var primaryRegs = extractedRegs.Where(r => r.ServiceTypeId != "System.Net.Http.IHttpClientFactory").ToList();
        var factoryRegs = extractedRegs.Where(r => r.ServiceTypeId == "System.Net.Http.IHttpClientFactory").ToList();
        if (primaryRegs.Count > 0)
        {
            GetOrCreateSteps(owner, state).Add(new DiOwnerStep(primaryRegs, branchScope, isTryAdd, IsReplace: false, HelperTarget: null));
        }
        if (factoryRegs.Count > 0)
        {
            // .NET's AddHttpClient uses TryAddSingleton<IHttpClientFactory>() internally
            GetOrCreateSteps(owner, state).Add(new DiOwnerStep(factoryRegs, branchScope, IsTryAdd: true, IsReplace: false, HelperTarget: null));
        }
    }

    private static void CollectServiceDescriptorStep(
        InvocationExpressionSyntax invocation,
        string methodName,
        SyntaxTree tree,
        SemanticModel semanticModel,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        DiExtractionState state)
    {
        var descriptorReg = TryExtractServiceDescriptorCall(invocation, methodName, projectName, semanticModel, getSemanticModel, rootDir);
        if (descriptorReg is null)
        {
            return;
        }
        var isTryAdd = methodName.Equals("TryAdd", StringComparison.Ordinal);
        var isReplace = methodName.Equals("Replace", StringComparison.Ordinal);
        var isTryAddEnum = methodName.Equals("TryAddEnumerable", StringComparison.Ordinal);
        var branchScope = DiBranchScopeAnalyzer.GetBranchScopeKey(tree.FilePath, rootDir, invocation);
        var owner = GetEnclosingDiOwner(invocation, tree, semanticModel);
        GetOrCreateSteps(owner, state).Add(new DiOwnerStep(
            [descriptorReg], branchScope, isTryAdd, isReplace, HelperTarget: null, IsTryAddEnumerable: isTryAddEnum));
    }

    private static void CollectRemoveStep(
        InvocationExpressionSyntax invocation,
        string methodName,
        SyntaxTree tree,
        SemanticModel semanticModel,
        string projectName,
        string rootDir,
        DiExtractionState state)
    {
        var removeInfo = TryExtractRemoveCall(invocation, methodName, semanticModel);
        if (!removeInfo.HasValue)
        {
            return;
        }
        var branchScope = DiBranchScopeAnalyzer.GetBranchScopeKey(tree.FilePath, rootDir, invocation);
        var owner = GetEnclosingDiOwner(invocation, tree, semanticModel);
        if (removeInfo.Value.ServiceTypeId is not null)
        {
            var registrar = GetCanonicalRegisteredByTypeId(invocation, semanticModel, projectName);
            RecordWiringService(registrar, removeInfo.Value.ServiceTypeId, state.WiringServicesByRegistrar);
        }
        GetOrCreateSteps(owner, state).Add(new DiOwnerStep(
            null, branchScope, false, false, HelperTarget: null,
            IsRemove: true,
            RemoveServiceTypeId: removeInfo.Value.ServiceTypeId,
            RemoveContainerScope: removeInfo.Value.ContainerScope));
    }

    private static void CollectHelperCallStep(
        InvocationExpressionSyntax invocation,
        SyntaxTree tree,
        SemanticModel semanticModel,
        DiExtractionState state)
    {
        var helperTarget = TryResolveInSourceServiceCollectionHelper(invocation, semanticModel);
        if (helperTarget is null)
        {
            return;
        }
        var owner = GetEnclosingDiOwner(invocation, tree, semanticModel);
        if (Equals(owner, helperTarget))
        {
            return;
        }
        var callSiteScope = TryExtractHelperCallContainerScope(invocation, semanticModel);
        GetOrCreateSteps(owner, state).Add(new DiOwnerStep(null, string.Empty, false, false, helperTarget, CallSiteContainerScope: callSiteScope));
        state.CalledHelpers.Add(helperTarget);
    }

    private static void RecordWiringService(
        string? registrarTypeId,
        string? serviceTypeId,
        Dictionary<string, HashSet<string>> wiringServicesByRegistrar)
    {
        if (string.IsNullOrWhiteSpace(registrarTypeId) || string.IsNullOrWhiteSpace(serviceTypeId))
        {
            return;
        }
        if (!wiringServicesByRegistrar.TryGetValue(registrarTypeId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            wiringServicesByRegistrar[registrarTypeId] = set;
        }
        set.Add(serviceTypeId);
    }

    private static void RecordRegistration(
        DiRegistration reg,
        string branchScope,
        bool isTryAdd,
        bool isReplace,
        bool isTryAddEnumerable,
        DiExtractionState state)
    {
        var effectiveBranch = branchScope.Contains('|', StringComparison.Ordinal) ? branchScope : null;
        var scopedReg = reg with
        {
            BranchScope = effectiveBranch ?? reg.BranchScope,
            IsTryAdd = isTryAdd
        };
        var svcKey = (scopedReg.ServiceTypeId, scopedReg.ServiceKey, scopedReg.ContainerScope);
        var svcImplKey = (scopedReg.ServiceTypeId, scopedReg.ImplementationTypeId, scopedReg.ServiceKey, scopedReg.ContainerScope);

        if (IsDuplicateTryAdd(isTryAdd, svcKey, branchScope, state))
        {
            return;
        }
        if (IsDuplicateTryAddEnumerable(isTryAddEnumerable, svcImplKey, branchScope, state))
        {
            return;
        }
        if (isReplace)
        {
            RemoveReplacedRegistration(scopedReg, effectiveBranch, state);
        }

        var locKey = (scopedReg.ServiceTypeId, scopedReg.ImplementationTypeId, scopedReg.Lifetime, scopedReg.ServiceKey, scopedReg.ContainerScope, scopedReg.BranchScope, scopedReg.Location?.FilePath, scopedReg.Location?.Line ?? 0, scopedReg.Location?.Column ?? 0);
        if (state.SeenRegistrations.Add(locKey) || isReplace)
        {
            state.Registrations.Add(scopedReg);
            AddBranchScope(state.RegisteredBranchesByService, svcKey, branchScope);
            AddBranchScope(state.RegisteredBranchesByServiceImpl, svcImplKey, branchScope);
        }
    }

    private static bool IsDuplicateTryAdd(
        bool isTryAdd,
        (string Service, string? ServiceKey, string? ContainerScope) svcKey,
        string branchScope,
        DiExtractionState state)
    {
        if (!isTryAdd || !state.RegisteredBranchesByService.TryGetValue(svcKey, out var priorScopes))
        {
            return false;
        }
        return priorScopes.Any(prior => DiBranchScopeAnalyzer.IsSameOrEnclosingBranch(prior, branchScope)) ||
               DiBranchScopeAnalyzer.HasExhaustiveIfElseCoverage(priorScopes, branchScope);
    }

    private static bool IsDuplicateTryAddEnumerable(
        bool isTryAddEnumerable,
        (string Service, string Impl, string? ServiceKey, string? ContainerScope) svcImplKey,
        string branchScope,
        DiExtractionState state)
    {
        if (!isTryAddEnumerable || !state.RegisteredBranchesByServiceImpl.TryGetValue(svcImplKey, out var priorImplScopes))
        {
            return false;
        }
        return priorImplScopes.Any(prior => DiBranchScopeAnalyzer.IsSameOrEnclosingBranch(prior, branchScope));
    }

    private static void RemoveReplacedRegistration(
        DiRegistration scopedReg,
        string? effectiveBranch,
        DiExtractionState state)
    {
        var replaceIdx = state.Registrations.FindIndex(r =>
            string.Equals(r.ServiceTypeId, scopedReg.ServiceTypeId, StringComparison.Ordinal) &&
            string.Equals(r.ServiceKey, scopedReg.ServiceKey, StringComparison.Ordinal) &&
            string.Equals(r.ContainerScope, scopedReg.ContainerScope, StringComparison.Ordinal) &&
            (effectiveBranch is null || string.Equals(r.BranchScope, effectiveBranch, StringComparison.Ordinal)));
        if (replaceIdx >= 0)
        {
            state.Registrations.RemoveAt(replaceIdx);
        }
    }

    private static void AddBranchScope<TKey>(
        Dictionary<TKey, List<string>> map,
        TKey key,
        string branchScope) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var scopes))
        {
            scopes = [];
            map[key] = scopes;
        }
        scopes.Add(branchScope);
    }

    private static bool MatchesRemoveTarget(
        string serviceTypeId,
        string? serviceKey,
        string? containerScope,
        string? removeServiceTypeId,
        string? removeContainerScope,
        string? removeServiceKey,
        bool matchKey)
    {
        return (removeServiceTypeId is null || string.Equals(serviceTypeId, removeServiceTypeId, StringComparison.Ordinal)) &&
               (!matchKey || string.Equals(serviceKey, removeServiceKey, StringComparison.Ordinal)) &&
               string.Equals(containerScope, removeContainerScope, StringComparison.Ordinal);
    }

    private static bool MatchesRegistrationForRemoval(
        DiRegistration r,
        string? removeServiceTypeId,
        string? removeContainerScope,
        string? removeServiceKey,
        bool matchKey,
        string? effectiveBranch)
    {
        return MatchesRemoveTarget(r.ServiceTypeId, r.ServiceKey, r.ContainerScope, removeServiceTypeId, removeContainerScope, removeServiceKey, matchKey) &&
               (effectiveBranch is null || string.Equals(r.BranchScope, effectiveBranch, StringComparison.Ordinal));
    }

    private static void RemoveBranchScopes<TKey>(
        Dictionary<TKey, List<string>> map,
        Func<TKey, bool> keyMatches,
        string? effectiveBranch,
        string branchScope) where TKey : notnull
    {
        foreach (var key in map.Keys.Where(keyMatches).ToList())
        {
            if (effectiveBranch is null)
            {
                map.Remove(key);
                continue;
            }
            var scopes = map[key];
            scopes.RemoveAll(s => DiBranchScopeAnalyzer.IsSameOrEnclosingBranch(branchScope, s));
            if (scopes.Count == 0)
            {
                map.Remove(key);
            }
        }
    }

    private static void RemoveMatchingRegistrations(
        string? removeServiceTypeId,
        string? removeContainerScope,
        string branchScope,
        string? removeServiceKey,
        DiExtractionState state)
    {
        var effectiveBranch = branchScope.Contains('|', StringComparison.Ordinal) ? branchScope : null;
        // Clear() (removeServiceTypeId == null) removes all descriptors (keyed + unkeyed) in the container;
        // RemoveAll<T>() (removeServiceTypeId != null, removeServiceKey == null) removes ONLY unkeyed descriptors in MS.DI!
        var matchKey = removeServiceTypeId is not null;
        state.Registrations.RemoveAll(r =>
            MatchesRegistrationForRemoval(r, removeServiceTypeId, removeContainerScope, removeServiceKey, matchKey, effectiveBranch));

        RemoveBranchScopes(
            state.RegisteredBranchesByService,
            key => MatchesRemoveTarget(key.Service, key.ServiceKey, key.ContainerScope, removeServiceTypeId, removeContainerScope, removeServiceKey, matchKey),
            effectiveBranch, branchScope);
        RemoveBranchScopes(
            state.RegisteredBranchesByServiceImpl,
            key => MatchesRemoveTarget(key.Service, key.ServiceKey, key.ContainerScope, removeServiceTypeId, removeContainerScope, removeServiceKey, matchKey),
            effectiveBranch, branchScope);
    }

    private static List<DiOwnerStep> GetOrCreateSteps(object owner, DiExtractionState state)
    {
        if (!state.OwnerSteps.TryGetValue(owner, out var list))
        {
            list = [];
            state.OwnerSteps[owner] = list;
            state.OwnerOrder.Add(owner);
        }
        return list;
    }

    private static void EmitRootOwners(DiExtractionState state)
    {
        foreach (var owner in state.OwnerOrder)
        {
            if (owner is ISymbol sym && state.CalledHelpers.Contains(sym))
            {
                continue;
            }
            EmitOwner(owner, inheritedScope: null, state);
        }
    }

    private static void EmitUnvisitedOwners(DiExtractionState state)
    {
        foreach (var owner in state.OwnerOrder)
        {
            if (!state.VisitedOwners.Any(v => DiOwnerComparer.Instance.Equals(v.Owner, owner)))
            {
                EmitOwner(owner, inheritedScope: null, state);
            }
        }
    }

    private static void EmitOwner(object owner, string? inheritedScope, DiExtractionState state)
    {
        if (!state.VisitedOwners.Add((owner, inheritedScope)) || !state.VisitingOwners.Add(owner))
        {
            return;
        }
        if (state.OwnerSteps.TryGetValue(owner, out var steps))
        {
            foreach (var step in steps)
            {
                EmitOwnerStep(step, inheritedScope, state);
            }
        }
        state.VisitingOwners.Remove(owner);
    }

    private static void EmitOwnerStep(DiOwnerStep step, string? inheritedScope, DiExtractionState state)
    {
        if (step.HelperTarget is not null)
        {
            if (state.OwnerSteps.ContainsKey(step.HelperTarget))
            {
                EmitOwner(step.HelperTarget, step.CallSiteContainerScope ?? inheritedScope, state);
            }
        }
        else if (step.IsRemove)
        {
            RemoveMatchingRegistrations(step.RemoveServiceTypeId, step.RemoveContainerScope ?? inheritedScope, step.BranchScope, null, state);
        }
        else if (step.Registrations is not null)
        {
            foreach (var reg in step.Registrations)
            {
                var scoped = reg.ContainerScope is null && inheritedScope is not null
                    ? reg with { ContainerScope = inheritedScope }
                    : reg;
                RecordRegistration(scoped, step.BranchScope, step.IsTryAdd, step.IsReplace, step.IsTryAddEnumerable, state);
            }
        }
    }

    private sealed class DiOwnerScopeComparer : IEqualityComparer<(object Owner, string? Scope)>
    {
        public static readonly DiOwnerScopeComparer Instance = new();
        public bool Equals((object Owner, string? Scope) x, (object Owner, string? Scope) y) =>
            DiOwnerComparer.Instance.Equals(x.Owner, y.Owner) &&
            string.Equals(x.Scope, y.Scope, StringComparison.Ordinal);
        public int GetHashCode((object Owner, string? Scope) obj) =>
            HashCode.Combine(DiOwnerComparer.Instance.GetHashCode(obj.Owner), obj.Scope is null ? 0 : StringComparer.Ordinal.GetHashCode(obj.Scope));
    }

    private sealed class DiOwnerComparer : IEqualityComparer<object>
    {
        public static readonly DiOwnerComparer Instance = new();
        public new bool Equals(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is ISymbol sx && y is ISymbol sy) return SymbolEqualityComparer.Default.Equals(sx, sy);
            return object.Equals(x, y);
        }
        public int GetHashCode(object obj) =>
            obj is ISymbol s ? SymbolEqualityComparer.Default.GetHashCode(s) : obj.GetHashCode();
    }

    private sealed record DiOwnerStep(
        List<DiRegistration>? Registrations,
        string BranchScope,
        bool IsTryAdd,
        bool IsReplace,
        IMethodSymbol? HelperTarget,
        bool IsTryAddEnumerable = false,
        bool IsRemove = false,
        string? RemoveServiceTypeId = null,
        string? RemoveContainerScope = null,
        string? CallSiteContainerScope = null);

    private static (string? ServiceTypeId, string? ContainerScope)? TryExtractRemoveCall(
        InvocationExpressionSyntax invocation,
        string methodName,
        SemanticModel semanticModel)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (methodSymbol is not null && !IsServiceCollectionCall(methodSymbol, invocation, semanticModel))
        {
            return null;
        }
        if (methodSymbol is null && invocation.Expression is MemberAccessExpressionSyntax ma)
        {
            var recvType = semanticModel.GetTypeInfo(ma.Expression).Type;
            if (recvType is null || !IsServiceCollectionType(recvType))
            {
                return null;
            }
        }

        var containerScope = TryExtractContainerScope(invocation, semanticModel);
        if (methodName == "Clear")
        {
            return (null, containerScope);
        }

        INamedTypeSymbol? targetService = null;
        var typeArgs = DiSyntaxHelpers.GetGenericTypeArguments(invocation, methodSymbol, semanticModel);
        if (typeArgs.Count >= 1)
        {
            targetService = typeArgs[0];
        }
        else if (invocation.ArgumentList.Arguments.Count >= 1 &&
                 invocation.ArgumentList.Arguments[0].Expression is TypeOfExpressionSyntax typeofExpr)
        {
            targetService = semanticModel.GetTypeInfo(typeofExpr.Type).Type as INamedTypeSymbol;
        }

        if (targetService is null)
        {
            return null;
        }

        return (SymbolDependencyExtractor.GetConstructedTypeId(targetService), containerScope);
    }

    private static object GetEnclosingDiOwner(InvocationExpressionSyntax invocation, SyntaxTree tree, SemanticModel semanticModel)
    {
        for (SyntaxNode? cur = invocation.Parent; cur is not null; cur = cur.Parent)
        {
            if (cur is BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax)
            {
                if (semanticModel.GetDeclaredSymbol(cur) is IMethodSymbol mSym)
                {
                    return mSym.OriginalDefinition;
                }
                break;
            }
        }
        return tree;
    }

    private static IMethodSymbol? TryResolveInSourceServiceCollectionHelper(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var symInfo = semanticModel.GetSymbolInfo(invocation);
        var sym = symInfo.Symbol as IMethodSymbol
            ?? symInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (sym is null)
        {
            return null;
        }

        var target = (sym.ReducedFrom ?? sym).OriginalDefinition;
        if (target.DeclaringSyntaxReferences.Length == 0)
        {
            return null;
        }

        if (target.Parameters.Any(p => IsServiceCollectionType(p.Type)) ||
            (target.ContainingType is { IsExtension: true, ExtensionParameter: { } extParam } &&
             IsServiceCollectionType(extParam.Type)))
        {
            return target;
        }

        return null;
    }


    private static DiRegistration? TryExtractServiceDescriptorCall(
        InvocationExpressionSyntax invocation,
        string containerMethodName,
        string projectName,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        string rootDir)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (methodSymbol is not null && !IsServiceCollectionCall(methodSymbol, invocation, semanticModel))
        {
            return null;
        }

        foreach (var arg in invocation.ArgumentList.Arguments)
        {
            if (arg.Expression is InvocationExpressionSyntax factoryInv)
            {
                var reg = TryExtractFromServiceDescriptorFactory(factoryInv, invocation, projectName, semanticModel, getSemanticModel, rootDir);
                if (reg is not null)
                {
                    return reg;
                }
            }
            else if (arg.Expression is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
            {
                var reg = TryExtractFromServiceDescriptorCtor(arg.Expression, invocation, projectName, semanticModel, getSemanticModel, rootDir);
                if (reg is not null)
                {
                    return reg;
                }
            }
        }

        return null;
    }

    private static DiRegistration? TryExtractFromServiceDescriptorFactory(
        InvocationExpressionSyntax factoryInv,
        InvocationExpressionSyntax outerInvocation,
        string projectName,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        string rootDir)
    {
        var factoryName = DiSyntaxHelpers.GetInvokedMethodName(factoryInv);
        if (factoryName is null || !DescriptorFactoryLifetimes.TryGetValue(factoryName, out var defaultLifetime))
        {
            return null;
        }

        var symInfo = semanticModel.GetSymbolInfo(factoryInv);
        var sym = symInfo.Symbol as IMethodSymbol ?? symInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        var receiverText = factoryInv.Expression is MemberAccessExpressionSyntax ma ? ma.Expression.ToString() : string.Empty;
        var isServiceDescriptor = sym?.ContainingType?.Name == "ServiceDescriptor" ||
                                  receiverText.EndsWith("ServiceDescriptor", StringComparison.Ordinal);
        if (!isServiceDescriptor)
        {
            return null;
        }

        var lifetime = ResolveDescriptorFactoryLifetime(factoryName, defaultLifetime, factoryInv, semanticModel);
        var typeArgs = DiSyntaxHelpers.GetGenericTypeArguments(factoryInv, sym, semanticModel);
        var (serviceType, implType) = ResolveServiceDescriptorFactoryTypes(factoryInv, factoryName, typeArgs, semanticModel);
        if (serviceType is null || implType is null)
        {
            return null;
        }

        var serviceKey = DiSyntaxHelpers.TryExtractServiceKey(factoryInv, factoryName, typeArgs.Count > 0, semanticModel);
        var factoryDeps = DiFactoryDependencyScanner.ExtractFactoryLambdaDependencies(factoryInv, semanticModel, getSemanticModel);
        var isFactoryOrInstance = IsFactoryOrInstanceRegistration(factoryInv, factoryName, typeArgs.Count, semanticModel) ||
                                  HasFactoryOrInstanceDescriptorArgument(factoryInv.ArgumentList.Arguments, factoryName, typeArgs.Count, semanticModel);
        var reg = BuildRegistration(outerInvocation, serviceType, implType, lifetime, serviceKey, projectName, semanticModel, rootDir);
        return reg with
        {
            FactoryDependencyTypeIds = factoryDeps.Count > 0 ? factoryDeps : null,
            IsFactoryOrInstance = isFactoryOrInstance
        };
    }

    private static ServiceLifetimeKind ResolveDescriptorFactoryLifetime(
        string factoryName,
        ServiceLifetimeKind defaultLifetime,
        InvocationExpressionSyntax factoryInv,
        SemanticModel semanticModel)
    {
        if (factoryName is "Describe" or "DescribeKeyed")
        {
            return TryExtractLifetimeFromArguments(factoryInv.ArgumentList.Arguments, semanticModel) ?? defaultLifetime;
        }
        return defaultLifetime;
    }

    private static (INamedTypeSymbol? ServiceType, INamedTypeSymbol? ImplType) ResolveServiceDescriptorFactoryTypes(
        InvocationExpressionSyntax factoryInv,
        string factoryName,
        List<INamedTypeSymbol> typeArgs,
        SemanticModel semanticModel)
    {
        if (typeArgs.Count >= 2)
        {
            return (typeArgs[0], typeArgs[1]);
        }
        if (typeArgs.Count == 1)
        {
            var serviceType = typeArgs[0];
            var implType = TryInferImplementationFromArguments(factoryInv, factoryName, serviceType, allowTypeOf: true, semanticModel) ?? serviceType;
            return (serviceType, implType);
        }
        return TryExtractNonGenericTypes(factoryInv, factoryName, semanticModel);
    }

    private static bool HasFactoryOrInstanceDescriptorArgument(
        SeparatedSyntaxList<ArgumentSyntax> args,
        string factoryName,
        int genericTypeArgCount,
        SemanticModel semanticModel)
    {
        if (HasFactoryOrInstanceLambdaOrMethodGroup(args, semanticModel))
        {
            return true;
        }

        var isKeyed = factoryName.Contains("Keyed", StringComparison.Ordinal);
        var startIdx = GetInstanceArgumentStartIndex(args, genericTypeArgCount, isKeyed);
        for (var i = startIdx; i < args.Count; i++)
        {
            var expr = args[i].Expression;
            if (expr is TypeOfExpressionSyntax) continue;
            var exprType = semanticModel.GetTypeInfo(expr).Type;
            if (exprType is null) continue;
            if (exprType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate)
            {
                return true;
            }
            var fullName = exprType.ToDisplayString();
            if (fullName == "System.Type" || fullName.EndsWith(".ServiceLifetime", StringComparison.Ordinal))
            {
                continue;
            }
            if (factoryName.Contains("Singleton", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasFactoryOrInstanceLambdaOrMethodGroup(
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel semanticModel)
    {
        return args.Any(a => IsLambdaOrMethodGroupArgument(a, semanticModel));
    }

    private static bool IsLambdaOrMethodGroupArgument(ArgumentSyntax arg, SemanticModel semanticModel)
    {
        return (arg.Expression is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax) ||
               ((arg.Expression is IdentifierNameSyntax or MemberAccessExpressionSyntax) &&
                semanticModel.GetSymbolInfo(arg.Expression).Symbol is IMethodSymbol);
    }

    private static int GetInstanceArgumentStartIndex(
        SeparatedSyntaxList<ArgumentSyntax> args,
        int genericTypeArgCount,
        bool isKeyed)
    {
        var startIdx = 0;
        if (genericTypeArgCount == 0 && args.Count > 0 && args[0].Expression is TypeOfExpressionSyntax) startIdx++;
        if (isKeyed && startIdx < args.Count) startIdx++;
        return startIdx;
    }

    private static DiRegistration? TryExtractFromServiceDescriptorCtor(
        ExpressionSyntax creationExpr,
        InvocationExpressionSyntax outerInvocation,
        string projectName,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        string rootDir)
    {
        var argList = TryGetServiceDescriptorArgumentList(creationExpr, semanticModel);
        if (argList is null)
        {
            return null;
        }
        var args = argList.Arguments;
        var typeofArgs = CollectTypeOfArgumentTypes(args, semanticModel);
        if (typeofArgs.Count == 0)
        {
            return null;
        }

        var serviceType = typeofArgs[0];
        var explicitLifetime = TryExtractLifetimeFromArguments(args, semanticModel);
        var isInstanceCtor = typeofArgs.Count == 1 && !explicitLifetime.HasValue && args.Count is 2 or 3;
        var factoryDeps = DiFactoryDependencyScanner.ExtractFactoryLambdaDependenciesFromArgs(args, semanticModel, getSemanticModel);
        var isFactoryCtor = HasFactoryOrInstanceArgument(args, semanticModel);
        var implType = ResolveServiceDescriptorCtorImplType(args, typeofArgs, serviceType, explicitLifetime, semanticModel);

        // Two-arg `new ServiceDescriptor(typeof(T), instance)` and three-arg keyed `new ServiceDescriptor(typeof(T), key, instance)`
        // always register a Singleton instance descriptor.
        var lifetime = explicitLifetime ?? (isInstanceCtor ? ServiceLifetimeKind.Singleton : ServiceLifetimeKind.Transient);
        var serviceKey = TryExtractKeyedServiceDescriptorCtorKey(args, explicitLifetime, semanticModel);
        var reg = BuildRegistration(outerInvocation, serviceType, implType, lifetime, serviceKey, projectName, semanticModel, rootDir);
        if (!isInstanceCtor && !isFactoryCtor)
        {
            return reg;
        }
        return reg with
        {
            IsFactoryOrInstance = true,
            FactoryDependencyTypeIds = factoryDeps.Count > 0 ? factoryDeps : null
        };
    }

    private static ArgumentListSyntax? TryGetServiceDescriptorArgumentList(
        ExpressionSyntax creationExpr,
        SemanticModel semanticModel)
    {
        var createdType = semanticModel.GetTypeInfo(creationExpr).Type as INamedTypeSymbol;
        if (createdType?.Name != "ServiceDescriptor")
        {
            return null;
        }
        var argList = creationExpr switch
        {
            ObjectCreationExpressionSyntax oc => oc.ArgumentList,
            ImplicitObjectCreationExpressionSyntax ioc => ioc.ArgumentList,
            _ => null
        };
        if (argList is null || argList.Arguments.Count < 2)
        {
            return null;
        }
        return argList;
    }

    private static List<INamedTypeSymbol> CollectTypeOfArgumentTypes(
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel semanticModel)
    {
        return args
            .Select(a => a.Expression as TypeOfExpressionSyntax)
            .Where(t => t is not null)
            .Select(t => semanticModel.GetTypeInfo(t!.Type).Type as INamedTypeSymbol)
            .Where(t => t is not null)
            .Cast<INamedTypeSymbol>()
            .ToList();
    }

    private static bool HasFactoryOrInstanceArgument(
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel semanticModel)
    {
        return args.Any(a =>
            IsLambdaOrMethodGroupArgument(a, semanticModel) ||
            semanticModel.GetTypeInfo(a.Expression).Type?.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate);
    }

    private static INamedTypeSymbol ResolveServiceDescriptorCtorImplType(
        SeparatedSyntaxList<ArgumentSyntax> args,
        List<INamedTypeSymbol> typeofArgs,
        INamedTypeSymbol serviceType,
        ServiceLifetimeKind? explicitLifetime,
        SemanticModel semanticModel)
    {
        if (typeofArgs.Count >= 2)
        {
            return typeofArgs[1];
        }
        // Inspect ServiceDescriptor's own arguments (not outerInvocation, whose arg is ServiceDescriptor itself)
        var isKeyedCtor = IsKeyedServiceDescriptorConstructorArguments(args, explicitLifetime);
        var implArgIdx = isKeyedCtor ? 2 : 1;
        var argImpl = ResolveServiceDescriptorImplArgument(args, implArgIdx, semanticModel);
        if (argImpl is null || argImpl.SpecialType != SpecialType.None ||
            argImpl.Name == "ServiceDescriptor" ||
            argImpl.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate)
        {
            return serviceType;
        }
        return argImpl;
    }

    private static INamedTypeSymbol? ResolveServiceDescriptorImplArgument(
        SeparatedSyntaxList<ArgumentSyntax> args,
        int implArgIdx,
        SemanticModel semanticModel)
    {
        if (implArgIdx >= args.Count)
        {
            return null;
        }
        var implExpr = args[implArgIdx].Expression;
        return implExpr switch
        {
            LambdaExpressionSyntax lam => TryGetLambdaReturnedType(lam, semanticModel),
            IdentifierNameSyntax or MemberAccessExpressionSyntax when semanticModel.GetSymbolInfo(implExpr).Symbol is IMethodSymbol mgSym =>
                mgSym.ReturnType as INamedTypeSymbol,
            _ => semanticModel.GetTypeInfo(implExpr).Type as INamedTypeSymbol
        };
    }

    private static bool IsKeyedServiceDescriptorConstructorArguments(
        SeparatedSyntaxList<ArgumentSyntax> args,
        ServiceLifetimeKind? explicitLifetime) =>
        args.Count >= 4 || (args.Count == 3 && !explicitLifetime.HasValue);

    private static string? TryExtractKeyedServiceDescriptorCtorKey(
        SeparatedSyntaxList<ArgumentSyntax> args,
        ServiceLifetimeKind? explicitLifetime,
        SemanticModel semanticModel)
    {
        if (!IsKeyedServiceDescriptorConstructorArguments(args, explicitLifetime) ||
            args[0].Expression is not TypeOfExpressionSyntax)
        {
            return null;
        }
        var keyExpr = args[1].Expression;
        if (DiSyntaxHelpers.IsKeyedServiceAnyKey(keyExpr, semanticModel))
        {
            return "<any-key>";
        }
        var c = semanticModel.GetConstantValue(keyExpr);
        var keyType = semanticModel.GetTypeInfo(keyExpr).Type;
        return c.HasValue ? DiSyntaxHelpers.FormatServiceKeyConstant(c.Value, keyType) : keyExpr.ToString().Trim();
    }

    private static ServiceLifetimeKind? TryExtractLifetimeFromArguments(
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel semanticModel)
    {
        foreach (var arg in args)
        {
            var exprType = semanticModel.GetTypeInfo(arg.Expression).Type;
            if (exprType?.Name == "ServiceLifetime")
            {
                var c = semanticModel.GetConstantValue(arg.Expression);
                if (c.HasValue && c.Value is int iv && iv is >= 0 and <= 2)
                {
                    return iv switch
                    {
                        0 => ServiceLifetimeKind.Singleton,
                        1 => ServiceLifetimeKind.Scoped,
                        2 => ServiceLifetimeKind.Transient,
                        _ => null
                    };
                }
            }

            // Syntactic fallback only when expression explicitly references ServiceLifetime.<Member> (never bare integer keys!)
            var text = arg.Expression.ToString().Trim();
            if (text.EndsWith("ServiceLifetime.Singleton", StringComparison.Ordinal))
                return ServiceLifetimeKind.Singleton;
            if (text.EndsWith("ServiceLifetime.Scoped", StringComparison.Ordinal))
                return ServiceLifetimeKind.Scoped;
            if (text.EndsWith("ServiceLifetime.Transient", StringComparison.Ordinal))
                return ServiceLifetimeKind.Transient;
        }
        return null;
    }

    private static string? GetCanonicalRegisteredByTypeId(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        string projectName)
    {
        var enclosing = semanticModel.GetEnclosingSymbol(invocation.SpanStart);
        var containingType = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType;
        if (containingType is null)
        {
            if (invocation.Ancestors().OfType<GlobalStatementSyntax>().Any() && !string.IsNullOrWhiteSpace(projectName))
            {
                return $"{projectName}.Program";
            }
            return null;
        }

        // Synthesized top-level Program.cs class has canonical graph node ID "{projectName}.Program".
        if (IsSynthesizedProgramType(containingType, projectName))
        {
            return $"{projectName}.Program";
        }

        if (containingType is { IsExtension: true, ContainingType: { } extOwner })
        {
            containingType = extOwner;
        }

        if (containingType.Name.StartsWith("<", StringComparison.Ordinal))
        {
            return null;
        }

        // Match exact canonical graph node ID produced by RoslynCodeGraphExtractor (no synthetic projectName prefix for regular global-namespace types).
        return SymbolDependencyExtractor.GetTypeId(containingType);
    }

    private static bool IsSynthesizedProgramType(INamedTypeSymbol containingType, string projectName)
    {
        if (containingType.ContainingNamespace is not { IsGlobalNamespace: true })
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(projectName))
        {
            return false;
        }
        return (containingType.Name is "Program" or "<Program>$") &&
               (containingType.IsImplicitlyDeclared ||
                containingType.GetMembers("<Main>$").Length > 0 ||
                containingType.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is CompilationUnitSyntax));
    }

    private static string GetImplementationTypeId(INamedTypeSymbol implType) =>
        implType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate ||
        (implType.IsGenericType && !implType.IsUnboundGenericType && !implType.Locations.Any(l => l.IsInSource))
            ? SymbolDependencyExtractor.GetConstructedTypeId(implType)
            : SymbolDependencyExtractor.GetTypeId(implType);

    private static DiRegistration BuildRegistration(
        InvocationExpressionSyntax invocation,
        INamedTypeSymbol serviceType,
        INamedTypeSymbol implType,
        ServiceLifetimeKind lifetime,
        string? serviceKey,
        string projectName,
        SemanticModel semanticModel,
        string rootDir,
        string? methodName = null)
    {
        var registeredBy = GetCanonicalRegisteredByTypeId(invocation, semanticModel, projectName);

        var implTypeId = GetImplementationTypeId(implType);

        var serviceTypeId = methodName switch
        {
            "AddHostedService" => "Microsoft.Extensions.Hosting.IHostedService",
            "AddExceptionHandler" => "Microsoft.AspNetCore.Diagnostics.IExceptionHandler",
            _ => SymbolDependencyExtractor.GetConstructedTypeId(serviceType)
        };
        var containerScope = TryExtractContainerScope(invocation, semanticModel);

        return new DiRegistration(
            ServiceTypeId: serviceTypeId,
            ImplementationTypeId: implTypeId,
            Lifetime: lifetime,
            RegisteredByTypeId: registeredBy,
            Location: GetInvocationLocation(invocation, rootDir),
            ProjectName: projectName,
            ServiceKey: serviceKey,
            ContainerScope: containerScope);
    }

    private static SourceLocation? GetInvocationLocation(InvocationExpressionSyntax invocation, string rootDir)
    {
        var location = invocation.Expression is MemberAccessExpressionSyntax ma
            ? ma.Name.GetLocation()
            : invocation.GetLocation();
        return SymbolDependencyExtractor.ToSourceLocation(location, rootDir);
    }

    private static List<DiRegistration> TryExtractDiRegistrations(
        InvocationExpressionSyntax invocation,
        string methodName,
        ServiceLifetimeKind lifetime,
        string projectName,
        SemanticModel semanticModel,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        string rootDir)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();

        if (methodSymbol is not null && !IsServiceCollectionCall(methodSymbol, invocation, semanticModel))
        {
            return [];
        }

        var typeArgs = DiSyntaxHelpers.GetGenericTypeArguments(invocation, methodSymbol, semanticModel);
        // Non-generic AddHttpClient() / AddHttpClient("name", ...) registers Singleton IHttpClientFactory
        if (typeArgs.Count == 0 && methodName == "AddHttpClient")
        {
            var nonGenRegisteredBy = GetCanonicalRegisteredByTypeId(invocation, semanticModel, projectName);
            var nonGenLoc = GetInvocationLocation(invocation, rootDir);
            var nonGenScope = TryExtractContainerScope(invocation, semanticModel);
            return [CreateHttpClientFactoryRegistration(nonGenRegisteredBy, nonGenLoc, projectName, nonGenScope)];
        }

        var (serviceType, implType) = ResolveDiRegistrationTypes(invocation, methodName, typeArgs, semanticModel);
        if (serviceType is null || implType is null)
        {
            return [];
        }

        var registeredBy = GetCanonicalRegisteredByTypeId(invocation, semanticModel, projectName);
        var loc = GetInvocationLocation(invocation, rootDir);
        var containerScope = TryExtractContainerScope(invocation, semanticModel);
        var dbContextRegistrations = TryBuildDbContextRegistrations(
            invocation, methodName, serviceType, implType, registeredBy, loc, projectName, containerScope, semanticModel);
        if (dbContextRegistrations is not null)
        {
            return dbContextRegistrations;
        }

        var serviceTypeId = ResolveDiRegistrationServiceTypeId(methodName, serviceType);
        var implTypeId = GetImplementationTypeId(implType);
        var serviceKey = DiSyntaxHelpers.TryExtractServiceKey(invocation, methodName, typeArgs.Count > 0, semanticModel);
        var factoryDeps = DiFactoryDependencyScanner.ExtractFactoryLambdaDependencies(invocation, semanticModel, getSemanticModel);
        var isFactoryOrInstance = IsFactoryOrInstanceRegistration(invocation, methodName, typeArgs.Count, semanticModel);

        var results = new List<DiRegistration>
        {
            new DiRegistration(
                ServiceTypeId: serviceTypeId,
                ImplementationTypeId: implTypeId,
                Lifetime: lifetime,
                RegisteredByTypeId: registeredBy,
                Location: loc,
                ProjectName: projectName,
                ServiceKey: serviceKey,
                FactoryDependencyTypeIds: factoryDeps.Count > 0 ? factoryDeps : null,
                IsFactoryOrInstance: isFactoryOrInstance,
                ContainerScope: containerScope)
        };

        if (methodName == "AddHttpClient")
        {
            results.Add(CreateHttpClientFactoryRegistration(registeredBy, loc, projectName, containerScope));
        }

        return results;
    }

    private static (INamedTypeSymbol? ServiceType, INamedTypeSymbol? ImplType) ResolveDiRegistrationTypes(
        InvocationExpressionSyntax invocation,
        string methodName,
        List<INamedTypeSymbol> typeArgs,
        SemanticModel semanticModel)
    {
        if (typeArgs.Count >= 2)
        {
            return (typeArgs[0], typeArgs[1]);
        }
        if (typeArgs.Count == 1)
        {
            var serviceType = typeArgs[0];
            var implType = SelfRegisteredGenericMethods.Contains(methodName)
                ? serviceType
                : TryInferImplementationFromArguments(invocation, methodName, serviceType, allowTypeOf: true, semanticModel) ?? serviceType;
            return (serviceType, implType);
        }
        return TryExtractNonGenericTypes(invocation, methodName, semanticModel);
    }

    private static string ResolveDiRegistrationServiceTypeId(string methodName, INamedTypeSymbol serviceType)
    {
        if (methodName == "AddHostedService") return "Microsoft.Extensions.Hosting.IHostedService";
        if (methodName == "AddExceptionHandler") return "Microsoft.AspNetCore.Diagnostics.IExceptionHandler";
        var isInSourceOpenGeneric = serviceType.IsGenericType && !serviceType.IsUnboundGenericType &&
                                    serviceType.Locations.Any(l => l.IsInSource) &&
                                    serviceType.TypeArguments.Any(ta => ta is ITypeParameterSymbol);
        return isInSourceOpenGeneric
            ? SymbolDependencyExtractor.GetTypeId(serviceType)
            : SymbolDependencyExtractor.GetConstructedTypeId(serviceType);
    }

    private static List<DiRegistration>? TryBuildDbContextRegistrations(
        InvocationExpressionSyntax invocation,
        string methodName,
        INamedTypeSymbol serviceType,
        INamedTypeSymbol implType,
        string? registeredBy,
        SourceLocation? loc,
        string projectName,
        string? containerScope,
        SemanticModel semanticModel)
    {
        // EF Core AddDbContext<TContext>(optionsAction, contextLifetime, optionsLifetime) registers TContext with contextLifetime
        // and DbContextOptions<TContext> with optionsLifetime; AddDbContextPool<TContext> always registers pooled DbContextOptions<TContext> as Singleton.
        if (methodName is "AddDbContext" or "AddDbContextPool")
        {
            return BuildDbContextRegistrations(
                invocation, methodName, serviceType, implType, registeredBy, loc, projectName, containerScope, semanticModel);
        }
        // EF Core AddDbContextFactory<TContext> / AddPooledDbContextFactory<TContext> registers
        // IDbContextFactory<TContext>, DbContextOptions<TContext>, and TContext.
        if (methodName is "AddDbContextFactory" or "AddPooledDbContextFactory")
        {
            return BuildDbContextFactoryRegistrations(
                invocation, methodName, serviceType, registeredBy, loc, projectName, containerScope, semanticModel);
        }
        return null;
    }

    private static List<DiRegistration> BuildDbContextRegistrations(
        InvocationExpressionSyntax invocation,
        string methodName,
        INamedTypeSymbol serviceType,
        INamedTypeSymbol implType,
        string? registeredBy,
        SourceLocation? loc,
        string projectName,
        string? containerScope,
        SemanticModel semanticModel)
    {
        var (contextLifetime, optionsLifetime) = methodName == "AddDbContextPool"
            ? (ServiceLifetimeKind.Scoped, ServiceLifetimeKind.Singleton)
            : TryExtractDbContextLifetimes(invocation.ArgumentList.Arguments, semanticModel);
        var contextTypeId = SymbolDependencyExtractor.GetConstructedTypeId(serviceType);
        var contextImplId = SymbolDependencyExtractor.GetTypeId(implType);
        var optionsTargetId = SymbolDependencyExtractor.GetConstructedTypeId(implType);
        var optionsTypeId = $"Microsoft.EntityFrameworkCore.DbContextOptions<{optionsTargetId}>";
        return
        [
            new DiRegistration(
                ServiceTypeId: contextTypeId,
                ImplementationTypeId: contextImplId,
                Lifetime: contextLifetime,
                RegisteredByTypeId: registeredBy,
                Location: loc,
                ProjectName: projectName,
                ContainerScope: containerScope),
            new DiRegistration(
                ServiceTypeId: optionsTypeId,
                ImplementationTypeId: optionsTypeId,
                Lifetime: optionsLifetime,
                RegisteredByTypeId: registeredBy,
                Location: loc,
                ProjectName: projectName,
                ContainerScope: containerScope)
        ];
    }

    private static List<DiRegistration> BuildDbContextFactoryRegistrations(
        InvocationExpressionSyntax invocation,
        string methodName,
        INamedTypeSymbol serviceType,
        string? registeredBy,
        SourceLocation? loc,
        string projectName,
        string? containerScope,
        SemanticModel semanticModel)
    {
        var isPooled = methodName == "AddPooledDbContextFactory";
        var factoryLifetime = isPooled
            ? ServiceLifetimeKind.Singleton
            : TryExtractLifetimeFromArguments(invocation.ArgumentList.Arguments, semanticModel) ?? ServiceLifetimeKind.Singleton;
        var contextTypeId = SymbolDependencyExtractor.GetConstructedTypeId(serviceType);
        var contextImplId = SymbolDependencyExtractor.GetTypeId(serviceType);
        var factoryTypeId = $"Microsoft.EntityFrameworkCore.IDbContextFactory<{contextTypeId}>";
        var optionsTypeId = $"Microsoft.EntityFrameworkCore.DbContextOptions<{contextTypeId}>";
        var contextLifetime = !isPooled && factoryLifetime == ServiceLifetimeKind.Transient
            ? ServiceLifetimeKind.Transient
            : ServiceLifetimeKind.Scoped;
        return
        [
            new DiRegistration(
                ServiceTypeId: factoryTypeId,
                ImplementationTypeId: factoryTypeId,
                Lifetime: factoryLifetime,
                RegisteredByTypeId: registeredBy,
                Location: loc,
                ProjectName: projectName,
                ContainerScope: containerScope),
            new DiRegistration(
                ServiceTypeId: optionsTypeId,
                ImplementationTypeId: optionsTypeId,
                Lifetime: factoryLifetime,
                RegisteredByTypeId: registeredBy,
                Location: loc,
                ProjectName: projectName,
                ContainerScope: containerScope),
            new DiRegistration(
                ServiceTypeId: contextTypeId,
                ImplementationTypeId: contextImplId,
                Lifetime: contextLifetime,
                RegisteredByTypeId: registeredBy,
                Location: loc,
                ProjectName: projectName,
                ContainerScope: containerScope)
        ];
    }

    private static DiRegistration CreateHttpClientFactoryRegistration(
        string? registeredBy,
        SourceLocation? location,
        string projectName,
        string? containerScope) =>
        new(
            ServiceTypeId: "System.Net.Http.IHttpClientFactory",
            ImplementationTypeId: "System.Net.Http.IHttpClientFactory",
            Lifetime: ServiceLifetimeKind.Singleton,
            RegisteredByTypeId: registeredBy,
            Location: location,
            ProjectName: projectName,
            ContainerScope: containerScope);

    private static (ServiceLifetimeKind ContextLifetime, ServiceLifetimeKind OptionsLifetime) TryExtractDbContextLifetimes(
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel semanticModel)
    {
        ServiceLifetimeKind? contextLifetime = null;
        ServiceLifetimeKind? optionsLifetime = null;
        var positionalLifetimes = new List<ServiceLifetimeKind>();

        foreach (var arg in args)
        {
            var lt = TryExtractSingleLifetime(arg.Expression, semanticModel);
            if (!lt.HasValue) continue;

            var argName = arg.NameColon?.Name.Identifier.ValueText;
            if (string.Equals(argName, "contextLifetime", StringComparison.Ordinal))
            {
                contextLifetime = lt.Value;
            }
            else if (string.Equals(argName, "optionsLifetime", StringComparison.Ordinal))
            {
                optionsLifetime = lt.Value;
            }
            else
            {
                positionalLifetimes.Add(lt.Value);
            }
        }

        if (!contextLifetime.HasValue && positionalLifetimes.Count >= 1)
        {
            contextLifetime = positionalLifetimes[0];
        }
        if (!optionsLifetime.HasValue && positionalLifetimes.Count >= 2)
        {
            optionsLifetime = positionalLifetimes[1];
        }

        var effContext = contextLifetime ?? ServiceLifetimeKind.Scoped;
        // EF Core defaults optionsLifetime independently to Scoped (not contextLifetime);
        // only Singleton contextLifetime promotes optionsLifetime to Singleton.
        var effOptions = optionsLifetime ?? ServiceLifetimeKind.Scoped;
        if (effContext == ServiceLifetimeKind.Singleton)
        {
            effOptions = ServiceLifetimeKind.Singleton;
        }
        return (effContext, effOptions);
    }

    private static ServiceLifetimeKind? TryExtractSingleLifetime(ExpressionSyntax expr, SemanticModel semanticModel)
    {
        var text = expr.ToString();
        if (TryParseLifetimeText(text) is { } namedLifetime)
        {
            return namedLifetime;
        }

        var exprType = semanticModel.GetTypeInfo(expr).Type;
        if (exprType?.Name != "ServiceLifetime")
        {
            return null;
        }

        var c = semanticModel.GetConstantValue(expr);
        if (c.HasValue && c.Value is int iv && iv is >= 0 and <= 2)
        {
            return TryMapLifetimeInt(iv);
        }
        return null;
    }

    private static ServiceLifetimeKind? TryParseLifetimeText(string text)
    {
        if (text.EndsWith(".Singleton", StringComparison.Ordinal) || text.Equals("Singleton", StringComparison.Ordinal))
            return ServiceLifetimeKind.Singleton;
        if (text.EndsWith(".Scoped", StringComparison.Ordinal) || text.Equals("Scoped", StringComparison.Ordinal))
            return ServiceLifetimeKind.Scoped;
        if (text.EndsWith(".Transient", StringComparison.Ordinal) || text.Equals("Transient", StringComparison.Ordinal))
            return ServiceLifetimeKind.Transient;
        return null;
    }

    private static ServiceLifetimeKind? TryMapLifetimeInt(int value) => value switch
    {
        0 => ServiceLifetimeKind.Singleton,
        1 => ServiceLifetimeKind.Scoped,
        2 => ServiceLifetimeKind.Transient,
        _ => null
    };

    private static bool IsFactoryOrInstanceRegistration(
        InvocationExpressionSyntax invocation,
        string methodName,
        int genericTypeArgCount,
        SemanticModel semanticModel)
    {
        if (SelfRegisteredGenericMethods.Contains(methodName) || methodName == "AddHttpClient")
        {
            return false;
        }

        var args = invocation.ArgumentList.Arguments;
        if (args.Count == 0)
        {
            return false;
        }

        // Any lambda argument (e.g. sp => new Impl(...)) or method-group factory delegate is a factory registration
        if (HasFactoryOrInstanceLambdaOrMethodGroup(args, semanticModel))
        {
            return true;
        }

        // Singleton instance overloads: AddSingleton(new Impl()), AddSingleton<ISvc>(new Impl()),
        // AddKeyedSingleton<ISvc>("key", new Impl()), AddSingleton(typeof(ISvc), new Impl())
        if (!methodName.Contains("Singleton", StringComparison.Ordinal) || genericTypeArgCount >= 2)
        {
            return false;
        }

        var isKeyed = methodName.Contains("Keyed", StringComparison.Ordinal);
        var startIdx = GetInstanceArgumentStartIndex(args, genericTypeArgCount, isKeyed);
        for (var i = startIdx; i < args.Count; i++)
        {
            if (IsInstanceOrDelegateArgument(args[i].Expression, semanticModel))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsInstanceOrDelegateArgument(ExpressionSyntax expr, SemanticModel semanticModel)
    {
        if (expr is TypeOfExpressionSyntax) return false;
        var typeInfo = semanticModel.GetTypeInfo(expr).Type;
        if (typeInfo is null) return false;
        var fullName = typeInfo.ToDisplayString();
        return fullName != "System.Type" &&
               !fullName.EndsWith(".ServiceLifetime", StringComparison.Ordinal);
    }

    private static string? TryExtractHelperCallContainerScope(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        // Check extension-method receiver first (e.g. `services.AddInfra()` or `new ServiceCollection().AddInfra()`)
        if (invocation.Expression is MemberAccessExpressionSyntax ma)
        {
            var recvType = semanticModel.GetTypeInfo(ma.Expression).Type;
            if (recvType is not null && IsServiceCollectionType(recvType))
            {
                return TryExtractContainerScopeFromExpression(ma.Expression, invocation.SyntaxTree, semanticModel);
            }
        }

        // Otherwise check explicit IServiceCollection argument (e.g. `Wiring.Reset(new ServiceCollection())` or `Wiring.Keep(main)`)
        foreach (var arg in invocation.ArgumentList.Arguments)
        {
            var argType = semanticModel.GetTypeInfo(arg.Expression).Type;
            if (argType is not null && IsServiceCollectionType(argType))
            {
                return TryExtractContainerScopeFromExpression(arg.Expression, invocation.SyntaxTree, semanticModel);
            }
        }

        return null;
    }

    private static string? TryExtractContainerScopeFromExpression(ExpressionSyntax expr, SyntaxTree tree, SemanticModel semanticModel)
    {
        var cur = expr;
        while (cur is ParenthesizedExpressionSyntax paren)
        {
            cur = paren.Expression;
        }

        if (cur is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
        {
            var createdType = semanticModel.GetTypeInfo(cur).Type;
            if (createdType is not null && IsServiceCollectionType(createdType))
            {
                return $"local:{tree.FilePath}:{cur.SpanStart}";
            }
            return null;
        }

        if (cur is IdentifierNameSyntax ident &&
            semanticModel.GetSymbolInfo(ident).Symbol is ILocalSymbol local &&
            local.DeclaringSyntaxReferences.Length > 0 &&
            local.DeclaringSyntaxReferences[0].GetSyntax() is VariableDeclaratorSyntax decl &&
            decl.Initializer?.Value is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
        {
            return $"local:{decl.SyntaxTree.FilePath}:{decl.SpanStart}";
        }

        return null;
    }

    private static string? TryExtractContainerScope(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var receiver = UnwrapInvocationReceiver(invocation);
        if (receiver is null)
        {
            return null;
        }

        if (receiver is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
        {
            var createdType = semanticModel.GetTypeInfo(receiver).Type;
            if (createdType is not null && IsServiceCollectionType(createdType))
            {
                return $"local:{invocation.SyntaxTree.FilePath}:{receiver.SpanStart}";
            }
            return null;
        }

        return TryExtractContainerScopeFromLocalIdentifier(receiver, semanticModel);
    }

    private static ExpressionSyntax? UnwrapInvocationReceiver(InvocationExpressionSyntax invocation)
    {
        ExpressionSyntax? receiver = invocation.Expression is MemberAccessExpressionSyntax ma ? ma.Expression : null;
        while (receiver is not null)
        {
            if (receiver is ParenthesizedExpressionSyntax paren)
            {
                receiver = paren.Expression;
                continue;
            }
            if (receiver is InvocationExpressionSyntax innerInv &&
                innerInv.Expression is MemberAccessExpressionSyntax innerMa)
            {
                receiver = innerMa.Expression;
                continue;
            }
            break;
        }
        return receiver;
    }

    private static string? TryExtractContainerScopeFromLocalIdentifier(ExpressionSyntax receiver, SemanticModel semanticModel)
    {
        if (receiver is IdentifierNameSyntax ident &&
            semanticModel.GetSymbolInfo(ident).Symbol is ILocalSymbol local &&
            local.DeclaringSyntaxReferences.Length > 0 &&
            local.DeclaringSyntaxReferences[0].GetSyntax() is VariableDeclaratorSyntax decl &&
            decl.Initializer?.Value is ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax)
        {
            return $"local:{decl.SyntaxTree.FilePath}:{decl.SpanStart}";
        }

        return null;
    }



    private static bool IsServiceCollectionCall(IMethodSymbol method, InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var receiver = method.ReceiverType;
        if (receiver is not null && IsServiceCollectionType(receiver))
        {
            return true;
        }

        if (method.Parameters.Length > 0 && IsServiceCollectionType(method.Parameters[0].Type))
        {
            return true;
        }

        if (invocation.Expression is MemberAccessExpressionSyntax ma)
        {
            var exprType = semanticModel.GetTypeInfo(ma.Expression).Type;
            if (exprType is not null && IsServiceCollectionType(exprType))
            {
                return true;
            }
        }

        return method.ContainingNamespace?.ToDisplayString().Contains("DependencyInjection", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool IsServiceCollectionType(ITypeSymbol type) =>
        type.Name is "IServiceCollection" or "ServiceCollection" or "IdentityBuilder" ||
        type.AllInterfaces.Any(i => i.Name == "IServiceCollection");



    private static INamedTypeSymbol? TryInferImplementationFromArguments(
        InvocationExpressionSyntax invocation,
        string methodName,
        INamedTypeSymbol? serviceType,
        bool allowTypeOf,
        SemanticModel semanticModel)
    {
        var isKeyed = methodName.Contains("Keyed", StringComparison.Ordinal);
        var args = invocation.ArgumentList.Arguments;

        for (var i = 0; i < args.Count; i++)
        {
            var inferred = TryInferImplementationFromArgument(
                args[i].Expression, i, methodName, serviceType, allowTypeOf, isKeyed, semanticModel);
            if (inferred is not null)
            {
                return inferred;
            }
        }
        return null;
    }

    private static INamedTypeSymbol? TryInferImplementationFromArgument(
        ExpressionSyntax expr,
        int argIndex,
        string methodName,
        INamedTypeSymbol? serviceType,
        bool allowTypeOf,
        bool isKeyed,
        SemanticModel semanticModel)
    {
        switch (expr)
        {
            case LambdaExpressionSyntax lambda:
                return TryInferFromLambda(lambda, methodName, serviceType, semanticModel);

            case ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax:
                return semanticModel.GetTypeInfo(expr).Type as INamedTypeSymbol;

            case TypeOfExpressionSyntax typeOfExpr when allowTypeOf:
                return semanticModel.GetTypeInfo(typeOfExpr.Type).Type as INamedTypeSymbol;

            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                return TryInferFromIdentifierOrMemberAccess(
                    expr, argIndex, methodName, serviceType, allowTypeOf, isKeyed, semanticModel);

            default:
                return null;
        }
    }

    private static INamedTypeSymbol? TryInferFromLambda(
        LambdaExpressionSyntax lambda,
        string methodName,
        INamedTypeSymbol? serviceType,
        SemanticModel semanticModel)
    {
        var returnType = TryGetLambdaReturnedType(lambda, semanticModel);
        if (returnType is not null && IsCompatibleServiceImpl(returnType, serviceType, methodName))
        {
            return returnType;
        }
        return null;
    }

    private static INamedTypeSymbol? TryInferFromIdentifierOrMemberAccess(
        ExpressionSyntax expr,
        int argIndex,
        string methodName,
        INamedTypeSymbol? serviceType,
        bool allowTypeOf,
        bool isKeyed,
        SemanticModel semanticModel)
    {
        // Skip the serviceKey argument in AddKeyed*(key, ...) when it's arg 0 (generic) or arg 1 (non-generic)
        if (IsSkippedKeyedArgument(argIndex, allowTypeOf, isKeyed))
        {
            return null;
        }
        if (semanticModel.GetSymbolInfo(expr).Symbol is IMethodSymbol mgMethod)
        {
            var concreteFromBody = TryGetMethodReturnedConcreteType(mgMethod, semanticModel.Compilation);
            if (concreteFromBody is not null &&
                IsCompatibleServiceImpl(concreteFromBody, serviceType, methodName))
            {
                return concreteFromBody;
            }
            if (mgMethod.ReturnType is INamedTypeSymbol mgRetType &&
                IsCompatibleServiceImpl(mgRetType, serviceType, methodName))
            {
                return mgRetType;
            }
        }
        if (semanticModel.GetTypeInfo(expr).Type is INamedTypeSymbol varType &&
            IsCompatibleConcreteVariableType(varType, serviceType))
        {
            return varType;
        }
        return null;
    }

    private static bool IsSkippedKeyedArgument(int argIndex, bool allowTypeOf, bool isKeyed) =>
        isKeyed && ((allowTypeOf && argIndex == 0) || (!allowTypeOf && argIndex == 1));

    private static bool IsCompatibleServiceImpl(
        INamedTypeSymbol candidate,
        INamedTypeSymbol? serviceType,
        string methodName) =>
        serviceType is null || methodName == "AddHostedService" || IsCompatibleImplementation(candidate, serviceType);

    private static bool IsCompatibleConcreteVariableType(INamedTypeSymbol varType, INamedTypeSymbol? serviceType) =>
        !varType.IsAbstract &&
        varType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Class &&
        varType.SpecialType == SpecialType.None &&
        !IsServiceCollectionType(varType) &&
        (serviceType is null || !SymbolEqualityComparer.Default.Equals(varType, serviceType));

    private static INamedTypeSymbol? TryGetMethodReturnedConcreteType(IMethodSymbol method, Compilation compilation)
    {
        var target = (method.ReducedFrom ?? method).OriginalDefinition;
        foreach (var syntaxRef in target.DeclaringSyntaxReferences)
        {
            if (!compilation.ContainsSyntaxTree(syntaxRef.SyntaxTree)) continue;
            var model = compilation.GetSemanticModel(syntaxRef.SyntaxTree);
            var syntax = syntaxRef.GetSyntax();
            SyntaxNode? body = syntax switch
            {
                MethodDeclarationSyntax m => (SyntaxNode?)m.ExpressionBody?.Expression ?? m.Body,
                LocalFunctionStatementSyntax lf => (SyntaxNode?)lf.ExpressionBody?.Expression ?? lf.Body,
                _ => null
            };
            if (body is null) continue;
            var concrete = TryGetConcreteReturnType(body, model);
            if (concrete is not null)
            {
                return concrete;
            }
        }
        return null;
    }

    private static INamedTypeSymbol? TryGetConcreteReturnType(SyntaxNode body, SemanticModel model)
    {
        if (body is ExpressionSyntax exprBody)
        {
            return GetConcreteClassType(model.GetTypeInfo(exprBody).Type as INamedTypeSymbol);
        }
        foreach (var ret in body.DescendantNodes(n => n == body || n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<ReturnStatementSyntax>())
        {
            if (ret.Expression is null) continue;
            var found = GetConcreteClassType(model.GetTypeInfo(ret.Expression).Type as INamedTypeSymbol);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private static INamedTypeSymbol? GetConcreteClassType(INamedTypeSymbol? type)
    {
        if (type is null || type.IsAbstract || type.TypeKind != Microsoft.CodeAnalysis.TypeKind.Class)
        {
            return null;
        }
        return type;
    }

    private static bool IsCompatibleImplementation(INamedTypeSymbol candidate, INamedTypeSymbol serviceType)
    {
        if (SymbolEqualityComparer.Default.Equals(candidate, serviceType) ||
            SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, serviceType.OriginalDefinition))
        {
            return true;
        }

        for (var b = candidate.BaseType; b is not null; b = b.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(b, serviceType) ||
                SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, serviceType.OriginalDefinition))
            {
                return true;
            }
        }

        return candidate.AllInterfaces.Any(i =>
            SymbolEqualityComparer.Default.Equals(i, serviceType) ||
            SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, serviceType.OriginalDefinition));
    }

    private static INamedTypeSymbol? TryGetLambdaReturnedType(LambdaExpressionSyntax lambda, SemanticModel semanticModel)
    {
        if (lambda.ExpressionBody is not null)
        {
            return semanticModel.GetTypeInfo(lambda.ExpressionBody).Type as INamedTypeSymbol;
        }

        if (lambda.Block is not null)
        {
            var ret = lambda.Block
                .DescendantNodes(n => n == lambda.Block || n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<ReturnStatementSyntax>()
                .FirstOrDefault(r => r.Expression is not null);
            if (ret?.Expression is not null)
            {
                return semanticModel.GetTypeInfo(ret.Expression).Type as INamedTypeSymbol;
            }
        }

        return null;
    }

    private static (INamedTypeSymbol? Service, INamedTypeSymbol? Impl) TryExtractNonGenericTypes(
        InvocationExpressionSyntax invocation,
        string methodName,
        SemanticModel semanticModel)
    {
        var args = invocation.ArgumentList.Arguments;
        if (args.Count == 0)
        {
            return (null, null);
        }

        var typeofArgs = args
            .Select(a => a.Expression as TypeOfExpressionSyntax)
            .Where(t => t is not null)
            .Select(t => semanticModel.GetTypeInfo(t!.Type).Type as INamedTypeSymbol)
            .Where(t => t is not null)
            .Cast<INamedTypeSymbol>()
            .ToList();

        if (typeofArgs.Count >= 2)
        {
            return (typeofArgs[0], typeofArgs[1]);
        }

        if (typeofArgs.Count == 1)
        {
            // e.g. AddSingleton(typeof(ISvc), sp => new Impl()) or AddSingleton(typeof(ISvc), new Impl()) or AddSingleton(typeof(Impl))
            // allowTypeOf = false so args[0] (typeof(ISvc)) is NOT returned as the implementation!
            var inferred = TryInferImplementationFromArguments(invocation, methodName, typeofArgs[0], allowTypeOf: false, semanticModel);
            return (typeofArgs[0], inferred ?? typeofArgs[0]);
        }

        // e.g. AddSingleton(new MyInstance()) or AddKeyedSingleton("key", new MyInstance())
        // Only Singleton overloads accept an instance without typeof(T); runtime System.Type variables
        // (e.g. AddSingleton(serviceType, factory) or AddTransient(refitInterfaceType, ...)) are dynamic and unresolved.
        if (!methodName.Contains("Singleton", StringComparison.Ordinal))
        {
            return (null, null);
        }

        var startIdx = methodName.Contains("Keyed", StringComparison.Ordinal) && args.Count >= 2 ? 1 : 0;
        if (startIdx < args.Count &&
            semanticModel.GetTypeInfo(args[startIdx].Expression).Type is INamedTypeSymbol instType &&
            instType.SpecialType == SpecialType.None &&
            !IsRuntimeReflectionType(instType))
        {
            return (instType, instType);
        }

        return (null, null);
    }

    private static bool IsRuntimeReflectionType(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? cur = type; cur is not null; cur = cur.BaseType)
        {
            var full = cur.ToDisplayString();
            if (full is "System.Type" or "System.Reflection.TypeInfo" or "System.Reflection.MemberInfo")
            {
                return true;
            }
        }
        return false;
    }

    private static void CollectMinimalApiHandlers(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        HashSet<string> handlerIds)
    {
        CollectMinimalApiGenericHandlerTypes(invocation, semanticModel, handlerIds);
        foreach (var arg in invocation.ArgumentList.Arguments)
        {
            CollectMinimalApiArgumentHandler(arg, semanticModel, handlerIds);
        }
    }

    private static void CollectMinimalApiGenericHandlerTypes(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel,
        HashSet<string> handlerIds)
    {
        var genericName = invocation.Expression switch
        {
            GenericNameSyntax gn => gn,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax mgn } => mgn,
            _ => null
        };
        if (genericName is null) return;
        foreach (var ta in genericName.TypeArgumentList.Arguments)
        {
            if (semanticModel.GetTypeInfo(ta).Type is INamedTypeSymbol named)
            {
                handlerIds.Add(SymbolDependencyExtractor.GetTypeId(named));
            }
        }
    }

    private static void CollectMinimalApiArgumentHandler(
        ArgumentSyntax arg,
        SemanticModel semanticModel,
        HashSet<string> handlerIds)
    {
        var symInfo = semanticModel.GetSymbolInfo(arg.Expression);
        var sym = symInfo.Symbol ?? symInfo.CandidateSymbols.FirstOrDefault();
        if (sym is IMethodSymbol handlerMethod)
        {
            AddMinimalApiMethodHandler(handlerMethod, handlerIds);
        }
        else if (arg.Expression is LambdaExpressionSyntax lambda)
        {
            foreach (var node in lambda.DescendantNodes())
            {
                CollectMinimalApiLambdaNode(node, semanticModel, handlerIds);
            }
        }
    }

    private static void AddMinimalApiMethodHandler(IMethodSymbol handlerMethod, HashSet<string> handlerIds)
    {
        handlerIds.Add(SymbolDependencyExtractor.GetMethodId(handlerMethod));
        if (handlerMethod.ContainingType is not null)
        {
            handlerIds.Add(SymbolDependencyExtractor.GetTypeId(handlerMethod.ContainingType));
        }
    }

    private static void CollectMinimalApiLambdaNode(
        SyntaxNode node,
        SemanticModel semanticModel,
        HashSet<string> handlerIds)
    {
        switch (node)
        {
            case InvocationExpressionSyntax innerInv:
                var innerInfo = semanticModel.GetSymbolInfo(innerInv);
                var m = innerInfo.Symbol as IMethodSymbol
                    ?? innerInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                if (m is not null)
                {
                    AddMinimalApiMethodHandler(m, handlerIds);
                }
                break;

            case ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax:
                if (semanticModel.GetTypeInfo(node).Type is INamedTypeSymbol created)
                {
                    handlerIds.Add(SymbolDependencyExtractor.GetTypeId(created));
                }
                break;

            case ParameterSyntax paramSyntax when paramSyntax.Type is not null:
                if (semanticModel.GetTypeInfo(paramSyntax.Type).Type is INamedTypeSymbol paramType)
                {
                    handlerIds.Add(SymbolDependencyExtractor.GetTypeId(paramType));
                }
                break;
        }
    }

    private static List<InvocationExpressionSyntax> CollectInvocationsInExecutionOrder(SyntaxNode root)
    {
        var collector = new ExecutionOrderInvocationCollector();
        collector.Visit(root);
        return collector.Invocations;
    }

    private sealed class ExecutionOrderInvocationCollector : CSharpSyntaxWalker
    {
        public List<InvocationExpressionSyntax> Invocations { get; } = [];

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            // Visit receiver chains and arguments before recording the outer call so fluent chains
            // (e.g. services.AddScoped<A>().TryAddSingleton<B>()) are processed in runtime execution order.
            Visit(node.Expression);
            Visit(node.ArgumentList);
            Invocations.Add(node);
        }
    }


    private static bool IsGeneratedPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ||
        path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase);

    internal static string? FormatServiceKeyConstant(object? value, ITypeSymbol? exprType = null) =>
        DiSyntaxHelpers.FormatServiceKeyConstant(value, exprType);
}

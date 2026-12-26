using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TypeKind = Microsoft.CodeAnalysis.TypeKind;

namespace ArchLens.Extraction.Roslyn;

internal static class ScrutorDiExtractor
{
    private const string NamespacePrefix = "Scrutor";

    private static readonly HashSet<string> SourceMethods = new(StringComparer.Ordinal)
    {
        "FromAssemblies", "FromAssemblyOf", "FromAssembliesOf", "FromCallingAssembly",
        "FromExecutingAssembly", "FromApplicationDependencies", "FromDependencyContext", "FromType"
    };

    private static readonly HashSet<string> FilterMethods = new(StringComparer.Ordinal)
    {
        "AssignableTo", "AssignableToAny", "InNamespaceOf", "InNamespaces", "InNamespace"
    };

    private static readonly HashSet<string> SkippedInterfaces = new(StringComparer.Ordinal)
    {
        "System.IDisposable", "System.IAsyncDisposable", "System.IEquatable",
        "System.IComparable", "System.ICloneable"
    };

    public static List<DiRegistration> Extract(
        Compilation compilation,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var results = new List<DiRegistration>();
        if (!IsScrutorAvailable(compilation))
        {
            return results;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
            {
                continue;
            }

            var semanticModel = getSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!IsScanInvocation(invocation, semanticModel))
                {
                    continue;
                }

                ProcessScan(invocation, compilation, projectName, rootDir, semanticModel, includeGenerated, seen, results);
            }
        }

        return results;
    }

    private static bool IsScrutorAvailable(Compilation compilation)
    {
        foreach (var identity in compilation.ReferencedAssemblyNames)
        {
            if (identity.Name.Equals(NamespacePrefix, StringComparison.Ordinal) ||
                identity.Name.StartsWith(NamespacePrefix + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return compilation.GetTypeByMetadataName("Scrutor.ServiceCollectionExtensions") is not null ||
               compilation.GetTypeByMetadataName("Scrutor") is not null;
    }

    private static bool IsScanInvocation(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        if (DiSyntaxHelpers.GetInvokedMethodName(invocation) != "Scan")
        {
            return false;
        }

        var method = GetMethodSymbol(invocation, semanticModel);
        if (method is not null)
        {
            return NamespaceMatchesPrefix(method.ContainingNamespace, NamespacePrefix);
        }

        return IsServiceCollectionReceiver(invocation, semanticModel);
    }

    private static bool IsServiceCollectionReceiver(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        return invocation.Expression is MemberAccessExpressionSyntax memberAccess &&
               IsServiceCollectionType(semanticModel.GetTypeInfo(memberAccess.Expression).Type);
    }

    private static bool IsServiceCollectionType(ITypeSymbol? type)
    {
        return type is not null &&
               (type.Name is "IServiceCollection" or "ServiceCollection" ||
                type.AllInterfaces.Any(i => i.Name == "IServiceCollection"));
    }

    private static void ProcessScan(
        InvocationExpressionSyntax scanInvocation,
        Compilation compilation,
        string projectName,
        string rootDir,
        SemanticModel semanticModel,
        bool includeGenerated,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var lambdaBodies = scanInvocation.ArgumentList.Arguments
            .Select(a => a.Expression)
            .OfType<LambdaExpressionSyntax>()
            .Select(l => l.Body);

        foreach (var body in lambdaBodies)
        {
            foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
            {
                var methodName = DiSyntaxHelpers.GetInvokedMethodName(invocation);
                if (methodName is null ||
                    !SourceMethods.Contains(methodName) ||
                    !IsScrutorInvocation(invocation, semanticModel))
                {
                    continue;
                }

                ProcessFromInvocation(
                    invocation, methodName, compilation, projectName, rootDir,
                    semanticModel, includeGenerated, seen, results);
            }
        }
    }

    private static void ProcessFromInvocation(
        InvocationExpressionSyntax fromInvocation,
        string methodName,
        Compilation compilation,
        string projectName,
        string rootDir,
        SemanticModel semanticModel,
        bool includeGenerated,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var candidates = ResolveCandidateTypes(fromInvocation, methodName, compilation, includeGenerated, semanticModel);
        if (candidates.Count == 0)
        {
            return;
        }

        var chain = GetOutwardChain(fromInvocation);
        for (var i = 1; i < chain.Count; i++)
        {
            var name = DiSyntaxHelpers.GetInvokedMethodName(chain[i]);
            if (name is not null && SourceMethods.Contains(name))
            {
                break;
            }
            if (name != "AddClasses")
            {
                continue;
            }

            var segment = new List<InvocationExpressionSyntax> { chain[i] };
            for (var j = i + 1; j < chain.Count; j++)
            {
                var nextName = DiSyntaxHelpers.GetInvokedMethodName(chain[j]);
                if (nextName == "AddClasses" || (nextName is not null && SourceMethods.Contains(nextName)))
                {
                    break;
                }
                segment.Add(chain[j]);
            }

            ProcessChain(candidates, segment, chain[i], compilation, projectName, rootDir, semanticModel, seen, results);
        }
    }

    private static void ProcessChain(
        List<INamedTypeSymbol> candidates,
        List<InvocationExpressionSyntax> chain,
        InvocationExpressionSyntax addClasses,
        Compilation compilation,
        string projectName,
        string rootDir,
        SemanticModel semanticModel,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var predicateCalls = new List<InvocationExpressionSyntax>();
        var publicOnly = ParsePublicOnly(addClasses, semanticModel, predicateCalls);
        var filterCalls = predicateCalls
            .Concat(chain.Where(inv => FilterMethods.Contains(DiSyntaxHelpers.GetInvokedMethodName(inv) ?? string.Empty)))
            .ToList();
        var (assignableGroups, namespaceGroups) = ParseFilters(filterCalls, semanticModel);
        var strategies = ParseStrategies(chain, semanticModel);
        var lifetime = ResolveLifetime(chain);
        var isTryAdd = HasTryAddStrategy(chain, semanticModel);
        var location = GetInvocationLocation(addClasses, rootDir);
        var registeredBy = GetEnclosingTypeId(addClasses, semanticModel, projectName);

        foreach (var candidate in candidates)
        {
            if (!MatchesCandidate(candidate, publicOnly, compilation, assignableGroups, namespaceGroups))
            {
                continue;
            }

            var serviceTypes = ResolveServiceTypes(
                candidate,
                strategies.AsSelf,
                strategies.AsInterfaces,
                strategies.AsSelfWithInterfaces,
                strategies.AsMatchingInterface,
                strategies.AsTypes,
                strategies.HasAny);

            foreach (var serviceType in serviceTypes)
            {
                EmitRegistration(
                    serviceType, candidate, lifetime, registeredBy, location, projectName, isTryAdd, seen, results);
            }
        }
    }

    private static bool ParsePublicOnly(
        InvocationExpressionSyntax addClasses,
        SemanticModel semanticModel,
        List<InvocationExpressionSyntax> predicateCalls)
    {
        var publicOnly = true;
        foreach (var argument in addClasses.ArgumentList.Arguments)
        {
            var argumentName = argument.NameColon?.Name.Identifier.ValueText;
            if (argumentName is null or "publicOnly")
            {
                var constant = semanticModel.GetConstantValue(argument.Expression);
                if (constant.HasValue && constant.Value is bool boolValue)
                {
                    publicOnly = boolValue;
                }
            }

            if (argument.Expression is LambdaExpressionSyntax lambda)
            {
                predicateCalls.AddRange(lambda.Body.DescendantNodesAndSelf()
                    .OfType<InvocationExpressionSyntax>()
                    .Where(invocation => IsIncludedPredicateInvocation(invocation, lambda.Body)));
            }
        }

        return publicOnly;
    }

    private static bool IsIncludedPredicateInvocation(InvocationExpressionSyntax invocation, SyntaxNode boundary)
    {
        for (var current = invocation.Parent; current is not null && current != boundary; current = current.Parent)
        {
            if (current is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.LogicalNotExpression))
            {
                return false;
            }

            if (current is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.LogicalOrExpression))
            {
                return false;
            }
        }

        return true;
    }

    private static (List<List<INamedTypeSymbol>> Assignable, List<List<string>> Namespaces) ParseFilters(
        List<InvocationExpressionSyntax> calls,
        SemanticModel semanticModel)
    {
        var assignable = new List<List<INamedTypeSymbol>>();
        var namespaces = new List<List<string>>();

        foreach (var call in calls)
        {
            var methodName = DiSyntaxHelpers.GetInvokedMethodName(call);
            if (methodName is null)
            {
                continue;
            }

            if (methodName is "AssignableTo" or "AssignableToAny")
            {
                var types = CollectTypeArguments(call, semanticModel);
                if (types.Count > 0)
                {
                    assignable.Add(types);
                }
            }
            else if (methodName == "InNamespaceOf")
            {
                var type = CollectTypeArguments(call, semanticModel).FirstOrDefault();
                if (type is not null)
                {
                    namespaces.Add([GetNamespaceName(type)]);
                }
            }
            else if (methodName is "InNamespace" or "InNamespaces")
            {
                var names = ExtractStringLiterals(call, semanticModel);
                if (names.Count > 0)
                {
                    namespaces.Add(names);
                }
            }
        }

        return (assignable, namespaces);
    }

    private static (
        bool AsSelf,
        bool AsInterfaces,
        bool AsSelfWithInterfaces,
        bool AsMatchingInterface,
        List<INamedTypeSymbol> AsTypes,
        bool HasAny) ParseStrategies(List<InvocationExpressionSyntax> chain, SemanticModel semanticModel)
    {
        var asSelf = false;
        var asInterfaces = false;
        var asSelfWithInterfaces = false;
        var asMatchingInterface = false;
        var asTypes = new List<INamedTypeSymbol>();

        foreach (var invocation in chain.Skip(1))
        {
            switch (DiSyntaxHelpers.GetInvokedMethodName(invocation))
            {
                case "AsSelf":
                    asSelf = true;
                    break;
                case "AsImplementedInterfaces":
                    asInterfaces = true;
                    break;
                case "AsSelfWithInterfaces":
                    asSelfWithInterfaces = true;
                    break;
                case "AsMatchingInterface":
                    asMatchingInterface = true;
                    break;
                case "As":
                    asTypes.AddRange(CollectTypeArguments(invocation, semanticModel));
                    break;
            }
        }

        var hasAny = asSelf || asInterfaces || asSelfWithInterfaces || asMatchingInterface || asTypes.Count > 0;
        return (asSelf, asInterfaces, asSelfWithInterfaces, asMatchingInterface, asTypes, hasAny);
    }

    private static List<INamedTypeSymbol> ResolveServiceTypes(
        INamedTypeSymbol implementationType,
        bool asSelf,
        bool asInterfaces,
        bool asSelfWithInterfaces,
        bool asMatchingInterface,
        List<INamedTypeSymbol> asTypes,
        bool hasAny)
    {
        var result = new List<INamedTypeSymbol>();
        var serviceIds = new HashSet<string>(StringComparer.Ordinal);

        if (asSelf || asSelfWithInterfaces)
        {
            AddService(result, serviceIds, implementationType);
        }

        if (asInterfaces || asSelfWithInterfaces)
        {
            foreach (var iface in implementationType.AllInterfaces)
            {
                if (!IsSkippedInterface(iface))
                {
                    AddService(result, serviceIds, iface);
                }
            }
        }

        if (asMatchingInterface)
        {
            var expectedName = "I" + implementationType.Name;
            foreach (var iface in implementationType.AllInterfaces)
            {
                if (iface.Name.Equals(expectedName, StringComparison.Ordinal) && !IsSkippedInterface(iface))
                {
                    AddService(result, serviceIds, iface);
                }
            }
        }

        foreach (var target in asTypes)
        {
            if (IsAssignableTo(implementationType, target))
            {
                AddService(result, serviceIds, target);
            }
        }

        if (!hasAny)
        {
            AddService(result, serviceIds, implementationType);
        }

        return result;
    }

    private static void AddService(
        List<INamedTypeSymbol> services,
        HashSet<string> serviceIds,
        INamedTypeSymbol type)
    {
        if (serviceIds.Add(SymbolDependencyExtractor.GetTypeId(type)))
        {
            services.Add(type);
        }
    }

    private static ServiceLifetimeKind ResolveLifetime(List<InvocationExpressionSyntax> chain)
    {
        var lifetime = ServiceLifetimeKind.Transient;
        foreach (var invocation in chain.Skip(1))
        {
            switch (DiSyntaxHelpers.GetInvokedMethodName(invocation))
            {
                case "WithSingletonLifetime":
                    lifetime = ServiceLifetimeKind.Singleton;
                    break;
                case "WithScopedLifetime":
                    lifetime = ServiceLifetimeKind.Scoped;
                    break;
                case "WithTransientLifetime":
                    lifetime = ServiceLifetimeKind.Transient;
                    break;
            }
        }

        return lifetime;
    }

    private static bool HasTryAddStrategy(List<InvocationExpressionSyntax> chain, SemanticModel semanticModel)
    {
        foreach (var invocation in chain.Skip(1))
        {
            if (DiSyntaxHelpers.GetInvokedMethodName(invocation) != "UsingRegistrationStrategy")
            {
                continue;
            }

            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                var symbol = semanticModel.GetSymbolInfo(argument.Expression).Symbol;
                if (symbol?.Name is "Skip" or "TryAdd")
                {
                    return true;
                }

                var text = argument.Expression.ToString().Trim();
                if (text.EndsWith(".Skip", StringComparison.Ordinal) ||
                    text.EndsWith(".TryAdd", StringComparison.Ordinal) ||
                    text.Equals("Skip", StringComparison.Ordinal) ||
                    text.Equals("TryAdd", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static List<INamedTypeSymbol> ResolveCandidateTypes(
        InvocationExpressionSyntax fromInvocation,
        string methodName,
        Compilation compilation,
        bool includeGenerated,
        SemanticModel semanticModel)
    {
        var result = new List<INamedTypeSymbol>();

        if (methodName == "FromType")
        {
            result.AddRange(CollectTypeArguments(fromInvocation, semanticModel));
        }
        else if (methodName is "FromAssemblyOf" or "FromAssembliesOf")
        {
            foreach (var type in CollectTypeArguments(fromInvocation, semanticModel))
            {
                AddAssemblyTypes(type.ContainingAssembly, compilation, includeGenerated, result);
            }
        }
        else if (methodName == "FromAssemblies")
        {
            foreach (var assembly in GetFromAssembliesAssemblies(fromInvocation, compilation, semanticModel))
            {
                AddAssemblyTypes(assembly, compilation, includeGenerated, result);
            }
        }
        else
        {
            AddAssemblyTypes(compilation.Assembly, compilation, includeGenerated, result);
        }

        return result;
    }

    private static List<IAssemblySymbol> GetFromAssembliesAssemblies(
        InvocationExpressionSyntax invocation,
        Compilation compilation,
        SemanticModel semanticModel)
    {
        var result = new List<IAssemblySymbol>();
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var expression = argument.Expression;
            if (expression is MemberAccessExpressionSyntax
                {
                    Name.Identifier.ValueText: "Assembly",
                    Expression: TypeOfExpressionSyntax typeOf
                } &&
                semanticModel.GetTypeInfo(typeOf.Type).Type is INamedTypeSymbol type)
            {
                result.Add(type.ContainingAssembly);
            }
            else if (expression is InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Assembly" }
                } nested &&
                DiSyntaxHelpers.GetInvokedMethodName(nested) is
                    "GetExecutingAssembly" or "GetCallingAssembly" or "GetEntryAssembly")
            {
                result.Add(compilation.Assembly);
            }
        }

        return result;
    }

    private static void AddAssemblyTypes(
        IAssemblySymbol assembly,
        Compilation compilation,
        bool includeGenerated,
        List<INamedTypeSymbol> result)
    {
        var isSourceAssembly = SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly);
        var allTypes = new List<INamedTypeSymbol>();
        CollectNamespaceTypes(assembly.GlobalNamespace, allTypes);

        foreach (var type in allTypes)
        {
            if (!isSourceAssembly || HasUserSourceLocation(type, includeGenerated))
            {
                result.Add(type);
            }
        }
    }

    private static void CollectNamespaceTypes(INamespaceSymbol ns, List<INamedTypeSymbol> result)
    {
        foreach (var child in ns.GetNamespaceMembers())
        {
            CollectNamespaceTypes(child, result);
        }

        foreach (var type in ns.GetTypeMembers())
        {
            CollectTypeAndNested(type, result);
        }
    }

    private static void CollectTypeAndNested(INamedTypeSymbol type, List<INamedTypeSymbol> result)
    {
        result.Add(type);
        foreach (var nested in type.GetTypeMembers())
        {
            CollectTypeAndNested(nested, result);
        }
    }

    private static bool HasUserSourceLocation(INamedTypeSymbol type, bool includeGenerated)
    {
        if (includeGenerated)
        {
            return type.Locations.Any(location => location.IsInSource);
        }

        return type.Locations.Any(location =>
            location.IsInSource && !GeneratedCodeClassifier.IsGeneratedSyntaxTree(location.SourceTree));
    }

    private static bool MatchesCandidate(
        INamedTypeSymbol type,
        bool publicOnly,
        Compilation compilation,
        List<List<INamedTypeSymbol>> assignableGroups,
        List<List<string>> namespaceGroups)
    {
        if (!IsScannableClass(type) || !IsAccessible(type, publicOnly, compilation))
        {
            return false;
        }

        foreach (var group in assignableGroups)
        {
            if (!group.Any(target => IsAssignableTo(type, target)))
            {
                return false;
            }
        }

        foreach (var group in namespaceGroups)
        {
            if (!group.Any(ns => NamespaceMatches(type, ns)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsScannableClass(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || type.IsImplicitlyDeclared)
        {
            return false;
        }

        if (type.Name.StartsWith("<", StringComparison.Ordinal) || type.SpecialType != SpecialType.None)
        {
            return false;
        }

        return !DerivesFrom(type, "System.Exception") &&
               !DerivesFrom(type, "System.Attribute") &&
               !DerivesFrom(type, "System.MulticastDelegate");
    }

    private static bool DerivesFrom(INamedTypeSymbol type, string fullName)
    {
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (baseType.Name == fullName || baseType.ToDisplayString().Equals(fullName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAccessible(INamedTypeSymbol type, bool publicOnly, Compilation compilation)
    {
        if (publicOnly)
        {
            return IsEffectivelyPublic(type);
        }

        return compilation.IsSymbolAccessibleWithin(type, compilation.Assembly);
    }

    private static bool IsEffectivelyPublic(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }

        return true;
    }

    private static bool NamespaceMatches(INamedTypeSymbol type, string expectedNamespace)
    {
        var actual = GetNamespaceName(type);
        if (expectedNamespace.Length == 0)
        {
            return actual.Length == 0;
        }

        return actual.Equals(expectedNamespace, StringComparison.Ordinal) ||
               actual.StartsWith(expectedNamespace + ".", StringComparison.Ordinal);
    }

    private static string GetNamespaceName(INamedTypeSymbol type)
    {
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString()
            : string.Empty;
    }

    private static List<string> ExtractStringLiterals(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var result = new List<string>();
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var constant = semanticModel.GetConstantValue(argument.Expression);
            if (constant.HasValue && constant.Value is string value)
            {
                result.Add(value);
            }
        }

        return result;
    }

    private static bool IsAssignableTo(INamedTypeSymbol implementationType, INamedTypeSymbol targetType)
    {
        if (MatchesType(implementationType, targetType))
        {
            return true;
        }

        foreach (var iface in implementationType.AllInterfaces)
        {
            if (MatchesType(iface, targetType))
            {
                return true;
            }
        }

        for (var baseType = implementationType.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (MatchesType(baseType, targetType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesType(INamedTypeSymbol candidate, INamedTypeSymbol target)
    {
        if (SymbolEqualityComparer.Default.Equals(candidate, target))
        {
            return true;
        }

        var targetIsOpen = target.IsUnboundGenericType ||
                           target.TypeArguments.Any(arg => arg is ITypeParameterSymbol);
        return targetIsOpen &&
               SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, target.OriginalDefinition);
    }

    private static bool IsSkippedInterface(INamedTypeSymbol iface)
    {
        var definition = iface.OriginalDefinition;
        var ns = definition.ContainingNamespace is { IsGlobalNamespace: false } containingNs
            ? containingNs.ToDisplayString()
            : string.Empty;
        var fullName = ns.Length == 0 ? definition.Name : $"{ns}.{definition.Name}";
        return SkippedInterfaces.Contains(fullName);
    }

    private static List<INamedTypeSymbol> CollectTypeArguments(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var method = GetMethodSymbol(invocation, semanticModel);
        var result = DiSyntaxHelpers.GetGenericTypeArguments(invocation, method, semanticModel);

        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.Expression is TypeOfExpressionSyntax typeOf &&
                semanticModel.GetTypeInfo(typeOf.Type).Type is INamedTypeSymbol type)
            {
                result.Add(type);
            }
        }

        return result;
    }

    private static bool IsScrutorInvocation(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var method = GetMethodSymbol(invocation, semanticModel);
        return method is not null && NamespaceMatchesPrefix(method.ContainingNamespace, NamespacePrefix);
    }

    private static IMethodSymbol? GetMethodSymbol(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var info = semanticModel.GetSymbolInfo(invocation);
        return info.Symbol as IMethodSymbol ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
    }

    private static bool NamespaceMatchesPrefix(INamespaceSymbol? ns, string prefix)
    {
        if (ns is null || ns.IsGlobalNamespace)
        {
            return false;
        }

        var name = ns.ToDisplayString();
        return name.Equals(prefix, StringComparison.Ordinal) ||
               name.StartsWith(prefix + ".", StringComparison.Ordinal);
    }

    private static List<InvocationExpressionSyntax> GetOutwardChain(InvocationExpressionSyntax root)
    {
        var chain = new List<InvocationExpressionSyntax> { root };
        var current = root;
        while (current.Parent is MemberAccessExpressionSyntax memberAccess &&
               memberAccess.Expression == current &&
               memberAccess.Parent is InvocationExpressionSyntax outer)
        {
            chain.Add(outer);
            current = outer;
        }

        return chain;
    }

    private static void EmitRegistration(
        INamedTypeSymbol serviceType,
        INamedTypeSymbol implementationType,
        ServiceLifetimeKind lifetime,
        string? registeredBy,
        SourceLocation? location,
        string projectName,
        bool isTryAdd,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var serviceTypeId = SymbolDependencyExtractor.GetTypeId(serviceType);
        var implementationTypeId = SymbolDependencyExtractor.GetTypeId(implementationType);
        var key = $"{serviceTypeId}|{implementationTypeId}|{(int)lifetime}|{isTryAdd}";
        if (!seen.Add(key))
        {
            return;
        }

        results.Add(new DiRegistration(
            ServiceTypeId: serviceTypeId,
            ImplementationTypeId: implementationTypeId,
            Lifetime: lifetime,
            RegisteredByTypeId: registeredBy,
            Location: location,
            ProjectName: projectName,
            ContainerScope: null,
            IsTryAdd: isTryAdd));
    }

    private static SourceLocation? GetInvocationLocation(InvocationExpressionSyntax invocation, string rootDir)
    {
        var location = invocation.Expression is MemberAccessExpressionSyntax memberAccess
            ? memberAccess.Name.GetLocation()
            : invocation.GetLocation();
        return SymbolDependencyExtractor.ToSourceLocation(location, rootDir);
    }

    private static string? GetEnclosingTypeId(
        SyntaxNode node,
        SemanticModel semanticModel,
        string projectName)
    {
        var enclosing = semanticModel.GetEnclosingSymbol(node.SpanStart);
        var type = enclosing as INamedTypeSymbol ?? enclosing?.ContainingType;
        if (type is null)
        {
            return null;
        }

        if (type.IsImplicitlyDeclared && type.Name == "Program" && !string.IsNullOrWhiteSpace(projectName))
        {
            return $"{projectName}.Program";
        }

        if (type.Name.StartsWith("<", StringComparison.Ordinal))
        {
            return null;
        }

        return SymbolDependencyExtractor.GetTypeId(type);
    }
}

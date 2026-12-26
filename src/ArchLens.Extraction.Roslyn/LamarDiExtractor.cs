using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TypeKind = Microsoft.CodeAnalysis.TypeKind;

namespace ArchLens.Extraction.Roslyn;

internal static class LamarDiExtractor
{
    private const string NamespacePrefix = "Lamar";

    private static readonly HashSet<string> RootMethods = new(StringComparer.Ordinal)
    {
        "For", "ForSingletonOf", "ForScopedOf", "ForTransientOf"
    };

    public static List<DiRegistration> Extract(
        Compilation compilation,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var results = new List<DiRegistration>();
        if (!IsLamarAvailable(compilation))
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
                var methodName = DiSyntaxHelpers.GetInvokedMethodName(invocation);
                if (methodName is null ||
                    !RootMethods.Contains(methodName) ||
                    !IsLamarInvocation(invocation, semanticModel))
                {
                    continue;
                }

                ProcessRoot(invocation, methodName, projectName, rootDir, semanticModel, seen, results);
            }
        }

        return results;
    }

    private static bool IsLamarAvailable(Compilation compilation)
    {
        foreach (var identity in compilation.ReferencedAssemblyNames)
        {
            if (identity.Name.Equals(NamespacePrefix, StringComparison.Ordinal) ||
                identity.Name.StartsWith(NamespacePrefix + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return compilation.GetTypeByMetadataName("Lamar.ServiceRegistry") is not null ||
               compilation.GetTypeByMetadataName("Lamar") is not null;
    }

    private static bool IsLamarInvocation(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var method = GetMethodSymbol(invocation, semanticModel);
        if (method is not null)
        {
            if (NamespaceMatchesPrefix(method.ContainingNamespace, NamespacePrefix) ||
                DerivesFromServiceRegistry(method.ContainingType))
            {
                return true;
            }
        }

        if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
        {
            var receiverType = semanticModel.GetTypeInfo(memberAccess.Expression).Type;
            return receiverType is not null &&
                   (NamespaceMatchesPrefix(receiverType.ContainingNamespace, NamespacePrefix) ||
                    DerivesFromServiceRegistry(receiverType));
        }

        return false;
    }

    private static bool DerivesFromServiceRegistry(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.Name.Equals("ServiceRegistry", StringComparison.Ordinal) &&
                NamespaceMatchesPrefix(current.ContainingNamespace, NamespacePrefix))
            {
                return true;
            }
        }

        return false;
    }

    private static void ProcessRoot(
        InvocationExpressionSyntax root,
        string methodName,
        string projectName,
        string rootDir,
        SemanticModel semanticModel,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var resolved = ResolveRoot(root, methodName, semanticModel);
        if (resolved is null)
        {
            return;
        }

        var (rootService, defaultLifetime) = resolved.Value;
        var chain = GetOutwardChain(root);
        var useEntries = CollectUseEntries(chain, rootService, semanticModel);
        var registeredBy = GetEnclosingTypeId(root, semanticModel, projectName);

        if (useEntries.Count == 0)
        {
            if (!IsConcreteImplementationType(rootService))
            {
                return;
            }

            var selfLifetime = ResolveLifetime(chain, defaultLifetime);
            var selfKey = FindNamedKey(chain, semanticModel);
            var selfLocation = GetInvocationLocation(root, rootDir);
            EmitRegistration(
                rootService, rootService, selfLifetime, selfKey, false,
                registeredBy, selfLocation, projectName, seen, results);
            return;
        }

        foreach (var entry in useEntries)
        {
            if (!entry.IsFactory && !IsConcreteImplementationType(entry.Impl))
            {
                continue;
            }

            var lifetime = ResolveLifetime(entry.Segment, defaultLifetime);
            var serviceKey = FindNamedKey(entry.Segment, semanticModel);
            var location = GetInvocationLocation(entry.Invocation, rootDir);
            EmitRegistration(
                rootService, entry.Impl, lifetime, serviceKey, entry.IsFactory,
                registeredBy, location, projectName, seen, results);
        }
    }

    private static (INamedTypeSymbol Service, ServiceLifetimeKind Lifetime)? ResolveRoot(
        InvocationExpressionSyntax root,
        string methodName,
        SemanticModel semanticModel)
    {
        var lifetime = methodName switch
        {
            "For" => ServiceLifetimeKind.Transient,
            "ForSingletonOf" => ServiceLifetimeKind.Singleton,
            "ForScopedOf" => ServiceLifetimeKind.Scoped,
            "ForTransientOf" => ServiceLifetimeKind.Transient,
            _ => ServiceLifetimeKind.Transient
        };

        var service = GetFirstGenericOrTypeOf(root, semanticModel);
        return service is null ? null : (service, lifetime);
    }

    private static List<(InvocationExpressionSyntax Invocation, INamedTypeSymbol Impl, bool IsFactory, List<InvocationExpressionSyntax> Segment)> CollectUseEntries(
        List<InvocationExpressionSyntax> chain,
        INamedTypeSymbol rootService,
        SemanticModel semanticModel)
    {
        var entries = new List<(InvocationExpressionSyntax, INamedTypeSymbol, bool, List<InvocationExpressionSyntax>)>();
        for (var i = 1; i < chain.Count; i++)
        {
            var invocation = chain[i];
            if (DiSyntaxHelpers.GetInvokedMethodName(invocation) is not ("Use" or "Add"))
            {
                continue;
            }

            var segment = new List<InvocationExpressionSyntax> { invocation };
            for (var j = i + 1; j < chain.Count; j++)
            {
                if (DiSyntaxHelpers.GetInvokedMethodName(chain[j]) is "Use" or "Add")
                {
                    break;
                }

                segment.Add(chain[j]);
            }

            var isFactory = IsFactoryArgument(invocation, semanticModel);
            var concrete = GetFirstGenericOrTypeOf(invocation, semanticModel);
            if (concrete is not null)
            {
                entries.Add((invocation, concrete, isFactory, segment));
                continue;
            }

            if (isFactory)
            {
                entries.Add((invocation, rootService, true, segment));
                continue;
            }

            var argumentType = GetFirstArgumentType(invocation, semanticModel);
            if (argumentType is not null)
            {
                entries.Add((invocation, argumentType, true, segment));
            }
        }

        return entries;
    }

    private static bool IsFactoryArgument(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            var expression = argument.Expression;
            if (expression is TypeOfExpressionSyntax)
            {
                continue;
            }

            if (expression is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)
            {
                return true;
            }

            if (semanticModel.GetSymbolInfo(expression).Symbol is IMethodSymbol)
            {
                return true;
            }

            if (semanticModel.GetTypeInfo(expression).Type?.TypeKind == TypeKind.Delegate)
            {
                return true;
            }
        }

        return false;
    }

    private static ServiceLifetimeKind ResolveLifetime(
        List<InvocationExpressionSyntax> chain,
        ServiceLifetimeKind defaultLifetime)
    {
        var lifetime = defaultLifetime;
        foreach (var invocation in chain.Skip(1))
        {
            switch (DiSyntaxHelpers.GetInvokedMethodName(invocation))
            {
                case "Singleton":
                    lifetime = ServiceLifetimeKind.Singleton;
                    break;
                case "Scoped":
                    lifetime = ServiceLifetimeKind.Scoped;
                    break;
                case "Transient":
                    lifetime = ServiceLifetimeKind.Transient;
                    break;
            }
        }

        return lifetime;
    }

    private static string? FindNamedKey(List<InvocationExpressionSyntax> chain, SemanticModel semanticModel)
    {
        string? key = null;
        foreach (var invocation in chain.Skip(1))
        {
            if (DiSyntaxHelpers.GetInvokedMethodName(invocation) == "Named")
            {
                key = ExtractServiceKey(invocation, semanticModel);
            }
        }

        return key;
    }

    private static string? ExtractServiceKey(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var keyExpression = invocation.ArgumentList.Arguments
            .Select(argument => argument.Expression)
            .FirstOrDefault(expression => expression is not TypeOfExpressionSyntax);
        if (keyExpression is null)
        {
            return null;
        }

        var constant = semanticModel.GetConstantValue(keyExpression);
        if (constant.HasValue)
        {
            return DiSyntaxHelpers.FormatServiceKeyConstant(
                constant.Value, semanticModel.GetTypeInfo(keyExpression).Type);
        }

        var text = keyExpression.ToString().Trim();
        return text.Length == 0 ? null : text;
    }

    private static INamedTypeSymbol? GetFirstGeneric(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var method = GetMethodSymbol(invocation, semanticModel);
        return DiSyntaxHelpers.GetGenericTypeArguments(invocation, method, semanticModel).FirstOrDefault();
    }

    private static INamedTypeSymbol? GetFirstGenericOrTypeOf(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var generic = GetFirstGeneric(invocation, semanticModel);
        if (generic is not null)
        {
            return generic;
        }

        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.Expression is TypeOfExpressionSyntax typeOf &&
                semanticModel.GetTypeInfo(typeOf.Type).Type is INamedTypeSymbol type)
            {
                return type;
            }
        }

        return null;
    }

    private static INamedTypeSymbol? GetFirstArgumentType(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        foreach (var argument in invocation.ArgumentList.Arguments)
        {
            if (argument.Expression is TypeOfExpressionSyntax)
            {
                continue;
            }

            if (semanticModel.GetTypeInfo(argument.Expression).Type is INamedTypeSymbol type &&
                type.TypeKind != TypeKind.Error)
            {
                return type;
            }
        }

        return null;
    }

    private static bool IsConcreteImplementationType(INamedTypeSymbol type)
    {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || type.IsImplicitlyDeclared)
        {
            return false;
        }

        return !type.Name.StartsWith("<", StringComparison.Ordinal);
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
        string? serviceKey,
        bool isFactory,
        string? registeredBy,
        SourceLocation? location,
        string projectName,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var serviceTypeId = SymbolDependencyExtractor.GetTypeId(serviceType);
        var implementationTypeId = SymbolDependencyExtractor.GetTypeId(implementationType);
        var key = $"{serviceTypeId}|{implementationTypeId}|{(int)lifetime}|{serviceKey}";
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
            ServiceKey: serviceKey,
            IsFactoryOrInstance: isFactory,
            ContainerScope: null));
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

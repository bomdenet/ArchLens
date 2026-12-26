using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using TypeKind = Microsoft.CodeAnalysis.TypeKind;

namespace ArchLens.Extraction.Roslyn;

internal static class AutofacDiExtractor
{
    private const string NamespacePrefix = "Autofac";

    private static readonly HashSet<string> RootMethods = new(StringComparer.Ordinal)
    {
        "RegisterType", "RegisterGeneric", "Register", "RegisterInstance"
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
        if (!IsAutofacAvailable(compilation))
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
                    !IsAutofacInvocation(invocation, semanticModel))
                {
                    continue;
                }

                ProcessRoot(invocation, methodName, projectName, rootDir, semanticModel, seen, results);
            }
        }

        return results;
    }

    private static bool IsAutofacAvailable(Compilation compilation)
    {
        foreach (var identity in compilation.ReferencedAssemblyNames)
        {
            if (identity.Name.Equals(NamespacePrefix, StringComparison.Ordinal) ||
                identity.Name.StartsWith(NamespacePrefix + ".", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return compilation.GetTypeByMetadataName("Autofac.ContainerBuilder") is not null ||
               compilation.GetTypeByMetadataName("Autofac") is not null;
    }

    private static bool IsAutofacInvocation(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var method = GetMethodSymbol(invocation, semanticModel);
        if (method is not null)
        {
            if (NamespaceMatchesPrefix(method.ContainingNamespace, NamespacePrefix) ||
                DerivesFromContainerBuilder(method.ContainingType))
            {
                return true;
            }
        }

        if (invocation.Expression is MemberAccessExpressionSyntax memberAccess)
        {
            var receiverType = semanticModel.GetTypeInfo(memberAccess.Expression).Type;
            return receiverType is not null &&
                   (NamespaceMatchesPrefix(receiverType.ContainingNamespace, NamespacePrefix) ||
                    DerivesFromContainerBuilder(receiverType));
        }

        return false;
    }

    private static bool DerivesFromContainerBuilder(ITypeSymbol? type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.Name.Equals("ContainerBuilder", StringComparison.Ordinal) &&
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

        var (implementationType, defaultService, isFactory) = resolved.Value;
        if (!isFactory && !IsConcreteImplementationType(implementationType))
        {
            return;
        }

        var chain = GetOutwardChain(root);
        var services = CollectServices(chain, implementationType, semanticModel);
        var lifetime = ResolveLifetime(chain, methodName);
        var isTryAdd = HasPreserveExistingDefaults(chain);
        if (services.Count == 0)
        {
            services.Add((defaultService, null));
        }

        var location = GetInvocationLocation(root, rootDir);
        var registeredBy = GetEnclosingTypeId(root, semanticModel, projectName);

        foreach (var (serviceType, serviceKey) in services)
        {
            EmitRegistration(
                serviceType, implementationType, lifetime, serviceKey, isFactory,
                registeredBy, location, projectName, isTryAdd, seen, results);
        }
    }

    private static (INamedTypeSymbol Impl, INamedTypeSymbol DefaultService, bool IsFactory)? ResolveRoot(
        InvocationExpressionSyntax root,
        string methodName,
        SemanticModel semanticModel)
    {
        if (methodName is "RegisterType" or "RegisterGeneric")
        {
            var impl = GetFirstGenericOrTypeOf(root, semanticModel);
            return impl is null ? null : (impl, impl, false);
        }

        if (methodName == "Register")
        {
            var registered = GetFirstGeneric(root, semanticModel) ?? InferRegisterReturnType(root, semanticModel);
            return registered is null ? null : (registered, registered, true);
        }

        if (methodName == "RegisterInstance")
        {
            var generic = GetFirstGeneric(root, semanticModel);
            var argumentType = GetFirstArgumentType(root, semanticModel);
            var impl = argumentType ?? generic;
            if (impl is null)
            {
                return null;
            }

            return (impl, generic ?? impl, true);
        }

        return null;
    }

    private static INamedTypeSymbol? InferRegisterReturnType(
        InvocationExpressionSyntax root,
        SemanticModel semanticModel)
    {
        foreach (var argument in root.ArgumentList.Arguments)
        {
            var expression = argument.Expression;
            if (expression is LambdaExpressionSyntax lambda)
            {
                var returnType = InferLambdaReturnType(lambda, semanticModel);
                if (returnType is not null)
                {
                    return returnType;
                }
                continue;
            }

            if (expression is TypeOfExpressionSyntax)
            {
                continue;
            }

            var type = semanticModel.GetTypeInfo(expression).Type as INamedTypeSymbol;
            if (type is not null && type.TypeKind != TypeKind.Error && type.Name != "IComponentContext")
            {
                return type;
            }
        }

        return null;
    }

    private static INamedTypeSymbol? InferLambdaReturnType(
        LambdaExpressionSyntax lambda,
        SemanticModel semanticModel)
    {
        var converted = semanticModel.GetTypeInfo(lambda).ConvertedType as INamedTypeSymbol;
        if (converted?.DelegateInvokeMethod?.ReturnType is INamedTypeSymbol returnType &&
            returnType.TypeKind != TypeKind.Error)
        {
            return returnType;
        }

        if (lambda.ExpressionBody is not null)
        {
            return semanticModel.GetTypeInfo(lambda.ExpressionBody).Type as INamedTypeSymbol;
        }

        if (lambda.Body is not BlockSyntax block)
        {
            return null;
        }

        var returnTypes = new List<INamedTypeSymbol>();
        foreach (var returnStatement in block.DescendantNodes(node =>
                     node is not AnonymousFunctionExpressionSyntax &&
                     node is not LocalFunctionStatementSyntax).OfType<ReturnStatementSyntax>())
        {
            if (returnStatement.Expression is null ||
                semanticModel.GetTypeInfo(returnStatement.Expression).Type is not INamedTypeSymbol type ||
                type.TypeKind == TypeKind.Error)
            {
                continue;
            }

            if (!returnTypes.Any(existing => SymbolEqualityComparer.Default.Equals(existing, type)))
            {
                returnTypes.Add(type);
            }
        }

        return returnTypes.Count == 1 ? returnTypes[0] : null;
    }

    private static List<(INamedTypeSymbol Service, string? Key)> CollectServices(
        List<InvocationExpressionSyntax> chain,
        INamedTypeSymbol implementationType,
        SemanticModel semanticModel)
    {
        var services = new List<(INamedTypeSymbol Service, string? Key)>();
        foreach (var invocation in chain.Skip(1))
        {
            var methodName = DiSyntaxHelpers.GetInvokedMethodName(invocation);
            if (methodName == "As")
            {
                foreach (var target in CollectTypeArguments(invocation, semanticModel))
                {
                    services.Add((target, null));
                }
            }
            else if (methodName == "AsImplementedInterfaces")
            {
                AddImplementedInterfaces(services, implementationType);
            }
            else if (methodName == "AsSelf")
            {
                services.Add((implementationType, null));
            }
            else if (methodName is "Keyed" or "Named")
            {
                var key = ExtractServiceKey(invocation, semanticModel);
                var service = CollectTypeArguments(invocation, semanticModel).FirstOrDefault() ?? implementationType;
                services.Add((service, key));
            }
        }

        return services;
    }

    private static void AddImplementedInterfaces(
        List<(INamedTypeSymbol Service, string? Key)> services,
        INamedTypeSymbol implementationType)
    {
        foreach (var iface in implementationType.AllInterfaces)
        {
            if (!IsSkippedInterface(iface))
            {
                services.Add((iface, null));
            }
        }
    }

    private static ServiceLifetimeKind ResolveLifetime(List<InvocationExpressionSyntax> chain, string rootMethodName)
    {
        var lifetime = rootMethodName == "RegisterInstance"
            ? ServiceLifetimeKind.Singleton
            : ServiceLifetimeKind.Transient;
        foreach (var invocation in chain.Skip(1))
        {
            switch (DiSyntaxHelpers.GetInvokedMethodName(invocation))
            {
                case "SingleInstance":
                    lifetime = ServiceLifetimeKind.Singleton;
                    break;
                case "InstancePerLifetimeScope":
                case "InstancePerMatchingLifetimeScope":
                case "InstancePerRequest":
                    lifetime = ServiceLifetimeKind.Scoped;
                    break;
                case "InstancePerDependency":
                    lifetime = ServiceLifetimeKind.Transient;
                    break;
            }
        }

        return lifetime;
    }

    private static bool HasPreserveExistingDefaults(List<InvocationExpressionSyntax> chain)
    {
        return chain.Skip(1).Any(invocation =>
            DiSyntaxHelpers.GetInvokedMethodName(invocation) == "PreserveExistingDefaults");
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
        return GetFirstGeneric(invocation, semanticModel) ??
               GetFirstTypeOfArgument(invocation, semanticModel);
    }

    private static INamedTypeSymbol? GetFirstTypeOfArgument(
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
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

    private static bool IsSkippedInterface(INamedTypeSymbol iface)
    {
        var definition = iface.OriginalDefinition;
        var ns = definition.ContainingNamespace is { IsGlobalNamespace: false } containingNs
            ? containingNs.ToDisplayString()
            : string.Empty;
        var fullName = ns.Length == 0 ? definition.Name : $"{ns}.{definition.Name}";
        return SkippedInterfaces.Contains(fullName);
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
        bool isTryAdd,
        HashSet<string> seen,
        List<DiRegistration> results)
    {
        var serviceTypeId = SymbolDependencyExtractor.GetTypeId(serviceType);
        var implementationTypeId = SymbolDependencyExtractor.GetTypeId(implementationType);
        var key = $"{serviceTypeId}|{implementationTypeId}|{(int)lifetime}|{serviceKey}|{isTryAdd}";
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

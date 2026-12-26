using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal static class JabDiExtractor
{
    private const string NamespacePrefix = "Jab";
    private const string MarkerTypeMetadataName = "Jab.ServiceProviderAttribute";

    public static List<DiRegistration> Extract(
        Compilation compilation,
        string projectName,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var state = new ExtractionState(projectName, rootDir, includeGenerated);
        if (!IsJabAvailable(compilation))
        {
            return state.Registrations;
        }

        foreach (var tree in compilation.SyntaxTrees)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
            {
                continue;
            }

            var semanticModel = getSemanticModel(tree);
            CollectContainerTypes(tree, semanticModel, state);
        }

        return state.Registrations;
    }

    private sealed class ExtractionState(string projectName, string rootDir, bool includeGenerated)
    {
        public List<DiRegistration> Registrations { get; } = [];
        public HashSet<ISymbol> ProcessedTypes { get; } = new(SymbolEqualityComparer.Default);
        public HashSet<(string Service, string Impl, ServiceLifetimeKind Lifetime, string? Key, string? Scope, string? RegisteredBy)> Seen { get; } = [];
        public string ProjectName { get; } = projectName;
        public string RootDir { get; } = rootDir;
        public bool IncludeGenerated { get; } = includeGenerated;
    }

    private static bool IsJabAvailable(Compilation compilation)
    {
        foreach (var identity in compilation.ReferencedAssemblyNames)
        {
            if (identity.Name.Equals(NamespacePrefix, StringComparison.OrdinalIgnoreCase) ||
                identity.Name.StartsWith(NamespacePrefix + ".", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return compilation.GetTypeByMetadataName(MarkerTypeMetadataName) is not null;
    }

    private static void CollectContainerTypes(
        SyntaxTree tree,
        SemanticModel semanticModel,
        ExtractionState state)
    {
        foreach (var declaration in tree.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
        {
            if (semanticModel.GetDeclaredSymbol(declaration) is not INamedTypeSymbol type)
            {
                continue;
            }

            if (type.TypeKind is not (Microsoft.CodeAnalysis.TypeKind.Class or Microsoft.CodeAnalysis.TypeKind.Struct))
            {
                continue;
            }

            if (!state.ProcessedTypes.Add(type))
            {
                continue;
            }

            ProcessContainerType(type, state);
        }
    }

    private static void ProcessContainerType(INamedTypeSymbol containerType, ExtractionState state)
    {
        var attributes = containerType.GetAttributes()
            .Where(attribute => ShouldAnalyzeAttribute(attribute, state.IncludeGenerated))
            .ToList();
        if (!attributes.Any(IsJabContainerAttribute))
        {
            return;
        }

        var containerTypeId = SymbolDependencyExtractor.GetTypeId(containerType);
        var containerScope = "jab:" + containerTypeId;
        foreach (var attribute in attributes)
        {
            if (!TryGetJabAttributeName(attribute, out var attributeName) ||
                !TryGetLifetime(attributeName, out var lifetime))
            {
                continue;
            }

            var registration = TryCreateRegistration(
                attribute, lifetime, containerScope, containerTypeId, state);
            if (registration is not null)
            {
                state.Registrations.Add(registration);
            }
        }
    }

    private static bool ShouldAnalyzeAttribute(AttributeData attribute, bool includeGenerated)
    {
        if (includeGenerated)
        {
            return true;
        }

        var syntaxReference = attribute.ApplicationSyntaxReference;
        return syntaxReference is null || !GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxReference.SyntaxTree);
    }

    private static bool IsJabContainerAttribute(AttributeData attribute)
    {
        if (!TryGetJabAttributeName(attribute, out var name))
        {
            return false;
        }

        return AttributeNameMatches(name, "ServiceProvider") ||
               AttributeNameMatches(name, "ServiceProviderModule") ||
               TryGetLifetime(name, out _);
    }

    private static bool TryGetJabAttributeName(AttributeData attribute, out string name)
    {
        name = string.Empty;
        var attributeClass = attribute.AttributeClass;
        if (attributeClass is null ||
            !NamespaceMatchesPrefix(attributeClass.ContainingNamespace, NamespacePrefix))
        {
            return false;
        }

        name = attributeClass.Name;
        return true;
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

    private static bool AttributeNameMatches(string actualName, string shortName) =>
        actualName.Equals(shortName, StringComparison.Ordinal) ||
        actualName.Equals(shortName + "Attribute", StringComparison.Ordinal);

    private static bool TryGetLifetime(string attributeName, out ServiceLifetimeKind lifetime)
    {
        if (AttributeNameMatches(attributeName, "Singleton"))
        {
            lifetime = ServiceLifetimeKind.Singleton;
            return true;
        }

        if (AttributeNameMatches(attributeName, "Scoped"))
        {
            lifetime = ServiceLifetimeKind.Scoped;
            return true;
        }

        if (AttributeNameMatches(attributeName, "Transient"))
        {
            lifetime = ServiceLifetimeKind.Transient;
            return true;
        }

        lifetime = default;
        return false;
    }

    private static DiRegistration? TryCreateRegistration(
        AttributeData attribute,
        ServiceLifetimeKind lifetime,
        string containerScope,
        string registeredById,
        ExtractionState state)
    {
        if (!TryResolveServiceTypes(attribute, out var serviceType, out var implementationType))
        {
            return null;
        }

        if (serviceType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error ||
            implementationType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error)
        {
            return null;
        }

        var serviceId = SymbolDependencyExtractor.GetTypeId(serviceType);
        var implementationId = SymbolDependencyExtractor.GetTypeId(implementationType);
        if (string.IsNullOrWhiteSpace(serviceId) || string.IsNullOrWhiteSpace(implementationId))
        {
            return null;
        }

        var serviceKey = TryGetServiceKey(attribute);
        var key = (serviceId, implementationId, lifetime, serviceKey, containerScope, registeredById);
        if (!state.Seen.Add(key))
        {
            return null;
        }

        return new DiRegistration(
            ServiceTypeId: serviceId,
            ImplementationTypeId: implementationId,
            Lifetime: lifetime,
            RegisteredByTypeId: registeredById,
            Location: GetAttributeLocation(attribute, state.RootDir),
            ProjectName: state.ProjectName,
            ServiceKey: serviceKey,
            IsFactoryOrInstance: HasFactoryOrInstance(attribute),
            ContainerScope: containerScope);
    }

    private static bool TryResolveServiceTypes(
        AttributeData attribute,
        out INamedTypeSymbol serviceType,
        out INamedTypeSymbol implementationType)
    {
        serviceType = null!;
        implementationType = null!;
        var attributeClass = attribute.AttributeClass;
        if (attributeClass is { TypeArguments.Length: > 0 })
        {
            return TryResolveGenericTypes(attributeClass, out serviceType, out implementationType);
        }

        var types = new List<INamedTypeSymbol>();
        foreach (var argument in attribute.ConstructorArguments)
        {
            CollectTypeConstants(argument, types);
            if (types.Count >= 2)
            {
                break;
            }
        }

        if (types.Count == 0)
        {
            return false;
        }

        serviceType = types[0];
        implementationType = types.Count >= 2 ? types[1] : types[0];
        return true;
    }

    private static bool TryResolveGenericTypes(
        INamedTypeSymbol attributeClass,
        out INamedTypeSymbol serviceType,
        out INamedTypeSymbol implementationType)
    {
        serviceType = null!;
        implementationType = null!;
        var typeArguments = attributeClass.TypeArguments;
        if (typeArguments.Length >= 2 &&
            typeArguments[0] is INamedTypeSymbol service &&
            typeArguments[1] is INamedTypeSymbol implementation)
        {
            serviceType = service;
            implementationType = implementation;
            return true;
        }

        if (typeArguments.Length == 1 && typeArguments[0] is INamedTypeSymbol single)
        {
            serviceType = single;
            implementationType = single;
            return true;
        }

        return false;
    }

    private static void CollectTypeConstants(TypedConstant constant, List<INamedTypeSymbol> types)
    {
        if (types.Count >= 2)
        {
            return;
        }

        if (constant.Kind == TypedConstantKind.Type)
        {
            if (constant.Value is INamedTypeSymbol named)
            {
                types.Add(named);
            }
            return;
        }

        if (constant.Kind == TypedConstantKind.Array)
        {
            foreach (var value in constant.Values)
            {
                CollectTypeConstants(value, types);
                if (types.Count >= 2)
                {
                    return;
                }
            }
        }
    }

    private static string? TryGetServiceKey(AttributeData attribute)
    {
        foreach (var namedArgument in attribute.NamedArguments)
        {
            if (!IsServiceKeyArgumentName(namedArgument.Key))
            {
                continue;
            }

            var value = namedArgument.Value;
            if (value.IsNull || value.Value is null)
            {
                continue;
            }

            var formatted = DiSyntaxHelpers.FormatServiceKeyConstant(value.Value, value.Type);
            if (formatted is not null)
            {
                return formatted;
            }
        }

        return null;
    }

    private static bool IsServiceKeyArgumentName(string name) =>
        name.Equals("Name", StringComparison.Ordinal) ||
        name.Equals("ServiceKey", StringComparison.Ordinal) ||
        name.Equals("Key", StringComparison.Ordinal);

    private static bool HasFactoryOrInstance(AttributeData attribute)
    {
        foreach (var namedArgument in attribute.NamedArguments)
        {
            if (!IsFactoryOrInstanceArgumentName(namedArgument.Key))
            {
                continue;
            }

            if (IsNonEmptyConstant(namedArgument.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFactoryOrInstanceArgumentName(string name) =>
        name.Equals("Factory", StringComparison.Ordinal) ||
        name.Equals("Instance", StringComparison.Ordinal);

    private static bool IsNonEmptyConstant(TypedConstant value)
    {
        if (value.Kind == TypedConstantKind.Array)
        {
            return !value.IsNull && value.Values.Length > 0;
        }

        if (value.IsNull || value.Value is null)
        {
            return false;
        }

        return value.Value is not string text || text.Length > 0;
    }

    private static SourceLocation? GetAttributeLocation(AttributeData attribute, string rootDir)
    {
        var syntaxReference = attribute.ApplicationSyntaxReference;
        if (syntaxReference is null)
        {
            return null;
        }

        return SymbolDependencyExtractor.ToSourceLocation(
            syntaxReference.GetSyntax().GetLocation(), rootDir);
    }
}

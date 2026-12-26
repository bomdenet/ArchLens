using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal sealed record SourceGeneratorContractResult(
    HashSet<string> ReferencedTypes,
    HashSet<string> CalledMethods,
    List<(string FromTypeId, string ToTypeId, DependencyKind Kind)> SemanticEdges);

internal static class SourceGeneratorContractAnalyzer
{
    private static readonly HashSet<string> RefitAttributeBaseNames = new(StringComparer.Ordinal)
    {
        "Get",
        "Post",
        "Put",
        "Delete",
        "Patch",
        "Head",
        "Options",
        "Multipart",
        "Headers"
    };

    private static readonly HashSet<string> MediatorContractNames = new(StringComparer.Ordinal)
    {
        "ICommand",
        "IQuery",
        "INotification",
        "IStreamCommand",
        "IStreamQuery",
        "ICommandHandler",
        "IQueryHandler",
        "INotificationHandler",
        "IStreamCommandHandler",
        "IStreamQueryHandler"
    };

    public static SourceGeneratorContractResult AnalyzeCompilation(
        Compilation compilation,
        IEnumerable<INamedTypeSymbol> userTypes,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var collector = new ContractCollector(knownTypeIds, knownMethodIds, projectNameByAssemblyName);
        foreach (var type in userTypes)
        {
            collector.AnalyzeType(type);
        }

        if (IsPureDiReferenced(compilation))
        {
            collector.AnalyzePureDi(compilation, getSemanticModel);
        }

        return collector.BuildResult();
    }

    private static bool IsPureDiReferenced(Compilation compilation)
    {
        foreach (var identity in compilation.ReferencedAssemblyNames)
        {
            if (identity.Name.Equals("Pure.DI", StringComparison.OrdinalIgnoreCase) ||
                identity.Name.StartsWith("Pure.DI.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    private static bool IsAttribute(AttributeData attribute, string namespacePrefix, string shortName)
    {
        var attributeClass = attribute.AttributeClass;
        return attributeClass is not null &&
               NamespaceMatchesPrefix(attributeClass.ContainingNamespace, namespacePrefix) &&
               AttributeNameMatches(attributeClass.Name, shortName);
    }

    private static bool HasAttribute(ISymbol symbol, string namespacePrefix, string shortName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (IsAttribute(attribute, namespacePrefix, shortName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsJsonSerializerContext(INamedTypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            if (baseType.Name.Equals("JsonSerializerContext", StringComparison.Ordinal) &&
                NamespaceMatchesPrefix(baseType.ContainingNamespace, "System.Text.Json"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsMapperlyMappingMethod(IMethodSymbol method)
    {
        if (method.MethodKind != MethodKind.Ordinary || method.IsImplicitlyDeclared)
        {
            return false;
        }

        if (method.IsPartialDefinition ||
            method.PartialDefinitionPart is not null ||
            method.PartialImplementationPart is not null)
        {
            return true;
        }

        return method.DeclaredAccessibility == Accessibility.Public;
    }

    private static bool HasRefitAttribute(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            var attributeClass = attribute.AttributeClass;
            if (attributeClass is null ||
                !NamespaceMatchesPrefix(attributeClass.ContainingNamespace, "Refit"))
            {
                continue;
            }

            foreach (var baseName in RefitAttributeBaseNames)
            {
                if (AttributeNameMatches(attributeClass.Name, baseName))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsMediatorContract(INamedTypeSymbol type) =>
        type.ContainingNamespace is { IsGlobalNamespace: false } ns &&
        ns.ToDisplayString().Equals("Mediator", StringComparison.Ordinal) &&
        MediatorContractNames.Contains(type.Name);

    private static bool IsHandleMethod(IMethodSymbol method)
    {
        if (method.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation))
        {
            return false;
        }

        return method.Name.Equals("Handle", StringComparison.Ordinal) ||
               method.Name.EndsWith(".Handle", StringComparison.Ordinal) ||
               method.ExplicitInterfaceImplementations.Any(i => i.Name.Equals("Handle", StringComparison.Ordinal));
    }

    private static string? GetInvokedMethodName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
        SimpleNameSyntax simpleName => simpleName.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        _ => null
    };

    private static bool IsPureDiSetupCall(InvocationExpressionSyntax invocation, SemanticModel semanticModel)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        var method = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        var containingType = method?.ContainingType;
        if (containingType is null)
        {
            return false;
        }

        var ns = containingType.ContainingNamespace;
        var fullName = ns is null || ns.IsGlobalNamespace
            ? containingType.Name
            : $"{ns.ToDisplayString()}.{containingType.Name}";
        if (fullName.Equals("Pure.DI.DI", StringComparison.Ordinal))
        {
            return true;
        }

        return NamespaceMatchesPrefix(ns, "Pure.DI");
    }

    private static List<InvocationExpressionSyntax> GetFluentChain(InvocationExpressionSyntax start)
    {
        var chain = new List<InvocationExpressionSyntax> { start };
        var current = (SyntaxNode)start;
        while (TryGetOuterInvocation(current, out var outer))
        {
            chain.Add(outer);
            current = outer;
        }

        return chain;
    }

    private static bool TryGetOuterInvocation(SyntaxNode current, out InvocationExpressionSyntax outer)
    {
        outer = null!;
        if (current.Parent is MemberAccessExpressionSyntax access &&
            access.Parent is InvocationExpressionSyntax invocation &&
            ReferenceEquals(access.Expression, current) &&
            ReferenceEquals(invocation.Expression, access))
        {
            outer = invocation;
            return true;
        }

        return false;
    }

    private static GenericNameSyntax? GetGenericName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax { Name: GenericNameSyntax genericName } => genericName,
        MemberBindingExpressionSyntax { Name: GenericNameSyntax genericName } => genericName,
        GenericNameSyntax genericName => genericName,
        _ => null
    };

    private sealed class ContractCollector
    {
        private const int MaxVisitedTypes = 256;

        private readonly HashSet<string> _knownTypeIds;
        private readonly HashSet<string> _knownMethodIds;
        private readonly IReadOnlyDictionary<string, string>? _projectNameByAssemblyName;
        private readonly HashSet<(string From, string To, DependencyKind Kind)> _seenEdges = new();
        private readonly HashSet<string> _referencedTypes = new(StringComparer.Ordinal);
        private readonly HashSet<string> _calledMethods = new(StringComparer.Ordinal);
        private readonly List<(string FromTypeId, string ToTypeId, DependencyKind Kind)> _semanticEdges = [];

        public ContractCollector(
            HashSet<string> knownTypeIds,
            HashSet<string> knownMethodIds,
            IReadOnlyDictionary<string, string>? projectNameByAssemblyName)
        {
            _knownTypeIds = knownTypeIds;
            _knownMethodIds = knownMethodIds;
            _projectNameByAssemblyName = projectNameByAssemblyName;
        }

        public SourceGeneratorContractResult BuildResult() =>
            new(_referencedTypes, _calledMethods, _semanticEdges);

        public void AnalyzeType(INamedTypeSymbol type)
        {
            if (type is null)
            {
                return;
            }

            AnalyzeSystemTextJson(type);
            AnalyzeMapperly(type);
            AnalyzeRefit(type);
            AnalyzeMediator(type);
        }

        public void AnalyzePureDi(Compilation compilation, Func<SyntaxTree, SemanticModel> getSemanticModel)
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (GeneratedCodeClassifier.IsNuGetContentFilePath(tree.FilePath) ||
                    GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
                {
                    continue;
                }

                AnalyzePureDiTree(tree, getSemanticModel);
            }
        }

        private void AnalyzeSystemTextJson(INamedTypeSymbol type)
        {
            if (!IsJsonSerializerContext(type))
            {
                return;
            }

            var sourceId = ResolveSourceTypeId(type);
            foreach (var attribute in type.GetAttributes())
            {
                if (!IsAttribute(attribute, "System.Text.Json", "JsonSerializable"))
                {
                    continue;
                }

                foreach (var argument in attribute.ConstructorArguments)
                {
                    RecordTypedConstant(argument, sourceId, includeEdge: true);
                }
            }
        }

        private void RecordTypedConstant(TypedConstant constant, string sourceId, bool includeEdge)
        {
            if (constant.Kind == TypedConstantKind.Type && constant.Value is ITypeSymbol type)
            {
                RecordType(type, sourceId, includeEdge);
                return;
            }

            if (constant.Kind == TypedConstantKind.Array)
            {
                foreach (var value in constant.Values)
                {
                    RecordTypedConstant(value, sourceId, includeEdge);
                }
            }
        }

        private void AnalyzeMapperly(INamedTypeSymbol type)
        {
            if (type.TypeKind != Microsoft.CodeAnalysis.TypeKind.Class ||
                !HasAttribute(type, "Riok.Mapperly", "Mapper"))
            {
                return;
            }

            MarkKnownReferenced(type);
            var sourceId = ResolveSourceTypeId(type);
            foreach (var member in type.GetMembers())
            {
                if (member is not IMethodSymbol method || !IsMapperlyMappingMethod(method))
                {
                    continue;
                }

                RecordMethodSignatureTypes(sourceId, method, includeEdge: true);
            }
        }

        private void AnalyzeRefit(INamedTypeSymbol type)
        {
            if (type.TypeKind != Microsoft.CodeAnalysis.TypeKind.Interface)
            {
                return;
            }

            var methods = type.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(m => m.MethodKind == MethodKind.Ordinary)
                .ToList();
            if (!HasRefitAttribute(type) && !methods.Any(HasRefitAttribute))
            {
                return;
            }

            MarkKnownReferenced(type);
            var sourceId = ResolveSourceTypeId(type);
            foreach (var method in methods)
            {
                RecordMethodSignatureTypes(sourceId, method, includeEdge: true);
            }
        }

        private void RecordMethodSignatureTypes(string sourceId, IMethodSymbol method, bool includeEdge)
        {
            foreach (var parameter in method.Parameters)
            {
                RecordType(parameter.Type, sourceId, includeEdge);
            }

            if (!method.ReturnsVoid)
            {
                RecordType(method.ReturnType, sourceId, includeEdge);
            }
        }

        private void AnalyzeMediator(INamedTypeSymbol type)
        {
            var contracts = GetMediatorContracts(type);
            if (contracts.Count == 0)
            {
                return;
            }

            MarkKnownReferenced(type);
            foreach (var contract in contracts)
            {
                foreach (var typeArgument in contract.TypeArguments)
                {
                    RecordType(typeArgument, sourceId: null, includeEdge: false);
                }
            }

            MarkHandlerMethodsCalled(type, contracts);
        }

        private static List<INamedTypeSymbol> GetMediatorContracts(INamedTypeSymbol type)
        {
            var contracts = new List<INamedTypeSymbol>();
            if (IsMediatorContract(type))
            {
                contracts.Add(type);
            }

            foreach (var iface in type.AllInterfaces)
            {
                if (IsMediatorContract(iface))
                {
                    contracts.Add(iface);
                }
            }

            return contracts;
        }

        private void MarkHandlerMethodsCalled(INamedTypeSymbol type, List<INamedTypeSymbol> contracts)
        {
            var methods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
            foreach (var member in type.GetMembers())
            {
                if (member is IMethodSymbol method && IsHandleMethod(method))
                {
                    methods.Add(method);
                }
            }

            foreach (var contract in contracts)
            {
                foreach (var member in contract.GetMembers().OfType<IMethodSymbol>())
                {
                    if (!member.Name.Equals("Handle", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation)
                    {
                        methods.Add(implementation);
                    }
                }
            }

            foreach (var method in methods)
            {
                MarkMethodCalled(method);
            }
        }

        private void MarkMethodCalled(IMethodSymbol method)
        {
            var resolved = SymbolDependencyExtractor.ResolveKnownMethodId(
                SymbolDependencyExtractor.ResolveImplementation(method),
                _knownMethodIds,
                _projectNameByAssemblyName);
            if (resolved is not null)
            {
                _calledMethods.Add(resolved);
            }
        }

        private void AnalyzePureDiTree(SyntaxTree tree, Func<SyntaxTree, SemanticModel> getSemanticModel)
        {
            try
            {
                var root = tree.GetRoot();
                var setupInvocations = root.DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Where(invocation => GetInvokedMethodName(invocation.Expression) == "Setup")
                    .ToList();
                if (setupInvocations.Count == 0)
                {
                    return;
                }

                var semanticModel = getSemanticModel(tree);
                foreach (var invocation in setupInvocations)
                {
                    ProcessPureDiSetup(invocation, semanticModel);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var relativePath = SymbolDependencyExtractor.MakeRelativePath(
                    Directory.GetCurrentDirectory(), tree.FilePath);
                ArchLensDiagnostics.Report(
                    "source-gen-contracts",
                    $"Failed to analyze DI.Setup invocations in '{relativePath}'.",
                    ex);
            }
        }

        private void ProcessPureDiSetup(InvocationExpressionSyntax setupInvocation, SemanticModel semanticModel)
        {
            if (!IsPureDiSetupCall(setupInvocation, semanticModel))
            {
                return;
            }

            var chain = GetFluentChain(setupInvocation);
            foreach (var invocation in chain)
            {
                RecordInvocationTypeArguments(invocation, semanticModel);
            }

            CollectTypeOfReferences(chain[^1], semanticModel);
        }

        private void RecordInvocationTypeArguments(
            InvocationExpressionSyntax invocation,
            SemanticModel semanticModel)
        {
            if (semanticModel.GetSymbolInfo(invocation).Symbol is IMethodSymbol method)
            {
                foreach (var typeArgument in method.TypeArguments)
                {
                    RecordType(typeArgument, sourceId: null, includeEdge: false);
                }
            }

            if (GetGenericName(invocation.Expression) is not { } genericName)
            {
                return;
            }

            foreach (var argument in genericName.TypeArgumentList.Arguments)
            {
                RecordTypeFromSyntax(argument, semanticModel);
            }
        }

        private void CollectTypeOfReferences(SyntaxNode root, SemanticModel semanticModel)
        {
            foreach (var typeOfExpression in root.DescendantNodesAndSelf().OfType<TypeOfExpressionSyntax>())
            {
                RecordTypeFromSyntax(typeOfExpression.Type, semanticModel);
            }
        }

        private void RecordTypeFromSyntax(TypeSyntax typeSyntax, SemanticModel semanticModel)
        {
            var type = semanticModel.GetTypeInfo(typeSyntax).Type
                ?? semanticModel.GetSymbolInfo(typeSyntax).Symbol as ITypeSymbol;
            if (type is not null)
            {
                RecordType(type, sourceId: null, includeEdge: false);
            }
        }

        private void RecordType(ITypeSymbol type, string? sourceId, bool includeEdge)
        {
            var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            RecordTypeRecursive(type, sourceId, includeEdge, visited);
        }

        private void RecordTypeRecursive(
            ITypeSymbol type,
            string? sourceId,
            bool includeEdge,
            HashSet<ITypeSymbol> visited)
        {
            if (visited.Count >= MaxVisitedTypes || !visited.Add(type))
            {
                return;
            }

            switch (type)
            {
                case IArrayTypeSymbol arrayType:
                    RecordTypeRecursive(arrayType.ElementType, sourceId, includeEdge, visited);
                    break;
                case IPointerTypeSymbol pointerType:
                    RecordTypeRecursive(pointerType.PointedAtType, sourceId, includeEdge, visited);
                    break;
                case INamedTypeSymbol namedType:
                    RecordNamedType(namedType, sourceId, includeEdge);
                    foreach (var typeArgument in namedType.TypeArguments)
                    {
                        RecordTypeRecursive(typeArgument, sourceId, includeEdge, visited);
                    }

                    if (namedType.ContainingType is { } outerType && !outerType.IsExtension)
                    {
                        RecordTypeRecursive(outerType, sourceId, includeEdge, visited);
                    }

                    break;
            }
        }

        private void RecordNamedType(INamedTypeSymbol namedType, string? sourceId, bool includeEdge)
        {
            var effective = namedType.IsExtension && namedType.ContainingType is { } owner
                ? owner
                : namedType;
            var knownId = ResolveKnownTypeId(effective);
            if (knownId is null)
            {
                return;
            }

            _referencedTypes.Add(knownId);
            if (includeEdge && sourceId is not null)
            {
                AddEdge(sourceId, knownId, DependencyKind.TypeReference);
            }
        }

        private void MarkKnownReferenced(INamedTypeSymbol type)
        {
            var knownId = ResolveKnownTypeId(type);
            if (knownId is not null)
            {
                _referencedTypes.Add(knownId);
            }
        }

        private string ResolveSourceTypeId(INamedTypeSymbol type) =>
            ResolveKnownTypeId(type) ?? SymbolDependencyExtractor.GetTypeId(type);

        private string? ResolveKnownTypeId(INamedTypeSymbol type)
        {
            var original = type.OriginalDefinition;
            var rawId = SymbolDependencyExtractor.GetTypeId(original);
            if (_knownTypeIds.Contains(rawId))
            {
                return rawId;
            }

            var assemblyName = original.ContainingAssembly?.Name;
            if (_projectNameByAssemblyName is null ||
                assemblyName is null ||
                !_projectNameByAssemblyName.TryGetValue(assemblyName, out var projectName))
            {
                return null;
            }

            var scopedId = $"{projectName}::{rawId}";
            return _knownTypeIds.Contains(scopedId) ? scopedId : null;
        }

        private void AddEdge(string fromTypeId, string toTypeId, DependencyKind kind)
        {
            if (fromTypeId.Equals(toTypeId, StringComparison.Ordinal))
            {
                return;
            }

            var key = (fromTypeId, toTypeId, kind);
            if (_seenEdges.Add(key))
            {
                _semanticEdges.Add(key);
            }
        }
    }
}

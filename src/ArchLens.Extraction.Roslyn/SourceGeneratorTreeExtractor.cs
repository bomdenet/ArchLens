using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal sealed record SourceGeneratorEdge(
    string FromTypeId,
    string ToTypeId,
    DependencyKind Kind,
    SourceLocation? Location);

internal sealed record SourceGeneratorExtractionResult(
    HashSet<string> CalledMethods,
    HashSet<string> ReferencedTypes,
    HashSet<string> RazorReferencedTypes,
    HashSet<string> RazorReferencedMethods,
    List<SourceGeneratorEdge> SemanticEdges,
    HashSet<string> CoveredRazorSourcePaths);

internal static class SourceGeneratorTreeExtractor
{
    public static SourceGeneratorExtractionResult ExtractFromCompilation(
        Compilation compilation,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        string rootDir,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var result = new SourceGeneratorExtractionResult(
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal),
            [],
            new HashSet<string>(StringComparer.Ordinal));

        foreach (var tree in compilation.SyntaxTrees)
        {
            if (GeneratedCodeClassifier.IsNuGetContentFilePath(tree.FilePath) ||
                !GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
            {
                continue;
            }

            ExtractFromTree(
                tree,
                getSemanticModel,
                knownTypeIds,
                knownMethodIds,
                rootDir,
                projectNameByAssemblyName,
                result);
        }

        return result;
    }

    private static void ExtractFromTree(
        SyntaxTree tree,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        string rootDir,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName,
        SourceGeneratorExtractionResult result)
    {
        var root = TryGetRoot(tree);
        if (root is null)
        {
            return;
        }

        var semanticModel = TryGetSemanticModel(getSemanticModel, tree);
        if (semanticModel is null)
        {
            return;
        }

        var isRazorTree = GeneratedCodeClassifier.IsRazorGeneratedFilePath(tree.FilePath);
        if (isRazorTree)
        {
            CollectCoveredRazorSourcePaths(root, rootDir, result.CoveredRazorSourcePaths);
        }

        var context = new ExtractionContext(
            semanticModel,
            knownTypeIds,
            knownMethodIds,
            rootDir,
            projectNameByAssemblyName,
            isRazorTree,
            result);

        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            ProcessTypeDeclaration(typeDecl, context);
        }
    }

    private static SyntaxNode? TryGetRoot(SyntaxTree tree)
    {
        try
        {
            return tree.GetRoot();
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report(
                "source-gen",
                $"Failed to read the root of generated syntax tree '{tree.FilePath}'.",
                ex);
            return null;
        }
    }

    private static SemanticModel? TryGetSemanticModel(
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        SyntaxTree tree)
    {
        try
        {
            return getSemanticModel(tree);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report(
                "source-gen",
                $"Failed to obtain the semantic model for generated syntax tree '{tree.FilePath}'.",
                ex);
            return null;
        }
    }

    private static void CollectCoveredRazorSourcePaths(
        SyntaxNode root,
        string rootDir,
        HashSet<string> coveredPaths)
    {
        foreach (var trivia in root.DescendantTrivia())
        {
            if (trivia.GetStructure() is not LineDirectiveTriviaSyntax lineDirective)
            {
                continue;
            }

            var normalizedPath = TryNormalizeRazorPath(lineDirective.File.ValueText, rootDir);
            if (normalizedPath is not null)
            {
                coveredPaths.Add(normalizedPath);
            }
        }
    }

    private static string? TryNormalizeRazorPath(string? rawPath, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        var trimmed = rawPath.Trim();
        if (!trimmed.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var normalized = trimmed.Replace('\\', '/');
        if (Path.IsPathRooted(normalized))
        {
            normalized = SymbolDependencyExtractor.MakeRelativePath(rootDir, normalized);
        }

        return normalized;
    }

    private static void ProcessTypeDeclaration(
        TypeDeclarationSyntax typeDecl,
        ExtractionContext context)
    {
        var ownerTypeId = ResolveOwnerTypeId(typeDecl, context);
        foreach (var node in typeDecl.DescendantNodes(descendIntoChildren: n =>
                     ReferenceEquals(n, typeDecl) || (n is not TypeDeclarationSyntax && !IsNameofInvocation(n))))
        {
            ProcessNode(node, ownerTypeId, context);
        }
    }

    private static string? ResolveOwnerTypeId(
        TypeDeclarationSyntax typeDecl,
        ExtractionContext context)
    {
        if (context.SemanticModel.GetDeclaredSymbol(typeDecl) is not INamedTypeSymbol typeSymbol)
        {
            return null;
        }

        return ResolveKnownTypeId(typeSymbol, context);
    }

    private static void ProcessNode(
        SyntaxNode node,
        string? ownerTypeId,
        ExtractionContext context)
    {
        switch (node)
        {
            case InvocationExpressionSyntax invocation:
                if (!IsNameofInvocation(invocation))
                {
                    ProcessInvocation(invocation, ownerTypeId, context);
                }
                break;
            case BaseObjectCreationExpressionSyntax creation:
                ProcessObjectCreation(creation, ownerTypeId, context);
                break;
            case MemberAccessExpressionSyntax memberAccess:
                ProcessMemberAccess(memberAccess, ownerTypeId, context);
                break;
            case SimpleNameSyntax simpleName:
                if (!IsDirectInvocationCallee(simpleName))
                {
                    ProcessSimpleName(simpleName, ownerTypeId, context);
                }

                if (simpleName is GenericNameSyntax genericName)
                {
                    ProcessGenericNameTypeArguments(genericName, context);
                }
                break;
            case TypeOfExpressionSyntax typeOfExpression:
                ProcessTypeOfExpression(typeOfExpression, ownerTypeId, context);
                break;
            case BaseTypeSyntax baseType:
                ProcessBaseType(baseType, ownerTypeId, context);
                break;
        }
    }

    private static void ProcessInvocation(
        InvocationExpressionSyntax invocation,
        string? ownerTypeId,
        ExtractionContext context)
    {
        var info = context.SemanticModel.GetSymbolInfo(invocation);
        var method = info.Symbol as IMethodSymbol
            ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (method is null)
        {
            return;
        }

        RecordMethod(method, context);
        RecordMethodTypeArguments(method, context);

        var containingType = method.ContainingType;
        if (containingType is null)
        {
            return;
        }

        RecordNamedType(containingType, context);
        AddSemanticEdge(ownerTypeId, containingType, DependencyKind.MethodCall, null, context);
    }

    private static void ProcessObjectCreation(
        BaseObjectCreationExpressionSyntax creation,
        string? ownerTypeId,
        ExtractionContext context)
    {
        var info = context.SemanticModel.GetSymbolInfo(creation);
        var constructor = info.Symbol as IMethodSymbol
            ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (constructor is not null)
        {
            RecordMethod(constructor, context);
            RecordMethodTypeArguments(constructor, context);
        }

        var createdType = constructor?.ContainingType
            ?? context.SemanticModel.GetTypeInfo(creation).Type as INamedTypeSymbol;
        if (createdType is null)
        {
            return;
        }

        RecordNamedType(createdType, context);
        AddSemanticEdge(ownerTypeId, createdType, DependencyKind.ObjectCreation, GetLocation(creation, context.RootDir), context);
    }

    private static void ProcessMemberAccess(
        MemberAccessExpressionSyntax memberAccess,
        string? ownerTypeId,
        ExtractionContext context)
    {
        var symbol = context.SemanticModel.GetSymbolInfo(memberAccess).Symbol;
        switch (symbol)
        {
            case IPropertySymbol property:
                ProcessMemberSymbol(property, property.Type, memberAccess, ownerTypeId, context);
                break;
            case IFieldSymbol field:
                ProcessMemberSymbol(field, field.Type, memberAccess, ownerTypeId, context);
                break;
            case IEventSymbol ev:
                ProcessMemberSymbol(ev, null, memberAccess, ownerTypeId, context);
                break;
        }
    }

    private static void ProcessMemberSymbol(
        ISymbol member,
        ITypeSymbol? memberType,
        SyntaxNode node,
        string? ownerTypeId,
        ExtractionContext context)
    {
        if (member.ContainingType is { } containingType)
        {
            RecordNamedType(containingType, context);
            AddSemanticEdge(ownerTypeId, containingType, DependencyKind.FieldOrProperty, GetLocation(node, context.RootDir), context);
        }

        if (memberType is INamedTypeSymbol namedMemberType)
        {
            RecordNamedType(namedMemberType, context);
        }
    }

    private static void ProcessSimpleName(
        SimpleNameSyntax simpleName,
        string? ownerTypeId,
        ExtractionContext context)
    {
        var symbol = context.SemanticModel.GetSymbolInfo(simpleName).Symbol;
        if (symbol is IMethodSymbol method)
        {
            RecordMethod(method, context);
            RecordMethodTypeArguments(method, context);
            if (method.ContainingType is { } containingType)
            {
                RecordNamedType(containingType, context);
            }
            return;
        }

        if (symbol is INamedTypeSymbol type)
        {
            RecordNamedType(type, context);
            AddSemanticEdge(ownerTypeId, type, DependencyKind.TypeReference, GetLocation(simpleName, context.RootDir), context);
        }
    }

    private static void ProcessTypeOfExpression(
        TypeOfExpressionSyntax typeOfExpression,
        string? ownerTypeId,
        ExtractionContext context)
    {
        var type = ResolveTypeSymbol(typeOfExpression.Type, context.SemanticModel);
        if (type is null)
        {
            return;
        }

        RecordNamedType(type, context);
        AddSemanticEdge(ownerTypeId, type, DependencyKind.TypeReference, GetLocation(typeOfExpression, context.RootDir), context);
    }

    private static void ProcessBaseType(
        BaseTypeSyntax baseType,
        string? ownerTypeId,
        ExtractionContext context)
    {
        var type = ResolveTypeSymbol(baseType.Type, context.SemanticModel);
        if (type is null)
        {
            return;
        }

        RecordNamedType(type, context);
        var kind = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Interface
            ? DependencyKind.Implements
            : DependencyKind.Inherits;
        AddSemanticEdge(ownerTypeId, type, kind, GetLocation(baseType, context.RootDir), context);
    }

    private static void ProcessGenericNameTypeArguments(
        GenericNameSyntax genericName,
        ExtractionContext context)
    {
        foreach (var argument in genericName.TypeArgumentList.Arguments)
        {
            if (ResolveTypeSymbol(argument, context.SemanticModel) is { } type)
            {
                RecordKnownTypeArgument(type, context);
            }
        }
    }

    private static INamedTypeSymbol? ResolveTypeSymbol(
        TypeSyntax typeSyntax,
        SemanticModel semanticModel)
    {
        if (semanticModel.GetTypeInfo(typeSyntax).Type is INamedTypeSymbol typeFromInfo)
        {
            return typeFromInfo;
        }

        return semanticModel.GetSymbolInfo(typeSyntax).Symbol as INamedTypeSymbol;
    }

    private static void RecordMethod(IMethodSymbol method, ExtractionContext context)
    {
        var methodId = SymbolDependencyExtractor.ResolveKnownMethodId(
            method,
            context.KnownMethodIds,
            context.ProjectNameByAssemblyName);
        if (methodId is null)
        {
            return;
        }

        context.Result.CalledMethods.Add(methodId);
        if (context.IsRazorTree)
        {
            context.Result.RazorReferencedMethods.Add(methodId);
        }
    }

    private static void RecordMethodTypeArguments(IMethodSymbol method, ExtractionContext context)
    {
        foreach (var typeArgument in method.TypeArguments)
        {
            RecordKnownTypeArgument(typeArgument, context);
        }
    }

    private static void RecordKnownTypeArgument(ITypeSymbol typeArgument, ExtractionContext context)
    {
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        RecordKnownTypeArgumentCore(typeArgument, context, visited);
    }

    private static void RecordKnownTypeArgumentCore(
        ITypeSymbol typeArgument,
        ExtractionContext context,
        HashSet<ITypeSymbol> visited)
    {
        if (visited.Count >= 256 || !visited.Add(typeArgument))
        {
            return;
        }

        if (typeArgument is IArrayTypeSymbol arrayType)
        {
            RecordKnownTypeArgumentCore(arrayType.ElementType, context, visited);
            return;
        }
        if (typeArgument is IPointerTypeSymbol pointerType)
        {
            RecordKnownTypeArgumentCore(pointerType.PointedAtType, context, visited);
            return;
        }
        if (typeArgument is not INamedTypeSymbol namedTypeArgument)
        {
            return;
        }

        RecordNamedType(namedTypeArgument, context);
        foreach (var nestedArgument in namedTypeArgument.TypeArguments)
        {
            RecordKnownTypeArgumentCore(nestedArgument, context, visited);
        }
    }

    private static string? ResolveKnownTypeId(INamedTypeSymbol type, ExtractionContext context)
    {
        var rawId = SymbolDependencyExtractor.GetTypeId(type);
        if (context.KnownTypeIds.Contains(rawId))
        {
            return rawId;
        }

        var asmName = type.ContainingAssembly?.Name;
        if (!string.IsNullOrWhiteSpace(asmName) &&
            context.ProjectNameByAssemblyName is not null &&
            context.ProjectNameByAssemblyName.TryGetValue(asmName, out var projName))
        {
            var scopedId = $"{projName}::{rawId}";
            if (context.KnownTypeIds.Contains(scopedId))
            {
                return scopedId;
            }
        }
        return null;
    }

    private static void RecordNamedType(INamedTypeSymbol type, ExtractionContext context)
    {
        var typeId = ResolveKnownTypeId(type, context);
        if (typeId is null)
        {
            return;
        }

        context.Result.ReferencedTypes.Add(typeId);
        if (context.IsRazorTree)
        {
            context.Result.RazorReferencedTypes.Add(typeId);
        }
    }

    private static void AddSemanticEdge(
        string? ownerTypeId,
        INamedTypeSymbol targetType,
        DependencyKind kind,
        SourceLocation? location,
        ExtractionContext context)
    {
        if (ownerTypeId is null)
        {
            return;
        }

        var targetTypeId = ResolveKnownTypeId(targetType, context);
        if (targetTypeId is null || string.Equals(ownerTypeId, targetTypeId, StringComparison.Ordinal))
        {
            return;
        }

        context.Result.SemanticEdges.Add(new SourceGeneratorEdge(ownerTypeId, targetTypeId, kind, location));
    }

    private static SourceLocation? GetLocation(SyntaxNode node, string rootDir) =>
        SymbolDependencyExtractor.ToSourceLocation(node.GetLocation(), rootDir);

    private static bool IsNameofInvocation(SyntaxNode node) =>
        node is InvocationExpressionSyntax
        {
            Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }
        };

    private static bool IsDirectInvocationCallee(SimpleNameSyntax name)
    {
        if (name.Parent is InvocationExpressionSyntax invocation && invocation.Expression == name)
        {
            return true;
        }

        if (name.Parent is MemberAccessExpressionSyntax memberAccess &&
            memberAccess.Name == name &&
            memberAccess.Parent is InvocationExpressionSyntax memberInvocation &&
            memberInvocation.Expression == memberAccess)
        {
            return true;
        }

        return name.Parent is MemberBindingExpressionSyntax memberBinding &&
            memberBinding.Name == name &&
            memberBinding.Parent is InvocationExpressionSyntax bindingInvocation &&
            bindingInvocation.Expression == memberBinding;
    }

    private sealed class ExtractionContext(
        SemanticModel semanticModel,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        string rootDir,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName,
        bool isRazorTree,
        SourceGeneratorExtractionResult result)
    {
        public SemanticModel SemanticModel { get; } = semanticModel;
        public HashSet<string> KnownTypeIds { get; } = knownTypeIds;
        public HashSet<string> KnownMethodIds { get; } = knownMethodIds;
        public string RootDir { get; } = rootDir;
        public IReadOnlyDictionary<string, string>? ProjectNameByAssemblyName { get; } = projectNameByAssemblyName;
        public bool IsRazorTree { get; } = isRazorTree;
        public SourceGeneratorExtractionResult Result { get; } = result;
    }
}

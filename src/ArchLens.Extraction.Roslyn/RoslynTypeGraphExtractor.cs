using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchLens.Model;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynTypeGraphExtractor
{
    internal static List<string> CollectProjectGlobalUsings(Compilation compilation)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (tree.GetRoot() is not Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                continue;
            }
            foreach (var u in cu.Usings)
            {
                if (u.GlobalKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.GlobalKeyword) &&
                    u.Alias is null &&
                    u.Name is not null)
                {
                    var ns = u.Name.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(ns) && seen.Add(ns))
                    {
                        result.Add(ns);
                    }
                }
            }
        }
        return result;
    }

    internal static (
        Dictionary<string, List<(string TypeId, string? Namespace)>> StaticExtensionOwners,
        Dictionary<string, List<string>> TagHelpersByTagName,
        Dictionary<string, List<string>> TagHelpersByAttrName)
        CollectCshtmlHelperLookups(
            List<CompiledProject> compiledProjects,
            HashSet<string> collidingTypeIds)
    {
        var staticExtOwners = new Dictionary<string, List<(string TypeId, string? Namespace)>>(StringComparer.Ordinal);
        var tagHelpersByTag = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var tagHelpersByAttr = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (selected, _, types, _) in compiledProjects)
        {
            foreach (var type in types)
            {
                var rawId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, selected.NormalizedName);
                var typeId = collidingTypeIds.Contains(rawId) ? $"{selected.NormalizedName}::{rawId}" : rawId;
                var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
                    ? type.ContainingNamespace.ToDisplayString()
                    : null;

                CollectStaticExtensionOwners(type, typeId, ns, staticExtOwners);
                var (hasTargetElementAttr, hasExplicitTargetElement) =
                    CollectTagHelperAttributes(type, typeId, tagHelpersByTag, tagHelpersByAttr);
                var isTagHelper = hasTargetElementAttr || IsTagHelperHierarchy(type);
                if (isTagHelper && !hasExplicitTargetElement && !type.IsAbstract)
                {
                    RegisterImplicitTagHelperName(type, typeId, tagHelpersByTag);
                }
            }
        }

        return (staticExtOwners, tagHelpersByTag, tagHelpersByAttr);
    }

    private static void AddTagHelper(Dictionary<string, List<string>> map, string key, string typeId)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        if (!list.Contains(typeId, StringComparer.Ordinal))
        {
            list.Add(typeId);
        }
    }

    private static void CollectStaticExtensionOwners(
        INamedTypeSymbol type,
        string typeId,
        string? ns,
        Dictionary<string, List<(string TypeId, string? Namespace)>> staticExtOwners)
    {
        if (!type.IsStatic && !type.MightContainExtensionMethods)
        {
            return;
        }

        foreach (var m in SymbolDependencyExtractor.GetEffectiveMembers(type).OfType<IMethodSymbol>())
        {
            if (m.IsImplicitlyDeclared || m.MethodKind != MethodKind.Ordinary) continue;
            var isExt = m.IsExtensionMethod || m.ContainingType is { IsExtension: true };
            if (!isExt && !m.IsStatic) continue;

            if (!staticExtOwners.TryGetValue(m.Name, out var list))
            {
                list = [];
                staticExtOwners[m.Name] = list;
            }
            if (!list.Any(x => string.Equals(x.TypeId, typeId, StringComparison.Ordinal)))
            {
                list.Add((typeId, ns));
            }
        }
    }

    private static bool IsTagHelperHierarchy(INamedTypeSymbol type)
    {
        for (var b = type.BaseType; b is not null && b.SpecialType == SpecialType.None; b = b.BaseType)
        {
            if (b.Name == "TagHelper" || b.Name.EndsWith("TagHelper", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return type.AllInterfaces.Any(i => i.Name == "ITagHelper");
    }

    private static (bool HasTargetElementAttribute, bool HasExplicitTargetElement) CollectTagHelperAttributes(
        INamedTypeSymbol type,
        string typeId,
        Dictionary<string, List<string>> tagHelpersByTag,
        Dictionary<string, List<string>> tagHelpersByAttr)
    {
        var hasTargetElementAttribute = false;
        var hasExplicitTargetElement = false;
        foreach (var attr in type.GetAttributes())
        {
            if (attr.AttributeClass?.Name is not ("HtmlTargetElementAttribute" or "HtmlTargetElement"))
            {
                continue;
            }
            hasTargetElementAttribute = true;
            hasExplicitTargetElement = true;
            RegisterTagHelperAttributeTargets(attr, typeId, tagHelpersByTag, tagHelpersByAttr);
        }
        return (hasTargetElementAttribute, hasExplicitTargetElement);
    }

    private static void RegisterTagHelperAttributeTargets(
        AttributeData attr,
        string typeId,
        Dictionary<string, List<string>> tagHelpersByTag,
        Dictionary<string, List<string>> tagHelpersByAttr)
    {
        string? tag = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s
            ? s.Trim()
            : null;
        string? attrsArg = null;
        foreach (var na in attr.NamedArguments)
        {
            if (na.Key == "Attributes" && na.Value.Value is string a)
            {
                attrsArg = a;
            }
        }

        if (!string.IsNullOrWhiteSpace(tag) && tag != "*")
        {
            AddTagHelper(tagHelpersByTag, tag, typeId);
        }
        else if (!string.IsNullOrWhiteSpace(attrsArg))
        {
            foreach (var rawAttr in attrsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var cleaned = rawAttr.Trim('[', ']').Trim();
                if (cleaned.Length >= 3)
                {
                    AddTagHelper(tagHelpersByAttr, cleaned, typeId);
                }
            }
        }
    }

    private static void RegisterImplicitTagHelperName(
        INamedTypeSymbol type,
        string typeId,
        Dictionary<string, List<string>> tagHelpersByTag)
    {
        var stem = type.Name.EndsWith("TagHelper", StringComparison.Ordinal) && type.Name.Length > "TagHelper".Length
            ? type.Name[..^"TagHelper".Length]
            : type.Name;
        var kebab = ToKebabCase(stem);
        if (!string.IsNullOrWhiteSpace(kebab))
        {
            AddTagHelper(tagHelpersByTag, kebab, typeId);
        }
    }

    internal static string ToKebabCase(string pascalName)
    {
        if (string.IsNullOrWhiteSpace(pascalName)) return string.Empty;
        var sb = new StringBuilder(pascalName.Length + 4);
        for (var i = 0; i < pascalName.Length; i++)
        {
            var ch = pascalName[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(pascalName[i - 1]) || (i + 1 < pascalName.Length && char.IsLower(pascalName[i + 1]))))
                {
                    sb.Append('-');
                }
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    internal static Dictionary<string, HashSet<string>> BuildTransitiveProjectVisibility(List<ModelProjectInfo> projectInfos)
    {
        var direct = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projectInfos)
        {
            if (!direct.TryGetValue(p.Name, out var refs))
            {
                refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                direct[p.Name] = refs;
            }
            foreach (var r in p.ProjectReferences)
            {
                refs.Add(r);
            }
        }

        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projectInfos)
        {
            if (result.ContainsKey(p.Name))
            {
                continue;
            }
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { p.Name };
            var queue = new Queue<string>();
            queue.Enqueue(p.Name);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (direct.TryGetValue(cur, out var refs))
                {
                    foreach (var r in refs)
                    {
                        if (visible.Add(r)) queue.Enqueue(r);
                    }
                }
            }
            result[p.Name] = visible;
        }
        return result;
    }

    internal static void CollectRoslynCallsToRazorComponents(
        INamedTypeSymbol sourceType,
        string callerTypeId,
        HashSet<string> razorComponentIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        Dictionary<(string TargetTypeId, string MethodName), HashSet<string>> targetCallers)
    {
        foreach (var syntaxRef in sourceType.DeclaringSyntaxReferences)
        {
            if (GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            var root = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);
            foreach (var inv in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
            {
                var info = semanticModel.GetSymbolInfo(inv);
                var sym = info.Symbol as IMethodSymbol
                    ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                if (sym?.ContainingType is null)
                {
                    continue;
                }

                var targetTypeId = SymbolDependencyExtractor.GetTypeId(sym.ContainingType);
                if (!razorComponentIds.Contains(targetTypeId))
                {
                    continue;
                }

                var key = (targetTypeId, sym.Name);
                if (!targetCallers.TryGetValue(key, out var callers))
                {
                    callers = new HashSet<string>(StringComparer.Ordinal);
                    targetCallers[key] = callers;
                }
                callers.Add(callerTypeId);
            }
        }
    }

    internal static void ExtractSingleType(
        INamedTypeSymbol type,
        string projectName,
        string outputKind,
        bool isTestProject,
        bool isTestSupportProject,
        bool isReusableLibrary,
        IMethodSymbol? entryPointMethod,
        HashSet<string> minimalApiHandlers,
        HashSet<string> uiEntryPoints,
        HashSet<string> xamlClasses,
        Dictionary<string, HashSet<string>> xamlEventHandlers,
        HashSet<string> razorComponents,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget,
        Dictionary<string, HashSet<string>> allDiWiringServicesByRegistrar,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        HashSet<string> namespacesSeen,
        HashSet<string>? collidingTypeIds = null,
        Dictionary<string, string>? projectNameByAssemblyName = null,
        bool hasUserDefinedConversions = true)
    {
        var isSyntheticTopLevel = RoslynSymbolMetadataHelper.IsSynthesizedTopLevelProgram(type);
        var fullName = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, projectName);
        var typeId = GetScopedTypeId(fullName, projectName, collidingTypeIds);
        var ns = ResolveNamespace(type, projectName, isSyntheticTopLevel);

        if (namespacesSeen.Add(ns))
        {
            nodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(ns, projectName));
        }

        var primaryLocation = ResolvePrimaryTypeLocation(type, rootDir, options.IncludeGeneratedCode, isSyntheticTopLevel);
        var typeIsColliding = collidingTypeIds?.Contains(fullName) == true;
        var syntaxStats = ComputeTypeSyntaxStatsDetailed(
            type, projectName, typeIsColliding, options.IncludeGeneratedCode, getSemanticModel, rootDir, typeId);
        var (lcom4, lcom4Clusters) = Lcom4Calculator.CalculateWithClusters(type, getSemanticModel, options.IncludeGeneratedCode);
        var maxCtorParams = GetMaxConstructorParameterCount(type);
        var memberCount = CountEffectiveMembers(type);
        var typeMetadata = BuildTypeMetadata(
            type, typeId, projectName, outputKind, isSyntheticTopLevel, isTestProject, isTestSupportProject, isReusableLibrary,
            options, rootDir, syntaxStats, lcom4, lcom4Clusters, entryPointMethod, minimalApiHandlers, uiEntryPoints,
            xamlClasses, razorComponents, allDiWiringServicesByRegistrar, collidingTypeIds);
        var containingTypeId = ResolveContainingTypeId(type, projectName, collidingTypeIds);

        nodes.Add(new CodeNode
        {
            Id = typeId,
            Name = type.Name,
            FullName = fullName,
            Kind = NodeKind.Type,
            ProjectName = projectName,
            Namespace = ns,
            TypeKind = RoslynSymbolMetadataHelper.MapTypeKind(type),
            Accessibility = RoslynSymbolMetadataHelper.MapAccessibility(type.DeclaredAccessibility),
            IsAbstract = type.IsAbstract || type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Interface,
            IsStatic = type.IsStatic,
            Location = primaryLocation,
            LineCount = syntaxStats.LineCount,
            CyclomaticComplexity = syntaxStats.TotalCyclomatic,
            ConstructorParameterCount = maxCtorParams,
            MemberCount = memberCount,
            Metadata = typeMetadata,
            CognitiveComplexity = syntaxStats.TotalCognitive,
            Lcom4 = lcom4,
            ContainingTypeId = containingTypeId
        });

        SymbolDependencyExtractor.ExtractTypeDependencies(
            type, typeId, knownTypeIds, rootDir, getSemanticModel, edgeAggregator, options.IncludeGeneratedCode, projectNameByAssemblyName, hasUserDefinedConversions);

        if (!options.IncludeMethods)
        {
            return;
        }

        ExtractTypeMethods(
            type, typeId, fullName, ns, projectName, outputKind, isReusableLibrary, isSyntheticTopLevel, entryPointMethod,
            primaryLocation, options, rootDir, knownTypeIds, knownMethodIds, getSemanticModel, nodes, edgeAggregator,
            minimalApiHandlers, xamlEventHandlers, calledFromMemberBodyByTarget, collidingTypeIds, projectNameByAssemblyName,
            hasUserDefinedConversions);
        if (isSyntheticTopLevel)
        {
            ExtractTopLevelLocalFunctions(
                type, typeId, fullName, ns, projectName, outputKind, isReusableLibrary, primaryLocation, options, rootDir,
                knownMethodIds, getSemanticModel, nodes, edgeAggregator, minimalApiHandlers, calledFromMemberBodyByTarget,
                collidingTypeIds, projectNameByAssemblyName, hasUserDefinedConversions);
        }
    }

    private static string GetScopedTypeId(string rawId, string projectName, HashSet<string>? collidingTypeIds) =>
        collidingTypeIds?.Contains(rawId) == true ? $"{projectName}::{rawId}" : rawId;

    private static string GetScopedMemberId(
        string rawMemberId,
        string typeFullName,
        string projectName,
        HashSet<string>? collidingTypeIds) =>
        collidingTypeIds?.Contains(typeFullName) == true ? $"{projectName}::{rawMemberId}" : rawMemberId;

    private static string ResolveNamespace(INamedTypeSymbol type, string projectName, bool isSyntheticTopLevel)
    {
        if (type.ContainingNamespace is { IsGlobalNamespace: false })
        {
            return type.ContainingNamespace.ToDisplayString();
        }
        return isSyntheticTopLevel ? projectName : "(global)";
    }

    private static SourceLocation? ResolvePrimaryTypeLocation(
        INamedTypeSymbol type,
        string rootDir,
        bool includeGenerated,
        bool isSyntheticTopLevel)
    {
        if (isSyntheticTopLevel)
        {
            return RoslynSymbolMetadataHelper.GetTopLevelProgramLocation(type, rootDir, includeGenerated) ??
                   SymbolDependencyExtractor.GetPrimaryLocation(type, rootDir, includeGenerated);
        }
        return SymbolDependencyExtractor.GetPrimaryLocation(type, rootDir, includeGenerated);
    }

    private static SymbolDependencyExtractor.TypeSyntaxStatsResult ComputeTypeSyntaxStatsDetailed(
        INamedTypeSymbol type,
        string projectName,
        bool typeIsColliding,
        bool includeGenerated,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        string rootDir,
        string typeId)
    {
        return SymbolDependencyExtractor.ComputeTypeSyntaxStatsDetailed(
            type,
            includeGenerated,
            getSemanticModel,
            rootDir: rootDir,
            typeId: typeId,
            formatMethodId: sym =>
            {
                var rawMethodId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(sym, projectName);
                return typeIsColliding ? $"{projectName}::{rawMethodId}" : rawMethodId;
            });
    }

    private static int GetMaxConstructorParameterCount(INamedTypeSymbol type) =>
        type.InstanceConstructors
            .Where(c => !c.IsImplicitlyDeclared)
            .Select(c => c.Parameters.Length)
            .DefaultIfEmpty(0)
            .Max();

    private static int CountEffectiveMembers(INamedTypeSymbol type) =>
        SymbolDependencyExtractor.GetEffectiveMembers(type)
            .Count(m => !m.IsImplicitlyDeclared &&
                        m.Kind is SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event &&
                        m is not IMethodSymbol { AssociatedSymbol: not null });

    private static string? ResolveContainingTypeId(
        INamedTypeSymbol type,
        string projectName,
        HashSet<string>? collidingTypeIds)
    {
        if (type.ContainingType is null)
        {
            return null;
        }
        var rawOuterId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type.ContainingType, projectName);
        return GetScopedTypeId(rawOuterId, projectName, collidingTypeIds);
    }

    private static Dictionary<string, string> BuildTypeMetadata(
        INamedTypeSymbol type,
        string typeId,
        string projectName,
        string outputKind,
        bool isSyntheticTopLevel,
        bool isTestProject,
        bool isTestSupportProject,
        bool isReusableLibrary,
        ExtractionOptions options,
        string rootDir,
        SymbolDependencyExtractor.TypeSyntaxStatsResult syntaxStats,
        int lcom4,
        IReadOnlyList<IReadOnlyList<string>> lcom4Clusters,
        IMethodSymbol? entryPointMethod,
        HashSet<string> minimalApiHandlers,
        HashSet<string> uiEntryPoints,
        HashSet<string> xamlClasses,
        HashSet<string> razorComponents,
        Dictionary<string, HashSet<string>> allDiWiringServicesByRegistrar,
        HashSet<string>? collidingTypeIds)
    {
        var typeMetadata = CreateBaseTypeMetadata(syntaxStats, lcom4, lcom4Clusters, outputKind);
        AppendDeclarationMetadata(typeMetadata, type, options, rootDir);
        AppendConstructorMetadata(typeMetadata, type);
        AppendMethodAttributeMetadata(typeMetadata, type);
        AppendRoleMetadata(
            typeMetadata, type, typeId, projectName, entryPointMethod, minimalApiHandlers, uiEntryPoints, xamlClasses,
            razorComponents, allDiWiringServicesByRegistrar, collidingTypeIds);
        AppendProjectClassificationMetadata(typeMetadata, type, isTestProject, isTestSupportProject, isReusableLibrary);
        AppendGeneratedTypeMetadata(typeMetadata, type, isSyntheticTopLevel);
        return typeMetadata;
    }

    private static Dictionary<string, string> CreateBaseTypeMetadata(
        SymbolDependencyExtractor.TypeSyntaxStatsResult syntaxStats,
        int lcom4,
        IReadOnlyList<IReadOnlyList<string>> lcom4Clusters,
        string outputKind)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.MaxMethodComplexity] = syntaxStats.MaxMethodCyclomatic.ToString(),
            [MetadataKeys.MaxMethodCognitiveComplexity] = syntaxStats.MaxMethodCognitive.ToString(),
            [MetadataKeys.OutputKind] = outputKind
        };
        if (!string.IsNullOrEmpty(syntaxStats.PeakComplexityMethod))
        {
            metadata[MetadataKeys.PeakComplexityMethod] = syntaxStats.PeakComplexityMethod;
        }
        if (!string.IsNullOrEmpty(syntaxStats.PeakCognitiveMethod))
        {
            metadata[MetadataKeys.PeakCognitiveMethod] = syntaxStats.PeakCognitiveMethod;
        }
        if (syntaxStats.TopMethods.Count > 0)
        {
            metadata[MetadataKeys.TopMethods] = JsonSerializer.Serialize(syntaxStats.TopMethods);
        }
        if (lcom4 >= 2 && lcom4Clusters.Count >= 2)
        {
            metadata[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(lcom4Clusters);
        }
        return metadata;
    }

    private static void AppendDeclarationMetadata(
        Dictionary<string, string> metadata,
        INamedTypeSymbol type,
        ExtractionOptions options,
        string rootDir)
    {
        var attrs = RoslynSymbolMetadataHelper.FormatAttributes(type);
        if (!string.IsNullOrEmpty(attrs)) metadata[MetadataKeys.Attributes] = attrs;

        var baseTypes = RoslynSymbolMetadataHelper.FormatBaseTypesAndInterfaces(type);
        if (!string.IsNullOrEmpty(baseTypes)) metadata[MetadataKeys.BaseTypes] = baseTypes;

        var declSpans = new List<string>();
        foreach (var sref in type.DeclaringSyntaxReferences)
        {
            if (!options.IncludeGeneratedCode && GeneratedCodeClassifier.IsGeneratedSyntaxTree(sref.SyntaxTree)) continue;
            if (string.IsNullOrWhiteSpace(sref.SyntaxTree.FilePath)) continue;
            var relFp = SymbolDependencyExtractor.MakeRelativePath(rootDir, sref.SyntaxTree.FilePath);
            var ls = sref.SyntaxTree.GetLineSpan(sref.Span);
            declSpans.Add($"{relFp}|{ls.StartLinePosition.Line + 1}|{ls.EndLinePosition.Line + 1}");
        }
        if (declSpans.Count > 1)
        {
            metadata[MetadataKeys.DeclarationSpans] = string.Join(";", declSpans);
        }
    }

    private static void AppendConstructorMetadata(Dictionary<string, string> metadata, INamedTypeSymbol type)
    {
        // Always record ctorParamTypes (even empty "") for concrete classes/structs so DI analysis
        // does not fall back to regular method Parameter edges on parameterless Singletons!
        if (type.IsAbstract || type.IsStatic ||
            type.TypeKind is not (Microsoft.CodeAnalysis.TypeKind.Class or Microsoft.CodeAnalysis.TypeKind.Struct))
        {
            return;
        }

        var (chosenCtorParams, allCtorParamSets, activatorCtorParams) =
            RoslynSymbolMetadataHelper.FormatDiConstructorParamTypes(type);
        metadata[MetadataKeys.CtorParamTypes] = chosenCtorParams;
        if (allCtorParamSets is not null)
        {
            metadata[MetadataKeys.CtorParamSets] = allCtorParamSets;
        }
        if (activatorCtorParams is not null)
        {
            metadata[MetadataKeys.ActivatorCtorParamTypes] = activatorCtorParams;
        }
    }

    private static void AppendMethodAttributeMetadata(Dictionary<string, string> metadata, INamedTypeSymbol type)
    {
        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.TestMethodAttrNames))
        {
            metadata[MetadataKeys.HasTestMethods] = "true";
        }
        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.BenchmarkMethodAttrNames))
        {
            metadata[MetadataKeys.HasBenchmarkMethods] = "true";
        }
        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.EndpointMethodAttrNames))
        {
            metadata[MetadataKeys.HasEndpointMethods] = "true";
        }
        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.RuntimeEntryMethodAttrNames))
        {
            metadata[MetadataKeys.HasRuntimeEntryMethods] = "true";
        }
    }

    private static void AppendRoleMetadata(
        Dictionary<string, string> metadata,
        INamedTypeSymbol type,
        string typeId,
        string projectName,
        IMethodSymbol? entryPointMethod,
        HashSet<string> minimalApiHandlers,
        HashSet<string> uiEntryPoints,
        HashSet<string> xamlClasses,
        HashSet<string> razorComponents,
        Dictionary<string, HashSet<string>> allDiWiringServicesByRegistrar,
        HashSet<string>? collidingTypeIds)
    {
        var rawTypeId = SymbolDependencyExtractor.GetTypeId(type);

        if (entryPointMethod is not null && SymbolEqualityComparer.Default.Equals(entryPointMethod.ContainingType, type))
        {
            metadata[MetadataKeys.IsEntryPointMain] = "true";
        }
        if (minimalApiHandlers.Contains(typeId) || minimalApiHandlers.Contains(rawTypeId))
        {
            metadata[MetadataKeys.IsMinimalApiHandler] = "true";
        }
        if (uiEntryPoints.Contains(typeId) || uiEntryPoints.Contains(rawTypeId))
        {
            metadata[MetadataKeys.IsUiEntryPoint] = "true";
        }
        if (xamlClasses.Contains(typeId) || xamlClasses.Contains(rawTypeId))
        {
            metadata[MetadataKeys.IsXamlClass] = "true";
        }
        if (razorComponents.Contains(typeId) || razorComponents.Contains(rawTypeId))
        {
            metadata[MetadataKeys.IsRazorComponent] = "true";
        }
        if (allDiWiringServicesByRegistrar.TryGetValue(typeId, out var wiringServices) ||
            allDiWiringServicesByRegistrar.TryGetValue(rawTypeId, out wiringServices))
        {
            metadata[MetadataKeys.DiWiringServices] = string.Join(";", wiringServices);
        }
    }

    private static void AppendProjectClassificationMetadata(
        Dictionary<string, string> metadata,
        INamedTypeSymbol type,
        bool isTestProject,
        bool isTestSupportProject,
        bool isReusableLibrary)
    {
        if (isTestProject) metadata[MetadataKeys.IsTestProject] = "true";
        if (isTestSupportProject) metadata[MetadataKeys.IsTestSupportProject] = "true";
        if (isReusableLibrary) metadata[MetadataKeys.IsReusableLibrary] = "true";
        if (GeneratedCodeClassifier.IsMigrationOrSnapshotType(type)) metadata[MetadataKeys.IsMigration] = "true";
        if (GeneratedCodeClassifier.IsDbContextType(type)) metadata[MetadataKeys.IsDbContext] = "true";
        if (GeneratedCodeClassifier.IsJsonSerializerContextType(type)) metadata[MetadataKeys.IsJsonSerializerContext] = "true";
        if (GeneratedCodeClassifier.HasAnyGeneratedPart(type)) metadata[MetadataKeys.HasGeneratedParts] = "true";
    }

    private static void AppendGeneratedTypeMetadata(
        Dictionary<string, string> metadata,
        INamedTypeSymbol type,
        bool isSyntheticTopLevel)
    {
        if (isSyntheticTopLevel)
        {
            metadata[MetadataKeys.IsSynthetic] = "true";
            metadata[MetadataKeys.SyntheticKind] = "compilationUnit";
        }
        if (RoslynSymbolMetadataHelper.IsDataContainerType(type))
        {
            metadata[MetadataKeys.IsDataType] = "true";
        }
    }

    private static void ExtractTypeMethods(
        INamedTypeSymbol type,
        string typeId,
        string fullName,
        string ns,
        string projectName,
        string outputKind,
        bool isReusableLibrary,
        bool isSyntheticTopLevel,
        IMethodSymbol? entryPointMethod,
        SourceLocation? primaryLocation,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        HashSet<string> minimalApiHandlers,
        Dictionary<string, HashSet<string>> xamlEventHandlers,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget,
        HashSet<string>? collidingTypeIds,
        Dictionary<string, string>? projectNameByAssemblyName,
        bool hasUserDefinedConversions)
    {
        var (interfaceImplMethods, externalInterfaceImplMethods) =
            RoslynSymbolMetadataHelper.CollectInterfaceImplementationContracts(type, knownTypeIds, projectNameByAssemblyName);
        var debuggerDisplayMethods = SymbolDependencyExtractor.CollectDebuggerDisplayMethodNames(type);

        foreach (var method in RoslynSymbolMetadataHelper.CollectProjectMethods(type, entryPointMethod))
        {
            var impl = SymbolDependencyExtractor.ResolveImplementation(method);
            var isDelegateInvoke = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
                                   SymbolEqualityComparer.Default.Equals(type.DelegateInvokeMethod, impl);
            if (!ShouldEmitMethod(impl, isDelegateInvoke, options.IncludeGeneratedCode))
            {
                continue;
            }

            var rawMethodId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(impl, projectName);
            var methodId = GetScopedMemberId(rawMethodId, fullName, projectName, collidingTypeIds);
            var (mLines, mCc, mCog) = isDelegateInvoke
                ? (1, 1, 0)
                : SymbolDependencyExtractor.ComputeMethodSyntaxStats(
                    impl, options.IncludeGeneratedCode || RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl), getSemanticModel);
            var methodMeta = BuildMethodMetadata(
                impl, methodId, typeId, fullName, projectName, outputKind, isReusableLibrary, isDelegateInvoke,
                entryPointMethod, minimalApiHandlers, xamlEventHandlers, calledFromMemberBodyByTarget, type,
                interfaceImplMethods, externalInterfaceImplMethods, debuggerDisplayMethods, knownTypeIds,
                knownMethodIds, edgeAggregator, projectNameByAssemblyName);
            var methodLocation = ResolveMethodLocation(isSyntheticTopLevel, impl, type, primaryLocation, rootDir, options.IncludeGeneratedCode);

            nodes.Add(new CodeNode
            {
                Id = methodId,
                Name = impl.MethodKind == MethodKind.StaticConstructor ? ".cctor" : impl.Name,
                FullName = methodId,
                Kind = NodeKind.Method,
                ProjectName = projectName,
                Namespace = ns,
                Accessibility = RoslynSymbolMetadataHelper.MapAccessibility(impl.DeclaredAccessibility),
                IsAbstract = impl.IsAbstract,
                IsStatic = impl.IsStatic,
                Location = methodLocation,
                LineCount = mLines,
                CyclomaticComplexity = mCc,
                ConstructorParameterCount = impl.MethodKind == MethodKind.Constructor ? impl.Parameters.Length : 0,
                Metadata = methodMeta,
                CognitiveComplexity = mCog,
                ContainingTypeId = typeId
            });

            SymbolDependencyExtractor.ExtractMethodDependencies(
                impl, methodId, knownMethodIds, rootDir, getSemanticModel, edgeAggregator, projectNameByAssemblyName, hasUserDefinedConversions);
        }
    }

    private static bool ShouldEmitMethod(IMethodSymbol impl, bool isDelegateInvoke, bool includeGenerated)
    {
        if (includeGenerated || isDelegateInvoke)
        {
            return true;
        }
        if (impl.DeclaringSyntaxReferences.Length == 0)
        {
            return true;
        }
        if (!impl.DeclaringSyntaxReferences.All(r => GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree)))
        {
            return true;
        }
        return RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl);
    }

    private static SourceLocation? ResolveMethodLocation(
        bool isSyntheticTopLevel,
        IMethodSymbol impl,
        INamedTypeSymbol type,
        SourceLocation? primaryLocation,
        string rootDir,
        bool includeGenerated)
    {
        if (isSyntheticTopLevel && impl.Name == "<Main>$")
        {
            return RoslynSymbolMetadataHelper.GetTopLevelMainLocation(type, rootDir, includeGenerated) ?? primaryLocation;
        }
        return SymbolDependencyExtractor.GetPrimaryLocation(
            impl, rootDir, includeGenerated || RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl)) ?? primaryLocation;
    }

    private static Dictionary<string, string> BuildMethodMetadata(
        IMethodSymbol impl,
        string methodId,
        string typeId,
        string fullName,
        string projectName,
        string outputKind,
        bool isReusableLibrary,
        bool isDelegateInvoke,
        IMethodSymbol? entryPointMethod,
        HashSet<string> minimalApiHandlers,
        Dictionary<string, HashSet<string>> xamlEventHandlers,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget,
        INamedTypeSymbol type,
        HashSet<ISymbol> interfaceImplMethods,
        HashSet<ISymbol> externalInterfaceImplMethods,
        HashSet<string> debuggerDisplayMethods,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectNameByAssemblyName)
    {
        var methodMeta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.ContainingType] = typeId,
            [MetadataKeys.MethodKind] = impl.MethodKind.ToString(),
            [MetadataKeys.OutputKind] = outputKind
        };
        if (impl.MethodKind is not (MethodKind.Constructor or MethodKind.StaticConstructor))
        {
            methodMeta[MetadataKeys.ReturnType] = SymbolDependencyExtractor.FormatTypeDisplay(impl.ReturnType);
        }
        if (isReusableLibrary) methodMeta[MetadataKeys.IsReusableLibrary] = "true";
        if (isDelegateInvoke)
        {
            methodMeta[MetadataKeys.IsDelegateInvoke] = "true";
        }
        if (debuggerDisplayMethods.Contains(impl.Name))
        {
            methodMeta[MetadataKeys.ReferencedByDebuggerDisplay] = "true";
        }

        var mAttrs = RoslynSymbolMetadataHelper.FormatAttributes(impl);
        if (!string.IsNullOrEmpty(mAttrs)) methodMeta[MetadataKeys.Attributes] = mAttrs;

        if (entryPointMethod is not null && SymbolEqualityComparer.Default.Equals(entryPointMethod, impl))
        {
            methodMeta[MetadataKeys.IsEntryPointMain] = "true";
        }

        var implementsExternalContract = LinkOverrideChain(
            methodMeta, impl, methodId, knownTypeIds, knownMethodIds, edgeAggregator, projectNameByAssemblyName);
        if (ApplyInterfaceMetadata(
            methodMeta, impl, interfaceImplMethods, externalInterfaceImplMethods, knownTypeIds, projectNameByAssemblyName))
        {
            implementsExternalContract = true;
        }
        if (methodMeta.ContainsKey(MetadataKeys.IsOverride) || methodMeta.ContainsKey(MetadataKeys.ImplementsInterface))
        {
            methodMeta[MetadataKeys.ImplementsExternalContract] = implementsExternalContract ? "true" : "false";
        }

        AppendMinimalApiHandlerMetadata(methodMeta, impl, methodId, minimalApiHandlers);
        if (IsXamlEventHandler(impl, typeId, fullName, type, xamlEventHandlers))
        {
            methodMeta[MetadataKeys.IsXamlEventHandler] = "true";
        }
        AppendConstructorKindMetadata(methodMeta, impl);
        AppendMemberBodyCallerMetadata(methodMeta, impl, methodId, typeId, calledFromMemberBodyByTarget);
        return methodMeta;
    }

    private static bool LinkOverrideChain(
        Dictionary<string, string> methodMeta,
        IMethodSymbol impl,
        string methodId,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        Dictionary<string, string>? projectNameByAssemblyName)
    {
        if (!impl.IsOverride)
        {
            return false;
        }
        methodMeta[MetadataKeys.IsOverride] = "true";
        var implementsExternalContract = false;
        // Link override -> base virtual/abstract method so live overrides keep base virtual methods reachable in method-scope dead code
        for (var baseMethod = impl.OverriddenMethod; baseMethod is not null; baseMethod = baseMethod.OverriddenMethod)
        {
            var baseMethodId = SymbolDependencyExtractor.ResolveKnownMethodId(baseMethod, knownMethodIds, projectNameByAssemblyName);
            if (baseMethodId is not null && !string.Equals(baseMethodId, methodId, StringComparison.Ordinal))
            {
                SymbolDependencyExtractor.AddEdge(edgeAggregator, methodId, baseMethodId, DependencyKind.Inherits, null);
            }
            if (baseMethod.ContainingType is { } baseContainingType &&
                !RoslynSymbolMetadataHelper.IsInSolutionType(baseContainingType, knownTypeIds, projectNameByAssemblyName))
            {
                implementsExternalContract = true;
            }
        }
        return implementsExternalContract;
    }

    private static bool ApplyInterfaceMetadata(
        Dictionary<string, string> methodMeta,
        IMethodSymbol impl,
        HashSet<ISymbol> interfaceImplMethods,
        HashSet<ISymbol> externalInterfaceImplMethods,
        HashSet<string> knownTypeIds,
        Dictionary<string, string>? projectNameByAssemblyName)
    {
        if (impl.ExplicitInterfaceImplementations.Length == 0 && !interfaceImplMethods.Contains(impl))
        {
            return false;
        }
        methodMeta[MetadataKeys.ImplementsInterface] = "true";
        if (externalInterfaceImplMethods.Contains(impl))
        {
            return true;
        }
        return impl.ExplicitInterfaceImplementations.Any(e =>
            e.ContainingType is { } ect &&
            !RoslynSymbolMetadataHelper.IsInSolutionType(ect, knownTypeIds, projectNameByAssemblyName));
    }

    private static void AppendMinimalApiHandlerMetadata(
        Dictionary<string, string> methodMeta,
        IMethodSymbol impl,
        string methodId,
        HashSet<string> minimalApiHandlers)
    {
        if (minimalApiHandlers.Contains(methodId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetMethodId(impl)))
        {
            methodMeta[MetadataKeys.IsMinimalApiHandler] = "true";
        }
    }

    private static bool IsXamlEventHandler(
        IMethodSymbol impl,
        string typeId,
        string fullName,
        INamedTypeSymbol type,
        Dictionary<string, HashSet<string>> xamlEventHandlers)
    {
        if (impl.MethodKind != MethodKind.Ordinary)
        {
            return false;
        }
        var isGetterOrSetterName = impl.Name.StartsWith("Set", StringComparison.Ordinal) ||
                                   impl.Name.StartsWith("Get", StringComparison.Ordinal);
        if (impl.IsStatic && !isGetterOrSetterName)
        {
            return false;
        }
        return XamlHandlerNamesContain(xamlEventHandlers, typeId, impl.Name) ||
               XamlHandlerNamesContain(xamlEventHandlers, fullName, impl.Name) ||
               XamlHandlerNamesContain(xamlEventHandlers, SymbolDependencyExtractor.GetTypeId(type), impl.Name);
    }

    private static bool XamlHandlerNamesContain(
        Dictionary<string, HashSet<string>> xamlEventHandlers,
        string typeKey,
        string methodName) =>
        xamlEventHandlers.TryGetValue(typeKey, out var handlers) && handlers.Contains(methodName);

    private static void AppendConstructorKindMetadata(Dictionary<string, string> methodMeta, IMethodSymbol impl)
    {
        if (impl.MethodKind != MethodKind.Constructor)
        {
            return;
        }
        if (impl.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax))
        {
            methodMeta[MetadataKeys.IsPrimaryConstructor] = "true";
            return;
        }
        if (impl.Parameters.Length != 0)
        {
            return;
        }
        if (impl.DeclaringSyntaxReferences.Any(r =>
                r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Body.Statements.Count: 0, ExpressionBody: null }))
        {
            methodMeta[MetadataKeys.IsEmptyConstructor] = "true";
        }
    }

    private static void AppendMemberBodyCallerMetadata(
        Dictionary<string, string> methodMeta,
        IMethodSymbol impl,
        string methodId,
        string typeId,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget)
    {
        if (!calledFromMemberBodyByTarget.TryGetValue(methodId, out var callerTypes) &&
            !calledFromMemberBodyByTarget.TryGetValue(SymbolDependencyExtractor.GetMethodId(impl), out callerTypes))
        {
            return;
        }
        methodMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", callerTypes);
        if (callerTypes.Contains(typeId))
        {
            methodMeta[MetadataKeys.CalledFromMemberBody] = "true";
        }
    }

    private static void ExtractTopLevelLocalFunctions(
        INamedTypeSymbol type,
        string typeId,
        string fullName,
        string ns,
        string projectName,
        string outputKind,
        bool isReusableLibrary,
        SourceLocation? primaryLocation,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownMethodIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        HashSet<string> minimalApiHandlers,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget,
        HashSet<string>? collidingTypeIds,
        Dictionary<string, string>? projectNameByAssemblyName,
        bool hasUserDefinedConversions)
    {
        foreach (var (lfSyntax, lfSymbol, semModel) in
                 RoslynSymbolMetadataHelper.CollectTopLevelLocalFunctions(type, getSemanticModel, options.IncludeGeneratedCode))
        {
            var rawLfId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(lfSymbol, projectName);
            var lfMethodId = GetScopedMemberId(rawLfId, fullName, projectName, collidingTypeIds);
            var lfSpan = lfSyntax.GetLocation().GetLineSpan();
            var lfLines = Math.Max(1, lfSpan.EndLinePosition.Line - lfSpan.StartLinePosition.Line + 1);
            var lfCc = CyclomaticComplexityWalker.Calculate(lfSyntax);
            var lfCog = CognitiveComplexityWalker.Calculate(lfSyntax, lfSymbol.Name, lfSymbol.Parameters.Length, semModel, lfSymbol);
            var lfMeta = BuildLocalFunctionMetadata(
                lfSymbol, typeId, outputKind, isReusableLibrary, lfMethodId, minimalApiHandlers, calledFromMemberBodyByTarget);

            nodes.Add(new CodeNode
            {
                Id = lfMethodId,
                Name = lfSymbol.Name,
                FullName = lfMethodId,
                Kind = NodeKind.Method,
                ProjectName = projectName,
                Namespace = ns,
                Accessibility = AccessibilityKind.Private,
                IsAbstract = false,
                IsStatic = lfSymbol.IsStatic,
                Location = SymbolDependencyExtractor.ToSourceLocation(lfSyntax.GetLocation(), rootDir) ?? primaryLocation,
                LineCount = lfLines,
                CyclomaticComplexity = lfCc,
                ConstructorParameterCount = 0,
                Metadata = lfMeta,
                CognitiveComplexity = lfCog,
                ContainingTypeId = typeId
            });

            SymbolDependencyExtractor.ExtractLocalFunctionDependencies(
                lfSyntax, lfMethodId, knownMethodIds, rootDir, semModel, edgeAggregator, projectNameByAssemblyName, hasUserDefinedConversions);
        }
    }

    private static Dictionary<string, string> BuildLocalFunctionMetadata(
        IMethodSymbol lfSymbol,
        string typeId,
        string outputKind,
        bool isReusableLibrary,
        string lfMethodId,
        HashSet<string> minimalApiHandlers,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget)
    {
        var lfMeta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.ContainingType] = typeId,
            [MetadataKeys.MethodKind] = "LocalFunction",
            [MetadataKeys.OutputKind] = outputKind
        };
        if (isReusableLibrary) lfMeta[MetadataKeys.IsReusableLibrary] = "true";
        var lfAttrs = RoslynSymbolMetadataHelper.FormatAttributes(lfSymbol);
        if (!string.IsNullOrEmpty(lfAttrs)) lfMeta[MetadataKeys.Attributes] = lfAttrs;
        if (minimalApiHandlers.Contains(lfMethodId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetMethodId(lfSymbol)))
        {
            lfMeta[MetadataKeys.IsMinimalApiHandler] = "true";
        }
        if (calledFromMemberBodyByTarget.TryGetValue(lfMethodId, out var lfCallers) ||
            calledFromMemberBodyByTarget.TryGetValue(SymbolDependencyExtractor.GetMethodId(lfSymbol), out lfCallers))
        {
            lfMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", lfCallers);
            if (lfCallers.Contains(typeId))
            {
                lfMeta[MetadataKeys.CalledFromMemberBody] = "true";
            }
        }
        return lfMeta;
    }
}

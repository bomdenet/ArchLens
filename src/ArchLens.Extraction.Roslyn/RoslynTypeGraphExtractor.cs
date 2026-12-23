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

        static void AddTagHelper(Dictionary<string, List<string>> map, string key, string typeId)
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

        foreach (var (selected, _, types, _) in compiledProjects)
        {
            foreach (var type in types)
            {
                var rawId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, selected.NormalizedName);
                var typeId = collidingTypeIds.Contains(rawId) ? $"{selected.NormalizedName}::{rawId}" : rawId;
                var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
                    ? type.ContainingNamespace.ToDisplayString()
                    : null;

                // Collect static extension methods (classic `this` + C# 14 extension blocks) for .cshtml @Html.<Ext>(...) resolution
                if (type.IsStatic || type.MightContainExtensionMethods)
                {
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

                // Collect ASP.NET Core TagHelper types ([HtmlTargetElement] or TagHelper/ITagHelper hierarchy)
                var isTagHelper = false;
                for (var b = type.BaseType; b is not null && b.SpecialType == SpecialType.None; b = b.BaseType)
                {
                    if (b.Name == "TagHelper" || b.Name.EndsWith("TagHelper", StringComparison.Ordinal))
                    {
                        isTagHelper = true;
                        break;
                    }
                }
                if (!isTagHelper && type.AllInterfaces.Any(i => i.Name == "ITagHelper"))
                {
                    isTagHelper = true;
                }

                var hasExplicitTargetElement = false;
                foreach (var attr in type.GetAttributes())
                {
                    if (attr.AttributeClass?.Name is not ("HtmlTargetElementAttribute" or "HtmlTargetElement"))
                    {
                        continue;
                    }
                    isTagHelper = true;
                    hasExplicitTargetElement = true;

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

                if (isTagHelper && !hasExplicitTargetElement && !type.IsAbstract)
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
            }
        }

        return (staticExtOwners, tagHelpersByTag, tagHelpersByAttr);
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
        var typeId = collidingTypeIds is not null && collidingTypeIds.Contains(fullName)
            ? $"{projectName}::{fullName}"
            : fullName;
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
            ? type.ContainingNamespace.ToDisplayString()
            : (isSyntheticTopLevel ? projectName : "(global)");

        if (namespacesSeen.Add(ns))
        {
            nodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(ns, projectName));
        }

        var primaryLocation = isSyntheticTopLevel
            ? RoslynSymbolMetadataHelper.GetTopLevelProgramLocation(type, rootDir, options.IncludeGeneratedCode) ??
              SymbolDependencyExtractor.GetPrimaryLocation(type, rootDir, options.IncludeGeneratedCode)
            : SymbolDependencyExtractor.GetPrimaryLocation(type, rootDir, options.IncludeGeneratedCode);
        var typeIsColliding = collidingTypeIds?.Contains(fullName) == true;
        var syntaxStats = SymbolDependencyExtractor.ComputeTypeSyntaxStatsDetailed(
            type,
            options.IncludeGeneratedCode,
            getSemanticModel,
            rootDir: rootDir,
            typeId: typeId,
            formatMethodId: sym =>
            {
                var rawMethodId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(sym, projectName);
                return typeIsColliding ? $"{projectName}::{rawMethodId}" : rawMethodId;
            });
        var lineCount = syntaxStats.LineCount;
        var totalComplexity = syntaxStats.TotalCyclomatic;
        var maxMethodComplexity = syntaxStats.MaxMethodCyclomatic;
        var totalCognitive = syntaxStats.TotalCognitive;
        var maxMethodCognitive = syntaxStats.MaxMethodCognitive;
        var (lcom4, lcom4Clusters) = Lcom4Calculator.CalculateWithClusters(type, getSemanticModel, options.IncludeGeneratedCode);

        var maxCtorParams = type.InstanceConstructors
            .Where(c => !c.IsImplicitlyDeclared)
            .Select(c => c.Parameters.Length)
            .DefaultIfEmpty(0)
            .Max();

        // Exclude property/indexer/event accessor methods (AssociatedSymbol != null) so properties aren't counted 3x.
        var memberCount = SymbolDependencyExtractor.GetEffectiveMembers(type)
            .Count(m => !m.IsImplicitlyDeclared &&
                        m.Kind is SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event &&
                        m is not IMethodSymbol { AssociatedSymbol: not null });

        var typeMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.MaxMethodComplexity] = maxMethodComplexity.ToString(),
            [MetadataKeys.MaxMethodCognitiveComplexity] = maxMethodCognitive.ToString(),
            [MetadataKeys.OutputKind] = outputKind
        };
        if (!string.IsNullOrEmpty(syntaxStats.PeakComplexityMethod))
        {
            typeMetadata[MetadataKeys.PeakComplexityMethod] = syntaxStats.PeakComplexityMethod;
        }
        if (!string.IsNullOrEmpty(syntaxStats.PeakCognitiveMethod))
        {
            typeMetadata[MetadataKeys.PeakCognitiveMethod] = syntaxStats.PeakCognitiveMethod;
        }
        if (syntaxStats.TopMethods.Count > 0)
        {
            typeMetadata[MetadataKeys.TopMethods] = JsonSerializer.Serialize(syntaxStats.TopMethods);
        }
        if (lcom4 >= 2 && lcom4Clusters.Count >= 2)
        {
            typeMetadata[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(lcom4Clusters);
        }

        var attrs = RoslynSymbolMetadataHelper.FormatAttributes(type);
        if (!string.IsNullOrEmpty(attrs)) typeMetadata[MetadataKeys.Attributes] = attrs;

        var baseTypes = RoslynSymbolMetadataHelper.FormatBaseTypesAndInterfaces(type);
        if (!string.IsNullOrEmpty(baseTypes)) typeMetadata[MetadataKeys.BaseTypes] = baseTypes;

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
            typeMetadata[MetadataKeys.DeclarationSpans] = string.Join(";", declSpans);
        }

        // Always record ctorParamTypes (even empty "") for concrete classes/structs so DI analysis
        // does not fall back to regular method Parameter edges on parameterless Singletons!
        if (!type.IsAbstract && !type.IsStatic &&
            type.TypeKind is Microsoft.CodeAnalysis.TypeKind.Class or Microsoft.CodeAnalysis.TypeKind.Struct)
        {
            var (chosenCtorParams, allCtorParamSets, activatorCtorParams) = RoslynSymbolMetadataHelper.FormatDiConstructorParamTypes(type);
            typeMetadata[MetadataKeys.CtorParamTypes] = chosenCtorParams;
            if (allCtorParamSets is not null)
            {
                typeMetadata[MetadataKeys.CtorParamSets] = allCtorParamSets;
            }
            if (activatorCtorParams is not null)
            {
                typeMetadata[MetadataKeys.ActivatorCtorParamTypes] = activatorCtorParams;
            }
        }

        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.TestMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasTestMethods] = "true";
        }

        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.BenchmarkMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasBenchmarkMethods] = "true";
        }

        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.EndpointMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasEndpointMethods] = "true";
        }

        if (RoslynSymbolMetadataHelper.HasMethodWithAnyAttribute(type, RoslynSymbolMetadataHelper.RuntimeEntryMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasRuntimeEntryMethods] = "true";
        }

        if (entryPointMethod is not null && SymbolEqualityComparer.Default.Equals(entryPointMethod.ContainingType, type))
        {
            typeMetadata[MetadataKeys.IsEntryPointMain] = "true";
        }

        if (minimalApiHandlers.Contains(typeId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsMinimalApiHandler] = "true";
        }

        if (uiEntryPoints.Contains(typeId) || uiEntryPoints.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsUiEntryPoint] = "true";
        }

        if (xamlClasses.Contains(typeId) || xamlClasses.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsXamlClass] = "true";
        }

        if (razorComponents.Contains(typeId) || razorComponents.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsRazorComponent] = "true";
        }

        if (allDiWiringServicesByRegistrar.TryGetValue(typeId, out var wiringServices) ||
            allDiWiringServicesByRegistrar.TryGetValue(SymbolDependencyExtractor.GetTypeId(type), out wiringServices))
        {
            typeMetadata[MetadataKeys.DiWiringServices] = string.Join(";", wiringServices);
        }

        if (isTestProject) typeMetadata[MetadataKeys.IsTestProject] = "true";
        if (isTestSupportProject) typeMetadata[MetadataKeys.IsTestSupportProject] = "true";
        if (isReusableLibrary) typeMetadata[MetadataKeys.IsReusableLibrary] = "true";
        if (GeneratedCodeClassifier.IsMigrationOrSnapshotType(type)) typeMetadata[MetadataKeys.IsMigration] = "true";
        if (GeneratedCodeClassifier.IsDbContextType(type)) typeMetadata[MetadataKeys.IsDbContext] = "true";
        if (GeneratedCodeClassifier.IsJsonSerializerContextType(type)) typeMetadata[MetadataKeys.IsJsonSerializerContext] = "true";
        if (GeneratedCodeClassifier.HasAnyGeneratedPart(type)) typeMetadata[MetadataKeys.HasGeneratedParts] = "true";

        if (isSyntheticTopLevel)
        {
            typeMetadata[MetadataKeys.IsSynthetic] = "true";
            typeMetadata[MetadataKeys.SyntheticKind] = "compilationUnit";
        }

        if (RoslynSymbolMetadataHelper.IsDataContainerType(type))
        {
            typeMetadata[MetadataKeys.IsDataType] = "true";
        }

        string? containingTypeId = null;
        if (type.ContainingType is not null)
        {
            var rawOuterId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type.ContainingType, projectName);
            containingTypeId = collidingTypeIds?.Contains(rawOuterId) == true
                ? $"{projectName}::{rawOuterId}"
                : rawOuterId;
        }

        nodes.Add(new CodeNode(
            Id: typeId,
            Name: type.Name,
            FullName: fullName,
            Kind: NodeKind.Type,
            ProjectName: projectName,
            Namespace: ns,
            TypeKind: RoslynSymbolMetadataHelper.MapTypeKind(type),
            Accessibility: RoslynSymbolMetadataHelper.MapAccessibility(type.DeclaredAccessibility),
            IsAbstract: type.IsAbstract || type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Interface,
            IsStatic: type.IsStatic,
            Location: primaryLocation,
            LineCount: lineCount,
            CyclomaticComplexity: totalComplexity,
            ConstructorParameterCount: maxCtorParams,
            MemberCount: memberCount,
            Metadata: typeMetadata,
            CognitiveComplexity: totalCognitive,
            Lcom4: lcom4,
            ContainingTypeId: containingTypeId));

        SymbolDependencyExtractor.ExtractTypeDependencies(
            type, typeId, knownTypeIds, rootDir, getSemanticModel, edgeAggregator, options.IncludeGeneratedCode, projectNameByAssemblyName, hasUserDefinedConversions);

        if (options.IncludeMethods)
        {
            var (interfaceImplMethods, externalInterfaceImplMethods) = RoslynSymbolMetadataHelper.CollectInterfaceImplementationContracts(type, knownTypeIds, projectNameByAssemblyName);
            var debuggerDisplayMethods = SymbolDependencyExtractor.CollectDebuggerDisplayMethodNames(type);

            foreach (var method in RoslynSymbolMetadataHelper.CollectProjectMethods(type, entryPointMethod))
            {
                var impl = SymbolDependencyExtractor.ResolveImplementation(method);
                var isDelegateInvoke = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
                                       SymbolEqualityComparer.Default.Equals(type.DelegateInvokeMethod, impl);
                if (!options.IncludeGeneratedCode &&
                    !isDelegateInvoke &&
                    impl.DeclaringSyntaxReferences.Length > 0 &&
                    impl.DeclaringSyntaxReferences.All(r => GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree)) &&
                    !RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl))
                {
                    continue;
                }

                var rawMethodId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(impl, projectName);
                var methodId = collidingTypeIds?.Contains(fullName) == true ? $"{projectName}::{rawMethodId}" : rawMethodId;
                var (mLines, mCc, mCog) = isDelegateInvoke
                    ? (1, 1, 0)
                    : SymbolDependencyExtractor.ComputeMethodSyntaxStats(impl, options.IncludeGeneratedCode || RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl), getSemanticModel);
                var methodMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MetadataKeys.ContainingType] = typeId,
                    [MetadataKeys.MethodKind] = impl.MethodKind.ToString(),
                    [MetadataKeys.OutputKind] = outputKind
                };
                if (isReusableLibrary) methodMeta[MetadataKeys.IsReusableLibrary] = "true";
                if (isDelegateInvoke)
                {
                    methodMeta["isDelegateInvoke"] = "true";
                }
                if (debuggerDisplayMethods.Contains(impl.Name))
                {
                    methodMeta["referencedByDebuggerDisplay"] = "true";
                }

                var mAttrs = RoslynSymbolMetadataHelper.FormatAttributes(impl);
                if (!string.IsNullOrEmpty(mAttrs)) methodMeta[MetadataKeys.Attributes] = mAttrs;

                if (entryPointMethod is not null && SymbolEqualityComparer.Default.Equals(entryPointMethod, impl))
                {
                    methodMeta[MetadataKeys.IsEntryPointMain] = "true";
                }

                var implementsExternalContract = false;
                if (impl.IsOverride)
                {
                    methodMeta[MetadataKeys.IsOverride] = "true";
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
                }

                if (impl.ExplicitInterfaceImplementations.Length > 0 || interfaceImplMethods.Contains(impl))
                {
                    methodMeta[MetadataKeys.ImplementsInterface] = "true";
                    if (externalInterfaceImplMethods.Contains(impl) ||
                        impl.ExplicitInterfaceImplementations.Any(e => e.ContainingType is { } ect && !RoslynSymbolMetadataHelper.IsInSolutionType(ect, knownTypeIds, projectNameByAssemblyName)))
                    {
                        implementsExternalContract = true;
                    }
                }

                if (methodMeta.ContainsKey(MetadataKeys.IsOverride) || methodMeta.ContainsKey(MetadataKeys.ImplementsInterface))
                {
                    methodMeta[MetadataKeys.ImplementsExternalContract] = implementsExternalContract ? "true" : "false";
                }

                if (minimalApiHandlers.Contains(methodId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetMethodId(impl)))
                {
                    methodMeta[MetadataKeys.IsMinimalApiHandler] = "true";
                }

                if (impl.MethodKind == MethodKind.Ordinary &&
                    (!impl.IsStatic || impl.Name.StartsWith("Set", StringComparison.Ordinal) || impl.Name.StartsWith("Get", StringComparison.Ordinal)) &&
                    ((xamlEventHandlers.TryGetValue(typeId, out var xamlHandlers) && xamlHandlers.Contains(impl.Name)) ||
                     (xamlEventHandlers.TryGetValue(fullName, out var fullXamlHandlers) && fullXamlHandlers.Contains(impl.Name)) ||
                     (xamlEventHandlers.TryGetValue(SymbolDependencyExtractor.GetTypeId(type), out var rawXamlHandlers) && rawXamlHandlers.Contains(impl.Name))))
                {
                    methodMeta[MetadataKeys.IsXamlEventHandler] = "true";
                }

                if (impl.MethodKind == MethodKind.Constructor)
                {
                    if (impl.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax))
                    {
                        methodMeta["isPrimaryConstructor"] = "true";
                    }
                    else if (impl.Parameters.Length == 0 &&
                             impl.DeclaringSyntaxReferences.Any(r =>
                                 r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Body.Statements.Count: 0, ExpressionBody: null }))
                    {
                        methodMeta["isEmptyConstructor"] = "true";
                    }
                }

                if (calledFromMemberBodyByTarget.TryGetValue(methodId, out var callerTypes) ||
                    calledFromMemberBodyByTarget.TryGetValue(SymbolDependencyExtractor.GetMethodId(impl), out callerTypes))
                {
                    methodMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", callerTypes);
                    if (callerTypes.Contains(typeId))
                    {
                        methodMeta[MetadataKeys.CalledFromMemberBody] = "true";
                    }
                }

                var methodLocation = isSyntheticTopLevel && impl.Name == "<Main>$"
                    ? RoslynSymbolMetadataHelper.GetTopLevelMainLocation(type, rootDir, options.IncludeGeneratedCode) ?? primaryLocation
                    : SymbolDependencyExtractor.GetPrimaryLocation(impl, rootDir, options.IncludeGeneratedCode || RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl)) ?? primaryLocation;

                nodes.Add(new CodeNode(
                    Id: methodId,
                    Name: impl.MethodKind == MethodKind.StaticConstructor ? ".cctor" : impl.Name,
                    FullName: methodId,
                    Kind: NodeKind.Method,
                    ProjectName: projectName,
                    Namespace: ns,
                    Accessibility: RoslynSymbolMetadataHelper.MapAccessibility(impl.DeclaredAccessibility),
                    IsAbstract: impl.IsAbstract,
                    IsStatic: impl.IsStatic,
                    Location: methodLocation,
                    LineCount: mLines,
                    CyclomaticComplexity: mCc,
                    ConstructorParameterCount: impl.MethodKind == MethodKind.Constructor ? impl.Parameters.Length : 0,
                    Metadata: methodMeta,
                    CognitiveComplexity: mCog,
                    ContainingTypeId: typeId));

                SymbolDependencyExtractor.ExtractMethodDependencies(
                    impl, methodId, knownMethodIds, rootDir, getSemanticModel, edgeAggregator, projectNameByAssemblyName, hasUserDefinedConversions);
            }

            if (isSyntheticTopLevel)
            {
                foreach (var (lfSyntax, lfSymbol, semModel) in RoslynSymbolMetadataHelper.CollectTopLevelLocalFunctions(type, getSemanticModel, options.IncludeGeneratedCode))
                {
                    var rawLfId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(lfSymbol, projectName);
                    var lfMethodId = collidingTypeIds?.Contains(fullName) == true ? $"{projectName}::{rawLfId}" : rawLfId;
                    var lfSpan = lfSyntax.GetLocation().GetLineSpan();
                    var lfLines = Math.Max(1, lfSpan.EndLinePosition.Line - lfSpan.StartLinePosition.Line + 1);
                    var lfCc = CyclomaticComplexityWalker.Calculate(lfSyntax);
                    var lfCog = CognitiveComplexityWalker.Calculate(lfSyntax, lfSymbol.Name, lfSymbol.Parameters.Length, semModel, lfSymbol);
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

                    nodes.Add(new CodeNode(
                        Id: lfMethodId,
                        Name: lfSymbol.Name,
                        FullName: lfMethodId,
                        Kind: NodeKind.Method,
                        ProjectName: projectName,
                        Namespace: ns,
                        Accessibility: AccessibilityKind.Private,
                        IsAbstract: false,
                        IsStatic: lfSymbol.IsStatic,
                        Location: SymbolDependencyExtractor.ToSourceLocation(lfSyntax.GetLocation(), rootDir) ?? primaryLocation,
                        LineCount: lfLines,
                        CyclomaticComplexity: lfCc,
                        ConstructorParameterCount: 0,
                        Metadata: lfMeta,
                        CognitiveComplexity: lfCog,
                        ContainingTypeId: typeId));

                    SymbolDependencyExtractor.ExtractLocalFunctionDependencies(
                        lfSyntax, lfMethodId, knownMethodIds, rootDir, semModel, edgeAggregator, projectNameByAssemblyName, hasUserDefinedConversions);
                }
            }
        }
    }

}

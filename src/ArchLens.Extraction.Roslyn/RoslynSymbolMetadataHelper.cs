using System.Text;
using System.Text.Json;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynSymbolMetadataHelper
{
    internal static List<(Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax Syntax, IMethodSymbol Symbol, SemanticModel SemanticModel)> CollectTopLevelLocalFunctions(
        INamedTypeSymbol type,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var results = new List<(Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax, IMethodSymbol, SemanticModel)>();
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }
            if (syntaxRef.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                continue;
            }
            var sm = getSemanticModel(syntaxRef.SyntaxTree);
            foreach (var gs in cu.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>())
            {
                if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs))
                {
                    continue;
                }
                if (gs.Statement is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax lf &&
                    sm.GetDeclaredSymbol(lf) is IMethodSymbol lfSymbol)
                {
                    results.Add((lf, lfSymbol, sm));
                }
            }
        }
        return results;
    }

    internal static SourceLocation? GetTopLevelProgramLocation(
        INamedTypeSymbol type,
        string rootDir,
        bool includeGenerated)
    {
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }
            if (syntaxRef.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                var firstGlobal = cu.Members
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>()
                    .FirstOrDefault(gs => includeGenerated || !GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs));
                if (firstGlobal is not null)
                {
                    return SymbolDependencyExtractor.ToSourceLocation(firstGlobal.GetLocation(), rootDir);
                }
            }
        }
        return null;
    }

    internal static SourceLocation? GetTopLevelMainLocation(
        INamedTypeSymbol type,
        string rootDir,
        bool includeGenerated)
    {
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }
            if (syntaxRef.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                var firstMainStmt = cu.Members
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>()
                    .FirstOrDefault(gs =>
                        gs.Statement is not Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax &&
                        (includeGenerated || !GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs)));
                if (firstMainStmt is not null)
                {
                    return SymbolDependencyExtractor.ToSourceLocation(firstMainStmt.GetLocation(), rootDir);
                }
            }
        }
        return GetTopLevelProgramLocation(type, rootDir, includeGenerated);
    }

    internal static bool IsAuthoredRazorCodeMethod(IMethodSymbol method)
    {
        if (method.MethodKind != MethodKind.Ordinary ||
            string.Equals(method.Name, "BuildRenderTree", StringComparison.Ordinal) ||
            method.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        if (!method.DeclaringSyntaxReferences.Any(r => GeneratedCodeClassifier.IsRazorGeneratedFilePath(r.SyntaxTree.FilePath)))
        {
            return false;
        }

        return method.Locations.Any(loc =>
        {
            if (!loc.IsInSource) return false;
            var mappedPath = loc.GetMappedLineSpan().Path;
            return !string.IsNullOrWhiteSpace(mappedPath) &&
                   (mappedPath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ||
                    mappedPath.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));
        });
    }

    internal static IEnumerable<IMethodSymbol> CollectProjectMethods(INamedTypeSymbol type, IMethodSymbol? entryPointMethod)
    {
        var list = SymbolDependencyExtractor.GetEffectiveMembers(type)
            .OfType<IMethodSymbol>()
            .Where(SymbolDependencyExtractor.IsTrackableMethod)
            .ToList();

        if (type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
            type.DelegateInvokeMethod is { } delegateInvoke &&
            !list.Contains(delegateInvoke, SymbolEqualityComparer.Default))
        {
            list.Add(delegateInvoke);
        }

        if (entryPointMethod is not null &&
            SymbolEqualityComparer.Default.Equals(entryPointMethod.ContainingType, type) &&
            entryPointMethod.DeclaringSyntaxReferences.Length > 0 &&
            !list.Contains(entryPointMethod, SymbolEqualityComparer.Default))
        {
            list.Add(entryPointMethod);
        }

        return list;
    }

    internal static (HashSet<ISymbol> AllImpls, HashSet<ISymbol> ExternalImpls) CollectInterfaceImplementationContracts(
        INamedTypeSymbol type,
        HashSet<string> knownTypeIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var allImpls = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var externalImpls = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var iface in type.AllInterfaces)
        {
            var isExternalIface = !IsInSolutionType(iface, knownTypeIds, projectNameByAssemblyName);
            foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
            {
                var impl = type.FindImplementationForInterfaceMember(member);
                if (impl is not null)
                {
                    allImpls.Add(impl);
                    if (isExternalIface)
                    {
                        externalImpls.Add(impl);
                    }
                }
            }
        }
        return (allImpls, externalImpls);
    }

    internal static bool IsInSolutionType(
        INamedTypeSymbol type,
        HashSet<string> knownTypeIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var rawId = SymbolDependencyExtractor.GetTypeId(type);
        if (knownTypeIds.Contains(rawId)) return true;
        var origId = SymbolDependencyExtractor.GetTypeId(type.OriginalDefinition);
        if (knownTypeIds.Contains(origId)) return true;

        if (projectNameByAssemblyName is not null &&
            type.OriginalDefinition.ContainingAssembly?.Name is { } asmName &&
            projectNameByAssemblyName.TryGetValue(asmName, out var projName))
        {
            if (knownTypeIds.Contains($"{projName}::{rawId}") ||
                knownTypeIds.Contains($"{projName}::{origId}"))
            {
                return true;
            }
        }

        return false;
    }

    internal static string FormatAttributes(ISymbol symbol)
    {
        var attrs = symbol.GetAttributes()
            .Select(a => a.AttributeClass?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal);
        return string.Join(",", attrs);
    }

    internal static readonly HashSet<string> RuntimeEntryMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ModuleInitializerAttribute", "ModuleInitializer",
        "UnmanagedCallersOnlyAttribute", "UnmanagedCallersOnly"
    };

    internal static readonly HashSet<string> TestMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "FactAttribute", "TheoryAttribute", "TestAttribute", "TestCaseAttribute",
        "TestCaseSourceAttribute", "TestMethodAttribute", "DataTestMethodAttribute"
    };

    internal static readonly HashSet<string> BenchmarkMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BenchmarkAttribute", "GlobalSetupAttribute", "GlobalCleanupAttribute",
        "IterationSetupAttribute", "IterationCleanupAttribute"
    };

    internal static readonly HashSet<string> EndpointMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HttpGetAttribute", "HttpPostAttribute", "HttpPutAttribute", "HttpDeleteAttribute",
        "HttpPatchAttribute", "HttpHeadAttribute", "HttpOptionsAttribute", "AcceptVerbsAttribute",
        "RouteAttribute", "McpServerToolAttribute", "McpServerPromptAttribute", "McpServerResourceAttribute"
    };

    internal static bool IsDataContainerType(INamedTypeSymbol type)
    {
        if (type.IsRecord)
        {
            return true;
        }

        if (type.IsStatic || type.IsAbstract ||
            type.TypeKind is not (Microsoft.CodeAnalysis.TypeKind.Class or Microsoft.CodeAnalysis.TypeKind.Struct))
        {
            return false;
        }

        var hasDataMembers = false;
        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared || member.IsStatic)
            {
                continue;
            }

            if (member is IPropertySymbol or IFieldSymbol)
            {
                hasDataMembers = true;
            }
            else if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation })
            {
                return false;
            }
        }

        return hasDataMembers;
    }

    internal static bool IsSynthesizedTopLevelProgram(INamedTypeSymbol type) =>
        type.ContainingNamespace.IsGlobalNamespace &&
        type.Name == "Program" &&
        (type.IsImplicitlyDeclared ||
         type.GetMembers("<Main>$").Length > 0 ||
         type.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax));

    internal static string GetCanonicalTypeNodeId(INamedTypeSymbol type, string projectName)
    {
        if (IsSynthesizedTopLevelProgram(type))
        {
            return $"{projectName}.Program";
        }
        return SymbolDependencyExtractor.GetTypeId(type);
    }

    internal static string GetCanonicalMethodNodeId(IMethodSymbol method, string projectName)
    {
        var raw = SymbolDependencyExtractor.GetMethodId(method);
        if (method.ContainingType is not null && IsSynthesizedTopLevelProgram(method.ContainingType))
        {
            return $"{projectName}.{raw}";
        }
        return raw;
    }

    internal static bool HasMethodWithAnyAttribute(INamedTypeSymbol type, HashSet<string> attrNames) =>
        type.GetMembers().OfType<IMethodSymbol>().Any(m =>
            m.GetAttributes().Any(a => a.AttributeClass?.Name is { } name && attrNames.Contains(name)));

    internal static string FormatBaseTypesAndInterfaces(INamedTypeSymbol type)
    {
        var list = new List<string>();
        for (var b = type.BaseType; b is not null && b.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); b = b.BaseType)
        {
            list.Add(SymbolDependencyExtractor.GetTypeId(b));
        }

        foreach (var iface in type.AllInterfaces)
        {
            list.Add(SymbolDependencyExtractor.GetTypeId(iface));
        }

        // Semicolon delimiter avoids splitting multi-parameter generic types like IHandler<TReq, TRes>
        return string.Join(";", list.Distinct(StringComparer.Ordinal));
    }

    internal static (string ChosenParams, string? AllCtorParamSets, string? ActivatorCtorParams) FormatDiConstructorParamTypes(INamedTypeSymbol type)
    {
        if (type.IsAbstract || type.IsStatic ||
            type.TypeKind is Microsoft.CodeAnalysis.TypeKind.Interface or Microsoft.CodeAnalysis.TypeKind.Enum or Microsoft.CodeAnalysis.TypeKind.Delegate)
        {
            return (string.Empty, null, null);
        }

        var ctors = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
            .ToList();
        if (ctors.Count == 0)
        {
            return (string.Empty, null, null);
        }

        static string FormatSingleCtor(IMethodSymbol ctor)
        {
            var paramTypeIds = new List<string>();
            foreach (var param in ctor.Parameters)
            {
                var serviceKey = TryGetFromKeyedServicesKey(param);
                CollectInjectedTypeIds(param.Type, paramTypeIds, isCollection: false, serviceKey, isOptional: param.HasExplicitDefaultValue);
            }
            return string.Join(";", paramTypeIds.Distinct(StringComparer.Ordinal));
        }

        var activatorCtor = ctors
            .Where(c => c.GetAttributes().Any(a => a.AttributeClass?.Name == "ActivatorUtilitiesConstructorAttribute"))
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault();
        var activatorParams = activatorCtor is not null ? FormatSingleCtor(activatorCtor) : null;

        var publicCtors = ctors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .OrderByDescending(c => c.Parameters.Length)
            .ToList();
        var orderedCandidates = publicCtors.Count > 0
            ? publicCtors
            : ctors.OrderByDescending(c => c.Parameters.Length).ToList();

        var formattedSets = orderedCandidates.Select(FormatSingleCtor).ToList();
        return (formattedSets[0], formattedSets.Count > 1 ? string.Join("||", formattedSets) : null, activatorParams);
    }

    internal static string? TryGetFromKeyedServicesKey(IParameterSymbol param)
    {
        foreach (var attr in param.GetAttributes())
        {
            var attrName = attr.AttributeClass?.Name;
            if (!string.Equals(attrName, "FromKeyedServicesAttribute", StringComparison.Ordinal) &&
                !string.Equals(attrName, "FromKeyedServices", StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length > 0)
            {
                var arg = attr.ConstructorArguments[0];
                if (arg.Kind != TypedConstantKind.Error)
                {
                    if (arg.IsNull)
                    {
                        return null;
                    }
                    return DiRegistrationExtractor.FormatServiceKeyConstant(arg.Value, arg.Type);
                }
            }

            if (attr.ApplicationSyntaxReference?.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax attrSyntax &&
                attrSyntax.ArgumentList?.Arguments.Count > 0)
            {
                var rawExpr = attrSyntax.ArgumentList.Arguments[0].Expression.ToString().Trim();
                if (rawExpr.Equals("null", StringComparison.Ordinal))
                {
                    return null;
                }
                if (rawExpr.Equals("KeyedService.AnyKey", StringComparison.Ordinal) ||
                    rawExpr.EndsWith(".KeyedService.AnyKey", StringComparison.Ordinal))
                {
                    return "<any-key>";
                }
                return rawExpr.Trim('"');
            }

            return "<keyed>";
        }

        return null;
    }

    internal static string EscapeServiceKey(string key) =>
        key.Replace("%", "%25", StringComparison.Ordinal)
           .Replace(";", "%3B", StringComparison.Ordinal)
           .Replace("|", "%7C", StringComparison.Ordinal);

    internal static void CollectInjectedTypeIds(ITypeSymbol type, List<string> target, bool isCollection, string? serviceKey, bool isOptional = false)
    {
        if (type is not INamedTypeSymbol named)
        {
            return;
        }

        if (named.IsGenericType && named.TypeArguments.Length == 1 && named.Name == "IEnumerable")
        {
            CollectInjectedTypeIds(named.TypeArguments[0], target, isCollection: true, serviceKey, isOptional);
            return;
        }

        var id = SymbolDependencyExtractor.GetConstructedTypeId(named);
        var core = serviceKey is not null ? $"key:{EscapeServiceKey(serviceKey)}|{id}" : id;
        var withCollection = isCollection ? $"many:{core}" : core;
        target.Add(isOptional ? $"opt:{withCollection}" : withCollection);
    }

    internal static void ApplyMethodSummaryMetadata(Dictionary<string, string> metadata, IReadOnlyList<MethodSummaryInfo> methods)
    {
        if (methods.Count == 0)
        {
            return;
        }

        var peakCc = methods
            .Where(m => m.CyclomaticComplexity > 0)
            .OrderByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;
        if (!string.IsNullOrEmpty(peakCc))
        {
            metadata[MetadataKeys.PeakComplexityMethod] = peakCc;
        }

        var peakCog = methods
            .Where(m => m.CognitiveComplexity > 0)
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;
        if (!string.IsNullOrEmpty(peakCog))
        {
            metadata[MetadataKeys.PeakCognitiveMethod] = peakCog;
        }

        var top10 = methods
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.NodeId, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        if (top10.Count > 0)
        {
            metadata[MetadataKeys.TopMethods] = JsonSerializer.Serialize(top10);
        }
    }

    internal static CodeNode CreateNamespaceNode(string ns, string projectName) =>
        new()
        {
            Id = $"ns:{ns}",
            Name = ns.Contains('.') ? ns[(ns.LastIndexOf('.') + 1)..] : ns,
            FullName = ns,
            Kind = NodeKind.Namespace,
            ProjectName = projectName,
            Namespace = ns
        };

    internal static void CollectAssemblyAttributeReferencedTypes(Compilation compilation, HashSet<string> targetSet)
    {
        static void RecordTypeSymbol(ITypeSymbol? sym, HashSet<string> targetSet)
        {
            if (sym is null) return;
            if (sym is IArrayTypeSymbol arr)
            {
                RecordTypeSymbol(arr.ElementType, targetSet);
                return;
            }
            if (sym is INamedTypeSymbol named)
            {
                if (named.Locations.Any(l => l.IsInSource))
                {
                    targetSet.Add(SymbolDependencyExtractor.GetTypeId(named));
                }
                foreach (var ta in named.TypeArguments)
                {
                    RecordTypeSymbol(ta, targetSet);
                }
            }
        }

        static void RecordTypedConstant(TypedConstant tc, HashSet<string> targetSet)
        {
            if (tc.IsNull) return;
            if (tc.Kind == TypedConstantKind.Type && tc.Value is ITypeSymbol ts)
            {
                RecordTypeSymbol(ts, targetSet);
            }
            else if (tc.Kind == TypedConstantKind.Array)
            {
                foreach (var elem in tc.Values)
                {
                    RecordTypedConstant(elem, targetSet);
                }
            }
        }

        var attrs = compilation.Assembly.GetAttributes()
            .Concat(compilation.Assembly.Modules.SelectMany(m => m.GetAttributes()));
        foreach (var attr in attrs)
        {
            RecordTypeSymbol(attr.AttributeClass, targetSet);
            foreach (var arg in attr.ConstructorArguments)
            {
                RecordTypedConstant(arg, targetSet);
            }
            foreach (var namedArg in attr.NamedArguments)
            {
                RecordTypedConstant(namedArg.Value, targetSet);
            }
        }
    }

    internal static List<INamedTypeSymbol> CollectDeclaredTypes(INamespaceSymbol root, bool includeGenerated)
    {
        var result = new List<INamedTypeSymbol>();

        void VisitNamespace(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
            {
                VisitType(type);
            }

            foreach (var childNs in ns.GetNamespaceMembers())
            {
                VisitNamespace(childNs);
            }
        }

        void VisitType(INamedTypeSymbol type)
        {
            if (type.IsImplicitlyDeclared || type.IsExtension || type.Name.StartsWith("<", StringComparison.Ordinal))
            {
                return;
            }

            if (!includeGenerated && IsGeneratedOnly(type))
            {
                return;
            }

            result.Add(type);

            foreach (var nested in type.GetTypeMembers())
            {
                VisitType(nested);
            }
        }

        VisitNamespace(root);
        return result;
    }

    internal static bool IsGeneratedOnly(INamedTypeSymbol type) =>
        GeneratedCodeClassifier.IsGeneratedOnlyType(type);

    internal static ModelTypeKind MapTypeKind(INamedTypeSymbol type)
    {
        if (type.IsRecord)
        {
            return ModelTypeKind.Record;
        }

        return type.TypeKind switch
        {
            Microsoft.CodeAnalysis.TypeKind.Class => ModelTypeKind.Class,
            Microsoft.CodeAnalysis.TypeKind.Interface => ModelTypeKind.Interface,
            Microsoft.CodeAnalysis.TypeKind.Struct => ModelTypeKind.Struct,
            Microsoft.CodeAnalysis.TypeKind.Enum => ModelTypeKind.Enum,
            Microsoft.CodeAnalysis.TypeKind.Delegate => ModelTypeKind.Delegate,
            _ => ModelTypeKind.Unknown
        };
    }

    internal static AccessibilityKind MapAccessibility(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => AccessibilityKind.Public,
        Accessibility.Internal => AccessibilityKind.Internal,
        Accessibility.Protected => AccessibilityKind.Protected,
        Accessibility.ProtectedOrInternal => AccessibilityKind.ProtectedInternal,
        Accessibility.ProtectedAndInternal => AccessibilityKind.PrivateProtected,
        _ => AccessibilityKind.Private
    };

}

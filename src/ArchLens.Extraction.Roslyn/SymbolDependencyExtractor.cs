using System.Runtime.CompilerServices;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Extracts semantic type-level and method-level dependencies and syntax complexity stats from Roslyn symbols.
/// </summary>
internal static class SymbolDependencyExtractor
{
    private static readonly SymbolDisplayFormat TypeIdFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    private static readonly SymbolDisplayFormat ConstructedTypeIdFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat MethodIdFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public static string GetTypeId(INamedTypeSymbol type)
    {
        var original = type.OriginalDefinition;
        var baseId = original.ToDisplayString(TypeIdFormat);
        var fileTag = GetFileLocalTag(original);
        return fileTag is null ? baseId : $"{baseId}@{fileTag}";
    }

    public static string FormatTypeDisplay(ITypeSymbol type) =>
        type.ToDisplayString(ConstructedTypeIdFormat);

    /// <summary>
    /// Formats a type symbol preserving closed generic arguments (e.g. IRepository&lt;Order&gt; vs IRepository&lt;Config&gt;),
    /// while open/unbound generics format via OriginalDefinition (e.g. IRepository&lt;T&gt;).
    /// </summary>
    public static string GetConstructedTypeId(INamedTypeSymbol type)
    {
        if (type.IsUnboundGenericType || type.IsDefinition)
        {
            return GetTypeId(type);
        }

        var display = type.ToDisplayString(ConstructedTypeIdFormat);
        var fileTag = GetFileLocalTag(type.OriginalDefinition);
        return fileTag is null ? display : $"{display}@{fileTag}";
    }

    public static string GetMethodId(IMethodSymbol method)
    {
        var original = method.ReducedFrom?.OriginalDefinition ?? method.OriginalDefinition;
        if (original.MethodKind == MethodKind.StaticConstructor && original.ContainingType is not null)
        {
            return $"{GetTypeId(original.ContainingType)}.cctor()";
        }

        if (original.ContainingType is { IsExtension: true, ContainingType: { } extOwner })
        {
            return FormatExtensionMethodId(original, extOwner);
        }

        if (original.MethodKind == MethodKind.LocalFunction &&
            original.ContainingType is { } localFuncOwner &&
            original.ContainingSymbol is IMethodSymbol { Name: "<Main>$" })
        {
            return FormatOwnedMethodId(original, localFuncOwner);
        }

        if (original.MethodKind == MethodKind.ExplicitInterfaceImplementation && original.ContainingType is { } expOwner)
        {
            return FormatOwnedMethodId(original, expOwner);
        }

        return FormatDefaultMethodId(original);
    }

    private static string FormatDefaultMethodId(IMethodSymbol original)
    {
        var raw = original.ToDisplayString(MethodIdFormat);
        if (original.ContainingType is { } ct && GetFileLocalTag(ct.OriginalDefinition) is { } fileTag)
        {
            var rawOwner = ct.OriginalDefinition.ToDisplayString(TypeIdFormat);
            if (raw.StartsWith(rawOwner + ".", StringComparison.Ordinal))
            {
                return $"{rawOwner}@{fileTag}{raw[rawOwner.Length..]}";
            }
        }
        return raw;
    }

    private static string FormatOwnedMethodId(IMethodSymbol original, INamedTypeSymbol owner)
    {
        var ownerId = GetTypeId(owner);
        var typeParamSuffix = FormatTypeParameterSuffix(original.TypeParameters);
        var paramList = string.Join(", ", original.Parameters.Select(FormatMethodParameter));
        return $"{ownerId}.{original.Name}{typeParamSuffix}({paramList})";
    }

    private static string FormatTypeParameterSuffix(IEnumerable<ITypeParameterSymbol> typeParameters)
    {
        var names = typeParameters.Select(tp => tp.Name).ToList();
        return names.Count > 0 ? $"<{string.Join(", ", names)}>" : string.Empty;
    }

    private static string FormatExtensionMethodId(IMethodSymbol original, INamedTypeSymbol extOwner)
    {
        var extOwnerId = GetTypeId(extOwner);
        var extensionType = original.ContainingType!;
        var typeParams = new List<string>();
        foreach (var tp in extensionType.TypeParameters) typeParams.Add(tp.Name);
        foreach (var tp in original.TypeParameters) typeParams.Add(tp.Name);
        var typeParamSuffix = typeParams.Count > 0 ? $"<{string.Join(", ", typeParams)}>" : string.Empty;

        var paramTypes = new List<string>(original.Parameters.Length + 1);
        if (!original.IsStatic && extensionType.ExtensionParameter is { } extParam)
        {
            paramTypes.Add(FormatExtensionReceiverParameter(extParam));
        }
        var staticExtReceiverPrefix = original.IsStatic && extensionType.ExtensionParameter is { } staticExtParam
            ? $"extension({staticExtParam.Type.ToDisplayString(ConstructedTypeIdFormat)})."
            : string.Empty;
        foreach (var p in original.Parameters)
        {
            paramTypes.Add(FormatMethodParameter(p));
        }
        return $"{extOwnerId}.{staticExtReceiverPrefix}{original.Name}{typeParamSuffix}({string.Join(", ", paramTypes)})";
    }

    private static string FormatExtensionReceiverParameter(IParameterSymbol extParam)
    {
        var extRefPrefix = extParam.RefKind switch
        {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            RefKind.RefReadOnlyParameter => "ref readonly ",
            _ => ""
        };
        return extRefPrefix + extParam.Type.ToDisplayString(ConstructedTypeIdFormat);
    }

    private static string FormatMethodParameter(IParameterSymbol p)
    {
        var refPrefix = p.RefKind switch
        {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            RefKind.RefReadOnlyParameter => "ref readonly ",
            _ => p.IsParams ? "params " : ""
        };
        return refPrefix + p.Type.ToDisplayString(ConstructedTypeIdFormat);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> ProjectRootByDirectoryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static string? GetFileLocalTag(INamedTypeSymbol type)
    {
        for (var cur = type; cur is not null; cur = cur.ContainingType)
        {
            if (cur.IsFileLocal)
            {
                var fp = cur.DeclaringSyntaxReferences.FirstOrDefault()?.SyntaxTree.FilePath;
                if (!string.IsNullOrWhiteSpace(fp))
                {
                    return ComputeFileLocalTag(fp, cur.ContainingAssembly?.Name);
                }
                return "file";
            }
        }
        return null;
    }

    internal static string ComputeFileLocalTag(string filePath, string? projectOrAssemblyName)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var normalized = filePath.Replace('\\', '/');
        string relKey;

        var projRoot = FindNearestProjectDirectory(filePath);
        if (projRoot is not null)
        {
            relKey = Path.GetRelativePath(projRoot, filePath).Replace('\\', '/');
        }
        else if (!string.IsNullOrWhiteSpace(projectOrAssemblyName))
        {
            var marker = "/" + projectOrAssemblyName + "/";
            var idx = normalized.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            relKey = idx >= 0 ? normalized[(idx + marker.Length)..] : Path.GetFileName(normalized);
        }
        else
        {
            relKey = Path.GetFileName(normalized);
        }

        var hashInput = $"{projectOrAssemblyName ?? string.Empty}:{relKey}".ToLowerInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(hashInput)))[..6];
        return $"{name}:{hash}";
    }

    private static string? FindNearestProjectDirectory(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(dir)) return null;
            return ProjectRootByDirectoryCache.GetOrAdd(dir, static startDir =>
            {
                var cur = startDir;
                for (var depth = 0; depth < 12 && !string.IsNullOrEmpty(cur); depth++)
                {
                    if (Directory.Exists(cur) && Directory.EnumerateFiles(cur, "*.csproj").Any())
                    {
                        return cur;
                    }
                    cur = Path.GetDirectoryName(cur);
                }
                return null;
            });
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("symbol-deps", $"Failed to find nearest project directory for '{filePath}'.", ex);
            return null;
        }
    }

    private static bool ShouldDescendIntoNode(SyntaxNode root, SyntaxNode candidate) =>
        ReferenceEquals(candidate, root) ||
        candidate is ExtensionBlockDeclarationSyntax ||
        candidate is not BaseTypeDeclarationSyntax;

    public static IMethodSymbol ResolveImplementation(IMethodSymbol method) =>
        method.PartialImplementationPart ?? method;

    public static IEnumerable<ISymbol> GetEffectiveMembers(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers())
        {
            if (member is INamedTypeSymbol { IsExtension: true } extBlock)
            {
                foreach (var extMember in extBlock.GetMembers())
                {
                    yield return extMember;
                }
            }
            else
            {
                yield return member;
            }
        }
    }

    public static bool IsTrackableMethod(IMethodSymbol method)
    {
        if (method.IsImplicitlyDeclared)
        {
            return false;
        }

        var isExtensionPropertyAccessor =
            method.ContainingType is { IsExtension: true } &&
            method.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet;

        if (!isExtensionPropertyAccessor &&
            method.MethodKind is not (MethodKind.Ordinary or MethodKind.Constructor or MethodKind.StaticConstructor or MethodKind.ExplicitInterfaceImplementation or MethodKind.UserDefinedOperator or MethodKind.Conversion))
        {
            return false;
        }

        var impl = ResolveImplementation(method);
        return impl.DeclaringSyntaxReferences.Length > 0;
    }

    internal sealed record TypeSyntaxStatsResult(
        int LineCount,
        int TotalCyclomatic,
        int MaxMethodCyclomatic,
        int TotalCognitive,
        int MaxMethodCognitive,
        string? PeakComplexityMethod,
        string? PeakCognitiveMethod,
        IReadOnlyList<MethodSummaryInfo> TopMethods);

    public static (int LineCount, int TotalCyclomatic, int MaxMethodCyclomatic, int TotalCognitive, int MaxMethodCognitive) ComputeTypeSyntaxStats(
        INamedTypeSymbol type,
        bool includeGenerated = false,
        Func<SyntaxTree, SemanticModel>? getSemanticModel = null)
    {
        var detailed = ComputeTypeSyntaxStatsDetailed(type, includeGenerated, getSemanticModel);
        return (detailed.LineCount, detailed.TotalCyclomatic, detailed.MaxMethodCyclomatic, detailed.TotalCognitive, detailed.MaxMethodCognitive);
    }

    public static TypeSyntaxStatsResult ComputeTypeSyntaxStatsDetailed(
        INamedTypeSymbol type,
        bool includeGenerated = false,
        Func<SyntaxTree, SemanticModel>? getSemanticModel = null,
        string? rootDir = null,
        string? typeId = null,
        Func<IMethodSymbol, string>? formatMethodId = null)
    {
        var effectiveTypeId = typeId ?? GetTypeId(type);
        var state = new TypeSyntaxStatsState(
            type, includeGenerated, getSemanticModel, rootDir, effectiveTypeId, formatMethodId);
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            ProcessTypeSyntaxReference(state, syntaxRef);
        }
        return BuildTypeSyntaxStatsResult(state);
    }

    private static void ProcessTypeSyntaxReference(TypeSyntaxStatsState state, SyntaxReference syntaxRef)
    {
        if (!state.IncludeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
        {
            return;
        }

        var syntax = syntaxRef.GetSyntax();
        if (!state.IncludeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(syntax))
        {
            return;
        }

        AddSyntaxLineCount(state, syntax);

        if (syntax is CompilationUnitSyntax compilationUnit)
        {
            ProcessCompilationUnit(state, compilationUnit, syntaxRef.SyntaxTree);
            return;
        }

        ProcessExecutables(state, syntax, syntaxRef.SyntaxTree);
    }

    private static void AddSyntaxLineCount(TypeSyntaxStatsState state, SyntaxNode syntax)
    {
        var span = syntax.GetLocation().GetLineSpan();
        var endLine = span.EndLinePosition.Line;
        if (syntax is CompilationUnitSyntax && span.EndLinePosition.Character == 0 && endLine > span.StartLinePosition.Line)
        {
            endLine--;
        }
        state.TotalLines += Math.Max(1, endLine - span.StartLinePosition.Line + 1);
    }

    private static void ProcessCompilationUnit(TypeSyntaxStatsState state, CompilationUnitSyntax compilationUnit, SyntaxTree tree)
    {
        // Partition top-level statements so each top-level local function is scored as its own root
        // and <Main>$ is scored only over non-local-function statements.
        var globalStatements = compilationUnit.Members.OfType<GlobalStatementSyntax>().ToList();
        if (globalStatements.Count == 0)
        {
            return;
        }

        var topLevelSemModel = state.GetSemanticModel?.Invoke(tree);
        var mainStatements = new List<GlobalStatementSyntax>();
        var localFuncs = new List<LocalFunctionStatementSyntax>();
        foreach (var gs in globalStatements)
        {
            if (!state.IncludeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs)) continue;
            if (gs.Statement is LocalFunctionStatementSyntax lf)
            {
                localFuncs.Add(lf);
            }
            else
            {
                mainStatements.Add(gs);
            }
        }

        if (mainStatements.Count > 0 || localFuncs.Count == 0)
        {
            ScoreMainStatements(state, mainStatements, topLevelSemModel);
        }

        foreach (var lf in localFuncs)
        {
            ScoreLocalFunction(state, lf, topLevelSemModel);
        }
    }

    private static void ScoreMainStatements(
        TypeSyntaxStatsState state,
        List<GlobalStatementSyntax> mainStatements,
        SemanticModel? topLevelSemModel)
    {
        var topLevelCc = 1;
        var topLevelCog = 0;
        foreach (var gs in mainStatements)
        {
            topLevelCc += CyclomaticComplexityWalker.Calculate(gs) - 1;
            topLevelCog += CognitiveComplexityWalker.Calculate(gs, semanticModel: topLevelSemModel);
        }
        AddComplexityScores(state, topLevelCc, topLevelCog);

        var mainLines = 1;
        SourceLocation? mainLoc = null;
        if (mainStatements.Count > 0)
        {
            var firstSpan = mainStatements[0].GetLocation().GetLineSpan();
            var lastSpan = mainStatements[^1].GetLocation().GetLineSpan();
            mainLines = Math.Max(1, lastSpan.EndLinePosition.Line - firstSpan.StartLinePosition.Line + 1);
            mainLoc = ResolveLoc(state, mainStatements[0].GetLocation());
        }
        var mainSym = state.Type.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => m.Name == "<Main>$");
        var mainInfo = new MethodSummaryInfo(
            ResolveMethodId(state, mainSym, "<Main>$"), "<Main>$", topLevelCc, topLevelCog, mainLines, mainLoc);
        state.ScoredMethods.Add(mainInfo);
        state.PeakCandidates.Add(mainInfo);
    }

    private static void ScoreLocalFunction(
        TypeSyntaxStatsState state,
        LocalFunctionStatementSyntax localFunc,
        SemanticModel? topLevelSemModel)
    {
        var lfSym = topLevelSemModel?.GetDeclaredSymbol(localFunc) as IMethodSymbol;
        var lfCc = CyclomaticComplexityWalker.Calculate(localFunc);
        var lfCog = CognitiveComplexityWalker.Calculate(
            localFunc, localFunc.Identifier.ValueText, localFunc.ParameterList.Parameters.Count, topLevelSemModel, lfSym);
        AddComplexityScores(state, lfCc, lfCog);

        var lfSpan = localFunc.GetLocation().GetLineSpan();
        var lfLines = Math.Max(1, lfSpan.EndLinePosition.Line - lfSpan.StartLinePosition.Line + 1);
        var lfInfo = new MethodSummaryInfo(
            ResolveMethodId(state, lfSym, localFunc.Identifier.ValueText),
            localFunc.Identifier.ValueText,
            lfCc,
            lfCog,
            lfLines,
            ResolveLoc(state, localFunc.GetLocation()));
        state.ScoredMethods.Add(lfInfo);
        state.PeakCandidates.Add(lfInfo);
    }

    private static void ProcessExecutables(TypeSyntaxStatsState state, SyntaxNode syntax, SyntaxTree tree)
    {
        // Do not descend into nested type declarations so their complexity is not double-counted.
        // Skip bodyless auto-property accessors (get; set; / get; init;) so plain DTOs/records are not inflated.
        var executables = syntax
            .DescendantNodes(descendIntoChildren: n => ShouldDescendIntoNode(syntax, n))
            .Where(IsExecutableSyntaxNode)
            .ToList();

        var semModel = state.GetSemanticModel?.Invoke(tree);
        if (syntax is TypeDeclarationSyntax primaryTypeDecl && primaryTypeDecl.ParameterList is not null)
        {
            ScorePrimaryConstructor(state, primaryTypeDecl, primaryTypeDecl.ParameterList, semModel);
        }

        foreach (var execNode in executables)
        {
            ScoreExecutable(state, syntax, tree, execNode, semModel);
        }
    }

    private static bool IsExecutableSyntaxNode(SyntaxNode n) =>
        n is BaseMethodDeclarationSyntax { Body: not null }
            or BaseMethodDeclarationSyntax { ExpressionBody: not null }
            or AccessorDeclarationSyntax { Body: not null }
            or AccessorDeclarationSyntax { ExpressionBody: not null }
            or PropertyDeclarationSyntax { ExpressionBody: not null }
            or IndexerDeclarationSyntax { ExpressionBody: not null };

    private static void ScorePrimaryConstructor(
        TypeSyntaxStatsState state,
        TypeDeclarationSyntax primaryTypeDecl,
        ParameterListSyntax parameterList,
        SemanticModel? semModel)
    {
        var initNodes = GetPrimaryConstructorNodes(primaryTypeDecl).ToList();
        var initCc = 1;
        var initCog = 0;
        foreach (var initNode in initNodes)
        {
            initCc += CyclomaticComplexityWalker.Calculate(initNode) - 1;
            initCog += CognitiveComplexityWalker.Calculate(initNode, semanticModel: semModel);
        }
        initCc = Math.Max(1, initCc);
        AddComplexityScores(state, initCc, initCog);

        var pSpan = parameterList.GetLocation().GetLineSpan();
        var pLines = Math.Max(1, pSpan.EndLinePosition.Line - pSpan.StartLinePosition.Line + 1);
        var primaryCtorSym = state.Type.InstanceConstructors.FirstOrDefault(c =>
            c.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax));
        var ctorInfo = new MethodSummaryInfo(
            ResolveMethodId(state, primaryCtorSym, ".ctor"),
            ".ctor",
            initCc,
            initCog,
            pLines,
            ResolveLoc(state, parameterList.GetLocation()));
        state.ScoredMethods.Add(ctorInfo);
        state.PeakCandidates.Add(ctorInfo);
    }

    private static void ScoreExecutable(
        TypeSyntaxStatsState state,
        SyntaxNode syntax,
        SyntaxTree tree,
        SyntaxNode execNode,
        SemanticModel? semModel)
    {
        if (!state.IncludeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(execNode))
        {
            return;
        }

        // Do not let synthetic Razor BuildRenderTree markup branching inflate peak method complexity.
        var isSyntheticRenderTree = execNode is MethodDeclarationSyntax { Identifier.ValueText: "BuildRenderTree" } &&
            GeneratedCodeClassifier.IsRazorGeneratedFilePath(tree.FilePath);

        var target = execNode switch
        {
            PropertyDeclarationSyntax prop => (SyntaxNode)prop.ExpressionBody!,
            IndexerDeclarationSyntax idx => idx.ExpressionBody!,
            _ => execNode
        };

        var declSym = semModel?.GetDeclaredSymbol(execNode) as IMethodSymbol;
        var cc = CyclomaticComplexityWalker.Calculate(target);
        var cog = execNode is MethodDeclarationSyntax mDecl
            ? CognitiveComplexityWalker.Calculate(target, mDecl.Identifier.ValueText, mDecl.ParameterList.Parameters.Count, semModel, declSym)
            : CognitiveComplexityWalker.Calculate(target, semanticModel: semModel);
        state.TotalCyclomatic += cc;
        state.TotalCognitive += cog;
        if (isSyntheticRenderTree)
        {
            return;
        }

        UpdateMaxComplexity(state, cc, cog);
        RecordExecutableSummary(state, execNode, declSym, cc, cog);
    }

    private static void RecordExecutableSummary(
        TypeSyntaxStatsState state,
        SyntaxNode execNode,
        IMethodSymbol? declSym,
        int cc,
        int cog)
    {
        var shortName = ExtractExecutableShortName(execNode, declSym);
        var execSpan = execNode.GetLocation().GetLineSpan();
        var execLines = Math.Max(1, execSpan.EndLinePosition.Line - execSpan.StartLinePosition.Line + 1);
        var info = new MethodSummaryInfo(
            ResolveMethodId(state, declSym, shortName),
            shortName,
            cc,
            cog,
            execLines,
            ResolveLoc(state, execNode.GetLocation()));
        state.PeakCandidates.Add(info);
        if (execNode is BaseMethodDeclarationSyntax || cc > 1 || cog > 0)
        {
            state.ScoredMethods.Add(info);
        }
    }

    private static void AddComplexityScores(TypeSyntaxStatsState state, int cyclomatic, int cognitive)
    {
        state.TotalCyclomatic += cyclomatic;
        state.TotalCognitive += cognitive;
        UpdateMaxComplexity(state, cyclomatic, cognitive);
    }

    private static void UpdateMaxComplexity(TypeSyntaxStatsState state, int cyclomatic, int cognitive)
    {
        if (cyclomatic > state.MaxCyclomatic) state.MaxCyclomatic = cyclomatic;
        if (cognitive > state.MaxCognitive) state.MaxCognitive = cognitive;
    }

    private static string ResolveMethodId(TypeSyntaxStatsState state, IMethodSymbol? sym, string fallbackName) =>
        sym is not null
            ? (state.FormatMethodId is not null ? state.FormatMethodId(sym) : GetMethodId(sym))
            : $"{state.EffectiveTypeId}.{fallbackName}()";

    private static SourceLocation? ResolveLoc(TypeSyntaxStatsState state, Location loc) =>
        string.IsNullOrWhiteSpace(state.RootDir) ? null : ToSourceLocation(loc, state.RootDir);

    private static TypeSyntaxStatsResult BuildTypeSyntaxStatsResult(TypeSyntaxStatsState state)
    {
        var peakCcMethod = state.PeakCandidates
            .Where(m => m.CyclomaticComplexity > 0)
            .OrderByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;

        var peakCogMethod = state.PeakCandidates
            .Where(m => m.CognitiveComplexity > 0)
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;

        var topMethods = state.ScoredMethods
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.NodeId, StringComparer.Ordinal)
            .Take(10)
            .ToList();

        return new TypeSyntaxStatsResult(
            state.TotalLines,
            state.TotalCyclomatic,
            state.MaxCyclomatic,
            state.TotalCognitive,
            state.MaxCognitive,
            peakCcMethod,
            peakCogMethod,
            topMethods);
    }

    private sealed class TypeSyntaxStatsState(
        INamedTypeSymbol type,
        bool includeGenerated,
        Func<SyntaxTree, SemanticModel>? getSemanticModel,
        string? rootDir,
        string effectiveTypeId,
        Func<IMethodSymbol, string>? formatMethodId)
    {
        public INamedTypeSymbol Type { get; } = type;
        public bool IncludeGenerated { get; } = includeGenerated;
        public Func<SyntaxTree, SemanticModel>? GetSemanticModel { get; } = getSemanticModel;
        public string? RootDir { get; } = rootDir;
        public string EffectiveTypeId { get; } = effectiveTypeId;
        public Func<IMethodSymbol, string>? FormatMethodId { get; } = formatMethodId;
        public int TotalLines { get; set; }
        public int TotalCyclomatic { get; set; }
        public int MaxCyclomatic { get; set; }
        public int TotalCognitive { get; set; }
        public int MaxCognitive { get; set; }
        public List<MethodSummaryInfo> ScoredMethods { get; } = [];
        public List<MethodSummaryInfo> PeakCandidates { get; } = [];
    }

    private static string ExtractExecutableShortName(SyntaxNode execNode, IMethodSymbol? sym) => execNode switch
    {
        MethodDeclarationSyntax m => m.Identifier.ValueText,
        ConstructorDeclarationSyntax c => c.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor",
        DestructorDeclarationSyntax => "Finalize",
        OperatorDeclarationSyntax op => FormatOperatorShortName(op, sym),
        ConversionOperatorDeclarationSyntax conv => FormatConversionShortName(conv, sym),
        PropertyDeclarationSyntax prop => prop.Identifier.ValueText,
        IndexerDeclarationSyntax => "this[]",
        AccessorDeclarationSyntax acc => FormatAccessorShortName(acc, sym),
        _ => FormatFallbackShortName(sym)
    };

    private static string FormatOperatorShortName(OperatorDeclarationSyntax op, IMethodSymbol? sym) =>
        sym?.Name ?? $"operator {op.OperatorToken.Text}";

    private static string FormatConversionShortName(ConversionOperatorDeclarationSyntax conv, IMethodSymbol? sym) =>
        sym?.Name ?? (conv.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "op_Implicit" : "op_Explicit");

    private static string FormatAccessorShortName(AccessorDeclarationSyntax acc, IMethodSymbol? sym) =>
        sym?.Name ?? acc.Parent?.Parent switch
        {
            PropertyDeclarationSyntax p => $"{acc.Keyword.ValueText}_{p.Identifier.ValueText}",
            IndexerDeclarationSyntax => $"{acc.Keyword.ValueText}_Item",
            EventDeclarationSyntax e => $"{acc.Keyword.ValueText}_{e.Identifier.ValueText}",
            _ => acc.Keyword.ValueText
        };

    private static string FormatFallbackShortName(IMethodSymbol? sym) =>
        sym?.Name ?? "method";

    public static (int LineCount, int Cyclomatic, int Cognitive) ComputeMethodSyntaxStats(
        IMethodSymbol method,
        bool includeGenerated = false,
        Func<SyntaxTree, SemanticModel>? getSemanticModel = null)
    {
        var impl = ResolveImplementation(method);
        var lines = 0;
        var cc = 0;
        var cog = 0;

        foreach (var syntaxRef in impl.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            var syntax = syntaxRef.GetSyntax();
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(syntax))
            {
                continue;
            }

            var semModel = getSemanticModel?.Invoke(syntaxRef.SyntaxTree);
            if (syntax is TypeDeclarationSyntax typeDecl)
            {
                // C# 12+ primary constructor: only count parameter list + base args + member initializers
                if (typeDecl.ParameterList is not null)
                {
                    var pSpan = typeDecl.ParameterList.GetLocation().GetLineSpan();
                    lines += Math.Max(1, pSpan.EndLinePosition.Line - pSpan.StartLinePosition.Line + 1);
                }

                var initNodes = GetPrimaryConstructorNodes(typeDecl).ToList();
                var initCc = 1;
                foreach (var node in initNodes)
                {
                    initCc += CyclomaticComplexityWalker.Calculate(node) - 1;
                    cog += CognitiveComplexityWalker.Calculate(node, semanticModel: semModel);
                }
                cc += Math.Max(1, initCc);
            }
            else if (syntax is CompilationUnitSyntax compilationUnit)
            {
                var globalStatements = compilationUnit.Members.OfType<GlobalStatementSyntax>()
                    .Where(gs => includeGenerated || !GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs))
                    .ToList();
                var mainStatements = globalStatements
                    .Where(gs => gs.Statement is not LocalFunctionStatementSyntax)
                    .ToList();
                if (mainStatements.Count > 0)
                {
                    var firstSpan = mainStatements[0].GetLocation().GetLineSpan();
                    var lastSpan = mainStatements[^1].GetLocation().GetLineSpan();
                    lines += Math.Max(1, lastSpan.EndLinePosition.Line - firstSpan.StartLinePosition.Line + 1);
                    var topLevelCc = 1;
                    foreach (var gs in mainStatements)
                    {
                        topLevelCc += CyclomaticComplexityWalker.Calculate(gs) - 1;
                        cog += CognitiveComplexityWalker.Calculate(gs, semanticModel: semModel);
                    }
                    cc += Math.Max(1, topLevelCc);
                }
                else if (globalStatements.Count > 0)
                {
                    cc += 1;
                }
            }
            else
            {
                var span = syntax.GetLocation().GetLineSpan();
                lines += Math.Max(1, span.EndLinePosition.Line - span.StartLinePosition.Line + 1);
                cc += CyclomaticComplexityWalker.Calculate(syntax);
                cog += CognitiveComplexityWalker.Calculate(syntax, impl.Name, impl.Parameters.Length, semModel, impl);
            }
        }

        return (Math.Max(1, lines), Math.Max(1, cc), cog);
    }

    [ThreadStatic]
    private static Dictionary<string, string>? s_projectByAssemblyName;

    [ThreadStatic]
    private static bool s_skipUserDefinedConversionChecks;

    private static readonly ConditionalWeakTable<
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>,
        ExternalDependencyBag> s_externalDependencyBags = new();

    internal static IReadOnlyList<ExternalDependency> DrainExternalDependencies(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        if (!s_externalDependencyBags.TryGetValue(aggregator, out var bag))
        {
            return [];
        }

        s_externalDependencyBags.Remove(aggregator);
        return bag.ToList();
    }

    private static void RecordExternalDependency(
        string sourceId,
        INamedTypeSymbol targetType,
        DependencyKind kind,
        SourceLocation? location,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || sourceId.StartsWith("project:", StringComparison.Ordinal))
        {
            return;
        }

        var original = targetType.OriginalDefinition;
        if (original.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error ||
            original.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate ||
            original.IsAnonymousType ||
            IsIgnoredBclType(original))
        {
            return;
        }

        var externalName = GetTypeId(original);
        if (string.IsNullOrWhiteSpace(externalName) ||
            externalName.StartsWith('<') ||
            !externalName.Contains('.', StringComparison.Ordinal))
        {
            return;
        }

        externalName = TypeNameNormalizer.NormalizeGenericPlaceholders(externalName);
        s_externalDependencyBags.GetOrCreateValue(aggregator).Add(sourceId, externalName, kind, location);
    }

    private static readonly HashSet<SpecialType> IgnoredBclSpecialTypes =
    [
        SpecialType.System_Object,
        SpecialType.System_Void,
        SpecialType.System_Boolean,
        SpecialType.System_Char,
        SpecialType.System_SByte,
        SpecialType.System_Byte,
        SpecialType.System_Int16,
        SpecialType.System_UInt16,
        SpecialType.System_Int32,
        SpecialType.System_UInt32,
        SpecialType.System_Int64,
        SpecialType.System_UInt64,
        SpecialType.System_Single,
        SpecialType.System_Double,
        SpecialType.System_Decimal,
        SpecialType.System_String,
        SpecialType.System_IntPtr,
        SpecialType.System_UIntPtr,
        SpecialType.System_Array,
        SpecialType.System_ValueType,
        SpecialType.System_Enum,
        SpecialType.System_Delegate,
        SpecialType.System_MulticastDelegate
    ];

    private static bool IsIgnoredBclType(INamedTypeSymbol original) =>
        IgnoredBclSpecialTypes.Contains(original.SpecialType);

    private sealed class ExternalDependencyBag
    {
        private readonly object _sync = new();
        private readonly Dictionary<(string SourceId, string Target, DependencyKind Kind), SourceLocation?> _items = new();

        public void Add(string sourceId, string targetName, DependencyKind kind, SourceLocation? location)
        {
            lock (_sync)
            {
                var key = (sourceId, targetName, kind);
                if (!_items.TryGetValue(key, out var existing) ||
                    (existing is null && location is not null))
                {
                    _items[key] = existing ?? location;
                }
            }
        }

        public List<ExternalDependency> ToList()
        {
            lock (_sync)
            {
                return _items
                    .Select(kvp => new ExternalDependency(kvp.Key.SourceId, kvp.Key.Target, kvp.Key.Kind, kvp.Value))
                    .ToList();
            }
        }
    }

    public static void ExtractTypeDependencies(
        INamedTypeSymbol sourceType,
        string sourceId,
        HashSet<string> knownTypeIds,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        bool includeGenerated = false,
        Dictionary<string, string>? projectNameByAssemblyName = null,
        bool hasUserDefinedConversions = true)
    {
        var prevMap = s_projectByAssemblyName;
        var prevSkipConv = s_skipUserDefinedConversionChecks;
        s_projectByAssemblyName = projectNameByAssemblyName;
        s_skipUserDefinedConversionChecks = !hasUserDefinedConversions;
        try
        {
            ExtractTypeDependenciesCore(sourceType, sourceId, knownTypeIds, rootDir, getSemanticModel, aggregator, includeGenerated);
        }
        finally
        {
            s_projectByAssemblyName = prevMap;
            s_skipUserDefinedConversionChecks = prevSkipConv;
        }
    }

    private static void ExtractTypeDependenciesCore(
        INamedTypeSymbol sourceType,
        string sourceId,
        HashSet<string> knownTypeIds,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        bool includeGenerated)
    {
        var primaryLoc = GetPrimaryLocation(sourceType, rootDir, includeGenerated);

        if (sourceType.BaseType is not null)
        {
            var baseLoc = GetBaseListLocation(sourceType, sourceType.BaseType, rootDir, includeGenerated) ?? primaryLoc;
            RecordReferencedType(sourceId, sourceType.BaseType, DependencyKind.Inherits, baseLoc, knownTypeIds, aggregator);
        }

        foreach (var iface in sourceType.Interfaces)
        {
            var ifaceLoc = GetBaseListLocation(sourceType, iface, rootDir, includeGenerated) ?? primaryLoc;
            RecordReferencedType(sourceId, iface, DependencyKind.Implements, ifaceLoc, knownTypeIds, aggregator);
        }

        foreach (var attr in sourceType.GetAttributes())
        {
            var attrLoc = GetAttributeLocation(attr, primaryLoc, rootDir, includeGenerated);
            RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
        }

        ExtractMemberSignatureDependencies(sourceType, sourceId, primaryLoc, knownTypeIds, rootDir, aggregator, includeGenerated);
        ExtractTypeBodyDependencies(sourceType, sourceId, knownTypeIds, rootDir, getSemanticModel, aggregator, includeGenerated);
    }

    public static string? ResolveKnownMethodId(
        IMethodSymbol targetMethod,
        HashSet<string> knownMethodIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var asmName = targetMethod.ContainingAssembly?.Name;
        // Fast O(1) skip for BCL / external NuGet assembly methods before allocating display strings.
        if (projectNameByAssemblyName is { Count: > 0 } &&
            asmName is not null &&
            !projectNameByAssemblyName.ContainsKey(asmName))
        {
            return null;
        }

        var raw = GetMethodId(targetMethod);
        if (knownMethodIds.Contains(raw))
        {
            return raw;
        }

        if (asmName is not null)
        {
            if (projectNameByAssemblyName is not null &&
                projectNameByAssemblyName.TryGetValue(asmName, out var projName))
            {
                var dotQualified = $"{projName}.{raw}";
                if (knownMethodIds.Contains(dotQualified))
                {
                    return dotQualified;
                }

                var collidingDotQualified = $"{projName}::{dotQualified}";
                if (knownMethodIds.Contains(collidingDotQualified))
                {
                    return collidingDotQualified;
                }

                var qualified = $"{projName}::{raw}";
                if (knownMethodIds.Contains(qualified))
                {
                    return qualified;
                }
            }

            var asmDotQualified = $"{asmName}.{raw}";
            if (knownMethodIds.Contains(asmDotQualified))
            {
                return asmDotQualified;
            }

            var asmQualified = $"{asmName}::{raw}";
            if (knownMethodIds.Contains(asmQualified))
            {
                return asmQualified;
            }
        }

        return null;
    }

    public static void ExtractMethodDependencies(
        IMethodSymbol sourceMethod,
        string sourceMethodId,
        HashSet<string> knownMethodIds,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null,
        bool hasUserDefinedConversions = true)
    {
        var impl = ResolveImplementation(sourceMethod);

        foreach (var syntaxRef in impl.DeclaringSyntaxReferences)
        {
            var declSyntax = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);

            IEnumerable<SyntaxNode> roots = declSyntax switch
            {
                TypeDeclarationSyntax typeDecl => GetPrimaryConstructorNodes(typeDecl),
                CompilationUnitSyntax cu => cu.Members
                    .OfType<GlobalStatementSyntax>()
                    .Where(gs => gs.Statement is not LocalFunctionStatementSyntax),
                _ => [declSyntax]
            };

            foreach (var root in roots)
            {
                WalkMethodBodyDependencies(root, sourceMethodId, knownMethodIds, rootDir, semanticModel, aggregator, projectNameByAssemblyName, hasUserDefinedConversions);
            }
        }
    }

    public static void ExtractLocalFunctionDependencies(
        LocalFunctionStatementSyntax localFunc,
        string sourceMethodId,
        HashSet<string> knownMethodIds,
        string rootDir,
        SemanticModel semanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null,
        bool hasUserDefinedConversions = true)
    {
        WalkMethodBodyDependencies(localFunc, sourceMethodId, knownMethodIds, rootDir, semanticModel, aggregator, projectNameByAssemblyName, hasUserDefinedConversions);
    }

    public static HashSet<string> CollectMethodsCalledFromPropertiesAndInitializers(
        INamedTypeSymbol type,
        HashSet<string> knownMethodIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        HashSet<string>? collidingTypeIds = null,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var context = new MethodCallCollectionContext(knownMethodIds, collidingTypeIds, projectNameByAssemblyName);
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            var declNode = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);

            CollectNameofMethodReferences(context, declNode, semanticModel);

            if (declNode is not TypeDeclarationSyntax typeDecl)
            {
                continue;
            }

            CollectMemberMethodReferences(context, typeDecl, semanticModel);
        }

        return context.Called;
    }

    private static void TryRecordCollectedMethod(MethodCallCollectionContext context, IMethodSymbol? target)
    {
        if (target is null) return;
        var rawId = GetMethodId(target);
        if (context.KnownMethodIds.Contains(rawId))
        {
            context.Called.Add(rawId);
            return;
        }

        TryRecordCollidingCollectedMethod(context, target, rawId);
    }

    private static void TryRecordCollidingCollectedMethod(
        MethodCallCollectionContext context,
        IMethodSymbol target,
        string rawId)
    {
        if (context.CollidingTypeIds is not { Count: > 0 } colliding || target.ContainingType is not { } ct)
        {
            return;
        }

        var rawOwnerId = GetTypeId(ct);
        if (!colliding.Contains(rawOwnerId))
        {
            return;
        }

        var asmName = ct.ContainingAssembly?.Name;
        if (string.IsNullOrWhiteSpace(asmName))
        {
            return;
        }

        var projName = context.ProjectNameByAssemblyName is not null &&
                       context.ProjectNameByAssemblyName.TryGetValue(asmName, out var mapped)
            ? mapped
            : asmName;
        var prefixed = $"{projName}::{rawId}";
        if (context.KnownMethodIds.Contains(prefixed))
        {
            context.Called.Add(prefixed);
        }
    }

    private static void CollectNameofMethodReferences(
        MethodCallCollectionContext context,
        SyntaxNode declNode,
        SemanticModel semanticModel)
    {
        // Also record methods referenced via nameof(...) anywhere in the type (or top-level statements)
        // so method-scope dead-code analysis treats them as compile-time live without emitting false call edges.
        foreach (var nRoot in GetNameofRoots(declNode))
        {
            foreach (var nameofInv in nRoot.DescendantNodes(descendIntoChildren: n =>
                         ShouldDescendIntoNode(nRoot, n))
                         .OfType<InvocationExpressionSyntax>()
                         .Where(IsNameofInvocation))
            {
                RecordNameofArguments(context, nameofInv, semanticModel);
            }
        }
    }

    private static IEnumerable<SyntaxNode> GetNameofRoots(SyntaxNode declNode) => declNode switch
    {
        TypeDeclarationSyntax td => [td],
        CompilationUnitSyntax cu => cu.Members.OfType<GlobalStatementSyntax>(),
        _ => []
    };

    private static void RecordNameofArguments(
        MethodCallCollectionContext context,
        InvocationExpressionSyntax nameofInvocation,
        SemanticModel semanticModel)
    {
        foreach (var arg in nameofInvocation.ArgumentList.Arguments)
        {
            var info = semanticModel.GetSymbolInfo(arg.Expression);
            var targets = info.Symbol is IMethodSymbol single
                ? [single]
                : info.CandidateSymbols.OfType<IMethodSymbol>().ToList();
            foreach (var m in targets)
            {
                TryRecordCollectedMethod(context, m);
            }
        }
    }

    private static void CollectMemberMethodReferences(
        MethodCallCollectionContext context,
        TypeDeclarationSyntax typeDecl,
        SemanticModel semanticModel)
    {
        var flatMembers = typeDecl.Members.SelectMany(m =>
            m is ExtensionBlockDeclarationSyntax extBlock
                ? (IEnumerable<MemberDeclarationSyntax>)extBlock.Members
                : [m]);

        foreach (var member in flatMembers)
        {
            foreach (var root in GetPropertyInitializerRoots(member))
            {
                CollectCalledMethodsFromRoot(context, root, semanticModel);
            }
        }
    }

    private static IEnumerable<SyntaxNode> GetPropertyInitializerRoots(MemberDeclarationSyntax member) => member switch
    {
        PropertyDeclarationSyntax prop => [prop],
        IndexerDeclarationSyntax idx => [idx],
        EventDeclarationSyntax ev => [ev],
        FieldDeclarationSyntax field => field.Declaration.Variables
            .Where(v => v.Initializer is not null)
            .Select(v => (SyntaxNode)v.Initializer!),
        _ => []
    };

    private static void CollectCalledMethodsFromRoot(
        MethodCallCollectionContext context,
        SyntaxNode root,
        SemanticModel semanticModel)
    {
        foreach (var node in root.DescendantNodes(descendIntoChildren: n =>
                     ShouldDescendIntoNode(root, n) && !IsNameofInvocation(n)))
        {
            if (TryRecordSpecialCollectedNode(context, node, semanticModel))
            {
                continue;
            }
            TryRecordCollectedCallTarget(context, node, semanticModel);
        }
    }

    private static bool TryRecordSpecialCollectedNode(
        MethodCallCollectionContext context,
        SyntaxNode node,
        SemanticModel semanticModel)
    {
        if (node is CommonForEachStatementSyntax fe)
        {
            var feInfo = semanticModel.GetForEachStatementInfo(fe);
            foreach (var m in new[] { feInfo.GetEnumeratorMethod, feInfo.MoveNextMethod, feInfo.CurrentProperty?.GetMethod, feInfo.DisposeMethod })
            {
                TryRecordCollectedMethod(context, m);
            }
            return true;
        }

        if (node is SimpleNameSyntax extPropName && !IsDirectInvocationCallee(extPropName) &&
            semanticModel.GetSymbolInfo(extPropName).Symbol is IPropertySymbol extProp &&
            extProp.ContainingType is { IsExtension: true })
        {
            foreach (var acc in GetAccessedExtensionPropertyMethods(extPropName, extProp))
            {
                TryRecordCollectedMethod(context, acc);
            }
            return true;
        }

        return false;
    }

    private static void TryRecordCollectedCallTarget(
        MethodCallCollectionContext context,
        SyntaxNode node,
        SemanticModel semanticModel)
    {
        if (node is InvocationExpressionSyntax invocation && !IsNameofInvocation(invocation))
        {
            RecordInvocationCollectedTarget(context, invocation, semanticModel);
            return;
        }

        var target = ResolveNonInvocationCollectedTarget(node, semanticModel);
        TryRecordCollectedMethod(context, target);
    }

    private static void RecordInvocationCollectedTarget(
        MethodCallCollectionContext context,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var invInfo = semanticModel.GetSymbolInfo(invocation);
        var target = invInfo.Symbol as IMethodSymbol
            ?? invInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (target is not null)
        {
            foreach (var reflected in SymbolReflectionResolver.ResolveReflectedMethods(invocation, target, semanticModel))
            {
                TryRecordCollectedMethod(context, reflected);
            }
        }
        TryRecordCollectedMethod(context, target);
    }

    private static IMethodSymbol? ResolveNonInvocationCollectedTarget(SyntaxNode node, SemanticModel semanticModel)
    {
        if (node is ObjectCreationExpressionSyntax create)
        {
            return semanticModel.GetSymbolInfo(create).Symbol as IMethodSymbol;
        }
        if (node is ImplicitObjectCreationExpressionSyntax implCreate)
        {
            return semanticModel.GetSymbolInfo(implCreate).Symbol as IMethodSymbol;
        }
        if (node is SimpleNameSyntax name && !IsDirectInvocationCallee(name))
        {
            return semanticModel.GetSymbolInfo(name).Symbol as IMethodSymbol;
        }
        return null;
    }

    private sealed class MethodCallCollectionContext(
        HashSet<string> knownMethodIds,
        HashSet<string>? collidingTypeIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName)
    {
        public HashSet<string> KnownMethodIds { get; } = knownMethodIds;
        public HashSet<string>? CollidingTypeIds { get; } = collidingTypeIds;
        public IReadOnlyDictionary<string, string>? ProjectNameByAssemblyName { get; } = projectNameByAssemblyName;
        public HashSet<string> Called { get; } = new(StringComparer.Ordinal);
    }

    private static IEnumerable<IMethodSymbol> GetAccessedExtensionPropertyMethods(SimpleNameSyntax name, IPropertySymbol prop)
    {
        var accessExpr = GetExtensionPropertyAccessExpression(name);

        if (accessExpr.Parent is AssignmentExpressionSyntax assign && assign.Left == accessExpr)
        {
            foreach (var method in GetAssignmentAccessorMethods(assign, prop)) yield return method;
            yield break;
        }

        if (IsIncrementOrDecrementExpression(accessExpr.Parent))
        {
            foreach (var method in GetReadWriteAccessorMethods(prop)) yield return method;
            yield break;
        }

        if (prop.GetMethod is not null)
        {
            yield return prop.GetMethod;
        }
    }

    private static SyntaxNode GetExtensionPropertyAccessExpression(SimpleNameSyntax name)
    {
        if (name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name) return ma;
        if (name.Parent is MemberBindingExpressionSyntax mb && mb.Name == name) return mb;
        return name;
    }

    private static IEnumerable<IMethodSymbol> GetAssignmentAccessorMethods(AssignmentExpressionSyntax assign, IPropertySymbol prop)
    {
        if (assign.Kind() == SyntaxKind.SimpleAssignmentExpression)
        {
            if (prop.SetMethod is not null) yield return prop.SetMethod;
            yield break;
        }
        if (prop.GetMethod is not null) yield return prop.GetMethod;
        if (prop.SetMethod is not null) yield return prop.SetMethod;
    }

    private static bool IsIncrementOrDecrementExpression(SyntaxNode? parent)
    {
        if (parent is not (PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax))
        {
            return false;
        }
        return parent!.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression
            or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression;
    }

    private static IEnumerable<IMethodSymbol> GetReadWriteAccessorMethods(IPropertySymbol prop)
    {
        if (prop.GetMethod is not null) yield return prop.GetMethod;
        if (prop.SetMethod is not null) yield return prop.SetMethod;
    }

    private static IEnumerable<SyntaxNode> GetPrimaryConstructorNodes(TypeDeclarationSyntax typeDecl)
    {
        if (typeDecl.ParameterList is not null)
        {
            yield return typeDecl.ParameterList;
        }

        if (typeDecl.BaseList is not null)
        {
            foreach (var baseType in typeDecl.BaseList.Types.OfType<PrimaryConstructorBaseTypeSyntax>())
            {
                yield return baseType;
            }
        }

        foreach (var member in typeDecl.Members)
        {
            if (member is FieldDeclarationSyntax field && !field.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                foreach (var variable in field.Declaration.Variables)
                {
                    if (variable.Initializer is not null)
                    {
                        yield return variable.Initializer;
                    }
                }
            }
            else if (member is PropertyDeclarationSyntax prop && prop.Initializer is not null && !prop.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                yield return prop.Initializer;
            }
        }
    }

    private static void WalkMethodBodyDependencies(
        SyntaxNode root,
        string sourceMethodId,
        HashSet<string> knownMethodIds,
        string rootDir,
        SemanticModel semanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null,
        bool hasUserDefinedConversions = true)
    {
        var context = new MethodBodyDependencyContext(
            sourceMethodId, knownMethodIds, semanticModel, rootDir, aggregator, projectNameByAssemblyName, hasUserDefinedConversions);
        foreach (var node in root.DescendantNodesAndSelf(descendIntoChildren: n =>
                     ShouldDescendIntoNode(root, n) && !IsNameofInvocation(n)))
        {
            RecordMethodInvocationNode(context, node);
            RecordCreationOrInitializerNode(context, node);
            TryRecordUserDefinedConversionDependency(context, node);
        }
    }

    private static void RecordMethodInvocationNode(MethodBodyDependencyContext context, SyntaxNode node)
    {
        switch (node)
        {
            case InvocationExpressionSyntax invocation when !IsNameofInvocation(invocation):
                RecordInvocationDependencies(context, invocation);
                break;
            case CommonForEachStatementSyntax forEach:
                RecordForEachDependencies(context, forEach);
                break;
            case BinaryExpressionSyntax binExpr:
                RecordUserDefinedOperatorDependencies(context, binExpr);
                break;
            case PrefixUnaryExpressionSyntax prefixExpr:
                RecordUserDefinedOperatorDependencies(context, prefixExpr);
                break;
            case PostfixUnaryExpressionSyntax postfixExpr:
                RecordUserDefinedOperatorDependencies(context, postfixExpr);
                break;
            case AssignmentExpressionSyntax assignExpr when assignExpr.Kind() != SyntaxKind.SimpleAssignmentExpression:
                RecordUserDefinedOperatorDependencies(context, assignExpr);
                break;
            case CastExpressionSyntax castExpr:
                RecordConversionOperatorDependencies(context, castExpr);
                break;
        }
    }

    private static void RecordCreationOrInitializerNode(MethodBodyDependencyContext context, SyntaxNode node)
    {
        switch (node)
        {
            case ConstructorInitializerSyntax ctorInit:
                RecordSymbolMethodDependency(context, ctorInit, DependencyKind.MethodCall);
                break;
            case PrimaryConstructorBaseTypeSyntax primaryBase:
                RecordSymbolMethodDependency(context, primaryBase, DependencyKind.MethodCall);
                break;
            case ObjectCreationExpressionSyntax creation:
                RecordSymbolMethodDependency(context, creation, DependencyKind.ObjectCreation);
                break;
            case ImplicitObjectCreationExpressionSyntax implicitCreation:
                RecordSymbolMethodDependency(context, implicitCreation, DependencyKind.ObjectCreation);
                break;
            case SimpleNameSyntax simpleName when !IsDirectInvocationCallee(simpleName):
                RecordSimpleNameDependencies(context, simpleName);
                break;
        }
    }

    private static void RecordInvocationDependencies(
        MethodBodyDependencyContext context,
        InvocationExpressionSyntax invocation)
    {
        var invInfo = context.SemanticModel.GetSymbolInfo(invocation);
        var invoked = invInfo.Symbol as IMethodSymbol
            ?? invInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (invoked is null)
        {
            return;
        }

        var invLoc = ToSourceLocation(invocation.GetLocation(), context.RootDir);
        RecordMethodTarget(context, invoked, DependencyKind.MethodCall, invLoc);
        SymbolReflectionResolver.TryRecordReflectedMethodTarget(
            invocation, invoked, context.SemanticModel,
            member => RecordMethodTarget(context, member, DependencyKind.MethodCall, invLoc));
    }

    private static void RecordForEachDependencies(
        MethodBodyDependencyContext context,
        CommonForEachStatementSyntax forEach)
    {
        var feInfo = context.SemanticModel.GetForEachStatementInfo(forEach);
        var feLoc = ToSourceLocation(forEach.GetLocation(), context.RootDir);
        if (feInfo.GetEnumeratorMethod is { } getEnum)
            RecordMethodTarget(context, getEnum, DependencyKind.MethodCall, feLoc);
        if (feInfo.MoveNextMethod is { } moveNext)
            RecordMethodTarget(context, moveNext, DependencyKind.MethodCall, feLoc);
        if (feInfo.CurrentProperty?.GetMethod is { } currentGet)
            RecordMethodTarget(context, currentGet, DependencyKind.MethodCall, feLoc);
        if (feInfo.DisposeMethod is { } dispose)
            RecordMethodTarget(context, dispose, DependencyKind.MethodCall, feLoc);
    }

    private static void RecordUserDefinedOperatorDependencies(
        MethodBodyDependencyContext context,
        SyntaxNode expression)
    {
        if (context.SemanticModel.GetSymbolInfo(expression).Symbol is IMethodSymbol op &&
            op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
        {
            RecordMethodTarget(context, op, DependencyKind.MethodCall,
                ToSourceLocation(expression.GetLocation(), context.RootDir));
        }
    }

    private static void RecordConversionOperatorDependencies(
        MethodBodyDependencyContext context,
        SyntaxNode expression)
    {
        if (context.SemanticModel.GetSymbolInfo(expression).Symbol is IMethodSymbol castConv &&
            castConv.MethodKind == MethodKind.Conversion)
        {
            RecordMethodTarget(context, castConv, DependencyKind.MethodCall,
                ToSourceLocation(expression.GetLocation(), context.RootDir));
        }
    }

    private static void RecordSymbolMethodDependency(
        MethodBodyDependencyContext context,
        SyntaxNode node,
        DependencyKind kind)
    {
        if (context.SemanticModel.GetSymbolInfo(node).Symbol is IMethodSymbol method)
        {
            RecordMethodTarget(context, method, kind, ToSourceLocation(node.GetLocation(), context.RootDir));
        }
    }

    private static void RecordSimpleNameDependencies(
        MethodBodyDependencyContext context,
        SimpleNameSyntax simpleName)
    {
        var nameSym = context.SemanticModel.GetSymbolInfo(simpleName).Symbol;
        if (nameSym is IMethodSymbol methodGroup)
        {
            RecordMethodTarget(context, methodGroup, DependencyKind.MethodCall,
                ToSourceLocation(simpleName.GetLocation(), context.RootDir));
        }
        else if (nameSym is IPropertySymbol extProp && extProp.ContainingType is { IsExtension: true })
        {
            var propLoc = ToSourceLocation(simpleName.GetLocation(), context.RootDir);
            foreach (var acc in GetAccessedExtensionPropertyMethods(simpleName, extProp))
            {
                RecordMethodTarget(context, acc, DependencyKind.MethodCall, propLoc);
            }
        }
    }

    private static void TryRecordUserDefinedConversionDependency(
        MethodBodyDependencyContext context,
        SyntaxNode node)
    {
        if (!context.HasUserDefinedConversions ||
            node is not ExpressionSyntax convExpr ||
            !CanHaveUserDefinedConversion(convExpr))
        {
            return;
        }

        var conv = context.SemanticModel.GetConversion(convExpr);
        if (conv.IsUserDefined && conv.MethodSymbol is { } userConv)
        {
            RecordMethodTarget(context, userConv, DependencyKind.MethodCall,
                ToSourceLocation(convExpr.GetLocation(), context.RootDir));
        }
    }

    private static bool CanHaveUserDefinedConversion(ExpressionSyntax expr)
    {
        var parent = expr.Parent;
        if (parent is TypeSyntax or BaseTypeSyntax or TypeArgumentListSyntax or TypeOfExpressionSyntax
            or NameColonSyntax or NameEqualsSyntax or AttributeSyntax)
        {
            return false;
        }
        return !IsNonConversionParent(expr, parent);
    }

    private static bool IsNonConversionParent(ExpressionSyntax expr, SyntaxNode? parent) => parent switch
    {
        ObjectCreationExpressionSyntax oc => ReferenceEquals(oc.Type, expr),
        VariableDeclarationSyntax vd => ReferenceEquals(vd.Type, expr),
        ParameterSyntax p => ReferenceEquals(p.Type, expr),
        PropertyDeclarationSyntax prop => ReferenceEquals(prop.Type, expr),
        MethodDeclarationSyntax m => ReferenceEquals(m.ReturnType, expr),
        InvocationExpressionSyntax inv => ReferenceEquals(inv.Expression, expr),
        MemberAccessExpressionSyntax ma => ReferenceEquals(ma.Name, expr),
        MemberBindingExpressionSyntax mb => ReferenceEquals(mb.Name, expr),
        AssignmentExpressionSyntax assign => ReferenceEquals(assign.Left, expr),
        _ => false
    };

    private sealed class MethodBodyDependencyContext(
        string sourceMethodId,
        HashSet<string> knownMethodIds,
        SemanticModel semanticModel,
        string rootDir,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName,
        bool hasUserDefinedConversions)
    {
        public string SourceMethodId { get; } = sourceMethodId;
        public HashSet<string> KnownMethodIds { get; } = knownMethodIds;
        public SemanticModel SemanticModel { get; } = semanticModel;
        public string RootDir { get; } = rootDir;
        public Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> Aggregator { get; } = aggregator;
        public IReadOnlyDictionary<string, string>? ProjectNameByAssemblyName { get; } = projectNameByAssemblyName;
        public bool HasUserDefinedConversions { get; } = hasUserDefinedConversions;
    }

    private static bool IsNameofInvocation(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } };

    private static bool IsDirectInvocationCallee(SimpleNameSyntax name)
    {
        if (name.Parent is InvocationExpressionSyntax inv && inv.Expression == name)
        {
            return true;
        }

        if (name.Parent is MemberAccessExpressionSyntax ma &&
            ma.Name == name &&
            ma.Parent is InvocationExpressionSyntax parentInv &&
            parentInv.Expression == ma)
        {
            return true;
        }

        if (name.Parent is MemberBindingExpressionSyntax mb &&
            mb.Name == name &&
            mb.Parent is InvocationExpressionSyntax conditionalInv &&
            conditionalInv.Expression == mb)
        {
            return true;
        }

        return false;
    }

    private static void RecordMethodTarget(
        MethodBodyDependencyContext context,
        IMethodSymbol targetMethod,
        DependencyKind kind,
        SourceLocation? location)
    {
        var targetId = ResolveKnownMethodId(
            targetMethod, context.KnownMethodIds, context.ProjectNameByAssemblyName);
        if (targetId is not null && !string.Equals(context.SourceMethodId, targetId, StringComparison.Ordinal))
        {
            AddEdge(context.Aggregator, context.SourceMethodId, targetId, kind, location);
        }
    }


    private static SourceLocation? GetBaseListLocation(
        INamedTypeSymbol sourceType,
        INamedTypeSymbol targetType,
        string rootDir,
        bool includeGenerated)
    {
        SourceLocation? anyBaseListLoc = null;
        var targetShortName = targetType.Name;
        foreach (var syntaxRef in sourceType.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            if (syntaxRef.GetSyntax() is TypeDeclarationSyntax td && td.BaseList is not null)
            {
                var baseListLoc = ToSourceLocation(td.BaseList.GetLocation(), rootDir);
                anyBaseListLoc ??= baseListLoc;
                foreach (var bt in td.BaseList.Types)
                {
                    if (bt.Type.ToString().Contains(targetShortName, StringComparison.Ordinal))
                    {
                        return ToSourceLocation(bt.GetLocation(), rootDir) ?? baseListLoc;
                    }
                }
            }
        }

        return anyBaseListLoc;
    }

    private static SourceLocation? GetAttributeLocation(
        AttributeData attr,
        SourceLocation? fallback,
        string rootDir,
        bool includeGenerated)
    {
        if (attr.ApplicationSyntaxReference is { } syntaxRef &&
            (includeGenerated || !GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree)))
        {
            var loc = ToSourceLocation(syntaxRef.GetSyntax().GetLocation(), rootDir);
            if (loc is not null)
            {
                return loc;
            }
        }

        return fallback;
    }

    private static void RecordAttributeDependencies(
        AttributeData attr,
        string sourceId,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        if (attr.AttributeClass is not null)
        {
            RecordReferencedType(sourceId, attr.AttributeClass, DependencyKind.Attribute, location, knownTypeIds, aggregator);
        }

        foreach (var arg in attr.ConstructorArguments)
        {
            RecordTypedConstantTypeDependencies(arg, sourceId, location, knownTypeIds, aggregator);
        }

        foreach (var named in attr.NamedArguments)
        {
            RecordTypedConstantTypeDependencies(named.Value, sourceId, location, knownTypeIds, aggregator);
        }
    }

    private static void RecordTypedConstantTypeDependencies(
        TypedConstant constant,
        string sourceId,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        if (constant.Kind == TypedConstantKind.Type && constant.Value is ITypeSymbol typeSymbol)
        {
            RecordReferencedType(sourceId, typeSymbol, DependencyKind.TypeReference, location, knownTypeIds, aggregator);
            return;
        }

        if (constant.Kind == TypedConstantKind.Array)
        {
            foreach (var element in constant.Values)
            {
                RecordTypedConstantTypeDependencies(element, sourceId, location, knownTypeIds, aggregator);
            }
        }
    }

    private static void ExtractMemberSignatureDependencies(
        INamedTypeSymbol sourceType,
        string sourceId,
        SourceLocation? primaryLoc,
        HashSet<string> knownTypeIds,
        string rootDir,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        bool includeGenerated = false)
    {
        var context = new TypeDependencyContext(sourceId, knownTypeIds, rootDir, null, aggregator, includeGenerated);
        ExtractTypeParameterDependencies(context, sourceType.TypeParameters, primaryLoc);
        foreach (var nested in sourceType.GetTypeMembers())
        {
            if (nested is not { IsExtension: true, ExtensionParameter: { } extParam }) continue;
            var extLoc = GetPrimaryLocation(nested, context.RootDir, context.IncludeGenerated) ?? primaryLoc;
            ExtractExtensionParameterDependencies(context, extParam, extLoc);
            ExtractTypeParameterDependencies(context, nested.TypeParameters, extLoc);
        }
        foreach (var member in GetEffectiveMembers(sourceType))
        {
            ExtractMemberSignatureDependencies(context, member, primaryLoc);
        }
    }

    private static void ExtractTypeParameterDependencies(
        TypeDependencyContext context,
        IEnumerable<ITypeParameterSymbol> typeParameters,
        SourceLocation? fallbackLoc)
    {
        foreach (var tp in typeParameters)
        {
            var tpLoc = GetPrimaryLocation(tp, context.RootDir, context.IncludeGenerated) ?? fallbackLoc;
            ExtractTypeParameterAttributesAndConstraints(context, tp, tpLoc);
        }
    }

    private static void ExtractTypeParameterAttributesAndConstraints(
        TypeDependencyContext context,
        ITypeParameterSymbol typeParameter,
        SourceLocation? location)
    {
        ExtractTypeAttributes(context, typeParameter.GetAttributes(), location);
        foreach (var constraint in typeParameter.ConstraintTypes)
        {
            RecordContextTypeDependency(context, constraint, DependencyKind.TypeReference, location);
        }
    }

    private static void ExtractExtensionParameterDependencies(
        TypeDependencyContext context,
        IParameterSymbol extParam,
        SourceLocation? extLoc)
    {
        var extParamLoc = GetPrimaryLocation(extParam, context.RootDir, context.IncludeGenerated) ?? extLoc;
        RecordContextTypeDependency(context, extParam.Type, DependencyKind.Parameter, extParamLoc);
        ExtractTypeAttributes(context, extParam.GetAttributes(), extParamLoc);
    }

    private static void ExtractMemberSignatureDependencies(
        TypeDependencyContext context,
        ISymbol member,
        SourceLocation? primaryLoc)
    {
        if (member.IsImplicitlyDeclared)
        {
            return;
        }

        if (IsGeneratedMemberSignature(member, context.IncludeGenerated))
        {
            return;
        }

        var memberLoc = GetPrimaryLocation(member, context.RootDir, context.IncludeGenerated) ?? primaryLoc;
        ExtractTypeAttributes(context, member.GetAttributes(), memberLoc);
        ExtractMemberSignature(context, member, memberLoc);
    }

    private static bool IsGeneratedMemberSignature(ISymbol member, bool includeGenerated) =>
        !includeGenerated &&
        member.DeclaringSyntaxReferences.Length > 0 &&
        member.DeclaringSyntaxReferences.All(r =>
            GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree) &&
            !GeneratedCodeClassifier.IsRazorGeneratedFilePath(r.SyntaxTree.FilePath));

    private static void ExtractMemberSignature(
        TypeDependencyContext context,
        ISymbol member,
        SourceLocation? memberLoc)
    {
        switch (member)
        {
            case IFieldSymbol field:
                RecordContextTypeDependency(context, field.Type, DependencyKind.FieldOrProperty, memberLoc);
                break;
            case IPropertySymbol prop:
                RecordContextTypeDependency(context, prop.Type, DependencyKind.FieldOrProperty, memberLoc);
                ExtractParameterDependencies(context, prop.Parameters, memberLoc);
                break;
            case IEventSymbol ev:
                RecordContextTypeDependency(context, ev.Type, DependencyKind.FieldOrProperty, memberLoc);
                break;
            case IMethodSymbol method:
                ExtractMethodSignatureDependencies(context, method, memberLoc);
                break;
        }
    }

    private static void ExtractMethodSignatureDependencies(
        TypeDependencyContext context,
        IMethodSymbol method,
        SourceLocation? memberLoc)
    {
        if (!method.ReturnsVoid)
        {
            RecordContextTypeDependency(context, method.ReturnType, DependencyKind.ReturnType, memberLoc);
        }
        ExtractTypeAttributes(context, method.GetReturnTypeAttributes(), memberLoc);
        ExtractParameterDependencies(context, method.Parameters, memberLoc);
        foreach (var methodTypeParameter in method.TypeParameters)
        {
            var tpLoc = GetPrimaryLocation(methodTypeParameter, context.RootDir, context.IncludeGenerated) ?? memberLoc;
            ExtractTypeParameterAttributesAndConstraints(context, methodTypeParameter, tpLoc);
        }
    }

    private static void ExtractParameterDependencies(
        TypeDependencyContext context,
        IEnumerable<IParameterSymbol> parameters,
        SourceLocation? fallbackLoc)
    {
        foreach (var param in parameters)
        {
            var paramLoc = GetPrimaryLocation(param, context.RootDir, context.IncludeGenerated) ?? fallbackLoc;
            RecordContextTypeDependency(context, param.Type, DependencyKind.Parameter, paramLoc);
            ExtractTypeAttributes(context, param.GetAttributes(), paramLoc);
        }
    }

    private static void ExtractTypeAttributes(
        TypeDependencyContext context,
        IEnumerable<AttributeData> attributes,
        SourceLocation? fallbackLoc)
    {
        foreach (var attr in attributes)
        {
            var attrLoc = GetAttributeLocation(attr, fallbackLoc, context.RootDir, context.IncludeGenerated);
            RecordContextAttributeDependencies(context, attr, attrLoc);
        }
    }

    private static void RecordContextAttributeDependencies(
        TypeDependencyContext context,
        AttributeData attr,
        SourceLocation? location) =>
        RecordAttributeDependencies(attr, context.SourceId, location, context.KnownTypeIds, context.Aggregator);

    private static void RecordContextTypeDependency(
        TypeDependencyContext context,
        ITypeSymbol targetType,
        DependencyKind kind,
        SourceLocation? location) =>
        RecordReferencedType(context.SourceId, targetType, kind, location, context.KnownTypeIds, context.Aggregator);

    private sealed class TypeDependencyContext(
        string sourceId,
        HashSet<string> knownTypeIds,
        string rootDir,
        Func<SyntaxTree, SemanticModel>? getSemanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        bool includeGenerated)
    {
        public string SourceId { get; } = sourceId;
        public HashSet<string> KnownTypeIds { get; } = knownTypeIds;
        public string RootDir { get; } = rootDir;
        public Func<SyntaxTree, SemanticModel>? GetSemanticModel { get; } = getSemanticModel;
        public Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> Aggregator { get; } = aggregator;
        public bool IncludeGenerated { get; } = includeGenerated;
    }

    private static void ExtractTypeBodyDependencies(
        INamedTypeSymbol sourceType,
        string sourceId,
        HashSet<string> knownTypeIds,
        string rootDir,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        bool includeGenerated = false)
    {
        var context = new TypeDependencyContext(sourceId, knownTypeIds, rootDir, getSemanticModel, aggregator, includeGenerated);
        foreach (var syntaxRef in sourceType.DeclaringSyntaxReferences)
        {
            ExtractTypeBodyFromSyntaxReference(context, syntaxRef);
        }
    }

    private static void ExtractTypeBodyFromSyntaxReference(TypeDependencyContext context, SyntaxReference syntaxRef)
    {
        var isRazorGen = GeneratedCodeClassifier.IsRazorGeneratedFilePath(syntaxRef.SyntaxTree.FilePath);
        if (!context.IncludeGenerated && !isRazorGen && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
        {
            return;
        }

        var declSyntax = syntaxRef.GetSyntax();
        if (!context.IncludeGenerated && !isRazorGen && GeneratedCodeClassifier.IsGeneratedSyntaxNode(declSyntax))
        {
            return;
        }

        var semanticModel = context.GetSemanticModel!(syntaxRef.SyntaxTree);
        foreach (var node in declSyntax.DescendantNodes(descendIntoChildren: n =>
                     ShouldDescendIntoNode(declSyntax, n)))
        {
            RecordTypeBodyMemberSymbolDependency(context, semanticModel, node);
            RecordTypeBodyOperatorDependency(context, semanticModel, node);
            RecordTypeBodyReferenceDependency(context, semanticModel, node);
            TryRecordTypeBodyConversionDependency(context, semanticModel, node);
        }
    }

    private static void RecordTypeBodyMemberSymbolDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        SyntaxNode node)
    {
        switch (node)
        {
            case AttributeSyntax attrSyntax:
                RecordTypeBodyAttributeSyntax(context, semanticModel, attrSyntax);
                break;
            case ObjectCreationExpressionSyntax creation:
                RecordCreationTypeDependency(context, semanticModel, creation);
                break;
            case ImplicitObjectCreationExpressionSyntax implicitCreation:
                RecordCreationTypeDependency(context, semanticModel, implicitCreation);
                break;
            case InvocationExpressionSyntax invocation:
                RecordInvocationTypeBodyDependency(context, semanticModel, invocation);
                break;
            case CastExpressionSyntax castExpr:
                RecordCastTypeBodyDependency(context, semanticModel, castExpr);
                break;
        }
    }

    private static void RecordTypeBodyOperatorDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        SyntaxNode node)
    {
        switch (node)
        {
            case BinaryExpressionSyntax binExpr:
                RecordTypeBodyOperatorTypeDependency(context, semanticModel, binExpr);
                break;
            case PrefixUnaryExpressionSyntax prefixExpr:
                RecordTypeBodyOperatorTypeDependency(context, semanticModel, prefixExpr);
                break;
            case PostfixUnaryExpressionSyntax postfixExpr:
                RecordTypeBodyOperatorTypeDependency(context, semanticModel, postfixExpr);
                break;
        }
    }

    private static void RecordTypeBodyReferenceDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        SyntaxNode node)
    {
        switch (node)
        {
            case MemberAccessExpressionSyntax memberAccess:
                RecordMemberAccessTypeBodyDependency(context, semanticModel, memberAccess);
                break;
            case MemberBindingExpressionSyntax memberBinding:
                RecordMemberBindingTypeBodyDependency(context, semanticModel, memberBinding);
                break;
            case QualifiedNameSyntax qualifiedName:
                RecordQualifiedNameTypeBodyDependency(context, semanticModel, qualifiedName);
                break;
            case GenericNameSyntax genericName:
                RecordGenericNameTypeBodyDependency(context, semanticModel, genericName);
                break;
            case IdentifierNameSyntax identifier:
                RecordIdentifierNameTypeBodyDependency(context, semanticModel, identifier);
                break;
        }
    }

    private static void RecordTypeBodyAttributeSyntax(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        AttributeSyntax attrSyntax)
    {
        // Type, member, property-parameter, return, and parameter attributes are already recorded with
        // exact multiplicity by ExtractTypeDependencies / ExtractMemberSignatureDependencies.
        // Only walk AttributeSyntax inside local functions or lambdas here so Roslyn does not double-count.
        if (!attrSyntax.Ancestors().Any(a => a is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
        {
            return;
        }

        var attrType = semanticModel.GetTypeInfo(attrSyntax).Type
            ?? semanticModel.GetSymbolInfo(attrSyntax).Symbol?.ContainingType;
        if (attrType is not null)
        {
            RecordContextTypeDependency(context, attrType, DependencyKind.Attribute,
                ToSourceLocation(attrSyntax.GetLocation(), context.RootDir));
        }
    }

    private static void RecordCreationTypeDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        ExpressionSyntax creation)
    {
        var createdType = semanticModel.GetTypeInfo(creation).Type;
        if (createdType is not null)
        {
            RecordContextTypeDependency(context, createdType, DependencyKind.ObjectCreation,
                ToSourceLocation(creation.GetLocation(), context.RootDir));
        }
    }

    private static void RecordInvocationTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        InvocationExpressionSyntax invocation)
    {
        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
        if (methodSymbol is null)
        {
            return;
        }

        var invLoc = ToSourceLocation(invocation.GetLocation(), context.RootDir);
        if (methodSymbol.ContainingType is not null)
        {
            RecordContextTypeDependency(context, methodSymbol.ContainingType, DependencyKind.MethodCall, invLoc);
        }

        foreach (var typeArg in methodSymbol.TypeArguments)
        {
            RecordContextTypeDependency(context, typeArg, DependencyKind.GenericArgument, invLoc);
        }
    }

    private static void RecordTypeBodyOperatorTypeDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        SyntaxNode expression)
    {
        if (semanticModel.GetSymbolInfo(expression).Symbol is IMethodSymbol op &&
            op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion &&
            op.ContainingType is not null)
        {
            RecordContextTypeDependency(context, op.ContainingType, DependencyKind.MethodCall,
                ToSourceLocation(expression.GetLocation(), context.RootDir));
        }
    }

    private static void RecordMemberAccessTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        MemberAccessExpressionSyntax memberAccess)
    {
        var exprSymbol = semanticModel.GetSymbolInfo(memberAccess.Expression).Symbol;
        if (exprSymbol is INamedTypeSymbol receiverType)
        {
            // Captures static member / const / enum / nested-type access like `Registry.Instance`,
            // `TaxRate.Value`, `Ns.Registry.Instance`, and `Generic<T>.Member`.
            var isDirectSameTypeInvocation =
                memberAccess.Parent is InvocationExpressionSyntax parentInv &&
                parentInv.Expression == memberAccess &&
                !receiverType.IsGenericType;
            if (!isDirectSameTypeInvocation)
            {
                RecordContextTypeDependency(context, receiverType, DependencyKind.TypeReference,
                    ToSourceLocation(memberAccess.Expression.GetLocation(), context.RootDir));
            }
        }
        else if (memberAccess.Parent is not InvocationExpressionSyntax)
        {
            var memberSymbol = semanticModel.GetSymbolInfo(memberAccess).Symbol;
            if (memberSymbol is IFieldSymbol or IPropertySymbol or IEventSymbol &&
                memberSymbol.ContainingType is not null)
            {
                RecordContextTypeDependency(context, memberSymbol.ContainingType, DependencyKind.FieldOrProperty,
                    ToSourceLocation(memberAccess.GetLocation(), context.RootDir));
            }
        }
    }

    private static void RecordMemberBindingTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        MemberBindingExpressionSyntax memberBinding)
    {
        if (memberBinding.Parent is InvocationExpressionSyntax)
        {
            return;
        }

        var memberSymbol = semanticModel.GetSymbolInfo(memberBinding).Symbol;
        if (memberSymbol is IFieldSymbol or IPropertySymbol or IEventSymbol &&
            memberSymbol.ContainingType is not null)
        {
            RecordContextTypeDependency(context, memberSymbol.ContainingType, DependencyKind.FieldOrProperty,
                ToSourceLocation(memberBinding.GetLocation(), context.RootDir));
        }
    }

    private static void RecordQualifiedNameTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        QualifiedNameSyntax qualifiedName)
    {
        if (qualifiedName.Parent is QualifiedNameSyntax)
        {
            return;
        }

        if (semanticModel.GetSymbolInfo(qualifiedName).Symbol is INamedTypeSymbol qualifiedType)
        {
            RecordContextTypeDependency(context, qualifiedType, DependencyKind.TypeReference,
                ToSourceLocation(qualifiedName.GetLocation(), context.RootDir));
        }
    }

    private static void RecordGenericNameTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        GenericNameSyntax genericName)
    {
        if (genericName.Parent is QualifiedNameSyntax or MemberAccessExpressionSyntax)
        {
            return;
        }

        if (semanticModel.GetSymbolInfo(genericName).Symbol is INamedTypeSymbol genericType)
        {
            RecordContextTypeDependency(context, genericType, DependencyKind.TypeReference,
                ToSourceLocation(genericName.GetLocation(), context.RootDir));
        }
    }

    private static void RecordCastTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        CastExpressionSyntax castExpr)
    {
        if (semanticModel.GetSymbolInfo(castExpr).Symbol is IMethodSymbol castConv &&
            castConv.MethodKind == MethodKind.Conversion &&
            castConv.ContainingType is not null)
        {
            RecordContextTypeDependency(context, castConv.ContainingType, DependencyKind.MethodCall,
                ToSourceLocation(castExpr.GetLocation(), context.RootDir));
        }
    }

    private static void RecordIdentifierNameTypeBodyDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        IdentifierNameSyntax identifier)
    {
        if (identifier.Parent is QualifiedNameSyntax or MemberAccessExpressionSyntax)
        {
            return;
        }

        var idSymbol = semanticModel.GetSymbolInfo(identifier).Symbol;
        if (idSymbol is INamedTypeSymbol referencedType)
        {
            RecordContextTypeDependency(context, referencedType, DependencyKind.TypeReference,
                ToSourceLocation(identifier.GetLocation(), context.RootDir));
        }
        else if (idSymbol is IFieldSymbol or IPropertySymbol or IEventSymbol &&
                 idSymbol.IsStatic &&
                 idSymbol.ContainingType is not null)
        {
            // Captures `using static TaxRate;` followed by `Value`
            RecordContextTypeDependency(context, idSymbol.ContainingType, DependencyKind.TypeReference,
                ToSourceLocation(identifier.GetLocation(), context.RootDir));
        }
    }

    private static void TryRecordTypeBodyConversionDependency(
        TypeDependencyContext context,
        SemanticModel semanticModel,
        SyntaxNode node)
    {
        if (s_skipUserDefinedConversionChecks)
        {
            return;
        }

        if (node is not ExpressionSyntax convExpr || !CanHaveUserDefinedConversion(convExpr))
        {
            return;
        }

        var conv = semanticModel.GetConversion(convExpr);
        if (conv.IsUserDefined && conv.MethodSymbol?.ContainingType is { } convOwner)
        {
            RecordContextTypeDependency(context, convOwner, DependencyKind.MethodCall,
                ToSourceLocation(convExpr.GetLocation(), context.RootDir));
        }
    }

    public static void RecordReferencedType(
        string sourceId,
        ITypeSymbol targetType,
        DependencyKind kind,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        if (targetType is IArrayTypeSymbol arrayType)
        {
            RecordReferencedType(sourceId, arrayType.ElementType, kind, location, knownTypeIds, aggregator);
            return;
        }

        if (targetType is IPointerTypeSymbol pointerType)
        {
            RecordReferencedType(sourceId, pointerType.PointedAtType, kind, location, knownTypeIds, aggregator);
            return;
        }

        if (targetType is IFunctionPointerTypeSymbol fnPtr)
        {
            RecordFunctionPointerType(sourceId, fnPtr, kind, location, knownTypeIds, aggregator);
            return;
        }

        if (targetType is INamedTypeSymbol named)
        {
            RecordNamedTypeReferences(sourceId, named, kind, location, knownTypeIds, aggregator);
        }
    }

    private static void RecordFunctionPointerType(
        string sourceId,
        IFunctionPointerTypeSymbol fnPtr,
        DependencyKind kind,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        if (!fnPtr.Signature.ReturnsVoid)
        {
            RecordReferencedType(sourceId, fnPtr.Signature.ReturnType, kind, location, knownTypeIds, aggregator);
        }
        foreach (var p in fnPtr.Signature.Parameters)
        {
            RecordReferencedType(sourceId, p.Type, DependencyKind.Parameter, location, knownTypeIds, aggregator);
        }
    }

    private static void RecordNamedTypeReferences(
        string sourceId,
        INamedTypeSymbol named,
        DependencyKind kind,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        // Redirect C# 14 extension block synthetic container types to their enclosing static class
        var effectiveNamed = named.IsExtension && named.ContainingType is { } extOwner ? extOwner : named;
        var original = effectiveNamed.OriginalDefinition;
        var origAsm = original.ContainingAssembly?.Name;
        var mayBeInSolution = MayBeInSolution(original, origAsm);
        if (mayBeInSolution)
        {
            RecordNamedTypeInSolution(sourceId, original, origAsm, kind, location, knownTypeIds, aggregator);
        }

        var belongsToSolutionProject = BelongsToSolutionProject(origAsm);
        var declaredInSource = original.Locations.Any(l => l.IsInSource);
        if (!belongsToSolutionProject &&
            !declaredInSource &&
            !knownTypeIds.Contains(GetTypeId(original)))
        {
            RecordExternalDependency(sourceId, original, kind, location, aggregator);
        }

        RecordEnclosingAndTypeArguments(sourceId, named, mayBeInSolution, location, knownTypeIds, aggregator);
    }

    private static bool MayBeInSolution(INamedTypeSymbol original, string? origAsm) =>
        original.SpecialType == SpecialType.None &&
        (s_projectByAssemblyName is null ||
         s_projectByAssemblyName.Count == 0 ||
         origAsm is null ||
         s_projectByAssemblyName.ContainsKey(origAsm));

    private static bool BelongsToSolutionProject(string? origAsm) =>
        origAsm is not null &&
        s_projectByAssemblyName is { Count: > 0 } &&
        s_projectByAssemblyName.ContainsKey(origAsm);

    private static void RecordNamedTypeInSolution(
        string sourceId,
        INamedTypeSymbol original,
        string? origAsm,
        DependencyKind kind,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        var rawTargetId = GetTypeId(original);
        var targetId = ResolveKnownTypeId(rawTargetId, origAsm, knownTypeIds);
        if (!string.Equals(sourceId, targetId, StringComparison.Ordinal) && knownTypeIds.Contains(targetId))
        {
            AddEdge(aggregator, sourceId, targetId, kind, location);
        }
    }

    private static string ResolveKnownTypeId(string rawId, string? origAsm, HashSet<string> knownTypeIds)
    {
        if (knownTypeIds.Contains(rawId) ||
            s_projectByAssemblyName is null ||
            origAsm is null ||
            !s_projectByAssemblyName.TryGetValue(origAsm, out var targetProj))
        {
            return rawId;
        }

        var qualified = $"{targetProj}::{rawId}";
        return knownTypeIds.Contains(qualified) ? qualified : rawId;
    }

    private static void RecordEnclosingAndTypeArguments(
        string sourceId,
        INamedTypeSymbol named,
        bool mayBeInSolution,
        SourceLocation? location,
        HashSet<string> knownTypeIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator)
    {
        for (var cur = named; cur is not null; cur = cur.ContainingType)
        {
            if (!ReferenceEquals(cur, named) && !cur.IsExtension && mayBeInSolution)
            {
                var outerOrig = cur.OriginalDefinition;
                var outerRawId = GetTypeId(outerOrig);
                var outerId = ResolveKnownTypeId(outerRawId, outerOrig.ContainingAssembly?.Name, knownTypeIds);
                if (!string.Equals(sourceId, outerId, StringComparison.Ordinal) && knownTypeIds.Contains(outerId))
                {
                    AddEdge(aggregator, sourceId, outerId, DependencyKind.TypeReference, location);
                }
            }

            foreach (var typeArg in cur.TypeArguments)
            {
                RecordReferencedType(sourceId, typeArg, DependencyKind.GenericArgument, location, knownTypeIds, aggregator);
            }
        }
    }

    public static void AddEdge(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        string fromId,
        string toId,
        DependencyKind kind,
        SourceLocation? location)
    {
        var key = (fromId, toId, kind);
        if (aggregator.TryGetValue(key, out var existing))
        {
            var bestLocation = existing.Location;
            if (bestLocation is null ||
                (location is not null &&
                 (GeneratedCodeClassifier.IsRazorGeneratedFilePath(bestLocation.FilePath) ||
                  GeneratedCodeClassifier.IsGeneratedFilePath(bestLocation.FilePath)) &&
                 !GeneratedCodeClassifier.IsRazorGeneratedFilePath(location.FilePath) &&
                 !GeneratedCodeClassifier.IsGeneratedFilePath(location.FilePath)))
            {
                bestLocation = location;
            }
            aggregator[key] = (existing.Weight + 1, bestLocation);
        }
        else
        {
            aggregator[key] = (1, location);
        }
    }


    public static HashSet<string> CollectDebuggerDisplayMethodNames(INamedTypeSymbol type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attr in type.GetAttributes())
        {
            var attrName = attr.AttributeClass?.Name;
            if (!string.Equals(attrName, "DebuggerDisplayAttribute", StringComparison.Ordinal) &&
                !string.Equals(attrName, "DebuggerDisplay", StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length > 0 &&
                attr.ConstructorArguments[0].Value is string fmt &&
                !string.IsNullOrEmpty(fmt))
            {
                foreach (System.Text.RegularExpressions.Match m in
                         System.Text.RegularExpressions.Regex.Matches(fmt, @"\{(?:[^\{\}]*?\.)?([A-Za-z_][A-Za-z0-9_]*)\s*\("))
                {
                    names.Add(m.Groups[1].Value);
                }
            }
        }
        return names;
    }

    /// <summary>
    /// Scans source-generated syntax trees (excluding NuGet contentFiles) for calls/instantiations targeting
    /// user-authored methods and types so dead-code analysis preserves reachability from source generators
    /// (e.g., Zomp.SyncMethodGenerator, Vogen) without polluting metrics or node counts with generated nodes.
    /// </summary>
    public static (HashSet<string> MethodIds, HashSet<string> TypeIds) CollectUserTargetsCalledFromGeneratedTrees(
        Compilation compilation,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var collection = new GeneratedTargetCollection(knownTypeIds, knownMethodIds, projectNameByAssemblyName);
        foreach (var tree in compilation.SyntaxTrees)
        {
            CollectTargetsFromGeneratedTree(collection, tree, getSemanticModel);
        }
        return (collection.CalledMethods, collection.ReferencedTypes);
    }

    private static void CollectTargetsFromGeneratedTree(
        GeneratedTargetCollection collection,
        SyntaxTree tree,
        Func<SyntaxTree, SemanticModel> getSemanticModel)
    {
        if (GeneratedCodeClassifier.IsNuGetContentFilePath(tree.FilePath))
        {
            return;
        }

        if (!GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
        {
            return;
        }

        // Razor generated trees are already handled separately.
        if (GeneratedCodeClassifier.IsRazorGeneratedFilePath(tree.FilePath))
        {
            return;
        }

        var root = tree.GetRoot();
        SemanticModel? semModel = null;
        foreach (var node in root.DescendantNodes())
        {
            RecordGeneratedTreeNode(collection, node, tree, getSemanticModel, ref semModel);
        }
    }

    private static void RecordGeneratedTreeNode(
        GeneratedTargetCollection collection,
        SyntaxNode node,
        SyntaxTree tree,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        ref SemanticModel? semModel)
    {
        switch (node)
        {
            case InvocationExpressionSyntax inv when !IsNameofInvocation(inv):
                RecordGeneratedInvocationTarget(
                    collection, inv, GetGeneratedSemanticModel(tree, getSemanticModel, ref semModel));
                break;
            case ObjectCreationExpressionSyntax creation:
                RecordGeneratedMethod(
                    collection,
                    GetGeneratedSemanticModel(tree, getSemanticModel, ref semModel).GetSymbolInfo(creation).Symbol as IMethodSymbol);
                break;
            case ImplicitObjectCreationExpressionSyntax implCreation:
                RecordGeneratedMethod(
                    collection,
                    GetGeneratedSemanticModel(tree, getSemanticModel, ref semModel).GetSymbolInfo(implCreation).Symbol as IMethodSymbol);
                break;
            case SimpleNameSyntax simpleName when !IsDirectInvocationCallee(simpleName):
                RecordGeneratedSimpleNameTarget(
                    collection, simpleName, GetGeneratedSemanticModel(tree, getSemanticModel, ref semModel));
                break;
        }
    }

    private static SemanticModel GetGeneratedSemanticModel(
        SyntaxTree tree,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        ref SemanticModel? semModel)
    {
        semModel ??= getSemanticModel(tree);
        return semModel!;
    }

    private static void RecordGeneratedInvocationTarget(
        GeneratedTargetCollection collection,
        InvocationExpressionSyntax invocation,
        SemanticModel semanticModel)
    {
        var info = semanticModel.GetSymbolInfo(invocation);
        RecordGeneratedMethod(collection, info.Symbol as IMethodSymbol
            ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault());
    }

    private static void RecordGeneratedSimpleNameTarget(
        GeneratedTargetCollection collection,
        SimpleNameSyntax simpleName,
        SemanticModel semanticModel)
    {
        if (semanticModel.GetSymbolInfo(simpleName).Symbol is IMethodSymbol methodGroup)
        {
            RecordGeneratedMethod(collection, methodGroup);
        }
    }

    private static void RecordGeneratedMethod(GeneratedTargetCollection collection, IMethodSymbol? sym)
    {
        if (sym is null) return;
        if (collection.KnownMethodIds.Count > 0)
        {
            var id = ResolveKnownMethodId(sym, collection.KnownMethodIds, collection.ProjectNameByAssemblyName);
            if (id is not null) collection.CalledMethods.Add(id);
        }
        if (sym.ContainingType is { } ct)
        {
            var tid = GetTypeId(ct);
            if (collection.KnownTypeIds.Contains(tid)) collection.ReferencedTypes.Add(tid);
        }
    }

    private sealed class GeneratedTargetCollection(
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName)
    {
        public HashSet<string> KnownTypeIds { get; } = knownTypeIds;
        public HashSet<string> KnownMethodIds { get; } = knownMethodIds;
        public IReadOnlyDictionary<string, string>? ProjectNameByAssemblyName { get; } = projectNameByAssemblyName;
        public HashSet<string> CalledMethods { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReferencedTypes { get; } = new(StringComparer.Ordinal);
    }

    public static SourceLocation? GetPrimaryLocation(ISymbol symbol, string rootDir, bool includeGenerated = false) =>
        SymbolLocationHelper.GetPrimaryLocation(symbol, rootDir, includeGenerated);

    public static SourceLocation? ToSourceLocation(Location location, string rootDir) =>
        SymbolLocationHelper.ToSourceLocation(location, rootDir);

    public static string MakeRelativePath(string rootDir, string path) =>
        SymbolLocationHelper.MakeRelativePath(rootDir, path);
}

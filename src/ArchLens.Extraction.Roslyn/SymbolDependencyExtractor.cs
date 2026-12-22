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
            var extOwnerId = GetTypeId(extOwner);
            var typeParams = new List<string>();
            foreach (var tp in original.ContainingType.TypeParameters) typeParams.Add(tp.Name);
            foreach (var tp in original.TypeParameters) typeParams.Add(tp.Name);
            var typeParamSuffix = typeParams.Count > 0 ? $"<{string.Join(", ", typeParams)}>" : string.Empty;

            var paramTypes = new List<string>(original.Parameters.Length + 1);
            if (!original.IsStatic && original.ContainingType.ExtensionParameter is { } extParam)
            {
                var extRefPrefix = extParam.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    RefKind.RefReadOnlyParameter => "ref readonly ",
                    _ => ""
                };
                paramTypes.Add(extRefPrefix + extParam.Type.ToDisplayString(ConstructedTypeIdFormat));
            }
            var staticExtReceiverPrefix = original.IsStatic && original.ContainingType.ExtensionParameter is { } staticExtParam
                ? $"extension({staticExtParam.Type.ToDisplayString(ConstructedTypeIdFormat)})."
                : string.Empty;
            foreach (var p in original.Parameters)
            {
                paramTypes.Add((p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    RefKind.RefReadOnlyParameter => "ref readonly ",
                    _ => p.IsParams ? "params " : ""
                }) + p.Type.ToDisplayString(ConstructedTypeIdFormat));
            }
            return $"{extOwnerId}.{staticExtReceiverPrefix}{original.Name}{typeParamSuffix}({string.Join(", ", paramTypes)})";
        }

        if (original.MethodKind == MethodKind.LocalFunction &&
            original.ContainingType is { } localFuncOwner &&
            original.ContainingSymbol is IMethodSymbol { Name: "<Main>$" })
        {
            var ownerId = GetTypeId(localFuncOwner);
            var typeParamSuffix = original.TypeParameters.Length > 0
                ? $"<{string.Join(", ", original.TypeParameters.Select(tp => tp.Name))}>"
                : string.Empty;
            var paramList = string.Join(", ", original.Parameters.Select(p =>
                (p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    RefKind.RefReadOnlyParameter => "ref readonly ",
                    _ => p.IsParams ? "params " : ""
                }) + p.Type.ToDisplayString(ConstructedTypeIdFormat)));
            return $"{ownerId}.{original.Name}{typeParamSuffix}({paramList})";
        }

        if (original.MethodKind == MethodKind.ExplicitInterfaceImplementation && original.ContainingType is { } expOwner)
        {
            var ownerId = GetTypeId(expOwner);
            var typeParamSuffix = original.TypeParameters.Length > 0
                ? $"<{string.Join(", ", original.TypeParameters.Select(tp => tp.Name))}>"
                : string.Empty;
            var paramList = string.Join(", ", original.Parameters.Select(p =>
                (p.RefKind switch
                {
                    RefKind.Ref => "ref ",
                    RefKind.Out => "out ",
                    RefKind.In => "in ",
                    RefKind.RefReadOnlyParameter => "ref readonly ",
                    _ => p.IsParams ? "params " : ""
                }) + p.Type.ToDisplayString(ConstructedTypeIdFormat)));
            return $"{ownerId}.{original.Name}{typeParamSuffix}({paramList})";
        }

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
        catch
        {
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
        var totalLines = 0;
        var totalCyclomatic = 0;
        var maxCyclomatic = 0;
        var totalCognitive = 0;
        var maxCognitive = 0;
        var effectiveTypeId = typeId ?? GetTypeId(type);
        var scoredMethods = new List<MethodSummaryInfo>();
        var peakCandidates = new List<MethodSummaryInfo>();

        string ResolveMethodId(IMethodSymbol? sym, string fallbackName) =>
            sym is not null
                ? (formatMethodId is not null ? formatMethodId(sym) : GetMethodId(sym))
                : $"{effectiveTypeId}.{fallbackName}()";

        SourceLocation? ResolveLoc(Location loc) =>
            string.IsNullOrWhiteSpace(rootDir) ? null : ToSourceLocation(loc, rootDir);

        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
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

            var span = syntax.GetLocation().GetLineSpan();
            var endLine = span.EndLinePosition.Line;
            if (syntax is CompilationUnitSyntax && span.EndLinePosition.Character == 0 && endLine > span.StartLinePosition.Line)
            {
                endLine--;
            }
            totalLines += Math.Max(1, endLine - span.StartLinePosition.Line + 1);

            if (syntax is CompilationUnitSyntax compilationUnit)
            {
                // Partition top-level statements so each top-level local function is scored as its own root
                // and <Main>$ is scored only over non-local-function statements.
                var globalStatements = compilationUnit.Members.OfType<GlobalStatementSyntax>().ToList();
                if (globalStatements.Count > 0)
                {
                    var topLevelSemModel = getSemanticModel?.Invoke(syntaxRef.SyntaxTree);
                    var mainStatements = new List<GlobalStatementSyntax>();
                    var localFuncs = new List<LocalFunctionStatementSyntax>();
                    foreach (var gs in globalStatements)
                    {
                        if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs)) continue;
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
                        var topLevelCc = 1;
                        var topLevelCog = 0;
                        foreach (var gs in mainStatements)
                        {
                            topLevelCc += CyclomaticComplexityWalker.Calculate(gs) - 1;
                            topLevelCog += CognitiveComplexityWalker.Calculate(gs, semanticModel: topLevelSemModel);
                        }

                        totalCyclomatic += topLevelCc;
                        totalCognitive += topLevelCog;
                        if (topLevelCc > maxCyclomatic) maxCyclomatic = topLevelCc;
                        if (topLevelCog > maxCognitive) maxCognitive = topLevelCog;

                        var mainLines = 1;
                        SourceLocation? mainLoc = null;
                        if (mainStatements.Count > 0)
                        {
                            var firstSpan = mainStatements[0].GetLocation().GetLineSpan();
                            var lastSpan = mainStatements[^1].GetLocation().GetLineSpan();
                            mainLines = Math.Max(1, lastSpan.EndLinePosition.Line - firstSpan.StartLinePosition.Line + 1);
                            mainLoc = ResolveLoc(mainStatements[0].GetLocation());
                        }
                        var mainSym = type.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => m.Name == "<Main>$");
                        var mainInfo = new MethodSummaryInfo(
                            ResolveMethodId(mainSym, "<Main>$"), "<Main>$", topLevelCc, topLevelCog, mainLines, mainLoc);
                        scoredMethods.Add(mainInfo);
                        peakCandidates.Add(mainInfo);
                    }

                    foreach (var lf in localFuncs)
                    {
                        var lfSym = topLevelSemModel?.GetDeclaredSymbol(lf) as IMethodSymbol;
                        var lfCc = CyclomaticComplexityWalker.Calculate(lf);
                        var lfCog = CognitiveComplexityWalker.Calculate(lf, lf.Identifier.ValueText, lf.ParameterList.Parameters.Count, topLevelSemModel, lfSym);
                        totalCyclomatic += lfCc;
                        totalCognitive += lfCog;
                        if (lfCc > maxCyclomatic) maxCyclomatic = lfCc;
                        if (lfCog > maxCognitive) maxCognitive = lfCog;

                        var lfSpan = lf.GetLocation().GetLineSpan();
                        var lfLines = Math.Max(1, lfSpan.EndLinePosition.Line - lfSpan.StartLinePosition.Line + 1);
                        var lfInfo = new MethodSummaryInfo(
                            ResolveMethodId(lfSym, lf.Identifier.ValueText),
                            lf.Identifier.ValueText,
                            lfCc,
                            lfCog,
                            lfLines,
                            ResolveLoc(lf.GetLocation()));
                        scoredMethods.Add(lfInfo);
                        peakCandidates.Add(lfInfo);
                    }
                }
                continue;
            }

            // Do not descend into nested type declarations so their complexity is not double-counted.
            // Skip bodyless auto-property accessors (get; set; / get; init;) so plain DTOs/records are not inflated.
            var executables = syntax
                .DescendantNodes(descendIntoChildren: n => ShouldDescendIntoNode(syntax, n))
                .Where(n => n is BaseMethodDeclarationSyntax { Body: not null }
                         or BaseMethodDeclarationSyntax { ExpressionBody: not null }
                         or AccessorDeclarationSyntax { Body: not null }
                         or AccessorDeclarationSyntax { ExpressionBody: not null }
                         or PropertyDeclarationSyntax { ExpressionBody: not null }
                         or IndexerDeclarationSyntax { ExpressionBody: not null })
                .ToList();

            var semModel = getSemanticModel?.Invoke(syntaxRef.SyntaxTree);
            if (syntax is TypeDeclarationSyntax primaryTypeDecl && primaryTypeDecl.ParameterList is not null)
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
                totalCyclomatic += initCc;
                totalCognitive += initCog;
                if (initCc > maxCyclomatic) maxCyclomatic = initCc;
                if (initCog > maxCognitive) maxCognitive = initCog;

                var pSpan = primaryTypeDecl.ParameterList.GetLocation().GetLineSpan();
                var pLines = Math.Max(1, pSpan.EndLinePosition.Line - pSpan.StartLinePosition.Line + 1);
                var primaryCtorSym = type.InstanceConstructors.FirstOrDefault(c =>
                    c.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is TypeDeclarationSyntax));
                var ctorInfo = new MethodSummaryInfo(
                    ResolveMethodId(primaryCtorSym, ".ctor"),
                    ".ctor",
                    initCc,
                    initCog,
                    pLines,
                    ResolveLoc(primaryTypeDecl.ParameterList.GetLocation()));
                scoredMethods.Add(ctorInfo);
                peakCandidates.Add(ctorInfo);
            }

            foreach (var execNode in executables)
            {
                if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(execNode))
                {
                    continue;
                }

                // Do not let synthetic Razor BuildRenderTree markup branching inflate peak method complexity.
                var isSyntheticRenderTree = execNode is MethodDeclarationSyntax { Identifier.ValueText: "BuildRenderTree" } &&
                    GeneratedCodeClassifier.IsRazorGeneratedFilePath(syntaxRef.SyntaxTree.FilePath);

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
                totalCyclomatic += cc;
                totalCognitive += cog;
                if (!isSyntheticRenderTree)
                {
                    if (cc > maxCyclomatic) maxCyclomatic = cc;
                    if (cog > maxCognitive) maxCognitive = cog;

                    var shortName = ExtractExecutableShortName(execNode, declSym);
                    var execSpan = execNode.GetLocation().GetLineSpan();
                    var execLines = Math.Max(1, execSpan.EndLinePosition.Line - execSpan.StartLinePosition.Line + 1);
                    var info = new MethodSummaryInfo(
                        ResolveMethodId(declSym, shortName),
                        shortName,
                        cc,
                        cog,
                        execLines,
                        ResolveLoc(execNode.GetLocation()));
                    peakCandidates.Add(info);
                    if (execNode is BaseMethodDeclarationSyntax || cc > 1 || cog > 0)
                    {
                        scoredMethods.Add(info);
                    }
                }
            }
        }

        var peakCcMethod = peakCandidates
            .Where(m => m.CyclomaticComplexity > 0)
            .OrderByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;

        var peakCogMethod = peakCandidates
            .Where(m => m.CognitiveComplexity > 0)
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;

        var topMethods = scoredMethods
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.NodeId, StringComparer.Ordinal)
            .Take(10)
            .ToList();

        return new TypeSyntaxStatsResult(
            totalLines,
            totalCyclomatic,
            maxCyclomatic,
            totalCognitive,
            maxCognitive,
            peakCcMethod,
            peakCogMethod,
            topMethods);
    }

    private static string ExtractExecutableShortName(SyntaxNode execNode, IMethodSymbol? sym) => execNode switch
    {
        MethodDeclarationSyntax m => m.Identifier.ValueText,
        ConstructorDeclarationSyntax c => c.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor",
        DestructorDeclarationSyntax => "Finalize",
        OperatorDeclarationSyntax op => sym?.Name ?? $"operator {op.OperatorToken.Text}",
        ConversionOperatorDeclarationSyntax conv => sym?.Name ?? (conv.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "op_Implicit" : "op_Explicit"),
        PropertyDeclarationSyntax prop => prop.Identifier.ValueText,
        IndexerDeclarationSyntax => "this[]",
        AccessorDeclarationSyntax acc => sym?.Name ?? acc.Parent?.Parent switch
        {
            PropertyDeclarationSyntax p => $"{acc.Keyword.ValueText}_{p.Identifier.ValueText}",
            IndexerDeclarationSyntax => $"{acc.Keyword.ValueText}_Item",
            EventDeclarationSyntax e => $"{acc.Keyword.ValueText}_{e.Identifier.ValueText}",
            _ => acc.Keyword.ValueText
        },
        _ => sym?.Name ?? "method"
    };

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

    private static bool IsIgnoredBclType(INamedTypeSymbol original)
    {
        return original.SpecialType is
            SpecialType.System_Object or
            SpecialType.System_Void or
            SpecialType.System_Boolean or
            SpecialType.System_Char or
            SpecialType.System_SByte or
            SpecialType.System_Byte or
            SpecialType.System_Int16 or
            SpecialType.System_UInt16 or
            SpecialType.System_Int32 or
            SpecialType.System_UInt32 or
            SpecialType.System_Int64 or
            SpecialType.System_UInt64 or
            SpecialType.System_Single or
            SpecialType.System_Double or
            SpecialType.System_Decimal or
            SpecialType.System_String or
            SpecialType.System_IntPtr or
            SpecialType.System_UIntPtr or
            SpecialType.System_Array or
            SpecialType.System_ValueType or
            SpecialType.System_Enum or
            SpecialType.System_Delegate or
            SpecialType.System_MulticastDelegate;
    }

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
        var called = new HashSet<string>(StringComparer.Ordinal);
        void TryRecordMethod(IMethodSymbol? target)
        {
            if (target is null) return;
            var rawId = GetMethodId(target);
            if (knownMethodIds.Contains(rawId))
            {
                called.Add(rawId);
                return;
            }

            if (collidingTypeIds is { Count: > 0 } && target.ContainingType is { } ct)
            {
                var rawOwnerId = GetTypeId(ct);
                if (collidingTypeIds.Contains(rawOwnerId))
                {
                    var asmName = ct.ContainingAssembly?.Name;
                    if (!string.IsNullOrWhiteSpace(asmName))
                    {
                        var projName = projectNameByAssemblyName is not null &&
                                       projectNameByAssemblyName.TryGetValue(asmName, out var mapped)
                            ? mapped
                            : asmName;
                        var prefixed = $"{projName}::{rawId}";
                        if (knownMethodIds.Contains(prefixed))
                        {
                            called.Add(prefixed);
                        }
                    }
                }
            }
        }

        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            var declNode = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);

            // Also record methods referenced via nameof(...) anywhere in the type (or top-level statements)
            // so method-scope dead-code analysis treats them as compile-time live without emitting false call edges.
            IEnumerable<SyntaxNode> nameofRoots = declNode switch
            {
                TypeDeclarationSyntax td => [td],
                CompilationUnitSyntax cu => cu.Members.OfType<GlobalStatementSyntax>(),
                _ => []
            };
            foreach (var nRoot in nameofRoots)
            {
                foreach (var nameofInv in nRoot.DescendantNodes(descendIntoChildren: n =>
                             ShouldDescendIntoNode(nRoot, n))
                             .OfType<InvocationExpressionSyntax>()
                             .Where(IsNameofInvocation))
                {
                    foreach (var arg in nameofInv.ArgumentList.Arguments)
                    {
                        var info = semanticModel.GetSymbolInfo(arg.Expression);
                        var targets = info.Symbol is IMethodSymbol single
                            ? [single]
                            : info.CandidateSymbols.OfType<IMethodSymbol>().ToList();
                        foreach (var m in targets)
                        {
                            TryRecordMethod(m);
                        }
                    }
                }
            }

            if (declNode is not TypeDeclarationSyntax typeDecl)
            {
                continue;
            }

            var flatMembers = typeDecl.Members.SelectMany(m =>
                m is ExtensionBlockDeclarationSyntax extBlock
                    ? (IEnumerable<MemberDeclarationSyntax>)extBlock.Members
                    : [m]);

            foreach (var member in flatMembers)
            {
                IEnumerable<SyntaxNode> roots = member switch
                {
                    PropertyDeclarationSyntax prop => [prop],
                    IndexerDeclarationSyntax idx => [idx],
                    EventDeclarationSyntax ev => [ev],
                    FieldDeclarationSyntax field => field.Declaration.Variables
                        .Where(v => v.Initializer is not null)
                        .Select(v => (SyntaxNode)v.Initializer!),
                    _ => []
                };

                foreach (var root in roots)
                {
                    foreach (var node in root.DescendantNodes(descendIntoChildren: n =>
                                 ShouldDescendIntoNode(root, n) && !IsNameofInvocation(n)))
                    {
                        if (node is CommonForEachStatementSyntax fe)
                        {
                            var feInfo = semanticModel.GetForEachStatementInfo(fe);
                            foreach (var m in new[] { feInfo.GetEnumeratorMethod, feInfo.MoveNextMethod, feInfo.CurrentProperty?.GetMethod, feInfo.DisposeMethod })
                            {
                                TryRecordMethod(m);
                            }
                            continue;
                        }

                        if (node is SimpleNameSyntax extPropName && !IsDirectInvocationCallee(extPropName) &&
                            semanticModel.GetSymbolInfo(extPropName).Symbol is IPropertySymbol extProp &&
                            extProp.ContainingType is { IsExtension: true })
                        {
                            foreach (var acc in GetAccessedExtensionPropertyMethods(extPropName, extProp))
                            {
                                TryRecordMethod(acc);
                            }
                            continue;
                        }

                        IMethodSymbol? target = null;
                        if (node is InvocationExpressionSyntax inv && !IsNameofInvocation(inv))
                        {
                            var invInfo = semanticModel.GetSymbolInfo(inv);
                            target = invInfo.Symbol as IMethodSymbol
                                ?? invInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                            if (target is not null)
                            {
                                foreach (var reflected in ResolveReflectedMethods(inv, target, semanticModel))
                                {
                                    TryRecordMethod(reflected);
                                }
                            }
                        }
                        else if (node is ObjectCreationExpressionSyntax create)
                        {
                            target = semanticModel.GetSymbolInfo(create).Symbol as IMethodSymbol;
                        }
                        else if (node is ImplicitObjectCreationExpressionSyntax implCreate)
                        {
                            target = semanticModel.GetSymbolInfo(implCreate).Symbol as IMethodSymbol;
                        }
                        else if (node is SimpleNameSyntax name && !IsDirectInvocationCallee(name))
                        {
                            target = semanticModel.GetSymbolInfo(name).Symbol as IMethodSymbol;
                        }

                        TryRecordMethod(target);
                    }
                }
            }
        }

        return called;
    }

    private static IEnumerable<IMethodSymbol> GetAccessedExtensionPropertyMethods(SimpleNameSyntax name, IPropertySymbol prop)
    {
        SyntaxNode accessExpr = name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name
            ? ma
            : name.Parent is MemberBindingExpressionSyntax mb && mb.Name == name
                ? mb
                : name;

        if (accessExpr.Parent is AssignmentExpressionSyntax assign && assign.Left == accessExpr)
        {
            if (assign.Kind() == SyntaxKind.SimpleAssignmentExpression)
            {
                if (prop.SetMethod is not null) yield return prop.SetMethod;
                yield break;
            }
            if (prop.GetMethod is not null) yield return prop.GetMethod;
            if (prop.SetMethod is not null) yield return prop.SetMethod;
            yield break;
        }

        if (accessExpr.Parent is PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax &&
            accessExpr.Parent.Kind() is SyntaxKind.PreIncrementExpression or SyntaxKind.PreDecrementExpression or
                                         SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression)
        {
            if (prop.GetMethod is not null) yield return prop.GetMethod;
            if (prop.SetMethod is not null) yield return prop.SetMethod;
            yield break;
        }

        if (prop.GetMethod is not null)
        {
            yield return prop.GetMethod;
        }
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
        foreach (var node in root.DescendantNodesAndSelf(descendIntoChildren: n =>
                     ShouldDescendIntoNode(root, n) && !IsNameofInvocation(n)))
        {
            switch (node)
            {
                case InvocationExpressionSyntax invocation when !IsNameofInvocation(invocation):
                    var invInfo = semanticModel.GetSymbolInfo(invocation);
                    var invoked = invInfo.Symbol as IMethodSymbol
                        ?? invInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                    if (invoked is not null)
                    {
                        var invLoc = ToSourceLocation(invocation.GetLocation(), rootDir);
                        RecordMethodTarget(sourceMethodId, invoked, DependencyKind.MethodCall,
                            invLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
                        TryRecordReflectedMethodTarget(invocation, invoked, sourceMethodId, invLoc, semanticModel, knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case CommonForEachStatementSyntax forEach:
                    var feInfo = semanticModel.GetForEachStatementInfo(forEach);
                    var feLoc = ToSourceLocation(forEach.GetLocation(), rootDir);
                    if (feInfo.GetEnumeratorMethod is { } getEnum)
                        RecordMethodTarget(sourceMethodId, getEnum, DependencyKind.MethodCall, feLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
                    if (feInfo.MoveNextMethod is { } moveNext)
                        RecordMethodTarget(sourceMethodId, moveNext, DependencyKind.MethodCall, feLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
                    if (feInfo.CurrentProperty?.GetMethod is { } currentGet)
                        RecordMethodTarget(sourceMethodId, currentGet, DependencyKind.MethodCall, feLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
                    if (feInfo.DisposeMethod is { } dispose)
                        RecordMethodTarget(sourceMethodId, dispose, DependencyKind.MethodCall, feLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
                    break;

                case BinaryExpressionSyntax binExpr:
                    if (semanticModel.GetSymbolInfo(binExpr).Symbol is IMethodSymbol binOp &&
                        binOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                    {
                        RecordMethodTarget(sourceMethodId, binOp, DependencyKind.MethodCall,
                            ToSourceLocation(binExpr.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case PrefixUnaryExpressionSyntax prefixExpr:
                    if (semanticModel.GetSymbolInfo(prefixExpr).Symbol is IMethodSymbol prefixOp &&
                        prefixOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                    {
                        RecordMethodTarget(sourceMethodId, prefixOp, DependencyKind.MethodCall,
                            ToSourceLocation(prefixExpr.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case PostfixUnaryExpressionSyntax postfixExpr:
                    if (semanticModel.GetSymbolInfo(postfixExpr).Symbol is IMethodSymbol postfixOp &&
                        postfixOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                    {
                        RecordMethodTarget(sourceMethodId, postfixOp, DependencyKind.MethodCall,
                            ToSourceLocation(postfixExpr.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case AssignmentExpressionSyntax assignExpr when assignExpr.Kind() != SyntaxKind.SimpleAssignmentExpression:
                    if (semanticModel.GetSymbolInfo(assignExpr).Symbol is IMethodSymbol assignOp &&
                        assignOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                    {
                        RecordMethodTarget(sourceMethodId, assignOp, DependencyKind.MethodCall,
                            ToSourceLocation(assignExpr.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case ConstructorInitializerSyntax ctorInit:
                    if (semanticModel.GetSymbolInfo(ctorInit).Symbol is IMethodSymbol chainedCtor)
                    {
                        RecordMethodTarget(sourceMethodId, chainedCtor, DependencyKind.MethodCall,
                            ToSourceLocation(ctorInit.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case PrimaryConstructorBaseTypeSyntax primaryBase:
                    if (semanticModel.GetSymbolInfo(primaryBase).Symbol is IMethodSymbol baseCtor)
                    {
                        RecordMethodTarget(sourceMethodId, baseCtor, DependencyKind.MethodCall,
                            ToSourceLocation(primaryBase.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case ObjectCreationExpressionSyntax creation:
                    if (semanticModel.GetSymbolInfo(creation).Symbol is IMethodSymbol ctor)
                    {
                        RecordMethodTarget(sourceMethodId, ctor, DependencyKind.ObjectCreation,
                            ToSourceLocation(creation.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case ImplicitObjectCreationExpressionSyntax implicitCreation:
                    if (semanticModel.GetSymbolInfo(implicitCreation).Symbol is IMethodSymbol implicitCtor)
                    {
                        RecordMethodTarget(sourceMethodId, implicitCtor, DependencyKind.ObjectCreation,
                            ToSourceLocation(implicitCreation.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;

                case SimpleNameSyntax simpleName when !IsDirectInvocationCallee(simpleName):
                    var nameSym = semanticModel.GetSymbolInfo(simpleName).Symbol;
                    if (nameSym is IMethodSymbol methodGroup)
                    {
                        RecordMethodTarget(sourceMethodId, methodGroup, DependencyKind.MethodCall,
                            ToSourceLocation(simpleName.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    else if (nameSym is IPropertySymbol extProp && extProp.ContainingType is { IsExtension: true })
                    {
                        var propLoc = ToSourceLocation(simpleName.GetLocation(), rootDir);
                        foreach (var acc in GetAccessedExtensionPropertyMethods(simpleName, extProp))
                        {
                            RecordMethodTarget(sourceMethodId, acc, DependencyKind.MethodCall,
                                propLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
                        }
                    }
                    break;

                case CastExpressionSyntax castExpr:
                    if (semanticModel.GetSymbolInfo(castExpr).Symbol is IMethodSymbol castConv &&
                        castConv.MethodKind == MethodKind.Conversion)
                    {
                        RecordMethodTarget(sourceMethodId, castConv, DependencyKind.MethodCall,
                            ToSourceLocation(castExpr.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                    }
                    break;
            }

            if (hasUserDefinedConversions && node is ExpressionSyntax convExpr && CanHaveUserDefinedConversion(convExpr))
            {
                var conv = semanticModel.GetConversion(convExpr);
                if (conv.IsUserDefined && conv.MethodSymbol is { } userConv)
                {
                    RecordMethodTarget(sourceMethodId, userConv, DependencyKind.MethodCall,
                        ToSourceLocation(convExpr.GetLocation(), rootDir), knownMethodIds, aggregator, projectNameByAssemblyName);
                }
            }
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
        if (parent is ObjectCreationExpressionSyntax oc && ReferenceEquals(oc.Type, expr)) return false;
        if (parent is VariableDeclarationSyntax vd && ReferenceEquals(vd.Type, expr)) return false;
        if (parent is ParameterSyntax p && ReferenceEquals(p.Type, expr)) return false;
        if (parent is PropertyDeclarationSyntax prop && ReferenceEquals(prop.Type, expr)) return false;
        if (parent is MethodDeclarationSyntax m && ReferenceEquals(m.ReturnType, expr)) return false;
        if (parent is InvocationExpressionSyntax inv && ReferenceEquals(inv.Expression, expr)) return false;
        if (parent is MemberAccessExpressionSyntax ma && ReferenceEquals(ma.Name, expr)) return false;
        if (parent is MemberBindingExpressionSyntax mb && ReferenceEquals(mb.Name, expr)) return false;
        if (parent is AssignmentExpressionSyntax assign && ReferenceEquals(assign.Left, expr)) return false;
        return true;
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
        string sourceMethodId,
        IMethodSymbol targetMethod,
        DependencyKind kind,
        SourceLocation? location,
        HashSet<string> knownMethodIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var targetId = ResolveKnownMethodId(targetMethod, knownMethodIds, projectNameByAssemblyName);
        if (targetId is not null && !string.Equals(sourceMethodId, targetId, StringComparison.Ordinal))
        {
            AddEdge(aggregator, sourceMethodId, targetId, kind, location);
        }
    }

    private static void TryRecordReflectedMethodTarget(
        InvocationExpressionSyntax invocation,
        IMethodSymbol invoked,
        string sourceMethodId,
        SourceLocation? invLoc,
        SemanticModel semanticModel,
        HashSet<string> knownMethodIds,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        foreach (var member in ResolveReflectedMethods(invocation, invoked, semanticModel))
        {
            RecordMethodTarget(sourceMethodId, member, DependencyKind.MethodCall, invLoc, knownMethodIds, aggregator, projectNameByAssemblyName);
        }
    }

    private static IEnumerable<IMethodSymbol> ResolveReflectedMethods(
        InvocationExpressionSyntax invocation,
        IMethodSymbol invoked,
        SemanticModel semanticModel)
    {
        if (invoked.Name is not ("GetMethod" or "GetRuntimeMethod" or "GetMember" or "GetDeclaredMethod" or "GetDeclaredMethods") ||
            invoked.ContainingType?.ToDisplayString() is not ("System.Type" or "System.Reflection.TypeInfo" or "System.Reflection.RuntimeReflectionExtensions") ||
            invocation.ArgumentList.Arguments.Count == 0 ||
            invocation.Expression is not MemberAccessExpressionSyntax ma)
        {
            yield break;
        }

        var reflectedType = ResolveReflectedTypeExpression(ma.Expression, semanticModel);
        if (reflectedType is null)
        {
            yield break;
        }

        var methodName = ResolveConstantMethodName(invocation.ArgumentList.Arguments[0].Expression, semanticModel);
        if (string.IsNullOrWhiteSpace(methodName))
        {
            yield break;
        }

        for (var cur = reflectedType.OriginalDefinition; cur is not null; cur = cur.BaseType?.OriginalDefinition)
        {
            var matched = false;
            foreach (var member in cur.GetMembers(methodName).OfType<IMethodSymbol>())
            {
                yield return member;
                matched = true;
            }
            if (!matched)
            {
                var explicitSuffix = "." + methodName;
                foreach (var member in cur.GetMembers().OfType<IMethodSymbol>())
                {
                    if (member.MethodKind == MethodKind.ExplicitInterfaceImplementation &&
                        member.Name.EndsWith(explicitSuffix, StringComparison.Ordinal))
                    {
                        yield return member;
                        matched = true;
                    }
                }
            }
            if (matched)
            {
                break;
            }
        }
    }

    private static INamedTypeSymbol? ResolveReflectedTypeExpression(ExpressionSyntax expr, SemanticModel semanticModel)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
        {
            expr = paren.Expression;
        }

        if (expr is TypeOfExpressionSyntax typeofExpr)
        {
            return semanticModel.GetTypeInfo(typeofExpr.Type).Type as INamedTypeSymbol;
        }

        if (expr is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "GetTypeInfo" } getTypeInfoMa })
        {
            return ResolveReflectedTypeExpression(getTypeInfoMa.Expression, semanticModel);
        }

        if (expr is IdentifierNameSyntax idExpr)
        {
            var sym = semanticModel.GetSymbolInfo(idExpr).Symbol;
            if (sym is ILocalSymbol local &&
                local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax localDecl &&
                localDecl.Initializer?.Value is { } localInit)
            {
                return ResolveReflectedTypeExpression(localInit, semanticModel);
            }
            if (sym is IFieldSymbol field &&
                field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax fieldDecl &&
                fieldDecl.Initializer?.Value is { } fieldInit)
            {
                var fieldModel = fieldDecl.SyntaxTree == semanticModel.SyntaxTree
                    ? semanticModel
                    : semanticModel.Compilation.GetSemanticModel(fieldDecl.SyntaxTree);
                return ResolveReflectedTypeExpression(fieldInit, fieldModel);
            }
        }

        return null;
    }

    private static string? ResolveConstantMethodName(ExpressionSyntax nameArgExpr, SemanticModel semanticModel)
    {
        var constName = semanticModel.GetConstantValue(nameArgExpr);
        if (constName.HasValue && constName.Value is string s && !string.IsNullOrWhiteSpace(s))
        {
            return s;
        }

        if (nameArgExpr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            return lit.Token.ValueText;
        }

        if (IsNameofInvocation(nameArgExpr) &&
            nameArgExpr is InvocationExpressionSyntax { ArgumentList.Arguments.Count: 1 } nameofInv)
        {
            var arg = nameofInv.ArgumentList.Arguments[0].Expression;
            return arg switch
            {
                IdentifierNameSyntax id => id.Identifier.ValueText,
                MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                _ => null
            };
        }

        return null;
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
        foreach (var tp in sourceType.TypeParameters)
        {
            var tpLoc = GetPrimaryLocation(tp, rootDir, includeGenerated) ?? primaryLoc;
            foreach (var attr in tp.GetAttributes())
            {
                var attrLoc = GetAttributeLocation(attr, tpLoc, rootDir, includeGenerated);
                RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
            }
            foreach (var constraint in tp.ConstraintTypes)
            {
                RecordReferencedType(sourceId, constraint, DependencyKind.TypeReference, tpLoc, knownTypeIds, aggregator);
            }
        }

        foreach (var nested in sourceType.GetTypeMembers())
        {
            if (nested is { IsExtension: true, ExtensionParameter: { } extParam })
            {
                var extLoc = GetPrimaryLocation(nested, rootDir, includeGenerated) ?? primaryLoc;
                var extParamLoc = GetPrimaryLocation(extParam, rootDir, includeGenerated) ?? extLoc;
                RecordReferencedType(sourceId, extParam.Type, DependencyKind.Parameter, extParamLoc, knownTypeIds, aggregator);
                foreach (var attr in extParam.GetAttributes())
                {
                    var attrLoc = GetAttributeLocation(attr, extParamLoc, rootDir, includeGenerated);
                    RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
                }
                foreach (var tp in nested.TypeParameters)
                {
                    var tpLoc = GetPrimaryLocation(tp, rootDir, includeGenerated) ?? extLoc;
                    foreach (var attr in tp.GetAttributes())
                    {
                        var attrLoc = GetAttributeLocation(attr, tpLoc, rootDir, includeGenerated);
                        RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
                    }
                    foreach (var constraint in tp.ConstraintTypes)
                    {
                        RecordReferencedType(sourceId, constraint, DependencyKind.TypeReference, tpLoc, knownTypeIds, aggregator);
                    }
                }
            }
        }

        foreach (var member in GetEffectiveMembers(sourceType))
        {
            if (member.IsImplicitlyDeclared)
            {
                continue;
            }

            if (!includeGenerated &&
                member.DeclaringSyntaxReferences.Length > 0 &&
                member.DeclaringSyntaxReferences.All(r =>
                    GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree) &&
                    !GeneratedCodeClassifier.IsRazorGeneratedFilePath(r.SyntaxTree.FilePath)))
            {
                continue;
            }

            var memberLoc = GetPrimaryLocation(member, rootDir, includeGenerated) ?? primaryLoc;

            foreach (var attr in member.GetAttributes())
            {
                var attrLoc = GetAttributeLocation(attr, memberLoc, rootDir, includeGenerated);
                RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
            }

            switch (member)
            {
                case IFieldSymbol field:
                    RecordReferencedType(sourceId, field.Type, DependencyKind.FieldOrProperty, memberLoc, knownTypeIds, aggregator);
                    break;
                case IPropertySymbol prop:
                    RecordReferencedType(sourceId, prop.Type, DependencyKind.FieldOrProperty, memberLoc, knownTypeIds, aggregator);
                    foreach (var param in prop.Parameters)
                    {
                        var paramLoc = GetPrimaryLocation(param, rootDir, includeGenerated) ?? memberLoc;
                        RecordReferencedType(sourceId, param.Type, DependencyKind.Parameter, paramLoc, knownTypeIds, aggregator);
                        foreach (var attr in param.GetAttributes())
                        {
                            var attrLoc = GetAttributeLocation(attr, paramLoc, rootDir, includeGenerated);
                            RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
                        }
                    }
                    break;
                case IEventSymbol ev:
                    RecordReferencedType(sourceId, ev.Type, DependencyKind.FieldOrProperty, memberLoc, knownTypeIds, aggregator);
                    break;
                case IMethodSymbol method:
                    if (!method.ReturnsVoid)
                    {
                        RecordReferencedType(sourceId, method.ReturnType, DependencyKind.ReturnType, memberLoc, knownTypeIds, aggregator);
                    }
                    foreach (var attr in method.GetReturnTypeAttributes())
                    {
                        var attrLoc = GetAttributeLocation(attr, memberLoc, rootDir, includeGenerated);
                        RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
                    }
                    foreach (var param in method.Parameters)
                    {
                        var paramLoc = GetPrimaryLocation(param, rootDir, includeGenerated) ?? memberLoc;
                        RecordReferencedType(sourceId, param.Type, DependencyKind.Parameter, paramLoc, knownTypeIds, aggregator);
                        foreach (var attr in param.GetAttributes())
                        {
                            var attrLoc = GetAttributeLocation(attr, paramLoc, rootDir, includeGenerated);
                            RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
                        }
                    }
                    foreach (var methodTypeParameter in method.TypeParameters)
                    {
                        var tpLoc = GetPrimaryLocation(methodTypeParameter, rootDir, includeGenerated) ?? memberLoc;
                        foreach (var attr in methodTypeParameter.GetAttributes())
                        {
                            var attrLoc = GetAttributeLocation(attr, tpLoc, rootDir, includeGenerated);
                            RecordAttributeDependencies(attr, sourceId, attrLoc, knownTypeIds, aggregator);
                        }
                        foreach (var constraint in methodTypeParameter.ConstraintTypes)
                        {
                            RecordReferencedType(sourceId, constraint, DependencyKind.TypeReference, tpLoc, knownTypeIds, aggregator);
                        }
                    }
                    break;
            }
        }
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
        foreach (var syntaxRef in sourceType.DeclaringSyntaxReferences)
        {
            var isRazorGen = GeneratedCodeClassifier.IsRazorGeneratedFilePath(syntaxRef.SyntaxTree.FilePath);
            if (!includeGenerated && !isRazorGen && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            var declSyntax = syntaxRef.GetSyntax();
            if (!includeGenerated && !isRazorGen && GeneratedCodeClassifier.IsGeneratedSyntaxNode(declSyntax))
            {
                continue;
            }

            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);

            foreach (var node in declSyntax.DescendantNodes(descendIntoChildren: n =>
                         ShouldDescendIntoNode(declSyntax, n)))
            {
                switch (node)
                {
                    case AttributeSyntax attrSyntax:
                        // Type, member, property-parameter, return, and parameter attributes are already recorded with
                        // exact multiplicity by ExtractTypeDependencies / ExtractMemberSignatureDependencies.
                        // Only walk AttributeSyntax inside local functions or lambdas here so Roslyn does not double-count.
                        if (attrSyntax.Ancestors().Any(a => a is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                        {
                            var attrType = semanticModel.GetTypeInfo(attrSyntax).Type
                                ?? semanticModel.GetSymbolInfo(attrSyntax).Symbol?.ContainingType;
                            if (attrType is not null)
                            {
                                RecordReferencedType(sourceId, attrType, DependencyKind.Attribute,
                                    ToSourceLocation(attrSyntax.GetLocation(), rootDir), knownTypeIds, aggregator);
                            }
                        }
                        break;

                    case ObjectCreationExpressionSyntax creation:
                        var createdType = semanticModel.GetTypeInfo(creation).Type;
                        if (createdType is not null)
                        {
                            RecordReferencedType(sourceId, createdType, DependencyKind.ObjectCreation,
                                ToSourceLocation(creation.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                    case ImplicitObjectCreationExpressionSyntax implicitCreation:
                        var implicitType = semanticModel.GetTypeInfo(implicitCreation).Type;
                        if (implicitType is not null)
                        {
                            RecordReferencedType(sourceId, implicitType, DependencyKind.ObjectCreation,
                                ToSourceLocation(implicitCreation.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                    case BinaryExpressionSyntax binExpr:
                        if (semanticModel.GetSymbolInfo(binExpr).Symbol is IMethodSymbol binOp &&
                            binOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion &&
                            binOp.ContainingType is not null)
                        {
                            RecordReferencedType(sourceId, binOp.ContainingType, DependencyKind.MethodCall,
                                ToSourceLocation(binExpr.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                    case PrefixUnaryExpressionSyntax prefixExpr:
                        if (semanticModel.GetSymbolInfo(prefixExpr).Symbol is IMethodSymbol prefixOp &&
                            prefixOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion &&
                            prefixOp.ContainingType is not null)
                        {
                            RecordReferencedType(sourceId, prefixOp.ContainingType, DependencyKind.MethodCall,
                                ToSourceLocation(prefixExpr.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                    case PostfixUnaryExpressionSyntax postfixExpr:
                        if (semanticModel.GetSymbolInfo(postfixExpr).Symbol is IMethodSymbol postfixOp &&
                            postfixOp.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion &&
                            postfixOp.ContainingType is not null)
                        {
                            RecordReferencedType(sourceId, postfixOp.ContainingType, DependencyKind.MethodCall,
                                ToSourceLocation(postfixExpr.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                    case InvocationExpressionSyntax invocation:
                        var symbolInfo = semanticModel.GetSymbolInfo(invocation);
                        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
                            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                        if (methodSymbol is not null)
                        {
                            var invLoc = ToSourceLocation(invocation.GetLocation(), rootDir);
                            if (methodSymbol.ContainingType is not null)
                            {
                                RecordReferencedType(sourceId, methodSymbol.ContainingType, DependencyKind.MethodCall,
                                    invLoc, knownTypeIds, aggregator);
                            }

                            foreach (var typeArg in methodSymbol.TypeArguments)
                            {
                                RecordReferencedType(sourceId, typeArg, DependencyKind.GenericArgument,
                                    invLoc, knownTypeIds, aggregator);
                            }
                        }
                        break;

                    case MemberAccessExpressionSyntax memberAccess:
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
                                RecordReferencedType(sourceId, receiverType, DependencyKind.TypeReference,
                                    ToSourceLocation(memberAccess.Expression.GetLocation(), rootDir), knownTypeIds, aggregator);
                            }
                        }
                        else if (memberAccess.Parent is not InvocationExpressionSyntax)
                        {
                            var memberSymbol = semanticModel.GetSymbolInfo(memberAccess).Symbol;
                            if (memberSymbol is IFieldSymbol or IPropertySymbol or IEventSymbol &&
                                memberSymbol.ContainingType is not null)
                            {
                                RecordReferencedType(sourceId, memberSymbol.ContainingType, DependencyKind.FieldOrProperty,
                                    ToSourceLocation(memberAccess.GetLocation(), rootDir), knownTypeIds, aggregator);
                            }
                        }
                        break;
                    }

                    case MemberBindingExpressionSyntax memberBinding when memberBinding.Parent is not InvocationExpressionSyntax:
                    {
                        var memberSymbol = semanticModel.GetSymbolInfo(memberBinding).Symbol;
                        if (memberSymbol is IFieldSymbol or IPropertySymbol or IEventSymbol &&
                            memberSymbol.ContainingType is not null)
                        {
                            RecordReferencedType(sourceId, memberSymbol.ContainingType, DependencyKind.FieldOrProperty,
                                ToSourceLocation(memberBinding.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;
                    }

                    case QualifiedNameSyntax qualifiedName when node.Parent is not QualifiedNameSyntax:
                        if (semanticModel.GetSymbolInfo(qualifiedName).Symbol is INamedTypeSymbol qualifiedType)
                        {
                            RecordReferencedType(sourceId, qualifiedType, DependencyKind.TypeReference,
                                ToSourceLocation(qualifiedName.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                    case GenericNameSyntax genericName when node.Parent is not QualifiedNameSyntax and not MemberAccessExpressionSyntax:
                        if (semanticModel.GetSymbolInfo(genericName).Symbol is INamedTypeSymbol genericType)
                        {
                            RecordReferencedType(sourceId, genericType, DependencyKind.TypeReference,
                                ToSourceLocation(genericName.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;

                case CastExpressionSyntax castExpr:
                    if (semanticModel.GetSymbolInfo(castExpr).Symbol is IMethodSymbol castConv &&
                        castConv.MethodKind == MethodKind.Conversion &&
                        castConv.ContainingType is not null)
                    {
                        RecordReferencedType(sourceId, castConv.ContainingType, DependencyKind.MethodCall,
                            ToSourceLocation(castExpr.GetLocation(), rootDir), knownTypeIds, aggregator);
                    }
                    break;

                case IdentifierNameSyntax identifier when node.Parent is not QualifiedNameSyntax and not MemberAccessExpressionSyntax:
                        var idSymbol = semanticModel.GetSymbolInfo(identifier).Symbol;
                        if (idSymbol is INamedTypeSymbol referencedType)
                        {
                            RecordReferencedType(sourceId, referencedType, DependencyKind.TypeReference,
                                ToSourceLocation(identifier.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        else if (idSymbol is IFieldSymbol or IPropertySymbol or IEventSymbol &&
                                 idSymbol.IsStatic &&
                                 idSymbol.ContainingType is not null)
                        {
                            // Captures `using static TaxRate;` followed by `Value`
                            RecordReferencedType(sourceId, idSymbol.ContainingType, DependencyKind.TypeReference,
                                ToSourceLocation(identifier.GetLocation(), rootDir), knownTypeIds, aggregator);
                        }
                        break;
                }

                if (!s_skipUserDefinedConversionChecks && node is ExpressionSyntax convExpr && CanHaveUserDefinedConversion(convExpr))
                {
                    var conv = semanticModel.GetConversion(convExpr);
                    if (conv.IsUserDefined && conv.MethodSymbol?.ContainingType is { } convOwner)
                    {
                        RecordReferencedType(sourceId, convOwner, DependencyKind.MethodCall,
                            ToSourceLocation(convExpr.GetLocation(), rootDir), knownTypeIds, aggregator);
                    }
                }
            }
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
            if (!fnPtr.Signature.ReturnsVoid)
            {
                RecordReferencedType(sourceId, fnPtr.Signature.ReturnType, kind, location, knownTypeIds, aggregator);
            }
            foreach (var p in fnPtr.Signature.Parameters)
            {
                RecordReferencedType(sourceId, p.Type, DependencyKind.Parameter, location, knownTypeIds, aggregator);
            }
            return;
        }

        if (targetType is INamedTypeSymbol named)
        {
            // Redirect C# 14 extension block synthetic container types to their enclosing static class
            var effectiveNamed = named.IsExtension && named.ContainingType is { } extOwner ? extOwner : named;
            var original = effectiveNamed.OriginalDefinition;
            var origAsm = original.ContainingAssembly?.Name;
            var mayBeInSolution = original.SpecialType == SpecialType.None &&
                                  (s_projectByAssemblyName is null ||
                                   s_projectByAssemblyName.Count == 0 ||
                                   origAsm is null ||
                                   s_projectByAssemblyName.ContainsKey(origAsm));
            if (mayBeInSolution)
            {
                var rawTargetId = GetTypeId(original);
                var targetId = rawTargetId;
                if (!knownTypeIds.Contains(targetId) &&
                    s_projectByAssemblyName is not null &&
                    origAsm is not null &&
                    s_projectByAssemblyName.TryGetValue(origAsm, out var targetProj))
                {
                    var qualified = $"{targetProj}::{rawTargetId}";
                    if (knownTypeIds.Contains(qualified))
                    {
                        targetId = qualified;
                    }
                }

                if (!string.Equals(sourceId, targetId, StringComparison.Ordinal) && knownTypeIds.Contains(targetId))
                {
                    AddEdge(aggregator, sourceId, targetId, kind, location);
                }
            }

            var belongsToSolutionProject = origAsm is not null &&
                                           s_projectByAssemblyName is { Count: > 0 } &&
                                           s_projectByAssemblyName.ContainsKey(origAsm);
            var declaredInSource = original.Locations.Any(l => l.IsInSource);
            if (!belongsToSolutionProject &&
                !declaredInSource &&
                !knownTypeIds.Contains(GetTypeId(original)))
            {
                RecordExternalDependency(sourceId, original, kind, location, aggregator);
            }

            for (var cur = named; cur is not null; cur = cur.ContainingType)
            {
                if (!ReferenceEquals(cur, named) && !cur.IsExtension && mayBeInSolution)
                {
                    var outerOrig = cur.OriginalDefinition;
                    var outerRawId = GetTypeId(outerOrig);
                    var outerId = outerRawId;
                    if (!knownTypeIds.Contains(outerId) &&
                        s_projectByAssemblyName is not null &&
                        outerOrig.ContainingAssembly?.Name is { } outerAsm &&
                        s_projectByAssemblyName.TryGetValue(outerAsm, out var outerProj) &&
                        knownTypeIds.Contains($"{outerProj}::{outerRawId}"))
                    {
                        outerId = $"{outerProj}::{outerRawId}";
                    }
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

    public static SourceLocation? GetPrimaryLocation(ISymbol symbol, string rootDir, bool includeGenerated = false)
    {
        Location? loc = null;
        if (!includeGenerated)
        {
            loc = symbol.Locations.FirstOrDefault(l => l.IsInSource && !GeneratedCodeClassifier.IsGeneratedSyntaxTree(l.SourceTree));
        }

        loc ??= symbol.Locations.FirstOrDefault(l => l.IsInSource);
        return loc is null ? null : ToSourceLocation(loc, rootDir);
    }

    public static SourceLocation? ToSourceLocation(Location location, string rootDir)
    {
        if (!location.IsInSource)
        {
            return null;
        }

        // For Razor generated trees, prefer mapped #line span so locations point to the .razor file
        var lineSpan = GeneratedCodeClassifier.IsRazorGeneratedFilePath(location.SourceTree?.FilePath)
            ? location.GetMappedLineSpan()
            : location.GetLineSpan();
        if (!lineSpan.IsValid || string.IsNullOrWhiteSpace(lineSpan.Path))
        {
            lineSpan = location.GetLineSpan();
        }

        var relPath = MakeRelativePath(rootDir, lineSpan.Path);
        return new SourceLocation(
            relPath,
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.StartLinePosition.Character + 1);
    }

    public static string MakeRelativePath(string rootDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return Path.GetRelativePath(rootDir, path).Replace('\\', '/');
        }
        catch
        {
            return path.Replace('\\', '/');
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
        var calledMethods = new HashSet<string>(StringComparer.Ordinal);
        var referencedTypes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var tree in compilation.SyntaxTrees)
        {
            if (GeneratedCodeClassifier.IsNuGetContentFilePath(tree.FilePath))
            {
                continue;
            }

            if (!GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
            {
                continue;
            }

            // Razor generated trees are already handled separately.
            if (GeneratedCodeClassifier.IsRazorGeneratedFilePath(tree.FilePath))
            {
                continue;
            }

            var root = tree.GetRoot();
            SemanticModel? semModel = null;
            SemanticModel GetModel() => semModel ??= getSemanticModel(tree);

            void RecordMethod(IMethodSymbol? sym)
            {
                if (sym is null) return;
                if (knownMethodIds.Count > 0)
                {
                    var id = ResolveKnownMethodId(sym, knownMethodIds, projectNameByAssemblyName);
                    if (id is not null) calledMethods.Add(id);
                }
                if (sym.ContainingType is { } ct)
                {
                    var tid = GetTypeId(ct);
                    if (knownTypeIds.Contains(tid)) referencedTypes.Add(tid);
                }
            }

            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case InvocationExpressionSyntax inv when !IsNameofInvocation(inv):
                        var info = GetModel().GetSymbolInfo(inv);
                        RecordMethod(info.Symbol as IMethodSymbol
                            ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault());
                        break;

                    case ObjectCreationExpressionSyntax creation:
                        RecordMethod(GetModel().GetSymbolInfo(creation).Symbol as IMethodSymbol);
                        break;

                    case ImplicitObjectCreationExpressionSyntax implCreation:
                        RecordMethod(GetModel().GetSymbolInfo(implCreation).Symbol as IMethodSymbol);
                        break;

                    case SimpleNameSyntax simpleName when !IsDirectInvocationCallee(simpleName):
                        if (GetModel().GetSymbolInfo(simpleName).Symbol is IMethodSymbol methodGroup)
                        {
                            RecordMethod(methodGroup);
                        }
                        break;
                }
            }
        }

        return (calledMethods, referencedTypes);
    }
}

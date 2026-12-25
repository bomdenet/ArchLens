using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

internal static partial class RazorCshtmlReferenceScanner
{
    internal static void MarkCshtmlViewReferences(
        IReadOnlyList<(string ProjectName, string? ProjectFilePath)> projects,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        string? rootDir = null,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator = null,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName = null,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByTagName = null,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByAttrName = null)
    {
        if (projects.Count == 0 || nodes.Count == 0)
        {
            return;
        }

        var typeIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        var typeIdsBySimpleName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var methodIndicesByOwnerAndName = new Dictionary<(string OwnerId, string Name), List<int>>();
        var methodIndicesByOwner = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var methodIndicesByName = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        BuildReferenceIndexes(
            nodes,
            typeIndexById,
            typeIdsBySimpleName,
            methodIndicesByOwnerAndName,
            methodIndicesByOwner,
            methodIndicesByName);

        var markedNodeIndices = new HashSet<int>();

        foreach (var (_, projectFilePath) in projects)
        {
            if (string.IsNullOrWhiteSpace(projectFilePath)) continue;
            var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
            if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir)) continue;

            ProcessCshtmlProject(
                projectDir,
                nodes,
                knownTypeIds,
                rootDir,
                edgeAggregator,
                staticExtensionOwnersByMethodName,
                tagHelpersByTagName,
                tagHelpersByAttrName,
                typeIndexById,
                typeIdsBySimpleName,
                methodIndicesByOwnerAndName,
                methodIndicesByOwner,
                methodIndicesByName,
                markedNodeIndices);
        }

        ApplyMarkedRazorReferences(nodes, markedNodeIndices);
    }

    private static void BuildReferenceIndexes(
        List<CodeNode> nodes,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByOwner,
        Dictionary<string, List<int>> methodIndicesByName)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.Kind == NodeKind.Type)
            {
                IndexTypeNode(i, n, typeIndexById, typeIdsBySimpleName);
            }
            else if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                IndexMethodNode(
                    i,
                    n,
                    n.ContainingTypeId,
                    methodIndicesByOwnerAndName,
                    methodIndicesByOwner,
                    methodIndicesByName);
            }
        }
    }

    private static void IndexTypeNode(
        int nodeIndex,
        CodeNode node,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<string>> typeIdsBySimpleName)
    {
        typeIndexById[node.Id] = nodeIndex;
        var simple = node.Name;
        var lt = simple.IndexOf('<');
        if (lt > 0) simple = simple[..lt];
        if (!typeIdsBySimpleName.TryGetValue(simple, out var list))
        {
            list = [];
            typeIdsBySimpleName[simple] = list;
        }
        list.Add(node.Id);
    }

    private static void IndexMethodNode(
        int nodeIndex,
        CodeNode node,
        string ownerTypeId,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByOwner,
        Dictionary<string, List<int>> methodIndicesByName)
    {
        var key = (ownerTypeId, node.Name);
        if (!methodIndicesByOwnerAndName.TryGetValue(key, out var list))
        {
            list = [];
            methodIndicesByOwnerAndName[key] = list;
        }
        list.Add(nodeIndex);
        if (!methodIndicesByOwner.TryGetValue(ownerTypeId, out var ownerMethods))
        {
            ownerMethods = [];
            methodIndicesByOwner[ownerTypeId] = ownerMethods;
        }
        ownerMethods.Add(nodeIndex);
        if (!methodIndicesByName.TryGetValue(node.Name, out var byName))
        {
            byName = [];
            methodIndicesByName[node.Name] = byName;
        }
        byName.Add(nodeIndex);
    }

    private static void ProcessCshtmlProject(
        string projectDir,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        string? rootDir,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByTagName,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByAttrName,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByOwner,
        Dictionary<string, List<int>> methodIndicesByName,
        HashSet<int> markedNodeIndices)
    {
        var cshtmlFiles = RazorTextParser.EnumerateFilesByExtension(projectDir, ".cshtml");
        if (cshtmlFiles.Count == 0) return;

        var viewImportsByDir = CollectViewImports(cshtmlFiles, projectDir);

        foreach (var file in cshtmlFiles)
        {
            if (Path.GetFileName(file).Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ProcessCshtmlFile(
                file,
                projectDir,
                viewImportsByDir,
                nodes,
                knownTypeIds,
                rootDir,
                edgeAggregator,
                staticExtensionOwnersByMethodName,
                tagHelpersByTagName,
                tagHelpersByAttrName,
                typeIndexById,
                typeIdsBySimpleName,
                methodIndicesByOwnerAndName,
                methodIndicesByOwner,
                methodIndicesByName,
                markedNodeIndices);
        }
    }

    private static Dictionary<string, List<string>> CollectViewImports(List<string> cshtmlFiles, string projectDir)
    {
        var viewImportsByDir = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in cshtmlFiles)
        {
            if (Path.GetFileName(f).Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var dir = Path.GetDirectoryName(f) ?? projectDir;
                    viewImportsByDir[dir] = RazorTextParser.ExtractUsings(File.ReadAllText(f));
                }
                catch (Exception ex)
                {
                    ArchLensDiagnostics.Report("razor", $"Failed to read Razor view imports file '{f}'.", ex);
                }
            }
        }
        return viewImportsByDir;
    }

    private static void ProcessCshtmlFile(
        string file,
        string projectDir,
        Dictionary<string, List<string>> viewImportsByDir,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        string? rootDir,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByTagName,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByAttrName,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByOwner,
        Dictionary<string, List<int>> methodIndicesByName,
        HashSet<int> markedNodeIndices)
    {
        string content;
        try { content = File.ReadAllText(file); }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("razor", $"Failed to read Razor view '{file}'.", ex);
            return;
        }

        var relCshtmlPath = rootDir is not null
            ? SymbolDependencyExtractor.MakeRelativePath(rootDir, file)
            : Path.GetFileName(file);
        var usings = RazorTextParser.CollectEffectiveUsings(file, projectDir, viewImportsByDir, content);
        var modelTypes = new HashSet<string>(StringComparer.Ordinal);

        CollectModelTypes(content, usings, modelTypes, knownTypeIds, typeIdsBySimpleName, typeIndexById, markedNodeIndices);

        ProcessInjectDirectives(
            content,
            relCshtmlPath,
            usings,
            modelTypes,
            knownTypeIds,
            typeIdsBySimpleName,
            typeIndexById,
            markedNodeIndices,
            edgeAggregator);

        // Static or type-qualified accesses and extension method calls in .cshtml
        // (e.g. @Html.FormBlock(...), ManageNavPages.IndexNavClass(ViewContext), ViewData.AddActivePage(...))
        ProcessMemberAccesses(
            content,
            relCshtmlPath,
            usings,
            modelTypes,
            nodes,
            knownTypeIds,
            typeIdsBySimpleName,
            typeIndexById,
            methodIndicesByOwnerAndName,
            methodIndicesByName,
            staticExtensionOwnersByMethodName,
            markedNodeIndices,
            edgeAggregator);

        ProcessTagHelpersByTagName(
            content,
            relCshtmlPath,
            modelTypes,
            tagHelpersByTagName,
            typeIndexById,
            methodIndicesByOwner,
            markedNodeIndices,
            edgeAggregator);

        ProcessTagHelpersByAttrName(
            content,
            relCshtmlPath,
            modelTypes,
            tagHelpersByAttrName,
            typeIndexById,
            methodIndicesByOwner,
            markedNodeIndices,
            edgeAggregator);

        ProcessChainedModelCalls(content, modelTypes, methodIndicesByName, markedNodeIndices);

        ProcessObjectCreations(
            content,
            relCshtmlPath,
            usings,
            modelTypes,
            knownTypeIds,
            typeIdsBySimpleName,
            typeIndexById,
            markedNodeIndices,
            edgeAggregator);
    }

    private static string? ResolveCshtmlType(
        string rawType,
        List<string> usings,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typeIdsBySimpleName)
    {
        var candidate = rawType.Trim().TrimEnd('?');
        var lt = candidate.IndexOf('<');
        if (lt > 0) candidate = candidate[..lt].Trim();
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        if (knownTypeIds.Contains(candidate)) return candidate;
        foreach (var u in usings)
        {
            var qualified = $"{u}.{candidate}";
            if (knownTypeIds.Contains(qualified)) return qualified;
        }
        if (typeIdsBySimpleName.TryGetValue(candidate, out var matches) && matches.Count == 1)
        {
            return matches[0];
        }
        return null;
    }

    private static void RecordModelToTargetEdge(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator,
        string relCshtmlPath,
        HashSet<string> modelTypes,
        string targetTypeId,
        DependencyKind kind,
        int line)
    {
        if (edgeAggregator is null || modelTypes.Count == 0) return;
        var loc = new SourceLocation(relCshtmlPath, line, 1);
        foreach (var mt in modelTypes)
        {
            if (!string.Equals(mt, targetTypeId, StringComparison.Ordinal))
            {
                SymbolDependencyExtractor.AddEdge(edgeAggregator, mt, targetTypeId, kind, loc);
            }
        }
    }

    private static void CollectModelTypes(
        string content,
        List<string> usings,
        HashSet<string> modelTypes,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<string, int> typeIndexById,
        HashSet<int> markedNodeIndices)
    {
        foreach (Match m in ModelDirectiveRegex().Matches(content))
        {
            var resolved = ResolveCshtmlType(m.Groups[1].Value, usings, knownTypeIds, typeIdsBySimpleName);
            if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
            {
                markedNodeIndices.Add(tidx);
                modelTypes.Add(resolved);
            }
        }
    }

    private static void ProcessInjectDirectives(
        string content,
        string relCshtmlPath,
        List<string> usings,
        HashSet<string> modelTypes,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<string, int> typeIndexById,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        foreach (Match m in RazorRegexes.InjectDirectiveRegex().Matches(content))
        {
            var resolved = ResolveCshtmlType(m.Groups[1].Value, usings, knownTypeIds, typeIdsBySimpleName);
            if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
            {
                markedNodeIndices.Add(tidx);
                RecordModelToTargetEdge(
                    edgeAggregator,
                    relCshtmlPath,
                    modelTypes,
                    resolved,
                    DependencyKind.FieldOrProperty,
                    RazorTextParser.ComputeLineNumber(content, m.Index));
            }
        }
    }

    private static void ProcessMemberAccesses(
        string content,
        string relCshtmlPath,
        List<string> usings,
        HashSet<string> modelTypes,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<string, int> typeIndexById,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByName,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        foreach (Match m in MemberAccessRegex().Matches(content))
        {
            var receiver = m.Groups[1].Value;
            var member = m.Groups[2].Value;
            var isCall = m.Groups[3].Success;
            var line = RazorTextParser.ComputeLineNumber(content, m.Index);
            HandleMemberAccess(
                receiver,
                member,
                isCall,
                line,
                relCshtmlPath,
                usings,
                modelTypes,
                nodes,
                knownTypeIds,
                typeIdsBySimpleName,
                typeIndexById,
                methodIndicesByOwnerAndName,
                methodIndicesByName,
                staticExtensionOwnersByMethodName,
                markedNodeIndices,
                edgeAggregator);
        }
    }

    private static void HandleMemberAccess(
        string receiver,
        string member,
        bool isCall,
        int line,
        string relCshtmlPath,
        List<string> usings,
        HashSet<string> modelTypes,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<string, int> typeIndexById,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByName,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        if (receiver == "Model")
        {
            MarkModelMemberCalls(modelTypes, member, isCall, methodIndicesByOwnerAndName, markedNodeIndices);
            return;
        }

        var resolved = char.IsUpper(receiver[0])
            ? ResolveCshtmlType(receiver, usings, knownTypeIds, typeIdsBySimpleName)
            : null;
        if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
        {
            MarkResolvedMemberAccess(
                resolved,
                member,
                isCall,
                line,
                tidx,
                relCshtmlPath,
                modelTypes,
                methodIndicesByOwnerAndName,
                markedNodeIndices,
                edgeAggregator);
            return;
        }

        if (isCall)
        {
            ProcessExtensionCall(
                member,
                line,
                relCshtmlPath,
                usings,
                modelTypes,
                nodes,
                methodIndicesByOwnerAndName,
                methodIndicesByName,
                staticExtensionOwnersByMethodName,
                typeIndexById,
                markedNodeIndices,
                edgeAggregator);
        }
    }

    private static void MarkModelMemberCalls(
        HashSet<string> modelTypes,
        string member,
        bool isCall,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        HashSet<int> markedNodeIndices)
    {
        if (!isCall) return;
        foreach (var mt in modelTypes)
        {
            if (methodIndicesByOwnerAndName.TryGetValue((mt, member), out var mIndices))
            {
                foreach (var mi in mIndices) markedNodeIndices.Add(mi);
            }
        }
    }

    private static void MarkResolvedMemberAccess(
        string resolved,
        string member,
        bool isCall,
        int line,
        int typeIndex,
        string relCshtmlPath,
        HashSet<string> modelTypes,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        markedNodeIndices.Add(typeIndex);
        RecordModelToTargetEdge(
            edgeAggregator,
            relCshtmlPath,
            modelTypes,
            resolved,
            isCall ? DependencyKind.MethodCall : DependencyKind.TypeReference,
            line);
        if (isCall && methodIndicesByOwnerAndName.TryGetValue((resolved, member), out var mIndices))
        {
            foreach (var mi in mIndices) markedNodeIndices.Add(mi);
        }
    }

    private static void ProcessExtensionCall(
        string member,
        int line,
        string relCshtmlPath,
        List<string> usings,
        HashSet<string> modelTypes,
        List<CodeNode> nodes,
        Dictionary<(string OwnerId, string Name), List<int>> methodIndicesByOwnerAndName,
        Dictionary<string, List<int>> methodIndicesByName,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName,
        Dictionary<string, int> typeIndexById,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        var matchedOwnerIds = new HashSet<string>(StringComparer.Ordinal);
        CollectStaticMethodMatches(member, usings, nodes, methodIndicesByName, markedNodeIndices, matchedOwnerIds);
        CollectSymbolExtensionOwners(member, usings, staticExtensionOwnersByMethodName, matchedOwnerIds);
        MarkMatchedOwners(
            matchedOwnerIds,
            line,
            relCshtmlPath,
            modelTypes,
            typeIndexById,
            markedNodeIndices,
            edgeAggregator);
    }

    private static void CollectStaticMethodMatches(
        string member,
        List<string> usings,
        List<CodeNode> nodes,
        Dictionary<string, List<int>> methodIndicesByName,
        HashSet<int> markedNodeIndices,
        HashSet<string> matchedOwnerIds)
    {
        if (!methodIndicesByName.TryGetValue(member, out var extCandidates)) return;

        var staticMatches = CollectUsingStaticMatches(extCandidates, nodes, usings);
        if (staticMatches.Count == 0 && extCandidates.Count <= 3)
        {
            staticMatches = CollectAllStaticMatches(extCandidates, nodes);
        }

        foreach (var mi in staticMatches)
        {
            markedNodeIndices.Add(mi);
            if (nodes[mi].ContainingTypeId is { } ownerId)
            {
                matchedOwnerIds.Add(ownerId);
            }
        }
    }

    private static List<int> CollectUsingStaticMatches(List<int> extCandidates, List<CodeNode> nodes, List<string> usings)
    {
        var staticMatches = new List<int>();
        foreach (var mi in extCandidates)
        {
            var mn = nodes[mi];
            if (!mn.IsStatic) continue;
            if (mn.Namespace is not null && usings.Contains(mn.Namespace))
            {
                staticMatches.Add(mi);
            }
        }
        return staticMatches;
    }

    private static List<int> CollectAllStaticMatches(List<int> extCandidates, List<CodeNode> nodes)
    {
        var staticMatches = new List<int>();
        foreach (var mi in extCandidates)
        {
            if (nodes[mi].IsStatic) staticMatches.Add(mi);
        }
        return staticMatches;
    }

    private static void CollectSymbolExtensionOwners(
        string member,
        List<string> usings,
        IReadOnlyDictionary<string, List<(string TypeId, string? Namespace)>>? staticExtensionOwnersByMethodName,
        HashSet<string> matchedOwnerIds)
    {
        if (matchedOwnerIds.Count != 0) return;
        if (staticExtensionOwnersByMethodName is null) return;
        if (!staticExtensionOwnersByMethodName.TryGetValue(member, out var extOwners)) return;

        var inUsingOwners = extOwners
            .Where(o => o.Namespace is not null && usings.Contains(o.Namespace))
            .Select(o => o.TypeId)
            .ToList();
        var chosenOwners = inUsingOwners.Count > 0
            ? inUsingOwners
            : (extOwners.Count <= 3 ? extOwners.Select(o => o.TypeId).ToList() : []);
        foreach (var ownerId in chosenOwners)
        {
            matchedOwnerIds.Add(ownerId);
        }
    }

    private static void MarkMatchedOwners(
        HashSet<string> matchedOwnerIds,
        int line,
        string relCshtmlPath,
        HashSet<string> modelTypes,
        Dictionary<string, int> typeIndexById,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        foreach (var ownerId in matchedOwnerIds)
        {
            if (typeIndexById.TryGetValue(ownerId, out var ownerIdx))
            {
                markedNodeIndices.Add(ownerIdx);
            }
            RecordModelToTargetEdge(edgeAggregator, relCshtmlPath, modelTypes, ownerId, DependencyKind.MethodCall, line);
        }
    }

    private static void ProcessTagHelpersByTagName(
        string content,
        string relCshtmlPath,
        HashSet<string> modelTypes,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByTagName,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<int>> methodIndicesByOwner,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        if (tagHelpersByTagName is not { Count: > 0 }) return;
        foreach (Match m in RazorRegexes.HtmlTagNameRegex().Matches(content))
        {
            var tagName = m.Groups[1].Value;
            if (tagHelpersByTagName.TryGetValue(tagName, out var helperIds))
            {
                var line = RazorTextParser.ComputeLineNumber(content, m.Index);
                foreach (var helperId in helperIds)
                {
                    MarkTagHelperTarget(
                        relCshtmlPath,
                        modelTypes,
                        helperId,
                        line,
                        typeIndexById,
                        methodIndicesByOwner,
                        markedNodeIndices,
                        edgeAggregator);
                }
            }
        }
    }

    private static void ProcessTagHelpersByAttrName(
        string content,
        string relCshtmlPath,
        HashSet<string> modelTypes,
        IReadOnlyDictionary<string, List<string>>? tagHelpersByAttrName,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<int>> methodIndicesByOwner,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        if (tagHelpersByAttrName is not { Count: > 0 }) return;
        foreach (var (attrName, helperIds) in tagHelpersByAttrName)
        {
            var attrIdx = content.IndexOf(attrName, StringComparison.OrdinalIgnoreCase);
            if (attrIdx >= 0)
            {
                var line = RazorTextParser.ComputeLineNumber(content, attrIdx);
                foreach (var helperId in helperIds)
                {
                    MarkTagHelperTarget(
                        relCshtmlPath,
                        modelTypes,
                        helperId,
                        line,
                        typeIndexById,
                        methodIndicesByOwner,
                        markedNodeIndices,
                        edgeAggregator);
                }
            }
        }
    }

    private static void MarkTagHelperTarget(
        string relCshtmlPath,
        HashSet<string> modelTypes,
        string helperId,
        int line,
        Dictionary<string, int> typeIndexById,
        Dictionary<string, List<int>> methodIndicesByOwner,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        if (typeIndexById.TryGetValue(helperId, out var hIdx))
        {
            markedNodeIndices.Add(hIdx);
        }
        if (methodIndicesByOwner.TryGetValue(helperId, out var hMethods))
        {
            foreach (var mi in hMethods) markedNodeIndices.Add(mi);
        }
        RecordModelToTargetEdge(edgeAggregator, relCshtmlPath, modelTypes, helperId, DependencyKind.TypeReference, line);
    }

    private static void ProcessChainedModelCalls(
        string content,
        HashSet<string> modelTypes,
        Dictionary<string, List<int>> methodIndicesByName,
        HashSet<int> markedNodeIndices)
    {
        // Chained calls on Model properties (e.g. @Model.BasketModel.Total())
        if (modelTypes.Count == 0) return;
        foreach (Match m in ChainedModelCallRegex().Matches(content))
        {
            var methodName = m.Groups[1].Value;
            if (methodIndicesByName.TryGetValue(methodName, out var mIndices) && mIndices.Count <= 3)
            {
                foreach (var mi in mIndices) markedNodeIndices.Add(mi);
            }
        }
    }

    private static void ProcessObjectCreations(
        string content,
        string relCshtmlPath,
        List<string> usings,
        HashSet<string> modelTypes,
        HashSet<string> knownTypeIds,
        Dictionary<string, List<string>> typeIdsBySimpleName,
        Dictionary<string, int> typeIndexById,
        HashSet<int> markedNodeIndices,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>? edgeAggregator)
    {
        // Direct object instantiations in .cshtml code blocks (e.g. new MyViewModel() or new Ns.MyViewModel())
        foreach (Match m in RazorRegexes.ObjectCreationRegex().Matches(content))
        {
            var resolved = ResolveCshtmlType(m.Groups[1].Value, usings, knownTypeIds, typeIdsBySimpleName);
            if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
            {
                markedNodeIndices.Add(tidx);
                RecordModelToTargetEdge(
                    edgeAggregator,
                    relCshtmlPath,
                    modelTypes,
                    resolved,
                    DependencyKind.ObjectCreation,
                    RazorTextParser.ComputeLineNumber(content, m.Index));
            }
        }
    }

    private static void ApplyMarkedRazorReferences(List<CodeNode> nodes, HashSet<int> markedNodeIndices)
    {
        foreach (var idx in markedNodeIndices)
        {
            var n = nodes[idx];
            var updatedMeta = n.Metadata is not null
                ? new Dictionary<string, string>(n.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            updatedMeta[MetadataKeys.ReferencedByRazorView] = "true";
            nodes[idx] = n with { Metadata = updatedMeta };
        }
    }

    /// <summary>
    /// Remaps edge locations originating from Razor components that still point into generated
    /// <c>obj/.../*_razor.g.cs</c> files back to the real <c>.razor</c> source file and line.
    /// </summary>
    internal static void RemapRazorGeneratedEdgeLocations(
        IReadOnlyList<RazorComponentInfo> components,
        IReadOnlyList<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        if (components.Count == 0 || edgeAggregator.Count == 0)
        {
            return;
        }

        var compByTypeId = BuildComponentIndex(components);
        var ownerTypeByMethodId = BuildMethodOwnerIndex(nodes);
        var linesByComp = new Dictionary<string, string[]>(StringComparer.Ordinal);

        List<((string From, string To, DependencyKind Kind) Key, int Weight, SourceLocation Remapped)>? updates = null;
        foreach (var kvp in edgeAggregator)
        {
            var loc = kvp.Value.Location;
            if (loc is null || !GeneratedCodeClassifier.IsRazorGeneratedFilePath(loc.FilePath))
            {
                continue;
            }

            var comp = ResolveComponentForRemap(compByTypeId, ownerTypeByMethodId, kvp.Key.From);
            if (comp is null)
            {
                continue;
            }

            var targetSimple = RazorTextParser.ExtractSimpleName(kvp.Key.To);
            var lines = GetComponentLines(linesByComp, comp);
            var line = FindTargetLineInRazorLines(lines, targetSimple);
            updates ??= [];
            updates.Add((kvp.Key, kvp.Value.Weight, new SourceLocation(comp.RelativePath, line, 1)));
        }

        if (updates is not null)
        {
            foreach (var (key, weight, remapped) in updates)
            {
                edgeAggregator[key] = (weight, remapped);
            }
        }
    }

    private static Dictionary<string, RazorComponentInfo> BuildComponentIndex(IReadOnlyList<RazorComponentInfo> components)
    {
        var compByTypeId = new Dictionary<string, RazorComponentInfo>(StringComparer.Ordinal);
        foreach (var comp in components)
        {
            compByTypeId.TryAdd(comp.TypeId, comp);
            compByTypeId.TryAdd($"{comp.ProjectName}::{comp.TypeId}", comp);
        }
        return compByTypeId;
    }

    private static Dictionary<string, string> BuildMethodOwnerIndex(IReadOnlyList<CodeNode> nodes)
    {
        var ownerTypeByMethodId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                ownerTypeByMethodId[n.Id] = n.ContainingTypeId;
            }
        }
        return ownerTypeByMethodId;
    }

    private static RazorComponentInfo? ResolveComponentForRemap(
        Dictionary<string, RazorComponentInfo> compByTypeId,
        Dictionary<string, string> ownerTypeByMethodId,
        string fromId)
    {
        if (compByTypeId.TryGetValue(fromId, out var comp))
        {
            return comp;
        }
        if (ownerTypeByMethodId.TryGetValue(fromId, out var ownerId) &&
            compByTypeId.TryGetValue(ownerId, out var ownerComp))
        {
            return ownerComp;
        }
        return null;
    }

    private static string[] GetComponentLines(Dictionary<string, string[]> linesByComp, RazorComponentInfo comp)
    {
        if (!linesByComp.TryGetValue(comp.TypeId, out var lines))
        {
            lines = comp.Content.Split('\n');
            linesByComp[comp.TypeId] = lines;
        }
        return lines;
    }

    internal static int FindTargetLineInRazorLines(string[] lines, string targetSimpleName)
    {
        if (string.IsNullOrWhiteSpace(targetSimpleName) || lines.Length == 0)
        {
            return 1;
        }

        var tagPrefix = "<" + targetSimpleName;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var idx = line.IndexOf(tagPrefix, StringComparison.Ordinal);
            while (idx >= 0)
            {
                var nextIdx = idx + tagPrefix.Length;
                if (nextIdx >= line.Length || char.IsWhiteSpace(line[nextIdx]) || line[nextIdx] is '/' or '>' or '.')
                {
                    return i + 1;
                }
                idx = line.IndexOf(tagPrefix, idx + 1, StringComparison.Ordinal);
            }
        }

        var wordPattern = new Regex($@"(?<![A-Za-z0-9_]){Regex.Escape(targetSimpleName)}(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);
        for (var i = 0; i < lines.Length; i++)
        {
            if (wordPattern.IsMatch(lines[i]))
            {
                return i + 1;
            }
        }

        return 1;
    }

    [GeneratedRegex(@"@model\s+([A-Za-z_][A-Za-z0-9_.<>,\s]*)", RegexOptions.CultureInvariant)]
    private static partial Regex ModelDirectiveRegex();

    [GeneratedRegex(@"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>\r\n]+>)?\s*(\()?", RegexOptions.CultureInvariant)]
    private static partial Regex MemberAccessRegex();

    [GeneratedRegex(@"\bModel(?:\.[A-Za-z_][A-Za-z0-9_]*)+\.([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex ChainedModelCallRegex();
}

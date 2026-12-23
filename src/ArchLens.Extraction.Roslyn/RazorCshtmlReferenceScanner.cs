using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

internal static partial class RazorCshtmlReferenceScanner
{
    [GeneratedRegex(@"<\s*([a-z][a-z0-9-]*)(?=[\s/>])", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagNameRegex();

    [GeneratedRegex(@"^\s*@inject\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*?)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex InjectDirectiveRegex();

    [GeneratedRegex(@"\bnew\s+([A-Z][A-Za-z0-9_\.]*)\s*(?:<|\(|\{)", RegexOptions.CultureInvariant)]
    private static partial Regex ObjectCreationRegex();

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

        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.Kind == NodeKind.Type)
            {
                typeIndexById[n.Id] = i;
                var simple = n.Name;
                var lt = simple.IndexOf('<');
                if (lt > 0) simple = simple[..lt];
                if (!typeIdsBySimpleName.TryGetValue(simple, out var list))
                {
                    list = [];
                    typeIdsBySimpleName[simple] = list;
                }
                list.Add(n.Id);
            }
            else if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                var key = (n.ContainingTypeId, n.Name);
                if (!methodIndicesByOwnerAndName.TryGetValue(key, out var list))
                {
                    list = [];
                    methodIndicesByOwnerAndName[key] = list;
                }
                list.Add(i);
                if (!methodIndicesByOwner.TryGetValue(n.ContainingTypeId, out var ownerMethods))
                {
                    ownerMethods = [];
                    methodIndicesByOwner[n.ContainingTypeId] = ownerMethods;
                }
                ownerMethods.Add(i);
                if (!methodIndicesByName.TryGetValue(n.Name, out var byName))
                {
                    byName = [];
                    methodIndicesByName[n.Name] = byName;
                }
                byName.Add(i);
            }
        }

        var markedNodeIndices = new HashSet<int>();

        foreach (var (_, projectFilePath) in projects)
        {
            if (string.IsNullOrWhiteSpace(projectFilePath)) continue;
            var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
            if (string.IsNullOrWhiteSpace(projectDir) || !Directory.Exists(projectDir)) continue;

            var cshtmlFiles = RazorTextParser.EnumerateFilesByExtension(projectDir, ".cshtml");
            if (cshtmlFiles.Count == 0) continue;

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
                    catch { }
                }
            }

            foreach (var file in cshtmlFiles)
            {
                if (Path.GetFileName(file).Equals("_ViewImports.cshtml", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string content;
                try { content = File.ReadAllText(file); }
                catch { continue; }

                var relCshtmlPath = rootDir is not null
                    ? SymbolDependencyExtractor.MakeRelativePath(rootDir, file)
                    : Path.GetFileName(file);
                var usings = RazorTextParser.CollectEffectiveUsings(file, projectDir, viewImportsByDir, content);

                string? ResolveCshtmlType(string rawType)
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

                var modelTypes = new HashSet<string>(StringComparer.Ordinal);
                foreach (Match m in System.Text.RegularExpressions.Regex.Matches(content, @"@model\s+([A-Za-z_][A-Za-z0-9_.<>,\s]*)", RegexOptions.CultureInvariant))
                {
                    var resolved = ResolveCshtmlType(m.Groups[1].Value);
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        modelTypes.Add(resolved);
                    }
                }

                void RecordModelToTargetEdge(string targetTypeId, DependencyKind kind, int line)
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

                foreach (Match m in InjectDirectiveRegex().Matches(content))
                {
                    var resolved = ResolveCshtmlType(m.Groups[1].Value);
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        RecordModelToTargetEdge(resolved, DependencyKind.FieldOrProperty, RazorTextParser.ComputeLineNumber(content, m.Index));
                    }
                }

                // Static or type-qualified accesses and extension method calls in .cshtml
                // (e.g. @Html.FormBlock(...), ManageNavPages.IndexNavClass(ViewContext), ViewData.AddActivePage(...))
                foreach (Match m in System.Text.RegularExpressions.Regex.Matches(content, @"\b([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*(?:<[^>\r\n]+>)?\s*(\()?", RegexOptions.CultureInvariant))
                {
                    var receiver = m.Groups[1].Value;
                    var member = m.Groups[2].Value;
                    var isCall = m.Groups[3].Success;
                    var line = RazorTextParser.ComputeLineNumber(content, m.Index);
                    if (receiver == "Model")
                    {
                        if (isCall)
                        {
                            foreach (var mt in modelTypes)
                            {
                                if (methodIndicesByOwnerAndName.TryGetValue((mt, member), out var mIndices))
                                {
                                    foreach (var mi in mIndices) markedNodeIndices.Add(mi);
                                }
                            }
                        }
                        continue;
                    }

                    var resolved = char.IsUpper(receiver[0]) ? ResolveCshtmlType(receiver) : null;
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        RecordModelToTargetEdge(resolved, isCall ? DependencyKind.MethodCall : DependencyKind.TypeReference, line);
                        if (isCall && methodIndicesByOwnerAndName.TryGetValue((resolved, member), out var mIndices))
                        {
                            foreach (var mi in mIndices) markedNodeIndices.Add(mi);
                        }
                    }
                    else if (isCall)
                    {
                        var matchedOwnerIds = new HashSet<string>(StringComparer.Ordinal);

                        if (methodIndicesByName.TryGetValue(member, out var extCandidates))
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

                            if (staticMatches.Count == 0 && extCandidates.Count <= 3)
                            {
                                foreach (var mi in extCandidates)
                                {
                                    if (nodes[mi].IsStatic) staticMatches.Add(mi);
                                }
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

                        // Type-scope fallback when IncludeMethods == false: resolve static/extension methods from Roslyn symbols
                        if (matchedOwnerIds.Count == 0 &&
                            staticExtensionOwnersByMethodName is not null &&
                            staticExtensionOwnersByMethodName.TryGetValue(member, out var extOwners))
                        {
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

                        foreach (var ownerId in matchedOwnerIds)
                        {
                            if (typeIndexById.TryGetValue(ownerId, out var ownerIdx))
                            {
                                markedNodeIndices.Add(ownerIdx);
                            }
                            RecordModelToTargetEdge(ownerId, DependencyKind.MethodCall, line);
                        }
                    }
                }

                // Custom TagHelper elements (<display-label-tag ...>) and attributes
                if (tagHelpersByTagName is { Count: > 0 })
                {
                    foreach (Match m in HtmlTagNameRegex().Matches(content))
                    {
                        var tagName = m.Groups[1].Value;
                        if (tagHelpersByTagName.TryGetValue(tagName, out var helperIds))
                        {
                            var line = RazorTextParser.ComputeLineNumber(content, m.Index);
                            foreach (var helperId in helperIds)
                            {
                                if (typeIndexById.TryGetValue(helperId, out var hIdx))
                                {
                                    markedNodeIndices.Add(hIdx);
                                }
                                if (methodIndicesByOwner.TryGetValue(helperId, out var hMethods))
                                {
                                    foreach (var mi in hMethods) markedNodeIndices.Add(mi);
                                }
                                RecordModelToTargetEdge(helperId, DependencyKind.TypeReference, line);
                            }
                        }
                    }
                }

                if (tagHelpersByAttrName is { Count: > 0 })
                {
                    foreach (var (attrName, helperIds) in tagHelpersByAttrName)
                    {
                        var attrIdx = content.IndexOf(attrName, StringComparison.OrdinalIgnoreCase);
                        if (attrIdx >= 0)
                        {
                            var line = RazorTextParser.ComputeLineNumber(content, attrIdx);
                            foreach (var helperId in helperIds)
                            {
                                if (typeIndexById.TryGetValue(helperId, out var hIdx))
                                {
                                    markedNodeIndices.Add(hIdx);
                                }
                                if (methodIndicesByOwner.TryGetValue(helperId, out var hMethods))
                                {
                                    foreach (var mi in hMethods) markedNodeIndices.Add(mi);
                                }
                                RecordModelToTargetEdge(helperId, DependencyKind.TypeReference, line);
                            }
                        }
                    }
                }

                // Chained calls on Model properties (e.g. @Model.BasketModel.Total())
                if (modelTypes.Count > 0)
                {
                    foreach (Match m in System.Text.RegularExpressions.Regex.Matches(content, @"\bModel(?:\.[A-Za-z_][A-Za-z0-9_]*)+\.([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.CultureInvariant))
                    {
                        var methodName = m.Groups[1].Value;
                        if (methodIndicesByName.TryGetValue(methodName, out var mIndices) && mIndices.Count <= 3)
                        {
                            foreach (var mi in mIndices) markedNodeIndices.Add(mi);
                        }
                    }
                }

                // Direct object instantiations in .cshtml code blocks (e.g. new MyViewModel() or new Ns.MyViewModel())
                foreach (Match m in ObjectCreationRegex().Matches(content))
                {
                    var resolved = ResolveCshtmlType(m.Groups[1].Value);
                    if (resolved is not null && typeIndexById.TryGetValue(resolved, out var tidx))
                    {
                        markedNodeIndices.Add(tidx);
                        RecordModelToTargetEdge(resolved, DependencyKind.ObjectCreation, RazorTextParser.ComputeLineNumber(content, m.Index));
                    }
                }
            }
        }

        foreach (var idx in markedNodeIndices)
        {
            var n = nodes[idx];
            var updatedMeta = n.Metadata is not null
                ? new Dictionary<string, string>(n.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            updatedMeta["referencedByRazorView"] = "true";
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

        var compByTypeId = new Dictionary<string, RazorComponentInfo>(StringComparer.Ordinal);
        foreach (var comp in components)
        {
            compByTypeId.TryAdd(comp.TypeId, comp);
            compByTypeId.TryAdd($"{comp.ProjectName}::{comp.TypeId}", comp);
        }

        var ownerTypeByMethodId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                ownerTypeByMethodId[n.Id] = n.ContainingTypeId;
            }
        }

        var linesByComp = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] GetLines(RazorComponentInfo comp)
        {
            if (!linesByComp.TryGetValue(comp.TypeId, out var lines))
            {
                lines = comp.Content.Split('\n');
                linesByComp[comp.TypeId] = lines;
            }
            return lines;
        }

        List<((string From, string To, DependencyKind Kind) Key, int Weight, SourceLocation Remapped)>? updates = null;
        foreach (var kvp in edgeAggregator)
        {
            var loc = kvp.Value.Location;
            if (loc is null || !GeneratedCodeClassifier.IsRazorGeneratedFilePath(loc.FilePath))
            {
                continue;
            }

            if (!compByTypeId.TryGetValue(kvp.Key.From, out var comp) &&
                !(ownerTypeByMethodId.TryGetValue(kvp.Key.From, out var ownerId) && compByTypeId.TryGetValue(ownerId, out comp)))
            {
                continue;
            }

            var targetSimple = RazorTextParser.ExtractSimpleName(kvp.Key.To);
            var line = FindTargetLineInRazorLines(GetLines(comp), targetSimple);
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

}

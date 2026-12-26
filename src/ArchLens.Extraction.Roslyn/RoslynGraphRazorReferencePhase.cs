using ArchLens.Model;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphRazorReferencePhase
{
    internal static async Task RunAsync(RoslynGraphExtractionState state)
    {
        // Build project-reference visibility map so Razor components never resolve types from unreferenced projects
        var projectByTypeId = BuildProjectByTypeId(state.Nodes);
        var allowedProjectsByProject = RoslynTypeGraphExtractor.BuildTransitiveProjectVisibility(state.ProjectInfos);

        var regexComponents = state.CoveredRazorSourcePaths.Count > 0
            ? state.AllRazorComponents.Where(c => !state.CoveredRazorSourcePaths.Contains(c.RelativePath)).ToList()
            : state.AllRazorComponents;

        // Pass 2d: Record Razor markup / @inject / @layout / @code type references for .razor components not already covered by Roslyn source-generator trees
        RazorMetadataScanner.ResolveAndRecordReferences(
            regexComponents, state.KnownTypeIds, state.EdgeAggregator, projectByTypeId, allowedProjectsByProject);
        if (state.Options.IncludeMethods)
        {
            RazorMetadataScanner.ResolveMethodReferences(
                regexComponents, state.Nodes, state.EdgeAggregator, state.KnownTypeIds);

            // Wire unqualified @code method calls to methods inherited from @inherits base classes
            // (e.g. CallRequestRefresh() in MainLayout.razor inheriting BlazorLayoutComponent).
            if (state.AllRazorComponents.Count > 0)
            {
                ResolveInheritedRazorCodeCalls(state);
            }
        }

        RazorMetadataScanner.RemapRazorGeneratedEdgeLocations(state.AllRazorComponents, state.Nodes, state.EdgeAggregator);
        MarkCshtmlViewReferences(state);

        if (state.Options.ScanTestReferences && !state.Options.IncludeTestProjects &&
            state.ExcludedTestProjects is { Count: > 0 } excludedTestProjects)
        {
            await RoslynTestReferenceScanner.TagTestReferencedProductionNodesAsync(
                excludedTestProjects, state.Nodes, state.KnownTypeIds, state.KnownMethodIds,
                state.ProjectNameByAssemblyName, state.CancellationToken);
        }
    }

    private static Dictionary<string, string> BuildProjectByTypeId(List<CodeNode> nodes)
    {
        var projectByTypeId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Type && !string.IsNullOrEmpty(n.ProjectName))
            {
                projectByTypeId[n.Id] = n.ProjectName;
            }
        }
        return projectByTypeId;
    }

    private static void ResolveInheritedRazorCodeCalls(RoslynGraphExtractionState state)
    {
        var inheritsByType = BuildInheritsByType(state.EdgeAggregator);
        var methodsByOwnerAndName = BuildMethodsByOwnerAndName(state.Nodes);
        foreach (var comp in state.AllRazorComponents)
        {
            ResolveInheritedCallsForComponent(comp, inheritsByType, methodsByOwnerAndName, state.EdgeAggregator);
        }
    }

    private static Dictionary<string, List<string>> BuildInheritsByType(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        var inheritsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var key in edgeAggregator.Keys)
        {
            if (key.Kind != DependencyKind.Inherits) continue;
            if (!inheritsByType.TryGetValue(key.From, out var list))
            {
                list = [];
                inheritsByType[key.From] = list;
            }
            list.Add(key.To);
        }
        return inheritsByType;
    }

    private static Dictionary<(string OwnerId, string Name), List<string>> BuildMethodsByOwnerAndName(List<CodeNode> nodes)
    {
        var methodsByOwnerAndName = new Dictionary<(string OwnerId, string Name), List<string>>();
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
            {
                var mk = (n.ContainingTypeId, n.Name);
                if (!methodsByOwnerAndName.TryGetValue(mk, out var list))
                {
                    list = [];
                    methodsByOwnerAndName[mk] = list;
                }
                list.Add(n.Id);
            }
        }
        return methodsByOwnerAndName;
    }

    private static void ResolveInheritedCallsForComponent(
        RazorComponentInfo comp,
        Dictionary<string, List<string>> inheritsByType,
        Dictionary<(string OwnerId, string Name), List<string>> methodsByOwnerAndName,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        var codeStats = RazorMetadataScanner.AnalyzeCodeBlocks(comp);
        if (codeStats.Methods.Count == 0) return;

        var baseChain = CollectBaseClassChain(comp.TypeId, inheritsByType);
        if (baseChain.Count == 0) return;

        foreach (var rm in codeStats.Methods)
        {
            foreach (var callee in rm.CalledMethodNames)
            {
                AddInheritedCalleeEdges(rm, callee, baseChain, methodsByOwnerAndName, comp.RelativePath, edgeAggregator);
            }
        }
    }

    private static List<string> CollectBaseClassChain(
        string typeId,
        Dictionary<string, List<string>> inheritsByType)
    {
        // Collect base class chain via BFS over Inherits edges
        var baseChain = new List<string>();
        var seenBases = new HashSet<string>(StringComparer.Ordinal) { typeId };
        var queue = new Queue<string>();
        queue.Enqueue(typeId);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!inheritsByType.TryGetValue(cur, out var parents)) continue;
            foreach (var parent in parents)
            {
                if (seenBases.Add(parent))
                {
                    baseChain.Add(parent);
                    queue.Enqueue(parent);
                }
            }
        }
        return baseChain;
    }

    private static void AddInheritedCalleeEdges(
        RazorCodeMethodInfo rm,
        string callee,
        List<string> baseChain,
        Dictionary<(string OwnerId, string Name), List<string>> methodsByOwnerAndName,
        string relativePath,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        foreach (var baseId in baseChain)
        {
            if (!methodsByOwnerAndName.TryGetValue((baseId, callee), out var baseTargets))
            {
                continue;
            }
            foreach (var targetId in baseTargets)
            {
                if (!string.Equals(targetId, rm.MethodId, StringComparison.Ordinal))
                {
                    SymbolDependencyExtractor.AddEdge(
                        edgeAggregator, rm.MethodId, targetId, DependencyKind.MethodCall,
                        new SourceLocation(relativePath, rm.StartLine, 1));
                }
            }
            break;
        }
    }

    private static void MarkCshtmlViewReferences(RoslynGraphExtractionState state)
    {
        var (staticExtOwners, tagHelpersByTag, tagHelpersByAttr) =
            RoslynTypeGraphExtractor.CollectCshtmlHelperLookups(state.CompiledProjects, state.CollidingTypeIds);
        RazorMetadataScanner.MarkCshtmlViewReferences(
            state.CompiledProjects.Select(c => (c.Selected.NormalizedName, c.Selected.Project.FilePath)).ToList(),
            state.Nodes,
            state.KnownTypeIds,
            rootDir: state.RootDir,
            edgeAggregator: state.EdgeAggregator,
            staticExtensionOwnersByMethodName: staticExtOwners,
            tagHelpersByTagName: tagHelpersByTag,
            tagHelpersByAttrName: tagHelpersByAttr);
    }
}

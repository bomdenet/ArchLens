using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphGeneratedCallPhase
{
    internal static void Run(RoslynGraphExtractionState state)
    {
        if (state.Options.IncludeGeneratedCode)
        {
            return;
        }
        for (var idx = 0; idx < state.CompiledProjects.Count; idx++)
        {
            var (selected, compilation, types, _) = state.CompiledProjects[idx];
            var getModel = state.SemanticModelsByProject[idx];
            var treeResult = SourceGeneratorTreeExtractor.ExtractFromCompilation(
                compilation, getModel, state.KnownTypeIds, state.KnownMethodIds,
                state.RootDir, state.ProjectNameByAssemblyName);
            RecordTreeResult(state, treeResult, selected.NormalizedName);

            var contractResult = SourceGeneratorContractAnalyzer.AnalyzeCompilation(
                compilation, types, getModel, state.KnownTypeIds, state.KnownMethodIds,
                state.ProjectNameByAssemblyName);
            RecordContractResult(state, contractResult, selected.NormalizedName);
        }
    }

    private static void RecordTreeResult(
        RoslynGraphExtractionState state,
        SourceGeneratorExtractionResult result,
        string projectName)
    {
        AddTargetProjects(state.GeneratedCalledMethodProjects, result.CalledMethods, projectName);
        AddTargetProjects(state.GeneratedCalledTypeProjects, result.ReferencedTypes, projectName);
        AddTargetProjects(state.GeneratedCalledMethodProjects, result.RazorReferencedMethods, projectName);
        AddTargetProjects(state.RazorReferencedByGeneratorProjects, result.RazorReferencedTypes, projectName);
        state.CoveredRazorSourcePaths.UnionWith(result.CoveredRazorSourcePaths);

        foreach (var edge in result.SemanticEdges)
        {
            EmitSemanticEdge(state, edge.FromTypeId, edge.ToTypeId, edge.Kind, edge.Location);
        }
    }

    private static void RecordContractResult(
        RoslynGraphExtractionState state,
        SourceGeneratorContractResult result,
        string projectName)
    {
        AddTargetProjects(state.GeneratedCalledMethodProjects, result.CalledMethods, projectName);
        AddTargetProjects(state.GeneratedCalledTypeProjects, result.ReferencedTypes, projectName);

        foreach (var (fromId, toId, kind) in result.SemanticEdges)
        {
            EmitSemanticEdge(state, fromId, toId, kind, null);
        }
    }

    private static void EmitSemanticEdge(
        RoslynGraphExtractionState state,
        string fromTypeId,
        string toTypeId,
        DependencyKind kind,
        SourceLocation? location)
    {
        if (string.Equals(fromTypeId, toTypeId, StringComparison.Ordinal) ||
            !state.KnownTypeIds.Contains(fromTypeId) ||
            !state.KnownTypeIds.Contains(toTypeId))
        {
            return;
        }
        SymbolDependencyExtractor.AddEdge(state.EdgeAggregator, fromTypeId, toTypeId, kind, location);
    }

    private static void AddTargetProjects(
        Dictionary<string, HashSet<string>> projectsByTarget,
        IEnumerable<string> targets,
        string projectName)
    {
        foreach (var id in targets)
        {
            if (!projectsByTarget.TryGetValue(id, out var projs))
            {
                projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                projectsByTarget[id] = projs;
            }
            projs.Add(projectName);
        }
    }
}

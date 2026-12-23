using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphGeneratedCallPhase
{
    internal static void Run(RoslynGraphExtractionState state)
    {
        // Scan source-generated trees for calls/instantiations targeting user methods and types
        // so dead-code analysis keeps user hooks invoked by source generators (Zomp, Vogen, etc) alive.
        if (state.Options.IncludeGeneratedCode)
        {
            return;
        }
        for (var idx = 0; idx < state.CompiledProjects.Count; idx++)
        {
            var (selected, compilation, _, _) = state.CompiledProjects[idx];
            var (genMethods, genTypes) = SymbolDependencyExtractor.CollectUserTargetsCalledFromGeneratedTrees(
                compilation, state.SemanticModelsByProject[idx], state.KnownTypeIds, state.KnownMethodIds,
                state.ProjectNameByAssemblyName);
            AddTargetProjects(state.GeneratedCalledMethodProjects, genMethods, selected.NormalizedName);
            AddTargetProjects(state.GeneratedCalledTypeProjects, genTypes, selected.NormalizedName);
        }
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

using ArchLens.Model;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphScanPhase
{
    internal static void Run(RoslynGraphExtractionState state)
    {
        CollectAssemblyAttributeReferencedTypes(state);
        ExtractPerProjectMetadata(state);
        EmitXamlTypeReferences(state);
    }

    private static void CollectAssemblyAttributeReferencedTypes(RoslynGraphExtractionState state)
    {
        foreach (var (selected, compilation, _, _) in state.CompiledProjects)
        {
            var projAttrSet = new HashSet<string>(StringComparer.Ordinal);
            RoslynSymbolMetadataHelper.CollectAssemblyAttributeReferencedTypes(compilation, projAttrSet);
            state.AssemblyAttrReferencedTypes.UnionWith(projAttrSet);
            if (projAttrSet.Count > 0)
            {
                state.AssemblyAttrReferencedTypesByProject[selected.NormalizedName] = projAttrSet;
                AddTargetProjects(state.AssemblyAttrProjectsByTarget, projAttrSet, selected.NormalizedName);
            }
        }
    }

    private static void AddTargetProjects(
        Dictionary<string, HashSet<string>> projectsByTarget,
        IEnumerable<string> targets,
        string projectName)
    {
        foreach (var target in targets)
        {
            if (!projectsByTarget.TryGetValue(target, out var projs))
            {
                projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                projectsByTarget[target] = projs;
            }
            projs.Add(projectName);
        }
    }

    private static void ExtractPerProjectMetadata(RoslynGraphExtractionState state)
    {
        foreach (var (selected, compilation, _, _) in state.CompiledProjects)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            var getSemanticModel = CreateSemanticModelProvider(compilation);
            state.SemanticModelsByProject.Add(getSemanticModel);
            ExtractProjectDiMetadata(selected, compilation, getSemanticModel, state);
            ExtractProjectXamlMetadata(selected, state);
            ExtractProjectRazorMetadata(selected, compilation, state);
        }
    }

    private static Func<SyntaxTree, SemanticModel> CreateSemanticModelProvider(Compilation compilation)
    {
        var semanticModels = new Dictionary<SyntaxTree, SemanticModel>();
        return GetSemanticModel;

        SemanticModel GetSemanticModel(SyntaxTree tree)
        {
            if (!semanticModels.TryGetValue(tree, out var sm))
            {
                sm = compilation.GetSemanticModel(tree);
                semanticModels[tree] = sm;
            }
            return sm;
        }
    }

    private static void ExtractProjectDiMetadata(
        SelectedProject selected,
        Compilation compilation,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        RoslynGraphExtractionState state)
    {
        var (projDiRegs, minimalApiHandlers, wiringByRegistrar) = DiRegistrationExtractor.Extract(
            compilation, selected.NormalizedName, state.RootDir, getSemanticModel, state.Options.IncludeGeneratedCode);
        state.DiRegistrations.AddRange(projDiRegs);
        state.AllMinimalApiHandlers.UnionWith(minimalApiHandlers);
        AddTargetProjects(state.MinimalApiProjectsByTarget, minimalApiHandlers, selected.NormalizedName);
        foreach (var (regId, svcSet) in wiringByRegistrar)
        {
            if (!state.AllDiWiringServicesByRegistrar.TryGetValue(regId, out var combined))
            {
                combined = new HashSet<string>(StringComparer.Ordinal);
                state.AllDiWiringServicesByRegistrar[regId] = combined;
            }
            combined.UnionWith(svcSet);
        }
    }

    private static void ExtractProjectXamlMetadata(SelectedProject selected, RoslynGraphExtractionState state)
    {
        var xamlScan = XamlMetadataScanner.ScanProjectDirectory(selected.Project.FilePath, state.RootDir, selected.NormalizedName);
        state.AllUiEntryPoints.UnionWith(xamlScan.UiEntryPointTypeIds);
        state.AllXamlClasses.UnionWith(xamlScan.XamlClassTypeIds);
        state.AllXamlTypeRefs.AddRange(xamlScan.TypeReferences);
        foreach (var (xamlTypeId, handlers) in xamlScan.EventHandlerNamesByTypeId)
        {
            if (!state.AllXamlEventHandlers.TryGetValue(xamlTypeId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                state.AllXamlEventHandlers[xamlTypeId] = set;
            }
            set.UnionWith(handlers);
        }
    }

    private static void ExtractProjectRazorMetadata(
        SelectedProject selected,
        Compilation compilation,
        RoslynGraphExtractionState state)
    {
        var meta = selected.Project.FilePath is not null && state.ProjectMetaByPath.TryGetValue(selected.Project.FilePath, out var pm)
            ? pm
            : null;
        var outputKind = compilation.Options.OutputKind.ToString();
        var projectGlobalUsings = RoslynTypeGraphExtractor.CollectProjectGlobalUsings(compilation);
        var razorScan = RazorMetadataScanner.ScanProjectDirectory(
            selected.Project.FilePath, selected.NormalizedName, meta?.RootNamespace, outputKind, state.RootDir, projectGlobalUsings);
        foreach (var comp in razorScan.Components)
        {
            state.AllRazorComponents.Add(comp);
            state.AllRazorComponentIds.Add(comp.TypeId);
            if (comp.IsEntryPoint)
            {
                state.AllUiEntryPoints.Add(comp.TypeId);
            }

            if (state.KnownTypeIds.Add(comp.TypeId))
            {
                state.RazorAddedCountByProject[selected.NormalizedName] =
                    state.RazorAddedCountByProject.GetValueOrDefault(selected.NormalizedName) + 1;
            }
        }
    }

    private static void EmitXamlTypeReferences(RoslynGraphExtractionState state)
    {
        foreach (var (fromId, toId, loc) in state.AllXamlTypeRefs)
        {
            if ((state.KnownTypeIds.Contains(fromId) || fromId.StartsWith("project:", StringComparison.Ordinal)) &&
                state.KnownTypeIds.Contains(toId) &&
                !string.Equals(fromId, toId, StringComparison.Ordinal))
            {
                SymbolDependencyExtractor.AddEdge(state.EdgeAggregator, fromId, toId, DependencyKind.TypeReference, loc);
            }
        }
    }
}

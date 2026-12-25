using ArchLens.Model;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphIndexPhase
{
    internal static void Run(RoslynGraphExtractionState state)
    {
        SeedProjectNameMaps(state);
        ComputeCollidingTypeIds(state);
        CollectMemberBodyAndRazorCalls(state);
        state.HasUserDefinedConversions = DetectUserDefinedConversions(state.CompiledProjects);
    }

    private static void SeedProjectNameMaps(RoslynGraphExtractionState state)
    {
        SeedPreservedProjectMaps(state);
        SeedCompiledProjectMaps(state);
        SeedExtraAssemblyNameMappings(state);
        SeedPreservedAssemblyNameMappings(state);
        SeedPreservedTypeMappings(state);
        SeedCompiledTypeMappings(state);
    }

    private static void SeedPreservedProjectMaps(RoslynGraphExtractionState state)
    {
        // Seed with preserved unaffected projects during incremental updates so direct <ProjectReference>
        // edges to unchanged projects are never dropped as transitive.
        foreach (var preservedProj in state.ProjectInfos)
        {
            if (string.IsNullOrWhiteSpace(preservedProj.Name)) continue;
            state.LoadedProjectNameMap[preservedProj.Name] = preservedProj.Name;
            if (!string.IsNullOrWhiteSpace(preservedProj.FilePath))
            {
                try
                {
                    var fullPreserved = ResolveProjectFullPath(preservedProj.FilePath, state.RootDir);
                    state.CompiledNameByFullPath[fullPreserved] = preservedProj.Name;
                }
                catch (Exception ex)
                {
                    // Ignore malformed path
                    ArchLensDiagnostics.Report("roslyn-index", $"Failed to resolve preserved project path '{preservedProj.FilePath}'.", ex);
                }
            }
        }
    }

    private static string ResolveProjectFullPath(string filePath, string rootDir) =>
        Path.IsPathRooted(filePath)
            ? Path.GetFullPath(filePath)
            : Path.GetFullPath(Path.Combine(rootDir, filePath));

    private static void SeedCompiledProjectMaps(RoslynGraphExtractionState state)
    {
        state.CompiledNameByProjectId = state.CompiledProjects.ToDictionary(
            c => c.Selected.Project.Id, c => c.Selected.NormalizedName);
        foreach (var c in state.CompiledProjects)
        {
            state.LoadedProjectNameMap[c.Selected.NormalizedName] = c.Selected.NormalizedName;
            if (!string.IsNullOrWhiteSpace(c.Selected.Project.FilePath))
            {
                state.CompiledNameByFullPath[Path.GetFullPath(c.Selected.Project.FilePath)] = c.Selected.NormalizedName;
            }
        }
    }

    private static void SeedExtraAssemblyNameMappings(RoslynGraphExtractionState state)
    {
        if (state.ExtraAssemblyNameMap is null)
        {
            return;
        }
        foreach (var (asmName, projName) in state.ExtraAssemblyNameMap)
        {
            if (!string.IsNullOrWhiteSpace(asmName) && !string.IsNullOrWhiteSpace(projName))
            {
                state.ProjectNameByAssemblyName.TryAdd(asmName, projName);
            }
        }
    }

    private static void SeedPreservedAssemblyNameMappings(RoslynGraphExtractionState state)
    {
        // Seed preserved projects' custom <AssemblyName> -> ProjectName mappings so cross-project edges
        // to colliding types in unchanged projects resolve accurately during warm/cold incremental updates.
        foreach (var preservedProj in state.ProjectInfos)
        {
            if (string.IsNullOrWhiteSpace(preservedProj.Name)) continue;
            state.ProjectNameByAssemblyName.TryAdd(preservedProj.Name, preservedProj.Name);
            if (string.IsNullOrWhiteSpace(preservedProj.FilePath)) continue;
            try
            {
                var fullPreserved = ResolveProjectFullPath(preservedProj.FilePath, state.RootDir);
                CsprojMetadata? preservedMeta = null;
                if (!state.ProjectMetaByPath.TryGetValue(fullPreserved, out preservedMeta) && File.Exists(fullPreserved))
                {
                    preservedMeta = CsprojMetadataReader.Read(fullPreserved, preservedProj.TargetFramework);
                }
                if (!string.IsNullOrWhiteSpace(preservedMeta?.AssemblyName))
                {
                    state.ProjectNameByAssemblyName.TryAdd(preservedMeta.AssemblyName, preservedProj.Name);
                }
            }
            catch (Exception ex)
            {
                // Ignore malformed path
                ArchLensDiagnostics.Report("roslyn-index", $"Failed to seed assembly name mapping from '{preservedProj.FilePath}'.", ex);
            }
        }
    }

    private static void SeedPreservedTypeMappings(RoslynGraphExtractionState state)
    {
        // Include preserved type nodes from unchanged projects during incremental updates so colliding
        // type/method IDs retain their {ProjectName}:: disambiguation prefix across warm edits.
        foreach (var preserved in state.Nodes)
        {
            if (preserved.Kind != NodeKind.Type || string.IsNullOrWhiteSpace(preserved.ProjectName))
            {
                continue;
            }
            state.ProjectNameByAssemblyName.TryAdd(preserved.ProjectName, preserved.ProjectName);
            var sepIdx = preserved.Id.IndexOf("::", StringComparison.Ordinal);
            var rawId = sepIdx >= 0 ? preserved.Id[(sepIdx + 2)..] : preserved.Id;
            AddProjectForRawType(state.ProjectsByRawType, rawId, preserved.ProjectName);
        }
    }

    private static void SeedCompiledTypeMappings(RoslynGraphExtractionState state)
    {
        foreach (var (sel, comp, projTypes, _) in state.CompiledProjects)
        {
            if (!string.IsNullOrWhiteSpace(comp.AssemblyName))
            {
                state.ProjectNameByAssemblyName.TryAdd(comp.AssemblyName, sel.NormalizedName);
            }
            foreach (var t in projTypes)
            {
                var rawId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(t, sel.NormalizedName);
                AddProjectForRawType(state.ProjectsByRawType, rawId, sel.NormalizedName);
            }
        }
    }

    private static void AddProjectForRawType(
        Dictionary<string, HashSet<string>> projectsByRawType,
        string rawId,
        string projectName)
    {
        if (!projectsByRawType.TryGetValue(rawId, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            projectsByRawType[rawId] = set;
        }
        set.Add(projectName);
    }

    private static void ComputeCollidingTypeIds(RoslynGraphExtractionState state)
    {
        state.CollidingTypeIds = state.ProjectsByRawType
            .Where(kv => kv.Value.Count > 1)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (state.CollidingTypeIds.Count == 0)
        {
            return;
        }

        RemapCollidingTypeIds(state);
        if (state.Options.IncludeMethods)
        {
            RemapCollidingMethodIds(state);
        }
    }

    private static void RemapCollidingTypeIds(RoslynGraphExtractionState state)
    {
        foreach (var rawId in state.CollidingTypeIds)
        {
            state.KnownTypeIds.Remove(rawId);
            foreach (var pName in state.ProjectsByRawType[rawId])
            {
                state.KnownTypeIds.Add($"{pName}::{rawId}");
            }
        }
    }

    private static void RemapCollidingMethodIds(RoslynGraphExtractionState state)
    {
        foreach (var (sel, _, projTypes, epMethod) in state.CompiledProjects)
        {
            foreach (var t in projTypes)
            {
                var rawTypeId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(t, sel.NormalizedName);
                if (!state.CollidingTypeIds.Contains(rawTypeId))
                {
                    continue;
                }
                foreach (var m in RoslynSymbolMetadataHelper.CollectProjectMethods(t, epMethod))
                {
                    var impl = SymbolDependencyExtractor.ResolveImplementation(m);
                    var rawMethodId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(impl, sel.NormalizedName);
                    state.KnownMethodIds.Remove(rawMethodId);
                    state.KnownMethodIds.Add($"{sel.NormalizedName}::{rawMethodId}");
                }
            }
        }
    }

    private static void CollectMemberBodyAndRazorCalls(RoslynGraphExtractionState state)
    {
        if (!state.Options.IncludeMethods)
        {
            return;
        }
        for (var idx = 0; idx < state.CompiledProjects.Count; idx++)
        {
            var (selected, _, types, _) = state.CompiledProjects[idx];
            var getSemanticModel = state.SemanticModelsByProject[idx];
            foreach (var type in types)
            {
                CollectMemberBodyCallsForType(selected, type, getSemanticModel, state);
            }
        }
    }

    private static void CollectMemberBodyCallsForType(
        SelectedProject selected,
        INamedTypeSymbol type,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        RoslynGraphExtractionState state)
    {
        var rawCallerTypeId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, selected.NormalizedName);
        var callerTypeId = state.CollidingTypeIds.Contains(rawCallerTypeId)
            ? $"{selected.NormalizedName}::{rawCallerTypeId}"
            : rawCallerTypeId;
        var calledIds = SymbolDependencyExtractor.CollectMethodsCalledFromPropertiesAndInitializers(
            type, state.KnownMethodIds, getSemanticModel, state.CollidingTypeIds, state.ProjectNameByAssemblyName);
        foreach (var targetMethodId in calledIds)
        {
            if (!state.CalledFromMemberBodyByTarget.TryGetValue(targetMethodId, out var callers))
            {
                callers = new HashSet<string>(StringComparer.Ordinal);
                state.CalledFromMemberBodyByTarget[targetMethodId] = callers;
            }
            callers.Add(callerTypeId);
        }

        if (state.AllRazorComponentIds.Count > 0)
        {
            RoslynTypeGraphExtractor.CollectRoslynCallsToRazorComponents(
                type, callerTypeId, state.AllRazorComponentIds, getSemanticModel, state.RazorMethodCallersFromRoslyn);
        }
    }

    private static bool DetectUserDefinedConversions(List<CompiledProject> compiledProjects)
    {
        // Pre-check once whether any in-solution type declares a user-defined conversion operator so
        // ExtractTypeBodyDependencies / WalkMethodBodyDependencies can skip expensive SemanticModel.GetConversion calls otherwise.
        foreach (var (_, _, projTypes, _) in compiledProjects)
        {
            foreach (var t in projTypes)
            {
                foreach (var m in t.GetMembers())
                {
                    if (m is IMethodSymbol { MethodKind: MethodKind.Conversion })
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }
}

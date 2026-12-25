using ArchLens.Model;
using Microsoft.CodeAnalysis;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphProjectPhase
{
    internal static async Task RunAsync(RoslynGraphExtractionState state)
    {
        await ExtractProjectsAndTypesAsync(state);
    }

    private static async Task ExtractProjectsAndTypesAsync(RoslynGraphExtractionState state)
    {
        // Pass 2b: Extract project nodes, analyzer diagnostics, types, methods, and dependencies
        for (var idx = 0; idx < state.CompiledProjects.Count; idx++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            await ExtractProjectAsync(state.CompiledProjects[idx], idx, state);
        }
    }

    private static async Task ExtractProjectAsync(
        CompiledProject compiled,
        int idx,
        RoslynGraphExtractionState state)
    {
        var selected = compiled.Selected;
        var project = selected.Project;
        var projectName = selected.NormalizedName;
        var outputKind = compiled.Compilation.Options.OutputKind.ToString();
        var isTestProject = state.DirectTestProjects.Contains(projectName);
        var isTestSupportProject = state.TestSupportProjects.Contains(projectName);
        var meta = ResolveProjectMetadata(project, selected.TargetFramework, state);
        var projectRefNames = ResolveProjectReferenceNames(compiled, meta, projectName, state);
        var extraRazorTypes = state.RazorAddedCountByProject.GetValueOrDefault(projectName);
        var relProjectPath = SymbolDependencyExtractor.MakeRelativePath(state.RootDir, project.FilePath ?? projectName);
        var isReusableLibrary = CsprojMetadataReader.IsReusableLibraryProject(projectName, relProjectPath, outputKind, meta);
        if (isReusableLibrary) state.ReusableLibraryProjects.Add(projectName);

        state.ProjectInfos.Add(new ModelProjectInfo(
            projectName,
            relProjectPath,
            selected.TargetFramework ?? meta.TargetFramework,
            projectRefNames,
            meta.PackageReferences,
            compiled.Types.Count + extraRazorTypes,
            project.Documents.Count()));

        var projMetadata = BuildProjectNodeMetadata(outputKind, isTestProject, isTestSupportProject, isReusableLibrary, meta, state);
        state.Nodes.Add(new CodeNode
        {
            Id = $"project:{projectName}",
            Name = projectName,
            FullName = projectName,
            Kind = NodeKind.Project,
            ProjectName = projectName,
            Location = new SourceLocation(relProjectPath, 1, 1),
            Metadata = projMetadata
        });

        AddProjectReferenceEdges(projectName, projectRefNames, state);
        AddAssemblyAttributeEdges(projectName, state);
        await ExtractAnalyzerDiagnosticsAsync(project, compiled.Compilation, projectName, state);
        ExtractProjectTypes(compiled, idx, projectName, outputKind, isTestProject, isTestSupportProject, isReusableLibrary, state);
    }

    private static CsprojMetadata ResolveProjectMetadata(
        Project project,
        string? targetFramework,
        RoslynGraphExtractionState state)
    {
        var baseMeta = project.FilePath is not null && state.ProjectMetaByPath.TryGetValue(project.FilePath, out var m)
            ? m
            : new CsprojMetadata(null, [], [], []);
        return project.FilePath is not null && !string.IsNullOrWhiteSpace(targetFramework)
            ? CsprojMetadataReader.Read(project.FilePath, targetFramework)
            : baseMeta;
    }

    private static List<string> ResolveProjectReferenceNames(
        CompiledProject compiled,
        CsprojMetadata meta,
        string projectName,
        RoslynGraphExtractionState state)
    {
        var project = compiled.Selected.Project;
        // Collect direct <ProjectReference> declarations from the .csproj XML first so we can keep
        // circular references dropped by MSBuild AND exclude transitive references injected by MSBuild restore.
        var directXmlRefNames = CollectDirectXmlProjectReferences(project, projectName, meta, state);
        var msbuildReferencedProjects = CollectMsBuildReferencedProjects(project);
        var transitiveByPeers = CollectTransitivePeerReferences(project, msbuildReferencedProjects, state);
        var projectRefNames = msbuildReferencedProjects
            .Select(p => ResolveProjectReferenceName(p!, state))
            .Where(refName => directXmlRefNames.Contains(refName) || !transitiveByPeers.Contains(refName))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var xmlRef in directXmlRefNames)
        {
            if (!projectRefNames.Contains(xmlRef, StringComparer.OrdinalIgnoreCase))
            {
                projectRefNames.Add(xmlRef);
            }
        }
        return projectRefNames;
    }

    private static HashSet<string> CollectDirectXmlProjectReferences(
        Project project,
        string projectName,
        CsprojMetadata meta,
        RoslynGraphExtractionState state)
    {
        var directXmlRefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projDirForRefs = project.FilePath is not null ? Path.GetDirectoryName(project.FilePath) : null;
        foreach (var relRef in meta.ProjectReferences)
        {
            var canonicalRef = ResolveXmlReferencePath(projDirForRefs, relRef, state.CompiledNameByFullPath)
                ?? ResolveXmlReferenceByName(relRef, state.LoadedProjectNameMap);
            if (!string.IsNullOrWhiteSpace(canonicalRef) &&
                !string.Equals(canonicalRef, projectName, StringComparison.OrdinalIgnoreCase))
            {
                directXmlRefNames.Add(canonicalRef);
            }
        }
        return directXmlRefNames;
    }

    private static string? ResolveXmlReferencePath(
        string? projectDir,
        string relativeReference,
        Dictionary<string, string> compiledNameByFullPath)
    {
        if (string.IsNullOrWhiteSpace(projectDir))
        {
            return null;
        }
        try
        {
            var fullRefPath = Path.GetFullPath(Path.Combine(projectDir, relativeReference.Replace('\\', Path.DirectorySeparatorChar)));
            compiledNameByFullPath.TryGetValue(fullRefPath, out var canonicalRef);
            return canonicalRef;
        }
        catch (Exception ex)
        {
            // Ignore malformed relative path
            ArchLensDiagnostics.Report("roslyn-project", $"Failed to resolve relative project reference '{relativeReference}' from '{projectDir}'.", ex);
            return null;
        }
    }

    private static string? ResolveXmlReferenceByName(
        string relativeReference,
        Dictionary<string, string> loadedProjectNameMap)
    {
        var rawRefName = Path.GetFileNameWithoutExtension(relativeReference.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(rawRefName))
        {
            return null;
        }
        loadedProjectNameMap.TryGetValue(rawRefName, out var canonicalRef);
        return canonicalRef;
    }

    private static string ResolveProjectReferenceName(Project project, RoslynGraphExtractionState state)
    {
        if (state.CompiledNameByProjectId.TryGetValue(project.Id, out var mappedById))
        {
            return mappedById;
        }
        if (!string.IsNullOrWhiteSpace(project.FilePath) &&
            state.CompiledNameByFullPath.TryGetValue(Path.GetFullPath(project.FilePath), out var mappedByPath))
        {
            return mappedByPath;
        }
        var refMeta = project.FilePath is not null && state.ProjectMetaByPath.TryGetValue(project.FilePath, out var rm) ? rm : null;
        var refTfm = CsprojMetadataReader.DetectProjectTargetFramework(project, refMeta);
        return CsprojMetadataReader.NormalizeProjectName(project.Name, refTfm);
    }

    private static List<Project?> CollectMsBuildReferencedProjects(Project project)
    {
        return project.ProjectReferences
            .Select(r => project.Solution.GetProject(r.ProjectId))
            .Where(p => p is not null)
            .ToList();
    }

    private static HashSet<string> CollectTransitivePeerReferences(
        Project project,
        List<Project?> msbuildReferencedProjects,
        RoslynGraphExtractionState state)
    {
        var transitiveByPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (project.FilePath is null || !state.ProjectMetaByPath.ContainsKey(project.FilePath))
        {
            return transitiveByPeers;
        }
        foreach (var peer in msbuildReferencedProjects)
        {
            foreach (var peerRef in peer!.ProjectReferences)
            {
                var peerTarget = peer.Solution.GetProject(peerRef.ProjectId);
                if (peerTarget is not null)
                {
                    transitiveByPeers.Add(ResolveProjectReferenceName(peerTarget, state));
                }
            }
        }
        return transitiveByPeers;
    }

    private static Dictionary<string, string> BuildProjectNodeMetadata(
        string outputKind,
        bool isTestProject,
        bool isTestSupportProject,
        bool isReusableLibrary,
        CsprojMetadata meta,
        RoslynGraphExtractionState state)
    {
        var projMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.OutputKind] = outputKind
        };
        if (isTestProject) projMetadata[MetadataKeys.IsTestProject] = "true";
        if (isTestSupportProject) projMetadata[MetadataKeys.IsTestSupportProject] = "true";
        if (isReusableLibrary) projMetadata[MetadataKeys.IsReusableLibrary] = "true";
        if (meta.PackAsTool) projMetadata[MetadataKeys.IsPackAsTool] = "true";
        if (state.Options.ScanTestReferences && !state.Options.IncludeTestProjects) projMetadata[MetadataKeys.TestReferencesScanned] = "true";
        return projMetadata;
    }

    private static void AddProjectReferenceEdges(
        string projectName,
        List<string> projectRefNames,
        RoslynGraphExtractionState state)
    {
        foreach (var refName in projectRefNames)
        {
            SymbolDependencyExtractor.AddEdge(
                state.EdgeAggregator, $"project:{projectName}", $"project:{refName}", DependencyKind.ProjectReference, null);
        }
    }

    private static void AddAssemblyAttributeEdges(string projectName, RoslynGraphExtractionState state)
    {
        if (!state.AssemblyAttrReferencedTypesByProject.TryGetValue(projectName, out var projAsmAttrTargets))
        {
            return;
        }
        foreach (var targetTypeId in projAsmAttrTargets)
        {
            var resolvedTarget = ResolveKnownScopedTypeId(state.KnownTypeIds, projectName, targetTypeId);
            if (resolvedTarget is not null)
            {
                SymbolDependencyExtractor.AddEdge(
                    state.EdgeAggregator, $"project:{projectName}", resolvedTarget, DependencyKind.Attribute, null);
            }
        }
    }

    private static string? ResolveKnownScopedTypeId(
        HashSet<string> knownTypeIds,
        string projectName,
        string targetTypeId)
    {
        if (knownTypeIds.Contains(targetTypeId))
        {
            return targetTypeId;
        }
        var scoped = $"{projectName}::{targetTypeId}";
        return knownTypeIds.Contains(scoped) ? scoped : null;
    }

    private static async Task ExtractAnalyzerDiagnosticsAsync(
        Project project,
        Compilation compilation,
        string projectName,
        RoslynGraphExtractionState state)
    {
        if (!state.Options.IncludeAnalyzerDiagnostics)
        {
            return;
        }
        var (rawDiags, loadedTypes, availableCats) = await RoslynAnalyzerRunner.RunRawAsync(
            project, compilation, projectName, state.RootDir, state.Diagnostics, state.CancellationToken,
            includeGenerated: state.Options.IncludeGeneratedCode);
        state.DistinctAnalyzerTypes.UnionWith(loadedTypes);
        state.DistinctAnalyzerCategories.UnionWith(availableCats);
        state.RawAnalyzerDiagnostics?.AddRange(rawDiags);
        state.AnalyzerDiagnostics.AddRange(RoslynAnalyzerRunner.FilterDiagnostics(
            rawDiags, state.Options.AnalyzerCategories, state.Options.ElevateAnalyzerSeverity, state.Options.AnalyzerProfile, availableCats));
    }

    private static void ExtractProjectTypes(
        CompiledProject compiled,
        int idx,
        string projectName,
        string outputKind,
        bool isTestProject,
        bool isTestSupportProject,
        bool isReusableLibrary,
        RoslynGraphExtractionState state)
    {
        var getSemanticModel = state.SemanticModelsByProject[idx];
        foreach (var type in compiled.Types)
        {
            var canonicalId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, projectName);
            state.EmittedRoslynTypeIds.Add(canonicalId);
            if (state.AllRazorComponentIds.Contains(canonicalId))
            {
                state.RazorHybridTypeSymbols[canonicalId] = (type, getSemanticModel);
            }
            RoslynTypeGraphExtractor.ExtractSingleType(
                type, projectName, outputKind, isTestProject, isTestSupportProject, isReusableLibrary,
                compiled.EntryPointMethod, state.AllMinimalApiHandlers, state.AllUiEntryPoints, state.AllXamlClasses,
                state.AllXamlEventHandlers, state.AllRazorComponentIds,
                state.CalledFromMemberBodyByTarget, state.AllDiWiringServicesByRegistrar,
                state.Options, state.RootDir, state.KnownTypeIds, state.KnownMethodIds,
                getSemanticModel, state.Nodes, state.EdgeAggregator, state.NamespacesSeen,
                state.CollidingTypeIds, state.ProjectNameByAssemblyName, state.HasUserDefinedConversions);
        }
    }
}

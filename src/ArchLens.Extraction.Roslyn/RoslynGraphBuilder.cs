using ArchLens.Model;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphBuilder
{
    internal static Task<List<CompiledProject>> CompileAndCollectSymbolsAsync(
        List<SelectedProject> selectedProjects,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        CancellationToken cancellationToken) =>
        RoslynCompilationCollector.CompileAndCollectSymbolsAsync(
            selectedProjects, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);

    internal static Task<(int RazorComponentCount, int? AnalyzersLoadedCount, IReadOnlyList<string>? AvailableAnalyzerCategories)> ExtractGraphElementsAsync(
        List<CompiledProject> compiledProjects,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        HashSet<string> directTestProjects,
        HashSet<string> testSupportProjects,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        List<ModelProjectInfo> projectInfos,
        HashSet<string> namespacesSeen,
        List<DiRegistration> diRegistrations,
        List<AnalyzerDiagnostic> analyzerDiagnostics,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? extraAssemblyNameMap = null,
        List<SelectedProject>? excludedTestProjects = null,
        List<RawAnalyzerDiagnostic>? rawAnalyzerDiagnostics = null)
    {
        var state = new RoslynGraphExtractionState(
            compiledProjects, projectMetaByPath, directTestProjects, testSupportProjects, options, rootDir,
            knownTypeIds, knownMethodIds, nodes, edgeAggregator, projectInfos, namespacesSeen, diRegistrations,
            analyzerDiagnostics, diagnostics, cancellationToken, extraAssemblyNameMap, excludedTestProjects,
            rawAnalyzerDiagnostics);
        return RoslynGraphExtractionPipeline.RunAsync(state);
    }
}

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphExtractionPipeline
{
    internal static async Task<(int RazorComponentCount, int? AnalyzersLoadedCount, IReadOnlyList<string>? AvailableAnalyzerCategories)> RunAsync(
        RoslynGraphExtractionState state)
    {
        RoslynGraphScanPhase.Run(state);
        RoslynGraphIndexPhase.Run(state);
        await RoslynGraphProjectPhase.RunAsync(state);
        RoslynGraphGeneratedCallPhase.Run(state);
        RoslynGraphProvenancePhase.Run(state);
        RoslynGraphRazorEmitPhase.Run(state);
        await RoslynGraphRazorReferencePhase.RunAsync(state);

        return (
            state.AllRazorComponents.Count,
            state.Options.IncludeAnalyzerDiagnostics ? state.DistinctAnalyzerTypes.Count : null,
            state.Options.IncludeAnalyzerDiagnostics
                ? state.DistinctAnalyzerCategories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList()
                : null);
    }
}

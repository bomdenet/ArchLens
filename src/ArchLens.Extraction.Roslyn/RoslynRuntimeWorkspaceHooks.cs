using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Acyclic IRuntimeWorkspaceHooks implementation backed by Roslyn/MSBuild metadata helpers
/// and a caller-supplied factory for isolated Roslyn extractors.
/// </summary>
internal sealed class RoslynExtractorWorkspaceHooks(Func<ICodeGraphExtractor> isolatedExtractorFactory)
    : IRuntimeWorkspaceHooks
{
    public string ResolveTargetFile(string targetPath) =>
        RoslynTargetResolver.ResolveTargetFile(targetPath);

    public IReadOnlyList<string> FindAncestorMsBuildFiles(string root) =>
        CsprojMetadataReader.FindAncestorMsBuildFiles(root);

    public IReadOnlyList<string> FindAncestorEditorConfigs(string root) =>
        CsprojMetadataReader.FindAncestorEditorConfigs(root);

    public IReadOnlyList<string> ReadImportedProjectFiles(string csprojPath) =>
        CsprojMetadataReader.ReadImportedProjectFiles(csprojPath);

    public (IReadOnlyList<string> LinkedFiles, IReadOnlyList<string> LinkedDirs) ReadLinkedCompilePaths(string csprojPath)
    {
        var (files, dirs) = CsprojMetadataReader.ReadLinkedCompilePaths(csprojPath);
        return (files, dirs);
    }

    public IReadOnlyList<string> ReadProjectReferencePaths(string csprojPath) =>
        CsprojMetadataReader.Read(csprojPath).ProjectReferences;

    public bool TryReprojectAnalyzerDiagnostics(
        ArchitectureSnapshot baseSnapshot,
        ExtractionOptions options,
        out ArchitectureSnapshot projected) =>
        RoslynAnalyzerRunner.TryReprojectFromCachedBundle(baseSnapshot, options, out projected);

    public ICodeGraphExtractor CreateIsolatedRoslynExtractor() =>
        isolatedExtractorFactory();
}

/// <summary>
/// Connects runtime session management and git worktree baselines to Roslyn/MSBuild project metadata.
/// </summary>
public sealed class RoslynRuntimeWorkspaceHooks : IRuntimeWorkspaceHooks
{
    public static readonly RoslynRuntimeWorkspaceHooks Instance = new();

    private readonly IRuntimeWorkspaceHooks _inner = RoslynCodeGraphExtractor.DefaultWorkspaceHooks;

    private RoslynRuntimeWorkspaceHooks() { }

    public string ResolveTargetFile(string targetPath) => _inner.ResolveTargetFile(targetPath);
    public IReadOnlyList<string> FindAncestorMsBuildFiles(string root) => _inner.FindAncestorMsBuildFiles(root);
    public IReadOnlyList<string> FindAncestorEditorConfigs(string root) => _inner.FindAncestorEditorConfigs(root);
    public IReadOnlyList<string> ReadImportedProjectFiles(string csprojPath) => _inner.ReadImportedProjectFiles(csprojPath);
    public (IReadOnlyList<string> LinkedFiles, IReadOnlyList<string> LinkedDirs) ReadLinkedCompilePaths(string csprojPath) =>
        _inner.ReadLinkedCompilePaths(csprojPath);
    public IReadOnlyList<string> ReadProjectReferencePaths(string csprojPath) => _inner.ReadProjectReferencePaths(csprojPath);
    public bool TryReprojectAnalyzerDiagnostics(
        ArchitectureSnapshot baseSnapshot,
        ExtractionOptions options,
        out ArchitectureSnapshot projected) =>
        _inner.TryReprojectAnalyzerDiagnostics(baseSnapshot, options, out projected);
    public ICodeGraphExtractor CreateIsolatedRoslynExtractor() => _inner.CreateIsolatedRoslynExtractor();
}

using System.Runtime.CompilerServices;

namespace ArchLens.Model;

public sealed record RawAnalyzerDiagnostic(
    string Id,
    string Title,
    string Category,
    RuleSeverity? NaturalSeverity,
    RuleSeverity? ElevatedSeverity,
    RuleSeverity? ArchitecturalSeverity,
    string Message,
    SourceLocation? Location,
    string? ProjectName);

public sealed record CachedRawAnalyzerBundle(
    IReadOnlyList<RawAnalyzerDiagnostic> RawDiagnostics,
    int LoadedAnalyzerCount,
    IReadOnlyList<string> AvailableCategories);

/// <summary>
/// Process-wide ConditionalWeakTable backing store linking a CodeGraph to its cached raw
/// analyzer diagnostic bundle without coupling persistence or session management to Roslyn.
/// </summary>
public static class RawAnalyzerBundleStore
{
    private static readonly ConditionalWeakTable<CodeGraph, CachedRawAnalyzerBundle> Bundles = new();

    public static void Attach(CodeGraph graph, CachedRawAnalyzerBundle bundle) =>
        Bundles.AddOrUpdate(graph, bundle);

    public static bool TryGet(CodeGraph graph, out CachedRawAnalyzerBundle? bundle) =>
        Bundles.TryGetValue(graph, out bundle);
}

/// <summary>
/// Shared JSON serialization shape used by both persistent snapshot caches and baseline files.
/// Optional fields default cleanly so older baseline JSON documents remain readable.
/// </summary>
public sealed record SnapshotSerializationDocument(
    string SnapshotId,
    string TargetPath,
    DateTimeOffset CapturedAt,
    string? RootPath,
    List<CodeNode>? Nodes,
    List<DependencyEdge>? Edges,
    List<ProjectInfo>? Projects,
    List<DiRegistration>? DiRegistrations,
    List<AnalyzerDiagnostic>? AnalyzerDiagnostics,
    int Version = 1,
    List<ExtractionDiagnostic>? Diagnostics = null,
    GraphLoadStatus? LoadStatus = null,
    int ExcludedTestProjectCount = 0,
    bool MethodsIncluded = false,
    int? AnalyzersLoadedCount = null,
    List<string>? AvailableAnalyzerCategories = null,
    string? RuleConfigurationFingerprint = null,
    List<RawAnalyzerDiagnostic>? RawAnalyzerDiagnostics = null,
    List<ExternalDependency>? ExternalDependencies = null);

public interface IWarmSessionExtractor
{
    void TouchWarmSession(string targetPath, ExtractionOptions? options = null);
}

public interface IRuntimeWorkspaceHooks
{
    string ResolveTargetFile(string targetPath);
    IReadOnlyList<string> FindAncestorMsBuildFiles(string root);
    IReadOnlyList<string> FindAncestorEditorConfigs(string root);
    IReadOnlyList<string> ReadImportedProjectFiles(string csprojPath);
    (IReadOnlyList<string> LinkedFiles, IReadOnlyList<string> LinkedDirs) ReadLinkedCompilePaths(string csprojPath);
    IReadOnlyList<string> ReadProjectReferencePaths(string csprojPath);
    bool TryReprojectAnalyzerDiagnostics(ArchitectureSnapshot baseSnapshot, ExtractionOptions options, out ArchitectureSnapshot projected);
    ICodeGraphExtractor CreateIsolatedRoslynExtractor();
}

public interface IRuntimeWorkspaceHooksProvider
{
    IRuntimeWorkspaceHooks WorkspaceHooks { get; }
}

/// <summary>
/// Default BCL-only hooks used when no Roslyn extractor hook implementation is attached.
/// </summary>
public sealed class NullRuntimeWorkspaceHooks : IRuntimeWorkspaceHooks
{
    public static readonly NullRuntimeWorkspaceHooks Instance = new();

    private NullRuntimeWorkspaceHooks() { }

    public string ResolveTargetFile(string targetPath) => Path.GetFullPath(targetPath);
    public IReadOnlyList<string> FindAncestorMsBuildFiles(string root) => [];
    public IReadOnlyList<string> FindAncestorEditorConfigs(string root) => [];
    public IReadOnlyList<string> ReadImportedProjectFiles(string csprojPath) => [];
    public (IReadOnlyList<string> LinkedFiles, IReadOnlyList<string> LinkedDirs) ReadLinkedCompilePaths(string csprojPath) => ([], []);
    public IReadOnlyList<string> ReadProjectReferencePaths(string csprojPath) => [];

    public bool TryReprojectAnalyzerDiagnostics(ArchitectureSnapshot baseSnapshot, ExtractionOptions options, out ArchitectureSnapshot projected)
    {
        projected = baseSnapshot;
        return false;
    }

    public ICodeGraphExtractor CreateIsolatedRoslynExtractor() =>
        throw new InvalidOperationException("No Roslyn workspace hooks were provided to create an isolated Roslyn extractor.");
}

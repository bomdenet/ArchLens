using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Extracts a canonical CodeGraph from a C# .slnx, .sln, .csproj, or directory using Roslyn semantic analysis.
/// Supports multi-targeted TFM selection, optional method-level call graphs, cognitive complexity, LCOM4,
/// and warm in-place Roslyn Document incremental recompilation (updating only changed Documents in MSBuildWorkspace).
/// </summary>
public sealed class RoslynCodeGraphExtractor : IIncrementalCodeGraphExtractor, IWarmSessionExtractor, IRuntimeWorkspaceHooksProvider, IDisposable
{
    public const int DefaultMaxWarmSessions = 4;
    public static readonly TimeSpan DefaultWarmSessionIdleTimeout = TimeSpan.FromMinutes(30);

    private readonly RoslynWarmSessionCache _warmCache;

    public RoslynCodeGraphExtractor(
        bool keepWorkspacesWarm = true,
        int maxWarmSessions = DefaultMaxWarmSessions,
        TimeSpan? warmSessionIdleTimeout = null,
        TimeProvider? timeProvider = null)
    {
        if (maxWarmSessions < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxWarmSessions), "At least one warm session must be allowed.");
        }

        _warmCache = new RoslynWarmSessionCache(
            keepWorkspacesWarm,
            maxWarmSessions,
            warmSessionIdleTimeout ?? DefaultWarmSessionIdleTimeout,
            timeProvider ?? TimeProvider.System);
    }

    /// <summary>Number of warm MSBuild workspace sessions currently retained.</summary>
    public int WarmSessionCount => _warmCache.Count;

    public void TouchWarmSession(string targetPath, ExtractionOptions? options = null) =>
        _warmCache.Touch(targetPath, options);

    internal static readonly IRuntimeWorkspaceHooks DefaultWorkspaceHooks =
        new RoslynExtractorWorkspaceHooks(() => new RoslynCodeGraphExtractor(keepWorkspacesWarm: false));

    public IRuntimeWorkspaceHooks WorkspaceHooks => DefaultWorkspaceHooks;

    public string Name => "Roslyn";

    public bool CanHandle(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        if (Directory.Exists(targetPath))
        {
            // Handle directories containing source solution/project files (top-level or recursively under e.g. src/)
            return RoslynTargetResolver.HasSourceTargetInDirectory(targetPath);
        }

        if (!File.Exists(targetPath))
        {
            return false;
        }

        var ext = Path.GetExtension(targetPath);
        return ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<ArchitectureSnapshot> ExtractAsync(
        string targetPath,
        ExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ExtractionOptions();
        return await RoslynFullExtractionPipeline.ExtractAsync(targetPath, options, _warmCache, cancellationToken);
    }

    public async Task<ArchitectureSnapshot> ExtractIncrementalAsync(
        string targetPath,
        ArchitectureSnapshot previousSnapshot,
        IReadOnlySet<string> changedFilePaths,
        ExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ExtractionOptions();
        if (changedFilePaths.Count == 0)
        {
            return previousSnapshot;
        }

        return await RoslynIncrementalExtractionPipeline.ExtractAsync(
            targetPath, previousSnapshot, changedFilePaths, options, _warmCache, cancellationToken);
    }

    public void Dispose() => _warmCache.Dispose();

    public static string ResolveTargetFile(string targetPath, List<ExtractionDiagnostic>? diagnostics = null) =>
        RoslynTargetResolver.ResolveTargetFile(targetPath, diagnostics);

    internal static void SanitizeWorkspaceDiagnosticList(
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> selectedCsprojFileNames,
        HashSet<string> excludedProjectMarkers) =>
        RoslynProjectDiagnostics.SanitizeWorkspaceDiagnosticList(
            diagnostics, selectedCsprojFileNames, excludedProjectMarkers);

    internal static string TruncateWorkspaceDiagnosticMessage(string message) =>
        RoslynProjectDiagnostics.TruncateWorkspaceDiagnosticMessage(message);
}

internal sealed class RoslynWarmSessionCache
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private readonly bool _keepWorkspacesWarm;
    private readonly int _maxWarmSessions;
    private readonly TimeSpan _warmSessionIdleTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, WarmWorkspaceSession> _warmSessions = new(PathKeyComparer);
    private long _warmSessionAccessSequence;
    private int _disposed;

    internal RoslynWarmSessionCache(
        bool keepWorkspacesWarm,
        int maxWarmSessions,
        TimeSpan warmSessionIdleTimeout,
        TimeProvider timeProvider)
    {
        _keepWorkspacesWarm = keepWorkspacesWarm;
        _maxWarmSessions = maxWarmSessions;
        _warmSessionIdleTimeout = warmSessionIdleTimeout;
        _timeProvider = timeProvider;
    }

    internal int Count => _warmSessions.Count;

    internal bool CanKeepWarm => _keepWorkspacesWarm && Volatile.Read(ref _disposed) == 0;

    internal static string NormalizeWarmKey(string resolvedTarget, ExtractionOptions options) =>
        $"{resolvedTarget}|tests={options.IncludeTestProjects}|gen={options.IncludeGeneratedCode}|methods={options.IncludeMethods}|tfm={options.TargetFramework ?? string.Empty}|scanTests={options.ScanTestReferences}|analyzers={options.IncludeAnalyzerDiagnostics}";

    internal void Touch(string targetPath, ExtractionOptions? options = null)
    {
        try
        {
            var resolvedTarget = RoslynTargetResolver.ResolveTargetFile(targetPath);
            var warmKey = NormalizeWarmKey(resolvedTarget, options ?? new ExtractionOptions());
            if (_warmSessions.TryGetValue(warmKey, out var session))
            {
                session.LastAccessSequence = Interlocked.Increment(ref _warmSessionAccessSequence);
                session.LastAccessUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
            }
        }
        catch (Exception ex)
        {
            // Warm-session access refresh is best-effort.
            ArchLensDiagnostics.Report("roslyn", $"Failed to refresh warm-session access timestamp for '{targetPath}'.", ex);
        }
    }

    internal bool TryAcquireSession(
        string resolvedTarget,
        ExtractionOptions options,
        out WarmWorkspaceSession? session)
    {
        var warmKey = NormalizeWarmKey(resolvedTarget, options);
        if (_warmSessions.TryGetValue(warmKey, out var found) && found.TryAcquire())
        {
            found.LastAccessSequence = Interlocked.Increment(ref _warmSessionAccessSequence);
            found.LastAccessUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
            session = found;
            return true;
        }
        session = null;
        return false;
    }

    internal bool RegisterSession(string warmKey, WarmWorkspaceSession session)
    {
        session.LastAccessSequence = Interlocked.Increment(ref _warmSessionAccessSequence);
        session.LastAccessUtcTicks = _timeProvider.GetUtcNow().UtcTicks;

        WarmWorkspaceSession? oldSession = null;
        _warmSessions.AddOrUpdate(
            warmKey,
            _ =>
            {
                oldSession = null;
                return session;
            },
            (_, existing) =>
            {
                oldSession = existing;
                return session;
            });
        oldSession?.Release();

        if (Volatile.Read(ref _disposed) != 0 && _warmSessions.TryRemove(warmKey, out var removed))
        {
            removed.Release();
            return false;
        }

        Trim(excludeKey: warmKey);
        return true;
    }

    internal void Evict(string warmKey)
    {
        if (_warmSessions.TryRemove(warmKey, out var old))
        {
            old.Release();
        }
    }

    internal void Trim(string? excludeKey = null)
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var idleTicks = _warmSessionIdleTimeout.Ticks;

        foreach (var kvp in _warmSessions.ToArray())
        {
            if (excludeKey is not null && PathKeyComparer.Equals(kvp.Key, excludeKey))
            {
                continue;
            }

            if (idleTicks > 0 && nowTicks - kvp.Value.LastAccessUtcTicks >= idleTicks)
            {
                Evict(kvp.Key);
            }
        }

        var count = _warmSessions.Count;
        if (count <= _maxWarmSessions)
        {
            return;
        }

        foreach (var kvp in _warmSessions.ToArray().OrderBy(k => k.Value.LastAccessSequence))
        {
            if (count <= _maxWarmSessions)
            {
                break;
            }

            if (excludeKey is not null && PathKeyComparer.Equals(kvp.Key, excludeKey))
            {
                continue;
            }

            if (_warmSessions.TryRemove(kvp.Key, out var removed))
            {
                removed.Release();
                count--;
            }
        }
    }

    internal void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var kvp in _warmSessions.ToArray())
        {
            if (_warmSessions.TryRemove(kvp.Key, out var session))
            {
                session.Release();
            }
        }
    }
}

internal sealed class RoslynGraphAccumulation
{
    public List<CodeNode> Nodes { get; init; } = [];
    public List<DependencyEdge> Edges { get; set; } = [];
    public List<ModelProjectInfo> Projects { get; init; } = [];
    public HashSet<string> NamespacesSeen { get; } = new(StringComparer.Ordinal);
    public List<DiRegistration> DiRegistrations { get; init; } = [];
    public List<AnalyzerDiagnostic> AnalyzerDiagnostics { get; init; } = [];
    public List<RawAnalyzerDiagnostic>? RawAnalyzerDiagnostics { get; init; } = [];
    public IReadOnlyList<ExternalDependency> ExternalDependencies { get; set; } = [];
    public int RazorComponentCount { get; set; }
    public int? AnalyzersLoadedCount { get; set; }
    public IReadOnlyList<string>? AvailableAnalyzerCategories { get; set; }
    public int UnaffectedProjectCount { get; set; }
}

internal sealed class RoslynPreservedGraphState(
    List<CodeNode> nodes,
    HashSet<string> nodeIds,
    List<DependencyEdge> edges,
    List<ModelProjectInfo> unaffectedProjects,
    HashSet<string> unaffectedProjectSet,
    List<DiRegistration> diRegistrations,
    List<AnalyzerDiagnostic> analyzerDiagnostics)
{
    public List<CodeNode> Nodes { get; } = nodes;
    public HashSet<string> NodeIds { get; } = nodeIds;
    public List<DependencyEdge> Edges { get; } = edges;
    public List<ModelProjectInfo> UnaffectedProjects { get; } = unaffectedProjects;
    public HashSet<string> UnaffectedProjectSet { get; } = unaffectedProjectSet;
    public List<DiRegistration> DiRegistrations { get; } = diRegistrations;
    public List<AnalyzerDiagnostic> AnalyzerDiagnostics { get; } = analyzerDiagnostics;
}

internal static class RoslynGraphMergeHelper
{
    internal static Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> CreateEdgeAggregator() => new();

    internal static List<DependencyEdge> ToEdges(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator) =>
        edgeAggregator
            .Select(kvp => new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight))
            .ToList();

    internal static List<DependencyEdge> MergeEdges(
        List<DependencyEdge> preservedEdges,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        var merged = new List<DependencyEdge>(preservedEdges.Count + edgeAggregator.Count);
        merged.AddRange(preservedEdges);
        foreach (var kvp in edgeAggregator)
        {
            merged.Add(new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight));
        }
        return merged;
    }

    internal static List<ExternalDependency> MergeExternalDependencies(
        IReadOnlyList<ExternalDependency> preservedDependencies,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator)
    {
        var merged = new List<ExternalDependency>(preservedDependencies);
        merged.AddRange(SymbolDependencyExtractor.DrainExternalDependencies(edgeAggregator));
        return merged;
    }
}

internal static class RoslynIncrementalGraphHelper
{
    internal static RoslynPreservedGraphState CreatePreservedState(
        ArchitectureSnapshot previousSnapshot,
        HashSet<string> dirtyProjectNames)
    {
        var unaffectedProjects = previousSnapshot.Graph.Projects
            .Where(p => !dirtyProjectNames.Contains(p.Name))
            .ToList();
        var unaffectedProjectSet = unaffectedProjects.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var preservedNodes = previousSnapshot.Graph.Nodes
            .Where(n => n.Kind != NodeKind.Namespace && unaffectedProjectSet.Contains(n.ProjectName))
            .ToList();
        var preservedNodeIds = preservedNodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);

        var preservedEdges = previousSnapshot.Graph.Edges
            .Where(e => preservedNodeIds.Contains(e.FromId) && preservedNodeIds.Contains(e.ToId))
            .ToList();

        var preservedDi = previousSnapshot.Graph.DiRegistrations
            .Where(r => r.ProjectName is not null
                ? unaffectedProjectSet.Contains(r.ProjectName)
                : r.RegisteredByTypeId is not null && preservedNodeIds.Contains(r.RegisteredByTypeId))
            .ToList();
        var preservedAnalyzerDiags = previousSnapshot.Graph.AnalyzerDiagnostics
            .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
            .ToList();

        return new RoslynPreservedGraphState(
            preservedNodes,
            preservedNodeIds,
            preservedEdges,
            unaffectedProjects,
            unaffectedProjectSet,
            preservedDi,
            preservedAnalyzerDiags);
    }

    internal static List<string> GetDirtyCsprojPaths(
        ArchitectureSnapshot previousSnapshot,
        HashSet<string> dirtyProjectNames,
        string rootDir)
    {
        return previousSnapshot.Graph.Projects
            .Where(p => dirtyProjectNames.Contains(p.Name))
            .Select(p => Path.GetFullPath(Path.Combine(rootDir, p.FilePath)))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static (HashSet<string> TypeIds, HashSet<string> MethodIds) BuildKnownIds(RoslynPreservedGraphState state)
    {
        var knownTypeIds = state.Nodes
            .Where(n => n.Kind == NodeKind.Type)
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);
        var knownMethodIds = state.Nodes
            .Where(n => n.Kind == NodeKind.Method)
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);
        return (knownTypeIds, knownMethodIds);
    }

    internal static Dictionary<string, string> BuildAssemblyNameMap(IEnumerable<SelectedProject> selectedProjects)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var warmSel in selectedProjects)
        {
            if (!string.IsNullOrWhiteSpace(warmSel.Project.AssemblyName))
            {
                map.TryAdd(warmSel.Project.AssemblyName, warmSel.NormalizedName);
            }
        }
        return map;
    }

    internal static bool HasCollisionSetChanged(
        List<CodeNode> preservedNodes,
        List<CompiledProject> compiledDirty)
    {
        var projectsByRawType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var preserved in preservedNodes)
        {
            if (preserved.Kind != NodeKind.Type || string.IsNullOrWhiteSpace(preserved.ProjectName)) continue;
            var rawId = GetRawTypeId(preserved.Id, out _);
            AddProjectForRawType(projectsByRawType, rawId, preserved.ProjectName);
        }

        foreach (var cp in compiledDirty)
        {
            foreach (var t in cp.Types)
            {
                var rawId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(t, cp.Selected.NormalizedName);
                AddProjectForRawType(projectsByRawType, rawId, cp.Selected.NormalizedName);
            }
        }

        foreach (var preserved in preservedNodes)
        {
            if (preserved.Kind != NodeKind.Type) continue;
            var rawId = GetRawTypeId(preserved.Id, out var isCurrentlyPrefixed);
            var shouldBePrefixed = projectsByRawType.TryGetValue(rawId, out var set) && set.Count > 1;
            if (isCurrentlyPrefixed != shouldBePrefixed)
            {
                return true;
            }
        }

        return false;
    }

    private static string GetRawTypeId(string id, out bool isCurrentlyPrefixed)
    {
        var sep = id.IndexOf("::", StringComparison.Ordinal);
        isCurrentlyPrefixed = sep >= 0;
        return isCurrentlyPrefixed ? id[(sep + 2)..] : id;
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

    internal static void StripDirtyCrossProjectMetadata(
        RoslynPreservedGraphState state,
        HashSet<string> dirtyProjectNames)
    {
        var preservedNodes = state.Nodes;
        var preservedNodeIds = state.NodeIds;
        for (var i = 0; i < preservedNodes.Count; i++)
        {
            var node = preservedNodes[i];
            if (node.Metadata is null) continue;

            var hasCrossProjectKeys =
                node.Metadata.ContainsKey(MetadataKeys.ReferencedByAssemblyAttribute) ||
                node.Metadata.ContainsKey(MetadataKeys.IsMinimalApiHandler) ||
                node.Metadata.ContainsKey(MetadataKeys.CalledByGeneratedCode) ||
                node.Metadata.ContainsKey(MetadataKeys.CalledFromMemberBodyBy);
            if (!hasCrossProjectKeys) continue;

            var updated = new Dictionary<string, string>(node.Metadata, StringComparer.Ordinal);
            StripProvenanceFlag(updated, MetadataKeys.ReferencedByAssemblyAttribute, "referencedByAssemblyAttributeBy", dirtyProjectNames);
            StripProvenanceFlag(updated, MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", dirtyProjectNames);
            StripProvenanceFlag(updated, MetadataKeys.CalledByGeneratedCode, "calledByGeneratedCodeBy", dirtyProjectNames);
            UpdateCallerProvenance(updated, node, preservedNodeIds);
            preservedNodes[i] = node with { Metadata = updated };
        }
    }

    private static void StripProvenanceFlag(
        Dictionary<string, string> meta,
        string flagKey,
        string byKey,
        HashSet<string> dirtyProjects)
    {
        if (!meta.ContainsKey(flagKey) && !meta.ContainsKey(byKey)) return;
        if (meta.TryGetValue(byKey, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            var remaining = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(p => !dirtyProjects.Contains(p))
                .ToList();
            if (remaining.Count > 0)
            {
                meta[byKey] = string.Join(";", remaining);
                meta[flagKey] = "true";
                return;
            }
        }
        meta.Remove(flagKey);
        meta.Remove(byKey);
    }

    private static void UpdateCallerProvenance(
        Dictionary<string, string> updated,
        CodeNode node,
        HashSet<string> preservedNodeIds)
    {
        if (!updated.TryGetValue(MetadataKeys.CalledFromMemberBodyBy, out var callersRaw) ||
            string.IsNullOrWhiteSpace(callersRaw))
        {
            return;
        }

        var remainingCallers = callersRaw
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(preservedNodeIds.Contains)
            .ToList();
        if (remainingCallers.Count > 0)
        {
            updated[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", remainingCallers);
            if (node.ContainingTypeId is null || !remainingCallers.Contains(node.ContainingTypeId))
            {
                updated.Remove(MetadataKeys.CalledFromMemberBody);
            }
        }
        else
        {
            updated.Remove(MetadataKeys.CalledFromMemberBodyBy);
            updated.Remove(MetadataKeys.CalledFromMemberBody);
        }
    }

    internal static RoslynGraphAccumulation PrepareAccumulation(
        ArchitectureSnapshot previousSnapshot,
        RoslynPreservedGraphState state,
        ExtractionOptions options)
    {
        var accumulation = new RoslynGraphAccumulation
        {
            Nodes = new List<CodeNode>(state.Nodes),
            Edges = state.Edges,
            Projects = new List<ModelProjectInfo>(state.UnaffectedProjects),
            DiRegistrations = new List<DiRegistration>(state.DiRegistrations),
            AnalyzerDiagnostics = new List<AnalyzerDiagnostic>(state.AnalyzerDiagnostics),
            RawAnalyzerDiagnostics = SelectPreservedRawAnalyzerDiagnostics(
                previousSnapshot, state.UnaffectedProjectSet, options),
            ExternalDependencies = previousSnapshot.Graph.ExternalDependencies
                .Where(d => state.NodeIds.Contains(d.FromNodeId))
                .ToList(),
            UnaffectedProjectCount = state.UnaffectedProjectSet.Count
        };
        AppendPreservedNamespaceNodes(state.Nodes, accumulation.Nodes, accumulation.NamespacesSeen);
        return accumulation;
    }

    private static List<RawAnalyzerDiagnostic>? SelectPreservedRawAnalyzerDiagnostics(
        ArchitectureSnapshot previousSnapshot,
        HashSet<string> unaffectedProjectSet,
        ExtractionOptions options)
    {
        if (!options.IncludeAnalyzerDiagnostics)
        {
            return null;
        }
        if (!RawAnalyzerBundleStore.TryGet(previousSnapshot.Graph, out var prevRawBundle) ||
            prevRawBundle is null)
        {
            return new List<RawAnalyzerDiagnostic>();
        }
        return prevRawBundle.RawDiagnostics
            .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
            .ToList();
    }

    private static void AppendPreservedNamespaceNodes(
        List<CodeNode> preservedNodes,
        List<CodeNode> targetNodes,
        HashSet<string> namespacesSeen)
    {
        foreach (var typeNode in preservedNodes.Where(n => n.Kind == NodeKind.Type))
        {
            var ns = typeNode.Namespace ?? "(global)";
            if (namespacesSeen.Add(ns))
            {
                targetNodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(ns, typeNode.ProjectName));
            }
        }
    }
}

internal static class RoslynGraphAccumulationHelper
{
    internal static async Task<RoslynGraphAccumulation> ExtractFullAsync(
        List<CompiledProject> compiled,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        HashSet<string> testProjectsSet,
        HashSet<string> testSupportProjectsSet,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken,
        List<SelectedProject>? excludedTestProjects = null)
    {
        var accumulation = new RoslynGraphAccumulation();
        var edgeAggregator = RoslynGraphMergeHelper.CreateEdgeAggregator();
        var (razorComponentCount, analyzersLoadedCount, availableAnalyzerCategories) =
            await RoslynGraphBuilder.ExtractGraphElementsAsync(
                compiled, projectMetaByPath, testProjectsSet, testSupportProjectsSet, options, rootDir,
                knownTypeIds, knownMethodIds, accumulation.Nodes, edgeAggregator, accumulation.Projects,
                accumulation.NamespacesSeen, accumulation.DiRegistrations, accumulation.AnalyzerDiagnostics,
                diagnostics, cancellationToken,
                excludedTestProjects: excludedTestProjects,
                rawAnalyzerDiagnostics: accumulation.RawAnalyzerDiagnostics);
        accumulation.RazorComponentCount = razorComponentCount;
        accumulation.AnalyzersLoadedCount = analyzersLoadedCount;
        accumulation.AvailableAnalyzerCategories = availableAnalyzerCategories;
        accumulation.Edges = RoslynGraphMergeHelper.ToEdges(edgeAggregator);
        accumulation.ExternalDependencies = SymbolDependencyExtractor.DrainExternalDependencies(edgeAggregator);
        return accumulation;
    }

    internal static async Task ExtractIncrementalAsync(
        RoslynGraphAccumulation accumulation,
        List<CompiledProject> compiledDirty,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        HashSet<string> dirtyTestProjects,
        HashSet<string> dirtyTestSupportProjects,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? extraAssemblyNameMap = null,
        List<SelectedProject>? excludedTestProjects = null)
    {
        var preservedEdges = accumulation.Edges;
        var preservedExternalDependencies = accumulation.ExternalDependencies;
        var edgeAggregator = RoslynGraphMergeHelper.CreateEdgeAggregator();
        var (_, analyzersLoadedCount, availableAnalyzerCategories) =
            await RoslynGraphBuilder.ExtractGraphElementsAsync(
                compiledDirty, projectMetaByPath, dirtyTestProjects, dirtyTestSupportProjects, options, rootDir,
                knownTypeIds, knownMethodIds, accumulation.Nodes, edgeAggregator, accumulation.Projects,
                accumulation.NamespacesSeen, accumulation.DiRegistrations, accumulation.AnalyzerDiagnostics,
                diagnostics, cancellationToken,
                extraAssemblyNameMap: extraAssemblyNameMap,
                excludedTestProjects: excludedTestProjects,
                rawAnalyzerDiagnostics: accumulation.RawAnalyzerDiagnostics);
        accumulation.AnalyzersLoadedCount = analyzersLoadedCount;
        accumulation.AvailableAnalyzerCategories = availableAnalyzerCategories;
        accumulation.Edges = RoslynGraphMergeHelper.MergeEdges(preservedEdges, edgeAggregator);
        accumulation.ExternalDependencies = RoslynGraphMergeHelper.MergeExternalDependencies(
            preservedExternalDependencies, edgeAggregator);
    }
}

internal static class RoslynGraphDiagnosticsHelper
{
    internal static GraphLoadStatus BuildFullLoadStatus(
        string resolvedTarget,
        ExtractionOptions options,
        List<SelectedProject> selectedProjects,
        List<CompiledProject> compiledProjects,
        List<ExtractionDiagnostic> diagnostics,
        int razorComponentCount,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        List<SelectedProject> excludedTestProjects,
        List<SelectedProject> excludedAuxiliaryProjects)
    {
        var missingDeclaredProjects = RoslynProjectDiagnostics.FindMissingDeclaredSolutionProjects(resolvedTarget, options);
        var loadStatus = RoslynProjectDiagnostics.BuildRoslynLoadStatus(
            selectedProjects, compiledProjects, diagnostics, razorComponentCount, missingDeclaredProjects, projectMetaByPath);
        RoslynProjectDiagnostics.SanitizeWorkspaceDiagnostics(
            diagnostics, selectedProjects, excludedTestProjects, excludedAuxiliaryProjects);
        return loadStatus;
    }
}

internal static class RoslynGraphFinalizer
{
    internal static ArchitectureSnapshot BuildFullSnapshot(
        string resolvedTarget,
        string rootDir,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        RoslynGraphAccumulation accumulation,
        GraphLoadStatus loadStatus,
        int excludedTestProjectCount)
    {
        var graph = CreateGraph(
            rootDir,
            accumulation,
            diagnostics,
            loadStatus,
            excludedTestProjectCount,
            options,
            accumulation.AnalyzersLoadedCount,
            accumulation.AvailableAnalyzerCategories);
        if (options.IncludeAnalyzerDiagnostics)
        {
            RawAnalyzerBundleStore.Attach(graph, new CachedRawAnalyzerBundle(
                accumulation.RawAnalyzerDiagnostics ?? [],
                accumulation.AnalyzersLoadedCount ?? 0,
                accumulation.AvailableAnalyzerCategories ?? []));
        }
        return RoslynTargetResolver.CreateSnapshot(resolvedTarget, graph);
    }

    internal static ArchitectureSnapshot BuildIncrementalSnapshot(
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        ExtractionOptions options,
        RoslynGraphAccumulation accumulation,
        GraphLoadStatus loadStatus,
        List<ExtractionDiagnostic> mergedDiagnostics)
    {
        var loadedCount = previousSnapshot.Graph.AnalyzersLoadedCount ?? accumulation.AnalyzersLoadedCount;
        var availableCategories = previousSnapshot.Graph.AvailableAnalyzerCategories ?? accumulation.AvailableAnalyzerCategories;
        var graph = CreateGraph(
            rootDir,
            accumulation,
            mergedDiagnostics,
            loadStatus,
            previousSnapshot.Graph.ExcludedTestProjectCount,
            options,
            loadedCount,
            availableCategories);
        if (ShouldAttachIncrementalRawBundle(options, accumulation, previousSnapshot))
        {
            RawAnalyzerBundleStore.Attach(graph, new CachedRawAnalyzerBundle(
                accumulation.RawAnalyzerDiagnostics ?? [],
                loadedCount ?? 0,
                availableCategories ?? []));
        }
        return RoslynTargetResolver.CreateSnapshot(resolvedTarget, graph);
    }

    private static CodeGraph CreateGraph(
        string rootDir,
        RoslynGraphAccumulation accumulation,
        List<ExtractionDiagnostic> diagnostics,
        GraphLoadStatus loadStatus,
        int excludedTestProjectCount,
        ExtractionOptions options,
        int? analyzersLoadedCount,
        IReadOnlyList<string>? availableAnalyzerCategories)
    {
        return new CodeGraph(
            rootDir,
            accumulation.Nodes,
            accumulation.Edges,
            new CodeGraphOptions
            {
                Projects = accumulation.Projects,
                Diagnostics = diagnostics,
                DiRegistrations = accumulation.DiRegistrations,
                AnalyzerDiagnostics = accumulation.AnalyzerDiagnostics,
                LoadStatus = loadStatus,
                ExcludedTestProjectCount = excludedTestProjectCount,
                MethodsIncluded = options.IncludeMethods,
                AnalyzersLoadedCount = analyzersLoadedCount,
                AvailableAnalyzerCategories = availableAnalyzerCategories,
                ExternalDependencies = accumulation.ExternalDependencies
            });
    }

    private static bool ShouldAttachIncrementalRawBundle(
        ExtractionOptions options,
        RoslynGraphAccumulation accumulation,
        ArchitectureSnapshot previousSnapshot)
    {
        if (!options.IncludeAnalyzerDiagnostics)
        {
            return false;
        }
        if (accumulation.RawAnalyzerDiagnostics is null)
        {
            return false;
        }
        return accumulation.UnaffectedProjectCount == 0 ||
               RawAnalyzerBundleStore.TryGet(previousSnapshot.Graph, out _);
    }
}

internal static class RoslynFullExtractionPipeline
{
    internal static async Task<ArchitectureSnapshot> ExtractAsync(
        string targetPath,
        ExtractionOptions options,
        RoslynWarmSessionCache warmCache,
        CancellationToken cancellationToken)
    {
        var totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
        MsBuildBootstrapper.EnsureRegistered();
        var diagnostics = new List<ExtractionDiagnostic>();
        var resolveStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var resolvedTarget = RoslynTargetResolver.ResolveTargetFile(targetPath, diagnostics);
        var resolveMs = System.Diagnostics.Stopwatch.GetElapsedTime(resolveStart).TotalMilliseconds;
        var rootDir = Directory.Exists(resolvedTarget)
            ? resolvedTarget
            : Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
        var workspaces = new List<MSBuildWorkspace>();
        var keepWorkspacesAlive = false;

        try
        {
            var (snapshot, keepAlive) = await ExtractCoreAsync(
                resolvedTarget, rootDir, options, diagnostics, workspaces, warmCache, resolveMs, totalStart, cancellationToken);
            keepWorkspacesAlive = keepAlive;
            return snapshot;
        }
        finally
        {
            if (!keepWorkspacesAlive)
            {
                foreach (var ws in workspaces)
                {
                    ws.Dispose();
                }
            }
        }
    }

    private static async Task<(ArchitectureSnapshot Snapshot, bool KeepWorkspacesAlive)> ExtractCoreAsync(
        string resolvedTarget,
        string rootDir,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        List<MSBuildWorkspace> workspaces,
        RoslynWarmSessionCache warmCache,
        double targetResolveMs,
        long totalStart,
        CancellationToken cancellationToken)
    {
        var loadStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var (projects, allWorkspaceProjects) = await RoslynWorkspaceProjectLoader.LoadTargetProjectsAsync(
            resolvedTarget, options, diagnostics, workspaces, cancellationToken);
        var projectMetaByPath = RoslynWorkspaceProjectLoader.ReadAllCsprojMetadata(allWorkspaceProjects);
        var (selectedProjects, excludedTestCount, testProjectsSet, testSupportProjectsSet, excludedTestProjects, excludedAuxiliaryProjects) =
            RoslynWorkspaceProjectLoader.SelectProjects(projects, projectMetaByPath, options, diagnostics, rootDir);
        var workspaceLoadMs = System.Diagnostics.Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds;

        ValidateRequestedAnalyzerCategories(options, selectedProjects);

        var knownTypeIds = new HashSet<string>(StringComparer.Ordinal);
        var knownMethodIds = new HashSet<string>(StringComparer.Ordinal);
        var compileStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var compiled = await RoslynGraphBuilder.CompileAndCollectSymbolsAsync(
            selectedProjects, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);
        var compileMs = System.Diagnostics.Stopwatch.GetElapsedTime(compileStart).TotalMilliseconds;

        var extractStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var accumulation = await RoslynGraphAccumulationHelper.ExtractFullAsync(
            compiled, projectMetaByPath, testProjectsSet, testSupportProjectsSet, options, rootDir,
            knownTypeIds, knownMethodIds, diagnostics, cancellationToken,
            excludedTestProjects: excludedTestProjects);
        var extractionMs = System.Diagnostics.Stopwatch.GetElapsedTime(extractStart).TotalMilliseconds;

        var finalizeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var loadStatus = RoslynGraphDiagnosticsHelper.BuildFullLoadStatus(
            resolvedTarget, options, selectedProjects, compiled, diagnostics, accumulation.RazorComponentCount,
            projectMetaByPath, excludedTestProjects, excludedAuxiliaryProjects);
        var snapshot = RoslynGraphFinalizer.BuildFullSnapshot(
            resolvedTarget, rootDir, options, diagnostics, accumulation, loadStatus, excludedTestCount);
        var keepWorkspacesAlive = TryKeepWarmWorkspaces(
            resolvedTarget, options, projectMetaByPath, workspaces, warmCache);
        var finalizeMs = System.Diagnostics.Stopwatch.GetElapsedTime(finalizeStart).TotalMilliseconds;

        ExtractionTimingStore.Attach(snapshot.Graph, new ExtractionTimingBreakdown
        {
            Backend = "Roslyn",
            CacheStatus = "cold",
            TotalMs = System.Diagnostics.Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds,
            TargetResolveMs = targetResolveMs,
            WorkspaceLoadMs = workspaceLoadMs,
            CompileMs = compileMs,
            ExtractionMs = extractionMs,
            FinalizeMs = finalizeMs
        });
        return (snapshot, keepWorkspacesAlive);
    }

    private static void ValidateRequestedAnalyzerCategories(
        ExtractionOptions options,
        List<SelectedProject> selectedProjects)
    {
        if (options.IncludeAnalyzerDiagnostics && options.AnalyzerCategories is { Count: > 0 })
        {
            // Validate requested categories against project AnalyzerReferences BEFORE compiling or running analyzers
            RoslynAnalyzerRunner.ValidateRequestedCategories(
                selectedProjects.Select(s => s.Project),
                options.AnalyzerCategories);
        }
    }

    private static bool TryKeepWarmWorkspaces(
        string resolvedTarget,
        ExtractionOptions options,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        List<MSBuildWorkspace> workspaces,
        RoslynWarmSessionCache warmCache)
    {
        if (!warmCache.CanKeepWarm || workspaces.Count == 0)
        {
            return false;
        }
        var warmKey = RoslynWarmSessionCache.NormalizeWarmKey(resolvedTarget, options);
        var session = new WarmWorkspaceSession(
            workspaces,
            workspaces.Select(w => w.CurrentSolution).ToList(),
            projectMetaByPath);
        return warmCache.RegisterSession(warmKey, session);
    }
}

internal static class RoslynIncrementalExtractionPipeline
{
    internal static async Task<ArchitectureSnapshot> ExtractAsync(
        string targetPath,
        ArchitectureSnapshot previousSnapshot,
        IReadOnlySet<string> changedFilePaths,
        ExtractionOptions options,
        RoslynWarmSessionCache warmCache,
        CancellationToken cancellationToken)
    {
        MsBuildBootstrapper.EnsureRegistered();
        var resolvedTarget = RoslynTargetResolver.ResolveTargetFile(targetPath);
        var rootDir = previousSnapshot.Graph.RootPath;
        var warmKey = RoslynWarmSessionCache.NormalizeWarmKey(resolvedTarget, options);
        warmCache.Trim();

        if (RoslynTargetResolver.HasStructuralChange(changedFilePaths))
        {
            warmCache.Evict(warmKey);
            return await RoslynFullExtractionPipeline.ExtractAsync(targetPath, options, warmCache, cancellationToken);
        }

        var (dirtyProjectNames, hasUnmappedProductionChange) =
            RoslynTargetResolver.FindDirtyProjectsWithDependents(previousSnapshot.Graph, rootDir, changedFilePaths, options.IncludeTestProjects);

        if (hasUnmappedProductionChange)
        {
            warmCache.Evict(warmKey);
            return await RoslynFullExtractionPipeline.ExtractAsync(targetPath, options, warmCache, cancellationToken);
        }

        if (dirtyProjectNames.Count == 0)
        {
            // All changes belonged exclusively to excluded test projects — snapshot is unchanged.
            return previousSnapshot;
        }

        var warmResult = await RoslynIncrementalWarmSessionHelper.TryExtractAsync(
            resolvedTarget, rootDir, previousSnapshot, warmCache, changedFilePaths, dirtyProjectNames, options, cancellationToken);
        if (warmResult is not null)
        {
            return warmResult;
        }

        if (dirtyProjectNames.Count >= previousSnapshot.Graph.Projects.Count)
        {
            return await RoslynFullExtractionPipeline.ExtractAsync(targetPath, options, warmCache, cancellationToken);
        }

        return await RoslynIncrementalFallbackHelper.TryExtractAsync(
            targetPath, resolvedTarget, rootDir, previousSnapshot, dirtyProjectNames, options, warmCache, cancellationToken);
    }
}

internal static class RoslynIncrementalWarmSessionHelper
{
    internal static async Task<ArchitectureSnapshot?> TryExtractAsync(
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        RoslynWarmSessionCache warmCache,
        IReadOnlySet<string> changedFilePaths,
        HashSet<string> dirtyProjectNames,
        ExtractionOptions options,
        CancellationToken cancellationToken)
    {
        if (!warmCache.TryAcquireSession(resolvedTarget, options, out var warmSession) || warmSession is null)
        {
            return null;
        }
        try
        {
            return await RoslynWarmWorkspaceExtractionPipeline.ExtractAsync(
                resolvedTarget, rootDir, previousSnapshot, warmSession, changedFilePaths,
                dirtyProjectNames, options, cancellationToken);
        }
        finally
        {
            warmSession.Release();
        }
    }
}

internal static class RoslynIncrementalFallbackHelper
{
    internal static async Task<ArchitectureSnapshot> TryExtractAsync(
        string targetPath,
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        HashSet<string> dirtyProjectNames,
        ExtractionOptions options,
        RoslynWarmSessionCache warmCache,
        CancellationToken cancellationToken)
    {
        var state = RoslynIncrementalGraphHelper.CreatePreservedState(previousSnapshot, dirtyProjectNames);
        var dirtyCsprojPaths = RoslynIncrementalGraphHelper.GetDirtyCsprojPaths(previousSnapshot, dirtyProjectNames, rootDir);
        if (dirtyCsprojPaths.Count == 0)
        {
            return await RoslynFullExtractionPipeline.ExtractAsync(targetPath, options, warmCache, cancellationToken);
        }

        var diagnostics = CreateIncrementalDiagnostics(
            dirtyProjectNames, previousSnapshot.Graph.Projects.Count);
        var workspaces = new List<MSBuildWorkspace>();
        try
        {
            return await TryExtractWithWorkspacesAsync(
                targetPath, resolvedTarget, rootDir, previousSnapshot, state, dirtyProjectNames,
                dirtyCsprojPaths, diagnostics, workspaces, options, warmCache, cancellationToken);
        }
        finally
        {
            foreach (var ws in workspaces)
            {
                ws.Dispose();
            }
        }
    }

    private static async Task<ArchitectureSnapshot> TryExtractWithWorkspacesAsync(
        string targetPath,
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        RoslynPreservedGraphState state,
        HashSet<string> dirtyProjectNames,
        List<string> dirtyCsprojPaths,
        List<ExtractionDiagnostic> diagnostics,
        List<MSBuildWorkspace> workspaces,
        ExtractionOptions options,
        RoslynWarmSessionCache warmCache,
        CancellationToken cancellationToken)
    {
        var (loadedDirty, allWorkspaceProjects) = await RoslynWorkspaceProjectLoader.OpenCsprojFilesAsync(
            dirtyCsprojPaths, options.TargetFramework, diagnostics, workspaces, cancellationToken);
        var projectMetaByPath = RoslynWorkspaceProjectLoader.ReadAllCsprojMetadata(allWorkspaceProjects);
        var (selectedAllDirty, _, dirtyTestProjects, dirtyTestSupportProjects, _, _) =
            RoslynWorkspaceProjectLoader.SelectProjects(loadedDirty, projectMetaByPath, options, diagnostics, rootDir);
        var selectedDirty = selectedAllDirty
            .Where(p => dirtyProjectNames.Contains(p.NormalizedName))
            .ToList();

        var (knownTypeIds, knownMethodIds) = RoslynIncrementalGraphHelper.BuildKnownIds(state);
        var compiledDirty = await RoslynGraphBuilder.CompileAndCollectSymbolsAsync(
            selectedDirty, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);
        if (RoslynIncrementalGraphHelper.HasCollisionSetChanged(state.Nodes, compiledDirty))
        {
            return await RoslynFullExtractionPipeline.ExtractAsync(targetPath, options, warmCache, cancellationToken);
        }

        RoslynIncrementalGraphHelper.StripDirtyCrossProjectMetadata(state, dirtyProjectNames);
        var accumulation = RoslynIncrementalGraphHelper.PrepareAccumulation(previousSnapshot, state, options);
        await RoslynGraphAccumulationHelper.ExtractIncrementalAsync(
            accumulation, compiledDirty, projectMetaByPath, dirtyTestProjects, dirtyTestSupportProjects,
            options, rootDir, knownTypeIds, knownMethodIds, diagnostics, cancellationToken);

        return RoslynIncrementalSnapshotFinalizer.BuildSnapshot(
            resolvedTarget, rootDir, previousSnapshot, dirtyProjectNames, options,
            selectedDirty, compiledDirty, projectMetaByPath, accumulation, diagnostics);
    }

    private static List<ExtractionDiagnostic> CreateIncrementalDiagnostics(
        HashSet<string> dirtyProjectNames,
        int totalProjectCount)
    {
        return
        [
            new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Info,
                $"Incremental re-extraction of {dirtyProjectNames.Count}/{totalProjectCount} project(s): {string.Join(", ", dirtyProjectNames.OrderBy(x => x, StringComparer.Ordinal))}.",
                "IncrementalExtraction")
        ];
    }
}

internal static class RoslynIncrementalSnapshotFinalizer
{
    internal static ArchitectureSnapshot BuildSnapshot(
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        HashSet<string> dirtyProjectNames,
        ExtractionOptions options,
        IReadOnlyList<SelectedProject> selectedDirty,
        List<CompiledProject> compiledDirty,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        RoslynGraphAccumulation accumulation,
        List<ExtractionDiagnostic> diagnostics)
    {
        var incrementalLoadStatus = RoslynProjectDiagnostics.BuildIncrementalLoadStatus(
            previousSnapshot.Graph.LoadStatus, selectedDirty, compiledDirty, diagnostics, accumulation.Projects, projectMetaByPath);
        var mergedDiagnostics = RoslynProjectDiagnostics.MergeIncrementalDiagnostics(
            previousSnapshot.Graph.Diagnostics, dirtyProjectNames, diagnostics);
        return RoslynGraphFinalizer.BuildIncrementalSnapshot(
            resolvedTarget, rootDir, previousSnapshot, options, accumulation, incrementalLoadStatus, mergedDiagnostics);
    }
}

internal static class RoslynWarmDocumentUpdater
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private sealed class UpdateCounts
    {
        public int Updated;
        public int Added;
        public int Removed;
    }

    internal static (int UpdatedDocs, int AddedDocs, int RemovedDocs, List<Project> AllProjects)? TryUpdateDocuments(
        WarmWorkspaceSession warm,
        IReadOnlySet<string> changedFilePaths)
    {
        // Pre-read all existing changed .cs files with FileShare.ReadWrite outside lock so IO failures leave warm state untouched
        var fileContents = ReadChangedFileContents(changedFilePaths);

        lock (warm.SyncLock)
        {
            if (warm.Solutions.Count == 0)
            {
                return null;
            }

            var stagedSolutions = new List<Solution>(warm.Solutions);
            var counts = new UpdateCounts();
            for (var sIdx = 0; sIdx < stagedSolutions.Count; sIdx++)
            {
                stagedSolutions[sIdx] = ApplyUpdatesToSolution(stagedSolutions[sIdx], fileContents, counts);
            }

            // Commit staged solutions atomically
            for (var sIdx = 0; sIdx < stagedSolutions.Count; sIdx++)
            {
                warm.Solutions[sIdx] = stagedSolutions[sIdx];
            }

            var updatedAllProjects = warm.Solutions.SelectMany(s => s.Projects).ToList();
            return (counts.Updated, counts.Added, counts.Removed, updatedAllProjects);
        }
    }

    private static Dictionary<string, SourceText?> ReadChangedFileContents(IReadOnlySet<string> changedFilePaths)
    {
        var fileContents = new Dictionary<string, SourceText?>(PathKeyComparer);
        foreach (var rawPath in changedFilePaths)
        {
            if (!rawPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(rawPath);
            if (File.Exists(fullPath))
            {
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fileContents[fullPath] = SourceText.From(stream, Encoding.UTF8);
            }
            else
            {
                fileContents[fullPath] = null;
            }
        }
        return fileContents;
    }

    private static Solution ApplyUpdatesToSolution(
        Solution solution,
        Dictionary<string, SourceText?> fileContents,
        UpdateCounts counts)
    {
        foreach (var (fullPath, text) in fileContents)
        {
            var matchingDocIds = solution.Projects
                .SelectMany(p => p.Documents)
                .Where(d => d.FilePath is not null &&
                            string.Equals(Path.GetFullPath(d.FilePath), fullPath, PathComparison))
                .Select(d => d.Id)
                .ToList();
            solution = ApplyDocumentUpdate(solution, fullPath, text, matchingDocIds, counts);
        }
        return solution;
    }

    private static Solution ApplyDocumentUpdate(
        Solution solution,
        string fullPath,
        SourceText? text,
        List<DocumentId> matchingDocIds,
        UpdateCounts counts)
    {
        if (text is not null)
        {
            if (matchingDocIds.Count > 0)
            {
                return UpdateExistingDocuments(solution, matchingDocIds, text, counts);
            }
            return AddImplicitDocument(solution, fullPath, text, counts);
        }
        return RemoveMatchingDocuments(solution, matchingDocIds, counts);
    }

    private static Solution UpdateExistingDocuments(
        Solution solution,
        List<DocumentId> matchingDocIds,
        SourceText text,
        UpdateCounts counts)
    {
        foreach (var docId in matchingDocIds)
        {
            solution = solution.WithDocumentText(docId, text);
            counts.Updated++;
        }
        return solution;
    }

    private static Solution RemoveMatchingDocuments(
        Solution solution,
        List<DocumentId> matchingDocIds,
        UpdateCounts counts)
    {
        foreach (var docId in matchingDocIds)
        {
            solution = solution.RemoveDocument(docId);
            counts.Removed++;
        }
        return solution;
    }

    private static Solution AddImplicitDocument(
        Solution solution,
        string fullPath,
        SourceText text,
        UpdateCounts counts)
    {
        // Match ONLY deepest owning project directory (so nested Sub/Sub.csproj doesn't duplicate into Parent.csproj)
        var fileName = Path.GetFileName(fullPath);
        var matchingProjects = solution.Projects
            .Where(p => p.FilePath is not null)
            .Select(p =>
            {
                var projDir = Path.GetDirectoryName(Path.GetFullPath(p.FilePath!)) ?? string.Empty;
                var prefix = projDir.EndsWith(Path.DirectorySeparatorChar) ? projDir : projDir + Path.DirectorySeparatorChar;
                return (Project: p, ProjDir: projDir, Prefix: prefix);
            })
            .Where(x => !string.IsNullOrEmpty(x.ProjDir) && fullPath.StartsWith(x.Prefix, PathComparison))
            .ToList();

        if (matchingProjects.Count == 0)
        {
            return solution;
        }

        var maxLen = matchingProjects.Max(x => x.Prefix.Length);
        foreach (var match in matchingProjects.Where(x => x.Prefix.Length == maxLen))
        {
            if (!RoslynTargetResolver.IsImplicitlyCompiledDocument(match.Project, match.ProjDir, fullPath))
            {
                continue;
            }

            var relFolder = Path.GetDirectoryName(Path.GetRelativePath(match.ProjDir, fullPath));
            var folders = string.IsNullOrEmpty(relFolder)
                ? null
                : relFolder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var newDocId = DocumentId.CreateNewId(match.Project.Id, fileName);
            solution = solution.AddDocument(newDocId, fileName, text, folders, filePath: fullPath);
            counts.Added++;
        }
        return solution;
    }
}

internal static class RoslynWarmWorkspaceExtractionPipeline
{
    internal static async Task<ArchitectureSnapshot?> ExtractAsync(
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        WarmWorkspaceSession warm,
        IReadOnlySet<string> changedFilePaths,
        HashSet<string> dirtyProjectNames,
        ExtractionOptions options,
        CancellationToken cancellationToken)
    {
        var update = RoslynWarmDocumentUpdater.TryUpdateDocuments(warm, changedFilePaths);
        if (update is null)
        {
            return null;
        }
        var (updatedDocs, addedDocs, removedDocs, updatedAllProjects) = update.Value;

        var state = RoslynIncrementalGraphHelper.CreatePreservedState(previousSnapshot, dirtyProjectNames);
        var diagnostics = CreateWarmUpdateDiagnostics(
            previousSnapshot.Graph.Projects.Count, dirtyProjectNames, updatedDocs, addedDocs, removedDocs);

        var (selectedWarmAll, _, warmTestProjects, warmTestSupportProjects, warmExcludedTestProjects, _) =
            RoslynWorkspaceProjectLoader.SelectProjects(updatedAllProjects, warm.ProjectMetaByPath, options, diagnostics, rootDir);
        var selectedDirty = selectedWarmAll
            .Where(p => dirtyProjectNames.Contains(p.NormalizedName))
            .ToList();
        if (selectedDirty.Count < dirtyProjectNames.Count)
        {
            // Safety fallback if any expected dirty project was missing from warm solution
            return null;
        }

        var warmAssemblyNameMap = RoslynIncrementalGraphHelper.BuildAssemblyNameMap(selectedWarmAll);
        var (knownTypeIds, knownMethodIds) = RoslynIncrementalGraphHelper.BuildKnownIds(state);
        var compiledDirty = await RoslynGraphBuilder.CompileAndCollectSymbolsAsync(
            selectedDirty, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);
        if (RoslynIncrementalGraphHelper.HasCollisionSetChanged(state.Nodes, compiledDirty))
        {
            return null;
        }

        RoslynIncrementalGraphHelper.StripDirtyCrossProjectMetadata(state, dirtyProjectNames);
        var accumulation = RoslynIncrementalGraphHelper.PrepareAccumulation(previousSnapshot, state, options);
        await RoslynGraphAccumulationHelper.ExtractIncrementalAsync(
            accumulation, compiledDirty, warm.ProjectMetaByPath, warmTestProjects, warmTestSupportProjects,
            options, rootDir, knownTypeIds, knownMethodIds, diagnostics, cancellationToken,
            extraAssemblyNameMap: warmAssemblyNameMap,
            excludedTestProjects: warmExcludedTestProjects);

        var incrementalLoadStatus = RoslynProjectDiagnostics.BuildIncrementalLoadStatus(
            previousSnapshot.Graph.LoadStatus, selectedDirty, compiledDirty, diagnostics, accumulation.Projects, warm.ProjectMetaByPath);
        var mergedDiagnostics = RoslynProjectDiagnostics.MergeIncrementalDiagnostics(
            previousSnapshot.Graph.Diagnostics, dirtyProjectNames, diagnostics);
        return RoslynGraphFinalizer.BuildIncrementalSnapshot(
            resolvedTarget, rootDir, previousSnapshot, options, accumulation, incrementalLoadStatus, mergedDiagnostics);
    }

    private static List<ExtractionDiagnostic> CreateWarmUpdateDiagnostics(
        int totalProjectCount,
        HashSet<string> dirtyProjectNames,
        int updatedDocs,
        int addedDocs,
        int removedDocs)
    {
        return
        [
            new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Info,
                $"Incremental Roslyn Document update ({updatedDocs} updated, {addedDocs} added, {removedDocs} removed) recompiled {dirtyProjectNames.Count}/{totalProjectCount} project(s): {string.Join(", ", dirtyProjectNames.OrderBy(x => x, StringComparer.Ordinal))}.",
                "IncrementalRoslynDocumentUpdate")
        ];
    }
}

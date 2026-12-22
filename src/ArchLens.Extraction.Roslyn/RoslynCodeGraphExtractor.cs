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
public sealed class RoslynCodeGraphExtractor : IIncrementalCodeGraphExtractor, IDisposable
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    public const int DefaultMaxWarmSessions = 4;
    public static readonly TimeSpan DefaultWarmSessionIdleTimeout = TimeSpan.FromMinutes(30);

    private readonly bool _keepWorkspacesWarm;
    private readonly int _maxWarmSessions;
    private readonly TimeSpan _warmSessionIdleTimeout;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, WarmWorkspaceSession> _warmSessions = new(PathKeyComparer);
    private long _warmSessionAccessSequence;
    private int _disposed;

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

        _keepWorkspacesWarm = keepWorkspacesWarm;
        _maxWarmSessions = maxWarmSessions;
        _warmSessionIdleTimeout = warmSessionIdleTimeout ?? DefaultWarmSessionIdleTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Number of warm MSBuild workspace sessions currently retained.</summary>
    public int WarmSessionCount => _warmSessions.Count;

    internal void TouchWarmSession(string targetPath, ExtractionOptions? options = null)
    {
        try
        {
            var resolvedTarget = ResolveTargetFile(targetPath);
            var warmKey = NormalizeWarmKey(resolvedTarget, options ?? new ExtractionOptions());
            if (_warmSessions.TryGetValue(warmKey, out var session))
            {
                session.LastAccessSequence = Interlocked.Increment(ref _warmSessionAccessSequence);
                session.LastAccessUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
            }
        }
        catch
        {
            // Warm-session access refresh is best-effort.
        }
    }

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
            return HasSourceTargetInDirectory(targetPath);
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
        MsBuildBootstrapper.EnsureRegistered();

        var diagnostics = new List<ExtractionDiagnostic>();
        var resolvedTarget = ResolveTargetFile(targetPath, diagnostics);
        var rootDir = Directory.Exists(resolvedTarget)
            ? resolvedTarget
            : Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
        var workspaces = new List<MSBuildWorkspace>();
        var keepWorkspacesAlive = false;

        try
        {
            var (projects, allWorkspaceProjects) = await LoadTargetProjectsAsync(
                resolvedTarget, options, diagnostics, workspaces, cancellationToken);

            var projectMetaByPath = ReadAllCsprojMetadata(allWorkspaceProjects);
            var (selectedProjects, excludedTestCount, testProjectsSet, testSupportProjectsSet, excludedTestProjects, excludedAuxiliaryProjects) =
                SelectProjects(projects, projectMetaByPath, options, diagnostics, rootDir);

            if (options.IncludeAnalyzerDiagnostics && options.AnalyzerCategories is { Count: > 0 })
            {
                // Validate requested categories against project AnalyzerReferences BEFORE compiling or running analyzers
                RoslynAnalyzerRunner.ValidateRequestedCategories(
                    selectedProjects.Select(s => s.Project),
                    options.AnalyzerCategories);
            }

            var knownTypeIds = new HashSet<string>(StringComparer.Ordinal);
            var knownMethodIds = new HashSet<string>(StringComparer.Ordinal);

            var compiled = await CompileAndCollectSymbolsAsync(
                selectedProjects, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);

            var nodes = new List<CodeNode>();
            var edgeAggregator = new Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>();
            var projectInfos = new List<ModelProjectInfo>();
            var namespacesSeen = new HashSet<string>(StringComparer.Ordinal);
            var diRegistrations = new List<DiRegistration>();
            var analyzerDiagnostics = new List<AnalyzerDiagnostic>();
            var rawAnalyzerDiagnostics = new List<RawAnalyzerDiagnostic>();

            var (razorComponentCount, analyzersLoadedCount, availableAnalyzerCategories) = await ExtractGraphElementsAsync(
                compiled, projectMetaByPath, testProjectsSet, testSupportProjectsSet, options, rootDir,
                knownTypeIds, knownMethodIds, nodes, edgeAggregator, projectInfos, namespacesSeen,
                diRegistrations, analyzerDiagnostics, diagnostics, cancellationToken,
                excludedTestProjects: excludedTestProjects,
                rawAnalyzerDiagnostics: rawAnalyzerDiagnostics);

            var edges = edgeAggregator
                .Select(kvp => new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight))
                .ToList();
            var externalDependencies = SymbolDependencyExtractor.DrainExternalDependencies(edgeAggregator);

            var missingDeclaredProjects = FindMissingDeclaredSolutionProjects(resolvedTarget, options);
            var loadStatus = BuildRoslynLoadStatus(selectedProjects, compiled, diagnostics, razorComponentCount, missingDeclaredProjects, projectMetaByPath);
            SanitizeWorkspaceDiagnostics(diagnostics, selectedProjects, excludedTestProjects, excludedAuxiliaryProjects);

            if (_keepWorkspacesWarm && Volatile.Read(ref _disposed) == 0 && workspaces.Count > 0)
            {
                var warmKey = NormalizeWarmKey(resolvedTarget, options);
                var session = new WarmWorkspaceSession(
                    workspaces,
                    workspaces.Select(w => w.CurrentSolution).ToList(),
                    projectMetaByPath)
                {
                    LastAccessSequence = Interlocked.Increment(ref _warmSessionAccessSequence),
                    LastAccessUtcTicks = _timeProvider.GetUtcNow().UtcTicks
                };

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
                }
                else
                {
                    keepWorkspacesAlive = true;
                    TrimWarmSessions(excludeKey: warmKey);
                }
            }

            var graph = new CodeGraph(
                rootDir, nodes, edges, projectInfos, diagnostics, diRegistrations, analyzerDiagnostics,
                loadStatus: loadStatus,
                excludedTestProjectCount: excludedTestCount,
                methodsIncluded: options.IncludeMethods,
                analyzersLoadedCount: analyzersLoadedCount,
                availableAnalyzerCategories: availableAnalyzerCategories,
                externalDependencies: externalDependencies);
            if (options.IncludeAnalyzerDiagnostics)
            {
                RoslynAnalyzerRunner.AttachRawBundle(graph, new CachedRawAnalyzerBundle(
                    rawAnalyzerDiagnostics,
                    analyzersLoadedCount ?? 0,
                    availableAnalyzerCategories ?? []));
            }
            return CreateSnapshot(resolvedTarget, graph);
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

        MsBuildBootstrapper.EnsureRegistered();
        var resolvedTarget = ResolveTargetFile(targetPath);
        var rootDir = previousSnapshot.Graph.RootPath;
        var warmKey = NormalizeWarmKey(resolvedTarget, options);
        TrimWarmSessions();

        if (HasStructuralChange(changedFilePaths))
        {
            EvictWarmSession(warmKey);
            return await ExtractAsync(targetPath, options, cancellationToken);
        }

        var (dirtyProjectNames, hasUnmappedProductionChange) =
            FindDirtyProjectsWithDependents(previousSnapshot.Graph, rootDir, changedFilePaths, options.IncludeTestProjects);

        if (hasUnmappedProductionChange)
        {
            EvictWarmSession(warmKey);
            return await ExtractAsync(targetPath, options, cancellationToken);
        }

        if (dirtyProjectNames.Count == 0)
        {
            // All changes belonged exclusively to excluded test projects — snapshot is unchanged.
            return previousSnapshot;
        }

        // Fast path: update changed Documents directly inside the warm Roslyn Solution (ZERO MSBuild reload!)
        if (_warmSessions.TryGetValue(warmKey, out var warmSession) && warmSession.TryAcquire())
        {
            warmSession.LastAccessSequence = Interlocked.Increment(ref _warmSessionAccessSequence);
            warmSession.LastAccessUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
            try
            {
                var warmResult = await ExtractFromWarmWorkspaceAsync(
                    resolvedTarget, rootDir, previousSnapshot, warmSession,
                    changedFilePaths, dirtyProjectNames, options, cancellationToken);
                if (warmResult is not null)
                {
                    return warmResult;
                }
            }
            finally
            {
                warmSession.Release();
            }
        }

        if (dirtyProjectNames.Count >= previousSnapshot.Graph.Projects.Count)
        {
            return await ExtractAsync(targetPath, options, cancellationToken);
        }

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

        var dirtyCsprojPaths = previousSnapshot.Graph.Projects
            .Where(p => dirtyProjectNames.Contains(p.Name))
            .Select(p => Path.GetFullPath(Path.Combine(rootDir, p.FilePath)))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (dirtyCsprojPaths.Count == 0)
        {
            return await ExtractAsync(targetPath, options, cancellationToken);
        }

        var diagnostics = new List<ExtractionDiagnostic>
        {
            new(ExtractionDiagnosticSeverity.Info,
                $"Incremental re-extraction of {dirtyProjectNames.Count}/{previousSnapshot.Graph.Projects.Count} project(s): {string.Join(", ", dirtyProjectNames.OrderBy(x => x, StringComparer.Ordinal))}.",
                "IncrementalExtraction")
        };

        var workspaces = new List<MSBuildWorkspace>();
        try
        {
            var (loadedDirty, allWorkspaceProjects) = await OpenCsprojFilesAsync(
                dirtyCsprojPaths, options.TargetFramework, diagnostics, workspaces, cancellationToken);

            var projectMetaByPath = ReadAllCsprojMetadata(allWorkspaceProjects);
            var (selectedAllDirty, _, dirtyTestProjects, dirtyTestSupportProjects, _, _) =
                SelectProjects(loadedDirty, projectMetaByPath, options, diagnostics, rootDir);
            var selectedDirty = selectedAllDirty
                .Where(p => dirtyProjectNames.Contains(p.NormalizedName))
                .ToList();

            var knownTypeIds = preservedNodes
                .Where(n => n.Kind == NodeKind.Type)
                .Select(n => n.Id)
                .ToHashSet(StringComparer.Ordinal);
            var knownMethodIds = preservedNodes
                .Where(n => n.Kind == NodeKind.Method)
                .Select(n => n.Id)
                .ToHashSet(StringComparer.Ordinal);

            var compiledDirty = await CompileAndCollectSymbolsAsync(
                selectedDirty, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);

            if (HasCollisionSetChanged(preservedNodes, compiledDirty))
            {
                return await ExtractAsync(targetPath, options, cancellationToken);
            }

            StripDirtyCrossProjectMetadata(preservedNodes, dirtyProjectNames, preservedNodeIds);

            var preservedDi = previousSnapshot.Graph.DiRegistrations
                .Where(r => r.ProjectName is not null
                    ? unaffectedProjectSet.Contains(r.ProjectName)
                    : r.RegisteredByTypeId is not null && preservedNodeIds.Contains(r.RegisteredByTypeId))
                .ToList();
            var preservedAnalyzerDiags = previousSnapshot.Graph.AnalyzerDiagnostics
                .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
                .ToList();

            var newNodes = new List<CodeNode>(preservedNodes);
            var edgeAggregator = new Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>();
            var projectInfos = new List<ModelProjectInfo>(unaffectedProjects);
            var namespacesSeen = new HashSet<string>(StringComparer.Ordinal);
            var diRegistrations = new List<DiRegistration>(preservedDi);
            var analyzerDiagnostics = new List<AnalyzerDiagnostic>(preservedAnalyzerDiags);

            foreach (var typeNode in preservedNodes.Where(n => n.Kind == NodeKind.Type))
            {
                var ns = typeNode.Namespace ?? "(global)";
                if (namespacesSeen.Add(ns))
                {
                    newNodes.Add(CreateNamespaceNode(ns, typeNode.ProjectName));
                }
            }

            var rawAnalyzerDiagnostics = options.IncludeAnalyzerDiagnostics &&
                RoslynAnalyzerRunner.TryGetRawBundle(previousSnapshot.Graph, out var prevRawBundle) &&
                prevRawBundle is not null
                    ? prevRawBundle.RawDiagnostics
                        .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
                        .ToList()
                    : (options.IncludeAnalyzerDiagnostics ? new List<RawAnalyzerDiagnostic>() : null);

            var (_, dirtyAnalyzersLoaded, dirtyAnalyzerCategories) = await ExtractGraphElementsAsync(
                compiledDirty, projectMetaByPath, dirtyTestProjects, dirtyTestSupportProjects, options, rootDir,
                knownTypeIds, knownMethodIds, newNodes, edgeAggregator, projectInfos, namespacesSeen,
                diRegistrations, analyzerDiagnostics, diagnostics, cancellationToken,
                rawAnalyzerDiagnostics: rawAnalyzerDiagnostics);

            var mergedEdges = new List<DependencyEdge>(preservedEdges.Count + edgeAggregator.Count);
            mergedEdges.AddRange(preservedEdges);
            foreach (var kvp in edgeAggregator)
            {
                mergedEdges.Add(new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight));
            }

            var mergedExternalDependencies = new List<ExternalDependency>(
                previousSnapshot.Graph.ExternalDependencies.Where(d => preservedNodeIds.Contains(d.FromNodeId)));
            mergedExternalDependencies.AddRange(SymbolDependencyExtractor.DrainExternalDependencies(edgeAggregator));

            var incrementalLoadStatus = BuildIncrementalLoadStatus(
                previousSnapshot.Graph.LoadStatus, selectedDirty, compiledDirty, diagnostics, projectInfos, projectMetaByPath);
            var mergedDiagnostics = MergeIncrementalDiagnostics(
                previousSnapshot.Graph.Diagnostics, dirtyProjectNames, diagnostics);

            var loadedCount = previousSnapshot.Graph.AnalyzersLoadedCount ?? dirtyAnalyzersLoaded;
            var availCats = previousSnapshot.Graph.AvailableAnalyzerCategories ?? dirtyAnalyzerCategories;
            var graph = new CodeGraph(
                rootDir, newNodes, mergedEdges, projectInfos, mergedDiagnostics, diRegistrations, analyzerDiagnostics,
                loadStatus: incrementalLoadStatus,
                excludedTestProjectCount: previousSnapshot.Graph.ExcludedTestProjectCount,
                methodsIncluded: options.IncludeMethods,
                analyzersLoadedCount: loadedCount,
                availableAnalyzerCategories: availCats,
                externalDependencies: mergedExternalDependencies);
            if (options.IncludeAnalyzerDiagnostics && rawAnalyzerDiagnostics is not null &&
                (unaffectedProjectSet.Count == 0 || RoslynAnalyzerRunner.TryGetRawBundle(previousSnapshot.Graph, out _)))
            {
                RoslynAnalyzerRunner.AttachRawBundle(graph, new CachedRawAnalyzerBundle(
                    rawAnalyzerDiagnostics,
                    loadedCount ?? 0,
                    availCats ?? []));
            }
            return CreateSnapshot(resolvedTarget, graph);
        }
        finally
        {
            foreach (var ws in workspaces)
            {
                ws.Dispose();
            }
        }
    }

    private static async Task<(IReadOnlyList<Project> Projects, IReadOnlyList<Project> AllWorkspaceProjects)> LoadTargetProjectsAsync(
        string resolvedTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        List<MSBuildWorkspace> workspaces,
        CancellationToken ct)
    {
        if (Directory.Exists(resolvedTarget))
        {
            var recursiveCsprojs = FindRecursiveSourceFiles(resolvedTarget, "*.csproj");
            if (recursiveCsprojs.Count == 0)
            {
                throw new FileNotFoundException($"No .slnx, .sln, or .csproj file found in directory '{resolvedTarget}'.", resolvedTarget);
            }
            return await OpenCsprojFilesAsync(recursiveCsprojs, options.TargetFramework, diagnostics, workspaces, ct);
        }

        var ext = Path.GetExtension(resolvedTarget);

        if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return await OpenCsprojFilesAsync([resolvedTarget], options.TargetFramework, diagnostics, workspaces, ct);
        }

        var defaultWs = CreateWorkspace(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DesignTimeBuild"] = "true" }, diagnostics);
        workspaces.Add(defaultWs);

        if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var solution = await defaultWs.OpenSolutionAsync(resolvedTarget, cancellationToken: ct);
                if (solution.Projects.Any())
                {
                    var list = solution.Projects.ToList();
                    return (list, list);
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Info,
                    $"Direct .slnx open fell back to XML project discovery ({ex.Message}).",
                    resolvedTarget));
            }

            var csprojPaths = ParseSlnxProjectPaths(resolvedTarget, diagnostics);
            return await OpenCsprojFilesAsync(csprojPaths, options.TargetFramework, diagnostics, workspaces, ct);
        }

        var sln = await defaultWs.OpenSolutionAsync(resolvedTarget, cancellationToken: ct);
        var slnProjects = sln.Projects.ToList();
        return (slnProjects, slnProjects);
    }

    private static async Task<(IReadOnlyList<Project> Opened, IReadOnlyList<Project> AllWorkspaceProjects)> OpenCsprojFilesAsync(
        IReadOnlyList<string> csprojPaths,
        string? requestedTfm,
        List<ExtractionDiagnostic> diagnostics,
        List<MSBuildWorkspace> workspaces,
        CancellationToken ct)
    {
        var tfmMatchingPaths = new List<string>();
        var defaultPaths = new List<string>();

        foreach (var path in csprojPaths)
        {
            if (!string.IsNullOrWhiteSpace(requestedTfm))
            {
                var meta = CsprojMetadataReader.Read(path);
                if (meta.TargetFrameworks.Contains(requestedTfm, StringComparer.OrdinalIgnoreCase))
                {
                    tfmMatchingPaths.Add(path);
                    continue;
                }
            }
            defaultPaths.Add(path);
        }

        var opened = new List<Project>();
        var allProjects = new List<Project>();

        if (tfmMatchingPaths.Count > 0)
        {
            var tfmWs = CreateWorkspace(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DesignTimeBuild"] = "true",
                ["TargetFramework"] = requestedTfm!
            }, diagnostics);
            workspaces.Add(tfmWs);

            foreach (var path in tfmMatchingPaths)
            {
                ct.ThrowIfCancellationRequested();
                var fullCsproj = Path.GetFullPath(path);
                var existing = tfmWs.CurrentSolution.Projects.FirstOrDefault(p =>
                    p.FilePath is not null && string.Equals(Path.GetFullPath(p.FilePath), fullCsproj, StringComparison.OrdinalIgnoreCase));
                opened.Add(existing ?? await tfmWs.OpenProjectAsync(fullCsproj, cancellationToken: ct));
            }
            allProjects.AddRange(tfmWs.CurrentSolution.Projects);
        }

        if (defaultPaths.Count > 0)
        {
            var defaultWs = CreateWorkspace(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DesignTimeBuild"] = "true"
            }, diagnostics);
            workspaces.Add(defaultWs);

            foreach (var path in defaultPaths)
            {
                ct.ThrowIfCancellationRequested();
                var fullCsproj = Path.GetFullPath(path);
                var existing = defaultWs.CurrentSolution.Projects.FirstOrDefault(p =>
                    p.FilePath is not null && string.Equals(Path.GetFullPath(p.FilePath), fullCsproj, StringComparison.OrdinalIgnoreCase));
                opened.Add(existing ?? await defaultWs.OpenProjectAsync(fullCsproj, cancellationToken: ct));
            }
            allProjects.AddRange(defaultWs.CurrentSolution.Projects);
        }

        // Include transitively referenced <ProjectReference> projects loaded by MSBuildWorkspace so single-.csproj
        // checks see cross-project dependency edges consistently with solution (.sln/.slnx) checks.
        var effectiveProjects = allProjects.Count > 0 ? allProjects : opened;
        return (effectiveProjects, allProjects);
    }

    private static MSBuildWorkspace CreateWorkspace(
        Dictionary<string, string> properties,
        List<ExtractionDiagnostic> diagnostics)
    {
        if (!properties.ContainsKey("PreferredUILang"))
        {
            properties["PreferredUILang"] = "en-US";
        }
        if (!properties.ContainsKey("NerdbankGitVersioningDisabled"))
        {
            properties["NerdbankGitVersioningDisabled"] = "true";
        }
        if (!properties.ContainsKey("NuGetAudit"))
        {
            properties["NuGetAudit"] = "false";
        }
        var workspace = MSBuildWorkspace.Create(properties);
        var weakDiagList = new WeakReference<List<ExtractionDiagnostic>>(diagnostics);
        var diagLock = new object();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (weakDiagList.TryGetTarget(out var targetList))
            {
                var sev = e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure
                    ? ExtractionDiagnosticSeverity.Warning
                    : ExtractionDiagnosticSeverity.Info;
                lock (diagLock)
                {
                    targetList.Add(new ExtractionDiagnostic(sev, e.Diagnostic.Message, "MSBuildWorkspace"));
                }
            }
        });
        return workspace;
    }

    private static Dictionary<string, CsprojMetadata> ReadAllCsprojMetadata(IReadOnlyList<Project> projects) =>
        projects
            .Where(p => !string.IsNullOrWhiteSpace(p.FilePath))
            .GroupBy(p => p.FilePath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => CsprojMetadataReader.Read(g.Key), StringComparer.OrdinalIgnoreCase);

    private static (
        List<SelectedProject> Selected,
        int ExcludedTestCount,
        HashSet<string> DirectTestProjects,
        HashSet<string> TestSupportProjects,
        List<SelectedProject> ExcludedTestProjects,
        List<SelectedProject> ExcludedAuxiliaryProjects)
        SelectProjects(
        IReadOnlyList<Project> projects,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        string? rootDir = null)
    {
        var chosenAll = new List<SelectedProject>();
        var matchedRequestedByPath = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var availableTfmsByPath = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in projects.GroupBy(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var groupKey = group.Key;
            var groupTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            availableTfmsByPath[groupKey] = groupTfms;

            var meta = group.First().FilePath is { } fp && projectMetaByPath.TryGetValue(fp, out var m)
                ? m
                : null;
            if (meta is not null)
            {
                foreach (var tf in meta.TargetFrameworks)
                {
                    if (!string.IsNullOrWhiteSpace(tf)) groupTfms.Add(tf);
                }
            }

            var candidates = group
                .Select(p =>
                {
                    var tfm = CsprojMetadataReader.DetectProjectTargetFramework(p, meta);
                    if (!string.IsNullOrWhiteSpace(tfm)) groupTfms.Add(tfm);
                    var normalizedName = CsprojMetadataReader.NormalizeProjectName(p.Name, tfm);
                    return new SelectedProject(p, normalizedName, tfm);
                })
                .ToList();

            SelectedProject chosen;
            if (!string.IsNullOrWhiteSpace(options.TargetFramework))
            {
                var match = candidates.FirstOrDefault(c =>
                    string.Equals(c.TargetFramework, options.TargetFramework, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    chosen = match;
                    matchedRequestedByPath[groupKey] = true;
                }
                else
                {
                    chosen = SelectBestDefaultTfmCandidate(candidates);
                    matchedRequestedByPath[groupKey] = false;
                }
            }
            else
            {
                chosen = SelectBestDefaultTfmCandidate(candidates);
            }

            chosenAll.Add(chosen);
        }

        // Disambiguate projects with distinct .csproj paths that share the same file-stem NormalizedName
        // (e.g. One/Shared.csproj and Two/Shared.csproj) so downstream maps and project nodes never collide.
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collidingGroups = chosenAll
            .GroupBy(c => c.NormalizedName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();
        if (collidingGroups.Count > 0)
        {
            foreach (var c in chosenAll)
            {
                if (!collidingGroups.Any(g => string.Equals(g.Key, c.NormalizedName, StringComparison.OrdinalIgnoreCase)))
                {
                    usedNames.Add(c.NormalizedName);
                }
            }

            var updatedChosen = new List<SelectedProject>(chosenAll.Count);
            var disambiguatedByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var grp in collidingGroups)
            {
                var items = grp.ToList();
                var asmNames = items.Select(i => i.Project.AssemblyName?.Trim()).ToList();
                var asmNamesUnique = asmNames.All(a => !string.IsNullOrWhiteSpace(a)) &&
                                     asmNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() == items.Count &&
                                     asmNames.All(a => !usedNames.Contains(a!));

                for (var idx = 0; idx < items.Count; idx++)
                {
                    var item = items[idx];
                    string candidate;
                    if (asmNamesUnique)
                    {
                        candidate = asmNames[idx]!;
                    }
                    else
                    {
                        var dirName = !string.IsNullOrWhiteSpace(item.Project.FilePath)
                            ? Path.GetFileName(Path.GetDirectoryName(item.Project.FilePath) ?? string.Empty)
                            : string.Empty;
                        candidate = !string.IsNullOrWhiteSpace(dirName)
                            ? $"{dirName}/{item.NormalizedName}"
                            : $"{item.NormalizedName}#{idx + 1}";
                        var suffix = 2;
                        var baseCandidate = candidate;
                        while (!usedNames.Add(candidate))
                        {
                            candidate = $"{baseCandidate}#{suffix++}";
                        }
                        goto AssignCandidate;
                    }

                    usedNames.Add(candidate);
                AssignCandidate:
                    var key = item.Project.FilePath ?? item.Project.Id.Id.ToString();
                    disambiguatedByPath[key] = candidate;
                }
            }

            foreach (var c in chosenAll)
            {
                var key = c.Project.FilePath ?? c.Project.Id.Id.ToString();
                if (disambiguatedByPath.TryGetValue(key, out var newName))
                {
                    updatedChosen.Add(c with { NormalizedName = newName });
                }
                else
                {
                    updatedChosen.Add(c);
                }
            }
            chosenAll = updatedChosen;
        }

        var normalizedNameByProjectId = chosenAll.ToDictionary(c => c.Project.Id, c => c.NormalizedName);
        var normalizedNameByFullPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in chosenAll)
        {
            if (!string.IsNullOrWhiteSpace(c.Project.FilePath))
            {
                normalizedNameByFullPath[Path.GetFullPath(c.Project.FilePath)] = c.NormalizedName;
            }
        }

        var directTestProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectRefDescriptors = new List<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)>(chosenAll.Count);

        foreach (var chosen in chosenAll)
        {
            if (CsprojMetadataReader.IsTestProject(chosen.NormalizedName, chosen.Project.FilePath, projectMetaByPath))
            {
                directTestProjects.Add(chosen.NormalizedName);
            }

            var refNames = chosen.Project.ProjectReferences
                .Select(r => chosen.Project.Solution.GetProject(r.ProjectId))
                .Where(p => p is not null)
                .Select(p =>
                {
                    if (normalizedNameByProjectId.TryGetValue(p!.Id, out var mapped))
                    {
                        return mapped;
                    }
                    if (!string.IsNullOrWhiteSpace(p.FilePath) &&
                        normalizedNameByFullPath.TryGetValue(Path.GetFullPath(p.FilePath), out var mappedByPath))
                    {
                        return mappedByPath;
                    }
                    var refMeta = p.FilePath is not null && projectMetaByPath.TryGetValue(p.FilePath, out var rm) ? rm : null;
                    var refTfm = CsprojMetadataReader.DetectProjectTargetFramework(p, refMeta);
                    return CsprojMetadataReader.NormalizeProjectName(p.Name, refTfm);
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Also fall back to <ProjectReference> from csproj metadata in case workspace didn't link all refs
            if (chosen.Project.FilePath is { } fp && projectMetaByPath.TryGetValue(fp, out var cmeta))
            {
                var projDir = Path.GetDirectoryName(fp);
                foreach (var relRef in cmeta.ProjectReferences)
                {
                    string? refName = null;
                    if (!string.IsNullOrWhiteSpace(projDir))
                    {
                        try
                        {
                            var fullRefPath = Path.GetFullPath(Path.Combine(projDir, relRef.Replace('\\', Path.DirectorySeparatorChar)));
                            if (normalizedNameByFullPath.TryGetValue(fullRefPath, out var mappedByPath))
                            {
                                refName = mappedByPath;
                            }
                        }
                        catch
                        {
                            // Ignore malformed relative path
                        }
                    }
                    refName ??= Path.GetFileNameWithoutExtension(relRef.Replace('\\', '/'));
                    if (!string.IsNullOrWhiteSpace(refName) && !refNames.Contains(refName, StringComparer.OrdinalIgnoreCase))
                    {
                        refNames.Add(refName);
                    }
                }
            }

            projectRefDescriptors.Add((chosen.NormalizedName, chosen.Project.FilePath, refNames));
        }

        var testSupportProjects = CsprojMetadataReader.DetectTestSupportProjects(projectRefDescriptors, directTestProjects);

        var selected = new List<SelectedProject>();
        var excludedTestProjects = new List<SelectedProject>();
        var excludedAuxiliaryProjects = new List<SelectedProject>();
        var excludedTestCount = 0;

        foreach (var chosen in chosenAll)
        {
            var isTestSide = directTestProjects.Contains(chosen.NormalizedName) ||
                             testSupportProjects.Contains(chosen.NormalizedName);
            var isAuxiliary = !isTestSide &&
                              CsprojMetadataReader.IsAuxiliaryProject(chosen.NormalizedName, chosen.Project.FilePath, rootDir, projectMetaByPath);

            if (options.IncludeTestProjects || (!isTestSide && !isAuxiliary))
            {
                selected.Add(chosen);
            }
            else
            {
                excludedTestCount++;
                if (isTestSide)
                {
                    excludedTestProjects.Add(chosen);
                }
                else
                {
                    excludedAuxiliaryProjects.Add(chosen);
                }
            }
        }

        // Validate --tfm and emit fallback diagnostics only against analyzed projects (after test exclusion).
        if (!string.IsNullOrWhiteSpace(options.TargetFramework) && selected.Count > 0)
        {
            var matchedSelected = 0;
            var selectedAvailableTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sel in selected)
            {
                var key = sel.Project.FilePath ?? sel.Project.Name;
                if (availableTfmsByPath.TryGetValue(key, out var tfms))
                {
                    foreach (var t in tfms) selectedAvailableTfms.Add(t);
                }
                if (matchedRequestedByPath.TryGetValue(key, out var matched) && matched)
                {
                    matchedSelected++;
                }
            }

            if (matchedSelected == 0)
            {
                var availText = selectedAvailableTfms.Count > 0
                    ? $" Available target frameworks: {string.Join(", ", selectedAvailableTfms.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))}."
                    : string.Empty;
                throw new ArgumentException(
                    $"Requested targetFramework '{options.TargetFramework}' did not match any project in the target.{availText}",
                    nameof(options.TargetFramework));
            }

            foreach (var sel in selected)
            {
                var key = sel.Project.FilePath ?? sel.Project.Name;
                if (!matchedRequestedByPath.TryGetValue(key, out var matched) || !matched)
                {
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Warning,
                        $"Requested TargetFramework '{options.TargetFramework}' did not match '{sel.NormalizedName}' (loaded '{sel.TargetFramework ?? "default"}'); analyzed '{sel.TargetFramework ?? "default"}' instead.",
                        sel.NormalizedName));
                }
            }
        }

        return (selected, excludedTestCount, directTestProjects, testSupportProjects, excludedTestProjects, excludedAuxiliaryProjects);
    }

    private static SelectedProject SelectBestDefaultTfmCandidate(List<SelectedProject> candidates)
    {
        if (candidates.Count <= 1)
        {
            return candidates[0];
        }

        var maxSupportedMajor = Math.Max(Environment.Version.Major, 10);
        return candidates
            .Select((c, idx) => (Candidate: c, Score: ScoreTfmForDefaultSelection(c.TargetFramework, maxSupportedMajor), Index: idx))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .First()
            .Candidate;
    }

    private static int ScoreTfmForDefaultSelection(string? tfm, int maxSupportedMajor)
    {
        if (string.IsNullOrWhiteSpace(tfm)) return 0;
        var lower = tfm.Trim().ToLowerInvariant();
        var dash = lower.IndexOf('-');
        var core = dash > 0 ? lower[..dash] : lower;
        var hasPlatformSuffix = dash > 0;

        // Modern .NET TFMs (net5.0..net10.0, net11.0): prefer highest SDK-compatible major; deprioritize future unsupported TFMs.
        if (core.StartsWith("net", StringComparison.Ordinal) &&
            !core.StartsWith("netstandard", StringComparison.Ordinal) &&
            !core.StartsWith("netcoreapp", StringComparison.Ordinal) &&
            core.Contains('.'))
        {
            var verPart = core[3..];
            var dot = verPart.IndexOf('.');
            if (dot > 0 &&
                int.TryParse(verPart[..dot], out var major) &&
                int.TryParse(verPart[(dot + 1)..], out var minor))
            {
                if (major <= maxSupportedMajor)
                {
                    return 10_000 + major * 100 + minor * 10 - (hasPlatformSuffix ? 1 : 0);
                }
                return 100 - major;
            }
        }

        if (core.StartsWith("netstandard", StringComparison.Ordinal))
        {
            return 5_000;
        }
        if (core.StartsWith("netcoreapp", StringComparison.Ordinal))
        {
            return 4_000;
        }
        return 1_000;
    }

    private static readonly string[] BenignNonCSharpProjectExtensions =
    [
        ".dcproj",
        ".esproj",
        ".sqlproj",
        ".shproj",
        ".vdproj"
    ];

    private static bool IsUnsupportedNonLanguageProjectDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains("not associated with a language", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Catch localized MSBuildWorkspace open warnings for benign non-C# VS companion projects
        // (e.g. docker-compose.dcproj, .esproj, .sqlproj, .shproj, .vdproj) without hiding real .csproj errors.
        if (!message.Contains(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ext in BenignNonCSharpProjectExtensions)
            {
                if (message.Contains(ext, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static GraphLoadStatus BuildRoslynLoadStatus(
        List<SelectedProject> selectedProjects,
        List<CompiledProject> compiledProjects,
        List<ExtractionDiagnostic> diagnostics,
        int razorComponentCount = 0,
        IReadOnlyList<string>? missingDeclaredProjects = null,
        Dictionary<string, CsprojMetadata>? projectMetaByPath = null)
    {
        var compiledNames = compiledProjects.Select(c => c.Selected.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedNames = selectedProjects.Select(s => s.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var degradedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var degradedDetails = new List<DegradedProjectInfo>();
        var nonFatalWorkspaceDiagnostics = new HashSet<ExtractionDiagnostic>();

        foreach (var sel in selectedProjects)
        {
            if (!compiledNames.Contains(sel.NormalizedName))
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(new DegradedProjectInfo(sel.NormalizedName, "COMPILATION_FAILED", $"Could not obtain Roslyn compilation for '{sel.NormalizedName}'."));
                continue;
            }

            var projPath = sel.Project.FilePath;
            var projFileName = string.IsNullOrWhiteSpace(projPath) ? null : Path.GetFileName(projPath);
            var msbuildErrorMsg = string.Empty;
            var hasExplicitXmlOrImportError = !string.IsNullOrWhiteSpace(projPath) &&
                TryFindMissingUnconditionalImportOrMalformedXml(projPath, out msbuildErrorMsg);
            if (hasExplicitXmlOrImportError)
            {
                diagnostics.Add(new ExtractionDiagnostic(ExtractionDiagnosticSeverity.Warning, msbuildErrorMsg, "MSBuildWorkspace"));
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(ParseDegradedProjectInfo(sel.NormalizedName, msbuildErrorMsg, projPath));
                continue;
            }

            var syntaxFailure = diagnostics.FirstOrDefault(d =>
                d.Source == "RoslynSyntax" &&
                d.Severity >= ExtractionDiagnosticSeverity.Error &&
                d.Message.StartsWith($"[{sel.NormalizedName}]", StringComparison.OrdinalIgnoreCase));

            var compilerFailure = diagnostics.FirstOrDefault(d =>
                d.Source == "RoslynCompiler" &&
                d.Severity >= ExtractionDiagnosticSeverity.Error &&
                d.Message.StartsWith($"[{sel.NormalizedName}]", StringComparison.OrdinalIgnoreCase));

            var assetsState = !string.IsNullOrWhiteSpace(projPath)
                ? InspectProjectRestoreAssets(projPath)
                : RestoreAssetsState.Unknown;

            var hasPackageRefs = !string.IsNullOrWhiteSpace(projPath) &&
                ((!string.IsNullOrWhiteSpace(sel.TargetFramework)
                    ? CsprojMetadataReader.Read(projPath, sel.TargetFramework).PackageReferences.Count > 0
                    : projectMetaByPath is not null &&
                      projectMetaByPath.TryGetValue(projPath, out var meta) &&
                      meta.PackageReferences.Count > 0));

            var matchingMsBuildDiags = diagnostics.Where(d =>
                d.Source == "MSBuildWorkspace" &&
                d.Severity >= ExtractionDiagnosticSeverity.Warning &&
                ((!string.IsNullOrWhiteSpace(projPath) && d.Message.Contains(projPath, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(projFileName) && d.Message.Contains(projFileName, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            if (syntaxFailure is not null)
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(new DegradedProjectInfo(sel.NormalizedName, "SYNTAX_ERROR", syntaxFailure.Message));
                continue;
            }

            // Check restore state before attributing RoslynCompiler errors (CS0234/CS0246 from missing NuGet refs) as COMPILE_ERROR.
            if (assetsState == RestoreAssetsState.Failed || (hasPackageRefs && assetsState == RestoreAssetsState.Missing))
            {
                degradedSet.Add(sel.NormalizedName);
                var msg = assetsState == RestoreAssetsState.Failed
                    ? $"NuGet restore failed for '{sel.NormalizedName}' (obj/project.assets.json contains restore errors)."
                    : $"NuGet restore required for '{sel.NormalizedName}': project declares PackageReference entries but obj/project.assets.json was not found.";
                diagnostics.Add(new ExtractionDiagnostic(ExtractionDiagnosticSeverity.Warning, msg, "MSBuildWorkspace"));
                degradedDetails.Add(new DegradedProjectInfo(sel.NormalizedName, "RESTORE_REQUIRED", msg));
                continue;
            }

            ExtractionDiagnostic? workspaceFailure = compilerFailure;
            if (workspaceFailure is null && matchingMsBuildDiags.Count > 0)
            {
                var compiledCleanly = compiledNames.Contains(sel.NormalizedName);
                foreach (var msbDiag in matchingMsBuildDiags)
                {
                    if (IsNuGetAuditDiagnostic(msbDiag.Message) ||
                        IsNonFatalNuGetWarningDiagnostic(msbDiag.Message, assetsState) ||
                        (compiledCleanly && (IsUnselectedTfmCompileTargetDiagnostic(msbDiag.Message) ||
                                             IsNonFatalBuildTaskDiagnostic(msbDiag.Message))))
                    {
                        nonFatalWorkspaceDiagnostics.Add(msbDiag);
                        continue;
                    }
                    workspaceFailure = msbDiag;
                    break;
                }
            }

            if (workspaceFailure is not null)
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(workspaceFailure.Source switch
                {
                    "RoslynCompiler" => new DegradedProjectInfo(sel.NormalizedName, "COMPILE_ERROR", workspaceFailure.Message),
                    _ => ParseDegradedProjectInfo(sel.NormalizedName, workspaceFailure.Message, projPath)
                });
                continue;
            }
        }

        var missingCount = 0;
        if (missingDeclaredProjects is { Count: > 0 })
        {
            foreach (var missingName in missingDeclaredProjects)
            {
                if (selectedNames.Contains(missingName)) continue;
                missingCount++;
                if (degradedSet.Add(missingName))
                {
                    degradedDetails.Add(new DegradedProjectInfo(
                        missingName,
                        "MISSING_PROJECT",
                        $"Project '{missingName}' declared in solution file was not found on disk."));
                }
            }
        }

        var selectedCsprojFileNames = selectedProjects
            .Select(s => string.IsNullOrWhiteSpace(s.Project.FilePath) ? null : Path.GetFileName(s.Project.FilePath))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Also catch general MSBuild workspace failures that did not match a specific loaded project name,
        // excluding unsupported non-C# companion projects (e.g. docker-compose.dcproj, .sqlproj, .esproj)
        // and diagnostics targeting excluded (e.g. test) .csproj files.
        var hasUnattributedFailure = degradedSet.Count == 0 && diagnostics.Any(d =>
            d.Source == "MSBuildWorkspace" &&
            d.Severity >= ExtractionDiagnosticSeverity.Warning &&
            !nonFatalWorkspaceDiagnostics.Contains(d) &&
            !IsNuGetAuditDiagnostic(d.Message) &&
            !IsUnsupportedNonLanguageProjectDiagnostic(d.Message) &&
            !IsUnselectedTfmCompileTargetDiagnostic(d.Message) &&
            !IsNonFatalBuildTaskDiagnostic(d.Message) &&
            !ReferencesExcludedCsproj(d.Message, selectedCsprojFileNames));

        var expected = selectedProjects.Count + missingCount;
        var degradedCount = degradedSet.Count;
        var loadedClean = Math.Max(0, compiledProjects.Count - degradedSet.Count(compiledNames.Contains));
        var isDegraded = degradedCount > 0 || loadedClean < expected || hasUnattributedFailure;
        var degradedList = degradedSet.Count > 0 ? degradedSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() : null;

        string? note = null;
        if (isDegraded)
        {
            if (degradedList is { Count: > 0 })
            {
                var allCompileOrSyntax = degradedDetails.Count > 0 &&
                                         degradedDetails.All(d => d.ErrorCode is "SYNTAX_ERROR" or "COMPILE_ERROR");
                var hasRestoreOrMissingRef = degradedDetails.Any(d =>
                    d.ErrorCode is "RESTORE_REQUIRED" or "MISSING_ASSEMBLY" or "NETSDK1004" or "NETSDK1064" ||
                    (d.ErrorCode is not null && d.ErrorCode.StartsWith("NU11", StringComparison.OrdinalIgnoreCase)));
                note = allCompileOrSyntax
                    ? $"{degradedList.Count} of {expected} project(s) had C# syntax/compile errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Fix the compilation errors shown in diagnostics."
                    : hasRestoreOrMissingRef
                        ? $"{degradedList.Count} of {expected} project(s) had MSBuild load failures ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Run 'dotnet restore' to resolve missing packages."
                        : $"{degradedList.Count} of {expected} project(s) had MSBuild load/evaluation errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Inspect the MSBuild diagnostics and fix project evaluation errors.";
            }
            else
            {
                note = "MSBuild reported workspace load warnings; type and edge counts may be incomplete.";
            }
        }

        return new GraphLoadStatus(
            Backend: "roslyn",
            ProjectsExpected: expected,
            ProjectsLoaded: loadedClean,
            ProjectsDegraded: degradedCount,
            Degraded: isDegraded,
            Approximate: false,
            Note: note,
            DegradedProjects: degradedList,
            DegradedDetails: degradedDetails.Count > 0 ? degradedDetails : null,
            RazorComponentCount: razorComponentCount > 0 ? razorComponentCount : null);
    }

    private static List<ExtractionDiagnostic> MergeIncrementalDiagnostics(
        IReadOnlyList<ExtractionDiagnostic> previousDiagnostics,
        HashSet<string> dirtyProjectNames,
        List<ExtractionDiagnostic> dirtyDiagnostics)
    {
        var merged = new List<ExtractionDiagnostic>(previousDiagnostics.Count + dirtyDiagnostics.Count);
        foreach (var diag in previousDiagnostics)
        {
            if (diag.Source is "IncrementalExtraction" or "IncrementalRoslynDocumentUpdate")
            {
                continue;
            }
            if ((diag.Source is "RoslynSyntax" or "RoslynCompiler") &&
                dirtyProjectNames.Any(p => diag.Message.StartsWith($"[{p}]", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            merged.Add(diag);
        }
        merged.AddRange(dirtyDiagnostics);
        return merged;
    }

    private static GraphLoadStatus BuildIncrementalLoadStatus(
        GraphLoadStatus? previousStatus,
        IReadOnlyList<SelectedProject> dirtyProjects,
        IReadOnlyList<CompiledProject> compiledDirty,
        List<ExtractionDiagnostic> dirtyDiagnostics,
        IReadOnlyList<ModelProjectInfo> allProjects,
        Dictionary<string, CsprojMetadata>? projectMetaByPath)
    {
        var dirtyNames = dirtyProjects.Select(p => p.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var compiledDirtyNames = compiledDirty.Select(c => c.Selected.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allProjectNames = allProjects.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var degradedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var degradedDetailsByProj = new Dictionary<string, DegradedProjectInfo>(StringComparer.OrdinalIgnoreCase);

        // Preserve degradation state for unaffected projects, and preserve non-compile MSBuild errors on dirty projects.
        if (previousStatus?.DegradedDetails is { Count: > 0 } prevDetails)
        {
            foreach (var detail in prevDetails)
            {
                var isCompileOnly = detail.ErrorCode is "SYNTAX_ERROR" or "COMPILE_ERROR" or "COMPILATION_FAILED";
                if (!dirtyNames.Contains(detail.Project) || !isCompileOnly)
                {
                    degradedSet.Add(detail.Project);
                    degradedDetailsByProj[detail.Project] = detail;
                }
            }
        }
        if (previousStatus?.DegradedProjects is { Count: > 0 } prevProjs)
        {
            foreach (var p in prevProjs)
            {
                if (!dirtyNames.Contains(p))
                {
                    degradedSet.Add(p);
                }
            }
        }

        // Re-evaluate compile/syntax health for every recompiled dirty project.
        foreach (var sel in dirtyProjects)
        {
            if (!compiledDirtyNames.Contains(sel.NormalizedName))
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetailsByProj[sel.NormalizedName] = new DegradedProjectInfo(
                    sel.NormalizedName, "COMPILATION_FAILED", $"Could not obtain Roslyn compilation for '{sel.NormalizedName}'.");
                continue;
            }

            var compilerFailure = dirtyDiagnostics.FirstOrDefault(d =>
                (d.Source is "RoslynSyntax" or "RoslynCompiler") &&
                d.Severity >= ExtractionDiagnosticSeverity.Error &&
                d.Message.StartsWith($"[{sel.NormalizedName}]", StringComparison.OrdinalIgnoreCase));

            if (compilerFailure is not null)
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetailsByProj[sel.NormalizedName] = new DegradedProjectInfo(
                    sel.NormalizedName,
                    compilerFailure.Source == "RoslynSyntax" ? "SYNTAX_ERROR" : "COMPILE_ERROR",
                    compilerFailure.Message);
            }
        }

        var expected = Math.Max(previousStatus?.ProjectsExpected ?? allProjects.Count, allProjects.Count);
        var degradedCount = degradedSet.Count;
        var loadedClean = Math.Max(0, allProjects.Count - degradedSet.Count(allProjectNames.Contains));
        var isDegraded = degradedCount > 0 || loadedClean < expected;
        var degradedList = degradedSet.Count > 0 ? degradedSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() : null;
        var degradedDetails = degradedDetailsByProj.Values
            .OrderBy(d => d.Project, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? note = null;
        if (isDegraded)
        {
            if (degradedList is { Count: > 0 })
            {
                var allCompileOrSyntax = degradedDetails.Count > 0 &&
                                         degradedDetails.All(d => d.ErrorCode is "SYNTAX_ERROR" or "COMPILE_ERROR");
                var hasRestoreOrMissingRef = degradedDetails.Any(d =>
                    d.ErrorCode is "RESTORE_REQUIRED" or "MISSING_ASSEMBLY" or "NETSDK1004" or "NETSDK1064" ||
                    (d.ErrorCode is not null && d.ErrorCode.StartsWith("NU11", StringComparison.OrdinalIgnoreCase)));
                note = allCompileOrSyntax
                    ? $"{degradedList.Count} of {expected} project(s) had C# syntax/compile errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Fix the compilation errors shown in diagnostics."
                    : hasRestoreOrMissingRef
                        ? $"{degradedList.Count} of {expected} project(s) had MSBuild load failures ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Run 'dotnet restore' to resolve missing packages."
                        : $"{degradedList.Count} of {expected} project(s) had MSBuild load/evaluation errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Inspect the MSBuild diagnostics and fix project evaluation errors.";
            }
            else
            {
                note = previousStatus?.Note ?? "MSBuild reported workspace load warnings; type and edge counts may be incomplete.";
            }
        }

        return new GraphLoadStatus(
            Backend: "roslyn",
            ProjectsExpected: expected,
            ProjectsLoaded: loadedClean,
            ProjectsDegraded: degradedCount,
            Degraded: isDegraded,
            Approximate: false,
            Note: note,
            DegradedProjects: degradedList,
            DegradedDetails: degradedDetails.Count > 0 ? degradedDetails : null,
            RazorComponentCount: previousStatus?.RazorComponentCount);
    }

    private static List<string> FindMissingDeclaredSolutionProjects(string resolvedTarget, ExtractionOptions options)
    {
        var missing = new List<string>();
        if (!File.Exists(resolvedTarget)) return missing;

        var ext = Path.GetExtension(resolvedTarget);
        var baseDir = Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
        var declaredPaths = new List<string>();

        try
        {
            if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                var doc = XDocument.Load(resolvedTarget);
                declaredPaths.AddRange(doc.Descendants()
                    .Where(e => e.Name.LocalName.Equals("Project", StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.Attribute("Path")?.Value)
                    .Where(p => !string.IsNullOrWhiteSpace(p) && p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    .Cast<string>());
            }
            else if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
            {
                var content = File.ReadAllText(resolvedTarget);
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                    content, @"Project\(""[^""]+""\)\s*=\s*""[^""]+""\s*,\s*""([^""]+\.csproj)"""))
                {
                    declaredPaths.Add(m.Groups[1].Value);
                }
            }
        }
        catch
        {
            return missing;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in declaredPaths)
        {
            var full = Path.GetFullPath(Path.Combine(baseDir, rawPath.Replace('\\', Path.DirectorySeparatorChar)));
            if (File.Exists(full)) continue;
            var name = Path.GetFileNameWithoutExtension(full);
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!options.IncludeTestProjects &&
                (CsprojMetadataReader.IsTestProjectName(name) ||
                 CsprojMetadataReader.IsTestSupportProjectName(name) ||
                 CsprojMetadataReader.IsAuxiliaryProject(name, full, baseDir)))
            {
                continue;
            }
            if (seen.Add(name))
            {
                missing.Add(name);
            }
        }

        return missing;
    }

    private static bool TryFindMissingUnconditionalImportOrMalformedXml(string csprojPath, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (!File.Exists(csprojPath)) return false;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ScanMsBuildFileForErrors(csprojPath, csprojPath, visited, depth: 0, out errorMessage))
        {
            return true;
        }

        // Also check automatic upward-imported Directory.Build.props / Directory.Build.targets
        // (MSBuildWorkspace can silently swallow MSB4019/MSB4024 failures originating from ancestor props/targets).
        var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
        var foundProps = false;
        var foundTargets = false;
        while (!string.IsNullOrWhiteSpace(dir) && (!foundProps || !foundTargets))
        {
            if (!foundProps)
            {
                var propsPath = Path.Combine(dir, "Directory.Build.props");
                if (File.Exists(propsPath))
                {
                    foundProps = true;
                    if (ScanMsBuildFileForErrors(propsPath, csprojPath, visited, depth: 0, out errorMessage))
                    {
                        return true;
                    }
                }
            }
            if (!foundTargets)
            {
                var targetsPath = Path.Combine(dir, "Directory.Build.targets");
                if (File.Exists(targetsPath))
                {
                    foundTargets = true;
                    if (ScanMsBuildFileForErrors(targetsPath, csprojPath, visited, depth: 0, out errorMessage))
                    {
                        return true;
                    }
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return false;
    }

    private static bool ScanMsBuildFileForErrors(
        string msbuildFilePath,
        string owningCsprojPath,
        HashSet<string> visited,
        int depth,
        out string errorMessage)
    {
        errorMessage = string.Empty;
        var fullFile = Path.GetFullPath(msbuildFilePath);
        if (depth > 5 || !visited.Add(fullFile) || !File.Exists(fullFile))
        {
            return false;
        }

        System.Xml.Linq.XDocument doc;
        try
        {
            doc = System.Xml.Linq.XDocument.Load(fullFile);
        }
        catch (System.Xml.XmlException ex)
        {
            errorMessage = $"MSB4024: The imported project file \"{fullFile}\" could not be loaded. {ex.Message} [{owningCsprojPath}]";
            return true;
        }
        catch
        {
            return false;
        }

        if (doc.Root is null) return false;
        var fileDir = Path.GetDirectoryName(fullFile) ?? string.Empty;
        foreach (var imp in doc.Root.Descendants().Where(e => e.Name.LocalName == "Import"))
        {
            if (imp.Attribute("Condition") is not null || imp.Attribute("Sdk") is not null)
            {
                continue;
            }
            var projAttr = imp.Attribute("Project")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(projAttr) ||
                projAttr.Contains('$', StringComparison.Ordinal) ||
                projAttr.Contains('*', StringComparison.Ordinal))
            {
                continue;
            }
            var normProjAttr = projAttr.Replace('\\', Path.DirectorySeparatorChar);
            var resolved = Path.IsPathRooted(normProjAttr)
                ? normProjAttr
                : Path.GetFullPath(Path.Combine(fileDir, normProjAttr));
            if (!File.Exists(resolved))
            {
                errorMessage = $"MSB4019: The imported project \"{resolved}\" was not found. Confirm that the expression in the Import declaration is correct, and that the file exists on disk. [{owningCsprojPath}]";
                return true;
            }
            if (ScanMsBuildFileForErrors(resolved, owningCsprojPath, visited, depth + 1, out errorMessage))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnselectedTfmCompileTargetDiagnostic(string message) =>
        message.Contains("does not contain 'Compile' target", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("does not contain \"Compile\" target", StringComparison.OrdinalIgnoreCase);

    private static bool ReferencesExcludedCsproj(string message, HashSet<string> selectedCsprojFileNames)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(message, @"[^/\\""'\s\[\]]+\.csproj\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (matches.Count == 0)
        {
            return false;
        }
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            if (selectedCsprojFileNames.Contains(m.Value))
            {
                return false;
            }
        }
        return true;
    }

    private enum RestoreAssetsState { Unknown, Healthy, HealthyWithWarningsOnly, Missing, Failed }

    private static bool IsNonFatalBuildTaskDiagnostic(string message) =>
        message.Contains("Unable to locate repository", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Microsoft.SourceLink", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("SourceLink", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Nerdbank.GitVersioning", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Shallow clone lacks the objects", StringComparison.OrdinalIgnoreCase);

    private static bool IsNonFatalNuGetWarningDiagnostic(string message, RestoreAssetsState assetsState)
    {
        var codeMatch = System.Text.RegularExpressions.Regex.Match(message, @"\b((?:MSB|NU|CS|NETSDK|RZ)\d{4})\b");
        if (codeMatch.Success)
        {
            var code = codeMatch.Groups[1].Value;
            // Known non-fatal NuGet restore warnings that MSBuildWorkspace surfaces as WorkspaceDiagnosticKind.Failure
            if (code is "NU1510" or "NU1603" or "NU1605" or "NU1701" or "NU1901" or "NU1902" or "NU1903" or "NU1904")
            {
                return true;
            }
            // Any explicit MSBuild/SDK/compiler/NuGet error code is a genuine failure
            return false;
        }

        // Localized MSBuildWorkspace failure messages for NuGet warnings (e.g. Russian NU1510 without code in text)
        // have a valid obj/project.assets.json containing only Warning logs and zero Error logs.
        if (assetsState == RestoreAssetsState.HealthyWithWarningsOnly &&
            !LooksLikeXmlOrProjectFileError(message))
        {
            return true;
        }

        return false;
    }

    private static bool LooksLikeXmlOrProjectFileError(string message) =>
        message.Contains("start tag", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("end tag", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("XmlException", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("cannot begin with", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("unexpected end of file", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("could not be loaded", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("referenced project", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("imported project", StringComparison.OrdinalIgnoreCase);

    private static RestoreAssetsState InspectProjectRestoreAssets(string projectFilePath)
    {
        try
        {
            var assetsPath = ResolveProjectAssetsPath(projectFilePath);
            if (assetsPath is null || !File.Exists(assetsPath))
            {
                return RestoreAssetsState.Missing;
            }
            var content = File.ReadAllText(assetsPath);
            if (content.Contains("\"level\": \"Error\"", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"code\": \"NU11", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"code\": \"NU13", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"code\": \"NU1605\"", StringComparison.OrdinalIgnoreCase) && content.Contains("\"level\": \"Error\"", StringComparison.OrdinalIgnoreCase))
            {
                return RestoreAssetsState.Failed;
            }
            if (content.Contains("\"level\": \"Warning\"", StringComparison.OrdinalIgnoreCase))
            {
                return RestoreAssetsState.HealthyWithWarningsOnly;
            }
            return RestoreAssetsState.Healthy;
        }
        catch
        {
            return RestoreAssetsState.Unknown;
        }
    }

    private static string? ResolveProjectAssetsPath(string projectFilePath)
    {
        var fullProjPath = Path.GetFullPath(projectFilePath);
        var projDir = Path.GetDirectoryName(fullProjPath);
        if (string.IsNullOrWhiteSpace(projDir)) return null;

        var standard = Path.Combine(projDir, "obj", "project.assets.json");
        if (File.Exists(standard))
        {
            return standard;
        }

        var projName = Path.GetFileNameWithoutExtension(fullProjPath);

        // Check custom BaseIntermediateOutputPath / ArtifactsPath / UseArtifactsOutput in .csproj and ancestor Directory.Build.props
        var propsToCheck = new List<string> { fullProjPath };
        propsToCheck.AddRange(CsprojMetadataReader.FindAncestorDirectoryBuildProps(projDir));
        foreach (var propsFile in propsToCheck)
        {
            try
            {
                var doc = System.Xml.Linq.XDocument.Load(propsFile);
                var propsDir = Path.GetDirectoryName(propsFile) ?? projDir;

                foreach (var el in doc.Descendants())
                {
                    var local = el.Name.LocalName;
                    var val = el.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(val)) continue;

                    if (local.Equals("BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains('$', StringComparison.Ordinal))
                    {
                        var rel = val.Replace('\\', Path.DirectorySeparatorChar);
                        var baseInterm = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(propsDir, rel));
                        var candidate = Path.Combine(baseInterm, "project.assets.json");
                        if (File.Exists(candidate)) return candidate;
                    }
                    else if (local.Equals("ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                    {
                        var expanded = val.Replace("$(MSBuildThisFileDirectory)", propsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                          .Replace('\\', Path.DirectorySeparatorChar);
                        if (!expanded.Contains('$', StringComparison.Ordinal))
                        {
                            var artRoot = Path.IsPathRooted(expanded) ? expanded : Path.GetFullPath(Path.Combine(propsDir, expanded));
                            var candidate = Path.Combine(artRoot, "obj", projName, "project.assets.json");
                            if (File.Exists(candidate)) return candidate;
                        }
                    }
                    else if (local.Equals("UseArtifactsOutput", StringComparison.OrdinalIgnoreCase) &&
                             val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        var candidate = Path.Combine(propsDir, "artifacts", "obj", projName, "project.assets.json");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            catch
            {
                // Ignore unreadable XML
            }
        }

        // Also walk ancestor directories up to 8 levels for standard .NET 8+ artifacts/obj/<ProjectName>/project.assets.json
        var cur = projDir;
        for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            var candidate = Path.Combine(cur, "artifacts", "obj", projName, "project.assets.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            cur = Path.GetDirectoryName(cur);
        }

        return null;
    }

    private static DegradedProjectInfo ParseDegradedProjectInfo(string projectName, string message, string? projectFilePath = null)
    {
        var firstLine = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? message;
        if (firstLine.Length > 240)
        {
            firstLine = firstLine[..237] + "...";
        }

        string? errorCode = null;
        var match = System.Text.RegularExpressions.Regex.Match(message, @"\b((?:MSB|NU|CS|NETSDK|RZ)\d{4})\b");
        if (match.Success)
        {
            errorCode = match.Groups[1].Value;
        }
        else if (LooksLikeXmlOrProjectFileError(message))
        {
            errorCode = "MSB4025";
        }
        else if (message.Contains("project.assets.json", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("restore", StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "RESTORE_REQUIRED";
        }
        else if (!string.IsNullOrWhiteSpace(projectFilePath) &&
                 InspectProjectRestoreAssets(projectFilePath) is RestoreAssetsState.Missing or RestoreAssetsState.Failed)
        {
            errorCode = "RESTORE_REQUIRED";
        }

        return new DegradedProjectInfo(projectName, errorCode, firstLine);
    }

    private static async Task<List<CompiledProject>> CompileAndCollectSymbolsAsync(
        List<SelectedProject> selectedProjects,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        CancellationToken cancellationToken)
    {
        var result = new List<CompiledProject>();

        foreach (var item in selectedProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compilation = await item.Project.GetCompilationAsync(cancellationToken);
            if (compilation is null)
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Warning,
                    $"Could not obtain Roslyn compilation for project '{item.NormalizedName}'.",
                    item.NormalizedName));
                continue;
            }

            // Record C# parse & semantic compile errors so uncompilable projects are never silently reported as healthy
            var syntaxErrorsRecorded = 0;
            var syntaxErrorsTotal = 0;
            foreach (var parseDiag in compilation.GetParseDiagnostics(cancellationToken))
            {
                if (parseDiag.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }
                if (!options.IncludeGeneratedCode &&
                    parseDiag.Location.SourceTree is { } errTree &&
                    GeneratedCodeClassifier.IsGeneratedSyntaxTree(errTree))
                {
                    continue;
                }
                syntaxErrorsTotal++;
                if (syntaxErrorsRecorded >= 15)
                {
                    continue;
                }

                var span = parseDiag.Location.GetLineSpan();
                var locPart = span.IsValid && !string.IsNullOrWhiteSpace(span.Path)
                    ? $" at {Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}"
                    : string.Empty;
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Error,
                    $"[{item.NormalizedName}] {parseDiag.Id}: {parseDiag.GetMessage()}{locPart}",
                    "RoslynSyntax"));
                syntaxErrorsRecorded++;
            }
            if (syntaxErrorsTotal > syntaxErrorsRecorded)
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Error,
                    $"[{item.NormalizedName}] ... ({syntaxErrorsTotal - syntaxErrorsRecorded} additional syntax error(s) omitted; total {syntaxErrorsTotal} in project)",
                    "RoslynSyntax"));
            }

            if (syntaxErrorsTotal == 0)
            {
                var compileErrorsRecorded = 0;
                var compileErrorsTotal = 0;
                foreach (var compDiag in compilation.GetDeclarationDiagnostics(cancellationToken)
                             .Concat(compilation.GetMethodBodyDiagnostics(cancellationToken)))
                {
                    if (compDiag.Severity != DiagnosticSeverity.Error ||
                        compDiag.IsWarningAsError ||
                        !compDiag.Location.IsInSource ||
                        !compDiag.Id.StartsWith("CS", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!options.IncludeGeneratedCode &&
                        compDiag.Location.SourceTree is { } errTree &&
                        GeneratedCodeClassifier.IsGeneratedSyntaxTree(errTree))
                    {
                        continue;
                    }
                    var msg = compDiag.GetMessage();
                    // Ignore WPF/XAML design-time missing InitializeComponent when obj/*.g.cs is absent
                    if (compDiag.Id == "CS0103" && msg.Contains("InitializeComponent", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    compileErrorsTotal++;
                    if (compileErrorsRecorded >= 15)
                    {
                        continue;
                    }

                    var span = compDiag.Location.GetLineSpan();
                    var locPart = span.IsValid && !string.IsNullOrWhiteSpace(span.Path)
                        ? $" at {Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}"
                        : string.Empty;
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Error,
                        $"[{item.NormalizedName}] {compDiag.Id}: {msg}{locPart}",
                        "RoslynCompiler"));
                    compileErrorsRecorded++;
                }
                if (compileErrorsTotal > compileErrorsRecorded)
                {
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Error,
                        $"[{item.NormalizedName}] ... ({compileErrorsTotal - compileErrorsRecorded} additional compiler error(s) omitted; total {compileErrorsTotal} in project)",
                        "RoslynCompiler"));
                }
            }

            var types = CollectDeclaredTypes(compilation.Assembly.GlobalNamespace, options.IncludeGeneratedCode);
            var entryPointMethod = compilation.GetEntryPoint(cancellationToken);
            if (entryPointMethod?.ContainingType is { } entryPointType &&
                IsSynthesizedTopLevelProgram(entryPointType) &&
                entryPointType.DeclaringSyntaxReferences.Length > 0 &&
                !types.Contains(entryPointType, SymbolEqualityComparer.Default))
            {
                types.Add(entryPointType);
            }

            foreach (var type in types)
            {
                knownTypeIds.Add(GetCanonicalTypeNodeId(type, item.NormalizedName));
                if (options.IncludeMethods)
                {
                    foreach (var method in CollectProjectMethods(type, entryPointMethod))
                    {
                        var impl = SymbolDependencyExtractor.ResolveImplementation(method);
                        var isDelegateInvoke = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
                                               SymbolEqualityComparer.Default.Equals(type.DelegateInvokeMethod, impl);
                        if (!options.IncludeGeneratedCode &&
                            !isDelegateInvoke &&
                            impl.DeclaringSyntaxReferences.Length > 0 &&
                            impl.DeclaringSyntaxReferences.All(r => GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree)) &&
                            !IsAuthoredRazorCodeMethod(impl))
                        {
                            continue;
                        }
                        knownMethodIds.Add(GetCanonicalMethodNodeId(impl, item.NormalizedName));
                    }

                    if (IsSynthesizedTopLevelProgram(type))
                    {
                        foreach (var (_, lfSymbol, _) in CollectTopLevelLocalFunctions(type, tree => compilation.GetSemanticModel(tree), options.IncludeGeneratedCode))
                        {
                            knownMethodIds.Add(GetCanonicalMethodNodeId(lfSymbol, item.NormalizedName));
                        }
                    }
                }
            }

            result.Add(new CompiledProject(item, compilation, types, entryPointMethod));
        }

        return result;
    }

    private static async Task<(int RazorComponentCount, int? AnalyzersLoadedCount, IReadOnlyList<string>? AvailableAnalyzerCategories)> ExtractGraphElementsAsync(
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
        // Pass 2a: Extract DI registrations, Minimal API handlers, XAML UI metadata, and Razor (.razor) components across ALL projects first
        // so cross-project handlers, XAML references, and Blazor components are registered in knownTypeIds before edge extraction.
        var semanticModelsByProject = new List<Func<SyntaxTree, SemanticModel>>(compiledProjects.Count);
        var allMinimalApiHandlers = new HashSet<string>(StringComparer.Ordinal);
        var allUiEntryPoints = new HashSet<string>(StringComparer.Ordinal);
        var allXamlClasses = new HashSet<string>(StringComparer.Ordinal);
        var allXamlTypeRefs = new List<(string FromTypeId, string ToTypeId, SourceLocation Location)>();
        var allXamlEventHandlers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var allRazorComponents = new List<RazorComponentInfo>();
        var allRazorComponentIds = new HashSet<string>(StringComparer.Ordinal);
        var razorAddedCountByProject = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var assemblyAttrReferencedTypes = new HashSet<string>(StringComparer.Ordinal);
        var assemblyAttrReferencedTypesByProject = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var assemblyAttrProjectsByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var minimalApiProjectsByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var allDiWiringServicesByRegistrar = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var (selected, compilation, _, _) in compiledProjects)
        {
            var projAttrSet = new HashSet<string>(StringComparer.Ordinal);
            CollectAssemblyAttributeReferencedTypes(compilation, projAttrSet);
            assemblyAttrReferencedTypes.UnionWith(projAttrSet);
            if (projAttrSet.Count > 0)
            {
                assemblyAttrReferencedTypesByProject[selected.NormalizedName] = projAttrSet;
                foreach (var target in projAttrSet)
                {
                    if (!assemblyAttrProjectsByTarget.TryGetValue(target, out var projs))
                    {
                        projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        assemblyAttrProjectsByTarget[target] = projs;
                    }
                    projs.Add(selected.NormalizedName);
                }
            }
        }

        foreach (var (selected, compilation, _, _) in compiledProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var semanticModels = new Dictionary<SyntaxTree, SemanticModel>();
            SemanticModel GetSemanticModel(SyntaxTree tree)
            {
                if (!semanticModels.TryGetValue(tree, out var sm))
                {
                    sm = compilation.GetSemanticModel(tree);
                    semanticModels[tree] = sm;
                }
                return sm;
            }

            semanticModelsByProject.Add(GetSemanticModel);
            var (projDiRegs, minimalApiHandlers, wiringByRegistrar) = DiRegistrationExtractor.Extract(
                compilation, selected.NormalizedName, rootDir, GetSemanticModel, options.IncludeGeneratedCode);
            diRegistrations.AddRange(projDiRegs);
            allMinimalApiHandlers.UnionWith(minimalApiHandlers);
            foreach (var h in minimalApiHandlers)
            {
                if (!minimalApiProjectsByTarget.TryGetValue(h, out var projs))
                {
                    projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    minimalApiProjectsByTarget[h] = projs;
                }
                projs.Add(selected.NormalizedName);
            }
            foreach (var (regId, svcSet) in wiringByRegistrar)
            {
                if (!allDiWiringServicesByRegistrar.TryGetValue(regId, out var combined))
                {
                    combined = new HashSet<string>(StringComparer.Ordinal);
                    allDiWiringServicesByRegistrar[regId] = combined;
                }
                combined.UnionWith(svcSet);
            }

            var xamlScan = XamlMetadataScanner.ScanProjectDirectory(selected.Project.FilePath, rootDir, selected.NormalizedName);
            allUiEntryPoints.UnionWith(xamlScan.UiEntryPointTypeIds);
            allXamlClasses.UnionWith(xamlScan.XamlClassTypeIds);
            allXamlTypeRefs.AddRange(xamlScan.TypeReferences);
            foreach (var (xamlTypeId, handlers) in xamlScan.EventHandlerNamesByTypeId)
            {
                if (!allXamlEventHandlers.TryGetValue(xamlTypeId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    allXamlEventHandlers[xamlTypeId] = set;
                }
                set.UnionWith(handlers);
            }

            var meta = selected.Project.FilePath is not null && projectMetaByPath.TryGetValue(selected.Project.FilePath, out var pm)
                ? pm
                : null;
            var outputKind = compilation.Options.OutputKind.ToString();
            var projectGlobalUsings = CollectProjectGlobalUsings(compilation);
            var razorScan = RazorMetadataScanner.ScanProjectDirectory(
                selected.Project.FilePath, selected.NormalizedName, meta?.RootNamespace, outputKind, rootDir, projectGlobalUsings);
            foreach (var comp in razorScan.Components)
            {
                allRazorComponents.Add(comp);
                allRazorComponentIds.Add(comp.TypeId);
                if (comp.IsEntryPoint)
                {
                    allUiEntryPoints.Add(comp.TypeId);
                }

                if (knownTypeIds.Add(comp.TypeId))
                {
                    razorAddedCountByProject[selected.NormalizedName] =
                        razorAddedCountByProject.GetValueOrDefault(selected.NormalizedName) + 1;
                }
            }
        }

        foreach (var (fromId, toId, loc) in allXamlTypeRefs)
        {
            if ((knownTypeIds.Contains(fromId) || fromId.StartsWith("project:", StringComparison.Ordinal)) &&
                knownTypeIds.Contains(toId) &&
                !string.Equals(fromId, toId, StringComparison.Ordinal))
            {
                SymbolDependencyExtractor.AddEdge(edgeAggregator, fromId, toId, DependencyKind.TypeReference, loc);
            }
        }

        var emittedRoslynTypeIds = new HashSet<string>(StringComparer.Ordinal);
        var distinctAnalyzerTypes = new HashSet<Type>();
        var distinctAnalyzerCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pre-collect cross-type method/constructor calls made inside property/event bodies and field initializers
        // plus Roslyn method calls targeting .razor component methods (e.g. `_chatPanel.ScrollToBottomAsync()` from `.razor.cs`).
        var calledFromMemberBodyByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var razorMethodCallersFromRoslyn = new Dictionary<(string TargetTypeId, string MethodName), HashSet<string>>();

        var razorHybridTypeSymbols = new Dictionary<string, (INamedTypeSymbol Type, Func<SyntaxTree, SemanticModel> GetModel)>(StringComparer.Ordinal);
        var loadedProjectNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var compiledNameByFullPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Seed with preserved unaffected projects during incremental updates so direct <ProjectReference>
        // edges to unchanged projects are never dropped as transitive.
        foreach (var preservedProj in projectInfos)
        {
            if (string.IsNullOrWhiteSpace(preservedProj.Name)) continue;
            loadedProjectNameMap[preservedProj.Name] = preservedProj.Name;
            if (!string.IsNullOrWhiteSpace(preservedProj.FilePath))
            {
                try
                {
                    var fullPreserved = Path.IsPathRooted(preservedProj.FilePath)
                        ? Path.GetFullPath(preservedProj.FilePath)
                        : Path.GetFullPath(Path.Combine(rootDir, preservedProj.FilePath));
                    compiledNameByFullPath[fullPreserved] = preservedProj.Name;
                }
                catch
                {
                    // Ignore malformed path
                }
            }
        }
        var compiledNameByProjectId = compiledProjects.ToDictionary(c => c.Selected.Project.Id, c => c.Selected.NormalizedName);
        foreach (var c in compiledProjects)
        {
            loadedProjectNameMap[c.Selected.NormalizedName] = c.Selected.NormalizedName;
            if (!string.IsNullOrWhiteSpace(c.Selected.Project.FilePath))
            {
                compiledNameByFullPath[Path.GetFullPath(c.Selected.Project.FilePath)] = c.Selected.NormalizedName;
            }
        }

        var projectsByRawType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var projectNameByAssemblyName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (extraAssemblyNameMap is not null)
        {
            foreach (var (asmName, projName) in extraAssemblyNameMap)
            {
                if (!string.IsNullOrWhiteSpace(asmName) && !string.IsNullOrWhiteSpace(projName))
                {
                    projectNameByAssemblyName.TryAdd(asmName, projName);
                }
            }
        }

        // Seed preserved projects' custom <AssemblyName> -> ProjectName mappings so cross-project edges
        // to colliding types in unchanged projects resolve accurately during warm/cold incremental updates.
        foreach (var preservedProj in projectInfos)
        {
            if (string.IsNullOrWhiteSpace(preservedProj.Name)) continue;
            projectNameByAssemblyName.TryAdd(preservedProj.Name, preservedProj.Name);
            if (!string.IsNullOrWhiteSpace(preservedProj.FilePath))
            {
                try
                {
                    var fullPreserved = Path.IsPathRooted(preservedProj.FilePath)
                        ? Path.GetFullPath(preservedProj.FilePath)
                        : Path.GetFullPath(Path.Combine(rootDir, preservedProj.FilePath));
                    CsprojMetadata? preservedMeta = null;
                    if (!projectMetaByPath.TryGetValue(fullPreserved, out preservedMeta) && File.Exists(fullPreserved))
                    {
                        preservedMeta = CsprojMetadataReader.Read(fullPreserved, preservedProj.TargetFramework);
                    }
                    if (!string.IsNullOrWhiteSpace(preservedMeta?.AssemblyName))
                    {
                        projectNameByAssemblyName.TryAdd(preservedMeta.AssemblyName, preservedProj.Name);
                    }
                }
                catch
                {
                    // Ignore malformed path
                }
            }
        }

        // Include preserved type nodes from unchanged projects during incremental updates so colliding
        // type/method IDs retain their {ProjectName}:: disambiguation prefix across warm edits.
        foreach (var preserved in nodes)
        {
            if (preserved.Kind != NodeKind.Type || string.IsNullOrWhiteSpace(preserved.ProjectName))
            {
                continue;
            }
            projectNameByAssemblyName.TryAdd(preserved.ProjectName, preserved.ProjectName);
            var sepIdx = preserved.Id.IndexOf("::", StringComparison.Ordinal);
            var rawId = sepIdx >= 0 ? preserved.Id[(sepIdx + 2)..] : preserved.Id;
            if (!projectsByRawType.TryGetValue(rawId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                projectsByRawType[rawId] = set;
            }
            set.Add(preserved.ProjectName);
        }

        foreach (var (sel, comp, projTypes, _) in compiledProjects)
        {
            if (!string.IsNullOrWhiteSpace(comp.AssemblyName))
            {
                projectNameByAssemblyName.TryAdd(comp.AssemblyName, sel.NormalizedName);
            }
            foreach (var t in projTypes)
            {
                var rawId = GetCanonicalTypeNodeId(t, sel.NormalizedName);
                if (!projectsByRawType.TryGetValue(rawId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    projectsByRawType[rawId] = set;
                }
                set.Add(sel.NormalizedName);
            }
        }

        var collidingTypeIds = projectsByRawType
            .Where(kv => kv.Value.Count > 1)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (collidingTypeIds.Count > 0)
        {
            foreach (var rawId in collidingTypeIds)
            {
                knownTypeIds.Remove(rawId);
                foreach (var pName in projectsByRawType[rawId])
                {
                    knownTypeIds.Add($"{pName}::{rawId}");
                }
            }

            if (options.IncludeMethods)
            {
                foreach (var (sel, _, projTypes, epMethod) in compiledProjects)
                {
                    foreach (var t in projTypes)
                    {
                        var rawTypeId = GetCanonicalTypeNodeId(t, sel.NormalizedName);
                        if (!collidingTypeIds.Contains(rawTypeId))
                        {
                            continue;
                        }
                        foreach (var m in CollectProjectMethods(t, epMethod))
                        {
                            var impl = SymbolDependencyExtractor.ResolveImplementation(m);
                            var rawMethodId = GetCanonicalMethodNodeId(impl, sel.NormalizedName);
                            knownMethodIds.Remove(rawMethodId);
                            knownMethodIds.Add($"{sel.NormalizedName}::{rawMethodId}");
                        }
                    }
                }
            }
        }

        if (options.IncludeMethods)
        {
            for (var idx = 0; idx < compiledProjects.Count; idx++)
            {
                var (selected, _, types, _) = compiledProjects[idx];
                var getSemanticModel = semanticModelsByProject[idx];
                foreach (var type in types)
                {
                    var rawCallerTypeId = GetCanonicalTypeNodeId(type, selected.NormalizedName);
                    var callerTypeId = collidingTypeIds.Contains(rawCallerTypeId)
                        ? $"{selected.NormalizedName}::{rawCallerTypeId}"
                        : rawCallerTypeId;
                    var calledIds = SymbolDependencyExtractor.CollectMethodsCalledFromPropertiesAndInitializers(
                        type, knownMethodIds, getSemanticModel, collidingTypeIds, projectNameByAssemblyName);
                    foreach (var targetMethodId in calledIds)
                    {
                        if (!calledFromMemberBodyByTarget.TryGetValue(targetMethodId, out var callers))
                        {
                            callers = new HashSet<string>(StringComparer.Ordinal);
                            calledFromMemberBodyByTarget[targetMethodId] = callers;
                        }
                        callers.Add(callerTypeId);
                    }

                    if (allRazorComponentIds.Count > 0)
                    {
                        CollectRoslynCallsToRazorComponents(type, callerTypeId, allRazorComponentIds, getSemanticModel, razorMethodCallersFromRoslyn);
                    }
                }
            }
        }

        var reusableLibraryProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pre-check once whether any in-solution type declares a user-defined conversion operator so
        // ExtractTypeBodyDependencies / WalkMethodBodyDependencies can skip expensive SemanticModel.GetConversion calls otherwise.
        var hasUserDefinedConversions = false;
        foreach (var (_, _, projTypes, _) in compiledProjects)
        {
            foreach (var t in projTypes)
            {
                foreach (var m in t.GetMembers())
                {
                    if (m is IMethodSymbol { MethodKind: MethodKind.Conversion })
                    {
                        hasUserDefinedConversions = true;
                        break;
                    }
                }
                if (hasUserDefinedConversions) break;
            }
            if (hasUserDefinedConversions) break;
        }

        // Pass 2b: Extract project nodes, analyzer diagnostics, types, methods, and dependencies
        for (var idx = 0; idx < compiledProjects.Count; idx++)
        {
            var (selected, compilation, types, entryPointMethod) = compiledProjects[idx];
            var getSemanticModel = semanticModelsByProject[idx];
            cancellationToken.ThrowIfCancellationRequested();
            var project = selected.Project;
            var projectName = selected.NormalizedName;
            var outputKind = compilation.Options.OutputKind.ToString();
            var isTestProject = directTestProjects.Contains(projectName);
            var isTestSupportProject = testSupportProjects.Contains(projectName);
            var baseMeta = project.FilePath is not null && projectMetaByPath.TryGetValue(project.FilePath, out var m)
                ? m
                : new CsprojMetadata(null, [], [], []);
            var meta = project.FilePath is not null && !string.IsNullOrWhiteSpace(selected.TargetFramework)
                ? CsprojMetadataReader.Read(project.FilePath, selected.TargetFramework)
                : baseMeta;

            // Collect direct <ProjectReference> declarations from the .csproj XML first so we can keep
            // circular references dropped by MSBuild AND exclude transitive references injected by MSBuild restore.
            var directXmlRefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projDirForRefs = project.FilePath is not null ? Path.GetDirectoryName(project.FilePath) : null;
            foreach (var relRef in meta.ProjectReferences)
            {
                string? canonicalRef = null;
                if (!string.IsNullOrWhiteSpace(projDirForRefs))
                {
                    try
                    {
                        var fullRefPath = Path.GetFullPath(Path.Combine(projDirForRefs, relRef.Replace('\\', Path.DirectorySeparatorChar)));
                        compiledNameByFullPath.TryGetValue(fullRefPath, out canonicalRef);
                    }
                    catch
                    {
                        // Ignore malformed relative path
                    }
                }
                if (canonicalRef is null)
                {
                    var rawRefName = Path.GetFileNameWithoutExtension(relRef.Replace('\\', '/'));
                    if (!string.IsNullOrWhiteSpace(rawRefName))
                    {
                        loadedProjectNameMap.TryGetValue(rawRefName, out canonicalRef);
                    }
                }
                if (!string.IsNullOrWhiteSpace(canonicalRef) &&
                    !string.Equals(canonicalRef, projectName, StringComparison.OrdinalIgnoreCase))
                {
                    directXmlRefNames.Add(canonicalRef);
                }
            }

            string ResolveProjectRefName(Project p)
            {
                if (compiledNameByProjectId.TryGetValue(p.Id, out var mappedById))
                {
                    return mappedById;
                }
                if (!string.IsNullOrWhiteSpace(p.FilePath) &&
                    compiledNameByFullPath.TryGetValue(Path.GetFullPath(p.FilePath), out var mappedByPath))
                {
                    return mappedByPath;
                }
                var refMeta = p.FilePath is not null && projectMetaByPath.TryGetValue(p.FilePath, out var rm) ? rm : null;
                var refTfm = CsprojMetadataReader.DetectProjectTargetFramework(p, refMeta);
                return CsprojMetadataReader.NormalizeProjectName(p.Name, refTfm);
            }

            var msbuildReferencedProjects = project.ProjectReferences
                .Select(r => project.Solution.GetProject(r.ProjectId))
                .Where(p => p is not null)
                .ToList();

            var transitiveByPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (project.FilePath is not null && projectMetaByPath.ContainsKey(project.FilePath))
            {
                foreach (var peer in msbuildReferencedProjects)
                {
                    foreach (var peerRef in peer!.ProjectReferences)
                    {
                        var peerTarget = peer.Solution.GetProject(peerRef.ProjectId);
                        if (peerTarget is not null)
                        {
                            transitiveByPeers.Add(ResolveProjectRefName(peerTarget));
                        }
                    }
                }
            }

            var projectRefNames = msbuildReferencedProjects
                .Select(p => ResolveProjectRefName(p!))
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

            var extraRazorTypes = razorAddedCountByProject.GetValueOrDefault(projectName);
            var relProjectPath = SymbolDependencyExtractor.MakeRelativePath(rootDir, project.FilePath ?? projectName);
            var isReusableLibrary = CsprojMetadataReader.IsReusableLibraryProject(projectName, relProjectPath, outputKind, meta);
            if (isReusableLibrary) reusableLibraryProjects.Add(projectName);

            projectInfos.Add(new ModelProjectInfo(
                projectName,
                relProjectPath,
                selected.TargetFramework ?? meta.TargetFramework,
                projectRefNames,
                meta.PackageReferences,
                types.Count + extraRazorTypes,
                project.Documents.Count()));

            var projMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MetadataKeys.OutputKind] = outputKind
            };
            if (isTestProject) projMetadata[MetadataKeys.IsTestProject] = "true";
            if (isTestSupportProject) projMetadata[MetadataKeys.IsTestSupportProject] = "true";
            if (isReusableLibrary) projMetadata[MetadataKeys.IsReusableLibrary] = "true";
            if (meta.PackAsTool) projMetadata[MetadataKeys.IsPackAsTool] = "true";
            if (options.ScanTestReferences && !options.IncludeTestProjects) projMetadata[MetadataKeys.TestReferencesScanned] = "true";

            nodes.Add(new CodeNode(
                Id: $"project:{projectName}",
                Name: projectName,
                FullName: projectName,
                Kind: NodeKind.Project,
                ProjectName: projectName,
                Location: new SourceLocation(relProjectPath, 1, 1),
                Metadata: projMetadata));

            foreach (var refName in projectRefNames)
            {
                SymbolDependencyExtractor.AddEdge(edgeAggregator, $"project:{projectName}", $"project:{refName}", DependencyKind.ProjectReference, null);
            }

            if (assemblyAttrReferencedTypesByProject.TryGetValue(projectName, out var projAsmAttrTargets))
            {
                foreach (var targetTypeId in projAsmAttrTargets)
                {
                    var resolvedTarget = knownTypeIds.Contains(targetTypeId)
                        ? targetTypeId
                        : (knownTypeIds.Contains($"{projectName}::{targetTypeId}") ? $"{projectName}::{targetTypeId}" : null);
                    if (resolvedTarget is not null)
                    {
                        SymbolDependencyExtractor.AddEdge(edgeAggregator, $"project:{projectName}", resolvedTarget, DependencyKind.Attribute, null);
                    }
                }
            }

            if (options.IncludeAnalyzerDiagnostics)
            {
                var (rawDiags, loadedTypes, availableCats) = await RoslynAnalyzerRunner.RunRawAsync(
                    project, compilation, projectName, rootDir, diagnostics, cancellationToken,
                    includeGenerated: options.IncludeGeneratedCode);
                distinctAnalyzerTypes.UnionWith(loadedTypes);
                distinctAnalyzerCategories.UnionWith(availableCats);
                rawAnalyzerDiagnostics?.AddRange(rawDiags);
                analyzerDiagnostics.AddRange(RoslynAnalyzerRunner.FilterDiagnostics(
                    rawDiags, options.AnalyzerCategories, options.ElevateAnalyzerSeverity, options.AnalyzerProfile, availableCats));
            }

            foreach (var type in types)
            {
                var canonicalId = GetCanonicalTypeNodeId(type, projectName);
                emittedRoslynTypeIds.Add(canonicalId);
                if (allRazorComponentIds.Contains(canonicalId))
                {
                    razorHybridTypeSymbols[canonicalId] = (type, getSemanticModel);
                }
                ExtractSingleType(
                    type, projectName, outputKind, isTestProject, isTestSupportProject, isReusableLibrary,
                    entryPointMethod, allMinimalApiHandlers, allUiEntryPoints, allXamlClasses, allXamlEventHandlers, allRazorComponentIds,
                    calledFromMemberBodyByTarget, allDiWiringServicesByRegistrar,
                    options, rootDir, knownTypeIds, knownMethodIds,
                    getSemanticModel, nodes, edgeAggregator, namespacesSeen,
                    collidingTypeIds, projectNameByAssemblyName, hasUserDefinedConversions);
            }
        }

        // Scan source-generated trees for calls/instantiations targeting user methods and types
        // so dead-code analysis keeps user hooks invoked by source generators (Zomp, Vogen, etc.) alive.
        var generatedCalledMethodProjects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var generatedCalledTypeProjects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!options.IncludeGeneratedCode)
        {
            for (var idx = 0; idx < compiledProjects.Count; idx++)
            {
                var (selected, compilation, _, _) = compiledProjects[idx];
                var (genMethods, genTypes) = SymbolDependencyExtractor.CollectUserTargetsCalledFromGeneratedTrees(
                    compilation, semanticModelsByProject[idx], knownTypeIds, knownMethodIds, projectNameByAssemblyName);
                foreach (var mid in genMethods)
                {
                    if (!generatedCalledMethodProjects.TryGetValue(mid, out var projs))
                    {
                        projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        generatedCalledMethodProjects[mid] = projs;
                    }
                    projs.Add(selected.NormalizedName);
                }
                foreach (var tid in genTypes)
                {
                    if (!generatedCalledTypeProjects.TryGetValue(tid, out var projs))
                    {
                        projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        generatedCalledTypeProjects[tid] = projs;
                    }
                    projs.Add(selected.NormalizedName);
                }
            }
        }

        // Apply cross-project provenance metadata across all nodes (including preserved nodes during incremental runs)
        if (assemblyAttrProjectsByTarget.Count > 0 ||
            minimalApiProjectsByTarget.Count > 0 ||
            calledFromMemberBodyByTarget.Count > 0 ||
            generatedCalledMethodProjects.Count > 0 ||
            generatedCalledTypeProjects.Count > 0)
        {
            static void MergeProvenance(Dictionary<string, string> meta, string flagKey, string byKey, IEnumerable<string> sources)
            {
                var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (meta.TryGetValue(byKey, out var existing) && !string.IsNullOrWhiteSpace(existing))
                {
                    foreach (var part in existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        merged.Add(part);
                    }
                }
                foreach (var s in sources) merged.Add(s);
                if (merged.Count > 0)
                {
                    meta[flagKey] = "true";
                    meta[byKey] = string.Join(";", merged.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                }
            }

            for (var i = 0; i < nodes.Count; i++)
            {
                var existing = nodes[i];
                Dictionary<string, string>? mergedMeta = null;
                Dictionary<string, string> EnsureMeta() => mergedMeta ??= existing.Metadata is not null
                    ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);

                var rawId = existing.Id.Contains("::", StringComparison.Ordinal)
                    ? existing.Id[(existing.Id.IndexOf("::", StringComparison.Ordinal) + 2)..]
                    : existing.Id;

                if (existing.Kind == NodeKind.Type)
                {
                    if (assemblyAttrProjectsByTarget.TryGetValue(existing.Id, out var asmProjs) ||
                        assemblyAttrProjectsByTarget.TryGetValue(rawId, out asmProjs))
                    {
                        MergeProvenance(EnsureMeta(), MetadataKeys.ReferencedByAssemblyAttribute, "referencedByAssemblyAttributeBy", asmProjs);
                    }
                    if (minimalApiProjectsByTarget.TryGetValue(existing.Id, out var minProjs) ||
                        minimalApiProjectsByTarget.TryGetValue(rawId, out minProjs))
                    {
                        MergeProvenance(EnsureMeta(), MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", minProjs);
                    }
                    if (generatedCalledTypeProjects.TryGetValue(existing.Id, out var genProjs) ||
                        generatedCalledTypeProjects.TryGetValue(rawId, out genProjs))
                    {
                        MergeProvenance(EnsureMeta(), "calledByGeneratedCode", "calledByGeneratedCodeBy", genProjs);
                    }
                }
                else if (existing.Kind == NodeKind.Method)
                {
                    if (minimalApiProjectsByTarget.TryGetValue(existing.Id, out var minProjs) ||
                        minimalApiProjectsByTarget.TryGetValue(rawId, out minProjs))
                    {
                        MergeProvenance(EnsureMeta(), MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", minProjs);
                    }
                    if (generatedCalledMethodProjects.TryGetValue(existing.Id, out var genProjs) ||
                        generatedCalledMethodProjects.TryGetValue(rawId, out genProjs))
                    {
                        MergeProvenance(EnsureMeta(), "calledByGeneratedCode", "calledByGeneratedCodeBy", genProjs);
                    }
                    if (calledFromMemberBodyByTarget.TryGetValue(existing.Id, out var bodyCallers) ||
                        calledFromMemberBodyByTarget.TryGetValue(rawId, out bodyCallers))
                    {
                        var meta = EnsureMeta();
                        var combined = new HashSet<string>(StringComparer.Ordinal);
                        if (meta.TryGetValue(MetadataKeys.CalledFromMemberBodyBy, out var prev) && !string.IsNullOrWhiteSpace(prev))
                        {
                            foreach (var p in prev.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                combined.Add(p);
                            }
                        }
                        combined.UnionWith(bodyCallers);
                        meta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", combined);
                        if (existing.ContainingTypeId is not null && combined.Contains(existing.ContainingTypeId))
                        {
                            meta[MetadataKeys.CalledFromMemberBody] = "true";
                        }
                    }
                }

                if (mergedMeta is not null)
                {
                    nodes[i] = existing with { Metadata = mergedMeta };
                }
            }
        }

        // Pass 2c: Emit markup-only Razor (.razor) component nodes AND merge inline @code metrics/methods into hybrid (.razor + .razor.cs) partial types
        var existingTypeIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        if (allRazorComponents.Count > 0)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].Kind == NodeKind.Type)
                {
                    existingTypeIndexById[nodes[i].Id] = i;
                }
            }
        }

        foreach (var comp in allRazorComponents)
        {
            var codeStats = RazorMetadataScanner.AnalyzeCodeBlocks(comp);
            var isHybrid = emittedRoslynTypeIds.Contains(comp.TypeId);

            if (isHybrid)
            {
                if (existingTypeIndexById.TryGetValue(comp.TypeId, out var typeIdx))
                {
                    var existing = nodes[typeIdx];
                    var mergedMeta = existing.Metadata is not null
                        ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                        : new Dictionary<string, string>(StringComparer.Ordinal);
                    mergedMeta[MetadataKeys.IsRazorComponent] = "true";
                    if (comp.IsEntryPoint)
                    {
                        mergedMeta[MetadataKeys.IsUiEntryPoint] = "true";
                    }

                    var prevMaxCc = mergedMeta.TryGetValue(MetadataKeys.MaxMethodComplexity, out var rawMaxCc) && int.TryParse(rawMaxCc, out var pmc) ? pmc : 0;
                    var prevMaxCog = mergedMeta.TryGetValue(MetadataKeys.MaxMethodCognitiveComplexity, out var rawMaxCog) && int.TryParse(rawMaxCog, out var pmcog) ? pmcog : 0;
                    mergedMeta[MetadataKeys.MaxMethodComplexity] = Math.Max(prevMaxCc, codeStats.MaxMethodCyclomatic).ToString();
                    mergedMeta[MetadataKeys.MaxMethodCognitiveComplexity] = Math.Max(prevMaxCog, codeStats.MaxMethodCognitive).ToString();

                    if (codeStats.Methods.Count > 0)
                    {
                        var mergedMethods = new List<MethodSummaryInfo>();
                        if (mergedMeta.TryGetValue(MetadataKeys.TopMethods, out var rawExistingTop) && !string.IsNullOrWhiteSpace(rawExistingTop))
                        {
                            try
                            {
                                var parsedExisting = JsonSerializer.Deserialize<List<MethodSummaryInfo>>(rawExistingTop);
                                if (parsedExisting is not null) mergedMethods.AddRange(parsedExisting);
                            }
                            catch { }
                        }

                        var existingNames = mergedMethods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
                        foreach (var rm in codeStats.Methods)
                        {
                            if (!existingNames.Contains(rm.Name))
                            {
                                mergedMethods.Add(new MethodSummaryInfo(
                                    rm.MethodId,
                                    rm.Name,
                                    rm.CyclomaticComplexity,
                                    rm.CognitiveComplexity,
                                    rm.LineCount,
                                    new SourceLocation(comp.RelativePath, rm.StartLine, 1)));
                            }
                        }

                        ApplyMethodSummaryMetadata(mergedMeta, mergedMethods);
                    }

                    int mergedLcom4;
                    IReadOnlyList<IReadOnlyList<string>> mergedClusters = [];
                    if (razorHybridTypeSymbols.TryGetValue(comp.TypeId, out var hybridInfo) &&
                        (codeStats.InstanceMethodUses.Count > 0 || codeStats.FieldOrPropNames.Count > 0))
                    {
                        (mergedLcom4, mergedClusters) = Lcom4Calculator.CalculateWithRazorCodeBlockAndClusters(
                            hybridInfo.Type, hybridInfo.GetModel, options.IncludeGeneratedCode,
                            codeStats.InstanceMethodUses, codeStats.FieldOrPropNames);
                    }
                    else if (existing.Lcom4 == 0 && codeStats.Lcom4 > 0)
                    {
                        mergedLcom4 = codeStats.Lcom4;
                        mergedClusters = codeStats.Lcom4Clusters ?? [];
                    }
                    else
                    {
                        mergedLcom4 = existing.Lcom4;
                    }

                    if (mergedLcom4 >= 2 && mergedClusters.Count >= 2)
                    {
                        mergedMeta[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(mergedClusters);
                    }
                    else if (mergedLcom4 < 2)
                    {
                        mergedMeta.Remove(MetadataKeys.Lcom4Clusters);
                    }

                    var effectiveLoc = existing.Location is { } exLoc && GeneratedCodeClassifier.IsRazorGeneratedFilePath(exLoc.FilePath)
                        ? new SourceLocation(comp.RelativePath, 1, 1)
                        : existing.Location;

                    nodes[typeIdx] = existing with
                    {
                        Location = effectiveLoc,
                        LineCount = existing.LineCount + comp.LineCount,
                        CyclomaticComplexity = existing.CyclomaticComplexity + codeStats.TotalCyclomatic,
                        CognitiveComplexity = existing.CognitiveComplexity + codeStats.TotalCognitive,
                        MemberCount = existing.MemberCount + codeStats.MemberCount,
                        Lcom4 = mergedLcom4,
                        Metadata = mergedMeta
                    };
                }
            }
            else
            {
                if (namespacesSeen.Add(comp.Namespace))
                {
                    nodes.Add(CreateNamespaceNode(comp.Namespace, comp.ProjectName));
                }

                var compMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MetadataKeys.OutputKind] = comp.OutputKind,
                    [MetadataKeys.IsRazorComponent] = "true",
                    [MetadataKeys.BaseTypes] = "Microsoft.AspNetCore.Components.ComponentBase",
                    [MetadataKeys.MaxMethodComplexity] = codeStats.MaxMethodCyclomatic.ToString(),
                    [MetadataKeys.MaxMethodCognitiveComplexity] = codeStats.MaxMethodCognitive.ToString()
                };
                if (codeStats.Lcom4 >= 2 && codeStats.Lcom4Clusters is { Count: >= 2 })
                {
                    compMeta[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(codeStats.Lcom4Clusters);
                }
                if (codeStats.Methods.Count > 0)
                {
                    var razorSummaries = codeStats.Methods
                        .Select(rm => new MethodSummaryInfo(
                            rm.MethodId,
                            rm.Name,
                            rm.CyclomaticComplexity,
                            rm.CognitiveComplexity,
                            rm.LineCount,
                            new SourceLocation(comp.RelativePath, rm.StartLine, 1)))
                        .ToList();
                    ApplyMethodSummaryMetadata(compMeta, razorSummaries);
                }
                if (comp.IsEntryPoint)
                {
                    compMeta[MetadataKeys.IsUiEntryPoint] = "true";
                }
                if (directTestProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsTestProject] = "true";
                if (testSupportProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsTestSupportProject] = "true";
                if (reusableLibraryProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsReusableLibrary] = "true";

                nodes.Add(new CodeNode(
                    Id: comp.TypeId,
                    Name: comp.SimpleName,
                    FullName: comp.TypeId,
                    Kind: NodeKind.Type,
                    ProjectName: comp.ProjectName,
                    Namespace: comp.Namespace,
                    TypeKind: ModelTypeKind.Class,
                    Accessibility: AccessibilityKind.Public,
                    IsAbstract: false,
                    IsStatic: false,
                    Location: new SourceLocation(comp.RelativePath, 1, 1),
                    LineCount: comp.LineCount,
                    CyclomaticComplexity: codeStats.TotalCyclomatic,
                    MemberCount: codeStats.MemberCount,
                    Metadata: compMeta,
                    CognitiveComplexity: codeStats.TotalCognitive,
                    Lcom4: codeStats.Lcom4));
            }

            if (options.IncludeMethods && codeStats.Methods.Count > 0)
            {
                var emittedMethodIds = new HashSet<string>(StringComparer.Ordinal);
                var razorMethodIdsByName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var existingNode in nodes)
                {
                    if (existingNode.Kind == NodeKind.Method &&
                        string.Equals(existingNode.ContainingTypeId, comp.TypeId, StringComparison.Ordinal))
                    {
                        emittedMethodIds.Add(existingNode.Id);
                        if (!razorMethodIdsByName.TryGetValue(existingNode.Name, out var existingList))
                        {
                            existingList = [];
                            razorMethodIdsByName[existingNode.Name] = existingList;
                        }
                        existingList.Add(existingNode.Id);
                    }
                }

                var newlyAddedMethods = new List<RazorCodeMethodInfo>();
                foreach (var rm in codeStats.Methods)
                {
                    if (!emittedMethodIds.Add(rm.MethodId))
                    {
                        continue;
                    }
                    knownMethodIds.Add(rm.MethodId);
                    newlyAddedMethods.Add(rm);
                    if (!razorMethodIdsByName.TryGetValue(rm.Name, out var list))
                    {
                        list = [];
                        razorMethodIdsByName[rm.Name] = list;
                    }
                    list.Add(rm.MethodId);

                    var mMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [MetadataKeys.ContainingType] = comp.TypeId,
                        [MetadataKeys.MethodKind] = "Ordinary",
                        [MetadataKeys.OutputKind] = comp.OutputKind
                    };
                    if (reusableLibraryProjects.Contains(comp.ProjectName))
                    {
                        mMeta[MetadataKeys.IsReusableLibrary] = "true";
                    }
                    if (rm.IsOverride || rm.IsBlazorLifecycle)
                    {
                        mMeta[MetadataKeys.IsOverride] = "true";
                    }

                    var extraCallers = new HashSet<string>(StringComparer.Ordinal);
                    if (codeStats.CalledFromPropertiesAndFields.Contains(rm.Name))
                    {
                        extraCallers.Add(comp.TypeId);
                        mMeta[MetadataKeys.CalledFromMemberBody] = "true";
                    }
                    if (razorMethodCallersFromRoslyn.TryGetValue((comp.TypeId, rm.Name), out var roslynCallers))
                    {
                        extraCallers.UnionWith(roslynCallers);
                    }
                    if (extraCallers.Count > 0)
                    {
                        mMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", extraCallers);
                    }

                    nodes.Add(new CodeNode(
                        Id: rm.MethodId,
                        Name: rm.Name,
                        FullName: rm.MethodId,
                        Kind: NodeKind.Method,
                        ProjectName: comp.ProjectName,
                        Namespace: comp.Namespace,
                        Accessibility: rm.Accessibility,
                        IsAbstract: false,
                        IsStatic: rm.IsStatic,
                        Location: new SourceLocation(comp.RelativePath, rm.StartLine, 1),
                        LineCount: rm.LineCount,
                        CyclomaticComplexity: rm.CyclomaticComplexity,
                        Metadata: mMeta,
                        CognitiveComplexity: rm.CognitiveComplexity,
                        ContainingTypeId: comp.TypeId));
                }

                // Wire intra-@code calls (and @code -> .razor.cs calls) so helpers called by live @code methods stay reachable
                foreach (var rm in newlyAddedMethods)
                {
                    foreach (var callee in rm.CalledMethodNames)
                    {
                        if (razorMethodIdsByName.TryGetValue(callee, out var targets))
                        {
                            foreach (var targetId in targets)
                            {
                                if (!string.Equals(targetId, rm.MethodId, StringComparison.Ordinal))
                                {
                                    SymbolDependencyExtractor.AddEdge(edgeAggregator, rm.MethodId, targetId, DependencyKind.MethodCall, new SourceLocation(comp.RelativePath, rm.StartLine, 1));
                                }
                            }
                        }
                    }
                }
            }
        }

        // Build project-reference visibility map so Razor components never resolve types from unreferenced projects
        var projectByTypeId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Type && !string.IsNullOrEmpty(n.ProjectName))
            {
                projectByTypeId[n.Id] = n.ProjectName;
            }
        }
        var allowedProjectsByProject = BuildTransitiveProjectVisibility(projectInfos);

        // Pass 2d: Record Razor markup / @inject / @layout / @code type references for ALL .razor components
        RazorMetadataScanner.ResolveAndRecordReferences(
            allRazorComponents, knownTypeIds, edgeAggregator, projectByTypeId, allowedProjectsByProject);
        if (options.IncludeMethods)
        {
            RazorMetadataScanner.ResolveMethodReferences(allRazorComponents, nodes, edgeAggregator, knownTypeIds);

            // Wire unqualified @code method calls to methods inherited from @inherits base classes
            // (e.g. CallRequestRefresh() in MainLayout.razor inheriting BlazorLayoutComponent).
            if (allRazorComponents.Count > 0)
            {
                var inheritsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var key in edgeAggregator.Keys)
                {
                    if (key.Kind != DependencyKind.Inherits) continue;
                    if (!inheritsByType.TryGetValue(key.From, out var list))
                    {
                        list = [];
                        inheritsByType[key.From] = list;
                    }
                    list.Add(key.To);
                }

                var methodsByOwnerAndName = new Dictionary<(string OwnerId, string Name), List<string>>();
                foreach (var n in nodes)
                {
                    if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
                    {
                        var mk = (n.ContainingTypeId, n.Name);
                        if (!methodsByOwnerAndName.TryGetValue(mk, out var list))
                        {
                            list = [];
                            methodsByOwnerAndName[mk] = list;
                        }
                        list.Add(n.Id);
                    }
                }

                foreach (var comp in allRazorComponents)
                {
                    var codeStats = RazorMetadataScanner.AnalyzeCodeBlocks(comp);
                    if (codeStats.Methods.Count == 0) continue;

                    // Collect base class chain via BFS over Inherits edges
                    var baseChain = new List<string>();
                    var seenBases = new HashSet<string>(StringComparer.Ordinal) { comp.TypeId };
                    var queue = new Queue<string>();
                    queue.Enqueue(comp.TypeId);
                    while (queue.Count > 0)
                    {
                        var cur = queue.Dequeue();
                        if (!inheritsByType.TryGetValue(cur, out var parents)) continue;
                        foreach (var parent in parents)
                        {
                            if (seenBases.Add(parent))
                            {
                                baseChain.Add(parent);
                                queue.Enqueue(parent);
                            }
                        }
                    }

                    if (baseChain.Count == 0) continue;

                    foreach (var rm in codeStats.Methods)
                    {
                        foreach (var callee in rm.CalledMethodNames)
                        {
                            foreach (var baseId in baseChain)
                            {
                                if (methodsByOwnerAndName.TryGetValue((baseId, callee), out var baseTargets))
                                {
                                    foreach (var targetId in baseTargets)
                                    {
                                        if (!string.Equals(targetId, rm.MethodId, StringComparison.Ordinal))
                                        {
                                            SymbolDependencyExtractor.AddEdge(
                                                edgeAggregator, rm.MethodId, targetId, DependencyKind.MethodCall,
                                                new SourceLocation(comp.RelativePath, rm.StartLine, 1));
                                        }
                                    }
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        RazorMetadataScanner.RemapRazorGeneratedEdgeLocations(allRazorComponents, nodes, edgeAggregator);

        var (staticExtOwners, tagHelpersByTag, tagHelpersByAttr) = CollectCshtmlHelperLookups(compiledProjects, collidingTypeIds);
        RazorMetadataScanner.MarkCshtmlViewReferences(
            compiledProjects.Select(c => (c.Selected.NormalizedName, c.Selected.Project.FilePath)).ToList(),
            nodes,
            knownTypeIds,
            rootDir: rootDir,
            edgeAggregator: edgeAggregator,
            staticExtensionOwnersByMethodName: staticExtOwners,
            tagHelpersByTagName: tagHelpersByTag,
            tagHelpersByAttrName: tagHelpersByAttr);

        if (options.ScanTestReferences && !options.IncludeTestProjects && excludedTestProjects is { Count: > 0 })
        {
            await TagTestReferencedProductionNodesAsync(
                excludedTestProjects, nodes, knownTypeIds, knownMethodIds, projectNameByAssemblyName, cancellationToken);
        }

        return (
            allRazorComponents.Count,
            options.IncludeAnalyzerDiagnostics ? distinctAnalyzerTypes.Count : null,
            options.IncludeAnalyzerDiagnostics
                ? distinctAnalyzerCategories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList()
                : null);
    }

    private static async Task TagTestReferencedProductionNodesAsync(
        List<SelectedProject> excludedTestProjects,
        List<CodeNode> nodes,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        IReadOnlyDictionary<string, string> projectNameByAssemblyName,
        CancellationToken cancellationToken)
    {
        if (excludedTestProjects.Count == 0 || (knownTypeIds.Count == 0 && knownMethodIds.Count == 0))
        {
            return;
        }

        var referencedTypes = new HashSet<string>(StringComparer.Ordinal);
        var referencedMethods = new HashSet<string>(StringComparer.Ordinal);
        var trackMethods = knownMethodIds.Count > 0;

        void RecordType(ITypeSymbol? typeSym)
        {
            if (typeSym is null) return;
            if (typeSym is IArrayTypeSymbol arr) { RecordType(arr.ElementType); return; }
            if (typeSym is IPointerTypeSymbol ptr) { RecordType(ptr.PointedAtType); return; }
            if (typeSym is not INamedTypeSymbol named) return;

            var effective = named.IsExtension && named.ContainingType is { } extOwner ? extOwner : named;
            var orig = effective.OriginalDefinition;
            var rawId = SymbolDependencyExtractor.GetTypeId(orig);
            if (knownTypeIds.Contains(rawId))
            {
                referencedTypes.Add(rawId);
            }
            else if (orig.ContainingAssembly?.Name is { } asmName &&
                     projectNameByAssemblyName.TryGetValue(asmName, out var projName))
            {
                var qualified = $"{projName}::{rawId}";
                if (knownTypeIds.Contains(qualified))
                {
                    referencedTypes.Add(qualified);
                }
            }

            foreach (var ta in named.TypeArguments)
            {
                RecordType(ta);
            }
            if (named.ContainingType is { } outer && !outer.IsExtension)
            {
                RecordType(outer);
            }
        }

        void RecordMethod(IMethodSymbol? methodSym)
        {
            if (methodSym is null) return;
            RecordType(methodSym.ContainingType);
            foreach (var ta in methodSym.TypeArguments)
            {
                RecordType(ta);
            }
            if (!trackMethods) return;

            var resolved = SymbolDependencyExtractor.ResolveKnownMethodId(methodSym, knownMethodIds, projectNameByAssemblyName);
            if (resolved is not null)
            {
                referencedMethods.Add(resolved);
            }
            if (methodSym.ReducedFrom is { } reduced)
            {
                var reducedId = SymbolDependencyExtractor.ResolveKnownMethodId(reduced, knownMethodIds, projectNameByAssemblyName);
                if (reducedId is not null) referencedMethods.Add(reducedId);
            }
            if (methodSym.OverriddenMethod is { } overridden)
            {
                var overriddenId = SymbolDependencyExtractor.ResolveKnownMethodId(overridden, knownMethodIds, projectNameByAssemblyName);
                if (overriddenId is not null) referencedMethods.Add(overriddenId);
            }
        }

        foreach (var testProj in excludedTestProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Compilation? testComp;
            try
            {
                testComp = await testProj.Project.GetCompilationAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }
            if (testComp is null) continue;

            foreach (var tree in testComp.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GeneratedCodeClassifier.IsGeneratedSyntaxTree(tree))
                {
                    continue;
                }

                var sm = testComp.GetSemanticModel(tree);
                var root = await tree.GetRootAsync(cancellationToken);

                foreach (var node in root.DescendantNodes())
                {
                    switch (node)
                    {
                        case Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax inv:
                        {
                            var info = sm.GetSymbolInfo(inv, cancellationToken);
                            var m = info.Symbol as IMethodSymbol
                                ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                            RecordMethod(m);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax create:
                        {
                            RecordMethod(sm.GetSymbolInfo(create, cancellationToken).Symbol as IMethodSymbol);
                            RecordType(sm.GetTypeInfo(create, cancellationToken).Type);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.ImplicitObjectCreationExpressionSyntax implCreate:
                        {
                            RecordMethod(sm.GetSymbolInfo(implCreate, cancellationToken).Symbol as IMethodSymbol);
                            RecordType(sm.GetTypeInfo(implCreate, cancellationToken).Type);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.CommonForEachStatementSyntax fe:
                        {
                            var feInfo = sm.GetForEachStatementInfo(fe);
                            RecordMethod(feInfo.GetEnumeratorMethod);
                            RecordMethod(feInfo.MoveNextMethod);
                            RecordMethod(feInfo.CurrentProperty?.GetMethod);
                            RecordMethod(feInfo.DisposeMethod);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.BinaryExpressionSyntax bin:
                        {
                            if (sm.GetSymbolInfo(bin, cancellationToken).Symbol is IMethodSymbol op &&
                                op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                            {
                                RecordMethod(op);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax pre:
                        {
                            if (sm.GetSymbolInfo(pre, cancellationToken).Symbol is IMethodSymbol op &&
                                op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                            {
                                RecordMethod(op);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax post:
                        {
                            if (sm.GetSymbolInfo(post, cancellationToken).Symbol is IMethodSymbol op &&
                                op.MethodKind is MethodKind.UserDefinedOperator or MethodKind.Conversion)
                            {
                                RecordMethod(op);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.CastExpressionSyntax cast:
                        {
                            if (sm.GetSymbolInfo(cast, cancellationToken).Symbol is IMethodSymbol conv &&
                                conv.MethodKind == MethodKind.Conversion)
                            {
                                RecordMethod(conv);
                            }
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ma:
                        {
                            var sym = sm.GetSymbolInfo(ma, cancellationToken).Symbol;
                            if (sym is IMethodSymbol m) RecordMethod(m);
                            else if (sym is IPropertySymbol or IFieldSymbol or IEventSymbol) RecordType(sym.ContainingType);
                            if (sm.GetSymbolInfo(ma.Expression, cancellationToken).Symbol is ITypeSymbol exprType) RecordType(exprType);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax id:
                        {
                            var sym = sm.GetSymbolInfo(id, cancellationToken).Symbol;
                            if (sym is ITypeSymbol t) RecordType(t);
                            else if (sym is IMethodSymbol m) RecordMethod(m);
                            else if (sym is IPropertySymbol or IFieldSymbol or IEventSymbol) RecordType(sym.ContainingType);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.GenericNameSyntax gn:
                        {
                            var sym = sm.GetSymbolInfo(gn, cancellationToken).Symbol;
                            if (sym is ITypeSymbol t) RecordType(t);
                            else if (sym is IMethodSymbol m) RecordMethod(m);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax attr:
                        {
                            var attrType = sm.GetTypeInfo(attr, cancellationToken).Type
                                ?? sm.GetSymbolInfo(attr, cancellationToken).Symbol?.ContainingType;
                            RecordType(attrType);
                            break;
                        }
                        case Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax td:
                        {
                            if (sm.GetDeclaredSymbol(td, cancellationToken) is INamedTypeSymbol testType)
                            {
                                RecordType(testType.BaseType);
                                foreach (var iface in testType.AllInterfaces) RecordType(iface);
                                if (trackMethods)
                                {
                                    foreach (var m in testType.GetMembers().OfType<IMethodSymbol>())
                                    {
                                        if (m.OverriddenMethod is not null) RecordMethod(m.OverriddenMethod);
                                    }
                                }
                            }
                            break;
                        }
                    }

                    if (node is Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax expr &&
                        node is not Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax)
                    {
                        var conv = sm.GetConversion(expr);
                        if (conv.IsUserDefined && conv.MethodSymbol is { } userConv)
                        {
                            RecordMethod(userConv);
                        }
                    }
                }
            }
        }

        if (referencedTypes.Count == 0 && referencedMethods.Count == 0)
        {
            return;
        }

        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var matched = (n.Kind == NodeKind.Type && referencedTypes.Contains(n.Id)) ||
                          (n.Kind == NodeKind.Method && referencedMethods.Contains(n.Id));
            if (!matched) continue;

            var updatedMeta = n.Metadata is not null
                ? new Dictionary<string, string>(n.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            updatedMeta["referencedByTests"] = "true";
            nodes[i] = n with { Metadata = updatedMeta };
        }
    }

    private static void SanitizeWorkspaceDiagnostics(
        List<ExtractionDiagnostic> diagnostics,
        IReadOnlyList<SelectedProject> selectedProjects,
        IReadOnlyList<SelectedProject> excludedTestProjects,
        IReadOnlyList<SelectedProject> excludedAuxiliaryProjects)
    {
        var selectedCsprojFileNames = selectedProjects
            .Select(s => string.IsNullOrWhiteSpace(s.Project.FilePath) ? null : Path.GetFileName(s.Project.FilePath))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var excludedProjectMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ex in excludedTestProjects.Concat(excludedAuxiliaryProjects))
        {
            if (!string.IsNullOrWhiteSpace(ex.Project.FilePath))
            {
                var fn = Path.GetFileName(ex.Project.FilePath);
                if (!selectedCsprojFileNames.Contains(fn))
                {
                    excludedProjectMarkers.Add(fn);
                }
                excludedProjectMarkers.Add(ex.Project.FilePath);
            }
        }

        SanitizeWorkspaceDiagnosticList(diagnostics, selectedCsprojFileNames, excludedProjectMarkers);
    }

    internal static void SanitizeWorkspaceDiagnosticList(
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> selectedCsprojFileNames,
        HashSet<string> excludedProjectMarkers)
    {
        if (diagnostics.Count == 0)
        {
            return;
        }

        var cleaned = new List<ExtractionDiagnostic>(diagnostics.Count);
        var seenWorkspaceIndex = new Dictionary<(ExtractionDiagnosticSeverity Severity, string Source, string Message), int>();
        var workspaceCounts = new Dictionary<int, int>();

        foreach (var diag in diagnostics)
        {
            if (diag.Source != "MSBuildWorkspace")
            {
                cleaned.Add(diag);
                continue;
            }

            // Filter out non-fatal NuGet vulnerability audit advisories (NU1901-NU1904) surfaced as MSBuildWorkspace noise
            if (IsNuGetAuditDiagnostic(diag.Message))
            {
                continue;
            }

            // Filter out benign non-C# VS solution project warnings (e.g. docker-compose.dcproj, .esproj, .sqlproj)
            if (IsUnsupportedNonLanguageProjectDiagnostic(diag.Message))
            {
                continue;
            }

            // Filter out MSBuild diagnostics targeting excluded test/auxiliary projects
            if (ReferencesExcludedCsproj(diag.Message, selectedCsprojFileNames))
            {
                continue;
            }
            if (excludedProjectMarkers.Count > 0 &&
                excludedProjectMarkers.Any(marker => diag.Message.Contains(marker, StringComparison.OrdinalIgnoreCase)) &&
                !selectedCsprojFileNames.Any(selFn => diag.Message.Contains(selFn, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var truncatedMessage = TruncateWorkspaceDiagnosticMessage(diag.Message);
            var key = (diag.Severity, diag.Source ?? string.Empty, truncatedMessage);
            if (seenWorkspaceIndex.TryGetValue(key, out var existingIdx))
            {
                workspaceCounts[existingIdx] = workspaceCounts.GetValueOrDefault(existingIdx, 1) + 1;
            }
            else
            {
                var idx = cleaned.Count;
                seenWorkspaceIndex[key] = idx;
                workspaceCounts[idx] = 1;
                cleaned.Add(diag with { Message = truncatedMessage });
            }
        }

        foreach (var (idx, count) in workspaceCounts)
        {
            if (count > 1)
            {
                var d = cleaned[idx];
                cleaned[idx] = d with { Message = $"{d.Message} (x{count})" };
            }
        }

        diagnostics.Clear();
        diagnostics.AddRange(cleaned);
    }

    private static bool IsNuGetAuditDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(
                message, @"\bNU190[1-4]\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return true;
        }

        // MSBuildWorkspace strips NU1901-NU1904 codes and replays localized text from project.assets.json.
        if (message.Contains("https://github.com/advisories/", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("github.com/advisories/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (message.Contains("known ", StringComparison.OrdinalIgnoreCase) &&
            message.Contains(" vulnerability", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (message.Contains("известная уязвимость", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("уязвимост", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    internal static string TruncateWorkspaceDiagnosticMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return message;
        }

        var rawLines = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(2);
        var dropped = 0;

        foreach (var raw in rawLines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;

            // Stop before stack-trace frames once we already have at least one informative line
            if (kept.Count > 0 &&
                (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
                 trimmed.StartsWith("--- End of stack trace", StringComparison.OrdinalIgnoreCase)))
            {
                dropped++;
                continue;
            }

            if (kept.Count < 2)
            {
                if (trimmed.Length > 280)
                {
                    trimmed = trimmed[..277] + "...";
                }
                kept.Add(trimmed);
            }
            else
            {
                dropped++;
            }
        }

        if (kept.Count == 0)
        {
            return message.Trim();
        }

        var joined = string.Join(" | ", kept);
        return dropped > 0 ? $"{joined} (+{dropped} lines truncated)" : joined;
    }

    private static List<string> CollectProjectGlobalUsings(Compilation compilation)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (tree.GetRoot() is not Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                continue;
            }
            foreach (var u in cu.Usings)
            {
                if (u.GlobalKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.GlobalKeyword) &&
                    u.Alias is null &&
                    u.Name is not null)
                {
                    var ns = u.Name.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(ns) && seen.Add(ns))
                    {
                        result.Add(ns);
                    }
                }
            }
        }
        return result;
    }

    private static (
        Dictionary<string, List<(string TypeId, string? Namespace)>> StaticExtensionOwners,
        Dictionary<string, List<string>> TagHelpersByTagName,
        Dictionary<string, List<string>> TagHelpersByAttrName)
        CollectCshtmlHelperLookups(
            List<CompiledProject> compiledProjects,
            HashSet<string> collidingTypeIds)
    {
        var staticExtOwners = new Dictionary<string, List<(string TypeId, string? Namespace)>>(StringComparer.Ordinal);
        var tagHelpersByTag = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var tagHelpersByAttr = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        static void AddTagHelper(Dictionary<string, List<string>> map, string key, string typeId)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }
            if (!list.Contains(typeId, StringComparer.Ordinal))
            {
                list.Add(typeId);
            }
        }

        foreach (var (selected, _, types, _) in compiledProjects)
        {
            foreach (var type in types)
            {
                var rawId = GetCanonicalTypeNodeId(type, selected.NormalizedName);
                var typeId = collidingTypeIds.Contains(rawId) ? $"{selected.NormalizedName}::{rawId}" : rawId;
                var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
                    ? type.ContainingNamespace.ToDisplayString()
                    : null;

                // Collect static extension methods (classic `this` + C# 14 extension blocks) for .cshtml @Html.<Ext>(...) resolution
                if (type.IsStatic || type.MightContainExtensionMethods)
                {
                    foreach (var m in SymbolDependencyExtractor.GetEffectiveMembers(type).OfType<IMethodSymbol>())
                    {
                        if (m.IsImplicitlyDeclared || m.MethodKind != MethodKind.Ordinary) continue;
                        var isExt = m.IsExtensionMethod || m.ContainingType is { IsExtension: true };
                        if (!isExt && !m.IsStatic) continue;

                        if (!staticExtOwners.TryGetValue(m.Name, out var list))
                        {
                            list = [];
                            staticExtOwners[m.Name] = list;
                        }
                        if (!list.Any(x => string.Equals(x.TypeId, typeId, StringComparison.Ordinal)))
                        {
                            list.Add((typeId, ns));
                        }
                    }
                }

                // Collect ASP.NET Core TagHelper types ([HtmlTargetElement] or TagHelper/ITagHelper hierarchy)
                var isTagHelper = false;
                for (var b = type.BaseType; b is not null && b.SpecialType == SpecialType.None; b = b.BaseType)
                {
                    if (b.Name == "TagHelper" || b.Name.EndsWith("TagHelper", StringComparison.Ordinal))
                    {
                        isTagHelper = true;
                        break;
                    }
                }
                if (!isTagHelper && type.AllInterfaces.Any(i => i.Name == "ITagHelper"))
                {
                    isTagHelper = true;
                }

                var hasExplicitTargetElement = false;
                foreach (var attr in type.GetAttributes())
                {
                    if (attr.AttributeClass?.Name is not ("HtmlTargetElementAttribute" or "HtmlTargetElement"))
                    {
                        continue;
                    }
                    isTagHelper = true;
                    hasExplicitTargetElement = true;

                    string? tag = attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is string s
                        ? s.Trim()
                        : null;
                    string? attrsArg = null;
                    foreach (var na in attr.NamedArguments)
                    {
                        if (na.Key == "Attributes" && na.Value.Value is string a)
                        {
                            attrsArg = a;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(tag) && tag != "*")
                    {
                        AddTagHelper(tagHelpersByTag, tag, typeId);
                    }
                    else if (!string.IsNullOrWhiteSpace(attrsArg))
                    {
                        foreach (var rawAttr in attrsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var cleaned = rawAttr.Trim('[', ']').Trim();
                            if (cleaned.Length >= 3)
                            {
                                AddTagHelper(tagHelpersByAttr, cleaned, typeId);
                            }
                        }
                    }
                }

                if (isTagHelper && !hasExplicitTargetElement && !type.IsAbstract)
                {
                    var stem = type.Name.EndsWith("TagHelper", StringComparison.Ordinal) && type.Name.Length > "TagHelper".Length
                        ? type.Name[..^"TagHelper".Length]
                        : type.Name;
                    var kebab = ToKebabCase(stem);
                    if (!string.IsNullOrWhiteSpace(kebab))
                    {
                        AddTagHelper(tagHelpersByTag, kebab, typeId);
                    }
                }
            }
        }

        return (staticExtOwners, tagHelpersByTag, tagHelpersByAttr);
    }

    private static string ToKebabCase(string pascalName)
    {
        if (string.IsNullOrWhiteSpace(pascalName)) return string.Empty;
        var sb = new StringBuilder(pascalName.Length + 4);
        for (var i = 0; i < pascalName.Length; i++)
        {
            var ch = pascalName[i];
            if (char.IsUpper(ch))
            {
                if (i > 0 && (char.IsLower(pascalName[i - 1]) || (i + 1 < pascalName.Length && char.IsLower(pascalName[i + 1]))))
                {
                    sb.Append('-');
                }
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static Dictionary<string, HashSet<string>> BuildTransitiveProjectVisibility(List<ModelProjectInfo> projectInfos)
    {
        var direct = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projectInfos)
        {
            if (!direct.TryGetValue(p.Name, out var refs))
            {
                refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                direct[p.Name] = refs;
            }
            foreach (var r in p.ProjectReferences)
            {
                refs.Add(r);
            }
        }

        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projectInfos)
        {
            if (result.ContainsKey(p.Name))
            {
                continue;
            }
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { p.Name };
            var queue = new Queue<string>();
            queue.Enqueue(p.Name);
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (direct.TryGetValue(cur, out var refs))
                {
                    foreach (var r in refs)
                    {
                        if (visible.Add(r)) queue.Enqueue(r);
                    }
                }
            }
            result[p.Name] = visible;
        }
        return result;
    }

    private static void CollectRoslynCallsToRazorComponents(
        INamedTypeSymbol sourceType,
        string callerTypeId,
        HashSet<string> razorComponentIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        Dictionary<(string TargetTypeId, string MethodName), HashSet<string>> targetCallers)
    {
        foreach (var syntaxRef in sourceType.DeclaringSyntaxReferences)
        {
            if (GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }

            var root = syntaxRef.GetSyntax();
            var semanticModel = getSemanticModel(syntaxRef.SyntaxTree);
            foreach (var inv in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
            {
                var info = semanticModel.GetSymbolInfo(inv);
                var sym = info.Symbol as IMethodSymbol
                    ?? info.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                if (sym?.ContainingType is null)
                {
                    continue;
                }

                var targetTypeId = SymbolDependencyExtractor.GetTypeId(sym.ContainingType);
                if (!razorComponentIds.Contains(targetTypeId))
                {
                    continue;
                }

                var key = (targetTypeId, sym.Name);
                if (!targetCallers.TryGetValue(key, out var callers))
                {
                    callers = new HashSet<string>(StringComparer.Ordinal);
                    targetCallers[key] = callers;
                }
                callers.Add(callerTypeId);
            }
        }
    }

    private static void ExtractSingleType(
        INamedTypeSymbol type,
        string projectName,
        string outputKind,
        bool isTestProject,
        bool isTestSupportProject,
        bool isReusableLibrary,
        IMethodSymbol? entryPointMethod,
        HashSet<string> minimalApiHandlers,
        HashSet<string> uiEntryPoints,
        HashSet<string> xamlClasses,
        Dictionary<string, HashSet<string>> xamlEventHandlers,
        HashSet<string> razorComponents,
        Dictionary<string, HashSet<string>> calledFromMemberBodyByTarget,
        Dictionary<string, HashSet<string>> allDiWiringServicesByRegistrar,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        HashSet<string> namespacesSeen,
        HashSet<string>? collidingTypeIds = null,
        Dictionary<string, string>? projectNameByAssemblyName = null,
        bool hasUserDefinedConversions = true)
    {
        var isSyntheticTopLevel = IsSynthesizedTopLevelProgram(type);
        var fullName = GetCanonicalTypeNodeId(type, projectName);
        var typeId = collidingTypeIds is not null && collidingTypeIds.Contains(fullName)
            ? $"{projectName}::{fullName}"
            : fullName;
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false }
            ? type.ContainingNamespace.ToDisplayString()
            : (isSyntheticTopLevel ? projectName : "(global)");

        if (namespacesSeen.Add(ns))
        {
            nodes.Add(CreateNamespaceNode(ns, projectName));
        }

        var primaryLocation = isSyntheticTopLevel
            ? GetTopLevelProgramLocation(type, rootDir, options.IncludeGeneratedCode) ??
              SymbolDependencyExtractor.GetPrimaryLocation(type, rootDir, options.IncludeGeneratedCode)
            : SymbolDependencyExtractor.GetPrimaryLocation(type, rootDir, options.IncludeGeneratedCode);
        var typeIsColliding = collidingTypeIds?.Contains(fullName) == true;
        var syntaxStats = SymbolDependencyExtractor.ComputeTypeSyntaxStatsDetailed(
            type,
            options.IncludeGeneratedCode,
            getSemanticModel,
            rootDir: rootDir,
            typeId: typeId,
            formatMethodId: sym =>
            {
                var rawMethodId = GetCanonicalMethodNodeId(sym, projectName);
                return typeIsColliding ? $"{projectName}::{rawMethodId}" : rawMethodId;
            });
        var lineCount = syntaxStats.LineCount;
        var totalComplexity = syntaxStats.TotalCyclomatic;
        var maxMethodComplexity = syntaxStats.MaxMethodCyclomatic;
        var totalCognitive = syntaxStats.TotalCognitive;
        var maxMethodCognitive = syntaxStats.MaxMethodCognitive;
        var (lcom4, lcom4Clusters) = Lcom4Calculator.CalculateWithClusters(type, getSemanticModel, options.IncludeGeneratedCode);

        var maxCtorParams = type.InstanceConstructors
            .Where(c => !c.IsImplicitlyDeclared)
            .Select(c => c.Parameters.Length)
            .DefaultIfEmpty(0)
            .Max();

        // Exclude property/indexer/event accessor methods (AssociatedSymbol != null) so properties aren't counted 3x.
        var memberCount = SymbolDependencyExtractor.GetEffectiveMembers(type)
            .Count(m => !m.IsImplicitlyDeclared &&
                        m.Kind is SymbolKind.Method or SymbolKind.Property or SymbolKind.Field or SymbolKind.Event &&
                        m is not IMethodSymbol { AssociatedSymbol: not null });

        var typeMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.MaxMethodComplexity] = maxMethodComplexity.ToString(),
            [MetadataKeys.MaxMethodCognitiveComplexity] = maxMethodCognitive.ToString(),
            [MetadataKeys.OutputKind] = outputKind
        };
        if (!string.IsNullOrEmpty(syntaxStats.PeakComplexityMethod))
        {
            typeMetadata[MetadataKeys.PeakComplexityMethod] = syntaxStats.PeakComplexityMethod;
        }
        if (!string.IsNullOrEmpty(syntaxStats.PeakCognitiveMethod))
        {
            typeMetadata[MetadataKeys.PeakCognitiveMethod] = syntaxStats.PeakCognitiveMethod;
        }
        if (syntaxStats.TopMethods.Count > 0)
        {
            typeMetadata[MetadataKeys.TopMethods] = JsonSerializer.Serialize(syntaxStats.TopMethods);
        }
        if (lcom4 >= 2 && lcom4Clusters.Count >= 2)
        {
            typeMetadata[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(lcom4Clusters);
        }

        var attrs = FormatAttributes(type);
        if (!string.IsNullOrEmpty(attrs)) typeMetadata[MetadataKeys.Attributes] = attrs;

        var baseTypes = FormatBaseTypesAndInterfaces(type);
        if (!string.IsNullOrEmpty(baseTypes)) typeMetadata[MetadataKeys.BaseTypes] = baseTypes;

        var declSpans = new List<string>();
        foreach (var sref in type.DeclaringSyntaxReferences)
        {
            if (!options.IncludeGeneratedCode && GeneratedCodeClassifier.IsGeneratedSyntaxTree(sref.SyntaxTree)) continue;
            if (string.IsNullOrWhiteSpace(sref.SyntaxTree.FilePath)) continue;
            var relFp = SymbolDependencyExtractor.MakeRelativePath(rootDir, sref.SyntaxTree.FilePath);
            var ls = sref.SyntaxTree.GetLineSpan(sref.Span);
            declSpans.Add($"{relFp}|{ls.StartLinePosition.Line + 1}|{ls.EndLinePosition.Line + 1}");
        }
        if (declSpans.Count > 1)
        {
            typeMetadata[MetadataKeys.DeclarationSpans] = string.Join(";", declSpans);
        }

        // Always record ctorParamTypes (even empty "") for concrete classes/structs so DI analysis
        // does not fall back to regular method Parameter edges on parameterless Singletons!
        if (!type.IsAbstract && !type.IsStatic &&
            type.TypeKind is Microsoft.CodeAnalysis.TypeKind.Class or Microsoft.CodeAnalysis.TypeKind.Struct)
        {
            var (chosenCtorParams, allCtorParamSets, activatorCtorParams) = FormatDiConstructorParamTypes(type);
            typeMetadata[MetadataKeys.CtorParamTypes] = chosenCtorParams;
            if (allCtorParamSets is not null)
            {
                typeMetadata[MetadataKeys.CtorParamSets] = allCtorParamSets;
            }
            if (activatorCtorParams is not null)
            {
                typeMetadata[MetadataKeys.ActivatorCtorParamTypes] = activatorCtorParams;
            }
        }

        if (HasMethodWithAnyAttribute(type, TestMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasTestMethods] = "true";
        }

        if (HasMethodWithAnyAttribute(type, BenchmarkMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasBenchmarkMethods] = "true";
        }

        if (HasMethodWithAnyAttribute(type, EndpointMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasEndpointMethods] = "true";
        }

        if (HasMethodWithAnyAttribute(type, RuntimeEntryMethodAttrNames))
        {
            typeMetadata[MetadataKeys.HasRuntimeEntryMethods] = "true";
        }

        if (entryPointMethod is not null && SymbolEqualityComparer.Default.Equals(entryPointMethod.ContainingType, type))
        {
            typeMetadata[MetadataKeys.IsEntryPointMain] = "true";
        }

        if (minimalApiHandlers.Contains(typeId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsMinimalApiHandler] = "true";
        }

        if (uiEntryPoints.Contains(typeId) || uiEntryPoints.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsUiEntryPoint] = "true";
        }

        if (xamlClasses.Contains(typeId) || xamlClasses.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsXamlClass] = "true";
        }

        if (razorComponents.Contains(typeId) || razorComponents.Contains(SymbolDependencyExtractor.GetTypeId(type)))
        {
            typeMetadata[MetadataKeys.IsRazorComponent] = "true";
        }

        if (allDiWiringServicesByRegistrar.TryGetValue(typeId, out var wiringServices) ||
            allDiWiringServicesByRegistrar.TryGetValue(SymbolDependencyExtractor.GetTypeId(type), out wiringServices))
        {
            typeMetadata[MetadataKeys.DiWiringServices] = string.Join(";", wiringServices);
        }

        if (isTestProject) typeMetadata[MetadataKeys.IsTestProject] = "true";
        if (isTestSupportProject) typeMetadata[MetadataKeys.IsTestSupportProject] = "true";
        if (isReusableLibrary) typeMetadata[MetadataKeys.IsReusableLibrary] = "true";
        if (GeneratedCodeClassifier.IsMigrationOrSnapshotType(type)) typeMetadata[MetadataKeys.IsMigration] = "true";
        if (GeneratedCodeClassifier.IsDbContextType(type)) typeMetadata[MetadataKeys.IsDbContext] = "true";
        if (GeneratedCodeClassifier.IsJsonSerializerContextType(type)) typeMetadata[MetadataKeys.IsJsonSerializerContext] = "true";
        if (GeneratedCodeClassifier.HasAnyGeneratedPart(type)) typeMetadata[MetadataKeys.HasGeneratedParts] = "true";

        if (isSyntheticTopLevel)
        {
            typeMetadata[MetadataKeys.IsSynthetic] = "true";
            typeMetadata[MetadataKeys.SyntheticKind] = "compilationUnit";
        }

        if (IsDataContainerType(type))
        {
            typeMetadata[MetadataKeys.IsDataType] = "true";
        }

        string? containingTypeId = null;
        if (type.ContainingType is not null)
        {
            var rawOuterId = GetCanonicalTypeNodeId(type.ContainingType, projectName);
            containingTypeId = collidingTypeIds?.Contains(rawOuterId) == true
                ? $"{projectName}::{rawOuterId}"
                : rawOuterId;
        }

        nodes.Add(new CodeNode(
            Id: typeId,
            Name: type.Name,
            FullName: fullName,
            Kind: NodeKind.Type,
            ProjectName: projectName,
            Namespace: ns,
            TypeKind: MapTypeKind(type),
            Accessibility: MapAccessibility(type.DeclaredAccessibility),
            IsAbstract: type.IsAbstract || type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Interface,
            IsStatic: type.IsStatic,
            Location: primaryLocation,
            LineCount: lineCount,
            CyclomaticComplexity: totalComplexity,
            ConstructorParameterCount: maxCtorParams,
            MemberCount: memberCount,
            Metadata: typeMetadata,
            CognitiveComplexity: totalCognitive,
            Lcom4: lcom4,
            ContainingTypeId: containingTypeId));

        SymbolDependencyExtractor.ExtractTypeDependencies(
            type, typeId, knownTypeIds, rootDir, getSemanticModel, edgeAggregator, options.IncludeGeneratedCode, projectNameByAssemblyName, hasUserDefinedConversions);

        if (options.IncludeMethods)
        {
            var (interfaceImplMethods, externalInterfaceImplMethods) = CollectInterfaceImplementationContracts(type, knownTypeIds, projectNameByAssemblyName);
            var debuggerDisplayMethods = SymbolDependencyExtractor.CollectDebuggerDisplayMethodNames(type);

            foreach (var method in CollectProjectMethods(type, entryPointMethod))
            {
                var impl = SymbolDependencyExtractor.ResolveImplementation(method);
                var isDelegateInvoke = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
                                       SymbolEqualityComparer.Default.Equals(type.DelegateInvokeMethod, impl);
                if (!options.IncludeGeneratedCode &&
                    !isDelegateInvoke &&
                    impl.DeclaringSyntaxReferences.Length > 0 &&
                    impl.DeclaringSyntaxReferences.All(r => GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree)) &&
                    !IsAuthoredRazorCodeMethod(impl))
                {
                    continue;
                }

                var rawMethodId = GetCanonicalMethodNodeId(impl, projectName);
                var methodId = collidingTypeIds?.Contains(fullName) == true ? $"{projectName}::{rawMethodId}" : rawMethodId;
                var (mLines, mCc, mCog) = isDelegateInvoke
                    ? (1, 1, 0)
                    : SymbolDependencyExtractor.ComputeMethodSyntaxStats(impl, options.IncludeGeneratedCode || IsAuthoredRazorCodeMethod(impl), getSemanticModel);
                var methodMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MetadataKeys.ContainingType] = typeId,
                    [MetadataKeys.MethodKind] = impl.MethodKind.ToString(),
                    [MetadataKeys.OutputKind] = outputKind
                };
                if (isReusableLibrary) methodMeta[MetadataKeys.IsReusableLibrary] = "true";
                if (isDelegateInvoke)
                {
                    methodMeta["isDelegateInvoke"] = "true";
                }
                if (debuggerDisplayMethods.Contains(impl.Name))
                {
                    methodMeta["referencedByDebuggerDisplay"] = "true";
                }

                var mAttrs = FormatAttributes(impl);
                if (!string.IsNullOrEmpty(mAttrs)) methodMeta[MetadataKeys.Attributes] = mAttrs;

                if (entryPointMethod is not null && SymbolEqualityComparer.Default.Equals(entryPointMethod, impl))
                {
                    methodMeta[MetadataKeys.IsEntryPointMain] = "true";
                }

                var implementsExternalContract = false;
                if (impl.IsOverride)
                {
                    methodMeta[MetadataKeys.IsOverride] = "true";
                    // Link override -> base virtual/abstract method so live overrides keep base virtual methods reachable in method-scope dead code
                    for (var baseMethod = impl.OverriddenMethod; baseMethod is not null; baseMethod = baseMethod.OverriddenMethod)
                    {
                        var baseMethodId = SymbolDependencyExtractor.ResolveKnownMethodId(baseMethod, knownMethodIds, projectNameByAssemblyName);
                        if (baseMethodId is not null && !string.Equals(baseMethodId, methodId, StringComparison.Ordinal))
                        {
                            SymbolDependencyExtractor.AddEdge(edgeAggregator, methodId, baseMethodId, DependencyKind.Inherits, null);
                        }
                        if (baseMethod.ContainingType is { } baseContainingType &&
                            !IsInSolutionType(baseContainingType, knownTypeIds, projectNameByAssemblyName))
                        {
                            implementsExternalContract = true;
                        }
                    }
                }

                if (impl.ExplicitInterfaceImplementations.Length > 0 || interfaceImplMethods.Contains(impl))
                {
                    methodMeta[MetadataKeys.ImplementsInterface] = "true";
                    if (externalInterfaceImplMethods.Contains(impl) ||
                        impl.ExplicitInterfaceImplementations.Any(e => e.ContainingType is { } ect && !IsInSolutionType(ect, knownTypeIds, projectNameByAssemblyName)))
                    {
                        implementsExternalContract = true;
                    }
                }

                if (methodMeta.ContainsKey(MetadataKeys.IsOverride) || methodMeta.ContainsKey(MetadataKeys.ImplementsInterface))
                {
                    methodMeta[MetadataKeys.ImplementsExternalContract] = implementsExternalContract ? "true" : "false";
                }

                if (minimalApiHandlers.Contains(methodId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetMethodId(impl)))
                {
                    methodMeta[MetadataKeys.IsMinimalApiHandler] = "true";
                }

                if (impl.MethodKind == MethodKind.Ordinary &&
                    (!impl.IsStatic || impl.Name.StartsWith("Set", StringComparison.Ordinal) || impl.Name.StartsWith("Get", StringComparison.Ordinal)) &&
                    ((xamlEventHandlers.TryGetValue(typeId, out var xamlHandlers) && xamlHandlers.Contains(impl.Name)) ||
                     (xamlEventHandlers.TryGetValue(fullName, out var fullXamlHandlers) && fullXamlHandlers.Contains(impl.Name)) ||
                     (xamlEventHandlers.TryGetValue(SymbolDependencyExtractor.GetTypeId(type), out var rawXamlHandlers) && rawXamlHandlers.Contains(impl.Name))))
                {
                    methodMeta[MetadataKeys.IsXamlEventHandler] = "true";
                }

                if (impl.MethodKind == MethodKind.Constructor)
                {
                    if (impl.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax))
                    {
                        methodMeta["isPrimaryConstructor"] = "true";
                    }
                    else if (impl.Parameters.Length == 0 &&
                             impl.DeclaringSyntaxReferences.Any(r =>
                                 r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax { Body.Statements.Count: 0, ExpressionBody: null }))
                    {
                        methodMeta["isEmptyConstructor"] = "true";
                    }
                }

                if (calledFromMemberBodyByTarget.TryGetValue(methodId, out var callerTypes) ||
                    calledFromMemberBodyByTarget.TryGetValue(SymbolDependencyExtractor.GetMethodId(impl), out callerTypes))
                {
                    methodMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", callerTypes);
                    if (callerTypes.Contains(typeId))
                    {
                        methodMeta[MetadataKeys.CalledFromMemberBody] = "true";
                    }
                }

                var methodLocation = isSyntheticTopLevel && impl.Name == "<Main>$"
                    ? GetTopLevelMainLocation(type, rootDir, options.IncludeGeneratedCode) ?? primaryLocation
                    : SymbolDependencyExtractor.GetPrimaryLocation(impl, rootDir, options.IncludeGeneratedCode || IsAuthoredRazorCodeMethod(impl)) ?? primaryLocation;

                nodes.Add(new CodeNode(
                    Id: methodId,
                    Name: impl.MethodKind == MethodKind.StaticConstructor ? ".cctor" : impl.Name,
                    FullName: methodId,
                    Kind: NodeKind.Method,
                    ProjectName: projectName,
                    Namespace: ns,
                    Accessibility: MapAccessibility(impl.DeclaredAccessibility),
                    IsAbstract: impl.IsAbstract,
                    IsStatic: impl.IsStatic,
                    Location: methodLocation,
                    LineCount: mLines,
                    CyclomaticComplexity: mCc,
                    ConstructorParameterCount: impl.MethodKind == MethodKind.Constructor ? impl.Parameters.Length : 0,
                    Metadata: methodMeta,
                    CognitiveComplexity: mCog,
                    ContainingTypeId: typeId));

                SymbolDependencyExtractor.ExtractMethodDependencies(
                    impl, methodId, knownMethodIds, rootDir, getSemanticModel, edgeAggregator, projectNameByAssemblyName, hasUserDefinedConversions);
            }

            if (isSyntheticTopLevel)
            {
                foreach (var (lfSyntax, lfSymbol, semModel) in CollectTopLevelLocalFunctions(type, getSemanticModel, options.IncludeGeneratedCode))
                {
                    var rawLfId = GetCanonicalMethodNodeId(lfSymbol, projectName);
                    var lfMethodId = collidingTypeIds?.Contains(fullName) == true ? $"{projectName}::{rawLfId}" : rawLfId;
                    var lfSpan = lfSyntax.GetLocation().GetLineSpan();
                    var lfLines = Math.Max(1, lfSpan.EndLinePosition.Line - lfSpan.StartLinePosition.Line + 1);
                    var lfCc = CyclomaticComplexityWalker.Calculate(lfSyntax);
                    var lfCog = CognitiveComplexityWalker.Calculate(lfSyntax, lfSymbol.Name, lfSymbol.Parameters.Length, semModel, lfSymbol);
                    var lfMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [MetadataKeys.ContainingType] = typeId,
                        [MetadataKeys.MethodKind] = "LocalFunction",
                        [MetadataKeys.OutputKind] = outputKind
                    };
                    if (isReusableLibrary) lfMeta[MetadataKeys.IsReusableLibrary] = "true";
                    var lfAttrs = FormatAttributes(lfSymbol);
                    if (!string.IsNullOrEmpty(lfAttrs)) lfMeta[MetadataKeys.Attributes] = lfAttrs;
                    if (minimalApiHandlers.Contains(lfMethodId) || minimalApiHandlers.Contains(SymbolDependencyExtractor.GetMethodId(lfSymbol)))
                    {
                        lfMeta[MetadataKeys.IsMinimalApiHandler] = "true";
                    }
                    if (calledFromMemberBodyByTarget.TryGetValue(lfMethodId, out var lfCallers) ||
                        calledFromMemberBodyByTarget.TryGetValue(SymbolDependencyExtractor.GetMethodId(lfSymbol), out lfCallers))
                    {
                        lfMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", lfCallers);
                        if (lfCallers.Contains(typeId))
                        {
                            lfMeta[MetadataKeys.CalledFromMemberBody] = "true";
                        }
                    }

                    nodes.Add(new CodeNode(
                        Id: lfMethodId,
                        Name: lfSymbol.Name,
                        FullName: lfMethodId,
                        Kind: NodeKind.Method,
                        ProjectName: projectName,
                        Namespace: ns,
                        Accessibility: AccessibilityKind.Private,
                        IsAbstract: false,
                        IsStatic: lfSymbol.IsStatic,
                        Location: SymbolDependencyExtractor.ToSourceLocation(lfSyntax.GetLocation(), rootDir) ?? primaryLocation,
                        LineCount: lfLines,
                        CyclomaticComplexity: lfCc,
                        ConstructorParameterCount: 0,
                        Metadata: lfMeta,
                        CognitiveComplexity: lfCog,
                        ContainingTypeId: typeId));

                    SymbolDependencyExtractor.ExtractLocalFunctionDependencies(
                        lfSyntax, lfMethodId, knownMethodIds, rootDir, semModel, edgeAggregator, projectNameByAssemblyName, hasUserDefinedConversions);
                }
            }
        }
    }

    private static List<(Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax Syntax, IMethodSymbol Symbol, SemanticModel SemanticModel)> CollectTopLevelLocalFunctions(
        INamedTypeSymbol type,
        Func<SyntaxTree, SemanticModel> getSemanticModel,
        bool includeGenerated)
    {
        var results = new List<(Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax, IMethodSymbol, SemanticModel)>();
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }
            if (syntaxRef.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                continue;
            }
            var sm = getSemanticModel(syntaxRef.SyntaxTree);
            foreach (var gs in cu.Members.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>())
            {
                if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs))
                {
                    continue;
                }
                if (gs.Statement is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax lf &&
                    sm.GetDeclaredSymbol(lf) is IMethodSymbol lfSymbol)
                {
                    results.Add((lf, lfSymbol, sm));
                }
            }
        }
        return results;
    }

    private static SourceLocation? GetTopLevelProgramLocation(
        INamedTypeSymbol type,
        string rootDir,
        bool includeGenerated)
    {
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }
            if (syntaxRef.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                var firstGlobal = cu.Members
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>()
                    .FirstOrDefault(gs => includeGenerated || !GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs));
                if (firstGlobal is not null)
                {
                    return SymbolDependencyExtractor.ToSourceLocation(firstGlobal.GetLocation(), rootDir);
                }
            }
        }
        return null;
    }

    private static SourceLocation? GetTopLevelMainLocation(
        INamedTypeSymbol type,
        string rootDir,
        bool includeGenerated)
    {
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            if (!includeGenerated && GeneratedCodeClassifier.IsGeneratedSyntaxTree(syntaxRef.SyntaxTree))
            {
                continue;
            }
            if (syntaxRef.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax cu)
            {
                var firstMainStmt = cu.Members
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>()
                    .FirstOrDefault(gs =>
                        gs.Statement is not Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax &&
                        (includeGenerated || !GeneratedCodeClassifier.IsGeneratedSyntaxNode(gs)));
                if (firstMainStmt is not null)
                {
                    return SymbolDependencyExtractor.ToSourceLocation(firstMainStmt.GetLocation(), rootDir);
                }
            }
        }
        return GetTopLevelProgramLocation(type, rootDir, includeGenerated);
    }

    private static bool IsAuthoredRazorCodeMethod(IMethodSymbol method)
    {
        if (method.MethodKind != MethodKind.Ordinary ||
            string.Equals(method.Name, "BuildRenderTree", StringComparison.Ordinal) ||
            method.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        if (!method.DeclaringSyntaxReferences.Any(r => GeneratedCodeClassifier.IsRazorGeneratedFilePath(r.SyntaxTree.FilePath)))
        {
            return false;
        }

        return method.Locations.Any(loc =>
        {
            if (!loc.IsInSource) return false;
            var mappedPath = loc.GetMappedLineSpan().Path;
            return !string.IsNullOrWhiteSpace(mappedPath) &&
                   (mappedPath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ||
                    mappedPath.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase));
        });
    }

    private static IEnumerable<IMethodSymbol> CollectProjectMethods(INamedTypeSymbol type, IMethodSymbol? entryPointMethod)
    {
        var list = SymbolDependencyExtractor.GetEffectiveMembers(type)
            .OfType<IMethodSymbol>()
            .Where(SymbolDependencyExtractor.IsTrackableMethod)
            .ToList();

        if (type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
            type.DelegateInvokeMethod is { } delegateInvoke &&
            !list.Contains(delegateInvoke, SymbolEqualityComparer.Default))
        {
            list.Add(delegateInvoke);
        }

        if (entryPointMethod is not null &&
            SymbolEqualityComparer.Default.Equals(entryPointMethod.ContainingType, type) &&
            entryPointMethod.DeclaringSyntaxReferences.Length > 0 &&
            !list.Contains(entryPointMethod, SymbolEqualityComparer.Default))
        {
            list.Add(entryPointMethod);
        }

        return list;
    }

    private static (HashSet<ISymbol> AllImpls, HashSet<ISymbol> ExternalImpls) CollectInterfaceImplementationContracts(
        INamedTypeSymbol type,
        HashSet<string> knownTypeIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var allImpls = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var externalImpls = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var iface in type.AllInterfaces)
        {
            var isExternalIface = !IsInSolutionType(iface, knownTypeIds, projectNameByAssemblyName);
            foreach (var member in iface.GetMembers().OfType<IMethodSymbol>())
            {
                var impl = type.FindImplementationForInterfaceMember(member);
                if (impl is not null)
                {
                    allImpls.Add(impl);
                    if (isExternalIface)
                    {
                        externalImpls.Add(impl);
                    }
                }
            }
        }
        return (allImpls, externalImpls);
    }

    private static bool IsInSolutionType(
        INamedTypeSymbol type,
        HashSet<string> knownTypeIds,
        IReadOnlyDictionary<string, string>? projectNameByAssemblyName = null)
    {
        var rawId = SymbolDependencyExtractor.GetTypeId(type);
        if (knownTypeIds.Contains(rawId)) return true;
        var origId = SymbolDependencyExtractor.GetTypeId(type.OriginalDefinition);
        if (knownTypeIds.Contains(origId)) return true;

        if (projectNameByAssemblyName is not null &&
            type.OriginalDefinition.ContainingAssembly?.Name is { } asmName &&
            projectNameByAssemblyName.TryGetValue(asmName, out var projName))
        {
            if (knownTypeIds.Contains($"{projName}::{rawId}") ||
                knownTypeIds.Contains($"{projName}::{origId}"))
            {
                return true;
            }
        }

        return false;
    }

    private static string FormatAttributes(ISymbol symbol)
    {
        var attrs = symbol.GetAttributes()
            .Select(a => a.AttributeClass?.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.Ordinal);
        return string.Join(",", attrs);
    }

    private static readonly HashSet<string> RuntimeEntryMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ModuleInitializerAttribute", "ModuleInitializer",
        "UnmanagedCallersOnlyAttribute", "UnmanagedCallersOnly"
    };

    private static readonly HashSet<string> TestMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "FactAttribute", "TheoryAttribute", "TestAttribute", "TestCaseAttribute",
        "TestCaseSourceAttribute", "TestMethodAttribute", "DataTestMethodAttribute"
    };

    private static readonly HashSet<string> BenchmarkMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "BenchmarkAttribute", "GlobalSetupAttribute", "GlobalCleanupAttribute",
        "IterationSetupAttribute", "IterationCleanupAttribute"
    };

    private static readonly HashSet<string> EndpointMethodAttrNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HttpGetAttribute", "HttpPostAttribute", "HttpPutAttribute", "HttpDeleteAttribute",
        "HttpPatchAttribute", "HttpHeadAttribute", "HttpOptionsAttribute", "AcceptVerbsAttribute",
        "RouteAttribute", "McpServerToolAttribute", "McpServerPromptAttribute", "McpServerResourceAttribute"
    };

    private static bool IsDataContainerType(INamedTypeSymbol type)
    {
        if (type.IsRecord)
        {
            return true;
        }

        if (type.IsStatic || type.IsAbstract ||
            type.TypeKind is not (Microsoft.CodeAnalysis.TypeKind.Class or Microsoft.CodeAnalysis.TypeKind.Struct))
        {
            return false;
        }

        var hasDataMembers = false;
        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared || member.IsStatic)
            {
                continue;
            }

            if (member is IPropertySymbol or IFieldSymbol)
            {
                hasDataMembers = true;
            }
            else if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation })
            {
                return false;
            }
        }

        return hasDataMembers;
    }

    private static bool IsSynthesizedTopLevelProgram(INamedTypeSymbol type) =>
        type.ContainingNamespace.IsGlobalNamespace &&
        type.Name == "Program" &&
        (type.IsImplicitlyDeclared ||
         type.GetMembers("<Main>$").Length > 0 ||
         type.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax));

    private static string GetCanonicalTypeNodeId(INamedTypeSymbol type, string projectName)
    {
        if (IsSynthesizedTopLevelProgram(type))
        {
            return $"{projectName}.Program";
        }
        return SymbolDependencyExtractor.GetTypeId(type);
    }

    private static string GetCanonicalMethodNodeId(IMethodSymbol method, string projectName)
    {
        var raw = SymbolDependencyExtractor.GetMethodId(method);
        if (method.ContainingType is not null && IsSynthesizedTopLevelProgram(method.ContainingType))
        {
            return $"{projectName}.{raw}";
        }
        return raw;
    }

    private static bool HasMethodWithAnyAttribute(INamedTypeSymbol type, HashSet<string> attrNames) =>
        type.GetMembers().OfType<IMethodSymbol>().Any(m =>
            m.GetAttributes().Any(a => a.AttributeClass?.Name is { } name && attrNames.Contains(name)));

    private static string FormatBaseTypesAndInterfaces(INamedTypeSymbol type)
    {
        var list = new List<string>();
        for (var b = type.BaseType; b is not null && b.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); b = b.BaseType)
        {
            list.Add(SymbolDependencyExtractor.GetTypeId(b));
        }

        foreach (var iface in type.AllInterfaces)
        {
            list.Add(SymbolDependencyExtractor.GetTypeId(iface));
        }

        // Semicolon delimiter avoids splitting multi-parameter generic types like IHandler<TReq, TRes>
        return string.Join(";", list.Distinct(StringComparer.Ordinal));
    }

    private static (string ChosenParams, string? AllCtorParamSets, string? ActivatorCtorParams) FormatDiConstructorParamTypes(INamedTypeSymbol type)
    {
        if (type.IsAbstract || type.IsStatic ||
            type.TypeKind is Microsoft.CodeAnalysis.TypeKind.Interface or Microsoft.CodeAnalysis.TypeKind.Enum or Microsoft.CodeAnalysis.TypeKind.Delegate)
        {
            return (string.Empty, null, null);
        }

        var ctors = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
            .ToList();
        if (ctors.Count == 0)
        {
            return (string.Empty, null, null);
        }

        static string FormatSingleCtor(IMethodSymbol ctor)
        {
            var paramTypeIds = new List<string>();
            foreach (var param in ctor.Parameters)
            {
                var serviceKey = TryGetFromKeyedServicesKey(param);
                CollectInjectedTypeIds(param.Type, paramTypeIds, isCollection: false, serviceKey, isOptional: param.HasExplicitDefaultValue);
            }
            return string.Join(";", paramTypeIds.Distinct(StringComparer.Ordinal));
        }

        var activatorCtor = ctors
            .Where(c => c.GetAttributes().Any(a => a.AttributeClass?.Name == "ActivatorUtilitiesConstructorAttribute"))
            .OrderByDescending(c => c.Parameters.Length)
            .FirstOrDefault();
        var activatorParams = activatorCtor is not null ? FormatSingleCtor(activatorCtor) : null;

        var publicCtors = ctors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .OrderByDescending(c => c.Parameters.Length)
            .ToList();
        var orderedCandidates = publicCtors.Count > 0
            ? publicCtors
            : ctors.OrderByDescending(c => c.Parameters.Length).ToList();

        var formattedSets = orderedCandidates.Select(FormatSingleCtor).ToList();
        return (formattedSets[0], formattedSets.Count > 1 ? string.Join("||", formattedSets) : null, activatorParams);
    }

    private static string? TryGetFromKeyedServicesKey(IParameterSymbol param)
    {
        foreach (var attr in param.GetAttributes())
        {
            var attrName = attr.AttributeClass?.Name;
            if (!string.Equals(attrName, "FromKeyedServicesAttribute", StringComparison.Ordinal) &&
                !string.Equals(attrName, "FromKeyedServices", StringComparison.Ordinal))
            {
                continue;
            }

            if (attr.ConstructorArguments.Length > 0)
            {
                var arg = attr.ConstructorArguments[0];
                if (arg.Kind != TypedConstantKind.Error)
                {
                    if (arg.IsNull)
                    {
                        return null;
                    }
                    return DiRegistrationExtractor.FormatServiceKeyConstant(arg.Value, arg.Type);
                }
            }

            if (attr.ApplicationSyntaxReference?.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.AttributeSyntax attrSyntax &&
                attrSyntax.ArgumentList?.Arguments.Count > 0)
            {
                var rawExpr = attrSyntax.ArgumentList.Arguments[0].Expression.ToString().Trim();
                if (rawExpr.Equals("null", StringComparison.Ordinal))
                {
                    return null;
                }
                if (rawExpr.Equals("KeyedService.AnyKey", StringComparison.Ordinal) ||
                    rawExpr.EndsWith(".KeyedService.AnyKey", StringComparison.Ordinal))
                {
                    return "<any-key>";
                }
                return rawExpr.Trim('"');
            }

            return "<keyed>";
        }

        return null;
    }

    private static string EscapeServiceKey(string key) =>
        key.Replace("%", "%25", StringComparison.Ordinal)
           .Replace(";", "%3B", StringComparison.Ordinal)
           .Replace("|", "%7C", StringComparison.Ordinal);

    private static void CollectInjectedTypeIds(ITypeSymbol type, List<string> target, bool isCollection, string? serviceKey, bool isOptional = false)
    {
        if (type is not INamedTypeSymbol named)
        {
            return;
        }

        if (named.IsGenericType && named.TypeArguments.Length == 1 && named.Name == "IEnumerable")
        {
            CollectInjectedTypeIds(named.TypeArguments[0], target, isCollection: true, serviceKey, isOptional);
            return;
        }

        var id = SymbolDependencyExtractor.GetConstructedTypeId(named);
        var core = serviceKey is not null ? $"key:{EscapeServiceKey(serviceKey)}|{id}" : id;
        var withCollection = isCollection ? $"many:{core}" : core;
        target.Add(isOptional ? $"opt:{withCollection}" : withCollection);
    }

    private static void ApplyMethodSummaryMetadata(Dictionary<string, string> metadata, IReadOnlyList<MethodSummaryInfo> methods)
    {
        if (methods.Count == 0)
        {
            return;
        }

        var peakCc = methods
            .Where(m => m.CyclomaticComplexity > 0)
            .OrderByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;
        if (!string.IsNullOrEmpty(peakCc))
        {
            metadata[MetadataKeys.PeakComplexityMethod] = peakCc;
        }

        var peakCog = methods
            .Where(m => m.CognitiveComplexity > 0)
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .FirstOrDefault()?.Name;
        if (!string.IsNullOrEmpty(peakCog))
        {
            metadata[MetadataKeys.PeakCognitiveMethod] = peakCog;
        }

        var top10 = methods
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.NodeId, StringComparer.Ordinal)
            .Take(10)
            .ToList();
        if (top10.Count > 0)
        {
            metadata[MetadataKeys.TopMethods] = JsonSerializer.Serialize(top10);
        }
    }

    private static CodeNode CreateNamespaceNode(string ns, string projectName) =>
        new(
            Id: $"ns:{ns}",
            Name: ns.Contains('.') ? ns[(ns.LastIndexOf('.') + 1)..] : ns,
            FullName: ns,
            Kind: NodeKind.Namespace,
            ProjectName: projectName,
            Namespace: ns);

    private static bool IsImplicitlyCompiledDocument(Project project, string projDir, string fullPath)
    {
        var csprojPath = project.FilePath;
        if (string.IsNullOrWhiteSpace(csprojPath) || !File.Exists(csprojPath))
        {
            // Conservative fallback: without project metadata, do not inject a new document into the warm solution.
            return false;
        }

        try
        {
            var inputs = new List<string> { csprojPath };
            inputs.AddRange(CsprojMetadataReader.FindAncestorMsBuildFiles(csprojPath));
            inputs.AddRange(CsprojMetadataReader.ReadImportedProjectFiles(csprojPath));

            var defaultCompileItems = true;
            var includePatterns = new List<string>();
            var removePatterns = new List<string>();

            var unknownRemovePattern = false;
            foreach (var input in inputs.Distinct(PathKeyComparer))
            {
                if (!File.Exists(input)) continue;
                XDocument document;
                try
                {
                    document = XDocument.Load(input);
                }
                catch
                {
                    continue;
                }

                var isProjectFile = string.Equals(input, csprojPath, PathComparison);
                foreach (var element in document.Descendants())
                {
                    if (element.Name.LocalName.Equals("EnableDefaultCompileItems", StringComparison.OrdinalIgnoreCase) ||
                        element.Name.LocalName.Equals("EnableDefaultItems", StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = element.Value.Trim();
                        if (raw.Contains("$(", StringComparison.Ordinal) ||
                            (bool.TryParse(raw, out var enabled) && !enabled))
                        {
                            defaultCompileItems = false;
                        }
                        continue;
                    }

                    if (!element.Name.LocalName.Equals("Compile", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var include = (string?)element.Attribute("Include");
                    if (isProjectFile &&
                        !string.IsNullOrWhiteSpace(include) &&
                        !HasCondition(element))
                    {
                        includePatterns.AddRange(include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    }

                    var remove = (string?)element.Attribute("Remove");
                    if (!string.IsNullOrWhiteSpace(remove))
                    {
                        var patterns = remove.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (patterns.Any(p => p.Contains("$(", StringComparison.Ordinal)))
                        {
                            unknownRemovePattern = true;
                        }
                        removePatterns.AddRange(patterns);
                    }

                    var exclude = (string?)element.Attribute("Exclude");
                    if (!string.IsNullOrWhiteSpace(exclude))
                    {
                        var patterns = exclude.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        if (patterns.Any(p => p.Contains("$(", StringComparison.Ordinal)))
                        {
                            unknownRemovePattern = true;
                        }
                        removePatterns.AddRange(patterns);
                    }
                }
            }

            if (unknownRemovePattern)
            {
                return false;
            }

            var relativePath = Path.GetRelativePath(projDir, fullPath).Replace('\\', '/');
            if (removePatterns.Any(pattern => GlobMatches(relativePath, pattern)))
            {
                return false;
            }

            if (defaultCompileItems)
            {
                return true;
            }

            return includePatterns.Any(pattern => GlobMatches(relativePath, pattern));
        }
        catch
        {
            return false;
        }
    }

    private static bool HasCondition(XElement element)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            if (current.Attribute("Condition") is not null)
            {
                return true;
            }
        }
        return false;
    }

    private static bool GlobMatches(string relativePath, string rawPattern)
    {
        var pattern = rawPattern.Trim();
        if (pattern.Length == 0 || pattern.Contains("$(", StringComparison.Ordinal))
        {
            return false;
        }

        pattern = pattern.Replace('\\', '/');
        if (pattern.StartsWith("./", StringComparison.Ordinal))
        {
            pattern = pattern[2..];
        }
        if (pattern.StartsWith('/'))
        {
            return false;
        }

        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        i++;
                        regex.Append("(?:.*/)?");
                    }
                    else
                    {
                        regex.Append(".*");
                    }
                }
                else
                {
                    regex.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }
        regex.Append('$');
        return Regex.IsMatch(relativePath, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool HasStructuralChange(IReadOnlySet<string> changedFilePaths) =>
        changedFilePaths.Any(path =>
        {
            var ext = Path.GetExtension(path);
            var fileName = Path.GetFileName(path);
            return ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".targets", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".razor", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cshtml", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".axaml", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals("project.assets.json", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals("global.json", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase);
        });

    private static (HashSet<string> DirtyProjects, bool HasUnmappedProductionChange) FindDirtyProjectsWithDependents(
        CodeGraph previousGraph,
        string rootDir,
        IReadOnlySet<string> changedFilePaths,
        bool includeTestProjects)
    {
        var projectDirs = previousGraph.Projects
            .Select(p =>
            {
                var fullCsproj = Path.GetFullPath(Path.Combine(rootDir, p.FilePath));
                var dir = Path.GetDirectoryName(fullCsproj) ?? rootDir;
                if (!dir.EndsWith(Path.DirectorySeparatorChar))
                {
                    dir += Path.DirectorySeparatorChar;
                }
                return (p.Name, Dir: dir);
            })
            .OrderByDescending(x => x.Dir.Length)
            .ToList();

        var dirty = new HashSet<string>(StringComparer.Ordinal);
        foreach (var changed in changedFilePaths)
        {
            var full = Path.GetFullPath(changed);
            var owner = projectDirs.FirstOrDefault(p => full.StartsWith(p.Dir, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(owner.Name))
            {
                // If test projects are excluded and this file lives inside a test project directory, ignore it
                if (!includeTestProjects && IsInsideExcludedTestProject(full, rootDir))
                {
                    continue;
                }
                return (dirty, true);
            }
            dirty.Add(owner.Name);
        }

        var reverseRefs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var proj in previousGraph.Projects)
        {
            foreach (var r in proj.ProjectReferences)
            {
                if (!reverseRefs.TryGetValue(r, out var dependents))
                {
                    dependents = [];
                    reverseRefs[r] = dependents;
                }
                dependents.Add(proj.Name);
            }
        }

        var queue = new Queue<string>(dirty);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!reverseRefs.TryGetValue(current, out var dependents))
            {
                continue;
            }
            foreach (var dep in dependents)
            {
                if (dirty.Add(dep))
                {
                    queue.Enqueue(dep);
                }
            }
        }

        return (dirty, false);
    }

    private static bool IsInsideExcludedTestProject(string filePath, string rootDir)
    {
        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
        var dir = Path.GetDirectoryName(filePath);
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (Directory.Exists(dir))
            {
                var csproj = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (csproj is not null)
                {
                    var name = Path.GetFileNameWithoutExtension(csproj);
                    var meta = new Dictionary<string, CsprojMetadata>(StringComparer.OrdinalIgnoreCase)
                    {
                        [csproj] = CsprojMetadataReader.Read(csproj)
                    };
                    return CsprojMetadataReader.IsTestProject(name, csproj, meta) ||
                           CsprojMetadataReader.IsAuxiliaryProject(name, csproj, rootDir, meta);
                }
            }

            if (Path.TrimEndingDirectorySeparator(dir).Equals(normRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }

        return false;
    }

    private static List<string> ParseSlnxProjectPaths(string slnxPath, List<ExtractionDiagnostic> diagnostics)
    {
        var baseDir = Path.GetDirectoryName(slnxPath) ?? Directory.GetCurrentDirectory();
        var doc = XDocument.Load(slnxPath);
        var projectPaths = doc.Descendants()
            .Where(e => e.Name.LocalName.Equals("Project", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Attribute("Path")?.Value)
            .Where(p => !string.IsNullOrWhiteSpace(p) && p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFullPath(Path.Combine(baseDir, p!.Replace('\\', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existing = new List<string>();
        foreach (var path in projectPaths)
        {
            if (!File.Exists(path))
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Warning,
                    $"Project listed in .slnx not found: {path}",
                    slnxPath));
                continue;
            }
            existing.Add(path);
        }

        return existing;
    }

    private static ArchitectureSnapshot CreateSnapshot(string resolvedTarget, CodeGraph graph) =>
        new(
            SnapshotId: $"snap-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}",
            TargetPath: resolvedTarget,
            CapturedAt: DateTimeOffset.UtcNow,
            Graph: graph);

    public static string ResolveTargetFile(string targetPath, List<ExtractionDiagnostic>? diagnostics = null)
    {
        var fullPath = Path.GetFullPath(targetPath);
        if (File.Exists(fullPath))
        {
            var ext = Path.GetExtension(fullPath);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"The Roslyn backend requires C# source files (.slnx, .sln, .csproj, or a source directory), not a compiled binary ('{fullPath}'). Use backend 'auto' or 'il' instead.");
            }
            return fullPath;
        }

        if (!Directory.Exists(fullPath))
        {
            throw new FileNotFoundException($"Target path does not exist: '{fullPath}'.", fullPath);
        }

        var slnxFiles = Directory.GetFiles(fullPath, "*.slnx", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var slnFiles = Directory.GetFiles(fullPath, "*.sln", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (slnxFiles.Length > 0 || slnFiles.Length > 0)
        {
            var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
            var preferred = slnxFiles.Length > 0 ? slnxFiles : slnFiles;
            var chosen = preferred.FirstOrDefault(f =>
                Path.GetFileNameWithoutExtension(f).Equals(dirName, StringComparison.OrdinalIgnoreCase))
                ?? preferred[0];
            var allSolutions = slnxFiles.Concat(slnFiles).ToArray();
            if (allSolutions.Length > 1)
            {
                var others = allSolutions.Where(f => !string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFileName);
                diagnostics?.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Warning,
                    $"Multiple solution files found in '{fullPath}'; selected '{Path.GetFileName(chosen)}' (ignored: {string.Join(", ", others)}). Pass the explicit solution file path to analyze a different solution."));
            }
            return chosen;
        }

        var csprojs = Directory.GetFiles(fullPath, "*.csproj", SearchOption.TopDirectoryOnly);
        if (csprojs.Length == 1) return csprojs[0];
        if (csprojs.Length > 1) return fullPath;

        // Check 1 level deep in standard source folders (src/, Source/) for a .slnx/.sln
        // (e.g. Bogus/Source/Bogus.sln) before falling back to recursive scanning.
        if (TryFindShallowSourceSolution(fullPath, diagnostics) is { } shallowSln)
        {
            return shallowSln;
        }

        // Fall back to recursive discovery (e.g., passing 'src/' subdirectory)
        var nestedSlnx = FindRecursiveSourceFiles(fullPath, "*.slnx");
        if (nestedSlnx.Count == 1) return nestedSlnx[0];

        var nestedSln = FindRecursiveSourceFiles(fullPath, "*.sln");
        if (nestedSln.Count == 1) return nestedSln[0];

        var nestedCsprojs = FindRecursiveSourceFiles(fullPath, "*.csproj");
        if (nestedCsprojs.Count == 1) return nestedCsprojs[0];
        if (nestedCsprojs.Count > 1) return fullPath;

        if (Directory.GetFiles(fullPath, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(fullPath, "*.exe", SearchOption.TopDirectoryOnly).Length > 0)
        {
            throw new NotSupportedException(
                $"The Roslyn backend requires C# source files (.slnx, .sln, .csproj, or a source directory), not a compiled binary directory ('{fullPath}'). Use backend 'auto' or 'il' instead.");
        }

        throw new FileNotFoundException($"No .slnx, .sln, or .csproj file found in directory '{fullPath}'.", fullPath);
    }

    private static string? TryFindShallowSourceSolution(string rootDir, List<ExtractionDiagnostic>? diagnostics)
    {
        var slnxFiles = new List<string>();
        var slnFiles = new List<string>();
        var seenDirs = new HashSet<string>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        try
        {
            foreach (var subDir in Directory.GetDirectories(rootDir))
            {
                var subName = Path.GetFileName(subDir);
                if (!subName.Equals("src", StringComparison.OrdinalIgnoreCase) &&
                    !subName.Equals("Source", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!seenDirs.Add(Path.GetFullPath(subDir)))
                {
                    continue;
                }

                slnxFiles.AddRange(Directory.GetFiles(subDir, "*.slnx", SearchOption.TopDirectoryOnly));
                slnFiles.AddRange(Directory.GetFiles(subDir, "*.sln", SearchOption.TopDirectoryOnly));
            }
        }
        catch
        {
            return null;
        }

        if (slnxFiles.Count == 0 && slnFiles.Count == 0)
        {
            return null;
        }

        slnxFiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        slnFiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));

        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(rootDir));
        var preferred = slnxFiles.Count > 0 ? slnxFiles : slnFiles;
        var chosen = preferred.FirstOrDefault(f =>
            Path.GetFileNameWithoutExtension(f).Equals(rootName, StringComparison.OrdinalIgnoreCase))
            ?? preferred[0];
        var allSolutions = slnxFiles.Concat(slnFiles).ToArray();
        if (allSolutions.Length > 1)
        {
            var others = allSolutions
                .Where(f => !string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetRelativePath(rootDir, f).Replace('\\', '/'));
            diagnostics?.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Warning,
                $"Multiple solution files found under source directories of '{rootDir}'; selected '{Path.GetRelativePath(rootDir, chosen).Replace('\\', '/')}' (ignored: {string.Join(", ", others)}). Pass the explicit solution file path to analyze a different solution."));
        }

        return chosen;
    }

    private static bool HasSourceTargetInDirectory(string dir)
    {
        if (Directory.GetFiles(dir, "*.slnx", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(dir, "*.sln", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly).Length > 0)
        {
            return true;
        }

        // If top-level has compiled .dll or .exe binaries and no top-level source files, let IL extractor handle it
        if (Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).Length > 0)
        {
            return false;
        }

        return FindRecursiveSourceFiles(dir, "*.slnx").Count > 0 ||
               FindRecursiveSourceFiles(dir, "*.sln").Count > 0 ||
               FindRecursiveSourceFiles(dir, "*.csproj").Count > 0;
    }

    private static List<string> FindRecursiveSourceFiles(string rootDir, string pattern)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            try
            {
                results.AddRange(Directory.GetFiles(current, pattern, SearchOption.TopDirectoryOnly));
                foreach (var sub in Directory.GetDirectories(current))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("packages", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    stack.Push(sub);
                }
            }
            catch
            {
                // Skip inaccessible directories during recursive discovery
            }
        }
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static void CollectAssemblyAttributeReferencedTypes(Compilation compilation, HashSet<string> targetSet)
    {
        static void RecordTypeSymbol(ITypeSymbol? sym, HashSet<string> targetSet)
        {
            if (sym is null) return;
            if (sym is IArrayTypeSymbol arr)
            {
                RecordTypeSymbol(arr.ElementType, targetSet);
                return;
            }
            if (sym is INamedTypeSymbol named)
            {
                if (named.Locations.Any(l => l.IsInSource))
                {
                    targetSet.Add(SymbolDependencyExtractor.GetTypeId(named));
                }
                foreach (var ta in named.TypeArguments)
                {
                    RecordTypeSymbol(ta, targetSet);
                }
            }
        }

        static void RecordTypedConstant(TypedConstant tc, HashSet<string> targetSet)
        {
            if (tc.IsNull) return;
            if (tc.Kind == TypedConstantKind.Type && tc.Value is ITypeSymbol ts)
            {
                RecordTypeSymbol(ts, targetSet);
            }
            else if (tc.Kind == TypedConstantKind.Array)
            {
                foreach (var elem in tc.Values)
                {
                    RecordTypedConstant(elem, targetSet);
                }
            }
        }

        var attrs = compilation.Assembly.GetAttributes()
            .Concat(compilation.Assembly.Modules.SelectMany(m => m.GetAttributes()));
        foreach (var attr in attrs)
        {
            RecordTypeSymbol(attr.AttributeClass, targetSet);
            foreach (var arg in attr.ConstructorArguments)
            {
                RecordTypedConstant(arg, targetSet);
            }
            foreach (var namedArg in attr.NamedArguments)
            {
                RecordTypedConstant(namedArg.Value, targetSet);
            }
        }
    }

    private static List<INamedTypeSymbol> CollectDeclaredTypes(INamespaceSymbol root, bool includeGenerated)
    {
        var result = new List<INamedTypeSymbol>();

        void VisitNamespace(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
            {
                VisitType(type);
            }

            foreach (var childNs in ns.GetNamespaceMembers())
            {
                VisitNamespace(childNs);
            }
        }

        void VisitType(INamedTypeSymbol type)
        {
            if (type.IsImplicitlyDeclared || type.IsExtension || type.Name.StartsWith("<", StringComparison.Ordinal))
            {
                return;
            }

            if (!includeGenerated && IsGeneratedOnly(type))
            {
                return;
            }

            result.Add(type);

            foreach (var nested in type.GetTypeMembers())
            {
                VisitType(nested);
            }
        }

        VisitNamespace(root);
        return result;
    }

    private static bool IsGeneratedOnly(INamedTypeSymbol type) =>
        GeneratedCodeClassifier.IsGeneratedOnlyType(type);

    private static ModelTypeKind MapTypeKind(INamedTypeSymbol type)
    {
        if (type.IsRecord)
        {
            return ModelTypeKind.Record;
        }

        return type.TypeKind switch
        {
            Microsoft.CodeAnalysis.TypeKind.Class => ModelTypeKind.Class,
            Microsoft.CodeAnalysis.TypeKind.Interface => ModelTypeKind.Interface,
            Microsoft.CodeAnalysis.TypeKind.Struct => ModelTypeKind.Struct,
            Microsoft.CodeAnalysis.TypeKind.Enum => ModelTypeKind.Enum,
            Microsoft.CodeAnalysis.TypeKind.Delegate => ModelTypeKind.Delegate,
            _ => ModelTypeKind.Unknown
        };
    }

    private static AccessibilityKind MapAccessibility(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => AccessibilityKind.Public,
        Accessibility.Internal => AccessibilityKind.Internal,
        Accessibility.Protected => AccessibilityKind.Protected,
        Accessibility.ProtectedOrInternal => AccessibilityKind.ProtectedInternal,
        Accessibility.ProtectedAndInternal => AccessibilityKind.PrivateProtected,
        _ => AccessibilityKind.Private
    };

    private async Task<ArchitectureSnapshot?> ExtractFromWarmWorkspaceAsync(
        string resolvedTarget,
        string rootDir,
        ArchitectureSnapshot previousSnapshot,
        WarmWorkspaceSession warm,
        IReadOnlySet<string> changedFilePaths,
        HashSet<string> dirtyProjectNames,
        ExtractionOptions options,
        CancellationToken cancellationToken)
    {
        // Pre-read all existing changed .cs files with FileShare.ReadWrite outside lock so IO failures leave warm state untouched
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

        var updatedDocs = 0;
        var addedDocs = 0;
        var removedDocs = 0;
        List<Project> updatedAllProjects;

        lock (warm.SyncLock)
        {
            if (warm.Solutions.Count == 0)
            {
                return null;
            }

            var stagedSolutions = new List<Solution>(warm.Solutions);
            for (var sIdx = 0; sIdx < stagedSolutions.Count; sIdx++)
            {
                var solution = stagedSolutions[sIdx];
                foreach (var (fullPath, text) in fileContents)
                {
                    var matchingDocIds = solution.Projects
                        .SelectMany(p => p.Documents)
                        .Where(d => d.FilePath is not null &&
                                    string.Equals(Path.GetFullPath(d.FilePath), fullPath, PathComparison))
                        .Select(d => d.Id)
                        .ToList();

                    if (text is not null)
                    {
                        if (matchingDocIds.Count > 0)
                        {
                            foreach (var docId in matchingDocIds)
                            {
                                solution = solution.WithDocumentText(docId, text);
                                updatedDocs++;
                            }
                        }
                        else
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

                            if (matchingProjects.Count > 0)
                            {
                                var maxLen = matchingProjects.Max(x => x.Prefix.Length);
                                foreach (var match in matchingProjects.Where(x => x.Prefix.Length == maxLen))
                                {
                                    if (!IsImplicitlyCompiledDocument(match.Project, match.ProjDir, fullPath))
                                    {
                                        continue;
                                    }

                                    var relFolder = Path.GetDirectoryName(Path.GetRelativePath(match.ProjDir, fullPath));
                                    var folders = string.IsNullOrEmpty(relFolder)
                                        ? null
                                        : relFolder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                                    var newDocId = DocumentId.CreateNewId(match.Project.Id, fileName);
                                    solution = solution.AddDocument(newDocId, fileName, text, folders, filePath: fullPath);
                                    addedDocs++;
                                }
                            }
                        }
                    }
                    else
                    {
                        foreach (var docId in matchingDocIds)
                        {
                            solution = solution.RemoveDocument(docId);
                            removedDocs++;
                        }
                    }
                }

                stagedSolutions[sIdx] = solution;
            }

            // Commit staged solutions atomically
            for (var sIdx = 0; sIdx < stagedSolutions.Count; sIdx++)
            {
                warm.Solutions[sIdx] = stagedSolutions[sIdx];
            }

            updatedAllProjects = warm.Solutions.SelectMany(s => s.Projects).ToList();
        }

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

        var diagnostics = new List<ExtractionDiagnostic>
        {
            new(ExtractionDiagnosticSeverity.Info,
                $"Incremental Roslyn Document update ({updatedDocs} updated, {addedDocs} added, {removedDocs} removed) recompiled {dirtyProjectNames.Count}/{previousSnapshot.Graph.Projects.Count} project(s): {string.Join(", ", dirtyProjectNames.OrderBy(x => x, StringComparer.Ordinal))}.",
                "IncrementalRoslynDocumentUpdate")
        };

        var (selectedWarmAll, _, warmTestProjects, warmTestSupportProjects, warmExcludedTestProjects, _) =
            SelectProjects(updatedAllProjects, warm.ProjectMetaByPath, options, diagnostics, rootDir);
        var selectedDirty = selectedWarmAll
            .Where(p => dirtyProjectNames.Contains(p.NormalizedName))
            .ToList();

        if (selectedDirty.Count < dirtyProjectNames.Count)
        {
            // Safety fallback if any expected dirty project was missing from warm solution
            return null;
        }

        var warmAssemblyNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var warmSel in selectedWarmAll)
        {
            if (!string.IsNullOrWhiteSpace(warmSel.Project.AssemblyName))
            {
                warmAssemblyNameMap.TryAdd(warmSel.Project.AssemblyName, warmSel.NormalizedName);
            }
        }

        var knownTypeIds = preservedNodes
            .Where(n => n.Kind == NodeKind.Type)
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);
        var knownMethodIds = preservedNodes
            .Where(n => n.Kind == NodeKind.Method)
            .Select(n => n.Id)
            .ToHashSet(StringComparer.Ordinal);

        var compiledDirty = await CompileAndCollectSymbolsAsync(
            selectedDirty, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);

        if (HasCollisionSetChanged(preservedNodes, compiledDirty))
        {
            return null;
        }

        StripDirtyCrossProjectMetadata(preservedNodes, dirtyProjectNames, preservedNodeIds);

        var newNodes = new List<CodeNode>(preservedNodes);
        var edgeAggregator = new Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>();
        var projectInfos = new List<ModelProjectInfo>(unaffectedProjects);
        var namespacesSeen = new HashSet<string>(StringComparer.Ordinal);
        var diRegistrations = new List<DiRegistration>(preservedDi);
        var analyzerDiagnostics = new List<AnalyzerDiagnostic>(preservedAnalyzerDiags);

        foreach (var typeNode in preservedNodes.Where(n => n.Kind == NodeKind.Type))
        {
            var ns = typeNode.Namespace ?? "(global)";
            if (namespacesSeen.Add(ns))
            {
                newNodes.Add(CreateNamespaceNode(ns, typeNode.ProjectName));
            }
        }

        var warmRawAnalyzerDiagnostics = options.IncludeAnalyzerDiagnostics &&
            RoslynAnalyzerRunner.TryGetRawBundle(previousSnapshot.Graph, out var prevWarmRawBundle) &&
            prevWarmRawBundle is not null
                ? prevWarmRawBundle.RawDiagnostics
                    .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
                    .ToList()
                : (options.IncludeAnalyzerDiagnostics ? new List<RawAnalyzerDiagnostic>() : null);

        var (_, dirtyAnalyzersLoaded, dirtyAnalyzerCategories) = await ExtractGraphElementsAsync(
            compiledDirty, warm.ProjectMetaByPath, warmTestProjects, warmTestSupportProjects, options, rootDir,
            knownTypeIds, knownMethodIds, newNodes, edgeAggregator, projectInfos, namespacesSeen,
            diRegistrations, analyzerDiagnostics, diagnostics, cancellationToken,
            extraAssemblyNameMap: warmAssemblyNameMap,
            excludedTestProjects: warmExcludedTestProjects,
            rawAnalyzerDiagnostics: warmRawAnalyzerDiagnostics);

        var mergedEdges = new List<DependencyEdge>(preservedEdges.Count + edgeAggregator.Count);
        mergedEdges.AddRange(preservedEdges);
        foreach (var kvp in edgeAggregator)
        {
            mergedEdges.Add(new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight));
        }

        var warmMergedExternalDependencies = new List<ExternalDependency>(
            previousSnapshot.Graph.ExternalDependencies.Where(d => preservedNodeIds.Contains(d.FromNodeId)));
        warmMergedExternalDependencies.AddRange(SymbolDependencyExtractor.DrainExternalDependencies(edgeAggregator));

        var incrementalLoadStatus = BuildIncrementalLoadStatus(
            previousSnapshot.Graph.LoadStatus, selectedDirty, compiledDirty, diagnostics, projectInfos, warm.ProjectMetaByPath);
        var mergedDiagnostics = MergeIncrementalDiagnostics(
            previousSnapshot.Graph.Diagnostics, dirtyProjectNames, diagnostics);

        var warmLoadedCount = previousSnapshot.Graph.AnalyzersLoadedCount ?? dirtyAnalyzersLoaded;
        var warmAvailCats = previousSnapshot.Graph.AvailableAnalyzerCategories ?? dirtyAnalyzerCategories;
        var graph = new CodeGraph(
            rootDir, newNodes, mergedEdges, projectInfos, mergedDiagnostics, diRegistrations, analyzerDiagnostics,
            loadStatus: incrementalLoadStatus,
            excludedTestProjectCount: previousSnapshot.Graph.ExcludedTestProjectCount,
            methodsIncluded: options.IncludeMethods,
            analyzersLoadedCount: warmLoadedCount,
            availableAnalyzerCategories: warmAvailCats,
            externalDependencies: warmMergedExternalDependencies);
        if (options.IncludeAnalyzerDiagnostics && warmRawAnalyzerDiagnostics is not null &&
            (unaffectedProjectSet.Count == 0 || RoslynAnalyzerRunner.TryGetRawBundle(previousSnapshot.Graph, out _)))
        {
            RoslynAnalyzerRunner.AttachRawBundle(graph, new CachedRawAnalyzerBundle(
                warmRawAnalyzerDiagnostics,
                warmLoadedCount ?? 0,
                warmAvailCats ?? []));
        }
        return CreateSnapshot(resolvedTarget, graph);
    }

    /// <summary>
    /// Detects whether any preserved project's type IDs gained or lost a cross-project name collision
    /// (which requires re-keying preserved node/edge IDs via a full extraction).
    /// </summary>
    private static bool HasCollisionSetChanged(
        List<CodeNode> preservedNodes,
        List<CompiledProject> compiledDirty)
    {
        var projectsByRawType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var preserved in preservedNodes)
        {
            if (preserved.Kind != NodeKind.Type || string.IsNullOrWhiteSpace(preserved.ProjectName)) continue;
            var sep = preserved.Id.IndexOf("::", StringComparison.Ordinal);
            var rawId = sep >= 0 ? preserved.Id[(sep + 2)..] : preserved.Id;
            if (!projectsByRawType.TryGetValue(rawId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                projectsByRawType[rawId] = set;
            }
            set.Add(preserved.ProjectName);
        }

        foreach (var cp in compiledDirty)
        {
            foreach (var t in cp.Types)
            {
                var rawId = GetCanonicalTypeNodeId(t, cp.Selected.NormalizedName);
                if (!projectsByRawType.TryGetValue(rawId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    projectsByRawType[rawId] = set;
                }
                set.Add(cp.Selected.NormalizedName);
            }
        }

        foreach (var preserved in preservedNodes)
        {
            if (preserved.Kind != NodeKind.Type) continue;
            var sep = preserved.Id.IndexOf("::", StringComparison.Ordinal);
            var isCurrentlyPrefixed = sep >= 0;
            var rawId = isCurrentlyPrefixed ? preserved.Id[(sep + 2)..] : preserved.Id;
            var shouldBePrefixed = projectsByRawType.TryGetValue(rawId, out var set) && set.Count > 1;
            if (isCurrentlyPrefixed != shouldBePrefixed)
            {
                return true;
            }
        }

        return false;
    }

    private static void StripDirtyCrossProjectMetadata(
        List<CodeNode> preservedNodes,
        HashSet<string> dirtyProjectNames,
        HashSet<string> preservedNodeIds)
    {
        static void StripProvenanceFlag(Dictionary<string, string> meta, string flagKey, string byKey, HashSet<string> dirtyProjects)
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

        for (var i = 0; i < preservedNodes.Count; i++)
        {
            var node = preservedNodes[i];
            if (node.Metadata is null) continue;

            var hasCrossProjectKeys =
                node.Metadata.ContainsKey(MetadataKeys.ReferencedByAssemblyAttribute) ||
                node.Metadata.ContainsKey(MetadataKeys.IsMinimalApiHandler) ||
                node.Metadata.ContainsKey("calledByGeneratedCode") ||
                node.Metadata.ContainsKey(MetadataKeys.CalledFromMemberBodyBy);
            if (!hasCrossProjectKeys) continue;

            var updated = new Dictionary<string, string>(node.Metadata, StringComparer.Ordinal);
            StripProvenanceFlag(updated, MetadataKeys.ReferencedByAssemblyAttribute, "referencedByAssemblyAttributeBy", dirtyProjectNames);
            StripProvenanceFlag(updated, MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", dirtyProjectNames);
            StripProvenanceFlag(updated, "calledByGeneratedCode", "calledByGeneratedCodeBy", dirtyProjectNames);

            if (updated.TryGetValue(MetadataKeys.CalledFromMemberBodyBy, out var callersRaw) && !string.IsNullOrWhiteSpace(callersRaw))
            {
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

            preservedNodes[i] = node with { Metadata = updated };
        }
    }

    private void EvictWarmSession(string warmKey)
    {
        if (_warmSessions.TryRemove(warmKey, out var old))
        {
            old.Release();
        }
    }

    private void TrimWarmSessions(string? excludeKey = null)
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
                EvictWarmSession(kvp.Key);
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

    private static string NormalizeWarmKey(string resolvedTarget, ExtractionOptions options)
    {
        return $"{resolvedTarget}|tests={options.IncludeTestProjects}|gen={options.IncludeGeneratedCode}|methods={options.IncludeMethods}|tfm={options.TargetFramework ?? string.Empty}|scanTests={options.ScanTestReferences}|analyzers={options.IncludeAnalyzerDiagnostics}";
    }

    public void Dispose()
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

    /// <summary>
    /// Ref-counted warm MSBuildWorkspace holder: never disposes workspaces while active incremental readers hold a lease.
    /// </summary>
    private sealed class WarmWorkspaceSession(
        List<MSBuildWorkspace> workspaces,
        List<Solution> solutions,
        Dictionary<string, CsprojMetadata> projectMetaByPath)
    {
        private int _refCount = 1; // Initial reference owned by _warmSessions dictionary

        public object SyncLock { get; } = new();
        public List<Solution> Solutions { get; } = solutions;
        public Dictionary<string, CsprojMetadata> ProjectMetaByPath { get; } = projectMetaByPath;
        public long LastAccessSequence { get; set; }
        public long LastAccessUtcTicks { get; set; }

        public bool TryAcquire()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                lock (SyncLock)
                {
                    foreach (var ws in workspaces)
                    {
                        try { ws.Dispose(); } catch { }
                    }
                    workspaces.Clear();
                    Solutions.Clear();
                }
            }
        }
    }

    private sealed record SelectedProject(Project Project, string NormalizedName, string? TargetFramework);
    private sealed record CompiledProject(SelectedProject Selected, Compilation Compilation, List<INamedTypeSymbol> Types, IMethodSymbol? EntryPointMethod);
}

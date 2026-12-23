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
            var resolvedTarget = RoslynTargetResolver.ResolveTargetFile(targetPath);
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
        MsBuildBootstrapper.EnsureRegistered();

        var diagnostics = new List<ExtractionDiagnostic>();
        var resolvedTarget = RoslynTargetResolver.ResolveTargetFile(targetPath, diagnostics);
        var rootDir = Directory.Exists(resolvedTarget)
            ? resolvedTarget
            : Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
        var workspaces = new List<MSBuildWorkspace>();
        var keepWorkspacesAlive = false;

        try
        {
            var (projects, allWorkspaceProjects) = await RoslynWorkspaceProjectLoader.LoadTargetProjectsAsync(
                resolvedTarget, options, diagnostics, workspaces, cancellationToken);

            var projectMetaByPath = RoslynWorkspaceProjectLoader.ReadAllCsprojMetadata(allWorkspaceProjects);
            var (selectedProjects, excludedTestCount, testProjectsSet, testSupportProjectsSet, excludedTestProjects, excludedAuxiliaryProjects) =
                RoslynWorkspaceProjectLoader.SelectProjects(projects, projectMetaByPath, options, diagnostics, rootDir);

            if (options.IncludeAnalyzerDiagnostics && options.AnalyzerCategories is { Count: > 0 })
            {
                // Validate requested categories against project AnalyzerReferences BEFORE compiling or running analyzers
                RoslynAnalyzerRunner.ValidateRequestedCategories(
                    selectedProjects.Select(s => s.Project),
                    options.AnalyzerCategories);
            }

            var knownTypeIds = new HashSet<string>(StringComparer.Ordinal);
            var knownMethodIds = new HashSet<string>(StringComparer.Ordinal);

            var compiled = await RoslynGraphBuilder.CompileAndCollectSymbolsAsync(
                selectedProjects, options, diagnostics, knownTypeIds, knownMethodIds, cancellationToken);

            var nodes = new List<CodeNode>();
            var edgeAggregator = new Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>();
            var projectInfos = new List<ModelProjectInfo>();
            var namespacesSeen = new HashSet<string>(StringComparer.Ordinal);
            var diRegistrations = new List<DiRegistration>();
            var analyzerDiagnostics = new List<AnalyzerDiagnostic>();
            var rawAnalyzerDiagnostics = new List<RawAnalyzerDiagnostic>();

            var (razorComponentCount, analyzersLoadedCount, availableAnalyzerCategories) = await RoslynGraphBuilder.ExtractGraphElementsAsync(
                compiled, projectMetaByPath, testProjectsSet, testSupportProjectsSet, options, rootDir,
                knownTypeIds, knownMethodIds, nodes, edgeAggregator, projectInfos, namespacesSeen,
                diRegistrations, analyzerDiagnostics, diagnostics, cancellationToken,
                excludedTestProjects: excludedTestProjects,
                rawAnalyzerDiagnostics: rawAnalyzerDiagnostics);

            var edges = edgeAggregator
                .Select(kvp => new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight))
                .ToList();
            var externalDependencies = SymbolDependencyExtractor.DrainExternalDependencies(edgeAggregator);

            var missingDeclaredProjects = RoslynProjectDiagnostics.FindMissingDeclaredSolutionProjects(resolvedTarget, options);
            var loadStatus = RoslynProjectDiagnostics.BuildRoslynLoadStatus(selectedProjects, compiled, diagnostics, razorComponentCount, missingDeclaredProjects, projectMetaByPath);
            RoslynProjectDiagnostics.SanitizeWorkspaceDiagnostics(diagnostics, selectedProjects, excludedTestProjects, excludedAuxiliaryProjects);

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
            return RoslynTargetResolver.CreateSnapshot(resolvedTarget, graph);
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
        var resolvedTarget = RoslynTargetResolver.ResolveTargetFile(targetPath);
        var rootDir = previousSnapshot.Graph.RootPath;
        var warmKey = NormalizeWarmKey(resolvedTarget, options);
        TrimWarmSessions();

        if (RoslynTargetResolver.HasStructuralChange(changedFilePaths))
        {
            EvictWarmSession(warmKey);
            return await ExtractAsync(targetPath, options, cancellationToken);
        }

        var (dirtyProjectNames, hasUnmappedProductionChange) =
            RoslynTargetResolver.FindDirtyProjectsWithDependents(previousSnapshot.Graph, rootDir, changedFilePaths, options.IncludeTestProjects);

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
            var (loadedDirty, allWorkspaceProjects) = await RoslynWorkspaceProjectLoader.OpenCsprojFilesAsync(
                dirtyCsprojPaths, options.TargetFramework, diagnostics, workspaces, cancellationToken);

            var projectMetaByPath = RoslynWorkspaceProjectLoader.ReadAllCsprojMetadata(allWorkspaceProjects);
            var (selectedAllDirty, _, dirtyTestProjects, dirtyTestSupportProjects, _, _) =
                RoslynWorkspaceProjectLoader.SelectProjects(loadedDirty, projectMetaByPath, options, diagnostics, rootDir);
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

            var compiledDirty = await RoslynGraphBuilder.CompileAndCollectSymbolsAsync(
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
                    newNodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(ns, typeNode.ProjectName));
                }
            }

            var rawAnalyzerDiagnostics = options.IncludeAnalyzerDiagnostics &&
                RoslynAnalyzerRunner.TryGetRawBundle(previousSnapshot.Graph, out var prevRawBundle) &&
                prevRawBundle is not null
                    ? prevRawBundle.RawDiagnostics
                        .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
                        .ToList()
                    : (options.IncludeAnalyzerDiagnostics ? new List<RawAnalyzerDiagnostic>() : null);

            var (_, dirtyAnalyzersLoaded, dirtyAnalyzerCategories) = await RoslynGraphBuilder.ExtractGraphElementsAsync(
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

            var incrementalLoadStatus = RoslynProjectDiagnostics.BuildIncrementalLoadStatus(
                previousSnapshot.Graph.LoadStatus, selectedDirty, compiledDirty, diagnostics, projectInfos, projectMetaByPath);
            var mergedDiagnostics = RoslynProjectDiagnostics.MergeIncrementalDiagnostics(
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
            return RoslynTargetResolver.CreateSnapshot(resolvedTarget, graph);
        }
        finally
        {
            foreach (var ws in workspaces)
            {
                ws.Dispose();
            }
        }
    }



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
            RoslynWorkspaceProjectLoader.SelectProjects(updatedAllProjects, warm.ProjectMetaByPath, options, diagnostics, rootDir);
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

        var compiledDirty = await RoslynGraphBuilder.CompileAndCollectSymbolsAsync(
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
                newNodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(ns, typeNode.ProjectName));
            }
        }

        var warmRawAnalyzerDiagnostics = options.IncludeAnalyzerDiagnostics &&
            RoslynAnalyzerRunner.TryGetRawBundle(previousSnapshot.Graph, out var prevWarmRawBundle) &&
            prevWarmRawBundle is not null
                ? prevWarmRawBundle.RawDiagnostics
                    .Where(d => d.ProjectName is not null && unaffectedProjectSet.Contains(d.ProjectName))
                    .ToList()
                : (options.IncludeAnalyzerDiagnostics ? new List<RawAnalyzerDiagnostic>() : null);

        var (_, dirtyAnalyzersLoaded, dirtyAnalyzerCategories) = await RoslynGraphBuilder.ExtractGraphElementsAsync(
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

        var incrementalLoadStatus = RoslynProjectDiagnostics.BuildIncrementalLoadStatus(
            previousSnapshot.Graph.LoadStatus, selectedDirty, compiledDirty, diagnostics, projectInfos, warm.ProjectMetaByPath);
        var mergedDiagnostics = RoslynProjectDiagnostics.MergeIncrementalDiagnostics(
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
        return RoslynTargetResolver.CreateSnapshot(resolvedTarget, graph);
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
                var rawId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(t, cp.Selected.NormalizedName);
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

using System.Collections.Concurrent;
using ArchLens.Model;

namespace ArchLens.Runtime;

/// <summary>
/// Thread-safe stateful cache of extracted ArchitectureSnapshots with:
/// - Tier 1: In-memory cache with automatic mtime + FileSystemWatcher invalidation
/// - Tier 2: Incremental Roslyn Document updates via IIncrementalCodeGraphExtractor
/// - Tier 3: Optional persistent SQLite cache (IPersistentGraphCache) across MCP restarts
/// - Multi-backend extractor selection (Roslyn source extractor vs fast IL/Metadata extractor).
/// </summary>
public sealed class WorkspaceSessionManager : IDisposable
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    public const int DefaultMaxCachedSessions = 8;
    public const int MaxImplicitBaselineSnapshots = 64;
    public static readonly TimeSpan DefaultSessionIdleTimeout = TimeSpan.FromMinutes(30);

    private readonly IReadOnlyList<ICodeGraphExtractor> _extractors;
    private readonly IRuntimeWorkspaceHooks _workspaceHooks;
    private readonly IPersistentGraphCache? _persistentCache;
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(PathKeyComparer);
    private readonly ConcurrentDictionary<string, ArchitectureSnapshot> _baselineSnapshots = new(PathKeyComparer);
    private readonly ConcurrentDictionary<string, byte> _explicitBaselineKeys = new(PathKeyComparer);
    private readonly ConcurrentDictionary<string, long> _baselineAccessSequences = new(PathKeyComparer);
    private readonly object _baselineSync = new();
    private readonly KeyedAsyncLock _locks = new();
    private readonly KeyedAsyncLock _targetLocks = new();
    private readonly int _maxCachedSessions;
    private readonly TimeSpan _sessionIdleTimeout;
    private readonly TimeProvider _timeProvider;
    private long _accessSequence;
    private long _baselineAccessSequence;
    private int _disposed;

    public WorkspaceSessionManager(
        IEnumerable<ICodeGraphExtractor> extractors,
        IPersistentGraphCache? persistentCache = null,
        int maxCachedSessions = DefaultMaxCachedSessions,
        TimeSpan? sessionIdleTimeout = null,
        TimeProvider? timeProvider = null,
        IRuntimeWorkspaceHooks? workspaceHooks = null)
    {
        if (maxCachedSessions < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedSessions), "At least one cached session must be allowed.");
        }

        var extractorList = extractors.ToList();
        _extractors = extractorList;
        _workspaceHooks = workspaceHooks ?? RuntimeWorkspaceHooksResolver.Resolve(extractorList);
        _persistentCache = persistentCache;
        _maxCachedSessions = maxCachedSessions;
        _sessionIdleTimeout = sessionIdleTimeout ?? DefaultSessionIdleTimeout;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Number of snapshots currently retained in the in-memory session cache.</summary>
    public int CachedSessionCount => _entries.Count;

    public async Task<ArchitectureSnapshot> GetOrLoadAsync(
        string targetPath,
        bool forceRefresh = false,
        ExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var opStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var extractor = SelectExtractor(targetPath, options);
        var opt = options ?? new ExtractionOptions();
        var key = NormalizeKey(targetPath, opt, extractor.Name, ignoreAnalyzerFilters: true);
        var requestedAnalyzerFilterSig = BuildAnalyzerFilterSignature(opt);
        using var gate = await _locks.AcquireAsync(key, cancellationToken);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var existing = GetLiveCacheEntry(key, forceRefresh);
        TrimCache(excludeKey: key);

        if (existing is not null)
        {
            var cachedResult = await TryServeExistingEntryAsync(
                key, targetPath, options, opt, existing, extractor, requestedAnalyzerFilterSig, opStart, cancellationToken);
            if (cachedResult is not null)
            {
                return cachedResult;
            }
        }

        return await LoadColdAsync(
            key, targetPath, options, opt, forceRefresh, extractor, requestedAnalyzerFilterSig, opStart, cancellationToken);
    }

    private CacheEntry? GetLiveCacheEntry(string key, bool forceRefresh)
    {
        CacheEntry? existing = null;
        if (!forceRefresh && _entries.TryGetValue(key, out var candidate))
        {
            if (IsExpired(candidate))
            {
                RemoveEntry(key, candidate);
            }
            else
            {
                existing = candidate;
                Touch(candidate);
            }
        }
        return existing;
    }

    private async Task<ArchitectureSnapshot?> TryServeExistingEntryAsync(
        string key,
        string targetPath,
        ExtractionOptions? options,
        ExtractionOptions opt,
        CacheEntry existing,
        ICodeGraphExtractor extractor,
        string requestedAnalyzerFilterSig,
        long opStart,
        CancellationToken cancellationToken)
    {
        var (changedFiles, forceFull) = existing.Tracker.ConsumeChangedFiles();
        if (!forceFull && HasNewExternalLinkedCompilePaths(existing.Tracker, existing.Snapshot))
        {
            forceFull = true;
        }
        if (!forceFull && changedFiles.Count == 0)
        {
            var warmResult = TryServeWarmEntry(existing, targetPath, options, opt, requestedAnalyzerFilterSig);
            if (warmResult is not null)
            {
                SessionTimingRecorder.RecordCacheHit(this, warmResult.Graph, extractor.Name, "memory-hit", opStart);
                return warmResult;
            }
            forceFull = true;
        }

        if (!forceFull && existing.Extractor is IIncrementalCodeGraphExtractor incremental)
        {
            return await ExtractIncrementallyAsync(
                key, targetPath, options, opt, existing, extractor, incremental,
                changedFiles, requestedAnalyzerFilterSig, opStart, cancellationToken);
        }

        existing.Tracker.MarkForceFullReload();
        return null;
    }

    private ArchitectureSnapshot? TryServeWarmEntry(
        CacheEntry existing,
        string targetPath,
        ExtractionOptions? options,
        ExtractionOptions opt,
        string requestedAnalyzerFilterSig)
    {
        if (existing.Extractor is IWarmSessionExtractor warmExtractor)
        {
            warmExtractor.TouchWarmSession(targetPath, options);
        }

        if (!opt.IncludeAnalyzerDiagnostics)
        {
            return existing.Snapshot;
        }

        if (existing.ProjectedSnapshots.TryGetValue(requestedAnalyzerFilterSig, out var cachedProjected))
        {
            return cachedProjected;
        }

        if (string.Equals(existing.AnalyzerFilterSignature, requestedAnalyzerFilterSig, StringComparison.Ordinal))
        {
            return existing.Snapshot;
        }

        // Fast path (<5ms): filter cached raw analyzer diagnostics without recompiling Roslyn analyzers!
        if (_workspaceHooks.TryReprojectAnalyzerDiagnostics(existing.Snapshot, opt, out var inMemoryProjected))
        {
            CacheProjectedSnapshot(existing, requestedAnalyzerFilterSig, inMemoryProjected);
            return inMemoryProjected;
        }

        // Entry came from persistent disk cache without raw analyzer bundle and caller changed filter params
        return null;
    }

    private async Task<ArchitectureSnapshot> ExtractIncrementallyAsync(
        string diskKey,
        string targetPath,
        ExtractionOptions? options,
        ExtractionOptions opt,
        CacheEntry existing,
        ICodeGraphExtractor extractor,
        IIncrementalCodeGraphExtractor incremental,
        IReadOnlySet<string> changedFiles,
        string requestedAnalyzerFilterSig,
        long opStart,
        CancellationToken cancellationToken)
    {
        IDisposable? targetGate = null;
        try
        {
            targetGate = await _targetLocks.AcquireAsync(
                ResolveCanonicalTargetPath(targetPath), cancellationToken);
            var updated = await incremental.ExtractIncrementalAsync(
                targetPath, existing.Snapshot, changedFiles, options, cancellationToken);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (opt.IncludeAnalyzerDiagnostics &&
                _workspaceHooks.TryReprojectAnalyzerDiagnostics(updated, opt, out var reprojected))
            {
                updated = reprojected;
            }
            existing.Snapshot = updated;
            existing.AnalyzerFilterSignature = requestedAnalyzerFilterSig;
            existing.ProjectedSnapshots.Clear();
            if (opt.IncludeAnalyzerDiagnostics)
            {
                CacheProjectedSnapshot(existing, requestedAnalyzerFilterSig, updated);
            }
            if (!(extractor.Name.Equals("IL", StringComparison.OrdinalIgnoreCase) && IsBinaryFilePath(Path.GetFullPath(targetPath))))
            {
                var expandedTracker = ExpandTrackerIfNeeded(
                    GetWatchRootDirectory(targetPath),
                    updated,
                    existing.Tracker,
                    watchBinaries: extractor.Name.Equals("IL", StringComparison.OrdinalIgnoreCase));
                if (!ReferenceEquals(expandedTracker, existing.Tracker))
                {
                    existing.Tracker.Dispose();
                    existing.Tracker = expandedTracker;
                }
            }
            Touch(existing);
            var persistStart = System.Diagnostics.Stopwatch.GetTimestamp();
            PersistToCache(diskKey, existing.Tracker, updated);
            var persistMs = System.Diagnostics.Stopwatch.GetElapsedTime(persistStart).TotalMilliseconds;
            SessionTimingRecorder.RecordLoad(this, updated.Graph, extractor.Name, "incremental", opStart, null, persistMs);
            return updated;
        }
        catch
        {
            existing.Tracker.MarkDirty(changedFiles);
            throw;
        }
        finally
        {
            targetGate?.Dispose();
        }
    }

    private async Task<ArchitectureSnapshot> LoadColdAsync(
        string key,
        string targetPath,
        ExtractionOptions? options,
        ExtractionOptions opt,
        bool forceRefresh,
        ICodeGraphExtractor extractor,
        string requestedAnalyzerFilterSig,
        long opStart,
        CancellationToken cancellationToken)
    {
        var watchBinaries = extractor.Name.Equals("IL", StringComparison.OrdinalIgnoreCase);
        var fullTargetPath = Path.GetFullPath(targetPath);
        var isSingleBinaryTarget = watchBinaries && IsBinaryFilePath(fullTargetPath);
        var initialWatchRoot = GetWatchRootDirectory(targetPath);
        var (initialRoots, initialExtras) = BuildInitialWatchScope(fullTargetPath, initialWatchRoot, isSingleBinaryTarget);
        var tracker = new FileChangeTracker(
            initialRoots,
            initialExtras,
            watchBinaries,
            enableWatchers: !isSingleBinaryTarget);
        var state = new ColdLoadState(tracker, watchBinaries, isSingleBinaryTarget, initialWatchRoot);

        try
        {
            // Tier 3: Check persistent disk cache (SQLite) on cold start using stored watched roots
            var cacheLookupStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var diskSnapshot = TryLoadFromPersistentDiskCache(key, forceRefresh, opt, state);
            var cacheLookupMs = System.Diagnostics.Stopwatch.GetElapsedTime(cacheLookupStart).TotalMilliseconds;
            if (diskSnapshot is not null)
            {
                StoreEntry(key, diskSnapshot, state.Tracker, extractor, requestedAnalyzerFilterSig);
                SessionTimingRecorder.RecordCacheHit(this, diskSnapshot.Graph, extractor.Name, "disk-hit", opStart, cacheLookupMs);
                return diskSnapshot;
            }

            ArchitectureSnapshot snapshot;
            // Serialize cold extractions per canonical target path so concurrent calls with different
            // ExtractionOptions do not open overlapping MSBuildWorkspace instances against the same .csproj/obj files.
            using var extractGate = await _targetLocks.AcquireAsync(
                ResolveCanonicalTargetPath(targetPath), cancellationToken);
            try
            {
                snapshot = await extractor.ExtractAsync(targetPath, options, cancellationToken);
            }
            catch
            {
                state.Tracker.Dispose();
                throw;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                state.Tracker.Dispose();
                throw new ObjectDisposedException(nameof(WorkspaceSessionManager));
            }

            if (!state.IsSingleBinaryTarget)
            {
                state.Tracker = ExpandTrackerIfNeeded(
                    state.InitialWatchRoot, snapshot, state.Tracker, state.WatchBinaries);
            }
            StoreEntry(key, snapshot, state.Tracker, extractor, requestedAnalyzerFilterSig);
            var persistStart = System.Diagnostics.Stopwatch.GetTimestamp();
            PersistToCache(key, state.Tracker, snapshot);
            var persistMs = System.Diagnostics.Stopwatch.GetElapsedTime(persistStart).TotalMilliseconds;
            SessionTimingRecorder.RecordLoad(this, snapshot.Graph, extractor.Name, "cold", opStart, cacheLookupMs, persistMs);
            return snapshot;
        }
        catch
        {
            state.DiskCandidateTracker?.Dispose();
            state.Tracker.Dispose();
            throw;
        }
    }

    private (List<string> Roots, List<string> Extras) BuildInitialWatchScope(
        string fullTargetPath,
        string initialWatchRoot,
        bool isSingleBinaryTarget)
    {
        var initialRoots = isSingleBinaryTarget
            ? new List<string>()
            : new List<string> { initialWatchRoot };
        var initialExtras = isSingleBinaryTarget
            ? CollectSingleBinaryFiles(fullTargetPath)
            : CollectInitialExtraFiles(fullTargetPath, initialWatchRoot);
        if (!isSingleBinaryTarget)
        {
            var discoveredScope = DiscoverPreExtractionScope(fullTargetPath, initialRoots, initialExtras);
            initialRoots = discoveredScope.Roots;
            initialExtras = discoveredScope.ExtraFiles;
        }
        return (initialRoots, initialExtras);
    }

    private ArchitectureSnapshot? TryLoadFromPersistentDiskCache(
        string diskKey,
        bool forceRefresh,
        ExtractionOptions opt,
        ColdLoadState state)
    {
        var persistentCache = _persistentCache;
        if (forceRefresh || persistentCache is null)
        {
            return null;
        }

        var evaluatedWatchedRoots = false;
        var hit = persistentCache.TryGetWithWatchedRoots(
            diskKey,
            (roots, extras) =>
            {
                evaluatedWatchedRoots = true;
                return BuildDiskCandidateFingerprint(roots, extras, state);
            },
            out var diskCached,
            out var cachedRoots,
            out var cachedExtras);

        if (!hit && !evaluatedWatchedRoots)
        {
            hit = persistentCache.TryGet(diskKey, state.Tracker.ComputeCapturedFingerprint(), out diskCached);
        }

        if (hit && diskCached is not null)
        {
            var resolvedDiskSnapshot = ResolveDiskSnapshot(diskCached, opt);
            if (resolvedDiskSnapshot is not null)
            {
                state.Tracker = AdoptDiskCacheTracker(state, cachedRoots, cachedExtras, resolvedDiskSnapshot);
                return resolvedDiskSnapshot;
            }
        }

        state.DiskCandidateTracker?.Dispose();
        state.DiskCandidateTracker = null;
        return null;
    }

    private ArchitectureSnapshot? ResolveDiskSnapshot(
        ArchitectureSnapshot diskCached,
        ExtractionOptions opt)
    {
        // Always re-project analyzer diagnostics from the cached raw bundle for the caller's profile/categories/elevation.
        // If a persistent cache entry has no raw bundle attached, fall through to fresh extraction instead of serving
        // diagnostics projected for a different profile.
        if (opt.IncludeAnalyzerDiagnostics)
        {
            return _workspaceHooks.TryReprojectAnalyzerDiagnostics(diskCached, opt, out var projected)
                ? projected
                : null;
        }
        return diskCached;
    }

    private FileChangeTracker AdoptDiskCacheTracker(
        ColdLoadState state,
        IReadOnlyList<string> cachedRoots,
        IReadOnlyList<string> cachedExtras,
        ArchitectureSnapshot resolvedDiskSnapshot)
    {
        if (state.DiskCandidateTracker is not null)
        {
            state.Tracker.Dispose();
            state.Tracker = state.DiskCandidateTracker;
            state.DiskCandidateTracker = null;
        }
        else if (!state.IsSingleBinaryTarget &&
            (cachedRoots.Count > 0 || cachedExtras.Count > 0) &&
            NeedsExpandedTracker(state.Tracker, cachedRoots.ToList(), cachedExtras.ToList()))
        {
            var expandedCacheTracker = state.Tracker.ExpandScope(cachedRoots, cachedExtras, state.WatchBinaries);
            state.Tracker.Dispose();
            state.Tracker = expandedCacheTracker;
        }

        if (!state.IsSingleBinaryTarget)
        {
            state.Tracker = ExpandTrackerIfNeeded(
                state.InitialWatchRoot, resolvedDiskSnapshot, state.Tracker, state.WatchBinaries);
        }
        return state.Tracker;
    }

    private string BuildDiskCandidateFingerprint(
        IReadOnlyList<string> roots,
        IReadOnlyList<string> extras,
        ColdLoadState state)
    {
        var hasStored = roots.Count > 0 || extras.Count > 0;
        var mergedRoots = new List<string>(hasStored ? roots : state.Tracker.RootDirectories);
        var seenRoots = new HashSet<string>(mergedRoots, PathKeyComparer);
        var mergedExtras = new HashSet<string>(hasStored ? extras : state.Tracker.ExtraFiles, PathKeyComparer);
        // Re-scan ancestor build/config files and linked <Compile Include> wildcards so newly created
        // ancestor props/.editorconfig or external linked source directories invalidate warm cache entries.
        if (!state.IsSingleBinaryTarget)
        {
            MergeAncestorBuildInputs(mergedRoots, seenRoots, mergedExtras);
        }
        // Fingerprint and tracker must come from the same scan so an edit between
        // validation and tracker construction can neither be baselined nor silently ignored.
        var candidate = new FileChangeTracker(
            mergedRoots,
            mergedExtras.ToList(),
            state.WatchBinaries,
            enableWatchers: !state.IsSingleBinaryTarget);
        state.DiskCandidateTracker?.Dispose();
        state.DiskCandidateTracker = candidate;
        return candidate.ComputeCapturedFingerprint();
    }

    private void MergeAncestorBuildInputs(
        List<string> mergedRoots,
        HashSet<string> seenRoots,
        HashSet<string> mergedExtras)
    {
        var baseRoots = mergedRoots.ToList();
        foreach (var root in baseRoots)
        {
            foreach (var file in _workspaceHooks.FindAncestorMsBuildFiles(root)) mergedExtras.Add(file);
            foreach (var file in _workspaceHooks.FindAncestorEditorConfigs(root)) mergedExtras.Add(file);
            if (Directory.Exists(root))
            {
                ScanAllCsprojsUnderRoot(root, mergedRoots, seenRoots, mergedExtras);
            }
        }
    }

    private void ScanAllCsprojsUnderRoot(
        string root,
        List<string> mergedRoots,
        HashSet<string> seenRoots,
        HashSet<string> mergedExtras)
    {
        try
        {
            foreach (var csproj in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
            {
                MergeCsprojMetadata(csproj, mergedRoots, seenRoots, mergedExtras);
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("session", $"Failed to enumerate project files under '{root}'.", ex);
        }
    }

    private void MergeCsprojMetadata(
        string csproj,
        List<string> mergedRoots,
        HashSet<string> seenRoots,
        HashSet<string> mergedExtras)
    {
        var (linkedFiles, linkedDirs) = _workspaceHooks.ReadLinkedCompilePaths(csproj);
        foreach (var lf in linkedFiles) mergedExtras.Add(lf);
        foreach (var ld in linkedDirs)
        {
            if (seenRoots.Add(ld)) mergedRoots.Add(ld);
        }
        foreach (var imp in _workspaceHooks.ReadImportedProjectFiles(csproj))
        {
            mergedExtras.Add(imp);
        }
    }

    public ArchitectureSnapshot? GetBaseline(string targetPath, ExtractionOptions? options = null)
    {
        var key = NormalizeKeyForLookup(targetPath, options);
        lock (_baselineSync)
        {
            if (_baselineSnapshots.TryGetValue(key, out var snapshot))
            {
                TouchBaselineLocked(key);
                return snapshot;
            }
            return null;
        }
    }

    public bool HasExplicitBaseline(string targetPath, ExtractionOptions? options = null)
    {
        var key = NormalizeKeyForLookup(targetPath, options);
        return _explicitBaselineKeys.ContainsKey(key);
    }

    public void SetBaseline(string targetPath, ArchitectureSnapshot snapshot, ExtractionOptions? options = null)
    {
        var key = NormalizeKeyForLookup(targetPath, options);
        lock (_baselineSync)
        {
            SetExplicitBaselineLocked(key, snapshot);
        }
    }

    public string GetBaselineKey(string targetPath, ExtractionOptions? options = null) =>
        NormalizeKeyForLookup(targetPath, options);

    public bool TryGetPersistentBaseline(
        string targetPath,
        ExtractionOptions? options,
        out ArchitectureSnapshot? snapshot,
        out string? savedAtUtc,
        out string? gitHead)
    {
        snapshot = null;
        savedAtUtc = null;
        gitHead = null;
        if (_persistentCache is null)
        {
            return false;
        }

        var key = NormalizeKeyForLookup(targetPath, options);
        return _persistentCache.TryGetBaseline(key, out snapshot, out savedAtUtc, out gitHead);
    }

    public void SavePersistentBaseline(
        string targetPath,
        ArchitectureSnapshot snapshot,
        ExtractionOptions? options = null,
        string? gitHead = null)
    {
        var key = NormalizeKeyForLookup(targetPath, options);
        lock (_baselineSync)
        {
            SetExplicitBaselineLocked(key, snapshot);
        }
        _persistentCache?.SetBaseline(key, snapshot, gitHead);
    }

    public void DeletePersistentBaseline(string targetPath, ExtractionOptions? options = null)
    {
        var key = NormalizeKeyForLookup(targetPath, options);
        lock (_baselineSync)
        {
            _baselineSnapshots.TryRemove(key, out _);
            _explicitBaselineKeys.TryRemove(key, out _);
            _baselineAccessSequences.TryRemove(key, out _);
        }
        _persistentCache?.DeleteBaseline(key);
    }

    public void RecordBaselineRuleConfiguration(
        string targetPath, ArchitectureSnapshot evaluatedSnapshot, string? fingerprint, ExtractionOptions options)
    {
        if (fingerprint is null) return;

        var key = NormalizeKeyForLookup(targetPath, options);
        lock (_baselineSync)
        {
            if (_baselineSnapshots.TryGetValue(key, out var baseline) &&
                baseline.RuleConfigurationFingerprint is null &&
                baseline.SnapshotId == evaluatedSnapshot.SnapshotId)
            {
                _baselineSnapshots.TryUpdate(key, baseline with { RuleConfigurationFingerprint = fingerprint }, baseline);
            }
        }
    }

    private ICodeGraphExtractor SelectExtractor(string targetPath, ExtractionOptions? options)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));
        }

        var fullPath = Path.GetFullPath(targetPath);
        var isFile = File.Exists(fullPath);
        var isDir = !isFile && Directory.Exists(fullPath);
        if (!isFile && !isDir)
        {
            throw new FileNotFoundException($"Target path does not exist: '{fullPath}'.", fullPath);
        }

        if (!string.IsNullOrWhiteSpace(options?.Backend) &&
            !options.Backend.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var requested = options.Backend.Trim();
            var matched = _extractors.FirstOrDefault(e =>
                e.Name.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
                (requested.Equals("metadata", StringComparison.OrdinalIgnoreCase) && e.Name.Equals("IL", StringComparison.OrdinalIgnoreCase)));

            if (matched is not null)
            {
                return matched;
            }

            throw new ArgumentException($"Unknown backend '{options.Backend}'. Supported values: 'auto', 'roslyn', 'il'.");
        }

        var selected = _extractors.FirstOrDefault(e => e.CanHandle(targetPath));
        if (selected is not null)
        {
            return selected;
        }

        if (isDir)
        {
            throw new FileNotFoundException(
                $"No .slnx, .sln, .csproj, or .dll files found in directory '{fullPath}'.",
                fullPath);
        }

        throw new NotSupportedException(
            $"Unsupported file type '{Path.GetExtension(fullPath)}' for '{fullPath}'. Pass a .slnx, .sln, .csproj, .dll, .exe, or a directory containing one.");
    }

    private bool HasNewExternalLinkedCompilePaths(FileChangeTracker tracker, ArchitectureSnapshot snapshot)
    {
        if (tracker.RootDirectories.Count == 0 || snapshot.Graph.Projects.Count == 0)
        {
            return false;
        }

        var (allRoots, linkedExtras) = CollectWatchRootsAndExtras(tracker.RootDirectories[0], snapshot);
        var allExtras = new List<string>(linkedExtras);
        foreach (var root in allRoots)
        {
            allExtras.AddRange(_workspaceHooks.FindAncestorMsBuildFiles(root));
            allExtras.AddRange(_workspaceHooks.FindAncestorEditorConfigs(root));
        }
        return NeedsExpandedTracker(tracker, allRoots, allExtras);
    }

    private FileChangeTracker ExpandTrackerIfNeeded(
        string initialWatchRoot,
        ArchitectureSnapshot snapshot,
        FileChangeTracker tracker,
        bool watchBinaries)
    {
        var (allWatchRoots, linkedExtraFiles) = CollectWatchRootsAndExtras(initialWatchRoot, snapshot);
        var allExtras = new List<string>(linkedExtraFiles);
        foreach (var root in allWatchRoots)
        {
            allExtras.AddRange(_workspaceHooks.FindAncestorMsBuildFiles(root));
            allExtras.AddRange(_workspaceHooks.FindAncestorEditorConfigs(root));
        }

        if (!NeedsExpandedTracker(tracker, allWatchRoots, allExtras))
        {
            return tracker;
        }

        var expanded = tracker.ExpandScope(allWatchRoots, allExtras, watchBinaries);
        tracker.Dispose();
        return expanded;
    }

    private void StoreEntry(string key, ArchitectureSnapshot snapshot, FileChangeTracker tracker, ICodeGraphExtractor extractor, string analyzerFilterSignature)
    {
        var newEntry = new CacheEntry(snapshot, tracker, extractor, analyzerFilterSignature);
        if (_entries.TryGetValue(key, out var previous))
        {
            previous.Tracker.Dispose();
        }

        Touch(newEntry);
        _entries[key] = newEntry;
        if (Volatile.Read(ref _disposed) != 0)
        {
            if (_entries.TryRemove(key, out var removed))
            {
                removed.Tracker.Dispose();
            }
            throw new ObjectDisposedException(nameof(WorkspaceSessionManager));
        }

        // Never adopt a degraded snapshot as an implicit session baseline
        if (snapshot.Graph.LoadStatus is not { Degraded: true })
        {
            lock (_baselineSync)
            {
                _baselineSnapshots.TryAdd(key, snapshot);
                TouchBaselineLocked(key);
                TrimImplicitBaselinesLocked();
            }
        }

        TrimCache(excludeKey: key);
    }

    private void SetExplicitBaselineLocked(string key, ArchitectureSnapshot snapshot)
    {
        _explicitBaselineKeys[key] = 0;
        _baselineSnapshots[key] = snapshot;
        TouchBaselineLocked(key);
        TrimImplicitBaselinesLocked();
    }

    private void TouchBaselineLocked(string key)
    {
        _baselineAccessSequences[key] = Interlocked.Increment(ref _baselineAccessSequence);
    }

    private void TrimImplicitBaselinesLocked()
    {
        var implicitKeys = _baselineSnapshots.Keys
            .Where(k => !_explicitBaselineKeys.ContainsKey(k))
            .ToList();
        if (implicitKeys.Count <= MaxImplicitBaselineSnapshots)
        {
            return;
        }

        foreach (var key in implicitKeys
            .OrderBy(k => _baselineAccessSequences.GetValueOrDefault(k, 0))
            .Take(implicitKeys.Count - MaxImplicitBaselineSnapshots))
        {
            if (_explicitBaselineKeys.ContainsKey(key))
            {
                continue;
            }
            _baselineSnapshots.TryRemove(key, out _);
            _baselineAccessSequences.TryRemove(key, out _);
        }
    }

    private long NowUtcTicks() => _timeProvider.GetUtcNow().UtcTicks;

    private void Touch(CacheEntry entry)
    {
        entry.LastAccessUtcTicks = NowUtcTicks();
        entry.AccessSequence = Interlocked.Increment(ref _accessSequence);
    }

    private bool IsExpired(CacheEntry entry, long? nowTicks = null)
    {
        if (_sessionIdleTimeout <= TimeSpan.Zero)
        {
            return false;
        }

        var now = nowTicks ?? NowUtcTicks();
        return now - entry.LastAccessUtcTicks >= _sessionIdleTimeout.Ticks;
    }

    private void RemoveEntry(string key, CacheEntry expected)
    {
        if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, expected))
        {
            return;
        }

        if (_entries.TryRemove(key, out var removed))
        {
            removed.Tracker.Dispose();
        }
    }

    private void TrimCache(string? excludeKey = null)
    {
        var now = NowUtcTicks();
        foreach (var kvp in _entries.ToArray())
        {
            if (excludeKey is not null && PathKeyComparer.Equals(kvp.Key, excludeKey))
            {
                continue;
            }

            if (IsExpired(kvp.Value, now))
            {
                TryEvict(kvp.Key, kvp.Value);
            }
        }

        var count = _entries.Count;
        if (count <= _maxCachedSessions)
        {
            return;
        }

        foreach (var kvp in _entries.ToArray().OrderBy(k => k.Value.AccessSequence).ThenBy(k => k.Value.LastAccessUtcTicks))
        {
            if (count <= _maxCachedSessions)
            {
                break;
            }

            if (excludeKey is not null && PathKeyComparer.Equals(kvp.Key, excludeKey))
            {
                continue;
            }

            if (TryEvict(kvp.Key, kvp.Value))
            {
                count--;
            }
        }
    }

    private bool TryEvict(string key, CacheEntry expected)
    {
        using var lease = _locks.TryAcquire(key);
        if (lease is null)
        {
            return false;
        }

        if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, expected))
        {
            return false;
        }

        RemoveEntry(key, current);
        return true;
    }

    private void PersistToCache(string key, FileChangeTracker tracker, ArchitectureSnapshot snapshot)
    {
        if (_persistentCache is null)
        {
            return;
        }

        // Never persist degraded Roslyn snapshots to disk cache so running 'dotnet restore' (which only modifies obj/)
        // immediately gets a clean reload on the next invocation instead of serving stale degraded data.
        if (snapshot.Graph.LoadStatus is { Degraded: true })
        {
            return;
        }

        if (tracker.HasUnbaselinedPaths)
        {
            // Scope was expanded after extraction; wait for the next change cycle to baseline the new scope
            // before persisting a fingerprint that covers the stored watched roots.
            return;
        }

        // Hash the captured pre-extraction snapshot (not a post-extraction rescan) to avoid TOCTOU staleness
        var fp = tracker.ComputeCapturedFingerprint();
        _persistentCache.SetWithWatchedRoots(key, fp, snapshot, tracker.RootDirectories, tracker.ExtraFiles);
    }

    private static bool IsBinaryFilePath(string fullPath)
    {
        if (!File.Exists(fullPath))
        {
            return false;
        }
        var ext = Path.GetExtension(fullPath);
        return ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> CollectSingleBinaryFiles(string fullBinaryPath)
    {
        var files = new List<string> { fullBinaryPath };
        var pdb = Path.ChangeExtension(fullBinaryPath, ".pdb");
        if (File.Exists(pdb))
        {
            files.Add(pdb);
        }

        if (fullBinaryPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var siblingDll = Path.ChangeExtension(fullBinaryPath, ".dll");
            if (File.Exists(siblingDll))
            {
                files.Add(siblingDll);
                var siblingPdb = Path.ChangeExtension(siblingDll, ".pdb");
                if (File.Exists(siblingPdb))
                {
                    files.Add(siblingPdb);
                }
            }
        }

        return files;
    }

    private List<string> CollectInitialExtraFiles(string fullTargetPath, string initialWatchRoot)
    {
        var extras = new List<string>();
        extras.AddRange(_workspaceHooks.FindAncestorMsBuildFiles(initialWatchRoot));
        extras.AddRange(_workspaceHooks.FindAncestorEditorConfigs(initialWatchRoot));
        if (File.Exists(fullTargetPath) && fullTargetPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var (linkedFiles, _) = _workspaceHooks.ReadLinkedCompilePaths(fullTargetPath);
            extras.AddRange(linkedFiles);
        }
        return extras;
    }

    private (List<string> Roots, List<string> ExtraFiles) DiscoverPreExtractionScope(
        string fullTargetPath,
        IEnumerable<string> initialRoots,
        IEnumerable<string> initialExtras)
    {
        var state = new ScopeDiscoveryState(PathKeyComparer);
        foreach (var root in initialRoots)
        {
            AddScopeRoot(state, root);
        }
        foreach (var extra in initialExtras)
        {
            AddScopeExtra(state, extra);
        }
        SeedScopeCsprojs(state, fullTargetPath);
        ProcessScopeCsprojQueue(state);
        AddAncestorScopeExtras(state);
        return (state.Roots, state.ExtraFiles);
    }

    private static void AddScopeRoot(ScopeDiscoveryState state, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (Directory.Exists(full) && state.SeenRoots.Add(full))
            {
                state.Roots.Add(full);
            }
        }
        catch (Exception ex)
        {
            // Ignore malformed paths
            ArchLensDiagnostics.Report("session", $"Skipping invalid watch root '{path}'.", ex);
        }
    }

    private static void AddScopeExtra(ScopeDiscoveryState state, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full) && state.SeenExtras.Add(full))
            {
                state.ExtraFiles.Add(full);
            }
        }
        catch (Exception ex)
        {
            // Ignore malformed paths
            ArchLensDiagnostics.Report("session", $"Skipping invalid extra watch file '{path}'.", ex);
        }
    }

    private static void EnqueueScopeCsproj(ScopeDiscoveryState state, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }
        try
        {
            var full = Path.GetFullPath(path);
            if (File.Exists(full) && state.VisitedCsprojs.Add(full))
            {
                state.CsprojQueue.Enqueue(full);
            }
        }
        catch (Exception ex)
        {
            // Ignore malformed paths
            ArchLensDiagnostics.Report("session", $"Skipping invalid project file path '{path}'.", ex);
        }
    }

    private static void SeedScopeCsprojs(ScopeDiscoveryState state, string fullTargetPath)
    {
        if (fullTargetPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            EnqueueScopeCsproj(state, fullTargetPath);
            return;
        }

        foreach (var root in state.Roots.ToList())
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var csproj in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
                {
                    EnqueueScopeCsproj(state, csproj);
                }
            }
            catch (Exception ex)
            {
                // Ignore unreadable roots
                ArchLensDiagnostics.Report("session", $"Failed to enumerate project files under '{root}'.", ex);
            }
        }
    }

    private void ProcessScopeCsprojQueue(ScopeDiscoveryState state)
    {
        while (state.CsprojQueue.Count > 0)
        {
            var csproj = state.CsprojQueue.Dequeue();
            var csprojDir = Path.GetDirectoryName(csproj);
            AddScopeRoot(state, csprojDir);
            try
            {
                var (linkedFiles, linkedDirs) = _workspaceHooks.ReadLinkedCompilePaths(csproj);
                foreach (var linkedFile in linkedFiles) AddScopeExtra(state, linkedFile);
                foreach (var linkedDir in linkedDirs) AddScopeRoot(state, linkedDir);
                foreach (var imported in _workspaceHooks.ReadImportedProjectFiles(csproj)) AddScopeExtra(state, imported);

                foreach (var relRef in _workspaceHooks.ReadProjectReferencePaths(csproj))
                {
                    AddProjectReferenceScope(state, csprojDir, relRef);
                }
            }
            catch (Exception ex)
            {
                // Ignore malformed projects
                ArchLensDiagnostics.Report("session", $"Failed to read project metadata from '{csproj}'.", ex);
            }
        }
    }

    private static void AddProjectReferenceScope(ScopeDiscoveryState state, string? csprojDir, string relRef)
    {
        try
        {
            var refFull = Path.GetFullPath(Path.Combine(
                csprojDir ?? string.Empty,
                relRef.Replace('\\', Path.DirectorySeparatorChar)));
            AddScopeRoot(state, Path.GetDirectoryName(refFull));
            EnqueueScopeCsproj(state, refFull);
        }
        catch (Exception ex)
        {
            // Ignore malformed reference paths
            ArchLensDiagnostics.Report("session", $"Skipping invalid project reference '{relRef}' from '{csprojDir}'.", ex);
        }
    }

    private void AddAncestorScopeExtras(ScopeDiscoveryState state)
    {
        foreach (var root in state.Roots.ToList())
        {
            foreach (var file in _workspaceHooks.FindAncestorMsBuildFiles(root)) AddScopeExtra(state, file);
            foreach (var file in _workspaceHooks.FindAncestorEditorConfigs(root)) AddScopeExtra(state, file);
        }
    }

    private (List<string> Roots, List<string> ExtraFiles) CollectWatchRootsAndExtras(string initialWatchRoot, ArchitectureSnapshot snapshot)
    {
        var roots = new List<string> { initialWatchRoot };
        var extraFiles = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.Graph.RootPath) && Directory.Exists(snapshot.Graph.RootPath))
        {
            roots.Add(snapshot.Graph.RootPath);
        }

        var visitedCsprojs = new HashSet<string>(PathKeyComparer);
        var queue = new Queue<string>();
        AddSnapshotProjectWatchRoots(snapshot, roots, visitedCsprojs, queue);
        WalkProjectReferenceWatchScope(queue, roots, extraFiles, visitedCsprojs);
        return (roots, extraFiles);
    }

    private static void AddSnapshotProjectWatchRoots(
        ArchitectureSnapshot snapshot,
        List<string> roots,
        HashSet<string> visitedCsprojs,
        Queue<string> queue)
    {
        foreach (var proj in snapshot.Graph.Projects)
        {
            if (string.IsNullOrWhiteSpace(proj.FilePath))
            {
                continue;
            }

            try
            {
                var fullPath = Path.GetFullPath(Path.Combine(snapshot.Graph.RootPath, proj.FilePath));
                var dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    roots.Add(dir);
                }
                if (fullPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath) && visitedCsprojs.Add(fullPath))
                {
                    queue.Enqueue(fullPath);
                }
            }
            catch (Exception ex)
            {
                // Ignore malformed paths
                ArchLensDiagnostics.Report("session", $"Skipping invalid project path '{proj.FilePath}'.", ex);
            }
        }
    }

    // Also walk transitive <ProjectReference> paths and linked <Compile Include=".." /> files
    private void WalkProjectReferenceWatchScope(
        Queue<string> queue,
        List<string> roots,
        List<string> extraFiles,
        HashSet<string> visitedCsprojs)
    {
        while (queue.Count > 0)
        {
            var csproj = queue.Dequeue();
            var csprojDir = Path.GetDirectoryName(csproj);
            if (string.IsNullOrEmpty(csprojDir)) continue;

            var (linkedFiles, linkedDirs) = _workspaceHooks.ReadLinkedCompilePaths(csproj);
            extraFiles.AddRange(linkedFiles);
            extraFiles.AddRange(_workspaceHooks.ReadImportedProjectFiles(csproj));
            roots.AddRange(linkedDirs);

            foreach (var relRef in _workspaceHooks.ReadProjectReferencePaths(csproj))
            {
                AppendProjectReferenceWatchScope(csprojDir, relRef, roots, queue, visitedCsprojs);
            }
        }
    }

    private static void AppendProjectReferenceWatchScope(
        string csprojDir,
        string relRef,
        List<string> roots,
        Queue<string> queue,
        HashSet<string> visitedCsprojs)
    {
        try
        {
            var refFull = Path.GetFullPath(Path.Combine(csprojDir, relRef.Replace('\\', Path.DirectorySeparatorChar)));
            var refDir = Path.GetDirectoryName(refFull);
            if (!string.IsNullOrWhiteSpace(refDir) && Directory.Exists(refDir))
            {
                roots.Add(refDir);
            }
            if (File.Exists(refFull) && visitedCsprojs.Add(refFull))
            {
                queue.Enqueue(refFull);
            }
        }
        catch (Exception ex)
        {
            // Ignore malformed reference paths
            ArchLensDiagnostics.Report("session", $"Skipping invalid project reference '{relRef}' from '{csprojDir}'.", ex);
        }
    }

    private static bool NeedsExpandedTracker(FileChangeTracker currentTracker, List<string> allRoots, List<string> allExtras)
    {
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        var existingRoots = currentTracker.RootDirectories
            .Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)))
            .ToList();

        foreach (var r in allRoots)
        {
            if (string.IsNullOrWhiteSpace(r) || !Directory.Exists(r)) continue;
            var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r));
            var covered = existingRoots.Any(er =>
                norm.Equals(er, cmp) || norm.StartsWith(er + Path.DirectorySeparatorChar, cmp));
            if (!covered)
            {
                return true;
            }
        }

        var existingExtras = currentTracker.ExtraFiles
            .Select(Path.GetFullPath)
            .ToHashSet(comparer);
        foreach (var f in allExtras)
        {
            if (string.IsNullOrWhiteSpace(f) || !File.Exists(f)) continue;
            var full = Path.GetFullPath(f);
            if (!existingExtras.Contains(full))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetWatchRootDirectory(string targetPath)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        if (Directory.Exists(full))
        {
            return full;
        }

        return Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
    }

    private string ResolveCanonicalTargetPath(string targetPath)
    {
        try
        {
            return _workspaceHooks.ResolveTargetFile(targetPath);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("session", $"Failed to resolve canonical target path for '{targetPath}'; using normalized path.", ex);
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        }
    }

    private static string BuildAnalyzerFilterSignature(ExtractionOptions opt)
    {
        var cats = opt.AnalyzerCategories is { Count: > 0 }
            ? string.Join(",", opt.AnalyzerCategories
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal))
            : string.Empty;
        var profile = string.IsNullOrWhiteSpace(opt.AnalyzerProfile)
            ? string.Empty
            : opt.AnalyzerProfile.Trim().ToLowerInvariant();
        return $"elevate={opt.ElevateAnalyzerSeverity}|profile={profile}|cats={cats}";
    }

    private string NormalizeKeyForLookup(string targetPath, ExtractionOptions? options)
    {
        string? resolvedBackend = null;
        try
        {
            resolvedBackend = SelectExtractor(targetPath, options).Name;
        }
        catch (Exception ex)
        {
            // Fall back to raw backend option if target path doesn't resolve yet
            ArchLensDiagnostics.Report("session", $"Failed to resolve extractor while building cache key for '{targetPath}'.", ex);
        }
        var opt = options ?? new ExtractionOptions();
        return NormalizeKey(targetPath, opt, resolvedBackend, ignoreAnalyzerFilters: opt.IncludeAnalyzerDiagnostics);
    }

    private string NormalizeKey(
        string targetPath,
        ExtractionOptions? options,
        string? resolvedBackendName = null,
        bool ignoreAnalyzerFilters = false)
    {
        var canonical = ResolveCanonicalTargetPath(targetPath);

        var opt = options ?? new ExtractionOptions();
        var rawBackend = !string.IsNullOrWhiteSpace(resolvedBackendName)
            ? resolvedBackendName.Trim().ToLowerInvariant()
            : (string.IsNullOrWhiteSpace(opt.Backend) ? "auto" : opt.Backend.Trim().ToLowerInvariant());
        var backend = rawBackend is "metadata" or "cecil" ? "il" : rawBackend;
        var basePart = $"{canonical}|backend={backend}|tests={opt.IncludeTestProjects}|gen={opt.IncludeGeneratedCode}|methods={opt.IncludeMethods}|tfm={opt.TargetFramework ?? string.Empty}|scanTests={opt.ScanTestReferences}|analyzers={opt.IncludeAnalyzerDiagnostics}";
        if (ignoreAnalyzerFilters || !opt.IncludeAnalyzerDiagnostics)
        {
            return basePart;
        }

        return $"{basePart}|{BuildAnalyzerFilterSignature(opt)}";
    }

    private const int MaxProjectedSnapshotsPerCacheEntry = 8;

    private static void CacheProjectedSnapshot(CacheEntry entry, string signature, ArchitectureSnapshot snapshot)
    {
        if (!entry.ProjectedSnapshots.ContainsKey(signature) &&
            entry.ProjectedSnapshots.Count >= MaxProjectedSnapshotsPerCacheEntry)
        {
            entry.ProjectedSnapshots.Clear();
        }
        entry.ProjectedSnapshots[signature] = snapshot;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var kvp in _entries.ToArray())
        {
            if (_entries.TryRemove(kvp.Key, out var entry))
            {
                entry.Tracker.Dispose();
            }
        }

        _locks.Dispose();
        _targetLocks.Dispose();
        lock (_baselineSync)
        {
            _baselineSnapshots.Clear();
            _explicitBaselineKeys.Clear();
            _baselineAccessSequences.Clear();
        }
    }

    private sealed class ColdLoadState(
        FileChangeTracker tracker,
        bool watchBinaries,
        bool isSingleBinaryTarget,
        string initialWatchRoot)
    {
        public FileChangeTracker Tracker { get; set; } = tracker;
        public FileChangeTracker? DiskCandidateTracker { get; set; }
        public bool WatchBinaries { get; } = watchBinaries;
        public bool IsSingleBinaryTarget { get; } = isSingleBinaryTarget;
        public string InitialWatchRoot { get; } = initialWatchRoot;
    }

    private sealed class ScopeDiscoveryState(StringComparer comparer)
    {
        public List<string> Roots { get; } = [];
        public HashSet<string> SeenRoots { get; } = new(comparer);
        public List<string> ExtraFiles { get; } = [];
        public HashSet<string> SeenExtras { get; } = new(comparer);
        public Queue<string> CsprojQueue { get; } = new();
        public HashSet<string> VisitedCsprojs { get; } = new(comparer);
    }

    private sealed class CacheEntry(
        ArchitectureSnapshot snapshot,
        FileChangeTracker tracker,
        ICodeGraphExtractor extractor,
        string analyzerFilterSignature)
    {
        public ArchitectureSnapshot Snapshot { get; set; } = snapshot;
        public FileChangeTracker Tracker { get; set; } = tracker;
        public ICodeGraphExtractor Extractor { get; } = extractor;
        public string AnalyzerFilterSignature { get; set; } = analyzerFilterSignature;
        public Dictionary<string, ArchitectureSnapshot> ProjectedSnapshots { get; } = new(StringComparer.Ordinal);
        public long LastAccessUtcTicks { get; set; }
        public long AccessSequence { get; set; }
    }

    /// <summary>
    /// Reference-counted per-key async mutex that removes and disposes idle semaphores,
    /// preventing unbounded lock growth in long-lived sessions.
    /// </summary>
    private sealed class KeyedAsyncLock : IDisposable
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, LockEntry> _entries = new(PathKeyComparer);
        private bool _disposed;

        public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken)
        {
            var entry = Rent(key);
            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                Return(key, entry, releaseSemaphore: false);
                throw;
            }

            return new Lease(this, key, entry);
        }

        public IDisposable? TryAcquire(string key)
        {
            LockEntry entry;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_entries.TryGetValue(key, out var existing))
                {
                    existing = new LockEntry();
                    _entries[key] = existing;
                }
                entry = existing;
                entry.RefCount++;
            }

            if (!entry.Semaphore.Wait(0))
            {
                Return(key, entry, releaseSemaphore: false);
                return null;
            }

            return new Lease(this, key, entry);
        }

        private LockEntry Rent(string key)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_entries.TryGetValue(key, out var entry))
                {
                    entry = new LockEntry();
                    _entries[key] = entry;
                }
                entry.RefCount++;
                return entry;
            }
        }

        private void Return(string key, LockEntry entry, bool releaseSemaphore)
        {
            if (releaseSemaphore)
            {
                entry.Semaphore.Release();
            }

            lock (_sync)
            {
                entry.RefCount--;
                if (entry.RefCount == 0)
                {
                    if (!_disposed &&
                        _entries.TryGetValue(key, out var current) &&
                        ReferenceEquals(current, entry))
                    {
                        _entries.Remove(key);
                    }
                    entry.Semaphore.Dispose();
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                foreach (var entry in _entries.Values)
                {
                    if (entry.RefCount == 0)
                    {
                        entry.Semaphore.Dispose();
                    }
                }
                _entries.Clear();
            }
        }

        private sealed class LockEntry
        {
            public SemaphoreSlim Semaphore { get; } = new(1, 1);
            public int RefCount { get; set; }
        }

        private sealed class Lease(KeyedAsyncLock owner, string key, LockEntry entry) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.Return(key, entry, releaseSemaphore: true);
                }
            }
        }
    }
}

using System.Collections.Concurrent;
using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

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
        TimeProvider? timeProvider = null)
    {
        if (maxCachedSessions < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedSessions), "At least one cached session must be allowed.");
        }

        _extractors = extractors.ToList();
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

        var extractor = SelectExtractor(targetPath, options);
        var opt = options ?? new ExtractionOptions();
        var key = NormalizeKey(targetPath, opt, extractor.Name, ignoreAnalyzerFilters: true);
        var diskKey = key;
        var requestedAnalyzerFilterSig = BuildAnalyzerFilterSignature(opt);
        using var gate = await _locks.AcquireAsync(key, cancellationToken);
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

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
            TrimCache(excludeKey: key);

            if (existing is not null)
            {
                var (changedFiles, forceFull) = existing.Tracker.ConsumeChangedFiles();
                if (!forceFull && HasNewExternalLinkedCompilePaths(existing.Tracker, existing.Snapshot))
                {
                    forceFull = true;
                }
                if (!forceFull && changedFiles.Count == 0)
                {
                    if (existing.Extractor is RoslynCodeGraphExtractor roslynExtractor)
                    {
                        roslynExtractor.TouchWarmSession(targetPath, options);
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
                    if (RoslynAnalyzerRunner.TryReprojectFromCachedBundle(existing.Snapshot, opt, out var inMemoryProjected))
                    {
                        CacheProjectedSnapshot(existing, requestedAnalyzerFilterSig, inMemoryProjected);
                        return inMemoryProjected;
                    }

                    // Entry came from persistent disk cache without raw analyzer bundle and caller changed filter params
                    forceFull = true;
                }

                if (!forceFull && existing.Extractor is IIncrementalCodeGraphExtractor incremental)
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
                            RoslynAnalyzerRunner.TryReprojectFromCachedBundle(updated, opt, out var reprojected))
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
                        PersistToCache(diskKey, existing.Tracker, updated);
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

                existing.Tracker.MarkForceFullReload();
            }

            var watchBinaries = extractor.Name.Equals("IL", StringComparison.OrdinalIgnoreCase);
            var fullTargetPath = Path.GetFullPath(targetPath);
            var isSingleBinaryTarget = watchBinaries && IsBinaryFilePath(fullTargetPath);
            var initialWatchRoot = GetWatchRootDirectory(targetPath);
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
            var tracker = new FileChangeTracker(
                initialRoots,
                initialExtras,
                watchBinaries,
                enableWatchers: !isSingleBinaryTarget);
            FileChangeTracker? diskCandidateTracker = null;

            try
            {
            // Tier 3: Check persistent disk cache (SQLite) on cold start using stored watched roots
            if (!forceRefresh && _persistentCache is not null)
            {
                var evaluatedWatchedRoots = false;
                var hit = _persistentCache.TryGetWithWatchedRoots(
                    diskKey,
                    (roots, extras) =>
                    {
                        evaluatedWatchedRoots = true;
                        var hasStored = roots.Count > 0 || extras.Count > 0;
                        var mergedRoots = new List<string>(hasStored ? roots : tracker.RootDirectories);
                        var seenRoots = new HashSet<string>(mergedRoots, PathKeyComparer);
                        var mergedExtras = new HashSet<string>(hasStored ? extras : tracker.ExtraFiles, PathKeyComparer);
                        // Re-scan ancestor build/config files and linked <Compile Include> wildcards so newly created
                        // ancestor props/.editorconfig or external linked source directories invalidate warm cache entries.
                        if (!isSingleBinaryTarget)
                        {
                            var baseRoots = mergedRoots.ToList();
                            foreach (var r in baseRoots)
                            {
                                foreach (var f in CsprojMetadataReader.FindAncestorMsBuildFiles(r)) mergedExtras.Add(f);
                                foreach (var f in CsprojMetadataReader.FindAncestorEditorConfigs(r)) mergedExtras.Add(f);
                                if (Directory.Exists(r))
                                {
                                    try
                                    {
                                        foreach (var csproj in Directory.EnumerateFiles(r, "*.csproj", SearchOption.AllDirectories))
                                        {
                                            var (linkedFiles, linkedDirs) = CsprojMetadataReader.ReadLinkedCompilePaths(csproj);
                                            foreach (var lf in linkedFiles) mergedExtras.Add(lf);
                                            foreach (var ld in linkedDirs)
                                            {
                                                if (seenRoots.Add(ld)) mergedRoots.Add(ld);
                                            }
                                            foreach (var imp in CsprojMetadataReader.ReadImportedProjectFiles(csproj))
                                            {
                                                mergedExtras.Add(imp);
                                            }
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                        // Fingerprint and tracker must come from the same scan so an edit between
                        // validation and tracker construction can neither be baselined nor silently ignored.
                        var candidate = new FileChangeTracker(
                            mergedRoots,
                            mergedExtras.ToList(),
                            watchBinaries,
                            enableWatchers: !isSingleBinaryTarget);
                        diskCandidateTracker?.Dispose();
                        diskCandidateTracker = candidate;
                        return candidate.ComputeCapturedFingerprint();
                    },
                    out var diskCached,
                    out var cachedRoots,
                    out var cachedExtras);

                if (!hit && !evaluatedWatchedRoots)
                {
                    hit = _persistentCache.TryGet(diskKey, tracker.ComputeCapturedFingerprint(), out diskCached);
                }

                if (hit && diskCached is not null)
                {
                    ArchitectureSnapshot? resolvedDiskSnapshot = null;
                    if (opt.IncludeAnalyzerDiagnostics)
                    {
                        // Always re-project analyzer diagnostics from the cached raw bundle for the caller's profile/categories/elevation.
                        // If a persistent cache entry has no raw bundle attached, fall through to fresh extraction instead of serving
                        // diagnostics projected for a different profile.
                        if (RoslynAnalyzerRunner.TryReprojectFromCachedBundle(diskCached, opt, out var projected))
                        {
                            resolvedDiskSnapshot = projected;
                        }
                    }
                    else
                    {
                        resolvedDiskSnapshot = diskCached;
                    }

                    if (resolvedDiskSnapshot is not null)
                    {
                        if (diskCandidateTracker is not null)
                        {
                            tracker.Dispose();
                            tracker = diskCandidateTracker;
                            diskCandidateTracker = null;
                        }
                        else if (!isSingleBinaryTarget &&
                            (cachedRoots.Count > 0 || cachedExtras.Count > 0) &&
                            NeedsExpandedTracker(tracker, cachedRoots.ToList(), cachedExtras.ToList()))
                        {
                            var expandedCacheTracker = tracker.ExpandScope(cachedRoots, cachedExtras, watchBinaries);
                            tracker.Dispose();
                            tracker = expandedCacheTracker;
                        }

                        if (!isSingleBinaryTarget)
                        {
                            tracker = ExpandTrackerIfNeeded(initialWatchRoot, resolvedDiskSnapshot, tracker, watchBinaries);
                        }

                        StoreEntry(key, resolvedDiskSnapshot, tracker, extractor, requestedAnalyzerFilterSig);
                        return resolvedDiskSnapshot;
                    }
                }
                diskCandidateTracker?.Dispose();
                diskCandidateTracker = null;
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
                tracker.Dispose();
                throw;
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                tracker.Dispose();
                throw new ObjectDisposedException(nameof(WorkspaceSessionManager));
            }

            if (!isSingleBinaryTarget)
            {
                tracker = ExpandTrackerIfNeeded(initialWatchRoot, snapshot, tracker, watchBinaries);
            }
            StoreEntry(key, snapshot, tracker, extractor, requestedAnalyzerFilterSig);
            PersistToCache(diskKey, tracker, snapshot);
            return snapshot;
            }
            catch
            {
                diskCandidateTracker?.Dispose();
                tracker.Dispose();
                throw;
            }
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

    private static bool HasNewExternalLinkedCompilePaths(FileChangeTracker tracker, ArchitectureSnapshot snapshot)
    {
        if (tracker.RootDirectories.Count == 0 || snapshot.Graph.Projects.Count == 0)
        {
            return false;
        }

        var (allRoots, linkedExtras) = CollectWatchRootsAndExtras(tracker.RootDirectories[0], snapshot);
        var allExtras = new List<string>(linkedExtras);
        foreach (var root in allRoots)
        {
            allExtras.AddRange(CsprojMetadataReader.FindAncestorMsBuildFiles(root));
            allExtras.AddRange(CsprojMetadataReader.FindAncestorEditorConfigs(root));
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
            allExtras.AddRange(CsprojMetadataReader.FindAncestorMsBuildFiles(root));
            allExtras.AddRange(CsprojMetadataReader.FindAncestorEditorConfigs(root));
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

    private static List<string> CollectInitialExtraFiles(string fullTargetPath, string initialWatchRoot)
    {
        var extras = new List<string>();
        extras.AddRange(CsprojMetadataReader.FindAncestorMsBuildFiles(initialWatchRoot));
        extras.AddRange(CsprojMetadataReader.FindAncestorEditorConfigs(initialWatchRoot));
        if (File.Exists(fullTargetPath) && fullTargetPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var (linkedFiles, _) = CsprojMetadataReader.ReadLinkedCompilePaths(fullTargetPath);
            extras.AddRange(linkedFiles);
        }
        return extras;
    }

    private static (List<string> Roots, List<string> ExtraFiles) DiscoverPreExtractionScope(
        string fullTargetPath,
        IEnumerable<string> initialRoots,
        IEnumerable<string> initialExtras)
    {
        var roots = new List<string>();
        var seenRoots = new HashSet<string>(PathKeyComparer);
        var extras = new List<string>();
        var seenExtras = new HashSet<string>(PathKeyComparer);

        void AddRoot(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (Directory.Exists(full) && seenRoots.Add(full))
                {
                    roots.Add(full);
                }
            }
            catch
            {
                // Ignore malformed paths
            }
        }

        void AddExtra(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                var full = Path.GetFullPath(path);
                if (File.Exists(full) && seenExtras.Add(full))
                {
                    extras.Add(full);
                }
            }
            catch
            {
                // Ignore malformed paths
            }
        }

        foreach (var root in initialRoots)
        {
            AddRoot(root);
        }
        foreach (var extra in initialExtras)
        {
            AddExtra(extra);
        }

        var queue = new Queue<string>();
        var visitedCsprojs = new HashSet<string>(PathKeyComparer);

        void EnqueueCsproj(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            try
            {
                var full = Path.GetFullPath(path);
                if (File.Exists(full) && visitedCsprojs.Add(full))
                {
                    queue.Enqueue(full);
                }
            }
            catch
            {
                // Ignore malformed paths
            }
        }

        if (fullTargetPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            EnqueueCsproj(fullTargetPath);
        }
        else
        {
            foreach (var root in roots.ToList())
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var csproj in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories))
                    {
                        EnqueueCsproj(csproj);
                    }
                }
                catch
                {
                    // Ignore unreadable roots
                }
            }
        }

        while (queue.Count > 0)
        {
            var csproj = queue.Dequeue();
            var csprojDir = Path.GetDirectoryName(csproj);
            AddRoot(csprojDir);
            try
            {
                var (linkedFiles, linkedDirs) = CsprojMetadataReader.ReadLinkedCompilePaths(csproj);
                foreach (var linkedFile in linkedFiles) AddExtra(linkedFile);
                foreach (var linkedDir in linkedDirs) AddRoot(linkedDir);
                foreach (var imported in CsprojMetadataReader.ReadImportedProjectFiles(csproj)) AddExtra(imported);

                var meta = CsprojMetadataReader.Read(csproj);
                foreach (var relRef in meta.ProjectReferences)
                {
                    try
                    {
                        var refFull = Path.GetFullPath(Path.Combine(
                            csprojDir ?? string.Empty,
                            relRef.Replace('\\', Path.DirectorySeparatorChar)));
                        AddRoot(Path.GetDirectoryName(refFull));
                        EnqueueCsproj(refFull);
                    }
                    catch
                    {
                        // Ignore malformed reference paths
                    }
                }
            }
            catch
            {
                // Ignore malformed projects
            }
        }

        foreach (var root in roots.ToList())
        {
            foreach (var file in CsprojMetadataReader.FindAncestorMsBuildFiles(root)) AddExtra(file);
            foreach (var file in CsprojMetadataReader.FindAncestorEditorConfigs(root)) AddExtra(file);
        }

        return (roots, extras);
    }

    private static (List<string> Roots, List<string> ExtraFiles) CollectWatchRootsAndExtras(string initialWatchRoot, ArchitectureSnapshot snapshot)
    {
        var roots = new List<string> { initialWatchRoot };
        var extraFiles = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.Graph.RootPath) && Directory.Exists(snapshot.Graph.RootPath))
        {
            roots.Add(snapshot.Graph.RootPath);
        }

        var visitedCsprojs = new HashSet<string>(PathKeyComparer);
        var queue = new Queue<string>();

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
            catch
            {
                // Ignore malformed paths
            }
        }

        // Also walk transitive <ProjectReference> paths and linked <Compile Include=".." /> files
        while (queue.Count > 0)
        {
            var csproj = queue.Dequeue();
            var csprojDir = Path.GetDirectoryName(csproj);
            if (string.IsNullOrEmpty(csprojDir)) continue;

            var (linkedFiles, linkedDirs) = CsprojMetadataReader.ReadLinkedCompilePaths(csproj);
            extraFiles.AddRange(linkedFiles);
            extraFiles.AddRange(CsprojMetadataReader.ReadImportedProjectFiles(csproj));
            roots.AddRange(linkedDirs);

            var meta = CsprojMetadataReader.Read(csproj);
            foreach (var relRef in meta.ProjectReferences)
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
                catch
                {
                    // Ignore malformed reference paths
                }
            }
        }

        return (roots, extraFiles);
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

    private static string ResolveCanonicalTargetPath(string targetPath)
    {
        try
        {
            return RoslynCodeGraphExtractor.ResolveTargetFile(targetPath);
        }
        catch
        {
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
        catch
        {
            // Fall back to raw backend option if target path doesn't resolve yet
        }
        var opt = options ?? new ExtractionOptions();
        return NormalizeKey(targetPath, opt, resolvedBackend, ignoreAnalyzerFilters: opt.IncludeAnalyzerDiagnostics);
    }

    private static string NormalizeKey(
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

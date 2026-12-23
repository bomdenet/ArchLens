using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ArchLens.Model;

namespace ArchLens.Runtime;

/// <summary>
/// Tracks source and project file changes across one or more workspace root directories and ancestor build files
/// using both FileSystemWatcher and mtime/length snapshots as a reliable fallback.
/// </summary>
internal sealed class FileChangeTracker : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly HashSet<string> IgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", ".vs", ".idea", "node_modules", "packages", "TestResults"
    };

    private static readonly HashSet<string> WatchedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".cshtml", ".xaml", ".axaml", ".csproj", ".sln", ".slnx", ".props", ".targets"
    };

    private readonly IReadOnlyList<string> _rootDirectories;
    private readonly IReadOnlyList<string> _extraFiles;
    private readonly bool _watchBinaries;
    private readonly ConcurrentDictionary<string, byte> _watcherDirtyPaths;
    private readonly List<FileSystemWatcher> _watchers = [];
    private Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)> _fileSnapshot;
    private long _contentHashComputations;
    private int _overflowed;
    private int _hasUnbaselinedPaths;
    private int _disposed;

    public FileChangeTracker(string rootDirectory, bool watchBinaries = false)
        : this([rootDirectory], null, watchBinaries)
    {
    }

    public FileChangeTracker(IEnumerable<string> rootDirectories, IEnumerable<string>? extraFiles = null, bool watchBinaries = false, bool enableWatchers = true)
    {
        _watchBinaries = watchBinaries;
        _watcherDirtyPaths = new ConcurrentDictionary<string, byte>(PathComparer);
        _rootDirectories = DeduplicateRoots(rootDirectories);
        _extraFiles = (extraFiles ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(Path.GetFullPath)
            .Distinct(PathComparer)
            .ToList();

        _fileSnapshot = ScanAllFiles();
        if (enableWatchers)
        {
            foreach (var root in _rootDirectories)
            {
                var watcher = TryCreateWatcher(root);
                if (watcher is not null)
                {
                    _watchers.Add(watcher);
                }
            }
        }
    }

    public (IReadOnlySet<string> ChangedFiles, bool ForceFullReload) ConsumeChangedFiles()
    {
        var overflow = Interlocked.Exchange(ref _overflowed, 0) != 0;
        var changed = new HashSet<string>(PathComparer);
        var forceHashPaths = new HashSet<string>(PathComparer);

        foreach (var path in _watcherDirtyPaths.Keys.ToList())
        {
            if (_watcherDirtyPaths.TryRemove(path, out _))
            {
                changed.Add(path);
                forceHashPaths.Add(path);
            }
        }

        // Reuse cached content hashes for files whose mtime and length did not change.
        Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)> currentScan;
        try
        {
            currentScan = ScanAllFiles(_fileSnapshot, forceHashPaths);
        }
        catch
        {
            // Preserve watcher hints so a failed scan can be retried on the next call.
            if (overflow)
            {
                Interlocked.Exchange(ref _overflowed, 1);
            }
            foreach (var dirtyPath in forceHashPaths)
            {
                _watcherDirtyPaths[dirtyPath] = 0;
            }
            throw;
        }

        foreach (var (path, stamp) in currentScan)
        {
            if (!_fileSnapshot.TryGetValue(path, out var prev) ||
                prev.LastWriteUtcTicks != stamp.LastWriteUtcTicks ||
                prev.Length != stamp.Length ||
                !string.Equals(prev.ContentHash, stamp.ContentHash, StringComparison.Ordinal))
            {
                changed.Add(path);
            }
        }

        foreach (var oldPath in _fileSnapshot.Keys)
        {
            if (!currentScan.ContainsKey(oldPath))
            {
                changed.Add(oldPath);
            }
        }

        _fileSnapshot = currentScan;
        Interlocked.Exchange(ref _hasUnbaselinedPaths, 0);
        return (changed, overflow);
    }

    public void MarkDirty(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            _watcherDirtyPaths[Path.GetFullPath(path)] = 0;
        }
    }

    public IReadOnlyList<string> RootDirectories => _rootDirectories;
    public IReadOnlyList<string> ExtraFiles => _extraFiles;
    internal bool HasUnbaselinedPaths => Volatile.Read(ref _hasUnbaselinedPaths) != 0;

    /// <summary>
    /// Builds a tracker for a wider watch scope while preserving the original pre-extraction snapshot
    /// and any watcher events observed for the previous scope.
    /// </summary>
    internal FileChangeTracker ExpandScope(
        IEnumerable<string> rootDirectories,
        IEnumerable<string>? extraFiles,
        bool watchBinaries,
        bool enableWatchers = true)
    {
        var mergedRoots = DeduplicateRoots(_rootDirectories.Concat(rootDirectories));
        var mergedExtras = _extraFiles
            .Concat(extraFiles ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(Path.GetFullPath)
            .Distinct(PathComparer)
            .ToList();
        var expanded = new FileChangeTracker(mergedRoots, mergedExtras, watchBinaries, enableWatchers);
        var oldSnapshot = _fileSnapshot;
        var expandedSnapshot = expanded._fileSnapshot;

        foreach (var kvp in oldSnapshot)
        {
            expandedSnapshot[kvp.Key] = kvp.Value;
        }

        // Paths discovered only by the post-expansion scan were never part of the extraction-time
        // baseline; omit them so the next change check reports them instead of silently trusting
        // content scanned after extraction/validation.
        var strippedAny = false;
        foreach (var path in expandedSnapshot.Keys.ToList())
        {
            if (!oldSnapshot.ContainsKey(path))
            {
                expandedSnapshot.Remove(path);
                strippedAny = true;
            }
        }

        if (strippedAny)
        {
            Interlocked.Exchange(ref expanded._hasUnbaselinedPaths, 1);
        }

        foreach (var kvp in _watcherDirtyPaths)
        {
            expanded._watcherDirtyPaths[kvp.Key] = 0;
        }

        if (Volatile.Read(ref _overflowed) != 0)
        {
            Interlocked.Exchange(ref expanded._overflowed, 1);
        }

        return expanded;
    }

    /// <summary>Number of SHA-256 file hashes computed so far (diagnostics/tests).</summary>
    internal long ContentHashComputations => Interlocked.Read(ref _contentHashComputations);

    public void MarkForceFullReload()
    {
        Interlocked.Exchange(ref _overflowed, 1);
    }

    /// <summary>
    /// Computes a deterministic SHA-256 fingerprint over the tracker's captured file snapshot
    /// (avoiding TOCTOU races where edits made during extraction get hashed onto an older snapshot).
    /// </summary>
    public string ComputeCapturedFingerprint() => HashFileMap(_fileSnapshot);

    /// <summary>
    /// Computes a deterministic SHA-256 fingerprint by scanning the given roots and extra files directly.
    /// </summary>
    public static string ComputeFingerprintForRoots(
        IEnumerable<string> rootDirectories,
        IEnumerable<string>? extraFiles = null,
        bool watchBinaries = false)
    {
        using var temp = new FileChangeTracker(rootDirectories, extraFiles, watchBinaries, enableWatchers: false);
        return temp.ComputeCapturedFingerprint();
    }

    private static string HashFileMap(Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)> scan)
    {
        var sb = new StringBuilder(scan.Count * 96);
        foreach (var kvp in scan.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).ThenBy(k => k.Key, StringComparer.Ordinal))
        {
            sb.Append(kvp.Key).Append('|')
              .Append(kvp.Value.LastWriteUtcTicks).Append('|')
              .Append(kvp.Value.Length).Append('|')
              .Append(kvp.Value.ContentHash).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static List<string> DeduplicateRoots(IEnumerable<string> directories)
    {
        var normalized = directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)))
            .Where(Directory.Exists)
            .Distinct(PathComparer)
            .OrderBy(d => d.Length)
            .ToList();

        var minimal = new List<string>();
        foreach (var dir in normalized)
        {
            var covered = minimal.Any(parent =>
                dir.Equals(parent, PathComparison) ||
                dir.StartsWith(parent + Path.DirectorySeparatorChar, PathComparison));
            if (!covered)
            {
                minimal.Add(dir);
            }
        }

        return minimal;
    }

    private FileSystemWatcher? TryCreateWatcher(string rootDir)
    {
        if (!Directory.Exists(rootDir))
        {
            return null;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(rootDir)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
            };

            // Attach handlers BEFORE enabling events so startup edits are never missed
            watcher.Changed += OnFileEvent;
            watcher.Created += OnFileEvent;
            watcher.Deleted += OnFileEvent;
            watcher.Renamed += OnRenamedEvent;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            var created = watcher;
            watcher = null;
            return created;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("watcher", $"Failed to create file watcher for '{rootDir}'.", ex);
            watcher?.Dispose();
            return null;
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        try
        {
            if (IsTrackedFile(e.FullPath))
            {
                _watcherDirtyPaths[Path.GetFullPath(e.FullPath)] = 0;
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("watcher", $"File watcher event handling failed for '{e.FullPath}'; forcing full reload.", ex);
            Interlocked.Exchange(ref _overflowed, 1);
        }
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        try
        {
            if (IsTrackedFile(e.OldFullPath))
            {
                _watcherDirtyPaths[Path.GetFullPath(e.OldFullPath)] = 0;
            }

            if (IsTrackedFile(e.FullPath))
            {
                _watcherDirtyPaths[Path.GetFullPath(e.FullPath)] = 0;
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("watcher", $"File watcher rename handling failed for '{e.FullPath}'; forcing full reload.", ex);
            Interlocked.Exchange(ref _overflowed, 1);
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Interlocked.Exchange(ref _overflowed, 1);
    }

    private Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)> ScanAllFiles(
        Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)>? previous = null,
        HashSet<string>? forceHashPaths = null)
    {
        var result = new Dictionary<string, (long, long, string)>(PathComparer);
        foreach (var root in _rootDirectories)
        {
            ScanDirectory(root, result, previous, forceHashPaths);
        }

        foreach (var extra in _extraFiles)
        {
            if (File.Exists(extra))
            {
                TryRecordFileStamp(extra, result, previous, forceHashPaths);
            }
        }

        return result;
    }

    private void TryRecordFileStamp(
        string path,
        Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)> result,
        Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)>? previous = null,
        HashSet<string>? forceHashPaths = null)
    {
        try
        {
            var info = new FileInfo(path);
            var fullName = info.FullName;
            var ticks = info.LastWriteTimeUtc.Ticks;
            var length = info.Length;

            if (previous is not null &&
                previous.TryGetValue(fullName, out var prev) &&
                prev.LastWriteUtcTicks == ticks &&
                prev.Length == length &&
                (forceHashPaths is null || !forceHashPaths.Contains(fullName)))
            {
                result[fullName] = prev;
                return;
            }

            Interlocked.Increment(ref _contentHashComputations);
            var contentHash = ComputeFileContentHash(fullName);
            if (string.IsNullOrEmpty(contentHash))
            {
                // Transient IO/locking errors must not be cached as a valid empty content hash.
                return;
            }
            result[fullName] = (ticks, length, contentHash);
        }
        catch (Exception ex)
        {
            // Ignore transient IO error
            ArchLensDiagnostics.Report("watcher", $"Failed to record file stamp for '{path}'.", ex);
        }
    }

    private static string ComputeFileContentHash(string fullPath)
    {
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 8192);
            var digest = SHA256.HashData(stream);
            return Convert.ToHexString(digest);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("watcher", $"Failed to compute content hash for '{fullPath}'.", ex);
            return string.Empty;
        }
    }

    private void ScanDirectory(
        string rootDir,
        Dictionary<string, (long, long, string)> result,
        Dictionary<string, (long LastWriteUtcTicks, long Length, string ContentHash)>? previous,
        HashSet<string>? forceHashPaths)
    {
        if (!Directory.Exists(rootDir))
        {
            return;
        }

        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            List<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir).ToList();
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("watcher", $"Failed to enumerate subdirectories of '{dir}'.", ex);
                continue;
            }

            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (!IsIgnoredDirectory(name))
                {
                    stack.Push(sub);
                }
                else if (name.Equals("obj", StringComparison.OrdinalIgnoreCase))
                {
                    // Track obj/project.assets.json (written by dotnet restore/build, untouched by MSBuildWorkspace)
                    // so failed or updated restores invalidate persistent SQLite cache automatically.
                    var assetsPath = Path.Combine(sub, "project.assets.json");
                    if (File.Exists(assetsPath))
                    {
                        TryRecordFileStamp(assetsPath, result, previous, forceHashPaths);
                    }
                }
            }

            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir).ToList();
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("watcher", $"Failed to enumerate files in '{dir}'.", ex);
                continue;
            }

            foreach (var file in files)
            {
                if (!IsRelevantFileName(file))
                {
                    continue;
                }

                TryRecordFileStamp(file, result, previous, forceHashPaths);
            }
        }
    }

    private bool IsTrackedFile(string fullPath)
    {
        if (!IsRelevantFileName(fullPath))
        {
            return false;
        }

        foreach (var root in _rootDirectories)
        {
            var relative = Path.GetRelativePath(root, fullPath);
            if (relative.StartsWith("..", StringComparison.Ordinal))
            {
                continue;
            }

            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (IsIgnoredDirectory(segments[i]))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    private bool IsIgnoredDirectory(string name)
    {
        if (_watchBinaries && name.Equals("bin", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IgnoredDirectories.Contains(name);
    }

    private bool IsRelevantFileName(string path)
    {
        var ext = Path.GetExtension(path);
        if (WatchedExtensions.Contains(ext))
        {
            return true;
        }

        if (_watchBinaries && (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                               ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        var fileName = Path.GetFileName(path);
        return fileName.Equals("global.json", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
               fileName.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnFileEvent;
                watcher.Created -= OnFileEvent;
                watcher.Deleted -= OnFileEvent;
                watcher.Renamed -= OnRenamedEvent;
                watcher.Error -= OnWatcherError;
                watcher.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
        }
        _watchers.Clear();
    }
}

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Resolves project analyzer references through process-wide load sessions that read analyzer assemblies
/// from memory. Roslyn's default loader maps analyzer files from disk, which keeps solution-local
/// generator/analyzer outputs locked for the lifetime of a long-running MCP process and blocks later builds.
/// </summary>
internal static class AnalyzerReferenceResolver
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly object CacheLock = new();
    private static AnalyzerLoadSession _currentSession = new();

    /// <summary>
    /// Pins an analyzer load session for one analyzer run so a rebuild or conflicting analyzer path detected
    /// on another thread cannot unload the AssemblyLoadContext while analyzers from this session are executing.
    /// </summary>
    internal sealed class SessionLease : IDisposable
    {
        private readonly AnalyzerLoadSession _session;
        private int _disposed;

        internal SessionLease(AnalyzerLoadSession session) => _session = session;

        internal ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(AnalyzerReference reference, string language)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(SessionLease));
            }

            if (reference is not AnalyzerFileReference fileReference ||
                string.IsNullOrWhiteSpace(fileReference.FullPath))
            {
                return reference.GetAnalyzers(language);
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(fileReference.FullPath);
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("analyzers", $"Failed to normalize analyzer path '{fileReference.FullPath}'; falling back to default resolution.", ex);
                return fileReference.GetAnalyzers(language);
            }

            AnalyzerFileReference? safeReference = null;
            var conflictingPath = false;
            lock (CacheLock)
            {
                if (!_session.TryGetReference(fullPath, out safeReference) &&
                    TryGetExistingFileStamp(fullPath, out var existingPath, out var stamp))
                {
                    if (_session.HasPathConflict(existingPath))
                    {
                        conflictingPath = true;
                    }
                    else
                    {
                        safeReference = _session.GetOrAddReference(existingPath, stamp);
                    }
                }
            }

            if (conflictingPath)
            {
                return ImmutableArray<DiagnosticAnalyzer>.Empty;
            }

            return safeReference is not null
                ? safeReference.GetAnalyzers(language)
                : fileReference.GetAnalyzers(language);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            ReleaseSession(_session);
        }
    }

    internal static SessionLease AcquireLease(IEnumerable<AnalyzerReference> references)
    {
        var items = new List<(string Path, FileStamp Stamp)>();
        foreach (var reference in references)
        {
            if (reference is AnalyzerFileReference fileReference &&
                !string.IsNullOrWhiteSpace(fileReference.FullPath) &&
                TryGetExistingFileStamp(fileReference.FullPath, out var fullPath, out var stamp))
            {
                items.Add((fullPath, stamp));
            }
        }

        lock (CacheLock)
        {
            if (items.Any(item => _currentSession.IsStale(item.Path, item.Stamp) || _currentSession.HasPathConflict(item.Path)))
            {
                var previous = _currentSession;
                _currentSession = new AnalyzerLoadSession();
                TryUnloadIfIdle(previous);
            }

            var session = _currentSession;
            session.AddRef();
            foreach (var item in items)
            {
                session.GetOrAddReference(item.Path, item.Stamp);
            }

            return new SessionLease(session);
        }
    }

    private static void ReleaseSession(AnalyzerLoadSession session)
    {
        lock (CacheLock)
        {
            session.Release();
            if (!ReferenceEquals(session, _currentSession))
            {
                TryUnloadIfIdle(session);
            }
        }
    }

    private static void TryUnloadIfIdle(AnalyzerLoadSession session)
    {
        if (session.RefCount == 0)
        {
            session.Unload();
        }
    }

    private static bool TryGetExistingFileStamp(string rawPath, out string fullPath, out FileStamp stamp)
    {
        fullPath = string.Empty;
        stamp = default;
        try
        {
            fullPath = Path.GetFullPath(rawPath);
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return false;
            }

            stamp = new FileStamp(info.Length, info.LastWriteTimeUtc);
            return true;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("analyzers", $"Failed to read analyzer file metadata for '{rawPath}'.", ex);
            return false;
        }
    }

    internal readonly record struct FileStamp(long Length, DateTime LastWriteUtc);

    internal sealed class AnalyzerLoadSession
    {
        private readonly MemoryAnalyzerAssemblyLoader _loader = new();
        private readonly Dictionary<string, (FileStamp Stamp, AnalyzerFileReference Reference)> _references = new(PathComparer);
        private int _refCount;

        internal int RefCount => _refCount;

        internal void AddRef() => _refCount++;

        internal void Release() => _refCount--;

        internal bool IsStale(string fullPath, FileStamp stamp) =>
            _references.TryGetValue(fullPath, out var existing) && existing.Stamp != stamp;

        internal bool HasPathConflict(string fullPath) => _loader.HasPathConflict(fullPath);

        internal bool TryGetReference(string fullPath, out AnalyzerFileReference? reference)
        {
            if (_references.TryGetValue(fullPath, out var existing))
            {
                reference = existing.Reference;
                return true;
            }

            reference = null;
            return false;
        }

        internal AnalyzerFileReference GetOrAddReference(string fullPath, FileStamp stamp)
        {
            if (_references.TryGetValue(fullPath, out var existing))
            {
                return existing.Reference;
            }

            _loader.AddDependencyLocation(fullPath);
            var reference = new AnalyzerFileReference(fullPath, _loader);
            _references[fullPath] = (stamp, reference);
            return reference;
        }

        internal void Unload()
        {
            _references.Clear();
            _loader.Unload();
        }
    }
}

/// <summary>
/// Shared analyzer loader for one load session: reads analyzer assemblies and their private dependencies
/// from byte streams into a single collectible AssemblyLoadContext so files stay writable on Windows and
/// type identity is shared across analyzer references.
/// </summary>
internal sealed class MemoryAnalyzerAssemblyLoader : IAnalyzerAssemblyLoader
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static readonly HashSet<string> HostProvidedAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ArchLens.Model",
        "ArchLens.Analysis",
        "ArchLens.Extraction.Roslyn",
        "ArchLens.Extraction.Metadata",
        "ArchLens.Rules.Yaml",
        "ArchLens.Query",
        "ArchLens.Mcp",
        "ArchLens.Cli",
        "Microsoft.CodeAnalysis",
        "Microsoft.CodeAnalysis.CSharp",
        "Microsoft.CodeAnalysis.Workspaces",
        "Microsoft.CodeAnalysis.CSharp.Workspaces",
        "Microsoft.CodeAnalysis.Workspaces.MSBuild"
    };

    private readonly object _sync = new();
    private readonly AssemblyLoadContext _context;
    private readonly List<string> _probeDirectories = [];
    private readonly HashSet<string> _knownProbeDirectories = new(PathComparer);
    private readonly List<AssemblyDependencyResolver> _resolvers = [];
    private readonly HashSet<string> _resolverPaths = new(PathComparer);
    private readonly Dictionary<string, string> _pathBySimpleName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Lazy<Assembly>> _lazyBySimpleName = new(StringComparer.OrdinalIgnoreCase);
    private bool _unloaded;

    public MemoryAnalyzerAssemblyLoader()
    {
        _context = new AnalyzerAssemblyLoadContext(this);
    }

    public void AddDependencyLocation(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        lock (_sync)
        {
            if (_unloaded)
            {
                return;
            }

            try
            {
                var normalized = Path.GetFullPath(fullPath);
                var isFile = File.Exists(normalized);
                var directory = isFile ? Path.GetDirectoryName(normalized) : normalized;
                AddProbeDirectory(directory);

                if (isFile)
                {
                    var simpleName = Path.GetFileNameWithoutExtension(normalized);
                    if (!string.IsNullOrEmpty(simpleName) &&
                        !_pathBySimpleName.ContainsKey(simpleName))
                    {
                        _pathBySimpleName[simpleName] = normalized;
                    }

                    if (File.Exists(Path.ChangeExtension(normalized, ".deps.json")) &&
                        _resolverPaths.Add(normalized))
                    {
                        try
                        {
                            _resolvers.Add(new AssemblyDependencyResolver(normalized));
                        }
                        catch (Exception ex)
                        {
                            // Malformed or unreadable deps.json falls back to directory probing
                            ArchLensDiagnostics.Report("analyzers", $"Failed to create dependency resolver for '{normalized}'.", ex);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Ignore malformed dependency hints
                ArchLensDiagnostics.Report("analyzers", $"Ignoring invalid analyzer dependency hint '{fullPath}'.", ex);
            }
        }
    }

    public Assembly LoadFromPath(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        var simpleName = Path.GetFileNameWithoutExtension(normalized);
        Lazy<Assembly> lazy;
        lock (_sync)
        {
            ThrowIfUnloaded();
            if (!_pathBySimpleName.TryGetValue(simpleName, out var loadPath))
            {
                loadPath = normalized;
                _pathBySimpleName[simpleName] = loadPath;
            }
            else if (!PathComparer.Equals(loadPath, normalized))
            {
                // A different file with the same simple name is already registered in this session;
                // returning the other assembly would run the wrong analyzer.
                throw new InvalidOperationException(
                    $"Analyzer assembly name conflict in load session: '{normalized}' conflicts with '{loadPath}'.");
            }

            lazy = GetOrCreateLazy(simpleName, loadPath);
        }

        return EvaluateLazy(simpleName, lazy);
    }

    internal bool HasPathConflict(string fullPath)
    {
        lock (_sync)
        {
            if (_unloaded)
            {
                return false;
            }

            var simpleName = Path.GetFileNameWithoutExtension(fullPath);
            return _pathBySimpleName.TryGetValue(simpleName, out var registeredPath) &&
                   !PathComparer.Equals(registeredPath, fullPath);
        }
    }

    internal Assembly? ResolveAssembly(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (string.IsNullOrEmpty(name) || IsHostProvidedAssembly(name) || Volatile.Read(ref _unloaded))
        {
            return null;
        }

        Lazy<Assembly>? lazy = null;
        lock (_sync)
        {
            if (_unloaded)
            {
                return null;
            }

            if (_lazyBySimpleName.TryGetValue(name, out var existingLazy))
            {
                lazy = existingLazy;
            }
            else
            {
                var resolvedPath = _pathBySimpleName.TryGetValue(name, out var registeredPath) &&
                                   !string.IsNullOrEmpty(registeredPath)
                    ? registeredPath
                    : ResolvePrivateDependencyPath(assemblyName);
                if (!string.IsNullOrEmpty(resolvedPath))
                {
                    _pathBySimpleName[name] = resolvedPath;
                    lazy = GetOrCreateLazy(name, resolvedPath);
                }
            }
        }

        if (lazy is not null)
        {
            return EvaluateLazy(name, lazy);
        }

        // Fall back to host assemblies only after analyzer-private copies were not found.
        try
        {
            return AssemblyLoadContext.Default.LoadFromAssemblyName(assemblyName);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or IOException)
        {
            ArchLensDiagnostics.Report("analyzers", $"Host assembly resolution failed for '{assemblyName.FullName}'.", ex);
            return null;
        }
    }

    internal string? ResolveUnmanagedDllPath(string unmanagedDllName)
    {
        lock (_sync)
        {
            if (_unloaded)
            {
                return null;
            }

            foreach (var resolver in _resolvers)
            {
                try
                {
                    var path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        return path;
                    }
                }
                catch (Exception ex)
                {
                    // Try the next resolver
                    ArchLensDiagnostics.Report("analyzers", $"Unmanaged dependency resolver failed for '{unmanagedDllName}'.", ex);
                }
            }
        }

        return null;
    }

    internal void Unload()
    {
        lock (_sync)
        {
            if (_unloaded)
            {
                return;
            }

            _unloaded = true;
            _lazyBySimpleName.Clear();
            _pathBySimpleName.Clear();
            _probeDirectories.Clear();
            _knownProbeDirectories.Clear();
            _resolvers.Clear();
            _resolverPaths.Clear();
        }

        try
        {
            _context.Unload();
        }
        catch (Exception ex)
        {
            // Best-effort reclaim of replaced analyzer assemblies
            ArchLensDiagnostics.Report("analyzers", "Failed to unload analyzer assembly load context.", ex);
        }
    }

    private void ThrowIfUnloaded()
    {
        if (_unloaded)
        {
            throw new ObjectDisposedException(nameof(MemoryAnalyzerAssemblyLoader));
        }
    }

    private Lazy<Assembly> GetOrCreateLazy(string simpleName, string fullPath)
    {
        if (_lazyBySimpleName.TryGetValue(simpleName, out var existing))
        {
            return existing;
        }

        var lazy = new Lazy<Assembly>(
            () => LoadAssemblyFromBytes(fullPath),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _lazyBySimpleName[simpleName] = lazy;
        return lazy;
    }

    private Assembly EvaluateLazy(string simpleName, Lazy<Assembly> lazy)
    {
        Assembly assembly;
        try
        {
            // Invoke outside _sync so runtime dependency binding callbacks (Load) never deadlock on our lock.
            assembly = lazy.Value;
        }
        catch
        {
            lock (_sync)
            {
                if (_lazyBySimpleName.TryGetValue(simpleName, out var current) && ReferenceEquals(current, lazy))
                {
                    _lazyBySimpleName.Remove(simpleName);
                }
            }

            throw;
        }

        var actualName = assembly.GetName().Name;
        if (!string.IsNullOrEmpty(actualName) &&
            !string.Equals(actualName, simpleName, StringComparison.OrdinalIgnoreCase))
        {
            lock (_sync)
            {
                if (!_unloaded && !_lazyBySimpleName.ContainsKey(actualName))
                {
                    _lazyBySimpleName[actualName] = lazy;
                }
            }
        }

        return assembly;
    }

    private void AddProbeDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        if (_knownProbeDirectories.Add(directory))
        {
            _probeDirectories.Add(directory);
        }

        // NuGet analyzer packages can place shared dependencies one folder above the C# analyzer folder
        // (analyzers/dotnet/<Dep>.dll alongside analyzers/dotnet/cs/<Analyzer>.dll).
        var parent = Directory.GetParent(directory)?.FullName;
        if (!string.IsNullOrEmpty(parent) && _knownProbeDirectories.Add(parent))
        {
            _probeDirectories.Add(parent);
        }
    }

    private string? ResolvePrivateDependencyPath(AssemblyName assemblyName)
    {
        foreach (var resolver in _resolvers)
        {
            try
            {
                var resolved = resolver.ResolveAssemblyToPath(assemblyName);
                if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
                {
                    return resolved;
                }
            }
            catch (Exception ex)
            {
                // Fall back to directory probing below
                ArchLensDiagnostics.Report("analyzers", $"Dependency resolver failed for '{assemblyName.Name}'; falling back to directory probing.", ex);
            }
        }

        var fileName = assemblyName.Name + ".dll";
        foreach (var directory in _probeDirectories)
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (!string.IsNullOrEmpty(assemblyName.CultureName))
            {
                var satellite = Path.Combine(directory, assemblyName.CultureName, fileName);
                if (File.Exists(satellite))
                {
                    return satellite;
                }
            }
        }

        return null;
    }

    private static bool IsHostProvidedAssembly(string name) =>
        HostProvidedAssemblyNames.Contains(name) ||
        name == "System" ||
        name.StartsWith("System.", StringComparison.Ordinal) ||
        name is "netstandard" or "mscorlib" or "Microsoft.CSharp" or "Microsoft.Win32.Primitives";

    private Assembly LoadAssemblyFromBytes(string fullPath)
    {
        var dllBytes = File.ReadAllBytes(fullPath);
        var pdbPath = Path.ChangeExtension(fullPath, ".pdb");
        Assembly? assembly = null;
        if (File.Exists(pdbPath))
        {
            try
            {
                var pdbBytes = File.ReadAllBytes(pdbPath);
                using var dllStream = new MemoryStream(dllBytes, writable: false);
                using var pdbStream = new MemoryStream(pdbBytes, writable: false);
                assembly = _context.LoadFromStream(dllStream, pdbStream);
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                // Retry without symbols below
                ArchLensDiagnostics.Report("analyzers", $"Failed to load analyzer symbols for '{fullPath}'; retrying without symbols.", ex);
                assembly = null;
            }
        }

        if (assembly is null)
        {
            using var dllStream = new MemoryStream(dllBytes, writable: false);
            try
            {
                assembly = _context.LoadFromStream(dllStream);
            }
            catch (FileLoadException)
            {
                var existing = FindLoadedAssembly(fullPath);
                if (existing is not null)
                {
                    return existing;
                }

                throw;
            }
        }

        return assembly;
    }

    private Assembly? FindLoadedAssembly(string fullPath)
    {
        try
        {
            var assemblyName = AssemblyName.GetAssemblyName(fullPath).Name;
            if (!string.IsNullOrEmpty(assemblyName))
            {
                foreach (var loaded in _context.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase))
                    {
                        return loaded;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Ignore metadata read failures
            ArchLensDiagnostics.Report("analyzers", $"Failed to inspect loaded analyzer assemblies for '{fullPath}'.", ex);
        }

        return null;
    }

    private sealed class AnalyzerAssemblyLoadContext(MemoryAnalyzerAssemblyLoader owner)
        : AssemblyLoadContext(name: "ArchLens.Analyzers", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => owner.ResolveAssembly(assemblyName);

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = owner.ResolveUnmanagedDllPath(unmanagedDllName);
            return path is null ? nint.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}

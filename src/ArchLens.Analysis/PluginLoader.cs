using System.Reflection;
using System.Runtime.Loader;
using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Dynamically discovers and loads user plugin assemblies from .archlens/plugins/ using isolated,
/// collectible AssemblyLoadContexts while sharing ArchLens.Model interface identities with the host.
/// Supports IArchitectureRule, ICustomMetricCalculator, and IEntryPointDetector extensions.
/// </summary>
public static class PluginLoader
{
    public const string DefaultRelativePluginsDir = ".archlens/plugins";

    private static readonly HashSet<string> ReservedMetricNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "complexity", "cyclomatic", "cyclomatic_complexity", "max_method_cyclomatic_complexity",
        "total_cyclomatic_complexity", "total_complexity", "total_cyclomatic",
        "cognitive", "cognitive_complexity", "max_method_cognitive_complexity", "total_cognitive_complexity", "total_cognitive",
        "lcom4", "cohesion", "coupling", "efferent", "efferent_coupling", "ce", "afferent", "afferent_coupling", "ca",
        "instability", "distance", "lines", "line_count", "loc", "size", "ctor", "constructor_params", "ctor_params",
        "god_class", "godclass"
    };

    public static string? DiscoverPluginsDirectory(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return null;
        }

        var full = Path.GetFullPath(targetPath);
        var dir = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        while (!string.IsNullOrWhiteSpace(dir))
        {
            var candidate = Path.Combine(dir, ".archlens", "plugins");
            if (Directory.Exists(candidate) && HasPluginAssemblies(candidate))
            {
                return candidate;
            }

            if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
            {
                break;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        return null;
    }

    private static bool HasPluginAssemblies(string pluginsDirectory)
    {
        try
        {
            foreach (var dllPath in Directory.EnumerateFiles(pluginsDirectory, "*.dll", SearchOption.TopDirectoryOnly))
            {
                if (!IsHostAssemblyName(Path.GetFileNameWithoutExtension(dllPath)))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("plugins", "Failed to enumerate plugin assemblies.", ex);
            return false;
        }

        return false;
    }

    public static LoadedPlugins LoadFromDirectory(string? pluginsDirectory, bool allowUnmanagedDlls = false)
    {
        if (string.IsNullOrWhiteSpace(pluginsDirectory) || !Directory.Exists(pluginsDirectory))
        {
            return LoadedPlugins.Empty;
        }

        var rules = new List<IArchitectureRule>();
        var metricCalculators = new List<ICustomMetricCalculator>();
        var entryPointDetectors = new List<IEntryPointDetector>();
        var loadedFiles = new List<string>();
        var diagnostics = new List<string>();
        var contexts = new List<PluginAssemblyLoadContext>();

        var dlls = Directory.GetFiles(pluginsDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var dllPath in dlls)
        {
            var fileName = Path.GetFileNameWithoutExtension(dllPath);
            if (IsHostAssemblyName(fileName))
            {
                continue;
            }

            TryLoadPluginFile(
                dllPath,
                allowUnmanagedDlls,
                rules,
                metricCalculators,
                entryPointDetectors,
                loadedFiles,
                diagnostics,
                contexts);
        }

        return new LoadedPlugins(rules, metricCalculators, entryPointDetectors, loadedFiles, diagnostics, contexts);
    }

    private static void TryLoadPluginFile(
        string dllPath,
        bool allowUnmanagedDlls,
        List<IArchitectureRule> rules,
        List<ICustomMetricCalculator> metricCalculators,
        List<IEntryPointDetector> entryPointDetectors,
        List<string> loadedFiles,
        List<string> diagnostics,
        List<PluginAssemblyLoadContext> contexts)
    {
        PluginAssemblyLoadContext? ctx = null;
        try
        {
            var fullDllPath = Path.GetFullPath(dllPath);
            ctx = new PluginAssemblyLoadContext(fullDllPath, allowUnmanagedDlls);
            var assembly = PluginLoaderHelpers.LoadAssemblyWithoutLocking(ctx, fullDllPath);
            var exportedTypes = GetExportedTypes(assembly, dllPath, diagnostics);

            // Stage per-assembly extensions before committing so an assembly-level failure never leaves
            // live instances pointing to an unloaded ALC.
            var asmRules = new List<IArchitectureRule>();
            var asmMetrics = new List<ICustomMetricCalculator>();
            var asmDetectors = new List<IEntryPointDetector>();
            CollectExtensions(exportedTypes, dllPath, diagnostics, asmRules, asmMetrics, asmDetectors);

            if (asmRules.Count > 0 || asmMetrics.Count > 0 || asmDetectors.Count > 0)
            {
                rules.AddRange(asmRules);
                metricCalculators.AddRange(asmMetrics);
                entryPointDetectors.AddRange(asmDetectors);
                contexts.Add(ctx);
                loadedFiles.Add(Path.GetFileName(dllPath));
            }
            else
            {
                ctx.Unload();
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("plugins", $"Failed to load plugin '{Path.GetFileName(dllPath)}'.", ex);
            diagnostics.Add($"Failed to load plugin '{Path.GetFileName(dllPath)}': {ex.Message}");
            TryUnload(ctx);
        }
    }

    private static Type[] GetExportedTypes(
        Assembly assembly,
        string dllPath,
        List<string> diagnostics)
    {
        try
        {
            return assembly.GetExportedTypes();
        }
        catch (ReflectionTypeLoadException rtle)
        {
            ArchLensDiagnostics.Report("plugins", $"Failed to load all exported types from plugin '{Path.GetFileName(dllPath)}'.", rtle);
            var exportedTypes = rtle.Types
                .Where(t => t is not null && (t.IsPublic || t.IsNestedPublic))
                .Cast<Type>()
                .ToArray();
            foreach (var loaderEx in rtle.LoaderExceptions.Where(e => e is not null))
            {
                diagnostics.Add($"Plugin '{Path.GetFileName(dllPath)}' partial type load warning: {loaderEx!.Message}");
            }
            return exportedTypes;
        }
    }

    private static void CollectExtensions(
        Type[] exportedTypes,
        string dllPath,
        List<string> diagnostics,
        List<IArchitectureRule> asmRules,
        List<ICustomMetricCalculator> asmMetrics,
        List<IEntryPointDetector> asmDetectors)
    {
        foreach (var type in exportedTypes)
        {
            if (!IsCandidatePluginType(type))
            {
                continue;
            }

            var instance = CreatePluginInstance(type, dllPath, diagnostics);
            if (instance is null)
            {
                continue;
            }

            if (instance is IArchitectureRule rule)
            {
                asmRules.Add(rule);
            }
            if (instance is ICustomMetricCalculator calc)
            {
                AddMetricCalculator(calc, type, dllPath, diagnostics, asmMetrics);
            }
            if (instance is IEntryPointDetector detector)
            {
                asmDetectors.Add(detector);
            }
        }
    }

    private static bool IsCandidatePluginType(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
        {
            return false;
        }

        return typeof(IArchitectureRule).IsAssignableFrom(type) ||
               typeof(ICustomMetricCalculator).IsAssignableFrom(type) ||
               typeof(IEntryPointDetector).IsAssignableFrom(type);
    }

    private static object? CreatePluginInstance(Type type, string dllPath, List<string> diagnostics)
    {
        if (type.GetConstructor(Type.EmptyTypes) is null)
        {
            diagnostics.Add($"Plugin type '{type.FullName}' in '{Path.GetFileName(dllPath)}' skipped: requires a public parameterless constructor.");
            return null;
        }

        try
        {
            return Activator.CreateInstance(type);
        }
        catch (Exception typeEx)
        {
            ArchLensDiagnostics.Report("plugins", $"Failed to instantiate plugin type '{type.FullName}' in '{Path.GetFileName(dllPath)}'.", typeEx);
            var inner = typeEx is TargetInvocationException tie && tie.InnerException is not null
                ? tie.InnerException
                : typeEx;
            diagnostics.Add($"Plugin type '{type.FullName}' in '{Path.GetFileName(dllPath)}' failed to instantiate: {inner.Message}");
            return null;
        }
    }

    private static void AddMetricCalculator(
        ICustomMetricCalculator calc,
        Type type,
        string dllPath,
        List<string> diagnostics,
        List<ICustomMetricCalculator> asmMetrics)
    {
        if (string.IsNullOrWhiteSpace(calc.MetricName) || ReservedMetricNames.Contains(calc.MetricName.Trim()))
        {
            diagnostics.Add($"Failed to load plugin metric '{type.FullName}' in '{Path.GetFileName(dllPath)}': custom metric name '{calc.MetricName}' shadows a reserved built-in metric.");
        }
        else
        {
            asmMetrics.Add(calc);
        }
    }

    private static void TryUnload(PluginAssemblyLoadContext? ctx)
    {
        try { ctx?.Unload(); }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("plugins", "Failed to unload plugin assembly load context.", ex);
        }
    }

    internal static bool IsHostAssemblyName(string? name) =>
        PluginLoaderHelpers.IsHostAssemblyName(name);
}

internal sealed class PluginAssemblyLoadContext(string pluginPath, bool allowUnmanagedDlls)
    : AssemblyLoadContext(Path.GetFileNameWithoutExtension(pluginPath), isCollectible: true)
{
    private readonly string _pluginDir = Path.GetDirectoryName(Path.GetFullPath(pluginPath)) ?? string.Empty;
    private readonly AssemblyDependencyResolver _resolver = new(Path.GetFullPath(pluginPath));

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Share host ArchLens assemblies from the default ALC so plugin implementations
        // are assignable to the host's IArchitectureRule / ICustomMetricCalculator / IEntryPointDetector.
        if (PluginLoaderHelpers.IsHostAssemblyName(assemblyName.Name))
        {
            return null;
        }

        var resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (resolvedPath is null && !string.IsNullOrWhiteSpace(assemblyName.Name) && !string.IsNullOrWhiteSpace(_pluginDir))
        {
            var siblingPath = Path.Combine(_pluginDir, $"{assemblyName.Name}.dll");
            if (File.Exists(siblingPath))
            {
                resolvedPath = siblingPath;
            }
        }
        return resolvedPath is not null ? PluginLoaderHelpers.LoadAssemblyWithoutLocking(this, resolvedPath) : null;
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        if (!allowUnmanagedDlls)
        {
            return nint.Zero;
        }

        var resolvedPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return resolvedPath is not null ? LoadUnmanagedDllFromPath(resolvedPath) : nint.Zero;
    }
}

public sealed class LoadedPlugins : IDisposable
{
    public static readonly LoadedPlugins Empty = new([], [], [], [], [], [], isSharedEmpty: true);

    private readonly List<IArchitectureRule> _rules;
    private readonly List<ICustomMetricCalculator> _metricCalculators;
    private readonly List<IEntryPointDetector> _entryPointDetectors;
    private readonly List<PluginAssemblyLoadContext> _contexts;
    private readonly bool _isSharedEmpty;
    private int _disposed;

    internal LoadedPlugins(
        List<IArchitectureRule> rules,
        List<ICustomMetricCalculator> metricCalculators,
        List<IEntryPointDetector> entryPointDetectors,
        IReadOnlyList<string> loadedPluginFiles,
        IReadOnlyList<string> diagnostics,
        List<PluginAssemblyLoadContext> contexts,
        bool isSharedEmpty = false)
    {
        _rules = rules;
        _metricCalculators = metricCalculators;
        _entryPointDetectors = entryPointDetectors;
        LoadedPluginFiles = loadedPluginFiles;
        Diagnostics = diagnostics;
        _contexts = contexts;
        _isSharedEmpty = isSharedEmpty;
    }

    public IReadOnlyList<IArchitectureRule> Rules => _rules;
    public IReadOnlyList<ICustomMetricCalculator> MetricCalculators => _metricCalculators;
    public IReadOnlyList<IEntryPointDetector> EntryPointDetectors => _entryPointDetectors;
    public IReadOnlyList<string> LoadedPluginFiles { get; }
    public IReadOnlyList<string> Diagnostics { get; }

    public bool HasAny => _rules.Count > 0 || _metricCalculators.Count > 0 || _entryPointDetectors.Count > 0;

    public void Dispose()
    {
        if (_isSharedEmpty)
        {
            return;
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var disposedObjects = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in _rules.Cast<object>().Concat(_metricCalculators).Concat(_entryPointDetectors))
        {
            if (item is IDisposable d && disposedObjects.Add(item))
            {
                try { d.Dispose(); } catch { }
            }
        }

        // Release strong references to plugin instances so collectible ALCs can be reclaimed by GC.
        _rules.Clear();
        _metricCalculators.Clear();
        _entryPointDetectors.Clear();

        foreach (var ctx in _contexts)
        {
            try { ctx.Unload(); }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("plugins", "Failed to unload plugin assembly load context.", ex);
            }
        }
        _contexts.Clear();
    }
}

internal static class PluginLoaderHelpers
{
    private static readonly HashSet<string> HostAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ArchLens.Model",
        "ArchLens.Analysis",
        "ArchLens.Extraction.Roslyn",
        "ArchLens.Extraction.Metadata",
        "ArchLens.Rules.Yaml",
        "ArchLens.Query",
        "ArchLens.Mcp",
        "ArchLens.Cli"
    };

    internal static bool IsHostAssemblyName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        HostAssemblyNames.Contains(name);

    internal static Assembly LoadAssemblyWithoutLocking(AssemblyLoadContext ctx, string fullDllPath)
    {
        var dllBytes = File.ReadAllBytes(fullDllPath);
        using var dllStream = new MemoryStream(dllBytes, writable: false);

        var pdbPath = Path.ChangeExtension(fullDllPath, ".pdb");
        if (File.Exists(pdbPath))
        {
            var pdbBytes = File.ReadAllBytes(pdbPath);
            using var pdbStream = new MemoryStream(pdbBytes, writable: false);
            return ctx.LoadFromStream(dllStream, pdbStream);
        }

        return ctx.LoadFromStream(dllStream);
    }
}

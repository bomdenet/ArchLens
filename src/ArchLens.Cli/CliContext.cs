using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;

namespace ArchLens.Cli;

internal sealed record LoadedRuleBundle(
    IReadOnlyList<IArchitectureRule> Rules,
    string Source,
    string? EffectiveRootNamespace,
    string? ConfigurationFingerprint,
    bool RequiresMethods,
    bool HasDeadCodeRule);

internal sealed class CliContext : IDisposable
{
    public CliCommandRequest Request { get; }
    public RoslynCodeGraphExtractor RoslynExtractor { get; }
    public MetadataCodeGraphExtractor MetadataExtractor { get; }
    public SqliteGraphCache? PersistentCache { get; }
    public WorkspaceSessionManager SessionManager { get; }
    public ArchitectureAnalyzerService Analyzer { get; }
    public YamlRuleSetProvider YamlProvider { get; }
    public JsonSerializerOptions JsonOpts { get; }

    public CliContext(CliCommandRequest request)
    {
        Request = request;
        RoslynExtractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
        MetadataExtractor = new MetadataCodeGraphExtractor();
        PersistentCache = request.NoCache ? null : new SqliteGraphCache();
        SessionManager = new WorkspaceSessionManager(
            [RoslynExtractor, MetadataExtractor],
            PersistentCache,
            workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
        Analyzer = new ArchitectureAnalyzerService();
        YamlProvider = new YamlRuleSetProvider();
        JsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };
    }

    public ICodeGraphExtractor ResolveExtractor() =>
        ResolveExtractor(Request.TargetPath, Request.Backend);

    public ICodeGraphExtractor ResolveExtractor(string targetPath, string? backend)
    {
        var trimmed = backend?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmed) && !trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Equals("il", StringComparison.OrdinalIgnoreCase) ||
                trimmed.Equals("metadata", StringComparison.OrdinalIgnoreCase))
            {
                return MetadataExtractor;
            }
            if (trimmed.Equals("roslyn", StringComparison.OrdinalIgnoreCase))
            {
                return RoslynExtractor;
            }
            throw new ArgumentException($"Unknown backend '{backend}'. Supported values: auto, roslyn, il.");
        }

        return RoslynExtractor.CanHandle(targetPath)
            ? RoslynExtractor
            : (MetadataExtractor.CanHandle(targetPath) ? MetadataExtractor : RoslynExtractor);
    }

    public static string ResolveCliTargetRoot(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return Directory.GetCurrentDirectory();
        }

        try
        {
            var resolved = RoslynCodeGraphExtractor.ResolveTargetFile(targetPath);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return Path.GetDirectoryName(resolved) ?? Directory.GetCurrentDirectory();
            }
        }
        catch
        {
            // Fall back to direct path directory when targetPath is not a Roslyn source target.
        }

        var full = Path.GetFullPath(targetPath);
        return Directory.Exists(full)
            ? full
            : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
    }

    public int EmitError(string errorCode, string message, string? details = null, GraphLoadStatus? loadStatus = null, bool writeSarif = true, int exitCode = 2)
    {
        var req = Request;
        if (writeSarif && req.SarifOutput && req.Command is "check" or "diff" or "analyzers")
        {
            var sarifErrs = string.IsNullOrWhiteSpace(details) ? new[] { message } : new[] { message, details };
            TryWriteFailureSarif(sarifErrs);
        }

        if (req.JsonOutput && !req.SarifOutput)
        {
            var payload = JsonSerializer.Serialize(new
            {
                error = errorCode,
                message,
                details = string.IsNullOrWhiteSpace(details) ? null : details,
                loadStatus
            }, JsonOpts);
            WriteMachineErrorJson(payload);
        }

        Console.Error.WriteLine(message.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ? message : $"Error: {message}");
        if (!string.IsNullOrWhiteSpace(details))
        {
            Console.Error.WriteLine($"Details: {details}");
        }
        return exitCode;
    }

    public int HandleUnhandledException(Exception ex)
    {
        var friendlyMsg = CliFormatting.FormatFriendlyErrorMessage(ex);
        CliFormatting.WriteFriendlyError(ex);
        if (Request.SarifOutput && Request.Command is "check" or "diff" or "analyzers")
        {
            TryWriteFailureSarif([friendlyMsg]);
        }

        if (Request.JsonOutput && !Request.SarifOutput)
        {
            var errorCode = CliFormatting.ClassifyErrorCode(ex);
            var payload = JsonSerializer.Serialize(new { error = errorCode, message = friendlyMsg }, JsonOpts);
            WriteMachineErrorJson(payload);
        }
        return 2;
    }

    public bool TryValidatePluginsDirectory(out int errorExitCode)
    {
        errorExitCode = 0;
        if (Request.Options.ContainsKey("plugins") && string.IsNullOrWhiteSpace(Request.ExplicitPluginsDir))
        {
            errorExitCode = EmitError("invalid_argument", "Option '--plugins' requires a non-empty directory path.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(Request.ExplicitPluginsDir) && !Directory.Exists(Request.ExplicitPluginsDir))
        {
            errorExitCode = EmitError("path_not_found", $"Plugins directory not found: '{Path.GetFullPath(Request.ExplicitPluginsDir)}'.");
            return false;
        }

        return true;
    }

    public LoadedPlugins LoadPlugins(string rootPath, bool commandUsesPlugins)
    {
        if (!commandUsesPlugins)
        {
            return LoadedPlugins.Empty;
        }

        if (!string.IsNullOrWhiteSpace(Request.ExplicitPluginsDir))
        {
            return PluginLoader.LoadFromDirectory(Request.ExplicitPluginsDir);
        }

        var discovered = PluginLoader.DiscoverPluginsDirectory(rootPath);
        if (discovered is null)
        {
            return LoadedPlugins.Empty;
        }

        if (!Request.AllowPlugins)
        {
            Console.Error.WriteLine($"[Plugin] Detected plugins in '{discovered}' but skipped for safety. Pass --allow-plugins (or set ARCHLENS_ALLOW_PLUGINS=1) to load repository plugins.");
            return LoadedPlugins.Empty;
        }

        return PluginLoader.LoadFromDirectory(discovered);
    }

    public int? CheckPluginLoadErrors(LoadedPlugins plugins, bool failOnError)
    {
        foreach (var diag in plugins.Diagnostics)
        {
            Console.Error.WriteLine($"[Plugin] {diag}");
        }

        if (Request.AllowPlugins && failOnError &&
            plugins.Diagnostics.Any(d =>
                d.StartsWith("Failed to load", StringComparison.OrdinalIgnoreCase) ||
                d.Contains("failed to instantiate", StringComparison.OrdinalIgnoreCase)))
        {
            return EmitError("plugin_load_error", "One or more opted-in plugins failed to load. Fix or remove the broken plugin DLL before running CI checks.");
        }

        return null;
    }

    public int? CheckEmptyWorkspaceGates(ArchitectureSnapshot snapshot, bool requireAnalyzableProjects)
    {
        if (snapshot.Graph.LoadStatus is { Degraded: true, ProjectsLoaded: 0 } emptyLoadStatus &&
            !snapshot.Graph.GetNodes(NodeKind.Type).Any())
        {
            var emptyMsg = $"Extraction produced an empty degraded graph (backend={emptyLoadStatus.Backend}, projectsLoaded=0/{emptyLoadStatus.ProjectsExpected}).";
            return EmitError("degraded_workspace", emptyMsg, emptyLoadStatus.Note, emptyLoadStatus);
        }

        if (requireAnalyzableProjects &&
            snapshot.Graph.Projects.Count == 0 &&
            !snapshot.Graph.GetNodes(NodeKind.Type).Any())
        {
            var testHint = snapshot.Graph.ExcludedTestProjectCount > 0
                ? $" ({snapshot.Graph.ExcludedTestProjectCount} test project(s) excluded; pass --include-tests to include them)."
                : " (verify the solution/project path contains C# projects).";
            var errMsg = $"No analyzable projects were loaded for '{Request.Command}'{testHint}";
            return EmitError("empty_workspace", errMsg);
        }

        return null;
    }

    public int? CheckDegradedGate(
        GraphLoadStatus? loadStatus,
        bool includeDegraded,
        string actionDescription,
        bool allowCompleteIl = false)
    {
        if (includeDegraded || loadStatus is not { Degraded: true })
        {
            return null;
        }

        var isIl = string.Equals(loadStatus.Backend, "il", StringComparison.OrdinalIgnoreCase);
        if (allowCompleteIl && isIl && loadStatus.ProjectsLoaded >= loadStatus.ProjectsExpected)
        {
            return null;
        }

        var degradedNames = loadStatus.DegradedProjects is { Count: > 0 }
            ? $"; degraded: {string.Join(", ", loadStatus.DegradedProjects)}"
            : string.Empty;

        string errMsg;
        if (isIl && loadStatus.ProjectsLoaded < loadStatus.ProjectsExpected)
        {
            errMsg = $"Partially built IL solution ({loadStatus.ProjectsLoaded}/{loadStatus.ProjectsExpected} projects loaded; missing: {string.Join(", ", loadStatus.DegradedProjects ?? [])}). Build all projects, pass --backend roslyn, or pass --include-degraded.";
        }
        else
        {
            errMsg = $"Degraded Roslyn workspace ({loadStatus.ProjectsLoaded}/{loadStatus.ProjectsExpected} projects loaded cleanly{degradedNames}) during {actionDescription}. Fix restore/compile errors or pass --include-degraded to allow partial data.";
        }

        return EmitError("degraded_workspace", errMsg, loadStatus.Note, loadStatus);
    }

    public ExtractionOptions BuildExtractionOptions(
        bool? includeMethodsOverride = null,
        bool? includeAnalyzersOverride = null,
        bool scanTestReferences = false,
        IReadOnlyList<string>? analyzerCategoriesOverride = null,
        string? analyzerProfileOverride = null)
    {
        var incAnalyzers = includeAnalyzersOverride ?? Request.IncludeAnalyzers;
        return new ExtractionOptions(
            IncludeTestProjects: Request.IncludeTests,
            IncludeGeneratedCode: Request.IncludeGenerated,
            IncludeMethods: includeMethodsOverride ?? Request.IncludeMethods,
            TargetFramework: Request.TargetFramework,
            IncludeAnalyzerDiagnostics: incAnalyzers,
            AnalyzerCategories: analyzerCategoriesOverride ?? Request.AnalyzerCategories,
            Backend: Request.Backend,
            ElevateAnalyzerSeverity: Request.ElevateWarnings,
            ScanTestReferences: scanTestReferences,
            AnalyzerProfile: incAnalyzers ? (analyzerProfileOverride ?? Request.AnalyzerProfile) : null);
    }

    public void WriteOutput(string content, string? outputFile = null)
    {
        var target = outputFile;
        if (!string.IsNullOrWhiteSpace(target))
        {
            var trimmed = target.Trim();
            var endsWithSep = trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar);
            var full = Path.GetFullPath(trimmed);
            if (endsWithSep || Directory.Exists(full))
            {
                throw new ArgumentException($"Output path '{full}' is a directory. Specify a file path to '--output' (e.g. '{Path.Combine(full, "output.txt")}').");
            }
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(full, content);
            Console.WriteLine($"Wrote output to {full}");
        }
        else
        {
            Console.WriteLine(content);
        }
    }

    public void WriteTextOutput(Action<TextWriter> render, string? outputFile = null)
    {
        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            using var sw = new StringWriter();
            render(sw);
            WriteOutput(sw.ToString(), outputFile);
        }
        else
        {
            render(Console.Out);
        }
    }

    public static string ResolveOutputFilePath(string outputPath, string defaultFileName, bool treatExtensionlessAsDirectory = false)
    {
        var trimmed = outputPath.Trim();
        var endsWithSep = trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(trimmed);
        if (endsWithSep || Directory.Exists(full) || (treatExtensionlessAsDirectory && !File.Exists(full) && string.IsNullOrEmpty(Path.GetExtension(full))))
        {
            return Path.Combine(full, defaultFileName);
        }
        return full;
    }

    private void WriteMachineErrorJson(string payload)
    {
        // For baseline/init, --output designates the generated artifact (.archlens-baseline.json / .archlens.yaml), not the JSON error envelope.
        var writeToFile = !string.IsNullOrWhiteSpace(Request.OutputFile) &&
                          Request.Command is not ("baseline" or "init");
        if (!writeToFile)
        {
            Console.Out.WriteLine(payload);
            return;
        }

        try
        {
            WriteOutput(payload, Request.OutputFile);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: Could not write error JSON to '{Request.OutputFile}': {ex.Message}");
            Console.Out.WriteLine(payload);
        }
    }

    private void TryWriteFailureSarif(IReadOnlyList<string> errors)
    {
        try
        {
            WriteOutput(SarifExporter.Export(toolErrors: errors, executionSuccessful: false), Request.OutputFile);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: Could not write failure SARIF to '{Request.OutputFile}': {ex.Message}");
        }
    }

    public void Dispose()
    {
        SessionManager.Dispose();
        PersistentCache?.Dispose();
        RoslynExtractor.Dispose();
    }
}

internal static class CliRuleLoader
{
    public static LoadedRuleBundle LoadRules(
        YamlRuleSetProvider yamlProvider,
        Dictionary<string, string> options,
        string targetPath,
        bool strictEmptyFileError = true)
    {
        var loadedRules = new List<IArchitectureRule>();
        var ruleSources = new List<string>();
        string? yamlRootNamespace = null;
        var rootNamespaceOption = options.GetValueOrDefault("root-namespace");

        List<string>? cliPresetTokens = ParsePresetTokens(options, ruleSources);

        string? rulesFileFingerprint = null;
        IReadOnlyList<string>? effectivePresetsForFingerprint = cliPresetTokens;

        if (options.TryGetValue("rules", out var explicitRulesOpt))
        {
            var fullRules = ValidateRulesFilePath(yamlProvider, explicitRulesOpt);
            var loadedFromExplicit = yamlProvider.LoadRules(
                fullRules, rootNamespaceOption, cliPresetTokens,
                out yamlRootNamespace, out rulesFileFingerprint, out var mergedYamlPresets);
            effectivePresetsForFingerprint = mergedYamlPresets;
            if (loadedFromExplicit.Count == 0)
            {
                if (!strictEmptyFileError || yamlProvider.HasPolicyMetadata(fullRules))
                {
                    ruleSources.Add($"built-in ('{fullRules}' defines 0 rules)");
                }
                else
                {
                    throw new InvalidDataException($"Rules file '{fullRules}' defines 0 rules and no preset. Add at least one rule or 'preset:' entry, or omit --rules to use built-in defaults.");
                }
            }
            else
            {
                loadedRules = ArchitecturePresets.MergeRulesById(loadedRules, loadedFromExplicit);
                ruleSources.Add(fullRules);
            }
        }
        else if (cliPresetTokens is { Count: > 0 })
        {
            loadedRules = LoadPresetRules(cliPresetTokens, rootNamespaceOption);
        }
        else
        {
            var discovered = YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(targetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
            if (discovered is not null)
            {
                var loadedDiscovered = yamlProvider.LoadRules(
                    discovered, rootNamespaceOption, null,
                    out yamlRootNamespace, out rulesFileFingerprint, out var mergedDiscoveredPresets);
                effectivePresetsForFingerprint = mergedDiscoveredPresets;
                if (loadedDiscovered.Count > 0)
                {
                    loadedRules.AddRange(loadedDiscovered);
                    ruleSources.Add(discovered);
                }
                else
                {
                    ruleSources.Add($"built-in ('{discovered}' defines 0 rules)");
                }
            }
        }

        var effectiveRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOption)
            ? rootNamespaceOption
            : yamlRootNamespace;

        if (loadedRules.Count == 0)
        {
            loadedRules.Add(new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project));
            loadedRules.Add(new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace));
            if (ruleSources.Count == 0)
            {
                ruleSources.Add("built-in");
            }
        }

        var fingerprint = YamlRuleSetProvider.GetConfigurationFingerprint(
            rulesFileFingerprint, effectivePresetsForFingerprint, effectiveRootNs);

        var requiresMethods = HasMethodScopedRule(loadedRules);
        var hasDeadCode = loadedRules.OfType<NoDeadCodeRule>().Any();
        return new LoadedRuleBundle(loadedRules, string.Join(" + ", ruleSources), effectiveRootNs, fingerprint, requiresMethods, hasDeadCode);
    }

    public static string ValidateRulesFilePath(YamlRuleSetProvider yamlProvider, string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("'--rules' path cannot be empty. Pass an existing .archlens.yaml/.yml file or omit '--rules' to auto-discover.");
        }

        var full = Path.GetFullPath(trimmed);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"Rules file not found: '{full}'.", full);
        }

        if (!yamlProvider.CanLoad(full))
        {
            throw new InvalidDataException($"Unsupported rules file format '{full}'. Expected a .yaml or .yml file.");
        }

        return full;
    }

    public static bool HasMethodScopedRule(IEnumerable<IArchitectureRule> rules) =>
        rules.Any(r => r switch
        {
            NoCyclesRule nc => nc.Scope == NodeKind.Method,
            NoDeadCodeRule nd => nd.Scope == NodeKind.Method,
            MaxMetricRule mm => mm.Scope == NodeKind.Method,
            _ => false
        });

    public static IReadOnlyList<IArchitectureRule> CombineAndValidate(
        IReadOnlyList<IArchitectureRule> baseRules,
        IReadOnlyList<IArchitectureRule> pluginRules)
    {
        if (pluginRules.Count == 0) return baseRules;
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in baseRules) seen[r.Id] = r.Name;
        foreach (var pr in pluginRules)
        {
            if (seen.TryGetValue(pr.Id, out var existingName))
            {
                throw new InvalidOperationException(
                    $"Duplicate rule id '{pr.Id}': plugin rule '{pr.Name}' collides with existing rule '{existingName}'. Use a unique rule id in the plugin or YAML.");
            }
            seen[pr.Id] = pr.Name;
        }
        return [.. baseRules, .. pluginRules];
    }

    private static List<string>? ParsePresetTokens(Dictionary<string, string> options, List<string> ruleSources)
    {
        if (!options.TryGetValue("preset", out var rawPresetOption))
        {
            return null;
        }

        var presetTokens = rawPresetOption.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (presetTokens.Length == 0)
        {
            var available = string.Join(", ", ArchitecturePresets.All.Select(p => p.Id));
            throw new ArgumentException($"'--preset' value cannot be empty. Supported presets: {available}.");
        }

        var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPreset in presetTokens)
        {
            var canonical = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolved) ? resolved : rawPreset;
            if (seenPresets.Add(canonical))
            {
                ruleSources.Add($"preset:{canonical}");
            }
        }
        return presetTokens.ToList();
    }

    private static List<IArchitectureRule> LoadPresetRules(List<string> presetTokens, string? rootNamespaceOption)
    {
        var loaded = new List<IArchitectureRule>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPreset in presetTokens)
        {
            var canonical = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolved) ? resolved : rawPreset;
            if (seen.Add(canonical))
            {
                loaded = ArchitecturePresets.MergeRulesById(loaded, ArchitecturePresets.CreateRules(rawPreset, rootNamespaceOption));
            }
        }
        return loaded;
    }
}

internal static partial class CliFormatting
{
    private const int MaxCompactMethodParamListLength = 100;

    [GeneratedRegex(@"(?:global::)?\b(?:[A-Za-z_][A-Za-z0-9_]*\.)+", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedNamespacePrefixRegex();

    private static readonly (string Full, string Short)[] CompactPrimitiveReplacements =
    [
        ("System.String", "string"),
        ("System.Int32", "int"),
        ("System.Int64", "long"),
        ("System.Int16", "short"),
        ("System.UInt32", "uint"),
        ("System.UInt64", "ulong"),
        ("System.Boolean", "bool"),
        ("System.Double", "double"),
        ("System.Single", "float"),
        ("System.Decimal", "decimal"),
        ("System.Byte", "byte"),
        ("System.Char", "char"),
        ("System.Object", "object"),
        ("System.Void", "void")
    ];

    public static HashSet<string> FindDuplicateTypeFullNames(CodeGraph graph)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var dupes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            if (!seen.Add(node.FullName))
            {
                dupes.Add(node.FullName);
            }
        }
        return dupes;
    }

    public static string DisambiguateTypeName(CodeGraph graph, HashSet<string> duplicateFullNames, string nodeId, string fullName, string? projectName = null)
    {
        if (!duplicateFullNames.Contains(fullName))
        {
            return fullName;
        }

        if (nodeId.Contains("::", StringComparison.Ordinal))
        {
            return nodeId;
        }

        var proj = !string.IsNullOrWhiteSpace(projectName)
            ? projectName
            : graph.FindNode(nodeId)?.ProjectName;
        return !string.IsNullOrWhiteSpace(proj) ? $"{proj}::{fullName}" : nodeId;
    }

    public static string CompactMethodSignature(string fullName)
    {
        var openParen = fullName.IndexOf('(');
        if (openParen < 0)
        {
            return fullName;
        }

        var prefix = fullName[..openParen];
        var closeParen = fullName.LastIndexOf(')');
        var hasClosingParen = closeParen > openParen;
        var rawParams = hasClosingParen
            ? fullName[(openParen + 1)..closeParen]
            : fullName[(openParen + 1)..];
        var suffix = hasClosingParen ? fullName[(closeParen + 1)..] : string.Empty;

        var paramsPart = rawParams;
        foreach (var (full, shortName) in CompactPrimitiveReplacements)
        {
            paramsPart = paramsPart.Replace(full, shortName, StringComparison.Ordinal);
        }
        paramsPart = QualifiedNamespacePrefixRegex().Replace(paramsPart, string.Empty);

        if (paramsPart.Length > MaxCompactMethodParamListLength)
        {
            paramsPart = TruncateParameterList(paramsPart, MaxCompactMethodParamListLength);
        }

        return hasClosingParen
            ? $"{prefix}({paramsPart}){suffix}"
            : $"{prefix}({paramsPart}";
    }

    private static string TruncateParameterList(string paramList, int maxLength)
    {
        const string commaEllipsis = ", ...";
        const string ellipsis = "...";
        if (paramList.Length <= maxLength)
        {
            return paramList;
        }

        var commaLimit = Math.Min(maxLength - commaEllipsis.Length, paramList.Length - 1);
        if (commaLimit > 0)
        {
            var cut = paramList.LastIndexOf(',', commaLimit);
            if (cut >= maxLength / 3)
            {
                return paramList[..cut].TrimEnd() + commaEllipsis;
            }
        }

        var budget = Math.Max(1, maxLength - ellipsis.Length);
        return paramList[..budget].TrimEnd(' ', ',', '<', '(') + ellipsis;
    }

    public static List<string> CollectWorkspaceSelectionWarnings(CodeGraph graph) =>
        graph.Diagnostics
            .Where(d => d.Severity == ExtractionDiagnosticSeverity.Warning &&
                        d.Message.StartsWith("Multiple solution files found", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    public static void WriteLoadStatusTextNotice(TextWriter w, GraphLoadStatus? ls)
    {
        if (ls is null || (!ls.Degraded && !ls.Approximate))
        {
            return;
        }

        if (ls.Degraded)
        {
            w.WriteLine($"Load Status: backend={ls.Backend}, projectsLoaded={ls.ProjectsLoaded}/{ls.ProjectsExpected}, degraded=True, approximate={ls.Approximate}");
        }
        if (!string.IsNullOrWhiteSpace(ls.Note))
        {
            w.WriteLine($"Note: {ls.Note}");
        }
    }

    public static bool IsSdkNotFoundException(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur.Message.Contains("hostfxr_resolve_sdk2", StringComparison.OrdinalIgnoreCase) ||
                (cur.Message.Contains("global.json", StringComparison.OrdinalIgnoreCase) &&
                 cur.Message.Contains("SDK", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    public static string ClassifyErrorCode(Exception ex) =>
        IsSdkNotFoundException(ex)
            ? "sdk_not_found"
            : ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "path_not_found",
                ArgumentException => "invalid_argument",
                InvalidDataException => "invalid_data",
                NotSupportedException => "unsupported",
                InvalidOperationException => "invalid_operation",
                _ => "error"
            };

    public static string FormatFriendlyErrorMessage(Exception ex)
    {
        if (IsSdkNotFoundException(ex))
        {
            return $"The .NET SDK required by global.json could not be resolved on this machine ({ex.Message.Split('\n')[0].Trim()}). Install the required SDK or update global.json (or use --backend il on pre-built assemblies).";
        }
        return ex.Message;
    }

    public static void WriteFriendlyError(Exception ex)
    {
        var message = FormatFriendlyErrorMessage(ex);
        var hint = IsSdkNotFoundException(ex)
            ? "Check global.json in the target directory (or ancestor directories) and run 'dotnet --list-sdks' to see installed .NET SDK versions."
            : ex switch
            {
                FileNotFoundException or DirectoryNotFoundException =>
                    "Verify the target path exists and points to a .slnx, .sln, .csproj, .dll, or directory containing one.",
                UnauthorizedAccessException =>
                    "If --output was pointed at a directory, pass a file path (e.g. --output report.html) or ensure write permissions.",
                NotSupportedException =>
                    "Supported inputs: .slnx, .sln, .csproj, .dll, .exe (or directory). Supported backends: auto, roslyn, il.",
                ArgumentException =>
                    "Run 'archlens --help' to inspect valid options and syntax.",
                _ => null
            };

        Console.Error.WriteLine($"Error: {message}");
        if (!string.IsNullOrWhiteSpace(hint))
        {
            Console.Error.WriteLine($"Hint: {hint}");
        }
    }
}

using System.ComponentModel;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ArchLens.Mcp;

public sealed record PluginHostOptions(
    bool AllowRepoPlugins = false,
    string? ExplicitPluginsDirectory = null);

/// <summary>
/// Coarse-grained, token-efficient MCP tools for AI coding agents analyzing C# architecture.
/// Tool names omit the redundant "archlens_" prefix since MCP clients/harnesses namespace tools by server name.
/// Repository-local plugins (.archlens/plugins/*.dll) are loaded only when explicitly opted in at host startup
/// (--allow-plugins or ARCHLENS_ALLOW_PLUGINS=1) to prevent untrusted code execution.
/// </summary>
[McpServerToolType]
public sealed class ArchLensTools(
    WorkspaceSessionManager sessions,
    ArchitectureAnalyzerService analyzer,
    GraphSqlQueryEngine sqlEngine,
    IEnumerable<IRuleSetProvider> ruleProviders,
    PluginHostOptions? pluginHostOptions = null)
{
    private readonly PluginHostOptions _pluginOptions = pluginHostOptions ?? new PluginHostOptions();

    [McpServerTool(Name = "overview", Title = "Solution Overview", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Load (or read cached with auto-invalidation and persistent SQLite cache) C# solution/project/assemblies and return a compact architectural overview with load health status. Note: cold Roslyn loads on healthy solutions take ~10-45s (unrestored repos with MSBuild failures can take longer; clean snapshots are cached across processes for <1s warm loads, while degraded snapshots are re-evaluated across sessions so restore/compile fixes take effect immediately; Roslyn MSBuildWorkspace design-time evaluation may refresh standard MSBuild intermediate files under obj/ without touching tracked source files — use backend='il' for ~1s zero-write approximate overview on built assemblies). Reports actionable namespaceCycleCount (matching check_rules defaults) plus namespaceCycleCountRaw and suppressedNamespaceCycles when noise cycles (EF migrations, parent-child namespaces) are suppressed.")]
    public Task<CallToolResult> GetOverviewAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Set true to force a full reload from disk (disk changes are normally auto-detected).")] bool refresh = false,
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Include method-level call graph nodes (default: false; first method-scope load takes ~10-60s on large solutions).")] bool includeMethods = false,
        [Description("Return only summary counts and loadStatus without project/namespace arrays (default: false).")] bool summaryOnly = false,
        [Description("Include NuGet packageReferences lists on each project (or compact unique packages list when summaryOnly is true). Default: false.")] bool includePackages = false,
        [Description("Return full untruncated diagnostic messages instead of 220-char single-line summaries (and include diagnostics even when summaryOnly is true). Default: false.")] bool includeFullDiagnostics = false,
        [Description("Maximum top namespaces to return (default: 25, max: 200).")] int topNamespacesLimit = 25,
        [Description("Optional target framework moniker for multi-targeted projects (e.g. 'net8.0', 'net10.0').")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn' (full source semantics), or 'il' (fast compiled .dll+.pdb reader; auto-selects the most recently built .dll under bin/ or pass a specific .dll path).")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(topNamespacesLimit, "topNamespacesLimit");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var report = analyzer.GetOverview(snapshot, Math.Clamp(topNamespacesLimit, 1, 200));
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatOverview(report, summaryOnly, includePackages, includeFullDiagnostics));
        }, cancellationToken);

    [McpServerTool(Name = "dependency_graph", Title = "Dependency Graph", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Return the dependency graph and detected cycles at project, namespace, type, or method scope. Defaults to compact node-index edges [[fromIdx,toIdx]] strictly scoped to returned nodes.")]
    public Task<CallToolResult> GetDependencyGraphAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Granularity: 'project', 'namespace' (default), 'type', or 'method' (first method-scope load takes ~10-60s on large solutions).")] string scope = "namespace",
        [Description("Optional glob filter (e.g. 'MyApp.Domain.*').")] string? filter = null,
        [Description("Maximum number of nodes to return (default: 50, max: 200).")] int maxNodes = 50,
        [Description("Maximum number of edges between returned nodes to return (default: auto ~3x maxNodes, max: 500).")] int? maxEdges = null,
        [Description("Include detected cycles array (default: true for 'compact'/'full', false for 'names' unless explicitly set to true).")] bool? includeCycles = null,
        [Description("Maximum number of cycles to return (default: 20, max: 100).")] int maxCycles = 20,
        [Description("Include suppressed noise namespace cycles (EF migrations, parent-child) in cycles list (default: false — matches overview/check_rules).")] bool includeSuppressedCycles = false,
        [Description("Output edge format: 'compact' (default, edges as [fromIdx, toIdx] pairs), 'full' ({from, to} objects), or 'names' (lightweight nodes-only list, omits edges and cycles array unless includeCycles: true).")] string format = "compact",
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxNodes, "maxNodes");
            if (maxEdges.HasValue) RequireNonNegative(maxEdges.Value, "maxEdges");
            RequireNonNegative(maxCycles, "maxCycles");
            var nodeScope = ParseScope(scope);
            ValidateFilterGlob(filter);
            var normalizedFormat = ValidateDependencyGraphFormat(format);
            var effectiveIncludeCycles = includeCycles ?? (normalizedFormat != "names");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: nodeScope == NodeKind.Method, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var clampedNodes = Math.Clamp(maxNodes, 1, 200);
            int? effectiveMaxEdges = normalizedFormat == "names"
                ? null
                : maxEdges.HasValue
                    ? Math.Clamp(maxEdges.Value, 0, 500)
                    : Math.Clamp(clampedNodes * 3, 20, 300);
            var report = analyzer.GetDependencyGraph(
                snapshot.Graph, nodeScope, filter, clampedNodes, effectiveMaxEdges, effectiveIncludeCycles, Math.Clamp(maxCycles, 0, 100), includeSuppressedCycles);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDependencyGraph(report, normalizedFormat, effectiveIncludeCycles, snapshot.Graph.LoadStatus, effectiveMaxEdges));
        }, cancellationToken);

    [McpServerTool(Name = "hotspots", Title = "Architectural Hotspots", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Find top architectural hotspots (cyclomatic/cognitive complexity, LCOM4 cohesion, coupling, god classes, unstable namespaces, bloated constructors, or custom plugin metrics). Returns compact sort-tailored JSON fields by default (e.g. 'maxMethodComplexity'/'cyclomaticComplexity' for complexity, 'maxMethodCognitive'/'cognitive' for cognitive); pass fields='all' or explicit full metric field names (e.g. 'cognitiveComplexity,maxMethodCognitiveComplexity,lineCount,location') for full names. Note: 'complexity' and 'cognitive' rank by peak method complexity, whereas 'total_complexity'/'total_cognitive' rank by type total. Cold scope='method' extraction on healthy large solutions takes ~30-90s (unrestored/degraded repos can take longer; cached thereafter).")]
    public Task<CallToolResult> GetHotspotsAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Metric to rank by: 'complexity' (default, peak method CC), 'total_complexity', 'god_class' (type scope only), 'cognitive' (peak method cognitive), 'total_cognitive', 'lcom4' (type scope only), 'coupling', 'afferent', 'instability', 'distance' (namespace scope only), 'lines', 'ctor' (type scope only), or any custom plugin metric name.")] string sortBy = "complexity",
        [Description("Granularity: 'type' (default), 'namespace', or 'method'.")] string scope = "type",
        [Description("Optional glob filter (e.g. 'MyApp.*').")] string? filter = null,
        [Description("Number of top hotspots to return (default: 15, max: 100).")] int topN = 15,
        [Description("Zero-based pagination offset (default: 0).")] int offset = 0,
        [Description("Optional comma-separated fields to return (e.g. 'cognitiveComplexity,maxMethodCognitiveComplexity,lineCount,location' or 'all'). Omit for compact sort-tailored fields.")] string? fields = null,
        [Description("Return only summary counts without item list (default: false).")] bool summaryOnly = false,
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(topN, "topN");
            RequireNonNegative(offset, "offset");
            var nodeScope = ParseHotspotsScope(scope);
            ValidateFilterGlob(filter);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: nodeScope == NodeKind.Method, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            using var plugins = LoadRepoPlugins(snapshot.Graph.RootPath, out _);
            McpResponseFormatter.ValidateHotspotFields(fields, plugins.MetricCalculators.Select(c => c.MetricName));
            var clampedTopN = Math.Clamp(topN, 1, 100);
            var report = analyzer.GetHotspots(snapshot.Graph, sortBy, filter, nodeScope, int.MaxValue, plugins.MetricCalculators);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatHotspots(snapshot.Graph, report, offset, clampedTopN, fields, summaryOnly));
        }, cancellationToken);

    [McpServerTool(Name = "check_rules", Title = "Check Architecture Rules", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Evaluate architecture rules from .archlens.yaml, built-in architectural presets, and enabled plugins, optionally aggregating Roslyn analyzer diagnostics.")]
    public Task<CallToolResult> CheckRulesAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Optional path to a .archlens.yaml rule file. Auto-discovered if omitted.")] string? rulesPath = null,
        [Description("Optional built-in architectural preset: 'clean-architecture' (aliases: clean, onion), 'vertical-slice' (vsa, slices), 'modular-monolith' (modular, modules), or 'ddd' (domain-driven-design).")] string? preset = null,
        [Description("Optional root namespace prefix for presets (e.g. 'MyApp').")] string? rootNamespace = null,
        [Description("Maximum violations to return (default: 50, max: 200).")] int maxViolations = 50,
        [Description("Zero-based pagination offset (default: 0).")] int offset = 0,
        [Description("Return only violation counts without violation items (default: false).")] bool summaryOnly = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Include method-level call graph nodes (auto-enabled if rules require method graph).")] bool includeMethods = false,
        [Description("Include Roslyn analyzer diagnostics (Design, Maintainability, Performance) in the report (default: false; cold analyzer run adds ~15-60s).")] bool includeAnalyzers = false,
        [Description("Optional comma-separated Roslyn analyzer categories (default: 'Design,Maintainability,Performance'; use 'all' for everything).")] string? analyzerCategories = null,
        [Description("Elevate Info/suppressed analyzer rules in the requested categories to Warning severity when includeAnalyzers is true (default: false).")] bool elevateToWarning = false,
        [Description("Include violations from degraded projects that had MSBuild load failures (default: false).")] bool includeDegraded = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxViolations, "maxViolations");
            RequireNonNegative(offset, "offset");
            if (includeAnalyzers)
            {
                EnsureRoslynBackendForAnalyzers(path, backend, "check_rules with includeAnalyzers: true");
            }
            var (baseRules, source, yamlRootNamespace, ruleFingerprint) = LoadRulesOrDefaults(path, rulesPath, preset, rootNamespace);
            var effectiveRootNamespace = !string.IsNullOrWhiteSpace(rootNamespace) ? rootNamespace : yamlRootNamespace;
            var needsMethods = includeMethods || RulesRequireMethodGraph(baseRules);
            var categories = ParseCategories(analyzerCategories);
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                IncludeMethods: needsMethods,
                TargetFramework: NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: includeAnalyzers,
                AnalyzerCategories: categories,
                ElevateAnalyzerSeverity: elevateToWarning,
                Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            using var plugins = LoadRepoPlugins(snapshot.Graph.RootPath, out var pluginNote);
            var allRules = CombineAndValidateRules(baseRules, plugins.Rules);
            var allDiags = MergePluginDiagnostics(plugins.Diagnostics, pluginNote);
            var clampedMax = Math.Clamp(maxViolations, 1, 200);
            var report = analyzer.CheckRules(
                snapshot.Graph,
                allRules,
                int.MaxValue,
                includeAnalyzers,
                plugins.MetricCalculators,
                plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
                excludeDegradedProjects: !includeDegraded,
                rootNamespace: effectiveRootNamespace,
                minAnalyzerSeverity: RuleSeverity.Warning);
            if (!report.ConfigurationError)
            {
                sessions.RecordBaselineRuleConfiguration(path, snapshot, ruleFingerprint, opts);
            }
            var combinedNote = AppendWorkspaceSelectionNote(report.Note, snapshot.Graph);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatCheckRules(
                source, plugins.LoadedPluginFiles, allDiags, report, snapshot.Graph.LoadStatus, offset, clampedMax, summaryOnly,
                snapshot.SnapshotId, snapshot.CapturedAt, combinedNote));
        }, cancellationToken);

    [McpServerTool(Name = "dead_code", Title = "Dead Code Analysis", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Detect potentially dead / unreferenced types or methods using reachability analysis from built-in (including Blazor/Razor, WPF/XAML/UI, ASP.NET, EF Core, DI, messaging, tests) and enabled plugin entry-point detectors. Defaults to scope='type' (recommended highest-signal starting point) and profile='auto' ('app' for solutions with executables, 'lib' for pure libraries). scope='method' skips implicit/parameterless/DTO-record serializer constructors on reachable types but is inherently noisier than type scope due to reflection and test-only callers.")]
    public Task<CallToolResult> AnalyzeDeadCodeAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Granularity: 'type' (default, recommended first — highest signal) or 'method' (finer-grained; first method-scope load takes ~10-60s on large solutions; skips default/DTO serializer constructors on reachable types, may still report reflection-invoked or test-only methods).")] string scope = "type",
        [Description("Entry-point profile: 'auto' (default — 'app' when solution has an executable, 'lib' for pure libraries), 'app' (public library types are NOT automatic entry points), 'lib' (public library types ARE entry points), or 'strict' (neither public library APIs nor DI registrations are automatic entry points).")] string? profile = null,
        [Description("Explicit override for treating public symbols in library (DLL) projects as entry points. Omit to let 'profile' decide.")] bool? treatPublicApiAsEntryPoint = null,
        [Description("Optional glob filter (e.g. 'MyApp.*').")] string? filter = null,
        [Description("Maximum candidates to return (default: 50, max: 200).")] int maxItems = 50,
        [Description("Zero-based pagination offset (default: 0).")] int offset = 0,
        [Description("Return only summary counts without candidate list (default: false).")] bool summaryOnly = false,
        [Description("Optional path to a .archlens.yaml rule file for dead-code acknowledge:/exclude: entries. Auto-discovered if omitted.")] string? rulesPath = null,
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled). Set true to count references from test projects.")] bool includeTests = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxItems, "maxItems");
            RequireNonNegative(offset, "offset");
            var nodeScope = ParseDeadCodeScope(scope);
            ValidateFilterGlob(filter);
            var yamlProvider = ruleProviders.OfType<YamlRuleSetProvider>().FirstOrDefault();
            string? explicitRulesFullPath = null;
            if (!string.IsNullOrWhiteSpace(rulesPath))
            {
                explicitRulesFullPath = ResolveWorkspaceRulesPath(rulesPath, path);
                if (!File.Exists(explicitRulesFullPath))
                {
                    throw new InvalidDataException($"Rules file not found: '{explicitRulesFullPath}'.");
                }
                if (yamlProvider is not null && !yamlProvider.CanLoad(explicitRulesFullPath))
                {
                    throw new InvalidDataException($"Unsupported rules file format '{explicitRulesFullPath}'. Expected a .yaml or .yml file.");
                }
            }

            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                IncludeMethods: nodeScope == NodeKind.Method,
                TargetFramework: NormalizeTfm(targetFramework),
                Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            using var plugins = LoadRepoPlugins(snapshot.Graph.RootPath, out _);
            var clampedMax = Math.Clamp(maxItems, 1, 200);
            var effectiveProfile = !string.IsNullOrWhiteSpace(profile)
                ? profile
                : treatPublicApiAsEntryPoint.HasValue
                    ? null
                    : "auto";
            IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null;
            IReadOnlyList<string>? excludePatterns = null;
            var effectiveConfigPath = explicitRulesFullPath
                ?? YamlRuleSetProvider.DiscoverConfigFile(path)
                ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath);
            if (effectiveConfigPath is not null && yamlProvider is not null)
            {
                var loaded = yamlProvider.LoadDeadCodeAcknowledgements(effectiveConfigPath, nodeScope);
                if (loaded.Count > 0) acknowledged = loaded;
                var loadedExcludes = yamlProvider.LoadDeadCodeExcludes(effectiveConfigPath, nodeScope);
                if (loadedExcludes.Count > 0) excludePatterns = loadedExcludes;
            }
            var report = analyzer.AnalyzeDeadCode(
                snapshot.Graph,
                nodeScope,
                treatPublicApiAsEntryPoint ?? true,
                filter,
                int.MaxValue,
                plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
                testsExcluded: !includeTests,
                profile: effectiveProfile,
                acknowledged: acknowledged,
                treatPublicApiOverride: treatPublicApiAsEntryPoint,
                excludePatterns: excludePatterns);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDeadCode(report, snapshot.Graph.LoadStatus, offset, clampedMax, summaryOnly));
        }, cancellationToken);

    [McpServerTool(Name = "query", Title = "SQL Graph Query", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Run a read-only SQL query against the codebase's in-memory SQLite projection (tables: nodes, edges, metrics, projects, di_registrations, analyzer_diagnostics, custom_metrics, schema_info). Pass includeSchema: true (or query SELECT * FROM schema_info) to inspect columns without PRAGMA.")]
    public Task<CallToolResult> QueryGraphSqlAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory (optional when includeSchema is true with sql omitted, or when sql queries only 'schema_info').")] string? path = null,
        [Description("Read-only SQL SELECT / WITH query (e.g. \"SELECT name, lcom4, efferent_coupling FROM metrics WHERE kind = 'Type' ORDER BY lcom4 DESC LIMIT 10\"). Omit with includeSchema: true to return only the table/column schema.")] string? sql = null,
        [Description("Return the compact table/column schema map (and skip loading the solution when sql is omitted). Default: false.")] bool includeSchema = false,
        [Description("Maximum rows to return (default: 100, max: 500).")] int maxRows = 100,
        [Description("Include method-level nodes and call graph edges (default: false; first method-scope load takes ~10-60s on large solutions).")] bool includeMethods = false,
        [Description("Include test projects (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Include Roslyn analyzer diagnostics table (default: false; cold analyzer run adds ~15-60s).")] bool includeAnalyzers = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxRows, "maxRows");
            if (includeSchema && string.IsNullOrWhiteSpace(sql))
            {
                return McpResponseFormatter.Ok(new
                {
                    tables = GraphSqlQueryEngine.GetCompactSchema(),
                    note = "PRAGMA is disabled in read-only mode. Query 'SELECT * FROM schema_info' or use the tables/columns listed above."
                });
            }

            if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(sql))
            {
                throw new ArgumentException("Provide 'path' and 'sql' to query a graph, or set includeSchema: true to inspect the SQL schema without loading a project.");
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                GraphSqlQueryEngine.ValidateReadOnlySql(sql!);
                if (GraphSqlQueryEngine.IsSchemaInfoOnlyQuery(sql!))
                {
                    var schemaResult = sqlEngine.Execute(new CodeGraph(string.Empty, [], []), sql!, maxRows, cancellationToken: cancellationToken);
                    return McpResponseFormatter.Ok(new
                    {
                        schemaResult.Columns,
                        schemaResult.Rows,
                        schemaResult.RowCount,
                        schemaResult.Truncated,
                        schema = includeSchema ? GraphSqlQueryEngine.GetCompactSchema() : null
                    });
                }
                throw new ArgumentException("Parameter 'path' is required when executing a SQL query against graph tables (omit 'path' only for includeSchema: true or queries against 'schema_info').");
            }

            if (string.IsNullOrWhiteSpace(sql))
            {
                throw new ArgumentException("Parameter 'sql' is required (or pass includeSchema: true to inspect the schema).");
            }

            if (includeAnalyzers)
            {
                EnsureRoslynBackendForAnalyzers(path, backend, "query with includeAnalyzers: true");
            }

            GraphSqlQueryEngine.ValidateReadOnlySql(sql);
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                IncludeMethods: includeMethods,
                TargetFramework: NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: includeAnalyzers,
                AnalyzerCategories: includeAnalyzers ? ["all"] : null,
                Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            using var plugins = LoadRepoPlugins(snapshot.Graph.RootPath, out _);
            var result = sqlEngine.Execute(snapshot.Graph, sql, maxRows, plugins.MetricCalculators, cancellationToken: cancellationToken);
            var loadStatus = McpResponseFormatter.FormatCompactLoadStatus(snapshot.Graph.LoadStatus);
            string? emptyHint = null;
            if (result.RowCount == 0)
            {
                if (!includeAnalyzers && sql.Contains("analyzer_diagnostics", StringComparison.OrdinalIgnoreCase))
                {
                    emptyHint = "0 rows returned. The 'analyzer_diagnostics' table is empty by default (includeAnalyzers: false); pass includeAnalyzers: true to populate Roslyn analyzer diagnostics.";
                }
                else if (!includeMethods &&
                         (sql.Contains("'method'", StringComparison.OrdinalIgnoreCase) ||
                          sql.Contains("containing_type_id", StringComparison.OrdinalIgnoreCase)))
                {
                    emptyHint = "0 rows returned. Method nodes are excluded by default (includeMethods: false); pass includeMethods: true to query Method nodes and call edges.";
                }
            }
            var capNote = maxRows > 500
                ? $"Requested maxRows ({maxRows}) exceeded the 500-row ceiling; results were capped at 500 rows."
                : null;
            var note = (emptyHint, capNote) switch
            {
                (not null, not null) => $"{emptyHint} {capNote}",
                (not null, null) => emptyHint,
                (null, not null) => capNote,
                _ => null
            };
            return McpResponseFormatter.Ok(new
            {
                result.Columns,
                result.Rows,
                result.RowCount,
                result.Truncated,
                note,
                loadStatus,
                schema = includeSchema ? GraphSqlQueryEngine.GetCompactSchema() : null
            });
        }, cancellationToken);

    [McpServerTool(Name = "export_diagram", Title = "Export Dependency Diagram", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Export the dependency graph in human-readable diagram formats: 'mermaid', 'dot' (Graphviz), or 'structurizr' DSL, highlighting dependency cycles. Returns raw diagram text (not JSON).")]
    public Task<CallToolResult> ExportDiagramAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Output format: 'mermaid' (default), 'dot', or 'structurizr'.")] string format = "mermaid",
        [Description("Granularity: 'project', 'namespace' (default), 'type', or 'method' (first method-scope load takes ~10-60s on large solutions).")] string scope = "namespace",
        [Description("Optional glob filter (e.g. 'MyApp.*').")] string? filter = null,
        [Description("Maximum nodes to include (default: 40, max: 150).")] int maxNodes = 40,
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxNodes, "maxNodes");
            var nodeScope = ParseScope(scope);
            ValidateFilterGlob(filter);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: nodeScope == NodeKind.Method, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            return McpResponseFormatter.OkRaw(GraphVisualizer.Export(snapshot.Graph, format, nodeScope, filter, Math.Clamp(maxNodes, 1, 150)));
        }, cancellationToken);

    [McpServerTool(Name = "di_analysis", Title = "DI Container Analysis", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Analyze IServiceCollection dependency injection registrations, detect captive dependencies (Scoped captured by Singleton directly or via Transient), and list single-implementation interfaces. Returns lifetime/project counts, captive dependencies, and up to `limit` (default: 25) single-implementation interfaces by default (`includeRegistrations` defaults to false; use `summaryOnly: true` for counts only without arrays).")]
    public Task<CallToolResult> AnalyzeDiAsync(
        [Description("Path to .slnx, .sln, .csproj, or repository/subdirectory directory.")] string path,
        [Description("Include the raw registrations array (default: false — returns lifetimeCounts, topProjects, captiveDependencies, and singleImplementationInterfaces).")] bool includeRegistrations = false,
        [Description("Return only summary counts without arrays (default: false).")] bool summaryOnly = false,
        [Description("Optional lifetime filter for registrations: 'singleton', 'scoped', or 'transient'.")] string? lifetime = null,
        [Description("Optional project name or glob filter for registrations.")] string? project = null,
        [Description("Optional service/implementation type substring or glob filter.")] string? serviceType = null,
        [Description("Return only captive dependencies and summary counts (default: false).")] bool onlyCaptive = false,
        [Description("Filter singleImplementationInterfaces to those NOT registered in DI (default: false).")] bool onlyUnregistered = false,
        [Description("Zero-based pagination offset for singleImplementationInterfaces / registrations (default: 0).")] int offset = 0,
        [Description("Maximum items to return per paginated list (default: 25, max: 200).")] int limit = 25,
        [Description("Include test projects in the graph (default: false).")] bool includeTests = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequireNonNegative(offset, "offset");
            RequirePositive(limit, "limit");
            ValidateNamedGlob(project, "project");
            ValidateNamedGlob(serviceType, "serviceType");
            if (!string.IsNullOrWhiteSpace(lifetime) &&
                (lifetime.Contains(',', StringComparison.Ordinal) ||
                 int.TryParse(lifetime.Trim(), out _) ||
                 !Enum.TryParse<ServiceLifetimeKind>(lifetime.Trim(), ignoreCase: true, out var parsedLt) ||
                 !Enum.IsDefined(typeof(ServiceLifetimeKind), parsedLt)))
            {
                throw new ArgumentException($"Unknown DI lifetime '{lifetime}'. Supported values: 'singleton', 'scoped', 'transient'.");
            }

            EnsureSourceTargetForRoslynOnlyTool(path, "DI analysis", "IServiceCollection registrations are not preserved in compiled .dll/.exe binaries");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, TargetFramework: NormalizeTfm(targetFramework), Backend: "roslyn");
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var report = analyzer.AnalyzeDi(snapshot.Graph);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDiAnalysis(
                report, snapshot.Graph.LoadStatus, includeRegistrations, summaryOnly, offset, limit,
                lifetime, project, serviceType, onlyCaptive, onlyUnregistered, snapshot.Graph));
        }, cancellationToken);

    [McpServerTool(Name = "analyzers", Title = "Roslyn Analyzers", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Run Roslyn DiagnosticAnalyzers (Microsoft.CodeAnalysis.NetAnalyzers, Roslynator, etc.) on the solution and aggregate architectural diagnostics filtered by category and severity. Defaults to minSeverity='warning' and skips generated files and EF Core migrations. Note: cold analyzer runs on healthy solutions take ~15-45s (unrestored/degraded repos can take longer; cached per categories+elevateToWarning combination).")]
    public Task<CallToolResult> GetAnalyzerDiagnosticsAsync(
        [Description("Path to .slnx, .sln, .csproj, or repository/subdirectory directory.")] string path,
        [Description("Comma-separated categories (default: 'Design,Maintainability,Performance'; use 'all' for everything).")] string? categories = null,
        [Description("Minimum severity to return: 'warning' (default), 'info', or 'error'.")] string? minSeverity = "warning",
        [Description("Elevate Info/suppressed analyzer rules in the requested categories to Warning severity (default: false).")] bool elevateToWarning = false,
        [Description("Optional glob filter on rule ID, file path, project name, or type/namespace.")] string? filter = null,
        [Description("Maximum diagnostics to return (default: 60, max: 200).")] int maxItems = 60,
        [Description("Zero-based pagination offset (default: 0).")] int offset = 0,
        [Description("Return only counts and categories without diagnostics list (default: false).")] bool summaryOnly = false,
        [Description("Include diagnostics from degraded projects that had MSBuild load failures (default: false).")] bool includeDegraded = false,
        [Description("Include test projects in the graph (default: false).")] bool includeTests = false,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxItems, "maxItems");
            RequireNonNegative(offset, "offset");
            ValidateFilterGlob(filter);
            var catList = ParseCategories(categories);
            var parsedMinSeverity = ParseSeverityFilter(minSeverity);
            EnsureSourceTargetForRoslynOnlyTool(path, "Roslyn analyzers", "Roslyn DiagnosticAnalyzers cannot run on compiled .dll/.exe binaries");
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                TargetFramework: NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: true,
                AnalyzerCategories: catList,
                ElevateAnalyzerSeverity: elevateToWarning,
                Backend: "roslyn");
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            if (snapshot.Graph.LoadStatus is { Degraded: true } degAz && !includeDegraded)
            {
                var degNames = degAz.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degAz.DegradedProjects)}"
                    : "";
                return McpResponseFormatter.Error(
                    "degraded_workspace",
                    $"Degraded Roslyn workspace ({degAz.ProjectsLoaded}/{degAz.ProjectsExpected} projects loaded cleanly{degNames}); analyzer results would be incomplete.",
                    path,
                    "Fix restore/compile errors first, or pass includeDegraded: true to run analyzers on the partial workspace.");
            }
            var clampedMax = Math.Clamp(maxItems, 1, 200);
            var report = analyzer.GetAnalyzerDiagnostics(
                snapshot.Graph, catList, int.MaxValue, parsedMinSeverity, filter, excludeDegradedProjects: !includeDegraded, elevated: elevateToWarning);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatAnalyzerDiagnostics(
                report, snapshot.Graph.LoadStatus, offset, clampedMax, summaryOnly,
                snapshot.SnapshotId, snapshot.CapturedAt));
        }, cancellationToken);

    [McpServerTool(Name = "inspect_symbol", Title = "Inspect Symbol", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Inspect a single type or method in detail: deduplicated node info, metrics (CC, cognitive complexity, LCOM4, coupling, custom metrics), location, outgoing dependencies, and incoming dependents.")]
    public Task<CallToolResult> InspectSymbolAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Full type/method name (e.g. 'ArchLens.Analysis.CycleDetector') or short class name.")] string symbol,
        [Description("Optional comma-separated top-level fields to return (e.g. 'metrics,outgoingDependencies,incomingDependents' or 'all').")] string? fields = null,
        [Description("Maximum outgoing/incoming dependencies to return per direction (default: 50, max: 200).")] int maxEdges = 50,
        [Description("Zero-based pagination offset for outgoingDependencies (default: 0).")] int offset = 0,
        [Description("Zero-based pagination offset for incomingDependents (default: 0, independent of 'offset').")] int? incomingOffset = null,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Include test projects in the graph (default: false; triggers separate cold extraction when enabled).")] bool includeTests = false,
        [Description("Include method-level call graph nodes (default: false; first method-scope load takes ~10-60s on large solutions).")] bool includeMethods = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxEdges, "maxEdges");
            RequireNonNegative(offset, "offset");
            if (incomingOffset.HasValue) RequireNonNegative(incomingOffset.Value, "incomingOffset");
            McpResponseFormatter.ValidateInspectSymbolFields(fields);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(snapshot.Graph, symbol);
            if (ambiguous.Count > 1)
            {
                var candidates = FormatDisambiguatedCandidates(ambiguous, out var hasProjPrefix);
                return McpResponseFormatter.ErrorWithCandidates(
                    "ambiguous_symbol",
                    $"Symbol '{symbol}' matched {ambiguous.Count} symbols in '{snapshot.TargetPath}'.",
                    candidates,
                    path,
                    hasProjPrefix
                        ? "Pass one of the candidate symbol IDs (including the 'ProjectName::' prefix)."
                        : "Pass one of the fully-qualified candidate symbol names.");
            }
            if (resolvedNode is null)
            {
                var baseHint = includeMethods
                    ? "Verify the exact symbol name or use 'query' / 'hotspots' to search available symbols."
                    : "Verify the symbol name, or pass includeMethods: true if inspecting a method.";
                if (snapshot.Graph.LoadStatus is { Degraded: true } ls)
                {
                    baseHint += $" Note: solution loaded in degraded mode ({ls.ProjectsLoaded}/{ls.ProjectsExpected} projects loaded); symbol lookup may be incomplete.";
                }
                return McpResponseFormatter.Error(
                    "symbol_not_found",
                    $"Symbol '{symbol}' was not found in '{snapshot.TargetPath}'.",
                    path,
                    baseHint);
            }

            using var plugins = LoadRepoPlugins(snapshot.Graph.RootPath, out _);
            var report = analyzer.InspectSymbol(snapshot.Graph, resolvedNode.Id, plugins.MetricCalculators)!;
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatSymbolInspection(report, snapshot.Graph.LoadStatus, fields, maxEdges, offset, incomingOffset));
        }, cancellationToken);

    [McpServerTool(Name = "impact", Title = "Blast Radius Impact", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Analyze the transitive blast radius of modifying a type or method: direct and transitive consumers and affected projects. Auto-summarizes when totalTransitiveDependentsCount > 20 unless summaryOnly: false or maxItems is specified.")]
    public Task<CallToolResult> AnalyzeImpactAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Full type/method name or short class name.")] string symbol,
        [Description("Maximum traversal depth (default: 4, max: 10).")] int maxDepth = 4,
        [Description("Maximum impacted items to list (default: 40, max: 200; setting an explicit value disables auto-summary).")] int? maxItems = null,
        [Description("Zero-based pagination offset (default: 0).")] int offset = 0,
        [Description("Return only summary counts and affectedProjects without impactedNodes. Omit to auto-summarize when fan-in > 20; pass false for the full list.")] bool? summaryOnly = null,
        [Description("Exclude DI registration / composition-root edges from dependents (default: true). Set false to include them categorized as 'registration'.")] bool excludeRegistrations = true,
        [Description("Include test and test-support projects in dependents (default: false).")] bool includeTests = false,
        [Description("Follow only strong structural edges (MethodCall, FieldOrProperty, Inherits, Implements, ObjectCreation) (default: false).")] bool strict = false,
        [Description("Optional comma-separated fields for impactedNodes (e.g. 'project,distance,category,location').")] string? fields = null,
        [Description("Set true to force a full reload from disk.")] bool refresh = false,
        [Description("Include method-level call graph nodes (default: false; first method-scope load takes ~10-60s on large solutions).")] bool includeMethods = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxDepth, "maxDepth");
            if (maxItems.HasValue) RequirePositive(maxItems.Value, "maxItems");
            RequireNonNegative(offset, "offset");
            McpResponseFormatter.ValidateImpactFields(fields);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(snapshot.Graph, symbol);
            if (ambiguous.Count > 1)
            {
                var candidates = FormatDisambiguatedCandidates(ambiguous, out var hasProjPrefix);
                return McpResponseFormatter.ErrorWithCandidates(
                    "ambiguous_symbol",
                    $"Symbol '{symbol}' matched {ambiguous.Count} symbols in '{snapshot.TargetPath}'.",
                    candidates,
                    path,
                    hasProjPrefix
                        ? "Pass one of the candidate symbol IDs (including the 'ProjectName::' prefix)."
                        : "Pass one of the fully-qualified candidate symbol names.");
            }
            if (resolvedNode is null)
            {
                var baseHint = includeMethods
                    ? "Verify the exact symbol name."
                    : "Verify the symbol name, or pass includeMethods: true if analyzing a method.";
                if (snapshot.Graph.LoadStatus is { Degraded: true } ls)
                {
                    baseHint += $" Note: solution loaded in degraded mode ({ls.ProjectsLoaded}/{ls.ProjectsExpected} projects loaded); symbol lookup may be incomplete.";
                }
                return McpResponseFormatter.Error(
                    "symbol_not_found",
                    $"Symbol '{symbol}' was not found in '{snapshot.TargetPath}'.",
                    path,
                    baseHint);
            }

            var clampedMax = Math.Clamp(maxItems ?? 40, 1, 200);
            var result = analyzer.AnalyzeImpact(
                snapshot.Graph, resolvedNode.Id, Math.Clamp(maxDepth, 1, 10), int.MaxValue,
                excludeRegistrations: excludeRegistrations,
                includeTests: includeTests,
                strict: strict)!;

            var autoSummarized = summaryOnly is null && !maxItems.HasValue && offset == 0 && result.TotalTransitiveDependentsCount > 20;
            var effectiveSummaryOnly = summaryOnly ?? autoSummarized;
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatImpact(result, snapshot.Graph.LoadStatus, offset, clampedMax, effectiveSummaryOnly, fields, autoSummarized));
        }, cancellationToken);

    [McpServerTool(Name = "diff", Title = "Diff Architecture Baseline", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Compare architectural health against a session or saved baseline. Both graphs are evaluated with the active rules. Cycle deltas follow the configured no_cycles scopes, or use actionable namespace cycles when no cycle rule is configured. Can also persist a new baseline.")]
    public Task<CallToolResult> DiffAgainstBaselineAsync(
        [Description("Path to .slnx, .sln, .csproj, .dll, .exe, or repository/subdirectory/binary directory.")] string path,
        [Description("Optional path to .archlens.yaml rule file.")] string? rulesPath = null,
        [Description("Optional built-in architectural preset: 'clean-architecture', 'vertical-slice', 'modular-monolith', or 'ddd'.")] string? preset = null,
        [Description("Optional root namespace prefix for presets (e.g. 'MyApp').")] string? rootNamespace = null,
        [Description("Set true to reset the baseline to the newly loaded snapshot instead of comparing.")] bool resetBaseline = false,
        [Description("Optional path to a saved .archlens-baseline.json file (auto-discovered if no in-memory baseline exists).")] string? baselineFile = null,
        [Description("Set true to persist the current snapshot as .archlens-baseline.json on disk.")] bool saveBaseline = false,
        [Description("Maximum new/resolved violations to return per list (default: 50, max: 200).")] int maxViolations = 50,
        [Description("Zero-based pagination offset for newViolations / resolvedViolations (default: 0).")] int offset = 0,
        [Description("Return only counts and deltas without cycle/violation arrays (default: false).")] bool summaryOnly = false,
        [Description("Include test projects in the graph (default: false).")] bool includeTests = false,
        [Description("Include method-level call graph nodes (auto-enabled if rules require method graph; first method-scope load takes ~10-60s on large solutions).")] bool includeMethods = false,
        [Description("Allow saving or diffing against a degraded Roslyn workspace (default: false).")] bool includeDegraded = false,
        [Description("Optional target framework moniker for multi-targeted projects.")] string? targetFramework = null,
        [Description("Optional extraction backend: 'auto' (default), 'roslyn', or 'il'.")] string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxViolations, "maxViolations");
            RequireNonNegative(offset, "offset");
            if (saveBaseline && resetBaseline)
            {
                throw new ArgumentException("Cannot combine saveBaseline: true and resetBaseline: true in the same call. Pass only one.");
            }
            if (resetBaseline && !string.IsNullOrWhiteSpace(baselineFile))
            {
                throw new ArgumentException("Cannot combine resetBaseline: true with baselineFile. Omit baselineFile to reset the in-memory session baseline, or use saveBaseline: true to overwrite a baseline file.");
            }

            // Validate explicit baselineFile (and saveBaseline target path) BEFORE loading the workspace so a failed diff never triggers extraction or establishes an implicit baseline.
            var workspaceRoot = ResolveTargetWorkspaceRoot(path);
            if (saveBaseline)
            {
                ResolveWorkspaceBaselineSavePath(
                    !string.IsNullOrWhiteSpace(baselineFile) ? baselineFile : BaselineStore.DefaultFileName,
                    workspaceRoot);
            }

            ArchitectureSnapshot? explicitBaseline = null;
            string? explicitBaselinePath = null;
            if (!string.IsNullOrWhiteSpace(baselineFile))
            {
                var resolved = Path.IsPathRooted(baselineFile)
                    ? Path.GetFullPath(baselineFile)
                    : Path.GetFullPath(Path.Combine(workspaceRoot, baselineFile));
                if (Directory.Exists(resolved))
                {
                    return McpResponseFormatter.Error(
                        "invalid_argument",
                        $"Baseline path '{resolved}' is a directory. Pass a .archlens-baseline.json file path.",
                        resolved,
                        "Pass a file path to baselineFile, or omit baselineFile to use the session baseline.");
                }
                if (!saveBaseline && !resetBaseline)
                {
                    if (!resolved.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    {
                        return McpResponseFormatter.Error(
                            "invalid_argument",
                            $"Parameter 'baselineFile' must end with '.json' (received '{baselineFile}').",
                            resolved,
                            "Pass an ArchLens baseline '.json' file path, or omit baselineFile to use the session baseline.");
                    }
                    if (!File.Exists(resolved))
                    {
                        return McpResponseFormatter.Error(
                            "path_not_found",
                            $"Baseline file not found: '{resolved}'.",
                            resolved,
                            "Omit baselineFile to use the session baseline, or pass saveBaseline: true to create a baseline file.");
                    }
                    explicitBaseline = BaselineStore.Load(resolved);
                    explicitBaselinePath = resolved;
                }
            }

            var (baseRules, source, yamlRootNamespace, ruleFingerprint) = LoadRulesOrDefaults(path, rulesPath, preset, rootNamespace);
            var effectiveRootNamespace = !string.IsNullOrWhiteSpace(rootNamespace) ? rootNamespace : yamlRootNamespace;

            var baseNeedsMethods = includeMethods ||
                RulesRequireMethodGraph(baseRules) ||
                explicitBaseline?.Graph.MethodsIncluded == true;
            var baseOpts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: baseNeedsMethods, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var hasExplicitSessionBaseline = !saveBaseline && !resetBaseline && explicitBaseline is null &&
                sessions.HasExplicitBaseline(path, baseOpts);

            ArchitectureSnapshot? discoveredBaseline = null;
            string? discoveredBaselinePath = null;
            if (explicitBaseline is null && !saveBaseline && !resetBaseline && !hasExplicitSessionBaseline &&
                (BaselineStore.DiscoverBaselineFile(workspaceRoot) ?? BaselineStore.DiscoverBaselineFile(path)) is { } discPath)
            {
                discoveredBaseline = BaselineStore.Load(discPath);
                discoveredBaselinePath = discPath;
            }

            var needsMethods = baseNeedsMethods || discoveredBaseline?.Graph.MethodsIncluded == true;
            var opts = baseNeedsMethods == needsMethods
                ? baseOpts
                : baseOpts with { IncludeMethods = needsMethods };

            // Capture any existing in-memory baseline BEFORE GetOrLoadAsync (which auto-initializes an implicit session baseline)
            var existingSessionBaseline = sessions.GetBaseline(path, opts);
            hasExplicitSessionBaseline = sessions.HasExplicitBaseline(path, opts);
            var current = (await sessions.GetOrLoadAsync(path, forceRefresh: false, opts, cancellationToken))
                with { RuleConfigurationFingerprint = ruleFingerprint };

            if (current.Graph.LoadStatus is { Degraded: true } degCurr && !includeDegraded)
            {
                var degNames = degCurr.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degCurr.DegradedProjects)}"
                    : "";
                var actionDesc = saveBaseline
                    ? "save baseline from"
                    : resetBaseline
                        ? "reset baseline to"
                        : "diff against";
                return McpResponseFormatter.Error(
                    "degraded_workspace",
                    $"Refusing to {actionDesc} degraded workspace ({degCurr.ProjectsLoaded}/{degCurr.ProjectsExpected} projects loaded cleanly{degNames}).",
                    path,
                    "Fix restore/compile errors first, or pass includeDegraded: true to explicitly operate on a partial workspace.");
            }

            if (saveBaseline)
            {
                var savePath = ResolveWorkspaceBaselineSavePath(
                    !string.IsNullOrWhiteSpace(baselineFile) ? baselineFile : BaselineStore.DefaultFileName,
                    current.Graph.RootPath);
                BaselineStore.Save(savePath, current);
                sessions.SetBaseline(path, current, opts);
                return McpResponseFormatter.Ok(new
                {
                    status = "baseline_saved",
                    baselineFile = savePath,
                    snapshotId = current.SnapshotId,
                    capturedAt = current.CapturedAt,
                    loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
                });
            }

            if (resetBaseline)
            {
                sessions.SetBaseline(path, current, opts);
                return McpResponseFormatter.Ok(new
                {
                    status = "baseline_set",
                    snapshotId = current.SnapshotId,
                    capturedAt = current.CapturedAt,
                    loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
                });
            }

            ArchitectureSnapshot? baseline = null;
            string baselineSource = "session";
            if (explicitBaseline is not null)
            {
                baseline = explicitBaseline;
                baselineSource = explicitBaselinePath!;
            }
            else if (hasExplicitSessionBaseline && existingSessionBaseline is not null)
            {
                baseline = existingSessionBaseline;
            }
            else if (discoveredBaseline is not null)
            {
                baseline = discoveredBaseline;
                baselineSource = discoveredBaselinePath!;
            }
            else if (existingSessionBaseline is not null &&
                     (existingSessionBaseline.RuleConfigurationFingerprint is not null ||
                      !string.Equals(existingSessionBaseline.SnapshotId, current.SnapshotId, StringComparison.Ordinal)))
            {
                baseline = existingSessionBaseline;
            }

            if (baseline is null)
            {
                sessions.SetBaseline(path, current, opts);
                return McpResponseFormatter.Ok(new
                {
                    status = "baseline_set",
                    snapshotId = current.SnapshotId,
                    capturedAt = current.CapturedAt,
                    loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
                });
            }

            if (baseline.Graph.LoadStatus is { Degraded: true } degBase && !includeDegraded)
            {
                var degNames = degBase.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degBase.DegradedProjects)}"
                    : "";
                return McpResponseFormatter.Error(
                    "degraded_workspace",
                    $"Refusing to diff against degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly{degNames}).",
                    baselineSource,
                    "Re-capture the baseline from a healthy workspace, or pass includeDegraded: true to explicitly compare against a degraded baseline.");
            }

            using var plugins = LoadRepoPlugins(current.Graph.RootPath, out var pluginNote);
            var allRules = CombineAndValidateRules(baseRules, plugins.Rules);
            var allDiags = MergePluginDiagnostics(plugins.Diagnostics, pluginNote);
            var diff = analyzer.DiffSnapshots(
                baseline,
                current,
                allRules,
                plugins.MetricCalculators,
                plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
                excludeDegradedProjects: !includeDegraded,
                rootNamespace: effectiveRootNamespace);
            var identicalSnapshot = string.Equals(baseline.SnapshotId, current.SnapshotId, StringComparison.Ordinal);
            var scopeWarning = BaselineStore.GetScopeMismatchWarning(baseline, current);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDiff(
                source, baselineSource, identicalSnapshot, allDiags, diff, current.Graph.LoadStatus, scopeWarning, offset, maxViolations, summaryOnly));
        }, cancellationToken);

    private static void EnsureRoslynBackendForAnalyzers(string path, string? backend, string featureName)
    {
        if (!string.IsNullOrWhiteSpace(backend) &&
            (backend.Trim().Equals("il", StringComparison.OrdinalIgnoreCase) ||
             backend.Trim().Equals("metadata", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NotSupportedException(
                $"{featureName} requires Roslyn source extraction (backend 'roslyn' or 'auto'): IL backend does not run Roslyn DiagnosticAnalyzers.");
        }

        EnsureSourceTargetForRoslynOnlyTool(path, featureName, "Roslyn DiagnosticAnalyzers cannot run on compiled .dll/.exe binaries");
    }

    private static void EnsureSourceTargetForRoslynOnlyTool(string path, string featureName, string reason)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var verb = featureName.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
                   !featureName.EndsWith("analysis", StringComparison.OrdinalIgnoreCase)
            ? "require"
            : "requires";
        var full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            var ext = Path.GetExtension(full);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"{featureName} {verb} a C# source target (.slnx, .sln, .csproj, or source directory): {reason}.");
            }
        }
        else if (Directory.Exists(full))
        {
            var hasSource = new RoslynCodeGraphExtractor().CanHandle(full);
            var hasBinaries = Directory.GetFiles(full, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
                              Directory.GetFiles(full, "*.exe", SearchOption.TopDirectoryOnly).Length > 0;
            if (!hasSource && hasBinaries)
            {
                throw new NotSupportedException(
                    $"{featureName} {verb} a C# source target (.slnx, .sln, .csproj, or source directory): {reason}.");
            }
        }
    }

    private static string ResolveTargetWorkspaceRoot(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return Directory.GetCurrentDirectory();
        }

        try
        {
            var resolvedTarget = RoslynCodeGraphExtractor.ResolveTargetFile(targetPath);
            if (!string.IsNullOrWhiteSpace(resolvedTarget) && File.Exists(resolvedTarget))
            {
                return Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
            }
        }
        catch
        {
            // Fall back to direct path resolution when targetPath is non-Roslyn (e.g. binaries or synthetic tests)
        }

        var full = Path.GetFullPath(targetPath);
        return Directory.Exists(full)
            ? full
            : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
    }

    private static string ResolveWorkspaceRulesPath(string rulesPath, string targetPath)
    {
        if (Path.IsPathRooted(rulesPath))
        {
            return Path.GetFullPath(rulesPath);
        }

        var workspaceCandidate = Path.GetFullPath(Path.Combine(ResolveTargetWorkspaceRoot(targetPath), rulesPath));
        if (File.Exists(workspaceCandidate))
        {
            return workspaceCandidate;
        }

        var cwdCandidate = Path.GetFullPath(rulesPath);
        return File.Exists(cwdCandidate) ? cwdCandidate : workspaceCandidate;
    }

    private static string ResolveWorkspaceBaselineSavePath(string baselineFile, string workspaceRoot)
    {
        var fullSavePath = Path.IsPathRooted(baselineFile)
            ? Path.GetFullPath(baselineFile)
            : Path.GetFullPath(Path.Combine(workspaceRoot, baselineFile));

        if (!fullSavePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter 'baselineFile' must end with '.json' when saving a baseline (received '{baselineFile}').");
        }

        var canonicalSavePath = ResolveCanonicalPath(fullSavePath);
        if (!canonicalSavePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter 'baselineFile' must resolve to a '.json' file when saving a baseline (resolved '{canonicalSavePath}').");
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
            var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? canonicalRoot
                : canonicalRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!canonicalSavePath.StartsWith(rootWithSep, comparison))
            {
                throw new ArgumentException($"Parameter 'baselineFile' must resolve inside the target workspace '{canonicalRoot}' when saving a baseline via MCP.");
            }
        }

        return canonicalSavePath;
    }

    private static string ResolveCanonicalPath(string path, int depth = 0)
    {
        if (depth > 32)
        {
            throw new ArgumentException($"Path '{path}' exceeds maximum symbolic link resolution depth.");
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        var relative = full[root.Length..];
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            string? linkTarget = null;
            try
            {
                linkTarget = new FileInfo(current).LinkTarget ?? new DirectoryInfo(current).LinkTarget;
            }
            catch
            {
                // Ignore inaccessible segments
            }

            if (linkTarget is not null)
            {
                var parentDir = Path.GetDirectoryName(current) ?? root;
                var resolvedTarget = Path.IsPathRooted(linkTarget)
                    ? linkTarget
                    : Path.Combine(parentDir, linkTarget);
                var remaining = i + 1 < segments.Length
                    ? Path.Combine([resolvedTarget, .. segments[(i + 1)..]])
                    : resolvedTarget;
                return ResolveCanonicalPath(remaining, depth + 1);
            }
        }

        return Path.GetFullPath(current);
    }

    private static List<string> FormatDisambiguatedCandidates(IReadOnlyList<CodeNode> ambiguous, out bool hasProjPrefix)
    {
        hasProjPrefix = ambiguous.GroupBy(c => c.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1);
        var useId = hasProjPrefix;
        return ambiguous.Take(15).Select(c => useId ? c.Id : c.FullName).ToList();
    }

    private static void RequirePositive(int value, string paramName)
    {
        if (value < 1)
        {
            throw new ArgumentException($"Parameter '{paramName}' must be >= 1 (received {value}).");
        }
    }

    private static void RequireNonNegative(int value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentException($"Parameter '{paramName}' must be >= 0 (received {value}).");
        }
    }

    private static void ValidateFilterGlob(string? filter) =>
        ValidateNamedGlob(filter, "filter");

    private static void ValidateNamedGlob(string? pattern, string paramName)
    {
        try
        {
            GlobMatcher.ValidatePattern(pattern, $"parameter '{paramName}'");
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message);
        }
    }

    private static async Task<CallToolResult> ExecuteSafeAsync(
        string? path,
        Func<Task<CallToolResult>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return McpResponseFormatter.FromException(ex, path);
        }
    }

    private static bool RulesRequireMethodGraph(IReadOnlyList<IArchitectureRule> rules) =>
        rules.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
        rules.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
        rules.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method);

    private static IReadOnlyList<string>? ParseCategories(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static RuleSeverity? ParseSeverityFilter(string? raw)
    {
        if (raw is null)
        {
            return RuleSeverity.Warning;
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Parameter 'minSeverity' cannot be empty or whitespace. Supported values: 'info', 'warning', 'error'.");
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "error" or "err" => RuleSeverity.Error,
            "warning" or "warn" => RuleSeverity.Warning,
            "info" or "information" or "note" => RuleSeverity.Info,
            _ => throw new ArgumentException($"Unknown minSeverity '{raw}'. Supported values: 'info', 'warning', 'error'.")
        };
    }

    private (IReadOnlyList<IArchitectureRule> Rules, string Source, string? YamlRootNamespace, string? Fingerprint) LoadRulesOrDefaults(
        string targetPath,
        string? explicitRulesPath,
        string? preset = null,
        string? rootNamespace = null)
    {
        var rules = new List<IArchitectureRule>();
        var sources = new List<string>();
        string? yamlRootNamespace = null;
        string? fileFingerprint = null;
        bool configurationKnown = true;

        List<string>? presetTokensList = null;
        if (!string.IsNullOrWhiteSpace(preset))
        {
            var presetTokens = preset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (presetTokens.Length == 0)
            {
                throw new ArgumentException("Parameter 'preset' cannot be empty. Supported presets: clean-architecture, vertical-slice, modular-monolith, ddd.");
            }
            presetTokensList = presetTokens.ToList();
            var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPreset in presetTokens)
            {
                var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
                if (seenPresets.Add(canonicalPreset))
                {
                    sources.Add($"preset:{canonicalPreset}");
                }
            }
        }

        string? discoveredZeroRulePath = null;
        IReadOnlyList<string>? effectivePresetsForFingerprint = presetTokensList;
        if (!string.IsNullOrWhiteSpace(explicitRulesPath))
        {
            var fullExplicit = ResolveWorkspaceRulesPath(explicitRulesPath, targetPath);
            if (!File.Exists(fullExplicit))
            {
                throw new InvalidDataException($"Rules file not found: '{fullExplicit}'. Verify rulesPath points to an existing .archlens.yaml/.yml file, or omit rulesPath to auto-discover or use a preset.");
            }

            var provider = ruleProviders.FirstOrDefault(p => p.CanLoad(fullExplicit))
                ?? throw new NotSupportedException($"No rule provider can load '{fullExplicit}'. Expected a .yaml/.yml file.");
            IReadOnlyList<IArchitectureRule> loadedFromExplicit;
            if (provider is YamlRuleSetProvider ypExplicit)
            {
                loadedFromExplicit = ypExplicit.LoadRules(fullExplicit, rootNamespace, presetTokensList, out yamlRootNamespace, out fileFingerprint, out var mergedExplicitPresets);
                effectivePresetsForFingerprint = mergedExplicitPresets;
            }
            else
            {
                loadedFromExplicit = provider.LoadRules(fullExplicit);
            }
            if (provider is not YamlRuleSetProvider && presetTokensList is { Count: > 0 })
            {
                var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rawPreset in presetTokensList)
                {
                    var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
                    if (seenPresets.Add(canonicalPreset))
                    {
                        rules = ArchitecturePresets.MergeRulesById(rules, ArchitecturePresets.CreateRules(rawPreset, rootNamespace));
                    }
                }
            }
            if (loadedFromExplicit.Count == 0 && rules.Count == 0)
            {
                if (provider is YamlRuleSetProvider ypMeta && ypMeta.HasPolicyMetadata(fullExplicit))
                {
                    discoveredZeroRulePath = fullExplicit;
                }
                else
                {
                    throw new InvalidDataException($"Rules file '{fullExplicit}' defines 0 rules and no preset. Add at least one rule or 'preset:' entry, or omit rulesPath to use built-in defaults.");
                }
            }
            else
            {
                rules = ArchitecturePresets.MergeRulesById(rules, loadedFromExplicit);
                sources.Add(fullExplicit);
            }
            configurationKnown = provider is YamlRuleSetProvider;
        }
        else if (presetTokensList is { Count: > 0 })
        {
            var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPreset in presetTokensList)
            {
                var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
                if (seenPresets.Add(canonicalPreset))
                {
                    rules = ArchitecturePresets.MergeRulesById(rules, ArchitecturePresets.CreateRules(rawPreset, rootNamespace));
                }
            }
        }
        else if (rules.Count == 0)
        {
            var discoveredPath = YamlRuleSetProvider.DiscoverConfigFile(ResolveTargetWorkspaceRoot(targetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
            if (discoveredPath is not null)
            {
                var provider = ruleProviders.FirstOrDefault(p => p.CanLoad(discoveredPath));
                if (provider is not null)
                {
                    IReadOnlyList<IArchitectureRule> loadedDiscovered;
                    if (provider is YamlRuleSetProvider ypDisc)
                    {
                        loadedDiscovered = ypDisc.LoadRules(discoveredPath, rootNamespace, null, out yamlRootNamespace, out fileFingerprint, out var mergedDiscPresets);
                        effectivePresetsForFingerprint = mergedDiscPresets;
                    }
                    else
                    {
                        loadedDiscovered = provider.LoadRules(discoveredPath);
                    }
                    if (loadedDiscovered.Count > 0)
                    {
                        rules.AddRange(loadedDiscovered);
                        sources.Add(discoveredPath);
                    }
                    else
                    {
                        discoveredZeroRulePath = discoveredPath;
                    }
                    configurationKnown = provider is YamlRuleSetProvider;
                }
            }
        }

        var fingerprint = configurationKnown
            ? YamlRuleSetProvider.GetConfigurationFingerprint(fileFingerprint, effectivePresetsForFingerprint,
                string.IsNullOrWhiteSpace(rootNamespace) ? yamlRootNamespace : rootNamespace)
            : null;
        if (rules.Count > 0)
        {
            return (rules, string.Join(" + ", sources), yamlRootNamespace, fingerprint);
        }

        IReadOnlyList<IArchitectureRule> defaults =
        [
            new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project),
            new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace)
        ];

        var defaultSource = discoveredZeroRulePath is not null
            ? $"built-in defaults ('{discoveredZeroRulePath}' defines 0 rules)"
            : "built-in defaults (no .archlens.yaml found)";
        return (defaults, defaultSource, yamlRootNamespace, fingerprint);
    }

    private LoadedPlugins LoadRepoPlugins(string rootPath, out string? disabledNotice)
    {
        disabledNotice = null;
        if (!string.IsNullOrWhiteSpace(_pluginOptions.ExplicitPluginsDirectory))
        {
            return PluginLoader.LoadFromDirectory(_pluginOptions.ExplicitPluginsDirectory);
        }

        var pluginsDir = PluginLoader.DiscoverPluginsDirectory(rootPath);
        if (pluginsDir is null)
        {
            return LoadedPlugins.Empty;
        }

        if (!_pluginOptions.AllowRepoPlugins)
        {
            disabledNotice = $"Plugins detected in '{pluginsDir}' but not loaded (opt-in required). Start archlens-mcp with --allow-plugins or ARCHLENS_ALLOW_PLUGINS=1 to execute repository plugins.";
            return LoadedPlugins.Empty;
        }

        return PluginLoader.LoadFromDirectory(pluginsDir);
    }

    private static List<string> MergePluginDiagnostics(IReadOnlyList<string> diagnostics, string? notice)
    {
        var list = new List<string>(diagnostics.Count + (notice is null ? 0 : 1));
        if (notice is not null) list.Add(notice);
        list.AddRange(diagnostics);
        return list;
    }

    private static NodeKind ParseScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "project" => NodeKind.Project,
        "namespace" => NodeKind.Namespace,
        "type" => NodeKind.Type,
        "method" => NodeKind.Method,
        _ => throw new ArgumentException($"Unknown scope '{scope}'. Supported values: 'project', 'namespace', 'type', 'method'.", nameof(scope))
    };

    private static NodeKind ParseHotspotsScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "type" => NodeKind.Type,
        "namespace" => NodeKind.Namespace,
        "method" => NodeKind.Method,
        _ => throw new ArgumentException($"Unknown hotspots scope '{scope}'. Supported values: 'type', 'namespace', 'method'.", nameof(scope))
    };

    private static NodeKind ParseDeadCodeScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "type" => NodeKind.Type,
        "method" => NodeKind.Method,
        _ => throw new ArgumentException($"Unknown dead_code scope '{scope}'. Supported values: 'type', 'method'.", nameof(scope))
    };

    private static IReadOnlyList<IArchitectureRule> CombineAndValidateRules(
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

    private static string? AppendWorkspaceSelectionNote(string? note, CodeGraph graph)
    {
        var multiSln = graph.Diagnostics
            .FirstOrDefault(d => d.Severity == ExtractionDiagnosticSeverity.Warning &&
                                 d.Message.StartsWith("Multiple solution files found", StringComparison.OrdinalIgnoreCase))?.Message;
        if (string.IsNullOrWhiteSpace(multiSln)) return note;
        return string.IsNullOrWhiteSpace(note) ? multiSln : $"{note} {multiSln}";
    }

    private static string? NormalizeTfm(string? targetFramework) =>
        string.IsNullOrWhiteSpace(targetFramework) ? null : targetFramework.Trim();

    private static string ValidateDependencyGraphFormat(string format) => format.Trim().ToLowerInvariant() switch
    {
        "compact" => "compact",
        "full" or "objects" => "full",
        "names" => "names",
        _ => throw new ArgumentException($"Unknown dependency_graph format '{format}'. Supported values: 'compact', 'full', 'names'.", nameof(format))
    };
}

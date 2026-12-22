using System.ComponentModel;
using System.Diagnostics;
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
    PluginHostOptions? pluginHostOptions = null,
    IPersistentGraphCache? persistentCache = null)
{
    private static readonly CodeGraph EmptyGraph = new(string.Empty, [], []);
    private readonly PluginHostOptions _pluginOptions = pluginHostOptions ?? new PluginHostOptions();

    [McpServerTool(Name = "overview", Title = "Solution Overview", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Start here for a C#/.NET repository: map projects, references, namespaces, types, cycles, and workspace health. Use backend=il for a fast approximate assembly overview.")]
    public Task<CallToolResult> GetOverviewAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        bool refresh = false,
        bool includeTests = false,
        bool includeMethods = false,
        bool summaryOnly = false,
        bool includePackages = false,
        bool includeFullDiagnostics = false,
        [Description("Max namespaces (1-200).")] int topNamespacesLimit = 25,
        string? targetFramework = null,
        string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(topNamespacesLimit, "topNamespacesLimit");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var report = analyzer.GetOverview(snapshot, Math.Clamp(topNamespacesLimit, 1, 200));
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatOverview(report, summaryOnly, includePackages, includeFullDiagnostics));
        }, cancellationToken);

    [McpServerTool(Name = "suggest_config", Title = "Suggest Config", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use when a C#/.NET repository has no .archlens.yaml: infer root namespace, preset, layers, exclude patterns, and calibrated thresholds as ready-to-save YAML.")]
    public Task<CallToolResult> SuggestConfigAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        bool refresh = false,
        bool includeTests = false,
        string? targetFramework = null,
        string? backend = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, TargetFramework: NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var suggested = analyzer.SuggestConfig(snapshot.Graph);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatSuggestedConfig(suggested, snapshot.Graph.LoadStatus));
        }, cancellationToken);

    [McpServerTool(Name = "dependency_graph", Title = "Dependency Graph", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use to inspect C#/.NET project, namespace, type, or method dependencies and cycles, for example before breaking a cycle or validating a layer boundary. Defaults to compact index edges [[from,to]].")]
    public Task<CallToolResult> GetDependencyGraphAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        string scope = "namespace",
        [Description("Glob filter.")] string? filter = null,
        [Description("Max nodes (1-200).")] int maxNodes = 50,
        [Description("Max edges (0-500).")] int? maxEdges = null,
        bool? includeCycles = null,
        [Description("Max cycles (0-100).")] int maxCycles = 20,
        [Description("Include suppressed noise cycles.")] bool includeSuppressedCycles = false,
        string format = "compact",
        bool includeTests = false,
        bool refresh = false,
        string? targetFramework = null,
        string? backend = null,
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

    [McpServerTool(Name = "hotspots", Title = "Hotspots", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use to find high-risk C#/.NET types or methods by complexity, cognitive load, LCOM4, coupling, god-class score, instability, distance, lines, constructor size, or a custom metric.")]
    public Task<CallToolResult> GetHotspotsAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        [Description("Metric: complexity, total_complexity, god_class, cognitive, total_cognitive, lcom4, coupling, afferent, instability, distance, lines, ctor, or custom.")] string sortBy = "complexity",
        string scope = "type",
        [Description("Glob filter.")] string? filter = null,
        [Description("Max items (1-100).")] int topN = 15,
        int offset = 0,
        [Description("CSV fields or all.")] string? fields = null,
        bool summaryOnly = false,
        bool includeTests = false,
        bool refresh = false,
        string? targetFramework = null,
        string? backend = null,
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

    [McpServerTool(Name = "check_rules", Title = "Check Rules", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use after code changes to verify C#/.NET architecture rules from .archlens.yaml, a preset, or built-in defaults. Returns violations plus partial/degraded workspace status.")]
    public Task<CallToolResult> CheckRulesAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        [Description("Path to .archlens.yaml.")] string? rulesPath = null,
        [Description("Preset CSV: clean-architecture, vertical-slice, modular-monolith, ddd, library, minimal.")] string? preset = null,
        [Description("Root namespace for presets.")] string? rootNamespace = null,
        [Description("Max violations (1-200).")] int maxViolations = 50,
        int offset = 0,
        bool summaryOnly = false,
        bool refresh = false,
        bool includeTests = false,
        bool includeMethods = false,
        bool includeAnalyzers = false,
        [Description("Analyzer category CSV or all.")] string? analyzerCategories = null,
        bool elevateToWarning = false,
        bool includeDegraded = false,
        string? targetFramework = null,
        string? backend = null,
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
            var scanTestReferences = !includeTests && baseRules.OfType<NoDeadCodeRule>().Any();
            var categories = ParseCategories(analyzerCategories);
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                IncludeMethods: needsMethods,
                TargetFramework: NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: includeAnalyzers,
                AnalyzerCategories: categories,
                ElevateAnalyzerSeverity: elevateToWarning,
                Backend: backend,
                ScanTestReferences: scanTestReferences);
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

    [McpServerTool(Name = "dead_code", Title = "Dead Code", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use before deleting C#/.NET code: find unreferenced types or methods via reachability, with test-only symbols separated from genuinely dead candidates.")]
    public Task<CallToolResult> AnalyzeDeadCodeAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        string scope = "type",
        string? profile = null,
        [Description("Override public library API entry points.")] bool? treatPublicApiAsEntryPoint = null,
        [Description("Glob filter.")] string? filter = null,
        [Description("Max candidates (1-200).")] int maxItems = 50,
        int offset = 0,
        bool summaryOnly = false,
        [Description("Path to .archlens.yaml.")] string? rulesPath = null,
        bool includeTests = false,
        bool refresh = false,
        string? targetFramework = null,
        string? backend = null,
        [Description("Include test-only symbols in candidates.")] bool includeTestOnly = false,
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
                Backend: backend,
                ScanTestReferences: !includeTests);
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
                var loaded = yamlProvider.LoadDeadCodeAcknowledgements(
                    effectiveConfigPath,
                    nodeScope == NodeKind.Method ? null : nodeScope);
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
                excludePatterns: excludePatterns,
                includeTestOnly: includeTestOnly);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDeadCode(
                report, snapshot.Graph.LoadStatus, offset, clampedMax, summaryOnly, includeTestOnly));
        }, cancellationToken);

    [McpServerTool(Name = "query", Title = "SQL Query", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use for custom read-only SQL questions over the C#/.NET graph: nodes, edges, metrics, projects, DI registrations, analyzer diagnostics, custom metrics, and schema_info.")]
    public Task<CallToolResult> QueryGraphSqlAsync(
        [Description("Target path (optional for schema_info).")] string? path = null,
        [Description("Read-only SQL SELECT/WITH.")] string? sql = null,
        bool includeSchema = false,
        [Description("Max rows (1-500).")] int maxRows = 100,
        bool includeMethods = false,
        bool includeTests = false,
        bool includeAnalyzers = false,
        bool refresh = false,
        string? targetFramework = null,
        string? backend = null,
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
                    var schemaResult = sqlEngine.Execute(EmptyGraph, sql!, maxRows, cancellationToken: cancellationToken);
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

    [McpServerTool(Name = "export_diagram", Title = "Export Diagram", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use when the user asks for an architecture diagram: export C#/.NET dependencies as raw Mermaid, DOT, or Structurizr DSL, with cycles highlighted.")]
    public Task<CallToolResult> ExportDiagramAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        string format = "mermaid",
        string scope = "namespace",
        [Description("Glob filter.")] string? filter = null,
        [Description("Max nodes (1-150).")] int maxNodes = 40,
        bool includeTests = false,
        bool refresh = false,
        string? targetFramework = null,
        string? backend = null,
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

    [McpServerTool(Name = "di_analysis", Title = "DI Analysis", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use to audit C#/.NET dependency injection: registrations, lifetimes, captive dependencies (Singleton -> Scoped), and single-implementation interfaces.")]
    public Task<CallToolResult> AnalyzeDiAsync(
        [Description("Target .slnx/.sln/.csproj or source dir.")] string path,
        bool includeRegistrations = false,
        bool summaryOnly = false,
        string? lifetime = null,
        [Description("Project filter.")] string? project = null,
        [Description("Service/impl filter.")] string? serviceType = null,
        bool onlyCaptive = false,
        bool onlyUnregistered = false,
        int offset = 0,
        [Description("Max items (1-200).")] int limit = 25,
        bool includeTests = false,
        bool refresh = false,
        string? targetFramework = null,
        [Description("Same-project single-impls only.")] bool sameProjectOnly = false,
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
            var report = analyzer.AnalyzeDi(snapshot.Graph, sameProjectOnly);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDiAnalysis(
                report, snapshot.Graph.LoadStatus, includeRegistrations, summaryOnly, offset, limit,
                lifetime, project, serviceType, onlyCaptive, onlyUnregistered, snapshot.Graph));
        }, cancellationToken);

    [McpServerTool(Name = "analyzers", Title = "Roslyn Analyzers", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use to run curated Roslyn analyzer diagnostics on C# source and return ruleSummary, byCategory, byProject, and diagnostics. Defaults to profile=architectural and maxPerRule=5.")]
    public Task<CallToolResult> GetAnalyzerDiagnosticsAsync(
        [Description("Target .slnx/.sln/.csproj or source dir.")] string path,
        [Description("Category CSV or all.")] string? categories = null,
        string? minSeverity = null,
        bool elevateToWarning = false,
        [Description("Glob filter on rule/file/project/type.")] string? filter = null,
        [Description("Max items (1-200).")] int maxItems = 60,
        int offset = 0,
        bool summaryOnly = false,
        bool includeDegraded = false,
        bool includeTests = false,
        bool refresh = false,
        string? targetFramework = null,
        string? profile = null,
        [Description("Max per rule (default 5; 0 unlimited).")] int? maxPerRule = null,
        [Description("Rule ID CSV to exclude.")] string? excludeRules = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxItems, "maxItems");
            RequireNonNegative(offset, "offset");
            if (maxPerRule.HasValue) RequireNonNegative(maxPerRule.Value, "maxPerRule");
            ValidateFilterGlob(filter);
            var catList = ParseCategories(categories);
            var parsedMinSeverity = ParseSeverityFilter(minSeverity);
            var effectiveProfile = ResolveAnalyzerProfile(profile);
            var effectiveMaxPerRule = maxPerRule.HasValue
                ? (maxPerRule.Value == 0 ? (int?)null : maxPerRule.Value)
                : (string.IsNullOrWhiteSpace(filter) ? 5 : (int?)null);
            var excludeRuleSet = ParseRuleIdSet(excludeRules);
            EnsureSourceTargetForRoslynOnlyTool(path, "Roslyn analyzers", "Roslyn DiagnosticAnalyzers cannot run on compiled .dll/.exe binaries");
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                TargetFramework: NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: true,
                AnalyzerCategories: catList ?? (effectiveProfile == "all" ? ["all"] : null),
                ElevateAnalyzerSeverity: elevateToWarning,
                Backend: "roslyn",
                AnalyzerProfile: effectiveProfile == "architectural"
                    ? "architectural"
                    : effectiveProfile == "project" ? "project" : null);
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
                snapshot.Graph,
                catList,
                int.MaxValue,
                parsedMinSeverity,
                filter,
                excludeDegradedProjects: !includeDegraded,
                elevated: elevateToWarning,
                maxPerRule: effectiveMaxPerRule,
                excludeRules: excludeRuleSet,
                profile: effectiveProfile);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatAnalyzerDiagnostics(
                report, snapshot.Graph.LoadStatus, offset, clampedMax, summaryOnly,
                snapshot.SnapshotId, snapshot.CapturedAt));
        }, cancellationToken);

    [McpServerTool(Name = "inspect_symbol", Title = "Inspect Symbol", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use to inspect one C# type or method: metrics, top methods and LCOM4 clusters for types, outgoing dependencies, and incoming dependents.")]
    public Task<CallToolResult> InspectSymbolAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        [Description("Type/method full or short name.")] string symbol,
        [Description("CSV fields or all.")] string? fields = null,
        [Description("Max edges/direction (1-200).")] int maxEdges = 50,
        int offset = 0,
        int? incomingOffset = null,
        bool refresh = false,
        bool includeTests = false,
        [Description("Required only when inspecting a method symbol.")] bool includeMethods = false,
        string? targetFramework = null,
        string? backend = null,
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
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatSymbolInspection(
                report, snapshot.Graph.LoadStatus, fields, maxEdges, offset, incomingOffset, snapshot.Graph));
        }, cancellationToken);

    [McpServerTool(Name = "impact", Title = "Impact Analysis", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Use before changing a widely used C# type or method: compute the transitive blast radius and affected projects. Auto-summarizes when total transitive dependents exceed 20.")]
    public Task<CallToolResult> AnalyzeImpactAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        [Description("Type/method full or short name.")] string symbol,
        [Description("Max depth (1-10).")] int maxDepth = 4,
        [Description("Max items (1-200).")] int? maxItems = null,
        int offset = 0,
        bool? summaryOnly = null,
        bool excludeRegistrations = true,
        bool includeTests = false,
        [Description("Strong structural edges only.")] bool strict = false,
        [Description("CSV fields for impactedNodes.")] string? fields = null,
        bool refresh = false,
        bool includeMethods = false,
        string? targetFramework = null,
        string? backend = null,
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

    [McpServerTool(Name = "diff", Title = "Diff Baseline", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Use before committing or opening a PR: compare C#/.NET cycles, violations, complexity, and dead-code deltas against a git ref, baseline file, session, or local SQLite baseline. Pass saveBaseline or resetBaseline to persist or clear baseline state.")]
    public Task<CallToolResult> DiffAgainstBaselineAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        [Description("Path to .archlens.yaml.")] string? rulesPath = null,
        [Description("Preset CSV.")] string? preset = null,
        [Description("Root namespace for presets.")] string? rootNamespace = null,
        [Description("Reset session/local baseline.")] bool resetBaseline = false,
        [Description("Baseline .json file path.")] string? baselineFile = null,
        [Description("Save baseline to disk and local cache.")] bool saveBaseline = false,
        [Description("Max violations/list (1-200).")] int maxViolations = 50,
        int offset = 0,
        bool summaryOnly = false,
        bool includeTests = false,
        bool includeMethods = false,
        bool includeDegraded = false,
        string? targetFramework = null,
        string? backend = null,
        [Description("Git ref (e.g. HEAD, main, HEAD~1) for baseline.")] string? gitRef = null,
        CancellationToken cancellationToken = default) =>
        ExecuteSafeAsync(path, async () =>
        {
            RequirePositive(maxViolations, "maxViolations");
            RequireNonNegative(offset, "offset");
            var hasGitRef = !string.IsNullOrWhiteSpace(gitRef);
            if (saveBaseline && resetBaseline)
            {
                throw new ArgumentException("Cannot combine saveBaseline: true and resetBaseline: true in the same call. Pass only one.");
            }
            if (resetBaseline && !string.IsNullOrWhiteSpace(baselineFile))
            {
                throw new ArgumentException("Cannot combine resetBaseline: true with baselineFile. Omit baselineFile to reset the session/local baseline, or use saveBaseline: true to overwrite a baseline file.");
            }
            if (hasGitRef && (saveBaseline || resetBaseline || !string.IsNullOrWhiteSpace(baselineFile)))
            {
                throw new ArgumentException("Cannot combine 'gitRef' with saveBaseline, resetBaseline, or baselineFile.");
            }
            if (hasGitRef)
            {
                GitWorktreeBaselineExtractor.ValidateGitRef(gitRef!);
                EnsureRoslynBackendForGitRef(path, backend);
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
            var hasExplicitSessionBaseline = !hasGitRef && !saveBaseline && !resetBaseline && explicitBaseline is null &&
                sessions.HasExplicitBaseline(path, baseOpts);

            ArchitectureSnapshot? discoveredBaseline = null;
            string? discoveredBaselinePath = null;
            if (!hasGitRef && explicitBaseline is null && !saveBaseline && !resetBaseline && !hasExplicitSessionBaseline &&
                (BaselineStore.DiscoverBaselineFile(workspaceRoot) ?? BaselineStore.DiscoverBaselineFile(path)) is { } discPath)
            {
                discoveredBaseline = BaselineStore.Load(discPath);
                discoveredBaselinePath = discPath;
            }

            ArchitectureSnapshot? persistedBaseline = null;
            string? persistedSavedAt = null;
            string? persistedGitHead = null;
            if (!hasGitRef && explicitBaseline is null && !saveBaseline && !resetBaseline && !hasExplicitSessionBaseline && discoveredBaseline is null)
            {
                sessions.TryGetPersistentBaseline(path, baseOpts, out persistedBaseline, out persistedSavedAt, out persistedGitHead);
            }

            var needsMethods = baseNeedsMethods ||
                discoveredBaseline?.Graph.MethodsIncluded == true ||
                persistedBaseline?.Graph.MethodsIncluded == true;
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
                sessions.SavePersistentBaseline(path, current, opts, await GitWorktreeBaselineExtractor.TryGetGitHeadShaAsync(path, cancellationToken));
                return McpResponseFormatter.Ok(new
                {
                    status = "baseline_saved",
                    baselineFile = savePath,
                    baselineSource = savePath,
                    snapshotId = current.SnapshotId,
                    capturedAt = current.CapturedAt,
                    loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
                });
            }

            if (resetBaseline)
            {
                sessions.SavePersistentBaseline(path, current, opts, await GitWorktreeBaselineExtractor.TryGetGitHeadShaAsync(path, cancellationToken));
                var existingDiskBaseline = BaselineStore.DiscoverBaselineFile(workspaceRoot) ?? BaselineStore.DiscoverBaselineFile(path);
                var resetNote = existingDiskBaseline is not null
                    ? $"Session and local-cache baseline reset. Note: '{existingDiskBaseline}' still exists on disk and will be preferred after restart unless overwritten with saveBaseline: true."
                    : null;
                return McpResponseFormatter.Ok(new
                {
                    status = "baseline_set",
                    baselineSource = "local-cache",
                    snapshotId = current.SnapshotId,
                    capturedAt = current.CapturedAt,
                    note = resetNote,
                    loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
                });
            }

            ArchitectureSnapshot? baseline = null;
            string baselineSource = "session";
            if (hasGitRef)
            {
                var (gitBaseline, resolvedSha) = await GitWorktreeBaselineExtractor.ExtractAsync(
                    path,
                    gitRef!,
                    opts,
                    persistentCache,
                    cancellationToken: cancellationToken);
                if (!string.Equals(gitBaseline.RuleConfigurationFingerprint, ruleFingerprint, StringComparison.Ordinal))
                {
                    var gitRuleFp = await TryResolveGitRefRuleFingerprintAsync(
                        path,
                        resolvedSha,
                        ruleProviders.OfType<YamlRuleSetProvider>().FirstOrDefault(),
                        rootNamespace,
                        ruleFingerprint,
                        cancellationToken);
                    if (gitRuleFp is not null)
                    {
                        gitBaseline = gitBaseline with { RuleConfigurationFingerprint = gitRuleFp };
                    }
                }
                baseline = gitBaseline;
                var shortSha = resolvedSha.Length >= 8 ? resolvedSha[..8] : resolvedSha;
                baselineSource = $"git:{gitRef!.Trim()} ({shortSha})";
            }
            else if (explicitBaseline is not null)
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
            else if (persistedBaseline is not null)
            {
                baseline = persistedBaseline;
                baselineSource = persistedGitHead is { Length: >= 8 }
                    ? $"local-cache ({persistedGitHead[..8]})"
                    : persistedSavedAt is not null
                        ? $"local-cache (saved {persistedSavedAt})"
                        : "local-cache";
            }
            else if (existingSessionBaseline is not null &&
                     (existingSessionBaseline.RuleConfigurationFingerprint is not null ||
                      !string.Equals(existingSessionBaseline.SnapshotId, current.SnapshotId, StringComparison.Ordinal)))
            {
                baseline = existingSessionBaseline;
            }

            if (baseline is null)
            {
                sessions.SavePersistentBaseline(path, current, opts, await GitWorktreeBaselineExtractor.TryGetGitHeadShaAsync(path, cancellationToken));
                return McpResponseFormatter.Ok(new
                {
                    status = "baseline_set",
                    baselineSource = "local-cache",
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
                rootNamespace: effectiveRootNamespace,
                baselineSource: baselineSource);
            var identicalSnapshot = string.Equals(baseline.SnapshotId, current.SnapshotId, StringComparison.Ordinal);
            var scopeWarning = BaselineStore.GetScopeMismatchWarning(baseline, current);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatDiff(
                source, baselineSource, identicalSnapshot, allDiags, diff, current.Graph.LoadStatus, scopeWarning, offset, maxViolations, summaryOnly));
        }, cancellationToken);

    private static void EnsureRoslynBackendForGitRef(string path, string? backend)
    {
        if (!string.IsNullOrWhiteSpace(backend) &&
            (backend.Trim().Equals("il", StringComparison.OrdinalIgnoreCase) ||
             backend.Trim().Equals("metadata", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NotSupportedException(
                "diff with gitRef requires Roslyn source extraction (backend 'roslyn' or 'auto'): IL backend cannot extract baselines from git refs.");
        }

        EnsureSourceTargetForRoslynOnlyTool(path, "diff with gitRef", "git-ref baselines require a C# source target (.slnx, .sln, .csproj, or source directory)");
    }

    private static string ResolveAnalyzerProfile(string? explicitProfile)
    {
        if (!string.IsNullOrWhiteSpace(explicitProfile))
        {
            return explicitProfile.Trim().ToLowerInvariant() switch
            {
                "architectural" or "arch" => "architectural",
                "project" => "project",
                "all" or "default" => "all",
                _ => throw new ArgumentException(
                    $"Unknown analyzer profile '{explicitProfile}'. Supported profiles: 'architectural', 'project', 'all'.",
                    nameof(explicitProfile))
            };
        }

        return "architectural";
    }

    internal static async Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        YamlRuleSetProvider? yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (yamlProvider is null || string.IsNullOrWhiteSpace(resolvedSha))
        {
            return null;
        }

        try
        {
            var fullTarget = Path.GetFullPath(targetPath);
            var workDir = Directory.Exists(fullTarget)
                ? fullTarget
                : Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            {
                return null;
            }

            var (rootExit, rootOut) = await RunGitStdoutAsync(["rev-parse", "--show-toplevel"], workDir, cancellationToken);
            if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
            {
                return null;
            }

            var repoRoot = Path.GetFullPath(rootOut.Trim());
            var startDir = ResolveTargetWorkspaceRoot(targetPath);
            var relDir = Path.GetRelativePath(repoRoot, startDir).Replace('\\', '/');
            if (relDir.StartsWith("..", StringComparison.Ordinal))
            {
                relDir = Path.GetRelativePath(repoRoot, workDir).Replace('\\', '/');
                if (relDir.StartsWith("..", StringComparison.Ordinal))
                {
                    return null;
                }
            }

            string[] candidates = [".archlens.yaml", ".archlens.yml", "archlens.yaml", "archlens.yml"];
            var currentRel = relDir == "." ? string.Empty : relDir.Trim('/');
            while (true)
            {
                foreach (var candidate in candidates)
                {
                    var gitRelPath = string.IsNullOrEmpty(currentRel) ? candidate : $"{currentRel}/{candidate}";
                    var (existsExit, _) = await RunGitStdoutAsync(["cat-file", "-e", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
                    if (existsExit != 0)
                    {
                        continue;
                    }

                    var (catExit, yamlText) = await RunGitStdoutAsync(["cat-file", "--filters", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
                    if (catExit != 0)
                    {
                        (catExit, yamlText) = await RunGitStdoutAsync(["show", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
                    }
                    if (catExit != 0)
                    {
                        return null;
                    }

                    var fp = await ComputeYamlFingerprintAsync(yamlProvider, yamlText, rootNamespaceOverride, cancellationToken);
                    if (currentRuleFingerprint is not null && !string.Equals(fp, currentRuleFingerprint, StringComparison.Ordinal))
                    {
                        // Avoid false rule-diff warnings when only LF vs CRLF line endings differ between git checkout filters and the working tree.
                        var altText = yamlText.Contains("\r\n", StringComparison.Ordinal)
                            ? yamlText.Replace("\r\n", "\n", StringComparison.Ordinal)
                            : yamlText.Replace("\n", "\r\n", StringComparison.Ordinal);
                        var altFp = await ComputeYamlFingerprintAsync(yamlProvider, altText, rootNamespaceOverride, cancellationToken);
                        if (string.Equals(altFp, currentRuleFingerprint, StringComparison.Ordinal))
                        {
                            return altFp;
                        }
                    }
                    return fp;
                }

                if (string.IsNullOrEmpty(currentRel))
                {
                    break;
                }

                var slash = currentRel.LastIndexOf('/');
                currentRel = slash > 0 ? currentRel[..slash] : string.Empty;
            }

            // No .archlens.yaml existed at this git ref; it used built-in defaults.
            return YamlRuleSetProvider.GetConfigurationFingerprint(null, null, rootNamespaceOverride);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ComputeYamlFingerprintAsync(
        YamlRuleSetProvider yamlProvider,
        string yamlText,
        string? rootNamespaceOverride,
        CancellationToken cancellationToken)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"archlens-git-rules-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(tempFile, yamlText, cancellationToken);
            _ = yamlProvider.LoadRules(
                tempFile,
                rootNamespaceOverride,
                extraPresets: null,
                out var yamlRootNs,
                out var fileFp,
                out var mergedPresets);
            var effRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOverride) ? rootNamespaceOverride : yamlRootNs;
            return YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, mergedPresets, effRootNs);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static readonly TimeSpan GitHelperTimeout = TimeSpan.FromSeconds(10);

    private static async Task<(int ExitCode, string StdOut)> RunGitStdoutAsync(
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, string.Empty);
        }

        // Close redirected stdin immediately so Windows child git.exe does not inherit the MCP stdio pipe.
        try { proc.StandardInput.Close(); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GitHelperTimeout);
        var ct = timeoutCts.Token;

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return (proc.ExitCode, await stdoutTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            return (-1, string.Empty);
        }
    }

    private static HashSet<string>? ParseRuleIdSet(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var items = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length == 0 ? null : new HashSet<string>(items, StringComparer.OrdinalIgnoreCase);
    }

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
        var isRelative = !Path.IsPathRooted(baselineFile);
        var fullSavePath = isRelative
            ? Path.GetFullPath(Path.Combine(workspaceRoot, baselineFile))
            : Path.GetFullPath(baselineFile);

        if (!fullSavePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter 'baselineFile' must end with '.json' when saving a baseline (received '{baselineFile}').");
        }

        var canonicalSavePath = ResolveCanonicalPath(fullSavePath);
        if (!canonicalSavePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter 'baselineFile' must resolve to a '.json' file when saving a baseline (resolved '{canonicalSavePath}').");
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        static bool IsInsideRoot(string path, string root, StringComparison cmp)
        {
            if (string.IsNullOrWhiteSpace(root)) return false;
            var canonicalRoot = ResolveCanonicalPath(root);
            var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
                ? canonicalRoot
                : canonicalRoot + Path.DirectorySeparatorChar;
            return path.StartsWith(rootWithSep, cmp);
        }

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            // Relative paths and paths starting inside the workspace must stay inside the workspace (blocks symlink/traversal escapes).
            if (isRelative || IsInsideRoot(fullSavePath, workspaceRoot, comparison))
            {
                if (!IsInsideRoot(canonicalSavePath, workspaceRoot, comparison))
                {
                    var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
                    throw new ArgumentException($"Parameter 'baselineFile' must resolve inside the target workspace '{canonicalRoot}' when saving a baseline via MCP.");
                }
                return canonicalSavePath;
            }

            // Explicit absolute paths outside the workspace are allowed only inside ArchLens's dedicated local-cache or temp directories.
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var archLensCacheDir = !string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(localAppData, "ArchLens")
                : null;
            var archLensTempDir = Path.Combine(Path.GetTempPath(), "ArchLens");

            var inAllowedExternal =
                (archLensCacheDir is not null &&
                 IsInsideRoot(fullSavePath, archLensCacheDir, comparison) &&
                 IsInsideRoot(canonicalSavePath, archLensCacheDir, comparison)) ||
                (IsInsideRoot(fullSavePath, archLensTempDir, comparison) &&
                 IsInsideRoot(canonicalSavePath, archLensTempDir, comparison));

            if (!inAllowedExternal)
            {
                var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
                throw new ArgumentException($"Parameter 'baselineFile' must resolve inside the target workspace '{canonicalRoot}' or ArchLens's local cache/temp directory when saving a baseline via MCP.");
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
                throw new ArgumentException("Parameter 'preset' cannot be empty. Supported presets: clean-architecture, vertical-slice, modular-monolith, ddd, library, minimal.");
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

using System.ComponentModel;
using ArchLens.Analysis;
using ArchLens.Application;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ArchLens.Mcp;

/// <summary>
/// Coarse-grained, token-efficient MCP tools for AI coding agents analyzing C# architecture.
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(topNamespacesLimit, "topNamespacesLimit");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(maxNodes, "maxNodes");
            if (maxEdges.HasValue) McpToolInputParser.RequireNonNegative(maxEdges.Value, "maxEdges");
            McpToolInputParser.RequireNonNegative(maxCycles, "maxCycles");
            var nodeScope = McpToolInputParser.ParseScope(scope);
            McpToolInputParser.ValidateFilterGlob(filter);
            var normalizedFormat = McpToolInputParser.ValidateDependencyGraphFormat(format);
            var effectiveIncludeCycles = includeCycles ?? (normalizedFormat != "names");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: nodeScope == NodeKind.Method, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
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
    [Description("Use to find high-risk C#/.NET types or methods by complexity, cognitive load, LCOM4, coupling, god-class score, instability, distance, lines, constructor size, git churn (churn), churn x complexity risk (churn_complexity/risk), coverage gaps (coverage), or a custom metric.")]
    public Task<CallToolResult> GetHotspotsAsync(
        [Description("Target .slnx/.sln/.csproj/.dll/.exe or dir.")] string path,
        [Description("Metric: complexity, total_complexity, god_class, cognitive, total_cognitive, lcom4, coupling, afferent, instability, distance, lines, ctor, churn, churn_complexity (risk/hotspot), coverage (low_coverage), or custom.")] string sortBy = "complexity",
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
        [Description("Git history window in days for churn hotspots (default 90 when sortBy uses churn).")] int? gitDays = null,
        [Description("Path to Cobertura or OpenCover XML coverage report.")] string? coverageFile = null,
        CancellationToken cancellationToken = default) =>
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(topN, "topN");
            McpToolInputParser.RequireNonNegative(offset, "offset");
            if (gitDays.HasValue) McpToolInputParser.RequirePositive(gitDays.Value, "gitDays");
            var nodeScope = McpToolInputParser.ParseHotspotsScope(scope);
            McpToolInputParser.ValidateFilterGlob(filter);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: nodeScope == NodeKind.Method, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            using var plugins = McpRuleLoader.LoadRepoPlugins(_pluginOptions, snapshot.Graph.RootPath, out _);
            McpResponseFormatter.ValidateHotspotFields(fields, plugins.MetricCalculators.Select(c => c.MetricName));
            var clampedTopN = Math.Clamp(topN, 1, 100);
            var resolvedCoverage = ResolveCoveragePath(snapshot.Graph.RootPath, coverageFile);
            var (signals, signalWarning) = await HotspotSignalLoader.LoadAsync(
                snapshot.Graph.RootPath, sortBy, gitDays, resolvedCoverage, cancellationToken);
            var report = analyzer.GetHotspots(snapshot.Graph, sortBy, filter, nodeScope, int.MaxValue, plugins.MetricCalculators, signals);
            report = AppendSignalWarning(report, signalWarning);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatHotspots(snapshot.Graph, report, offset, clampedTopN, fields, summaryOnly));
        }, cancellationToken);

    private static string? ResolveCoveragePath(string rootPath, string? coverageFile)
    {
        if (string.IsNullOrWhiteSpace(coverageFile)) return null;
        var root = Path.GetFullPath(rootPath);
        var resolved = Path.IsPathRooted(coverageFile)
            ? Path.GetFullPath(coverageFile)
            : Path.GetFullPath(Path.Combine(root, coverageFile));
        var relative = Path.GetRelativePath(root, resolved);
        if (Path.IsPathRooted(relative) || relative.Equals("..", StringComparison.Ordinal) || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new ArgumentException($"coverageFile '{coverageFile}' must reside inside the analyzed workspace '{root}'.");
        }
        return resolved;
    }

    private static HotspotsReport AppendSignalWarning(HotspotsReport report, string? warning)
    {
        if (string.IsNullOrWhiteSpace(warning)) return report;
        var note = string.IsNullOrWhiteSpace(report.Note) ? warning : $"{report.Note} {warning}";
        return report with { Note = note };
    }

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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(maxViolations, "maxViolations");
            McpToolInputParser.RequireNonNegative(offset, "offset");
            if (includeAnalyzers)
            {
                McpWorkspacePaths.EnsureRoslynBackendForAnalyzers(path, backend, "check_rules with includeAnalyzers: true");
            }
            var (baseRules, source, yamlRootNamespace, ruleFingerprint) = McpRuleLoader.LoadRulesOrDefaults(ruleProviders, path, rulesPath, preset, rootNamespace);
            var effectiveRootNamespace = !string.IsNullOrWhiteSpace(rootNamespace) ? rootNamespace : yamlRootNamespace;
            var needsMethods = includeMethods || McpRuleLoader.RulesRequireMethodGraph(baseRules);
            var scanTestReferences = !includeTests && baseRules.OfType<NoDeadCodeRule>().Any();
            var categories = McpToolInputParser.ParseCategories(analyzerCategories);
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests,
                IncludeMethods: needsMethods,
                TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: includeAnalyzers,
                AnalyzerCategories: categories,
                ElevateAnalyzerSeverity: elevateToWarning,
                Backend: backend,
                ScanTestReferences: scanTestReferences);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            using var plugins = McpRuleLoader.LoadRepoPlugins(_pluginOptions, snapshot.Graph.RootPath, out var pluginNote);
            var allRules = McpRuleLoader.CombineAndValidateRules(baseRules, plugins.Rules);
            var allDiags = McpRuleLoader.MergePluginDiagnostics(plugins.Diagnostics, pluginNote);
            var clampedMax = Math.Clamp(maxViolations, 1, 200);
            var report = analyzer.CheckRules(
                snapshot.Graph, allRules, int.MaxValue, includeAnalyzers,
                plugins.MetricCalculators,
                plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
                excludeDegradedProjects: !includeDegraded,
                rootNamespace: effectiveRootNamespace,
                minAnalyzerSeverity: RuleSeverity.Warning);
            if (!report.ConfigurationError)
            {
                sessions.RecordBaselineRuleConfiguration(path, snapshot, ruleFingerprint, opts);
            }
            var combinedNote = McpToolInputParser.AppendWorkspaceSelectionNote(report.Note, snapshot.Graph);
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
        McpToolInputParser.ExecuteSafeAsync(path, () => AnalyzeDeadCodeCoreAsync(
            path, scope, profile, treatPublicApiAsEntryPoint, filter, maxItems, offset, summaryOnly,
            rulesPath, includeTests, refresh, targetFramework, backend, includeTestOnly, cancellationToken), cancellationToken);

    private async Task<CallToolResult> AnalyzeDeadCodeCoreAsync(
        string path,
        string scope,
        string? profile,
        bool? treatPublicApiAsEntryPoint,
        string? filter,
        int maxItems,
        int offset,
        bool summaryOnly,
        string? rulesPath,
        bool includeTests,
        bool refresh,
        string? targetFramework,
        string? backend,
        bool includeTestOnly,
        CancellationToken cancellationToken)
    {
        McpToolInputParser.RequirePositive(maxItems, "maxItems");
        McpToolInputParser.RequireNonNegative(offset, "offset");
        var nodeScope = McpToolInputParser.ParseDeadCodeScope(scope);
        McpToolInputParser.ValidateFilterGlob(filter);
        var (explicitRulesFullPath, yamlProvider) = ResolveDeadCodeRulesPath(path, rulesPath);

        var opts = new ExtractionOptions(
            IncludeTestProjects: includeTests,
            IncludeMethods: nodeScope == NodeKind.Method,
            TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework),
            Backend: backend,
            ScanTestReferences: !includeTests);
        var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
        using var plugins = McpRuleLoader.LoadRepoPlugins(_pluginOptions, snapshot.Graph.RootPath, out _);
        var clampedMax = Math.Clamp(maxItems, 1, 200);
        var effectiveProfile = !string.IsNullOrWhiteSpace(profile)
            ? profile
            : treatPublicApiAsEntryPoint.HasValue ? null : "auto";
        var effectiveConfigPath = explicitRulesFullPath
            ?? YamlRuleSetProvider.DiscoverConfigFile(path)
            ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath);
        var (acknowledged, excludePatterns) = LoadDeadCodeFilters(effectiveConfigPath, yamlProvider, nodeScope);
        var report = analyzer.AnalyzeDeadCode(
            snapshot.Graph, nodeScope, treatPublicApiAsEntryPoint ?? true, filter, int.MaxValue,
            plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
            testsExcluded: !includeTests, profile: effectiveProfile, acknowledged: acknowledged,
            treatPublicApiOverride: treatPublicApiAsEntryPoint, excludePatterns: excludePatterns, includeTestOnly: includeTestOnly);
        return McpResponseFormatter.Ok(McpResponseFormatter.FormatDeadCode(
            report, snapshot.Graph.LoadStatus, offset, clampedMax, summaryOnly, includeTestOnly));
    }

    private (string? ExplicitRulesFullPath, YamlRuleSetProvider? YamlProvider) ResolveDeadCodeRulesPath(
        string path,
        string? rulesPath)
    {
        var yamlProvider = ruleProviders.OfType<YamlRuleSetProvider>().FirstOrDefault();
        string? explicitRulesFullPath = null;
        if (!string.IsNullOrWhiteSpace(rulesPath))
        {
            explicitRulesFullPath = McpWorkspacePaths.ResolveWorkspaceRulesPath(rulesPath, path);
            if (!File.Exists(explicitRulesFullPath))
                throw new InvalidDataException($"Rules file not found: '{explicitRulesFullPath}'.");
            if (yamlProvider is not null && !yamlProvider.CanLoad(explicitRulesFullPath))
                throw new InvalidDataException($"Unsupported rules file format '{explicitRulesFullPath}'. Expected a .yaml or .yml file.");
        }
        return (explicitRulesFullPath, yamlProvider);
    }

    private static (IReadOnlyList<DeadCodeAcknowledgement>? Acknowledged, IReadOnlyList<string>? ExcludePatterns) LoadDeadCodeFilters(
        string? effectiveConfigPath,
        YamlRuleSetProvider? yamlProvider,
        NodeKind nodeScope)
    {
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null;
        IReadOnlyList<string>? excludePatterns = null;
        if (effectiveConfigPath is not null && yamlProvider is not null)
        {
            var loaded = yamlProvider.LoadDeadCodeAcknowledgements(effectiveConfigPath, nodeScope == NodeKind.Method ? null : nodeScope);
            if (loaded.Count > 0) acknowledged = loaded;
            var loadedExcludes = yamlProvider.LoadDeadCodeExcludes(effectiveConfigPath, nodeScope);
            if (loadedExcludes.Count > 0) excludePatterns = loadedExcludes;
        }
        return (acknowledged, excludePatterns);
    }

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
        McpToolInputParser.ExecuteSafeAsync(path, () => QueryGraphSqlCoreAsync(
            path, sql, includeSchema, maxRows, includeMethods, includeTests, includeAnalyzers,
            refresh, targetFramework, backend, cancellationToken), cancellationToken);

    private async Task<CallToolResult> QueryGraphSqlCoreAsync(
        string? path,
        string? sql,
        bool includeSchema,
        int maxRows,
        bool includeMethods,
        bool includeTests,
        bool includeAnalyzers,
        bool refresh,
        string? targetFramework,
        string? backend,
        CancellationToken cancellationToken)
    {
        McpToolInputParser.RequirePositive(maxRows, "maxRows");
        var schemaOnlyResult = TryHandleSchemaOnlyQuery(path, sql, includeSchema, maxRows, cancellationToken);
        if (schemaOnlyResult is not null)
        {
            return schemaOnlyResult;
        }
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("Parameter 'sql' is required (or pass includeSchema: true to inspect the schema).");
        if (includeAnalyzers)
            McpWorkspacePaths.EnsureRoslynBackendForAnalyzers(path!, backend, "query with includeAnalyzers: true");

        GraphSqlQueryEngine.ValidateReadOnlySql(sql);
        var opts = new ExtractionOptions(
            IncludeTestProjects: includeTests, IncludeMethods: includeMethods,
            TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework),
            IncludeAnalyzerDiagnostics: includeAnalyzers,
            AnalyzerCategories: includeAnalyzers ? ["all"] : null,
            Backend: backend);
        var snapshot = await sessions.GetOrLoadAsync(path!, refresh, opts, cancellationToken);
        using var plugins = McpRuleLoader.LoadRepoPlugins(_pluginOptions, snapshot.Graph.RootPath, out _);
        var result = sqlEngine.Execute(snapshot.Graph, sql, maxRows, plugins.MetricCalculators, cancellationToken: cancellationToken);
        var note = BuildQueryNote(result.RowCount, sql, includeAnalyzers, includeMethods, maxRows);
        return McpResponseFormatter.Ok(new
        {
            result.Columns, result.Rows, result.RowCount, result.Truncated, note,
            loadStatus = McpResponseFormatter.FormatCompactLoadStatus(snapshot.Graph.LoadStatus),
            schema = includeSchema ? GraphSqlQueryEngine.GetCompactSchema() : null
        });
    }

    private CallToolResult? TryHandleSchemaOnlyQuery(
        string? path,
        string? sql,
        bool includeSchema,
        int maxRows,
        CancellationToken cancellationToken)
    {
        if (includeSchema && string.IsNullOrWhiteSpace(sql))
        {
            return McpResponseFormatter.Ok(new
            {
                tables = GraphSqlQueryEngine.GetCompactSchema(),
                note = "PRAGMA is disabled in read-only mode. Query 'SELECT * FROM schema_info' or use the tables/columns listed above."
            });
        }
        if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("Provide 'path' and 'sql' to query a graph, or set includeSchema: true to inspect the SQL schema without loading a project.");
        if (string.IsNullOrWhiteSpace(path))
        {
            GraphSqlQueryEngine.ValidateReadOnlySql(sql!);
            if (GraphSqlQueryEngine.IsSchemaInfoOnlyQuery(sql!))
            {
                var schemaResult = sqlEngine.Execute(EmptyGraph, sql!, maxRows, cancellationToken: cancellationToken);
                return McpResponseFormatter.Ok(new
                {
                    schemaResult.Columns, schemaResult.Rows, schemaResult.RowCount, schemaResult.Truncated,
                    schema = includeSchema ? GraphSqlQueryEngine.GetCompactSchema() : null
                });
            }
            throw new ArgumentException("Parameter 'path' is required when executing a SQL query against graph tables (omit 'path' only for includeSchema: true or queries against 'schema_info').");
        }
        return null;
    }

    private static string? BuildQueryNote(
        int rowCount,
        string sql,
        bool includeAnalyzers,
        bool includeMethods,
        int maxRows)
    {
        string? emptyHint = null;
        if (rowCount == 0)
        {
            if (!includeAnalyzers && sql.Contains("analyzer_diagnostics", StringComparison.OrdinalIgnoreCase))
                emptyHint = "0 rows returned. The 'analyzer_diagnostics' table is empty by default (includeAnalyzers: false); pass includeAnalyzers: true to populate Roslyn analyzer diagnostics.";
            else if (!includeMethods && (sql.Contains("'method'", StringComparison.OrdinalIgnoreCase) || sql.Contains("containing_type_id", StringComparison.OrdinalIgnoreCase)))
                emptyHint = "0 rows returned. Method nodes are excluded by default (includeMethods: false); pass includeMethods: true to query Method nodes and call edges.";
        }
        var capNote = maxRows > 500 ? $"Requested maxRows ({maxRows}) exceeded the 500-row ceiling; results were capped at 500 rows." : null;
        return (emptyHint, capNote) switch
        {
            (not null, not null) => $"{emptyHint} {capNote}",
            (not null, null) => emptyHint,
            (null, not null) => capNote,
            _ => null
        };
    }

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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(maxNodes, "maxNodes");
            var nodeScope = McpToolInputParser.ParseScope(scope);
            McpToolInputParser.ValidateFilterGlob(filter);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: nodeScope == NodeKind.Method, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequireNonNegative(offset, "offset");
            McpToolInputParser.RequirePositive(limit, "limit");
            McpToolInputParser.ValidateNamedGlob(project, "project");
            McpToolInputParser.ValidateNamedGlob(serviceType, "serviceType");
            if (!string.IsNullOrWhiteSpace(lifetime) &&
                (lifetime.Contains(',', StringComparison.Ordinal) ||
                 int.TryParse(lifetime.Trim(), out _) ||
                 !Enum.TryParse<ServiceLifetimeKind>(lifetime.Trim(), ignoreCase: true, out var parsedLt) ||
                 !Enum.IsDefined(typeof(ServiceLifetimeKind), parsedLt)))
            {
                throw new ArgumentException($"Unknown DI lifetime '{lifetime}'. Supported values: 'singleton', 'scoped', 'transient'.");
            }

            McpWorkspacePaths.EnsureSourceTargetForRoslynOnlyTool(path, "DI analysis", "IServiceCollection registrations are not preserved in compiled .dll/.exe binaries");
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: "roslyn");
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(maxItems, "maxItems");
            McpToolInputParser.RequireNonNegative(offset, "offset");
            if (maxPerRule.HasValue) McpToolInputParser.RequireNonNegative(maxPerRule.Value, "maxPerRule");
            McpToolInputParser.ValidateFilterGlob(filter);
            var catList = McpToolInputParser.ParseCategories(categories);
            var parsedMinSeverity = McpToolInputParser.ParseSeverityFilter(minSeverity);
            var effectiveProfile = McpToolInputParser.ResolveAnalyzerProfile(profile);
            var effectiveMaxPerRule = maxPerRule.HasValue
                ? (maxPerRule.Value == 0 ? (int?)null : maxPerRule.Value)
                : (string.IsNullOrWhiteSpace(filter) ? 5 : (int?)null);
            var excludeRuleSet = McpToolInputParser.ParseRuleIdSet(excludeRules);
            McpWorkspacePaths.EnsureSourceTargetForRoslynOnlyTool(path, "Roslyn analyzers", "Roslyn DiagnosticAnalyzers cannot run on compiled .dll/.exe binaries");
            var opts = new ExtractionOptions(
                IncludeTestProjects: includeTests, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework),
                IncludeAnalyzerDiagnostics: true,
                AnalyzerCategories: catList ?? (effectiveProfile == "all" ? ["all"] : null),
                ElevateAnalyzerSeverity: elevateToWarning, Backend: "roslyn",
                AnalyzerProfile: effectiveProfile == "architectural" ? "architectural" : effectiveProfile == "project" ? "project" : null);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            if (snapshot.Graph.LoadStatus is { Degraded: true } degAz && !includeDegraded)
            {
                var degNames = degAz.DegradedProjects is { Count: > 0 } ? $"; degraded: {string.Join(", ", degAz.DegradedProjects)}" : "";
                return McpResponseFormatter.Error(
                    "degraded_workspace",
                    $"Degraded Roslyn workspace ({degAz.ProjectsLoaded}/{degAz.ProjectsExpected} projects loaded cleanly{degNames}); analyzer results would be incomplete.",
                    path,
                    "Fix restore/compile errors first, or pass includeDegraded: true to run analyzers on the partial workspace.");
            }
            var report = analyzer.GetAnalyzerDiagnostics(
                snapshot.Graph, catList, int.MaxValue, parsedMinSeverity, filter,
                excludeDegradedProjects: !includeDegraded, elevated: elevateToWarning,
                maxPerRule: effectiveMaxPerRule, excludeRules: excludeRuleSet, profile: effectiveProfile);
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatAnalyzerDiagnostics(
                report, snapshot.Graph.LoadStatus, offset, Math.Clamp(maxItems, 1, 200), summaryOnly,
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(maxEdges, "maxEdges");
            McpToolInputParser.RequireNonNegative(offset, "offset");
            if (incomingOffset.HasValue) McpToolInputParser.RequireNonNegative(incomingOffset.Value, "incomingOffset");
            McpResponseFormatter.ValidateInspectSymbolFields(fields);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(snapshot.Graph, symbol);
            if (ambiguous.Count > 1)
            {
                var candidates = McpToolInputParser.FormatDisambiguatedCandidates(ambiguous, out var hasProjPrefix);
                return McpResponseFormatter.ErrorWithCandidates(
                    "ambiguous_symbol", $"Symbol '{symbol}' matched {ambiguous.Count} symbols in '{snapshot.TargetPath}'.", candidates, path,
                    hasProjPrefix ? "Pass one of the candidate symbol IDs (including the 'ProjectName::' prefix)." : "Pass one of the fully-qualified candidate symbol names.");
            }
            if (resolvedNode is null)
            {
                var baseHint = includeMethods
                    ? "Verify the exact symbol name or use 'query' / 'hotspots' to search available symbols."
                    : "Verify the symbol name, or pass includeMethods: true if inspecting a method.";
                if (snapshot.Graph.LoadStatus is { Degraded: true } ls)
                    baseHint += $" Note: solution loaded in degraded mode ({ls.ProjectsLoaded}/{ls.ProjectsExpected} projects loaded); symbol lookup may be incomplete.";
                return McpResponseFormatter.Error("symbol_not_found", $"Symbol '{symbol}' was not found in '{snapshot.TargetPath}'.", path, baseHint);
            }

            using var plugins = McpRuleLoader.LoadRepoPlugins(_pluginOptions, snapshot.Graph.RootPath, out _);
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
        McpToolInputParser.ExecuteSafeAsync(path, async () =>
        {
            McpToolInputParser.RequirePositive(maxDepth, "maxDepth");
            if (maxItems.HasValue) McpToolInputParser.RequirePositive(maxItems.Value, "maxItems");
            McpToolInputParser.RequireNonNegative(offset, "offset");
            McpResponseFormatter.ValidateImpactFields(fields);
            var opts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: includeMethods, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
            var snapshot = await sessions.GetOrLoadAsync(path, refresh, opts, cancellationToken);
            var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(snapshot.Graph, symbol);
            if (ambiguous.Count > 1)
            {
                var candidates = McpToolInputParser.FormatDisambiguatedCandidates(ambiguous, out var hasProjPrefix);
                return McpResponseFormatter.ErrorWithCandidates(
                    "ambiguous_symbol", $"Symbol '{symbol}' matched {ambiguous.Count} symbols in '{snapshot.TargetPath}'.", candidates, path,
                    hasProjPrefix ? "Pass one of the candidate symbol IDs (including the 'ProjectName::' prefix)." : "Pass one of the fully-qualified candidate symbol names.");
            }
            if (resolvedNode is null)
            {
                var baseHint = includeMethods ? "Verify the exact symbol name." : "Verify the symbol name, or pass includeMethods: true if analyzing a method.";
                if (snapshot.Graph.LoadStatus is { Degraded: true } ls)
                    baseHint += $" Note: solution loaded in degraded mode ({ls.ProjectsLoaded}/{ls.ProjectsExpected} projects loaded); symbol lookup may be incomplete.";
                return McpResponseFormatter.Error("symbol_not_found", $"Symbol '{symbol}' was not found in '{snapshot.TargetPath}'.", path, baseHint);
            }

            var result = analyzer.AnalyzeImpact(
                snapshot.Graph, resolvedNode.Id, Math.Clamp(maxDepth, 1, 10), int.MaxValue,
                excludeRegistrations: excludeRegistrations, includeTests: includeTests, strict: strict)!;
            var autoSummarized = summaryOnly is null && !maxItems.HasValue && offset == 0 && result.TotalTransitiveDependentsCount > 20;
            return McpResponseFormatter.Ok(McpResponseFormatter.FormatImpact(
                result, snapshot.Graph.LoadStatus, offset, Math.Clamp(maxItems ?? 40, 1, 200), summaryOnly ?? autoSummarized, fields, autoSummarized));
        }, cancellationToken);

    [McpServerTool(Name = "diff", Title = "Diff Baseline", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Use before committing or opening a PR: compare C#/.NET cycles, violations, complexity, dead-code deltas, and public API breaking changes against a git ref, baseline file, session, or local SQLite baseline. Pass saveBaseline or resetBaseline to persist or clear baseline state.")]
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
        McpToolInputParser.ExecuteSafeAsync(path, () => McpDiffCoordinator.ExecuteAsync(
            sessions, analyzer, ruleProviders, _pluginOptions, persistentCache,
            path, rulesPath, preset, rootNamespace, resetBaseline, baselineFile, saveBaseline,
            maxViolations, offset, summaryOnly, includeTests, includeMethods, includeDegraded,
            targetFramework, backend, gitRef, cancellationToken), cancellationToken);

    internal static Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        IConfigurableRuleSetProvider? yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default) =>
        McpRuleLoader.TryResolveGitRefRuleFingerprintAsync(
            targetPath, resolvedSha, yamlProvider, rootNamespaceOverride, currentRuleFingerprint, cancellationToken);
}

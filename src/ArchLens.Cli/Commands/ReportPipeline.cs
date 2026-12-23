using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal sealed record ReportLoadedState(
    ArchitectureSnapshot Snapshot,
    LoadedPlugins Plugins,
    LoadedRuleBundle PreloadedRules)
{
    public ArchitectureSnapshot? LoadOptionalBaseline(string? explicitBaseline, string targetPath)
    {
        var baselinePath = explicitBaseline?.Trim()
            ?? BaselineStore.DiscoverBaselineFile(CliContext.ResolveCliTargetRoot(targetPath))
            ?? BaselineStore.DiscoverBaselineFile(targetPath);
        return !string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath)
            ? BaselineStore.Load(baselinePath)
            : null;
    }
}

internal sealed record ReportAnalysis(
    ArchitectureSnapshot Snapshot,
    IReadOnlyList<IArchitectureRule> Rules,
    RuleCheckReport RulesReport,
    DiAnalysisReport DiReport,
    DeadCodeReport DeadCodeReport,
    ArchitectureSnapshot? BaselineSnapshot,
    NodeKind MatrixScope,
    AnalyzerDiagnosticsReport? AnalyzerReport,
    IReadOnlyList<ICustomMetricCalculator> MetricCalculators,
    IReadOnlyList<IEntryPointDetector>? ExtraEntryPointDetectors);

internal static class ReportRequestValidator
{
    public static (string? ExplicitBaseline, int? ErrorExit) Validate(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return (null, pluginDirExit);

        var explicitBaseline = CliOptionsParser.GetBaselineOption(req.Options);
        if (explicitBaseline is not null)
        {
            var fullReportBaseline = Path.GetFullPath(explicitBaseline.Trim());
            if (Directory.Exists(fullReportBaseline))
                return (null, ctx.EmitError("invalid_argument", $"Baseline path '{fullReportBaseline}' is a directory. Pass a .archlens-baseline.json file path.", writeSarif: false));
            if (!File.Exists(fullReportBaseline))
                return (null, ctx.EmitError("path_not_found", $"Baseline file not found: '{fullReportBaseline}'. Run 'archlens baseline <path>' first or omit --baseline.", writeSarif: false));
        }

        if (ctx.ResolveExtractor().Name == "IL")
            return (null, ctx.EmitError("unsupported", "'report' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract DI registrations or full source metrics for HTML reports.", writeSarif: false));

        return (explicitBaseline, null);
    }
}

internal static class ReportLoader
{
    public static async Task<(ReportLoadedState? State, int? ErrorExit)> LoadAsync(CliContext ctx)
    {
        var req = ctx.Request;
        var preloaded = CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath);
        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: req.IncludeMethods || preloaded.RequiresMethods,
            scanTestReferences: !req.IncludeTests);

        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);
        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return (null, gateExit.Value);

        var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        try
        {
            var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
            if (pluginErrExit.HasValue)
            {
                plugins.Dispose();
                return (null, pluginErrExit.Value);
            }

            var degradedExit = ctx.CheckDegradedGate(snapshot.Graph.LoadStatus, req.IncludeDegraded, "HTML report generation");
            if (degradedExit.HasValue)
            {
                plugins.Dispose();
                return (null, degradedExit.Value);
            }

            return (new ReportLoadedState(snapshot, plugins, preloaded), null);
        }
        catch
        {
            plugins.Dispose();
            throw;
        }
    }
}

internal static class ReportAnalyzer
{
    public static ReportAnalysis Analyze(CliContext ctx, ReportLoadedState state, string? explicitBaseline)
    {
        var req = ctx.Request;
        var rules = CliRuleLoader.CombineAndValidate(state.PreloadedRules.Rules, state.Plugins.Rules);
        foreach (var wsWarn in CliFormatting.CollectWorkspaceSelectionWarnings(state.Snapshot.Graph))
            Console.Error.WriteLine($"Warning: {wsWarn}");

        var extraDetectors = state.Plugins.EntryPointDetectors.Count > 0 ? state.Plugins.EntryPointDetectors : null;
        var rulesReport = ctx.Analyzer.CheckRules(
            state.Snapshot.Graph, rules, maxViolations: 500, includeAnalyzerDiagnostics: false,
            extraMetricCalculators: state.Plugins.MetricCalculators, extraEntryPointDetectors: extraDetectors,
            excludeDegradedProjects: !req.IncludeDegraded, rootNamespace: state.PreloadedRules.EffectiveRootNamespace,
            minAnalyzerSeverity: RuleSeverity.Warning);

        var analyzerReport = req.IncludeAnalyzers ? GetAnalyzerDiagnostics(ctx, state.Snapshot.Graph) : null;
        var diReport = ctx.Analyzer.AnalyzeDi(state.Snapshot.Graph);
        var deadReport = ReportDeadCodeBuilder.Build(ctx, state.Snapshot, rules, extraDetectors);
        var baselineSnap = state.LoadOptionalBaseline(explicitBaseline, req.TargetPath);
        var matrixScope = ResolveMatrixScope(req);

        return new ReportAnalysis(
            Snapshot: state.Snapshot,
            Rules: rules,
            RulesReport: rulesReport,
            DiReport: diReport,
            DeadCodeReport: deadReport,
            BaselineSnapshot: baselineSnap,
            MatrixScope: matrixScope,
            AnalyzerReport: analyzerReport,
            MetricCalculators: state.Plugins.MetricCalculators,
            ExtraEntryPointDetectors: extraDetectors);
    }

    private static AnalyzerDiagnosticsReport GetAnalyzerDiagnostics(CliContext ctx, CodeGraph graph)
    {
        var req = ctx.Request;
        return ctx.Analyzer.GetAnalyzerDiagnostics(
            graph, req.AnalyzerCategories, maxItems: 200, minSeverity: RuleSeverity.Warning,
            excludeDegradedProjects: !req.IncludeDegraded, elevated: req.ElevateWarnings, profile: req.AnalyzerProfile);
    }

    private static NodeKind ResolveMatrixScope(CliCommandRequest req) =>
        req.Options.GetValueOrDefault("scope", "namespace").Trim().ToLowerInvariant() switch
        {
            "project" => NodeKind.Project,
            "type" => NodeKind.Type,
            _ => NodeKind.Namespace
        };
}

internal static class ReportWriter
{
    public static int Write(CliContext ctx, ReportAnalysis analysis)
    {
        var html = HtmlReportGenerator.Generate(
            analysis.Snapshot, analysis.RulesReport, analysis.DiReport, analysis.DeadCodeReport,
            analysis.BaselineSnapshot, analysis.Rules, analysis.MatrixScope,
            extraMetricCalculators: analysis.MetricCalculators,
            extraEntryPointDetectors: analysis.ExtraEntryPointDetectors,
            analyzerReport: analysis.AnalyzerReport);

        var req = ctx.Request;
        var reportPath = !string.IsNullOrWhiteSpace(req.OutputFile)
            ? CliContext.ResolveOutputFilePath(req.OutputFile, "archlens-report.html")
            : Path.Combine(Directory.GetCurrentDirectory(), "archlens-report.html");
        ctx.WriteOutput(html, reportPath);

        if (analysis.RulesReport.VacuousConfiguration || analysis.RulesReport.ConfigurationError)
        {
            Console.Error.WriteLine($"Error: {analysis.RulesReport.Note ?? "Invalid rule configuration detected."}");
            return 2;
        }
        return 0;
    }
}

internal static class ReportRunner
{
    public static async Task<int> RunAsync(CliContext ctx)
    {
        var (explicitBaseline, validationExit) = ReportRequestValidator.Validate(ctx);
        if (validationExit.HasValue) return validationExit.Value;

        var (state, loadExit) = await ReportLoader.LoadAsync(ctx);
        if (loadExit.HasValue) return loadExit.Value;

        try
        {
            var analysis = ReportAnalyzer.Analyze(ctx, state!, explicitBaseline);
            return ReportWriter.Write(ctx, analysis);
        }
        finally
        {
            state!.Plugins.Dispose();
        }
    }
}

using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal static class ReportCommand
{
    public static async Task<int> RunAsync(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return pluginDirExit;

        var explicitBaseline = CliOptionsParser.GetBaselineOption(req.Options);
        if (explicitBaseline is not null)
        {
            var fullReportBaseline = Path.GetFullPath(explicitBaseline.Trim());
            if (Directory.Exists(fullReportBaseline))
            {
                return ctx.EmitError("invalid_argument", $"Baseline path '{fullReportBaseline}' is a directory. Pass a .archlens-baseline.json file path.", writeSarif: false);
            }
            if (!File.Exists(fullReportBaseline))
            {
                return ctx.EmitError("path_not_found", $"Baseline file not found: '{fullReportBaseline}'. Run 'archlens baseline <path>' first or omit --baseline.", writeSarif: false);
            }
        }

        var extractor = ctx.ResolveExtractor();
        if (extractor.Name == "IL")
        {
            return ctx.EmitError("unsupported", "'report' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract DI registrations or full source metrics for HTML reports.", writeSarif: false);
        }

        var preloaded = CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath);
        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: req.IncludeMethods || preloaded.RequiresMethods,
            scanTestReferences: !req.IncludeTests);

        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);
        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return gateExit.Value;

        using var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
        if (pluginErrExit.HasValue) return pluginErrExit.Value;

        // Gate degraded workspaces BEFORE writing HTML or reporting success.
        var degradedExit = ctx.CheckDegradedGate(snapshot.Graph.LoadStatus, req.IncludeDegraded, "HTML report generation");
        if (degradedExit.HasValue) return degradedExit.Value;

        var rules = CliRuleLoader.CombineAndValidate(preloaded.Rules, plugins.Rules);
        foreach (var wsWarn in CliFormatting.CollectWorkspaceSelectionWarnings(snapshot.Graph))
        {
            Console.Error.WriteLine($"Warning: {wsWarn}");
        }

        var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;
        var rulesReport = ctx.Analyzer.CheckRules(
            snapshot.Graph,
            rules,
            maxViolations: 500,
            includeAnalyzerDiagnostics: false,
            extraMetricCalculators: plugins.MetricCalculators,
            extraEntryPointDetectors: extraDetectors,
            excludeDegradedProjects: !req.IncludeDegraded,
            rootNamespace: preloaded.EffectiveRootNamespace,
            minAnalyzerSeverity: RuleSeverity.Warning);

        AnalyzerDiagnosticsReport? analyzerReport = req.IncludeAnalyzers
            ? ctx.Analyzer.GetAnalyzerDiagnostics(
                snapshot.Graph,
                req.AnalyzerCategories,
                maxItems: 200,
                minSeverity: RuleSeverity.Warning,
                excludeDegradedProjects: !req.IncludeDegraded,
                elevated: req.ElevateWarnings,
                profile: req.AnalyzerProfile)
            : null;

        var diReport = ctx.Analyzer.AnalyzeDi(snapshot.Graph);
        var deadReport = BuildDeadCodeReportForHtml(ctx, snapshot, rules, extraDetectors);

        ArchitectureSnapshot? baselineSnap = null;
        var baselinePath = explicitBaseline?.Trim()
            ?? BaselineStore.DiscoverBaselineFile(CliContext.ResolveCliTargetRoot(req.TargetPath))
            ?? BaselineStore.DiscoverBaselineFile(req.TargetPath);
        if (!string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath))
        {
            baselineSnap = BaselineStore.Load(baselinePath);
        }

        var matrixScope = req.Options.GetValueOrDefault("scope", "namespace").Trim().ToLowerInvariant() switch
        {
            "project" => NodeKind.Project,
            "type" => NodeKind.Type,
            _ => NodeKind.Namespace
        };

        var html = HtmlReportGenerator.Generate(
            snapshot,
            rulesReport,
            diReport,
            deadReport,
            baselineSnap,
            rules,
            matrixScope,
            extraMetricCalculators: plugins.MetricCalculators,
            extraEntryPointDetectors: extraDetectors,
            analyzerReport: analyzerReport);

        var reportPath = !string.IsNullOrWhiteSpace(req.OutputFile)
            ? CliContext.ResolveOutputFilePath(req.OutputFile, "archlens-report.html")
            : Path.Combine(Directory.GetCurrentDirectory(), "archlens-report.html");
        ctx.WriteOutput(html, reportPath);

        if (rulesReport.VacuousConfiguration || rulesReport.ConfigurationError)
        {
            Console.Error.WriteLine($"Error: {rulesReport.Note ?? "Invalid rule configuration detected."}");
            return 2;
        }
        return 0;
    }

    private static DeadCodeReport BuildDeadCodeReportForHtml(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        IReadOnlyList<IArchitectureRule> rules,
        IReadOnlyList<IEntryPointDetector>? extraDetectors)
    {
        var req = ctx.Request;
        var configuredDeadRule = rules.OfType<NoDeadCodeRule>().FirstOrDefault();
        var deadScope = configuredDeadRule?.Scope ?? NodeKind.Type;
        var reportAck = new List<DeadCodeAcknowledgement>();
        var reportExcl = new List<string>();

        var reportRulesFile = req.Options.GetValueOrDefault("rules")?.Trim()
            ?? (req.Options.ContainsKey("preset")
                ? null
                : (YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(req.TargetPath))
                   ?? YamlRuleSetProvider.DiscoverConfigFile(req.TargetPath)
                   ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath)));
        if (!string.IsNullOrWhiteSpace(reportRulesFile) && ctx.YamlProvider.CanLoad(reportRulesFile))
        {
            reportAck.AddRange(ctx.YamlProvider.LoadDeadCodeAcknowledgements(
                reportRulesFile,
                deadScope == NodeKind.Method ? null : deadScope));
            reportExcl.AddRange(ctx.YamlProvider.LoadDeadCodeExcludes(reportRulesFile, deadScope));
        }

        if (configuredDeadRule?.Acknowledgements is { Count: > 0 } ruleAcks)
        {
            reportAck.AddRange(ruleAcks);
        }
        if (configuredDeadRule?.ExcludePatterns is { Count: > 0 } ruleExcls)
        {
            reportExcl.AddRange(ruleExcls);
        }

        var deadPublicApi = configuredDeadRule?.TreatPublicApiAsEntryPoint ?? true;
        var deadTargetPattern = configuredDeadRule?.TargetPattern;
        var deadProfile = configuredDeadRule is not null
            ? (configuredDeadRule.Profile ?? (configuredDeadRule.TreatPublicApiOverride.HasValue ? null : "auto"))
            : "auto";

        return ctx.Analyzer.AnalyzeDeadCode(
            snapshot.Graph,
            deadScope,
            treatPublicApiAsEntryPoint: deadPublicApi,
            filterPattern: deadTargetPattern,
            maxItems: 100,
            extraDetectors: extraDetectors,
            testsExcluded: !req.IncludeTests,
            profile: deadProfile,
            acknowledged: reportAck.Count > 0 ? reportAck : null,
            treatPublicApiOverride: configuredDeadRule?.TreatPublicApiOverride,
            excludePatterns: reportExcl.Count > 0 ? reportExcl : null);
    }
}

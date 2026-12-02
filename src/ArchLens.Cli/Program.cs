using ArchLens.Extraction.Roslyn;
using ArchLens.Query;

namespace ArchLens.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        MsBuildBootstrapper.EnsureRegistered();

        var parsed = CliOptionsParser.Parse(args);
        if (parsed.EarlyExit || parsed.Request is null)
        {
            return parsed.ExitCode;
        }

        using var ctx = new CliContext(parsed.Request);
        try
        {
            return await DispatchAsync(ctx);
        }
        catch (Exception ex)
        {
            return ctx.HandleUnhandledException(ex);
        }
    }

    private static Task<int> DispatchAsync(CliContext ctx)
    {
        var req = ctx.Request;
        return req.Command switch
        {
            "query" when req.Options.ContainsKey("schema") => Task.FromResult(QueryCommand.RunSchema(ctx)),
            "presets" => Task.FromResult(InitPresetsCommand.RunPresets(ctx)),
            "init" => InitPresetsCommand.RunInitAsync(ctx),
            "suggest-config" => InitPresetsCommand.RunSuggestConfigAsync(ctx),
            "baseline" => BaselineDiffCommand.RunBaselineAsync(ctx),
            "diff" => BaselineDiffCommand.RunDiffAsync(ctx),
            "report" => ReportCommand.RunAsync(ctx),
            "batch" => BatchCommand.RunAsync(ctx),
            _ => ExecuteStandardSnapshotCommandAsync(ctx)
        };
    }

    private static async Task<int> ExecuteStandardSnapshotCommandAsync(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return pluginDirExit;

        var preflightExit = ValidateStandardCommandPreflight(ctx);
        if (preflightExit.HasValue) return preflightExit.Value;

        LoadedRuleBundle? checkRules = req.Command == "check"
            ? CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath)
            : null;

        var includeMethods = req.IncludeMethods ||
                             req.Command == "inspect" ||
                             (checkRules?.RequiresMethods ?? false);
        var scanTestRefs = (req.Command == "dead-code" && !req.IncludeTests) ||
                           (req.Command == "check" && (checkRules?.HasDeadCodeRule ?? false) && !req.IncludeTests);

        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var requireProjects = req.Command is "check" or "analyzers" or "dead-code" or "export";
        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireProjects);
        if (gateExit.HasValue) return gateExit.Value;

        var usesPlugins = req.Command is "hotspots" or "check" or "dead-code" or "query" or "inspect";
        using var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, usesPlugins);
        var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: req.Command == "check");
        if (pluginErrExit.HasValue) return pluginErrExit.Value;

        return req.Command switch
        {
            "overview" => OverviewCommand.Run(ctx, snapshot),
            "graph" => GraphCommand.RunGraph(ctx, snapshot),
            "export" => GraphCommand.RunExport(ctx, snapshot),
            "hotspots" => HotspotsCommand.Run(ctx, snapshot, plugins),
            "check" => CheckCommand.Run(ctx, snapshot, plugins, checkRules!),
            "dead-code" => DeadCodeCommand.Run(ctx, snapshot, plugins),
            "di" => DiCommand.Run(ctx, snapshot),
            "analyzers" => AnalyzersCommand.Run(ctx, snapshot),
            "query" => QueryCommand.Run(ctx, snapshot, plugins),
            "inspect" => InspectImpactCommand.RunInspect(ctx, snapshot, plugins),
            "impact" => InspectImpactCommand.RunImpact(ctx, snapshot),
            _ => ctx.EmitError("unknown_command", $"Unknown command '{req.Command}'.")
        };
    }

    private static int? ValidateStandardCommandPreflight(CliContext ctx)
    {
        var req = ctx.Request;

        if (req.Command == "dead-code" && req.Options.TryGetValue("rules", out var preDcRules))
        {
            _ = CliRuleLoader.ValidateRulesFilePath(ctx.YamlProvider, preDcRules);
        }

        if (req.Command == "query")
        {
            GraphSqlQueryEngine.ValidateReadOnlySql(req.Positionals[1]);
        }

        var extractor = ctx.ResolveExtractor();
        if (extractor.Name == "IL")
        {
            if (req.Command == "di")
            {
                return ctx.EmitError("unsupported", "'di' analysis requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.", writeSarif: false);
            }
            if (req.Command == "analyzers")
            {
                return ctx.EmitError("unsupported", "'analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
            }
            if (req.IncludeAnalyzers)
            {
                return ctx.EmitError("unsupported", $"'{req.Command}' with '--include-analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
            }
        }

        return null;
    }
}

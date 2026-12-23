using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Query;

namespace ArchLens.Cli;

internal static class StandardCommandDispatcher
{
    public static async Task<int> ExecuteAsync(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return pluginDirExit;

        var preflightExit = ValidatePreflight(ctx);
        if (preflightExit.HasValue) return preflightExit.Value;

        LoadedRuleBundle? checkRules = req.Command == "check"
            ? CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath)
            : null;

        var (includeMethods, scanTestRefs) = ResolveExtractionFlags(req, checkRules);
        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, RequiresProjects(req.Command));
        if (gateExit.HasValue) return gateExit.Value;

        using var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, UsesPlugins(req.Command));
        var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: req.Command == "check");
        if (pluginErrExit.HasValue) return pluginErrExit.Value;

        return Dispatch(ctx, snapshot, plugins, req.Command, checkRules);
    }

    private static (bool IncludeMethods, bool ScanTestReferences) ResolveExtractionFlags(
        CliCommandRequest req,
        LoadedRuleBundle? checkRules)
    {
        var includeMethods = req.IncludeMethods ||
                             req.Command == "inspect" ||
                             (checkRules?.RequiresMethods ?? false);
        var scanTestRefs = (req.Command == "dead-code" && !req.IncludeTests) ||
                           (req.Command == "check" && (checkRules?.HasDeadCodeRule ?? false) && !req.IncludeTests);
        return (includeMethods, scanTestRefs);
    }

    private static bool RequiresProjects(string command) =>
        command is "check" or "analyzers" or "dead-code" or "export";

    private static bool UsesPlugins(string command) =>
        command is "hotspots" or "check" or "dead-code" or "query" or "inspect";

    private static int Dispatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        string command,
        LoadedRuleBundle? checkRules) =>
        command switch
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
            _ => ctx.EmitError("unknown_command", $"Unknown command '{command}'.")
        };

    private static int? ValidatePreflight(CliContext ctx)
    {
        var req = ctx.Request;

        if (req.Command == "dead-code" && req.Options.TryGetValue("rules", out var preDcRules))
            _ = CliRuleLoader.ValidateRulesFilePath(ctx.YamlProvider, preDcRules);

        if (req.Command == "query")
            GraphSqlQueryEngine.ValidateReadOnlySql(req.Positionals[1]);

        if (ctx.ResolveExtractor().Name == "IL")
        {
            if (req.Command == "di")
                return ctx.EmitError("unsupported", "'di' analysis requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.", writeSarif: false);
            if (req.Command == "analyzers")
                return ctx.EmitError("unsupported", "'analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
            if (req.IncludeAnalyzers)
                return ctx.EmitError("unsupported", $"'{req.Command}' with '--include-analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
        }

        return null;
    }
}

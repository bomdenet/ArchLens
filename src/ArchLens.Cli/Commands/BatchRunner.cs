using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class BatchRunner
{
    public static async Task<int> RunAsync(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return pluginDirExit;
        if (ValidateFormat(req.Options) is { } formatExit) return formatExit;

        var (subCommands, readErrExit) = BatchCommandParser.LoadBatchSubCommands(req.Options);
        if (readErrExit.HasValue) return readErrExit.Value;

        var extractor = ctx.ResolveExtractor();
        var inspection = BatchCommandInspector.Inspect(ctx, subCommands!, extractor.Name);
        if (inspection.ErrorExit.HasValue) return inspection.ErrorExit.Value;

        if (inspection.IncludeAnalyzers && extractor.Name == "IL")
        {
            return ctx.EmitError("unsupported", "'batch' with '--include-analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
        }

        var includeMethods = inspection.IncludeMethods;
        var scanTestRefs = inspection.ScanTestRefs;
        var preloaded = LoadBatchRules(ctx, ref includeMethods, ref scanTestRefs, inspection.NeedsAutoRules);
        var (snapshot, plugins, loadExit) = await LoadSnapshotAsync(ctx, includeMethods, inspection.IncludeAnalyzers, scanTestRefs);
        if (loadExit.HasValue) return loadExit.Value;

        using var loadedPlugins = plugins!;
        return BatchSubCommandExecutor.Execute(ctx, snapshot!, loadedPlugins, preloaded, subCommands!);
    }

    private static int? ValidateFormat(Dictionary<string, string> options)
    {
        if (options.TryGetValue("format", out var batchFmt) &&
            !batchFmt.Trim().Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Error: 'batch' only supports JSON output (received '--format {batchFmt}'). Remove '--format {batchFmt}' or use '--format json'.");
            return 2;
        }
        return null;
    }

    private static LoadedRuleBundle? LoadBatchRules(
        CliContext ctx,
        ref bool includeMethods,
        ref bool scanTestRefs,
        bool needsAutoRules)
    {
        var req = ctx.Request;
        if (!req.Options.ContainsKey("rules") && !req.Options.ContainsKey("preset") && !needsAutoRules)
            return null;

        var preloaded = CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath);
        if (preloaded.RequiresMethods) includeMethods = true;
        if (preloaded.HasDeadCodeRule && !req.IncludeTests) scanTestRefs = true;
        return preloaded;
    }

    private static async Task<(ArchitectureSnapshot? Snapshot, LoadedPlugins? Plugins, int? ErrorExit)> LoadSnapshotAsync(
        CliContext ctx,
        bool includeMethods,
        bool includeAnalyzers,
        bool scanTestRefs)
    {
        var req = ctx.Request;
        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            includeAnalyzersOverride: includeAnalyzers,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: false);
        if (gateExit.HasValue) return (null, null, gateExit.Value);

        var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        try
        {
            var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
            if (pluginErrExit.HasValue)
            {
                plugins.Dispose();
                return (null, null, pluginErrExit.Value);
            }
            return (snapshot, plugins, null);
        }
        catch
        {
            plugins.Dispose();
            throw;
        }
    }
}

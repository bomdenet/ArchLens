using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class BatchCommand
{
    public static async Task<int> RunAsync(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return pluginDirExit;

        if (req.Options.TryGetValue("format", out var batchFmt) &&
            !batchFmt.Trim().Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Error: 'batch' only supports JSON output (received '--format {batchFmt}'). Remove '--format {batchFmt}' or use '--format json'.");
            return 2;
        }

        var (subCommands, readErrExit) = BatchCommandParser.LoadBatchSubCommands(req.Options);
        if (readErrExit.HasValue) return readErrExit.Value;

        var extractor = ctx.ResolveExtractor();
        var (includeMethods, includeAnalyzers, scanTestRefs, needsAutoRules, preflightErrExit) =
            InspectSubCommands(ctx, subCommands!, extractor.Name);
        if (preflightErrExit.HasValue) return preflightErrExit.Value;

        if (includeAnalyzers && extractor.Name == "IL")
        {
            return ctx.EmitError("unsupported", "'batch' with '--include-analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
        }

        LoadedRuleBundle? preloaded = null;
        if (req.Options.ContainsKey("rules") || req.Options.ContainsKey("preset") || needsAutoRules)
        {
            preloaded = CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath);
            if (preloaded.RequiresMethods) includeMethods = true;
            if (preloaded.HasDeadCodeRule && !req.IncludeTests) scanTestRefs = true;
        }

        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            includeAnalyzersOverride: includeAnalyzers,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: false);
        if (gateExit.HasValue) return gateExit.Value;

        using var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
        if (pluginErrExit.HasValue) return pluginErrExit.Value;

        return ExecuteBatchSubCommands(ctx, snapshot, plugins, preloaded, subCommands!);
    }

    private static (bool IncludeMethods, bool IncludeAnalyzers, bool ScanTestRefs, bool NeedsAutoRules, int? ErrorExit) InspectSubCommands(
        CliContext ctx,
        List<string> subCommands,
        string extractorName)
    {
        var req = ctx.Request;
        var includeMethods = req.IncludeMethods;
        var includeAnalyzers = req.IncludeAnalyzers;
        var scanTestRefs = false;
        var needsAutoRules = false;

        foreach (var sub in subCommands)
        {
            var parts = BatchCommandParser.SplitBatchArgs(sub);
            if (parts.Length == 0) continue;
            var subCmd = parts[0].ToLowerInvariant();
            if (subCmd is not ("overview" or "hotspots" or "check" or "dead-code" or "di" or "graph"))
            {
                Console.Error.WriteLine($"Error: Unsupported batch subcommand '{parts[0]}'. Supported batch subcommands: overview, hotspots, check, dead-code, di, graph.");
                return (false, false, false, false, 2);
            }

            if (subCmd == "di" && extractorName == "IL")
            {
                Console.Error.WriteLine("Error: 'batch' subcommand 'di' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.");
                return (false, false, false, false, 2);
            }

            if (subCmd == "dead-code" && !req.IncludeTests) scanTestRefs = true;

            InspectSubCommandFlags(ctx, subCmd, parts, ref includeMethods, ref includeAnalyzers, ref scanTestRefs, ref needsAutoRules);
        }

        return (includeMethods, includeAnalyzers, scanTestRefs, needsAutoRules, null);
    }

    private static void InspectSubCommandFlags(
        CliContext ctx,
        string subCmd,
        string[] parts,
        ref bool includeMethods,
        ref bool includeAnalyzers,
        ref bool scanTestRefs,
        ref bool needsAutoRules)
    {
        var hasSubPresetOrRules = false;
        for (var i = 1; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p.Equals("--include-methods", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("--scope=method", StringComparison.OrdinalIgnoreCase) ||
                (p.Equals("--scope", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length &&
                 parts[i + 1].Trim().Equals("method", StringComparison.OrdinalIgnoreCase)))
                includeMethods = true;
            if (p.Equals("--include-analyzers", StringComparison.OrdinalIgnoreCase))
                includeAnalyzers = true;
            if (p.Equals("--preset", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("--rules", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("--rules=", StringComparison.OrdinalIgnoreCase))
                hasSubPresetOrRules = true;
        }

        if (subCmd == "check")
        {
            if (!hasSubPresetOrRules) needsAutoRules = true;
            InspectSubCheckRulesFile(ctx, parts, ref includeMethods, ref scanTestRefs);
        }
    }

    private static void InspectSubCheckRulesFile(CliContext ctx, string[] parts, ref bool includeMethods, ref bool scanTestRefs)
    {
        var rulesPath = BatchCommandParser.ExtractFlagValue(parts, "rules");
        if (string.IsNullOrWhiteSpace(rulesPath)) return;

        var fp = Path.GetFullPath(rulesPath);
        if (!File.Exists(fp)) return;
        try
        {
            var loaded = ctx.YamlProvider.LoadRules(fp);
            if (CliRuleLoader.HasMethodScopedRule(loaded)) includeMethods = true;
            if (!ctx.Request.IncludeTests && loaded.OfType<NoDeadCodeRule>().Any()) scanTestRefs = true;
        }
        catch
        {
            // Let subcommand execution surface the exact YAML error cleanly.
        }
    }

    private static int ExecuteBatchSubCommands(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        LoadedRuleBundle? preloaded,
        List<string> subCommands)
    {
        var batchResults = new Dictionary<string, object?>(StringComparer.Ordinal);
        var batchErrors = new List<string>();
        var batchExitCode = 0;

        foreach (var sub in subCommands)
        {
            var parts = BatchCommandParser.SplitBatchArgs(sub);
            if (parts.Length == 0) continue;
            var subCmd = parts[0].ToLowerInvariant();
            var resultKey = AllocateBatchKey(batchResults, sub);
            try
            {
                var subOpts = BatchCommandParser.ParseSubOptions(subCmd, parts);
                switch (subCmd)
                {
                    case "overview":
                        batchResults[resultKey] = OverviewCommand.ExecuteForBatch(ctx, snapshot, subOpts);
                        break;
                    case "hotspots":
                        batchResults[resultKey] = HotspotsCommand.ExecuteForBatch(ctx, snapshot, plugins, subOpts);
                        break;
                    case "check":
                    {
                        var outcome = CheckCommand.ExecuteForBatch(ctx, snapshot, plugins, preloaded, subOpts, resultKey);
                        batchResults[resultKey] = outcome.Payload;
                        batchExitCode = Math.Max(batchExitCode, outcome.ExitCode);
                        if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage)) batchErrors.Add(outcome.ErrorMessage);
                        break;
                    }
                    case "dead-code":
                        batchResults[resultKey] = DeadCodeCommand.ExecuteForBatch(ctx, snapshot, plugins, subOpts);
                        break;
                    case "di":
                    {
                        var outcome = DiCommand.ExecuteForBatch(ctx, snapshot, subOpts, resultKey);
                        batchResults[resultKey] = outcome.Payload;
                        batchExitCode = Math.Max(batchExitCode, outcome.ExitCode);
                        if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage)) batchErrors.Add(outcome.ErrorMessage);
                        break;
                    }
                    case "graph":
                        batchResults[resultKey] = GraphCommand.ExecuteForBatch(ctx, snapshot, subOpts);
                        break;
                    default:
                        batchResults[resultKey] = new { error = $"Unsupported batch subcommand '{subCmd}'. Supported: overview, hotspots, check, dead-code, di, graph." };
                        batchErrors.Add($"[{resultKey}] Unsupported batch subcommand '{subCmd}'.");
                        batchExitCode = 2;
                        break;
                }
            }
            catch (Exception subEx)
            {
                batchResults[resultKey] = new { error = subEx.Message };
                batchErrors.Add($"[{resultKey}] {subEx.Message}");
                batchExitCode = 2;
            }
        }

        foreach (var err in batchErrors) Console.Error.WriteLine($"Error: {err}");

        ctx.WriteOutput(JsonSerializer.Serialize(new
        {
            snapshotId = snapshot.SnapshotId,
            capturedAt = snapshot.CapturedAt,
            loadStatus = snapshot.Graph.LoadStatus is { } batchLs && (batchLs.Degraded || batchLs.Approximate) ? batchLs : null,
            errors = batchErrors.Count > 0 ? batchErrors : null,
            results = batchResults
        }, ctx.JsonOpts), ctx.Request.OutputFile);

        return batchExitCode;
    }

    private static string AllocateBatchKey(Dictionary<string, object?> dict, string rawKey)
    {
        if (!dict.ContainsKey(rawKey)) return rawKey;
        var n = 2;
        while (dict.ContainsKey($"{rawKey} #{n}")) n++;
        return $"{rawKey} #{n}";
    }

    internal static List<string> SplitBatchCommands(string input) => BatchCommandParser.SplitBatchCommands(input);

    internal static string[] SplitBatchArgs(string input) => BatchCommandParser.SplitBatchArgs(input);
}

using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class BatchSubCommandExecutor
{
    public static int Execute(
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
                batchExitCode = ExecuteSubCommand(
                    ctx, snapshot, plugins, preloaded, subCmd, resultKey, subOpts,
                    batchResults, batchErrors, batchExitCode);
            }
            catch (Exception subEx)
            {
                ArchLensDiagnostics.Report("cli", $"Batch subcommand '{sub}' failed.", subEx);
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

    private static int ExecuteSubCommand(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        LoadedRuleBundle? preloaded,
        string subCmd,
        string resultKey,
        Dictionary<string, string> subOpts,
        Dictionary<string, object?> batchResults,
        List<string> batchErrors,
        int batchExitCode)
    {
        switch (subCmd)
        {
            case "overview":
                batchResults[resultKey] = OverviewCommand.ExecuteForBatch(ctx, snapshot, subOpts);
                return batchExitCode;
            case "hotspots":
                batchResults[resultKey] = HotspotsCommand.ExecuteForBatch(ctx, snapshot, plugins, subOpts);
                return batchExitCode;
            case "check":
            {
                var outcome = CheckCommand.ExecuteForBatch(ctx, snapshot, plugins, preloaded, subOpts, resultKey);
                batchResults[resultKey] = outcome.Payload;
                batchExitCode = Math.Max(batchExitCode, outcome.ExitCode);
                if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage)) batchErrors.Add(outcome.ErrorMessage);
                return batchExitCode;
            }
            case "dead-code":
                batchResults[resultKey] = DeadCodeCommand.ExecuteForBatch(ctx, snapshot, plugins, subOpts);
                return batchExitCode;
            case "di":
            {
                var outcome = DiCommand.ExecuteForBatch(ctx, snapshot, subOpts, resultKey);
                batchResults[resultKey] = outcome.Payload;
                batchExitCode = Math.Max(batchExitCode, outcome.ExitCode);
                if (!string.IsNullOrWhiteSpace(outcome.ErrorMessage)) batchErrors.Add(outcome.ErrorMessage);
                return batchExitCode;
            }
            case "graph":
                batchResults[resultKey] = GraphCommand.ExecuteForBatch(ctx, snapshot, subOpts);
                return batchExitCode;
            default:
                batchResults[resultKey] = new { error = $"Unsupported batch subcommand '{subCmd}'. Supported: overview, hotspots, check, dead-code, di, graph." };
                batchErrors.Add($"[{resultKey}] Unsupported batch subcommand '{subCmd}'.");
                return 2;
        }
    }

    private static string AllocateBatchKey(Dictionary<string, object?> dict, string rawKey)
    {
        if (!dict.ContainsKey(rawKey)) return rawKey;
        var n = 2;
        while (dict.ContainsKey($"{rawKey} #{n}")) n++;
        return $"{rawKey} #{n}";
    }
}

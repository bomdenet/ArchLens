using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal sealed record BatchCommandInspection(
    bool IncludeMethods,
    bool IncludeAnalyzers,
    bool ScanTestRefs,
    bool NeedsAutoRules,
    int? ErrorExit);

internal static class BatchCommandInspector
{
    public static BatchCommandInspection Inspect(CliContext ctx, List<string> subCommands, string extractorName)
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
            if (!IsSupportedBatchSubCommand(subCmd))
            {
                Console.Error.WriteLine($"Error: Unsupported batch subcommand '{parts[0]}'. Supported batch subcommands: overview, hotspots, check, dead-code, di, graph.");
                return new BatchCommandInspection(false, false, false, false, 2);
            }

            if (subCmd == "di" && extractorName == "IL")
            {
                Console.Error.WriteLine("Error: 'batch' subcommand 'di' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.");
                return new BatchCommandInspection(false, false, false, false, 2);
            }

            if (subCmd == "dead-code" && !req.IncludeTests) scanTestRefs = true;
            InspectSubCommandFlags(ctx, subCmd, parts, ref includeMethods, ref includeAnalyzers, ref scanTestRefs, ref needsAutoRules);
        }

        return new BatchCommandInspection(includeMethods, includeAnalyzers, scanTestRefs, needsAutoRules, null);
    }

    private static bool IsSupportedBatchSubCommand(string subCmd) =>
        subCmd is "overview" or "hotspots" or "check" or "dead-code" or "di" or "graph";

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
            if (RequestsMethods(parts, i)) includeMethods = true;
            if (p.Equals("--include-analyzers", StringComparison.OrdinalIgnoreCase)) includeAnalyzers = true;
            if (IsPresetOrRulesFlag(p)) hasSubPresetOrRules = true;
        }

        if (subCmd == "check")
        {
            if (!hasSubPresetOrRules) needsAutoRules = true;
            InspectSubCheckRulesFile(ctx, parts, ref includeMethods, ref scanTestRefs);
        }
    }

    private static bool RequestsMethods(string[] parts, int i)
    {
        var p = parts[i];
        if (p.Equals("--include-methods", StringComparison.OrdinalIgnoreCase) ||
            p.Equals("--scope=method", StringComparison.OrdinalIgnoreCase))
            return true;
        return p.Equals("--scope", StringComparison.OrdinalIgnoreCase) &&
               i + 1 < parts.Length &&
               parts[i + 1].Trim().Equals("method", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPresetOrRulesFlag(string p) =>
        p.Equals("--preset", StringComparison.OrdinalIgnoreCase) ||
        p.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase) ||
        p.Equals("--rules", StringComparison.OrdinalIgnoreCase) ||
        p.StartsWith("--rules=", StringComparison.OrdinalIgnoreCase);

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
        catch (Exception ex)
        {
            // Let subcommand execution surface the exact YAML error cleanly.
            ArchLensDiagnostics.Report("cli", $"Failed to inspect subcommand rules file '{rulesPath}'.", ex);
        }
    }
}

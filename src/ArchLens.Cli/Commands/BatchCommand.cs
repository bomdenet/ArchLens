using System.Text;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class BatchCommand
{
    private static readonly HashSet<string> SubBoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "summary-only", "fail-on-warning", "fail-on-captive", "include-degraded", "include-methods",
        "include-analyzers", "only-captive", "only-unregistered", "include-registrations",
        "no-public-api-entry-points", "include-test-only", "same-project-only"
    };

    private static readonly HashSet<string> SubValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "by", "top", "scope", "filter", "preset", "rules", "root-namespace", "profile",
        "max-nodes", "lifetime", "project", "service-type", "public-api-entry-points"
    };

    private static readonly HashSet<string> TopLevelOnlyFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "include-tests", "include-generated", "elevate-warnings", "backend", "tfm",
        "target-framework", "no-cache", "refresh", "categories", "analyzer-categories"
    };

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

        var (subCommands, readErrExit) = LoadBatchSubCommands(req.Options);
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

    private static (List<string>? SubCommands, int? ErrorExit) LoadBatchSubCommands(Dictionary<string, string> options)
    {
        string rawBatch;
        if (options.TryGetValue("commands", out var cmdInline))
        {
            rawBatch = cmdInline;
        }
        else
        {
            var batchFilePath = Path.GetFullPath(options["file"]);
            if (!File.Exists(batchFilePath))
            {
                Console.Error.WriteLine($"Error: Batch commands file not found: '{batchFilePath}'.");
                return (null, 2);
            }
            rawBatch = File.ReadAllText(batchFilePath);
        }

        var subCommands = SplitBatchCommands(rawBatch);
        if (subCommands.Count == 0)
        {
            Console.Error.WriteLine("Error: Batch '--commands' / '--file' contains no subcommands to execute.");
            return (null, 2);
        }

        return (subCommands, null);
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
            var parts = SplitBatchArgs(sub);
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

            if (subCmd == "dead-code" && !req.IncludeTests)
            {
                scanTestRefs = true;
            }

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
            {
                includeMethods = true;
            }
            if (p.Equals("--include-analyzers", StringComparison.OrdinalIgnoreCase))
            {
                includeAnalyzers = true;
            }
            if (p.Equals("--preset", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("--rules", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("--rules=", StringComparison.OrdinalIgnoreCase))
            {
                hasSubPresetOrRules = true;
            }
        }

        if (subCmd == "check")
        {
            if (!hasSubPresetOrRules)
            {
                needsAutoRules = true;
            }
            InspectSubCheckRulesFile(ctx, parts, ref includeMethods, ref scanTestRefs);
        }
    }

    private static void InspectSubCheckRulesFile(
        CliContext ctx,
        string[] parts,
        ref bool includeMethods,
        ref bool scanTestRefs)
    {
        var rulesPath = ExtractFlagValue(parts, "rules");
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

    private static string? ExtractFlagValue(string[] parts, string flagName)
    {
        var prefix = $"--{flagName}=";
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return parts[i][prefix.Length..];
            }
            if (parts[i].Equals($"--{flagName}", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
            {
                return parts[i + 1];
            }
        }
        return null;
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
            var parts = SplitBatchArgs(sub);
            if (parts.Length == 0) continue;
            var subCmd = parts[0].ToLowerInvariant();
            var resultKey = AllocateBatchKey(batchResults, sub);
            try
            {
                var subOpts = ParseSubOptions(subCmd, parts);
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

        foreach (var err in batchErrors)
        {
            Console.Error.WriteLine($"Error: {err}");
        }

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

    private static Dictionary<string, string> ParseSubOptions(string subCmd, string[] parts)
    {
        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < parts.Length; i++)
        {
            var tok = parts[i];
            if (!tok.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{tok}' in batch subcommand '{subCmd}'.");
            }

            var rawOpt = tok[2..];
            var eqIdx = rawOpt.IndexOf('=');
            var key = eqIdx > 0 ? rawOpt[..eqIdx] : rawOpt;
            var inlineVal = eqIdx > 0 ? rawOpt[(eqIdx + 1)..] : null;

            if (SubBoolFlags.Contains(key))
            {
                if (inlineVal is not null && !inlineVal.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException($"Option '--{key}' in batch subcommand '{subCmd}' is a boolean flag and does not accept '={inlineVal}'.");
                }
                parsed[key] = "true";
            }
            else if (SubValueFlags.Contains(key))
            {
                if (parsed.ContainsKey(key))
                {
                    var dupHint = key.Equals("preset", StringComparison.OrdinalIgnoreCase)
                        ? " Pass multiple presets as a comma-separated list (e.g. '--preset clean-architecture,ddd')."
                        : string.Empty;
                    throw new ArgumentException($"Option '--{key}' was specified more than once in batch subcommand '{subCmd}'.{dupHint}");
                }
                if (inlineVal is not null)
                {
                    parsed[key] = inlineVal;
                    continue;
                }
                if (i + 1 >= parts.Length || (parts[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                    parts[i + 1].Length > 2 && !parts[i + 1].Any(char.IsWhiteSpace)))
                {
                    throw new ArgumentException($"Option '--{key}' in batch subcommand '{subCmd}' requires a value.");
                }
                parsed[key] = parts[++i];
            }
            else if (TopLevelOnlyFlags.Contains(key))
            {
                throw new ArgumentException($"Option '{tok}' is a workspace-level extraction flag and must be passed to 'archlens batch' directly (outside --commands), because batch loads the workspace once.");
            }
            else
            {
                throw new ArgumentException($"Unknown option '{tok}' in batch subcommand '{subCmd}'.");
            }
        }

        CliOptionsValidator.Validate(subCmd, parsed);
        return parsed;
    }

    internal static List<string> SplitBatchCommands(string input)
    {
        var commands = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value) quote = null;
                current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
                current.Append(ch);
            }
            else if (ch is ';' or '\r' or '\n')
            {
                var item = current.ToString().Trim();
                if (item.Length > 0) commands.Add(item);
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        if (quote.HasValue)
        {
            throw new ArgumentException($"Unterminated quote ({quote.Value}) in batch command input.");
        }
        var last = current.ToString().Trim();
        if (last.Length > 0) commands.Add(last);
        return commands;
    }

    internal static string[] SplitBatchArgs(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value) quote = null;
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (quote.HasValue)
        {
            throw new ArgumentException($"Unterminated quote ({quote.Value}) in batch subcommand '{input}'.");
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return [.. tokens];
    }
}

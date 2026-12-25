using ArchLens.Analysis;
using ArchLens.Application;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;

namespace ArchLens.Cli;

internal sealed record ResolvedBaseline(
    ArchitectureSnapshot Snapshot,
    string SourceLabel,
    string? FilePath);

internal static class BaselineResolver
{
    public static async Task<(ResolvedBaseline? Baseline, int? ErrorExit)> ResolveAsync(
        CliContext ctx,
        bool includeMethods,
        bool scanTestRefs,
        string? currentRuleFingerprint)
    {
        var req = ctx.Request;

        if (req.Options.TryGetValue("git-ref", out var gitRef))
        {
            var baselineOpts = ctx.BuildExtractionOptions(
                includeMethodsOverride: includeMethods,
                includeAnalyzersOverride: false,
                scanTestReferences: scanTestRefs);
            var (snap, resolvedSha) = await GitWorktreeBaselineExtractor.ExtractAsync(
                req.TargetPath, gitRef, baselineOpts, ctx.PersistentCache,
                workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
            if (!string.Equals(snap.RuleConfigurationFingerprint, currentRuleFingerprint, StringComparison.Ordinal))
            {
                var gitRuleFp = await TryResolveGitRefRuleFingerprintAsync(
                    req.TargetPath, resolvedSha, ctx.YamlProvider,
                    req.Options.GetValueOrDefault("root-namespace"), currentRuleFingerprint);
                if (gitRuleFp is not null)
                {
                    snap = snap with { RuleConfigurationFingerprint = gitRuleFp };
                }
            }
            var shortSha = resolvedSha.Length >= 8 ? resolvedSha[..8] : resolvedSha;
            return (new ResolvedBaseline(snap, $"git:{gitRef.Trim()} ({shortSha})", null), null);
        }

        var explicitBaseline = CliOptionsParser.GetBaselineOption(req.Options);
        if (explicitBaseline is not null)
        {
            var fullPath = Path.GetFullPath(explicitBaseline.Trim());
            if (Directory.Exists(fullPath))
                return (null, ctx.EmitError("invalid_argument", $"Baseline path '{fullPath}' is a directory. Pass a .archlens-baseline.json file path."));
            if (!File.Exists(fullPath))
                return (null, ctx.EmitError("path_not_found", $"Baseline file not found: '{fullPath}'. Run 'archlens baseline <path>' first or check the '--baseline' path."));
            return (new ResolvedBaseline(BaselineStore.Load(fullPath), $"file:{fullPath}", fullPath), null);
        }

        var discovered = BaselineStore.DiscoverBaselineFile(CliContext.ResolveCliTargetRoot(req.TargetPath))
            ?? BaselineStore.DiscoverBaselineFile(req.TargetPath);
        if (!string.IsNullOrWhiteSpace(discovered) && File.Exists(discovered))
        {
            var fullDiscovered = Path.GetFullPath(discovered);
            return (new ResolvedBaseline(BaselineStore.Load(fullDiscovered), $"file:{fullDiscovered}", fullDiscovered), null);
        }

        var lookupOpts = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            includeAnalyzersOverride: false,
            scanTestReferences: scanTestRefs);
        if (TryLoadSqliteBaseline(ctx, req.TargetPath, lookupOpts, out var sqliteBaseline))
        {
            return (sqliteBaseline, null);
        }

        var missingMsg = $"No baseline found (checked '{BaselineStore.DefaultFileName}' and local SQLite baseline cache). Run 'archlens baseline <path>' first, pass '--baseline <file>', or use '--git-ref <ref>'.";
        return (null, ctx.EmitError("path_not_found", missingMsg));
    }

    public static (string? Fingerprint, bool RequiresMethods) ResolveBaselineRuleFingerprint(
        CliContext ctx,
        Dictionary<string, string> options,
        string targetPath)
    {
        var rootNsOpt = options.GetValueOrDefault("root-namespace");
        List<string>? presetTokens = null;
        if (options.TryGetValue("preset", out var rawPreset))
        {
            presetTokens = rawPreset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (presetTokens.Count == 0)
                throw new ArgumentException($"Option '--preset' cannot be empty. Available presets: {string.Join(", ", ArchitecturePresets.All.Select(x => x.Id))}.");
            foreach (var p in presetTokens)
            {
                if (!ArchitecturePresets.TryResolvePresetId(p, out _))
                    throw new ArgumentException($"Unknown preset '{p}'. Available presets: {string.Join(", ", ArchitecturePresets.All.Select(x => x.Id))}.");
            }
        }

        if (options.TryGetValue("rules", out var explicitRules))
        {
            var fullRules = CliRuleLoader.ValidateRulesFilePath(ctx.YamlProvider, explicitRules);
            var rules = ctx.YamlProvider.LoadRules(
                fullRules, rootNsOpt, presetTokens, out var yamlRootNs, out var fileFp, out var mergedPresets);
            var effRootNs = !string.IsNullOrWhiteSpace(rootNsOpt) ? rootNsOpt : yamlRootNs;
            return (RuleFingerprintService.ComputeConfigurationFingerprint(fileFp, mergedPresets, effRootNs), CliRuleLoader.HasMethodScopedRule(rules));
        }

        if (presetTokens is { Count: > 0 })
        {
            var fp = RuleFingerprintService.ComputeConfigurationFingerprint(null, presetTokens, rootNsOpt);
            var rules = presetTokens.SelectMany(p => ArchitecturePresets.CreateRules(p, rootNsOpt)).ToList();
            return (fp, CliRuleLoader.HasMethodScopedRule(rules));
        }

        var discovered = YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(targetPath))
            ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
        if (discovered is null)
        {
            return (RuleFingerprintService.ComputeConfigurationFingerprint(null, null, rootNsOpt), false);
        }

        if (ctx.YamlProvider.CanLoad(discovered))
        {
            try
            {
                var rules = ctx.YamlProvider.LoadRules(
                    discovered, rootNsOpt, null, out var yamlRootNs, out var fileFp, out var mergedPresets);
                var effRootNs = !string.IsNullOrWhiteSpace(rootNsOpt) ? rootNsOpt : yamlRootNs;
                return (RuleFingerprintService.ComputeConfigurationFingerprint(fileFp, mergedPresets, effRootNs), CliRuleLoader.HasMethodScopedRule(rules));
            }
            catch (Exception ex)
            {
                // Keep baseline capture resilient even if an unrelated config YAML is incomplete.
                ArchLensDiagnostics.Report("cli", $"Failed to compute rule fingerprint from discovered config '{discovered}'.", ex);
            }
        }

        return (null, false);
    }

    public static Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        IConfigurableRuleSetProvider yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default) =>
        RuleFingerprintService.TryResolveGitRefRuleFingerprintAsync(
            targetPath,
            resolvedSha,
            yamlProvider,
            rootNamespaceOverride,
            currentRuleFingerprint,
            cancellationToken,
            CliContext.ResolveCliTargetRoot);

    private static bool TryLoadSqliteBaseline(
        CliContext ctx,
        string targetPath,
        ExtractionOptions lookupOpts,
        out ResolvedBaseline? baseline)
    {
        baseline = null;
        if (ctx.PersistentCache is null) return false;

        if (ctx.SessionManager.TryGetPersistentBaseline(targetPath, lookupOpts, out var snap, out var savedAt, out var gitHead) &&
            snap is not null)
        {
            baseline = new ResolvedBaseline(snap, FormatSqliteBaselineSource(savedAt, gitHead), null);
            return true;
        }

        if (lookupOpts.ScanTestReferences || !lookupOpts.IncludeMethods)
        {
            var altOpts = lookupOpts with { IncludeMethods = !lookupOpts.IncludeMethods, ScanTestReferences = false };
            if (ctx.SessionManager.TryGetPersistentBaseline(targetPath, altOpts, out snap, out savedAt, out gitHead) &&
                snap is not null)
            {
                baseline = new ResolvedBaseline(snap, FormatSqliteBaselineSource(savedAt, gitHead), null);
                return true;
            }
        }

        return false;
    }

    private static string FormatSqliteBaselineSource(string? savedAt, string? gitHead)
    {
        var headPart = !string.IsNullOrWhiteSpace(gitHead) ? $"git:{gitHead[..Math.Min(8, gitHead.Length)]}" : null;
        var timePart = !string.IsNullOrWhiteSpace(savedAt) ? $"saved {savedAt}" : null;
        var details = string.Join(", ", new[] { headPart, timePart }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(details) ? "sqlite-baseline" : $"sqlite-baseline ({details})";
    }
}

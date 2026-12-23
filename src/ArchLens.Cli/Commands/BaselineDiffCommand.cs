using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal static class BaselineDiffCommand
{
    public static async Task<int> RunBaselineAsync(CliContext ctx)
    {
        var req = ctx.Request;
        var (fingerprint, ruleRequiresMethods) = BaselineResolver.ResolveBaselineRuleFingerprint(ctx, req.Options, req.TargetPath);
        var includeMethods = req.IncludeMethods || ruleRequiresMethods;
        var extractionOptions = ctx.BuildExtractionOptions(includeMethodsOverride: includeMethods);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return gateExit.Value;

        var degradedExit = ctx.CheckDegradedGate(snapshot.Graph.LoadStatus, req.IncludeDegraded, "baseline capture");
        if (degradedExit.HasValue) return degradedExit.Value;

        var savePath = !string.IsNullOrWhiteSpace(req.OutputFile)
            ? CliContext.ResolveOutputFilePath(req.OutputFile, BaselineStore.DefaultFileName)
            : Path.Combine(snapshot.Graph.RootPath, BaselineStore.DefaultFileName);

        var snapshotToSave = snapshot with { RuleConfigurationFingerprint = fingerprint };
        BaselineStore.Save(savePath, snapshotToSave);

        var sqliteSaved = false;
        if (ctx.PersistentCache is not null)
        {
            var gitHead = GitWorktreeBaselineExtractor.TryGetGitHeadSha(req.TargetPath);
            ctx.SessionManager.SavePersistentBaseline(req.TargetPath, snapshotToSave, extractionOptions, gitHead);
            sqliteSaved = true;
        }

        if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(new
            {
                status = "baseline_saved",
                baselineFile = savePath,
                sqliteBaselineSaved = sqliteSaved,
                snapshotId = snapshot.SnapshotId,
                capturedAt = snapshot.CapturedAt,
                typeCount = snapshot.Graph.GetNodes(NodeKind.Type).Count(),
                edgeCount = snapshot.Graph.Edges.Count,
                loadStatus = snapshot.Graph.LoadStatus is { } blLs && (blLs.Degraded || blLs.Approximate) ? blLs : null
            }, ctx.JsonOpts), null);
        }
        else
        {
            Console.WriteLine($"Saved baseline '{snapshot.SnapshotId}' to {savePath} ({snapshot.Graph.GetNodes(NodeKind.Type).Count()} types, {snapshot.Graph.Edges.Count} edges).");
            if (snapshot.Graph.LoadStatus is { } blLs && (blLs.Degraded || blLs.Approximate))
            {
                CliFormatting.WriteLoadStatusTextNotice(Console.Out, blLs);
            }
        }
        return 0;
    }

    public static async Task<int> RunDiffAsync(CliContext ctx)
    {
        var req = ctx.Request;
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return pluginDirExit;

        var preloaded = CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath);
        var includeMethods = req.IncludeMethods || preloaded.RequiresMethods;
        var scanTestRefs = preloaded.HasDeadCodeRule && !req.IncludeTests;

        var (resolvedBaseline, baselineErrExit) = await BaselineResolver.ResolveAsync(
            ctx, includeMethods, scanTestRefs, preloaded.ConfigurationFingerprint);
        if (baselineErrExit.HasValue) return baselineErrExit.Value;

        var baseline = resolvedBaseline!.Snapshot;
        if (baseline.Graph.MethodsIncluded) includeMethods = true;

        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return gateExit.Value;

        using var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
        if (pluginErrExit.HasValue) return pluginErrExit.Value;

        if (baseline.Graph.LoadStatus is { Degraded: true } degBase && !req.IncludeDegraded)
        {
            var degradedNames = degBase.DegradedProjects is { Count: > 0 }
                ? $"; degraded: {string.Join(", ", degBase.DegradedProjects)}"
                : string.Empty;
            var msg = $"Refusing to diff against degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly{degradedNames}). Re-capture baseline from a healthy workspace or pass --include-degraded.";
            return ctx.EmitError("degraded_workspace", msg, degBase.Note, degBase);
        }

        var curDegradedExit = ctx.CheckDegradedGate(snapshot.Graph.LoadStatus, req.IncludeDegraded, "diff");
        if (curDegradedExit.HasValue) return curDegradedExit.Value;

        var scopeWarning = BaselineStore.GetScopeMismatchWarning(baseline, snapshot);
        var diffRules = CliRuleLoader.CombineAndValidate(preloaded.Rules, plugins.Rules);
        var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;
        var usesDefaultCycleDiff = !diffRules.OfType<NoCyclesRule>().Any();

        var diff = ctx.Analyzer.DiffSnapshots(
            baseline,
            snapshot with { RuleConfigurationFingerprint = preloaded.ConfigurationFingerprint },
            diffRules,
            plugins.MetricCalculators,
            extraDetectors,
            excludeDegradedProjects: !req.IncludeDegraded,
            rootNamespace: preloaded.EffectiveRootNamespace,
            baselineSource: resolvedBaseline.SourceLabel);
        var diffWorkspaceWarnings = CliFormatting.CollectWorkspaceSelectionWarnings(snapshot.Graph);

        if (req.SarifOutput)
        {
            DiffOutputWriter.WriteSarif(ctx, baseline, snapshot, diff, usesDefaultCycleDiff, scopeWarning, diffWorkspaceWarnings);
        }
        else if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(new
            {
                targetPath = snapshot.TargetPath,
                baselinePath = resolvedBaseline.FilePath,
                baselineSource = resolvedBaseline.SourceLabel,
                rulesSource = preloaded.Source,
                warning = scopeWarning,
                warnings = diffWorkspaceWarnings.Count > 0 ? diffWorkspaceWarnings : null,
                loadStatus = snapshot.Graph.LoadStatus is { } diffLs && (diffLs.Degraded || diffLs.Approximate) ? diffLs : null,
                diff
            }, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => DiffOutputWriter.RenderText(w, snapshot, diff, scopeWarning, diffWorkspaceWarnings), req.OutputFile);
        }

        if (diff.VacuousConfiguration || diff.ConfigurationError)
        {
            if (!string.IsNullOrWhiteSpace(diff.Note)) Console.Error.WriteLine($"Error: {diff.Note}");
            return 2;
        }

        var hasNewErrors = diff.NewViolations.Any(v => v.Severity == RuleSeverity.Error) ||
                           (usesDefaultCycleDiff && diff.AddedCycles.Count > 0);
        var hasNewWarningsOrErrors = hasNewErrors || diff.NewViolations.Any(v => v.Severity == RuleSeverity.Warning);
        return (req.Options.ContainsKey("fail-on-new-errors") && hasNewErrors) ||
               (req.Options.ContainsKey("fail-on-new-warnings") && hasNewWarningsOrErrors) ? 1 : 0;
    }

    internal static Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        YamlRuleSetProvider yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null) =>
        BaselineResolver.TryResolveGitRefRuleFingerprintAsync(
            targetPath, resolvedSha, yamlProvider, rootNamespaceOverride, currentRuleFingerprint);
}

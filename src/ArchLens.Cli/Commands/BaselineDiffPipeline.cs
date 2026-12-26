using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal sealed record BaselineDiffLoadedState(
    ResolvedBaseline ResolvedBaseline,
    ArchitectureSnapshot Snapshot,
    LoadedRuleBundle PreloadedRules,
    LoadedPlugins Plugins);

internal sealed record BaselineDiffOutcome(
    ArchitectureSnapshot Baseline,
    ArchitectureSnapshot Snapshot,
    string? BaselineFilePath,
    string BaselineSourceLabel,
    string RulesSource,
    SnapshotDiffResult Diff,
    bool UsesDefaultCycleDiff,
    string? ScopeWarning,
    List<string> WorkspaceWarnings);

internal static class BaselineDiffLoader
{
    public static async Task<(BaselineDiffLoadedState? State, int? ErrorExit)> LoadAsync(CliContext ctx)
    {
        if (!ctx.TryValidatePluginsDirectory(out var pluginDirExit)) return (null, pluginDirExit);

        var req = ctx.Request;
        var preloaded = CliRuleLoader.LoadRules(ctx.YamlProvider, req.Options, req.TargetPath);
        var includeMethods = req.IncludeMethods || preloaded.RequiresMethods;
        var scanTestRefs = preloaded.HasDeadCodeRule && !req.IncludeTests;

        var (resolvedBaseline, baselineErrExit) = await BaselineResolver.ResolveAsync(
            ctx, includeMethods, scanTestRefs, preloaded.ConfigurationFingerprint);
        if (baselineErrExit.HasValue) return (null, baselineErrExit.Value);

        var baseline = resolvedBaseline!.Snapshot;
        if (baseline.Graph.MethodsIncluded) includeMethods = true;

        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return (null, gateExit.Value);

        var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        try
        {
            var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
            if (pluginErrExit.HasValue)
            {
                plugins.Dispose();
                return (null, pluginErrExit.Value);
            }

            var degradedBaselineExit = CheckDegradedBaseline(ctx, req, baseline);
            if (degradedBaselineExit.HasValue)
            {
                plugins.Dispose();
                return (null, degradedBaselineExit.Value);
            }

            var currentDegradedExit = ctx.CheckDegradedGate(snapshot.Graph.LoadStatus, req.IncludeDegraded, "diff");
            if (currentDegradedExit.HasValue)
            {
                plugins.Dispose();
                return (null, currentDegradedExit.Value);
            }

            return (new BaselineDiffLoadedState(resolvedBaseline, snapshot, preloaded, plugins), null);
        }
        catch
        {
            plugins.Dispose();
            throw;
        }
    }

    private static int? CheckDegradedBaseline(CliContext ctx, CliCommandRequest req, ArchitectureSnapshot baseline)
    {
        if (baseline.Graph.LoadStatus is { Degraded: true } degBase && !req.IncludeDegraded)
        {
            var degradedNames = degBase.DegradedProjects is { Count: > 0 }
                ? $"; degraded: {string.Join(", ", degBase.DegradedProjects)}"
                : string.Empty;
            var msg = $"Refusing to diff against degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly{degradedNames}). Re-capture baseline from a healthy workspace or pass --include-degraded.";
            return ctx.EmitError("degraded_workspace", msg, degBase.Note, degBase);
        }
        return null;
    }
}

internal static class BaselineDiffAnalyzer
{
    public static BaselineDiffOutcome Analyze(CliContext ctx, BaselineDiffLoadedState state)
    {
        var req = ctx.Request;
        var scopeWarning = BaselineStore.GetScopeMismatchWarning(state.ResolvedBaseline.Snapshot, state.Snapshot);
        var diffRules = CliRuleLoader.CombineAndValidate(state.PreloadedRules.Rules, state.Plugins.Rules);
        var extraDetectors = state.Plugins.EntryPointDetectors.Count > 0 ? state.Plugins.EntryPointDetectors : null;
        var usesDefaultCycleDiff = !diffRules.OfType<NoCyclesRule>().Any();

        var diff = ctx.Analyzer.DiffSnapshots(
            state.ResolvedBaseline.Snapshot,
            state.Snapshot with { RuleConfigurationFingerprint = state.PreloadedRules.ConfigurationFingerprint },
            diffRules,
            state.Plugins.MetricCalculators,
            extraDetectors,
            excludeDegradedProjects: !req.IncludeDegraded,
            rootNamespace: state.PreloadedRules.EffectiveRootNamespace,
            baselineSource: state.ResolvedBaseline.SourceLabel);
        var workspaceWarnings = CliFormatting.CollectWorkspaceSelectionWarnings(state.Snapshot.Graph);

        return new BaselineDiffOutcome(
            Baseline: state.ResolvedBaseline.Snapshot,
            Snapshot: state.Snapshot,
            BaselineFilePath: state.ResolvedBaseline.FilePath,
            BaselineSourceLabel: state.ResolvedBaseline.SourceLabel,
            RulesSource: state.PreloadedRules.Source,
            Diff: diff,
            UsesDefaultCycleDiff: usesDefaultCycleDiff,
            ScopeWarning: scopeWarning,
            WorkspaceWarnings: workspaceWarnings);
    }
}

internal static class BaselineDiffPresenter
{
    public static int Present(CliContext ctx, BaselineDiffOutcome outcome)
    {
        WriteOutput(ctx, outcome);
        return ResolveExitCode(ctx.Request, outcome);
    }

    private static void WriteOutput(CliContext ctx, BaselineDiffOutcome outcome)
    {
        var req = ctx.Request;
        if (req.SarifOutput)
        {
            DiffOutputWriter.WriteSarif(
                ctx,
                outcome.Baseline,
                outcome.Snapshot,
                outcome.Diff,
                outcome.UsesDefaultCycleDiff,
                outcome.ScopeWarning,
                outcome.WorkspaceWarnings);
        }
        else if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(new
            {
                targetPath = outcome.Snapshot.TargetPath,
                baselinePath = outcome.BaselineFilePath,
                baselineSource = outcome.BaselineSourceLabel,
                rulesSource = outcome.RulesSource,
                warning = outcome.ScopeWarning,
                warnings = outcome.WorkspaceWarnings.Count > 0 ? outcome.WorkspaceWarnings : null,
                loadStatus = outcome.Snapshot.Graph.LoadStatus is { } diffLs && (diffLs.Degraded || diffLs.Approximate) ? diffLs : null,
                diff = outcome.Diff
            }, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(
                w => DiffOutputWriter.RenderText(w, outcome.Snapshot, outcome.Diff, outcome.ScopeWarning, outcome.WorkspaceWarnings),
                req.OutputFile);
        }
    }

    private static int ResolveExitCode(CliCommandRequest req, BaselineDiffOutcome outcome)
    {
        var diff = outcome.Diff;
        if (diff.VacuousConfiguration || diff.ConfigurationError)
        {
            if (!string.IsNullOrWhiteSpace(diff.Note)) Console.Error.WriteLine($"Error: {diff.Note}");
            return 2;
        }

        var hasNewErrors = diff.NewViolations.Any(v => v.Severity == RuleSeverity.Error) ||
                           (outcome.UsesDefaultCycleDiff && diff.AddedCycles.Count > 0);
        var hasNewWarningsOrErrors = hasNewErrors || diff.NewViolations.Any(v => v.Severity == RuleSeverity.Warning);
        var hasBreakingChanges = diff.BreakingChanges is { Count: > 0 };
        return (req.Options.ContainsKey("fail-on-new-errors") && hasNewErrors) ||
               (req.Options.ContainsKey("fail-on-new-warnings") && hasNewWarningsOrErrors) ||
               (req.Options.ContainsKey("fail-on-breaking") && hasBreakingChanges) ? 1 : 0;
    }
}

internal static class BaselineDiffRunner
{
    public static async Task<int> RunAsync(CliContext ctx)
    {
        var (state, errorExit) = await BaselineDiffLoader.LoadAsync(ctx);
        if (errorExit.HasValue) return errorExit.Value;

        try
        {
            var outcome = BaselineDiffAnalyzer.Analyze(ctx, state!);
            return BaselineDiffPresenter.Present(ctx, outcome);
        }
        finally
        {
            state!.Plugins.Dispose();
        }
    }
}

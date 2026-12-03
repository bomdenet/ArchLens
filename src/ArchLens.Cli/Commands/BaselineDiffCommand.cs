using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal sealed record ResolvedBaseline(
    ArchitectureSnapshot Snapshot,
    string SourceLabel,
    string? FilePath);

internal static class BaselineDiffCommand
{
    public static async Task<int> RunBaselineAsync(CliContext ctx)
    {
        var req = ctx.Request;
        var (fingerprint, ruleRequiresMethods) = ResolveBaselineRuleFingerprint(ctx, req.Options, req.TargetPath);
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

        var (resolvedBaseline, baselineErrExit) = await ResolveBaselineAsync(
            ctx, includeMethods, scanTestRefs, preloaded.ConfigurationFingerprint);
        if (baselineErrExit.HasValue) return baselineErrExit.Value;

        var baseline = resolvedBaseline!.Snapshot;
        if (baseline.Graph.MethodsIncluded)
        {
            includeMethods = true;
        }

        var extractionOptions = ctx.BuildExtractionOptions(
            includeMethodsOverride: includeMethods,
            scanTestReferences: scanTestRefs);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return gateExit.Value;

        using var plugins = ctx.LoadPlugins(snapshot.Graph.RootPath, commandUsesPlugins: true);
        var pluginErrExit = ctx.CheckPluginLoadErrors(plugins, failOnError: true);
        if (pluginErrExit.HasValue) return pluginErrExit.Value;

        // Gate degraded baseline or current workspace BEFORE printing misleading diff deltas.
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
            WriteSarifDiffOutput(ctx, baseline, snapshot, diff, usesDefaultCycleDiff, scopeWarning, diffWorkspaceWarnings);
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
            ctx.WriteTextOutput(w => RenderDiffText(w, snapshot, diff, scopeWarning, diffWorkspaceWarnings), req.OutputFile);
        }

        if (diff.VacuousConfiguration || diff.ConfigurationError)
        {
            if (!string.IsNullOrWhiteSpace(diff.Note))
            {
                Console.Error.WriteLine($"Error: {diff.Note}");
            }
            return 2;
        }

        var hasNewErrors = diff.NewViolations.Any(v => v.Severity == RuleSeverity.Error) ||
                           (usesDefaultCycleDiff && diff.AddedCycles.Count > 0);
        var hasNewWarningsOrErrors = hasNewErrors || diff.NewViolations.Any(v => v.Severity == RuleSeverity.Warning);
        return (req.Options.ContainsKey("fail-on-new-errors") && hasNewErrors) ||
               (req.Options.ContainsKey("fail-on-new-warnings") && hasNewWarningsOrErrors) ? 1 : 0;
    }

    private static async Task<(ResolvedBaseline? Baseline, int? ErrorExit)> ResolveBaselineAsync(
        CliContext ctx,
        bool includeMethods,
        bool scanTestRefs,
        string? currentRuleFingerprint)
    {
        var req = ctx.Request;

        // 1. --git-ref <ref>: zero-setup detached worktree diff
        if (req.Options.TryGetValue("git-ref", out var gitRef))
        {
            var baselineOpts = ctx.BuildExtractionOptions(
                includeMethodsOverride: includeMethods,
                includeAnalyzersOverride: false,
                scanTestReferences: scanTestRefs);
            var (snap, resolvedSha) = await GitWorktreeBaselineExtractor.ExtractAsync(
                req.TargetPath, gitRef, baselineOpts, ctx.PersistentCache);
            if (!string.Equals(snap.RuleConfigurationFingerprint, currentRuleFingerprint, StringComparison.Ordinal))
            {
                var gitRuleFp = await TryResolveGitRefRuleFingerprintAsync(
                    req.TargetPath,
                    resolvedSha,
                    ctx.YamlProvider,
                    req.Options.GetValueOrDefault("root-namespace"),
                    currentRuleFingerprint);
                if (gitRuleFp is not null)
                {
                    snap = snap with { RuleConfigurationFingerprint = gitRuleFp };
                }
            }
            var shortSha = resolvedSha.Length >= 8 ? resolvedSha[..8] : resolvedSha;
            return (new ResolvedBaseline(snap, $"git:{gitRef.Trim()} ({shortSha})", null), null);
        }

        // 2. Explicit --baseline / --baseline-file
        var explicitBaseline = CliOptionsParser.GetBaselineOption(req.Options);
        if (explicitBaseline is not null)
        {
            var fullPath = Path.GetFullPath(explicitBaseline.Trim());
            if (Directory.Exists(fullPath))
            {
                return (null, ctx.EmitError("invalid_argument", $"Baseline path '{fullPath}' is a directory. Pass a .archlens-baseline.json file path."));
            }
            if (!File.Exists(fullPath))
            {
                return (null, ctx.EmitError("path_not_found", $"Baseline file not found: '{fullPath}'. Run 'archlens baseline <path>' first or check the '--baseline' path."));
            }
            return (new ResolvedBaseline(BaselineStore.Load(fullPath), $"file:{fullPath}", fullPath), null);
        }

        // 3. Auto-discovered .archlens-baseline.json on disk
        var discovered = BaselineStore.DiscoverBaselineFile(CliContext.ResolveCliTargetRoot(req.TargetPath))
            ?? BaselineStore.DiscoverBaselineFile(req.TargetPath);
        if (!string.IsNullOrWhiteSpace(discovered) && File.Exists(discovered))
        {
            var fullDiscovered = Path.GetFullPath(discovered);
            return (new ResolvedBaseline(BaselineStore.Load(fullDiscovered), $"file:{fullDiscovered}", fullDiscovered), null);
        }

        // 4. Persisted local SQLite baseline fallback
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

        // Also probe the alternate includeMethods/scanTestReferences baseline key if the exact key wasn't saved.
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
        var headPart = !string.IsNullOrWhiteSpace(gitHead)
            ? $"git:{gitHead[..Math.Min(8, gitHead.Length)]}"
            : null;
        var timePart = !string.IsNullOrWhiteSpace(savedAt) ? $"saved {savedAt}" : null;
        var details = string.Join(", ", new[] { headPart, timePart }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(details) ? "sqlite-baseline" : $"sqlite-baseline ({details})";
    }

    private static (string? Fingerprint, bool RequiresMethods) ResolveBaselineRuleFingerprint(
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
            {
                throw new ArgumentException($"Option '--preset' cannot be empty. Available presets: {string.Join(", ", ArchitecturePresets.All.Select(x => x.Id))}.");
            }
            foreach (var p in presetTokens)
            {
                if (!ArchitecturePresets.TryResolvePresetId(p, out _))
                {
                    throw new ArgumentException($"Unknown preset '{p}'. Available presets: {string.Join(", ", ArchitecturePresets.All.Select(x => x.Id))}.");
                }
            }
        }

        if (options.TryGetValue("rules", out var explicitRules))
        {
            var fullRules = CliRuleLoader.ValidateRulesFilePath(ctx.YamlProvider, explicitRules);
            var rules = ctx.YamlProvider.LoadRules(
                fullRules, rootNsOpt, presetTokens,
                out var yamlRootNs, out var fileFp, out var mergedPresets);
            var effRootNs = !string.IsNullOrWhiteSpace(rootNsOpt) ? rootNsOpt : yamlRootNs;
            var fp = YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, mergedPresets, effRootNs);
            return (fp, CliRuleLoader.HasMethodScopedRule(rules));
        }

        if (presetTokens is { Count: > 0 })
        {
            var fp = YamlRuleSetProvider.GetConfigurationFingerprint(null, presetTokens, rootNsOpt);
            var rules = presetTokens.SelectMany(p => ArchitecturePresets.CreateRules(p, rootNsOpt)).ToList();
            return (fp, CliRuleLoader.HasMethodScopedRule(rules));
        }

        var discovered = YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(targetPath))
            ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
        if (discovered is null)
        {
            return (YamlRuleSetProvider.GetConfigurationFingerprint(null, null, rootNsOpt), false);
        }

        if (ctx.YamlProvider.CanLoad(discovered))
        {
            try
            {
                var rules = ctx.YamlProvider.LoadRules(
                    discovered, rootNsOpt, null,
                    out var yamlRootNs, out var fileFp, out var mergedPresets);
                var effRootNs = !string.IsNullOrWhiteSpace(rootNsOpt) ? rootNsOpt : yamlRootNs;
                var fp = YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, mergedPresets, effRootNs);
                return (fp, CliRuleLoader.HasMethodScopedRule(rules));
            }
            catch
            {
                // Keep baseline capture resilient even if an unrelated config YAML is incomplete.
            }
        }

        return (null, false);
    }

    private static void WriteSarifDiffOutput(
        CliContext ctx,
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot snapshot,
        SnapshotDiffResult diff,
        bool usesDefaultCycleDiff,
        string? scopeWarning,
        List<string> workspaceWarnings)
    {
        var sarifViolations = new List<RuleViolation>(diff.NewViolations);
        if (usesDefaultCycleDiff)
        {
            foreach (var c in diff.AddedCycles)
            {
                var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                sarifViolations.Add(new RuleViolation(
                    RuleId: "ARCHLENS-CYCLE-DIFF",
                    RuleName: "New dependency cycle introduced",
                    Severity: RuleSeverity.Error,
                    Message: $"New {c.Scope} cycle detected ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges): {display}",
                    NodeId: c.Nodes.FirstOrDefault(),
                    Location: c.SampleEdges?.FirstOrDefault()?.Location));
            }
        }

        if (!string.IsNullOrWhiteSpace(scopeWarning))
        {
            Console.Error.WriteLine(scopeWarning);
        }

        var sarifWarnings = new List<string>(workspaceWarnings);
        var sarifErrors = new List<string>();
        if (!string.IsNullOrWhiteSpace(scopeWarning))
        {
            sarifWarnings.Add(scopeWarning);
        }

        var configExit2 = diff.VacuousConfiguration || diff.ConfigurationError;
        if (configExit2)
        {
            var cfgMsg = diff.Note;
            if (string.IsNullOrWhiteSpace(cfgMsg))
            {
                var cfgMsgs = diff.NewViolations
                    .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var flag) && flag == "true")
                    .Select(v => v.Message)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                cfgMsg = cfgMsgs.Count > 0 ? string.Join(" ", cfgMsgs) : "Invalid or vacuous rule configuration.";
            }
            sarifErrors.Add(cfgMsg);
        }
        else if (!string.IsNullOrWhiteSpace(diff.Note))
        {
            sarifWarnings.Add(diff.Note);
        }

        if (baseline.Graph.LoadStatus is { Degraded: true } degBase)
        {
            sarifWarnings.Add($"Degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly).");
        }
        if (snapshot.Graph.LoadStatus is { Degraded: true } degCur)
        {
            sarifWarnings.Add(degCur.Note ?? $"Degraded workspace during diff ({degCur.ProjectsLoaded}/{degCur.ProjectsExpected} projects loaded cleanly).");
        }

        ctx.WriteOutput(
            SarifExporter.Export(
                violations: sarifViolations,
                toolWarnings: sarifWarnings.Count > 0 ? sarifWarnings : null,
                toolErrors: sarifErrors.Count > 0 ? sarifErrors : null,
                executionSuccessful: !configExit2,
                rootPath: snapshot.Graph.RootPath),
            ctx.Request.OutputFile);
    }

    private static void RenderDiffText(
        TextWriter w,
        ArchitectureSnapshot snapshot,
        SnapshotDiffResult diff,
        string? scopeWarning,
        List<string> workspaceWarnings)
    {
        w.WriteLine($"Architecture Diff ({diff.BaselineSnapshotId} -> {diff.CurrentSnapshotId}):");
        if (!string.IsNullOrWhiteSpace(diff.BaselineSource))
        {
            w.WriteLine($"  Baseline source: {diff.BaselineSource}");
        }
        foreach (var wsWarn in workspaceWarnings)
        {
            w.WriteLine($"  Warning: {wsWarn}");
        }
        if (snapshot.Graph.LoadStatus is { } diffTextLs && (diffTextLs.Degraded || diffTextLs.Approximate))
        {
            CliFormatting.WriteLoadStatusTextNotice(w, diffTextLs);
        }
        if (!string.IsNullOrWhiteSpace(scopeWarning))
        {
            w.WriteLine($"  {scopeWarning}");
        }
        if (!string.IsNullOrWhiteSpace(diff.Note))
        {
            w.WriteLine($"  Warning: {diff.Note}");
        }

        w.WriteLine($"  Types delta: {FormatDelta(diff.TypeCountDelta)} | Edges delta: {FormatDelta(diff.EdgeCountDelta)} | Cycles delta: {FormatDelta(diff.CycleCountDelta)} | Violations delta: {FormatDelta(diff.ViolationCountDelta)}");

        var metricDeltas = new List<string>(3);
        if (diff.TotalComplexityDelta.HasValue)
        {
            metricDeltas.Add($"Total complexity delta: {FormatDelta(diff.TotalComplexityDelta.Value)}");
        }
        if (diff.TotalCognitiveDelta.HasValue)
        {
            metricDeltas.Add($"Total cognitive delta: {FormatDelta(diff.TotalCognitiveDelta.Value)}");
        }
        if (diff.DeadCodeCountDelta.HasValue)
        {
            metricDeltas.Add($"Dead-code delta: {FormatDelta(diff.DeadCodeCountDelta.Value)}");
        }
        if (metricDeltas.Count > 0)
        {
            w.WriteLine($"  {string.Join(" | ", metricDeltas)}");
        }

        RenderDiffCyclesAndViolations(w, diff);
    }

    private static void RenderDiffCyclesAndViolations(TextWriter w, SnapshotDiffResult diff)
    {
        if (diff.AddedCycles.Count > 0)
        {
            w.WriteLine($"\nAdded Cycles ({diff.AddedCycles.Count}):");
            foreach (var c in diff.AddedCycles)
            {
                var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                w.WriteLine($"  + {c.Scope} ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display}");
            }
        }
        if (diff.ResolvedCycles.Count > 0)
        {
            w.WriteLine($"\nResolved Cycles ({diff.ResolvedCycles.Count}):");
            foreach (var c in diff.ResolvedCycles)
            {
                var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                w.WriteLine($"  - ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display}");
            }
        }
        if (diff.NewViolations.Count > 0)
        {
            w.WriteLine($"\nNew Violations ({diff.NewViolations.Count}):");
            foreach (var v in diff.NewViolations)
            {
                var loc = v.Location is not null ? $" at {v.Location.ToShortString()}" : string.Empty;
                w.WriteLine($"  + [{v.Severity}] {v.RuleId}: {v.Message}{loc}");
            }
        }
        if (diff.ResolvedViolations.Count > 0)
        {
            w.WriteLine($"\nResolved Violations ({diff.ResolvedViolations.Count}):");
            foreach (var v in diff.ResolvedViolations)
            {
                w.WriteLine($"  - [{v.Severity}] {v.RuleId}: {v.Message}");
            }
        }
    }

    internal static async Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        YamlRuleSetProvider yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null)
    {
        if (string.IsNullOrWhiteSpace(resolvedSha))
        {
            return null;
        }

        try
        {
            var fullTarget = Path.GetFullPath(targetPath);
            var workDir = Directory.Exists(fullTarget)
                ? fullTarget
                : Path.GetDirectoryName(fullTarget);
            if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            {
                return null;
            }

            var (rootExit, rootOut) = await RunGitStdoutAsync(["rev-parse", "--show-toplevel"], workDir);
            if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
            {
                return null;
            }

            var repoRoot = Path.GetFullPath(rootOut.Trim());
            var startDir = CliContext.ResolveCliTargetRoot(targetPath);
            var relDir = Path.GetRelativePath(repoRoot, startDir).Replace('\\', '/');
            if (relDir.StartsWith("..", StringComparison.Ordinal))
            {
                relDir = Path.GetRelativePath(repoRoot, workDir).Replace('\\', '/');
                if (relDir.StartsWith("..", StringComparison.Ordinal))
                {
                    return null;
                }
            }

            string[] candidates = [".archlens.yaml", ".archlens.yml", "archlens.yaml", "archlens.yml"];
            var currentRel = relDir == "." ? string.Empty : relDir.Trim('/');
            while (true)
            {
                foreach (var candidate in candidates)
                {
                    var gitRelPath = string.IsNullOrEmpty(currentRel) ? candidate : $"{currentRel}/{candidate}";
                    var (existsExit, _) = await RunGitStdoutAsync(["cat-file", "-e", $"{resolvedSha}:{gitRelPath}"], repoRoot);
                    if (existsExit != 0)
                    {
                        continue;
                    }

                    var (catExit, yamlText) = await RunGitStdoutAsync(["cat-file", "--filters", $"{resolvedSha}:{gitRelPath}"], repoRoot);
                    if (catExit != 0)
                    {
                        (catExit, yamlText) = await RunGitStdoutAsync(["show", $"{resolvedSha}:{gitRelPath}"], repoRoot);
                    }
                    if (catExit != 0)
                    {
                        return null;
                    }

                    var fp = await ComputeYamlFingerprintAsync(yamlProvider, yamlText, rootNamespaceOverride);
                    if (currentRuleFingerprint is not null && !string.Equals(fp, currentRuleFingerprint, StringComparison.Ordinal))
                    {
                        // Avoid false rule-diff warnings when only LF vs CRLF line endings differ between git checkout filters and the working tree.
                        var altText = yamlText.Contains("\r\n", StringComparison.Ordinal)
                            ? yamlText.Replace("\r\n", "\n", StringComparison.Ordinal)
                            : yamlText.Replace("\n", "\r\n", StringComparison.Ordinal);
                        var altFp = await ComputeYamlFingerprintAsync(yamlProvider, altText, rootNamespaceOverride);
                        if (string.Equals(altFp, currentRuleFingerprint, StringComparison.Ordinal))
                        {
                            return altFp;
                        }
                    }
                    return fp;
                }

                if (string.IsNullOrEmpty(currentRel))
                {
                    break;
                }

                var slash = currentRel.LastIndexOf('/');
                currentRel = slash > 0 ? currentRel[..slash] : string.Empty;
            }

            return YamlRuleSetProvider.GetConfigurationFingerprint(null, null, rootNamespaceOverride);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ComputeYamlFingerprintAsync(
        YamlRuleSetProvider yamlProvider,
        string yamlText,
        string? rootNamespaceOverride)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"archlens-git-rules-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(tempFile, yamlText);
            _ = yamlProvider.LoadRules(
                tempFile,
                rootNamespaceOverride,
                extraPresets: null,
                out var yamlRootNs,
                out var fileFp,
                out var mergedPresets);
            var effRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOverride) ? rootNamespaceOverride : yamlRootNs;
            return YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, mergedPresets, effRootNs);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static async Task<(int ExitCode, string StdOut)> RunGitStdoutAsync(
        IReadOnlyList<string> args,
        string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, string.Empty);
        }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        _ = await stderrTask;
        return (proc.ExitCode, await stdoutTask);
    }

    private static string FormatDelta(int delta) => delta.ToString("+#;-#;0", CultureInfo.InvariantCulture);
}

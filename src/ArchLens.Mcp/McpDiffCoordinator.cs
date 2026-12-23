using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using ModelContextProtocol.Protocol;

namespace ArchLens.Mcp;

internal static class McpDiffCoordinator
{
    public static async Task<CallToolResult> ExecuteAsync(
        WorkspaceSessionManager sessions,
        ArchitectureAnalyzerService analyzer,
        IEnumerable<IRuleSetProvider> ruleProviders,
        PluginHostOptions pluginOptions,
        IPersistentGraphCache? persistentCache,
        string path,
        string? rulesPath,
        string? preset,
        string? rootNamespace,
        bool resetBaseline,
        string? baselineFile,
        bool saveBaseline,
        int maxViolations,
        int offset,
        bool summaryOnly,
        bool includeTests,
        bool includeMethods,
        bool includeDegraded,
        string? targetFramework,
        string? backend,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        McpToolInputParser.RequirePositive(maxViolations, "maxViolations");
        McpToolInputParser.RequireNonNegative(offset, "offset");
        var hasGitRef = !string.IsNullOrWhiteSpace(gitRef);
        ValidateCombination(hasGitRef, saveBaseline, resetBaseline, baselineFile);

        if (hasGitRef)
        {
            GitWorktreeBaselineExtractor.ValidateGitRef(gitRef!);
            McpWorkspacePaths.EnsureRoslynBackendForGitRef(path, backend);
        }

        var workspaceRoot = McpWorkspacePaths.ResolveTargetWorkspaceRoot(path);
        if (saveBaseline)
        {
            McpWorkspacePaths.ResolveWorkspaceBaselineSavePath(
                !string.IsNullOrWhiteSpace(baselineFile) ? baselineFile : BaselineStore.DefaultFileName,
                workspaceRoot);
        }

        var (explicitBaseline, explicitBaselinePath, explicitError) = LoadExplicitBaseline(baselineFile, workspaceRoot, saveBaseline, resetBaseline);
        if (explicitError is not null) return explicitError;

        var (baseRules, source, yamlRootNamespace, ruleFingerprint) = McpRuleLoader.LoadRulesOrDefaults(ruleProviders, path, rulesPath, preset, rootNamespace);
        var effectiveRootNamespace = !string.IsNullOrWhiteSpace(rootNamespace) ? rootNamespace : yamlRootNamespace;

        var baseNeedsMethods = includeMethods ||
            McpRuleLoader.RulesRequireMethodGraph(baseRules) ||
            explicitBaseline?.Graph.MethodsIncluded == true;
        var baseOpts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: baseNeedsMethods, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
        var hasExplicitSessionBaseline = !hasGitRef && !saveBaseline && !resetBaseline && explicitBaseline is null &&
            sessions.HasExplicitBaseline(path, baseOpts);

        ArchitectureSnapshot? discoveredBaseline = null;
        string? discoveredBaselinePath = null;
        if (!hasGitRef && explicitBaseline is null && !saveBaseline && !resetBaseline && !hasExplicitSessionBaseline &&
            (BaselineStore.DiscoverBaselineFile(workspaceRoot) ?? BaselineStore.DiscoverBaselineFile(path)) is { } discPath)
        {
            discoveredBaseline = BaselineStore.Load(discPath);
            discoveredBaselinePath = discPath;
        }

        ArchitectureSnapshot? persistedBaseline = null;
        string? persistedSavedAt = null;
        string? persistedGitHead = null;
        if (!hasGitRef && explicitBaseline is null && !saveBaseline && !resetBaseline && !hasExplicitSessionBaseline && discoveredBaseline is null)
        {
            sessions.TryGetPersistentBaseline(path, baseOpts, out persistedBaseline, out persistedSavedAt, out persistedGitHead);
        }

        var needsMethods = baseNeedsMethods ||
            discoveredBaseline?.Graph.MethodsIncluded == true ||
            persistedBaseline?.Graph.MethodsIncluded == true;
        var opts = baseNeedsMethods == needsMethods
            ? baseOpts
            : baseOpts with { IncludeMethods = needsMethods };

        var existingSessionBaseline = sessions.GetBaseline(path, opts);
        hasExplicitSessionBaseline = sessions.HasExplicitBaseline(path, opts);
        var current = (await sessions.GetOrLoadAsync(path, forceRefresh: false, opts, cancellationToken))
            with { RuleConfigurationFingerprint = ruleFingerprint };

        if (current.Graph.LoadStatus is { Degraded: true } degCurr && !includeDegraded)
        {
            var degNames = degCurr.DegradedProjects is { Count: > 0 } ? $"; degraded: {string.Join(", ", degCurr.DegradedProjects)}" : "";
            var actionDesc = saveBaseline ? "save baseline from" : resetBaseline ? "reset baseline to" : "diff against";
            return McpResponseFormatter.Error(
                "degraded_workspace",
                $"Refusing to {actionDesc} degraded workspace ({degCurr.ProjectsLoaded}/{degCurr.ProjectsExpected} projects loaded cleanly{degNames}).",
                path,
                "Fix restore/compile errors first, or pass includeDegraded: true to explicitly operate on a partial workspace.");
        }

        if (saveBaseline)
        {
            var savePath = McpWorkspacePaths.ResolveWorkspaceBaselineSavePath(
                !string.IsNullOrWhiteSpace(baselineFile) ? baselineFile : BaselineStore.DefaultFileName,
                current.Graph.RootPath);
            BaselineStore.Save(savePath, current);
            sessions.SavePersistentBaseline(path, current, opts, await GitWorktreeBaselineExtractor.TryGetGitHeadShaAsync(path, cancellationToken));
            return McpResponseFormatter.Ok(new
            {
                status = "baseline_saved",
                baselineFile = savePath,
                baselineSource = savePath,
                snapshotId = current.SnapshotId,
                capturedAt = current.CapturedAt,
                loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
            });
        }

        if (resetBaseline)
        {
            sessions.SavePersistentBaseline(path, current, opts, await GitWorktreeBaselineExtractor.TryGetGitHeadShaAsync(path, cancellationToken));
            var existingDiskBaseline = BaselineStore.DiscoverBaselineFile(workspaceRoot) ?? BaselineStore.DiscoverBaselineFile(path);
            var resetNote = existingDiskBaseline is not null
                ? $"Session and local-cache baseline reset. Note: '{existingDiskBaseline}' still exists on disk and will be preferred after restart unless overwritten with saveBaseline: true."
                : null;
            return McpResponseFormatter.Ok(new
            {
                status = "baseline_set",
                baselineSource = "local-cache",
                snapshotId = current.SnapshotId,
                capturedAt = current.CapturedAt,
                note = resetNote,
                loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
            });
        }

        var (baseline, baselineSource) = await ResolveBaselineAsync(
            ruleProviders, persistentCache, path, opts, gitRef, hasGitRef, rootNamespace, ruleFingerprint,
            explicitBaseline, explicitBaselinePath, hasExplicitSessionBaseline, existingSessionBaseline,
            discoveredBaseline, discoveredBaselinePath, persistedBaseline, persistedSavedAt, persistedGitHead,
            current, cancellationToken);

        if (baseline is null)
        {
            sessions.SavePersistentBaseline(path, current, opts, await GitWorktreeBaselineExtractor.TryGetGitHeadShaAsync(path, cancellationToken));
            return McpResponseFormatter.Ok(new
            {
                status = "baseline_set",
                baselineSource = "local-cache",
                snapshotId = current.SnapshotId,
                capturedAt = current.CapturedAt,
                loadStatus = McpResponseFormatter.FormatCompactLoadStatus(current.Graph.LoadStatus)
            });
        }

        if (baseline.Graph.LoadStatus is { Degraded: true } degBase && !includeDegraded)
        {
            var degNames = degBase.DegradedProjects is { Count: > 0 } ? $"; degraded: {string.Join(", ", degBase.DegradedProjects)}" : "";
            return McpResponseFormatter.Error(
                "degraded_workspace",
                $"Refusing to diff against degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly{degNames}).",
                baselineSource,
                "Re-capture the baseline from a healthy workspace, or pass includeDegraded: true to explicitly compare against a degraded baseline.");
        }

        using var plugins = McpRuleLoader.LoadRepoPlugins(pluginOptions, current.Graph.RootPath, out var pluginNote);
        var allRules = McpRuleLoader.CombineAndValidateRules(baseRules, plugins.Rules);
        var allDiags = McpRuleLoader.MergePluginDiagnostics(plugins.Diagnostics, pluginNote);
        var diff = analyzer.DiffSnapshots(
            baseline, current, allRules, plugins.MetricCalculators,
            plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
            excludeDegradedProjects: !includeDegraded,
            rootNamespace: effectiveRootNamespace,
            baselineSource: baselineSource);
        var identicalSnapshot = string.Equals(baseline.SnapshotId, current.SnapshotId, StringComparison.Ordinal);
        var scopeWarning = BaselineStore.GetScopeMismatchWarning(baseline, current);
        return McpResponseFormatter.Ok(McpResponseFormatter.FormatDiff(
            source, baselineSource, identicalSnapshot, allDiags, diff, current.Graph.LoadStatus, scopeWarning, offset, maxViolations, summaryOnly));
    }

    private static void ValidateCombination(bool hasGitRef, bool saveBaseline, bool resetBaseline, string? baselineFile)
    {
        if (saveBaseline && resetBaseline)
            throw new ArgumentException("Cannot combine saveBaseline: true and resetBaseline: true in the same call. Pass only one.");
        if (resetBaseline && !string.IsNullOrWhiteSpace(baselineFile))
            throw new ArgumentException("Cannot combine resetBaseline: true with baselineFile. Omit baselineFile to reset the session/local baseline, or use saveBaseline: true to overwrite a baseline file.");
        if (hasGitRef && (saveBaseline || resetBaseline || !string.IsNullOrWhiteSpace(baselineFile)))
            throw new ArgumentException("Cannot combine 'gitRef' with saveBaseline, resetBaseline, or baselineFile.");
    }

    private static (ArchitectureSnapshot? Baseline, string? Path, CallToolResult? Error) LoadExplicitBaseline(
        string? baselineFile, string workspaceRoot, bool saveBaseline, bool resetBaseline)
    {
        if (string.IsNullOrWhiteSpace(baselineFile)) return (null, null, null);
        var resolved = Path.IsPathRooted(baselineFile)
            ? Path.GetFullPath(baselineFile)
            : Path.GetFullPath(Path.Combine(workspaceRoot, baselineFile));
        if (Directory.Exists(resolved))
        {
            return (null, null, McpResponseFormatter.Error(
                "invalid_argument",
                $"Baseline path '{resolved}' is a directory. Pass a .archlens-baseline.json file path.",
                resolved,
                "Pass a file path to baselineFile, or omit baselineFile to use the session baseline."));
        }
        if (saveBaseline || resetBaseline) return (null, null, null);

        if (!resolved.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null, McpResponseFormatter.Error(
                "invalid_argument",
                $"Parameter 'baselineFile' must end with '.json' (received '{baselineFile}').",
                resolved,
                "Pass an ArchLens baseline '.json' file path, or omit baselineFile to use the session baseline."));
        }
        if (!File.Exists(resolved))
        {
            return (null, null, McpResponseFormatter.Error(
                "path_not_found",
                $"Baseline file not found: '{resolved}'.",
                resolved,
                "Omit baselineFile to use the session baseline, or pass saveBaseline: true to create a baseline file."));
        }
        return (BaselineStore.Load(resolved), resolved, null);
    }

    private static async Task<(ArchitectureSnapshot? Baseline, string Source)> ResolveBaselineAsync(
        IEnumerable<IRuleSetProvider> ruleProviders,
        IPersistentGraphCache? persistentCache,
        string path,
        ExtractionOptions opts,
        string? gitRef,
        bool hasGitRef,
        string? rootNamespace,
        string? ruleFingerprint,
        ArchitectureSnapshot? explicitBaseline,
        string? explicitBaselinePath,
        bool hasExplicitSessionBaseline,
        ArchitectureSnapshot? existingSessionBaseline,
        ArchitectureSnapshot? discoveredBaseline,
        string? discoveredBaselinePath,
        ArchitectureSnapshot? persistedBaseline,
        string? persistedSavedAt,
        string? persistedGitHead,
        ArchitectureSnapshot current,
        CancellationToken cancellationToken)
    {
        if (hasGitRef)
        {
            var (gitBaseline, resolvedSha) = await GitWorktreeBaselineExtractor.ExtractAsync(
                path, gitRef!, opts, persistentCache, cancellationToken: cancellationToken);
            if (!string.Equals(gitBaseline.RuleConfigurationFingerprint, ruleFingerprint, StringComparison.Ordinal))
            {
                var gitRuleFp = await McpRuleLoader.TryResolveGitRefRuleFingerprintAsync(
                    path, resolvedSha, ruleProviders.OfType<YamlRuleSetProvider>().FirstOrDefault(),
                    rootNamespace, ruleFingerprint, cancellationToken);
                if (gitRuleFp is not null)
                {
                    gitBaseline = gitBaseline with { RuleConfigurationFingerprint = gitRuleFp };
                }
            }
            var shortSha = resolvedSha.Length >= 8 ? resolvedSha[..8] : resolvedSha;
            return (gitBaseline, $"git:{gitRef!.Trim()} ({shortSha})");
        }
        if (explicitBaseline is not null) return (explicitBaseline, explicitBaselinePath!);
        if (hasExplicitSessionBaseline && existingSessionBaseline is not null) return (existingSessionBaseline, "session");
        if (discoveredBaseline is not null) return (discoveredBaseline, discoveredBaselinePath!);
        if (persistedBaseline is not null)
        {
            var src = persistedGitHead is { Length: >= 8 }
                ? $"local-cache ({persistedGitHead[..8]})"
                : persistedSavedAt is not null ? $"local-cache (saved {persistedSavedAt})" : "local-cache";
            return (persistedBaseline, src);
        }
        if (existingSessionBaseline is not null &&
            (existingSessionBaseline.RuleConfigurationFingerprint is not null ||
             !string.Equals(existingSessionBaseline.SnapshotId, current.SnapshotId, StringComparison.Ordinal)))
        {
            return (existingSessionBaseline, "session");
        }
        return (null, "session");
    }
}

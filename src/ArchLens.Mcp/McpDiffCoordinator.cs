using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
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
        var workspaceRoot = PrepareWorkspace(path, gitRef, backend, saveBaseline, baselineFile);

        var (explicitBaseline, explicitBaselinePath, explicitError) = LoadExplicitBaseline(baselineFile, workspaceRoot, saveBaseline, resetBaseline);
        if (explicitError is not null) return explicitError;

        var (baseRules, source, yamlRootNamespace, ruleFingerprint) = McpRuleLoader.LoadRulesOrDefaults(ruleProviders, path, rulesPath, preset, rootNamespace);
        var effectiveRootNamespace = ResolveRootNamespace(rootNamespace, yamlRootNamespace);

        var baseNeedsMethods = ComputeBaseNeedsMethods(includeMethods, baseRules, explicitBaseline);
        var baseOpts = new ExtractionOptions(IncludeTestProjects: includeTests, IncludeMethods: baseNeedsMethods, TargetFramework: McpToolInputParser.NormalizeTfm(targetFramework), Backend: backend);
        var hasExplicitSessionBaseline = ResolveHasExplicitSessionBaseline(
            sessions, path, baseOpts, hasGitRef, saveBaseline, resetBaseline, explicitBaseline);

        var (discoveredBaseline, discoveredBaselinePath, persistedBaseline, persistedSavedAt, persistedGitHead) =
            ResolveImplicitBaselines(
                sessions, path, workspaceRoot, baseOpts, hasGitRef, saveBaseline, resetBaseline,
                explicitBaseline, hasExplicitSessionBaseline);

        var opts = ResolveExtractionOptions(baseOpts, baseNeedsMethods, discoveredBaseline, persistedBaseline);
        var existingSessionBaseline = sessions.GetBaseline(path, opts);
        hasExplicitSessionBaseline = sessions.HasExplicitBaseline(path, opts);
        var current = (await sessions.GetOrLoadAsync(path, forceRefresh: false, opts, cancellationToken))
            with { RuleConfigurationFingerprint = ruleFingerprint };

        var degradedError = CheckCurrentDegraded(current, includeDegraded, saveBaseline, resetBaseline, path);
        if (degradedError is not null) return degradedError;

        if (saveBaseline)
            return await SaveBaselineAsync(sessions, path, baselineFile, current, opts, cancellationToken);

        if (resetBaseline)
            return await ResetBaselineAsync(sessions, workspaceRoot, path, current, opts, cancellationToken);

        var (baseline, baselineSource) = await ResolveBaselineAsync(
            ruleProviders, persistentCache, path, opts, gitRef, hasGitRef, rootNamespace, ruleFingerprint,
            explicitBaseline, explicitBaselinePath, hasExplicitSessionBaseline, existingSessionBaseline,
            discoveredBaseline, discoveredBaselinePath, persistedBaseline, persistedSavedAt, persistedGitHead,
            current, cancellationToken);

        if (baseline is null)
            return await SetSessionBaselineAsync(sessions, path, current, opts, cancellationToken);

        var baselineError = CheckDegradedBaseline(baseline, baselineSource, includeDegraded);
        if (baselineError is not null) return baselineError;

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

    private static string PrepareWorkspace(
        string path,
        string? gitRef,
        string? backend,
        bool saveBaseline,
        string? baselineFile)
    {
        if (!string.IsNullOrWhiteSpace(gitRef))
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
        return workspaceRoot;
    }

    private static string? ResolveRootNamespace(string? rootNamespace, string? yamlRootNamespace) =>
        !string.IsNullOrWhiteSpace(rootNamespace) ? rootNamespace : yamlRootNamespace;

    private static bool ComputeBaseNeedsMethods(
        bool includeMethods,
        IReadOnlyList<IArchitectureRule> baseRules,
        ArchitectureSnapshot? explicitBaseline) =>
        includeMethods ||
        McpRuleLoader.RulesRequireMethodGraph(baseRules) ||
        explicitBaseline?.Graph.MethodsIncluded == true;

    private static bool ResolveHasExplicitSessionBaseline(
        WorkspaceSessionManager sessions,
        string path,
        ExtractionOptions opts,
        bool hasGitRef,
        bool saveBaseline,
        bool resetBaseline,
        ArchitectureSnapshot? explicitBaseline)
    {
        if (hasGitRef) return false;
        if (saveBaseline) return false;
        if (resetBaseline) return false;
        if (explicitBaseline is not null) return false;
        return sessions.HasExplicitBaseline(path, opts);
    }

    private static (
        ArchitectureSnapshot? DiscoveredBaseline,
        string? DiscoveredBaselinePath,
        ArchitectureSnapshot? PersistedBaseline,
        string? PersistedSavedAt,
        string? PersistedGitHead) ResolveImplicitBaselines(
        WorkspaceSessionManager sessions,
        string path,
        string workspaceRoot,
        ExtractionOptions baseOpts,
        bool hasGitRef,
        bool saveBaseline,
        bool resetBaseline,
        ArchitectureSnapshot? explicitBaseline,
        bool hasExplicitSessionBaseline)
    {
        var canUseImplicitBaseline = !hasGitRef &&
            explicitBaseline is null &&
            !saveBaseline &&
            !resetBaseline &&
            !hasExplicitSessionBaseline;
        if (!canUseImplicitBaseline) return (null, null, null, null, null);

        var discoveredPath = BaselineStore.DiscoverBaselineFile(workspaceRoot) ??
                             BaselineStore.DiscoverBaselineFile(path);
        if (discoveredPath is not null)
        {
            var discoveredBaseline = BaselineStore.Load(discoveredPath);
            return (discoveredBaseline, discoveredPath, null, null, null);
        }

        ArchitectureSnapshot? persistedBaseline;
        string? persistedSavedAt;
        string? persistedGitHead;
        sessions.TryGetPersistentBaseline(
            path, baseOpts, out persistedBaseline, out persistedSavedAt, out persistedGitHead);
        return (null, null, persistedBaseline, persistedSavedAt, persistedGitHead);
    }

    private static ExtractionOptions ResolveExtractionOptions(
        ExtractionOptions baseOpts,
        bool baseNeedsMethods,
        ArchitectureSnapshot? discoveredBaseline,
        ArchitectureSnapshot? persistedBaseline)
    {
        var needsMethods = baseNeedsMethods ||
            discoveredBaseline?.Graph.MethodsIncluded == true ||
            persistedBaseline?.Graph.MethodsIncluded == true;
        if (baseNeedsMethods == needsMethods) return baseOpts;
        return baseOpts with { IncludeMethods = needsMethods };
    }

    private static CallToolResult? CheckCurrentDegraded(
        ArchitectureSnapshot current,
        bool includeDegraded,
        bool saveBaseline,
        bool resetBaseline,
        string path)
    {
        if (current.Graph.LoadStatus is not { Degraded: true } degCurr) return null;
        if (includeDegraded) return null;
        var degNames = degCurr.DegradedProjects is { Count: > 0 }
            ? $"; degraded: {string.Join(", ", degCurr.DegradedProjects)}"
            : "";
        var actionDesc = saveBaseline
            ? "save baseline from"
            : resetBaseline ? "reset baseline to" : "diff against";
        return McpResponseFormatter.Error(
            "degraded_workspace",
            $"Refusing to {actionDesc} degraded workspace ({degCurr.ProjectsLoaded}/{degCurr.ProjectsExpected} projects loaded cleanly{degNames}).",
            path,
            "Fix restore/compile errors first, or pass includeDegraded: true to explicitly operate on a partial workspace.");
    }

    private static CallToolResult? CheckDegradedBaseline(
        ArchitectureSnapshot baseline,
        string baselineSource,
        bool includeDegraded)
    {
        if (baseline.Graph.LoadStatus is not { Degraded: true } degBase) return null;
        if (includeDegraded) return null;
        var degNames = degBase.DegradedProjects is { Count: > 0 }
            ? $"; degraded: {string.Join(", ", degBase.DegradedProjects)}"
            : "";
        return McpResponseFormatter.Error(
            "degraded_workspace",
            $"Refusing to diff against degraded baseline '{baseline.SnapshotId}' ({degBase.ProjectsLoaded}/{degBase.ProjectsExpected} projects loaded cleanly{degNames}).",
            baselineSource,
            "Re-capture the baseline from a healthy workspace, or pass includeDegraded: true to explicitly compare against a degraded baseline.");
    }

    private static async Task<CallToolResult> SaveBaselineAsync(
        WorkspaceSessionManager sessions,
        string path,
        string? baselineFile,
        ArchitectureSnapshot current,
        ExtractionOptions opts,
        CancellationToken cancellationToken)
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

    private static async Task<CallToolResult> ResetBaselineAsync(
        WorkspaceSessionManager sessions,
        string workspaceRoot,
        string path,
        ArchitectureSnapshot current,
        ExtractionOptions opts,
        CancellationToken cancellationToken)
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

    private static async Task<CallToolResult> SetSessionBaselineAsync(
        WorkspaceSessionManager sessions,
        string path,
        ArchitectureSnapshot current,
        ExtractionOptions opts,
        CancellationToken cancellationToken)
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
                path, gitRef!, opts, persistentCache, cancellationToken: cancellationToken,
                workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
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

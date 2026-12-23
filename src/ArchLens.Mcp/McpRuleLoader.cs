using System.Diagnostics;
using System.Text;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Mcp;

internal static class McpRuleLoader
{
    private static readonly TimeSpan GitHelperTimeout = TimeSpan.FromSeconds(10);

    public static bool RulesRequireMethodGraph(IReadOnlyList<IArchitectureRule> rules) =>
        rules.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
        rules.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
        rules.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method);

    public static (IReadOnlyList<IArchitectureRule> Rules, string Source, string? YamlRootNamespace, string? Fingerprint) LoadRulesOrDefaults(
        IEnumerable<IRuleSetProvider> ruleProviders,
        string targetPath,
        string? explicitRulesPath,
        string? preset = null,
        string? rootNamespace = null)
    {
        var rules = new List<IArchitectureRule>();
        var sources = new List<string>();
        string? yamlRootNamespace = null;
        string? fileFingerprint = null;
        var configurationKnown = true;

        List<string>? presetTokensList = null;
        if (!string.IsNullOrWhiteSpace(preset))
        {
            var presetTokens = preset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (presetTokens.Length == 0)
            {
                throw new ArgumentException("Parameter 'preset' cannot be empty. Supported presets: clean-architecture, vertical-slice, modular-monolith, ddd, library, minimal.");
            }
            presetTokensList = presetTokens.ToList();
            var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPreset in presetTokens)
            {
                var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
                if (seenPresets.Add(canonicalPreset))
                {
                    sources.Add($"preset:{canonicalPreset}");
                }
            }
        }

        string? discoveredZeroRulePath = null;
        IReadOnlyList<string>? effectivePresetsForFingerprint = presetTokensList;
        if (!string.IsNullOrWhiteSpace(explicitRulesPath))
        {
            var fullExplicit = McpWorkspacePaths.ResolveWorkspaceRulesPath(explicitRulesPath, targetPath);
            if (!File.Exists(fullExplicit))
            {
                throw new InvalidDataException($"Rules file not found: '{fullExplicit}'. Verify rulesPath points to an existing .archlens.yaml/.yml file, or omit rulesPath to auto-discover or use a preset.");
            }

            var provider = ruleProviders.FirstOrDefault(p => p.CanLoad(fullExplicit))
                ?? throw new NotSupportedException($"No rule provider can load '{fullExplicit}'. Expected a .yaml/.yml file.");
            IReadOnlyList<IArchitectureRule> loadedFromExplicit;
            if (provider is YamlRuleSetProvider ypExplicit)
            {
                loadedFromExplicit = ypExplicit.LoadRules(fullExplicit, rootNamespace, presetTokensList, out yamlRootNamespace, out fileFingerprint, out var mergedExplicitPresets);
                effectivePresetsForFingerprint = mergedExplicitPresets;
            }
            else
            {
                loadedFromExplicit = provider.LoadRules(fullExplicit);
            }
            if (provider is not YamlRuleSetProvider && presetTokensList is { Count: > 0 })
            {
                rules = MergePresetRules(rules, presetTokensList, rootNamespace);
            }
            if (loadedFromExplicit.Count == 0 && rules.Count == 0)
            {
                if (provider is YamlRuleSetProvider ypMeta && ypMeta.HasPolicyMetadata(fullExplicit))
                {
                    discoveredZeroRulePath = fullExplicit;
                }
                else
                {
                    throw new InvalidDataException($"Rules file '{fullExplicit}' defines 0 rules and no preset. Add at least one rule or 'preset:' entry, or omit rulesPath to use built-in defaults.");
                }
            }
            else
            {
                rules = ArchitecturePresets.MergeRulesById(rules, loadedFromExplicit);
                sources.Add(fullExplicit);
            }
            configurationKnown = provider is YamlRuleSetProvider;
        }
        else if (presetTokensList is { Count: > 0 })
        {
            rules = MergePresetRules(rules, presetTokensList, rootNamespace);
        }
        else if (rules.Count == 0)
        {
            var discoveredPath = YamlRuleSetProvider.DiscoverConfigFile(McpWorkspacePaths.ResolveTargetWorkspaceRoot(targetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
            if (discoveredPath is not null)
            {
                var provider = ruleProviders.FirstOrDefault(p => p.CanLoad(discoveredPath));
                if (provider is not null)
                {
                    IReadOnlyList<IArchitectureRule> loadedDiscovered;
                    if (provider is YamlRuleSetProvider ypDisc)
                    {
                        loadedDiscovered = ypDisc.LoadRules(discoveredPath, rootNamespace, null, out yamlRootNamespace, out fileFingerprint, out var mergedDiscPresets);
                        effectivePresetsForFingerprint = mergedDiscPresets;
                    }
                    else
                    {
                        loadedDiscovered = provider.LoadRules(discoveredPath);
                    }
                    if (loadedDiscovered.Count > 0)
                    {
                        rules.AddRange(loadedDiscovered);
                        sources.Add(discoveredPath);
                    }
                    else
                    {
                        discoveredZeroRulePath = discoveredPath;
                    }
                    configurationKnown = provider is YamlRuleSetProvider;
                }
            }
        }

        var fingerprint = configurationKnown
            ? YamlRuleSetProvider.GetConfigurationFingerprint(fileFingerprint, effectivePresetsForFingerprint,
                string.IsNullOrWhiteSpace(rootNamespace) ? yamlRootNamespace : rootNamespace)
            : null;
        if (rules.Count > 0)
        {
            return (rules, string.Join(" + ", sources), yamlRootNamespace, fingerprint);
        }

        IReadOnlyList<IArchitectureRule> defaults =
        [
            new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project),
            new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace)
        ];

        var defaultSource = discoveredZeroRulePath is not null
            ? $"built-in defaults ('{discoveredZeroRulePath}' defines 0 rules)"
            : "built-in defaults (no .archlens.yaml found)";
        return (defaults, defaultSource, yamlRootNamespace, fingerprint);
    }

    public static LoadedPlugins LoadRepoPlugins(PluginHostOptions pluginOptions, string rootPath, out string? disabledNotice)
    {
        disabledNotice = null;
        if (!string.IsNullOrWhiteSpace(pluginOptions.ExplicitPluginsDirectory))
        {
            return PluginLoader.LoadFromDirectory(pluginOptions.ExplicitPluginsDirectory);
        }

        var pluginsDir = PluginLoader.DiscoverPluginsDirectory(rootPath);
        if (pluginsDir is null)
        {
            return LoadedPlugins.Empty;
        }

        if (!pluginOptions.AllowRepoPlugins)
        {
            disabledNotice = $"Plugins detected in '{pluginsDir}' but not loaded (opt-in required). Start archlens-mcp with --allow-plugins or ARCHLENS_ALLOW_PLUGINS=1 to execute repository plugins.";
            return LoadedPlugins.Empty;
        }

        return PluginLoader.LoadFromDirectory(pluginsDir);
    }

    public static List<string> MergePluginDiagnostics(IReadOnlyList<string> diagnostics, string? notice)
    {
        var list = new List<string>(diagnostics.Count + (notice is null ? 0 : 1));
        if (notice is not null) list.Add(notice);
        list.AddRange(diagnostics);
        return list;
    }

    public static IReadOnlyList<IArchitectureRule> CombineAndValidateRules(
        IReadOnlyList<IArchitectureRule> baseRules,
        IReadOnlyList<IArchitectureRule> pluginRules)
    {
        if (pluginRules.Count == 0) return baseRules;
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in baseRules) seen[r.Id] = r.Name;
        foreach (var pr in pluginRules)
        {
            if (seen.TryGetValue(pr.Id, out var existingName))
            {
                throw new InvalidOperationException(
                    $"Duplicate rule id '{pr.Id}': plugin rule '{pr.Name}' collides with existing rule '{existingName}'. Use a unique rule id in the plugin or YAML.");
            }
            seen[pr.Id] = pr.Name;
        }
        return [.. baseRules, .. pluginRules];
    }

    public static async Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        YamlRuleSetProvider? yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (yamlProvider is null || string.IsNullOrWhiteSpace(resolvedSha))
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

            var (rootExit, rootOut) = await RunGitStdoutAsync(["rev-parse", "--show-toplevel"], workDir, cancellationToken);
            if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
            {
                return null;
            }

            var repoRoot = Path.GetFullPath(rootOut.Trim());
            var startDir = McpWorkspacePaths.ResolveTargetWorkspaceRoot(targetPath);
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
                    var (existsExit, _) = await RunGitStdoutAsync(["cat-file", "-e", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
                    if (existsExit != 0) continue;

                    var (catExit, yamlText) = await RunGitStdoutAsync(["cat-file", "--filters", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
                    if (catExit != 0)
                    {
                        (catExit, yamlText) = await RunGitStdoutAsync(["show", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
                    }
                    if (catExit != 0) return null;

                    var fp = await ComputeYamlFingerprintAsync(yamlProvider, yamlText, rootNamespaceOverride, cancellationToken);
                    if (currentRuleFingerprint is not null && !string.Equals(fp, currentRuleFingerprint, StringComparison.Ordinal))
                    {
                        var altText = yamlText.Contains("\r\n", StringComparison.Ordinal)
                            ? yamlText.Replace("\r\n", "\n", StringComparison.Ordinal)
                            : yamlText.Replace("\n", "\r\n", StringComparison.Ordinal);
                        var altFp = await ComputeYamlFingerprintAsync(yamlProvider, altText, rootNamespaceOverride, cancellationToken);
                        if (string.Equals(altFp, currentRuleFingerprint, StringComparison.Ordinal))
                        {
                            return altFp;
                        }
                    }
                    return fp;
                }

                if (string.IsNullOrEmpty(currentRel)) break;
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

    private static List<IArchitectureRule> MergePresetRules(
        List<IArchitectureRule> rules,
        List<string> presetTokensList,
        string? rootNamespace)
    {
        var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPreset in presetTokensList)
        {
            var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
            if (seenPresets.Add(canonicalPreset))
            {
                rules = ArchitecturePresets.MergeRulesById(rules, ArchitecturePresets.CreateRules(rawPreset, rootNamespace));
            }
        }
        return rules;
    }

    private static async Task<string> ComputeYamlFingerprintAsync(
        YamlRuleSetProvider yamlProvider,
        string yamlText,
        string? rootNamespaceOverride,
        CancellationToken cancellationToken)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"archlens-git-rules-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(tempFile, yamlText, cancellationToken);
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
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return (-1, string.Empty);

        try { proc.StandardInput.Close(); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GitHelperTimeout);
        var ct = timeoutCts.Token;

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return (proc.ExitCode, await stdoutTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            if (cancellationToken.IsCancellationRequested) throw;
            return (-1, string.Empty);
        }
    }
}

using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Mcp;

internal static class McpRuleLoader
{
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
        string? discoveredZeroRulePath = null;

        var presetTokensList = ResolvePresetTokens(preset, sources);
        IReadOnlyList<string>? effectivePresetsForFingerprint = presetTokensList;

        if (!string.IsNullOrWhiteSpace(explicitRulesPath))
        {
            var loaded = LoadExplicitRules(
                ruleProviders, explicitRulesPath, targetPath, rootNamespace, presetTokensList, rules, sources);
            rules = loaded.Rules;
            yamlRootNamespace = loaded.YamlRootNamespace;
            fileFingerprint = loaded.FileFingerprint;
            effectivePresetsForFingerprint = loaded.EffectivePresets;
            discoveredZeroRulePath = loaded.DiscoveredZeroRulePath;
            configurationKnown = loaded.ConfigurationKnown;
        }
        else if (presetTokensList is { Count: > 0 })
        {
            rules = MergePresetRules(rules, presetTokensList, rootNamespace);
        }
        else if (rules.Count == 0)
        {
            var discovered = DiscoverAndLoadRules(
                ruleProviders, targetPath, rootNamespace, effectivePresetsForFingerprint, rules, sources, configurationKnown);
            rules = discovered.Rules;
            yamlRootNamespace = discovered.YamlRootNamespace;
            fileFingerprint = discovered.FileFingerprint;
            effectivePresetsForFingerprint = discovered.EffectivePresets;
            discoveredZeroRulePath = discovered.DiscoveredZeroRulePath;
            configurationKnown = discovered.ConfigurationKnown;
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

    private static List<string>? ResolvePresetTokens(string? preset, List<string> sources)
    {
        if (string.IsNullOrWhiteSpace(preset))
        {
            return null;
        }

        var presetTokens = preset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (presetTokens.Length == 0)
        {
            throw new ArgumentException("Parameter 'preset' cannot be empty. Supported presets: clean-architecture, vertical-slice, modular-monolith, ddd, library, minimal.");
        }

        var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPreset in presetTokens)
        {
            var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
            if (seenPresets.Add(canonicalPreset))
            {
                sources.Add($"preset:{canonicalPreset}");
            }
        }
        return presetTokens.ToList();
    }

    private static (
        List<IArchitectureRule> Rules,
        string? YamlRootNamespace,
        string? FileFingerprint,
        IReadOnlyList<string>? EffectivePresets,
        string? DiscoveredZeroRulePath,
        bool ConfigurationKnown) LoadExplicitRules(
        IEnumerable<IRuleSetProvider> ruleProviders,
        string explicitRulesPath,
        string targetPath,
        string? rootNamespace,
        List<string>? presetTokensList,
        List<IArchitectureRule> initialRules,
        List<string> sources)
    {
        var fullExplicit = McpWorkspacePaths.ResolveWorkspaceRulesPath(explicitRulesPath, targetPath);
        if (!File.Exists(fullExplicit))
        {
            throw new InvalidDataException($"Rules file not found: '{fullExplicit}'. Verify rulesPath points to an existing .archlens.yaml/.yml file, or omit rulesPath to auto-discover or use a preset.");
        }

        var provider = ruleProviders.FirstOrDefault(p => p.CanLoad(fullExplicit))
            ?? throw new NotSupportedException($"No rule provider can load '{fullExplicit}'. Expected a .yaml/.yml file.");
        var rules = initialRules;
        string? yamlRootNamespace = null;
        string? fileFingerprint = null;
        IReadOnlyList<string>? effectivePresets = presetTokensList;
        IReadOnlyList<IArchitectureRule> loadedFromExplicit;
        if (provider is YamlRuleSetProvider ypExplicit)
        {
            loadedFromExplicit = ypExplicit.LoadRules(fullExplicit, rootNamespace, presetTokensList, out yamlRootNamespace, out fileFingerprint, out var mergedExplicitPresets);
            effectivePresets = mergedExplicitPresets;
        }
        else
        {
            loadedFromExplicit = provider.LoadRules(fullExplicit);
        }
        if (provider is not YamlRuleSetProvider && presetTokensList is { Count: > 0 })
        {
            rules = MergePresetRules(rules, presetTokensList, rootNamespace);
        }
        string? discoveredZeroRulePath = null;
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
        return (rules, yamlRootNamespace, fileFingerprint, effectivePresets, discoveredZeroRulePath, provider is YamlRuleSetProvider);
    }

    private static (
        List<IArchitectureRule> Rules,
        string? YamlRootNamespace,
        string? FileFingerprint,
        IReadOnlyList<string>? EffectivePresets,
        string? DiscoveredZeroRulePath,
        bool ConfigurationKnown) DiscoverAndLoadRules(
        IEnumerable<IRuleSetProvider> ruleProviders,
        string targetPath,
        string? rootNamespace,
        IReadOnlyList<string>? effectivePresets,
        List<IArchitectureRule> rules,
        List<string> sources,
        bool configurationKnown)
    {
        string? yamlRootNamespace = null;
        string? fileFingerprint = null;
        string? discoveredZeroRulePath = null;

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
                    effectivePresets = mergedDiscPresets;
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

        return (rules, yamlRootNamespace, fileFingerprint, effectivePresets, discoveredZeroRulePath, configurationKnown);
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

    public static Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        YamlRuleSetProvider? yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default) =>
        GitRefRuleFingerprintResolver.TryResolveAsync(
            targetPath,
            resolvedSha,
            yamlProvider,
            rootNamespaceOverride,
            currentRuleFingerprint,
            cancellationToken,
            McpWorkspacePaths.ResolveTargetWorkspaceRoot);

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
}

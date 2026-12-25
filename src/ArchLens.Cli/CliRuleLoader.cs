using ArchLens.Analysis;
using ArchLens.Application;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal static class CliRuleLoader
{
    public static LoadedRuleBundle LoadRules(
        IConfigurableRuleSetProvider yamlProvider,
        Dictionary<string, string> options,
        string targetPath,
        bool strictEmptyFileError = true)
    {
        var loadedRules = new List<IArchitectureRule>();
        var ruleSources = new List<string>();
        string? yamlRootNamespace = null;
        var rootNamespaceOption = options.GetValueOrDefault("root-namespace");

        List<string>? cliPresetTokens = RuleCombinationService.ParsePresetTokensFromOptions(options, ruleSources);

        string? rulesFileFingerprint = null;
        IReadOnlyList<string>? effectivePresetsForFingerprint = cliPresetTokens;

        if (options.TryGetValue("rules", out var explicitRulesOpt))
        {
            var fullRules = ValidateRulesFilePath(yamlProvider, explicitRulesOpt);
            var loadedFromExplicit = yamlProvider.LoadRules(
                fullRules, rootNamespaceOption, cliPresetTokens,
                out yamlRootNamespace, out rulesFileFingerprint, out var mergedYamlPresets);
            effectivePresetsForFingerprint = mergedYamlPresets;
            if (loadedFromExplicit.Count == 0)
            {
                if (!strictEmptyFileError || yamlProvider.HasPolicyMetadata(fullRules))
                {
                    ruleSources.Add($"built-in ('{fullRules}' defines 0 rules)");
                }
                else
                {
                    throw new InvalidDataException($"Rules file '{fullRules}' defines 0 rules and no preset. Add at least one rule or 'preset:' entry, or omit --rules to use built-in defaults.");
                }
            }
            else
            {
                loadedRules = ArchitecturePresets.MergeRulesById(loadedRules, loadedFromExplicit);
                ruleSources.Add(fullRules);
            }
        }
        else if (cliPresetTokens is { Count: > 0 })
        {
            loadedRules = RuleCombinationService.MergePresetRules(loadedRules, cliPresetTokens, rootNamespaceOption);
        }
        else
        {
            var discovered = YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(targetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
            if (discovered is not null)
            {
                var loadedDiscovered = yamlProvider.LoadRules(
                    discovered, rootNamespaceOption, null,
                    out yamlRootNamespace, out rulesFileFingerprint, out var mergedDiscoveredPresets);
                effectivePresetsForFingerprint = mergedDiscoveredPresets;
                if (loadedDiscovered.Count > 0)
                {
                    loadedRules.AddRange(loadedDiscovered);
                    ruleSources.Add(discovered);
                }
                else
                {
                    ruleSources.Add($"built-in ('{discovered}' defines 0 rules)");
                }
            }
        }

        var effectiveRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOption)
            ? rootNamespaceOption
            : yamlRootNamespace;

        if (loadedRules.Count == 0)
        {
            loadedRules.Add(new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project));
            loadedRules.Add(new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace));
            if (ruleSources.Count == 0)
            {
                ruleSources.Add("built-in");
            }
        }

        var fingerprint = RuleFingerprintService.ComputeConfigurationFingerprint(
            rulesFileFingerprint, effectivePresetsForFingerprint, effectiveRootNs);

        var requiresMethods = HasMethodScopedRule(loadedRules);
        var hasDeadCode = loadedRules.OfType<NoDeadCodeRule>().Any();
        return new LoadedRuleBundle(loadedRules, string.Join(" + ", ruleSources), effectiveRootNs, fingerprint, requiresMethods, hasDeadCode);
    }

    public static string ValidateRulesFilePath(IConfigurableRuleSetProvider yamlProvider, string rawPath) =>
        RuleCombinationService.ValidateRulesFilePath(yamlProvider, rawPath, "--rules");

    public static bool HasMethodScopedRule(IEnumerable<IArchitectureRule> rules) =>
        rules.Any(r => r switch
        {
            NoCyclesRule nc => nc.Scope == NodeKind.Method,
            NoDeadCodeRule nd => nd.Scope == NodeKind.Method,
            MaxMetricRule mm => mm.Scope == NodeKind.Method,
            _ => false
        });

    public static IReadOnlyList<IArchitectureRule> CombineAndValidate(
        IReadOnlyList<IArchitectureRule> baseRules,
        IReadOnlyList<IArchitectureRule> pluginRules) =>
        RuleCombinationService.CombineAndValidate(baseRules, pluginRules);
}

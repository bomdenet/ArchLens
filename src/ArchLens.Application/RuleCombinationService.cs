using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Application;

public static class RuleCombinationService
{
    public static IReadOnlyList<IArchitectureRule> CombineAndValidate(
        IReadOnlyList<IArchitectureRule> baseRules,
        IReadOnlyList<IArchitectureRule> pluginRules)
    {
        if (pluginRules.Count == 0) return baseRules;
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rule in baseRules) seen[rule.Id] = rule.Name;
        foreach (var pluginRule in pluginRules)
        {
            if (seen.TryGetValue(pluginRule.Id, out var existingName))
            {
                throw new InvalidOperationException(
                    $"Duplicate rule id '{pluginRule.Id}': plugin rule '{pluginRule.Name}' collides with existing rule '{existingName}'. Use a unique rule id in the plugin or YAML.");
            }
            seen[pluginRule.Id] = pluginRule.Name;
        }
        return [.. baseRules, .. pluginRules];
    }

    public static IReadOnlyList<IArchitectureRule> CombineAndValidateRules(
        IReadOnlyList<IArchitectureRule> baseRules,
        IReadOnlyList<IArchitectureRule> pluginRules) =>
        CombineAndValidate(baseRules, pluginRules);

    public static List<string>? ParsePresetTokens(string? preset, ICollection<string> sources)
    {
        if (string.IsNullOrWhiteSpace(preset))
        {
            return null;
        }

        return ParsePresetTokensCore(preset, sources, "Parameter 'preset' cannot be empty. Supported presets");
    }

    public static List<string>? ParsePresetTokensFromOptions(IReadOnlyDictionary<string, string> options, ICollection<string> ruleSources)
    {
        if (!options.TryGetValue("preset", out var rawPresetOption))
        {
            return null;
        }

        return ParsePresetTokensCore(rawPresetOption, ruleSources, "'--preset' value cannot be empty. Supported presets");
    }

    public static List<IArchitectureRule> MergePresetRules(
        IReadOnlyList<IArchitectureRule> baseRules,
        IReadOnlyList<string>? presetTokens,
        string? rootNamespace)
    {
        var rules = baseRules.ToList();
        if (presetTokens is not { Count: > 0 })
        {
            return rules;
        }

        var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPreset in presetTokens)
        {
            var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
            if (seenPresets.Add(canonicalPreset))
            {
                rules = ArchitecturePresets.MergeRulesById(rules, ArchitecturePresets.CreateRules(rawPreset, rootNamespace));
            }
        }
        return rules;
    }

    public static List<IArchitectureRule> LoadPresetRules(
        IReadOnlyList<string> presetTokens,
        string? rootNamespace) =>
        MergePresetRules([], presetTokens, rootNamespace);

    public static string ValidateRulesFilePath(IRuleSetProvider provider, string rawPath, string? optionName = null)
    {
        if (provider is IConfigurableRuleSetProvider configurableProvider)
        {
            return configurableProvider.ValidateRulesFilePath(rawPath, optionName);
        }

        var trimmed = rawPath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            var message = string.IsNullOrWhiteSpace(optionName)
                ? "Rules file path cannot be empty. Pass an existing .archlens.yaml/.yml file."
                : $"'{optionName}' path cannot be empty. Pass an existing .archlens.yaml/.yml file or omit '{optionName}' to auto-discover.";
            throw new ArgumentException(message);
        }

        var full = Path.GetFullPath(trimmed);
        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"Rules file not found: '{full}'.", full);
        }

        if (!provider.CanLoad(full))
        {
            throw new InvalidDataException($"Unsupported rules file format '{full}'. Expected a .yaml or .yml file.");
        }

        return full;
    }

    private static List<string> ParsePresetTokensCore(
        string rawPreset,
        ICollection<string> sources,
        string emptyMessagePrefix)
    {
        var presetTokens = rawPreset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (presetTokens.Length == 0)
        {
            var available = string.Join(", ", ArchitecturePresets.All.Select(p => p.Id));
            throw new ArgumentException($"{emptyMessagePrefix}: {available}.");
        }

        var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPresetToken in presetTokens)
        {
            var canonical = ArchitecturePresets.TryResolvePresetId(rawPresetToken, out var resolved) ? resolved : rawPresetToken;
            if (seenPresets.Add(canonical))
            {
                sources.Add($"preset:{canonical}");
            }
        }
        return presetTokens.ToList();
    }
}

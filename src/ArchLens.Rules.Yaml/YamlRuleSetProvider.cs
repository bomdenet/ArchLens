using System.Security.Cryptography;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ArchLens.Rules.Yaml;

/// <summary>
/// Loads declarative architecture rules from .archlens.yaml / .archlens.yml files.
/// </summary>
public sealed class YamlRuleSetProvider : IRuleSetProvider, IConfigurableRuleSetProvider
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithTypeConverter(new StringOrListTypeConverter())
        .WithDuplicateKeyChecking()
        .Build();

    public bool CanLoad(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return false;
        }

        var ext = Path.GetExtension(path);
        return ext.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".yml", StringComparison.OrdinalIgnoreCase);
    }

    public static string? DiscoverConfigFile(string targetPath)
    {
        var dir = Directory.Exists(targetPath)
            ? Path.GetFullPath(targetPath)
            : Path.GetDirectoryName(Path.GetFullPath(targetPath));

        string[] candidates = [".archlens.yaml", ".archlens.yml", "archlens.yaml", "archlens.yml"];
        while (!string.IsNullOrWhiteSpace(dir))
        {
            foreach (var candidate in candidates)
            {
                var full = Path.Combine(dir, candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }

            if (Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git")))
            {
                break;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        return null;
    }

    public IReadOnlyList<IArchitectureRule> LoadRules(string path) =>
        LoadRules(path, rootNamespaceOverride: null, extraPresets: null);

    public IReadOnlyList<IArchitectureRule> LoadRules(string path, string? rootNamespaceOverride) =>
        LoadRules(path, rootNamespaceOverride, extraPresets: null);

    public IReadOnlyList<IArchitectureRule> LoadRules(string path, string? rootNamespaceOverride, IReadOnlyList<string>? extraPresets) =>
        LoadRules(path, rootNamespaceOverride, extraPresets, out _, out _);

    public IReadOnlyList<IArchitectureRule> LoadRules(
        string path, string? rootNamespaceOverride, IReadOnlyList<string>? extraPresets,
        out string? yamlRootNamespace, out string? fileFingerprint) =>
        LoadRules(path, rootNamespaceOverride, extraPresets, out yamlRootNamespace, out fileFingerprint, out _);

    public IReadOnlyList<IArchitectureRule> LoadRules(
        string path, string? rootNamespaceOverride, IReadOnlyList<string>? extraPresets,
        out string? yamlRootNamespace, out string? fileFingerprint, out IReadOnlyList<string>? effectivePresets)
    {
        var yaml = File.ReadAllText(path);
        try
        {
            var rules = ParseYamlCore(yaml, path, rootNamespaceOverride, extraPresets, out var parsedRootNamespace, out var parsedFingerprint, out var parsedPresets);
            yamlRootNamespace = parsedRootNamespace;
            fileFingerprint = parsedFingerprint;
            effectivePresets = parsedPresets;
            return rules;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid rule definition in '{path}': {ex.Message}", ex);
        }
    }

    public string ComputeFileFingerprint(string path) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(path))));

    public static string GetConfigurationFingerprint(string? fileFingerprint, IEnumerable<string>? presets, string? rootNamespace)
    {
        var presetIds = (presets ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => (ArchitecturePresets.TryResolvePresetId(p, out var id) ? id : p.Trim()).ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        var normalizedRoot = string.IsNullOrWhiteSpace(rootNamespace) ? null : rootNamespace.Trim().ToLowerInvariant();
        var configuration = new { fileFingerprint, presetIds, rootNamespace = normalizedRoot };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(configuration)));
    }

    public string? LoadRootNamespace(string path)
    {
        if (!CanLoad(path)) return null;

        try
        {
            var config = Deserializer.Deserialize<ArchLensYamlConfig>(File.ReadAllText(path));
            return string.IsNullOrWhiteSpace(config?.RootNamespace) ? null : config.RootNamespace.Trim();
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("rules-yaml", "Failed to load root namespace from YAML configuration.", ex);
            return null;
        }
    }

    public bool HasPolicyMetadata(string path)
    {
        if (!CanLoad(path)) return false;

        try
        {
            var config = Deserializer.Deserialize<ArchLensYamlConfig>(File.ReadAllText(path));
            return (config?.Acknowledge is { Count: > 0 }) || (config?.Exclude is { Count: > 0 });
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("rules-yaml", "Failed to read policy metadata from YAML configuration.", ex);
            return false;
        }
    }

    public IReadOnlyList<DeadCodeAcknowledgement> LoadDeadCodeAcknowledgements(string path, NodeKind? scope = null)
    {
        if (!CanLoad(path)) return [];

        try
        {
            var config = DeserializeConfig(File.ReadAllText(path), path);
            var combined = AcknowledgeEntry.ParseDeadCode(config.Acknowledge).ToList();
            foreach (var rule in config.Rules ?? [])
            {
                if (!string.Equals(rule.Type?.Trim(), "no_dead_code", StringComparison.OrdinalIgnoreCase) ||
                    rule.Acknowledge is not { Count: > 0 })
                    continue;
                if (scope.HasValue && YamlRuleBuilder.ParseScope(rule.Scope ?? "type") != scope.Value)
                    continue;
                combined = (YamlRuleBuilder.MergeAcknowledgements(combined, AcknowledgeEntry.ParseDeadCode(rule.Acknowledge)) ?? []).ToList();
            }
            return combined;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid rule definition in '{path}': {ex.Message}", ex);
        }
    }

    public IReadOnlyList<string> LoadDeadCodeExcludes(string path, NodeKind? scope = null)
    {
        if (!CanLoad(path)) return [];

        try
        {
            var config = DeserializeConfig(File.ReadAllText(path), path);
            var combined = YamlRuleBuilder.ValidatePatternList(config.Exclude, "top-level 'exclude'");
            foreach (var rule in config.Rules ?? [])
            {
                if (!string.Equals(rule.Type?.Trim(), "no_dead_code", StringComparison.OrdinalIgnoreCase) ||
                    rule.Exclude is not { Count: > 0 })
                    continue;
                if (scope.HasValue && YamlRuleBuilder.ParseScope(rule.Scope ?? "type") != scope.Value)
                    continue;
                var ruleExcludes = YamlRuleBuilder.ValidatePatternList(rule.Exclude, $"rule '{rule.Id ?? "no_dead_code"}' ('exclude')");
                combined = YamlRuleBuilder.MergeExcludes(combined, ruleExcludes);
            }
            return combined ?? [];
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid rule definition in '{path}': {ex.Message}", ex);
        }
    }

    public IReadOnlyList<IArchitectureRule> ParseYaml(string yamlContent, string? rootNamespaceOverride = null) =>
        ParseYamlCore(yamlContent, path: null, rootNamespaceOverride, extraPresets: null, out _, out _, out _);

    private static ArchLensYamlConfig DeserializeConfig(string yamlContent, string? path)
    {
        ArchLensYamlConfig config;
        try
        {
            config = Deserializer.Deserialize<ArchLensYamlConfig>(yamlContent) ?? new ArchLensYamlConfig();
        }
        catch (YamlException ex)
        {
            throw new InvalidDataException(YamlErrorFormatter.Format(ex, path), ex);
        }

        if (config.Version != 1)
        {
            throw new InvalidDataException($"Unsupported .archlens.yaml version '{config.Version}'. Supported version: 1.");
        }

        return config;
    }

    private IReadOnlyList<IArchitectureRule> ParseYamlCore(
        string yamlContent,
        string? path,
        string? rootNamespaceOverride,
        IReadOnlyList<string>? extraPresets,
        out string? yamlRootNamespace,
        out string fileFingerprint,
        out IReadOnlyList<string> effectivePresets)
    {
        var config = DeserializeConfig(yamlContent, path);

        yamlRootNamespace = string.IsNullOrWhiteSpace(config.RootNamespace) ? null : config.RootNamespace.Trim();
        fileFingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(yamlContent)));
        var effectiveRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOverride)
            ? rootNamespaceOverride.Trim()
            : config.RootNamespace;

        var rules = new List<IArchitectureRule>();
        var globalExclude = YamlRuleBuilder.ValidatePatternList(config.Exclude, "top-level 'exclude'");
        var layerMapping = YamlRuleBuilder.NormalizeLayerMapping(config.Layers);
        var globalAcks = AcknowledgeEntry.ParseDeadCode(config.Acknowledge);

        var presetNames = CollectPresetNames(config, extraPresets);
        var canonicalPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var presetName in presetNames)
        {
            var resolved = ArchitecturePresets.TryResolvePresetId(presetName, out var canonical) ? canonical : presetName;
            if (canonicalPresets.Add(resolved))
            {
                rules = ArchitecturePresets.MergeRulesById(rules, ArchitecturePresets.CreateRules(presetName, effectiveRootNs, layerMapping, globalExclude));
            }
        }
        effectivePresets = canonicalPresets.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        var customRules = new List<IArchitectureRule>();
        var seenCustomRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 1;
        foreach (var entry in config.Rules ?? [])
        {
            customRules.Add(YamlRuleBuilder.BuildRule(index++, entry, effectiveRootNs, globalAcks, globalExclude, seenCustomRuleIds));
        }

        // Reject cross-type rule ID collisions against active presets, while still allowing same-type overrides.
        var presetById = rules.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var customRule in customRules)
        {
            if (presetById.TryGetValue(customRule.Id, out var presetRule) &&
                presetRule.GetType() != customRule.GetType())
            {
                throw new InvalidOperationException(
                    $"Custom rule '{customRule.Id}' ({customRule.GetType().Name}) collides with preset rule '{presetRule.Id}' ({presetRule.GetType().Name}). Choose a unique rule id or use the same rule type when intentionally customizing a preset rule.");
            }
        }

        return ArchitecturePresets.MergeRulesById(rules, customRules);
    }

    private static List<string> CollectPresetNames(ArchLensYamlConfig config, IReadOnlyList<string>? extraPresets)
    {
        var presetNames = new List<string>();
        if (extraPresets is { Count: > 0 })
        {
            presetNames.AddRange(extraPresets.Where(p => !string.IsNullOrWhiteSpace(p)));
        }
        if (!string.IsNullOrWhiteSpace(config.Preset))
        {
            presetNames.Add(config.Preset);
        }
        if (config.Presets is { Count: > 0 })
        {
            for (var i = 0; i < config.Presets.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(config.Presets[i]))
                {
                    throw new InvalidOperationException($"Entry #{i + 1} in top-level 'presets:' is null or empty. Remove the empty list item or specify a valid preset name.");
                }
                presetNames.Add(config.Presets[i].Trim());
            }
        }
        return presetNames;
    }
}

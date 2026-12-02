using System.Security.Cryptography;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ArchLens.Rules.Yaml;

/// <summary>
/// Loads declarative architecture rules from .archlens.yaml / .archlens.yml files.
/// </summary>
public sealed class YamlRuleSetProvider : IRuleSetProvider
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
        out string? yamlRootNamespace, out string fileFingerprint) =>
        LoadRules(path, rootNamespaceOverride, extraPresets, out yamlRootNamespace, out fileFingerprint, out _);

    public IReadOnlyList<IArchitectureRule> LoadRules(
        string path, string? rootNamespaceOverride, IReadOnlyList<string>? extraPresets,
        out string? yamlRootNamespace, out string fileFingerprint, out IReadOnlyList<string> effectivePresets)
    {
        var yaml = File.ReadAllText(path);
        try
        {
            return ParseYamlCore(yaml, path, rootNamespaceOverride, extraPresets, out yamlRootNamespace, out fileFingerprint, out effectivePresets);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid rule definition in '{path}': {ex.Message}", ex);
        }
    }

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
        if (!CanLoad(path))
        {
            return null;
        }

        try
        {
            var config = Deserializer.Deserialize<ArchLensYamlConfig>(File.ReadAllText(path));
            return string.IsNullOrWhiteSpace(config?.RootNamespace) ? null : config.RootNamespace.Trim();
        }
        catch
        {
            return null;
        }
    }

    public bool HasPolicyMetadata(string path)
    {
        if (!CanLoad(path))
        {
            return false;
        }

        try
        {
            var config = Deserializer.Deserialize<ArchLensYamlConfig>(File.ReadAllText(path));
            return (config?.Acknowledge is { Count: > 0 }) || (config?.Exclude is { Count: > 0 });
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<DeadCodeAcknowledgement> LoadDeadCodeAcknowledgements(string path, NodeKind? scope = null)
    {
        if (!CanLoad(path))
        {
            return [];
        }

        try
        {
            var config = Deserializer.Deserialize<ArchLensYamlConfig>(File.ReadAllText(path));
            if (config is not null && config.Version != 1)
            {
                throw new InvalidDataException($"Unsupported .archlens.yaml version '{config.Version}'. Supported version: 1.");
            }
            var combined = AcknowledgeEntry.ParseDeadCode(config?.Acknowledge).ToList();
            if (config?.Rules is { Count: > 0 })
            {
                foreach (var rule in config.Rules)
                {
                    if (!string.Equals(rule.Type?.Trim(), "no_dead_code", StringComparison.OrdinalIgnoreCase) ||
                        rule.Acknowledge is not { Count: > 0 })
                    {
                        continue;
                    }
                    if (scope.HasValue && ParseScope(rule.Scope ?? "type") != scope.Value)
                    {
                        continue;
                    }
                    combined = (MergeAcknowledgements(combined, AcknowledgeEntry.ParseDeadCode(rule.Acknowledge)) ?? []).ToList();
                }
            }
            return combined;
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid rule definition in '{path}': {ex.Message}", ex);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new InvalidDataException(FormatYamlError(ex, path), ex);
        }
    }

    public IReadOnlyList<string> LoadDeadCodeExcludes(string path, NodeKind? scope = null)
    {
        if (!CanLoad(path))
        {
            return [];
        }

        try
        {
            var config = Deserializer.Deserialize<ArchLensYamlConfig>(File.ReadAllText(path));
            if (config is not null && config.Version != 1)
            {
                throw new InvalidDataException($"Unsupported .archlens.yaml version '{config.Version}'. Supported version: 1.");
            }
            var combined = ValidatePatternList(config?.Exclude, "top-level 'exclude'");
            if (config?.Rules is { Count: > 0 })
            {
                foreach (var rule in config.Rules)
                {
                    if (!string.Equals(rule.Type?.Trim(), "no_dead_code", StringComparison.OrdinalIgnoreCase) ||
                        rule.Exclude is not { Count: > 0 })
                    {
                        continue;
                    }
                    if (scope.HasValue && ParseScope(rule.Scope ?? "type") != scope.Value)
                    {
                        continue;
                    }
                    var ruleExcludes = ValidatePatternList(rule.Exclude, $"rule '{rule.Id ?? "no_dead_code"}' ('exclude')");
                    combined = MergeExcludes(combined, ruleExcludes);
                }
            }
            return combined ?? [];
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidDataException($"Invalid rule definition in '{path}': {ex.Message}", ex);
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new InvalidDataException(FormatYamlError(ex, path), ex);
        }
    }

    public IReadOnlyList<IArchitectureRule> ParseYaml(string yamlContent, string? rootNamespaceOverride = null) =>
        ParseYamlCore(yamlContent, path: null, rootNamespaceOverride, extraPresets: null, out _, out _, out _);

    private IReadOnlyList<IArchitectureRule> ParseYamlCore(
        string yamlContent,
        string? path,
        string? rootNamespaceOverride,
        IReadOnlyList<string>? extraPresets,
        out string? yamlRootNamespace,
        out string fileFingerprint,
        out IReadOnlyList<string> effectivePresets)
    {
        ArchLensYamlConfig config;
        try
        {
            config = Deserializer.Deserialize<ArchLensYamlConfig>(yamlContent)
                ?? new ArchLensYamlConfig();
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new InvalidDataException(FormatYamlError(ex, path), ex);
        }

        if (config.Version != 1)
        {
            throw new InvalidDataException($"Unsupported .archlens.yaml version '{config.Version}'. Supported version: 1.");
        }

        yamlRootNamespace = string.IsNullOrWhiteSpace(config.RootNamespace) ? null : config.RootNamespace.Trim();
        fileFingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(yamlContent)));
        var effectiveRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOverride)
            ? rootNamespaceOverride.Trim()
            : config.RootNamespace;

        var rules = new List<IArchitectureRule>();
        var globalExclude = ValidatePatternList(config.Exclude, "top-level 'exclude'");
        var layerMapping = NormalizeLayerMapping(config.Layers);
        var globalAcks = AcknowledgeEntry.ParseDeadCode(config.Acknowledge);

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

        var canonicalPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var presetName in presetNames)
        {
            var resolved = ArchitecturePresets.TryResolvePresetId(presetName, out var canonical)
                ? canonical
                : presetName;
            if (canonicalPresets.Add(resolved))
            {
                rules = ArchitecturePresets.MergeRulesById(rules, ArchitecturePresets.CreateRules(presetName, effectiveRootNs, layerMapping, globalExclude));
            }
        }
        effectivePresets = canonicalPresets.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

        var index = 1;
        var customRules = new List<IArchitectureRule>();
        var seenCustomRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in config.Rules ?? [])
        {
            if (entry is null)
            {
                throw new InvalidOperationException($"Rule entry #{index} in 'rules:' is null or empty. Remove the empty list item or define a valid rule object.");
            }
            var id = string.IsNullOrWhiteSpace(entry.Id) ? $"RULE-{index:D3}" : entry.Id.Trim();
            if (!seenCustomRuleIds.Add(id))
            {
                throw new InvalidOperationException($"Duplicate rule id '{id}' in 'rules:'. Each rule entry in a rules file must have a unique id.");
            }
            var name = string.IsNullOrWhiteSpace(entry.Name) ? id : entry.Name;
            var description = entry.Description ?? string.Empty;
            var severity = ParseSeverity(entry.Severity);
            var type = (entry.Type ?? string.Empty).Trim().ToLowerInvariant();
            var includeEfAndGenerated = entry.IncludeEfAndGenerated
                ?? entry.IncludeGeneratedOrEf
                ?? entry.IncludeInfrastructure
                ?? false;

            if (entry.Acknowledge is { Count: > 0 } &&
                type is not ("max_metric" or "god_class" or "no_dead_code"))
            {
                throw new InvalidOperationException(
                    $"Rule '{id}' ({type}) does not support 'acknowledge:'. Acknowledgements are only supported on 'max_metric', 'god_class', and 'no_dead_code' rules.");
            }

            IArchitectureRule rule = type switch
            {
                "forbid_dependency" => BuildForbidDependencyRule(id, name, description, severity, entry, globalExclude),

                "allow_only_dependencies" => BuildAllowOnlyDependenciesRule(id, name, description, severity, entry, globalExclude),

                "no_cycles" => BuildNoCyclesRule(id, name, description, severity, entry),

                "max_metric" => BuildMaxMetricRule(id, name, description, severity, entry, globalExclude, includeEfAndGenerated),

                "god_class" => BuildGodClassRule(id, name, description, severity, entry, globalExclude, includeEfAndGenerated),

                "naming_convention" => BuildNamingConventionRule(id, name, description, severity, entry, globalExclude),

                "no_captive_dependencies" => new NoCaptiveDependenciesRule(
                    id, name, description, severity),

                "no_dead_code" => BuildNoDeadCodeRule(id, name, description, severity, entry, globalAcks, globalExclude),

                "slice_isolation" => BuildSliceIsolationRule(id, name, description, severity, entry, effectiveRootNs, globalExclude),

                _ => throw new InvalidOperationException(
                    $"Unsupported rule type '{entry.Type}' in rule '{id}'. Supported types: forbid_dependency, allow_only_dependencies, no_cycles, max_metric, god_class, naming_convention, no_captive_dependencies, no_dead_code, slice_isolation.")
            };

            customRules.Add(rule);
            index++;
        }

        // Reject cross-type rule ID collisions against active presets (e.g. a custom max_metric rule accidentally
        // reusing CLEAN-001 from forbid_dependency), while still allowing same-type overrides to tune severity/exclusions.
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

    private static ForbidDependencyRule BuildForbidDependencyRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry, List<string>? globalExclude)
    {
        if (entry.Exclude is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Rule '{id}' (forbid_dependency) does not support 'exclude:'. Use 'exclude_from:' (or 'exclude_from_project'/'exclude_from_projects') to exclude source types/projects.");
        }

        var fromProjects = CombinePatterns(entry.FromProject, ValidatePatternList(entry.FromProjects?.Items, $"rule '{id}' ('from_projects')"));
        var toProjects = CombinePatterns(entry.ToProject, ValidatePatternList(entry.ToProjects?.Items, $"rule '{id}' ('to_projects')"));
        var excludeFromProjects = CombinePatterns(entry.ExcludeFromProject, ValidatePatternList(entry.ExcludeFromProjects?.Items, $"rule '{id}' ('exclude_from_projects')"));
        var toPatterns = ValidatePatternList(entry.To?.Items, $"rule '{id}' ('to')") ?? [];
        var ruleExcludeFrom = ValidatePatternList(entry.ExcludeFrom?.Items, $"rule '{id}' ('exclude_from')");
        var mergedExcludeFrom = MergeExcludes(globalExclude, ruleExcludeFrom);

        if (string.IsNullOrWhiteSpace(entry.From) && (fromProjects is null || fromProjects.Count == 0))
        {
            throw new InvalidOperationException($"Rule '{id}' (forbid_dependency) requires 'from' or 'from_project'/'from_projects'.");
        }
        if (toPatterns.Count == 0 && (toProjects is null || toProjects.Count == 0))
        {
            throw new InvalidOperationException($"Rule '{id}' (forbid_dependency) requires at least one entry in 'to' or 'to_project'/'to_projects'.");
        }

        var trimmedFrom = string.IsNullOrWhiteSpace(entry.From) ? null : entry.From.Trim();
        ValidateGlobs(id, [trimmedFrom], fromProjects, toPatterns, toProjects, mergedExcludeFrom, excludeFromProjects);
        return new ForbidDependencyRule(
            id, name, description, severity,
            trimmedFrom ?? "*",
            toPatterns,
            mergedExcludeFrom,
            fromProjects,
            toProjects,
            excludeFromProjects);
    }

    private static AllowOnlyDependenciesRule BuildAllowOnlyDependenciesRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry, List<string>? globalExclude)
    {
        if (entry.Exclude is { Count: > 0 } || entry.ExcludeFrom?.Items is { Count: > 0 } ||
            !string.IsNullOrWhiteSpace(entry.ExcludeFromProject) || entry.ExcludeFromProjects?.Items is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Rule '{id}' (allow_only_dependencies) does not support 'exclude:' or 'exclude_from:'. Narrow 'from' / 'from_project' or use 'forbid_dependency' for exclusions.");
        }

        var fromProjects = CombinePatterns(entry.FromProject, ValidatePatternList(entry.FromProjects?.Items, $"rule '{id}' ('from_projects')"));
        var allowed = ValidatePatternList((entry.Allow ?? entry.To)?.Items, $"rule '{id}' ('allow')") ?? [];

        if (string.IsNullOrWhiteSpace(entry.From) && (fromProjects is null || fromProjects.Count == 0))
        {
            throw new InvalidOperationException($"Rule '{id}' (allow_only_dependencies) requires 'from' or 'from_project'/'from_projects'.");
        }
        if (allowed.Count == 0)
        {
            throw new InvalidOperationException($"Rule '{id}' (allow_only_dependencies) requires at least one entry in 'allow'.");
        }

        var trimmedFrom = string.IsNullOrWhiteSpace(entry.From) ? null : entry.From.Trim();
        ValidateGlobs(id, [trimmedFrom], fromProjects, allowed, globalExclude);
        return new AllowOnlyDependenciesRule(id, name, description, severity, trimmedFrom ?? "*", allowed, fromProjects, globalExclude);
    }

    private static NoCyclesRule BuildNoCyclesRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry)
    {
        var trimmedTarget = string.IsNullOrWhiteSpace(entry.Target) ? null : entry.Target.Trim();
        GlobMatcher.ValidatePattern(trimmedTarget, $"rule '{id}'");
        return new NoCyclesRule(
            id, name, description, severity,
            ParseScope(entry.Scope),
            trimmedTarget,
            excludeMigrations: !(entry.IncludeMigrations ?? false),
            crossProjectOnly: entry.CrossProjectOnly ?? false,
            excludeParentChild: !(entry.IncludeParentChild ?? false));
    }

    private static MaxMetricRule BuildMaxMetricRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry,
        List<string>? globalExclude, bool includeEfAndGenerated)
    {
        if (string.IsNullOrWhiteSpace(entry.Metric))
        {
            throw new InvalidOperationException($"Rule '{id}' (max_metric) requires 'metric' (e.g. 'max_method_cyclomatic_complexity', 'lcom4', 'efferent_coupling').");
        }
        if (!entry.Threshold.HasValue || !double.IsFinite(entry.Threshold.Value))
        {
            throw new InvalidOperationException($"Rule '{id}' (max_metric) requires a finite numeric 'threshold'.");
        }

        var scope = string.IsNullOrWhiteSpace(entry.Scope) ? NodeKind.Type : ParseScope(entry.Scope);
        if (scope is not (NodeKind.Type or NodeKind.Method))
        {
            throw new InvalidOperationException($"Rule '{id}' (max_metric) does not support scope '{entry.Scope}'. Supported scopes: type, method.");
        }

        var normalizedMetric = entry.Metric.Trim().ToLowerInvariant();
        if (scope == NodeKind.Method && normalizedMetric is "lcom4" or "cohesion" or "constructor_params" or "ctor_params" or "ctor")
        {
            throw new InvalidOperationException($"Rule '{id}' (max_metric): metric '{entry.Metric.Trim()}' is only defined at type scope (not scope='method'). Change scope to 'type'.");
        }

        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target], excludes);
        return new MaxMetricRule(
            id, name, description, severity,
            entry.Metric.Trim(),
            entry.Threshold.Value,
            entry.Target,
            scope,
            excludeEfAndGenerated: !includeEfAndGenerated,
            excludePatterns: excludes)
        {
            Acknowledgements = AcknowledgeEntry.ParseMetrics(entry.Acknowledge, id, godClass: false)
        };
    }

    private static GodClassRule BuildGodClassRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry,
        List<string>? globalExclude, bool includeEfAndGenerated)
    {
        if (entry.MaxLines is < 0 || entry.MaxComplexity is < 0 || entry.MaxCoupling is < 0)
        {
            throw new InvalidOperationException($"Rule '{id}' (god_class) thresholds ('max_lines', 'max_complexity', 'max_coupling') must be non-negative.");
        }
        if (entry.MinConditions.HasValue && (entry.MinConditions.Value < 1 || entry.MinConditions.Value > 3))
        {
            throw new InvalidOperationException($"Rule '{id}' (god_class) 'min_conditions' must be between 1 and 3 (received {entry.MinConditions.Value}).");
        }

        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target], excludes);
        return new GodClassRule(
            id, name, description, severity,
            maxLines: entry.MaxLines ?? 500,
            maxComplexity: entry.MaxComplexity ?? 50,
            maxCoupling: entry.MaxCoupling ?? 20,
            minConditions: entry.MinConditions ?? 3,
            targetPatterns: string.IsNullOrWhiteSpace(entry.Target) ? null : [entry.Target],
            excludePatterns: excludes,
            excludeEfAndGenerated: !includeEfAndGenerated)
        {
            Acknowledgements = AcknowledgeEntry.ParseMetrics(entry.Acknowledge, id, godClass: true)
        };
    }

    private static NamingConventionRule BuildNamingConventionRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry, List<string>? globalExclude)
    {
        if (string.IsNullOrWhiteSpace(entry.Pattern))
        {
            throw new InvalidOperationException($"Rule '{id}' (naming_convention) requires 'pattern' (e.g. 'I*', '*Service').");
        }

        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target, entry.Pattern], excludes);
        return new NamingConventionRule(
            id, name, description, severity,
            entry.Target ?? "*",
            entry.Pattern.Trim(),
            ParseTypeKind(entry.TypeKind),
            excludes);
    }

    private static NoDeadCodeRule BuildNoDeadCodeRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry,
        IReadOnlyList<DeadCodeAcknowledgement> globalAcks, List<string>? globalExclude)
    {
        if (!string.IsNullOrWhiteSpace(entry.Profile))
        {
            var p = entry.Profile.Trim().ToLowerInvariant();
            if (p is not ("auto" or "app" or "lib" or "strict"))
            {
                throw new InvalidOperationException($"Rule '{id}' (no_dead_code) has invalid profile '{entry.Profile}'. Supported profiles: 'auto', 'app', 'lib', 'strict'.");
            }
        }

        var scope = ParseScope(entry.Scope ?? "type");
        if (scope is not (NodeKind.Type or NodeKind.Method))
        {
            throw new InvalidOperationException($"Rule '{id}' (no_dead_code) does not support scope '{entry.Scope}'. Supported scopes: type, method.");
        }

        var effectiveProfile = !string.IsNullOrWhiteSpace(entry.Profile)
            ? entry.Profile
            : (entry.TreatPublicApiAsEntryPoint.HasValue ? null : "auto");
        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target], excludes);
        return new NoDeadCodeRule(
            id, name, description, severity,
            scope,
            entry.TreatPublicApiAsEntryPoint ?? true,
            entry.Target,
            effectiveProfile,
            MergeAcknowledgements(globalAcks, AcknowledgeEntry.ParseDeadCode(entry.Acknowledge)),
            excludes,
            treatPublicApiOverride: entry.TreatPublicApiAsEntryPoint);
    }

    private static SliceIsolationRule BuildSliceIsolationRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry, string? rootNamespace, List<string>? globalExclude)
    {
        if (string.IsNullOrWhiteSpace(entry.Segment))
        {
            throw new InvalidOperationException($"Rule '{id}' (slice_isolation) requires 'segment' (e.g. 'Features' or 'Modules').");
        }

        IReadOnlyList<string> effectiveAllowed = entry.Allow is null
            ? ["Contracts", "Public", "IntegrationEvents", "Abstractions"]
            : (entry.Allow.Items.Count == 0 ? [] : ValidatePatternList(entry.Allow.Items, $"rule '{id}' ('allow')") ?? []);
        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, excludes);
        return new SliceIsolationRule(
            id, name, description, severity,
            entry.Segment.Trim(),
            effectiveAllowed,
            rootNamespace,
            excludePatterns: excludes);
    }

    private static List<string>? ValidatePatternList(IReadOnlyList<string?>? patterns, string context)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return null;
        }

        var cleaned = new List<string>(patterns.Count);
        for (var i = 0; i < patterns.Count; i++)
        {
            var item = patterns[i];
            if (string.IsNullOrWhiteSpace(item))
            {
                throw new InvalidOperationException($"Entry #{i + 1} in {context} is null or empty. Remove the empty list item or provide a non-empty pattern.");
            }
            var trimmed = item.Trim();
            GlobMatcher.ValidatePattern(trimmed, context);
            cleaned.Add(trimmed);
        }
        return cleaned;
    }

    private static void ValidateGlobs(string ruleId, params IEnumerable<string?>?[] groups)
    {
        foreach (var group in groups)
        {
            if (group is null) continue;
            foreach (var pattern in group)
            {
                GlobMatcher.ValidatePattern(pattern, $"rule '{ruleId}'");
            }
        }
    }

    private static string FormatYamlError(YamlDotNet.Core.YamlException ex, string? path)
    {
        var locationPrefix = string.IsNullOrWhiteSpace(path)
            ? $"Invalid YAML at line {ex.Start.Line}, column {ex.Start.Column}"
            : $"Invalid YAML in rules file '{path}' at line {ex.Start.Line}, column {ex.Start.Column}";

        // Walk inner exception chain when YamlDotNet wraps the real cause behind "Exception during deserialization"
        var effectiveMessage = ex.Message;
        var inner = ex.InnerException;
        while (inner is not null)
        {
            if (effectiveMessage.Contains("Exception during deserialization", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(inner.Message))
            {
                effectiveMessage = inner.Message;
            }
            inner = inner.InnerException;
        }

        var detail = SanitizeYamlDotNetMessage(effectiveMessage);
        if (ex.InnerException is FormatException fex && !string.IsNullOrWhiteSpace(fex.Message) &&
            !detail.Contains(fex.Message, StringComparison.Ordinal))
        {
            detail = $"{detail} ({fex.Message})";
        }

        var listHint = effectiveMessage.Contains("System.String", StringComparison.Ordinal) &&
                       effectiveMessage.Contains("deserialize", StringComparison.OrdinalIgnoreCase)
            ? " Hint: use 'presets:' (plural list) for multiple presets, or 'from_projects:' / 'to_projects:' / 'exclude_from_projects:' for project lists (singular keys expect a single string)."
            : string.Empty;

        return $"{locationPrefix}: {detail}{listHint}";
    }

    private static string SanitizeYamlDotNetMessage(string message)
    {
        const string marker = "No node deserializer was able to deserialize the node into type ";
        var idx = message.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            var typeSpec = message[(idx + marker.Length)..].Trim();
            var expected = DescribeExpectedYamlType(typeSpec);
            return $"Invalid value type: expected {expected}.";
        }

        const string castMarker = "Invalid cast from '";
        var castIdx = message.IndexOf(castMarker, StringComparison.Ordinal);
        if (castIdx >= 0)
        {
            var toIdx = message.IndexOf("' to '", castIdx, StringComparison.Ordinal);
            if (toIdx > castIdx)
            {
                var fromSpec = message[(castIdx + castMarker.Length)..toIdx];
                var toSpec = message[(toIdx + 6)..].TrimEnd('.', '\'');
                return $"Invalid value type: expected {DescribeExpectedYamlType(toSpec)} (got {DescribeExpectedYamlType(fromSpec)}).";
            }
        }

        const string notFoundPrefix = "Property '";
        const string notFoundMarker = "' not found on type '";
        if (message.StartsWith(notFoundPrefix, StringComparison.Ordinal))
        {
            var markerIdx = message.IndexOf(notFoundMarker, notFoundPrefix.Length, StringComparison.Ordinal);
            if (markerIdx > notFoundPrefix.Length)
            {
                var propName = message[notFoundPrefix.Length..markerIdx];
                return $"Unknown YAML key '{propName}'. Check docs/rules-format.md (or archlens://rules/reference) for supported keys.";
            }
        }

        if (message.Contains("Expected 'SequenceStart'", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid value type: expected a YAML list (e.g. ['item1', 'item2']).";
        }

        if (message.Contains("Expected 'MappingStart'", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid value type: expected a YAML mapping (key: value).";
        }

        if (message.Contains("Expected 'Scalar'", StringComparison.OrdinalIgnoreCase))
        {
            return "Invalid value type: expected a single scalar value (string, number, or boolean).";
        }

        // Strip assembly-qualified CLR metadata if YamlDotNet includes it in other exception messages
        var versionIdx = message.IndexOf(", Version=", StringComparison.Ordinal);
        if (versionIdx > 0)
        {
            var assemblyComma = message.LastIndexOf(',', versionIdx - 1);
            if (assemblyComma > 0)
            {
                return message[..assemblyComma].TrimEnd() + ".";
            }
        }

        return message;
    }

    private static string DescribeExpectedYamlType(string clrTypeSpec)
    {
        if (clrTypeSpec.Contains("System.Int32", StringComparison.Ordinal) ||
            clrTypeSpec.Contains("System.Int64", StringComparison.Ordinal))
        {
            return "an integer";
        }
        if (clrTypeSpec.Contains("System.Double", StringComparison.Ordinal) ||
            clrTypeSpec.Contains("System.Single", StringComparison.Ordinal) ||
            clrTypeSpec.Contains("System.Decimal", StringComparison.Ordinal))
        {
            return "a number";
        }
        if (clrTypeSpec.Contains("System.Boolean", StringComparison.Ordinal))
        {
            return "a boolean (true or false)";
        }
        if (clrTypeSpec.Contains("System.Collections.Generic.List", StringComparison.Ordinal))
        {
            return "a YAML list";
        }
        if (clrTypeSpec.Contains("System.Collections.Generic.Dictionary", StringComparison.Ordinal))
        {
            return "a YAML mapping";
        }
        if (clrTypeSpec.Contains("System.String", StringComparison.Ordinal))
        {
            return "a string";
        }
        return "a valid YAML value";
    }

    private static RuleSeverity ParseSeverity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return RuleSeverity.Error;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "error" or "err" => RuleSeverity.Error,
            "warning" or "warn" => RuleSeverity.Warning,
            "info" or "information" or "note" => RuleSeverity.Info,
            _ => throw new InvalidOperationException($"Invalid severity '{raw}'. Supported values: error, warning, info.")
        };
    }

    private static NodeKind ParseScope(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return NodeKind.Namespace;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "project" => NodeKind.Project,
            "namespace" => NodeKind.Namespace,
            "type" => NodeKind.Type,
            "method" => NodeKind.Method,
            _ => throw new InvalidOperationException($"Invalid scope '{raw}'. Supported values: project, namespace, type, method.")
        };
    }

    private static TypeKind? ParseTypeKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (!int.TryParse(trimmed, out _) &&
            Enum.TryParse<TypeKind>(trimmed, ignoreCase: true, out var kind) &&
            Enum.IsDefined(typeof(TypeKind), kind) &&
            kind != TypeKind.Unknown)
        {
            return kind;
        }

        throw new InvalidOperationException($"Invalid type_kind '{raw}'. Supported values: class, interface, struct, record, enum, delegate.");
    }

    private static List<string>? CombinePatterns(string? single, List<string>? list)
    {
        if (string.IsNullOrWhiteSpace(single) && (list is null || list.Count == 0))
        {
            return null;
        }

        var combined = new List<string>();
        if (!string.IsNullOrWhiteSpace(single))
        {
            combined.Add(single.Trim());
        }
        if (list is not null)
        {
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    combined.Add(item.Trim());
                }
            }
        }
        return combined.Count > 0 ? combined : null;
    }

    private static List<string>? MergeExcludes(List<string>? globalExcludes, List<string>? ruleExcludes)
    {
        if ((globalExcludes is null || globalExcludes.Count == 0) &&
            (ruleExcludes is null || ruleExcludes.Count == 0))
        {
            return null;
        }

        var merged = new List<string>();
        if (globalExcludes is not null) merged.AddRange(globalExcludes);
        if (ruleExcludes is not null) merged.AddRange(ruleExcludes);
        return merged;
    }

    private static readonly Dictionary<string, string> LayerKeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["infra"] = "infrastructure",
        ["data"] = "infrastructure",
        ["storage"] = "infrastructure",
        ["adapters"] = "infrastructure",
        ["clients"] = "infrastructure",
        ["external"] = "infrastructure",
        ["app"] = "application",
        ["usecases"] = "application",
        ["appservices"] = "application",
        ["ui"] = "presentation",
        ["shell"] = "presentation",
        ["cli"] = "presentation",
        ["host"] = "presentation",
        ["server"] = "presentation",
        ["bot"] = "presentation",
        ["endpoints"] = "presentation",
        ["pages"] = "presentation",
        ["mcp"] = "presentation",
        ["core"] = "domain",
        ["model"] = "domain",
        ["models"] = "domain",
        ["entities"] = "domain",
        ["buildingblocks"] = "buildingblocks"
    };

    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? NormalizeLayerMapping(
        Dictionary<string, StringOrList?>? layers)
    {
        if (layers is null || layers.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var seenRawKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, values) in layers)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var trimmedKey = key.Trim();
            var normalizedRawKey = trimmedKey.Replace("_", string.Empty, StringComparison.Ordinal);
            if (!seenRawKeys.Add(normalizedRawKey))
            {
                throw new InvalidOperationException(
                    $"Duplicate layer key '{trimmedKey}' in 'layers:' (layer names are case-insensitive). Combine all patterns under a single '{trimmedKey.ToLowerInvariant()}:' entry.");
            }

            if (values is null)
            {
                continue;
            }

            var cleaned = ValidatePatternList(values.Items, $"layers.{trimmedKey}");
            if (cleaned is not { Count: > 0 })
            {
                continue;
            }

            var targetKey = LayerKeyAliases.TryGetValue(normalizedRawKey, out var aliased)
                ? aliased
                : trimmedKey;

            if (!map.TryGetValue(targetKey, out var existing))
            {
                map[targetKey] = cleaned;
            }
            else
            {
                foreach (var p in cleaned)
                {
                    if (!existing.Contains(p, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Add(p);
                    }
                }
            }
        }

        return map.Count > 0
            ? map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase)
            : null;
    }

    private static IReadOnlyList<DeadCodeAcknowledgement>? MergeAcknowledgements(
        IReadOnlyList<DeadCodeAcknowledgement> globalAcks,
        IReadOnlyList<DeadCodeAcknowledgement> ruleAcks)
    {
        if (globalAcks.Count == 0 && ruleAcks.Count == 0)
        {
            return null;
        }

        var merged = new List<DeadCodeAcknowledgement>(globalAcks.Count + ruleAcks.Count);
        merged.AddRange(globalAcks);
        merged.AddRange(ruleAcks);
        return merged;
    }

    private sealed class ArchLensYamlConfig
    {
        public int Version { get; set; } = 1;
        public string? Preset { get; set; }
        public List<string>? Presets { get; set; }
        public string? RootNamespace { get; set; }
        public Dictionary<string, StringOrList?>? Layers { get; set; }
        public List<string>? Exclude { get; set; }
        public List<AcknowledgeEntry>? Acknowledge { get; set; }
        public List<RuleEntry>? Rules { get; set; }
    }

    private sealed class AcknowledgeEntry
    {
        public string? Symbol { get; set; }
        public string? Reason { get; set; }
        public double? MaxValue { get; set; }
        public int? MaxLines { get; set; }
        public int? MaxComplexity { get; set; }
        public int? MaxCoupling { get; set; }

        public static IReadOnlyList<DeadCodeAcknowledgement> ParseDeadCode(List<AcknowledgeEntry>? entries)
        {
            if (entries is null || entries.Count == 0)
            {
                return [];
            }

            var result = new List<DeadCodeAcknowledgement>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var symbol = ParseAcknowledgementSymbol(e, i);
                if (e.MaxValue.HasValue || e.MaxLines.HasValue || e.MaxComplexity.HasValue || e.MaxCoupling.HasValue)
                {
                    throw new InvalidOperationException("Acknowledgement limits are only supported on 'max_metric' and 'god_class' rules.");
                }
                result.Add(new DeadCodeAcknowledgement(symbol, e.Reason?.Trim() ?? string.Empty));
            }
            return result;
        }

        public static IReadOnlyList<MetricAcknowledgement> ParseMetrics(
            List<AcknowledgeEntry>? entries, string ruleId, bool godClass)
        {
            if (entries is not { Count: > 0 }) return [];

            var result = new List<MetricAcknowledgement>(entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var symbol = ParseAcknowledgementSymbol(entry, i);
                if (string.IsNullOrWhiteSpace(entry.Reason))
                {
                    throw new InvalidOperationException($"Entry #{i + 1} in 'acknowledge:' for rule '{ruleId}' requires a non-empty 'reason'.");
                }
                if (godClass)
                {
                    if (entry.MaxValue.HasValue || entry.MaxLines is < 0 || entry.MaxComplexity is < 0 || entry.MaxCoupling is < 0)
                    {
                        throw new InvalidOperationException($"Acknowledgements for rule '{ruleId}' accept non-negative 'max_lines', 'max_complexity', and 'max_coupling' limits.");
                    }
                }
                else if (entry.MaxLines.HasValue || entry.MaxComplexity.HasValue || entry.MaxCoupling.HasValue ||
                         (entry.MaxValue is { } value && !double.IsFinite(value)))
                {
                    throw new InvalidOperationException($"Acknowledgements for rule '{ruleId}' accept a finite 'max_value' limit.");
                }

                result.Add(new MetricAcknowledgement(
                    symbol, entry.Reason.Trim(), entry.MaxValue, entry.MaxLines, entry.MaxComplexity, entry.MaxCoupling));
            }
            return result;
        }

        private static string ParseAcknowledgementSymbol(AcknowledgeEntry? entry, int index)
        {
            if (entry is null)
            {
                throw new InvalidOperationException($"Entry #{index + 1} in 'acknowledge:' is null or empty. Each entry must be an object with 'symbol' and 'reason'.");
            }
            if (string.IsNullOrWhiteSpace(entry.Symbol))
            {
                throw new InvalidOperationException($"Entry #{index + 1} in 'acknowledge:' is missing required field 'symbol'.");
            }
            var symbol = entry.Symbol.Trim();
            GlobMatcher.ValidatePattern(symbol, "'acknowledge.symbol'");
            return symbol;
        }
    }

    private sealed class RuleEntry
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Severity { get; set; }
        public string? Type { get; set; }
        public string? From { get; set; }
        public string? FromProject { get; set; }
        public StringOrList? FromProjects { get; set; }
        public StringOrList? To { get; set; }
        public string? ToProject { get; set; }
        public StringOrList? ToProjects { get; set; }
        public StringOrList? Allow { get; set; }
        public StringOrList? ExcludeFrom { get; set; }
        public string? ExcludeFromProject { get; set; }
        public StringOrList? ExcludeFromProjects { get; set; }
        public List<string>? Exclude { get; set; }
        public string? Scope { get; set; }
        public string? Metric { get; set; }
        public double? Threshold { get; set; }
        public int? MaxLines { get; set; }
        public int? MaxComplexity { get; set; }
        public int? MaxCoupling { get; set; }
        public int? MinConditions { get; set; }
        public string? Target { get; set; }
        public string? Pattern { get; set; }
        public string? TypeKind { get; set; }
        public bool? TreatPublicApiAsEntryPoint { get; set; }
        public string? Profile { get; set; }
        public string? Segment { get; set; }
        public bool? CrossProjectOnly { get; set; }
        public bool? IncludeMigrations { get; set; }
        public bool? IncludeParentChild { get; set; }
        public bool? IncludeEfAndGenerated { get; set; }
        public bool? IncludeGeneratedOrEf { get; set; }
        public bool? IncludeInfrastructure { get; set; }
        public List<AcknowledgeEntry>? Acknowledge { get; set; }
    }

    private sealed class StringOrList(List<string?> items)
    {
        public List<string?> Items { get; } = items;
    }

    private sealed class StringOrListTypeConverter : IYamlTypeConverter
    {
        public bool Accepts(Type type) => type == typeof(StringOrList);

        public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            if (parser.TryConsume<Scalar>(out var scalar))
            {
                if (IsPlainNull(scalar))
                {
                    return null;
                }
                return new StringOrList([scalar.Value]);
            }

            if (parser.TryConsume<SequenceStart>(out _))
            {
                var items = new List<string?>();
                while (!parser.TryConsume<SequenceEnd>(out _))
                {
                    if (parser.TryConsume<Scalar>(out var itemScalar))
                    {
                        items.Add(IsPlainNull(itemScalar) ? null : itemScalar.Value);
                    }
                    else
                    {
                        var current = parser.Current;
                        throw new YamlException(
                            current?.Start ?? Mark.Empty,
                            current?.End ?? Mark.Empty,
                            "Invalid value type: expected a string item inside YAML list.");
                    }
                }
                return new StringOrList(items);
            }

            var errNode = parser.Current;
            throw new YamlException(
                errNode?.Start ?? Mark.Empty,
                errNode?.End ?? Mark.Empty,
                "Invalid value type: expected a string or YAML list.");
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
            throw new NotSupportedException();

        private static bool IsPlainNull(Scalar scalar) =>
            scalar.Style == ScalarStyle.Plain &&
            (string.IsNullOrEmpty(scalar.Value) ||
             scalar.Value is "~" or "null" or "Null" or "NULL");
    }
}

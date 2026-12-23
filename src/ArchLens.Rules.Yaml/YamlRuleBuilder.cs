using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Rules.Yaml;

internal static class YamlRuleBuilder
{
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

    public static IArchitectureRule BuildRule(
        int index,
        RuleEntry? entry,
        string? effectiveRootNs,
        IReadOnlyList<DeadCodeAcknowledgement> globalAcks,
        List<string>? globalExclude,
        HashSet<string> seenCustomRuleIds)
    {
        var id = ResolveRuleId(entry, index, seenCustomRuleIds);
        var rule = entry!;
        var name = string.IsNullOrWhiteSpace(rule.Name) ? id : rule.Name;
        var description = rule.Description ?? string.Empty;
        var severity = ParseSeverity(rule.Severity);
        var type = (rule.Type ?? string.Empty).Trim().ToLowerInvariant();
        var includeEfAndGenerated = ResolveIncludeEfAndGenerated(rule);
        ValidateAcknowledgements(id, type, rule);

        return BuildTypedRule(
            id, name, description, severity, type, rule,
            effectiveRootNs, globalAcks, globalExclude, includeEfAndGenerated);
    }

    private static string ResolveRuleId(RuleEntry? entry, int index, HashSet<string> seenCustomRuleIds)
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
        return id;
    }

    private static bool ResolveIncludeEfAndGenerated(RuleEntry entry) =>
        entry.IncludeEfAndGenerated
        ?? entry.IncludeGeneratedOrEf
        ?? entry.IncludeInfrastructure
        ?? false;

    private static void ValidateAcknowledgements(string id, string type, RuleEntry entry)
    {
        if (entry.Acknowledge is { Count: > 0 } &&
            type is not ("max_metric" or "god_class" or "no_dead_code"))
        {
            throw new InvalidOperationException(
                $"Rule '{id}' ({type}) does not support 'acknowledge:'. Acknowledgements are only supported on 'max_metric', 'god_class', and 'no_dead_code' rules.");
        }
    }

    private static IArchitectureRule BuildTypedRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        string type,
        RuleEntry entry,
        string? effectiveRootNs,
        IReadOnlyList<DeadCodeAcknowledgement> globalAcks,
        List<string>? globalExclude,
        bool includeEfAndGenerated) => type switch
    {
        "forbid_dependency" => BuildForbidDependencyRule(id, name, description, severity, entry, globalExclude),
        "allow_only_dependencies" => BuildAllowOnlyDependenciesRule(id, name, description, severity, entry, globalExclude),
        "no_cycles" => BuildNoCyclesRule(id, name, description, severity, entry),
        "max_metric" => BuildMaxMetricRule(id, name, description, severity, entry, globalExclude, includeEfAndGenerated),
        "god_class" => BuildGodClassRule(id, name, description, severity, entry, globalExclude, includeEfAndGenerated),
        "naming_convention" => BuildNamingConventionRule(id, name, description, severity, entry, globalExclude),
        "no_captive_dependencies" => new NoCaptiveDependenciesRule(id, name, description, severity),
        "no_dead_code" => BuildNoDeadCodeRule(id, name, description, severity, entry, globalAcks, globalExclude),
        "slice_isolation" => BuildSliceIsolationRule(id, name, description, severity, entry, effectiveRootNs, globalExclude),
        _ => throw new InvalidOperationException(
            $"Unsupported rule type '{entry.Type}' in rule '{id}'. Supported types: forbid_dependency, allow_only_dependencies, no_cycles, max_metric, god_class, naming_convention, no_captive_dependencies, no_dead_code, slice_isolation.")
    };

    public static List<string>? ValidatePatternList(IReadOnlyList<string?>? patterns, string context)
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

    public static List<string>? MergeExcludes(List<string>? globalExcludes, List<string>? ruleExcludes)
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

    public static IReadOnlyList<DeadCodeAcknowledgement>? MergeAcknowledgements(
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

    public static NodeKind ParseScope(string? raw)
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

    public static IReadOnlyDictionary<string, IReadOnlyList<string>>? NormalizeLayerMapping(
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
            AddLayerEntry(key, values, seenRawKeys, map);
        }

        return map.Count > 0
            ? map.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase)
            : null;
    }

    private static void AddLayerEntry(
        string key,
        StringOrList? values,
        HashSet<string> seenRawKeys,
        Dictionary<string, List<string>> map)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var trimmedKey = key.Trim();
        var normalizedRawKey = trimmedKey.Replace("_", string.Empty, StringComparison.Ordinal);
        if (!seenRawKeys.Add(normalizedRawKey))
        {
            throw new InvalidOperationException(
                $"Duplicate layer key '{trimmedKey}' in 'layers:' (layer names are case-insensitive). Combine all patterns under a single '{trimmedKey.ToLowerInvariant()}:' entry.");
        }

        var cleaned = values is null ? null : ValidatePatternList(values.Items, $"layers.{trimmedKey}");
        if (cleaned is not { Count: > 0 })
        {
            return;
        }

        var targetKey = LayerKeyAliases.TryGetValue(normalizedRawKey, out var aliased)
            ? aliased
            : trimmedKey;

        if (!map.TryGetValue(targetKey, out var existing))
        {
            map[targetKey] = cleaned;
            return;
        }

        foreach (var p in cleaned)
        {
            if (!existing.Contains(p, StringComparer.OrdinalIgnoreCase))
            {
                existing.Add(p);
            }
        }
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
        var mergedExcludeFrom = MergeExcludes(globalExclude, ValidatePatternList(entry.ExcludeFrom?.Items, $"rule '{id}' ('exclude_from')"));

        ValidateForbidEndpoints(id, entry.From, fromProjects, toPatterns, toProjects);
        var trimmedFrom = string.IsNullOrWhiteSpace(entry.From) ? null : entry.From.Trim();
        ValidateGlobs(id, [trimmedFrom], fromProjects, toPatterns, toProjects, mergedExcludeFrom, excludeFromProjects);
        return new ForbidDependencyRule(
            id, name, description, severity, trimmedFrom ?? "*", toPatterns,
            mergedExcludeFrom, fromProjects, toProjects, excludeFromProjects);
    }

    private static void ValidateForbidEndpoints(
        string id, string? from, List<string>? fromProjects, List<string> toPatterns, List<string>? toProjects)
    {
        if (string.IsNullOrWhiteSpace(from) && (fromProjects is null || fromProjects.Count == 0))
            throw new InvalidOperationException($"Rule '{id}' (forbid_dependency) requires 'from' or 'from_project'/'from_projects'.");
        if (toPatterns.Count == 0 && (toProjects is null || toProjects.Count == 0))
            throw new InvalidOperationException($"Rule '{id}' (forbid_dependency) requires at least one entry in 'to' or 'to_project'/'to_projects'.");
    }

    private static AllowOnlyDependenciesRule BuildAllowOnlyDependenciesRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry, List<string>? globalExclude)
    {
        EnsureNoAllowOnlyExcludes(id, entry);
        var fromProjects = CombinePatterns(entry.FromProject, ValidatePatternList(entry.FromProjects?.Items, $"rule '{id}' ('from_projects')"));
        var allowed = ValidatePatternList((entry.Allow ?? entry.To)?.Items, $"rule '{id}' ('allow')") ?? [];

        ValidateAllowOnlyEndpoints(id, entry.From, fromProjects, allowed);
        var trimmedFrom = string.IsNullOrWhiteSpace(entry.From) ? null : entry.From.Trim();
        ValidateGlobs(id, [trimmedFrom], fromProjects, allowed, globalExclude);
        return new AllowOnlyDependenciesRule(id, name, description, severity, trimmedFrom ?? "*", allowed, fromProjects, globalExclude);
    }

    private static void EnsureNoAllowOnlyExcludes(string id, RuleEntry entry)
    {
        if (entry.Exclude is { Count: > 0 } || entry.ExcludeFrom?.Items is { Count: > 0 } ||
            !string.IsNullOrWhiteSpace(entry.ExcludeFromProject) || entry.ExcludeFromProjects?.Items is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Rule '{id}' (allow_only_dependencies) does not support 'exclude:' or 'exclude_from:'. Narrow 'from' / 'from_project' or use 'forbid_dependency' for exclusions.");
        }
    }

    private static void ValidateAllowOnlyEndpoints(string id, string? from, List<string>? fromProjects, List<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(from) && (fromProjects is null || fromProjects.Count == 0))
            throw new InvalidOperationException($"Rule '{id}' (allow_only_dependencies) requires 'from' or 'from_project'/'from_projects'.");
        if (allowed.Count == 0)
            throw new InvalidOperationException($"Rule '{id}' (allow_only_dependencies) requires at least one entry in 'allow'.");
    }

    private static NoCyclesRule BuildNoCyclesRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry)
    {
        var trimmedTarget = string.IsNullOrWhiteSpace(entry.Target) ? null : entry.Target.Trim();
        GlobMatcher.ValidatePattern(trimmedTarget, $"rule '{id}'");
        return new NoCyclesRule(
            id, name, description, severity, ParseScope(entry.Scope), trimmedTarget,
            excludeMigrations: !(entry.IncludeMigrations ?? false),
            crossProjectOnly: entry.CrossProjectOnly ?? false,
            excludeParentChild: !(entry.IncludeParentChild ?? false));
    }

    private static readonly HashSet<string> TypeOnlyMetrics = new(StringComparer.OrdinalIgnoreCase)
    {
        "lcom4",
        "cohesion",
        "constructor_params",
        "ctor_params",
        "ctor"
    };

    private static MaxMetricRule BuildMaxMetricRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry,
        List<string>? globalExclude, bool includeEfAndGenerated)
    {
        var (metric, threshold, scope) = ValidateMaxMetricRule(id, entry);
        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target], excludes);
        return new MaxMetricRule(
            id, name, description, severity, metric, threshold,
            entry.Target, scope, excludeEfAndGenerated: !includeEfAndGenerated, excludePatterns: excludes)
        {
            Acknowledgements = AcknowledgeEntry.ParseMetrics(entry.Acknowledge, id, godClass: false)
        };
    }

    private static (string Metric, double Threshold, NodeKind Scope) ValidateMaxMetricRule(string id, RuleEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Metric))
            throw new InvalidOperationException($"Rule '{id}' (max_metric) requires 'metric' (e.g. 'max_method_cyclomatic_complexity', 'lcom4', 'efferent_coupling').");
        if (!entry.Threshold.HasValue || !double.IsFinite(entry.Threshold.Value))
            throw new InvalidOperationException($"Rule '{id}' (max_metric) requires a finite numeric 'threshold'.");

        var scope = string.IsNullOrWhiteSpace(entry.Scope) ? NodeKind.Type : ParseScope(entry.Scope);
        if (scope is not (NodeKind.Type or NodeKind.Method))
            throw new InvalidOperationException($"Rule '{id}' (max_metric) does not support scope '{entry.Scope}'. Supported scopes: type, method.");

        var metric = entry.Metric.Trim();
        if (scope == NodeKind.Method && TypeOnlyMetrics.Contains(metric))
            throw new InvalidOperationException($"Rule '{id}' (max_metric): metric '{metric}' is only defined at type scope (not scope='method'). Change scope to 'type'.");

        return (metric, entry.Threshold.Value, scope);
    }

    private static GodClassRule BuildGodClassRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry,
        List<string>? globalExclude, bool includeEfAndGenerated)
    {
        if (entry.MaxLines is < 0 || entry.MaxComplexity is < 0 || entry.MaxCoupling is < 0)
            throw new InvalidOperationException($"Rule '{id}' (god_class) thresholds ('max_lines', 'max_complexity', 'max_coupling') must be non-negative.");
        if (entry.MinConditions.HasValue && (entry.MinConditions.Value < 1 || entry.MinConditions.Value > 3))
            throw new InvalidOperationException($"Rule '{id}' (god_class) 'min_conditions' must be between 1 and 3 (received {entry.MinConditions.Value}).");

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
            throw new InvalidOperationException($"Rule '{id}' (naming_convention) requires 'pattern' (e.g. 'I*', '*Service').");

        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target, entry.Pattern], excludes);
        return new NamingConventionRule(
            id, name, description, severity, entry.Target ?? "*", entry.Pattern.Trim(), ParseTypeKind(entry.TypeKind), excludes);
    }

    private static NoDeadCodeRule BuildNoDeadCodeRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry,
        IReadOnlyList<DeadCodeAcknowledgement> globalAcks, List<string>? globalExclude)
    {
        if (!string.IsNullOrWhiteSpace(entry.Profile))
        {
            var p = entry.Profile.Trim().ToLowerInvariant();
            if (p is not ("auto" or "app" or "lib" or "strict"))
                throw new InvalidOperationException($"Rule '{id}' (no_dead_code) has invalid profile '{entry.Profile}'. Supported profiles: 'auto', 'app', 'lib', 'strict'.");
        }

        var scope = ParseScope(entry.Scope ?? "type");
        if (scope is not (NodeKind.Type or NodeKind.Method))
            throw new InvalidOperationException($"Rule '{id}' (no_dead_code) does not support scope '{entry.Scope}'. Supported scopes: type, method.");

        var effectiveProfile = !string.IsNullOrWhiteSpace(entry.Profile)
            ? entry.Profile
            : (entry.TreatPublicApiAsEntryPoint.HasValue ? null : "auto");
        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, [entry.Target], excludes);
        return new NoDeadCodeRule(
            id, name, description, severity, scope, entry.TreatPublicApiAsEntryPoint ?? true, entry.Target,
            effectiveProfile, MergeAcknowledgements(globalAcks, AcknowledgeEntry.ParseDeadCode(entry.Acknowledge)),
            excludes, treatPublicApiOverride: entry.TreatPublicApiAsEntryPoint);
    }

    private static SliceIsolationRule BuildSliceIsolationRule(
        string id, string name, string description, RuleSeverity severity, RuleEntry entry, string? rootNamespace, List<string>? globalExclude)
    {
        if (string.IsNullOrWhiteSpace(entry.Segment))
            throw new InvalidOperationException($"Rule '{id}' (slice_isolation) requires 'segment' (e.g. 'Features' or 'Modules').");

        IReadOnlyList<string> effectiveAllowed = entry.Allow is null
            ? ["Contracts", "Public", "IntegrationEvents", "Abstractions"]
            : (entry.Allow.Items.Count == 0 ? [] : ValidatePatternList(entry.Allow.Items, $"rule '{id}' ('allow')") ?? []);
        var excludes = MergeExcludes(globalExclude, ValidatePatternList(entry.Exclude, $"rule '{id}' ('exclude')"));
        ValidateGlobs(id, excludes);
        return new SliceIsolationRule(
            id, name, description, severity, entry.Segment.Trim(), effectiveAllowed, rootNamespace, excludePatterns: excludes);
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

    private static RuleSeverity ParseSeverity(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return RuleSeverity.Error;

        return raw.Trim().ToLowerInvariant() switch
        {
            "error" or "err" => RuleSeverity.Error,
            "warning" or "warn" => RuleSeverity.Warning,
            "info" or "information" or "note" => RuleSeverity.Info,
            _ => throw new InvalidOperationException($"Invalid severity '{raw}'. Supported values: error, warning, info.")
        };
    }

    private static TypeKind? ParseTypeKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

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
        if (string.IsNullOrWhiteSpace(single) && (list is null || list.Count == 0)) return null;

        var combined = new List<string>();
        if (!string.IsNullOrWhiteSpace(single)) combined.Add(single.Trim());
        if (list is not null)
        {
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item)) combined.Add(item.Trim());
            }
        }
        return combined.Count > 0 ? combined : null;
    }
}

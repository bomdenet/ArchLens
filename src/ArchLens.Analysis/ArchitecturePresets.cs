using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Ready-to-use architectural rule presets for Clean Architecture, Vertical Slice Architecture,
/// Modular Monolith, Domain-Driven Design (DDD), Reusable Libraries, and Minimal utility apps.
/// </summary>
public static class ArchitecturePresets
{
    public sealed record PresetInfo(
        string Id,
        string Name,
        string Description,
        IReadOnlyList<string> Aliases);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultLayerAliases =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Domain"] = ["Domain", "Core", "ApplicationCore", "Model", "Models", "Entities"],
            ["Application"] = ["Application", "UseCases", "AppServices"],
            ["Infrastructure"] = ["Infrastructure", "Persistence", "Data", "Storage", "Adapters", "Clients", "External"],
            ["Presentation"] = ["Presentation", "Web", "Api", "PublicApi", "WebApi", "App", "Ui", "Shell", "Cli", "Host", "Server", "Bot", "Endpoints", "Pages", "Mcp"],
            ["Features"] = ["Features", "Pages", "Endpoints"]
        };

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> LegacyLayerSubKeys =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Infrastructure"] = ["Infrastructure", "Persistence"],
            ["Presentation"] = ["Presentation", "Web", "Api"]
        };

    public static IReadOnlyList<PresetInfo> All { get; } =
    [
        new("clean-architecture", "Clean Architecture",
            "Enforces inward dependency flow (Domain <- Application <- Infrastructure/Presentation), acyclic namespaces, zero captive DI dependencies, and calibrated complexity/cohesion limits.",
            ["clean", "onion"]),
        new("vertical-slice", "Vertical Slice Architecture",
            "Isolates feature slices under *.Features/Pages/Endpoints.<Slice>.* from cross-slice dependencies, keeps Shared/Common independent of slices, and guards handler complexity & DI lifetimes.",
            ["vsa", "slices"]),
        new("modular-monolith", "Modular Monolith",
            "Enforces strict boundary isolation across *.Modules.<Module>.* so modules communicate only via .Contracts / .Public / .IntegrationEvents namespaces, with zero cycles or captive DI.",
            ["modular", "modules"]),
        new("ddd", "Domain-Driven Design (DDD)",
            "Protects the Domain model from Infrastructure/Presentation/Application leakage, enforces repository/interface naming conventions, acyclic namespaces, and cohesive aggregates (LCOM4).",
            ["domain-driven-design"]),
        new("library", "Class Library / SDK",
            "Tailored for reusable NuGet packages, SDKs, and multi-target class libraries: enforces acyclic namespaces, readable methods, god-class/LCOM4 limits, and I* interface naming without vacuous app-layer rules.",
            ["lib", "sdk", "nuget"]),
        new("minimal", "Minimal Architecture",
            "Lightweight baseline for small or flat applications without formal layers: guards against namespace cycles, excessive method complexity, god classes, and captive DI dependencies.",
            ["min", "basic"])
    ];

    public static bool TryResolvePresetId(string name, out string canonicalId)
    {
        var normalized = name.Trim().ToLowerInvariant();
        foreach (var preset in All)
        {
            if (preset.Id.Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
                preset.Aliases.Any(a => a.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
            {
                canonicalId = preset.Id;
                return true;
            }
        }

        canonicalId = string.Empty;
        return false;
    }

    public static List<IArchitectureRule> MergeRulesById(
        IEnumerable<IArchitectureRule> baseRules,
        IEnumerable<IArchitectureRule> overrideRules)
    {
        var merged = new List<IArchitectureRule>();
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Upsert(IArchitectureRule rule)
        {
            if (indexById.TryGetValue(rule.Id, out var existingIdx))
            {
                merged[existingIdx] = rule;
            }
            else
            {
                indexById[rule.Id] = merged.Count;
                merged.Add(rule);
            }
        }

        foreach (var r in baseRules) Upsert(r);
        foreach (var r in overrideRules) Upsert(r);
        return merged;
    }

    public static IReadOnlyList<IArchitectureRule> CreateRules(
        string presetName,
        string? rootNamespace = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping = null,
        IReadOnlyList<string>? excludePatterns = null)
    {
        if (!TryResolvePresetId(presetName, out var canonical))
        {
            throw new ArgumentException(
                $"Unknown architectural preset '{presetName}'. Available presets: {string.Join(", ", All.Select(p => p.Id))}.");
        }

        var normalizedRoot = NormalizeRootNamespace(rootNamespace);

        return canonical switch
        {
            "clean-architecture" => CreateCleanArchitectureRules(normalizedRoot, layerMapping, excludePatterns),
            "vertical-slice" => CreateVerticalSliceRules(normalizedRoot, layerMapping, excludePatterns),
            "modular-monolith" => CreateModularMonolithRules(normalizedRoot, layerMapping, excludePatterns),
            "ddd" => CreateDddRules(normalizedRoot, layerMapping, excludePatterns),
            "library" => CreateLibraryRules(normalizedRoot, excludePatterns),
            "minimal" => CreateMinimalRules(normalizedRoot, excludePatterns),
            _ => throw new ArgumentException($"Unsupported preset '{presetName}'.", nameof(presetName))
        };
    }

    public static string GenerateYamlTemplate(string presetName, string? rootNamespace = null)
    {
        if (!TryResolvePresetId(presetName, out var canonical))
        {
            throw new ArgumentException(
                $"Unknown architectural preset '{presetName}'. Available presets: {string.Join(", ", All.Select(p => p.Id))}.");
        }

        var sanitizedRoot = rootNamespace?
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", "", StringComparison.Ordinal)
            .Replace("\\", "", StringComparison.Ordinal)
            .Replace("\"", "", StringComparison.Ordinal)
            .Trim();

        var nsLine = string.IsNullOrWhiteSpace(sanitizedRoot)
            ? "# root_namespace: MyApp"
            : $"root_namespace: \"{sanitizedRoot}\"";

        if (canonical is "library" or "minimal")
        {
            return $"""
                # ArchLens configuration generated from preset '{canonical}'
                version: 1
                preset: {canonical}
                {nsLine}

                # Optional namespace patterns to exclude (e.g. vendored code or generated helpers):
                # exclude:
                #   - "MyLib.Generated.*"

                # You can append project-specific rules below; they are merged with the preset rules.
                rules: []
                """;
        }

        return $"""
            # ArchLens configuration generated from preset '{canonical}'
            version: 1
            preset: {canonical}
            {nsLine}

            # Optional custom layer mapping when namespaces do not follow canonical layer names:
            # layers:
            #   domain: ["MyApp.Core.*"]
            #   application: ["MyApp.UseCases.*"]
            #   infrastructure: ["MyApp.Data.*"]
            #   presentation: ["MyApp.Api.*"]

            # You can append project-specific rules below; they are merged with the preset rules.
            rules: []
            """;
    }

    private static IReadOnlyList<IArchitectureRule> CreateCleanArchitectureRules(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        IReadOnlyList<string>? excludePatterns)
    {
        var hasExplicitLayers = layerMapping is { Count: > 0 };
        var hasExplicitDomain = HasExplicitLayerOverride(layerMapping, "Domain");
        var hasExplicitApp = HasExplicitLayerOverride(layerMapping, "Application");
        var hasExplicitInfra = HasExplicitLayerOverride(layerMapping, "Infrastructure");
        var hasExplicitPres = HasExplicitLayerOverride(layerMapping, "Presentation");
        var hasExplicitOuter = hasExplicitInfra || hasExplicitPres;

        // Omit CLEAN-002 (or CLEAN-001) when explicit layers: defines a 2/3-tier Clean Architecture
        // that intentionally omits a separate Application (or Domain) layer, preventing vacuous warnings.
        var includeClean001 = ShouldIncludeClean001(hasExplicitLayers, hasExplicitApp, hasExplicitOuter, hasExplicitDomain);
        var includeClean002 = ShouldIncludeClean002(hasExplicitLayers, hasExplicitDomain, hasExplicitOuter, hasExplicitApp);

        var domainPatterns = LayerPatterns(root, layerMapping, "Domain");
        var appPatterns = LayerPatterns(root, layerMapping, "Application");
        var outerFromDomain = LayerPatterns(root, layerMapping, [.. DomainOuterLayers(hasExplicitLayers, hasExplicitApp, hasExplicitInfra, hasExplicitPres, hasExplicitOuter)]);
        var outerFromApp = LayerPatterns(root, layerMapping, [.. ApplicationOuterLayers(hasExplicitLayers, hasExplicitInfra, hasExplicitPres)]);

        // Avoid misclassifying nested Models/Entities subfolders inside outer layers (e.g. Application.Common.Models) as Domain
        // unless the user explicitly mapped 'domain' in layers:.
        var clean001Excludes = hasExplicitDomain
            ? excludePatterns
            : MergePatterns(excludePatterns, BuildOuterLayerSubfolderExclusions(root));

        // Avoid misclassifying root-prefixed Domain namespaces (e.g. App.Domain.*) as Presentation ('App.*') in CLEAN-002.
        var clean002ExcludeTo = hasExplicitOuter ? null : domainPatterns;

        var rules = new List<IArchitectureRule>(7);
        if (includeClean001)
        {
            rules.Add(new ForbidDependencyRule(
                "CLEAN-001", "Domain must not depend on outer layers",
                "Domain layer must remain pure with zero references to Application, Infrastructure, Persistence, Web, or Api.",
                RuleSeverity.Error,
                domainPatterns,
                outerFromDomain,
                excludeFromPatterns: clean001Excludes));
        }

        if (includeClean002)
        {
            rules.Add(new ForbidDependencyRule(
                "CLEAN-002", "Application must not depend on Infrastructure or Presentation",
                "Application use cases should depend only on Domain abstractions, never concrete Infrastructure or Web/UI layers.",
                RuleSeverity.Error,
                appPatterns,
                outerFromApp,
                excludeFromPatterns: excludePatterns,
                excludeToPatterns: clean002ExcludeTo));
        }

        rules.Add(new NoCyclesRule("CLEAN-003", "No project dependency cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project));
        rules.Add(new NoCyclesRule("CLEAN-004", "No cross-project namespace dependency cycles", "Cross-project namespaces must form a DAG (excludes EF migrations and parent-child hierarchies).", RuleSeverity.Warning, NodeKind.Namespace, GlobalTargetPattern(root), excludeMigrations: true, crossProjectOnly: true, excludeParentChild: true));
        rules.Add(new NoCaptiveDependenciesRule("CLEAN-005", "No captive DI dependencies", "Singletons must not capture Scoped dependencies.", RuleSeverity.Error));
        rules.Add(new MaxMetricRule("CLEAN-006", "Keep cognitive complexity readable", "Methods should keep cognitive complexity <= 30.", RuleSeverity.Warning, "max_method_cognitive_complexity", 30, GlobalTargetPattern(root), excludePatterns: excludePatterns));
        rules.Add(new MaxMetricRule("CLEAN-007", "Prevent low-cohesion classes", "Classes should keep LCOM4 <= 3 (excludes EF DbContext/Migrations).", RuleSeverity.Warning, "lcom4", 3, GlobalTargetPattern(root), excludePatterns: excludePatterns));
        return rules;
    }

    private static bool ShouldIncludeClean001(
        bool hasExplicitLayers,
        bool hasExplicitApp,
        bool hasExplicitOuter,
        bool hasExplicitDomain) =>
        !(hasExplicitLayers && hasExplicitApp && hasExplicitOuter && !hasExplicitDomain);

    private static bool ShouldIncludeClean002(
        bool hasExplicitLayers,
        bool hasExplicitDomain,
        bool hasExplicitOuter,
        bool hasExplicitApp) =>
        !(hasExplicitLayers && hasExplicitDomain && hasExplicitOuter && !hasExplicitApp);

    private static List<string> DomainOuterLayers(
        bool hasExplicitLayers,
        bool hasExplicitApp,
        bool hasExplicitInfra,
        bool hasExplicitPres,
        bool hasExplicitOuter)
    {
        var layers = new List<string>(3);
        if (!hasExplicitLayers || hasExplicitApp || !hasExplicitOuter) layers.Add("Application");
        AddSharedOuterLayers(layers, hasExplicitLayers, hasExplicitInfra, hasExplicitPres);
        return layers;
    }

    private static List<string> ApplicationOuterLayers(
        bool hasExplicitLayers,
        bool hasExplicitInfra,
        bool hasExplicitPres)
    {
        var layers = new List<string>(2);
        AddSharedOuterLayers(layers, hasExplicitLayers, hasExplicitInfra, hasExplicitPres);
        return layers;
    }

    private static void AddSharedOuterLayers(
        List<string> layers,
        bool hasExplicitLayers,
        bool hasExplicitInfra,
        bool hasExplicitPres)
    {
        if (!hasExplicitLayers || hasExplicitInfra || !hasExplicitPres) layers.Add("Infrastructure");
        if (!hasExplicitLayers || hasExplicitPres || !hasExplicitInfra) layers.Add("Presentation");
    }

    private static IReadOnlyList<IArchitectureRule> CreateVerticalSliceRules(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        IReadOnlyList<string>? excludePatterns)
    {
        var featurePatterns = VsaFeaturePatterns(root, layerMapping);
        var sliceMarkers = VsaSliceMarkers(layerMapping);

        var hasExplicitVsaLayers = layerMapping is { Count: > 0 } &&
            (HasExplicitLayerOverride(layerMapping, "Features") ||
             HasExplicitLayerOverride(layerMapping, "Pages") ||
             HasExplicitLayerOverride(layerMapping, "Presentation") ||
             HasExplicitLayerOverride(layerMapping, "Shared") ||
             HasExplicitLayerOverride(layerMapping, "Common"));
        var includeVsa002 = !hasExplicitVsaLayers || HasExplicitLayerOverride(layerMapping, "Shared");
        var includeVsa003 = !hasExplicitVsaLayers || HasExplicitLayerOverride(layerMapping, "Common");

        var rules = new List<IArchitectureRule>(6)
        {
            new SliceIsolationRule(
                "VSA-001", "Vertical slices must remain isolated",
                "Types in *.Features/Pages/Endpoints.<SliceA>.* must not directly depend on peer slice internals (only .Contracts/.Shared/.Public).",
                RuleSeverity.Error,
                segmentMarkers: sliceMarkers,
                allowedPublicSubNamespaces: ["Contracts", "Public", "Shared", "Events", "Abstractions"],
                rootNamespace: root,
                excludePatterns: excludePatterns)
        };

        if (includeVsa002)
        {
            rules.Add(new ForbidDependencyRule(
                "VSA-002", "Shared/Common kernel must not depend on Features",
                "Shared kernel code cannot reference individual feature slices.",
                RuleSeverity.Error,
                LayerPatterns(root, layerMapping, "Shared"),
                featurePatterns,
                excludeFromPatterns: excludePatterns));
        }

        if (includeVsa003)
        {
            rules.Add(new ForbidDependencyRule(
                "VSA-003", "Common kernel must not depend on Features",
                "Common infrastructure cannot reference individual feature slices.",
                RuleSeverity.Error,
                LayerPatterns(root, layerMapping, "Common"),
                featurePatterns,
                excludeFromPatterns: excludePatterns));
        }

        rules.Add(new NoCyclesRule("VSA-004", "No namespace dependency cycles", "Namespaces must form a DAG (excludes EF migrations and parent-child hierarchies).", RuleSeverity.Warning, NodeKind.Namespace, GlobalTargetPattern(root), excludeMigrations: true, crossProjectOnly: false, excludeParentChild: true));
        rules.Add(new NoCaptiveDependenciesRule("VSA-005", "No captive DI dependencies", "Singletons must not capture Scoped dependencies.", RuleSeverity.Error));
        rules.Add(new MaxMetricRule("VSA-006", "Keep feature handlers concise", "Feature handlers/endpoints should keep cognitive complexity <= 30.", RuleSeverity.Warning, "max_method_cognitive_complexity", 30, VsaHandlerTargetPatterns(root, layerMapping), excludePatterns: excludePatterns));
        return rules;
    }

    private static IReadOnlyList<IArchitectureRule> CreateModularMonolithRules(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        IReadOnlyList<string>? excludePatterns) =>
    [
        new SliceIsolationRule(
            "MOD-001", "Modules may only depend on other modules' public contracts",
            "Types in *.Modules.<ModuleA>.* may only reference *.Modules.<ModuleB>.Contracts/.Public/.IntegrationEvents/.Abstractions.",
            RuleSeverity.Error,
            segmentMarker: "Modules",
            allowedPublicSubNamespaces: ["Contracts", "Public", "IntegrationEvents", "Abstractions"],
            rootNamespace: root,
            excludePatterns: excludePatterns),

        new ForbidDependencyRule(
            "MOD-002", "Shared/BuildingBlocks must not depend on Modules",
            "Shared kernel / BuildingBlocks must remain independent of business modules.",
            RuleSeverity.Error,
            LayerPatterns(root, layerMapping, "BuildingBlocks"),
            LayerPatterns(root, layerMapping, "Modules"),
            excludeFromPatterns: excludePatterns),

        new ForbidDependencyRule(
            "MOD-003", "Shared kernel must not depend on Modules",
            "Shared kernel must remain independent of business modules.",
            RuleSeverity.Error,
            LayerPatterns(root, layerMapping, "Shared"),
            LayerPatterns(root, layerMapping, "Modules"),
            excludeFromPatterns: excludePatterns),

        new NoCyclesRule("MOD-004", "No project dependency cycles", "Module projects must form a DAG.", RuleSeverity.Error, NodeKind.Project),
        new NoCyclesRule("MOD-005", "No namespace dependency cycles", "Namespaces must form a DAG (excludes EF migrations and parent-child hierarchies).", RuleSeverity.Warning, NodeKind.Namespace, GlobalTargetPattern(root), excludeMigrations: true, crossProjectOnly: false, excludeParentChild: true),
        new NoCaptiveDependenciesRule("MOD-006", "No captive DI dependencies", "Singletons must not capture Scoped dependencies.", RuleSeverity.Error)
    ];

    private static IReadOnlyList<IArchitectureRule> CreateDddRules(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        IReadOnlyList<string>? excludePatterns)
    {
        var domainPatterns = LayerPatterns(root, layerMapping, "Domain");
        var domainHasExplicitOverride = HasExplicitLayerOverride(layerMapping, "Domain");
        var ddd001Excludes = domainHasExplicitOverride
            ? excludePatterns
            : MergePatterns(excludePatterns, BuildOuterLayerSubfolderExclusions(root));

        return
        [
            new ForbidDependencyRule(
                "DDD-001", "Domain model must not depend on Infrastructure, Persistence, or Application",
                "Entities, Value Objects, Aggregates, and Domain Services must remain persistence- and transport-ignorant.",
                RuleSeverity.Error,
                domainPatterns,
                LayerPatterns(root, layerMapping, "Application", "Infrastructure", "Presentation"),
                excludeFromPatterns: ddd001Excludes),

            new NamingConventionRule(
                "DDD-002", "Domain repository interfaces must start with I",
                "Interfaces must follow standard I* naming.",
                RuleSeverity.Warning,
                domainPatterns, "I*", TypeKind.Interface,
                excludePatterns: excludePatterns),

            new NoCyclesRule("DDD-003", "No namespace dependency cycles", "Bounded context namespaces must form a DAG (excludes EF migrations and parent-child hierarchies).", RuleSeverity.Warning, NodeKind.Namespace, GlobalTargetPattern(root), excludeMigrations: true, crossProjectOnly: false, excludeParentChild: true),
            new NoCaptiveDependenciesRule("DDD-004", "No captive DI dependencies", "Singletons must not capture Scoped dependencies.", RuleSeverity.Error),
            new MaxMetricRule("DDD-005", "Keep aggregates cohesive (LCOM4)", "Domain types should maintain high cohesion (LCOM4 <= 3).", RuleSeverity.Warning, "lcom4", 3, domainPatterns, excludePatterns: excludePatterns),
            new MaxMetricRule("DDD-006", "Limit constructor parameter bloat", "Types should keep constructor parameters <= 8.", RuleSeverity.Warning, "constructor_params", 8, GlobalTargetPattern(root), excludePatterns: excludePatterns)
        ];
    }

    private static IReadOnlyList<IArchitectureRule> CreateLibraryRules(
        string? root,
        IReadOnlyList<string>? excludePatterns) =>
    [
        new NoCyclesRule("LIB-001", "No namespace dependency cycles", "Namespaces must form a DAG (excludes EF migrations and parent-child hierarchies).", RuleSeverity.Warning, NodeKind.Namespace, GlobalTargetPattern(root), excludeMigrations: true, crossProjectOnly: false, excludeParentChild: true),
        new MaxMetricRule("LIB-002", "Keep methods readable", "Methods should keep cognitive complexity <= 30.", RuleSeverity.Warning, "max_method_cognitive_complexity", 30, GlobalTargetPattern(root), excludePatterns: excludePatterns),
        new GodClassRule("LIB-003", "Prevent god classes", "Classes should stay below god-class thresholds (LOC <= 600, total CC <= 80, Ce <= 25).", RuleSeverity.Warning, maxLines: 600, maxComplexity: 80, maxCoupling: 25, minConditions: 3, targetPatterns: root is null ? null : [$"{root}.*"], excludePatterns: excludePatterns),
        new MaxMetricRule("LIB-004", "Limit LCOM4", "Classes should keep LCOM4 <= 3 (excludes EF DbContext/Migrations).", RuleSeverity.Warning, "lcom4", 3, GlobalTargetPattern(root), excludePatterns: excludePatterns),
        new NamingConventionRule("LIB-005", "Interfaces must start with I", "Interfaces must follow standard I* naming.", RuleSeverity.Warning, GlobalTargetPattern(root), "I*", TypeKind.Interface, excludePatterns: excludePatterns)
    ];

    private static IReadOnlyList<IArchitectureRule> CreateMinimalRules(
        string? root,
        IReadOnlyList<string>? excludePatterns) =>
    [
        new NoCyclesRule("MIN-001", "No namespace dependency cycles", "Namespaces must form a DAG (excludes EF migrations and parent-child hierarchies).", RuleSeverity.Warning, NodeKind.Namespace, GlobalTargetPattern(root), excludeMigrations: true, crossProjectOnly: false, excludeParentChild: true),
        new MaxMetricRule("MIN-002", "Keep methods readable", "Methods should keep cognitive complexity <= 30.", RuleSeverity.Warning, "max_method_cognitive_complexity", 30, GlobalTargetPattern(root), excludePatterns: excludePatterns),
        new GodClassRule("MIN-003", "Prevent god classes", "Classes should stay below god-class thresholds (LOC <= 600, total CC <= 80, Ce <= 25).", RuleSeverity.Warning, maxLines: 600, maxComplexity: 80, maxCoupling: 25, minConditions: 3, targetPatterns: root is null ? null : [$"{root}.*"], excludePatterns: excludePatterns),
        new NoCaptiveDependenciesRule("MIN-004", "No captive DI dependencies", "Singletons must not capture Scoped dependencies.", RuleSeverity.Error)
    ];

    private static string? NormalizeRootNamespace(string? rootNamespace)
    {
        if (string.IsNullOrWhiteSpace(rootNamespace))
        {
            return null;
        }

        var trimmed = rootNamespace.Trim().Trim('.', '*');
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static string GlobalTargetPattern(string? root) =>
        root is null ? "*" : $"{root}.*";

    private static IReadOnlyList<string> VsaFeaturePatterns(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping)
    {
        if (HasExplicitLayerOverride(layerMapping, "Features"))
        {
            return LayerPatterns(root, layerMapping, "Features");
        }
        if (HasExplicitLayerOverride(layerMapping, "Pages"))
        {
            return LayerPatterns(root, layerMapping, "Pages");
        }
        if (HasExplicitLayerOverride(layerMapping, "Presentation"))
        {
            return LayerPatterns(root, layerMapping, "Presentation");
        }
        return LayerPatterns(root, layerMapping, "Features");
    }

    private static IReadOnlyList<string> VsaSliceMarkers(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping)
    {
        IReadOnlyList<string>? explicitPatterns = null;
        if (HasExplicitLayerOverride(layerMapping, "Features"))
        {
            explicitPatterns = LayerPatterns(null, layerMapping, "Features");
        }
        else if (HasExplicitLayerOverride(layerMapping, "Pages"))
        {
            explicitPatterns = LayerPatterns(null, layerMapping, "Pages");
        }
        else if (HasExplicitLayerOverride(layerMapping, "Presentation"))
        {
            explicitPatterns = LayerPatterns(null, layerMapping, "Presentation");
        }

        if (explicitPatterns is { Count: > 0 })
        {
            var markers = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pattern in explicitPatterns)
            {
                var trimmed = pattern.Trim().TrimEnd('*', '.');
                var lastDot = trimmed.LastIndexOf('.');
                var seg = lastDot >= 0 ? trimmed[(lastDot + 1)..] : trimmed;
                if (!string.IsNullOrWhiteSpace(seg) && !seg.Contains('*') && !seg.Contains('?') && seen.Add(seg))
                {
                    markers.Add(seg);
                }
            }

            if (markers.Count > 0)
            {
                return markers;
            }
        }

        return ["Features", "Pages", "Endpoints"];
    }

    private static IReadOnlyList<string> VsaHandlerTargetPatterns(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping)
    {
        var patterns = new List<string>(VsaFeaturePatterns(root, layerMapping));
        var seen = new HashSet<string>(patterns, StringComparer.OrdinalIgnoreCase);

        void Add(string pattern)
        {
            if (seen.Add(pattern)) patterns.Add(pattern);
        }

        if (root is null)
        {
            Add("Handlers.*");
            Add("*.Handlers.*");
            Add("*Handler");
            Add("*Endpoint");
            Add("*PageModel");
        }
        else
        {
            Add($"{root}.*.Features.*");
            Add($"{root}.*.Pages.*");
            Add($"{root}.*.Endpoints.*");
            Add($"{root}.Handlers.*");
            Add($"{root}.*.Handlers.*");
            Add($"{root}.*Handler");
            Add($"{root}.*Endpoint");
            Add($"{root}.*PageModel");
        }

        return patterns;
    }

    private static IReadOnlyList<string> BuildOuterLayerSubfolderExclusions(string? root)
    {
        string[] outerTokens = ["Application", "Infrastructure", "Persistence", "Presentation", "Web", "Api"];
        var patterns = new List<string>(outerTokens.Length * 2);
        foreach (var token in outerTokens)
        {
            if (root is null)
            {
                patterns.Add($"{token}.*");
                patterns.Add($"*.{token}.*");
            }
            else
            {
                patterns.Add($"{root}.{token}.*");
            }
        }
        return patterns;
    }

    private static IReadOnlyList<string>? MergePatterns(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null || a.Count == 0) return b;
        if (b is null || b.Count == 0) return a;
        var merged = new List<string>(a.Count + b.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in a) if (seen.Add(p)) merged.Add(p);
        foreach (var p in b) if (seen.Add(p)) merged.Add(p);
        return merged;
    }

    private static bool HasExplicitLayerOverride(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        string layer)
    {
        if (TryGetMappedLayerPatterns(layerMapping, layer, out var mapped) && mapped.Count > 0)
        {
            return true;
        }

        if (LegacyLayerSubKeys.TryGetValue(layer, out var subKeys))
        {
            foreach (var sub in subKeys)
            {
                if (TryGetMappedLayerPatterns(layerMapping, sub, out var subMapped) && subMapped.Count > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static IReadOnlyList<string> LayerPatterns(
        string? root,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        params string[] layers)
    {
        var patterns = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var layer in layers)
        {
            var mappedPatterns = GetExplicitLayerPatterns(layerMapping, layer);
            if (mappedPatterns.Count > 0)
            {
                AddDistinctPatterns(patterns, seen, mappedPatterns);
                continue;
            }

            AddAliasPatterns(patterns, seen, root, layer);
        }
        return patterns;
    }

    private static IReadOnlyList<string> GetExplicitLayerPatterns(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        string layer)
    {
        var collected = new List<string>();
        if (LegacyLayerSubKeys.TryGetValue(layer, out var subKeys))
        {
            foreach (var sub in subKeys)
            {
                if (TryGetMappedLayerPatterns(layerMapping, sub, out var subMapped) && subMapped.Count > 0)
                {
                    collected.AddRange(subMapped);
                }
            }
            return collected;
        }

        if (TryGetMappedLayerPatterns(layerMapping, layer, out var mapped) && mapped.Count > 0)
        {
            collected.AddRange(mapped);
        }
        return collected;
    }

    private static void AddAliasPatterns(
        List<string> patterns,
        HashSet<string> seen,
        string? root,
        string layer)
    {
        var aliases = DefaultLayerAliases.TryGetValue(layer, out var expanded) ? expanded : [layer];
        foreach (var alias in aliases)
        {
            if (root is null)
            {
                AddDistinctPattern(patterns, seen, $"{alias}.*");
                AddDistinctPattern(patterns, seen, $"*.{alias}.*");
            }
            else
            {
                AddDistinctPattern(patterns, seen, $"{root}.{alias}.*");
            }
        }
    }

    private static void AddDistinctPatterns(
        List<string> patterns,
        HashSet<string> seen,
        IReadOnlyList<string> source)
    {
        foreach (var pattern in source)
        {
            AddDistinctPattern(patterns, seen, pattern);
        }
    }

    private static void AddDistinctPattern(List<string> patterns, HashSet<string> seen, string pattern)
    {
        if (!string.IsNullOrWhiteSpace(pattern) && seen.Add(pattern))
        {
            patterns.Add(pattern);
        }
    }

    private static bool TryGetMappedLayerPatterns(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? layerMapping,
        string layer,
        out IReadOnlyList<string> patterns)
    {
        if (layerMapping is null || layerMapping.Count == 0)
        {
            patterns = [];
            return false;
        }

        foreach (var (key, val) in layerMapping)
        {
            if (key.Equals(layer, StringComparison.OrdinalIgnoreCase) ||
                key.Replace("_", "", StringComparison.Ordinal).Equals(layer, StringComparison.OrdinalIgnoreCase))
            {
                patterns = val;
                return true;
            }
        }

        patterns = [];
        return false;
    }
}

/// <summary>
/// Enforces boundary isolation between peer modules/slices (e.g. *.Modules.&lt;Name&gt;.* or *.Features/Pages/Endpoints.&lt;Name&gt;.*),
/// allowing cross-module references only into explicitly permitted contract sub-namespaces.
/// </summary>
public sealed class SliceIsolationRule : IArchitectureRule
{
    private readonly IReadOnlyList<string> _markers;
    private readonly IReadOnlyList<string> _allowedPublicSubNamespaces;
    private readonly string? _normalizedRoot;
    private readonly IReadOnlyList<string>? _excludePatterns;

    public SliceIsolationRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        string segmentMarker,
        IReadOnlyList<string> allowedPublicSubNamespaces,
        string? rootNamespace = null,
        IReadOnlyList<string>? excludePatterns = null)
        : this(
            id,
            name,
            description,
            severity,
            [string.IsNullOrWhiteSpace(segmentMarker) ? "Modules" : segmentMarker.Trim()],
            allowedPublicSubNamespaces,
            rootNamespace,
            excludePatterns)
    {
    }

    public SliceIsolationRule(
        string id,
        string name,
        string description,
        RuleSeverity severity,
        IReadOnlyList<string> segmentMarkers,
        IReadOnlyList<string> allowedPublicSubNamespaces,
        string? rootNamespace = null,
        IReadOnlyList<string>? excludePatterns = null)
    {
        Id = id;
        Name = name;
        Description = description;
        Severity = severity;
        var cleaned = segmentMarkers
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _markers = cleaned.Count > 0 ? cleaned : ["Modules"];
        _allowedPublicSubNamespaces = allowedPublicSubNamespaces;
        _normalizedRoot = string.IsNullOrWhiteSpace(rootNamespace)
            ? null
            : rootNamespace.Trim().Trim('.', '*');
        _excludePatterns = excludePatterns;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }
    public RuleSeverity Severity { get; }

    internal bool HasUnmatchedSegment(CodeGraph graph) =>
        !graph.GetNodes(NodeKind.Type).Any(t =>
            MatchesRoot(t.Namespace) &&
            ExtractSlice(t.Namespace, _markers, out _, out _, out _) is not null);

    public IEnumerable<RuleViolation> Evaluate(CodeGraph graph, IReadOnlyDictionary<string, NodeMetrics> metrics)
    {
        var seenPairs = new HashSet<(string From, string To)>();

        foreach (var edge in graph.Edges)
        {
            var violation = EvaluateEdge(graph, edge, seenPairs);
            if (violation is not null)
            {
                yield return violation;
            }
        }
    }

    private RuleViolation? EvaluateEdge(
        CodeGraph graph,
        DependencyEdge edge,
        HashSet<(string From, string To)> seenPairs)
    {
        if (!TryResolveCandidateEdge(graph, edge, out var from, out var to))
        {
            return null;
        }

        var fromSlicePath = ExtractSlice(from.Namespace, _markers, out _, out _, out var fromMarker);
        var toSlicePath = ExtractSlice(to.Namespace, _markers, out var toSliceName, out var toSubSegment, out _);
        if (fromSlicePath is null || toSlicePath is null)
        {
            return null;
        }
        if (string.Equals(fromSlicePath, toSlicePath, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Allow references into shared/contract peer slices and explicitly public contract sub-namespaces.
        if (IsAllowedPublicSubNamespace(toSliceName) || IsAllowedPublicSubNamespace(toSubSegment))
        {
            return null;
        }

        if (!seenPairs.Add((from.Id, to.Id)))
        {
            return null;
        }

        var markerLabel = (fromMarker ?? _markers[0]).ToLowerInvariant();
        return new RuleViolation(
            RuleId: Id,
            RuleName: Name,
            Severity: Severity,
            Message: $"Cross-{markerLabel} boundary violation: '{from.FullName}' ({fromSlicePath}) depends on internal type '{to.FullName}' ({toSlicePath}). Only [{string.Join(", ", _allowedPublicSubNamespaces)}] sub-namespaces are allowed across boundaries.",
            NodeId: from.Id,
            TargetNodeId: to.Id,
            Location: edge.Location ?? from.Location);
    }

    private bool TryResolveCandidateEdge(
        CodeGraph graph,
        DependencyEdge edge,
        out CodeNode from,
        out CodeNode to)
    {
        from = null!;
        to = null!;
        if (edge.Kind == DependencyKind.ProjectReference)
        {
            return false;
        }

        var fromNode = graph.FindNode(edge.FromId);
        var toNode = graph.FindNode(edge.ToId);
        if (fromNode is not { Kind: NodeKind.Type } || toNode is not { Kind: NodeKind.Type })
        {
            return false;
        }
        if (_excludePatterns is { Count: > 0 } && GlobMatcher.MatchesAny(fromNode.FullName, _excludePatterns))
        {
            return false;
        }
        if (!MatchesRoot(fromNode.Namespace) || !MatchesRoot(toNode.Namespace))
        {
            return false;
        }

        from = fromNode;
        to = toNode;
        return true;
    }

    private bool IsAllowedPublicSubNamespace(string? candidate)
    {
        if (candidate is null)
        {
            return false;
        }

        foreach (var allowed in _allowedPublicSubNamespaces)
        {
            if (!string.IsNullOrWhiteSpace(allowed) && GlobMatcher.IsMatch(candidate, allowed))
            {
                return true;
            }
        }
        return false;
    }

    private bool MatchesRoot(string? ns)
    {
        if (string.IsNullOrWhiteSpace(_normalizedRoot))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(ns))
        {
            return false;
        }

        return ns.Equals(_normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
               ns.StartsWith(_normalizedRoot + ".", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractSlice(
        string? ns,
        IReadOnlyList<string> markers,
        out string? sliceName,
        out string? subSegment,
        out string? matchedMarker)
    {
        sliceName = null;
        subSegment = null;
        matchedMarker = null;
        if (string.IsNullOrWhiteSpace(ns)) return null;

        var segments = ns.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            for (var m = 0; m < markers.Count; m++)
            {
                if (segments[i].Equals(markers[m], StringComparison.OrdinalIgnoreCase))
                {
                    sliceName = segments[i + 1];
                    subSegment = i + 2 < segments.Length ? segments[i + 2] : null;
                    matchedMarker = markers[m];
                    // Key by full prefix + marker + sliceName so nested slices under different parent modules stay distinct
                    return string.Join('.', segments[..(i + 2)]);
                }
            }
        }

        return null;
    }
}

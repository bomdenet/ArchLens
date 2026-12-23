using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class RuleCheckAdvisoryBuilder
{
    public static string? ValidateRootNamespace(CodeGraph graph, string? rootNamespace)
    {
        if (string.IsNullOrWhiteSpace(rootNamespace))
        {
            return null;
        }

        var types = graph.GetNodes(NodeKind.Type).ToList();
        var trimmedRoot = rootNamespace.Trim().TrimEnd('.', '*');
        if (string.IsNullOrWhiteSpace(trimmedRoot))
        {
            return null;
        }

        if (types.Count == 0)
        {
            return $"rootNamespace '{rootNamespace}' matched 0 types (graph contains 0 types); namespace-scoped rules evaluated vacuously. Verify the target workspace contains analyzable projects or pass includeTests: true.";
        }

        var matched = types.Any(t =>
            !string.IsNullOrWhiteSpace(t.Namespace) &&
            (t.Namespace.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase) ||
             t.Namespace.StartsWith(trimmedRoot + ".", StringComparison.OrdinalIgnoreCase)));
        if (matched)
        {
            return null;
        }

        var detectedPrefixes = types
            .Select(t => t.Namespace)
            .Where(ns => !string.IsNullOrWhiteSpace(ns) && ns != "(global)")
            .Select(ns =>
            {
                var dot = ns!.IndexOf('.');
                return dot > 0 ? ns[..dot] : ns;
            })
            .GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(g => g.Key)
            .ToList();

        var prefixHint = detectedPrefixes.Count > 0
            ? $" Detected top-level namespace prefixes: {string.Join(", ", detectedPrefixes)}."
            : string.Empty;

        return $"rootNamespace '{rootNamespace}' matched 0 types (out of {types.Count} in the graph); namespace-scoped preset rules evaluated vacuously.{prefixHint} Verify rootNamespace or omit it.";
    }

    public static List<string> ResolveViolationProjects(CodeGraph graph, RuleViolation v)
    {
        if (v.Details is not null && v.Details.TryGetValue("projects", out var rawProjects) && !string.IsNullOrWhiteSpace(rawProjects))
        {
            return rawProjects.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        if (string.IsNullOrWhiteSpace(v.NodeId))
        {
            return [];
        }

        if (graph.FindNode(v.NodeId) is { ProjectName.Length: > 0 } node)
        {
            return [node.ProjectName];
        }

        if (graph.FindNode($"ns:{v.NodeId}") is { ProjectName.Length: > 0 } nsNode)
        {
            var nsProjects = graph.GetNodes(NodeKind.Type)
                .Where(t => string.Equals(t.Namespace, v.NodeId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(t.ProjectName))
                .Select(t => t.ProjectName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return nsProjects.Count > 0 ? nsProjects : [nsNode.ProjectName];
        }

        if (graph.Projects.Any(p => p.Name.Equals(v.NodeId, StringComparison.OrdinalIgnoreCase)))
        {
            return [v.NodeId];
        }

        return [];
    }

    public static string? BuildUnmatchedSelectorAdvisory(
        CodeGraph graph,
        List<IArchitectureRule> ruleList,
        IReadOnlyDictionary<string, NodeMetrics> typeMetrics)
    {
        if (!graph.GetNodes(NodeKind.Type).Any())
        {
            return null;
        }

        var depSelectorRules = ruleList.Where(IsDependencySelectorRule).ToList();
        var presetBoundaryRules = ruleList.Where(IsPresetBoundaryRule).ToList();
        var allSelectorRules = ruleList.Where(IsSelectorRule).ToList();

        if (depSelectorRules.Count > 0 &&
            depSelectorRules.All(r => IsUnmatchedSelector(r, graph)) &&
            allSelectorRules.Count == depSelectorRules.Count)
        {
            return BuildDependencySelectorAdvisory(depSelectorRules);
        }

        if (presetBoundaryRules.Count > 0 && presetBoundaryRules.All(r => IsUnmatchedSelector(r, graph)))
        {
            return BuildPresetBoundaryAdvisory(presetBoundaryRules, graph, typeMetrics);
        }

        if (allSelectorRules.Count == 0)
        {
            return null;
        }

        var configNote = BuildUnmatchedCustomSelectorAdvisory(allSelectorRules, graph);
        var partialUnmatchedBoundary = presetBoundaryRules
            .Where(r => IsPartiallyUnmatchedBoundaryRule(r, graph))
            .ToList();
        if (partialUnmatchedBoundary.Count > 0)
        {
            var partialNote = BuildPartialBoundaryNote(partialUnmatchedBoundary);
            configNote = string.IsNullOrWhiteSpace(configNote) ? partialNote : $"{configNote} {partialNote}";
        }

        return configNote;
    }

    private static bool IsDependencySelectorRule(IArchitectureRule rule) =>
        rule is ForbidDependencyRule or AllowOnlyDependenciesRule;

    private static bool IsPresetBoundaryRule(IArchitectureRule rule) =>
        (rule is ForbidDependencyRule or AllowOnlyDependenciesRule or SliceIsolationRule) &&
        IsBuiltInPresetRuleId(rule.Id);

    private static bool IsSelectorRule(IArchitectureRule rule) =>
        rule is ForbidDependencyRule or AllowOnlyDependenciesRule or MaxMetricRule or
            GodClassRule or NamingConventionRule or SliceIsolationRule;

    private static bool IsUnmatchedSelector(IArchitectureRule rule, CodeGraph graph) => rule switch
    {
        ForbidDependencyRule forbid =>
            forbid.CountMatchedSourceSymbols(graph) == 0 || forbid.CountMatchedTargetSymbols(graph) == 0,
        AllowOnlyDependenciesRule allowOnly => allowOnly.CountMatchedSourceSymbols(graph) == 0,
        MaxMetricRule metric => metric.HasUnmatchedTargetSelector(graph),
        GodClassRule godClass => godClass.HasUnmatchedTargetSelector(graph),
        NamingConventionRule naming => naming.HasUnmatchedTargetSelector(graph),
        SliceIsolationRule slice => slice.HasUnmatchedSegment(graph),
        _ => false
    };

    private static bool IsPartiallyUnmatchedBoundaryRule(IArchitectureRule rule, CodeGraph graph) => rule switch
    {
        ForbidDependencyRule forbid => forbid.CountMatchedSourceSymbols(graph) == 0,
        AllowOnlyDependenciesRule allowOnly => allowOnly.CountMatchedSourceSymbols(graph) == 0,
        SliceIsolationRule slice => slice.HasUnmatchedSegment(graph),
        _ => false
    };

    private static bool IsBuiltInPresetRuleId(string id) =>
        id.StartsWith("CLEAN-", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("VSA-", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("MOD-", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("DDD-", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("LIB-", StringComparison.OrdinalIgnoreCase) ||
        id.StartsWith("MIN-", StringComparison.OrdinalIgnoreCase);

    private static string BuildDependencySelectorAdvisory(List<IArchitectureRule> depSelectorRules)
    {
        var ruleIds = string.Join(", ", depSelectorRules.Select(r => r.Id));
        return $"Advisory: all dependency selector rule(s) ({ruleIds}) matched 0 symbols in the graph; verify namespace/project globs match this codebase.";
    }

    private static string BuildPresetBoundaryAdvisory(
        List<IArchitectureRule> presetBoundaryRules,
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> typeMetrics)
    {
        var ruleIds = string.Join(", ", presetBoundaryRules.Select(r => r.Id));
        var inferred = ArchitectureTopologyInferrer.Infer(graph, typeMetrics);
        var rootHint = string.IsNullOrWhiteSpace(inferred.RootNamespace)
            ? string.Empty
            : $" (root_namespace: '{inferred.RootNamespace}')";
        var layersHint = inferred.Layers.Count > 0
            ? "; suggested layers: " + string.Join(", ", inferred.Layers.Select(kv => $"{kv.Key}=[{string.Join(", ", kv.Value)}]"))
            : string.Empty;
        return $"Advisory: all architectural boundary rule(s) ({ruleIds}) matched 0 symbols in the graph. Suggested preset: '{inferred.RecommendedPreset}'{rootHint}{layersHint}. Customize .archlens.yaml ('layers:' / 'preset:') or pass --root-namespace / rootNamespace to match this codebase.";
    }

    private static string? BuildUnmatchedCustomSelectorAdvisory(
        List<IArchitectureRule> allSelectorRules,
        CodeGraph graph)
    {
        var unmatchedCustom = allSelectorRules
            .Where(r => !IsBuiltInPresetRuleId(r.Id) && IsUnmatchedSelector(r, graph))
            .ToList();
        if (unmatchedCustom.Count == 0)
        {
            return null;
        }

        var ruleIds = string.Join(", ", unmatchedCustom.Select(r => r.Id));
        return $"Advisory: selector rule(s) ({ruleIds}) matched 0 symbols in the graph; verify target/namespace/segment globs match this codebase.";
    }

    private static string BuildPartialBoundaryNote(List<IArchitectureRule> partialUnmatchedBoundary)
    {
        var ruleIds = string.Join(", ", partialUnmatchedBoundary.Select(r => r.Id));
        return $"Note: boundary rule(s) {ruleIds} matched 0 source symbols; verify your layers: mapping.";
    }
}

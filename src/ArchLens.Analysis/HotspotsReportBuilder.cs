using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HotspotsReportBuilder
{
    public static HotspotsReport GetHotspots(
        MetricsEngine metricsEngine,
        CodeGraph graph,
        string sortBy = "complexity",
        string? filterPattern = null,
        NodeKind scope = NodeKind.Type,
        int topN = 15,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null)
    {
        var key = (sortBy ?? string.Empty).Trim().ToLowerInvariant();
        if (key == "distance" && scope != NodeKind.Namespace)
        {
            throw new ArgumentException("Metric 'distance' (Distance from Main Sequence) is only defined at scope='namespace'. Pass scope: 'namespace'.");
        }

        if (scope is NodeKind.Method or NodeKind.Namespace &&
            key is "lcom4" or "cohesion" or "ctor" or "constructor_params" or "god_class" or "godclass")
        {
            var scopeLabel = scope == NodeKind.Method ? "method" : "namespace";
            throw new ArgumentException($"Metric '{sortBy}' is only defined at type scope (not scope='{scopeLabel}'). Pass scope: 'type'.");
        }

        if (graph.LoadStatus?.Approximate == true && key is "cognitive" or "cognitive_complexity" or "total_cognitive")
        {
            throw new ArgumentException("Cognitive complexity is unavailable with backend='il'. Use the Roslyn backend instead (--backend roslyn / backend: 'roslyn').");
        }

        var metricsMap = scope switch
        {
            NodeKind.Namespace => metricsEngine.CalculateNamespaceMetrics(graph, extraMetricCalculators),
            NodeKind.Method => metricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators),
            _ => metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators)
        };

        var filtered = metricsMap.Values
            .Where(m => GlobMatcher.IsMatch(m.Name, filterPattern))
            .ToList();

        string? hotspotsNote = null;
        if (scope == NodeKind.Type && string.IsNullOrWhiteSpace(filterPattern) &&
            key is "lcom4" or "cohesion" or "ctor" or "constructor_params")
        {
            var ruleMetricName = key is "lcom4" or "cohesion" ? "lcom4" : "constructor_params";
            var beforeCount = filtered.Count;
            filtered = filtered
                .Where(m => !MaxMetricRule.ShouldExcludeEfOrGeneratedNode(graph, m, ruleMetricName))
                .ToList();
            var excludedCount = beforeCount - filtered.Count;
            if (excludedCount > 0)
            {
                hotspotsNote = ruleMetricName == "constructor_params"
                    ? $"{excludedCount} record/data type(s) excluded by default; pass a filter (e.g. '*') to include all types."
                    : $"{excludedCount} EF/generated/UI/options type(s) excluded by default; pass a filter (e.g. '*') to include all types.";
            }
        }

        var isBuiltIn = key is
            "god_class" or "godclass" or
            "cognitive" or "cognitive_complexity" or "total_cognitive" or
            "lcom4" or "cohesion" or
            "coupling" or "ce" or "efferent" or
            "afferent" or "ca" or
            "instability" or
            "distance" or
            "lines" or "loc" or "size" or
            "ctor" or "constructor_params" or
            "complexity" or "cyclomatic" or "cyclomatic_complexity" or "total_complexity" or "total_cyclomatic";

        var registeredCustomMetrics = metricsEngine.GetRegisteredCustomMetricNames(extraMetricCalculators);
        if (!isBuiltIn &&
            !registeredCustomMetrics.Contains(sortBy!) &&
            !metricsMap.Values.Any(m => HasValidCustomMetric(m, sortBy!)))
        {
            var customNames = metricsMap.Values
                .Where(m => m.CustomMetrics is { Count: > 0 })
                .SelectMany(m => m.CustomMetrics!.Keys)
                .Concat(registeredCustomMetrics)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var customHint = customNames.Count > 0 ? $" Custom metrics: {string.Join(", ", customNames)}." : string.Empty;
            throw new ArgumentException(
                $"Unknown hotspots sortBy '{sortBy}'. Supported values: complexity, total_complexity, god_class, cognitive, total_cognitive, lcom4, coupling, afferent, instability, distance (namespace scope), lines, ctor.{customHint}");
        }

        IOrderedEnumerable<NodeMetrics> ordered = key switch
        {
            "god_class" or "godclass" => filtered
                .OrderByDescending(ComputeGodClassScore)
                .ThenByDescending(m => m.LineCount)
                .ThenByDescending(m => m.CyclomaticComplexity),
            "cognitive" or "cognitive_complexity" => filtered.OrderByDescending(m => m.MaxMethodCognitiveComplexity).ThenByDescending(m => m.CognitiveComplexity),
            "total_cognitive" => filtered.OrderByDescending(m => m.CognitiveComplexity).ThenByDescending(m => m.MaxMethodCognitiveComplexity),
            "lcom4" or "cohesion" => filtered.OrderByDescending(m => m.Lcom4).ThenByDescending(m => m.EfferentCoupling),
            "coupling" or "ce" or "efferent" => filtered.OrderByDescending(m => m.EfferentCoupling).ThenByDescending(m => m.AfferentCoupling),
            "afferent" or "ca" => filtered.OrderByDescending(m => m.AfferentCoupling).ThenByDescending(m => m.EfferentCoupling),
            "instability" => filtered.OrderByDescending(m => m.Instability).ThenByDescending(m => m.EfferentCoupling),
            "distance" => filtered.OrderByDescending(m => m.DistanceFromMainSequence ?? 0).ThenByDescending(m => m.EfferentCoupling),
            "lines" or "loc" or "size" => filtered.OrderByDescending(m => m.LineCount),
            "ctor" or "constructor_params" => filtered.OrderByDescending(m => m.ConstructorParameterCount).ThenByDescending(m => m.EfferentCoupling),
            "total_complexity" or "total_cyclomatic" => filtered.OrderByDescending(m => m.CyclomaticComplexity).ThenByDescending(m => m.MaxMethodComplexity),
            "complexity" or "cyclomatic" or "cyclomatic_complexity" => filtered.OrderByDescending(m => m.MaxMethodComplexity).ThenByDescending(m => m.CyclomaticComplexity),
            _ => filtered
                .OrderByDescending(m => HasValidCustomMetric(m, sortBy!))
                .ThenByDescending(m => GetValidCustomMetric(m, sortBy!))
        };

        var items = ordered.Take(Math.Max(1, topN)).ToList();
        int? matchedCount = !string.IsNullOrWhiteSpace(filterPattern) || filtered.Count != metricsMap.Count
            ? filtered.Count
            : null;
        return new HotspotsReport(scope, sortBy!, metricsMap.Count, items, hotspotsNote, matchedCount);
    }

    public static double ComputeGodClassScore(NodeMetrics m) =>
        Math.Round((m.LineCount / 500.0) * (m.CyclomaticComplexity / 50.0) * (m.EfferentCoupling / 20.0), 3);

    private static bool HasValidCustomMetric(NodeMetrics m, string metricName) =>
        m.CustomMetrics is not null &&
        m.CustomMetrics.TryGetValue(metricName, out var v) &&
        !double.IsNaN(v);

    private static double GetValidCustomMetric(NodeMetrics m, string metricName) =>
        m.CustomMetrics is not null &&
        m.CustomMetrics.TryGetValue(metricName, out var v) &&
        !double.IsNaN(v)
            ? v
            : double.NegativeInfinity;
}

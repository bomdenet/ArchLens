using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HotspotsReportBuilder
{
    private static readonly HashSet<string> TypeOnlyMetricKeys = new(StringComparer.Ordinal)
    {
        "lcom4",
        "cohesion",
        "ctor",
        "constructor_params",
        "god_class",
        "godclass"
    };

    private static readonly HashSet<string> CognitiveMetricKeys = new(StringComparer.Ordinal)
    {
        "cognitive",
        "cognitive_complexity",
        "total_cognitive"
    };

    private static readonly HashSet<string> DefaultExcludedMetricKeys = new(StringComparer.Ordinal)
    {
        "lcom4",
        "cohesion",
        "ctor",
        "constructor_params"
    };

    private static readonly HashSet<string> BuiltInSortKeys = new(StringComparer.Ordinal)
    {
        "god_class",
        "godclass",
        "cognitive",
        "cognitive_complexity",
        "total_cognitive",
        "lcom4",
        "cohesion",
        "coupling",
        "ce",
        "efferent",
        "afferent",
        "ca",
        "instability",
        "distance",
        "lines",
        "loc",
        "size",
        "ctor",
        "constructor_params",
        "complexity",
        "cyclomatic",
        "cyclomatic_complexity",
        "total_complexity",
        "total_cyclomatic",
        "churn",
        "git_churn",
        "churn_complexity",
        "risk",
        "hotspot",
        "coverage",
        "low_coverage"
    };

    private static readonly HashSet<string> GodClassSortKeys = new(StringComparer.Ordinal) { "god_class", "godclass" };
    private static readonly HashSet<string> CognitiveSortKeys = new(StringComparer.Ordinal) { "cognitive", "cognitive_complexity" };
    private static readonly HashSet<string> CohesionSortKeys = new(StringComparer.Ordinal) { "lcom4", "cohesion" };
    private static readonly HashSet<string> CouplingSortKeys = new(StringComparer.Ordinal) { "coupling", "ce", "efferent" };
    private static readonly HashSet<string> AfferentSortKeys = new(StringComparer.Ordinal) { "afferent", "ca" };
    private static readonly HashSet<string> LineSortKeys = new(StringComparer.Ordinal) { "lines", "loc", "size" };
    private static readonly HashSet<string> CtorSortKeys = new(StringComparer.Ordinal) { "ctor", "constructor_params" };
    private static readonly HashSet<string> TotalComplexitySortKeys = new(StringComparer.Ordinal) { "total_complexity", "total_cyclomatic" };
    private static readonly HashSet<string> ComplexitySortKeys = new(StringComparer.Ordinal) { "complexity", "cyclomatic", "cyclomatic_complexity" };
    private static readonly HashSet<string> ChurnSortKeys = new(StringComparer.Ordinal) { "churn", "git_churn" };
    private static readonly HashSet<string> ChurnComplexitySortKeys = new(StringComparer.Ordinal) { "churn_complexity", "risk", "hotspot" };
    private static readonly HashSet<string> CoverageSortKeys = new(StringComparer.Ordinal) { "coverage", "low_coverage" };

    public static HotspotsReport GetHotspots(
        MetricsEngine metricsEngine,
        CodeGraph graph,
        string sortBy = "complexity",
        string? filterPattern = null,
        NodeKind scope = NodeKind.Type,
        int topN = 15,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        HotspotSignalSet? signals = null)
    {
        var key = (sortBy ?? string.Empty).Trim().ToLowerInvariant();
        ValidateArguments(graph, scope, key, sortBy, signals);

        var metricsMap = CalculateMetricsMap(metricsEngine, graph, scope, extraMetricCalculators);
        var filtered = metricsMap.Values
            .Where(m => GlobMatcher.IsMatch(m.Name, filterPattern))
            .ToList();

        string? hotspotsNote;
        (filtered, hotspotsNote) = ApplyDefaultMetricExclusions(graph, scope, key, filterPattern, filtered);

        ValidateKnownMetricOrThrow(key, sortBy, metricsMap, metricsEngine, extraMetricCalculators);
        filtered = HotspotSignalEnricher.Enrich(graph, scope, filtered, signals);

        var ordered = OrderMetrics(filtered, key, sortBy);
        var items = ordered.Take(Math.Max(1, topN)).ToList();
        int? matchedCount = !string.IsNullOrWhiteSpace(filterPattern) || filtered.Count != metricsMap.Count
            ? filtered.Count
            : null;
        return new HotspotsReport(scope, sortBy!, metricsMap.Count, items, hotspotsNote, matchedCount);
    }

    private static void ValidateArguments(CodeGraph graph, NodeKind scope, string key, string? sortBy, HotspotSignalSet? signals)
    {
        if (key == "distance" && scope != NodeKind.Namespace)
        {
            throw new ArgumentException("Metric 'distance' (Distance from Main Sequence) is only defined at scope='namespace'. Pass scope: 'namespace'.");
        }

        if ((scope == NodeKind.Method || scope == NodeKind.Namespace) && TypeOnlyMetricKeys.Contains(key))
        {
            var scopeLabel = scope == NodeKind.Method ? "method" : "namespace";
            throw new ArgumentException($"Metric '{sortBy}' is only defined at type scope (not scope='{scopeLabel}'). Pass scope: 'type'.");
        }

        if (graph.LoadStatus?.Approximate == true && CognitiveMetricKeys.Contains(key))
        {
            throw new ArgumentException("Cognitive complexity is unavailable with backend='il'. Use the Roslyn backend instead (--backend roslyn / backend: 'roslyn').");
        }

        ValidateSignals(key, sortBy, signals);
    }

    private static void ValidateSignals(string key, string? sortBy, HotspotSignalSet? signals)
    {
        if ((ChurnSortKeys.Contains(key) || ChurnComplexitySortKeys.Contains(key)) && signals?.FileChurn is null)
        {
            throw new ArgumentException(
                $"Sorting by '{sortBy}' requires git churn signals. Provide git churn data with --git-days (CLI) or gitDays (MCP).");
        }

        if (CoverageSortKeys.Contains(key) && signals?.FileCoverage is null)
        {
            throw new ArgumentException(
                $"Sorting by '{sortBy}' requires coverage signals. Provide a coverage XML file with --coverage (CLI) or coverageFile (MCP).");
        }
    }

    private static IReadOnlyDictionary<string, NodeMetrics> CalculateMetricsMap(
        MetricsEngine metricsEngine,
        CodeGraph graph,
        NodeKind scope,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators)
    {
        return scope switch
        {
            NodeKind.Namespace => metricsEngine.CalculateNamespaceMetrics(graph, extraMetricCalculators),
            NodeKind.Method => metricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators),
            _ => metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators)
        };
    }

    private static (List<NodeMetrics> Filtered, string? Note) ApplyDefaultMetricExclusions(
        CodeGraph graph,
        NodeKind scope,
        string key,
        string? filterPattern,
        List<NodeMetrics> filtered)
    {
        if (scope != NodeKind.Type ||
            !string.IsNullOrWhiteSpace(filterPattern) ||
            !DefaultExcludedMetricKeys.Contains(key))
        {
            return (filtered, null);
        }

        var ruleMetricName = key is "lcom4" or "cohesion" ? "lcom4" : "constructor_params";
        var beforeCount = filtered.Count;
        var kept = filtered
            .Where(m => !MaxMetricRule.ShouldExcludeEfOrGeneratedNode(graph, m, ruleMetricName))
            .ToList();
        var excludedCount = beforeCount - kept.Count;
        if (excludedCount <= 0)
        {
            return (kept, null);
        }

        var note = ruleMetricName == "constructor_params"
            ? $"{excludedCount} record/data type(s) excluded by default; pass a filter (e.g. '*') to include all types."
            : $"{excludedCount} EF/generated/UI/options type(s) excluded by default; pass a filter (e.g. '*') to include all types.";
        return (kept, note);
    }

    private static void ValidateKnownMetricOrThrow(
        string key,
        string? sortBy,
        IReadOnlyDictionary<string, NodeMetrics> metricsMap,
        MetricsEngine metricsEngine,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators)
    {
        if (BuiltInSortKeys.Contains(key))
        {
            return;
        }

        var registeredCustomMetrics = metricsEngine.GetRegisteredCustomMetricNames(extraMetricCalculators);
        if (registeredCustomMetrics.Contains(sortBy!) ||
            metricsMap.Values.Any(m => HasValidCustomMetric(m, sortBy!)))
        {
            return;
        }

        var customNames = metricsMap.Values
            .Where(m => m.CustomMetrics is { Count: > 0 })
            .SelectMany(m => m.CustomMetrics!.Keys)
            .Concat(registeredCustomMetrics)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var customHint = customNames.Count > 0 ? $" Custom metrics: {string.Join(", ", customNames)}." : string.Empty;
        throw new ArgumentException(
            $"Unknown hotspots sortBy '{sortBy}'. Supported values: complexity, total_complexity, god_class, cognitive, total_cognitive, lcom4, coupling, afferent, instability, distance (namespace scope), lines, ctor, churn, churn_complexity, coverage.{customHint}");
    }

    private static IOrderedEnumerable<NodeMetrics> OrderMetrics(
        List<NodeMetrics> filtered,
        string key,
        string? sortBy)
    {
        if (IsSignalSortKey(key))
        {
            return OrderBySignalMetric(filtered, key);
        }
        if (GodClassSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(ComputeGodClassScore)
                .ThenByDescending(m => m.LineCount)
                .ThenByDescending(m => m.CyclomaticComplexity);
        }
        if (CognitiveSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.MaxMethodCognitiveComplexity)
                .ThenByDescending(m => m.CognitiveComplexity);
        }
        if (key == "total_cognitive")
        {
            return filtered
                .OrderByDescending(m => m.CognitiveComplexity)
                .ThenByDescending(m => m.MaxMethodCognitiveComplexity);
        }
        if (CohesionSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.Lcom4)
                .ThenByDescending(m => m.EfferentCoupling);
        }
        if (CouplingSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.EfferentCoupling)
                .ThenByDescending(m => m.AfferentCoupling);
        }
        if (AfferentSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.AfferentCoupling)
                .ThenByDescending(m => m.EfferentCoupling);
        }
        if (key == "instability")
        {
            return filtered
                .OrderByDescending(m => m.Instability)
                .ThenByDescending(m => m.EfferentCoupling);
        }
        if (key == "distance")
        {
            return filtered
                .OrderByDescending(m => m.DistanceFromMainSequence ?? 0)
                .ThenByDescending(m => m.EfferentCoupling);
        }
        if (LineSortKeys.Contains(key))
        {
            return filtered.OrderByDescending(m => m.LineCount);
        }
        if (CtorSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.ConstructorParameterCount)
                .ThenByDescending(m => m.EfferentCoupling);
        }
        if (TotalComplexitySortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.CyclomaticComplexity)
                .ThenByDescending(m => m.MaxMethodComplexity);
        }
        if (ComplexitySortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.MaxMethodComplexity)
                .ThenByDescending(m => m.CyclomaticComplexity);
        }
        return filtered
            .OrderByDescending(m => HasValidCustomMetric(m, sortBy!))
            .ThenByDescending(m => GetValidCustomMetric(m, sortBy!));
    }

    private static bool IsSignalSortKey(string key) =>
        ChurnSortKeys.Contains(key) ||
        ChurnComplexitySortKeys.Contains(key) ||
        CoverageSortKeys.Contains(key);

    private static IOrderedEnumerable<NodeMetrics> OrderBySignalMetric(
        List<NodeMetrics> filtered,
        string key)
    {
        if (ChurnSortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.GitCommits ?? 0)
                .ThenByDescending(m => m.GitChurnLines ?? 0)
                .ThenByDescending(m => m.MaxMethodComplexity);
        }
        if (ChurnComplexitySortKeys.Contains(key))
        {
            return filtered
                .OrderByDescending(m => m.HotspotScore ?? 0)
                .ThenByDescending(m => m.GitCommits ?? 0)
                .ThenByDescending(m => m.MaxMethodComplexity);
        }
        return filtered
            .OrderBy(m => m.CoverageRate.HasValue ? 0 : 1)
            .ThenBy(m => m.CoverageRate ?? 1.0)
            .ThenByDescending(m => m.MaxMethodComplexity);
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

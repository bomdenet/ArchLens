using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static class McpHotspotsFormatter
{
    private static readonly HashSet<string> ValidHotspotFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "name", "nodeid", "ca", "afferent", "afferentcoupling", "ce", "efferent", "efferentcoupling",
        "instability", "abstractness", "distance", "distancefrommainsequence",
        "cc", "complexity", "cyclomaticcomplexity", "maxcc", "maxmethodcomplexity",
        "cognitive", "cognitivecomplexity", "maxcognitive", "maxmethodcognitive", "maxmethodcognitivecomplexity",
        "peakcomplexitymethod", "peakcognitivemethod",
        "lcom4", "lines", "loc", "linecount", "ctor", "constructorparams", "constructorparametercount",
        "location", "custommetrics", "godclassscore",
        "gitcommits", "commits", "gitchurnlines", "churnlines", "churn",
        "coveragerate", "coverage", "hotspotscore", "risk", "score"
    };

    public static object FormatHotspots(
        CodeGraph graph,
        HotspotsReport report,
        int offset,
        int topN,
        string? fields,
        bool summaryOnly)
    {
        var allItems = report.Items;
        var safeOffset = Math.Max(0, offset);
        var paged = summaryOnly ? [] : allItems.Skip(safeOffset).Take(topN).ToList();
        var truncated = !summaryOnly && (safeOffset + paged.Count < allItems.Count);
        var parsedFields = McpFormattingHelpers.ParseFields(fields);
        var includeAll = parsedFields is { Count: > 0 } && parsedFields.Contains("all");
        var duplicateTypeNames = BuildDuplicateTypeNames(graph, report, summaryOnly);

        var isApproximate = graph.LoadStatus?.Approximate == true;
        var itemsPayload = summaryOnly
            ? null
            : paged.Select(m => ProjectHotspotItem(graph, m, report.SortBy, parsedFields, includeAll, isApproximate, duplicateTypeNames)).ToList();

        return new
        {
            scope = report.Scope,
            sortBy = report.SortBy,
            totalEvaluated = report.TotalEvaluated,
            matchedCount = allItems.Count,
            returned = summaryOnly ? (int?)null : paged.Count,
            offset = safeOffset > 0 ? (int?)safeOffset : null,
            nextOffset = truncated ? (int?)(safeOffset + paged.Count) : null,
            truncated,
            note = report.Note,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(graph.LoadStatus),
            items = itemsPayload
        };
    }

    public static void ValidateHotspotFields(string? fields, IEnumerable<string>? customMetricNames = null)
    {
        var parsed = McpFormattingHelpers.ParseFields(fields);
        if (parsed is null) return;
        HashSet<string>? allowedCustom = null;
        if (customMetricNames is not null)
        {
            allowedCustom = new HashSet<string>(customMetricNames.Where(n => !string.IsNullOrWhiteSpace(n)), StringComparer.OrdinalIgnoreCase);
        }
        var invalid = parsed
            .Where(f => !ValidHotspotFields.Contains(f) && (allowedCustom is null || !allowedCustom.Contains(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (invalid.Count > 0)
        {
            var customSuffix = allowedCustom is { Count: > 0 }
                ? $", or loaded custom metrics: {string.Join(", ", allowedCustom.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))}"
                : string.Empty;
            throw new ArgumentException(
                $"Unknown hotspots fields: {string.Join(", ", invalid)}. Supported fields: all, name, nodeId, afferentCoupling (ca), efferentCoupling (ce), instability, abstractness, distanceFromMainSequence (distance), cyclomaticComplexity (cc), maxMethodComplexity (maxCc), cognitiveComplexity (cognitive), maxMethodCognitiveComplexity (maxMethodCognitive), lcom4, lineCount (lines), constructorParameterCount (ctor), godClassScore, gitCommits, gitChurnLines, coverageRate, hotspotScore, location, customMetrics{customSuffix}.");
        }
    }

    private static HashSet<string>? BuildDuplicateTypeNames(
        CodeGraph graph,
        HotspotsReport report,
        bool summaryOnly)
    {
        if (summaryOnly) return null;
        if (report.Scope != NodeKind.Type) return null;
        var projByFullName = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in graph.GetNodes(NodeKind.Type))
        {
            if (string.IsNullOrWhiteSpace(t.ProjectName)) continue;
            if (!projByFullName.TryGetValue(t.FullName, out var firstProj))
            {
                projByFullName[t.FullName] = t.ProjectName;
                continue;
            }
            if (!string.Equals(firstProj, t.ProjectName, StringComparison.Ordinal))
            {
                duplicates.Add(t.FullName);
            }
        }
        return duplicates.Count > 0 ? duplicates : null;
    }

    private static Dictionary<string, object?> ProjectHotspotItem(
        CodeGraph graph,
        NodeMetrics m,
        string sortBy,
        HashSet<string>? requestedFields,
        bool includeAll,
        bool isApproximate = false,
        HashSet<string>? duplicateTypeNames = null)
    {
        var displayName = m.Name;
        if (m.Kind == NodeKind.Method)
        {
            displayName = McpFormattingHelpers.CompactMethodDisplayName(m.Name);
        }
        else if (m.Kind == NodeKind.Type && duplicateTypeNames is not null && duplicateTypeNames.Contains(m.Name))
        {
            var projName = graph.FindNode(m.NodeId)?.ProjectName;
            if (!string.IsNullOrWhiteSpace(projName))
            {
                displayName = $"{projName}::{m.Name}";
            }
        }

        var d = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = displayName
        };
        if (m.NodeId.Contains("::", StringComparison.Ordinal) &&
            !string.Equals(m.NodeId, displayName, StringComparison.Ordinal))
        {
            d["nodeId"] = m.NodeId;
        }

        if (includeAll)
        {
            AddAllHotspotFields(d, m, isApproximate);
            return d;
        }

        if (requestedFields is { Count: > 0 })
        {
            AddRequestedHotspotFields(d, m, requestedFields, isApproximate);
            return d;
        }

        AddDefaultSortMetrics(d, m, sortBy, isApproximate);
        d["lines"] = m.LineCount;
        if (m.Location is not null)
        {
            d["location"] = m.Location.ToShortString();
        }
        return d;
    }

    private static void AddDefaultSortMetrics(Dictionary<string, object?> d, NodeMetrics m, string sortBy, bool isApproximate)
    {
        var key = sortBy.ToLowerInvariant();
        if (TryAddComplexitySortMetrics(d, m, key, isApproximate)) return;
        if (TryAddCouplingSortMetrics(d, m, key)) return;
        if (TryAddSignalSortMetrics(d, m, key)) return;
        AddFallbackSortMetrics(d, m, sortBy);
    }

    private static bool TryAddSignalSortMetrics(Dictionary<string, object?> d, NodeMetrics m, string key)
    {
        switch (key)
        {
            case "churn" or "git_churn":
                AddChurnSortMetrics(d, m);
                return true;
            case "churn_complexity" or "risk" or "hotspot":
                AddChurnComplexitySortMetrics(d, m);
                return true;
            case "coverage" or "low_coverage":
                AddCoverageSortMetrics(d, m);
                return true;
            default:
                return false;
        }
    }

    private static void AddChurnSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        SetOptionalGitCommits(d, m);
        SetOptionalGitChurnLines(d, m);
        SetOptionalHotspotScore(d, m);
        SetOptionalCoverageRate(d, m);
        AddComplexityPair(d, m);
    }

    private static void AddChurnComplexitySortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        SetOptionalHotspotScore(d, m);
        SetOptionalGitCommits(d, m);
        SetOptionalGitChurnLines(d, m);
        SetOptionalCoverageRate(d, m);
        if (m.Kind != NodeKind.Method)
        {
            d["lcom4"] = m.Lcom4;
        }
        AddComplexityPair(d, m);
    }

    private static void AddCoverageSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        SetOptionalCoverageRate(d, m);
        SetOptionalGitCommits(d, m);
        SetOptionalHotspotScore(d, m);
        AddComplexityPair(d, m);
    }

    private static void AddComplexityPair(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["cyclomaticComplexity"] = m.CyclomaticComplexity;
        if (m.Kind != NodeKind.Method)
        {
            d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
        }
    }

    private static bool TryAddComplexitySortMetrics(
        Dictionary<string, object?> d,
        NodeMetrics m,
        string key,
        bool isApproximate)
    {
        switch (key)
        {
            case "god_class" or "godclass":
                AddGodClassSortMetrics(d, m);
                return true;
            case "cognitive" or "cognitive_complexity":
                AddCognitiveSortMetrics(d, m, isApproximate);
                return true;
            case "total_cognitive":
                AddTotalCognitiveSortMetrics(d, m, isApproximate);
                return true;
            case "lines" or "loc" or "size":
                AddSizeSortMetrics(d, m);
                return true;
            case "total_complexity" or "total_cyclomatic":
                AddTotalComplexitySortMetrics(d, m);
                return true;
            case "complexity" or "cyclomatic" or "cyclomatic_complexity":
                AddDefaultComplexityMetrics(d, m);
                return true;
            default:
                return false;
        }
    }

    private static bool TryAddCouplingSortMetrics(
        Dictionary<string, object?> d,
        NodeMetrics m,
        string key)
    {
        switch (key)
        {
            case "lcom4" or "cohesion":
                AddLcom4SortMetrics(d, m);
                return true;
            case "coupling" or "ce" or "efferent":
                AddCouplingSortMetrics(d, m);
                return true;
            case "afferent" or "ca":
                AddAfferentSortMetrics(d, m);
                return true;
            case "instability":
                AddInstabilitySortMetrics(d, m);
                return true;
            case "distance":
                AddDistanceSortMetrics(d, m);
                return true;
            case "ctor" or "constructor_params":
                AddConstructorSortMetrics(d, m);
                return true;
            default:
                return false;
        }
    }

    private static void AddGodClassSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["godClassScore"] = ArchitectureAnalyzerService.ComputeGodClassScore(m);
        d["cyclomaticComplexity"] = m.CyclomaticComplexity;
        d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
        if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
        d["efferentCoupling"] = m.EfferentCoupling;
    }

    private static void AddCognitiveSortMetrics(Dictionary<string, object?> d, NodeMetrics m, bool isApproximate)
    {
        if (isApproximate) return;
        if (m.Kind == NodeKind.Method)
        {
            d["cognitive"] = m.CognitiveComplexity;
            return;
        }
        d["maxMethodCognitive"] = m.MaxMethodCognitiveComplexity;
        d["cognitive"] = m.CognitiveComplexity;
        if (!string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName;
    }

    private static void AddTotalCognitiveSortMetrics(Dictionary<string, object?> d, NodeMetrics m, bool isApproximate)
    {
        if (isApproximate) return;
        d["cognitive"] = m.CognitiveComplexity;
        if (m.Kind == NodeKind.Method) return;
        d["maxMethodCognitive"] = m.MaxMethodCognitiveComplexity;
        if (!string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName;
    }

    private static void AddLcom4SortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["lcom4"] = m.Lcom4;
        d["efferentCoupling"] = m.EfferentCoupling;
    }

    private static void AddCouplingSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["efferentCoupling"] = m.EfferentCoupling;
        d["afferentCoupling"] = m.AfferentCoupling;
        d["instability"] = m.Instability;
    }

    private static void AddAfferentSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["afferentCoupling"] = m.AfferentCoupling;
        d["efferentCoupling"] = m.EfferentCoupling;
    }

    private static void AddInstabilitySortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["instability"] = m.Instability;
        d["efferentCoupling"] = m.EfferentCoupling;
        d["afferentCoupling"] = m.AfferentCoupling;
    }

    private static void AddDistanceSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["distanceFromMainSequence"] = m.DistanceFromMainSequence;
        d["abstractness"] = m.Abstractness;
        d["instability"] = m.Instability;
    }

    private static void AddSizeSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.Kind == NodeKind.Method)
        {
            d["cyclomaticComplexity"] = m.CyclomaticComplexity;
            return;
        }
        d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
        if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
    }

    private static void AddConstructorSortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["constructorParameterCount"] = m.ConstructorParameterCount;
        d["efferentCoupling"] = m.EfferentCoupling;
    }

    private static void AddTotalComplexitySortMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        d["cyclomaticComplexity"] = m.CyclomaticComplexity;
        if (m.Kind == NodeKind.Method) return;
        d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
        if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
    }

    private static void AddDefaultComplexityMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.Kind == NodeKind.Method)
        {
            d["cyclomaticComplexity"] = m.CyclomaticComplexity;
            return;
        }
        d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
        d["cyclomaticComplexity"] = m.CyclomaticComplexity;
        if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
    }

    private static void AddFallbackSortMetrics(Dictionary<string, object?> d, NodeMetrics m, string sortBy)
    {
        if (m.CustomMetrics is not null && m.CustomMetrics.TryGetValue(sortBy, out var customVal))
        {
            d[sortBy] = customVal;
            return;
        }
        AddDefaultComplexityMetrics(d, m);
    }

    private static void AddAllHotspotFields(Dictionary<string, object?> d, NodeMetrics m, bool isApproximate)
    {
        var isMethod = m.Kind == NodeKind.Method;
        if (!string.Equals(m.NodeId, m.Name, StringComparison.Ordinal) &&
            !string.Equals(m.NodeId, d.GetValueOrDefault("name") as string, StringComparison.Ordinal))
        {
            d["nodeId"] = m.NodeId;
        }
        d["afferentCoupling"] = m.AfferentCoupling;
        d["efferentCoupling"] = m.EfferentCoupling;
        d["instability"] = m.Instability;
        if (m.Abstractness.HasValue) d["abstractness"] = m.Abstractness.Value;
        if (m.DistanceFromMainSequence.HasValue) d["distanceFromMainSequence"] = m.DistanceFromMainSequence.Value;
        d["cyclomaticComplexity"] = m.CyclomaticComplexity;
        if (!isMethod)
        {
            d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
            if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
        }
        if (!isApproximate)
        {
            d["cognitiveComplexity"] = m.CognitiveComplexity;
            if (!isMethod)
            {
                d[MetadataKeys.MaxMethodCognitiveComplexity] = m.MaxMethodCognitiveComplexity;
                if (!string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName;
            }
        }
        if (!isMethod)
        {
            d["lcom4"] = m.Lcom4;
            d["constructorParameterCount"] = m.ConstructorParameterCount;
            d["godClassScore"] = ArchitectureAnalyzerService.ComputeGodClassScore(m);
        }
        d["lineCount"] = m.LineCount;
        AddOptionalSignalFields(d, m);
        if (m.Location is not null) d["location"] = m.Location.ToShortString();
        if (m.CustomMetrics is { Count: > 0 }) d["customMetrics"] = m.CustomMetrics;
    }

    private static void AddOptionalSignalFields(Dictionary<string, object?> d, NodeMetrics m)
    {
        SetOptionalGitCommits(d, m);
        SetOptionalGitChurnLines(d, m);
        SetOptionalCoverageRate(d, m);
        SetOptionalHotspotScore(d, m);
    }

    private static void AddRequestedHotspotFields(Dictionary<string, object?> d, NodeMetrics m, HashSet<string> fields, bool isApproximate)
    {
        foreach (var field in fields)
        {
            AddRequestedHotspotField(d, m, field, isApproximate);
        }
    }

    private static void AddRequestedHotspotField(
        Dictionary<string, object?> d,
        NodeMetrics m,
        string field,
        bool isApproximate)
    {
        var normalized = field.ToLowerInvariant();
        if (TryAddCouplingOrStructureField(d, m, normalized)) return;
        if (TryAddComplexityField(d, m, normalized, isApproximate)) return;
        AddMiscRequestedField(d, m, field, normalized);
    }

    private static bool TryAddCouplingOrStructureField(
        Dictionary<string, object?> d,
        NodeMetrics m,
        string normalized)
    {
        switch (normalized)
        {
            case "nodeid": d["nodeId"] = m.NodeId; return true;
            case "ca" or "afferent" or "afferentcoupling": d["afferentCoupling"] = m.AfferentCoupling; return true;
            case "ce" or "efferent" or "efferentcoupling": d["efferentCoupling"] = m.EfferentCoupling; return true;
            case "instability": d["instability"] = m.Instability; return true;
            case "abstractness": SetOptionalAbstractness(d, m); return true;
            case "distance" or "distancefrommainsequence": SetOptionalDistance(d, m); return true;
            case "lcom4": d["lcom4"] = m.Lcom4; return true;
            case "location": SetLocation(d, m); return true;
            default: return false;
        }
    }

    private static bool TryAddComplexityField(
        Dictionary<string, object?> d,
        NodeMetrics m,
        string normalized,
        bool isApproximate)
    {
        switch (normalized)
        {
            case "cc" or "complexity" or "cyclomaticcomplexity": d["cyclomaticComplexity"] = m.CyclomaticComplexity; return true;
            case "maxcc" or "maxmethodcomplexity": d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity; return true;
            case "cognitive" or "cognitivecomplexity": SetOptionalCognitive(d, m, isApproximate); return true;
            case "maxcognitive" or "maxmethodcognitive" or "maxmethodcognitivecomplexity": SetOptionalMaxCognitive(d, m, isApproximate); return true;
            case "peakcomplexitymethod": SetOptionalPeakComplexityMethod(d, m); return true;
            case "peakcognitivemethod": SetOptionalPeakCognitiveMethod(d, m, isApproximate); return true;
            default: return false;
        }
    }

    private static void AddMiscRequestedField(
        Dictionary<string, object?> d,
        NodeMetrics m,
        string field,
        string normalized)
    {
        if (TryAddSignalField(d, m, normalized)) return;

        switch (normalized)
        {
            case "lines" or "loc" or "linecount": d["lineCount"] = m.LineCount; return;
            case "ctor" or "constructorparams" or "constructorparametercount": d["constructorParameterCount"] = m.ConstructorParameterCount; return;
            case "godclassscore": d["godClassScore"] = ArchitectureAnalyzerService.ComputeGodClassScore(m); return;
            case "custommetrics": SetCustomMetrics(d, m); return;
            default: SetMatchingCustomMetric(d, m, field); return;
        }
    }

    private static bool TryAddSignalField(Dictionary<string, object?> d, NodeMetrics m, string normalized)
    {
        switch (normalized)
        {
            case "gitcommits" or "commits": SetOptionalGitCommits(d, m); return true;
            case "gitchurnlines" or "churnlines" or "churn": SetOptionalGitChurnLines(d, m); return true;
            case "coveragerate" or "coverage": SetOptionalCoverageRate(d, m); return true;
            case "hotspotscore" or "risk" or "score": SetOptionalHotspotScore(d, m); return true;
            default: return false;
        }
    }

    private static void SetOptionalGitCommits(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.GitCommits.HasValue) d["gitCommits"] = m.GitCommits.Value;
    }

    private static void SetOptionalGitChurnLines(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.GitChurnLines.HasValue) d["gitChurnLines"] = m.GitChurnLines.Value;
    }

    private static void SetOptionalCoverageRate(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.CoverageRate.HasValue) d["coverageRate"] = m.CoverageRate.Value;
    }

    private static void SetOptionalHotspotScore(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.HotspotScore.HasValue) d["hotspotScore"] = m.HotspotScore.Value;
    }

    private static void SetOptionalAbstractness(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.Abstractness.HasValue) d["abstractness"] = m.Abstractness.Value;
    }

    private static void SetOptionalDistance(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.DistanceFromMainSequence.HasValue) d["distanceFromMainSequence"] = m.DistanceFromMainSequence.Value;
    }

    private static void SetLocation(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.Location is not null) d["location"] = m.Location.ToShortString();
    }

    private static void SetOptionalCognitive(Dictionary<string, object?> d, NodeMetrics m, bool isApproximate)
    {
        if (!isApproximate) d["cognitiveComplexity"] = m.CognitiveComplexity;
    }

    private static void SetOptionalMaxCognitive(Dictionary<string, object?> d, NodeMetrics m, bool isApproximate)
    {
        if (!isApproximate) d[MetadataKeys.MaxMethodCognitiveComplexity] = m.MaxMethodCognitiveComplexity;
    }

    private static void SetOptionalPeakComplexityMethod(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
    }

    private static void SetOptionalPeakCognitiveMethod(Dictionary<string, object?> d, NodeMetrics m, bool isApproximate)
    {
        if (isApproximate) return;
        if (string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) return;
        d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName;
    }

    private static void SetCustomMetrics(Dictionary<string, object?> d, NodeMetrics m)
    {
        if (m.CustomMetrics is { Count: > 0 }) d["customMetrics"] = m.CustomMetrics;
    }

    private static void SetMatchingCustomMetric(Dictionary<string, object?> d, NodeMetrics m, string field)
    {
        if (m.CustomMetrics is null) return;
        foreach (var kvp in m.CustomMetrics)
        {
            if (string.Equals(kvp.Key, field, StringComparison.OrdinalIgnoreCase))
            {
                d[kvp.Key] = kvp.Value;
                break;
            }
        }
    }
}

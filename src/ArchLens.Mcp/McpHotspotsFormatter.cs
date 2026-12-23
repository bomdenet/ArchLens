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
        "location", "custommetrics", "godclassscore"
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

        HashSet<string>? duplicateTypeNames = null;
        if (!summaryOnly && report.Scope == NodeKind.Type)
        {
            var projByFullName = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var t in graph.GetNodes(NodeKind.Type))
            {
                if (string.IsNullOrWhiteSpace(t.ProjectName)) continue;
                if (!projByFullName.TryGetValue(t.FullName, out var firstProj))
                {
                    projByFullName[t.FullName] = t.ProjectName;
                }
                else if (!string.Equals(firstProj, t.ProjectName, StringComparison.Ordinal))
                {
                    duplicateTypeNames ??= new HashSet<string>(StringComparer.Ordinal);
                    duplicateTypeNames.Add(t.FullName);
                }
            }
        }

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
                $"Unknown hotspots fields: {string.Join(", ", invalid)}. Supported fields: all, name, nodeId, afferentCoupling (ca), efferentCoupling (ce), instability, abstractness, distanceFromMainSequence (distance), cyclomaticComplexity (cc), maxMethodComplexity (maxCc), cognitiveComplexity (cognitive), maxMethodCognitiveComplexity (maxMethodCognitive), lcom4, lineCount (lines), constructorParameterCount (ctor), godClassScore, location, customMetrics{customSuffix}.");
        }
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
        var isMethod = m.Kind == NodeKind.Method;
        switch (sortBy.ToLowerInvariant())
        {
            case "god_class" or "godclass":
                d["godClassScore"] = ArchitectureAnalyzerService.ComputeGodClassScore(m);
                d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
                if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
                d["efferentCoupling"] = m.EfferentCoupling;
                break;
            case "cognitive" or "cognitive_complexity":
                if (!isApproximate)
                {
                    if (isMethod)
                    {
                        d["cognitive"] = m.CognitiveComplexity;
                    }
                    else
                    {
                        d["maxMethodCognitive"] = m.MaxMethodCognitiveComplexity;
                        d["cognitive"] = m.CognitiveComplexity;
                        if (!string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName;
                    }
                }
                break;
            case "total_cognitive":
                if (!isApproximate)
                {
                    d["cognitive"] = m.CognitiveComplexity;
                    if (!isMethod)
                    {
                        d["maxMethodCognitive"] = m.MaxMethodCognitiveComplexity;
                        if (!string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName;
                    }
                }
                break;
            case "lcom4" or "cohesion":
                d["lcom4"] = m.Lcom4;
                d["efferentCoupling"] = m.EfferentCoupling;
                break;
            case "coupling" or "ce" or "efferent":
                d["efferentCoupling"] = m.EfferentCoupling;
                d["afferentCoupling"] = m.AfferentCoupling;
                d["instability"] = m.Instability;
                break;
            case "afferent" or "ca":
                d["afferentCoupling"] = m.AfferentCoupling;
                d["efferentCoupling"] = m.EfferentCoupling;
                break;
            case "instability":
                d["instability"] = m.Instability;
                d["efferentCoupling"] = m.EfferentCoupling;
                d["afferentCoupling"] = m.AfferentCoupling;
                break;
            case "distance":
                d["distanceFromMainSequence"] = m.DistanceFromMainSequence;
                d["abstractness"] = m.Abstractness;
                d["instability"] = m.Instability;
                break;
            case "lines" or "loc" or "size":
                if (isMethod)
                {
                    d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                }
                else
                {
                    d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
                    if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
                }
                break;
            case "ctor" or "constructor_params":
                d["constructorParameterCount"] = m.ConstructorParameterCount;
                d["efferentCoupling"] = m.EfferentCoupling;
                break;
            case "total_complexity" or "total_cyclomatic":
                d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                if (!isMethod)
                {
                    d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
                    if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
                }
                break;
            case "complexity" or "cyclomatic" or "cyclomatic_complexity":
                if (isMethod)
                {
                    d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                }
                else
                {
                    d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
                    d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                    if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
                }
                break;
            default:
                if (m.CustomMetrics is not null && m.CustomMetrics.TryGetValue(sortBy, out var customVal))
                {
                    d[sortBy] = customVal;
                }
                else if (isMethod)
                {
                    d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                }
                else
                {
                    d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity;
                    d["cyclomaticComplexity"] = m.CyclomaticComplexity;
                    if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName;
                }
                break;
        }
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
        if (m.Location is not null) d["location"] = m.Location.ToShortString();
        if (m.CustomMetrics is { Count: > 0 }) d["customMetrics"] = m.CustomMetrics;
    }

    private static void AddRequestedHotspotFields(Dictionary<string, object?> d, NodeMetrics m, HashSet<string> fields, bool isApproximate)
    {
        foreach (var field in fields)
        {
            switch (field.ToLowerInvariant())
            {
                case "nodeid": d["nodeId"] = m.NodeId; break;
                case "ca" or "afferent" or "afferentcoupling": d["afferentCoupling"] = m.AfferentCoupling; break;
                case "ce" or "efferent" or "efferentcoupling": d["efferentCoupling"] = m.EfferentCoupling; break;
                case "instability": d["instability"] = m.Instability; break;
                case "abstractness": if (m.Abstractness.HasValue) d["abstractness"] = m.Abstractness.Value; break;
                case "distance" or "distancefrommainsequence": if (m.DistanceFromMainSequence.HasValue) d["distanceFromMainSequence"] = m.DistanceFromMainSequence.Value; break;
                case "cc" or "complexity" or "cyclomaticcomplexity": d["cyclomaticComplexity"] = m.CyclomaticComplexity; break;
                case "maxcc" or "maxmethodcomplexity": d[MetadataKeys.MaxMethodComplexity] = m.MaxMethodComplexity; break;
                case "cognitive" or "cognitivecomplexity": if (!isApproximate) d["cognitiveComplexity"] = m.CognitiveComplexity; break;
                case "maxcognitive" or "maxmethodcognitive" or "maxmethodcognitivecomplexity": if (!isApproximate) d[MetadataKeys.MaxMethodCognitiveComplexity] = m.MaxMethodCognitiveComplexity; break;
                case "peakcomplexitymethod": if (!string.IsNullOrWhiteSpace(m.PeakComplexityMethodName)) d[MetadataKeys.PeakComplexityMethod] = m.PeakComplexityMethodName; break;
                case "peakcognitivemethod": if (!isApproximate && !string.IsNullOrWhiteSpace(m.PeakCognitiveMethodName)) d[MetadataKeys.PeakCognitiveMethod] = m.PeakCognitiveMethodName; break;
                case "lcom4": d["lcom4"] = m.Lcom4; break;
                case "lines" or "loc" or "linecount": d["lineCount"] = m.LineCount; break;
                case "ctor" or "constructorparams" or "constructorparametercount": d["constructorParameterCount"] = m.ConstructorParameterCount; break;
                case "godclassscore": d["godClassScore"] = ArchitectureAnalyzerService.ComputeGodClassScore(m); break;
                case "location": if (m.Location is not null) d["location"] = m.Location.ToShortString(); break;
                case "custommetrics": if (m.CustomMetrics is { Count: > 0 }) d["customMetrics"] = m.CustomMetrics; break;
                default:
                    if (m.CustomMetrics is not null)
                    {
                        foreach (var kvp in m.CustomMetrics)
                        {
                            if (string.Equals(kvp.Key, field, StringComparison.OrdinalIgnoreCase))
                            {
                                d[kvp.Key] = kvp.Value;
                                break;
                            }
                        }
                    }
                    break;
            }
        }
    }
}

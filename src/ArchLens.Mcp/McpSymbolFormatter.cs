using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static class McpSymbolFormatter
{
    private static readonly HashSet<string> ValidInspectSymbolFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "id", "name", "kind", "typeKind", "project", "namespace", "accessibility",
        "isAbstract", "isStatic", MetadataKeys.IsSynthetic, "location", "lineCount", "memberCount",
        "constructorParameterCount", "metrics", "methods", MetadataKeys.Lcom4Clusters, "outgoingCount", "incomingCount",
        "offset", "incomingOffset", "outgoingDependencies", "incomingDependents",
        "outgoingTruncated", "incomingTruncated", "nextOffset", "incomingNextOffset",
        "truncated", "loadStatus"
    };

    private static readonly HashSet<string> ValidImpactFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "nodeId", "name", "project", "projectName", "distance", "category", "location"
    };

    public static object FormatSymbolInspection(
        SymbolInspectionReport report,
        GraphLoadStatus? loadStatus,
        string? fields,
        int maxEdges,
        int offset,
        int? incomingOffset = null,
        CodeGraph? graph = null)
    {
        var node = report.Node;
        var m = report.Metrics;
        var safeOutOffset = Math.Max(0, offset);
        var safeInOffset = Math.Max(0, incomingOffset ?? 0);
        var safeMaxEdges = Math.Clamp(maxEdges, 1, 200);

        var outPaged = PageEdges(report.OutgoingDependencies, safeOutOffset, safeMaxEdges);
        var inPaged = PageEdges(report.IncomingDependents, safeInOffset, safeMaxEdges);
        var outTrunc = IsEdgeListTruncated(safeOutOffset, outPaged.Count, report.OutgoingDependencies.Count);
        var inTrunc = IsEdgeListTruncated(safeInOffset, inPaged.Count, report.IncomingDependents.Count);
        var isSynthetic = IsSyntheticNode(node);

        var typeMethods = BuildTypeMethodsPayload(node, graph, loadStatus);
        var lcom4Clusters = BuildLcom4ClustersPayload(node, m, graph);

        var parsedFields = McpFormattingHelpers.ParseFields(fields);
        var full = BuildFullInspectionPayload(
            node, report, m, loadStatus, isSynthetic, typeMethods, lcom4Clusters,
            outPaged, inPaged, safeOutOffset, safeInOffset, safeMaxEdges, outTrunc, inTrunc);

        if (parsedFields is null || parsedFields.Contains("all"))
            return McpFormattingHelpers.StripNulls(full);

        var bothTruncated = outTrunc || inTrunc;
        var explicitValues = BuildExplicitInspectionValues(
            node, isSynthetic, safeOutOffset, safeInOffset, outTrunc, inTrunc, bothTruncated);
        var projected = BuildProjectedInspectionFields(full, parsedFields, explicitValues);
        ApplySelectedEdgeFields(
            projected, parsedFields, report, safeOutOffset, safeInOffset, safeMaxEdges, outTrunc, inTrunc);
        return projected;
    }

    public static object FormatImpact(
        ImpactAnalysisResult result,
        GraphLoadStatus? loadStatus,
        int offset,
        int maxItems,
        bool summaryOnly,
        string? fields,
        bool autoSummarized = false)
    {
        var safeOffset = Math.Max(0, offset);
        var paged = summaryOnly ? [] : result.ImpactedNodes.Skip(safeOffset).Take(maxItems).ToList();
        var truncated = !summaryOnly && (safeOffset + paged.Count < result.TotalTransitiveDependentsCount);
        var parsedFields = McpFormattingHelpers.ParseFields(fields);

        var nodesPayload = summaryOnly
            ? null
            : paged.Select(n => ProjectImpactNode(n, parsedFields)).ToList();

        var note = result.Note;
        if (autoSummarized)
        {
            const string hint = "Auto-summarized because totalTransitiveDependentsCount > 20; pass summaryOnly: false (or an explicit maxItems) to retrieve impactedNodes.";
            note = string.IsNullOrWhiteSpace(note) ? hint : $"{note} {hint}";
        }

        return new
        {
            targetNodeId = result.TargetNodeId,
            targetFullName = string.Equals(result.TargetNodeId, result.TargetFullName, StringComparison.Ordinal) ? null : result.TargetFullName,
            directDependentsCount = result.DirectDependentsCount,
            totalTransitiveDependentsCount = result.TotalTransitiveDependentsCount,
            returnedCount = summaryOnly ? (int?)null : paged.Count,
            offset = safeOffset > 0 ? (int?)safeOffset : null,
            nextOffset = truncated ? (int?)(safeOffset + paged.Count) : null,
            autoSummarized = autoSummarized ? (bool?)true : null,
            truncated,
            affectedProjects = result.AffectedProjects,
            excludedRegistrationCount = result.ExcludedRegistrationCount,
            excludedTestCount = result.ExcludedTestCount,
            topDirectDependents = summaryOnly && result.TopDirectDependents is { Count: > 0 }
                ? result.TopDirectDependents.Select(n => ProjectImpactNode(n, parsedFields)).ToList()
                : null,
            note,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            impactedNodes = nodesPayload
        };
    }

    public static void ValidateInspectSymbolFields(string? fields)
    {
        var parsed = McpFormattingHelpers.ParseFields(fields);
        if (parsed is null) return;
        var invalid = parsed.Where(f => !ValidInspectSymbolFields.Contains(f)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (invalid.Count > 0)
        {
            throw new ArgumentException(
                $"Unknown inspect_symbol fields: {string.Join(", ", invalid)}. Supported fields: all, id, name, kind, typeKind, project, namespace, accessibility, isAbstract, isStatic, isSynthetic, location, lineCount, memberCount, constructorParameterCount, metrics, methods, lcom4Clusters, outgoingCount, incomingCount, outgoingDependencies, incomingDependents, truncated, loadStatus.");
        }
    }

    public static void ValidateImpactFields(string? fields)
    {
        var parsed = McpFormattingHelpers.ParseFields(fields);
        if (parsed is null) return;
        var invalid = parsed.Where(f => !ValidImpactFields.Contains(f)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        if (invalid.Count > 0)
        {
            throw new ArgumentException(
                $"Unknown impact fields: {string.Join(", ", invalid)}. Supported fields: all, nodeId, name, project, distance, category, location.");
        }
    }

    private static List<object> PageEdges(
        IReadOnlyList<SymbolDependencyDto> edges,
        int offset,
        int maxEdges) =>
        edges.Skip(offset).Take(maxEdges).Select(McpFormattingHelpers.FormatEdgeDto).ToList();

    private static bool IsEdgeListTruncated(int offset, int pageCount, int totalCount) =>
        offset + pageCount < totalCount;

    private static bool IsSyntheticNode(CodeNode node) =>
        node.Metadata?.TryGetValue(MetadataKeys.IsSynthetic, out var syn) == true &&
        syn.Equals("true", StringComparison.OrdinalIgnoreCase);

    private static object? BuildTypeMethodsPayload(
        CodeNode node,
        CodeGraph? graph,
        GraphLoadStatus? loadStatus)
    {
        if (node.Kind != NodeKind.Type) return null;
        if (graph is null) return null;
        var summaries = MetricsEngine.GetTypeMethodSummaries(graph, node.Id, 10);
        if (summaries.Count == 0) return null;
        var isApprox = loadStatus?.Approximate == true;
        return summaries.Select(ms => new
        {
            name = ms.Name,
            cyclomaticComplexity = ms.CyclomaticComplexity,
            cognitiveComplexity = isApprox ? (int?)null : ms.CognitiveComplexity,
            lineCount = ms.LineCount,
            location = ms.Location?.ToShortString()
        }).ToList();
    }

    private static IReadOnlyList<IReadOnlyList<string>>? BuildLcom4ClustersPayload(
        CodeNode node,
        NodeMetrics? m,
        CodeGraph? graph)
    {
        if (node.Kind != NodeKind.Type) return null;
        if (graph is null) return null;
        if ((m?.Lcom4 ?? node.Lcom4) < 2) return null;
        var clusters = MetricsEngine.ComputeLcom4Clusters(graph, node.Id);
        if (clusters.Count == 0) return null;
        return clusters;
    }

    private static Dictionary<string, object?> BuildFullInspectionPayload(
        CodeNode node,
        SymbolInspectionReport report,
        NodeMetrics? m,
        GraphLoadStatus? loadStatus,
        bool isSynthetic,
        object? typeMethods,
        IReadOnlyList<IReadOnlyList<string>>? lcom4Clusters,
        List<object> outPaged,
        List<object> inPaged,
        int safeOutOffset,
        int safeInOffset,
        int safeMaxEdges,
        bool outTrunc,
        bool inTrunc) =>
        new(StringComparer.Ordinal)
        {
            ["id"] = node.Id,
            ["name"] = node.Name,
            ["kind"] = node.Kind,
            ["typeKind"] = node.TypeKind,
            ["project"] = node.ProjectName,
            ["namespace"] = node.Namespace,
            ["accessibility"] = node.Accessibility,
            ["isAbstract"] = node.IsAbstract ? true : null,
            ["isStatic"] = node.IsStatic ? true : null,
            [MetadataKeys.IsSynthetic] = isSynthetic ? true : null,
            ["location"] = node.Location?.ToShortString(),
            ["lineCount"] = node.LineCount,
            ["memberCount"] = node.MemberCount > 0 ? node.MemberCount : null,
            ["constructorParameterCount"] = node.ConstructorParameterCount > 0 ? node.ConstructorParameterCount : null,
            ["metrics"] = BuildMetricsPayload(m, node, loadStatus),
            ["methods"] = typeMethods,
            [MetadataKeys.Lcom4Clusters] = lcom4Clusters,
            ["outgoingCount"] = report.OutgoingDependencies.Count,
            ["incomingCount"] = report.IncomingDependents.Count,
            ["offset"] = PositiveNullable(safeOutOffset),
            ["incomingOffset"] = PositiveNullable(safeInOffset),
            ["outgoingDependencies"] = outPaged,
            ["incomingDependents"] = inPaged,
            ["outgoingTruncated"] = TrueOrNull(outTrunc),
            ["incomingTruncated"] = TrueOrNull(inTrunc),
            ["nextOffset"] = NextOffsetValue(outTrunc, safeOutOffset, safeMaxEdges),
            ["incomingNextOffset"] = NextOffsetValue(inTrunc, safeInOffset, safeMaxEdges),
            ["truncated"] = TrueOrNull(outTrunc || inTrunc),
            ["loadStatus"] = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus)
        };

    private static object? BuildMetricsPayload(NodeMetrics? m, CodeNode node, GraphLoadStatus? loadStatus)
    {
        if (m is null) return null;
        var isApprox = loadStatus?.Approximate == true;
        return new
        {
            afferentCoupling = m.AfferentCoupling,
            efferentCoupling = m.EfferentCoupling,
            instability = m.Instability,
            maxMethodComplexity = m.MaxMethodComplexity,
            totalCyclomaticComplexity = m.CyclomaticComplexity,
            maxMethodCognitive = isApprox ? (int?)null : m.MaxMethodCognitiveComplexity,
            totalCognitiveComplexity = isApprox ? (int?)null : m.CognitiveComplexity,
            lcom4 = node.Kind == NodeKind.Method ? (int?)null : m.Lcom4,
            customMetrics = m.CustomMetrics
        };
    }

    private static Dictionary<string, object?> BuildExplicitInspectionValues(
        CodeNode node,
        bool isSynthetic,
        int safeOutOffset,
        int safeInOffset,
        bool outTrunc,
        bool inTrunc,
        bool bothTruncated) =>
        new(StringComparer.Ordinal)
        {
            ["isAbstract"] = node.IsAbstract,
            ["isStatic"] = node.IsStatic,
            [MetadataKeys.IsSynthetic] = isSynthetic,
            ["memberCount"] = node.MemberCount,
            ["constructorParameterCount"] = node.ConstructorParameterCount,
            ["offset"] = safeOutOffset,
            ["incomingOffset"] = safeInOffset,
            ["outgoingTruncated"] = outTrunc,
            ["incomingTruncated"] = inTrunc,
            ["truncated"] = bothTruncated
        };

    private static Dictionary<string, object?> BuildProjectedInspectionFields(
        Dictionary<string, object?> full,
        HashSet<string> parsedFields,
        Dictionary<string, object?> explicitValues)
    {
        var projected = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = full["id"]
        };
        foreach (var kvp in full)
        {
            if (!parsedFields.Contains(kvp.Key)) continue;
            if (kvp.Value is not null)
            {
                projected[kvp.Key] = kvp.Value;
                continue;
            }
            if (explicitValues.TryGetValue(kvp.Key, out var explicitVal))
                projected[kvp.Key] = explicitVal;
        }
        return projected;
    }

    private static void ApplySelectedEdgeFields(
        Dictionary<string, object?> projected,
        HashSet<string> parsedFields,
        SymbolInspectionReport report,
        int safeOutOffset,
        int safeInOffset,
        int safeMaxEdges,
        bool outTrunc,
        bool inTrunc)
    {
        var wantsOut = parsedFields.Contains("outgoingDependencies");
        var wantsIn = parsedFields.Contains("incomingDependents");
        if (wantsOut)
            ApplyOutgoingSelection(projected, report.OutgoingDependencies.Count, safeOutOffset, safeMaxEdges, outTrunc);
        if (wantsIn)
            ApplyIncomingSelection(projected, report.IncomingDependents.Count, safeInOffset, safeMaxEdges, inTrunc);
        if (ShouldMarkTruncated(wantsOut, outTrunc, wantsIn, inTrunc))
            projected["truncated"] = true;
    }

    private static void ApplyOutgoingSelection(
        Dictionary<string, object?> projected,
        int outgoingCount,
        int safeOutOffset,
        int safeMaxEdges,
        bool outTrunc)
    {
        projected["outgoingCount"] = outgoingCount;
        if (safeOutOffset > 0) projected["offset"] = safeOutOffset;
        if (outTrunc)
        {
            projected["outgoingTruncated"] = true;
            projected["nextOffset"] = safeOutOffset + safeMaxEdges;
        }
    }

    private static void ApplyIncomingSelection(
        Dictionary<string, object?> projected,
        int incomingCount,
        int safeInOffset,
        int safeMaxEdges,
        bool inTrunc)
    {
        projected["incomingCount"] = incomingCount;
        if (safeInOffset > 0) projected["incomingOffset"] = safeInOffset;
        if (inTrunc)
        {
            projected["incomingTruncated"] = true;
            projected["incomingNextOffset"] = safeInOffset + safeMaxEdges;
        }
    }

    private static bool ShouldMarkTruncated(bool wantsOut, bool outTrunc, bool wantsIn, bool inTrunc) =>
        (wantsOut && outTrunc) || (wantsIn && inTrunc);

    private static bool? TrueOrNull(bool value) => value ? (bool?)true : null;

    private static int? PositiveNullable(int value) => value > 0 ? (int?)value : null;

    private static int? NextOffsetValue(bool truncated, int offset, int maxEdges) =>
        truncated ? (int?)(offset + maxEdges) : null;

    private static object ProjectImpactNode(ImpactNode n, HashSet<string>? fields)
    {
        if (fields is null)
        {
            return new
            {
                name = n.FullName,
                project = n.ProjectName,
                distance = n.Distance,
                category = string.Equals(n.Category, "consumer", StringComparison.Ordinal) ? null : n.Category,
                location = n.Location?.ToShortString()
            };
        }

        if (fields.Contains("all"))
        {
            return new
            {
                nodeId = n.NodeId,
                name = n.FullName,
                project = n.ProjectName,
                distance = n.Distance,
                category = string.Equals(n.Category, "consumer", StringComparison.Ordinal) ? null : n.Category,
                location = n.Location?.ToShortString()
            };
        }

        var d = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = n.FullName };
        if (fields.Contains("nodeId")) d["nodeId"] = n.NodeId;
        if (fields.Contains("project") || fields.Contains("projectName")) d["project"] = n.ProjectName;
        if (fields.Contains("distance")) d["distance"] = n.Distance;
        if (fields.Contains("category")) d["category"] = n.Category;
        if (fields.Contains("location") && n.Location is not null) d["location"] = n.Location.ToShortString();
        return d;
    }
}

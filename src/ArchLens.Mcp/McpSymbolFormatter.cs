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

        var outPaged = report.OutgoingDependencies.Skip(safeOutOffset).Take(safeMaxEdges)
            .Select(McpFormattingHelpers.FormatEdgeDto).ToList();
        var inPaged = report.IncomingDependents.Skip(safeInOffset).Take(safeMaxEdges)
            .Select(McpFormattingHelpers.FormatEdgeDto).ToList();
        var outTrunc = safeOutOffset + outPaged.Count < report.OutgoingDependencies.Count;
        var inTrunc = safeInOffset + inPaged.Count < report.IncomingDependents.Count;

        var isSynthetic = node.Metadata?.TryGetValue(MetadataKeys.IsSynthetic, out var syn) == true &&
                          syn.Equals("true", StringComparison.OrdinalIgnoreCase);

        object? typeMethods = null;
        IReadOnlyList<IReadOnlyList<string>>? lcom4Clusters = null;
        if (node.Kind == NodeKind.Type && graph is not null)
        {
            var summaries = MetricsEngine.GetTypeMethodSummaries(graph, node.Id, 10);
            if (summaries.Count > 0)
            {
                var isApprox = loadStatus?.Approximate == true;
                typeMethods = summaries.Select(ms => new
                {
                    name = ms.Name,
                    cyclomaticComplexity = ms.CyclomaticComplexity,
                    cognitiveComplexity = isApprox ? (int?)null : ms.CognitiveComplexity,
                    lineCount = ms.LineCount,
                    location = ms.Location?.ToShortString()
                }).ToList();
            }

            if ((m?.Lcom4 ?? node.Lcom4) >= 2)
            {
                var clusters = MetricsEngine.ComputeLcom4Clusters(graph, node.Id);
                if (clusters.Count > 0)
                {
                    lcom4Clusters = clusters;
                }
            }
        }

        var parsedFields = McpFormattingHelpers.ParseFields(fields);
        var full = new Dictionary<string, object?>(StringComparer.Ordinal)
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
            ["metrics"] = m is null ? null : new
            {
                afferentCoupling = m.AfferentCoupling,
                efferentCoupling = m.EfferentCoupling,
                instability = m.Instability,
                maxMethodComplexity = m.MaxMethodComplexity,
                totalCyclomaticComplexity = m.CyclomaticComplexity,
                maxMethodCognitive = loadStatus?.Approximate == true ? (int?)null : m.MaxMethodCognitiveComplexity,
                totalCognitiveComplexity = loadStatus?.Approximate == true ? (int?)null : m.CognitiveComplexity,
                lcom4 = node.Kind == NodeKind.Method ? (int?)null : m.Lcom4,
                customMetrics = m.CustomMetrics
            },
            ["methods"] = typeMethods,
            [MetadataKeys.Lcom4Clusters] = lcom4Clusters,
            ["outgoingCount"] = report.OutgoingDependencies.Count,
            ["incomingCount"] = report.IncomingDependents.Count,
            ["offset"] = safeOutOffset > 0 ? safeOutOffset : null,
            ["incomingOffset"] = safeInOffset > 0 ? safeInOffset : null,
            ["outgoingDependencies"] = outPaged,
            ["incomingDependents"] = inPaged,
            ["outgoingTruncated"] = outTrunc ? true : null,
            ["incomingTruncated"] = inTrunc ? true : null,
            ["nextOffset"] = outTrunc ? safeOutOffset + safeMaxEdges : null,
            ["incomingNextOffset"] = inTrunc ? safeInOffset + safeMaxEdges : null,
            ["truncated"] = (outTrunc || inTrunc) ? true : null,
            ["loadStatus"] = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus)
        };

        if (parsedFields is null || parsedFields.Contains("all"))
        {
            return McpFormattingHelpers.StripNulls(full);
        }

        var explicitValues = new Dictionary<string, object?>(StringComparer.Ordinal)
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
            ["truncated"] = outTrunc || inTrunc
        };
        var projected = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = node.Id
        };
        foreach (var kvp in full)
        {
            if (!parsedFields.Contains(kvp.Key)) continue;
            if (kvp.Value is not null) projected[kvp.Key] = kvp.Value;
            else if (explicitValues.TryGetValue(kvp.Key, out var explicitVal)) projected[kvp.Key] = explicitVal;
        }

        var wantsOut = parsedFields.Contains("outgoingDependencies");
        var wantsIn = parsedFields.Contains("incomingDependents");
        if (wantsOut)
        {
            projected["outgoingCount"] = report.OutgoingDependencies.Count;
            if (safeOutOffset > 0) projected["offset"] = safeOutOffset;
            if (outTrunc)
            {
                projected["outgoingTruncated"] = true;
                projected["nextOffset"] = safeOutOffset + safeMaxEdges;
            }
        }
        if (wantsIn)
        {
            projected["incomingCount"] = report.IncomingDependents.Count;
            if (safeInOffset > 0) projected["incomingOffset"] = safeInOffset;
            if (inTrunc)
            {
                projected["incomingTruncated"] = true;
                projected["incomingNextOffset"] = safeInOffset + safeMaxEdges;
            }
        }
        if ((wantsOut && outTrunc) || (wantsIn && inTrunc))
        {
            projected["truncated"] = true;
        }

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

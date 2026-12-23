using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static class McpOverviewFormatter
{
    public static object FormatOverview(
        SolutionOverviewReport report,
        bool summaryOnly,
        bool includePackages,
        bool includeFullDiagnostics)
    {
        var projects = summaryOnly
            ? null
            : report.Projects.Select(p => new
            {
                name = p.Name,
                filePath = p.FilePath,
                targetFramework = p.TargetFramework,
                projectReferences = p.ProjectReferences.Count > 0 ? p.ProjectReferences : null,
                packageReferences = includePackages && p.PackageReferences.Count > 0 ? p.PackageReferences : null,
                packageCount = !includePackages && p.PackageReferences.Count > 0 ? (int?)p.PackageReferences.Count : null,
                typeCount = p.TypeCount,
                documentCount = p.DocumentCount
            }).ToList();

        var summaryPackages = summaryOnly && includePackages
            ? report.Projects
                .SelectMany(p => p.PackageReferences)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : null;

        var diagnostics = (summaryOnly && !includeFullDiagnostics) || report.Diagnostics.Count == 0
            ? null
            : report.Diagnostics
                .Select(d => new
                {
                    severity = d.Severity,
                    source = d.Source,
                    message = includeFullDiagnostics ? d.Message : McpFormattingHelpers.SummarizeDiagnosticMessage(d.Message)
                })
                .Distinct()
                .ToList();

        return new
        {
            snapshotId = report.SnapshotId,
            targetPath = report.TargetPath,
            capturedAt = report.CapturedAt,
            loadStatus = report.LoadStatus,
            projectCount = report.ProjectCount,
            namespaceCount = report.NamespaceCount,
            typeCount = report.TypeCount,
            methodCount = report.MethodCount,
            methodsIncluded = report.MethodsIncluded,
            dependencyEdgeCount = report.DependencyEdgeCount,
            projectCycleCount = report.ProjectCycleCount,
            namespaceCycleCount = report.NamespaceCycleCount,
            namespaceCycleCountRaw = report.NamespaceCycleCountRaw,
            suppressedNamespaceCycles = report.SuppressedNamespaceCycles is { Count: > 0 } ? report.SuppressedNamespaceCycles : null,
            projects,
            packages = summaryPackages,
            topNamespaces = summaryOnly ? null : report.TopNamespaces,
            returnedNamespaceCount = summaryOnly ? (int?)null : report.TopNamespaces.Count,
            topNamespacesTruncated = summaryOnly ? (bool?)null : report.TopNamespacesTruncated,
            diagnosticCount = report.Diagnostics.Count > 0 ? (int?)report.Diagnostics.Count : null,
            diagnostics
        };
    }

    public static object FormatDependencyGraph(
        DependencyGraphReport report,
        string format,
        bool includeCycles,
        GraphLoadStatus? loadStatus,
        int? requestedMaxEdges = null)
    {
        var normalizedFormat = string.IsNullOrWhiteSpace(format) ? "compact" : format.Trim().ToLowerInvariant();
        var nodeIndex = new Dictionary<string, int>(report.Nodes.Count, StringComparer.Ordinal);
        for (var i = 0; i < report.Nodes.Count; i++)
        {
            nodeIndex[report.Nodes[i]] = i;
        }

        object? edgesPayload = normalizedFormat switch
        {
            "names" => null,
            "full" or "objects" => report.Edges,
            _ => report.Edges
                .Where(e => nodeIndex.ContainsKey(e.From) && nodeIndex.ContainsKey(e.To))
                .Select(e => new[] { nodeIndex[e.From], nodeIndex[e.To] })
                .ToList()
        };

        var edgeFormat = normalizedFormat switch
        {
            "names" => null,
            "full" or "objects" => "objects",
            _ => "nodeIndexPairs"
        };

        var totalCycles = report.TotalCycleCount ?? report.Cycles.Count;
        var cyclesTruncated = includeCycles && totalCycles > report.Cycles.Count;
        var isNamesOnly = normalizedFormat == "names";
        var effectiveTruncated = isNamesOnly
            ? (report.Truncated && !(report.EdgesTruncated == true && report.ReturnedNodeCount == report.TotalNodesInScope)) || cyclesTruncated
            : report.Truncated || cyclesTruncated;
        var suppressedByZeroBudget = requestedMaxEdges == 0;
        var noteParts = new List<string>();
        if (!isNamesOnly && !suppressedByZeroBudget && report.Edges.Count == 0 && (report.TotalEdgeCount ?? 0) > 0)
        {
            noteParts.Add($"0 edges connect nodes strictly within the returned {report.ReturnedNodeCount}-node window (totalEdgeCount={report.TotalEdgeCount} in full scope); increase maxNodes or narrow 'filter' to see edges.");
        }
        if (includeCycles && report.Cycles.Count > 0 && report.ReturnedNodeCount < report.TotalNodesInScope &&
            report.Cycles.Any(c => c.Nodes.Any(n => !nodeIndex.ContainsKey(n))))
        {
            noteParts.Add($"Some returned cycles include nodes outside the truncated {report.ReturnedNodeCount}-node window (totalNodesInScope={report.TotalNodesInScope}); increase maxNodes to list all cycle members in 'nodes'.");
        }
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            noteParts.Add(report.Note);
        }

        return new
        {
            scope = report.Scope,
            format = normalizedFormat is "names" or "full" or "objects" ? normalizedFormat : "compact",
            edgeFormat,
            totalNodesInScope = report.TotalNodesInScope,
            totalNodesBeforeFilter = report.TotalNodesBeforeFilter,
            returnedNodeCount = report.ReturnedNodeCount,
            totalEdgeCount = isNamesOnly ? (int?)null : (report.TotalEdgeCount ?? report.Edges.Count),
            returnedEdgeCount = isNamesOnly ? (int?)null : (report.ReturnedEdgeCount ?? report.Edges.Count),
            edgesTruncated = !isNamesOnly && report.EdgesTruncated == true ? (bool?)true : null,
            totalCycleCount = totalCycles,
            cyclesTruncated = cyclesTruncated ? (bool?)true : null,
            suppressedCycles = report.SuppressedCycles is { Count: > 0 } ? report.SuppressedCycles : null,
            truncated = effectiveTruncated,
            note = noteParts.Count > 0 ? string.Join(" ", noteParts) : null,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            cycles = includeCycles ? report.Cycles : null,
            nodes = report.Nodes,
            edges = edgesPayload
        };
    }

    public static object FormatSuggestedConfig(
        SuggestedConfigResult suggested,
        GraphLoadStatus? loadStatus = null) =>
        new
        {
            rootNamespace = suggested.RootNamespace,
            recommendedPreset = suggested.RecommendedPreset,
            layers = suggested.Layers,
            excludePatterns = suggested.ExcludePatterns,
            thresholds = new
            {
                cognitiveComplexity = suggested.SuggestedCognitiveThreshold,
                lcom4 = suggested.SuggestedLcom4Threshold,
                constructorParams = suggested.SuggestedConstructorParamsThreshold
            },
            yaml = suggested.Yaml,
            rationale = suggested.Rationale,
            notes = suggested.Notes is { Count: > 0 } ? suggested.Notes : null,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus)
        };
}

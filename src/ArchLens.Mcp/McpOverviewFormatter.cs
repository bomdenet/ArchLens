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
        var projects = BuildOverviewProjects(report, summaryOnly, includePackages);
        var summaryPackages = BuildSummaryPackages(report, summaryOnly, includePackages);
        var diagnostics = BuildOverviewDiagnostics(report, summaryOnly, includeFullDiagnostics);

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
        var normalizedFormat = NormalizeGraphFormat(format);
        var nodeIndex = BuildNodeIndex(report.Nodes);
        var edgesPayload = BuildGraphEdgesPayload(report, normalizedFormat, nodeIndex);
        var edgeFormat = GetEdgeFormat(normalizedFormat);
        var totalCycles = report.TotalCycleCount ?? report.Cycles.Count;
        var cyclesTruncated = AreCyclesTruncated(report, includeCycles, totalCycles);
        var effectiveTruncated = IsGraphTruncated(report, normalizedFormat, cyclesTruncated);
        var note = BuildGraphNotes(report, normalizedFormat, includeCycles, nodeIndex, requestedMaxEdges);

        return new
        {
            scope = report.Scope,
            format = FormatGraphFormat(normalizedFormat),
            edgeFormat,
            totalNodesInScope = report.TotalNodesInScope,
            totalNodesBeforeFilter = report.TotalNodesBeforeFilter,
            returnedNodeCount = report.ReturnedNodeCount,
            totalEdgeCount = GetTotalEdgeCount(report, normalizedFormat),
            returnedEdgeCount = GetReturnedEdgeCount(report, normalizedFormat),
            edgesTruncated = GetEdgesTruncated(report, normalizedFormat),
            totalCycleCount = totalCycles,
            cyclesTruncated = TrueOrNull(cyclesTruncated),
            suppressedCycles = SelectSuppressedCycles(report),
            truncated = effectiveTruncated,
            note,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            cycles = SelectCycles(report, includeCycles),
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

    private static List<object>? BuildOverviewProjects(
        SolutionOverviewReport report,
        bool summaryOnly,
        bool includePackages)
    {
        if (summaryOnly) return null;
        return report.Projects.Select(p => ProjectOverviewItem(p, includePackages)).ToList();
    }

    private static object ProjectOverviewItem(ProjectInfo p, bool includePackages) =>
        new
        {
            name = p.Name,
            filePath = p.FilePath,
            targetFramework = p.TargetFramework,
            projectReferences = p.ProjectReferences.Count > 0 ? p.ProjectReferences : null,
            packageReferences = includePackages && p.PackageReferences.Count > 0 ? p.PackageReferences : null,
            packageCount = !includePackages && p.PackageReferences.Count > 0 ? (int?)p.PackageReferences.Count : null,
            typeCount = p.TypeCount,
            documentCount = p.DocumentCount
        };

    private static List<string>? BuildSummaryPackages(
        SolutionOverviewReport report,
        bool summaryOnly,
        bool includePackages)
    {
        if (!summaryOnly) return null;
        if (!includePackages) return null;
        return report.Projects
            .SelectMany(p => p.PackageReferences)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<object>? BuildOverviewDiagnostics(
        SolutionOverviewReport report,
        bool summaryOnly,
        bool includeFullDiagnostics)
    {
        if (summaryOnly && !includeFullDiagnostics) return null;
        if (report.Diagnostics.Count == 0) return null;
        return report.Diagnostics
            .Select(d => new
            {
                severity = d.Severity,
                source = d.Source,
                message = includeFullDiagnostics ? d.Message : McpFormattingHelpers.SummarizeDiagnosticMessage(d.Message)
            })
            .Distinct()
            .Cast<object>()
            .ToList();
    }

    private static string NormalizeGraphFormat(string? format) =>
        string.IsNullOrWhiteSpace(format) ? "compact" : format.Trim().ToLowerInvariant();

    private static Dictionary<string, int> BuildNodeIndex(IReadOnlyList<string> nodes)
    {
        var nodeIndex = new Dictionary<string, int>(nodes.Count, StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            nodeIndex[nodes[i]] = i;
        }
        return nodeIndex;
    }

    private static object? BuildGraphEdgesPayload(
        DependencyGraphReport report,
        string normalizedFormat,
        Dictionary<string, int> nodeIndex)
    {
        switch (normalizedFormat)
        {
            case "names":
                return null;
            case "full" or "objects":
                return report.Edges;
            default:
                return report.Edges
                    .Where(e => nodeIndex.ContainsKey(e.From) && nodeIndex.ContainsKey(e.To))
                    .Select(e => new[] { nodeIndex[e.From], nodeIndex[e.To] })
                    .ToList();
        }
    }

    private static string? GetEdgeFormat(string normalizedFormat)
    {
        if (normalizedFormat is "names") return null;
        if (normalizedFormat is "full" or "objects") return "objects";
        return "nodeIndexPairs";
    }

    private static string FormatGraphFormat(string normalizedFormat)
    {
        if (normalizedFormat is "names" or "full" or "objects") return normalizedFormat;
        return "compact";
    }

    private static bool AreCyclesTruncated(DependencyGraphReport report, bool includeCycles, int totalCycles) =>
        includeCycles && totalCycles > report.Cycles.Count;

    private static bool IsGraphTruncated(
        DependencyGraphReport report,
        string normalizedFormat,
        bool cyclesTruncated)
    {
        if (normalizedFormat != "names")
        {
            return report.Truncated || cyclesTruncated;
        }
        if (cyclesTruncated) return true;
        if (!report.Truncated) return false;
        if (report.EdgesTruncated == true && report.ReturnedNodeCount == report.TotalNodesInScope) return false;
        return true;
    }

    private static string? BuildGraphNotes(
        DependencyGraphReport report,
        string normalizedFormat,
        bool includeCycles,
        Dictionary<string, int> nodeIndex,
        int? requestedMaxEdges)
    {
        var noteParts = new List<string>();
        if (ShouldAddZeroEdgesNote(report, normalizedFormat, requestedMaxEdges))
        {
            noteParts.Add($"0 edges connect nodes strictly within the returned {report.ReturnedNodeCount}-node window (totalEdgeCount={report.TotalEdgeCount} in full scope); increase maxNodes or narrow 'filter' to see edges.");
        }
        if (ShouldAddOutsideCycleNote(report, includeCycles, nodeIndex))
        {
            noteParts.Add($"Some returned cycles include nodes outside the truncated {report.ReturnedNodeCount}-node window (totalNodesInScope={report.TotalNodesInScope}); increase maxNodes to list all cycle members in 'nodes'.");
        }
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            noteParts.Add(report.Note);
        }
        return noteParts.Count > 0 ? string.Join(" ", noteParts) : null;
    }

    private static bool ShouldAddZeroEdgesNote(
        DependencyGraphReport report,
        string normalizedFormat,
        int? requestedMaxEdges)
    {
        if (normalizedFormat == "names") return false;
        if (requestedMaxEdges == 0) return false;
        if (report.Edges.Count != 0) return false;
        return (report.TotalEdgeCount ?? 0) > 0;
    }

    private static bool ShouldAddOutsideCycleNote(
        DependencyGraphReport report,
        bool includeCycles,
        Dictionary<string, int> nodeIndex)
    {
        if (!includeCycles) return false;
        if (report.Cycles.Count == 0) return false;
        if (report.ReturnedNodeCount >= report.TotalNodesInScope) return false;
        return report.Cycles.Any(c => c.Nodes.Any(n => !nodeIndex.ContainsKey(n)));
    }

    private static int? GetTotalEdgeCount(DependencyGraphReport report, string normalizedFormat)
    {
        if (normalizedFormat == "names") return null;
        return report.TotalEdgeCount ?? report.Edges.Count;
    }

    private static int? GetReturnedEdgeCount(DependencyGraphReport report, string normalizedFormat)
    {
        if (normalizedFormat == "names") return null;
        return report.ReturnedEdgeCount ?? report.Edges.Count;
    }

    private static bool? GetEdgesTruncated(DependencyGraphReport report, string normalizedFormat)
    {
        if (normalizedFormat == "names") return null;
        return report.EdgesTruncated == true ? (bool?)true : null;
    }

    private static bool? TrueOrNull(bool value) => value ? (bool?)true : null;

    private static IReadOnlyDictionary<string, int>? SelectSuppressedCycles(DependencyGraphReport report) =>
        report.SuppressedCycles is { Count: > 0 } ? report.SuppressedCycles : null;

    private static IReadOnlyList<CycleInfo>? SelectCycles(DependencyGraphReport report, bool includeCycles) =>
        includeCycles ? report.Cycles : null;
}

using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ModelContextProtocol.Protocol;

namespace ArchLens.Mcp;

/// <summary>
/// Thin facade delegating MCP report formatting and structured error envelopes to focused formatters.
/// </summary>
internal static class McpResponseFormatter
{
    public static JsonSerializerOptions JsonOptions => McpFormattingHelpers.JsonOptions;

    public static CallToolResult Ok<T>(T payload) => McpErrorFormatter.Ok(payload);

    public static CallToolResult OkRaw(string text) => McpErrorFormatter.OkRaw(text);

    public static CallToolResult Error(string code, string message, string? path = null, string? hint = null) =>
        McpErrorFormatter.Error(code, message, path, hint);

    public static CallToolResult ErrorWithCandidates(
        string code,
        string message,
        IReadOnlyList<string> candidates,
        string? path = null,
        string? hint = null) =>
        McpErrorFormatter.ErrorWithCandidates(code, message, candidates, path, hint);

    public static CallToolResult FromException(Exception ex, string? path = null) =>
        McpErrorFormatter.FromException(ex, path);

    public static string CleanExceptionMessage(Exception ex) =>
        McpErrorFormatter.CleanExceptionMessage(ex);

    public static object FormatOverview(
        SolutionOverviewReport report,
        bool summaryOnly,
        bool includePackages,
        bool includeFullDiagnostics) =>
        McpOverviewFormatter.FormatOverview(report, summaryOnly, includePackages, includeFullDiagnostics);

    public static object FormatDependencyGraph(
        DependencyGraphReport report,
        string format,
        bool includeCycles,
        GraphLoadStatus? loadStatus,
        int? requestedMaxEdges = null) =>
        McpOverviewFormatter.FormatDependencyGraph(report, format, includeCycles, loadStatus, requestedMaxEdges);

    public static object FormatSuggestedConfig(
        SuggestedConfigResult suggested,
        GraphLoadStatus? loadStatus = null) =>
        McpOverviewFormatter.FormatSuggestedConfig(suggested, loadStatus);

    public static object FormatHotspots(
        CodeGraph graph,
        HotspotsReport report,
        int offset,
        int topN,
        string? fields,
        bool summaryOnly) =>
        McpHotspotsFormatter.FormatHotspots(graph, report, offset, topN, fields, summaryOnly);

    public static object FormatDiAnalysis(
        DiAnalysisReport report,
        GraphLoadStatus? loadStatus,
        bool includeRegistrations,
        bool summaryOnly,
        int offset,
        int limit,
        string? lifetime = null,
        string? project = null,
        string? serviceType = null,
        bool onlyCaptive = false,
        bool onlyUnregistered = false,
        CodeGraph? graph = null) =>
        McpDiAndDeadCodeFormatter.FormatDiAnalysis(
            report, loadStatus, includeRegistrations, summaryOnly, offset, limit,
            lifetime, project, serviceType, onlyCaptive, onlyUnregistered, graph);

    public static object FormatDeadCode(
        DeadCodeReport report,
        GraphLoadStatus? loadStatus,
        int offset,
        int limit,
        bool summaryOnly,
        bool includeTestOnly = false) =>
        McpDiAndDeadCodeFormatter.FormatDeadCode(report, loadStatus, offset, limit, summaryOnly, includeTestOnly);

    public static object FormatCheckRules(
        string rulesSource,
        IReadOnlyList<string> loadedPlugins,
        IReadOnlyList<string> pluginDiagnostics,
        RuleCheckReport report,
        GraphLoadStatus? loadStatus,
        int offset,
        int maxViolations,
        bool summaryOnly,
        string? snapshotId = null,
        DateTimeOffset? capturedAt = null,
        string? note = null) =>
        McpRulesAndDiffFormatter.FormatCheckRules(
            rulesSource, loadedPlugins, pluginDiagnostics, report, loadStatus,
            offset, maxViolations, summaryOnly, snapshotId, capturedAt, note);

    public static object FormatDiff(
        string rulesSource,
        string baselineSource,
        bool identicalSnapshot,
        IReadOnlyList<string> pluginDiagnostics,
        SnapshotDiffResult diff,
        GraphLoadStatus? loadStatus = null,
        string? scopeWarning = null,
        int offset = 0,
        int maxViolations = 50,
        bool summaryOnly = false) =>
        McpRulesAndDiffFormatter.FormatDiff(
            rulesSource, baselineSource, identicalSnapshot, pluginDiagnostics, diff,
            loadStatus, scopeWarning, offset, maxViolations, summaryOnly);

    public static object FormatAnalyzerDiagnostics(
        AnalyzerDiagnosticsReport report,
        GraphLoadStatus? loadStatus,
        int offset,
        int maxItems,
        bool summaryOnly,
        string? snapshotId = null,
        DateTimeOffset? capturedAt = null) =>
        McpRulesAndDiffFormatter.FormatAnalyzerDiagnostics(
            report, loadStatus, offset, maxItems, summaryOnly, snapshotId, capturedAt);

    public static object FormatSymbolInspection(
        SymbolInspectionReport report,
        GraphLoadStatus? loadStatus,
        string? fields,
        int maxEdges,
        int offset,
        int? incomingOffset = null,
        CodeGraph? graph = null) =>
        McpSymbolFormatter.FormatSymbolInspection(report, loadStatus, fields, maxEdges, offset, incomingOffset, graph);

    public static object FormatImpact(
        ImpactAnalysisResult result,
        GraphLoadStatus? loadStatus,
        int offset,
        int maxItems,
        bool summaryOnly,
        string? fields,
        bool autoSummarized = false) =>
        McpSymbolFormatter.FormatImpact(result, loadStatus, offset, maxItems, summaryOnly, fields, autoSummarized);

    internal static string CompactMethodDisplayName(string fullName) =>
        McpFormattingHelpers.CompactMethodDisplayName(fullName);

    public static void ValidateHotspotFields(string? fields, IEnumerable<string>? customMetricNames = null) =>
        McpHotspotsFormatter.ValidateHotspotFields(fields, customMetricNames);

    public static void ValidateInspectSymbolFields(string? fields) =>
        McpSymbolFormatter.ValidateInspectSymbolFields(fields);

    public static void ValidateImpactFields(string? fields) =>
        McpSymbolFormatter.ValidateImpactFields(fields);

    internal static bool ShouldIncludeLoadStatus(GraphLoadStatus? status) =>
        McpFormattingHelpers.ShouldIncludeLoadStatus(status);

    internal static object? FormatCompactLoadStatus(GraphLoadStatus? status) =>
        McpFormattingHelpers.FormatCompactLoadStatus(status);
}

using System.Globalization;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Application;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class HotspotsCommand
{
    public static int Run(CliContext ctx, ArchitectureSnapshot snapshot, LoadedPlugins plugins)
    {
        var req = ctx.Request;
        var (sortBy, report) = ComputeReport(ctx, snapshot.Graph, req.Options, plugins);

        if (req.JsonOutput)
        {
            var payload = BuildJsonPayload(snapshot.Graph, sortBy, report, includeLoadStatus: true);
            ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, snapshot.Graph, sortBy, report), req.OutputFile);
        }
        return 0;
    }

    public static object ExecuteForBatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        Dictionary<string, string> subOpts)
    {
        var (sortBy, report) = ComputeReport(ctx, snapshot.Graph, subOpts, plugins);
        return BuildJsonPayload(snapshot.Graph, sortBy, report, includeLoadStatus: false);
    }

    private static (string SortBy, HotspotsReport Report) ComputeReport(
        CliContext ctx,
        CodeGraph graph,
        Dictionary<string, string> options,
        LoadedPlugins plugins)
    {
        var sortBy = options.GetValueOrDefault("by", "complexity").Trim();
        var scope = options.GetValueOrDefault("scope", "type").Trim().ToLowerInvariant() switch
        {
            "namespace" => NodeKind.Namespace,
            "method" => NodeKind.Method,
            _ => NodeKind.Type
        };
        var filter = options.GetValueOrDefault("filter");
        var top = int.TryParse(options.GetValueOrDefault("top"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 15;
        var gitDays = ParseOptionalInt(options.GetValueOrDefault("git-days"));
        var coverageFile = options.GetValueOrDefault("coverage");
        var (signals, signalWarning) = HotspotSignalLoader
            .LoadAsync(graph.RootPath, sortBy, gitDays, coverageFile)
            .GetAwaiter()
            .GetResult();
        var report = ctx.Analyzer.GetHotspots(graph, sortBy, filter, scope, top, plugins.MetricCalculators, signals);
        if (!string.IsNullOrWhiteSpace(signalWarning))
        {
            report = report with { Note = CombineNotes(report.Note, signalWarning) };
        }
        return (sortBy, report);
    }

    private static int? ParseOptionalInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= 1)
        {
            return value;
        }
        throw new ArgumentException($"Invalid value '{raw}' for '--git-days'. Expected a positive integer.");
    }

    private static string CombineNotes(string? existing, string warning) =>
        string.IsNullOrWhiteSpace(existing) ? warning : $"{existing} {warning}";

    private static object BuildJsonPayload(CodeGraph graph, string sortBy, HotspotsReport report, bool includeLoadStatus)
    {
        var isGodClassSort = sortBy.Trim().ToLowerInvariant() is "god_class" or "godclass";
        var isApprox = graph.LoadStatus?.Approximate == true;
        var isMethodScope = report.Scope == NodeKind.Method;
        var loadStatus = includeLoadStatus && graph.LoadStatus is { } ls && (ls.Degraded || ls.Approximate) ? ls : null;

        if (!isGodClassSort && !isApprox && !isMethodScope && !includeLoadStatus)
        {
            return report;
        }

        object itemsPayload = BuildItemsPayload(report, isGodClassSort, isApprox, isMethodScope);

        return new
        {
            report.Scope,
            report.SortBy,
            report.TotalEvaluated,
            matchedCount = report.MatchedCount,
            note = report.Note,
            loadStatus,
            items = itemsPayload
        };
    }

    private static object BuildItemsPayload(HotspotsReport report, bool isGodClassSort, bool isApprox, bool isMethodScope)
    {
        if (!isGodClassSort && !isApprox && !isMethodScope)
        {
            return report.Items;
        }

        return report.Items.Select(item => new
        {
            item.NodeId,
            Name = item.Kind == NodeKind.Method ? CliFormatting.CompactMethodSignature(item.Name) : item.Name,
            item.Kind,
            item.AfferentCoupling,
            item.EfferentCoupling,
            item.Instability,
            item.Abstractness,
            item.DistanceFromMainSequence,
            item.CyclomaticComplexity,
            item.MaxMethodComplexity,
            item.LineCount,
            item.ConstructorParameterCount,
            item.Location,
            cognitiveComplexity = isApprox ? (int?)null : item.CognitiveComplexity,
            maxMethodCognitiveComplexity = isApprox ? (int?)null : item.MaxMethodCognitiveComplexity,
            item.Lcom4,
            item.CustomMetrics,
            item.PeakComplexityMethodName,
            item.PeakCognitiveMethodName,
            godClassScore = isGodClassSort ? (double?)ArchitectureAnalyzerService.ComputeGodClassScore(item) : null,
            item.GitCommits,
            item.GitChurnLines,
            item.CoverageRate,
            item.HotspotScore
        }).ToList();
    }

    private static void RenderText(TextWriter w, CodeGraph graph, string sortBy, HotspotsReport report)
    {
        w.WriteLine($"Top {report.Items.Count} Hotspots (scope={report.Scope}, sortBy={report.SortBy}):");
        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            w.WriteLine($"Note: {report.Note}");
        }

        var sortKey = sortBy.Trim().ToLowerInvariant();
        var isApprox = graph.LoadStatus?.Approximate == true;
        var duplicateTypeNames = report.Scope == NodeKind.Type
            ? CliFormatting.FindDuplicateTypeFullNames(graph)
            : null;

        foreach (var item in report.Items)
        {
            var displayName = report.Scope switch
            {
                NodeKind.Method => CliFormatting.CompactMethodSignature(item.Name),
                NodeKind.Type => CliFormatting.DisambiguateTypeName(graph, duplicateTypeNames!, item.NodeId, item.Name),
                _ => item.Name
            };

            w.WriteLine(FormatHotspotLine(displayName, item, report.Scope, sortKey, isApprox));
        }
    }

    private static string FormatHotspotLine(
        string displayName,
        NodeMetrics item,
        NodeKind scope,
        string sortKey,
        bool isApprox)
    {
        var loc = item.Location is not null ? $" ({item.Location.ToShortString()})" : string.Empty;
        var extraMetricPart = sortKey switch
        {
            "total_complexity" or "total_cyclomatic" => $"totalCC={item.CyclomaticComplexity}, ",
            "total_cognitive" => $"totalCog={item.CognitiveComplexity}, ",
            "distance" when item.DistanceFromMainSequence.HasValue =>
                $"D={item.DistanceFromMainSequence.Value.ToString("0.00", CultureInfo.InvariantCulture)}, A={(item.Abstractness ?? 0).ToString("0.00", CultureInfo.InvariantCulture)}, ",
            "god_class" or "godclass" =>
                $"godScore={ArchitectureAnalyzerService.ComputeGodClassScore(item).ToString("0.00", CultureInfo.InvariantCulture)}, totalCC={item.CyclomaticComplexity}, ",
            _ => string.Empty
        };

        var customPart = item.CustomMetrics is { Count: > 0 }
            ? $", {string.Join(", ", item.CustomMetrics.Select(kv => $"{kv.Key}={kv.Value.ToString("0.##", CultureInfo.InvariantCulture)}"))}"
            : string.Empty;

        var maxCogPart = isApprox
            ? string.Empty
            : $", maxCog={item.MaxMethodCognitiveComplexity}";
        var signalPart = FormatSignalSuffix(item);

        if (scope == NodeKind.Method)
        {
            var cogLabel = isApprox ? string.Empty : $", Cog={item.CognitiveComplexity}";
            return $"  - {displayName}: {extraMetricPart}CC={item.CyclomaticComplexity}{cogLabel}, Ce={item.EfferentCoupling}, Ca={item.AfferentCoupling}, I={item.Instability.ToString("0.00", CultureInfo.InvariantCulture)}, LOC={item.LineCount}{customPart}{signalPart}{loc}";
        }

        var peakPart = FormatPeakMethodSuffix(item, sortKey, isApprox);
        return $"  - {displayName}: {extraMetricPart}maxCC={item.MaxMethodComplexity}{maxCogPart}, LCOM4={item.Lcom4}, Ce={item.EfferentCoupling}, Ca={item.AfferentCoupling}, I={item.Instability.ToString("0.00", CultureInfo.InvariantCulture)}, LOC={item.LineCount}, ctor={item.ConstructorParameterCount}{peakPart}{customPart}{signalPart}{loc}";
    }

    private static string FormatSignalSuffix(NodeMetrics item)
    {
        var parts = new List<string>(4);
        if (item.HotspotScore.HasValue)
        {
            parts.Add($"risk={item.HotspotScore.Value.ToString("0.00", CultureInfo.InvariantCulture)}");
        }
        if (item.GitCommits.HasValue)
        {
            parts.Add($"commits={item.GitCommits.Value}");
        }
        if (item.GitChurnLines.HasValue)
        {
            parts.Add($"churn={item.GitChurnLines.Value}");
        }
        if (item.CoverageRate.HasValue)
        {
            parts.Add($"cov={(item.CoverageRate.Value * 100.0).ToString("0.0", CultureInfo.InvariantCulture)}%");
        }
        return parts.Count > 0 ? $", {string.Join(", ", parts)}" : string.Empty;
    }

    private static string FormatPeakMethodSuffix(NodeMetrics item, string sortKey, bool isApprox)
    {
        if (item.Kind != NodeKind.Type) return string.Empty;

        var parts = new List<string>(2);
        if (!isApprox && !string.IsNullOrWhiteSpace(item.PeakCognitiveMethodName) &&
            (sortKey is "cognitive" or "cognitive_complexity" or "total_cognitive" ||
             !string.Equals(item.PeakCognitiveMethodName, item.PeakComplexityMethodName, StringComparison.Ordinal)))
        {
            parts.Add($"peakCog={item.PeakCognitiveMethodName}");
        }
        if (!string.IsNullOrWhiteSpace(item.PeakComplexityMethodName))
        {
            parts.Add($"peakCC={item.PeakComplexityMethodName}");
        }
        return parts.Count > 0 ? $", {string.Join(", ", parts)}" : string.Empty;
    }
}

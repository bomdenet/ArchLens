using System.Globalization;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class GraphCommand
{
    public static int RunGraph(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;
        var report = BuildGraphReport(ctx, snapshot.Graph, req.Options);

        if (req.JsonOutput)
        {
            object payload = snapshot.Graph.LoadStatus is { } grLs && (grLs.Degraded || grLs.Approximate)
                ? new
                {
                    report.Scope,
                    report.TotalNodesInScope,
                    report.ReturnedNodeCount,
                    report.Truncated,
                    report.TotalEdgeCount,
                    report.ReturnedEdgeCount,
                    report.EdgesTruncated,
                    report.TotalCycleCount,
                    report.SuppressedCycles,
                    loadStatus = grLs,
                    report.Cycles,
                    report.Nodes,
                    report.Edges
                }
                : report;
            ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderGraphText(w, snapshot.Graph, report), req.OutputFile);
        }
        return 0;
    }

    public static object ExecuteForBatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        Dictionary<string, string> subOpts) =>
        BuildGraphReport(ctx, snapshot.Graph, subOpts);

    public static int RunExport(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;
        var diagramFormat = req.Options.GetValueOrDefault("format", "mermaid").Trim();
        var scope = ParseScope(req.Options.GetValueOrDefault("scope", "namespace"));
        var filter = req.Options.GetValueOrDefault("filter");
        var maxNodes = int.TryParse(req.Options.GetValueOrDefault("max-nodes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 60;
        var diagram = GraphVisualizer.Export(snapshot.Graph, diagramFormat, scope, filter, maxNodes);
        var defaultExt = diagramFormat.ToLowerInvariant() switch
        {
            "dot" => "archlens.dot",
            "structurizr" => "archlens.dsl",
            _ => "archlens.mmd"
        };
        var outPath = string.IsNullOrWhiteSpace(req.OutputFile)
            ? null
            : CliContext.ResolveOutputFilePath(req.OutputFile, defaultExt);
        ctx.WriteOutput(diagram, outPath);
        return 0;
    }

    private static DependencyGraphReport BuildGraphReport(
        CliContext ctx,
        CodeGraph graph,
        Dictionary<string, string> options)
    {
        var scope = ParseScope(options.GetValueOrDefault("scope", "namespace"));
        var filter = options.GetValueOrDefault("filter");
        var maxNodes = int.TryParse(options.GetValueOrDefault("max-nodes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 60;
        return ctx.Analyzer.GetDependencyGraph(graph, scope, filter, maxNodes);
    }

    private static NodeKind ParseScope(string raw) =>
        raw.Trim().ToLowerInvariant() switch
        {
            "project" => NodeKind.Project,
            "type" => NodeKind.Type,
            "method" => NodeKind.Method,
            _ => NodeKind.Namespace
        };

    private static void RenderGraphText(TextWriter w, CodeGraph graph, DependencyGraphReport report)
    {
        var edgesPart = report.EdgesTruncated == true || (report.TotalEdgeCount.HasValue && report.ReturnedEdgeCount < report.TotalEdgeCount.Value)
            ? $"{report.ReturnedEdgeCount ?? report.Edges.Count}/{report.TotalEdgeCount ?? report.Edges.Count} edges (truncated)"
            : $"{report.Edges.Count} edges";
        var totalCycles = report.TotalCycleCount ?? report.Cycles.Count;
        var cyclesPart = totalCycles > report.Cycles.Count
            ? $"{report.Cycles.Count}/{totalCycles} cycles (truncated)"
            : $"{report.Cycles.Count} cycles";

        w.WriteLine($"Dependency Graph ({report.Scope}): {report.ReturnedNodeCount}/{report.TotalNodesInScope} nodes, {edgesPart}, {cyclesPart}");
        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);

        if (report.SuppressedCycles is { Count: > 0 })
        {
            var parts = report.SuppressedCycles
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => $"{kv.Key}={kv.Value}");
            w.WriteLine($"Hidden cycles (suppressed by default): {string.Join(", ", parts)}");
        }

        if (report.Cycles.Count > 0)
        {
            w.WriteLine("\nCycles:");
            foreach (var c in report.Cycles)
            {
                var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                if (c.Nodes.Count > 2)
                {
                    w.WriteLine($"  ! ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display} [SCC: {string.Join(", ", c.Nodes)}]");
                }
                else
                {
                    w.WriteLine($"  ! {display}");
                }
            }
            if (totalCycles > report.Cycles.Count)
            {
                w.WriteLine($"  ... ({totalCycles - report.Cycles.Count} more cycle(s) truncated; showing {report.Cycles.Count} of {totalCycles})");
            }
        }

        w.WriteLine("\nEdges:");
        foreach (var e in report.Edges)
        {
            w.WriteLine($"  {e.From} -> {e.To}");
        }
    }
}

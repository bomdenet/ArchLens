using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class OverviewCommand
{
    public static int Run(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;
        var report = ctx.Analyzer.GetOverview(snapshot);
        if (req.JsonOutput)
        {
            var payload = BuildJsonPayload(report, req.SummaryOnly);
            ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, report, req.SummaryOnly), req.OutputFile);
        }
        return 0;
    }

    public static object ExecuteForBatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        Dictionary<string, string> subOpts)
    {
        var ov = ctx.Analyzer.GetOverview(snapshot);
        if (!subOpts.ContainsKey("include-methods") &&
            !ctx.Request.Options.ContainsKey("include-methods") &&
            ov.MethodsIncluded)
        {
            var nonMethodNodeIds = snapshot.Graph.Nodes
                .Where(n => n.Kind != NodeKind.Method)
                .Select(n => n.Id)
                .ToHashSet(StringComparer.Ordinal);
            var nonMethodEdgeCount = snapshot.Graph.Edges.Count(e =>
                nonMethodNodeIds.Contains(e.FromId) && nonMethodNodeIds.Contains(e.ToId));
            ov = ov with
            {
                MethodCount = null,
                MethodsIncluded = false,
                DependencyEdgeCount = nonMethodEdgeCount
            };
        }

        return BuildJsonPayload(ov, subOpts.ContainsKey("summary-only"));
    }

    private static object BuildJsonPayload(SolutionOverviewReport report, bool summaryOnly) =>
        summaryOnly
            ? new
            {
                report.SnapshotId,
                report.TargetPath,
                report.CapturedAt,
                report.LoadStatus,
                report.ProjectCount,
                report.NamespaceCount,
                report.TypeCount,
                report.MethodCount,
                report.MethodsIncluded,
                report.DependencyEdgeCount,
                report.ProjectCycleCount,
                report.NamespaceCycleCount,
                report.NamespaceCycleCountRaw,
                report.SuppressedNamespaceCycles
            }
            : report;

    private static void RenderText(TextWriter w, SolutionOverviewReport report, bool summaryOnly)
    {
        RenderSummary(w, report);
        RenderLoadStatus(w, report);
        RenderProjects(w, report, summaryOnly);
        RenderDiagnostics(w, report, summaryOnly);
    }

    private static void RenderSummary(TextWriter w, SolutionOverviewReport report)
    {
        w.WriteLine($"ArchLens Overview: {report.TargetPath} (snapshot: {report.SnapshotId})");
        var methodPart = report.MethodsIncluded ? $" | Methods: {report.MethodCount ?? 0}" : string.Empty;
        w.WriteLine($"Projects: {report.ProjectCount} | Namespaces: {report.NamespaceCount} | Types: {report.TypeCount}{methodPart} | Edges: {report.DependencyEdgeCount}");
        var suppressedPart = report.SuppressedNamespaceCycles is { Count: > 0 }
            ? $" ({report.NamespaceCycleCountRaw} raw; suppressed: {string.Join(", ", report.SuppressedNamespaceCycles.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))})"
            : string.Empty;
        w.WriteLine($"Cycles: {report.ProjectCycleCount} project, {report.NamespaceCycleCount} namespace{suppressedPart}");
    }

    private static void RenderLoadStatus(TextWriter w, SolutionOverviewReport report)
    {
        if (report.LoadStatus is { } ls && (ls.Degraded || ls.Approximate || ls.RazorComponentCount > 0))
        {
            var razorPart = ls.RazorComponentCount > 0 ? $", razorComponents={ls.RazorComponentCount}" : string.Empty;
            w.WriteLine($"Load Status: backend={ls.Backend}, projectsLoaded={ls.ProjectsLoaded}/{ls.ProjectsExpected}, degraded={ls.Degraded}, approximate={ls.Approximate}{razorPart}");
            if (!string.IsNullOrWhiteSpace(ls.Note))
            {
                w.WriteLine($"  Note: {ls.Note}");
            }
        }
    }

    private static void RenderProjects(TextWriter w, SolutionOverviewReport report, bool summaryOnly)
    {
        if (summaryOnly) return;
        w.WriteLine();
        w.WriteLine("Projects:");
        foreach (var p in report.Projects)
        {
            var refs = p.ProjectReferences.Count > 0 ? $" -> [{string.Join(", ", p.ProjectReferences)}]" : string.Empty;
            w.WriteLine($"  - {p.Name} ({p.TargetFramework ?? "?"}): {p.TypeCount} types{refs}");
        }
    }

    private static void RenderDiagnostics(TextWriter w, SolutionOverviewReport report, bool summaryOnly)
    {
        if (report.Diagnostics.Count > 0 &&
            (!summaryOnly || report.Diagnostics.Any(d => d.Severity >= ExtractionDiagnosticSeverity.Warning || d.Message.Contains("TargetFramework", StringComparison.OrdinalIgnoreCase))))
        {
            w.WriteLine();
            w.WriteLine($"Workspace Diagnostics ({report.Diagnostics.Count}):");
            foreach (var d in report.Diagnostics.Take(5))
            {
                w.WriteLine($"  [{d.Severity}] {d.Message}");
            }
            if (report.Diagnostics.Count > 5)
            {
                w.WriteLine($"  ... ({report.Diagnostics.Count - 5} more diagnostic(s) omitted; showing 5 of {report.Diagnostics.Count}; pass --json for full list)");
            }
        }
    }
}

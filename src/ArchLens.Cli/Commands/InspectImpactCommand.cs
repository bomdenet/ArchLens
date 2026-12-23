using System.Globalization;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class InspectImpactCommand
{
    public static int RunInspect(CliContext ctx, ArchitectureSnapshot snapshot, LoadedPlugins plugins)
    {
        var req = ctx.Request;
        var (resolvedNode, errorExit) = ResolveTargetOrEmitError(ctx, snapshot.Graph, req.Positionals[1]);
        if (errorExit.HasValue) return errorExit.Value;

        var report = ctx.Analyzer.InspectSymbol(snapshot.Graph, resolvedNode!.Id, plugins.MetricCalculators)!;
        var topMethods = resolvedNode.Kind == NodeKind.Type
            ? MetricsEngine.GetTypeMethodSummaries(snapshot.Graph, resolvedNode.Id, maxMethods: 10)
            : [];
        var lcom4Clusters = resolvedNode.Kind == NodeKind.Type && (report.Metrics?.Lcom4 ?? resolvedNode.Lcom4) >= 2
            ? MetricsEngine.ComputeLcom4Clusters(snapshot.Graph, resolvedNode.Id)
            : [];

        if (req.JsonOutput)
        {
            WriteInspectJson(ctx, snapshot.Graph, report, topMethods, lcom4Clusters);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderInspectText(w, snapshot.Graph, report, topMethods, lcom4Clusters), req.OutputFile);
        }
        return 0;
    }

    public static int RunImpact(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;
        var (resolvedNode, errorExit) = ResolveTargetOrEmitError(ctx, snapshot.Graph, req.Positionals[1]);
        if (errorExit.HasValue) return errorExit.Value;

        var depth = int.TryParse(req.Options.GetValueOrDefault("depth"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : 4;
        var excludeRegs = !string.Equals(req.Options.GetValueOrDefault("exclude-registrations"), "false", StringComparison.OrdinalIgnoreCase);
        var strict = req.Options.ContainsKey("strict");
        var result = ctx.Analyzer.AnalyzeImpact(snapshot.Graph, resolvedNode!.Id, depth, 50, excludeRegs, req.IncludeTests, strict)!;

        if (req.JsonOutput)
        {
            WriteImpactJson(ctx, snapshot.Graph, result, req.SummaryOnly);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderImpactText(w, snapshot.Graph, result, req.SummaryOnly), req.OutputFile);
        }
        return 0;
    }

    private static (CodeNode? Node, int? ErrorExitCode) ResolveTargetOrEmitError(CliContext ctx, CodeGraph graph, string symbolQuery)
    {
        var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(graph, symbolQuery);
        if (ambiguous.Count > 1)
        {
            var hasDupFullName = ambiguous.GroupBy(c => c.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1);
            var candidateNames = ambiguous.Take(15).Select(c => hasDupFullName ? c.Id : c.FullName).ToList();
            var msg = $"Ambiguous symbol '{symbolQuery}' matched {ambiguous.Count} symbols. Pass a fully-qualified name{(hasDupFullName ? " (with ProjectName:: prefix)" : string.Empty)}.";

            if (ctx.Request.JsonOutput)
            {
                var payload = JsonSerializer.Serialize(new { error = "ambiguous_symbol", message = msg, candidates = candidateNames }, ctx.JsonOpts);
                ctx.WriteOutput(payload, ctx.Request.OutputFile);
            }
            else
            {
                Console.Error.WriteLine(msg);
                foreach (var name in candidateNames)
                {
                    Console.Error.WriteLine($"  - {name}");
                }
                if (ambiguous.Count > 15)
                {
                    Console.Error.WriteLine($"  ... ({ambiguous.Count - 15} more matching symbol(s) omitted; showing 15 of {ambiguous.Count})");
                }
            }
            return (null, 2);
        }

        if (resolvedNode is null)
        {
            var msg = $"Symbol '{symbolQuery}' not found.";
            if (ctx.Request.JsonOutput)
            {
                var payload = JsonSerializer.Serialize(new { error = "symbol_not_found", message = msg }, ctx.JsonOpts);
                ctx.WriteOutput(payload, ctx.Request.OutputFile);
            }
            else
            {
                Console.Error.WriteLine(msg);
            }
            return (null, 1);
        }

        return (resolvedNode, null);
    }

    private static void WriteInspectJson(
        CliContext ctx,
        CodeGraph graph,
        SymbolInspectionReport report,
        IReadOnlyList<MethodSummaryInfo> topMethods,
        IReadOnlyList<IReadOnlyList<string>> lcom4Clusters)
    {
        var inspLs = graph.LoadStatus;
        var isApprox = inspLs?.Approximate == true;
        var includeLoadStatus = inspLs is not null && (inspLs.Degraded || inspLs.Approximate);

        object? metricsPayload = report.Metrics is not null && isApprox
            ? new
            {
                report.Metrics.NodeId,
                report.Metrics.Name,
                report.Metrics.Kind,
                report.Metrics.AfferentCoupling,
                report.Metrics.EfferentCoupling,
                report.Metrics.Instability,
                report.Metrics.Abstractness,
                report.Metrics.DistanceFromMainSequence,
                report.Metrics.CyclomaticComplexity,
                report.Metrics.MaxMethodComplexity,
                report.Metrics.LineCount,
                report.Metrics.ConstructorParameterCount,
                report.Metrics.Location,
                cognitiveComplexity = (int?)null,
                maxMethodCognitiveComplexity = (int?)null,
                report.Metrics.Lcom4,
                report.Metrics.CustomMetrics,
                report.Metrics.PeakComplexityMethodName,
                peakCognitiveMethodName = (string?)null
            }
            : report.Metrics;

        var payload = new
        {
            report.Node,
            metrics = metricsPayload,
            topMethods = topMethods.Count > 0 ? topMethods : null,
            lcom4Clusters = lcom4Clusters.Count > 0 ? lcom4Clusters : null,
            report.OutgoingDependencies,
            report.IncomingDependents,
            loadStatus = includeLoadStatus ? inspLs : null
        };
        ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), ctx.Request.OutputFile);
    }

    private static void RenderInspectText(
        TextWriter w,
        CodeGraph graph,
        SymbolInspectionReport report,
        IReadOnlyList<MethodSummaryInfo> topMethods,
        IReadOnlyList<IReadOnlyList<string>> lcom4Clusters)
    {
        var isApprox = graph.LoadStatus?.Approximate == true;
        w.WriteLine($"{report.Node.FullName} ({report.Node.TypeKind?.ToString() ?? report.Node.Kind.ToString()}, {report.Node.Location?.ToShortString() ?? "no source"})");
        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);
        RenderInspectMetrics(w, report.Metrics, isApprox);
        RenderTopMethods(w, topMethods, isApprox);
        RenderLcom4Clusters(w, lcom4Clusters);
        RenderInspectDependencies(w, report);
    }

    private static void RenderInspectMetrics(TextWriter w, NodeMetrics? metrics, bool isApprox)
    {
        if (metrics is null) return;
        var customPart = metrics.CustomMetrics is { Count: > 0 }
            ? $", {string.Join(", ", metrics.CustomMetrics.Select(kv => $"{kv.Key}={kv.Value.ToString("0.##", CultureInfo.InvariantCulture)}"))}"
            : string.Empty;
        var maxCogPart = isApprox ? string.Empty : $", maxCog={metrics.MaxMethodCognitiveComplexity}";
        w.WriteLine($"Metrics: maxCC={metrics.MaxMethodComplexity}{maxCogPart}, LCOM4={metrics.Lcom4}, Ca={metrics.AfferentCoupling}, Ce={metrics.EfferentCoupling}, I={metrics.Instability.ToString("0.00", CultureInfo.InvariantCulture)}, LOC={metrics.LineCount}{customPart}");
    }

    private static void RenderTopMethods(TextWriter w, IReadOnlyList<MethodSummaryInfo> topMethods, bool isApprox)
    {
        if (topMethods.Count == 0) return;
        w.WriteLine($"Top Methods ({topMethods.Count}):");
        foreach (var m in topMethods)
        {
            var cogPart = isApprox ? string.Empty : $", Cog={m.CognitiveComplexity}";
            var loc = m.Location is not null ? $" ({m.Location.ToShortString()})" : string.Empty;
            w.WriteLine($"  - {m.Name}: CC={m.CyclomaticComplexity}{cogPart}, LOC={m.LineCount}{loc}");
        }
    }

    private static void RenderLcom4Clusters(TextWriter w, IReadOnlyList<IReadOnlyList<string>> lcom4Clusters)
    {
        if (lcom4Clusters.Count == 0) return;
        w.WriteLine($"LCOM4 Clusters ({lcom4Clusters.Count}):");
        for (var i = 0; i < lcom4Clusters.Count; i++)
        {
            w.WriteLine($"  Cluster {i + 1}: {string.Join(", ", lcom4Clusters[i])}");
        }
    }

    private static void RenderInspectDependencies(TextWriter w, SymbolInspectionReport report)
    {
        w.WriteLine($"Outgoing ({report.OutgoingDependencies.Count}):");
        foreach (var d in report.OutgoingDependencies)
        {
            w.WriteLine($"  -> {d.TargetId} [{string.Join(", ", d.Kinds)}]");
        }
        w.WriteLine($"Incoming ({report.IncomingDependents.Count}):");
        foreach (var d in report.IncomingDependents)
        {
            w.WriteLine($"  <- {d.TargetId} [{string.Join(", ", d.Kinds)}]");
        }
    }

    private static IReadOnlyList<ImpactNode>? ResolveTopDirectDependents(ImpactAnalysisResult result)
    {
        if (result.TopDirectDependents is { Count: > 0 })
        {
            return result.TopDirectDependents;
        }

        var direct = result.ImpactedNodes
            .Where(n => n.Distance == 1 && string.Equals(n.Category, "consumer", StringComparison.Ordinal))
            .OrderBy(n => n.FullName, StringComparer.Ordinal)
            .ThenBy(n => n.NodeId, StringComparer.Ordinal)
            .Take(5)
            .ToList();
        return direct.Count > 0 ? direct : null;
    }

    private static void WriteImpactJson(CliContext ctx, CodeGraph graph, ImpactAnalysisResult result, bool summaryOnly)
    {
        var impLs = graph.LoadStatus is { } ls && (ls.Degraded || ls.Approximate) ? ls : null;
        var topDirect = summaryOnly ? ResolveTopDirectDependents(result) : result.TopDirectDependents;
        object payload = summaryOnly
            ? new
            {
                result.TargetNodeId,
                result.TargetFullName,
                result.DirectDependentsCount,
                result.TotalTransitiveDependentsCount,
                result.AffectedProjects,
                topDirectDependents = topDirect,
                result.ExcludedRegistrationCount,
                result.ExcludedTestCount,
                result.Note,
                loadStatus = impLs
            }
            : impLs is not null
                ? new
                {
                    result.TargetNodeId,
                    result.TargetFullName,
                    result.DirectDependentsCount,
                    result.TotalTransitiveDependentsCount,
                    result.AffectedProjects,
                    result.ImpactedNodes,
                    result.TopDirectDependents,
                    result.Truncated,
                    result.ReturnedCount,
                    result.ExcludedRegistrationCount,
                    result.ExcludedTestCount,
                    result.Note,
                    loadStatus = impLs
                }
                : result;
        ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), ctx.Request.OutputFile);
    }

    private static void RenderImpactText(TextWriter w, CodeGraph graph, ImpactAnalysisResult result, bool summaryOnly)
    {
        w.WriteLine($"Blast Radius for {result.TargetFullName}:");
        w.WriteLine($"Direct dependents: {result.DirectDependentsCount} | Total transitive: {result.TotalTransitiveDependentsCount}");
        w.WriteLine($"Affected projects: {string.Join(", ", result.AffectedProjects)}");
        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);
        if (!string.IsNullOrWhiteSpace(result.Note))
        {
            w.WriteLine($"Note: {result.Note}");
        }

        if (summaryOnly)
        {
            var topDirect = ResolveTopDirectDependents(result);
            if (topDirect is { Count: > 0 })
            {
                w.WriteLine($"Top Direct Dependents ({topDirect.Count}):");
                foreach (var node in topDirect)
                {
                    var cat = node.Category != "consumer" ? $" [{node.Category}]" : string.Empty;
                    w.WriteLine($"  - {node.FullName}{cat} ({node.Location?.ToShortString() ?? node.ProjectName})");
                }
            }
            return;
        }

        foreach (var node in result.ImpactedNodes)
        {
            var cat = node.Category != "consumer" ? $" [{node.Category}]" : string.Empty;
            w.WriteLine($"  [d={node.Distance}]{cat} {node.FullName} ({node.Location?.ToShortString() ?? node.ProjectName})");
        }
        if (result.Truncated)
        {
            w.WriteLine($"  ... ({result.TotalTransitiveDependentsCount - result.ImpactedNodes.Count} more dependent(s) truncated; showing {result.ImpactedNodes.Count}/{result.TotalTransitiveDependentsCount})");
        }
    }
}

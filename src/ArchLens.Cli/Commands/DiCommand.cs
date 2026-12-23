using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Cli;

internal sealed record BatchDiOutcome(object Payload, int ExitCode, string? ErrorMessage);

internal sealed record FilteredDiView(
    DiAnalysisReport Report,
    List<DiRegistration> MatchedRegistrations,
    List<CaptiveDependencyIssue> MatchedCaptives,
    List<SingleImplementationInterfaceInfo> MatchedSingles,
    bool HasDiFilters,
    bool HasSingleFilters,
    bool OnlyCaptive,
    bool OnlyUnregistered,
    bool IncludeRegistrations,
    bool SameProjectOnly);

internal static class DiCommand
{
    public static int Run(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;

        // Gate degraded workspaces BEFORE printing misleading "0 registrations, 0 captive" output.
        var degradedExit = ctx.CheckDegradedGate(
            snapshot.Graph.LoadStatus,
            req.IncludeDegraded,
            "DI analysis");
        if (degradedExit.HasValue) return degradedExit.Value;

        var view = ComputeFilteredView(ctx, snapshot.Graph, req.Options);

        if (req.JsonOutput)
        {
            var payload = BuildJsonPayload(snapshot.Graph, view);
            ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, snapshot.Graph, view), req.OutputFile);
        }

        if (req.Options.ContainsKey("fail-on-captive"))
        {
            if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
            {
                var emptyMsg = snapshot.Graph.ExcludedTestProjectCount > 0
                    ? $"0 non-test projects were loaded ({snapshot.Graph.ExcludedTestProjectCount} test project(s) excluded). Pass --include-tests to include test projects."
                    : "0 projects were loaded in this workspace (nothing to check with --fail-on-captive).";
                return ctx.EmitError("empty_workspace", emptyMsg, writeSarif: false);
            }
            if (view.MatchedCaptives.Count > 0)
            {
                return 1;
            }
        }
        return 0;
    }

    public static BatchDiOutcome ExecuteForBatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        Dictionary<string, string> subOpts,
        string resultKey)
    {
        var req = ctx.Request;
        var view = ComputeFilteredView(ctx, snapshot.Graph, subOpts);
        var payload = BuildJsonPayload(snapshot.Graph, view);

        var subIncludeDegraded = req.IncludeDegraded || subOpts.ContainsKey("include-degraded");
        if (snapshot.Graph.LoadStatus is { Degraded: true } deg && !subIncludeDegraded)
        {
            return new BatchDiOutcome(
                payload,
                2,
                $"[{resultKey}] Degraded workspace ({deg.ProjectsLoaded}/{deg.ProjectsExpected} projects loaded cleanly) for DI analysis. Pass --include-degraded to allow partial results.");
        }

        var failCaptive = req.Options.ContainsKey("fail-on-captive") || subOpts.ContainsKey("fail-on-captive");
        if (failCaptive)
        {
            if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
            {
                return new BatchDiOutcome(payload, 2, $"[{resultKey}] No analyzable projects were loaded for DI --fail-on-captive.");
            }
            if (view.MatchedCaptives.Count > 0)
            {
                return new BatchDiOutcome(payload, 1, null);
            }
        }
        return new BatchDiOutcome(payload, 0, null);
    }

    private static FilteredDiView ComputeFilteredView(
        CliContext ctx,
        CodeGraph graph,
        Dictionary<string, string> options)
    {
        var sameProjectOnly = options.ContainsKey("same-project-only");
        var report = ctx.Analyzer.AnalyzeDi(graph, sameProjectOnly);
        var lifetimeFilter = options.GetValueOrDefault("lifetime");
        var projectFilter = options.GetValueOrDefault("project");
        var serviceFilter = options.GetValueOrDefault("service-type");
        var onlyCaptive = options.ContainsKey("only-captive");
        var onlyUnregistered = options.ContainsKey("only-unregistered");
        var includeRegs = options.ContainsKey("include-registrations");

        ServiceLifetimeKind? parsedLifetime = null;
        if (!string.IsNullOrWhiteSpace(lifetimeFilter) && Enum.TryParse<ServiceLifetimeKind>(lifetimeFilter.Trim(), true, out var lt))
        {
            parsedLifetime = lt;
        }

        var matchedRegs = FilterRegistrations(graph, report.Registrations, parsedLifetime, projectFilter, serviceFilter);
        var projRegTypes = CollectProjectRegisteredTypes(report.Registrations, projectFilter);
        var matchedCaptives = FilterCaptives(graph, report.CaptiveDependencies, parsedLifetime, projectFilter, serviceFilter, projRegTypes);
        var matchedSingles = FilterSingleImplementations(graph, report.SingleImplementationInterfaces, onlyUnregistered, projectFilter, serviceFilter);

        var hasDiFilters = parsedLifetime.HasValue || !string.IsNullOrWhiteSpace(projectFilter) || !string.IsNullOrWhiteSpace(serviceFilter);
        var hasSingleFilters = onlyUnregistered || sameProjectOnly || !string.IsNullOrWhiteSpace(serviceFilter) || !string.IsNullOrWhiteSpace(projectFilter);

        return new FilteredDiView(
            report, matchedRegs, matchedCaptives, matchedSingles,
            hasDiFilters, hasSingleFilters, onlyCaptive, onlyUnregistered, includeRegs, sameProjectOnly);
    }

    private static bool MatchesProject(CodeGraph graph, string? projectFilter, string? typeId)
    {
        if (string.IsNullOrWhiteSpace(projectFilter)) return true;
        var proj = typeId is not null ? graph.FindNode(typeId)?.ProjectName : null;
        return proj is not null && (proj.Equals(projectFilter, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(proj, projectFilter));
    }

    private static bool MatchesService(string? serviceFilter, string? typeId)
    {
        if (string.IsNullOrWhiteSpace(serviceFilter)) return true;
        return typeId is not null &&
               (typeId.Contains(serviceFilter, StringComparison.OrdinalIgnoreCase) ||
                GlobMatcher.IsMatch(typeId, serviceFilter));
    }

    private static List<DiRegistration> FilterRegistrations(
        CodeGraph graph,
        IReadOnlyList<DiRegistration> registrations,
        ServiceLifetimeKind? lifetime,
        string? projectFilter,
        string? serviceFilter) =>
        registrations
            .Where(r => !lifetime.HasValue || r.Lifetime == lifetime.Value)
            .Where(r => string.IsNullOrWhiteSpace(projectFilter) ||
                        (!string.IsNullOrWhiteSpace(r.ProjectName) &&
                         (r.ProjectName.Equals(projectFilter, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, projectFilter))) ||
                        MatchesProject(graph, projectFilter, r.ServiceTypeId) ||
                        MatchesProject(graph, projectFilter, r.ImplementationTypeId))
            .Where(r => string.IsNullOrWhiteSpace(serviceFilter) ||
                        MatchesService(serviceFilter, r.ServiceTypeId) ||
                        MatchesService(serviceFilter, r.ImplementationTypeId))
            .ToList();

    private static HashSet<string>? CollectProjectRegisteredTypes(IReadOnlyList<DiRegistration> registrations, string? projectFilter)
    {
        if (string.IsNullOrWhiteSpace(projectFilter)) return null;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in registrations)
        {
            if (!string.IsNullOrWhiteSpace(r.ProjectName) &&
                (r.ProjectName.Equals(projectFilter, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, projectFilter)))
            {
                set.Add(r.ServiceTypeId);
                set.Add(r.ImplementationTypeId);
            }
        }
        return set;
    }

    private static List<CaptiveDependencyIssue> FilterCaptives(
        CodeGraph graph,
        IReadOnlyList<CaptiveDependencyIssue> captives,
        ServiceLifetimeKind? lifetime,
        string? projectFilter,
        string? serviceFilter,
        HashSet<string>? projRegTypes) =>
        captives
            .Where(c => string.IsNullOrWhiteSpace(projectFilter) ||
                        MatchesProject(graph, projectFilter, c.ConsumerTypeId) ||
                        MatchesProject(graph, projectFilter, c.DependencyTypeId) ||
                        MatchesProject(graph, projectFilter, c.ResolvedImplementationTypeId) ||
                        (projRegTypes is not null &&
                         (projRegTypes.Contains(c.ConsumerTypeId) ||
                          projRegTypes.Contains(c.DependencyTypeId) ||
                          projRegTypes.Contains(c.ResolvedImplementationTypeId))))
            .Where(c => string.IsNullOrWhiteSpace(serviceFilter) ||
                        MatchesService(serviceFilter, c.ConsumerTypeId) ||
                        MatchesService(serviceFilter, c.DependencyTypeId) ||
                        MatchesService(serviceFilter, c.ResolvedImplementationTypeId))
            .Where(c => !lifetime.HasValue ||
                        c.ConsumerLifetime == lifetime.Value ||
                        c.DependencyLifetime == lifetime.Value ||
                        (lifetime.Value == ServiceLifetimeKind.Transient &&
                         c.DependencyPath.Contains("(Transient)", StringComparison.Ordinal)))
            .ToList();

    private static List<SingleImplementationInterfaceInfo> FilterSingleImplementations(
        CodeGraph graph,
        IReadOnlyList<SingleImplementationInterfaceInfo> singles,
        bool onlyUnregistered,
        string? projectFilter,
        string? serviceFilter) =>
        singles
            .Where(s => !onlyUnregistered || !s.IsDiRegistered)
            .Where(s => string.IsNullOrWhiteSpace(projectFilter) ||
                        MatchesProject(graph, projectFilter, s.InterfaceTypeId) ||
                        MatchesProject(graph, projectFilter, s.ImplementationTypeId))
            .Where(s => string.IsNullOrWhiteSpace(serviceFilter) ||
                        MatchesService(serviceFilter, s.InterfaceTypeId) ||
                        MatchesService(serviceFilter, s.ImplementationTypeId))
            .ToList();

    private static object BuildJsonPayload(CodeGraph graph, FilteredDiView v)
    {
        var diLoadStatus = graph.LoadStatus is { } ls && (ls.Degraded || ls.Approximate) ? ls : null;
        var sameProjCount = v.MatchedSingles.Count(s => !s.IsCrossProject);
        var crossProjCount = v.MatchedSingles.Count(s => s.IsCrossProject);

        return new
        {
            registrationCount = v.Report.RegistrationCount,
            matchedRegistrationCount = v.HasDiFilters ? (int?)v.MatchedRegistrations.Count : null,
            lifetimeCounts = new
            {
                singleton = v.Report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                scoped = v.Report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                transient = v.Report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
            },
            matchedLifetimeCounts = v.HasDiFilters
                ? new
                {
                    singleton = v.MatchedRegistrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                    scoped = v.MatchedRegistrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                    transient = v.MatchedRegistrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
                }
                : null,
            captiveDependencyCount = v.Report.CaptiveDependencyCount,
            matchedCaptiveDependencyCount = v.HasDiFilters ? (int?)v.MatchedCaptives.Count : null,
            singleImplementationCount = v.Report.SingleImplementationCount,
            matchedSingleImplementationCount = v.HasSingleFilters ? (int?)v.MatchedSingles.Count : null,
            sameProjectOnly = v.SameProjectOnly ? (bool?)true : null,
            sameProjectSingleImplementationCount = sameProjCount,
            crossProjectSingleImplementationCount = crossProjCount,
            loadStatus = diLoadStatus,
            captiveDependencies = v.OnlyUnregistered && !v.OnlyCaptive ? null : v.MatchedCaptives,
            singleImplementationInterfaces = v.OnlyCaptive ? null : v.MatchedSingles,
            registrations = v.IncludeRegistrations && !v.OnlyCaptive ? v.MatchedRegistrations : null
        };
    }

    private static void RenderText(TextWriter w, CodeGraph graph, FilteredDiView v)
    {
        RenderSummary(w, v);
        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);
        RenderCaptiveDependencies(w, v);

        if (!v.OnlyCaptive && v.MatchedSingles.Count > 0)
        {
            RenderSingleImplementations(w, v.MatchedSingles);
        }

        RenderRegistrationList(w, v);
    }

    private static void RenderSummary(TextWriter w, FilteredDiView v)
    {
        var regLabel = v.HasDiFilters ? $"{v.MatchedRegistrations.Count}/{v.Report.RegistrationCount}" : $"{v.Report.RegistrationCount}";
        var captiveLabel = v.HasDiFilters ? $"{v.MatchedCaptives.Count}/{v.Report.CaptiveDependencyCount}" : $"{v.Report.CaptiveDependencyCount}";
        var singleLabel = v.HasSingleFilters ? $"{v.MatchedSingles.Count}/{v.Report.SingleImplementationCount}" : $"{v.Report.SingleImplementationCount}";
        var sameProjCount = v.MatchedSingles.Count(s => !s.IsCrossProject);
        var crossProjCount = v.MatchedSingles.Count(s => s.IsCrossProject);
        var singleBreakdown = v.MatchedSingles.Count > 0
            ? $" ({sameProjCount} same-project, {crossProjCount} cross-project DIP ports)"
            : string.Empty;

        w.WriteLine($"DI Analysis: {regLabel} registrations (Singleton: {v.MatchedRegistrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton)}, Scoped: {v.MatchedRegistrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped)}, Transient: {v.MatchedRegistrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)}) | {captiveLabel} captive | {singleLabel} single-impl interfaces{singleBreakdown}");
    }

    private static void RenderCaptiveDependencies(TextWriter w, FilteredDiView v)
    {
        if ((!v.OnlyUnregistered || v.OnlyCaptive) && v.MatchedCaptives.Count > 0)
        {
            w.WriteLine("\nCaptive Dependencies:");
            foreach (var issue in v.MatchedCaptives)
            {
                var loc = issue.Location is not null ? $" at {issue.Location.ToShortString()}" : string.Empty;
                w.WriteLine($"  ! {issue.DependencyPath}{loc}");
            }
        }
    }

    private static void RenderRegistrationList(TextWriter w, FilteredDiView v)
    {
        if (!v.IncludeRegistrations || v.OnlyCaptive || v.MatchedRegistrations.Count == 0) return;
        w.WriteLine($"\nRegistrations ({v.MatchedRegistrations.Count}):");
        foreach (var r in v.MatchedRegistrations.Take(100))
        {
            var keyPart = !string.IsNullOrWhiteSpace(r.ServiceKey) ? $", key={r.ServiceKey}" : string.Empty;
            var loc = r.Location is not null ? $" at {r.Location.ToShortString()}" : string.Empty;
            w.WriteLine($"  - [{r.Lifetime}{keyPart}] {r.ServiceTypeId} -> {r.ImplementationTypeId}{loc}");
        }
        if (v.MatchedRegistrations.Count > 100)
        {
            w.WriteLine($"  ... ({v.MatchedRegistrations.Count - 100} more registration(s) omitted; showing 100 of {v.MatchedRegistrations.Count}; pass --json for full list)");
        }
    }

    private static void RenderSingleImplementations(TextWriter w, List<SingleImplementationInterfaceInfo> singles)
    {
        w.WriteLine("\nSingle-Implementation Interfaces:");
        foreach (var s in singles.Take(25))
        {
            var diTag = s.IsDiRegistered ? "DI" : "non-DI";
            var boundaryTag = s.IsCrossProject
                ? $"cross-project DIP port: {s.InterfaceProjectName ?? "?"} -> {s.ImplementationProjectName ?? "?"}"
                : "same-project";
            w.WriteLine($"  - {s.InterfaceTypeId} -> {s.ImplementationTypeId} ({diTag}, {boundaryTag}, {s.ConsumerCount} consumers)");
        }
        if (singles.Count > 25)
        {
            w.WriteLine($"  ... ({singles.Count - 25} more single-implementation interface(s) omitted; showing 25 of {singles.Count}; pass --json for full list)");
        }
    }
}

using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static class McpDiAndDeadCodeFormatter
{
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
        CodeGraph? graph = null)
    {
        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Clamp(limit, 1, 200);

        var parsedLifetimeFilter = ParseLifetimeFilter(lifetime);
        var matchedRegs = FilterRegistrations(report, graph, parsedLifetimeFilter, project, serviceType);
        var hasFilters = HasFilters(lifetime, project, serviceType);
        var lifetimeCounts = BuildLifetimeCounts(report.Registrations);
        var matchedLifetimeCounts = hasFilters ? BuildLifetimeCounts(matchedRegs) : null;
        var topProjects = BuildProjectCounts(report.Registrations);
        var matchedTopProjects = hasFilters ? BuildProjectCounts(matchedRegs) : null;
        var projectRegisteredTypes = BuildProjectRegisteredTypes(report, project);
        var matchedCaptives = FilterCaptives(report, project, graph, serviceType, parsedLifetimeFilter, projectRegisteredTypes);
        var captive = BuildCaptiveDependencies(matchedCaptives, summaryOnly, onlyUnregistered, onlyCaptive);
        var matchedSingles = FilterSingleImplementations(
            report.SingleImplementationInterfaces, graph, onlyUnregistered, project, serviceType);
        var singleImpls = BuildSingleImplementations(matchedSingles, summaryOnly, onlyCaptive, safeOffset, safeLimit);
        var singleTruncated = IsTruncated(singleImpls, matchedSingles.Count, safeOffset);
        var registrations = BuildRegistrations(matchedRegs, summaryOnly, onlyCaptive, includeRegistrations, safeOffset, safeLimit);
        var regsTruncated = IsTruncated(registrations, matchedRegs.Count, safeOffset);
        var truncated = singleTruncated || regsTruncated;

        return new
        {
            registrationCount = report.RegistrationCount,
            matchedRegistrationCount = hasFilters ? (int?)matchedRegs.Count : null,
            lifetimeCounts,
            matchedLifetimeCounts,
            topProjects = VisibleIfNotSummary(summaryOnly, topProjects),
            matchedTopProjects = VisibleIfNotSummary(summaryOnly, matchedTopProjects),
            captiveDependencyCount = report.CaptiveDependencyCount,
            matchedCaptiveDependencyCount = hasFilters ? (int?)matchedCaptives.Count : null,
            singleImplementationCount = report.SingleImplementationCount,
            matchedSingleImplementationCount = GetMatchedSingleCount(onlyUnregistered, serviceType, project, matchedSingles.Count),
            offset = PositiveNullable(safeOffset),
            nextOffset = NextOffsetValue(truncated, safeOffset, safeLimit),
            returnedSingleImplementationCount = CountOrNull(singleImpls),
            singleImplementationsTruncated = TrueOrNull(singleTruncated),
            registrationsIncluded = AreRegistrationsIncluded(includeRegistrations, summaryOnly, onlyCaptive),
            returnedRegistrationCount = CountOrNull(registrations),
            registrationsTruncated = TrueOrNull(regsTruncated),
            truncated,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            captiveDependencies = captive,
            singleImplementationInterfaces = singleImpls,
            registrations
        };
    }

    public static object FormatDeadCode(
        DeadCodeReport report,
        GraphLoadStatus? loadStatus,
        int offset,
        int limit,
        bool summaryOnly,
        bool includeTestOnly = false)
    {
        var safeOffset = Math.Max(0, offset);
        var paged = PageDeadCodeCandidates(report.Candidates, summaryOnly, safeOffset, limit);
        var truncated = !summaryOnly && (safeOffset + paged.Count < report.UnreferencedCount);
        var candidates = BuildDeadCodeCandidatePayload(paged, summaryOnly);
        var testOnlyCandidates = BuildTestOnlyCandidatePayload(report, summaryOnly, includeTestOnly, safeOffset, limit);
        var note = BuildDeadCodeNote(report, includeTestOnly);

        return new
        {
            scope = report.Scope,
            profile = report.Profile,
            totalEvaluated = report.TotalEvaluated,
            entryPointCount = report.EntryPointCount,
            unreferencedCount = report.UnreferencedCount,
            testOnlyCount = report.TestOnlyCount,
            testReferencesScanned = report.TestReferencesScanned,
            acknowledgedCount = report.AcknowledgedCount,
            returnedCount = summaryOnly ? (int?)null : paged.Count,
            offset = safeOffset > 0 ? (int?)safeOffset : null,
            nextOffset = truncated ? (int?)(safeOffset + paged.Count) : null,
            truncated,
            activeDetectors = report.ActiveDetectors,
            referencesFromTestsExcluded = report.ReferencesFromTestsExcluded,
            excludedTestProjectCount = report.ExcludedTestProjectCount,
            note,
            loadStatus = McpFormattingHelpers.FormatCompactLoadStatus(loadStatus),
            acknowledged = report.Acknowledged,
            candidates,
            testOnlyCandidates
        };
    }

    private static ServiceLifetimeKind? ParseLifetimeFilter(string? lifetime)
    {
        if (string.IsNullOrWhiteSpace(lifetime)) return null;
        if (Enum.TryParse<ServiceLifetimeKind>(lifetime.Trim(), ignoreCase: true, out var parsed)) return parsed;
        return null;
    }

    private static bool HasFilters(string? lifetime, string? project, string? serviceType) =>
        !string.IsNullOrWhiteSpace(lifetime) ||
        !string.IsNullOrWhiteSpace(project) ||
        !string.IsNullOrWhiteSpace(serviceType);

    private static bool MatchesProjectName(string? name, string? project)
    {
        if (name is null || string.IsNullOrWhiteSpace(project)) return false;
        return name.Equals(project, StringComparison.OrdinalIgnoreCase) ||
               GlobMatcher.IsMatch(name, project);
    }

    private static bool MatchesProjectFilter(string? typeId, string? project, CodeGraph? graph)
    {
        if (string.IsNullOrWhiteSpace(project)) return true;
        if (graph is null) return true;
        if (typeId is null) return false;
        var proj = graph.FindNode(typeId)?.ProjectName;
        if (proj is null) return false;
        return MatchesProjectName(proj, project);
    }

    private static bool MatchesService(string? typeId, string? serviceType)
    {
        if (string.IsNullOrWhiteSpace(serviceType)) return true;
        if (typeId is null) return false;
        var filter = serviceType!;
        return typeId.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               GlobMatcher.IsMatch(typeId, filter);
    }

    private static List<DiRegistration> FilterRegistrations(
        DiAnalysisReport report,
        CodeGraph? graph,
        ServiceLifetimeKind? lifetimeFilter,
        string? project,
        string? serviceType)
    {
        IEnumerable<DiRegistration> filtered = report.Registrations;
        if (lifetimeFilter.HasValue)
            filtered = filtered.Where(r => r.Lifetime == lifetimeFilter.Value);
        if (!string.IsNullOrWhiteSpace(project))
            filtered = filtered.Where(r => MatchesRegistrationProject(r, project, graph));
        if (!string.IsNullOrWhiteSpace(serviceType))
            filtered = filtered.Where(r => MatchesRegistrationService(r, serviceType));
        return filtered.ToList();
    }

    private static bool MatchesRegistrationProject(DiRegistration r, string? project, CodeGraph? graph)
    {
        if (r.ProjectName is not null && MatchesProjectName(r.ProjectName, project)) return true;
        if (graph is null) return false;
        return MatchesProjectFilter(r.ServiceTypeId, project, graph) ||
               MatchesProjectFilter(r.ImplementationTypeId, project, graph);
    }

    private static bool MatchesRegistrationService(DiRegistration r, string? serviceType)
    {
        if (string.IsNullOrWhiteSpace(serviceType)) return true;
        return MatchesService(r.ServiceTypeId, serviceType) ||
               MatchesService(r.ImplementationTypeId, serviceType);
    }

    private static object BuildLifetimeCounts(IReadOnlyList<DiRegistration> registrations) =>
        new
        {
            singleton = registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
            scoped = registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
            transient = registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
        };

    private static List<object> BuildProjectCounts(IEnumerable<DiRegistration> registrations) =>
        registrations
            .Where(r => !string.IsNullOrWhiteSpace(r.ProjectName))
            .GroupBy(r => r.ProjectName!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(g => (object)new { project = g.Key, count = g.Count() })
            .ToList();

    private static HashSet<string>? BuildProjectRegisteredTypes(DiAnalysisReport report, string? project)
    {
        if (string.IsNullOrWhiteSpace(project)) return null;
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in report.Registrations)
        {
            if (!MatchesProjectName(r.ProjectName, project)) continue;
            types.Add(r.ServiceTypeId);
            types.Add(r.ImplementationTypeId);
        }
        return types;
    }

    private static List<CaptiveDependencyIssue> FilterCaptives(
        DiAnalysisReport report,
        string? project,
        CodeGraph? graph,
        string? serviceType,
        ServiceLifetimeKind? lifetimeFilter,
        HashSet<string>? projectRegisteredTypes) =>
        report.CaptiveDependencies
            .Where(c => MatchesCaptiveProject(c, project, graph, projectRegisteredTypes))
            .Where(c => MatchesCaptiveService(c, serviceType))
            .Where(c => MatchesCaptiveLifetime(c, lifetimeFilter))
            .ToList();

    private static bool MatchesCaptiveProject(
        CaptiveDependencyIssue c,
        string? project,
        CodeGraph? graph,
        HashSet<string>? projectRegisteredTypes)
    {
        if (string.IsNullOrWhiteSpace(project)) return true;
        if (MatchesProjectFilter(c.ConsumerTypeId, project, graph)) return true;
        if (MatchesProjectFilter(c.DependencyTypeId, project, graph)) return true;
        if (MatchesProjectFilter(c.ResolvedImplementationTypeId, project, graph)) return true;
        return projectRegisteredTypes is not null &&
               (projectRegisteredTypes.Contains(c.ConsumerTypeId) ||
                projectRegisteredTypes.Contains(c.DependencyTypeId) ||
                projectRegisteredTypes.Contains(c.ResolvedImplementationTypeId));
    }

    private static bool MatchesCaptiveService(CaptiveDependencyIssue c, string? serviceType)
    {
        if (string.IsNullOrWhiteSpace(serviceType)) return true;
        return MatchesService(c.ConsumerTypeId, serviceType) ||
               MatchesService(c.DependencyTypeId, serviceType) ||
               MatchesService(c.ResolvedImplementationTypeId, serviceType);
    }

    private static bool MatchesCaptiveLifetime(CaptiveDependencyIssue c, ServiceLifetimeKind? lifetimeFilter)
    {
        if (!lifetimeFilter.HasValue) return true;
        var expected = lifetimeFilter.Value;
        return c.ConsumerLifetime == expected ||
               c.DependencyLifetime == expected ||
               (expected == ServiceLifetimeKind.Transient &&
                c.DependencyPath.Contains("(Transient)", StringComparison.Ordinal));
    }

    private static List<object>? BuildCaptiveDependencies(
        List<CaptiveDependencyIssue> matchedCaptives,
        bool summaryOnly,
        bool onlyUnregistered,
        bool onlyCaptive)
    {
        if (summaryOnly) return null;
        if (onlyUnregistered && !onlyCaptive) return null;
        return matchedCaptives.Select(ProjectCaptive).ToList();
    }

    private static object ProjectCaptive(CaptiveDependencyIssue c) =>
        new
        {
            consumerTypeId = c.ConsumerTypeId,
            consumerLifetime = c.ConsumerLifetime,
            dependencyTypeId = c.DependencyTypeId,
            dependencyLifetime = c.DependencyLifetime,
            resolvedImplementationTypeId = c.ResolvedImplementationTypeId,
            dependencyPath = c.DependencyPath,
            location = c.Location?.ToShortString()
        };

    private static List<SingleImplementationInterfaceInfo> FilterSingleImplementations(
        IReadOnlyList<SingleImplementationInterfaceInfo> singles,
        CodeGraph? graph,
        bool onlyUnregistered,
        string? project,
        string? serviceType)
    {
        IEnumerable<SingleImplementationInterfaceInfo> filtered = singles;
        if (onlyUnregistered)
            filtered = filtered.Where(s => !s.IsDiRegistered);
        if (!string.IsNullOrWhiteSpace(project))
            filtered = filtered.Where(s => MatchesSingleProject(s, project, graph));
        if (!string.IsNullOrWhiteSpace(serviceType))
            filtered = filtered.Where(s => MatchesSingleService(s, serviceType));
        return filtered.ToList();
    }

    private static bool MatchesSingleProject(
        SingleImplementationInterfaceInfo s,
        string? project,
        CodeGraph? graph)
    {
        if (string.IsNullOrWhiteSpace(project)) return true;
        return MatchesProjectFilter(s.InterfaceTypeId, project, graph) ||
               MatchesProjectFilter(s.ImplementationTypeId, project, graph);
    }

    private static bool MatchesSingleService(SingleImplementationInterfaceInfo s, string? serviceType)
    {
        if (string.IsNullOrWhiteSpace(serviceType)) return true;
        var filter = serviceType!;
        return s.InterfaceTypeId.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               s.ImplementationTypeId.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               GlobMatcher.IsMatch(s.InterfaceTypeId, filter) ||
               GlobMatcher.IsMatch(s.ImplementationTypeId, filter);
    }

    private static List<object>? BuildSingleImplementations(
        List<SingleImplementationInterfaceInfo> matchedSingles,
        bool summaryOnly,
        bool onlyCaptive,
        int safeOffset,
        int safeLimit)
    {
        if (summaryOnly || onlyCaptive) return null;
        return matchedSingles
            .Skip(safeOffset)
            .Take(safeLimit)
            .Select(ProjectSingleImplementation)
            .ToList();
    }

    private static object ProjectSingleImplementation(SingleImplementationInterfaceInfo s) =>
        new
        {
            interfaceTypeId = s.InterfaceTypeId,
            implementationTypeId = s.ImplementationTypeId,
            isDiRegistered = s.IsDiRegistered,
            consumerCount = s.ConsumerCount,
            isCrossProject = s.IsCrossProject,
            interfaceProject = s.IsCrossProject ? s.InterfaceProjectName : null,
            implementationProject = s.IsCrossProject ? s.ImplementationProjectName : null,
            location = s.Location?.ToShortString()
        };

    private static List<object>? BuildRegistrations(
        List<DiRegistration> matchedRegs,
        bool summaryOnly,
        bool onlyCaptive,
        bool includeRegistrations,
        int safeOffset,
        int safeLimit)
    {
        if (summaryOnly || onlyCaptive || !includeRegistrations) return null;
        return matchedRegs
            .Skip(safeOffset)
            .Take(safeLimit)
            .Select(ProjectRegistration)
            .ToList();
    }

    private static object ProjectRegistration(DiRegistration r) =>
        new
        {
            serviceTypeId = r.ServiceTypeId,
            implementationTypeId = r.ImplementationTypeId,
            lifetime = r.Lifetime,
            serviceKey = r.ServiceKey,
            registeredBy = r.RegisteredByTypeId,
            project = r.ProjectName,
            location = r.Location?.ToShortString()
        };

    private static bool IsTruncated(List<object>? items, int totalCount, int safeOffset) =>
        items is not null && safeOffset + items.Count < totalCount;

    private static int? CountOrNull<T>(IReadOnlyCollection<T>? items) => items?.Count;

    private static bool? TrueOrNull(bool value) => value ? (bool?)true : null;

    private static int? PositiveNullable(int value) => value > 0 ? (int?)value : null;

    private static int? NextOffsetValue(bool truncated, int safeOffset, int safeLimit) =>
        truncated ? (int?)(safeOffset + safeLimit) : null;

    private static bool AreRegistrationsIncluded(bool includeRegistrations, bool summaryOnly, bool onlyCaptive) =>
        includeRegistrations && !summaryOnly && !onlyCaptive;

    private static int? GetMatchedSingleCount(
        bool onlyUnregistered,
        string? serviceType,
        string? project,
        int count)
    {
        if (onlyUnregistered) return count;
        if (!string.IsNullOrWhiteSpace(serviceType)) return count;
        if (!string.IsNullOrWhiteSpace(project)) return count;
        return null;
    }

    private static List<T>? VisibleIfNotSummary<T>(bool summaryOnly, List<T>? items)
    {
        if (summaryOnly) return null;
        if (items is null || items.Count == 0) return null;
        return items;
    }

    private static List<DeadCodeCandidate> PageDeadCodeCandidates(
        IReadOnlyList<DeadCodeCandidate> candidates,
        bool summaryOnly,
        int safeOffset,
        int limit)
    {
        if (summaryOnly) return [];
        return candidates.Skip(safeOffset).Take(limit).ToList();
    }

    private static List<object>? BuildDeadCodeCandidatePayload(List<DeadCodeCandidate> paged, bool summaryOnly)
    {
        if (summaryOnly) return null;
        return paged.Select(ProjectDeadCodeCandidate).ToList();
    }

    private static object ProjectDeadCodeCandidate(DeadCodeCandidate c) =>
        new
        {
            name = c.FullName,
            nodeId = string.Equals(c.NodeId, c.FullName, StringComparison.Ordinal) ? null : c.NodeId,
            project = c.ProjectName,
            accessibility = c.Accessibility,
            reason = CompactDeadCodeReason(c.Reason),
            location = c.Location?.ToShortString()
        };

    private static List<object>? BuildTestOnlyCandidatePayload(
        DeadCodeReport report,
        bool summaryOnly,
        bool includeTestOnly,
        int safeOffset,
        int limit)
    {
        if (summaryOnly) return null;
        if (includeTestOnly) return null;
        if (safeOffset != 0) return null;
        if (report.TestOnlyCandidates is not { Count: > 0 }) return null;
        var testOnlyLimit = Math.Min(limit, 25);
        return report.TestOnlyCandidates.Take(testOnlyLimit).Select(ProjectDeadCodeCandidate).ToList();
    }

    private static string? BuildDeadCodeNote(DeadCodeReport report, bool includeTestOnly)
    {
        var note = report.Note;
        if (includeTestOnly) return note;
        if (report.TestOnlyCount is not > 0) return note;
        if (!string.IsNullOrWhiteSpace(note) &&
            note.Contains("includeTestOnly", StringComparison.OrdinalIgnoreCase))
        {
            return note;
        }

        const string hint = "Pass includeTestOnly: true to include test-only symbols in candidates.";
        return string.IsNullOrWhiteSpace(note) ? hint : $"{note} {hint}";
    }

    private static string CompactDeadCodeReason(string reason)
    {
        if (reason.StartsWith("Unreferenced", StringComparison.OrdinalIgnoreCase)) return "unreferenced";
        if (reason.StartsWith("Referenced only transitively by test", StringComparison.OrdinalIgnoreCase)) return "test_only_transitive";
        if (reason.StartsWith("Referenced only by test", StringComparison.OrdinalIgnoreCase)) return "test_only";

        var idx = reason.IndexOf("by ", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var rest = reason[(idx + 3)..];
            var space = rest.IndexOf(' ');
            if (space > 0 && int.TryParse(rest[..space], out var count))
            {
                return $"unreachable_island({count})";
            }
        }

        return reason;
    }
}

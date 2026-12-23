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

        bool MatchesProject(string? typeId)
        {
            if (string.IsNullOrWhiteSpace(project) || graph is null) return true;
            var proj = typeId is not null ? graph.FindNode(typeId)?.ProjectName : null;
            return proj is not null && (proj.Equals(project, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(proj, project));
        }

        bool MatchesService(string? typeId)
        {
            if (string.IsNullOrWhiteSpace(serviceType)) return true;
            return typeId is not null &&
                   (typeId.Contains(serviceType, StringComparison.OrdinalIgnoreCase) ||
                    GlobMatcher.IsMatch(typeId, serviceType));
        }

        ServiceLifetimeKind? parsedLifetimeFilter = null;
        if (!string.IsNullOrWhiteSpace(lifetime) && Enum.TryParse<ServiceLifetimeKind>(lifetime.Trim(), ignoreCase: true, out var parsedLifetime))
        {
            parsedLifetimeFilter = parsedLifetime;
        }

        var filteredRegs = report.Registrations.AsEnumerable();
        if (parsedLifetimeFilter.HasValue)
            filteredRegs = filteredRegs.Where(r => r.Lifetime == parsedLifetimeFilter.Value);
        if (!string.IsNullOrWhiteSpace(project))
            filteredRegs = filteredRegs.Where(r =>
                (r.ProjectName is not null && (r.ProjectName.Equals(project, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, project))) ||
                (graph is not null && (MatchesProject(r.ServiceTypeId) || MatchesProject(r.ImplementationTypeId))));
        if (!string.IsNullOrWhiteSpace(serviceType))
            filteredRegs = filteredRegs.Where(r => MatchesService(r.ServiceTypeId) || MatchesService(r.ImplementationTypeId));

        var matchedRegs = filteredRegs.ToList();
        var hasFilters = !string.IsNullOrWhiteSpace(lifetime) || !string.IsNullOrWhiteSpace(project) || !string.IsNullOrWhiteSpace(serviceType);

        var lifetimeCounts = new
        {
            singleton = report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
            scoped = report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
            transient = report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
        };

        var matchedLifetimeCounts = hasFilters
            ? new
            {
                singleton = matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                scoped = matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                transient = matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
            }
            : null;

        var topProjects = report.Registrations
            .Where(r => !string.IsNullOrWhiteSpace(r.ProjectName))
            .GroupBy(r => r.ProjectName!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .Select(g => new { project = g.Key, count = g.Count() })
            .ToList();

        var matchedTopProjects = hasFilters
            ? matchedRegs
                .Where(r => !string.IsNullOrWhiteSpace(r.ProjectName))
                .GroupBy(r => r.ProjectName!, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .Select(g => new { project = g.Key, count = g.Count() })
                .ToList()
            : null;

        HashSet<string>? projectRegisteredTypes = null;
        if (!string.IsNullOrWhiteSpace(project))
        {
            projectRegisteredTypes = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in report.Registrations)
            {
                if (r.ProjectName is not null &&
                    (r.ProjectName.Equals(project, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, project)))
                {
                    projectRegisteredTypes.Add(r.ServiceTypeId);
                    projectRegisteredTypes.Add(r.ImplementationTypeId);
                }
            }
        }

        var matchedCaptives = report.CaptiveDependencies
            .Where(c => string.IsNullOrWhiteSpace(project) ||
                        MatchesProject(c.ConsumerTypeId) ||
                        MatchesProject(c.DependencyTypeId) ||
                        MatchesProject(c.ResolvedImplementationTypeId) ||
                        (projectRegisteredTypes is not null &&
                         (projectRegisteredTypes.Contains(c.ConsumerTypeId) ||
                          projectRegisteredTypes.Contains(c.DependencyTypeId) ||
                          projectRegisteredTypes.Contains(c.ResolvedImplementationTypeId))))
            .Where(c => string.IsNullOrWhiteSpace(serviceType) ||
                        MatchesService(c.ConsumerTypeId) ||
                        MatchesService(c.DependencyTypeId) ||
                        MatchesService(c.ResolvedImplementationTypeId))
            .Where(c => !parsedLifetimeFilter.HasValue ||
                        c.ConsumerLifetime == parsedLifetimeFilter.Value ||
                        c.DependencyLifetime == parsedLifetimeFilter.Value ||
                        (parsedLifetimeFilter.Value == ServiceLifetimeKind.Transient &&
                         c.DependencyPath.Contains("(Transient)", StringComparison.Ordinal)))
            .ToList();

        var captive = summaryOnly || (onlyUnregistered && !onlyCaptive)
            ? null
            : matchedCaptives.Select(c => new
            {
                consumerTypeId = c.ConsumerTypeId,
                consumerLifetime = c.ConsumerLifetime,
                dependencyTypeId = c.DependencyTypeId,
                dependencyLifetime = c.DependencyLifetime,
                resolvedImplementationTypeId = c.ResolvedImplementationTypeId,
                dependencyPath = c.DependencyPath,
                location = c.Location?.ToShortString()
            }).ToList();

        var filteredSingles = report.SingleImplementationInterfaces.AsEnumerable();
        if (onlyUnregistered)
            filteredSingles = filteredSingles.Where(s => !s.IsDiRegistered);
        if (!string.IsNullOrWhiteSpace(project))
            filteredSingles = filteredSingles.Where(s => MatchesProject(s.InterfaceTypeId) || MatchesProject(s.ImplementationTypeId));
        if (!string.IsNullOrWhiteSpace(serviceType))
            filteredSingles = filteredSingles.Where(s =>
                s.InterfaceTypeId.Contains(serviceType, StringComparison.OrdinalIgnoreCase) ||
                s.ImplementationTypeId.Contains(serviceType, StringComparison.OrdinalIgnoreCase) ||
                GlobMatcher.IsMatch(s.InterfaceTypeId, serviceType) ||
                GlobMatcher.IsMatch(s.ImplementationTypeId, serviceType));
        var matchedSingles = filteredSingles.ToList();

        var singleImpls = summaryOnly || onlyCaptive
            ? null
            : matchedSingles
                .Skip(safeOffset)
                .Take(safeLimit)
                .Select(s => new
                {
                    interfaceTypeId = s.InterfaceTypeId,
                    implementationTypeId = s.ImplementationTypeId,
                    isDiRegistered = s.IsDiRegistered,
                    consumerCount = s.ConsumerCount,
                    isCrossProject = s.IsCrossProject,
                    interfaceProject = s.IsCrossProject ? s.InterfaceProjectName : null,
                    implementationProject = s.IsCrossProject ? s.ImplementationProjectName : null,
                    location = s.Location?.ToShortString()
                })
                .ToList();

        var singleTruncated = singleImpls is not null && (safeOffset + singleImpls.Count < matchedSingles.Count);
        var registrations = !summaryOnly && !onlyCaptive && includeRegistrations
            ? matchedRegs
                .Skip(safeOffset)
                .Take(safeLimit)
                .Select(r => new
                {
                    serviceTypeId = r.ServiceTypeId,
                    implementationTypeId = r.ImplementationTypeId,
                    lifetime = r.Lifetime,
                    serviceKey = r.ServiceKey,
                    registeredBy = r.RegisteredByTypeId,
                    project = r.ProjectName,
                    location = r.Location?.ToShortString()
                })
                .ToList()
            : null;
        var regsTruncated = registrations is not null && (safeOffset + registrations.Count < matchedRegs.Count);

        return new
        {
            registrationCount = report.RegistrationCount,
            matchedRegistrationCount = hasFilters ? (int?)matchedRegs.Count : null,
            lifetimeCounts,
            matchedLifetimeCounts,
            topProjects = !summaryOnly && topProjects.Count > 0 ? topProjects : null,
            matchedTopProjects = !summaryOnly && matchedTopProjects is { Count: > 0 } ? matchedTopProjects : null,
            captiveDependencyCount = report.CaptiveDependencyCount,
            matchedCaptiveDependencyCount = hasFilters ? (int?)matchedCaptives.Count : null,
            singleImplementationCount = report.SingleImplementationCount,
            matchedSingleImplementationCount = (onlyUnregistered || !string.IsNullOrWhiteSpace(serviceType) || !string.IsNullOrWhiteSpace(project)) ? (int?)matchedSingles.Count : null,
            offset = safeOffset > 0 ? (int?)safeOffset : null,
            nextOffset = (singleTruncated || regsTruncated) ? (int?)(safeOffset + safeLimit) : null,
            returnedSingleImplementationCount = singleImpls?.Count,
            singleImplementationsTruncated = singleTruncated ? (bool?)true : null,
            registrationsIncluded = includeRegistrations && !summaryOnly && !onlyCaptive,
            returnedRegistrationCount = registrations?.Count,
            registrationsTruncated = regsTruncated ? (bool?)true : null,
            truncated = singleTruncated || regsTruncated,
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
        var paged = summaryOnly ? [] : report.Candidates.Skip(safeOffset).Take(limit).ToList();
        var truncated = !summaryOnly && (safeOffset + paged.Count < report.UnreferencedCount);

        static object ProjectCandidate(DeadCodeCandidate c) => new
        {
            name = c.FullName,
            nodeId = string.Equals(c.NodeId, c.FullName, StringComparison.Ordinal) ? null : c.NodeId,
            project = c.ProjectName,
            accessibility = c.Accessibility,
            reason = CompactDeadCodeReason(c.Reason),
            location = c.Location?.ToShortString()
        };

        var candidates = summaryOnly ? null : paged.Select(ProjectCandidate).ToList();
        var testOnlyLimit = Math.Min(limit, 25);
        var testOnlyCandidates = !summaryOnly && !includeTestOnly && safeOffset == 0 && report.TestOnlyCandidates is { Count: > 0 }
            ? report.TestOnlyCandidates.Take(testOnlyLimit).Select(ProjectCandidate).ToList()
            : null;

        var note = report.Note;
        if (!includeTestOnly && report.TestOnlyCount is > 0 &&
            (string.IsNullOrWhiteSpace(note) || !note.Contains("includeTestOnly", StringComparison.OrdinalIgnoreCase)))
        {
            const string hint = "Pass includeTestOnly: true to include test-only symbols in candidates.";
            note = string.IsNullOrWhiteSpace(note) ? hint : $"{note} {hint}";
        }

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

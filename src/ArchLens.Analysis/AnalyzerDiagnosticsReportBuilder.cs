using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class AnalyzerDiagnosticsReportBuilder
{
    private static readonly HashSet<string> ArchitecturalCuratedRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "CA1001", "CA1063", "CA1502", "CA1506", "CA1806", "CA1816",
        "CA2000", "CA2012", "CA2016", "CA2213", "CA2215", "CA2216", "CA2245",
        "CA2300", "CA2301", "CA2310", "CA2311", "CA2326",
        "CA5350", "CA5351", "CA5359", "CA5394"
    };

    private static readonly HashSet<string> ArchitecturalNoisyRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "CA1068", "CA1848", "CA1822", "CA1859", "CA1873", "CA1062", "CA1707", "CA2007",
        "RS0016", "RS0017", "RS0022", "RS0024", "RS0025", "RS0026", "RS0027", "RS0036", "RS0037", "RS0041"
    };

    public static AnalyzerDiagnosticsReport Build(
        CodeGraph graph,
        IReadOnlyList<string>? categories = null,
        int maxItems = 100,
        RuleSeverity? minSeverity = null,
        string? filterPattern = null,
        bool excludeDegradedProjects = true,
        bool elevated = false,
        int? maxPerRule = null,
        IReadOnlySet<string>? excludeRules = null,
        string? profile = null)
    {
        var normalizedProfile = NormalizeProfile(profile);
        var excludeRuleSet = excludeRules is { Count: > 0 }
            ? new HashSet<string>(excludeRules.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;
        var filter = categories is { Count: > 0 } &&
                     !categories.Any(c => c.Equals("all", StringComparison.OrdinalIgnoreCase) || c == "*")
            ? categories.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        ValidateRequestedCategories(graph, categories, filter);

        var degradedSet = excludeDegradedProjects &&
                          graph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } dl }
            ? dl.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        var typeSpansByFile = BuildTypeSpansByFile(graph, filterPattern);
        var filterHasPathSep = !string.IsNullOrWhiteSpace(filterPattern) &&
            (filterPattern.Contains('/') || filterPattern.Contains('\\'));
        var normalizedRelFilterPath = NormalizeRelativeFilterPath(graph.RootPath, filterPattern);

        var inScopeBeforeFilter = graph.AnalyzerDiagnostics
            .Where(d => filter is null || filter.Contains(d.Category))
            .Where(d => degradedSet is null || d.ProjectName is null || !degradedSet.Contains(d.ProjectName))
            .ToList();

        var normalizedGlobFilter = filterPattern?.Replace('\\', '/');
        var matchingScope = inScopeBeforeFilter
            .Where(d => MatchesScope(d, filterPattern, normalizedGlobFilter, normalizedRelFilterPath, filterHasPathSep, typeSpansByFile))
            .ToList();

        var afterExcludes = excludeRuleSet is { Count: > 0 }
            ? matchingScope.Where(d => !excludeRuleSet.Contains(d.Id)).ToList()
            : matchingScope;

        var (matchingProfile, filteredOutByProfile) = ApplyProfileFilter(afterExcludes, normalizedProfile, filterPattern);

        var afterSeverity = matchingProfile
            .Where(d => !minSeverity.HasValue || d.Severity >= minSeverity.Value)
            .ToList();
        var hiddenBySeverity = matchingProfile.Count - afterSeverity.Count;

        var filtered = normalizedProfile == "architectural"
            ? afterSeverity
                .OrderByDescending(d => d.Severity)
                .ThenByDescending(d => ArchitecturalCuratedRules.Contains(d.Id))
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ThenBy(d => d.Location?.FilePath, StringComparer.Ordinal)
                .ToList()
            : afterSeverity
                .OrderByDescending(d => d.Severity)
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ThenBy(d => d.Location?.FilePath, StringComparer.Ordinal)
                .ToList();

        var analyzersLoaded = graph.AnalyzersLoadedCount;
        var note = BuildNote(graph, analyzersLoaded, filterPattern, matchingScope.Count, inScopeBeforeFilter.Count,
            filtered.Count, matchingProfile.Count, filteredOutByProfile, hiddenBySeverity, minSeverity, elevated);

        var ruleSummary = BuildRuleSummary(filtered);
        var byCategory = filtered
            .GroupBy(d => string.IsNullOrWhiteSpace(d.Category) ? "(uncategorized)" : d.Category, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.First().Category is { Length: > 0 } c ? c : "(uncategorized)",
                g => g.Count(),
                StringComparer.OrdinalIgnoreCase);

        var byProject = filtered
            .GroupBy(d => string.IsNullOrWhiteSpace(d.ProjectName) ? "(unspecified)" : d.ProjectName, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.First().ProjectName is { Length: > 0 } p ? p : "(unspecified)",
                g => g.Count(),
                StringComparer.OrdinalIgnoreCase);

        var returnedDiagnostics = CapDiagnostics(filtered, Math.Max(1, maxItems), maxPerRule);
        var distinctCats = ResolveOutputCategories(graph, categories, filter, filtered);

        return new AnalyzerDiagnosticsReport(
            TotalDiagnostics: filtered.Count,
            ErrorCount: filtered.Count(d => d.Severity == RuleSeverity.Error),
            WarningCount: filtered.Count(d => d.Severity == RuleSeverity.Warning),
            InfoCount: filtered.Count(d => d.Severity == RuleSeverity.Info),
            Truncated: filtered.Count > returnedDiagnostics.Count,
            Categories: distinctCats,
            Diagnostics: returnedDiagnostics,
            HiddenBySeverityCount: hiddenBySeverity > 0 ? hiddenBySeverity : null,
            AnalyzersLoaded: analyzersLoaded,
            Note: note,
            RuleSummary: ruleSummary,
            ByCategory: byCategory,
            ByProject: byProject,
            Profile: normalizedProfile);
    }

    private static string? NormalizeProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
        {
            return null;
        }

        return profile.Trim().ToLowerInvariant() switch
        {
            "architectural" or "arch" => "architectural",
            "project" or "default" => "project",
            "all" => "all",
            _ => throw new ArgumentException(
                $"Unknown analyzer profile '{profile}'. Supported profiles: 'architectural', 'project', 'all'.",
                nameof(profile))
        };
    }

    private static void ValidateRequestedCategories(CodeGraph graph, IReadOnlyList<string>? categories, HashSet<string>? filter)
    {
        if (filter is null ||
            graph.AnalyzersLoadedCount is not > 0 ||
            graph.AvailableAnalyzerCategories is not { Count: > 0 } availableCategories)
        {
            return;
        }

        var availableSet = availableCategories.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = categories!
            .Where(c => !string.IsNullOrWhiteSpace(c) && !availableSet.Contains(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unknown.Count > 0)
        {
            var label = unknown.Count == 1 ? "category" : "categories";
            throw new ArgumentException(
                $"Unknown analyzer {label}: {string.Join(", ", unknown.Select(c => $"'{c}'"))}. " +
                $"Available categories from loaded analyzers: {string.Join(", ", availableCategories)} (or 'all').");
        }
    }

    private static Dictionary<string, List<(string FullName, string? Namespace, int StartLine, int EndLine)>>? BuildTypeSpansByFile(
        CodeGraph graph,
        string? filterPattern)
    {
        if (string.IsNullOrWhiteSpace(filterPattern))
        {
            return null;
        }

        var typeSpansByFile = new Dictionary<string, List<(string, string?, int, int)>>(StringComparer.OrdinalIgnoreCase);
        void AddTypeSpan(string filePath, string fullName, string? ns, int startLine, int endLine)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            if (!typeSpansByFile.TryGetValue(filePath, out var list))
            {
                list = [];
                typeSpansByFile[filePath] = list;
            }
            list.Add((fullName, ns, startLine, endLine));
        }

        foreach (var t in graph.GetNodes(NodeKind.Type))
        {
            if (t.Metadata is not null &&
                t.Metadata.TryGetValue(MetadataKeys.DeclarationSpans, out var rawSpans) &&
                !string.IsNullOrWhiteSpace(rawSpans))
            {
                var parsedAny = false;
                foreach (var entry in rawSpans.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = entry.Split('|');
                    if (parts.Length == 3 &&
                        int.TryParse(parts[1], out var sLine) &&
                        int.TryParse(parts[2], out var eLine))
                    {
                        AddTypeSpan(parts[0], t.FullName, t.Namespace, sLine, eLine);
                        parsedAny = true;
                    }
                }
                if (parsedAny) continue;
            }

            var fp = t.Location?.FilePath;
            if (string.IsNullOrWhiteSpace(fp)) continue;
            var startLine = t.Location!.Line;
            var endLine = t.LineCount > 0 ? startLine + t.LineCount - 1 : int.MaxValue;
            AddTypeSpan(fp, t.FullName, t.Namespace, startLine, endLine);
        }

        return typeSpansByFile;
    }

    private static string? NormalizeRelativeFilterPath(string? rootPath, string? filterPattern)
    {
        if (string.IsNullOrWhiteSpace(filterPattern) ||
            filterPattern.Contains('*') || filterPattern.Contains('?') ||
            !Path.IsPathRooted(filterPattern) ||
            string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        try
        {
            var rel = Path.GetRelativePath(rootPath, Path.GetFullPath(filterPattern)).Replace('\\', '/');
            return rel.StartsWith("..", StringComparison.Ordinal) ? null : rel;
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesScope(
        AnalyzerDiagnostic d,
        string? filterPattern,
        string? normalizedGlobFilter,
        string? normalizedRelFilterPath,
        bool filterHasPathSep,
        Dictionary<string, List<(string FullName, string? Namespace, int StartLine, int EndLine)>>? typeSpansByFile)
    {
        if (string.IsNullOrWhiteSpace(filterPattern)) return true;
        if (GlobMatcher.IsMatch(d.Id, filterPattern)) return true;
        if (d.Location?.FilePath is { } fp &&
            (GlobMatcher.IsMatch(fp, normalizedGlobFilter!) ||
             (normalizedRelFilterPath is not null && fp.Equals(normalizedRelFilterPath, StringComparison.OrdinalIgnoreCase)) ||
             (!filterHasPathSep && GlobMatcher.IsMatch(Path.GetFileName(fp), filterPattern))))
        {
            return true;
        }
        if (d.ProjectName is { } pn && GlobMatcher.IsMatch(pn, filterPattern)) return true;

        if (typeSpansByFile is null || d.Location?.FilePath is not { } sfp ||
            !typeSpansByFile.TryGetValue(sfp, out var spans))
        {
            return false;
        }

        var diagLine = d.Location.Line;
        if (diagLine > 0)
        {
            var containing = spans.Where(s => diagLine >= s.StartLine && diagLine <= s.EndLine).ToList();
            if (containing.Count > 0)
            {
                return containing.Any(s =>
                    GlobMatcher.IsMatch(s.FullName, filterPattern) ||
                    (!string.IsNullOrWhiteSpace(s.Namespace) && GlobMatcher.IsMatch(s.Namespace, filterPattern)));
            }
        }

        return spans.Any(s =>
            (!string.IsNullOrWhiteSpace(s.Namespace) && GlobMatcher.IsMatch(s.Namespace, filterPattern)) ||
            (diagLine <= 0 && GlobMatcher.IsMatch(s.FullName, filterPattern)));
    }

    private static (List<AnalyzerDiagnostic> Matched, int FilteredOut) ApplyProfileFilter(
        List<AnalyzerDiagnostic> diagnostics,
        string? normalizedProfile,
        string? filterPattern)
    {
        if (normalizedProfile != "architectural")
        {
            return (diagnostics, 0);
        }

        var trimmedFilter = filterPattern?.Trim();
        var matching = new List<AnalyzerDiagnostic>(diagnostics.Count);
        var filteredOut = 0;
        foreach (var d in diagnostics)
        {
            var isExplicitlyRequested = !string.IsNullOrWhiteSpace(trimmedFilter) &&
                d.Id.Equals(trimmedFilter, StringComparison.OrdinalIgnoreCase);
            if (!isExplicitlyRequested && IsNoisyArchitecturalDiagnostic(d))
            {
                filteredOut++;
                continue;
            }

            var isCurated = ArchitecturalCuratedRules.Contains(d.Id);
            var isBuiltInMicrosoftRule =
                d.Id.StartsWith("CA", StringComparison.OrdinalIgnoreCase) ||
                d.Id.StartsWith("IDE", StringComparison.OrdinalIgnoreCase);

            if (isExplicitlyRequested || isCurated || d.Severity == RuleSeverity.Error || !isBuiltInMicrosoftRule)
            {
                matching.Add(d);
            }
            else
            {
                filteredOut++;
            }
        }

        return (matching, filteredOut);
    }

    private static bool IsNoisyArchitecturalDiagnostic(AnalyzerDiagnostic d)
    {
        if (ArchitecturalNoisyRules.Contains(d.Id)) return true;
        if (d.Id.StartsWith("RS00", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(d.Category, "ApiDesign", StringComparison.OrdinalIgnoreCase)) return true;
        if (d.Id.StartsWith("SA", StringComparison.OrdinalIgnoreCase) ||
            d.Id.StartsWith("SX", StringComparison.OrdinalIgnoreCase)) return true;
        return d.Id.StartsWith("RCS", StringComparison.OrdinalIgnoreCase) &&
               d.Severity != RuleSeverity.Error &&
               (string.Equals(d.Category, "Style", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.Category, "Formatting", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.Category, "Readability", StringComparison.OrdinalIgnoreCase));
    }

    private static string? BuildNote(
        CodeGraph graph,
        int? analyzersLoaded,
        string? filterPattern,
        int matchingScopeCount,
        int inScopeBeforeFilterCount,
        int filteredCount,
        int matchingProfileCount,
        int filteredOutByProfile,
        int hiddenBySeverity,
        RuleSeverity? minSeverity,
        bool elevated)
    {
        if (graph.Projects.Count == 0 && (graph.LoadStatus is { ProjectsExpected: 0 } || graph.ExcludedTestProjectCount > 0))
        {
            return graph.ExcludedTestProjectCount > 0
                ? $"0 non-test projects were loaded ({graph.ExcludedTestProjectCount} test project(s) excluded). Pass includeTests: true (--include-tests) to analyze test projects."
                : "0 projects were loaded in this workspace (nothing to analyze).";
        }
        if (analyzersLoaded == 0)
        {
            return "No Roslyn analyzer references were found in project metadata. Enable <AnalysisLevel>latest-recommended</AnalysisLevel> or reference Microsoft.CodeAnalysis.NetAnalyzers / Roslynator in the project to get diagnostics.";
        }
        if (!string.IsNullOrWhiteSpace(filterPattern) && matchingScopeCount == 0 && inScopeBeforeFilterCount > 0)
        {
            return $"0 diagnostics matched filter '{filterPattern}' (out of {inScopeBeforeFilterCount} in scope; filter matches rule ID, project name, file path, or owning type/namespace).";
        }
        if (filteredCount == 0 && matchingProfileCount == 0 && filteredOutByProfile > 0)
        {
            return $"0 diagnostics matched profile='architectural' ({filteredOutByProfile} noisy or non-architectural diagnostic(s) filtered out). Pass profile='all' to inspect all diagnostics.";
        }
        if (hiddenBySeverity > 0 && minSeverity.HasValue)
        {
            return elevated
                ? $"{hiddenBySeverity} lower-severity diagnostic(s) hidden by minSeverity={minSeverity.Value.ToString().ToLowerInvariant()}. Lower --min-severity info (MCP: minSeverity='info') to include them."
                : $"{hiddenBySeverity} lower-severity diagnostic(s) hidden by minSeverity={minSeverity.Value.ToString().ToLowerInvariant()}. Pass --min-severity info (MCP: minSeverity='info') to include them, or --elevate-warnings (MCP: elevateToWarning: true) to also evaluate Info/suppressed rules.";
        }
        if (filteredCount == 0 && analyzersLoaded is > 0)
        {
            return elevated
                ? "0 diagnostics matched the requested categories/severity (with warning elevation already enabled)."
                : "0 enabled diagnostics matched the requested categories/severity. Some loaded analyzer rules are Info/Hidden or suppressed by default; pass --elevate-warnings (MCP: elevateToWarning: true) to evaluate them.";
        }
        return null;
    }

    private static List<AnalyzerRuleSummary> BuildRuleSummary(List<AnalyzerDiagnostic> filtered) =>
        filtered
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var maxSev = g.Max(d => d.Severity);
                var title = g.Select(d => d.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? first.Id;
                var category = g.Select(d => d.Category).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? string.Empty;
                var projectCount = g.Select(d => d.ProjectName)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                var samples = g.Select(d => d.Location)
                    .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.FilePath))
                    .Distinct()
                    .Take(3)
                    .Select(l => l!)
                    .ToList();
                return new AnalyzerRuleSummary(first.Id, title, category, maxSev, g.Count(), projectCount, samples);
            })
            .OrderByDescending(s => s.Severity)
            .ThenByDescending(s => s.Count)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();

    private static List<AnalyzerDiagnostic> CapDiagnostics(List<AnalyzerDiagnostic> filtered, int clamped, int? maxPerRule)
    {
        if (maxPerRule is not > 0)
        {
            return filtered.Take(clamped).ToList();
        }

        var cap = maxPerRule.Value;
        var perRuleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var returned = new List<AnalyzerDiagnostic>(Math.Min(filtered.Count, clamped));
        foreach (var d in filtered)
        {
            var seen = perRuleCounts.GetValueOrDefault(d.Id, 0);
            if (seen >= cap) continue;
            perRuleCounts[d.Id] = seen + 1;
            returned.Add(d);
            if (returned.Count >= clamped) break;
        }
        return returned;
    }

    private static List<string> ResolveOutputCategories(
        CodeGraph graph,
        IReadOnlyList<string>? categories,
        HashSet<string>? filter,
        List<AnalyzerDiagnostic> filtered)
    {
        if (filter is not null)
        {
            return filter.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        }

        var requestedAll = categories is { Count: > 0 } &&
            categories.Any(c => c.Equals("all", StringComparison.OrdinalIgnoreCase) || c == "*");
        if (!requestedAll)
        {
            return ["Design", "Maintainability", "Performance"];
        }

        return graph.AvailableAnalyzerCategories is { Count: > 0 } avail
            ? avail.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList()
            : filtered.Select(d => d.Category).Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
    }
}

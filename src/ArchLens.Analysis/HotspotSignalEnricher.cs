using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HotspotSignalEnricher
{
    public static List<NodeMetrics> Enrich(
        CodeGraph graph,
        NodeKind scope,
        List<NodeMetrics> items,
        HotspotSignalSet? signals)
    {
        if (signals is null)
        {
            return items;
        }

        var fileChurn = signals.FileChurn;
        var fileCoverage = signals.FileCoverage;
        if (fileChurn is null && fileCoverage is null)
        {
            return items;
        }

        var churnMap = fileChurn is null
            ? null
            : new NormalizedSignalMap<GitFileChurn>(fileChurn, graph.RootPath);
        var coverageMap = fileCoverage is null
            ? null
            : new NormalizedSignalMap<FileCoverageInfo>(fileCoverage, graph.RootPath);
        var typesByNamespace = scope == NodeKind.Namespace ? BuildTypesByNamespace(graph) : null;

        var result = new List<NodeMetrics>(items.Count);
        foreach (var item in items)
        {
            if (scope == NodeKind.Namespace)
            {
                var types = typesByNamespace!.GetValueOrDefault(item.Name);
                result.Add(EnrichNamespace(graph, item, types, churnMap, coverageMap));
            }
            else
            {
                result.Add(EnrichSingle(graph, item, churnMap, coverageMap));
            }
        }

        return result;
    }

    private static NodeMetrics EnrichSingle(
        CodeGraph graph,
        NodeMetrics item,
        NormalizedSignalMap<GitFileChurn>? churnMap,
        NormalizedSignalMap<FileCoverageInfo>? coverageMap)
    {
        var location = NormalizePath(item.Location?.FilePath, graph.RootPath);
        int? gitCommits = item.GitCommits;
        int? gitChurnLines = item.GitChurnLines;
        double? coverageRate = item.CoverageRate;

        if (churnMap is not null)
        {
            if (churnMap.TryMatch(location, out var churn))
            {
                gitCommits = churn.Commits;
                gitChurnLines = churn.LinesAdded + churn.LinesDeleted;
            }
            else
            {
                gitCommits = 0;
                gitChurnLines = 0;
            }
        }

        if (coverageMap is not null && coverageMap.TryMatch(location, out var coverage))
        {
            coverageRate = coverage.LineRate;
        }

        return UpdateMetrics(item, gitCommits, gitChurnLines, coverageRate);
    }

    private static NodeMetrics EnrichNamespace(
        CodeGraph graph,
        NodeMetrics item,
        List<CodeNode>? types,
        NormalizedSignalMap<GitFileChurn>? churnMap,
        NormalizedSignalMap<FileCoverageInfo>? coverageMap)
    {
        var filePaths = GetDistinctNormalizedFilePaths(graph, types);
        int? gitCommits = item.GitCommits;
        int? gitChurnLines = item.GitChurnLines;
        double? coverageRate = item.CoverageRate;

        if (churnMap is not null)
        {
            var commits = 0;
            var churnLines = 0;
            foreach (var filePath in filePaths)
            {
                if (churnMap.TryMatch(filePath, out var churn))
                {
                    commits += churn.Commits;
                    churnLines += churn.LinesAdded + churn.LinesDeleted;
                }
            }
            gitCommits = commits;
            gitChurnLines = churnLines;
        }

        if (coverageMap is not null)
        {
            long coveredLines = 0;
            long totalLines = 0;
            double fallbackRateSum = 0;
            var fallbackCount = 0;
            foreach (var filePath in filePaths)
            {
                if (coverageMap.TryMatch(filePath, out var coverage))
                {
                    if (coverage.TotalLines > 0)
                    {
                        coveredLines += coverage.CoveredLines;
                        totalLines += coverage.TotalLines;
                    }
                    else
                    {
                        fallbackRateSum += coverage.LineRate;
                        fallbackCount++;
                    }
                }
            }
            if (totalLines > 0)
            {
                coverageRate = (double)coveredLines / totalLines;
            }
            else if (fallbackCount > 0)
            {
                coverageRate = fallbackRateSum / fallbackCount;
            }
        }

        return UpdateMetrics(item, gitCommits, gitChurnLines, coverageRate);
    }

    private static NodeMetrics UpdateMetrics(
        NodeMetrics item,
        int? gitCommits,
        int? gitChurnLines,
        double? coverageRate)
    {
        var hotspotScore = item.HotspotScore;
        if (gitCommits.HasValue || coverageRate.HasValue)
        {
            hotspotScore = ComputeHotspotScore(item, gitCommits, coverageRate);
        }

        return item with
        {
            GitCommits = gitCommits,
            GitChurnLines = gitChurnLines,
            CoverageRate = coverageRate,
            HotspotScore = hotspotScore
        };
    }

    private static double ComputeHotspotScore(
        NodeMetrics item,
        int? gitCommits,
        double? coverageRate)
    {
        var complexityBasis = item.Kind == NodeKind.Method
            ? Math.Max(item.CognitiveComplexity, item.CyclomaticComplexity)
            : Math.Max(item.MaxMethodCognitiveComplexity, item.MaxMethodComplexity);
        var lcomFactor = item.Kind == NodeKind.Type && item.Lcom4 > 1
            ? 1.0 + 0.15 * Math.Min(item.Lcom4 - 1, 10)
            : 1.0;
        var coverageRisk = coverageRate.HasValue
            ? 1.0 + (1.0 - Math.Clamp(coverageRate.Value, 0.0, 1.0))
            : 1.0;

        return gitCommits.HasValue
            ? Math.Round(complexityBasis * lcomFactor * gitCommits.Value * coverageRisk, 2)
            : Math.Round(complexityBasis * lcomFactor * coverageRisk, 2);
    }

    private static Dictionary<string, List<CodeNode>> BuildTypesByNamespace(CodeGraph graph)
    {
        var result = new Dictionary<string, List<CodeNode>>(StringComparer.Ordinal);
        foreach (var type in graph.GetNodes(NodeKind.Type))
        {
            if (string.IsNullOrWhiteSpace(type.Namespace))
            {
                continue;
            }

            if (!result.TryGetValue(type.Namespace!, out var list))
            {
                list = [];
                result[type.Namespace!] = list;
            }
            list.Add(type);
        }
        return result;
    }

    private static List<string> GetDistinctNormalizedFilePaths(
        CodeGraph graph,
        List<CodeNode>? types)
    {
        if (types is null)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var type in types)
        {
            var normalized = NormalizePath(type.Location?.FilePath, graph.RootPath);
            if (normalized.Length > 0 && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }
        return result;
    }

    private static string NormalizePath(string? path, string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (IsAbsolutePath(normalized))
        {
            var root = NormalizeRootPath(rootPath);
            if (root.Length > 0 && normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized[(root.Length + 1)..];
            }
            else if (root.Length == 0 && !string.IsNullOrWhiteSpace(rootPath) && normalized.StartsWith('/'))
            {
                normalized = normalized[1..];
            }
        }

        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }

    private static string NormalizeRootPath(string? rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            return string.Empty;
        }

        var normalized = rootPath.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        return normalized.TrimEnd('/');
    }

    private static bool IsAbsolutePath(string path) =>
        path.StartsWith('/') ||
        (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':');

    private sealed class NormalizedSignalMap<T>
        where T : class
    {
        private readonly Dictionary<string, T> _byPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly string _rootPath;

        public NormalizedSignalMap(IReadOnlyDictionary<string, T> source, string? rootPath)
        {
            _rootPath = rootPath ?? string.Empty;
            foreach (var (path, value) in source)
            {
                var normalized = NormalizePath(path, _rootPath);
                if (normalized.Length > 0 && value is not null)
                {
                    _byPath[normalized] = value;
                }
            }
        }

        public bool TryMatch(string normalizedLocation, out T value)
        {
            if (normalizedLocation.Length == 0)
            {
                value = default!;
                return false;
            }

            if (_byPath.TryGetValue(normalizedLocation, out var exact))
            {
                value = exact;
                return true;
            }

            if (IsAbsolutePath(normalizedLocation))
            {
                value = default!;
                return false;
            }

            var suffix = "/" + normalizedLocation;
            T? match = null;
            var matchCount = 0;
            foreach (var (key, candidate) in _byPath)
            {
                if (!key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                match = candidate;
                matchCount++;
                if (matchCount > 1)
                {
                    break;
                }
            }

            if (matchCount == 1 && match is not null)
            {
                value = match;
                return true;
            }

            value = default!;
            return false;
        }
    }
}

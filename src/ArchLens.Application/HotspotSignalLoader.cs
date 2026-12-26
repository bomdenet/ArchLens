using ArchLens.Model;
using ArchLens.Runtime;

namespace ArchLens.Application;

public static class HotspotSignalLoader
{
    public const int DefaultGitDays = 90;

    public static bool RequiresGitChurn(string? sortBy) =>
        NormalizeSortBy(sortBy) is "churn" or "git_churn" or "churn_complexity" or "risk" or "hotspot";

    public static bool RequiresCoverage(string? sortBy) =>
        NormalizeSortBy(sortBy) is "coverage" or "low_coverage";

    public static async Task<(HotspotSignalSet? Signals, string? Warning)> LoadAsync(
        string rootPath,
        string? sortBy,
        int? gitDays,
        string? coverageFile,
        CancellationToken cancellationToken = default)
    {
        if (gitDays.HasValue && gitDays.Value < 1)
        {
            throw new ArgumentException("gitDays must be a positive integer.");
        }
        if (RequiresCoverage(sortBy) && string.IsNullOrWhiteSpace(coverageFile))
        {
            throw new ArgumentException(
                $"Metric '{sortBy}' requires a Cobertura or OpenCover XML coverage file (--coverage / coverageFile).");
        }

        var wantChurn = gitDays.HasValue || RequiresGitChurn(sortBy);
        var wantCoverage = !string.IsNullOrWhiteSpace(coverageFile);
        if (!wantChurn && !wantCoverage)
        {
            return (null, null);
        }

        var days = gitDays ?? DefaultGitDays;
        IReadOnlyDictionary<string, GitFileChurn>? churn = null;
        string? warning = null;
        if (wantChurn)
        {
            (churn, warning) = await GitChurnAnalyzer.CollectAsync(rootPath, days, cancellationToken).ConfigureAwait(false);
            if (warning is not null && churn.Count == 0 && !RequiresGitChurn(sortBy))
            {
                churn = null;
            }
        }

        IReadOnlyDictionary<string, FileCoverageInfo>? coverage = null;
        string? coveragePath = null;
        if (wantCoverage)
        {
            coveragePath = Path.GetFullPath(coverageFile!);
            coverage = CoverageReportParser.ParseFile(coveragePath, rootPath);
        }

        var signals = new HotspotSignalSet(
            churn,
            coverage,
            churn is not null ? days : null,
            coveragePath);
        return (signals, warning);
    }

    private static string NormalizeSortBy(string? sortBy) =>
        sortBy?.Trim().ToLowerInvariant() ?? string.Empty;
}

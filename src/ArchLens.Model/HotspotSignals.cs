namespace ArchLens.Model;

public sealed record GitFileChurn(int Commits, int LinesAdded, int LinesDeleted);

public sealed record FileCoverageInfo(double LineRate, int CoveredLines, int TotalLines);

public sealed record HotspotSignalSet(
    IReadOnlyDictionary<string, GitFileChurn>? FileChurn = null,
    IReadOnlyDictionary<string, FileCoverageInfo>? FileCoverage = null,
    int? GitWindowDays = null,
    string? CoveragePath = null);

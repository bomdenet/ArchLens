using System.Globalization;
using ArchLens.Model;

namespace ArchLens.Runtime;

public static class GitChurnAnalyzer
{
    private const int MinWindowDays = 1;
    private const int MaxWindowDays = 3650;

    public static async Task<(IReadOnlyDictionary<string, GitFileChurn> ChurnByFile, string? Warning)> CollectAsync(
        string rootPath,
        int sinceDays = 90,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return (EmptyChurn(), $"Git churn analysis skipped: directory '{rootPath}' does not exist.");
        }

        var days = Math.Clamp(sinceDays, MinWindowDays, MaxWindowDays);
        try
        {
            string[] args =
            [
                "-c",
                "core.quotepath=false",
                "log",
                "--no-merges",
                "--numstat",
                "--format=format:COMMIT",
                $"--since={days}.days",
                "--",
                "."
            ];
            var (exitCode, stdout, stderr) = await GitWorktreeBaselineExtractor.RunProcessAsync(
                "git",
                args,
                Path.GetFullPath(rootPath),
                TimeSpan.FromSeconds(30),
                cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"git exited with code {exitCode}." : stderr.Trim();
                ArchLensDiagnostics.Report("git-churn", $"Git churn analysis failed for '{rootPath}': {detail}");
                return (EmptyChurn(), $"Git churn analysis failed: {detail}");
            }
            return (ParseNumstatOutput(stdout), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("git-churn", $"Git churn analysis failed for '{rootPath}'.", ex);
            return (EmptyChurn(), $"Git churn analysis failed: {ex.Message}");
        }
    }

    private static IReadOnlyDictionary<string, GitFileChurn> EmptyChurn() =>
        new Dictionary<string, GitFileChurn>(StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyDictionary<string, GitFileChurn> ParseNumstatOutput(string stdout)
    {
        var accumulated = new Dictionary<string, (int Commits, int Added, int Deleted)>(StringComparer.OrdinalIgnoreCase);
        var seenInCommit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line == "COMMIT")
            {
                seenInCommit.Clear();
                continue;
            }
            if (!TryParseNumstatLine(line, out var added, out var deleted, out var filePath))
            {
                continue;
            }
            if (!IsSupportedSourceFile(filePath) || !seenInCommit.Add(filePath))
            {
                continue;
            }
            var current = accumulated.GetValueOrDefault(filePath);
            accumulated[filePath] = (current.Commits + 1, current.Added + added, current.Deleted + deleted);
        }

        return accumulated.ToDictionary(
            pair => pair.Key,
            pair => new GitFileChurn(pair.Value.Commits, pair.Value.Added, pair.Value.Deleted),
            StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryParseNumstatLine(string line, out int added, out int deleted, out string filePath)
    {
        added = 0;
        deleted = 0;
        filePath = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }
        var firstTab = line.IndexOf('\t');
        var secondTab = firstTab > 0 ? line.IndexOf('\t', firstTab + 1) : -1;
        if (firstTab <= 0 || secondTab <= firstTab + 1)
        {
            return false;
        }
        if (!TryParseCount(line[..firstTab], out added) || !TryParseCount(line[(firstTab + 1)..secondTab], out deleted))
        {
            return false;
        }
        var rawPath = line[(secondTab + 1)..].Trim();
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }
        filePath = NormalizePath(ResolveRenameDestination(rawPath));
        return filePath.Length > 0;
    }

    private static bool TryParseCount(string text, out int value)
    {
        if (text.Trim() == "-")
        {
            value = 0;
            return true;
        }
        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static string ResolveRenameDestination(string path)
    {
        const string arrow = " => ";
        var arrowIndex = path.IndexOf(arrow, StringComparison.Ordinal);
        if (arrowIndex < 0)
        {
            return path;
        }
        var destinationStart = arrowIndex + arrow.Length;
        var braceStart = path.LastIndexOf('{', arrowIndex);
        var braceEnd = path.IndexOf('}', destinationStart);
        var hasClosingBraceBeforeArrow = braceStart >= 0 && path.IndexOf('}', braceStart, arrowIndex - braceStart) >= 0;
        if (braceStart >= 0 && !hasClosingBraceBeforeArrow && braceEnd >= destinationStart)
        {
            return path[..braceStart] + path[destinationStart..braceEnd] + path[(braceEnd + 1)..];
        }
        return path[destinationStart..];
    }

    private static string NormalizePath(string path)
    {
        var normalized = path.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        return normalized;
    }

    private static bool IsSupportedSourceFile(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".razor", StringComparison.OrdinalIgnoreCase);
}

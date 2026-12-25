using ArchLens.Extraction.Roslyn;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class CliTargetResolver
{
    public static string ResolveTargetRoot(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return Directory.GetCurrentDirectory();
        }

        try
        {
            var resolved = RoslynCodeGraphExtractor.ResolveTargetFile(targetPath);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
            {
                return Path.GetDirectoryName(resolved) ?? Directory.GetCurrentDirectory();
            }
        }
        catch (Exception ex)
        {
            // Fall back to direct path directory when targetPath is not a Roslyn source target.
            ArchLensDiagnostics.Report("cli", $"Failed to resolve Roslyn source target '{targetPath}'; falling back to direct path resolution.", ex);
        }

        var full = Path.GetFullPath(targetPath);
        return Directory.Exists(full)
            ? full
            : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
    }
}

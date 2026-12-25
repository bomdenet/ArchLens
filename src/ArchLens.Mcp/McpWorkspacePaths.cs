using ArchLens.Extraction.Roslyn;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static class McpWorkspacePaths
{
    public static void EnsureRoslynBackendForGitRef(string path, string? backend)
    {
        if (!string.IsNullOrWhiteSpace(backend) &&
            (backend.Trim().Equals("il", StringComparison.OrdinalIgnoreCase) ||
             backend.Trim().Equals("metadata", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NotSupportedException(
                "diff with gitRef requires Roslyn source extraction (backend 'roslyn' or 'auto'): IL backend cannot extract baselines from git refs.");
        }

        EnsureSourceTargetForRoslynOnlyTool(path, "diff with gitRef", "git-ref baselines require a C# source target (.slnx, .sln, .csproj, or source directory)");
    }

    public static void EnsureRoslynBackendForAnalyzers(string path, string? backend, string featureName)
    {
        if (!string.IsNullOrWhiteSpace(backend) &&
            (backend.Trim().Equals("il", StringComparison.OrdinalIgnoreCase) ||
             backend.Trim().Equals("metadata", StringComparison.OrdinalIgnoreCase)))
        {
            throw new NotSupportedException(
                $"{featureName} requires Roslyn source extraction (backend 'roslyn' or 'auto'): IL backend does not run Roslyn DiagnosticAnalyzers.");
        }

        EnsureSourceTargetForRoslynOnlyTool(path, featureName, "Roslyn DiagnosticAnalyzers cannot run on compiled .dll/.exe binaries");
    }

    public static void EnsureSourceTargetForRoslynOnlyTool(string path, string featureName, string reason)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var verb = featureName.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
                   !featureName.EndsWith("analysis", StringComparison.OrdinalIgnoreCase)
            ? "require"
            : "requires";
        var full = Path.GetFullPath(path);
        if (File.Exists(full))
        {
            var ext = Path.GetExtension(full);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new NotSupportedException(
                    $"{featureName} {verb} a C# source target (.slnx, .sln, .csproj, or source directory): {reason}.");
            }
        }
        else if (Directory.Exists(full))
        {
            var hasSource = new RoslynCodeGraphExtractor().CanHandle(full);
            var hasBinaries = Directory.GetFiles(full, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
                              Directory.GetFiles(full, "*.exe", SearchOption.TopDirectoryOnly).Length > 0;
            if (!hasSource && hasBinaries)
            {
                throw new NotSupportedException(
                    $"{featureName} {verb} a C# source target (.slnx, .sln, .csproj, or source directory): {reason}.");
            }
        }
    }

    public static string ResolveTargetWorkspaceRoot(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return Directory.GetCurrentDirectory();
        }

        try
        {
            var resolvedTarget = RoslynCodeGraphExtractor.ResolveTargetFile(targetPath);
            if (!string.IsNullOrWhiteSpace(resolvedTarget) && File.Exists(resolvedTarget))
            {
                return Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
            }
        }
        catch (Exception ex)
        {
            // Fall back to direct path resolution when targetPath is non-Roslyn (e.g. binaries or synthetic tests)
            ArchLensDiagnostics.Report("mcp", $"Failed to resolve Roslyn source target '{targetPath}'; falling back to direct path resolution.", ex);
        }

        var full = Path.GetFullPath(targetPath);
        return Directory.Exists(full)
            ? full
            : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
    }

    public static string ResolveWorkspaceRulesPath(string rulesPath, string targetPath)
    {
        if (Path.IsPathRooted(rulesPath))
        {
            return Path.GetFullPath(rulesPath);
        }

        var workspaceCandidate = Path.GetFullPath(Path.Combine(ResolveTargetWorkspaceRoot(targetPath), rulesPath));
        if (File.Exists(workspaceCandidate))
        {
            return workspaceCandidate;
        }

        var cwdCandidate = Path.GetFullPath(rulesPath);
        return File.Exists(cwdCandidate) ? cwdCandidate : workspaceCandidate;
    }

    public static string ResolveWorkspaceBaselineSavePath(string baselineFile, string workspaceRoot)
    {
        var isRelative = !Path.IsPathRooted(baselineFile);
        var fullSavePath = isRelative
            ? Path.GetFullPath(Path.Combine(workspaceRoot, baselineFile))
            : Path.GetFullPath(baselineFile);

        if (!fullSavePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter 'baselineFile' must end with '.json' when saving a baseline (received '{baselineFile}').");
        }

        var canonicalSavePath = ResolveCanonicalPath(fullSavePath);
        if (!canonicalSavePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Parameter 'baselineFile' must resolve to a '.json' file when saving a baseline (resolved '{canonicalSavePath}').");
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            if (isRelative || IsInsideRoot(fullSavePath, workspaceRoot, comparison))
            {
                if (!IsInsideRoot(canonicalSavePath, workspaceRoot, comparison))
                {
                    var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
                    throw new ArgumentException($"Parameter 'baselineFile' must resolve inside the target workspace '{canonicalRoot}' when saving a baseline via MCP.");
                }
                return canonicalSavePath;
            }

            if (!IsAllowedExternalBaselinePath(fullSavePath, canonicalSavePath, comparison))
            {
                var canonicalRoot = ResolveCanonicalPath(workspaceRoot);
                throw new ArgumentException($"Parameter 'baselineFile' must resolve inside the target workspace '{canonicalRoot}' or ArchLens's local cache/temp directory when saving a baseline via MCP.");
            }
        }

        return canonicalSavePath;
    }

    private static bool IsInsideRoot(string path, string root, StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        var canonicalRoot = ResolveCanonicalPath(root);
        var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        return path.StartsWith(rootWithSep, comparison);
    }

    private static bool IsAllowedExternalBaselinePath(
        string fullSavePath,
        string canonicalSavePath,
        StringComparison comparison)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var archLensCacheDir = !string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(localAppData, "ArchLens")
            : null;
        var archLensTempDir = Path.Combine(Path.GetTempPath(), "ArchLens");

        return
            (archLensCacheDir is not null &&
             IsInsideRoot(fullSavePath, archLensCacheDir, comparison) &&
             IsInsideRoot(canonicalSavePath, archLensCacheDir, comparison)) ||
            (IsInsideRoot(fullSavePath, archLensTempDir, comparison) &&
             IsInsideRoot(canonicalSavePath, archLensTempDir, comparison));
    }

    private static string ResolveCanonicalPath(string path, int depth = 0)
    {
        if (depth > 32)
        {
            throw new ArgumentException($"Path '{path}' exceeds maximum symbolic link resolution depth.");
        }

        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
        {
            return full;
        }

        var relative = full[root.Length..];
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            string? linkTarget = null;
            try
            {
                linkTarget = new FileInfo(current).LinkTarget ?? new DirectoryInfo(current).LinkTarget;
            }
            catch (Exception ex)
            {
                // Ignore inaccessible segments
                ArchLensDiagnostics.Report("mcp", $"Failed to resolve symbolic link target for '{current}'.", ex);
            }

            if (linkTarget is not null)
            {
                var parentDir = Path.GetDirectoryName(current) ?? root;
                var resolvedTarget = Path.IsPathRooted(linkTarget)
                    ? linkTarget
                    : Path.Combine(parentDir, linkTarget);
                var remaining = i + 1 < segments.Length
                    ? Path.Combine([resolvedTarget, .. segments[(i + 1)..]])
                    : resolvedTarget;
                return ResolveCanonicalPath(remaining, depth + 1);
            }
        }

        return Path.GetFullPath(current);
    }
}

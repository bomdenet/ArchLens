using System.Diagnostics;
using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Safely extracts an ArchitectureSnapshot from any git ref (branch, tag, commit SHA, HEAD~1)
/// using an ephemeral detached git worktree that is always cleaned up in a finally block.
/// </summary>
public static partial class GitWorktreeBaselineExtractor
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/\-~^]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeGitRefRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex CommitShaRegex();

    public static void ValidateGitRef(string gitRef)
    {
        if (string.IsNullOrWhiteSpace(gitRef))
        {
            throw new ArgumentException("Git ref cannot be empty.", nameof(gitRef));
        }

        var trimmed = gitRef.Trim();
        if (trimmed.Length > 256 ||
            trimmed.StartsWith('-') ||
            trimmed.StartsWith('/') ||
            trimmed.EndsWith('/') ||
            trimmed.EndsWith('.') ||
            trimmed.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains("//", StringComparison.Ordinal) ||
            trimmed.Contains("@{", StringComparison.Ordinal) ||
            !SafeGitRefRegex().IsMatch(trimmed))
        {
            throw new ArgumentException(
                $"Invalid or unsafe git ref '{gitRef}'. Expected a valid branch name, tag, commit SHA, or relative ref (e.g. 'HEAD', 'main', 'origin/main', 'HEAD~1').",
                nameof(gitRef));
        }
    }

    public static string? TryGetGitHeadSha(string targetPath)
    {
        try
        {
            var workDir = ResolveWorkingDirectory(targetPath);
            if (workDir is null) return null;
            var (exitCode, stdout, _) = RunProcessAsync("git", ["rev-parse", "HEAD"], workDir, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (exitCode == 0)
            {
                var sha = stdout.Trim();
                if (CommitShaRegex().IsMatch(sha))
                {
                    return sha;
                }
            }
        }
        catch
        {
            // Not a git repository or git unavailable
        }
        return null;
    }

    public static async Task<(ArchitectureSnapshot Snapshot, string ResolvedCommitSha)> ExtractAsync(
        string targetPath,
        string gitRef,
        ExtractionOptions? options = null,
        IPersistentGraphCache? persistentCache = null,
        bool restorePackages = true,
        CancellationToken cancellationToken = default)
    {
        ValidateGitRef(gitRef);
        var trimmedRef = gitRef.Trim();
        var fullTarget = Path.GetFullPath(targetPath);
        var workDir = ResolveWorkingDirectory(fullTarget)
            ?? throw new DirectoryNotFoundException($"Target path does not exist: '{fullTarget}'.");

        var (rootExit, rootOut, rootErr) = await RunProcessAsync(
            "git", ["rev-parse", "--show-toplevel"], workDir, cancellationToken);
        if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
        {
            throw new InvalidOperationException(
                $"Target '{targetPath}' is not inside a git repository ({rootErr.Trim()}).");
        }

        var repoRoot = Path.GetFullPath(rootOut.Trim());
        var (shaExit, shaOut, shaErr) = await RunProcessAsync(
            "git", ["rev-parse", "--verify", "--end-of-options", $"{trimmedRef}^{{commit}}"], repoRoot, cancellationToken);
        if (shaExit != 0 || string.IsNullOrWhiteSpace(shaOut))
        {
            throw new ArgumentException(
                $"Git ref '{trimmedRef}' could not be resolved to a commit in '{repoRoot}': {shaErr.Trim()}",
                nameof(gitRef));
        }

        var resolvedSha = shaOut.Trim();
        if (!CommitShaRegex().IsMatch(resolvedSha))
        {
            throw new InvalidOperationException($"Unexpected git commit hash returned for '{trimmedRef}': '{resolvedSha}'.");
        }

        var relTarget = Path.GetRelativePath(repoRoot, fullTarget);
        if (relTarget.StartsWith("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Target path '{fullTarget}' is outside git repository root '{repoRoot}'.");
        }

        var opt = options ?? new ExtractionOptions();
        var cacheKey = BuildGitRefBaselineKey(repoRoot, relTarget, resolvedSha, opt);
        if (persistentCache is not null &&
            persistentCache.TryGetBaseline(cacheKey, out var cachedSnapshot, out _, out _) &&
            cachedSnapshot is not null)
        {
            return (cachedSnapshot, resolvedSha);
        }

        var tempWorktreeDir = Path.Combine(Path.GetTempPath(), $"archlens-wt-{Guid.NewGuid():N}");
        var worktreeCreated = false;
        try
        {
            var (addExit, _, addErr) = await RunProcessAsync(
                "git", ["worktree", "add", "--detach", "--", tempWorktreeDir, resolvedSha], repoRoot, cancellationToken);
            if (addExit != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to create temporary git worktree for '{trimmedRef}' ({resolvedSha[..8]}): {addErr.Trim()}");
            }
            worktreeCreated = true;

            var worktreeTarget = relTarget == "."
                ? tempWorktreeDir
                : Path.Combine(tempWorktreeDir, relTarget);
            if (!File.Exists(worktreeTarget) && !Directory.Exists(worktreeTarget))
            {
                throw new FileNotFoundException(
                    $"Target path '{relTarget}' does not exist at git ref '{trimmedRef}' ({resolvedSha[..8]}).",
                    worktreeTarget);
            }

            if (restorePackages)
            {
                try
                {
                    var restoreTarget = Directory.Exists(worktreeTarget)
                        ? RoslynCodeGraphExtractor.ResolveTargetFile(worktreeTarget)
                        : worktreeTarget;
                    if (File.Exists(restoreTarget))
                    {
                        await RunProcessAsync(
                            "dotnet",
                            ["restore", restoreTarget, "--nologo", "-v", "quiet"],
                            Path.GetDirectoryName(restoreTarget) ?? tempWorktreeDir,
                            cancellationToken);
                    }
                }
                catch
                {
                    // Best-effort restore: let RoslynCodeGraphExtractor report exact load status if restore failed
                }
            }

            // Use keepWorkspacesWarm: false so MSBuildWorkspace is disposed before removing the temp worktree on Windows.
            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snapshot = await extractor.ExtractAsync(worktreeTarget, opt, cancellationToken);
            if (persistentCache is not null && snapshot.Graph.LoadStatus is not { Degraded: true })
            {
                persistentCache.SetBaseline(cacheKey, snapshot, resolvedSha);
            }
            return (snapshot, resolvedSha);
        }
        finally
        {
            if (worktreeCreated)
            {
                try
                {
                    await RunProcessAsync(
                        "git", ["worktree", "remove", "--force", "--", tempWorktreeDir], repoRoot, CancellationToken.None);
                }
                catch
                {
                    // Fall through to prune + manual delete
                }
            }

            try
            {
                if (Directory.Exists(tempWorktreeDir))
                {
                    Directory.Delete(tempWorktreeDir, recursive: true);
                }
            }
            catch
            {
                // Ignore best-effort temp cleanup failure
            }

            if (worktreeCreated)
            {
                try
                {
                    await RunProcessAsync("git", ["worktree", "prune"], repoRoot, CancellationToken.None);
                }
                catch
                {
                    // Ignore
                }
            }
        }
    }

    private static string BuildGitRefBaselineKey(string repoRoot, string relTarget, string commitSha, ExtractionOptions opt)
    {
        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot)).Replace('\\', '/');
        var normRel = relTarget.Replace('\\', '/');
        return $"gitref|{normRoot}|{normRel}|{commitSha}|tests={opt.IncludeTestProjects}|gen={opt.IncludeGeneratedCode}|methods={opt.IncludeMethods}|tfm={opt.TargetFramework ?? string.Empty}|scanTests={opt.ScanTestReferences}";
    }

    private static string? ResolveWorkingDirectory(string targetPath)
    {
        if (Directory.Exists(targetPath))
        {
            return Path.GetFullPath(targetPath);
        }
        if (File.Exists(targetPath))
        {
            return Path.GetDirectoryName(Path.GetFullPath(targetPath));
        }
        return null;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (proc.ExitCode, stdout, stderr);
    }
}

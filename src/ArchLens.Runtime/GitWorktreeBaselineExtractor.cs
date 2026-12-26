using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Runtime;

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

    private static readonly TimeSpan FastProcessTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WorktreeAddTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan WorktreeCleanupTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RestoreProcessTimeout = TimeSpan.FromSeconds(120);

    public static string? TryGetGitHeadSha(string targetPath)
    {
        try
        {
            return Task.Run(() => TryGetGitHeadShaAsync(targetPath, CancellationToken.None))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("git-baseline", $"Failed to resolve git HEAD for '{targetPath}'.", ex);
            return null;
        }
    }

    public static async Task<string?> TryGetGitHeadShaAsync(string targetPath, CancellationToken cancellationToken = default)
    {
        try
        {
            var workDir = ResolveWorkingDirectory(targetPath);
            if (workDir is null) return null;
            var (exitCode, stdout, _) = await RunProcessAsync(
                "git", ["rev-parse", "HEAD"], workDir, FastProcessTimeout, cancellationToken).ConfigureAwait(false);
            if (exitCode == 0)
            {
                var sha = stdout.Trim();
                if (CommitShaRegex().IsMatch(sha))
                {
                    return sha;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Not a git repository, git unavailable, or timed out
            ArchLensDiagnostics.Report("git-baseline", $"Failed to resolve git HEAD asynchronously for '{targetPath}'.", ex);
        }
        return null;
    }

    public static async Task<(ArchitectureSnapshot Snapshot, string ResolvedCommitSha)> ExtractAsync(
        string targetPath,
        string gitRef,
        ExtractionOptions? options = null,
        IPersistentGraphCache? persistentCache = null,
        bool restorePackages = true,
        CancellationToken cancellationToken = default,
        IRuntimeWorkspaceHooks? workspaceHooks = null)
    {
        ValidateGitRef(gitRef);
        var trimmedRef = gitRef.Trim();
        var fullTarget = Path.GetFullPath(targetPath);
        var workDir = ResolveWorkingDirectory(fullTarget)
            ?? throw new DirectoryNotFoundException($"Target path does not exist: '{fullTarget}'.");
        var hooks = workspaceHooks ?? NullRuntimeWorkspaceHooks.Instance;

        var (repoRoot, resolvedSha, relTarget) = await ResolveGitTargetAsync(
            targetPath, gitRef, trimmedRef, fullTarget, workDir, cancellationToken).ConfigureAwait(false);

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
            await AddWorktreeAsync(resolvedSha, trimmedRef, repoRoot, tempWorktreeDir, cancellationToken).ConfigureAwait(false);
            worktreeCreated = true;

            var worktreeTarget = ResolveWorktreeTarget(relTarget, tempWorktreeDir, trimmedRef, resolvedSha);
            if (restorePackages)
            {
                await TryRestoreWorktreePackagesAsync(hooks, worktreeTarget, tempWorktreeDir, cancellationToken).ConfigureAwait(false);
            }

            // Use an isolated extractor so MSBuildWorkspace is disposed before removing the temp worktree on Windows.
            var extractor = hooks.CreateIsolatedRoslynExtractor();
            ArchitectureSnapshot snapshot;
            try
            {
                snapshot = await extractor.ExtractAsync(worktreeTarget, opt, cancellationToken);
            }
            finally
            {
                if (extractor is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
            snapshot = ApplyWorktreeRuleFingerprint(snapshot, worktreeTarget, tempWorktreeDir, fullTarget, repoRoot);
            SaveBaselineIfStable(persistentCache, cacheKey, snapshot, resolvedSha);
            return (snapshot, resolvedSha);
        }
        finally
        {
            await CleanupWorktreeAsync(tempWorktreeDir, repoRoot, worktreeCreated).ConfigureAwait(false);
        }
    }

    private static async Task<(string RepoRoot, string ResolvedSha, string RelTarget)> ResolveGitTargetAsync(
        string targetPath,
        string gitRef,
        string trimmedRef,
        string fullTarget,
        string workDir,
        CancellationToken cancellationToken)
    {
        var (rootExit, rootOut, rootErr) = await RunProcessAsync(
            "git", ["rev-parse", "--show-toplevel"], workDir, FastProcessTimeout, cancellationToken).ConfigureAwait(false);
        if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
        {
            throw new InvalidOperationException(
                $"Target '{targetPath}' is not inside a git repository ({rootErr.Trim()}).");
        }

        var repoRoot = Path.GetFullPath(rootOut.Trim());
        var (shaExit, shaOut, shaErr) = await RunProcessAsync(
            "git", ["rev-parse", "--verify", "--end-of-options", $"{trimmedRef}^{{commit}}"], repoRoot, FastProcessTimeout, cancellationToken).ConfigureAwait(false);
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

        return (repoRoot, resolvedSha, relTarget);
    }

    private static async Task AddWorktreeAsync(
        string resolvedSha,
        string trimmedRef,
        string repoRoot,
        string tempWorktreeDir,
        CancellationToken cancellationToken)
    {
        var (addExit, _, addErr) = await RunProcessAsync(
            "git", ["worktree", "add", "--detach", "--", tempWorktreeDir, resolvedSha], repoRoot, WorktreeAddTimeout, cancellationToken).ConfigureAwait(false);
        if (addExit != 0)
        {
            throw new InvalidOperationException(
                $"Failed to create temporary git worktree for '{trimmedRef}' ({resolvedSha[..8]}): {addErr.Trim()}");
        }
    }

    private static string ResolveWorktreeTarget(
        string relTarget,
        string tempWorktreeDir,
        string trimmedRef,
        string resolvedSha)
    {
        var worktreeTarget = relTarget == "."
            ? tempWorktreeDir
            : Path.Combine(tempWorktreeDir, relTarget);
        if (!File.Exists(worktreeTarget) && !Directory.Exists(worktreeTarget))
        {
            throw new FileNotFoundException(
                $"Target path '{relTarget}' does not exist at git ref '{trimmedRef}' ({resolvedSha[..8]}).",
                worktreeTarget);
        }
        return worktreeTarget;
    }

    private static async Task TryRestoreWorktreePackagesAsync(
        IRuntimeWorkspaceHooks workspaceHooks,
        string worktreeTarget,
        string tempWorktreeDir,
        CancellationToken cancellationToken)
    {
        try
        {
            var restoreTarget = Directory.Exists(worktreeTarget)
                ? workspaceHooks.ResolveTargetFile(worktreeTarget)
                : worktreeTarget;
            if (File.Exists(restoreTarget))
            {
                await RunProcessAsync(
                    "dotnet",
                    ["restore", restoreTarget, "--nologo", "-v", "quiet"],
                    Path.GetDirectoryName(restoreTarget) ?? tempWorktreeDir,
                    RestoreProcessTimeout,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Best-effort restore: let the extractor report exact load status if restore failed
            ArchLensDiagnostics.Report("git-baseline", $"Best-effort package restore failed for worktree target '{worktreeTarget}'.", ex);
        }
    }

    private static ArchitectureSnapshot ApplyWorktreeRuleFingerprint(
        ArchitectureSnapshot snapshot,
        string worktreeTarget,
        string tempWorktreeDir,
        string fullTarget,
        string repoRoot)
    {
        var ruleFingerprint = ComputeWorktreeRuleFingerprint(worktreeTarget, tempWorktreeDir, fullTarget, repoRoot);
        return ruleFingerprint is not null
            ? snapshot with { RuleConfigurationFingerprint = ruleFingerprint }
            : snapshot;
    }

    private static void SaveBaselineIfStable(
        IPersistentGraphCache? persistentCache,
        string cacheKey,
        ArchitectureSnapshot snapshot,
        string resolvedSha)
    {
        if (persistentCache is not null && snapshot.Graph.LoadStatus is not { Degraded: true })
        {
            persistentCache.SetBaseline(cacheKey, snapshot, resolvedSha);
        }
    }

    private static async Task CleanupWorktreeAsync(string tempWorktreeDir, string repoRoot, bool worktreeCreated)
    {
        if (worktreeCreated)
        {
            try
            {
                await RunProcessAsync(
                    "git", ["worktree", "remove", "--force", "--", tempWorktreeDir], repoRoot, WorktreeCleanupTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Fall through to prune + manual delete
                ArchLensDiagnostics.Report("git-baseline", $"Failed to remove temporary git worktree '{tempWorktreeDir}' via git; falling back to directory cleanup.", ex);
            }
        }

        try
        {
            if (Directory.Exists(tempWorktreeDir))
            {
                Directory.Delete(tempWorktreeDir, recursive: true);
            }
        }
        catch (Exception ex)
        {
            // Ignore best-effort temp cleanup failure
            ArchLensDiagnostics.Report("git-baseline", $"Failed to delete temporary git worktree directory '{tempWorktreeDir}'.", ex);
        }

        if (worktreeCreated)
        {
            try
            {
                await RunProcessAsync("git", ["worktree", "prune"], repoRoot, FastProcessTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Ignore
                ArchLensDiagnostics.Report("git-baseline", $"Failed to prune git worktrees after cleaning '{tempWorktreeDir}'.", ex);
            }
        }
    }

    internal static string? ComputeWorktreeRuleFingerprint(
        string worktreeTarget,
        string worktreeRoot,
        string? workingTreeTarget = null,
        string? workingTreeRoot = null)
    {
        try
        {
            var configPath = DiscoverWorktreeRuleFile(worktreeTarget, worktreeRoot);
            if (configPath is null)
            {
                return ComputeConfigurationFingerprintHash(fileFingerprint: null, presets: [], rootNamespace: null);
            }

            var yamlContent = File.ReadAllText(configPath);
            // Align CRLF/LF with the current working tree copy when content is logically identical
            // (prevents false rule-diff warnings on Windows when core.autocrlf changes line endings in detached worktrees).
            if (!string.IsNullOrWhiteSpace(workingTreeTarget) && !string.IsNullOrWhiteSpace(workingTreeRoot))
            {
                var workingConfigPath = DiscoverWorktreeRuleFile(workingTreeTarget, workingTreeRoot);
                if (workingConfigPath is not null)
                {
                    var workingYaml = File.ReadAllText(workingConfigPath);
                    if (string.Equals(
                            yamlContent.Replace("\r\n", "\n", StringComparison.Ordinal),
                            workingYaml.Replace("\r\n", "\n", StringComparison.Ordinal),
                            StringComparison.Ordinal))
                    {
                        yamlContent = workingYaml;
                    }
                }
            }

            var fileFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(yamlContent)));
            ParseTopLevelRuleMetadata(yamlContent, out var rootNamespace, out var presets);
            return ComputeConfigurationFingerprintHash(fileFingerprint, presets, rootNamespace);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("git-baseline", $"Failed to compute rule fingerprint for worktree target '{worktreeTarget}'.", ex);
            return null;
        }
    }

    private static string? DiscoverWorktreeRuleFile(string worktreeTarget, string worktreeRoot)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreeRoot));
        var startDir = Directory.Exists(worktreeTarget)
            ? Path.GetFullPath(worktreeTarget)
            : Path.GetDirectoryName(Path.GetFullPath(worktreeTarget));

        var pathComparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        string[] candidates = [".archlens.yaml", ".archlens.yml", "archlens.yaml", "archlens.yml"];
        var dir = startDir;
        while (!string.IsNullOrWhiteSpace(dir))
        {
            var normDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (!normDir.Equals(fullRoot, pathComparison) &&
                !normDir.StartsWith(fullRoot + Path.DirectorySeparatorChar, pathComparison))
            {
                break;
            }

            foreach (var candidate in candidates)
            {
                var full = Path.Combine(normDir, candidate);
                if (File.Exists(full))
                {
                    return full;
                }
            }

            if (normDir.Equals(fullRoot, pathComparison))
            {
                break;
            }

            dir = Directory.GetParent(normDir)?.FullName;
        }

        return null;
    }

    private static void ParseTopLevelRuleMetadata(string yamlContent, out string? rootNamespace, out List<string> presets)
    {
        string? parsedRootNamespace = null;
        var parsedPresets = new List<string>();
        var inPresetsBlock = false;

        foreach (var rawLine in yamlContent.Split('\n'))
        {
            ProcessRuleMetadataLine(rawLine, ref inPresetsBlock, ref parsedRootNamespace, parsedPresets);
        }

        rootNamespace = parsedRootNamespace;
        presets = parsedPresets;
    }

    private static void ProcessRuleMetadataLine(
        string rawLine,
        ref bool inPresetsBlock,
        ref string? rootNamespace,
        List<string> presets)
    {
        var line = rawLine.TrimEnd('\r');
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '#')
        {
            return;
        }

        var isIndented = char.IsWhiteSpace(line[0]);
        if (TryProcessPresetsBlockLine(isIndented, trimmed, ref inPresetsBlock, presets))
        {
            return;
        }

        if (isIndented)
        {
            return;
        }

        var colon = line.IndexOf(':');
        if (colon <= 0)
        {
            return;
        }

        var key = line[..colon].Trim();
        var valuePart = StripInlineYamlComment(line[(colon + 1)..]).Trim();
        ProcessRuleMetadataKey(key, valuePart, ref inPresetsBlock, ref rootNamespace, presets);
    }

    private static bool TryProcessPresetsBlockLine(
        bool isIndented,
        string trimmed,
        ref bool inPresetsBlock,
        List<string> presets)
    {
        if (!inPresetsBlock)
        {
            return false;
        }
        if (isIndented && trimmed.StartsWith('-'))
        {
            var item = UnquoteYamlScalar(StripInlineYamlComment(trimmed[1..]));
            if (!string.IsNullOrWhiteSpace(item))
            {
                presets.Add(item);
            }
            return true;
        }
        if (!isIndented)
        {
            inPresetsBlock = false;
        }
        return false;
    }

    private static void ProcessRuleMetadataKey(
        string key,
        string valuePart,
        ref bool inPresetsBlock,
        ref string? rootNamespace,
        List<string> presets)
    {
        if (key.Equals("root_namespace", StringComparison.OrdinalIgnoreCase))
        {
            var scalar = UnquoteYamlScalar(valuePart);
            rootNamespace = string.IsNullOrWhiteSpace(scalar) ? null : scalar;
        }
        else if (key.Equals("preset", StringComparison.OrdinalIgnoreCase))
        {
            var scalar = UnquoteYamlScalar(valuePart);
            if (!string.IsNullOrWhiteSpace(scalar))
            {
                presets.Add(scalar);
            }
        }
        else if (key.Equals("presets", StringComparison.OrdinalIgnoreCase))
        {
            if (valuePart.Length == 0)
            {
                inPresetsBlock = true;
            }
            else if (valuePart.StartsWith('[') && valuePart.EndsWith(']'))
            {
                foreach (var elem in valuePart[1..^1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var scalar = UnquoteYamlScalar(elem);
                    if (!string.IsNullOrWhiteSpace(scalar))
                    {
                        presets.Add(scalar);
                    }
                }
            }
            else
            {
                var scalar = UnquoteYamlScalar(valuePart);
                if (!string.IsNullOrWhiteSpace(scalar))
                {
                    presets.Add(scalar);
                }
            }
        }
    }

    private static string StripInlineYamlComment(string value)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\'' && !inDouble) { inSingle = !inSingle; continue; }
            if (c == '"' && !inSingle) { inDouble = !inDouble; continue; }
            if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(value[i - 1])))
            {
                return value[..i].TrimEnd();
            }
        }
        return value.Trim();
    }

    private static string UnquoteYamlScalar(string raw)
    {
        var s = raw.Trim();
        if (s.Length >= 2 && ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
        {
            s = s[1..^1];
        }
        return s.Trim();
    }

    private static string CanonicalizePresetId(string raw)
    {
        var normalized = raw.Trim().ToLowerInvariant();
        return MatchPrimaryPresetAlias(normalized) ?? MatchSecondaryPresetAlias(normalized) ?? normalized;
    }

    private static string? MatchPrimaryPresetAlias(string normalized) => normalized switch
    {
        "clean-architecture" or "clean" or "onion" => "clean-architecture",
        "vertical-slice" or "vsa" or "slices" => "vertical-slice",
        "modular-monolith" or "modular" or "modules" => "modular-monolith",
        "ddd" or "domain-driven-design" => "ddd",
        _ => null
    };

    private static string? MatchSecondaryPresetAlias(string normalized) => normalized switch
    {
        "library" or "lib" or "sdk" or "nuget" => "library",
        "minimal" or "min" or "basic" => "minimal",
        _ => null
    };

    private static string ComputeConfigurationFingerprintHash(string? fileFingerprint, IEnumerable<string> presets, string? rootNamespace)
    {
        var presetIds = presets
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(CanonicalizePresetId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        var normalizedRoot = string.IsNullOrWhiteSpace(rootNamespace) ? null : rootNamespace.Trim().ToLowerInvariant();
        var configuration = new { fileFingerprint, presetIds, rootNamespace = normalizedRoot };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(configuration)));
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

    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (fileName.Equals("git", StringComparison.OrdinalIgnoreCase))
        {
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        }
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");

        // Close redirected stdin immediately so Windows child processes (e.g. MinGW git.exe)
        // never inherit the parent MCP server's anonymous stdin pipe or stall waiting for input.
        try { proc.StandardInput.Close(); } catch { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var ct = timeoutCts.Token;

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            return (proc.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            throw new TimeoutException($"Process '{fileName}' timed out after {timeout.TotalSeconds:0.#}s.");
        }
    }
}

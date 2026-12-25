using System.Diagnostics;
using System.Text;
using ArchLens.Model;

namespace ArchLens.Rules.Yaml;

/// <summary>
/// Resolves the rule-configuration fingerprint for a git ref by reading .archlens.yaml from git objects.
/// </summary>
public static class GitRefRuleFingerprintResolver
{
    private static readonly TimeSpan GitHelperTimeout = TimeSpan.FromSeconds(10);

    public static async Task<string?> TryResolveAsync(
        string targetPath,
        string resolvedSha,
        IConfigurableRuleSetProvider? yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default,
        Func<string, string>? targetRootResolver = null)
    {
        if (yamlProvider is null || string.IsNullOrWhiteSpace(resolvedSha))
        {
            return null;
        }

        try
        {
            var workDir = ResolveWorkDirectory(targetPath);
            if (workDir is null)
            {
                return null;
            }

            var (rootExit, rootOut) = await RunGitStdoutAsync(["rev-parse", "--show-toplevel"], workDir, cancellationToken);
            if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
            {
                return null;
            }

            var repoRoot = Path.GetFullPath(rootOut.Trim());
            var relDir = ResolveRelativeDirectory(repoRoot, workDir, targetPath, targetRootResolver);
            if (relDir is null)
            {
                return null;
            }

            var (found, fp) = await FindRuleFingerprintAtRefAsync(
                repoRoot, resolvedSha, relDir, yamlProvider, rootNamespaceOverride, currentRuleFingerprint, cancellationToken);
            return found ? fp : YamlRuleSetProvider.GetConfigurationFingerprint(null, null, rootNamespaceOverride);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("rules-git", "Failed to resolve rule configuration fingerprint from git ref.", ex);
            return null;
        }
    }

    private static string? ResolveWorkDirectory(string targetPath)
    {
        var fullTarget = Path.GetFullPath(targetPath);
        var workDir = Directory.Exists(fullTarget)
            ? fullTarget
            : Path.GetDirectoryName(fullTarget);
        return string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir) ? null : workDir;
    }

    private static string? ResolveRelativeDirectory(
        string repoRoot,
        string workDir,
        string targetPath,
        Func<string, string>? targetRootResolver)
    {
        var startDir = (targetRootResolver ?? ResolveTargetRootFallback)(targetPath);
        var relDir = Path.GetRelativePath(repoRoot, startDir).Replace('\\', '/');
        if (!relDir.StartsWith("..", StringComparison.Ordinal))
        {
            return relDir;
        }

        relDir = Path.GetRelativePath(repoRoot, workDir).Replace('\\', '/');
        return relDir.StartsWith("..", StringComparison.Ordinal) ? null : relDir;
    }

    private static async Task<(bool Found, string? Fingerprint)> FindRuleFingerprintAtRefAsync(
        string repoRoot,
        string resolvedSha,
        string relDir,
        IConfigurableRuleSetProvider yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint,
        CancellationToken cancellationToken)
    {
        string[] candidates = [".archlens.yaml", ".archlens.yml", "archlens.yaml", "archlens.yml"];
        var currentRel = relDir == "." ? string.Empty : relDir.Trim('/');
        while (true)
        {
            foreach (var candidate in candidates)
            {
                var gitRelPath = string.IsNullOrEmpty(currentRel) ? candidate : $"{currentRel}/{candidate}";
                var (exists, yamlText) = await TryReadYamlFromRefAsync(repoRoot, resolvedSha, gitRelPath, cancellationToken);
                if (!exists)
                {
                    continue;
                }
                if (yamlText is null)
                {
                    return (true, null);
                }

                var fp = await ComputeYamlFingerprintAsync(yamlProvider, yamlText, rootNamespaceOverride, cancellationToken);
                fp = await ResolveLineEndingFingerprintAsync(
                    yamlProvider, yamlText, rootNamespaceOverride, currentRuleFingerprint, fp, cancellationToken);
                return (true, fp);
            }

            if (string.IsNullOrEmpty(currentRel))
            {
                break;
            }

            var slash = currentRel.LastIndexOf('/');
            currentRel = slash > 0 ? currentRel[..slash] : string.Empty;
        }

        return (false, null);
    }

    private static async Task<(bool Exists, string? YamlText)> TryReadYamlFromRefAsync(
        string repoRoot,
        string resolvedSha,
        string gitRelPath,
        CancellationToken cancellationToken)
    {
        var (existsExit, _) = await RunGitStdoutAsync(["cat-file", "-e", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
        if (existsExit != 0)
        {
            return (false, null);
        }

        var (catExit, yamlText) = await RunGitStdoutAsync(["cat-file", "--filters", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
        if (catExit != 0)
        {
            (catExit, yamlText) = await RunGitStdoutAsync(["show", $"{resolvedSha}:{gitRelPath}"], repoRoot, cancellationToken);
        }

        return (true, catExit != 0 ? null : yamlText);
    }

    private static async Task<string> ResolveLineEndingFingerprintAsync(
        IConfigurableRuleSetProvider yamlProvider,
        string yamlText,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        if (currentRuleFingerprint is null || string.Equals(fingerprint, currentRuleFingerprint, StringComparison.Ordinal))
        {
            return fingerprint;
        }

        // Avoid false rule-diff warnings when only LF vs CRLF line endings differ between git checkout filters and the working tree.
        var altText = yamlText.Contains("\r\n", StringComparison.Ordinal)
            ? yamlText.Replace("\r\n", "\n", StringComparison.Ordinal)
            : yamlText.Replace("\n", "\r\n", StringComparison.Ordinal);
        var altFp = await ComputeYamlFingerprintAsync(yamlProvider, altText, rootNamespaceOverride, cancellationToken);
        return string.Equals(altFp, currentRuleFingerprint, StringComparison.Ordinal) ? altFp : fingerprint;
    }

    private static string ResolveTargetRootFallback(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return Directory.GetCurrentDirectory();
        }

        var full = Path.GetFullPath(targetPath);
        return Directory.Exists(full)
            ? full
            : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
    }

    private static async Task<string> ComputeYamlFingerprintAsync(
        IConfigurableRuleSetProvider yamlProvider,
        string yamlText,
        string? rootNamespaceOverride,
        CancellationToken cancellationToken)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"archlens-git-rules-{Guid.NewGuid():N}.yaml");
        try
        {
            await File.WriteAllTextAsync(tempFile, yamlText, cancellationToken);
            _ = yamlProvider.LoadRules(
                tempFile,
                rootNamespaceOverride,
                extraPresets: null,
                out var yamlRootNs,
                out var fileFp,
                out var mergedPresets);
            var effRootNs = !string.IsNullOrWhiteSpace(rootNamespaceOverride) ? rootNamespaceOverride : yamlRootNs;
            return YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, mergedPresets, effRootNs);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("rules-git", "Failed to delete temporary rules file.", ex);
            }
        }
    }

    private static async Task<(int ExitCode, string StdOut)> RunGitStdoutAsync(
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null) return (-1, string.Empty);

        try { proc.StandardInput.Close(); }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("rules-git", "Failed to close git helper standard input.", ex);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(GitHelperTimeout);
        var ct = timeoutCts.Token;

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);
            return (proc.ExitCode, await stdoutTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("rules-git", "Failed to kill git helper process.", ex);
            }
            try { await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("rules-git", "Failed to drain git helper output.", ex);
            }
            if (cancellationToken.IsCancellationRequested) throw;
            return (-1, string.Empty);
        }
    }
}

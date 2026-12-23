using ArchLens.Model;

namespace ArchLens.Cli;

internal static class BaselineDiffCommand
{
    public static Task<int> RunBaselineAsync(CliContext ctx) => BaselineCaptureRunner.RunAsync(ctx);

    public static Task<int> RunDiffAsync(CliContext ctx) => BaselineDiffRunner.RunAsync(ctx);

    internal static Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        IConfigurableRuleSetProvider yamlProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null) =>
        BaselineResolver.TryResolveGitRefRuleFingerprintAsync(
            targetPath, resolvedSha, yamlProvider, rootNamespaceOverride, currentRuleFingerprint);
}

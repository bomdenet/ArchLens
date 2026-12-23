using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Application;

public static class RuleFingerprintService
{
    public static string ComputeConfigurationFingerprint(
        string? fileFingerprint,
        IReadOnlyList<string>? presets,
        string? rootNamespace) =>
        YamlRuleSetProvider.GetConfigurationFingerprint(fileFingerprint, presets, rootNamespace);

    public static string GetConfigurationFingerprint(
        string? fileFingerprint,
        IReadOnlyList<string>? presets,
        string? rootNamespace) =>
        ComputeConfigurationFingerprint(fileFingerprint, presets, rootNamespace);

    public static Task<string?> TryResolveGitRefRuleFingerprintAsync(
        string targetPath,
        string resolvedSha,
        IConfigurableRuleSetProvider? ruleProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default,
        Func<string, string>? targetRootResolver = null) =>
        GitRefRuleFingerprintResolver.TryResolveAsync(
            targetPath,
            resolvedSha,
            ruleProvider,
            rootNamespaceOverride,
            currentRuleFingerprint,
            cancellationToken,
            targetRootResolver);

    public static string ComputeFingerprint(
        string? fileFingerprint,
        IReadOnlyList<string>? presets,
        string? rootNamespace) =>
        ComputeConfigurationFingerprint(fileFingerprint, presets, rootNamespace);

    public static Task<string?> TryResolveGitRefAsync(
        string targetPath,
        string resolvedSha,
        IConfigurableRuleSetProvider? ruleProvider,
        string? rootNamespaceOverride,
        string? currentRuleFingerprint = null,
        CancellationToken cancellationToken = default,
        Func<string, string>? targetRootResolver = null) =>
        TryResolveGitRefRuleFingerprintAsync(
            targetPath,
            resolvedSha,
            ruleProvider,
            rootNamespaceOverride,
            currentRuleFingerprint,
            cancellationToken,
            targetRootResolver);

    public static string ComputeFileFingerprint(IConfigurableRuleSetProvider provider, string path) =>
        provider.ComputeFileFingerprint(path);
}

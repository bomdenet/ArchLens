using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal static class ReportDeadCodeBuilder
{
    public static DeadCodeReport Build(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        IReadOnlyList<IArchitectureRule> rules,
        IReadOnlyList<IEntryPointDetector>? extraDetectors)
    {
        var req = ctx.Request;
        var configuredDeadRule = rules.OfType<NoDeadCodeRule>().FirstOrDefault();
        var deadScope = configuredDeadRule?.Scope ?? NodeKind.Type;
        var reportAck = new List<DeadCodeAcknowledgement>();
        var reportExcl = new List<string>();

        var reportRulesFile = ResolveReportRulesFile(ctx, snapshot);
        if (!string.IsNullOrWhiteSpace(reportRulesFile) && ctx.YamlProvider.CanLoad(reportRulesFile))
        {
            LoadYamlDeadCodeFilters(ctx, reportRulesFile, deadScope, reportAck, reportExcl);
        }

        ApplyConfiguredDeadRuleFilters(configuredDeadRule, reportAck, reportExcl);

        var deadProfile = ResolveDeadProfile(configuredDeadRule);

        return ctx.Analyzer.AnalyzeDeadCode(
            snapshot.Graph,
            deadScope,
            treatPublicApiAsEntryPoint: configuredDeadRule?.TreatPublicApiAsEntryPoint ?? true,
            filterPattern: configuredDeadRule?.TargetPattern,
            maxItems: 100,
            extraDetectors: extraDetectors,
            testsExcluded: !req.IncludeTests,
            profile: deadProfile,
            acknowledged: reportAck.Count > 0 ? reportAck : null,
            treatPublicApiOverride: configuredDeadRule?.TreatPublicApiOverride,
            excludePatterns: reportExcl.Count > 0 ? reportExcl : null);
    }

    private static string? ResolveReportRulesFile(CliContext ctx, ArchitectureSnapshot snapshot)
    {
        var req = ctx.Request;
        return req.Options.GetValueOrDefault("rules")?.Trim()
            ?? (req.Options.ContainsKey("preset")
                ? null
                : (YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(req.TargetPath))
                   ?? YamlRuleSetProvider.DiscoverConfigFile(req.TargetPath)
                   ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath)));
    }

    private static void LoadYamlDeadCodeFilters(
        CliContext ctx,
        string reportRulesFile,
        NodeKind deadScope,
        List<DeadCodeAcknowledgement> reportAck,
        List<string> reportExcl)
    {
        reportAck.AddRange(ctx.YamlProvider.LoadDeadCodeAcknowledgements(
            reportRulesFile, deadScope == NodeKind.Method ? null : deadScope));
        reportExcl.AddRange(ctx.YamlProvider.LoadDeadCodeExcludes(reportRulesFile, deadScope));
    }

    private static void ApplyConfiguredDeadRuleFilters(
        NoDeadCodeRule? configuredDeadRule,
        List<DeadCodeAcknowledgement> reportAck,
        List<string> reportExcl)
    {
        if (configuredDeadRule?.Acknowledgements is { Count: > 0 } ruleAcks)
            reportAck.AddRange(ruleAcks);
        if (configuredDeadRule?.ExcludePatterns is { Count: > 0 } ruleExcls)
            reportExcl.AddRange(ruleExcls);
    }

    private static string? ResolveDeadProfile(NoDeadCodeRule? configuredDeadRule) =>
        configuredDeadRule is not null
            ? (configuredDeadRule.Profile ?? (configuredDeadRule.TreatPublicApiOverride.HasValue ? null : "auto"))
            : "auto";
}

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

        var reportRulesFile = req.Options.GetValueOrDefault("rules")?.Trim()
            ?? (req.Options.ContainsKey("preset")
                ? null
                : (YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(req.TargetPath))
                   ?? YamlRuleSetProvider.DiscoverConfigFile(req.TargetPath)
                   ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath)));
        if (!string.IsNullOrWhiteSpace(reportRulesFile) && ctx.YamlProvider.CanLoad(reportRulesFile))
        {
            reportAck.AddRange(ctx.YamlProvider.LoadDeadCodeAcknowledgements(
                reportRulesFile, deadScope == NodeKind.Method ? null : deadScope));
            reportExcl.AddRange(ctx.YamlProvider.LoadDeadCodeExcludes(reportRulesFile, deadScope));
        }

        if (configuredDeadRule?.Acknowledgements is { Count: > 0 } ruleAcks)
            reportAck.AddRange(ruleAcks);
        if (configuredDeadRule?.ExcludePatterns is { Count: > 0 } ruleExcls)
            reportExcl.AddRange(ruleExcls);

        var deadProfile = configuredDeadRule is not null
            ? (configuredDeadRule.Profile ?? (configuredDeadRule.TreatPublicApiOverride.HasValue ? null : "auto"))
            : "auto";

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
}

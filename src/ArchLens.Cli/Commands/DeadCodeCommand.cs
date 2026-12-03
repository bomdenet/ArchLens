using System.Globalization;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;

namespace ArchLens.Cli;

internal static class DeadCodeCommand
{
    public static int Run(CliContext ctx, ArchitectureSnapshot snapshot, LoadedPlugins plugins)
    {
        var req = ctx.Request;
        var report = ComputeReport(ctx, snapshot, plugins, req.Options, fallbackRulesPath: null);

        if (req.JsonOutput)
        {
            object payload = snapshot.Graph.LoadStatus is { } dcLs && (dcLs.Degraded || dcLs.Approximate)
                ? new
                {
                    report.Scope,
                    report.TotalEvaluated,
                    report.EntryPointCount,
                    report.UnreferencedCount,
                    report.Truncated,
                    report.ActiveDetectors,
                    report.ReferencesFromTestsExcluded,
                    report.ExcludedTestProjectCount,
                    report.Note,
                    report.Profile,
                    report.AcknowledgedCount,
                    report.Acknowledged,
                    report.TestOnlyCount,
                    report.TestOnlyCandidates,
                    report.TestReferencesScanned,
                    loadStatus = dcLs,
                    report.Candidates
                }
                : report;
            ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, snapshot.Graph, report, req.Options.ContainsKey("include-test-only")), req.OutputFile);
        }
        return 0;
    }

    public static object ExecuteForBatch(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        Dictionary<string, string> subOpts) =>
        ComputeReport(ctx, snapshot, plugins, subOpts, fallbackRulesPath: ctx.Request.Options.GetValueOrDefault("rules"));

    private static DeadCodeReport ComputeReport(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        LoadedPlugins plugins,
        Dictionary<string, string> options,
        string? fallbackRulesPath)
    {
        var scope = string.Equals(options.GetValueOrDefault("scope", "type").Trim(), "method", StringComparison.OrdinalIgnoreCase)
            ? NodeKind.Method
            : NodeKind.Type;
        var explicitNoPublic = options.ContainsKey("no-public-api-entry-points");
        var explicitPublicFlag = options.TryGetValue("public-api-entry-points", out var pubStr)
            ? !string.Equals(pubStr, "false", StringComparison.OrdinalIgnoreCase)
            : (bool?)null;
        var profile = options.GetValueOrDefault("profile");
        var effectiveProfile = !string.IsNullOrWhiteSpace(profile)
            ? profile
            : (explicitNoPublic || explicitPublicFlag.HasValue ? null : "auto");
        var treatPublicApi = !explicitNoPublic && (explicitPublicFlag ?? true);
        var explicitPublicOverride = explicitNoPublic ? false : explicitPublicFlag;
        var includeTestOnly = options.ContainsKey("include-test-only");
        var filter = options.GetValueOrDefault("filter");
        var top = int.TryParse(options.GetValueOrDefault("top"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 100;

        var (acknowledged, excludePatterns) = LoadYamlPolicies(ctx, snapshot, options, scope, fallbackRulesPath);
        var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;

        return ctx.Analyzer.AnalyzeDeadCode(
            snapshot.Graph,
            scope,
            treatPublicApi,
            filter,
            top,
            extraDetectors,
            testsExcluded: !ctx.Request.IncludeTests,
            profile: effectiveProfile,
            acknowledged: acknowledged,
            treatPublicApiOverride: explicitPublicOverride,
            excludePatterns: excludePatterns,
            includeTestOnly: includeTestOnly);
    }

    private static (IReadOnlyList<DeadCodeAcknowledgement>? Acknowledged, IReadOnlyList<string>? ExcludePatterns) LoadYamlPolicies(
        CliContext ctx,
        ArchitectureSnapshot snapshot,
        Dictionary<string, string> options,
        NodeKind scope,
        string? fallbackRulesPath)
    {
        string? configFile;
        if (options.TryGetValue("rules", out var explicitRules))
        {
            configFile = CliRuleLoader.ValidateRulesFilePath(ctx.YamlProvider, explicitRules);
        }
        else
        {
            configFile = fallbackRulesPath
                ?? YamlRuleSetProvider.DiscoverConfigFile(CliContext.ResolveCliTargetRoot(ctx.Request.TargetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(ctx.Request.TargetPath)
                ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath);
        }

        if (string.IsNullOrWhiteSpace(configFile) || !ctx.YamlProvider.CanLoad(configFile))
        {
            return (null, null);
        }

        var loadedAcks = ctx.YamlProvider.LoadDeadCodeAcknowledgements(
            configFile,
            scope == NodeKind.Method ? null : scope);
        var loadedExcludes = ctx.YamlProvider.LoadDeadCodeExcludes(configFile, scope);
        return (loadedAcks.Count > 0 ? loadedAcks : null, loadedExcludes.Count > 0 ? loadedExcludes : null);
    }

    private static void RenderText(TextWriter w, CodeGraph graph, DeadCodeReport report, bool includeTestOnly)
    {
        var ackPart = report.AcknowledgedCount is > 0 ? $", {report.AcknowledgedCount} acknowledged" : string.Empty;
        var testOnlyPart = report.TestOnlyCount is > 0 ? $", {report.TestOnlyCount} test-only" : string.Empty;
        w.WriteLine($"Dead Code ({report.Scope}, profile={report.Profile}): {report.UnreferencedCount} candidates{testOnlyPart}{ackPart} / {report.TotalEvaluated} evaluated ({report.EntryPointCount} entry points)");
        w.WriteLine($"Active detectors: {string.Join(", ", report.ActiveDetectors)}");

        if (report.TestOnlyCount is > 0)
        {
            var detail = includeTestOnly
                ? "included in candidates via --include-test-only"
                : "excluded from dead-code count; pass --include-test-only to include in candidates";
            w.WriteLine($"Test-only references: {report.TestOnlyCount} symbol(s) referenced only by test projects ({detail}).");
        }

        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            w.WriteLine($"Note: {report.Note}");
        }

        var dupTypeNames = report.Scope == NodeKind.Type ? CliFormatting.FindDuplicateTypeFullNames(graph) : null;
        foreach (var c in report.Candidates)
        {
            var displayName = FormatCandidateName(graph, dupTypeNames, c);
            var loc = c.Location is not null ? $" at {c.Location.ToShortString()}" : string.Empty;
            w.WriteLine($"  - [{c.Accessibility}] {displayName} — {c.Reason}{loc}");
        }

        if (report.Truncated || report.UnreferencedCount > report.Candidates.Count)
        {
            w.WriteLine($"  ... ({report.UnreferencedCount - report.Candidates.Count} more candidate(s) truncated; showing {report.Candidates.Count} of {report.UnreferencedCount}; pass --top to adjust)");
        }

        if (report.TestOnlyCandidates is { Count: > 0 })
        {
            w.WriteLine($"\nTest-Only Candidates ({report.TestOnlyCandidates.Count}):");
            foreach (var c in report.TestOnlyCandidates)
            {
                var displayName = FormatCandidateName(graph, dupTypeNames, c);
                var loc = c.Location is not null ? $" at {c.Location.ToShortString()}" : string.Empty;
                w.WriteLine($"  - [{c.Accessibility}] {displayName} — {c.Reason}{loc}");
            }
        }
    }

    private static string FormatCandidateName(CodeGraph graph, HashSet<string>? dupTypeNames, DeadCodeCandidate c) =>
        c.Kind == NodeKind.Type && dupTypeNames is not null
            ? CliFormatting.DisambiguateTypeName(graph, dupTypeNames, c.NodeId, c.FullName, c.ProjectName)
            : c.FullName;
}

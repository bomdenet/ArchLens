using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Runtime;

namespace ArchLens.Cli;

internal static class BaselineCaptureRunner
{
    public static async Task<int> RunAsync(CliContext ctx)
    {
        var req = ctx.Request;
        var (fingerprint, ruleRequiresMethods) = BaselineResolver.ResolveBaselineRuleFingerprint(ctx, req.Options, req.TargetPath);
        var includeMethods = req.IncludeMethods || ruleRequiresMethods;
        var extractionOptions = ctx.BuildExtractionOptions(includeMethodsOverride: includeMethods);
        var snapshot = await ctx.SessionManager.GetOrLoadAsync(req.TargetPath, forceRefresh: req.ForceRefresh, extractionOptions);

        var gateExit = ctx.CheckEmptyWorkspaceGates(snapshot, requireAnalyzableProjects: true);
        if (gateExit.HasValue) return gateExit.Value;

        var degradedExit = ctx.CheckDegradedGate(snapshot.Graph.LoadStatus, req.IncludeDegraded, "baseline capture");
        if (degradedExit.HasValue) return degradedExit.Value;

        var savePath = !string.IsNullOrWhiteSpace(req.OutputFile)
            ? CliContext.ResolveOutputFilePath(req.OutputFile, BaselineStore.DefaultFileName)
            : Path.Combine(snapshot.Graph.RootPath, BaselineStore.DefaultFileName);

        var snapshotToSave = snapshot with { RuleConfigurationFingerprint = fingerprint };
        BaselineStore.Save(savePath, snapshotToSave);

        var sqliteSaved = false;
        if (ctx.PersistentCache is not null)
        {
            var gitHead = GitWorktreeBaselineExtractor.TryGetGitHeadSha(req.TargetPath);
            ctx.SessionManager.SavePersistentBaseline(req.TargetPath, snapshotToSave, extractionOptions, gitHead);
            sqliteSaved = true;
        }

        if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(new
            {
                status = "baseline_saved",
                baselineFile = savePath,
                sqliteBaselineSaved = sqliteSaved,
                snapshotId = snapshot.SnapshotId,
                capturedAt = snapshot.CapturedAt,
                typeCount = snapshot.Graph.GetNodes(NodeKind.Type).Count(),
                edgeCount = snapshot.Graph.Edges.Count,
                loadStatus = snapshot.Graph.LoadStatus is { } blLs && (blLs.Degraded || blLs.Approximate) ? blLs : null
            }, ctx.JsonOpts), null);
        }
        else
        {
            Console.WriteLine($"Saved baseline '{snapshot.SnapshotId}' to {savePath} ({snapshot.Graph.GetNodes(NodeKind.Type).Count()} types, {snapshot.Graph.Edges.Count} edges).");
            if (snapshot.Graph.LoadStatus is { } blLs && (blLs.Degraded || blLs.Approximate))
            {
                CliFormatting.WriteLoadStatusTextNotice(Console.Out, blLs);
            }
        }
        return 0;
    }
}

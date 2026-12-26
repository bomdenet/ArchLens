using ArchLens.Extraction.Roslyn;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        MsBuildBootstrapper.EnsureRegistered();

        var parsed = CliOptionsParser.Parse(args);
        if (parsed.EarlyExit || parsed.Request is null)
        {
            return parsed.ExitCode;
        }

        var wallStart = System.Diagnostics.Stopwatch.GetTimestamp();
        using var ctx = new CliContext(parsed.Request);
        try
        {
            return await DispatchAsync(ctx);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("cli", "Unhandled CLI exception.", ex);
            return ctx.HandleUnhandledException(ex);
        }
        finally
        {
            CliTimingReporter.WriteIfVerbose(
                parsed.Request,
                ArchLens.Runtime.SessionTimingRecorder.GetLast(ctx.SessionManager),
                System.Diagnostics.Stopwatch.GetElapsedTime(wallStart));
        }
    }

    private static Task<int> DispatchAsync(CliContext ctx) =>
        ctx.Request.Command switch
        {
            "query" when ctx.Request.Options.ContainsKey("schema") => Task.FromResult(QueryCommand.RunSchema(ctx)),
            "presets" => Task.FromResult(InitPresetsCommand.RunPresets(ctx)),
            "init" => InitPresetsCommand.RunInitAsync(ctx),
            "suggest-config" => InitPresetsCommand.RunSuggestConfigAsync(ctx),
            "baseline" => BaselineDiffCommand.RunBaselineAsync(ctx),
            "diff" => BaselineDiffCommand.RunDiffAsync(ctx),
            "report" => ReportCommand.RunAsync(ctx),
            "batch" => BatchCommand.RunAsync(ctx),
            _ => StandardCommandDispatcher.ExecuteAsync(ctx)
        };
}

namespace ArchLens.Cli;

internal static class ReportCommand
{
    public static Task<int> RunAsync(CliContext ctx) => ReportRunner.RunAsync(ctx);
}

namespace ArchLens.Cli;

internal static class BatchCommand
{
    public static Task<int> RunAsync(CliContext ctx) => BatchRunner.RunAsync(ctx);

    internal static List<string> SplitBatchCommands(string input) => BatchCommandParser.SplitBatchCommands(input);

    internal static string[] SplitBatchArgs(string input) => BatchCommandParser.SplitBatchArgs(input);
}

using System.Globalization;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Query;

namespace ArchLens.Cli;

internal static class QueryCommand
{
    public static int RunSchema(CliContext ctx)
    {
        var req = ctx.Request;
        if (req.JsonOutput)
        {
            ctx.WriteOutput(JsonSerializer.Serialize(new
            {
                tables = GraphSqlQueryEngine.GetCompactSchema(),
                note = "PRAGMA is disabled in read-only mode. Query 'SELECT * FROM schema_info' or use the tables/columns listed above."
            }, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteOutput(GraphSqlQueryEngine.SchemaDocumentation, req.OutputFile);
        }
        return 0;
    }

    public static int Run(CliContext ctx, ArchitectureSnapshot snapshot, LoadedPlugins plugins)
    {
        var req = ctx.Request;
        using var sqlEngine = new GraphSqlQueryEngine();
        var maxRows = int.TryParse(req.Options.GetValueOrDefault("max-rows"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mr) ? mr : 100;
        var result = sqlEngine.Execute(snapshot.Graph, req.Positionals[1], maxRows, plugins.MetricCalculators);
        var capNote = maxRows > 500
            ? $"Requested --max-rows ({maxRows}) exceeded the 500-row ceiling; results were capped at 500 rows."
            : null;

        if (req.JsonOutput)
        {
            var qLs = snapshot.Graph.LoadStatus;
            object payload = qLs is not null || capNote is not null
                ? new
                {
                    result.Columns,
                    result.Rows,
                    result.RowCount,
                    result.Truncated,
                    note = capNote,
                    loadStatus = qLs
                }
                : result;
            ctx.WriteOutput(JsonSerializer.Serialize(payload, ctx.JsonOpts), req.OutputFile);
        }
        else
        {
            ctx.WriteTextOutput(w => RenderText(w, snapshot.Graph, result, maxRows), req.OutputFile);
        }
        return 0;
    }

    private static void RenderText(TextWriter w, CodeGraph graph, SqlQueryResult result, int maxRows)
    {
        w.WriteLine(string.Join(" | ", result.Columns));
        w.WriteLine(new string('-', Math.Min(120, result.Columns.Sum(c => c.Length + 3))));
        foreach (var row in result.Rows)
        {
            w.WriteLine(string.Join(" | ", result.Columns.Select(c => FormatCell(row.GetValueOrDefault(c)))));
        }
        if (result.Truncated)
        {
            var capNote = maxRows > 500 ? $" (requested --max-rows {maxRows} was capped at max 500)" : string.Empty;
            w.WriteLine($"... (truncated at {result.RowCount} rows{capNote})");
        }
        CliFormatting.WriteLoadStatusTextNotice(w, graph.LoadStatus);
    }

    private static string FormatCell(object? val) =>
        val switch
        {
            null => "NULL",
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            _ => val.ToString() ?? "NULL"
        };
}

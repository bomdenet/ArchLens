using System.Globalization;
using ArchLens.Model;

namespace ArchLens.Cli;

internal static class CliTimingReporter
{
    public static void WriteIfVerbose(
        CliCommandRequest request,
        ExtractionTimingBreakdown? timing,
        TimeSpan totalElapsed)
    {
        if (!request.Options.ContainsKey("verbose"))
        {
            return;
        }

        if (timing is not null)
        {
            var parts = new List<string>(8)
            {
                $"backend={timing.Backend}",
                $"cache={timing.CacheStatus}"
            };
            AddPhase(parts, "cacheLookup", timing.CacheLookupMs);
            AddPhase(parts, "resolve", timing.TargetResolveMs);
            AddPhase(parts, "load", timing.WorkspaceLoadMs);
            AddPhase(parts, "compile", timing.CompileMs);
            AddPhase(parts, "extract", timing.ExtractionMs);
            AddPhase(parts, "finalize", timing.FinalizeMs);
            AddPhase(parts, "cachePersist", timing.CachePersistMs);
            AddPhase(parts, "extractTotal", timing.TotalMs);
            Console.Error.WriteLine($"[timing] {string.Join(" ", parts)}");
        }

        Console.Error.WriteLine(
            $"[timing] command={request.Command} wallTotal={totalElapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)}ms");
    }

    private static void AddPhase(List<string> parts, string name, double? ms)
    {
        if (ms.HasValue)
        {
            parts.Add($"{name}={ms.Value.ToString("F1", CultureInfo.InvariantCulture)}ms");
        }
    }
}

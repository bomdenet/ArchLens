using System.Diagnostics;
using System.Runtime.CompilerServices;
using ArchLens.Model;

namespace ArchLens.Runtime;

/// <summary>
/// Tracks latest phase-timing telemetry per <see cref="WorkspaceSessionManager"/> instance
/// without adding timing DTO coupling to the session manager's public surface.
/// </summary>
public static class SessionTimingRecorder
{
    private static readonly ConditionalWeakTable<WorkspaceSessionManager, ExtractionTimingBreakdown> LastBySession = new();

    public static ExtractionTimingBreakdown? GetLast(WorkspaceSessionManager sessionManager) =>
        LastBySession.TryGetValue(sessionManager, out var timing) ? timing : null;

    internal static long StartTimestamp() => Stopwatch.GetTimestamp();

    internal static double ElapsedMs(long startTimestamp) => Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    internal static void RecordCacheHit(
        WorkspaceSessionManager sessionManager,
        CodeGraph graph,
        string backend,
        string cacheStatus,
        long opStart,
        double? cacheLookupMs = null)
    {
        var elapsedMs = Stopwatch.GetElapsedTime(opStart).TotalMilliseconds;
        var timing = new ExtractionTimingBreakdown
        {
            Backend = backend,
            CacheStatus = cacheStatus,
            TotalMs = elapsedMs,
            CacheLookupMs = cacheLookupMs ?? elapsedMs
        };
        Attach(sessionManager, graph, timing);
    }

    internal static void RecordLoad(
        WorkspaceSessionManager sessionManager,
        CodeGraph graph,
        string backend,
        string cacheStatus,
        long opStart,
        double? cacheLookupMs,
        double cachePersistMs)
    {
        var baseTiming = ExtractionTimingStore.TryGet(graph, out var inner) ? inner : null;
        var timing = (baseTiming ?? new ExtractionTimingBreakdown
        {
            Backend = backend,
            CacheStatus = cacheStatus
        }) with
        {
            CacheStatus = cacheStatus,
            CacheLookupMs = cacheLookupMs,
            CachePersistMs = cachePersistMs,
            TotalMs = Stopwatch.GetElapsedTime(opStart).TotalMilliseconds
        };
        Attach(sessionManager, graph, timing);
    }

    private static void Attach(WorkspaceSessionManager sessionManager, CodeGraph graph, ExtractionTimingBreakdown timing)
    {
        ExtractionTimingStore.Attach(graph, timing);
        LastBySession.AddOrUpdate(sessionManager, timing);
    }
}

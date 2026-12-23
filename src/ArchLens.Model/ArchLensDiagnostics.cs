using System.Diagnostics;

namespace ArchLens.Model;

public sealed record RuntimeDiagnosticEvent(
    string Category,
    string Message,
    Exception? Exception = null);

/// <summary>
/// Zero-overhead opt-in diagnostic sink for best-effort fallback paths (cache persistence,
/// file watchers, metadata discovery, and analyzer probing) without polluting CLI/MCP stdout.
/// </summary>
public static class ArchLensDiagnostics
{
    public static event Action<RuntimeDiagnosticEvent>? DiagnosticReported;

    public static void Report(string category, string message, Exception? exception = null)
    {
        var handler = DiagnosticReported;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler(new RuntimeDiagnosticEvent(category, message, exception));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"ArchLensDiagnostics listener failed: {ex.Message}");
        }
    }
}

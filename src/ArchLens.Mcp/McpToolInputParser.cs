using ArchLens.Analysis;
using ArchLens.Model;
using ModelContextProtocol.Protocol;

namespace ArchLens.Mcp;

internal static class McpToolInputParser
{
    public static async Task<CallToolResult> ExecuteSafeAsync(
        string? path,
        Func<Task<CallToolResult>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("mcp", $"Tool call failed for path '{path}'.", ex);
            return McpResponseFormatter.FromException(ex, path);
        }
    }

    public static void RequirePositive(int value, string paramName)
    {
        if (value < 1)
        {
            throw new ArgumentException($"Parameter '{paramName}' must be >= 1 (received {value}).");
        }
    }

    public static void RequireNonNegative(int value, string paramName)
    {
        if (value < 0)
        {
            throw new ArgumentException($"Parameter '{paramName}' must be >= 0 (received {value}).");
        }
    }

    public static void ValidateFilterGlob(string? filter) =>
        ValidateNamedGlob(filter, "filter");

    public static void ValidateNamedGlob(string? pattern, string paramName)
    {
        try
        {
            GlobMatcher.ValidatePattern(pattern, $"parameter '{paramName}'");
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message);
        }
    }

    public static IReadOnlyList<string>? ParseCategories(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? null
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static HashSet<string>? ParseRuleIdSet(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var items = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length == 0 ? null : new HashSet<string>(items, StringComparer.OrdinalIgnoreCase);
    }

    public static RuleSeverity? ParseSeverityFilter(string? raw)
    {
        if (raw is null) return RuleSeverity.Warning;
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("Parameter 'minSeverity' cannot be empty or whitespace. Supported values: 'info', 'warning', 'error'.");
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "error" or "err" => RuleSeverity.Error,
            "warning" or "warn" => RuleSeverity.Warning,
            "info" or "information" or "note" => RuleSeverity.Info,
            _ => throw new ArgumentException($"Unknown minSeverity '{raw}'. Supported values: 'info', 'warning', 'error'.")
        };
    }

    public static string ResolveAnalyzerProfile(string? explicitProfile)
    {
        if (string.IsNullOrWhiteSpace(explicitProfile))
        {
            return "architectural";
        }

        return explicitProfile.Trim().ToLowerInvariant() switch
        {
            "architectural" or "arch" => "architectural",
            "project" => "project",
            "all" or "default" => "all",
            _ => throw new ArgumentException(
                $"Unknown analyzer profile '{explicitProfile}'. Supported profiles: 'architectural', 'project', 'all'.",
                nameof(explicitProfile))
        };
    }

    public static NodeKind ParseScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "project" => NodeKind.Project,
        "namespace" => NodeKind.Namespace,
        "type" => NodeKind.Type,
        "method" => NodeKind.Method,
        _ => throw new ArgumentException($"Unknown scope '{scope}'. Supported values: 'project', 'namespace', 'type', 'method'.", nameof(scope))
    };

    public static NodeKind ParseHotspotsScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "type" => NodeKind.Type,
        "namespace" => NodeKind.Namespace,
        "method" => NodeKind.Method,
        _ => throw new ArgumentException($"Unknown hotspots scope '{scope}'. Supported values: 'type', 'namespace', 'method'.", nameof(scope))
    };

    public static NodeKind ParseDeadCodeScope(string scope) => scope.Trim().ToLowerInvariant() switch
    {
        "type" => NodeKind.Type,
        "method" => NodeKind.Method,
        _ => throw new ArgumentException($"Unknown dead_code scope '{scope}'. Supported values: 'type', 'method'.", nameof(scope))
    };

    public static string? NormalizeTfm(string? targetFramework) =>
        string.IsNullOrWhiteSpace(targetFramework) ? null : targetFramework.Trim();

    public static string ValidateDependencyGraphFormat(string format) => format.Trim().ToLowerInvariant() switch
    {
        "compact" => "compact",
        "full" or "objects" => "full",
        "names" => "names",
        _ => throw new ArgumentException($"Unknown dependency_graph format '{format}'. Supported values: 'compact', 'full', 'names'.", nameof(format))
    };

    public static List<string> FormatDisambiguatedCandidates(IReadOnlyList<CodeNode> ambiguous, out bool hasProjPrefix)
    {
        hasProjPrefix = ambiguous.GroupBy(c => c.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1);
        var useId = hasProjPrefix;
        return ambiguous.Take(15).Select(c => useId ? c.Id : c.FullName).ToList();
    }

    public static string? AppendWorkspaceSelectionNote(string? note, CodeGraph graph)
    {
        var multiSln = graph.Diagnostics
            .FirstOrDefault(d => d.Severity == ExtractionDiagnosticSeverity.Warning &&
                                 d.Message.StartsWith("Multiple solution files found", StringComparison.OrdinalIgnoreCase))?.Message;
        if (string.IsNullOrWhiteSpace(multiSln)) return note;
        return string.IsNullOrWhiteSpace(note) ? multiSln : $"{note} {multiSln}";
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Mcp;

internal static partial class McpFormattingHelpers
{
    private const int MaxCompactMethodParamListLength = 100;

    [GeneratedRegex(@"(?:global::)?\b(?:[A-Za-z_][A-Za-z0-9_]*\.)+", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedNamespacePrefixRegex();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static object FormatEdgeDto(SymbolDependencyDto d) => new
    {
        target = d.TargetId,
        kinds = d.Kinds,
        weight = d.Weight,
        location = d.Location?.ToShortString()
    };

    public static string CompactMethodDisplayName(string fullName)
    {
        var openParen = fullName.IndexOf('(');
        if (openParen < 0)
        {
            return fullName;
        }

        var header = fullName[..openParen];
        var closeParen = fullName.LastIndexOf(')');
        var hasClosingParen = closeParen > openParen;
        var rawParams = hasClosingParen
            ? fullName[(openParen + 1)..closeParen]
            : fullName[(openParen + 1)..];
        var suffix = hasClosingParen ? fullName[(closeParen + 1)..] : string.Empty;

        var compactParams = QualifiedNamespacePrefixRegex().Replace(rawParams, string.Empty);
        if (compactParams.Length > MaxCompactMethodParamListLength)
        {
            compactParams = TruncateParameterList(compactParams, MaxCompactMethodParamListLength);
        }

        return hasClosingParen
            ? $"{header}({compactParams}){suffix}"
            : $"{header}({compactParams}";
    }

    private static string TruncateParameterList(string paramList, int maxLength)
    {
        const string commaEllipsis = ", ...";
        const string ellipsis = "...";
        if (paramList.Length <= maxLength)
        {
            return paramList;
        }

        var commaLimit = Math.Min(maxLength - commaEllipsis.Length, paramList.Length - 1);
        if (commaLimit > 0)
        {
            var cut = paramList.LastIndexOf(',', commaLimit);
            if (cut >= maxLength / 3)
            {
                return paramList[..cut].TrimEnd() + commaEllipsis;
            }
        }

        var budget = Math.Max(1, maxLength - ellipsis.Length);
        return paramList[..budget].TrimEnd(' ', ',', '<', '(') + ellipsis;
    }

    public static string SummarizeDiagnosticMessage(string message)
    {
        var singleLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= 220 ? singleLine : singleLine[..217] + "...";
    }

    public static bool ShouldIncludeLoadStatus(GraphLoadStatus? status) =>
        status is not null && (status.Degraded || status.Approximate);

    public static object? FormatCompactLoadStatus(GraphLoadStatus? status)
    {
        if (!ShouldIncludeLoadStatus(status))
        {
            return null;
        }

        var s = status!;
        if (s.Degraded)
        {
            return new
            {
                backend = s.Backend,
                projectsExpected = s.ProjectsExpected,
                projectsLoaded = s.ProjectsLoaded,
                projectsDegraded = s.ProjectsDegraded,
                degraded = true,
                approximate = s.Approximate ? (bool?)true : null,
                degradedProjects = s.DegradedProjects,
                note = $"Degraded workspace ({s.ProjectsLoaded}/{s.ProjectsExpected} projects loaded); call overview for full compile diagnostics."
            };
        }

        return new
        {
            backend = s.Backend,
            projectsExpected = s.ProjectsExpected,
            projectsLoaded = s.ProjectsLoaded,
            degraded = false,
            approximate = true,
            note = s.Note
        };
    }

    public static HashSet<string>? ParseFields(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static Dictionary<string, object?> StripNulls(Dictionary<string, object?> source) =>
        source.Where(kvp => kvp.Value is not null)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
}

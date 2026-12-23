using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;

namespace ArchLens.Mcp;

internal static class McpErrorFormatter
{
    public static CallToolResult Ok<T>(T payload) =>
        new()
        {
            Content = [new TextContentBlock { Text = JsonSerializer.Serialize(payload, McpFormattingHelpers.JsonOptions) }]
        };

    public static CallToolResult OkRaw(string text) =>
        new()
        {
            Content = [new TextContentBlock { Text = text }]
        };

    public static CallToolResult Error(string code, string message, string? path = null, string? hint = null) =>
        new()
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        error = code,
                        message,
                        path,
                        hint
                    }, McpFormattingHelpers.JsonOptions)
                }
            ]
        };

    public static CallToolResult ErrorWithCandidates(
        string code,
        string message,
        IReadOnlyList<string> candidates,
        string? path = null,
        string? hint = null) =>
        new()
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        error = code,
                        message,
                        candidates,
                        path,
                        hint
                    }, McpFormattingHelpers.JsonOptions)
                }
            ]
        };

    public static CallToolResult FromException(Exception ex, string? path = null)
    {
        var cleanMessage = CleanExceptionMessage(ex);
        var (code, hint) = ClassifyException(ex, cleanMessage);

        return new CallToolResult
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        error = code,
                        message = cleanMessage,
                        exceptionType = code == "internal_error" ? ex.GetType().Name : null,
                        path,
                        hint
                    }, McpFormattingHelpers.JsonOptions)
                }
            ]
        };
    }

    private static (string Code, string Hint) ClassifyException(Exception ex, string cleanMessage)
    {
        (string Code, string Hint) match;
        if (TryClassifyNotFoundAndNotSupported(ex, cleanMessage, out match)) return match;
        if (TryClassifyArgumentException(ex, cleanMessage, out match)) return match;
        if (TryClassifyTimeoutAndSdk(ex, cleanMessage, out match)) return match;
        if (TryClassifyDataAndOperationException(ex, cleanMessage, out match)) return match;
        return ClassifyRemaining(ex);
    }

    private static bool TryClassifyNotFoundAndNotSupported(
        Exception ex,
        string cleanMessage,
        out (string Code, string Hint) result)
    {
        if (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            result = (
                "path_not_found",
                "Pass an existing .slnx, .sln, .csproj, .dll, .exe file or a directory containing one.");
            return true;
        }
        if (ex is not NotSupportedException)
        {
            result = default;
            return false;
        }
        if (cleanMessage.Contains("No rule provider", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "invalid_argument",
                "Pass a .yaml or .yml file to rulesPath, or omit rulesPath to auto-discover .archlens.yaml or use a preset.");
            return true;
        }
        if (cleanMessage.Contains("C# source target", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "unsupported_target",
                "Pass a .slnx, .sln, .csproj, or C# source directory (this tool requires Roslyn source extraction and cannot run on compiled .dll/.exe binaries).");
            return true;
        }
        if (cleanMessage.Contains("Roslyn source extraction", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "unsupported_target",
                "Pass backend 'roslyn' or 'auto' with a C# source target (.slnx, .sln, .csproj, or source directory).");
            return true;
        }
        result = (
            "unsupported_target",
            "Pass a .slnx, .sln, .csproj, .dll, .exe file (or directory), or use backend 'auto', 'roslyn', or 'il'.");
        return true;
    }

    private static bool TryClassifyArgumentException(
        Exception ex,
        string cleanMessage,
        out (string Code, string Hint) result)
    {
        if (ex is not ArgumentException)
        {
            result = default;
            return false;
        }
        if (cleanMessage.Contains("Parameter 'path' is required", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "invalid_argument",
                "Pass 'path' to query graph tables, or omit 'path' only when using includeSchema: true or querying 'schema_info'.");
            return true;
        }
        if (cleanMessage.Contains("Parameter 'sql' is required", StringComparison.OrdinalIgnoreCase) ||
            cleanMessage.Contains("Provide 'path' and 'sql'", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "invalid_argument",
                "Provide 'path' and a read-only 'sql' SELECT/WITH query, or set includeSchema: true to inspect tables and columns.");
            return true;
        }
        if (cleanMessage.Contains("SQL", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "invalid_argument",
                "Check SQL syntax (must start with SELECT, WITH, or EXPLAIN) or pass includeSchema: true to inspect tables and columns.");
            return true;
        }
        result = (
            "invalid_argument",
            "Check the tool parameter values and try again.");
        return true;
    }

    private static bool TryClassifyTimeoutAndSdk(
        Exception ex,
        string cleanMessage,
        out (string Code, string Hint) result)
    {
        if (ex is TimeoutException)
        {
            result = (
                "timeout",
                "Simplify the query or reduce the requested scope/limit.");
            return true;
        }
        if (ex is InvalidOperationException &&
            cleanMessage.Contains("No built .NET assemblies", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "assemblies_not_built",
                "Run 'dotnet build' on the target solution/project first, or pass backend: 'roslyn'.");
            return true;
        }
        if (cleanMessage.Contains("hostfxr_resolve_sdk2", StringComparison.OrdinalIgnoreCase))
        {
            result = (
                "sdk_not_found",
                "The .NET SDK version required by global.json is not installed on this machine. Install the required SDK (check 'dotnet --list-sdks'), update global.json, or pass backend: 'il' on pre-built assemblies.");
            return true;
        }
        result = default;
        return false;
    }

    private static bool TryClassifyDataAndOperationException(
        Exception ex,
        string cleanMessage,
        out (string Code, string Hint) result)
    {
        if (ex is InvalidDataException)
        {
            if (cleanMessage.StartsWith("Rules file not found:", StringComparison.OrdinalIgnoreCase))
            {
                result = (
                    "rules_file_not_found",
                    "Pass an existing .archlens.yaml/.yml file to rulesPath, or omit rulesPath to auto-discover or use a preset.");
                return true;
            }
            if (cleanMessage.StartsWith("Invalid baseline", StringComparison.OrdinalIgnoreCase))
            {
                result = (
                    "invalid_operation",
                    "Pass a valid .archlens-baseline.json file generated by 'diff(saveBaseline: true)' or 'archlens baseline'.");
                return true;
            }
            if (cleanMessage.Contains("YAML", StringComparison.OrdinalIgnoreCase) ||
                cleanMessage.Contains("rule definition", StringComparison.OrdinalIgnoreCase))
            {
                result = (
                    "invalid_operation",
                    "Check archlens://rules/reference for valid YAML rule types and required fields.");
                return true;
            }
            result = default;
            return false;
        }
        if (ex is InvalidOperationException)
        {
            if (cleanMessage.Contains("circular project reference", StringComparison.OrdinalIgnoreCase))
            {
                result = (
                    "invalid_operation",
                    "Remove one of the circular <ProjectReference> entries between the listed projects and retry.");
                return true;
            }
            if (cleanMessage.Contains("SQLite", StringComparison.OrdinalIgnoreCase) ||
                cleanMessage.Contains("SQL", StringComparison.OrdinalIgnoreCase))
            {
                result = (
                    "invalid_operation",
                    "Pass includeSchema: true or query 'SELECT * FROM schema_info' to inspect available tables and columns.");
                return true;
            }
            result = default;
            return false;
        }
        if (ex is System.Xml.XmlException)
        {
            result = (
                "invalid_operation",
                "Fix the XML syntax error in the target .slnx/.csproj or MSBuild props/targets file and retry.");
            return true;
        }
        result = default;
        return false;
    }

    private static (string Code, string Hint) ClassifyRemaining(Exception ex)
    {
        if (ex.GetType().Name.Equals("SolutionException", StringComparison.Ordinal))
        {
            return (
                "invalid_operation",
                "Fix the syntax error in the target .sln/.slnx solution file and retry.");
        }
        if (ex is InvalidOperationException or InvalidDataException)
        {
            return (
                "invalid_operation",
                "Inspect the error message and input files, then retry.");
        }
        return (
            "internal_error",
            "Check server logs or retry with refresh: true.");
    }

    public static string CleanExceptionMessage(Exception ex)
    {
        var msg = ex.Message;

        if (ex is ArgumentException argEx && !string.IsNullOrEmpty(argEx.ParamName))
        {
            var suffix = $" (Parameter '{argEx.ParamName}')";
            if (msg.EndsWith(suffix, StringComparison.Ordinal))
            {
                msg = msg[..^suffix.Length];
            }
        }

        if (msg.Contains("will cause a circular reference", StringComparison.OrdinalIgnoreCase) &&
            msg.Contains("ProjectId", StringComparison.Ordinal))
        {
            var matches = Regex.Matches(msg, @"\(ProjectId,\s*#[0-9a-fA-F\-]+\s*-\s*([^)]+)\)");
            if (matches.Count >= 2)
            {
                var p1 = Path.GetFileName(matches[0].Groups[1].Value.Trim());
                var p2 = Path.GetFileName(matches[1].Groups[1].Value.Trim());
                return $"Circular project reference detected between '{p1}' and '{p2}'. MSBuild cannot load solutions with circular <ProjectReference> chains.";
            }
        }

        return msg;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using ArchLens.Mcp.Feedback;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace ArchLens.Mcp;

/// <summary>
/// Post-processes MCP <c>tools/list</c> responses to enforce strict schemas, inject JSON Schema
/// <c>enum</c> constraints on strictly enumerated string parameters, and hide <c>give_feedback</c>
/// when feedback collection is disabled.
/// </summary>
internal static class McpSchemaEnhancer
{
    private static readonly IReadOnlyDictionary<string, string[]> GlobalEnums =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["backend"] = ["roslyn", "il"],
            ["minSeverity"] = ["info", "warning", "error"],
            ["lifetime"] = ["singleton", "scoped", "transient"]
        };

    private static readonly IReadOnlyDictionary<(string Tool, string Param), string[]> ToolSpecificEnums =
        new Dictionary<(string, string), string[]>
        {
            [("dependency_graph", "scope")] = ["project", "namespace", "type", "method"],
            [("dependency_graph", "format")] = ["compact", "full", "names"],
            [("export_diagram", "scope")] = ["project", "namespace", "type", "method"],
            [("export_diagram", "format")] = ["mermaid", "dot", "structurizr"],
            [("hotspots", "scope")] = ["type", "namespace", "method"],
            [("dead_code", "scope")] = ["type", "method"],
            [("dead_code", "profile")] = ["auto", "app", "lib", "strict"],
            [("analyzers", "profile")] = ["architectural", "project", "all"],
            [("give_feedback", "category")] = ["bug", "missing_feature", "usability", "performance", "security", "other"],
            [("give_feedback", "severity")] = ["low", "medium", "high"]
        };

    public static void ApplyListToolsFilter(ListToolsResult result, FeedbackMode feedbackMode)
    {
        if (result.Tools is not { Count: > 0 })
        {
            return;
        }

        if (feedbackMode == FeedbackMode.Off)
        {
            for (var i = result.Tools.Count - 1; i >= 0; i--)
            {
                if (string.Equals(result.Tools[i].Name, "give_feedback", StringComparison.Ordinal))
                {
                    result.Tools.RemoveAt(i);
                }
            }
        }

        foreach (var tool in result.Tools)
        {
            if (tool.InputSchema.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var node = JsonNode.Parse(tool.InputSchema.GetRawText())?.AsObject();
            if (node is null)
            {
                continue;
            }

            var modified = false;
            if (!node.ContainsKey("additionalProperties"))
            {
                node["additionalProperties"] = false;
                modified = true;
            }

            if (node["properties"] is JsonObject props)
            {
                foreach (var (paramName, propNode) in props)
                {
                    if (propNode is not JsonObject propObj)
                    {
                        continue;
                    }

                    if (propObj["default"] is null && propObj.ContainsKey("default"))
                    {
                        propObj.Remove("default");
                        modified = true;
                    }

                    if (TryGetEnumValues(tool.Name, paramName, out var enumValues))
                    {
                        var arr = new JsonArray();
                        foreach (var v in enumValues)
                        {
                            arr.Add(v);
                        }
                        if (IsNullableSchemaType(propObj))
                        {
                            arr.Add((JsonNode?)null);
                        }
                        propObj["enum"] = arr;
                        modified = true;
                    }
                }
            }

            if (modified)
            {
                using var doc = JsonDocument.Parse(node.ToJsonString());
                tool.InputSchema = doc.RootElement.Clone();
            }
        }
    }

    private static bool IsNullableSchemaType(JsonObject propObj) =>
        propObj["type"] is JsonArray typeArr &&
        typeArr.Any(t => t is JsonValue val &&
                         val.TryGetValue<string>(out var s) &&
                         string.Equals(s, "null", StringComparison.Ordinal));

    private static bool TryGetEnumValues(string toolName, string paramName, out string[] values)
    {
        if (ToolSpecificEnums.TryGetValue((toolName, paramName), out values!))
        {
            return true;
        }

        return GlobalEnums.TryGetValue(paramName, out values!);
    }
}

/// <summary>
/// Writes warnings and genuine unhandled errors to stderr (keeping stdout clean for JSON-RPC),
/// while suppressing noisy stack traces for expected client-facing <see cref="McpProtocolException"/>s.
/// </summary>
internal sealed class CleanStderrLoggerProvider(LogLevel minLevel = LogLevel.Warning) : ILoggerProvider
{
    private readonly TextWriter _writer = Console.Error;

    internal CleanStderrLoggerProvider(TextWriter writer, LogLevel minLevel = LogLevel.Warning)
        : this(minLevel)
    {
        _writer = writer;
    }

    public ILogger CreateLogger(string categoryName) => new CleanStderrLogger(_writer, categoryName, minLevel);

    public void Dispose() { }

    internal static bool IsExpectedProtocolException(Exception? ex) =>
        ex is McpProtocolException
        {
            ErrorCode: McpErrorCode.InvalidParams or McpErrorCode.ResourceNotFound or McpErrorCode.MethodNotFound
        };

    private sealed class CleanStderrLogger(TextWriter writer, string categoryName, LogLevel minLevel) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            if (IsExpectedProtocolException(exception))
            {
                return;
            }

            if (categoryName.StartsWith("ModelContextProtocol", StringComparison.Ordinal) &&
                logLevel < LogLevel.Error)
            {
                return;
            }

            var message = formatter(state, exception);
            if (string.IsNullOrWhiteSpace(message) && exception is null)
            {
                return;
            }

            var levelTag = logLevel switch
            {
                LogLevel.Critical => "crit",
                LogLevel.Error => "fail",
                LogLevel.Warning => "warn",
                _ => "info"
            };

            lock (writer)
            {
                writer.WriteLine($"{levelTag}: {categoryName}[{eventId.Id}] {message}");
                if (exception is not null)
                {
                    writer.WriteLine(exception);
                }
            }
        }
    }
}

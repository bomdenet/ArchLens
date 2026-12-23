using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace ArchLens.Mcp;

/// <summary>
/// Validates MCP tool arguments against the reflected tool signatures before invocation.
/// </summary>
internal static class ToolArgumentValidator
{
    internal sealed record ToolParameterInfo(Type ParamType, bool IsRequired, bool IsNonNullable);

    internal sealed record ValidationError(string Message, string Hint);

    public static Dictionary<string, Dictionary<string, ToolParameterInfo>> BuildAllowedToolParameterMap(params Type[] toolTypes)
    {
        var nullabilityCtx = new NullabilityInfoContext();
        var map = new Dictionary<string, Dictionary<string, ToolParameterInfo>>(StringComparer.Ordinal);
        foreach (var type in toolTypes)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr is null || string.IsNullOrWhiteSpace(attr.Name))
                {
                    continue;
                }

                var paramMap = method.GetParameters()
                    .Where(p => p.ParameterType != typeof(CancellationToken) && !string.IsNullOrWhiteSpace(p.Name))
                    .ToDictionary(
                        p => p.Name!,
                        p =>
                        {
                            var isNonNullable = Nullable.GetUnderlyingType(p.ParameterType) is null &&
                                nullabilityCtx.Create(p).ReadState != NullabilityState.Nullable;
                            var isRequired = !p.HasDefaultValue && isNonNullable;
                            return new ToolParameterInfo(p.ParameterType, isRequired, isNonNullable);
                        },
                        StringComparer.Ordinal);
                map[attr.Name] = paramMap;
            }
        }
        return map;
    }

    public static ValidationError? Validate(
        string toolName,
        IDictionary<string, JsonElement> providedArgs,
        IReadOnlyDictionary<string, ToolParameterInfo> allowedParams,
        out Dictionary<string, JsonElement>? normalizedIntegralArgs)
    {
        normalizedIntegralArgs = null;

        var unknown = providedArgs.Keys
            .Where(k => !allowedParams.ContainsKey(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        if (unknown.Count > 0)
        {
            var supported = string.Join(", ", allowedParams.Keys.OrderBy(k => k, StringComparer.Ordinal));
            return new ValidationError(
                $"Unknown parameter(s) for '{toolName}': {string.Join(", ", unknown)}. Supported parameters: {supported}.",
                "Parameter names are case-sensitive camelCase. Inspect tools/list for exact names.");
        }

        // Enforce strict JSON value types matching tools/list schema (prevent stringified integers/booleans or null for non-nullable params)
        foreach (var (paramName, jsonVal) in providedArgs)
        {
            if (!allowedParams.TryGetValue(paramName, out var paramInfo))
            {
                continue;
            }

            var coreType = Nullable.GetUnderlyingType(paramInfo.ParamType) ?? paramInfo.ParamType;
            if (jsonVal.ValueKind == JsonValueKind.Null)
            {
                if (paramInfo.IsRequired)
                {
                    return new ValidationError(
                        $"Parameter '{paramName}' on '{toolName}' is required and cannot be null.",
                        "Pass a non-null value matching the parameter type in tools/list.");
                }

                if (paramInfo.IsNonNullable)
                {
                    var expectedKind = coreType == typeof(int)
                        ? "JSON integer"
                        : coreType == typeof(bool)
                            ? "JSON boolean"
                            : coreType == typeof(string)
                                ? "JSON string"
                                : coreType.Name;
                    return new ValidationError(
                        $"Invalid type for parameter '{paramName}' on '{toolName}': expected {expectedKind} (cannot be null; omit the parameter to use its default).",
                        $"Omit '{paramName}' or pass a valid {expectedKind}.");
                }
                continue;
            }

            var typeError = ValidateJsonType(toolName, paramName, coreType, jsonVal, ref normalizedIntegralArgs, providedArgs);
            if (typeError is not null)
            {
                return typeError;
            }
        }

        return null;
    }

    private static ValidationError? ValidateJsonType(
        string toolName,
        string paramName,
        Type coreType,
        JsonElement jsonVal,
        ref Dictionary<string, JsonElement>? normalizedIntegralArgs,
        IDictionary<string, JsonElement> providedArgs)
    {
        if (coreType == typeof(int))
        {
            var intError = ValidateIntegerJsonType(toolName, paramName, jsonVal, ref normalizedIntegralArgs, providedArgs);
            if (intError is not null)
            {
                return intError;
            }
        }

        return ValidateScalarJsonType(toolName, paramName, coreType, jsonVal);
    }

    private static ValidationError? ValidateIntegerJsonType(
        string toolName,
        string paramName,
        JsonElement jsonVal,
        ref Dictionary<string, JsonElement>? normalizedIntegralArgs,
        IDictionary<string, JsonElement> providedArgs)
    {
        if (jsonVal.ValueKind != JsonValueKind.Number)
        {
            return new ValidationError(
                $"Invalid type for parameter '{paramName}' on '{toolName}': expected JSON integer, got {jsonVal.ValueKind.ToString().ToLowerInvariant()}.",
                "Pass a 32-bit JSON integer (not a quoted string) for integer parameters.");
        }

        if (jsonVal.TryGetInt32(out _))
        {
            return null;
        }

        var rawText = jsonVal.GetRawText();
        if (jsonVal.TryGetDecimal(out var decVal))
        {
            if (decVal != decimal.Truncate(decVal))
            {
                return new ValidationError(
                    $"Invalid type for parameter '{paramName}' on '{toolName}': expected JSON integer, got non-integer number '{rawText}'.",
                    "Pass a whole 32-bit JSON integer for integer parameters.");
            }

            if (decVal < int.MinValue || decVal > int.MaxValue)
            {
                return new ValidationError(
                    $"Value '{rawText}' for parameter '{paramName}' on '{toolName}' is out of 32-bit integer range ({int.MinValue}..{int.MaxValue}).",
                    "Pass a 32-bit signed integer within range.");
            }

            normalizedIntegralArgs ??= new Dictionary<string, JsonElement>(providedArgs);
            normalizedIntegralArgs[paramName] = JsonSerializer.SerializeToElement((int)decVal);
            return null;
        }

        if (jsonVal.TryGetDouble(out var dblVal) && double.IsFinite(dblVal) && Math.Truncate(dblVal) == dblVal)
        {
            return new ValidationError(
                $"Value '{rawText}' for parameter '{paramName}' on '{toolName}' is out of 32-bit integer range ({int.MinValue}..{int.MaxValue}).",
                "Pass a 32-bit signed integer within range.");
        }

        return new ValidationError(
            $"Invalid type for parameter '{paramName}' on '{toolName}': expected JSON integer, got non-integer number '{rawText}'.",
            "Pass a 32-bit JSON integer for integer parameters.");
    }

    private static ValidationError? ValidateScalarJsonType(
        string toolName,
        string paramName,
        Type coreType,
        JsonElement jsonVal)
    {
        if (coreType == typeof(bool) &&
            jsonVal.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return new ValidationError(
                $"Invalid type for parameter '{paramName}' on '{toolName}': expected JSON boolean, got {jsonVal.ValueKind.ToString().ToLowerInvariant()}.",
                "Pass a JSON boolean (true or false) for boolean parameters.");
        }

        if (coreType == typeof(string) && jsonVal.ValueKind != JsonValueKind.String)
        {
            return new ValidationError(
                $"Invalid type for parameter '{paramName}' on '{toolName}': expected JSON string, got {jsonVal.ValueKind.ToString().ToLowerInvariant()}.",
                "Pass a JSON string for string parameters.");
        }

        return null;
    }
}

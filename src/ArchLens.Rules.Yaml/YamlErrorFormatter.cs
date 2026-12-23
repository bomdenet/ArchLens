using YamlDotNet.Core;

namespace ArchLens.Rules.Yaml;

internal static class YamlErrorFormatter
{
    public static string Format(YamlException ex, string? path)
    {
        var locationPrefix = string.IsNullOrWhiteSpace(path)
            ? $"Invalid YAML at line {ex.Start.Line}, column {ex.Start.Column}"
            : $"Invalid YAML in rules file '{path}' at line {ex.Start.Line}, column {ex.Start.Column}";

        var effectiveMessage = ex.Message;
        var inner = ex.InnerException;
        while (inner is not null)
        {
            if (effectiveMessage.Contains("Exception during deserialization", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(inner.Message))
            {
                effectiveMessage = inner.Message;
            }
            inner = inner.InnerException;
        }

        var detail = SanitizeMessage(effectiveMessage);
        if (ex.InnerException is FormatException fex && !string.IsNullOrWhiteSpace(fex.Message) &&
            !detail.Contains(fex.Message, StringComparison.Ordinal))
        {
            detail = $"{detail} ({fex.Message})";
        }

        var listHint = effectiveMessage.Contains("System.String", StringComparison.Ordinal) &&
                       effectiveMessage.Contains("deserialize", StringComparison.OrdinalIgnoreCase)
            ? " Hint: use 'presets:' (plural list) for multiple presets, or 'from_projects:' / 'to_projects:' / 'exclude_from_projects:' for project lists (singular keys expect a single string)."
            : string.Empty;

        return $"{locationPrefix}: {detail}{listHint}";
    }

    private static string SanitizeMessage(string message)
    {
        const string marker = "No node deserializer was able to deserialize the node into type ";
        var idx = message.IndexOf(marker, StringComparison.Ordinal);
        if (idx >= 0)
        {
            var typeSpec = message[(idx + marker.Length)..].Trim();
            return $"Invalid value type: expected {DescribeExpectedType(typeSpec)}.";
        }

        const string castMarker = "Invalid cast from '";
        var castIdx = message.IndexOf(castMarker, StringComparison.Ordinal);
        if (castIdx >= 0)
        {
            var toIdx = message.IndexOf("' to '", castIdx, StringComparison.Ordinal);
            if (toIdx > castIdx)
            {
                var fromSpec = message[(castIdx + castMarker.Length)..toIdx];
                var toSpec = message[(toIdx + 6)..].TrimEnd('.', '\'');
                return $"Invalid value type: expected {DescribeExpectedType(toSpec)} (got {DescribeExpectedType(fromSpec)}).";
            }
        }

        const string notFoundPrefix = "Property '";
        const string notFoundMarker = "' not found on type '";
        if (message.StartsWith(notFoundPrefix, StringComparison.Ordinal))
        {
            var markerIdx = message.IndexOf(notFoundMarker, notFoundPrefix.Length, StringComparison.Ordinal);
            if (markerIdx > notFoundPrefix.Length)
            {
                var propName = message[notFoundPrefix.Length..markerIdx];
                return $"Unknown YAML key '{propName}'. Check docs/rules-format.md (or archlens://rules/reference) for supported keys.";
            }
        }

        if (message.Contains("Expected 'SequenceStart'", StringComparison.OrdinalIgnoreCase))
            return "Invalid value type: expected a YAML list (e.g. ['item1', 'item2']).";
        if (message.Contains("Expected 'MappingStart'", StringComparison.OrdinalIgnoreCase))
            return "Invalid value type: expected a YAML mapping (key: value).";
        if (message.Contains("Expected 'Scalar'", StringComparison.OrdinalIgnoreCase))
            return "Invalid value type: expected a single scalar value (string, number, or boolean).";

        var versionIdx = message.IndexOf(", Version=", StringComparison.Ordinal);
        if (versionIdx > 0)
        {
            var assemblyComma = message.LastIndexOf(',', versionIdx - 1);
            if (assemblyComma > 0)
            {
                return message[..assemblyComma].TrimEnd() + ".";
            }
        }

        return message;
    }

    private static string DescribeExpectedType(string clrTypeSpec)
    {
        if (clrTypeSpec.Contains("System.Int32", StringComparison.Ordinal) ||
            clrTypeSpec.Contains("System.Int64", StringComparison.Ordinal))
            return "an integer";
        if (clrTypeSpec.Contains("System.Double", StringComparison.Ordinal) ||
            clrTypeSpec.Contains("System.Single", StringComparison.Ordinal) ||
            clrTypeSpec.Contains("System.Decimal", StringComparison.Ordinal))
            return "a number";
        if (clrTypeSpec.Contains("System.Boolean", StringComparison.Ordinal))
            return "a boolean (true or false)";
        if (clrTypeSpec.Contains("System.Collections.Generic.List", StringComparison.Ordinal))
            return "a YAML list";
        if (clrTypeSpec.Contains("System.Collections.Generic.Dictionary", StringComparison.Ordinal))
            return "a YAML mapping";
        if (clrTypeSpec.Contains("System.String", StringComparison.Ordinal))
            return "a string";
        return "a valid YAML value";
    }
}

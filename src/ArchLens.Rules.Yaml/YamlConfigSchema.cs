using ArchLens.Analysis;
using ArchLens.Model;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace ArchLens.Rules.Yaml;

internal sealed class ArchLensYamlConfig
{
    public int Version { get; set; } = 1;
    public string? Preset { get; set; }
    public List<string>? Presets { get; set; }
    public string? RootNamespace { get; set; }
    public Dictionary<string, StringOrList?>? Layers { get; set; }
    public List<string>? Exclude { get; set; }
    public List<AcknowledgeEntry>? Acknowledge { get; set; }
    public List<RuleEntry>? Rules { get; set; }
}

internal sealed class AcknowledgeEntry
{
    public string? Symbol { get; set; }
    public string? Reason { get; set; }
    public double? MaxValue { get; set; }
    public int? MaxLines { get; set; }
    public int? MaxComplexity { get; set; }
    public int? MaxCoupling { get; set; }

    public static IReadOnlyList<DeadCodeAcknowledgement> ParseDeadCode(List<AcknowledgeEntry>? entries)
    {
        if (entries is null || entries.Count == 0)
        {
            return [];
        }

        var result = new List<DeadCodeAcknowledgement>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var symbol = ParseAcknowledgementSymbol(e, i);
            if (e.MaxValue.HasValue || e.MaxLines.HasValue || e.MaxComplexity.HasValue || e.MaxCoupling.HasValue)
            {
                throw new InvalidOperationException("Acknowledgement limits are only supported on 'max_metric' and 'god_class' rules.");
            }
            result.Add(new DeadCodeAcknowledgement(symbol, e.Reason?.Trim() ?? string.Empty));
        }
        return result;
    }

    public static IReadOnlyList<MetricAcknowledgement> ParseMetrics(
        List<AcknowledgeEntry>? entries, string ruleId, bool godClass)
    {
        if (entries is not { Count: > 0 }) return [];

        var result = new List<MetricAcknowledgement>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var symbol = ParseAcknowledgementSymbol(entry, i);
            if (string.IsNullOrWhiteSpace(entry.Reason))
            {
                throw new InvalidOperationException($"Entry #{i + 1} in 'acknowledge:' for rule '{ruleId}' requires a non-empty 'reason'.");
            }
            if (godClass)
            {
                if (entry.MaxValue.HasValue || entry.MaxLines is < 0 || entry.MaxComplexity is < 0 || entry.MaxCoupling is < 0)
                {
                    throw new InvalidOperationException($"Acknowledgements for rule '{ruleId}' accept non-negative 'max_lines', 'max_complexity', and 'max_coupling' limits.");
                }
            }
            else if (entry.MaxLines.HasValue || entry.MaxComplexity.HasValue || entry.MaxCoupling.HasValue ||
                     (entry.MaxValue is { } value && !double.IsFinite(value)))
            {
                throw new InvalidOperationException($"Acknowledgements for rule '{ruleId}' accept a finite 'max_value' limit.");
            }

            result.Add(new MetricAcknowledgement(
                symbol, entry.Reason.Trim(), entry.MaxValue, entry.MaxLines, entry.MaxComplexity, entry.MaxCoupling));
        }
        return result;
    }

    private static string ParseAcknowledgementSymbol(AcknowledgeEntry? entry, int index)
    {
        if (entry is null)
        {
            throw new InvalidOperationException($"Entry #{index + 1} in 'acknowledge:' is null or empty. Each entry must be an object with 'symbol' and 'reason'.");
        }
        if (string.IsNullOrWhiteSpace(entry.Symbol))
        {
            throw new InvalidOperationException($"Entry #{index + 1} in 'acknowledge:' is missing required field 'symbol'.");
        }
        var symbol = entry.Symbol.Trim();
        GlobMatcher.ValidatePattern(symbol, "'acknowledge.symbol'");
        return symbol;
    }
}

internal sealed class RuleEntry
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Severity { get; set; }
    public string? Type { get; set; }
    public string? From { get; set; }
    public string? FromProject { get; set; }
    public StringOrList? FromProjects { get; set; }
    public StringOrList? To { get; set; }
    public string? ToProject { get; set; }
    public StringOrList? ToProjects { get; set; }
    public StringOrList? Allow { get; set; }
    public StringOrList? ExcludeFrom { get; set; }
    public string? ExcludeFromProject { get; set; }
    public StringOrList? ExcludeFromProjects { get; set; }
    public List<string>? Exclude { get; set; }
    public string? Scope { get; set; }
    public string? Metric { get; set; }
    public double? Threshold { get; set; }
    public int? MaxLines { get; set; }
    public int? MaxComplexity { get; set; }
    public int? MaxCoupling { get; set; }
    public int? MinConditions { get; set; }
    public string? Target { get; set; }
    public string? Pattern { get; set; }
    public string? TypeKind { get; set; }
    public bool? TreatPublicApiAsEntryPoint { get; set; }
    public string? Profile { get; set; }
    public string? Segment { get; set; }
    public bool? CrossProjectOnly { get; set; }
    public bool? IncludeMigrations { get; set; }
    public bool? IncludeParentChild { get; set; }
    public bool? IncludeEfAndGenerated { get; set; }
    public bool? IncludeGeneratedOrEf { get; set; }
    public bool? IncludeInfrastructure { get; set; }
    public List<AcknowledgeEntry>? Acknowledge { get; set; }
}

internal sealed class StringOrList(List<string?> items)
{
    public List<string?> Items { get; } = items;
}

internal sealed class StringOrListTypeConverter : IYamlTypeConverter
{
    public bool Accepts(Type type) => type == typeof(StringOrList);

    public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
    {
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            return IsPlainNull(scalar) ? null : new StringOrList([scalar.Value]);
        }

        if (parser.TryConsume<SequenceStart>(out _))
        {
            var items = new List<string?>();
            while (!parser.TryConsume<SequenceEnd>(out _))
            {
                if (parser.TryConsume<Scalar>(out var itemScalar))
                {
                    items.Add(IsPlainNull(itemScalar) ? null : itemScalar.Value);
                }
                else
                {
                    var current = parser.Current;
                    throw new YamlException(
                        current?.Start ?? Mark.Empty,
                        current?.End ?? Mark.Empty,
                        "Invalid value type: expected a string item inside YAML list.");
                }
            }
            return new StringOrList(items);
        }

        var errNode = parser.Current;
        throw new YamlException(
            errNode?.Start ?? Mark.Empty,
            errNode?.End ?? Mark.Empty,
            "Invalid value type: expected a string or YAML list.");
    }

    public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer) =>
        throw new NotSupportedException();

    private static bool IsPlainNull(Scalar scalar) =>
        scalar.Style == ScalarStyle.Plain &&
        (string.IsNullOrEmpty(scalar.Value) ||
         scalar.Value is "~" or "null" or "Null" or "NULL");
}

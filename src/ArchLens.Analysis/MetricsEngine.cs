using System.Text.Json;
using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Calculates architectural metrics (Ca, Ce, Instability, Abstractness, Distance from Main Sequence, Complexity).
/// </summary>
public sealed class MetricsEngine
{
    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IReadOnlyList<ICustomMetricCalculator> _customCalculators;

    public MetricsEngine(IEnumerable<ICustomMetricCalculator>? customCalculators = null)
    {
        _customCalculators = customCalculators?.ToList() ?? [];
    }

    public IReadOnlyList<ICustomMetricCalculator> CustomCalculators => _customCalculators;

    internal HashSet<string> GetRegisteredCustomMetricNames(IEnumerable<ICustomMetricCalculator>? extraCalculators = null)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var calc in _customCalculators)
        {
            if (!string.IsNullOrWhiteSpace(calc.MetricName)) names.Add(calc.MetricName);
        }
        if (extraCalculators is not null)
        {
            foreach (var calc in extraCalculators)
            {
                if (!string.IsNullOrWhiteSpace(calc.MetricName)) names.Add(calc.MetricName);
            }
        }
        return names;
    }

    public IReadOnlyDictionary<string, NodeMetrics> CalculateTypeMetrics(
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraCalculators = null)
    {
        var typeAdj = graph.BuildAdjacency(NodeKind.Type);
        var incomingCounts = BuildIncomingCounts(typeAdj);
        var customByNode = BuildCustomMetricsByNode(graph, extraCalculators);
        var methodsByType = GroupMethodsByContainingType(graph);
        var result = new Dictionary<string, NodeMetrics>(StringComparer.Ordinal);

        foreach (var node in graph.GetNodes(NodeKind.Type))
        {
            var ce = typeAdj.TryGetValue(node.Id, out var outgoing) ? outgoing.Count : 0;
            var ca = incomingCounts.GetValueOrDefault(node.Id, 0);
            var instability = (ca + ce) == 0 ? 0.0 : Math.Round((double)ce / (ca + ce), 3);

            var maxMethodComplexity = ParseMetadataInt(node, MetadataKeys.MaxMethodComplexity, node.CyclomaticComplexity);
            var maxMethodCognitive = ParseMetadataInt(node, MetadataKeys.MaxMethodCognitiveComplexity, node.CognitiveComplexity);

            string? peakComplexityMethodName = null;
            string? peakCognitiveMethodName = null;
            if (methodsByType.TryGetValue(node.Id, out var typeMethods) && typeMethods.Count > 0)
            {
                var peakCc = typeMethods
                    .Where(m => m.CyclomaticComplexity > 0)
                    .OrderByDescending(m => m.CyclomaticComplexity)
                    .ThenByDescending(m => m.CognitiveComplexity)
                    .ThenByDescending(m => m.LineCount)
                    .ThenBy(m => m.Name, StringComparer.Ordinal)
                    .FirstOrDefault();
                peakComplexityMethodName = peakCc?.Name;

                var peakCog = typeMethods
                    .Where(m => m.CognitiveComplexity > 0)
                    .OrderByDescending(m => m.CognitiveComplexity)
                    .ThenByDescending(m => m.CyclomaticComplexity)
                    .ThenByDescending(m => m.LineCount)
                    .ThenBy(m => m.Name, StringComparer.Ordinal)
                    .FirstOrDefault();
                peakCognitiveMethodName = peakCog?.Name;
            }

            peakComplexityMethodName ??= node.PeakComplexityMethodName;
            peakCognitiveMethodName ??= node.PeakCognitiveMethodName;

            result[node.Id] = new NodeMetrics
            {
                NodeId = node.Id,
                Name = node.FullName,
                Kind = NodeKind.Type,
                AfferentCoupling = ca,
                EfferentCoupling = ce,
                Instability = instability,
                Abstractness = null,
                DistanceFromMainSequence = null,
                CyclomaticComplexity = node.CyclomaticComplexity,
                MaxMethodComplexity = maxMethodComplexity,
                LineCount = node.LineCount,
                ConstructorParameterCount = node.ConstructorParameterCount,
                Location = node.Location,
                CognitiveComplexity = node.CognitiveComplexity,
                MaxMethodCognitiveComplexity = maxMethodCognitive,
                Lcom4 = node.Lcom4,
                CustomMetrics = customByNode.GetValueOrDefault(node.Id),
                PeakComplexityMethodName = peakComplexityMethodName,
                PeakCognitiveMethodName = peakCognitiveMethodName
            };
        }

        return result;
    }

    public static IReadOnlyList<MethodSummaryInfo> GetTypeMethodSummaries(
        CodeGraph graph,
        string typeNodeId,
        int maxMethods = 10)
    {
        if (string.IsNullOrWhiteSpace(typeNodeId) || maxMethods <= 0)
        {
            return [];
        }

        var fromMethodNodes = graph.GetNodes(NodeKind.Method)
            .Where(m => string.Equals(m.ContainingTypeId, typeNodeId, StringComparison.Ordinal) &&
                        !EntryPointDetectors.HasMetadataFlag(m, MetadataKeys.IsCompilerSynthesizedCtor))
            .OrderByDescending(m => m.CognitiveComplexity)
            .ThenByDescending(m => m.CyclomaticComplexity)
            .ThenByDescending(m => m.LineCount)
            .ThenBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Take(maxMethods)
            .Select(m => new MethodSummaryInfo(
                NodeId: m.Id,
                Name: m.Name,
                CyclomaticComplexity: m.CyclomaticComplexity,
                CognitiveComplexity: m.CognitiveComplexity,
                LineCount: m.LineCount,
                Location: m.Location))
            .ToList();

        if (fromMethodNodes.Count > 0)
        {
            return fromMethodNodes;
        }

        var typeNode = graph.FindNode(typeNodeId);
        if (typeNode?.Metadata is not null &&
            typeNode.Metadata.TryGetValue(MetadataKeys.TopMethods, out var rawTopMethods) &&
            !string.IsNullOrWhiteSpace(rawTopMethods))
        {
            try
            {
                var deserialized = JsonSerializer.Deserialize<List<MethodSummaryInfo>>(rawTopMethods, MetadataJsonOptions);
                if (deserialized is { Count: > 0 })
                {
                    return deserialized
                        .Where(m => m is not null && !string.IsNullOrWhiteSpace(m.Name))
                        .Take(maxMethods)
                        .ToList();
                }
            }
            catch (JsonException ex)
            {
                ArchLensDiagnostics.Report("metrics", "Failed to parse top methods metadata.", ex);
                // Ignore malformed metadata and return empty summary list.
            }
        }

        return [];
    }

    /// <summary>
    /// Computes connected components of instance methods within a type that explain LCOM4 &gt;= 2,
    /// preferring exact extractor-emitted JSON clusters and falling back to graph method clustering.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> ComputeLcom4Clusters(
        CodeGraph graph,
        string typeNodeId)
    {
        if (string.IsNullOrWhiteSpace(typeNodeId))
        {
            return [];
        }

        if (TryParseMetadataLcom4Clusters(graph, typeNodeId, out var metadataClusters))
        {
            return metadataClusters;
        }

        var methods = GetLcom4InstanceMethods(graph, typeNodeId);
        if (methods.Count == 0)
        {
            return [];
        }

        var nameCounts = methods
            .GroupBy(m => m.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        if (methods.Count == 1)
        {
            return [[FormatMethodLabel(methods[0], typeNodeId, nameCounts)]];
        }

        var indexById = BuildMethodIndexById(methods);
        return BuildLcom4Components(graph, typeNodeId, methods, indexById, nameCounts);
    }

    private static bool TryParseMetadataLcom4Clusters(
        CodeGraph graph,
        string typeNodeId,
        out IReadOnlyList<IReadOnlyList<string>> clusters)
    {
        clusters = [];
        var typeNode = graph.FindNode(typeNodeId);
        if (typeNode?.Metadata is not { } metadata ||
            !metadata.TryGetValue(MetadataKeys.Lcom4Clusters, out var rawClusters) ||
            string.IsNullOrWhiteSpace(rawClusters))
        {
            return false;
        }

        var trimmed = rawClusters.TrimStart();
        clusters = trimmed.StartsWith('[')
            ? ParseJsonLcom4Clusters(trimmed)
            : ParseDelimitedLcom4Clusters(rawClusters);
        return clusters.Count > 0;
    }

    private static IReadOnlyList<IReadOnlyList<string>> ParseJsonLcom4Clusters(string rawClusters)
    {
        try
        {
            var deserialized = JsonSerializer.Deserialize<List<List<string>>>(rawClusters, MetadataJsonOptions);
            if (deserialized is not { Count: > 0 })
            {
                return [];
            }

            return deserialized
                .Where(c => c is { Count: > 0 })
                .Select(c => (IReadOnlyList<string>)c
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList())
                .Where(c => c.Count > 0)
                .OrderByDescending(c => c.Count)
                .ThenBy(c => c[0], StringComparer.Ordinal)
                .ToList();
        }
        catch (JsonException ex)
        {
            ArchLensDiagnostics.Report("metrics", "Failed to parse LCOM4 cluster metadata.", ex);
            // Fall through to graph clustering fallback on malformed JSON metadata.
            return [];
        }
    }

    private static IReadOnlyList<IReadOnlyList<string>> ParseDelimitedLcom4Clusters(string rawClusters)
    {
        var clusterSeparator = rawClusters.Contains("||", StringComparison.Ordinal) ? "||" : "|";
        return rawClusters
            .Split(clusterSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(group =>
            {
                var memberDelimiter = group.Contains(';', StringComparison.Ordinal) ? ';' : ',';
                return (IReadOnlyList<string>)group
                    .Split(memberDelimiter, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
            })
            .Where(c => c.Count > 0)
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c[0], StringComparer.Ordinal)
            .ToList();
    }

    private static List<CodeNode> GetLcom4InstanceMethods(CodeGraph graph, string typeNodeId) =>
        graph.GetNodes(NodeKind.Method)
            .Where(m => string.Equals(m.ContainingTypeId, typeNodeId, StringComparison.Ordinal) &&
                        !m.IsStatic &&
                        !EntryPointDetectors.HasMetadataFlag(m, MetadataKeys.IsCompilerSynthesizedCtor) &&
                        m.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) is not ("Constructor" or "StaticConstructor" or "PropertyGet" or "PropertySet" or "EventAdd" or "EventRemove") &&
                        !string.Equals(m.Name, ".ctor", StringComparison.Ordinal) &&
                        !string.Equals(m.Name, ".cctor", StringComparison.Ordinal))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .ToList();

    private static string FormatMethodLabel(
        CodeNode method,
        string typeNodeId,
        Dictionary<string, int> nameCounts)
    {
        if (nameCounts.GetValueOrDefault(method.Name, 0) <= 1)
        {
            return method.Name;
        }
        var prefix = typeNodeId + ".";
        if (method.FullName.StartsWith(prefix, StringComparison.Ordinal))
        {
            return method.FullName[prefix.Length..];
        }
        return method.Id.StartsWith(prefix, StringComparison.Ordinal)
            ? method.Id[prefix.Length..]
            : method.Name;
    }

    private static Dictionary<string, int> BuildMethodIndexById(List<CodeNode> methods)
    {
        var indexById = new Dictionary<string, int>(methods.Count, StringComparer.Ordinal);
        for (var i = 0; i < methods.Count; i++)
        {
            indexById[methods[i].Id] = i;
        }
        return indexById;
    }

    private static int FindLcom4Root(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }

    private static void UnionLcom4(int[] parent, int a, int b)
    {
        var ra = FindLcom4Root(parent, a);
        var rb = FindLcom4Root(parent, b);
        if (ra != rb)
        {
            parent[ra] = rb;
        }
    }

    private static void RecordLcom4SharedState(Dictionary<string, List<int>> methodsBySharedState, string key, int methodIdx)
    {
        if (!methodsBySharedState.TryGetValue(key, out var list))
        {
            list = [];
            methodsBySharedState[key] = list;
        }
        list.Add(methodIdx);
    }

    private static List<IReadOnlyList<string>> BuildLcom4Components(
        CodeGraph graph,
        string typeNodeId,
        List<CodeNode> methods,
        Dictionary<string, int> indexById,
        Dictionary<string, int> nameCounts)
    {
        var parent = Enumerable.Range(0, methods.Count).ToArray();
        var methodsBySharedState = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < methods.Count; i++)
        {
            var method = methods[i];
            foreach (var edge in graph.GetOutgoing(method.Id))
            {
                if (indexById.TryGetValue(edge.ToId, out var targetIdx) && targetIdx != i)
                {
                    UnionLcom4(parent, i, targetIdx);
                }
                else if (edge.Kind == DependencyKind.FieldOrProperty)
                {
                    RecordLcom4SharedState(methodsBySharedState, "edge:" + edge.ToId, i);
                }
            }

            foreach (var stateKey in new[] { "accessedFields", "accessedMembers", "stateMembers" })
            {
                foreach (var member in EntryPointDetectors.SplitMetadataList(method, stateKey))
                {
                    RecordLcom4SharedState(methodsBySharedState, "meta:" + member, i);
                }
            }
        }

        foreach (var group in methodsBySharedState.Values)
        {
            for (var i = 1; i < group.Count; i++)
            {
                UnionLcom4(parent, group[0], group[i]);
            }
        }

        var components = new Dictionary<int, List<string>>();
        for (var i = 0; i < methods.Count; i++)
        {
            var root = FindLcom4Root(parent, i);
            if (!components.TryGetValue(root, out var list))
            {
                list = [];
                components[root] = list;
            }
            list.Add(FormatMethodLabel(methods[i], typeNodeId, nameCounts));
        }

        return components.Values
            .Select(c => (IReadOnlyList<string>)c.OrderBy(n => n, StringComparer.Ordinal).ToList())
            .OrderByDescending(c => c.Count)
            .ThenBy(c => c[0], StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyDictionary<string, NodeMetrics> CalculateMethodMetrics(
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraCalculators = null)
    {
        var methodAdj = graph.BuildAdjacency(NodeKind.Method);
        var incomingCounts = BuildIncomingCounts(methodAdj);
        var customByNode = BuildCustomMetricsByNode(graph, extraCalculators);
        var result = new Dictionary<string, NodeMetrics>(StringComparer.Ordinal);

        foreach (var node in graph.GetNodes(NodeKind.Method))
        {
            var ce = methodAdj.TryGetValue(node.Id, out var outgoing) ? outgoing.Count : 0;
            var ca = incomingCounts.GetValueOrDefault(node.Id, 0);
            var instability = (ca + ce) == 0 ? 0.0 : Math.Round((double)ce / (ca + ce), 3);

            result[node.Id] = new NodeMetrics
            {
                NodeId = node.Id,
                Name = node.FullName,
                Kind = NodeKind.Method,
                AfferentCoupling = ca,
                EfferentCoupling = ce,
                Instability = instability,
                Abstractness = null,
                DistanceFromMainSequence = null,
                CyclomaticComplexity = node.CyclomaticComplexity,
                MaxMethodComplexity = node.CyclomaticComplexity,
                LineCount = node.LineCount,
                ConstructorParameterCount = node.ConstructorParameterCount,
                Location = node.Location,
                CognitiveComplexity = node.CognitiveComplexity,
                MaxMethodCognitiveComplexity = node.CognitiveComplexity,
                Lcom4 = 0,
                CustomMetrics = customByNode.GetValueOrDefault(node.Id)
            };
        }

        return result;
    }

    public IReadOnlyDictionary<string, NodeMetrics> CalculateNamespaceMetrics(
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraCalculators = null)
    {
        var nsAdj = graph.BuildAdjacency(NodeKind.Namespace);
        var incomingCounts = BuildIncomingCounts(nsAdj);
        var customByNode = BuildCustomMetricsByNode(graph, extraCalculators);
        var typesByNs = graph.GetNodes(NodeKind.Type)
            .Where(t => !string.IsNullOrWhiteSpace(t.Namespace))
            .GroupBy(t => t.Namespace!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        var result = new Dictionary<string, NodeMetrics>(StringComparer.Ordinal);

        foreach (var (ns, types) in typesByNs)
        {
            var ce = nsAdj.TryGetValue(ns, out var outgoing) ? outgoing.Count : 0;
            var ca = incomingCounts.GetValueOrDefault(ns, 0);
            var instability = (ca + ce) == 0 ? 0.0 : Math.Round((double)ce / (ca + ce), 3);

            var abstractCount = types.Count(t => t.IsAbstract || t.TypeKind == TypeKind.Interface);
            var abstractness = types.Count == 0 ? 0.0 : Math.Round((double)abstractCount / types.Count, 3);
            var distance = Math.Round(Math.Abs(abstractness + instability - 1.0), 3);

            var totalComplexity = types.Sum(t => t.CyclomaticComplexity);
            var maxMethod = types.Max(t => ParseMetadataInt(t, MetadataKeys.MaxMethodComplexity, t.CyclomaticComplexity));
            var totalCognitive = types.Sum(t => t.CognitiveComplexity);
            var maxMethodCognitive = types.Max(t => ParseMetadataInt(t, MetadataKeys.MaxMethodCognitiveComplexity, t.CognitiveComplexity));
            var maxLcom4 = types.Max(t => t.Lcom4);
            var totalLines = types.Sum(t => t.LineCount);
            var maxCtor = types.Max(t => t.ConstructorParameterCount);

            var nsNodeId = $"ns:{ns}";
            var customMetrics = MergeNamespaceCustomMetrics(customByNode, nsNodeId, ns);

            result[ns] = new NodeMetrics
            {
                NodeId = nsNodeId,
                Name = ns,
                Kind = NodeKind.Namespace,
                AfferentCoupling = ca,
                EfferentCoupling = ce,
                Instability = instability,
                Abstractness = abstractness,
                DistanceFromMainSequence = distance,
                CyclomaticComplexity = totalComplexity,
                MaxMethodComplexity = maxMethod,
                LineCount = totalLines,
                ConstructorParameterCount = maxCtor,
                Location = null,
                CognitiveComplexity = totalCognitive,
                MaxMethodCognitiveComplexity = maxMethodCognitive,
                Lcom4 = maxLcom4,
                CustomMetrics = customMetrics
            };
        }

        return result;
    }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> CalculateCustomMetrics(
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraCalculators = null)
    {
        var allCalcs = extraCalculators is null
            ? _customCalculators
            : [.. _customCalculators, .. extraCalculators];

        var output = new Dictionary<string, IReadOnlyDictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        foreach (var calc in allCalcs)
        {
            try
            {
                var values = calc.Calculate(graph);
                if (values is not null)
                {
                    output[calc.MetricName] = values;
                }
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("metrics", $"Custom metric calculator '{calc.MetricName}' failed.", ex);
                // Isolate faulty custom metric calculators so remaining built-in & plugin metrics succeed.
            }
        }
        return output;
    }

    private Dictionary<string, Dictionary<string, double>> BuildCustomMetricsByNode(
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraCalculators)
    {
        var allCustom = CalculateCustomMetrics(graph, extraCalculators);
        var byNode = new Dictionary<string, Dictionary<string, double>>(StringComparer.Ordinal);
        foreach (var (metricName, values) in allCustom)
        {
            foreach (var (nodeId, val) in values)
            {
                if (double.IsNaN(val))
                {
                    continue;
                }

                if (!byNode.TryGetValue(nodeId, out var map))
                {
                    map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    byNode[nodeId] = map;
                }
                map[metricName] = val;
            }
        }
        return byNode;
    }

    private static IReadOnlyDictionary<string, double>? MergeNamespaceCustomMetrics(
        Dictionary<string, Dictionary<string, double>> customByNode,
        string nsNodeId,
        string nsName)
    {
        customByNode.TryGetValue(nsNodeId, out var byId);
        customByNode.TryGetValue(nsName, out var byName);
        if (byId is null && byName is null) return null;
        if (byId is not null && byName is null) return byId;
        if (byId is null && byName is not null) return byName;

        var merged = new Dictionary<string, double>(byName!, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in byId!)
        {
            merged[k] = v;
        }
        return merged;
    }

    private static int ParseMetadataInt(CodeNode node, string key, int fallback) =>
        node.Metadata is not null && node.Metadata.TryGetValue(key, out var raw) && int.TryParse(raw, out var parsed)
            ? parsed
            : fallback;

    private static string? GetNonEmptyMetadata(CodeNode node, string key) =>
        node.Metadata is not null && node.Metadata.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw)
            ? raw
            : null;

    private static Dictionary<string, List<CodeNode>> GroupMethodsByContainingType(CodeGraph graph)
    {
        var map = new Dictionary<string, List<CodeNode>>(StringComparer.Ordinal);
        foreach (var method in graph.GetNodes(NodeKind.Method))
        {
            if (string.IsNullOrWhiteSpace(method.ContainingTypeId))
            {
                continue;
            }
            if (!map.TryGetValue(method.ContainingTypeId, out var list))
            {
                list = [];
                map[method.ContainingTypeId] = list;
            }
            list.Add(method);
        }
        return map;
    }

    private static Dictionary<string, int> BuildIncomingCounts(Dictionary<string, HashSet<string>> adjacency)
    {
        var incoming = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, targets) in adjacency)
        {
            foreach (var target in targets)
            {
                incoming[target] = incoming.GetValueOrDefault(target, 0) + 1;
            }
        }
        return incoming;
    }
}

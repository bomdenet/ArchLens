namespace ArchLens.Model;

public sealed record CodeGraphOptions
{
    public IEnumerable<ProjectInfo>? Projects { get; init; }
    public IEnumerable<ExtractionDiagnostic>? Diagnostics { get; init; }
    public IEnumerable<DiRegistration>? DiRegistrations { get; init; }
    public IEnumerable<AnalyzerDiagnostic>? AnalyzerDiagnostics { get; init; }
    public GraphLoadStatus? LoadStatus { get; init; }
    public int ExcludedTestProjectCount { get; init; }
    public bool MethodsIncluded { get; init; }
    public int? AnalyzersLoadedCount { get; init; }
    public IEnumerable<string>? AvailableAnalyzerCategories { get; init; }
    public IEnumerable<ExternalDependency>? ExternalDependencies { get; init; }
}

/// <summary>
/// Immutable canonical representation of a C# codebase's architectural structure.
/// All analyzers, metric calculators, and rules operate on this model rather than raw Roslyn APIs.
/// </summary>
public sealed class CodeGraph
{
    private readonly Dictionary<string, CodeNode> _nodesById;
    private readonly Dictionary<string, List<DependencyEdge>> _outgoing;
    private readonly Dictionary<string, List<DependencyEdge>> _incoming;

    public CodeGraph(
        string rootPath,
        IEnumerable<CodeNode> nodes,
        IEnumerable<DependencyEdge> edges,
        CodeGraphOptions? options = null)
    {
        var opts = options ?? new CodeGraphOptions();
        RootPath = rootPath;
        _nodesById = BuildNodeMap(nodes);
        Nodes = _nodesById.Values.ToList();
        Edges = edges.ToList();
        Projects = opts.Projects?.ToList() ?? [];
        Diagnostics = opts.Diagnostics?.ToList() ?? [];
        DiRegistrations = opts.DiRegistrations?.ToList() ?? [];
        AnalyzerDiagnostics = opts.AnalyzerDiagnostics?.ToList() ?? [];
        LoadStatus = opts.LoadStatus;
        ExcludedTestProjectCount = opts.ExcludedTestProjectCount;
        MethodsIncluded = opts.MethodsIncluded || Nodes.Any(n => n.Kind == NodeKind.Method);
        AnalyzersLoadedCount = opts.AnalyzersLoadedCount;
        AvailableAnalyzerCategories = NormalizeAnalyzerCategories(opts.AvailableAnalyzerCategories);
        ExternalDependencies = BuildExternalDependencies(opts.ExternalDependencies);

        _outgoing = new Dictionary<string, List<DependencyEdge>>(StringComparer.Ordinal);
        _incoming = new Dictionary<string, List<DependencyEdge>>(StringComparer.Ordinal);
        IndexEdges(Edges, _outgoing, _incoming);
    }

    private static Dictionary<string, CodeNode> BuildNodeMap(IEnumerable<CodeNode> nodes)
    {
        var nodesById = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            nodesById[node.Id] = node;
        }
        return nodesById;
    }

    private static List<string>? NormalizeAnalyzerCategories(IEnumerable<string>? categories) =>
        categories?
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<ExternalDependency> BuildExternalDependencies(IEnumerable<ExternalDependency>? externalDependencies)
    {
        if (externalDependencies is null)
        {
            return [];
        }

        var uniqueExternal = new Dictionary<(string From, string Target, DependencyKind Kind), ExternalDependency>();
        foreach (var dependency in externalDependencies)
        {
            if (string.IsNullOrWhiteSpace(dependency.FromNodeId) || string.IsNullOrWhiteSpace(dependency.TargetFullName))
            {
                continue;
            }

            var key = (dependency.FromNodeId, dependency.TargetFullName, dependency.Kind);
            if (!uniqueExternal.TryGetValue(key, out var existing))
            {
                uniqueExternal[key] = dependency;
            }
            else if (existing.Location is null && dependency.Location is not null)
            {
                uniqueExternal[key] = dependency;
            }
        }
        return uniqueExternal.Values.ToList();
    }

    private static void IndexEdges(
        IReadOnlyList<DependencyEdge> edges,
        Dictionary<string, List<DependencyEdge>> outgoing,
        Dictionary<string, List<DependencyEdge>> incoming)
    {
        foreach (var edge in edges)
        {
            AddEdgeToIndex(outgoing, edge.FromId, edge);
            AddEdgeToIndex(incoming, edge.ToId, edge);
        }
    }

    private static void AddEdgeToIndex(
        Dictionary<string, List<DependencyEdge>> index,
        string key,
        DependencyEdge edge)
    {
        if (!index.TryGetValue(key, out var list))
        {
            list = [];
            index[key] = list;
        }
        list.Add(edge);
    }

    public string RootPath { get; }
    public IReadOnlyList<CodeNode> Nodes { get; }
    public IReadOnlyList<DependencyEdge> Edges { get; }
    public IReadOnlyList<ProjectInfo> Projects { get; }
    public IReadOnlyList<ExtractionDiagnostic> Diagnostics { get; }
    public IReadOnlyList<DiRegistration> DiRegistrations { get; }
    public IReadOnlyList<AnalyzerDiagnostic> AnalyzerDiagnostics { get; }
    public GraphLoadStatus? LoadStatus { get; }
    public int ExcludedTestProjectCount { get; }
    public bool MethodsIncluded { get; }
    public int? AnalyzersLoadedCount { get; }
    public IReadOnlyList<string>? AvailableAnalyzerCategories { get; }
    public IReadOnlyList<ExternalDependency> ExternalDependencies { get; }
    public IReadOnlyDictionary<string, CodeNode> NodesById => _nodesById;

    public CodeNode? FindNode(string id) => _nodesById.GetValueOrDefault(id);

    public IEnumerable<CodeNode> GetNodes(NodeKind kind) => Nodes.Where(n => n.Kind == kind);
    public bool HasNodes(NodeKind kind) => _nodesById.Values.Any(n => n.Kind == kind);

    public IReadOnlyList<DependencyEdge> GetOutgoing(string nodeId) =>
        _outgoing.TryGetValue(nodeId, out var list) ? list : [];

    public IReadOnlyList<DependencyEdge> GetIncoming(string nodeId) =>
        _incoming.TryGetValue(nodeId, out var list) ? list : [];

    /// <summary>
    /// Aggregates dependencies at the requested scope (Project, Namespace, or Type).
    /// Returns a map from source ID to distinct target IDs (excluding self-loops).
    /// </summary>
    public Dictionary<string, HashSet<string>> BuildAdjacency(NodeKind scope)
    {
        var adjacency = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        if (scope == NodeKind.Project)
        {
            BuildProjectAdjacency(adjacency);
        }
        else if (scope == NodeKind.Namespace)
        {
            BuildNamespaceAdjacency(adjacency);
        }
        else
        {
            BuildNodeAdjacency(scope, adjacency);
        }

        return adjacency;
    }

    private void BuildProjectAdjacency(Dictionary<string, HashSet<string>> adjacency)
    {
        foreach (var project in Projects)
        {
            adjacency.TryAdd(project.Name, new HashSet<string>(StringComparer.Ordinal));
            foreach (var reference in project.ProjectReferences)
            {
                if (!string.Equals(project.Name, reference, StringComparison.Ordinal))
                {
                    adjacency[project.Name].Add(reference);
                }
            }
        }

        foreach (var edge in Edges)
        {
            if (_nodesById.TryGetValue(edge.FromId, out var from) &&
                _nodesById.TryGetValue(edge.ToId, out var to) &&
                !string.Equals(from.ProjectName, to.ProjectName, StringComparison.Ordinal))
            {
                adjacency.TryAdd(from.ProjectName, new HashSet<string>(StringComparer.Ordinal));
                adjacency.TryAdd(to.ProjectName, new HashSet<string>(StringComparer.Ordinal));
                adjacency[from.ProjectName].Add(to.ProjectName);
            }
        }
    }

    private void BuildNamespaceAdjacency(Dictionary<string, HashSet<string>> adjacency)
    {
        foreach (var type in GetNodes(NodeKind.Type))
        {
            if (!string.IsNullOrWhiteSpace(type.Namespace))
            {
                adjacency.TryAdd(type.Namespace, new HashSet<string>(StringComparer.Ordinal));
            }
        }

        foreach (var edge in Edges)
        {
            if (_nodesById.TryGetValue(edge.FromId, out var from) &&
                _nodesById.TryGetValue(edge.ToId, out var to) &&
                !string.IsNullOrWhiteSpace(from.Namespace) &&
                !string.IsNullOrWhiteSpace(to.Namespace) &&
                !string.Equals(from.Namespace, to.Namespace, StringComparison.Ordinal))
            {
                adjacency.TryAdd(from.Namespace, new HashSet<string>(StringComparer.Ordinal));
                adjacency.TryAdd(to.Namespace, new HashSet<string>(StringComparer.Ordinal));
                adjacency[from.Namespace].Add(to.Namespace);
            }
        }
    }

    private void BuildNodeAdjacency(NodeKind scope, Dictionary<string, HashSet<string>> adjacency)
    {
        foreach (var node in GetNodes(scope))
        {
            adjacency.TryAdd(node.Id, new HashSet<string>(StringComparer.Ordinal));
        }

        foreach (var edge in Edges)
        {
            if (_nodesById.TryGetValue(edge.FromId, out var from) &&
                _nodesById.TryGetValue(edge.ToId, out var to) &&
                from.Kind == scope &&
                to.Kind == scope &&
                !string.Equals(from.Id, to.Id, StringComparison.Ordinal))
            {
                adjacency.TryAdd(from.Id, new HashSet<string>(StringComparer.Ordinal));
                adjacency.TryAdd(to.Id, new HashSet<string>(StringComparer.Ordinal));
                adjacency[from.Id].Add(to.Id);
            }
        }
    }
}

public sealed record ArchitectureSnapshot(
    string SnapshotId,
    string TargetPath,
    DateTimeOffset CapturedAt,
    CodeGraph Graph)
{
    public string? RuleConfigurationFingerprint { get; init; }
}

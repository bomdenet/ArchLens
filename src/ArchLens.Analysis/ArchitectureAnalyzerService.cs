using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// High-level agent-friendly architecture query facade.
/// Transport-agnostic: consumed identically by MCP tools, CLI commands, and future UI/CI adapters.
/// </summary>
public sealed class ArchitectureAnalyzerService
{
    private readonly MetricsEngine _metricsEngine;
    private readonly IReadOnlyList<IEntryPointDetector> _customEntryPointDetectors;
    private readonly DeadCodeAnalyzer _deadCodeAnalyzer;

    public ArchitectureAnalyzerService(
        MetricsEngine? metricsEngine = null,
        IEnumerable<IEntryPointDetector>? customEntryPointDetectors = null)
    {
        _metricsEngine = metricsEngine ?? new MetricsEngine();
        _customEntryPointDetectors = customEntryPointDetectors?.ToList() ?? [];
        _deadCodeAnalyzer = new DeadCodeAnalyzer(_customEntryPointDetectors);
    }

    public SuggestedConfigResult SuggestConfig(CodeGraph graph) =>
        ArchitectureTopologyInferrer.Infer(graph, _metricsEngine.CalculateTypeMetrics(graph));

    public SolutionOverviewReport GetOverview(ArchitectureSnapshot snapshot, int topNamespacesLimit = 25) =>
        OverviewReportBuilder.GetOverview(snapshot, topNamespacesLimit);

    public DependencyGraphReport GetDependencyGraph(
        CodeGraph graph,
        NodeKind scope = NodeKind.Namespace,
        string? filterPattern = null,
        int maxNodes = 60,
        int? maxEdges = null,
        bool includeCycles = true,
        int maxCycles = 20,
        bool includeSuppressedCycles = false) =>
        OverviewReportBuilder.GetDependencyGraph(graph, scope, filterPattern, maxNodes, maxEdges, includeCycles, maxCycles, includeSuppressedCycles);

    public HotspotsReport GetHotspots(
        CodeGraph graph,
        string sortBy = "complexity",
        string? filterPattern = null,
        NodeKind scope = NodeKind.Type,
        int topN = 15,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        HotspotSignalSet? signals = null) =>
        HotspotsReportBuilder.GetHotspots(_metricsEngine, graph, sortBy, filterPattern, scope, topN, extraMetricCalculators, signals);

    public static double ComputeGodClassScore(NodeMetrics m) =>
        HotspotsReportBuilder.ComputeGodClassScore(m);

    public RuleCheckReport CheckRules(
        CodeGraph graph,
        IEnumerable<IArchitectureRule> rules,
        int maxViolations = 100,
        bool includeAnalyzerDiagnostics = false,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        bool excludeDegradedProjects = true,
        string? rootNamespace = null,
        RuleSeverity? minAnalyzerSeverity = null) =>
        RuleCheckCoordinator.CheckRules(
            _metricsEngine, _customEntryPointDetectors, graph, rules, maxViolations,
            includeAnalyzerDiagnostics, extraMetricCalculators, extraEntryPointDetectors,
            excludeDegradedProjects, rootNamespace, minAnalyzerSeverity);

    public static string? ValidateRootNamespace(CodeGraph graph, string? rootNamespace) =>
        RuleCheckCoordinator.ValidateRootNamespace(graph, rootNamespace);

    public DeadCodeReport AnalyzeDeadCode(
        CodeGraph graph,
        NodeKind scope = NodeKind.Type,
        bool treatPublicApiAsEntryPoint = true,
        string? filterPattern = null,
        int maxItems = 100,
        IEnumerable<IEntryPointDetector>? extraDetectors = null,
        bool? testsExcluded = null,
        string? profile = null,
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null,
        bool? treatPublicApiOverride = null,
        IReadOnlyList<string>? excludePatterns = null,
        bool includeTestOnly = false)
    {
        if (extraDetectors is null)
        {
            return _deadCodeAnalyzer.Analyze(graph, scope, treatPublicApiAsEntryPoint, filterPattern, maxItems, testsExcluded: testsExcluded, profile: profile, acknowledged: acknowledged, treatPublicApiOverride: treatPublicApiOverride, excludePatterns: excludePatterns, includeTestOnly: includeTestOnly);
        }

        var combined = new DeadCodeAnalyzer(RuleCheckCoordinator.MergeDetectors(_customEntryPointDetectors, extraDetectors));
        return combined.Analyze(graph, scope, treatPublicApiAsEntryPoint, filterPattern, maxItems, testsExcluded: testsExcluded, profile: profile, acknowledged: acknowledged, treatPublicApiOverride: treatPublicApiOverride, excludePatterns: excludePatterns, includeTestOnly: includeTestOnly);
    }

    public DiAnalysisReport AnalyzeDi(CodeGraph graph, bool sameProjectOnly = false) =>
        DiGraphAnalyzer.Analyze(graph, sameProjectOnly);

    public AnalyzerDiagnosticsReport GetAnalyzerDiagnostics(
        CodeGraph graph,
        IReadOnlyList<string>? categories = null,
        int maxItems = 100,
        RuleSeverity? minSeverity = null,
        string? filterPattern = null,
        bool excludeDegradedProjects = true,
        bool elevated = false,
        int? maxPerRule = null,
        IReadOnlySet<string>? excludeRules = null,
        string? profile = null) =>
        AnalyzerDiagnosticsReportBuilder.Build(
            graph, categories, maxItems, minSeverity, filterPattern,
            excludeDegradedProjects, elevated, maxPerRule, excludeRules, profile);

    public SymbolInspectionReport? InspectSymbol(
        CodeGraph graph,
        string symbolQuery,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null) =>
        OverviewReportBuilder.InspectSymbol(_metricsEngine, graph, symbolQuery, extraMetricCalculators);

    public ImpactAnalysisResult? AnalyzeImpact(
        CodeGraph graph,
        string symbolQuery,
        int maxDepth = 4,
        int maxItems = 50,
        bool excludeRegistrations = true,
        bool includeTests = false,
        bool strict = false)
    {
        var target = SymbolResolver.ResolveNode(graph, symbolQuery);
        return target is null
            ? null
            : ImpactAnalyzer.Analyze(graph, target, maxDepth, maxItems, excludeRegistrations, includeTests, strict);
    }

    public SnapshotDiffResult DiffSnapshots(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        IEnumerable<IArchitectureRule>? rules = null,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        bool excludeDegradedProjects = true,
        string? rootNamespace = null,
        string? baselineSource = null,
        bool includeDeadCodeDelta = true) =>
        SnapshotDiffer.Diff(
            _metricsEngine, _customEntryPointDetectors, _deadCodeAnalyzer,
            baseline, current, rules, extraMetricCalculators, extraEntryPointDetectors,
            excludeDegradedProjects, rootNamespace, baselineSource, includeDeadCodeDelta);

    public static (CodeNode? Match, IReadOnlyList<CodeNode> AmbiguousCandidates) ResolveNodeWithAmbiguity(CodeGraph graph, string query) =>
        SymbolResolver.ResolveNodeWithAmbiguity(graph, query);

    public static (CodeNode? Match, IReadOnlyList<CodeNode> AmbiguousCandidates) ResolveTypeNodeWithAmbiguity(CodeGraph graph, string query) =>
        SymbolResolver.ResolveTypeNodeWithAmbiguity(graph, query);

    public static CodeNode? ResolveNode(CodeGraph graph, string query) =>
        SymbolResolver.ResolveNode(graph, query);

    public static CodeNode? ResolveTypeNode(CodeGraph graph, string query) =>
        SymbolResolver.ResolveTypeNode(graph, query);
}

public sealed record NamespaceSummary(string Namespace, int TypeCount, int TotalLines);

public sealed record SolutionOverviewReport(
    string SnapshotId,
    string TargetPath,
    DateTimeOffset CapturedAt,
    int ProjectCount,
    int NamespaceCount,
    int TypeCount,
    int DependencyEdgeCount,
    int ProjectCycleCount,
    int NamespaceCycleCount,
    IReadOnlyList<ProjectInfo> Projects,
    IReadOnlyList<NamespaceSummary> TopNamespaces,
    IReadOnlyList<ExtractionDiagnostic> Diagnostics,
    int? MethodCount = null,
    bool MethodsIncluded = false,
    bool TopNamespacesTruncated = false,
    GraphLoadStatus? LoadStatus = null,
    int? NamespaceCycleCountRaw = null,
    IReadOnlyDictionary<string, int>? SuppressedNamespaceCycles = null);

public sealed record DependencyGraphEdgeDto(string From, string To);

public sealed record DependencyGraphReport(
    NodeKind Scope,
    int TotalNodesInScope,
    int ReturnedNodeCount,
    bool Truncated,
    IReadOnlyList<CycleInfo> Cycles,
    IReadOnlyList<string> Nodes,
    IReadOnlyList<DependencyGraphEdgeDto> Edges,
    int? TotalEdgeCount = null,
    int? ReturnedEdgeCount = null,
    bool? EdgesTruncated = null,
    int? TotalCycleCount = null,
    IReadOnlyDictionary<string, int>? SuppressedCycles = null,
    int? TotalNodesBeforeFilter = null,
    string? Note = null);

public sealed record HotspotsReport(
    NodeKind Scope,
    string SortBy,
    int TotalEvaluated,
    IReadOnlyList<NodeMetrics> Items,
    string? Note = null,
    int? MatchedCount = null);

public sealed record EvaluatedRuleSummary(
    string Id,
    string Name,
    RuleSeverity Severity,
    int ViolationCount);

public sealed record RuleCheckReport(
    int RulesEvaluated,
    int TotalViolations,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    bool Truncated,
    IReadOnlyList<RuleViolation> Violations,
    IReadOnlyList<string>? SkippedDegradedProjects = null,
    IReadOnlyDictionary<string, int>? SuppressedCycles = null,
    IReadOnlyList<EvaluatedRuleSummary>? EvaluatedRules = null,
    string? Note = null,
    bool VacuousConfiguration = false,
    IReadOnlyList<DeadCodeAcknowledgement>? AcknowledgedDeadCode = null,
    bool ConfigurationError = false,
    IReadOnlyList<AcknowledgedRuleViolation>? AcknowledgedViolations = null)
{
    public int AcknowledgedViolationCount => AcknowledgedViolations?.Count ?? 0;
}

public sealed record SymbolDependencyDto(
    string TargetId,
    IReadOnlyList<string> Kinds,
    int Weight,
    SourceLocation? Location);

public sealed record SymbolInspectionReport(
    CodeNode Node,
    NodeMetrics? Metrics,
    IReadOnlyList<SymbolDependencyDto> OutgoingDependencies,
    IReadOnlyList<SymbolDependencyDto> IncomingDependents);

using System.Text.Json.Serialization;

namespace ArchLens.Model;

public sealed record NodeMetrics
{
    public required string NodeId { get; init; }
    public required string Name { get; init; }
    public required NodeKind Kind { get; init; }
    public int AfferentCoupling { get; init; }
    public int EfferentCoupling { get; init; }
    public double Instability { get; init; }
    public double? Abstractness { get; init; }
    public double? DistanceFromMainSequence { get; init; }
    public int CyclomaticComplexity { get; init; }
    public int MaxMethodComplexity { get; init; }
    public int LineCount { get; init; }
    public int ConstructorParameterCount { get; init; }
    public SourceLocation? Location { get; init; }
    public int CognitiveComplexity { get; init; }
    public int MaxMethodCognitiveComplexity { get; init; }
    public int Lcom4 { get; init; }
    public IReadOnlyDictionary<string, double>? CustomMetrics { get; init; }
    public string? PeakComplexityMethodName { get; init; }
    public string? PeakCognitiveMethodName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GitCommits { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? GitChurnLines { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CoverageRate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? HotspotScore { get; init; }
}

public sealed record RuleViolation(
    string RuleId,
    string RuleName,
    RuleSeverity Severity,
    string Message,
    string? NodeId = null,
    string? TargetNodeId = null,
    SourceLocation? Location = null,
    IReadOnlyDictionary<string, string>? Details = null);

public sealed record CycleEdgeSample(
    string FromType,
    string ToType,
    DependencyKind Kind,
    SourceLocation? Location = null);

public sealed record CycleInfo(
    NodeKind Scope,
    IReadOnlyList<string> Nodes,
    int InternalEdgeCount,
    IReadOnlyList<string>? CyclePath = null,
    IReadOnlyList<CycleEdgeSample>? SampleEdges = null);

public sealed record ImpactNode(
    string NodeId,
    string FullName,
    string ProjectName,
    int Distance,
    SourceLocation? Location,
    string Category = "consumer");

public sealed record ImpactAnalysisResult(
    string TargetNodeId,
    string TargetFullName,
    int DirectDependentsCount,
    int TotalTransitiveDependentsCount,
    IReadOnlyList<string> AffectedProjects,
    IReadOnlyList<ImpactNode> ImpactedNodes,
    bool Truncated = false,
    int? ReturnedCount = null,
    int? ExcludedRegistrationCount = null,
    int? ExcludedTestCount = null,
    string? Note = null,
    IReadOnlyList<ImpactNode>? TopDirectDependents = null);

public enum ApiBreakingChangeKind
{
    RemovedType,
    RemovedMember,
    AccessibilityNarrowed,
    SignatureChanged,
    KindChanged,
    BecameAbstract,
    BecameStatic,
    RemovedStatic
}

public sealed record PublicApiBreakingChange(
    ApiBreakingChangeKind Kind,
    NodeKind Scope,
    string Symbol,
    string Message,
    AccessibilityKind? PreviousAccessibility = null,
    AccessibilityKind? CurrentAccessibility = null,
    string? PreviousSignature = null,
    string? CurrentSignature = null,
    string? ProjectName = null,
    SourceLocation? Location = null);

public sealed record SnapshotDiffResult
{
    public required string BaselineSnapshotId { get; init; }
    public required string CurrentSnapshotId { get; init; }
    public int TypeCountDelta { get; init; }
    public int EdgeCountDelta { get; init; }
    public int CycleCountDelta { get; init; }
    public int ViolationCountDelta { get; init; }
    public required IReadOnlyList<CycleInfo> AddedCycles { get; init; }
    public required IReadOnlyList<CycleInfo> ResolvedCycles { get; init; }
    public required IReadOnlyList<RuleViolation> NewViolations { get; init; }
    public required IReadOnlyList<RuleViolation> ResolvedViolations { get; init; }
    public bool VacuousConfiguration { get; init; }
    public string? Note { get; init; }
    public int? BaselineViolationCount { get; init; }
    public int? CurrentViolationCount { get; init; }
    public bool ConfigurationError { get; init; }
    public bool? BaselineRulesDiffer { get; init; }
    public int? TotalComplexityDelta { get; init; }
    public int? TotalCognitiveDelta { get; init; }
    public int? DeadCodeCountDelta { get; init; }
    public string? BaselineSource { get; init; }
    public IReadOnlyList<PublicApiBreakingChange>? BreakingChanges { get; init; }
}

public sealed record DiRegistration(
    string ServiceTypeId,
    string ImplementationTypeId,
    ServiceLifetimeKind Lifetime,
    string? RegisteredByTypeId = null,
    SourceLocation? Location = null,
    string? ProjectName = null,
    string? ServiceKey = null,
    IReadOnlyList<string>? FactoryDependencyTypeIds = null,
    bool IsFactoryOrInstance = false,
    string? ContainerScope = null,
    string? BranchScope = null,
    bool IsTryAdd = false);

public sealed record CaptiveDependencyIssue(
    string ConsumerTypeId,
    ServiceLifetimeKind ConsumerLifetime,
    string DependencyTypeId,
    ServiceLifetimeKind DependencyLifetime,
    string ResolvedImplementationTypeId,
    string DependencyPath,
    SourceLocation? Location = null);

public sealed record SingleImplementationInterfaceInfo(
    string InterfaceTypeId,
    string ImplementationTypeId,
    bool IsDiRegistered,
    int ConsumerCount,
    SourceLocation? Location = null,
    bool IsCrossProject = false,
    string? InterfaceProjectName = null,
    string? ImplementationProjectName = null);

public sealed record DiAnalysisReport(
    int RegistrationCount,
    int CaptiveDependencyCount,
    int SingleImplementationCount,
    IReadOnlyList<DiRegistration> Registrations,
    IReadOnlyList<CaptiveDependencyIssue> CaptiveDependencies,
    IReadOnlyList<SingleImplementationInterfaceInfo> SingleImplementationInterfaces);

public sealed record DeadCodeCandidate(
    string NodeId,
    string FullName,
    NodeKind Kind,
    string ProjectName,
    AccessibilityKind Accessibility,
    string Reason,
    SourceLocation? Location = null);

public sealed record DeadCodeAcknowledgement(
    string Symbol,
    string Reason);

public sealed record DeadCodeReport(
    NodeKind Scope,
    int TotalEvaluated,
    int EntryPointCount,
    int UnreferencedCount,
    bool Truncated,
    IReadOnlyList<string> ActiveDetectors,
    IReadOnlyList<DeadCodeCandidate> Candidates,
    bool? ReferencesFromTestsExcluded = null,
    int? ExcludedTestProjectCount = null,
    string? Note = null,
    string? Profile = null,
    int? AcknowledgedCount = null,
    IReadOnlyList<DeadCodeAcknowledgement>? Acknowledged = null,
    int? TestOnlyCount = null,
    IReadOnlyList<DeadCodeCandidate>? TestOnlyCandidates = null,
    bool? TestReferencesScanned = null);

public sealed record AnalyzerDiagnostic(
    string Id,
    string Title,
    string Category,
    RuleSeverity Severity,
    string Message,
    SourceLocation? Location = null,
    string? ProjectName = null);

public sealed record AnalyzerRuleSummary(
    string Id,
    string Title,
    string Category,
    RuleSeverity Severity,
    int Count,
    int ProjectCount,
    IReadOnlyList<SourceLocation> SampleLocations);

public sealed record AnalyzerDiagnosticsReport(
    int TotalDiagnostics,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    bool Truncated,
    IReadOnlyList<string> Categories,
    IReadOnlyList<AnalyzerDiagnostic> Diagnostics,
    int? HiddenBySeverityCount = null,
    int? AnalyzersLoaded = null,
    string? Note = null,
    IReadOnlyList<AnalyzerRuleSummary>? RuleSummary = null,
    IReadOnlyDictionary<string, int>? ByCategory = null,
    IReadOnlyDictionary<string, int>? ByProject = null,
    string? Profile = null);

public sealed record SuggestedConfigResult(
    string RootNamespace,
    string RecommendedPreset,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Layers,
    IReadOnlyList<string> ExcludePatterns,
    int SuggestedCognitiveThreshold,
    int SuggestedLcom4Threshold,
    int SuggestedConstructorParamsThreshold,
    string Yaml,
    string Rationale,
    IReadOnlyList<string>? Notes = null);

public sealed record MethodSummaryInfo(
    string NodeId,
    string Name,
    int CyclomaticComplexity,
    int CognitiveComplexity,
    int LineCount,
    SourceLocation? Location = null);

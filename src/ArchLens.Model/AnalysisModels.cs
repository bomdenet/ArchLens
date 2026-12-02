namespace ArchLens.Model;

public sealed record NodeMetrics(
    string NodeId,
    string Name,
    NodeKind Kind,
    int AfferentCoupling,
    int EfferentCoupling,
    double Instability,
    double? Abstractness,
    double? DistanceFromMainSequence,
    int CyclomaticComplexity,
    int MaxMethodComplexity,
    int LineCount,
    int ConstructorParameterCount,
    SourceLocation? Location = null,
    int CognitiveComplexity = 0,
    int MaxMethodCognitiveComplexity = 0,
    int Lcom4 = 0,
    IReadOnlyDictionary<string, double>? CustomMetrics = null,
    string? PeakComplexityMethodName = null,
    string? PeakCognitiveMethodName = null);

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

public sealed record SnapshotDiffResult(
    string BaselineSnapshotId,
    string CurrentSnapshotId,
    int TypeCountDelta,
    int EdgeCountDelta,
    int CycleCountDelta,
    int ViolationCountDelta,
    IReadOnlyList<CycleInfo> AddedCycles,
    IReadOnlyList<CycleInfo> ResolvedCycles,
    IReadOnlyList<RuleViolation> NewViolations,
    IReadOnlyList<RuleViolation> ResolvedViolations,
    bool VacuousConfiguration = false,
    string? Note = null,
    int? BaselineViolationCount = null,
    int? CurrentViolationCount = null,
    bool ConfigurationError = false,
    bool? BaselineRulesDiffer = null,
    int? TotalComplexityDelta = null,
    int? TotalCognitiveDelta = null,
    int? DeadCodeCountDelta = null,
    string? BaselineSource = null);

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

using System.Text.Json.Serialization;

namespace ArchLens.Model;

public sealed record CodeNode(
    string Id,
    string Name,
    string FullName,
    NodeKind Kind,
    string ProjectName,
    string? Namespace = null,
    TypeKind? TypeKind = null,
    AccessibilityKind Accessibility = AccessibilityKind.Internal,
    bool IsAbstract = false,
    bool IsStatic = false,
    SourceLocation? Location = null,
    int LineCount = 0,
    int CyclomaticComplexity = 0,
    int ConstructorParameterCount = 0,
    int MemberCount = 0,
    IReadOnlyDictionary<string, string>? Metadata = null,
    int CognitiveComplexity = 0,
    int Lcom4 = 0,
    string? ContainingTypeId = null)
{
    public string? GetMetadataValue(string key) =>
        Metadata is not null && Metadata.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    public bool HasMetadataFlag(string key) =>
        Metadata is not null &&
        Metadata.TryGetValue(key, out var value) &&
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string? PeakComplexityMethodName =>
        GetMetadataValue(MetadataKeys.PeakComplexityMethod) ?? GetMetadataValue(MetadataKeys.PeakComplexityMethodName);

    [JsonIgnore]
    public string? PeakCognitiveMethodName =>
        GetMetadataValue(MetadataKeys.PeakCognitiveMethod) ?? GetMetadataValue(MetadataKeys.PeakCognitiveMethodName);

    [JsonIgnore]
    public string? OutputKind => GetMetadataValue(MetadataKeys.OutputKind);

    [JsonIgnore]
    public bool IsRazorComponent => HasMetadataFlag(MetadataKeys.IsRazorComponent);
    [JsonIgnore]
    public bool IsTestProject => HasMetadataFlag(MetadataKeys.IsTestProject);
    [JsonIgnore]
    public bool IsSynthetic => HasMetadataFlag(MetadataKeys.IsSynthetic);
    [JsonIgnore]
    public bool IsReusableLibrary => HasMetadataFlag(MetadataKeys.IsReusableLibrary);
    [JsonIgnore]
    public bool IsPackAsTool => HasMetadataFlag(MetadataKeys.IsPackAsTool);
    [JsonIgnore]
    public bool IsMinimalApiHandler => HasMetadataFlag(MetadataKeys.IsMinimalApiHandler);
    [JsonIgnore]
    public bool IsUiEntryPoint => HasMetadataFlag(MetadataKeys.IsUiEntryPoint);
    [JsonIgnore]
    public bool IsXamlClass => HasMetadataFlag(MetadataKeys.IsXamlClass);
    [JsonIgnore]
    public bool IsDbContext => HasMetadataFlag(MetadataKeys.IsDbContext);
    [JsonIgnore]
    public bool IsMigration => HasMetadataFlag(MetadataKeys.IsMigration);
    [JsonIgnore]
    public bool IsCompilerSynthesizedCtor => HasMetadataFlag(MetadataKeys.IsCompilerSynthesizedCtor);
}

public sealed record DependencyEdge(
    string FromId,
    string ToId,
    DependencyKind Kind,
    SourceLocation? Location = null,
    int Weight = 1);

/// <summary>
/// Records a dependency from an internal node to a type outside the analyzed solution
/// (a BCL type, a NuGet package type, or another external assembly reference).
/// </summary>
public sealed record ExternalDependency(
    string FromNodeId,
    string TargetFullName,
    DependencyKind Kind,
    SourceLocation? Location = null);

public sealed record ProjectInfo(
    string Name,
    string FilePath,
    string? TargetFramework,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> PackageReferences,
    int TypeCount,
    int DocumentCount);

public sealed record ExtractionDiagnostic(
    ExtractionDiagnosticSeverity Severity,
    string Message,
    string? Source = null);

public sealed record DegradedProjectInfo(
    string Project,
    string? ErrorCode = null,
    string? FirstErrorLine = null);

public sealed record GraphLoadStatus(
    string Backend,
    int ProjectsExpected,
    int ProjectsLoaded,
    int ProjectsDegraded,
    bool Degraded,
    bool Approximate = false,
    string? Note = null,
    IReadOnlyList<string>? DegradedProjects = null,
    IReadOnlyList<DegradedProjectInfo>? DegradedDetails = null,
    int? RazorComponentCount = null,
    int? UnparsedDocumentCount = null,
    int? ExcludedSyntheticTypeCount = null);

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace ArchLens.Model;

public sealed record CodeNode
{
    [JsonConstructor]
    public CodeNode() { }

    [SetsRequiredMembers]
    public CodeNode(
        string id,
        string name,
        string fullName,
        NodeKind kind,
        string projectName)
    {
        Id = id;
        Name = name;
        FullName = fullName;
        Kind = kind;
        ProjectName = projectName;
    }

    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string FullName { get; init; }
    public required NodeKind Kind { get; init; }
    public required string ProjectName { get; init; }
    public string? Namespace { get; init; }
    public TypeKind? TypeKind { get; init; }
    public AccessibilityKind Accessibility { get; init; } = AccessibilityKind.Internal;
    public bool IsAbstract { get; init; }
    public bool IsStatic { get; init; }
    public SourceLocation? Location { get; init; }
    public int LineCount { get; init; }
    public int CyclomaticComplexity { get; init; }
    public int ConstructorParameterCount { get; init; }
    public int MemberCount { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
    public int CognitiveComplexity { get; init; }
    public int Lcom4 { get; init; }
    public string? ContainingTypeId { get; init; }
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

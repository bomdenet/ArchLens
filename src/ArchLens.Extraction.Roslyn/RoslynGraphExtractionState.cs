using ArchLens.Model;
using Microsoft.CodeAnalysis;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;

namespace ArchLens.Extraction.Roslyn;

internal sealed class RoslynGraphExtractionState
{
    public RoslynGraphExtractionState(
        List<CompiledProject> compiledProjects,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        HashSet<string> directTestProjects,
        HashSet<string> testSupportProjects,
        ExtractionOptions options,
        string rootDir,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        List<CodeNode> nodes,
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> edgeAggregator,
        List<ModelProjectInfo> projectInfos,
        HashSet<string> namespacesSeen,
        List<DiRegistration> diRegistrations,
        List<AnalyzerDiagnostic> analyzerDiagnostics,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? extraAssemblyNameMap,
        List<SelectedProject>? excludedTestProjects,
        List<RawAnalyzerDiagnostic>? rawAnalyzerDiagnostics)
    {
        CompiledProjects = compiledProjects;
        ProjectMetaByPath = projectMetaByPath;
        DirectTestProjects = directTestProjects;
        TestSupportProjects = testSupportProjects;
        Options = options;
        RootDir = rootDir;
        KnownTypeIds = knownTypeIds;
        KnownMethodIds = knownMethodIds;
        Nodes = nodes;
        EdgeAggregator = edgeAggregator;
        ProjectInfos = projectInfos;
        NamespacesSeen = namespacesSeen;
        DiRegistrations = diRegistrations;
        AnalyzerDiagnostics = analyzerDiagnostics;
        Diagnostics = diagnostics;
        CancellationToken = cancellationToken;
        ExtraAssemblyNameMap = extraAssemblyNameMap;
        ExcludedTestProjects = excludedTestProjects;
        RawAnalyzerDiagnostics = rawAnalyzerDiagnostics;
    }

    public List<CompiledProject> CompiledProjects { get; }
    public Dictionary<string, CsprojMetadata> ProjectMetaByPath { get; }
    public HashSet<string> DirectTestProjects { get; }
    public HashSet<string> TestSupportProjects { get; }
    public ExtractionOptions Options { get; }
    public string RootDir { get; }
    public HashSet<string> KnownTypeIds { get; }
    public HashSet<string> KnownMethodIds { get; }
    public List<CodeNode> Nodes { get; }
    public Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> EdgeAggregator { get; }
    public List<ModelProjectInfo> ProjectInfos { get; }
    public HashSet<string> NamespacesSeen { get; }
    public List<DiRegistration> DiRegistrations { get; }
    public List<AnalyzerDiagnostic> AnalyzerDiagnostics { get; }
    public List<ExtractionDiagnostic> Diagnostics { get; }
    public CancellationToken CancellationToken { get; }
    public IReadOnlyDictionary<string, string>? ExtraAssemblyNameMap { get; }
    public List<SelectedProject>? ExcludedTestProjects { get; }
    public List<RawAnalyzerDiagnostic>? RawAnalyzerDiagnostics { get; }

    public List<Func<SyntaxTree, SemanticModel>> SemanticModelsByProject { get; } = new();
    public HashSet<string> AllMinimalApiHandlers { get; } = new(StringComparer.Ordinal);
    public HashSet<string> AllUiEntryPoints { get; } = new(StringComparer.Ordinal);
    public HashSet<string> AllXamlClasses { get; } = new(StringComparer.Ordinal);
    public List<(string FromTypeId, string ToTypeId, SourceLocation Location)> AllXamlTypeRefs { get; } = [];
    public Dictionary<string, HashSet<string>> AllXamlEventHandlers { get; } = new(StringComparer.Ordinal);
    public List<RazorComponentInfo> AllRazorComponents { get; } = [];
    public HashSet<string> AllRazorComponentIds { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> RazorAddedCountByProject { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AssemblyAttrReferencedTypes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> AssemblyAttrReferencedTypesByProject { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> AssemblyAttrProjectsByTarget { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> MinimalApiProjectsByTarget { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> AllDiWiringServicesByRegistrar { get; } = new(StringComparer.Ordinal);
    public HashSet<string> EmittedRoslynTypeIds { get; } = new(StringComparer.Ordinal);
    public HashSet<Type> DistinctAnalyzerTypes { get; } = [];
    public HashSet<string> DistinctAnalyzerCategories { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HashSet<string>> CalledFromMemberBodyByTarget { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string TargetTypeId, string MethodName), HashSet<string>> RazorMethodCallersFromRoslyn { get; } = new();
    public Dictionary<string, (INamedTypeSymbol Type, Func<SyntaxTree, SemanticModel> GetModel)> RazorHybridTypeSymbols { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> LoadedProjectNameMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> CompiledNameByFullPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<ProjectId, string> CompiledNameByProjectId { get; set; } = new();
    public Dictionary<string, HashSet<string>> ProjectsByRawType { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> ProjectNameByAssemblyName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> CollidingTypeIds { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> ReusableLibraryProjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasUserDefinedConversions { get; set; }
    public Dictionary<string, HashSet<string>> GeneratedCalledMethodProjects { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> GeneratedCalledTypeProjects { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> RazorReferencedByGeneratorProjects { get; } = new(StringComparer.Ordinal);
    public HashSet<string> CoveredRazorSourcePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
}

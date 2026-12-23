using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ArchLens.Model;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;

namespace ArchLens.Extraction.Metadata;

internal enum AssemblyOpenStatus
{
    Loaded,
    NoManagedMetadata,
    Failed
}

internal sealed record AssemblyDiscoveryResult(
    string RootDir,
    List<string> Assemblies,
    int ExpectedProjects,
    int ExcludedTestProjects,
    List<string> MissingProjects,
    Dictionary<string, string> ProjectNamesByDllPath,
    bool FromProjectFiles,
    List<string> NativeExeCandidates,
    Dictionary<string, List<string>>? ProjectRefsByName = null,
    Dictionary<string, string>? ProjectFilePathsByName = null);

internal sealed class ExtractionContext(
    string rootDir,
    ExtractionOptions options,
    Dictionary<string, string> projectNameByAssemblyName,
    HashSet<string> knownTypeIds,
    HashSet<string> collidingTypeIds,
    Dictionary<string, string> openGenericIndex,
    HashSet<string> knownMethodIds,
    Dictionary<(string OwnerId, string MethodName, int GenericParamCount, int ParamCount), string> methodIdsBySimpleKey,
    Dictionary<string, HashSet<string>> interfacesByTypeKey,
    Dictionary<string, bool> generatedPathCache,
    Dictionary<string, string> fileLocalRawToCanonical,
    Dictionary<string, string> enclosingTypeByTypeId,
    Dictionary<string, List<string>>? projectRefsByName,
    Dictionary<string, string>? projectFilePathsByName = null)
{
    public string RootDir { get; } = rootDir;
    public ExtractionOptions Options { get; } = options;
    public Dictionary<string, string> ProjectNameByAssemblyName { get; } = projectNameByAssemblyName;
    public HashSet<string> KnownTypeIds { get; } = knownTypeIds;
    public HashSet<string> CollidingTypeIds { get; } = collidingTypeIds;
    public Dictionary<string, string> OpenGenericIndex { get; } = openGenericIndex;
    public HashSet<string> KnownMethodIds { get; } = knownMethodIds;
    public Dictionary<(string OwnerId, string MethodName, int GenericParamCount, int ParamCount), string> MethodIdsBySimpleKey { get; } = methodIdsBySimpleKey;
    public Dictionary<string, HashSet<string>> InterfacesByTypeKey { get; } = interfacesByTypeKey;
    public Dictionary<string, bool> GeneratedPathCache { get; } = generatedPathCache;
    public Dictionary<string, string> FileLocalRawToCanonical { get; } = fileLocalRawToCanonical;
    public Dictionary<string, string> EnclosingTypeByTypeId { get; } = enclosingTypeByTypeId;
    public Dictionary<string, List<string>>? ProjectRefsByName { get; } = projectRefsByName;
    public Dictionary<string, string>? ProjectFilePathsByName { get; } = projectFilePathsByName;
    public string CurrentProjectName { get; set; } = string.Empty;
    public List<string> CurrentInternalRefs { get; set; } = [];
    public List<CodeNode> Nodes { get; } = [];
    public Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> EdgeAggregator { get; } = [];
    public Dictionary<(string From, string Target, DependencyKind Kind), SourceLocation?> ExternalDependencies { get; } = [];
    public List<ModelProjectInfo> ProjectInfos { get; } = [];
    public HashSet<string> NamespacesSeen { get; } = new(StringComparer.Ordinal);
    public HashSet<string> AssemblyAttrReferencedTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> RazorViewReferencedTypes { get; } = new(StringComparer.Ordinal);
    public HashSet<string> GeneratedCodeReferencedTypes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> CalledFromMemberBodyByTarget { get; } = new(StringComparer.Ordinal);
}

internal sealed class FoldedMethodContribution
{
    public int ExtraComplexity { get; set; }
    public List<(SourceLocation? Loc, int Lines)> Locations { get; } = [];
    public List<(EntityHandle Token, DependencyKind Kind)> IlReferences { get; } = [];
    public HashSet<string> LocalFields { get; } = new(StringComparer.Ordinal);
    public HashSet<string> LocalMethods { get; } = new(StringComparer.Ordinal);
}

internal sealed class TypeStatsAccumulator(int initialMemberCount)
{
    private readonly Dictionary<string, (int MinLine, int MaxLine)> _lineSpansByFile = new(StringComparer.OrdinalIgnoreCase);

    public SourceLocation? PrimaryLocation { get; private set; }
    public int TotalCc { get; set; }
    public int MaxMethodCc { get; set; }
    public int MaxCtorParams { get; set; }
    public int BestCtorParamCount { get; set; } = -1;
    public string? BestCtorParams { get; set; }
    public int MemberCount { get; set; } = initialMemberCount;
    public bool HasEntryPoint { get; set; }

    public void RecordLocation(SourceLocation loc, int lineSpan)
    {
        if (PrimaryLocation is null || (string.Equals(loc.FilePath, PrimaryLocation.FilePath, StringComparison.OrdinalIgnoreCase) && loc.Line < PrimaryLocation.Line))
        {
            PrimaryLocation = loc;
        }

        var endLine = loc.Line + Math.Max(0, lineSpan - 1);
        if (_lineSpansByFile.TryGetValue(loc.FilePath, out var existing))
        {
            _lineSpansByFile[loc.FilePath] = (Math.Min(existing.MinLine, loc.Line), Math.Max(existing.MaxLine, endLine));
        }
        else
        {
            _lineSpansByFile[loc.FilePath] = (loc.Line, endLine);
        }
    }

    public int ComputeLineCount()
    {
        if (_lineSpansByFile.Count == 0)
        {
            return Math.Max(1, MemberCount * 3);
        }

        var sum = 0;
        foreach (var (min, max) in _lineSpansByFile.Values)
        {
            sum += Math.Max(1, max - min + 1);
        }
        return sum;
    }
}

internal sealed class LoadedAssembly(
    string filePath,
    string assemblyName,
    string projectName,
    string? inferredTfm,
    FileStream peStream,
    PEReader peReader,
    MetadataReader reader,
    MetadataReaderProvider? pdbProvider,
    MetadataReader? pdbReader) : IDisposable
{
    public string FilePath { get; } = filePath;
    public string AssemblyName { get; } = assemblyName;
    public string ProjectName { get; } = projectName;
    public string? InferredTfm { get; } = inferredTfm;
    public PEReader PeReader { get; } = peReader;
    public MetadataReader Reader { get; } = reader;
    public MetadataReader? PdbReader { get; } = pdbReader;

    public void Dispose()
    {
        pdbProvider?.Dispose();
        PeReader.Dispose();
        peStream.Dispose();
    }
}

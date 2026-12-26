using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ArchLens.Model;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Extraction.Metadata;

/// <summary>
/// High-speed IL + Portable PDB architecture extractor powered by System.Reflection.Metadata.
/// Reads compiled .dll/.exe assemblies directly from disk without MSBuild or CLR assembly loading,
/// folding C# compiler-generated async/iterator state machines and lambda closures back into their owning types/methods.
/// </summary>
public sealed class MetadataCodeGraphExtractor : ICodeGraphExtractor
{
    public string Name => MetadataCodeGraphPipeline.Name;

    public bool CanHandle(string targetPath) => MetadataCodeGraphPipeline.CanHandle(targetPath);

    public Task<ArchitectureSnapshot> ExtractAsync(
        string targetPath,
        ExtractionOptions? options = null,
        CancellationToken cancellationToken = default) =>
        MetadataCodeGraphPipeline.ExtractAsync(targetPath, options, cancellationToken);
}

internal static class MetadataCodeGraphPipeline
{
    internal static string Name => "IL";

    internal static bool CanHandle(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return false;
        }

        if (File.Exists(targetPath))
        {
            var ext = Path.GetExtension(targetPath);
            return ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".exe", StringComparison.OrdinalIgnoreCase);
        }

        if (Directory.Exists(targetPath))
        {
            var hasSourceEntry =
                Directory.GetFiles(targetPath, "*.slnx", SearchOption.TopDirectoryOnly).Length > 0 ||
                Directory.GetFiles(targetPath, "*.sln", SearchOption.TopDirectoryOnly).Length > 0 ||
                Directory.GetFiles(targetPath, "*.csproj", SearchOption.TopDirectoryOnly).Length > 0;
            return !hasSourceEntry &&
                   (Directory.GetFiles(targetPath, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
                    Directory.GetFiles(targetPath, "*.exe", SearchOption.TopDirectoryOnly).Length > 0);
        }

        return false;
    }

    internal static Task<ArchitectureSnapshot> ExtractAsync(
        string targetPath,
        ExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var totalStart = System.Diagnostics.Stopwatch.GetTimestamp();
        options ??= new ExtractionOptions();
        var fullTarget = Path.GetFullPath(targetPath);
        var diagnostics = new List<ExtractionDiagnostic>();
        var resolveStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var discovery = MetadataAssemblyDiscovery.DiscoverAssemblies(fullTarget, options, diagnostics);
        var resolveMs = System.Diagnostics.Stopwatch.GetElapsedTime(resolveStart).TotalMilliseconds;
        var rootDir = discovery.RootDir;
        var assemblyPaths = discovery.Assemblies;

        if (assemblyPaths.Count == 0)
        {
            ThrowNoAssemblies(discovery, fullTarget);
        }

        var loaded = new List<LoadedAssembly>();
        var nonManagedFiles = new List<string>();
        var failedFiles = new List<string>();
        try
        {
            var loadStart = System.Diagnostics.Stopwatch.GetTimestamp();
            LoadAssemblies(assemblyPaths, discovery, diagnostics, cancellationToken, loaded, nonManagedFiles, failedFiles);
            if (loaded.Count == 0)
            {
                ThrowNoLoadedAssemblies(discovery, fullTarget, nonManagedFiles, failedFiles);
            }

            if (!string.IsNullOrWhiteSpace(options.TargetFramework) && !discovery.FromProjectFiles)
            {
                loaded = FilterAssembliesByTargetFramework(loaded, options.TargetFramework, fullTarget);
            }
            var loadMs = System.Diagnostics.Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds;

            var extractStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var (context, excludedSyntheticCount) = MetadataExtractionIndexer.BuildExtractionContext(loaded, options, discovery, rootDir);
            ExtractAssemblies(loaded, context, cancellationToken);
            var extractionMs = System.Diagnostics.Stopwatch.GetElapsedTime(extractStart).TotalMilliseconds;

            var finalizeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            MetadataGraphSnapshotBuilder.ApplyPostExtractionMetadata(context);
            var snapshot = MetadataGraphSnapshotBuilder.BuildSnapshot(fullTarget, rootDir, options, discovery, context, diagnostics, failedFiles, excludedSyntheticCount);
            var finalizeMs = System.Diagnostics.Stopwatch.GetElapsedTime(finalizeStart).TotalMilliseconds;

            ExtractionTimingStore.Attach(snapshot.Graph, new ExtractionTimingBreakdown
            {
                Backend = "IL",
                CacheStatus = "cold",
                TotalMs = System.Diagnostics.Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds,
                TargetResolveMs = resolveMs,
                WorkspaceLoadMs = loadMs,
                ExtractionMs = extractionMs,
                FinalizeMs = finalizeMs
            });
            return Task.FromResult(snapshot);
        }
        finally
        {
            DisposeAssemblies(loaded);
        }
    }

    private static void ThrowNoAssemblies(AssemblyDiscoveryResult discovery, string fullTarget)
    {
        if (discovery.MissingProjects.Count > 0)
        {
            var shown = string.Join(", ", discovery.MissingProjects.Take(5));
            var extra = discovery.MissingProjects.Count > 5 ? $", ... (+{discovery.MissingProjects.Count - 5} more)" : string.Empty;
            throw new InvalidOperationException(
                $"No built .NET assemblies (.dll) found for {discovery.MissingProjects.Count} project(s) ({shown}{extra}) under '{fullTarget}'. Run 'dotnet build' first or use --backend roslyn.");
        }

        if (discovery.NativeExeCandidates.Count > 0)
        {
            throw new InvalidDataException(
                $"Found 0 managed .NET .dll assemblies in '{fullTarget}' (found {discovery.NativeExeCandidates.Count} executable(s): {string.Join(", ", discovery.NativeExeCandidates.Take(3))}). Single-file published executables are not supported by the IL backend; publish without PublishSingleFile (per-assembly .dll + optional .pdb) or analyze the source project with --backend roslyn.");
        }

        throw new FileNotFoundException($"No compiled .NET assemblies (.dll) found for IL extraction at '{fullTarget}'. Build the solution first or pass a .dll / bin directory.", fullTarget);
    }

    private static void LoadAssemblies(
        List<string> assemblyPaths,
        AssemblyDiscoveryResult discovery,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken,
        List<LoadedAssembly> loaded,
        List<string> nonManagedFiles,
        List<string> failedFiles)
    {
        foreach (var dllPath in assemblyPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            discovery.ProjectNamesByDllPath.TryGetValue(dllPath, out var projectNameOverride);
            var (asm, openStatus) = MetadataAssemblyDiscovery.TryOpenAssembly(dllPath, projectNameOverride, diagnostics);
            if (asm is not null)
            {
                loaded.Add(asm);
            }
            else if (openStatus == AssemblyOpenStatus.NoManagedMetadata)
            {
                nonManagedFiles.Add(Path.GetFileName(dllPath));
            }
            else
            {
                failedFiles.Add(Path.GetFileName(dllPath));
            }
        }
    }

    private static void ThrowNoLoadedAssemblies(
        AssemblyDiscoveryResult discovery,
        string fullTarget,
        List<string> nonManagedFiles,
        List<string> failedFiles)
    {
        var foundParts = new List<string>();
        if (nonManagedFiles.Count > 0)
        {
            foundParts.Add($"{nonManagedFiles.Count} non-managed/native binary file(s) ({string.Join(", ", nonManagedFiles.Take(4))})");
        }
        var nonManagedSet = nonManagedFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extraExes = discovery.NativeExeCandidates.Where(e => !nonManagedSet.Contains(e)).ToList();
        if (extraExes.Count > 0)
        {
            foundParts.Add($"{extraExes.Count} executable(s) ({string.Join(", ", extraExes.Take(3))})");
        }
        if (failedFiles.Count > 0)
        {
            foundParts.Add($"{failedFiles.Count} unreadable assembly file(s) ({string.Join(", ", failedFiles.Take(4))})");
        }
        var foundSummary = foundParts.Count > 0 ? $" Found {string.Join(" and ", foundParts)}." : string.Empty;
        throw new InvalidDataException(
            $"IL extraction at '{fullTarget}' loaded 0 managed .NET assemblies.{foundSummary} The IL backend requires per-assembly managed .dll files (with optional .pdb); single-file published apps and native binaries are not supported — build without PublishSingleFile or use --backend roslyn on the source project.");
    }

    private static List<LoadedAssembly> FilterAssembliesByTargetFramework(
        List<LoadedAssembly> loaded,
        string targetFramework,
        string fullTarget)
    {
        var matching = new List<LoadedAssembly>();
        var nonMatching = new List<LoadedAssembly>();
        var foundTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asm in loaded)
        {
            var resolvedTfm = MetadataAssemblyDiscovery.ResolveAssemblyTargetFramework(asm.Reader, asm.InferredTfm);
            if (!string.IsNullOrWhiteSpace(resolvedTfm))
            {
                foundTfms.Add(resolvedTfm);
            }

            if (string.Equals(resolvedTfm, targetFramework, StringComparison.OrdinalIgnoreCase))
            {
                matching.Add(asm);
            }
            else
            {
                nonMatching.Add(asm);
            }
        }

        if (matching.Count == 0)
        {
            var availText = foundTfms.Count > 0
                ? $" Available target framework(s): {string.Join(", ", foundTfms.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))}."
                : " The compiled assembly does not declare a TargetFrameworkAttribute.";
            throw new ArgumentException(
                $"Requested targetFramework '{targetFramework}' did not match any compiled assembly at '{fullTarget}'.{availText}",
                nameof(ExtractionOptions.TargetFramework));
        }

        foreach (var dropped in nonMatching)
        {
            dropped.Dispose();
        }
        return matching;
    }

    private static void ExtractAssemblies(
        List<LoadedAssembly> loaded,
        ExtractionContext context,
        CancellationToken cancellationToken)
    {
        foreach (var asm in loaded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MetadataAssemblyExtractor.ExtractAssembly(asm, context);
        }
    }

    private static void DisposeAssemblies(List<LoadedAssembly> loaded)
    {
        foreach (var asm in loaded)
        {
            asm.Dispose();
        }
    }
}

internal static class MetadataExtractionIndexer
{
    internal static (ExtractionContext Context, int ExcludedSyntheticCount) BuildExtractionContext(
        List<LoadedAssembly> loaded,
        ExtractionOptions options,
        AssemblyDiscoveryResult discovery,
        string rootDir)
    {
        var projectNameByAssemblyName = BuildProjectNameMap(loaded);
        var knownTypeIds = new HashSet<string>(StringComparer.Ordinal);
        var knownMethodIds = new HashSet<string>(StringComparer.Ordinal);
        var methodIdsBySimpleKey = new Dictionary<(string OwnerId, string MethodName, int GenericParamCount, int ParamCount), string>();
        var generatedPathCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var interfacesByTypeKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var fileLocalRawToCanonical = new Dictionary<string, string>(StringComparer.Ordinal);
        var enclosingTypeByTypeId = new Dictionary<string, string>(StringComparer.Ordinal);

        var projectsByRawTypeId = CollectProjectsByRawTypeId(loaded, options, generatedPathCache, rootDir, fileLocalRawToCanonical, interfacesByTypeKey);
        var collidingTypeIds = FindCollidingTypeIds(projectsByRawTypeId);

        var excludedSyntheticCount = IndexTypesAndMethods(
            loaded, options, rootDir, generatedPathCache, collidingTypeIds,
            knownTypeIds, knownMethodIds, methodIdsBySimpleKey, enclosingTypeByTypeId);

        var openGenericIndex = MetadataNameFormatter.BuildOpenGenericIndex(knownTypeIds);
        var context = new ExtractionContext(
            rootDir, options, projectNameByAssemblyName, knownTypeIds, collidingTypeIds, openGenericIndex, knownMethodIds, methodIdsBySimpleKey,
            interfacesByTypeKey, generatedPathCache, fileLocalRawToCanonical, enclosingTypeByTypeId, discovery.ProjectRefsByName, discovery.ProjectFilePathsByName);
        return (context, excludedSyntheticCount);
    }

    private static Dictionary<string, string> BuildProjectNameMap(List<LoadedAssembly> loaded)
    {
        var projectNameByAssemblyName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asm in loaded)
        {
            projectNameByAssemblyName.TryAdd(asm.AssemblyName, asm.ProjectName);
        }
        return projectNameByAssemblyName;
    }

    private static Dictionary<string, HashSet<string>> CollectProjectsByRawTypeId(
        List<LoadedAssembly> loaded,
        ExtractionOptions options,
        Dictionary<string, bool> generatedPathCache,
        string rootDir,
        Dictionary<string, string> fileLocalRawToCanonical,
        Dictionary<string, HashSet<string>> interfacesByTypeKey)
    {
        var projectsByRawTypeId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var asm in loaded)
        {
            foreach (var th in asm.Reader.TypeDefinitions)
            {
                var td = asm.Reader.GetTypeDefinition(th);
                if (MetadataTypeClassifier.ShouldSkipType(asm, td, options.IncludeGeneratedCode, generatedPathCache, rootDir))
                {
                    continue;
                }
                var rawMetadataTypeId = MetadataNameFormatter.FormatTypeDefinition(asm.Reader, th);
                var rawTypeId = MetadataTypeClassifier.GetCanonicalTypeId(asm, th, td, asm.ProjectName, rootDir);
                if (!string.Equals(rawMetadataTypeId, rawTypeId, StringComparison.Ordinal))
                {
                    fileLocalRawToCanonical[rawMetadataTypeId] = rawTypeId;
                }
                AddProjectForType(projectsByRawTypeId, rawTypeId, asm.ProjectName);

                var typeKey = MetadataNameFormatter.ComputeGenericStructuralKey(rawTypeId);
                var ifaceHandles = td.GetInterfaceImplementations();
                if (ifaceHandles.Count > 0)
                {
                    RecordInterfacesByTypeKey(asm, ifaceHandles, typeKey, interfacesByTypeKey, fileLocalRawToCanonical);
                }
            }
        }
        return projectsByRawTypeId;
    }

    private static void AddProjectForType(
        Dictionary<string, HashSet<string>> projectsByRawTypeId,
        string rawTypeId,
        string projectName)
    {
        if (!projectsByRawTypeId.TryGetValue(rawTypeId, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            projectsByRawTypeId[rawTypeId] = set;
        }
        set.Add(projectName);
    }

    private static void RecordInterfacesByTypeKey(
        LoadedAssembly asm,
        InterfaceImplementationHandleCollection ifaceHandles,
        string typeKey,
        Dictionary<string, HashSet<string>> interfacesByTypeKey,
        Dictionary<string, string> fileLocalRawToCanonical)
    {
        if (!interfacesByTypeKey.TryGetValue(typeKey, out var ifaceSet))
        {
            ifaceSet = new HashSet<string>(StringComparer.Ordinal);
            interfacesByTypeKey[typeKey] = ifaceSet;
        }
        foreach (var ih in ifaceHandles)
        {
            var ifaceId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                MetadataNameFormatter.FormatEntityHandleType(asm.Reader, asm.Reader.GetInterfaceImplementation(ih).Interface),
                fileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId))
            {
                ifaceSet.Add(MetadataNameFormatter.ComputeGenericStructuralKey(ifaceId));
            }
        }
    }

    private static HashSet<string> FindCollidingTypeIds(Dictionary<string, HashSet<string>> projectsByRawTypeId)
    {
        var colliding = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in projectsByRawTypeId)
        {
            if (kv.Value.Count > 1) colliding.Add(kv.Key);
        }
        return colliding;
    }

    private static int IndexTypesAndMethods(
        List<LoadedAssembly> loaded,
        ExtractionOptions options,
        string rootDir,
        Dictionary<string, bool> generatedPathCache,
        HashSet<string> collidingTypeIds,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        Dictionary<(string OwnerId, string MethodName, int GenericParamCount, int ParamCount), string> methodIdsBySimpleKey,
        Dictionary<string, string> enclosingTypeByTypeId)
    {
        var excludedSyntheticCount = 0;
        foreach (var asm in loaded)
        {
            foreach (var th in asm.Reader.TypeDefinitions)
            {
                var td = asm.Reader.GetTypeDefinition(th);
                if (MetadataTypeClassifier.ShouldSkipType(asm, td, options.IncludeGeneratedCode, generatedPathCache, rootDir))
                {
                    if (asm.Reader.GetString(td.Name) != "<Module>") excludedSyntheticCount++;
                    continue;
                }

                var typeId = GetQualifiedTypeId(asm, th, td, collidingTypeIds, rootDir);
                knownTypeIds.Add(typeId);
                RecordEnclosingType(asm, td, typeId, collidingTypeIds, rootDir, enclosingTypeByTypeId);

                if (options.IncludeMethods)
                {
                    IndexTypeMethods(asm, td, typeId, knownMethodIds, methodIdsBySimpleKey);
                }
            }
        }
        return excludedSyntheticCount;
    }

    private static string GetQualifiedTypeId(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        HashSet<string> collidingTypeIds,
        string rootDir)
    {
        var rawTypeId = MetadataTypeClassifier.GetCanonicalTypeId(asm, th, td, asm.ProjectName, rootDir);
        return collidingTypeIds.Contains(rawTypeId) ? $"{asm.ProjectName}::{rawTypeId}" : rawTypeId;
    }

    private static void RecordEnclosingType(
        LoadedAssembly asm,
        TypeDefinition td,
        string typeId,
        HashSet<string> collidingTypeIds,
        string rootDir,
        Dictionary<string, string> enclosingTypeByTypeId)
    {
        if (!td.IsNested) return;
        var declHandle = td.GetDeclaringType();
        if (declHandle.IsNil) return;
        var declTd = asm.Reader.GetTypeDefinition(declHandle);
        enclosingTypeByTypeId[typeId] = GetQualifiedTypeId(asm, declHandle, declTd, collidingTypeIds, rootDir);
    }

    private static void IndexTypeMethods(
        LoadedAssembly asm,
        TypeDefinition td,
        string typeId,
        HashSet<string> knownMethodIds,
        Dictionary<(string OwnerId, string MethodName, int GenericParamCount, int ParamCount), string> methodIdsBySimpleKey)
    {
        var isDelegate = MetadataTypeClassifier.DetermineTypeKind(asm.Reader, td) == ModelTypeKind.Delegate;
        foreach (var mh in td.GetMethods())
        {
            var md = asm.Reader.GetMethodDefinition(mh);
            if (!MetadataTypeClassifier.IsTrackableMethod(asm.Reader, md, isDelegate)) continue;
            var mId = MetadataTokenResolver.FormatMethodDefinitionId(asm.Reader, typeId, md, out var mName, out var gCount, out var pCount, td);
            knownMethodIds.Add(mId);
            methodIdsBySimpleKey.TryAdd((typeId, mName, gCount, pCount), mId);
        }
    }
}

internal static class MetadataGraphSnapshotBuilder
{
    internal static void ApplyPostExtractionMetadata(ExtractionContext context)
    {
        if (context.AssemblyAttrReferencedTypes.Count == 0 &&
            context.RazorViewReferencedTypes.Count == 0 &&
            context.GeneratedCodeReferencedTypes.Count == 0 &&
            context.CalledFromMemberBodyByTarget.Count == 0)
        {
            return;
        }

        for (var i = 0; i < context.Nodes.Count; i++)
        {
            var existing = context.Nodes[i];
            var mergedMeta = BuildMergedMetadata(context, existing);
            if (mergedMeta is not null)
            {
                context.Nodes[i] = existing with { Metadata = mergedMeta };
            }
        }
    }

    private static Dictionary<string, string>? BuildMergedMetadata(ExtractionContext context, CodeNode existing)
    {
        Dictionary<string, string>? mergedMeta = null;
        Dictionary<string, string> EnsureMeta() =>
            mergedMeta ??= existing.Metadata is not null
                ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);

        if (existing.Kind == NodeKind.Type)
        {
            ApplyTypeReferenceMetadata(context, existing.Id, EnsureMeta);
        }
        else if (existing.Kind == NodeKind.Method &&
                 context.CalledFromMemberBodyByTarget.TryGetValue(existing.Id, out var callerTypes))
        {
            var m = EnsureMeta();
            m[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", callerTypes);
            if (existing.ContainingTypeId is not null && callerTypes.Contains(existing.ContainingTypeId))
            {
                m[MetadataKeys.CalledFromMemberBody] = "true";
            }
        }

        return mergedMeta;
    }

    private static void ApplyTypeReferenceMetadata(
        ExtractionContext context,
        string typeId,
        Func<Dictionary<string, string>> ensureMeta)
    {
        if (context.AssemblyAttrReferencedTypes.Contains(typeId))
        {
            ensureMeta()[MetadataKeys.ReferencedByAssemblyAttribute] = "true";
        }
        if (context.RazorViewReferencedTypes.Contains(typeId))
        {
            ensureMeta()[MetadataKeys.ReferencedByRazorView] = "true";
        }
        if (context.GeneratedCodeReferencedTypes.Contains(typeId))
        {
            ensureMeta()[MetadataKeys.CalledByGeneratedCode] = "true";
        }
    }

    internal static ArchitectureSnapshot BuildSnapshot(
        string fullTarget,
        string rootDir,
        ExtractionOptions options,
        AssemblyDiscoveryResult discovery,
        ExtractionContext context,
        List<ExtractionDiagnostic> diagnostics,
        List<string> failedFiles,
        int excludedSyntheticCount)
    {
        var edges = context.EdgeAggregator
            .Select(kvp => new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight))
            .ToList();
        var loadStatus = BuildLoadStatus(discovery, context, failedFiles, excludedSyntheticCount);
        var externalDependencies = context.ExternalDependencies
            .Select(kvp => new ExternalDependency(kvp.Key.From, kvp.Key.Target, kvp.Key.Kind, kvp.Value))
            .ToList();
        var graph = new CodeGraph(
            rootDir,
            context.Nodes,
            edges,
            new CodeGraphOptions
            {
                Projects = context.ProjectInfos,
                Diagnostics = diagnostics,
                LoadStatus = loadStatus,
                ExcludedTestProjectCount = discovery.ExcludedTestProjects,
                MethodsIncluded = options.IncludeMethods,
                ExternalDependencies = externalDependencies
            });
        return new ArchitectureSnapshot(
            SnapshotId: $"il-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}",
            TargetPath: fullTarget,
            CapturedAt: DateTimeOffset.UtcNow,
            Graph: graph);
    }

    private static GraphLoadStatus BuildLoadStatus(
        AssemblyDiscoveryResult discovery,
        ExtractionContext context,
        List<string> failedFiles,
        int excludedSyntheticCount)
    {
        var degradedList = new List<string>(discovery.MissingProjects);
        degradedList.AddRange(failedFiles);
        var degradedProjects = degradedList.Count > 0
            ? degradedList.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
            : null;
        // For directory scans, native/unmanaged DLLs alongside managed assemblies are expected and not missing projects.
        var expectedCount = discovery.FromProjectFiles
            ? Math.Max(context.ProjectInfos.Count + discovery.MissingProjects.Count + failedFiles.Count, discovery.ExpectedProjects)
            : context.ProjectInfos.Count + failedFiles.Count;
        var isDegraded = discovery.MissingProjects.Count > 0 || failedFiles.Count > 0 || context.ProjectInfos.Count < expectedCount;
        var note = BuildLoadStatusNote(discovery, context, failedFiles, expectedCount, isDegraded);

        return new GraphLoadStatus(
            Backend: "il",
            ProjectsExpected: expectedCount,
            ProjectsLoaded: context.ProjectInfos.Count,
            ProjectsDegraded: degradedList.Count,
            Degraded: isDegraded,
            Approximate: true,
            Note: note,
            DegradedProjects: degradedProjects,
            ExcludedSyntheticTypeCount: excludedSyntheticCount > 0 ? excludedSyntheticCount : null);
    }

    private static string BuildLoadStatusNote(
        AssemblyDiscoveryResult discovery,
        ExtractionContext context,
        List<string> failedFiles,
        int expectedCount,
        bool isDegraded)
    {
        if (!isDegraded)
        {
            return "Compiled assemblies only; line counts and cyclomatic complexity are IL-approximate, compile-time constant/enum literals may be folded, cognitive complexity is unavailable, and DI registrations are not extracted (ideal for fast overview/graph; use --backend roslyn for CI quality gates).";
        }

        var reasons = new List<string>();
        if (discovery.MissingProjects.Count > 0)
        {
            reasons.Add($"{discovery.MissingProjects.Count} project(s) had no built .dll ({string.Join(", ", discovery.MissingProjects)})");
        }
        if (failedFiles.Count > 0)
        {
            reasons.Add($"{failedFiles.Count} assembly file(s) failed to load ({string.Join(", ", failedFiles)})");
        }
        var reasonText = reasons.Count > 0 ? string.Join("; ", reasons) : $"only {context.ProjectInfos.Count}/{expectedCount} expected assemblies loaded";
        return $"Compiled assemblies only; {reasonText}. Line counts and cyclomatic complexity are IL-approximate, compile-time constant/enum literals may be folded, cognitive complexity is unavailable, and DI registrations are not extracted; use --backend roslyn for CI gates.";
    }
}

internal static class MetadataAssemblyExtractor
{
    internal static void ExtractAssembly(LoadedAssembly asm, ExtractionContext ctx)
    {
        var reader = asm.Reader;
        var projectName = asm.ProjectName;

        var internalRefs = new List<string>();
        var externalRefs = new List<string>();
        CollectAssemblyReferences(reader, projectName, ctx, internalRefs, externalRefs);
        AddDeclaredProjectReferences(ctx, projectName, internalRefs);

        internalRefs = internalRefs.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        externalRefs = externalRefs.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        ctx.CurrentProjectName = projectName;
        ctx.CurrentInternalRefs = internalRefs;

        var (hasCsprojPath, csprojFilePath, relProjectPath) = ResolveProjectPaths(asm, projectName, ctx);
        // Modern .NET executables are .dlls with a non-zero CorHeader entry point token!
        var outputKind = DetermineOutputKind(asm);
        var tfm = MetadataAssemblyDiscovery.ResolveAssemblyTargetFramework(reader, asm.InferredTfm);
        MetadataAttributeReader.CollectAssemblyCustomAttributes(reader, $"project:{projectName}", ctx);

        var sourceDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emittedTypeCount = ExtractTypes(asm, projectName, outputKind, ctx, sourceDocuments);

        ctx.ProjectInfos.Add(new ModelProjectInfo(
            Name: projectName,
            FilePath: relProjectPath,
            TargetFramework: tfm,
            ProjectReferences: internalRefs,
            PackageReferences: externalRefs,
            TypeCount: emittedTypeCount,
            DocumentCount: sourceDocuments.Count));

        AddProjectNodeAndEdges(projectName, outputKind, relProjectPath, csprojFilePath, hasCsprojPath, tfm, internalRefs, ctx);
    }

    private static void CollectAssemblyReferences(
        MetadataReader reader,
        string projectName,
        ExtractionContext ctx,
        List<string> internalRefs,
        List<string> externalRefs)
    {
        foreach (var refHandle in reader.AssemblyReferences)
        {
            var refName = reader.GetString(reader.GetAssemblyReference(refHandle).Name);
            if (ctx.ProjectNameByAssemblyName.TryGetValue(refName, out var resolvedRefProject) &&
                !string.Equals(resolvedRefProject, projectName, StringComparison.OrdinalIgnoreCase))
            {
                internalRefs.Add(resolvedRefProject);
            }
            else if (IsExternalAssemblyReference(refName))
            {
                externalRefs.Add(refName);
            }
        }
    }

    private static bool IsExternalAssemblyReference(string refName) =>
        !refName.StartsWith("System.", StringComparison.Ordinal) &&
        !refName.Equals("System", StringComparison.Ordinal) &&
        !refName.Equals("mscorlib", StringComparison.Ordinal) &&
        !refName.Equals("netstandard", StringComparison.Ordinal);

    private static void AddDeclaredProjectReferences(ExtractionContext ctx, string projectName, List<string> internalRefs)
    {
        if (ctx.ProjectRefsByName is null ||
            !ctx.ProjectRefsByName.TryGetValue(projectName, out var declaredRefs))
        {
            return;
        }

        var loadedProjectSet = ctx.ProjectNameByAssemblyName.Values
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var dr in declaredRefs)
        {
            if (!string.Equals(dr, projectName, StringComparison.OrdinalIgnoreCase) &&
                loadedProjectSet.Contains(dr))
            {
                internalRefs.Add(dr);
            }
        }
    }

    private static (bool HasCsprojPath, string? CsprojFilePath, string RelProjectPath) ResolveProjectPaths(
        LoadedAssembly asm,
        string projectName,
        ExtractionContext ctx)
    {
        string? csprojFilePath = null;
        var hasCsprojPath = ctx.ProjectFilePathsByName is not null &&
                            ctx.ProjectFilePathsByName.TryGetValue(projectName, out csprojFilePath);
        var relProjectPath = hasCsprojPath && csprojFilePath is not null
            ? MetadataTypeClassifier.MakeRelativePath(ctx.RootDir, csprojFilePath)
            : MetadataTypeClassifier.MakeRelativePath(ctx.RootDir, asm.FilePath);
        return (hasCsprojPath, csprojFilePath, relProjectPath);
    }

    private static string DetermineOutputKind(LoadedAssembly asm)
    {
        var hasEntryPoint = asm.PeReader.PEHeaders.IsExe ||
                            (asm.PeReader.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0) != 0;
        return hasEntryPoint ? "ConsoleApplication" : "DynamicallyLinkedLibrary";
    }

    private static int ExtractTypes(
        LoadedAssembly asm,
        string projectName,
        string outputKind,
        ExtractionContext ctx,
        HashSet<string> sourceDocuments)
    {
        var reader = asm.Reader;
        var emittedTypeCount = 0;
        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (MetadataTypeClassifier.ShouldSkipType(asm, td, ctx.Options.IncludeGeneratedCode, ctx.GeneratedPathCache, ctx.RootDir))
            {
                if (!ctx.Options.IncludeGeneratedCode)
                {
                    HandleSkippedType(asm, th, td, ctx);
                }
                continue;
            }

            emittedTypeCount++;
            MetadataTypeEmitter.ExtractType(asm, th, td, projectName, outputKind, ctx, sourceDocuments);
        }
        return emittedTypeCount;
    }

    private static void HandleSkippedType(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        ExtractionContext ctx)
    {
        var reader = asm.Reader;
        var skippedNs = reader.GetString(td.Namespace);
        var skippedName = reader.GetString(td.Name);
        if (skippedNs.StartsWith("__Blazor.", StringComparison.Ordinal))
        {
            HoistBlazorTypeInferenceReferences(asm, th, td, skippedNs, ctx);
        }
        else if (skippedNs.StartsWith("AspNetCoreGeneratedDocument", StringComparison.Ordinal))
        {
            CollectReferencedTypesFromSkippedType(asm, th, td, ctx, ctx.RazorViewReferencedTypes);
        }
        else if (skippedName != "<Module>" &&
                 !skippedName.StartsWith('<') &&
                 !MetadataTypeClassifier.IsSystemPolyfillType(asm, td, skippedNs, skippedName, ctx.GeneratedPathCache, ctx.RootDir))
        {
            CollectReferencedTypesFromSkippedType(asm, th, td, ctx, ctx.GeneratedCodeReferencedTypes);
        }
    }

    private static void AddProjectNodeAndEdges(
        string projectName,
        string outputKind,
        string relProjectPath,
        string? csprojFilePath,
        bool hasCsprojPath,
        string? tfm,
        List<string> internalRefs,
        ExtractionContext ctx)
    {
        var projMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.OutputKind] = outputKind,
            ["extractor"] = "IL"
        };
        if (hasCsprojPath && !string.IsNullOrWhiteSpace(csprojFilePath))
        {
            var (isReusableLib, isPackAsTool) = MetadataAssemblyDiscovery.ReadIlPackagingMetadata(projectName, relProjectPath, outputKind, csprojFilePath, tfm);
            if (isReusableLib) projMetadata[MetadataKeys.IsReusableLibrary] = "true";
            if (isPackAsTool) projMetadata[MetadataKeys.IsPackAsTool] = "true";
        }

        ctx.Nodes.Add(new CodeNode
        {
            Id = $"project:{projectName}",
            Name = projectName,
            FullName = projectName,
            Kind = NodeKind.Project,
            ProjectName = projectName,
            Location = new SourceLocation(relProjectPath, 1, 1),
            Metadata = projMetadata
        });

        foreach (var refName in internalRefs)
        {
            MetadataEdgeRecorder.AddEdge(ctx.EdgeAggregator, $"project:{projectName}", $"project:{refName}", DependencyKind.ProjectReference, null);
        }
    }

    private static void HoistBlazorTypeInferenceReferences(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        string skippedNs,
        ExtractionContext ctx)
    {
        var rawOwner = skippedNs["__Blazor.".Length..];
        var ownerId = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(rawOwner, ctx);
        if (!ctx.KnownTypeIds.Contains(ownerId))
        {
            return;
        }

        var reader = asm.Reader;
        var provider = new SignatureTypeProvider();
        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            try
            {
                var sig = md.DecodeSignature(provider, null);
                MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(ownerId, sig.ReturnType, DependencyKind.TypeReference, null, ctx);
                foreach (var pt in sig.ParameterTypes)
                {
                    MetadataEdgeRecorder.RecordFormattedTypeWithGenericArgs(ownerId, pt, DependencyKind.TypeReference, null, ctx);
                }
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", $"Failed to decode method signature while hoisting Blazor references for '{ownerId}'.", ex);
            }

            if (md.RelativeVirtualAddress == 0) continue;
            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                var ilRes = IlBodyAnalyzer.Analyze(body, reader, th);
                foreach (var (token, depKind) in ilRes.References)
                {
                    MetadataTokenResolver.ResolveAndRecordIlToken(reader, ownerId, token, depKind, null, ctx);
                }
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", $"Failed to analyze method IL while hoisting Blazor references for '{ownerId}'.", ex);
            }
        }
    }

    private static void CollectReferencedTypesFromSkippedType(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        ExtractionContext ctx,
        HashSet<string> targetSet)
    {
        var reader = asm.Reader;
        void RecordTypeRef(string? rawFormatted)
        {
            if (string.IsNullOrWhiteSpace(rawFormatted)) return;
            foreach (var part in MetadataTokenResolver.EnumerateFormattedTypeAndGenericArgs(MetadataTypeClassifier.DemangleFileLocalTypeId(rawFormatted, ctx.FileLocalRawToCanonical)))
            {
                var resolved = MetadataEdgeRecorder.ResolveKnownOrCollidingTypeId(part, ctx);
                if (ctx.KnownTypeIds.Contains(resolved))
                {
                    targetSet.Add(resolved);
                }
            }
        }

        if (!td.BaseType.IsNil)
        {
            RecordTypeRef(MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType));
        }

        var provider = new SignatureTypeProvider();
        foreach (var fh in td.GetFields())
        {
            try
            {
                RecordTypeRef(reader.GetFieldDefinition(fh).DecodeSignature(provider, null));
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", "Failed to decode field signature while collecting referenced types from skipped type.", ex);
            }
        }

        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            try
            {
                var sig = md.DecodeSignature(provider, null);
                RecordTypeRef(sig.ReturnType);
                foreach (var pt in sig.ParameterTypes) RecordTypeRef(pt);
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", "Failed to decode method signature while collecting referenced types from skipped type.", ex);
            }

            if (md.RelativeVirtualAddress == 0) continue;
            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                var ilRes = IlBodyAnalyzer.Analyze(body, reader, th);
                foreach (var (token, _) in ilRes.References)
                {
                    MetadataTokenResolver.RecordIlTokenTypeReference(reader, token, RecordTypeRef);
                }
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-metadata", "Failed to analyze method IL while collecting referenced types from skipped type.", ex);
            }
        }
    }
}

internal static class MetadataTypeEmitter
{
    internal static void ExtractType(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        string projectName,
        string outputKind,
        ExtractionContext ctx,
        HashSet<string> sourceDocuments)
    {
        var reader = asm.Reader;
        var identity = ResolveTypeIdentity(asm, th, td, projectName, ctx);
        EnsureNamespaceNode(ctx, identity.Namespace, projectName);

        var typeKind = MetadataTypeClassifier.DetermineTypeKind(reader, td);
        var (isStatic, isAbstract) = ResolveTypeFlags(td, typeKind);
        var accessibility = MetadataTypeClassifier.MapTypeAccessibility(td.Attributes);
        var structuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(identity.TypeId);

        var stats = new TypeStatsAccumulator(typeKind == ModelTypeKind.Delegate ? 0 : td.GetFields().Count + td.GetProperties().Count + td.GetEvents().Count);
        var baseTypesList = MetadataTypeMemberExtractor.ExtractTypeHierarchyAndAttributes(reader, td, identity.TypeId, ctx, out var typeAttrNames);
        MetadataTypeMemberExtractor.ExtractFieldPropertyEventSignatures(reader, td, identity.TypeId, ctx);

        var baseTypeStructuralKey = ResolveBaseTypeKeys(reader, td, ctx, out var baseTypeFormattedId);
        var hasOwnInstanceFields = HasOwnInstanceFields(reader, td);
        var hasInstanceState = hasOwnInstanceFields || baseTypeStructuralKey is not null;

        // Collect state-machine nested type names explicitly attributed to methods ([AsyncStateMachine] / [IteratorStateMachine])
        // so overloaded async/iterator methods do not collide on bare method name.
        var stateMachineTypeByMethod = CollectStateMachineTypes(reader, td, out var attributedStateMachineTypes);
        // Collect explicit interface & covariant return implementations (MethodImpl table) for accurate dead-code metadata
        var explicitImplInterfaceByBody = CollectExplicitInterfaceImplementations(reader, td, ctx);
        var implementedInterfaceIds = CollectImplementedInterfaceIds(reader, td, ctx);

        // Pre-fold compiler-generated nested async/iterator state machines (<Method>d__N) & lambda closures (<>c*)
        var foldedHelpers = MetadataCompilerGeneratedFolder.FoldCompilerGeneratedNestedTypes(
            asm, th, td, identity.TypeId, structuralKey, baseTypeStructuralKey, ctx, stats, sourceDocuments,
            attributedStateMachineTypes, out var foldedByStateMachineType);

        // Pre-fold direct compiler-generated local functions & lambdas declared on the owning type
        // (e.g. <<Main>$>g__Helper|0_0, <Method>g__Local|1_0, <Method>b__0_0) so their CC, LCOM4 refs,
        // and call edges are folded into their enclosing method before skipping them as standalone nodes.
        MetadataCompilerGeneratedFolder.FoldDirectCompilerGeneratedMethods(
            asm, th, td, identity.TypeId, structuralKey, baseTypeStructuralKey, ctx, stats, sourceDocuments,
            stateMachineTypeByMethod, foldedByStateMachineType, foldedHelpers);

        // Process declared methods of this type
        var (instanceMethodRefs, propertyAccessorLinks, methodAttrNames) = ProcessDeclaredMethods(
            asm, th, td, identity.TypeId, identity.SimpleName, projectName, identity.Namespace, outputKind, typeKind,
            isStatic, structuralKey, baseTypeStructuralKey, baseTypeFormattedId, implementedInterfaceIds,
            stateMachineTypeByMethod, explicitImplInterfaceByBody, foldedByStateMachineType,
            ctx, stats, sourceDocuments, foldedHelpers);

        var lcom4 = ComputeTypeLcom4(typeKind, isStatic, hasOwnInstanceFields, hasInstanceState, instanceMethodRefs, propertyAccessorLinks);
        var isDataType = IsDataType(td, typeKind, isStatic, isAbstract, instanceMethodRefs.Count);
        var lineCount = stats.ComputeLineCount();
        var typeMetadata = MetadataTypeMemberExtractor.BuildTypeMetadata(
            outputKind, typeKind, isAbstract, isStatic, stats,
            typeAttrNames, baseTypesList, methodAttrNames, identity.IsSyntheticTopLevel, isDataType);
        var containingTypeId = ResolveContainingTypeId(asm, td, identity.TypeId, projectName, ctx);

        ctx.Nodes.Add(new CodeNode
        {
            Id = identity.TypeId,
            Name = identity.SimpleName,
            FullName = identity.FullName,
            Kind = NodeKind.Type,
            ProjectName = projectName,
            Namespace = identity.Namespace,
            TypeKind = typeKind,
            Accessibility = accessibility,
            IsAbstract = isAbstract,
            IsStatic = isStatic,
            Location = stats.PrimaryLocation,
            LineCount = lineCount,
            CyclomaticComplexity = stats.TotalCc,
            ConstructorParameterCount = stats.MaxCtorParams,
            MemberCount = stats.MemberCount,
            Metadata = typeMetadata,
            Lcom4 = lcom4,
            ContainingTypeId = containingTypeId
        });
    }

    private static (bool IsSyntheticTopLevel, string FullName, string TypeId, string SimpleName, string Namespace) ResolveTypeIdentity(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        string projectName,
        ExtractionContext ctx)
    {
        var reader = asm.Reader;
        var isSyntheticTopLevel = MetadataTypeClassifier.IsSynthesizedTopLevelProgram(reader, td);
        var fullName = MetadataTypeClassifier.GetCanonicalTypeId(asm, th, td, projectName, ctx.RootDir);
        var typeId = ctx.CollidingTypeIds.Contains(fullName) ? $"{projectName}::{fullName}" : fullName;
        var rawTypeName = reader.GetString(td.Name);
        var simpleName = ResolveSimpleTypeName(rawTypeName);
        var ns = isSyntheticTopLevel ? projectName : MetadataTypeClassifier.ResolveNamespace(reader, td);
        return (isSyntheticTopLevel, fullName, typeId, simpleName, ns);
    }

    private static string ResolveSimpleTypeName(string rawTypeName) =>
        MetadataTypeClassifier.TryDemangleFileLocalSegment(rawTypeName, out var demangledSimple, out _, out _)
            ? MetadataNameFormatter.GetSimpleTypeName(demangledSimple)
            : MetadataNameFormatter.GetSimpleTypeName(rawTypeName);

    private static void EnsureNamespaceNode(ExtractionContext ctx, string ns, string projectName)
    {
        if (!ctx.NamespacesSeen.Add(ns)) return;
        ctx.Nodes.Add(new CodeNode
        {
            Id = $"ns:{ns}",
            Name = ns.Contains('.') ? ns[(ns.LastIndexOf('.') + 1)..] : ns,
            FullName = ns,
            Kind = NodeKind.Namespace,
            ProjectName = projectName,
            Namespace = ns
        });
    }

    private static (bool IsStatic, bool IsAbstract) ResolveTypeFlags(TypeDefinition td, ModelTypeKind typeKind)
    {
        var isStatic = td.Attributes.HasFlag(TypeAttributes.Abstract) && td.Attributes.HasFlag(TypeAttributes.Sealed);
        var isAbstract = !isStatic && (td.Attributes.HasFlag(TypeAttributes.Abstract) || typeKind == ModelTypeKind.Interface);
        return (isStatic, isAbstract);
    }

    private static string? ResolveBaseTypeKeys(
        MetadataReader reader,
        TypeDefinition td,
        ExtractionContext ctx,
        out string? baseTypeFormattedId)
    {
        baseTypeFormattedId = null;
        if (td.BaseType.IsNil) return null;

        var baseName = MetadataTypeClassifier.DemangleFileLocalTypeId(
            MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType),
            ctx.FileLocalRawToCanonical);
        if (string.IsNullOrEmpty(baseName)) return null;
        if (baseName is "System.Object" or "System.ValueType" or "System.Enum") return null;

        baseTypeFormattedId = baseName;
        return MetadataNameFormatter.ComputeGenericStructuralKey(baseName);
    }

    private static bool HasOwnInstanceFields(MetadataReader reader, TypeDefinition td) =>
        td.GetFields().Any(fh => !reader.GetFieldDefinition(fh).Attributes.HasFlag(FieldAttributes.Static));

    private static Dictionary<MethodDefinitionHandle, string> CollectStateMachineTypes(
        MetadataReader reader,
        TypeDefinition td,
        out HashSet<string> attributedStateMachineTypes)
    {
        var stateMachineTypeByMethod = new Dictionary<MethodDefinitionHandle, string>();
        attributedStateMachineTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            var smName = MetadataCompilerGeneratedFolder.TryGetStateMachineNestedTypeName(reader, md);
            if (string.IsNullOrEmpty(smName)) continue;
            stateMachineTypeByMethod[mh] = smName;
            attributedStateMachineTypes.Add(smName);
        }
        return stateMachineTypeByMethod;
    }

    private static Dictionary<MethodDefinitionHandle, (string DeclTypeName, EntityHandle DeclHandle)> CollectExplicitInterfaceImplementations(
        MetadataReader reader,
        TypeDefinition td,
        ExtractionContext ctx)
    {
        var explicitImplInterfaceByBody = new Dictionary<MethodDefinitionHandle, (string DeclTypeName, EntityHandle DeclHandle)>();
        foreach (var mih in td.GetMethodImplementations())
        {
            var mi = reader.GetMethodImplementation(mih);
            if (mi.MethodBody.Kind != HandleKind.MethodDefinition) continue;
            explicitImplInterfaceByBody[(MethodDefinitionHandle)mi.MethodBody] = (
                ResolveExplicitDeclarationName(reader, mi, ctx),
                mi.MethodDeclaration);
        }
        return explicitImplInterfaceByBody;
    }

    private static string ResolveExplicitDeclarationName(
        MetadataReader reader,
        MethodImplementation mi,
        ExtractionContext ctx)
    {
        string? declTypeName = null;
        if (mi.MethodDeclaration.Kind == HandleKind.MemberReference)
        {
            declTypeName = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)mi.MethodDeclaration).Parent);
        }
        else if (mi.MethodDeclaration.Kind == HandleKind.MethodDefinition)
        {
            var declType = reader.GetMethodDefinition((MethodDefinitionHandle)mi.MethodDeclaration).GetDeclaringType();
            if (!declType.IsNil) declTypeName = MetadataNameFormatter.FormatTypeDefinition(reader, declType);
        }

        return declTypeName is not null
            ? MetadataTypeClassifier.DemangleFileLocalTypeId(declTypeName, ctx.FileLocalRawToCanonical)
            : string.Empty;
    }

    private static List<string> CollectImplementedInterfaceIds(
        MetadataReader reader,
        TypeDefinition td,
        ExtractionContext ctx)
    {
        var implementedInterfaceIds = new List<string>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            var ifaceId = MetadataTypeClassifier.DemangleFileLocalTypeId(
                MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetInterfaceImplementation(ih).Interface),
                ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId)) implementedInterfaceIds.Add(ifaceId);
        }
        return implementedInterfaceIds;
    }

    private static (
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> InstanceMethodRefs,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> PropertyAccessorLinks,
        HashSet<string> MethodAttrNames) ProcessDeclaredMethods(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        string typeId,
        string simpleName,
        string projectName,
        string ns,
        string outputKind,
        ModelTypeKind typeKind,
        bool isStatic,
        string structuralKey,
        string? baseTypeStructuralKey,
        string? baseTypeFormattedId,
        List<string> implementedInterfaceIds,
        Dictionary<MethodDefinitionHandle, string> stateMachineTypeByMethod,
        Dictionary<MethodDefinitionHandle, (string DeclTypeName, EntityHandle DeclHandle)> explicitImplInterfaceByBody,
        Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        Dictionary<string, FoldedMethodContribution> foldedHelpers)
    {
        var reader = asm.Reader;
        var instanceMethodRefs = new List<(string Name, HashSet<string> Fields, HashSet<string> Calls)>();
        var propertyAccessorLinks = new List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)>();
        var methodAttrNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            stateMachineTypeByMethod.TryGetValue(mh, out var ownStateMachineType);
            var hasExplicitImpl = explicitImplInterfaceByBody.TryGetValue(mh, out var explicitImplInfo);
            MetadataTypeMemberExtractor.ProcessMethod(
                asm, th, md, mh, typeId, simpleName, projectName, ns, outputKind, typeKind,
                isStatic, structuralKey, baseTypeStructuralKey, baseTypeFormattedId, implementedInterfaceIds,
                hasExplicitImpl ? explicitImplInfo.DeclTypeName : null,
                hasExplicitImpl ? explicitImplInfo.DeclHandle : default,
                ownStateMachineType, foldedByStateMachineType,
                ctx, stats, sourceDocuments, foldedHelpers,
                instanceMethodRefs, propertyAccessorLinks, methodAttrNames);
        }

        return (instanceMethodRefs, propertyAccessorLinks, methodAttrNames);
    }

    private static int ComputeTypeLcom4(
        ModelTypeKind typeKind,
        bool isStatic,
        bool hasOwnInstanceFields,
        bool hasInstanceState,
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> instanceMethodRefs,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks)
    {
        var hasObservedInstanceState = hasOwnInstanceFields ||
            (hasInstanceState && (instanceMethodRefs.Any(m => m.Fields.Count > 0) ||
                                  propertyAccessorLinks.Any(p => p.Fields.Count > 0)));
        return typeKind is ModelTypeKind.Interface or ModelTypeKind.Enum or ModelTypeKind.Delegate || isStatic
            ? 0
            : MetadataTypeMemberExtractor.ComputeIlLcom4(instanceMethodRefs, propertyAccessorLinks, hasObservedInstanceState);
    }

    private static bool IsDataType(
        TypeDefinition td,
        ModelTypeKind typeKind,
        bool isStatic,
        bool isAbstract,
        int instanceMethodCount) =>
        typeKind == ModelTypeKind.Record ||
        (!isStatic && !isAbstract && typeKind is ModelTypeKind.Class or ModelTypeKind.Struct &&
         instanceMethodCount == 0 && (td.GetFields().Count > 0 || td.GetProperties().Count > 0));

    private static string? ResolveContainingTypeId(
        LoadedAssembly asm,
        TypeDefinition td,
        string typeId,
        string projectName,
        ExtractionContext ctx)
    {
        if (!td.IsNested) return null;
        var enclosing = ctx.EnclosingTypeByTypeId.GetValueOrDefault(typeId);
        if (enclosing is not null) return enclosing;
        var declHandle = td.GetDeclaringType();
        return MetadataTypeClassifier.GetCanonicalTypeId(
            asm, declHandle, asm.Reader.GetTypeDefinition(declHandle), projectName, ctx.RootDir);
    }
}

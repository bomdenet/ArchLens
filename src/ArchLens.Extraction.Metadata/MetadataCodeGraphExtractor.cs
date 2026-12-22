using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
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
    private static readonly HashSet<string> RecordBoilerplateMethods = new(StringComparer.Ordinal)
    {
        "<Clone>$", "PrintMembers", "Equals", "GetHashCode", "ToString", "Deconstruct"
    };

    public string Name => "IL";

    public bool CanHandle(string targetPath)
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

    public Task<ArchitectureSnapshot> ExtractAsync(
        string targetPath,
        ExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ExtractionOptions();
        var fullTarget = Path.GetFullPath(targetPath);
        var diagnostics = new List<ExtractionDiagnostic>();
        var discovery = DiscoverAssemblies(fullTarget, options, diagnostics);
        var rootDir = discovery.RootDir;
        var assemblyPaths = discovery.Assemblies;

        if (assemblyPaths.Count == 0)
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

        var loaded = new List<LoadedAssembly>();
        var nonManagedFiles = new List<string>();
        var failedFiles = new List<string>();
        try
        {
            foreach (var dllPath in assemblyPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                discovery.ProjectNamesByDllPath.TryGetValue(dllPath, out var projectNameOverride);
                var (asm, openStatus) = TryOpenAssembly(dllPath, projectNameOverride, diagnostics);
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

            if (loaded.Count == 0)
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

            if (!string.IsNullOrWhiteSpace(options.TargetFramework) && !discovery.FromProjectFiles)
            {
                var matching = new List<LoadedAssembly>();
                var nonMatching = new List<LoadedAssembly>();
                var foundTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var asm in loaded)
                {
                    var resolvedTfm = ResolveAssemblyTargetFramework(asm.Reader, asm.InferredTfm);
                    if (!string.IsNullOrWhiteSpace(resolvedTfm))
                    {
                        foundTfms.Add(resolvedTfm);
                    }

                    if (string.Equals(resolvedTfm, options.TargetFramework, StringComparison.OrdinalIgnoreCase))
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
                        $"Requested targetFramework '{options.TargetFramework}' did not match any compiled assembly at '{fullTarget}'.{availText}",
                        nameof(options.TargetFramework));
                }

                foreach (var dropped in nonMatching)
                {
                    dropped.Dispose();
                }
                loaded = matching;
            }

            // Pass 1: Collect known assemblies, assembly->project name mapping, type IDs, O(1) open-generic index, and method IDs
            var projectNameByAssemblyName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asm in loaded)
            {
                projectNameByAssemblyName.TryAdd(asm.AssemblyName, asm.ProjectName);
            }
            var knownTypeIds = new HashSet<string>(StringComparer.Ordinal);
            var knownMethodIds = new HashSet<string>(StringComparer.Ordinal);
            var methodIdsBySimpleKey = new Dictionary<(string OwnerId, string MethodName, int GenericParamCount, int ParamCount), string>();

            var excludedSyntheticCount = 0;
            var generatedPathCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var interfacesByTypeKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var fileLocalRawToCanonical = new Dictionary<string, string>(StringComparer.Ordinal);
            var enclosingTypeByTypeId = new Dictionary<string, string>(StringComparer.Ordinal);

            // Detect type full names that appear in multiple independent assemblies so we qualify colliding IDs
            // as "{ProjectName}::{FullName}" instead of overwriting nodes and inventing false cross-assembly cycles.
            var projectsByRawTypeId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var asm in loaded)
            {
                foreach (var th in asm.Reader.TypeDefinitions)
                {
                    var td = asm.Reader.GetTypeDefinition(th);
                    if (ShouldSkipType(asm, td, options.IncludeGeneratedCode, generatedPathCache, rootDir))
                    {
                        continue;
                    }
                    var rawMetadataTypeId = MetadataNameFormatter.FormatTypeDefinition(asm.Reader, th);
                    var rawTypeId = GetCanonicalTypeId(asm, th, td, asm.ProjectName, rootDir);
                    if (!string.Equals(rawMetadataTypeId, rawTypeId, StringComparison.Ordinal))
                    {
                        fileLocalRawToCanonical[rawMetadataTypeId] = rawTypeId;
                    }
                    if (!projectsByRawTypeId.TryGetValue(rawTypeId, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        projectsByRawTypeId[rawTypeId] = set;
                    }
                    set.Add(asm.ProjectName);

                    var typeKey = MetadataNameFormatter.ComputeGenericStructuralKey(rawTypeId);
                    var ifaceHandles = td.GetInterfaceImplementations();
                    if (ifaceHandles.Count > 0)
                    {
                        if (!interfacesByTypeKey.TryGetValue(typeKey, out var ifaceSet))
                        {
                            ifaceSet = new HashSet<string>(StringComparer.Ordinal);
                            interfacesByTypeKey[typeKey] = ifaceSet;
                        }
                        foreach (var ih in ifaceHandles)
                        {
                            var ifaceId = DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(asm.Reader, asm.Reader.GetInterfaceImplementation(ih).Interface), fileLocalRawToCanonical);
                            if (!string.IsNullOrEmpty(ifaceId))
                            {
                                ifaceSet.Add(MetadataNameFormatter.ComputeGenericStructuralKey(ifaceId));
                            }
                        }
                    }
                }
            }
            var collidingTypeIds = projectsByRawTypeId
                .Where(kv => kv.Value.Count > 1)
                .Select(kv => kv.Key)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var asm in loaded)
            {
                foreach (var th in asm.Reader.TypeDefinitions)
                {
                    var td = asm.Reader.GetTypeDefinition(th);
                    if (ShouldSkipType(asm, td, options.IncludeGeneratedCode, generatedPathCache, rootDir))
                    {
                        var rawName = asm.Reader.GetString(td.Name);
                        if (rawName != "<Module>") excludedSyntheticCount++;
                        continue;
                    }

                    var rawTypeId = GetCanonicalTypeId(asm, th, td, asm.ProjectName, rootDir);
                    var typeId = collidingTypeIds.Contains(rawTypeId) ? $"{asm.ProjectName}::{rawTypeId}" : rawTypeId;
                    knownTypeIds.Add(typeId);

                    if (td.IsNested)
                    {
                        var declHandle = td.GetDeclaringType();
                        if (!declHandle.IsNil)
                        {
                            var declTd = asm.Reader.GetTypeDefinition(declHandle);
                            var rawDeclId = GetCanonicalTypeId(asm, declHandle, declTd, asm.ProjectName, rootDir);
                            var declId = collidingTypeIds.Contains(rawDeclId) ? $"{asm.ProjectName}::{rawDeclId}" : rawDeclId;
                            enclosingTypeByTypeId[typeId] = declId;
                        }
                    }

                    if (options.IncludeMethods)
                    {
                        var isDelegate = DetermineTypeKind(asm.Reader, td) == ModelTypeKind.Delegate;
                        foreach (var mh in td.GetMethods())
                        {
                            var md = asm.Reader.GetMethodDefinition(mh);
                            if (IsTrackableMethod(asm.Reader, md, isDelegate))
                            {
                                var mId = FormatMethodDefinitionId(asm.Reader, typeId, md, out var mName, out var gCount, out var pCount, td);
                                knownMethodIds.Add(mId);
                                methodIdsBySimpleKey.TryAdd((typeId, mName, gCount, pCount), mId);
                            }
                        }
                    }
                }
            }

            var openGenericIndex = MetadataNameFormatter.BuildOpenGenericIndex(knownTypeIds);
            var context = new ExtractionContext(
                rootDir, options, projectNameByAssemblyName, knownTypeIds, collidingTypeIds, openGenericIndex, knownMethodIds, methodIdsBySimpleKey,
                interfacesByTypeKey, generatedPathCache, fileLocalRawToCanonical, enclosingTypeByTypeId, discovery.ProjectRefsByName, discovery.ProjectFilePathsByName);

            // Pass 2: Extract assemblies, types, folded state machines/closures, methods, and edges
            foreach (var asm in loaded)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExtractAssembly(asm, context);
            }

            if (context.AssemblyAttrReferencedTypes.Count > 0 ||
                context.RazorViewReferencedTypes.Count > 0 ||
                context.GeneratedCodeReferencedTypes.Count > 0 ||
                context.CalledFromMemberBodyByTarget.Count > 0)
            {
                for (var i = 0; i < context.Nodes.Count; i++)
                {
                    var existing = context.Nodes[i];
                    Dictionary<string, string>? mergedMeta = null;
                    Dictionary<string, string> EnsureMeta() =>
                        mergedMeta ??= existing.Metadata is not null
                            ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                            : new Dictionary<string, string>(StringComparer.Ordinal);

                    if (existing.Kind == NodeKind.Type)
                    {
                        if (context.AssemblyAttrReferencedTypes.Contains(existing.Id))
                        {
                            EnsureMeta()[MetadataKeys.ReferencedByAssemblyAttribute] = "true";
                        }
                        if (context.RazorViewReferencedTypes.Contains(existing.Id))
                        {
                            EnsureMeta()["referencedByRazorView"] = "true";
                        }
                        if (context.GeneratedCodeReferencedTypes.Contains(existing.Id))
                        {
                            EnsureMeta()["calledByGeneratedCode"] = "true";
                        }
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

                    if (mergedMeta is not null)
                    {
                        context.Nodes[i] = existing with { Metadata = mergedMeta };
                    }
                }
            }

            var edges = context.EdgeAggregator
                .Select(kvp => new DependencyEdge(kvp.Key.From, kvp.Key.To, kvp.Key.Kind, kvp.Value.Location, kvp.Value.Weight))
                .ToList();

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

            string note;
            if (isDegraded)
            {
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
                note = $"Compiled assemblies only; {reasonText}. Line counts and cyclomatic complexity are IL-approximate, compile-time constant/enum literals may be folded, cognitive complexity is unavailable, and DI registrations are not extracted; use --backend roslyn for CI gates.";
            }
            else
            {
                note = "Compiled assemblies only; line counts and cyclomatic complexity are IL-approximate, compile-time constant/enum literals may be folded, cognitive complexity is unavailable, and DI registrations are not extracted (ideal for fast overview/graph; use --backend roslyn for CI quality gates).";
            }

            var loadStatus = new GraphLoadStatus(
                Backend: "il",
                ProjectsExpected: expectedCount,
                ProjectsLoaded: context.ProjectInfos.Count,
                ProjectsDegraded: degradedList.Count,
                Degraded: isDegraded,
                Approximate: true,
                Note: note,
                DegradedProjects: degradedProjects,
                ExcludedSyntheticTypeCount: excludedSyntheticCount > 0 ? excludedSyntheticCount : null);

            var externalDependencies = context.ExternalDependencies
                .Select(kvp => new ExternalDependency(kvp.Key.From, kvp.Key.Target, kvp.Key.Kind, kvp.Value))
                .ToList();
            var graph = new CodeGraph(
                rootDir, context.Nodes, edges, context.ProjectInfos, diagnostics,
                loadStatus: loadStatus,
                excludedTestProjectCount: discovery.ExcludedTestProjects,
                methodsIncluded: options.IncludeMethods,
                externalDependencies: externalDependencies);
            var snapshot = new ArchitectureSnapshot(
                SnapshotId: $"il-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}",
                TargetPath: fullTarget,
                CapturedAt: DateTimeOffset.UtcNow,
                Graph: graph);

            return Task.FromResult(snapshot);
        }
        finally
        {
            foreach (var asm in loaded)
            {
                asm.Dispose();
            }
        }
    }

    private static void ExtractAssembly(LoadedAssembly asm, ExtractionContext ctx)
    {
        var reader = asm.Reader;
        var projectName = asm.ProjectName;

        var internalRefs = new List<string>();
        var externalRefs = new List<string>();
        foreach (var refHandle in reader.AssemblyReferences)
        {
            var refName = reader.GetString(reader.GetAssemblyReference(refHandle).Name);
            if (ctx.ProjectNameByAssemblyName.TryGetValue(refName, out var resolvedRefProject) &&
                !string.Equals(resolvedRefProject, projectName, StringComparison.OrdinalIgnoreCase))
            {
                internalRefs.Add(resolvedRefProject);
            }
            else if (!refName.StartsWith("System.", StringComparison.Ordinal) &&
                     !refName.Equals("System", StringComparison.Ordinal) &&
                     !refName.Equals("mscorlib", StringComparison.Ordinal) &&
                     !refName.Equals("netstandard", StringComparison.Ordinal))
            {
                externalRefs.Add(refName);
            }
        }

        if (ctx.ProjectRefsByName is not null &&
            ctx.ProjectRefsByName.TryGetValue(projectName, out var declaredRefs))
        {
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

        internalRefs = internalRefs.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        externalRefs = externalRefs.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        ctx.CurrentProjectName = projectName;
        ctx.CurrentInternalRefs = internalRefs;

        string? csprojFilePath = null;
        var hasCsprojPath = ctx.ProjectFilePathsByName is not null &&
                            ctx.ProjectFilePathsByName.TryGetValue(projectName, out csprojFilePath);
        var relProjectPath = hasCsprojPath && csprojFilePath is not null
            ? MakeRelativePath(ctx.RootDir, csprojFilePath)
            : MakeRelativePath(ctx.RootDir, asm.FilePath);
        // Modern .NET executables are .dlls with a non-zero CorHeader entry point token!
        var hasEntryPoint = asm.PeReader.PEHeaders.IsExe ||
                            (asm.PeReader.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0) != 0;
        var outputKind = hasEntryPoint ? "ConsoleApplication" : "DynamicallyLinkedLibrary";
        var tfm = ResolveAssemblyTargetFramework(reader, asm.InferredTfm);
        CollectAssemblyCustomAttributes(reader, $"project:{projectName}", ctx);

        var emittedTypeCount = 0;
        var sourceDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (ShouldSkipType(asm, td, ctx.Options.IncludeGeneratedCode, ctx.GeneratedPathCache, ctx.RootDir))
            {
                if (!ctx.Options.IncludeGeneratedCode)
                {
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
                             !IsSystemPolyfillType(asm, td, skippedNs, skippedName, ctx.GeneratedPathCache, ctx.RootDir))
                    {
                        CollectReferencedTypesFromSkippedType(asm, th, td, ctx, ctx.GeneratedCodeReferencedTypes);
                    }
                }
                continue;
            }

            emittedTypeCount++;
            ExtractType(asm, th, td, projectName, outputKind, ctx, sourceDocuments);
        }

        ctx.ProjectInfos.Add(new ModelProjectInfo(
            Name: projectName,
            FilePath: relProjectPath,
            TargetFramework: tfm,
            ProjectReferences: internalRefs,
            PackageReferences: externalRefs,
            TypeCount: emittedTypeCount,
            DocumentCount: sourceDocuments.Count));

        var projMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.OutputKind] = outputKind,
            ["extractor"] = "IL"
        };
        if (hasCsprojPath && !string.IsNullOrWhiteSpace(csprojFilePath))
        {
            var (isReusableLib, isPackAsTool) = ReadIlPackagingMetadata(projectName, relProjectPath, outputKind, csprojFilePath, tfm);
            if (isReusableLib) projMetadata[MetadataKeys.IsReusableLibrary] = "true";
            if (isPackAsTool) projMetadata[MetadataKeys.IsPackAsTool] = "true";
        }

        ctx.Nodes.Add(new CodeNode(
            Id: $"project:{projectName}",
            Name: projectName,
            FullName: projectName,
            Kind: NodeKind.Project,
            ProjectName: projectName,
            Location: new SourceLocation(relProjectPath, 1, 1),
            Metadata: projMetadata));

        foreach (var refName in internalRefs)
        {
            AddEdge(ctx.EdgeAggregator, $"project:{projectName}", $"project:{refName}", DependencyKind.ProjectReference, null);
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
        var ownerId = ResolveKnownOrCollidingTypeId(rawOwner, ctx);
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
                RecordFormattedTypeWithGenericArgs(ownerId, sig.ReturnType, DependencyKind.TypeReference, null, ctx);
                foreach (var pt in sig.ParameterTypes)
                {
                    RecordFormattedTypeWithGenericArgs(ownerId, pt, DependencyKind.TypeReference, null, ctx);
                }
            }
            catch { }

            if (md.RelativeVirtualAddress == 0) continue;
            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                var ilRes = IlBodyAnalyzer.Analyze(body, reader, th);
                foreach (var (token, depKind) in ilRes.References)
                {
                    ResolveAndRecordIlToken(reader, ownerId, token, depKind, null, ctx);
                }
            }
            catch { }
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
            foreach (var part in EnumerateFormattedTypeAndGenericArgs(DemangleFileLocalTypeId(rawFormatted, ctx.FileLocalRawToCanonical)))
            {
                var resolved = ResolveKnownOrCollidingTypeId(part, ctx);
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
            catch { }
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
            catch { }

            if (md.RelativeVirtualAddress == 0) continue;
            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                var ilRes = IlBodyAnalyzer.Analyze(body, reader, th);
                foreach (var (token, _) in ilRes.References)
                {
                    RecordIlTokenTypeReference(reader, token, RecordTypeRef);
                }
            }
            catch { }
        }
    }

    private static void RecordIlTokenTypeReference(MetadataReader reader, EntityHandle token, Action<string?> recordTypeRef)
    {
        string? targetType = token.Kind switch
        {
            HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification =>
                MetadataNameFormatter.FormatEntityHandleType(reader, token),
            HandleKind.MemberReference =>
                MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)token).Parent),
            HandleKind.MethodDefinition =>
                MetadataNameFormatter.FormatTypeDefinition(reader, reader.GetMethodDefinition((MethodDefinitionHandle)token).GetDeclaringType()),
            HandleKind.MethodSpecification =>
                TryGetMethodSpecOwnerType(reader, (MethodSpecificationHandle)token),
            HandleKind.FieldDefinition =>
                MetadataNameFormatter.FormatTypeDefinition(reader, reader.GetFieldDefinition((FieldDefinitionHandle)token).GetDeclaringType()),
            _ => null
        };
        recordTypeRef(targetType);
    }

    private static string? TryGetMethodSpecOwnerType(MetadataReader reader, MethodSpecificationHandle msh)
    {
        var ms = reader.GetMethodSpecification(msh);
        return ms.Method.Kind switch
        {
            HandleKind.MemberReference => MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)ms.Method).Parent),
            HandleKind.MethodDefinition => MetadataNameFormatter.FormatTypeDefinition(reader, reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method).GetDeclaringType()),
            _ => null
        };
    }

    private static IEnumerable<string> EnumerateFormattedTypeAndGenericArgs(string formatted)
    {
        if (string.IsNullOrWhiteSpace(formatted)) yield break;
        yield return formatted;
        var lt = formatted.IndexOf('<');
        var gt = formatted.LastIndexOf('>');
        if (lt > 0 && gt > lt + 1)
        {
            var inner = formatted[(lt + 1)..gt];
            var start = 0;
            var depth = 0;
            for (var i = 0; i <= inner.Length; i++)
            {
                if (i < inner.Length)
                {
                    if (inner[i] == '<') depth++;
                    else if (inner[i] == '>') depth = Math.Max(0, depth - 1);
                }
                if (i == inner.Length || (inner[i] == ',' && depth == 0))
                {
                    var arg = inner[start..i].Trim();
                    if (arg.Length > 0)
                    {
                        foreach (var sub in EnumerateFormattedTypeAndGenericArgs(arg))
                        {
                            yield return sub;
                        }
                    }
                    start = i + 1;
                }
            }
        }
    }

    private static void ExtractType(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        TypeDefinition td,
        string projectName,
        string outputKind,
        ExtractionContext ctx,
        HashSet<string> sourceDocuments)
    {
        var reader = asm.Reader;
        var isSyntheticTopLevel = IsSynthesizedTopLevelProgram(reader, td);
        var fullName = GetCanonicalTypeId(asm, th, td, projectName, ctx.RootDir);
        var typeId = ctx.CollidingTypeIds.Contains(fullName) ? $"{projectName}::{fullName}" : fullName;
        var rawTypeName = reader.GetString(td.Name);
        var simpleName = TryDemangleFileLocalSegment(rawTypeName, out var demangledSimple, out _, out _)
            ? MetadataNameFormatter.GetSimpleTypeName(demangledSimple)
            : MetadataNameFormatter.GetSimpleTypeName(rawTypeName);
        var ns = isSyntheticTopLevel ? projectName : ResolveNamespace(reader, td);

        if (ctx.NamespacesSeen.Add(ns))
        {
            ctx.Nodes.Add(new CodeNode(
                Id: $"ns:{ns}",
                Name: ns.Contains('.') ? ns[(ns.LastIndexOf('.') + 1)..] : ns,
                FullName: ns,
                Kind: NodeKind.Namespace,
                ProjectName: projectName,
                Namespace: ns));
        }

        var typeKind = DetermineTypeKind(reader, td);
        var isStatic = td.Attributes.HasFlag(TypeAttributes.Abstract) && td.Attributes.HasFlag(TypeAttributes.Sealed);
        var isAbstract = !isStatic && (td.Attributes.HasFlag(TypeAttributes.Abstract) || typeKind == ModelTypeKind.Interface);
        var accessibility = MapTypeAccessibility(td.Attributes);
        var structuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(typeId);

        var stats = new TypeStatsAccumulator(typeKind == ModelTypeKind.Delegate ? 0 : td.GetFields().Count + td.GetProperties().Count + td.GetEvents().Count);
        var baseTypesList = ExtractTypeHierarchyAndAttributes(reader, td, typeId, ctx, out var typeAttrNames);
        ExtractFieldPropertyEventSignatures(reader, td, typeId, ctx);

        string? baseTypeStructuralKey = null;
        string? baseTypeFormattedId = null;
        if (!td.BaseType.IsNil)
        {
            var baseName = DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(baseName) && baseName is not ("System.Object" or "System.ValueType" or "System.Enum"))
            {
                baseTypeFormattedId = baseName;
                baseTypeStructuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(baseName);
            }
        }

        var hasOwnInstanceFields = td.GetFields().Any(fh => !reader.GetFieldDefinition(fh).Attributes.HasFlag(FieldAttributes.Static));
        var hasInstanceState = hasOwnInstanceFields || baseTypeStructuralKey is not null;

        // Collect state-machine nested type names explicitly attributed to methods ([AsyncStateMachine] / [IteratorStateMachine])
        // so overloaded async/iterator methods do not collide on bare method name.
        var stateMachineTypeByMethod = new Dictionary<MethodDefinitionHandle, string>();
        var attributedStateMachineTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            var smName = TryGetStateMachineNestedTypeName(reader, md);
            if (!string.IsNullOrEmpty(smName))
            {
                stateMachineTypeByMethod[mh] = smName;
                attributedStateMachineTypes.Add(smName);
            }
        }

        // Collect explicit interface & covariant return implementations (MethodImpl table) for accurate dead-code metadata
        var explicitImplInterfaceByBody = new Dictionary<MethodDefinitionHandle, (string DeclTypeName, EntityHandle DeclHandle)>();
        foreach (var mih in td.GetMethodImplementations())
        {
            var mi = reader.GetMethodImplementation(mih);
            if (mi.MethodBody.Kind == HandleKind.MethodDefinition)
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
                explicitImplInterfaceByBody[(MethodDefinitionHandle)mi.MethodBody] = (
                    declTypeName is not null ? DemangleFileLocalTypeId(declTypeName, ctx.FileLocalRawToCanonical) : string.Empty,
                    mi.MethodDeclaration);
            }
        }

        var implementedInterfaceIds = new List<string>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            var ifaceId = DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetInterfaceImplementation(ih).Interface), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId)) implementedInterfaceIds.Add(ifaceId);
        }

        // Pre-fold compiler-generated nested async/iterator state machines (<Method>d__N) & lambda closures (<>c*)
        var foldedHelpers = FoldCompilerGeneratedNestedTypes(
            asm, th, td, typeId, structuralKey, baseTypeStructuralKey, ctx, stats, sourceDocuments,
            attributedStateMachineTypes, out var foldedByStateMachineType);

        // Pre-fold direct compiler-generated local functions & lambdas declared on the owning type
        // (e.g. <<Main>$>g__Helper|0_0, <Method>g__Local|1_0, <Method>b__0_0) so their CC, LCOM4 refs,
        // and call edges are folded into their enclosing method before skipping them as standalone nodes.
        FoldDirectCompilerGeneratedMethods(
            asm, th, td, typeId, structuralKey, baseTypeStructuralKey, ctx, stats, sourceDocuments,
            stateMachineTypeByMethod, foldedByStateMachineType, foldedHelpers);

        // Process declared methods of this type
        var instanceMethodRefs = new List<(string Name, HashSet<string> Fields, HashSet<string> Calls)>();
        var propertyAccessorLinks = new List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)>();
        var methodAttrNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mh in td.GetMethods())
        {
            var md = reader.GetMethodDefinition(mh);
            stateMachineTypeByMethod.TryGetValue(mh, out var ownStateMachineType);
            var hasExplicitImpl = explicitImplInterfaceByBody.TryGetValue(mh, out var explicitImplInfo);
            ProcessMethod(
                asm, th, md, mh, typeId, simpleName, projectName, ns, outputKind, typeKind,
                isStatic, structuralKey, baseTypeStructuralKey, baseTypeFormattedId, implementedInterfaceIds,
                hasExplicitImpl ? explicitImplInfo.DeclTypeName : null,
                hasExplicitImpl ? explicitImplInfo.DeclHandle : default,
                ownStateMachineType, foldedByStateMachineType,
                ctx, stats, sourceDocuments, foldedHelpers,
                instanceMethodRefs, propertyAccessorLinks, methodAttrNames);
        }

        var hasObservedInstanceState = hasOwnInstanceFields ||
            (hasInstanceState && (instanceMethodRefs.Any(m => m.Fields.Count > 0) ||
                                  propertyAccessorLinks.Any(p => p.Fields.Count > 0)));
        var lcom4 = typeKind is ModelTypeKind.Interface or ModelTypeKind.Enum or ModelTypeKind.Delegate || isStatic
            ? 0
            : ComputeIlLcom4(instanceMethodRefs, propertyAccessorLinks, hasObservedInstanceState);

        var isDataType = typeKind == ModelTypeKind.Record ||
                         (!isStatic && !isAbstract && typeKind is ModelTypeKind.Class or ModelTypeKind.Struct &&
                          instanceMethodRefs.Count == 0 && (td.GetFields().Count > 0 || td.GetProperties().Count > 0));

        var lineCount = stats.ComputeLineCount();
        var typeMetadata = BuildTypeMetadata(
            outputKind, typeKind, isAbstract, isStatic, stats,
            typeAttrNames, baseTypesList, methodAttrNames, isSyntheticTopLevel, isDataType);

        var containingTypeId = td.IsNested
            ? ctx.EnclosingTypeByTypeId.GetValueOrDefault(typeId)
              ?? GetCanonicalTypeId(asm, td.GetDeclaringType(), reader.GetTypeDefinition(td.GetDeclaringType()), projectName, ctx.RootDir)
            : null;

        ctx.Nodes.Add(new CodeNode(
            Id: typeId,
            Name: simpleName,
            FullName: fullName,
            Kind: NodeKind.Type,
            ProjectName: projectName,
            Namespace: ns,
            TypeKind: typeKind,
            Accessibility: accessibility,
            IsAbstract: isAbstract,
            IsStatic: isStatic,
            Location: stats.PrimaryLocation,
            LineCount: lineCount,
            CyclomaticComplexity: stats.TotalCc,
            ConstructorParameterCount: stats.MaxCtorParams,
            MemberCount: stats.MemberCount,
            Metadata: typeMetadata,
            Lcom4: lcom4,
            ContainingTypeId: containingTypeId));
    }

    private static string? TryGetStateMachineNestedTypeName(MetadataReader reader, MethodDefinition md)
    {
        foreach (var ah in md.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(ah);
            if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent);
            if (!parent.EndsWith("AsyncStateMachineAttribute", StringComparison.Ordinal) &&
                !parent.EndsWith("IteratorStateMachineAttribute", StringComparison.Ordinal) &&
                !parent.EndsWith("AsyncIteratorStateMachineAttribute", StringComparison.Ordinal))
            {
                continue;
            }
            try
            {
                var blob = reader.GetBlobReader(attr.Value);
                if (blob.ReadUInt16() != 1) continue;
                var typeName = blob.ReadSerializedString();
                if (string.IsNullOrWhiteSpace(typeName)) continue;
                var comma = typeName.IndexOf(',');
                if (comma > 0) typeName = typeName[..comma];
                var bracket = typeName.IndexOf('[');
                if (bracket > 0) typeName = typeName[..bracket];
                var plus = typeName.LastIndexOf('+');
                return plus >= 0 ? typeName[(plus + 1)..] : typeName;
            }
            catch { }
        }
        return null;
    }

    private static void FoldDirectCompilerGeneratedMethods(
        LoadedAssembly asm,
        TypeDefinitionHandle ownerHandle,
        TypeDefinition ownerTd,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        Dictionary<MethodDefinitionHandle, string> stateMachineTypeByMethod,
        Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
        Dictionary<string, FoldedMethodContribution> foldedHelpers)
    {
        if (ctx.Options.IncludeGeneratedCode)
        {
            return;
        }

        foreach (var mh in ownerTd.GetMethods())
        {
            var md = asm.Reader.GetMethodDefinition(mh);
            var mName = asm.Reader.GetString(md.Name);
            if (mName == "<Main>$" || !HasCompilerGeneratedAttribute(asm.Reader, md.GetCustomAttributes()))
            {
                continue;
            }

            // Only fold compiler-generated local functions / lambdas (names like "<Origin>g__Local|0_0", "<<Main>$>g__Foo|0_0", "<Origin>b__0_0")
            var originName = TryExtractOriginMethodName(mName);
            if (string.IsNullOrEmpty(originName))
            {
                continue;
            }

            var rawDocPath = TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
            if (IsGeneratedPdbDocumentPath(rawDocPath, ctx.RootDir, ctx.GeneratedPathCache))
            {
                continue;
            }

            var (loc, lines) = TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
            if (loc is not null)
            {
                sourceDocuments.Add(loc.FilePath);
                stats.RecordLocation(loc, lines);
            }

            if (!foldedHelpers.TryGetValue(originName, out var contrib))
            {
                contrib = new FoldedMethodContribution();
                foldedHelpers[originName] = contrib;
            }

            if (loc is not null)
            {
                contrib.Locations.Add((loc, lines));
            }

            // If this local function itself is async/iterator, fold its state machine into the outer origin method
            if (stateMachineTypeByMethod.TryGetValue(mh, out var ownSmType) &&
                foldedByStateMachineType.TryGetValue(ownSmType, out var smContrib))
            {
                contrib.ExtraComplexity += smContrib.ExtraComplexity;
                contrib.Locations.AddRange(smContrib.Locations);
                contrib.IlReferences.AddRange(smContrib.IlReferences);
                contrib.LocalFields.UnionWith(smContrib.LocalFields);
                contrib.LocalMethods.UnionWith(smContrib.LocalMethods);
            }

            if (md.RelativeVirtualAddress == 0)
            {
                continue;
            }

            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                var ilResult = IlBodyAnalyzer.Analyze(body, asm.Reader, ownerHandle, ownerStructuralKey, isStateMachine: false, baseTypeStructuralKey);
                foreach (var (token, depKind) in ilResult.References)
                {
                    ResolveAndRecordIlToken(asm.Reader, ownerTypeId, token, depKind, loc ?? stats.PrimaryLocation, ctx);
                }

                contrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
                contrib.IlReferences.AddRange(ilResult.References);
                contrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
                contrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
            }
            catch
            {
                // Skip unreadable IL body
            }
        }
    }

    /// <summary>
    /// Walks compiler-generated nested state machines (&lt;Method&gt;d__N) and lambda/closure classes (&lt;&gt;c*),
    /// folding their IL dependencies, cyclomatic complexity, field/method accesses, and PDB locations
    /// back into the declaring type and originating methods.
    /// </summary>
    private static Dictionary<string, FoldedMethodContribution> FoldCompilerGeneratedNestedTypes(
        LoadedAssembly asm,
        TypeDefinitionHandle ownerHandle,
        TypeDefinition ownerTd,
        string ownerTypeId,
        string ownerStructuralKey,
        string? baseTypeStructuralKey,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        HashSet<string> attributedStateMachineTypes,
        out Dictionary<string, FoldedMethodContribution> byStateMachineType)
    {
        var byOriginMethod = new Dictionary<string, FoldedMethodContribution>(StringComparer.Ordinal);
        byStateMachineType = new Dictionary<string, FoldedMethodContribution>(StringComparer.Ordinal);
        var queue = new Queue<TypeDefinitionHandle>();

        foreach (var nestedHandle in ownerTd.GetNestedTypes())
        {
            var nestedTd = asm.Reader.GetTypeDefinition(nestedHandle);
            if (IsCompilerGeneratedHelperType(asm.Reader, nestedTd))
            {
                queue.Enqueue(nestedHandle);
            }
        }

        while (queue.Count > 0)
        {
            var helperHandle = queue.Dequeue();
            var helperTd = asm.Reader.GetTypeDefinition(helperHandle);
            var helperName = asm.Reader.GetString(helperTd.Name);
            var isAttributedStateMachine = attributedStateMachineTypes.Contains(helperName);
            var isStateMachineType = isAttributedStateMachine || helperName.Contains(">d__", StringComparison.Ordinal);
            var originMethodName = TryExtractOriginMethodName(helperName);

            foreach (var deeper in helperTd.GetNestedTypes())
            {
                var deeperTd = asm.Reader.GetTypeDefinition(deeper);
                if (IsCompilerGeneratedHelperType(asm.Reader, deeperTd))
                {
                    queue.Enqueue(deeper);
                }
            }

            foreach (var mh in helperTd.GetMethods())
            {
                var md = asm.Reader.GetMethodDefinition(mh);
                var mName = asm.Reader.GetString(md.Name);
                if (mName is ".ctor" or ".cctor" or "SetStateMachine")
                {
                    continue;
                }

                // On async/iterator/async-iterator state machines, only MoveNext contains the user's method body;
                // compiler-synthesized plumbing (MoveNextAsync, DisposeAsync, GetAsyncEnumerator, IValueTaskSource.*, etc.)
                // would otherwise severely inflate cyclomatic complexity.
                var isMoveNext = mName == "MoveNext" || mName.EndsWith(".MoveNext", StringComparison.Ordinal);
                if (isStateMachineType && !isMoveNext)
                {
                    continue;
                }

                var rawDocPath = TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
                var isGeneratedHelperDoc = !ctx.Options.IncludeGeneratedCode &&
                    IsGeneratedPdbDocumentPath(rawDocPath, ctx.RootDir, ctx.GeneratedPathCache);
                if (isGeneratedHelperDoc)
                {
                    continue;
                }

                var effectiveOrigin = originMethodName ?? TryExtractOriginMethodName(mName);
                var (loc, lines) = TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
                if (loc is not null)
                {
                    sourceDocuments.Add(loc.FilePath);
                    stats.RecordLocation(loc, lines);
                }

                if (md.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                try
                {
                    var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                    var isStateMachine = isStateMachineType && isMoveNext;
                    var ilResult = IlBodyAnalyzer.Analyze(body, asm.Reader, ownerHandle, ownerStructuralKey, isStateMachine, baseTypeStructuralKey);

                    foreach (var (token, depKind) in ilResult.References)
                    {
                        ResolveAndRecordIlToken(asm.Reader, ownerTypeId, token, depKind, loc ?? stats.PrimaryLocation, ctx);
                    }

                    if (isAttributedStateMachine)
                    {
                        if (!byStateMachineType.TryGetValue(helperName, out var smContrib))
                        {
                            smContrib = new FoldedMethodContribution();
                            byStateMachineType[helperName] = smContrib;
                        }
                        smContrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
                        smContrib.Locations.Add((loc, lines));
                        smContrib.IlReferences.AddRange(ilResult.References);
                        smContrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
                        smContrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
                    }
                    else if (!string.IsNullOrEmpty(effectiveOrigin))
                    {
                        if (!byOriginMethod.TryGetValue(effectiveOrigin, out var contrib))
                        {
                            contrib = new FoldedMethodContribution();
                            byOriginMethod[effectiveOrigin] = contrib;
                        }
                        contrib.ExtraComplexity += Math.Max(0, ilResult.CyclomaticComplexity - 1);
                        contrib.Locations.Add((loc, lines));
                        contrib.IlReferences.AddRange(ilResult.References);
                        contrib.LocalFields.UnionWith(ilResult.AccessedLocalFields);
                        contrib.LocalMethods.UnionWith(ilResult.CalledLocalMethods);
                    }
                    else
                    {
                        // Unattributed lambda (e.g. static <>c): fold extra CC into type total
                        var extra = Math.Max(0, ilResult.CyclomaticComplexity - 1);
                        stats.TotalCc += extra;
                        if (ilResult.CyclomaticComplexity > stats.MaxMethodCc)
                        {
                            stats.MaxMethodCc = ilResult.CyclomaticComplexity;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable IL body
                }
            }
        }

        return byOriginMethod;
    }

    private static void ProcessMethod(
        LoadedAssembly asm,
        TypeDefinitionHandle th,
        MethodDefinition md,
        MethodDefinitionHandle mh,
        string typeId,
        string simpleName,
        string projectName,
        string ns,
        string outputKind,
        ModelTypeKind typeKind,
        bool isStaticType,
        string structuralKey,
        string? baseTypeStructuralKey,
        string? baseTypeFormattedId,
        List<string> implementedInterfaceIds,
        string? explicitImplInterface,
        EntityHandle explicitImplDeclHandle,
        string? ownStateMachineType,
        Dictionary<string, FoldedMethodContribution> foldedByStateMachineType,
        ExtractionContext ctx,
        TypeStatsAccumulator stats,
        HashSet<string> sourceDocuments,
        Dictionary<string, FoldedMethodContribution> foldedHelpers,
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> instanceMethodRefs,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks,
        HashSet<string> methodAttrNames)
    {
        var reader = asm.Reader;
        var mName = reader.GetString(md.Name);
        var isCtor = mName == ".ctor";
        var isCctor = mName == ".cctor";
        var isRecordBoilerplate = typeKind == ModelTypeKind.Record && RecordBoilerplateMethods.Contains(mName);
        var isCompilerGeneratedMethod = HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes());

        var rawMethodDoc = TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
        var isGeneratedPdbMethod = !ctx.Options.IncludeGeneratedCode &&
            IsGeneratedPdbDocumentPath(rawMethodDoc, ctx.RootDir, ctx.GeneratedPathCache);

        var isDelegate = typeKind == ModelTypeKind.Delegate;
        if (!isDelegate && !isGeneratedPdbMethod &&
            !mName.StartsWith("get_", StringComparison.Ordinal) &&
            !mName.StartsWith("set_", StringComparison.Ordinal))
        {
            stats.MemberCount++;
        }

        if (mName is "Main" or "<Main>$" && md.Attributes.HasFlag(MethodAttributes.Static))
        {
            stats.HasEntryPoint = true;
        }

        // Resolve PDB source location BEFORE recording signature/IL edges so locations are accurate!
        var (methodLoc, methodLines) = TryGetMethodSourceLocation(asm.PdbReader, mh, ctx.RootDir);
        FoldedMethodContribution? stateMachineFolded = null;
        if (ownStateMachineType is not null)
        {
            foldedByStateMachineType.TryGetValue(ownStateMachineType, out stateMachineFolded);
        }
        foldedHelpers.TryGetValue(mName, out var nameFolded);

        if (methodLoc is null && stateMachineFolded is not null)
        {
            var firstFolded = stateMachineFolded.Locations.FirstOrDefault(x => x.Loc is not null);
            methodLoc = firstFolded.Loc;
            methodLines = firstFolded.Lines;
        }
        if (methodLoc is null && nameFolded is not null)
        {
            var firstFolded = nameFolded.Locations.FirstOrDefault(x => x.Loc is not null);
            methodLoc = firstFolded.Loc;
            methodLines = firstFolded.Lines;
        }

        if (methodLoc is not null && !isGeneratedPdbMethod)
        {
            sourceDocuments.Add(methodLoc.FilePath);
            stats.RecordLocation(methodLoc, methodLines);
        }

        var edgeLoc = methodLoc ?? stats.PrimaryLocation;
        var skipSyntheticExternalDependencies = !ctx.Options.IncludeGeneratedCode &&
            (isRecordBoilerplate || isCompilerGeneratedMethod);
        var mAttrs = skipSyntheticExternalDependencies
            ? []
            : CollectCustomAttributes(reader, md.GetCustomAttributes(), typeId, ctx);
        foreach (var a in mAttrs) methodAttrNames.Add(a);

        if (!skipSyntheticExternalDependencies)
        {
            // Also scan custom attributes on return value (SequenceNumber == 0) and method parameters
            foreach (var ph in md.GetParameters())
            {
                var param = reader.GetParameter(ph);
                CollectCustomAttributes(reader, param.GetCustomAttributes(), typeId, ctx);
            }

            foreach (var gph in md.GetGenericParameters())
            {
                var genericParameter = reader.GetGenericParameter(gph);
                CollectCustomAttributes(reader, genericParameter.GetCustomAttributes(), typeId, ctx);
                foreach (var constraintHandle in genericParameter.GetConstraints())
                {
                    var constraint = reader.GetGenericParameterConstraint(constraintHandle);
                    var constraintId = DemangleFileLocalTypeId(
                        MetadataNameFormatter.FormatEntityHandleType(reader, constraint.Type),
                        ctx.FileLocalRawToCanonical);
                    if (!string.IsNullOrEmpty(constraintId) &&
                        constraintId is not ("System.Object" or "System.ValueType" or "System.Enum"))
                    {
                        RecordFormattedTypeWithGenericArgs(typeId, constraintId, DependencyKind.TypeReference, edgeLoc, ctx);
                    }
                }
            }
        }

        // Decode method signature WITHOUT emitting bogus Parameter edges for the return type!
        MethodSignature<string>? decodedSig = null;
        try
        {
            decodedSig = md.DecodeSignature(new SignatureTypeProvider(), null);
            if (!isGeneratedPdbMethod && !skipSyntheticExternalDependencies)
            {
                if (!string.IsNullOrEmpty(decodedSig.Value.ReturnType) && decodedSig.Value.ReturnType != "void")
                {
                    RecordFormattedTypeWithGenericArgs(typeId, decodedSig.Value.ReturnType, DependencyKind.ReturnType, edgeLoc, ctx);
                }

                foreach (var pType in decodedSig.Value.ParameterTypes)
                {
                    RecordFormattedTypeWithGenericArgs(typeId, pType, DependencyKind.Parameter, edgeLoc, ctx);
                }
            }

            if (isCtor && !isDelegate && !isGeneratedPdbMethod)
            {
                var pCount = decodedSig.Value.ParameterTypes.Length;
                if (pCount > stats.MaxCtorParams) stats.MaxCtorParams = pCount;
                var isPub = (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public;
                if (isPub && pCount > stats.BestCtorParamCount)
                {
                    stats.BestCtorParamCount = pCount;
                    stats.BestCtorParams = string.Join(";", decodedSig.Value.ParameterTypes);
                }
            }
        }
        catch
        {
            // Ignore malformed generic signature edge cases
        }

        // IL body decoding + folded state machine / closure contribution
        var methodCc = md.RelativeVirtualAddress != 0 ? 1 : 0;
        IlMethodAnalysisResult? ilResult = null;
        var ilByteLength = 0;
        if (md.RelativeVirtualAddress != 0)
        {
            try
            {
                var body = asm.PeReader.GetMethodBody(md.RelativeVirtualAddress);
                ilByteLength = body.GetILReader().Length;
                ilResult = IlBodyAnalyzer.Analyze(body, reader, th, structuralKey, isStateMachine: false, baseTypeStructuralKey: baseTypeStructuralKey);
                methodCc = ilResult.CyclomaticComplexity;

                if (!isGeneratedPdbMethod)
                {
                    if (!skipSyntheticExternalDependencies)
                    {
                        foreach (var (token, depKind) in ilResult.References)
                        {
                            ResolveAndRecordIlToken(reader, typeId, token, depKind, edgeLoc, ctx);
                        }
                    }
                }
                else
                {
                    void RecordGenRef(string? rawFormatted)
                    {
                        if (string.IsNullOrWhiteSpace(rawFormatted)) return;
                        foreach (var part in EnumerateFormattedTypeAndGenericArgs(DemangleFileLocalTypeId(rawFormatted, ctx.FileLocalRawToCanonical)))
                        {
                            var resolved = ResolveKnownOrCollidingTypeId(part, ctx);
                            if (ctx.KnownTypeIds.Contains(resolved) && !string.Equals(resolved, typeId, StringComparison.Ordinal))
                            {
                                ctx.GeneratedCodeReferencedTypes.Add(resolved);
                            }
                        }
                    }

                    if (decodedSig.HasValue)
                    {
                        RecordGenRef(decodedSig.Value.ReturnType);
                        foreach (var pt in decodedSig.Value.ParameterTypes) RecordGenRef(pt);
                    }
                    foreach (var (token, _) in ilResult.References)
                    {
                        RecordIlTokenTypeReference(reader, token, RecordGenRef);
                    }
                }
            }
            catch
            {
                // Skip unreadable IL body
            }
        }

        var localFields = new HashSet<string>(ilResult?.AccessedLocalFields ?? [], StringComparer.Ordinal);
        var localCalls = new HashSet<string>(ilResult?.CalledLocalMethods ?? [], StringComparer.Ordinal);
        if (stateMachineFolded is not null)
        {
            methodCc += stateMachineFolded.ExtraComplexity;
            localFields.UnionWith(stateMachineFolded.LocalFields);
            localCalls.UnionWith(stateMachineFolded.LocalMethods);
        }
        if (nameFolded is not null)
        {
            methodCc += nameFolded.ExtraComplexity;
            localFields.UnionWith(nameFolded.LocalFields);
            localCalls.UnionWith(nameFolded.LocalMethods);
        }

        var ctorParamCount = isCtor ? (decodedSig?.ParameterTypes.Length ?? 0) : 0;
        var isCompilerSynthesizedCtor = isCtor && ctorParamCount == 0 && methodLoc is null &&
            ilByteLength is > 0 and <= 8 && localFields.Count == 0 && localCalls.Count == 0;
        var skipSynthesizedMetricsAndNode = !ctx.Options.IncludeGeneratedCode &&
            (isGeneratedPdbMethod || isRecordBoilerplate || isCompilerGeneratedMethod || isCompilerSynthesizedCtor);

        if (!isDelegate && !skipSynthesizedMetricsAndNode)
        {
            stats.TotalCc += methodCc;
            if (methodCc > stats.MaxMethodCc) stats.MaxMethodCc = methodCc;
        }

        if (!skipSynthesizedMetricsAndNode && !isStaticType && !isCtor && !isCctor && !isRecordBoilerplate &&
            typeKind is not (ModelTypeKind.Interface or ModelTypeKind.Enum or ModelTypeKind.Delegate) &&
            !md.Attributes.HasFlag(MethodAttributes.Static) &&
            !md.Attributes.HasFlag(MethodAttributes.Abstract))
        {
            if (!md.Attributes.HasFlag(MethodAttributes.SpecialName))
            {
                var lcomMethodKey = decodedSig.HasValue
                    ? $"{mName}({string.Join(",", decodedSig.Value.ParameterTypes)})"
                    : mName;
                instanceMethodRefs.Add((lcomMethodKey, localFields, localCalls));
            }
            else if ((mName.StartsWith("get_", StringComparison.Ordinal) || mName.StartsWith("set_", StringComparison.Ordinal)) &&
                     (localFields.Count > 0 || localCalls.Count > 0))
            {
                propertyAccessorLinks.Add(($"prop:{mName[4..]}", localFields, localCalls));
            }
        }

        var allMethodRefs = new List<(EntityHandle Token, DependencyKind Kind)>();
        if (ctx.Options.IncludeMethods && !skipSynthesizedMetricsAndNode)
        {
            if (ilResult is not null) allMethodRefs.AddRange(ilResult.References);
            if (stateMachineFolded is not null) allMethodRefs.AddRange(stateMachineFolded.IlReferences);
            if (nameFolded is not null) allMethodRefs.AddRange(nameFolded.IlReferences);
        }

        // Emit Method node & method-level call graph edges when IncludeMethods is enabled
        if (ctx.Options.IncludeMethods && IsTrackableMethod(reader, md, isDelegate) && !skipSynthesizedMetricsAndNode)
        {
            var methodId = FormatMethodDefinitionId(reader, typeId, md, out _, out _, out _, reader.GetTypeDefinition(th));
            var isDelegateInvoke = isDelegate && mName == "Invoke";
            var hasBaseMethodImpl = !explicitImplDeclHandle.IsNil && !string.IsNullOrEmpty(explicitImplInterface) &&
                                    baseTypeFormattedId is not null &&
                                    string.Equals(MetadataNameFormatter.ComputeGenericStructuralKey(explicitImplInterface), baseTypeStructuralKey, StringComparison.Ordinal);
            var isOverride = !isCtor && !isCctor && !isDelegateInvoke &&
                             typeKind != ModelTypeKind.Interface &&
                             ((md.Attributes.HasFlag(MethodAttributes.Virtual) && !md.Attributes.HasFlag(MethodAttributes.NewSlot)) ||
                              hasBaseMethodImpl);
            var isExplicitInterfaceImpl = (!hasBaseMethodImpl && explicitImplInterface is not null) || mName.Contains('.');
            var methodGenCount = md.GetGenericParameters().Count;
            var methodParamCount = decodedSig?.ParameterTypes.Length ?? 0;

            bool IsKnownSolutionType(string rawOrFormattedId)
            {
                var resolved = ResolveKnownOrCollidingTypeId(rawOrFormattedId, ctx);
                return ctx.KnownTypeIds.Contains(resolved) ||
                       ctx.OpenGenericIndex.ContainsKey(MetadataNameFormatter.ComputeGenericStructuralKey(resolved));
            }

            string ResolveTypeForMethodLookup(string rawOrFormattedId)
            {
                var resolved = ResolveKnownOrCollidingTypeId(rawOrFormattedId, ctx);
                if (ctx.KnownTypeIds.Contains(resolved)) return resolved;
                var key = MetadataNameFormatter.ComputeGenericStructuralKey(resolved);
                return ctx.OpenGenericIndex.TryGetValue(key, out var openId) ? openId : resolved;
            }

            var hasExternalInterfaces = implementedInterfaceIds.Any(iid => !IsKnownSolutionType(iid));
            var matchesInSolutionInterface = !isExplicitInterfaceImpl && !isCtor && !isCctor && !isDelegateInvoke &&
                                             typeKind != ModelTypeKind.Interface &&
                                             implementedInterfaceIds.Count > 0 &&
                                             md.Attributes.HasFlag(MethodAttributes.Virtual) &&
                                             (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                                             implementedInterfaceIds.Any(iid =>
                                                 IsKnownSolutionType(iid) &&
                                                 ctx.MethodIdsBySimpleKey.ContainsKey((ResolveTypeForMethodLookup(iid), mName, methodGenCount, methodParamCount)));

            var isImplicitInterfaceImpl = !isExplicitInterfaceImpl && !isCtor && !isCctor && !isDelegateInvoke &&
                                          typeKind != ModelTypeKind.Interface &&
                                          implementedInterfaceIds.Count > 0 &&
                                          md.Attributes.HasFlag(MethodAttributes.Virtual) &&
                                          md.Attributes.HasFlag(MethodAttributes.NewSlot) &&
                                          (md.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                                          (matchesInSolutionInterface ||
                                           (hasExternalInterfaces && (md.Attributes.HasFlag(MethodAttributes.Final) ||
                                            mName is "Dispose" or "DisposeAsync" or "GetEnumerator" or "MoveNext" or "Reset" or "CompareTo" or "Equals" or "Clone")));

            var mMeta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MetadataKeys.ContainingType] = typeId,
                [MetadataKeys.MethodKind] = isCctor ? "StaticConstructor" : isCtor ? "Constructor" : "Ordinary",
                [MetadataKeys.OutputKind] = outputKind
            };
            if (isDelegateInvoke) mMeta["isDelegateInvoke"] = "true";
            if (mAttrs.Count > 0) mMeta[MetadataKeys.Attributes] = string.Join(",", mAttrs);
            if (mName is "Main" or "<Main>$" && md.Attributes.HasFlag(MethodAttributes.Static)) mMeta[MetadataKeys.IsEntryPointMain] = "true";
            if (isCtor && ctorParamCount == 0 && ilByteLength is > 0 and <= 8 && localFields.Count == 0 && localCalls.Count == 0)
            {
                mMeta["isEmptyConstructor"] = "true";
            }

            string? resolvedBaseOverrideMethodId = null;
            if (isOverride)
            {
                mMeta[MetadataKeys.IsOverride] = "true";
                var isObjectVirtual = (mName == "ToString" && methodParamCount == 0) ||
                                      (mName == "GetHashCode" && methodParamCount == 0) ||
                                      (mName == "Equals" && methodParamCount == 1) ||
                                      (mName == "Finalize" && methodParamCount == 0);
                var isBaseInSolution = baseTypeFormattedId is not null && IsKnownSolutionType(baseTypeFormattedId);
                if (isBaseInSolution && baseTypeFormattedId is not null)
                {
                    var baseLookupId = ResolveTypeForMethodLookup(baseTypeFormattedId);
                    ctx.MethodIdsBySimpleKey.TryGetValue((baseLookupId, mName, methodGenCount, methodParamCount), out resolvedBaseOverrideMethodId);
                }
                mMeta[MetadataKeys.ImplementsExternalContract] = (isObjectVirtual || !isBaseInSolution) ? "true" : "false";
            }

            if (isExplicitInterfaceImpl || isImplicitInterfaceImpl)
            {
                mMeta[MetadataKeys.ImplementsInterface] = "true";
                bool isExternalContract;
                if (isExplicitInterfaceImpl && !string.IsNullOrEmpty(explicitImplInterface))
                {
                    isExternalContract = !IsKnownSolutionType(explicitImplInterface);
                }
                else
                {
                    isExternalContract = !matchesInSolutionInterface && hasExternalInterfaces;
                }
                if (isExternalContract || !mMeta.ContainsKey(MetadataKeys.ImplementsExternalContract))
                {
                    mMeta[MetadataKeys.ImplementsExternalContract] = isExternalContract ? "true" : "false";
                }
            }

            ctx.Nodes.Add(new CodeNode(
                Id: methodId,
                Name: isCctor ? ".cctor" : isCtor ? simpleName : mName,
                FullName: methodId,
                Kind: NodeKind.Method,
                ProjectName: projectName,
                Namespace: ns,
                Accessibility: MapMethodAccessibility(md.Attributes),
                IsAbstract: md.Attributes.HasFlag(MethodAttributes.Abstract),
                IsStatic: md.Attributes.HasFlag(MethodAttributes.Static),
                Location: edgeLoc,
                LineCount: Math.Max(1, methodLines),
                CyclomaticComplexity: methodCc,
                ConstructorParameterCount: isCtor ? (decodedSig?.ParameterTypes.Length ?? 0) : 0,
                Metadata: mMeta,
                ContainingTypeId: typeId));

            // Emit explicit Inherits edge for MethodImpl covariant return overrides or normal in-solution overrides
            if (!explicitImplDeclHandle.IsNil && hasBaseMethodImpl)
            {
                var baseMethodId = TryResolveTokenToKnownMethodId(reader, explicitImplDeclHandle, ctx);
                if (baseMethodId is not null && !string.Equals(methodId, baseMethodId, StringComparison.Ordinal))
                {
                    AddEdge(ctx.EdgeAggregator, methodId, baseMethodId, DependencyKind.Inherits, edgeLoc);
                }
            }
            else if (resolvedBaseOverrideMethodId is not null && !string.Equals(methodId, resolvedBaseOverrideMethodId, StringComparison.Ordinal))
            {
                AddEdge(ctx.EdgeAggregator, methodId, resolvedBaseOverrideMethodId, DependencyKind.Inherits, edgeLoc);
            }

            foreach (var (token, depKind) in allMethodRefs)
            {
                if (depKind is DependencyKind.MethodCall or DependencyKind.ObjectCreation)
                {
                    var targetMethodId = TryResolveTokenToKnownMethodId(reader, token, ctx);
                    if (targetMethodId is not null && !string.Equals(methodId, targetMethodId, StringComparison.Ordinal))
                    {
                        AddEdge(ctx.EdgeAggregator, methodId, targetMethodId, depKind, edgeLoc);
                    }
                }
            }
        }
        else if (ctx.Options.IncludeMethods && !skipSynthesizedMetricsAndNode && allMethodRefs.Count > 0)
        {
            // Non-trackable property/indexer/event accessors (get_*, set_*, add_*, remove_*) are not emitted as Method nodes,
            // so record their outgoing method/ctor calls in CalledFromMemberBodyByTarget to match Roslyn dead-code reachability.
            foreach (var (token, depKind) in allMethodRefs)
            {
                if (depKind is DependencyKind.MethodCall or DependencyKind.ObjectCreation)
                {
                    var targetMethodId = TryResolveTokenToKnownMethodId(reader, token, ctx);
                    if (targetMethodId is not null)
                    {
                        if (!ctx.CalledFromMemberBodyByTarget.TryGetValue(targetMethodId, out var callers))
                        {
                            callers = new HashSet<string>(StringComparer.Ordinal);
                            ctx.CalledFromMemberBodyByTarget[targetMethodId] = callers;
                        }
                        callers.Add(typeId);
                    }
                }
            }
        }
    }

    private static List<string> ExtractTypeHierarchyAndAttributes(
        MetadataReader reader,
        TypeDefinition td,
        string typeId,
        ExtractionContext ctx,
        out List<string> typeAttrNames)
    {
        var baseTypesList = new List<string>();
        string? baseStructuralKey = null;
        if (!td.BaseType.IsNil)
        {
            var baseId = DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(baseId) && baseId is not ("System.Object" or "System.ValueType" or "System.Enum"))
            {
                baseTypesList.Add(baseId);
                baseStructuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(baseId);
                RecordFormattedTypeWithGenericArgs(typeId, baseId, DependencyKind.Inherits, null, ctx);
            }
        }

        var rawInterfaces = new List<(string Id, string StructuralKey)>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            var ifaceHandle = reader.GetInterfaceImplementation(ih).Interface;
            var ifaceId = DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, ifaceHandle), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId))
            {
                baseTypesList.Add(ifaceId);
                rawInterfaces.Add((ifaceId, MetadataNameFormatter.ComputeGenericStructuralKey(ifaceId)));
            }
        }

        // CLR InterfaceImpl flattens all transitive interfaces; subtract interfaces inherited from BaseType
        // or transitively implied by another implemented interface to match C#/Roslyn direct Implements edges.
        var inheritedOrTransitive = new HashSet<string>(StringComparer.Ordinal);
        if (baseStructuralKey is not null && ctx.InterfacesByTypeKey.TryGetValue(baseStructuralKey, out var baseIfaces))
        {
            inheritedOrTransitive.UnionWith(baseIfaces);
        }
        foreach (var (_, ifaceKey) in rawInterfaces)
        {
            if (ctx.InterfacesByTypeKey.TryGetValue(ifaceKey, out var superIfaces))
            {
                foreach (var sup in superIfaces)
                {
                    if (!string.Equals(sup, ifaceKey, StringComparison.Ordinal))
                    {
                        inheritedOrTransitive.Add(sup);
                    }
                }
            }
        }

        foreach (var (ifaceId, ifaceKey) in rawInterfaces)
        {
            if (!inheritedOrTransitive.Contains(ifaceKey))
            {
                RecordFormattedTypeWithGenericArgs(typeId, ifaceId, DependencyKind.Implements, null, ctx);
            }
        }

        // Generic type parameter constraints (e.g. `where T : class, IAggregateRoot`)
        foreach (var gph in td.GetGenericParameters())
        {
            var gp = reader.GetGenericParameter(gph);
            foreach (var ch in gp.GetConstraints())
            {
                var constraint = reader.GetGenericParameterConstraint(ch);
                var constraintId = DemangleFileLocalTypeId(
                    MetadataNameFormatter.FormatEntityHandleType(reader, constraint.Type),
                    ctx.FileLocalRawToCanonical);
                if (!string.IsNullOrEmpty(constraintId) &&
                    constraintId is not ("System.Object" or "System.ValueType" or "System.Enum"))
                {
                    RecordFormattedTypeWithGenericArgs(typeId, constraintId, DependencyKind.TypeReference, null, ctx);
                }
            }
        }

        typeAttrNames = CollectCustomAttributes(reader, td.GetCustomAttributes(), typeId, ctx);
        return baseTypesList;
    }

    private static void ExtractFieldPropertyEventSignatures(
        MetadataReader reader,
        TypeDefinition td,
        string typeId,
        ExtractionContext ctx)
    {
        foreach (var fh in td.GetFields())
        {
            var field = reader.GetFieldDefinition(fh);
            if (reader.GetString(field.Name).StartsWith('<')) continue;
            CollectCustomAttributes(reader, field.GetCustomAttributes(), typeId, ctx);
            try
            {
                var fieldType = field.DecodeSignature(new SignatureTypeProvider(), null);
                RecordFormattedTypeWithGenericArgs(typeId, fieldType, DependencyKind.FieldOrProperty, null, ctx);
            }
            catch { }
        }

        foreach (var ph in td.GetProperties())
        {
            var prop = reader.GetPropertyDefinition(ph);
            CollectCustomAttributes(reader, prop.GetCustomAttributes(), typeId, ctx);
            try
            {
                var propType = prop.DecodeSignature(new SignatureTypeProvider(), null).ReturnType;
                RecordFormattedTypeWithGenericArgs(typeId, propType, DependencyKind.FieldOrProperty, null, ctx);
            }
            catch { }
        }

        foreach (var eh in td.GetEvents())
        {
            var ev = reader.GetEventDefinition(eh);
            CollectCustomAttributes(reader, ev.GetCustomAttributes(), typeId, ctx);
            if (!ev.Type.IsNil)
            {
                var evType = MetadataNameFormatter.FormatEntityHandleType(reader, ev.Type);
                RecordFormattedTypeWithGenericArgs(typeId, evType, DependencyKind.FieldOrProperty, null, ctx);
            }
        }
    }

    private static Dictionary<string, string> BuildTypeMetadata(
        string outputKind,
        ModelTypeKind typeKind,
        bool isAbstract,
        bool isStatic,
        TypeStatsAccumulator stats,
        List<string> typeAttrNames,
        List<string> baseTypesList,
        HashSet<string> methodAttrNames,
        bool isSyntheticTopLevel = false,
        bool isDataType = false)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.MaxMethodComplexity] = stats.MaxMethodCc.ToString(),
            [MetadataKeys.OutputKind] = outputKind,
            ["extractor"] = "IL"
        };
        if (typeAttrNames.Count > 0) meta[MetadataKeys.Attributes] = string.Join(",", typeAttrNames);
        if (baseTypesList.Count > 0) meta[MetadataKeys.BaseTypes] = string.Join(";", baseTypesList.Distinct(StringComparer.Ordinal));
        if (!isAbstract && !isStatic && typeKind is ModelTypeKind.Class or ModelTypeKind.Struct or ModelTypeKind.Record)
        {
            meta[MetadataKeys.CtorParamTypes] = stats.BestCtorParams ?? string.Empty;
        }
        if (stats.HasEntryPoint) meta[MetadataKeys.IsEntryPointMain] = "true";
        if (methodAttrNames.Any(IsTestAttributeName)) meta[MetadataKeys.HasTestMethods] = "true";
        if (methodAttrNames.Any(IsBenchmarkAttributeName)) meta[MetadataKeys.HasBenchmarkMethods] = "true";
        if (methodAttrNames.Any(IsEndpointAttributeName)) meta[MetadataKeys.HasEndpointMethods] = "true";
        if (isSyntheticTopLevel)
        {
            meta[MetadataKeys.IsSynthetic] = "true";
            meta[MetadataKeys.SyntheticKind] = "compilationUnit";
        }
        if (isDataType) meta[MetadataKeys.IsDataType] = "true";
        return meta;
    }

    private static int ComputeIlLcom4(
        List<(string Name, HashSet<string> Fields, HashSet<string> Calls)> methods,
        List<(string PropKey, HashSet<string> Fields, HashSet<string> Calls)> propertyAccessorLinks,
        bool hasInstanceState)
    {
        if (methods.Count <= 1) return methods.Count;
        if (!hasInstanceState) return 1;

        var parent = Enumerable.Range(0, methods.Count).ToArray();
        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
        void Union(int a, int b)
        {
            var ra = Find(a);
            var rb = Find(b);
            if (ra != rb) parent[ra] = rb;
        }

        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var byField = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        for (var i = 0; i < methods.Count; i++)
        {
            AddIndex(byName, methods[i].Name, i);
            foreach (var f in methods[i].Fields) AddIndex(byField, f, i);
        }

        // Fold computed property accessors into the state/method cohesion graph to fixed point so
        // multi-hop property chains (PropA -> PropB -> _field) converge regardless of declaration order.
        var changed = true;
        var maxPasses = Math.Max(1, propertyAccessorLinks.Count);
        for (var pass = 0; changed && pass < maxPasses; pass++)
        {
            changed = false;
            foreach (var (propKey, propFields, propCalls) in propertyAccessorLinks)
            {
                var relatedIndices = new HashSet<int>();
                if (byField.TryGetValue(propKey, out var propCallers))
                {
                    foreach (var callerIdx in propCallers) relatedIndices.Add(callerIdx);
                }
                foreach (var called in propCalls)
                {
                    if (byName.TryGetValue(called, out var targets))
                    {
                        foreach (var t in targets) relatedIndices.Add(t);
                    }
                }

                foreach (var idx in relatedIndices)
                {
                    if (!byField.TryGetValue(propKey, out var pkList) || !pkList.Contains(idx))
                    {
                        AddIndex(byField, propKey, idx);
                        changed = true;
                    }
                    foreach (var f in propFields)
                    {
                        if (!byField.TryGetValue(f, out var fList) || !fList.Contains(idx))
                        {
                            AddIndex(byField, f, idx);
                            changed = true;
                        }
                    }
                }
            }
        }

        foreach (var group in byField.Values)
        {
            for (var i = 1; i < group.Count; i++) Union(group[0], group[i]);
        }

        for (var i = 0; i < methods.Count; i++)
        {
            foreach (var called in methods[i].Calls)
            {
                if (byName.TryGetValue(called, out var targets))
                {
                    foreach (var t in targets) Union(i, t);
                }
            }
        }

        var roots = new HashSet<int>();
        for (var i = 0; i < methods.Count; i++) roots.Add(Find(i));
        return roots.Count;
    }

    private static void AddIndex(Dictionary<string, List<int>> map, string key, int idx)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(idx);
    }

    private static void ResolveAndRecordIlToken(
        MetadataReader reader,
        string sourceTypeId,
        EntityHandle token,
        DependencyKind kind,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        try
        {
            switch (token.Kind)
            {
                case HandleKind.TypeDefinition:
                case HandleKind.TypeReference:
                case HandleKind.TypeSpecification:
                    var tId = MetadataNameFormatter.FormatEntityHandleType(reader, token);
                    RecordFormattedTypeWithGenericArgs(sourceTypeId, tId, kind, location, ctx);
                    break;

                case HandleKind.MethodDefinition:
                {
                    var md = reader.GetMethodDefinition((MethodDefinitionHandle)token);
                    var declId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
                    RecordTypeEdge(sourceTypeId, declId, kind, location, ctx);
                    break;
                }

                case HandleKind.FieldDefinition:
                {
                    var fd = reader.GetFieldDefinition((FieldDefinitionHandle)token);
                    var declId = MetadataNameFormatter.FormatTypeDefinition(reader, fd.GetDeclaringType());
                    RecordTypeEdge(sourceTypeId, declId, kind, location, ctx);
                    try
                    {
                        var fType = fd.DecodeSignature(new SignatureTypeProvider(), null);
                        RecordFormattedTypeWithGenericArgs(sourceTypeId, fType, DependencyKind.TypeReference, location, ctx);
                    }
                    catch { }
                    break;
                }

                case HandleKind.MemberReference:
                {
                    var mr = reader.GetMemberReference((MemberReferenceHandle)token);
                    var parentId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
                    RecordFormattedTypeWithGenericArgs(sourceTypeId, parentId, kind, location, ctx);
                    break;
                }

                case HandleKind.MethodSpecification:
                {
                    var ms = reader.GetMethodSpecification((MethodSpecificationHandle)token);
                    ResolveAndRecordIlToken(reader, sourceTypeId, ms.Method, kind, location, ctx);
                    var genArgs = ms.DecodeSignature(new SignatureTypeProvider(), null);
                    foreach (var arg in genArgs)
                    {
                        RecordFormattedTypeWithGenericArgs(sourceTypeId, arg, DependencyKind.GenericArgument, location, ctx);
                    }
                    break;
                }
            }
        }
        catch
        {
            // Ignore unresolvable token edge cases
        }
    }

    private static string? TryResolveTokenToKnownMethodId(MetadataReader reader, EntityHandle token, ExtractionContext ctx)
    {
        try
        {
            switch (token.Kind)
            {
                case HandleKind.MethodDefinition:
                {
                    var md = reader.GetMethodDefinition((MethodDefinitionHandle)token);
                    var declaringTd = reader.GetTypeDefinition(md.GetDeclaringType());
                    var rawOwnerId = DemangleFileLocalTypeId(
                        MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType()),
                        ctx.FileLocalRawToCanonical);
                    var ownerId = ResolveKnownOrCollidingTypeId(rawOwnerId, ctx);
                    var exact = FormatMethodDefinitionId(reader, ownerId, md, out var mName, out var gCount, out var pCount, ownerTd: declaringTd);
                    if (ctx.KnownMethodIds.Contains(exact)) return exact;
                    return ctx.MethodIdsBySimpleKey.GetValueOrDefault((ownerId, mName, gCount, pCount));
                }

                case HandleKind.MemberReference:
                {
                    var mr = reader.GetMemberReference((MemberReferenceHandle)token);
                    var rawOwnerId = DemangleFileLocalTypeId(
                        MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent),
                        ctx.FileLocalRawToCanonical);
                    var ownerId = ResolveKnownOrCollidingTypeId(rawOwnerId, ctx);
                    var rawName = reader.GetString(mr.Name);
                    var sig = mr.DecodeMethodSignature(new SignatureTypeProvider(), null);
                    var displayName = rawName == ".cctor" ? ".cctor" : rawName == ".ctor" ? ExtractSimpleNameFromTypeId(ownerId) : rawName;
                    var genSuffix = sig.GenericParameterCount > 0
                        ? $"<{string.Join(", ", Enumerable.Range(0, sig.GenericParameterCount).Select(i => $"M{i}"))}>"
                        : string.Empty;
                    var exact = $"{ownerId}.{displayName}{genSuffix}({string.Join(", ", sig.ParameterTypes)})";
                    if (ctx.KnownMethodIds.Contains(exact)) return exact;
                    return ctx.MethodIdsBySimpleKey.GetValueOrDefault((ownerId, displayName, sig.GenericParameterCount, sig.ParameterTypes.Length));
                }

                case HandleKind.MethodSpecification:
                {
                    var ms = reader.GetMethodSpecification((MethodSpecificationHandle)token);
                    return TryResolveTokenToKnownMethodId(reader, ms.Method, ctx);
                }

                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveKnownOrCollidingTypeId(string rawTargetId, ExtractionContext ctx)
    {
        var normalized = MetadataNameFormatter.ResolveToKnownTypeId(rawTargetId, ctx.KnownTypeIds, ctx.OpenGenericIndex);
        if (!ctx.KnownTypeIds.Contains(normalized) && ctx.CollidingTypeIds.Count > 0)
        {
            var sameProjCandidate = $"{ctx.CurrentProjectName}::{normalized}";
            if (ctx.KnownTypeIds.Contains(sameProjCandidate))
            {
                return sameProjCandidate;
            }
            var sameProjGeneric = MetadataNameFormatter.ResolveToKnownTypeId(
                $"{ctx.CurrentProjectName}::{rawTargetId}", ctx.KnownTypeIds, ctx.OpenGenericIndex);
            if (ctx.KnownTypeIds.Contains(sameProjGeneric))
            {
                return sameProjGeneric;
            }

            foreach (var refProj in ctx.CurrentInternalRefs)
            {
                var refCandidate = $"{refProj}::{normalized}";
                if (ctx.KnownTypeIds.Contains(refCandidate))
                {
                    return refCandidate;
                }
                var refGeneric = MetadataNameFormatter.ResolveToKnownTypeId(
                    $"{refProj}::{rawTargetId}", ctx.KnownTypeIds, ctx.OpenGenericIndex);
                if (ctx.KnownTypeIds.Contains(refGeneric))
                {
                    return refGeneric;
                }
            }
        }
        return normalized;
    }

    private static string FormatMethodDefinitionId(
        MetadataReader reader,
        string ownerTypeId,
        MethodDefinition md,
        out string displayName,
        out int genericParamCount,
        out int paramCount,
        TypeDefinition? ownerTd = null)
    {
        var rawName = reader.GetString(md.Name);
        if (rawName == ".cctor")
        {
            displayName = ".cctor";
            genericParamCount = 0;
            paramCount = 0;
            return $"{ownerTypeId}.cctor()";
        }

        displayName = rawName == ".ctor" ? ExtractSimpleNameFromTypeId(ownerTypeId) : rawName;
        var genParams = md.GetGenericParameters();
        genericParamCount = genParams.Count;
        var methodParamNames = genParams.Count > 0
            ? genParams.Select(h => reader.GetString(reader.GetGenericParameter(h).Name)).ToList()
            : null;
        var genSuffix = methodParamNames is { Count: > 0 }
            ? $"<{string.Join(", ", methodParamNames)}>"
            : string.Empty;

        IReadOnlyList<string>? ownerParamNames = null;
        if (ownerTd.HasValue)
        {
            var typeGenParams = ownerTd.Value.GetGenericParameters();
            if (typeGenParams.Count > 0)
            {
                ownerParamNames = typeGenParams
                    .Select(h => reader.GetString(reader.GetGenericParameter(h).Name))
                    .ToList();
            }
        }

        var genericContext = (ownerParamNames is { Count: > 0 } || methodParamNames is { Count: > 0 })
            ? new GenericSignatureContext(ownerParamNames, methodParamNames)
            : null;

        try
        {
            var sig = md.DecodeSignature(new SignatureTypeProvider(), genericContext);
            paramCount = sig.ParameterTypes.Length;
            return $"{ownerTypeId}.{displayName}{genSuffix}({string.Join(", ", sig.ParameterTypes)})";
        }
        catch
        {
            paramCount = 0;
            return $"{ownerTypeId}.{displayName}{genSuffix}()";
        }
    }

    private static void RecordFormattedTypeWithGenericArgs(
        string sourceTypeId,
        string formattedType,
        DependencyKind primaryKind,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        MetadataNameFormatter.CollectReferencedTypes(formattedType, (refType, isGenArg) =>
        {
            RecordTypeEdge(sourceTypeId, refType, isGenArg ? DependencyKind.GenericArgument : primaryKind, location, ctx);
        });
    }

    private static void RecordTypeEdge(
        string sourceTypeId,
        string rawTargetId,
        DependencyKind kind,
        SourceLocation? location,
        ExtractionContext ctx)
    {
        if (string.IsNullOrWhiteSpace(rawTargetId)) return;

        var demangled = DemangleFileLocalTypeId(rawTargetId, ctx.FileLocalRawToCanonical);
        var normalized = ResolveKnownOrCollidingTypeId(demangled, ctx);
        if (!string.Equals(sourceTypeId, normalized, StringComparison.Ordinal) && ctx.KnownTypeIds.Contains(normalized))
        {
            AddEdge(ctx.EdgeAggregator, sourceTypeId, normalized, kind, location);

            // Referencing a nested type (e.g. Outer<T>.Inner<U>) also depends on its enclosing outer type(s).
            var cursor = normalized;
            var guard = 0;
            while (guard++ < 16 && ctx.EnclosingTypeByTypeId.TryGetValue(cursor, out var enclosing))
            {
                if (string.Equals(sourceTypeId, enclosing, StringComparison.Ordinal))
                {
                    break;
                }
                if (ctx.KnownTypeIds.Contains(enclosing))
                {
                    AddEdge(ctx.EdgeAggregator, sourceTypeId, enclosing, DependencyKind.TypeReference, location);
                }
                cursor = enclosing;
            }
        }
        else if (!string.Equals(sourceTypeId, normalized, StringComparison.Ordinal) &&
                 IsExternalDependencyCandidate(sourceTypeId, normalized, kind))
        {
            var externalName = TypeNameNormalizer.NormalizeGenericPlaceholders(normalized);
            var key = (sourceTypeId, externalName, kind);
            if (!ctx.ExternalDependencies.TryGetValue(key, out var existingLocation) ||
                (existingLocation is null && location is not null))
            {
                ctx.ExternalDependencies[key] = existingLocation ?? location;
            }
        }
    }

    private static readonly HashSet<string> CompilerSynthesizedAttributes = new(StringComparer.Ordinal)
    {
        "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
        "System.Runtime.CompilerServices.EmbeddedAttribute",
        "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Runtime.CompilerServices.IsReadOnlyAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute",
        "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.RequiresLocationAttribute",
        "System.Runtime.CompilerServices.ScopedRefAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute"
    };

    private static readonly HashSet<string> IgnoredExternalBclTypes = new(StringComparer.Ordinal)
    {
        "System.Object", "System.Void", "System.Boolean", "System.Char", "System.SByte", "System.Byte",
        "System.Int16", "System.UInt16", "System.Int32", "System.UInt32", "System.Int64", "System.UInt64",
        "System.Single", "System.Double", "System.Decimal", "System.String", "System.IntPtr", "System.UIntPtr",
        "System.Array", "System.ValueType", "System.Enum", "System.Delegate", "System.MulticastDelegate"
    };

    private static readonly string[] IgnoredCompilerPlumbingPrefixes =
    [
        "System.Runtime.CompilerServices.AsyncTaskMethodBuilder",
        "System.Runtime.CompilerServices.AsyncVoidMethodBuilder",
        "System.Runtime.CompilerServices.TaskAwaiter",
        "System.Runtime.CompilerServices.ValueTaskAwaiter",
        "System.Runtime.CompilerServices.ConfiguredTaskAwaitable",
        "System.Runtime.CompilerServices.YieldAwaitable",
        "System.Runtime.CompilerServices.IAsyncStateMachine",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute"
    ];

    private static readonly HashSet<string> IgnoredExternalDelegateNames = new(StringComparer.Ordinal)
    {
        "System.Threading.WaitCallback",
        "System.Threading.WaitOrTimerCallback",
        "System.Threading.TimerCallback",
        "System.Threading.ThreadStart",
        "System.Threading.ParameterizedThreadStart",
        "System.Threading.ContextCallback",
        "System.Threading.SendOrPostCallback",
        "System.Threading.IOCompletionCallback",
        "System.AsyncCallback",
        "System.ResolveEventHandler",
        "System.IO.FileSystemEventHandler",
        "System.IO.RenamedEventHandler",
        "System.IO.ErrorEventHandler"
    };

    private static bool IsExternalDependencyCandidate(string sourceId, string targetName, DependencyKind kind)
    {
        if (string.IsNullOrWhiteSpace(sourceId) ||
            sourceId.StartsWith("project:", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(targetName) ||
            targetName.StartsWith("project:", StringComparison.Ordinal) ||
            targetName.Contains("::", StringComparison.Ordinal) ||
            !targetName.Contains('.', StringComparison.Ordinal) ||
            targetName.StartsWith('<') ||
            targetName.StartsWith("__", StringComparison.Ordinal))
        {
            return false;
        }

        if (IgnoredExternalBclTypes.Contains(targetName))
        {
            return false;
        }

        if (kind == DependencyKind.Attribute && CompilerSynthesizedAttributes.Contains(targetName))
        {
            return false;
        }

        if (IgnoredExternalDelegateNames.Contains(targetName) ||
            targetName.StartsWith("System.Action", StringComparison.Ordinal) ||
            targetName.StartsWith("System.Func", StringComparison.Ordinal) ||
            targetName.StartsWith("System.Predicate", StringComparison.Ordinal) ||
            targetName.StartsWith("System.Comparison", StringComparison.Ordinal) ||
            targetName.StartsWith("System.EventHandler", StringComparison.Ordinal) ||
            targetName.StartsWith("System.Converter", StringComparison.Ordinal) ||
            (targetName.StartsWith("System.", StringComparison.Ordinal) &&
             targetName.EndsWith("EventHandler", StringComparison.Ordinal)))
        {
            return false;
        }

        foreach (var prefix in IgnoredCompilerPlumbingPrefixes)
        {
            if (targetName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> CollectCustomAttributes(
        MetadataReader reader,
        CustomAttributeHandleCollection attrs,
        string sourceTypeId,
        ExtractionContext ctx)
    {
        var names = new List<string>();
        foreach (var ah in attrs)
        {
            var attr = reader.GetCustomAttribute(ah);
            string? attrTypeId = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var md = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
            }

            if (!string.IsNullOrEmpty(attrTypeId))
            {
                RecordFormattedTypeWithGenericArgs(sourceTypeId, attrTypeId, DependencyKind.Attribute, null, ctx);
                var simple = ExtractSimpleNameFromTypeId(attrTypeId);
                if (!names.Contains(simple, StringComparer.Ordinal))
                {
                    names.Add(simple);
                }
            }

            ExtractCustomAttributeTypeArguments(reader, attr, targetTypeId =>
                RecordFormattedTypeWithGenericArgs(sourceTypeId, targetTypeId, DependencyKind.TypeReference, null, ctx));
        }
        return names;
    }

    private static void CollectAssemblyCustomAttributes(MetadataReader reader, string projectNodeId, ExtractionContext ctx)
    {
        void ScanHandleCollection(CustomAttributeHandleCollection handles)
        {
            foreach (var ah in handles)
            {
                var attr = reader.GetCustomAttribute(ah);
                string? attrTypeId = null;
                if (attr.Constructor.Kind == HandleKind.MemberReference)
                {
                    var mr = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                    attrTypeId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
                }
                else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
                {
                    var md = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                    attrTypeId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
                }

                if (!string.IsNullOrEmpty(attrTypeId))
                {
                    MetadataNameFormatter.CollectReferencedTypes(attrTypeId, (refType, _) =>
                    {
                        var demangled = DemangleFileLocalTypeId(refType, ctx.FileLocalRawToCanonical);
                        ctx.AssemblyAttrReferencedTypes.Add(ResolveKnownOrCollidingTypeId(demangled, ctx));
                    });
                    RecordFormattedTypeWithGenericArgs(projectNodeId, attrTypeId, DependencyKind.Attribute, null, ctx);
                }

                ExtractCustomAttributeTypeArguments(reader, attr, targetTypeId =>
                {
                    MetadataNameFormatter.CollectReferencedTypes(targetTypeId, (refType, _) =>
                    {
                        var demangled = DemangleFileLocalTypeId(refType, ctx.FileLocalRawToCanonical);
                        ctx.AssemblyAttrReferencedTypes.Add(ResolveKnownOrCollidingTypeId(demangled, ctx));
                    });
                    RecordFormattedTypeWithGenericArgs(projectNodeId, targetTypeId, DependencyKind.Attribute, null, ctx);
                });
            }
        }

        try { ScanHandleCollection(reader.GetAssemblyDefinition().GetCustomAttributes()); } catch { }
        try { ScanHandleCollection(reader.GetModuleDefinition().GetCustomAttributes()); } catch { }
    }

    private static void ExtractCustomAttributeTypeArguments(
        MetadataReader reader,
        CustomAttribute attr,
        Action<string> onReferencedType)
    {
        try
        {
            var decoded = attr.DecodeValue(CustomAttributeTypeNameProvider.Instance);
            foreach (var fixedArg in decoded.FixedArguments)
            {
                VisitCustomAttributeValue(fixedArg.Type, fixedArg.Value, onReferencedType);
            }
            foreach (var namedArg in decoded.NamedArguments)
            {
                VisitCustomAttributeValue(namedArg.Type, namedArg.Value, onReferencedType);
            }
        }
        catch
        {
            // Ignore custom attributes whose signatures reference unresolvable external enums/types
        }
    }

    private static void VisitCustomAttributeValue(string argType, object? value, Action<string> onReferencedType)
    {
        if (value is null) return;
        if (string.Equals(argType, "System.Type", StringComparison.Ordinal) && value is string typeStr && !string.IsNullOrWhiteSpace(typeStr))
        {
            var normalized = NormalizeSerializedTypeName(typeStr);
            if (!string.IsNullOrWhiteSpace(normalized))
            {
                onReferencedType(normalized);
            }
            return;
        }
        if (value is System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<string>> arr)
        {
            foreach (var elem in arr)
            {
                VisitCustomAttributeValue(elem.Type, elem.Value, onReferencedType);
            }
        }
    }

    private static string? NormalizeSerializedTypeName(string assemblyQualifiedName)
    {
        var trimmed = assemblyQualifiedName.Trim();
        if (trimmed.Length == 0) return null;

        // Strip assembly qualification outside generic brackets (e.g. "Foo.Bar`1[[Baz.Qux, Asm]], MyAsm")
        var bracketDepth = 0;
        var commaIdx = -1;
        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] == '[') bracketDepth++;
            else if (trimmed[i] == ']') bracketDepth--;
            else if (trimmed[i] == ',' && bracketDepth == 0)
            {
                commaIdx = i;
                break;
            }
        }

        var typePart = (commaIdx >= 0 ? trimmed[..commaIdx] : trimmed).Trim();
        if (typePart.Length == 0) return null;

        // Strip trailing pointer / byref / array suffixes so inner type resolves cleanly
        while (typePart.EndsWith('*') || typePart.EndsWith('&'))
        {
            typePart = typePart[..^1].TrimEnd();
        }
        while (typePart.EndsWith("[]", StringComparison.Ordinal))
        {
            typePart = typePart[..^2].TrimEnd();
        }

        // Parse closed generic argument list (`[[Arg1, Asm1],[Arg2, Asm2]]` or `[Arg1,Arg2]`) if present
        var genericArgListStart = FindTopLevelGenericArgListStart(typePart);
        List<string>? genericArgs = null;
        if (genericArgListStart >= 0 && typePart.EndsWith(']'))
        {
            var inner = typePart[(genericArgListStart + 1)..^1];
            genericArgs = ParseSerializedGenericArgs(inner);
            typePart = typePart[..genericArgListStart].Trim();
        }

        // Convert each '+'-separated nested segment, stripping arity backticks and distributing generic args
        var segments = typePart.Split('+');
        var sb = new System.Text.StringBuilder(typePart.Length + 16);
        var argCursor = 0;
        for (var s = 0; s < segments.Length; s++)
        {
            if (s > 0) sb.Append('.');
            var seg = segments[s];
            var tickIdx = seg.IndexOf('`');
            if (tickIdx > 0 && int.TryParse(seg[(tickIdx + 1)..], out var arity) && arity > 0)
            {
                sb.Append(seg, 0, tickIdx);
                if (genericArgs is not null && argCursor + arity <= genericArgs.Count)
                {
                    sb.Append('<');
                    for (var a = 0; a < arity; a++)
                    {
                        if (a > 0) sb.Append(", ");
                        sb.Append(genericArgs[argCursor + a]);
                    }
                    sb.Append('>');
                    argCursor += arity;
                }
                else
                {
                    // Open generic definition in typeof(Foo<>) -> emit placeholders matching arity
                    sb.Append('<');
                    for (var a = 0; a < arity; a++)
                    {
                        if (a > 0) sb.Append(", ");
                        sb.Append('T').Append(a);
                    }
                    sb.Append('>');
                }
            }
            else
            {
                sb.Append(seg);
            }
        }

        return sb.ToString();
    }

    private static int FindTopLevelGenericArgListStart(string typePart)
    {
        for (var i = 0; i + 1 < typePart.Length; i++)
        {
            if (typePart[i] == '[' && typePart[i + 1] is not (']' or ',' or '*'))
            {
                return i;
            }
        }
        return -1;
    }

    private static List<string> ParseSerializedGenericArgs(string inner)
    {
        var results = new List<string>();
        var i = 0;
        while (i < inner.Length)
        {
            while (i < inner.Length && (inner[i] == ',' || char.IsWhiteSpace(inner[i]))) i++;
            if (i >= inner.Length) break;

            if (inner[i] == '[')
            {
                var depth = 0;
                var start = i + 1;
                while (i < inner.Length)
                {
                    if (inner[i] == '[') depth++;
                    else if (inner[i] == ']')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            var rawArg = inner[start..i];
                            var norm = NormalizeSerializedTypeName(rawArg);
                            if (!string.IsNullOrWhiteSpace(norm)) results.Add(norm);
                            i++;
                            break;
                        }
                    }
                    i++;
                }
            }
            else
            {
                var start = i;
                var depth = 0;
                while (i < inner.Length && (inner[i] != ',' || depth > 0))
                {
                    if (inner[i] == '[') depth++;
                    else if (inner[i] == ']' && depth > 0) depth--;
                    i++;
                }
                var norm = NormalizeSerializedTypeName(inner[start..i]);
                if (!string.IsNullOrWhiteSpace(norm)) results.Add(norm);
            }
        }
        return results;
    }

    private static bool HasCompilerGeneratedAttribute(MetadataReader reader, CustomAttributeHandleCollection attrs)
    {
        foreach (var ah in attrs)
        {
            var attr = reader.GetCustomAttribute(ah);
            string? attrTypeId = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                var mr = reader.GetMemberReference((MemberReferenceHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatEntityHandleType(reader, mr.Parent);
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var md = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor);
                attrTypeId = MetadataNameFormatter.FormatTypeDefinition(reader, md.GetDeclaringType());
            }
            if (attrTypeId is not null && attrTypeId.EndsWith("CompilerGeneratedAttribute", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class CustomAttributeTypeNameProvider : ICustomAttributeTypeProvider<string>
    {
        public static readonly CustomAttributeTypeNameProvider Instance = new();
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => $"{elementType}[]";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            MetadataNameFormatter.FormatTypeDefinition(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            MetadataNameFormatter.FormatTypeReference(reader, handle);
        public string GetTypeFromSerializedName(string name) => name;
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(string type) => string.Equals(type, "System.Type", StringComparison.Ordinal);
    }

    private static void AddEdge(
        Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)> aggregator,
        string fromId,
        string toId,
        DependencyKind kind,
        SourceLocation? location)
    {
        var key = (fromId, toId, kind);
        if (aggregator.TryGetValue(key, out var existing))
        {
            aggregator[key] = (existing.Weight + 1, existing.Location ?? location);
        }
        else
        {
            aggregator[key] = (1, location);
        }
    }

    private static (SourceLocation? Location, int LineSpan) TryGetMethodSourceLocation(
        MetadataReader? pdbReader,
        MethodDefinitionHandle mh,
        string rootDir)
    {
        if (pdbReader is null) return (null, 0);

        try
        {
            var debugInfo = pdbReader.GetMethodDebugInformation(mh);
            string? docPath = null;
            var minLine = int.MaxValue;
            var maxLine = 0;
            var firstCol = 1;

            foreach (var sp in debugInfo.GetSequencePoints())
            {
                if (sp.IsHidden) continue;

                if (docPath is null && !sp.Document.IsNil)
                {
                    docPath = pdbReader.GetString(pdbReader.GetDocument(sp.Document).Name);
                }

                if (sp.StartLine < minLine)
                {
                    minLine = sp.StartLine;
                    firstCol = Math.Max(1, sp.StartColumn);
                }

                if (sp.EndLine > maxLine) maxLine = sp.EndLine;
            }

            if (docPath is not null && minLine < int.MaxValue)
            {
                var rel = MakeRelativePath(rootDir, docPath);
                return (new SourceLocation(rel, minLine, firstCol), Math.Max(1, maxLine - minLine + 1));
            }
        }
        catch { }

        return (null, 0);
    }

    private static bool IsSynthesizedTopLevelProgram(MetadataReader reader, TypeDefinition td) =>
        !td.IsNested &&
        string.IsNullOrEmpty(reader.GetString(td.Namespace)) &&
        reader.GetString(td.Name) == "Program" &&
        HasTopLevelMain(reader, td);

    private static string GetCanonicalTypeId(LoadedAssembly asm, TypeDefinitionHandle th, TypeDefinition td, string projectName, string rootDir)
    {
        if (IsSynthesizedTopLevelProgram(asm.Reader, td))
        {
            return $"{projectName}.Program";
        }
        var raw = MetadataNameFormatter.FormatTypeDefinition(asm.Reader, th);
        if (!raw.Contains("__", StringComparison.Ordinal) || !raw.Contains('<'))
        {
            return raw;
        }

        string? pdbFileTag = null;
        if (asm.PdbReader is not null)
        {
            foreach (var mh in td.GetMethods())
            {
                var doc = TryGetMethodRawPdbDocumentPath(asm.PdbReader, mh);
                if (!string.IsNullOrWhiteSpace(doc))
                {
                    pdbFileTag = ComputeFileLocalTag(doc, asm.AssemblyName, rootDir);
                    break;
                }
            }
        }

        return DemangleFileLocalTypeId(raw, fileLocalRawToCanonical: null, overrideFileTag: pdbFileTag);
    }

    private static string ComputeFileLocalTag(string rawDocPath, string assemblyName, string rootDir)
    {
        var normalized = MakeRelativePath(rootDir, rawDocPath).Replace('\\', '/');
        var name = Path.GetFileNameWithoutExtension(normalized);
        string relKey;

        string? diskPath = null;
        try
        {
            if (File.Exists(rawDocPath)) diskPath = Path.GetFullPath(rawDocPath);
            else if (!string.IsNullOrWhiteSpace(rootDir))
            {
                var combined = Path.GetFullPath(Path.Combine(rootDir, normalized));
                if (File.Exists(combined)) diskPath = combined;
            }
        }
        catch { }

        string? projRoot = null;
        if (diskPath is not null)
        {
            var cur = Path.GetDirectoryName(diskPath);
            for (var depth = 0; depth < 12 && !string.IsNullOrEmpty(cur); depth++)
            {
                if (Directory.Exists(cur) && Directory.EnumerateFiles(cur, "*.csproj").Any())
                {
                    projRoot = cur;
                    break;
                }
                cur = Path.GetDirectoryName(cur);
            }
        }

        if (projRoot is not null && diskPath is not null)
        {
            relKey = Path.GetRelativePath(projRoot, diskPath).Replace('\\', '/');
        }
        else if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            var marker = "/" + assemblyName + "/";
            var idx = normalized.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            relKey = idx >= 0 ? normalized[(idx + marker.Length)..] : Path.GetFileName(normalized);
        }
        else
        {
            relKey = Path.GetFileName(normalized);
        }

        var hashInput = $"{assemblyName}:{relKey}".ToLowerInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(hashInput)))[..6];
        return $"{name}:{hash}";
    }

    private static string DemangleFileLocalTypeId(
        string formattedTypeId,
        Dictionary<string, string>? fileLocalRawToCanonical = null,
        string? overrideFileTag = null)
    {
        if (!formattedTypeId.Contains("__", StringComparison.Ordinal) || !formattedTypeId.Contains('<'))
        {
            return formattedTypeId;
        }

        if (fileLocalRawToCanonical is not null &&
            fileLocalRawToCanonical.TryGetValue(formattedTypeId, out var mapped))
        {
            return mapped;
        }

        // FormatTypeDefinition joins namespace/declaring segments with '.'; demangle any file-local segment
        // `<FileStem>F<64-hex>__<TypeName>` -> `<TypeName>@<FileStem>:<6-hex>` matching Roslyn's file-local convention.
        var parts = formattedTypeId.Split('.');
        var changed = false;
        for (var i = 0; i < parts.Length; i++)
        {
            if (TryDemangleFileLocalSegment(parts[i], out var simpleName, out var fileStem, out var hash6))
            {
                parts[i] = overrideFileTag is not null
                    ? $"{simpleName}@{overrideFileTag}"
                    : $"{simpleName}@{fileStem}:{hash6}";
                changed = true;
            }
        }
        return changed ? string.Join('.', parts) : formattedTypeId;
    }

    private static bool TryDemangleFileLocalSegment(string segment, out string simpleName, out string fileStem, out string hash6)
    {
        simpleName = string.Empty;
        fileStem = string.Empty;
        hash6 = string.Empty;
        if (!IsFileLocalMetadataTypeName(segment))
        {
            return false;
        }
        var close = segment.IndexOf('>', 1);
        fileStem = segment[1..close];
        hash6 = segment[(close + 2)..(close + 8)].ToUpperInvariant();
        simpleName = segment[(close + 68)..];
        return simpleName.Length > 0;
    }

    private static bool HasTopLevelMain(MetadataReader reader, TypeDefinition td) =>
        td.GetMethods().Any(mh => reader.GetString(reader.GetMethodDefinition(mh).Name) == "<Main>$");

    private static bool IsCompilerGeneratedHelperType(MetadataReader reader, TypeDefinition td)
    {
        var name = reader.GetString(td.Name);
        return name.StartsWith('<') || HasCompilerGeneratedAttribute(reader, td);
    }

    private static string? TryExtractOriginMethodName(string compilerGeneratedName)
    {
        // Handles "<MethodName>d__5", "<MethodName>b__0", "<MethodName>g__Local|1_0",
        // "<<Main>$>d__0", "<<<Main>$>g__Local|0_0>d__1", and "<<MethodName>b__0>d" (async lambdas).
        if (compilerGeneratedName.Length > 2 && compilerGeneratedName[0] == '<')
        {
            if (compilerGeneratedName.StartsWith("<<Main>$>", StringComparison.Ordinal) ||
                compilerGeneratedName.StartsWith("<<<Main>$>", StringComparison.Ordinal))
            {
                return "<Main>$";
            }

            if (compilerGeneratedName.StartsWith("<<", StringComparison.Ordinal))
            {
                var innerClose = compilerGeneratedName.IndexOf('>', 2);
                if (innerClose > 2)
                {
                    var inner = compilerGeneratedName[2..innerClose];
                    if (!string.IsNullOrEmpty(inner) && !inner.Contains('<'))
                    {
                        return inner;
                    }
                }
            }

            var close = compilerGeneratedName.IndexOf('>', 1);
            if (close > 1)
            {
                var extracted = compilerGeneratedName[1..close];
                if (!string.IsNullOrEmpty(extracted) && !extracted.Contains('<'))
                {
                    return extracted;
                }
            }
        }
        return null;
    }

    private static bool IsFileLocalMetadataTypeName(string name)
    {
        // C# 11+ file-local types use `<FileName>F<64-hex-chars>__<TypeName>`
        if (name.Length < 70 || name[0] != '<')
        {
            return false;
        }
        var close = name.IndexOf('>', 1);
        if (close <= 1 || close + 67 >= name.Length)
        {
            return false;
        }
        if (name[close + 1] != 'F' || name[close + 66] != '_' || name[close + 67] != '_')
        {
            return false;
        }
        for (var i = close + 2; i < close + 66; i++)
        {
            if (!Uri.IsHexDigit(name[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ShouldSkipType(
        LoadedAssembly asm,
        TypeDefinition td,
        bool includeGenerated,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        var reader = asm.Reader;
        var name = reader.GetString(td.Name);
        if (name == "<Module>")
        {
            return true;
        }

        if (name.StartsWith('<') && !IsFileLocalMetadataTypeName(name))
        {
            return true;
        }

        // Preserve synthesized top-level statements Program class (which has [CompilerGenerated] + <Main>$)
        if (name == "Program" && HasTopLevelMain(reader, td))
        {
            return false;
        }

        if (td.IsNested)
        {
            var declHandle = td.GetDeclaringType();
            if (!declHandle.IsNil && ShouldSkipType(asm, reader.GetTypeDefinition(declHandle), includeGenerated, generatedPathCache, rootDir))
            {
                return true;
            }
        }

        if (!includeGenerated)
        {
            var (hasHardGenerated, hasGeneratedCodeAttr) = InspectGeneratedTypeAttributes(reader, td);
            if (hasHardGenerated)
            {
                return true;
            }

            var ns = reader.GetString(td.Namespace);
            if (ns.StartsWith("AspNetCoreGeneratedDocument", StringComparison.Ordinal) ||
                ns.StartsWith("__Blazor", StringComparison.Ordinal) ||
                ns.StartsWith("TUnit.Generated", StringComparison.Ordinal) ||
                ns.Equals("Zomp.SyncMethodGenerator", StringComparison.Ordinal) ||
                ns.Equals("Mediator.Internals", StringComparison.Ordinal) ||
                ((ns.Length == 0 || ns == "Vogen") && name.StartsWith("IVogen", StringComparison.Ordinal)) ||
                (name == "_Imports" && !HasAnyUserPdbDocument(asm, td, generatedPathCache, rootDir)) ||
                (ns == "Microsoft.CodeAnalysis" && name == "EmbeddedAttribute") ||
                IsSystemPolyfillType(asm, td, ns, name, generatedPathCache, rootDir))
            {
                return true;
            }

            // Preserve user-authored partial types decorated with [GeneratedCode] by source generators (e.g. Vogen)
            // when their Portable PDB contains at least one non-generated user source document.
            if (hasGeneratedCodeAttr)
            {
                if (asm.PdbReader is null || !HasAnyUserPdbDocument(asm, td, generatedPathCache, rootDir))
                {
                    return true;
                }
            }
            else if (asm.PdbReader is not null && IsTypeAllGeneratedInPdb(asm, td, generatedPathCache, rootDir, ignoreMethodOnlyGenerators: true))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSystemPolyfillType(
        LoadedAssembly asm,
        TypeDefinition td,
        string ns,
        string name,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        if (ns == "System.Runtime.CompilerServices" &&
            name is "RefSafetyRulesAttribute" or "IsExternalInit" or "RequiredMemberAttribute" or "CompilerFeatureRequiredAttribute")
        {
            return true;
        }

        if (asm.ProjectName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
            asm.ProjectName.Equals("System", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var isPolyfillNamespace =
            ns is "System.Diagnostics.CodeAnalysis" or "System.Runtime.CompilerServices" or "System.Runtime.InteropServices" ||
            (ns == "System.Diagnostics" && name == "DebuggerDisableUserUnhandledExceptionsAttribute");
        if (!isPolyfillNamespace)
        {
            return false;
        }

        var visibility = td.Attributes & TypeAttributes.VisibilityMask;
        var isNonPublic = visibility is not (TypeAttributes.Public or TypeAttributes.NestedPublic);
        if (!isNonPublic)
        {
            return false;
        }

        return !HasAnyUserPdbDocument(asm, td, generatedPathCache, rootDir);
    }

    private static bool HasAnyUserPdbDocument(
        LoadedAssembly asm,
        TypeDefinition td,
        Dictionary<string, bool> generatedPathCache,
        string rootDir)
    {
        var pdbReader = asm.PdbReader;
        if (pdbReader is null) return false;

        foreach (var mh in td.GetMethods())
        {
            var rawDoc = TryGetMethodRawPdbDocumentPath(pdbReader, mh);
            if (rawDoc is null) continue;
            if (!IsGeneratedPdbDocumentPath(rawDoc, rootDir, generatedPathCache))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTypeAllGeneratedInPdb(
        LoadedAssembly asm,
        TypeDefinition td,
        Dictionary<string, bool> generatedPathCache,
        string rootDir,
        bool ignoreMethodOnlyGenerators = false)
    {
        var pdbReader = asm.PdbReader;
        if (pdbReader is null) return false;

        var sawDoc = false;
        foreach (var mh in td.GetMethods())
        {
            var rawDoc = TryGetMethodRawPdbDocumentPath(pdbReader, mh);
            if (rawDoc is null) continue;
            sawDoc = true;
            if (!IsGeneratedPdbDocumentPath(rawDoc, rootDir, generatedPathCache))
            {
                return false;
            }
            if (ignoreMethodOnlyGenerators && IsMethodAugmentingGeneratorPath(rawDoc))
            {
                return false;
            }
        }

        return sawDoc;
    }

    private static bool IsMethodAugmentingGeneratorPath(string rawDocPath)
    {
        var normalized = rawDocPath.Replace('\\', '/');
        return normalized.Contains("Microsoft.Extensions.Logging.Generators", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("System.Text.RegularExpressions.Generator", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("LibraryImportGenerator", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("Microsoft.Interop.", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetMethodRawPdbDocumentPath(MetadataReader? pdbReader, MethodDefinitionHandle mh)
    {
        if (pdbReader is null) return null;
        try
        {
            var debugInfo = pdbReader.GetMethodDebugInformation(mh);
            foreach (var sp in debugInfo.GetSequencePoints())
            {
                if (!sp.IsHidden && !sp.Document.IsNil)
                {
                    return pdbReader.GetString(pdbReader.GetDocument(sp.Document).Name);
                }
            }
        }
        catch { }
        return null;
    }

    private static bool IsGeneratedPdbDocumentPath(string? rawDocPath, string rootDir, Dictionary<string, bool> cache)
    {
        if (string.IsNullOrWhiteSpace(rawDocPath)) return false;
        if (cache.TryGetValue(rawDocPath, out var cached)) return cached;

        var normalized = rawDocPath.Replace('\\', '/');
        var isGen =
            normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("obj/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("/.nuget/packages/", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains("/contentfiles/", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".generated.cs", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".designer.cs", StringComparison.OrdinalIgnoreCase) ||
            normalized.EndsWith(".i.cs", StringComparison.OrdinalIgnoreCase);

        if (!isGen)
        {
            // Check <auto-generated> header if source file is accessible on disk (catches Polyfill and source-generator outputs without .g.cs).
            string? diskPath = File.Exists(rawDocPath) ? rawDocPath : null;
            if (diskPath is null && !string.IsNullOrWhiteSpace(rootDir))
            {
                var rel = MakeRelativePath(rootDir, rawDocPath);
                var combined = Path.Combine(rootDir, rel);
                if (File.Exists(combined)) diskPath = combined;
            }
            if (diskPath is not null)
            {
                try
                {
                    using var sr = new StreamReader(diskPath);
                    for (var lineIdx = 0; lineIdx < 12; lineIdx++)
                    {
                        var line = sr.ReadLine();
                        if (line is null) break;
                        if (line.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase) ||
                            line.Contains("<autogenerated", StringComparison.OrdinalIgnoreCase))
                        {
                            isGen = true;
                            break;
                        }
                    }
                }
                catch { }
            }
        }

        cache[rawDocPath] = isGen;
        return isGen;
    }

    private static (bool HasHardGenerated, bool HasGeneratedCodeAttribute) InspectGeneratedTypeAttributes(MetadataReader reader, TypeDefinition td)
    {
        var hasHard = false;
        var hasGeneratedCode = false;
        foreach (var ah in td.GetCustomAttributes())
        {
            var attr = reader.GetCustomAttribute(ah);
            string? parentName = null;
            if (attr.Constructor.Kind == HandleKind.MemberReference)
            {
                parentName = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent);
            }
            else if (attr.Constructor.Kind == HandleKind.MethodDefinition)
            {
                var declType = reader.GetMethodDefinition((MethodDefinitionHandle)attr.Constructor).GetDeclaringType();
                if (!declType.IsNil)
                {
                    parentName = MetadataNameFormatter.FormatTypeDefinition(reader, declType);
                }
            }

            if (parentName is null) continue;

            if (parentName.EndsWith("CompilerGeneratedAttribute", StringComparison.Ordinal) ||
                parentName.EndsWith("TestSDKAutoGeneratedCode", StringComparison.Ordinal) ||
                parentName.EndsWith("TestSDKAutoGeneratedCodeAttribute", StringComparison.Ordinal) ||
                parentName.EndsWith("RazorCompiledItemMetadataAttribute", StringComparison.Ordinal) ||
                parentName.EndsWith("RazorSourceChecksumAttribute", StringComparison.Ordinal) ||
                string.Equals(parentName, "Microsoft.CodeAnalysis.EmbeddedAttribute", StringComparison.Ordinal))
            {
                hasHard = true;
                break;
            }

            if (parentName.EndsWith("GeneratedCodeAttribute", StringComparison.Ordinal))
            {
                hasGeneratedCode = true;
            }
        }
        return (hasHard, hasGeneratedCode);
    }

    private static bool HasCompilerGeneratedAttribute(MetadataReader reader, TypeDefinition td)
    {
        var (hard, gen) = InspectGeneratedTypeAttributes(reader, td);
        return hard || gen;
    }

    private static bool IsTrackableMethod(MetadataReader reader, MethodDefinition md, bool isDelegate = false)
    {
        var name = reader.GetString(md.Name);
        if (isDelegate)
        {
            return name == "Invoke";
        }

        if (md.ImplAttributes.HasFlag(MethodImplAttributes.Runtime))
        {
            return false;
        }

        if (name.StartsWith('<') && name != "<Main>$")
        {
            return false;
        }

        if (md.Attributes.HasFlag(MethodAttributes.SpecialName) &&
            name is not (".ctor" or ".cctor") &&
            !name.StartsWith("op_", StringComparison.Ordinal))
        {
            return false;
        }

        if (name.StartsWith("op_", StringComparison.Ordinal) && HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes()))
        {
            return false;
        }

        return true;
    }

    private static ModelTypeKind DetermineTypeKind(MetadataReader reader, TypeDefinition td)
    {
        if (td.Attributes.HasFlag(TypeAttributes.Interface)) return ModelTypeKind.Interface;

        if (!td.BaseType.IsNil)
        {
            var baseName = MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType);
            if (baseName == "System.Enum") return ModelTypeKind.Enum;
            if (baseName == "System.ValueType")
            {
                // Detect C# record struct via compiler-synthesized PrintMembers(StringBuilder)
                if (td.GetMethods().Any(mh =>
                    {
                        var md = reader.GetMethodDefinition(mh);
                        return reader.GetString(md.Name) == "PrintMembers" && HasCompilerGeneratedAttribute(reader, md.GetCustomAttributes());
                    }))
                {
                    return ModelTypeKind.Record;
                }
                return ModelTypeKind.Struct;
            }
            if (baseName is "System.MulticastDelegate" or "System.Delegate") return ModelTypeKind.Delegate;
        }

        // Detect C# record types via compiler-synthesized <Clone>$ or EqualityContract
        if (td.GetMethods().Any(mh => reader.GetString(reader.GetMethodDefinition(mh).Name) is "<Clone>$" or "get_EqualityContract"))
        {
            return ModelTypeKind.Record;
        }

        return ModelTypeKind.Class;
    }

    private static string ResolveNamespace(MetadataReader reader, TypeDefinition td)
    {
        while (td.IsNested) td = reader.GetTypeDefinition(td.GetDeclaringType());
        var ns = reader.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? "(global)" : ns;
    }

    private static AccessibilityKind MapTypeAccessibility(TypeAttributes attrs) => (attrs & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public or TypeAttributes.NestedPublic => AccessibilityKind.Public,
        TypeAttributes.NestedFamily => AccessibilityKind.Protected,
        TypeAttributes.NestedFamORAssem => AccessibilityKind.ProtectedInternal,
        TypeAttributes.NestedFamANDAssem => AccessibilityKind.PrivateProtected,
        TypeAttributes.NestedPrivate => AccessibilityKind.Private,
        _ => AccessibilityKind.Internal
    };

    private static AccessibilityKind MapMethodAccessibility(MethodAttributes attrs) => (attrs & MethodAttributes.MemberAccessMask) switch
    {
        MethodAttributes.Public => AccessibilityKind.Public,
        MethodAttributes.Family => AccessibilityKind.Protected,
        MethodAttributes.FamORAssem => AccessibilityKind.ProtectedInternal,
        MethodAttributes.FamANDAssem => AccessibilityKind.PrivateProtected,
        MethodAttributes.Assembly => AccessibilityKind.Internal,
        _ => AccessibilityKind.Private
    };

    private static string ExtractSimpleNameFromTypeId(string typeId)
    {
        var span = typeId.AsSpan();
        var projSep = span.IndexOf("::", StringComparison.Ordinal);
        if (projSep >= 0) span = span[(projSep + 2)..];

        var atIdx = span.IndexOf('@');
        if (atIdx >= 0) span = span[..atIdx];

        var lastDot = -1;
        var angleDepth = 0;
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i] == '<') angleDepth++;
            else if (span[i] == '>') angleDepth = Math.Max(0, angleDepth - 1);
            else if (span[i] == '.' && angleDepth == 0) lastDot = i;
        }

        var tail = lastDot >= 0 ? span[(lastDot + 1)..] : span;
        var lt = tail.IndexOf('<');
        if (lt > 0) tail = tail[..lt];
        return tail.ToString();
    }

    private enum AssemblyOpenStatus
    {
        Loaded,
        NoManagedMetadata,
        Failed
    }

    private sealed record AssemblyDiscoveryResult(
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

    private static AssemblyDiscoveryResult DiscoverAssemblies(
        string fullTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics)
    {
        if (File.Exists(fullTarget))
        {
            var ext = Path.GetExtension(fullTarget);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var effectivePath = fullTarget;
                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) && !HasManagedMetadata(fullTarget))
                {
                    var siblingDll = Path.ChangeExtension(fullTarget, ".dll");
                    if (File.Exists(siblingDll) && HasManagedMetadata(siblingDll))
                    {
                        effectivePath = siblingDll;
                        diagnostics.Add(new ExtractionDiagnostic(
                            ExtractionDiagnosticSeverity.Info,
                            $"Resolved .NET apphost '{Path.GetFileName(fullTarget)}' to its managed sibling assembly '{Path.GetFileName(siblingDll)}'.",
                            "MetadataCodeGraphExtractor"));
                    }
                }
                return new AssemblyDiscoveryResult(
                    Path.GetDirectoryName(effectivePath) ?? Directory.GetCurrentDirectory(),
                    [effectivePath],
                    1,
                    0,
                    [],
                    new(StringComparer.OrdinalIgnoreCase),
                    FromProjectFiles: false,
                    NativeExeCandidates: effectivePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? [Path.GetFileName(effectivePath)] : []);
            }

            if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
                var closure = DiscoverProjectReferenceClosure(fullTarget);
                return DiscoverAssembliesFromProjects(dir, closure, options, diagnostics, explicitRootProjectPath: fullTarget);
            }

            if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) || ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
            {
                var rootDir = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
                var csprojs = DiscoverSolutionProjects(fullTarget);
                return DiscoverAssembliesFromProjects(rootDir, csprojs, options, diagnostics);
            }

            throw new NotSupportedException($"Unsupported file type '{ext}' for '{fullTarget}'. Pass a .slnx, .sln, .csproj, .dll, .exe, or a directory containing one.");
        }

        if (Directory.Exists(fullTarget))
        {
            var slnxFiles = Directory.GetFiles(fullTarget, "*.slnx", SearchOption.TopDirectoryOnly)
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var slnFiles = Directory.GetFiles(fullTarget, "*.sln", SearchOption.TopDirectoryOnly)
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (slnxFiles.Length > 0 || slnFiles.Length > 0)
            {
                var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullTarget));
                var preferred = slnxFiles.Length > 0 ? slnxFiles : slnFiles;
                var chosen = preferred.FirstOrDefault(f =>
                    Path.GetFileNameWithoutExtension(f).Equals(dirName, StringComparison.OrdinalIgnoreCase))
                    ?? preferred[0];
                var allSolutions = slnxFiles.Concat(slnFiles).ToArray();
                if (allSolutions.Length > 1)
                {
                    var others = allSolutions.Where(f => !string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase))
                        .Select(Path.GetFileName);
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Warning,
                        $"Multiple solution files found in '{fullTarget}'; selected '{Path.GetFileName(chosen)}' (ignored: {string.Join(", ", others)}). Pass the explicit solution file path to analyze a different solution."));
                }
                return DiscoverAssemblies(chosen, options, diagnostics);
            }

            var topCsprojs = Directory.GetFiles(fullTarget, "*.csproj", SearchOption.TopDirectoryOnly);
            if (topCsprojs.Length == 1) return DiscoverAssemblies(topCsprojs[0], options, diagnostics);
            if (topCsprojs.Length > 1) return DiscoverAssembliesFromProjects(fullTarget, topCsprojs, options, diagnostics);

            var allDlls = Directory.GetFiles(fullTarget, "*.dll", SearchOption.TopDirectoryOnly);
            var exeFiles = Directory.GetFiles(fullTarget, "*.exe", SearchOption.TopDirectoryOnly);
            if (allDlls.Length == 0 && exeFiles.Length == 0)
            {
                if (TryFindShallowSourceSolution(fullTarget, diagnostics) is { } shallowSln)
                {
                    return DiscoverAssemblies(shallowSln, options, diagnostics);
                }

                var nestedSlnx = FindRecursiveSourceFiles(fullTarget, "*.slnx");
                if (nestedSlnx.Count == 1) return DiscoverAssemblies(nestedSlnx[0], options, diagnostics);

                var nestedSln = FindRecursiveSourceFiles(fullTarget, "*.sln");
                if (nestedSln.Count == 1) return DiscoverAssemblies(nestedSln[0], options, diagnostics);

                var nestedCsprojs = FindRecursiveSourceFiles(fullTarget, "*.csproj");
                if (nestedCsprojs.Count == 1) return DiscoverAssemblies(nestedCsprojs[0], options, diagnostics);
                if (nestedCsprojs.Count > 1) return DiscoverAssembliesFromProjects(fullTarget, nestedCsprojs, options, diagnostics);

                // Handle multi-TFM build output parent directories (e.g. bin/Debug containing net10.0/, net10.0-windows/)
                var tfmSubDirs = Directory.GetDirectories(fullTarget)
                    .Where(d =>
                    {
                        var dn = Path.GetFileName(d);
                        return !dn.Equals("ref", StringComparison.OrdinalIgnoreCase) &&
                               !dn.Equals("runtimes", StringComparison.OrdinalIgnoreCase) &&
                               !dn.Equals("publish", StringComparison.OrdinalIgnoreCase) &&
                               Directory.GetFiles(d, "*.dll", SearchOption.TopDirectoryOnly).Length > 0;
                    })
                    .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (tfmSubDirs.Count > 0)
                {
                    if (!string.IsNullOrWhiteSpace(options.TargetFramework))
                    {
                        var exactDir = tfmSubDirs.FirstOrDefault(d =>
                            Path.GetFileName(d).Equals(options.TargetFramework, StringComparison.OrdinalIgnoreCase));
                        if (exactDir is not null)
                        {
                            return DiscoverAssemblies(exactDir, options, diagnostics);
                        }
                        var availDirs = tfmSubDirs.Select(Path.GetFileName);
                        throw new ArgumentException(
                            $"Requested targetFramework '{options.TargetFramework}' did not match any TFM output directory under '{fullTarget}'. Available target framework directories: {string.Join(", ", availDirs)}.",
                            nameof(options.TargetFramework));
                    }

                    if (tfmSubDirs.Count == 1)
                    {
                        return DiscoverAssemblies(tfmSubDirs[0], options, diagnostics);
                    }

                    var availNames = tfmSubDirs.Select(Path.GetFileName);
                    throw new ArgumentException(
                        $"Multiple target framework output directories found under '{fullTarget}': {string.Join(", ", availNames)}. Pass --tfm <tfm> or target a specific TFM directory.",
                        nameof(options.TargetFramework));
                }
            }

            var exeNames = exeFiles
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // When scanning a build output directory (e.g. bin/Debug/net10.0) that contains *.deps.json,
            // filter to first-party "project" assemblies so NuGet/framework dependency DLLs do not pollute graphs or cycles.
            var projectDllFileNames = TryReadProjectDllNamesFromDepsJson(fullTarget);
            IEnumerable<string> selectedDlls = allDlls;
            if (projectDllFileNames is { Count: > 0 })
            {
                var matchedProjectDlls = allDlls
                    .Where(p => projectDllFileNames.Contains(Path.GetFileName(p)))
                    .ToList();
                if (matchedProjectDlls.Count > 0)
                {
                    selectedDlls = matchedProjectDlls;
                }
            }
            else
            {
                var nonFramework = allDlls
                    .Where(p => !IsFrameworkOrSystemDll(Path.GetFileNameWithoutExtension(p)))
                    .ToList();
                if (nonFramework.Count > 0)
                {
                    selectedDlls = nonFramework;
                }
            }

            var excludedTests = 0;
            var dlls = new List<string>();
            foreach (var p in selectedDlls.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                if (!options.IncludeTestProjects && IsTestProjectName(Path.GetFileNameWithoutExtension(p)))
                {
                    excludedTests++;
                    continue;
                }
                dlls.Add(p);
            }
            return new AssemblyDiscoveryResult(fullTarget, dlls, dlls.Count, excludedTests, [], new(StringComparer.OrdinalIgnoreCase), FromProjectFiles: false, NativeExeCandidates: exeNames);
        }

        throw new FileNotFoundException($"Target path not found: '{fullTarget}'.", fullTarget);
    }

    private static List<string> DiscoverSolutionProjects(string solutionPath)
    {
        var baseDir = Path.GetDirectoryName(solutionPath) ?? Directory.GetCurrentDirectory();
        var initial = new List<string>();
        if (solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            var doc = XDocument.Load(solutionPath);
            initial.AddRange(doc.Descendants()
                .Where(e => e.Name.LocalName.Equals("Project", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Attribute("Path")?.Value)
                .Where(p => !string.IsNullOrWhiteSpace(p) && p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                .Select(p => Path.GetFullPath(Path.Combine(baseDir, p!.Replace('\\', Path.DirectorySeparatorChar))))
                .Where(File.Exists));
        }
        else
        {
            foreach (var line in File.ReadLines(solutionPath))
            {
                if (!line.StartsWith("Project(", StringComparison.Ordinal)) continue;
                var parts = line.Split(',');
                if (parts.Length >= 2)
                {
                    var rel = parts[1].Trim().Trim('"').Replace('\\', Path.DirectorySeparatorChar);
                    if (rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        var full = Path.GetFullPath(Path.Combine(baseDir, rel));
                        if (File.Exists(full)) initial.Add(full);
                    }
                }
            }
        }

        // Follow transitive <ProjectReference> entries so IL backend matches Roslyn MSBuildWorkspace scope
        // (e.g. shared sibling projects referenced via relative paths outside the .slnx).
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        var results = new List<string>();

        foreach (var csproj in initial)
        {
            if (visited.Add(csproj))
            {
                results.Add(csproj);
                queue.Enqueue(csproj);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var currentDir = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(currentDir)) continue;

            try
            {
                var doc = XDocument.Load(current);
                foreach (var pref in doc.Descendants().Where(e => e.Name.LocalName.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)))
                {
                    if (IsAnalyzerOrNonOutputProjectReference(pref))
                    {
                        continue;
                    }
                    var include = pref.Attribute("Include")?.Value;
                    if (string.IsNullOrWhiteSpace(include) || !include.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var refFull = Path.GetFullPath(Path.Combine(currentDir, include.Replace('\\', Path.DirectorySeparatorChar)));
                    if (File.Exists(refFull) && visited.Add(refFull))
                    {
                        results.Add(refFull);
                        queue.Enqueue(refFull);
                    }
                }
            }
            catch
            {
                // Ignore malformed csproj XML during transitive discovery
            }
        }

        return results;
    }

    private static string? FindBuiltAssemblyForCsproj(
        string csprojPath,
        string? requestedTfm,
        out bool matchedRequestedTfm,
        out string? resolvedTfm,
        HashSet<string>? availableTfms = null)
    {
        matchedRequestedTfm = string.IsNullOrWhiteSpace(requestedTfm);
        resolvedTfm = null;
        var projDir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
        if (string.IsNullOrWhiteSpace(projDir)) return null;

        var projectDocs = LoadCsprojDocumentsWithImports(csprojPath);
        var projBaseName = Path.GetFileNameWithoutExtension(csprojPath);
        var assemblyName = ReadAssemblyName(csprojPath, projectDocs) ?? projBaseName;
        var (artifactsProjectName, pivotToken) = ReadArtifactsProjectNameAndPivots(projectDocs);
        var binDirs = ResolveCandidateBinDirectories(csprojPath, projDir, projBaseName, assemblyName, artifactsProjectName, projectDocs);
        if (binDirs.Count == 0) return null;

        var candidates = new List<string>();
        foreach (var binDir in binDirs)
        {
            candidates.AddRange(Directory.GetFiles(binDir, $"{assemblyName}.dll", SearchOption.AllDirectories)
                .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                            !p.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)));
        }

        // Fallback when AssemblyName is computed dynamically (e.g. in Directory.Build.props via MSBuild expressions):
        // inspect *.deps.json files under bin/ for the project's emitted assembly.
        if (candidates.Count == 0)
        {
            foreach (var binDir in binDirs)
            {
                foreach (var depsFile in Directory.GetFiles(binDir, "*.deps.json", SearchOption.AllDirectories))
                {
                    if (depsFile.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var outDir = Path.GetDirectoryName(depsFile);
                    if (string.IsNullOrWhiteSpace(outDir)) continue;
                    var depsBase = Path.GetFileName(depsFile);
                    if (depsBase.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
                    {
                        var inferredDll = Path.Combine(outDir, depsBase[..^".deps.json".Length] + ".dll");
                        if (File.Exists(inferredDll) && !candidates.Contains(inferredDll, StringComparer.OrdinalIgnoreCase))
                        {
                            candidates.Add(inferredDll);
                        }
                    }
                }
            }
        }

        candidates = candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(pivotToken))
        {
            var pivotMatches = candidates
                .Where(c =>
                {
                    var parentDirName = Path.GetFileName(Path.GetDirectoryName(c)) ?? string.Empty;
                    return parentDirName.Contains(pivotToken, StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
            if (pivotMatches.Count > 0)
            {
                candidates = pivotMatches;
            }
        }

        var declaredTfms = ReadDeclaredTargetFrameworks(csprojPath, projectDocs)
            .OrderByDescending(ScoreTfmForDefaultSelection)
            .ToList();

        var candidateInfos = candidates
            .Select(c => (Path: c, Tfm: InferCandidateTfm(c, declaredTfms)))
            .ToList();

        if (availableTfms is not null)
        {
            foreach (var info in candidateInfos)
            {
                if (!string.IsNullOrWhiteSpace(info.Tfm))
                {
                    availableTfms.Add(info.Tfm);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(requestedTfm))
        {
            var tfmMatch = candidateInfos
                .Where(c => c.Path.Split(['/', '\\']).Any(s => MatchesTfmSegment(s, requestedTfm)) ||
                            (!string.IsNullOrWhiteSpace(c.Tfm) && c.Tfm.Equals(requestedTfm, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(c => File.GetLastWriteTimeUtc(c.Path))
                .FirstOrDefault();
            if (tfmMatch.Path is not null)
            {
                matchedRequestedTfm = true;
                resolvedTfm = tfmMatch.Tfm ?? requestedTfm;
                return tfmMatch.Path;
            }
            matchedRequestedTfm = false;
        }

        // Align default multi-TFM selection with Roslyn by preferring the highest modern .NET TFM
        // (e.g. net10.0 > net9.0 > net8.0 > netstandard2.1 > netstandard2.0 > net48 > net461).
        foreach (var declaredTfm in declaredTfms)
        {
            var match = candidateInfos
                .Where(c => c.Path.Split(['/', '\\']).Any(s => MatchesTfmSegment(s, declaredTfm)) ||
                            (!string.IsNullOrWhiteSpace(c.Tfm) && c.Tfm.Equals(declaredTfm, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(c => File.GetLastWriteTimeUtc(c.Path))
                .FirstOrDefault();
            if (match.Path is not null)
            {
                resolvedTfm = match.Tfm ?? declaredTfm;
                return match.Path;
            }
        }

        var best = candidateInfos
            .OrderByDescending(c => ScoreTfmForDefaultSelection(c.Tfm))
            .ThenByDescending(c => File.GetLastWriteTimeUtc(c.Path))
            .First();
        resolvedTfm = best.Tfm;
        return best.Path;
    }

    private static List<(string FilePath, XDocument Doc)> LoadCsprojDocumentsWithImports(string entryPath)
    {
        var docs = new List<(string FilePath, XDocument Doc)>();
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var visited = new HashSet<string>(comparer);

        void Visit(string filePath, int depth)
        {
            if (depth > 16) return;
            var fullPath = Path.GetFullPath(filePath);
            if (!visited.Add(fullPath) || !File.Exists(fullPath)) return;

            XDocument doc;
            try
            {
                doc = XDocument.Load(fullPath);
            }
            catch
            {
                return;
            }

            docs.Add((fullPath, doc));
            var dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(dir)) return;

            foreach (var importEl in doc.Descendants().Where(e => e.Name.LocalName == "Import"))
            {
                var rawProj = importEl.Attribute("Project")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(rawProj)) continue;

                var expanded = rawProj.Replace("$(MSBuildThisFileDirectory)", dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (expanded.Contains("$(", StringComparison.Ordinal)) continue;

                var normalized = expanded.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var resolved = Path.IsPathRooted(normalized) ? normalized : Path.Combine(dir, normalized);
                Visit(resolved, depth + 1);
            }
        }

        Visit(entryPath, 0);
        return docs;
    }

    private static (string? ArtifactsProjectName, string? PivotToken) ReadArtifactsProjectNameAndPivots(
        IReadOnlyList<(string FilePath, XDocument Doc)> projectDocs)
    {
        var scalarProps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? artifactsProjectName = null;
        string? rawPivots = null;

        foreach (var (_, doc) in projectDocs)
        {
            foreach (var pg in doc.Descendants().Where(e => e.Name.LocalName == "PropertyGroup"))
            {
                foreach (var prop in pg.Elements())
                {
                    var name = prop.Name.LocalName;
                    var val = prop.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(val)) continue;

                    if (name.Equals("ArtifactsProjectName", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains("$(", StringComparison.Ordinal))
                    {
                        artifactsProjectName ??= val;
                    }
                    else if (name.Equals("ArtifactsPivots", StringComparison.OrdinalIgnoreCase))
                    {
                        rawPivots ??= val;
                    }
                    else if (!val.Contains("$(", StringComparison.Ordinal) &&
                             string.IsNullOrWhiteSpace(prop.Attribute("Condition")?.Value))
                    {
                        scalarProps.TryAdd(name, val);
                    }
                }
            }
        }

        string? pivotToken = null;
        if (!string.IsNullOrWhiteSpace(rawPivots))
        {
            var expanded = System.Text.RegularExpressions.Regex.Replace(
                rawPivots,
                @"\$\(([A-Za-z_][A-Za-z0-9_]*)(?:\.ToLowerInvariant\(\)|\.ToLower\(\))?\)",
                m =>
                {
                    var key = m.Groups[1].Value;
                    if (scalarProps.TryGetValue(key, out var propVal))
                    {
                        return m.Value.Contains("ToLower", StringComparison.OrdinalIgnoreCase)
                            ? propVal.ToLowerInvariant()
                            : propVal;
                    }
                    return string.Empty;
                },
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var cleaned = expanded.Trim('_', '-', '/', '\\', ' ');
            if (!string.IsNullOrWhiteSpace(cleaned) && !cleaned.Contains("$(", StringComparison.Ordinal))
            {
                pivotToken = cleaned;
            }
        }

        return (artifactsProjectName, pivotToken);
    }

    private static bool IsTfmLikeSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        var norm = NormalizeOutputTfmSegment(segment);
        if (string.IsNullOrWhiteSpace(norm)) return false;

        if (norm.StartsWith("netstandard", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("uap", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("mono", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("xamarin", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("tizen", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith("portable-", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return norm.Length >= 4 &&
               norm.StartsWith("net", StringComparison.OrdinalIgnoreCase) &&
               char.IsAsciiDigit(norm[3]);
    }

    private static string? InferCandidateTfm(string dllPath, IReadOnlyList<string> declaredTfms)
    {
        var parentSegment = NormalizeOutputTfmSegment(Path.GetFileName(Path.GetDirectoryName(dllPath)));
        if (IsTfmLikeSegment(parentSegment))
        {
            return parentSegment;
        }

        // Single-TFM UseArtifactsOutput=true (e.g. artifacts/bin/Proj/debug/Proj.dll) or custom ArtifactsPivots
        // (e.g. debug_roslyn3.8) omit the TFM from the output directory name: infer from declared TFM or metadata.
        if (declaredTfms.Count == 1)
        {
            return declaredTfms[0];
        }

        return TryReadAssemblyTfmFast(dllPath);
    }

    private static string? TryReadAssemblyTfmFast(string dllPath)
    {
        try
        {
            using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return null;
            var reader = pe.GetMetadataReader();
            return ResolveAssemblyTargetFramework(reader, inferredTfm: null);
        }
        catch
        {
            return null;
        }
    }

    private static int ScoreTfmForDefaultSelection(string? tfm)
    {
        if (string.IsNullOrWhiteSpace(tfm)) return 0;
        var baseTfm = tfm.Split('-')[0].Trim().ToLowerInvariant();
        var osBonus = tfm.Contains('-', StringComparison.Ordinal) ? 0 : 10;

        if (baseTfm.StartsWith("net", StringComparison.Ordinal) &&
            !baseTfm.StartsWith("netstandard", StringComparison.Ordinal) &&
            !baseTfm.StartsWith("netcoreapp", StringComparison.Ordinal))
        {
            var verStr = baseTfm[3..];
            if (verStr.Contains('.') && Version.TryParse(verStr, out var modernVer))
            {
                return 100_000 + modernVer.Major * 1_000 + Math.Max(0, modernVer.Minor) * 100 + osBonus;
            }
            if (verStr.Length >= 2 && verStr.All(char.IsDigit) && int.TryParse(verStr.PadRight(3, '0')[..3], out var fxNum))
            {
                return 10_000 + fxNum;
            }
        }
        if (baseTfm.StartsWith("netcoreapp", StringComparison.Ordinal) &&
            Version.TryParse(baseTfm["netcoreapp".Length..], out var coreVer))
        {
            return 50_000 + coreVer.Major * 1_000 + Math.Max(0, coreVer.Minor) * 100;
        }
        if (baseTfm.StartsWith("netstandard", StringComparison.Ordinal) &&
            Version.TryParse(baseTfm["netstandard".Length..], out var stdVer))
        {
            return 30_000 + stdVer.Major * 1_000 + Math.Max(0, stdVer.Minor) * 100;
        }
        return 1_000;
    }

    private static List<string> ResolveCandidateBinDirectories(
        string csprojPath,
        string projDir,
        string projBaseName,
        string? assemblyName,
        string? artifactsProjectName,
        IReadOnlyList<(string FilePath, XDocument Doc)> projectDocs)
    {
        var dirs = new List<string>();
        void AddIfExists(string candidate)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    dirs.Add(full);
                }
            }
            catch { }
        }

        var artifactFolderNames = new List<string>();
        foreach (var n in new[] { artifactsProjectName, projBaseName, assemblyName })
        {
            if (!string.IsNullOrWhiteSpace(n) && !artifactFolderNames.Contains(n, StringComparer.OrdinalIgnoreCase))
            {
                artifactFolderNames.Add(n);
            }
        }

        void AddArtifactBins(string artifactsRoot)
        {
            foreach (var folderName in artifactFolderNames)
            {
                AddIfExists(Path.Combine(artifactsRoot, "bin", folderName));
            }
        }

        AddIfExists(Path.Combine(projDir, "bin"));

        // Inspect .csproj, imported .props, and ancestor Directory.Build.props for ArtifactsPath / UseArtifactsOutput / BaseOutputPath
        var propsDocs = new List<(string FilePath, XDocument Doc)>(projectDocs);
        var cur = projDir;
        for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            var dbp = Path.Combine(cur, "Directory.Build.props");
            if (File.Exists(dbp))
            {
                try { propsDocs.Add((dbp, XDocument.Load(dbp))); } catch { }
            }
            AddArtifactBins(Path.Combine(cur, "artifacts"));
            cur = Path.GetDirectoryName(cur);
        }

        foreach (var (propsFile, doc) in propsDocs)
        {
            try
            {
                var propsDir = Path.GetDirectoryName(propsFile) ?? projDir;
                foreach (var el in doc.Descendants())
                {
                    var local = el.Name.LocalName;
                    var val = el.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(val)) continue;

                    if (local.Equals("ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                    {
                        var expanded = val.Replace("$(MSBuildThisFileDirectory)", propsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                          .Replace('\\', Path.DirectorySeparatorChar);
                        if (!expanded.Contains('$', StringComparison.Ordinal))
                        {
                            var artRoot = Path.IsPathRooted(expanded) ? expanded : Path.Combine(propsDir, expanded);
                            AddArtifactBins(artRoot);
                        }
                    }
                    else if (local.Equals("UseArtifactsOutput", StringComparison.OrdinalIgnoreCase) &&
                             val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        AddArtifactBins(Path.Combine(propsDir, "artifacts"));
                    }
                    else if (local.Equals("BaseOutputPath", StringComparison.OrdinalIgnoreCase) &&
                             !val.Contains('$', StringComparison.Ordinal))
                    {
                        var rel = val.Replace('\\', Path.DirectorySeparatorChar);
                        AddIfExists(Path.IsPathRooted(rel) ? rel : Path.Combine(propsDir, rel));
                    }
                }
            }
            catch { }
        }

        return dirs;
    }

    private static string? NormalizeOutputTfmSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return segment;
        var underscore = segment.IndexOf('_');
        if (underscore > 0 && underscore < segment.Length - 1)
        {
            var tail = segment[(underscore + 1)..];
            if (tail.StartsWith("net", StringComparison.OrdinalIgnoreCase))
            {
                return tail;
            }
        }
        return segment;
    }

    private static bool MatchesTfmSegment(string segment, string targetTfm) =>
        segment.Equals(targetTfm, StringComparison.OrdinalIgnoreCase) ||
        segment.EndsWith("_" + targetTfm, StringComparison.OrdinalIgnoreCase);

    private static List<string> ReadDeclaredTargetFrameworks(
        string csprojPath,
        IReadOnlyList<(string FilePath, XDocument Doc)>? projectDocs = null)
    {
        var result = new List<string>();
        static void CollectFromDoc(XDocument doc, List<string> target)
        {
            foreach (var el in doc.Descendants())
            {
                if (el.Name.LocalName is not ("TargetFramework" or "TargetFrameworks")) continue;
                foreach (var part in (el.Value ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!part.Contains("$(", StringComparison.Ordinal) &&
                        !target.Contains(part, StringComparer.OrdinalIgnoreCase))
                    {
                        target.Add(part);
                    }
                }
            }
        }

        var docs = projectDocs ?? LoadCsprojDocumentsWithImports(csprojPath);
        foreach (var (_, doc) in docs)
        {
            CollectFromDoc(doc, result);
        }

        if (result.Count == 0)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
            while (!string.IsNullOrWhiteSpace(dir))
            {
                var props = Path.Combine(dir, "Directory.Build.props");
                if (File.Exists(props))
                {
                    try { CollectFromDoc(XDocument.Load(props), result); } catch { }
                    if (result.Count > 0) break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        return result;
    }

    private static string? ReadAssemblyName(
        string csprojPath,
        IReadOnlyList<(string FilePath, XDocument Doc)>? projectDocs = null)
    {
        static string? TryReadFromDoc(XDocument doc)
        {
            var val = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "AssemblyName")?.Value?.Trim();
            return string.IsNullOrWhiteSpace(val) || val.Contains("$(", StringComparison.Ordinal) ? null : val;
        }

        var docs = projectDocs ?? LoadCsprojDocumentsWithImports(csprojPath);
        foreach (var (_, doc) in docs)
        {
            var found = TryReadFromDoc(doc);
            if (found is not null) return found;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
        while (!string.IsNullOrWhiteSpace(dir))
        {
            foreach (var fileName in new[] { "Directory.Build.props", "Directory.Build.targets" })
            {
                var p = Path.Combine(dir, fileName);
                if (File.Exists(p))
                {
                    try
                    {
                        var inherited = TryReadFromDoc(XDocument.Load(p));
                        if (inherited is not null) return inherited;
                    }
                    catch { }
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    private static HashSet<string>? TryReadProjectDllNamesFromDepsJson(string directory)
    {
        try
        {
            var depsFiles = Directory.GetFiles(directory, "*.deps.json", SearchOption.TopDirectoryOnly);
            if (depsFiles.Length == 0) return null;

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var depsFile in depsFiles)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(depsFile));
                var root = doc.RootElement;
                if (!root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    continue;
                }

                var projectLibKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var libProp in libraries.EnumerateObject())
                {
                    if (libProp.Value.TryGetProperty("type", out var typeEl) &&
                        string.Equals(typeEl.GetString(), "project", StringComparison.OrdinalIgnoreCase))
                    {
                        projectLibKeys.Add(libProp.Name);
                    }
                }

                if (projectLibKeys.Count == 0) continue;

                if (root.TryGetProperty("targets", out var targets) && targets.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (var targetProp in targets.EnumerateObject())
                    {
                        if (targetProp.Value.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                        foreach (var pkgProp in targetProp.Value.EnumerateObject())
                        {
                            if (!projectLibKeys.Contains(pkgProp.Name)) continue;
                            if (pkgProp.Value.TryGetProperty("runtime", out var runtime) && runtime.ValueKind == System.Text.Json.JsonValueKind.Object)
                            {
                                foreach (var dllProp in runtime.EnumerateObject())
                                {
                                    var fileName = Path.GetFileName(dllProp.Name);
                                    if (!string.IsNullOrWhiteSpace(fileName))
                                    {
                                        result.Add(fileName);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            return result.Count > 0 ? result : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsFrameworkOrSystemDll(string assemblyName) =>
        assemblyName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.Equals("netstandard", StringComparison.OrdinalIgnoreCase);

    private static bool HasManagedMetadata(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var peReader = new PEReader(stream);
            return peReader.HasMetadata;
        }
        catch
        {
            return false;
        }
    }

    private static (LoadedAssembly? Assembly, AssemblyOpenStatus Status) TryOpenAssembly(
        string dllPath,
        string? projectNameOverride,
        List<ExtractionDiagnostic> diagnostics)
    {
        FileStream? peStream = null;
        PEReader? peReader = null;
        MetadataReaderProvider? pdbProvider = null;
        try
        {
            peStream = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            peReader = new PEReader(peStream);
            if (!peReader.HasMetadata)
            {
                peReader.Dispose();
                peStream.Dispose();
                return (null, AssemblyOpenStatus.NoManagedMetadata);
            }

            var reader = peReader.GetMetadataReader();
            var asmName = reader.GetString(reader.GetAssemblyDefinition().Name);
            var projectName = string.IsNullOrWhiteSpace(projectNameOverride) ? asmName : projectNameOverride;

            // Try adjacent Portable PDB first (strictly verifying its GUID against the PE CodeView directory);
            // if missing, mismatched, or non-portable, fall back to embedded Portable PDB.
            var pdbPath = Path.ChangeExtension(dllPath, ".pdb");
            if (File.Exists(pdbPath))
            {
                try
                {
                    byte[] pdbBytes;
                    using (var pdbFs = new FileStream(pdbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var ms = new MemoryStream())
                    {
                        pdbFs.CopyTo(ms);
                        pdbBytes = ms.ToArray();
                    }
                    var candidateProvider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdbBytes));
                    if (IsMatchingPortablePdb(peReader, candidateProvider))
                    {
                        pdbProvider = candidateProvider;
                    }
                    else
                    {
                        candidateProvider.Dispose();
                        diagnostics.Add(new ExtractionDiagnostic(
                            ExtractionDiagnosticSeverity.Info,
                            $"Ignored mismatched PDB '{Path.GetFileName(pdbPath)}' for '{Path.GetFileName(dllPath)}' (PDB identity does not match PE CodeView debug directory).",
                            "MetadataCodeGraphExtractor"));
                    }
                }
                catch { }
            }

            if (pdbProvider is null)
            {
                foreach (var entry in peReader.ReadDebugDirectory())
                {
                    if (entry.Type == DebugDirectoryEntryType.EmbeddedPortablePdb)
                    {
                        try
                        {
                            pdbProvider = peReader.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
                            break;
                        }
                        catch { }
                    }
                }
            }

            var inferredTfm = Path.GetFileName(Path.GetDirectoryName(dllPath));
            var loaded = new LoadedAssembly(dllPath, asmName, projectName, inferredTfm, peStream, peReader, reader, pdbProvider, pdbProvider?.GetMetadataReader());
            return (loaded, AssemblyOpenStatus.Loaded);
        }
        catch (Exception ex)
        {
            pdbProvider?.Dispose();
            peReader?.Dispose();
            peStream?.Dispose();
            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Warning,
                $"Skipped non-managed or unreadable assembly '{dllPath}': {ex.Message}",
                "MetadataCodeGraphExtractor"));
            return (null, AssemblyOpenStatus.Failed);
        }
    }

    private static string? ExtractTargetFrameworkAttribute(MetadataReader reader)
    {
        try
        {
            foreach (var ah in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attr = reader.GetCustomAttribute(ah);
                if (attr.Constructor.Kind == HandleKind.MemberReference)
                {
                    var parent = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent);
                    if (parent.EndsWith("TargetFrameworkAttribute", StringComparison.Ordinal))
                    {
                        var blob = reader.GetBlobReader(attr.Value);
                        if (blob.ReadUInt16() == 1)
                        {
                            var raw = blob.ReadSerializedString();
                            if (!string.IsNullOrWhiteSpace(raw)) return raw;
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static string? ResolveAssemblyTargetFramework(MetadataReader reader, string? inferredTfm)
    {
        var attrTfm = NormalizeTargetFramework(ExtractTargetFrameworkAttribute(reader));
        if (string.IsNullOrWhiteSpace(attrTfm))
        {
            return inferredTfm;
        }

        // Preserve OS platform qualifiers (e.g. net10.0-windows) from the output directory or TargetPlatformAttribute
        // because TargetFrameworkAttribute only records the base framework (.NETCoreApp,Version=v10.0).
        if (!string.IsNullOrWhiteSpace(inferredTfm) &&
            inferredTfm.StartsWith(attrTfm + "-", StringComparison.OrdinalIgnoreCase))
        {
            return inferredTfm;
        }

        var targetPlatform = ExtractTargetPlatformAttribute(reader);
        if (!string.IsNullOrWhiteSpace(targetPlatform))
        {
            var normalizedPlatform = NormalizeTargetPlatform(targetPlatform);
            if (!string.IsNullOrWhiteSpace(normalizedPlatform))
            {
                return $"{attrTfm}-{normalizedPlatform}";
            }
        }

        return attrTfm;
    }

    private static string? ExtractTargetPlatformAttribute(MetadataReader reader)
    {
        try
        {
            foreach (var ah in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                var attr = reader.GetCustomAttribute(ah);
                if (attr.Constructor.Kind == HandleKind.MemberReference)
                {
                    var parent = MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent);
                    if (parent.EndsWith("TargetPlatformAttribute", StringComparison.Ordinal))
                    {
                        var blob = reader.GetBlobReader(attr.Value);
                        if (blob.ReadUInt16() == 1)
                        {
                            var raw = blob.ReadSerializedString();
                            if (!string.IsNullOrWhiteSpace(raw)) return raw;
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static string? NormalizeTargetPlatform(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;

        var idx = 0;
        while (idx < trimmed.Length && char.IsLetter(trimmed[idx])) idx++;
        if (idx == 0) return null;

        var platform = trimmed[..idx].ToLowerInvariant();
        var version = trimmed[idx..].Trim();
        if (string.IsNullOrEmpty(version) ||
            (platform == "windows" && version.Equals("7.0", StringComparison.Ordinal)))
        {
            return platform;
        }

        return platform + version;
    }

    private static string? NormalizeTargetFramework(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith(".NETCoreApp,Version=v", StringComparison.OrdinalIgnoreCase))
        {
            return "net" + raw[".NETCoreApp,Version=v".Length..];
        }
        if (raw.StartsWith(".NETStandard,Version=v", StringComparison.OrdinalIgnoreCase))
        {
            return "netstandard" + raw[".NETStandard,Version=v".Length..];
        }
        if (raw.StartsWith(".NETFramework,Version=v", StringComparison.OrdinalIgnoreCase))
        {
            return "net" + raw[".NETFramework,Version=v".Length..].Replace(".", string.Empty);
        }
        return raw;
    }

    private static AssemblyDiscoveryResult DiscoverAssembliesFromProjects(
        string rootDir,
        IReadOnlyList<string> csprojs,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        string? explicitRootProjectPath = null)
    {
        var dlls = new List<string>();
        var missing = new List<string>();
        var projectNamesByDll = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var excludedTests = 0;
        var expected = 0;
        var anyTfmMatched = false;
        var availableTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var directTestProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectRefsByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var pathByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var csproj in csprojs)
        {
            var name = Path.GetFileNameWithoutExtension(csproj);
            pathByName[name] = csproj;
            if (IsTestProject(name, csproj))
            {
                directTestProjects.Add(name);
            }
            projectRefsByName[name] = ReadProjectReferenceNames(csproj);
        }

        var testSupportProjects = DetectIlTestSupportProjects(pathByName, projectRefsByName, directTestProjects);
        var explicitRootName = explicitRootProjectPath is not null
            ? Path.GetFileNameWithoutExtension(explicitRootProjectPath)
            : null;

        foreach (var csproj in csprojs)
        {
            var name = Path.GetFileNameWithoutExtension(csproj);
            var isExplicitRoot = explicitRootName is not null && name.Equals(explicitRootName, StringComparison.OrdinalIgnoreCase);
            var isExcluded = directTestProjects.Contains(name) ||
                             testSupportProjects.Contains(name) ||
                             IsAuxiliaryProject(name, csproj, rootDir);
            if (!options.IncludeTestProjects && !isExplicitRoot && isExcluded)
            {
                excludedTests++;
                continue;
            }

            expected++;
            var dll = FindBuiltAssemblyForCsproj(csproj, options.TargetFramework, out var matchedTfm, out var resolvedCandidateTfm, availableTfms);
            if (matchedTfm) anyTfmMatched = true;
            if (dll is not null)
            {
                dlls.Add(dll);
                projectNamesByDll[dll] = name;
                var selectedTfm = resolvedCandidateTfm ?? options.TargetFramework;
                if (!string.IsNullOrWhiteSpace(selectedTfm))
                {
                    projectRefsByName[name] = ReadProjectReferenceNames(csproj, selectedTfm);
                }
                if (!string.IsNullOrWhiteSpace(options.TargetFramework) && !matchedTfm)
                {
                    var fallbackTfm = resolvedCandidateTfm ?? "default";
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Warning,
                        $"Requested TargetFramework '{options.TargetFramework}' did not match '{name}' (loaded '{fallbackTfm}'); analyzed '{fallbackTfm}' instead.",
                        name));
                }
            }
            else
            {
                missing.Add(name);
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Warning,
                    $"No built assembly found under bin/ for '{name}'. Run 'dotnet build' before using IL backend.",
                    name));
            }
        }

        if (!string.IsNullOrWhiteSpace(options.TargetFramework) && !anyTfmMatched && availableTfms.Count > 0)
        {
            throw new ArgumentException(
                $"Requested targetFramework '{options.TargetFramework}' did not match any built assembly in the target. Available target frameworks: {string.Join(", ", availableTfms.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))}.",
                nameof(options.TargetFramework));
        }

        return new AssemblyDiscoveryResult(rootDir, dlls, expected, excludedTests, missing, projectNamesByDll, FromProjectFiles: true, NativeExeCandidates: [], ProjectRefsByName: projectRefsByName, ProjectFilePathsByName: pathByName);
    }

    private static string? TryFindShallowSourceSolution(string rootDir, List<ExtractionDiagnostic> diagnostics)
    {
        var slnxFiles = new List<string>();
        var slnFiles = new List<string>();
        var seenDirs = new HashSet<string>(
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        try
        {
            foreach (var subDir in Directory.GetDirectories(rootDir))
            {
                var subName = Path.GetFileName(subDir);
                if (!subName.Equals("src", StringComparison.OrdinalIgnoreCase) &&
                    !subName.Equals("Source", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!seenDirs.Add(Path.GetFullPath(subDir)))
                {
                    continue;
                }

                slnxFiles.AddRange(Directory.GetFiles(subDir, "*.slnx", SearchOption.TopDirectoryOnly));
                slnFiles.AddRange(Directory.GetFiles(subDir, "*.sln", SearchOption.TopDirectoryOnly));
            }
        }
        catch
        {
            return null;
        }

        if (slnxFiles.Count == 0 && slnFiles.Count == 0)
        {
            return null;
        }

        slnxFiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));
        slnFiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(Path.GetFileName(a), Path.GetFileName(b)));

        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(rootDir));
        var preferred = slnxFiles.Count > 0 ? slnxFiles : slnFiles;
        var chosen = preferred.FirstOrDefault(f =>
            Path.GetFileNameWithoutExtension(f).Equals(rootName, StringComparison.OrdinalIgnoreCase))
            ?? preferred[0];
        var allSolutions = slnxFiles.Concat(slnFiles).ToArray();
        if (allSolutions.Length > 1)
        {
            var others = allSolutions
                .Where(f => !string.Equals(f, chosen, StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.GetRelativePath(rootDir, f).Replace('\\', '/'));
            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Warning,
                $"Multiple solution files found under source directories of '{rootDir}'; selected '{Path.GetRelativePath(rootDir, chosen).Replace('\\', '/')}' (ignored: {string.Join(", ", others)}). Pass the explicit solution file path to analyze a different solution."));
        }

        return chosen;
    }

    private static List<string> FindRecursiveSourceFiles(string rootDir, string pattern)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            try
            {
                results.AddRange(Directory.GetFiles(current, pattern, SearchOption.TopDirectoryOnly));
                foreach (var sub in Directory.GetDirectories(current))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("packages", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    stack.Push(sub);
                }
            }
            catch
            {
                // Skip inaccessible directories
            }
        }
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static bool IsTestProject(string name, string csprojPath)
    {
        if (IsDirectTestProjectName(name)) return true;

        var normalized = csprojPath.Replace('\\', '/');
        var inSrc = normalized.Contains("/src/", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith("src/", StringComparison.OrdinalIgnoreCase);
        var inTests = normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase) ||
                      normalized.Contains("/test/", StringComparison.OrdinalIgnoreCase) ||
                      normalized.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
                      normalized.StartsWith("test/", StringComparison.OrdinalIgnoreCase);
        if (inTests && !inSrc &&
            (name.EndsWith("Test", StringComparison.OrdinalIgnoreCase) ||
             name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("TestApp", StringComparison.OrdinalIgnoreCase) ||
             name.Contains("AotTest", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        try
        {
            var docs = LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(csprojPath);
            var isTestProp = docs
                .SelectMany(d => d.Doc.Descendants())
                .FirstOrDefault(e => e.Name.LocalName == "IsTestProject")?.Value?.Trim();
            if (isTestProp is not null && string.Equals(isTestProp, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return docs
                .SelectMany(d => d.Doc.Descendants())
                .Where(e => e.Name.LocalName == "PackageReference")
                .Select(e => e.Attribute("Include")?.Value)
                .Any(pkg => !string.IsNullOrWhiteSpace(pkg) &&
                            (pkg.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
                             pkg.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
                             pkg.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase) ||
                             pkg.Equals("TUnit", StringComparison.OrdinalIgnoreCase) ||
                             pkg.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase) ||
                             pkg.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase)));
        }
        catch { return false; }
    }

    private static List<(string FilePath, XDocument Doc)> LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(string csprojPath)
    {
        var docs = LoadCsprojDocumentsWithImports(csprojPath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
        while (!string.IsNullOrWhiteSpace(dir))
        {
            var propsPath = Path.Combine(dir, "Directory.Build.props");
            if (File.Exists(propsPath))
            {
                docs.AddRange(LoadCsprojDocumentsWithImports(propsPath));
                try
                {
                    var content = File.ReadAllText(propsPath);
                    if (!content.Contains("GetPathOfFileAbove", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
                catch
                {
                    break;
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return docs;
    }

    private static bool IsMatchingPortablePdb(PEReader peReader, MetadataReaderProvider pdbProvider)
    {
        try
        {
            var pdbReader = pdbProvider.GetMetadataReader();
            var header = pdbReader.DebugMetadataHeader;
            if (header is null || header.Id.Length < 16)
            {
                return false;
            }

            var pdbGuid = new Guid(header.Id.AsSpan(0, 16));
            foreach (var entry in peReader.ReadDebugDirectory())
            {
                if (entry.Type == DebugDirectoryEntryType.CodeView)
                {
                    var cv = peReader.ReadCodeViewDebugDirectoryData(entry);
                    if (cv.Guid == pdbGuid)
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // Ignore unreadable debug directory or PDB header
        }
        return false;
    }

    private static List<string> DiscoverProjectReferenceClosure(string rootCsproj)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        var queue = new Queue<string>();
        var fullRoot = Path.GetFullPath(rootCsproj);
        if (visited.Add(fullRoot))
        {
            queue.Enqueue(fullRoot);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            result.Add(current);
            var currentDir = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(currentDir)) continue;

            try
            {
                foreach (var (docPath, doc) in LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(current))
                {
                    var baseDir = Path.GetDirectoryName(docPath) ?? currentDir;
                    foreach (var pref in doc.Descendants().Where(e => e.Name.LocalName.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (IsAnalyzerOrNonOutputProjectReference(pref)) continue;
                        if (!MatchesTargetFrameworkConditions(pref, null)) continue;
                        var include = pref.Attribute("Include")?.Value;
                        if (string.IsNullOrWhiteSpace(include)) continue;
                        var normalized = include.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                        var refPath = Path.GetFullPath(Path.Combine(baseDir, normalized));
                        if (File.Exists(refPath) && refPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && visited.Add(refPath))
                        {
                            queue.Enqueue(refPath);
                        }
                    }
                }
            }
            catch { }
        }

        return result;
    }

    private static bool IsAnalyzerOrNonOutputProjectReference(XElement pref)
    {
        var refOutput = pref.Attribute("ReferenceOutputAssembly")?.Value
            ?? pref.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("ReferenceOutputAssembly", StringComparison.OrdinalIgnoreCase))?.Value;
        if (string.Equals(refOutput?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var outputItemType = pref.Attribute("OutputItemType")?.Value
            ?? pref.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("OutputItemType", StringComparison.OrdinalIgnoreCase))?.Value;
        return string.Equals(outputItemType?.Trim(), "Analyzer", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> ReadProjectReferenceNames(string csprojPath, string? selectedTargetFramework = null)
    {
        var refs = new List<string>();
        try
        {
            var docs = LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(csprojPath);
            foreach (var (_, doc) in docs)
            {
                foreach (var pref in doc.Descendants().Where(e => e.Name.LocalName.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase)))
                {
                    if (IsAnalyzerOrNonOutputProjectReference(pref)) continue;
                    if (!MatchesTargetFrameworkConditions(pref, selectedTargetFramework)) continue;
                    var include = pref.Attribute("Include")?.Value;
                    if (!string.IsNullOrWhiteSpace(include))
                    {
                        var name = Path.GetFileNameWithoutExtension(include.Replace('\\', '/'));
                        if (!string.IsNullOrWhiteSpace(name) && !refs.Contains(name, StringComparer.OrdinalIgnoreCase))
                        {
                            refs.Add(name);
                        }
                    }
                }
            }
        }
        catch { }
        return refs;
    }

    private static bool MatchesTargetFrameworkConditions(XElement element, string? selectedTargetFramework)
    {
        for (XElement? cur = element; cur is not null; cur = cur.Parent)
        {
            var cond = cur.Attribute("Condition")?.Value;
            if (!string.IsNullOrWhiteSpace(cond) &&
                !EvaluateTargetFrameworkCondition(cond, selectedTargetFramework))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EvaluateTargetFrameworkCondition(string condition, string? tfm)
    {
        var expr = StripOuterParentheses(condition.Trim());
        if (string.IsNullOrWhiteSpace(expr))
        {
            return true;
        }

        var orParts = SplitTopLevelLogicalOperator(expr, "Or");
        if (orParts.Count > 1)
        {
            return orParts.Any(part => EvaluateTargetFrameworkCondition(part, tfm));
        }

        var andParts = SplitTopLevelLogicalOperator(expr, "And");
        if (andParts.Count > 1)
        {
            return andParts.All(part => EvaluateTargetFrameworkCondition(part, tfm));
        }

        if (expr.Length > 2 && expr[0] == '!')
        {
            var rest = expr[1..].Trim();
            if (rest.StartsWith('(') && HasMatchingOuterParentheses(rest))
            {
                return !EvaluateTargetFrameworkCondition(rest[1..^1], tfm);
            }
        }

        return EvaluateSingleTfmConditionTerm(expr, tfm);
    }

    private static string StripOuterParentheses(string expr)
    {
        var current = expr.Trim();
        while (HasMatchingOuterParentheses(current))
        {
            current = current[1..^1].Trim();
        }
        return current;
    }

    private static bool HasMatchingOuterParentheses(string expr)
    {
        if (expr.Length < 2 || expr[0] != '(' || expr[^1] != ')') return false;
        var depth = 0;
        var inQuote = false;
        for (var i = 0; i < expr.Length; i++)
        {
            var c = expr[i];
            if (c == '\'') { inQuote = !inQuote; continue; }
            if (inQuote) continue;
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0 && i < expr.Length - 1) return false;
            }
        }
        return depth == 0;
    }

    private static List<string> SplitTopLevelLogicalOperator(string expr, string op)
    {
        var parts = new List<string>();
        var depth = 0;
        var inQuote = false;
        var lastSplit = 0;
        for (var i = 0; i < expr.Length; i++)
        {
            var c = expr[i];
            if (c == '\'') { inQuote = !inQuote; continue; }
            if (inQuote) continue;
            if (c == '(') { depth++; continue; }
            if (c == ')') { if (depth > 0) depth--; continue; }

            if (depth == 0 && i > 0 && i + op.Length < expr.Length &&
                expr.AsSpan(i, op.Length).Equals(op.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                var before = expr[i - 1];
                var after = expr[i + op.Length];
                if ((char.IsWhiteSpace(before) || before == ')') &&
                    (char.IsWhiteSpace(after) || after == '(' || after == '!' || after == '\''))
                {
                    parts.Add(expr[lastSplit..i].Trim());
                    i += op.Length - 1;
                    lastSplit = i + 1;
                }
            }
        }
        if (parts.Count > 0) parts.Add(expr[lastSplit..].Trim());
        return parts;
    }

    private static bool EvaluateSingleTfmConditionTerm(string term, string? tfm)
    {
        term = StripOuterParentheses(term);
        if (term.Equals("false", StringComparison.OrdinalIgnoreCase) || term.Equals("'false'", StringComparison.OrdinalIgnoreCase)) return false;
        if (term.Equals("true", StringComparison.OrdinalIgnoreCase) || term.Equals("'true'", StringComparison.OrdinalIgnoreCase)) return true;

        if (!term.Contains("$(", StringComparison.Ordinal))
        {
            var literalEq = System.Text.RegularExpressions.Regex.Match(term, @"^'([^']*)'\s*(==|!=)\s*'([^']*)'$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (literalEq.Success)
            {
                var eq = string.Equals(literalEq.Groups[1].Value, literalEq.Groups[3].Value, StringComparison.OrdinalIgnoreCase);
                return literalEq.Groups[2].Value == "==" ? eq : !eq;
            }
            return true;
        }

        if (string.IsNullOrWhiteSpace(tfm) || !term.Contains("TargetFramework", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var eqMatch = System.Text.RegularExpressions.Regex.Match(term, @"^'?\$\(TargetFramework\)'?\s*(==|!=)\s*'([^']*)'$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (eqMatch.Success)
        {
            var eq = string.Equals(tfm, eqMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            return eqMatch.Groups[1].Value == "==" ? eq : !eq;
        }

        var revMatch = System.Text.RegularExpressions.Regex.Match(term, @"^'([^']*)'\s*(==|!=)\s*'?\$\(TargetFramework\)'?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revMatch.Success)
        {
            var eq = string.Equals(tfm, revMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            return revMatch.Groups[2].Value == "==" ? eq : !eq;
        }

        var idMatch = System.Text.RegularExpressions.Regex.Match(term, @"^'?\$\(TargetFrameworkIdentifier\)'?\s*(==|!=)\s*'([^']*)'$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (idMatch.Success && GetIlTargetFrameworkIdentifier(tfm) is { } tfmId)
        {
            var eq = string.Equals(tfmId, idMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            return idMatch.Groups[1].Value == "==" ? eq : !eq;
        }

        var revIdMatch = System.Text.RegularExpressions.Regex.Match(term, @"^'([^']*)'\s*(==|!=)\s*'?\$\(TargetFrameworkIdentifier\)'?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revIdMatch.Success && GetIlTargetFrameworkIdentifier(tfm) is { } revTfmId)
        {
            var eq = string.Equals(revTfmId, revIdMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            return revIdMatch.Groups[2].Value == "==" ? eq : !eq;
        }

        var swMatch = System.Text.RegularExpressions.Regex.Match(term, @"^(!)?\s*'?\$\(TargetFramework\.StartsWith\('([^']+)'\)\)'?(?:\s*(==|!=)\s*'?(true|false)'?)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (swMatch.Success)
        {
            var res = tfm.StartsWith(swMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            if (swMatch.Groups[1].Success) res = !res;
            if (swMatch.Groups[3].Success)
            {
                var exp = swMatch.Groups[4].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                res = swMatch.Groups[3].Value == "==" ? res == exp : res != exp;
            }
            return res;
        }

        var compatMatch = System.Text.RegularExpressions.Regex.Match(term, @"^(!)?\s*'?\$\(\[MSBuild\]::IsTargetFrameworkCompatible\('?\$\(TargetFramework\)'?\s*,\s*'([^']+)'\)\)'?(?:\s*(==|!=)\s*'?(true|false)'?)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (compatMatch.Success)
        {
            var res = IsIlTfmCompatible(tfm, compatMatch.Groups[2].Value);
            if (compatMatch.Groups[1].Success) res = !res;
            if (compatMatch.Groups[3].Success)
            {
                var exp = compatMatch.Groups[4].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
                res = compatMatch.Groups[3].Value == "==" ? res == exp : res != exp;
            }
            return res;
        }

        return true;
    }

    private static string? GetIlTargetFrameworkIdentifier(string tfm)
    {
        var parsed = ParseIlTfmVersion(tfm);
        return parsed?.Family switch
        {
            "net" => ".NETCoreApp",
            "netstandard" => ".NETStandard",
            "netfx" => ".NETFramework",
            _ => null
        };
    }

    private static bool IsIlTfmCompatible(string actualTfm, string requiredTfm)
    {
        var a = ParseIlTfmVersion(actualTfm);
        var r = ParseIlTfmVersion(requiredTfm);
        if (a is null || r is null) return true;
        if (a.Value.Family == r.Value.Family) return a.Value.Version >= r.Value.Version;
        if (a.Value.Family == "net" && r.Value.Family == "netstandard")
        {
            if (r.Value.Version >= new Version(2, 1))
                return a.Value.Version >= new Version(3, 0);
            if (r.Value.Version >= new Version(2, 0))
                return a.Value.Version >= new Version(2, 0);
            return true;
        }
        if (a.Value.Family == "netfx" && r.Value.Family == "netstandard")
        {
            if (r.Value.Version >= new Version(2, 1)) return false;
            if (r.Value.Version >= new Version(2, 0)) return a.Value.Version >= new Version(4, 6, 1);
            if (r.Value.Version >= new Version(1, 4)) return a.Value.Version >= new Version(4, 6, 1);
            if (r.Value.Version >= new Version(1, 3)) return a.Value.Version >= new Version(4, 6, 0);
            if (r.Value.Version >= new Version(1, 2)) return a.Value.Version >= new Version(4, 5, 1);
            return a.Value.Version >= new Version(4, 5, 0);
        }
        return false;
    }

    private static (string Family, Version Version)? ParseIlTfmVersion(string tfm)
    {
        var baseTfm = tfm.Split('-')[0].Trim().ToLowerInvariant();
        if (baseTfm.StartsWith("netstandard", StringComparison.Ordinal) &&
            Version.TryParse(baseTfm["netstandard".Length..], out var nsVer))
            return ("netstandard", nsVer);
        if (baseTfm.StartsWith("netcoreapp", StringComparison.Ordinal) &&
            Version.TryParse(baseTfm["netcoreapp".Length..], out var ncVer))
            return ("net", ncVer);
        if (baseTfm.StartsWith("net", StringComparison.Ordinal))
        {
            var rest = baseTfm[3..];
            if (rest.Contains('.') && Version.TryParse(rest, out var modernVer))
                return ("net", modernVer);
            if (rest.Length >= 2 && rest.All(char.IsDigit))
                return ("netfx", new Version(rest[0] - '0', rest[1] - '0', rest.Length > 2 ? rest[2] - '0' : 0));
        }
        return null;
    }

    private static HashSet<string> DetectIlTestSupportProjects(
        Dictionary<string, string> pathByName,
        Dictionary<string, List<string>> refsByName,
        HashSet<string> directTestProjects)
    {
        var testSupport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, filePath) in pathByName)
        {
            if (directTestProjects.Contains(name) || IsBenchmarkProjectName(name) || IsSampleOrExampleProjectName(name)) continue;
            var normalized = filePath.Replace('\\', '/');
            var inSrc = normalized.Contains("/src/", StringComparison.OrdinalIgnoreCase) ||
                        normalized.StartsWith("src/", StringComparison.OrdinalIgnoreCase);
            var hasExplicitTestsSegment =
                name.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".Test.", StringComparison.OrdinalIgnoreCase);
            if (hasExplicitTestsSegment || (!inSrc && IsTestSupportProjectName(name)))
            {
                testSupport.Add(name);
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            var testOrSupport = new HashSet<string>(directTestProjects, StringComparer.OrdinalIgnoreCase);
            testOrSupport.UnionWith(testSupport);

            var refByTest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var refByProd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, refs) in refsByName)
            {
                var isTestSide = testOrSupport.Contains(name);
                foreach (var r in refs)
                {
                    if (isTestSide) refByTest.Add(r);
                    else refByProd.Add(r);
                }
            }

            foreach (var (name, filePath) in pathByName)
            {
                if (testOrSupport.Contains(name)) continue;
                var normalized = filePath.Replace('\\', '/');
                var inTestsDir = normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase) ||
                                 normalized.Contains("/test/", StringComparison.OrdinalIgnoreCase) ||
                                 normalized.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
                                 normalized.StartsWith("test/", StringComparison.OrdinalIgnoreCase);
                if (refByTest.Contains(name) && !refByProd.Contains(name) && inTestsDir)
                {
                    if (testSupport.Add(name)) changed = true;
                }
            }
        }
        return testSupport;
    }

    private static bool IsBenchmarkProjectName(string name) =>
        name.Contains(".Benchmark", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Benchmark", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Benchmarks", StringComparison.OrdinalIgnoreCase);

    private static bool IsSampleOrExampleProjectName(string name) =>
        name.StartsWith("Sample.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Samples.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Example.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Examples.", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Sample", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Samples", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Example", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Examples", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Sample", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Samples", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Example", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Examples", StringComparison.OrdinalIgnoreCase);

    private static (bool IsReusableLibrary, bool IsPackAsTool) ReadIlPackagingMetadata(
        string projectName,
        string relProjectPath,
        string outputKind,
        string csprojPath,
        string? selectedTfm)
    {
        bool? effectiveIsPackable = null;
        bool? localIsPackable = null;
        var effectiveGenPkg = false;
        var localGenPkg = false;
        var packAsTool = false;
        string? packageId = null;
        string? packageTags = null;

        try
        {
            var localDocs = LoadCsprojDocumentsWithImports(csprojPath);
            var combined = LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(csprojPath);
            // combined places localDocs first followed by nearest->outermost Directory.Build.props;
            // reverse ancestor props so MSBuild last-wins evaluation lets .csproj override Directory.Build.props.
            var ancestorDocs = combined.Skip(localDocs.Count).Reverse().ToList();
            var orderedAll = new List<(string FilePath, XDocument Doc)>(combined.Count);
            orderedAll.AddRange(ancestorDocs);
            orderedAll.AddRange(localDocs);

            string? ReadLastProp(IEnumerable<(string FilePath, XDocument Doc)> docs, string propName) =>
                docs.SelectMany(d => d.Doc.Descendants())
                    .Where(e => e.Name.LocalName == propName && MatchesTargetFrameworkConditions(e, selectedTfm))
                    .Select(e => e.Value?.Trim())
                    .LastOrDefault(v => !string.IsNullOrWhiteSpace(v));

            static bool? ParseNullableBool(string? raw) =>
                string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
                    ? true
                    : string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)
                        ? false
                        : null;

            effectiveIsPackable = ParseNullableBool(ReadLastProp(orderedAll, "IsPackable"));
            localIsPackable = ParseNullableBool(ReadLastProp(localDocs, "IsPackable"));
            effectiveGenPkg = string.Equals(ReadLastProp(orderedAll, "GeneratePackageOnBuild"), "true", StringComparison.OrdinalIgnoreCase);
            localGenPkg = string.Equals(ReadLastProp(localDocs, "GeneratePackageOnBuild"), "true", StringComparison.OrdinalIgnoreCase);
            packAsTool = string.Equals(ReadLastProp(orderedAll, "PackAsTool"), "true", StringComparison.OrdinalIgnoreCase);
            packageId = ReadLastProp(orderedAll, "PackageId");
            packageTags = ReadLastProp(orderedAll, "PackageTags");
        }
        catch
        {
            // Ignore malformed csproj XML
        }

        var isReusable = false;
        if (string.Equals(outputKind, "DynamicallyLinkedLibrary", StringComparison.OrdinalIgnoreCase))
        {
            if (localGenPkg && localIsPackable != false)
            {
                isReusable = true;
            }
            else if (effectiveIsPackable != false &&
                     (effectiveIsPackable == true ||
                      effectiveGenPkg ||
                      !string.IsNullOrWhiteSpace(packageId) ||
                      !string.IsNullOrWhiteSpace(packageTags)))
            {
                isReusable = true;
            }
            else
            {
                var normRel = relProjectPath.Replace('\\', '/');
                isReusable =
                    normRel.StartsWith("../", StringComparison.Ordinal) ||
                    normRel.StartsWith("vendor/", StringComparison.OrdinalIgnoreCase) ||
                    normRel.Contains("/vendor/", StringComparison.OrdinalIgnoreCase) ||
                    projectName.EndsWith(".Abstractions", StringComparison.OrdinalIgnoreCase) ||
                    projectName.EndsWith(".Contracts", StringComparison.OrdinalIgnoreCase) ||
                    projectName.EndsWith(".Sdk", StringComparison.OrdinalIgnoreCase) ||
                    projectName.EndsWith(".Primitives", StringComparison.OrdinalIgnoreCase);
            }
        }

        return (isReusable, packAsTool);
    }

    private static bool IsBuildAutomationProjectName(string name) =>
        name.Equals("_build", StringComparison.OrdinalIgnoreCase);

    private static bool IsBuildAutomationPackageName(string pkg) =>
        pkg.Equals("Nuke.Common", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("Nuke.Common.", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("Cake.Frosting", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("Cake.Frosting.", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("Cake.Core", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("Cake.Core.", StringComparison.OrdinalIgnoreCase);

    private static bool IsAuxiliaryProject(string name, string csprojPath, string? rootDir)
    {
        if (IsBenchmarkProjectName(name) ||
            IsBuildAutomationProjectName(name) ||
            IsSampleOrExampleProjectName(name))
        {
            return true;
        }

        try
        {
            var docs = LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(csprojPath);
            var hasAuxiliaryPkg = docs
                .SelectMany(d => d.Doc.Descendants())
                .Where(e => e.Name.LocalName == "PackageReference")
                .Select(e => e.Attribute("Include")?.Value)
                .Any(pkg => !string.IsNullOrWhiteSpace(pkg) &&
                            (pkg.Equals("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase) ||
                             pkg.StartsWith("BenchmarkDotNet.", StringComparison.OrdinalIgnoreCase) ||
                             IsBuildAutomationPackageName(pkg)));
            if (hasAuxiliaryPkg)
            {
                return true;
            }

            var hasNukeRootDir = docs
                .Where(d => !Path.GetFileName(d.FilePath).Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase))
                .SelectMany(d => d.Doc.Descendants())
                .Any(e => e.Name.LocalName == "NukeRootDirectory" &&
                          !string.IsNullOrWhiteSpace(e.Value));
            if (hasNukeRootDir)
            {
                return true;
            }
        }
        catch
        {
            // Ignore malformed csproj XML
        }

        if (string.IsNullOrWhiteSpace(csprojPath))
        {
            return false;
        }

        string relPath;
        try
        {
            relPath = !string.IsNullOrWhiteSpace(rootDir)
                ? Path.GetRelativePath(rootDir, csprojPath).Replace('\\', '/')
                : csprojPath.Replace('\\', '/');
        }
        catch
        {
            relPath = csprojPath.Replace('\\', '/');
        }

        if (relPath.StartsWith("../", StringComparison.Ordinal))
        {
            return false;
        }

        var inSrc = relPath.Contains("/src/", StringComparison.OrdinalIgnoreCase) ||
                    relPath.StartsWith("src/", StringComparison.OrdinalIgnoreCase);
        var segments = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var seg = segments[i];
            if (seg.Equals("benchmarks", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("benchmark", StringComparison.OrdinalIgnoreCase) ||
                seg.Equals("_build", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!inSrc &&
                (seg.Equals("sandbox", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("sandboxes", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("samples", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("sample", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("examples", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("example", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("build", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
                 seg.Equals("test", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDirectTestProjectName(string name) =>
        name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".IntegrationTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".FunctionalTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".EndToEndTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Specs", StringComparison.OrdinalIgnoreCase);

    private static bool IsTestSupportProjectName(string name) =>
        name.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".Test.", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestSupport", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Testing", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestHelpers", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestUtilities", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestFixtures", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestUtils", StringComparison.OrdinalIgnoreCase);

    private static bool IsTestProjectName(string name) =>
        IsDirectTestProjectName(name) || IsTestSupportProjectName(name) || IsBenchmarkProjectName(name) || IsSampleOrExampleProjectName(name);

    private static bool IsTestAttributeName(string attrName) =>
        attrName is "FactAttribute" or "TheoryAttribute" or "TestAttribute" or "TestCaseAttribute" or "TestMethodAttribute" or "DataTestMethodAttribute";

    private static bool IsBenchmarkAttributeName(string attrName) =>
        attrName is "BenchmarkAttribute" or "GlobalSetupAttribute" or "GlobalCleanupAttribute" or "IterationSetupAttribute" or "IterationCleanupAttribute";

    private static bool IsEndpointAttributeName(string attrName) =>
        attrName is "HttpGetAttribute" or "HttpPostAttribute" or "HttpPutAttribute" or "HttpDeleteAttribute" or "HttpPatchAttribute" or
                    "HttpHeadAttribute" or "HttpOptionsAttribute" or "AcceptVerbsAttribute" or "RouteAttribute" or
                    "McpServerToolAttribute" or "McpServerPromptAttribute" or "McpServerResourceAttribute";

    private static string MakeRelativePath(string rootDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        var normalized = path.Replace('\\', '/');
        // Strip Roslyn deterministic / SourceLink path-map prefixes (e.g. "/_/src/Foo.cs" or "/_1/src/Foo.cs")
        if (normalized.StartsWith("/_/", StringComparison.Ordinal))
        {
            return normalized[3..];
        }
        if (normalized.StartsWith("/_", StringComparison.Ordinal))
        {
            var nextSlash = normalized.IndexOf('/', 2);
            if (nextSlash > 2 && normalized.AsSpan(2, nextSlash - 2).ToString().All(char.IsAsciiDigit))
            {
                return normalized[(nextSlash + 1)..];
            }
        }
        try { return Path.GetRelativePath(rootDir, path).Replace('\\', '/'); }
        catch { return normalized; }
    }

    private sealed class ExtractionContext(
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

    private sealed class FoldedMethodContribution
    {
        public int ExtraComplexity { get; set; }
        public List<(SourceLocation? Loc, int Lines)> Locations { get; } = [];
        public List<(EntityHandle Token, DependencyKind Kind)> IlReferences { get; } = [];
        public HashSet<string> LocalFields { get; } = new(StringComparer.Ordinal);
        public HashSet<string> LocalMethods { get; } = new(StringComparer.Ordinal);
    }

    private sealed class TypeStatsAccumulator(int initialMemberCount)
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

    private sealed class LoadedAssembly(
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
}

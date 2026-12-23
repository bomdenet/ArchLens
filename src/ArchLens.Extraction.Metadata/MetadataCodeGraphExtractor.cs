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
        var discovery = MetadataAssemblyDiscovery.DiscoverAssemblies(fullTarget, options, diagnostics);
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
                    var resolvedTfm = MetadataAssemblyDiscovery.ResolveAssemblyTargetFramework(asm.Reader, asm.InferredTfm);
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
                            var ifaceId = MetadataTypeClassifier.DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(asm.Reader, asm.Reader.GetInterfaceImplementation(ih).Interface), fileLocalRawToCanonical);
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
                    if (MetadataTypeClassifier.ShouldSkipType(asm, td, options.IncludeGeneratedCode, generatedPathCache, rootDir))
                    {
                        var rawName = asm.Reader.GetString(td.Name);
                        if (rawName != "<Module>") excludedSyntheticCount++;
                        continue;
                    }

                    var rawTypeId = MetadataTypeClassifier.GetCanonicalTypeId(asm, th, td, asm.ProjectName, rootDir);
                    var typeId = collidingTypeIds.Contains(rawTypeId) ? $"{asm.ProjectName}::{rawTypeId}" : rawTypeId;
                    knownTypeIds.Add(typeId);

                    if (td.IsNested)
                    {
                        var declHandle = td.GetDeclaringType();
                        if (!declHandle.IsNil)
                        {
                            var declTd = asm.Reader.GetTypeDefinition(declHandle);
                            var rawDeclId = MetadataTypeClassifier.GetCanonicalTypeId(asm, declHandle, declTd, asm.ProjectName, rootDir);
                            var declId = collidingTypeIds.Contains(rawDeclId) ? $"{asm.ProjectName}::{rawDeclId}" : rawDeclId;
                            enclosingTypeByTypeId[typeId] = declId;
                        }
                    }

                    if (options.IncludeMethods)
                    {
                        var isDelegate = MetadataTypeClassifier.DetermineTypeKind(asm.Reader, td) == ModelTypeKind.Delegate;
                        foreach (var mh in td.GetMethods())
                        {
                            var md = asm.Reader.GetMethodDefinition(mh);
                            if (MetadataTypeClassifier.IsTrackableMethod(asm.Reader, md, isDelegate))
                            {
                                var mId = MetadataTokenResolver.FormatMethodDefinitionId(asm.Reader, typeId, md, out var mName, out var gCount, out var pCount, td);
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
            ? MetadataTypeClassifier.MakeRelativePath(ctx.RootDir, csprojFilePath)
            : MetadataTypeClassifier.MakeRelativePath(ctx.RootDir, asm.FilePath);
        // Modern .NET executables are .dlls with a non-zero CorHeader entry point token!
        var hasEntryPoint = asm.PeReader.PEHeaders.IsExe ||
                            (asm.PeReader.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0) != 0;
        var outputKind = hasEntryPoint ? "ConsoleApplication" : "DynamicallyLinkedLibrary";
        var tfm = MetadataAssemblyDiscovery.ResolveAssemblyTargetFramework(reader, asm.InferredTfm);
        MetadataAttributeReader.CollectAssemblyCustomAttributes(reader, $"project:{projectName}", ctx);

        var emittedTypeCount = 0;
        var sourceDocuments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var th in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(th);
            if (MetadataTypeClassifier.ShouldSkipType(asm, td, ctx.Options.IncludeGeneratedCode, ctx.GeneratedPathCache, ctx.RootDir))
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
                             !MetadataTypeClassifier.IsSystemPolyfillType(asm, td, skippedNs, skippedName, ctx.GeneratedPathCache, ctx.RootDir))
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
            var (isReusableLib, isPackAsTool) = MetadataAssemblyDiscovery.ReadIlPackagingMetadata(projectName, relProjectPath, outputKind, csprojFilePath, tfm);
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
            catch { }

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
                    MetadataTokenResolver.RecordIlTokenTypeReference(reader, token, RecordTypeRef);
                }
            }
            catch { }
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
        var isSyntheticTopLevel = MetadataTypeClassifier.IsSynthesizedTopLevelProgram(reader, td);
        var fullName = MetadataTypeClassifier.GetCanonicalTypeId(asm, th, td, projectName, ctx.RootDir);
        var typeId = ctx.CollidingTypeIds.Contains(fullName) ? $"{projectName}::{fullName}" : fullName;
        var rawTypeName = reader.GetString(td.Name);
        var simpleName = MetadataTypeClassifier.TryDemangleFileLocalSegment(rawTypeName, out var demangledSimple, out _, out _)
            ? MetadataNameFormatter.GetSimpleTypeName(demangledSimple)
            : MetadataNameFormatter.GetSimpleTypeName(rawTypeName);
        var ns = isSyntheticTopLevel ? projectName : MetadataTypeClassifier.ResolveNamespace(reader, td);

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

        var typeKind = MetadataTypeClassifier.DetermineTypeKind(reader, td);
        var isStatic = td.Attributes.HasFlag(TypeAttributes.Abstract) && td.Attributes.HasFlag(TypeAttributes.Sealed);
        var isAbstract = !isStatic && (td.Attributes.HasFlag(TypeAttributes.Abstract) || typeKind == ModelTypeKind.Interface);
        var accessibility = MetadataTypeClassifier.MapTypeAccessibility(td.Attributes);
        var structuralKey = MetadataNameFormatter.ComputeGenericStructuralKey(typeId);

        var stats = new TypeStatsAccumulator(typeKind == ModelTypeKind.Delegate ? 0 : td.GetFields().Count + td.GetProperties().Count + td.GetEvents().Count);
        var baseTypesList = MetadataTypeMemberExtractor.ExtractTypeHierarchyAndAttributes(reader, td, typeId, ctx, out var typeAttrNames);
        MetadataTypeMemberExtractor.ExtractFieldPropertyEventSignatures(reader, td, typeId, ctx);

        string? baseTypeStructuralKey = null;
        string? baseTypeFormattedId = null;
        if (!td.BaseType.IsNil)
        {
            var baseName = MetadataTypeClassifier.DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, td.BaseType), ctx.FileLocalRawToCanonical);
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
            var smName = MetadataCompilerGeneratedFolder.TryGetStateMachineNestedTypeName(reader, md);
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
                    declTypeName is not null ? MetadataTypeClassifier.DemangleFileLocalTypeId(declTypeName, ctx.FileLocalRawToCanonical) : string.Empty,
                    mi.MethodDeclaration);
            }
        }

        var implementedInterfaceIds = new List<string>();
        foreach (var ih in td.GetInterfaceImplementations())
        {
            var ifaceId = MetadataTypeClassifier.DemangleFileLocalTypeId(MetadataNameFormatter.FormatEntityHandleType(reader, reader.GetInterfaceImplementation(ih).Interface), ctx.FileLocalRawToCanonical);
            if (!string.IsNullOrEmpty(ifaceId)) implementedInterfaceIds.Add(ifaceId);
        }

        // Pre-fold compiler-generated nested async/iterator state machines (<Method>d__N) & lambda closures (<>c*)
        var foldedHelpers = MetadataCompilerGeneratedFolder.FoldCompilerGeneratedNestedTypes(
            asm, th, td, typeId, structuralKey, baseTypeStructuralKey, ctx, stats, sourceDocuments,
            attributedStateMachineTypes, out var foldedByStateMachineType);

        // Pre-fold direct compiler-generated local functions & lambdas declared on the owning type
        // (e.g. <<Main>$>g__Helper|0_0, <Method>g__Local|1_0, <Method>b__0_0) so their CC, LCOM4 refs,
        // and call edges are folded into their enclosing method before skipping them as standalone nodes.
        MetadataCompilerGeneratedFolder.FoldDirectCompilerGeneratedMethods(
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
            MetadataTypeMemberExtractor.ProcessMethod(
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
            : MetadataTypeMemberExtractor.ComputeIlLcom4(instanceMethodRefs, propertyAccessorLinks, hasObservedInstanceState);

        var isDataType = typeKind == ModelTypeKind.Record ||
                         (!isStatic && !isAbstract && typeKind is ModelTypeKind.Class or ModelTypeKind.Struct &&
                          instanceMethodRefs.Count == 0 && (td.GetFields().Count > 0 || td.GetProperties().Count > 0));

        var lineCount = stats.ComputeLineCount();
        var typeMetadata = MetadataTypeMemberExtractor.BuildTypeMetadata(
            outputKind, typeKind, isAbstract, isStatic, stats,
            typeAttrNames, baseTypesList, methodAttrNames, isSyntheticTopLevel, isDataType);

        var containingTypeId = td.IsNested
            ? ctx.EnclosingTypeByTypeId.GetValueOrDefault(typeId)
              ?? MetadataTypeClassifier.GetCanonicalTypeId(asm, td.GetDeclaringType(), reader.GetTypeDefinition(td.GetDeclaringType()), projectName, ctx.RootDir)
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

}

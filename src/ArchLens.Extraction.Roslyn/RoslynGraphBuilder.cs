using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;
using ModelTypeKind = ArchLens.Model.TypeKind;


namespace ArchLens.Extraction.Roslyn;

internal static class RoslynGraphBuilder
{
    internal static async Task<List<CompiledProject>> CompileAndCollectSymbolsAsync(
        List<SelectedProject> selectedProjects,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds,
        CancellationToken cancellationToken)
    {
        var result = new List<CompiledProject>();

        foreach (var item in selectedProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compilation = await item.Project.GetCompilationAsync(cancellationToken);
            if (compilation is null)
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Warning,
                    $"Could not obtain Roslyn compilation for project '{item.NormalizedName}'.",
                    item.NormalizedName));
                continue;
            }

            // Record C# parse & semantic compile errors so uncompilable projects are never silently reported as healthy
            var syntaxErrorsRecorded = 0;
            var syntaxErrorsTotal = 0;
            foreach (var parseDiag in compilation.GetParseDiagnostics(cancellationToken))
            {
                if (parseDiag.Severity != DiagnosticSeverity.Error)
                {
                    continue;
                }
                if (!options.IncludeGeneratedCode &&
                    parseDiag.Location.SourceTree is { } errTree &&
                    GeneratedCodeClassifier.IsGeneratedSyntaxTree(errTree))
                {
                    continue;
                }
                syntaxErrorsTotal++;
                if (syntaxErrorsRecorded >= 15)
                {
                    continue;
                }

                var span = parseDiag.Location.GetLineSpan();
                var locPart = span.IsValid && !string.IsNullOrWhiteSpace(span.Path)
                    ? $" at {Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}"
                    : string.Empty;
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Error,
                    $"[{item.NormalizedName}] {parseDiag.Id}: {parseDiag.GetMessage()}{locPart}",
                    "RoslynSyntax"));
                syntaxErrorsRecorded++;
            }
            if (syntaxErrorsTotal > syntaxErrorsRecorded)
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Error,
                    $"[{item.NormalizedName}] ... ({syntaxErrorsTotal - syntaxErrorsRecorded} additional syntax error(s) omitted; total {syntaxErrorsTotal} in project)",
                    "RoslynSyntax"));
            }

            if (syntaxErrorsTotal == 0)
            {
                var compileErrorsRecorded = 0;
                var compileErrorsTotal = 0;
                foreach (var compDiag in compilation.GetDeclarationDiagnostics(cancellationToken)
                             .Concat(compilation.GetMethodBodyDiagnostics(cancellationToken)))
                {
                    if (compDiag.Severity != DiagnosticSeverity.Error ||
                        compDiag.IsWarningAsError ||
                        !compDiag.Location.IsInSource ||
                        !compDiag.Id.StartsWith("CS", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!options.IncludeGeneratedCode &&
                        compDiag.Location.SourceTree is { } errTree &&
                        GeneratedCodeClassifier.IsGeneratedSyntaxTree(errTree))
                    {
                        continue;
                    }
                    var msg = compDiag.GetMessage();
                    // Ignore WPF/XAML design-time missing InitializeComponent when obj/*.g.cs is absent
                    if (compDiag.Id == "CS0103" && msg.Contains("InitializeComponent", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    compileErrorsTotal++;
                    if (compileErrorsRecorded >= 15)
                    {
                        continue;
                    }

                    var span = compDiag.Location.GetLineSpan();
                    var locPart = span.IsValid && !string.IsNullOrWhiteSpace(span.Path)
                        ? $" at {Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}"
                        : string.Empty;
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Error,
                        $"[{item.NormalizedName}] {compDiag.Id}: {msg}{locPart}",
                        "RoslynCompiler"));
                    compileErrorsRecorded++;
                }
                if (compileErrorsTotal > compileErrorsRecorded)
                {
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Error,
                        $"[{item.NormalizedName}] ... ({compileErrorsTotal - compileErrorsRecorded} additional compiler error(s) omitted; total {compileErrorsTotal} in project)",
                        "RoslynCompiler"));
                }
            }

            var types = RoslynSymbolMetadataHelper.CollectDeclaredTypes(compilation.Assembly.GlobalNamespace, options.IncludeGeneratedCode);
            var entryPointMethod = compilation.GetEntryPoint(cancellationToken);
            if (entryPointMethod?.ContainingType is { } entryPointType &&
                RoslynSymbolMetadataHelper.IsSynthesizedTopLevelProgram(entryPointType) &&
                entryPointType.DeclaringSyntaxReferences.Length > 0 &&
                !types.Contains(entryPointType, SymbolEqualityComparer.Default))
            {
                types.Add(entryPointType);
            }

            foreach (var type in types)
            {
                knownTypeIds.Add(RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, item.NormalizedName));
                if (options.IncludeMethods)
                {
                    foreach (var method in RoslynSymbolMetadataHelper.CollectProjectMethods(type, entryPointMethod))
                    {
                        var impl = SymbolDependencyExtractor.ResolveImplementation(method);
                        var isDelegateInvoke = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
                                               SymbolEqualityComparer.Default.Equals(type.DelegateInvokeMethod, impl);
                        if (!options.IncludeGeneratedCode &&
                            !isDelegateInvoke &&
                            impl.DeclaringSyntaxReferences.Length > 0 &&
                            impl.DeclaringSyntaxReferences.All(r => GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree)) &&
                            !RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl))
                        {
                            continue;
                        }
                        knownMethodIds.Add(RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(impl, item.NormalizedName));
                    }

                    if (RoslynSymbolMetadataHelper.IsSynthesizedTopLevelProgram(type))
                    {
                        foreach (var (_, lfSymbol, _) in RoslynSymbolMetadataHelper.CollectTopLevelLocalFunctions(type, tree => compilation.GetSemanticModel(tree), options.IncludeGeneratedCode))
                        {
                            knownMethodIds.Add(RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(lfSymbol, item.NormalizedName));
                        }
                    }
                }
            }

            result.Add(new CompiledProject(item, compilation, types, entryPointMethod));
        }

        return result;
    }

    internal static async Task<(int RazorComponentCount, int? AnalyzersLoadedCount, IReadOnlyList<string>? AvailableAnalyzerCategories)> ExtractGraphElementsAsync(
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
        IReadOnlyDictionary<string, string>? extraAssemblyNameMap = null,
        List<SelectedProject>? excludedTestProjects = null,
        List<RawAnalyzerDiagnostic>? rawAnalyzerDiagnostics = null)
    {
        // Pass 2a: Extract DI registrations, Minimal API handlers, XAML UI metadata, and Razor (.razor) components across ALL projects first
        // so cross-project handlers, XAML references, and Blazor components are registered in knownTypeIds before edge extraction.
        var semanticModelsByProject = new List<Func<SyntaxTree, SemanticModel>>(compiledProjects.Count);
        var allMinimalApiHandlers = new HashSet<string>(StringComparer.Ordinal);
        var allUiEntryPoints = new HashSet<string>(StringComparer.Ordinal);
        var allXamlClasses = new HashSet<string>(StringComparer.Ordinal);
        var allXamlTypeRefs = new List<(string FromTypeId, string ToTypeId, SourceLocation Location)>();
        var allXamlEventHandlers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var allRazorComponents = new List<RazorComponentInfo>();
        var allRazorComponentIds = new HashSet<string>(StringComparer.Ordinal);
        var razorAddedCountByProject = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var assemblyAttrReferencedTypes = new HashSet<string>(StringComparer.Ordinal);
        var assemblyAttrReferencedTypesByProject = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var assemblyAttrProjectsByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var minimalApiProjectsByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var allDiWiringServicesByRegistrar = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var (selected, compilation, _, _) in compiledProjects)
        {
            var projAttrSet = new HashSet<string>(StringComparer.Ordinal);
            RoslynSymbolMetadataHelper.CollectAssemblyAttributeReferencedTypes(compilation, projAttrSet);
            assemblyAttrReferencedTypes.UnionWith(projAttrSet);
            if (projAttrSet.Count > 0)
            {
                assemblyAttrReferencedTypesByProject[selected.NormalizedName] = projAttrSet;
                foreach (var target in projAttrSet)
                {
                    if (!assemblyAttrProjectsByTarget.TryGetValue(target, out var projs))
                    {
                        projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        assemblyAttrProjectsByTarget[target] = projs;
                    }
                    projs.Add(selected.NormalizedName);
                }
            }
        }

        foreach (var (selected, compilation, _, _) in compiledProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var semanticModels = new Dictionary<SyntaxTree, SemanticModel>();
            SemanticModel GetSemanticModel(SyntaxTree tree)
            {
                if (!semanticModels.TryGetValue(tree, out var sm))
                {
                    sm = compilation.GetSemanticModel(tree);
                    semanticModels[tree] = sm;
                }
                return sm;
            }

            semanticModelsByProject.Add(GetSemanticModel);
            var (projDiRegs, minimalApiHandlers, wiringByRegistrar) = DiRegistrationExtractor.Extract(
                compilation, selected.NormalizedName, rootDir, GetSemanticModel, options.IncludeGeneratedCode);
            diRegistrations.AddRange(projDiRegs);
            allMinimalApiHandlers.UnionWith(minimalApiHandlers);
            foreach (var h in minimalApiHandlers)
            {
                if (!minimalApiProjectsByTarget.TryGetValue(h, out var projs))
                {
                    projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    minimalApiProjectsByTarget[h] = projs;
                }
                projs.Add(selected.NormalizedName);
            }
            foreach (var (regId, svcSet) in wiringByRegistrar)
            {
                if (!allDiWiringServicesByRegistrar.TryGetValue(regId, out var combined))
                {
                    combined = new HashSet<string>(StringComparer.Ordinal);
                    allDiWiringServicesByRegistrar[regId] = combined;
                }
                combined.UnionWith(svcSet);
            }

            var xamlScan = XamlMetadataScanner.ScanProjectDirectory(selected.Project.FilePath, rootDir, selected.NormalizedName);
            allUiEntryPoints.UnionWith(xamlScan.UiEntryPointTypeIds);
            allXamlClasses.UnionWith(xamlScan.XamlClassTypeIds);
            allXamlTypeRefs.AddRange(xamlScan.TypeReferences);
            foreach (var (xamlTypeId, handlers) in xamlScan.EventHandlerNamesByTypeId)
            {
                if (!allXamlEventHandlers.TryGetValue(xamlTypeId, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    allXamlEventHandlers[xamlTypeId] = set;
                }
                set.UnionWith(handlers);
            }

            var meta = selected.Project.FilePath is not null && projectMetaByPath.TryGetValue(selected.Project.FilePath, out var pm)
                ? pm
                : null;
            var outputKind = compilation.Options.OutputKind.ToString();
            var projectGlobalUsings = RoslynTypeGraphExtractor.CollectProjectGlobalUsings(compilation);
            var razorScan = RazorMetadataScanner.ScanProjectDirectory(
                selected.Project.FilePath, selected.NormalizedName, meta?.RootNamespace, outputKind, rootDir, projectGlobalUsings);
            foreach (var comp in razorScan.Components)
            {
                allRazorComponents.Add(comp);
                allRazorComponentIds.Add(comp.TypeId);
                if (comp.IsEntryPoint)
                {
                    allUiEntryPoints.Add(comp.TypeId);
                }

                if (knownTypeIds.Add(comp.TypeId))
                {
                    razorAddedCountByProject[selected.NormalizedName] =
                        razorAddedCountByProject.GetValueOrDefault(selected.NormalizedName) + 1;
                }
            }
        }

        foreach (var (fromId, toId, loc) in allXamlTypeRefs)
        {
            if ((knownTypeIds.Contains(fromId) || fromId.StartsWith("project:", StringComparison.Ordinal)) &&
                knownTypeIds.Contains(toId) &&
                !string.Equals(fromId, toId, StringComparison.Ordinal))
            {
                SymbolDependencyExtractor.AddEdge(edgeAggregator, fromId, toId, DependencyKind.TypeReference, loc);
            }
        }

        var emittedRoslynTypeIds = new HashSet<string>(StringComparer.Ordinal);
        var distinctAnalyzerTypes = new HashSet<Type>();
        var distinctAnalyzerCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pre-collect cross-type method/constructor calls made inside property/event bodies and field initializers
        // plus Roslyn method calls targeting .razor component methods (e.g. `_chatPanel.ScrollToBottomAsync()` from `.razor.cs`).
        var calledFromMemberBodyByTarget = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var razorMethodCallersFromRoslyn = new Dictionary<(string TargetTypeId, string MethodName), HashSet<string>>();

        var razorHybridTypeSymbols = new Dictionary<string, (INamedTypeSymbol Type, Func<SyntaxTree, SemanticModel> GetModel)>(StringComparer.Ordinal);
        var loadedProjectNameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var compiledNameByFullPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Seed with preserved unaffected projects during incremental updates so direct <ProjectReference>
        // edges to unchanged projects are never dropped as transitive.
        foreach (var preservedProj in projectInfos)
        {
            if (string.IsNullOrWhiteSpace(preservedProj.Name)) continue;
            loadedProjectNameMap[preservedProj.Name] = preservedProj.Name;
            if (!string.IsNullOrWhiteSpace(preservedProj.FilePath))
            {
                try
                {
                    var fullPreserved = Path.IsPathRooted(preservedProj.FilePath)
                        ? Path.GetFullPath(preservedProj.FilePath)
                        : Path.GetFullPath(Path.Combine(rootDir, preservedProj.FilePath));
                    compiledNameByFullPath[fullPreserved] = preservedProj.Name;
                }
                catch
                {
                    // Ignore malformed path
                }
            }
        }
        var compiledNameByProjectId = compiledProjects.ToDictionary(c => c.Selected.Project.Id, c => c.Selected.NormalizedName);
        foreach (var c in compiledProjects)
        {
            loadedProjectNameMap[c.Selected.NormalizedName] = c.Selected.NormalizedName;
            if (!string.IsNullOrWhiteSpace(c.Selected.Project.FilePath))
            {
                compiledNameByFullPath[Path.GetFullPath(c.Selected.Project.FilePath)] = c.Selected.NormalizedName;
            }
        }

        var projectsByRawType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var projectNameByAssemblyName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (extraAssemblyNameMap is not null)
        {
            foreach (var (asmName, projName) in extraAssemblyNameMap)
            {
                if (!string.IsNullOrWhiteSpace(asmName) && !string.IsNullOrWhiteSpace(projName))
                {
                    projectNameByAssemblyName.TryAdd(asmName, projName);
                }
            }
        }

        // Seed preserved projects' custom <AssemblyName> -> ProjectName mappings so cross-project edges
        // to colliding types in unchanged projects resolve accurately during warm/cold incremental updates.
        foreach (var preservedProj in projectInfos)
        {
            if (string.IsNullOrWhiteSpace(preservedProj.Name)) continue;
            projectNameByAssemblyName.TryAdd(preservedProj.Name, preservedProj.Name);
            if (!string.IsNullOrWhiteSpace(preservedProj.FilePath))
            {
                try
                {
                    var fullPreserved = Path.IsPathRooted(preservedProj.FilePath)
                        ? Path.GetFullPath(preservedProj.FilePath)
                        : Path.GetFullPath(Path.Combine(rootDir, preservedProj.FilePath));
                    CsprojMetadata? preservedMeta = null;
                    if (!projectMetaByPath.TryGetValue(fullPreserved, out preservedMeta) && File.Exists(fullPreserved))
                    {
                        preservedMeta = CsprojMetadataReader.Read(fullPreserved, preservedProj.TargetFramework);
                    }
                    if (!string.IsNullOrWhiteSpace(preservedMeta?.AssemblyName))
                    {
                        projectNameByAssemblyName.TryAdd(preservedMeta.AssemblyName, preservedProj.Name);
                    }
                }
                catch
                {
                    // Ignore malformed path
                }
            }
        }

        // Include preserved type nodes from unchanged projects during incremental updates so colliding
        // type/method IDs retain their {ProjectName}:: disambiguation prefix across warm edits.
        foreach (var preserved in nodes)
        {
            if (preserved.Kind != NodeKind.Type || string.IsNullOrWhiteSpace(preserved.ProjectName))
            {
                continue;
            }
            projectNameByAssemblyName.TryAdd(preserved.ProjectName, preserved.ProjectName);
            var sepIdx = preserved.Id.IndexOf("::", StringComparison.Ordinal);
            var rawId = sepIdx >= 0 ? preserved.Id[(sepIdx + 2)..] : preserved.Id;
            if (!projectsByRawType.TryGetValue(rawId, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                projectsByRawType[rawId] = set;
            }
            set.Add(preserved.ProjectName);
        }

        foreach (var (sel, comp, projTypes, _) in compiledProjects)
        {
            if (!string.IsNullOrWhiteSpace(comp.AssemblyName))
            {
                projectNameByAssemblyName.TryAdd(comp.AssemblyName, sel.NormalizedName);
            }
            foreach (var t in projTypes)
            {
                var rawId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(t, sel.NormalizedName);
                if (!projectsByRawType.TryGetValue(rawId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    projectsByRawType[rawId] = set;
                }
                set.Add(sel.NormalizedName);
            }
        }

        var collidingTypeIds = projectsByRawType
            .Where(kv => kv.Value.Count > 1)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (collidingTypeIds.Count > 0)
        {
            foreach (var rawId in collidingTypeIds)
            {
                knownTypeIds.Remove(rawId);
                foreach (var pName in projectsByRawType[rawId])
                {
                    knownTypeIds.Add($"{pName}::{rawId}");
                }
            }

            if (options.IncludeMethods)
            {
                foreach (var (sel, _, projTypes, epMethod) in compiledProjects)
                {
                    foreach (var t in projTypes)
                    {
                        var rawTypeId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(t, sel.NormalizedName);
                        if (!collidingTypeIds.Contains(rawTypeId))
                        {
                            continue;
                        }
                        foreach (var m in RoslynSymbolMetadataHelper.CollectProjectMethods(t, epMethod))
                        {
                            var impl = SymbolDependencyExtractor.ResolveImplementation(m);
                            var rawMethodId = RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(impl, sel.NormalizedName);
                            knownMethodIds.Remove(rawMethodId);
                            knownMethodIds.Add($"{sel.NormalizedName}::{rawMethodId}");
                        }
                    }
                }
            }
        }

        if (options.IncludeMethods)
        {
            for (var idx = 0; idx < compiledProjects.Count; idx++)
            {
                var (selected, _, types, _) = compiledProjects[idx];
                var getSemanticModel = semanticModelsByProject[idx];
                foreach (var type in types)
                {
                    var rawCallerTypeId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, selected.NormalizedName);
                    var callerTypeId = collidingTypeIds.Contains(rawCallerTypeId)
                        ? $"{selected.NormalizedName}::{rawCallerTypeId}"
                        : rawCallerTypeId;
                    var calledIds = SymbolDependencyExtractor.CollectMethodsCalledFromPropertiesAndInitializers(
                        type, knownMethodIds, getSemanticModel, collidingTypeIds, projectNameByAssemblyName);
                    foreach (var targetMethodId in calledIds)
                    {
                        if (!calledFromMemberBodyByTarget.TryGetValue(targetMethodId, out var callers))
                        {
                            callers = new HashSet<string>(StringComparer.Ordinal);
                            calledFromMemberBodyByTarget[targetMethodId] = callers;
                        }
                        callers.Add(callerTypeId);
                    }

                    if (allRazorComponentIds.Count > 0)
                    {
                        RoslynTypeGraphExtractor.CollectRoslynCallsToRazorComponents(type, callerTypeId, allRazorComponentIds, getSemanticModel, razorMethodCallersFromRoslyn);
                    }
                }
            }
        }

        var reusableLibraryProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pre-check once whether any in-solution type declares a user-defined conversion operator so
        // ExtractTypeBodyDependencies / WalkMethodBodyDependencies can skip expensive SemanticModel.GetConversion calls otherwise.
        var hasUserDefinedConversions = false;
        foreach (var (_, _, projTypes, _) in compiledProjects)
        {
            foreach (var t in projTypes)
            {
                foreach (var m in t.GetMembers())
                {
                    if (m is IMethodSymbol { MethodKind: MethodKind.Conversion })
                    {
                        hasUserDefinedConversions = true;
                        break;
                    }
                }
                if (hasUserDefinedConversions) break;
            }
            if (hasUserDefinedConversions) break;
        }

        // Pass 2b: Extract project nodes, analyzer diagnostics, types, methods, and dependencies
        for (var idx = 0; idx < compiledProjects.Count; idx++)
        {
            var (selected, compilation, types, entryPointMethod) = compiledProjects[idx];
            var getSemanticModel = semanticModelsByProject[idx];
            cancellationToken.ThrowIfCancellationRequested();
            var project = selected.Project;
            var projectName = selected.NormalizedName;
            var outputKind = compilation.Options.OutputKind.ToString();
            var isTestProject = directTestProjects.Contains(projectName);
            var isTestSupportProject = testSupportProjects.Contains(projectName);
            var baseMeta = project.FilePath is not null && projectMetaByPath.TryGetValue(project.FilePath, out var m)
                ? m
                : new CsprojMetadata(null, [], [], []);
            var meta = project.FilePath is not null && !string.IsNullOrWhiteSpace(selected.TargetFramework)
                ? CsprojMetadataReader.Read(project.FilePath, selected.TargetFramework)
                : baseMeta;

            // Collect direct <ProjectReference> declarations from the .csproj XML first so we can keep
            // circular references dropped by MSBuild AND exclude transitive references injected by MSBuild restore.
            var directXmlRefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projDirForRefs = project.FilePath is not null ? Path.GetDirectoryName(project.FilePath) : null;
            foreach (var relRef in meta.ProjectReferences)
            {
                string? canonicalRef = null;
                if (!string.IsNullOrWhiteSpace(projDirForRefs))
                {
                    try
                    {
                        var fullRefPath = Path.GetFullPath(Path.Combine(projDirForRefs, relRef.Replace('\\', Path.DirectorySeparatorChar)));
                        compiledNameByFullPath.TryGetValue(fullRefPath, out canonicalRef);
                    }
                    catch
                    {
                        // Ignore malformed relative path
                    }
                }
                if (canonicalRef is null)
                {
                    var rawRefName = Path.GetFileNameWithoutExtension(relRef.Replace('\\', '/'));
                    if (!string.IsNullOrWhiteSpace(rawRefName))
                    {
                        loadedProjectNameMap.TryGetValue(rawRefName, out canonicalRef);
                    }
                }
                if (!string.IsNullOrWhiteSpace(canonicalRef) &&
                    !string.Equals(canonicalRef, projectName, StringComparison.OrdinalIgnoreCase))
                {
                    directXmlRefNames.Add(canonicalRef);
                }
            }

            string ResolveProjectRefName(Project p)
            {
                if (compiledNameByProjectId.TryGetValue(p.Id, out var mappedById))
                {
                    return mappedById;
                }
                if (!string.IsNullOrWhiteSpace(p.FilePath) &&
                    compiledNameByFullPath.TryGetValue(Path.GetFullPath(p.FilePath), out var mappedByPath))
                {
                    return mappedByPath;
                }
                var refMeta = p.FilePath is not null && projectMetaByPath.TryGetValue(p.FilePath, out var rm) ? rm : null;
                var refTfm = CsprojMetadataReader.DetectProjectTargetFramework(p, refMeta);
                return CsprojMetadataReader.NormalizeProjectName(p.Name, refTfm);
            }

            var msbuildReferencedProjects = project.ProjectReferences
                .Select(r => project.Solution.GetProject(r.ProjectId))
                .Where(p => p is not null)
                .ToList();

            var transitiveByPeers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (project.FilePath is not null && projectMetaByPath.ContainsKey(project.FilePath))
            {
                foreach (var peer in msbuildReferencedProjects)
                {
                    foreach (var peerRef in peer!.ProjectReferences)
                    {
                        var peerTarget = peer.Solution.GetProject(peerRef.ProjectId);
                        if (peerTarget is not null)
                        {
                            transitiveByPeers.Add(ResolveProjectRefName(peerTarget));
                        }
                    }
                }
            }

            var projectRefNames = msbuildReferencedProjects
                .Select(p => ResolveProjectRefName(p!))
                .Where(refName => directXmlRefNames.Contains(refName) || !transitiveByPeers.Contains(refName))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var xmlRef in directXmlRefNames)
            {
                if (!projectRefNames.Contains(xmlRef, StringComparer.OrdinalIgnoreCase))
                {
                    projectRefNames.Add(xmlRef);
                }
            }

            var extraRazorTypes = razorAddedCountByProject.GetValueOrDefault(projectName);
            var relProjectPath = SymbolDependencyExtractor.MakeRelativePath(rootDir, project.FilePath ?? projectName);
            var isReusableLibrary = CsprojMetadataReader.IsReusableLibraryProject(projectName, relProjectPath, outputKind, meta);
            if (isReusableLibrary) reusableLibraryProjects.Add(projectName);

            projectInfos.Add(new ModelProjectInfo(
                projectName,
                relProjectPath,
                selected.TargetFramework ?? meta.TargetFramework,
                projectRefNames,
                meta.PackageReferences,
                types.Count + extraRazorTypes,
                project.Documents.Count()));

            var projMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [MetadataKeys.OutputKind] = outputKind
            };
            if (isTestProject) projMetadata[MetadataKeys.IsTestProject] = "true";
            if (isTestSupportProject) projMetadata[MetadataKeys.IsTestSupportProject] = "true";
            if (isReusableLibrary) projMetadata[MetadataKeys.IsReusableLibrary] = "true";
            if (meta.PackAsTool) projMetadata[MetadataKeys.IsPackAsTool] = "true";
            if (options.ScanTestReferences && !options.IncludeTestProjects) projMetadata[MetadataKeys.TestReferencesScanned] = "true";

            nodes.Add(new CodeNode(
                Id: $"project:{projectName}",
                Name: projectName,
                FullName: projectName,
                Kind: NodeKind.Project,
                ProjectName: projectName,
                Location: new SourceLocation(relProjectPath, 1, 1),
                Metadata: projMetadata));

            foreach (var refName in projectRefNames)
            {
                SymbolDependencyExtractor.AddEdge(edgeAggregator, $"project:{projectName}", $"project:{refName}", DependencyKind.ProjectReference, null);
            }

            if (assemblyAttrReferencedTypesByProject.TryGetValue(projectName, out var projAsmAttrTargets))
            {
                foreach (var targetTypeId in projAsmAttrTargets)
                {
                    var resolvedTarget = knownTypeIds.Contains(targetTypeId)
                        ? targetTypeId
                        : (knownTypeIds.Contains($"{projectName}::{targetTypeId}") ? $"{projectName}::{targetTypeId}" : null);
                    if (resolvedTarget is not null)
                    {
                        SymbolDependencyExtractor.AddEdge(edgeAggregator, $"project:{projectName}", resolvedTarget, DependencyKind.Attribute, null);
                    }
                }
            }

            if (options.IncludeAnalyzerDiagnostics)
            {
                var (rawDiags, loadedTypes, availableCats) = await RoslynAnalyzerRunner.RunRawAsync(
                    project, compilation, projectName, rootDir, diagnostics, cancellationToken,
                    includeGenerated: options.IncludeGeneratedCode);
                distinctAnalyzerTypes.UnionWith(loadedTypes);
                distinctAnalyzerCategories.UnionWith(availableCats);
                rawAnalyzerDiagnostics?.AddRange(rawDiags);
                analyzerDiagnostics.AddRange(RoslynAnalyzerRunner.FilterDiagnostics(
                    rawDiags, options.AnalyzerCategories, options.ElevateAnalyzerSeverity, options.AnalyzerProfile, availableCats));
            }

            foreach (var type in types)
            {
                var canonicalId = RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, projectName);
                emittedRoslynTypeIds.Add(canonicalId);
                if (allRazorComponentIds.Contains(canonicalId))
                {
                    razorHybridTypeSymbols[canonicalId] = (type, getSemanticModel);
                }
                RoslynTypeGraphExtractor.ExtractSingleType(
                    type, projectName, outputKind, isTestProject, isTestSupportProject, isReusableLibrary,
                    entryPointMethod, allMinimalApiHandlers, allUiEntryPoints, allXamlClasses, allXamlEventHandlers, allRazorComponentIds,
                    calledFromMemberBodyByTarget, allDiWiringServicesByRegistrar,
                    options, rootDir, knownTypeIds, knownMethodIds,
                    getSemanticModel, nodes, edgeAggregator, namespacesSeen,
                    collidingTypeIds, projectNameByAssemblyName, hasUserDefinedConversions);
            }
        }

        // Scan source-generated trees for calls/instantiations targeting user methods and types
        // so dead-code analysis keeps user hooks invoked by source generators (Zomp, Vogen, etc.) alive.
        var generatedCalledMethodProjects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var generatedCalledTypeProjects = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (!options.IncludeGeneratedCode)
        {
            for (var idx = 0; idx < compiledProjects.Count; idx++)
            {
                var (selected, compilation, _, _) = compiledProjects[idx];
                var (genMethods, genTypes) = SymbolDependencyExtractor.CollectUserTargetsCalledFromGeneratedTrees(
                    compilation, semanticModelsByProject[idx], knownTypeIds, knownMethodIds, projectNameByAssemblyName);
                foreach (var mid in genMethods)
                {
                    if (!generatedCalledMethodProjects.TryGetValue(mid, out var projs))
                    {
                        projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        generatedCalledMethodProjects[mid] = projs;
                    }
                    projs.Add(selected.NormalizedName);
                }
                foreach (var tid in genTypes)
                {
                    if (!generatedCalledTypeProjects.TryGetValue(tid, out var projs))
                    {
                        projs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        generatedCalledTypeProjects[tid] = projs;
                    }
                    projs.Add(selected.NormalizedName);
                }
            }
        }

        // Apply cross-project provenance metadata across all nodes (including preserved nodes during incremental runs)
        if (assemblyAttrProjectsByTarget.Count > 0 ||
            minimalApiProjectsByTarget.Count > 0 ||
            calledFromMemberBodyByTarget.Count > 0 ||
            generatedCalledMethodProjects.Count > 0 ||
            generatedCalledTypeProjects.Count > 0)
        {
            static void MergeProvenance(Dictionary<string, string> meta, string flagKey, string byKey, IEnumerable<string> sources)
            {
                var merged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (meta.TryGetValue(byKey, out var existing) && !string.IsNullOrWhiteSpace(existing))
                {
                    foreach (var part in existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        merged.Add(part);
                    }
                }
                foreach (var s in sources) merged.Add(s);
                if (merged.Count > 0)
                {
                    meta[flagKey] = "true";
                    meta[byKey] = string.Join(";", merged.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
                }
            }

            for (var i = 0; i < nodes.Count; i++)
            {
                var existing = nodes[i];
                Dictionary<string, string>? mergedMeta = null;
                Dictionary<string, string> EnsureMeta() => mergedMeta ??= existing.Metadata is not null
                    ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);

                var rawId = existing.Id.Contains("::", StringComparison.Ordinal)
                    ? existing.Id[(existing.Id.IndexOf("::", StringComparison.Ordinal) + 2)..]
                    : existing.Id;

                if (existing.Kind == NodeKind.Type)
                {
                    if (assemblyAttrProjectsByTarget.TryGetValue(existing.Id, out var asmProjs) ||
                        assemblyAttrProjectsByTarget.TryGetValue(rawId, out asmProjs))
                    {
                        MergeProvenance(EnsureMeta(), MetadataKeys.ReferencedByAssemblyAttribute, "referencedByAssemblyAttributeBy", asmProjs);
                    }
                    if (minimalApiProjectsByTarget.TryGetValue(existing.Id, out var minProjs) ||
                        minimalApiProjectsByTarget.TryGetValue(rawId, out minProjs))
                    {
                        MergeProvenance(EnsureMeta(), MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", minProjs);
                    }
                    if (generatedCalledTypeProjects.TryGetValue(existing.Id, out var genProjs) ||
                        generatedCalledTypeProjects.TryGetValue(rawId, out genProjs))
                    {
                        MergeProvenance(EnsureMeta(), "calledByGeneratedCode", "calledByGeneratedCodeBy", genProjs);
                    }
                }
                else if (existing.Kind == NodeKind.Method)
                {
                    if (minimalApiProjectsByTarget.TryGetValue(existing.Id, out var minProjs) ||
                        minimalApiProjectsByTarget.TryGetValue(rawId, out minProjs))
                    {
                        MergeProvenance(EnsureMeta(), MetadataKeys.IsMinimalApiHandler, "isMinimalApiHandlerBy", minProjs);
                    }
                    if (generatedCalledMethodProjects.TryGetValue(existing.Id, out var genProjs) ||
                        generatedCalledMethodProjects.TryGetValue(rawId, out genProjs))
                    {
                        MergeProvenance(EnsureMeta(), "calledByGeneratedCode", "calledByGeneratedCodeBy", genProjs);
                    }
                    if (calledFromMemberBodyByTarget.TryGetValue(existing.Id, out var bodyCallers) ||
                        calledFromMemberBodyByTarget.TryGetValue(rawId, out bodyCallers))
                    {
                        var meta = EnsureMeta();
                        var combined = new HashSet<string>(StringComparer.Ordinal);
                        if (meta.TryGetValue(MetadataKeys.CalledFromMemberBodyBy, out var prev) && !string.IsNullOrWhiteSpace(prev))
                        {
                            foreach (var p in prev.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            {
                                combined.Add(p);
                            }
                        }
                        combined.UnionWith(bodyCallers);
                        meta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", combined);
                        if (existing.ContainingTypeId is not null && combined.Contains(existing.ContainingTypeId))
                        {
                            meta[MetadataKeys.CalledFromMemberBody] = "true";
                        }
                    }
                }

                if (mergedMeta is not null)
                {
                    nodes[i] = existing with { Metadata = mergedMeta };
                }
            }
        }

        // Pass 2c: Emit markup-only Razor (.razor) component nodes AND merge inline @code metrics/methods into hybrid (.razor + .razor.cs) partial types
        var existingTypeIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        if (allRazorComponents.Count > 0)
        {
            for (var i = 0; i < nodes.Count; i++)
            {
                if (nodes[i].Kind == NodeKind.Type)
                {
                    existingTypeIndexById[nodes[i].Id] = i;
                }
            }
        }

        foreach (var comp in allRazorComponents)
        {
            var codeStats = RazorMetadataScanner.AnalyzeCodeBlocks(comp);
            var isHybrid = emittedRoslynTypeIds.Contains(comp.TypeId);

            if (isHybrid)
            {
                if (existingTypeIndexById.TryGetValue(comp.TypeId, out var typeIdx))
                {
                    var existing = nodes[typeIdx];
                    var mergedMeta = existing.Metadata is not null
                        ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
                        : new Dictionary<string, string>(StringComparer.Ordinal);
                    mergedMeta[MetadataKeys.IsRazorComponent] = "true";
                    if (comp.IsEntryPoint)
                    {
                        mergedMeta[MetadataKeys.IsUiEntryPoint] = "true";
                    }

                    var prevMaxCc = mergedMeta.TryGetValue(MetadataKeys.MaxMethodComplexity, out var rawMaxCc) && int.TryParse(rawMaxCc, out var pmc) ? pmc : 0;
                    var prevMaxCog = mergedMeta.TryGetValue(MetadataKeys.MaxMethodCognitiveComplexity, out var rawMaxCog) && int.TryParse(rawMaxCog, out var pmcog) ? pmcog : 0;
                    mergedMeta[MetadataKeys.MaxMethodComplexity] = Math.Max(prevMaxCc, codeStats.MaxMethodCyclomatic).ToString();
                    mergedMeta[MetadataKeys.MaxMethodCognitiveComplexity] = Math.Max(prevMaxCog, codeStats.MaxMethodCognitive).ToString();

                    if (codeStats.Methods.Count > 0)
                    {
                        var mergedMethods = new List<MethodSummaryInfo>();
                        if (mergedMeta.TryGetValue(MetadataKeys.TopMethods, out var rawExistingTop) && !string.IsNullOrWhiteSpace(rawExistingTop))
                        {
                            try
                            {
                                var parsedExisting = JsonSerializer.Deserialize<List<MethodSummaryInfo>>(rawExistingTop);
                                if (parsedExisting is not null) mergedMethods.AddRange(parsedExisting);
                            }
                            catch { }
                        }

                        var existingNames = mergedMethods.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
                        foreach (var rm in codeStats.Methods)
                        {
                            if (!existingNames.Contains(rm.Name))
                            {
                                mergedMethods.Add(new MethodSummaryInfo(
                                    rm.MethodId,
                                    rm.Name,
                                    rm.CyclomaticComplexity,
                                    rm.CognitiveComplexity,
                                    rm.LineCount,
                                    new SourceLocation(comp.RelativePath, rm.StartLine, 1)));
                            }
                        }

                        RoslynSymbolMetadataHelper.ApplyMethodSummaryMetadata(mergedMeta, mergedMethods);
                    }

                    int mergedLcom4;
                    IReadOnlyList<IReadOnlyList<string>> mergedClusters = [];
                    if (razorHybridTypeSymbols.TryGetValue(comp.TypeId, out var hybridInfo) &&
                        (codeStats.InstanceMethodUses.Count > 0 || codeStats.FieldOrPropNames.Count > 0))
                    {
                        (mergedLcom4, mergedClusters) = Lcom4Calculator.CalculateWithRazorCodeBlockAndClusters(
                            hybridInfo.Type, hybridInfo.GetModel, options.IncludeGeneratedCode,
                            codeStats.InstanceMethodUses, codeStats.FieldOrPropNames);
                    }
                    else if (existing.Lcom4 == 0 && codeStats.Lcom4 > 0)
                    {
                        mergedLcom4 = codeStats.Lcom4;
                        mergedClusters = codeStats.Lcom4Clusters ?? [];
                    }
                    else
                    {
                        mergedLcom4 = existing.Lcom4;
                    }

                    if (mergedLcom4 >= 2 && mergedClusters.Count >= 2)
                    {
                        mergedMeta[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(mergedClusters);
                    }
                    else if (mergedLcom4 < 2)
                    {
                        mergedMeta.Remove(MetadataKeys.Lcom4Clusters);
                    }

                    var effectiveLoc = existing.Location is { } exLoc && GeneratedCodeClassifier.IsRazorGeneratedFilePath(exLoc.FilePath)
                        ? new SourceLocation(comp.RelativePath, 1, 1)
                        : existing.Location;

                    nodes[typeIdx] = existing with
                    {
                        Location = effectiveLoc,
                        LineCount = existing.LineCount + comp.LineCount,
                        CyclomaticComplexity = existing.CyclomaticComplexity + codeStats.TotalCyclomatic,
                        CognitiveComplexity = existing.CognitiveComplexity + codeStats.TotalCognitive,
                        MemberCount = existing.MemberCount + codeStats.MemberCount,
                        Lcom4 = mergedLcom4,
                        Metadata = mergedMeta
                    };
                }
            }
            else
            {
                if (namespacesSeen.Add(comp.Namespace))
                {
                    nodes.Add(RoslynSymbolMetadataHelper.CreateNamespaceNode(comp.Namespace, comp.ProjectName));
                }

                var compMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MetadataKeys.OutputKind] = comp.OutputKind,
                    [MetadataKeys.IsRazorComponent] = "true",
                    [MetadataKeys.BaseTypes] = "Microsoft.AspNetCore.Components.ComponentBase",
                    [MetadataKeys.MaxMethodComplexity] = codeStats.MaxMethodCyclomatic.ToString(),
                    [MetadataKeys.MaxMethodCognitiveComplexity] = codeStats.MaxMethodCognitive.ToString()
                };
                if (codeStats.Lcom4 >= 2 && codeStats.Lcom4Clusters is { Count: >= 2 })
                {
                    compMeta[MetadataKeys.Lcom4Clusters] = JsonSerializer.Serialize(codeStats.Lcom4Clusters);
                }
                if (codeStats.Methods.Count > 0)
                {
                    var razorSummaries = codeStats.Methods
                        .Select(rm => new MethodSummaryInfo(
                            rm.MethodId,
                            rm.Name,
                            rm.CyclomaticComplexity,
                            rm.CognitiveComplexity,
                            rm.LineCount,
                            new SourceLocation(comp.RelativePath, rm.StartLine, 1)))
                        .ToList();
                    RoslynSymbolMetadataHelper.ApplyMethodSummaryMetadata(compMeta, razorSummaries);
                }
                if (comp.IsEntryPoint)
                {
                    compMeta[MetadataKeys.IsUiEntryPoint] = "true";
                }
                if (directTestProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsTestProject] = "true";
                if (testSupportProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsTestSupportProject] = "true";
                if (reusableLibraryProjects.Contains(comp.ProjectName)) compMeta[MetadataKeys.IsReusableLibrary] = "true";

                nodes.Add(new CodeNode(
                    Id: comp.TypeId,
                    Name: comp.SimpleName,
                    FullName: comp.TypeId,
                    Kind: NodeKind.Type,
                    ProjectName: comp.ProjectName,
                    Namespace: comp.Namespace,
                    TypeKind: ModelTypeKind.Class,
                    Accessibility: AccessibilityKind.Public,
                    IsAbstract: false,
                    IsStatic: false,
                    Location: new SourceLocation(comp.RelativePath, 1, 1),
                    LineCount: comp.LineCount,
                    CyclomaticComplexity: codeStats.TotalCyclomatic,
                    MemberCount: codeStats.MemberCount,
                    Metadata: compMeta,
                    CognitiveComplexity: codeStats.TotalCognitive,
                    Lcom4: codeStats.Lcom4));
            }

            if (options.IncludeMethods && codeStats.Methods.Count > 0)
            {
                var emittedMethodIds = new HashSet<string>(StringComparer.Ordinal);
                var razorMethodIdsByName = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var existingNode in nodes)
                {
                    if (existingNode.Kind == NodeKind.Method &&
                        string.Equals(existingNode.ContainingTypeId, comp.TypeId, StringComparison.Ordinal))
                    {
                        emittedMethodIds.Add(existingNode.Id);
                        if (!razorMethodIdsByName.TryGetValue(existingNode.Name, out var existingList))
                        {
                            existingList = [];
                            razorMethodIdsByName[existingNode.Name] = existingList;
                        }
                        existingList.Add(existingNode.Id);
                    }
                }

                var newlyAddedMethods = new List<RazorCodeMethodInfo>();
                foreach (var rm in codeStats.Methods)
                {
                    if (!emittedMethodIds.Add(rm.MethodId))
                    {
                        continue;
                    }
                    knownMethodIds.Add(rm.MethodId);
                    newlyAddedMethods.Add(rm);
                    if (!razorMethodIdsByName.TryGetValue(rm.Name, out var list))
                    {
                        list = [];
                        razorMethodIdsByName[rm.Name] = list;
                    }
                    list.Add(rm.MethodId);

                    var mMeta = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [MetadataKeys.ContainingType] = comp.TypeId,
                        [MetadataKeys.MethodKind] = "Ordinary",
                        [MetadataKeys.OutputKind] = comp.OutputKind
                    };
                    if (reusableLibraryProjects.Contains(comp.ProjectName))
                    {
                        mMeta[MetadataKeys.IsReusableLibrary] = "true";
                    }
                    if (rm.IsOverride || rm.IsBlazorLifecycle)
                    {
                        mMeta[MetadataKeys.IsOverride] = "true";
                    }

                    var extraCallers = new HashSet<string>(StringComparer.Ordinal);
                    if (codeStats.CalledFromPropertiesAndFields.Contains(rm.Name))
                    {
                        extraCallers.Add(comp.TypeId);
                        mMeta[MetadataKeys.CalledFromMemberBody] = "true";
                    }
                    if (razorMethodCallersFromRoslyn.TryGetValue((comp.TypeId, rm.Name), out var roslynCallers))
                    {
                        extraCallers.UnionWith(roslynCallers);
                    }
                    if (extraCallers.Count > 0)
                    {
                        mMeta[MetadataKeys.CalledFromMemberBodyBy] = string.Join(";", extraCallers);
                    }

                    nodes.Add(new CodeNode(
                        Id: rm.MethodId,
                        Name: rm.Name,
                        FullName: rm.MethodId,
                        Kind: NodeKind.Method,
                        ProjectName: comp.ProjectName,
                        Namespace: comp.Namespace,
                        Accessibility: rm.Accessibility,
                        IsAbstract: false,
                        IsStatic: rm.IsStatic,
                        Location: new SourceLocation(comp.RelativePath, rm.StartLine, 1),
                        LineCount: rm.LineCount,
                        CyclomaticComplexity: rm.CyclomaticComplexity,
                        Metadata: mMeta,
                        CognitiveComplexity: rm.CognitiveComplexity,
                        ContainingTypeId: comp.TypeId));
                }

                // Wire intra-@code calls (and @code -> .razor.cs calls) so helpers called by live @code methods stay reachable
                foreach (var rm in newlyAddedMethods)
                {
                    foreach (var callee in rm.CalledMethodNames)
                    {
                        if (razorMethodIdsByName.TryGetValue(callee, out var targets))
                        {
                            foreach (var targetId in targets)
                            {
                                if (!string.Equals(targetId, rm.MethodId, StringComparison.Ordinal))
                                {
                                    SymbolDependencyExtractor.AddEdge(edgeAggregator, rm.MethodId, targetId, DependencyKind.MethodCall, new SourceLocation(comp.RelativePath, rm.StartLine, 1));
                                }
                            }
                        }
                    }
                }
            }
        }

        // Build project-reference visibility map so Razor components never resolve types from unreferenced projects
        var projectByTypeId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            if (n.Kind == NodeKind.Type && !string.IsNullOrEmpty(n.ProjectName))
            {
                projectByTypeId[n.Id] = n.ProjectName;
            }
        }
        var allowedProjectsByProject = RoslynTypeGraphExtractor.BuildTransitiveProjectVisibility(projectInfos);

        // Pass 2d: Record Razor markup / @inject / @layout / @code type references for ALL .razor components
        RazorMetadataScanner.ResolveAndRecordReferences(
            allRazorComponents, knownTypeIds, edgeAggregator, projectByTypeId, allowedProjectsByProject);
        if (options.IncludeMethods)
        {
            RazorMetadataScanner.ResolveMethodReferences(allRazorComponents, nodes, edgeAggregator, knownTypeIds);

            // Wire unqualified @code method calls to methods inherited from @inherits base classes
            // (e.g. CallRequestRefresh() in MainLayout.razor inheriting BlazorLayoutComponent).
            if (allRazorComponents.Count > 0)
            {
                var inheritsByType = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (var key in edgeAggregator.Keys)
                {
                    if (key.Kind != DependencyKind.Inherits) continue;
                    if (!inheritsByType.TryGetValue(key.From, out var list))
                    {
                        list = [];
                        inheritsByType[key.From] = list;
                    }
                    list.Add(key.To);
                }

                var methodsByOwnerAndName = new Dictionary<(string OwnerId, string Name), List<string>>();
                foreach (var n in nodes)
                {
                    if (n.Kind == NodeKind.Method && !string.IsNullOrEmpty(n.ContainingTypeId))
                    {
                        var mk = (n.ContainingTypeId, n.Name);
                        if (!methodsByOwnerAndName.TryGetValue(mk, out var list))
                        {
                            list = [];
                            methodsByOwnerAndName[mk] = list;
                        }
                        list.Add(n.Id);
                    }
                }

                foreach (var comp in allRazorComponents)
                {
                    var codeStats = RazorMetadataScanner.AnalyzeCodeBlocks(comp);
                    if (codeStats.Methods.Count == 0) continue;

                    // Collect base class chain via BFS over Inherits edges
                    var baseChain = new List<string>();
                    var seenBases = new HashSet<string>(StringComparer.Ordinal) { comp.TypeId };
                    var queue = new Queue<string>();
                    queue.Enqueue(comp.TypeId);
                    while (queue.Count > 0)
                    {
                        var cur = queue.Dequeue();
                        if (!inheritsByType.TryGetValue(cur, out var parents)) continue;
                        foreach (var parent in parents)
                        {
                            if (seenBases.Add(parent))
                            {
                                baseChain.Add(parent);
                                queue.Enqueue(parent);
                            }
                        }
                    }

                    if (baseChain.Count == 0) continue;

                    foreach (var rm in codeStats.Methods)
                    {
                        foreach (var callee in rm.CalledMethodNames)
                        {
                            foreach (var baseId in baseChain)
                            {
                                if (methodsByOwnerAndName.TryGetValue((baseId, callee), out var baseTargets))
                                {
                                    foreach (var targetId in baseTargets)
                                    {
                                        if (!string.Equals(targetId, rm.MethodId, StringComparison.Ordinal))
                                        {
                                            SymbolDependencyExtractor.AddEdge(
                                                edgeAggregator, rm.MethodId, targetId, DependencyKind.MethodCall,
                                                new SourceLocation(comp.RelativePath, rm.StartLine, 1));
                                        }
                                    }
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        RazorMetadataScanner.RemapRazorGeneratedEdgeLocations(allRazorComponents, nodes, edgeAggregator);

        var (staticExtOwners, tagHelpersByTag, tagHelpersByAttr) = RoslynTypeGraphExtractor.CollectCshtmlHelperLookups(compiledProjects, collidingTypeIds);
        RazorMetadataScanner.MarkCshtmlViewReferences(
            compiledProjects.Select(c => (c.Selected.NormalizedName, c.Selected.Project.FilePath)).ToList(),
            nodes,
            knownTypeIds,
            rootDir: rootDir,
            edgeAggregator: edgeAggregator,
            staticExtensionOwnersByMethodName: staticExtOwners,
            tagHelpersByTagName: tagHelpersByTag,
            tagHelpersByAttrName: tagHelpersByAttr);

        if (options.ScanTestReferences && !options.IncludeTestProjects && excludedTestProjects is { Count: > 0 })
        {
            await RoslynTestReferenceScanner.TagTestReferencedProductionNodesAsync(
                excludedTestProjects, nodes, knownTypeIds, knownMethodIds, projectNameByAssemblyName, cancellationToken);
        }

        return (
            allRazorComponents.Count,
            options.IncludeAnalyzerDiagnostics ? distinctAnalyzerTypes.Count : null,
            options.IncludeAnalyzerDiagnostics
                ? distinctAnalyzerCategories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList()
                : null);
    }


}

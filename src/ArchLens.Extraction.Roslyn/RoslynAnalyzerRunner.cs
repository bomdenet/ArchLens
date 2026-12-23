using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace ArchLens.Extraction.Roslyn;

internal sealed record RawAnalyzerDiagnostic(
    string Id,
    string Title,
    string Category,
    RuleSeverity? NaturalSeverity,
    RuleSeverity? ElevatedSeverity,
    RuleSeverity? ArchitecturalSeverity,
    string Message,
    SourceLocation? Location,
    string? ProjectName);

internal sealed record CachedRawAnalyzerBundle(
    IReadOnlyList<RawAnalyzerDiagnostic> RawDiagnostics,
    int LoadedAnalyzerCount,
    IReadOnlyList<string> AvailableCategories);

/// <summary>
/// Runs Roslyn DiagnosticAnalyzers (such as Microsoft.CodeAnalysis.NetAnalyzers and Roslynator)
/// attached to a project once per compilation and caches raw diagnostics so switching categories,
/// severity elevation, or analyzer profile filters in milliseconds without recompiling.
/// </summary>
internal static class RoslynAnalyzerRunner
{
    public static readonly IReadOnlyList<string> DefaultCategories = ["Design", "Maintainability", "Performance"];

    public static readonly HashSet<string> ArchitecturalProfileRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "CA1001", "CA1063", "CA1502", "CA1506", "CA1806", "CA1816",
        "CA2000", "CA2012", "CA2016", "CA2213", "CA2215", "CA2216", "CA2245",
        "CA2300", "CA2301", "CA2310", "CA2311", "CA2326",
        "CA5350", "CA5351", "CA5359", "CA5394"
    };

    private static readonly HashSet<string> PublicApiAnalyzerRuleIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "RS0016", "RS0017", "RS0022", "RS0024", "RS0025", "RS0026", "RS0027",
        "RS0036", "RS0037", "RS0041", "RS0048", "RS0050", "RS0051"
    };

    internal static bool IsPublicApiAnalyzerRule(string id, string category) =>
        PublicApiAnalyzerRuleIds.Contains(id) ||
        (string.Equals(category, "ApiDesign", StringComparison.OrdinalIgnoreCase) &&
         id.StartsWith("RS00", StringComparison.OrdinalIgnoreCase));

    internal static AnalyzerOptions DeduplicateAdditionalFiles(AnalyzerOptions options)
    {
        var files = options.AdditionalFiles;
        if (files.Length <= 1)
        {
            return options;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = ImmutableArray.CreateBuilder<AdditionalText>(files.Length);
        var removedAny = false;
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Path))
            {
                deduped.Add(file);
                continue;
            }

            string normalized;
            try
            {
                normalized = Path.GetFullPath(file.Path);
            }
            catch
            {
                normalized = file.Path;
            }

            if (seen.Add(normalized))
            {
                deduped.Add(file);
            }
            else
            {
                removedAny = true;
            }
        }

        return removedAny
            ? new AnalyzerOptions(deduped.ToImmutable(), options.AnalyzerConfigOptionsProvider)
            : options;
    }

    private static readonly ConditionalWeakTable<CodeGraph, CachedRawAnalyzerBundle> RawBundles = new();

    public static void AttachRawBundle(CodeGraph graph, CachedRawAnalyzerBundle bundle) =>
        RawBundles.AddOrUpdate(graph, bundle);

    public static bool TryGetRawBundle(CodeGraph graph, out CachedRawAnalyzerBundle? bundle) =>
        RawBundles.TryGetValue(graph, out bundle);

    public static bool TryReprojectFromCachedBundle(
        ArchitectureSnapshot baseSnapshot,
        ExtractionOptions options,
        out ArchitectureSnapshot projected)
    {
        if (TryGetRawBundle(baseSnapshot.Graph, out var bundle) && bundle is not null)
        {
            projected = ReprojectFromCachedBundle(baseSnapshot, bundle, options);
            return true;
        }

        projected = baseSnapshot;
        return false;
    }

    public static ArchitectureSnapshot ReprojectFromCachedBundle(
        ArchitectureSnapshot baseSnapshot,
        CachedRawAnalyzerBundle bundle,
        ExtractionOptions options)
    {
        var filtered = FilterDiagnostics(
            bundle.RawDiagnostics,
            options.AnalyzerCategories,
            options.ElevateAnalyzerSeverity,
            options.AnalyzerProfile,
            bundle.AvailableCategories);

        var src = baseSnapshot.Graph;
        var projectedGraph = new CodeGraph(
            rootPath: src.RootPath,
            nodes: src.Nodes,
            edges: src.Edges,
            projects: src.Projects,
            diagnostics: src.Diagnostics,
            diRegistrations: src.DiRegistrations,
            analyzerDiagnostics: filtered,
            loadStatus: src.LoadStatus,
            excludedTestProjectCount: src.ExcludedTestProjectCount,
            methodsIncluded: src.MethodsIncluded,
            analyzersLoadedCount: src.AnalyzersLoadedCount ?? bundle.LoadedAnalyzerCount,
            availableAnalyzerCategories: src.AvailableAnalyzerCategories ?? bundle.AvailableCategories,
            externalDependencies: src.ExternalDependencies);
        AttachRawBundle(projectedGraph, bundle);
        return baseSnapshot with { Graph = projectedGraph };
    }

    public static void ValidateRequestedCategories(
        IEnumerable<Project> projects,
        IReadOnlyList<string>? requestedCategories)
    {
        var categoryFilter = BuildCategoryFilter(requestedCategories);
        if (categoryFilter is null)
        {
            return;
        }

        var availableCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedCount = 0;
        foreach (var project in projects)
        {
            using var analyzerLease = AnalyzerReferenceResolver.AcquireLease(project.AnalyzerReferences);
            var (_, types, cats) = CollectMatchingAnalyzers(project, categoryFilter: null, analyzerLease);
            loadedCount += types.Count;
            availableCategories.UnionWith(cats);
        }

        if (loadedCount == 0 || availableCategories.Count == 0)
        {
            return;
        }

        ValidateCategoriesAgainstAvailable(requestedCategories, availableCategories);
    }

    public static void ValidateCategoriesAgainstAvailable(
        IReadOnlyList<string>? requestedCategories,
        IReadOnlyCollection<string> availableCategories)
    {
        var categoryFilter = BuildCategoryFilter(requestedCategories);
        if (categoryFilter is null || availableCategories.Count == 0)
        {
            return;
        }

        var availableSet = availableCategories is HashSet<string> hs && hs.Comparer == StringComparer.OrdinalIgnoreCase
            ? hs
            : new HashSet<string>(availableCategories, StringComparer.OrdinalIgnoreCase);

        var unknown = requestedCategories!
            .Where(c => !string.IsNullOrWhiteSpace(c) && !availableSet.Contains(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (unknown.Count > 0)
        {
            var label = unknown.Count == 1 ? "category" : "categories";
            var sortedAvailable = availableSet.OrderBy(c => c, StringComparer.OrdinalIgnoreCase);
            throw new ArgumentException(
                $"Unknown analyzer {label}: {string.Join(", ", unknown.Select(c => $"'{c}'"))}. " +
                $"Available categories from loaded analyzers: {string.Join(", ", sortedAvailable)} (or 'all').");
        }
    }

    public static List<AnalyzerDiagnostic> FilterDiagnostics(
        IReadOnlyList<RawAnalyzerDiagnostic> rawDiagnostics,
        IReadOnlyList<string>? requestedCategories,
        bool elevateSeverity,
        string? analyzerProfile,
        IReadOnlyCollection<string>? availableCategories = null)
    {
        if (requestedCategories is { Count: > 0 } && availableCategories is { Count: > 0 })
        {
            ValidateCategoriesAgainstAvailable(requestedCategories, availableCategories);
        }

        var isArchitectural = string.Equals(analyzerProfile, "architectural", StringComparison.OrdinalIgnoreCase);
        var isAllProfile = string.Equals(analyzerProfile, "all", StringComparison.OrdinalIgnoreCase);
        var isProjectProfile = string.Equals(analyzerProfile, "project", StringComparison.OrdinalIgnoreCase);
        var categoryFilter = ResolveCategoryFilter(requestedCategories, isArchitectural, isAllProfile, isProjectProfile);

        var results = new List<AnalyzerDiagnostic>();
        foreach (var raw in rawDiagnostics)
        {
            if (ShouldSkipRawDiagnostic(raw, isArchitectural, categoryFilter))
            {
                continue;
            }

            var effectiveSeverity = ResolveEffectiveSeverity(raw, isArchitectural, isAllProfile, elevateSeverity);
            if (effectiveSeverity is null)
            {
                continue;
            }

            results.Add(new AnalyzerDiagnostic(
                Id: raw.Id,
                Title: raw.Title,
                Category: raw.Category,
                Severity: effectiveSeverity.Value,
                Message: raw.Message,
                Location: raw.Location,
                ProjectName: raw.ProjectName));
        }

        return results;
    }

    private static HashSet<string>? ResolveCategoryFilter(
        IReadOnlyList<string>? requestedCategories,
        bool isArchitectural,
        bool isAllProfile,
        bool isProjectProfile)
    {
        if (requestedCategories is { Count: > 0 })
        {
            return BuildCategoryFilter(requestedCategories);
        }
        return isArchitectural || isAllProfile || isProjectProfile ? null : BuildCategoryFilter(null);
    }

    private static bool ShouldSkipRawDiagnostic(
        RawAnalyzerDiagnostic raw,
        bool isArchitectural,
        HashSet<string>? categoryFilter)
    {
        if (isArchitectural && IsPublicApiAnalyzerRule(raw.Id, raw.Category))
        {
            return true;
        }
        return categoryFilter is not null && !categoryFilter.Contains(raw.Category);
    }

    private static RuleSeverity? ResolveEffectiveSeverity(
        RawAnalyzerDiagnostic raw,
        bool isArchitectural,
        bool isAllProfile,
        bool elevateSeverity)
    {
        if ((isArchitectural || isAllProfile) && elevateSeverity)
        {
            return raw.ElevatedSeverity ?? raw.ArchitecturalSeverity;
        }
        if (isArchitectural)
        {
            return raw.ArchitecturalSeverity;
        }
        if (elevateSeverity)
        {
            return raw.ElevatedSeverity;
        }
        return raw.NaturalSeverity;
    }

    /// <summary>
    /// Executes all Roslyn analyzers attached to the project in a single pass, elevating both standard
    /// enabled/info rules and the curated ArchitecturalProfileRules so the resulting raw diagnostics
    /// can serve default, elevated, custom-category, and architectural-profile views from cache.
    /// </summary>
    public static async Task<(List<RawAnalyzerDiagnostic> RawDiagnostics, IReadOnlyCollection<Type> LoadedAnalyzerTypes, IReadOnlyCollection<string> AvailableCategories)> RunRawAsync(
        Project project,
        Compilation compilation,
        string projectName,
        string rootDir,
        List<ExtractionDiagnostic> extractionDiagnostics,
        CancellationToken cancellationToken,
        bool includeGenerated = false)
    {
        using var analyzerLease = AnalyzerReferenceResolver.AcquireLease(project.AnalyzerReferences);
        var (analyzers, allLoadedTypes, availableCategories) = CollectMatchingAnalyzers(project, categoryFilter: null, analyzerLease);
        if (analyzers.IsEmpty)
        {
            return ([], allLoadedTypes, availableCategories);
        }

        try
        {
            var elevation = BuildElevationContext(project, compilation, analyzers, cancellationToken);
            var analyzerOptions = DeduplicateAdditionalFiles(project.AnalyzerOptions);
            var compilationWithAnalyzers = elevation.EffectiveCompilation.WithAnalyzers(analyzers, analyzerOptions);
            var rawDiagnostics = await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync(cancellationToken);
            var results = ConvertRawDiagnostics(rawDiagnostics, projectName, rootDir, includeGenerated, elevation, cancellationToken);
            return (results, allLoadedTypes, availableCategories);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            extractionDiagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Warning,
                $"Roslyn analyzer execution failed for project '{projectName}': {ex.Message}",
                "RoslynAnalyzerRunner"));
            return ([], allLoadedTypes, availableCategories);
        }
    }

    private sealed record AnalyzerElevationContext(
        Compilation EffectiveCompilation,
        ImmutableDictionary<string, ReportDiagnostic> OriginalSpecificOptions,
        SyntaxTreeOptionsProvider? TreeOptionsProvider,
        AnalyzerConfigOptionsProvider? ConfigProvider,
        HashSet<string> StandardElevatedIds,
        HashSet<string> ArchElevatedIds);

    private static AnalyzerElevationContext BuildElevationContext(
        Project project,
        Compilation compilation,
        ImmutableArray<DiagnosticAnalyzer> analyzers,
        CancellationToken cancellationToken)
    {
        var treeOptionsProvider = compilation.Options.SyntaxTreeOptionsProvider;
        var configProvider = project.AnalyzerOptions.AnalyzerConfigOptionsProvider;
        var origSpecificOptions = compilation.Options.SpecificDiagnosticOptions;
        var updatedOptions = new Dictionary<string, ReportDiagnostic>(origSpecificOptions, StringComparer.OrdinalIgnoreCase);
        var standardElevatedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var archElevatedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unionElevatedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var analyzer in analyzers)
        {
            foreach (var descriptor in analyzer.SupportedDiagnostics)
            {
                EvaluateDescriptorElevation(
                    descriptor,
                    treeOptionsProvider,
                    configProvider,
                    compilation.SyntaxTrees,
                    updatedOptions,
                    standardElevatedIds,
                    archElevatedIds,
                    unionElevatedIds,
                    cancellationToken);
            }
        }

        var newCompOptions = compilation.Options.WithSpecificDiagnosticOptions(updatedOptions);
        if (treeOptionsProvider is not null && unionElevatedIds.Count > 0)
        {
            newCompOptions = newCompOptions.WithSyntaxTreeOptionsProvider(
                new ElevatingSyntaxTreeOptionsProvider(treeOptionsProvider, unionElevatedIds));
        }
        var effectiveCompilation = compilation.WithOptions(newCompOptions);
        return new AnalyzerElevationContext(
            effectiveCompilation,
            origSpecificOptions,
            treeOptionsProvider,
            configProvider,
            standardElevatedIds,
            archElevatedIds);
    }

    private static void EvaluateDescriptorElevation(
        DiagnosticDescriptor descriptor,
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider configProvider,
        IEnumerable<SyntaxTree> syntaxTrees,
        Dictionary<string, ReportDiagnostic> updatedOptions,
        HashSet<string> standardElevatedIds,
        HashSet<string> archElevatedIds,
        HashSet<string> unionElevatedIds,
        CancellationToken cancellationToken)
    {
        if (descriptor.DefaultSeverity == DiagnosticSeverity.Error)
        {
            return;
        }

        var cat = descriptor.Category ?? string.Empty;
        if (IsGloballyConfiguredAsError(treeOptionsProvider, configProvider, descriptor.Id, cat, cancellationToken))
        {
            return;
        }

        var isGloballySuppressed = IsConfiguredAsSuppressed(
            treeOptionsProvider, configProvider, syntaxTrees, descriptor.Id, cat, cancellationToken);
        var hasInfoOrHidden = IsConfiguredAsInfoOrHidden(
            treeOptionsProvider, configProvider, syntaxTrees, descriptor.Id, cat, cancellationToken);
        var existingNotAlreadyElevated = IsExistingOptionElevatable(updatedOptions, descriptor.Id, out var existing);

        TryApplyStandardElevation(
            descriptor, isGloballySuppressed, hasInfoOrHidden, existingNotAlreadyElevated, existing,
            updatedOptions, standardElevatedIds, unionElevatedIds);
        TryApplyArchitecturalElevation(
            descriptor, isGloballySuppressed, hasInfoOrHidden, existingNotAlreadyElevated,
            updatedOptions, archElevatedIds, unionElevatedIds);
    }

    private static bool IsExistingOptionElevatable(
        Dictionary<string, ReportDiagnostic> updatedOptions,
        string diagnosticId,
        out ReportDiagnostic existing)
    {
        if (!updatedOptions.TryGetValue(diagnosticId, out existing))
        {
            return true;
        }
        return existing is ReportDiagnostic.Hidden
            or ReportDiagnostic.Info
            or ReportDiagnostic.Default
            or ReportDiagnostic.Suppress;
    }

    private static void TryApplyStandardElevation(
        DiagnosticDescriptor descriptor,
        bool isGloballySuppressed,
        bool hasInfoOrHidden,
        bool existingNotAlreadyElevated,
        ReportDiagnostic existing,
        Dictionary<string, ReportDiagnostic> updatedOptions,
        HashSet<string> standardElevatedIds,
        HashSet<string> unionElevatedIds)
    {
        if (descriptor.IsEnabledByDefault)
        {
            if (!existingNotAlreadyElevated)
            {
                return;
            }
            if ((!isGloballySuppressed || hasInfoOrHidden) && existing != ReportDiagnostic.Suppress)
            {
                ElevateToWarn(descriptor.Id, updatedOptions, standardElevatedIds, unionElevatedIds);
            }
            return;
        }
        if (hasInfoOrHidden)
        {
            ElevateToWarn(descriptor.Id, updatedOptions, standardElevatedIds, unionElevatedIds);
        }
    }

    private static void TryApplyArchitecturalElevation(
        DiagnosticDescriptor descriptor,
        bool isGloballySuppressed,
        bool hasInfoOrHidden,
        bool existingNotAlreadyElevated,
        Dictionary<string, ReportDiagnostic> updatedOptions,
        HashSet<string> archElevatedIds,
        HashSet<string> unionElevatedIds)
    {
        if (!ArchitecturalProfileRules.Contains(descriptor.Id))
        {
            return;
        }
        if (isGloballySuppressed && !hasInfoOrHidden)
        {
            return;
        }
        if (!existingNotAlreadyElevated)
        {
            return;
        }
        ElevateToWarn(descriptor.Id, updatedOptions, archElevatedIds, unionElevatedIds);
    }

    private static void ElevateToWarn(
        string diagnosticId,
        Dictionary<string, ReportDiagnostic> updatedOptions,
        HashSet<string> elevatedIds,
        HashSet<string> unionElevatedIds)
    {
        elevatedIds.Add(diagnosticId);
        updatedOptions[diagnosticId] = ReportDiagnostic.Warn;
        unionElevatedIds.Add(diagnosticId);
    }

    private static List<RawAnalyzerDiagnostic> ConvertRawDiagnostics(
        ImmutableArray<Diagnostic> rawDiagnostics,
        string projectName,
        string rootDir,
        bool includeGenerated,
        AnalyzerElevationContext elevation,
        CancellationToken cancellationToken)
    {
        var results = new List<RawAnalyzerDiagnostic>(rawDiagnostics.Length);
        foreach (var diag in rawDiagnostics)
        {
            var converted = TryConvertDiagnostic(diag, projectName, rootDir, includeGenerated, elevation, cancellationToken);
            if (converted is not null)
            {
                results.Add(converted);
            }
        }
        return results;
    }

    private static RawAnalyzerDiagnostic? TryConvertDiagnostic(
        Diagnostic diag,
        string projectName,
        string rootDir,
        bool includeGenerated,
        AnalyzerElevationContext elevation,
        CancellationToken cancellationToken)
    {
        if (diag.IsSuppressed)
        {
            return null;
        }

        var category = diag.Descriptor.Category ?? string.Empty;
        var diagTree = diag.Location.SourceTree;
        if (IsGeneratedDiagnostic(diag, diagTree, includeGenerated))
        {
            return null;
        }

        // Compute natural severity from the original (un-elevated) compilation/editorconfig settings
        var (naturalReport, explicitlySuppressed) = ResolveNaturalReportDiagnostic(
            diag.Descriptor,
            diag.Severity,
            elevation.OriginalSpecificOptions,
            elevation.TreeOptionsProvider,
            elevation.ConfigProvider,
            diagTree,
            category,
            cancellationToken);
        if (explicitlySuppressed)
        {
            return null;
        }

        var naturalSeverity = MapNaturalSeverity(naturalReport);
        var elevatedSeverity = ResolveElevatedSeverity(diag.Id, naturalReport, naturalSeverity, elevation);
        var architecturalSeverity = ResolveArchitecturalSeverity(diag.Id, category, naturalReport, naturalSeverity, elevation);
        if (naturalSeverity is null && elevatedSeverity is null && architecturalSeverity is null)
        {
            return null;
        }

        return new RawAnalyzerDiagnostic(
            Id: diag.Id,
            Title: diag.Descriptor.Title.ToString(CultureInfo.InvariantCulture),
            Category: category,
            NaturalSeverity: naturalSeverity,
            ElevatedSeverity: elevatedSeverity,
            ArchitecturalSeverity: architecturalSeverity,
            Message: diag.GetMessage(CultureInfo.InvariantCulture),
            Location: SymbolDependencyExtractor.ToSourceLocation(diag.Location, rootDir),
            ProjectName: projectName);
    }

    private static bool IsGeneratedDiagnostic(Diagnostic diag, SyntaxTree? diagTree, bool includeGenerated)
    {
        if (includeGenerated || !diag.Location.IsInSource)
        {
            return false;
        }
        var filePath = diagTree?.FilePath;
        return GeneratedCodeClassifier.IsGeneratedSyntaxTree(diagTree) ||
               GeneratedCodeClassifier.IsMigrationFilePath(filePath);
    }

    private static RuleSeverity? MapNaturalSeverity(ReportDiagnostic report) => report switch
    {
        ReportDiagnostic.Error => RuleSeverity.Error,
        ReportDiagnostic.Warn => RuleSeverity.Warning,
        ReportDiagnostic.Info => RuleSeverity.Info,
        _ => null
    };

    private static RuleSeverity? ResolveElevatedSeverity(
        string diagnosticId,
        ReportDiagnostic naturalReport,
        RuleSeverity? naturalSeverity,
        AnalyzerElevationContext elevation)
    {
        var elevatedSeverity = naturalSeverity;
        if (elevation.StandardElevatedIds.Contains(diagnosticId) || elevation.ArchElevatedIds.Contains(diagnosticId))
        {
            if (naturalReport == ReportDiagnostic.Error)
            {
                elevatedSeverity = RuleSeverity.Error;
            }
            else if (naturalReport is ReportDiagnostic.Warn or ReportDiagnostic.Info or ReportDiagnostic.Hidden ||
                     elevation.ArchElevatedIds.Contains(diagnosticId))
            {
                elevatedSeverity = RuleSeverity.Warning;
            }
        }
        return elevatedSeverity;
    }

    private static RuleSeverity? ResolveArchitecturalSeverity(
        string diagnosticId,
        string category,
        ReportDiagnostic naturalReport,
        RuleSeverity? naturalSeverity,
        AnalyzerElevationContext elevation)
    {
        var architecturalSeverity = IsPublicApiAnalyzerRule(diagnosticId, category) ? null : naturalSeverity;
        if (elevation.ArchElevatedIds.Contains(diagnosticId))
        {
            architecturalSeverity = naturalReport == ReportDiagnostic.Error
                ? RuleSeverity.Error
                : RuleSeverity.Warning;
        }
        return architecturalSeverity;
    }

    public static async Task<(List<AnalyzerDiagnostic> Diagnostics, IReadOnlyCollection<Type> LoadedAnalyzerTypes, IReadOnlyCollection<string> AvailableCategories)> RunAsync(
        Project project,
        Compilation compilation,
        string projectName,
        string rootDir,
        IReadOnlyList<string>? requestedCategories,
        List<ExtractionDiagnostic> extractionDiagnostics,
        CancellationToken cancellationToken,
        bool includeGenerated = false,
        bool elevateSeverity = false,
        string? analyzerProfile = null)
    {
        var (raw, loadedTypes, availableCategories) = await RunRawAsync(
            project, compilation, projectName, rootDir, extractionDiagnostics, cancellationToken, includeGenerated);
        var filtered = FilterDiagnostics(raw, requestedCategories, elevateSeverity, analyzerProfile, availableCategories);
        return (filtered, loadedTypes, availableCategories);
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed) ResolveNaturalReportDiagnostic(
        DiagnosticDescriptor descriptor,
        DiagnosticSeverity emittedSeverity,
        ImmutableDictionary<string, ReportDiagnostic> origSpecificOptions,
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider? configProvider,
        SyntaxTree? tree,
        string category,
        CancellationToken cancellationToken)
    {
        var id = descriptor.Id;
        var idKey = $"dotnet_diagnostic.{id.ToLowerInvariant()}.severity";
        var categoryKey = !string.IsNullOrWhiteSpace(category)
            ? $"dotnet_analyzer_diagnostic.category-{category.ToLowerInvariant()}.severity"
            : null;
        const string globalKey = "dotnet_analyzer_diagnostic.severity";

        var treeResult = ResolveTreeDiagnosticSeverity(
            id, idKey, categoryKey, globalKey, tree, treeOptionsProvider, configProvider, cancellationToken);
        if (treeResult is not null)
        {
            return treeResult.Value;
        }

        var globalResult = ResolveGlobalDiagnosticSeverity(
            id, idKey, categoryKey, globalKey, origSpecificOptions, treeOptionsProvider, configProvider, cancellationToken);
        if (globalResult is not null)
        {
            return globalResult.Value;
        }

        return ResolveDescriptorDefault(descriptor, emittedSeverity);
    }

    private static bool TryParseEditorConfigSeverity(AnalyzerConfigOptions opts, string key, out ReportDiagnostic report)
    {
        if (opts.TryGetValue(key, out var raw))
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "error": report = ReportDiagnostic.Error; return true;
                case "warning": report = ReportDiagnostic.Warn; return true;
                case "suggestion": report = ReportDiagnostic.Info; return true;
                case "silent": report = ReportDiagnostic.Hidden; return true;
                case "none": report = ReportDiagnostic.Suppress; return true;
            }
        }
        report = ReportDiagnostic.Default;
        return false;
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed)? ResolveTreeDiagnosticSeverity(
        string id,
        string idKey,
        string? categoryKey,
        string globalKey,
        SyntaxTree? tree,
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider? configProvider,
        CancellationToken cancellationToken)
    {
        var providerResult = ResolveTreeProviderSeverity(id, tree, treeOptionsProvider, cancellationToken);
        if (providerResult is not null)
        {
            return providerResult;
        }
        return ResolveTreeConfigSeverity(id, idKey, categoryKey, globalKey, tree, treeOptionsProvider, configProvider, cancellationToken);
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed)? ResolveTreeProviderSeverity(
        string id,
        SyntaxTree? tree,
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        CancellationToken cancellationToken)
    {
        // 1. Per-tree Roslyn SyntaxTreeOptionsProvider (.editorconfig / .globalconfig merged by Roslyn)
        if (tree is not null && treeOptionsProvider is not null &&
            treeOptionsProvider.TryGetDiagnosticValue(tree, id, cancellationToken, out var treeSev) &&
            treeSev != ReportDiagnostic.Default)
        {
            return (treeSev, treeSev == ReportDiagnostic.Suppress);
        }
        return null;
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed)? ResolveTreeConfigSeverity(
        string id,
        string idKey,
        string? categoryKey,
        string globalKey,
        SyntaxTree? tree,
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider? configProvider,
        CancellationToken cancellationToken)
    {
        // 2. Per-tree AnalyzerConfigOptions (.editorconfig)
        if (tree is null || configProvider is null)
        {
            return null;
        }
        var treeOpts = configProvider.GetOptions(tree);
        if (TryParseEditorConfigSeverity(treeOpts, idKey, out var idTreeSev))
        {
            return (idTreeSev, idTreeSev == ReportDiagnostic.Suppress);
        }
        if (categoryKey is not null && TryParseEditorConfigSeverity(treeOpts, categoryKey, out var catTreeSev))
        {
            return (catTreeSev, catTreeSev == ReportDiagnostic.Suppress);
        }
        if (!TryParseEditorConfigSeverity(treeOpts, globalKey, out var allTreeSev))
        {
            return null;
        }
        // Specific per-ID global severity (e.g. SDK AnalysisLevel .globalconfig) outranks bulk severity = none
        if (allTreeSev == ReportDiagnostic.Suppress &&
            TryGetGlobalNonDefaultOverride(treeOptionsProvider, id, cancellationToken, out var globalOverride))
        {
            return (globalOverride, false);
        }
        return (allTreeSev, allTreeSev == ReportDiagnostic.Suppress);
    }

    private static bool TryGetGlobalNonDefaultOverride(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        string id,
        CancellationToken cancellationToken,
        out ReportDiagnostic value)
    {
        value = ReportDiagnostic.Default;
        if (treeOptionsProvider is null)
        {
            return false;
        }
        if (!treeOptionsProvider.TryGetGlobalDiagnosticValue(id, cancellationToken, out value))
        {
            return false;
        }
        return value is not (ReportDiagnostic.Suppress or ReportDiagnostic.Default);
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed)? ResolveGlobalDiagnosticSeverity(
        string id,
        string idKey,
        string? categoryKey,
        string globalKey,
        ImmutableDictionary<string, ReportDiagnostic> origSpecificOptions,
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider? configProvider,
        CancellationToken cancellationToken)
    {
        // 3. Original compilation SpecificDiagnosticOptions (<NoWarn>, <WarningsAsErrors>, etc.)
        if (origSpecificOptions.TryGetValue(id, out var compOptSev) && compOptSev != ReportDiagnostic.Default)
        {
            return (compOptSev, compOptSev == ReportDiagnostic.Suppress);
        }

        // 4. Global SyntaxTreeOptionsProvider (.globalconfig / SDK AnalysisLevel)
        if (treeOptionsProvider is not null &&
            treeOptionsProvider.TryGetGlobalDiagnosticValue(id, cancellationToken, out var globalSev) &&
            globalSev != ReportDiagnostic.Default)
        {
            return (globalSev, globalSev == ReportDiagnostic.Suppress);
        }

        // 5. Global AnalyzerConfigOptions
        if (configProvider is not null)
        {
            return ResolveGlobalConfigSeverity(configProvider.GlobalOptions, idKey, categoryKey, globalKey);
        }
        return null;
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed)? ResolveGlobalConfigSeverity(
        AnalyzerConfigOptions globalOptions,
        string idKey,
        string? categoryKey,
        string globalKey)
    {
        if (TryParseEditorConfigSeverity(globalOptions, idKey, out var idGSev))
        {
            return (idGSev, idGSev == ReportDiagnostic.Suppress);
        }
        if (categoryKey is not null && TryParseEditorConfigSeverity(globalOptions, categoryKey, out var catGSev))
        {
            return (catGSev, catGSev == ReportDiagnostic.Suppress);
        }
        if (TryParseEditorConfigSeverity(globalOptions, globalKey, out var allGSev))
        {
            return (allGSev, allGSev == ReportDiagnostic.Suppress);
        }
        return null;
    }

    private static (ReportDiagnostic Report, bool ExplicitlySuppressed) ResolveDescriptorDefault(
        DiagnosticDescriptor descriptor,
        DiagnosticSeverity emittedSeverity)
    {
        // 6. Descriptor default
        if (!descriptor.IsEnabledByDefault)
        {
            return (ReportDiagnostic.Suppress, false);
        }
        return (ResolveDescriptorDefaultReport(descriptor, emittedSeverity), false);
    }

    private static ReportDiagnostic ResolveDescriptorDefaultReport(
        DiagnosticDescriptor descriptor,
        DiagnosticSeverity emittedSeverity)
    {
        return descriptor.DefaultSeverity switch
        {
            DiagnosticSeverity.Error => ReportDiagnostic.Error,
            DiagnosticSeverity.Warning => ReportDiagnostic.Warn,
            DiagnosticSeverity.Info => ReportDiagnostic.Info,
            DiagnosticSeverity.Hidden => ReportDiagnostic.Hidden,
            _ => emittedSeverity switch
            {
                DiagnosticSeverity.Error => ReportDiagnostic.Error,
                DiagnosticSeverity.Warning => ReportDiagnostic.Warn,
                DiagnosticSeverity.Info => ReportDiagnostic.Info,
                _ => ReportDiagnostic.Hidden
            }
        };
    }

    private static HashSet<string>? BuildCategoryFilter(IReadOnlyList<string>? requestedCategories)
    {
        var source = requestedCategories is { Count: > 0 } ? requestedCategories : DefaultCategories;
        if (source.Any(c => c.Equals("all", StringComparison.OrdinalIgnoreCase) || c == "*"))
        {
            return null;
        }

        return source.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static (ImmutableArray<DiagnosticAnalyzer> Matching, HashSet<Type> AllLoadedTypes, HashSet<string> AvailableCategories) CollectMatchingAnalyzers(
        Project project,
        HashSet<string>? categoryFilter,
        AnalyzerReferenceResolver.SessionLease analyzerLease)
    {
        var builder = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        var seenTypes = new HashSet<Type>();
        var availableCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var analyzerRef in project.AnalyzerReferences)
        {
            ImmutableArray<DiagnosticAnalyzer> loaded;
            try
            {
                loaded = analyzerLease.GetAnalyzers(analyzerRef, LanguageNames.CSharp);
            }
            catch
            {
                continue;
            }

            foreach (var analyzer in loaded)
            {
                if (!seenTypes.Add(analyzer.GetType()))
                {
                    continue;
                }

                var matched = categoryFilter is null;
                foreach (var descriptor in analyzer.SupportedDiagnostics)
                {
                    var cat = descriptor.Category;
                    if (!string.IsNullOrWhiteSpace(cat))
                    {
                        availableCategories.Add(cat);
                        if (!matched && categoryFilter!.Contains(cat))
                        {
                            matched = true;
                        }
                    }
                }

                if (matched)
                {
                    builder.Add(analyzer);
                }
            }
        }

        return (builder.ToImmutable(), seenTypes, availableCategories);
    }

    private static bool IsGloballyConfiguredAsError(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider? configProvider,
        string diagnosticId,
        string category,
        CancellationToken cancellationToken)
    {
        if (treeOptionsProvider is not null &&
            treeOptionsProvider.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out var globalSev) &&
            globalSev == ReportDiagnostic.Error)
        {
            return true;
        }

        if (configProvider is null)
        {
            return false;
        }

        var idKey = $"dotnet_diagnostic.{diagnosticId.ToLowerInvariant()}.severity";
        var categoryKey = !string.IsNullOrWhiteSpace(category)
            ? $"dotnet_analyzer_diagnostic.category-{category.ToLowerInvariant()}.severity"
            : null;
        const string globalKey = "dotnet_analyzer_diagnostic.severity";

        var opts = configProvider.GlobalOptions;
        if (opts.TryGetValue(idKey, out var idSev))
        {
            return idSev.Trim().Equals("error", StringComparison.OrdinalIgnoreCase);
        }
        if (categoryKey is not null && opts.TryGetValue(categoryKey, out var catSev))
        {
            return catSev.Trim().Equals("error", StringComparison.OrdinalIgnoreCase);
        }
        if (opts.TryGetValue(globalKey, out var allSev))
        {
            return allSev.Trim().Equals("error", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool IsDiagnosticTreeConfiguredAsError(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        SyntaxTree? tree,
        string diagnosticId,
        CancellationToken cancellationToken)
    {
        if (treeOptionsProvider is null)
        {
            return false;
        }

        if (tree is not null &&
            treeOptionsProvider.TryGetDiagnosticValue(tree, diagnosticId, cancellationToken, out var treeSev) &&
            treeSev == ReportDiagnostic.Error)
        {
            return true;
        }

        return treeOptionsProvider.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out var globalSev) &&
               globalSev == ReportDiagnostic.Error;
    }

    private static bool IsConfiguredAsSuppressed(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider configProvider,
        IEnumerable<SyntaxTree> syntaxTrees,
        string diagnosticId,
        string category,
        CancellationToken cancellationToken)
    {
        if (treeOptionsProvider is not null &&
            treeOptionsProvider.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out var globalSev) &&
            globalSev == ReportDiagnostic.Suppress)
        {
            return true;
        }

        var idKey = $"dotnet_diagnostic.{diagnosticId.ToLowerInvariant()}.severity";
        var categoryKey = !string.IsNullOrWhiteSpace(category)
            ? $"dotnet_analyzer_diagnostic.category-{category.ToLowerInvariant()}.severity"
            : null;
        return ConfigHasNone(configProvider.GlobalOptions, idKey, categoryKey);
    }

    private static bool ConfigHasNone(AnalyzerConfigOptions options, string idKey, string? categoryKey)
    {
        const string globalKey = "dotnet_analyzer_diagnostic.severity";
        if (options.TryGetValue(idKey, out var idSev))
        {
            return idSev.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        if (categoryKey is not null && options.TryGetValue(categoryKey, out var catSev))
        {
            return catSev.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        if (options.TryGetValue(globalKey, out var allSev))
        {
            return allSev.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool IsDiagnosticTreeConfiguredAsSuppressed(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider? configProvider,
        SyntaxTree tree,
        string diagnosticId,
        string category,
        CancellationToken cancellationToken)
    {
        if (treeOptionsProvider is not null &&
            treeOptionsProvider.TryGetDiagnosticValue(tree, diagnosticId, cancellationToken, out var treeSev))
        {
            if (treeSev == ReportDiagnostic.Suppress)
            {
                return true;
            }
            if (treeSev != ReportDiagnostic.Default)
            {
                return false;
            }
        }

        if (configProvider is null)
        {
            return false;
        }
        var idKey = $"dotnet_diagnostic.{diagnosticId.ToLowerInvariant()}.severity";
        var categoryKey = !string.IsNullOrWhiteSpace(category)
            ? $"dotnet_analyzer_diagnostic.category-{category.ToLowerInvariant()}.severity"
            : null;
        const string globalKey = "dotnet_analyzer_diagnostic.severity";
        var opts = configProvider.GetOptions(tree);
        if (opts.TryGetValue(idKey, out var idSev))
        {
            return idSev.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        if (categoryKey is not null && opts.TryGetValue(categoryKey, out var catSev))
        {
            return catSev.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        if (opts.TryGetValue(globalKey, out var allSev))
        {
            // Specific per-ID global severity (e.g. SDK AnalysisLevel=latest-all .globalconfig) outranks bulk dotnet_analyzer_diagnostic.severity = none.
            if (TryGetGlobalNonDefaultOverride(treeOptionsProvider, diagnosticId, cancellationToken, out _))
            {
                return false;
            }
            return allSev.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool IsConfiguredAsInfoOrHidden(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        AnalyzerConfigOptionsProvider configProvider,
        IEnumerable<SyntaxTree> syntaxTrees,
        string diagnosticId,
        string category,
        CancellationToken cancellationToken)
    {
        var idKey = $"dotnet_diagnostic.{diagnosticId.ToLowerInvariant()}.severity";
        var categoryKey = !string.IsNullOrWhiteSpace(category)
            ? $"dotnet_analyzer_diagnostic.category-{category.ToLowerInvariant()}.severity"
            : null;
        if (IsTreeProviderInfoOrHidden(treeOptionsProvider, syntaxTrees, diagnosticId, cancellationToken))
        {
            return true;
        }
        return IsConfigInfoOrHidden(configProvider, syntaxTrees, idKey, categoryKey);
    }

    private static bool IsTreeProviderInfoOrHidden(
        SyntaxTreeOptionsProvider? treeOptionsProvider,
        IEnumerable<SyntaxTree> syntaxTrees,
        string diagnosticId,
        CancellationToken cancellationToken)
    {
        if (treeOptionsProvider is null)
        {
            return false;
        }
        if (treeOptionsProvider.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out var globalSev) &&
            globalSev is ReportDiagnostic.Info or ReportDiagnostic.Hidden)
        {
            return true;
        }
        foreach (var tree in syntaxTrees)
        {
            if (treeOptionsProvider.TryGetDiagnosticValue(tree, diagnosticId, cancellationToken, out var treeSev) &&
                treeSev is ReportDiagnostic.Info or ReportDiagnostic.Hidden)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsConfigInfoOrHidden(
        AnalyzerConfigOptionsProvider configProvider,
        IEnumerable<SyntaxTree> syntaxTrees,
        string idKey,
        string? categoryKey)
    {
        if (ConfigHasInfoOrSilent(configProvider.GlobalOptions, idKey, categoryKey))
        {
            return true;
        }
        foreach (var tree in syntaxTrees)
        {
            if (ConfigHasInfoOrSilent(configProvider.GetOptions(tree), idKey, categoryKey))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ConfigHasInfoOrSilent(AnalyzerConfigOptions options, string idKey, string? categoryKey)
    {
        if (options.TryGetValue(idKey, out var idSev))
        {
            return IsInfoOrSilentValue(idSev);
        }
        if (categoryKey is not null && options.TryGetValue(categoryKey, out var catSev))
        {
            return IsInfoOrSilentValue(catSev);
        }
        return false;
    }

    private static bool IsInfoOrSilentValue(string raw)
    {
        var v = raw.Trim();
        return v.Equals("suggestion", StringComparison.OrdinalIgnoreCase) ||
               v.Equals("silent", StringComparison.OrdinalIgnoreCase);
    }

    private static RuleSeverity MapSeverity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => RuleSeverity.Error,
        DiagnosticSeverity.Warning => RuleSeverity.Warning,
        _ => RuleSeverity.Info
    };

    private sealed class ElevatingSyntaxTreeOptionsProvider(
        SyntaxTreeOptionsProvider inner,
        HashSet<string> elevatedIds) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken) =>
            inner.IsGenerated(tree, cancellationToken);

        public override bool TryGetDiagnosticValue(
            SyntaxTree tree,
            string diagnosticId,
            CancellationToken cancellationToken,
            out ReportDiagnostic severity)
        {
            if (inner.TryGetDiagnosticValue(tree, diagnosticId, cancellationToken, out severity))
            {
                if (elevatedIds.Contains(diagnosticId) &&
                    severity is ReportDiagnostic.Hidden or ReportDiagnostic.Info or ReportDiagnostic.Default)
                {
                    severity = ReportDiagnostic.Warn;
                }
                return true;
            }
            return false;
        }

        public override bool TryGetGlobalDiagnosticValue(
            string diagnosticId,
            CancellationToken cancellationToken,
            out ReportDiagnostic severity)
        {
            if (inner.TryGetGlobalDiagnosticValue(diagnosticId, cancellationToken, out severity))
            {
                if (elevatedIds.Contains(diagnosticId) &&
                    severity is ReportDiagnostic.Hidden or ReportDiagnostic.Info or ReportDiagnostic.Default)
                {
                    severity = ReportDiagnostic.Warn;
                }
                return true;
            }
            return false;
        }
    }
}

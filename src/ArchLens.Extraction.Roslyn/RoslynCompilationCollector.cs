using ArchLens.Model;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynCompilationCollector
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

            CollectProjectDiagnostics(compilation, item.NormalizedName, options, diagnostics, cancellationToken);
            var (types, entryPointMethod) = CollectProjectTypes(compilation, options, cancellationToken);
            CollectKnownSymbolIds(item.NormalizedName, compilation, types, entryPointMethod, options, knownTypeIds, knownMethodIds);
            result.Add(new CompiledProject(item, compilation, types, entryPointMethod));
        }

        return result;
    }

    private static void CollectProjectDiagnostics(
        Compilation compilation,
        string projectName,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var syntaxErrorsTotal = CollectSyntaxDiagnostics(compilation, projectName, options, diagnostics, cancellationToken);
        if (syntaxErrorsTotal == 0)
        {
            CollectCompilerDiagnostics(compilation, projectName, options, diagnostics, cancellationToken);
        }
    }

    private static int CollectSyntaxDiagnostics(
        Compilation compilation,
        string projectName,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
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

            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Error,
                $"[{projectName}] {parseDiag.Id}: {parseDiag.GetMessage()}{FormatDiagnosticLocation(parseDiag.Location)}",
                "RoslynSyntax"));
            syntaxErrorsRecorded++;
        }
        if (syntaxErrorsTotal > syntaxErrorsRecorded)
        {
            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Error,
                $"[{projectName}] ... ({syntaxErrorsTotal - syntaxErrorsRecorded} additional syntax error(s) omitted; total {syntaxErrorsTotal} in project)",
                "RoslynSyntax"));
        }
        return syntaxErrorsTotal;
    }

    private static void CollectCompilerDiagnostics(
        Compilation compilation,
        string projectName,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        CancellationToken cancellationToken)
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

            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Error,
                $"[{projectName}] {compDiag.Id}: {msg}{FormatDiagnosticLocation(compDiag.Location)}",
                "RoslynCompiler"));
            compileErrorsRecorded++;
        }
        if (compileErrorsTotal > compileErrorsRecorded)
        {
            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Error,
                $"[{projectName}] ... ({compileErrorsTotal - compileErrorsRecorded} additional compiler error(s) omitted; total {compileErrorsTotal} in project)",
                "RoslynCompiler"));
        }
    }

    private static string FormatDiagnosticLocation(Location location)
    {
        var span = location.GetLineSpan();
        return span.IsValid && !string.IsNullOrWhiteSpace(span.Path)
            ? $" at {Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}"
            : string.Empty;
    }

    private static (List<INamedTypeSymbol> Types, IMethodSymbol? EntryPointMethod) CollectProjectTypes(
        Compilation compilation,
        ExtractionOptions options,
        CancellationToken cancellationToken)
    {
        var types = RoslynSymbolMetadataHelper.CollectDeclaredTypes(compilation.Assembly.GlobalNamespace, options.IncludeGeneratedCode);
        var entryPointMethod = compilation.GetEntryPoint(cancellationToken);
        if (entryPointMethod?.ContainingType is { } entryPointType &&
            RoslynSymbolMetadataHelper.IsSynthesizedTopLevelProgram(entryPointType) &&
            entryPointType.DeclaringSyntaxReferences.Length > 0 &&
            !types.Contains(entryPointType, SymbolEqualityComparer.Default))
        {
            types.Add(entryPointType);
        }
        return (types, entryPointMethod);
    }

    private static void CollectKnownSymbolIds(
        string projectName,
        Compilation compilation,
        List<INamedTypeSymbol> types,
        IMethodSymbol? entryPointMethod,
        ExtractionOptions options,
        HashSet<string> knownTypeIds,
        HashSet<string> knownMethodIds)
    {
        foreach (var type in types)
        {
            knownTypeIds.Add(RoslynSymbolMetadataHelper.GetCanonicalTypeNodeId(type, projectName));
            if (options.IncludeMethods)
            {
                CollectKnownMethodIdsForType(projectName, compilation, type, entryPointMethod, options, knownMethodIds);
            }
        }
    }

    private static void CollectKnownMethodIdsForType(
        string projectName,
        Compilation compilation,
        INamedTypeSymbol type,
        IMethodSymbol? entryPointMethod,
        ExtractionOptions options,
        HashSet<string> knownMethodIds)
    {
        foreach (var method in RoslynSymbolMetadataHelper.CollectProjectMethods(type, entryPointMethod))
        {
            var impl = SymbolDependencyExtractor.ResolveImplementation(method);
            if (!ShouldIncludeKnownMethod(type, impl, options.IncludeGeneratedCode))
            {
                continue;
            }
            knownMethodIds.Add(RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(impl, projectName));
        }

        if (RoslynSymbolMetadataHelper.IsSynthesizedTopLevelProgram(type))
        {
            foreach (var (_, lfSymbol, _) in RoslynSymbolMetadataHelper.CollectTopLevelLocalFunctions(
                         type, tree => compilation.GetSemanticModel(tree), options.IncludeGeneratedCode))
            {
                knownMethodIds.Add(RoslynSymbolMetadataHelper.GetCanonicalMethodNodeId(lfSymbol, projectName));
            }
        }
    }

    private static bool ShouldIncludeKnownMethod(INamedTypeSymbol type, IMethodSymbol impl, bool includeGenerated)
    {
        var isDelegateInvoke = type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Delegate &&
                               SymbolEqualityComparer.Default.Equals(type.DelegateInvokeMethod, impl);
        if (includeGenerated || isDelegateInvoke)
        {
            return true;
        }
        if (impl.DeclaringSyntaxReferences.Length == 0)
        {
            return true;
        }
        if (!impl.DeclaringSyntaxReferences.All(r => GeneratedCodeClassifier.IsGeneratedSyntaxTree(r.SyntaxTree)))
        {
            return true;
        }
        return !RoslynSymbolMetadataHelper.IsAuthoredRazorCodeMethod(impl);
    }
}

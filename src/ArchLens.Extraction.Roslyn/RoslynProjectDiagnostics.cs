using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ArchLens.Model;
using ModelProjectInfo = ArchLens.Model.ProjectInfo;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynProjectDiagnostics
{
    private static readonly string[] BenignNonCSharpProjectExtensions =
    [
        ".dcproj",
        ".esproj",
        ".sqlproj",
        ".shproj",
        ".vdproj"
    ];

    internal static bool IsUnsupportedNonLanguageProjectDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (message.Contains("not associated with a language", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Catch localized MSBuildWorkspace open warnings for benign non-C# VS companion projects
        // (e.g. docker-compose.dcproj, .esproj, .sqlproj, .shproj, .vdproj) without hiding real .csproj errors.
        if (!message.Contains(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var ext in BenignNonCSharpProjectExtensions)
            {
                if (message.Contains(ext, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static GraphLoadStatus BuildRoslynLoadStatus(
        List<SelectedProject> selectedProjects,
        List<CompiledProject> compiledProjects,
        List<ExtractionDiagnostic> diagnostics,
        int razorComponentCount = 0,
        IReadOnlyList<string>? missingDeclaredProjects = null,
        Dictionary<string, CsprojMetadata>? projectMetaByPath = null)
    {
        var compiledNames = compiledProjects.Select(c => c.Selected.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selectedNames = selectedProjects.Select(s => s.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var degradedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var degradedDetails = new List<DegradedProjectInfo>();
        var nonFatalWorkspaceDiagnostics = new HashSet<ExtractionDiagnostic>();

        foreach (var sel in selectedProjects)
        {
            if (!compiledNames.Contains(sel.NormalizedName))
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(new DegradedProjectInfo(sel.NormalizedName, "COMPILATION_FAILED", $"Could not obtain Roslyn compilation for '{sel.NormalizedName}'."));
                continue;
            }

            var projPath = sel.Project.FilePath;
            var projFileName = string.IsNullOrWhiteSpace(projPath) ? null : Path.GetFileName(projPath);
            var msbuildErrorMsg = string.Empty;
            var hasExplicitXmlOrImportError = !string.IsNullOrWhiteSpace(projPath) &&
                TryFindMissingUnconditionalImportOrMalformedXml(projPath, out msbuildErrorMsg);
            if (hasExplicitXmlOrImportError)
            {
                diagnostics.Add(new ExtractionDiagnostic(ExtractionDiagnosticSeverity.Warning, msbuildErrorMsg, "MSBuildWorkspace"));
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(ParseDegradedProjectInfo(sel.NormalizedName, msbuildErrorMsg, projPath));
                continue;
            }

            var syntaxFailure = diagnostics.FirstOrDefault(d =>
                d.Source == "RoslynSyntax" &&
                d.Severity >= ExtractionDiagnosticSeverity.Error &&
                d.Message.StartsWith($"[{sel.NormalizedName}]", StringComparison.OrdinalIgnoreCase));

            var compilerFailure = diagnostics.FirstOrDefault(d =>
                d.Source == "RoslynCompiler" &&
                d.Severity >= ExtractionDiagnosticSeverity.Error &&
                d.Message.StartsWith($"[{sel.NormalizedName}]", StringComparison.OrdinalIgnoreCase));

            var assetsState = !string.IsNullOrWhiteSpace(projPath)
                ? InspectProjectRestoreAssets(projPath)
                : RestoreAssetsState.Unknown;

            var hasPackageRefs = !string.IsNullOrWhiteSpace(projPath) &&
                ((!string.IsNullOrWhiteSpace(sel.TargetFramework)
                    ? CsprojMetadataReader.Read(projPath, sel.TargetFramework).PackageReferences.Count > 0
                    : projectMetaByPath is not null &&
                      projectMetaByPath.TryGetValue(projPath, out var meta) &&
                      meta.PackageReferences.Count > 0));

            var matchingMsBuildDiags = diagnostics.Where(d =>
                d.Source == "MSBuildWorkspace" &&
                d.Severity >= ExtractionDiagnosticSeverity.Warning &&
                ((!string.IsNullOrWhiteSpace(projPath) && d.Message.Contains(projPath, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(projFileName) && d.Message.Contains(projFileName, StringComparison.OrdinalIgnoreCase))))
                .ToList();

            if (syntaxFailure is not null)
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(new DegradedProjectInfo(sel.NormalizedName, "SYNTAX_ERROR", syntaxFailure.Message));
                continue;
            }

            // Check restore state before attributing RoslynCompiler errors (CS0234/CS0246 from missing NuGet refs) as COMPILE_ERROR.
            if (assetsState == RestoreAssetsState.Failed || (hasPackageRefs && assetsState == RestoreAssetsState.Missing))
            {
                degradedSet.Add(sel.NormalizedName);
                var msg = assetsState == RestoreAssetsState.Failed
                    ? $"NuGet restore failed for '{sel.NormalizedName}' (obj/project.assets.json contains restore errors)."
                    : $"NuGet restore required for '{sel.NormalizedName}': project declares PackageReference entries but obj/project.assets.json was not found.";
                diagnostics.Add(new ExtractionDiagnostic(ExtractionDiagnosticSeverity.Warning, msg, "MSBuildWorkspace"));
                degradedDetails.Add(new DegradedProjectInfo(sel.NormalizedName, "RESTORE_REQUIRED", msg));
                continue;
            }

            ExtractionDiagnostic? workspaceFailure = compilerFailure;
            if (workspaceFailure is null && matchingMsBuildDiags.Count > 0)
            {
                var compiledCleanly = compiledNames.Contains(sel.NormalizedName);
                foreach (var msbDiag in matchingMsBuildDiags)
                {
                    if (IsNuGetAuditDiagnostic(msbDiag.Message) ||
                        IsNonFatalNuGetWarningDiagnostic(msbDiag.Message, assetsState) ||
                        (compiledCleanly && (IsUnselectedTfmCompileTargetDiagnostic(msbDiag.Message) ||
                                             IsNonFatalBuildTaskDiagnostic(msbDiag.Message))))
                    {
                        nonFatalWorkspaceDiagnostics.Add(msbDiag);
                        continue;
                    }
                    workspaceFailure = msbDiag;
                    break;
                }
            }

            if (workspaceFailure is not null)
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetails.Add(workspaceFailure.Source switch
                {
                    "RoslynCompiler" => new DegradedProjectInfo(sel.NormalizedName, "COMPILE_ERROR", workspaceFailure.Message),
                    _ => ParseDegradedProjectInfo(sel.NormalizedName, workspaceFailure.Message, projPath)
                });
                continue;
            }
        }

        var missingCount = 0;
        if (missingDeclaredProjects is { Count: > 0 })
        {
            foreach (var missingName in missingDeclaredProjects)
            {
                if (selectedNames.Contains(missingName)) continue;
                missingCount++;
                if (degradedSet.Add(missingName))
                {
                    degradedDetails.Add(new DegradedProjectInfo(
                        missingName,
                        "MISSING_PROJECT",
                        $"Project '{missingName}' declared in solution file was not found on disk."));
                }
            }
        }

        var selectedCsprojFileNames = selectedProjects
            .Select(s => string.IsNullOrWhiteSpace(s.Project.FilePath) ? null : Path.GetFileName(s.Project.FilePath))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Also catch general MSBuild workspace failures that did not match a specific loaded project name,
        // excluding unsupported non-C# companion projects (e.g. docker-compose.dcproj, .sqlproj, .esproj)
        // and diagnostics targeting excluded (e.g. test) .csproj files.
        var hasUnattributedFailure = degradedSet.Count == 0 && diagnostics.Any(d =>
            d.Source == "MSBuildWorkspace" &&
            d.Severity >= ExtractionDiagnosticSeverity.Warning &&
            !nonFatalWorkspaceDiagnostics.Contains(d) &&
            !IsNuGetAuditDiagnostic(d.Message) &&
            !IsUnsupportedNonLanguageProjectDiagnostic(d.Message) &&
            !IsUnselectedTfmCompileTargetDiagnostic(d.Message) &&
            !IsNonFatalBuildTaskDiagnostic(d.Message) &&
            !ReferencesExcludedCsproj(d.Message, selectedCsprojFileNames));

        var expected = selectedProjects.Count + missingCount;
        var degradedCount = degradedSet.Count;
        var loadedClean = Math.Max(0, compiledProjects.Count - degradedSet.Count(compiledNames.Contains));
        var isDegraded = degradedCount > 0 || loadedClean < expected || hasUnattributedFailure;
        var degradedList = degradedSet.Count > 0 ? degradedSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() : null;

        string? note = null;
        if (isDegraded)
        {
            if (degradedList is { Count: > 0 })
            {
                var allCompileOrSyntax = degradedDetails.Count > 0 &&
                                         degradedDetails.All(d => d.ErrorCode is "SYNTAX_ERROR" or "COMPILE_ERROR");
                var hasRestoreOrMissingRef = degradedDetails.Any(d =>
                    d.ErrorCode is "RESTORE_REQUIRED" or "MISSING_ASSEMBLY" or "NETSDK1004" or "NETSDK1064" ||
                    (d.ErrorCode is not null && d.ErrorCode.StartsWith("NU11", StringComparison.OrdinalIgnoreCase)));
                note = allCompileOrSyntax
                    ? $"{degradedList.Count} of {expected} project(s) had C# syntax/compile errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Fix the compilation errors shown in diagnostics."
                    : hasRestoreOrMissingRef
                        ? $"{degradedList.Count} of {expected} project(s) had MSBuild load failures ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Run 'dotnet restore' to resolve missing packages."
                        : $"{degradedList.Count} of {expected} project(s) had MSBuild load/evaluation errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Inspect the MSBuild diagnostics and fix project evaluation errors.";
            }
            else
            {
                note = "MSBuild reported workspace load warnings; type and edge counts may be incomplete.";
            }
        }

        return new GraphLoadStatus(
            Backend: "roslyn",
            ProjectsExpected: expected,
            ProjectsLoaded: loadedClean,
            ProjectsDegraded: degradedCount,
            Degraded: isDegraded,
            Approximate: false,
            Note: note,
            DegradedProjects: degradedList,
            DegradedDetails: degradedDetails.Count > 0 ? degradedDetails : null,
            RazorComponentCount: razorComponentCount > 0 ? razorComponentCount : null);
    }

    internal static List<ExtractionDiagnostic> MergeIncrementalDiagnostics(
        IReadOnlyList<ExtractionDiagnostic> previousDiagnostics,
        HashSet<string> dirtyProjectNames,
        List<ExtractionDiagnostic> dirtyDiagnostics)
    {
        var merged = new List<ExtractionDiagnostic>(previousDiagnostics.Count + dirtyDiagnostics.Count);
        foreach (var diag in previousDiagnostics)
        {
            if (diag.Source is "IncrementalExtraction" or "IncrementalRoslynDocumentUpdate")
            {
                continue;
            }
            if ((diag.Source is "RoslynSyntax" or "RoslynCompiler") &&
                dirtyProjectNames.Any(p => diag.Message.StartsWith($"[{p}]", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            merged.Add(diag);
        }
        merged.AddRange(dirtyDiagnostics);
        return merged;
    }

    internal static GraphLoadStatus BuildIncrementalLoadStatus(
        GraphLoadStatus? previousStatus,
        IReadOnlyList<SelectedProject> dirtyProjects,
        IReadOnlyList<CompiledProject> compiledDirty,
        List<ExtractionDiagnostic> dirtyDiagnostics,
        IReadOnlyList<ModelProjectInfo> allProjects,
        Dictionary<string, CsprojMetadata>? projectMetaByPath)
    {
        var dirtyNames = dirtyProjects.Select(p => p.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var compiledDirtyNames = compiledDirty.Select(c => c.Selected.NormalizedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allProjectNames = allProjects.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var degradedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var degradedDetailsByProj = new Dictionary<string, DegradedProjectInfo>(StringComparer.OrdinalIgnoreCase);

        // Preserve degradation state for unaffected projects, and preserve non-compile MSBuild errors on dirty projects.
        if (previousStatus?.DegradedDetails is { Count: > 0 } prevDetails)
        {
            foreach (var detail in prevDetails)
            {
                var isCompileOnly = detail.ErrorCode is "SYNTAX_ERROR" or "COMPILE_ERROR" or "COMPILATION_FAILED";
                if (!dirtyNames.Contains(detail.Project) || !isCompileOnly)
                {
                    degradedSet.Add(detail.Project);
                    degradedDetailsByProj[detail.Project] = detail;
                }
            }
        }
        if (previousStatus?.DegradedProjects is { Count: > 0 } prevProjs)
        {
            foreach (var p in prevProjs)
            {
                if (!dirtyNames.Contains(p))
                {
                    degradedSet.Add(p);
                }
            }
        }

        // Re-evaluate compile/syntax health for every recompiled dirty project.
        foreach (var sel in dirtyProjects)
        {
            if (!compiledDirtyNames.Contains(sel.NormalizedName))
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetailsByProj[sel.NormalizedName] = new DegradedProjectInfo(
                    sel.NormalizedName, "COMPILATION_FAILED", $"Could not obtain Roslyn compilation for '{sel.NormalizedName}'.");
                continue;
            }

            var compilerFailure = dirtyDiagnostics.FirstOrDefault(d =>
                (d.Source is "RoslynSyntax" or "RoslynCompiler") &&
                d.Severity >= ExtractionDiagnosticSeverity.Error &&
                d.Message.StartsWith($"[{sel.NormalizedName}]", StringComparison.OrdinalIgnoreCase));

            if (compilerFailure is not null)
            {
                degradedSet.Add(sel.NormalizedName);
                degradedDetailsByProj[sel.NormalizedName] = new DegradedProjectInfo(
                    sel.NormalizedName,
                    compilerFailure.Source == "RoslynSyntax" ? "SYNTAX_ERROR" : "COMPILE_ERROR",
                    compilerFailure.Message);
            }
        }

        var expected = Math.Max(previousStatus?.ProjectsExpected ?? allProjects.Count, allProjects.Count);
        var degradedCount = degradedSet.Count;
        var loadedClean = Math.Max(0, allProjects.Count - degradedSet.Count(allProjectNames.Contains));
        var isDegraded = degradedCount > 0 || loadedClean < expected;
        var degradedList = degradedSet.Count > 0 ? degradedSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() : null;
        var degradedDetails = degradedDetailsByProj.Values
            .OrderBy(d => d.Project, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string? note = null;
        if (isDegraded)
        {
            if (degradedList is { Count: > 0 })
            {
                var allCompileOrSyntax = degradedDetails.Count > 0 &&
                                         degradedDetails.All(d => d.ErrorCode is "SYNTAX_ERROR" or "COMPILE_ERROR");
                var hasRestoreOrMissingRef = degradedDetails.Any(d =>
                    d.ErrorCode is "RESTORE_REQUIRED" or "MISSING_ASSEMBLY" or "NETSDK1004" or "NETSDK1064" ||
                    (d.ErrorCode is not null && d.ErrorCode.StartsWith("NU11", StringComparison.OrdinalIgnoreCase)));
                note = allCompileOrSyntax
                    ? $"{degradedList.Count} of {expected} project(s) had C# syntax/compile errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Fix the compilation errors shown in diagnostics."
                    : hasRestoreOrMissingRef
                        ? $"{degradedList.Count} of {expected} project(s) had MSBuild load failures ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Run 'dotnet restore' to resolve missing packages."
                        : $"{degradedList.Count} of {expected} project(s) had MSBuild load/evaluation errors ({string.Join(", ", degradedList)}); type and edge counts may be incomplete. Inspect the MSBuild diagnostics and fix project evaluation errors.";
            }
            else
            {
                note = previousStatus?.Note ?? "MSBuild reported workspace load warnings; type and edge counts may be incomplete.";
            }
        }

        return new GraphLoadStatus(
            Backend: "roslyn",
            ProjectsExpected: expected,
            ProjectsLoaded: loadedClean,
            ProjectsDegraded: degradedCount,
            Degraded: isDegraded,
            Approximate: false,
            Note: note,
            DegradedProjects: degradedList,
            DegradedDetails: degradedDetails.Count > 0 ? degradedDetails : null,
            RazorComponentCount: previousStatus?.RazorComponentCount);
    }

    internal static List<string> FindMissingDeclaredSolutionProjects(string resolvedTarget, ExtractionOptions options)
    {
        var missing = new List<string>();
        if (!File.Exists(resolvedTarget)) return missing;

        var ext = Path.GetExtension(resolvedTarget);
        var baseDir = Path.GetDirectoryName(resolvedTarget) ?? Directory.GetCurrentDirectory();
        var declaredPaths = new List<string>();

        try
        {
            if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                var doc = XDocument.Load(resolvedTarget);
                declaredPaths.AddRange(doc.Descendants()
                    .Where(e => e.Name.LocalName.Equals("Project", StringComparison.OrdinalIgnoreCase))
                    .Select(e => e.Attribute("Path")?.Value)
                    .Where(p => !string.IsNullOrWhiteSpace(p) && p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                    .Cast<string>());
            }
            else if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
            {
                var content = File.ReadAllText(resolvedTarget);
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                    content, @"Project\(""[^""]+""\)\s*=\s*""[^""]+""\s*,\s*""([^""]+\.csproj)"""))
                {
                    declaredPaths.Add(m.Groups[1].Value);
                }
            }
        }
        catch
        {
            return missing;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in declaredPaths)
        {
            var full = Path.GetFullPath(Path.Combine(baseDir, rawPath.Replace('\\', Path.DirectorySeparatorChar)));
            if (File.Exists(full)) continue;
            var name = Path.GetFileNameWithoutExtension(full);
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (!options.IncludeTestProjects &&
                (CsprojMetadataReader.IsTestProjectName(name) ||
                 CsprojMetadataReader.IsTestSupportProjectName(name) ||
                 CsprojMetadataReader.IsAuxiliaryProject(name, full, baseDir)))
            {
                continue;
            }
            if (seen.Add(name))
            {
                missing.Add(name);
            }
        }

        return missing;
    }

    internal static bool TryFindMissingUnconditionalImportOrMalformedXml(string csprojPath, out string errorMessage)
    {
        errorMessage = string.Empty;
        if (!File.Exists(csprojPath)) return false;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ScanMsBuildFileForErrors(csprojPath, csprojPath, visited, depth: 0, out errorMessage))
        {
            return true;
        }

        // Also check automatic upward-imported Directory.Build.props / Directory.Build.targets
        // (MSBuildWorkspace can silently swallow MSB4019/MSB4024 failures originating from ancestor props/targets).
        var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
        var foundProps = false;
        var foundTargets = false;
        while (!string.IsNullOrWhiteSpace(dir) && (!foundProps || !foundTargets))
        {
            if (!foundProps)
            {
                var propsPath = Path.Combine(dir, "Directory.Build.props");
                if (File.Exists(propsPath))
                {
                    foundProps = true;
                    if (ScanMsBuildFileForErrors(propsPath, csprojPath, visited, depth: 0, out errorMessage))
                    {
                        return true;
                    }
                }
            }
            if (!foundTargets)
            {
                var targetsPath = Path.Combine(dir, "Directory.Build.targets");
                if (File.Exists(targetsPath))
                {
                    foundTargets = true;
                    if (ScanMsBuildFileForErrors(targetsPath, csprojPath, visited, depth: 0, out errorMessage))
                    {
                        return true;
                    }
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return false;
    }

    internal static bool ScanMsBuildFileForErrors(
        string msbuildFilePath,
        string owningCsprojPath,
        HashSet<string> visited,
        int depth,
        out string errorMessage)
    {
        errorMessage = string.Empty;
        var fullFile = Path.GetFullPath(msbuildFilePath);
        if (depth > 5 || !visited.Add(fullFile) || !File.Exists(fullFile))
        {
            return false;
        }

        System.Xml.Linq.XDocument doc;
        try
        {
            doc = System.Xml.Linq.XDocument.Load(fullFile);
        }
        catch (System.Xml.XmlException ex)
        {
            errorMessage = $"MSB4024: The imported project file \"{fullFile}\" could not be loaded. {ex.Message} [{owningCsprojPath}]";
            return true;
        }
        catch
        {
            return false;
        }

        if (doc.Root is null) return false;
        var fileDir = Path.GetDirectoryName(fullFile) ?? string.Empty;
        foreach (var imp in doc.Root.Descendants().Where(e => e.Name.LocalName == "Import"))
        {
            if (imp.Attribute("Condition") is not null || imp.Attribute("Sdk") is not null)
            {
                continue;
            }
            var projAttr = imp.Attribute("Project")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(projAttr) ||
                projAttr.Contains('$', StringComparison.Ordinal) ||
                projAttr.Contains('*', StringComparison.Ordinal))
            {
                continue;
            }
            var normProjAttr = projAttr.Replace('\\', Path.DirectorySeparatorChar);
            var resolved = Path.IsPathRooted(normProjAttr)
                ? normProjAttr
                : Path.GetFullPath(Path.Combine(fileDir, normProjAttr));
            if (!File.Exists(resolved))
            {
                errorMessage = $"MSB4019: The imported project \"{resolved}\" was not found. Confirm that the expression in the Import declaration is correct, and that the file exists on disk. [{owningCsprojPath}]";
                return true;
            }
            if (ScanMsBuildFileForErrors(resolved, owningCsprojPath, visited, depth + 1, out errorMessage))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsUnselectedTfmCompileTargetDiagnostic(string message) =>
        message.Contains("does not contain 'Compile' target", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("does not contain \"Compile\" target", StringComparison.OrdinalIgnoreCase);

    internal static bool ReferencesExcludedCsproj(string message, HashSet<string> selectedCsprojFileNames)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(message, @"[^/\\""'\s\[\]]+\.csproj\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (matches.Count == 0)
        {
            return false;
        }
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            if (selectedCsprojFileNames.Contains(m.Value))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool IsNonFatalBuildTaskDiagnostic(string message) =>
        message.Contains("Unable to locate repository", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Microsoft.SourceLink", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("SourceLink", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Nerdbank.GitVersioning", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("Shallow clone lacks the objects", StringComparison.OrdinalIgnoreCase);

    internal static bool IsNonFatalNuGetWarningDiagnostic(string message, RestoreAssetsState assetsState)
    {
        var codeMatch = System.Text.RegularExpressions.Regex.Match(message, @"\b((?:MSB|NU|CS|NETSDK|RZ)\d{4})\b");
        if (codeMatch.Success)
        {
            var code = codeMatch.Groups[1].Value;
            // Known non-fatal NuGet restore warnings that MSBuildWorkspace surfaces as WorkspaceDiagnosticKind.Failure
            if (code is "NU1510" or "NU1603" or "NU1605" or "NU1701" or "NU1901" or "NU1902" or "NU1903" or "NU1904")
            {
                return true;
            }
            // Any explicit MSBuild/SDK/compiler/NuGet error code is a genuine failure
            return false;
        }

        // Localized MSBuildWorkspace failure messages for NuGet warnings (e.g. Russian NU1510 without code in text)
        // have a valid obj/project.assets.json containing only Warning logs and zero Error logs.
        if (assetsState == RestoreAssetsState.HealthyWithWarningsOnly &&
            !LooksLikeXmlOrProjectFileError(message))
        {
            return true;
        }

        return false;
    }

    internal static bool LooksLikeXmlOrProjectFileError(string message) =>
        message.Contains("start tag", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("end tag", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("XmlException", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("cannot begin with", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("unexpected end of file", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("could not be loaded", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("referenced project", StringComparison.OrdinalIgnoreCase) ||
        message.Contains("imported project", StringComparison.OrdinalIgnoreCase);

    internal static RestoreAssetsState InspectProjectRestoreAssets(string projectFilePath)
    {
        try
        {
            var assetsPath = ResolveProjectAssetsPath(projectFilePath);
            if (assetsPath is null || !File.Exists(assetsPath))
            {
                return RestoreAssetsState.Missing;
            }
            var content = File.ReadAllText(assetsPath);
            if (content.Contains("\"level\": \"Error\"", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"code\": \"NU11", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"code\": \"NU13", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("\"code\": \"NU1605\"", StringComparison.OrdinalIgnoreCase) && content.Contains("\"level\": \"Error\"", StringComparison.OrdinalIgnoreCase))
            {
                return RestoreAssetsState.Failed;
            }
            if (content.Contains("\"level\": \"Warning\"", StringComparison.OrdinalIgnoreCase))
            {
                return RestoreAssetsState.HealthyWithWarningsOnly;
            }
            return RestoreAssetsState.Healthy;
        }
        catch
        {
            return RestoreAssetsState.Unknown;
        }
    }

    internal static string? ResolveProjectAssetsPath(string projectFilePath)
    {
        var fullProjPath = Path.GetFullPath(projectFilePath);
        var projDir = Path.GetDirectoryName(fullProjPath);
        if (string.IsNullOrWhiteSpace(projDir)) return null;

        var standard = Path.Combine(projDir, "obj", "project.assets.json");
        if (File.Exists(standard))
        {
            return standard;
        }

        var projName = Path.GetFileNameWithoutExtension(fullProjPath);

        // Check custom BaseIntermediateOutputPath / ArtifactsPath / UseArtifactsOutput in .csproj and ancestor Directory.Build.props
        var propsToCheck = new List<string> { fullProjPath };
        propsToCheck.AddRange(CsprojMetadataReader.FindAncestorDirectoryBuildProps(projDir));
        foreach (var propsFile in propsToCheck)
        {
            try
            {
                var doc = System.Xml.Linq.XDocument.Load(propsFile);
                var propsDir = Path.GetDirectoryName(propsFile) ?? projDir;

                foreach (var el in doc.Descendants())
                {
                    var local = el.Name.LocalName;
                    var val = el.Value?.Trim();
                    if (string.IsNullOrWhiteSpace(val)) continue;

                    if (local.Equals("BaseIntermediateOutputPath", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains('$', StringComparison.Ordinal))
                    {
                        var rel = val.Replace('\\', Path.DirectorySeparatorChar);
                        var baseInterm = Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(propsDir, rel));
                        var candidate = Path.Combine(baseInterm, "project.assets.json");
                        if (File.Exists(candidate)) return candidate;
                    }
                    else if (local.Equals("ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                    {
                        var expanded = val.Replace("$(MSBuildThisFileDirectory)", propsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                          .Replace('\\', Path.DirectorySeparatorChar);
                        if (!expanded.Contains('$', StringComparison.Ordinal))
                        {
                            var artRoot = Path.IsPathRooted(expanded) ? expanded : Path.GetFullPath(Path.Combine(propsDir, expanded));
                            var candidate = Path.Combine(artRoot, "obj", projName, "project.assets.json");
                            if (File.Exists(candidate)) return candidate;
                        }
                    }
                    else if (local.Equals("UseArtifactsOutput", StringComparison.OrdinalIgnoreCase) &&
                             val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        var candidate = Path.Combine(propsDir, "artifacts", "obj", projName, "project.assets.json");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
            }
            catch
            {
                // Ignore unreadable XML
            }
        }

        // Also walk ancestor directories up to 8 levels for standard .NET 8+ artifacts/obj/<ProjectName>/project.assets.json
        var cur = projDir;
        for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            var candidate = Path.Combine(cur, "artifacts", "obj", projName, "project.assets.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
            cur = Path.GetDirectoryName(cur);
        }

        return null;
    }

    internal static DegradedProjectInfo ParseDegradedProjectInfo(string projectName, string message, string? projectFilePath = null)
    {
        var firstLine = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? message;
        if (firstLine.Length > 240)
        {
            firstLine = firstLine[..237] + "...";
        }

        string? errorCode = null;
        var match = System.Text.RegularExpressions.Regex.Match(message, @"\b((?:MSB|NU|CS|NETSDK|RZ)\d{4})\b");
        if (match.Success)
        {
            errorCode = match.Groups[1].Value;
        }
        else if (LooksLikeXmlOrProjectFileError(message))
        {
            errorCode = "MSB4025";
        }
        else if (message.Contains("project.assets.json", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("restore", StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "RESTORE_REQUIRED";
        }
        else if (!string.IsNullOrWhiteSpace(projectFilePath) &&
                 InspectProjectRestoreAssets(projectFilePath) is RestoreAssetsState.Missing or RestoreAssetsState.Failed)
        {
            errorCode = "RESTORE_REQUIRED";
        }

        return new DegradedProjectInfo(projectName, errorCode, firstLine);
    }

    internal static void SanitizeWorkspaceDiagnostics(
        List<ExtractionDiagnostic> diagnostics,
        IReadOnlyList<SelectedProject> selectedProjects,
        IReadOnlyList<SelectedProject> excludedTestProjects,
        IReadOnlyList<SelectedProject> excludedAuxiliaryProjects)
    {
        var selectedCsprojFileNames = selectedProjects
            .Select(s => string.IsNullOrWhiteSpace(s.Project.FilePath) ? null : Path.GetFileName(s.Project.FilePath))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var excludedProjectMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ex in excludedTestProjects.Concat(excludedAuxiliaryProjects))
        {
            if (!string.IsNullOrWhiteSpace(ex.Project.FilePath))
            {
                var fn = Path.GetFileName(ex.Project.FilePath);
                if (!selectedCsprojFileNames.Contains(fn))
                {
                    excludedProjectMarkers.Add(fn);
                }
                excludedProjectMarkers.Add(ex.Project.FilePath);
            }
        }

        SanitizeWorkspaceDiagnosticList(diagnostics, selectedCsprojFileNames, excludedProjectMarkers);
    }

    internal static void SanitizeWorkspaceDiagnosticList(
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> selectedCsprojFileNames,
        HashSet<string> excludedProjectMarkers)
    {
        if (diagnostics.Count == 0)
        {
            return;
        }

        var cleaned = new List<ExtractionDiagnostic>(diagnostics.Count);
        var seenWorkspaceIndex = new Dictionary<(ExtractionDiagnosticSeverity Severity, string Source, string Message), int>();
        var workspaceCounts = new Dictionary<int, int>();

        foreach (var diag in diagnostics)
        {
            if (diag.Source != "MSBuildWorkspace")
            {
                cleaned.Add(diag);
                continue;
            }

            // Filter out non-fatal NuGet vulnerability audit advisories (NU1901-NU1904) surfaced as MSBuildWorkspace noise
            if (IsNuGetAuditDiagnostic(diag.Message))
            {
                continue;
            }

            // Filter out benign non-C# VS solution project warnings (e.g. docker-compose.dcproj, .esproj, .sqlproj)
            if (IsUnsupportedNonLanguageProjectDiagnostic(diag.Message))
            {
                continue;
            }

            // Filter out MSBuild diagnostics targeting excluded test/auxiliary projects
            if (ReferencesExcludedCsproj(diag.Message, selectedCsprojFileNames))
            {
                continue;
            }
            if (excludedProjectMarkers.Count > 0 &&
                excludedProjectMarkers.Any(marker => diag.Message.Contains(marker, StringComparison.OrdinalIgnoreCase)) &&
                !selectedCsprojFileNames.Any(selFn => diag.Message.Contains(selFn, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var truncatedMessage = TruncateWorkspaceDiagnosticMessage(diag.Message);
            var key = (diag.Severity, diag.Source ?? string.Empty, truncatedMessage);
            if (seenWorkspaceIndex.TryGetValue(key, out var existingIdx))
            {
                workspaceCounts[existingIdx] = workspaceCounts.GetValueOrDefault(existingIdx, 1) + 1;
            }
            else
            {
                var idx = cleaned.Count;
                seenWorkspaceIndex[key] = idx;
                workspaceCounts[idx] = 1;
                cleaned.Add(diag with { Message = truncatedMessage });
            }
        }

        foreach (var (idx, count) in workspaceCounts)
        {
            if (count > 1)
            {
                var d = cleaned[idx];
                cleaned[idx] = d with { Message = $"{d.Message} (x{count})" };
            }
        }

        diagnostics.Clear();
        diagnostics.AddRange(cleaned);
    }

    internal static bool IsNuGetAuditDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (System.Text.RegularExpressions.Regex.IsMatch(
                message, @"\bNU190[1-4]\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return true;
        }

        // MSBuildWorkspace strips NU1901-NU1904 codes and replays localized text from project.assets.json.
        if (message.Contains("https://github.com/advisories/", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("github.com/advisories/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (message.Contains("known ", StringComparison.OrdinalIgnoreCase) &&
            message.Contains(" vulnerability", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (message.Contains("известная уязвимость", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("уязвимост", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    internal static string TruncateWorkspaceDiagnosticMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return message;
        }

        var rawLines = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(2);
        var dropped = 0;

        foreach (var raw in rawLines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;

            // Stop before stack-trace frames once we already have at least one informative line
            if (kept.Count > 0 &&
                (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
                 trimmed.StartsWith("--- End of stack trace", StringComparison.OrdinalIgnoreCase)))
            {
                dropped++;
                continue;
            }

            if (kept.Count < 2)
            {
                if (trimmed.Length > 280)
                {
                    trimmed = trimmed[..277] + "...";
                }
                kept.Add(trimmed);
            }
            else
            {
                dropped++;
            }
        }

        if (kept.Count == 0)
        {
            return message.Trim();
        }

        var joined = string.Join(" | ", kept);
        return dropped > 0 ? $"{joined} (+{dropped} lines truncated)" : joined;
    }

}

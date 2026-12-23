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

internal static class RoslynWorkspaceProjectLoader
{
    internal static async Task<(IReadOnlyList<Project> Projects, IReadOnlyList<Project> AllWorkspaceProjects)> LoadTargetProjectsAsync(
        string resolvedTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        List<MSBuildWorkspace> workspaces,
        CancellationToken ct)
    {
        if (Directory.Exists(resolvedTarget))
        {
            var recursiveCsprojs = RoslynTargetResolver.FindRecursiveSourceFiles(resolvedTarget, "*.csproj");
            if (recursiveCsprojs.Count == 0)
            {
                throw new FileNotFoundException($"No .slnx, .sln, or .csproj file found in directory '{resolvedTarget}'.", resolvedTarget);
            }
            return await OpenCsprojFilesAsync(recursiveCsprojs, options.TargetFramework, diagnostics, workspaces, ct);
        }

        var ext = Path.GetExtension(resolvedTarget);

        if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return await OpenCsprojFilesAsync([resolvedTarget], options.TargetFramework, diagnostics, workspaces, ct);
        }

        var defaultWs = CreateWorkspace(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DesignTimeBuild"] = "true" }, diagnostics);
        workspaces.Add(defaultWs);

        if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var solution = await defaultWs.OpenSolutionAsync(resolvedTarget, cancellationToken: ct);
                if (solution.Projects.Any())
                {
                    var list = solution.Projects.ToList();
                    return (list, list);
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Info,
                    $"Direct .slnx open fell back to XML project discovery ({ex.Message}).",
                    resolvedTarget));
            }

            var csprojPaths = RoslynTargetResolver.ParseSlnxProjectPaths(resolvedTarget, diagnostics);
            return await OpenCsprojFilesAsync(csprojPaths, options.TargetFramework, diagnostics, workspaces, ct);
        }

        var sln = await defaultWs.OpenSolutionAsync(resolvedTarget, cancellationToken: ct);
        var slnProjects = sln.Projects.ToList();
        return (slnProjects, slnProjects);
    }

    internal static async Task<(IReadOnlyList<Project> Opened, IReadOnlyList<Project> AllWorkspaceProjects)> OpenCsprojFilesAsync(
        IReadOnlyList<string> csprojPaths,
        string? requestedTfm,
        List<ExtractionDiagnostic> diagnostics,
        List<MSBuildWorkspace> workspaces,
        CancellationToken ct)
    {
        var tfmMatchingPaths = new List<string>();
        var defaultPaths = new List<string>();

        foreach (var path in csprojPaths)
        {
            if (!string.IsNullOrWhiteSpace(requestedTfm))
            {
                var meta = CsprojMetadataReader.Read(path);
                if (meta.TargetFrameworks.Contains(requestedTfm, StringComparer.OrdinalIgnoreCase))
                {
                    tfmMatchingPaths.Add(path);
                    continue;
                }
            }
            defaultPaths.Add(path);
        }

        var opened = new List<Project>();
        var allProjects = new List<Project>();

        if (tfmMatchingPaths.Count > 0)
        {
            var tfmWs = CreateWorkspace(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DesignTimeBuild"] = "true",
                ["TargetFramework"] = requestedTfm!
            }, diagnostics);
            workspaces.Add(tfmWs);

            foreach (var path in tfmMatchingPaths)
            {
                ct.ThrowIfCancellationRequested();
                var fullCsproj = Path.GetFullPath(path);
                var existing = tfmWs.CurrentSolution.Projects.FirstOrDefault(p =>
                    p.FilePath is not null && string.Equals(Path.GetFullPath(p.FilePath), fullCsproj, StringComparison.OrdinalIgnoreCase));
                opened.Add(existing ?? await tfmWs.OpenProjectAsync(fullCsproj, cancellationToken: ct));
            }
            allProjects.AddRange(tfmWs.CurrentSolution.Projects);
        }

        if (defaultPaths.Count > 0)
        {
            var defaultWs = CreateWorkspace(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DesignTimeBuild"] = "true"
            }, diagnostics);
            workspaces.Add(defaultWs);

            foreach (var path in defaultPaths)
            {
                ct.ThrowIfCancellationRequested();
                var fullCsproj = Path.GetFullPath(path);
                var existing = defaultWs.CurrentSolution.Projects.FirstOrDefault(p =>
                    p.FilePath is not null && string.Equals(Path.GetFullPath(p.FilePath), fullCsproj, StringComparison.OrdinalIgnoreCase));
                opened.Add(existing ?? await defaultWs.OpenProjectAsync(fullCsproj, cancellationToken: ct));
            }
            allProjects.AddRange(defaultWs.CurrentSolution.Projects);
        }

        // Include transitively referenced <ProjectReference> projects loaded by MSBuildWorkspace so single-.csproj
        // checks see cross-project dependency edges consistently with solution (.sln/.slnx) checks.
        var effectiveProjects = allProjects.Count > 0 ? allProjects : opened;
        return (effectiveProjects, allProjects);
    }

    internal static MSBuildWorkspace CreateWorkspace(
        Dictionary<string, string> properties,
        List<ExtractionDiagnostic> diagnostics)
    {
        if (!properties.ContainsKey("PreferredUILang"))
        {
            properties["PreferredUILang"] = "en-US";
        }
        if (!properties.ContainsKey("NerdbankGitVersioningDisabled"))
        {
            properties["NerdbankGitVersioningDisabled"] = "true";
        }
        if (!properties.ContainsKey("NuGetAudit"))
        {
            properties["NuGetAudit"] = "false";
        }
        var workspace = MSBuildWorkspace.Create(properties);
        var weakDiagList = new WeakReference<List<ExtractionDiagnostic>>(diagnostics);
        var diagLock = new object();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (weakDiagList.TryGetTarget(out var targetList))
            {
                var sev = e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure
                    ? ExtractionDiagnosticSeverity.Warning
                    : ExtractionDiagnosticSeverity.Info;
                lock (diagLock)
                {
                    targetList.Add(new ExtractionDiagnostic(sev, e.Diagnostic.Message, "MSBuildWorkspace"));
                }
            }
        });
        return workspace;
    }

    internal static Dictionary<string, CsprojMetadata> ReadAllCsprojMetadata(IReadOnlyList<Project> projects) =>
        projects
            .Where(p => !string.IsNullOrWhiteSpace(p.FilePath))
            .GroupBy(p => p.FilePath!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => CsprojMetadataReader.Read(g.Key), StringComparer.OrdinalIgnoreCase);

    internal static (
        List<SelectedProject> Selected,
        int ExcludedTestCount,
        HashSet<string> DirectTestProjects,
        HashSet<string> TestSupportProjects,
        List<SelectedProject> ExcludedTestProjects,
        List<SelectedProject> ExcludedAuxiliaryProjects)
        SelectProjects(
        IReadOnlyList<Project> projects,
        Dictionary<string, CsprojMetadata> projectMetaByPath,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        string? rootDir = null)
    {
        var chosenAll = new List<SelectedProject>();
        var matchedRequestedByPath = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var availableTfmsByPath = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in projects.GroupBy(p => p.FilePath ?? p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var groupKey = group.Key;
            var groupTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            availableTfmsByPath[groupKey] = groupTfms;

            var meta = group.First().FilePath is { } fp && projectMetaByPath.TryGetValue(fp, out var m)
                ? m
                : null;
            if (meta is not null)
            {
                foreach (var tf in meta.TargetFrameworks)
                {
                    if (!string.IsNullOrWhiteSpace(tf)) groupTfms.Add(tf);
                }
            }

            var candidates = group
                .Select(p =>
                {
                    var tfm = CsprojMetadataReader.DetectProjectTargetFramework(p, meta);
                    if (!string.IsNullOrWhiteSpace(tfm)) groupTfms.Add(tfm);
                    var normalizedName = CsprojMetadataReader.NormalizeProjectName(p.Name, tfm);
                    return new SelectedProject(p, normalizedName, tfm);
                })
                .ToList();

            SelectedProject chosen;
            if (!string.IsNullOrWhiteSpace(options.TargetFramework))
            {
                var match = candidates.FirstOrDefault(c =>
                    string.Equals(c.TargetFramework, options.TargetFramework, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    chosen = match;
                    matchedRequestedByPath[groupKey] = true;
                }
                else
                {
                    chosen = SelectBestDefaultTfmCandidate(candidates);
                    matchedRequestedByPath[groupKey] = false;
                }
            }
            else
            {
                chosen = SelectBestDefaultTfmCandidate(candidates);
            }

            chosenAll.Add(chosen);
        }

        // Disambiguate projects with distinct .csproj paths that share the same file-stem NormalizedName
        // (e.g. One/Shared.csproj and Two/Shared.csproj) so downstream maps and project nodes never collide.
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collidingGroups = chosenAll
            .GroupBy(c => c.NormalizedName, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();
        if (collidingGroups.Count > 0)
        {
            foreach (var c in chosenAll)
            {
                if (!collidingGroups.Any(g => string.Equals(g.Key, c.NormalizedName, StringComparison.OrdinalIgnoreCase)))
                {
                    usedNames.Add(c.NormalizedName);
                }
            }

            var updatedChosen = new List<SelectedProject>(chosenAll.Count);
            var disambiguatedByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var grp in collidingGroups)
            {
                var items = grp.ToList();
                var asmNames = items.Select(i => i.Project.AssemblyName?.Trim()).ToList();
                var asmNamesUnique = asmNames.All(a => !string.IsNullOrWhiteSpace(a)) &&
                                     asmNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() == items.Count &&
                                     asmNames.All(a => !usedNames.Contains(a!));

                for (var idx = 0; idx < items.Count; idx++)
                {
                    var item = items[idx];
                    string candidate;
                    if (asmNamesUnique)
                    {
                        candidate = asmNames[idx]!;
                    }
                    else
                    {
                        var dirName = !string.IsNullOrWhiteSpace(item.Project.FilePath)
                            ? Path.GetFileName(Path.GetDirectoryName(item.Project.FilePath) ?? string.Empty)
                            : string.Empty;
                        candidate = !string.IsNullOrWhiteSpace(dirName)
                            ? $"{dirName}/{item.NormalizedName}"
                            : $"{item.NormalizedName}#{idx + 1}";
                        var suffix = 2;
                        var baseCandidate = candidate;
                        while (!usedNames.Add(candidate))
                        {
                            candidate = $"{baseCandidate}#{suffix++}";
                        }
                        goto AssignCandidate;
                    }

                    usedNames.Add(candidate);
                AssignCandidate:
                    var key = item.Project.FilePath ?? item.Project.Id.Id.ToString();
                    disambiguatedByPath[key] = candidate;
                }
            }

            foreach (var c in chosenAll)
            {
                var key = c.Project.FilePath ?? c.Project.Id.Id.ToString();
                if (disambiguatedByPath.TryGetValue(key, out var newName))
                {
                    updatedChosen.Add(c with { NormalizedName = newName });
                }
                else
                {
                    updatedChosen.Add(c);
                }
            }
            chosenAll = updatedChosen;
        }

        var normalizedNameByProjectId = chosenAll.ToDictionary(c => c.Project.Id, c => c.NormalizedName);
        var normalizedNameByFullPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in chosenAll)
        {
            if (!string.IsNullOrWhiteSpace(c.Project.FilePath))
            {
                normalizedNameByFullPath[Path.GetFullPath(c.Project.FilePath)] = c.NormalizedName;
            }
        }

        var directTestProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectRefDescriptors = new List<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)>(chosenAll.Count);

        foreach (var chosen in chosenAll)
        {
            if (CsprojMetadataReader.IsTestProject(chosen.NormalizedName, chosen.Project.FilePath, projectMetaByPath))
            {
                directTestProjects.Add(chosen.NormalizedName);
            }

            var refNames = chosen.Project.ProjectReferences
                .Select(r => chosen.Project.Solution.GetProject(r.ProjectId))
                .Where(p => p is not null)
                .Select(p =>
                {
                    if (normalizedNameByProjectId.TryGetValue(p!.Id, out var mapped))
                    {
                        return mapped;
                    }
                    if (!string.IsNullOrWhiteSpace(p.FilePath) &&
                        normalizedNameByFullPath.TryGetValue(Path.GetFullPath(p.FilePath), out var mappedByPath))
                    {
                        return mappedByPath;
                    }
                    var refMeta = p.FilePath is not null && projectMetaByPath.TryGetValue(p.FilePath, out var rm) ? rm : null;
                    var refTfm = CsprojMetadataReader.DetectProjectTargetFramework(p, refMeta);
                    return CsprojMetadataReader.NormalizeProjectName(p.Name, refTfm);
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Also fall back to <ProjectReference> from csproj metadata in case workspace didn't link all refs
            if (chosen.Project.FilePath is { } fp && projectMetaByPath.TryGetValue(fp, out var cmeta))
            {
                var projDir = Path.GetDirectoryName(fp);
                foreach (var relRef in cmeta.ProjectReferences)
                {
                    string? refName = null;
                    if (!string.IsNullOrWhiteSpace(projDir))
                    {
                        try
                        {
                            var fullRefPath = Path.GetFullPath(Path.Combine(projDir, relRef.Replace('\\', Path.DirectorySeparatorChar)));
                            if (normalizedNameByFullPath.TryGetValue(fullRefPath, out var mappedByPath))
                            {
                                refName = mappedByPath;
                            }
                        }
                        catch
                        {
                            // Ignore malformed relative path
                        }
                    }
                    refName ??= Path.GetFileNameWithoutExtension(relRef.Replace('\\', '/'));
                    if (!string.IsNullOrWhiteSpace(refName) && !refNames.Contains(refName, StringComparer.OrdinalIgnoreCase))
                    {
                        refNames.Add(refName);
                    }
                }
            }

            projectRefDescriptors.Add((chosen.NormalizedName, chosen.Project.FilePath, refNames));
        }

        var testSupportProjects = CsprojMetadataReader.DetectTestSupportProjects(projectRefDescriptors, directTestProjects);

        var selected = new List<SelectedProject>();
        var excludedTestProjects = new List<SelectedProject>();
        var excludedAuxiliaryProjects = new List<SelectedProject>();
        var excludedTestCount = 0;

        foreach (var chosen in chosenAll)
        {
            var isTestSide = directTestProjects.Contains(chosen.NormalizedName) ||
                             testSupportProjects.Contains(chosen.NormalizedName);
            var isAuxiliary = !isTestSide &&
                              CsprojMetadataReader.IsAuxiliaryProject(chosen.NormalizedName, chosen.Project.FilePath, rootDir, projectMetaByPath);

            if (options.IncludeTestProjects || (!isTestSide && !isAuxiliary))
            {
                selected.Add(chosen);
            }
            else
            {
                excludedTestCount++;
                if (isTestSide)
                {
                    excludedTestProjects.Add(chosen);
                }
                else
                {
                    excludedAuxiliaryProjects.Add(chosen);
                }
            }
        }

        // Validate --tfm and emit fallback diagnostics only against analyzed projects (after test exclusion).
        if (!string.IsNullOrWhiteSpace(options.TargetFramework) && selected.Count > 0)
        {
            var matchedSelected = 0;
            var selectedAvailableTfms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sel in selected)
            {
                var key = sel.Project.FilePath ?? sel.Project.Name;
                if (availableTfmsByPath.TryGetValue(key, out var tfms))
                {
                    foreach (var t in tfms) selectedAvailableTfms.Add(t);
                }
                if (matchedRequestedByPath.TryGetValue(key, out var matched) && matched)
                {
                    matchedSelected++;
                }
            }

            if (matchedSelected == 0)
            {
                var availText = selectedAvailableTfms.Count > 0
                    ? $" Available target frameworks: {string.Join(", ", selectedAvailableTfms.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))}."
                    : string.Empty;
                throw new ArgumentException(
                    $"Requested targetFramework '{options.TargetFramework}' did not match any project in the target.{availText}",
                    nameof(options.TargetFramework));
            }

            foreach (var sel in selected)
            {
                var key = sel.Project.FilePath ?? sel.Project.Name;
                if (!matchedRequestedByPath.TryGetValue(key, out var matched) || !matched)
                {
                    diagnostics.Add(new ExtractionDiagnostic(
                        ExtractionDiagnosticSeverity.Warning,
                        $"Requested TargetFramework '{options.TargetFramework}' did not match '{sel.NormalizedName}' (loaded '{sel.TargetFramework ?? "default"}'); analyzed '{sel.TargetFramework ?? "default"}' instead.",
                        sel.NormalizedName));
                }
            }
        }

        return (selected, excludedTestCount, directTestProjects, testSupportProjects, excludedTestProjects, excludedAuxiliaryProjects);
    }

    internal static SelectedProject SelectBestDefaultTfmCandidate(List<SelectedProject> candidates)
    {
        if (candidates.Count <= 1)
        {
            return candidates[0];
        }

        var maxSupportedMajor = Math.Max(Environment.Version.Major, 10);
        return candidates
            .Select((c, idx) => (Candidate: c, Score: ScoreTfmForDefaultSelection(c.TargetFramework, maxSupportedMajor), Index: idx))
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .First()
            .Candidate;
    }

    internal static int ScoreTfmForDefaultSelection(string? tfm, int maxSupportedMajor)
    {
        if (string.IsNullOrWhiteSpace(tfm)) return 0;
        var lower = tfm.Trim().ToLowerInvariant();
        var dash = lower.IndexOf('-');
        var core = dash > 0 ? lower[..dash] : lower;
        var hasPlatformSuffix = dash > 0;

        // Modern .NET TFMs (net5.0..net10.0, net11.0): prefer highest SDK-compatible major; deprioritize future unsupported TFMs.
        if (core.StartsWith("net", StringComparison.Ordinal) &&
            !core.StartsWith("netstandard", StringComparison.Ordinal) &&
            !core.StartsWith("netcoreapp", StringComparison.Ordinal) &&
            core.Contains('.'))
        {
            var verPart = core[3..];
            var dot = verPart.IndexOf('.');
            if (dot > 0 &&
                int.TryParse(verPart[..dot], out var major) &&
                int.TryParse(verPart[(dot + 1)..], out var minor))
            {
                if (major <= maxSupportedMajor)
                {
                    return 10_000 + major * 100 + minor * 10 - (hasPlatformSuffix ? 1 : 0);
                }
                return 100 - major;
            }
        }

        if (core.StartsWith("netstandard", StringComparison.Ordinal))
        {
            return 5_000;
        }
        if (core.StartsWith("netcoreapp", StringComparison.Ordinal))
        {
            return 4_000;
        }
        return 1_000;
    }



}

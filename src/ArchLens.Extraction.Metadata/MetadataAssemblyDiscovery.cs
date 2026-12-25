using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;
using ArchLens.Model;

namespace ArchLens.Extraction.Metadata;

internal static class MetadataAssemblyDiscovery
{
    internal static AssemblyDiscoveryResult DiscoverAssemblies(
        string fullTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics)
    {
        if (File.Exists(fullTarget))
        {
            return DiscoverAssembliesFromFile(fullTarget, options, diagnostics);
        }

        if (Directory.Exists(fullTarget))
        {
            return DiscoverAssembliesFromDirectory(fullTarget, options, diagnostics);
        }

        throw new FileNotFoundException($"Target path not found: '{fullTarget}'.", fullTarget);
    }

    private static AssemblyDiscoveryResult DiscoverAssembliesFromFile(
        string fullTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics)
    {
        var ext = Path.GetExtension(fullTarget);
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return DiscoverSingleAssemblyFile(fullTarget, ext, diagnostics);
        }

        if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
            var closure = DiscoverProjectReferenceClosure(fullTarget);
            return DiscoverAssembliesFromProjects(dir, closure, options, diagnostics, explicitRootProjectPath: fullTarget);
        }

        if (ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            var rootDir = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
            var csprojs = DiscoverSolutionProjects(fullTarget);
            return DiscoverAssembliesFromProjects(rootDir, csprojs, options, diagnostics);
        }

        throw new NotSupportedException($"Unsupported file type '{ext}' for '{fullTarget}'. Pass a .slnx, .sln, .csproj, .dll, .exe, or a directory containing one.");
    }

    private static AssemblyDiscoveryResult DiscoverSingleAssemblyFile(
        string fullTarget,
        string ext,
        List<ExtractionDiagnostic> diagnostics)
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

    private static AssemblyDiscoveryResult DiscoverAssembliesFromDirectory(
        string fullTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics)
    {
        if (TrySelectSolutionInDirectory(fullTarget, diagnostics, out var chosenSolution))
        {
            return DiscoverAssemblies(chosenSolution!, options, diagnostics);
        }

        var topCsprojs = Directory.GetFiles(fullTarget, "*.csproj", SearchOption.TopDirectoryOnly);
        if (topCsprojs.Length == 1) return DiscoverAssemblies(topCsprojs[0], options, diagnostics);
        if (topCsprojs.Length > 1) return DiscoverAssembliesFromProjects(fullTarget, topCsprojs, options, diagnostics);

        var allDlls = Directory.GetFiles(fullTarget, "*.dll", SearchOption.TopDirectoryOnly);
        var exeFiles = Directory.GetFiles(fullTarget, "*.exe", SearchOption.TopDirectoryOnly);
        if (allDlls.Length == 0 && exeFiles.Length == 0)
        {
            if (TryDiscoverNestedSourceTarget(fullTarget, options, diagnostics, out var nestedResult))
            {
                return nestedResult!;
            }
            if (TryDiscoverTfmSubdirectoryTarget(fullTarget, options, diagnostics, out var tfmResult))
            {
                return tfmResult!;
            }
        }

        var exeNames = CollectNativeExeNames(exeFiles);
        var dlls = SelectDirectoryDlls(fullTarget, allDlls, options, out var excludedTests);
        return new AssemblyDiscoveryResult(fullTarget, dlls, dlls.Count, excludedTests, [], new(StringComparer.OrdinalIgnoreCase), FromProjectFiles: false, NativeExeCandidates: exeNames);
    }

    private static bool TrySelectSolutionInDirectory(
        string fullTarget,
        List<ExtractionDiagnostic> diagnostics,
        out string? chosenSolution)
    {
        var slnxFiles = Directory.GetFiles(fullTarget, "*.slnx", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var slnFiles = Directory.GetFiles(fullTarget, "*.sln", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (slnxFiles.Length == 0 && slnFiles.Length == 0)
        {
            chosenSolution = null;
            return false;
        }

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
        chosenSolution = chosen;
        return true;
    }

    private static bool TryDiscoverNestedSourceTarget(
        string fullTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        out AssemblyDiscoveryResult? result)
    {
        if (TryFindShallowSourceSolution(fullTarget, diagnostics) is { } shallowSln)
        {
            result = DiscoverAssemblies(shallowSln, options, diagnostics);
            return true;
        }

        var nestedSlnx = FindRecursiveSourceFiles(fullTarget, "*.slnx");
        if (nestedSlnx.Count == 1)
        {
            result = DiscoverAssemblies(nestedSlnx[0], options, diagnostics);
            return true;
        }

        var nestedSln = FindRecursiveSourceFiles(fullTarget, "*.sln");
        if (nestedSln.Count == 1)
        {
            result = DiscoverAssemblies(nestedSln[0], options, diagnostics);
            return true;
        }

        var nestedCsprojs = FindRecursiveSourceFiles(fullTarget, "*.csproj");
        if (nestedCsprojs.Count == 1)
        {
            result = DiscoverAssemblies(nestedCsprojs[0], options, diagnostics);
            return true;
        }
        if (nestedCsprojs.Count > 1)
        {
            result = DiscoverAssembliesFromProjects(fullTarget, nestedCsprojs, options, diagnostics);
            return true;
        }
        result = null;
        return false;
    }

    private static bool TryDiscoverTfmSubdirectoryTarget(
        string fullTarget,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        out AssemblyDiscoveryResult? result)
    {
        // Handle multi-TFM build output parent directories (e.g. bin/Debug containing net10.0/, net10.0-windows/)
        var tfmSubDirs = Directory.GetDirectories(fullTarget)
            .Where(d => IsTfmOutputSubdirectory(d))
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
                    result = DiscoverAssemblies(exactDir, options, diagnostics);
                    return true;
                }
                var availDirs = tfmSubDirs.Select(Path.GetFileName);
                throw new ArgumentException(
                    $"Requested targetFramework '{options.TargetFramework}' did not match any TFM output directory under '{fullTarget}'. Available target framework directories: {string.Join(", ", availDirs)}.",
                    nameof(options.TargetFramework));
            }

            if (tfmSubDirs.Count == 1)
            {
                result = DiscoverAssemblies(tfmSubDirs[0], options, diagnostics);
                return true;
            }

            var availNames = tfmSubDirs.Select(Path.GetFileName);
            throw new ArgumentException(
                $"Multiple target framework output directories found under '{fullTarget}': {string.Join(", ", availNames)}. Pass --tfm <tfm> or target a specific TFM directory.",
                nameof(options.TargetFramework));
        }
        result = null;
        return false;
    }

    private static bool IsTfmOutputSubdirectory(string directory)
    {
        var dn = Path.GetFileName(directory);
        return !dn.Equals("ref", StringComparison.OrdinalIgnoreCase) &&
               !dn.Equals("runtimes", StringComparison.OrdinalIgnoreCase) &&
               !dn.Equals("publish", StringComparison.OrdinalIgnoreCase) &&
               Directory.GetFiles(directory, "*.dll", SearchOption.TopDirectoryOnly).Length > 0;
    }

    private static List<string> CollectNativeExeNames(string[] exeFiles) =>
        exeFiles
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static List<string> SelectDirectoryDlls(
        string directory,
        string[] allDlls,
        ExtractionOptions options,
        out int excludedTests)
    {
        // When scanning a build output directory (e.g. bin/Debug/net10.0) that contains *.deps.json,
        // filter to first-party "project" assemblies so NuGet/framework dependency DLLs do not pollute graphs or cycles.
        var projectDllFileNames = TryReadProjectDllNamesFromDepsJson(directory);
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

        excludedTests = 0;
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
        return dlls;
    }

    internal static List<string> DiscoverSolutionProjects(string solutionPath)
    {
        var baseDir = Path.GetDirectoryName(solutionPath) ?? Directory.GetCurrentDirectory();
        var initial = ReadInitialSolutionProjects(solutionPath, baseDir);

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
            EnqueueProjectReferences(current, currentDir, visited, queue, results);
        }

        return results;
    }

    private static List<string> ReadInitialSolutionProjects(string solutionPath, string baseDir)
    {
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
            return initial;
        }

        foreach (var line in File.ReadLines(solutionPath))
        {
            if (!line.StartsWith("Project(", StringComparison.Ordinal)) continue;
            var parts = line.Split(',');
            if (parts.Length < 2) continue;
            var rel = parts[1].Trim().Trim('"').Replace('\\', Path.DirectorySeparatorChar);
            if (!rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) continue;
            var full = Path.GetFullPath(Path.Combine(baseDir, rel));
            if (File.Exists(full)) initial.Add(full);
        }
        return initial;
    }

    private static void EnqueueProjectReferences(
        string current,
        string currentDir,
        HashSet<string> visited,
        Queue<string> queue,
        List<string> results)
    {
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
                if (string.IsNullOrWhiteSpace(include) ||
                    !include.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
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
        catch (Exception ex)
        {
            // Ignore malformed csproj XML during transitive discovery
            ArchLensDiagnostics.Report("il-discovery", $"Failed to read project references from '{current}'.", ex);
        }
    }

    internal static string? FindBuiltAssemblyForCsproj(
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

        var candidates = CollectDirectAssemblyCandidates(binDirs, assemblyName);
        if (candidates.Count == 0)
        {
            AddDepsJsonFallbackCandidates(binDirs, candidates);
        }
        candidates = candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(pivotToken))
        {
            candidates = ApplyPivotFilter(candidates, pivotToken);
        }

        var declaredTfms = ReadDeclaredTargetFrameworks(csprojPath, projectDocs)
            .OrderByDescending(ScoreTfmForDefaultSelection)
            .ToList();
        var candidateInfos = candidates
            .Select(c => (Path: c, Tfm: InferCandidateTfm(c, declaredTfms)))
            .ToList();
        AddAvailableTfms(candidateInfos, availableTfms);

        if (!string.IsNullOrWhiteSpace(requestedTfm))
        {
            if (TrySelectCandidateForTfm(candidateInfos, requestedTfm, out var matchedPath, out var matchedTfm))
            {
                matchedRequestedTfm = true;
                resolvedTfm = matchedTfm;
                return matchedPath;
            }
            matchedRequestedTfm = false;
        }

        // Align default multi-TFM selection with Roslyn by preferring the highest modern .NET TFM
        // (e.g. net10.0 > net9.0 > net8.0 > netstandard2.1 > netstandard2.0 > net48 > net461).
        if (TrySelectDeclaredTfmCandidate(candidateInfos, declaredTfms, out var declaredPath, out var declaredTfm))
        {
            resolvedTfm = declaredTfm;
            return declaredPath;
        }

        var best = candidateInfos
            .OrderByDescending(c => ScoreTfmForDefaultSelection(c.Tfm))
            .ThenByDescending(c => File.GetLastWriteTimeUtc(c.Path))
            .First();
        resolvedTfm = best.Tfm;
        return best.Path;
    }

    private static List<string> CollectDirectAssemblyCandidates(List<string> binDirs, string assemblyName)
    {
        var candidates = new List<string>();
        foreach (var binDir in binDirs)
        {
            candidates.AddRange(Directory.GetFiles(binDir, $"{assemblyName}.dll", SearchOption.AllDirectories)
                .Where(p => IsNonReferenceNonPublishPath(p)));
        }
        return candidates;
    }

    private static bool IsNonReferenceNonPublishPath(string path) =>
        !path.Contains($"{Path.DirectorySeparatorChar}ref{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static bool IsPublishPath(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static void AddDepsJsonFallbackCandidates(List<string> binDirs, List<string> candidates)
    {
        // Fallback when AssemblyName is computed dynamically (e.g. in Directory.Build.props via MSBuild expressions):
        // inspect *.deps.json files under bin/ for the project's emitted assembly.
        foreach (var binDir in binDirs)
        {
            foreach (var depsFile in Directory.GetFiles(binDir, "*.deps.json", SearchOption.AllDirectories))
            {
                if (IsPublishPath(depsFile)) continue;
                var outDir = Path.GetDirectoryName(depsFile);
                if (string.IsNullOrWhiteSpace(outDir)) continue;
                var depsBase = Path.GetFileName(depsFile);
                if (!depsBase.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)) continue;
                var inferredDll = Path.Combine(outDir, depsBase[..^".deps.json".Length] + ".dll");
                if (File.Exists(inferredDll) && !candidates.Contains(inferredDll, StringComparer.OrdinalIgnoreCase))
                {
                    candidates.Add(inferredDll);
                }
            }
        }
    }

    private static List<string> ApplyPivotFilter(List<string> candidates, string pivotToken)
    {
        var pivotMatches = candidates
            .Where(c => ParentDirectoryContainsPivot(c, pivotToken))
            .ToList();
        return pivotMatches.Count > 0 ? pivotMatches : candidates;
    }

    private static bool ParentDirectoryContainsPivot(string candidatePath, string pivotToken)
    {
        var parentDirName = Path.GetFileName(Path.GetDirectoryName(candidatePath)) ?? string.Empty;
        return parentDirName.Contains(pivotToken, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddAvailableTfms(
        List<(string Path, string? Tfm)> candidateInfos,
        HashSet<string>? availableTfms)
    {
        if (availableTfms is null) return;
        foreach (var info in candidateInfos)
        {
            if (!string.IsNullOrWhiteSpace(info.Tfm))
            {
                availableTfms.Add(info.Tfm);
            }
        }
    }

    private static bool DoesCandidateMatchTfm((string Path, string? Tfm) candidate, string targetTfm) =>
        candidate.Path.Split(['/', '\\']).Any(s => MatchesTfmSegment(s, targetTfm)) ||
        (!string.IsNullOrWhiteSpace(candidate.Tfm) &&
         candidate.Tfm.Equals(targetTfm, StringComparison.OrdinalIgnoreCase));

    private static bool TrySelectCandidateForTfm(
        List<(string Path, string? Tfm)> candidateInfos,
        string targetTfm,
        out string? matchedPath,
        out string? matchedTfm)
    {
        var match = candidateInfos
            .Where(c => DoesCandidateMatchTfm(c, targetTfm))
            .OrderByDescending(c => File.GetLastWriteTimeUtc(c.Path))
            .FirstOrDefault();
        if (match.Path is not null)
        {
            matchedPath = match.Path;
            matchedTfm = match.Tfm ?? targetTfm;
            return true;
        }
        matchedPath = null;
        matchedTfm = null;
        return false;
    }

    private static bool TrySelectDeclaredTfmCandidate(
        List<(string Path, string? Tfm)> candidateInfos,
        List<string> declaredTfms,
        out string? matchedPath,
        out string? matchedTfm)
    {
        foreach (var declaredTfm in declaredTfms)
        {
            if (TrySelectCandidateForTfm(candidateInfos, declaredTfm, out matchedPath, out matchedTfm))
            {
                return true;
            }
        }
        matchedPath = null;
        matchedTfm = null;
        return false;
    }

    internal static List<(string FilePath, XDocument Doc)> LoadCsprojDocumentsWithImports(string entryPath)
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-discovery", $"Failed to load project XML '{fullPath}'.", ex);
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

    internal static (string? ArtifactsProjectName, string? PivotToken) ReadArtifactsProjectNameAndPivots(
        IReadOnlyList<(string FilePath, XDocument Doc)> projectDocs)
    {
        var (scalarProps, artifactsProjectName, rawPivots) = CollectArtifactsProjectProperties(projectDocs);
        var pivotToken = ExpandPivotsToken(rawPivots, scalarProps);
        return (artifactsProjectName, pivotToken);
    }

    private static (Dictionary<string, string> ScalarProps, string? ArtifactsProjectName, string? RawPivots)
        CollectArtifactsProjectProperties(IReadOnlyList<(string FilePath, XDocument Doc)> projectDocs)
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
        return (scalarProps, artifactsProjectName, rawPivots);
    }

    private static string? ExpandPivotsToken(string? rawPivots, Dictionary<string, string> scalarProps)
    {
        if (string.IsNullOrWhiteSpace(rawPivots)) return null;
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
            return cleaned;
        }
        return null;
    }

    internal static bool IsTfmLikeSegment(string? segment)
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

    internal static string? InferCandidateTfm(string dllPath, IReadOnlyList<string> declaredTfms)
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

    internal static string? TryReadAssemblyTfmFast(string dllPath)
    {
        try
        {
            using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return null;
            var reader = pe.GetMetadataReader();
            return ResolveAssemblyTargetFramework(reader, inferredTfm: null);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to read target framework metadata from '{dllPath}'.", ex);
            return null;
        }
    }

    internal static int ScoreTfmForDefaultSelection(string? tfm)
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

    internal static List<string> ResolveCandidateBinDirectories(
        string csprojPath,
        string projDir,
        string projBaseName,
        string? assemblyName,
        string? artifactsProjectName,
        IReadOnlyList<(string FilePath, XDocument Doc)> projectDocs)
    {
        var dirs = new List<string>();
        var artifactFolderNames = CollectArtifactFolderNames(artifactsProjectName, projBaseName, assemblyName);
        AddDirectoryIfExists(dirs, Path.Combine(projDir, "bin"));
        var propsDocs = CollectAncestorPropsAndArtifacts(projDir, projectDocs, dirs, artifactFolderNames);
        CollectOutputDirectoriesFromPropsDocs(propsDocs, projDir, dirs, artifactFolderNames);
        return dirs;
    }

    private static List<string> CollectArtifactFolderNames(
        string? artifactsProjectName,
        string projBaseName,
        string? assemblyName)
    {
        var artifactFolderNames = new List<string>();
        foreach (var n in new[] { artifactsProjectName, projBaseName, assemblyName })
        {
            if (!string.IsNullOrWhiteSpace(n) && !artifactFolderNames.Contains(n, StringComparer.OrdinalIgnoreCase))
            {
                artifactFolderNames.Add(n);
            }
        }
        return artifactFolderNames;
    }

    private static void AddDirectoryIfExists(List<string> dirs, string candidate)
    {
        try
        {
            var full = Path.GetFullPath(candidate);
            if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(full);
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to resolve candidate output directory '{candidate}'.", ex);
        }
    }

    private static void AddArtifactBinDirectories(
        List<string> dirs,
        string artifactsRoot,
        List<string> artifactFolderNames)
    {
        foreach (var folderName in artifactFolderNames)
        {
            AddDirectoryIfExists(dirs, Path.Combine(artifactsRoot, "bin", folderName));
        }
    }

    private static List<(string FilePath, XDocument Doc)> CollectAncestorPropsAndArtifacts(
        string projDir,
        IReadOnlyList<(string FilePath, XDocument Doc)> projectDocs,
        List<string> dirs,
        List<string> artifactFolderNames)
    {
        // Inspect .csproj, imported .props, and ancestor Directory.Build.props for ArtifactsPath / UseArtifactsOutput / BaseOutputPath
        var propsDocs = new List<(string FilePath, XDocument Doc)>(projectDocs);
        var cur = projDir;
        for (var depth = 0; depth < 8 && !string.IsNullOrEmpty(cur); depth++)
        {
            var dbp = Path.Combine(cur, "Directory.Build.props");
            if (File.Exists(dbp))
            {
                try
                {
                    propsDocs.Add((dbp, XDocument.Load(dbp)));
                }
                catch (Exception ex)
                {
                    ArchLensDiagnostics.Report("il-discovery", $"Failed to load ancestor build props '{dbp}'.", ex);
                }
            }
            AddArtifactBinDirectories(dirs, Path.Combine(cur, "artifacts"), artifactFolderNames);
            cur = Path.GetDirectoryName(cur);
        }
        return propsDocs;
    }

    private static void CollectOutputDirectoriesFromPropsDocs(
        List<(string FilePath, XDocument Doc)> propsDocs,
        string projDir,
        List<string> dirs,
        List<string> artifactFolderNames)
    {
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
                        AddArtifactsPathDirectory(propsDir, val, dirs, artifactFolderNames);
                    }
                    else if (local.Equals("UseArtifactsOutput", StringComparison.OrdinalIgnoreCase) &&
                             val.Equals("true", StringComparison.OrdinalIgnoreCase))
                    {
                        AddArtifactBinDirectories(dirs, Path.Combine(propsDir, "artifacts"), artifactFolderNames);
                    }
                    else if (local.Equals("BaseOutputPath", StringComparison.OrdinalIgnoreCase) &&
                             !val.Contains('$', StringComparison.Ordinal))
                    {
                        var rel = val.Replace('\\', Path.DirectorySeparatorChar);
                        AddDirectoryIfExists(dirs, Path.IsPathRooted(rel) ? rel : Path.Combine(propsDir, rel));
                    }
                }
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-discovery", $"Failed to inspect build props '{propsFile}'.", ex);
            }
        }
    }

    private static void AddArtifactsPathDirectory(
        string propsDir,
        string val,
        List<string> dirs,
        List<string> artifactFolderNames)
    {
        var expanded = val.Replace("$(MSBuildThisFileDirectory)", propsDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                          .Replace('\\', Path.DirectorySeparatorChar);
        if (expanded.Contains('$', StringComparison.Ordinal)) return;
        var artRoot = Path.IsPathRooted(expanded) ? expanded : Path.Combine(propsDir, expanded);
        AddArtifactBinDirectories(dirs, artRoot, artifactFolderNames);
    }

    internal static string? NormalizeOutputTfmSegment(string? segment)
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

    internal static bool MatchesTfmSegment(string segment, string targetTfm) =>
        segment.Equals(targetTfm, StringComparison.OrdinalIgnoreCase) ||
        segment.EndsWith("_" + targetTfm, StringComparison.OrdinalIgnoreCase);

    internal static List<string> ReadDeclaredTargetFrameworks(
        string csprojPath,
        IReadOnlyList<(string FilePath, XDocument Doc)>? projectDocs = null)
    {
        var result = new List<string>();
        var docs = projectDocs ?? LoadCsprojDocumentsWithImports(csprojPath);
        foreach (var (_, doc) in docs)
        {
            CollectTargetFrameworksFromDoc(doc, result);
        }

        if (result.Count == 0)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
            while (!string.IsNullOrWhiteSpace(dir))
            {
                var props = Path.Combine(dir, "Directory.Build.props");
                if (File.Exists(props))
                {
                    try
                    {
                        CollectTargetFrameworksFromDoc(XDocument.Load(props), result);
                    }
                    catch (Exception ex)
                    {
                        ArchLensDiagnostics.Report("il-discovery", $"Failed to read target frameworks from '{props}'.", ex);
                    }
                    if (result.Count > 0) break;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
        }
        return result;
    }

    private static void CollectTargetFrameworksFromDoc(XDocument doc, List<string> target)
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

    internal static string? ReadAssemblyName(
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
                    catch (Exception ex)
                    {
                        ArchLensDiagnostics.Report("il-discovery", $"Failed to read assembly name from '{p}'.", ex);
                    }
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return null;
    }

    internal static HashSet<string>? TryReadProjectDllNamesFromDepsJson(string directory)
    {
        try
        {
            var depsFiles = Directory.GetFiles(directory, "*.deps.json", SearchOption.TopDirectoryOnly);
            if (depsFiles.Length == 0) return null;

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var depsFile in depsFiles)
            {
                AddProjectDllNamesFromDepsFile(depsFile, result);
            }
            return result.Count > 0 ? result : null;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to read project assemblies from deps.json in '{directory}'.", ex);
            return null;
        }
    }

    private static void AddProjectDllNamesFromDepsFile(string depsFile, HashSet<string> result)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(depsFile));
        var root = doc.RootElement;
        if (!TryGetObjectProperty(root, "libraries", out var libraries)) return;
        var projectLibKeys = CollectProjectLibraryKeys(libraries);
        if (projectLibKeys.Count == 0) return;
        if (TryGetObjectProperty(root, "targets", out var targets))
        {
            AddProjectRuntimeDllNames(targets, projectLibKeys, result);
        }
    }

    private static bool TryGetObjectProperty(
        System.Text.Json.JsonElement element,
        string propertyName,
        out System.Text.Json.JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value) &&
            value.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            return true;
        }
        value = default;
        return false;
    }

    private static HashSet<string> CollectProjectLibraryKeys(System.Text.Json.JsonElement libraries)
    {
        var projectLibKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var libProp in libraries.EnumerateObject())
        {
            if (libProp.Value.TryGetProperty("type", out var typeEl) &&
                string.Equals(typeEl.GetString(), "project", StringComparison.OrdinalIgnoreCase))
            {
                projectLibKeys.Add(libProp.Name);
            }
        }
        return projectLibKeys;
    }

    private static void AddProjectRuntimeDllNames(
        System.Text.Json.JsonElement targets,
        HashSet<string> projectLibKeys,
        HashSet<string> result)
    {
        foreach (var targetProp in targets.EnumerateObject())
        {
            if (targetProp.Value.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            foreach (var pkgProp in targetProp.Value.EnumerateObject())
            {
                if (!projectLibKeys.Contains(pkgProp.Name)) continue;
                if (!TryGetObjectProperty(pkgProp.Value, "runtime", out var runtime)) continue;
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

    internal static bool IsFrameworkOrSystemDll(string assemblyName) =>
        assemblyName.Equals("System", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
        assemblyName.Equals("netstandard", StringComparison.OrdinalIgnoreCase);

    internal static bool HasManagedMetadata(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var peReader = new PEReader(stream);
            return peReader.HasMetadata;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to inspect managed metadata for '{filePath}'.", ex);
            return false;
        }
    }

    internal static (LoadedAssembly? Assembly, AssemblyOpenStatus Status) TryOpenAssembly(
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
            pdbProvider = TryOpenAdjacentPortablePdb(dllPath, peReader, diagnostics);
            if (pdbProvider is null)
            {
                pdbProvider = TryOpenEmbeddedPortablePdb(peReader);
            }

            var inferredTfm = Path.GetFileName(Path.GetDirectoryName(dllPath));
            var loaded = new LoadedAssembly(dllPath, asmName, projectName, inferredTfm, peStream, peReader, reader, pdbProvider, pdbProvider?.GetMetadataReader());
            return (loaded, AssemblyOpenStatus.Loaded);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to open assembly '{dllPath}'.", ex);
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

    private static MetadataReaderProvider? TryOpenAdjacentPortablePdb(
        string dllPath,
        PEReader peReader,
        List<ExtractionDiagnostic> diagnostics)
    {
        var pdbPath = Path.ChangeExtension(dllPath, ".pdb");
        if (!File.Exists(pdbPath)) return null;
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
                return candidateProvider;
            }
            candidateProvider.Dispose();
            diagnostics.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Info,
                $"Ignored mismatched PDB '{Path.GetFileName(pdbPath)}' for '{Path.GetFileName(dllPath)}' (PDB identity does not match PE CodeView debug directory).",
                "MetadataCodeGraphExtractor"));
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to read adjacent Portable PDB '{pdbPath}' for '{dllPath}'.", ex);
        }
        return null;
    }

    private static MetadataReaderProvider? TryOpenEmbeddedPortablePdb(PEReader peReader)
    {
        foreach (var entry in peReader.ReadDebugDirectory())
        {
            if (entry.Type != DebugDirectoryEntryType.EmbeddedPortablePdb) continue;
            try
            {
                return peReader.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-discovery", "Failed to read embedded Portable PDB metadata.", ex);
            }
        }
        return null;
    }

    internal static string? ExtractTargetFrameworkAttribute(MetadataReader reader)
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
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", "Failed to read TargetFrameworkAttribute metadata.", ex);
        }
        return null;
    }

    internal static string? ResolveAssemblyTargetFramework(MetadataReader reader, string? inferredTfm)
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

    internal static string? ExtractTargetPlatformAttribute(MetadataReader reader)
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
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", "Failed to read TargetPlatformAttribute metadata.", ex);
        }
        return null;
    }

    internal static string? NormalizeTargetPlatform(string raw)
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

    internal static string? NormalizeTargetFramework(string? raw)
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

    internal static AssemblyDiscoveryResult DiscoverAssembliesFromProjects(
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

        BuildProjectMaps(
            csprojs, out var directTestProjects, out var projectRefsByName, out var pathByName);
        var testSupportProjects = DetectIlTestSupportProjects(pathByName, projectRefsByName, directTestProjects);
        var explicitRootName = explicitRootProjectPath is not null
            ? Path.GetFileNameWithoutExtension(explicitRootProjectPath)
            : null;

        foreach (var csproj in csprojs)
        {
            ProcessProjectCandidate(
                csproj, rootDir, explicitRootName, options, diagnostics,
                directTestProjects, testSupportProjects, projectRefsByName,
                availableTfms, dlls, missing, projectNamesByDll,
                ref excludedTests, ref expected, ref anyTfmMatched);
        }

        if (!string.IsNullOrWhiteSpace(options.TargetFramework) && !anyTfmMatched && availableTfms.Count > 0)
        {
            throw new ArgumentException(
                $"Requested targetFramework '{options.TargetFramework}' did not match any built assembly in the target. Available target frameworks: {string.Join(", ", availableTfms.OrderBy(t => t, StringComparer.OrdinalIgnoreCase))}.",
                nameof(options.TargetFramework));
        }

        return new AssemblyDiscoveryResult(rootDir, dlls, expected, excludedTests, missing, projectNamesByDll, FromProjectFiles: true, NativeExeCandidates: [], ProjectRefsByName: projectRefsByName, ProjectFilePathsByName: pathByName);
    }

    private static void BuildProjectMaps(
        IReadOnlyList<string> csprojs,
        out HashSet<string> directTestProjects,
        out Dictionary<string, List<string>> projectRefsByName,
        out Dictionary<string, string> pathByName)
    {
        directTestProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        projectRefsByName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        pathByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
    }

    private static void ProcessProjectCandidate(
        string csproj,
        string rootDir,
        string? explicitRootName,
        ExtractionOptions options,
        List<ExtractionDiagnostic> diagnostics,
        HashSet<string> directTestProjects,
        HashSet<string> testSupportProjects,
        Dictionary<string, List<string>> projectRefsByName,
        HashSet<string> availableTfms,
        List<string> dlls,
        List<string> missing,
        Dictionary<string, string> projectNamesByDll,
        ref int excludedTests,
        ref int expected,
        ref bool anyTfmMatched)
    {
        var name = Path.GetFileNameWithoutExtension(csproj);
        var isExplicitRoot = explicitRootName is not null &&
                             name.Equals(explicitRootName, StringComparison.OrdinalIgnoreCase);
        var isExcluded = directTestProjects.Contains(name) ||
                         testSupportProjects.Contains(name) ||
                         IsAuxiliaryProject(name, csproj, rootDir);
        if (!options.IncludeTestProjects && !isExplicitRoot && isExcluded)
        {
            excludedTests++;
            return;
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

    internal static string? TryFindShallowSourceSolution(string rootDir, List<ExtractionDiagnostic> diagnostics)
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
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to scan source directories under '{rootDir}'.", ex);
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

    internal static List<string> FindRecursiveSourceFiles(string rootDir, string pattern)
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
            catch (Exception ex)
            {
                // Skip inaccessible directories
                ArchLensDiagnostics.Report("il-discovery", $"Failed to scan source directory '{current}'.", ex);
            }
        }
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    internal static bool IsTestProject(string name, string csprojPath)
    {
        if (IsDirectTestProjectName(name)) return true;
        if (IsTestProjectByPathAndName(name, csprojPath)) return true;
        return IsTestProjectByMsBuildMetadata(csprojPath);
    }

    private static bool IsTestProjectByPathAndName(string name, string csprojPath)
    {
        var normalized = csprojPath.Replace('\\', '/');
        var inSrc = normalized.Contains("/src/", StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith("src/", StringComparison.OrdinalIgnoreCase);
        var inTests = normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase) ||
                      normalized.Contains("/test/", StringComparison.OrdinalIgnoreCase) ||
                      normalized.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
                      normalized.StartsWith("test/", StringComparison.OrdinalIgnoreCase);
        return inTests && !inSrc &&
               (name.EndsWith("Test", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("TestApp", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("AotTest", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsTestProjectByMsBuildMetadata(string csprojPath)
    {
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
                .Any(IsTestPackageReference);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to inspect test project metadata for '{csprojPath}'.", ex);
            return false;
        }
    }

    private static bool IsTestPackageReference(string? pkg) =>
        !string.IsNullOrWhiteSpace(pkg) &&
        (pkg.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
         pkg.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
         pkg.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase) ||
         pkg.Equals("TUnit", StringComparison.OrdinalIgnoreCase) ||
         pkg.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase) ||
         pkg.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase));

    internal static List<(string FilePath, XDocument Doc)> LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(string csprojPath)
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
                catch (Exception ex)
                {
                    ArchLensDiagnostics.Report("il-discovery", $"Failed to read build props '{propsPath}'.", ex);
                    break;
                }
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        return docs;
    }

    internal static bool IsMatchingPortablePdb(PEReader peReader, MetadataReaderProvider pdbProvider)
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
        catch (Exception ex)
        {
            // Ignore unreadable debug directory or PDB header
            ArchLensDiagnostics.Report("il-discovery", "Failed to validate Portable PDB identity against PE debug directory.", ex);
        }
        return false;
    }

    internal static List<string> DiscoverProjectReferenceClosure(string rootCsproj)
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("il-discovery", $"Failed to read project reference closure from '{current}'.", ex);
            }
        }

        return result;
    }

    internal static bool IsAnalyzerOrNonOutputProjectReference(XElement pref)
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

    internal static List<string> ReadProjectReferenceNames(string csprojPath, string? selectedTargetFramework = null)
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
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to read project references from '{csprojPath}'.", ex);
        }
        return refs;
    }

    internal static bool MatchesTargetFrameworkConditions(XElement element, string? selectedTargetFramework)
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

    internal static bool EvaluateTargetFrameworkCondition(string condition, string? tfm)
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

    internal static string StripOuterParentheses(string expr)
    {
        var current = expr.Trim();
        while (HasMatchingOuterParentheses(current))
        {
            current = current[1..^1].Trim();
        }
        return current;
    }

    internal static bool HasMatchingOuterParentheses(string expr)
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

    internal static List<string> SplitTopLevelLogicalOperator(string expr, string op)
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

            if (depth == 0 && IsLogicalOperatorAt(expr, i, op))
            {
                parts.Add(expr[lastSplit..i].Trim());
                i += op.Length - 1;
                lastSplit = i + 1;
            }
        }
        if (parts.Count > 0) parts.Add(expr[lastSplit..].Trim());
        return parts;
    }

    private static bool IsLogicalOperatorAt(string expr, int index, string op)
    {
        if (index <= 0 || index + op.Length >= expr.Length) return false;
        if (!expr.AsSpan(index, op.Length).Equals(op.AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
        var before = expr[index - 1];
        var after = expr[index + op.Length];
        if (!char.IsWhiteSpace(before) && before != ')') return false;
        return char.IsWhiteSpace(after) || after == '(' || after == '!' || after == '\'';
    }

    internal static bool EvaluateSingleTfmConditionTerm(string term, string? tfm)
    {
        term = StripOuterParentheses(term);
        if (TryEvaluateBooleanConditionLiteral(term, out var booleanResult)) return booleanResult;

        if (!term.Contains("$(", StringComparison.Ordinal))
        {
            return EvaluateLiteralSingleQuotedCondition(term);
        }

        if (string.IsNullOrWhiteSpace(tfm) || !term.Contains("TargetFramework", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TryEvaluateTargetFrameworkEquality(term, tfm, out var equalityResult)) return equalityResult;
        if (TryEvaluateTargetFrameworkIdentifierEquality(term, tfm, out var identifierResult)) return identifierResult;
        if (TryEvaluateTargetFrameworkStartsWith(term, tfm, out var startsWithResult)) return startsWithResult;
        if (TryEvaluateTargetFrameworkCompatibility(term, tfm, out var compatibilityResult)) return compatibilityResult;
        return true;
    }

    private static bool TryEvaluateBooleanConditionLiteral(string term, out bool result)
    {
        if (term.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            term.Equals("'false'", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }
        if (term.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            term.Equals("'true'", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }
        result = false;
        return false;
    }

    private static bool EvaluateLiteralSingleQuotedCondition(string term)
    {
        var literalEq = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'([^']*)'\s*(==|!=)\s*'([^']*)'$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!literalEq.Success) return true;
        var eq = string.Equals(literalEq.Groups[1].Value, literalEq.Groups[3].Value, StringComparison.OrdinalIgnoreCase);
        return literalEq.Groups[2].Value == "==" ? eq : !eq;
    }

    private static bool TryEvaluateTargetFrameworkEquality(string term, string tfm, out bool result)
    {
        var eqMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'?\$\(TargetFramework\)'?\s*(==|!=)\s*'([^']*)'$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (eqMatch.Success)
        {
            var eq = string.Equals(tfm, eqMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            result = eqMatch.Groups[1].Value == "==" ? eq : !eq;
            return true;
        }

        var revMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'([^']*)'\s*(==|!=)\s*'?\$\(TargetFramework\)'?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revMatch.Success)
        {
            var eq = string.Equals(tfm, revMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            result = revMatch.Groups[2].Value == "==" ? eq : !eq;
            return true;
        }
        result = false;
        return false;
    }

    private static bool TryEvaluateTargetFrameworkIdentifierEquality(string term, string tfm, out bool result)
    {
        var idMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'?\$\(TargetFrameworkIdentifier\)'?\s*(==|!=)\s*'([^']*)'$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (idMatch.Success && GetIlTargetFrameworkIdentifier(tfm) is { } tfmId)
        {
            var eq = string.Equals(tfmId, idMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            result = idMatch.Groups[1].Value == "==" ? eq : !eq;
            return true;
        }

        var revIdMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'([^']*)'\s*(==|!=)\s*'?\$\(TargetFrameworkIdentifier\)'?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revIdMatch.Success && GetIlTargetFrameworkIdentifier(tfm) is { } revTfmId)
        {
            var eq = string.Equals(revTfmId, revIdMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            result = revIdMatch.Groups[2].Value == "==" ? eq : !eq;
            return true;
        }
        result = false;
        return false;
    }

    private static bool TryEvaluateTargetFrameworkStartsWith(string term, string tfm, out bool result)
    {
        var swMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^(!)?\s*'?\$\(TargetFramework\.StartsWith\('([^']+)'\)\)'?(?:\s*(==|!=)\s*'?(true|false)'?)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!swMatch.Success)
        {
            result = false;
            return false;
        }
        var res = tfm.StartsWith(swMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
        if (swMatch.Groups[1].Success) res = !res;
        if (swMatch.Groups[3].Success)
        {
            var exp = swMatch.Groups[4].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            res = swMatch.Groups[3].Value == "==" ? res == exp : res != exp;
        }
        result = res;
        return true;
    }

    private static bool TryEvaluateTargetFrameworkCompatibility(string term, string tfm, out bool result)
    {
        var compatMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^(!)?\s*'?\$\(\[MSBuild\]::IsTargetFrameworkCompatible\('?\$\(TargetFramework\)'?\s*,\s*'([^']+)'\)\)'?(?:\s*(==|!=)\s*'?(true|false)'?)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!compatMatch.Success)
        {
            result = false;
            return false;
        }
        var res = IsIlTfmCompatible(tfm, compatMatch.Groups[2].Value);
        if (compatMatch.Groups[1].Success) res = !res;
        if (compatMatch.Groups[3].Success)
        {
            var exp = compatMatch.Groups[4].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            res = compatMatch.Groups[3].Value == "==" ? res == exp : res != exp;
        }
        result = res;
        return true;
    }

    internal static string? GetIlTargetFrameworkIdentifier(string tfm)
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

    internal static bool IsIlTfmCompatible(string actualTfm, string requiredTfm)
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

    internal static (string Family, Version Version)? ParseIlTfmVersion(string tfm)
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

    internal static HashSet<string> DetectIlTestSupportProjects(
        Dictionary<string, string> pathByName,
        Dictionary<string, List<string>> refsByName,
        HashSet<string> directTestProjects)
    {
        var testSupport = SeedIlTestSupportProjects(pathByName, directTestProjects);
        PropagateIlTestSupportProjects(testSupport, pathByName, refsByName, directTestProjects);
        return testSupport;
    }

    private static HashSet<string> SeedIlTestSupportProjects(
        Dictionary<string, string> pathByName,
        HashSet<string> directTestProjects)
    {
        var testSupport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, filePath) in pathByName)
        {
            if (directTestProjects.Contains(name) ||
                IsBenchmarkProjectName(name) ||
                IsSampleOrExampleProjectName(name))
            {
                continue;
            }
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
        return testSupport;
    }

    private static void PropagateIlTestSupportProjects(
        HashSet<string> testSupport,
        Dictionary<string, string> pathByName,
        Dictionary<string, List<string>> refsByName,
        HashSet<string> directTestProjects)
    {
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

            if (AddTestOnlyReferencedProjects(pathByName, testSupport, testOrSupport, refByTest, refByProd))
            {
                changed = true;
            }
        }
    }

    private static bool AddTestOnlyReferencedProjects(
        Dictionary<string, string> pathByName,
        HashSet<string> testSupport,
        HashSet<string> testOrSupport,
        HashSet<string> refByTest,
        HashSet<string> refByProd)
    {
        var changed = false;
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
        return changed;
    }

    internal static bool IsBenchmarkProjectName(string name) =>
        name.Contains(".Benchmark", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Benchmark", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Benchmarks", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSampleOrExampleProjectName(string name) =>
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

    internal static (bool IsReusableLibrary, bool IsPackAsTool) ReadIlPackagingMetadata(
        string projectName,
        string relProjectPath,
        string outputKind,
        string csprojPath,
        string? selectedTfm)
    {
        var props = ReadPackagingProps(csprojPath, selectedTfm);
        var isReusable = DetermineIsReusableLibrary(
            outputKind, projectName, relProjectPath,
            props.EffectiveIsPackable, props.LocalIsPackable, props.EffectiveGenPkg, props.LocalGenPkg,
            props.PackageId, props.PackageTags);
        return (isReusable, props.PackAsTool);
    }

    private static (
        bool? EffectiveIsPackable,
        bool? LocalIsPackable,
        bool EffectiveGenPkg,
        bool LocalGenPkg,
        bool PackAsTool,
        string? PackageId,
        string? PackageTags) ReadPackagingProps(string csprojPath, string? selectedTfm)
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

            effectiveIsPackable = ParseNullableBool(ReadLastProjectProperty(orderedAll, "IsPackable", selectedTfm));
            localIsPackable = ParseNullableBool(ReadLastProjectProperty(localDocs, "IsPackable", selectedTfm));
            effectiveGenPkg = string.Equals(ReadLastProjectProperty(orderedAll, "GeneratePackageOnBuild", selectedTfm), "true", StringComparison.OrdinalIgnoreCase);
            localGenPkg = string.Equals(ReadLastProjectProperty(localDocs, "GeneratePackageOnBuild", selectedTfm), "true", StringComparison.OrdinalIgnoreCase);
            packAsTool = string.Equals(ReadLastProjectProperty(orderedAll, "PackAsTool", selectedTfm), "true", StringComparison.OrdinalIgnoreCase);
            packageId = ReadLastProjectProperty(orderedAll, "PackageId", selectedTfm);
            packageTags = ReadLastProjectProperty(orderedAll, "PackageTags", selectedTfm);
        }
        catch (Exception ex)
        {
            // Ignore malformed csproj XML
            ArchLensDiagnostics.Report("il-discovery", $"Failed to read packaging metadata from '{csprojPath}'.", ex);
        }

        return (effectiveIsPackable, localIsPackable, effectiveGenPkg, localGenPkg, packAsTool, packageId, packageTags);
    }

    private static string? ReadLastProjectProperty(
        IEnumerable<(string FilePath, XDocument Doc)> docs,
        string propName,
        string? selectedTfm) =>
        docs.SelectMany(d => d.Doc.Descendants())
            .Where(e => e.Name.LocalName == propName && MatchesTargetFrameworkConditions(e, selectedTfm))
            .Select(e => e.Value?.Trim())
            .LastOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static bool? ParseNullableBool(string? raw) =>
        string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            ? true
            : string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)
                ? false
                : null;

    private static bool DetermineIsReusableLibrary(
        string outputKind,
        string projectName,
        string relProjectPath,
        bool? effectiveIsPackable,
        bool? localIsPackable,
        bool effectiveGenPkg,
        bool localGenPkg,
        string? packageId,
        string? packageTags)
    {
        if (!string.Equals(outputKind, "DynamicallyLinkedLibrary", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (localGenPkg && localIsPackable != false)
        {
            return true;
        }

        if (effectiveIsPackable != false &&
            (effectiveIsPackable == true ||
             effectiveGenPkg ||
             !string.IsNullOrWhiteSpace(packageId) ||
             !string.IsNullOrWhiteSpace(packageTags)))
        {
            return true;
        }

        var normRel = relProjectPath.Replace('\\', '/');
        return IsReusableLibraryByPathOrName(normRel, projectName);
    }

    private static bool IsReusableLibraryByPathOrName(string normRel, string projectName) =>
        normRel.StartsWith("../", StringComparison.Ordinal) ||
        normRel.StartsWith("vendor/", StringComparison.OrdinalIgnoreCase) ||
        normRel.Contains("/vendor/", StringComparison.OrdinalIgnoreCase) ||
        projectName.EndsWith(".Abstractions", StringComparison.OrdinalIgnoreCase) ||
        projectName.EndsWith(".Contracts", StringComparison.OrdinalIgnoreCase) ||
        projectName.EndsWith(".Sdk", StringComparison.OrdinalIgnoreCase) ||
        projectName.EndsWith(".Primitives", StringComparison.OrdinalIgnoreCase);

    internal static bool IsBuildAutomationProjectName(string name) =>
        name.Equals("_build", StringComparison.OrdinalIgnoreCase);

    internal static bool IsBuildAutomationPackageName(string pkg) =>
        pkg.Equals("Nuke.Common", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("Nuke.Common.", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("Cake.Frosting", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("Cake.Frosting.", StringComparison.OrdinalIgnoreCase) ||
        pkg.Equals("Cake.Core", StringComparison.OrdinalIgnoreCase) ||
        pkg.StartsWith("Cake.Core.", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAuxiliaryProject(string name, string csprojPath, string? rootDir)
    {
        if (IsBenchmarkProjectName(name) ||
            IsBuildAutomationProjectName(name) ||
            IsSampleOrExampleProjectName(name))
        {
            return true;
        }

        if (HasAuxiliaryProjectMsBuildMetadata(csprojPath)) return true;
        return IsAuxiliaryProjectByRelativePath(csprojPath, rootDir);
    }

    private static bool HasAuxiliaryProjectMsBuildMetadata(string csprojPath)
    {
        try
        {
            var docs = LoadCsprojDocumentsWithImportsAndDirectoryBuildProps(csprojPath);
            var hasAuxiliaryPkg = docs
                .SelectMany(d => d.Doc.Descendants())
                .Where(e => e.Name.LocalName == "PackageReference")
                .Select(e => e.Attribute("Include")?.Value)
                .Any(IsAuxiliaryPackageReference);
            if (hasAuxiliaryPkg)
            {
                return true;
            }

            var hasNukeRootDir = docs
                .Where(d => !Path.GetFileName(d.FilePath).Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase))
                .SelectMany(d => d.Doc.Descendants())
                .Any(IsNukeRootDirectoryElement);
            if (hasNukeRootDir)
            {
                return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            // Ignore malformed csproj XML
            ArchLensDiagnostics.Report("il-discovery", $"Failed to inspect auxiliary project metadata for '{csprojPath}'.", ex);
        }
        return false;
    }

    private static bool IsAuxiliaryPackageReference(string? pkg) =>
        !string.IsNullOrWhiteSpace(pkg) &&
        (pkg.Equals("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase) ||
         pkg.StartsWith("BenchmarkDotNet.", StringComparison.OrdinalIgnoreCase) ||
         IsBuildAutomationPackageName(pkg));

    private static bool IsNukeRootDirectoryElement(XElement e) =>
        e.Name.LocalName == "NukeRootDirectory" && !string.IsNullOrWhiteSpace(e.Value);

    private static bool IsAuxiliaryProjectByRelativePath(string csprojPath, string? rootDir)
    {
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
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("il-discovery", $"Failed to compute relative project path for '{csprojPath}'.", ex);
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
            if (IsBuildOrBenchmarkPathSegment(seg))
            {
                return true;
            }
            if (!inSrc && IsLooseAuxiliaryPathSegment(seg))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsBuildOrBenchmarkPathSegment(string seg) =>
        seg.Equals("benchmarks", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("benchmark", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("_build", StringComparison.OrdinalIgnoreCase);

    private static bool IsLooseAuxiliaryPathSegment(string seg) =>
        seg.Equals("sandbox", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("sandboxes", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("samples", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("sample", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("examples", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("example", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("build", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
        seg.Equals("test", StringComparison.OrdinalIgnoreCase);

    internal static bool IsDirectTestProjectName(string name) =>
        name.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".IntegrationTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".FunctionalTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".EndToEndTests", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Specs", StringComparison.OrdinalIgnoreCase);

    internal static bool IsTestSupportProjectName(string name) =>
        name.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
        name.Contains(".Test.", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestSupport", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".Testing", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestHelpers", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestUtilities", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestFixtures", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".TestUtils", StringComparison.OrdinalIgnoreCase);

    internal static bool IsTestProjectName(string name) =>
        IsDirectTestProjectName(name) || IsTestSupportProjectName(name) || IsBenchmarkProjectName(name) || IsSampleOrExampleProjectName(name);

}

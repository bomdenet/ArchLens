using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace ArchLens.Extraction.Roslyn;

internal static class RoslynTargetResolver
{
    internal static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool IsImplicitlyCompiledDocument(Project project, string projDir, string fullPath)
    {
        var csprojPath = project.FilePath;
        if (string.IsNullOrWhiteSpace(csprojPath) || !File.Exists(csprojPath))
        {
            // Conservative fallback: without project metadata, do not inject a new document into the warm solution.
            return false;
        }

        try
        {
            var defaultCompileItems = true;
            var includePatterns = new List<string>();
            var removePatterns = new List<string>();
            var unknownRemovePattern = false;

            foreach (var input in EnumerateProjectInputFiles(csprojPath).Distinct(PathKeyComparer))
            {
                if (!File.Exists(input)) continue;
                if (!TryLoadDocument(input, out var document))
                {
                    continue;
                }

                ProcessCompileDocument(
                    document!,
                    input,
                    csprojPath,
                    ref defaultCompileItems,
                    includePatterns,
                    removePatterns,
                    ref unknownRemovePattern);
            }

            if (unknownRemovePattern)
            {
                return false;
            }

            var relativePath = Path.GetRelativePath(projDir, fullPath).Replace('\\', '/');
            if (removePatterns.Any(pattern => GlobMatches(relativePath, pattern)))
            {
                return false;
            }

            if (defaultCompileItems)
            {
                return true;
            }

            return includePatterns.Any(pattern => GlobMatches(relativePath, pattern));
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("target-resolver", $"Failed to evaluate implicit compile items for '{fullPath}' in '{csprojPath}'.", ex);
            return false;
        }
    }

    private static IEnumerable<string> EnumerateProjectInputFiles(string csprojPath)
    {
        yield return csprojPath;
        foreach (var file in CsprojMetadataReader.FindAncestorMsBuildFiles(csprojPath))
        {
            yield return file;
        }
        foreach (var file in CsprojMetadataReader.ReadImportedProjectFiles(csprojPath))
        {
            yield return file;
        }
    }

    private static bool TryLoadDocument(string input, out XDocument? document)
    {
        try
        {
            document = XDocument.Load(input);
            return true;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("target-resolver", $"Failed to load project input XML '{input}'.", ex);
            document = null;
            return false;
        }
    }

    private static void ProcessCompileDocument(
        XDocument document,
        string input,
        string csprojPath,
        ref bool defaultCompileItems,
        List<string> includePatterns,
        List<string> removePatterns,
        ref bool unknownRemovePattern)
    {
        var isProjectFile = string.Equals(input, csprojPath, PathComparison);
        foreach (var element in document.Descendants())
        {
            if (IsEnableDefaultCompileItemsElement(element))
            {
                if (DisablesDefaultCompileItems(element.Value.Trim()))
                {
                    defaultCompileItems = false;
                }
                continue;
            }

            if (!element.Name.LocalName.Equals("Compile", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AddCompileIncludePatterns(element, isProjectFile, includePatterns);
            AddCompileRemovePatterns(element, removePatterns, ref unknownRemovePattern);
        }
    }

    private static bool IsEnableDefaultCompileItemsElement(XElement element) =>
        element.Name.LocalName.Equals("EnableDefaultCompileItems", StringComparison.OrdinalIgnoreCase) ||
        element.Name.LocalName.Equals("EnableDefaultItems", StringComparison.OrdinalIgnoreCase);

    private static bool DisablesDefaultCompileItems(string raw) =>
        raw.Contains("$(", StringComparison.Ordinal) ||
        (bool.TryParse(raw, out var enabled) && !enabled);

    private static void AddCompileIncludePatterns(
        XElement element,
        bool isProjectFile,
        List<string> includePatterns)
    {
        var include = (string?)element.Attribute("Include");
        if (isProjectFile &&
            !string.IsNullOrWhiteSpace(include) &&
            !HasCondition(element))
        {
            includePatterns.AddRange(include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
    }

    private static void AddCompileRemovePatterns(
        XElement element,
        List<string> removePatterns,
        ref bool unknownRemovePattern)
    {
        AddPatternList((string?)element.Attribute("Remove"), removePatterns, ref unknownRemovePattern);
        AddPatternList((string?)element.Attribute("Exclude"), removePatterns, ref unknownRemovePattern);
    }

    private static void AddPatternList(
        string? rawPatterns,
        List<string> removePatterns,
        ref bool unknownRemovePattern)
    {
        if (string.IsNullOrWhiteSpace(rawPatterns))
        {
            return;
        }
        var patterns = rawPatterns.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (patterns.Any(p => p.Contains("$(", StringComparison.Ordinal)))
        {
            unknownRemovePattern = true;
        }
        removePatterns.AddRange(patterns);
    }

    internal static bool HasCondition(XElement element)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            if (current.Attribute("Condition") is not null)
            {
                return true;
            }
        }
        return false;
    }

    internal static bool GlobMatches(string relativePath, string rawPattern)
    {
        var pattern = rawPattern.Trim();
        if (pattern.Length == 0 || pattern.Contains("$(", StringComparison.Ordinal))
        {
            return false;
        }

        pattern = pattern.Replace('\\', '/');
        if (pattern.StartsWith("./", StringComparison.Ordinal))
        {
            pattern = pattern[2..];
        }
        if (pattern.StartsWith('/'))
        {
            return false;
        }

        var regex = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        i++;
                        regex.Append("(?:.*/)?");
                    }
                    else
                    {
                        regex.Append(".*");
                    }
                }
                else
                {
                    regex.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                regex.Append("[^/]");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }
        regex.Append('$');
        return Regex.IsMatch(relativePath, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal static bool HasStructuralChange(IReadOnlySet<string> changedFilePaths) =>
        changedFilePaths.Any(path =>
        {
            var ext = Path.GetExtension(path);
            var fileName = Path.GetFileName(path);
            return ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".props", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".targets", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".razor", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cshtml", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".xaml", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".axaml", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals("project.assets.json", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals("global.json", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase) ||
                   fileName.Equals(".globalconfig", StringComparison.OrdinalIgnoreCase);
        });

    internal static (HashSet<string> DirtyProjects, bool HasUnmappedProductionChange) FindDirtyProjectsWithDependents(
        CodeGraph previousGraph,
        string rootDir,
        IReadOnlySet<string> changedFilePaths,
        bool includeTestProjects)
    {
        var projectDirs = previousGraph.Projects
            .Select(p =>
            {
                var fullCsproj = Path.GetFullPath(Path.Combine(rootDir, p.FilePath));
                var dir = Path.GetDirectoryName(fullCsproj) ?? rootDir;
                if (!dir.EndsWith(Path.DirectorySeparatorChar))
                {
                    dir += Path.DirectorySeparatorChar;
                }
                return (p.Name, Dir: dir);
            })
            .OrderByDescending(x => x.Dir.Length)
            .ToList();

        var dirty = new HashSet<string>(StringComparer.Ordinal);
        foreach (var changed in changedFilePaths)
        {
            var full = Path.GetFullPath(changed);
            var owner = projectDirs.FirstOrDefault(p => full.StartsWith(p.Dir, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(owner.Name))
            {
                // If test projects are excluded and this file lives inside a test project directory, ignore it
                if (!includeTestProjects && IsInsideExcludedTestProject(full, rootDir))
                {
                    continue;
                }
                return (dirty, true);
            }
            dirty.Add(owner.Name);
        }

        var reverseRefs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var proj in previousGraph.Projects)
        {
            foreach (var r in proj.ProjectReferences)
            {
                if (!reverseRefs.TryGetValue(r, out var dependents))
                {
                    dependents = [];
                    reverseRefs[r] = dependents;
                }
                dependents.Add(proj.Name);
            }
        }

        var queue = new Queue<string>(dirty);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!reverseRefs.TryGetValue(current, out var dependents))
            {
                continue;
            }
            foreach (var dep in dependents)
            {
                if (dirty.Add(dep))
                {
                    queue.Enqueue(dep);
                }
            }
        }

        return (dirty, false);
    }

    internal static bool IsInsideExcludedTestProject(string filePath, string rootDir)
    {
        var normRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
        var dir = Path.GetDirectoryName(filePath);
        while (!string.IsNullOrWhiteSpace(dir))
        {
            if (Directory.Exists(dir))
            {
                var csproj = Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (csproj is not null)
                {
                    var name = Path.GetFileNameWithoutExtension(csproj);
                    var meta = new Dictionary<string, CsprojMetadata>(StringComparer.OrdinalIgnoreCase)
                    {
                        [csproj] = CsprojMetadataReader.Read(csproj)
                    };
                    return CsprojMetadataReader.IsTestProject(name, csproj, meta) ||
                           CsprojMetadataReader.IsAuxiliaryProject(name, csproj, rootDir, meta);
                }
            }

            if (Path.TrimEndingDirectorySeparator(dir).Equals(normRoot, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }

        return false;
    }

    internal static List<string> ParseSlnxProjectPaths(string slnxPath, List<ExtractionDiagnostic> diagnostics)
    {
        var baseDir = Path.GetDirectoryName(slnxPath) ?? Directory.GetCurrentDirectory();
        var doc = XDocument.Load(slnxPath);
        var projectPaths = doc.Descendants()
            .Where(e => e.Name.LocalName.Equals("Project", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Attribute("Path")?.Value)
            .Where(p => !string.IsNullOrWhiteSpace(p) && p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFullPath(Path.Combine(baseDir, p!.Replace('\\', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existing = new List<string>();
        foreach (var path in projectPaths)
        {
            if (!File.Exists(path))
            {
                diagnostics.Add(new ExtractionDiagnostic(
                    ExtractionDiagnosticSeverity.Warning,
                    $"Project listed in .slnx not found: {path}",
                    slnxPath));
                continue;
            }
            existing.Add(path);
        }

        return existing;
    }

    internal static ArchitectureSnapshot CreateSnapshot(string resolvedTarget, CodeGraph graph) =>
        new(
            SnapshotId: $"snap-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}",
            TargetPath: resolvedTarget,
            CapturedAt: DateTimeOffset.UtcNow,
            Graph: graph);

    internal static string ResolveTargetFile(string targetPath, List<ExtractionDiagnostic>? diagnostics = null)
    {
        var fullPath = Path.GetFullPath(targetPath);
        if (File.Exists(fullPath))
        {
            EnsureSupportedFileTarget(fullPath);
            return fullPath;
        }

        if (!Directory.Exists(fullPath))
        {
            throw new FileNotFoundException($"Target path does not exist: '{fullPath}'.", fullPath);
        }

        if (TryResolveSolutionSelection(fullPath, diagnostics, out var chosenSolution))
        {
            return chosenSolution;
        }

        var csprojs = Directory.GetFiles(fullPath, "*.csproj", SearchOption.TopDirectoryOnly);
        if (csprojs.Length == 1) return csprojs[0];
        if (csprojs.Length > 1) return fullPath;

        // Check 1 level deep in standard source folders (src/, Source/) for a .slnx/.sln
        // (e.g. Bogus/Source/Bogus.sln) before falling back to recursive scanning.
        if (TryFindShallowSourceSolution(fullPath, diagnostics) is { } shallowSln)
        {
            return shallowSln;
        }

        // Fall back to recursive discovery (e.g., passing 'src/' subdirectory)
        if (TryResolveRecursiveTarget(fullPath) is { } recursiveTarget)
        {
            return recursiveTarget;
        }

        ThrowIfBinaryDirectory(fullPath);
        throw new FileNotFoundException($"No .slnx, .sln, or .csproj file found in directory '{fullPath}'.", fullPath);
    }

    private static void EnsureSupportedFileTarget(string fullPath)
    {
        var ext = Path.GetExtension(fullPath);
        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || ext.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException(
                $"The Roslyn backend requires C# source files (.slnx, .sln, .csproj, or a source directory), not a compiled binary ('{fullPath}'). Use backend 'auto' or 'il' instead.");
        }
    }

    private static bool TryResolveSolutionSelection(
        string fullPath,
        List<ExtractionDiagnostic>? diagnostics,
        out string chosen)
    {
        var slnxFiles = Directory.GetFiles(fullPath, "*.slnx", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var slnFiles = Directory.GetFiles(fullPath, "*.sln", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (slnxFiles.Length == 0 && slnFiles.Length == 0)
        {
            chosen = string.Empty;
            return false;
        }

        var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
        var preferred = slnxFiles.Length > 0 ? slnxFiles : slnFiles;
        var selectedSolution = preferred.FirstOrDefault(f =>
            Path.GetFileNameWithoutExtension(f).Equals(dirName, StringComparison.OrdinalIgnoreCase))
            ?? preferred[0];
        chosen = selectedSolution;
        var allSolutions = slnxFiles.Concat(slnFiles).ToArray();
        if (allSolutions.Length > 1)
        {
            var others = allSolutions.Where(f => !string.Equals(f, selectedSolution, StringComparison.OrdinalIgnoreCase))
                .Select(Path.GetFileName);
            diagnostics?.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Warning,
                $"Multiple solution files found in '{fullPath}'; selected '{Path.GetFileName(selectedSolution)}' (ignored: {string.Join(", ", others)}). Pass the explicit solution file path to analyze a different solution."));
        }
        return true;
    }

    private static string? TryResolveRecursiveTarget(string fullPath)
    {
        var nestedSlnx = FindRecursiveSourceFiles(fullPath, "*.slnx");
        if (nestedSlnx.Count == 1) return nestedSlnx[0];

        var nestedSln = FindRecursiveSourceFiles(fullPath, "*.sln");
        if (nestedSln.Count == 1) return nestedSln[0];

        var nestedCsprojs = FindRecursiveSourceFiles(fullPath, "*.csproj");
        if (nestedCsprojs.Count == 1) return nestedCsprojs[0];
        if (nestedCsprojs.Count > 1) return fullPath;

        return null;
    }

    private static void ThrowIfBinaryDirectory(string fullPath)
    {
        if (Directory.GetFiles(fullPath, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(fullPath, "*.exe", SearchOption.TopDirectoryOnly).Length > 0)
        {
            throw new NotSupportedException(
                $"The Roslyn backend requires C# source files (.slnx, .sln, .csproj, or a source directory), not a compiled binary directory ('{fullPath}'). Use backend 'auto' or 'il' instead.");
        }
    }

    internal static string? TryFindShallowSourceSolution(string rootDir, List<ExtractionDiagnostic>? diagnostics)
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
            ArchLensDiagnostics.Report("target-resolver", $"Failed to inspect shallow source directories under '{rootDir}'.", ex);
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
            diagnostics?.Add(new ExtractionDiagnostic(
                ExtractionDiagnosticSeverity.Warning,
                $"Multiple solution files found under source directories of '{rootDir}'; selected '{Path.GetRelativePath(rootDir, chosen).Replace('\\', '/')}' (ignored: {string.Join(", ", others)}). Pass the explicit solution file path to analyze a different solution."));
        }

        return chosen;
    }

    internal static bool HasSourceTargetInDirectory(string dir)
    {
        if (Directory.GetFiles(dir, "*.slnx", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(dir, "*.sln", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(dir, "*.csproj", SearchOption.TopDirectoryOnly).Length > 0)
        {
            return true;
        }

        // If top-level has compiled .dll or .exe binaries and no top-level source files, let IL extractor handle it
        if (Directory.GetFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Length > 0 ||
            Directory.GetFiles(dir, "*.exe", SearchOption.TopDirectoryOnly).Length > 0)
        {
            return false;
        }

        return FindRecursiveSourceFiles(dir, "*.slnx").Count > 0 ||
               FindRecursiveSourceFiles(dir, "*.sln").Count > 0 ||
               FindRecursiveSourceFiles(dir, "*.csproj").Count > 0;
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
                // Skip inaccessible directories during recursive discovery
                ArchLensDiagnostics.Report("target-resolver", $"Failed to enumerate source directory '{current}'.", ex);
            }
        }
        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

}

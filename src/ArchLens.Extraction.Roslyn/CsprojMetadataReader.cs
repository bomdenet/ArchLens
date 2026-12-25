using System.Xml.Linq;
using ArchLens.Model;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal sealed record CsprojMetadata(
    string? TargetFramework,
    IReadOnlyList<string> TargetFrameworks,
    IReadOnlyList<string> PackageReferences,
    IReadOnlyList<string> ProjectReferences,
    string? RootNamespace = null,
    bool IsTestProject = false,
    string? AssemblyName = null,
    bool? IsPackable = null,
    bool GeneratePackageOnBuild = false,
    string? PackageId = null,
    string? PackageTags = null,
    bool IsBuildAutomationProject = false,
    bool PackAsTool = false,
    bool LocalGeneratePackageOnBuild = false,
    bool? LocalIsPackable = null);

internal static class CsprojMetadataReader
{
    public static CsprojMetadata Read(string csprojPath, string? selectedTargetFramework = null)
    {
        try
        {
            var docs = LoadProjectDocumentsWithImports(csprojPath, selectedTargetFramework);
            if (docs.Count == 0)
            {
                return new CsprojMetadata(null, [], [], [], null, false, null);
            }

            var allDocs = BuildAllDocuments(csprojPath, selectedTargetFramework, docs);
            var tfms = CollectProjectTargetFrameworks(csprojPath, docs);

            var packages = ReadPackageReferences(allDocs, selectedTargetFramework);
            var projRefs = ReadProjectReferences(allDocs, selectedTargetFramework);
            var rootNs = ReadLastProperty(allDocs, "RootNamespace", selectedTargetFramework, excludePropertyExpressions: true);
            var assemblyName = ReadLastProperty(allDocs, "AssemblyName", selectedTargetFramework, excludePropertyExpressions: true);
            var isTestProject = string.Equals(
                ReadLastProperty(allDocs, "IsTestProject", selectedTargetFramework, excludePropertyExpressions: false),
                "true",
                StringComparison.OrdinalIgnoreCase);
            var isPackable = ReadNullableBoolProperty(allDocs, "IsPackable", selectedTargetFramework);
            var localIsPackable = ReadNullableBoolProperty(docs, "IsPackable", selectedTargetFramework);
            var generatePackageOnBuild = string.Equals(
                ReadLastProperty(allDocs, "GeneratePackageOnBuild", selectedTargetFramework, excludePropertyExpressions: false),
                "true",
                StringComparison.OrdinalIgnoreCase);
            var localGeneratePackageOnBuild = string.Equals(
                ReadLastProperty(docs, "GeneratePackageOnBuild", selectedTargetFramework, excludePropertyExpressions: false),
                "true",
                StringComparison.OrdinalIgnoreCase);
            var packAsTool = string.Equals(
                ReadLastProperty(allDocs, "PackAsTool", selectedTargetFramework, excludePropertyExpressions: false),
                "true",
                StringComparison.OrdinalIgnoreCase);
            var packageId = ReadLastProperty(allDocs, "PackageId", selectedTargetFramework, excludePropertyExpressions: false);
            var packageTags = ReadLastProperty(allDocs, "PackageTags", selectedTargetFramework, excludePropertyExpressions: false);

            var hasNukeRootDir = docs
                .SelectMany(d => d.Descendants())
                .Any(e => e.Name.LocalName == "NukeRootDirectory" &&
                          !string.IsNullOrWhiteSpace(e.Value));
            var hasBuildAutomationPkg = packages.Any(IsBuildAutomationPackageName);
            var isBuildAutomationProject = hasNukeRootDir || hasBuildAutomationPkg;

            return new CsprojMetadata(
                tfms.FirstOrDefault(), tfms, packages, projRefs, rootNs, isTestProject, assemblyName,
                isPackable, generatePackageOnBuild, packageId, packageTags, isBuildAutomationProject,
                packAsTool, localGeneratePackageOnBuild, localIsPackable);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("csproj", $"Failed to read project metadata from '{csprojPath}'.", ex);
            return new CsprojMetadata(null, [], [], [], null, false, null);
        }
    }

    // Include effective ancestor Directory.Build.props BEFORE project documents (outermost -> nearest -> project)
    // so MSBuild last-wins property evaluation allows .csproj to override Directory.Build.props.
    private static List<XDocument> BuildAllDocuments(
        string csprojPath,
        string? selectedTargetFramework,
        List<XDocument> docs)
    {
        var allDocs = new List<XDocument>();
        var ancestorProps = FindEffectiveAncestorDirectoryBuildProps(csprojPath);
        for (var i = ancestorProps.Count - 1; i >= 0; i--)
        {
            allDocs.AddRange(LoadProjectDocumentsWithImports(ancestorProps[i], selectedTargetFramework));
        }
        allDocs.AddRange(docs);
        return allDocs;
    }

    private static List<string> CollectProjectTargetFrameworks(string csprojPath, List<XDocument> docs)
    {
        var tfms = new List<string>();
        foreach (var doc in docs)
        {
            CollectTargetFrameworksFromDocument(doc, tfms);
        }

        if (tfms.Count != 0)
        {
            return tfms;
        }

        // Inherit TargetFramework(s) from nearest ancestor Directory.Build.props / Directory.Packages.props if not declared locally
        foreach (var propsPath in FindAncestorDirectoryProps(csprojPath))
        {
            try
            {
                var propsDoc = XDocument.Load(propsPath);
                CollectTargetFrameworksFromDocument(propsDoc, tfms);
                if (tfms.Count > 0)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                // Ignore unreadable props file
                ArchLensDiagnostics.Report("csproj", $"Failed to read ancestor props file '{propsPath}' for target framework inheritance.", ex);
            }
        }
        return tfms;
    }

    private static List<string> ReadPackageReferences(
        IEnumerable<XDocument> docs,
        string? selectedTargetFramework)
    {
        return docs
            .SelectMany(d => d.Descendants())
            .Where(e => e.Name.LocalName == "PackageReference" &&
                        MatchesTargetFrameworkConditions(e, selectedTargetFramework))
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> ReadProjectReferences(
        IEnumerable<XDocument> docs,
        string? selectedTargetFramework)
    {
        return docs
            .SelectMany(d => d.Descendants())
            .Where(e => e.Name.LocalName == "ProjectReference" &&
                        !IsAnalyzerOnlyProjectReference(e) &&
                        MatchesTargetFrameworkConditions(e, selectedTargetFramework))
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string? ReadLastProperty(
        IEnumerable<XDocument> docs,
        string propertyName,
        string? selectedTargetFramework,
        bool excludePropertyExpressions)
    {
        return docs
            .SelectMany(d => d.Descendants())
            .Where(e => e.Name.LocalName == propertyName &&
                        MatchesTargetFrameworkConditions(e, selectedTargetFramework))
            .Select(e => e.Value?.Trim())
            .LastOrDefault(v => !string.IsNullOrWhiteSpace(v) &&
                                (!excludePropertyExpressions || !v.Contains("$(", StringComparison.Ordinal)));
    }

    private static bool? ReadNullableBoolProperty(
        IEnumerable<XDocument> docs,
        string propertyName,
        string? selectedTargetFramework)
    {
        var raw = ReadLastProperty(docs, propertyName, selectedTargetFramework, excludePropertyExpressions: false);
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return null;
    }

    public static IReadOnlyList<string> ReadImportedProjectFiles(string csprojPath)
    {
        var imported = new List<string>();
        var comparer = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var visited = new HashSet<string>(comparer);

        VisitImportedProject(imported, visited, csprojPath, recordSelf: false, depth: 0);
        foreach (var buildPropsPath in FindEffectiveAncestorDirectoryBuildProps(csprojPath))
        {
            VisitImportedProject(imported, visited, buildPropsPath, recordSelf: false, depth: 0);
        }
        return imported;
    }

    private static void VisitImportedProject(
        List<string> imported,
        HashSet<string> visited,
        string filePath,
        bool recordSelf,
        int depth)
    {
        if (depth > 16) return;
        var fullPath = Path.GetFullPath(filePath);
        if (!visited.Add(fullPath) || !File.Exists(fullPath)) return;
        if (recordSelf)
        {
            imported.Add(fullPath);
        }

        if (!TryLoadXDocument(fullPath, out var doc) || doc is null)
        {
            return;
        }

        var dir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(dir)) return;

        foreach (var importEl in doc.Descendants().Where(e => e.Name.LocalName == "Import"))
        {
            VisitImportElement(imported, visited, dir, importEl, depth);
        }
    }

    private static void VisitImportElement(
        List<string> imported,
        HashSet<string> visited,
        string dir,
        XElement importEl,
        int depth)
    {
        var rawProj = importEl.Attribute("Project")?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(rawProj)) return;

        var expanded = rawProj.Replace("$(MSBuildThisFileDirectory)", dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (expanded.Contains("$(", StringComparison.Ordinal)) return;

        var normalized = expanded.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var resolved = Path.IsPathRooted(normalized) ? normalized : Path.Combine(dir, normalized);
        VisitImportedProject(imported, visited, resolved, recordSelf: true, depth + 1);
    }

    private static bool TryLoadXDocument(string path, out XDocument? document)
    {
        try
        {
            document = XDocument.Load(path);
            return true;
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("csproj", $"Failed to load project XML '{path}'.", ex);
            document = null;
            return false;
        }
    }

    private static List<string> FindEffectiveAncestorDirectoryBuildProps(string csprojPath)
    {
        var results = new List<string>();
        var allAncestors = FindAncestorDirectoryBuildProps(csprojPath);
        foreach (var propsPath in allAncestors)
        {
            results.Add(propsPath);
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
                ArchLensDiagnostics.Report("csproj", $"Failed to read ancestor build props '{propsPath}' while checking GetPathOfFileAbove.", ex);
                break;
            }
        }
        return results;
    }

    private static List<XDocument> LoadProjectDocumentsWithImports(string entryPath, string? selectedTargetFramework)
    {
        var docs = new List<XDocument>();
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
                ArchLensDiagnostics.Report("csproj", $"Failed to load project XML '{fullPath}'.", ex);
                return;
            }

            docs.Add(doc);
            var dir = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(dir)) return;

            foreach (var importEl in doc.Descendants().Where(e => e.Name.LocalName == "Import"))
            {
                if (!MatchesTargetFrameworkConditions(importEl, selectedTargetFramework))
                {
                    continue;
                }

                var rawProj = importEl.Attribute("Project")?.Value?.Trim();
                if (string.IsNullOrWhiteSpace(rawProj))
                {
                    continue;
                }

                var expanded = rawProj.Replace("$(MSBuildThisFileDirectory)", dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (expanded.Contains("$(", StringComparison.Ordinal))
                {
                    continue;
                }

                var normalized = expanded.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
                var resolved = Path.IsPathRooted(normalized)
                    ? normalized
                    : Path.Combine(dir, normalized);
                Visit(resolved, depth + 1);
            }
        }

        Visit(entryPath, 0);
        return docs;
    }

    private static bool IsAnalyzerOnlyProjectReference(XElement projRef)
    {
        var refOut = projRef.Attribute("ReferenceOutputAssembly")?.Value?.Trim()
            ?? projRef.Elements().FirstOrDefault(c => c.Name.LocalName == "ReferenceOutputAssembly")?.Value?.Trim();
        if (string.Equals(refOut, "false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var outputItemType = projRef.Attribute("OutputItemType")?.Value?.Trim()
            ?? projRef.Elements().FirstOrDefault(c => c.Name.LocalName == "OutputItemType")?.Value?.Trim();
        return string.Equals(outputItemType, "Analyzer", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(refOut, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> FindAncestorDirectoryProps(string startPath)
    {
        var results = new List<string>();
        var dir = Directory.Exists(startPath)
            ? new DirectoryInfo(startPath)
            : new FileInfo(startPath).Directory;

        while (dir is not null)
        {
            var buildProps = Path.Combine(dir.FullName, "Directory.Build.props");
            if (File.Exists(buildProps))
            {
                results.Add(buildProps);
            }
            var packagesProps = Path.Combine(dir.FullName, "Directory.Packages.props");
            if (File.Exists(packagesProps))
            {
                results.Add(packagesProps);
            }
            dir = dir.Parent;
        }

        return results;
    }

    public static IReadOnlyList<string> FindAncestorDirectoryBuildProps(string startPath)
    {
        var results = new List<string>();
        var dir = Directory.Exists(startPath)
            ? new DirectoryInfo(startPath)
            : new FileInfo(startPath).Directory;

        while (dir is not null)
        {
            var props = Path.Combine(dir.FullName, "Directory.Build.props");
            if (File.Exists(props))
            {
                results.Add(props);
            }
            dir = dir.Parent;
        }

        return results;
    }

    /// <summary>
    /// Collects ancestor MSBuild files that can change project evaluation (Directory.Build.props/targets and Directory.Packages.props).
    /// </summary>
    public static IReadOnlyList<string> FindAncestorMsBuildFiles(string startPath)
    {
        var results = new List<string>();
        var dir = Directory.Exists(startPath)
            ? new DirectoryInfo(startPath)
            : new FileInfo(startPath).Directory;

        while (dir is not null)
        {
            foreach (var fileName in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json" })
            {
                var candidate = Path.Combine(dir.FullName, fileName);
                if (File.Exists(candidate))
                {
                    results.Add(candidate);
                }
            }
            dir = dir.Parent;
        }

        return results;
    }

    public static IReadOnlyList<string> FindAncestorDirectoryBuildTargets(string startPath)
    {
        var results = new List<string>();
        var dir = Directory.Exists(startPath)
            ? new DirectoryInfo(startPath)
            : new FileInfo(startPath).Directory;

        while (dir is not null)
        {
            var targets = Path.Combine(dir.FullName, "Directory.Build.targets");
            if (File.Exists(targets))
            {
                results.Add(targets);
            }
            dir = dir.Parent;
        }

        return results;
    }

    public static IReadOnlyList<string> FindAncestorEditorConfigs(string startPath)
    {
        var results = new List<string>();
        var dir = Directory.Exists(startPath)
            ? new DirectoryInfo(startPath)
            : new FileInfo(startPath).Directory;

        var stopEditorConfig = false;
        while (dir is not null)
        {
            if (!stopEditorConfig)
            {
                var editorConfig = Path.Combine(dir.FullName, ".editorconfig");
                if (File.Exists(editorConfig))
                {
                    results.Add(editorConfig);
                    if (HasEditorConfigRootTrue(editorConfig))
                    {
                        stopEditorConfig = true;
                    }
                }
            }

            var globalConfig = Path.Combine(dir.FullName, ".globalconfig");
            if (File.Exists(globalConfig))
            {
                results.Add(globalConfig);
            }

            dir = dir.Parent;
        }

        return results;
    }

    private static bool HasEditorConfigRootTrue(string editorConfigPath)
    {
        try
        {
            foreach (var rawLine in File.ReadLines(editorConfigPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] is '#' or ';')
                {
                    continue;
                }
                if (line[0] == '[')
                {
                    // root = true is only valid in the top-level preamble before any section header
                    return false;
                }
                var eq = line.IndexOf('=');
                if (eq > 0 &&
                    line[..eq].Trim().Equals("root", StringComparison.OrdinalIgnoreCase) &&
                    line[(eq + 1)..].Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            // Ignore unreadable .editorconfig
            ArchLensDiagnostics.Report("csproj", $"Failed to inspect .editorconfig '{editorConfigPath}'.", ex);
        }
        return false;
    }

    public static (IReadOnlyList<string> ExternalFiles, IReadOnlyList<string> ExternalDirs) ReadLinkedCompilePaths(string csprojPath)
    {
        var externalFiles = new List<string>();
        var externalDirs = new List<string>();
        try
        {
            var fullCsproj = Path.GetFullPath(csprojPath);
            var csprojDir = Path.GetDirectoryName(fullCsproj);
            if (string.IsNullOrWhiteSpace(csprojDir) || !File.Exists(fullCsproj))
            {
                return (externalFiles, externalDirs);
            }

            var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var normProjDir = Path.TrimEndingDirectorySeparator(csprojDir);

            var doc = XDocument.Load(fullCsproj);
            foreach (var el in doc.Descendants())
            {
                CollectLinkedCompileElement(el, csprojDir, normProjDir, cmp, externalFiles, externalDirs);
            }
        }
        catch (Exception ex)
        {
            // Ignore malformed csproj
            ArchLensDiagnostics.Report("csproj", $"Failed to read linked compile paths from '{csprojPath}'.", ex);
        }

        return (externalFiles, externalDirs);
    }

    private static void CollectLinkedCompileElement(
        XElement el,
        string csprojDir,
        string normProjDir,
        StringComparison cmp,
        List<string> externalFiles,
        List<string> externalDirs)
    {
        if (el.Name.LocalName is not ("Compile" or "AdditionalFiles" or "EditorConfigFiles"))
        {
            return;
        }

        var include = el.Attribute("Include")?.Value;
        if (string.IsNullOrWhiteSpace(include))
        {
            return;
        }

        foreach (var rawItem in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            CollectLinkedCompileItem(rawItem, csprojDir, normProjDir, cmp, externalFiles, externalDirs);
        }
    }

    private static void CollectLinkedCompileItem(
        string rawItem,
        string csprojDir,
        string normProjDir,
        StringComparison cmp,
        List<string> externalFiles,
        List<string> externalDirs)
    {
        if (rawItem.Contains("$(", StringComparison.Ordinal))
        {
            return;
        }

        var normalizedItem = rawItem.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var wildcardIdx = normalizedItem.IndexOfAny(['*', '?']);
        if (wildcardIdx >= 0)
        {
            var prefix = normalizedItem[..wildcardIdx];
            var sepIdx = prefix.LastIndexOf(Path.DirectorySeparatorChar);
            var relDir = sepIdx >= 0 ? prefix[..sepIdx] : ".";
            var resolvedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(csprojDir, relDir)));
            if (Directory.Exists(resolvedDir) &&
                !resolvedDir.Equals(normProjDir, cmp) &&
                !resolvedDir.StartsWith(normProjDir + Path.DirectorySeparatorChar, cmp))
            {
                externalDirs.Add(resolvedDir);
            }
        }
        else
        {
            var resolvedFile = Path.GetFullPath(Path.Combine(csprojDir, normalizedItem));
            if (File.Exists(resolvedFile) &&
                !resolvedFile.StartsWith(normProjDir + Path.DirectorySeparatorChar, cmp))
            {
                externalFiles.Add(resolvedFile);
            }
        }
    }

    private static void CollectTargetFrameworksFromDocument(XDocument doc, List<string> tfms)
    {
        foreach (var el in doc.Descendants())
        {
            if (el.Name.LocalName is not ("TargetFramework" or "TargetFrameworks"))
            {
                continue;
            }

            var raw = el.Value;
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Contains("$(", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!tfms.Contains(part, StringComparer.OrdinalIgnoreCase))
                {
                    tfms.Add(part);
                }
            }
        }
    }

    public static string? DetectProjectTargetFramework(Project project, CsprojMetadata? meta)
    {
        var candidates = meta?.TargetFrameworks ?? [];

        var suffixTfm = DetectTargetFrameworkFromProjectName(project, candidates);
        if (suffixTfm is not null)
        {
            return suffixTfm;
        }

        var outputTfm = TryDetectTargetFrameworkFromOutputPath(project, candidates);
        if (outputTfm is not null)
        {
            return outputTfm;
        }

        var symbolTfm = TryDetectTargetFrameworkFromPreprocessorSymbols(project, candidates);
        return symbolTfm ?? meta?.TargetFramework;
    }

    private static string? DetectTargetFrameworkFromProjectName(Project project, IReadOnlyList<string> candidates)
    {
        // 1. Check Roslyn multi-targeted name suffix: "ProjectName (net8.0)"
        var openParen = project.Name.LastIndexOf('(');
        var closeParen = project.Name.LastIndexOf(')');
        if (openParen > 0 && closeParen > openParen)
        {
            var inside = project.Name[(openParen + 1)..closeParen].Trim();
            if (candidates.Count == 0 || candidates.Contains(inside, StringComparer.OrdinalIgnoreCase))
            {
                return inside;
            }
        }
        return null;
    }

    private static string? TryDetectTargetFrameworkFromOutputPath(Project project, IReadOnlyList<string> candidates)
    {
        // 2. Check OutputFilePath path segments
        if (string.IsNullOrWhiteSpace(project.OutputFilePath) || candidates.Count == 0)
        {
            return null;
        }
        var segments = project.OutputFilePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var tfm in candidates)
        {
            if (segments.Any(s => s.Equals(tfm, StringComparison.OrdinalIgnoreCase)))
            {
                return tfm;
            }
        }
        return null;
    }

    private static string? TryDetectTargetFrameworkFromPreprocessorSymbols(Project project, IReadOnlyList<string> candidates)
    {
        // 3. Check preprocessor symbols (e.g. NET10_0 -> net10.0)
        var symbols = project.ParseOptions?.PreprocessorSymbolNames;
        if (symbols is null || candidates.Count == 0)
        {
            return null;
        }
        var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var tfm in candidates)
        {
            var expectedSymbol = tfm.Replace('.', '_').Replace('-', '_').ToUpperInvariant();
            if (symbolSet.Contains(expectedSymbol))
            {
                return tfm;
            }
        }
        return null;
    }

    public static string NormalizeProjectName(string rawName, string? detectedTfm)
    {
        if (!string.IsNullOrWhiteSpace(detectedTfm))
        {
            var spacedSuffix = $" ({detectedTfm})";
            if (rawName.EndsWith(spacedSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return rawName[..^spacedSuffix.Length];
            }

            var compactSuffix = $"({detectedTfm})";
            if (rawName.EndsWith(compactSuffix, StringComparison.OrdinalIgnoreCase))
            {
                return rawName[..^compactSuffix.Length];
            }
        }

        var idx = rawName.LastIndexOf(" (", StringComparison.Ordinal);
        if (idx > 0 && rawName.EndsWith(')'))
        {
            return rawName[..idx];
        }

        var openIdx = rawName.LastIndexOf('(');
        if (openIdx > 0 && rawName.EndsWith(')'))
        {
            var inner = rawName[(openIdx + 1)..^1].Trim();
            if (inner.StartsWith("net", StringComparison.OrdinalIgnoreCase) ||
                inner.StartsWith("uap", StringComparison.OrdinalIgnoreCase) ||
                inner.StartsWith("mono", StringComparison.OrdinalIgnoreCase) ||
                inner.StartsWith("xamarin", StringComparison.OrdinalIgnoreCase))
            {
                return rawName[..openIdx];
            }
        }

        return rawName;
    }

    public static bool IsTestProject(string normalizedProjectName, string? projectFilePath, Dictionary<string, CsprojMetadata> metadataByPath)
    {
        if (IsTestProjectName(normalizedProjectName))
        {
            return true;
        }

        if (IsTestProjectByPathOrName(normalizedProjectName, projectFilePath))
        {
            return true;
        }

        if (projectFilePath is not null && metadataByPath.TryGetValue(projectFilePath, out var meta))
        {
            return IsTestProjectMetadata(meta);
        }

        return false;
    }

    private static bool IsTestProjectByPathOrName(string normalizedProjectName, string? projectFilePath)
    {
        if (!IsInTestsDirectory(projectFilePath) || IsInSrcDirectory(projectFilePath))
        {
            return false;
        }
        return normalizedProjectName.EndsWith("Test", StringComparison.OrdinalIgnoreCase) ||
               normalizedProjectName.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) ||
               normalizedProjectName.Contains("TestApp", StringComparison.OrdinalIgnoreCase) ||
               normalizedProjectName.Contains("AotTest", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTestProjectMetadata(CsprojMetadata meta)
    {
        if (meta.IsTestProject)
        {
            return true;
        }
        return meta.PackageReferences.Any(pkg =>
            pkg.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
            pkg.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
            pkg.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase) ||
            pkg.Equals("TUnit", StringComparison.OrdinalIgnoreCase) ||
            pkg.StartsWith("TUnit.", StringComparison.OrdinalIgnoreCase) ||
            pkg.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool MatchesTargetFrameworkConditions(XElement element, string? selectedTargetFramework)
    {
        for (XElement? cur = element; cur is not null; cur = cur.Parent)
        {
            var cond = cur.Attribute("Condition")?.Value;
            if (!string.IsNullOrWhiteSpace(cond) &&
                !EvaluateCondition(cond, selectedTargetFramework))
            {
                return false;
            }
        }
        return true;
    }

    internal static bool EvaluateTargetFrameworkCondition(string condition, string tfm) =>
        EvaluateCondition(condition, tfm);

    private static bool EvaluateCondition(string condition, string? tfm)
    {
        var expr = StripOuterParentheses(condition.Trim());
        if (string.IsNullOrWhiteSpace(expr))
        {
            return true;
        }

        // Split on top-level 'Or' first, then 'And' (standard MSBuild precedence) while respecting parentheses and quotes.
        var orParts = SplitTopLevelLogicalOperator(expr, "Or");
        if (orParts.Count > 1)
        {
            return orParts.Any(part => EvaluateCondition(part, tfm));
        }

        var andParts = SplitTopLevelLogicalOperator(expr, "And");
        if (andParts.Count > 1)
        {
            return andParts.All(part => EvaluateCondition(part, tfm));
        }

        if (expr.Length > 2 && expr[0] == '!')
        {
            var rest = expr[1..].Trim();
            if (rest.StartsWith('(') && HasMatchingOuterParentheses(rest))
            {
                return !EvaluateCondition(rest[1..^1], tfm);
            }
        }

        return EvaluateSingleConditionTerm(expr, tfm);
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
        if (expr.Length < 2 || expr[0] != '(' || expr[^1] != ')')
        {
            return false;
        }

        var depth = 0;
        var inQuote = false;
        for (var i = 0; i < expr.Length; i++)
        {
            var c = expr[i];
            if (c == '\'')
            {
                inQuote = !inQuote;
                continue;
            }
            if (inQuote) continue;
            if (c == '(') depth++;
            else if (c == ')')
            {
                depth--;
                if (depth == 0 && i < expr.Length - 1)
                {
                    return false;
                }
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
            if (c == '\'')
            {
                inQuote = !inQuote;
                continue;
            }
            if (inQuote) continue;
            if (c == '(') { depth++; continue; }
            if (c == ')') { if (depth > 0) depth--; continue; }

            if (depth == 0 && TryMatchLogicalOperatorAt(expr, op, i))
            {
                parts.Add(expr[lastSplit..i].Trim());
                i += op.Length - 1;
                lastSplit = i + 1;
            }
        }

        if (parts.Count > 0)
        {
            parts.Add(expr[lastSplit..].Trim());
        }
        return parts;
    }

    private static bool TryMatchLogicalOperatorAt(string expr, string op, int i)
    {
        if (i <= 0 ||
            i + op.Length >= expr.Length ||
            !expr.AsSpan(i, op.Length).Equals(op.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var before = expr[i - 1];
        var after = expr[i + op.Length];
        var validBefore = char.IsWhiteSpace(before) || before == ')';
        var validAfter = char.IsWhiteSpace(after) || after == '(' || after == '!' || after == '\'';
        return validBefore && validAfter;
    }

    private static bool EvaluateSingleConditionTerm(string term, string? tfm)
    {
        term = StripOuterParentheses(term);
        if (term.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            term.Equals("'false'", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (term.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            term.Equals("'true'", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Literal constant equality/inequality without MSBuild properties (e.g. 'true' == 'false')
        if (!term.Contains("$(", StringComparison.Ordinal))
        {
            return EvaluateLiteralConditionTerm(term);
        }

        if (string.IsNullOrWhiteSpace(tfm) || !term.Contains("TargetFramework", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var result = EvaluateTargetFrameworkEquality(term, tfm)
            ?? EvaluateTargetFrameworkIdentifierEquality(term, tfm)
            ?? EvaluateTargetFrameworkStartsWith(term, tfm)
            ?? EvaluateTargetFrameworkCompatibility(term, tfm);
        return result ?? true;
    }

    private static bool EvaluateLiteralConditionTerm(string term)
    {
        var literalEq = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'([^']*)'\s*(==|!=)\s*'([^']*)'$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (literalEq.Success)
        {
            var eq = string.Equals(literalEq.Groups[1].Value, literalEq.Groups[3].Value, StringComparison.OrdinalIgnoreCase);
            return literalEq.Groups[2].Value == "==" ? eq : !eq;
        }
        return true;
    }

    private static bool? EvaluateTargetFrameworkEquality(string term, string tfm)
    {
        var eqMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'?\$\(TargetFramework\)'?\s*(==|!=)\s*'([^']*)'$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (eqMatch.Success)
        {
            var eq = string.Equals(tfm, eqMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            return eqMatch.Groups[1].Value == "==" ? eq : !eq;
        }

        var revEqMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'([^']*)'\s*(==|!=)\s*'?\$\(TargetFramework\)'?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revEqMatch.Success)
        {
            var eq = string.Equals(tfm, revEqMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            return revEqMatch.Groups[2].Value == "==" ? eq : !eq;
        }
        return null;
    }

    private static bool? EvaluateTargetFrameworkIdentifierEquality(string term, string tfm)
    {
        var idMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'?\$\(TargetFrameworkIdentifier\)'?\s*(==|!=)\s*'([^']*)'$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (idMatch.Success && GetTargetFrameworkIdentifier(tfm) is { } tfmId)
        {
            var eq = string.Equals(tfmId, idMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
            return idMatch.Groups[1].Value == "==" ? eq : !eq;
        }

        var revIdMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^'([^']*)'\s*(==|!=)\s*'?\$\(TargetFrameworkIdentifier\)'?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (revIdMatch.Success && GetTargetFrameworkIdentifier(tfm) is { } revTfmId)
        {
            var eq = string.Equals(revTfmId, revIdMatch.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
            return revIdMatch.Groups[2].Value == "==" ? eq : !eq;
        }
        return null;
    }

    private static bool? EvaluateTargetFrameworkStartsWith(string term, string tfm)
    {
        var swMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^(!)?\s*'?\$\(TargetFramework\.StartsWith\('([^']+)'\)\)'?(?:\s*(==|!=)\s*'?(true|false)'?)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!swMatch.Success)
        {
            return null;
        }
        var result = tfm.StartsWith(swMatch.Groups[2].Value, StringComparison.OrdinalIgnoreCase);
        if (swMatch.Groups[1].Success) result = !result;
        if (swMatch.Groups[3].Success)
        {
            var expected = swMatch.Groups[4].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            result = swMatch.Groups[3].Value == "==" ? result == expected : result != expected;
        }
        return result;
    }

    private static bool? EvaluateTargetFrameworkCompatibility(string term, string tfm)
    {
        var compatMatch = System.Text.RegularExpressions.Regex.Match(
            term,
            @"^(!)?\s*'?\$\(\[MSBuild\]::IsTargetFrameworkCompatible\('?\$\(TargetFramework\)'?\s*,\s*'([^']+)'\)\)'?(?:\s*(==|!=)\s*'?(true|false)'?)?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!compatMatch.Success)
        {
            return null;
        }
        var result = IsTfmCompatible(tfm, compatMatch.Groups[2].Value);
        if (compatMatch.Groups[1].Success) result = !result;
        if (compatMatch.Groups[3].Success)
        {
            var expected = compatMatch.Groups[4].Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            result = compatMatch.Groups[3].Value == "==" ? result == expected : result != expected;
        }
        return result;
    }

    private static string? GetTargetFrameworkIdentifier(string tfm)
    {
        var parsed = ParseTfmVersion(tfm);
        return parsed?.Family switch
        {
            "net" => ".NETCoreApp",
            "netstandard" => ".NETStandard",
            "netfx" => ".NETFramework",
            _ => null
        };
    }

    private static bool IsTfmCompatible(string actualTfm, string requiredTfm)
    {
        var a = ParseTfmVersion(actualTfm);
        var r = ParseTfmVersion(requiredTfm);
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

    private static (string Family, Version Version)? ParseTfmVersion(string tfm)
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

    public static bool IsBenchmarkProjectName(string normalizedProjectName) =>
        normalizedProjectName.Contains(".Benchmark", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Equals("Benchmark", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Equals("Benchmarks", StringComparison.OrdinalIgnoreCase);

    public static bool IsSampleOrExampleProjectName(string normalizedProjectName) =>
        normalizedProjectName.StartsWith("Sample.", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.StartsWith("Samples.", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.StartsWith("Example.", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.StartsWith("Examples.", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Sample", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Samples", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Example", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Examples", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Equals("Sample", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Equals("Samples", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Equals("Example", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Equals("Examples", StringComparison.OrdinalIgnoreCase);

    public static bool HasBenchmarkPackageReference(CsprojMetadata? meta) =>
        meta?.PackageReferences.Any(pkg =>
            pkg.Equals("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase) ||
            pkg.StartsWith("BenchmarkDotNet.", StringComparison.OrdinalIgnoreCase)) == true;

    public static bool IsBuildAutomationPackageName(string packageName) =>
        packageName.Equals("Nuke.Common", StringComparison.OrdinalIgnoreCase) ||
        packageName.StartsWith("Nuke.Common.", StringComparison.OrdinalIgnoreCase) ||
        packageName.Equals("Cake.Frosting", StringComparison.OrdinalIgnoreCase) ||
        packageName.StartsWith("Cake.Frosting.", StringComparison.OrdinalIgnoreCase) ||
        packageName.Equals("Cake.Core", StringComparison.OrdinalIgnoreCase) ||
        packageName.StartsWith("Cake.Core.", StringComparison.OrdinalIgnoreCase);

    public static bool IsBuildAutomationProjectName(string normalizedProjectName) =>
        normalizedProjectName.Equals("_build", StringComparison.OrdinalIgnoreCase);

    public static bool HasBuildAutomationMetadata(CsprojMetadata? meta) =>
        meta is not null &&
        (meta.IsBuildAutomationProject || meta.PackageReferences.Any(IsBuildAutomationPackageName));

    public static bool IsTestProjectName(string normalizedProjectName) =>
        normalizedProjectName.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Test", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".UnitTests", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".IntegrationTests", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".FunctionalTests", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".EndToEndTests", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Specs", StringComparison.OrdinalIgnoreCase);

    public static bool IsTestSupportProjectName(string normalizedProjectName) =>
        normalizedProjectName.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.Contains(".Test.", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".TestSupport", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".Testing", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".TestHelpers", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".TestUtilities", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".TestFixtures", StringComparison.OrdinalIgnoreCase) ||
        normalizedProjectName.EndsWith(".TestUtils", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Identifies test-support projects (e.g. Foo.Tests.Support, or helper libraries under a tests/ directory
    /// referenced exclusively by test projects). Production libraries under src/ are never misclassified,
    /// except explicit *.Tests.* / *.Test.* projects (benchmarks are handled by IsAuxiliaryProject).
    /// </summary>
    public static HashSet<string> DetectTestSupportProjects(
        IReadOnlyList<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)> allProjects,
        HashSet<string> directTestProjects)
    {
        var testSupport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectExplicitTestSupportProjects(allProjects, directTestProjects, testSupport);
        ExpandReferencedTestSupportProjects(allProjects, directTestProjects, testSupport);
        return testSupport;
    }

    private static void CollectExplicitTestSupportProjects(
        IReadOnlyList<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)> allProjects,
        HashSet<string> directTestProjects,
        HashSet<string> testSupport)
    {
        foreach (var proj in allProjects)
        {
            if (directTestProjects.Contains(proj.NormalizedName) ||
                IsBenchmarkProjectName(proj.NormalizedName) ||
                IsSampleOrExampleProjectName(proj.NormalizedName))
            {
                continue;
            }

            var hasExplicitTestsSegment =
                proj.NormalizedName.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
                proj.NormalizedName.Contains(".Test.", StringComparison.OrdinalIgnoreCase);
            if (hasExplicitTestsSegment || (!IsInSrcDirectory(proj.FilePath) && IsTestSupportProjectName(proj.NormalizedName)))
            {
                testSupport.Add(proj.NormalizedName);
            }
        }
    }

    // Fixed-point check: a helper library located under a tests/ or test/ folder (or referencing a test framework/helper)
    // that is referenced by >= 1 test/test-support project and 0 production projects is a test-support project.
    private static void ExpandReferencedTestSupportProjects(
        IReadOnlyList<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)> allProjects,
        HashSet<string> directTestProjects,
        HashSet<string> testSupport)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            var testOrSupport = new HashSet<string>(directTestProjects, StringComparer.OrdinalIgnoreCase);
            testOrSupport.UnionWith(testSupport);

            var referencedByTest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var referencedByProd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectProjectReferenceFlags(allProjects, testOrSupport, referencedByTest, referencedByProd);

            if (AddTestOnlySupportProjects(allProjects, testOrSupport, referencedByTest, referencedByProd, testSupport))
            {
                changed = true;
            }
        }
    }

    private static void CollectProjectReferenceFlags(
        IReadOnlyList<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)> allProjects,
        HashSet<string> testOrSupport,
        HashSet<string> referencedByTest,
        HashSet<string> referencedByProd)
    {
        foreach (var proj in allProjects)
        {
            var isTestSide = testOrSupport.Contains(proj.NormalizedName);
            foreach (var target in proj.ProjectReferences)
            {
                if (isTestSide) referencedByTest.Add(target);
                else referencedByProd.Add(target);
            }
        }
    }

    private static bool AddTestOnlySupportProjects(
        IReadOnlyList<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)> allProjects,
        HashSet<string> testOrSupport,
        HashSet<string> referencedByTest,
        HashSet<string> referencedByProd,
        HashSet<string> testSupport)
    {
        var added = false;
        foreach (var proj in allProjects)
        {
            if (testOrSupport.Contains(proj.NormalizedName)) continue;
            if (referencedByTest.Contains(proj.NormalizedName) &&
                !referencedByProd.Contains(proj.NormalizedName) &&
                IsInTestsDirectory(proj.FilePath) &&
                testSupport.Add(proj.NormalizedName))
            {
                added = true;
            }
        }
        return added;
    }

    public static bool IsReusableLibraryProject(
        string normalizedProjectName,
        string? relativeProjectPath,
        string outputKind,
        CsprojMetadata? meta)
    {
        if (!string.Equals(outputKind, "DynamicallyLinkedLibrary", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (meta is not null && IsPackableLibraryMetadata(meta))
        {
            return true;
        }

        if (IsExternalOrVendorProjectPath(relativeProjectPath))
        {
            return true;
        }

        return normalizedProjectName.EndsWith(".Abstractions", StringComparison.OrdinalIgnoreCase) ||
               normalizedProjectName.EndsWith(".Contracts", StringComparison.OrdinalIgnoreCase) ||
               normalizedProjectName.EndsWith(".Sdk", StringComparison.OrdinalIgnoreCase) ||
               normalizedProjectName.EndsWith(".Primitives", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPackableLibraryMetadata(CsprojMetadata meta)
    {
        // An explicit per-project <GeneratePackageOnBuild>true</GeneratePackageOnBuild> opts the library
        // into NuGet packaging even when an ancestor Directory.Build.props defaults <IsPackable>false</IsPackable>.
        if (meta.LocalGeneratePackageOnBuild && meta.LocalIsPackable != false)
        {
            return true;
        }

        return meta.IsPackable != false &&
               (meta.IsPackable == true ||
                meta.GeneratePackageOnBuild ||
                !string.IsNullOrWhiteSpace(meta.PackageId) ||
                !string.IsNullOrWhiteSpace(meta.PackageTags));
    }

    private static bool IsExternalOrVendorProjectPath(string? relativeProjectPath)
    {
        if (string.IsNullOrWhiteSpace(relativeProjectPath))
        {
            return false;
        }
        var normRel = relativeProjectPath.Replace('\\', '/');
        return normRel.StartsWith("../", StringComparison.Ordinal) ||
               normRel.StartsWith("vendor/", StringComparison.OrdinalIgnoreCase) ||
               normRel.Contains("/vendor/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsAuxiliaryProject(
        string normalizedProjectName,
        string? projectFilePath,
        string? rootDir,
        Dictionary<string, CsprojMetadata>? metadataByPath = null)
    {
        if (IsBenchmarkProjectName(normalizedProjectName) ||
            IsBuildAutomationProjectName(normalizedProjectName) ||
            IsSampleOrExampleProjectName(normalizedProjectName))
        {
            return true;
        }

        if (projectFilePath is not null &&
            metadataByPath is not null &&
            metadataByPath.TryGetValue(projectFilePath, out var meta) &&
            (HasBenchmarkPackageReference(meta) || HasBuildAutomationMetadata(meta)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(projectFilePath))
        {
            return false;
        }

        var relPath = ResolveRelativeProjectPath(projectFilePath, rootDir);
        // Projects outside rootDir (e.g. ../DreamSolution/src/Dream) are external references, never auxiliary.
        if (relPath.StartsWith("../", StringComparison.Ordinal))
        {
            return false;
        }

        return IsAuxiliaryProjectPath(relPath);
    }

    private static string ResolveRelativeProjectPath(string projectFilePath, string? rootDir)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(rootDir)
                ? Path.GetRelativePath(rootDir, projectFilePath).Replace('\\', '/')
                : projectFilePath.Replace('\\', '/');
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("csproj", $"Failed to compute relative project path for '{projectFilePath}'.", ex);
            return projectFilePath.Replace('\\', '/');
        }
    }

    private static bool IsAuxiliaryProjectPath(string relPath)
    {
        var inSrc = IsInSrcDirectory(relPath);
        var segments = relPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Check directory segments (exclude the .csproj filename itself)
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (IsAuxiliaryDirectorySegment(segments[i], inSrc))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsAuxiliaryDirectorySegment(string segment, bool inSrc)
    {
        if (segment.Equals("benchmarks", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("benchmark", StringComparison.OrdinalIgnoreCase) ||
            segment.Equals("_build", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (inSrc)
        {
            return false;
        }

        return segment.Equals("sandbox", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("sandboxes", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("samples", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("sample", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("examples", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("example", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("build", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
               segment.Equals("test", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInSrcDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath.Replace('\\', '/');
        return normalized.Contains("/src/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("src/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInTestsDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var normalized = filePath.Replace('\\', '/');
        return normalized.Contains("/tests/", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("/test/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("tests/", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("test/", StringComparison.OrdinalIgnoreCase);
    }
}

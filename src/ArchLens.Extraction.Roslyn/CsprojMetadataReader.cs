using System.Xml.Linq;
using Microsoft.CodeAnalysis;

namespace ArchLens.Extraction.Roslyn;

internal sealed record CsprojMetadata(
    string? TargetFramework,
    IReadOnlyList<string> TargetFrameworks,
    IReadOnlyList<string> PackageReferences,
    IReadOnlyList<string> ProjectReferences,
    string? RootNamespace = null,
    bool IsTestProject = false);

internal static class CsprojMetadataReader
{
    public static CsprojMetadata Read(string csprojPath)
    {
        try
        {
            var doc = XDocument.Load(csprojPath);
            var tfms = new List<string>();
            CollectTargetFrameworksFromDocument(doc, tfms);

            // Inherit TargetFramework(s) from nearest ancestor Directory.Build.props / Directory.Packages.props if not declared locally
            if (tfms.Count == 0)
            {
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
                    catch
                    {
                        // Ignore unreadable props file
                    }
                }
            }

            var packages = doc.Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Select(e => e.Attribute("Include")?.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var projRefs = doc.Descendants()
                .Where(e => e.Name.LocalName == "ProjectReference" && !IsAnalyzerOnlyProjectReference(e))
                .Select(e => e.Attribute("Include")?.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Cast<string>()
                .ToList();

            var rootNs = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "RootNamespace")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(rootNs) || rootNs.Contains("$(", StringComparison.Ordinal))
            {
                rootNs = null;
            }

            var isTestProp = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "IsTestProject")?.Value?.Trim();
            var isTestProject = string.Equals(isTestProp, "true", StringComparison.OrdinalIgnoreCase);
            if (isTestProp is null)
            {
                foreach (var propsPath in FindAncestorDirectoryBuildProps(csprojPath))
                {
                    try
                    {
                        var propsDoc = XDocument.Load(propsPath);
                        var inherited = propsDoc.Descendants()
                            .FirstOrDefault(e => e.Name.LocalName == "IsTestProject")?.Value?.Trim();
                        if (inherited is not null)
                        {
                            isTestProject = string.Equals(inherited, "true", StringComparison.OrdinalIgnoreCase);
                            break;
                        }
                    }
                    catch
                    {
                        // Ignore unreadable props file
                    }
                }
            }

            return new CsprojMetadata(tfms.FirstOrDefault(), tfms, packages, projRefs, rootNs, isTestProject);
        }
        catch
        {
            return new CsprojMetadata(null, [], [], [], null, false);
        }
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
        catch
        {
            // Ignore unreadable .editorconfig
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
                if (el.Name.LocalName is not ("Compile" or "AdditionalFiles" or "EditorConfigFiles"))
                {
                    continue;
                }

                var include = el.Attribute("Include")?.Value;
                if (string.IsNullOrWhiteSpace(include))
                {
                    continue;
                }

                foreach (var rawItem in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (rawItem.Contains("$(", StringComparison.Ordinal))
                    {
                        continue;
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
            }
        }
        catch
        {
            // Ignore malformed csproj
        }

        return (externalFiles, externalDirs);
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

        // 2. Check OutputFilePath path segments
        if (!string.IsNullOrWhiteSpace(project.OutputFilePath) && candidates.Count > 0)
        {
            var segments = project.OutputFilePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var tfm in candidates)
            {
                if (segments.Any(s => s.Equals(tfm, StringComparison.OrdinalIgnoreCase)))
                {
                    return tfm;
                }
            }
        }

        // 3. Check preprocessor symbols (e.g. NET10_0 -> net10.0)
        if (project.ParseOptions?.PreprocessorSymbolNames is { } symbols && candidates.Count > 0)
        {
            var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var tfm in candidates)
            {
                var expectedSymbol = tfm.Replace('.', '_').Replace('-', '_').ToUpperInvariant();
                if (symbolSet.Contains(expectedSymbol))
                {
                    return tfm;
                }
            }
        }

        return meta?.TargetFramework;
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

        if (IsInTestsDirectory(projectFilePath) && !IsInSrcDirectory(projectFilePath) &&
            (normalizedProjectName.EndsWith("Test", StringComparison.OrdinalIgnoreCase) ||
             normalizedProjectName.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) ||
             normalizedProjectName.Contains("TestApp", StringComparison.OrdinalIgnoreCase) ||
             normalizedProjectName.Contains("AotTest", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (projectFilePath is not null && metadataByPath.TryGetValue(projectFilePath, out var meta))
        {
            if (meta.IsTestProject)
            {
                return true;
            }
            return meta.PackageReferences.Any(pkg =>
                pkg.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) ||
                pkg.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
                pkg.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase) ||
                pkg.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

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
    /// referenced exclusively by test projects). Production libraries under src/ are never misclassified.
    /// </summary>
    public static HashSet<string> DetectTestSupportProjects(
        IReadOnlyList<(string NormalizedName, string? FilePath, IReadOnlyList<string> ProjectReferences)> allProjects,
        HashSet<string> directTestProjects)
    {
        var testSupport = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var proj in allProjects)
        {
            if (!directTestProjects.Contains(proj.NormalizedName) &&
                !IsInSrcDirectory(proj.FilePath) &&
                IsTestSupportProjectName(proj.NormalizedName))
            {
                testSupport.Add(proj.NormalizedName);
            }
        }

        // Fixed-point check: a helper library located under a tests/ or test/ folder (or referencing a test framework/helper)
        // that is referenced by >= 1 test/test-support project and 0 production projects is a test-support project.
        var changed = true;
        while (changed)
        {
            changed = false;
            var testOrSupport = new HashSet<string>(directTestProjects, StringComparer.OrdinalIgnoreCase);
            testOrSupport.UnionWith(testSupport);

            var referencedByTest = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var referencedByProd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var proj in allProjects)
            {
                var isTestSide = testOrSupport.Contains(proj.NormalizedName);
                foreach (var target in proj.ProjectReferences)
                {
                    if (isTestSide) referencedByTest.Add(target);
                    else referencedByProd.Add(target);
                }
            }

            foreach (var proj in allProjects)
            {
                if (testOrSupport.Contains(proj.NormalizedName)) continue;
                if (referencedByTest.Contains(proj.NormalizedName) &&
                    !referencedByProd.Contains(proj.NormalizedName) &&
                    IsInTestsDirectory(proj.FilePath))
                {
                    if (testSupport.Add(proj.NormalizedName))
                    {
                        changed = true;
                    }
                }
            }
        }

        return testSupport;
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

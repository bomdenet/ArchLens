using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Extraction.Roslyn;

internal static class SymbolLocationHelper
{
    internal static SourceLocation? GetPrimaryLocation(ISymbol symbol, string rootDir, bool includeGenerated = false)
    {
        Location? loc = null;
        if (!includeGenerated)
        {
            loc = symbol.Locations.FirstOrDefault(l => l.IsInSource && !GeneratedCodeClassifier.IsGeneratedSyntaxTree(l.SourceTree));
        }

        loc ??= symbol.Locations.FirstOrDefault(l => l.IsInSource);
        return loc is null ? null : ToSourceLocation(loc, rootDir);
    }

    internal static SourceLocation? ToSourceLocation(Location location, string rootDir)
    {
        if (!location.IsInSource)
        {
            return null;
        }

        // For Razor generated trees, prefer mapped #line span so locations point to the .razor file
        var lineSpan = GeneratedCodeClassifier.IsRazorGeneratedFilePath(location.SourceTree?.FilePath)
            ? location.GetMappedLineSpan()
            : location.GetLineSpan();
        if (!lineSpan.IsValid || string.IsNullOrWhiteSpace(lineSpan.Path))
        {
            lineSpan = location.GetLineSpan();
        }

        var relPath = MakeRelativePath(rootDir, lineSpan.Path);
        return new SourceLocation(
            relPath,
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.StartLinePosition.Character + 1);
    }

    internal static string MakeRelativePath(string rootDir, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return Path.GetRelativePath(rootDir, path).Replace('\\', '/');
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("symbol-location", $"Failed to compute relative path for '{path}' from '{rootDir}'.", ex);
            return path.Replace('\\', '/');
        }
    }

}

using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using ArchLens.Model;

namespace ArchLens.Runtime;

public static class CoverageReportParser
{
    public static IReadOnlyDictionary<string, FileCoverageInfo> ParseFile(string coverageFilePath, string repoRootPath)
    {
        if (!File.Exists(coverageFilePath))
        {
            throw new FileNotFoundException($"Coverage file not found: '{coverageFilePath}'.", coverageFilePath);
        }

        var document = LoadXml(coverageFilePath);
        var root = document.Root ?? throw new InvalidDataException("Coverage report is empty.");
        var normalizedRoot = Path.GetFullPath(repoRootPath).Replace('\\', '/');

        if (root.Name.LocalName.Equals("coverage", StringComparison.OrdinalIgnoreCase))
        {
            return ParseCobertura(root, normalizedRoot);
        }
        if (root.Name.LocalName.Equals("CoverageSession", StringComparison.OrdinalIgnoreCase))
        {
            return ParseOpenCover(root, normalizedRoot);
        }
        throw new InvalidDataException(
            $"Unrecognized coverage XML root element '{root.Name.LocalName}'. Expected Cobertura (<coverage>) or OpenCover (<CoverageSession>).");
    }

    private static XDocument LoadXml(string path)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var reader = XmlReader.Create(path, settings);
            return XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"Malformed coverage XML file '{path}': {ex.Message}", ex);
        }
    }

    private static IReadOnlyDictionary<string, FileCoverageInfo> ParseCobertura(XElement root, string normalizedRoot)
    {
        var linesByFile = new Dictionary<string, Dictionary<int, bool>>(StringComparer.OrdinalIgnoreCase);
        var fallbackRates = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        foreach (var classElement in DescendantsNamed(root, "class"))
        {
            var filename = classElement.Attribute("filename")?.Value;
            if (string.IsNullOrWhiteSpace(filename))
            {
                continue;
            }
            var filePath = NormalizePath(filename, normalizedRoot);
            if (filePath.Length == 0)
            {
                continue;
            }
            if (!MergeCoberturaLines(classElement, filePath, linesByFile))
            {
                TryRecordFallbackRate(classElement, filePath, fallbackRates);
            }
        }

        return BuildCoverageDictionary(linesByFile, fallbackRates);
    }

    private static bool MergeCoberturaLines(
        XElement classElement,
        string filePath,
        Dictionary<string, Dictionary<int, bool>> linesByFile)
    {
        var mergedAny = false;
        foreach (var lineElement in DescendantsNamed(classElement, "line"))
        {
            if (!TryParseLineElement(lineElement, out var lineNumber, out var hits))
            {
                continue;
            }
            ApplyLineCoverage(linesByFile, filePath, lineNumber, hits > 0);
            mergedAny = true;
        }
        return mergedAny;
    }

    private static bool TryParseLineElement(XElement lineElement, out int lineNumber, out double hits)
    {
        lineNumber = 0;
        hits = 0;
        if (!int.TryParse(lineElement.Attribute("number")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out lineNumber))
        {
            return false;
        }
        var hitsText = lineElement.Attribute("hits")?.Value;
        if (!string.IsNullOrWhiteSpace(hitsText))
        {
            _ = double.TryParse(hitsText, NumberStyles.Float, CultureInfo.InvariantCulture, out hits);
        }
        return true;
    }

    private static void TryRecordFallbackRate(
        XElement classElement,
        string filePath,
        Dictionary<string, double> fallbackRates)
    {
        if (!TryParseLineRate(classElement.Attribute("line-rate")?.Value, out var rate))
        {
            var package = classElement.Ancestors().FirstOrDefault(e =>
                e.Name.LocalName.Equals("package", StringComparison.OrdinalIgnoreCase));
            if (!TryParseLineRate(package?.Attribute("line-rate")?.Value, out rate))
            {
                return;
            }
        }
        if (!fallbackRates.TryGetValue(filePath, out var existing) || rate > existing)
        {
            fallbackRates[filePath] = rate;
        }
    }

    private static bool TryParseLineRate(string? value, out double rate)
    {
        rate = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }
        return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out rate);
    }

    private static IReadOnlyDictionary<string, FileCoverageInfo> ParseOpenCover(XElement root, string normalizedRoot)
    {
        var linesByFile = new Dictionary<string, Dictionary<int, bool>>(StringComparer.OrdinalIgnoreCase);

        foreach (var module in DescendantsNamed(root, "Module"))
        {
            var filesById = BuildOpenCoverFileMap(module, normalizedRoot);
            if (filesById.Count == 0)
            {
                continue;
            }
            foreach (var sequencePoint in DescendantsNamed(module, "SequencePoint"))
            {
                MergeSequencePoint(sequencePoint, filesById, linesByFile);
            }
        }

        return BuildCoverageDictionary(linesByFile, new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> BuildOpenCoverFileMap(XElement module, string normalizedRoot)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fileElement in DescendantsNamed(module, "File"))
        {
            var uid = fileElement.Attribute("uid")?.Value;
            var fullPath = fileElement.Attribute("fullPath")?.Value;
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(fullPath))
            {
                continue;
            }
            files[uid] = NormalizePath(fullPath, normalizedRoot);
        }
        return files;
    }

    private static void MergeSequencePoint(
        XElement sequencePoint,
        Dictionary<string, string> filesById,
        Dictionary<string, Dictionary<int, bool>> linesByFile)
    {
        var fileId = sequencePoint.Attribute("fileid")?.Value;
        if (string.IsNullOrWhiteSpace(fileId) || !filesById.TryGetValue(fileId, out var filePath))
        {
            return;
        }
        if (!int.TryParse(sequencePoint.Attribute("sl")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNumber))
        {
            return;
        }
        _ = int.TryParse(sequencePoint.Attribute("vc")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var visits);
        ApplyLineCoverage(linesByFile, filePath, lineNumber, visits > 0);
    }

    private static void ApplyLineCoverage(
        Dictionary<string, Dictionary<int, bool>> linesByFile,
        string filePath,
        int lineNumber,
        bool covered)
    {
        if (!linesByFile.TryGetValue(filePath, out var fileLines))
        {
            fileLines = new Dictionary<int, bool>();
            linesByFile[filePath] = fileLines;
        }
        fileLines[lineNumber] = fileLines.TryGetValue(lineNumber, out var existing) ? existing || covered : covered;
    }

    private static IReadOnlyDictionary<string, FileCoverageInfo> BuildCoverageDictionary(
        Dictionary<string, Dictionary<int, bool>> linesByFile,
        Dictionary<string, double> fallbackRates)
    {
        var result = new Dictionary<string, FileCoverageInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var (filePath, lines) in linesByFile)
        {
            if (lines.Count == 0)
            {
                continue;
            }
            var covered = lines.Values.Count(isCovered => isCovered);
            result[filePath] = new FileCoverageInfo((double)covered / lines.Count, covered, lines.Count);
        }
        foreach (var (filePath, rate) in fallbackRates)
        {
            if (!result.ContainsKey(filePath))
            {
                result[filePath] = new FileCoverageInfo(rate, 0, 0);
            }
        }
        return result;
    }

    private static IEnumerable<XElement> DescendantsNamed(XElement element, string localName) =>
        element.Descendants().Where(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static string NormalizePath(string path, string? normalizedRoot)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        if (!string.IsNullOrEmpty(normalizedRoot))
        {
            var root = normalizedRoot.TrimEnd('/');
            var prefix = root + "/";
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return normalized[prefix.Length..];
            }
        }
        return normalized;
    }
}

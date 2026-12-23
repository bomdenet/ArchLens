using System.Text.RegularExpressions;

namespace ArchLens.Extraction.Roslyn;

internal static partial class RazorTextParser
{
    [GeneratedRegex(@"(?:@""(?:""""|[^""])*""|""(?:\\.|[^""\\\r\n])*"")", RegexOptions.CultureInvariant)]
    private static partial Regex CSharpStringLiteralRegex();

    [GeneratedRegex(@"@(?:code|functions)\s*\{", RegexOptions.CultureInvariant)]
    private static partial Regex CodeBlockStartRegex();

    [GeneratedRegex(@"^\s*@namespace\s+([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex NamespaceDirectiveRegex();

    [GeneratedRegex(@"^\s*@typeparam\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex TypeParamDirectiveRegex();

    [GeneratedRegex(@"^\s*@using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex UsingDirectiveRegex();

    internal static List<(string Body, int StartLine)> ExtractCodeBlocks(string stripped)
    {
        var blocks = new List<(string Body, int StartLine)>();
        foreach (Match m in CodeBlockStartRegex().Matches(stripped))
        {
            var openBrace = m.Index + m.Length - 1;
            var endBrace = FindMatchingCodeBlockBrace(stripped, openBrace);

            if (endBrace > openBrace)
            {
                var body = stripped[(openBrace + 1)..endBrace];
                var startLine = ComputeLineNumber(stripped, openBrace + 1);
                blocks.Add((body, startLine));
            }
        }
        return blocks;
    }

    internal static string BlankCodeBlocksPreservingLines(string stripped)
    {
        var chars = stripped.ToCharArray();
        foreach (Match m in CodeBlockStartRegex().Matches(stripped))
        {
            var openBrace = m.Index + m.Length - 1;
            var endBrace = FindMatchingCodeBlockBrace(stripped, openBrace);

            if (endBrace > openBrace)
            {
                for (var k = m.Index; k <= endBrace; k++)
                {
                    if (chars[k] != '\n' && chars[k] != '\r') chars[k] = ' ';
                }
            }
        }
        return new string(chars);
    }

    internal static int FindMatchingCodeBlockBrace(string text, int openBrace)
    {
        var depth = 0;
        var i = openBrace;
        while (i < text.Length)
        {
            var c = text[i];

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = i + 1 < text.Length ? i + 2 : text.Length;
                continue;
            }

            if (TrySkipCSharpStringOrChar(text, ref i))
            {
                continue;
            }

            if (c == '{')
            {
                depth++;
            }
            else if (c == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
            i++;
        }
        return -1;
    }

    internal static bool TrySkipCSharpStringOrChar(string text, ref int i)
    {
        var c = text[i];

        // Raw string literal: one or more '$' followed by 3+ '"' or bare 3+ '"'
        if (c is '$' or '"')
        {
            var p = i;
            while (p < text.Length && text[p] == '$') p++;
            var quoteStart = p;
            while (p < text.Length && text[p] == '"') p++;
            var quoteCount = p - quoteStart;
            if (quoteCount >= 3)
            {
                i = p;
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        var runStart = i;
                        while (i < text.Length && text[i] == '"') i++;
                        if (i - runStart >= quoteCount) return true;
                        continue;
                    }
                    i++;
                }
                return true;
            }
        }

        // Verbatim, interpolated, and regular string literals (tracking { ... } holes for C# 11+ interpolated strings)
        var isVerbatim = false;
        var isInterpolated = false;
        if (c == '@' && i + 1 < text.Length && text[i + 1] == '"')
        {
            isVerbatim = true;
            i += 2;
        }
        else if ((c == '$' && i + 2 < text.Length && text[i + 1] == '@' && text[i + 2] == '"') ||
                 (c == '@' && i + 2 < text.Length && text[i + 1] == '$' && text[i + 2] == '"'))
        {
            isVerbatim = true;
            isInterpolated = true;
            i += 3;
        }
        else if (c == '$' && i + 1 < text.Length && text[i + 1] == '"')
        {
            isInterpolated = true;
            i += 2;
        }
        else if (c == '"')
        {
            i += 1;
        }
        else if (c == '\'')
        {
            i++;
            while (i < text.Length)
            {
                if (text[i] == '\\') { i += 2; continue; }
                if (text[i] == '\'') { i++; return true; }
                if (text[i] == '\n') { return true; }
                i++;
            }
            return true;
        }
        else
        {
            return false;
        }

        while (i < text.Length)
        {
            if (isInterpolated && text[i] == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                i++;
                var holeDepth = 1;
                while (i < text.Length && holeDepth > 0)
                {
                    if (TrySkipCSharpStringOrChar(text, ref i))
                    {
                        continue;
                    }
                    if (text[i] == '{') holeDepth++;
                    else if (text[i] == '}') holeDepth--;
                    i++;
                }
                continue;
            }

            if (isVerbatim)
            {
                if (text[i] == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                    i++;
                    return true;
                }
                i++;
            }
            else
            {
                if (text[i] == '\\') { i += 2; continue; }
                if (text[i] == '"') { i++; return true; }
                if (text[i] == '\n') { return true; }
                i++;
            }
        }

        return true;
    }


    internal static string StripNonRazorStringLiteralsPreservingLines(string text)
    {
        return CSharpStringLiteralRegex().Replace(text, m =>
        {
            // Keep HTML attribute values that contain Razor `@` expressions (e.g. title="@L10n[GameVisuals.Key()]")
            if (m.Value.Contains('@', StringComparison.Ordinal))
            {
                return m.Value;
            }
            var nlCount = 0;
            foreach (var ch in m.Value) if (ch == '\n') nlCount++;
            return nlCount == 0 ? "\"\"" : "\"" + new string('\n', nlCount) + "\"";
        });
    }

    /// <summary>
    /// Links methods invoked in .razor markup/@code/@on* handlers back to their calling Razor component
    /// (via `calledFromMemberBodyBy`) so method-scope dead-code analysis traces reachability through Blazor components.
    /// </summary>

    internal static IEnumerable<string> SplitTypeTokens(string rawTypeExpr)
    {
        // Splits generic expressions like "IRepository<Order, Guid>" into ["IRepository", "Order", "Guid"]
        foreach (var part in rawTypeExpr.Split(['<', '>', ',', ' ', '\t', '\r', '\n', '[', ']', '?'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && char.IsLetter(trimmed[0]))
            {
                yield return trimmed;
            }
        }
    }

    internal static string ResolveComponentNamespace(string content, string filePath, string projectDir, string rootNamespace)
    {
        var nsMatch = NamespaceDirectiveRegex().Match(content);
        if (nsMatch.Success)
        {
            return nsMatch.Groups[1].Value.Trim();
        }

        var relDir = Path.GetDirectoryName(Path.GetRelativePath(projectDir, filePath));
        if (string.IsNullOrWhiteSpace(relDir) || relDir == ".")
        {
            return rootNamespace;
        }

        var segments = relDir
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
            .Select(SanitizeNamespaceSegment)
            .Where(s => !string.IsNullOrWhiteSpace(s));

        var suffix = string.Join('.', segments);
        return string.IsNullOrWhiteSpace(suffix) ? rootNamespace : $"{rootNamespace}.{suffix}";
    }

    internal static string SanitizeNamespaceSegment(string segment)
    {
        var chars = segment.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        var cleaned = new string(chars);
        return cleaned.Length > 0 && char.IsDigit(cleaned[0]) ? "_" + cleaned : cleaned;
    }

    internal static List<string> CollectEffectiveUsings(
        string filePath,
        string projectDir,
        Dictionary<string, List<string>> importsByDir,
        string content,
        IReadOnlyList<string>? extraGlobalUsings = null)
    {
        var usings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (extraGlobalUsings is { Count: > 0 })
        {
            foreach (var gu in extraGlobalUsings)
            {
                if (!string.IsNullOrWhiteSpace(gu) && seen.Add(gu))
                {
                    usings.Add(gu);
                }
            }
        }

        // Walk from projectDir down to file's directory collecting _Imports.razor
        var dirs = new List<string>();
        var current = Path.GetDirectoryName(filePath);
        var normProjectDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDir));

        while (!string.IsNullOrWhiteSpace(current))
        {
            dirs.Add(current);
            if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(current)).Equals(normProjectDir, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            current = Path.GetDirectoryName(current);
        }

        dirs.Reverse();
        foreach (var d in dirs)
        {
            if (importsByDir.TryGetValue(d, out var list))
            {
                foreach (var u in list)
                {
                    if (seen.Add(u)) usings.Add(u);
                }
            }
        }

        foreach (var u in ExtractUsings(content))
        {
            if (seen.Add(u)) usings.Add(u);
        }

        return usings;
    }

    internal static List<string> ExtractUsings(string content)
    {
        var result = new List<string>();
        foreach (Match m in UsingDirectiveRegex().Matches(content))
        {
            var ns = m.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(ns))
            {
                result.Add(ns);
            }
        }
        return result;
    }

    internal static List<string> ExtractTypeParameters(string content)
    {
        var result = new List<string>();
        foreach (Match m in TypeParamDirectiveRegex().Matches(content))
        {
            var name = m.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(name) && !result.Contains(name, StringComparer.Ordinal))
            {
                result.Add(name);
            }
        }
        return result;
    }

    internal static string StripComments(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;

        // First identify @code/@functions block ranges (quote- and C#-comment-aware) so we strip
        // C# // and /* */ comments only inside C# code blocks without corrupting URLs like https:// in markup or strings.
        var chars = content.ToCharArray();
        var codeRanges = new List<(int Start, int End)>();
        foreach (Match m in CodeBlockStartRegex().Matches(content))
        {
            var openBrace = m.Index + m.Length - 1;
            var endBrace = FindMatchingCodeBlockBrace(content, openBrace);
            if (endBrace > openBrace)
            {
                codeRanges.Add((openBrace + 1, endBrace));
            }
        }

        // Strip Razor comments (@* ... *@) and HTML comments (<!-- ... -->) outside C# string literals
        static void BlankRangePreservingNewlines(char[] buffer, int start, int endExclusive)
        {
            for (var k = start; k < endExclusive && k < buffer.Length; k++)
            {
                if (buffer[k] != '\n' && buffer[k] != '\r')
                {
                    buffer[k] = ' ';
                }
            }
        }

        bool IsInsideCodeBlock(int idx)
        {
            foreach (var (s, e) in codeRanges)
            {
                if (idx >= s && idx < e) return true;
            }
            return false;
        }

        // Strip C# comments inside @code / @functions blocks while preserving string/char literals
        foreach (var (start, end) in codeRanges)
        {
            var i = start;
            while (i < end)
            {
                if (content[i] == '/' && i + 1 < end && content[i + 1] == '/')
                {
                    var cStart = i;
                    i += 2;
                    while (i < end && content[i] != '\n') i++;
                    BlankRangePreservingNewlines(chars, cStart, i);
                    continue;
                }
                if (content[i] == '/' && i + 1 < end && content[i + 1] == '*')
                {
                    var cStart = i;
                    i += 2;
                    while (i + 1 < end && !(content[i] == '*' && content[i + 1] == '/')) i++;
                    i = i + 1 < end ? i + 2 : end;
                    BlankRangePreservingNewlines(chars, cStart, i);
                    continue;
                }
                if (TrySkipCSharpStringOrChar(content, ref i))
                {
                    continue;
                }
                i++;
            }
        }

        // Strip @* ... *@ and <!-- ... --> in markup regions (outside C# code blocks)
        var pos = 0;
        while (pos < content.Length)
        {
            if (IsInsideCodeBlock(pos))
            {
                pos++;
                continue;
            }

            if (content[pos] == '@' && pos + 1 < content.Length && content[pos + 1] == '*')
            {
                var cStart = pos;
                pos += 2;
                while (pos + 1 < content.Length && !(content[pos] == '*' && content[pos + 1] == '@')) pos++;
                pos = pos + 1 < content.Length ? pos + 2 : content.Length;
                BlankRangePreservingNewlines(chars, cStart, pos);
                continue;
            }

            if (content[pos] == '<' && pos + 3 < content.Length &&
                content[pos + 1] == '!' && content[pos + 2] == '-' && content[pos + 3] == '-')
            {
                var cStart = pos;
                pos += 4;
                while (pos + 2 < content.Length && !(content[pos] == '-' && content[pos + 1] == '-' && content[pos + 2] == '>')) pos++;
                pos = pos + 2 < content.Length ? pos + 3 : content.Length;
                BlankRangePreservingNewlines(chars, cStart, pos);
                continue;
            }

            pos++;
        }

        return new string(chars);
    }

    internal static int ComputeLineNumber(string text, int index)
    {
        var line = 1;
        var limit = Math.Min(index, text.Length);
        for (var i = 0; i < limit; i++)
        {
            if (text[i] == '\n') line++;
        }
        return line;
    }

    internal static string RemoveHeaderDirectives(string content)
    {
        var lines = content.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("@using ", StringComparison.Ordinal) ||
                trimmed.StartsWith("@namespace ", StringComparison.Ordinal) ||
                trimmed.StartsWith("@page ", StringComparison.Ordinal))
            {
                lines[i] = string.Empty;
            }
        }
        return string.Join('\n', lines);
    }

    internal static string ExtractSimpleName(string typeId)
    {
        var scopeSep = typeId.IndexOf("::", StringComparison.Ordinal);
        var unscoped = scopeSep >= 0 ? typeId[(scopeSep + 2)..] : typeId;
        var lt = unscoped.IndexOf('<');
        var withoutGeneric = lt > 0 ? unscoped[..lt] : unscoped;
        var dot = withoutGeneric.LastIndexOf('.');
        return dot >= 0 ? withoutGeneric[(dot + 1)..] : withoutGeneric;
    }

    internal static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 1;
        foreach (var ch in text)
        {
            if (ch == '\n') count++;
        }
        if (text[^1] == '\n') count--;
        return Math.Max(1, count);
    }


    internal static List<string> EnumerateRazorFiles(string projectDir) =>
        EnumerateFilesByExtension(projectDir, ".razor");

    internal static List<string> EnumerateFilesByExtension(string projectDir, string extension)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(projectDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (file.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(file);
                    }
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("wwwroot", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    stack.Push(sub);
                }
            }
            catch
            {
                // Ignore inaccessible directories
            }
        }

        return results;
    }
}

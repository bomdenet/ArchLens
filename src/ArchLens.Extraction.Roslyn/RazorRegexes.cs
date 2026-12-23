using System.Text.RegularExpressions;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Shared generated regexes used by the Razor scanners and parser.
/// </summary>
internal static partial class RazorRegexes
{
    [GeneratedRegex(@"^\s*@namespace\s+([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    internal static partial Regex NamespaceDirectiveRegex();

    [GeneratedRegex(@"^\s*@using\s+(?:static\s+)?(?:[A-Za-z_][A-Za-z0-9_]*\s*=\s*)?([A-Za-z_][A-Za-z0-9_\.]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    internal static partial Regex UsingDirectiveRegex();

    [GeneratedRegex(@"^\s*@inject\s+([A-Za-z_][A-Za-z0-9_\.<>,\s\?]*?)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    internal static partial Regex InjectDirectiveRegex();

    [GeneratedRegex(@"^\s*@typeparam\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    internal static partial Regex TypeParamDirectiveRegex();

    [GeneratedRegex(@"\bnew\s+([A-Z][A-Za-z0-9_\.]*)\s*(?:<|\(|\{)", RegexOptions.CultureInvariant)]
    internal static partial Regex ObjectCreationRegex();

    [GeneratedRegex(@"<\s*([a-z][a-z0-9-]*)(?=[\s/>])", RegexOptions.CultureInvariant)]
    internal static partial Regex HtmlTagNameRegex();

    [GeneratedRegex(@"@(?:code|functions)\s*\{", RegexOptions.CultureInvariant)]
    internal static partial Regex CodeBlockStartRegex();

    [GeneratedRegex(@"(?:@""(?:""""|[^""])*""|""(?:\\.|[^""\\\r\n])*"")", RegexOptions.CultureInvariant)]
    internal static partial Regex CSharpStringLiteralRegex();
}

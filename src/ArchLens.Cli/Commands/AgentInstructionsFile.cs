using System.Text;

namespace ArchLens.Cli;

/// <summary>
/// Creates or updates the ArchLens-managed section in a repository's AGENTS.md. The marker
/// block makes repeated <c>archlens init --agent</c> runs idempotent and leaves hand-written
/// repository instructions untouched.
/// </summary>
internal static class AgentInstructionsFile
{
    internal const string FileName = "AGENTS.md";
    internal const string BeginMarker = "<!-- archlens:begin -->";
    internal const string EndMarker = "<!-- archlens:end -->";

    internal static string ResolvePath(string targetDirectory) =>
        Path.Combine(Path.GetFullPath(targetDirectory), FileName);

    internal static string RenderSection() =>
        $"""
        {BeginMarker}
        ## Architecture checks (ArchLens)

        This repository is C#/.NET. Use the ArchLens MCP tools for architecture work:

        - Start with `overview` to map projects, cycles, and workspace health. If `.archlens.yaml` is missing, call `suggest_config` or use a preset.
        - Before changing a widely referenced type, interface, or namespace, call `impact` and `inspect_symbol`.
        - After code changes, call `check_rules` and `diff` (`gitRef: "HEAD"`) to verify cycles, violations, complexity, and dead code.
        - If a result reports `degraded` or `partial`, fix restore/build errors first and do not treat skipped projects as clean.
        - CLI fallback: `archlens overview .` and `archlens check .`.
        {EndMarker}
        """;

    internal static void Validate(string targetDirectory)
    {
        var path = ResolvePath(targetDirectory);
        if (!File.Exists(path))
        {
            return;
        }

        ValidateMarkers(path, File.ReadAllText(path));
    }

    internal static string WriteToDirectory(string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var path = ResolvePath(targetDirectory);

        if (!File.Exists(path))
        {
            var newSection = RenderSection().ReplaceLineEndings(Environment.NewLine);
            File.WriteAllText(path, newSection + Environment.NewLine);
            return path;
        }

        var text = File.ReadAllText(path);
        ValidateMarkers(path, text);
        // Preserve the existing file's line-ending style instead of mixing LF and CRLF.
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var section = RenderSection().ReplaceLineEndings(newline);
        var begin = text.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = text.IndexOf(EndMarker, StringComparison.Ordinal);

        if (begin < 0 && end < 0)
        {
            File.WriteAllText(path, text.TrimEnd() + newline + newline + section + newline);
            return path;
        }

        var before = text[..begin].TrimEnd();
        var after = text[(end + EndMarker.Length)..].TrimStart();
        var builder = new StringBuilder();
        if (before.Length > 0)
        {
            builder.Append(before).Append(newline).Append(newline);
        }
        builder.Append(section).Append(newline);
        if (after.Length > 0)
        {
            builder.Append(newline).Append(after).Append(newline);
        }

        File.WriteAllText(path, builder.ToString());
        return path;
    }

    private static void ValidateMarkers(string path, string text)
    {
        var begin = text.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = text.IndexOf(EndMarker, StringComparison.Ordinal);
        if (begin < 0 && end < 0)
        {
            return;
        }

        if (begin < 0 || end < begin)
        {
            throw new InvalidDataException(
                $"'{path}' contains an incomplete ArchLens marker block. Restore both '{BeginMarker}' and '{EndMarker}' or remove the block before running init --agent again.");
        }

        var nestedBegin = text.IndexOf(BeginMarker, begin + BeginMarker.Length, StringComparison.Ordinal);
        if (nestedBegin >= 0 && nestedBegin < end)
        {
            throw new InvalidDataException(
                $"'{path}' contains nested ArchLens marker blocks. Keep a single '{BeginMarker}' ... '{EndMarker}' block before running init --agent again.");
        }

        if (text.IndexOf(BeginMarker, end + EndMarker.Length, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidDataException(
                $"'{path}' contains multiple ArchLens marker blocks. Keep a single '{BeginMarker}' ... '{EndMarker}' block before running init --agent again.");
        }
    }
}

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

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    internal static string ResolvePath(string targetDirectory) =>
        Path.Combine(Path.GetFullPath(targetDirectory), FileName);

    internal static string RenderSection(string targetDirectory)
    {
        var path = ResolvePath(targetDirectory);
        var newline = File.Exists(path)
            ? DetectNewline(File.ReadAllText(path))
            : Environment.NewLine;
        return RenderSectionCore().ReplaceLineEndings(newline);
    }

    internal static void Validate(string targetDirectory)
    {
        var path = ResolvePath(targetDirectory);
        if (!File.Exists(path))
        {
            return;
        }

        ValidateMarkers(path, File.ReadAllText(path));
    }

    /// <summary>
    /// Checks that AGENTS.md can be replaced before the caller writes the primary config.
    /// This turns read-only files and directories into a clean failure with no half-written run.
    /// </summary>
    internal static void EnsureWritable(string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var path = ResolvePath(targetDirectory);
        if (Directory.Exists(path))
        {
            throw new IOException($"'{path}' is a directory; AGENTS.md must be a file.");
        }

        if (File.Exists(path))
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return;
        }

        var probePath = Path.Combine(targetDirectory, $".archlens-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using var probe = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UnauthorizedAccessException(
                $"'{targetDirectory}' is not writable; cannot update AGENTS.md.",
                ex);
        }
    }

    internal static string WriteToDirectory(string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var path = ResolvePath(targetDirectory);

        if (!File.Exists(path))
        {
            var newSection = RenderSection(targetDirectory);
            File.WriteAllText(path, newSection + Environment.NewLine, Utf8NoBom);
            return path;
        }

        var text = File.ReadAllText(path);
        ValidateMarkers(path, text);
        var newline = DetectNewline(text);
        var section = RenderSectionCore().ReplaceLineEndings(newline);
        var begin = text.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = text.IndexOf(EndMarker, StringComparison.Ordinal);
        var encoding = HasUtf8Bom(path) ? Utf8Bom : Utf8NoBom;

        if (begin < 0 && end < 0)
        {
            var builder = new StringBuilder();
            var trimmed = text.TrimEnd();
            if (trimmed.Length > 0)
            {
                builder.Append(trimmed).Append(newline).Append(newline);
            }
            builder.Append(section).Append(newline);
            File.WriteAllText(path, builder.ToString(), encoding);
            return path;
        }

        var before = text[..begin].TrimEnd();
        var after = text[(end + EndMarker.Length)..].Trim();
        var replacement = new StringBuilder();
        if (before.Length > 0)
        {
            replacement.Append(before).Append(newline).Append(newline);
        }
        replacement.Append(section).Append(newline);
        if (after.Length > 0)
        {
            replacement.Append(newline).Append(after).Append(newline);
        }

        File.WriteAllText(path, replacement.ToString(), encoding);
        return path;
    }

    private static string RenderSectionCore() =>
        $"""
        {BeginMarker}
        ## Architecture checks (ArchLens)

        This repository uses ArchLens to analyze its C#/.NET architecture.

        - Start with `overview` to map projects, cycles, and workspace health. If `.archlens.yaml` is missing, call `suggest_config` or use a preset.
        - Before changing a widely referenced type, interface, or namespace, call `impact` and `inspect_symbol`.
        - After code changes, call `check_rules` and `diff` (`gitRef: "HEAD"`) to verify cycles, violations, complexity, and dead code.
        - If a result reports `degraded` or `partial`, fix restore/build errors first and do not treat skipped projects as clean.
        - CLI fallback: `archlens overview .` and `archlens check .`.
        {EndMarker}
        """;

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

        if (text.IndexOf(EndMarker, end + EndMarker.Length, StringComparison.Ordinal) >= 0)
        {
            throw new InvalidDataException(
                $"'{path}' contains multiple ArchLens end markers. Keep a single '{BeginMarker}' ... '{EndMarker}' block before running init --agent again.");
        }
    }

    private static string DetectNewline(string text) =>
        text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    private static bool HasUtf8Bom(string path)
    {
        using var stream = File.OpenRead(path);
        return stream.ReadByte() == 0xEF &&
               stream.ReadByte() == 0xBB &&
               stream.ReadByte() == 0xBF;
    }
}

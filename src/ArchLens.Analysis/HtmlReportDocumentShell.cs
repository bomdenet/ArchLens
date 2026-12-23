using System.Globalization;
using System.Text;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportDocumentShell
{
    public static void AppendDocumentStart(StringBuilder sb, string titleTarget, ArchitectureSnapshot snapshot)
    {
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"UTF-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />");
        sb.AppendLine("  <meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:;\" />");
        sb.AppendLine($"  <title>ArchLens Architecture Report — {HtmlReportAssets.Esc(titleTarget)}</title>");
        HtmlReportAssets.AppendStyles(sb);
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<main class=\"container\">");
        sb.AppendLine("  <header>");
        sb.AppendLine("    <h1>ArchLens Architecture Report</h1>");
        sb.AppendLine($"    <p class=\"meta\">Target: <code>{HtmlReportAssets.Esc(titleTarget)}</code> &bull; Snapshot: <code>{HtmlReportAssets.Esc(snapshot.SnapshotId)}</code> &bull; Captured: {HtmlReportAssets.Esc(snapshot.CapturedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture))}</p>");
        sb.AppendLine("  </header>");

        if (snapshot.Graph.LoadStatus is { Degraded: true } loadStatus)
        {
            var degradedProjPart = loadStatus.DegradedProjects is { Count: > 0 }
                ? $" ({string.Join(", ", loadStatus.DegradedProjects)})"
                : string.Empty;
            sb.AppendLine("  <section class=\"degraded-banner\" role=\"alert\">");
            sb.AppendLine($"    <strong>Degraded Workspace ({loadStatus.ProjectsLoaded}/{loadStatus.ProjectsExpected} projects loaded cleanly{HtmlReportAssets.Esc(degradedProjPart)})</strong>");
            if (!string.IsNullOrWhiteSpace(loadStatus.Note))
            {
                sb.AppendLine($"    <p>{HtmlReportAssets.Esc(loadStatus.Note)}</p>");
            }
            sb.AppendLine("  </section>");
        }
    }

    public static void AppendDocumentEnd(StringBuilder sb)
    {
        sb.AppendLine("</main>");
        HtmlReportAssets.AppendClientScript(sb);
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
    }

    public static string ExtractTargetBasename(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return "(unknown)";
        }

        var trimmed = targetPath.Trim().TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return targetPath;
        }

        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        var basename = lastSep >= 0 && lastSep < trimmed.Length - 1
            ? trimmed[(lastSep + 1)..]
            : trimmed;
        return string.IsNullOrWhiteSpace(basename) ? targetPath : basename;
    }
}

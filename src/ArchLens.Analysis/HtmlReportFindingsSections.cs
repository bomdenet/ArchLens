using System.Text;
using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class HtmlReportFindingsSections
{
    private static string Esc(string text) => HtmlReportAssets.Esc(text);

    public static void AppendViolationsSection(StringBuilder sb, RuleCheckReport report, bool isDegraded)
    {
        sb.AppendLine("  <section class=\"card\">");
        var infoPart = report.InfoCount > 0 ? $", {report.InfoCount} info" : "";
        sb.AppendLine($"    <h2>Architecture Rule Check ({report.RulesEvaluated} rules: {report.ErrorCount} errors, {report.WarningCount} warnings{infoPart})</h2>");
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            sb.AppendLine($"    <p class=\"note-banner\">{Esc(report.Note)}</p>");
        }
        if (report.Violations.Count == 0)
        {
            if (isDegraded)
            {
                sb.AppendLine("    <p class=\"warn-text\">Workspace load was degraded — 0 violations reported on partial results (failed/degraded projects were excluded or incomplete).</p>");
            }
            else
            {
                sb.AppendLine("    <p class=\"ok-text\">All architecture rules passed with 0 violations.</p>");
            }
        }
        else
        {
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Severity</th><th>Rule</th><th>Message</th><th>Location</th></tr></thead><tbody>");
            foreach (var v in report.Violations)
            {
                var badge = v.Severity.ToString().ToLowerInvariant();
                sb.AppendLine($"      <tr><td><span class=\"badge {badge}\">{Esc(v.Severity.ToString())}</span></td><td><code>{Esc(v.RuleId)}</code></td><td>{Esc(v.Message)}</td><td><code>{Esc(v.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (report.Truncated)
            {
                sb.AppendLine($"    <p class=\"meta\">Showing {report.Violations.Count} of {report.TotalViolations} total violations.</p>");
            }
        }
        sb.AppendLine("  </section>");
    }

    public static void AppendAnalyzersSection(StringBuilder sb, AnalyzerDiagnosticsReport report)
    {
        sb.AppendLine("  <section class=\"card\">");
        var profilePart = !string.IsNullOrWhiteSpace(report.Profile) ? $" &bull; profile: {Esc(report.Profile)}" : string.Empty;
        sb.AppendLine($"    <h2>Roslyn Analyzers ({report.TotalDiagnostics} diagnostics: {report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info{profilePart})</h2>");
        if (!string.IsNullOrWhiteSpace(report.Note))
        {
            sb.AppendLine($"    <p class=\"note-banner\">{Esc(HtmlReportAnalyzerFilter.SanitizeAnalyzerNoteForHtml(report.Note))}</p>");
        }

        if (report.RuleSummary is { Count: > 0 })
        {
            sb.AppendLine("    <h3>Rule Summary</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Rule</th><th>Title</th><th>Category</th><th>Severity</th><th>Count</th><th>Projects</th><th>Sample Locations</th></tr></thead><tbody>");
            foreach (var rs in report.RuleSummary.Take(50))
            {
                var badge = rs.Severity.ToString().ToLowerInvariant();
                var samples = string.Join(", ", rs.SampleLocations.Select(l => l.ToShortString()));
                sb.AppendLine($"      <tr><td><code>{Esc(rs.Id)}</code></td><td>{Esc(rs.Title)}</td><td>{Esc(rs.Category)}</td><td><span class=\"badge {badge}\">{Esc(rs.Severity.ToString())}</span></td><td>{rs.Count}</td><td>{rs.ProjectCount}</td><td><code>{Esc(samples)}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
        }

        if (report.Diagnostics.Count > 0)
        {
            sb.AppendLine("    <h3>Top Diagnostics</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Severity</th><th>Rule</th><th>Category</th><th>Project</th><th>Message</th><th>Location</th></tr></thead><tbody>");
            foreach (var d in report.Diagnostics.Take(100))
            {
                var badge = d.Severity.ToString().ToLowerInvariant();
                sb.AppendLine($"      <tr><td><span class=\"badge {badge}\">{Esc(d.Severity.ToString())}</span></td><td><code>{Esc(d.Id)}</code></td><td>{Esc(d.Category)}</td><td><code>{Esc(d.ProjectName ?? "")}</code></td><td>{Esc(d.Message)}</td><td><code>{Esc(d.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (report.Truncated || report.Diagnostics.Count > 100)
            {
                var shown = Math.Min(report.Diagnostics.Count, 100);
                sb.AppendLine($"    <p class=\"meta\">Showing {shown} of {report.TotalDiagnostics} analyzer diagnostics.</p>");
            }
        }
        sb.AppendLine("  </section>");
    }

    public static void AppendDiSection(StringBuilder sb, DiAnalysisReport di)
    {
        sb.AppendLine("  <section class=\"card\">");
        if (di.CaptiveDependencyCount > 0)
        {
            sb.AppendLine($"    <h2>DI Captive Dependencies ({di.CaptiveDependencyCount}) &amp; DI Analysis</h2>");
        }
        else
        {
            sb.AppendLine($"    <h2>DI Analysis ({di.RegistrationCount} registrations)</h2>");
        }

        sb.AppendLine($"    <p class=\"meta\">Registrations: <strong>{di.RegistrationCount}</strong> &bull; Captive dependencies: <strong>{di.CaptiveDependencyCount}</strong> &bull; Single-implementation interfaces: <strong>{di.SingleImplementationCount}</strong></p>");

        if (di.CaptiveDependencyCount > 0)
        {
            sb.AppendLine("    <h3>Captive Dependencies</h3>");
            sb.AppendLine("    <ul>");
            foreach (var issue in di.CaptiveDependencies)
            {
                sb.AppendLine($"      <li><code>{Esc(issue.DependencyPath)}</code> <span class=\"meta\">{Esc(issue.Location?.ToShortString() ?? "")}</span></li>");
            }
            sb.AppendLine("    </ul>");
        }

        if (di.SingleImplementationInterfaces.Count > 0)
        {
            sb.AppendLine($"    <h3>Single-Implementation Interfaces ({di.SingleImplementationCount})</h3>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Interface</th><th>Implementation</th><th>DI Registered</th><th>Consumers</th><th>Cross-Project</th></tr></thead><tbody>");
            foreach (var s in di.SingleImplementationInterfaces.Take(50))
            {
                var crossLabel = s.IsCrossProject ? "Yes" : "No";
                sb.AppendLine($"      <tr><td><code>{Esc(s.InterfaceTypeId)}</code></td><td><code>{Esc(s.ImplementationTypeId)}</code></td><td>{(s.IsDiRegistered ? "Yes" : "No")}</td><td>{s.ConsumerCount}</td><td>{crossLabel}</td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (di.SingleImplementationInterfaces.Count > 50)
            {
                sb.AppendLine($"    <p class=\"meta\">Showing 50 of {di.SingleImplementationCount} single-implementation interfaces.</p>");
            }
        }

        sb.AppendLine("  </section>");
    }

    public static void AppendDeadCodeSection(StringBuilder sb, DeadCodeReport dead)
    {
        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine($"    <h2>Dead Code Candidates ({dead.UnreferencedCount})</h2>");
        if (!string.IsNullOrWhiteSpace(dead.Note))
        {
            sb.AppendLine($"    <p class=\"note-banner\">{Esc(dead.Note)}</p>");
        }
        if (dead.TestOnlyCount is > 0)
        {
            sb.AppendLine($"    <p class=\"note-banner\">Test-only references: <strong>{dead.TestOnlyCount.Value}</strong> symbol(s) are referenced exclusively by test projects and excluded from unreferenced dead code candidates.</p>");
        }
        if (dead.Candidates.Count > 0)
        {
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Symbol</th><th>Accessibility</th><th>Reason</th><th>Location</th></tr></thead><tbody>");
            foreach (var c in dead.Candidates.Take(100))
            {
                sb.AppendLine($"      <tr><td><code>{Esc(c.FullName)}</code></td><td>{Esc(c.Accessibility.ToString())}</td><td>{Esc(c.Reason)}</td><td><code>{Esc(c.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div>");
            if (dead.Candidates.Count > 100 || dead.Truncated)
            {
                var shown = Math.Min(dead.Candidates.Count, 100);
                sb.AppendLine($"    <p class=\"meta\">Showing {shown} of {dead.UnreferencedCount} dead code candidates.</p>");
            }
        }
        else if (dead.UnreferencedCount == 0)
        {
            sb.AppendLine("    <p class=\"ok-text\">0 unreferenced dead code candidates detected.</p>");
        }

        if (dead.TestOnlyCandidates is { Count: > 0 })
        {
            sb.AppendLine($"    <details><summary>Test-Only Referenced Symbols ({dead.TestOnlyCount ?? dead.TestOnlyCandidates.Count})</summary>");
            sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Symbol</th><th>Project</th><th>Location</th></tr></thead><tbody>");
            foreach (var tc in dead.TestOnlyCandidates.Take(50))
            {
                sb.AppendLine($"      <tr><td><code>{Esc(tc.FullName)}</code></td><td><code>{Esc(tc.ProjectName)}</code></td><td><code>{Esc(tc.Location?.ToShortString() ?? "")}</code></td></tr>");
            }
            sb.AppendLine("    </tbody></table></div></details>");
        }
        sb.AppendLine("  </section>");
    }

    public static void AppendSuppressedAndAcknowledgedSection(
        StringBuilder sb,
        SolutionOverviewReport overview,
        RuleCheckReport? rulesReport,
        DeadCodeReport? deadCodeReport)
    {
        var suppressedCycles = BuildSuppressedCycles(rulesReport, overview);
        var ackViolations = rulesReport?.AcknowledgedViolations ?? [];
        var ackDeadCode = BuildAcknowledgedDeadCode(rulesReport, deadCodeReport);

        if (suppressedCycles.Count == 0 && ackViolations.Count == 0 && ackDeadCode.Count == 0)
        {
            return;
        }

        sb.AppendLine("  <section class=\"card\">");
        sb.AppendLine("    <h2>Suppressed Cycles &amp; Acknowledged Findings</h2>");

        if (suppressedCycles.Count > 0)
        {
            AppendSuppressedCyclesSection(sb, suppressedCycles);
        }

        if (ackViolations.Count > 0)
        {
            AppendAcknowledgedViolationsSection(sb, ackViolations);
        }

        if (ackDeadCode.Count > 0)
        {
            AppendAcknowledgedDeadCodeSection(sb, ackDeadCode);
        }

        sb.AppendLine("  </section>");
    }

    private static Dictionary<string, int> BuildSuppressedCycles(
        RuleCheckReport? rulesReport,
        SolutionOverviewReport overview)
    {
        var suppressedCycles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (rulesReport?.SuppressedCycles is { Count: > 0 } ruleSuppressed)
        {
            foreach (var (reason, count) in ruleSuppressed) suppressedCycles[reason] = count;
        }
        else if (overview.SuppressedNamespaceCycles is { Count: > 0 } overviewSuppressed)
        {
            foreach (var (reason, count) in overviewSuppressed) suppressedCycles[reason] = count;
        }

        return suppressedCycles;
    }

    private static List<DeadCodeAcknowledgement> BuildAcknowledgedDeadCode(
        RuleCheckReport? rulesReport,
        DeadCodeReport? deadCodeReport)
    {
        var ackDeadCode = new List<DeadCodeAcknowledgement>();
        if (rulesReport?.AcknowledgedDeadCode is { Count: > 0 } rAck) ackDeadCode.AddRange(rAck);
        if (deadCodeReport?.Acknowledged is { Count: > 0 } dAck)
        {
            var seenSymbols = ackDeadCode.Select(a => a.Symbol).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var a in dAck)
            {
                if (seenSymbols.Add(a.Symbol)) ackDeadCode.Add(a);
            }
        }

        return ackDeadCode;
    }

    private static void AppendSuppressedCyclesSection(StringBuilder sb, Dictionary<string, int> suppressedCycles)
    {
        sb.AppendLine("    <h3>Suppressed Cycles</h3>");
        sb.AppendLine("    <ul>");
        foreach (var (reason, count) in suppressedCycles.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            sb.AppendLine($"      <li><code>{Esc(reason)}</code>: <strong>{count}</strong></li>");
        }
        sb.AppendLine("    </ul>");
    }

    private static void AppendAcknowledgedViolationsSection(
        StringBuilder sb,
        IReadOnlyList<AcknowledgedRuleViolation> ackViolations)
    {
        sb.AppendLine($"    <h3>Acknowledged Rule Violations ({ackViolations.Count})</h3>");
        sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Rule</th><th>Symbol</th><th>Reason</th></tr></thead><tbody>");
        foreach (var a in ackViolations)
        {
            sb.AppendLine($"      <tr><td><code>{Esc(a.Violation.RuleId)}</code></td><td><code>{Esc(a.Symbol)}</code></td><td>{Esc(a.Reason)}</td></tr>");
        }
        sb.AppendLine("    </tbody></table></div>");
    }

    private static void AppendAcknowledgedDeadCodeSection(
        StringBuilder sb,
        List<DeadCodeAcknowledgement> ackDeadCode)
    {
        sb.AppendLine($"    <h3>Acknowledged Dead Code ({ackDeadCode.Count})</h3>");
        sb.AppendLine("    <div class=\"table-scroll\"><table class=\"data\"><thead><tr><th>Symbol</th><th>Reason</th></tr></thead><tbody>");
        foreach (var a in ackDeadCode)
        {
            sb.AppendLine($"      <tr><td><code>{Esc(a.Symbol)}</code></td><td>{Esc(a.Reason)}</td></tr>");
        }
        sb.AppendLine("    </tbody></table></div>");
    }
}

using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using ArchLens.Mcp.Feedback;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ArchLens.Mcp;

/// <summary>
/// Lets an agent report friction with ArchLens itself — a wrong analysis result, a confusing payload, a missing
/// capability. Reports are sanitized, rate-limited, deduplicated by fingerprint and queued locally when the intake
/// is unreachable, so the tool never blocks or breaks an analysis run.
/// </summary>
[McpServerToolType]
public sealed class FeedbackTools(FeedbackService feedback)
{
    private static readonly string ArchLensVersion = typeof(FeedbackTools).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(FeedbackTools).Assembly.GetName().Version?.ToString(3)
        ?? "unknown";

    private static readonly string RuntimeDescription =
        $"{RuntimeInformation.FrameworkDescription} ({RuntimeInformation.RuntimeIdentifier})";

    private readonly FeedbackService _feedback = feedback;

    [McpServerTool(Name = "give_feedback", Title = "Give ArchLens Feedback", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = true)]
    [Description("Report a bug, wrong result, missing feature, or performance issue in ArchLens itself (never the user's codebase). Write in English with observed vs expected behavior; omit secrets or proprietary code.")]
    public async Task<CallToolResult> GiveFeedbackAsync(
        [Description("Feedback category.")] string category,
        [Description("Issue severity.")] string severity,
        [Description("One-sentence summary (max 240 chars).")] string summary,
        [Description("Reproduction steps and observed vs expected behavior (max 4000 chars).")] string? details = null,
        [Description("Affected area, e.g. tool, CLI command, rule, or preset (max 100 chars).")] string? area = null,
        [Description("Misbehaving ArchLens MCP tool name.")] string? tool = null,
        CancellationToken cancellationToken = default)
    {
        var cleanCategory = FeedbackSanitizer.Clean(category, 32).ToLowerInvariant();
        if (!FeedbackReport.Categories.Contains(cleanCategory))
        {
            return McpResponseFormatter.Error(
                "invalid_feedback",
                $"Parameter 'category' must be one of: {string.Join(", ", FeedbackReport.Categories)}.");
        }

        var cleanSeverity = FeedbackSanitizer.Clean(severity, 16).ToLowerInvariant();
        if (!FeedbackReport.Severities.Contains(cleanSeverity))
        {
            return McpResponseFormatter.Error(
                "invalid_feedback",
                $"Parameter 'severity' must be one of: {string.Join(", ", FeedbackReport.Severities)}.");
        }

        var cleanSummary = FeedbackSanitizer.Prepare(summary, FeedbackSanitizer.MaxSummaryLength);
        if (cleanSummary.Length == 0)
        {
            return McpResponseFormatter.Error("invalid_feedback", "Parameter 'summary' must not be empty.");
        }

        var cleanDetails = Normalize(FeedbackSanitizer.PrepareMultiline(details, FeedbackSanitizer.MaxDetailsLength));
        var cleanArea = Normalize(FeedbackSanitizer.Prepare(area, FeedbackSanitizer.MaxAreaLength));
        var cleanTool = Normalize(FeedbackSanitizer.Prepare(tool, FeedbackSanitizer.MaxToolLength));

        var report = new FeedbackReport(
            Id: Guid.NewGuid(),
            cleanCategory,
            cleanSeverity,
            cleanSummary,
            cleanDetails,
            cleanArea,
            cleanTool,
            ArchLensVersion,
            RuntimeDescription,
            DateTimeOffset.UtcNow,
            FeedbackReport.ComputeFingerprint(cleanCategory, cleanArea, cleanSummary));

        var outcome = await _feedback.SubmitAsync(report, cancellationToken).ConfigureAwait(false);
        return McpResponseFormatter.Ok(new
        {
            status = outcome.Status,
            transport = outcome.Transport,
            repository = outcome.Transport == "github" ? _feedback.Repository : null,
            issueUrl = outcome.IssueUrl,
            fingerprint = outcome.Fingerprint,
            reason = outcome.Reason,
            error = outcome.Error,
            hint = outcome.Hint
        });
    }

    private static string? Normalize(string value) => value.Length == 0 ? null : value;
}

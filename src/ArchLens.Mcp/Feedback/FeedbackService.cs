using System.Collections.Concurrent;

namespace ArchLens.Mcp.Feedback;

/// <summary>Statuses reported back to the agent; the tool surfaces them verbatim.</summary>
public static class FeedbackStatus
{
    public const string Created = "created";
    public const string Duplicate = "duplicate";
    public const string Queued = "queued";
    public const string Disabled = "disabled";
    public const string Failed = "failed";
}

public sealed record FeedbackOutcome(
    string Status,
    string Fingerprint,
    string? IssueUrl = null,
    string? Reason = null,
    string? Error = null,
    string? Hint = null,
    string? Transport = null);

/// <summary>
/// Decides what happens to a report: deliver now, queue for a later start, or explain why nothing was sent.
/// Everything here is best-effort by design — a feedback tool that can fail an analysis is worse than no tool.
/// </summary>
public sealed class FeedbackService
{
    private readonly FeedbackOptions _options;
    private readonly IFeedbackSender _sender;
    private readonly FeedbackOutbox _outbox;
    private readonly FeedbackRateLimiter _limiter;

    /// <summary>
    /// Delivered reports whose file stayed on disk (locked by another process), so a later cycle does not resend them.
    /// Entries are dropped as soon as the delete finally succeeds.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _deliveredFiles = new(StringComparer.OrdinalIgnoreCase);

    public FeedbackService(
        FeedbackOptions options,
        IFeedbackSender sender,
        FeedbackOutbox outbox,
        TimeProvider? timeProvider = null)
    {
        _options = options;
        _sender = sender;
        _outbox = outbox;
        _limiter = new FeedbackRateLimiter(
            Path.Combine(options.OutboxDirectory, "rate-limit.json"),
            options.MaxPerHour,
            timeProvider ?? TimeProvider.System);
    }

    public bool IsEnabled => _options.Mode != FeedbackMode.Off && (_options.Mode == FeedbackMode.Outbox || _options.CanDeliver);

    public string Repository => _options.Repository;

    public async Task<FeedbackOutcome> SubmitAsync(FeedbackReport report, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return new FeedbackOutcome(
                FeedbackStatus.Disabled,
                report.Fingerprint,
                Hint: _options.Mode == FeedbackMode.Off
                    ? "Feedback is disabled by ARCHLENS_FEEDBACK_MODE=off."
                    : "Feedback is not configured: set ARCHLENS_FEEDBACK_URL (shared intake) or " +
                      "ARCHLENS_FEEDBACK_TOKEN (GitHub PAT with issues:write).");
        }

        if (_outbox.Contains(report.Fingerprint))
        {
            return new FeedbackOutcome(FeedbackStatus.Queued, report.Fingerprint, Reason: "already_pending");
        }

        if (_options.Mode == FeedbackMode.Outbox || !_options.CanDeliver)
        {
            return _outbox.Enqueue(report)
                ? new FeedbackOutcome(FeedbackStatus.Queued, report.Fingerprint, Reason: "outbox_mode", Transport: "outbox")
                : new FeedbackOutcome(FeedbackStatus.Failed, report.Fingerprint, Reason: "outbox_unwritable", Transport: "outbox");
        }

        if (!_limiter.TryAcquire())
        {
            return _outbox.Enqueue(report, "rate_limited")
                ? new FeedbackOutcome(FeedbackStatus.Queued, report.Fingerprint, Reason: "rate_limited", Transport: "outbox")
                : new FeedbackOutcome(FeedbackStatus.Failed, report.Fingerprint, Reason: "outbox_unwritable", Error: "rate_limited", Transport: "outbox");
        }

        var result = await _sender.SendAsync(report, cancellationToken).ConfigureAwait(false);
        if (result.Delivered)
        {
            return new FeedbackOutcome(
                result.Duplicate ? FeedbackStatus.Duplicate : FeedbackStatus.Created,
                report.Fingerprint,
                IssueUrl: result.IssueUrl,
                Hint: result.Duplicate ? "An identical report already exists; it was not duplicated." : null,
                Transport: result.Transport);
        }

        return _outbox.Enqueue(report, result.Error)
            ? new FeedbackOutcome(
                FeedbackStatus.Queued,
                report.Fingerprint,
                Reason: "delivery_failed",
                Error: result.Error,
                Transport: "outbox")
            : new FeedbackOutcome(
                FeedbackStatus.Failed,
                report.Fingerprint,
                Reason: "outbox_unwritable",
                Error: result.Error,
                Transport: "outbox");
    }

    /// <summary>
    /// Moves reports parked in <c>failed/</c> back into the queue. A moved intake is detected automatically because the
    /// parked record remembers its endpoint; a host that was merely down keeps the same URL and needs <paramref name="force"/>.
    /// </summary>
    public int RequeueFailed(bool force) => _outbox.RequeueFailed(_options.Endpoint, force);

    /// <summary>
    /// Retries queued reports in the background; returns how many reports were delivered so the log line (stderr)
    /// stays informative without being chatty.
    /// </summary>
    public async Task<int> FlushAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled || _options.Mode == FeedbackMode.Outbox || !_options.CanDeliver)
        {
            return 0;
        }

        var delivered = 0;
        foreach (var (path, pending) in _outbox.ReadAll())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (_deliveredFiles.ContainsKey(path))
            {
                // The lock may have been a transient backup/AV scan: retry the delete and forget the entry once it lands.
                if (_outbox.Remove(path))
                {
                    _deliveredFiles.TryRemove(path, out _);
                }

                continue;
            }

            if (pending.Exhausted(FeedbackOutbox.MaxAttempts))
            {
                // Parking failed earlier: keep trying the move, but never send (or charge the limiter) again.
                _outbox.Park(path, pending);
                continue;
            }

            if (!_limiter.TryAcquire())
            {
                break;
            }

            var result = await _sender.SendAsync(pending.Report, cancellationToken).ConfigureAwait(false);
            if (result.Delivered)
            {
                if (!_outbox.Remove(path))
                {
                    _deliveredFiles.TryAdd(path, 0);
                }

                delivered++;
                continue;
            }

            _outbox.RecordFailure(path, pending, result.Error ?? "delivery_failed");
        }

        return delivered;
    }
}

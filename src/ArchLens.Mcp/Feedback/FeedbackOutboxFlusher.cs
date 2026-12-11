using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ArchLens.Mcp.Feedback;

/// <summary>
/// Retries reports left in the outbox by an earlier submit (offline, dead intake, rate limit). The first attempt runs
/// shortly after start so short MCP sessions still deliver, then a periodic pass keeps long sessions honest — otherwise
/// a report queued at minute five of a session would wait for the next restart, which may be days away.
/// </summary>
public sealed class FeedbackOutboxFlusher : BackgroundService
{
    /// <summary>Grace period before the first attempt: the server must be able to answer tools before it spends time on I/O.</summary>
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(3);

    private readonly FeedbackService _feedback;
    private readonly ILogger<FeedbackOutboxFlusher> _logger;
    private readonly FeedbackOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public FeedbackOutboxFlusher(FeedbackService feedback, ILogger<FeedbackOutboxFlusher> logger, FeedbackOptions options)
        : this(feedback, logger, options, static (delay, token) => Task.Delay(delay, token))
    {
    }

    internal FeedbackOutboxFlusher(
        FeedbackService feedback,
        ILogger<FeedbackOutboxFlusher> logger,
        FeedbackOptions options,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _feedback = feedback;
        _logger = logger;
        _options = options;
        _delay = delay;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _delay(InitialDelay, stoppingToken).ConfigureAwait(false);

            // Revival belongs to the start only: a report the intake keeps rejecting must not burn its attempts every cycle.
            await RunCycleAsync(requeueFailed: true, stoppingToken).ConfigureAwait(false);

            var interval = _options.FlushInterval;
            while (!stoppingToken.IsCancellationRequested && interval > TimeSpan.Zero)
            {
                await _delay(interval, stoppingToken).ConfigureAwait(false);
                await RunCycleAsync(requeueFailed: false, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Server shut down; whatever is left stays in the outbox for the next start.
        }
    }

    private async Task RunCycleAsync(bool requeueFailed, CancellationToken stoppingToken)
    {
        try
        {
            if (requeueFailed && _feedback.IsEnabled)
            {
                var requeued = _feedback.RequeueFailed(_options.RequeueFailedOnStart);
                if (requeued > 0)
                {
                    // Stderr is gated to Warning by the host, so an Information line would never reach the operator.
                    _logger.LogWarning("Re-queued {Count} parked ArchLens feedback report(s).", requeued);
                }
            }

            var delivered = await _feedback.FlushAsync(stoppingToken).ConfigureAwait(false);
            if (delivered > 0)
            {
                _logger.LogWarning("Delivered {Count} queued ArchLens feedback report(s).", delivered);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A broken cycle must not kill the periodic loop: the next tick retries the same files.
            _logger.LogWarning(ex, "Could not flush queued ArchLens feedback.");
        }
    }
}

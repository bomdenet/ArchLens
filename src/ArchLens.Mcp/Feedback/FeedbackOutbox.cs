using System.Globalization;
using System.Text.Json;

namespace ArchLens.Mcp.Feedback;

/// <summary>
/// Report waiting for delivery, plus the retry bookkeeping needed to give up eventually. <paramref name="Endpoint"/>
/// records where the last attempt went, so a parked report can be revived when the intake moves elsewhere.
/// </summary>
public sealed record PendingFeedback(FeedbackReport Report, int Attempts, string? LastError, string? Endpoint = null)
{
    public bool Exhausted(int maxAttempts) => Attempts >= maxAttempts;
}

/// <summary>
/// Durable local queue for reports that could not be delivered. One file per report keeps the format debuggable and
/// makes deduplication trivial; a corrupt file is skipped rather than breaking the tool.
/// </summary>
public sealed class FeedbackOutbox(FeedbackOptions options)
{
    public const int MaxAttempts = 5;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly FeedbackOptions _options = options;
    private readonly object _gate = new();

    public string DirectoryPath => _options.OutboxDirectory;

    /// <summary>Adds a report unless an identical fingerprint is already pending. Returns false when deduplicated or unwritable.</summary>
    public bool Enqueue(FeedbackReport report, string? lastError = null)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(DirectoryPath);
                if (FindByFingerprint(report.Fingerprint) is not null)
                {
                    return false;
                }

                var fileName = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{report.CreatedAtUtc:yyyyMMddTHHmmssfff}-{report.Fingerprint}.json");
                return Write(Path.Combine(DirectoryPath, fileName), new PendingFeedback(report, 0, lastError, _options.Endpoint));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    public bool Contains(string fingerprint)
    {
        lock (_gate)
        {
            return FindByFingerprint(fingerprint) is not null;
        }
    }

    /// <summary>Reads every pending report, skipping unreadable files instead of failing the whole flush.</summary>
    public IReadOnlyList<(string Path, PendingFeedback Pending)> ReadAll()
    {
        lock (_gate)
        {
            if (!Directory.Exists(DirectoryPath))
            {
                return [];
            }

            var items = new List<(string, PendingFeedback)>();
            try
            {
                foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.json"))
                {
                    if (TryRead(path) is { } pending)
                    {
                        items.Add((path, pending));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return items;
            }

            return items;
        }
    }

    /// <summary>Records a failed attempt; an exhausted report is moved aside so it stops consuming rate limit slots.</summary>
    public void RecordFailure(string path, PendingFeedback pending, string error)
    {
        lock (_gate)
        {
            var updated = pending with { Attempts = pending.Attempts + 1, LastError = error, Endpoint = _options.Endpoint };
            if (!Write(path, updated))
            {
                // The counter could not be persisted (locked file); keep the report queued and try again next cycle.
                return;
            }

            if (updated.Exhausted(MaxAttempts))
            {
                MoveToFailed(path, updated);
            }
        }
    }

    /// <summary>
    /// Parks a report whose attempts are used up but whose file resisted an earlier move. The flusher calls this instead
    /// of sending, so an unwritable <c>failed/</c> directory cannot turn a rejected report into an endless retry loop.
    /// </summary>
    internal void Park(string path, PendingFeedback pending)
    {
        lock (_gate)
        {
            MoveToFailed(path, pending);
        }
    }

    /// <summary>
    /// Revives parked reports: every report whose last attempt went to a different intake, plus all of them when
    /// <paramref name="force"/> is set (a host that was merely down keeps the same URL, so only the flag catches it).
    /// Attempt counters restart, otherwise the first failure would park them again immediately.
    /// </summary>
    public int RequeueFailed(string? currentEndpoint, bool force)
    {
        lock (_gate)
        {
            var failedDirectory = Path.Combine(DirectoryPath, "failed");
            if (!Directory.Exists(failedDirectory))
            {
                return 0;
            }

            var normalized = NormalizeEndpoint(currentEndpoint);
            var requeued = 0;
            try
            {
                foreach (var path in Directory.EnumerateFiles(failedDirectory, "*.json"))
                {
                    if (TryRead(path) is not { } pending)
                    {
                        continue;
                    }

                    if (!force && string.Equals(NormalizeEndpoint(pending.Endpoint), normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var target = Path.Combine(DirectoryPath, Path.GetFileName(path));
                    if (Write(target, pending with { Attempts = 0, LastError = null, Endpoint = currentEndpoint }))
                    {
                        TryDelete(path);
                        requeued++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable entries stay parked; the next start retries the same scan.
            }

            return requeued;
        }
    }

    public bool Remove(string path)
    {
        lock (_gate)
        {
            return TryDelete(path);
        }
    }

    private string? FindByFingerprint(string fingerprint)
    {
        if (!Directory.Exists(DirectoryPath))
        {
            return null;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, $"*-{fingerprint}.json"))
            {
                return path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private PendingFeedback? TryRead(string path)
    {
        try
        {
            var pending = JsonSerializer.Deserialize<PendingFeedback>(File.ReadAllText(path), JsonOptions);
            return pending?.Report is null || string.IsNullOrWhiteSpace(pending.Report.Fingerprint)
                ? null
                : pending;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool Write(string path, PendingFeedback pending)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(pending, JsonOptions));
            File.Move(tempPath, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tempPath);
            // Feedback must never break analysis; the caller reports the queue state, not an I/O stack trace.
            return false;
        }
    }

    /// <summary>
    /// Parks an exhausted report in <c>failed/</c> together with its final bookkeeping. A failed write leaves the file
    /// in the queue instead of deleting it, so an unwritable subdirectory never destroys a report.
    /// </summary>
    private void MoveToFailed(string path, PendingFeedback pending)
    {
        var failedDir = Path.Combine(DirectoryPath, "failed");
        try
        {
            Directory.CreateDirectory(failedDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        if (Write(Path.Combine(failedDir, Path.GetFileName(path)), pending))
        {
            TryDelete(path);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Trailing slashes are cosmetic: <c>…/feedback/</c> and <c>…/feedback</c> name the same intake.</summary>
    private static string? NormalizeEndpoint(string? endpoint) =>
        string.IsNullOrWhiteSpace(endpoint) ? null : endpoint.Trim().TrimEnd('/');
}

/// <summary>
/// Sliding one-hour window stored next to the outbox so the limit survives server restarts. Without it a looping
/// agent could open dozens of issues from one machine before a human notices.
/// </summary>
internal sealed class FeedbackRateLimiter(string filePath, int maxPerHour, TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _filePath = filePath;
    private readonly int _maxPerHour = maxPerHour;
    private readonly TimeProvider _time = timeProvider;
    private readonly object _gate = new();

    public bool TryAcquire()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var windowStart = now.AddHours(-1);
            var recent = Load().Where(stamp => stamp > windowStart).ToList();
            if (recent.Count >= _maxPerHour)
            {
                return false;
            }

            recent.Add(now);
            Save(recent);
            return true;
        }
    }

    private List<DateTimeOffset> Load()
    {
        try
        {
            return File.Exists(_filePath)
                ? JsonSerializer.Deserialize<List<DateTimeOffset>>(File.ReadAllText(_filePath), JsonOptions) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void Save(List<DateTimeOffset> stamps)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(stamps, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unwritable limiter degrades to "no limit" instead of blocking feedback.
        }
    }
}

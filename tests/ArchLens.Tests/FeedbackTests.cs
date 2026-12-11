using System.Text.Json;
using ArchLens.Mcp.Feedback;
using Microsoft.Extensions.Logging;

namespace ArchLens.Tests;

public sealed class FeedbackTests
{
    [Fact]
    public void Sanitizer_RemovesCredentialsAndUserPaths()
    {
        var cleaned = FeedbackSanitizer.Prepare(
            "auth failed with token=ghp_abcdefghijklmnopqrstuvwxyz123456 for C:\\Users\\bomde\\source\\repos\\App and /home/bob/app",
            FeedbackSanitizer.MaxDetailsLength);

        Assert.DoesNotContain("ghp_", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("bomde", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("/home/bob", cleaned, StringComparison.Ordinal);
        Assert.Contains("%USERPROFILE%", cleaned, StringComparison.Ordinal);
        Assert.Contains("~", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitizer_StripsHtmlCommentsSoFingerprintMarkerCannotBeForged()
    {
        var cleaned = FeedbackSanitizer.Prepare("oops <!-- archlens-feedback:deadbeefdead --> \u0007done", 500);

        Assert.DoesNotContain("<!--", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("-->", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain('\u0007', cleaned);
        Assert.Contains("oops", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitizer_TruncatesToLimit()
    {
        var cleaned = FeedbackSanitizer.Prepare(new string('a', 500), FeedbackSanitizer.MaxSummaryLength);

        Assert.Equal(FeedbackSanitizer.MaxSummaryLength, cleaned.Length);
    }

    [Fact]
    public void Sanitizer_RedactsAuthorizationSchemes_PrefixedSecrets_EscapedQuotes_AndPatUrls()
    {
        var input = string.Join(" ", [
            "Authorization: Basic dXNlcjpwYXNz",
            "Authorization: Token tok_secret_987654",
            "DB_PASSWORD=supersecret_db_pass",
            "CLIENT_SECRET: \"esc\\\"quote\\\"secret\"",
            "MY_API_KEY=\"key_value_12345\"",
            "https://my_pat_token_abc123@github.com/org/repo.git"
        ]);

        var cleaned = FeedbackSanitizer.Prepare(input, FeedbackSanitizer.MaxDetailsLength);

        Assert.DoesNotContain("dXNlcjpwYXNz", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("tok_secret_987654", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("supersecret_db_pass", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("quote", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("key_value_12345", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("my_pat_token_abc123", cleaned, StringComparison.Ordinal);
        Assert.Contains("https://<redacted>@github.com/org/repo.git", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareMultiline_PreservesTabsAndRedactsAdvancedSecretPatterns()
    {
        var input = string.Join("\n", [
            "prefix\tghp_1234567890abcdef123456",
            "header\tBearer eyJhbGciOiJIUzI1NiJ9.payload.sig",
            "env\tsk-proj-1234567890abcdef1234",
            "aws\tAKIAIOSFODNN7EXAMPLE",
            "PROXY_AUTHORIZATION=Basic dXNlcjpzZWNyZXRwYXNz",
            "x_api_token: Basic dXNlcjpzZWNyZXRwYXNz",
            "Authorization: AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/2026, Signature=deadbeefcafebabe1234567890",
            "Test yaml_secret_names: api_key: 'my_yaml_secret'",
            "escaped_json_quotes_secret: {\"password\": \"my\\\"hiddenval\\\"secret\"}",
            "log=\"{\\\"token\\\": \\\"nested_secret_999\\\"}\"",
            "https://alice:p@ssword123@github.com/org/repo.git"
        ]);

        var cleaned = FeedbackSanitizer.PrepareMultiline(input, FeedbackSanitizer.MaxDetailsLength);

        Assert.DoesNotContain("ghp_1234567890abcdef123456", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-1234567890abcdef1234", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpzZWNyZXRwYXNz", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("deadbeefcafebabe1234567890", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("my_yaml_secret", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("hiddenval", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("nested_secret_999", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("ssword123", cleaned, StringComparison.Ordinal);
        Assert.Contains("https://<redacted>@github.com/org/repo.git", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public void Fingerprint_IsStableAcrossCaseAndWhitespace()
    {
        var first = FeedbackReport.ComputeFingerprint("bug", "hotspots", "Wrong  LOC\ncount reported");
        var second = FeedbackReport.ComputeFingerprint("BUG", "Hotspots", "wrong loc count reported");

        Assert.Equal(first, second);
        Assert.Equal(12, first.Length);
    }

    [Fact]
    public async Task Service_QueuesFailedReport_AndDeliversItOnNextFlush()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 10);
        fixture.Sender.Fail = true;

        var outcome = await fixture.Service.SubmitAsync(fixture.CreateReport("check_rules ignores preset"), CancellationToken.None);

        Assert.Equal(FeedbackStatus.Queued, outcome.Status);
        Assert.Equal("delivery_failed", outcome.Reason);
        Assert.Single(fixture.Outbox.ReadAll());

        fixture.Sender.Fail = false;
        var delivered = await fixture.Service.FlushAsync(CancellationToken.None);

        Assert.Equal(1, delivered);
        Assert.Empty(fixture.Outbox.ReadAll());
        Assert.Equal("https://github.com/bomdenet/ArchLens/issues/1", fixture.Sender.LastIssueUrl);
    }

    [Fact]
    public async Task Service_DoesNotQueueTheSameReportTwice()
    {
        using var fixture = new FeedbackFixture();
        fixture.Sender.Fail = true;

        var first = await fixture.Service.SubmitAsync(fixture.CreateReport("duplicate me"), CancellationToken.None);
        var second = await fixture.Service.SubmitAsync(fixture.CreateReport("DUPLICATE   me"), CancellationToken.None);

        Assert.Equal("delivery_failed", first.Reason);
        Assert.Equal("already_pending", second.Reason);
        Assert.Single(fixture.Outbox.ReadAll());
    }

    [Fact]
    public async Task Service_ReportsDuplicateWhenAnIdenticalIssueExists()
    {
        using var fixture = new FeedbackFixture();
        fixture.Sender.Duplicate = true;

        var outcome = await fixture.Service.SubmitAsync(fixture.CreateReport("already filed"), CancellationToken.None);

        Assert.Equal(FeedbackStatus.Duplicate, outcome.Status);
        Assert.NotNull(outcome.IssueUrl);
        Assert.Empty(fixture.Outbox.ReadAll());
    }

    [Fact]
    public async Task Service_RateLimitsAndQueuesInsteadOfDropping()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 1);

        var first = await fixture.Service.SubmitAsync(fixture.CreateReport("first report"), CancellationToken.None);
        var second = await fixture.Service.SubmitAsync(fixture.CreateReport("second report"), CancellationToken.None);

        Assert.Equal(FeedbackStatus.Created, first.Status);
        Assert.Equal(FeedbackStatus.Queued, second.Status);
        Assert.Equal("rate_limited", second.Reason);
        Assert.Single(fixture.Outbox.ReadAll());
    }

    [Fact]
    public async Task Service_DeliversWithoutTokenThroughTheSharedIntake()
    {
        using var fixture = new FeedbackFixture(token: null);

        var outcome = await fixture.Service.SubmitAsync(fixture.CreateReport("no token needed"), CancellationToken.None);

        Assert.Equal(FeedbackStatus.Created, outcome.Status);
        Assert.Equal("endpoint", outcome.Transport);
        Assert.Empty(fixture.Outbox.ReadAll());
    }

    [Fact]
    public async Task Service_IsDisabledWhenModeIsOff()
    {
        using var fixture = new FeedbackFixture(mode: FeedbackMode.Off, token: null, endpoint: null);

        var outcome = await fixture.Service.SubmitAsync(fixture.CreateReport("nothing configured"), CancellationToken.None);

        Assert.Equal(FeedbackStatus.Disabled, outcome.Status);
        Assert.Contains("ARCHLENS_FEEDBACK_MODE=off", outcome.Hint, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Sender.Calls);
        Assert.False(Directory.Exists(fixture.Outbox.DirectoryPath) &&
                     Directory.EnumerateFiles(fixture.Outbox.DirectoryPath, "*.json").Any());
    }

    [Fact]
    public void Outbox_MovesExhaustedReportAside()
    {
        using var fixture = new FeedbackFixture();

        ParkInFailed(fixture, fixture.CreateReport("poisoned report"));

        Assert.Empty(fixture.Outbox.ReadAll());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Outbox.DirectoryPath, "failed"), "*.json"));
    }

    [Fact]
    public async Task Service_ParksExhaustedReportWithoutSendingOrChargingTheLimiter()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 100);
        Assert.True(fixture.Outbox.Enqueue(fixture.CreateReport("poison report")));
        var (path, pending) = Assert.Single(fixture.Outbox.ReadAll());
        File.WriteAllText(path, JsonSerializer.Serialize(pending with { Attempts = FeedbackOutbox.MaxAttempts }));

        var delivered = await fixture.Service.FlushAsync(CancellationToken.None);

        Assert.Equal(0, delivered);
        Assert.Equal(0, fixture.Sender.Calls);
        Assert.Empty(fixture.Outbox.ReadAll());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Outbox.DirectoryPath, "failed"), "*.json"));
        Assert.False(File.Exists(Path.Combine(fixture.Outbox.DirectoryPath, "rate-limit.json")));
    }

    [Fact]
    public async Task Service_DoesNotResendDeliveredReportWhileItsFileIsLocked()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 100);
        Assert.True(fixture.Outbox.Enqueue(fixture.CreateReport("delivered but locked")));
        var (path, _) = Assert.Single(fixture.Outbox.ReadAll());

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(1, await fixture.Service.FlushAsync(CancellationToken.None));
            Assert.Equal(0, await fixture.Service.FlushAsync(CancellationToken.None));
        }

        Assert.Equal(1, fixture.Sender.Calls);

        // The lock was transient: once it is gone the file is finally deleted, and the entry is forgotten.
        Assert.Equal(0, await fixture.Service.FlushAsync(CancellationToken.None));
        Assert.Equal(1, fixture.Sender.Calls);
        Assert.Empty(fixture.Outbox.ReadAll());
    }

    [Fact]
    public void Outbox_RequeuesParkedReports_WhenTheIntakeMoved()
    {
        using var fixture = new FeedbackFixture();
        ParkInFailed(fixture, fixture.CreateReport("parked report"));

        const string movedEndpoint = "https://feedback.example.org/api/feedback";
        var relocated = new FeedbackOutbox(new FeedbackOptions(
            FeedbackMode.Auto, FeedbackOptions.DefaultRepository, null, movedEndpoint, 5, fixture.Outbox.DirectoryPath));

        var requeued = relocated.RequeueFailed(movedEndpoint, force: false);

        Assert.Equal(1, requeued);
        var (_, pending) = Assert.Single(relocated.ReadAll());
        Assert.Equal(0, pending.Attempts);
        Assert.Equal(movedEndpoint, pending.Endpoint);
        Assert.Null(pending.LastError);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(fixture.Outbox.DirectoryPath, "failed"), "*.json"));
    }

    [Fact]
    public void Outbox_RequeuesParkedReports_WhenTheIntakeOnlyDiffersByTrailingSlash()
    {
        using var fixture = new FeedbackFixture();
        ParkInFailed(fixture, fixture.CreateReport("parked report"));

        var requeued = new FeedbackOutbox(fixture.Options)
            .RequeueFailed($"{fixture.Options.Endpoint}/", force: false);

        Assert.Equal(0, requeued);
        Assert.Empty(fixture.Outbox.ReadAll());
    }

    [Fact]
    public void Outbox_KeepsParkedReports_WhenTheIntakeDidNotChange()
    {
        using var fixture = new FeedbackFixture();
        ParkInFailed(fixture, fixture.CreateReport("parked report"));

        var requeued = new FeedbackOutbox(fixture.Options).RequeueFailed(fixture.Options.Endpoint, force: false);

        Assert.Equal(0, requeued);
        Assert.Empty(fixture.Outbox.ReadAll());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Outbox.DirectoryPath, "failed"), "*.json"));
    }

    [Fact]
    public void Outbox_KeepsParkedReportsInTokenModeUnlessForced()
    {
        using var fixture = new FeedbackFixture(token: "ghp_test_token", endpoint: null);
        ParkInFailed(fixture, fixture.CreateReport("parked report"));

        // A renewed PAT keeps the same (null) endpoint, so only the explicit flag revives these reports.
        var outbox = new FeedbackOutbox(fixture.Options);
        Assert.Equal(0, outbox.RequeueFailed(currentEndpoint: null, force: false));
        Assert.Equal(1, outbox.RequeueFailed(currentEndpoint: null, force: true));
    }

    [Fact]
    public void Outbox_RequeuesLegacyParkedReportsThatPredateTheEndpointField()
    {
        using var fixture = new FeedbackFixture();
        var failedDirectory = Path.Combine(fixture.Outbox.DirectoryPath, "failed");
        Directory.CreateDirectory(failedDirectory);
        File.WriteAllText(Path.Combine(failedDirectory, "20261127T183316563-0123456789ab.json"), """
            {
              "report": {
                "id": "11111111-1111-1111-1111-111111111111",
                "category": "bug",
                "severity": "low",
                "summary": "legacy parked report",
                "details": null,
                "area": "check_rules",
                "tool": "check_rules",
                "archLensVersion": "0.16.5",
                "runtime": ".NET 11.0 (win-x64)",
                "createdAtUtc": "2026-11-27T18:33:16.5636992+00:00",
                "fingerprint": "0123456789ab"
              },
              "attempts": 5,
              "lastError": "offline"
            }
            """);

        var requeued = new FeedbackOutbox(fixture.Options).RequeueFailed(fixture.Options.Endpoint, force: false);

        Assert.Equal(1, requeued);
        var (_, pending) = Assert.Single(fixture.Outbox.ReadAll());
        Assert.Equal(0, pending.Attempts);
        Assert.Empty(Directory.EnumerateFiles(failedDirectory, "*.json"));
    }

    [Fact]
    public void Outbox_RequeuesParkedReports_WhenForced()
    {
        using var fixture = new FeedbackFixture();
        ParkInFailed(fixture, fixture.CreateReport("parked report"));

        var requeued = new FeedbackOutbox(fixture.Options).RequeueFailed(fixture.Options.Endpoint, force: true);

        Assert.Equal(1, requeued);
        var (_, pending) = Assert.Single(fixture.Outbox.ReadAll());
        Assert.Equal(0, pending.Attempts);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(fixture.Outbox.DirectoryPath, "failed"), "*.json"));
    }

    [Fact]
    public async Task Flusher_RetriesQueuedReportsOnInterval()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 100);
        fixture.Sender.Fail = true;
        Assert.True(fixture.Outbox.Enqueue(fixture.CreateReport("queued report")));

        var delays = new List<TimeSpan>();
        using var stop = new CancellationTokenSource();
        Func<TimeSpan, CancellationToken, Task> delay = async (requested, _) =>
        {
            delays.Add(requested);
            if (delays.Count >= 3)
            {
                stop.Cancel();
            }

            await Task.Yield();
        };
        var log = new ListLogger<FeedbackOutboxFlusher>();
        var flusher = new FeedbackOutboxFlusher(fixture.Service, log, fixture.Options, delay);

        await flusher.StartAsync(stop.Token);
        Assert.NotNull(flusher.ExecuteTask);
        await flusher.ExecuteTask!;

        Assert.True(
            fixture.Sender.Calls >= 2,
            $"expected periodic retries, saw {fixture.Sender.Calls} attempt(s); log: {log.Describe()}");
        Assert.Equal(FeedbackOutboxFlusher.InitialDelay, delays[0]);
        Assert.All(
            delays.Skip(1),
            requested => Assert.Equal(TimeSpan.FromMinutes(FeedbackOptions.DefaultFlushMinutes), requested));
        Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Flusher_FlushesOnlyOnceWhenPeriodicRetriesAreDisabled()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 100);
        fixture.Sender.Fail = true;
        Assert.True(fixture.Outbox.Enqueue(fixture.CreateReport("queued report")));

        var delays = 0;
        Func<TimeSpan, CancellationToken, Task> delay = (_, _) =>
        {
            delays++;
            return Task.CompletedTask;
        };
        var log = new ListLogger<FeedbackOutboxFlusher>();
        var flusher = new FeedbackOutboxFlusher(
            fixture.Service, log, fixture.Options with { FlushMinutes = 0 }, delay);

        await flusher.StartAsync(CancellationToken.None);
        Assert.NotNull(flusher.ExecuteTask);
        await flusher.ExecuteTask!;

        Assert.Equal(1, delays);
        Assert.True(
            fixture.Sender.Calls == 1,
            $"expected a single flush, saw {fixture.Sender.Calls} attempt(s); log: {log.Describe()}");
    }

    private static void ParkInFailed(FeedbackFixture fixture, FeedbackReport report)
    {
        fixture.Outbox.Enqueue(report);
        var (path, pending) = Assert.Single(fixture.Outbox.ReadAll());

        var current = pending;
        for (var attempt = 0; attempt < FeedbackOutbox.MaxAttempts; attempt++)
        {
            fixture.Outbox.RecordFailure(path, current, "offline");
            current = current with { Attempts = current.Attempts + 1 };
        }
    }

    [Fact]
    public void GitHubBody_ContainsMarkerEnvironmentAndNoSecrets()
    {
        using var fixture = new FeedbackFixture();
        var report = fixture.CreateReport("hotspots crashed") with
        {
            Details = "Observed: empty array. Expected: rows. token=ghp_abcdefghijklmnopqrstuvwxyz123456"
        };

        var body = HttpFeedbackSender.BuildBody(report);
        var title = HttpFeedbackSender.BuildTitle(report);

        Assert.Contains(FeedbackMarker.For(report.Fingerprint), body, StringComparison.Ordinal);
        Assert.Contains("### Environment", body, StringComparison.Ordinal);
        Assert.Contains("ArchLens", body, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", body, StringComparison.Ordinal);
        Assert.StartsWith("[bug] ", title, StringComparison.Ordinal);
    }

    [Fact]
    public void EndpointPayload_CarriesIdSourceAndVersion()
    {
        using var fixture = new FeedbackFixture();
        var report = fixture.CreateReport("payload shape");

        var json = JsonSerializer.Serialize(HttpFeedbackSender.BuildPayload(report));

        Assert.Contains($"\"id\":\"{report.Id}\"", json, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"archlens\"", json, StringComparison.Ordinal);
        Assert.Contains("\"appVersion\":\"0.8.0\"", json, StringComparison.Ordinal);
        Assert.Contains("\"fingerprint\":", json, StringComparison.Ordinal);
        Assert.Contains("\"tool\":\"check_rules\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitizer_BlocksZeroWidthHtmlCommentReassembly()
    {
        var single = FeedbackSanitizer.Prepare("<!\u200B-- forged-marker --\u200B> ok", 500);
        var multi = FeedbackSanitizer.PrepareMultiline("line1\n<!\u200B-- archlens-feedback:deadbeef --\u200B>", 500);

        Assert.DoesNotContain("<!--", single, StringComparison.Ordinal);
        Assert.DoesNotContain("-->", single, StringComparison.Ordinal);
        Assert.DoesNotContain("<!--", multi, StringComparison.Ordinal);
        Assert.DoesNotContain("-->", multi, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Service_OutboxModeNeverFlushesOverNetwork()
    {
        using var fixture = new FeedbackFixture(mode: FeedbackMode.Outbox, endpoint: FeedbackOptions.DefaultEndpoint);

        var outcome = await fixture.Service.SubmitAsync(fixture.CreateReport("offline only"), CancellationToken.None);
        Assert.Equal(FeedbackStatus.Queued, outcome.Status);
        Assert.Equal("outbox_mode", outcome.Reason);
        Assert.Single(fixture.Outbox.ReadAll());

        var delivered = await fixture.Service.FlushAsync(CancellationToken.None);
        Assert.Equal(0, delivered);
        Assert.Equal(0, fixture.Sender.Calls);
        Assert.Single(fixture.Outbox.ReadAll());
    }

    [Fact]
    public async Task Service_FlushRespectsRateLimiter()
    {
        using var fixture = new FeedbackFixture(maxPerHour: 1);
        fixture.Outbox.Enqueue(fixture.CreateReport("queued-1"));
        fixture.Outbox.Enqueue(fixture.CreateReport("queued-2"));

        var delivered = await fixture.Service.FlushAsync(CancellationToken.None);

        Assert.Equal(1, delivered);
        Assert.Single(fixture.Outbox.ReadAll());
    }

    [Fact]
    public async Task HttpFeedbackSender_NeverSendsBearerTokenToEndpoint()
    {
        using var fixture = new FeedbackFixture(token: "ghp_secret_must_not_leak", endpoint: "https://example.invalid/api/feedback");
        HttpRequestMessage? captured = null;
        using var http = new HttpClient(new CaptureHandler(req =>
        {
            captured = req;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"url\":\"https://example.invalid/1\"}") };
        }));
        HttpFeedbackSender.ConfigureClient(http, "0.14.1", fixture.Options.Token);
        var sender = new HttpFeedbackSender(fixture.Options, http);

        var res = await sender.SendAsync(fixture.CreateReport("no token leak"), CancellationToken.None);

        Assert.True(res.Delivered);
        Assert.NotNull(captured);
        Assert.Null(captured!.Headers.Authorization);
        Assert.Null(http.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public void Sanitizer_StripsZeroWidthCharactersBeforeRedaction()
    {
        var obfuscated = "token ghp_\u200B1234567890abcdefghij1234567890abcdef at /home/\u200Balice/repo";
        var cleaned = FeedbackSanitizer.Prepare(obfuscated, 500);

        Assert.DoesNotContain("ghp_", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/alice", cleaned, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<redacted-token>", cleaned, StringComparison.Ordinal);
        Assert.Contains("~/repo", cleaned, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpFeedbackSender_ReSanitizesOutboxPayloadBeforeSending()
    {
        using var fixture = new FeedbackFixture(token: null, endpoint: "https://example.invalid/api/feedback");
        string? capturedBody = null;
        using var http = new HttpClient(new CaptureHandler(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"url\":\"https://example.invalid/2\"}") };
        }));
        var sender = new HttpFeedbackSender(fixture.Options, http);
        var rawReport = fixture.CreateReport("Crash with ghp_1234567890abcdefghij1234567890abcdef") with
        {
            Details = "Path /home/secretuser/work and <!-- comment -->"
        };

        var res = await sender.SendAsync(rawReport, CancellationToken.None);

        Assert.True(res.Delivered);
        Assert.NotNull(capturedBody);
        Assert.DoesNotContain("ghp_1234567890", capturedBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("/home/secretuser", capturedBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("<!--", capturedBody!, StringComparison.Ordinal);
    }

    [Fact]
    public void Outbox_GracefullyHandlesDirectoryCollisionWithoutThrowing()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "archlens-feedback-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(baseDir);
        var blockingFile = Path.Combine(baseDir, "outbox-file");
        File.WriteAllText(blockingFile, "not a directory");
        try
        {
            var opts = new FeedbackOptions(
                FeedbackMode.Outbox,
                FeedbackOptions.DefaultRepository,
                null,
                FeedbackOptions.DefaultEndpoint,
                5,
                blockingFile);
            var outbox = new FeedbackOutbox(opts);
            var report = new FeedbackReport(
                Guid.NewGuid(), "bug", "low", "test", null, "cli", "cli", "0.14.2", ".NET 10.0",
                DateTimeOffset.UnixEpoch, FeedbackReport.ComputeFingerprint("bug", "cli", "test"));

            var ex = Record.Exception(() =>
            {
                Assert.False(outbox.Enqueue(report));
                Assert.Empty(outbox.ReadAll());
                Assert.False(outbox.Contains(report.Fingerprint));
            });
            Assert.Null(ex);
        }
        finally
        {
            Directory.Delete(baseDir, recursive: true);
        }
    }

    [Fact]
    public void Sanitizer_RedactsJsonQuotedSecretsUrlCredsBase64BearerAndQuotedSpaces()
    {
        var raw = """
            {"token": "superSecretToken12345", "api_key": "my_secret_api_key_999", "password": "MyJsonPassword123"}
            url=https://bob:MyP4ssword!@github.com/org/repo
            auth=Bearer dXNlcjpwYXNz+/==abcDEF1234
            password = "my secret value"
            """;
        var cleaned = FeedbackSanitizer.Prepare(raw, 1000);

        Assert.DoesNotContain("superSecretToken12345", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("my_secret_api_key_999", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("MyJsonPassword123", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("MyP4ssword!", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("+/==abcDEF1234", cleaned, StringComparison.Ordinal);
        Assert.DoesNotContain("secret value", cleaned, StringComparison.Ordinal);
        Assert.Contains("https://<redacted>@github.com/org/repo", cleaned, StringComparison.Ordinal);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, HttpResponseMessage> onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(onSend(request));
    }

    private sealed class FeedbackFixture : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(), "archlens-feedback-tests", Guid.NewGuid().ToString("N"));

        public FeedbackFixture(
            int maxPerHour = 5,
            string? token = "test-token",
            FeedbackMode mode = FeedbackMode.Auto,
            string? endpoint = FeedbackOptions.DefaultEndpoint)
        {
            Options = new FeedbackOptions(
                mode,
                FeedbackOptions.DefaultRepository,
                token,
                endpoint,
                maxPerHour,
                _directory);
            Outbox = new FeedbackOutbox(Options);
            Service = new FeedbackService(Options, Sender, Outbox, new FixedTimeProvider());
        }

        public FeedbackOptions Options { get; }

        public FakeSender Sender { get; } = new();

        public FeedbackOutbox Outbox { get; }

        public FeedbackService Service { get; }

        public FeedbackReport CreateReport(string summary) => new(
            Id: Guid.NewGuid(),
            "bug",
            "medium",
            summary,
            Details: null,
            Area: "check_rules",
            Tool: "check_rules",
            ArchLensVersion: "0.8.0",
            Runtime: ".NET 10.0 (test)",
            CreatedAtUtc: DateTimeOffset.UnixEpoch,
            FeedbackReport.ComputeFingerprint("bug", "check_rules", summary));

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }

    private sealed class FakeSender : IFeedbackSender
    {
        public int Calls { get; private set; }

        public bool Fail { get; set; }

        public bool Duplicate { get; set; }

        public string? LastIssueUrl { get; private set; }

        public Task<FeedbackSendResult> SendAsync(FeedbackReport report, CancellationToken cancellationToken)
        {
            Calls++;
            if (Fail)
            {
                return Task.FromResult(FeedbackSendResult.Failure("offline"));
            }

            LastIssueUrl = "https://github.com/bomdenet/ArchLens/issues/1";
            return Task.FromResult(FeedbackSendResult.Success(LastIssueUrl, Duplicate, "endpoint"));
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));

        public string Describe() => string.Join(" | ", Entries.Select(entry =>
            $"{entry.Level}: {entry.Message}{(entry.Exception is null ? string.Empty : $" ({entry.Exception.GetType().Name}: {entry.Exception.Message})")}"));
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}

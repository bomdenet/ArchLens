# Feedback Delivery (`give_feedback`)

The `give_feedback` MCP tool lets an agent report a bug, a wrong or confusing result, a missing capability, or a performance problem in **ArchLens itself**. It must not be used to report issues in the analyzed codebase.

Reports are sanitized, deduplicated, rate-limited, queued locally when delivery fails, and retried in the background. Delivery never blocks an analysis run.

When `ARCHLENS_FEEDBACK_MODE=off`:

- `give_feedback` is removed from `tools/list`.
- A call to `give_feedback` is rejected as an unknown tool.
- Nothing is sent and nothing is queued.

## Environment Variables

| Variable | Default | Purpose |
| :--- | :--- | :--- |
| `ARCHLENS_FEEDBACK_TOKEN` | — | Fine-grained GitHub PAT with `issues: write` on the target repository; routes directly to GitHub Issues when `ARCHLENS_FEEDBACK_URL` is unset (never forwarded to third-party endpoints). |
| `ARCHLENS_FEEDBACK_REPO` | `bomdenet/ArchLens` | Target repository in `owner/name` form. |
| `ARCHLENS_FEEDBACK_URL` | `https://feedback.bomdenet.com/api/feedback` | HTTP intake endpoint; takes precedence over `ARCHLENS_FEEDBACK_TOKEN` when explicitly set, and never receives GitHub tokens. |
| `ARCHLENS_FEEDBACK_API` | `https://api.github.com` | API base override (GitHub Enterprise or a self-hosted mock). |
| `ARCHLENS_FEEDBACK_MODE` | `auto` | `auto` (deliver to the intake/GitHub), `outbox` (queue only, nothing leaves the machine even across restarts), `off` (hide and disable the tool). |
| `ARCHLENS_FEEDBACK_MAX_PER_HOUR` | `5` | Sliding one-hour delivery limit, clamped to `1`–`50`, persisted across restarts (applied to interactive submits and background flushes). |
| `ARCHLENS_FEEDBACK_FLUSH_MINUTES` | `15` | Cadence of the background retry pass, clamped to `0`–`1440`; `0` keeps only the single flush at server start. |
| `ARCHLENS_FEEDBACK_REQUEUE` | `off` | `1`/`true`/`yes`/`on`/`always` revives every report parked in `failed/` at the next start. Leave it unset once the backlog is delivered, otherwise the 5-attempt cap becomes “5 attempts per start”. |
| `ARCHLENS_FEEDBACK_OUTBOX` | `%LOCALAPPDATA%/ArchLens/feedback` | Queue of undelivered reports, one readable JSON file per report; exhausted reports move to `failed/`. |

`GITHUB_TOKEN` is intentionally not used as a feedback credential.

## Delivery Behavior

- **Sanitization at two points** (tool input and issue body): tokens, keys, `Authorization` headers, and `C:\Users\<name>` / `/home/<name>` paths are replaced with placeholders; HTML comments are stripped so the dedupe marker cannot be forged; lengths are capped. This is a guard against mistakes, not a DLP system — issue bodies are public.
- **Deduplication** by `category + area + summary` fingerprint: an existing `agent-feedback` issue with the same marker returns `duplicate` instead of a second issue, and an identical queued report is not queued twice.
- **Labels:** issues are created with the `agent-feedback` label; a repository that lacks the label gets an unlabeled issue instead of a failed request.
- **Never blocks analysis:** transport failures return `queued` with the error and keep the report on disk. The background flusher retries at start and then every `ARCHLENS_FEEDBACK_FLUSH_MINUTES` (15 by default; `0` disables the periodic pass).
- **Nothing is parked forever:** after 5 failed attempts a report moves to `failed/` and stops consuming rate-limit slots. It is revived automatically when the report was last attempted against a different `ARCHLENS_FEEDBACK_URL` than the current one (trailing slashes ignored), and on demand with `ARCHLENS_FEEDBACK_REQUEUE=1`. In GitHub-PAT mode every report records a `null` endpoint, so a rotated token or a different `ARCHLENS_FEEDBACK_REPO` also needs the flag.
- **Revival resets the attempt counter.** A report the intake keeps rejecting (for example, because `failed/` is unwritable) is retried for the directory move, never for delivery.

## Proxy Contract (`ARCHLENS_FEEDBACK_URL`)

A proxy lets distributed users report feedback without holding a repository PAT. ArchLens sends one JSON `POST` and accepts any `2xx`; a URL field (`issueUrl`, `issue_url`, `html_url`, or `url`) is echoed back when present. A proxy can return `duplicate: true` or `deduplicated: true` to mark an already-known report; ArchLens treats either as delivered.

```json
{
  "id": "a5b92016-94ce-479e-8d29-c697d265aa5b",
  "source": "archlens",
  "category": "bug",
  "severity": "medium",
  "summary": "hotspots ignores the filter argument",
  "details": "Observed: 15 rows. Expected: only rows matching the glob.",
  "area": "hotspots",
  "tool": "hotspots",
  "fingerprint": "9d07abd8f6e3",
  "appVersion": "0.16.7",
  "runtime": ".NET 11.0.0 (win-x64)",
  "createdAtUtc": "2026-11-25T16:49:14.0000000+00:00"
}
```

`id` is generated once per report and reused by every retry, so an intake can store a resent report instead of duplicating it. `source` lets one service serve several tools; `appVersion` matches the field name used by other clients.

The shared intake at `https://feedback.bomdenet.com/api/feedback` implements the same contract, so pointing `ARCHLENS_FEEDBACK_URL` there is enough — no repository token is needed on the user's machine.

The proxy should apply its own spam controls (per-IP rate limit, proof-of-work, or moderation) because it becomes an unauthenticated issue-creation path into the repository.

## See Also

- [MCP tools](mcp-tools.md#give_feedback)
- [Plugin security](plugins.md#security-and-trust-model)

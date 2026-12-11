# ArchLens MCP Tools Specification

Tools follow a **coarse-grained + token-efficient** design: a focused set of 14 tools without redundant `archlens_` prefixes (MCP clients namespace tools by server name), compact JSON omitting `null` fields, relative `file:line` locations, and built-in pagination/size caps.

> **Plugin Security:** Repository-local plugins in `.archlens/plugins/*.dll` are disabled by default and loaded only when explicitly opted in at host startup (`archlens-mcp --allow-plugins` or `ARCHLENS_ALLOW_PLUGINS=1`). See [docs/plugins.md](plugins.md).

---

## Tool Catalog

| Tool | Purpose | Key Parameters |
| :--- | :--- | :--- |
| `overview` | Single-call solution map: projects, references, top namespaces, actionable + raw/suppressed cycle counts, MSBuild load status | `path`, `refresh?`, `includeTests?`, `includeMethods?`, `summaryOnly?`, `includePackages?`, `includeFullDiagnostics?`, `topNamespacesLimit?`, `targetFramework?`, `backend?` |
| `suggest_config` | Inspect solution topology and infer a ready-to-use `.archlens.yaml` (`rootNamespace`, `recommendedPreset` among `clean-architecture\|vertical-slice\|modular-monolith\|ddd\|library\|minimal`, concrete `layers`, vendored `excludePatterns`, and calibrated P95 thresholds) | `path`, `refresh?`, `includeTests?`, `targetFramework?`, `backend?` |
| `dependency_graph` | Dependency graph and detected cycles (scoped to `filter`, aligned with default namespace cycle suppression; includes method-level call graph) | `path`, `scope` (`project\|namespace\|type\|method`), `filter?`, `maxNodes?`, `maxEdges?`, `includeCycles?`, `maxCycles?`, `includeSuppressedCycles?`, `format?`, `includeTests?`, `refresh?`, `targetFramework?`, `backend?` |
| `hotspots` | Top-N hotspots by selected metric (including composite `god_class` with `godClassScore`, peak/total Cyclomatic & Cognitive Complexity with `peakComplexityMethodName`/`peakCognitiveMethodName`, LCOM4, and custom plugin metrics; `fields` also accepts loaded custom metric names) | `path`, `sortBy` (`complexity\|total_complexity\|god_class\|cognitive\|total_cognitive\|lcom4\|coupling\|afferent\|instability\|distance\|lines\|ctor\|<custom>`), `scope` (`type\|namespace\|method`), `filter?`, `topN?`, `offset?`, `fields?`, `summaryOnly?`, `includeTests?`, `refresh?`, `targetFramework?`, `backend?` |
| `check_rules` | Evaluate `.archlens.yaml`, built-in presets (`clean-architecture`, `vertical-slice`, `modular-monolith`, `ddd`, `library`, `minimal`, including comma-separated lists), and enabled plugins (optionally with Roslyn analyzer diagnostics); returns `snapshotId`/`capturedAt`/`evaluatedRules`, reports `suppressedCycles`, flags 0-match `rootNamespace` as `ARCHLENS-CONFIG-001`, suggests a matching preset/layers when boundary rules match 0 symbols, and skips degraded projects by default | `path`, `rulesPath?`, `preset?`, `rootNamespace?`, `maxViolations?`, `offset?`, `summaryOnly?`, `includeDegraded?`, `refresh?`, `includeTests?`, `includeMethods?`, `includeAnalyzers?`, `analyzerCategories?`, `elevateToWarning?`, `targetFramework?`, `backend?` |
| `query` | Execute read-only SQL (`SELECT`/`WITH`) over an in-memory SQLite projection (`nodes`, `edges`, `metrics`, `projects`, `di_registrations`, `analyzer_diagnostics`, `custom_metrics`, `schema_info`) with `sqlite3_set_authorizer`, `loadStatus`, column hints, 500-row ceiling, and `includeSchema: true` | `path?`, `sql?`, `includeSchema?`, `maxRows?` (default `100`, capped at `500`), `includeMethods?`, `includeTests?`, `includeAnalyzers?`, `refresh?`, `targetFramework?`, `backend?` |
| `export_diagram` | Export the dependency graph to Mermaid, Graphviz DOT, or Structurizr DSL with cycle highlighting and truncation/empty-filter comments | `path`, `format` (`mermaid\|dot\|structurizr`), `scope`, `filter?`, `maxNodes?`, `includeTests?`, `refresh?`, `targetFramework?`, `backend?` |
| `dead_code` | Detect potentially dead types/methods via reachability BFS with `auto\|app\|lib\|strict` profiles, automatic test-reference scanning separating `testOnlyCount`/`testOnlyCandidates` from genuinely unreferenced symbols (`includeTestOnly`), Blazor/XAML/ASP.NET/EF Core/DI detectors, test-support exclusion, and `.archlens.yaml` `acknowledge:` support | `path`, `scope` (`type\|method`), `profile?`, `treatPublicApiAsEntryPoint?`, `includeTestOnly?`, `filter?`, `maxItems?`, `offset?`, `summaryOnly?`, `rulesPath?`, `includeTests?`, `refresh?`, `targetFramework?`, `backend?` |
| `di_analysis` | Analyze `IServiceCollection` registrations: compact lifetime/project summary, filters, captive dependencies, and single-implementation interfaces distinguishing cross-project DIP ports (`isCrossProject`) from same-project wrappers (`sameProjectOnly`; `includeRegistrations` defaults to `false`) | `path`, `includeRegistrations?`, `summaryOnly?`, `lifetime?`, `project?`, `serviceType?`, `onlyCaptive?`, `onlyUnregistered?`, `sameProjectOnly?`, `offset?`, `limit?`, `includeTests?`, `refresh?`, `targetFramework?` |
| `analyzers` | Run Roslyn Analyzers (`NetAnalyzers`/`Roslynator`) with cached single-pass raw diagnostics, default `profile="architectural"` curated architectural/correctness rules (`architectural\|project\|all`), grouped `ruleSummary`/`byCategory`/`byProject`, `maxPerRule`, `excludeRules`, severity filtering, and glob filtering | `path`, `profile?`, `categories?`, `minSeverity?`, `elevateToWarning?`, `maxPerRule?`, `excludeRules?`, `filter?`, `maxItems?`, `offset?`, `summaryOnly?`, `includeDegraded?`, `includeTests?`, `refresh?`, `targetFramework?` |
| `inspect_symbol` | Inspect a single type or method: metrics (CC, Cognitive, LCOM4, coupling, custom metrics), `topMethods` summary and `lcom4Clusters` (when `LCOM4 >= 2` on a type), outgoing dependencies, incoming dependents (independently paginated via `offset` and `incomingOffset`), and source location | `path`, `symbol`, `fields?`, `maxEdges?`, `offset?`, `incomingOffset?`, `refresh?`, `includeTests?`, `includeMethods?`, `targetFramework?`, `backend?` |
| `impact` | Transitive blast radius for a type or method (excludes DI registrations and tests by default). Auto-summarizes when fan-in > 20 unless `summaryOnly: false` or `maxItems` is explicitly passed, always surfacing `topDirectDependents` in summary mode | `path`, `symbol`, `maxDepth?`, `maxItems?`, `offset?`, `summaryOnly?`, `excludeRegistrations?`, `includeTests?`, `strict?`, `fields?`, `refresh?`, `includeMethods?`, `targetFramework?`, `backend?` |
| `diff` | Compare current workspace against an ephemeral git worktree (`gitRef`), explicit `.archlens-baseline.json` (`baselineFile`), session baseline, or persisted SQLite baseline; returns `baselineSource`, `totalComplexityDelta`, `totalCognitiveDelta`, and `deadCodeCountDelta` (refuses degraded workspaces/baselines unless `includeDegraded: true`) | `path`, `gitRef?`, `rulesPath?`, `preset?`, `rootNamespace?`, `resetBaseline?`, `baselineFile?`, `saveBaseline?`, `maxViolations?`, `offset?`, `summaryOnly?`, `includeDegraded?`, `includeTests?`, `includeMethods?`, `targetFramework?`, `backend?` |
| `give_feedback` | Report a bug, wrong/confusing result, missing capability, or performance problem in **ArchLens itself**; sanitizes credentials and user paths, deduplicates by fingerprint, queues offline and retries in the background (at start and every 15 minutes) | `category`, `severity`, `summary`, `details?`, `area?`, `tool?` |

`check_rules` returns `acknowledgedViolationCount` for accepted metric findings. Full responses page `acknowledgedViolations` using `offset` and `maxViolations`, with `acknowledgedViolationsNextOffset` when more entries are available.

`impact` on a top-level type attributes nested-type dependencies to their outermost containing types. Query a nested type by name to inspect its own dependents.

`diff` evaluates both graphs with the current rules. `baselineRulesDiffer` indicates changed YAML, preset selection, or root namespace when the baseline captured those settings. Cycle deltas follow the configured `no_cycles` scopes and filters. With no cycle rule configured, they track actionable namespace cycles.

---

## Feedback Delivery (`give_feedback`)

Delivery goes to the **shared bomdenet intake** by default, so no token is needed on the user's machine. Set
`ARCHLENS_FEEDBACK_MODE=off` to disable reporting completely, set `ARCHLENS_FEEDBACK_TOKEN` to file GitHub issues directly, or point `ARCHLENS_FEEDBACK_URL` at your own endpoint.

| Variable | Default | Purpose |
| :--- | :--- | :--- |
| `ARCHLENS_FEEDBACK_TOKEN` | — | Fine-grained GitHub PAT with `issues: write` on the target repository; routes directly to GitHub Issues when `ARCHLENS_FEEDBACK_URL` is unset (never forwarded to third-party endpoints) |
| `ARCHLENS_FEEDBACK_REPO` | `bomdenet/ArchLens` | Target repository in `owner/name` form |
| `ARCHLENS_FEEDBACK_URL` | `https://feedback.bomdenet.com/api/feedback` | HTTP intake endpoint; takes precedence over `ARCHLENS_FEEDBACK_TOKEN` when explicitly set, and never receives GitHub tokens |
| `ARCHLENS_FEEDBACK_API` | `https://api.github.com` | API base override (GitHub Enterprise or a self-hosted mock) |
| `ARCHLENS_FEEDBACK_MODE` | `auto` | `auto` (deliver to the intake/GitHub), `outbox` (queue only, nothing leaves the machine even across restarts), `off` (disable the tool) |
| `ARCHLENS_FEEDBACK_MAX_PER_HOUR` | `5` | Sliding one-hour delivery limit, persisted across restarts (applied to both interactive submits and background flushes) |
| `ARCHLENS_FEEDBACK_FLUSH_MINUTES` | `15` | Cadence of the background retry pass, clamped to `0`–`1440`; `0` keeps only the single flush at server start |
| `ARCHLENS_FEEDBACK_REQUEUE` | `off` | `1`/`true`/`yes`/`on`/`always` revives every report parked in `failed/` at the next start (needed when the intake URL did not change and the host was just down). Leave it unset once the backlog is delivered, otherwise the 5-attempt cap becomes "5 attempts per start" |
| `ARCHLENS_FEEDBACK_OUTBOX` | `%LOCALAPPDATA%/ArchLens/feedback` | Queue of undelivered reports, one readable JSON file per report; exhausted reports move to `failed/` |

Behavior notes:

- **Sanitization at two points** (tool input and issue body): tokens, keys, `Authorization` headers and `C:\Users\<name>` / `/home/<name>` paths are replaced with placeholders, HTML comments are stripped so the dedupe marker cannot be forged, and lengths are capped. This is a guard against mistakes, not a DLP system — issue bodies are public.
- **Deduplication** by `category + area + summary` fingerprint: an existing `agent-feedback` issue with the same marker returns `duplicate` instead of a second issue, and an identical queued report is not queued twice.
- **Labels:** issues are created with the `agent-feedback` label; a repository that lacks the label gets an unlabeled issue instead of a failed request.
- **Never blocks analysis:** transport failures return `queued` with the error and keep the report on disk. The background flusher retries at start and then every `ARCHLENS_FEEDBACK_FLUSH_MINUTES` (15 by default; `0` disables the periodic pass, which is what short-lived sessions want).
- **Nothing is parked forever:** after 5 failed attempts a report moves to `failed/` and stops consuming rate-limit slots. It is revived automatically when the report was last attempted against a different `ARCHLENS_FEEDBACK_URL` than the current one (a moved intake, trailing slashes ignored), and on demand with `ARCHLENS_FEEDBACK_REQUEUE=1` — a host that was merely down keeps the same URL, so only the flag catches that case. The automatic trigger compares endpoints only: in GitHub-PAT mode every report records a `null` endpoint, so a rotated token or a different `ARCHLENS_FEEDBACK_REPO` also needs the flag. Revival resets the attempt counter; a report the intake keeps rejecting (for example a permanently failing `failed/` directory) is retried for the directory move, never for delivery.

### Proxy contract (`ARCHLENS_FEEDBACK_URL`)

A proxy lets distributed users report feedback without holding a repository PAT. ArchLens sends one JSON `POST` and accepts any `2xx`; a URL field (`issueUrl`, `issue_url`, `html_url`, or `url`) is echoed back when present:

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
  "appVersion": "0.16.0",
  "runtime": ".NET 11.0.0 (win-x64)",
  "createdAtUtc": "2026-11-25T16:49:14.0000000+00:00"
}
```

`id` is generated once per report and reused by every retry, so an intake can store a resent report instead of duplicating it; `source` lets one service serve several tools; `appVersion` matches the field name of the other clients. The same contract is implemented by the shared intake at `https://feedback.bomdenet.com/api/feedback`, so pointing `ARCHLENS_FEEDBACK_URL` there is enough — no repository token on the user's machine.

The proxy should apply its own spam controls (per-IP rate limit, proof-of-work, or moderation) because it becomes an unauthenticated issue-creation path into the repository.

---

## MCP Prompts

Standardized workflows available via `prompts/list` and `prompts/get`:

| Prompt | Purpose | Arguments |
| :--- | :--- | :--- |
| `audit-architecture` | End-to-end architectural audit (overview, rules, analyzers, hotspots, DI, dead code, SQL) with a prioritized remediation plan | `path`, `style?` |
| `plan-layer-refactoring` | Step-by-step plan to break cycles or refactor a layer with baseline, blast radius, and `diff` acceptance criteria | `path`, `target` |
| `review-pr-architecture` | Architectural review of the current branch/PR against a baseline or git ref with APPROVE / REQUEST CHANGES verdict | `path`, `baselineFile?` |
| `investigate-dead-code` | Safe triage workflow for dead-code candidates, test-only symbols, and unreachable islands before deletion | `path`, `filter?` |

---

## MCP Resources

| URI | Purpose |
| :--- | :--- |
| `archlens://schema/sql` | Full table/column schema and example queries for `query` |
| `archlens://presets` | Catalog of built-in presets (`clean-architecture`, `vertical-slice`, `modular-monolith`, `ddd`, `library`, `minimal`) and `.archlens.yaml` templates |
| `archlens://rules/reference` | Reference of `.archlens.yaml` rule types, supported metrics, and plugin conventions |

---

## Recommended Agent Workflow

1. **Orient:** call `overview` (and `suggest_config` if no `.archlens.yaml` exists) — verify `loadStatus` has no fatal MSBuild load errors, review projects and cycle counts.
2. **Diagnose:** call `check_rules`, `analyzers` (defaults to `profile="architectural"`), `hotspots(sortBy: "god_class")`, `hotspots(sortBy: "cognitive")`, and `hotspots(sortBy: "lcom4")`.
3. **Plan Refactoring:** before editing a core type or interface, call `inspect_symbol` (for `topMethods` and `lcom4Clusters`) and `impact` to gauge blast radius.
4. **Verify (Feedback Loop):** after editing files, call `diff` (optionally with `gitRef: "HEAD"` or `"main"`) to confirm `cycleCountDelta <= 0`, `violationCountDelta <= 0`, and `newViolations` is empty.
5. **Report friction:** when a tool returns a wrong or confusing payload, silently drops a parameter, or errors out, call `give_feedback` with the exact call and the observed versus expected result. Reports go to the shared intake by default (no token needed); when `ARCHLENS_FEEDBACK_MODE=off` is set, the tool answers `disabled` and nothing is sent.

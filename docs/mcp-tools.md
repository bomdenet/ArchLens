# ArchLens MCP Tools

ArchLens exposes **14 coarse-grained MCP tools**. Tool names omit the redundant `archlens_` prefix because MCP clients namespace tools by server name. Responses are compact JSON with `null` fields omitted, relative `file:line` locations, pagination, and size caps.

During the MCP `initialize` handshake the server sends short `instructions` that position ArchLens for C#/.NET work: start with `overview`, use `impact`/`inspect_symbol` before refactors, verify with `check_rules`/`diff`, and treat `degraded`/`partial` results as incomplete. Tool descriptions are trigger-oriented for the same reason. For repositories without an agent instruction file, `archlens init . --agent` writes the matching workflow into `AGENTS.md`; see [docs/cli.md](cli.md#agent-bootstrap).

> When `ARCHLENS_FEEDBACK_MODE=off`, the `give_feedback` tool is hidden from `tools/list` and calls to it are rejected as an unknown tool, leaving 13 visible tools. See [docs/feedback.md](feedback.md).

> Repository plugins are disabled by default and loaded only when explicitly opted in at host startup (`archlens-mcp --allow-plugins`, `--plugins <dir>`, `ARCHLENS_PLUGINS_DIR`, or `ARCHLENS_ALLOW_PLUGINS=1`). The collectible `AssemblyLoadContext` is not a sandbox. See [docs/plugins.md](plugins.md#security-and-trust-model).

---

## Conventions

- **Path:** most tools accept a `.slnx`, `.sln`, `.csproj`, compiled `.dll`/`.exe`, or a directory. Tools that require source say so explicitly.
- **Pagination:** list-oriented tools accept `offset`; check-style tools also accept a maximum item count.
- **Compact output:** `summaryOnly: true` returns counts and top-level findings without the full list.
- **Caching:** `refresh: true` bypasses the in-memory and persistent graph cache and re-extracts the workspace.
- **Tests:** `includeTests: false` by default; test projects are excluded from the graph and test-only symbols are separated from dead-code candidates.
- **Methods:** method nodes are excluded by default. Pass `includeMethods: true` when inspecting, impacting, or querying methods.
- **Target framework:** `targetFramework` selects a TFM for multi-targeted projects.
- **Backend:** `backend: "auto" | "roslyn" | "il"`. IL is fast but approximate and does not support cognitive complexity, DI registrations, or Roslyn analyzers.

---

## Common Parameters

| Parameter | Type | Default | Notes |
| :--- | :--- | :--- | :--- |
| `path` | string | required for most tools | Target solution, project, assembly, or directory. `query` also accepts `path: null` for schema-only calls. |
| `refresh` | bool | `false` | Force re-extraction and refresh the persistent cache. |
| `includeTests` | bool | `false` | Include test and test-support projects. |
| `includeMethods` | bool | `false` | Include method nodes and method-level edges. |
| `targetFramework` | string | auto | TFM for multi-targeted projects. |
| `backend` | string | auto | `auto`, `roslyn`, or `il`. |
| `summaryOnly` | bool | `false` | Return a compact summary. |
| `offset` | int | `0` | Pagination offset where the tool returns a list. |
| `fields` | string | all | CSV output-field filter; accepted values are tool-specific. |
| `includeDegraded` | bool | `false` | Allow partially loaded workspaces where the tool would otherwise refuse. |
| `rulesPath` | string | discovered | Explicit `.archlens.yaml` path. |
| `preset` | string | none | Built-in preset ID or alias; comma-separated lists are accepted. |
| `rootNamespace` | string | inferred | Root namespace used by preset layer rules. |
| `includeAnalyzers` | bool | `false` | Populate Roslyn analyzer diagnostics where supported. Requires Roslyn. |

---

## Tool Catalog

| Tool | Purpose |
| :--- | :--- |
| [`overview`](#overview) | Start here: single-call solution map and workspace health. |
| [`suggest_config`](#suggest_config) | Infer a tailored `.archlens.yaml`. |
| [`dependency_graph`](#dependency_graph) | Dependency graph and cycles. |
| [`hotspots`](#hotspots) | Rank complexity, cohesion, coupling, and custom metrics. |
| [`check_rules`](#check_rules) | Evaluate YAML rules, presets, plugins, and optional analyzers. |
| [`query`](#query) | Read-only SQL over the graph projection. |
| [`export_diagram`](#export_diagram) | Mermaid, DOT, or Structurizr export. |
| [`dead_code`](#dead_code) | Reachability analysis with test-only split. |
| [`di_analysis`](#di_analysis) | DI registrations and captive dependencies. |
| [`analyzers`](#analyzers) | Curated Roslyn analyzer profiles. |
| [`inspect_symbol`](#inspect_symbol) | Inspect one type or method. |
| [`impact`](#impact) | Transitive blast radius. |
| [`diff`](#diff) | Compare against a baseline or git ref. |
| [`give_feedback`](#give_feedback) | Report ArchLens friction. |

---

## Tool Reference

### overview

Single-call solution map: projects, references, top namespaces, cycle counts, and MSBuild load status.

**Parameters:** `path`; `summaryOnly`; `includePackages`; `includeFullDiagnostics`; `topNamespacesLimit` (1–200, default `25`); `includeMethods`; plus common `refresh`, `includeTests`, `targetFramework`, `backend`.

**Returns:** project and type counts, project references, package references when requested, namespace cycle counts (actionable/raw/suppressed), top namespaces, and `loadStatus`.

`backend: "il"` is useful for a fast approximate overview of compiled output.

### suggest_config

Inspects solution topology (projects, namespace DAG, vendored code, P95 cognitive complexity) and returns a ready-to-run configuration.

**Parameters:** `path`; plus common `refresh`, `includeTests`, `targetFramework`, `backend`.

**Returns:** `rootNamespace`, `recommendedPreset`, concrete `layers`, `excludePatterns`, calibrated `thresholds`, generated `yaml`, `rationale`, and `loadStatus`.

### dependency_graph

Returns a dependency graph and detected cycles at project, namespace, type, or method scope.

**Parameters:** `path`; `scope` (`project|namespace|type|method`, default `namespace`); `filter`; `maxNodes` (1–200, default `50`); `maxEdges` (0–500; default derived from `maxNodes`); `includeCycles` (default `true` except `format: "names"`); `maxCycles` (0–100, default `20`); `includeSuppressedCycles`; `format` (`compact|full|names`, default `compact`); plus common `includeTests`, `refresh`, `targetFramework`, `backend`.

**Returns:** nodes and index edges by default, cycle paths, suppressed-cycle counts, truncation flags, and `loadStatus`. Namespace cycles use the same migration and parent-child suppression as `no_cycles`.

`filter` keeps edges where both endpoints match the filter. To inspect a single symbol's incident edges, use `inspect_symbol`.

### hotspots

Ranks top-N types, namespaces, or methods by a selected metric.

**Parameters:** `path`; `sortBy` (default `complexity`); `scope` (`type|namespace|method`, default `type`); `filter`; `topN` (1–100, default `15`); `offset`; `fields`; `summaryOnly`; plus common `includeTests`, `refresh`, `targetFramework`, `backend`.

**`sortBy` values:** `complexity`, `total_complexity`, `god_class`, `cognitive`, `total_cognitive`, `lcom4`, `coupling`, `afferent`, `instability`, `distance`, `lines`, `ctor`, or a loaded custom metric name.

- `god_class`, `lcom4`, and `ctor` require `scope: "type"`.
- `distance` requires `scope: "namespace"`.
- `fields` accepts: `all`, `name`, `nodeId`, `afferentCoupling`, `efferentCoupling`, `instability`, `abstractness`, `distanceFromMainSequence`, `cyclomaticComplexity`, `maxMethodComplexity`, `cognitiveComplexity`, `maxMethodCognitiveComplexity`, `lcom4`, `lineCount`, `constructorParameterCount`, `godClassScore`, `location`, `customMetrics`, `peakComplexityMethod`, `peakCognitiveMethod`.

Peak method attribution uses `peakComplexityMethod` and `peakCognitiveMethod` in hotspot JSON. `inspect_symbol` instead returns a projected `metrics` object with `maxMethodComplexity`, `totalCyclomaticComplexity`, `maxMethodCognitive`, and `totalCognitiveComplexity`; it does not include peak method names.

### check_rules

Evaluates `.archlens.yaml`, built-in presets, and enabled plugins. Optionally merges Roslyn analyzer diagnostics.

**Parameters:** `path`; `rulesPath`; `preset` (CSV); `rootNamespace`; `maxViolations` (1–200, default `50`); `offset`; `summaryOnly`; `refresh`; `includeTests`; `includeMethods`; `includeAnalyzers`; `analyzerCategories`; `elevateToWarning`; `includeDegraded`; `targetFramework`; `backend`.

**Returns:** `snapshotId`, `capturedAt`, `evaluatedRules`, violations, `suppressedCycles`, `acknowledgedViolationCount`, paginated `acknowledgedViolations` with `acknowledgedViolationsNextOffset`, `vacuousConfiguration`, `configurationError`, and `loadStatus`.

- `includeAnalyzers: true` requires a Roslyn source target.
- Degraded projects are skipped by default; pass `includeDegraded: true` to evaluate them.
- When any project is skipped, the response sets `partial: true` and lists **every** excluded project in `skippedDegradedProjects`, even a project that produced no violations. An empty violation list is not a clean pass when `partial` is set.
- A `rootNamespace` that matches zero types is reported as `ARCHLENS-CONFIG-001`.
- When boundary rules match zero symbols, the response suggests a preset/layers configuration.

### query

Executes read-only SQL (`SELECT`/`WITH`/`EXPLAIN`) over an in-memory SQLite projection.

**Parameters:** `path` (optional for schema-only calls); `sql` (optional when `includeSchema: true`); `includeSchema`; `maxRows` (default `100`, capped at `500`); `includeMethods`; `includeTests`; `includeAnalyzers`; `refresh`; `targetFramework`; `backend`.

**Tables:** `nodes`, `edges`, `metrics`, `projects`, `di_registrations`, `analyzer_diagnostics`, `custom_metrics`, `schema_info`.

**Notes:**

- Writes, PRAGMA, and multiple statements are rejected by SQL validation and the SQLite authorizer.
- `analyzer_diagnostics` is empty unless `includeAnalyzers: true`.
- Method nodes are excluded unless `includeMethods: true`.
- Use `includeSchema: true` or `SELECT * FROM schema_info` to inspect columns.
- With `path: null`, only `schema_info` queries or `includeSchema` calls are allowed.

### export_diagram

Exports the dependency graph as raw Mermaid, Graphviz DOT, or Structurizr DSL, with cycle highlighting.

**Parameters:** `path`; `format` (`mermaid|dot|structurizr`, default `mermaid`); `scope` (`project|namespace|type|method`, default `namespace`); `filter`; `maxNodes` (1–150, default `40`); plus common `includeTests`, `refresh`, `targetFramework`, `backend`.

The response is raw text, not JSON.

### dead_code

Finds potentially dead types or methods via reachability BFS.

**Parameters:** `path`; `scope` (`type|method`, default `type`); `profile` (`auto|app|lib|strict`, default `auto`); `treatPublicApiAsEntryPoint` (default `true`); `filter`; `maxItems` (1–200, default `50`); `offset`; `summaryOnly`; `rulesPath`; `includeTests`; `refresh`; `targetFramework`; `backend`; `includeTestOnly`.

**Returns:** `entryPointCount`, `unreferencedCount`, `testOnlyCount`, `testReferencesScanned`, `acknowledgedCount`, candidates, `testOnlyCandidates`, and `loadStatus`.

- When tests are not included, ArchLens scans test projects for references and separates **test-only** symbols from genuinely unreferenced candidates.
- `includeTestOnly: true` includes test-only symbols in the candidate list.
- Built-in detectors cover `Program.Main`, Blazor `@page`/layouts, WPF/XAML/Avalonia/MAUI, ASP.NET controllers and Minimal APIs, EF Core model/snapshot types, MediatR/MassTransit handlers, test frameworks, DI registrations, and public library APIs.
- `.archlens.yaml` acknowledgements are applied automatically.

### di_analysis

Analyzes `IServiceCollection` registrations: lifetimes, filters, captive dependencies, and single-implementation interfaces.

**Parameters:** `path`; `includeRegistrations` (default `false`); `summaryOnly`; `lifetime` (`singleton|scoped|transient`); `project`; `serviceType`; `onlyCaptive`; `onlyUnregistered`; `offset`; `limit` (1–200, default `25`); `includeTests`; `refresh`; `targetFramework`; `sameProjectOnly`.

**Returns:** lifetime/project summaries, captive dependency chains (`Singleton -> Scoped`, including via `Transient`), single-implementation interfaces with `isCrossProject` (DIP port vs same-project wrapper), and optional registrations.

Roslyn source targets only; DI registrations are not preserved in compiled binaries.

### analyzers

Runs Roslyn analyzer diagnostics referenced by the analyzed projects (for example `Microsoft.CodeAnalysis.NetAnalyzers` and Roslynator) with a cached single-pass raw diagnostic pass.

**Parameters:** `path`; `categories` (CSV); `minSeverity` (`info|warning|error`); `elevateToWarning`; `filter` (rule/file/project/type glob); `maxItems` (1–200, default `60`); `offset`; `summaryOnly`; `includeDegraded`; `includeTests`; `refresh`; `targetFramework`; `profile` (`architectural|project|all`, default `architectural`); `maxPerRule` (default `5` when no filter is set; unlimited when `filter` is set unless `maxPerRule` is supplied; `0` means unlimited); `excludeRules` (CSV).

**Returns:** `ruleSummary`, `byCategory`, `byProject`, diagnostics, counts, profile, and `loadStatus`.

- Roslyn source targets only.
- Degraded workspaces are refused unless `includeDegraded: true`.
- The `architectural` profile keeps curated architecture/correctness rules and filters noisy diagnostics; `all` returns everything.

### inspect_symbol

Inspects one type or method.

**Parameters:** `path`; `symbol` (full or short name); `fields`; `maxEdges` (1–200, default `50`); `offset`; `incomingOffset`; `refresh`; `includeTests`; `includeMethods` (required when inspecting a method); `targetFramework`; `backend`.

**Returns:** node identity and location, `metrics`, `methods`, `lcom4Clusters` when `LCOM4 >= 2` on a type, outgoing dependencies, incoming dependents, pagination, and `loadStatus`.

Ambiguous symbols return `ambiguous_symbol` with candidate names. Pass a fully qualified name or a `ProjectName::`-prefixed ID.

### impact

Computes the transitive blast radius of a type or method.

**Parameters:** `path`; `symbol`; `maxDepth` (1–10, default `4`); `maxItems` (1–200, default `40` when omitted; unused in summary mode); `offset`; `summaryOnly`; `excludeRegistrations` (default `true`); `includeTests`; `strict` (strong structural edges only); `fields`; `refresh`; `includeMethods`; `targetFramework`; `backend`.

**Returns:** `directDependentsCount`, `totalTransitiveDependentsCount`, affected projects, `impactedNodes`, `topDirectDependents` in summary mode, excluded registration/test counts, and truncation metadata.

Auto-summary activates when **total transitive dependents > 20**, `offset` is `0`, and neither `summaryOnly` nor `maxItems` was explicitly provided. In summary mode, `topDirectDependents` is surfaced when non-empty. `fields` accepts `nodeId`, `name`, `project`, `projectName`, `distance`, `category`, `location`, or `all`.

### diff

Compares the current workspace with a git ref, an explicit baseline file, the session baseline, or the persisted SQLite baseline.

**Parameters:** `path`; `rulesPath`; `preset`; `rootNamespace`; `resetBaseline`; `baselineFile`; `saveBaseline`; `maxViolations` (1–200, default `50`); `offset`; `summaryOnly`; `includeTests`; `includeMethods`; `includeDegraded`; `targetFramework`; `backend`; `gitRef`.

**Returns:** `baselineSource`, `baselineRulesDiffer`, `identicalSnapshot`, `loadStatus`, and a nested `diff` object with cycle/type/edge/violation/complexity/cognitive/dead-code deltas, added/resolved cycles, and paged new/resolved violations.

- `gitRef` cannot be combined with `saveBaseline`, `resetBaseline`, or `baselineFile`.
- `saveBaseline` and `resetBaseline` are mutually exclusive.
- Degraded workspaces or baselines are refused unless `includeDegraded: true`.
- `diff` is the only tool that can write baseline state; pass `saveBaseline` or `resetBaseline` to persist or clear it.

### give_feedback

Reports a bug, wrong or confusing result, missing capability, or performance problem in **ArchLens itself**.

**Parameters:** `category` (`bug|missing_feature|usability|performance|security|other`); `severity` (`low|medium|high`); `summary`; `details`; `area`; `tool`.

Reports are sanitized, deduplicated by fingerprint, rate-limited, queued locally when delivery fails, and retried in the background. With `ARCHLENS_FEEDBACK_MODE=off`, the tool is hidden and calls are rejected. See [docs/feedback.md](feedback.md) for the environment variables, outbox behavior, and proxy contract.

---

## MCP Prompts

| Prompt | Purpose | Arguments |
| :--- | :--- | :--- |
| `audit-architecture` | End-to-end architectural audit with a prioritized remediation plan. | `path`, `style?` |
| `plan-layer-refactoring` | Step-by-step plan to break cycles or refactor a layer with baseline and blast-radius verification. | `path`, `target` |
| `review-pr-architecture` | Review current branch/working-tree changes against a baseline and return APPROVE / REQUEST CHANGES / INCONCLUSIVE. | `path`, `baselineFile?` |
| `investigate-dead-code` | Safe triage of dead-code candidates, test-only symbols, and unreachable islands. | `path`, `filter?` |

See [docs/agent-workflow.md](agent-workflow.md) for the recommended end-to-end sequence.

## MCP Resources

| URI | Purpose |
| :--- | :--- |
| `archlens://schema/sql` | Table/column schema and example queries for `query`. |
| `archlens://presets` | Catalog of the six built-in presets and sample `.archlens.yaml` snippets. |
| `archlens://rules/reference` | Condensed reference of rule types, supported metrics, and plugin conventions. |

The Markdown files under `docs/` are the canonical, detailed references; the resources are compact agent-facing summaries.

---

## Errors and Safety

Tool errors return a structured payload with `error`, `message`, `path`, and `hint`; `candidates` is added for ambiguous-symbol errors, and `exceptionType` is added for `internal_error`. Error payloads do not include `loadStatus`. Common cases:

- `ambiguous_symbol` — pass a fully qualified name or `ProjectName::` ID.
- `symbol_not_found` — verify the name or pass `includeMethods: true` for a method.
- `degraded_workspace` — fix restore/build errors or pass `includeDegraded: true` where supported.
- `invalid_argument` — invalid glob, lifetime, baseline path, or incompatible option combination.

All analysis tools are read-only. `diff` can write baseline state, and `give_feedback` sends data outside the process when feedback is enabled.

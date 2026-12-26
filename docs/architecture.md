# ArchLens Architecture

## Core Principle

**Roslyn and transport adapters (MCP / CLI) are isolated from analysis logic.**
The analysis engine operates on an immutable canonical graph model: `CodeGraph` (`ArchLens.Model`).

```text
┌────────────────────────────────────────────────────────────────────┐
│  Adapters (Thin Layer)                                             │
│   ├── ArchLens.Mcp (ModelContextProtocol SDK, stdio, stateful)     │
│   └── ArchLens.Cli (Console / CI / JSON / SARIF / HTML output)     │
└───────────────────────────────┬────────────────────────────────────┘
                                │
                                ▼
┌────────────────────────────────────────────────────────────────────┐
│  Application Orchestration                                         │
│   └── ArchLens.Application (Rules, presets, plugins, fingerprints) │
└───────────────────────────────┬────────────────────────────────────┘
                                │
                                ▼
┌────────────────────────────────────────────────────────────────────┐
│  Analysis, Rules, Query & Runtime                                  │
│   ├── ArchLens.Analysis   (Cycles, Metrics, Rules, Presets, Viz)   │
│   ├── ArchLens.Rules.Yaml (.archlens.yaml + preset merging)        │
│   ├── ArchLens.Query      (Read-only in-memory SQLite SQL engine)  │
│   └── ArchLens.Runtime    (Session cache, SQLite, watchers, git)   │
└───────────────────────────────┬────────────────────────────────────┘
                                │
                                ▼
┌────────────────────────────────────────────────────────────────────┐
│  ArchLens.Model (Zero external dependencies)                       │
│   CodeGraph, CodeNode, DependencyEdge, ExternalDependency,         │
│   NodeMetrics, MetadataKeys, TypeNameNormalizer, RuntimeContracts, │
│   ArchLensDiagnostics, and the extension contracts listed below    │
└───────────────────────────────▲────────────────────────────────────┘
                                │
┌───────────────────────────────┴────────────────────────────────────┐
│  Extractors                                                        │
│   ├── ArchLens.Extraction.Roslyn   (MSBuildWorkspace + incremental)│
│   └── ArchLens.Extraction.Metadata (Fast IL + Portable PDB reader) │
└────────────────────────────────────────────────────────────────────┘
```

---

## Project Dependencies

The project references are listed below. The enforced self-check rules live in [`.archlens.yaml`](../.archlens.yaml) and are run by `RoslynSelfAnalysisTests` and by `archlens check .` in CI.

| Project | Depends On | Responsibility |
| :--- | :--- | :--- |
| `ArchLens.Model` | *(none)* | Canonical graph, DTOs, extension contracts, runtime hooks, unified snapshot serialization DTO. |
| `ArchLens.Runtime` | `Model` | `WorkspaceSessionManager`, `SqliteGraphCache`, `FileChangeTracker`, `GitWorktreeBaselineExtractor`, `GitChurnAnalyzer`, `CoverageReportParser` (SQLite persistence, watchers, git-worktree baselines, git churn, Cobertura/OpenCover XML parsing — zero Roslyn/MSBuild dependencies). |
| `ArchLens.Analysis` | `Model` | Algorithms (Tarjan SCC, coupling/instability, LCOM4, impact BFS, snapshot and public API breaking-change diff), hotspot signal enrichment/scoring (`HotspotSignalEnricher`), built-in rules, presets, `PluginLoader` (ALC), Mermaid/DOT/Structurizr/HTML/SARIF export. |
| `ArchLens.Rules.Yaml` | `Model`, `Analysis` | Parsing `.archlens.yaml`, selecting and merging presets, custom layers, and dead-code acknowledgements. |
| `ArchLens.Application` | `Model`, `Analysis`, `Rules.Yaml`, `Runtime` | Shared rule-loading, plugin-host, rule-fingerprint, and hotspot signal loading (`HotspotSignalLoader`) orchestration services reused by CLI and MCP adapters. |
| `ArchLens.Query` | `Model`, `Analysis` | Projecting `CodeGraph`, metrics, DI registrations, analyzer diagnostics, and custom metrics into in-memory SQLite. |
| `ArchLens.Extraction.Roslyn` | `Model` | Loading `.slnx/.sln/.csproj` via Roslyn, incremental `Document` updates, source-generator tree/contract extraction (`SourceGeneratorTreeExtractor`, `SourceGeneratorContractAnalyzer`), multi-container DI extraction (MS.DI, Scrutor, Autofac, Lamar, Pure.DI, Jab), analyzer execution, and `RoslynRuntimeWorkspaceHooks`. |
| `ArchLens.Extraction.Metadata` | `Model` | Fast IL + Portable PDB extractor built on `System.Reflection.Metadata` (no MSBuild/CLR loading). |
| `ArchLens.Mcp` | all layers | Thin MCP tool/prompt/resource wiring, compact JSON formatting, DI setup. |
| `ArchLens.Cli` | all layers | Thin CLI for local checks, debugging, reports, and CI/CD. |

### Enforcement Coverage

`.archlens.yaml` currently enforces the core boundaries:

- `ArchLens.Model` must not reference any other ArchLens layer.
- `ArchLens.Runtime` must depend only on `ArchLens.Model` (enforced for both namespaces and project references).
- `ArchLens.Analysis` must not reference extraction, rules, query, runtime, application, MCP, or CLI projects.
- `ArchLens.Extraction.*` must not reference analysis, rules, query, runtime, application, MCP, or CLI projects.
- `ArchLens.Query` must not reference extraction, rules, runtime, application, MCP, or CLI projects.
- `ArchLens.Rules.Yaml` must not reference extraction, query, runtime, application, MCP, or CLI projects (enforced for both namespaces and project references).
- `ArchLens.Application` must only reference `Model`, `Analysis`, `Rules.Yaml`, and `Runtime` (enforced for both namespaces and project references via `ARCH-012` / `ARCH-013`).
- The namespace graph must remain acyclic.
- Complexity and efferent-coupling warnings are calibrated for the repository.

---

## Extension Points

| Contract | Purpose | How to extend | Plugin-loadable |
| :--- | :--- | :--- | :--- |
| `ICodeGraphExtractor` | Produce a `CodeGraph` from a target. | Implement in a new extractor project and register it in the host. | No |
| `IIncrementalCodeGraphExtractor` | Re-extract only changed documents/projects. | Implemented by `RoslynCodeGraphExtractor`; the metadata extractor implements only `ICodeGraphExtractor`. | No |
| `IPersistentGraphCache` | Persist snapshots, watched roots, and baselines across process restarts via the focused `ISnapshotCache`, `IWatchedRootSnapshotCache`, and `IBaselineSnapshotStore` contracts. | Built-in `SqliteGraphCache` (SQLite + GZip); custom implementations are registered in the host. | No |
| `IArchitectureRule` | Enforce a custom invariant over `CodeGraph` and `NodeMetrics`. | Register in the host or ship a `.dll` plugin in `.archlens/plugins/`. | Yes |
| `IRuleSetProvider` | Load rules from another configuration format. | Register a provider in the host (for example the YAML provider). Implement optional `IConfigurableRuleSetProvider` for overrides, presets, policy metadata, and path validation. | No |
| `ICustomMetricCalculator` | Add numeric metrics to nodes. | Register in the host or ship a `.dll` plugin. Values appear in `NodeMetrics.CustomMetrics`, `hotspots`, `max_metric`, and the SQL `custom_metrics` table. | Yes |
| `IEntryPointDetector` | Mark framework/reflection entry points as reachable for dead-code analysis. | Register in the host or ship a `.dll` plugin. | Yes |
| `CodeNode.Metadata` | Attach extractor-specific string metadata without changing the core model. | Populate the dictionary from an extractor. | No |

See [docs/plugins.md](plugins.md) for plugin authoring, packaging, and trust-model details.

---

## Why the MCP Server Is Stateful

Opening a C# solution through `MSBuildWorkspace` takes seconds on medium-to-large repositories. `WorkspaceSessionManager` keeps the latest `ArchitectureSnapshot` in memory (thread-safe), watches disk changes via `FileSystemWatcher` + mtime, and remembers the initial snapshot as the session baseline.

- MCP has three cache tiers:
  1. In-memory snapshot cache with `FileSystemWatcher` + mtime invalidation.
  2. Warm Roslyn `Document` updates: only changed documents are replaced, then dirty projects and their dependents are recompiled.
  3. Persistent SQLite graph and baseline cache (`SqliteGraphCache`) shared across MCP and CLI processes.
- Structural changes such as `.csproj`, `.sln`, `.props`, or `.targets` edits trigger a full reload; ordinary source edits use the warm incremental path.
- CLI uses the persistent SQLite cache and can reuse a snapshot within a single process (for example `archlens batch`), but it intentionally creates `RoslynCodeGraphExtractor(keepWorkspacesWarm: false)`, so the warm-session tier is MCP-only.
- Subsequent MCP calls reuse the snapshot and avoid a full reload when no files changed; only `refresh: true` forces re-extraction.
- In-memory snapshot cache entries and warm Roslyn workspace sessions are bounded by LRU capacity and idle timeout. Implicit session baselines are retained separately (bounded to 64 per process), and persistent SQLite baselines are pruned when the serialization format version changes.

## Observability and Benchmarks

- Extractors and `WorkspaceSessionManager` attach transient phase-timing telemetry (`ExtractionTimingBreakdown`) via `ExtractionTimingStore` (`ConditionalWeakTable`) so snapshot IDs and SQLite cache schemas stay unaffected.
- CLI `--verbose` prints phase timings to `stderr` without modifying `stdout` payloads.
- [`benchmarks/ArchLens.Benchmarks`](../benchmarks/ArchLens.Benchmarks/README.md) provides a standalone `BenchmarkDotNet` suite covering a synthetic 60-project graph and IL/metadata extraction.

## Related Documentation

- [CLI reference](cli.md)
- [MCP tool reference](mcp-tools.md)
- [Rule format](rules-format.md)
- [Presets](presets.md)
- [Plugin authoring](plugins.md)

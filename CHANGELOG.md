# Changelog

All notable changes to ArchLens are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses SemVer.

Earlier releases are available in the git history.

## [Unreleased]

### Changed

- Consolidated documentation to remove duplication, updated references through `0.27.0`, and removed the closed `docs/audit-backlog.md`.

## [0.27.0] - 2026-12-26

### Added

- Added DI registration extraction for Scrutor (`Scan`), Autofac (`ContainerBuilder`), Lamar (`ServiceRegistry`), Pure.DI (`DI.Setup`), and Jab (`[ServiceProvider]` / lifetime attributes), orchestrated by `ExternalDiContainerExtractor` with deduplication and container-scope isolation for Pure.DI and Jab.

## [0.26.0] - 2026-12-26

### Added

- Added `SourceGeneratorTreeExtractor` for semantic extraction from compiled source-generator output (including Razor `.razor.g.cs`/`.cshtml.g.cs` with `#line`-tracked coverage skipping regex fallback for covered files) and `SourceGeneratorContractAnalyzer` for `System.Text.Json`, `Riok.Mapperly`, `Refit`, `Mediator`, and `Pure.DI`.

### Removed

- Removed the obsolete legacy `CollectUserTargetsCalledFromGeneratedTrees` helper from `SymbolDependencyExtractor`.

## [0.25.0] - 2026-12-26

### Added

- Added git churn × complexity risk and Cobertura/OpenCover XML coverage hotspots (`GitChurnAnalyzer`, `CoverageReportParser`, `HotspotSignalLoader`, `HotspotSignalEnricher`), CLI `--git-days`/`--coverage`, and MCP `gitDays`/`coverageFile`.

## [0.24.0] - 2026-12-26

### Added

- Added public API breaking-change detection in `diff` (`PublicApiDiffAnalyzer`, `MetadataKeys.ReturnType`, CLI `--fail-on-breaking`, SARIF `ARCHLENS-API-BREAKING`, MCP `totalBreakingChanges` / paged `breakingChanges`).
- Added transient phase-timing telemetry (`ExtractionTimingBreakdown`, `ExtractionTimingStore`, CLI `--verbose` on `stderr`) and the standalone `benchmarks/ArchLens.Benchmarks` (`BenchmarkDotNet`) suite.

## [0.23.1] - 2026-12-25

### Changed

- Wired `ArchLensDiagnostics` into meaningful best-effort `catch` blocks across `src/`, centralized remaining `MetadataKeys` constants, and renamed version/milestone test files to domain-oriented names.

## [0.23.0] - 2026-12-23

### Added

- Added the opt-in `ArchLensDiagnostics` sink, reduced `CliContext` coupling, and tightened baseline version checking.

## [0.22.0] - 2026-12-23

### Changed

- Replaced overloaded positional `ArchLens.Model` records (`CodeNode`, `NodeMetrics`, `SnapshotDiffResult`) with init-property records and introduced `CodeGraphOptions`.

## [0.21.0] - 2026-12-23

### Changed

- Added the shared `ArchLens.Application` layer (enforced by `ARCH-012` / `ARCH-013`), introduced `IConfigurableRuleSetProvider`, and split `IPersistentGraphCache` into focused cache/store interfaces.

## [0.20.0] - 2026-12-23

### Changed

- Extracted `ArchLens.Runtime` (removing SQLite from `ArchLens.Extraction.Roslyn`, enforced by `ARCH-010` / `ARCH-011`) and unified snapshot serialization into `SnapshotSerializationDocument`.

## [0.19.3] - 2026-12-23

### Changed

- Split `EvaluationFixesTests.cs` into domain-oriented test files and upgraded `Microsoft.NET.Test.Sdk` to `18.13.0`.

## [0.19.2] - 2026-12-23

### Fixed

- Eliminated remaining type-level cycles, reduced `ARCH-005` warnings to zero, and upgraded `YamlDotNet` to `18.1.2`.

## [0.19.1] - 2026-12-23

### Changed

- Decomposed god classes across extraction, analysis, YAML rules, MCP, and CLI into focused internal collaborators.

## [0.19.0] - 2026-12-22

### Added

- Added external package and BCL namespace matching to `forbid_dependency` rules (`ExternalDependency` model, Roslyn/IL extraction, baseline and SQLite cache round-tripping, and documentation).
- Added `MetadataKeys` constants and typed, JSON-ignored metadata accessors on `CodeNode` for stable extractor-to-analysis contracts.
- Added enforced `.archlens.yaml` boundary rules `ARCH-008` and `ARCH-009` for `ArchLens.Rules.Yaml` namespace and project-reference isolation.

### Changed

- `WorkspaceSessionManager` now uses bounded LRU/TTL session eviction, ref-counted per-key locks with semaphore disposal, and separate bounded retention for implicit session baselines.
- Warm Roslyn workspace sessions are now bounded by LRU capacity and idle timeout.
- `SqliteGraphCache` now decouples its schema format version from assembly patch versions (bumped to 38 for external dependency round-tripping) and prunes stale-schema and overflow rows.
- `GraphSqlQueryEngine` now caches in-memory SQLite projections per graph and custom-metric fingerprint with a small LRU cap.
- `FileChangeTracker` now reuses cached content hashes when file mtime and length are unchanged.
- Extracted MCP tool argument validation into `ToolArgumentValidator` and removed stale hard-coded version fallbacks.
- Removed duplicated project properties from `.csproj` files, enabled `TreatWarningsAsErrors`, and enabled `RollForward=Major` for global tools.

### Fixed

- Eliminated full-repository SHA-256 re-hashing on warm session-cache hits.
- Fixed unbounded growth of session caches, warm workspaces, per-key locks, and stale SQLite cache rows.
- Fixed external dependency extraction drift between the Roslyn and IL backends (generic constraints, attribute argument types, trivial BCL/delegate/compiler-plumbing filtering, and invocation signature noise) and restored UTF-8 encoding of project files after bulk metadata refactoring.
- Fixed analyzer diagnostic reprojection dropping `externalDependencies` from cached/workspace snapshots.
- Fixed baseline overwrite validation and strengthened `externalDependencies` baseline validation for enum kinds and known source node IDs.
- Fixed warm-session incremental updates injecting files excluded by `<Compile Remove>` / non-default compile items, and preserved pre-expansion watch baselines across late watch-scope expansion.
- Fixed SQLite snapshot pruning to use UTC timestamps and last-access LRU ordering.

## [0.18.0] - 2026-12-22

### Removed

- Removed the `give_feedback` MCP tool, its background outbox/HTTP feedback subsystem (`ArchLens.Mcp.Feedback`), `ARCHLENS_FEEDBACK_*` environment variables, and `docs/feedback.md`. The MCP server now exposes 13 local analysis tools with no outbound network reporting.

### Added

- Added `docs/audit-backlog.md` documenting architecture, complexity, caching, testing, and capability gaps identified during a full codebase audit.

### Changed

- Restructured the documentation into focused guides: getting started, CLI, MCP tools, rules, presets, architecture, plugins, and agent workflow.
- Replaced duplicated README feature details with links to canonical documents.
- Added `CONTRIBUTING.md`, `SECURITY.md`, `LICENSE`, `CHANGELOG.md`, `docs/README.md`, and `.gitattributes`.

### Fixed

- Corrected the documented scalar-or-list YAML support: `from` is scalar-only, `exclude` and `presets` are list-only, and `exclude_to` is not exposed in YAML.
- Corrected `hotspots` peak-method field names to `peakComplexityMethod` / `peakCognitiveMethod`.
- Corrected the documented `impact` auto-summary condition to total transitive dependents, not direct fan-in.
- Corrected the `give_feedback` behavior when `ARCHLENS_FEEDBACK_MODE=off` (the tool is hidden and calls are rejected).
- Corrected the architecture extension-point table (`MetadataCodeGraphExtractor` is not incremental).
- Corrected the plugin starter comment and clarified that plugin isolation is not a sandbox.
- Removed stale CLI exit-code and diff details from the YAML rule reference.
- Corrected `inspect_symbol` response fields to `metrics` and `methods`, and removed the stale peak-method PascalCase claim.
- Corrected the MCP error payload shape, CLI baseline wording, and the YAML valid-example duplicate key.
- Listed all plugin opt-in paths in `SECURITY.md`.
- Documented nested `diff` delta fields, `suggest-config --json`, SQL `EXPLAIN`, and feedback rate-limit/duplicate acknowledgement details.

## [0.17.3] - 2026-12-22

### Fixed

- SARIF artifact locations now resolve Windows-style and POSIX paths independently of the host OS, so Windows source paths exported on Linux/macOS still produce relative `SRCROOT` URIs instead of absolute `C%3A/...` paths.
- CI installs the .NET 10 SDK alongside the .NET 11 SDK so `net10.0` test fixtures resolve their targeting pack on Linux runners.

## [0.17.2] - 2026-12-18

### Fixed

- Roslyn analyzers are now loaded from memory into a cached, collectible `AssemblyLoadContext`, so a long-running `archlens-mcp` process no longer keeps solution-local generator/analyzer DLLs locked on Windows and `dotnet build` can rebuild them; a fresh extraction picks up the rebuilt analyzer. Analyzer diagnostics, categories, warm-session reuse, and the persistent SQLite cache contract are unchanged.

## [0.17.1] - 2026-12-13

### Fixed

- `init --agent` keeps `AGENTS.md` idempotent when hand-written text follows the managed block, preserves UTF-8 BOM and the existing line-ending style, and rejects stray or duplicate end markers.
- `init --agent` checks that `AGENTS.md` is writable before writing `.archlens.yaml` and rolls the config back if the agent update still fails, avoiding a half-completed run.
- Plain `init --dry-run`/`--stdout` previews still work when a config already exists; `--agent` previews report the agent-only outcome and validate marker blocks.
- Clarified that MCP analysis tools are mostly read-only but `diff` can save baseline state, and that the generated repository block describes ArchLens analysis rather than asserting the repository language.

## [0.17.0] - 2026-12-13

### Added

- MCP `initialize` instructions that tell coding agents when to use ArchLens: start with `overview`, verify with `impact`/`inspect_symbol`, and finish with `check_rules`/`diff`.
- `archlens init --agent` adds or refreshes a managed ArchLens workflow block in `AGENTS.md`; existing hand-written instructions and an existing `.archlens.yaml` are preserved.
- `check_rules` now reports every excluded degraded project in `skippedDegradedProjects` and sets `partial: true`, even when the excluded project produced no violations.

### Changed

- Rewrote MCP tool descriptions as task triggers that identify C#/.NET work and the point at which each tool is useful.
- Fixed CLI-backed tests to resolve the current target framework instead of a stale `net10.0` output directory.

## [0.16.7] - 2026-12-12

### Fixed

- Clarified the `impact` tool description: auto-summary is based on total transitive dependents, not direct fan-in.
- Synced the `archlens://rules/reference` summary with the current layer aliases and global-exclude scope.

## [0.16.6] - 2026-12-12

### Fixed

- Feedback outbox retries queued reports on a 15-minute interval and revives reports parked in `failed/`.
- Exhausted reports are not resent, flusher summaries are logged to stderr, and delivered files that cannot yet be deleted are pruned later.

## [0.16.5] - 2026-12-04

### Changed

- Retargeted the project and global tools to .NET 11.
- Removed shared-framework package references.

## [0.16.4] - 2026-12-03

### Fixed

- Treat C# compiler polyfill types as dead-code entry points.
- Recognize `tools/` companion executables for library preset inference.
- Validate unsupported `batch` subcommands upfront.

## [0.16.0] - 2026-12-02

### Added

- Smart topology inference (`suggest_config` / `archlens init` / `archlens suggest-config`).
- Built-in presets with calibrated thresholds and forgiving scalar/list YAML where supported.
- Curated Roslyn analyzer profiles, SARIF 2.1.0, HTML reports, SQLite baselines, and git-worktree diffs.
- MCP prompts/resources and a compact 14-tool MCP surface.

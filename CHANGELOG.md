# Changelog

All notable changes to ArchLens are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses SemVer.

Earlier releases are available in the git history.

## [Unreleased]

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

# ArchLens Architecture & Code Quality Audit Backlog

This document captures the findings from a full repository and self-analysis audit of ArchLens (as of `0.17.3` / `0.18.0`). High-level layering (`ArchLens.Model` → `ArchLens.Analysis` → adapters, acyclic namespaces) is intact, but internal complexity, leaky boundaries, caching/memory defects, and test organization have accumulated significant technical debt. Completed remediation items from `0.19.1` through `0.23.0` are marked below; genuinely remaining items are left open.

> **Note:** The `give_feedback` MCP tool and its opt-out external reporting subsystem were flagged during this audit and have already been removed in `0.18.0`.

---

## 1. God Classes and Mega-Methods

Before `0.19.1`, running `archlens check .` against this repository produced **71 warnings** (58 `ARCH-005` violations where `max_method_cyclomatic_complexity > 15`, and 13 `ARCH-006` violations where `efferent_coupling > 20`). Because both rules are `warning` and CI / `RoslynSelfAnalysisTests` only fail on `errorCount > 0`, complexity warnings had been left unresolved.

In `0.19.1`, the top god classes and `ARCH-006` types were decomposed into focused internal collaborators (preserving public APIs and acyclic namespaces). In `0.19.2`, the remaining 4 type-level cycles were broken and method-complexity decompositions brought `ARCH-005` and `ARCH-006` warnings down from 108 to the few remaining facade/pipeline types.

| File | Before `0.19.1` (lines) | After `0.19.2` (lines) | Notes |
| :--- | ---: | ---: | :--- |
| [`src/ArchLens.Extraction.Roslyn/RoslynCodeGraphExtractor.cs`](../src/ArchLens.Extraction.Roslyn/RoslynCodeGraphExtractor.cs) | 5,711 | 1,354 | Extracted `RoslynExtractionModels`, `RoslynTargetResolver`, `RoslynProjectDiagnostics`, `RoslynSymbolMetadataHelper`, `RoslynWorkspaceProjectLoader`, `RoslynTestReferenceScanner`, `RoslynTypeGraphExtractor`, and `RoslynGraphBuilder` (46 lines, decomposed into `RoslynCompilationCollector`, `RoslynGraphExtractionPipeline`, `RoslynGraphExtractionState`, and `RoslynGraph*Phase`). |
| [`src/ArchLens.Extraction.Metadata/MetadataCodeGraphExtractor.cs`](../src/ArchLens.Extraction.Metadata/MetadataCodeGraphExtractor.cs) | 5,388 | 1,211 | Extracted `MetadataExtractionModels`, `MetadataEdgeRecorder`, `MetadataAttributeReader`, `MetadataTypeClassifier`, `MetadataAssemblyDiscovery` (2,439 lines), `MetadataTokenResolver`, `MetadataTypeMemberExtractor`, and `MetadataCompilerGeneratedFolder`. |
| [`src/ArchLens.Extraction.Roslyn/RazorMetadataScanner.cs`](../src/ArchLens.Extraction.Roslyn/RazorMetadataScanner.cs) | 2,943 | 2,824 | Extracted `RazorTextParser`, `RazorMarkupComplexityCalculator`, `RazorCshtmlReferenceScanner`, and shared `RazorRegexes`. |
| [`src/ArchLens.Extraction.Roslyn/DiRegistrationExtractor.cs`](../src/ArchLens.Extraction.Roslyn/DiRegistrationExtractor.cs) | 2,337 | 2,071 | Extracted `DiBranchScopeAnalyzer`, `DiFactoryDependencyScanner`, and `DiSyntaxHelpers`. |
| [`src/ArchLens.Extraction.Roslyn/SymbolDependencyExtractor.cs`](../src/ArchLens.Extraction.Roslyn/SymbolDependencyExtractor.cs) | 2,241 | 2,610 | Extracted `SymbolLocationHelper` and `SymbolReflectionResolver`, and split high-CC methods into private helpers. |
| [`src/ArchLens.Analysis/ArchitectureAnalyzerService.cs`](../src/ArchLens.Analysis/ArchitectureAnalyzerService.cs) | 1,842 | 245 | Thin facade over `OverviewReportBuilder`, `HotspotsReportBuilder`, `RuleCheckCoordinator`, `AnalyzerDiagnosticsReportBuilder`, `SymbolResolver`, and `SnapshotDiffer`. |
| [`src/ArchLens.Mcp/ArchLensTools.cs`](../src/ArchLens.Mcp/ArchLensTools.cs) | 1,710 | 686 | Thin tool wiring over `McpWorkspacePaths`, `McpToolInputParser`, `McpRuleLoader`, and `McpDiffCoordinator`. |
| [`src/ArchLens.Mcp/McpResponseFormatter.cs`](../src/ArchLens.Mcp/McpResponseFormatter.cs) | 1,695 | 170 | Thin facade over `McpFormattingHelpers`, `McpErrorFormatter`, `McpOverviewFormatter`, `McpHotspotsFormatter`, `McpDiAndDeadCodeFormatter`, `McpRulesAndDiffFormatter`, and `McpSymbolFormatter`. |
| [`src/ArchLens.Mcp/Program.cs`](../src/ArchLens.Mcp/Program.cs) | 311 | 32 | Bootstrapping and filters extracted to `ToolArgumentValidator` and `McpHostConfigurator`. |

Other oversized single-file modules worth splitting further if desired (all now free of `CC > 15` methods after `0.19.2`): `MetadataAssemblyDiscovery.cs` (2,439 lines), `DeadCodeAnalyzer.cs` (1,943 lines), `GraphSqlQueryEngine.cs` (1,898 lines), `ArchitectureTopologyInferrer.cs` (1,661 lines), `DiGraphAnalyzer.cs` (1,575 lines), `CsprojMetadataReader.cs` (1,477 lines), `BuiltInRules.cs` (1,410 lines). (`YamlRuleSetProvider.cs`, `HtmlReportGenerator.cs`, `RoslynGraphBuilder.cs`, `Cli.Program`, `Cli.CheckCommand`, `Cli.BatchCommand`, `Cli.ReportCommand`, and `Cli.BaselineDiffCommand` were also decomposed.)

---

## 2. Architectural Issues & Leaky Abstractions

### 2.1 Runtime/Caching Infrastructure Lives Inside `ArchLens.Extraction.Roslyn`
- **Completed in `0.20.0`:** Extracted `ArchLens.Runtime` containing `WorkspaceSessionManager`, `SqliteGraphCache`, `FileChangeTracker`, and `GitWorktreeBaselineExtractor`; SQLite was removed from `ArchLens.Extraction.Roslyn`, and `.archlens.yaml` now enforces `ARCH-010` / `ARCH-011` so `ArchLens.Runtime` depends only on `ArchLens.Model` (plus SQLite).
- `WorkspaceSessionManager`, `SqliteGraphCache`, `FileChangeTracker`, and `GitWorktreeBaselineExtractor` used to reside in `ArchLens.Extraction.Roslyn`, even though they orchestrate **all** backends (including `MetadataCodeGraphExtractor`).
- Consequently, `ArchLens.Extraction.Roslyn` pulled in `Microsoft.Data.Sqlite`, and callers could not use session management, caching, or git-worktree baselines with the IL backend without referencing Roslyn/MSBuild.

### 2.2 Stringly-Typed Contract in `CodeNode.Metadata`
- **Partially resolved:** All extractor-to-analysis metadata keys are now centralized in `ArchLens.Model.MetadataKeys` (0 stray string literals remain in `Metadata[...]` / `HasMetadataFlag(...)` / `GetMetadataValue(...)` calls under `src/`).
- **Still open (optional future improvement):** promote stable semantic flags/payloads (`topMethods`, `lcom4Clusters`, `diWiringServices`, `ctorParamTypes`, `declarationSpans`, etc.) into typed properties or nested records on `CodeNode`.

### 2.3 Missing Application Layer (Duplication Between CLI and MCP)
- **Completed in `0.21.0`:** Added `ArchLens.Application` with shared plugin-host, rule-combination, and rule-fingerprint services reused by CLI and MCP; `.archlens.yaml` now enforces `ARCH-012` / `ARCH-013` so `ArchLens.Application` stays independent of extraction, query, and transport adapters.
- Rule loading and preset merging (`ArchLensTools.LoadRulesOrDefaults` vs `CliRuleLoader`), extractor selection (`CliContext.ResolveExtractor` vs `WorkspaceSessionManager.SelectExtractor`), baseline/diff orchestration, plugin discovery/validation, and error classification were duplicated across both adapters.

### 2.4 Leaky & Fat Interfaces in `ArchLens.Model`
- **Completed in `0.21.0`:** Added `IConfigurableRuleSetProvider` for configurable rule loading, split `IPersistentGraphCache` into the focused `ISnapshotCache`, `IWatchedRootSnapshotCache`, and `IBaselineSnapshotStore` contracts, and unified `BaselineDocument` / `CachedSnapshotDto` into `SnapshotSerializationDocument`.
- `IRuleSetProvider` only exposed `CanLoad` and `LoadRules(string path)`, forcing callers to downcast (`if (provider is YamlRuleSetProvider yp)`) in `ArchLensTools` to pass `rootNamespace`, merge presets, compute config fingerprints, or inspect policy metadata.
- `IPersistentGraphCache` violated ISP by mixing snapshot caching, watched-root persistence, and baseline storage via default interface methods.
- Two nearly identical snapshot serialization DTOs existed in parallel: `BaselineDocument` (`BaselineStore.cs`) and `CachedSnapshotDto` (`SqliteGraphCache.cs`), with slightly diverging field sets.

### 2.5 Overloaded Positional Records in `ArchLens.Model`
- **Completed in `0.22.0`:** Refactored `CodeNode`, `NodeMetrics`, and `SnapshotDiffResult` to init-property records and introduced `CodeGraphOptions` for `CodeGraph` construction.
- `CodeNode` (19 parameters), `NodeMetrics` (19 parameters), `SnapshotDiffResult` (20 parameters), and `CodeGraph` (12 parameters) had grown unwieldy as positional records with many optional trailing arguments.

### 2.6 Incomplete Self-Check Coverage
- **Resolved in `5b946e5`:** `ArchLens.Rules.Yaml` layering is now enforced in [`.archlens.yaml`](../.archlens.yaml) by `ARCH-008` (namespace dependency boundary) and `ARCH-009` (project-reference boundary).

---

## 3. Performance, Memory, and Reliability Defects

### 3.1 Full-Repository SHA-256 Re-Hashing on Every MCP Call (`FileChangeTracker`)
- **Fixed in `5b946e5` (metadata scan retained intentionally):** `FileChangeTracker.ConsumeChangedFiles()` reuses cached content hashes when file `LastWriteTimeUtc` and `Length` are unchanged, only re-hashing watcher-dirty paths or files whose metadata changed. The lightweight directory metadata scan (`ScanAllFiles()`) is intentionally retained because `extraFiles` outside watched roots and missed OS watcher events on container/network filesystems would otherwise cause stale cache hits.

### 3.2 Unbounded Memory & Handle Growth in Long-Lived MCP Processes
- **Fixed in `5b946e5`:** `WorkspaceSessionManager` now bounds cached sessions with LRU/TTL eviction (`DefaultMaxCachedSessions = 8`, 30-minute idle timeout), bounds implicit baseline snapshots (`MaxImplicitBaselineSnapshots = 64`), uses ref-counted per-key locks that dispose semaphores, and disposes trackers and lock containers in `Dispose()`. `RoslynCodeGraphExtractor` bounds warm sessions with LRU/TTL eviction (`DefaultMaxWarmSessions = 4`, 30-minute idle timeout) and releases them in `Dispose()`.

### 3.3 SQLite Cache Bloat & Patch-Version Baseline Invalidation (`SqliteGraphCache`)
- **Fixed in `5b946e5`:** `SqliteGraphCache` uses an explicit serialization format version (`BaseSchemaVersion = 38`) independent of assembly/patch versions, so patch releases no longer invalidate persisted baselines. Stale-schema rows are pruned from both `snapshot_cache` and `baselines` (with a best-effort `VACUUM` on initialization when stale rows are removed), and `snapshot_cache` is capped at `DefaultMaxSnapshotRows = 64` using `last_accessed_at` LRU order.

### 3.4 `GraphSqlQueryEngine` Rebuilds In-Memory SQLite From Scratch Per Query
- **Fixed in `5b946e5`:** `GraphSqlQueryEngine` caches in-memory SQLite projections keyed by `CodeGraph` instance reference plus custom-metric fingerprint, with an LRU cap (`DefaultMaxCachedProjections = 2`), ref-counted projection disposal, and `Dispose()` cleanup. Empty/schema-only graphs bypass the cache so cheap projections do not evict warmed workspace projections.

### 3.5 Widespread Silent Exception Swallowing
- **Completed in `0.23.0`–`0.23.1`:** Added the opt-in `ArchLensDiagnostics` sink and wired it into all meaningful best-effort fallback `catch` blocks across `src/` (`235` total `catch` blocks; the only unreported catches remaining are trivial `Dispose()`, `StandardInput.Close()`, `Kill()`, `WaitAsync`, the `ArchLensDiagnostics` listener guard, rethrow/cancellation guards, and MCP protocol error responses that return formatted errors directly).

### 3.6 Hand-Rolled CLI Argument Parser
- [`src/ArchLens.Cli/CliOptions.cs`](../src/ArchLens.Cli/CliOptions.cs) (938 lines) manually parses tokens against `BooleanFlags`/`ValueFlags` sets and hand-written help text instead of using `System.CommandLine` or `Spectre.Console.Cli`. *(All methods are already below `CC <= 15` and acyclic.)*

---

## 4. Test Suite & Build Hygiene

- **Chronological regression dumps instead of feature-oriented test suites:**
  - **Completed in `0.19.3`:** Split the 7,286-line `EvaluationFixesTests.cs` into 6 domain files (`EvaluationAuditAndParityTests`, `EvaluationCoreTests`, `EvaluationCycles1To12Tests`, `EvaluationCycles13To18Tests`, `EvaluationCycles19To23AndFeedbackTests`, `EvaluationRegressionRoundsTests`) plus shared `EvaluationTestHelpers.cs`.
  - **Completed in `0.23.1`:** Renamed all 20 remaining version/milestone/audit test files (`V016*`, `Milestone1..4Tests`, `AuditV0153RegressionTests`, `DefectFixRegressionTests`, `BacklogDefectRegressionTests`) to descriptive domain-oriented names (`McpToolsTests`, `CliCommandsTests`, `RoslynAndIlExtractionTests`, `CacheEvictionAndExternalDepsTests`, `PluginsSqlPresetsAndExportTests`, etc.) while preserving all 253 test cases.
  - **Still open:** many tests spin up full `MSBuildWorkspace` instances in temp directories, slowing down the test loop.
- **Project/build configuration hygiene (addressed in `5b946e5` except where noted):**
  - Duplicated `<TargetFramework>`, `<ImplicitUsings>`, and `<Nullable>` properties were removed from individual `.csproj` files; they remain centralized in [`Directory.Build.props`](../Directory.Build.props).
  - `<TreatWarningsAsErrors>` is now `true` in [`Directory.Build.props`](../Directory.Build.props).
  - `ArchLens.Cli` and `ArchLens.Mcp` now set `<RollForward>Major</RollForward>` while continuing to target `net11.0`.
  - The stale `"0.6.0"` fallback no longer exists in `src/ArchLens.Mcp/`; MCP server version resolution lives in `McpHostConfigurator.GetServerVersion()` (informational version, then assembly version, then `"0.0.0"`).
  - **Completed in `0.19.2`–`0.19.3`:** `YamlDotNet` is upgraded to `18.1.2` (addresses `GHSA-r5w3-c3gf-w53h`; previously `18.1.0`) and `Microsoft.NET.Test.Sdk` is upgraded to `18.13.0`.

---

## 5. Missing Capabilities (Product & Engineering Gaps)

1. **External NuGet Package & BCL Namespace Rules in `forbid_dependency`** *(Completed in `5b946e5` / `0.19.0`)*
   - `ForbidDependencyRule` evaluates `CodeGraph.ExternalDependencies` via `CountMatchedExternalTargets(graph)`, supporting rules forbidding internal layers from depending on external packages/namespaces such as `Microsoft.EntityFrameworkCore.*`, `Newtonsoft.Json.*`, or `System.Net.Http.*`.
2. **Git Churn × Complexity (and Test Coverage) Hotspots** *(Completed in `0.25.0`)*
   - Added `GitChurnAnalyzer`, `CoverageReportParser` (Cobertura and OpenCover XML with DTD disabled), shared `HotspotSignalLoader`, and `HotspotSignalEnricher` powering `churn`/`git_churn`, `churn_complexity`/`risk`/`hotspot`, and `coverage`/`low_coverage` sorting across CLI (`--git-days`, `--coverage`) and MCP (`gitDays`, `coverageFile`).
3. **Compiler / Source-Generator Output Instead of Regex Scanners** *(Completed in `0.26.0`)*
   - Added `SourceGeneratorTreeExtractor` (semantic extraction from all compiled source-generator trees including Razor `.razor.g.cs`/`.cshtml.g.cs`, `#line`-tracked `CoveredRazorSourcePaths`, `KnownTypeIds` disambiguation, and skipping regex Razor fallback for covered files) and `SourceGeneratorContractAnalyzer` (`System.Text.Json`, `Riok.Mapperly`, `Refit`, `Mediator`, `Pure.DI`).
4. **Broader DI Container Support**
   - `DiRegistrationExtractor` currently supports only `Microsoft.Extensions.DependencyInjection`. Adding Scrutor (`Scan`), Autofac, Lamar, Pure.DI, and Jab would significantly improve `di_analysis` and `dead_code` accuracy on real-world repositories.
5. **Public API Breaking-Change Diff** *(Completed in `0.24.0`)*
   - `PublicApiDiffAnalyzer` compares baseline and current graphs in `diff` (CLI, SARIF, and MCP) to detect removed public types/members, narrowed accessibility, kind changes, signature/return-type changes (using `MetadataKeys.ReturnType`), and breaking `abstract`/`static` modifier changes, with optional `--fail-on-breaking` CI gating.
6. **Observability & Performance Benchmarks** *(Completed in `0.24.0`)*
   - Added transient `ExtractionTimingBreakdown` / `ExtractionTimingStore` telemetry across Roslyn, IL, and `WorkspaceSessionManager`, global CLI `--verbose` timing output on `stderr`, and the standalone `benchmarks/ArchLens.Benchmarks` (`BenchmarkDotNet`) suite.

---

## 6. Suggested Remediation Order (by ROI)

1. **Completed in `0.19.x`:** Fix `FileChangeTracker.ConsumeChangedFiles()` to eliminate full-repo SHA-256 hashing on warm cache hits. (Remaining open optimization: skip the metadata scan entirely when watchers are healthy and clean — see §3.1.)
2. **Completed in `0.19.x`:** Add LRU/TTL eviction and proper `Dispose()` in `WorkspaceSessionManager` and `RoslynCodeGraphExtractor._warmSessions`, plus baseline format decoupling and stale-row pruning in `SqliteGraphCache`.
3. **Completed in `0.19.x`:** Cache `GraphSqlQueryEngine` in-memory projections per `SnapshotId` (or cache `NodeMetrics` per snapshot).
4. **Completed in `0.20.0`–`0.21.0`:** Extract `ArchLens.Runtime` (caching/session/git worktree) and a shared Application layer to remove CLI/MCP duplication and drop SQLite from `ArchLens.Extraction.Roslyn`.
5. **Partially completed in `0.19.1`–`0.22.0`:** Decompose the top monoliths (`RoslynCodeGraphExtractor`, `MetadataCodeGraphExtractor`, `ArchitectureAnalyzerService`, `RazorMetadataScanner`); replacing remaining stringly-typed `CodeNode.Metadata` keys with typed model fields is still open (see §2.2).
6. **Partially completed:** Add external package/namespace support to `forbid_dependency` (`0.19.0`), split `EvaluationFixesTests.cs` (`0.19.3`), and rename remaining milestone/version test files (`0.23.1`); `CliOptions` replacement remains open (see §3.6 and §4).

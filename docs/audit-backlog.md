# ArchLens Architecture & Code Quality Audit Backlog

This document captures the findings from a full repository and self-analysis audit of ArchLens (as of `0.17.3` / `0.18.0`). High-level layering (`ArchLens.Model` → `ArchLens.Analysis` → adapters, acyclic namespaces) is intact, but internal complexity, leaky boundaries, caching/memory defects, and test organization have accumulated significant technical debt.

> **Note:** The `give_feedback` MCP tool and its opt-out external reporting subsystem were flagged during this audit and have already been removed in `0.18.0`.

---

## 1. God Classes and Mega-Methods

Running `archlens check .` against this repository produces **71 warnings** (58 `ARCH-005` violations where `max_method_cyclomatic_complexity > 15`, and 13 `ARCH-006` violations where `efferent_coupling > 20`). Because both rules are `warning` and CI / `RoslynSelfAnalysisTests` only fail on `errorCount > 0`, complexity warnings have been left unresolved.

| File | Lines | ArchLens Metrics | Primary Issues |
| :--- | ---: | :--- | :--- |
| [`src/ArchLens.Extraction.Roslyn/RoslynCodeGraphExtractor.cs`](../src/ArchLens.Extraction.Roslyn/RoslynCodeGraphExtractor.cs) | 5,423 | GodClass `645.5`, CC `1389`, Ce `43` | `ExtractGraphElementsAsync` is 1,074 lines, takes 19 parameters, has cognitive complexity `645` and cyclomatic complexity `247`. `ExtractSingleType` is 443 lines (cognitive `203`). Combines solution discovery, TFM selection, compilation, warm sessions, graph emission, Razor/XAML/DI wiring, and test-reference scanning in one class. |
| [`src/ArchLens.Extraction.Metadata/MetadataCodeGraphExtractor.cs`](../src/ArchLens.Extraction.Metadata/MetadataCodeGraphExtractor.cs) | 5,271 | GodClass `442.2`, CC `1558`, Ce `27` | `ProcessMethod` is 397 lines (CC `192`, cognitive `213`). Duplicates heuristics from the Roslyn extractor, creating ongoing drift risk. |
| [`src/ArchLens.Extraction.Roslyn/RazorMetadataScanner.cs`](../src/ArchLens.Extraction.Roslyn/RazorMetadataScanner.cs) | 2,943 | CC `805`, max cognitive `374` | Monolithic regex/text-based `.razor`/`.cshtml` scanner (`MarkCshtmlViewReferences`: cognitive `374`; `ResolveMethodReferences`: `285`; `ComputeMarkupComplexity`: `254`). Needs decomposition into staged passes or replacement with compiler/source-generator output. |
| [`src/ArchLens.Extraction.Roslyn/DiRegistrationExtractor.cs`](../src/ArchLens.Extraction.Roslyn/DiRegistrationExtractor.cs) | 2,337 | CC `706`, max cognitive `177` | Large static class with 200–330 line methods (`Extract`, `ScanFactoryBody`). |
| [`src/ArchLens.Extraction.Roslyn/SymbolDependencyExtractor.cs`](../src/ArchLens.Extraction.Roslyn/SymbolDependencyExtractor.cs) | 2,081 | CC `653`, max CC `81` | Single static class handling all symbol-level edge extraction. |
| [`src/ArchLens.Analysis/ArchitectureAnalyzerService.cs`](../src/ArchLens.Analysis/ArchitectureAnalyzerService.cs) | 1,842 | Ce `50`, **LCOM4 `6`**, CC `556` | LCOM4 of 6 indicates ~6 loosely related services packed into one facade (overview, rules, diff, analyzers, impact, hotspots, inspect). `GetAnalyzerDiagnostics` is 371 lines (cognitive `148`). |
| [`src/ArchLens.Mcp/ArchLensTools.cs`](../src/ArchLens.Mcp/ArchLensTools.cs) | 1,709 | Ce `45`, CC `369`, max CC `74` | Adapter layer documented as "thin" contains rule loading, baseline/diff orchestration, validation, and error handling. |
| [`src/ArchLens.Mcp/McpResponseFormatter.cs`](../src/ArchLens.Mcp/McpResponseFormatter.cs) | 1,695 | Ce `38`, CC `535`, max CC `85` | Single giant formatter for all 13 MCP tools (`FormatDiAnalysis` max CC `85`). |
| [`src/ArchLens.Mcp/Program.cs`](../src/ArchLens.Mcp/Program.cs) | 311 | Top-level cognitive `173` | 265-line top-level entry point containing inline JSON-type validation inside `CallToolFilter`. |

Other oversized single-file modules worth splitting: `ArchitectureTopologyInferrer.cs` (1,336 lines), `DeadCodeAnalyzer.cs` (1,282 lines), `CsprojMetadataReader.cs` (1,246 lines), `YamlRuleSetProvider.cs` (1,145 lines), `DiGraphAnalyzer.cs` (1,111 lines), `BuiltInRules.cs` (1,065 lines), `GraphSqlQueryEngine.cs` (1,057 lines).

---

## 2. Architectural Issues & Leaky Abstractions

### 2.1 Runtime/Caching Infrastructure Lives Inside `ArchLens.Extraction.Roslyn`
- `WorkspaceSessionManager`, `SqliteGraphCache`, `FileChangeTracker`, and `GitWorktreeBaselineExtractor` reside in `ArchLens.Extraction.Roslyn`, even though they orchestrate **all** backends (including `MetadataCodeGraphExtractor`).
- Consequently, `ArchLens.Extraction.Roslyn` pulls in `Microsoft.Data.Sqlite`, and callers cannot use session management, caching, or git-worktree baselines with the IL backend without referencing Roslyn/MSBuild.
- **Fix:** Extract a dedicated runtime/infrastructure project (e.g., `ArchLens.Runtime` or `ArchLens.Hosting`) depending only on `ArchLens.Model` (and SQLite), keeping `ArchLens.Extraction.Roslyn` focused strictly on Roslyn extraction.

### 2.2 Stringly-Typed Contract in `CodeNode.Metadata`
- Although [architecture.md](architecture.md) describes `CodeNode.Metadata` as extractor-specific optional metadata, ~40 magic string keys (`isRazorComponent`, `isCompilerSynthesizedCtor`, `topMethods`, `lcom4Clusters`, `diWiringServices`, `ctorParamTypes`, `calledFromMemberBodyBy`, `declarationSpans`, etc.) form a critical, untyped contract between `Extraction.*` and `Analysis`.
- Symptoms of drift already exist:
  - `MetricsEngine.CalculateTypeMetrics` checks **two** keys for the same concept (`"peakComplexityMethod"` and `"peakComplexityMethodName"`).
  - `MetricsEngine.GetTypeMethodSummaries` deserializes a JSON array stuffed into `Metadata["topMethods"]`.
- **Fix:** Promote stable semantic flags and payloads into typed properties or nested semantic records on `CodeNode`, and centralize any remaining metadata keys in a shared constants class in `ArchLens.Model`.

### 2.3 Missing Application Layer (Duplication Between CLI and MCP)
- There is no shared application/use-case layer between `ArchLens.Analysis` and the transport adapters (`ArchLens.Cli`, `ArchLens.Mcp`).
- Rule loading and preset merging (`ArchLensTools.LoadRulesOrDefaults` vs `CliRuleLoader`), extractor selection (`CliContext.ResolveExtractor` vs `WorkspaceSessionManager.SelectExtractor`), baseline/diff orchestration, plugin discovery/validation, and error classification are duplicated across both adapters.
- **Fix:** Introduce shared application services for rule-bundle resolution, snapshot loading, diffing, and plugin lifecycle so CLI and MCP become genuinely thin adapters.

### 2.4 Leaky & Fat Interfaces in `ArchLens.Model`
- `IRuleSetProvider` only exposes `CanLoad` and `LoadRules(string path)`. Callers repeatedly downcast (`if (provider is YamlRuleSetProvider yp)`) in `ArchLensTools` to pass `rootNamespace`, merge presets, compute config fingerprints, or inspect policy metadata.
- `IPersistentGraphCache` violates ISP by mixing snapshot caching, watched-root persistence, and baseline storage via default interface methods.
- Two nearly identical snapshot serialization DTOs exist in parallel: `BaselineDocument` (`BaselineStore.cs`) and `CachedSnapshotDto` (`SqliteGraphCache.cs`), with slightly diverging field sets.

### 2.5 Overloaded Positional Records in `ArchLens.Model`
- `CodeNode` (19 parameters), `NodeMetrics` (19 parameters), `SnapshotDiffResult` (20 parameters), and `CodeGraph` (12 parameters) have grown unwieldy as positional records with many optional trailing arguments.

### 2.6 Incomplete Self-Check Coverage
- `ArchLens.Rules.Yaml` layering is not enforced in [`.archlens.yaml`](../.archlens.yaml) (only noted in `docs/architecture.md`).

---

## 3. Performance, Memory, and Reliability Defects

### 3.1 Full-Repository SHA-256 Re-Hashing on Every MCP Call (`FileChangeTracker`)
- `WorkspaceSessionManager.GetOrLoadAsync` calls `existing.Tracker.ConsumeChangedFiles()` on every cache lookup.
- `FileChangeTracker.ConsumeChangedFiles()` unconditionally executes `ScanAllFiles()` → `TryRecordFileStamp()` → `ComputeFileContentHash()`, which opens and computes SHA-256 for **every tracked source file in the repository** sequentially on a single thread—even when `FileSystemWatcher` fired zero events and `LastWriteTimeUtc`/`Length` did not change.
- On medium/large repositories (5,000–20,000 files), this turns warm in-memory cache hits into hundreds of milliseconds to seconds of disk I/O per tool call.
- **Fix:** Short-circuit when `FileSystemWatcher` is healthy and dirty set is empty (or, during fallback scan, only compute SHA-256 when `mtime` or `Length` changed relative to `_fileSnapshot`).

### 3.2 Unbounded Memory & Handle Growth in Long-Lived MCP Processes
- `WorkspaceSessionManager` (`_entries`, `_baselineSnapshots`, `_locks`, `_targetLocks`) and `RoslynCodeGraphExtractor._warmSessions` have **no LRU/TTL eviction or size cap**.
- Every distinct `(path, includeTests, includeMethods, includeAnalyzers, targetFramework, backend)` tuple retains a `CacheEntry`, `FileSystemWatcher` OS handles, full `ArchitectureSnapshot`, and warm `MSBuildWorkspace` indefinitely until process exit.
- `SemaphoreSlim` instances in `_locks` and `_targetLocks` are never disposed (only cleared from dictionaries on `Dispose()`).

### 3.3 SQLite Cache Bloat & Patch-Version Baseline Invalidation (`SqliteGraphCache`)
- `CurrentSchemaVersion` folds `Assembly.Version` (`Major/Minor/Build`) into the integer schema version.
- Every patch release (e.g., `0.17.2` → `0.17.3`) silently invalidates **all** persisted SQLite baselines (`WHERE baseline_key = $key AND schema_version = $ver`), even when the schema and serialized DTO did not change.
- Stale rows from older `schema_version` values are never pruned or vacuumed, causing `graph-cache.db` to grow monotonically.
- **Fix:** Decouple `baselines` schema version from patch version bumps (use an explicit serialization format version), and add periodic pruning/LRU eviction for stale `snapshot_cache` rows.

### 3.4 `GraphSqlQueryEngine` Rebuilds In-Memory SQLite From Scratch Per Query
- Every `GraphSqlQueryEngine.Execute` call opens a fresh `:memory:` SQLite connection, recomputes `MetricsEngine` metrics, and bulk-inserts all nodes, edges, metrics, DI registrations, and diagnostics.
- Sequential SQL queries from an agent against the same `SnapshotId` repeat the full build every time.
- **Fix:** Cache the read-only in-memory SQLite projection (or at least computed `NodeMetrics`) keyed by `SnapshotId` + custom metric fingerprint with a small LRU cap (e.g., 1–2 snapshots).

### 3.5 Widespread Silent Exception Swallowing
- Over 100 broad `catch` / `catch (Exception)` blocks exist under `src/` (notably 51 in `MetadataCodeGraphExtractor.cs`, 14 in `RoslynCodeGraphExtractor.cs`, 11 in `SqliteGraphCache.cs`, 11 in `AnalyzerReferenceResolver.cs`, 10 in `FileChangeTracker.cs`).
- Failures in cache persistence, PDB reading, watcher initialization, or metadata parsing disappear silently without diagnostic logging.

### 3.6 Hand-Rolled CLI Argument Parser
- [`src/ArchLens.Cli/CliOptions.cs`](../src/ArchLens.Cli/CliOptions.cs) (745 lines) manually parses tokens against `BooleanFlags`/`ValueFlags` sets and hand-written help text instead of using `System.CommandLine` or `Spectre.Console.Cli`.

---

## 4. Test Suite & Build Hygiene

- **Chronological regression dumps instead of feature-oriented test suites:**
  - [`tests/ArchLens.Tests/EvaluationFixesTests.cs`](../tests/ArchLens.Tests/EvaluationFixesTests.cs) is **7,286 lines** in a single file.
  - Most test files are named after release versions or audits (`V016*`, `V0161*`, `V0162*`, `V0163*`, `V0164*`, `AuditV0153RegressionTests`, `DefectFixRegressionTests`, `Milestone1..4Tests`) instead of domain areas (`DeadCodeTests`, `DiAnalysisTests`, `CycleDetectorTests`, `RazorScannerTests`, `CachingTests`).
  - Many tests spin up full `MSBuildWorkspace` instances in temp directories, slowing down the test loop.
- **Project/build configuration hygiene:**
  - `<TargetFramework>`, `<ImplicitUsings>`, and `<Nullable>` are duplicated in every `.csproj` despite already being set in [`Directory.Build.props`](../Directory.Build.props).
  - `<TreatWarningsAsErrors>` is `false` in `Directory.Build.props`.
  - Targeting only `net11.0` for the global tools (`ArchLens.Cli`, `ArchLens.Mcp`) prevents `.NET 8` / `.NET 10` LTS-only environments from running the tools without installing the `.NET 11` runtime (consider multi-targeting or `<RollForward>Major</RollForward>` if targeting LTS).
  - Fallback MCP server version string in `src/ArchLens.Mcp/Program.cs` is hardcoded to stale `"0.6.0"`.

---

## 5. Missing Capabilities (Product & Engineering Gaps)

1. **External NuGet Package & BCL Namespace Rules in `forbid_dependency`**
   - `ForbidDependencyRule` only evaluates edges where both endpoints are internal nodes in `CodeGraph`.
   - One of the most common Clean Architecture / DDD rules—forbidding `Domain` from depending on external packages/namespaces like `Microsoft.EntityFrameworkCore.*`, `Newtonsoft.Json.*`, or `System.Net.Http.*`—is not supported out of the box.
2. **Git Churn × Complexity (and Test Coverage) Hotspots**
   - Raw complexity flags stable legacy code that rarely changes. Combining complexity/LCOM4 with git commit churn (and optional Cobertura/OpenCover coverage) would dramatically improve refactoring prioritization.
3. **Compiler / Source-Generator Output Instead of Regex Scanners**
   - Leverage Roslyn source-generator trees (Razor, `System.Text.Json`, Mapperly, Mediator, Refit, Pure.DI) instead of maintaining thousands of lines of brittle regex heuristics.
4. **Broader DI Container Support**
   - `DiRegistrationExtractor` currently supports only `Microsoft.Extensions.DependencyInjection`. Adding Scrutor (`Scan`), Autofac, Lamar, Pure.DI, and Jab would significantly improve `di_analysis` and `dead_code` accuracy on real-world repositories.
5. **Public API Breaking-Change Diff**
   - Detecting breaking public API changes (removed/renamed public symbols, changed signatures, narrowed accessibility) in `diff` would be high-value for libraries and modular monoliths.
6. **Observability & Performance Benchmarks**
   - Add a `--verbose` / timing breakdown (MSBuild load vs compilation vs extraction vs cache vs analysis) and a `BenchmarkDotNet` suite to catch memory/latency regressions on large (50+ project) solutions.

---

## 6. Suggested Remediation Order (by ROI)

1. **Fix `FileChangeTracker.ConsumeChangedFiles()`** to eliminate full-repo SHA-256 hashing on warm cache hits.
2. **Add LRU/TTL eviction and proper `Dispose()`** in `WorkspaceSessionManager` and `RoslynCodeGraphExtractor._warmSessions`, plus baseline format decoupling and stale-row pruning in `SqliteGraphCache`.
3. **Cache `GraphSqlQueryEngine` in-memory projections per `SnapshotId`** (or cache `NodeMetrics` per snapshot).
4. **Extract `ArchLens.Runtime` (caching/session/git worktree) and a shared Application layer** to remove CLI/MCP duplication and drop SQLite from `ArchLens.Extraction.Roslyn`.
5. **Decompose the top monoliths** (`RoslynCodeGraphExtractor`, `MetadataCodeGraphExtractor`, `ArchitectureAnalyzerService`, `RazorMetadataScanner`) and replace stringly-typed `CodeNode.Metadata` keys with typed model fields.
6. **Add external package/namespace support to `forbid_dependency`** and **reorganize tests by feature**, breaking up `EvaluationFixesTests.cs`.

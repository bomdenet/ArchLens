# ArchLens — Agent Guidelines

## Read First

- [docs/architecture.md](docs/architecture.md) — layering, `CodeGraph`, extension points, and caching.
- [.archlens.yaml](.archlens.yaml) — the enforced self-check rules.
- [docs/README.md](docs/README.md) — documentation index and canonical sources.

## Architecture Rules

- Keep `ArchLens.Model` dependency-free (zero references to other ArchLens projects).
- Keep `ArchLens.Analysis` independent of Roslyn, YAML, SQLite/Query, MCP, and CLI.
- Keep `ArchLens.Extraction.*` dependent only on `ArchLens.Model`.
- Keep `ArchLens.Runtime` dependent only on `ArchLens.Model` (plus SQLite for caching).
- Keep `ArchLens.Application` dependent only on `ArchLens.Model`, `ArchLens.Analysis`, `ArchLens.Rules.Yaml`, and `ArchLens.Runtime`.
- Keep `ArchLens.Query` dependent only on `ArchLens.Model` and `ArchLens.Analysis`.
- Keep the namespace graph acyclic. Run the repository self-check rather than relying on a partial copy of these rules:

  ```bash
  dotnet run --project src/ArchLens.Cli -- check .
  ```

- Do not weaken or bypass `.archlens.yaml` to make a change pass. Fix the layering or update the rule with a documented reason.
- The project-dependency table in `docs/architecture.md` and the rules in `.archlens.yaml` are the canonical descriptions; keep them in sync when project references change.

## Language and Comments

- **English-only documentation and comments.** All repository documentation (`README.md`, `docs/*`, `AGENTS.md`, `CONTRIBUTING.md`, `SECURITY.md`), commit messages, and code comments must be written in English.
- **Minimal, high-signal code comments.** Add comments, XML `<summary>` blocks, or inline notes only when a function or block is genuinely non-obvious (complex algorithms, subtle invariants, concurrency/caching contracts, or external limitations). Do not comment self-explanatory code, trivial properties, or straightforward wrappers.
- **Documentation is part of the public contract.** If you change a CLI flag, MCP tool, tool payload, YAML rule, preset, or plugin interface, update the matching document in the same change:
  - CLI: `docs/cli.md`
  - MCP tools/prompts/resources: `docs/mcp-tools.md`
  - YAML rules: `docs/rules-format.md`
  - presets: `docs/presets.md`
  - plugin interfaces: `docs/plugins.md`
- Prefer links over copies. Keep one canonical explanation per topic and link to it from summaries.

## Build and Verification

- Build: `dotnet build ArchLens.slnx`
- Test: `dotnet test ArchLens.slnx`
- Self-check: `dotnet run --project src/ArchLens.Cli -- check .`
- Pack (when changing packaging): `dotnet pack src/ArchLens.Cli -c Release -o artifacts/nupkgs` and the same for `ArchLens.Mcp`.

Run `dotnet test ArchLens.slnx` before committing functional changes. Leave no temporary files in the working tree.

## Commits and Versioning Policy (Mandatory)

After completing any task, commit your changes cleanly to git following this versioning rule:

1. **Functional / behavioral changes — bump `<Version>` in `Directory.Build.props` before committing:**
   - Any change that affects runtime behavior, analysis results, metrics, extraction, rules, presets, CLI commands/flags, MCP tools/payloads, caching, or bug fixes **must** increment `<Version>` in `Directory.Build.props` following SemVer:
     - **Patch** (`0.x.Y+1`) for bug fixes and backwards-compatible internal improvements.
     - **Minor** (`0.X+1.0`) for new features, new CLI/MCP options, or significant behavioral enhancements.
   - Both adapters read their assembly informational version from `Directory.Build.props`, so it is the single source of truth for the CLI and MCP server version.
2. **Non-functional changes — commit WITHOUT bumping `<Version>`:**
   - Pure documentation edits (`README.md`, `docs/*`, `AGENTS.md`, `CONTRIBUTING.md`, `SECURITY.md`), comments, formatting, or cleanup of unused/temporary files do **not** bump `<Version>`.
3. Always run `dotnet test ArchLens.slnx` before committing functional changes and ensure the working tree has no leftover temporary files.

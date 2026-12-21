# Contributing to ArchLens

Thanks for contributing. ArchLens is a C#/.NET architecture analysis engine with a CLI and an MCP server. The repository is documentation-heavy on purpose: public behavior is a contract.

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/)
- [.NET 10 SDK](https://dotnet.microsoft.com/) (needed by `net10.0` test fixtures)
- Git

## Build, Test, and Self-Check

```bash
dotnet build ArchLens.slnx
dotnet test ArchLens.slnx
dotnet run --project src/ArchLens.Cli -- check .
```

The self-check evaluates the repository's own [`.archlens.yaml`](.archlens.yaml) rules and fails on architecture errors. Run it before opening a pull request.

To validate packaging:

```bash
dotnet pack src/ArchLens.Cli -c Release -o artifacts/nupkgs
dotnet pack src/ArchLens.Mcp -c Release -o artifacts/nupkgs
```

## Documentation

- All repository documentation and comments are in English.
- Keep documentation and code in sync. The canonical documents are:
  - [docs/cli.md](docs/cli.md) for CLI behavior.
  - [docs/mcp-tools.md](docs/mcp-tools.md) for MCP tools, prompts, and resources.
  - [docs/rules-format.md](docs/rules-format.md) for `.archlens.yaml`.
  - [docs/presets.md](docs/presets.md) for built-in presets.
  - [docs/plugins.md](docs/plugins.md) for plugin interfaces and packaging.
  - [docs/feedback.md](docs/feedback.md) for feedback delivery.
- Prefer links over duplicated explanations. If a change adds a CLI flag, MCP parameter, YAML field, or preset, update the matching document in the same change.
- The docs index is [docs/README.md](docs/README.md).

## Versioning Policy

ArchLens uses SemVer in [`Directory.Build.props`](Directory.Build.props). Both the CLI and MCP server read their assembly informational version from that file.

### Functional or behavioral changes

Bump `<Version>` before committing:

- **Patch** (`0.x.Y+1`) for bug fixes and backwards-compatible internal improvements.
- **Minor** (`0.X+1.0`) for new features, new CLI/MCP options, or significant behavioral enhancements.

Examples of functional changes: runtime behavior, analysis results, metrics, extraction, rules, presets, CLI commands/flags, MCP tools/payloads, caching, and bug fixes.

### Non-functional changes

Do **not** bump `<Version>` for pure documentation edits, comments, formatting, or cleanup of unused/temporary files.

## Pull Request Checklist

- [ ] `dotnet build ArchLens.slnx` passes.
- [ ] `dotnet test ArchLens.slnx` passes for functional changes.
- [ ] `dotnet run --project src/ArchLens.Cli -- check .` passes.
- [ ] Public behavior is documented in the matching `docs/` file.
- [ ] Documentation links are valid.
- [ ] No temporary files or generated artifacts remain in the working tree.
- [ ] The version bump matches the change type (or is intentionally absent for docs-only changes).
- [ ] The commit message is in English and describes the change.

## Plugin and Documentation Samples

The plugin starter in [docs/plugins.md](docs/plugins.md) is expected to compile against `ArchLens.Model`. If you change a public plugin interface or the sample, build the sample as part of your verification.

## License

By contributing, you agree that your contributions are licensed under the MIT License. See [LICENSE](LICENSE).

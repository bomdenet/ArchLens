# ArchLens Documentation

This directory contains the canonical user and contributor documentation. The root [README](../README.md) is the landing page; [AGENTS.md](../AGENTS.md) contains agent-specific rules.

| Document | Canonical for |
| :--- | :--- |
| [getting-started.md](getting-started.md) | Installation, source checkout, first run, MCP client setup. |
| [cli.md](cli.md) | CLI commands, flags, output formats, exit codes, baselines, and diffs. |
| [mcp-tools.md](mcp-tools.md) | MCP tool parameters, prompts, resources, and error behavior. |
| [rules-format.md](rules-format.md) | `.archlens.yaml` schema, rule types, value shapes, globs, and acknowledgements. |
| [presets.md](presets.md) | Built-in presets, aliases, layer aliases, `init`, and `suggest-config`. |
| [architecture.md](architecture.md) | Layering, canonical `CodeGraph`, extension points, and caching. |
| [plugins.md](plugins.md) | Plugin authoring, packaging, security, and guardrails. |
| [agent-workflow.md](agent-workflow.md) | Recommended MCP workflow for coding agents. |
| [../benchmarks/ArchLens.Benchmarks/README.md](../benchmarks/ArchLens.Benchmarks/README.md) | Running the BenchmarkDotNet performance suite. |
| [../CONTRIBUTING.md](../CONTRIBUTING.md) | Build, test, docs, versioning, and PR checklist. |
| [../SECURITY.md](../SECURITY.md) | Vulnerability reporting and plugin trust model. |
| [../CHANGELOG.md](../CHANGELOG.md) | Release notes and the documentation restructure. |
| [../AGENTS.md](../AGENTS.md) | Repository rules for AI coding agents. |

## Documentation Rules

- Use English for all repository documentation and comments.
- Keep one canonical explanation per topic. Summaries should link to the canonical document instead of copying parameter tables or environment-variable lists.
- When changing a public contract, update the matching document in the same change:
  - CLI command or flag → `cli.md`
  - MCP tool, prompt, resource, or payload → `mcp-tools.md`
  - YAML rule or field → `rules-format.md`
  - preset or threshold → `presets.md`
  - plugin interface or packaging → `plugins.md`
- Code-level `[Description]` attributes and `archlens --help` are concise surfaces; the Markdown files above are the detailed references.
- Keep links relative and verify them before committing.

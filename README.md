# ArchLens

**ArchLens** is an open-source, agent-friendly C#/.NET architecture analysis engine built on **Roslyn**. It exposes compact structured tools over **MCP (Model Context Protocol)** and a **CLI**, and works as a deterministic architecture gate in CI.

ArchLens gives AI coding agents architectural visibility similar to NDepend, but open-source, extensible, and designed for LLM context budgets.

---

## What You Get

- **Roslyn and IL extraction** — semantic analysis (including compiled source-generator output and Razor trees) for solutions and projects, plus a fast compiled `.dll`/`.pdb` reader. See [docs/architecture.md](docs/architecture.md).
- **Declarative rules and presets** — layer boundaries (including external packages/BCL), cycles, metrics, god classes, multi-container DI captive dependencies, naming, dead code, and slice isolation. See [docs/rules-format.md](docs/rules-format.md) and [docs/presets.md](docs/presets.md).
- **Git-aware hotspots and API diffs** — churn × complexity risk, Cobertura/OpenCover coverage hotspots, and public API breaking-change diffs with CI gating. See [docs/cli.md](docs/cli.md).
- **MCP server and CLI** — 13 focused MCP tools for LLM coding agents and a CLI with text, JSON, SARIF, HTML reports, baselines, `--verbose` timings, and git-ref diffs. See [docs/mcp-tools.md](docs/mcp-tools.md) and [docs/cli.md](docs/cli.md).
- **Plugins** — opt-in custom rules, metrics, and entry-point detectors from `.archlens/plugins/*.dll`. See [docs/plugins.md](docs/plugins.md).
- **Agent workflow support** — MCP `initialize` instructions, `archlens init --agent` for `AGENTS.md`, prompts, and resources. See [docs/agent-workflow.md](docs/agent-workflow.md).

---

## Quick Start

Requires the [.NET 11 SDK](https://dotnet.microsoft.com/) to build from source (the .NET 11 runtime is enough for published global tools).

```bash
# Install global tools
dotnet tool install -g ArchLens.Cli
dotnet tool install -g ArchLens.Mcp

# Initialize config + AGENTS.md workflow and run checks
archlens init . --agent
archlens overview .
archlens check .
```

Add the MCP server to your client configuration (Claude Code, Cursor, Antigravity, VS Code Copilot, and others):

```json
{
  "mcpServers": {
    "archlens": {
      "command": "archlens-mcp"
    }
  }
}
```

For building from source, running `archlens-mcp` from a checkout, local packing, and optional plugin flags, see [docs/getting-started.md](docs/getting-started.md).

> **Plugin security:** repository plugins are disabled by default and are **not sandboxed**. See [docs/plugins.md](docs/plugins.md#security-and-trust-model).

---

## Documentation

The complete documentation index and canonical ownership table live in [docs/README.md](docs/README.md):

- [Getting started](docs/getting-started.md) — installation, source builds, MCP client setup.
- [CLI reference](docs/cli.md) — commands, flags, exit codes, baselines, diffs.
- [MCP tools](docs/mcp-tools.md) — tools, prompts, resources, payloads.
- [Rules format](docs/rules-format.md) and [presets](docs/presets.md) — `.archlens.yaml` and built-in packs.
- [Architecture](docs/architecture.md) and [plugins](docs/plugins.md) — layering, caching, benchmarks, extensions.

---

## Contributing and License

Contributions are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md) and [SECURITY.md](SECURITY.md).

ArchLens is released under the MIT License. See [LICENSE](LICENSE).

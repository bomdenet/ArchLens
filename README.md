# ArchLens

**ArchLens** is an open-source, agent-friendly C#/.NET architecture analysis engine built on **Roslyn**. It exposes compact structured tools over **MCP (Model Context Protocol)** and a **CLI**, and works as a deterministic architecture gate in CI.

ArchLens gives AI coding agents architectural visibility similar to NDepend, but open-source, extensible, and designed for LLM context budgets.

---

## What You Get

- **Roslyn and IL extraction** — semantic analysis for solutions and projects, plus a fast compiled `.dll`/`.pdb` reader for overviews and dependency maps. See [docs/architecture.md](docs/architecture.md).
- **Declarative architecture rules and presets** — layer boundaries, cycles, metrics, god classes, DI captive dependencies, naming, dead code, and slice isolation. See [docs/rules-format.md](docs/rules-format.md) and [docs/presets.md](docs/presets.md).
- **A focused MCP toolset** — overview, rules, hotspots, dead code, DI, analyzers, SQL, diagrams, impact, diff, and optional feedback. See [docs/mcp-tools.md](docs/mcp-tools.md).
- **CLI for developers and CI** — text, JSON, SARIF, HTML reports, baselines, and git-ref diffs. See [docs/cli.md](docs/cli.md).
- **Plugins** — custom rules, metrics, and entry-point detectors loaded from `.archlens/plugins/*.dll` behind an explicit opt-in. See [docs/plugins.md](docs/plugins.md).
- **Agent workflow support** — MCP initialize instructions, `archlens init --agent` for `AGENTS.md`, prompts, resources, a recommended workflow, and an optional feedback loop. See [docs/agent-workflow.md](docs/agent-workflow.md) and [docs/feedback.md](docs/feedback.md).

---

## Quick Start

### Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/) for building from source; the .NET 11 runtime is enough to run the published global tools.

### Install as a .NET Global Tool

```bash
dotnet tool install -g ArchLens.Cli
dotnet tool install -g ArchLens.Mcp
```

### Build and Test from Source

```bash
dotnet build ArchLens.slnx
dotnet test ArchLens.slnx
```

### First CLI Run

```bash
archlens init . --agent
archlens overview .
archlens suggest-config .
archlens check .
```

`init --agent` creates `.archlens.yaml` when missing and adds a managed ArchLens section to `AGENTS.md` so coding agents know when to call `overview`, `impact`, `check_rules`, and `diff`. Rerunning it keeps an existing config unless `--force` is passed.

When run from a source checkout, replace `archlens` with:

```bash
dotnet run --project src/ArchLens.Cli -- <command> <path>
```

### Configure the MCP Server

Add ArchLens to your MCP client configuration (Claude Code, Cursor, Antigravity, VS Code Copilot, and other MCP clients):

```json
{
  "mcpServers": {
    "archlens": {
      "command": "archlens-mcp"
    }
  }
}
```

For a source checkout, build the server first and point the client at the built DLL rather than using `dotnet run` inside the MCP stdio process. See [docs/getting-started.md](docs/getting-started.md#running-the-mcp-server-from-source).

> **Plugin security:** repository plugins are disabled by default. Enable them only for trusted code with `archlens-mcp --allow-plugins` or `ARCHLENS_ALLOW_PLUGINS=1`. The collectible `AssemblyLoadContext` isolates loading and identity; it is **not** a sandbox. See [docs/plugins.md](docs/plugins.md#security-and-trust-model).

> **Feedback:** the optional `give_feedback` MCP tool sends sanitized reports to the shared intake by default. Set `ARCHLENS_FEEDBACK_MODE=off` to disable it. See [docs/feedback.md](docs/feedback.md).

---

## Documentation

| Document | Contents |
| :--- | :--- |
| [docs/getting-started.md](docs/getting-started.md) | Installation, source checkout, first run, MCP client setup. |
| [docs/cli.md](docs/cli.md) | CLI commands, flags, output formats, exit codes, baselines. |
| [docs/mcp-tools.md](docs/mcp-tools.md) | MCP tool reference, prompts, resources, common parameters. |
| [docs/rules-format.md](docs/rules-format.md) | `.archlens.yaml` schema, rule types, globs, acknowledgements. |
| [docs/presets.md](docs/presets.md) | Built-in presets, aliases, `init`, `suggest-config`, thresholds. |
| [docs/architecture.md](docs/architecture.md) | Layering, canonical `CodeGraph`, extension points, caching. |
| [docs/plugins.md](docs/plugins.md) | Plugin authoring, packaging, security, and guardrails. |
| [docs/feedback.md](docs/feedback.md) | `give_feedback` delivery, environment variables, proxy contract. |
| [docs/agent-workflow.md](docs/agent-workflow.md) | Recommended MCP workflow for coding agents. |
| [docs/README.md](docs/README.md) | Documentation index and ownership notes. |
| [AGENTS.md](AGENTS.md) | Repository rules for AI coding agents. |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Build, test, docs, and versioning policy for contributors. |

---

## Contributing and License

Contributions are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) before opening a pull request.

ArchLens is released under the MIT License. See [LICENSE](LICENSE).

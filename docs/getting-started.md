# Getting Started

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/) for building from source.
- The .NET 11 runtime is enough to run the published global tools, but the SDK is recommended for local development and plugin builds.

## Install the Global Tools

```bash
dotnet tool install -g ArchLens.Cli
dotnet tool install -g ArchLens.Mcp
```

Verify the CLI:

```bash
archlens --version
archlens --help
```

## Build from Source

```bash
dotnet build ArchLens.slnx
dotnet test ArchLens.slnx
```

Run the CLI from the checkout:

```bash
dotnet run --project src/ArchLens.Cli -- overview .
dotnet run --project src/ArchLens.Cli -- suggest-config .
dotnet run --project src/ArchLens.Cli -- check .
```

To install local builds as global tools:

```bash
dotnet pack src/ArchLens.Cli -c Release -o artifacts/nupkgs
dotnet pack src/ArchLens.Mcp -c Release -o artifacts/nupkgs
dotnet tool install -g --add-source artifacts/nupkgs ArchLens.Cli
dotnet tool install -g --add-source artifacts/nupkgs ArchLens.Mcp
```

## Configure MCP

Add ArchLens to your MCP client configuration:

```json
{
  "mcpServers": {
    "archlens": {
      "command": "archlens-mcp"
    }
  }
}
```

If the global tool is not on the client's `PATH`, use the full path to `archlens-mcp` (on Windows, `archlens-mcp.exe`).

### Running the MCP Server from Source

For a source checkout, build the server first:

```bash
dotnet build src/ArchLens.Mcp/ArchLens.Mcp.csproj -c Release
```

Then point the client at the built DLL instead of using `dotnet run` inside the MCP stdio process:

```json
{
  "mcpServers": {
    "archlens": {
      "command": "dotnet",
      "args": [
        "C:\\path\\to\\ArchLens\\src\\ArchLens.Mcp\\bin\\Release\\net11.0\\ArchLens.Mcp.dll"
      ]
    }
  }
}
```

> **Why not `dotnet run`?** The MCP server speaks JSON-RPC over stdout. `dotnet run` can write build/MSBuild output to stdout before the server starts, which corrupts the protocol stream. Build first, then run the DLL, or use `dotnet run --no-build` only after a successful build.

## Optional Configuration

### Plugins

Repository plugins are disabled by default. Enable them only for trusted code:

```json
{
  "mcpServers": {
    "archlens": {
      "command": "archlens-mcp",
      "args": ["--allow-plugins"]
    }
  }
}
```

You can also use `--plugins <dir>` or set `ARCHLENS_ALLOW_PLUGINS=1`. The collectible `AssemblyLoadContext` is not a sandbox. See [docs/plugins.md](plugins.md#security-and-trust-model).

### Feedback

Feedback is enabled by default and goes to the shared intake without requiring a token. Disable it with:

```json
{
  "mcpServers": {
    "archlens": {
      "command": "archlens-mcp",
      "env": {
        "ARCHLENS_FEEDBACK_MODE": "off"
      }
    }
  }
}
```

See [docs/feedback.md](feedback.md) for `outbox` mode, GitHub PAT delivery, and proxy configuration.

## First Useful Calls

```bash
# Generate .archlens.yaml and add ArchLens guidance to AGENTS.md
archlens init . --agent

# Solution map
archlens overview .

# Infer .archlens.yaml
archlens suggest-config .

# Check rules
archlens check .

# Top god-class candidates
archlens hotspots . --by god_class --top 10

# Save and compare a baseline
archlens baseline .
archlens diff . --git-ref main --fail-on-new-errors
```

`archlens init . --agent` is safe to rerun in an existing repository. It writes a managed block between `<!-- archlens:begin -->` and `<!-- archlens:end -->`, preserves hand-written instructions, and leaves an existing `.archlens.yaml` unchanged unless you pass `--force`. See [the CLI reference](cli.md#agent-bootstrap).

## Next Steps

- [CLI reference](cli.md)
- [MCP tool reference](mcp-tools.md)
- [Rules and presets](rules-format.md)
- [Architecture](architecture.md)

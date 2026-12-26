# Security Policy

## Supported Versions

Security fixes are applied to the current `0.27.x` line. Older versions may not receive fixes.

## Reporting a Vulnerability

Please do not open a public issue for a security vulnerability. Use the repository's **GitHub Security Advisories** feature to report it privately to the maintainers.

Include:

- Affected version and component (CLI, MCP server, extractor, rule engine, or plugin loader).
- Reproduction steps or a minimal proof of concept.
- Impact and any known mitigations.

## Plugin Trust Model

Repository plugins in `.archlens/plugins/*.dll` are **disabled by default**. Opt in only for trusted sources via `--allow-plugins`, `ARCHLENS_ALLOW_PLUGINS=1`, `--plugins <dir>`, or `ARCHLENS_PLUGINS_DIR`. The collectible `AssemblyLoadContext` is **not a sandbox**, and unmanaged DLL loading is disabled by default. See [docs/plugins.md](docs/plugins.md#security-and-trust-model) for the full trust model.

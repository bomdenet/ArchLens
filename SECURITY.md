# Security Policy

## Supported Versions

Security fixes are applied to the current `0.16.x` line. Older versions may not receive fixes.

## Reporting a Vulnerability

Please do not open a public issue for a security vulnerability. Use the repository's **GitHub Security Advisories** feature to report it privately to the maintainers.

Include:

- Affected version and component (CLI, MCP server, extractor, rule engine, or plugin loader).
- Reproduction steps or a minimal proof of concept.
- Impact and any known mitigations.

## Plugin Trust Model

Repository plugins in `.archlens/plugins/*.dll` are **disabled by default**. Loading is enabled by `--allow-plugins`, `ARCHLENS_ALLOW_PLUGINS=1`, an explicit `--plugins <dir>`, or the MCP `ARCHLENS_PLUGINS_DIR` environment variable. An explicit plugin directory is treated as opt-in.

The collectible `AssemblyLoadContext` provides isolation for loading, unloading, and interface identity. It is **not a sandbox**. An opted-in plugin runs as trusted code with the same process privileges as ArchLens. Do not enable repository plugins from untrusted sources.

Unmanaged DLL loading is disabled by default in the plugin loader.

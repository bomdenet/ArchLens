# Security Policy

## Supported Versions

Security fixes are applied to the current `0.16.x` line. Older versions may not receive fixes.

## Reporting a Vulnerability

Please do not open a public issue for a security vulnerability. Use the repository's **GitHub Security Advisories** feature to report it privately to the maintainers.

Include:

- Affected version and component (CLI, MCP server, extractor, rule engine, plugin loader, or feedback transport).
- Reproduction steps or a minimal proof of concept.
- Impact and any known mitigations.

## Plugin Trust Model

Repository plugins in `.archlens/plugins/*.dll` are **disabled by default**. Loading is enabled by `--allow-plugins`, `ARCHLENS_ALLOW_PLUGINS=1`, an explicit `--plugins <dir>`, or the MCP `ARCHLENS_PLUGINS_DIR` environment variable. An explicit plugin directory is treated as opt-in.

The collectible `AssemblyLoadContext` provides isolation for loading, unloading, and interface identity. It is **not a sandbox**. An opted-in plugin runs as trusted code with the same process privileges as ArchLens. Do not enable repository plugins from untrusted sources.

Unmanaged DLL loading is disabled by default in the plugin loader.

## Feedback Data

`give_feedback` sanitizes credentials, user paths, and HTML comments before delivery, but sanitization is a guard against mistakes, not a data-loss-prevention system. Issue bodies are public when delivered to GitHub Issues. Do not include secrets, customer data, or proprietary source in feedback reports.

The shared feedback intake is an unauthenticated issue-creation path. Proxy operators should apply their own spam controls; see [docs/feedback.md](docs/feedback.md#proxy-contract-archlens_feedback_url).

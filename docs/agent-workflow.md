# Recommended Agent Workflow

This is the lightweight workflow for coding agents using the ArchLens MCP server. The tool parameter reference is in [docs/mcp-tools.md](mcp-tools.md); the built-in prompts encode the same sequence with more detailed instructions.

The server also sends these triggers in the MCP `initialize` instructions. Run `archlens init . --agent` to put the same workflow into the repository's `AGENTS.md`, which is the instruction channel agents read before they start work. See [the CLI reference](cli.md#agent-bootstrap).

## 1. Orient

- Call `overview` for projects, references, namespace/cycle counts, and `loadStatus`.
- If the repository has no `.archlens.yaml`, call `suggest_config` and review the inferred preset, layers, and thresholds.
- If `loadStatus` is degraded, fix restore/build errors before trusting rule or metric results. A `check_rules` response with `partial: true` is not a clean pass; `skippedDegradedProjects` lists the excluded projects.

## 2. Diagnose

- Call `check_rules` with the discovered or selected policy.
- Call `analyzers` with `profile: "architectural"` for curated Roslyn diagnostics.
- Call `hotspots` with `sortBy: "god_class"`, `"cognitive"`, and `"lcom4"` to find high-value refactoring targets.
- Call `di_analysis` on source targets to find captive dependencies and unnecessary single-implementation interfaces.
- Call `dead_code` with `scope: "type"` and `scope: "method"` to find unreachable code; review `testOnlyCandidates` before deleting anything.

## 3. Plan a Refactoring

Before editing a core type, interface, or namespace:

- Call `inspect_symbol` for `metrics`, `methods`, `lcom4Clusters`, and incident edges.
- Call `impact` to measure the blast radius.
- For cycles, use `dependency_graph` to inspect the namespace path, then `inspect_symbol` on the concrete types at the cycle edges.

## 4. Verify

After edits, call `diff` (optionally with `gitRef: "HEAD"` or `"main"`) and check:

- `diff.cycleCountDelta <= 0`
- `diff.violationCountDelta <= 0`
- `diff.newViolations` is empty
- `diff.loadStatus.degraded` is absent or false; a partial comparison is not a clean result

If the change is a refactoring with an expected cycle reduction, `cycleCountDelta < 0` is the success criterion for that cycle.

## 5. Report Friction

When a tool returns a wrong or confusing payload, silently drops a parameter, or errors out, call `give_feedback` with the exact call and the observed versus expected result.

Reports go to the shared intake by default and need no token. With `ARCHLENS_FEEDBACK_MODE=off`, the tool is hidden from `tools/list` and calls are rejected, so there is nothing to send. See [docs/feedback.md](feedback.md).

## Built-in Prompts

| Prompt | Use it for |
| :--- | :--- |
| `audit-architecture` | Full architectural audit and remediation plan. |
| `plan-layer-refactoring` | Safe, incremental cycle/layer refactoring plan. |
| `review-pr-architecture` | PR/branch review against a baseline or git ref. |
| `investigate-dead-code` | Dead-code triage before deletion. |

## See Also

- [MCP tools](mcp-tools.md)
- [CLI reference](cli.md)
- [Rules and presets](rules-format.md)
- [Feedback](feedback.md)

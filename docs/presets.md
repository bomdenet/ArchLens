# Built-in Presets and Configuration Inference

ArchLens ships six calibrated architecture presets. A preset is a ready-to-run rule pack; it does not replace project-specific rules.

- `preset: clean-architecture` selects one preset.
- `presets: [clean-architecture, ddd]` combines several presets.
- CLI `--preset` accepts a comma-separated list.
- Rule override and ID-collision semantics are in [rules-format.md](rules-format.md#rule-precedence).

For rule syntax and acknowledgements, see [docs/rules-format.md](rules-format.md).

---

## Preset Catalog

| Preset | Aliases | Best For | Main Guards |
| :--- | :--- | :--- | :--- |
| `clean-architecture` | `clean`, `onion` | Layered Domain / Application / Infrastructure / Presentation applications. | Domain and Application dependency direction, project and cross-project namespace cycles, captive DI, cognitive complexity, LCOM4. |
| `vertical-slice` | `vsa`, `slices` | Feature-sliced applications (`*.Features/Pages/Endpoints.<Slice>.*`). | Slice isolation, shared/common kernel boundaries, namespace cycles, captive DI, handler cognitive complexity. |
| `modular-monolith` | `modular`, `modules` | Module-isolated monoliths (`*.Modules.<Module>.*`). | Module boundary isolation, shared/building-block boundaries, project and namespace cycles, captive DI. |
| `ddd` | `domain-driven-design` | Domain-centric applications with aggregates and repositories. | Domain isolation, `I*` repository interfaces, namespace cycles, captive DI, LCOM4, constructor-parameter bloat. |
| `library` | `lib`, `sdk`, `nuget` | Reusable NuGet packages, SDKs, and class libraries. | Namespace cycles, cognitive complexity, god classes, LCOM4, `I*` interfaces; no vacuous app-layer rules. |
| `minimal` | `min`, `basic` | Small or flat applications without formal layers. | Namespace cycles, cognitive complexity, god classes, captive DI. |

## Calibrated Thresholds

The thresholds below apply **where the preset defines that metric**. A preset that does not list a metric does not enforce it.

| Preset | Cognitive Complexity | LCOM4 | Constructor Params | God Class |
| :--- | :--- | :--- | :--- | :--- |
| `clean-architecture` | max method `30` | `3` | — | — |
| `vertical-slice` | max method `30` (handlers/endpoints) | — | — | — |
| `modular-monolith` | — | — | — | — |
| `ddd` | — | `3` (domain types) | `8` | — |
| `library` | max method `30` | `3` | — | `600` LOC / `80` total CC / `25` Ce, all 3 conditions |
| `minimal` | max method `30` | — | — | `600` LOC / `80` total CC / `25` Ce, all 3 conditions |

`max_metric` defaults and `god_class` defaults differ from the preset overrides: a standalone `god_class` rule defaults to `500/50/20` with `min_conditions: 3`. See [docs/rules-format.md](rules-format.md#god_class).

---

## Layer Aliases

When `layers:` is omitted, presets recognize these namespace segments automatically. Explicit `layers:` entries override the aliases.

| Layer | Recognized segments |
| :--- | :--- |
| `domain` | `Domain`, `Core`, `ApplicationCore`, `Model`, `Models`, `Entities` |
| `application` | `Application`, `UseCases`, `AppServices` |
| `infrastructure` | `Infrastructure`, `Persistence`, `Data`, `Storage`, `Adapters`, `Clients`, `External` |
| `presentation` | `Presentation`, `Web`, `Api`, `PublicApi`, `WebApi`, `App`, `Ui`, `Shell`, `Cli`, `Host`, `Server`, `Bot`, `Endpoints`, `Pages`, `Mcp` |
| `features` | `Features`, `Pages`, `Endpoints` |

Presets adapt to explicit layer mappings. For example, a two-tier layout that intentionally has no separate Application layer will not produce a vacuous Application rule.

---

## YAML Example

```yaml
version: 1
preset: clean-architecture
root_namespace: "MyApp"

layers:
  domain: ["MyApp.Core.*", "MyApp.Models.*"]
  application: ["MyApp.UseCases.*", "MyApp.Services.*"]
  infrastructure: ["MyApp.Data.*", "MyApp.Adapters.*"]
  presentation: ["MyApp.Web.*", "MyApp.Host.*"]

exclude:
  - "*.Generated.*"

rules:
  - id: ORG-001
    name: Keep handlers concrete
    severity: warning
    type: naming_convention
    target: "MyApp.UseCases.*"
    type_kind: class
    pattern: "*Handler"
```

---

## CLI Commands

### List presets

```bash
archlens presets
archlens presets --json
```

### Infer a configuration

```bash
archlens suggest-config .
archlens suggest-config . --json
archlens suggest-config . --output .archlens.suggested.yaml
```

`suggest-config` inspects solution topology (projects, namespace DAG, vendored code, P95 cognitive complexity). With `--json` it returns `rootNamespace`, `recommendedPreset`, concrete `layers`, `excludePatterns`, calibrated thresholds, the generated YAML, and a rationale; without `--json` it prints the generated YAML.

### Create `.archlens.yaml`

```bash
archlens init .
archlens init . --stdout
archlens init . --preset library
archlens init . --template-only --preset library
archlens init . --root-namespace MyApp --force
archlens init . --output configs/.archlens.yaml
archlens init . --agent
```

All `init` flags are documented in [cli.md](cli.md#configuration-and-workflow). `init` refuses to overwrite an existing `.archlens.yaml` without `--force` and exits with code `2`, except when `--agent` can update only `AGENTS.md` and leave the existing config untouched. See [Agent Bootstrap](cli.md#agent-bootstrap).

---

## See Also

- [Rule format](rules-format.md)
- [CLI reference](cli.md)
- [MCP `suggest_config` tool](mcp-tools.md#suggest_config)

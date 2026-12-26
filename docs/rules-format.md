# Declarative Rules Format (`.archlens.yaml`)

ArchLens reads declarative architecture rules from `.archlens.yaml` (or `.archlens.yml`). Discovery is used when no explicit rules file or preset is selected; the MCP tools use the same discovery through `rulesPath`/`preset`. A file may live at the repository root or in an ancestor directory; discovery stops at the repository root (the directory containing `.git`). `.archlens.yaml` and `.archlens.yml` are equivalent; `archlens.yaml` and `archlens.yml` are also discovered.

For command-line selection, see [CLI rules discovery](cli.md#rules-discovery); MCP selection is documented in [MCP `check_rules`](mcp-tools.md#check_rules).

For built-in presets, aliases, `init`, and `suggest-config`, see [docs/presets.md](presets.md).

---

## Minimal Configuration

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

acknowledge:
  - symbol: "MyApp.Legacy.ScriptRunner"
    reason: "Invoked dynamically via reflection from external CLI scripts"

rules:
  - id: CUSTOM-001
    name: Keep classes cohesive
    severity: warning
    type: max_metric
    metric: lcom4
    threshold: 3
```

---

## Top-Level Keys

| Key | Shape | Purpose |
| :--- | :--- | :--- |
| `version` | integer | Schema version. Only `1` is accepted. Defaults to `1` when omitted. |
| `preset` | scalar | One built-in preset ID or alias. |
| `presets` | list | Multiple built-in preset IDs/aliases. A scalar value is rejected; use a YAML list. |
| `root_namespace` | scalar | Namespace prefix used by preset layer rules. |
| `layers` | map of `layer: string-or-list` | Custom layer-to-namespace mapping. The built-in layer aliases apply when this key is omitted. |
| `exclude` | list | Global glob exclusions applied to most rule types (not `no_cycles`). A scalar value is rejected. |
| `acknowledge` | list of objects | Intentional dead-code symbols. Each entry requires `symbol`; `reason` is recommended. |
| `rules` | list of rule objects | Custom rules, merged with any selected presets. |

## Rule Precedence

- When a configuration file and one or more presets are active together, the file's rules merge with the preset rules.
- A custom rule with the same ID and type as a preset rule overrides the preset rule; a different type with the same ID is rejected.
- The CLI flag syntax for selecting a file or presets is in [CLI rules discovery](cli.md#rules-discovery).

---

## Value Shapes (Important)

The parser is forgiving only where a field is declared as a string-or-list. This is the actual shape of the YAML fields:

| Shape | Fields |
| :--- | :--- |
| **Scalar or list** | `to`, `allow`, `exclude_from`, `from_projects`, `to_projects`, `exclude_from_projects`, and each value inside `layers:` |
| **Scalar only** | `from`, `from_project`, `to_project`, `exclude_from_project`, `preset`, `root_namespace`, `target`, `pattern`, `scope`, `metric`, `segment`, `type_kind`, `profile` |
| **List only** | `exclude`, `presets`, `acknowledge`, `rules` |
| **Not exposed in YAML** | `exclude_to` — the rule engine has an internal target-exclusion used by presets, but the YAML parser rejects this key. Use a more specific `to` pattern instead; `exclude_from` only excludes sources. |

Examples:

```yaml
# Valid: to accepts a scalar
to: "MyApp.Data.*"
```

```yaml
# Valid: to accepts a list
to: ["MyApp.Data.*", "MyApp.Web.*"]
```

```yaml
# Valid: allow and exclude_from accept a scalar or a list
allow: "MyApp.Domain.*"
exclude_from: "MyApp.Domain.Bootstrap.*"
```

```yaml
# Valid: project lists accept a scalar or a list
from_projects: "MyApp.Domain"
to_projects: ["MyApp.Data", "MyApp.Web"]
```

```yaml
# Invalid: from is a single string
from: ["MyApp.Domain.*", "MyApp.Core.*"]

# Invalid: exclude and presets are lists
exclude: "*.Generated.*"
presets: clean-architecture
```

---

## Common Rule Fields

Every entry under `rules:` supports:

| Field | Default | Notes |
| :--- | :--- | :--- |
| `id` | `RULE-001`, `RULE-002`, ... | Must be unique within the file. A custom rule with the same ID and type as a preset rule overrides that preset rule; a different type with the same ID is rejected. |
| `name` | same as `id` | Human-readable rule name. |
| `description` | empty | Optional explanation shown in reports. |
| `severity` | `error` | `error`, `warning`/`warn`, or `info`/`information`/`note`. |
| `type` | required | One of the rule types below. |

---

## Rule Types

### `forbid_dependency`

Forbids types (or project references) matching the source selector from depending on the target selector.

| Field | Required | Notes |
| :--- | :--- | :--- |
| `from` | one source selector | Type/namespace glob; scalar only. |
| `from_project` / `from_projects` | one source selector | Project glob(s); scalar or list. |
| `to` | one target selector | Type/namespace glob(s); scalar or list. |
| `to_project` / `to_projects` | one target selector | Project glob(s); scalar or list. |
| `exclude_from` | no | Source type/namespace exclusions; scalar or list. |
| `exclude_from_project` / `exclude_from_projects` | no | Source project exclusions; scalar or list. |
| `exclude` | — | **Per-rule exclusions are not supported** for this rule type. Use `exclude_from` instead; top-level `exclude:` is still applied as source exclusions. |

Internal edges where both source and target match the same forbidden pattern are excluded, so a layer rule does not flag dependencies inside the layer. Project-reference edges are checked separately.

Dependencies on types outside the analyzed solution (BCL, NuGet packages, and other referenced assemblies) are matched against `to` using their fully qualified type names, so rules can forbid external packages or namespaces such as `Microsoft.EntityFrameworkCore.*`, `Newtonsoft.Json.*`, or `System.Net.Http.*`. Closed generic external types are normalized to arity placeholders (for example `System.Collections.Generic.Dictionary<T1, T2>` and `System.Collections.Generic.List<T>`), so target patterns should match the open generic type name. External dependencies are not filtered by `to_project` and are reported with `targetNodeId` omitted. Trivial BCL primitives/object/array/value-type types, common BCL delegate targets (such as `System.Action`/`System.Func` and BCL event-handler delegates), and compiler-generated plumbing are excluded consistently by both extractors; attribute argument types and generic constraints (including method generic parameters) are included by both backends.

```yaml
- id: ARCH-001
  name: Domain must not depend on Infrastructure
  severity: error
  type: forbid_dependency
  from: "MyApp.Domain.*"
  from_project: "MyApp.Domain"
  exclude_from:
    - "MyApp.Domain.Bootstrap.*"
  exclude_from_projects:
    - "MyApp.Tests.*"
  to:
    - "MyApp.Infrastructure.*"
    - "MyApp.Web.*"
  to_projects:
    - "MyApp.Infrastructure"
```

### `allow_only_dependencies`

Allows types matching the source selector to depend only on themselves and the patterns in `allow`.

| Field | Required | Notes |
| :--- | :--- | :--- |
| `from` | one source selector | Type/namespace glob; scalar only. |
| `from_project` / `from_projects` | one source selector | Project glob(s); scalar or list. |
| `allow` | yes | Allowed dependency patterns; scalar or list. |
| `exclude` / `exclude_from` | — | **Not supported** for this rule type. Narrow `from` or use `forbid_dependency` instead. |

Self-layer and same-project dependencies are allowed so the rule does not require a type to depend on itself.

```yaml
- id: ARCH-002
  name: Application may only depend on Domain
  severity: error
  type: allow_only_dependencies
  from: "MyApp.Application.*"
  from_project: "MyApp.Application"
  allow:
    - "MyApp.Domain.*"
```

### `no_cycles`

Forbids dependency cycles at the selected scope.

| Field | Default | Notes |
| :--- | :--- | :--- |
| `scope` | `namespace` | `project`, `namespace`, `type`, or `method`. |
| `target` | all | Optional namespace/type glob limiting the cycle search. |
| `cross_project_only` | `false` | For namespace scope, report only cycles spanning projects. |
| `include_migrations` | `false` | Include EF Core migration namespaces; migrations are excluded by default. |
| `include_parent_child` | `false` | Include pure parent-child chains such as `A <-> A.Sub`; they are excluded by default. |

Suppressed cycles are reported separately (`suppressedCycles` in `check_rules` and `dependency_graph`) instead of being silently dropped.

```yaml
- id: ARCH-003
  name: No namespace cycles
  severity: error
  type: no_cycles
  scope: namespace
  target: "MyApp.*"
  cross_project_only: false
  include_migrations: false
  include_parent_child: false
```

### `max_metric`

Enforces a numeric threshold on a type or method metric.

| Field | Default | Notes |
| :--- | :--- | :--- |
| `metric` | required | See the metric table below. |
| `threshold` | required | Finite number. A violation is reported when the measured value is strictly greater than the threshold. |
| `scope` | `type` | `type` or `method`. `lcom4` and `constructor_params` are type-only. |
| `target` | all | Optional type/method glob. |
| `exclude` | empty | Additional exclusions; list only. |
| `include_ef_and_generated` | `false` | Set to `true` to include EF migrations, generated code, XAML/Razor classes, and data containers that are normally excluded from noise metrics. Alias: `include_generated_or_ef`. Deprecated alias: `include_infrastructure`. |
| `acknowledge` | empty | Rule-level acknowledgements; see below. |

| Metric | Meaning |
| :--- | :--- |
| `max_method_cyclomatic_complexity` (alias `cyclomatic_complexity`) | Highest cyclomatic complexity of a single method. In `hotspots`/SQL, `cyclomaticComplexity` is the type **total**; use `total_cyclomatic_complexity` to threshold the total. |
| `total_cyclomatic_complexity` | Sum of cyclomatic complexity across the type's methods. |
| `max_method_cognitive_complexity` (alias `cognitive_complexity`) | Highest cognitive complexity of a single method. |
| `total_cognitive_complexity` | Sum of cognitive complexity across the type's methods. |
| `lcom4` | Lack of Cohesion of Methods 4. `>= 2` indicates a type that can be split into independent responsibilities. Type scope only. |
| `efferent_coupling` (alias `ce`) | Outgoing dependencies on solution types. |
| `afferent_coupling` (alias `ca`) | Incoming dependencies from solution types. |
| `instability` | Robert C. Martin instability index (`0.0`–`1.0`). |
| `line_count` (alias `loc`) | Source line count. |
| `constructor_params` | Maximum constructor parameter count. Excludes pure data/DTO records and classes without methods by default. Type scope only. |
| *custom name* | Any metric registered by an `ICustomMetricCalculator` plugin or host registration. |

By default, EF Core migrations, `ModelSnapshot`, `DbContext` (for `lcom4`), XAML classes, Razor components, `*Options` types (for `lcom4`), and `JsonSerializerContext` are excluded from noise metrics. Set `include_ef_and_generated: true` to include them.

> **Backend availability:** `max_method_cognitive_complexity` and `total_cognitive_complexity` require Roslyn source extraction. See [CLI backend caveats](cli.md#backend-caveats).

```yaml
- id: ARCH-004
  name: Limit constructor injection bloat
  severity: warning
  type: max_metric
  metric: constructor_params
  threshold: 8
  target: "MyApp.*"
  include_ef_and_generated: false
  acknowledge:
    - symbol: MyApp.Legacy.ImportService
      reason: Existing integrations share this constructor.
      max_value: 9
```

### `god_class`

Flags a type when at least `min_conditions` of the three thresholds are exceeded. This catches cohesive god classes that `LCOM4` alone would miss.

| Field | Default | Notes |
| :--- | :--- | :--- |
| `max_lines` | `500` | Line count threshold. |
| `max_complexity` | `50` | Total cyclomatic complexity threshold. |
| `max_coupling` | `20` | Efferent coupling (`Ce`) threshold. |
| `min_conditions` | `3` | 1–3 conditions required. |
| `target` | all | Optional type glob. |
| `exclude` | empty | Additional exclusions; list only. |
| `include_ef_and_generated` | `false` | Include EF/generated and other normally excluded types. |
| `acknowledge` | empty | Rule-level acknowledgements with optional limits. |

```yaml
- id: ARCH-009
  name: No god classes
  severity: warning
  type: god_class
  max_lines: 500
  max_complexity: 50
  max_coupling: 20
  min_conditions: 3
  target: "MyApp.*"
  acknowledge:
    - symbol: MyApp.Legacy.ImportService
      reason: The importer will be split after the migration.
      max_lines: 900
      max_complexity: 140
      max_coupling: 35
```

### `naming_convention`

Checks whether a type's short name matches a glob pattern.

| Field | Required | Notes |
| :--- | :--- | :--- |
| `target` | no | Type glob to which the convention applies; defaults to `*`. |
| `pattern` | yes | Short-name glob, for example `I*` or `*Service`. |
| `type_kind` | no | `class`, `interface`, `struct`, `record`, `enum`, or `delegate` (case-insensitive). |
| `exclude` | no | Type exclusions; list only. |

```yaml
- id: ARCH-005
  name: Interfaces must start with I
  severity: warning
  type: naming_convention
  target: "MyApp.*"
  type_kind: Interface
  pattern: "I*"
```

### `no_captive_dependencies`

Forbids DI captive dependencies: `Singleton -> Scoped`, directly or through a `Transient` chain across `Microsoft.Extensions.DependencyInjection`, Scrutor, Autofac, Lamar, Pure.DI, and Jab registrations. The rule has no fields.

```yaml
- id: ARCH-006
  name: No captive DI dependencies
  severity: error
  type: no_captive_dependencies
```

### `no_dead_code`

Flags unreachable types or methods relative to built-in and plugin entry-point detectors.

| Field | Default | Notes |
| :--- | :--- | :--- |
| `scope` | `type` | `type` or `method`. |
| `profile` | `auto` | `auto`, `app`, `lib`, or `strict`. |
| `target` | all | Optional type/method glob. |
| `treat_public_api_as_entry_point` | `true` | Treat public library API as reachable. |
| `exclude` | empty | Type/method exclusions; list only. |
| `acknowledge` | empty | Rule-level dead-code acknowledgements. |

When tests are not included, ArchLens scans test projects for references and separates **test-only** symbols from genuinely unreferenced candidates. Built-in detectors cover `Program.Main`, Blazor `@page`/layouts, compiled Razor and source-generator trees/contracts (`System.Text.Json`, `Riok.Mapperly`, `Refit`, `Mediator`, `Pure.DI`), WPF/XAML/Avalonia/MAUI, ASP.NET controllers and Minimal APIs, EF Core model/snapshot types, MediatR/MassTransit handlers, test frameworks, multi-container DI registrations, and public library APIs.

```yaml
- id: ARCH-007
  name: No dead internal types
  severity: warning
  type: no_dead_code
  scope: type
  profile: auto
  target: "MyApp.*"
  treat_public_api_as_entry_point: true
  acknowledge:
    - symbol: "MyApp.Plugins.*"
      reason: "Loaded via reflection at runtime"
```

### `slice_isolation`

Isolates vertical feature slices or business modules. Cross-slice references are allowed only to the configured contract sub-namespaces.

| Field | Required | Notes |
| :--- | :--- | :--- |
| `segment` | yes | Segment marker such as `Features`, `Pages`, `Endpoints`, or `Modules`. |
| `allow` | no | Allowed contract sub-namespaces; scalar or list. Defaults to `Contracts`, `Public`, `IntegrationEvents`, `Abstractions`. |
| `exclude` | no | Type exclusions; list only. |

```yaml
- id: ARCH-008
  name: Isolate business modules
  severity: error
  type: slice_isolation
  segment: Modules
  allow:
    - Contracts
    - Public
    - IntegrationEvents
    - Abstractions
```

---

## Acknowledgements

`acknowledge:` accepts a list of objects, never bare strings.

- **Top-level `acknowledge:`** applies to dead-code reports. Each entry requires `symbol` (a fully qualified name or glob); `reason` is optional but recommended.
- **Rule-level `acknowledge:` on `max_metric`** requires `symbol` and `reason`; `max_value` is an optional inclusive limit. Omit `max_value` to accept the finding at any value.
- **Rule-level `acknowledge:` on `god_class`** requires `symbol` and `reason`; `max_lines`, `max_complexity`, and `max_coupling` are optional inclusive limits. Every supplied limit must pass for the finding to be acknowledged.

Acknowledged findings are reported separately (`acknowledgedViolations` or `acknowledgedDeadCode`) and are excluded from severity counts and CI gates.

---

## Globs and Exclusions

- `*` matches any sequence of characters, including namespace dots.
- `?` matches any single character.
- Bracket expressions (`[` and `]`) are not supported and are rejected as invalid globs.
- Matching is case-insensitive.
- Top-level `exclude:` applies to `forbid_dependency`, `allow_only_dependencies`, `max_metric`, `god_class`, `naming_convention`, `slice_isolation`, and `no_dead_code`. It does not apply to `no_cycles`.

---

## See Also

- [Presets and topology inference](presets.md)
- [CLI commands and exit codes](cli.md)
- [MCP rule tools](mcp-tools.md#check_rules)
- [Custom metrics and rules via plugins](plugins.md)

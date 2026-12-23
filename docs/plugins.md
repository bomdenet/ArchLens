# ArchLens Plugin Authoring Guide

ArchLens discovers plugins in `.archlens/plugins/*.dll` (or an explicit `--plugins <dir>` directory) and loads them in isolated, collectible `AssemblyLoadContext` instances without locking the DLL files on disk.

Repository plugins are **disabled by default**. Enable them explicitly with `--allow-plugins`, `--plugins <dir>` (or `ARCHLENS_PLUGINS_DIR` for the MCP host), or `ARCHLENS_ALLOW_PLUGINS=1`.

> The collectible load context provides loading, unloading, and interface-identity isolation. It is **not a sandbox**. Only opt in to plugins from trusted sources. See [Security and Trust Model](#security-and-trust-model).

---

## Supported Extension Points

Reference `ArchLens.Model` and implement one or more of the three plugin-loadable interfaces:

| Interface | Consumed By | Purpose |
| :--- | :--- | :--- |
| `IArchitectureRule` | `check` / `check_rules`, `diff`, `report`, `batch` | Enforce custom architectural invariants. |
| `ICustomMetricCalculator` | `hotspots`, `check` (`max_metric`), `query` (`custom_metrics`), `inspect` / `inspect_symbol`, `report`, `diff`, `batch` | Compute custom numeric metrics per node. |
| `IEntryPointDetector` | `dead-code` / `dead_code`, `check` (`no_dead_code`), `report`, `diff` | Mark framework/reflection entry points as reachable. |

Other extension points, such as `IRuleSetProvider` (and its optional `IConfigurableRuleSetProvider` capability) and `IPersistentGraphCache` (split into `ISnapshotCache`, `IWatchedRootSnapshotCache`, and `IBaselineSnapshotStore`), are host/DI integrations, not plugin-loadable interfaces. See [docs/architecture.md](architecture.md#extension-points).

---

## Plugin Project Setup

For a plugin kept in this repository, reference `ArchLens.Model` as a project:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>

  <ItemGroup>
    <!-- Private=false + ExcludeAssets=runtime keeps ArchLens.Model out of the plugin output;
         the host shares its ArchLens.Model identity across the AssemblyLoadContext. -->
    <ProjectReference Include="..\path\to\ArchLens.Model\ArchLens.Model.csproj">
      <Private>false</Private>
      <ExcludeAssets>runtime</ExcludeAssets>
    </ProjectReference>
  </ItemGroup>
</Project>
```

For an external plugin, reference the `ArchLens.Model` package or assembly distributed with your ArchLens version instead of a project reference. Keep the plugin target framework compatible with the host (currently `net11.0`).

---

## Copy-Pasteable Starter (`CustomPlugins.cs`)

```csharp
using ArchLens.Model;

namespace MyOrg.ArchLensPlugins;

// 1. Custom Architecture Rule: command/query handlers must be concrete (not abstract).
public sealed class ConcreteHandlersRule : IArchitectureRule
{
    public string Id => "ORG-001";
    public string Name => "Handlers must not be abstract";
    public string Description => "Command/query handlers should be concrete leaf classes.";
    public RuleSeverity Severity => RuleSeverity.Warning;

    public IEnumerable<RuleViolation> Evaluate(
        CodeGraph graph,
        IReadOnlyDictionary<string, NodeMetrics> metrics)
    {
        foreach (var type in graph.GetNodes(NodeKind.Type))
        {
            if (type.Name.EndsWith("Handler", StringComparison.Ordinal) &&
                type.TypeKind == TypeKind.Class &&
                type.IsAbstract)
            {
                yield return new RuleViolation(
                    RuleId: Id,
                    RuleName: Name,
                    Severity: Severity,
                    Message: $"Handler '{type.FullName}' should not be abstract.",
                    NodeId: type.Id,
                    Location: type.Location);
            }
        }
    }
}

// 2. Custom Metric Calculator: fan-out ratio per type
//    (usable in hotspots fields/sortBy and YAML max_metric).
public sealed class FanOutDensityMetric : ICustomMetricCalculator
{
    public string MetricName => "fan_out_per_100_loc";
    public string Description => "Outgoing type dependencies per 100 lines of code.";

    public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var type in graph.GetNodes(NodeKind.Type))
        {
            if (type.LineCount <= 0) continue;
            var outgoingTypes = graph.GetOutgoing(type.Id)
                .Select(e => e.ToId)
                .Where(id => graph.FindNode(id)?.Kind == NodeKind.Type)
                .Distinct(StringComparer.Ordinal)
                .Count();

            result[type.Id] = Math.Round(outgoingTypes * 100.0 / type.LineCount, 2);
        }
        return result;
    }
}

// 3. Custom Entry-Point Detector: treat Hangfire/Quartz job classes as live entry points.
public sealed class BackgroundJobEntryPointDetector : IEntryPointDetector
{
    public string Name => "CustomBackgroundJobs";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph) =>
        node.Kind == NodeKind.Type &&
        node.Name.EndsWith("Job", StringComparison.Ordinal) &&
        !node.IsAbstract;
}
```

`CodeNode` exposes `IsAbstract` and `IsStatic`; it does not expose `IsSealed`. If you need a sealed-class rule, record that fact in `CodeNode.Metadata` from an extractor or use reflection over the loaded assembly in a custom rule.

---

## Build and Run

```bash
# Publish into .archlens/plugins. Use publish, not `dotnet build -o`, so ArchLens.Model.dll
# is not written to the output directory.
dotnet publish MyOrg.ArchLensPlugins.csproj -c Release -o .archlens/plugins

# Evaluate custom rules, metrics, and entry points.
archlens check . --allow-plugins
archlens hotspots . --by fan_out_per_100_loc --allow-plugins
archlens dead-code . --allow-plugins

# Or load from an explicit directory.
archlens check . --plugins ./artifacts/plugins
```

The MCP server accepts the same opt-in flags:

```bash
archlens-mcp --allow-plugins
archlens-mcp --plugins ./artifacts/plugins
```

You can also enforce custom metrics directly in `.archlens.yaml`:

```yaml
rules:
  - id: ORG-METRIC-001
    name: Keep fan-out density bounded
    type: max_metric
    metric: fan_out_per_100_loc
    threshold: 10
    severity: warning
    target: "MyApp.*"
```

See [docs/rules-format.md](rules-format.md#max_metric) for metric semantics and acknowledgement syntax.

---

## Guardrails

- Provide a public parameterless constructor on every exported plugin class. Types without one are skipped with a diagnostic.
- Use a unique rule ID. The CLI/MCP rule-combination step rejects any plugin rule whose ID collides with a loaded YAML or preset rule. (YAML custom rules can override a preset rule of the same type; plugins cannot.) See [rule precedence](rules-format.md#rule-precedence).
- Do not use a reserved built-in metric name. The loader rejects metrics that shadow built-ins.
- Never copy `ArchLens.Model.dll` into `.archlens/plugins/`. The host shares `ArchLens.Model` automatically across the `AssemblyLoadContext`.
- Keep plugin dependencies next to the plugin DLL when they are not host assemblies.
- Unmanaged DLL loading is disabled by default. Do not rely on native libraries unless your host explicitly enables them.
- Prefer `graph.GetNodes(NodeKind.Type)` / `graph.GetNodes(NodeKind.Method)` and `graph.GetOutgoing(id)` / `graph.GetIncoming(id)` for indexed traversal.
- Match the plugin's `ArchLens.Model` version to the host ArchLens version.

---

## Security and Trust Model

- Repository plugins are opt-in; automatic loading is off.
- Opt-in is a trust decision. An enabled plugin can execute arbitrary managed code with the host's privileges.
- The collectible `AssemblyLoadContext` is not a security boundary or sandbox.
- The plugin loader reads assemblies into memory to avoid locking files; it does not inspect or validate plugin behavior.
- Review plugin source and build provenance before enabling a plugin in CI or on a developer machine.

---

## See Also

- [Architecture and extension points](architecture.md#extension-points)
- [Rule format](rules-format.md)
- [MCP tools](mcp-tools.md)
- [Security policy](../SECURITY.md)

# ArchLens Plugin Authoring Guide

ArchLens discovers and loads custom C# plugins from `.archlens/plugins/*.dll` (or an explicit `--plugins <dir>` path) inside isolated, collectible `AssemblyLoadContext` instances without locking the DLL files on disk.

> **Security Opt-In:** Repository plugins are **disabled by default**. Enable them explicitly with `--allow-plugins`, `--plugins <dir>`, or `ARCHLENS_ALLOW_PLUGINS=1`.

---

## Supported Extension Points

Reference `ArchLens.Model` (dependency-free) and implement any of the three public interfaces:

| Interface | Consumed By | Purpose |
| :--- | :--- | :--- |
| `IArchitectureRule` | `check`, `diff`, `report`, `batch` | Enforce custom architectural invariants |
| `ICustomMetricCalculator` | `hotspots`, `check` (`max_metric`), `query` (`custom_metrics`), `inspect`, `report` | Compute custom numeric metrics per node |
| `IEntryPointDetector` | `dead-code`, `check` (`no_dead_code`), `report` | Mark framework/reflection entry points as reachable |

---

## Quick-Start Plugin Project

Create a class library targeting `net11.0` referencing `ArchLens.Model`:

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>

  <ItemGroup>
    <!-- Private=false + ExcludeAssets=runtime ensures the plugin shares the host's ArchLens.Model identity -->
    <ProjectReference Include="..\path\to\ArchLens.Model\ArchLens.Model.csproj">
      <Private>false</Private>
      <ExcludeAssets>runtime</ExcludeAssets>
    </ProjectReference>
  </ItemGroup>
</Project>
```

---

## Copy-Pasteable Starter (`CustomPlugins.cs`)

```csharp
using ArchLens.Model;

namespace MyOrg.ArchLensPlugins;

// 1. Custom Architecture Rule: enforce sealed classes in Application handlers
public sealed class SealedHandlersRule : IArchitectureRule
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

// 2. Custom Metric Calculator: fan-out ratio per type (usable in hotspots & YAML max_metric)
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

// 3. Custom Entry-Point Detector: treat Hangfire/Quartz job classes as live entry points
public sealed class BackgroundJobEntryPointDetector : IEntryPointDetector
{
    public string Name => "CustomBackgroundJobs";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph) =>
        node.Kind == NodeKind.Type &&
        node.Name.EndsWith("Job", StringComparison.Ordinal) &&
        !node.IsAbstract;
}
```

---

## Build & Run

```bash
# Publish into .archlens/plugins (use `dotnet publish`, not `dotnet build -o`, so ArchLens.Model.dll is not written to the output directory)
dotnet publish MyOrg.ArchLensPlugins.csproj -c Release -o .archlens/plugins

# Evaluate custom rules + custom metrics
archlens check . --allow-plugins
archlens hotspots . --by fan_out_per_100_loc --allow-plugins
archlens dead-code . --allow-plugins

# Or load from an explicit directory
archlens check . --plugins ./artifacts/plugins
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

---

## Plugin Authoring Rules & Guardrails

- Provide a public parameterless constructor on every exported plugin class.
- Use unique rule IDs (colliding with a YAML/preset rule ID is rejected) and non-reserved metric names.
- Never copy `ArchLens.Model.dll` into `.archlens/plugins/`; the host shares `ArchLens.Model` automatically across the `AssemblyLoadContext`.
- Prefer `graph.GetNodes(NodeKind.Type)` / `graph.GetNodes(NodeKind.Method)` and `graph.GetOutgoing(id)` / `graph.GetIncoming(id)` for fast indexed traversal.

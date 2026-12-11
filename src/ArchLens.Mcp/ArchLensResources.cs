using System.ComponentModel;
using System.Text;
using ArchLens.Analysis;
using ArchLens.Query;
using ModelContextProtocol.Server;

namespace ArchLens.Mcp;

/// <summary>
/// Built-in MCP Resources exposing ArchLens SQL-over-Graph schema, architectural presets catalog,
/// and .archlens.yaml rule reference directly into agent context.
/// </summary>
[McpServerResourceType]
public static class ArchLensResources
{
    [McpServerResource(UriTemplate = "archlens://schema/sql", Name = "ArchLens SQL Schema", MimeType = "text/markdown")]
    [Description("Relational schema documentation and example queries for the read-only SQLite query tool.")]
    public static string GetSqlSchema() => NormalizeLf(GraphSqlQueryEngine.SchemaDocumentation);

    [McpServerResource(UriTemplate = "archlens://presets", Name = "ArchLens Architecture Presets", MimeType = "text/markdown")]
    [Description("Catalog of all 6 built-in architectural rule presets (clean-architecture, vertical-slice, modular-monolith, ddd, library, minimal) and sample .archlens.yaml snippets.")]
    public static string GetPresetsCatalog()
    {
        var sb = new StringBuilder();
        sb.Append("# ArchLens Built-in Architecture Presets\n\n");
        sb.Append("Use `preset: <id>` (or `presets: [clean-architecture, ddd]` to combine multiple presets) and optional `root_namespace: MyApp` in `.archlens.yaml`, run `archlens init`, or call the `suggest_config` MCP tool to infer a repository-tailored configuration.\n\n");

        foreach (var preset in ArchitecturePresets.All)
        {
            sb.Append($"## `{preset.Id}` — {preset.Name}\n");
            sb.Append($"{preset.Description}\n");
            sb.Append($"Aliases: `{string.Join("`, `", preset.Aliases)}`\n\n");
            sb.Append("```yaml\n");
            sb.Append(NormalizeLf(GenerateAccuratePresetTemplate(preset.Id)));
            sb.Append("\n```\n\n");
        }

        return sb.ToString();
    }

    [McpServerResource(UriTemplate = "archlens://rules/reference", Name = "ArchLens YAML Rules Reference", MimeType = "text/markdown")]
    [Description("Reference of supported .archlens.yaml rule types, presets, layer aliases, metrics, scopes, and plugin conventions.")]
    public static string GetRulesReference() => NormalizeLf("""
        # ArchLens `.archlens.yaml` Rule Reference

        Tip: Call the `suggest_config` MCP tool (or run `archlens init`) to automatically infer `root_namespace`, `preset`, `layers`, `exclude`, and calibrated complexity thresholds from your codebase topology.

        ## Top-level keys
        - `version`: `1`
        - `preset` / `presets`: built-in preset(s): `clean-architecture` (`clean`, `onion`), `vertical-slice` (`vsa`, `slices`), `modular-monolith` (`modular`, `modules`), `ddd` (`domain-driven-design`), `library` (`lib`, `sdk`, `nuget`), `minimal` (`min`, `basic`)
        - `root_namespace`: optional root namespace prefix for presets (e.g. `MyApp`)
        - `layers`: optional layer-to-namespace mapping for presets (`domain`, `application`, `infrastructure`, `presentation`, or custom layer keys such as `shared`, `common`, `features`, `modules`, `building_blocks`); values accept either a list of glob strings (`domain: ["MyApp.Core.*"]`) or a single scalar string (`domain: "MyApp.Core.*"`)
          - Built-in default layer aliases apply automatically when `layers:` is omitted:
            - `domain`: `Domain`, `Core`, `ApplicationCore`, `Model`, `Models`, `Entities`
            - `application`: `Application`, `UseCases`, `AppServices`
            - `infrastructure`: `Infrastructure`, `Persistence`, `Data`, `Storage`, `Adapters`, `Clients`, `External`
            - `presentation`: `Presentation`, `Web`, `Api`, `PublicApi`, `WebApi`, `App`, `Ui`, `Shell`, `Cli`, `Host`, `Server`, `Bot`, `Endpoints`, `Pages`, `Mcp`
            - `features`: `Features`, `Pages`, `Endpoints`
        - `exclude`: optional global list of glob exclusions applied across `forbid_dependency`, `allow_only_dependencies`, `max_metric`, `god_class`, `naming_convention`, `slice_isolation`, and `no_dead_code` rules
        - `acknowledge`: optional list of `{ symbol: "<glob>", reason: "<text>" }` objects (not bare strings) for intentionally unreferenced symbols (excluded from dead-code reports)
        - `rules`: list of custom rule entries (entries sharing a preset rule `id` and type override the preset rule; a different type with the same `id` is rejected)

        ## Common rule fields (all rule entries under `rules:`)
        - `id`: optional rule identifier (defaults to `RULE-001`, `RULE-002`, ...)
        - `name`: optional human-readable rule name (defaults to `id`)
        - `description`: optional rule description
        - `severity`: `error` (default), `warning` (alias `warn`), or `info`
        - `type`: one of the rule types below

        ## Rule types (`type`)
        - `forbid_dependency`: requires at least one source selector (`from` or `from_project` / `from_projects[]`) and at least one target selector (`to` — scalar string or list of globs — or `to_project` / `to_projects[]`); optional `exclude_from[]?`, `exclude_from_project?` / `exclude_from_projects[]?` (edges whose source and target both match the same forbidden target pattern are automatically excluded)
        - `allow_only_dependencies`: requires at least one source selector (`from` or `from_project` / `from_projects[]`) and non-empty `allow` (scalar string or list of globs; pass `from: "*"` explicitly to apply across all types)
        - `slice_isolation`: `segment` (`Modules`, `Features`, `Pages`, `Endpoints`), `allow` (scalar or list of permitted contract sub-namespaces), `exclude[]?`
        - `no_cycles`: `scope` (`project | namespace | type | method`), `target?`, `cross_project_only?`, `include_migrations?`, `include_parent_child?` (default `false` — skips pure `A <-> A.Sub` parent-child cycles)
        - `max_metric`: `metric`, `threshold`, `scope?` (`type` default, or `method`), `target?`, `exclude[]?`, `include_ef_and_generated?` (alias `include_generated_or_ef`; deprecated `include_infrastructure`), `acknowledge[]?` with `symbol`, `reason`, and optional `max_value`
          - Supported metrics: `max_method_cyclomatic_complexity` (alias `cyclomatic_complexity` — peak per-method CC, NOT type total), `total_cyclomatic_complexity` (matches `hotspots` `cyclomaticComplexity` / SQL `nodes.cyclomatic_complexity`), `max_method_cognitive_complexity` (alias `cognitive_complexity` — peak per-method cognitive), `total_cognitive_complexity` (matches `hotspots` `cognitiveComplexity`), `lcom4`, `efferent_coupling`/`ce`, `afferent_coupling`/`ca`, `instability`, `line_count`/`loc`, `constructor_params`, plus any custom metric name from `.archlens/plugins/*.dll`
        - `god_class`: `max_lines?` (500), `max_complexity?` (50), `max_coupling?` (20), `min_conditions?` (3), `target?`, `exclude[]?`, `include_ef_and_generated?`, `acknowledge[]?` with `symbol`, `reason`, and optional `max_lines`, `max_complexity`, and `max_coupling`
        - `naming_convention`: `target`, `pattern` (glob wildcards `*` and `?` only — regex/bracket syntax is not supported), `type_kind?`, `exclude[]?`
        - `no_captive_dependencies`: flags Singleton -> Scoped (direct or via Transient) DI bugs
        - `no_dead_code`: `scope` (`type | method`), `profile` (`auto` default, or `app | lib | strict`), `target?`, `treat_public_api_as_entry_point?`, `exclude[]?`, `acknowledge[]?` (list of `{ symbol, reason }` objects)

        ## Dynamic Plugins (`.archlens/plugins/`)
        Place compiled `.dll` assemblies implementing `IArchitectureRule`, `ICustomMetricCalculator`, or `IEntryPointDetector`
        (from `ArchLens.Model`) into `.archlens/plugins/` next to the solution and enable plugin execution with `--allow-plugins`
        (or `ARCHLENS_ALLOW_PLUGINS=1`); ArchLens loads them in isolated collectible `AssemblyLoadContext`s without locking DLL files.
        """);

    private static string GenerateAccuratePresetTemplate(string presetId) => presetId switch
    {
        "vertical-slice" => """
            # ArchLens configuration generated from preset 'vertical-slice'
            version: 1
            preset: vertical-slice
            root_namespace: "MyApp"

            # Enforces slice isolation under *.Features/Pages/Endpoints.<Slice>.*
            # (cross-slice references are allowed only to .Contracts/.Public/.Shared/.Events/.Abstractions).
            # Optional exclusions for vendored or generated code:
            # exclude:
            #   - "MyApp.Generated.*"

            # Append project-specific rules below; they are merged with the preset rules.
            rules: []
            """,
        "modular-monolith" => """
            # ArchLens configuration generated from preset 'modular-monolith'
            version: 1
            preset: modular-monolith
            root_namespace: "MyApp"

            # Enforces strict boundary isolation across *.Modules.<Module>.*
            # (cross-module references are allowed only to .Contracts/.Public/.IntegrationEvents/.Abstractions).
            # Optional exclusions for vendored or generated code:
            # exclude:
            #   - "MyApp.Generated.*"

            # Append project-specific rules below; they are merged with the preset rules.
            rules: []
            """,
        _ => ArchitecturePresets.GenerateYamlTemplate(presetId, "MyApp")
    };

    private static string NormalizeLf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}

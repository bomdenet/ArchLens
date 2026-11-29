using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;

MsBuildBootstrapper.EnsureRegistered();

if (args.Length == 0 || (args.Length == 1 && args[0] is "-h" or "--help" or "help"))
{
    PrintHelp();
    return 0;
}

if (args.Length == 1 && args[0] is "-v" or "--version" or "version")
{
    var ver = typeof(ArchitectureAnalyzerService).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(ArchitectureAnalyzerService).Assembly.GetName().Version?.ToString(3)
        ?? "0.12.0";
    Console.WriteLine($"ArchLens {ver}");
    return 0;
}

string? command = null;
var positional = new List<string>();
var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

var knownCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "presets", "init", "overview", "graph", "hotspots", "check",
    "dead-code", "di", "analyzers", "baseline", "diff", "query",
    "export", "report", "inspect", "impact", "batch"
};

var booleanFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "json", "sarif", "include-tests", "include-methods", "include-analyzers",
    "fail-on-captive", "fail-on-new-errors", "fail-on-new-warnings", "fail-on-warning", "no-public-api-entry-points",
    "force", "help", "allow-plugins", "summary-only", "schema", "no-cache",
    "refresh", "elevate-warnings", "include-registrations", "only-captive",
    "only-unregistered", "strict", "include-degraded", "include-generated"
};

var valueFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    "format", "output", "scope", "filter", "max-nodes", "by", "top",
    "rules", "preset", "root-namespace", "categories", "analyzer-categories",
    "tfm", "target-framework", "backend", "plugins", "baseline",
    "max-rows", "depth", "public-api-entry-points", "profile",
    "min-severity", "lifetime", "project", "service-type",
    "exclude-registrations", "commands", "file"
};

var parsingOptions = true;
for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (parsingOptions && arg == "--")
    {
        parsingOptions = false;
        continue;
    }

    if (parsingOptions && (arg is "-h" or "--help"))
    {
        PrintHelp();
        return 0;
    }

    if (parsingOptions && (arg is "-v" or "--version"))
    {
        var ver = typeof(ArchitectureAnalyzerService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
            ?? typeof(ArchitectureAnalyzerService).Assembly.GetName().Version?.ToString(3)
            ?? "0.12.0";
        Console.WriteLine($"ArchLens {ver}");
        return 0;
    }

    if (parsingOptions && arg.StartsWith("--", StringComparison.Ordinal))
    {
        // Allow SQL line comments (e.g. "-- comment\nSELECT ...") as the positional query string for `query`
        if (command == "query" && positional.Count >= 1 && (arg.StartsWith("-- ", StringComparison.Ordinal) || arg.Contains('\n') || arg.Contains(' ')))
        {
            positional.Add(arg);
            continue;
        }

        var rawOpt = arg[2..];
        var eqIdx = rawOpt.IndexOf('=');
        var key = eqIdx > 0 ? rawOpt[..eqIdx] : rawOpt;
        var inlineValue = eqIdx > 0 ? rawOpt[(eqIdx + 1)..] : null;

        if (booleanFlags.Contains(key))
        {
            if (inlineValue is not null)
            {
                if (inlineValue.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    options[key] = "true";
                    continue;
                }
                Console.Error.WriteLine($"Option '--{key}' is a boolean flag and does not accept '={inlineValue}'.");
                return 2;
            }
            options[key] = "true";
            continue;
        }

        if (valueFlags.Contains(key))
        {
            if (options.ContainsKey(key))
            {
                var dupHint = key.Equals("preset", StringComparison.OrdinalIgnoreCase)
                    ? " Pass multiple presets as a comma-separated list (e.g. '--preset clean-architecture,ddd')."
                    : string.Empty;
                Console.Error.WriteLine($"Error: Option '--{key}' was specified more than once.{dupHint}");
                return 2;
            }
            if (inlineValue is not null)
            {
                options[key] = inlineValue;
                continue;
            }
            if (i + 1 < args.Length)
            {
                var nextVal = args[i + 1];
                if (nextVal.StartsWith("--", StringComparison.Ordinal) &&
                    nextVal.Length > 2 &&
                    !nextVal.Any(char.IsWhiteSpace))
                {
                    Console.Error.WriteLine($"Option '--{key}' requires a value (got flag '{nextVal}').");
                    return 2;
                }
                options[key] = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Option '--{key}' requires a value.");
                return 2;
            }
            continue;
        }

        Console.Error.WriteLine($"Unknown option '{arg}'. Run 'archlens --help' to inspect valid options.");
        return 2;
    }

    if (command is null)
    {
        command = arg.ToLowerInvariant();
    }
    else
    {
        positional.Add(arg);
    }
}

if (string.IsNullOrWhiteSpace(command) || command is "help")
{
    PrintHelp();
    return 0;
}

if (command is "version")
{
    var ver = typeof(ArchitectureAnalyzerService).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(ArchitectureAnalyzerService).Assembly.GetName().Version?.ToString(3)
        ?? "0.12.0";
    Console.WriteLine($"ArchLens {ver}");
    return 0;
}

if (!knownCommands.Contains(command))
{
    Console.Error.WriteLine($"Unknown command '{command}'.");
    PrintHelp();
    return 2;
}

var maxPositionals = command switch
{
    "presets" => 0,
    "inspect" or "impact" or "query" => 2,
    _ => 1
};
if (positional.Count > maxPositionals)
{
    Console.Error.WriteLine($"Unexpected extra argument '{positional[maxPositionals]}' for command '{command}'.");
    Console.Error.WriteLine("Hint: Run 'archlens --help' to inspect valid command usage.");
    return 2;
}

// Validate integer/boolean/enum option values eagerly before performing expensive extraction
try
{
    ValidateCliOptions(command, options);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    Console.Error.WriteLine("Hint: Run 'archlens --help' to inspect valid options and syntax.");
    return 2;
}

if (positional.Count > 0 && string.IsNullOrWhiteSpace(positional[0]))
{
    Console.Error.WriteLine($"Error: Target path for command '{command}' cannot be empty or whitespace.");
    Console.Error.WriteLine("Hint: Pass an explicit .slnx, .sln, .csproj, .dll, .exe, or directory path (e.g. '.').");
    return 2;
}
if (command is not ("presets" or "init") && !(command == "query" && options.ContainsKey("schema")) && positional.Count == 0)
{
    Console.Error.WriteLine($"Error: Missing required <path> argument for command '{command}'.");
    Console.Error.WriteLine("Hint: Pass a target .slnx, .sln, .csproj, .dll, .exe, or directory path (e.g. '.'). Run 'archlens --help' for usage.");
    return 2;
}

// Validate required positional arguments BEFORE performing expensive extraction or loading plugins
if (command == "query" && options.ContainsKey("schema") && positional.Count > 0)
{
    Console.Error.WriteLine($"Error: 'query --schema' does not accept positional arguments (received '{positional[0]}').");
    Console.Error.WriteLine("Usage: archlens query --schema [--json]");
    return 2;
}
if (command == "query" && !options.ContainsKey("schema") && positional.Count < 2)
{
    Console.Error.WriteLine("Usage: archlens query <path> \"<SQL>\" [--max-rows 100] [--include-methods] [--json]");
    Console.Error.WriteLine("       archlens query --schema [--json]");
    return 2;
}
if (command == "inspect" && positional.Count < 2)
{
    Console.Error.WriteLine("Usage: archlens inspect <path> <symbol> [--include-methods] [--json]");
    return 2;
}
if (command == "impact" && positional.Count < 2)
{
    Console.Error.WriteLine("Usage: archlens impact <path> <symbol> [--depth 4] [--exclude-registrations true|false] [--strict] [--include-methods] [--json]");
    return 2;
}
if (command == "batch" && options.ContainsKey("commands") && options.ContainsKey("file"))
{
    Console.Error.WriteLine("Error: Cannot combine '--commands' and '--file' on 'batch'. Pass only one.");
    return 2;
}
if (command == "batch" && !options.ContainsKey("commands") && !options.ContainsKey("file"))
{
    Console.Error.WriteLine("Usage: archlens batch <path> --commands \"overview --summary-only;hotspots --top 5;check\" [--output <file>]");
    return 2;
}

var format = ResolveFormat(options);
var jsonOutput = format == "json";
var sarifOutput = format == "sarif";
var outputFile = options.GetValueOrDefault("output");
var includeTests = options.ContainsKey("include-tests");
var includeGenerated = options.ContainsKey("include-generated");
var includeDegraded = options.ContainsKey("include-degraded");
var summaryOnly = options.ContainsKey("summary-only");
var noCache = options.ContainsKey("no-cache");
var forceRefresh = options.ContainsKey("refresh");
var elevateWarnings = options.ContainsKey("elevate-warnings");
var scopeOpt = options.GetValueOrDefault("scope")?.Trim();
var includeMethods = options.ContainsKey("include-methods") ||
                     string.Equals(scopeOpt, "method", StringComparison.OrdinalIgnoreCase);
var includeAnalyzers = options.ContainsKey("include-analyzers") || command == "analyzers";
var topLevelIncludeAnalyzers = includeAnalyzers;
var analyzerCategories = ParseCategories(options.GetValueOrDefault("categories") ?? options.GetValueOrDefault("analyzer-categories"));
if (command == "query" && includeAnalyzers && analyzerCategories is null)
{
    analyzerCategories = ["all"];
}
var targetFramework = (options.GetValueOrDefault("tfm") ?? options.GetValueOrDefault("target-framework"))?.Trim();
if (string.IsNullOrWhiteSpace(targetFramework)) targetFramework = null;
var backend = options.GetValueOrDefault("backend")?.Trim();
var targetPath = positional.Count > 0 ? positional[0].Trim() : Directory.GetCurrentDirectory();

var allowPlugins = options.ContainsKey("allow-plugins") ||
                   options.ContainsKey("plugins") ||
                   string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "true", StringComparison.OrdinalIgnoreCase);

using var roslynExtractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
var metadataExtractor = new MetadataCodeGraphExtractor();
using var persistentCache = noCache ? null : new SqliteGraphCache();
using var sessionManager = new WorkspaceSessionManager([roslynExtractor, metadataExtractor], persistentCache);
var analyzer = new ArchitectureAnalyzerService();
var yamlProvider = new YamlRuleSetProvider();

IReadOnlyList<IArchitectureRule>? preloadedRules = null;
string? preloadedRulesSource = null;
string? ruleConfigurationFingerprint = null;
string? effectiveRootNamespace = null;
string? resolvedBaselinePath = null;
ArchitectureSnapshot? preloadedBaseline = null;

var jsonOpts = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
};

try
{
    // Commands that do not require extracting a solution first
    if (command == "query" && options.ContainsKey("schema"))
    {
        if (jsonOutput)
        {
            WriteOutput(JsonSerializer.Serialize(new
            {
                tables = GraphSqlQueryEngine.GetCompactSchema(),
                note = "PRAGMA is disabled in read-only mode. Query 'SELECT * FROM schema_info' or use the tables/columns listed above."
            }, jsonOpts), outputFile);
        }
        else
        {
            WriteOutput(GraphSqlQueryEngine.SchemaDocumentation, outputFile);
        }
        return 0;
    }

    if (command == "presets")
    {
        if (jsonOutput)
        {
            WriteOutput(JsonSerializer.Serialize(ArchitecturePresets.All, jsonOpts), outputFile);
        }
        else
        {
            WriteTextOutput(w =>
            {
                w.WriteLine("Available Architecture Presets:");
                foreach (var p in ArchitecturePresets.All)
                {
                    w.WriteLine($"  - {p.Id} ({p.Name}) [aliases: {string.Join(", ", p.Aliases)}]");
                    w.WriteLine($"      {p.Description}");
                }
            }, outputFile);
        }
        return 0;
    }

    if (command == "init")
    {
        var presetName = options.GetValueOrDefault("preset", "clean-architecture");
        var rootNs = options.GetValueOrDefault("root-namespace");
        var yamlText = ArchitecturePresets.GenerateYamlTemplate(presetName, rootNs);
        string outPath;
        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            outPath = ResolveOutputFilePath(outputFile, ".archlens.yaml", treatExtensionlessAsDirectory: true);
        }
        else
        {
            var fullTarget = Path.GetFullPath(targetPath);
            var targetDir = File.Exists(fullTarget)
                ? Path.GetDirectoryName(fullTarget)!
                : fullTarget;
            outPath = Path.Combine(targetDir, ".archlens.yaml");
        }

        if (File.Exists(outPath) && !options.ContainsKey("force"))
        {
            var errMsg = $"File already exists: '{outPath}'. Pass --force to overwrite.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "file_exists", errMsg, jsonOpts);
            Console.Error.WriteLine(errMsg);
            return 2;
        }
        if (string.IsNullOrWhiteSpace(outputFile) && !options.ContainsKey("force"))
        {
            var outDir = Path.GetDirectoryName(outPath)!;
            foreach (var altName in new[] { ".archlens.yml", "archlens.yaml", "archlens.yml" })
            {
                var altPath = Path.Combine(outDir, altName);
                if (File.Exists(altPath))
                {
                    var errMsg = $"Config file already exists: '{altPath}'. Pass --force to create '{outPath}' anyway or --output to choose a different path.";
                    WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "file_exists", errMsg, jsonOpts);
                    Console.Error.WriteLine(errMsg);
                    return 2;
                }
            }
        }

        var parentDir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        File.WriteAllText(outPath, yamlText);
        if (jsonOutput)
        {
            var canonicalInitPreset = ArchitecturePresets.TryResolvePresetId(presetName, out var resolvedInitPreset)
                ? resolvedInitPreset
                : presetName;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "generated",
                path = outPath,
                preset = canonicalInitPreset,
                rootNamespace = string.IsNullOrWhiteSpace(rootNs) ? null : rootNs
            }, jsonOpts));
        }
        else
        {
            Console.WriteLine($"Generated '{outPath}' from preset '{presetName}'.");
        }
        return 0;
    }

    // Validate baseline file BEFORE extraction for `diff` and explicit `report --baseline`
    if (command == "diff")
    {
        if (options.TryGetValue("baseline", out var explicitDiffBaseline))
        {
            var fullDiffBaseline = Path.GetFullPath(explicitDiffBaseline.Trim());
            if (Directory.Exists(fullDiffBaseline))
            {
                var errMsg = $"Baseline path '{fullDiffBaseline}' is a directory. Pass a .archlens-baseline.json file path.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
                Console.Error.WriteLine(errMsg);
                return 2;
            }
            if (!File.Exists(fullDiffBaseline))
            {
                var errMsg = $"Baseline file not found: '{fullDiffBaseline}'. Run 'archlens baseline <path>' first or check the '--baseline' path.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
                Console.Error.WriteLine(errMsg);
                return 2;
            }
            resolvedBaselinePath = fullDiffBaseline;
        }
        else
        {
            resolvedBaselinePath = BaselineStore.DiscoverBaselineFile(ResolveCliTargetRoot(targetPath))
                ?? BaselineStore.DiscoverBaselineFile(targetPath);
            if (string.IsNullOrWhiteSpace(resolvedBaselinePath) || !File.Exists(resolvedBaselinePath))
            {
                var errMsg = $"No baseline file found (expected '{BaselineStore.DefaultFileName}'). Run 'archlens baseline <path>' first or pass '--baseline <file>'.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
                Console.Error.WriteLine(errMsg);
                return 2;
            }
        }
        preloadedBaseline = BaselineStore.Load(resolvedBaselinePath!);
        if (preloadedBaseline.Graph.MethodsIncluded)
        {
            includeMethods = true;
        }
    }
    if (command == "report" && options.TryGetValue("baseline", out var explicitReportBaseline))
    {
        var fullReportBaseline = Path.GetFullPath(explicitReportBaseline.Trim());
        if (Directory.Exists(fullReportBaseline))
        {
            var errMsg = $"Baseline path '{fullReportBaseline}' is a directory. Pass a .archlens-baseline.json file path.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
            Console.Error.WriteLine(errMsg);
            return 2;
        }
        if (!File.Exists(fullReportBaseline))
        {
            var errMsg = $"Baseline file not found: '{fullReportBaseline}'. Run 'archlens baseline <path>' first or omit --baseline.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
            Console.Error.WriteLine(errMsg);
            return 2;
        }
    }

    // Validate explicit --plugins directory BEFORE extraction
    var explicitPluginsOpt = options.GetValueOrDefault("plugins")?.Trim();
    if (options.ContainsKey("plugins") && string.IsNullOrWhiteSpace(explicitPluginsOpt))
    {
        var errMsg = "Option '--plugins' requires a non-empty directory path.";
        WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
        WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
        Console.Error.WriteLine($"Error: {errMsg}");
        return 2;
    }
    if (!string.IsNullOrWhiteSpace(explicitPluginsOpt) && !Directory.Exists(explicitPluginsOpt))
    {
        var errMsg = $"Plugins directory not found: '{Path.GetFullPath(explicitPluginsOpt)}'.";
        WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
        WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
        Console.Error.WriteLine(errMsg);
        return 2;
    }

    // Validate explicit dead-code --rules BEFORE extraction
    if (command == "dead-code" && options.TryGetValue("rules", out var preDcRules))
    {
        if (string.IsNullOrWhiteSpace(preDcRules))
        {
            var errMsg = "'--rules' path cannot be empty. Pass an existing .archlens.yaml/.yml file or omit '--rules' to auto-discover.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
            Console.Error.WriteLine($"Error: {errMsg}");
            return 2;
        }
        var fullPreDcRules = Path.GetFullPath(preDcRules);
        if (!File.Exists(fullPreDcRules))
        {
            var errMsg = $"Rules file not found: '{fullPreDcRules}'.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
            Console.Error.WriteLine($"Error: {errMsg}");
            Console.Error.WriteLine("Hint: Pass an existing .archlens.yaml/.yml file to --rules, or omit --rules to auto-discover.");
            return 2;
        }
        if (!yamlProvider.CanLoad(fullPreDcRules))
        {
            var errMsg = $"Unsupported rules file format '{fullPreDcRules}'. Expected a .yaml or .yml file.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_data", errMsg, jsonOpts);
            Console.Error.WriteLine($"Error: {errMsg}");
            return 2;
        }
    }

    // Validate SQL read-only syntax BEFORE extraction
    if (command == "query")
    {
        GraphSqlQueryEngine.ValidateReadOnlySql(positional[1]);
    }

    ICodeGraphExtractor extractor = ResolveCliExtractor(targetPath, backend, roslynExtractor, metadataExtractor);
    if (extractor.Name == "IL")
    {
        if (command == "di")
        {
            var errMsg = "'di' analysis requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "unsupported", errMsg, jsonOpts);
            Console.Error.WriteLine($"Error: {errMsg}");
            return 2;
        }
        if (command == "analyzers")
        {
            var errMsg = "'analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.";
            WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "unsupported", errMsg, jsonOpts);
            Console.Error.WriteLine($"Error: {errMsg}");
            return 2;
        }
        if (command == "report")
        {
            var errMsg = "'report' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract DI registrations or full source metrics for HTML reports.";
            WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "unsupported", errMsg, jsonOpts);
            Console.Error.WriteLine($"Error: {errMsg}");
            return 2;
        }
    }
    var presetOption = options.GetValueOrDefault("preset");
    var rootNamespaceOption = options.GetValueOrDefault("root-namespace");

    var batchNeedsRules = command == "batch" && (
        options.ContainsKey("rules") ||
        options.ContainsKey("preset") ||
        BatchNeedsAutoDiscoveredRules(options));

    if (command is "check" or "diff" or "report" || batchNeedsRules)
    {
        var loadedRules = new List<IArchitectureRule>();
        var ruleSources = new List<string>();
        string? yamlRootNamespace = null;

        List<string>? cliPresetTokens = null;
        if (options.TryGetValue("preset", out var rawPresetOption))
        {
            var presetTokens = rawPresetOption.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (presetTokens.Length == 0)
            {
                var errMsg = "'--preset' value cannot be empty. Supported presets: clean-architecture, vertical-slice, modular-monolith, ddd.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
                Console.Error.WriteLine($"Error: {errMsg}");
                return 2;
            }
            cliPresetTokens = presetTokens.ToList();
            var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPreset in presetTokens)
            {
                var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
                if (seenPresets.Add(canonicalPreset))
                {
                    ruleSources.Add($"preset:{canonicalPreset}");
                }
            }
        }

        string? rulesFileFingerprint = null;
        IReadOnlyList<string>? effectivePresetsForFingerprint = cliPresetTokens;
        if (options.TryGetValue("rules", out var explicitRulesOpt))
        {
            var trimmedRulesOpt = explicitRulesOpt.Trim();
            if (string.IsNullOrWhiteSpace(trimmedRulesOpt))
            {
                var errMsg = "'--rules' path cannot be empty. Pass an existing .archlens.yaml/.yml file or omit '--rules' to auto-discover.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
                Console.Error.WriteLine($"Error: {errMsg}");
                return 2;
            }
            var fullRules = Path.GetFullPath(trimmedRulesOpt);
            if (!File.Exists(fullRules))
            {
                var errMsg = $"Rules file not found: '{fullRules}'.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
                Console.Error.WriteLine(errMsg);
                Console.Error.WriteLine("Hint: Pass an existing .archlens.yaml/.yml file to --rules, or omit --rules to auto-discover.");
                return 2;
            }
            if (!yamlProvider.CanLoad(fullRules))
            {
                var errMsg = $"Unsupported rules file format '{fullRules}'. Expected a .yaml or .yml file.";
                WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_data", errMsg, jsonOpts);
                Console.Error.WriteLine($"Error: {errMsg}");
                return 2;
            }
            // Pass CLI --preset tokens into LoadRules so YAML's layers:, exclude:, and root_namespace: apply to CLI presets too.
            var loadedFromExplicit = yamlProvider.LoadRules(fullRules, rootNamespaceOption, cliPresetTokens,
                out yamlRootNamespace, out rulesFileFingerprint, out var mergedYamlPresets);
            effectivePresetsForFingerprint = mergedYamlPresets;
            if (loadedFromExplicit.Count == 0)
            {
                if (yamlProvider.HasPolicyMetadata(fullRules))
                {
                    ruleSources.Add($"built-in ('{fullRules}' defines 0 rules)");
                }
                else
                {
                    var errMsg = $"Rules file '{fullRules}' defines 0 rules and no preset. Add at least one rule or 'preset:' entry, or omit --rules to use built-in defaults.";
                    WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
                    WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_data", errMsg, jsonOpts);
                    Console.Error.WriteLine($"Error: {errMsg}");
                    return 2;
                }
            }
            else
            {
                loadedRules = ArchitecturePresets.MergeRulesById(loadedRules, loadedFromExplicit);
                ruleSources.Add(fullRules);
            }
        }
        else if (cliPresetTokens is { Count: > 0 })
        {
            var seenPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPreset in cliPresetTokens)
            {
                var canonicalPreset = ArchitecturePresets.TryResolvePresetId(rawPreset, out var resolvedPreset) ? resolvedPreset : rawPreset;
                if (seenPresets.Add(canonicalPreset))
                {
                    loadedRules = ArchitecturePresets.MergeRulesById(loadedRules, ArchitecturePresets.CreateRules(rawPreset, rootNamespaceOption));
                }
            }
        }
        else if (loadedRules.Count == 0)
        {
            var discovered = YamlRuleSetProvider.DiscoverConfigFile(ResolveCliTargetRoot(targetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
            if (discovered is not null)
            {
                var loadedDiscovered = yamlProvider.LoadRules(discovered, rootNamespaceOption, null,
                    out yamlRootNamespace, out rulesFileFingerprint, out var mergedDiscoveredPresets);
                effectivePresetsForFingerprint = mergedDiscoveredPresets;
                if (loadedDiscovered.Count > 0)
                {
                    loadedRules.AddRange(loadedDiscovered);
                    ruleSources.Add(discovered);
                }
                else
                {
                    ruleSources.Add($"built-in ('{discovered}' defines 0 rules)");
                }
            }
        }

        effectiveRootNamespace = !string.IsNullOrWhiteSpace(rootNamespaceOption)
            ? rootNamespaceOption
            : yamlRootNamespace;

        if (loadedRules.Count == 0)
        {
            loadedRules.Add(new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project));
            loadedRules.Add(new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace));
            if (ruleSources.Count == 0)
            {
                ruleSources.Add("built-in");
            }
        }

        preloadedRules = loadedRules;
        preloadedRulesSource = string.Join(" + ", ruleSources);
        ruleConfigurationFingerprint = YamlRuleSetProvider.GetConfigurationFingerprint(
            rulesFileFingerprint, effectivePresetsForFingerprint, effectiveRootNamespace);

        if (preloadedRules.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
            preloadedRules.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
            preloadedRules.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method))
        {
            includeMethods = true;
        }
    }

    if (command == "baseline")
    {
        var baselineRootNsOpt = options.GetValueOrDefault("root-namespace");
        List<string>? baselinePresetTokens = null;
        if (options.TryGetValue("preset", out var rawBaselinePreset))
        {
            baselinePresetTokens = rawBaselinePreset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            if (baselinePresetTokens.Count == 0)
            {
                throw new ArgumentException($"Option '--preset' cannot be empty. Available presets: {string.Join(", ", ArchitecturePresets.All.Select(x => x.Id))}.");
            }
            foreach (var p in baselinePresetTokens)
            {
                if (!ArchitecturePresets.TryResolvePresetId(p, out _))
                {
                    throw new ArgumentException($"Unknown preset '{p}'. Available presets: {string.Join(", ", ArchitecturePresets.All.Select(x => x.Id))}.");
                }
            }
        }

        if (options.TryGetValue("rules", out var explicitBaselineRules))
        {
            var fullRules = Path.GetFullPath(explicitBaselineRules.Trim());
            if (!File.Exists(fullRules))
            {
                var errMsg = $"Rules file not found: '{fullRules}'.";
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
                Console.Error.WriteLine($"Error: {errMsg}");
                return 2;
            }
            if (!yamlProvider.CanLoad(fullRules))
            {
                var errMsg = $"Unsupported rules file format '{fullRules}'. Expected a .yaml or .yml file.";
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_data", errMsg, jsonOpts);
                Console.Error.WriteLine($"Error: {errMsg}");
                return 2;
            }
            var baselineRules = yamlProvider.LoadRules(fullRules, baselineRootNsOpt, baselinePresetTokens,
                out var baselineYamlRootNs, out var baselineFileFingerprint, out var baselineMergedPresets);
            var effBaselineRootNs = !string.IsNullOrWhiteSpace(baselineRootNsOpt) ? baselineRootNsOpt : baselineYamlRootNs;
            ruleConfigurationFingerprint = YamlRuleSetProvider.GetConfigurationFingerprint(
                baselineFileFingerprint, baselineMergedPresets, effBaselineRootNs);
            if (baselineRules.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
                baselineRules.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
                baselineRules.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method))
            {
                includeMethods = true;
            }
        }
        else if (baselinePresetTokens is { Count: > 0 })
        {
            ruleConfigurationFingerprint = YamlRuleSetProvider.GetConfigurationFingerprint(
                null, baselinePresetTokens, baselineRootNsOpt);
            var presetRules = baselinePresetTokens
                .SelectMany(p => ArchitecturePresets.CreateRules(p, baselineRootNsOpt))
                .ToList();
            if (presetRules.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
                presetRules.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
                presetRules.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method))
            {
                includeMethods = true;
            }
        }
        else
        {
            var discoveredForBaseline = YamlRuleSetProvider.DiscoverConfigFile(ResolveCliTargetRoot(targetPath))
                ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath);
            if (discoveredForBaseline is null)
            {
                ruleConfigurationFingerprint = YamlRuleSetProvider.GetConfigurationFingerprint(null, null, baselineRootNsOpt);
            }
            else if (yamlProvider.CanLoad(discoveredForBaseline))
            {
                try
                {
                    var baselineRules = yamlProvider.LoadRules(discoveredForBaseline, baselineRootNsOpt, null,
                        out var baselineYamlRootNs, out var baselineFileFingerprint, out var baselineMergedPresets);
                    var effBaselineRootNs = !string.IsNullOrWhiteSpace(baselineRootNsOpt) ? baselineRootNsOpt : baselineYamlRootNs;
                    ruleConfigurationFingerprint = YamlRuleSetProvider.GetConfigurationFingerprint(
                        baselineFileFingerprint, baselineMergedPresets, effBaselineRootNs);
                    if (baselineRules.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
                        baselineRules.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
                        baselineRules.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method))
                    {
                        includeMethods = true;
                    }
                }
                catch
                {
                    // Keep baseline capture resilient even if an unrelated config YAML is incomplete
                }
            }
        }
    }

    if (command == "batch")
    {
        string rawBatch;
        if (options.TryGetValue("commands", out var cmdInline))
        {
            rawBatch = cmdInline;
        }
        else
        {
            var batchFilePath = Path.GetFullPath(options["file"]);
            if (!File.Exists(batchFilePath))
            {
                Console.Error.WriteLine($"Error: Batch commands file not found: '{batchFilePath}'.");
                return 2;
            }
            rawBatch = File.ReadAllText(batchFilePath);
        }

        var preSubCommands = SplitBatchCommands(rawBatch);
        if (preSubCommands.Count == 0)
        {
            Console.Error.WriteLine("Error: Batch '--commands' / '--file' contains no subcommands to execute.");
            return 2;
        }

        foreach (var sub in preSubCommands)
        {
            var subParts = SplitBatchArgs(sub);
            if (subParts.Length == 0) continue;
            var scopeIdx = Array.FindIndex(subParts, p => p.Equals("--scope", StringComparison.OrdinalIgnoreCase));
            if ((scopeIdx >= 0 && scopeIdx + 1 < subParts.Length && subParts[scopeIdx + 1].Trim().Equals("method", StringComparison.OrdinalIgnoreCase)) ||
                Array.FindIndex(subParts, p => p.Equals("--include-methods", StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                includeMethods = true;
            }
            if (Array.FindIndex(subParts, p => p.Equals("--include-analyzers", StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                includeAnalyzers = true;
            }
            if (subParts[0].Equals("di", StringComparison.OrdinalIgnoreCase) && extractor.Name == "IL")
            {
                Console.Error.WriteLine("Error: 'batch' subcommand 'di' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.");
                return 2;
            }
            // Inspect YAML files passed via subcommand `check --rules <file>` for method-scope rules
            if (subParts[0].Equals("check", StringComparison.OrdinalIgnoreCase))
            {
                var rulesIdx = Array.FindIndex(subParts, p => p.Equals("--rules", StringComparison.OrdinalIgnoreCase));
                if (rulesIdx >= 0 && rulesIdx + 1 < subParts.Length)
                {
                    var fp = Path.GetFullPath(subParts[rulesIdx + 1]);
                    if (File.Exists(fp))
                    {
                        try
                        {
                            var subLoaded = yamlProvider.LoadRules(fp);
                            if (subLoaded.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
                                subLoaded.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
                                subLoaded.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method))
                            {
                                includeMethods = true;
                            }
                        }
                        catch
                        {
                            // Let subcommand execution surface the exact YAML error cleanly
                        }
                    }
                }
            }
        }
    }

    if (includeAnalyzers && extractor.Name == "IL")
    {
        var errMsg = $"'{command}' with '--include-analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.";
        WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
        WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "unsupported", errMsg, jsonOpts);
        Console.Error.WriteLine($"Error: {errMsg}");
        return 2;
    }

    var extractionOptions = new ExtractionOptions(
        IncludeTestProjects: includeTests,
        IncludeGeneratedCode: includeGenerated,
        IncludeMethods: includeMethods,
        TargetFramework: targetFramework,
        IncludeAnalyzerDiagnostics: includeAnalyzers,
        AnalyzerCategories: analyzerCategories,
        Backend: backend,
        ElevateAnalyzerSeverity: elevateWarnings);
    var snapshot = await sessionManager.GetOrLoadAsync(targetPath, forceRefresh: forceRefresh, extractionOptions);

    // Fail loudly (exit 2) when extraction produced an empty degraded graph so CI cannot mistake a load failure for a clean codebase.
    if (snapshot.Graph.LoadStatus is { Degraded: true, ProjectsLoaded: 0 } emptyLoadStatus &&
        !snapshot.Graph.GetNodes(NodeKind.Type).Any())
    {
        var emptyMsg = $"Extraction produced an empty degraded graph (backend={emptyLoadStatus.Backend}, projectsLoaded=0/{emptyLoadStatus.ProjectsExpected}).";
        if (sarifOutput && command is "check" or "diff" or "analyzers")
        {
            var sarifErrs = new List<string> { emptyMsg };
            if (!string.IsNullOrWhiteSpace(emptyLoadStatus.Note))
            {
                sarifErrs.Add(emptyLoadStatus.Note);
            }
            WriteOutput(
                SarifExporter.Export(toolErrors: sarifErrs, executionSuccessful: false),
                outputFile);
        }
        WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "degraded_workspace", emptyMsg, jsonOpts, emptyLoadStatus.Note);
        Console.Error.WriteLine($"Error: {emptyMsg}");
        if (!string.IsNullOrWhiteSpace(emptyLoadStatus.Note))
        {
            Console.Error.WriteLine($"Details: {emptyLoadStatus.Note}");
        }
        return 2;
    }

    // Fail closed (exit 2) on CI gate & analysis commands when 0 analyzable projects exist (e.g. empty .slnx or tests-only solution without --include-tests).
    if (command is "check" or "baseline" or "diff" or "analyzers" or "report" or "dead-code" or "export" &&
        snapshot.Graph.Projects.Count == 0 &&
        !snapshot.Graph.GetNodes(NodeKind.Type).Any())
    {
        var testHint = snapshot.Graph.ExcludedTestProjectCount > 0
            ? $" ({snapshot.Graph.ExcludedTestProjectCount} test project(s) excluded; pass --include-tests to include them)."
            : " (verify the solution/project path contains C# projects).";
        var errMsg = $"No analyzable projects were loaded for '{command}'{testHint}";
        WriteFailureSarifIfRequested(sarifOutput, command, outputFile, errMsg);
        WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "empty_workspace", errMsg, jsonOpts);
        Console.Error.WriteLine($"Error: {errMsg}");
        return 2;
    }

    // Only load plugins for commands that consume them AND only when explicitly opted in (--allow-plugins / --plugins / ARCHLENS_ALLOW_PLUGINS=1)
    var commandUsesPlugins = command is "hotspots" or "check" or "dead-code" or "diff" or "query" or "report" or "inspect" or "batch";
    using var plugins = LoadCliPlugins(snapshot.Graph.RootPath, commandUsesPlugins, allowPlugins, explicitPluginsOpt);
    foreach (var diag in plugins.Diagnostics)
    {
        Console.Error.WriteLine($"[Plugin] {diag}");
    }
    if (allowPlugins &&
        command is "check" or "diff" or "report" or "batch" &&
        plugins.Diagnostics.Any(d =>
            d.StartsWith("Failed to load", StringComparison.OrdinalIgnoreCase) ||
            d.Contains("failed to instantiate", StringComparison.OrdinalIgnoreCase)))
    {
        var pluginErrMsg = "One or more opted-in plugins failed to load. Fix or remove the broken plugin DLL before running CI checks.";
        WriteFailureSarifIfRequested(sarifOutput, command, outputFile, pluginErrMsg);
        WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "plugin_load_error", pluginErrMsg, jsonOpts);
        Console.Error.WriteLine($"Error: {pluginErrMsg}");
        return 2;
    }

    switch (command)
    {
        case "overview":
        {
            var report = analyzer.GetOverview(snapshot);
            if (jsonOutput)
            {
                object payload = summaryOnly
                    ? new
                    {
                        report.SnapshotId,
                        report.TargetPath,
                        report.CapturedAt,
                        report.LoadStatus,
                        report.ProjectCount,
                        report.NamespaceCount,
                        report.TypeCount,
                        report.MethodCount,
                        report.MethodsIncluded,
                        report.DependencyEdgeCount,
                        report.ProjectCycleCount,
                        report.NamespaceCycleCount,
                        report.NamespaceCycleCountRaw,
                        report.SuppressedNamespaceCycles
                    }
                    : report;
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"ArchLens Overview: {report.TargetPath} (snapshot: {report.SnapshotId})");
                    var methodPart = report.MethodsIncluded ? $" | Methods: {report.MethodCount ?? 0}" : "";
                    w.WriteLine($"Projects: {report.ProjectCount} | Namespaces: {report.NamespaceCount} | Types: {report.TypeCount}{methodPart} | Edges: {report.DependencyEdgeCount}");
                    var suppressedPart = report.SuppressedNamespaceCycles is { Count: > 0 }
                        ? $" ({report.NamespaceCycleCountRaw} raw; suppressed: {string.Join(", ", report.SuppressedNamespaceCycles.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))})"
                        : "";
                    w.WriteLine($"Cycles: {report.ProjectCycleCount} project, {report.NamespaceCycleCount} namespace{suppressedPart}");
                    if (report.LoadStatus is { } ls && (ls.Degraded || ls.Approximate || ls.RazorComponentCount > 0))
                    {
                        var razorPart = ls.RazorComponentCount > 0 ? $", razorComponents={ls.RazorComponentCount}" : "";
                        w.WriteLine($"Load Status: backend={ls.Backend}, projectsLoaded={ls.ProjectsLoaded}/{ls.ProjectsExpected}, degraded={ls.Degraded}, approximate={ls.Approximate}{razorPart}");
                        if (!string.IsNullOrWhiteSpace(ls.Note))
                        {
                            w.WriteLine($"  Note: {ls.Note}");
                        }
                    }
                    if (!summaryOnly)
                    {
                        w.WriteLine();
                        w.WriteLine("Projects:");
                        foreach (var p in report.Projects)
                        {
                            var refs = p.ProjectReferences.Count > 0 ? $" -> [{string.Join(", ", p.ProjectReferences)}]" : "";
                            w.WriteLine($"  - {p.Name} ({p.TargetFramework ?? "?"}): {p.TypeCount} types{refs}");
                        }
                    }
                    if (report.Diagnostics.Count > 0 && (!summaryOnly || report.Diagnostics.Any(d => d.Severity >= ExtractionDiagnosticSeverity.Warning || d.Message.Contains("TargetFramework", StringComparison.OrdinalIgnoreCase))))
                    {
                        w.WriteLine();
                        w.WriteLine($"Workspace Diagnostics ({report.Diagnostics.Count}):");
                        foreach (var d in report.Diagnostics.Take(5))
                        {
                            w.WriteLine($"  [{d.Severity}] {d.Message}");
                        }
                        if (report.Diagnostics.Count > 5)
                        {
                            w.WriteLine($"  ... ({report.Diagnostics.Count - 5} more diagnostic(s) omitted; showing 5 of {report.Diagnostics.Count}; pass --json for full list)");
                        }
                    }
                }, outputFile);
            }
            return 0;
        }

        case "graph":
        {
            var scopeStr = options.GetValueOrDefault("scope", "namespace").Trim();
            var scope = scopeStr.ToLowerInvariant() switch
            {
                "project" => NodeKind.Project,
                "type" => NodeKind.Type,
                "method" => NodeKind.Method,
                _ => NodeKind.Namespace
            };
            var filter = options.GetValueOrDefault("filter");
            var maxNodes = int.TryParse(options.GetValueOrDefault("max-nodes"), out var m) ? m : 60;
            var report = analyzer.GetDependencyGraph(snapshot.Graph, scope, filter, maxNodes);

            if (jsonOutput)
            {
                object payload = snapshot.Graph.LoadStatus is { } grLs && (grLs.Degraded || grLs.Approximate)
                    ? new
                    {
                        report.Scope,
                        report.TotalNodesInScope,
                        report.ReturnedNodeCount,
                        report.Truncated,
                        report.TotalEdgeCount,
                        report.ReturnedEdgeCount,
                        report.EdgesTruncated,
                        report.TotalCycleCount,
                        report.SuppressedCycles,
                        loadStatus = grLs,
                        report.Cycles,
                        report.Nodes,
                        report.Edges
                    }
                    : report;
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    var edgesPart = report.EdgesTruncated == true || (report.TotalEdgeCount.HasValue && report.ReturnedEdgeCount < report.TotalEdgeCount.Value)
                        ? $"{report.ReturnedEdgeCount ?? report.Edges.Count}/{report.TotalEdgeCount ?? report.Edges.Count} edges (truncated)"
                        : $"{report.Edges.Count} edges";
                    var totalCycles = report.TotalCycleCount ?? report.Cycles.Count;
                    var cyclesPart = totalCycles > report.Cycles.Count
                        ? $"{report.Cycles.Count}/{totalCycles} cycles (truncated)"
                        : $"{report.Cycles.Count} cycles";
                    w.WriteLine($"Dependency Graph ({report.Scope}): {report.ReturnedNodeCount}/{report.TotalNodesInScope} nodes, {edgesPart}, {cyclesPart}");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if (report.SuppressedCycles is { Count: > 0 })
                    {
                        var parts = report.SuppressedCycles
                            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                            .Select(kv => $"{kv.Key}={kv.Value}");
                        w.WriteLine($"Hidden cycles (suppressed by default): {string.Join(", ", parts)}");
                    }
                    if (report.Cycles.Count > 0)
                    {
                        w.WriteLine("\nCycles:");
                        foreach (var c in report.Cycles)
                        {
                            var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                            if (c.Nodes.Count > 2)
                            {
                                w.WriteLine($"  ! ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display} [SCC: {string.Join(", ", c.Nodes)}]");
                            }
                            else
                            {
                                w.WriteLine($"  ! {display}");
                            }
                        }
                        if (totalCycles > report.Cycles.Count)
                        {
                            w.WriteLine($"  ... ({totalCycles - report.Cycles.Count} more cycle(s) truncated; showing {report.Cycles.Count} of {totalCycles})");
                        }
                    }

                    w.WriteLine("\nEdges:");
                    foreach (var e in report.Edges)
                    {
                        w.WriteLine($"  {e.From} -> {e.To}");
                    }
                }, outputFile);
            }
            return 0;
        }

        case "hotspots":
        {
            var sortBy = options.GetValueOrDefault("by", "complexity").Trim();
            var scope = options.GetValueOrDefault("scope", "type").Trim().ToLowerInvariant() switch
            {
                "namespace" => NodeKind.Namespace,
                "method" => NodeKind.Method,
                _ => NodeKind.Type
            };
            var filter = options.GetValueOrDefault("filter");
            var top = int.TryParse(options.GetValueOrDefault("top"), out var t) ? t : 15;
            var report = analyzer.GetHotspots(snapshot.Graph, sortBy, filter, scope, top, plugins.MetricCalculators);

            if (jsonOutput)
            {
                var isGodClassSort = sortBy.Trim().ToLowerInvariant() is "god_class" or "godclass";
                var isApprox = snapshot.Graph.LoadStatus?.Approximate == true;
                object itemsPayload = isGodClassSort || isApprox
                    ? report.Items.Select(item => new
                    {
                        item.NodeId,
                        item.Name,
                        item.Kind,
                        item.AfferentCoupling,
                        item.EfferentCoupling,
                        item.Instability,
                        item.Abstractness,
                        item.DistanceFromMainSequence,
                        item.CyclomaticComplexity,
                        item.MaxMethodComplexity,
                        item.LineCount,
                        item.ConstructorParameterCount,
                        item.Location,
                        cognitiveComplexity = isApprox ? (int?)null : item.CognitiveComplexity,
                        maxMethodCognitiveComplexity = isApprox ? (int?)null : item.MaxMethodCognitiveComplexity,
                        item.Lcom4,
                        item.CustomMetrics,
                        godClassScore = isGodClassSort ? (double?)ArchitectureAnalyzerService.ComputeGodClassScore(item) : null
                    }).ToList()
                    : report.Items;

                var hsLs = snapshot.Graph.LoadStatus is { } ls && (ls.Degraded || ls.Approximate) ? ls : null;
                object payload = new
                {
                    report.Scope,
                    report.SortBy,
                    report.TotalEvaluated,
                    matchedCount = report.MatchedCount,
                    note = report.Note,
                    loadStatus = hsLs,
                    items = itemsPayload
                };
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"Top {report.Items.Count} Hotspots (scope={report.Scope}, sortBy={report.SortBy}):");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if (!string.IsNullOrWhiteSpace(report.Note))
                    {
                        w.WriteLine($"Note: {report.Note}");
                    }
                    var sortKey = sortBy.Trim().ToLowerInvariant();
                    foreach (var item in report.Items)
                    {
                        var loc = item.Location is not null ? $" ({item.Location.ToShortString()})" : "";
                        var extraMetricPart = sortKey switch
                        {
                            "total_complexity" or "total_cyclomatic" => $"totalCC={item.CyclomaticComplexity}, ",
                            "total_cognitive" => $"totalCog={item.CognitiveComplexity}, ",
                            "distance" when item.DistanceFromMainSequence.HasValue => $"D={item.DistanceFromMainSequence.Value.ToString("0.00", CultureInfo.InvariantCulture)}, A={(item.Abstractness ?? 0).ToString("0.00", CultureInfo.InvariantCulture)}, ",
                            "god_class" or "godclass" => $"godScore={ArchitectureAnalyzerService.ComputeGodClassScore(item).ToString("0.00", CultureInfo.InvariantCulture)}, totalCC={item.CyclomaticComplexity}, ",
                            _ => string.Empty
                        };
                        var customPart = item.CustomMetrics is { Count: > 0 }
                            ? $", {string.Join(", ", item.CustomMetrics.Select(kv => $"{kv.Key}={kv.Value.ToString("0.##", CultureInfo.InvariantCulture)}"))}"
                            : "";
                        var maxCogPart = snapshot.Graph.LoadStatus?.Approximate == true
                            ? string.Empty
                            : $", maxCog={item.MaxMethodCognitiveComplexity}";
                        w.WriteLine($"  - {item.Name}: {extraMetricPart}maxCC={item.MaxMethodComplexity}{maxCogPart}, LCOM4={item.Lcom4}, Ce={item.EfferentCoupling}, Ca={item.AfferentCoupling}, I={item.Instability.ToString("0.00", CultureInfo.InvariantCulture)}, LOC={item.LineCount}, ctor={item.ConstructorParameterCount}{customPart}{loc}");
                    }
                }, outputFile);
            }
            return 0;
        }

        case "check":
        {
            var rules = CombineAndValidateCliRules(preloadedRules!, plugins.Rules);
            var rulesSource = preloadedRulesSource!;
            var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;

            // Evaluate architecture rules once (avoids duplicating rule/plugin execution when --include-analyzers is set)
            var ruleOnlyReport = analyzer.CheckRules(
                snapshot.Graph,
                rules,
                maxViolations: int.MaxValue,
                includeAnalyzerDiagnostics: false,
                extraMetricCalculators: plugins.MetricCalculators,
                extraEntryPointDetectors: extraDetectors,
                excludeDegradedProjects: !includeDegraded,
                rootNamespace: effectiveRootNamespace);

            IReadOnlyList<AnalyzerDiagnostic> filteredAnalyzerDiagnostics = snapshot.Graph.AnalyzerDiagnostics
                .Where(d => d.Severity >= RuleSeverity.Warning)
                .ToList();
            List<string>? skippedAnalyzerDegraded = null;
            if (includeAnalyzers && !includeDegraded &&
                snapshot.Graph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } degProjs } &&
                filteredAnalyzerDiagnostics.Count > 0)
            {
                var degSet = degProjs.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kept = new List<AnalyzerDiagnostic>(filteredAnalyzerDiagnostics.Count);
                var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var d in filteredAnalyzerDiagnostics)
                {
                    if (!string.IsNullOrWhiteSpace(d.ProjectName) && degSet.Contains(d.ProjectName))
                    {
                        skipped.Add(d.ProjectName);
                        continue;
                    }
                    kept.Add(d);
                }
                filteredAnalyzerDiagnostics = kept;
                if (skipped.Count > 0)
                {
                    skippedAnalyzerDegraded = skipped.ToList();
                }
            }

            var report = includeAnalyzers && filteredAnalyzerDiagnostics.Count > 0
                ? MergeAnalyzerDiagnostics(ruleOnlyReport, filteredAnalyzerDiagnostics)
                : ruleOnlyReport;
            if (skippedAnalyzerDegraded is { Count: > 0 })
            {
                var mergedSkipped = new HashSet<string>(report.SkippedDegradedProjects ?? [], StringComparer.OrdinalIgnoreCase);
                foreach (var s in skippedAnalyzerDegraded) mergedSkipped.Add(s);
                report = report with { SkippedDegradedProjects = mergedSkipped.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList() };
            }

            var workspaceWarnings = CollectWorkspaceSelectionWarnings(snapshot.Graph);
            var ackRulesFile = options.GetValueOrDefault("rules")?.Trim()
                ?? (options.ContainsKey("preset")
                    ? null
                    : (YamlRuleSetProvider.DiscoverConfigFile(targetPath)
                       ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath)));
            if (!string.IsNullOrWhiteSpace(ackRulesFile) && yamlProvider.CanLoad(ackRulesFile) &&
                !rules.OfType<NoDeadCodeRule>().Any() &&
                yamlProvider.LoadDeadCodeAcknowledgements(ackRulesFile).Count > 0)
            {
                workspaceWarnings.Add("Advisory: top-level 'acknowledge:' entries apply only to 'no_dead_code' rules, but no 'no_dead_code' rule is active.");
            }

            if (sarifOutput)
            {
                var sarifWarnings = new List<string>(workspaceWarnings);
                var sarifErrors = new List<string>();
                var degradedExit2 = snapshot.Graph.LoadStatus is { Degraded: true } degChkSarif &&
                    !includeDegraded &&
                    (!string.Equals(degChkSarif.Backend, "il", StringComparison.OrdinalIgnoreCase) ||
                     degChkSarif.ProjectsLoaded < degChkSarif.ProjectsExpected);
                var configExit2 = report.VacuousConfiguration || report.ConfigurationError;
                var sarifExecutionSuccessful = !degradedExit2 && !configExit2;

                if (snapshot.Graph.LoadStatus is { Degraded: true } degSarif)
                {
                    var degMsg = degSarif.Note ?? $"Degraded workspace ({degSarif.ProjectsLoaded}/{degSarif.ProjectsExpected} projects loaded cleanly).";
                    if (degradedExit2) sarifErrors.Add(degMsg);
                    else sarifWarnings.Add(degMsg);
                }
                if (!string.IsNullOrWhiteSpace(report.Note))
                {
                    if (configExit2) sarifErrors.Add(report.Note);
                    else sarifWarnings.Add(report.Note);
                }
                WriteOutput(
                    SarifExporter.Export(
                        violations: ruleOnlyReport.Violations,
                        analyzerDiagnostics: includeAnalyzers ? filteredAnalyzerDiagnostics : null,
                        toolWarnings: sarifWarnings.Count > 0 ? sarifWarnings : null,
                        toolErrors: sarifErrors.Count > 0 ? sarifErrors : null,
                        executionSuccessful: sarifExecutionSuccessful,
                        rootPath: snapshot.Graph.RootPath),
                    outputFile);
            }
            else if (jsonOutput)
            {
                object reportPayload = summaryOnly
                    ? new
                    {
                        report.RulesEvaluated,
                        report.TotalViolations,
                        report.ErrorCount,
                        report.WarningCount,
                        report.InfoCount,
                        report.Truncated,
                        report.SkippedDegradedProjects,
                        report.SuppressedCycles,
                        report.EvaluatedRules,
                        report.Note,
                        report.VacuousConfiguration,
                        report.AcknowledgedDeadCode,
                        report.AcknowledgedViolationCount,
                        report.ConfigurationError
                    }
                    : report;
                WriteOutput(JsonSerializer.Serialize(new
                {
                    snapshotId = snapshot.SnapshotId,
                    targetPath = snapshot.TargetPath,
                    capturedAt = snapshot.CapturedAt,
                    rulesSource,
                    loadStatus = snapshot.Graph.LoadStatus,
                    warnings = workspaceWarnings.Count > 0 ? workspaceWarnings : null,
                    loadedPlugins = plugins.LoadedPluginFiles.Count > 0 ? plugins.LoadedPluginFiles : null,
                    pluginDiagnostics = plugins.Diagnostics.Count > 0 ? plugins.Diagnostics : null,
                    report = reportPayload
                }, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"Rules Check ({rulesSource}) [snapshot: {snapshot.SnapshotId}]: {report.RulesEvaluated} rules | {report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info");
                    foreach (var wsWarn in workspaceWarnings)
                    {
                        w.WriteLine($"  Warning: {wsWarn}");
                    }
                    if (snapshot.Graph.LoadStatus is { Degraded: true } degradedLs)
                    {
                        w.WriteLine($"  Load Status: backend={degradedLs.Backend}, projectsLoaded={degradedLs.ProjectsLoaded}/{degradedLs.ProjectsExpected}, degraded=True");
                        if (!string.IsNullOrWhiteSpace(degradedLs.Note))
                        {
                            w.WriteLine($"  Warning: {degradedLs.Note}");
                        }
                    }
                    else if (snapshot.Graph.LoadStatus is { Approximate: true } approxLs && !string.IsNullOrWhiteSpace(approxLs.Note))
                    {
                        w.WriteLine($"  Note: {approxLs.Note}");
                    }
                    if (!string.IsNullOrWhiteSpace(report.Note))
                    {
                        w.WriteLine($"  Warning: {report.Note}");
                    }
                    if (report.SkippedDegradedProjects is { Count: > 0 })
                    {
                        w.WriteLine($"  Skipped degraded projects (pass --include-degraded to include): {string.Join(", ", report.SkippedDegradedProjects)}");
                    }
                    if (report.SuppressedCycles is { Count: > 0 })
                    {
                        var parts = report.SuppressedCycles
                            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                            .Select(kv => $"{kv.Key}={kv.Value}");
                        w.WriteLine($"  Hidden cycles (filtered by rule options): {string.Join(", ", parts)}");
                    }
                    if (report.AcknowledgedDeadCode is { Count: > 0 })
                    {
                        w.WriteLine($"  Acknowledged dead-code exclusions ({report.AcknowledgedDeadCode.Count}):");
                        foreach (var ack in report.AcknowledgedDeadCode)
                        {
                            var reasonPart = !string.IsNullOrWhiteSpace(ack.Reason) ? $" — {ack.Reason}" : "";
                            w.WriteLine($"    - {ack.Symbol}{reasonPart}");
                        }
                    }
                    if (report.AcknowledgedViolationCount > 0)
                    {
                        w.WriteLine($"  Acknowledged metric violations: {report.AcknowledgedViolationCount}");
                    }
                    if (!summaryOnly)
                    {
                        foreach (var ack in report.AcknowledgedViolations ?? [])
                        {
                            w.WriteLine($"  Acknowledged [{ack.Violation.RuleId}] {ack.Violation.Message} Reason: {ack.Reason}");
                        }
                        foreach (var v in report.Violations)
                        {
                            var loc = v.Location is not null ? $" at {v.Location.ToShortString()}" : "";
                            w.WriteLine($"  [{v.Severity}] {v.RuleId}: {v.Message}{loc}");
                        }
                    }
                }, outputFile);
            }
            if (report.VacuousConfiguration || report.ConfigurationError)
            {
                return 2;
            }
            if (snapshot.Graph.LoadStatus is { Degraded: true } degradedCheck && !includeDegraded)
            {
                if (string.Equals(degradedCheck.Backend, "il", StringComparison.OrdinalIgnoreCase) &&
                    degradedCheck.ProjectsLoaded < degradedCheck.ProjectsExpected)
                {
                    Console.Error.WriteLine($"Error: Partially built IL solution ({degradedCheck.ProjectsLoaded}/{degradedCheck.ProjectsExpected} projects loaded; missing: {string.Join(", ", degradedCheck.DegradedProjects ?? [])}). Build all projects, pass --backend roslyn, or pass --include-degraded.");
                    return 2;
                }

                if (!string.Equals(degradedCheck.Backend, "il", StringComparison.OrdinalIgnoreCase))
                {
                    var degradedNames = degradedCheck.DegradedProjects is { Count: > 0 }
                        ? $"; degraded: {string.Join(", ", degradedCheck.DegradedProjects)}"
                        : "";
                    Console.Error.WriteLine($"Error: Degraded Roslyn workspace ({degradedCheck.ProjectsLoaded}/{degradedCheck.ProjectsExpected} projects loaded cleanly{degradedNames}). Fix restore/compile errors or pass --include-degraded to evaluate rules against partial data.");
                    return 2;
                }
            }
            if (report.ErrorCount > 0 || (options.ContainsKey("fail-on-warning") && report.WarningCount > 0))
            {
                return 1;
            }
            return 0;
        }

        case "dead-code":
        {
            var scope = string.Equals(options.GetValueOrDefault("scope", "type").Trim(), "method", StringComparison.OrdinalIgnoreCase)
                ? NodeKind.Method
                : NodeKind.Type;
            var explicitNoPublic = options.ContainsKey("no-public-api-entry-points");
            var explicitPublicFlag = options.TryGetValue("public-api-entry-points", out var pubStr)
                ? !string.Equals(pubStr, "false", StringComparison.OrdinalIgnoreCase)
                : (bool?)null;
            var profile = options.GetValueOrDefault("profile");
            var effectiveProfile = !string.IsNullOrWhiteSpace(profile)
                ? profile
                : (explicitNoPublic || explicitPublicFlag.HasValue ? null : "auto");
            var treatPublicApi = !explicitNoPublic && (explicitPublicFlag ?? true);
            var filter = options.GetValueOrDefault("filter");
            var top = int.TryParse(options.GetValueOrDefault("top"), out var t) ? t : 100;
            IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null;
            IReadOnlyList<string>? excludePatterns = null;
            string? discoveredConfig;
            if (options.TryGetValue("rules", out var explicitDcRules))
            {
                if (string.IsNullOrWhiteSpace(explicitDcRules))
                {
                    var errMsg = "'--rules' path cannot be empty. Pass an existing .archlens.yaml/.yml file or omit '--rules' to auto-discover.";
                    WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_argument", errMsg, jsonOpts);
                    Console.Error.WriteLine($"Error: {errMsg}");
                    return 2;
                }
                var fullDcRules = Path.GetFullPath(explicitDcRules);
                if (!File.Exists(fullDcRules))
                {
                    var errMsg = $"Rules file not found: '{fullDcRules}'.";
                    WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "path_not_found", errMsg, jsonOpts);
                    Console.Error.WriteLine($"Error: {errMsg}");
                    Console.Error.WriteLine("Hint: Pass an existing .archlens.yaml/.yml file to --rules, or omit --rules to auto-discover.");
                    return 2;
                }
                if (!yamlProvider.CanLoad(fullDcRules))
                {
                    var errMsg = $"Unsupported rules file format '{fullDcRules}'. Expected a .yaml or .yml file.";
                    WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "invalid_data", errMsg, jsonOpts);
                    Console.Error.WriteLine($"Error: {errMsg}");
                    return 2;
                }
                discoveredConfig = fullDcRules;
            }
            else
            {
                discoveredConfig = YamlRuleSetProvider.DiscoverConfigFile(targetPath)
                    ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath);
            }
            if (!string.IsNullOrWhiteSpace(discoveredConfig) && yamlProvider.CanLoad(discoveredConfig))
            {
                var loadedAcks = yamlProvider.LoadDeadCodeAcknowledgements(discoveredConfig, scope);
                if (loadedAcks.Count > 0) acknowledged = loadedAcks;
                var loadedExcludes = yamlProvider.LoadDeadCodeExcludes(discoveredConfig, scope);
                if (loadedExcludes.Count > 0) excludePatterns = loadedExcludes;
            }
            var explicitPublicOverride = explicitNoPublic ? false : explicitPublicFlag;
            var report = analyzer.AnalyzeDeadCode(snapshot.Graph, scope, treatPublicApi, filter, top,
                plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null,
                testsExcluded: !includeTests,
                profile: effectiveProfile,
                acknowledged: acknowledged,
                treatPublicApiOverride: explicitPublicOverride,
                excludePatterns: excludePatterns);

            if (jsonOutput)
            {
                object payload = snapshot.Graph.LoadStatus is { } dcLs && (dcLs.Degraded || dcLs.Approximate)
                    ? new
                    {
                        report.Scope,
                        report.TotalEvaluated,
                        report.EntryPointCount,
                        report.UnreferencedCount,
                        report.Truncated,
                        report.ActiveDetectors,
                        report.ReferencesFromTestsExcluded,
                        report.ExcludedTestProjectCount,
                        report.Note,
                        report.Profile,
                        report.AcknowledgedCount,
                        report.Acknowledged,
                        loadStatus = dcLs,
                        report.Candidates
                    }
                    : report;
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    var ackPart = report.AcknowledgedCount is > 0 ? $", {report.AcknowledgedCount} acknowledged" : "";
                    w.WriteLine($"Dead Code ({report.Scope}, profile={report.Profile}): {report.UnreferencedCount} candidates{ackPart} / {report.TotalEvaluated} evaluated ({report.EntryPointCount} entry points)");
                    w.WriteLine($"Active detectors: {string.Join(", ", report.ActiveDetectors)}");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if (!string.IsNullOrWhiteSpace(report.Note))
                    {
                        w.WriteLine($"Note: {report.Note}");
                    }
                    foreach (var c in report.Candidates)
                    {
                        var loc = c.Location is not null ? $" at {c.Location.ToShortString()}" : "";
                        w.WriteLine($"  - [{c.Accessibility}] {c.FullName} — {c.Reason}{loc}");
                    }
                    if (report.Truncated || report.UnreferencedCount > report.Candidates.Count)
                    {
                        w.WriteLine($"  ... ({report.UnreferencedCount - report.Candidates.Count} more candidate(s) truncated; showing {report.Candidates.Count} of {report.UnreferencedCount}; pass --top to adjust)");
                    }
                }, outputFile);
            }
            return 0;
        }

        case "di":
        {
            if (extractor.Name == "IL")
            {
                Console.Error.WriteLine("Error: 'di' analysis requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not extract IServiceCollection registrations.");
                return 2;
            }
            var report = analyzer.AnalyzeDi(snapshot.Graph);
            var lifetimeFilter = options.GetValueOrDefault("lifetime");
            var projectFilter = options.GetValueOrDefault("project");
            var serviceFilter = options.GetValueOrDefault("service-type");
            var onlyCaptive = options.ContainsKey("only-captive");
            var onlyUnregistered = options.ContainsKey("only-unregistered");
            var includeRegs = options.ContainsKey("include-registrations");

            bool MatchesDiProject(string? typeId)
            {
                if (string.IsNullOrWhiteSpace(projectFilter)) return true;
                var proj = typeId is not null ? snapshot.Graph.FindNode(typeId)?.ProjectName : null;
                return proj is not null && (proj.Equals(projectFilter, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(proj, projectFilter));
            }

            bool MatchesDiService(string? typeId)
            {
                if (string.IsNullOrWhiteSpace(serviceFilter)) return true;
                return typeId is not null &&
                       (typeId.Contains(serviceFilter, StringComparison.OrdinalIgnoreCase) ||
                        GlobMatcher.IsMatch(typeId, serviceFilter));
            }

            ServiceLifetimeKind? parsedLifetimeFilter = null;
            if (!string.IsNullOrWhiteSpace(lifetimeFilter) && Enum.TryParse<ServiceLifetimeKind>(lifetimeFilter, true, out var lt))
            {
                parsedLifetimeFilter = lt;
            }

            var filteredRegs = report.Registrations.AsEnumerable();
            if (parsedLifetimeFilter.HasValue)
            {
                filteredRegs = filteredRegs.Where(r => r.Lifetime == parsedLifetimeFilter.Value);
            }
            if (!string.IsNullOrWhiteSpace(projectFilter))
            {
                filteredRegs = filteredRegs.Where(r =>
                    (r.ProjectName is not null && (r.ProjectName.Equals(projectFilter, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, projectFilter))) ||
                    MatchesDiProject(r.ServiceTypeId) ||
                    MatchesDiProject(r.ImplementationTypeId));
            }
            if (!string.IsNullOrWhiteSpace(serviceFilter))
            {
                filteredRegs = filteredRegs.Where(r =>
                    MatchesDiService(r.ServiceTypeId) ||
                    MatchesDiService(r.ImplementationTypeId));
            }
            var matchedRegs = filteredRegs.ToList();

            HashSet<string>? projectRegisteredTypes = null;
            if (!string.IsNullOrWhiteSpace(projectFilter))
            {
                projectRegisteredTypes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in report.Registrations)
                {
                    if (r.ProjectName is not null &&
                        (r.ProjectName.Equals(projectFilter, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, projectFilter)))
                    {
                        projectRegisteredTypes.Add(r.ServiceTypeId);
                        projectRegisteredTypes.Add(r.ImplementationTypeId);
                    }
                }
            }

            var matchedCaptives = report.CaptiveDependencies
                .Where(c => string.IsNullOrWhiteSpace(projectFilter) ||
                            MatchesDiProject(c.ConsumerTypeId) ||
                            MatchesDiProject(c.DependencyTypeId) ||
                            MatchesDiProject(c.ResolvedImplementationTypeId) ||
                            (projectRegisteredTypes is not null &&
                             (projectRegisteredTypes.Contains(c.ConsumerTypeId) ||
                              projectRegisteredTypes.Contains(c.DependencyTypeId) ||
                              projectRegisteredTypes.Contains(c.ResolvedImplementationTypeId))))
                .Where(c => string.IsNullOrWhiteSpace(serviceFilter) ||
                            MatchesDiService(c.ConsumerTypeId) ||
                            MatchesDiService(c.DependencyTypeId) ||
                            MatchesDiService(c.ResolvedImplementationTypeId))
                .Where(c => !parsedLifetimeFilter.HasValue ||
                            c.ConsumerLifetime == parsedLifetimeFilter.Value ||
                            c.DependencyLifetime == parsedLifetimeFilter.Value ||
                            (parsedLifetimeFilter.Value == ServiceLifetimeKind.Transient &&
                             c.DependencyPath.Contains("(Transient)", StringComparison.Ordinal)))
                .ToList();

            var matchedSingles = report.SingleImplementationInterfaces
                .Where(s => !onlyUnregistered || !s.IsDiRegistered)
                .Where(s => string.IsNullOrWhiteSpace(projectFilter) ||
                            MatchesDiProject(s.InterfaceTypeId) ||
                            MatchesDiProject(s.ImplementationTypeId))
                .Where(s => string.IsNullOrWhiteSpace(serviceFilter) ||
                            MatchesDiService(s.InterfaceTypeId) ||
                            MatchesDiService(s.ImplementationTypeId))
                .ToList();

            var hasDiFilters = parsedLifetimeFilter.HasValue || !string.IsNullOrWhiteSpace(projectFilter) || !string.IsNullOrWhiteSpace(serviceFilter);
            var hasSingleFilters = onlyUnregistered || !string.IsNullOrWhiteSpace(serviceFilter) || !string.IsNullOrWhiteSpace(projectFilter);
            var diLoadStatus = snapshot.Graph.LoadStatus is { } diLs && (diLs.Degraded || diLs.Approximate) ? diLs : null;
            if (jsonOutput)
            {
                WriteOutput(JsonSerializer.Serialize(new
                {
                    registrationCount = report.RegistrationCount,
                    matchedRegistrationCount = hasDiFilters ? (int?)matchedRegs.Count : null,
                    lifetimeCounts = new
                    {
                        singleton = report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                        scoped = report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                        transient = report.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
                    },
                    matchedLifetimeCounts = hasDiFilters
                        ? new
                        {
                            singleton = matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                            scoped = matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                            transient = matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
                        }
                        : null,
                    captiveDependencyCount = report.CaptiveDependencyCount,
                    matchedCaptiveDependencyCount = hasDiFilters ? (int?)matchedCaptives.Count : null,
                    singleImplementationCount = report.SingleImplementationCount,
                    matchedSingleImplementationCount = hasSingleFilters ? (int?)matchedSingles.Count : null,
                    loadStatus = diLoadStatus,
                    captiveDependencies = onlyUnregistered && !onlyCaptive ? null : matchedCaptives,
                    singleImplementationInterfaces = onlyCaptive ? null : matchedSingles,
                    registrations = includeRegs && !onlyCaptive ? matchedRegs : null
                }, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    var regCountLabel = hasDiFilters
                        ? $"{matchedRegs.Count}/{report.RegistrationCount}"
                        : $"{report.RegistrationCount}";
                    var captiveCountLabel = hasDiFilters
                        ? $"{matchedCaptives.Count}/{report.CaptiveDependencyCount}"
                        : $"{report.CaptiveDependencyCount}";
                    var singleCountLabel = hasSingleFilters
                        ? $"{matchedSingles.Count}/{report.SingleImplementationCount}"
                        : $"{report.SingleImplementationCount}";
                    w.WriteLine($"DI Analysis: {regCountLabel} registrations (Singleton: {matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton)}, Scoped: {matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped)}, Transient: {matchedRegs.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)}) | {captiveCountLabel} captive | {singleCountLabel} single-impl interfaces");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if ((!onlyUnregistered || onlyCaptive) && matchedCaptives.Count > 0)
                    {
                        w.WriteLine("\nCaptive Dependencies:");
                        foreach (var issue in matchedCaptives)
                        {
                            var loc = issue.Location is not null ? $" at {issue.Location.ToShortString()}" : "";
                            w.WriteLine($"  ! {issue.DependencyPath}{loc}");
                        }
                    }

                    if (!onlyCaptive && matchedSingles.Count > 0)
                    {
                        w.WriteLine("\nSingle-Implementation Interfaces:");
                        foreach (var s in matchedSingles.Take(25))
                        {
                            var diTag = s.IsDiRegistered ? "DI" : "non-DI";
                            w.WriteLine($"  - {s.InterfaceTypeId} -> {s.ImplementationTypeId} ({diTag}, {s.ConsumerCount} consumers)");
                        }
                        if (matchedSingles.Count > 25)
                        {
                            w.WriteLine($"  ... ({matchedSingles.Count - 25} more single-implementation interface(s) omitted; showing 25 of {matchedSingles.Count}; pass --json for full list)");
                        }
                    }

                    if (includeRegs && !onlyCaptive && matchedRegs.Count > 0)
                    {
                        w.WriteLine($"\nRegistrations ({matchedRegs.Count}):");
                        foreach (var r in matchedRegs.Take(100))
                        {
                            var keyPart = !string.IsNullOrWhiteSpace(r.ServiceKey) ? $", key={r.ServiceKey}" : "";
                            var loc = r.Location is not null ? $" at {r.Location.ToShortString()}" : "";
                            w.WriteLine($"  - [{r.Lifetime}{keyPart}] {r.ServiceTypeId} -> {r.ImplementationTypeId}{loc}");
                        }
                        if (matchedRegs.Count > 100)
                        {
                            w.WriteLine($"  ... ({matchedRegs.Count - 100} more registration(s) omitted; showing 100 of {matchedRegs.Count}; pass --json for full list)");
                        }
                    }
                }, outputFile);
            }
            if (snapshot.Graph.LoadStatus is { Degraded: true } degDi && !includeDegraded)
            {
                var degradedNames = degDi.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degDi.DegradedProjects)}"
                    : "";
                Console.Error.WriteLine($"Error: Degraded Roslyn workspace ({degDi.ProjectsLoaded}/{degDi.ProjectsExpected} projects loaded cleanly{degradedNames}); DI registrations may be incomplete. Fix restore/compile errors or pass --include-degraded to allow partial results.");
                return 2;
            }
            if (options.ContainsKey("fail-on-captive"))
            {
                if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
                {
                    Console.Error.WriteLine(snapshot.Graph.ExcludedTestProjectCount > 0
                        ? $"Error: 0 non-test projects were loaded ({snapshot.Graph.ExcludedTestProjectCount} test project(s) excluded). Pass --include-tests to include test projects."
                        : "Error: 0 projects were loaded in this workspace (nothing to check with --fail-on-captive).");
                    return 2;
                }
                if (matchedCaptives.Count > 0)
                {
                    return 1;
                }
            }
            return 0;
        }

        case "analyzers":
        {
            if (extractor.Name == "IL")
            {
                Console.Error.WriteLine("Error: 'analyzers' requires Roslyn source extraction (--backend roslyn on a .slnx/.sln/.csproj/source directory); IL backend does not run Roslyn DiagnosticAnalyzers.");
                return 2;
            }
            var top = int.TryParse(options.GetValueOrDefault("top"), out var t) ? t : 100;
            var effectiveMax = options.ContainsKey("top") ? top : (sarifOutput ? int.MaxValue : top);
            var minSev = ParseCliSeverity(options.GetValueOrDefault("min-severity") ?? "warning");
            var filter = options.GetValueOrDefault("filter");
            var report = analyzer.GetAnalyzerDiagnostics(
                snapshot.Graph, analyzerCategories, effectiveMax,
                minSeverity: minSev, filterPattern: filter, excludeDegradedProjects: !includeDegraded, elevated: elevateWarnings);
            if (sarifOutput)
            {
                var anDegradedExit2 = snapshot.Graph.LoadStatus is { Degraded: true } && !includeDegraded;
                List<string>? sarifWarnings = null;
                List<string>? sarifErrors = null;
                if (snapshot.Graph.LoadStatus is { Degraded: true } degAnSarif)
                {
                    var msg = degAnSarif.Note ?? $"Degraded workspace ({degAnSarif.ProjectsLoaded}/{degAnSarif.ProjectsExpected} projects loaded cleanly).";
                    if (anDegradedExit2) sarifErrors = [msg];
                    else sarifWarnings = [msg];
                }
                WriteOutput(
                    SarifExporter.Export(
                        analyzerDiagnostics: report.Diagnostics,
                        toolWarnings: sarifWarnings,
                        toolErrors: sarifErrors,
                        executionSuccessful: !anDegradedExit2,
                        rootPath: snapshot.Graph.RootPath),
                    outputFile);
            }
            else if (jsonOutput)
            {
                WriteOutput(JsonSerializer.Serialize(new
                {
                    snapshotId = snapshot.SnapshotId,
                    capturedAt = snapshot.CapturedAt,
                    loadStatus = snapshot.Graph.LoadStatus,
                    report
                }, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"Roslyn Analyzers [snapshot: {snapshot.SnapshotId}]: {report.TotalDiagnostics} diagnostics ({report.ErrorCount} errors, {report.WarningCount} warnings, {report.InfoCount} info)");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if (!string.IsNullOrWhiteSpace(report.Note))
                    {
                        w.WriteLine($"Note: {report.Note}");
                    }
                    foreach (var d in report.Diagnostics)
                    {
                        var loc = d.Location is not null ? $" at {d.Location.ToShortString()}" : "";
                        w.WriteLine($"  [{d.Severity}] {d.Id} ({d.Category}): {d.Message}{loc}");
                    }
                    if (report.Truncated || report.TotalDiagnostics > report.Diagnostics.Count)
                    {
                        w.WriteLine($"  ... ({report.TotalDiagnostics - report.Diagnostics.Count} more diagnostic(s) truncated; showing {report.Diagnostics.Count} of {report.TotalDiagnostics}; pass --top to adjust)");
                    }
                }, outputFile);
            }
            if (snapshot.Graph.LoadStatus is { Degraded: true } degradedAn && !includeDegraded)
            {
                var degradedNames = degradedAn.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degradedAn.DegradedProjects)}"
                    : "";
                Console.Error.WriteLine($"Error: Degraded Roslyn workspace ({degradedAn.ProjectsLoaded}/{degradedAn.ProjectsExpected} projects loaded cleanly{degradedNames}). Fix restore/compile errors or pass --include-degraded to run analyzers against partial data.");
                return 2;
            }
            return report.ErrorCount > 0 ? 1 : 0;
        }

        case "baseline":
        {
            if (snapshot.Graph.LoadStatus is { Degraded: true } degradedBase && !includeDegraded)
            {
                var degradedNames = degradedBase.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degradedBase.DegradedProjects)}"
                    : "";
                var errMsg = $"Refusing to save baseline from degraded workspace ({degradedBase.ProjectsLoaded}/{degradedBase.ProjectsExpected} projects loaded cleanly{degradedNames}). Fix restore/compile errors or pass --include-degraded to save a partial baseline.";
                WriteJsonCliErrorIfRequested(jsonOutput, sarifOutput, "degraded_workspace", errMsg, jsonOpts);
                Console.Error.WriteLine($"Error: {errMsg}");
                return 2;
            }
            var savePath = !string.IsNullOrWhiteSpace(outputFile)
                ? ResolveOutputFilePath(outputFile, BaselineStore.DefaultFileName)
                : Path.Combine(snapshot.Graph.RootPath, BaselineStore.DefaultFileName);
            BaselineStore.Save(savePath, snapshot with { RuleConfigurationFingerprint = ruleConfigurationFingerprint });

            if (jsonOutput)
            {
                WriteOutput(JsonSerializer.Serialize(new
                {
                    status = "baseline_saved",
                    baselineFile = savePath,
                    snapshotId = snapshot.SnapshotId,
                    capturedAt = snapshot.CapturedAt,
                    typeCount = snapshot.Graph.GetNodes(NodeKind.Type).Count(),
                    edgeCount = snapshot.Graph.Edges.Count,
                    loadStatus = snapshot.Graph.LoadStatus is { } blLs && (blLs.Degraded || blLs.Approximate) ? blLs : null
                }, jsonOpts), null);
            }
            else
            {
                Console.WriteLine($"Saved baseline '{snapshot.SnapshotId}' to {savePath} ({snapshot.Graph.GetNodes(NodeKind.Type).Count()} types, {snapshot.Graph.Edges.Count} edges).");
                if (snapshot.Graph.LoadStatus is { } blLs && (blLs.Degraded || blLs.Approximate))
                {
                    WriteLoadStatusTextNotice(Console.Out, blLs);
                }
            }
            return 0;
        }

        case "diff":
        {
            var baseline = preloadedBaseline ?? BaselineStore.Load(resolvedBaselinePath!);
            var scopeWarning = BaselineStore.GetScopeMismatchWarning(baseline, snapshot);
            var diffRules = CombineAndValidateCliRules(preloadedRules!, plugins.Rules);
            var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;
            var usesDefaultCycleDiff = !diffRules.OfType<NoCyclesRule>().Any();
            var diff = analyzer.DiffSnapshots(
                baseline, snapshot with { RuleConfigurationFingerprint = ruleConfigurationFingerprint },
                diffRules, plugins.MetricCalculators, extraDetectors,
                excludeDegradedProjects: !includeDegraded,
                rootNamespace: effectiveRootNamespace);
            var diffWorkspaceWarnings = CollectWorkspaceSelectionWarnings(snapshot.Graph);

            if (sarifOutput)
            {
                var sarifViolations = new List<RuleViolation>(diff.NewViolations);
                if (usesDefaultCycleDiff)
                {
                    foreach (var c in diff.AddedCycles)
                    {
                        var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                        sarifViolations.Add(new RuleViolation(
                            RuleId: "ARCHLENS-CYCLE-DIFF",
                            RuleName: "New dependency cycle introduced",
                            Severity: RuleSeverity.Error,
                            Message: $"New {c.Scope} cycle detected ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges): {display}",
                            NodeId: c.Nodes.FirstOrDefault(),
                            Location: c.SampleEdges?.FirstOrDefault()?.Location));
                    }
                }
                if (!string.IsNullOrWhiteSpace(scopeWarning))
                {
                    Console.Error.WriteLine(scopeWarning);
                }
                var diffSarifWarnings = new List<string>(diffWorkspaceWarnings);
                var diffSarifErrors = new List<string>();
                if (!string.IsNullOrWhiteSpace(scopeWarning))
                {
                    diffSarifWarnings.Add(scopeWarning);
                }
                var diffConfigExit2 = diff.VacuousConfiguration || diff.ConfigurationError;
                var diffDegradedExit2 = (snapshot.Graph.LoadStatus is { Degraded: true } || baseline.Graph.LoadStatus is { Degraded: true }) && !includeDegraded;
                if (diffConfigExit2)
                {
                    var diffCfgMsg = diff.Note;
                    if (string.IsNullOrWhiteSpace(diffCfgMsg))
                    {
                        var cfgMsgs = diff.NewViolations
                            .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var flag) && flag == "true")
                            .Select(v => v.Message)
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        diffCfgMsg = cfgMsgs.Count > 0 ? string.Join(" ", cfgMsgs) : "Invalid or vacuous rule configuration.";
                    }
                    diffSarifErrors.Add(diffCfgMsg);
                }
                else if (!string.IsNullOrWhiteSpace(diff.Note))
                {
                    diffSarifWarnings.Add(diff.Note);
                }
                if (baseline.Graph.LoadStatus is { Degraded: true } degBaseSarif)
                {
                    var degBaseMsg = $"Degraded baseline '{baseline.SnapshotId}' ({degBaseSarif.ProjectsLoaded}/{degBaseSarif.ProjectsExpected} projects loaded cleanly).";
                    if (diffDegradedExit2) diffSarifErrors.Add(degBaseMsg);
                    else diffSarifWarnings.Add(degBaseMsg);
                }
                if (snapshot.Graph.LoadStatus is { Degraded: true } degDiffSarif)
                {
                    var degMsg = degDiffSarif.Note ?? $"Degraded workspace during diff ({degDiffSarif.ProjectsLoaded}/{degDiffSarif.ProjectsExpected} projects loaded cleanly).";
                    if (diffDegradedExit2) diffSarifErrors.Add(degMsg);
                    else diffSarifWarnings.Add(degMsg);
                }
                WriteOutput(
                    SarifExporter.Export(
                        violations: sarifViolations,
                        toolWarnings: diffSarifWarnings.Count > 0 ? diffSarifWarnings : null,
                        toolErrors: diffSarifErrors.Count > 0 ? diffSarifErrors : null,
                        executionSuccessful: !diffConfigExit2 && !diffDegradedExit2,
                        rootPath: snapshot.Graph.RootPath),
                    outputFile);
            }
            else if (jsonOutput)
            {
                WriteOutput(JsonSerializer.Serialize(new
                {
                    targetPath = snapshot.TargetPath,
                    baselinePath = Path.GetFullPath(resolvedBaselinePath!),
                    rulesSource = preloadedRulesSource,
                    warning = scopeWarning,
                    warnings = diffWorkspaceWarnings.Count > 0 ? diffWorkspaceWarnings : null,
                    loadStatus = snapshot.Graph.LoadStatus is { } diffLs && (diffLs.Degraded || diffLs.Approximate) ? diffLs : null,
                    diff
                }, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"Architecture Diff ({diff.BaselineSnapshotId} -> {diff.CurrentSnapshotId}):");
                    foreach (var wsWarn in diffWorkspaceWarnings)
                    {
                        w.WriteLine($"  Warning: {wsWarn}");
                    }
                    if (snapshot.Graph.LoadStatus is { } diffTextLs && (diffTextLs.Degraded || diffTextLs.Approximate))
                    {
                        WriteLoadStatusTextNotice(w, diffTextLs);
                    }
                    if (!string.IsNullOrWhiteSpace(scopeWarning))
                    {
                        w.WriteLine($"  {scopeWarning}");
                    }
                    if (!string.IsNullOrWhiteSpace(diff.Note))
                    {
                        w.WriteLine($"  Warning: {diff.Note}");
                    }
                    w.WriteLine($"  Types delta: {diff.TypeCountDelta:+#;-#;0} | Edges delta: {diff.EdgeCountDelta:+#;-#;0} | Cycles delta: {diff.CycleCountDelta:+#;-#;0} | Violations delta: {diff.ViolationCountDelta:+#;-#;0}");
                    if (diff.AddedCycles.Count > 0)
                    {
                        w.WriteLine($"\nAdded Cycles ({diff.AddedCycles.Count}):");
                        foreach (var c in diff.AddedCycles)
                        {
                            var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                            w.WriteLine($"  + {c.Scope} ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display}");
                        }
                    }
                    if (diff.ResolvedCycles.Count > 0)
                    {
                        w.WriteLine($"\nResolved Cycles ({diff.ResolvedCycles.Count}):");
                        foreach (var c in diff.ResolvedCycles)
                        {
                            var display = c.CyclePath is { Count: >= 2 } ? string.Join(" -> ", c.CyclePath) : string.Join(" -> ", c.Nodes);
                            w.WriteLine($"  - ({c.Nodes.Count} nodes, {c.InternalEdgeCount} edges) {display}");
                        }
                    }
                    if (diff.NewViolations.Count > 0)
                    {
                        w.WriteLine($"\nNew Violations ({diff.NewViolations.Count}):");
                        foreach (var v in diff.NewViolations)
                        {
                            var loc = v.Location is not null ? $" at {v.Location.ToShortString()}" : "";
                            w.WriteLine($"  + [{v.Severity}] {v.RuleId}: {v.Message}{loc}");
                        }
                    }
                    if (diff.ResolvedViolations.Count > 0)
                    {
                        w.WriteLine($"\nResolved Violations ({diff.ResolvedViolations.Count}):");
                        foreach (var v in diff.ResolvedViolations)
                        {
                            w.WriteLine($"  - [{v.Severity}] {v.RuleId}: {v.Message}");
                        }
                    }
                }, outputFile);
            }

            if (diff.VacuousConfiguration || diff.ConfigurationError)
            {
                if (!string.IsNullOrWhiteSpace(diff.Note))
                {
                    Console.Error.WriteLine($"Error: {diff.Note}");
                }
                return 2;
            }
            if (baseline.Graph.LoadStatus is { Degraded: true } degradedBaselineDiff && !includeDegraded)
            {
                var degradedNames = degradedBaselineDiff.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degradedBaselineDiff.DegradedProjects)}"
                    : "";
                Console.Error.WriteLine($"Error: Refusing to diff against degraded baseline '{baseline.SnapshotId}' ({degradedBaselineDiff.ProjectsLoaded}/{degradedBaselineDiff.ProjectsExpected} projects loaded cleanly{degradedNames}). Re-capture baseline from a healthy workspace or pass --include-degraded.");
                return 2;
            }
            if (snapshot.Graph.LoadStatus is { Degraded: true } degradedDiff && !includeDegraded)
            {
                var degradedNames = degradedDiff.DegradedProjects is { Count: > 0 }
                    ? $"; degraded: {string.Join(", ", degradedDiff.DegradedProjects)}"
                    : "";
                Console.Error.WriteLine($"Error: Degraded workspace during diff ({degradedDiff.ProjectsLoaded}/{degradedDiff.ProjectsExpected} projects loaded cleanly{degradedNames}). Fix restore/compile errors or pass --include-degraded to compare partial data.");
                return 2;
            }
            var hasNewErrors = diff.NewViolations.Any(v => v.Severity == RuleSeverity.Error) ||
                               (usesDefaultCycleDiff && diff.AddedCycles.Count > 0);
            var hasNewWarningsOrErrors = hasNewErrors || diff.NewViolations.Any(v => v.Severity == RuleSeverity.Warning);
            return (options.ContainsKey("fail-on-new-errors") && hasNewErrors) ||
                   (options.ContainsKey("fail-on-new-warnings") && hasNewWarningsOrErrors) ? 1 : 0;
        }

        case "query":
        {
            var sqlEngine = new GraphSqlQueryEngine();
            var maxRows = int.TryParse(options.GetValueOrDefault("max-rows"), out var mr) ? mr : 100;
            var result = sqlEngine.Execute(snapshot.Graph, positional[1], maxRows, plugins.MetricCalculators);
            var capNote = maxRows > 500
                ? $"Requested --max-rows ({maxRows}) exceeded the 500-row ceiling; results were capped at 500 rows."
                : null;
            if (jsonOutput)
            {
                var qLs = snapshot.Graph.LoadStatus;
                object payload = qLs is not null || capNote is not null
                    ? new
                    {
                        result.Columns,
                        result.Rows,
                        result.RowCount,
                        result.Truncated,
                        note = capNote,
                        loadStatus = qLs
                    }
                    : result;
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine(string.Join(" | ", result.Columns));
                    w.WriteLine(new string('-', Math.Min(120, result.Columns.Sum(c => c.Length + 3))));
                    foreach (var row in result.Rows)
                    {
                        w.WriteLine(string.Join(" | ", result.Columns.Select(c =>
                        {
                            var val = row.GetValueOrDefault(c);
                            return val switch
                            {
                                null => "NULL",
                                IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
                                _ => val.ToString() ?? "NULL"
                            };
                        })));
                    }
                    if (result.Truncated)
                    {
                        var capNote = maxRows > 500 ? $" (requested --max-rows {maxRows} was capped at max 500)" : "";
                        w.WriteLine($"... (truncated at {result.RowCount} rows{capNote})");
                    }
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                }, outputFile);
            }
            return 0;
        }

        case "export":
        {
            var diagramFormat = options.GetValueOrDefault("format", "mermaid").Trim();
            var scopeStr = options.GetValueOrDefault("scope", "namespace").Trim();
            var scope = scopeStr.ToLowerInvariant() switch
            {
                "project" => NodeKind.Project,
                "type" => NodeKind.Type,
                "method" => NodeKind.Method,
                _ => NodeKind.Namespace
            };
            var filter = options.GetValueOrDefault("filter");
            var maxNodes = int.TryParse(options.GetValueOrDefault("max-nodes"), out var m) ? m : 60;
            var diagram = GraphVisualizer.Export(snapshot.Graph, diagramFormat, scope, filter, maxNodes);
            var defaultExt = diagramFormat.ToLowerInvariant() switch { "dot" => "archlens.dot", "structurizr" => "archlens.dsl", _ => "archlens.mmd" };
            WriteOutput(diagram, string.IsNullOrWhiteSpace(outputFile) ? null : ResolveOutputFilePath(outputFile, defaultExt));
            return 0;
        }

        case "report":
        {
            var rules = CombineAndValidateCliRules(preloadedRules!, plugins.Rules);
            foreach (var wsWarn in CollectWorkspaceSelectionWarnings(snapshot.Graph))
            {
                Console.Error.WriteLine($"Warning: {wsWarn}");
            }
            var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;
            var rulesReport = analyzer.CheckRules(snapshot.Graph, rules, maxViolations: 500, includeAnalyzerDiagnostics: includeAnalyzers, extraMetricCalculators: plugins.MetricCalculators, extraEntryPointDetectors: extraDetectors, excludeDegradedProjects: !includeDegraded, rootNamespace: effectiveRootNamespace, minAnalyzerSeverity: RuleSeverity.Warning);
            var diReport = analyzer.AnalyzeDi(snapshot.Graph);
            var configuredDeadRule = rules.OfType<NoDeadCodeRule>().FirstOrDefault();
            var deadScope = configuredDeadRule?.Scope ?? NodeKind.Type;
            var reportAck = new List<DeadCodeAcknowledgement>();
            var reportExcl = new List<string>();
            var reportRulesFile = options.GetValueOrDefault("rules")?.Trim()
                ?? (options.ContainsKey("preset")
                    ? null
                    : (YamlRuleSetProvider.DiscoverConfigFile(ResolveCliTargetRoot(targetPath))
                       ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath)
                       ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath)));
            if (!string.IsNullOrWhiteSpace(reportRulesFile) && yamlProvider.CanLoad(reportRulesFile))
            {
                reportAck.AddRange(yamlProvider.LoadDeadCodeAcknowledgements(reportRulesFile, deadScope));
                reportExcl.AddRange(yamlProvider.LoadDeadCodeExcludes(reportRulesFile, deadScope));
            }
            if (configuredDeadRule?.Acknowledgements is { Count: > 0 } ruleAcks)
            {
                reportAck.AddRange(ruleAcks);
            }
            if (configuredDeadRule?.ExcludePatterns is { Count: > 0 } ruleExcls)
            {
                reportExcl.AddRange(ruleExcls);
            }
            var deadPublicApi = configuredDeadRule?.TreatPublicApiAsEntryPoint ?? true;
            var deadTargetPattern = configuredDeadRule?.TargetPattern;
            var deadProfile = configuredDeadRule is not null
                ? (configuredDeadRule.Profile ?? (configuredDeadRule.TreatPublicApiOverride.HasValue ? null : "auto"))
                : "auto";
            var deadPublicApiOverride = configuredDeadRule?.TreatPublicApiOverride;
            var deadReport = analyzer.AnalyzeDeadCode(
                snapshot.Graph,
                deadScope,
                treatPublicApiAsEntryPoint: deadPublicApi,
                filterPattern: deadTargetPattern,
                maxItems: 100,
                extraDetectors: extraDetectors,
                profile: deadProfile,
                acknowledged: reportAck.Count > 0 ? reportAck : null,
                treatPublicApiOverride: deadPublicApiOverride,
                excludePatterns: reportExcl.Count > 0 ? reportExcl : null);

            ArchitectureSnapshot? baselineSnap = null;
            var baselinePath = options.GetValueOrDefault("baseline")?.Trim()
                ?? BaselineStore.DiscoverBaselineFile(ResolveCliTargetRoot(targetPath))
                ?? BaselineStore.DiscoverBaselineFile(targetPath);
            if (!string.IsNullOrWhiteSpace(baselinePath) && File.Exists(baselinePath))
            {
                baselineSnap = BaselineStore.Load(baselinePath);
            }

            var scopeStr = options.GetValueOrDefault("scope", "namespace").Trim();
            var matrixScope = scopeStr.ToLowerInvariant() switch
            {
                "project" => NodeKind.Project,
                "type" => NodeKind.Type,
                _ => NodeKind.Namespace
            };

            var html = HtmlReportGenerator.Generate(snapshot, rulesReport, diReport, deadReport, baselineSnap, rules, matrixScope, extraMetricCalculators: plugins.MetricCalculators, extraEntryPointDetectors: extraDetectors);
            var reportPath = !string.IsNullOrWhiteSpace(outputFile)
                ? ResolveOutputFilePath(outputFile, "archlens-report.html")
                : Path.Combine(Directory.GetCurrentDirectory(), "archlens-report.html");
            WriteOutput(html, reportPath);
            if (rulesReport.VacuousConfiguration || rulesReport.ConfigurationError)
            {
                Console.Error.WriteLine($"Error: {rulesReport.Note ?? "Invalid rule configuration detected."}");
                return 2;
            }
            if (snapshot.Graph.LoadStatus is { Degraded: true } degradedRep && !includeDegraded)
            {
                Console.Error.WriteLine($"Error: Workspace load was degraded ({degradedRep.ProjectsLoaded}/{degradedRep.ProjectsExpected} projects loaded cleanly). Report written to '{reportPath}' with degraded warning; fix build/restore errors or pass --include-degraded.");
                return 2;
            }
            return 0;
        }

        case "inspect":
        {
            var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(snapshot.Graph, positional[1]);
            if (ambiguous.Count > 1)
            {
                var hasDupFullName = ambiguous.GroupBy(c => c.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1);
                var candidateNames = ambiguous.Take(15).Select(c => hasDupFullName ? c.Id : c.FullName).ToList();
                var msg = $"Ambiguous symbol '{positional[1]}' matched {ambiguous.Count} symbols. Pass a fully-qualified name{(hasDupFullName ? " (with ProjectName:: prefix)" : "")}.";
                if (jsonOutput)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(new { error = "ambiguous_symbol", message = msg, candidates = candidateNames }, jsonOpts));
                }
                else
                {
                    Console.Error.WriteLine(msg);
                    foreach (var name in candidateNames)
                    {
                        Console.Error.WriteLine($"  - {name}");
                    }
                    if (ambiguous.Count > 15)
                    {
                        Console.Error.WriteLine($"  ... ({ambiguous.Count - 15} more matching symbol(s) omitted; showing 15 of {ambiguous.Count})");
                    }
                }
                return 2;
            }
            if (resolvedNode is null)
            {
                var msg = $"Symbol '{positional[1]}' not found.";
                if (jsonOutput)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(new { error = "symbol_not_found", message = msg }, jsonOpts));
                }
                else
                {
                    Console.Error.WriteLine(msg);
                }
                return 1;
            }

            var report = analyzer.InspectSymbol(snapshot.Graph, resolvedNode.Id, plugins.MetricCalculators)!;

            if (jsonOutput)
            {
                var inspLs = snapshot.Graph.LoadStatus;
                var isApproxInsp = inspLs?.Approximate == true;
                object? metricsPayload = report.Metrics is not null && isApproxInsp
                    ? new
                    {
                        report.Metrics.NodeId,
                        report.Metrics.Name,
                        report.Metrics.Kind,
                        report.Metrics.AfferentCoupling,
                        report.Metrics.EfferentCoupling,
                        report.Metrics.Instability,
                        report.Metrics.Abstractness,
                        report.Metrics.DistanceFromMainSequence,
                        report.Metrics.CyclomaticComplexity,
                        report.Metrics.MaxMethodComplexity,
                        report.Metrics.LineCount,
                        report.Metrics.ConstructorParameterCount,
                        report.Metrics.Location,
                        cognitiveComplexity = (int?)null,
                        maxMethodCognitiveComplexity = (int?)null,
                        report.Metrics.Lcom4,
                        report.Metrics.CustomMetrics
                    }
                    : report.Metrics;
                object payload = inspLs is not null && (inspLs.Degraded || inspLs.Approximate)
                    ? new
                    {
                        report.Node,
                        metrics = metricsPayload,
                        report.OutgoingDependencies,
                        report.IncomingDependents,
                        loadStatus = inspLs
                    }
                    : report;
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"{report.Node.FullName} ({report.Node.TypeKind?.ToString() ?? report.Node.Kind.ToString()}, {report.Node.Location?.ToShortString() ?? "no source"})");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if (report.Metrics is not null)
                    {
                        var customPart = report.Metrics.CustomMetrics is { Count: > 0 }
                            ? $", {string.Join(", ", report.Metrics.CustomMetrics.Select(kv => $"{kv.Key}={kv.Value.ToString("0.##", CultureInfo.InvariantCulture)}"))}"
                            : "";
                        var maxCogPart = snapshot.Graph.LoadStatus?.Approximate == true
                            ? string.Empty
                            : $", maxCog={report.Metrics.MaxMethodCognitiveComplexity}";
                        w.WriteLine($"Metrics: maxCC={report.Metrics.MaxMethodComplexity}{maxCogPart}, LCOM4={report.Metrics.Lcom4}, Ca={report.Metrics.AfferentCoupling}, Ce={report.Metrics.EfferentCoupling}, I={report.Metrics.Instability.ToString("0.00", CultureInfo.InvariantCulture)}, LOC={report.Metrics.LineCount}{customPart}");
                    }
                    w.WriteLine($"Outgoing ({report.OutgoingDependencies.Count}):");
                    foreach (var d in report.OutgoingDependencies)
                    {
                        w.WriteLine($"  -> {d.TargetId} [{string.Join(", ", d.Kinds)}]");
                    }
                    w.WriteLine($"Incoming ({report.IncomingDependents.Count}):");
                    foreach (var d in report.IncomingDependents)
                    {
                        w.WriteLine($"  <- {d.TargetId} [{string.Join(", ", d.Kinds)}]");
                    }
                }, outputFile);
            }
            return 0;
        }

        case "impact":
        {
            var (resolvedNode, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(snapshot.Graph, positional[1]);
            if (ambiguous.Count > 1)
            {
                var hasDupFullName = ambiguous.GroupBy(c => c.FullName, StringComparer.Ordinal).Any(g => g.Count() > 1);
                var candidateNames = ambiguous.Take(15).Select(c => hasDupFullName ? c.Id : c.FullName).ToList();
                var msg = $"Ambiguous symbol '{positional[1]}' matched {ambiguous.Count} symbols. Pass a fully-qualified name{(hasDupFullName ? " (with ProjectName:: prefix)" : "")}.";
                if (jsonOutput)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(new { error = "ambiguous_symbol", message = msg, candidates = candidateNames }, jsonOpts));
                }
                else
                {
                    Console.Error.WriteLine(msg);
                    foreach (var name in candidateNames)
                    {
                        Console.Error.WriteLine($"  - {name}");
                    }
                    if (ambiguous.Count > 15)
                    {
                        Console.Error.WriteLine($"  ... ({ambiguous.Count - 15} more matching symbol(s) omitted; showing 15 of {ambiguous.Count})");
                    }
                }
                return 2;
            }
            if (resolvedNode is null)
            {
                var msg = $"Symbol '{positional[1]}' not found.";
                if (jsonOutput)
                {
                    Console.Out.WriteLine(JsonSerializer.Serialize(new { error = "symbol_not_found", message = msg }, jsonOpts));
                }
                else
                {
                    Console.Error.WriteLine(msg);
                }
                return 1;
            }

            var depth = int.TryParse(options.GetValueOrDefault("depth"), out var d) ? d : 4;
            var excludeRegs = !string.Equals(options.GetValueOrDefault("exclude-registrations"), "false", StringComparison.OrdinalIgnoreCase);
            var strict = options.ContainsKey("strict");
            var result = analyzer.AnalyzeImpact(snapshot.Graph, resolvedNode.Id, depth, 50, excludeRegs, includeTests, strict)!;

            if (jsonOutput)
            {
                var impLs = snapshot.Graph.LoadStatus is { } ls && (ls.Degraded || ls.Approximate) ? ls : null;
                object payload = summaryOnly
                    ? new
                    {
                        result.TargetNodeId,
                        result.TargetFullName,
                        result.DirectDependentsCount,
                        result.TotalTransitiveDependentsCount,
                        result.AffectedProjects,
                        result.ExcludedRegistrationCount,
                        result.ExcludedTestCount,
                        result.Note,
                        loadStatus = impLs
                    }
                    : impLs is not null
                        ? new
                        {
                            result.TargetNodeId,
                            result.TargetFullName,
                            result.DirectDependentsCount,
                            result.TotalTransitiveDependentsCount,
                            result.AffectedProjects,
                            result.ImpactedNodes,
                            result.Truncated,
                            result.ReturnedCount,
                            result.ExcludedRegistrationCount,
                            result.ExcludedTestCount,
                            result.Note,
                            loadStatus = impLs
                        }
                        : result;
                WriteOutput(JsonSerializer.Serialize(payload, jsonOpts), outputFile);
            }
            else
            {
                WriteTextOutput(w =>
                {
                    w.WriteLine($"Blast Radius for {result.TargetFullName}:");
                    w.WriteLine($"Direct dependents: {result.DirectDependentsCount} | Total transitive: {result.TotalTransitiveDependentsCount}");
                    w.WriteLine($"Affected projects: {string.Join(", ", result.AffectedProjects)}");
                    WriteLoadStatusTextNotice(w, snapshot.Graph.LoadStatus);
                    if (!string.IsNullOrWhiteSpace(result.Note))
                    {
                        w.WriteLine($"Note: {result.Note}");
                    }
                    if (!summaryOnly)
                    {
                        foreach (var node in result.ImpactedNodes)
                        {
                            var cat = node.Category != "consumer" ? $" [{node.Category}]" : "";
                            w.WriteLine($"  [d={node.Distance}]{cat} {node.FullName} ({node.Location?.ToShortString() ?? node.ProjectName})");
                        }
                        if (result.Truncated)
                        {
                            w.WriteLine($"  ... ({result.TotalTransitiveDependentsCount - result.ImpactedNodes.Count} more dependent(s) truncated; showing {result.ImpactedNodes.Count}/{result.TotalTransitiveDependentsCount})");
                        }
                    }
                }, outputFile);
            }
            return 0;
        }

        case "batch":
        {
            if (options.TryGetValue("format", out var batchFmt) &&
                !batchFmt.Trim().Equals("json", StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"Error: 'batch' only supports JSON output (received '--format {batchFmt}'). Remove '--format {batchFmt}' or use '--format json'.");
                return 2;
            }
            var rawCommands = options.TryGetValue("commands", out var cmdStr)
                ? cmdStr
                : File.ReadAllText(Path.GetFullPath(options["file"]));
            var subCommands = SplitBatchCommands(rawCommands);

            var batchResults = new Dictionary<string, object?>(StringComparer.Ordinal);
            IReadOnlyList<IArchitectureRule> basePreloaded = preloadedRules ?? [
                new NoCyclesRule("BUILTIN-001", "No project cycles", "Projects must form a DAG.", RuleSeverity.Error, NodeKind.Project),
                new NoCyclesRule("BUILTIN-002", "No namespace cycles", "Namespaces must form a DAG.", RuleSeverity.Warning, NodeKind.Namespace)
            ];
            var defaultRules = plugins.Rules.Count > 0 ? [.. basePreloaded, .. plugins.Rules] : basePreloaded;
            var extraDetectors = plugins.EntryPointDetectors.Count > 0 ? plugins.EntryPointDetectors : null;
            var batchExitCode = 0;

            static string AllocateBatchKey(Dictionary<string, object?> dict, string rawKey)
            {
                if (!dict.ContainsKey(rawKey)) return rawKey;
                var n = 2;
                while (dict.ContainsKey($"{rawKey} #{n}")) n++;
                return $"{rawKey} #{n}";
            }

            var batchErrors = new List<string>();
            var hasTopLevelPreset = options.ContainsKey("preset");

            foreach (var sub in subCommands)
            {
                var parts = SplitBatchArgs(sub);
                if (parts.Length == 0) continue;
                var subCmd = parts[0].ToLowerInvariant();
                var resultKey = AllocateBatchKey(batchResults, sub);
                try
                {
                    var subOpts = ParseBatchSubOptions(subCmd, parts);
                    switch (subCmd)
                    {
                        case "overview":
                        {
                            var ov = analyzer.GetOverview(snapshot);
                            if (!subOpts.ContainsKey("include-methods") &&
                                !options.ContainsKey("include-methods") &&
                                ov.MethodsIncluded)
                            {
                                var nonMethodNodeIds = snapshot.Graph.Nodes
                                    .Where(n => n.Kind != NodeKind.Method)
                                    .Select(n => n.Id)
                                    .ToHashSet(StringComparer.Ordinal);
                                var nonMethodEdgeCount = snapshot.Graph.Edges.Count(e =>
                                    nonMethodNodeIds.Contains(e.FromId) && nonMethodNodeIds.Contains(e.ToId));
                                ov = ov with
                                {
                                    MethodCount = null,
                                    MethodsIncluded = false,
                                    DependencyEdgeCount = nonMethodEdgeCount
                                };
                            }
                            batchResults[resultKey] = subOpts.ContainsKey("summary-only")
                                ? new
                                {
                                    ov.SnapshotId,
                                    ov.TargetPath,
                                    ov.CapturedAt,
                                    ov.ProjectCount,
                                    ov.NamespaceCount,
                                    ov.TypeCount,
                                    ov.MethodCount,
                                    ov.MethodsIncluded,
                                    ov.DependencyEdgeCount,
                                    ov.ProjectCycleCount,
                                    ov.NamespaceCycleCount,
                                    ov.NamespaceCycleCountRaw,
                                    ov.SuppressedNamespaceCycles,
                                    ov.LoadStatus
                                }
                                : ov;
                            break;
                        }
                        case "hotspots":
                        {
                            var sb = subOpts.GetValueOrDefault("by", "complexity").Trim();
                            var tn = subOpts.TryGetValue("top", out var topRaw) ? int.Parse(topRaw, CultureInfo.InvariantCulture) : 15;
                            var sc = subOpts.GetValueOrDefault("scope", "type").Trim().ToLowerInvariant() switch
                            {
                                "namespace" => NodeKind.Namespace,
                                "method" => NodeKind.Method,
                                _ => NodeKind.Type
                            };
                            var flt = subOpts.GetValueOrDefault("filter");
                            var hsReport = analyzer.GetHotspots(snapshot.Graph, sb, flt, sc, tn, plugins.MetricCalculators);
                            var isGodClassSort = sb.ToLowerInvariant() is "god_class" or "godclass";
                            var isApprox = snapshot.Graph.LoadStatus?.Approximate == true;
                            if (isGodClassSort || isApprox)
                            {
                                batchResults[resultKey] = new
                                {
                                    hsReport.Scope,
                                    hsReport.SortBy,
                                    hsReport.TotalEvaluated,
                                    matchedCount = hsReport.MatchedCount,
                                    note = hsReport.Note,
                                    items = hsReport.Items.Select(item => new
                                    {
                                        item.NodeId,
                                        item.Name,
                                        item.Kind,
                                        item.AfferentCoupling,
                                        item.EfferentCoupling,
                                        item.Instability,
                                        item.Abstractness,
                                        item.DistanceFromMainSequence,
                                        item.CyclomaticComplexity,
                                        item.MaxMethodComplexity,
                                        item.LineCount,
                                        item.ConstructorParameterCount,
                                        item.Location,
                                        cognitiveComplexity = isApprox ? (int?)null : item.CognitiveComplexity,
                                        maxMethodCognitiveComplexity = isApprox ? (int?)null : item.MaxMethodCognitiveComplexity,
                                        item.Lcom4,
                                        item.CustomMetrics,
                                        godClassScore = isGodClassSort ? (double?)ArchitectureAnalyzerService.ComputeGodClassScore(item) : null
                                    }).ToList()
                                };
                            }
                            else
                            {
                                batchResults[resultKey] = hsReport;
                            }
                            break;
                        }
                        case "check":
                        {
                            var subPreset = subOpts.GetValueOrDefault("preset");
                            var subRulesPath = subOpts.GetValueOrDefault("rules");
                            var explicitSubRootNs = subOpts.GetValueOrDefault("root-namespace");
                            var isStandaloneSubPreset = !string.IsNullOrWhiteSpace(subPreset) && string.IsNullOrWhiteSpace(subRulesPath);
                            string? subYamlRootNs = null;
                            IReadOnlyList<IArchitectureRule> subRules = defaultRules;
                            var subRootNsDiffers = !string.IsNullOrWhiteSpace(explicitSubRootNs) &&
                                !string.Equals(explicitSubRootNs.Trim(), rootNamespaceOption?.Trim(), StringComparison.OrdinalIgnoreCase);
                            if (!string.IsNullOrWhiteSpace(subPreset) || !string.IsNullOrWhiteSpace(subRulesPath) || subRootNsDiffers)
                            {
                                var custom = new List<IArchitectureRule>();
                                List<string>? effectivePresetTokens = null;
                                if (!string.IsNullOrWhiteSpace(subPreset))
                                {
                                    var presetTokens = subPreset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                                    if (presetTokens.Length == 0)
                                    {
                                        throw new ArgumentException("'--preset' value cannot be empty.");
                                    }
                                    effectivePresetTokens = presetTokens.ToList();
                                }
                                else if (hasTopLevelPreset && !string.IsNullOrWhiteSpace(presetOption))
                                {
                                    effectivePresetTokens = presetOption.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                                }

                                var effectiveSubRulesPath = !string.IsNullOrWhiteSpace(subRulesPath)
                                    ? subRulesPath
                                    : (subRootNsDiffers && !hasTopLevelPreset
                                        ? (options.GetValueOrDefault("rules")
                                           ?? YamlRuleSetProvider.DiscoverConfigFile(ResolveCliTargetRoot(targetPath))
                                           ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath))
                                        : options.GetValueOrDefault("rules"));

                                if (!string.IsNullOrWhiteSpace(effectiveSubRulesPath) && (!isStandaloneSubPreset || !string.IsNullOrWhiteSpace(subRulesPath)))
                                {
                                    var fp = Path.GetFullPath(effectiveSubRulesPath);
                                    if (!File.Exists(fp)) throw new InvalidDataException($"Rules file not found: '{fp}'.");
                                    if (!yamlProvider.CanLoad(fp)) throw new InvalidDataException($"Unsupported rules file format '{fp}'. Expected a .yaml or .yml file.");
                                    var loadedSub = yamlProvider.LoadRules(fp, explicitSubRootNs ?? rootNamespaceOption, effectivePresetTokens);
                                    if (loadedSub.Count == 0 && !yamlProvider.HasPolicyMetadata(fp))
                                    {
                                        throw new InvalidDataException($"Rules file '{fp}' defines 0 rules and no preset.");
                                    }
                                    custom = ArchitecturePresets.MergeRulesById(custom, loadedSub);
                                    subYamlRootNs = yamlProvider.LoadRootNamespace(fp);
                                }
                                else if (effectivePresetTokens is { Count: > 0 })
                                {
                                    var seenSubPresets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    foreach (var pName in effectivePresetTokens)
                                    {
                                        var canonicalP = ArchitecturePresets.TryResolvePresetId(pName, out var rp) ? rp : pName;
                                        if (seenSubPresets.Add(canonicalP))
                                        {
                                            custom = ArchitecturePresets.MergeRulesById(custom, ArchitecturePresets.CreateRules(pName, explicitSubRootNs ?? rootNamespaceOption));
                                        }
                                    }
                                }
                                if (plugins.Rules.Count > 0) custom = CombineAndValidateCliRules(custom, plugins.Rules).ToList();
                                subRules = custom.Count > 0 ? custom : defaultRules;
                            }
                            else
                            {
                                subRules = CombineAndValidateCliRules(basePreloaded, plugins.Rules);
                            }
                            var subRootNs = isStandaloneSubPreset
                                ? (explicitSubRootNs ?? rootNamespaceOption)
                                : (explicitSubRootNs ?? rootNamespaceOption ?? subYamlRootNs ?? effectiveRootNamespace);
                            var subIncludeDegraded = includeDegraded || subOpts.ContainsKey("include-degraded");
                            var subIncludeAnalyzers = topLevelIncludeAnalyzers || subOpts.ContainsKey("include-analyzers");
                            var checkRes = analyzer.CheckRules(snapshot.Graph, subRules, int.MaxValue, subIncludeAnalyzers, plugins.MetricCalculators, extraDetectors, !subIncludeDegraded, subRootNs, minAnalyzerSeverity: RuleSeverity.Warning);
                            batchResults[resultKey] = subOpts.ContainsKey("summary-only")
                                ? new
                                {
                                    checkRes.RulesEvaluated,
                                    checkRes.TotalViolations,
                                    checkRes.ErrorCount,
                                    checkRes.WarningCount,
                                    checkRes.InfoCount,
                                    checkRes.Truncated,
                                    checkRes.SkippedDegradedProjects,
                                    checkRes.SuppressedCycles,
                                    checkRes.EvaluatedRules,
                                    checkRes.Note,
                                    checkRes.VacuousConfiguration,
                                    checkRes.AcknowledgedDeadCode,
                                    checkRes.AcknowledgedViolationCount,
                                    checkRes.ConfigurationError
                                }
                                : checkRes;
                            var failWarn = options.ContainsKey("fail-on-warning") || subOpts.ContainsKey("fail-on-warning");
                            if (checkRes.VacuousConfiguration || checkRes.ConfigurationError)
                            {
                                batchExitCode = Math.Max(batchExitCode, 2);
                                var cfgMsg = checkRes.Note;
                                if (string.IsNullOrWhiteSpace(cfgMsg))
                                {
                                    var cfgViolations = checkRes.Violations
                                        .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var flag) && flag == "true")
                                        .Select(v => v.Message)
                                        .Distinct(StringComparer.Ordinal)
                                        .ToList();
                                    cfgMsg = cfgViolations.Count > 0 ? string.Join(" ", cfgViolations) : "Invalid or vacuous rule configuration.";
                                }
                                batchErrors.Add($"[{resultKey}] {cfgMsg}");
                            }
                            else if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
                            {
                                batchExitCode = Math.Max(batchExitCode, 2);
                                batchErrors.Add($"[{resultKey}] No analyzable projects were loaded in this workspace.");
                            }
                            else if (snapshot.Graph.LoadStatus is { Degraded: true } degChk && !subIncludeDegraded)
                            {
                                batchExitCode = Math.Max(batchExitCode, 2);
                                batchErrors.Add($"[{resultKey}] Degraded workspace ({degChk.ProjectsLoaded}/{degChk.ProjectsExpected} projects loaded cleanly). Pass --include-degraded to allow partial checks.");
                            }
                            else if (checkRes.ErrorCount > 0 || (failWarn && checkRes.WarningCount > 0))
                            {
                                batchExitCode = Math.Max(batchExitCode, 1);
                            }
                            break;
                        }
                        case "dead-code":
                        {
                            var sc = string.Equals(subOpts.GetValueOrDefault("scope")?.Trim(), "method", StringComparison.OrdinalIgnoreCase) ? NodeKind.Method : NodeKind.Type;
                            var subExplicitNoPublic = subOpts.ContainsKey("no-public-api-entry-points");
                            var subExplicitPublicFlag = subOpts.TryGetValue("public-api-entry-points", out var subPubStr)
                                ? !string.Equals(subPubStr, "false", StringComparison.OrdinalIgnoreCase)
                                : (bool?)null;
                            var rawProf = subOpts.GetValueOrDefault("profile");
                            var prof = !string.IsNullOrWhiteSpace(rawProf)
                                ? rawProf
                                : (subExplicitNoPublic || subExplicitPublicFlag.HasValue ? null : "auto");
                            var subTreatPublicApi = !subExplicitNoPublic && (subExplicitPublicFlag ?? true);
                            var subPublicOverride = subExplicitNoPublic ? false : subExplicitPublicFlag;
                            var flt = subOpts.GetValueOrDefault("filter");
                            var tn = subOpts.TryGetValue("top", out var topRaw) ? int.Parse(topRaw, CultureInfo.InvariantCulture) : 100;
                            IReadOnlyList<DeadCodeAcknowledgement>? subAck = null;
                            IReadOnlyList<string>? subExcl = null;
                            var subRulesFile = subOpts.GetValueOrDefault("rules");
                            if (!string.IsNullOrWhiteSpace(subRulesFile))
                            {
                                var fp = Path.GetFullPath(subRulesFile);
                                if (!File.Exists(fp)) throw new InvalidDataException($"Rules file not found: '{fp}'.");
                                if (!yamlProvider.CanLoad(fp)) throw new InvalidDataException($"Unsupported rules file format '{fp}'. Expected a .yaml or .yml file.");
                                subAck = yamlProvider.LoadDeadCodeAcknowledgements(fp, sc);
                                subExcl = yamlProvider.LoadDeadCodeExcludes(fp, sc);
                            }
                            else
                            {
                                var disc = options.GetValueOrDefault("rules")
                                    ?? YamlRuleSetProvider.DiscoverConfigFile(ResolveCliTargetRoot(targetPath))
                                    ?? YamlRuleSetProvider.DiscoverConfigFile(targetPath)
                                    ?? YamlRuleSetProvider.DiscoverConfigFile(snapshot.Graph.RootPath);
                                if (!string.IsNullOrWhiteSpace(disc) && yamlProvider.CanLoad(disc))
                                {
                                    subAck = yamlProvider.LoadDeadCodeAcknowledgements(disc, sc);
                                    subExcl = yamlProvider.LoadDeadCodeExcludes(disc, sc);
                                }
                            }
                            batchResults[resultKey] = analyzer.AnalyzeDeadCode(
                                snapshot.Graph, sc, subTreatPublicApi, flt, tn, extraDetectors, !includeTests,
                                profile: prof,
                                acknowledged: subAck is { Count: > 0 } ? subAck : null,
                                treatPublicApiOverride: subPublicOverride,
                                excludePatterns: subExcl is { Count: > 0 } ? subExcl : null);
                            break;
                        }
                        case "di":
                        {
                            var diRes = analyzer.AnalyzeDi(snapshot.Graph);
                            var subIncludeDegraded = includeDegraded || subOpts.ContainsKey("include-degraded");
                            var failCaptive = options.ContainsKey("fail-on-captive") || subOpts.ContainsKey("fail-on-captive");
                            var subOnlyCaptive = subOpts.ContainsKey("only-captive");
                            var subOnlyUnreg = subOpts.ContainsKey("only-unregistered");
                            var subIncludeRegs = subOpts.ContainsKey("include-registrations");
                            var subLifetime = subOpts.GetValueOrDefault("lifetime");
                            var subProject = subOpts.GetValueOrDefault("project");
                            var subServiceType = subOpts.GetValueOrDefault("service-type");

                            ServiceLifetimeKind? parsedSubLt = null;
                            if (!string.IsNullOrWhiteSpace(subLifetime))
                            {
                                if (subLifetime.Contains(',', StringComparison.Ordinal) ||
                                    int.TryParse(subLifetime.Trim(), out _) ||
                                    !Enum.TryParse<ServiceLifetimeKind>(subLifetime.Trim(), true, out var ltVal) ||
                                    !Enum.IsDefined(typeof(ServiceLifetimeKind), ltVal))
                                {
                                    throw new ArgumentException($"Unknown DI lifetime '{subLifetime}'. Supported values: 'singleton', 'scoped', 'transient'.");
                                }
                                parsedSubLt = ltVal;
                            }
                            if (!string.IsNullOrWhiteSpace(subProject)) GlobMatcher.ValidatePattern(subProject, "'--project'");
                            if (!string.IsNullOrWhiteSpace(subServiceType)) GlobMatcher.ValidatePattern(subServiceType, "'--service-type'");

                            bool MatchesSubProj(string? typeId)
                            {
                                if (string.IsNullOrWhiteSpace(subProject)) return true;
                                var proj = typeId is not null ? snapshot.Graph.FindNode(typeId)?.ProjectName : null;
                                return proj is not null && (proj.Equals(subProject, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(proj, subProject));
                            }
                            bool MatchesSubSvc(string? typeId)
                            {
                                if (string.IsNullOrWhiteSpace(subServiceType)) return true;
                                return typeId is not null && (typeId.Contains(subServiceType, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(typeId, subServiceType));
                            }

                            var fRegs = diRes.Registrations.AsEnumerable();
                            if (parsedSubLt.HasValue) fRegs = fRegs.Where(r => r.Lifetime == parsedSubLt.Value);
                            if (!string.IsNullOrWhiteSpace(subProject))
                                fRegs = fRegs.Where(r => (!string.IsNullOrWhiteSpace(r.ProjectName) && (r.ProjectName.Equals(subProject, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, subProject))) || MatchesSubProj(r.ServiceTypeId) || MatchesSubProj(r.ImplementationTypeId));
                            if (!string.IsNullOrWhiteSpace(subServiceType))
                                fRegs = fRegs.Where(r => MatchesSubSvc(r.ServiceTypeId) || MatchesSubSvc(r.ImplementationTypeId));
                            var filteredRegList = fRegs.ToList();

                            HashSet<string>? subProjRegTypes = null;
                            if (!string.IsNullOrWhiteSpace(subProject))
                            {
                                subProjRegTypes = new HashSet<string>(StringComparer.Ordinal);
                                foreach (var r in diRes.Registrations)
                                {
                                    if (!string.IsNullOrWhiteSpace(r.ProjectName) &&
                                        (r.ProjectName.Equals(subProject, StringComparison.OrdinalIgnoreCase) || GlobMatcher.IsMatch(r.ProjectName, subProject)))
                                    {
                                        subProjRegTypes.Add(r.ServiceTypeId);
                                        subProjRegTypes.Add(r.ImplementationTypeId);
                                    }
                                }
                            }

                            var fCaptives = diRes.CaptiveDependencies.AsEnumerable();
                            if (parsedSubLt.HasValue) fCaptives = fCaptives.Where(c => c.ConsumerLifetime == parsedSubLt.Value || c.DependencyLifetime == parsedSubLt.Value || (parsedSubLt.Value == ServiceLifetimeKind.Transient && c.DependencyPath.Contains("(Transient)", StringComparison.Ordinal)));
                            if (!string.IsNullOrWhiteSpace(subProject)) fCaptives = fCaptives.Where(c => MatchesSubProj(c.ConsumerTypeId) || MatchesSubProj(c.DependencyTypeId) || MatchesSubProj(c.ResolvedImplementationTypeId) || (subProjRegTypes is not null && (subProjRegTypes.Contains(c.ConsumerTypeId) || subProjRegTypes.Contains(c.DependencyTypeId) || subProjRegTypes.Contains(c.ResolvedImplementationTypeId))));
                            if (!string.IsNullOrWhiteSpace(subServiceType)) fCaptives = fCaptives.Where(c => MatchesSubSvc(c.ConsumerTypeId) || MatchesSubSvc(c.DependencyTypeId) || MatchesSubSvc(c.ResolvedImplementationTypeId));
                            var filteredCaptiveList = fCaptives.ToList();

                            var fSingle = diRes.SingleImplementationInterfaces.AsEnumerable();
                            if (subOnlyUnreg) fSingle = fSingle.Where(s => !s.IsDiRegistered);
                            if (!string.IsNullOrWhiteSpace(subProject)) fSingle = fSingle.Where(s => MatchesSubProj(s.InterfaceTypeId) || MatchesSubProj(s.ImplementationTypeId));
                            if (!string.IsNullOrWhiteSpace(subServiceType)) fSingle = fSingle.Where(s => MatchesSubSvc(s.InterfaceTypeId) || MatchesSubSvc(s.ImplementationTypeId));
                            var filteredSingleList = fSingle.ToList();

                            var hasSubDiFilters = parsedSubLt.HasValue || !string.IsNullOrWhiteSpace(subProject) || !string.IsNullOrWhiteSpace(subServiceType);
                            var hasSubSingleFilters = subOnlyUnreg || !string.IsNullOrWhiteSpace(subServiceType) || !string.IsNullOrWhiteSpace(subProject);
                            batchResults[resultKey] = new
                            {
                                registrationCount = diRes.RegistrationCount,
                                matchedRegistrationCount = hasSubDiFilters ? (int?)filteredRegList.Count : null,
                                lifetimeCounts = new
                                {
                                    singleton = diRes.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                                    scoped = diRes.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                                    transient = diRes.Registrations.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
                                },
                                matchedLifetimeCounts = hasSubDiFilters
                                    ? new
                                    {
                                        singleton = filteredRegList.Count(r => r.Lifetime == ServiceLifetimeKind.Singleton),
                                        scoped = filteredRegList.Count(r => r.Lifetime == ServiceLifetimeKind.Scoped),
                                        transient = filteredRegList.Count(r => r.Lifetime == ServiceLifetimeKind.Transient)
                                    }
                                    : null,
                                captiveDependencyCount = diRes.CaptiveDependencyCount,
                                matchedCaptiveDependencyCount = hasSubDiFilters ? (int?)filteredCaptiveList.Count : null,
                                singleImplementationCount = diRes.SingleImplementationCount,
                                matchedSingleImplementationCount = hasSubSingleFilters ? (int?)filteredSingleList.Count : null,
                                loadStatus = snapshot.Graph.LoadStatus is { } bDiLs && (bDiLs.Degraded || bDiLs.Approximate) ? bDiLs : null,
                                captiveDependencies = subOnlyUnreg && !subOnlyCaptive ? null : filteredCaptiveList,
                                singleImplementationInterfaces = subOnlyCaptive ? null : filteredSingleList,
                                registrations = subIncludeRegs && !subOnlyCaptive ? filteredRegList : null
                            };
                            if (snapshot.Graph.LoadStatus is { Degraded: true } degDiAny && !subIncludeDegraded)
                            {
                                batchExitCode = Math.Max(batchExitCode, 2);
                                batchErrors.Add($"[{resultKey}] Degraded workspace ({degDiAny.ProjectsLoaded}/{degDiAny.ProjectsExpected} projects loaded cleanly) for DI analysis. Pass --include-degraded to allow partial results.");
                            }
                            else if (failCaptive)
                            {
                                if (snapshot.Graph.Projects.Count == 0 && !snapshot.Graph.GetNodes(NodeKind.Type).Any())
                                {
                                    batchExitCode = Math.Max(batchExitCode, 2);
                                    batchErrors.Add($"[{resultKey}] No analyzable projects were loaded for DI --fail-on-captive.");
                                }
                                else if (filteredCaptiveList.Count > 0)
                                {
                                    batchExitCode = Math.Max(batchExitCode, 1);
                                }
                            }
                            break;
                        }
                        case "graph":
                        {
                            var sc = subOpts.GetValueOrDefault("scope", "namespace").Trim().ToLowerInvariant() switch
                            {
                                "project" => NodeKind.Project,
                                "type" => NodeKind.Type,
                                "method" => NodeKind.Method,
                                _ => NodeKind.Namespace
                            };
                            var flt = subOpts.GetValueOrDefault("filter");
                            var mn = subOpts.TryGetValue("max-nodes", out var maxRaw) ? int.Parse(maxRaw, CultureInfo.InvariantCulture) : 60;
                            batchResults[resultKey] = analyzer.GetDependencyGraph(snapshot.Graph, sc, flt, mn);
                            break;
                        }
                        default:
                            batchResults[resultKey] = new { error = $"Unsupported batch subcommand '{subCmd}'. Supported: overview, hotspots, check, dead-code, di, graph." };
                            batchErrors.Add($"[{resultKey}] Unsupported batch subcommand '{subCmd}'.");
                            batchExitCode = 2;
                            break;
                    }
                }
                catch (Exception subEx)
                {
                    batchResults[resultKey] = new { error = subEx.Message };
                    batchErrors.Add($"[{resultKey}] {subEx.Message}");
                    batchExitCode = 2;
                }
            }

            foreach (var err in batchErrors)
            {
                Console.Error.WriteLine($"Error: {err}");
            }

            WriteOutput(JsonSerializer.Serialize(new
            {
                snapshotId = snapshot.SnapshotId,
                capturedAt = snapshot.CapturedAt,
                loadStatus = snapshot.Graph.LoadStatus is { } batchLs && (batchLs.Degraded || batchLs.Approximate) ? batchLs : null,
                errors = batchErrors.Count > 0 ? batchErrors : null,
                results = batchResults
            }, jsonOpts), outputFile);
            return batchExitCode;
        }

        default:
            Console.Error.WriteLine($"Unknown command '{command}'.");
            PrintHelp();
            return 2;
    }
}
catch (Exception ex)
{
    var friendlyMsg = FormatFriendlyCliErrorMessage(ex);
    WriteFriendlyCliError(ex);
    WriteFailureSarifIfRequested(sarifOutput, command, outputFile, friendlyMsg);
    if (jsonOutput && !sarifOutput)
    {
        var errorCode = IsSdkNotFoundException(ex)
            ? "sdk_not_found"
            : ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "path_not_found",
                ArgumentException => "invalid_argument",
                InvalidDataException => "invalid_data",
                NotSupportedException => "unsupported",
                InvalidOperationException => "invalid_operation",
                _ => "error"
            };
        var errorPayload = JsonSerializer.Serialize(new { error = errorCode, message = friendlyMsg }, jsonOpts);
        Console.Out.WriteLine(errorPayload);
    }
    return 2;
}

static bool BatchNeedsAutoDiscoveredRules(Dictionary<string, string> options)
{
    try
    {
        var raw = options.TryGetValue("commands", out var cmdStr)
            ? cmdStr
            : (options.TryGetValue("file", out var filePath) && File.Exists(Path.GetFullPath(filePath))
                ? File.ReadAllText(Path.GetFullPath(filePath))
                : null);
        if (string.IsNullOrWhiteSpace(raw)) return false;

        foreach (var sub in SplitBatchCommands(raw))
        {
            var parts = SplitBatchArgs(sub);
            if (parts.Length == 0) continue;
            if (!parts[0].Equals("check", StringComparison.OrdinalIgnoreCase)) continue;
            var hasSubPresetOrRules = parts.Skip(1).Any(p =>
                p.Equals("--preset", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("--preset=", StringComparison.OrdinalIgnoreCase) ||
                p.Equals("--rules", StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith("--rules=", StringComparison.OrdinalIgnoreCase));
            if (!hasSubPresetOrRules)
            {
                return true;
            }
        }
    }
    catch
    {
        // Let batch validation report malformed input cleanly later
    }
    return false;
}

static void ValidateCliOptions(string command, Dictionary<string, string> options)
{
    static void RequirePositiveInt(Dictionary<string, string> opts, string flag)
    {
        if (opts.TryGetValue(flag, out var raw) && (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < 1))
        {
            throw new ArgumentException($"Invalid value '{raw}' for '--{flag}'. Expected a positive integer.");
        }
    }

    static void RequireBoolValue(Dictionary<string, string> opts, string flag)
    {
        if (opts.TryGetValue(flag, out var raw) &&
            !raw.Equals("true", StringComparison.OrdinalIgnoreCase) &&
            !raw.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Invalid value '{raw}' for '--{flag}'. Expected 'true' or 'false'.");
        }
    }

    ValidateAllowedOptionsForCommand(command, options);

    RequirePositiveInt(options, "top");
    RequirePositiveInt(options, "max-nodes");
    RequirePositiveInt(options, "max-rows");
    RequirePositiveInt(options, "depth");
    RequireBoolValue(options, "exclude-registrations");
    RequireBoolValue(options, "public-api-entry-points");

    if (options.TryGetValue("scope", out var rawScope))
    {
        var s = rawScope.Trim().ToLowerInvariant();
        string[] allowed = command switch
        {
            "hotspots" => ["type", "namespace", "method"],
            "dead-code" => ["type", "method"],
            "report" => ["project", "namespace", "type"],
            _ => ["project", "namespace", "type", "method"]
        };
        if (!allowed.Contains(s))
        {
            throw new ArgumentException($"Invalid --scope '{rawScope}' for '{command}'. Supported values: {string.Join(", ", allowed)}.");
        }
    }

    if (options.TryGetValue("profile", out var rawProfile))
    {
        var p = rawProfile.Trim().ToLowerInvariant();
        if (p is not ("auto" or "app" or "lib" or "strict"))
        {
            throw new ArgumentException($"Unknown --profile '{rawProfile}'. Supported values: auto, app, lib, strict.");
        }
    }

    if (options.TryGetValue("min-severity", out var rawMinSev))
    {
        _ = ParseCliSeverity(rawMinSev);
    }

    var formatFlagCount = (options.ContainsKey("format") ? 1 : 0) +
                          (options.ContainsKey("json") ? 1 : 0) +
                          (options.ContainsKey("sarif") ? 1 : 0);
    if (formatFlagCount > 1)
    {
        throw new ArgumentException("Conflicting output format options: specify only one of '--format', '--json', or '--sarif'.");
    }

    if (command == "report")
    {
        if (options.ContainsKey("json") || options.ContainsKey("sarif") ||
            (options.TryGetValue("format", out var repFmt) && !repFmt.Trim().Equals("html", StringComparison.OrdinalIgnoreCase)))
        {
            var bad = options.TryGetValue("format", out var rf) ? $"--format {rf}" : (options.ContainsKey("sarif") ? "--sarif" : "--json");
            throw new ArgumentException($"Option '{bad}' is not supported for 'report'. 'report' outputs standalone HTML only.");
        }
    }
    else if (command == "export")
    {
        if (options.ContainsKey("json") || options.ContainsKey("sarif"))
        {
            var bad = options.ContainsKey("sarif") ? "--sarif" : "--json";
            throw new ArgumentException($"Option '{bad}' is not supported for 'export'. Use '--format mermaid|dot|structurizr'.");
        }
        if (options.TryGetValue("format", out var expFmt))
        {
            var ef = expFmt.Trim().ToLowerInvariant();
            if (ef is not ("mermaid" or "mmd" or "dot" or "graphviz" or "structurizr" or "dsl"))
            {
                throw new ArgumentException($"Invalid --format '{expFmt}' for 'export'. Supported values: mermaid (mmd), dot (graphviz), structurizr (dsl).");
            }
        }
    }
    else
    {
        if (options.ContainsKey("sarif") && command is not ("check" or "diff" or "analyzers"))
        {
            throw new ArgumentException($"Option '--sarif' is not supported for '{command}'. Supported commands for SARIF: check, diff, analyzers.");
        }
        if (options.TryGetValue("format", out var rawFormat))
        {
            var f = rawFormat.Trim().ToLowerInvariant();
            string[] allowed = command switch
            {
                "check" or "diff" or "analyzers" => ["text", "json", "sarif"],
                "batch" => ["json"],
                _ => ["text", "json"]
            };
            if (!allowed.Contains(f))
            {
                throw new ArgumentException($"Invalid --format '{rawFormat}' for '{command}'. Supported values: {string.Join(", ", allowed)}.");
            }
        }
    }

    if (command == "di")
    {
        if (options.TryGetValue("project", out var diProj))
        {
            try { GlobMatcher.ValidatePattern(diProj, "'--project'"); }
            catch (InvalidOperationException ex) { throw new ArgumentException(ex.Message); }
        }
        if (options.TryGetValue("service-type", out var diSvc))
        {
            try { GlobMatcher.ValidatePattern(diSvc, "'--service-type'"); }
            catch (InvalidOperationException ex) { throw new ArgumentException(ex.Message); }
        }
    }

    if (options.TryGetValue("lifetime", out var rawLifetime) &&
        (rawLifetime.Contains(',', StringComparison.Ordinal) ||
         int.TryParse(rawLifetime.Trim(), out _) ||
         !Enum.TryParse<ServiceLifetimeKind>(rawLifetime.Trim(), ignoreCase: true, out var parsedLt) ||
         !Enum.IsDefined(typeof(ServiceLifetimeKind), parsedLt)))
    {
        throw new ArgumentException($"Invalid --lifetime '{rawLifetime}'. Supported values: singleton, scoped, transient.");
    }

    if (options.TryGetValue("filter", out var rawFilter))
    {
        try
        {
            GlobMatcher.ValidatePattern(rawFilter, "'--filter'");
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message);
        }
    }
}

static void ValidateAllowedOptionsForCommand(string command, Dictionary<string, string> options)
{
    if (options.Count == 0) return;

    HashSet<string> common = command is "presets" or "init"
        ? new(StringComparer.OrdinalIgnoreCase) { "output", "format", "json" }
        : new(StringComparer.OrdinalIgnoreCase)
        {
            "backend", "tfm", "target-framework", "include-tests", "include-generated",
            "no-cache", "refresh", "allow-plugins", "plugins", "output", "format", "json"
        };

    string[] specific = command switch
    {
        "presets" => [],
        "init" => ["preset", "root-namespace", "force"],
        "overview" => ["summary-only", "include-methods"],
        "graph" => ["scope", "filter", "max-nodes", "include-methods"],
        "hotspots" => ["by", "scope", "filter", "top", "include-methods"],
        "check" => ["rules", "preset", "root-namespace", "fail-on-warning", "include-analyzers", "categories", "analyzer-categories", "include-degraded", "sarif", "summary-only", "include-methods", "elevate-warnings"],
        "dead-code" => ["scope", "profile", "filter", "public-api-entry-points", "no-public-api-entry-points", "top", "rules", "include-methods"],
        "di" => ["lifetime", "project", "service-type", "only-captive", "only-unregistered", "include-registrations", "fail-on-captive", "include-degraded"],
        "analyzers" => ["categories", "analyzer-categories", "min-severity", "elevate-warnings", "filter", "include-degraded", "sarif", "top"],
        "baseline" => ["rules", "preset", "root-namespace", "include-degraded", "include-methods"],
        "diff" => ["baseline", "rules", "preset", "root-namespace", "sarif", "fail-on-new-errors", "fail-on-new-warnings", "include-degraded", "include-methods"],
        "query" => ["schema", "max-rows", "include-methods", "include-analyzers", "categories", "analyzer-categories", "elevate-warnings"],
        "export" => ["scope", "filter", "max-nodes", "include-methods"],
        "report" => ["rules", "preset", "root-namespace", "baseline", "scope", "include-analyzers", "categories", "analyzer-categories", "elevate-warnings", "include-degraded", "include-methods"],
        "inspect" => ["include-methods"],
        "impact" => ["depth", "summary-only", "exclude-registrations", "strict", "include-methods"],
        "batch" => ["commands", "file", "rules", "preset", "root-namespace", "fail-on-warning", "fail-on-captive", "include-degraded", "include-methods", "include-analyzers", "categories", "analyzer-categories", "elevate-warnings"],
        _ => []
    };

    var allowed = new HashSet<string>(common, StringComparer.OrdinalIgnoreCase);
    foreach (var s in specific) allowed.Add(s);

    foreach (var opt in options.Keys)
    {
        if (!allowed.Contains(opt))
        {
            throw new ArgumentException($"Option '--{opt}' is not supported for command '{command}'.");
        }
    }
}

static List<string> SplitBatchCommands(string input)
{
    var commands = new List<string>();
    var current = new System.Text.StringBuilder();
    char? quote = null;
    for (var i = 0; i < input.Length; i++)
    {
        var ch = input[i];
        if (quote.HasValue)
        {
            if (ch == quote.Value)
            {
                quote = null;
            }
            current.Append(ch);
        }
        else if (ch is '"' or '\'')
        {
            quote = ch;
            current.Append(ch);
        }
        else if (ch is ';' or '\r' or '\n')
        {
            var item = current.ToString().Trim();
            if (item.Length > 0)
            {
                commands.Add(item);
            }
            current.Clear();
        }
        else
        {
            current.Append(ch);
        }
    }
    if (quote.HasValue)
    {
        throw new ArgumentException($"Unterminated quote ({quote.Value}) in batch command input.");
    }
    var last = current.ToString().Trim();
    if (last.Length > 0)
    {
        commands.Add(last);
    }
    return commands;
}

static string[] SplitBatchArgs(string input)
{
    var tokens = new List<string>();
    var current = new System.Text.StringBuilder();
    char? quote = null;
    for (var i = 0; i < input.Length; i++)
    {
        var ch = input[i];
        if (quote.HasValue)
        {
            if (ch == quote.Value)
            {
                quote = null;
            }
            else
            {
                current.Append(ch);
            }
        }
        else if (ch is '"' or '\'')
        {
            quote = ch;
        }
        else if (char.IsWhiteSpace(ch))
        {
            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }
        else
        {
            current.Append(ch);
        }
    }
    if (quote.HasValue)
    {
        throw new ArgumentException($"Unterminated quote ({quote.Value}) in batch subcommand '{input}'.");
    }
    if (current.Length > 0)
    {
        tokens.Add(current.ToString());
    }
    return [.. tokens];
}

static Dictionary<string, string> ParseBatchSubOptions(string subCmd, string[] parts)
{
    var boolSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "summary-only", "fail-on-warning", "fail-on-captive", "include-degraded", "include-methods", "include-analyzers",
        "only-captive", "only-unregistered", "include-registrations", "no-public-api-entry-points"
    };
    var valSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "by", "top", "scope", "filter", "preset", "rules", "root-namespace", "profile", "max-nodes",
        "lifetime", "project", "service-type", "public-api-entry-points"
    };
    var topLevelOnlyFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "include-tests", "include-generated", "elevate-warnings", "backend", "tfm", "target-framework", "no-cache", "refresh",
        "categories", "analyzer-categories"
    };
    var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 1; i < parts.Length; i++)
    {
        var tok = parts[i];
        if (!tok.StartsWith("--", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Unexpected argument '{tok}' in batch subcommand '{subCmd}'.");
        }
        var key = tok[2..];
        if (boolSet.Contains(key))
        {
            parsed[key] = "true";
        }
        else if (valSet.Contains(key))
        {
            if (parsed.ContainsKey(key))
            {
                var dupHint = key.Equals("preset", StringComparison.OrdinalIgnoreCase)
                    ? " Pass multiple presets as a comma-separated list (e.g. '--preset clean-architecture,ddd')."
                    : string.Empty;
                throw new ArgumentException($"Option '--{key}' was specified more than once in batch subcommand '{subCmd}'.{dupHint}");
            }
            if (i + 1 >= parts.Length || (parts[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                parts[i + 1].Length > 2 && !parts[i + 1].Any(char.IsWhiteSpace)))
            {
                throw new ArgumentException($"Option '--{key}' in batch subcommand '{subCmd}' requires a value.");
            }
            parsed[key] = parts[++i];
        }
        else if (topLevelOnlyFlags.Contains(key))
        {
            throw new ArgumentException($"Option '{tok}' is a workspace-level extraction flag and must be passed to 'archlens batch' directly (outside --commands), because batch loads the workspace once.");
        }
        else
        {
            throw new ArgumentException($"Unknown option '{tok}' in batch subcommand '{subCmd}'.");
        }
    }
    ValidateCliOptions(subCmd, parsed);
    return parsed;
}

static LoadedPlugins LoadCliPlugins(string rootPath, bool commandUsesPlugins, bool allowPlugins, string? explicitPluginsDir)
{
    if (!commandUsesPlugins)
    {
        return LoadedPlugins.Empty;
    }

    if (!string.IsNullOrWhiteSpace(explicitPluginsDir))
    {
        return PluginLoader.LoadFromDirectory(explicitPluginsDir);
    }

    var discovered = PluginLoader.DiscoverPluginsDirectory(rootPath);
    if (discovered is null)
    {
        return LoadedPlugins.Empty;
    }

    if (!allowPlugins)
    {
        Console.Error.WriteLine($"[Plugin] Detected plugins in '{discovered}' but skipped for safety. Pass --allow-plugins (or set ARCHLENS_ALLOW_PLUGINS=1) to load repository plugins.");
        return LoadedPlugins.Empty;
    }

    return PluginLoader.LoadFromDirectory(discovered);
}

static IReadOnlyList<IArchitectureRule> CombineAndValidateCliRules(
    IReadOnlyList<IArchitectureRule> baseRules,
    IReadOnlyList<IArchitectureRule> pluginRules)
{
    if (pluginRules.Count == 0) return baseRules;
    var seen = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var r in baseRules) seen[r.Id] = r.Name;
    foreach (var pr in pluginRules)
    {
        if (seen.TryGetValue(pr.Id, out var existingName))
        {
            throw new InvalidOperationException(
                $"Duplicate rule id '{pr.Id}': plugin rule '{pr.Name}' collides with existing rule '{existingName}'. Use a unique rule id in the plugin or YAML.");
        }
        seen[pr.Id] = pr.Name;
    }
    return [.. baseRules, .. pluginRules];
}

static List<string> CollectWorkspaceSelectionWarnings(CodeGraph graph) =>
    graph.Diagnostics
        .Where(d => d.Severity == ExtractionDiagnosticSeverity.Warning &&
                    d.Message.StartsWith("Multiple solution files found", StringComparison.OrdinalIgnoreCase))
        .Select(d => d.Message)
        .Distinct(StringComparer.Ordinal)
        .ToList();

static void WriteJsonCliErrorIfRequested(bool jsonOutput, bool sarifOutput, string errorCode, string message, JsonSerializerOptions jsonOpts, string? details = null)
{
    if (jsonOutput && !sarifOutput)
    {
        object payload = string.IsNullOrWhiteSpace(details)
            ? new { error = errorCode, message }
            : new { error = errorCode, message, details };
        Console.Out.WriteLine(JsonSerializer.Serialize(payload, jsonOpts));
    }
}

static void WriteFailureSarifIfRequested(bool sarifOutput, string? command, string? outputFile, string message)
{
    if (sarifOutput && command is "check" or "diff" or "analyzers")
    {
        try
        {
            WriteOutput(
                SarifExporter.Export(toolErrors: [message], executionSuccessful: false),
                outputFile);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: Could not write failure SARIF to '{outputFile}': {ex.Message}");
        }
    }
}

static RuleCheckReport MergeAnalyzerDiagnostics(RuleCheckReport baseReport, IReadOnlyList<AnalyzerDiagnostic> diagnostics)
{
    var evaluatedRules = baseReport.EvaluatedRules is { Count: > 0 }
        ? baseReport.EvaluatedRules.ToList()
        : new List<EvaluatedRuleSummary>();
    var existingRuleIds = evaluatedRules
        .Select(r => r.Id)
        .Concat(baseReport.Violations.Select(v => v.RuleId))
        .ToHashSet(StringComparer.Ordinal);

    var combined = baseReport.Violations.ToList();
    foreach (var diag in diagnostics)
    {
        var effectiveRuleId = existingRuleIds.Contains(diag.Id) ? $"analyzer:{diag.Id}" : diag.Id;
        var baseName = string.IsNullOrWhiteSpace(diag.Title) ? diag.Id : diag.Title;
        var displayName = existingRuleIds.Contains(diag.Id) ? $"{baseName} [analyzer]" : baseName;
        combined.Add(new RuleViolation(
            RuleId: effectiveRuleId,
            RuleName: displayName,
            Severity: diag.Severity,
            Message: $"[{diag.Category}] {diag.Message}",
            NodeId: diag.ProjectName,
            Location: diag.Location,
            Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = "analyzer" }));
    }

    var ordered = combined
        .OrderByDescending(v => v.Severity)
        .ThenBy(v => v.RuleId, StringComparer.Ordinal)
        .ThenBy(v => v.NodeId, StringComparer.Ordinal)
        .ToList();

    foreach (var diagGroup in diagnostics
        .GroupBy(d => d.Id, StringComparer.Ordinal)
        .OrderBy(g => g.Key, StringComparer.Ordinal))
    {
        var first = diagGroup.First();
        var effectiveRuleId = existingRuleIds.Contains(diagGroup.Key) ? $"analyzer:{diagGroup.Key}" : diagGroup.Key;
        var baseName = string.IsNullOrWhiteSpace(first.Title) ? diagGroup.Key : first.Title;
        var displayName = existingRuleIds.Contains(diagGroup.Key) ? $"{baseName} [analyzer]" : baseName;
        evaluatedRules.Add(new EvaluatedRuleSummary(
            Id: effectiveRuleId,
            Name: displayName,
            Severity: diagGroup.Max(d => d.Severity),
            ViolationCount: diagGroup.Count()));
    }

    return new RuleCheckReport(
        RulesEvaluated: evaluatedRules.Count > 0 ? evaluatedRules.Count : baseReport.RulesEvaluated,
        TotalViolations: ordered.Count,
        ErrorCount: ordered.Count(v => v.Severity == RuleSeverity.Error),
        WarningCount: ordered.Count(v => v.Severity == RuleSeverity.Warning),
        InfoCount: ordered.Count(v => v.Severity == RuleSeverity.Info),
        Truncated: false,
        Violations: ordered,
        SkippedDegradedProjects: baseReport.SkippedDegradedProjects,
        SuppressedCycles: baseReport.SuppressedCycles,
        EvaluatedRules: evaluatedRules.Count > 0 ? evaluatedRules : baseReport.EvaluatedRules,
        Note: baseReport.Note,
        VacuousConfiguration: baseReport.VacuousConfiguration,
        AcknowledgedDeadCode: baseReport.AcknowledgedDeadCode,
        ConfigurationError: baseReport.ConfigurationError,
        AcknowledgedViolations: baseReport.AcknowledgedViolations);
}

static void WriteLoadStatusTextNotice(TextWriter w, GraphLoadStatus? ls)
{
    if (ls is null || (!ls.Degraded && !ls.Approximate))
    {
        return;
    }

    if (ls.Degraded)
    {
        w.WriteLine($"Load Status: backend={ls.Backend}, projectsLoaded={ls.ProjectsLoaded}/{ls.ProjectsExpected}, degraded=True, approximate={ls.Approximate}");
    }
    if (!string.IsNullOrWhiteSpace(ls.Note))
    {
        w.WriteLine($"Note: {ls.Note}");
    }
}

static ICodeGraphExtractor ResolveCliExtractor(
    string targetPath,
    string? backend,
    RoslynCodeGraphExtractor roslyn,
    MetadataCodeGraphExtractor metadata)
{
    var trimmedBackend = backend?.Trim();
    if (!string.IsNullOrWhiteSpace(trimmedBackend) && !trimmedBackend.Equals("auto", StringComparison.OrdinalIgnoreCase))
    {
        if (trimmedBackend.Equals("il", StringComparison.OrdinalIgnoreCase) ||
            trimmedBackend.Equals("metadata", StringComparison.OrdinalIgnoreCase))
        {
            return metadata;
        }
        if (trimmedBackend.Equals("roslyn", StringComparison.OrdinalIgnoreCase))
        {
            return roslyn;
        }
        throw new ArgumentException($"Unknown backend '{backend}'. Supported values: auto, roslyn, il.");
    }

    return roslyn.CanHandle(targetPath) ? roslyn : (metadata.CanHandle(targetPath) ? metadata : roslyn);
}

static string ResolveCliTargetRoot(string targetPath)
{
    if (string.IsNullOrWhiteSpace(targetPath))
    {
        return Directory.GetCurrentDirectory();
    }

    try
    {
        var resolved = RoslynCodeGraphExtractor.ResolveTargetFile(targetPath);
        if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
        {
            return Path.GetDirectoryName(resolved) ?? Directory.GetCurrentDirectory();
        }
    }
    catch
    {
        // Fall back to direct path directory when targetPath is not a Roslyn source target
    }

    var full = Path.GetFullPath(targetPath);
    return Directory.Exists(full)
        ? full
        : Path.GetDirectoryName(full) ?? Directory.GetCurrentDirectory();
}

static string ResolveFormat(Dictionary<string, string> options)
{
    if (options.TryGetValue("format", out var explicitFmt))
    {
        return explicitFmt.Trim().ToLowerInvariant();
    }
    if (options.ContainsKey("sarif")) return "sarif";
    if (options.ContainsKey("json")) return "json";
    return "text";
}

static IReadOnlyList<string>? ParseCategories(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

static RuleSeverity? ParseCliSeverity(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return null;
    return raw.Trim().ToLowerInvariant() switch
    {
        "error" or "err" => RuleSeverity.Error,
        "warning" or "warn" => RuleSeverity.Warning,
        "info" or "information" or "note" => RuleSeverity.Info,
        _ => throw new ArgumentException($"Unknown --min-severity '{raw}'. Supported values: info, warning, error.")
    };
}

static string ResolveOutputFilePath(string outputPath, string defaultFileName, bool treatExtensionlessAsDirectory = false)
{
    var trimmed = outputPath.Trim();
    var endsWithSep = trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar);
    var full = Path.GetFullPath(trimmed);
    if (endsWithSep || Directory.Exists(full) || (treatExtensionlessAsDirectory && !File.Exists(full) && string.IsNullOrEmpty(Path.GetExtension(full))))
    {
        return Path.Combine(full, defaultFileName);
    }
    return full;
}

static bool IsSdkNotFoundException(Exception ex)
{
    for (var cur = ex; cur is not null; cur = cur.InnerException)
    {
        if (cur.Message.Contains("hostfxr_resolve_sdk2", StringComparison.OrdinalIgnoreCase) ||
            cur.Message.Contains("global.json", StringComparison.OrdinalIgnoreCase) &&
            cur.Message.Contains("SDK", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
    }
    return false;
}

static string FormatFriendlyCliErrorMessage(Exception ex)
{
    if (IsSdkNotFoundException(ex))
    {
        return $"The .NET SDK required by global.json could not be resolved on this machine ({ex.Message.Split('\n')[0].Trim()}). Install the required SDK or update global.json (or use --backend il on pre-built assemblies).";
    }
    return ex.Message;
}

static void WriteFriendlyCliError(Exception ex)
{
    var message = FormatFriendlyCliErrorMessage(ex);
    var hint = IsSdkNotFoundException(ex)
        ? "Check global.json in the target directory (or ancestor directories) and run 'dotnet --list-sdks' to see installed .NET SDK versions."
        : ex switch
        {
            FileNotFoundException or DirectoryNotFoundException =>
                "Verify the target path exists and points to a .slnx, .sln, .csproj, .dll, or directory containing one.",
            UnauthorizedAccessException =>
                "If --output was pointed at a directory, pass a file path (e.g. --output report.html) or ensure write permissions.",
            NotSupportedException =>
                "Supported inputs: .slnx, .sln, .csproj, .dll, .exe (or directory). Supported backends: auto, roslyn, il.",
            ArgumentException =>
                "Run 'archlens --help' to inspect valid options and syntax.",
            _ => null
        };

    Console.Error.WriteLine($"Error: {message}");
    if (!string.IsNullOrWhiteSpace(hint))
    {
        Console.Error.WriteLine($"Hint: {hint}");
    }
}

static void WriteTextOutput(Action<TextWriter> render, string? outputFile)
{
    if (!string.IsNullOrWhiteSpace(outputFile))
    {
        using var sw = new StringWriter();
        render(sw);
        WriteOutput(sw.ToString(), outputFile);
    }
    else
    {
        render(Console.Out);
    }
}

static void WriteOutput(string content, string? outputFile)
{
    if (!string.IsNullOrWhiteSpace(outputFile))
    {
        var trimmed = outputFile.Trim();
        var endsWithSep = trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(trimmed);
        if (endsWithSep || Directory.Exists(full))
        {
            throw new ArgumentException($"Output path '{full}' is a directory. Specify a file path to '--output' (e.g. '{Path.Combine(full, "output.txt")}').");
        }
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
        Console.WriteLine($"Wrote output to {full}");
    }
    else
    {
        Console.WriteLine(content);
    }
}

static void PrintHelp()
{
    Console.WriteLine("""
    ArchLens CLI - Agent-friendly C# Architecture Analyzer

    Global options:
      --version, -v              Print ArchLens version and exit
      --backend auto|roslyn|il   Choose extraction backend ('il' reads compiled .dll+.pdb 5-10x faster)
      --tfm <tfm>                Target framework for multi-targeted projects
      --include-tests            Include test and test-support projects
      --include-generated        Include generated code in graph/metrics (Roslyn analyzers that opt out via GeneratedCodeAnalysisFlags.None still skip <auto-generated> files)
      --no-cache                 Disable persistent SQLite graph cache
      --refresh                  Force re-extraction and refresh the persistent SQLite cache
      --allow-plugins            Opt-in to load repository plugins from .archlens/plugins/ (or set ARCHLENS_ALLOW_PLUGINS=1)
      --plugins <dir>            Load plugins from an explicit directory (implies --allow-plugins)

    Usage:
      archlens overview  <path> [--summary-only] [--include-tests] [--include-methods] [--tfm <tfm>] [--json]
      archlens graph     <path> [--scope project|namespace|type|method] [--filter <glob>] [--max-nodes 60] [--include-tests] [--tfm <tfm>] [--json]
      archlens hotspots  <path> [--by complexity|total_complexity|god_class|cognitive|total_cognitive|lcom4|coupling|afferent|instability|distance|lines|ctor|<custom>] [--scope type|namespace|method] [--filter <glob>] [--top 15] [--include-tests] [--tfm <tfm>] [--json]  (god_class/lcom4/ctor require --scope type; distance requires --scope namespace)
      archlens check     <path> [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--fail-on-warning] [--summary-only] [--include-analyzers] [--analyzer-categories Design,Maintainability,Performance] [--elevate-warnings] [--include-degraded (allow degraded/partial workspaces)] [--format text|json|sarif | --json | --sarif] [--output <file>] [--include-tests] [--include-methods] [--tfm <tfm>]
      archlens query     <path> "<sql>" [--max-rows 100 (capped at 500)] [--include-methods] [--include-analyzers] [--categories <list>] [--elevate-warnings] [--json]
      archlens query     --schema [--json]
      archlens export    <path> [--format mermaid|dot|structurizr] [--scope project|namespace|type|method] [--filter <glob>] [--max-nodes 60] [--output <file|dir>]
      archlens report    <path> [--output <file|dir>] [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--baseline .archlens-baseline.json] [--scope project|namespace|type] [--include-analyzers] [--analyzer-categories Design,Maintainability,Performance] [--elevate-warnings] [--include-degraded] [--include-methods]  (Roslyn only)
      archlens batch     <path> (--commands "overview;hotspots --top 5;check" | --file <path>) [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--fail-on-warning] [--fail-on-captive] [--include-methods] [--include-analyzers] [--categories <list>] [--elevate-warnings] [--include-degraded] [--output <file>]
      archlens presets   [--json]
      archlens init      [dir] [--preset clean-architecture|vertical-slice|modular-monolith|ddd] [--root-namespace <ns>] [--output <file|dir>] [--force] [--json]
      archlens dead-code <path> [--scope type|method] [--profile auto|app|lib|strict] [--rules <yaml>] [--filter <glob>] [--public-api-entry-points true|false | --no-public-api-entry-points] [--top 100] [--include-tests] [--tfm <tfm>] [--json]
      archlens di        <path> [--lifetime singleton|scoped|transient] [--project <glob>] [--service-type <substr|glob>] [--only-captive] [--only-unregistered (single-impl interfaces not registered in DI)] [--include-registrations] [--fail-on-captive] [--include-degraded] [--include-tests] [--tfm <tfm>] [--json]  (Roslyn only)
      archlens analyzers <path> [--categories Design,Maintainability,Performance] [--min-severity warning|info|error] [--elevate-warnings (elevate Info and suppressed rules to Warning)] [--filter <glob: rule ID, project, file path, or type/namespace>] [--include-degraded] [--format text|json|sarif | --json | --sarif] [--output <file>] [--top 100] [--include-tests] [--tfm <tfm>]  (Roslyn only)
      archlens baseline  <path> [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--output <file|dir>] [--include-degraded] [--include-tests] [--include-methods] [--tfm <tfm>] [--json]
      archlens diff      <path> [--baseline .archlens-baseline.json] [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--format text|json|sarif | --json | --sarif] [--output <file>] [--fail-on-new-errors] [--fail-on-new-warnings] [--include-degraded] [--include-tests] [--include-methods] [--tfm <tfm>]
      archlens inspect   <path> <symbol> [--include-methods] [--tfm <tfm>] [--json]
      archlens impact    <path> <symbol> [--depth 4] [--summary-only] [--exclude-registrations true|false] [--strict (strong edges only: Call/Field/Inherits/Implements/New)] [--include-tests] [--include-methods] [--tfm <tfm>] [--json]
    """);
}

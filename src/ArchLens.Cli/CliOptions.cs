using System.Globalization;
using System.Reflection;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Runtime;

namespace ArchLens.Cli;

internal sealed record CliParseOutcome(
    bool EarlyExit,
    int ExitCode,
    CliCommandRequest? Request);

internal sealed record CliCommandRequest(
    string Command,
    IReadOnlyList<string> Positionals,
    Dictionary<string, string> Options,
    string Format,
    bool JsonOutput,
    bool SarifOutput,
    string? OutputFile,
    bool IncludeTests,
    bool IncludeGenerated,
    bool IncludeDegraded,
    bool SummaryOnly,
    bool NoCache,
    bool ForceRefresh,
    bool ElevateWarnings,
    bool IncludeMethods,
    bool IncludeAnalyzers,
    IReadOnlyList<string>? AnalyzerCategories,
    string? AnalyzerProfile,
    string? TargetFramework,
    string? Backend,
    string TargetPath,
    bool AllowPlugins,
    string? ExplicitPluginsDir);

internal static class CliOptionsParser
{
    private static readonly HashSet<string> KnownCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "presets", "init", "suggest-config", "overview", "graph", "hotspots", "check",
        "dead-code", "di", "analyzers", "baseline", "diff", "query",
        "export", "report", "inspect", "impact", "batch"
    };

    private static readonly HashSet<string> BooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "sarif", "include-tests", "include-methods", "include-analyzers",
        "fail-on-captive", "fail-on-new-errors", "fail-on-new-warnings", "fail-on-breaking", "fail-on-warning",
        "no-public-api-entry-points", "force", "help", "allow-plugins", "summary-only",
        "schema", "no-cache", "refresh", "elevate-warnings", "include-registrations",
        "only-captive", "only-unregistered", "strict", "include-degraded", "include-generated",
        "template-only", "stdout", "dry-run", "agent", "include-test-only", "same-project-only", "verbose"
    };

    private static readonly HashSet<string> ValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "format", "output", "scope", "filter", "max-nodes", "by", "top",
        "rules", "preset", "root-namespace", "categories", "analyzer-categories",
        "tfm", "target-framework", "backend", "plugins", "baseline", "baseline-file",
        "git-ref", "max-rows", "depth", "public-api-entry-points", "profile",
        "min-severity", "lifetime", "project", "service-type", "exclude-registrations",
        "commands", "file", "max-per-rule", "exclude-rules", "git-days", "coverage"
    };

    public static CliParseOutcome Parse(string[] args)
    {
        if (IsHelpInvocation(args))
        {
            CliHelp.PrintHelp();
            return new CliParseOutcome(true, 0, null);
        }

        if (IsVersionInvocation(args))
        {
            Console.WriteLine($"ArchLens {CliHelp.GetVersion()}");
            return new CliParseOutcome(true, 0, null);
        }

        string? command = null;
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var tokenOutcome = ParseTokens(args, ref command, positional, options);
        if (tokenOutcome is not null)
        {
            return tokenOutcome;
        }

        var commandOutcome = ValidateCommandName(command);
        if (commandOutcome is not null)
        {
            return commandOutcome;
        }

        var posError = ValidatePositionals(command!, positional, options);
        if (posError is not null)
        {
            return posError;
        }

        var validationError = ValidateOptions(command!, options);
        if (validationError is not null)
        {
            return validationError;
        }

        var requiredPosError = ValidateRequiredArguments(command!, positional, options);
        if (requiredPosError is not null)
        {
            return requiredPosError;
        }

        return new CliParseOutcome(false, 0, BuildRequest(command!, positional, options));
    }

    private static bool IsHelpInvocation(string[] args) =>
        args.Length == 0 || (args.Length == 1 && args[0] is "-h" or "--help" or "help");

    private static bool IsVersionInvocation(string[] args) =>
        args.Length == 1 && args[0] is "-v" or "--version" or "version";

    private static CliParseOutcome? ValidateCommandName(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command is "help")
        {
            CliHelp.PrintHelp();
            return new CliParseOutcome(true, 0, null);
        }

        if (command is "version")
        {
            Console.WriteLine($"ArchLens {CliHelp.GetVersion()}");
            return new CliParseOutcome(true, 0, null);
        }

        if (!KnownCommands.Contains(command))
        {
            Console.Error.WriteLine($"Unknown command '{command}'.");
            CliHelp.PrintHelp();
            return new CliParseOutcome(true, 2, null);
        }

        return null;
    }

    private static CliParseOutcome? ValidateOptions(string command, Dictionary<string, string> options)
    {
        try
        {
            CliOptionsValidator.Validate(command, options);
            return null;
        }
        catch (ArgumentException ex)
        {
            ArchLensDiagnostics.Report("cli", $"Failed to validate CLI options for command '{command}'.", ex);
            Console.Error.WriteLine($"Error: {ex.Message}");
            Console.Error.WriteLine("Hint: Run 'archlens --help' to inspect valid options and syntax.");
            return new CliParseOutcome(true, 2, null);
        }
    }

    private static bool IsHelpFlag(string arg) => arg is "-h" or "--help";

    private static bool IsVersionFlag(string arg) => arg is "-v" or "--version";

    private static CliParseOutcome? ParseTokens(
        string[] args,
        ref string? command,
        List<string> positional,
        Dictionary<string, string> options)
    {
        var parsingOptions = true;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (parsingOptions && arg == "--")
            {
                parsingOptions = false;
                continue;
            }

            if (parsingOptions && IsHelpFlag(arg))
            {
                CliHelp.PrintHelp();
                return new CliParseOutcome(true, 0, null);
            }

            if (parsingOptions && IsVersionFlag(arg))
            {
                Console.WriteLine($"ArchLens {CliHelp.GetVersion()}");
                return new CliParseOutcome(true, 0, null);
            }

            if (parsingOptions && arg.StartsWith("--", StringComparison.Ordinal))
            {
                // Allow SQL line comments (e.g. "-- comment\nSELECT ...") as the positional query string for `query`.
                if (IsQueryCommentPositional(command, positional, arg))
                {
                    positional.Add(arg);
                    continue;
                }

                var err = ParseOptionToken(args, ref i, arg, options);
                if (err is not null)
                {
                    return err;
                }
                continue;
            }

            AddPositionalOrCommand(arg, ref command, positional);
        }

        return null;
    }

    private static bool IsQueryCommentPositional(string? command, List<string> positional, string arg) =>
        command == "query" &&
        positional.Count >= 1 &&
        (arg.StartsWith("-- ", StringComparison.Ordinal) ||
         arg.Contains('\n') ||
         arg.Contains(' '));

    private static void AddPositionalOrCommand(string arg, ref string? command, List<string> positional)
    {
        if (command is null)
        {
            command = arg.ToLowerInvariant();
        }
        else
        {
            positional.Add(arg);
        }
    }

    private static CliParseOutcome? ParseOptionToken(
        string[] args,
        ref int index,
        string arg,
        Dictionary<string, string> options)
    {
        var rawOpt = arg[2..];
        var eqIdx = rawOpt.IndexOf('=');
        var key = eqIdx > 0 ? rawOpt[..eqIdx] : rawOpt;
        var inlineValue = eqIdx > 0 ? rawOpt[(eqIdx + 1)..] : null;

        if (BooleanFlags.Contains(key))
        {
            if (inlineValue is not null)
            {
                if (inlineValue.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    options[key] = "true";
                    return null;
                }
                Console.Error.WriteLine($"Option '--{key}' is a boolean flag and does not accept '={inlineValue}'.");
                return new CliParseOutcome(true, 2, null);
            }
            options[key] = "true";
            return null;
        }

        if (ValueFlags.Contains(key))
        {
            if (options.ContainsKey(key))
            {
                var dupHint = key.Equals("preset", StringComparison.OrdinalIgnoreCase)
                    ? " Pass multiple presets as a comma-separated list (e.g. '--preset clean-architecture,ddd')."
                    : string.Empty;
                Console.Error.WriteLine($"Error: Option '--{key}' was specified more than once.{dupHint}");
                return new CliParseOutcome(true, 2, null);
            }
            if (inlineValue is not null)
            {
                options[key] = inlineValue;
                return null;
            }
            if (index + 1 < args.Length)
            {
                var nextVal = args[index + 1];
                if (nextVal.StartsWith("--", StringComparison.Ordinal) &&
                    nextVal.Length > 2 &&
                    !nextVal.Any(char.IsWhiteSpace))
                {
                    Console.Error.WriteLine($"Option '--{key}' requires a value (got flag '{nextVal}').");
                    return new CliParseOutcome(true, 2, null);
                }
                options[key] = args[++index];
                return null;
            }

            Console.Error.WriteLine($"Option '--{key}' requires a value.");
            return new CliParseOutcome(true, 2, null);
        }

        Console.Error.WriteLine($"Unknown option '{arg}'. Run 'archlens --help' to inspect valid options.");
        return new CliParseOutcome(true, 2, null);
    }

    private static CliParseOutcome? ValidatePositionals(
        string command,
        List<string> positional,
        Dictionary<string, string> options)
    {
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
            return new CliParseOutcome(true, 2, null);
        }

        return null;
    }

    private static CliParseOutcome? ValidateRequiredArguments(
        string command,
        List<string> positional,
        Dictionary<string, string> options)
    {
        var targetError = ValidateTargetPathArgument(command, positional, options);
        if (targetError is not null)
        {
            return targetError;
        }

        var queryError = ValidateQueryRequiredArguments(command, positional, options);
        if (queryError is not null)
        {
            return queryError;
        }

        var symbolError = ValidateSymbolCommandArguments(command, positional);
        if (symbolError is not null)
        {
            return symbolError;
        }

        return ValidateBatchArguments(command, options);
    }

    private static CliParseOutcome? ValidateTargetPathArgument(
        string command,
        List<string> positional,
        Dictionary<string, string> options)
    {
        if (positional.Count > 0 && string.IsNullOrWhiteSpace(positional[0]))
        {
            Console.Error.WriteLine($"Error: Target path for command '{command}' cannot be empty or whitespace.");
            Console.Error.WriteLine("Hint: Pass an explicit .slnx, .sln, .csproj, .dll, .exe, or directory path (e.g. '.').");
            return new CliParseOutcome(true, 2, null);
        }

        var isPresetOrInit = command is "presets" or "init";
        var isQuerySchema = command == "query" && options.ContainsKey("schema");
        if (!isPresetOrInit && !isQuerySchema && positional.Count == 0)
        {
            Console.Error.WriteLine($"Error: Missing required <path> argument for command '{command}'.");
            Console.Error.WriteLine("Hint: Pass a target .slnx, .sln, .csproj, .dll, .exe, or directory path (e.g. '.'). Run 'archlens --help' for usage.");
            return new CliParseOutcome(true, 2, null);
        }

        return null;
    }

    private static CliParseOutcome? ValidateQueryRequiredArguments(
        string command,
        List<string> positional,
        Dictionary<string, string> options)
    {
        if (command != "query")
        {
            return null;
        }

        if (options.ContainsKey("schema"))
        {
            if (positional.Count > 0)
            {
                Console.Error.WriteLine($"Error: 'query --schema' does not accept positional arguments (received '{positional[0]}').");
                Console.Error.WriteLine("Usage: archlens query --schema [--json]");
                return new CliParseOutcome(true, 2, null);
            }
            return null;
        }

        if (positional.Count >= 2)
        {
            return null;
        }

        Console.Error.WriteLine("Usage: archlens query <path> \"<SQL>\" [--max-rows 100] [--include-methods] [--json]");
        Console.Error.WriteLine("       archlens query --schema [--json]");
        return new CliParseOutcome(true, 2, null);
    }

    private static CliParseOutcome? ValidateSymbolCommandArguments(string command, List<string> positional)
    {
        if (command == "inspect" && positional.Count < 2)
        {
            Console.Error.WriteLine("Usage: archlens inspect <path> <symbol> [--include-methods] [--json]");
            return new CliParseOutcome(true, 2, null);
        }

        if (command == "impact" && positional.Count < 2)
        {
            Console.Error.WriteLine("Usage: archlens impact <path> <symbol> [--depth 4] [--exclude-registrations true|false] [--strict] [--include-methods] [--json]");
            return new CliParseOutcome(true, 2, null);
        }

        return null;
    }

    private static CliParseOutcome? ValidateBatchArguments(string command, Dictionary<string, string> options)
    {
        if (command != "batch")
        {
            return null;
        }

        var hasCommands = options.ContainsKey("commands");
        var hasFile = options.ContainsKey("file");
        if (hasCommands && hasFile)
        {
            Console.Error.WriteLine("Error: Cannot combine '--commands' and '--file' on 'batch'. Pass only one.");
            return new CliParseOutcome(true, 2, null);
        }

        if (!hasCommands && !hasFile)
        {
            Console.Error.WriteLine("Usage: archlens batch <path> --commands \"overview --summary-only;hotspots --top 5;check\" [--output <file>]");
            return new CliParseOutcome(true, 2, null);
        }

        return null;
    }

    private static CliCommandRequest BuildRequest(
        string command,
        List<string> positional,
        Dictionary<string, string> options)
    {
        var format = ResolveFormat(options);
        var jsonOutput = format == "json";
        var sarifOutput = format == "sarif";
        var scopeOpt = options.GetValueOrDefault("scope")?.Trim();
        var includeMethods = options.ContainsKey("include-methods") ||
                             string.Equals(scopeOpt, "method", StringComparison.OrdinalIgnoreCase);
        var includeAnalyzers = options.ContainsKey("include-analyzers") || command == "analyzers";
        var analyzerProfile = ResolveAnalyzerSettings(command, includeAnalyzers, options, out var analyzerCategories);
        var tfm = ResolveTargetFramework(options);
        var allowPlugins = ResolveAllowPlugins(options);

        return new CliCommandRequest(
            Command: command,
            Positionals: positional,
            Options: options,
            Format: format,
            JsonOutput: jsonOutput,
            SarifOutput: sarifOutput,
            OutputFile: options.GetValueOrDefault("output"),
            IncludeTests: options.ContainsKey("include-tests"),
            IncludeGenerated: options.ContainsKey("include-generated"),
            IncludeDegraded: options.ContainsKey("include-degraded"),
            SummaryOnly: options.ContainsKey("summary-only"),
            NoCache: options.ContainsKey("no-cache"),
            ForceRefresh: options.ContainsKey("refresh"),
            ElevateWarnings: options.ContainsKey("elevate-warnings"),
            IncludeMethods: includeMethods,
            IncludeAnalyzers: includeAnalyzers,
            AnalyzerCategories: analyzerCategories,
            AnalyzerProfile: analyzerProfile,
            TargetFramework: tfm,
            Backend: options.GetValueOrDefault("backend")?.Trim(),
            TargetPath: positional.Count > 0 ? positional[0].Trim() : Directory.GetCurrentDirectory(),
            AllowPlugins: allowPlugins,
            ExplicitPluginsDir: options.GetValueOrDefault("plugins")?.Trim());
    }

    private static string? ResolveAnalyzerSettings(
        string command,
        bool includeAnalyzers,
        Dictionary<string, string> options,
        out IReadOnlyList<string>? analyzerCategories)
    {
        analyzerCategories = ParseCommaList(options.GetValueOrDefault("categories") ?? options.GetValueOrDefault("analyzer-categories"));

        if (command == "analyzers")
        {
            return ResolveAnalyzerProfile(options, ref analyzerCategories);
        }
        if (command == "report" && includeAnalyzers)
        {
            return ResolveAnalyzerProfile(options, ref analyzerCategories);
        }
        if (command == "query" && includeAnalyzers && analyzerCategories is null)
        {
            analyzerCategories = ["all"];
        }
        return null;
    }

    private static string? ResolveTargetFramework(Dictionary<string, string> options)
    {
        var tfm = (options.GetValueOrDefault("tfm") ?? options.GetValueOrDefault("target-framework"))?.Trim();
        return string.IsNullOrWhiteSpace(tfm) ? null : tfm;
    }

    private static bool ResolveAllowPlugins(Dictionary<string, string> options) =>
        options.ContainsKey("allow-plugins") ||
        options.ContainsKey("plugins") ||
        string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Environment.GetEnvironmentVariable("ARCHLENS_ALLOW_PLUGINS"), "true", StringComparison.OrdinalIgnoreCase);

    internal static string? ResolveAnalyzerProfile(
        Dictionary<string, string> options,
        ref IReadOnlyList<string>? categories)
    {
        if (options.TryGetValue("profile", out var explicitProfile))
        {
            var normalized = explicitProfile.Trim().ToLowerInvariant();
            if (normalized is "architectural" or "arch")
            {
                return "architectural";
            }
            if (normalized is "all" or "default")
            {
                categories ??= ["all"];
                return "all";
            }
            return "project";
        }

        return "architectural";
    }

    internal static string ResolveFormat(Dictionary<string, string> options)
    {
        if (options.TryGetValue("format", out var explicitFmt))
        {
            return explicitFmt.Trim().ToLowerInvariant();
        }
        if (options.ContainsKey("sarif")) return "sarif";
        if (options.ContainsKey("json")) return "json";
        return "text";
    }

    internal static IReadOnlyList<string>? ParseCommaList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    internal static string? GetBaselineOption(Dictionary<string, string> options) =>
        options.GetValueOrDefault("baseline") ?? options.GetValueOrDefault("baseline-file");

    internal static RuleSeverity? ParseSeverity(string? raw) =>
        CliOptionsHelpers.ParseSeverity(raw);
}

internal static class CliOptionsHelpers
{
    internal static RuleSeverity? ParseSeverity(string? raw)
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
}

internal static class CliOptionsValidator
{
    public static void Validate(string command, Dictionary<string, string> options)
    {
        ValidateAllowedOptions(command, options);
        ValidateNumericAndBoolOptions(options);
        ValidateScopeAndProfile(command, options);
        ValidateFormatOptions(command, options);
        ValidateFilterAndDomainOptions(command, options);
    }

    private static void ValidateNumericAndBoolOptions(Dictionary<string, string> options)
    {
        RequirePositiveInt(options, "top");
        RequirePositiveInt(options, "git-days");
        RequirePositiveInt(options, "max-nodes");
        RequirePositiveInt(options, "max-rows");
        RequirePositiveInt(options, "depth");
        RequirePositiveInt(options, "max-per-rule");
        RequireBoolValue(options, "exclude-registrations");
        RequireBoolValue(options, "public-api-entry-points");
    }

    private static void ValidateScopeAndProfile(string command, Dictionary<string, string> options)
    {
        ValidateScope(command, options);
        ValidateProfile(command, options);
        if (options.TryGetValue("min-severity", out var rawMinSev))
        {
            _ = CliOptionsHelpers.ParseSeverity(rawMinSev);
        }
    }

    private static void ValidateScope(string command, Dictionary<string, string> options)
    {
        if (!options.TryGetValue("scope", out var rawScope))
        {
            return;
        }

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

    private static void ValidateProfile(string command, Dictionary<string, string> options)
    {
        if (!options.TryGetValue("profile", out var rawProfile))
        {
            return;
        }

        var p = rawProfile.Trim().ToLowerInvariant();
        if (command is "analyzers" or "report")
        {
            if (p is not ("architectural" or "arch" or "project" or "all" or "default"))
            {
                throw new ArgumentException($"Unknown --profile '{rawProfile}' for '{command}'. Supported values: architectural, project, all.");
            }
            return;
        }

        if (p is not ("auto" or "app" or "lib" or "strict"))
        {
            throw new ArgumentException($"Unknown --profile '{rawProfile}'. Supported values: auto, app, lib, strict.");
        }
    }

    private static void ValidateFormatOptions(string command, Dictionary<string, string> options)
    {
        ValidateFormatConflict(options);
        if (command == "report")
        {
            ValidateReportFormat(options);
            return;
        }
        if (command == "export")
        {
            ValidateExportFormat(options);
            return;
        }
        ValidateSarifSupport(command, options);
        ValidateGeneralFormat(command, options);
    }

    private static void ValidateFormatConflict(Dictionary<string, string> options)
    {
        var formatFlagCount = (options.ContainsKey("format") ? 1 : 0) +
                              (options.ContainsKey("json") ? 1 : 0) +
                              (options.ContainsKey("sarif") ? 1 : 0);
        if (formatFlagCount > 1)
        {
            throw new ArgumentException("Conflicting output format options: specify only one of '--format', '--json', or '--sarif'.");
        }
    }

    private static void ValidateReportFormat(Dictionary<string, string> options)
    {
        if (options.ContainsKey("json") || options.ContainsKey("sarif") ||
            (options.TryGetValue("format", out var repFmt) && !repFmt.Trim().Equals("html", StringComparison.OrdinalIgnoreCase)))
        {
            var bad = options.TryGetValue("format", out var rf) ? $"--format {rf}" : (options.ContainsKey("sarif") ? "--sarif" : "--json");
            throw new ArgumentException($"Option '{bad}' is not supported for 'report'. 'report' outputs standalone HTML only.");
        }
    }

    private static void ValidateExportFormat(Dictionary<string, string> options)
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

    private static void ValidateSarifSupport(string command, Dictionary<string, string> options)
    {
        if (options.ContainsKey("sarif") && command is not ("check" or "diff" or "analyzers"))
        {
            throw new ArgumentException($"Option '--sarif' is not supported for '{command}'. Supported commands for SARIF: check, diff, analyzers.");
        }
    }

    private static void ValidateGeneralFormat(string command, Dictionary<string, string> options)
    {
        if (!options.TryGetValue("format", out var rawFormat))
        {
            return;
        }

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

    private static void ValidateFilterAndDomainOptions(string command, Dictionary<string, string> options)
    {
        if (options.ContainsKey("baseline") && options.ContainsKey("baseline-file"))
        {
            throw new ArgumentException("Cannot specify both '--baseline' and '--baseline-file'. Pass only one.");
        }

        if (command == "diff" && options.TryGetValue("git-ref", out var gitRef))
        {
            if (options.ContainsKey("baseline") || options.ContainsKey("baseline-file"))
            {
                throw new ArgumentException("Cannot combine '--git-ref' with '--baseline' or '--baseline-file'. Pass only one baseline source.");
            }
            GitWorktreeBaselineExtractor.ValidateGitRef(gitRef);
        }

        if (command == "di")
        {
            ValidateGlobIfPresent(options, "project");
            ValidateGlobIfPresent(options, "service-type");
        }

        ValidateLifetime(options);
        ValidateGlobIfPresent(options, "filter");
    }

    private static void ValidateLifetime(Dictionary<string, string> options)
    {
        if (options.TryGetValue("lifetime", out var rawLifetime) &&
            (rawLifetime.Contains(',', StringComparison.Ordinal) ||
             int.TryParse(rawLifetime.Trim(), out _) ||
             !Enum.TryParse<ServiceLifetimeKind>(rawLifetime.Trim(), ignoreCase: true, out var parsedLt) ||
             !Enum.IsDefined(typeof(ServiceLifetimeKind), parsedLt)))
        {
            throw new ArgumentException($"Invalid --lifetime '{rawLifetime}'. Supported values: singleton, scoped, transient.");
        }
    }

    private static void ValidateGlobIfPresent(Dictionary<string, string> options, string key)
    {
        if (!options.TryGetValue(key, out var raw)) return;
        try
        {
            GlobMatcher.ValidatePattern(raw, $"'--{key}'");
        }
        catch (InvalidOperationException ex)
        {
            throw new ArgumentException(ex.Message);
        }
    }

    private static void RequirePositiveInt(Dictionary<string, string> opts, string flag)
    {
        if (opts.TryGetValue(flag, out var raw) && (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < 1))
        {
            throw new ArgumentException($"Invalid value '{raw}' for '--{flag}'. Expected a positive integer.");
        }
    }

    private static void RequireBoolValue(Dictionary<string, string> opts, string flag)
    {
        if (opts.TryGetValue(flag, out var raw) &&
            !raw.Equals("true", StringComparison.OrdinalIgnoreCase) &&
            !raw.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Invalid value '{raw}' for '--{flag}'. Expected 'true' or 'false'.");
        }
    }

    private static void ValidateAllowedOptions(string command, Dictionary<string, string> options)
    {
        if (options.Count == 0) return;

        var common = GetAllowedCommonOptions(command);
        var specific = GetAllowedSpecificOptions(command);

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

    private static HashSet<string> GetAllowedCommonOptions(string command)
    {
        if (command == "presets")
        {
            return new(StringComparer.OrdinalIgnoreCase) { "output", "format", "json", "verbose" };
        }
        if (command is "init" or "suggest-config")
        {
            return new(StringComparer.OrdinalIgnoreCase)
            {
                "backend", "tfm", "target-framework", "include-tests", "include-generated",
                "no-cache", "refresh", "output", "format", "json", "verbose"
            };
        }
        return new(StringComparer.OrdinalIgnoreCase)
        {
            "backend", "tfm", "target-framework", "include-tests", "include-generated",
            "no-cache", "refresh", "allow-plugins", "plugins", "output", "format", "json", "verbose"
        };
    }

    private static string[] GetAllowedSpecificOptions(string command) =>
        GetSpecificOptionsGroup1(command)
        ?? GetSpecificOptionsGroup2(command)
        ?? GetSpecificOptionsGroup3(command)
        ?? [];

    private static string[]? GetSpecificOptionsGroup1(string command) => command switch
    {
        "presets" => [],
        "init" => ["preset", "root-namespace", "force", "template-only", "stdout", "dry-run", "agent"],
        "suggest-config" => [],
        "overview" => ["summary-only", "include-methods"],
        "graph" => ["scope", "filter", "max-nodes", "include-methods"],
        "hotspots" => ["by", "scope", "filter", "top", "include-methods", "git-days", "coverage"],
        _ => null
    };

    private static string[]? GetSpecificOptionsGroup2(string command) => command switch
    {
        "check" => ["rules", "preset", "root-namespace", "fail-on-warning", "include-analyzers", "categories", "analyzer-categories", "include-degraded", "sarif", "summary-only", "include-methods", "elevate-warnings"],
        "dead-code" => ["scope", "profile", "filter", "public-api-entry-points", "no-public-api-entry-points", "top", "rules", "include-methods", "include-test-only"],
        "di" => ["lifetime", "project", "service-type", "only-captive", "only-unregistered", "include-registrations", "fail-on-captive", "include-degraded", "same-project-only"],
        "analyzers" => ["categories", "analyzer-categories", "min-severity", "elevate-warnings", "filter", "include-degraded", "sarif", "top", "profile", "max-per-rule", "exclude-rules", "summary-only"],
        "baseline" => ["rules", "preset", "root-namespace", "include-degraded", "include-methods"],
        "diff" => ["baseline", "baseline-file", "git-ref", "rules", "preset", "root-namespace", "sarif", "fail-on-new-errors", "fail-on-new-warnings", "fail-on-breaking", "include-degraded", "include-methods"],
        _ => null
    };

    private static string[]? GetSpecificOptionsGroup3(string command) => command switch
    {
        "query" => ["schema", "max-rows", "include-methods", "include-analyzers", "categories", "analyzer-categories", "elevate-warnings"],
        "export" => ["scope", "filter", "max-nodes", "include-methods"],
        "report" => ["rules", "preset", "root-namespace", "baseline", "baseline-file", "scope", "include-analyzers", "categories", "analyzer-categories", "elevate-warnings", "include-degraded", "include-methods", "profile"],
        "inspect" => ["include-methods"],
        "impact" => ["depth", "summary-only", "exclude-registrations", "strict", "include-methods"],
        "batch" => ["commands", "file", "rules", "preset", "root-namespace", "fail-on-warning", "fail-on-captive", "include-degraded", "include-methods", "include-analyzers", "categories", "analyzer-categories", "elevate-warnings"],
        _ => null
    };
}

internal static class CliHelp
{
    public static string GetVersion() =>
        typeof(ArchitectureAnalyzerService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(ArchitectureAnalyzerService).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    public static void PrintHelp()
    {
        Console.WriteLine("""
        ArchLens CLI - Agent-friendly C# Architecture Analyzer

        Global options:
          --version, -v              Print ArchLens version and exit
          --verbose                  Print phase timing breakdown (resolve, load, compile, extract, cache, total) to stderr
          --backend auto|roslyn|il   Choose extraction backend ('il' reads compiled .dll+.pdb 5-10x faster)
          --tfm <tfm>                Target framework for multi-targeted projects
          --include-tests            Include test and test-support projects
          --include-generated        Include generated code in graph/metrics (Roslyn analyzers that opt out via GeneratedCodeAnalysisFlags.None still skip <auto-generated> files)
          --no-cache                 Disable persistent SQLite graph cache
          --refresh                  Force re-extraction and refresh the persistent SQLite cache
          --allow-plugins            Opt-in to load repository plugins from .archlens/plugins/ (or set ARCHLENS_ALLOW_PLUGINS=1)
          --plugins <dir>            Load plugins from an explicit directory (implies --allow-plugins)

        Usage:
          archlens overview       <path> [--summary-only] [--include-tests] [--include-methods] [--tfm <tfm>] [--json]
          archlens graph          <path> [--scope project|namespace|type|method] [--filter <glob>] [--max-nodes 60] [--include-tests] [--tfm <tfm>] [--json]
          archlens hotspots       <path> [--by complexity|total_complexity|god_class|cognitive|total_cognitive|lcom4|coupling|afferent|instability|distance|lines|ctor|churn|churn_complexity|risk|coverage|<custom>] [--scope type|namespace|method] [--filter <glob>] [--top 15] [--git-days <N>] [--coverage <xml>] [--include-tests] [--tfm <tfm>] [--json]  (god_class/lcom4/ctor require --scope type; distance requires --scope namespace)
          archlens check          <path> [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--fail-on-warning] [--summary-only] [--include-analyzers] [--analyzer-categories Design,Maintainability,Performance] [--elevate-warnings] [--include-degraded] [--format text|json|sarif | --json | --sarif] [--output <file>] [--include-tests] [--include-methods] [--tfm <tfm>]
          archlens query          <path> "<sql>" [--max-rows 100 (capped at 500)] [--include-methods] [--include-analyzers] [--categories <list>] [--elevate-warnings] [--json]
          archlens query          --schema [--json]
          archlens export         <path> [--format mermaid|dot|structurizr] [--scope project|namespace|type|method] [--filter <glob>] [--max-nodes 60] [--output <file|dir>]
          archlens report         <path> [--output <file|dir>] [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--baseline|--baseline-file .archlens-baseline.json] [--scope project|namespace|type] [--include-analyzers] [--profile architectural|project|all] [--analyzer-categories <list>] [--elevate-warnings] [--include-degraded] [--include-methods]  (Roslyn only)
          archlens batch          <path> (--commands "overview;hotspots --top 5;check" | --file <path>) [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--fail-on-warning] [--fail-on-captive] [--include-methods] [--include-analyzers] [--categories <list>] [--elevate-warnings] [--include-degraded] [--output <file>]
          archlens presets        [--json]
          archlens init           [dir] [--preset clean-architecture|vertical-slice|modular-monolith|ddd|library|minimal] [--root-namespace <ns>] [--template-only] [--stdout|--dry-run] [--output <file|dir>] [--force] [--agent] [--json]
          archlens suggest-config <path> [--output <file>] [--json]
          archlens dead-code      <path> [--scope type|method] [--profile auto|app|lib|strict] [--rules <yaml>] [--filter <glob>] [--public-api-entry-points true|false | --no-public-api-entry-points] [--include-test-only] [--top 100] [--include-tests] [--tfm <tfm>] [--json]
          archlens di             <path> [--lifetime singleton|scoped|transient] [--project <glob>] [--service-type <substr|glob>] [--only-captive] [--only-unregistered] [--same-project-only] [--include-registrations] [--fail-on-captive] [--include-degraded] [--include-tests] [--tfm <tfm>] [--json]  (Roslyn only)
          archlens analyzers      <path> [--profile architectural|project|all] [--categories <list>] [--min-severity warning|info|error] [--elevate-warnings] [--max-per-rule <N>] [--exclude-rules <id1,id2>] [--filter <glob>] [--summary-only] [--include-degraded] [--format text|json|sarif | --json | --sarif] [--output <file>] [--top 100] [--include-tests] [--tfm <tfm>]  (Roslyn only)
          archlens baseline       <path> [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--output <file|dir>] [--include-degraded] [--include-tests] [--include-methods] [--tfm <tfm>] [--json]
          archlens diff           <path> [--baseline|--baseline-file .archlens-baseline.json | --git-ref <ref>] [--rules <yaml>] [--preset <name>] [--root-namespace <ns>] [--format text|json|sarif | --json | --sarif] [--output <file>] [--fail-on-new-errors] [--fail-on-new-warnings] [--fail-on-breaking] [--include-degraded] [--include-tests] [--include-methods] [--tfm <tfm>]
          archlens inspect        <path> <symbol> [--include-methods] [--tfm <tfm>] [--json]
          archlens impact         <path> <symbol> [--depth 4] [--summary-only] [--exclude-registrations true|false] [--strict] [--include-tests] [--include-methods] [--tfm <tfm>] [--json]
        """);
    }
}

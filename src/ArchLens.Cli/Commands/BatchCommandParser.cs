using System.Text;

namespace ArchLens.Cli;

internal static class BatchCommandParser
{
    private static readonly HashSet<string> SubBoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "summary-only", "fail-on-warning", "fail-on-captive", "include-degraded", "include-methods",
        "include-analyzers", "only-captive", "only-unregistered", "include-registrations",
        "no-public-api-entry-points", "include-test-only", "same-project-only"
    };

    private static readonly HashSet<string> SubValueFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "by", "top", "scope", "filter", "preset", "rules", "root-namespace", "profile",
        "max-nodes", "lifetime", "project", "service-type", "public-api-entry-points"
    };

    private static readonly HashSet<string> TopLevelOnlyFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "include-tests", "include-generated", "elevate-warnings", "backend", "tfm",
        "target-framework", "no-cache", "refresh", "categories", "analyzer-categories"
    };

    public static (List<string>? SubCommands, int? ErrorExit) LoadBatchSubCommands(Dictionary<string, string> options)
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
                return (null, 2);
            }
            rawBatch = File.ReadAllText(batchFilePath);
        }

        var subCommands = SplitBatchCommands(rawBatch);
        if (subCommands.Count == 0)
        {
            Console.Error.WriteLine("Error: Batch '--commands' / '--file' contains no subcommands to execute.");
            return (null, 2);
        }

        return (subCommands, null);
    }

    public static string? ExtractFlagValue(string[] parts, string flagName)
    {
        var prefix = $"--{flagName}=";
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return parts[i][prefix.Length..];
            if (parts[i].Equals($"--{flagName}", StringComparison.OrdinalIgnoreCase) && i + 1 < parts.Length)
                return parts[i + 1];
        }
        return null;
    }

    public static Dictionary<string, string> ParseSubOptions(string subCmd, string[] parts)
    {
        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < parts.Length; i++)
        {
            var tok = parts[i];
            if (!tok.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected argument '{tok}' in batch subcommand '{subCmd}'.");

            var rawOpt = tok[2..];
            var eqIdx = rawOpt.IndexOf('=');
            var key = eqIdx > 0 ? rawOpt[..eqIdx] : rawOpt;
            var inlineVal = eqIdx > 0 ? rawOpt[(eqIdx + 1)..] : null;

            if (SubBoolFlags.Contains(key))
            {
                ApplyBooleanSubFlag(parsed, key, inlineVal, subCmd);
            }
            else if (SubValueFlags.Contains(key))
            {
                ApplyValueSubFlag(parts, ref i, parsed, key, inlineVal, subCmd);
            }
            else if (TopLevelOnlyFlags.Contains(key))
            {
                throw new ArgumentException($"Option '{tok}' is a workspace-level extraction flag and must be passed to 'archlens batch' directly (outside --commands), because batch loads the workspace once.");
            }
            else
            {
                throw new ArgumentException($"Unknown option '{tok}' in batch subcommand '{subCmd}'.");
            }
        }

        CliOptionsValidator.Validate(subCmd, parsed);
        return parsed;
    }

    private static void ApplyBooleanSubFlag(
        Dictionary<string, string> parsed,
        string key,
        string? inlineVal,
        string subCmd)
    {
        if (inlineVal is not null && !inlineVal.Equals("true", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Option '--{key}' in batch subcommand '{subCmd}' is a boolean flag and does not accept '={inlineVal}'.");
        parsed[key] = "true";
    }

    private static void ApplyValueSubFlag(
        string[] parts,
        ref int i,
        Dictionary<string, string> parsed,
        string key,
        string? inlineVal,
        string subCmd)
    {
        if (parsed.ContainsKey(key))
        {
            var dupHint = key.Equals("preset", StringComparison.OrdinalIgnoreCase)
                ? " Pass multiple presets as a comma-separated list (e.g. '--preset clean-architecture,ddd')."
                : string.Empty;
            throw new ArgumentException($"Option '--{key}' was specified more than once in batch subcommand '{subCmd}'.{dupHint}");
        }
        if (inlineVal is not null)
        {
            parsed[key] = inlineVal;
            return;
        }
        if (i + 1 >= parts.Length || (parts[i + 1].StartsWith("--", StringComparison.Ordinal) &&
            parts[i + 1].Length > 2 && !parts[i + 1].Any(char.IsWhiteSpace)))
        {
            throw new ArgumentException($"Option '--{key}' in batch subcommand '{subCmd}' requires a value.");
        }
        parsed[key] = parts[++i];
    }

    public static List<string> SplitBatchCommands(string input)
    {
        var commands = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value) quote = null;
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
                if (item.Length > 0) commands.Add(item);
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        if (quote.HasValue)
            throw new ArgumentException($"Unterminated quote ({quote.Value}) in batch command input.");
        var last = current.ToString().Trim();
        if (last.Length > 0) commands.Add(last);
        return commands;
    }

    public static string[] SplitBatchArgs(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value) quote = null;
                else current.Append(ch);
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
            throw new ArgumentException($"Unterminated quote ({quote.Value}) in batch subcommand '{input}'.");
        if (current.Length > 0) tokens.Add(current.ToString());
        return [.. tokens];
    }
}

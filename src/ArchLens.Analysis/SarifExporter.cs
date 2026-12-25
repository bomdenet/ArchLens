using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Exports ArchLens rule violations and Roslyn analyzer diagnostics in SARIF 2.1.0 format
/// for integration with GitHub Code Scanning, Azure DevOps, and IDEs.
/// </summary>
public static class SarifExporter
{
    private const string SarifSchema = "https://json.schemastore.org/sarif-2.1.0.json";
    private const string SarifVersion = "2.1.0";

    private static readonly string DefaultToolVersion =
        typeof(SarifExporter).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(SarifExporter).Assembly.GetName().Version?.ToString(3)
        ?? "0.0.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static string Export(
        IEnumerable<RuleViolation>? violations = null,
        IEnumerable<AnalyzerDiagnostic>? analyzerDiagnostics = null,
        string? toolVersion = null,
        IEnumerable<string>? toolWarnings = null,
        IEnumerable<string>? toolErrors = null,
        bool executionSuccessful = true,
        string? rootPath = null)
    {
        var effectiveVersion = string.IsNullOrWhiteSpace(toolVersion) ? DefaultToolVersion : toolVersion;
        var violationList = violations?.ToList() ?? [];
        var diagList = analyzerDiagnostics?.ToList() ?? [];
        var hasRootBase = !string.IsNullOrWhiteSpace(rootPath);

        // Per SARIF 2.1.0 §3.14.14, describe SRCROOT without leaking local absolute user-home paths.
        Dictionary<string, SarifArtifactLocation>? originalUriBaseIds = hasRootBase
            ? new Dictionary<string, SarifArtifactLocation>(StringComparer.Ordinal)
            {
                ["SRCROOT"] = new SarifArtifactLocation(
                    Uri: null,
                    UriBaseId: null,
                    Description: new SarifMessage("Workspace root directory"))
            }
            : null;

        var (violationRuleIds, orderedRules, ruleIndexById) = BuildRules(violationList, diagList);

        var uriBaseId = originalUriBaseIds is not null ? "SRCROOT" : null;
        var results = new List<SarifResult>(violationList.Count + diagList.Count);
        var seenResultKeys = new HashSet<(string RuleId, string Level, string Message, string? Uri, int Line, int Col, string? Project, string? NodeId, string? TargetNodeId)>();

        AddViolationResults(results, seenResultKeys, ruleIndexById, uriBaseId, rootPath, violationList);
        AddDiagnosticResults(results, seenResultKeys, ruleIndexById, uriBaseId, rootPath, violationRuleIds, diagList);

        var notifications = BuildNotifications(toolErrors, toolWarnings);
        List<SarifInvocation> invocations =
        [
            new SarifInvocation(
                ExecutionSuccessful: executionSuccessful,
                ToolExecutionNotifications: notifications.Count > 0 ? notifications : null)
        ];

        var log = new SarifLog(
            Schema: SarifSchema,
            Version: SarifVersion,
            Runs:
            [
                new SarifRun(
                    Tool: new SarifTool(
                        new SarifToolComponent(
                            Name: "ArchLens",
                            Version: effectiveVersion,
                            InformationUri: "https://github.com/bomdenet/ArchLens",
                            Rules: orderedRules)),
                    Results: results,
                    Invocations: invocations,
                    OriginalUriBaseIds: originalUriBaseIds)
            ]);

        return JsonSerializer.Serialize(log, JsonOptions);
    }

    private static (
        HashSet<string> ViolationRuleIds,
        List<SarifReportingDescriptor> OrderedRules,
        Dictionary<string, int> RuleIndexById) BuildRules(
        List<RuleViolation> violationList,
        List<AnalyzerDiagnostic> diagList)
    {
        var rulesById = new Dictionary<string, SarifReportingDescriptor>(StringComparer.Ordinal);
        var violationRuleIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var v in violationList)
        {
            violationRuleIds.Add(v.RuleId);
            if (!rulesById.ContainsKey(v.RuleId))
            {
                rulesById[v.RuleId] = new SarifReportingDescriptor(
                    Id: v.RuleId,
                    ShortDescription: new SarifMessage(string.IsNullOrWhiteSpace(v.RuleName) ? v.RuleId : v.RuleName),
                    DefaultConfiguration: new SarifConfiguration(MapLevel(v.Severity)));
            }
        }

        foreach (var d in diagList)
        {
            var effectiveRuleId = violationRuleIds.Contains(d.Id) ? $"analyzer:{d.Id}" : d.Id;
            if (!rulesById.ContainsKey(effectiveRuleId))
            {
                rulesById[effectiveRuleId] = new SarifReportingDescriptor(
                    Id: effectiveRuleId,
                    ShortDescription: new SarifMessage(string.IsNullOrWhiteSpace(d.Title) ? d.Id : d.Title),
                    DefaultConfiguration: new SarifConfiguration(MapLevel(d.Severity)),
                    Properties: string.IsNullOrWhiteSpace(d.Category)
                        ? null
                        : new Dictionary<string, string> { ["category"] = d.Category });
            }
        }

        var orderedRules = rulesById.Values.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        var ruleIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < orderedRules.Count; i++)
        {
            ruleIndexById[orderedRules[i].Id] = i;
        }

        return (violationRuleIds, orderedRules, ruleIndexById);
    }

    private static void AddViolationResults(
        List<SarifResult> results,
        HashSet<(string RuleId, string Level, string Message, string? Uri, int Line, int Col, string? Project, string? NodeId, string? TargetNodeId)> seenResultKeys,
        Dictionary<string, int> ruleIndexById,
        string? uriBaseId,
        string? rootPath,
        List<RuleViolation> violationList)
    {
        foreach (var v in violationList)
        {
            var relatedLocations = BuildCycleRelatedLocations(v, uriBaseId, rootPath);
            var isAnalyzerBridge = v.Details is not null &&
                v.Details.TryGetValue("source", out var src) &&
                string.Equals(src, "analyzer", StringComparison.OrdinalIgnoreCase);
            var projectName = ExtractViolationProjectName(v, isAnalyzerBridge);
            var extraDisambiguator = v.Details?.GetValueOrDefault("cycleKey")
                ?? v.Details?.GetValueOrDefault("dependencyTypeId");
            TryAddSarifResult(
                results,
                seenResultKeys,
                ruleIndexById,
                uriBaseId,
                rootPath,
                v.RuleId,
                MapLevel(v.Severity),
                v.Message,
                v.Location,
                v.NodeId,
                v.TargetNodeId,
                projectName: projectName,
                relatedLocations: relatedLocations,
                isAnalyzerDiagnostic: isAnalyzerBridge,
                extraDisambiguator: extraDisambiguator);
        }
    }

    private static void AddDiagnosticResults(
        List<SarifResult> results,
        HashSet<(string RuleId, string Level, string Message, string? Uri, int Line, int Col, string? Project, string? NodeId, string? TargetNodeId)> seenResultKeys,
        Dictionary<string, int> ruleIndexById,
        string? uriBaseId,
        string? rootPath,
        HashSet<string> violationRuleIds,
        List<AnalyzerDiagnostic> diagList)
    {
        foreach (var d in diagList)
        {
            var effectiveRuleId = violationRuleIds.Contains(d.Id) ? $"analyzer:{d.Id}" : d.Id;
            TryAddSarifResult(
                results,
                seenResultKeys,
                ruleIndexById,
                uriBaseId,
                rootPath,
                effectiveRuleId,
                MapLevel(d.Severity),
                d.Message,
                d.Location,
                nodeId: d.ProjectName,
                targetNodeId: null,
                projectName: d.ProjectName,
                isAnalyzerDiagnostic: true);
        }
    }

    private static void TryAddSarifResult(
        List<SarifResult> results,
        HashSet<(string RuleId, string Level, string Message, string? Uri, int Line, int Col, string? Project, string? NodeId, string? TargetNodeId)> seenResultKeys,
        Dictionary<string, int> ruleIndexById,
        string? uriBaseId,
        string? rootPath,
        string ruleId,
        string level,
        string message,
        SourceLocation? loc,
        string? nodeId,
        string? targetNodeId,
        string? projectName = null,
        List<SarifLocation>? relatedLocations = null,
        bool isAnalyzerDiagnostic = false,
        string? extraDisambiguator = null)
    {
        var locations = BuildLocations(loc, uriBaseId, rootPath);
        var firstLoc = locations?[0].PhysicalLocation;
        var locationFile = firstLoc?.ArtifactLocation.Uri ?? string.Empty;
        var startLine = firstLoc?.Region.StartLine ?? 0;
        var startColumn = firstLoc?.Region.StartColumn ?? 0;
        var key = (ruleId, level, message, firstLoc?.ArtifactLocation.Uri, startLine, startColumn, projectName, nodeId, targetNodeId);
        if (seenResultKeys.Add(key))
        {
            var fingerprint = ComputePartialFingerprint(
                ruleId,
                nodeId,
                targetNodeId,
                projectName,
                locationFile,
                startLine,
                startColumn,
                message,
                isAnalyzerDiagnostic,
                extraDisambiguator);
            results.Add(new SarifResult(
                RuleId: ruleId,
                RuleIndex: ruleIndexById[ruleId],
                Level: level,
                Message: new SarifMessage(message),
                Locations: locations,
                PartialFingerprints: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["archlens/v1"] = fingerprint
                },
                RelatedLocations: relatedLocations is { Count: > 0 } ? relatedLocations : null,
                Properties: string.IsNullOrWhiteSpace(projectName)
                    ? null
                    : new Dictionary<string, string> { ["project"] = projectName }));
        }
    }

    private static List<SarifNotification> BuildNotifications(
        IEnumerable<string>? toolErrors,
        IEnumerable<string>? toolWarnings)
    {
        var notifications = new List<SarifNotification>();
        AddNotifications(notifications, toolErrors, "error");
        AddNotifications(notifications, toolWarnings, "warning");
        return notifications;
    }

    private static void AddNotifications(
        List<SarifNotification> notifications,
        IEnumerable<string>? messages,
        string level)
    {
        if (messages is null)
        {
            return;
        }

        foreach (var message in messages
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(SanitizeNotificationMessage)
            .Distinct(StringComparer.Ordinal))
        {
            notifications.Add(new SarifNotification(Level: level, Message: new SarifMessage(message)));
        }
    }

    private static readonly Regex WindowsUserHomeWithSepRegex = new(
        @"(?:file:///)?[A-Za-z]:[\\/]Users[\\/][^\\/\r\n'""]+?[\\/]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WindowsUserHomeBareRegex = new(
        @"(?:file:///)?[A-Za-z]:[\\/]Users[\\/][^\\/\s\r\n'""\):;,]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PosixUserHomeWithSepRegex = new(
        @"(?<![A-Za-z0-9_.:-])(?:file://)?/(?:home|Users)/[^/\r\n'""]+?/",
        RegexOptions.Compiled);

    private static readonly Regex PosixUserHomeBareRegex = new(
        @"(?<![A-Za-z0-9_.:-])(?:file://)?/(?:home|Users)/[^/\s\r\n'""\):;,]+",
        RegexOptions.Compiled);

    private static readonly Regex RedactedQuotedPathRegex = new(
        @"(?<quote>['""])<user-home>/(?<rest>[^'""\r\n]+)\k<quote>",
        RegexOptions.Compiled);

    private static readonly Regex RedactedUnquotedPathRegex = new(
        @"<user-home>/(?<rest>[^\s'""\r\n]+)",
        RegexOptions.Compiled);

    private static string SanitizeNotificationMessage(string message)
    {
        var sanitized = WindowsUserHomeWithSepRegex.Replace(message, "<user-home>/");
        sanitized = WindowsUserHomeBareRegex.Replace(sanitized, "<user-home>");
        sanitized = PosixUserHomeWithSepRegex.Replace(sanitized, "<user-home>/");
        sanitized = PosixUserHomeBareRegex.Replace(sanitized, "<user-home>");

        var currentUserHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(currentUserHome) && currentUserHome.Length >= 4)
        {
            var trimmedHome = currentUserHome.TrimEnd('/', '\\');
            var fwdHome = trimmedHome.Replace('\\', '/');
            var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            sanitized = sanitized.Replace(trimmedHome + "\\", "<user-home>/", cmp);
            sanitized = sanitized.Replace(trimmedHome + "/", "<user-home>/", cmp);
            sanitized = sanitized.Replace(fwdHome + "/", "<user-home>/", cmp);
            sanitized = sanitized.Replace(trimmedHome, "<user-home>", cmp);
            sanitized = sanitized.Replace(fwdHome, "<user-home>", cmp);
        }

        if (sanitized.Contains("<user-home>/", StringComparison.Ordinal))
        {
            sanitized = RedactedQuotedPathRegex.Replace(
                sanitized,
                m => $"{m.Groups["quote"].Value}<user-home>/{m.Groups["rest"].Value.Replace('\\', '/')}{m.Groups["quote"].Value}");
            sanitized = RedactedUnquotedPathRegex.Replace(
                sanitized,
                m => $"<user-home>/{m.Groups["rest"].Value.Replace('\\', '/')}");
        }

        return sanitized;
    }

    private static string? ExtractViolationProjectName(RuleViolation v, bool isAnalyzerBridge)
    {
        if (v.Details is not null)
        {
            if (v.Details.TryGetValue("project", out var explicitProj) && !string.IsNullOrWhiteSpace(explicitProj))
            {
                return explicitProj;
            }
            if (v.Details.TryGetValue("projects", out var projects) &&
                !string.IsNullOrWhiteSpace(projects) &&
                !projects.Contains(';', StringComparison.Ordinal))
            {
                return projects.Trim();
            }
        }

        if (isAnalyzerBridge && !string.IsNullOrWhiteSpace(v.NodeId))
        {
            return v.NodeId;
        }

        if (!string.IsNullOrWhiteSpace(v.NodeId))
        {
            var sep = v.NodeId.IndexOf("::", StringComparison.Ordinal);
            if (sep > 0)
            {
                return v.NodeId[..sep];
            }
        }

        return null;
    }

    private static string ComputePartialFingerprint(
        string ruleId,
        string? nodeId,
        string? targetNodeId,
        string? projectName,
        string? locationFile,
        int startLine,
        int startColumn,
        string? message,
        bool isAnalyzerDiagnostic,
        string? extraDisambiguator)
    {
        string input;
        if (isAnalyzerDiagnostic)
        {
            var normMsg = NormalizeFingerprintMessage(message);
            input = $"{ruleId}|{projectName ?? nodeId ?? string.Empty}|{locationFile ?? string.Empty}|{startLine.ToString(CultureInfo.InvariantCulture)}|{startColumn.ToString(CultureInfo.InvariantCulture)}|{normMsg}";
        }
        else if (string.IsNullOrWhiteSpace(nodeId))
        {
            var normMsg = NormalizeFingerprintMessage(message);
            input = $"{ruleId}|{projectName ?? string.Empty}|{targetNodeId ?? string.Empty}|{locationFile ?? string.Empty}|{startLine.ToString(CultureInfo.InvariantCulture)}|{startColumn.ToString(CultureInfo.InvariantCulture)}|{normMsg}";
        }
        else
        {
            input = $"{ruleId}|{projectName ?? string.Empty}|{nodeId}|{targetNodeId ?? string.Empty}|{locationFile ?? string.Empty}|{extraDisambiguator ?? string.Empty}";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static string NormalizeFingerprintMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(message.Length);
        var inWhitespace = false;
        foreach (var ch in message.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!inWhitespace)
                {
                    sb.Append(' ');
                    inWhitespace = true;
                }
            }
            else
            {
                sb.Append(ch);
                inWhitespace = false;
            }
        }
        return sb.ToString();
    }

    private static List<SarifLocation>? BuildCycleRelatedLocations(
        RuleViolation violation,
        string? uriBaseId,
        string? rootPath)
    {
        var entries = CollectCycleRelatedEntries(violation);
        return BuildRelatedLocations(entries, uriBaseId, rootPath);
    }

    private static List<(string Label, SourceLocation Location)> CollectCycleRelatedEntries(RuleViolation violation)
    {
        var entries = new List<(string Label, SourceLocation Location)>();

        if (violation.Details is not null &&
            violation.Details.TryGetValue("sampleEdges", out var rawSampleEdges) &&
            !string.IsNullOrWhiteSpace(rawSampleEdges))
        {
            ParseSampleEdgeEntries(rawSampleEdges, entries);
        }
        else if (violation.Details is not null &&
                 (violation.Details.ContainsKey("cycleKey") || violation.Details.ContainsKey("cyclePath")) &&
                 !string.IsNullOrWhiteSpace(violation.Message))
        {
            ParseMessageEdgeEntries(violation.Message, entries);
        }

        return entries;
    }

    private static void ParseSampleEdgeEntries(
        string rawSampleEdges,
        List<(string Label, SourceLocation Location)> entries)
    {
        foreach (var line in rawSampleEdges.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var atIdx = line.LastIndexOf('@');
            if (atIdx <= 0 || atIdx >= line.Length - 1) continue;
            var label = line[..atIdx].Trim();
            var locSpec = line[(atIdx + 1)..];
            var parts = locSpec.Split('|');
            if (parts.Length >= 2 &&
                !string.IsNullOrWhiteSpace(parts[0]) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNum))
            {
                var col = parts.Length >= 3 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCol)
                    ? parsedCol
                    : 1;
                entries.Add((label, new SourceLocation(parts[0], lineNum, col)));
            }
        }
    }

    private static void ParseMessageEdgeEntries(
        string message,
        List<(string Label, SourceLocation Location)> entries)
    {
        var edgesIdx = message.IndexOf("| Edges:", StringComparison.Ordinal);
        if (edgesIdx < 0)
        {
            return;
        }

        var edgesPart = message[(edgesIdx + "| Edges:".Length)..];
        foreach (var seg in edgesPart.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var openParen = seg.LastIndexOf('(');
            var closeParen = seg.EndsWith(')') ? seg.Length - 1 : -1;
            if (openParen <= 0 || closeParen <= openParen) continue;

            var label = seg[..openParen].Trim();
            var locText = seg[(openParen + 1)..closeParen].Trim();
            var lastColon = locText.LastIndexOf(':');
            if (lastColon <= 0 || lastColon >= locText.Length - 1) continue;
            var filePath = locText[..lastColon].Trim();
            if (int.TryParse(locText[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNum))
            {
                entries.Add((label, new SourceLocation(filePath, lineNum, 1)));
            }
        }
    }

    private static List<SarifLocation>? BuildRelatedLocations(
        List<(string Label, SourceLocation Location)> entries,
        string? uriBaseId,
        string? rootPath)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var related = new List<SarifLocation>(entries.Count);
        var seen = new HashSet<(string Uri, int Line, int Col, string Label)>(EqualityComparer<(string, int, int, string)>.Default);
        var nextId = 1;
        foreach (var (label, loc) in entries)
        {
            var physical = BuildPhysicalLocation(loc, uriBaseId, rootPath);
            if (physical is null) continue;
            var key = (physical.ArtifactLocation.Uri ?? string.Empty, physical.Region.StartLine, physical.Region.StartColumn, label);
            if (!seen.Add(key)) continue;

            related.Add(new SarifLocation(
                PhysicalLocation: physical,
                Id: nextId++,
                Message: new SarifMessage($"Cycle edge: {label}")));
        }

        return related.Count > 0 ? related : null;
    }

    private static string MapLevel(RuleSeverity severity) => severity switch
    {
        RuleSeverity.Error => "error",
        RuleSeverity.Warning => "warning",
        _ => "note"
    };

    private static List<SarifLocation>? BuildLocations(SourceLocation? loc, string? uriBaseId, string? rootPath)
    {
        var physical = BuildPhysicalLocation(loc, uriBaseId, rootPath);
        return physical is null ? null : [new SarifLocation(physical)];
    }

    private static SarifPhysicalLocation? BuildPhysicalLocation(SourceLocation? loc, string? uriBaseId, string? rootPath)
    {
        if (loc is null || string.IsNullOrWhiteSpace(loc.FilePath))
        {
            return null;
        }

        var effectivePath = loc.FilePath;
        var effectiveBaseId = uriBaseId;

        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            if (IsAbsolutePath(effectivePath))
            {
                if (TryGetRelativeToRoot(rootPath, effectivePath, out var relativePath))
                {
                    effectivePath = relativePath;
                }
                else
                {
                    effectiveBaseId = null;
                }
            }
            else
            {
                var normRel = effectivePath.Replace('\\', '/');
                if (normRel.StartsWith("../", StringComparison.Ordinal) || normRel == "..")
                {
                    // Per SARIF 2.1.0 §3.4.3/§3.4.4, avoid dot-segment relative URIs paired with uriBaseId.
                    try
                    {
                        effectivePath = CombineWithRoot(rootPath, effectivePath);
                    }
                    catch (Exception ex)
                    {
                        ArchLensDiagnostics.Report("sarif", "Failed to combine relative path with root path.", ex);
                    }
                    effectiveBaseId = null;
                }
            }
        }
        else if (IsAbsolutePath(effectivePath))
        {
            effectiveBaseId = null;
        }

        var uri = EncodeArtifactUri(effectivePath);
        return new SarifPhysicalLocation(
            new SarifArtifactLocation(uri, IsAbsolutePath(effectivePath) ? null : effectiveBaseId),
            new SarifRegion(Math.Max(1, loc.Line), Math.Max(1, loc.Column)));
    }

    private static bool IsWindowsAbsolutePath(string path) =>
        (path.Length >= 3 &&
         char.IsLetter(path[0]) &&
         path[1] == ':' &&
         (path[2] == '\\' || path[2] == '/')) ||
        path.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool IsAbsolutePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (IsWindowsAbsolutePath(path) || path[0] == '/')
        {
            return true;
        }

        try
        {
            return Path.IsPathRooted(path);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("sarif", "Failed to determine whether path is rooted.", ex);
            return false;
        }
    }

    /// <summary>
    /// Normalizes an absolute Windows or POSIX path to forward slashes and resolves dot segments without
    /// depending on the host OS, so Windows-style source paths exported on Linux still map to relative URIs.
    /// </summary>
    private static string NormalizeAbsolutePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        string prefix;
        string remainder;

        if (normalized.Length >= 2 && char.IsLetter(normalized[0]) && normalized[1] == ':')
        {
            prefix = char.ToUpperInvariant(normalized[0]) + ":";
            remainder = normalized.Length > 2 ? normalized[2..] : string.Empty;
        }
        else if (normalized.StartsWith("//", StringComparison.Ordinal))
        {
            var parts = normalized[2..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                prefix = "//" + parts[0] + "/" + parts[1];
                remainder = parts.Length > 2 ? "/" + string.Join('/', parts.Skip(2)) : string.Empty;
            }
            else
            {
                prefix = "//" + string.Join('/', parts);
                remainder = string.Empty;
            }
        }
        else
        {
            prefix = string.Empty;
            remainder = normalized.StartsWith('/') ? normalized : "/" + normalized;
        }

        var segments = new List<string>();
        foreach (var segment in remainder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 0)
                {
                    segments.RemoveAt(segments.Count - 1);
                }
                continue;
            }

            segments.Add(segment);
        }

        return prefix + "/" + string.Join('/', segments);
    }

    private static StringComparison PathComparisonFor(string path) =>
        IsWindowsAbsolutePath(path) || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static bool TryGetRelativeToRoot(string rootPath, string filePath, out string relativePath)
    {
        relativePath = string.Empty;
        if (!IsAbsolutePath(filePath))
        {
            return false;
        }

        var normalizedRoot = NormalizeAbsolutePath(IsAbsolutePath(rootPath) ? rootPath : Path.GetFullPath(rootPath));
        if (IsWindowsAbsolutePath(rootPath) != IsWindowsAbsolutePath(filePath))
        {
            return false;
        }

        var normalizedFile = NormalizeAbsolutePath(filePath);
        var comparison = PathComparisonFor(rootPath);
        if (normalizedFile.Equals(normalizedRoot, comparison))
        {
            relativePath = ".";
            return true;
        }

        var rootPrefix = normalizedRoot.EndsWith('/') ? normalizedRoot : normalizedRoot + "/";
        if (!normalizedFile.StartsWith(rootPrefix, comparison))
        {
            return false;
        }

        relativePath = normalizedFile[rootPrefix.Length..];
        return true;
    }

    private static string CombineWithRoot(string rootPath, string relativePath)
    {
        var normalizedRoot = NormalizeAbsolutePath(IsAbsolutePath(rootPath) ? rootPath : Path.GetFullPath(rootPath));
        return NormalizeAbsolutePath(normalizedRoot + "/" + relativePath.Replace('\\', '/'));
    }

    /// <summary>
    /// Converts a file path into an RFC 3986 compliant URI or relative URI reference per SARIF 2.1.0 §3.4.3.
    /// </summary>
    private static string EncodeArtifactUri(string rawPath)
    {
        if (IsAbsolutePath(rawPath))
        {
            var isWindowsPath = IsWindowsAbsolutePath(rawPath);
            if (!isWindowsPath || OperatingSystem.IsWindows())
            {
                try
                {
                    return new Uri(Path.GetFullPath(rawPath)).AbsoluteUri;
                }
                catch (Exception ex)
                {
                    ArchLensDiagnostics.Report("sarif", "Failed to encode absolute artifact URI; falling back to portable encoding.", ex);
                    // Fall through to portable encoding
                }
            }

            if (isWindowsPath)
            {
                return EncodeWindowsAbsoluteUri(NormalizeAbsolutePath(rawPath));
            }
        }

        var normalized = rawPath.Replace('\\', '/');
        var segments = normalized.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.EscapeDataString(segments[i]);
        }

        return string.Join("/", segments);
    }

    private static string EncodeWindowsAbsoluteUri(string normalizedPath)
    {
        if (normalizedPath.StartsWith("//", StringComparison.Ordinal))
        {
            var body = normalizedPath[2..];
            var slash = body.IndexOf('/');
            var host = slash >= 0 ? body[..slash] : body;
            var rest = slash >= 0 ? body[slash..] : "/";
            return "file://" + Uri.EscapeDataString(host) + EscapeUriPath(rest);
        }

        var drive = normalizedPath[..2];
        var path = normalizedPath.Length > 2 ? normalizedPath[2..] : "/";
        return "file:///" + drive + EscapeUriPath(path);
    }

    private static string EscapeUriPath(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = Uri.EscapeDataString(segments[i]);
        }

        return "/" + string.Join('/', segments);
    }

    private sealed record SarifLog(
        [property: JsonPropertyName("$schema")] string Schema,
        string Version,
        List<SarifRun> Runs);

    private sealed record SarifRun(
        SarifTool Tool,
        List<SarifResult> Results,
        List<SarifInvocation>? Invocations = null,
        Dictionary<string, SarifArtifactLocation>? OriginalUriBaseIds = null);

    private sealed record SarifInvocation(bool ExecutionSuccessful, List<SarifNotification>? ToolExecutionNotifications = null);

    private sealed record SarifNotification(string Level, SarifMessage Message);

    private sealed record SarifTool(SarifToolComponent Driver);

    private sealed record SarifToolComponent(
        string Name,
        string Version,
        string InformationUri,
        List<SarifReportingDescriptor> Rules);

    private sealed record SarifReportingDescriptor(
        string Id,
        SarifMessage ShortDescription,
        SarifConfiguration DefaultConfiguration,
        Dictionary<string, string>? Properties = null);

    private sealed record SarifConfiguration(string Level);

    private sealed record SarifResult(
        string RuleId,
        int RuleIndex,
        string Level,
        SarifMessage Message,
        List<SarifLocation>? Locations,
        Dictionary<string, string>? PartialFingerprints = null,
        List<SarifLocation>? RelatedLocations = null,
        Dictionary<string, string>? Properties = null);

    private sealed record SarifMessage(string Text);

    private sealed record SarifLocation(
        SarifPhysicalLocation PhysicalLocation,
        int? Id = null,
        SarifMessage? Message = null);

    private sealed record SarifPhysicalLocation(SarifArtifactLocation ArtifactLocation, SarifRegion Region);

    private sealed record SarifArtifactLocation(
        string? Uri = null,
        string? UriBaseId = null,
        SarifMessage? Description = null);

    private sealed record SarifRegion(int StartLine, int StartColumn);
}

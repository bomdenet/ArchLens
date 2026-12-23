using ArchLens.Model;

namespace ArchLens.Analysis;

internal static class RuleCheckCoordinator
{
    public static RuleCheckReport CheckRules(
        MetricsEngine metricsEngine,
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        CodeGraph graph,
        IEnumerable<IArchitectureRule> rules,
        int maxViolations = 100,
        bool includeAnalyzerDiagnostics = false,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        bool excludeDegradedProjects = true,
        string? rootNamespace = null,
        RuleSeverity? minAnalyzerSeverity = null)
    {
        var ruleList = rules.ToList();
        var typeMetrics = metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators);
        var mergedDetectors = MergeDetectors(baseDetectors, extraEntryPointDetectors);
        var allViolations = new List<RuleViolation>();
        var suppressedCycles = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenSuppressed = new HashSet<(string Reason, string CycleKey)>();
        var acknowledgedDeadCode = new List<DeadCodeAcknowledgement>();
        var acknowledgedViolations = new List<AcknowledgedRuleViolation>();

        foreach (var rule in ruleList)
        {
            try
            {
                var violations = rule switch
                {
                    NoDeadCodeRule deadCodeRule => deadCodeRule.Evaluate(graph, typeMetrics, mergedDetectors, acknowledgedDeadCode),
                    NoCyclesRule noCyclesRule => noCyclesRule.EvaluateWithSuppressed(graph, typeMetrics, suppressedCycles, seenSuppressed),
                    MaxMetricRule metric => metric.Evaluate(graph, typeMetrics, acknowledgedViolations, extraMetricCalculators, metricsEngine),
                    GodClassRule godClass => godClass.Evaluate(graph, typeMetrics, acknowledgedViolations),
                    _ => rule.Evaluate(graph, typeMetrics)
                };
                allViolations.AddRange(violations);
            }
            catch (Exception ex)
            {
                allViolations.Add(new RuleViolation(
                    RuleId: rule.Id,
                    RuleName: rule.Name,
                    Severity: RuleSeverity.Error,
                    Message: $"Rule '{rule.Id}' failed during evaluation: {ex.Message}",
                    Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["configError"] = "true" }));
            }
        }

        DisambiguateDuplicateProjectViolations(graph, allViolations, acknowledgedViolations);

        var configuredRuleIds = ruleList.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        if (includeAnalyzerDiagnostics && graph.AnalyzerDiagnostics.Count > 0)
        {
            foreach (var diag in graph.AnalyzerDiagnostics)
            {
                if (minAnalyzerSeverity.HasValue && diag.Severity < minAnalyzerSeverity.Value)
                {
                    continue;
                }

                var effectiveRuleId = configuredRuleIds.Contains(diag.Id) ? $"analyzer:{diag.Id}" : diag.Id;
                allViolations.Add(new RuleViolation(
                    RuleId: effectiveRuleId,
                    RuleName: string.IsNullOrWhiteSpace(diag.Title) ? diag.Id : diag.Title,
                    Severity: diag.Severity,
                    Message: $"[{diag.Category}] {diag.Message}",
                    NodeId: diag.ProjectName,
                    Location: diag.Location,
                    Details: new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = "analyzer" }));
            }
        }

        string? configNote = ValidateRootNamespace(graph, rootNamespace);
        var vacuousConfiguration = configNote is not null;
        if (vacuousConfiguration)
        {
            allViolations.Add(new RuleViolation(
                RuleId: "ARCHLENS-CONFIG-001",
                RuleName: "Vacuous rootNamespace configuration",
                Severity: RuleSeverity.Error,
                Message: configNote!));
        }

        IReadOnlyList<string>? skippedDegradedProjects = null;
        if (excludeDegradedProjects &&
            graph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } degradedList })
        {
            var degradedSet = degradedList.ToHashSet(StringComparer.OrdinalIgnoreCase);
            skippedDegradedProjects = degradedList
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var filteredViolations = new List<RuleViolation>(allViolations.Count);
            foreach (var v in allViolations)
            {
                var projNames = ResolveViolationProjects(graph, v);
                if (projNames.Count > 0 && projNames.All(degradedSet.Contains))
                {
                    continue;
                }
                filteredViolations.Add(v);
            }

            allViolations = filteredViolations;
            acknowledgedViolations.RemoveAll(a =>
            {
                var projects = ResolveViolationProjects(graph, a.Violation);
                return projects.Count > 0 && projects.All(degradedSet.Contains);
            });
        }

        if (configNote is null && graph.GetNodes(NodeKind.Type).Any())
        {
            configNote = BuildUnmatchedSelectorAdvisory(graph, ruleList, typeMetrics);
        }

        if (skippedDegradedProjects is { Count: > 0 })
        {
            var loadedPart = graph.LoadStatus is { } ls
                ? $" ({ls.ProjectsLoaded}/{ls.ProjectsExpected} projects loaded cleanly)"
                : string.Empty;
            var skipNotice = $"Partial evaluation: excluded {skippedDegradedProjects.Count} degraded project(s){loadedPart} ({string.Join(", ", skippedDegradedProjects)}). Fix compile/restore errors or pass --include-degraded (MCP: includeDegraded: true).";
            configNote = string.IsNullOrWhiteSpace(configNote) ? skipNotice : $"{configNote} {skipNotice}";
        }

        var configurationError = vacuousConfiguration ||
            allViolations.Any(v => v.Details is not null && v.Details.TryGetValue("configError", out var ce) && ce == "true");

        var ordered = allViolations
            .OrderByDescending(v => v.Severity)
            .ThenBy(v => v.RuleId, StringComparer.Ordinal)
            .ThenBy(v => v.NodeId, StringComparer.Ordinal)
            .ToList();

        static bool IsAnalyzerViolation(RuleViolation v) =>
            v.Details is not null && v.Details.TryGetValue("source", out var src) && src == "analyzer";

        var ruleViolationCountByRule = ordered
            .Where(v => !IsAnalyzerViolation(v))
            .GroupBy(v => v.RuleId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var evaluatedRules = ruleList
            .Select(r => new EvaluatedRuleSummary(r.Id, r.Name, r.Severity, ruleViolationCountByRule.GetValueOrDefault(r.Id, 0)))
            .ToList();
        var knownRuleIds = evaluatedRules.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        if (ruleViolationCountByRule.TryGetValue("ARCHLENS-CONFIG-001", out var configCount) && configCount > 0 &&
            knownRuleIds.Add("ARCHLENS-CONFIG-001"))
        {
            evaluatedRules.Insert(0, new EvaluatedRuleSummary(
                "ARCHLENS-CONFIG-001", "Vacuous rootNamespace configuration", RuleSeverity.Error, configCount));
        }

        if (includeAnalyzerDiagnostics && graph.AnalyzerDiagnostics.Count > 0)
        {
            foreach (var grp in ordered.Where(IsAnalyzerViolation).GroupBy(v => v.RuleId, StringComparer.Ordinal))
            {
                var maxSev = grp.Max(v => v.Severity);
                var sampleName = grp.First().RuleName;
                var displayName = grp.Key.StartsWith("analyzer:", StringComparison.Ordinal) || knownRuleIds.Contains(grp.Key)
                    ? $"{sampleName} [analyzer]"
                    : sampleName;
                evaluatedRules.Add(new EvaluatedRuleSummary(grp.Key, displayName, maxSev, grp.Count()));
            }
        }

        var distinctAcknowledged = acknowledgedDeadCode.Count > 0
            ? acknowledgedDeadCode
                .GroupBy(a => a.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(a => a.Symbol, StringComparer.Ordinal)
                .ToList()
            : null;

        var clampedMax = Math.Max(1, maxViolations);
        return new RuleCheckReport(
            RulesEvaluated: evaluatedRules.Count,
            TotalViolations: ordered.Count,
            ErrorCount: ordered.Count(v => v.Severity == RuleSeverity.Error),
            WarningCount: ordered.Count(v => v.Severity == RuleSeverity.Warning),
            InfoCount: ordered.Count(v => v.Severity == RuleSeverity.Info),
            Truncated: ordered.Count > clampedMax,
            Violations: ordered.Take(clampedMax).ToList(),
            SkippedDegradedProjects: skippedDegradedProjects,
            SuppressedCycles: suppressedCycles.Count > 0 ? suppressedCycles : null,
            EvaluatedRules: evaluatedRules,
            Note: configNote,
            VacuousConfiguration: vacuousConfiguration,
            AcknowledgedDeadCode: distinctAcknowledged,
            ConfigurationError: configurationError,
            AcknowledgedViolations: acknowledgedViolations.Count == 0 ? null : acknowledgedViolations
                .OrderBy(a => a.Violation.RuleId, StringComparer.Ordinal)
                .ThenBy(a => a.Symbol, StringComparer.Ordinal)
                .ThenBy(a => a.Violation.NodeId, StringComparer.Ordinal)
                .ToList());
    }

    public static IReadOnlyList<IEntryPointDetector>? MergeDetectors(
        IReadOnlyList<IEntryPointDetector> baseDetectors,
        IEnumerable<IEntryPointDetector>? extraDetectors)
    {
        var extraList = extraDetectors?.ToList();
        if ((extraList is null || extraList.Count == 0) && baseDetectors.Count == 0)
        {
            return null;
        }

        if (extraList is null || extraList.Count == 0)
        {
            return baseDetectors;
        }

        if (baseDetectors.Count == 0)
        {
            return extraList;
        }

        return [.. baseDetectors, .. extraList];
    }

    public static string? ValidateRootNamespace(CodeGraph graph, string? rootNamespace)
    {
        if (string.IsNullOrWhiteSpace(rootNamespace))
        {
            return null;
        }

        var types = graph.GetNodes(NodeKind.Type).ToList();
        var trimmedRoot = rootNamespace.Trim().TrimEnd('.', '*');
        if (string.IsNullOrWhiteSpace(trimmedRoot))
        {
            return null;
        }

        if (types.Count == 0)
        {
            return $"rootNamespace '{rootNamespace}' matched 0 types (graph contains 0 types); namespace-scoped rules evaluated vacuously. Verify the target workspace contains analyzable projects or pass includeTests: true.";
        }

        var matched = types.Any(t =>
            !string.IsNullOrWhiteSpace(t.Namespace) &&
            (t.Namespace.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase) ||
             t.Namespace.StartsWith(trimmedRoot + ".", StringComparison.OrdinalIgnoreCase)));
        if (matched)
        {
            return null;
        }

        var detectedPrefixes = types
            .Select(t => t.Namespace)
            .Where(ns => !string.IsNullOrWhiteSpace(ns) && ns != "(global)")
            .Select(ns =>
            {
                var dot = ns!.IndexOf('.');
                return dot > 0 ? ns[..dot] : ns;
            })
            .GroupBy(p => p, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(g => g.Key)
            .ToList();

        var prefixHint = detectedPrefixes.Count > 0
            ? $" Detected top-level namespace prefixes: {string.Join(", ", detectedPrefixes)}."
            : string.Empty;

        return $"rootNamespace '{rootNamespace}' matched 0 types (out of {types.Count} in the graph); namespace-scoped preset rules evaluated vacuously.{prefixHint} Verify rootNamespace or omit it.";
    }

    public static List<string> ResolveViolationProjects(CodeGraph graph, RuleViolation v)
    {
        if (v.Details is not null && v.Details.TryGetValue("projects", out var rawProjects) && !string.IsNullOrWhiteSpace(rawProjects))
        {
            return rawProjects.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        }

        if (string.IsNullOrWhiteSpace(v.NodeId))
        {
            return [];
        }

        if (graph.FindNode(v.NodeId) is { ProjectName.Length: > 0 } node)
        {
            return [node.ProjectName];
        }

        if (graph.FindNode($"ns:{v.NodeId}") is { ProjectName.Length: > 0 } nsNode)
        {
            var nsProjects = graph.GetNodes(NodeKind.Type)
                .Where(t => string.Equals(t.Namespace, v.NodeId, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(t.ProjectName))
                .Select(t => t.ProjectName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return nsProjects.Count > 0 ? nsProjects : [nsNode.ProjectName];
        }

        if (graph.Projects.Any(p => p.Name.Equals(v.NodeId, StringComparison.OrdinalIgnoreCase)))
        {
            return [v.NodeId];
        }

        return [];
    }

    private static string? BuildUnmatchedSelectorAdvisory(
        CodeGraph graph,
        List<IArchitectureRule> ruleList,
        IReadOnlyDictionary<string, NodeMetrics> typeMetrics)
    {
        static bool IsUnmatchedSelector(IArchitectureRule r, CodeGraph g) => r switch
        {
            ForbidDependencyRule f => f.CountMatchedSourceSymbols(g) == 0 || f.CountMatchedTargetSymbols(g) == 0,
            AllowOnlyDependenciesRule a => a.CountMatchedSourceSymbols(g) == 0,
            MaxMetricRule m => m.HasUnmatchedTargetSelector(g),
            GodClassRule gc => gc.HasUnmatchedTargetSelector(g),
            NamingConventionRule nc => nc.HasUnmatchedTargetSelector(g),
            SliceIsolationRule si => si.HasUnmatchedSegment(g),
            _ => false
        };

        static bool IsBuiltInPresetRuleId(string id) =>
            id.StartsWith("CLEAN-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("VSA-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("MOD-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("DDD-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("LIB-", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("MIN-", StringComparison.OrdinalIgnoreCase);

        var depSelectorRules = ruleList
            .Where(r => r is ForbidDependencyRule or AllowOnlyDependenciesRule)
            .ToList();
        var presetBoundaryRules = ruleList
            .Where(r => r is ForbidDependencyRule or AllowOnlyDependenciesRule or SliceIsolationRule && IsBuiltInPresetRuleId(r.Id))
            .ToList();
        var allSelectorRules = ruleList
            .Where(r => r is ForbidDependencyRule or AllowOnlyDependenciesRule or MaxMetricRule or GodClassRule or NamingConventionRule or SliceIsolationRule)
            .ToList();

        if (depSelectorRules.Count > 0 && depSelectorRules.All(r => IsUnmatchedSelector(r, graph)) &&
            allSelectorRules.Count == depSelectorRules.Count)
        {
            var ruleIds = string.Join(", ", depSelectorRules.Select(r => r.Id));
            return $"Advisory: all dependency selector rule(s) ({ruleIds}) matched 0 symbols in the graph; verify namespace/project globs match this codebase.";
        }

        if (presetBoundaryRules.Count > 0 && presetBoundaryRules.All(r => IsUnmatchedSelector(r, graph)))
        {
            var ruleIds = string.Join(", ", presetBoundaryRules.Select(r => r.Id));
            var inferred = ArchitectureTopologyInferrer.Infer(graph, typeMetrics);
            var rootHint = string.IsNullOrWhiteSpace(inferred.RootNamespace)
                ? string.Empty
                : $" (root_namespace: '{inferred.RootNamespace}')";
            var layersHint = inferred.Layers.Count > 0
                ? "; suggested layers: " + string.Join(", ", inferred.Layers.Select(kv => $"{kv.Key}=[{string.Join(", ", kv.Value)}]"))
                : string.Empty;
            return $"Advisory: all architectural boundary rule(s) ({ruleIds}) matched 0 symbols in the graph. Suggested preset: '{inferred.RecommendedPreset}'{rootHint}{layersHint}. Customize .archlens.yaml ('layers:' / 'preset:') or pass --root-namespace / rootNamespace to match this codebase.";
        }

        if (allSelectorRules.Count == 0)
        {
            return null;
        }

        string? configNote = null;
        var unmatchedCustom = allSelectorRules
            .Where(r => !IsBuiltInPresetRuleId(r.Id) && IsUnmatchedSelector(r, graph))
            .ToList();
        if (unmatchedCustom.Count > 0)
        {
            var ruleIds = string.Join(", ", unmatchedCustom.Select(r => r.Id));
            configNote = $"Advisory: selector rule(s) ({ruleIds}) matched 0 symbols in the graph; verify target/namespace/segment globs match this codebase.";
        }

        var partialUnmatchedBoundary = presetBoundaryRules
            .Where(r => r switch
            {
                ForbidDependencyRule f => f.CountMatchedSourceSymbols(graph) == 0,
                AllowOnlyDependenciesRule a => a.CountMatchedSourceSymbols(graph) == 0,
                SliceIsolationRule si => si.HasUnmatchedSegment(graph),
                _ => false
            })
            .ToList();
        if (partialUnmatchedBoundary.Count > 0)
        {
            var ruleIds = string.Join(", ", partialUnmatchedBoundary.Select(r => r.Id));
            var partialNote = $"Note: boundary rule(s) {ruleIds} matched 0 source symbols; verify your layers: mapping.";
            configNote = string.IsNullOrWhiteSpace(configNote) ? partialNote : $"{configNote} {partialNote}";
        }

        return configNote;
    }

    private static void DisambiguateDuplicateProjectViolations(
        CodeGraph graph,
        List<RuleViolation> violations,
        List<AcknowledgedRuleViolation> acknowledgedViolations)
    {
        if (violations.Count == 0 && acknowledgedViolations.Count == 0)
        {
            return;
        }

        var duplicateTypeFullNames = FindDuplicateFullNamesAcrossProjects(graph, NodeKind.Type);
        var duplicateMethodFullNames = FindDuplicateFullNamesAcrossProjects(graph, NodeKind.Method);
        if (duplicateTypeFullNames.Count == 0 && duplicateMethodFullNames.Count == 0)
        {
            return;
        }

        bool IsDuplicateNode(CodeNode? node) =>
            node is not null &&
            !string.IsNullOrWhiteSpace(node.ProjectName) &&
            ((node.Kind == NodeKind.Type && duplicateTypeFullNames.Contains(node.FullName)) ||
             (node.Kind == NodeKind.Method && duplicateMethodFullNames.Contains(node.FullName)));

        static string Qualify(CodeNode node) =>
            node.FullName.StartsWith(node.ProjectName + "::", StringComparison.Ordinal)
                ? node.FullName
                : $"{node.ProjectName}::{node.FullName}";

        static string ReplaceFirstQuoted(string message, string rawName, string qualifiedName, int startIndex, out int afterIndex)
        {
            var token = $"'{rawName}'";
            var idx = message.IndexOf(token, startIndex, StringComparison.Ordinal);
            if (idx < 0)
            {
                afterIndex = startIndex;
                return message;
            }
            var replacement = $"'{qualifiedName}'";
            afterIndex = idx + replacement.Length;
            return string.Concat(message.AsSpan(0, idx), replacement, message.AsSpan(idx + token.Length));
        }

        RuleViolation DisambiguateOne(RuleViolation v)
        {
            if (v.Details is not null && v.Details.TryGetValue("source", out var src) && src == "analyzer")
            {
                return v;
            }

            var fromNode = !string.IsNullOrWhiteSpace(v.NodeId) ? graph.FindNode(v.NodeId) : null;
            var toNode = !string.IsNullOrWhiteSpace(v.TargetNodeId) ? graph.FindNode(v.TargetNodeId) : null;
            var dupFrom = IsDuplicateNode(fromNode);
            var dupTo = IsDuplicateNode(toNode);
            if (!dupFrom && !dupTo)
            {
                return v;
            }

            var newNodeId = v.NodeId;
            var newTargetNodeId = v.TargetNodeId;
            var newMessage = v.Message;
            var searchFrom = 0;

            if (dupFrom)
            {
                var qualifiedFrom = Qualify(fromNode!);
                if (string.Equals(newNodeId, fromNode!.FullName, StringComparison.Ordinal))
                {
                    newNodeId = qualifiedFrom;
                }
                if (!newMessage.Contains($"'{qualifiedFrom}'", StringComparison.Ordinal))
                {
                    newMessage = ReplaceFirstQuoted(newMessage, fromNode.FullName, qualifiedFrom, searchFrom, out searchFrom);
                }
            }

            if (dupTo)
            {
                var qualifiedTo = Qualify(toNode!);
                if (string.Equals(newTargetNodeId, toNode!.FullName, StringComparison.Ordinal))
                {
                    newTargetNodeId = qualifiedTo;
                }
                if (!newMessage.Contains($"'{qualifiedTo}'", StringComparison.Ordinal) ||
                    (dupFrom && string.Equals(fromNode!.FullName, toNode.FullName, StringComparison.Ordinal)))
                {
                    newMessage = ReplaceFirstQuoted(newMessage, toNode.FullName, qualifiedTo, searchFrom, out _);
                }
            }

            var newDetails = v.Details;
            if (dupFrom && (newDetails is null || !newDetails.ContainsKey("project")))
            {
                var copy = newDetails is not null
                    ? new Dictionary<string, string>(newDetails, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                copy["project"] = fromNode!.ProjectName;
                newDetails = copy;
            }

            return v with
            {
                NodeId = newNodeId,
                TargetNodeId = newTargetNodeId,
                Message = newMessage,
                Details = newDetails
            };
        }

        for (var i = 0; i < violations.Count; i++)
        {
            violations[i] = DisambiguateOne(violations[i]);
        }

        for (var i = 0; i < acknowledgedViolations.Count; i++)
        {
            var ack = acknowledgedViolations[i];
            var updatedViolation = DisambiguateOne(ack.Violation);
            var fromNode = !string.IsNullOrWhiteSpace(ack.Violation.NodeId) ? graph.FindNode(ack.Violation.NodeId) : null;
            var updatedSymbol = IsDuplicateNode(fromNode) ? Qualify(fromNode!) : ack.Symbol;
            if (!ReferenceEquals(updatedViolation, ack.Violation) || !string.Equals(updatedSymbol, ack.Symbol, StringComparison.Ordinal))
            {
                acknowledgedViolations[i] = ack with { Violation = updatedViolation, Symbol = updatedSymbol };
            }
        }
    }

    private static HashSet<string> FindDuplicateFullNamesAcrossProjects(CodeGraph graph, NodeKind kind)
    {
        var firstProjectByFullName = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in graph.GetNodes(kind))
        {
            if (string.IsNullOrWhiteSpace(node.ProjectName))
            {
                continue;
            }
            if (!firstProjectByFullName.TryGetValue(node.FullName, out var firstProject))
            {
                firstProjectByFullName[node.FullName] = node.ProjectName;
            }
            else if (!string.Equals(firstProject, node.ProjectName, StringComparison.Ordinal))
            {
                duplicates.Add(node.FullName);
            }
        }
        return duplicates;
    }
}

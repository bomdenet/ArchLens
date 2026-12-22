using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// High-level agent-friendly architecture query facade.
/// Transport-agnostic: consumed identically by MCP tools, CLI commands, and future UI/CI adapters.
/// </summary>
public sealed class ArchitectureAnalyzerService
{
    private static readonly HashSet<string> ArchitecturalCuratedRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "CA1001", "CA1063", "CA1502", "CA1506", "CA1806", "CA1816",
        "CA2000", "CA2012", "CA2016", "CA2213", "CA2215", "CA2216", "CA2245",
        "CA2300", "CA2301", "CA2310", "CA2311", "CA2326",
        "CA5350", "CA5351", "CA5359", "CA5394"
    };

    private static readonly HashSet<string> ArchitecturalNoisyRules = new(StringComparer.OrdinalIgnoreCase)
    {
        "CA1068", "CA1848", "CA1822", "CA1859", "CA1873", "CA1062", "CA1707", "CA2007",
        "RS0016", "RS0017", "RS0022", "RS0024", "RS0025", "RS0026", "RS0027", "RS0036", "RS0037", "RS0041"
    };

    private static bool IsNoisyArchitecturalDiagnostic(AnalyzerDiagnostic d)
    {
        if (ArchitecturalNoisyRules.Contains(d.Id))
        {
            return true;
        }

        if (d.Id.StartsWith("RS00", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(d.Category, "ApiDesign", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (d.Id.StartsWith("SA", StringComparison.OrdinalIgnoreCase) ||
            d.Id.StartsWith("SX", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (d.Id.StartsWith("RCS", StringComparison.OrdinalIgnoreCase) &&
            d.Severity != RuleSeverity.Error &&
            (string.Equals(d.Category, "Style", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(d.Category, "Formatting", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(d.Category, "Readability", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private readonly MetricsEngine _metricsEngine;
    private readonly IReadOnlyList<IEntryPointDetector> _customEntryPointDetectors;
    private readonly DeadCodeAnalyzer _deadCodeAnalyzer;

    public ArchitectureAnalyzerService(
        MetricsEngine? metricsEngine = null,
        IEnumerable<IEntryPointDetector>? customEntryPointDetectors = null)
    {
        _metricsEngine = metricsEngine ?? new MetricsEngine();
        _customEntryPointDetectors = customEntryPointDetectors?.ToList() ?? [];
        _deadCodeAnalyzer = new DeadCodeAnalyzer(_customEntryPointDetectors);
    }

    public SuggestedConfigResult SuggestConfig(CodeGraph graph) =>
        ArchitectureTopologyInferrer.Infer(graph, _metricsEngine.CalculateTypeMetrics(graph));

    public SolutionOverviewReport GetOverview(ArchitectureSnapshot snapshot, int topNamespacesLimit = 25)
    {
        var graph = snapshot.Graph;
        var types = graph.GetNodes(NodeKind.Type).ToList();
        var methods = graph.GetNodes(NodeKind.Method).ToList();
        var namespaces = graph.GetNodes(NodeKind.Namespace).ToList();
        var projectCycles = CycleDetector.FindCycles(graph, NodeKind.Project);
        var namespaceCycles = CycleDetector.FindCycles(graph, NodeKind.Namespace);
        var namespaceAdjacency = namespaceCycles.Count > 0 ? graph.BuildAdjacency(NodeKind.Namespace) : null;
        var suppressedNamespaceCycles = new Dictionary<string, int>(StringComparer.Ordinal);
        var actionableNamespaceCycleCount = 0;
        foreach (var cycle in namespaceCycles)
        {
            var reason = CycleDetector.GetDefaultNamespaceSuppressionReason(cycle, namespaceAdjacency);
            if (reason is not null)
            {
                suppressedNamespaceCycles[reason] = suppressedNamespaceCycles.GetValueOrDefault(reason, 0) + 1;
            }
            else
            {
                actionableNamespaceCycleCount++;
            }
        }

        var allNamespaces = types
            .Where(t => !string.IsNullOrWhiteSpace(t.Namespace))
            .GroupBy(t => t.Namespace!, StringComparer.Ordinal)
            .Select(g => new NamespaceSummary(g.Key, g.Count(), g.Sum(t => t.LineCount)))
            .OrderByDescending(n => n.TypeCount)
            .ToList();

        var clampedNsLimit = Math.Max(1, topNamespacesLimit);
        var topNamespaces = allNamespaces.Take(clampedNsLimit).ToList();
        var topNamespacesTruncated = allNamespaces.Count > topNamespaces.Count;

        return new SolutionOverviewReport(
            SnapshotId: snapshot.SnapshotId,
            TargetPath: snapshot.TargetPath,
            CapturedAt: snapshot.CapturedAt,
            ProjectCount: graph.Projects.Count,
            NamespaceCount: namespaces.Count,
            TypeCount: types.Count,
            DependencyEdgeCount: graph.Edges.Count,
            ProjectCycleCount: projectCycles.Count,
            NamespaceCycleCount: actionableNamespaceCycleCount,
            Projects: graph.Projects,
            TopNamespaces: topNamespaces,
            Diagnostics: graph.Diagnostics,
            MethodCount: graph.MethodsIncluded ? methods.Count : null,
            MethodsIncluded: graph.MethodsIncluded,
            TopNamespacesTruncated: topNamespacesTruncated,
            LoadStatus: graph.LoadStatus,
            NamespaceCycleCountRaw: suppressedNamespaceCycles.Count > 0 ? namespaceCycles.Count : null,
            SuppressedNamespaceCycles: suppressedNamespaceCycles.Count > 0 ? suppressedNamespaceCycles : null);
    }

    public DependencyGraphReport GetDependencyGraph(
        CodeGraph graph,
        NodeKind scope = NodeKind.Namespace,
        string? filterPattern = null,
        int maxNodes = 60,
        int? maxEdges = null,
        bool includeCycles = true,
        int maxCycles = 20,
        bool includeSuppressedCycles = false)
    {
        var adj = graph.BuildAdjacency(scope);
        var rawCycles = CycleDetector.FindCycles(graph, scope);

        var filteredNodes = adj.Keys
            .Where(k => GlobMatcher.IsMatch(k, filterPattern))
            .OrderByDescending(k => adj[k].Count)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();
        var filteredSet = filteredNodes.ToHashSet(StringComparer.Ordinal);

        var scopedCycles = string.IsNullOrWhiteSpace(filterPattern)
            ? rawCycles
            : rawCycles.Where(c => c.Nodes.Any(filteredSet.Contains)).ToList();

        Dictionary<string, int>? suppressedCycles = null;
        IReadOnlyList<CycleInfo> allCycles;
        if (!includeSuppressedCycles && scope is NodeKind.Namespace or NodeKind.Type)
        {
            var actionable = new List<CycleInfo>(scopedCycles.Count);
            var suppressed = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var cycle in scopedCycles)
            {
                var reason = CycleDetector.GetDefaultSuppressionReason(graph, cycle, adj);
                if (reason is not null)
                {
                    suppressed[reason] = suppressed.GetValueOrDefault(reason, 0) + 1;
                }
                else
                {
                    actionable.Add(cycle);
                }
            }
            allCycles = actionable;
            if (suppressed.Count > 0) suppressedCycles = suppressed;
        }
        else
        {
            allCycles = scopedCycles;
        }

        var clampedNodes = Math.Max(1, maxNodes);
        var nodesTruncated = filteredNodes.Count > clampedNodes;
        var selectedSet = filteredNodes.Take(clampedNodes).ToHashSet(StringComparer.Ordinal);

        var totalEdgesInScope = 0;
        foreach (var from in filteredSet)
        {
            foreach (var to in adj[from])
            {
                if (filteredSet.Contains(to))
                {
                    totalEdgesInScope++;
                }
            }
        }

        var allSelectedEdges = new List<DependencyGraphEdgeDto>();
        foreach (var from in selectedSet.OrderBy(x => x, StringComparer.Ordinal))
        {
            foreach (var to in adj[from].OrderBy(x => x, StringComparer.Ordinal))
            {
                if (selectedSet.Contains(to))
                {
                    allSelectedEdges.Add(new DependencyGraphEdgeDto(from, to));
                }
            }
        }

        var edgesTruncated = (maxEdges.HasValue && allSelectedEdges.Count > Math.Max(0, maxEdges.Value)) ||
                             allSelectedEdges.Count < totalEdgesInScope;
        var returnedEdges = maxEdges.HasValue && allSelectedEdges.Count > Math.Max(0, maxEdges.Value)
            ? allSelectedEdges.Take(Math.Max(0, maxEdges!.Value)).ToList()
            : allSelectedEdges;

        var returnedCycles = includeCycles
            ? allCycles.Take(Math.Max(0, maxCycles)).ToList()
            : [];
        var cyclesTruncated = includeCycles && allCycles.Count > returnedCycles.Count;
        var isFiltered = !string.IsNullOrWhiteSpace(filterPattern);
        var hasCrossBoundaryCycle = isFiltered && returnedCycles.Any(c => c.Nodes.Any(n => !selectedSet.Contains(n)));
        var graphNote = hasCrossBoundaryCycle
            ? "Cycles include all cycles touching filtered nodes (some cycle members lie outside the filtered node list)."
            : null;

        return new DependencyGraphReport(
            Scope: scope,
            TotalNodesInScope: filteredNodes.Count,
            ReturnedNodeCount: selectedSet.Count,
            Truncated: nodesTruncated || edgesTruncated || cyclesTruncated,
            Cycles: returnedCycles,
            Nodes: selectedSet.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Edges: returnedEdges,
            TotalEdgeCount: totalEdgesInScope,
            ReturnedEdgeCount: returnedEdges.Count,
            EdgesTruncated: edgesTruncated,
            TotalCycleCount: allCycles.Count,
            SuppressedCycles: suppressedCycles,
            TotalNodesBeforeFilter: isFiltered && filteredNodes.Count != adj.Count ? adj.Count : null,
            Note: graphNote);
    }

    public HotspotsReport GetHotspots(
        CodeGraph graph,
        string sortBy = "complexity",
        string? filterPattern = null,
        NodeKind scope = NodeKind.Type,
        int topN = 15,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null)
    {
        var key = (sortBy ?? string.Empty).Trim().ToLowerInvariant();
        if (key == "distance" && scope != NodeKind.Namespace)
        {
            throw new ArgumentException("Metric 'distance' (Distance from Main Sequence) is only defined at scope='namespace'. Pass scope: 'namespace'.");
        }

        if (scope is NodeKind.Method or NodeKind.Namespace &&
            key is "lcom4" or "cohesion" or "ctor" or "constructor_params" or "god_class" or "godclass")
        {
            var scopeLabel = scope == NodeKind.Method ? "method" : "namespace";
            throw new ArgumentException($"Metric '{sortBy}' is only defined at type scope (not scope='{scopeLabel}'). Pass scope: 'type'.");
        }

        if (graph.LoadStatus?.Approximate == true && key is "cognitive" or "cognitive_complexity" or "total_cognitive")
        {
            throw new ArgumentException("Cognitive complexity is unavailable with backend='il'. Use the Roslyn backend instead (--backend roslyn / backend: 'roslyn').");
        }

        var metricsMap = scope switch
        {
            NodeKind.Namespace => _metricsEngine.CalculateNamespaceMetrics(graph, extraMetricCalculators),
            NodeKind.Method => _metricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators),
            _ => _metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators)
        };

        var filtered = metricsMap.Values
            .Where(m => GlobMatcher.IsMatch(m.Name, filterPattern))
            .ToList();

        // Align default unfiltered lcom4 / ctor hotspot rankings with the rule engine's noise exclusions
        // (DbContext, XAML, Razor, *Options, migrations for lcom4; records/DTOs for ctor).
        string? hotspotsNote = null;
        if (scope == NodeKind.Type && string.IsNullOrWhiteSpace(filterPattern) &&
            key is "lcom4" or "cohesion" or "ctor" or "constructor_params")
        {
            var ruleMetricName = key is "lcom4" or "cohesion" ? "lcom4" : "constructor_params";
            var beforeCount = filtered.Count;
            filtered = filtered
                .Where(m => !MaxMetricRule.ShouldExcludeEfOrGeneratedNode(graph, m, ruleMetricName))
                .ToList();
            var excludedCount = beforeCount - filtered.Count;
            if (excludedCount > 0)
            {
                hotspotsNote = ruleMetricName == "constructor_params"
                    ? $"{excludedCount} record/data type(s) excluded by default; pass a filter (e.g. '*') to include all types."
                    : $"{excludedCount} EF/generated/UI/options type(s) excluded by default; pass a filter (e.g. '*') to include all types.";
            }
        }

        var isBuiltIn = key is
            "god_class" or "godclass" or
            "cognitive" or "cognitive_complexity" or "total_cognitive" or
            "lcom4" or "cohesion" or
            "coupling" or "ce" or "efferent" or
            "afferent" or "ca" or
            "instability" or
            "distance" or
            "lines" or "loc" or "size" or
            "ctor" or "constructor_params" or
            "complexity" or "cyclomatic" or "cyclomatic_complexity" or "total_complexity" or "total_cyclomatic";

        var registeredCustomMetrics = _metricsEngine.GetRegisteredCustomMetricNames(extraMetricCalculators);
        if (!isBuiltIn &&
            !registeredCustomMetrics.Contains(sortBy!) &&
            !metricsMap.Values.Any(m => HasValidCustomMetric(m, sortBy!)))
        {
            var customNames = metricsMap.Values
                .Where(m => m.CustomMetrics is { Count: > 0 })
                .SelectMany(m => m.CustomMetrics!.Keys)
                .Concat(registeredCustomMetrics)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var customHint = customNames.Count > 0 ? $" Custom metrics: {string.Join(", ", customNames)}." : string.Empty;
            throw new ArgumentException(
                $"Unknown hotspots sortBy '{sortBy}'. Supported values: complexity, total_complexity, god_class, cognitive, total_cognitive, lcom4, coupling, afferent, instability, distance (namespace scope), lines, ctor.{customHint}");
        }

        IOrderedEnumerable<NodeMetrics> ordered = key switch
        {
            "god_class" or "godclass" => filtered
                .OrderByDescending(m => ComputeGodClassScore(m))
                .ThenByDescending(m => m.LineCount)
                .ThenByDescending(m => m.CyclomaticComplexity),
            "cognitive" or "cognitive_complexity" => filtered.OrderByDescending(m => m.MaxMethodCognitiveComplexity).ThenByDescending(m => m.CognitiveComplexity),
            "total_cognitive" => filtered.OrderByDescending(m => m.CognitiveComplexity).ThenByDescending(m => m.MaxMethodCognitiveComplexity),
            "lcom4" or "cohesion" => filtered.OrderByDescending(m => m.Lcom4).ThenByDescending(m => m.EfferentCoupling),
            "coupling" or "ce" or "efferent" => filtered.OrderByDescending(m => m.EfferentCoupling).ThenByDescending(m => m.AfferentCoupling),
            "afferent" or "ca" => filtered.OrderByDescending(m => m.AfferentCoupling).ThenByDescending(m => m.EfferentCoupling),
            "instability" => filtered.OrderByDescending(m => m.Instability).ThenByDescending(m => m.EfferentCoupling),
            "distance" => filtered.OrderByDescending(m => m.DistanceFromMainSequence ?? 0).ThenByDescending(m => m.EfferentCoupling),
            "lines" or "loc" or "size" => filtered.OrderByDescending(m => m.LineCount),
            "ctor" or "constructor_params" => filtered.OrderByDescending(m => m.ConstructorParameterCount).ThenByDescending(m => m.EfferentCoupling),
            "total_complexity" or "total_cyclomatic" => filtered.OrderByDescending(m => m.CyclomaticComplexity).ThenByDescending(m => m.MaxMethodComplexity),
            "complexity" or "cyclomatic" or "cyclomatic_complexity" => filtered.OrderByDescending(m => m.MaxMethodComplexity).ThenByDescending(m => m.CyclomaticComplexity),
            _ => filtered
                .OrderByDescending(m => HasValidCustomMetric(m, sortBy!))
                .ThenByDescending(m => GetValidCustomMetric(m, sortBy!))
        };

        var items = ordered.Take(Math.Max(1, topN)).ToList();
        int? matchedCount = !string.IsNullOrWhiteSpace(filterPattern) || filtered.Count != metricsMap.Count
            ? filtered.Count
            : null;
        return new HotspotsReport(scope, sortBy!, metricsMap.Count, items, hotspotsNote, matchedCount);
    }

    public static double ComputeGodClassScore(NodeMetrics m) =>
        Math.Round((m.LineCount / 500.0) * (m.CyclomaticComplexity / 50.0) * (m.EfferentCoupling / 20.0), 3);

    private static bool HasValidCustomMetric(NodeMetrics m, string metricName) =>
        m.CustomMetrics is not null &&
        m.CustomMetrics.TryGetValue(metricName, out var v) &&
        !double.IsNaN(v);

    private static double GetValidCustomMetric(NodeMetrics m, string metricName) =>
        m.CustomMetrics is not null &&
        m.CustomMetrics.TryGetValue(metricName, out var v) &&
        !double.IsNaN(v)
            ? v
            : double.NegativeInfinity;

    public RuleCheckReport CheckRules(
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
        var typeMetrics = _metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators);
        var mergedDetectors = MergeDetectors(extraEntryPointDetectors);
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
                    MaxMetricRule metric => metric.Evaluate(graph, typeMetrics, acknowledgedViolations, extraMetricCalculators, _metricsEngine),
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
            // Every degraded project is excluded from evaluation, even when it produced no
            // violations. Reporting only projects that happened to have violations made an
            // empty result look like a clean pass.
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

        // Advisory when configured selector rules matched 0 symbols in a non-empty graph
        if (configNote is null && graph.GetNodes(NodeKind.Type).Any())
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
                configNote = $"Advisory: all dependency selector rule(s) ({ruleIds}) matched 0 symbols in the graph; verify namespace/project globs match this codebase.";
            }
            else if (presetBoundaryRules.Count > 0 && presetBoundaryRules.All(r => IsUnmatchedSelector(r, graph)))
            {
                var ruleIds = string.Join(", ", presetBoundaryRules.Select(r => r.Id));
                var inferred = ArchitectureTopologyInferrer.Infer(graph, typeMetrics);
                var rootHint = string.IsNullOrWhiteSpace(inferred.RootNamespace)
                    ? string.Empty
                    : $" (root_namespace: '{inferred.RootNamespace}')";
                var layersHint = inferred.Layers.Count > 0
                    ? "; suggested layers: " + string.Join(", ", inferred.Layers.Select(kv => $"{kv.Key}=[{string.Join(", ", kv.Value)}]"))
                    : string.Empty;
                configNote = $"Advisory: all architectural boundary rule(s) ({ruleIds}) matched 0 symbols in the graph. Suggested preset: '{inferred.RecommendedPreset}'{rootHint}{layersHint}. Customize .archlens.yaml ('layers:' / 'preset:') or pass --root-namespace / rootNamespace to match this codebase.";
            }
            else if (allSelectorRules.Count > 0)
            {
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
            }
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

        // Reconcile Roslyn analyzer diagnostics into evaluatedRules distinctly from YAML/built-in rules
        // so sum(evaluatedRules[].ViolationCount) == totalViolations without merging colliding IDs.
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

    private static List<string> ResolveViolationProjects(CodeGraph graph, RuleViolation v)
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

    public DeadCodeReport AnalyzeDeadCode(
        CodeGraph graph,
        NodeKind scope = NodeKind.Type,
        bool treatPublicApiAsEntryPoint = true,
        string? filterPattern = null,
        int maxItems = 100,
        IEnumerable<IEntryPointDetector>? extraDetectors = null,
        bool? testsExcluded = null,
        string? profile = null,
        IReadOnlyList<DeadCodeAcknowledgement>? acknowledged = null,
        bool? treatPublicApiOverride = null,
        IReadOnlyList<string>? excludePatterns = null,
        bool includeTestOnly = false)
    {
        if (extraDetectors is null)
        {
            return _deadCodeAnalyzer.Analyze(graph, scope, treatPublicApiAsEntryPoint, filterPattern, maxItems, testsExcluded: testsExcluded, profile: profile, acknowledged: acknowledged, treatPublicApiOverride: treatPublicApiOverride, excludePatterns: excludePatterns, includeTestOnly: includeTestOnly);
        }

        var combined = new DeadCodeAnalyzer(MergeDetectors(extraDetectors));
        return combined.Analyze(graph, scope, treatPublicApiAsEntryPoint, filterPattern, maxItems, testsExcluded: testsExcluded, profile: profile, acknowledged: acknowledged, treatPublicApiOverride: treatPublicApiOverride, excludePatterns: excludePatterns, includeTestOnly: includeTestOnly);
    }

    private IReadOnlyList<IEntryPointDetector>? MergeDetectors(IEnumerable<IEntryPointDetector>? extraDetectors)
    {
        var extraList = extraDetectors?.ToList();
        if ((extraList is null || extraList.Count == 0) && _customEntryPointDetectors.Count == 0)
        {
            return null;
        }

        if (extraList is null || extraList.Count == 0)
        {
            return _customEntryPointDetectors;
        }

        if (_customEntryPointDetectors.Count == 0)
        {
            return extraList;
        }

        return [.. _customEntryPointDetectors, .. extraList];
    }

    public DiAnalysisReport AnalyzeDi(CodeGraph graph, bool sameProjectOnly = false) =>
        DiGraphAnalyzer.Analyze(graph, sameProjectOnly);

    public AnalyzerDiagnosticsReport GetAnalyzerDiagnostics(
        CodeGraph graph,
        IReadOnlyList<string>? categories = null,
        int maxItems = 100,
        RuleSeverity? minSeverity = null,
        string? filterPattern = null,
        bool excludeDegradedProjects = true,
        bool elevated = false,
        int? maxPerRule = null,
        IReadOnlySet<string>? excludeRules = null,
        string? profile = null)
    {
        string? normalizedProfile = null;
        if (!string.IsNullOrWhiteSpace(profile))
        {
            normalizedProfile = profile.Trim().ToLowerInvariant() switch
            {
                "architectural" or "arch" => "architectural",
                "project" or "default" => "project",
                "all" => "all",
                _ => throw new ArgumentException(
                    $"Unknown analyzer profile '{profile}'. Supported profiles: 'architectural', 'project', 'all'.",
                    nameof(profile))
            };
        }

        var excludeRuleSet = excludeRules is { Count: > 0 }
            ? new HashSet<string>(excludeRules.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;
        var filter = categories is { Count: > 0 } &&
                     !categories.Any(c => c.Equals("all", StringComparison.OrdinalIgnoreCase) || c == "*")
            ? categories.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        if (filter is not null &&
            graph.AnalyzersLoadedCount is > 0 &&
            graph.AvailableAnalyzerCategories is { Count: > 0 } availableCategories)
        {
            var availableSet = availableCategories.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unknown = categories!
                .Where(c => !string.IsNullOrWhiteSpace(c) && !availableSet.Contains(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (unknown.Count > 0)
            {
                var label = unknown.Count == 1 ? "category" : "categories";
                throw new ArgumentException(
                    $"Unknown analyzer {label}: {string.Join(", ", unknown.Select(c => $"'{c}'"))}. " +
                    $"Available categories from loaded analyzers: {string.Join(", ", availableCategories)} (or 'all').");
            }
        }

        var degradedSet = excludeDegradedProjects &&
                          graph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } dl }
            ? dl.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;

        Dictionary<string, List<(string FullName, string? Namespace, int StartLine, int EndLine)>>? typeSpansByFile = null;
        if (!string.IsNullOrWhiteSpace(filterPattern))
        {
            typeSpansByFile = new Dictionary<string, List<(string, string?, int, int)>>(StringComparer.OrdinalIgnoreCase);
            void AddTypeSpan(string filePath, string fullName, string? ns, int startLine, int endLine)
            {
                if (string.IsNullOrWhiteSpace(filePath)) return;
                if (!typeSpansByFile.TryGetValue(filePath, out var list))
                {
                    list = [];
                    typeSpansByFile[filePath] = list;
                }
                list.Add((fullName, ns, startLine, endLine));
            }

            foreach (var t in graph.GetNodes(NodeKind.Type))
            {
                if (t.Metadata is not null &&
                    t.Metadata.TryGetValue(MetadataKeys.DeclarationSpans, out var rawSpans) &&
                    !string.IsNullOrWhiteSpace(rawSpans))
                {
                    var parsedAny = false;
                    foreach (var entry in rawSpans.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = entry.Split('|');
                        if (parts.Length == 3 &&
                            int.TryParse(parts[1], out var sLine) &&
                            int.TryParse(parts[2], out var eLine))
                        {
                            AddTypeSpan(parts[0], t.FullName, t.Namespace, sLine, eLine);
                            parsedAny = true;
                        }
                    }
                    if (parsedAny) continue;
                }

                var fp = t.Location?.FilePath;
                if (string.IsNullOrWhiteSpace(fp)) continue;
                var startLine = t.Location!.Line;
                var endLine = t.LineCount > 0 ? startLine + t.LineCount - 1 : int.MaxValue;
                AddTypeSpan(fp, t.FullName, t.Namespace, startLine, endLine);
            }
        }

        bool MatchesTypeOrNamespaceInFile(AnalyzerDiagnostic d)
        {
            if (typeSpansByFile is null || d.Location?.FilePath is not { } sfp ||
                !typeSpansByFile.TryGetValue(sfp, out var spans))
            {
                return false;
            }

            var diagLine = d.Location.Line;
            if (diagLine > 0)
            {
                var containing = spans.Where(s => diagLine >= s.StartLine && diagLine <= s.EndLine).ToList();
                if (containing.Count > 0)
                {
                    return containing.Any(s =>
                        GlobMatcher.IsMatch(s.FullName, filterPattern) ||
                        (!string.IsNullOrWhiteSpace(s.Namespace) && GlobMatcher.IsMatch(s.Namespace, filterPattern)));
                }
            }

            // Fallback when diagnostic line is outside declared type spans (e.g. file-level or namespace-level diagnostic)
            return spans.Any(s =>
                (!string.IsNullOrWhiteSpace(s.Namespace) && GlobMatcher.IsMatch(s.Namespace, filterPattern)) ||
                (diagLine <= 0 && GlobMatcher.IsMatch(s.FullName, filterPattern)));
        }

        var filterHasPathSep = !string.IsNullOrWhiteSpace(filterPattern) &&
            (filterPattern.Contains('/') || filterPattern.Contains('\\'));
        string? normalizedRelFilterPath = null;
        if (!string.IsNullOrWhiteSpace(filterPattern) &&
            !filterPattern.Contains('*') && !filterPattern.Contains('?') &&
            Path.IsPathRooted(filterPattern) &&
            !string.IsNullOrWhiteSpace(graph.RootPath))
        {
            try
            {
                var rel = Path.GetRelativePath(graph.RootPath, Path.GetFullPath(filterPattern)).Replace('\\', '/');
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                {
                    normalizedRelFilterPath = rel;
                }
            }
            catch
            {
                // Ignore invalid path syntax
            }
        }

        var inScopeBeforeFilter = graph.AnalyzerDiagnostics
            .Where(d => filter is null || filter.Contains(d.Category))
            .Where(d => degradedSet is null || d.ProjectName is null || !degradedSet.Contains(d.ProjectName))
            .ToList();

        var normalizedGlobFilter = filterPattern?.Replace('\\', '/');
        var matchingScope = inScopeBeforeFilter
            .Where(d => string.IsNullOrWhiteSpace(filterPattern) ||
                        GlobMatcher.IsMatch(d.Id, filterPattern) ||
                        (d.Location?.FilePath is { } fp &&
                         (GlobMatcher.IsMatch(fp, normalizedGlobFilter!) ||
                          (normalizedRelFilterPath is not null && fp.Equals(normalizedRelFilterPath, StringComparison.OrdinalIgnoreCase)) ||
                          (!filterHasPathSep && GlobMatcher.IsMatch(Path.GetFileName(fp), filterPattern)))) ||
                        (d.ProjectName is { } pn && GlobMatcher.IsMatch(pn, filterPattern)) ||
                        MatchesTypeOrNamespaceInFile(d))
            .ToList();

        var afterExcludes = excludeRuleSet is { Count: > 0 }
            ? matchingScope.Where(d => !excludeRuleSet.Contains(d.Id)).ToList()
            : matchingScope;

        var filteredOutByProfile = 0;
        List<AnalyzerDiagnostic> matchingProfile;
        if (normalizedProfile == "architectural")
        {
            var trimmedFilter = filterPattern?.Trim();
            matchingProfile = new List<AnalyzerDiagnostic>(afterExcludes.Count);
            foreach (var d in afterExcludes)
            {
                var isExplicitlyRequested = !string.IsNullOrWhiteSpace(trimmedFilter) &&
                    d.Id.Equals(trimmedFilter, StringComparison.OrdinalIgnoreCase);
                if (!isExplicitlyRequested && IsNoisyArchitecturalDiagnostic(d))
                {
                    filteredOutByProfile++;
                    continue;
                }

                var isCurated = ArchitecturalCuratedRules.Contains(d.Id);
                var isBuiltInMicrosoftRule =
                    d.Id.StartsWith("CA", StringComparison.OrdinalIgnoreCase) ||
                    d.Id.StartsWith("IDE", StringComparison.OrdinalIgnoreCase);

                if (isExplicitlyRequested || isCurated || d.Severity == RuleSeverity.Error || !isBuiltInMicrosoftRule)
                {
                    matchingProfile.Add(d);
                }
                else
                {
                    filteredOutByProfile++;
                }
            }
        }
        else
        {
            matchingProfile = afterExcludes;
        }

        var afterSeverity = matchingProfile
            .Where(d => !minSeverity.HasValue || d.Severity >= minSeverity.Value)
            .ToList();

        var hiddenBySeverity = matchingProfile.Count - afterSeverity.Count;

        var filtered = normalizedProfile == "architectural"
            ? afterSeverity
                .OrderByDescending(d => d.Severity)
                .ThenByDescending(d => ArchitecturalCuratedRules.Contains(d.Id))
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ThenBy(d => d.Location?.FilePath, StringComparer.Ordinal)
                .ToList()
            : afterSeverity
                .OrderByDescending(d => d.Severity)
                .ThenBy(d => d.Id, StringComparer.Ordinal)
                .ThenBy(d => d.Location?.FilePath, StringComparer.Ordinal)
                .ToList();

        var analyzersLoaded = graph.AnalyzersLoadedCount;

        string? note = null;
        if (graph.Projects.Count == 0 && (graph.LoadStatus is { ProjectsExpected: 0 } || graph.ExcludedTestProjectCount > 0))
        {
            note = graph.ExcludedTestProjectCount > 0
                ? $"0 non-test projects were loaded ({graph.ExcludedTestProjectCount} test project(s) excluded). Pass includeTests: true (--include-tests) to analyze test projects."
                : "0 projects were loaded in this workspace (nothing to analyze).";
        }
        else if (analyzersLoaded == 0)
        {
            note = "No Roslyn analyzer references were found in project metadata. Enable <AnalysisLevel>latest-recommended</AnalysisLevel> or reference Microsoft.CodeAnalysis.NetAnalyzers / Roslynator in the project to get diagnostics.";
        }
        else if (!string.IsNullOrWhiteSpace(filterPattern) && matchingScope.Count == 0 && inScopeBeforeFilter.Count > 0)
        {
            note = $"0 diagnostics matched filter '{filterPattern}' (out of {inScopeBeforeFilter.Count} in scope; filter matches rule ID, project name, file path, or owning type/namespace).";
        }
        else if (filtered.Count == 0 && matchingProfile.Count == 0 && filteredOutByProfile > 0)
        {
            note = $"0 diagnostics matched profile='architectural' ({filteredOutByProfile} noisy or non-architectural diagnostic(s) filtered out). Pass profile='all' to inspect all diagnostics.";
        }
        else if (hiddenBySeverity > 0 && minSeverity.HasValue)
        {
            note = elevated
                ? $"{hiddenBySeverity} lower-severity diagnostic(s) hidden by minSeverity={minSeverity.Value.ToString().ToLowerInvariant()}. Lower --min-severity info (MCP: minSeverity='info') to include them."
                : $"{hiddenBySeverity} lower-severity diagnostic(s) hidden by minSeverity={minSeverity.Value.ToString().ToLowerInvariant()}. Pass --min-severity info (MCP: minSeverity='info') to include them, or --elevate-warnings (MCP: elevateToWarning: true) to also evaluate Info/suppressed rules.";
        }
        else if (filtered.Count == 0 && analyzersLoaded is > 0)
        {
            note = elevated
                ? "0 diagnostics matched the requested categories/severity (with warning elevation already enabled)."
                : "0 enabled diagnostics matched the requested categories/severity. Some loaded analyzer rules are Info/Hidden or suppressed by default; pass --elevate-warnings (MCP: elevateToWarning: true) to evaluate them.";
        }

        var ruleSummary = filtered
            .GroupBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var first = g.First();
                var maxSev = g.Max(d => d.Severity);
                var title = g.Select(d => d.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? first.Id;
                var category = g.Select(d => d.Category).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)) ?? string.Empty;
                var projectCount = g.Select(d => d.ProjectName)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                var samples = g.Select(d => d.Location)
                    .Where(l => l is not null && !string.IsNullOrWhiteSpace(l.FilePath))
                    .Distinct()
                    .Take(3)
                    .Select(l => l!)
                    .ToList();
                return new AnalyzerRuleSummary(
                    Id: first.Id,
                    Title: title,
                    Category: category,
                    Severity: maxSev,
                    Count: g.Count(),
                    ProjectCount: projectCount,
                    SampleLocations: samples);
            })
            .OrderByDescending(s => s.Severity)
            .ThenByDescending(s => s.Count)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();

        var byCategory = filtered
            .GroupBy(d => string.IsNullOrWhiteSpace(d.Category) ? "(uncategorized)" : d.Category, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.First().Category is { Length: > 0 } c ? c : "(uncategorized)",
                g => g.Count(),
                StringComparer.OrdinalIgnoreCase);

        var byProject = filtered
            .GroupBy(d => string.IsNullOrWhiteSpace(d.ProjectName) ? "(unspecified)" : d.ProjectName, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.First().ProjectName is { Length: > 0 } p ? p : "(unspecified)",
                g => g.Count(),
                StringComparer.OrdinalIgnoreCase);

        var clamped = Math.Max(1, maxItems);
        List<AnalyzerDiagnostic> returnedDiagnostics;
        if (maxPerRule is > 0)
        {
            var cap = maxPerRule.Value;
            var perRuleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            returnedDiagnostics = new List<AnalyzerDiagnostic>(Math.Min(filtered.Count, clamped));
            foreach (var d in filtered)
            {
                var seen = perRuleCounts.GetValueOrDefault(d.Id, 0);
                if (seen >= cap) continue;
                perRuleCounts[d.Id] = seen + 1;
                returnedDiagnostics.Add(d);
                if (returnedDiagnostics.Count >= clamped) break;
            }
        }
        else
        {
            returnedDiagnostics = filtered.Take(clamped).ToList();
        }

        var requestedAll = categories is { Count: > 0 } &&
            categories.Any(c => c.Equals("all", StringComparison.OrdinalIgnoreCase) || c == "*");
        List<string> distinctCats;
        if (filter is not null)
        {
            // Keep requested categories consistent whether 0 or >0 diagnostics matched
            distinctCats = filter
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        else if (!requestedAll)
        {
            // When categories is omitted, RoslynAnalyzerRunner runs the default category set.
            distinctCats = ["Design", "Maintainability", "Performance"];
        }
        else
        {
            distinctCats = graph.AvailableAnalyzerCategories is { Count: > 0 } avail
                ? avail.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList()
                : filtered.Select(d => d.Category).Where(c => !string.IsNullOrWhiteSpace(c))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList();
        }

        return new AnalyzerDiagnosticsReport(
            TotalDiagnostics: filtered.Count,
            ErrorCount: filtered.Count(d => d.Severity == RuleSeverity.Error),
            WarningCount: filtered.Count(d => d.Severity == RuleSeverity.Warning),
            InfoCount: filtered.Count(d => d.Severity == RuleSeverity.Info),
            Truncated: filtered.Count > returnedDiagnostics.Count,
            Categories: distinctCats,
            Diagnostics: returnedDiagnostics,
            HiddenBySeverityCount: hiddenBySeverity > 0 ? hiddenBySeverity : null,
            AnalyzersLoaded: analyzersLoaded,
            Note: note,
            RuleSummary: ruleSummary,
            ByCategory: byCategory,
            ByProject: byProject,
            Profile: normalizedProfile);
    }

    public SymbolInspectionReport? InspectSymbol(
        CodeGraph graph,
        string symbolQuery,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null)
    {
        var target = ResolveNode(graph, symbolQuery);
        if (target is null)
        {
            return null;
        }

        var metrics = target.Kind == NodeKind.Method
            ? _metricsEngine.CalculateMethodMetrics(graph, extraMetricCalculators).GetValueOrDefault(target.Id)
            : _metricsEngine.CalculateTypeMetrics(graph, extraMetricCalculators).GetValueOrDefault(target.Id);

        var outgoing = graph.GetOutgoing(target.Id)
            .Where(e => e.Kind != DependencyKind.ProjectReference && graph.FindNode(e.ToId)?.Kind == target.Kind)
            .GroupBy(e => e.ToId, StringComparer.Ordinal)
            .Select(g => new SymbolDependencyDto(
                g.Key,
                g.Select(e => e.Kind.ToString()).Distinct().OrderBy(x => x).ToList(),
                g.Sum(e => e.Weight),
                g.FirstOrDefault(e => e.Location is not null)?.Location))
            .OrderBy(d => d.TargetId, StringComparer.Ordinal)
            .ToList();

        var incoming = graph.GetIncoming(target.Id)
            .Where(e => e.Kind != DependencyKind.ProjectReference && graph.FindNode(e.FromId)?.Kind == target.Kind)
            .GroupBy(e => e.FromId, StringComparer.Ordinal)
            .Select(g => new SymbolDependencyDto(
                g.Key,
                g.Select(e => e.Kind.ToString()).Distinct().OrderBy(x => x).ToList(),
                g.Sum(e => e.Weight),
                g.FirstOrDefault(e => e.Location is not null)?.Location))
            .OrderBy(d => d.TargetId, StringComparer.Ordinal)
            .ToList();

        return new SymbolInspectionReport(target, metrics, outgoing, incoming);
    }

    public ImpactAnalysisResult? AnalyzeImpact(
        CodeGraph graph,
        string symbolQuery,
        int maxDepth = 4,
        int maxItems = 50,
        bool excludeRegistrations = true,
        bool includeTests = false,
        bool strict = false)
    {
        var target = ResolveNode(graph, symbolQuery);
        return target is null
            ? null
            : ImpactAnalyzer.Analyze(graph, target, maxDepth, maxItems, excludeRegistrations, includeTests, strict);
    }

    public SnapshotDiffResult DiffSnapshots(
        ArchitectureSnapshot baseline,
        ArchitectureSnapshot current,
        IEnumerable<IArchitectureRule>? rules = null,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        IEnumerable<IEntryPointDetector>? extraEntryPointDetectors = null,
        bool excludeDegradedProjects = true,
        string? rootNamespace = null,
        string? baselineSource = null,
        bool includeDeadCodeDelta = true)
    {
        var baseTypeNodes = baseline.Graph.GetNodes(NodeKind.Type).ToList();
        var currTypeNodes = current.Graph.GetNodes(NodeKind.Type).ToList();
        var baseTypes = baseTypeNodes.Count;
        var currTypes = currTypeNodes.Count;

        var totalComplexityDelta = currTypeNodes.Sum(t => t.CyclomaticComplexity) - baseTypeNodes.Sum(t => t.CyclomaticComplexity);
        int? totalCognitiveDelta = (baseline.Graph.LoadStatus?.Approximate == true || current.Graph.LoadStatus?.Approximate == true)
            ? null
            : currTypeNodes.Sum(t => t.CognitiveComplexity) - baseTypeNodes.Sum(t => t.CognitiveComplexity);

        var ruleList = rules?.ToList() ?? [];
        var cycleScopes = ruleList.OfType<NoCyclesRule>().Select(r => r.Scope).Distinct().Order().ToList();

        var extraCalcs = extraMetricCalculators?.ToList();
        var extraDetectors = extraEntryPointDetectors?.ToList();
        var emptyBaseline = baseline.Graph.Nodes.Count == 0 && current.Graph.Nodes.Count > 0;
        var baseReport = ruleList.Count > 0
            ? CheckRules(baseline.Graph, ruleList, int.MaxValue, includeAnalyzerDiagnostics: false, extraMetricCalculators: extraCalcs, extraEntryPointDetectors: extraDetectors, excludeDegradedProjects: excludeDegradedProjects, rootNamespace: emptyBaseline ? null : rootNamespace)
            : null;
        var currReport = ruleList.Count > 0
            ? CheckRules(current.Graph, ruleList, int.MaxValue, includeAnalyzerDiagnostics: false, extraMetricCalculators: extraCalcs, extraEntryPointDetectors: extraDetectors, excludeDegradedProjects: excludeDegradedProjects, rootNamespace: rootNamespace)
            : null;
        IReadOnlyList<RuleViolation> baseViolations = baseReport?.Violations ?? [];
        IReadOnlyList<RuleViolation> currViolations = currReport?.Violations ?? [];

        // When excluding degraded projects, apply the union of degraded projects from BOTH snapshots symmetrically
        // so repairing a previously degraded baseline project never reports pre-existing violations as "new".
        if (excludeDegradedProjects)
        {
            var unionDegraded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (baseline.Graph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } bDeg })
                unionDegraded.UnionWith(bDeg);
            if (current.Graph.LoadStatus is { Degraded: true, DegradedProjects: { Count: > 0 } cDeg })
                unionDegraded.UnionWith(cDeg);

            if (unionDegraded.Count > 0)
            {
                baseViolations = baseViolations
                    .Where(v =>
                    {
                        var projs = ResolveViolationProjects(baseline.Graph, v);
                        return projs.Count == 0 || !projs.All(unionDegraded.Contains);
                    })
                    .ToList();
                currViolations = currViolations
                    .Where(v =>
                    {
                        var projs = ResolveViolationProjects(current.Graph, v);
                        return projs.Count == 0 || !projs.All(unionDegraded.Contains);
                    })
                    .ToList();
            }
        }

        var baseCycles = FindDiffCycles(baseline.Graph, baseViolations, cycleScopes);
        var currCycles = FindDiffCycles(current.Graph, currViolations, cycleScopes);
        var baseCycleKeys = baseCycles.Select(CycleDetector.GetCycleKey).ToHashSet(StringComparer.Ordinal);
        var currCycleKeys = currCycles.Select(CycleDetector.GetCycleKey).ToHashSet(StringComparer.Ordinal);
        var currCycleNodeSets = currCycles
            .Select(c => (c.Scope, Nodes: c.Nodes.ToHashSet(StringComparer.Ordinal)))
            .ToList();
        var addedCycles = currCycles.Where(c => !baseCycleKeys.Contains(CycleDetector.GetCycleKey(c))).ToList();
        // A baseline SCC that is a subset of a current SCC grew and is still present.
        var resolvedCycles = baseCycles
            .Where(c => !currCycleKeys.Contains(CycleDetector.GetCycleKey(c)) &&
                        !currCycleNodeSets.Any(curr => curr.Scope == c.Scope && c.Nodes.All(curr.Nodes.Contains)))
            .ToList();

        static string ViolationKey(RuleViolation v)
        {
            if (v.Details is not null && v.Details.TryGetValue("cycleKey", out var cycleKey) && !string.IsNullOrEmpty(cycleKey))
            {
                return $"{v.RuleId}|{cycleKey}";
            }

            if (v.Details is not null && v.Details.TryGetValue("dependencyTypeId", out var depTypeId) && !string.IsNullOrEmpty(depTypeId))
            {
                return $"{v.RuleId}|{v.NodeId}|{depTypeId}|{v.TargetNodeId}";
            }

            if (!string.IsNullOrEmpty(v.NodeId) && !string.IsNullOrEmpty(v.TargetNodeId))
            {
                return $"{v.RuleId}|{v.NodeId}|{v.TargetNodeId}";
            }

            if (!string.IsNullOrEmpty(v.NodeId) &&
                (v.Message.StartsWith("Metric '", StringComparison.Ordinal) ||
                 v.Message.StartsWith("God class candidate '", StringComparison.Ordinal) ||
                 v.Message.StartsWith("Potentially dead ", StringComparison.Ordinal)))
            {
                return $"{v.RuleId}|{v.NodeId}";
            }

            return $"{v.RuleId}|{v.NodeId}|{v.TargetNodeId}|{v.Message}";
        }
        static bool IsConfigErrorViolation(RuleViolation v) =>
            v.Details is not null && v.Details.TryGetValue("configError", out var ce) && ce == "true";

        var baseVKeys = baseViolations.Select(ViolationKey).ToHashSet(StringComparer.Ordinal);
        var currVKeys = currViolations.Select(ViolationKey).ToHashSet(StringComparer.Ordinal);

        var newViolations = currViolations.Where(v => !baseVKeys.Contains(ViolationKey(v))).ToList();
        var resolvedViolations = baseViolations.Where(v => !IsConfigErrorViolation(v) && !currVKeys.Contains(ViolationKey(v))).ToList();

        var diffNotes = new List<string>();
        bool? baselineRulesDiffer = null;
        if (baseline.RuleConfigurationFingerprint is { } baselineFingerprint &&
            current.RuleConfigurationFingerprint is { } currentFingerprint)
        {
            baselineRulesDiffer = !string.Equals(baselineFingerprint, currentFingerprint, StringComparison.Ordinal);
        }
        if (baselineRulesDiffer == true)
        {
            diffNotes.Add("Rule configuration changed since the baseline. Both graphs were evaluated with the current rules.");
        }
        else if (baselineRulesDiffer is null && ruleList.Count > 0)
        {
            diffNotes.Add("Baseline rule configuration is unavailable. Both graphs were evaluated with the current rules.");
        }
        if (emptyBaseline)
        {
            diffNotes.Add("Warning: baseline graph contains 0 nodes; diff deltas compare against an empty baseline.");
        }
        var incompatibleMethodBaseline = baseline.Graph.MethodsIncluded != current.Graph.MethodsIncluded &&
            (ruleList.OfType<NoCyclesRule>().Any(r => r.Scope == NodeKind.Method) ||
             ruleList.OfType<NoDeadCodeRule>().Any(r => r.Scope == NodeKind.Method) ||
             ruleList.OfType<MaxMetricRule>().Any(r => r.Scope == NodeKind.Method));
        if (incompatibleMethodBaseline)
        {
            diffNotes.Add(
                $"Baseline was captured with includeMethods={baseline.Graph.MethodsIncluded.ToString().ToLowerInvariant()}, which is incompatible with active method-scoped rules (current includeMethods={current.Graph.MethodsIncluded.ToString().ToLowerInvariant()}). Re-create the baseline with '--include-methods' (MCP: includeMethods: true).");
        }
        if (!string.IsNullOrWhiteSpace(currReport?.Note))
        {
            diffNotes.Add(currReport.Note);
        }
        var configErrorMessages = currViolations
            .Where(v => v.Details is not null && v.Details.TryGetValue("configError", out var ce) && ce == "true")
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (configErrorMessages.Count > 0)
        {
            diffNotes.Add($"Configuration/evaluation error: {string.Join(" | ", configErrorMessages)}");
        }

        int? deadCodeCountDelta = null;
        if (includeDeadCodeDelta && !emptyBaseline)
        {
            var baseDead = AnalyzeDeadCode(baseline.Graph, NodeKind.Type, maxItems: 1, extraDetectors: extraDetectors, profile: "auto").UnreferencedCount;
            var currDead = AnalyzeDeadCode(current.Graph, NodeKind.Type, maxItems: 1, extraDetectors: extraDetectors, profile: "auto").UnreferencedCount;
            deadCodeCountDelta = currDead - baseDead;
        }

        return new SnapshotDiffResult(
            BaselineSnapshotId: baseline.SnapshotId,
            CurrentSnapshotId: current.SnapshotId,
            TypeCountDelta: currTypes - baseTypes,
            EdgeCountDelta: current.Graph.Edges.Count - baseline.Graph.Edges.Count,
            CycleCountDelta: currCycles.Count - baseCycles.Count,
            ViolationCountDelta: currViolations.Count - baseViolations.Count,
            AddedCycles: addedCycles,
            ResolvedCycles: resolvedCycles,
            NewViolations: newViolations,
            ResolvedViolations: resolvedViolations,
            VacuousConfiguration: currReport?.VacuousConfiguration ?? false,
            Note: diffNotes.Count > 0 ? string.Join(" ", diffNotes) : null,
            BaselineViolationCount: baseViolations.Count,
            CurrentViolationCount: currViolations.Count,
            ConfigurationError: incompatibleMethodBaseline || (baseReport?.ConfigurationError ?? false) || (currReport?.ConfigurationError ?? false),
            BaselineRulesDiffer: baselineRulesDiffer,
            TotalComplexityDelta: totalComplexityDelta,
            TotalCognitiveDelta: totalCognitiveDelta,
            DeadCodeCountDelta: deadCodeCountDelta,
            BaselineSource: baselineSource);
    }

    private static IReadOnlyList<CycleInfo> FindDiffCycles(
        CodeGraph graph,
        IReadOnlyList<RuleViolation> violations,
        IReadOnlyList<NodeKind> configuredScopes)
    {
        if (configuredScopes.Count == 0)
        {
            var cycles = CycleDetector.FindCycles(graph, NodeKind.Namespace);
            if (cycles.Count == 0) return [];
            var nsAdj = graph.BuildAdjacency(NodeKind.Namespace);
            return cycles
                .Where(c => !CycleDetector.IsMigrationNamespaceCycle(c.Nodes, nsAdj) &&
                            !CycleDetector.IsParentChildNamespaceCycle(c.Nodes, nsAdj))
                .ToList();
        }

        var reportedKeys = violations
            .Select(v => v.Details?.GetValueOrDefault("cycleKey"))
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        return configuredScopes
            .Where(scope => reportedKeys.Any(key => key.StartsWith($"{scope}:", StringComparison.Ordinal)))
            .SelectMany(scope => CycleDetector.FindCycles(graph, scope))
            .Where(c => reportedKeys.Contains(CycleDetector.GetCycleKey(c)))
            .ToList();
    }

    public static (CodeNode? Match, IReadOnlyList<CodeNode> AmbiguousCandidates) ResolveNodeWithAmbiguity(CodeGraph graph, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return (null, []);
        }

        var (typeMatch, ambiguousTypes) = ResolveTypeNodeWithAmbiguity(graph, query);
        if (typeMatch is not null || ambiguousTypes.Count > 1)
        {
            return (typeMatch, ambiguousTypes);
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Method })
        {
            return (exact, []);
        }

        var methods = graph.GetNodes(NodeKind.Method).ToList();
        var byFull = methods.Where(m => m.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byFull.Count == 1) return (byFull[0], []);
        if (byFull.Count > 1) return (null, byFull.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byFullNoParams = methods.Where(m => m.FullName.StartsWith(query + "(", StringComparison.OrdinalIgnoreCase)).ToList();
        if (byFullNoParams.Count == 1) return (byFullNoParams[0], []);
        if (byFullNoParams.Count > 1) return (null, byFullNoParams.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byName = methods.Where(m => m.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return (byName[0], []);
        if (byName.Count > 1) return (null, byName.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var bySuffix = methods.Where(m => m.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) ||
                                          MethodHeader(m.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (bySuffix.Count == 1) return (bySuffix[0], []);
        if (bySuffix.Count > 1) return (null, bySuffix.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        // Match generic type/method names when caller omits type parameters (e.g. "Imp.Box.Unwrap" -> "Imp.Box<T>.Unwrap()")
        var byStrippedHeader = methods.Where(m =>
            StripGenericParameters(MethodHeader(m.FullName)).Equals(query, StringComparison.OrdinalIgnoreCase) ||
            StripGenericParameters(MethodHeader(m.FullName)).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedHeader.Count == 1) return (byStrippedHeader[0], []);
        if (byStrippedHeader.Count > 1) return (null, byStrippedHeader.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        var byContains = methods.Where(m => MethodHeader(m.FullName).Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byContains.Count == 1) return (byContains[0], []);
        if (byContains.Count > 1) return (null, byContains.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList());

        return (null, []);
    }

    public static (CodeNode? Match, IReadOnlyList<CodeNode> AmbiguousCandidates) ResolveTypeNodeWithAmbiguity(CodeGraph graph, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return (null, []);
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Type })
        {
            return (exact, []);
        }

        var types = graph.GetNodes(NodeKind.Type).ToList();
        var byFull = types.Where(t => t.FullName.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byFull.Count == 1) return (byFull[0], []);
        if (byFull.Count > 1) return (null, byFull.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byShort = types.Where(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byShort.Count == 1) return (byShort[0], []);
        if (byShort.Count > 1) return (null, byShort.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var bySuffix = types.Where(t => t.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (bySuffix.Count == 1) return (bySuffix[0], []);
        if (bySuffix.Count > 1) return (null, bySuffix.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        // Match generic types when the caller omits type parameters (e.g. "Imp.Box" -> "Imp.Box<T>").
        var byStrippedFull = types.Where(t => StripGenericParameters(t.FullName).Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedFull.Count == 1) return (byStrippedFull[0], []);
        if (byStrippedFull.Count > 1) return (null, byStrippedFull.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byStrippedShort = types.Where(t => StripGenericParameters(t.Name).Equals(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedShort.Count == 1) return (byStrippedShort[0], []);
        if (byStrippedShort.Count > 1) return (null, byStrippedShort.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        var byStrippedSuffix = types.Where(t => StripGenericParameters(t.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byStrippedSuffix.Count == 1) return (byStrippedSuffix[0], []);
        if (byStrippedSuffix.Count > 1) return (null, byStrippedSuffix.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList());

        return (null, []);
    }

    public static CodeNode? ResolveNode(CodeGraph graph, string query)
    {
        var typeMatch = ResolveTypeNode(graph, query);
        if (typeMatch is not null)
        {
            return typeMatch;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Method })
        {
            return exact;
        }

        var methods = graph.GetNodes(NodeKind.Method).ToList();
        return methods.FirstOrDefault(m => m.FullName.Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => m.FullName.StartsWith(query + "(", StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => m.Name.Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => m.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) ||
                                           MethodHeader(m.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => StripGenericParameters(MethodHeader(m.FullName)).Equals(query, StringComparison.OrdinalIgnoreCase) ||
                                           StripGenericParameters(MethodHeader(m.FullName)).EndsWith("." + query, StringComparison.OrdinalIgnoreCase))
            ?? methods.FirstOrDefault(m => MethodHeader(m.FullName).Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    public static CodeNode? ResolveTypeNode(CodeGraph graph, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        // 1. Exact ID match
        var exact = graph.FindNode(query);
        if (exact is { Kind: NodeKind.Type })
        {
            return exact;
        }

        var types = graph.GetNodes(NodeKind.Type).ToList();

        // 2. Case-insensitive full name match
        var byFullName = types.FirstOrDefault(t => t.FullName.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (byFullName is not null)
        {
            return byFullName;
        }

        // 3. Exact short class name match
        var byShortName = types.FirstOrDefault(t => t.Name.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (byShortName is not null)
        {
            return byShortName;
        }

        // 4. Suffix match (e.g. "Analysis.CycleDetector")
        var bySuffix = types.FirstOrDefault(t =>
            t.FullName.EndsWith("." + query, StringComparison.OrdinalIgnoreCase));
        if (bySuffix is not null)
        {
            return bySuffix;
        }

        // 5. Generic-stripped full/short/suffix match (e.g. "Imp.Box" -> "Imp.Box<T>")
        return types.FirstOrDefault(t => StripGenericParameters(t.FullName).Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => StripGenericParameters(t.Name).Equals(query, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => StripGenericParameters(t.FullName).EndsWith("." + query, StringComparison.OrdinalIgnoreCase));
    }

    private static string MethodHeader(string fullMethodName)
    {
        var openParen = fullMethodName.IndexOf('(');
        return openParen > 0 ? fullMethodName[..openParen] : fullMethodName;
    }

    private static string StripGenericParameters(string name)
    {
        if (!name.Contains('<'))
        {
            return name;
        }

        var sb = new System.Text.StringBuilder(name.Length);
        var depth = 0;
        foreach (var ch in name)
        {
            if (ch == '<') { depth++; continue; }
            if (ch == '>') { if (depth > 0) depth--; continue; }
            if (depth == 0) sb.Append(ch);
        }
        return sb.ToString();
    }
}

public sealed record NamespaceSummary(string Namespace, int TypeCount, int TotalLines);

public sealed record SolutionOverviewReport(
    string SnapshotId,
    string TargetPath,
    DateTimeOffset CapturedAt,
    int ProjectCount,
    int NamespaceCount,
    int TypeCount,
    int DependencyEdgeCount,
    int ProjectCycleCount,
    int NamespaceCycleCount,
    IReadOnlyList<ProjectInfo> Projects,
    IReadOnlyList<NamespaceSummary> TopNamespaces,
    IReadOnlyList<ExtractionDiagnostic> Diagnostics,
    int? MethodCount = null,
    bool MethodsIncluded = false,
    bool TopNamespacesTruncated = false,
    GraphLoadStatus? LoadStatus = null,
    int? NamespaceCycleCountRaw = null,
    IReadOnlyDictionary<string, int>? SuppressedNamespaceCycles = null);

public sealed record DependencyGraphEdgeDto(string From, string To);

public sealed record DependencyGraphReport(
    NodeKind Scope,
    int TotalNodesInScope,
    int ReturnedNodeCount,
    bool Truncated,
    IReadOnlyList<CycleInfo> Cycles,
    IReadOnlyList<string> Nodes,
    IReadOnlyList<DependencyGraphEdgeDto> Edges,
    int? TotalEdgeCount = null,
    int? ReturnedEdgeCount = null,
    bool? EdgesTruncated = null,
    int? TotalCycleCount = null,
    IReadOnlyDictionary<string, int>? SuppressedCycles = null,
    int? TotalNodesBeforeFilter = null,
    string? Note = null);

public sealed record HotspotsReport(
    NodeKind Scope,
    string SortBy,
    int TotalEvaluated,
    IReadOnlyList<NodeMetrics> Items,
    string? Note = null,
    int? MatchedCount = null);

public sealed record EvaluatedRuleSummary(
    string Id,
    string Name,
    RuleSeverity Severity,
    int ViolationCount);

public sealed record RuleCheckReport(
    int RulesEvaluated,
    int TotalViolations,
    int ErrorCount,
    int WarningCount,
    int InfoCount,
    bool Truncated,
    IReadOnlyList<RuleViolation> Violations,
    IReadOnlyList<string>? SkippedDegradedProjects = null,
    IReadOnlyDictionary<string, int>? SuppressedCycles = null,
    IReadOnlyList<EvaluatedRuleSummary>? EvaluatedRules = null,
    string? Note = null,
    bool VacuousConfiguration = false,
    IReadOnlyList<DeadCodeAcknowledgement>? AcknowledgedDeadCode = null,
    bool ConfigurationError = false,
    IReadOnlyList<AcknowledgedRuleViolation>? AcknowledgedViolations = null)
{
    public int AcknowledgedViolationCount => AcknowledgedViolations?.Count ?? 0;
}

public sealed record SymbolDependencyDto(
    string TargetId,
    IReadOnlyList<string> Kinds,
    int Weight,
    SourceLocation? Location);

public sealed record SymbolInspectionReport(
    CodeNode Node,
    NodeMetrics? Metrics,
    IReadOnlyList<SymbolDependencyDto> OutgoingDependencies,
    IReadOnlyList<SymbolDependencyDto> IncomingDependents);

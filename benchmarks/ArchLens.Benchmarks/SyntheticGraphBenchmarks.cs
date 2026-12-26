using ArchLens.Analysis;
using ArchLens.Model;
using BenchmarkDotNet.Attributes;

namespace ArchLens.Benchmarks;

[MemoryDiagnoser]
public class SyntheticGraphBenchmarks
{
    [Params(60)]
    public int ProjectCount { get; set; }

    [Params(20)]
    public int TypesPerProject { get; set; }

    private CodeGraph _baselineGraph = null!;
    private CodeGraph _currentGraph = null!;
    private ArchitectureSnapshot _baselineSnapshot = null!;
    private ArchitectureSnapshot _currentSnapshot = null!;
    private MetricsEngine _metrics = null!;
    private ArchitectureAnalyzerService _analyzer = null!;
    private IReadOnlyList<IArchitectureRule> _rules = null!;

    [GlobalSetup]
    public void Setup()
    {
        _baselineGraph = BuildSyntheticGraph(ProjectCount, TypesPerProject, applyMutations: false);
        _currentGraph = BuildSyntheticGraph(ProjectCount, TypesPerProject, applyMutations: true);
        _baselineSnapshot = new ArchitectureSnapshot("bench-base", "/synthetic/repo", DateTimeOffset.UtcNow, _baselineGraph);
        _currentSnapshot = new ArchitectureSnapshot("bench-curr", "/synthetic/repo", DateTimeOffset.UtcNow, _currentGraph);
        _metrics = new MetricsEngine();
        _analyzer = new ArchitectureAnalyzerService(_metrics);
        _rules =
        [
            new NoCyclesRule("ARCH-CYC-NS", "No namespace cycles", "Keep namespaces acyclic.", RuleSeverity.Error, NodeKind.Namespace),
            new MaxMetricRule("ARCH-CC", "Cyclomatic complexity", "Cap type complexity.", RuleSeverity.Warning, "cyclomatic_complexity", 25, scope: NodeKind.Type)
        ];
    }

    [Benchmark]
    public IReadOnlyDictionary<string, NodeMetrics> CalculateTypeMetrics() =>
        _metrics.CalculateTypeMetrics(_baselineGraph);

    [Benchmark]
    public IReadOnlyList<CycleInfo> FindNamespaceCycles() =>
        CycleDetector.FindCycles(_baselineGraph, NodeKind.Namespace);

    [Benchmark]
    public IReadOnlyList<CycleInfo> FindTypeCycles() =>
        CycleDetector.FindCycles(_baselineGraph, NodeKind.Type);

    [Benchmark]
    public DeadCodeReport AnalyzeDeadCode() =>
        _analyzer.AnalyzeDeadCode(_baselineGraph, NodeKind.Type, maxItems: 50);

    [Benchmark]
    public RuleCheckReport CheckRules() =>
        _analyzer.CheckRules(_baselineGraph, _rules, maxViolations: 100);

    [Benchmark]
    public IReadOnlyList<PublicApiBreakingChange> PublicApiBreakingDiff() =>
        PublicApiDiffAnalyzer.Diff(_baselineGraph, _currentGraph);

    [Benchmark]
    public SnapshotDiffResult DiffSnapshots() =>
        _analyzer.DiffSnapshots(_baselineSnapshot, _currentSnapshot, _rules, includeDeadCodeDelta: true);

    private static CodeGraph BuildSyntheticGraph(int projectCount, int typesPerProject, bool applyMutations)
    {
        var nodes = new List<CodeNode>(projectCount * typesPerProject * 3);
        var edges = new List<DependencyEdge>(projectCount * typesPerProject * 3);
        var projects = new List<ProjectInfo>(projectCount);

        for (var p = 0; p < projectCount; p++)
        {
            var projectName = $"App.Module{p:D2}";
            var ns = $"{projectName}.Services";
            var projectRefs = p > 0 ? new[] { $"App.Module{p - 1:D2}" } : Array.Empty<string>();
            projects.Add(new ProjectInfo(projectName, $"/synthetic/{projectName}/{projectName}.csproj", "net11.0", projectRefs, [], typesPerProject, typesPerProject));

            for (var t = 0; t < typesPerProject; t++)
            {
                var typeId = $"{ns}.Service{t:D2}";
                var isMutated = applyMutations && p % 15 == 0 && t == 0;
                if (isMutated && p == 0)
                {
                    continue;
                }

                nodes.Add(new CodeNode(typeId, $"Service{t:D2}", typeId, NodeKind.Type, projectName)
                {
                    Namespace = ns,
                    TypeKind = TypeKind.Class,
                    Accessibility = isMutated ? AccessibilityKind.Internal : AccessibilityKind.Public,
                    LineCount = 40 + (t % 10) * 15,
                    CyclomaticComplexity = 4 + (t % 8) * 3,
                    CognitiveComplexity = 3 + (t % 7) * 2,
                    Lcom4 = 1 + (t % 3)
                });

                var methodId = $"{typeId}.Execute(int)";
                var returnType = isMutated ? "long" : "int";
                nodes.Add(new CodeNode(methodId, "Execute", methodId, NodeKind.Method, projectName)
                {
                    Namespace = ns,
                    Accessibility = AccessibilityKind.Public,
                    ContainingTypeId = typeId,
                    LineCount = 20,
                    CyclomaticComplexity = 3 + (t % 5),
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [MetadataKeys.ContainingType] = typeId,
                        [MetadataKeys.MethodKind] = "Ordinary",
                        [MetadataKeys.ReturnType] = returnType
                    }
                });

                var nextType = (t + 1) % typesPerProject;
                var targetId = $"{ns}.Service{nextType:D2}";
                edges.Add(new DependencyEdge(typeId, targetId, DependencyKind.MethodCall));

                if (p > 0 && t % 4 == 0)
                {
                    var prevNs = $"App.Module{p - 1:D2}.Services";
                    edges.Add(new DependencyEdge(typeId, $"{prevNs}.Service{t:D2}", DependencyKind.Parameter));
                }
            }
        }

        return new CodeGraph("/synthetic/repo", nodes, edges, new CodeGraphOptions
        {
            Projects = projects,
            MethodsIncluded = true
        });
    }
}

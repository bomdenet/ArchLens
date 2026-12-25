using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using Xunit;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Tests;

public sealed class AnalyzersAndLibraryPolicyTests
{
    private static CodeNode MakeType(
        string id,
        string ns,
        string project,
        ModelTypeKind typeKind = ModelTypeKind.Class,
        AccessibilityKind accessibility = AccessibilityKind.Public,
        bool isStatic = false,
        int lineCount = 40,
        int cc = 5,
        int cog = 5,
        int lcom4 = 1,
        Dictionary<string, string>? metadata = null)
    {
        var sep = id.LastIndexOf('.');
        var name = sep >= 0 ? id[(sep + 1)..] : id;
        var meta = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        meta.TryAdd("maxMethodComplexity", cc.ToString());
        meta.TryAdd("maxMethodCognitiveComplexity", cog.ToString());

        return new CodeNode(
            id,
            name,
            id,
            NodeKind.Type,
            project)
        {
            Namespace = ns,
            TypeKind = typeKind,
            Accessibility = accessibility,
            IsStatic = isStatic,
            Location = new SourceLocation($"{project}/{name}.cs", 10, 1),
            LineCount = lineCount,
            CyclomaticComplexity = cc,
            Metadata = meta,
            CognitiveComplexity = cog,
            Lcom4 = lcom4
        };
    }

    private static CodeNode MakeMethod(
        string containingTypeId,
        string name,
        string project,
        string? ns = null,
        string? signatureSuffix = null,
        AccessibilityKind accessibility = AccessibilityKind.Public,
        bool isStatic = false,
        Dictionary<string, string>? metadata = null)
    {
        var suffix = signatureSuffix ?? $"{name}()";
        var id = $"{containingTypeId}.{suffix}";
        return new CodeNode(
            id,
            name,
            id,
            NodeKind.Method,
            project)
        {
            Namespace = ns,
            Accessibility = accessibility,
            IsStatic = isStatic,
            LineCount = 5,
            CyclomaticComplexity = 1,
            Metadata = metadata,
            ContainingTypeId = containingTypeId
        };
    }

    private static CodeNode MakeProjectNode(
        string name,
        string filePath,
        string outputKind = "DynamicallyLinkedLibrary",
        bool isReusableLibrary = false,
        bool isPackAsTool = false,
        string idPrefix = "project:")
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["outputKind"] = outputKind
        };
        if (isReusableLibrary) meta["isReusableLibrary"] = "true";
        if (isPackAsTool) meta["isPackAsTool"] = "true";

        return new CodeNode(
            $"{idPrefix}{name}",
            name,
            name,
            NodeKind.Project,
            name)
        {
            Location = new SourceLocation(filePath, 1, 1),
            Metadata = meta
        };
    }

    [Fact]
    public void Analyzers_HiddenBySeverityCount_RespectsArchitecturalProfileAndExcludeRules()
    {
        var diagnostics = new List<AnalyzerDiagnostic>
        {
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream", new SourceLocation("A.cs", 10), "App"),
            new("CA1502", "Avoid excessive complexity", "Maintainability", RuleSeverity.Info, "Reduce complexity", new SourceLocation("A.cs", 20), "App"),
            new("CA5394", "Do not use insecure randomness", "Security", RuleSeverity.Info, "Use RandomNumberGenerator", new SourceLocation("B.cs", 30), "App"),
            new("CA1001", "Types that own disposable fields", "Design", RuleSeverity.Info, "Implement IDisposable", new SourceLocation("C.cs", 40), "App"),
            new("CA1848", "Use LoggerMessage delegates", "Performance", RuleSeverity.Info, "Use LoggerMessage", new SourceLocation("D.cs", 50), "App"),
            new("CA1822", "Mark members as static", "Performance", RuleSeverity.Info, "Mark static", new SourceLocation("E.cs", 60), "App"),
            new("IDE0051", "Remove unused private members", "Style", RuleSeverity.Info, "Unused member", new SourceLocation("F.cs", 70), "App")
        };

        var graph = new CodeGraph(
            "/repo",
            [],
            [],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = diagnostics,
                AnalyzersLoadedCount = 5
            }
        );
        var analyzer = new ArchitectureAnalyzerService();

        // Architectural profile with Warning threshold: only the 3 curated Info diagnostics are hidden (not the 3 noisy Info ones)
        var archWarn = analyzer.GetAnalyzerDiagnostics(
            graph, categories: ["all"], minSeverity: RuleSeverity.Warning, profile: "architectural");
        Assert.Equal(1, archWarn.TotalDiagnostics);
        Assert.Equal(3, archWarn.HiddenBySeverityCount);

        var archInfo = analyzer.GetAnalyzerDiagnostics(
            graph, categories: ["all"], minSeverity: RuleSeverity.Info, profile: "architectural");
        Assert.Equal(4, archInfo.TotalDiagnostics);
        Assert.Null(archInfo.HiddenBySeverityCount);
        Assert.Equal(archWarn.TotalDiagnostics + archWarn.HiddenBySeverityCount!.Value, archInfo.TotalDiagnostics);

        // excludeRules applied before hiddenBySeverityCount under architectural profile
        var archWarnExcluded = analyzer.GetAnalyzerDiagnostics(
            graph, categories: ["all"], minSeverity: RuleSeverity.Warning,
            excludeRules: new HashSet<string> { "CA1502" }, profile: "architectural");
        Assert.Equal(1, archWarnExcluded.TotalDiagnostics);
        Assert.Equal(2, archWarnExcluded.HiddenBySeverityCount);

        var archInfoExcluded = analyzer.GetAnalyzerDiagnostics(
            graph, categories: ["all"], minSeverity: RuleSeverity.Info,
            excludeRules: new HashSet<string> { "CA1502" }, profile: "architectural");
        Assert.Equal(3, archInfoExcluded.TotalDiagnostics);
        Assert.Equal(archWarnExcluded.TotalDiagnostics + archWarnExcluded.HiddenBySeverityCount!.Value, archInfoExcluded.TotalDiagnostics);

        // excludeRules also reduces hiddenBySeverityCount under profile="all"
        var allWarnExcluded = analyzer.GetAnalyzerDiagnostics(
            graph, categories: ["all"], minSeverity: RuleSeverity.Warning,
            excludeRules: new HashSet<string> { "CA1848", "IDE0051" }, profile: "all");
        Assert.Equal(1, allWarnExcluded.TotalDiagnostics);
        Assert.Equal(4, allWarnExcluded.HiddenBySeverityCount);

        // When 0 Warnings exist but curated Info diagnostics exist alongside noisy Info ones,
        // note must report hiddenBySeverityCount (not falsely claim 0 matched architectural profile).
        var infoOnlyGraph = new CodeGraph(
            "/repo",
            [],
            [],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = diagnostics.Where(d => d.Severity == RuleSeverity.Info).ToList(),
                AnalyzersLoadedCount = 5
            }
        );
        var infoOnlyArchWarn = analyzer.GetAnalyzerDiagnostics(
            infoOnlyGraph, categories: ["all"], minSeverity: RuleSeverity.Warning, profile: "architectural");
        Assert.Equal(0, infoOnlyArchWarn.TotalDiagnostics);
        Assert.Equal(3, infoOnlyArchWarn.HiddenBySeverityCount);
        Assert.NotNull(infoOnlyArchWarn.Note);
        Assert.Contains("3 lower-severity diagnostic(s) hidden", infoOnlyArchWarn.Note, StringComparison.Ordinal);

        // When ONLY noisy Info diagnostics exist under architectural profile, hiddenBySeverityCount is null
        // and note explains profile filtering.
        var noisyOnlyGraph = new CodeGraph(
            "/repo",
            [],
            [],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = diagnostics.Where(d => d.Id is "CA1848" or "CA1822" or "IDE0051").ToList(),
                AnalyzersLoadedCount = 5
            }
        );
        var noisyOnlyArchWarn = analyzer.GetAnalyzerDiagnostics(
            noisyOnlyGraph, categories: ["all"], minSeverity: RuleSeverity.Warning, profile: "architectural");
        Assert.Equal(0, noisyOnlyArchWarn.TotalDiagnostics);
        Assert.Null(noisyOnlyArchWarn.HiddenBySeverityCount);
        Assert.NotNull(noisyOnlyArchWarn.Note);
        Assert.Contains("0 diagnostics matched profile='architectural'", noisyOnlyArchWarn.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void TopologyInferrer_MultiPackageLibrarySuiteWithCompanionTool_InfersLibraryAndNeverEmitsOverlappingGlobs()
    {
        var nodes = new List<CodeNode>
        {
            MakeProjectNode("Mapster", "src/Mapster/Mapster.csproj", isReusableLibrary: true),
            MakeProjectNode("Mapster.Core", "src/Mapster.Core/Mapster.Core.csproj", isReusableLibrary: true),
            MakeProjectNode("ExpressionDebugger", "src/ExpressionDebugger/ExpressionDebugger.csproj", isReusableLibrary: true),
            MakeProjectNode("Mapster.EFCore", "src/Mapster.EFCore/Mapster.EFCore.csproj", isReusableLibrary: true),
            MakeProjectNode("Mapster.Tool", "src/Mapster.Tool/Mapster.Tool.csproj", outputKind: "ConsoleApplication", isPackAsTool: true),

            MakeType("Mapster.TypeAdapterConfig", "Mapster", "Mapster"),
            MakeType("Mapster.AccessModifier", "Mapster", "Mapster"),
            MakeType("Mapster.Models.FieldModel", "Mapster.Models", "Mapster"),
            MakeType("Mapster.Adapters.ClassAdapter", "Mapster.Adapters", "Mapster"),
            MakeType("Mapster.Core.AdaptAttribute", "Mapster.Core", "Mapster.Core"),
            MakeType("System.Linq.Expressions.ExpressionDebuggerExtensions", "System.Linq.Expressions", "ExpressionDebugger", isStatic: true),
            MakeType("Mapster.EFCore.MapsterDbContextExtensions", "Mapster.EFCore", "Mapster.EFCore"),
            MakeType("Mapster.Tool.Program", "Mapster.Tool", "Mapster.Tool", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" })
        };

        var edges = new List<DependencyEdge>
        {
            new("project:Mapster", "project:Mapster.Core", DependencyKind.ProjectReference),
            new("project:Mapster.EFCore", "project:Mapster", DependencyKind.ProjectReference),
            new("project:Mapster.Tool", "project:Mapster", DependencyKind.ProjectReference),
            new("Mapster.Models.FieldModel", "Mapster.AccessModifier", DependencyKind.TypeReference),
            new("Mapster.TypeAdapterConfig", "Mapster.Adapters.ClassAdapter", DependencyKind.MethodCall),
            new("Mapster.Models.FieldModel", "Mapster.Adapters.ClassAdapter", DependencyKind.TypeReference)
        };

        var projects = new List<ProjectInfo>
        {
            new("Mapster", "src/Mapster/Mapster.csproj", "net10.0", ["Mapster.Core"], [], 4, 4),
            new("Mapster.Core", "src/Mapster.Core/Mapster.Core.csproj", "net10.0", [], [], 1, 1),
            new("ExpressionDebugger", "src/ExpressionDebugger/ExpressionDebugger.csproj", "net10.0", [], [], 1, 1),
            new("Mapster.EFCore", "src/Mapster.EFCore/Mapster.EFCore.csproj", "net10.0", ["Mapster"], ["Microsoft.EntityFrameworkCore"], 1, 1),
            new("Mapster.Tool", "src/Mapster.Tool/Mapster.Tool.csproj", "net10.0", ["Mapster"], [], 1, 1)
        };

        var graph = new CodeGraph(
            "/repo",
            nodes,
            edges,
            new CodeGraphOptions
            {
                Projects = projects
            }
        );
        var suggestion = ArchitectureTopologyInferrer.Infer(graph);

        Assert.Equal("library", suggestion.RecommendedPreset);
        Assert.Equal("Mapster", suggestion.RootNamespace);

        // Layers must never contain overlapping parent/child globs across different layers (e.g. Mapster.* vs Mapster.Models.*)
        AssertNoCrossTierPrefixOverlaps(suggestion.Layers);

        // Suggested YAML must validate cleanly with zero CLEAN-* errors
        var rules = new YamlRuleSetProvider().ParseYaml(suggestion.Yaml);
        var report = new ArchitectureAnalyzerService().CheckRules(graph, rules, rootNamespace: suggestion.RootNamespace);
        Assert.DoesNotContain(report.Violations, v => v.RuleId.StartsWith("CLEAN-", StringComparison.Ordinal));
        Assert.Equal(0, report.ErrorCount);

        // Contrast: a layered CLI/MCP app whose DLLs are internal app layers (NOT reusable libraries)
        // plus PackAsTool CLI/MCP EXEs must STILL infer clean-architecture.
        var cliAppGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("MyCli.Model", "src/MyCli.Model/MyCli.Model.csproj"),
                MakeProjectNode("MyCli.Analysis", "src/MyCli.Analysis/MyCli.Analysis.csproj"),
                MakeProjectNode("MyCli.Query", "src/MyCli.Query/MyCli.Query.csproj"),
                MakeProjectNode("MyCli.Cli", "src/MyCli.Cli/MyCli.Cli.csproj", outputKind: "ConsoleApplication", isPackAsTool: true),
                MakeType("MyCli.Model.CodeGraph", "MyCli.Model", "MyCli.Model"),
                MakeType("MyCli.Analysis.Analyzer", "MyCli.Analysis", "MyCli.Analysis"),
                MakeType("MyCli.Query.SqliteStore", "MyCli.Query", "MyCli.Query"),
                MakeType("MyCli.Cli.Program", "MyCli.Cli", "MyCli.Cli")
            ],
            [
                new DependencyEdge("project:MyCli.Analysis", "project:MyCli.Model", DependencyKind.ProjectReference),
                new DependencyEdge("project:MyCli.Query", "project:MyCli.Analysis", DependencyKind.ProjectReference),
                new DependencyEdge("project:MyCli.Cli", "project:MyCli.Query", DependencyKind.ProjectReference)
            ],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("MyCli.Model", "src/MyCli.Model/MyCli.Model.csproj", "net10.0", [], [], 1, 1),
                    new ProjectInfo("MyCli.Analysis", "src/MyCli.Analysis/MyCli.Analysis.csproj", "net10.0", ["MyCli.Model"], [], 1, 1),
                    new ProjectInfo("MyCli.Query", "src/MyCli.Query/MyCli.Query.csproj", "net10.0", ["MyCli.Analysis"], ["Microsoft.Data.Sqlite"], 1, 1),
                    new ProjectInfo("MyCli.Cli", "src/MyCli.Cli/MyCli.Cli.csproj", "net10.0", ["MyCli.Query"], [], 1, 1)
                ]
            }
        );
        var cliSuggestion = ArchitectureTopologyInferrer.Infer(cliAppGraph);
        Assert.Equal("clean-architecture", cliSuggestion.RecommendedPreset);
    }

    [Fact]
    public void TopologyInferrer_CleanArchitectureSelfValidation_RejectsSameProjectAndSignificantViolations()
    {
        // 1. Multi-project non-library app where one project's internal namespaces (Models -> Adapters)
        //    trigger a same-project CLEAN-001 error -> must fall back to 'minimal' and emit zero overlapping globs.
        var sameProjectViolationGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("Acme", "src/Acme/Acme.csproj"),
                MakeProjectNode("Acme.Core", "src/Acme.Core/Acme.Core.csproj"),
                MakeProjectNode("Acme.Web", "src/Acme.Web/Acme.Web.csproj", outputKind: "ConsoleApplication"),
                MakeType("Acme.Engine", "Acme", "Acme"),
                MakeType("Acme.Models.FieldSpec", "Acme.Models", "Acme"),
                MakeType("Acme.Adapters.JsonAdapter", "Acme.Adapters", "Acme"),
                MakeType("Acme.Core.Kernel", "Acme.Core", "Acme.Core"),
                MakeType("Acme.Web.Program", "Acme.Web", "Acme.Web")
            ],
            [
                new DependencyEdge("project:Acme", "project:Acme.Core", DependencyKind.ProjectReference),
                new DependencyEdge("project:Acme.Web", "project:Acme", DependencyKind.ProjectReference),
                new DependencyEdge("Acme.Models.FieldSpec", "Acme.Adapters.JsonAdapter", DependencyKind.MethodCall)
            ],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("Acme", "src/Acme/Acme.csproj", "net10.0", ["Acme.Core"], [], 3, 3),
                    new ProjectInfo("Acme.Core", "src/Acme.Core/Acme.Core.csproj", "net10.0", [], [], 1, 1),
                    new ProjectInfo("Acme.Web", "src/Acme.Web/Acme.Web.csproj", "net10.0", ["Acme"], ["Microsoft.AspNetCore.App"], 1, 1)
                ]
            }
        );

        var sameProjSuggestion = ArchitectureTopologyInferrer.Infer(sameProjectViolationGraph);
        Assert.Equal("minimal", sameProjSuggestion.RecommendedPreset);
        AssertNoCrossTierPrefixOverlaps(sameProjSuggestion.Layers);

        // 2. Library-heavy multi-project repo with a non-tool EXE host whose heuristic layers produce >= 5 CLEAN errors
        //    -> must fall back to 'library'.
        var libHeavyNodes = new List<CodeNode>
        {
            MakeProjectNode("Pkg.Core", "src/Pkg.Core/Pkg.Core.csproj", isReusableLibrary: true),
            MakeProjectNode("Pkg.Adapters", "src/Pkg.Adapters/Pkg.Adapters.csproj", isReusableLibrary: true),
            MakeProjectNode("Pkg.Extensions", "src/Pkg.Extensions/Pkg.Extensions.csproj", isReusableLibrary: true),
            MakeProjectNode("Pkg.Host", "src/Pkg.Host/Pkg.Host.csproj", outputKind: "ConsoleApplication"),
            MakeType("Pkg.Adapters.Adapter", "Pkg.Adapters", "Pkg.Adapters"),
            MakeType("Pkg.Extensions.Ext", "Pkg.Extensions", "Pkg.Extensions"),
            MakeType("Pkg.Host.Program", "Pkg.Host", "Pkg.Host")
        };
        var libHeavyEdges = new List<DependencyEdge>
        {
            new("project:Pkg.Host", "project:Pkg.Core", DependencyKind.ProjectReference),
            new("project:Pkg.Host", "project:Pkg.Adapters", DependencyKind.ProjectReference)
        };
        for (var i = 0; i < 5; i++)
        {
            var id = $"Pkg.Core.Entity{i}";
            libHeavyNodes.Add(MakeType(id, "Pkg.Core", "Pkg.Core"));
            libHeavyEdges.Add(new DependencyEdge(id, "Pkg.Adapters.Adapter", DependencyKind.MethodCall));
        }
        var libHeavyProjects = new List<ProjectInfo>
        {
            new("Pkg.Core", "src/Pkg.Core/Pkg.Core.csproj", "net10.0", ["Pkg.Adapters"], [], 5, 5),
            new("Pkg.Adapters", "src/Pkg.Adapters/Pkg.Adapters.csproj", "net10.0", [], [], 1, 1),
            new("Pkg.Extensions", "src/Pkg.Extensions/Pkg.Extensions.csproj", "net10.0", ["Pkg.Core"], [], 1, 1),
            new("Pkg.Host", "src/Pkg.Host/Pkg.Host.csproj", "net10.0", ["Pkg.Core", "Pkg.Adapters"], [], 1, 1)
        };
        var libHeavyGraph = new CodeGraph(
            "/repo",
            libHeavyNodes,
            libHeavyEdges,
            new CodeGraphOptions
            {
                Projects = libHeavyProjects
            }
        );
        var libHeavySuggestion = ArchitectureTopologyInferrer.Infer(libHeavyGraph);
        Assert.Equal("library", libHeavySuggestion.RecommendedPreset);

        var libHeavyRules = new YamlRuleSetProvider().ParseYaml(libHeavySuggestion.Yaml);
        var libHeavyReport = new ArchitectureAnalyzerService().CheckRules(libHeavyGraph, libHeavyRules, rootNamespace: libHeavySuggestion.RootNamespace);
        Assert.DoesNotContain(libHeavyReport.Violations, v => v.RuleId.StartsWith("CLEAN-", StringComparison.Ordinal));
    }

    [Fact]
    public void DeadCode_PublicReusableLibraryApi_ProtectsMethodsInSystemNamespace_AndHandlesCompanionToolSuites()
    {
        var analyzer = new DeadCodeAnalyzer();

        // 1. Hybrid app (non-tool Host EXE + ExpressionDebugger with isReusableLibrary ONLY on project node + InternalLib)
        var hybridNodes = new List<CodeNode>
        {
            MakeProjectNode("Host", "src/Host/Host.csproj", outputKind: "ConsoleApplication"),
            MakeProjectNode("ExpressionDebugger", "src/ExpressionDebugger/ExpressionDebugger.csproj", isReusableLibrary: true),
            MakeProjectNode("InternalLib", "src/InternalLib/InternalLib.csproj"),

            MakeType("Host.Program", "Host", "Host", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true", ["outputKind"] = "ConsoleApplication" }),
            MakeMethod("Host.Program", "Main", "Host", "Host", isStatic: true, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true", ["outputKind"] = "ConsoleApplication" }),

            // Notice: no isReusableLibrary on type/method nodes — detector must fall back to project:ExpressionDebugger!
            MakeType("System.Linq.Expressions.ExpressionDebuggerExtensions", "System.Linq.Expressions", "ExpressionDebugger",
                accessibility: AccessibilityKind.Public, isStatic: true),
            MakeMethod("System.Linq.Expressions.ExpressionDebuggerExtensions", "CompileWithDebugInfo", "ExpressionDebugger",
                "System.Linq.Expressions", "CompileWithDebugInfo<T>(System.Linq.Expressions.Expression<T>)",
                accessibility: AccessibilityKind.Public, isStatic: true),
            MakeMethod("System.Linq.Expressions.ExpressionDebuggerExtensions", "InternalDeadHelper", "ExpressionDebugger",
                "System.Linq.Expressions", "InternalDeadHelper()",
                accessibility: AccessibilityKind.Internal, isStatic: true),

            MakeType("InternalLib.UnusedPublic", "InternalLib", "InternalLib", accessibility: AccessibilityKind.Public),
            MakeMethod("InternalLib.UnusedPublic", "Run", "InternalLib", "InternalLib", "Run()", accessibility: AccessibilityKind.Public)
        };

        var hybridGraph = new CodeGraph(
            "/repo",
            hybridNodes,
            [],
            new CodeGraphOptions
            {
                MethodsIncluded = true
            }
        );

        var hybridTypeReport = analyzer.Analyze(hybridGraph, scope: NodeKind.Type, profile: "auto");
        Assert.Equal("app", hybridTypeReport.Profile);
        Assert.Contains("PublicReusableLibraryApi", hybridTypeReport.ActiveDetectors);
        Assert.DoesNotContain(hybridTypeReport.Candidates, c => c.NodeId == "System.Linq.Expressions.ExpressionDebuggerExtensions");
        Assert.Contains(hybridTypeReport.Candidates, c => c.NodeId == "InternalLib.UnusedPublic");

        var hybridMethodReport = analyzer.Analyze(hybridGraph, scope: NodeKind.Method, profile: "auto");
        Assert.Equal("app", hybridMethodReport.Profile);
        Assert.Contains("PublicReusableLibraryApi", hybridMethodReport.ActiveDetectors);
        Assert.DoesNotContain(hybridMethodReport.Candidates, c => c.NodeId.Contains("CompileWithDebugInfo", StringComparison.Ordinal));
        Assert.Contains(hybridMethodReport.Candidates, c => c.NodeId.Contains("InternalDeadHelper", StringComparison.Ordinal));
        Assert.Contains(hybridMethodReport.Candidates, c => c.NodeId == "InternalLib.UnusedPublic.Run()");

        // 2. Multi-package reusable library suite + companion PackAsTool CLI (Mapster-like)
        var suiteNodes = new List<CodeNode>
        {
            MakeProjectNode("Mapster", "src/Mapster/Mapster.csproj", isReusableLibrary: true),
            MakeProjectNode("ExpressionDebugger", "src/ExpressionDebugger/ExpressionDebugger.csproj", isReusableLibrary: true),
            MakeProjectNode("Mapster.Tool", "src/Mapster.Tool/Mapster.Tool.csproj", outputKind: "ConsoleApplication", isPackAsTool: true),

            MakeType("Mapster.TypeAdapter", "Mapster", "Mapster", accessibility: AccessibilityKind.Public),
            MakeMethod("Mapster.TypeAdapter", "Adapt", "Mapster", "Mapster", "Adapt()", accessibility: AccessibilityKind.Public, isStatic: true),
            MakeMethod("Mapster.TypeAdapter", "UnusedInternal", "Mapster", "Mapster", "UnusedInternal()", accessibility: AccessibilityKind.Internal, isStatic: true),

            MakeType("System.Linq.Expressions.ExpressionDebuggerExtensions", "System.Linq.Expressions", "ExpressionDebugger",
                accessibility: AccessibilityKind.Public, isStatic: true),
            MakeMethod("System.Linq.Expressions.ExpressionDebuggerExtensions", "CompileWithDebugInfo", "ExpressionDebugger",
                "System.Linq.Expressions", "CompileWithDebugInfo<T>(System.Linq.Expressions.Expression<T>)",
                accessibility: AccessibilityKind.Public, isStatic: true),

            MakeType("Mapster.Tool.Program", "Mapster.Tool", "Mapster.Tool", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
            MakeMethod("Mapster.Tool.Program", "Main", "Mapster.Tool", "Mapster.Tool", isStatic: true, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
            MakeType("Mapster.Tool.DeadCommand", "Mapster.Tool", "Mapster.Tool", accessibility: AccessibilityKind.Public),
            MakeMethod("Mapster.Tool.DeadCommand", "Execute", "Mapster.Tool", "Mapster.Tool", "Execute()", accessibility: AccessibilityKind.Public)
        };

        var suiteGraph = new CodeGraph(
            "/repo",
            suiteNodes,
            [],
            new CodeGraphOptions
            {
                MethodsIncluded = true
            }
        );
        var suiteReport = analyzer.Analyze(suiteGraph, scope: NodeKind.Method, profile: "auto");
        Assert.Equal("lib", suiteReport.Profile);
        Assert.DoesNotContain(suiteReport.Candidates, c => c.NodeId.Contains("CompileWithDebugInfo", StringComparison.Ordinal));
        Assert.DoesNotContain(suiteReport.Candidates, c => c.NodeId == "Mapster.TypeAdapter.Adapt()");
        Assert.Contains(suiteReport.Candidates, c => c.NodeId == "Mapster.TypeAdapter.UnusedInternal()");
        // Public methods in the ConsoleApplication companion tool must STILL be checked for dead code
        Assert.Contains(suiteReport.Candidates, c => c.NodeId == "Mapster.Tool.DeadCommand.Execute()");

        // 3. CLI app with PackAsTool EXEs and non-reusable internal DLLs (ArchLens-like) stays profile="app"
        var cliAppGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("MyCli.Cli", "src/MyCli.Cli/MyCli.Cli.csproj", outputKind: "ConsoleApplication", isPackAsTool: true),
                MakeProjectNode("MyCli.Core", "src/MyCli.Core/MyCli.Core.csproj"),
                MakeProjectNode("MyCli.Analysis", "src/MyCli.Analysis/MyCli.Analysis.csproj"),
                MakeType("MyCli.Cli.Program", "MyCli.Cli", "MyCli.Cli", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
                MakeType("MyCli.Core.DeadPublic", "MyCli.Core", "MyCli.Core", accessibility: AccessibilityKind.Public)
            ],
            []);
        var cliAppReport = analyzer.Analyze(cliAppGraph, scope: NodeKind.Type, profile: "auto");
        Assert.Equal("app", cliAppReport.Profile);
        Assert.Contains(cliAppReport.Candidates, c => c.NodeId == "MyCli.Core.DeadPublic");
    }

    [Fact]
    public void SarifExporter_SanitizeNotificationMessage_NormalizesWindowsPathSeparatorsAfterRedaction()
    {
        var errors = new[]
        {
            @"Invalid YAML in rules file 'C:\Users\alice\.gemini\antigravity\worktrees\repo\rules.yaml' at line 2",
            @"Failed to read ""C:\Users\Alice Smith\My Folder\sub dir\bad.yaml"" due to regex \d+",
            @"Could not load C:\Users\bomde\.gemini\antigravity\scratch\test.yaml (missing)"
        };
        var warnings = new[]
        {
            @"Config 'C:\Users\alice\repo\.archlens.yaml' deprecated; see https://example.com/home/docs"
        };

        var sarif = SarifExporter.Export(toolErrors: errors, toolWarnings: warnings, executionSuccessful: false);
        using var doc = JsonDocument.Parse(sarif);
        var texts = doc.RootElement
            .GetProperty("runs")[0]
            .GetProperty("invocations")[0]
            .GetProperty("toolExecutionNotifications")
            .EnumerateArray()
            .Select(n => n.GetProperty("message").GetProperty("text").GetString()!)
            .ToList();

        Assert.Contains(texts, t => t == "Invalid YAML in rules file '<user-home>/.gemini/antigravity/worktrees/repo/rules.yaml' at line 2");
        Assert.Contains(texts, t => t == @"Failed to read ""<user-home>/My Folder/sub dir/bad.yaml"" due to regex \d+");
        Assert.Contains(texts, t => t == "Could not load <user-home>/.gemini/antigravity/scratch/test.yaml (missing)");
        Assert.Contains(texts, t => t == "Config '<user-home>/repo/.archlens.yaml' deprecated; see https://example.com/home/docs");
    }

    private static void AssertNoCrossTierPrefixOverlaps(IReadOnlyDictionary<string, IReadOnlyList<string>> layers)
    {
        var entries = layers
            .SelectMany(kv => kv.Value.Select(p => (Tier: kv.Key, Prefix: p.TrimEnd('*', '.'))))
            .ToList();

        foreach (var a in entries)
        {
            foreach (var b in entries)
            {
                if (a.Tier.Equals(b.Tier, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Assert.False(
                    b.Prefix.StartsWith(a.Prefix + ".", StringComparison.OrdinalIgnoreCase),
                    $"Layer '{a.Tier}' glob '{a.Prefix}.*' overlaps layer '{b.Tier}' glob '{b.Prefix}.*'.");
            }
        }
    }
}

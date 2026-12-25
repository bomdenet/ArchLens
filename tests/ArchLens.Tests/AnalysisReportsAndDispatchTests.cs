using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using Xunit;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Tests;

public sealed class AnalysisReportsAndDispatchTests
{
    private static CodeNode MakeType(
        string id,
        string ns,
        string project,
        ModelTypeKind typeKind = ModelTypeKind.Class,
        AccessibilityKind accessibility = AccessibilityKind.Public,
        bool isAbstract = false,
        bool isStatic = false,
        string? fullName = null,
        SourceLocation? location = null,
        int lineCount = 40,
        int cc = 5,
        int cog = 5,
        int lcom4 = 1,
        Dictionary<string, string>? metadata = null)
    {
        var effectiveFullName = fullName ?? id;
        var sep = effectiveFullName.LastIndexOf('.');
        var name = sep >= 0 ? effectiveFullName[(sep + 1)..] : effectiveFullName;
        var meta = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        meta.TryAdd("maxMethodComplexity", cc.ToString());
        meta.TryAdd("maxMethodCognitiveComplexity", cog.ToString());

        return new CodeNode(
            id,
            name,
            effectiveFullName,
            NodeKind.Type,
            project)
        {
            Namespace = ns,
            TypeKind = typeKind,
            Accessibility = accessibility,
            IsAbstract = isAbstract,
            IsStatic = isStatic,
            Location = location ?? new SourceLocation($"{project}/{name}.cs", 10, 1),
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
        int cc = 1,
        int cog = 0,
        int lines = 5,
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
            LineCount = lines,
            CyclomaticComplexity = cc,
            Metadata = metadata,
            CognitiveComplexity = cog,
            ContainingTypeId = containingTypeId
        };
    }

    private static CodeNode MakeProjectNode(string name, string filePath, string outputKind = "DynamicallyLinkedLibrary") =>
        new CodeNode(
            $"proj:{name}",
            name,
            name,
            NodeKind.Project,
            name)
        {
            Location = new SourceLocation(filePath, 1, 1),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["outputKind"] = outputKind }
        };

    [Fact]
    public void DeadCode_LiveInterfaceDispatch_CoversAcknowledgedAndMethodReachableImplementations()
    {
        var nodes = new List<CodeNode>
        {
            MakeProjectNode("App", "src/App/App.csproj", "ConsoleApplication"),
            MakeType("App.Program", "App", "App", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
            MakeMethod("App.Program", "Main", "App", "App", isStatic: true, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),

            MakeType("App.IFeedbackSink", "App", "App", ModelTypeKind.Interface, isAbstract: true),
            MakeMethod("App.IFeedbackSink", "SubmitAsync", "App", "App", "SubmitAsync(string, System.Threading.CancellationToken)"),

            // Acknowledged null-object implementation (like TicTacToe.Mcp.NullFeedbackSink)
            MakeType("App.NullFeedbackSink", "App", "App"),
            MakeMethod("App.NullFeedbackSink", "SubmitAsync", "App", "App", "SubmitAsync(string, System.Threading.CancellationToken)",
                metadata: new Dictionary<string, string> { ["implementsInterface"] = "true", ["implementsExternalContract"] = "false" }),

            // Implementation whose type becomes live only through a method-level constructor call
            MakeType("App.MethodInstantiatedSink", "App", "App"),
            MakeMethod("App.MethodInstantiatedSink", ".ctor", "App", "App", ".ctor()",
                metadata: new Dictionary<string, string> { ["methodKind"] = "Constructor" }),
            MakeMethod("App.MethodInstantiatedSink", "SubmitAsync", "App", "App", "SubmitAsync(string, System.Threading.CancellationToken)",
                metadata: new Dictionary<string, string> { ["implementsInterface"] = "true", ["implementsExternalContract"] = "false" }),

            // Truly dead unreferenced, unacknowledged implementation stays dead
            MakeType("App.DeadSink", "App", "App"),
            MakeMethod("App.DeadSink", "SubmitAsync", "App", "App", "SubmitAsync(string, System.Threading.CancellationToken)",
                metadata: new Dictionary<string, string> { ["implementsInterface"] = "true", ["implementsExternalContract"] = "false" })
        };

        var edges = new List<DependencyEdge>
        {
            new("App.Program", "App.IFeedbackSink", DependencyKind.MethodCall),
            new("App.NullFeedbackSink", "App.IFeedbackSink", DependencyKind.Implements),
            new("App.MethodInstantiatedSink", "App.IFeedbackSink", DependencyKind.Implements),
            new("App.DeadSink", "App.IFeedbackSink", DependencyKind.Implements),
            new("App.Program.Main()", "App.IFeedbackSink.SubmitAsync(string, System.Threading.CancellationToken)", DependencyKind.MethodCall),
            new("App.Program.Main()", "App.MethodInstantiatedSink..ctor()", DependencyKind.ObjectCreation)
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            edges,
            new CodeGraphOptions
            {
                MethodsIncluded = true
            }
        );
        var acks = new List<DeadCodeAcknowledgement>
        {
            new("App.NullFeedbackSink", "Null-object default implementation")
        };

        var report = new DeadCodeAnalyzer().Analyze(graph, NodeKind.Method, profile: "app", acknowledged: acks);
        var deadIds = report.Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain("App.NullFeedbackSink.SubmitAsync(string, System.Threading.CancellationToken)", deadIds);
        Assert.DoesNotContain("App.MethodInstantiatedSink.SubmitAsync(string, System.Threading.CancellationToken)", deadIds);
        Assert.Contains("App.DeadSink.SubmitAsync(string, System.Threading.CancellationToken)", deadIds);
    }

    [Fact]
    public void DeadCode_BidirectionalTestOnlyPropagation_MovesInterfacesOverridesAndSiblingImplsToTestOnly()
    {
        var nodes = new List<CodeNode>
        {
            new CodeNode(
                "proj:App",
                "App",
                "App",
                NodeKind.Project,
                "App")
            {
                Metadata = new Dictionary<string, string>
                {
                    ["outputKind"] = "ConsoleApplication",
                    ["testReferencesScanned"] = "true"
                }
            },
            MakeType("App.Program", "App", "App", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
            MakeMethod("App.Program", "Main", "App", "App", isStatic: true, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),

            // Impl referenced by tests -> interface declaration AND sibling impl move to test_only
            MakeType("App.IChatService", "App", "App", ModelTypeKind.Interface, isAbstract: true),
            MakeMethod("App.IChatService", "SendAsync", "App", "App", "SendAsync(string)"),
            MakeType("App.ChatService", "App", "App"),
            MakeMethod("App.ChatService", "SendAsync", "App", "App", "SendAsync(string)",
                metadata: new Dictionary<string, string>
                {
                    ["implementsInterface"] = "true",
                    ["implementsExternalContract"] = "false",
                    ["referencedByTests"] = "true"
                }),
            MakeType("App.FixedChatService", "App", "App"),
            MakeMethod("App.FixedChatService", "SendAsync", "App", "App", "SendAsync(string)",
                metadata: new Dictionary<string, string>
                {
                    ["implementsInterface"] = "true",
                    ["implementsExternalContract"] = "false"
                }),

            // Interface referenced by tests -> concrete impl and its private helper move to test_only
            MakeType("App.IExportService", "App", "App", ModelTypeKind.Interface, isAbstract: true),
            MakeMethod("App.IExportService", "ExportAsync", "App", "App", "ExportAsync()",
                metadata: new Dictionary<string, string> { ["referencedByTests"] = "true" }),
            MakeType("App.PdfExportService", "App", "App"),
            MakeMethod("App.PdfExportService", "ExportAsync", "App", "App", "ExportAsync()",
                metadata: new Dictionary<string, string>
                {
                    ["implementsInterface"] = "true",
                    ["implementsExternalContract"] = "false"
                }),
            MakeMethod("App.PdfExportService", "RenderPdf", "App", "App", "RenderPdf()", AccessibilityKind.Private),

            // Truly dead method stays in default Candidates
            MakeType("App.Validator", "App", "App"),
            MakeMethod("App.Validator", "Fail", "App", "App", "Fail()", isStatic: true)
        };

        var edges = new List<DependencyEdge>
        {
            new("App.ChatService", "App.IChatService", DependencyKind.Implements),
            new("App.FixedChatService", "App.IChatService", DependencyKind.Implements),
            new("App.PdfExportService", "App.IExportService", DependencyKind.Implements),
            new("App.PdfExportService.ExportAsync()", "App.PdfExportService.RenderPdf()", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            edges,
            new CodeGraphOptions
            {
                ExcludedTestProjectCount = 1,
                MethodsIncluded = true
            }
        );
        var report = new DeadCodeAnalyzer().Analyze(graph, NodeKind.Method, profile: "app", includeTestOnly: false);

        var deadIds = report.Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        var testOnlyIds = (report.TestOnlyCandidates ?? []).Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);

        Assert.Single(deadIds);
        Assert.Contains("App.Validator.Fail()", deadIds);

        Assert.Contains("App.IChatService.SendAsync(string)", testOnlyIds);
        Assert.Contains("App.ChatService.SendAsync(string)", testOnlyIds);
        Assert.Contains("App.FixedChatService.SendAsync(string)", testOnlyIds);
        Assert.Contains("App.IExportService.ExportAsync()", testOnlyIds);
        Assert.Contains("App.PdfExportService.ExportAsync()", testOnlyIds);
        Assert.Contains("App.PdfExportService.RenderPdf()", testOnlyIds);
    }

    [Fact]
    public void MetricsEngine_DeserializesExactMetadataContracts_WhenMethodNodesNotLoaded()
    {
        var expectedClusters = new List<List<string>>
        {
            new() { "FindCoordinator", "FindParticipant", "FindWorkers" },
            new() { "AddMessage", "GetMessages" },
            new() { "AddTask", "CompleteTask" },
            new() { "SetProjectRoot" }
        };
        var expectedTopMethods = new List<MethodSummaryInfo>
        {
            new("App.TeamSession.CollectMatchesAsync()", "CollectMatchesAsync", 12, 24, 55, new SourceLocation("TeamSession.cs", 40, 5)),
            new("App.TeamSession.AddMessage()", "AddMessage", 18, 14, 30, new SourceLocation("TeamSession.cs", 110, 5)),
            new("App.TeamSession.FindCoordinator()", "FindCoordinator", 3, 2, 10, new SourceLocation("TeamSession.cs", 160, 5))
        };

        var typeNode = MakeType(
            "App.TeamSession", "App", "App",
            cc: 33, cog: 40, lcom4: 4,
            metadata: new Dictionary<string, string>
            {
                ["maxMethodComplexity"] = "18",
                ["maxMethodCognitiveComplexity"] = "24",
                ["peakComplexityMethod"] = "AddMessage",
                ["peakCognitiveMethod"] = "CollectMatchesAsync",
                ["lcom4Clusters"] = JsonSerializer.Serialize(expectedClusters),
                ["topMethods"] = JsonSerializer.Serialize(expectedTopMethods)
            });

        var graph = new CodeGraph("C:/repo", [typeNode], []);

        var metrics = new MetricsEngine().CalculateTypeMetrics(graph)["App.TeamSession"];
        Assert.Equal("AddMessage", metrics.PeakComplexityMethodName);
        Assert.Equal("CollectMatchesAsync", metrics.PeakCognitiveMethodName);

        var clusters = MetricsEngine.ComputeLcom4Clusters(graph, "App.TeamSession");
        Assert.Equal(4, clusters.Count);
        Assert.Equal(["FindCoordinator", "FindParticipant", "FindWorkers"], clusters[0]);
        Assert.Equal(["AddMessage", "GetMessages"], clusters[1]);
        Assert.Equal(["AddTask", "CompleteTask"], clusters[2]);
        Assert.Equal(["SetProjectRoot"], clusters[3]);

        var summaries = MetricsEngine.GetTypeMethodSummaries(graph, "App.TeamSession", maxMethods: 2);
        Assert.Equal(2, summaries.Count);
        Assert.Equal("CollectMatchesAsync", summaries[0].Name);
        Assert.Equal("AddMessage", summaries[1].Name);
    }

    [Fact]
    public void TopologyInferrer_SingleProjectDefaultsToMinimal_AndExcludesAspireAndVacuousGlobs()
    {
        var yamlProvider = new YamlRuleSetProvider();

        // 1. Single-project app where Core depends on Services -> MUST default to 'minimal' (not clean-architecture storm!)
        var singleProjViolatingGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("AgentHub", "src/AgentHub/AgentHub.csproj", "ConsoleApplication"),
                MakeType("AgentHub.Core.BotState", "AgentHub.Core", "AgentHub"),
                MakeType("AgentHub.Services.TelegramRunner", "AgentHub.Services", "AgentHub"),
                MakeType("AgentHub.Ui.TrayIcon", "AgentHub.Ui", "AgentHub")
            ],
            [
                new DependencyEdge("AgentHub.Core.BotState", "AgentHub.Services.TelegramRunner", DependencyKind.MethodCall)
            ],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("AgentHub", "src/AgentHub/AgentHub.csproj", "net10.0", [], [], 3, 3)]
            }
        );

        var singleViolatingResult = ArchitectureTopologyInferrer.Infer(singleProjViolatingGraph);
        Assert.Equal("minimal", singleViolatingResult.RecommendedPreset);
        Assert.NotEmpty(yamlProvider.ParseYaml(singleViolatingResult.Yaml));

        // 2. Single-project app with 3+ canonical clean layers and 0 forbid_dependency violations -> clean-architecture with CLEAN-004 cross_project_only: false
        var singleProjCleanGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("SoloClean", "src/SoloClean/SoloClean.csproj", "ConsoleApplication"),
                MakeType("SoloClean.Domain.Order", "SoloClean.Domain", "SoloClean"),
                MakeType("SoloClean.Application.OrderHandler", "SoloClean.Application", "SoloClean"),
                MakeType("SoloClean.Infrastructure.SqlOrderRepo", "SoloClean.Infrastructure", "SoloClean")
            ],
            [
                new DependencyEdge("SoloClean.Application.OrderHandler", "SoloClean.Domain.Order", DependencyKind.MethodCall),
                new DependencyEdge("SoloClean.Infrastructure.SqlOrderRepo", "SoloClean.Domain.Order", DependencyKind.MethodCall)
            ],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("SoloClean", "src/SoloClean/SoloClean.csproj", "net10.0", [], [], 3, 3)]
            }
        );

        var singleCleanResult = ArchitectureTopologyInferrer.Infer(singleProjCleanGraph);
        Assert.Equal("clean-architecture", singleCleanResult.RecommendedPreset);
        Assert.Contains("CLEAN-004", singleCleanResult.Yaml, StringComparison.Ordinal);
        Assert.Contains("cross_project_only: false", singleCleanResult.Yaml, StringComparison.Ordinal);
        var parsedSingleClean = yamlProvider.ParseYaml(singleCleanResult.Yaml);
        var clean004 = parsedSingleClean.OfType<NoCyclesRule>().Single(r => r.Id == "CLEAN-004");
        Assert.False(clean004.CrossProjectOnly);

        // 3. Aspire multi-project Clean Architecture: ServiceDefaults & AppHost excluded from layers.domain, zero vacuous globs
        var aspireGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("CleanArch.Domain", "src/Domain/Domain.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("CleanArch.Application", "src/Application/Application.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("CleanArch.Infrastructure", "src/Infrastructure/Infrastructure.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("CleanArch.Web", "src/Web/Web.csproj", "ConsoleApplication"),
                MakeProjectNode("CleanArch.ServiceDefaults", "src/ServiceDefaults/ServiceDefaults.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("CleanArch.AppHost", "src/AppHost/AppHost.csproj", "ConsoleApplication"),

                MakeType("CleanArch.Domain.TodoItem", "CleanArch.Domain", "CleanArch.Domain"),
                MakeType("CleanArch.Application.CreateTodo", "CleanArch.Application", "CleanArch.Application"),
                MakeType("CleanArch.Infrastructure.TodoDb", "CleanArch.Infrastructure", "CleanArch.Infrastructure"),
                MakeType("CleanArch.Web.Program", "CleanArch.Web", "CleanArch.Web"),
                MakeType("Microsoft.Extensions.Hosting.Extensions", "Microsoft.Extensions.Hosting", "CleanArch.ServiceDefaults"),
                MakeType("CleanArch.AppHost.Program", "CleanArch.AppHost", "CleanArch.AppHost")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("CleanArch.Domain", "src/Domain/Domain.csproj", "net10.0", [], [], 1, 1),
                    new ProjectInfo("CleanArch.Application", "src/Application/Application.csproj", "net10.0", ["CleanArch.Domain"], [], 1, 1),
                    new ProjectInfo("CleanArch.Infrastructure", "src/Infrastructure/Infrastructure.csproj", "net10.0", ["CleanArch.Application"], ["Microsoft.EntityFrameworkCore"], 1, 1),
                    new ProjectInfo("CleanArch.Web", "src/Web/Web.csproj", "net10.0", ["CleanArch.Application", "CleanArch.Infrastructure", "CleanArch.ServiceDefaults"], ["Microsoft.AspNetCore.App"], 1, 1),
                    new ProjectInfo("CleanArch.ServiceDefaults", "src/ServiceDefaults/ServiceDefaults.csproj", "net10.0", [], [], 1, 1),
                    new ProjectInfo("CleanArch.AppHost", "src/AppHost/AppHost.csproj", "net10.0", ["CleanArch.Web"], [], 1, 1)
                ]
            }
        );

        var aspireResult = ArchitectureTopologyInferrer.Infer(aspireGraph);
        Assert.Equal("clean-architecture", aspireResult.RecommendedPreset);
        foreach (var (_, patterns) in aspireResult.Layers)
        {
            foreach (var glob in patterns)
            {
                Assert.DoesNotContain("ServiceDefaults", glob, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("AppHost", glob, StringComparison.OrdinalIgnoreCase);
                Assert.True(
                    aspireGraph.GetNodes(NodeKind.Type).Any(t => GlobMatcher.IsMatch(t.FullName, glob)),
                    $"Emitted layer glob '{glob}' matched 0 types!");
            }
        }
    }

    [Fact]
    public void ArchitectureAnalyzerService_PreservesProjectProfile_FiltersPublicApiAnalyzers_AndSupportsCategoriesWithArchitectural()
    {
        var diagnostics = new List<AnalyzerDiagnostic>
        {
            new("RS0016", "Add public symbol", "ApiDesign", RuleSeverity.Error, "Add symbol to PublicAPI.Unshipped.txt", new SourceLocation("SqlMapper.cs", 10), "Dapper"),
            new("RS0017", "Remove deleted symbol", "ApiDesign", RuleSeverity.Warning, "Remove symbol", new SourceLocation("SqlMapper.cs", 12), "Dapper"),
            new("RS0025", "Do not duplicate", "ApiDesign", RuleSeverity.Warning, "Duplicate entry", new SourceLocation("PublicAPI.Shipped.txt", 1), "Dapper"),
            new("RS0036", "Annotate nullability", "ApiDesign", RuleSeverity.Warning, "Annotate", new SourceLocation("SqlMapper.cs", 15), "Dapper"),
            new("RS0041", "Oblivious types", "ApiDesign", RuleSeverity.Warning, "Oblivious", new SourceLocation("SqlMapper.cs", 18), "Dapper"),
            new("SA1200", "Using directive placement", "Style", RuleSeverity.Warning, "Move using", new SourceLocation("SqlMapper.cs", 1), "Dapper"),
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose reader", new SourceLocation("SqlMapper.cs", 50), "Dapper"),
            new("CA1001", "Types that own disposable fields", "Design", RuleSeverity.Warning, "Implement IDisposable", new SourceLocation("SqlMapper.cs", 60), "Dapper")
        };

        var graph = new CodeGraph(
            "/repo",
            [],
            [],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = diagnostics,
                AnalyzersLoadedCount = 4
            }
        );
        var service = new ArchitectureAnalyzerService();

        // 1. profile="project" preserved as "project" (never coerced to "all")
        var projectReport = service.GetAnalyzerDiagnostics(graph, categories: ["all"], profile: "project");
        Assert.Equal("project", projectReport.Profile);
        Assert.Equal(8, projectReport.TotalDiagnostics);

        // 2. profile="architectural" excludes RS0016/RS0017/RS0025/RS0036/RS0041 and SA1200 even at Error severity
        var archReport = service.GetAnalyzerDiagnostics(graph, categories: ["all"], profile: "architectural");
        Assert.Equal("architectural", archReport.Profile);
        Assert.Equal(2, archReport.TotalDiagnostics);
        Assert.DoesNotContain(archReport.Diagnostics, d => d.Id.StartsWith("RS", StringComparison.OrdinalIgnoreCase) || d.Id.StartsWith("SA", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(archReport.Diagnostics, d => d.Id == "CA2000");
        Assert.Contains(archReport.Diagnostics, d => d.Id == "CA1001");

        // 3. categories + profile="architectural" work together cleanly
        var archReliability = service.GetAnalyzerDiagnostics(graph, categories: ["Reliability"], profile: "architectural");
        Assert.Equal("architectural", archReliability.Profile);
        Assert.Single(archReliability.Diagnostics);
        Assert.Equal("CA2000", archReliability.Diagnostics[0].Id);
    }

    [Fact]
    public void CheckRules_DisambiguatesLinkedSourceProjects_AndNotesPartialVacuousBoundaryRules()
    {
        var linkedGraph = new CodeGraph(
            "/repo",
            [
                MakeType("Dapper::Dapper.SqlMapper", "Dapper", "Dapper", fullName: "Dapper.SqlMapper",
                    location: new SourceLocation("Dapper/SqlMapper.cs", 100, 1), cog: 50),
                MakeType("Dapper.StrongName::Dapper.SqlMapper", "Dapper", "Dapper.StrongName", fullName: "Dapper.SqlMapper",
                    location: new SourceLocation("Dapper/SqlMapper.cs", 100, 1), cog: 50)
            ],
            []);

        var service = new ArchitectureAnalyzerService();
        var rule = new MaxMetricRule("COG-1", "Cog", "Limit cognitive", RuleSeverity.Warning, "max_method_cognitive_complexity", 30);
        var linkedReport = service.CheckRules(linkedGraph, [rule]);

        Assert.Equal(2, linkedReport.Violations.Count);
        Assert.Contains(linkedReport.Violations, v => v.NodeId == "Dapper::Dapper.SqlMapper" && v.Message.Contains("Dapper::Dapper.SqlMapper", StringComparison.Ordinal));
        Assert.Contains(linkedReport.Violations, v => v.NodeId == "Dapper.StrongName::Dapper.SqlMapper" && v.Message.Contains("Dapper.StrongName::Dapper.SqlMapper", StringComparison.Ordinal));

        // Partial vacuous boundary rule: Domain + Infrastructure exist (CLEAN-001 matches), Application missing (CLEAN-002 has 0 source symbols)
        var partialGraph = new CodeGraph(
            "/repo",
            [
                MakeType("Bot.Domain.ChatMessage", "Bot.Domain", "Bot.Domain"),
                MakeType("Bot.Infrastructure.BotDb", "Bot.Infrastructure", "Bot.Infrastructure")
            ],
            [
                new DependencyEdge("Bot.Infrastructure.BotDb", "Bot.Domain.ChatMessage", DependencyKind.MethodCall)
            ]);

        var partialReport = service.CheckRules(partialGraph, ArchitecturePresets.CreateRules("clean-architecture", "Bot"));
        Assert.NotNull(partialReport.Note);
        Assert.Contains("CLEAN-002", partialReport.Note!, StringComparison.Ordinal);
        Assert.Contains("matched 0 source symbols", partialReport.Note!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HtmlReportGenerator_PreventsAnalyzerDoubleCounting_AndOmitsAllBlankPeakMethodColumn()
    {
        var graph = new CodeGraph(
            "/repo",
            [
                MakeType("App.Domain.Order", "App.Domain", "App", cog: 45, metadata: new Dictionary<string, string>
                {
                    ["maxMethodComplexity"] = "20",
                    ["maxMethodCognitiveComplexity"] = "45",
                    ["peakCognitiveMethod"] = "CalculateTotals"
                })
            ],
            [],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = [
                    new AnalyzerDiagnostic("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream", new SourceLocation("Order.cs", 20), "App"),
                    new AnalyzerDiagnostic("CA2213", "Disposable fields", "Usage", RuleSeverity.Error, "Dispose field", new SourceLocation("Order.cs", 30), "App")
                ],
                AnalyzersLoadedCount = 2
            }
        );

        var snap = new ArchitectureSnapshot("snap-1", "/repo/App.slnx", DateTimeOffset.UtcNow, graph);
        var rules = new IArchitectureRule[]
        {
            new MaxMetricRule("CLEAN-006", "Cognitive", "Keep <= 30", RuleSeverity.Warning, "max_method_cognitive_complexity", 30)
        };
        // Simulate a RuleCheckReport produced with includeAnalyzerDiagnostics: true
        var mergedRulesReport = new ArchitectureAnalyzerService().CheckRules(graph, rules, includeAnalyzerDiagnostics: true);
        Assert.Equal(3, mergedRulesReport.TotalViolations); // 1 arch warning + 2 analyzer violations

        var html = HtmlReportGenerator.Generate(snap, mergedRulesReport);

        // Rule Check section & KPI cards must count ONLY the 1 architecture rule warning (0 errors, 1 warning), NOT 3!
        Assert.Contains("Architecture Rule Check (1 rules: 0 errors, 1 warnings)", html);
        Assert.Contains("<div class=\"kpi-val\">0</div><div class=\"kpi-label\">Rule Errors</div>", html);
        Assert.Contains("<div class=\"kpi-val\">1</div><div class=\"kpi-label\">Rule Warnings</div>", html);
        Assert.Contains("Roslyn Analyzers (2 diagnostics:", html);
        Assert.Contains("Peak Method", html);
        Assert.Contains("CalculateTotals", html);

        // IL-like graph with NO peak method names -> Peak Method column omitted completely
        var ilGraph = new CodeGraph(
            "/repo",
            [
                MakeType("App.IlType", "App", "App", cc: 15, cog: 0, metadata: new Dictionary<string, string> { ["maxMethodComplexity"] = "15" })
            ],
            [],
            new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("il", 1, 1, 0, false, Approximate: true)
            }
        );
        var ilSnap = new ArchitectureSnapshot("snap-il", "/repo/App.dll", DateTimeOffset.UtcNow, ilGraph);
        var ilHtml = HtmlReportGenerator.Generate(ilSnap);

        Assert.DoesNotContain(">Peak Method<", ilHtml);
    }

    [Fact]
    public void SarifExporter_ProducesUniquePartialFingerprints_ForSameFileDiagnosticsAndLinkedProjects()
    {
        var violations = new List<RuleViolation>
        {
            new("LIB-002", "Keep methods readable", RuleSeverity.Warning,
                "Metric 'max_method_cognitive_complexity' on 'Dapper::Dapper.SqlMapper' is 50, exceeding threshold 30.",
                NodeId: "Dapper::Dapper.SqlMapper",
                Location: new SourceLocation("Dapper/SqlMapper.cs", 100, 1),
                Details: new Dictionary<string, string> { ["project"] = "Dapper" }),
            new("LIB-002", "Keep methods readable", RuleSeverity.Warning,
                "Metric 'max_method_cognitive_complexity' on 'Dapper.StrongName::Dapper.SqlMapper' is 50, exceeding threshold 30.",
                NodeId: "Dapper.StrongName::Dapper.SqlMapper",
                Location: new SourceLocation("Dapper/SqlMapper.cs", 100, 1),
                Details: new Dictionary<string, string> { ["project"] = "Dapper.StrongName" })
        };

        var diagnostics = new List<AnalyzerDiagnostic>
        {
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose object A", new SourceLocation("Program.cs", 98, 9), "App"),
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose object B", new SourceLocation("Program.cs", 99, 9), "App"),
            new("CA1506", "Excessive class coupling", "Maintainability", RuleSeverity.Warning, "'Program' is coupled with 96 types", new SourceLocation("Program.cs", 1, 1), "App"),
            new("CA1506", "Excessive class coupling", "Maintainability", RuleSeverity.Warning, "'<Main>$' is coupled with 82 types", new SourceLocation("Program.cs", 1, 1), "App")
        };

        var sarif = SarifExporter.Export(violations, diagnostics);
        using var doc = JsonDocument.Parse(sarif);
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToList();

        Assert.Equal(6, results.Count);

        var fingerprints = results
            .Select(r => r.GetProperty("partialFingerprints").GetProperty("archlens/v1").GetString()!)
            .ToList();
        Assert.Equal(6, fingerprints.Distinct(StringComparer.Ordinal).Count());
        Assert.All(fingerprints, fp => Assert.Equal(16, fp.Length));

        var libResults = results.Where(r => r.GetProperty("ruleId").GetString() == "LIB-002").ToList();
        Assert.Equal(2, libResults.Count);
        var projects = libResults.Select(r => r.GetProperty("properties").GetProperty("project").GetString()!).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["Dapper", "Dapper.StrongName"], projects.OrderBy(p => p, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void ImpactAnalyzer_SortsTopDirectDependentsByCouplingWeight_AndDisambiguatesLinkedProjects()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("App.Core", "App", "App"),
            MakeType("App.ALeaf01", "App", "App"),
            MakeType("App.ALeaf02", "App", "App"),
            MakeType("App.ALeaf03", "App", "App"),
            MakeType("App.ALeaf04", "App", "App"),
            MakeType("App.ALeaf05", "App", "App"),
            MakeType("App.YHeavyLeaf", "App", "App"),
            MakeType("App.ZHubConsumer", "App", "App"),
            MakeType("App.Caller1", "App", "App"),
            MakeType("App.Caller2", "App", "App"),
            MakeType("App.Caller3", "App", "App"),
            MakeType("App.ExtraDep1", "App", "App"),
            MakeType("App.ExtraDep2", "App", "App"),
            MakeType("App.ExtraDep3", "App", "App")
        };

        var edges = new List<DependencyEdge>
        {
            new("App.ALeaf01", "App.Core", DependencyKind.MethodCall),
            new("App.ALeaf02", "App.Core", DependencyKind.MethodCall),
            new("App.ALeaf03", "App.Core", DependencyKind.MethodCall),
            new("App.ALeaf04", "App.Core", DependencyKind.MethodCall),
            new("App.ALeaf05", "App.Core", DependencyKind.MethodCall),
            new("App.YHeavyLeaf", "App.Core", DependencyKind.MethodCall),
            new("App.ZHubConsumer", "App.Core", DependencyKind.MethodCall),
            // ZHubConsumer has 3 incoming callers (highest fan-in!)
            new("App.Caller1", "App.ZHubConsumer", DependencyKind.MethodCall),
            new("App.Caller2", "App.ZHubConsumer", DependencyKind.MethodCall),
            new("App.Caller3", "App.ZHubConsumer", DependencyKind.MethodCall),
            // YHeavyLeaf has 0 incoming callers but 4 outgoing deps (higher coupling than ALeaf01..05)
            new("App.YHeavyLeaf", "App.ExtraDep1", DependencyKind.MethodCall),
            new("App.YHeavyLeaf", "App.ExtraDep2", DependencyKind.MethodCall),
            new("App.YHeavyLeaf", "App.ExtraDep3", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph("C:/repo", nodes, edges);
        var impact = ImpactAnalyzer.Analyze(graph, nodes[0], maxItems: 3);

        Assert.True(impact.Truncated);
        Assert.NotNull(impact.TopDirectDependents);
        Assert.Equal(5, impact.TopDirectDependents!.Count);
        Assert.Equal("App.ZHubConsumer", impact.TopDirectDependents[0].NodeId);
        Assert.Equal("App.YHeavyLeaf", impact.TopDirectDependents[1].NodeId);
        Assert.Equal("App.ALeaf01", impact.TopDirectDependents[2].NodeId);

        // Linked-source project disambiguation
        var dapperTarget = MakeType("Dapper::Dapper.SqlMapper", "Dapper", "Dapper", fullName: "Dapper.SqlMapper");
        var dapperStrong = MakeType("Dapper.StrongName::Dapper.SqlMapper", "Dapper", "Dapper.StrongName", fullName: "Dapper.SqlMapper");
        var dapperConsumer = MakeType("Dapper::Dapper.CommandDefinition", "Dapper", "Dapper", fullName: "Dapper.CommandDefinition");
        var strongConsumer = MakeType("Dapper.StrongName::Dapper.CommandDefinition", "Dapper", "Dapper.StrongName", fullName: "Dapper.CommandDefinition");

        var linkedGraph = new CodeGraph(
            "C:/repo",
            [dapperTarget, dapperStrong, dapperConsumer, strongConsumer],
            [
                new DependencyEdge(dapperConsumer.Id, dapperTarget.Id, DependencyKind.MethodCall),
                new DependencyEdge(strongConsumer.Id, dapperStrong.Id, DependencyKind.MethodCall)
            ]);

        var linkedImpact = ImpactAnalyzer.Analyze(linkedGraph, dapperTarget);
        Assert.Equal("Dapper::Dapper.SqlMapper", linkedImpact.TargetFullName);
        Assert.Single(linkedImpact.ImpactedNodes);
        Assert.Equal("Dapper::Dapper.CommandDefinition", linkedImpact.ImpactedNodes[0].FullName);
    }
}

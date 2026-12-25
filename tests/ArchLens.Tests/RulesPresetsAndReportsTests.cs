using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using Xunit;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Tests;

public sealed class RulesPresetsAndReportsTests
{
    private static CodeNode MakeType(
        string fullName,
        string ns,
        string project,
        ModelTypeKind typeKind = ModelTypeKind.Class,
        int lineCount = 40,
        int cc = 5,
        int cognitive = 5,
        int lcom4 = 1,
        int ctorParams = 2,
        SourceLocation? location = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        AccessibilityKind accessibility = AccessibilityKind.Public)
    {
        var shortName = fullName.Contains('.') ? fullName[(fullName.LastIndexOf('.') + 1)..] : fullName;
        var meta = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        meta.TryAdd("maxMethodComplexity", cc.ToString());
        meta.TryAdd("maxMethodCognitiveComplexity", cognitive.ToString());

        return new CodeNode(
            fullName,
            shortName,
            fullName,
            NodeKind.Type,
            project)
        {
            Namespace = ns,
            TypeKind = typeKind,
            Accessibility = accessibility,
            Location = location ?? new SourceLocation($"{project}/{shortName}.cs", 10, 1),
            LineCount = lineCount,
            CyclomaticComplexity = cc,
            ConstructorParameterCount = ctorParams,
            Metadata = meta,
            CognitiveComplexity = cognitive,
            Lcom4 = lcom4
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
    public void Presets_CalibratedThresholds_AndExpandedLayerAliases_AvoidFalsePositives()
    {
        var nodes = new List<CodeNode>
        {
            // Healthy types within calibrated v0.16 baselines (cog=28 <= 30, lcom4=3 <= 3, ctor=8 <= 8)
            MakeType("MyApp.Core.Order", "MyApp.Core", "Core", cognitive: 28, lcom4: 3, ctorParams: 8),
            // Exceeding calibrated thresholds (cog=31 > 30, lcom4=4 > 3, ctor=9 > 8)
            MakeType("MyApp.Entities.ComplexEntity", "MyApp.Entities", "Core", cognitive: 31, lcom4: 4, ctorParams: 9),
            // Application sub-namespace 'Models' must NOT be misclassified as Domain
            MakeType("MyApp.Application.Common.Models.LookupDto", "MyApp.Application.Common.Models", "App"),
            MakeType("MyApp.Application.TodoItems.TodoItemDto", "MyApp.Application.TodoItems", "App"),
            // Expanded aliases: UseCases (Application), Data (Infrastructure), Bot (Presentation)
            MakeType("MyApp.UseCases.CreateOrder", "MyApp.UseCases", "App"),
            MakeType("MyApp.Data.OrderRepository", "MyApp.Data", "Data"),
            MakeType("MyApp.Bot.TelegramHandler", "MyApp.Bot", "Bot")
        };

        var edges = new List<DependencyEdge>
        {
            // Valid: Application.Common.Models -> Application.TodoItems (must NOT trigger CLEAN-001!)
            new("MyApp.Application.Common.Models.LookupDto", "MyApp.Application.TodoItems.TodoItemDto", DependencyKind.TypeReference),
            // Violation CLEAN-001: Domain (Core) -> Infrastructure (Data)
            new("MyApp.Core.Order", "MyApp.Data.OrderRepository", DependencyKind.FieldOrProperty),
            // Violation CLEAN-002: Application (UseCases) -> Presentation (Bot)
            new("MyApp.UseCases.CreateOrder", "MyApp.Bot.TelegramHandler", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph("/repo", nodes, edges);
        var analyzer = new ArchitectureAnalyzerService();

        var cleanReport = analyzer.CheckRules(graph, ArchitecturePresets.CreateRules("clean-architecture"));
        Assert.DoesNotContain(cleanReport.Violations, v => v.RuleId == "CLEAN-006" && v.NodeId == "MyApp.Core.Order");
        Assert.DoesNotContain(cleanReport.Violations, v => v.RuleId == "CLEAN-007" && v.NodeId == "MyApp.Core.Order");
        Assert.Contains(cleanReport.Violations, v => v.RuleId == "CLEAN-006" && v.NodeId == "MyApp.Entities.ComplexEntity");
        Assert.Contains(cleanReport.Violations, v => v.RuleId == "CLEAN-007" && v.NodeId == "MyApp.Entities.ComplexEntity");
        Assert.Contains(cleanReport.Violations, v => v.RuleId == "CLEAN-001" && v.NodeId == "MyApp.Core.Order" && v.TargetNodeId == "MyApp.Data.OrderRepository");
        Assert.DoesNotContain(cleanReport.Violations, v => v.RuleId == "CLEAN-001" && v.NodeId == "MyApp.Application.Common.Models.LookupDto");
        Assert.Contains(cleanReport.Violations, v => v.RuleId == "CLEAN-002" && v.NodeId == "MyApp.UseCases.CreateOrder" && v.TargetNodeId == "MyApp.Bot.TelegramHandler");

        // Rootless 'App.Application -> App.Domain' must NOT falsely fire CLEAN-002 even though Presentation includes 'App'
        var appRootGraph = new CodeGraph(
            "/repo",
            [
                MakeType("App.Domain.Order", "App.Domain", "Domain"),
                MakeType("App.Application.OrderService", "App.Application", "Application")
            ],
            [
                new DependencyEdge("App.Application.OrderService", "App.Domain.Order", DependencyKind.MethodCall)
            ]);
        var appRootReport = analyzer.CheckRules(appRootGraph, ArchitecturePresets.CreateRules("clean-architecture"));
        Assert.DoesNotContain(appRootReport.Violations, v => v.RuleId == "CLEAN-002");

        // DDD calibrated thresholds: LCOM4 <= 3, ctor <= 8
        var dddReport = analyzer.CheckRules(graph, ArchitecturePresets.CreateRules("ddd"));
        Assert.DoesNotContain(dddReport.Violations, v => v.RuleId == "DDD-005" && v.NodeId == "MyApp.Core.Order");
        Assert.DoesNotContain(dddReport.Violations, v => v.RuleId == "DDD-006" && v.NodeId == "MyApp.Core.Order");
        Assert.Contains(dddReport.Violations, v => v.RuleId == "DDD-005" && v.NodeId == "MyApp.Entities.ComplexEntity");
        Assert.Contains(dddReport.Violations, v => v.RuleId == "DDD-006" && v.NodeId == "MyApp.Entities.ComplexEntity");
    }

    [Fact]
    public void VerticalSlice_SupportsPagesAndEndpoints_AndScopesVsa006ToHandlers()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("ContosoUniversity.Pages.Courses.EditModel", "ContosoUniversity.Pages.Courses", "Web", cognitive: 35),
            MakeType("ContosoUniversity.Pages.Departments.DepartmentInternal", "ContosoUniversity.Pages.Departments", "Web"),
            MakeType("ContosoUniversity.Endpoints.Students.CreateEndpoint", "ContosoUniversity.Endpoints.Students", "Web"),
            MakeType("ContosoUniversity.Endpoints.Instructors.InternalHelper", "ContosoUniversity.Endpoints.Instructors", "Web"),
            // Unrelated infrastructure class with high cognitive complexity — VSA-006 must NOT flag it!
            MakeType("ContosoUniversity.Infrastructure.HttpRetryPolicy", "ContosoUniversity.Infrastructure", "Web", cognitive: 45),
            // Parent-child namespace cycle (should be suppressed by VSA-004)
            MakeType("ContosoUniversity.Infrastructure.RootUtil", "ContosoUniversity.Infrastructure", "Web"),
            MakeType("ContosoUniversity.Infrastructure.Tags.TagHelper", "ContosoUniversity.Infrastructure.Tags", "Web")
        };

        var edges = new List<DependencyEdge>
        {
            new("ContosoUniversity.Pages.Courses.EditModel", "ContosoUniversity.Pages.Departments.DepartmentInternal", DependencyKind.MethodCall),
            new("ContosoUniversity.Endpoints.Students.CreateEndpoint", "ContosoUniversity.Endpoints.Instructors.InternalHelper", DependencyKind.MethodCall),
            new("ContosoUniversity.Infrastructure.RootUtil", "ContosoUniversity.Infrastructure.Tags.TagHelper", DependencyKind.MethodCall),
            new("ContosoUniversity.Infrastructure.Tags.TagHelper", "ContosoUniversity.Infrastructure.RootUtil", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph("/repo", nodes, edges);
        var rules = ArchitecturePresets.CreateRules("vertical-slice", "ContosoUniversity");
        var report = new ArchitectureAnalyzerService().CheckRules(graph, rules);

        // VSA-001 fires on both Pages and Endpoints cross-slice dependencies
        Assert.Contains(report.Violations, v => v.RuleId == "VSA-001" && v.NodeId == "ContosoUniversity.Pages.Courses.EditModel");
        Assert.Contains(report.Violations, v => v.RuleId == "VSA-001" && v.NodeId == "ContosoUniversity.Endpoints.Students.CreateEndpoint");

        // VSA-006 fires on Pages handler (35 > 30) and skips Infrastructure.HttpRetryPolicy (45)
        Assert.Contains(report.Violations, v => v.RuleId == "VSA-006" && v.NodeId == "ContosoUniversity.Pages.Courses.EditModel");
        Assert.DoesNotContain(report.Violations, v => v.RuleId == "VSA-006" && v.NodeId == "ContosoUniversity.Infrastructure.HttpRetryPolicy");

        // VSA-004 excludes parent-child namespace cycles
        Assert.DoesNotContain(report.Violations, v => v.RuleId == "VSA-004");
        Assert.All(rules.OfType<NoCyclesRule>(), r => Assert.True(r.ExcludeParentChild));
        Assert.All(ArchitecturePresets.CreateRules("modular-monolith").OfType<NoCyclesRule>(), r => Assert.True(r.ExcludeParentChild));
        Assert.All(ArchitecturePresets.CreateRules("ddd").OfType<NoCyclesRule>(), r => Assert.True(r.ExcludeParentChild));
    }

    [Fact]
    public void LibraryPreset_RegisteredAndEnforcesAllFiveRules()
    {
        Assert.True(ArchitecturePresets.TryResolvePresetId("library", out var libId));
        Assert.Equal("library", libId);
        Assert.True(ArchitecturePresets.TryResolvePresetId("lib", out var aliasId));
        Assert.Equal("library", aliasId);
        Assert.Contains(ArchitecturePresets.All, p => p.Id == "library");

        var template = ArchitecturePresets.GenerateYamlTemplate("library", "MyLib");
        var parsedFromTemplate = new YamlRuleSetProvider().ParseYaml(template);
        Assert.Equal(5, parsedFromTemplate.Count);

        var nodes = new List<CodeNode>
        {
            MakeType("MyLib.Alpha.Runner", "MyLib.Alpha", "MyLib", cognitive: 35, lcom4: 4),
            MakeType("MyLib.Beta.Helper", "MyLib.Beta", "MyLib"),
            MakeType("MyLib.Core.BadInterface", "MyLib.Core", "MyLib", typeKind: ModelTypeKind.Interface),
            MakeType("MyLib.Core.MegaClass", "MyLib.Core", "MyLib", lineCount: 700, cc: 95, cognitive: 20, lcom4: 1)
        };
        // Give MegaClass > 25 efferent coupling targets to trigger LIB-003 (god_class 600/80/25/3)
        var edges = new List<DependencyEdge>
        {
            new("MyLib.Alpha.Runner", "MyLib.Beta.Helper", DependencyKind.MethodCall),
            new("MyLib.Beta.Helper", "MyLib.Alpha.Runner", DependencyKind.MethodCall)
        };
        for (var i = 0; i < 26; i++)
        {
            var depName = $"MyLib.Deps.Dep{i}";
            nodes.Add(MakeType(depName, "MyLib.Deps", "MyLib"));
            edges.Add(new DependencyEdge("MyLib.Core.MegaClass", depName, DependencyKind.TypeReference));
        }

        var graph = new CodeGraph("/repo", nodes, edges);
        var report = new ArchitectureAnalyzerService().CheckRules(graph, ArchitecturePresets.CreateRules("library", "MyLib"));

        Assert.Contains(report.Violations, v => v.RuleId == "LIB-001");
        Assert.Contains(report.Violations, v => v.RuleId == "LIB-002" && v.NodeId == "MyLib.Alpha.Runner");
        Assert.Contains(report.Violations, v => v.RuleId == "LIB-003" && v.NodeId == "MyLib.Core.MegaClass");
        Assert.Contains(report.Violations, v => v.RuleId == "LIB-004" && v.NodeId == "MyLib.Alpha.Runner");
        Assert.Contains(report.Violations, v => v.RuleId == "LIB-005" && v.NodeId == "MyLib.Core.BadInterface");
    }

    [Fact]
    public void TopologyInferrer_DetectsArchetypes_VendoredExcludes_Thresholds_AndValidYaml()
    {
        var yamlProvider = new YamlRuleSetProvider();
        var analyzer = new ArchitectureAnalyzerService();

        // 1. Class library + sandbox EXE -> "library"
        var libGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("MySdk", "src/MySdk/MySdk.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("SandboxApp", "sandbox/SandboxApp/SandboxApp.csproj", "ConsoleApplication"),
                MakeType("MySdk.Client", "MySdk", "MySdk", cognitive: 42),
                MakeType("MySdk.Options", "MySdk", "MySdk", cognitive: 10),
                MakeType("SandboxApp.Program", "SandboxApp", "SandboxApp")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("MySdk", "src/MySdk/MySdk.csproj", "net10.0", [], [], 2, 2),
                    new ProjectInfo("SandboxApp", "sandbox/SandboxApp/SandboxApp.csproj", "net10.0", ["MySdk"], [], 1, 1)
                ]
            }
        );
        var libSuggestion = analyzer.SuggestConfig(libGraph);
        Assert.Equal("library", libSuggestion.RecommendedPreset);
        Assert.Equal("MySdk", libSuggestion.RootNamespace);
        Assert.Equal(45, libSuggestion.SuggestedCognitiveThreshold); // RoundUpTo5(42) = 45
        Assert.Equal(3, libSuggestion.SuggestedLcom4Threshold);
        Assert.Equal(8, libSuggestion.SuggestedConstructorParamsThreshold);
        Assert.NotEmpty(yamlProvider.ParseYaml(libSuggestion.Yaml));

        // 2. Vertical Slice Razor Pages -> "vertical-slice"
        var vsaGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("ContosoUniversity", "ContosoUniversity/ContosoUniversity.csproj", "ConsoleApplication"),
                MakeType("ContosoUniversity.Pages.Courses.IndexModel", "ContosoUniversity.Pages.Courses", "ContosoUniversity"),
                MakeType("ContosoUniversity.Pages.Departments.IndexModel", "ContosoUniversity.Pages.Departments", "ContosoUniversity")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("ContosoUniversity", "ContosoUniversity/ContosoUniversity.csproj", "net10.0", [], ["Microsoft.AspNetCore.App"], 2, 2)]
            }
        );
        var vsaSuggestion = ArchitectureTopologyInferrer.Infer(vsaGraph);
        Assert.Equal("vertical-slice", vsaSuggestion.RecommendedPreset);
        Assert.NotEmpty(yamlProvider.ParseYaml(vsaSuggestion.Yaml));

        // 3. Modular Monolith -> "modular-monolith"
        var modGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("Shop.Host", "src/Shop.Host/Shop.Host.csproj", "ConsoleApplication"),
                MakeType("Shop.Modules.Orders.OrderService", "Shop.Modules.Orders", "Shop.Host"),
                MakeType("Shop.Modules.Billing.BillingService", "Shop.Modules.Billing", "Shop.Host")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("Shop.Host", "src/Shop.Host/Shop.Host.csproj", "net10.0", [], [], 2, 2)]
            }
        );
        var modSuggestion = ArchitectureTopologyInferrer.Infer(modGraph);
        Assert.Equal("modular-monolith", modSuggestion.RecommendedPreset);
        Assert.NotEmpty(yamlProvider.ParseYaml(modSuggestion.Yaml));

        // 4. Layered app with custom layer names + vendored project -> "clean-architecture" + layers + exclude
        var botGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("PoliticalBot.App", "src/PoliticalBot.App/PoliticalBot.App.csproj", "ConsoleApplication"),
                MakeProjectNode("PoliticalBot.Data", "src/PoliticalBot.Data/PoliticalBot.Data.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("PoliticalBot.Llm", "src/PoliticalBot.Llm/PoliticalBot.Llm.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("PoliticalBot.SharedKernel", "src/PoliticalBot.SharedKernel/PoliticalBot.SharedKernel.csproj", "DynamicallyLinkedLibrary"),
                MakeProjectNode("Dream.OpenRouter", "vendor/Dream.OpenRouter/Dream.OpenRouter.csproj", "DynamicallyLinkedLibrary"),
                MakeType("PoliticalBot.App.Program", "PoliticalBot.App", "PoliticalBot.App"),
                MakeType("PoliticalBot.Data.BotDb", "PoliticalBot.Data", "PoliticalBot.Data"),
                MakeType("PoliticalBot.Llm.Client", "PoliticalBot.Llm", "PoliticalBot.Llm"),
                MakeType("PoliticalBot.SharedKernel.Entity", "PoliticalBot.SharedKernel", "PoliticalBot.SharedKernel"),
                MakeType("Dream.OpenRouter.OpenRouterClient", "Dream.OpenRouter", "Dream.OpenRouter")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("PoliticalBot.App", "src/PoliticalBot.App/PoliticalBot.App.csproj", "net10.0", ["PoliticalBot.Data", "PoliticalBot.Llm", "PoliticalBot.SharedKernel"], [], 1, 1),
                    new ProjectInfo("PoliticalBot.Data", "src/PoliticalBot.Data/PoliticalBot.Data.csproj", "net10.0", ["PoliticalBot.SharedKernel"], ["Microsoft.EntityFrameworkCore"], 1, 1),
                    new ProjectInfo("PoliticalBot.Llm", "src/PoliticalBot.Llm/PoliticalBot.Llm.csproj", "net10.0", ["PoliticalBot.SharedKernel", "Dream.OpenRouter"], [], 1, 1),
                    new ProjectInfo("PoliticalBot.SharedKernel", "src/PoliticalBot.SharedKernel/PoliticalBot.SharedKernel.csproj", "net10.0", [], [], 1, 1),
                    new ProjectInfo("Dream.OpenRouter", "vendor/Dream.OpenRouter/Dream.OpenRouter.csproj", "net10.0", [], [], 1, 1)
                ]
            }
        );
        var botSuggestion = ArchitectureTopologyInferrer.Infer(botGraph);
        Assert.Equal("clean-architecture", botSuggestion.RecommendedPreset);
        Assert.Equal("PoliticalBot", botSuggestion.RootNamespace);
        Assert.Contains("Dream.OpenRouter.*", botSuggestion.ExcludePatterns);
        Assert.True(botSuggestion.Layers.ContainsKey("presentation"));
        Assert.True(botSuggestion.Layers.ContainsKey("infrastructure"));
        Assert.True(botSuggestion.Layers.ContainsKey("domain"));
        Assert.NotEmpty(yamlProvider.ParseYaml(botSuggestion.Yaml));

        // 5. Small flat single-project utility app -> "minimal"
        var flatGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("Feedback", "Feedback.csproj", "ConsoleApplication"),
                MakeType("Feedback.Program", "Feedback", "Feedback"),
                MakeType("Feedback.IntakeStore", "Feedback", "Feedback")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("Feedback", "Feedback.csproj", "net10.0", [], [], 2, 2)]
            }
        );
        var flatSuggestion = ArchitectureTopologyInferrer.Infer(flatGraph);
        Assert.Equal("minimal", flatSuggestion.RecommendedPreset);
        Assert.NotEmpty(yamlProvider.ParseYaml(flatSuggestion.Yaml));

        // 6. Vacuous boundary advisory in CheckRules surfaces concrete inferred preset/layers
        var vacuousReport = analyzer.CheckRules(flatGraph, ArchitecturePresets.CreateRules("clean-architecture"));
        Assert.NotNull(vacuousReport.Note);
        Assert.Contains("Suggested preset: 'minimal'", vacuousReport.Note!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void YamlRuleSetProvider_AcceptsScalarLists_LayerAliases_AndCustomLayerKeys()
    {
        var provider = new YamlRuleSetProvider();

        var yaml = """
            version: 1
            preset: clean-architecture
            root_namespace: MyApp
            layers:
              core: "MyApp.Kernel.*"
              app: ["MyApp.Workflows.*"]
              infra: "MyApp.Postgres.*"
              data: ["MyApp.Redis.*"]
              ui: "MyApp.Blazor.*"
              telemetry: ["MyApp.Telemetry.*"]
            rules:
              - id: R-FORBID
                type: forbid_dependency
                from: "MyApp.Kernel.*"
                to: "MyApp.Telemetry.*"
                exclude_from: "MyApp.Kernel.Bootstrap.*"
                from_projects: "KernelProj"
                to_projects: "TelemetryProj"
                exclude_from_projects: "LegacyProj"
              - id: R-ALLOW
                type: allow_only_dependencies
                from: "MyApp.Workflows.*"
                allow: "MyApp.Kernel.*"
            """;

        var rules = provider.ParseYaml(yaml);
        Assert.Contains(rules, r => r.Id == "R-FORBID");
        Assert.Contains(rules, r => r.Id == "R-ALLOW");

        // Verify alias layer mappings actually wired into CLEAN-001 (core -> infra/data/ui)
        var graph = new CodeGraph(
            "/repo",
            [
                MakeType("MyApp.Kernel.Order", "MyApp.Kernel", "KernelProj"),
                MakeType("MyApp.Postgres.Db", "MyApp.Postgres", "InfraProj"),
                MakeType("MyApp.Redis.Cache", "MyApp.Redis", "InfraProj"),
                MakeType("MyApp.Blazor.Page", "MyApp.Blazor", "UiProj"),
                MakeType("MyApp.Telemetry.Tracer", "MyApp.Telemetry", "TelemetryProj")
            ],
            [
                new DependencyEdge("MyApp.Kernel.Order", "MyApp.Postgres.Db", DependencyKind.MethodCall),
                new DependencyEdge("MyApp.Kernel.Order", "MyApp.Redis.Cache", DependencyKind.MethodCall),
                new DependencyEdge("MyApp.Kernel.Order", "MyApp.Blazor.Page", DependencyKind.MethodCall),
                new DependencyEdge("MyApp.Kernel.Order", "MyApp.Telemetry.Tracer", DependencyKind.MethodCall)
            ]);
        var report = new ArchitectureAnalyzerService().CheckRules(graph, rules);
        Assert.Contains(report.Violations, v => v.RuleId == "CLEAN-001" && v.TargetNodeId == "MyApp.Postgres.Db");
        Assert.Contains(report.Violations, v => v.RuleId == "CLEAN-001" && v.TargetNodeId == "MyApp.Redis.Cache");
        Assert.Contains(report.Violations, v => v.RuleId == "CLEAN-001" && v.TargetNodeId == "MyApp.Blazor.Page");
        Assert.Contains(report.Violations, v => v.RuleId == "R-FORBID" && v.TargetNodeId == "MyApp.Telemetry.Tracer");
    }

    [Fact]
    public void AnalyzersOverhaul_ComputesRuleSummary_Breakdowns_ArchitecturalProfile_ExcludeRules_AndMaxPerRule()
    {
        var diagnostics = new List<AnalyzerDiagnostic>
        {
            new("CA1068", "CancellationToken last", "Design", RuleSeverity.Info, "Move CT", new SourceLocation("A.cs", 10), "ProjA"),
            new("CA1068", "CancellationToken last", "Design", RuleSeverity.Info, "Move CT", new SourceLocation("B.cs", 20), "ProjA"),
            new("CA1848", "LoggerMessage delegates", "Performance", RuleSeverity.Info, "Use LoggerMessage", new SourceLocation("C.cs", 30), "ProjB"),
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream 1", new SourceLocation("A.cs", 40), "ProjA"),
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream 2", new SourceLocation("B.cs", 50), "ProjB"),
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream 3", new SourceLocation("C.cs", 60), "ProjB"),
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream 4", new SourceLocation("D.cs", 70), "ProjC"),
            new("CA2213", "Disposable fields", "Usage", RuleSeverity.Error, "Dispose field", new SourceLocation("A.cs", 80), "ProjA")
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

        // 1. Default report computes RuleSummary, ByCategory, ByProject
        var full = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"], maxPerRule: 2);
        Assert.Equal(8, full.TotalDiagnostics);
        Assert.NotNull(full.RuleSummary);
        Assert.Equal("CA2213", full.RuleSummary![0].Id); // Error first
        Assert.Equal("CA2000", full.RuleSummary[1].Id);  // Warning second
        Assert.Equal(4, full.RuleSummary[1].Count);      // Full count despite maxPerRule=2!
        Assert.Equal(3, full.RuleSummary[1].ProjectCount);
        Assert.Equal(3, full.RuleSummary[1].SampleLocations.Count); // Up to 3 sample locations
        Assert.Equal(2, full.Diagnostics.Count(d => d.Id == "CA2000")); // Capped by maxPerRule=2
        Assert.True(full.Truncated);
        Assert.Equal(4, full.ByCategory!["Reliability"]);
        Assert.Equal(4, full.ByProject!["ProjA"]);

        // 2. Architectural profile keeps curated CA2000/CA2213 and excludes noisy CA1068/CA1848
        var arch = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"], profile: "architectural");
        Assert.Equal("architectural", arch.Profile);
        Assert.Equal(5, arch.TotalDiagnostics);
        Assert.DoesNotContain(arch.Diagnostics, d => d.Id is "CA1068" or "CA1848");
        Assert.Contains(arch.Diagnostics, d => d.Id == "CA2000");
        Assert.Contains(arch.Diagnostics, d => d.Id == "CA2213");

        // 3. Explicit filterPattern still allows inspecting a noisy rule under architectural profile
        var explicitNoisy = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"], filterPattern: "CA1068", profile: "architectural");
        Assert.Equal(2, explicitNoisy.TotalDiagnostics);

        // 4. excludeRules filters case-insensitively
        var excluded = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"], excludeRules: new HashSet<string> { "ca2000" });
        Assert.DoesNotContain(excluded.Diagnostics, d => d.Id == "CA2000");
        Assert.Equal(4, excluded.TotalDiagnostics);
    }

    [Fact]
    public void DiffSnapshots_ComputesComplexityCognitiveDeadCodeDeltas_AndBaselineSource()
    {
        var baseGraph = new CodeGraph(
            "/repo",
            [
                MakeType("App.Program", "App", "App", cc: 5, cognitive: 4, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
                MakeType("App.Used", "App", "App", cc: 10, cognitive: 8)
            ],
            [new DependencyEdge("App.Program", "App.Used", DependencyKind.MethodCall)]);

        var currGraph = new CodeGraph(
            "/repo",
            [
                MakeType("App.Program", "App", "App", cc: 5, cognitive: 4, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
                MakeType("App.Used", "App", "App", cc: 17, cognitive: 15),
                MakeType("App.Orphan", "App", "App", cc: 3, cognitive: 2, accessibility: AccessibilityKind.Internal)
            ],
            [new DependencyEdge("App.Program", "App.Used", DependencyKind.MethodCall)]);

        var baseSnap = new ArchitectureSnapshot("s1", "/repo", DateTimeOffset.UtcNow.AddMinutes(-5), baseGraph);
        var currSnap = new ArchitectureSnapshot("s2", "/repo", DateTimeOffset.UtcNow, currGraph);

        var diff = new ArchitectureAnalyzerService().DiffSnapshots(baseSnap, currSnap, baselineSource: ".archlens-baseline.json");
        Assert.Equal(10, diff.TotalComplexityDelta); // (5+17+3) - (5+10) = 10
        Assert.Equal(9, diff.TotalCognitiveDelta);   // (4+15+2) - (4+8) = 9
        Assert.Equal(1, diff.DeadCodeCountDelta);    // App.Orphan added
        Assert.Equal(".archlens-baseline.json", diff.BaselineSource);
    }

    [Fact]
    public void SarifExporter_EmitsPartialFingerprints_Invocations_CycleRelatedLocations_AndSafeSrcRoot()
    {
        var cycleGraph = new CodeGraph(
            @"C:\Users\alice\source\repos\Demo",
            [
                MakeType("Demo.A.Alpha", "Demo.A", "Demo", location: new SourceLocation(@"C:\Users\alice\source\repos\Demo\src\A\Alpha.cs", 12, 5)),
                MakeType("Demo.B.Beta", "Demo.B", "Demo", location: new SourceLocation(@"C:\Users\alice\source\repos\Demo\src\B\Beta.cs", 22, 3))
            ],
            [
                new DependencyEdge("Demo.A.Alpha", "Demo.B.Beta", DependencyKind.MethodCall, new SourceLocation(@"C:\Users\alice\source\repos\Demo\src\A\Alpha.cs", 15, 9)),
                new DependencyEdge("Demo.B.Beta", "Demo.A.Alpha", DependencyKind.MethodCall, new SourceLocation(@"C:\Users\alice\source\repos\Demo\src\B\Beta.cs", 25, 9))
            ]);

        var ruleReport = new ArchitectureAnalyzerService().CheckRules(
            cycleGraph,
            [new NoCyclesRule("CYC-1", "No cycles", "Must be DAG", RuleSeverity.Error, NodeKind.Namespace)]);
        var diag = new AnalyzerDiagnostic("CA2000", "Dispose", "Reliability", RuleSeverity.Warning, "Dispose object",
            new SourceLocation(@"C:\Users\alice\source\repos\Demo\src\A\Alpha.cs", 30, 4), "Demo");

        var sarif1 = SarifExporter.Export(ruleReport.Violations, [diag], rootPath: @"C:\Users\alice\source\repos\Demo");
        var sarif2 = SarifExporter.Export(ruleReport.Violations, [diag], rootPath: @"C:\Users\alice\source\repos\Demo");

        // Never leak local user home path in originalUriBaseIds
        Assert.DoesNotContain("file:///C:/Users/alice", sarif1, StringComparison.OrdinalIgnoreCase);

        using var doc1 = JsonDocument.Parse(sarif1);
        using var doc2 = JsonDocument.Parse(sarif2);
        var run = doc1.RootElement.GetProperty("runs")[0];

        // Invocations always emitted even on successful run
        var inv = run.GetProperty("invocations")[0];
        Assert.True(inv.GetProperty("executionSuccessful").GetBoolean());

        // SRCROOT present without local absolute URI
        var srcRoot = run.GetProperty("originalUriBaseIds").GetProperty("SRCROOT");
        Assert.False(srcRoot.TryGetProperty("uri", out _));
        Assert.True(srcRoot.TryGetProperty("description", out _));

        // 100% of results have deterministic 16-hex partialFingerprints["archlens/v1"]
        var results1 = run.GetProperty("results").EnumerateArray().ToList();
        var results2 = doc2.RootElement.GetProperty("runs")[0].GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(2, results1.Count);
        for (var i = 0; i < results1.Count; i++)
        {
            var fp1 = results1[i].GetProperty("partialFingerprints").GetProperty("archlens/v1").GetString()!;
            var fp2 = results2[i].GetProperty("partialFingerprints").GetProperty("archlens/v1").GetString()!;
            Assert.Equal(16, fp1.Length);
            Assert.Equal(fp1, fp2);
        }

        // Cycle violation includes relatedLocations pointing to supporting cycle edges
        var cycleResult = results1.First(r => r.GetProperty("ruleId").GetString() == "CYC-1");
        var related = cycleResult.GetProperty("relatedLocations").EnumerateArray().ToList();
        Assert.True(related.Count >= 2);
        Assert.Contains(related, loc => loc.GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString() == "src/A/Alpha.cs");
        Assert.Contains(related, loc => loc.GetProperty("physicalLocation").GetProperty("artifactLocation").GetProperty("uri").GetString() == "src/B/Beta.cs");
    }

    [Fact]
    public void HtmlReportGenerator_RendersAllUpgradedSections_PeakMethod_BasenameHeader_AndDsmTruncation()
    {
        var graph = new CodeGraph(
            @"C:\Users\alice\source\repos\MyApp",
            [
                MakeType("MyApp.A.ServiceA", "MyApp.A", "MyApp", cognitive: 40, metadata: new Dictionary<string, string>
                {
                    ["maxMethodComplexity"] = "22",
                    ["maxMethodCognitiveComplexity"] = "40",
                    ["peakCognitiveMethodName"] = "ProcessOrdersAsync"
                }),
                MakeType("MyApp.B.ServiceB", "MyApp.B", "MyApp"),
                MakeType("MyApp.C.ServiceC", "MyApp.C", "MyApp"),
                MakeType("MyApp.A.Sub.Child", "MyApp.A.Sub", "MyApp")
            ],
            [
                new DependencyEdge("MyApp.A.ServiceA", "MyApp.B.ServiceB", DependencyKind.MethodCall),
                new DependencyEdge("MyApp.A.ServiceA", "MyApp.A.Sub.Child", DependencyKind.MethodCall),
                new DependencyEdge("MyApp.A.Sub.Child", "MyApp.A.ServiceA", DependencyKind.MethodCall)
            ],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = [
                    new AnalyzerDiagnostic("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose handle", new SourceLocation("ServiceA.cs", 12), "MyApp")
                ],
                AnalyzersLoadedCount = 2
            }
        );

        var snap = new ArchitectureSnapshot("snap-1", @"C:\Users\alice\source\repos\MyApp\MyApp.slnx", DateTimeOffset.UtcNow, graph);
        var rulesReport = new RuleCheckReport(
            RulesEvaluated: 1, TotalViolations: 0, ErrorCount: 0, WarningCount: 0, InfoCount: 0, Truncated: false, Violations: [],
            SuppressedCycles: new Dictionary<string, int> { ["parent_child"] = 1 },
            Note: "Advisory: sample rule note",
            AcknowledgedViolations: [new AcknowledgedRuleViolation(new RuleViolation("CLEAN-006", "Cog", RuleSeverity.Warning, "msg", "MyApp.A.ServiceA"), "MyApp.A.ServiceA", "Planned refactor")]);
        var diReport = new DiAnalysisReport(
            RegistrationCount: 3, CaptiveDependencyCount: 0, SingleImplementationCount: 1,
            Registrations: [], CaptiveDependencies: [],
            SingleImplementationInterfaces: [new SingleImplementationInterfaceInfo("MyApp.ISvc", "MyApp.Svc", true, 2, IsCrossProject: true)]);
        var deadReport = new DeadCodeReport(
            Scope: NodeKind.Type, TotalEvaluated: 4, EntryPointCount: 1, UnreferencedCount: 1, Truncated: false, ActiveDetectors: ["Main"],
            Candidates: [new DeadCodeCandidate("MyApp.C.ServiceC", "MyApp.C.ServiceC", NodeKind.Type, "MyApp", AccessibilityKind.Internal, "0 incoming")],
            Note: "Test-only references scanned.",
            Acknowledged: [new DeadCodeAcknowledgement("MyApp.B.ServiceB", "Invoked via reflection")],
            TestOnlyCount: 2,
            TestOnlyCandidates: [new DeadCodeCandidate("MyApp.B.ServiceB", "MyApp.B.ServiceB", NodeKind.Type, "MyApp", AccessibilityKind.Internal, "Test only")]);

        var html = HtmlReportGenerator.Generate(snap, rulesReport, diReport, deadReport, maxMatrixNodes: 2);

        // Header shows only basename, NOT local C:\Users\alice path
        Assert.Contains("MyApp.slnx", html);
        Assert.DoesNotContain(@"C:\Users\alice", html, StringComparison.OrdinalIgnoreCase);

        // New sections and notices present
        Assert.Contains("Roslyn Analyzers", html);
        Assert.Contains("Rule Summary", html);
        Assert.Contains("CA2000", html);
        Assert.Contains("Single-Implementation Interfaces", html);
        Assert.Contains("Test-only references:", html);
        Assert.Contains("Suppressed Cycles &amp; Acknowledged Findings", html);
        Assert.Contains("Planned refactor", html);
        Assert.Contains("Invoked via reflection", html);
        Assert.Contains("Advisory: sample rule note", html);
        Assert.Contains("Matrix truncated:", html);
        Assert.Contains("Peak Method", html);
        Assert.Contains("data-sort=\"num\"", html);
        Assert.Contains("position: sticky", html);
        Assert.Contains("dsm-hl", html);
    }

    [Fact]
    public void BaselineStore_WritesCompactJson_AndReadsBothCompactAndIndentedLegacyBaselines()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"archlens-v016-base-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var graph = new CodeGraph(
                tempDir,
                [MakeType("App.Order", "App", "App")],
                [],
                new CodeGraphOptions
                {
                    Projects = [new ProjectInfo("App", "App.csproj", "net10.0", [], [], 1, 1)]
                }
            );
            var snap = new ArchitectureSnapshot("snap-compact", tempDir, DateTimeOffset.UtcNow, graph);

            var compactPath = Path.Combine(tempDir, ".archlens-baseline.json");
            BaselineStore.Save(compactPath, snap);

            var compactText = File.ReadAllText(compactPath);
            Assert.DoesNotContain("\n", compactText);
            Assert.DoesNotContain("\r", compactText);

            var loadedCompact = BaselineStore.Load(compactPath);
            Assert.Equal("snap-compact", loadedCompact.SnapshotId);
            Assert.Single(loadedCompact.Graph.Nodes);

            // Re-serialize indented (legacy format) and confirm Load still reads it seamlessly
            using var doc = JsonDocument.Parse(compactText);
            var indentedText = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            Assert.True(indentedText.Length > compactText.Length);

            var legacyPath = Path.Combine(tempDir, "legacy-baseline.json");
            File.WriteAllText(legacyPath, indentedText);
            var loadedLegacy = BaselineStore.Load(legacyPath);
            Assert.Equal("snap-compact", loadedLegacy.SnapshotId);
            Assert.Single(loadedLegacy.Graph.Nodes);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}

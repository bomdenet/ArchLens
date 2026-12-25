using System.Net;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using Xunit;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Tests;

public sealed class TopologyAndSarifAnalysisTests
{
    private static CodeNode MakeType(
        string id,
        string ns,
        string project,
        ModelTypeKind typeKind = ModelTypeKind.Class,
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
            Accessibility = AccessibilityKind.Public,
            Location = new SourceLocation($"{project}/{name}.cs", 10, 1),
            LineCount = lineCount,
            CyclomaticComplexity = cc,
            Metadata = meta,
            CognitiveComplexity = cog,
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
    public void TopologyInferrer_MicrosoftProductRootAndEShopOnWeb_DetectsRootAndCleanArchitecture()
    {
        var nodes = new List<CodeNode>
        {
            MakeProjectNode("ApplicationCore", "src/ApplicationCore/ApplicationCore.csproj"),
            MakeProjectNode("Infrastructure", "src/Infrastructure/Infrastructure.csproj"),
            MakeProjectNode("Web", "src/Web/Web.csproj", "ConsoleApplication"),
            MakeProjectNode("PublicApi", "src/PublicApi/PublicApi.csproj", "ConsoleApplication"),
            MakeProjectNode("BlazorAdmin", "src/BlazorAdmin/BlazorAdmin.csproj", "ConsoleApplication"),
            MakeProjectNode("BlazorShared", "src/BlazorShared/BlazorShared.csproj"),

            MakeType("Microsoft.eShopWeb.ApplicationCore.Entities.Order", "Microsoft.eShopWeb.ApplicationCore.Entities", "ApplicationCore"),
            MakeType("Microsoft.eShopWeb.ApplicationCore.Services.BasketService", "Microsoft.eShopWeb.ApplicationCore.Services", "ApplicationCore"),
            MakeType("Microsoft.eShopWeb.ApplicationCore.Interfaces.IRepository", "Microsoft.eShopWeb.ApplicationCore.Interfaces", "ApplicationCore", ModelTypeKind.Interface),
            MakeType("Microsoft.eShopWeb.Infrastructure.Data.CatalogContext", "Microsoft.eShopWeb.Infrastructure.Data", "Infrastructure"),
            MakeType("Microsoft.eShopWeb.Infrastructure.Services.EmailSender", "Microsoft.eShopWeb.Infrastructure.Services", "Infrastructure"),
            MakeType("Microsoft.eShopWeb.Web.Program", "Microsoft.eShopWeb.Web", "Web"),
            MakeType("Microsoft.eShopWeb.Web.Pages.Basket.IndexModel", "Microsoft.eShopWeb.Web.Pages.Basket", "Web"),
            MakeType("Microsoft.eShopWeb.Web.Pages.Admin.EditCatalogItemModel", "Microsoft.eShopWeb.Web.Pages.Admin", "Web"),
            MakeType("Microsoft.eShopWeb.Web.Features.MyOrders.GetMyOrdersHandler", "Microsoft.eShopWeb.Web.Features.MyOrders", "Web"),
            MakeType("Microsoft.eShopWeb.PublicApi.CatalogItemEndpoints.CreateCatalogItemEndpoint", "Microsoft.eShopWeb.PublicApi.CatalogItemEndpoints", "PublicApi"),
            MakeType("BlazorAdmin.Pages.CatalogItemPage.List", "BlazorAdmin.Pages.CatalogItemPage", "BlazorAdmin"),
            MakeType("BlazorAdmin.Pages.OrdersPage.Details", "BlazorAdmin.Pages.OrdersPage", "BlazorAdmin"),
            MakeType("BlazorShared.Models.CatalogItem", "BlazorShared.Models", "BlazorShared"),
            // Framework namespaces must still be ignored
            MakeType("Microsoft.Extensions.DependencyInjection.ServiceExtensions", "Microsoft.Extensions.DependencyInjection", "Web"),
            MakeType("Microsoft.Extensions.Hosting.HostExtensions", "Microsoft.Extensions.Hosting", "Web"),
            MakeType("Microsoft.AspNetCore.Builder.EndpointHelper", "Microsoft.AspNetCore.Builder", "PublicApi")
        };

        var edges = new List<DependencyEdge>
        {
            new("proj:Infrastructure", "proj:ApplicationCore", DependencyKind.ProjectReference),
            new("proj:Web", "proj:ApplicationCore", DependencyKind.ProjectReference),
            new("proj:Web", "proj:Infrastructure", DependencyKind.ProjectReference),
            new("proj:PublicApi", "proj:ApplicationCore", DependencyKind.ProjectReference),
            new("proj:PublicApi", "proj:Infrastructure", DependencyKind.ProjectReference),
            new("proj:BlazorAdmin", "proj:BlazorShared", DependencyKind.ProjectReference),
            new("Microsoft.eShopWeb.Infrastructure.Data.CatalogContext", "Microsoft.eShopWeb.ApplicationCore.Entities.Order", DependencyKind.TypeReference),
            new("Microsoft.eShopWeb.Web.Pages.Basket.IndexModel", "Microsoft.eShopWeb.ApplicationCore.Services.BasketService", DependencyKind.MethodCall)
        };

        var projects = new List<ProjectInfo>
        {
            new("ApplicationCore", "src/ApplicationCore/ApplicationCore.csproj", "net10.0", [], [], 3, 3),
            new("Infrastructure", "src/Infrastructure/Infrastructure.csproj", "net10.0", ["ApplicationCore"], ["Microsoft.EntityFrameworkCore"], 2, 2),
            new("Web", "src/Web/Web.csproj", "net10.0", ["ApplicationCore", "Infrastructure"], ["Microsoft.AspNetCore.App"], 6, 4),
            new("PublicApi", "src/PublicApi/PublicApi.csproj", "net10.0", ["ApplicationCore", "Infrastructure"], ["Microsoft.AspNetCore.App"], 2, 2),
            new("BlazorAdmin", "src/BlazorAdmin/BlazorAdmin.csproj", "net10.0", ["BlazorShared"], ["Microsoft.AspNetCore.Components.WebAssembly"], 2, 2),
            new("BlazorShared", "src/BlazorShared/BlazorShared.csproj", "net10.0", [], [], 1, 1)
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

        Assert.Equal("Microsoft.eShopWeb", suggestion.RootNamespace);
        Assert.Equal("clean-architecture", suggestion.RecommendedPreset);
        Assert.Contains("Microsoft.eShopWeb.ApplicationCore.*", suggestion.Layers["domain"]);
        Assert.Contains("Microsoft.eShopWeb.Infrastructure.*", suggestion.Layers["infrastructure"]);
        Assert.Contains("Microsoft.eShopWeb.Web.*", suggestion.Layers["presentation"]);
        Assert.Contains("Microsoft.eShopWeb.PublicApi.*", suggestion.Layers["presentation"]);
        Assert.Contains("BlazorAdmin.*", suggestion.Layers["presentation"]);

        foreach (var (_, patterns) in suggestion.Layers)
        {
            Assert.DoesNotContain(patterns, p => p.Contains("Microsoft.Extensions", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(patterns, p => p.Contains("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
        }

        // Running check on suggested YAML produces 0 vacuous-rule warnings and actively enforces CLEAN-001
        var rules = new YamlRuleSetProvider().ParseYaml(suggestion.Yaml);
        var analyzer = new ArchitectureAnalyzerService();
        var cleanReport = analyzer.CheckRules(graph, rules, rootNamespace: suggestion.RootNamespace);
        Assert.Null(cleanReport.Note);
        Assert.Empty(cleanReport.Violations);

        var violatingEdges = edges.Append(new DependencyEdge(
            "Microsoft.eShopWeb.ApplicationCore.Services.BasketService",
            "Microsoft.eShopWeb.Infrastructure.Data.CatalogContext",
            DependencyKind.FieldOrProperty)).ToList();
        var violatingGraph = new CodeGraph(
            "/repo",
            nodes,
            violatingEdges,
            new CodeGraphOptions
            {
                Projects = projects
            }
        );
        var violatingReport = analyzer.CheckRules(violatingGraph, rules, rootNamespace: suggestion.RootNamespace);
        Assert.Contains(violatingReport.Violations, v => v.RuleId == "CLEAN-001");

        // Compact 2-segment Microsoft.<Product> library infers Microsoft.Contoso (never bare "Microsoft")
        var compactMsGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("Contoso", "src/Contoso/Contoso.csproj"),
                MakeType("Microsoft.Contoso.Client", "Microsoft.Contoso", "Contoso"),
                MakeType("Microsoft.Contoso.Options", "Microsoft.Contoso", "Contoso"),
                MakeType("Microsoft.Extensions.DependencyInjection.Helper", "Microsoft.Extensions.DependencyInjection", "Contoso")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("Contoso", "src/Contoso/Contoso.csproj", "net10.0", [], [], 3, 2)]
            }
        );
        Assert.Equal("Microsoft.Contoso", ArchitectureTopologyInferrer.Infer(compactMsGraph).RootNamespace);

        // Framework-only Microsoft.* namespaces are still ignored in favor of actual app namespace
        var frameworkHeavyGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("MyApp", "src/MyApp/MyApp.csproj", "ConsoleApplication"),
                MakeType("Microsoft.Extensions.DependencyInjection.Ext1", "Microsoft.Extensions.DependencyInjection", "MyApp"),
                MakeType("Microsoft.Extensions.DependencyInjection.Ext2", "Microsoft.Extensions.DependencyInjection", "MyApp"),
                MakeType("Microsoft.Extensions.Hosting.Ext3", "Microsoft.Extensions.Hosting", "MyApp"),
                MakeType("MyApp.Program", "MyApp", "MyApp")
            ],
            [],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("MyApp", "src/MyApp/MyApp.csproj", "net10.0", [], [], 4, 2)]
            }
        );
        Assert.Equal("MyApp", ArchitectureTopologyInferrer.Infer(frameworkHeavyGraph).RootNamespace);
    }

    [Fact]
    public void TopologyInferrer_ApplicationCoreAlongsideExplicitDomain_MapsApplicationCoreToApplication()
    {
        var graph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("Shop.Domain", "src/Shop.Domain/Shop.Domain.csproj"),
                MakeProjectNode("Shop.ApplicationCore", "src/Shop.ApplicationCore/Shop.ApplicationCore.csproj"),
                MakeProjectNode("Shop.Infrastructure", "src/Shop.Infrastructure/Shop.Infrastructure.csproj"),
                MakeProjectNode("Shop.Web", "src/Shop.Web/Shop.Web.csproj", "ConsoleApplication"),
                MakeType("Shop.Domain.Order", "Shop.Domain", "Shop.Domain"),
                MakeType("Shop.ApplicationCore.PlaceOrder", "Shop.ApplicationCore", "Shop.ApplicationCore"),
                MakeType("Shop.Infrastructure.OrderDb", "Shop.Infrastructure", "Shop.Infrastructure"),
                MakeType("Shop.Web.Program", "Shop.Web", "Shop.Web")
            ],
            [
                new DependencyEdge("proj:Shop.ApplicationCore", "proj:Shop.Domain", DependencyKind.ProjectReference),
                new DependencyEdge("proj:Shop.Infrastructure", "proj:Shop.ApplicationCore", DependencyKind.ProjectReference),
                new DependencyEdge("proj:Shop.Web", "proj:Shop.ApplicationCore", DependencyKind.ProjectReference),
                new DependencyEdge("proj:Shop.Web", "proj:Shop.Infrastructure", DependencyKind.ProjectReference)
            ],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("Shop.Domain", "src/Shop.Domain/Shop.Domain.csproj", "net10.0", [], [], 1, 1),
                    new ProjectInfo("Shop.ApplicationCore", "src/Shop.ApplicationCore/Shop.ApplicationCore.csproj", "net10.0", ["Shop.Domain"], [], 1, 1),
                    new ProjectInfo("Shop.Infrastructure", "src/Shop.Infrastructure/Shop.Infrastructure.csproj", "net10.0", ["Shop.ApplicationCore"], ["Microsoft.EntityFrameworkCore"], 1, 1),
                    new ProjectInfo("Shop.Web", "src/Shop.Web/Shop.Web.csproj", "net10.0", ["Shop.ApplicationCore", "Shop.Infrastructure"], ["Microsoft.AspNetCore.App"], 1, 1)
                ]
            }
        );

        var suggestion = ArchitectureTopologyInferrer.Infer(graph);
        Assert.Equal("clean-architecture", suggestion.RecommendedPreset);
        Assert.Equal(["Shop.Domain.*"], suggestion.Layers["domain"]);
        Assert.Equal(["Shop.ApplicationCore.*"], suggestion.Layers["application"]);
        Assert.Equal(["Shop.Infrastructure.*"], suggestion.Layers["infrastructure"]);
        Assert.Equal(["Shop.Web.*"], suggestion.Layers["presentation"]);

        var rules = new YamlRuleSetProvider().ParseYaml(suggestion.Yaml);
        Assert.Contains(rules, r => r.Id == "CLEAN-001");
        Assert.Contains(rules, r => r.Id == "CLEAN-002");
        var report = new ArchitectureAnalyzerService().CheckRules(graph, rules, rootNamespace: suggestion.RootNamespace);
        Assert.Null(report.Note);
    }

    [Fact]
    public void TopologyInferrer_VerticalSlice_EmitsLayersAndAvoidsVacuousWarningsOnContosoVsa()
    {
        var nodes = new List<CodeNode>
        {
            MakeProjectNode("ContosoUniversity", "ContosoUniversity/ContosoUniversity.csproj", "ConsoleApplication"),
            MakeType("ContosoUniversity.Pages.Courses.EditModel", "ContosoUniversity.Pages.Courses", "ContosoUniversity"),
            MakeType("ContosoUniversity.Pages.Departments.DetailsModel", "ContosoUniversity.Pages.Departments", "ContosoUniversity"),
            MakeType("ContosoUniversity.Pages.Students.IndexModel", "ContosoUniversity.Pages.Students", "ContosoUniversity"),
            MakeType("ContosoUniversity.Models.Course", "ContosoUniversity.Models", "ContosoUniversity"),
            MakeType("ContosoUniversity.Data.SchoolContext", "ContosoUniversity.Data", "ContosoUniversity"),
            MakeType("ContosoUniversity.Infrastructure.Tags.DisplayTagHelper", "ContosoUniversity.Infrastructure.Tags", "ContosoUniversity")
        };

        var cleanEdges = new List<DependencyEdge>
        {
            new("ContosoUniversity.Pages.Courses.EditModel", "ContosoUniversity.Models.Course", DependencyKind.TypeReference),
            new("ContosoUniversity.Pages.Courses.EditModel", "ContosoUniversity.Data.SchoolContext", DependencyKind.FieldOrProperty)
        };

        var projects = new List<ProjectInfo>
        {
            new("ContosoUniversity", "ContosoUniversity/ContosoUniversity.csproj", "net10.0", [], ["Microsoft.AspNetCore.App", "Microsoft.EntityFrameworkCore"], 6, 6)
        };

        var graph = new CodeGraph(
            "/repo",
            nodes,
            cleanEdges,
            new CodeGraphOptions
            {
                Projects = projects
            }
        );
        var suggestion = ArchitectureTopologyInferrer.Infer(graph);

        Assert.Equal("vertical-slice", suggestion.RecommendedPreset);
        Assert.Equal("ContosoUniversity", suggestion.RootNamespace);
        Assert.Equal(["ContosoUniversity.Pages.*"], suggestion.Layers["features"]);
        Assert.Contains("ContosoUniversity.Data.*", suggestion.Layers["infrastructure"]);
        Assert.Contains("ContosoUniversity.Infrastructure.*", suggestion.Layers["infrastructure"]);
        Assert.Contains("layers:", suggestion.Yaml, StringComparison.Ordinal);
        Assert.Contains("features:", suggestion.Yaml, StringComparison.Ordinal);
        Assert.Contains("ContosoUniversity.Pages.*", suggestion.Yaml, StringComparison.Ordinal);

        var yamlProvider = new YamlRuleSetProvider();
        var analyzer = new ArchitectureAnalyzerService();
        var parsedRules = yamlProvider.ParseYaml(suggestion.Yaml);

        var cleanReport = analyzer.CheckRules(graph, parsedRules, rootNamespace: suggestion.RootNamespace);
        Assert.Null(cleanReport.Note);
        Assert.Empty(cleanReport.Violations);

        // Cross-slice dependency under Pages is still caught by VSA-001
        var crossSliceGraph = new CodeGraph(
            "/repo",
            nodes,
            cleanEdges.Append(new DependencyEdge("ContosoUniversity.Pages.Courses.EditModel", "ContosoUniversity.Pages.Departments.DetailsModel", DependencyKind.MethodCall)).ToList(),
            new CodeGraphOptions
            {
                Projects = projects
            }
        );
        var crossSliceReport = analyzer.CheckRules(crossSliceGraph, parsedRules, rootNamespace: suggestion.RootNamespace);
        Assert.Contains(crossSliceReport.Violations, v => v.RuleId == "VSA-001");
        Assert.Null(crossSliceReport.Note);

        // When a VSA app explicitly has Shared, suggest-config emits shared: and enforces VSA-002 without vacuous VSA-003
        var vsaWithShared = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("MyVsa", "src/MyVsa/MyVsa.csproj", "ConsoleApplication"),
                MakeType("MyVsa.Features.Orders.CreateOrder", "MyVsa.Features.Orders", "MyVsa"),
                MakeType("MyVsa.Features.Billing.PayInvoice", "MyVsa.Features.Billing", "MyVsa"),
                MakeType("MyVsa.Shared.Clock", "MyVsa.Shared", "MyVsa")
            ],
            [
                new DependencyEdge("MyVsa.Shared.Clock", "MyVsa.Features.Orders.CreateOrder", DependencyKind.MethodCall)
            ],
            new CodeGraphOptions
            {
                Projects = [new ProjectInfo("MyVsa", "src/MyVsa/MyVsa.csproj", "net10.0", [], ["Microsoft.AspNetCore.App"], 3, 3)]
            }
        );

        var sharedSuggestion = ArchitectureTopologyInferrer.Infer(vsaWithShared);
        Assert.Equal("vertical-slice", sharedSuggestion.RecommendedPreset);
        Assert.Equal(["MyVsa.Features.*"], sharedSuggestion.Layers["features"]);
        Assert.Equal(["MyVsa.Shared.*"], sharedSuggestion.Layers["shared"]);
        var sharedRules = yamlProvider.ParseYaml(sharedSuggestion.Yaml);
        var sharedReport = analyzer.CheckRules(vsaWithShared, sharedRules, rootNamespace: sharedSuggestion.RootNamespace);
        Assert.Contains(sharedReport.Violations, v => v.RuleId == "VSA-002");
        Assert.Null(sharedReport.Note);

        // Explicit custom slice marker via layers.features (e.g. MyVsa.Slices.*) is honored by VSA-001 and VSA-002
        var customSliceYaml = """
            version: 1
            preset: vertical-slice
            root_namespace: "CustomVsa"
            layers:
              features: ["CustomVsa.Slices.*"]
              shared: ["CustomVsa.Shared.*"]
            """;
        var customSliceGraph = new CodeGraph(
            "/repo",
            [
                MakeType("CustomVsa.Slices.Alpha.Handler", "CustomVsa.Slices.Alpha", "CustomVsa"),
                MakeType("CustomVsa.Slices.Beta.Internal", "CustomVsa.Slices.Beta", "CustomVsa"),
                MakeType("CustomVsa.Shared.Kernel", "CustomVsa.Shared", "CustomVsa")
            ],
            [
                new DependencyEdge("CustomVsa.Slices.Alpha.Handler", "CustomVsa.Slices.Beta.Internal", DependencyKind.MethodCall),
                new DependencyEdge("CustomVsa.Shared.Kernel", "CustomVsa.Slices.Alpha.Handler", DependencyKind.TypeReference)
            ]);
        var customSliceReport = analyzer.CheckRules(customSliceGraph, yamlProvider.ParseYaml(customSliceYaml), rootNamespace: "CustomVsa");
        Assert.Contains(customSliceReport.Violations, v => v.RuleId == "VSA-001");
        Assert.Contains(customSliceReport.Violations, v => v.RuleId == "VSA-002");
        Assert.Null(customSliceReport.Note);
    }

    [Fact]
    public void CleanArchitecture_ThreeLayerSuggestedConfig_AvoidsVacuousClean002Warning()
    {
        var botGraph = new CodeGraph(
            "/repo",
            [
                MakeProjectNode("PoliticalBot.App", "src/PoliticalBot.App/PoliticalBot.App.csproj", "ConsoleApplication"),
                MakeProjectNode("PoliticalBot.Data", "src/PoliticalBot.Data/PoliticalBot.Data.csproj"),
                MakeProjectNode("PoliticalBot.Llm", "src/PoliticalBot.Llm/PoliticalBot.Llm.csproj"),
                MakeProjectNode("PoliticalBot.SharedKernel", "src/PoliticalBot.SharedKernel/PoliticalBot.SharedKernel.csproj"),
                MakeType("PoliticalBot.App.Program", "PoliticalBot.App", "PoliticalBot.App"),
                MakeType("PoliticalBot.Data.BotDb", "PoliticalBot.Data", "PoliticalBot.Data"),
                MakeType("PoliticalBot.Llm.Client", "PoliticalBot.Llm", "PoliticalBot.Llm"),
                MakeType("PoliticalBot.SharedKernel.Entity", "PoliticalBot.SharedKernel", "PoliticalBot.SharedKernel")
            ],
            [
                new DependencyEdge("proj:PoliticalBot.App", "proj:PoliticalBot.Data", DependencyKind.ProjectReference),
                new DependencyEdge("proj:PoliticalBot.App", "proj:PoliticalBot.Llm", DependencyKind.ProjectReference),
                new DependencyEdge("proj:PoliticalBot.App", "proj:PoliticalBot.SharedKernel", DependencyKind.ProjectReference),
                new DependencyEdge("proj:PoliticalBot.Data", "proj:PoliticalBot.SharedKernel", DependencyKind.ProjectReference),
                new DependencyEdge("proj:PoliticalBot.Llm", "proj:PoliticalBot.SharedKernel", DependencyKind.ProjectReference),
                new DependencyEdge("PoliticalBot.Data.BotDb", "PoliticalBot.SharedKernel.Entity", DependencyKind.TypeReference)
            ],
            new CodeGraphOptions
            {
                Projects = [
                    new ProjectInfo("PoliticalBot.App", "src/PoliticalBot.App/PoliticalBot.App.csproj", "net10.0", ["PoliticalBot.Data", "PoliticalBot.Llm", "PoliticalBot.SharedKernel"], [], 1, 1),
                    new ProjectInfo("PoliticalBot.Data", "src/PoliticalBot.Data/PoliticalBot.Data.csproj", "net10.0", ["PoliticalBot.SharedKernel"], ["Microsoft.EntityFrameworkCore"], 1, 1),
                    new ProjectInfo("PoliticalBot.Llm", "src/PoliticalBot.Llm/PoliticalBot.Llm.csproj", "net10.0", ["PoliticalBot.SharedKernel"], [], 1, 1),
                    new ProjectInfo("PoliticalBot.SharedKernel", "src/PoliticalBot.SharedKernel/PoliticalBot.SharedKernel.csproj", "net10.0", [], [], 1, 1)
                ]
            }
        );

        var suggestion = ArchitectureTopologyInferrer.Infer(botGraph);
        Assert.Equal("clean-architecture", suggestion.RecommendedPreset);
        Assert.False(suggestion.Layers.ContainsKey("application"));

        var rules = new YamlRuleSetProvider().ParseYaml(suggestion.Yaml);
        Assert.Contains(rules, r => r.Id == "CLEAN-001");
        Assert.DoesNotContain(rules, r => r.Id == "CLEAN-002");

        var report = new ArchitectureAnalyzerService().CheckRules(botGraph, rules, rootNamespace: suggestion.RootNamespace);
        Assert.Null(report.Note);
        Assert.Empty(report.Violations);
    }

    [Fact]
    public void HtmlReportGenerator_SanitizesMinSeverityCliHintInAnalyzerNoteBanner()
    {
        var diagnostics = new List<AnalyzerDiagnostic>
        {
            new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Dispose stream", new SourceLocation("Order.cs", 20), "App"),
            new("CA1822", "Mark members as static", "Performance", RuleSeverity.Info, "Mark static", new SourceLocation("Order.cs", 30), "App")
        };

        var graph = new CodeGraph(
            "/repo",
            [MakeType("App.Order", "App", "App")],
            [],
            new CodeGraphOptions
            {
                AnalyzerDiagnostics = diagnostics,
                AnalyzersLoadedCount = 2
            }
        );
        var snapshot = new ArchitectureSnapshot("snap-1", "/repo/App.slnx", DateTimeOffset.UtcNow, graph);
        var analyzer = new ArchitectureAnalyzerService();

        var defaultReport = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"], minSeverity: RuleSeverity.Warning, elevated: false);
        Assert.Contains("Pass --min-severity info", defaultReport.Note);

        var htmlDefault = HtmlReportGenerator.Generate(snapshot, analyzerReport: defaultReport);
        var decodedDefault = WebUtility.HtmlDecode(htmlDefault);
        Assert.DoesNotContain("Pass --min-severity", decodedDefault, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("minSeverity=", decodedDefault, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Run 'archlens analyzers --min-severity info' to inspect lower-severity diagnostics", decodedDefault, StringComparison.Ordinal);

        var elevatedReport = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"], minSeverity: RuleSeverity.Warning, elevated: true);
        Assert.Contains("Lower --min-severity info", elevatedReport.Note);

        var htmlElevated = HtmlReportGenerator.Generate(snapshot, analyzerReport: elevatedReport);
        var decodedElevated = WebUtility.HtmlDecode(htmlElevated);
        Assert.DoesNotContain("Lower --min-severity", decodedElevated, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("minSeverity=", decodedElevated, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Run 'archlens analyzers --min-severity info' to inspect lower-severity diagnostics", decodedElevated, StringComparison.Ordinal);
    }

    [Fact]
    public void SarifExporter_RedactsLocalUserHomePathsInErrorAndWarningNotifications()
    {
        var errors = new[]
        {
            @"Invalid YAML in rules file 'C:\Users\alice\AppData\Local\Temp\bad.yaml' at line 2, column 1: Unexpected token.",
            @"Failed to read 'D:/Users/bob/rules/custom.yaml'",
            "Invalid YAML in rules file '/home/charlie/work/repo/bad.yaml' at line 1, column 1",
            "Invalid YAML in rules file '/Users/dana/Desktop/bad.yaml' at line 3, column 4",
            @"Invalid YAML in rules file 'C:\Users\Alice Smith\bad.yaml' at line 1"
        };
        var warnings = new[]
        {
            @"Config file 'C:\Users\alice\repo\.archlens.yaml' uses legacy formatting; see https://example.com/home/docs for details."
        };

        var sarif = SarifExporter.Export(toolErrors: errors, toolWarnings: warnings, executionSuccessful: false);

        Assert.DoesNotContain(@"C:\Users\alice", sarif, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"Users\\alice", sarif, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("D:/Users/bob", sarif, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/home/charlie", sarif, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Users/dana", sarif, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Alice Smith", sarif, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(sarif);
        var invocation = doc.RootElement.GetProperty("runs")[0].GetProperty("invocations")[0];
        Assert.False(invocation.GetProperty("executionSuccessful").GetBoolean());

        var texts = invocation.GetProperty("toolExecutionNotifications")
            .EnumerateArray()
            .Select(n => n.GetProperty("message").GetProperty("text").GetString()!)
            .ToList();

        Assert.Equal(6, texts.Count);
        Assert.Contains(texts, t => t.Contains("<user-home>/", StringComparison.Ordinal) && t.Contains("bad.yaml", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("<user-home>/rules/custom.yaml", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("<user-home>/work/repo/bad.yaml", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("<user-home>/Desktop/bad.yaml", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("<user-home>/bad.yaml", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("https://example.com/home/docs", StringComparison.Ordinal));
    }
}

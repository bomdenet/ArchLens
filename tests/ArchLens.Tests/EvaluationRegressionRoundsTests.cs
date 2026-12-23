using System.Diagnostics;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ModelContextProtocol.Protocol;
using TypeKind = ArchLens.Model.TypeKind;

using static ArchLens.Tests.EvaluationTestHelpers;

namespace ArchLens.Tests;

public sealed class EvaluationRegressionRoundsTests
{
    [Fact]
    public async Task Round1Fixes_ValidationAmbiguitySuppressionAndDeadCodeWorkAsExpected()
    {
        var nodes = new List<CodeNode>
        {
            new CodeNode("App.Cli.Program", "Program", "App.Cli.Program", NodeKind.Type, "App.Cli")
            {
                Namespace = "App.Cli",
                TypeKind = TypeKind.Class,
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication", ["isEntryPointMain"] = "true" }
            },
            new CodeNode("App.Mcp.Program", "Program", "App.Mcp.Program", NodeKind.Type, "App.Mcp")
            {
                Namespace = "App.Mcp",
                TypeKind = TypeKind.Class,
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication", ["isEntryPointMain"] = "true" }
            },
            new CodeNode("App.Data.UserConfig", "UserConfig", "App.Data.UserConfig", NodeKind.Type, "App.Data")
            {
                Namespace = "App.Data",
                TypeKind = TypeKind.Class,
                Metadata = new Dictionary<string, string> { ["baseTypes"] = "Microsoft.EntityFrameworkCore.IEntityTypeConfiguration<User>" }
            },
            new CodeNode("App.Data.Factory", "Factory", "App.Data.Factory", NodeKind.Type, "App.Data")
            {
                Namespace = "App.Data",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["baseTypes"] = "Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<AppDbContext>" }
            },
            new CodeNode("App.Web.AvatarViewComponent", "AvatarViewComponent", "App.Web.AvatarViewComponent", NodeKind.Type, "App.Web")
            {
                Namespace = "App.Web",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["baseTypes"] = "Microsoft.AspNetCore.Mvc.ViewComponent" }
            },
            new CodeNode("App.Data.Migrations.Init", "Init", "App.Data.Migrations.Init", NodeKind.Type, "App.Data")
            {
                Namespace = "App.Data.Migrations",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["isMigration"] = "true" }
            },
            new CodeNode("App.Data.DbCtx", "DbCtx", "App.Data.DbCtx", NodeKind.Type, "App.Data") { Namespace = "App.Data", TypeKind = TypeKind.Class },
            new CodeNode("App.Orders.OrderSvc", "OrderSvc", "App.Orders.OrderSvc", NodeKind.Type, "App") { Namespace = "App.Orders", TypeKind = TypeKind.Class },
            new CodeNode("App.Billing.InvoiceSvc", "InvoiceSvc", "App.Billing.InvoiceSvc", NodeKind.Type, "App") { Namespace = "App.Billing", TypeKind = TypeKind.Class }
        };
        var edges = new List<DependencyEdge>
        {
            new("App.Data.DbCtx", "App.Data.Migrations.Init", DependencyKind.TypeReference),
            new("App.Data.Migrations.Init", "App.Data.DbCtx", DependencyKind.TypeReference),
            new("App.Orders.OrderSvc", "App.Billing.InvoiceSvc", DependencyKind.MethodCall),
            new("App.Billing.InvoiceSvc", "App.Orders.OrderSvc", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph("C:/repo", nodes, edges);
        var analyzer = new ArchitectureAnalyzerService();

        // 1. Dead code skips EF Core configurations, design-time factories, migrations, and ViewComponents
        var deadReport = analyzer.AnalyzeDeadCode(graph, NodeKind.Type, profile: "app");
        Assert.DoesNotContain(deadReport.Candidates, c => c.FullName == "App.Data.UserConfig");
        Assert.DoesNotContain(deadReport.Candidates, c => c.FullName == "App.Data.Factory");
        Assert.DoesNotContain(deadReport.Candidates, c => c.FullName == "App.Web.AvatarViewComponent");
        Assert.DoesNotContain(deadReport.Candidates, c => c.FullName == "App.Data.Migrations.Init");

        // 2. Invalid dead_code profile throws ArgumentException
        Assert.Throws<ArgumentException>(() => analyzer.AnalyzeDeadCode(graph, NodeKind.Type, profile: "bogus"));

        // 3. Hotspots rejects invalid sortBy and unsupported distance@type
        Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(graph, sortBy: "distance", scope: NodeKind.Type));
        Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(graph, sortBy: "nonexistent_metric", scope: NodeKind.Type));
        Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(graph, sortBy: "lcom4", scope: NodeKind.Method));

        // 4. Dependency graph scopes cycles to filter and suppresses default noise cycles
        var filteredNone = analyzer.GetDependencyGraph(graph, NodeKind.Namespace, filterPattern: "NoSuch.*");
        Assert.Equal(0, filteredNone.TotalCycleCount);
        Assert.Empty(filteredNone.Cycles);

        var depGraph = analyzer.GetDependencyGraph(graph, NodeKind.Namespace);
        Assert.Equal(1, depGraph.TotalCycleCount);
        Assert.NotNull(depGraph.SuppressedCycles);
        Assert.Equal(1, depGraph.SuppressedCycles["migrations"]);

        // 5. Ambiguous short name detection in MCP inspect_symbol and impact
        var tempDir = CreateTempDir();
        try
        {
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(graph)]);
            var tools = new ArchLensTools(sessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            var ambigInspect = await tools.InspectSymbolAsync(tempDir, "Program");
            Assert.True(ambigInspect.IsError);
            var ambigText = ((ModelContextProtocol.Protocol.TextContentBlock)ambigInspect.Content[0]).Text;
            using (var doc = JsonDocument.Parse(ambigText))
            {
                Assert.Equal("ambiguous_symbol", doc.RootElement.GetProperty("error").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("candidates").GetArrayLength());
            }

            // 6. Strict MCP validation for scope, format, lifetime, fields
            var badScope = await tools.GetDependencyGraphAsync(tempDir, scope: "assembly");
            Assert.True(badScope.IsError);
            var badFormat = await tools.GetDependencyGraphAsync(tempDir, format: "xml");
            Assert.True(badFormat.IsError);
            var badLifetime = await tools.AnalyzeDiAsync(tempDir, lifetime: "bogus");
            Assert.True(badLifetime.IsError);
            var badFields = await tools.GetHotspotsAsync(tempDir, fields: "nope");
            Assert.True(badFields.IsError);

            // 7. check_rules warns when rootNamespace matches 0 types and includes evaluatedRules
            var badRootRes = await tools.CheckRulesAsync(tempDir, preset: "clean-architecture", rootNamespace: "Nope", summaryOnly: true);
            Assert.NotEqual(true, badRootRes.IsError);
            var badRootJson = ((ModelContextProtocol.Protocol.TextContentBlock)badRootRes.Content[0]).Text;
            using (var doc = JsonDocument.Parse(badRootJson))
            {
                Assert.Contains("matched 0 types", doc.RootElement.GetProperty("note").GetString());
                Assert.True(doc.RootElement.GetProperty("evaluatedRules").GetArrayLength() > 0);
            }

            // 8. SQL syntax error maps to invalid_argument, not internal_error
            var badSqlRes = await tools.QueryGraphSqlAsync(tempDir, sql: "SELECT FROM WHERE");
            Assert.True(badSqlRes.IsError);
            var badSqlJson = ((ModelContextProtocol.Protocol.TextContentBlock)badSqlRes.Content[0]).Text;
            using (var doc = JsonDocument.Parse(badSqlJson))
            {
                Assert.Equal("invalid_argument", doc.RootElement.GetProperty("error").GetString());
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        // 9. Malformed YAML throws InvalidDataException with line/column
        var yamlProvider = new YamlRuleSetProvider();
        var ex = Assert.Throws<InvalidDataException>(() => yamlProvider.ParseYaml("version: 1\nrules:\n  - id: X\n   from: A"));
        Assert.Contains("line", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Round2Fixes_DegradedSymbolHintCommaPresetsAndConcurrentExtractionSerialization()
    {
        var degradedStatus = new GraphLoadStatus("roslyn", 1, 0, 1, Degraded: true, Approximate: false, Note: "load failed");
        var degradedGraph = new CodeGraph("C:/repo", [], [], new CodeGraphOptions { LoadStatus = degradedStatus });
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(degradedGraph)]);
            var tools = new ArchLensTools(sessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // 1. symbol_not_found includes degraded-load notice
            var missingRes = await tools.InspectSymbolAsync(tempDir, "MainWindow");
            Assert.True(missingRes.IsError);
            var missingJson = ((ModelContextProtocol.Protocol.TextContentBlock)missingRes.Content[0]).Text;
            using (var doc = JsonDocument.Parse(missingJson))
            {
                Assert.Contains("degraded mode", doc.RootElement.GetProperty("hint").GetString(), StringComparison.OrdinalIgnoreCase);
            }

            // 2. Comma-separated presets combine and canonicalize rulesSource
            var multiPresetRes = await tools.CheckRulesAsync(tempDir, preset: "onion,ddd", summaryOnly: true);
            Assert.NotEqual(true, multiPresetRes.IsError);
            var multiJson = ((ModelContextProtocol.Protocol.TextContentBlock)multiPresetRes.Content[0]).Text;
            using (var doc = JsonDocument.Parse(multiJson))
            {
                Assert.Equal("preset:clean-architecture + preset:ddd", doc.RootElement.GetProperty("rulesSource").GetString());
            }

            // 3. Concurrent extractions on same target with different ExtractionOptions are serialized (max 1 concurrent)
            var tracker = new ConcurrencyTrackingExtractor(degradedGraph);
            using var concSessions = new WorkspaceSessionManager([tracker]);
            var t1 = concSessions.GetOrLoadAsync(tempDir, forceRefresh: true, new ExtractionOptions(IncludeMethods: false));
            var t2 = concSessions.GetOrLoadAsync(tempDir, forceRefresh: true, new ExtractionOptions(IncludeMethods: true));
            await Task.WhenAll(t1, t2);
            Assert.Equal(1, tracker.MaxConcurrent);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task FeedbackV011_DeadCodeMethodScopeSkipsDefaultAndDtoRecordConstructors()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "DtoApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "Models.cs", """
                using System.Text.Json;
                using System.Text.Json.Serialization;

                namespace DtoApp;

                public sealed record DeviceResponse(string Id, string Name);

                public abstract record StreamEvent
                {
                    private StreamEvent() { }
                    public sealed record Started(string Id) : StreamEvent;
                }

                public sealed class CommandDto
                {
                    public string Text { get; init; } = "";
                    public CommandDto() { }
                    public CommandDto(string text) { Text = text; }
                }

                public sealed class ServiceWithDeadHelper
                {
                    public void Run()
                    {
                        var dto = JsonSerializer.Deserialize<DeviceResponse>("{}");
                        var cmd = new CommandDto { Text = dto?.Id ?? "" };
                        StreamEvent ev = new StreamEvent.Started(cmd.Text);
                        Console.WriteLine(ev);
                    }

                    public void TrulyUnusedHelperMethod() => Console.WriteLine("dead");
                }
                """);

            WriteFile(tempDir, "Program.cs", """
                new DtoApp.ServiceWithDeadHelper().Run();
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snapshot = await extractor.ExtractAsync(Path.Combine(tempDir, "DtoApp.csproj"), new ExtractionOptions(IncludeMethods: true));
            var analyzer = new ArchitectureAnalyzerService();

            var report = analyzer.AnalyzeDeadCode(snapshot.Graph, NodeKind.Method, profile: "app");

            Assert.DoesNotContain(report.Candidates, c => c.FullName.Contains("DeviceResponse.DeviceResponse("));
            Assert.DoesNotContain(report.Candidates, c => c.FullName.Contains("StreamEvent.StreamEvent()"));
            Assert.DoesNotContain(report.Candidates, c => c.FullName.Contains("CommandDto.CommandDto()"));
            Assert.Contains(report.Candidates, c => c.FullName.Contains("TrulyUnusedHelperMethod"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task FeedbackV011_IlBackendFailsLoudlyOnSingleFileOrNonManagedBinaries()
    {
        var tempDir = CreateTempDir();
        try
        {
            // Simulate a single-file publish folder with a native .exe and non-managed native .dlls (no CLR metadata)
            File.WriteAllBytes(Path.Combine(tempDir, "SingleFileApp.exe"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00]);
            File.WriteAllBytes(Path.Combine(tempDir, "native1.dll"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00]);
            File.WriteAllBytes(Path.Combine(tempDir, "native2.dll"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00]);

            var ilExtractor = new MetadataCodeGraphExtractor();
            var ex = await Assert.ThrowsAsync<InvalidDataException>(() => ilExtractor.ExtractAsync(tempDir));
            Assert.Contains("0 managed .NET assemblies", ex.Message);
            Assert.Contains("PublishSingleFile", ex.Message);
            Assert.Contains("SingleFileApp.exe", ex.Message);

            // Also verify directory with only .exe and .pdb (no .dlls at all)
            var exeOnlyDir = Path.Combine(tempDir, "exe-only");
            Directory.CreateDirectory(exeOnlyDir);
            File.WriteAllBytes(Path.Combine(exeOnlyDir, "MyTool.exe"), [0x4D, 0x5A, 0x90, 0x00]);
            File.WriteAllBytes(Path.Combine(exeOnlyDir, "MyTool.pdb"), [0x42, 0x53, 0x4A, 0x42]);
            var ex2 = await Assert.ThrowsAsync<InvalidDataException>(() => ilExtractor.ExtractAsync(exeOnlyDir));
            Assert.Contains("MyTool.exe", ex2.Message);
            Assert.Contains("PublishSingleFile", ex2.Message);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void FeedbackV011_ForbidDependencyExcludesSelfTargetSubtreeAndSupportsProjectSelectors()
    {
        var nodes = new List<CodeNode>
        {
            new CodeNode("Contoso.Web.HomeController", "HomeController", "Contoso.Web.HomeController", NodeKind.Type, "Contoso.Web")
            {
                Namespace = "Contoso.Web",
                TypeKind = TypeKind.Class
            },
            new CodeNode("Contoso.Ai.AiClient", "AiClient", "Contoso.Ai.AiClient", NodeKind.Type, "Contoso.Ai") { Namespace = "Contoso.Ai", TypeKind = TypeKind.Class },
            new CodeNode("Contoso.Ai.Model.Prompt", "Prompt", "Contoso.Ai.Model.Prompt", NodeKind.Type, "Contoso.Ai") { Namespace = "Contoso.Ai.Model", TypeKind = TypeKind.Class },
            new CodeNode("Contoso.Ai.Dto.Response", "Response", "Contoso.Ai.Dto.Response", NodeKind.Type, "Contoso.Ai") { Namespace = "Contoso.Ai.Dto", TypeKind = TypeKind.Class },
            new CodeNode("Contoso.Data.Repo", "Repo", "Contoso.Data.Repo", NodeKind.Type, "Contoso.Data") { Namespace = "Contoso.Data", TypeKind = TypeKind.Class }
        };
        var edges = new List<DependencyEdge>
        {
            new("Contoso.Web.HomeController", "Contoso.Ai.AiClient", DependencyKind.MethodCall),
            new("Contoso.Ai.AiClient", "Contoso.Ai.Model.Prompt", DependencyKind.Parameter),
            new("Contoso.Ai.Model.Prompt", "Contoso.Ai.Dto.Response", DependencyKind.FieldOrProperty),
            new("Contoso.Ai.AiClient", "Contoso.Data.Repo", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph("C:/repo", nodes, edges);
        var provider = new YamlRuleSetProvider();
        var analyzer = new ArchitectureAnalyzerService();

        var rules = provider.ParseYaml("""
            version: 1
            rules:
              - id: PROBE-001
                type: forbid_dependency
                severity: error
                from: "Contoso.*"
                to: ["Contoso.Ai.*"]
              - id: PROJ-001
                type: forbid_dependency
                severity: error
                from_project: "Contoso.Ai"
                to_project: "Contoso.Data"
            """);

        var report = analyzer.CheckRules(graph, rules);
        var probeViolations = report.Violations.Where(v => v.RuleId == "PROBE-001").ToList();
        Assert.Single(probeViolations);
        Assert.Equal("Contoso.Web.HomeController", probeViolations[0].NodeId);
        Assert.Equal("Contoso.Ai.AiClient", probeViolations[0].TargetNodeId);

        var projViolations = report.Violations.Where(v => v.RuleId == "PROJ-001").ToList();
        Assert.Single(projViolations);
        Assert.Equal("Contoso.Ai.AiClient", projViolations[0].NodeId);
        Assert.Equal("Contoso.Data.Repo", projViolations[0].TargetNodeId);
    }

    [Fact]
    public void FeedbackV011_VacuousRootNamespaceProducesConfigErrorInReportAndSarif()
    {
        var nodes = new List<CodeNode>
        {
            new CodeNode("RealApp.Domain.Order", "Order", "RealApp.Domain.Order", NodeKind.Type, "RealApp.Domain") { Namespace = "RealApp.Domain", TypeKind = TypeKind.Class },
            new CodeNode("RealApp.Web.OrdersController", "OrdersController", "RealApp.Web.OrdersController", NodeKind.Type, "RealApp.Web")
            {
                Namespace = "RealApp.Web",
                TypeKind = TypeKind.Class
            }
        };
        var graph = new CodeGraph("C:/repo", nodes, []);
        var analyzer = new ArchitectureAnalyzerService();
        var rules = ArchitecturePresets.CreateRules("clean-architecture", "WrongRoot");

        var report = analyzer.CheckRules(graph, rules, rootNamespace: "WrongRoot");
        Assert.True(report.VacuousConfiguration);
        Assert.Equal(1, report.ErrorCount);
        Assert.Contains(report.Violations, v => v.RuleId == "ARCHLENS-CONFIG-001" && v.Severity == RuleSeverity.Error);
        Assert.Contains("matched 0 types", report.Note);
        Assert.Contains("RealApp", report.Note);

        var sarif = SarifExporter.Export(report.Violations);
        using var doc = JsonDocument.Parse(sarif);
        var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
        Assert.Equal(1, results.GetArrayLength());
        Assert.Equal("ARCHLENS-CONFIG-001", results[0].GetProperty("ruleId").GetString());
        Assert.Equal("error", results[0].GetProperty("level").GetString());
    }

    [Fact]
    public void FeedbackV011_Lcom4TreatsStatelessAdaptersAndPropertyBridgedViewModelsAsCohesive()
    {
        var code = """
            namespace Demo;

            public static class StaticHelper
            {
                public static string A(string s) => s;
                public static bool B(string s) => s.Length > 0;
                public static int C(string s) => s.Length;
            }

            public sealed class StatelessAdapter
            {
                public string First(string s) => StaticHelper.A(s);
                public bool Second(string s) => StaticHelper.B(s);
                public int Third(string s) => StaticHelper.C(s);
            }

            public abstract class BaseVm(string args, string result)
            {
                public string Arguments { get; } = args;
                public string Result { get; } = result;
            }

            public sealed class DerivedToolVm(string args, string result) : BaseVm(args, result)
            {
                public string? LinkedId { get; set; }
                public string? Task => ReadArg("task");
                public string? EffectiveId => LinkedId ?? ReadRes("id") ?? ReadArg("id");
                public string? EffectiveTitle => LinkedId ?? BuildTitle();

                public void Link(string id) => LinkedId = id;
                private string? BuildTitle() => Task?.Trim();
                private string? ReadArg(string k) => Arguments.Contains(k) ? Arguments : null;
                private string? ReadRes(string k) => Result.Contains(k) ? Result : null;
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(code);
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilation = CSharpCompilation.Create("Lcom4FeedbackTest", [tree], refs);
        var semanticModel = compilation.GetSemanticModel(tree);

        int Calc(string typeName) =>
            Lcom4Calculator.Calculate(compilation.GetTypeByMetadataName($"Demo.{typeName}")!, _ => semanticModel);

        Assert.Equal(1, Calc("StatelessAdapter"));
        Assert.Equal(1, Calc("DerivedToolVm"));
    }

    [Fact]
    public async Task DeepSeekR1_XamlHandlersRazorMethodCallsKeyedDiTryAddAndCycleSiblingDetection()
    {
        // 1. Stateless adapter with expression-bodied constant properties -> LCOM4 = 1
        var lcomCode = """
            namespace Demo;
            public sealed class TicTacToeGame
            {
                public const string GameId = "ttt";
                public string Id => GameId;
                public int ActionCount => 9;
                public string First(int a) => a.ToString();
                public int Second(int a) => a + 1;
                public bool Third(int a) => a > 0;
            }
            """;
        var lcomTree = CSharpSyntaxTree.ParseText(lcomCode);
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var lcomComp = CSharpCompilation.Create("StatelessPropTest", [lcomTree], refs);
        Assert.Equal(1, Lcom4Calculator.Calculate(lcomComp.GetTypeByMetadataName("Demo.TicTacToeGame")!, _ => lcomComp.GetSemanticModel(lcomTree)));

        // 2. Parent-child cycle suppression suppresses hub-only parent cycles (one-way sibling edges)
        //    but does NOT suppress SCCs containing a real sibling-to-sibling cycle
        var cycleNodes = new List<CodeNode>
        {
            new CodeNode("App.Shell.Host", "Host", "App.Shell.Host", NodeKind.Type, "App") { Namespace = "App.Shell", TypeKind = TypeKind.Class },
            new CodeNode("App.Shell.Screens.MainScreen", "MainScreen", "App.Shell.Screens.MainScreen", NodeKind.Type, "App")
            {
                Namespace = "App.Shell.Screens",
                TypeKind = TypeKind.Class
            },
            new CodeNode("App.Shell.ViewModels.MainVm", "MainVm", "App.Shell.ViewModels.MainVm", NodeKind.Type, "App")
            {
                Namespace = "App.Shell.ViewModels",
                TypeKind = TypeKind.Class
            }
        };
        var cycleEdges = new List<DependencyEdge>
        {
            new("App.Shell.Host", "App.Shell.Screens.MainScreen", DependencyKind.MethodCall),
            new("App.Shell.Screens.MainScreen", "App.Shell.ViewModels.MainVm", DependencyKind.FieldOrProperty),
            new("App.Shell.ViewModels.MainVm", "App.Shell.Screens.MainScreen", DependencyKind.MethodCall),
            new("App.Shell.ViewModels.MainVm", "App.Shell.Host", DependencyKind.TypeReference)
        };
        var cycleGraph = new CodeGraph("C:/repo", cycleNodes, cycleEdges);
        var analyzer = new ArchitectureAnalyzerService();
        var cycleReport = analyzer.CheckRules(cycleGraph, [new NoCyclesRule("NC-1", "No cycles", "", RuleSeverity.Error, NodeKind.Namespace)]);
        Assert.Single(cycleReport.Violations);
        Assert.Null(cycleReport.SuppressedCycles);
        Assert.Contains("App.Shell.Screens -> App.Shell.ViewModels -> App.Shell.Screens", cycleReport.Violations[0].Message);

        // 3. Invalid YAML severity, scope, type_kind, and unknown metric fail loudly instead of silent pass
        var provider = new YamlRuleSetProvider();
        Assert.Throws<InvalidOperationException>(() => provider.ParseYaml("version: 1\nrules:\n  - id: R1\n    type: no_cycles\n    severity: catastrophic"));
        Assert.Throws<InvalidOperationException>(() => provider.ParseYaml("version: 1\nrules:\n  - id: R1\n    type: no_cycles\n    scope: galaxy"));
        Assert.Throws<InvalidOperationException>(() => provider.ParseYaml("version: 1\nrules:\n  - id: R1\n    type: naming_convention\n    type_kind: Foobar\n    pattern: \"I*\""));

        var badMetricRule = new MaxMetricRule("M-BAD", "Bad metric", "", RuleSeverity.Warning, "nonexistent_metric", 10);
        var badMetricReport = analyzer.CheckRules(cycleGraph, [badMetricRule]);
        Assert.Single(badMetricReport.Violations);
        Assert.Equal(RuleSeverity.Error, badMetricReport.Violations[0].Severity);
        Assert.Contains("Unknown metric 'nonexistent_metric'", badMetricReport.Violations[0].Message);

        // 4. XAML event handlers + Razor @code method calls + Keyed DI & TryAdd semantics
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "UiAndDi.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "MainWindow.xaml", """
                <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        x:Class="UiAndDi.MainWindow">
                    <Button Click="OnSaveClick" />
                </Window>
                """);

            WriteFile(tempDir, "MainWindow.xaml.cs", """
                namespace UiAndDi;
                public sealed class MainWindow
                {
                    private void OnSaveClick(object sender, System.EventArgs e) => SaveInternal();
                    private void SaveInternal() { }
                    private void TotallyUnusedMethod() { }
                }
                """);

            WriteFile(tempDir, "Components/LobbyPage.razor", """
                @page "/lobby"
                @inject UiAndDi.SessionState Session
                <button @onclick="HandleClick">Go</button>
                @code {
                    private void HandleClick() => Session.Lobby.CreateRoom();
                }
                """);

            WriteFile(tempDir, "Services.cs", """
                namespace UiAndDi;
                public interface ILobbyService { void CreateRoom(); void NeverCalled(); }
                public sealed class LobbyService : ILobbyService { public void CreateRoom() { } public void NeverCalled() { } }
                public sealed class SessionState { public ILobbyService Lobby { get; } = new LobbyService(); }
                public interface IKeyed { }
                public sealed class KeyedImpl : IKeyed { }
                public interface IHandler { }
                public sealed class HandlerA : IHandler { }
                public sealed class HandlerB : IHandler { }
                public interface IServiceCollection { }
                public static class DiExtensions
                {
                    public static IServiceCollection AddKeyedSingleton<TService, TImpl>(this IServiceCollection s, object key) => s;
                    public static IServiceCollection TryAddScoped<TService, TImpl>(this IServiceCollection s) => s;
                }
                """);

            WriteFile(tempDir, "Program.cs", """
                using UiAndDi;
                IServiceCollection services = null!;
                services.AddKeyedSingleton<IKeyed, KeyedImpl>("a");
                services.AddKeyedSingleton<IKeyed, KeyedImpl>("b");
                services.TryAddScoped<IHandler, HandlerA>();
                services.TryAddScoped<IHandler, HandlerB>();
                var w = new MainWindow();
                System.Console.WriteLine(w);
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "UiAndDi.csproj"), new ExtractionOptions(IncludeMethods: true));

            // Keyed DI keeps distinct keys (2), TryAdd skips second IHandler (1) -> total 3
            var diReport = analyzer.AnalyzeDi(snap.Graph);
            Assert.Equal(2, diReport.Registrations.Count(r => r.ServiceTypeId == "UiAndDi.IKeyed"));
            var handlerReg = Assert.Single(diReport.Registrations, r => r.ServiceTypeId == "UiAndDi.IHandler");
            Assert.Equal("UiAndDi.HandlerA", handlerReg.ImplementationTypeId);

            // Dead-code method scope: XAML Click="OnSaveClick" & SaveInternal reachable; Razor Session.Lobby.CreateRoom reachable; TotallyUnusedMethod & NeverCalled dead
            var dead = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(dead.Candidates, c => c.FullName.Contains("OnSaveClick"));
            Assert.DoesNotContain(dead.Candidates, c => c.FullName.Contains("SaveInternal"));
            Assert.DoesNotContain(dead.Candidates, c => c.FullName.Contains("ILobbyService.CreateRoom"));
            Assert.Contains(dead.Candidates, c => c.FullName.Contains("TotallyUnusedMethod"));
            Assert.Contains(dead.Candidates, c => c.FullName.Contains("ILobbyService.NeverCalled"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task KeyedDiResolution_MatchesByServiceKey_WithoutFalseCaptives()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "KeyedDiProbe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "Program.cs", """
                using KeyedDiProbe;

                IServiceCollection services = null!;
                services.AddKeyedScoped<OnlyKeyed>("blue");
                services.AddSingleton<NeedsUnkeyed>();
                services.AddScoped<OnlyUnkeyed>();
                services.AddSingleton<NeedsKeyedBlueOnUnkeyed>();
                services.AddSingleton<NeedsKeyedRedOnBlue>();
                services.AddSingleton<NeedsKeyedBlueMatch>();
                services.AddKeyedScoped<WildcardDep>(KeyedService.AnyKey);
                services.AddSingleton<NeedsAnyKey>();
                services.AddSingleton<NeedsWildcardUnkeyed>();

                namespace KeyedDiProbe
                {
                    public interface IServiceCollection { }
                    public static class KeyedService { public static readonly object AnyKey = new(); }

                    [System.AttributeUsage(System.AttributeTargets.Parameter)]
                    public sealed class FromKeyedServicesAttribute(object key) : System.Attribute
                    {
                        public object Key { get; } = key;
                    }

                    public static class DiExtensions
                    {
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddScoped<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddKeyedScoped<T>(this IServiceCollection s, object key) => s;
                    }

                    public sealed class OnlyKeyed { }
                    public sealed class OnlyUnkeyed { }
                    public sealed class WildcardDep { }

                    public sealed class NeedsUnkeyed(OnlyKeyed dep) { }
                    public sealed class NeedsKeyedBlueOnUnkeyed([FromKeyedServices("blue")] OnlyUnkeyed dep) { }
                    public sealed class NeedsKeyedRedOnBlue([FromKeyedServices("red")] OnlyKeyed dep) { }
                    public sealed class NeedsKeyedBlueMatch([FromKeyedServices("blue")] OnlyKeyed dep) { }
                    public sealed class NeedsAnyKey([FromKeyedServices("anything")] WildcardDep dep) { }
                    public sealed class NeedsWildcardUnkeyed(WildcardDep dep) { }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "KeyedDiProbe.csproj"));
            var report = new ArchitectureAnalyzerService().AnalyzeDi(snap.Graph);

            // Keyed/unkeyed mismatches must NOT produce false captives
            Assert.DoesNotContain(report.CaptiveDependencies, c => c.ConsumerTypeId.EndsWith("NeedsUnkeyed"));
            Assert.DoesNotContain(report.CaptiveDependencies, c => c.ConsumerTypeId.EndsWith("NeedsKeyedBlueOnUnkeyed"));
            Assert.DoesNotContain(report.CaptiveDependencies, c => c.ConsumerTypeId.EndsWith("NeedsKeyedRedOnBlue"));
            Assert.DoesNotContain(report.CaptiveDependencies, c => c.ConsumerTypeId.EndsWith("NeedsWildcardUnkeyed"));

            // Matching key ("blue" -> "blue") and KeyedService.AnyKey -> keyed parameter MUST report captive
            Assert.Contains(report.CaptiveDependencies, c =>
                c.ConsumerTypeId.EndsWith("NeedsKeyedBlueMatch") &&
                c.DependencyPath.Contains("[key=blue]", StringComparison.Ordinal));
            Assert.Contains(report.CaptiveDependencies, c =>
                c.ConsumerTypeId.EndsWith("NeedsAnyKey") &&
                c.DependencyPath.Contains("[key=anything]", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void AnalyzerDiagnostics_RejectsUnknownCategory_AndYamlHidesClrTypes()
    {
        var analyzer = new ArchitectureAnalyzerService();
        var graph = new CodeGraph("/repo", [], [], new CodeGraphOptions
        {
            AnalyzersLoadedCount = 120,
            AvailableAnalyzerCategories = ["Design", "Maintainability", "Performance", "Security"]
        });

        var ex = Assert.Throws<ArgumentException>(() =>
            analyzer.GetAnalyzerDiagnostics(graph, categories: ["badCategory"]));
        Assert.Contains("Unknown analyzer category", ex.Message);
        Assert.Contains("badCategory", ex.Message);
        Assert.Contains("Design", ex.Message);

        // Valid category with 0 diagnostics succeeds
        var validReport = analyzer.GetAnalyzerDiagnostics(graph, categories: ["Security"]);
        Assert.Equal(0, validReport.TotalDiagnostics);

        // 'all' succeeds
        var allReport = analyzer.GetAnalyzerDiagnostics(graph, categories: ["all"]);
        Assert.Equal(0, allReport.TotalDiagnostics);

        // Malformed YAML type error must not leak assembly-qualified CLR names
        var yamlProvider = new YamlRuleSetProvider();
        var yamlEx = Assert.Throws<InvalidDataException>(() =>
            yamlProvider.ParseYaml("version: [1, 2]\nrules: []\n"));
        Assert.DoesNotContain("System.Int32", yamlEx.Message);
        Assert.DoesNotContain("System.Private.CoreLib", yamlEx.Message);
        Assert.Contains("expected an integer", yamlEx.Message, StringComparison.OrdinalIgnoreCase);

        // Required YAML rule fields and unsupported glob brackets must fail fast
        Assert.Throws<InvalidOperationException>(() => yamlProvider.ParseYaml("version: 1\nrules:\n  - id: F1\n    type: forbid_dependency\n"));
        Assert.Throws<InvalidOperationException>(() => yamlProvider.ParseYaml("version: 1\nrules:\n  - id: M1\n    type: max_metric\n    metric: lcom4\n"));
        Assert.Throws<InvalidOperationException>(() => yamlProvider.ParseYaml("version: 1\nrules:\n  - id: G1\n    type: forbid_dependency\n    from: \"App.[*\"\n    to: [\"App.Infra.*\"]\n"));
        var scalarToRules = yamlProvider.ParseYaml("version: 1\nrules:\n  - id: L1\n    type: forbid_dependency\n    from: \"App.*\"\n    to: \"App.Infra.*\"\n");
        Assert.Single(scalarToRules);
    }
}

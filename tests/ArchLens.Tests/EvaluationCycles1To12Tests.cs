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

public sealed class EvaluationCycles1To12Tests
{
    [Fact]
    public async Task Cycle2Regressions_AncestorConfig_BranchDi_VirtualOverride_SyntaxDegraded()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. Ancestor .archlens.yaml discovery stops at .git
            Directory.CreateDirectory(Path.Combine(tempDir, ".git"));
            WriteFile(tempDir, ".archlens.yaml", "version: 1\nrules: []\n");
            var nestedDir = Path.Combine(tempDir, "src", "MyProj");
            Directory.CreateDirectory(nestedDir);
            Assert.Equal(Path.Combine(tempDir, ".archlens.yaml"), YamlRuleSetProvider.DiscoverConfigFile(nestedDir));

            // 2. Branch-aware TryAdd, ServiceDescriptor.Replace, virtual method live override, and syntax-error degraded detection
            WriteFile(nestedDir, "MyProj.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(nestedDir, "Program.cs", """
                using MyProj;
                IServiceCollection services = null!;
                var fakeMode = args.Length > 0;
                if (fakeMode)
                {
                    services.TryAddSingleton<IGame, FakeGame>();
                }
                else
                {
                    services.TryAddSingleton<IGame, RealGame>();
                }
                services.Replace(ServiceDescriptor.Singleton<IRecorder, AuditRecorder>());
                new DerivedRunner().Run();

                namespace MyProj
                {
                    public enum ServiceLifetime { Singleton, Scoped, Transient }
                    public sealed class ServiceDescriptor
                    {
                        public static ServiceDescriptor Singleton<TService, TImpl>() => new();
                    }
                    public interface IServiceCollection { }
                    public static class DiExt
                    {
                        public static IServiceCollection TryAddSingleton<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection Replace(this IServiceCollection s, ServiceDescriptor d) => s;
                    }
                    public interface IGame { }
                    public sealed class FakeGame : IGame { public FakeGame(string x) { } }
                    public sealed class RealGame : IGame { public RealGame(string x) { } }
                    public interface IRecorder { }
                    public sealed class AuditRecorder : IRecorder { public AuditRecorder(string x) { } }
                    public class BaseRunner { public virtual void Run() { } public virtual void DeadVirtual() { } }
                    public sealed class DerivedRunner : BaseRunner { public override void Run() { } }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(nestedDir, "MyProj.csproj"), new ExtractionOptions(IncludeMethods: true));
            var analyzer = new ArchitectureAnalyzerService();

            // Both if/else TryAdd registrations AND ServiceDescriptor.Replace must be captured
            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.Registrations, r => r.ImplementationTypeId == "MyProj.FakeGame");
            Assert.Contains(di.Registrations, r => r.ImplementationTypeId == "MyProj.RealGame");
            Assert.Contains(di.Registrations, r => r.ImplementationTypeId == "MyProj.AuditRecorder");

            // Dead code (method scope): RealGame/AuditRecorder ctors and BaseRunner.Run() must NOT be dead; BaseRunner.DeadVirtual() MUST be dead
            var dead = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(dead.Candidates, c => c.FullName.Contains("RealGame.RealGame"));
            Assert.DoesNotContain(dead.Candidates, c => c.FullName.Contains("AuditRecorder.AuditRecorder"));
            Assert.DoesNotContain(dead.Candidates, c => c.FullName.Contains("BaseRunner.Run()"));
            Assert.Contains(dead.Candidates, c => c.FullName.Contains("BaseRunner.DeadVirtual()"));

            // 3. Syntax error file must mark LoadStatus.Degraded = true and record RoslynSyntax diagnostic
            WriteFile(nestedDir, "Broken.cs", "namespace MyProj; public class Broken { public void Bad( { } }");
            var brokenSnap = await extractor.ExtractAsync(Path.Combine(nestedDir, "MyProj.csproj"));
            Assert.NotNull(brokenSnap.Graph.LoadStatus);
            Assert.True(brokenSnap.Graph.LoadStatus!.Degraded);
            Assert.Contains(brokenSnap.Graph.Diagnostics, d => d.Source == "RoslynSyntax");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle3Regressions_RazorPrecision_InlineCode_DbContextFactory_NamedHttpClient_CompileError()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "BlazorAndDi.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "Components/Layout/MainLayout.razor", """
                @namespace BlazorAndDi.Components.Layout
                <div><NavMenu /></div>
                """);

            WriteFile(tempDir, "Components/Layout/NavMenu.razor", """
                @namespace BlazorAndDi.Components.Layout
                <a href="/">Home</a>
                <a href="@AppRoutes.Ghost">Ghost</a>
                <p>@("Home.Title")</p>
                """);

            WriteFile(tempDir, "Components/Pages/Home.razor", """
                @page "/"
                @layout MainLayout
                @namespace BlazorAndDi.Components.Pages
                <h1>Welcome</h1>
                @code {
                    private int _count;
                    protected override void OnInitialized() { if (_count == 0) Increment(); }
                    private void Increment() { _count++; }
                    private void NeverCalledHelper() { if (_count > 10) _count = 0; }
                }
                """);

            WriteFile(tempDir, "Components/Widgets/Ghost.razor", """
                @namespace BlazorAndDi.Components.Widgets
                <span>Never rendered</span>
                """);

            WriteFile(tempDir, "Program.cs", """
                using BlazorAndDi;

                IServiceCollection services = null!;
                services.AddDbContextFactory<AppDb>();
                services.AddSingleton<BadDirectDbConsumer>();
                services.AddHttpClient("Telegram");
                System.Console.WriteLine(AppRoutes.Ghost);

                namespace BlazorAndDi
                {
                    public static class AppRoutes { public const string Ghost = "/ghost"; }
                    public interface IServiceCollection { }
                    public static class DiExtensions
                    {
                        public static IServiceCollection AddDbContextFactory<TContext>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddHttpClient(this IServiceCollection s, string name) => s;
                    }
                    public sealed class AppDb { }
                    public sealed class BadDirectDbConsumer(AppDb db) { }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "BlazorAndDi.csproj"), new ExtractionOptions(IncludeMethods: true));
            var analyzer = new ArchitectureAnalyzerService();

            // 1. Plain HTML text "Home" and "@AppRoutes.Ghost" must NOT fabricate NavMenu -> Home or NavMenu -> Ghost edges (0 namespace cycles!)
            var nsGraph = analyzer.GetDependencyGraph(snap.Graph, NodeKind.Namespace);
            Assert.Empty(nsGraph.Cycles);
            Assert.DoesNotContain(snap.Graph.Edges, e => e.FromId.EndsWith("NavMenu") && e.ToId.EndsWith(".Home"));
            Assert.DoesNotContain(snap.Graph.Edges, e => e.FromId.EndsWith("NavMenu") && e.ToId.EndsWith(".Ghost"));
            // @layout MainLayout MUST create a real Pages -> Layout edge
            Assert.Contains(snap.Graph.Edges, e => e.FromId.EndsWith(".Home") && e.ToId.EndsWith(".MainLayout"));

            // 2. Ghost.razor is unreferenced -> dead in type scope
            var deadTypes = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Type, profile: "app");
            Assert.Contains(deadTypes.Candidates, c => c.FullName.EndsWith(".Ghost"));

            // 3. Inline @code metrics & method dead code on Home.razor
            var homeNode = snap.Graph.FindNode("BlazorAndDi.Components.Pages.Home");
            Assert.NotNull(homeNode);
            Assert.True(homeNode!.CyclomaticComplexity > 0);
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("Home.NeverCalledHelper"));
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("Home.OnInitialized"));
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("Home.Increment"));

            // 4. AddDbContextFactory registers IDbContextFactory<AppDb> (Singleton) + AppDb (Scoped) -> catches captive; named AddHttpClient does NOT register string
            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.Registrations, r => r.ServiceTypeId == "Microsoft.EntityFrameworkCore.IDbContextFactory<BlazorAndDi.AppDb>" && r.Lifetime == ServiceLifetimeKind.Singleton);
            Assert.Contains(di.Registrations, r => r.ServiceTypeId == "BlazorAndDi.AppDb" && r.Lifetime == ServiceLifetimeKind.Scoped);
            Assert.DoesNotContain(di.Registrations, r => r.ServiceTypeId == "string" || r.ImplementationTypeId == "System.String");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId.EndsWith("BadDirectDbConsumer"));

            // 5. Top-level YAML exclude applies to no_dead_code
            var yamlProvider = new YamlRuleSetProvider();
            var rules = yamlProvider.ParseYaml("""
                version: 1
                exclude:
                  - "*.Widgets.*"
                rules:
                  - id: DC-1
                    type: no_dead_code
                    scope: type
                    profile: app
                """);
            var check = analyzer.CheckRules(snap.Graph, rules);
            Assert.DoesNotContain(check.Violations, v => v.Message.Contains("Ghost"));

            // 6. Semantic compile error marks project degraded
            WriteFile(tempDir, "Uncompilable.cs", "namespace BlazorAndDi; public sealed class Uncompilable { private readonly TotallyMissingType _x = null!; }");
            var brokenSnap = await extractor.ExtractAsync(Path.Combine(tempDir, "BlazorAndDi.csproj"));
            Assert.True(brokenSnap.Graph.LoadStatus?.Degraded == true);
            Assert.Contains(brokenSnap.Graph.Diagnostics, d => d.Source == "RoslynCompiler");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle4Fixes_CsprojProjectRefsStableCycleDiffBlazorMethodsFactoryDiAndSqlServiceKey()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. Single .csproj extraction includes <ProjectReference> closure
            WriteFile(tempDir, "Lib/Lib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Lib/SecretLib.cs", "namespace Lib; public sealed class SecretLib { public string Ping() => \"ok\"; }");

            WriteFile(tempDir, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Lib\Lib.csproj" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "App/Components/ChatPanel.razor", """
                @namespace App.Components
                <div class="@CssClass">@Label</div>
                @code {
                    public event Action? Changed;
                    private string CssClass => ComputeCss();
                    private string Label => "ok";
                    protected override void OnInitialized() { Changed += OnChanged; }
                    private void OnChanged() { }
                    private string ComputeCss() => "chat";
                    public void ScrollToBottom() { }
                    private void TrulyDeadRazorMethod() { }
                }
                """);
            WriteFile(tempDir, "App/Program.cs", """
                using App;
                using App.Components;
                using Lib;

                var lib = new SecretLib();
                System.Console.WriteLine(lib.Ping());

                IServiceCollection services = null!;
                services.AddScoped<ScopedRepo>();
                services.AddSingleton<ISingletonFacade>(sp => { _ = sp.GetRequiredService<ScopedRepo>(); return new SingletonFacade(); });
                services.AddKeyedSingleton<IKeyedSvc, KeyedSvcImpl>("primary");

                var holder = new ChatHolder();
                holder.Trigger();

                namespace App
                {
                    public interface IServiceProviderEx { T GetRequiredService<T>(); }
                    public interface IServiceCollection { }
                    public static class DiExt
                    {
                        public static IServiceCollection AddScoped<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<TService>(this IServiceCollection s, Func<IServiceProviderEx, TService> factory) => s;
                        public static IServiceCollection AddKeyedSingleton<TService, TImpl>(this IServiceCollection s, object key) => s;
                    }
                    public sealed class ScopedRepo { }
                    public interface ISingletonFacade { }
                    public sealed class SingletonFacade : ISingletonFacade { }
                    public interface IKeyedSvc { }
                    public sealed class KeyedSvcImpl : IKeyedSvc { }

                    public sealed class NoOpAdapter
                    {
                        public void A() { }
                        public Task B() => Task.CompletedTask;
                        public void C() { }
                    }

                    public sealed record BigDtoRecord(string A, string B, string C, string D, string E, string F, string G);

                    public sealed class ChatHolder
                    {
                        private readonly ChatPanel _panel = new();
                        public void Trigger() => _panel.ScrollToBottom();
                    }
                }
                """);
            WriteFile(tempDir, "App/ChatPanel.razor.g.cs", """
                // <auto-generated/>
                namespace App.Components
                {
                    public partial class ChatPanel { public void ScrollToBottom() { } }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "App", "App.csproj"), new ExtractionOptions(IncludeMethods: true));
            var analyzer = new ArchitectureAnalyzerService();

            // ProjectReference Lib must be loaded when analyzing App/App.csproj directly
            Assert.Contains(snap.Graph.Nodes, n => n.Id == "Lib.SecretLib");
            var forbidRule = new YamlRuleSetProvider().ParseYaml("""
                version: 1
                rules:
                  - id: NO-LIB
                    type: forbid_dependency
                    from: "App.*"
                    to: ["Lib.*"]
                """);
            var check = analyzer.CheckRules(snap.Graph, forbidRule);
            Assert.Contains(check.Violations, v => v.RuleId == "NO-LIB" && v.TargetNodeId == "Lib.SecretLib");

            // Blazor @code methods: event subscription (OnChanged), property call (ComputeCss), Roslyn call (ScrollToBottom) are live; TrulyDeadRazorMethod is dead
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("ChatPanel.OnChanged"));
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("ChatPanel.ComputeCss"));
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("ChatPanel.ScrollToBottom"));
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("ChatPanel.TrulyDeadRazorMethod"));

            // Factory lambda captive dependency detection (sp.GetRequiredService<ScopedRepo>(), even with parameterless ctor!)
            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.CaptiveDependencies, c =>
                (c.ConsumerTypeId == "App.SingletonFacade" || c.ConsumerTypeId == "App.ISingletonFacade") &&
                c.DependencyTypeId == "App.ScopedRepo");

            // SQL di_registrations exposes service_key column
            var sqlEngine = new GraphSqlQueryEngine();
            var sqlRes = sqlEngine.Execute(snap.Graph, "SELECT service_type_id, service_key FROM di_registrations WHERE service_key IS NOT NULL");
            Assert.Single(sqlRes.Rows);
            Assert.Equal("primary", sqlRes.Rows[0]["service_key"]?.ToString());

            // No-op adapter gets LCOM4 = 0/1 (not flagged by max_metric lcom4), and BigDtoRecord is excluded from constructor_params
            var noOpNode = snap.Graph.FindNode("App.NoOpAdapter");
            Assert.NotNull(noOpNode);
            Assert.True(noOpNode!.Lcom4 <= 1);
            var metricRules = new YamlRuleSetProvider().ParseYaml("""
                version: 1
                rules:
                  - id: C-LCOM
                    type: max_metric
                    metric: lcom4
                    threshold: 2
                  - id: C-CTOR
                    type: max_metric
                    metric: constructor_params
                    threshold: 5
                """);
            var metricCheck = analyzer.CheckRules(snap.Graph, metricRules);
            Assert.DoesNotContain(metricCheck.Violations, v => v.RuleId == "C-LCOM" && v.NodeId == "App.NoOpAdapter");
            Assert.DoesNotContain(metricCheck.Violations, v => v.RuleId == "C-CTOR" && v.NodeId == "App.BigDtoRecord");

            // 2. DiffSnapshots matches cycle violations stably by cycleKey even when sample edge / edge count changes
            var cycNodes = new List<CodeNode>
            {
                new CodeNode("N.A.T1", "T1", "N.A.T1", NodeKind.Type, "P") { Namespace = "N.A", TypeKind = TypeKind.Class },
                new CodeNode("N.A.T2", "T2", "N.A.T2", NodeKind.Type, "P") { Namespace = "N.A", TypeKind = TypeKind.Class },
                new CodeNode("N.B.U1", "U1", "N.B.U1", NodeKind.Type, "P") { Namespace = "N.B", TypeKind = TypeKind.Class }
            };
            var baseEdges = new List<DependencyEdge>
            {
                new("N.A.T1", "N.B.U1", DependencyKind.MethodCall),
                new("N.B.U1", "N.A.T1", DependencyKind.MethodCall)
            };
            var currEdges = new List<DependencyEdge>
            {
                new("N.A.T1", "N.B.U1", DependencyKind.MethodCall),
                new("N.A.T2", "N.B.U1", DependencyKind.MethodCall),
                new("N.B.U1", "N.A.T1", DependencyKind.MethodCall)
            };
            var cycRule = new NoCyclesRule("NO-CYC", "No cycles", "desc", RuleSeverity.Error, NodeKind.Namespace);
            var baseSnap = new ArchitectureSnapshot("b", "C:/repo", DateTimeOffset.UtcNow, new CodeGraph("C:/repo", cycNodes, baseEdges));
            var currSnap = new ArchitectureSnapshot("c", "C:/repo", DateTimeOffset.UtcNow, new CodeGraph("C:/repo", cycNodes, currEdges));
            var diff = analyzer.DiffSnapshots(baseSnap, currSnap, [cycRule]);
            Assert.Empty(diff.NewViolations);
            Assert.Empty(diff.ResolvedViolations);

            // 3. Unknown max_metric marks ConfigurationError = true (not VacuousConfiguration)
            var badMetricRules = new YamlRuleSetProvider().ParseYaml("""
                version: 1
                rules:
                  - id: BAD-M
                    type: max_metric
                    metric: nonexistent_metric
                    threshold: 5
                """);
            var badMetricReport = analyzer.CheckRules(snap.Graph, badMetricRules);
            Assert.True(badMetricReport.ConfigurationError);
            Assert.False(badMetricReport.VacuousConfiguration);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle5Fixes_RecursiveSrcDiscoveryTfmWarningEmptyRulesQueryLoadStatusAndMcpGuards()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "src/SubProj/SubProj.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/SubProj/Alpha.cs", "namespace SubProj; public sealed class Alpha { public int Value() => 42; }");
            WriteFile(tempDir, "empty.yaml", "version: 1\nrules: []\n");
            WriteFile(tempDir, "notes.txt", "not yaml");

            var srcDir = Path.Combine(tempDir, "src");
            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);

            // 1. Recursive src/ discovery works without top-level .sln
            Assert.True(extractor.CanHandle(srcDir));
            var snap = await extractor.ExtractAsync(srcDir);
            Assert.Contains(snap.Graph.Nodes, n => n.Id == "SubProj.Alpha");

            // 2. Completely unmatched TargetFramework throws ArgumentException listing available TFMs
            var tfmEx = await Assert.ThrowsAsync<ArgumentException>(() =>
                extractor.ExtractAsync(srcDir, new ExtractionOptions(TargetFramework: "net2.0")));
            Assert.Contains("net2.0", tfmEx.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("net10.0", tfmEx.Message, StringComparison.OrdinalIgnoreCase);

            // 3. export_diagram emits zero-match filter comment
            var mermaid = GraphVisualizer.Export(snap.Graph, "mermaid", NodeKind.Namespace, "NoMatch.*");
            Assert.Contains("%% No namespace nodes matched filter 'NoMatch.*'", mermaid);

            // 4. MCP tool guards: empty explicit rulesPath, non-YAML rulesPath hint, hotspots fields=name, diff mutual exclusion, query loadStatus
            var degradedStatus = new GraphLoadStatus("roslyn", 2, 1, 1, Degraded: true, Approximate: false, Note: "1 project failed");
            var degradedGraph = new CodeGraph(srcDir, snap.Graph.Nodes, snap.Graph.Edges, new CodeGraphOptions
            {
                Projects = snap.Graph.Projects,
                LoadStatus = degradedStatus,
                AnalyzersLoadedCount = 10,
                AvailableAnalyzerCategories = ["Design"]
            });
            var analyzer = new ArchitectureAnalyzerService();
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(degradedGraph)]);
            var tools = new ArchLensTools(sessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Empty explicit rulesPath errors instead of silently falling back
            var emptyRulesRes = await tools.CheckRulesAsync(srcDir, rulesPath: Path.Combine(tempDir, "empty.yaml"));
            Assert.True(emptyRulesRes.IsError);
            var emptyRulesJson = ((ModelContextProtocol.Protocol.TextContentBlock)emptyRulesRes.Content[0]).Text;
            Assert.Contains("0 rules", emptyRulesJson);

            // Non-YAML rulesPath gets YAML hint (not .slnx/.sln hint)
            var badExtRes = await tools.CheckRulesAsync(srcDir, rulesPath: Path.Combine(tempDir, "notes.txt"));
            Assert.True(badExtRes.IsError);
            var badExtJson = ((ModelContextProtocol.Protocol.TextContentBlock)badExtRes.Content[0]).Text;
            Assert.Contains(".yaml or .yml", badExtJson);

            // hotspots accepts 'name' in fields
            var hsRes = await tools.GetHotspotsAsync(srcDir, fields: "name,cyclomaticComplexity");
            Assert.NotEqual(true, hsRes.IsError);

            // diff rejects saveBaseline + resetBaseline together
            var diffRes = await tools.DiffAgainstBaselineAsync(srcDir, saveBaseline: true, resetBaseline: true);
            Assert.True(diffRes.IsError);

            // query returns loadStatus on degraded graph
            var qRes = await tools.QueryGraphSqlAsync(srcDir, sql: "SELECT COUNT(*) AS c FROM nodes");
            Assert.NotEqual(true, qRes.IsError);
            var qJson = ((ModelContextProtocol.Protocol.TextContentBlock)qRes.Content[0]).Text;
            Assert.Contains("\"loadStatus\"", qJson);
            Assert.Contains("\"degraded\":true", qJson);

            // analyzers 0-result note mentions elevateToWarning
            var azReport = analyzer.GetAnalyzerDiagnostics(degradedGraph, ["Design"], 50, RuleSeverity.Info);
            Assert.NotNull(azReport.Note);
            Assert.Contains("elevateToWarning", azReport.Note);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle6Fixes_MultiProjectSrcDiscoveryBaselineScopeWarningYamlValidationDiConsumersAndDiffCycles()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. Recursive src/ with multiple projects referencing each other must NOT throw "'Lib' is already part of the workspace"
            WriteFile(tempDir, "src/Core/Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/Core/IUnused.cs", "namespace Core; public interface IUnused { } public sealed class UnusedImpl : IUnused { }");
            WriteFile(tempDir, "src/App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\Core\Core.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/App/Program.cs", """
                using Core;
                App.IServiceCollection s = null!;
                s.AddSingleton<IUnused, UnusedImpl>();
                namespace App
                {
                    public interface IServiceCollection { }
                    public static class DiExt { public static IServiceCollection AddSingleton<T1, T2>(this IServiceCollection s) => s; }
                }
                """);

            var srcDir = Path.Combine(tempDir, "src");
            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(srcDir);
            Assert.Contains(snap.Graph.Projects, p => p.Name == "Core");
            Assert.Contains(snap.Graph.Projects, p => p.Name == "App");

            // 2. DI ConsumerCount excludes the DI registration site itself -> 0 consumers for registered-but-uninjected interface
            var analyzer = new ArchitectureAnalyzerService();
            var di = analyzer.AnalyzeDi(snap.Graph);
            var unusedSingle = di.SingleImplementationInterfaces.Single(s => s.InterfaceTypeId == "Core.IUnused");
            Assert.True(unusedSingle.IsDiRegistered);
            Assert.Equal(0, unusedSingle.ConsumerCount);

            // 3. BaselineStore.GetScopeMismatchWarning flags includeMethods and backend differences
            var baseGraph = new CodeGraph(srcDir, snap.Graph.Nodes, snap.Graph.Edges, new CodeGraphOptions
            {
                Projects = snap.Graph.Projects,
                LoadStatus = new GraphLoadStatus("roslyn", 2, 2, 0, false, false)
            });
            var currGraph = new CodeGraph(srcDir, snap.Graph.Nodes, snap.Graph.Edges, new CodeGraphOptions
            {
                Projects = snap.Graph.Projects,
                LoadStatus = new GraphLoadStatus("roslyn", 2, 2, 0, false, false),
                MethodsIncluded = true
            });
            var warn = BaselineStore.GetScopeMismatchWarning(
                new ArchitectureSnapshot("b", srcDir, DateTimeOffset.UtcNow, baseGraph),
                new ArchitectureSnapshot("c", srcDir, DateTimeOffset.UtcNow, currGraph));
            Assert.NotNull(warn);
            Assert.Contains("includeMethods", warn);

            // 4. YAML validation rejects invalid no_dead_code.profile and out-of-range god_class.min_conditions
            var yaml = new YamlRuleSetProvider();
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: D1\n    type: no_dead_code\n    profile: bogus\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: G1\n    type: god_class\n    min_conditions: 9\n"));

            // 5. YAML rootNamespaceOverride actually scopes rules
            var overriddenRules = yaml.ParseYaml("version: 1\nroot_namespace: WrongRoot\nrules:\n  - id: S1\n    type: slice_isolation\n    segment: Features\n", rootNamespaceOverride: "RealRoot");
            var sliceRule = Assert.IsType<SliceIsolationRule>(Assert.Single(overriddenRules));
            var sliceNodes = new List<CodeNode>
            {
                new CodeNode("RealRoot.Features.A.Foo", "Foo", "RealRoot.Features.A.Foo", NodeKind.Type, "P") { Namespace = "RealRoot.Features.A", TypeKind = TypeKind.Class },
                new CodeNode("RealRoot.Features.B.Bar", "Bar", "RealRoot.Features.B.Bar", NodeKind.Type, "P") { Namespace = "RealRoot.Features.B", TypeKind = TypeKind.Class }
            };
            var sliceCheck = analyzer.CheckRules(new CodeGraph("C:/repo", sliceNodes, [new("RealRoot.Features.A.Foo", "RealRoot.Features.B.Bar", DependencyKind.MethodCall)]), [sliceRule]);
            Assert.Single(sliceCheck.Violations);

            // 6. DiffSnapshots suppresses pure parent-child namespace cycles just like check/overview
            var pcBase = new ArchitectureSnapshot("b", "C:/repo", DateTimeOffset.UtcNow, new CodeGraph("C:/repo", [], []));
            var pcNodes = new List<CodeNode>
            {
                new CodeNode("Acme.Parent.P", "P", "Acme.Parent.P", NodeKind.Type, "P") { Namespace = "Acme.Parent", TypeKind = TypeKind.Class },
                new CodeNode("Acme.Parent.Child.C", "C", "Acme.Parent.Child.C", NodeKind.Type, "P") { Namespace = "Acme.Parent.Child", TypeKind = TypeKind.Class }
            };
            var pcEdges = new List<DependencyEdge>
            {
                new("Acme.Parent.P", "Acme.Parent.Child.C", DependencyKind.MethodCall),
                new("Acme.Parent.Child.C", "Acme.Parent.P", DependencyKind.MethodCall)
            };
            var pcCurr = new ArchitectureSnapshot("c", "C:/repo", DateTimeOffset.UtcNow, new CodeGraph("C:/repo", pcNodes, pcEdges));
            var pcDiff = analyzer.DiffSnapshots(pcBase, pcCurr);
            Assert.Empty(pcDiff.AddedCycles);
            Assert.Equal(0, pcDiff.CycleCountDelta);

            // 7. MCP di_analysis and analyzers reject direct .dll files
            var fakeDll = Path.Combine(tempDir, "Fake.dll");
            File.WriteAllBytes(fakeDll, [0x4D, 0x5A]);
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(snap.Graph)]);
            var tools = new ArchLensTools(sessions, analyzer, new GraphSqlQueryEngine(), [yaml]);
            var diDllRes = await tools.AnalyzeDiAsync(fakeDll);
            Assert.True(diDllRes.IsError);
            var azDllRes = await tools.GetAnalyzerDiagnosticsAsync(fakeDll);
            Assert.True(azDllRes.IsError);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle7Fixes_CycleSuppressionDiFactoryAndOptionsLcom4DeadCodeInterfacesYamlLayersAndDiffVacuous()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. Cycle suppression: pure ancestor-descendant chain Root -> Root.Sub -> Root.Sub.Deeper -> Root is suppressed as parent_child,
            //    while non-parent Probe.Feature <-> Probe.Migrations MUST be reported as a real cycle!
            var cycNodes = new List<CodeNode>
            {
                new CodeNode("Probe.Root.R", "R", "Probe.Root.R", NodeKind.Type, "P") { Namespace = "Probe.Root", TypeKind = TypeKind.Class },
                new CodeNode("Probe.Root.Sub.S", "S", "Probe.Root.Sub.S", NodeKind.Type, "P") { Namespace = "Probe.Root.Sub", TypeKind = TypeKind.Class },
                new CodeNode("Probe.Root.Sub.Deeper.D", "D", "Probe.Root.Sub.Deeper.D", NodeKind.Type, "P") { Namespace = "Probe.Root.Sub.Deeper", TypeKind = TypeKind.Class },
                new CodeNode("Probe.Feature.F", "F", "Probe.Feature.F", NodeKind.Type, "P") { Namespace = "Probe.Feature", TypeKind = TypeKind.Class },
                new CodeNode("Probe.Migrations.M", "M", "Probe.Migrations.M", NodeKind.Type, "P") { Namespace = "Probe.Migrations", TypeKind = TypeKind.Class }
            };
            var cycEdges = new List<DependencyEdge>
            {
                new("Probe.Root.R", "Probe.Root.Sub.S", DependencyKind.FieldOrProperty),
                new("Probe.Root.Sub.S", "Probe.Root.Sub.Deeper.D", DependencyKind.FieldOrProperty),
                new("Probe.Root.Sub.Deeper.D", "Probe.Root.R", DependencyKind.FieldOrProperty),
                new("Probe.Feature.F", "Probe.Migrations.M", DependencyKind.FieldOrProperty),
                new("Probe.Migrations.M", "Probe.Feature.F", DependencyKind.FieldOrProperty)
            };
            var analyzer = new ArchitectureAnalyzerService();
            var cycGraph = new CodeGraph("C:/repo", cycNodes, cycEdges);
            var cycDep = analyzer.GetDependencyGraph(cycGraph, NodeKind.Namespace);
            Assert.Equal(1, cycDep.TotalCycleCount);
            Assert.Equal(1, cycDep.SuppressedCycles?["parent_child"]);

            // 2. YAML strictness: custom layer keys accepted, invalid layer glob / numeric type_kind / unsupported scope rejected
            var yaml = new YamlRuleSetProvider();
            var customLayerRules = yaml.ParseYaml("version: 1\npreset: clean-architecture\nlayers:\n  custom_layer: ['A.*']\n");
            Assert.NotEmpty(customLayerRules);
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\npreset: clean-architecture\nlayers:\n  domain: ['A.[Core]*']\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: N1\n    type: naming_convention\n    target: '*'\n    pattern: 'I*'\n    type_kind: '99'\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: M1\n    type: max_metric\n    metric: lcom4\n    threshold: 2\n    scope: project\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: D1\n    type: no_dead_code\n    scope: project\n"));

            // 3. DiffSnapshots sets VacuousConfiguration when rootNamespace matches 0 types
            var baseSnap = new ArchitectureSnapshot("b", "C:/repo", DateTimeOffset.UtcNow, cycGraph);
            var cleanRules = ArchitecturePresets.CreateRules("clean-architecture", "Missing.Root");
            var diffVacuous = analyzer.DiffSnapshots(baseSnap, baseSnap, cleanRules, rootNamespace: "Missing.Root");
            Assert.True(diffVacuous.VacuousConfiguration);

            // 4. End-to-end Roslyn: DI factory/instance registrations must NOT trigger constructor-based captive FPs;
            //    AddDbContext<T> must register DbContextOptions<T> as Scoped; block-bodied no-op & stateless converter LCOM4<=1;
            //    interface method whose implementation is invoked directly must NOT be flagged dead.
            WriteFile(tempDir, "SemProbe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Program.cs", """
                using SemProbe;
                IServiceCollection services = null!;
                services.AddScoped<IScoped, ScopedImpl>();
                services.AddSingleton<IManualFactory>(sp => new ManualFactory(new ScopedImpl()));
                services.AddSingleton<IManualInstance>(new ManualInstance(new ScopedImpl()));
                services.AddDbContext<ProbeDb>();
                services.AddSingleton<SingletonTakesDbOptions>();
                services.AddClaimsPrincipalFactory<MyClaimsFactory>();
                new UsedContract().Used();

                namespace Microsoft.EntityFrameworkCore
                {
                    public class DbContextOptions<TContext> { }
                }
                namespace SemProbe
                {
                    public interface IServiceProviderEx { T GetRequiredService<T>(); }
                    public interface IServiceCollection { }
                    public static class DiExt
                    {
                        public static IServiceCollection AddScoped<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s, T1 instance) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s, System.Func<IServiceProviderEx, T1> factory) => s;
                        public static IServiceCollection AddDbContext<TContext>(this IServiceCollection s) => s;
                        public static IServiceCollection AddClaimsPrincipalFactory<T>(this IServiceCollection s) => s;
                    }
                    public interface IScoped { }
                    public sealed class ScopedImpl : IScoped { }
                    public interface IManualFactory { }
                    public sealed class ManualFactory(IScoped scoped) : IManualFactory { }
                    public interface IManualInstance { }
                    public sealed class ManualInstance(IScoped scoped) : IManualInstance { }
                    public sealed class ProbeDb { }
                    public sealed class SingletonTakesDbOptions(Microsoft.EntityFrameworkCore.DbContextOptions<ProbeDb> opts) { }
                    public sealed class MyClaimsFactory { public MyClaimsFactory(IScoped s) { } }

                    public sealed class BlockNoOpSeeder
                    {
                        private readonly int _x = 1;
                        public int Start() => _x;
                        public System.Threading.Tasks.Task StopAsync() { return System.Threading.Tasks.Task.CompletedTask; }
                    }

                    public abstract class BaseWithProp { public abstract bool Flag { get; } }
                    public sealed class StatelessSub : BaseWithProp
                    {
                        public override bool Flag => true;
                        public int Read() => 1;
                        public int Write() => 2;
                    }

                    public interface IUsedContract { void Used(); void NeverCalled(); }
                    public sealed class UsedContract : IUsedContract
                    {
                        public void Used() { }
                        public void NeverCalled() { }
                    }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "SemProbe.csproj"), new ExtractionOptions(IncludeMethods: true));

            // DI checks
            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemProbe.ManualFactory");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemProbe.ManualInstance");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemProbe.SingletonTakesDbOptions" && c.DependencyTypeId.Contains("DbContextOptions<SemProbe.ProbeDb>"));

            // LCOM4 checks: block-bodied StopAsync no-op and stateless subclass both <= 1
            Assert.True(snap.Graph.FindNode("SemProbe.BlockNoOpSeeder")!.Lcom4 <= 1);
            Assert.True(snap.Graph.FindNode("SemProbe.StatelessSub")!.Lcom4 <= 1);

            // Dead code method scope: IUsedContract.Used() and MyClaimsFactory ctor are live; IUsedContract.NeverCalled() is dead
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("IUsedContract.Used"));
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("MyClaimsFactory"));
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("IUsedContract.NeverCalled"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle8Fixes_MapHandler_AnyKeyConsumer_DbFactoryOptions_HttpClientFactory_MigrationSiblings_SqlNocase_Acknowledged()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. Migration sibling cycle (OrdinaryFeature.App -> Migrations.First -> Migrations.Second -> OrdinaryFeature.App) must NOT be suppressed
            var migNodes = new List<CodeNode>
            {
                new CodeNode("OrdinaryFeature.App.Entry", "Entry", "OrdinaryFeature.App.Entry", NodeKind.Type, "App") { Namespace = "OrdinaryFeature.App", TypeKind = TypeKind.Class },
                new CodeNode("OrdinaryFeature.Migrations.First.A", "A", "OrdinaryFeature.Migrations.First.A", NodeKind.Type, "App")
                {
                    Namespace = "OrdinaryFeature.Migrations.First",
                    TypeKind = TypeKind.Class
                },
                new CodeNode("OrdinaryFeature.Migrations.Second.B", "B", "OrdinaryFeature.Migrations.Second.B", NodeKind.Type, "App")
                {
                    Namespace = "OrdinaryFeature.Migrations.Second",
                    TypeKind = TypeKind.Class
                }
            };
            var migEdges = new List<DependencyEdge>
            {
                new("OrdinaryFeature.App.Entry", "OrdinaryFeature.Migrations.First.A", DependencyKind.MethodCall),
                new("OrdinaryFeature.Migrations.First.A", "OrdinaryFeature.Migrations.Second.B", DependencyKind.MethodCall),
                new("OrdinaryFeature.Migrations.Second.B", "OrdinaryFeature.App.Entry", DependencyKind.MethodCall)
            };
            var migGraph = new CodeGraph(tempDir, migNodes, migEdges);
            var migCheck = analyzer.CheckRules(migGraph, [new NoCyclesRule("CYC-1", "No cycles", "", RuleSeverity.Error, NodeKind.Namespace)]);
            Assert.Single(migCheck.Violations);

            // 2. RoslynCodeGraphExtractor.ResolveTargetFile rejects compiled .dll with NotSupportedException (maps to unsupported_target in MCP)
            var fakeDll = Path.Combine(tempDir, "Fake.dll");
            File.WriteAllBytes(fakeDll, [0x4D, 0x5A]);
            var dllEx = Assert.Throws<NotSupportedException>(() => RoslynCodeGraphExtractor.ResolveTargetFile(fakeDll));
            Assert.Contains("backend 'auto' or 'il'", dllEx.Message, StringComparison.OrdinalIgnoreCase);

            // 3. GetAnalyzerDiagnostics keeps categories when all diagnostics are hidden by minSeverity
            var diagGraph = new CodeGraph(tempDir, [], [], new CodeGraphOptions
            {
                AnalyzerDiagnostics = [new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Info, "msg", null, "App")],
                AnalyzersLoadedCount = 10,
                AvailableAnalyzerCategories = ["Design", "Maintainability", "Performance"]
            });
            var diagRep = analyzer.GetAnalyzerDiagnostics(diagGraph, categories: ["Performance"], minSeverity: RuleSeverity.Warning);
            Assert.Equal(0, diagRep.TotalDiagnostics);
            Assert.Equal(1, diagRep.HiddenBySeverityCount);
            Assert.Contains("Performance", diagRep.Categories);

            // 4. Roslyn extraction: Map() handler, GetKeyedServices(KeyedService.AnyKey), AddDbContextFactory DbContextOptions<T>,
            //    AddHttpClient IHttpClientFactory, { ; ; } LCOM4, MethodCall ConsumerCount from Program, NoDeadCodeRule acknowledged reporting,
            //    and SQL COLLATE NOCASE + syntax typo classification.
            WriteFile(tempDir, "C8Probe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Program.cs", """
                using C8Probe;
                IServiceCollection services = null!;
                IEndpointRouteBuilder endpoints = null!;
                services.AddKeyedScoped<IKeyedSvc, KeyedScopedImpl>("alpha");
                services.AddSingleton<IAnyKeyHolder>(sp => new AnyKeyHolder(sp.GetKeyedServices<IKeyedSvc>(KeyedService.AnyKey)));
                services.AddDbContextFactory<FactoryDb>(ServiceLifetime.Scoped);
                services.AddSingleton<SingletonTakesFactoryOptions>();
                services.AddHttpClient("default");
                services.AddSingleton<IDispatch, DispatchImpl>();
                endpoints.Map("/ws", RelayHandlers.HandleWs);
                endpoints.MapGet("/run", (IDispatch d) => d.Go());

                namespace Microsoft.EntityFrameworkCore
                {
                    public class DbContextOptions<TContext> { }
                }
                namespace C8Probe
                {
                    public enum ServiceLifetime { Singleton, Scoped, Transient }
                    public static class KeyedService { public static readonly object AnyKey = new(); }
                    public interface IServiceProviderEx
                    {
                        System.Collections.Generic.IEnumerable<T> GetKeyedServices<T>(object? key);
                    }
                    public interface IServiceCollection { }
                    public interface IEndpointRouteBuilder { }
                    public static class DiExt
                    {
                        public static IServiceCollection AddKeyedScoped<T1, T2>(this IServiceCollection s, object key) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s, System.Func<IServiceProviderEx, T1> factory) => s;
                        public static IServiceCollection AddDbContextFactory<TContext>(this IServiceCollection s, ServiceLifetime lifetime) => s;
                        public static IServiceCollection AddHttpClient(this IServiceCollection s, string name) => s;
                        public static void Map(this IEndpointRouteBuilder b, string pattern, System.Action handler) { }
                        public static void MapGet(this IEndpointRouteBuilder b, string pattern, System.Action<IDispatch> handler) { }
                    }

                    public interface IKeyedSvc { }
                    public sealed class KeyedScopedImpl : IKeyedSvc { }
                    public interface IAnyKeyHolder { }
                    public sealed class AnyKeyHolder(System.Collections.Generic.IEnumerable<IKeyedSvc> items) : IAnyKeyHolder { }
                    public sealed class FactoryDb { }
                    public sealed class SingletonTakesFactoryOptions(Microsoft.EntityFrameworkCore.DbContextOptions<FactoryDb> opts) { }

                    public interface IDispatch { void Go(); }
                    public sealed class DispatchImpl : IDispatch { public void Go() { } }

                    public static class RelayHandlers
                    {
                        public static void HandleWs() { }
                        public static void TrulyDeadHandler() { }
                    }

                    public sealed class EmptySemiClass
                    {
                        private readonly int _x = 1;
                        public int Read() => _x;
                        public void NoOp() { ; ; }
                    }

                    internal sealed class AckDeadType { }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "C8Probe.csproj"), new ExtractionOptions(IncludeMethods: true));

            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "C8Probe.AnyKeyHolder" && c.ResolvedImplementationTypeId == "C8Probe.KeyedScopedImpl");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "C8Probe.SingletonTakesFactoryOptions" && c.DependencyTypeId.Contains("DbContextOptions<C8Probe.FactoryDb>"));
            Assert.Contains(di.Registrations, r => r.ServiceTypeId == "System.Net.Http.IHttpClientFactory" && r.Lifetime == ServiceLifetimeKind.Singleton);
            var dispatchSingle = di.SingleImplementationInterfaces.First(s => s.InterfaceTypeId == "C8Probe.IDispatch");
            Assert.True(dispatchSingle.ConsumerCount >= 1);

            Assert.True(snap.Graph.FindNode("C8Probe.EmptySemiClass")!.Lcom4 <= 1);

            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("RelayHandlers.HandleWs"));
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("RelayHandlers.TrulyDeadHandler"));

            // NoDeadCodeRule surfaces acknowledged symbols separately on RuleCheckReport
            var ackRule = new NoDeadCodeRule("DEAD-1", "No dead code", "", RuleSeverity.Warning,
                acknowledged: [new DeadCodeAcknowledgement("C8Probe.AckDeadType", "Reflection loaded")]);
            var ackCheck = analyzer.CheckRules(snap.Graph, [ackRule]);
            Assert.DoesNotContain(ackCheck.Violations, v => v.NodeId == "C8Probe.AckDeadType");
            Assert.NotNull(ackCheck.AcknowledgedDeadCode);
            Assert.Contains(ackCheck.AcknowledgedDeadCode!, a => a.Symbol == "C8Probe.AckDeadType");

            // SQL COLLATE NOCASE matches camelCase/lowercase enum filters + typo gives ArgumentException
            var sqlEngine = new GraphSqlQueryEngine();
            var lowerNodes = sqlEngine.Execute(snap.Graph, "SELECT COUNT(*) AS c FROM nodes WHERE kind = 'type'");
            var pascalNodes = sqlEngine.Execute(snap.Graph, "SELECT COUNT(*) AS c FROM nodes WHERE kind = 'Type'");
            Assert.Equal(pascalNodes.Rows[0]["c"], lowerNodes.Rows[0]["c"]);
            Assert.True(Convert.ToInt64(lowerNodes.Rows[0]["c"]) > 0);
            var lowerDi = sqlEngine.Execute(snap.Graph, "SELECT COUNT(*) AS c FROM di_registrations WHERE lifetime = 'singleton'");
            Assert.True(Convert.ToInt64(lowerDi.Rows[0]["c"]) > 0);

            var typoEx = Assert.Throws<ArgumentException>(() => GraphSqlQueryEngine.ValidateReadOnlySql("SELEC name FROM metrics"));
            Assert.Contains("Did you mean SELECT", typoEx.Message);
            Assert.Throws<InvalidOperationException>(() => GraphSqlQueryEngine.ValidateReadOnlySql("DELETE FROM nodes"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle9Fixes_MethodBodyCompileError_OverlappingForbid_ImpactInterfaceBridge_AnalyzersNamespaceFilter_YamlStrictKeys()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. Overlapping forbid_dependency: narrower from ("App.Features.Cart.*") inside broader to ("App.Features.*")
            //    must STILL flag Cart -> Orders while excluding Cart -> Cart!
            var forbidNodes = new List<CodeNode>
            {
                new CodeNode("App.Features.Cart.CartService", "CartService", "App.Features.Cart.CartService", NodeKind.Type, "App")
                {
                    Namespace = "App.Features.Cart",
                    TypeKind = TypeKind.Class
                },
                new CodeNode("App.Features.Cart.CartHelper", "CartHelper", "App.Features.Cart.CartHelper", NodeKind.Type, "App")
                {
                    Namespace = "App.Features.Cart",
                    TypeKind = TypeKind.Class
                },
                new CodeNode("App.Features.Orders.OrderInternals", "OrderInternals", "App.Features.Orders.OrderInternals", NodeKind.Type, "App")
                {
                    Namespace = "App.Features.Orders",
                    TypeKind = TypeKind.Class
                }
            };
            var forbidEdges = new List<DependencyEdge>
            {
                new("App.Features.Cart.CartService", "App.Features.Cart.CartHelper", DependencyKind.MethodCall),
                new("App.Features.Cart.CartService", "App.Features.Orders.OrderInternals", DependencyKind.FieldOrProperty)
            };
            var forbidGraph = new CodeGraph(tempDir, forbidNodes, forbidEdges);
            var overlapRule = new ForbidDependencyRule("OV-1", "Cart isolated", "", RuleSeverity.Error, "App.Features.Cart.*", ["App.Features.*"]);
            var overlapViolations = analyzer.CheckRules(forbidGraph, [overlapRule]).Violations;
            Assert.Single(overlapViolations);
            Assert.Equal("App.Features.Orders.OrderInternals", overlapViolations[0].TargetNodeId);

            // 2. Method-level impact bridges implementing method -> interface method callers
            var impactNodes = new List<CodeNode>
            {
                new CodeNode("App.IGameEngine", "IGameEngine", "App.IGameEngine", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Interface },
                new CodeNode("App.GameEngine", "GameEngine", "App.GameEngine", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.Caller", "Caller", "App.Caller", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.IGameEngine.ApplyMove(int)", "ApplyMove", "App.IGameEngine.ApplyMove(int)", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    ContainingTypeId = "App.IGameEngine"
                },
                new CodeNode("App.GameEngine.ApplyMove(int)", "ApplyMove", "App.GameEngine.ApplyMove(int)", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    ContainingTypeId = "App.GameEngine"
                },
                new CodeNode("App.Caller.Run()", "Run", "App.Caller.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.Caller" }
            };
            var impactEdges = new List<DependencyEdge>
            {
                new("App.GameEngine", "App.IGameEngine", DependencyKind.Implements),
                new("App.Caller.Run()", "App.IGameEngine.ApplyMove(int)", DependencyKind.MethodCall)
            };
            var impactGraph = new CodeGraph(tempDir, impactNodes, impactEdges, new CodeGraphOptions { MethodsIncluded = true });
            var impact = analyzer.AnalyzeImpact(impactGraph, "App.GameEngine.ApplyMove(int)")!;
            Assert.Equal(1, impact.DirectDependentsCount);
            Assert.Contains(impact.ImpactedNodes, n => n.NodeId == "App.Caller.Run()");

            // 3. analyzers --filter matches type/namespace via file path AND gives honest non-match note
            var anNodes = new List<CodeNode>
            {
                new CodeNode("App.Infrastructure.Repo", "Repo", "App.Infrastructure.Repo", NodeKind.Type, "App.Infra")
                {
                    Namespace = "App.Infrastructure",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("src/App.Infra/Repo.cs", 1, 1)
                }
            };
            var anDiags = new List<AnalyzerDiagnostic>
            {
                new("CA1822", "Mark static", "Performance", RuleSeverity.Warning, "Make static", new SourceLocation("src/App.Infra/Repo.cs", 10, 5), "App.Infra")
            };
            var anGraph = new CodeGraph(tempDir, anNodes, [], new CodeGraphOptions { AnalyzerDiagnostics = anDiags, AnalyzersLoadedCount = 5, AvailableAnalyzerCategories = ["Performance"] });
            var matchedAn = analyzer.GetAnalyzerDiagnostics(anGraph, categories: ["Performance"], minSeverity: RuleSeverity.Warning, filterPattern: "App.Infrastructure.*");
            Assert.Equal(1, matchedAn.TotalDiagnostics);
            var unmatchedAn = analyzer.GetAnalyzerDiagnostics(anGraph, categories: ["Performance"], minSeverity: RuleSeverity.Warning, filterPattern: "App.DoesNotExist.*");
            Assert.Equal(0, unmatchedAn.TotalDiagnostics);
            Assert.Contains("matched filter 'App.DoesNotExist.*'", unmatchedAn.Note ?? string.Empty);

            // 4. YAML strict keys & version validation
            var yamlProvider = new YamlRuleSetProvider();
            var badVer = Assert.Throws<InvalidDataException>(() => yamlProvider.ParseYaml("version: 999\nrules: []\n"));
            Assert.Contains("Unsupported .archlens.yaml version '999'", badVer.Message);
            var typoKey = Assert.Throws<InvalidDataException>(() => yamlProvider.ParseYaml("version: 1\npresett: ddd\n"));
            Assert.Contains("Unknown YAML key 'presett'", typoKey.Message);
            Assert.DoesNotContain("ArchLensYamlConfig", typoKey.Message);

            // 5. IL extractor throws NotSupportedException (not FileNotFoundException) for existing .cs file
            var csPath = Path.Combine(tempDir, "OnlyOne.cs");
            File.WriteAllText(csPath, "class C {}");
            var ilExtractor = new MetadataCodeGraphExtractor();
            await Assert.ThrowsAsync<NotSupportedException>(() => ilExtractor.ExtractAsync(csPath));

            // 6. Roslyn extractor marks method-body compile errors (CS0103) as Degraded
            var brokenDir = Path.Combine(tempDir, "BrokenMethod");
            WriteFile(brokenDir, "BrokenMethod.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(brokenDir, "Program.cs", "public static class Program { public static void Main() { MissingMethod(); } }");
            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var brokenSnap = await roslyn.ExtractAsync(Path.Combine(brokenDir, "BrokenMethod.csproj"));
            Assert.True(brokenSnap.Graph.LoadStatus?.Degraded);
            Assert.Contains(brokenSnap.Graph.Diagnostics, d => d.Message.Contains("CS0103", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle10Fixes_EditorConfigErrorPreserved_UseMiddlewareLive_PublicApiOverride_YamlGlobAck_LineCountExact()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. YAML top-level exclude and acknowledge validate globs
            var yamlProvider = new YamlRuleSetProvider();
            Assert.Throws<InvalidOperationException>(() => yamlProvider.ParseYaml("version: 1\nexclude:\n  - \"[\"\nrules: []\n"));
            Assert.Throws<InvalidOperationException>(() => yamlProvider.ParseYaml("version: 1\nacknowledge:\n  - symbol: \"[\"\n    reason: bad\nrules: []\n"));

            // 2. DeadCodeAnalyzer explicit treatPublicApiOverride overrides explicit profile
            var libProj = new CodeNode("project:Lib", "Lib", "Lib", NodeKind.Project, "Lib")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
            };
            var pubType = new CodeNode("Lib.PublicDead", "PublicDead", "Lib.PublicDead", NodeKind.Type, "Lib")
            {
                Namespace = "Lib",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
            };
            var libGraph = new CodeGraph(tempDir, [libProj, pubType], []);

            var libWithFalse = analyzer.AnalyzeDeadCode(libGraph, NodeKind.Type, profile: "lib", treatPublicApiOverride: false);
            Assert.Contains(libWithFalse.Candidates, c => c.NodeId == "Lib.PublicDead");
            var appWithTrue = analyzer.AnalyzeDeadCode(libGraph, NodeKind.Type, profile: "app", treatPublicApiOverride: true);
            Assert.DoesNotContain(appWithTrue.Candidates, c => c.NodeId == "Lib.PublicDead");

            // 3. Convention-based UseMiddleware<T>() keeps ctor, InvokeAsync, and private helper live + exact top-level Program LOC
            var mwDir = Path.Combine(tempDir, "MiddlewareApp");
            WriteFile(mwDir, "MiddlewareApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            var programSrc = string.Join("\n", [
                "using MiddlewareApp;",
                "IApplicationBuilder app = null!;",
                "app.UseMiddleware<SessionMiddleware>();",
                "namespace MiddlewareApp",
                "{",
                "    public interface IApplicationBuilder { }",
                "    public static class AppExt { public static IApplicationBuilder UseMiddleware<T>(this IApplicationBuilder b) => b; }",
                "    public sealed class SessionMiddleware(string key)",
                "    {",
                "        public void InvokeAsync() => Helper();",
                "        private void Helper() { _ = key; }",
                "        private void TrulyDead() { }",
                "    }",
                "}"
            ]) + "\n";
            WriteFile(mwDir, "Program.cs", programSrc);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var mwSnap = await roslyn.ExtractAsync(Path.Combine(mwDir, "MiddlewareApp.csproj"), new ExtractionOptions(IncludeMethods: true));
            var mwDead = analyzer.AnalyzeDeadCode(mwSnap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(mwDead.Candidates, c => c.FullName.Contains("SessionMiddleware.SessionMiddleware"));
            Assert.DoesNotContain(mwDead.Candidates, c => c.FullName.Contains("SessionMiddleware.InvokeAsync"));
            Assert.DoesNotContain(mwDead.Candidates, c => c.FullName.Contains("SessionMiddleware.Helper"));
            Assert.Contains(mwDead.Candidates, c => c.FullName.Contains("SessionMiddleware.TrulyDead"));

            // Exact physical line count for top-level Program.cs (14 lines, not 15)
            var progNode = mwSnap.Graph.FindNode("MiddlewareApp.Program")!;
            Assert.Equal(14, progNode.LineCount);

            // 4. --elevate-warnings must NEVER downgrade .editorconfig severity=error (CA1822) to Warning
            var anDir = Path.Combine(tempDir, "AnalyzerErrorProj");
            WriteFile(anDir, ".editorconfig", "root = true\n\n[*.cs]\ndotnet_diagnostic.CA1822.severity = error\n");
            WriteFile(anDir, "AnalyzerErrorProj.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Library</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <AnalysisLevel>latest-recommended</AnalysisLevel>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(anDir, "Code.cs", "namespace AnalyzerErrorProj; public sealed class Sample { public int Compute() => 42; }\n");

            var anSnap = await roslyn.ExtractAsync(
                Path.Combine(anDir, "AnalyzerErrorProj.csproj"),
                new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerCategories: ["Performance"], ElevateAnalyzerSeverity: true));
            var ca1822 = anSnap.Graph.AnalyzerDiagnostics.FirstOrDefault(d => d.Id == "CA1822");
            Assert.NotNull(ca1822);
            Assert.Equal(RuleSeverity.Error, ca1822!.Severity);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle11Fixes_TypedKeyedDiContainerScopeMultiCtorScopedFactoryCaseSensitiveCyclesHybridRazorAndMcpGuards()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. Typed keyed DI (int 1 vs string "1"), isolated local ServiceCollections,
            //    multi-constructor satisfiable selection, scoped factory CreateScope(), and hybrid .razor + .razor.cs
            var diDir = Path.Combine(tempDir, "DiAndRazor");
            WriteFile(diDir, "DiAndRazor.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(diDir, "DiStubs.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }
                    public interface IServiceScope : System.IDisposable { System.IServiceProvider ServiceProvider { get; } }
                    [System.AttributeUsage(System.AttributeTargets.Parameter)]
                    public sealed class FromKeyedServicesAttribute(object key) : System.Attribute { public object Key { get; } = key; }
                    public static class DiExtensions
                    {
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s, System.Func<System.IServiceProvider, T> f) => s;
                        public static IServiceCollection AddScoped<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddKeyedScoped<TService, TImpl>(this IServiceCollection s, object key) => s;
                        public static IServiceCollection AddKeyedSingleton<TService, TImpl>(this IServiceCollection s, object key) => s;
                        public static IServiceScope CreateScope(this System.IServiceProvider sp) => null!;
                        public static T GetRequiredService<T>(this System.IServiceProvider sp) => default!;
                    }
                }
                """);
            WriteFile(diDir, "Program.cs", """
                using Microsoft.Extensions.DependencyInjection;
                namespace DiAndRazor;

                public interface IKey { }
                public sealed class IntScopedKey : IKey { }
                public sealed class StrSingletonKey : IKey { }
                public sealed class NumericConsumer([FromKeyedServices(1)] IKey k) { }
                public sealed class StringConsumer([FromKeyedServices("1")] IKey k) { }

                public sealed class ScopedDep { }
                public sealed class UnregisteredArg { }
                public sealed class MultiCtorSafe
                {
                    public MultiCtorSafe() { }
                    public MultiCtorSafe(ScopedDep dep, UnregisteredArg missing) { }
                }
                public sealed class MultiCtorCaptive
                {
                    public MultiCtorCaptive(ScopedDep dep) { }
                    public MultiCtorCaptive(ScopedDep dep, UnregisteredArg missing) { }
                }
                public sealed class ScopedFactorySafe { }
                public sealed class ContainerBConsumer(ScopedDep dep) { }

                public static class Program
                {
                    public static void Main()
                    {
                        var main = new ServiceCollection();
                        main.AddKeyedScoped<IKey, IntScopedKey>(1);
                        main.AddKeyedSingleton<IKey, StrSingletonKey>("1");
                        main.AddSingleton<NumericConsumer>();
                        main.AddSingleton<StringConsumer>();
                        main.AddScoped<ScopedDep>();
                        main.AddSingleton<MultiCtorSafe>();
                        main.AddSingleton<MultiCtorCaptive>();
                        main.AddSingleton<ScopedFactorySafe>(sp =>
                        {
                            using var scope = sp.CreateScope();
                            _ = scope.ServiceProvider.GetRequiredService<ScopedDep>();
                            return new ScopedFactorySafe();
                        });

                        // Separate local ServiceCollection must NOT cross-resolve ScopedDep from 'main'
                        var isolated = new ServiceCollection();
                        isolated.AddSingleton<ContainerBConsumer>();
                    }
                }
                """);
            WriteFile(diDir, "Hybrid.razor", """
                @page "/hybrid"
                <button @onclick="InlineHandler">Click</button>
                @code {
                    private int _clicks;
                    private void InlineHandler()
                    {
                        if (_clicks > 0 && _clicks < 10)
                        {
                            _clicks++;
                        }
                    }
                    private void UnusedInlineHelper()
                    {
                        if (_clicks == 99) { _clicks = 0; }
                    }
                }
                """);
            WriteFile(diDir, "Hybrid.razor.cs", """
                namespace DiAndRazor;
                public partial class Hybrid
                {
                    public void CodeBehindMethod() { }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(diDir, "DiAndRazor.csproj"), new ExtractionOptions(IncludeMethods: true));

            var di = analyzer.AnalyzeDi(snap.Graph);
            // Keyed int 1 vs string "1" must NOT collide
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "DiAndRazor.NumericConsumer" && c.ResolvedImplementationTypeId == "DiAndRazor.IntScopedKey");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "DiAndRazor.StringConsumer");
            // Multi-constructor: picks longest satisfiable ctor
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "DiAndRazor.MultiCtorSafe");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "DiAndRazor.MultiCtorCaptive");
            // Scoped factory using CreateScope() is scope-safe
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "DiAndRazor.ScopedFactorySafe");
            // Separate local ServiceCollection does not cross-resolve
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "DiAndRazor.ContainerBConsumer");

            // Hybrid .razor + .razor.cs merges @code metrics & methods
            var hybridNode = snap.Graph.FindNode("DiAndRazor.Hybrid")!;
            Assert.True(hybridNode.CyclomaticComplexity >= 5, $"Expected merged @code cyclomatic complexity, got {hybridNode.CyclomaticComplexity}");
            Assert.True(hybridNode.LineCount >= 18, $"Expected merged .razor + .razor.cs LOC, got {hybridNode.LineCount}");
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("Hybrid.InlineHandler"));
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("Hybrid.UnusedInlineHelper"));

            // 2. Case-sensitive namespace cycle suppression (Audit.Upper vs Audit.upper.Child are distinct C# namespaces)
            var caseNodes = new List<CodeNode>
            {
                new CodeNode("Audit.Upper.A", "A", "Audit.Upper.A", NodeKind.Type, "P") { Namespace = "Audit.Upper", TypeKind = TypeKind.Class },
                new CodeNode("Audit.upper.Child.B", "B", "Audit.upper.Child.B", NodeKind.Type, "P") { Namespace = "Audit.upper.Child", TypeKind = TypeKind.Class }
            };
            var caseEdges = new List<DependencyEdge>
            {
                new("Audit.Upper.A", "Audit.upper.Child.B", DependencyKind.TypeReference),
                new("Audit.upper.Child.B", "Audit.Upper.A", DependencyKind.TypeReference)
            };
            var caseGraph = new CodeGraph("C:/repo", caseNodes, caseEdges);
            var caseCheck = analyzer.CheckRules(caseGraph, [new NoCyclesRule("CYC", "No cycles", "", RuleSeverity.Error, NodeKind.Namespace)]);
            Assert.Single(caseCheck.Violations);

            // 3. BaselineStore warns when comparing against a degraded baseline
            var degradedStatus = new GraphLoadStatus("roslyn", 2, 1, 1, true, DegradedProjects: ["Broken"]);
            var degSnap = new ArchitectureSnapshot("deg-1", "C:/repo", DateTimeOffset.UtcNow, new CodeGraph("C:/repo", [], [], new CodeGraphOptions { LoadStatus = degradedStatus }));
            var cleanSnap = new ArchitectureSnapshot("clean-2", "C:/repo", DateTimeOffset.UtcNow, new CodeGraph("C:/repo", [], [], new CodeGraphOptions { LoadStatus = new GraphLoadStatus("roslyn", 2, 2, 0, false) }));
            var scopeWarn = BaselineStore.GetScopeMismatchWarning(degSnap, cleanSnap);
            Assert.NotNull(scopeWarn);
            Assert.Contains("degraded workspace", scopeWarn);

            // 4. GraphVisualizer emits loadStatus comment for approximate/degraded graphs
            var ilGraph = new CodeGraph("C:/repo", caseNodes, caseEdges, new CodeGraphOptions { LoadStatus = new GraphLoadStatus("il", 1, 1, 0, false, Approximate: true, Note: "IL approximate") });
            Assert.Contains("%% LoadStatus: backend=il", GraphVisualizer.Export(ilGraph, "mermaid"));
            Assert.Contains("// LoadStatus: backend=il", GraphVisualizer.Export(ilGraph, "dot"));
            Assert.Contains("// LoadStatus: backend=il", GraphVisualizer.Export(ilGraph, "structurizr"));

            // 5. MCP query allows schema_info without path; dependency_graph omits emptyWindowNote when maxEdges=0
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(caseGraph)]);
            var tools = new ArchLensTools(sessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);
            var schemaSqlRes = await tools.QueryGraphSqlAsync(path: null, sql: "SELECT table_name FROM schema_info WHERE table_name = 'nodes'");
            Assert.NotEqual(true, schemaSqlRes.IsError);
            Assert.Contains("nodes", ((ModelContextProtocol.Protocol.TextContentBlock)schemaSqlRes.Content[0]).Text);

            var ilAnRes = await tools.CheckRulesAsync(diDir, includeAnalyzers: true, backend: "il");
            Assert.True(ilAnRes.IsError);
            var ilAnText = ((ModelContextProtocol.Protocol.TextContentBlock)ilAnRes.Content[0]).Text;
            Assert.Contains("Roslyn source extraction", ilAnText);
            Assert.DoesNotContain(".dll", ilAnText);

            var depZeroEdges = analyzer.GetDependencyGraph(caseGraph, NodeKind.Namespace, maxEdges: 0);
            var depZeroJson = JsonSerializer.Serialize(McpResponseFormatter.FormatDependencyGraph(depZeroEdges, "compact", false, null, requestedMaxEdges: 0), McpResponseFormatter.JsonOptions);
            using var depDoc = JsonDocument.Parse(depZeroJson);
            Assert.False(depDoc.RootElement.TryGetProperty("note", out _));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle12Fixes_ImpactMixedRegistrarDegradedCyclesYamlMethodScopeDiBranchesXamlHybridRazorAndMcpPrompts()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yaml = new YamlRuleSetProvider();

            // 1. Impact keeps real consumer that ALSO registers target in DI (ObjectCreation + MethodCall)
            var impNodes = new List<CodeNode>
            {
                new CodeNode("App.Entry", "Entry", "App.Entry", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.Stable", "Stable", "App.Stable", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.RegOnly", "RegOnly", "App.RegOnly", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class }
            };
            var impEdges = new List<DependencyEdge>
            {
                new("App.Entry", "App.Stable", DependencyKind.GenericArgument),
                new("App.Entry", "App.Stable", DependencyKind.ObjectCreation),
                new("App.Entry", "App.Stable", DependencyKind.MethodCall),
                new("App.Entry", "App.RegOnly", DependencyKind.GenericArgument)
            };
            var impRegs = new List<DiRegistration>
            {
                new("App.Stable", "App.Stable", ServiceLifetimeKind.Singleton, "App.Entry"),
                new("App.RegOnly", "App.RegOnly", ServiceLifetimeKind.Transient, "App.Entry")
            };
            var impGraph = new CodeGraph("C:/repo", impNodes, impEdges, new CodeGraphOptions { DiRegistrations = impRegs });
            var stableImpact = analyzer.AnalyzeImpact(impGraph, "App.Stable", excludeRegistrations: true)!;
            Assert.Equal(1, stableImpact.DirectDependentsCount);
            Assert.Contains(stableImpact.ImpactedNodes, n => n.NodeId == "App.Entry" && n.Category == "consumer");
            var regOnlyImpact = analyzer.AnalyzeImpact(impGraph, "App.RegOnly", excludeRegistrations: true)!;
            Assert.Equal(0, regOnlyImpact.DirectDependentsCount);
            Assert.Equal(1, regOnlyImpact.ExcludedRegistrationCount);

            // 2. check_rules(excludeDegradedProjects: true) excludes namespace cycles wholly inside a degraded project
            var degNodes = new List<CodeNode>
            {
                new CodeNode("ns:Bad.A", "A", "Bad.A", NodeKind.Namespace, "Bad") { Namespace = "Bad.A" },
                new CodeNode("ns:Bad.B", "B", "Bad.B", NodeKind.Namespace, "Bad") { Namespace = "Bad.B" },
                new CodeNode("Bad.A.T1", "T1", "Bad.A.T1", NodeKind.Type, "Bad") { Namespace = "Bad.A", TypeKind = TypeKind.Class },
                new CodeNode("Bad.B.T2", "T2", "Bad.B.T2", NodeKind.Type, "Bad") { Namespace = "Bad.B", TypeKind = TypeKind.Class },
                new CodeNode("Good.A.G1", "G1", "Good.A.G1", NodeKind.Type, "Good") { Namespace = "Good.A", TypeKind = TypeKind.Class }
            };
            var degEdges = new List<DependencyEdge>
            {
                new("Bad.A.T1", "Bad.B.T2", DependencyKind.FieldOrProperty),
                new("Bad.B.T2", "Bad.A.T1", DependencyKind.FieldOrProperty)
            };
            var degStatus = new GraphLoadStatus("roslyn", 2, 1, 1, true, DegradedProjects: ["Bad"]);
            var degGraph = new CodeGraph("C:/repo", degNodes, degEdges, new CodeGraphOptions { LoadStatus = degStatus });
            var degCheck = analyzer.CheckRules(degGraph, [new NoCyclesRule("CYC", "No cycles", "", RuleSeverity.Error, NodeKind.Namespace)], excludeDegradedProjects: true);
            Assert.Empty(degCheck.Violations);
            Assert.Contains("Bad", degCheck.SkippedDegradedProjects ?? []);

            // 3. analyzers type filter respects line ranges within multi-type files
            var spanNodes = new List<CodeNode>
            {
                new CodeNode("App.Stable", "Stable", "App.Stable", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("App/Stable.cs", 2, 1),
                    LineCount = 10
                },
                new CodeNode("App.Other", "Other", "App.Other", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("App/Stable.cs", 15, 1),
                    LineCount = 3
                }
            };
            var spanDiags = new List<AnalyzerDiagnostic>
            {
                new("CA1051", "Fields", "Design", RuleSeverity.Error, "Field", new SourceLocation("App/Stable.cs", 5, 1), "App")
            };
            var spanGraph = new CodeGraph("C:/repo", spanNodes, [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 2, 1)],
                AnalyzerDiagnostics = spanDiags,
                AnalyzersLoadedCount = 10
            });
            Assert.Empty(analyzer.GetAnalyzerDiagnostics(spanGraph, categories: ["all"], filterPattern: "App.Other").Diagnostics);
            Assert.Single(analyzer.GetAnalyzerDiagnostics(spanGraph, categories: ["all"], filterPattern: "App.Stable").Diagnostics);

            // 4. Case-exact EF Migrations suppression (lowercase .migrations is NOT suppressed)
            var migNodes = new List<CodeNode>
            {
                new CodeNode("CaseProbe.Root", "Root", "CaseProbe.Root", NodeKind.Type, "P") { Namespace = "CaseProbe", TypeKind = TypeKind.Class },
                new CodeNode("CaseProbe.migrations.Node", "Node", "CaseProbe.migrations.Node", NodeKind.Type, "P") { Namespace = "CaseProbe.migrations", TypeKind = TypeKind.Class }
            };
            var migEdges = new List<DependencyEdge>
            {
                new("CaseProbe.Root", "CaseProbe.migrations.Node", DependencyKind.FieldOrProperty),
                new("CaseProbe.migrations.Node", "CaseProbe.Root", DependencyKind.FieldOrProperty)
            };
            var migCheck = analyzer.CheckRules(new CodeGraph("C:/repo", migNodes, migEdges), [new NoCyclesRule("CYC", "No cycles", "", RuleSeverity.Error, NodeKind.Namespace, excludeMigrations: true, excludeParentChild: false)]);
            Assert.Single(migCheck.Violations);

            // 5. YAML max_metric rejects lcom4 at method scope, and no_dead_code honors treat_public_api_as_entry_point override with profile
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("""
                version: 1
                rules:
                  - id: BAD-LCOM
                    type: max_metric
                    metric: lcom4
                    threshold: 1
                    scope: method
                """));

            var deadRuleOverride = yaml.ParseYaml("""
                version: 1
                rules:
                  - id: DEAD-1
                    type: no_dead_code
                    profile: app
                    treat_public_api_as_entry_point: true
                """);
            var pubLibGraph = new CodeGraph("C:/repo",
                [
                    new CodeNode("App.Program", "Program", "App.Program", NodeKind.Type, "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class,
                        Accessibility = AccessibilityKind.Public,
                        Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication", ["isEntryPointMain"] = "true" }
                    },
                    new CodeNode("Lib.PublicApi", "PublicApi", "Lib.PublicApi", NodeKind.Type, "Lib")
                    {
                        Namespace = "Lib",
                        TypeKind = TypeKind.Class,
                        Accessibility = AccessibilityKind.Public,
                        Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
                    }
                ], []);
            Assert.Empty(analyzer.CheckRules(pubLibGraph, deadRuleOverride).Violations);

            // 6. Quoted "schema_info" works without path; emptyWindowNote shows on maxNodes=1 but not maxEdges=0; prompts reject empty path and adapt for DLL
            Assert.True(GraphSqlQueryEngine.IsSchemaInfoOnlyQuery("SELECT * FROM \"schema_info\" LIMIT 1"));
            var oneNodeGraph = analyzer.GetDependencyGraph(impGraph, NodeKind.Type, maxNodes: 1);
            var oneNodeJson = JsonSerializer.Serialize(McpResponseFormatter.FormatDependencyGraph(oneNodeGraph, "compact", false, null, requestedMaxEdges: 20), McpResponseFormatter.JsonOptions);
            Assert.Contains("0 edges connect nodes strictly within", oneNodeJson);
            Assert.Throws<ArgumentException>(() => ArchLensPrompts.AuditArchitecture("   "));
            var dllPrompt = ArchLensPrompts.AuditArchitecture("C:\\app\\MyApp.dll", "custom-style");
            Assert.DoesNotContain("includeAnalyzers: true", dllPrompt);
            Assert.DoesNotContain("di_analysis(", dllPrompt);
            Assert.DoesNotContain("preset: \"custom-style\"", dllPrompt);

            // 7. DI conditional branches (if/else) + XAML ResourceDictionary + broken <Import> detection + in-solution dead interface impl
            var projDir = Path.Combine(tempDir, "CondDiAndXaml");
            WriteFile(projDir, "CondDiAndXaml.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(projDir, "Templates.xaml", """
                <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                    xmlns:views="clr-namespace:CondDiAndXaml">
                  <DataTemplate><views:MainPageView /></DataTemplate>
                  <Style TargetType="Button"><Setter Property="views:AttachedProps.Header" Value="Hi" /></Style>
                </ResourceDictionary>
                """);
            WriteFile(projDir, "Code.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }
                    public static class Ext
                    {
                        public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection AddScoped<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s) => s;
                    }
                }
                namespace CondDiAndXaml
                {
                    using Microsoft.Extensions.DependencyInjection;
                    public sealed class MainPageView { }
                    public static class AttachedProps { }
                    public interface IUnusedContract { void NeverCalled(); }
                    public sealed class UnusedImpl : IUnusedContract { public void NeverCalled() { } }
                    public interface IScoped { }
                    public sealed class ScopedImpl : IScoped { }
                    public interface ISender { }
                    public sealed class DevSender(IScoped s) : ISender { }
                    public sealed class ProdSender : ISender { }
                    public sealed class Notifier(ISender s) { }
                    public sealed class BadFuncConsumer(System.Func<IScoped> f) { }

                    public static class Program
                    {
                        public static void Main(string[] args)
                        {
                            var services = new ServiceCollection();
                            services.AddScoped<IScoped, ScopedImpl>();
                            if (args.Length > 0)
                                services.AddScoped<ISender, DevSender>();
                            else
                                services.AddSingleton<ISender, ProdSender>();
                            services.AddSingleton<Notifier>();
                            services.AddSingleton<BadFuncConsumer>();
                            _ = new UnusedImpl();
                        }
                    }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(projDir, "CondDiAndXaml.csproj"), new ExtractionOptions(IncludeMethods: true));
            var di = analyzer.AnalyzeDi(snap.Graph);
            // Conditional if/else branch captive MUST be detected even when else branch is Singleton
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "CondDiAndXaml.Notifier" && c.ResolvedImplementationTypeId == "CondDiAndXaml.DevSender");
            // Unresolvable Func<IScoped> must NOT be flagged as captive
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "CondDiAndXaml.BadFuncConsumer");

            // XAML ResourceDictionary types (MainPageView, AttachedProps) are kept live
            var deadTypes = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Type, profile: "app");
            Assert.DoesNotContain(deadTypes.Candidates, c => c.FullName == "CondDiAndXaml.MainPageView");
            Assert.DoesNotContain(deadTypes.Candidates, c => c.FullName == "CondDiAndXaml.AttachedProps");

            // Method-scope dead code flags BOTH IUnusedContract.NeverCalled and UnusedImpl.NeverCalled consistently
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("IUnusedContract.NeverCalled"));
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("UnusedImpl.NeverCalled"));

            // Broken unconditional <Import> marks workspace degraded (MSB4019)
            var brokenDir = Path.Combine(tempDir, "BrokenImport");
            WriteFile(brokenDir, "BrokenImport.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Import Project="MissingTargetsFile.targets" />
                </Project>
                """);
            WriteFile(brokenDir, "A.cs", "namespace BrokenImport; public class A {}");
            var brokenSnap = await roslyn.ExtractAsync(Path.Combine(brokenDir, "BrokenImport.csproj"));
            Assert.True(brokenSnap.Graph.LoadStatus?.Degraded);
            Assert.Contains(brokenSnap.Graph.Diagnostics, d => d.Message.Contains("MSB4019"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}

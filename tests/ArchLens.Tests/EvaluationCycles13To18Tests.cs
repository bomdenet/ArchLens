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

public sealed class EvaluationCycles13To18Tests
{
    [Fact]
    public async Task Cycle13Fixes_SemanticsCliRulesAndMcpRegression()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. BaselineStore rejects schema-incomplete JSON missing nodes/edges/projects
            var incompleteBaseline = Path.Combine(tempDir, "incomplete-baseline.json");
            File.WriteAllText(incompleteBaseline, """{"version":1,"snapshotId":"s1","targetPath":"App.csproj"}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(incompleteBaseline));

            // 2. HtmlReportGenerator renders degraded banner & withholds "All architecture rules passed" on degraded workspace
            var degradedGraph = new CodeGraph(tempDir, [], [], new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("roslyn", 1, 0, 1, true, false, "Compile errors", ["BadProj"])
            });
            var degradedSnap = new ArchitectureSnapshot("deg-1", Path.Combine(tempDir, "Bad.csproj"), DateTimeOffset.UtcNow, degradedGraph);
            var degradedRulesReport = new RuleCheckReport(1, 0, 0, 0, 0, false, []);
            var html = HtmlReportGenerator.Generate(degradedSnap, degradedRulesReport);
            Assert.Contains("Degraded Workspace", html);
            Assert.DoesNotContain("All architecture rules passed with 0 violations.", html);

            // 3. Top-level exclude applies to preset rules AND custom rule overrides preset rule with same ID (no duplicate IDs)
            var yamlProvider = new YamlRuleSetProvider();
            var yamlRules = yamlProvider.ParseYaml("""
                version: 1
                presets:
                  - clean-architecture
                exclude:
                  - "App.Domain.ExcludedType"
                rules:
                  - id: CLEAN-001
                    name: Custom override
                    severity: info
                    type: forbid_dependency
                    from: "App.Domain.*"
                    to: ["App.Infrastructure.*"]
                """);
            Assert.Single(yamlRules, r => r.Id.Equals("CLEAN-001", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(RuleSeverity.Info, yamlRules.Single(r => r.Id == "CLEAN-001").Severity);

            var cleanGraph = new CodeGraph(tempDir, [
                    new CodeNode("App.Domain.ExcludedType", "ExcludedType", "App.Domain.ExcludedType", NodeKind.Type, "App") { Namespace = "App.Domain", TypeKind = TypeKind.Class },
                    new CodeNode("App.Infrastructure.Repo", "Repo", "App.Infrastructure.Repo", NodeKind.Type, "App") { Namespace = "App.Infrastructure", TypeKind = TypeKind.Class }
                ], [
                    new DependencyEdge("App.Domain.ExcludedType", "App.Infrastructure.Repo", DependencyKind.FieldOrProperty)
                ], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 2, 1)]
            });
            var excludePresetRules = yamlProvider.ParseYaml("""
                version: 1
                preset: clean-architecture
                exclude:
                  - "App.Domain.ExcludedType"
                """);
            var cleanCheck = analyzer.CheckRules(cleanGraph, excludePresetRules);
            Assert.DoesNotContain(cleanCheck.Violations, v => v.RuleId == "CLEAN-001");

            // 4. ArchLensPrompts: standalone preset wording on source targets + honest binary-only directory detection
            var srcPrompt = ArchLensPrompts.AuditArchitecture(Path.Combine(tempDir, "Sample.slnx"), "clean");
            Assert.Contains("standalone", srcPrompt, StringComparison.OrdinalIgnoreCase);
            var binDir = Path.Combine(tempDir, "binonly");
            Directory.CreateDirectory(binDir);
            File.WriteAllBytes(Path.Combine(binDir, "Sample.dll"), [0, 1, 2]);
            var binPrompt = ArchLensPrompts.AuditArchitecture(binDir, "clean");
            Assert.Contains("structural dependency cycles only", binPrompt, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("includeAnalyzers: true", binPrompt);
            Assert.DoesNotContain("di_analysis(", binPrompt);
            Assert.DoesNotContain("sortBy: \"cognitive\"", binPrompt);

            // 5. McpResponseFormatter: fields="all" includes godClassScore & nodeId; missing-sql error does not say "Check SQL syntax"
            var missingSqlResult = McpResponseFormatter.FromException(new ArgumentException("Parameter 'sql' is required (or pass includeSchema: true)."));
            var missingSqlJson = ((ModelContextProtocol.Protocol.TextContentBlock)missingSqlResult.Content[0]).Text;
            Assert.DoesNotContain("Check SQL syntax", missingSqlJson);

            var hsReport = new HotspotsReport(NodeKind.Type, "god_class", 1,
                [new NodeMetrics
                {
                    NodeId = "T1",
                    Name = "T1",
                    Kind = NodeKind.Type,
                    AfferentCoupling = 1,
                    EfferentCoupling = 2,
                    Instability = 0.5,
                    CyclomaticComplexity = 10,
                    MaxMethodComplexity = 10,
                    LineCount = 100,
                    CognitiveComplexity = 5,
                    MaxMethodCognitiveComplexity = 5,
                    Lcom4 = 1
                }],
                Note: "1 record/data type(s) excluded by default; pass a filter (e.g. '*') to include all types.");
            var hsJson = JsonSerializer.Serialize(McpResponseFormatter.FormatHotspots(cleanGraph, hsReport, 0, 5, "all", false));
            Assert.Contains("godClassScore", hsJson);
            Assert.Contains("excluded by default", hsJson);

            var impReport = new ImpactAnalysisResult("T1", "T1", 1, 1, ["App"],
                [new ImpactNode("T2", "T2", "App", 1, null)], false);
            var impJson = JsonSerializer.Serialize(McpResponseFormatter.FormatImpact(impReport, null, 0, 10, false, "all"));
            Assert.Contains("nodeId", impJson);

            // 6. Analyzers: bare filename filter + partial-type declarationSpans scoping
            var partialGraph = new CodeGraph(tempDir, [
                    new CodeNode("Ns.PartialBig", "PartialBig", "Ns.PartialBig", NodeKind.Type, "P")
                    {
                        Namespace = "Ns",
                        TypeKind = TypeKind.Class,
                        Location = new SourceLocation("src/Multi.cs", 3, 1),
                        LineCount = 69,
                        Metadata = new Dictionary<string, string> { ["declarationSpans"] = "src/Multi.cs|3|6;src/PartialBig.Extra.cs|1|66" }
                    },
                    new CodeNode("Ns.LaterType", "LaterType", "Ns.LaterType", NodeKind.Type, "P")
                    {
                        Namespace = "Ns",
                        TypeKind = TypeKind.Class,
                        Location = new SourceLocation("src/Multi.cs", 8, 1),
                        LineCount = 4
                    }
                ], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("P", "P.csproj", "net10.0", [], [], 2, 2)],
                AnalyzerDiagnostics = [
                    new AnalyzerDiagnostic("CA1822", "Mark members as static", "Performance", RuleSeverity.Warning, "OnlyInFirst", new SourceLocation("src/Multi.cs", 5, 1), "P"),
                    new AnalyzerDiagnostic("CA1822", "Mark members as static", "Performance", RuleSeverity.Warning, "LaterMethod", new SourceLocation("src/Multi.cs", 10, 1), "P"),
                    new AnalyzerDiagnostic("CA1822", "Mark members as static", "Performance", RuleSeverity.Warning, "OnlyInSecond", new SourceLocation("src/PartialBig.Extra.cs", 65, 1), "P")
                ],
                AnalyzersLoadedCount = 10
            });
            var filteredPartial = analyzer.GetAnalyzerDiagnostics(partialGraph, minSeverity: RuleSeverity.Info, filterPattern: "*PartialBig");
            Assert.Equal(2, filteredPartial.Diagnostics.Count);
            Assert.Contains(filteredPartial.Diagnostics, d => d.Message == "OnlyInFirst");
            Assert.Contains(filteredPartial.Diagnostics, d => d.Message == "OnlyInSecond");
            Assert.DoesNotContain(filteredPartial.Diagnostics, d => d.Message == "LaterMethod");

            var bareFileFiltered = analyzer.GetAnalyzerDiagnostics(partialGraph, minSeverity: RuleSeverity.Info, filterPattern: "PartialBig.Extra.cs");
            Assert.Single(bareFileFiltered.Diagnostics);
            Assert.Equal("OnlyInSecond", bareFileFiltered.Diagnostics[0].Message);

            // 7. DependencyGraph filtered counts & cross-boundary cycle note
            var cycleGraph = new CodeGraph(tempDir, [
                    new CodeNode("Ns.A.T1", "T1", "Ns.A.T1", NodeKind.Type, "P") { Namespace = "Ns.A", TypeKind = TypeKind.Class },
                    new CodeNode("Ns.B.T2", "T2", "Ns.B.T2", NodeKind.Type, "P") { Namespace = "Ns.B", TypeKind = TypeKind.Class },
                    new CodeNode("Ns.C.T3", "T3", "Ns.C.T3", NodeKind.Type, "P") { Namespace = "Ns.C", TypeKind = TypeKind.Class }
                ], [
                    new DependencyEdge("Ns.A.T1", "Ns.B.T2", DependencyKind.FieldOrProperty),
                    new DependencyEdge("Ns.B.T2", "Ns.A.T1", DependencyKind.FieldOrProperty)
                ], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("P", "P.csproj", "net10.0", [], [], 3, 1)]
            });
            var depRep = analyzer.GetDependencyGraph(cycleGraph, NodeKind.Namespace, filterPattern: "Ns.A");
            Assert.Equal(1, depRep.TotalNodesInScope);
            Assert.Equal(3, depRep.TotalNodesBeforeFilter);
            Assert.NotNull(depRep.Note);

            // 8. Roslyn end-to-end: DbContext optionsLifetime + AddDbContextPool, indirect factory captives, Replace first-only,
            //    extension method DI order, per-method external contract dead code, Razor markup CC & hybrid LCOM4, Directory.Build.props broken import
            var labDir = Path.Combine(tempDir, "SemLab");
            WriteFile(labDir, "SemLab.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(labDir, "A_Extensions.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public enum ServiceLifetime { Singleton = 0, Scoped = 1, Transient = 2 }
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }
                    public sealed class ServiceDescriptor
                    {
                        public static ServiceDescriptor Singleton<TService, TImpl>() => new();
                    }
                    public static class ActivatorUtilities
                    {
                        public static T CreateInstance<T>(System.IServiceProvider sp, params object[] args) => default!;
                    }
                    public static class ServiceProviderServiceExtensions
                    {
                        public static T GetRequiredService<T>(this System.IServiceProvider sp) => default!;
                    }
                    public static class Ext
                    {
                        public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s, System.Func<System.IServiceProvider, T> f) => s;
                        public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection Replace(this IServiceCollection s, ServiceDescriptor d) => s;
                        public static IServiceCollection AddDbContext<T>(this IServiceCollection s, System.Action<object>? o = null, ServiceLifetime contextLifetime = ServiceLifetime.Scoped, ServiceLifetime optionsLifetime = ServiceLifetime.Scoped) => s;
                        public static IServiceCollection AddDbContextPool<T>(this IServiceCollection s, System.Action<object>? o = null) => s;
                    }
                }
                namespace Microsoft.EntityFrameworkCore
                {
                    public sealed class DbContextOptions<T> { }
                }
                namespace SemLab
                {
                    using Microsoft.Extensions.DependencyInjection;
                    public static class DiExtensions
                    {
                        public static IServiceCollection AddInfra(this IServiceCollection s)
                            => s.AddSingleton<IOrderedSvc, OrderedImpl>();
                    }
                }
                """);
            WriteFile(labDir, "Program.cs", """
                namespace SemLab
                {
                    using System;
                    using System.Collections.Generic;
                    using Microsoft.EntityFrameworkCore;
                    using Microsoft.Extensions.DependencyInjection;

                    public interface IScoped { }
                    public sealed class ScopedImpl : IScoped { }

                    public sealed class CtxB { }
                    public sealed class CtxC { }
                    public sealed class CtxBOptionsConsumer(DbContextOptions<CtxB> o) { }
                    public sealed class CtxCOptionsConsumer(DbContextOptions<CtxC> o) { }

                    public sealed class ViaHelper(IScoped s) { }
                    public sealed class ViaAlias(IScoped s) { }
                    public sealed class ViaActivator(IScoped s) { }

                    public interface IOrderedSvc { }
                    public sealed class OrderedImpl : IOrderedSvc { }
                    public sealed class OrderedConsumer(IOrderedSvc s) { }

                    public interface ISecond { }
                    public sealed class SecondA : ISecond { }
                    public sealed class SecondB : ISecond { }
                    public sealed class SecondC : ISecond { }
                    public sealed class SecondCollConsumer(IEnumerable<ISecond> items) { }

                    public interface IUnusedLocal { void Hidden(); }
                    public sealed class LocalPlusDisposable : IUnusedLocal, IDisposable
                    {
                        public void Hidden() { }
                        public void Dispose() { }
                    }

                    public partial class HybridComp
                    {
                        private int _codeBehind;
                        public void UseCodeBehind() { _codeBehind++; }
                    }

                    public static class Program
                    {
                        private static ViaHelper CreateViaHelper(IServiceProvider provider)
                            => new ViaHelper(provider.GetRequiredService<IScoped>());

                        public static void Main()
                        {
                            var services = new ServiceCollection();
                            services.AddScoped<IScoped, ScopedImpl>();

                            services.AddDbContext<CtxB>(_ => { }, ServiceLifetime.Scoped, ServiceLifetime.Singleton);
                            services.AddDbContextPool<CtxC>(_ => { });
                            services.AddSingleton<CtxBOptionsConsumer>();
                            services.AddSingleton<CtxCOptionsConsumer>();

                            services.AddSingleton(sp => CreateViaHelper(sp));
                            services.AddSingleton(sp => { var p = sp; return new ViaAlias(p.GetRequiredService<IScoped>()); });
                            services.AddSingleton(sp => ActivatorUtilities.CreateInstance<ViaActivator>(sp));

                            services.AddScoped<IOrderedSvc, OrderedImpl>();
                            services.AddInfra();
                            services.AddSingleton<OrderedConsumer>();

                            services.AddSingleton<ISecond, SecondA>();
                            services.AddScoped<ISecond, SecondB>();
                            services.Replace(ServiceDescriptor.Singleton<ISecond, SecondC>());
                            services.AddSingleton<SecondCollConsumer>();

                            services.AddSingleton<LocalPlusDisposable>();
                        }
                    }
                }
                """);
            WriteFile(labDir, "MarkupComplex.razor", """
                @page "/markup"
                @if (Flag) { <p>A</p> } else if (Other) { <p>B</p> }
                @foreach (var item in Items) { <span>@item</span> }
                @code {
                    private int _count;
                    public bool Flag { get; set; }
                    public bool Other { get; set; }
                    public System.Collections.Generic.List<int> Items { get; } = new();
                    private void Increment() { _count++; }
                    private void NeverUsed() { }
                }
                """);
            WriteFile(labDir, "HybridComp.razor", """
                @namespace SemLab
                <p>Hybrid</p>
                @code {
                    private int _inline;
                    public void UseInline() { _inline++; }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(labDir, "SemLab.csproj"), new ExtractionOptions(IncludeMethods: true));
            var di = analyzer.AnalyzeDi(snap.Graph);

            // DbContext optionsLifetime=Singleton & AddDbContextPool options=Singleton -> no false captive
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.CtxBOptionsConsumer");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.CtxCOptionsConsumer");

            // Indirect factory resolutions -> all 3 captive
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.ViaHelper");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.ViaAlias");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.ViaActivator");

            // Interprocedural DI ordering: AddScoped then AddInfra (AddSingleton) -> Singleton wins -> no false captive
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.OrderedConsumer");

            // Replace removes only first matching descriptor -> SecondB (Scoped) remains captive for IEnumerable<ISecond>
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "SemLab.SecondCollConsumer" && c.ResolvedImplementationTypeId == "SemLab.SecondB");

            // Method-scope dead code: Hidden() is dead even though class also implements IDisposable; Dispose() stays alive
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains(deadMethods.Candidates, c => c.FullName == "SemLab.LocalPlusDisposable.Hidden()");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName == "SemLab.LocalPlusDisposable.Dispose()");

            // Razor markup control-flow CC >= 4, cognitive >= 3, and trivial no-op method ignored in LCOM4 (= 1)
            var markupNode = snap.Graph.FindNode("SemLab.MarkupComplex");
            Assert.NotNull(markupNode);
            Assert.True(markupNode!.CyclomaticComplexity >= 4, $"Expected CC >= 4, got {markupNode.CyclomaticComplexity}");
            Assert.True(markupNode.CognitiveComplexity >= 3, $"Expected Cognitive >= 3, got {markupNode.CognitiveComplexity}");
            Assert.Equal(1, markupNode.Lcom4);

            // Hybrid Razor LCOM4 merges both halves -> 2 disjoint state clusters
            var hybridNode = snap.Graph.FindNode("SemLab.HybridComp");
            Assert.NotNull(hybridNode);
            Assert.Equal(2, hybridNode!.Lcom4);

            // Directory.Build.props broken unconditional <Import> marks workspace degraded (MSB4019)
            var propsDir = Path.Combine(tempDir, "PropsBroken");
            WriteFile(propsDir, "Directory.Build.props", """
                <Project>
                  <Import Project="does-not-exist.props" />
                </Project>
                """);
            WriteFile(propsDir, "PropsBroken.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(propsDir, "Sample.cs", "namespace PropsBroken; public class Sample {}");
            var propsSnap = await roslyn.ExtractAsync(Path.Combine(propsDir, "PropsBroken.csproj"));
            Assert.True(propsSnap.Graph.LoadStatus?.Degraded);
            Assert.Contains(propsSnap.Graph.Diagnostics, d => d.Message.Contains("MSB4019"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle14Fixes_SemanticsIlCliRulesAndMcpRegression()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. BaselineStore rejects null elements in arrays and warns on partial project scope & includeTests mismatch
            var nullNodeBaseline = Path.Combine(tempDir, "null-node.json");
            File.WriteAllText(nullNodeBaseline, """{"version":1,"snapshotId":"x","targetPath":"y","capturedAt":"2026-01-01T00:00:00Z","nodes":[null],"edges":[],"projects":[]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(nullNodeBaseline));

            var fullSolGraph = new CodeGraph(tempDir, [new CodeNode("project:App", "App", "App", NodeKind.Project, "App"), new CodeNode("project:Core", "Core", "Core", NodeKind.Project, "Core")], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 1, 1), new ArchLens.Model.ProjectInfo("Core", "Core.csproj", "net10.0", [], [], 1, 1)],
                ExcludedTestProjectCount = 1
            });
            var singleProjGraph = new CodeGraph(tempDir, [new CodeNode("project:Core", "Core", "Core", NodeKind.Project, "Core")], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("Core", "Core.csproj", "net10.0", [], [], 1, 1)]
            });
            var withTestsGraph = new CodeGraph(tempDir, [
                    new CodeNode("project:App", "App", "App", NodeKind.Project, "App"),
                    new CodeNode("project:Core", "Core", "Core", NodeKind.Project, "Core"),
                    new CodeNode("project:App.Tests", "App.Tests", "App.Tests", NodeKind.Project, "App.Tests") { Metadata = new Dictionary<string, string> { ["isTestProject"] = "true" } }
                ], [], new CodeGraphOptions
            {
                Projects = [
                    new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 1, 1),
                    new ArchLens.Model.ProjectInfo("Core", "Core.csproj", "net10.0", [], [], 1, 1),
                    new ArchLens.Model.ProjectInfo("App.Tests", "App.Tests.csproj", "net10.0", [], [], 1, 1)
                ]
            });
            var baseSnap = new ArchitectureSnapshot("b1", "Sol.slnx", DateTimeOffset.UtcNow, fullSolGraph);
            var subSnap = new ArchitectureSnapshot("c1", "Core.csproj", DateTimeOffset.UtcNow, singleProjGraph);
            var testsSnap = new ArchitectureSnapshot("c2", "Sol.slnx", DateTimeOffset.UtcNow, withTestsGraph);
            Assert.Contains("target scope differs", BaselineStore.GetScopeMismatchWarning(baseSnap, subSnap) ?? "");
            Assert.Contains("test-project inclusion differs", BaselineStore.GetScopeMismatchWarning(baseSnap, testsSnap) ?? "");

            // 2. Unknown metric rejected even on 0-type graph; rootNamespace matching only a type name is vacuous; type-only hotspot metrics rejected at namespace scope
            var emptyTypeGraph = new CodeGraph(tempDir, [], [], new CodeGraphOptions { Projects = [new ArchLens.Model.ProjectInfo("Empty", "Empty.csproj", "net10.0", [], [], 0, 0)] });
            var badMetricCheck = analyzer.CheckRules(emptyTypeGraph, [new MaxMetricRule("M1", "Bad", "", RuleSeverity.Error, "bogus_metric", 5)]);
            Assert.True(badMetricCheck.ConfigurationError);

            var singleTypeGraph = new CodeGraph(tempDir, [new CodeNode("App.Domain.Entity", "Entity", "App.Domain.Entity", NodeKind.Type, "App") { Namespace = "App.Domain", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 1, 1)]
            });
            var typeAsRootCheck = analyzer.CheckRules(singleTypeGraph, ArchitecturePresets.CreateRules("clean-architecture", "App.Domain.Entity"), rootNamespace: "App.Domain.Entity");
            Assert.True(typeAsRootCheck.VacuousConfiguration);

            Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(singleTypeGraph, sortBy: "lcom4", scope: NodeKind.Namespace));
            Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(singleTypeGraph, sortBy: "ctor", scope: NodeKind.Namespace));
            Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(singleTypeGraph, sortBy: "god_class", scope: NodeKind.Namespace));

            // 3. Absolute path in analyzers --filter matches relative diagnostic path
            var absFile = Path.Combine(tempDir, "src", "Multi.cs");
            var absDiagGraph = new CodeGraph(tempDir, [], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("P", "P.csproj", "net10.0", [], [], 0, 1)],
                AnalyzerDiagnostics = [new AnalyzerDiagnostic("CA1822", "Title", "Performance", RuleSeverity.Warning, "Msg", new SourceLocation("src/Multi.cs", 5, 1), "P")],
                AnalyzersLoadedCount = 1
            });
            var absRes = analyzer.GetAnalyzerDiagnostics(absDiagGraph, minSeverity: RuleSeverity.Info, filterPattern: absFile);
            Assert.Single(absRes.Diagnostics);

            // 4. MCP prompt binary/path fixes, XmlException classification, inspect_symbol incomingNextOffset validation
            var binPrompt = ArchLensPrompts.AuditArchitecture("C:\\out\\App.dll", "clean");
            Assert.DoesNotContain("preset: \"clean-architecture\"", binPrompt);
            Assert.Contains("hotspots(path: \"C:\\\\out\\\\App.dll\", sortBy: \"complexity\")", binPrompt);
            var srcPrompt = ArchLensPrompts.AuditArchitecture("C:\\src\\App.slnx", "clean");
            Assert.Contains("hotspots(path: \"C:\\\\src\\\\App.slnx\", sortBy: \"cognitive\")", srcPrompt);
            var xmlErr = McpResponseFormatter.FromException(new System.Xml.XmlException("Unexpected EOF"));
            var xmlJson = ((ModelContextProtocol.Protocol.TextContentBlock)xmlErr.Content[0]).Text;
            Assert.Contains("\"invalid_operation\"", xmlJson);
            McpResponseFormatter.ValidateInspectSymbolFields("offset,incomingOffset,incomingNextOffset");

            // 5. Roslyn end-to-end: malformed Directory.Build.props (MSB4024), EF Singleton options promotion, repeated DI registration,
            //    [ActivatorUtilitiesConstructor] NOT applied to standard DI, 2-arg ServiceDescriptor instance,
            //    catch-when CC, instance `this.Empty` LCOM4, MVC [NonAction], transitive polymorphic method impact, IsTestProject, colliding Twin assemblies
            var semDir = Path.Combine(tempDir, "Sem14");
            WriteFile(semDir, "Sem14.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(semDir, "Code.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public enum ServiceLifetime { Singleton = 0, Scoped = 1, Transient = 2 }
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }
                    public sealed class ActivatorUtilitiesConstructorAttribute : System.Attribute { }
                    public sealed class ServiceDescriptor
                    {
                        public ServiceDescriptor(System.Type serviceType, object instance) { }
                    }
                    public static class Ext
                    {
                        public static IServiceCollection Add(this IServiceCollection s, ServiceDescriptor d) => s;
                        public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T>(this IServiceCollection s) => s;
                        public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) => s;
                        public static IServiceCollection AddDbContext<T>(this IServiceCollection s, System.Action<object>? o = null, ServiceLifetime contextLifetime = ServiceLifetime.Scoped, ServiceLifetime optionsLifetime = ServiceLifetime.Scoped) => s;
                    }
                }
                namespace Microsoft.EntityFrameworkCore
                {
                    public sealed class DbContextOptions<T> { }
                }
                namespace Microsoft.AspNetCore.Mvc
                {
                    public sealed class NonActionAttribute : System.Attribute { }
                    public abstract class ControllerBase { }
                }
                namespace Sem14
                {
                    using System;
                    using Microsoft.AspNetCore.Mvc;
                    using Microsoft.EntityFrameworkCore;
                    using Microsoft.Extensions.DependencyInjection;

                    public sealed class EfA(DbContextOptions<EfA> o) { }
                    public interface IRepeat { }
                    public sealed class RepScoped : IRepeat { }
                    public sealed class RepSingleton : IRepeat { }
                    public sealed class RepeatRoot(IRepeat r) { }

                    public interface IDep { }
                    public sealed class ScopedDep : IDep { }
                    public sealed class Pinned
                    {
                        [ActivatorUtilitiesConstructor]
                        public Pinned() { }
                        public Pinned(IDep d) { }
                    }

                    public sealed class DescriptorInst { }

                    public sealed class AuditController : ControllerBase
                    {
                        public string Get() => "ok";
                        [NonAction]
                        public string HelperNeverCalled() => "dead";
                    }

                    public sealed class ReadsEmpty
                    {
                        private int Empty = 4;
                        private int _other = 1;
                        public int ReadA() => this.Empty;
                        public int ReadB() => _other;
                    }

                    public static class FilteredCatch
                    {
                        public static int Run(bool handle)
                        {
                            try { return 1; }
                            catch (Exception) when (handle) { return 2; }
                        }
                    }

                    public interface IGo { void Go(); }
                    public sealed class Child : IGo { public void Go() => Target.Work(); }
                    public static class Target { public static void Work() { } }
                    public static class Callers
                    {
                        public static void ViaInterface(IGo g) => g.Go();
                    }

                    public static class Program
                    {
                        public static void Main()
                        {
                            var s = new ServiceCollection();
                            s.AddDbContext<EfA>(_ => { }, ServiceLifetime.Singleton, ServiceLifetime.Scoped);
                            s.AddScoped<IRepeat, RepScoped>();
                            s.AddSingleton<IRepeat, RepSingleton>();
                            s.AddScoped<IRepeat, RepScoped>();
                            s.AddSingleton<RepeatRoot>();
                            s.AddScoped<IDep, ScopedDep>();
                            s.AddSingleton<Pinned>();
                            s.Add(new ServiceDescriptor(typeof(DescriptorInst), new DescriptorInst()));
                        }
                    }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(semDir, "Sem14.csproj"), new ExtractionOptions(IncludeMethods: true));
            var di = analyzer.AnalyzeDi(snap.Graph);

            // EF Singleton context promotes options to Singleton -> NO false captive
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "Sem14.EfA");
            // Repeated Scoped -> Singleton -> Scoped retains final Scoped -> captive!
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "Sem14.RepeatRoot");
            // [ActivatorUtilitiesConstructor] ignored for standard ServiceProvider -> Pinned(IDep) selected -> captive!
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "Sem14.Pinned");
            // 2-arg ServiceDescriptor instance -> Singleton, Impl = DescriptorInst
            var descReg = Assert.Single(di.Registrations, r => r.ServiceTypeId == "Sem14.DescriptorInst");
            Assert.Equal(ServiceLifetimeKind.Singleton, descReg.Lifetime);
            Assert.Equal("Sem14.DescriptorInst", descReg.ImplementationTypeId);

            // MVC [NonAction] is dead, Get() is alive
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains(deadMethods.Candidates, c => c.FullName == "Sem14.AuditController.HelperNeverCalled()");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName == "Sem14.AuditController.Get()");

            // `this.Empty` is not discarded -> LCOM4 = 2
            Assert.Equal(2, snap.Graph.FindNode("Sem14.ReadsEmpty")?.Lcom4);

            // catch-when filter adds +1 -> CC = 3
            var catchMethod = snap.Graph.GetNodes(NodeKind.Method).Single(m => m.FullName.Contains("FilteredCatch.Run"));
            Assert.Equal(3, catchMethod.CyclomaticComplexity);

            // Transitive polymorphic method impact: Target.Work -> Child.Go -> IGo.Go -> Callers.ViaInterface
            var impact = analyzer.AnalyzeImpact(snap.Graph, "Sem14.Target.Work()", maxDepth: 4);
            Assert.NotNull(impact);
            Assert.Contains(impact!.ImpactedNodes, n => n.FullName.Contains("Callers.ViaInterface"));

            // Malformed Directory.Build.props marks workspace degraded (MSB4024)
            var badPropsDir = Path.Combine(tempDir, "BadProps");
            WriteFile(badPropsDir, "Directory.Build.props", "<Project><Broken");
            WriteFile(badPropsDir, "BadProps.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(badPropsDir, "A.cs", "namespace BadProps; public class A {}");
            var badPropsSnap = await roslyn.ExtractAsync(Path.Combine(badPropsDir, "BadProps.csproj"));
            Assert.True(badPropsSnap.Graph.LoadStatus?.Degraded);
            Assert.Contains(badPropsSnap.Graph.Diagnostics, d => d.Message.Contains("MSB4024"));

            // Colliding same-named types across two independent projects produce 4 type nodes & 0 type cycles
            var twinDir = Path.Combine(tempDir, "Twins");
            WriteFile(twinDir, "Twin.slnx", """
                <Solution>
                  <Project Path="TwinA/TwinA.csproj" />
                  <Project Path="TwinB/TwinB.csproj" />
                </Solution>
                """);
            WriteFile(twinDir, "TwinA/TwinA.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            WriteFile(twinDir, "TwinA/Types.cs", "namespace Twins; public class X { public Y? Y { get; set; } } public class Y { }");
            WriteFile(twinDir, "TwinB/TwinB.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            WriteFile(twinDir, "TwinB/Types.cs", "namespace Twins; public class Y { public X? X { get; set; } } public class X { }");
            var twinSnap = await roslyn.ExtractAsync(Path.Combine(twinDir, "Twin.slnx"));
            Assert.Equal(4, twinSnap.Graph.GetNodes(NodeKind.Type).Count());
            Assert.Empty(CycleDetector.FindCycles(twinSnap.Graph, NodeKind.Type));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle15Fixes_MultiTargetNamesServiceDescriptorDiComplexityBaselineAndYamlPresetMerge()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. Multi-target project name normalization without space: "Multi(net10.0)" -> "Multi", "Foo.Tests(net8.0)" -> "Foo.Tests"
            var mtDir = Path.Combine(tempDir, "MultiTfm");
            WriteFile(mtDir, "Multi.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>net8.0;net10.0</TargetFrameworks>
                    <OutputType>Library</OutputType>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(mtDir, "MultiType.cs", "namespace Multi; public sealed class OnlyNet10 { }");
            WriteFile(mtDir, "Foo.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>net8.0;net10.0</TargetFrameworks>
                    <OutputType>Library</OutputType>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(mtDir, "FooTests.cs", "namespace Foo.Tests; public sealed class T { }");
            WriteFile(mtDir, "Multi.slnx", """
                <Solution>
                  <Project Path="Multi.csproj" />
                  <Project Path="Foo.Tests.csproj" />
                </Solution>
                """);
            using var roslynMt = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var mtSnap = await roslynMt.ExtractAsync(Path.Combine(mtDir, "Multi.slnx"), new ExtractionOptions(TargetFramework: "net10.0"));
            Assert.Single(mtSnap.Graph.Projects);
            Assert.Equal("Multi", mtSnap.Graph.Projects[0].Name);
            Assert.Equal(1, mtSnap.Graph.ExcludedTestProjectCount);

            // 2. Preset + YAML rules merge preserves YAML layers:, exclude:, and root_namespace:
            var yamlDir = Path.Combine(tempDir, "YamlMerge");
            var layerOnlyYaml = Path.Combine(yamlDir, "layer-only.yaml");
            WriteFile(yamlDir, "layer-only.yaml", """
                version: 1
                layers:
                  domain: ["L.Api.*"]
                  application: ["L.Application.*"]
                exclude:
                  - "L.Api.Ignored*"
                """);
            var yamlProvider = new YamlRuleSetProvider();
            var mergedRules = yamlProvider.LoadRules(layerOnlyYaml, rootNamespaceOverride: null, extraPresets: ["clean-architecture"]);
            var synthGraph = new CodeGraph(yamlDir, [
                    new CodeNode("L.Api.Controller", "Controller", "L.Api.Controller", NodeKind.Type, "L.Api") { Namespace = "L.Api", TypeKind = TypeKind.Class },
                    new CodeNode("L.Api.IgnoredController", "IgnoredController", "L.Api.IgnoredController", NodeKind.Type, "L.Api") { Namespace = "L.Api", TypeKind = TypeKind.Class },
                    new CodeNode("L.Application.AppService", "AppService", "L.Application.AppService", NodeKind.Type, "L.Application")
                    {
                        Namespace = "L.Application",
                        TypeKind = TypeKind.Class
                    }
                ], [
                    new DependencyEdge("L.Api.Controller", "L.Application.AppService", DependencyKind.FieldOrProperty),
                    new DependencyEdge("L.Api.IgnoredController", "L.Application.AppService", DependencyKind.FieldOrProperty)
                ], new CodeGraphOptions
            {
                Projects = [
                    new ArchLens.Model.ProjectInfo("L.Api", "L.Api.csproj", "net10.0", [], [], 2, 0),
                    new ArchLens.Model.ProjectInfo("L.Application", "L.Application.csproj", "net10.0", [], [], 1, 0)
                ]
            });
            var mergeReport = analyzer.CheckRules(synthGraph, mergedRules);
            Assert.Single(mergeReport.Violations);
            Assert.Equal("CLEAN-001", mergeReport.Violations[0].RuleId);
            Assert.Equal("L.Api.Controller", mergeReport.Violations[0].NodeId);

            // 3. BaselineStore refuses to overwrite existing unrelated non-baseline file and rejects incomplete nested objects
            var snap = new ArchitectureSnapshot("snap-1", tempDir, DateTimeOffset.UtcNow, synthGraph);
            var unrelatedPath = Path.Combine(tempDir, "sentinel.txt");
            File.WriteAllText(unrelatedPath, "DO NOT OVERWRITE");
            Assert.Throws<InvalidOperationException>(() => BaselineStore.Save(unrelatedPath, snap));
            Assert.Equal("DO NOT OVERWRITE", File.ReadAllText(unrelatedPath));

            var baselinePath = Path.Combine(tempDir, ".archlens-baseline.json");
            BaselineStore.Save(baselinePath, snap);
            BaselineStore.Save(baselinePath, snap); // overwriting an existing valid baseline succeeds

            var incompleteProjectsPath = Path.Combine(tempDir, "incomplete-projects.json");
            File.WriteAllText(incompleteProjectsPath, """{"version":1,"snapshotId":"s","targetPath":"t","capturedAt":"2026-01-01T00:00:00Z","nodes":[],"edges":[],"projects":[{}]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(incompleteProjectsPath));

            var missingCapturedAtPath = Path.Combine(tempDir, "missing-captured.json");
            File.WriteAllText(missingCapturedAtPath, """{"version":1,"snapshotId":"s","targetPath":"t","nodes":[],"edges":[],"projects":[]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(missingCapturedAtPath));

            // 4. Persistent SQLite cache detects equal-size edit with preserved mtime via content hashing
            var fpDir = Path.Combine(tempDir, "FpTest");
            var fpCsproj = Path.Combine(fpDir, "FpTest.csproj");
            WriteFile(fpDir, "FpTest.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Library</OutputType>
                  </PropertyGroup>
                </Project>
                """);
            var fpFile = Path.Combine(fpDir, "Sample.cs");
            WriteFile(fpDir, "Sample.cs", "namespace Fp; public class OldType {}");
            var originalMtime = File.GetLastWriteTimeUtc(fpFile);
            var cacheDb = Path.Combine(tempDir, "fp-cache.db");
            using (var cache1 = new SqliteGraphCache(cacheDb))
            using (var r1 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var mgr1 = new WorkspaceSessionManager([r1], cache1))
            {
                var s1 = await mgr1.GetOrLoadAsync(fpCsproj);
                Assert.Contains(s1.Graph.GetNodes(NodeKind.Type), n => n.FullName == "Fp.OldType");
            }
            File.WriteAllText(fpFile, "namespace Fp; public class NewType {}");
            File.SetLastWriteTimeUtc(fpFile, originalMtime);
            using (var cache2 = new SqliteGraphCache(cacheDb))
            using (var r2 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var mgr2 = new WorkspaceSessionManager([r2], cache2))
            {
                var s2 = await mgr2.GetOrLoadAsync(fpCsproj);
                Assert.Contains(s2.Graph.GetNodes(NodeKind.Type), n => n.FullName == "Fp.NewType");
                Assert.DoesNotContain(s2.Graph.GetNodes(NodeKind.Type), n => n.FullName == "Fp.OldType");
            }

            // 5. Roslyn extraction: ServiceDescriptor factory/instance, keyed int descriptor, primitive ctor selection,
            //    if(false) dead branch, AddExceptionHandler serviceType, global-ns consumer count, ??= & switch when CC,
            //    dead-type method reachability, and missing .slnx member in projectsExpected
            var semDir = Path.Combine(tempDir, "SemTest");
            WriteFile(semDir, "SemTest.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(semDir, "DiStubs.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public enum ServiceLifetime { Singleton = 0, Scoped = 1, Transient = 2 }
                    public sealed class ServiceDescriptor
                    {
                        public ServiceDescriptor(Type serviceType, object instance) { }
                        public ServiceDescriptor(Type serviceType, object? key, object instance) { }
                        public ServiceDescriptor(Type serviceType, object? key, Type implType, ServiceLifetime lifetime) { }
                        public ServiceDescriptor(Type serviceType, Func<IServiceProvider, object> factory, ServiceLifetime lifetime) { }
                        public static ServiceDescriptor Singleton<TService>(Func<IServiceProvider, TService> factory) where TService : class => null!;
                        public static ServiceDescriptor Singleton<TService>(TService instance) where TService : class => null!;
                    }
                    public interface IServiceCollection { void Add(ServiceDescriptor descriptor); }
                    public static class ServiceCollectionExtensions
                    {
                        public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                        public static IServiceCollection AddSingleton<TService>(this IServiceCollection s) => s;
                        public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                        public static IServiceCollection AddExceptionHandler<T>(this IServiceCollection s) => s;
                        public static T GetRequiredService<T>(this IServiceProvider sp) => default!;
                    }
                    [AttributeUsage(AttributeTargets.Parameter)]
                    public sealed class FromKeyedServicesAttribute(object key) : Attribute { }
                }
                """);
            WriteFile(semDir, "Program.cs", """
                using Microsoft.Extensions.DependencyInjection;

                public interface IScopedDep { }
                public sealed class ScopedDep : IScopedDep { }
                public interface IHiddenSvc { }
                public sealed class HiddenImpl : IHiddenSvc { }
                public interface IManualSvc { }
                public sealed class ManualImpl(IScopedDep dep) : IManualSvc { }
                public interface IInstSvc { }
                public sealed class InstImpl(IScopedDep dep) : IInstSvc { }
                public sealed class KeyedSafeConsumer([FromKeyedServices(1)] IScopedDep dep) { }
                public sealed class PrimitiveCtorConsumer
                {
                    public PrimitiveCtorConsumer() { }
                    public PrimitiveCtorConsumer(IScopedDep dep, string connStr) { }
                }
                public interface IIfFalseDep { }
                public sealed class IfFalseDep : IIfFalseDep { }
                public sealed class IfFalseConsumer(IIfFalseDep dep) { }
                public sealed class MyExHandler { }
                public interface IUsedContract { void Called(); void NotCalled(); }
                public sealed class UsedImpl : IUsedContract { public void Called() { } public void NotCalled() { } }
                public sealed class NeverUsedImpl : IUsedContract { public void Called() { } public void NotCalled() { } }

                public static class Composition
                {
                    public static void Main(IServiceCollection services)
                    {
                        services.AddScoped<IScopedDep, ScopedDep>();
                        services.Add(ServiceDescriptor.Singleton<IHiddenSvc>(sp => { _ = sp.GetRequiredService<IScopedDep>(); return new HiddenImpl(); }));
                        services.Add(ServiceDescriptor.Singleton<IManualSvc>(_ => new ManualImpl(new ScopedDep())));
                        services.Add(ServiceDescriptor.Singleton<IInstSvc>(new InstImpl(new ScopedDep())));
                        services.Add(new ServiceDescriptor(typeof(IScopedDep), 1, typeof(ScopedDep), ServiceLifetime.Singleton));
                        services.AddSingleton<KeyedSafeConsumer>();
                        services.AddSingleton<PrimitiveCtorConsumer>();
                        services.AddSingleton<IIfFalseDep, IfFalseDep>();
                        if (false) { services.AddScoped<IIfFalseDep, IfFalseDep>(); }
                        services.AddSingleton<IfFalseConsumer>();
                        services.AddExceptionHandler<MyExHandler>();
                        IUsedContract c = new UsedImpl();
                        c.Called();
                    }

                    public static int ComplexitySample(ref string? s, int x)
                    {
                        s ??= "x";
                        return x switch
                        {
                            1 when s.Length > 0 => 1,
                            2 => 2,
                            _ => 0
                        };
                    }
                }
                """);
            WriteFile(semDir, "WithMissing.slnx", """
                <Solution>
                  <Project Path="SemTest.csproj" />
                  <Project Path="DoesNotExist/Missing.csproj" />
                </Solution>
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var semSnap = await roslyn.ExtractAsync(
                Path.Combine(semDir, "SemTest.csproj"),
                new ExtractionOptions(IncludeMethods: true));

            var diReport = analyzer.AnalyzeDi(semSnap.Graph);
            Assert.Contains(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "HiddenImpl" && c.DependencyTypeId == "IScopedDep");
            Assert.DoesNotContain(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "ManualImpl");
            Assert.DoesNotContain(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "InstImpl");
            Assert.DoesNotContain(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "KeyedSafeConsumer");
            Assert.DoesNotContain(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "PrimitiveCtorConsumer");
            Assert.DoesNotContain(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "IfFalseConsumer");
            Assert.Contains(diReport.Registrations, r => r.ServiceTypeId == "Microsoft.AspNetCore.Diagnostics.IExceptionHandler" && r.ImplementationTypeId == "MyExHandler");
            var unusedSingle = diReport.SingleImplementationInterfaces.FirstOrDefault(s => s.InterfaceTypeId == "IHiddenSvc");
            Assert.NotNull(unusedSingle);
            Assert.Equal(0, unusedSingle!.ConsumerCount);

            // Cyclomatic complexity includes ??= (+1) and switch when (+1): base 1 + ??= (1) + 2 non-discard arms (2) + when (1) = 5
            var ccMethod = semSnap.Graph.GetNodes(NodeKind.Method).First(m => m.Name == "ComplexitySample");
            Assert.Equal(5, ccMethod.CyclomaticComplexity);

            // Dead-code method scope flags NeverUsedImpl.Called() when NeverUsedImpl is dead
            var deadMethods = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains(deadMethods.Candidates, c => c.FullName.Contains("NeverUsedImpl.Called"));

            // Dead-code excludePatterns suppresses without inflating acknowledgedCount
            var deadWithExcl = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Type, profile: "app", excludePatterns: ["NeverUsedImpl"]);
            Assert.DoesNotContain(deadWithExcl.Candidates, c => c.FullName == "NeverUsedImpl");
            Assert.Null(deadWithExcl.AcknowledgedCount);

            // Missing declared member in .slnx is counted in projectsExpected and projectsDegraded
            var missingSlnxSnap = await roslyn.ExtractAsync(Path.Combine(semDir, "WithMissing.slnx"));
            Assert.NotNull(missingSlnxSnap.Graph.LoadStatus);
            Assert.True(missingSlnxSnap.Graph.LoadStatus!.Degraded);
            Assert.Equal(2, missingSlnxSnap.Graph.LoadStatus.ProjectsExpected);
            Assert.Equal(1, missingSlnxSnap.Graph.LoadStatus.ProjectsLoaded);
            Assert.Equal(1, missingSlnxSnap.Graph.LoadStatus.ProjectsDegraded);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle16Fixes_YamlDuplicateKeyNullEntriesBaselineStrictSarifDedupDiRemoveAllMetricsAndAttributes()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yamlProvider = new YamlRuleSetProvider();

            // 1. Duplicate YAML mapping keys and null list entries are rejected with clear errors
            var dupKeyYaml = Path.Combine(tempDir, "dup-key.yaml");
            File.WriteAllText(dupKeyYaml, "version: 1\nrules:\n  - id: R1\n    type: no_cycles\n    scope: project\nrules:\n  - id: R2\n    type: no_cycles\n    scope: project\n");
            Assert.Throws<InvalidDataException>(() => yamlProvider.LoadRules(dupKeyYaml));

            var nullRuleYaml = Path.Combine(tempDir, "null-rule.yaml");
            File.WriteAllText(nullRuleYaml, "version: 1\nrules:\n  - null\n");
            var nullRuleEx = Assert.Throws<InvalidDataException>(() => yamlProvider.LoadRules(nullRuleYaml));
            Assert.Contains("rules:", nullRuleEx.Message);

            var nullAckYaml = Path.Combine(tempDir, "null-ack.yaml");
            File.WriteAllText(nullAckYaml, "version: 1\nacknowledge:\n  - null\n");
            var nullAckEx = Assert.Throws<InvalidDataException>(() => yamlProvider.LoadRules(nullAckYaml));
            Assert.Contains("acknowledge:", nullAckEx.Message);

            // 2. BaselineStore strict overwrite guard & invalid kind / dangling edge validation
            var validNode = new CodeNode("App.A", "A", "App.A", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class };
            var validGraph = new CodeGraph(tempDir, [validNode], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 1, 1)]
            });
            var validSnap = new ArchitectureSnapshot("snap-1", tempDir, DateTimeOffset.UtcNow, validGraph);

            var unrelatedOverlap = Path.Combine(tempDir, "unrelated-overlap.json");
            File.WriteAllText(unrelatedOverlap, """{"version":1,"snapshotId":"not-a-baseline","nodes":[],"projects":[],"sentinel":"keep"}""");
            Assert.Throws<InvalidOperationException>(() => BaselineStore.Save(unrelatedOverlap, validSnap));
            Assert.Contains("keep", File.ReadAllText(unrelatedOverlap));

            var missingNodeKind = Path.Combine(tempDir, "missing-node-kind.json");
            File.WriteAllText(missingNodeKind, """{"version":1,"snapshotId":"s","targetPath":"t","capturedAt":"2026-01-01T00:00:00Z","nodes":[{"id":"App.A","name":"A","fullName":"App.A","projectName":"App"}],"edges":[],"projects":[{"name":"App"}]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(missingNodeKind));

            var invalidEdgeKind = Path.Combine(tempDir, "invalid-edge-kind.json");
            File.WriteAllText(invalidEdgeKind, """{"version":1,"snapshotId":"s","targetPath":"t","capturedAt":"2026-01-01T00:00:00Z","nodes":[{"id":"App.A","name":"A","fullName":"App.A","kind":"type","projectName":"App"}],"edges":[{"fromId":"App.A","toId":"App.A","kind":999}],"projects":[{"name":"App"}]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(invalidEdgeKind));

            var danglingEdge = Path.Combine(tempDir, "dangling-edge.json");
            File.WriteAllText(danglingEdge, """{"version":1,"snapshotId":"s","targetPath":"t","capturedAt":"2026-01-01T00:00:00Z","nodes":[{"id":"App.A","name":"A","fullName":"App.A","kind":"type","projectName":"App"}],"edges":[{"fromId":"App.A","toId":"App.Missing","kind":"methodCall"}],"projects":[{"name":"App"}]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(danglingEdge));

            // 3. SARIF deduplication & toolExecutionNotifications warnings
            var dupDiag = new AnalyzerDiagnostic("AUD001", "Dup", "Design", RuleSeverity.Error, "Duplicate msg", new SourceLocation("Code.cs", 1, 1), "App");
            var sarifJson = SarifExporter.Export(
                analyzerDiagnostics: [dupDiag, dupDiag],
                toolWarnings: ["Warning: scope mismatch"]);
            using (var sdoc = System.Text.Json.JsonDocument.Parse(sarifJson))
            {
                var run = sdoc.RootElement.GetProperty("runs")[0];
                Assert.Equal(1, run.GetProperty("results").GetArrayLength());
                Assert.Equal(1, run.GetProperty("invocations")[0].GetProperty("toolExecutionNotifications").GetArrayLength());
            }

            // 4. Roslyn extraction: RemoveAll, TryAddEnumerable dedup, method-group concrete impl inference,
            //    top-level Program impact registration exclusion, method attribute type-level edge,
            //    expression-bodied indexer complexity, overload non-recursion, LCOM4 empty-stub class = 1,
            //    memberCount excluding accessors, and unrestored PackageReference project flagged degraded
            var projDir = Path.Combine(tempDir, "C16Sem");
            WriteFile(projDir, "C16Sem.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(projDir, "Stubs.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public enum ServiceLifetime { Singleton = 0, Scoped = 1, Transient = 2 }
                    public sealed class ServiceDescriptor
                    {
                        public static ServiceDescriptor Singleton<TS, TI>() where TI : TS => null!;
                    }
                    public interface IServiceCollection { void Clear(); }
                    public static class ServiceCollectionExtensions
                    {
                        public static IServiceCollection AddSingleton<TS, TI>(this IServiceCollection s) where TI : TS => s;
                        public static IServiceCollection AddSingleton<TS>(this IServiceCollection s, Func<IServiceProvider, TS> f) where TS : class => s;
                        public static IServiceCollection AddScoped<TS, TI>(this IServiceCollection s) where TI : TS => s;
                        public static IServiceCollection RemoveAll<TS>(this IServiceCollection s) => s;
                        public static void TryAddEnumerable(this IServiceCollection s, ServiceDescriptor d) { }
                    }
                }
                """);
            WriteFile(projDir, "Types.cs", """
                using Microsoft.Extensions.DependencyInjection;

                namespace C16Sem;

                public interface IScoped { }
                public sealed class ScopedImpl : IScoped { }
                public interface IRemoved { }
                public sealed class RemovedConsumer(IScoped s) : IRemoved { }
                public interface IPlugin { }
                public sealed class PluginImpl : IPlugin { }
                public interface IFactorySvc { }
                public sealed class ConcreteFactoryImpl : IFactorySvc { }

                [AttributeUsage(AttributeTargets.Method)]
                public sealed class MarkerAttribute : Attribute { }

                public static class Host
                {
                    [Marker]
                    public static void Run() { }
                    public static IFactorySvc MakeFactory(IServiceProvider sp) => new ConcreteFactoryImpl();
                }

                public sealed class SimpleDto
                {
                    public int Id { get; set; }
                    public string Name { get; set; } = "";
                }

                public sealed class NoStateStubs
                {
                    public void A() { }
                    public void B() { }
                }

                public sealed class IndexerAndOverload
                {
                    public int this[int i] => i > 0 ? 1 : 0;
                    public int Overload(int x) => x;
                    public int Overload(string s) => Overload(1);
                }
                """);
            WriteFile(projDir, "Program.cs", """
                using C16Sem;
                using Microsoft.Extensions.DependencyInjection;

                IServiceCollection services = null!;
                services.AddScoped<IScoped, ScopedImpl>();
                services.AddSingleton<IRemoved, RemovedConsumer>();
                services.RemoveAll<IRemoved>();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlugin, PluginImpl>());
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IPlugin, PluginImpl>());
                services.AddSingleton<IFactorySvc>(Host.MakeFactory);
                Host.Run();
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var semSnap = await roslyn.ExtractAsync(Path.Combine(projDir, "C16Sem.csproj"), new ExtractionOptions(IncludeMethods: true));

            var di = analyzer.AnalyzeDi(semSnap.Graph);
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "C16Sem.RemovedConsumer");
            Assert.Single(di.Registrations, r => r.ServiceTypeId == "C16Sem.IPlugin" && r.ImplementationTypeId == "C16Sem.PluginImpl");
            Assert.Contains(di.Registrations, r => r.ServiceTypeId == "C16Sem.IFactorySvc" && r.ImplementationTypeId == "C16Sem.ConcreteFactoryImpl");

            // Top-level Program registration edge excluded from impact
            var impact = analyzer.AnalyzeImpact(semSnap.Graph, "C16Sem.IScoped", excludeRegistrations: true)!;
            Assert.DoesNotContain(impact.ImpactedNodes, n => n.NodeId == "C16Sem.Program");
            Assert.True(impact.ExcludedRegistrationCount is > 0);

            // Method attribute keeps MarkerAttribute live in type-scope dead code
            var dead = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Type, profile: "app");
            Assert.DoesNotContain(dead.Candidates, c => c.FullName == "C16Sem.MarkerAttribute");

            // Metrics: memberCount=2 for SimpleDto, LCOM4=1 for NoStateStubs, indexer CC=2/Cog=1, overload non-recursive Cog=0
            var dto = semSnap.Graph.FindNode("C16Sem.SimpleDto")!;
            Assert.Equal(2, dto.MemberCount);
            var noState = semSnap.Graph.FindNode("C16Sem.NoStateStubs")!;
            Assert.Equal(1, noState.Lcom4);
            var idxType = semSnap.Graph.FindNode("C16Sem.IndexerAndOverload")!;
            Assert.True(idxType.CyclomaticComplexity >= 4); // indexer(2) + Overload(int)(1) + Overload(string)(1) = 4
            Assert.Equal(1, idxType.CognitiveComplexity);   // indexer(1) + non-recursive overloads(0) = 1
            var overloadStr = semSnap.Graph.GetNodes(NodeKind.Method).First(m => m.FullName.Contains("Overload(string)"));
            Assert.Equal(0, overloadStr.CognitiveComplexity);

            // 5. Unrestored PackageReference project without obj/project.assets.json is flagged degraded (RESTORE_REQUIRED)
            var noRestoreDir = Path.Combine(tempDir, "NoRestorePkg");
            WriteFile(noRestoreDir, "NoRestorePkg.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Library</OutputType>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="No.Such.Package" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(noRestoreDir, "Sample.cs", "namespace NoRestorePkg; public sealed class S { }");
            var noRestoreSnap = await roslyn.ExtractAsync(Path.Combine(noRestoreDir, "NoRestorePkg.csproj"));
            Assert.NotNull(noRestoreSnap.Graph.LoadStatus);
            Assert.True(noRestoreSnap.Graph.LoadStatus!.Degraded);
            Assert.Contains(noRestoreSnap.Graph.LoadStatus.DegradedDetails ?? [], d => d.ErrorCode == "RESTORE_REQUIRED");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle17Fixes_DiKeyedRemoveAll_UnactivatableCtor_DbFactoryTransient_LocalFuncAttr_MethodImpactContract_YamlValidationAndSliceExclude_CcPatterns()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yaml = new YamlRuleSetProvider();

            // 1. GlobMatcher.MatchesAny ignores null/blank; YAML rejects null/blank entries in exclude/exclude_from/allow/acknowledge without symbol
            Assert.False(GlobMatcher.MatchesAny("App.Domain.Order", [null!, "", "   "]));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nexclude:\n  - \nrules:\n  - id: R1\n    type: no_cycles\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: R1\n    type: forbid_dependency\n    from: 'A.*'\n    to: ['B.*']\n    exclude_from: [null]\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: R1\n    type: slice_isolation\n    segment: Modules\n    allow: [null]\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nacknowledge:\n  - reason: 'missing symbol'\nrules:\n  - id: R1\n    type: no_dead_code\n"));

            // 2. YAML slice_isolation respects global & rule exclude patterns; no_dead_code defaults profile to auto
            var sliceRules = yaml.ParseYaml("""
                version: 1
                exclude:
                  - "App.Modules.Billing.Adapter"
                rules:
                  - id: SLICE-1
                    type: slice_isolation
                    segment: Modules
                    allow: ["Contracts"]
                  - id: DEAD-1
                    type: no_dead_code
                """);
            var sliceRule = Assert.IsType<SliceIsolationRule>(sliceRules[0]);
            var deadRule = Assert.IsType<NoDeadCodeRule>(sliceRules[1]);
            // Under default profile='auto', an Exe project resolves to 'app' and flags an unreferenced public class
            var autoAppGraph = new CodeGraph(tempDir,
                [
                    new CodeNode("project:MyApp", "MyApp", "MyApp", NodeKind.Project, "MyApp") { Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" } },
                    new CodeNode("MyApp.Program", "Program", "MyApp.Program", NodeKind.Type, "MyApp")
                    {
                        Namespace = "MyApp",
                        TypeKind = TypeKind.Class,
                        Metadata = new Dictionary<string, string> { ["hasEntryPoint"] = "true" }
                    },
                    new CodeNode("MyApp.UnusedPublic", "UnusedPublic", "MyApp.UnusedPublic", NodeKind.Type, "MyApp")
                    {
                        Namespace = "MyApp",
                        TypeKind = TypeKind.Class,
                        Accessibility = AccessibilityKind.Public
                    }
                ],
                []);
            Assert.Contains(analyzer.CheckRules(autoAppGraph, [deadRule]).Violations, v => v.NodeId == "MyApp.UnusedPublic");

            var sliceGraph = new CodeGraph(tempDir,
                [
                    new CodeNode("App.Modules.Billing.Adapter", "Adapter", "App.Modules.Billing.Adapter", NodeKind.Type, "App")
                    {
                        Namespace = "App.Modules.Billing",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode("App.Modules.Billing.Direct", "Direct", "App.Modules.Billing.Direct", NodeKind.Type, "App") { Namespace = "App.Modules.Billing", TypeKind = TypeKind.Class },
                    new CodeNode("App.Modules.Orders.InternalSvc", "InternalSvc", "App.Modules.Orders.InternalSvc", NodeKind.Type, "App")
                    {
                        Namespace = "App.Modules.Orders",
                        TypeKind = TypeKind.Class
                    }
                ],
                [
                    new("App.Modules.Billing.Adapter", "App.Modules.Orders.InternalSvc", DependencyKind.MethodCall),
                    new("App.Modules.Billing.Direct", "App.Modules.Orders.InternalSvc", DependencyKind.MethodCall)
                ]);
            var sliceViolations = analyzer.CheckRules(sliceGraph, [sliceRule]).Violations;
            Assert.Single(sliceViolations);
            Assert.Equal("App.Modules.Billing.Direct", sliceViolations[0].NodeId);

            // 3. Method-level impact on contract method reaches implementing method and its callers (without sibling leak)
            var impNodes = new List<CodeNode>
            {
                new CodeNode("App.IDispatch", "IDispatch", "App.IDispatch", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Interface },
                new CodeNode("App.Target", "Target", "App.Target", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.Sibling", "Sibling", "App.Sibling", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.Caller", "Caller", "App.Caller", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.IDispatch.Run()", "Run", "App.IDispatch.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.IDispatch" },
                new CodeNode("App.Target.Run()", "Run", "App.Target.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.Target" },
                new CodeNode("App.Sibling.Run()", "Run", "App.Sibling.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.Sibling" },
                new CodeNode("App.Caller.InvokeTarget()", "InvokeTarget", "App.Caller.InvokeTarget()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.Caller" }
            };
            var impEdges = new List<DependencyEdge>
            {
                new("App.Target", "App.IDispatch", DependencyKind.Implements),
                new("App.Sibling", "App.IDispatch", DependencyKind.Implements),
                new("App.Caller.InvokeTarget()", "App.Target.Run()", DependencyKind.MethodCall)
            };
            var impGraph = new CodeGraph(tempDir, impNodes, impEdges, new CodeGraphOptions { MethodsIncluded = true });
            var contractImpact = analyzer.AnalyzeImpact(impGraph, "App.IDispatch.Run()")!;
            Assert.Contains(contractImpact.ImpactedNodes, n => n.NodeId == "App.Target.Run()" && n.Distance == 1);
            Assert.Contains(contractImpact.ImpactedNodes, n => n.NodeId == "App.Caller.InvokeTarget()" && n.Distance == 2);
            var implImpact = analyzer.AnalyzeImpact(impGraph, "App.Target.Run()")!;
            Assert.DoesNotContain(implImpact.ImpactedNodes, n => n.NodeId == "App.Sibling.Run()");

            // 4. End-to-end Roslyn: RemoveAll preserves keyed scoped; unactivatable primitive ctor not captive;
            //    AddDbContextFactory Transient context not captive; local function parameter attribute live;
            //    CC counts 'and'/'or' patterns & '?.'; RoslynCodeGraphExtractor rejects binary-only dir with NotSupportedException.
            var binOnlyDir = Path.Combine(tempDir, "BinOnly");
            Directory.CreateDirectory(binOnlyDir);
            File.WriteAllBytes(Path.Combine(binOnlyDir, "Sample.dll"), [0x4D, 0x5A]);
            Assert.Throws<NotSupportedException>(() => RoslynCodeGraphExtractor.ResolveTargetFile(binOnlyDir));

            var projDir = Path.Combine(tempDir, "C17Probe");
            WriteFile(projDir, "C17Probe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(projDir, "Program.cs", """
                using C17Probe;
                IServiceCollection services = null!;
                services.AddKeyedScoped<IScoped, KeyedScoped>("k1");
                services.AddScoped<IScoped, UnkeyedScoped>();
                services.RemoveAll<IScoped>();
                services.AddSingleton<KeyedHolder>();
                services.AddSingleton<UnactivatableSingleton>();
                services.AddDbContextFactory<TransientDb>(ServiceLifetime.Transient);
                services.AddSingleton<SingletonTakesTransientDb>();
                LocalAttrUser.Run("ok");
                CcProbe.Evaluate("abc");

                namespace Microsoft.Extensions.DependencyInjection
                {
                    [System.AttributeUsage(System.AttributeTargets.Parameter)]
                    public sealed class FromKeyedServicesAttribute(object key) : System.Attribute { public object Key { get; } = key; }
                }
                namespace C17Probe
                {
                    public enum ServiceLifetime { Singleton, Scoped, Transient }
                    public interface IServiceCollection { }
                    public static class DiExt
                    {
                        public static IServiceCollection AddScoped<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddKeyedScoped<T1, T2>(this IServiceCollection s, object key) => s;
                        public static IServiceCollection RemoveAll<T1>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s) => s;
                        public static IServiceCollection AddDbContextFactory<TContext>(this IServiceCollection s, ServiceLifetime lifetime) => s;
                    }
                    public interface IScoped { }
                    public sealed class KeyedScoped : IScoped { }
                    public sealed class UnkeyedScoped : IScoped { }
                    public sealed class KeyedHolder([Microsoft.Extensions.DependencyInjection.FromKeyedServices("k1")] IScoped dep) { }
                    public sealed class UnactivatableSingleton(IScoped dep, string rawConfig) { }
                    public sealed class TransientDb { }
                    public sealed class SingletonTakesTransientDb(TransientDb db) { }

                    [System.AttributeUsage(System.AttributeTargets.Parameter)]
                    public sealed class LocalParamTagAttribute : System.Attribute { }

                    public static class LocalAttrUser
                    {
                        public static int Run(string input)
                        {
                            static int Helper([LocalParamTag] string s) => s.Length;
                            return Helper(input);
                        }
                    }

                    public static class CcProbe
                    {
                        public static int Evaluate(string? s)
                        {
                            var len = s?.Length ?? 0;
                            if (len is > 0 and < 10 or 42) return 1;
                            return 0;
                        }
                    }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(projDir, "C17Probe.csproj"), new ExtractionOptions(IncludeMethods: true));

            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "C17Probe.KeyedHolder" && c.ResolvedImplementationTypeId == "C17Probe.KeyedScoped");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "C17Probe.UnactivatableSingleton");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "C17Probe.SingletonTakesTransientDb");

            var dead = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Type, profile: "app");
            Assert.DoesNotContain(dead.Candidates, c => c.NodeId == "C17Probe.LocalParamTagAttribute");

            var ccMethod = snap.Graph.GetNodes(NodeKind.Method)
                .FirstOrDefault(m => m.FullName.StartsWith("C17Probe.CcProbe.Evaluate(", StringComparison.Ordinal));
            Assert.NotNull(ccMethod);
            // Base 1 + '?.' (1) + '??' (1) + 'if' (1) + 'and' (1) + 'or' (1) = 6
            Assert.Equal(6, ccMethod!.CyclomaticComplexity);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle18Fixes_IncrementalLoadStatus_RuleEvalException_ActivatorSuppliedArgs_ClosedGeneric_EfLifetimes_Nameof_Lcom4Override_TypeImpact_YamlDupId()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yaml = new YamlRuleSetProvider();

            // 1. Duplicate custom rule IDs inside one YAML rules: list are rejected
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("""
                version: 1
                rules:
                  - id: DUP-1
                    type: no_cycles
                  - id: DUP-1
                    type: no_cycles
                """));

            // 2. Throwing rule evaluation produces Error + ConfigurationError = true (not silent warning)
            var emptyGraph = new CodeGraph(tempDir, [], []);
            var throwCheck = analyzer.CheckRules(emptyGraph, [new ThrowingTestRule()]);
            Assert.True(throwCheck.ConfigurationError);
            Assert.Equal(1, throwCheck.ErrorCount);

            // 3. IL fail-closed rules set ConfigurationError = true and populate diff.Note
            var ilGraph = new CodeGraph(tempDir, [], [], new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("il", 1, 1, 0, false, true)
            });
            var ilSnap = new ArchitectureSnapshot("il-1", tempDir, DateTimeOffset.UtcNow, ilGraph);
            var ilDiff = analyzer.DiffSnapshots(ilSnap, ilSnap, [
                new NoCaptiveDependenciesRule("CAP-1", "No captive", "", RuleSeverity.Error),
                new MaxMetricRule("COG-1", "Cog", "", RuleSeverity.Warning, "cognitive_complexity", 10)
            ]);
            Assert.True(ilDiff.ConfigurationError);
            Assert.False(string.IsNullOrWhiteSpace(ilDiff.Note));

            // 4. Type-level impact bridges concrete implementation -> interface consumers without sibling leak
            var impNodes = new List<CodeNode>
            {
                new CodeNode("App.IService", "IService", "App.IService", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Interface },
                new CodeNode("App.Service", "Service", "App.Service", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.OtherService", "OtherService", "App.OtherService", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.Consumer", "Consumer", "App.Consumer", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class }
            };
            var impEdges = new List<DependencyEdge>
            {
                new("App.Service", "App.IService", DependencyKind.Implements),
                new("App.OtherService", "App.IService", DependencyKind.Implements),
                new("App.Consumer", "App.IService", DependencyKind.Parameter)
            };
            var impGraph = new CodeGraph(tempDir, impNodes, impEdges);
            var svcImpact = analyzer.AnalyzeImpact(impGraph, "App.Service")!;
            Assert.Equal(1, svcImpact.DirectDependentsCount);
            Assert.Contains(svcImpact.ImpactedNodes, n => n.NodeId == "App.Consumer");
            Assert.DoesNotContain(svcImpact.ImpactedNodes, n => n.NodeId == "App.OtherService");

            // 5. DiffSnapshots respects cross_project_only on NoCyclesRule
            var cycBase = new ArchitectureSnapshot("b", tempDir, DateTimeOffset.UtcNow, new CodeGraph(tempDir, [], []));
            var cycCurr = new ArchitectureSnapshot("c", tempDir, DateTimeOffset.UtcNow, new CodeGraph(tempDir,
                [
                    new CodeNode("App.A.X", "X", "App.A.X", NodeKind.Type, "App") { Namespace = "App.A", TypeKind = TypeKind.Class },
                    new CodeNode("App.B.Y", "Y", "App.B.Y", NodeKind.Type, "App") { Namespace = "App.B", TypeKind = TypeKind.Class }
                ],
                [
                    new("App.A.X", "App.B.Y", DependencyKind.FieldOrProperty),
                    new("App.B.Y", "App.A.X", DependencyKind.FieldOrProperty)
                ]));
            var crossOnlyRule = new NoCyclesRule("CYC-X", "Cross-project", "", RuleSeverity.Error, NodeKind.Namespace, crossProjectOnly: true);
            var crossDiff = analyzer.DiffSnapshots(cycBase, cycCurr, [crossOnlyRule]);
            Assert.Empty(crossDiff.AddedCycles);

            // 6. End-to-end Roslyn: ActivatorUtilities explicit args not captive; closed generic IRepo<int> does not match IRepo<string>;
            //    AddDbContext(Transient) keeps DbContextOptions Scoped; AddPooledDbContextFactory registers factory/options/context;
            //    nameof(NameofTarget.Run) keeps method live; assembly attr keeps AsmOnly live; LCOM4 override call connects;
            //    incremental edit updates LoadStatus.Degraded cleanly.
            var projDir = Path.Combine(tempDir, "C18Probe");
            WriteFile(projDir, "C18Probe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(projDir, "Program.cs", """
                using C18Probe;
                [assembly: Marker(typeof(AsmOnly))]

                IServiceCollection services = null!;
                services.AddScoped<IScopedDep, ScopedDep>();
                services.AddSingleton<ExplicitActivatorConsumer>(sp =>
                    new ExplicitActivatorConsumer(ActivatorUtilities.CreateInstance<ExplicitTarget>(sp, new ScopedDep(), "x")));
                services.AddScoped<IClosedRepo<int>, ClosedRepo<int>>();
                services.AddSingleton<ClosedRepoConsumer>();
                services.AddDbContext<TransientCtx>(ServiceLifetime.Transient);
                services.AddSingleton<TransientOptsConsumer>();
                services.AddPooledDbContextFactory<PooledCtx>();
                _ = nameof(NameofTarget.Run);
                _ = new OverrideCohesion().UsesValue();

                namespace Microsoft.EntityFrameworkCore
                {
                    public class DbContextOptions<TContext> { }
                    public interface IDbContextFactory<TContext> { }
                }
                namespace C18Probe
                {
                    public enum ServiceLifetime { Singleton, Scoped, Transient }
                    public interface IServiceProviderEx { }
                    public interface IServiceCollection { }
                    public static class ActivatorUtilities
                    {
                        public static T CreateInstance<T>(IServiceProviderEx sp, params object[] args) => default!;
                    }
                    public static class DiExt
                    {
                        public static IServiceCollection AddScoped<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s, System.Func<IServiceProviderEx, T1> f) => s;
                        public static IServiceCollection AddDbContext<TContext>(this IServiceCollection s, ServiceLifetime contextLifetime) => s;
                        public static IServiceCollection AddPooledDbContextFactory<TContext>(this IServiceCollection s) => s;
                    }

                    [System.AttributeUsage(System.AttributeTargets.Assembly)]
                    public sealed class MarkerAttribute(System.Type t) : System.Attribute { public System.Type T { get; } = t; }
                    public sealed class AsmOnly { public void UnusedMethod() { } }

                    public interface IScopedDep { }
                    public sealed class ScopedDep : IScopedDep { }
                    public sealed class ExplicitTarget(IScopedDep dep, string name) { }
                    public sealed class ExplicitActivatorConsumer(ExplicitTarget t) { }

                    public interface IClosedRepo<T> { }
                    public sealed class ClosedRepo<T> : IClosedRepo<T> { }
                    public sealed class ClosedRepoConsumer(IClosedRepo<string> repo) { }

                    public sealed class TransientCtx { }
                    public sealed class TransientOptsConsumer(Microsoft.EntityFrameworkCore.DbContextOptions<TransientCtx> opts) { }
                    public sealed class PooledCtx { }

                    public static class NameofTarget { public static void Run() { } }

                    public class OverrideBase { public virtual int Value() => 0; }
                    public class OverrideCohesion : OverrideBase
                    {
                        private int _m;
                        public override int Value() => 1;
                        public int UsesValue() => Value();
                        public int UsesValueTwice() => Value() + Value();
                        public int TouchM() => _m;
                    }
                }
                """);
            WriteFile(projDir, "Mutable.cs", "namespace C18Probe; public sealed class Mutable { public int Ok() => 1; }");

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: true);
            var csprojPath = Path.Combine(projDir, "C18Probe.csproj");
            var snap = await roslyn.ExtractAsync(csprojPath, new ExtractionOptions(IncludeMethods: true));
            Assert.False(snap.Graph.LoadStatus?.Degraded ?? false);

            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "C18Probe.ExplicitActivatorConsumer");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "C18Probe.ClosedRepoConsumer");
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "C18Probe.TransientOptsConsumer" && c.DependencyTypeId.Contains("DbContextOptions<C18Probe.TransientCtx>"));
            Assert.Contains(di.Registrations, r => r.ServiceTypeId.Contains("IDbContextFactory<C18Probe.PooledCtx>") && r.Lifetime == ServiceLifetimeKind.Singleton);
            Assert.Contains(di.Registrations, r => r.ServiceTypeId.Contains("DbContextOptions<C18Probe.PooledCtx>") && r.Lifetime == ServiceLifetimeKind.Singleton);

            var deadTypes = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Type, profile: "app");
            Assert.DoesNotContain(deadTypes.Candidates, c => c.NodeId == "C18Probe.AsmOnly");
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("NameofTarget.Run"));

            Assert.Equal(2, snap.Graph.FindNode("C18Probe.OverrideCohesion")!.Lcom4);

            // Incremental edit introducing CS0246 flips LoadStatus.Degraded to true; fixing it flips back to false
            var mutablePath = Path.Combine(projDir, "Mutable.cs");
            File.WriteAllText(mutablePath, "namespace C18Probe; public sealed class Mutable { public MissingType Broken() => null!; }");
            var brokenSnap = await roslyn.ExtractIncrementalAsync(csprojPath, snap, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { mutablePath }, new ExtractionOptions(IncludeMethods: true));
            Assert.True(brokenSnap.Graph.LoadStatus?.Degraded ?? false);

            File.WriteAllText(mutablePath, "namespace C18Probe; public sealed class Mutable { public int Fixed() => 2; }");
            var fixedSnap = await roslyn.ExtractIncrementalAsync(csprojPath, brokenSnap, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { mutablePath }, new ExtractionOptions(IncludeMethods: true));
            Assert.False(fixedSnap.Graph.LoadStatus?.Degraded ?? true);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}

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

public sealed class EvaluationCycles19To23AndFeedbackTests
{
    [Fact]
    public async Task Cycle19Fixes_AllowOnlyWildcard_ImpactSiblings_OpenGenericDiAndTryAdd_CacheLinkedAndEditorConfig_BaselineSarifDiffYamlAndRazor()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yaml = new YamlRuleSetProvider();

            // 1. YAML: reject case-equivalent duplicate layers keys and misplaced exclude: on forbid_dependency
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("""
                version: 1
                preset: clean-architecture
                layers:
                  domain: ["App.Domain.*"]
                  Domain: ["App.Other.*"]
                """));
            var misplacedEx = Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("""
                version: 1
                rules:
                  - id: F1
                    type: forbid_dependency
                    from: "App.Domain.*"
                    to: ["App.Infra.*"]
                    exclude: ["App.Domain.Allowed"]
                """));
            Assert.Contains("exclude_from", misplacedEx.Message);

            // 2. AllowOnlyDependenciesRule with from: "*" is NOT vacuously skipped as same-source-layer
            var allowGraph = new CodeGraph(tempDir, [
                    new CodeNode("App.Api.Ctrl", "Ctrl", "App.Api.Ctrl", NodeKind.Type, "App") { Namespace = "App.Api", TypeKind = TypeKind.Class },
                    new CodeNode("App.Core.Svc", "Svc", "App.Core.Svc", NodeKind.Type, "App") { Namespace = "App.Core", TypeKind = TypeKind.Class },
                    new CodeNode("App.Legacy.Old", "Old", "App.Legacy.Old", NodeKind.Type, "App") { Namespace = "App.Legacy", TypeKind = TypeKind.Class }
                ], [
                    new DependencyEdge("App.Api.Ctrl", "App.Core.Svc", DependencyKind.MethodCall),
                    new DependencyEdge("App.Api.Ctrl", "App.Legacy.Old", DependencyKind.MethodCall)
                ], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 3, 2)]
            });
            var allowRule = new AllowOnlyDependenciesRule("ALL-1", "Only Core", "", RuleSeverity.Error, "*", ["App.Core.*"]);
            var allowReport = analyzer.CheckRules(allowGraph, [allowRule]);
            Assert.Single(allowReport.Violations);
            Assert.Equal("App.Legacy.Old", allowReport.Violations[0].TargetNodeId);

            // 3. Partial unmatched custom selector advisory + RulesEvaluated == EvaluatedRules.Count with ARCHLENS-CONFIG-001
            var activeRule = new ForbidDependencyRule("REAL-1", "Real", "", RuleSeverity.Error, "App.Api.*", ["App.Core.*"]);
            var ghostRule = new ForbidDependencyRule("GHOST-1", "Ghost", "", RuleSeverity.Error, "App.DoesNotExist.*", ["App.Core.*"]);
            var partialReport = analyzer.CheckRules(allowGraph, [activeRule, ghostRule]);
            Assert.NotNull(partialReport.Note);
            Assert.Contains("GHOST-1", partialReport.Note);

            var vacuousReport = analyzer.CheckRules(allowGraph, [activeRule], rootNamespace: "NonExistentRoot");
            Assert.True(vacuousReport.VacuousConfiguration);
            Assert.Equal(vacuousReport.EvaluatedRules!.Count, vacuousReport.RulesEvaluated);

            // 4. DiffSnapshots filters namespace cycles by NoCyclesRule.TargetPattern
            var baseCycleGraph = new CodeGraph(tempDir, [
                    new CodeNode("App.OutA.X", "X", "App.OutA.X", NodeKind.Type, "App") { Namespace = "App.OutA", TypeKind = TypeKind.Class },
                    new CodeNode("App.OutB.Y", "Y", "App.OutB.Y", NodeKind.Type, "App") { Namespace = "App.OutB", TypeKind = TypeKind.Class }
                ], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 2, 0)]
            });
            var currCycleGraph = new CodeGraph(tempDir, [
                    new CodeNode("App.OutA.X", "X", "App.OutA.X", NodeKind.Type, "App") { Namespace = "App.OutA", TypeKind = TypeKind.Class },
                    new CodeNode("App.OutB.Y", "Y", "App.OutB.Y", NodeKind.Type, "App") { Namespace = "App.OutB", TypeKind = TypeKind.Class },
                    new CodeNode("ns:App.OutA", "App.OutA", "App.OutA", NodeKind.Namespace, "App") { Namespace = "App.OutA" },
                    new CodeNode("ns:App.OutB", "App.OutB", "App.OutB", NodeKind.Namespace, "App") { Namespace = "App.OutB" }
                ], [
                    new DependencyEdge("App.OutA.X", "App.OutB.Y", DependencyKind.MethodCall),
                    new DependencyEdge("App.OutB.Y", "App.OutA.X", DependencyKind.MethodCall)
                ], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 2, 2)]
            });
            var narrowCycleRule = new NoCyclesRule("CYC-1", "Scoped", "", RuleSeverity.Error, NodeKind.Namespace, targetPattern: "App.InScope.*");
            var scopedDiff = analyzer.DiffSnapshots(
                new ArchitectureSnapshot("b1", tempDir, DateTimeOffset.UtcNow, baseCycleGraph),
                new ArchitectureSnapshot("c1", tempDir, DateTimeOffset.UtcNow, currCycleGraph),
                [narrowCycleRule]);
            Assert.Empty(scopedDiff.AddedCycles);
            Assert.Empty(scopedDiff.NewViolations);

            // 5. BaselineStore rejects duplicate JSON keys, duplicate node IDs, and directory targets
            Assert.Throws<ArgumentException>(() => BaselineStore.Save(tempDir, new ArchitectureSnapshot("s1", tempDir, DateTimeOffset.UtcNow, allowGraph)));
            var dupKeyJson = Path.Combine(tempDir, "dup-key.json");
            File.WriteAllText(dupKeyJson, """{"version":7,"version":1,"snapshotId":"s","targetPath":"t","capturedAt":"2026-01-01T00:00:00Z","nodes":[],"edges":[],"projects":[]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(dupKeyJson));
            var dupNodeJson = Path.Combine(tempDir, "dup-node.json");
            File.WriteAllText(dupNodeJson, """{"version":1,"snapshotId":"s","targetPath":"t","capturedAt":"2026-01-01T00:00:00Z","nodes":[{"id":"A","name":"A","fullName":"A","kind":"type","projectName":"P"},{"id":"A","name":"A","fullName":"A","kind":"type","projectName":"P"}],"edges":[],"projects":[{"name":"P"}]}""");
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(dupNodeJson));

            // 6. SARIF executionSuccessful: false with toolErrors
            var failedSarif = SarifExporter.Export(toolErrors: ["Degraded workspace"], executionSuccessful: false);
            using (var sdoc = System.Text.Json.JsonDocument.Parse(failedSarif))
            {
                var inv = sdoc.RootElement.GetProperty("runs")[0].GetProperty("invocations")[0];
                Assert.False(inv.GetProperty("executionSuccessful").GetBoolean());
                Assert.Equal("error", inv.GetProperty("toolExecutionNotifications")[0].GetProperty("level").GetString());
            }

            // 7. WorkspaceSessionManager: degraded snapshot is not auto-seeded as implicit session baseline
            var degGraph = new CodeGraph(tempDir, [], [], new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("roslyn", 1, 0, 1, Degraded: true, Approximate: false, Note: "broken")
            });
            using var degMgr = new WorkspaceSessionManager([new StubGraphExtractor(degGraph)]);
            _ = await degMgr.GetOrLoadAsync(tempDir);
            Assert.Null(degMgr.GetBaseline(tempDir));

            // 8. Linked <Compile Include="..\external\LinkedCode.cs" /> + ancestor .editorconfig invalidate SQLite cache
            var cacheRoot = Path.Combine(tempDir, "LinkedCache");
            var ancestorEditorConfig = Path.Combine(cacheRoot, ".editorconfig");
            WriteFile(cacheRoot, ".editorconfig", "root = true\n\n[*.cs]\ndotnet_diagnostic.CA1000.severity = none\n");
            var extFile = Path.Combine(cacheRoot, "external", "LinkedCode.cs");
            WriteFile(cacheRoot, "external/LinkedCode.cs", "namespace LinkedApp; public sealed class LinkedV1 { }");
            var appCsproj = Path.Combine(cacheRoot, "app", "LinkedApp.csproj");
            WriteFile(cacheRoot, "app/LinkedApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Library</OutputType>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="..\external\LinkedCode.cs" Link="LinkedCode.cs" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(cacheRoot, "app/Local.cs", "namespace LinkedApp; public sealed class LocalType { }");
            var cacheDb = Path.Combine(tempDir, "c19-linked.db");
            using (var c1 = new SqliteGraphCache(cacheDb))
            using (var r1 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var m1 = new WorkspaceSessionManager([r1], c1))
            {
                var snap1 = await m1.GetOrLoadAsync(appCsproj);
                Assert.Contains(snap1.Graph.GetNodes(NodeKind.Type), n => n.FullName == "LinkedApp.LinkedV1");
            }
            File.WriteAllText(extFile, "namespace LinkedApp; public sealed class LinkedV2 { }");
            string snap2Id;
            using (var c2 = new SqliteGraphCache(cacheDb))
            using (var r2 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var m2 = new WorkspaceSessionManager([r2], c2))
            {
                var snap2 = await m2.GetOrLoadAsync(appCsproj);
                snap2Id = snap2.SnapshotId;
                Assert.Contains(snap2.Graph.GetNodes(NodeKind.Type), n => n.FullName == "LinkedApp.LinkedV2");
                Assert.DoesNotContain(snap2.Graph.GetNodes(NodeKind.Type), n => n.FullName == "LinkedApp.LinkedV1");
            }
            // Editing inherited ancestor .editorconfig invalidates persistent SQLite cache
            File.WriteAllText(ancestorEditorConfig, "root = true\n\n[*.cs]\ndotnet_diagnostic.CA1000.severity = warning\n");
            using (var c3 = new SqliteGraphCache(cacheDb))
            using (var r3 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var m3 = new WorkspaceSessionManager([r3], c3))
            {
                var snap3 = await m3.GetOrLoadAsync(appCsproj);
                Assert.NotEqual(snap2Id, snap3.SnapshotId);
            }

            // 9. Roslyn semantics: type & method impact sibling isolation, open-generic DI substitution, conditional TryAdd, Razor @{...} complexity
            var semDir = Path.Combine(tempDir, "C19Sem");
            WriteFile(semDir, "C19Sem.csproj", """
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
                    public interface IServiceCollection { }
                    public static class ServiceCollectionExtensions
                    {
                        public static IServiceCollection AddSingleton<TS>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<TS, TI>(this IServiceCollection s) where TI : TS => s;
                        public static IServiceCollection AddScoped<TS, TI>(this IServiceCollection s) where TI : TS => s;
                        public static IServiceCollection AddTransient(this IServiceCollection s, Type svc, Type impl) => s;
                        public static void TryAddSingleton<TS, TI>(this IServiceCollection s) where TI : TS { }
                    }
                }
                """);
            WriteFile(semDir, "Program.cs", """
                using Microsoft.Extensions.DependencyInjection;

                namespace C19Sem;

                public interface IShape { void Draw(); }
                public sealed class Circle : IShape { public void Draw() { } }
                public sealed class Square : IShape { public void Draw() { } }
                public sealed class Drawer(IShape s) { public void Render() => s.Draw(); }

                public abstract class BaseOp { public virtual void Execute() { } }
                public sealed class Derived1 : BaseOp { public override void Execute() { } }
                public sealed class Derived2 : BaseOp { public override void Execute() { } }
                public sealed class OpCaller { public void Call(BaseOp b) => b.Execute(); }

                public interface IDep<T> { }
                public sealed class DepInt : IDep<int> { }
                public interface IRepo<T> { }
                public sealed class RepoImpl<T>(IDep<T> dep) : IRepo<T> { }
                public sealed class GenericConsumer(IRepo<int> repo) { }

                public interface IBranchSvc { }
                public sealed class ScopedA : IBranchSvc { }
                public sealed class ScopedB : IBranchSvc { }
                public sealed class SingletonC : IBranchSvc { }
                public sealed class BranchConsumer(IBranchSvc svc) { }

                public interface ISingleBranchSvc { }
                public sealed class SingleScoped : ISingleBranchSvc { }
                public sealed class SingleSingleton : ISingleBranchSvc { }
                public sealed class SingleBranchConsumer(ISingleBranchSvc svc) { }

                public static class Program
                {
                    public static void Main(IServiceCollection services, bool cond)
                    {
                        services.AddScoped<IDep<int>, DepInt>();
                        services.AddTransient(typeof(IRepo<>), typeof(RepoImpl<>));
                        services.AddSingleton<GenericConsumer>();

                        if (cond) { services.AddScoped<IBranchSvc, ScopedA>(); }
                        else { services.AddScoped<IBranchSvc, ScopedB>(); }
                        services.TryAddSingleton<IBranchSvc, SingletonC>();
                        services.AddSingleton<BranchConsumer>();

                        if (cond) { services.AddScoped<ISingleBranchSvc, SingleScoped>(); }
                        services.TryAddSingleton<ISingleBranchSvc, SingleSingleton>();
                        services.AddSingleton<SingleBranchConsumer>();
                    }
                }
                """);
            WriteFile(semDir, "Widget.razor", """
                @namespace C19Sem
                @{
                    var total = 0;
                    if (total == 0)
                    {
                        for (var i = 0; i < 3; i++)
                        {
                            total += i;
                        }
                    }
                }
                <p>@total</p>
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var semSnap = await roslyn.ExtractAsync(Path.Combine(semDir, "C19Sem.csproj"), new ExtractionOptions(IncludeMethods: true));

            // Type impact: Circle reaches Drawer, does NOT leak Square
            var circleImpact = analyzer.AnalyzeImpact(semSnap.Graph, "C19Sem.Circle")!;
            Assert.Contains(circleImpact.ImpactedNodes, n => n.NodeId == "C19Sem.Drawer");
            Assert.DoesNotContain(circleImpact.ImpactedNodes, n => n.NodeId == "C19Sem.Square");

            // Method impact: Derived1.Execute reaches OpCaller.Call, does NOT leak Derived2.Execute
            var d1Impact = analyzer.AnalyzeImpact(semSnap.Graph, "C19Sem.Derived1.Execute()")!;
            Assert.Contains(d1Impact.ImpactedNodes, n => n.FullName.Contains("OpCaller.Call"));
            Assert.DoesNotContain(d1Impact.ImpactedNodes, n => n.FullName.Contains("Derived2.Execute"));

            // DI: open-generic substitution + conditional TryAdd both detect captives
            var diReport = analyzer.AnalyzeDi(semSnap.Graph);
            Assert.Contains(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "C19Sem.GenericConsumer" && c.ResolvedImplementationTypeId == "C19Sem.DepInt");
            Assert.Contains(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "C19Sem.BranchConsumer");
            Assert.Contains(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "C19Sem.SingleBranchConsumer");

            // Razor inline @{ ... } block complexity counted (base 1 + if 1 + for 1 = 3; cog = 1 + 2 = 3)
            var razorNode = semSnap.Graph.FindNode("C19Sem.Widget");
            Assert.NotNull(razorNode);
            Assert.True(razorNode!.CyclomaticComplexity >= 3);
            Assert.True(razorNode.CognitiveComplexity >= 3);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle20Fixes_PresetCollision_MethodMetricGuard_SelectorAdvisories_SqlAlias_SliceEmpty_FileLocal_Operators_Reflection_DiScope_SarifProject()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yaml = new YamlRuleSetProvider();

            // 1. Cross-type preset ID shadowing is rejected (AL-01)
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("""
                version: 1
                preset: clean-architecture
                rules:
                  - id: CLEAN-001
                    type: max_metric
                    metric: lcom4
                    threshold: 999
                """));

            // 2. Explicit empty allow: [] on slice_isolation is preserved (AL-14)
            var sliceRules = yaml.ParseYaml("""
                version: 1
                rules:
                  - id: SL-EMPTY
                    type: slice_isolation
                    segment: Features
                    allow: []
                """);
            var sliceGraph = new CodeGraph(tempDir,
                [
                    new CodeNode("App.Features.Orders.Handler", "Handler", "App.Features.Orders.Handler", NodeKind.Type, "App")
                    {
                        Namespace = "App.Features.Orders",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode("App.Features.Billing.Contracts.Invoice", "Invoice", "App.Features.Billing.Contracts.Invoice", NodeKind.Type, "App")
                    {
                        Namespace = "App.Features.Billing.Contracts",
                        TypeKind = TypeKind.Class
                    }
                ],
                [
                    new("App.Features.Orders.Handler", "App.Features.Billing.Contracts.Invoice", DependencyKind.Parameter)
                ]);
            var sliceCheck = analyzer.CheckRules(sliceGraph, sliceRules);
            Assert.Equal(1, sliceCheck.TotalViolations);

            // 3. MaxMetricRule(scope: Method) fails closed when MethodsIncluded == false (AL-02)
            var noMethodsGraph = new CodeGraph(tempDir, [new CodeNode("App.Foo", "Foo", "App.Foo", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class }], []);
            var methodMetricRule = new MaxMetricRule("MET-M", "Method CC", "", RuleSeverity.Error, "cyclomatic_complexity", 5, scope: NodeKind.Method);
            var noMethodCheck = analyzer.CheckRules(noMethodsGraph, [methodMetricRule]);
            Assert.True(noMethodCheck.ConfigurationError);

            // 4. Unmatched selectors surface advisory on MaxMetricRule / GodClassRule / NamingConventionRule / SliceIsolationRule (AL-03)
            var advisoryCheck = analyzer.CheckRules(noMethodsGraph,
            [
                new MaxMetricRule("M-MISS", "M", "", RuleSeverity.Warning, "lcom4", 2, targetPattern: "NoSuch.*"),
                new GodClassRule("G-MISS", "G", "", RuleSeverity.Warning, targetPatterns: ["NoSuch.*"]),
                new NamingConventionRule("N-MISS", "N", "", RuleSeverity.Warning, "NoSuch.*", "*Svc"),
                new SliceIsolationRule("S-MISS", "S", "", RuleSeverity.Warning, "NonExistentSegment", ["Contracts"])
            ]);
            Assert.NotNull(advisoryCheck.Note);
            Assert.Contains("M-MISS", advisoryCheck.Note);
            Assert.Contains("G-MISS", advisoryCheck.Note);
            Assert.Contains("N-MISS", advisoryCheck.Note);
            Assert.Contains("S-MISS", advisoryCheck.Note);

            // 5. SQL read-only validator allows reserved keywords as column aliases after AS (AL-07)
            GraphSqlQueryEngine.ValidateReadOnlySql("SELECT name AS delete, id AS attach FROM nodes LIMIT 1");

            // 6. SARIF preserves project attribution on linked-file duplicate diagnostics (AL-06)
            var sarifJson = SarifExporter.Export(analyzerDiagnostics:
            [
                new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Info, "Mark static", new SourceLocation("../Shared.cs", 5), "P1"),
                new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Info, "Mark static", new SourceLocation("../Shared.cs", 5), "P2")
            ]);
            using (var doc = System.Text.Json.JsonDocument.Parse(sarifJson))
            {
                var results = doc.RootElement.GetProperty("runs")[0].GetProperty("results");
                Assert.Equal(2, results.GetArrayLength());
            }

            // 7. Analyzer diagnostics reconciled into EvaluatedRules (AUD-02)
            var diagGraph = new CodeGraph(tempDir, [new CodeNode("App.Foo", "Foo", "App.Foo", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                AnalyzerDiagnostics = [
                    new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Warning, "Mark static", new SourceLocation("Foo.cs", 5), "App")
                ]
            });
            var diagCheck = analyzer.CheckRules(diagGraph, [new NoCyclesRule("CYC", "Cycles", "", RuleSeverity.Error, NodeKind.Namespace)], includeAnalyzerDiagnostics: true);
            Assert.NotNull(diagCheck.EvaluatedRules);
            Assert.Equal(diagCheck.RulesEvaluated, diagCheck.EvaluatedRules!.Count);
            Assert.Equal(diagCheck.TotalViolations, diagCheck.EvaluatedRules.Sum(r => r.ViolationCount));

            // 8. DiffSnapshots propagates VacuousConfiguration into ConfigurationError (AL-13)
            var vacSnap = new ArchitectureSnapshot("v1", tempDir, DateTimeOffset.UtcNow, noMethodsGraph);
            var vacDiff = analyzer.DiffSnapshots(vacSnap, vacSnap, [new NoCyclesRule("CYC", "Cycles", "", RuleSeverity.Error, NodeKind.Namespace)], rootNamespace: "DoesNotExistRoot");
            Assert.True(vacDiff.VacuousConfiguration);
            Assert.True(vacDiff.ConfigurationError);

            // 9. Exact unqualified method name without params matches full method signature before suffix/contains (IMP-01)
            var methGraph = new CodeGraph(tempDir, [
                    new CodeNode("App.Svc.Run()", "Run", "App.Svc.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.Svc" },
                    new CodeNode("App.Other.Run()", "Run", "App.Other.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.Other" }
                ], [], new CodeGraphOptions
            {
                MethodsIncluded = true
            });
            var (resolvedM, ambigM) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(methGraph, "App.Svc.Run");
            Assert.NotNull(resolvedM);
            Assert.Empty(ambigM);
            Assert.Equal("App.Svc.Run()", resolvedM!.Id);

            // 10. End-to-end Roslyn: file-local types, user-defined operator edge, delegate Invoke, partial BaseList location,
            //     reflection GetMethod entry point, DI separate container Clear() isolation, DI RemoveAll wiring, Avalonia x:DataType
            var semDir = Path.Combine(tempDir, "C20Sem");
            WriteFile(semDir, "C20Sem.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(semDir, "FileA.cs", """
                namespace C20Sem;
                file sealed class Secret { public static int V() => 1; }
                public static class UserA { public static int Go() => Secret.V(); }
                """);
            WriteFile(semDir, "FileB.cs", """
                namespace C20Sem;
                file sealed class Secret { public static int V() => 2; }
                public static class UserB { public static int Go() => Secret.V(); }
                """);
            WriteFile(semDir, "PartA.cs", """
                namespace C20Sem;
                public interface IPartMarker { }
                public partial class SplitType { public int A => 1; }
                """);
            WriteFile(semDir, "PartB.cs", """
                namespace C20Sem;
                public partial class SplitType : IPartMarker { public int B => 2; }
                """);
            WriteFile(semDir, "View.axaml", """
                <UserControl xmlns="https://github.com/avaloniaui"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                             xmlns:vm="clr-namespace:C20Sem"
                             x:DataType="vm:AvaloniaVm" />
                """);
            WriteFile(semDir, "Program.cs", """
                using System;
                using C20Sem;

                [assembly: AsmMark(typeof(AsmMarkedTarget))]

                var a = new Vec(1) + new Vec(2);
                MyCallback cb = () => a.X;
                _ = cb();
                _ = UserA.Go() + UserB.Go();
                _ = new SplitType();
                _ = typeof(ReflTarget).GetMethod("Run");

                var s1 = new ServiceCollection();
                s1.AddScoped<IScopedA, ScopedA>();
                s1.AddSingleton<SingletonA>();
                var s2 = new ServiceCollection();
                s2.Clear();

                s1.RemoveAll<IWired>();

                namespace C20Sem
                {
                    [AttributeUsage(AttributeTargets.Assembly)]
                    public sealed class AsmMarkAttribute(Type t) : Attribute { public Type T { get; } = t; }
                    public sealed class AsmMarkedTarget { }
                    public delegate int MyCallback();
                    public sealed class AvaloniaVm { }
                    public sealed class ReflTarget { public void Run() { } }
                    public readonly record struct Vec(int X) { public static Vec operator +(Vec a, Vec b) => new(a.X + b.X); }

                    public interface IServiceCollection { void Clear(); }
                    public sealed class ServiceCollection : IServiceCollection { public void Clear() { } }
                    public static class DiExt
                    {
                        public static IServiceCollection AddScoped<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s) => s;
                        public static IServiceCollection RemoveAll<T1>(this IServiceCollection s) => s;
                    }
                    public interface IScopedA { }
                    public sealed class ScopedA : IScopedA { }
                    public sealed class SingletonA(IScopedA dep) { }
                    public interface IWired { }
                    public sealed class WiredImpl : IWired { }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var semSnap = await roslyn.ExtractAsync(Path.Combine(semDir, "C20Sem.csproj"), new ExtractionOptions(IncludeMethods: true));

            // File-local types get distinct IDs
            var secrets = semSnap.Graph.GetNodes(NodeKind.Type).Where(n => n.Name == "Secret").ToList();
            Assert.Equal(2, secrets.Count);
            Assert.NotEqual(secrets[0].Id, secrets[1].Id);

            // Operator + method node + call edge
            var opNode = semSnap.Graph.GetNodes(NodeKind.Method).FirstOrDefault(m => m.Name == "op_Addition" && m.ContainingTypeId == "C20Sem.Vec");
            Assert.NotNull(opNode);
            Assert.Contains(semSnap.Graph.Edges, e => e.Kind == DependencyKind.MethodCall && e.ToId == opNode!.Id);

            // Delegate Invoke exists and is NOT flagged dead
            var delInvoke = semSnap.Graph.GetNodes(NodeKind.Method).FirstOrDefault(m => m.FullName.Contains("MyCallback.Invoke"));
            Assert.NotNull(delInvoke);
            var deadMethods = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.NodeId == delInvoke!.Id);
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName.Contains("ReflTarget.Run"));

            // Partial BaseList location points to PartB.cs
            var implEdge = semSnap.Graph.Edges.FirstOrDefault(e => e.FromId == "C20Sem.SplitType" && e.ToId == "C20Sem.IPartMarker" && e.Kind == DependencyKind.Implements);
            Assert.NotNull(implEdge);
            Assert.NotNull(implEdge!.Location);
            Assert.EndsWith("PartB.cs", implEdge.Location!.FilePath, StringComparison.OrdinalIgnoreCase);

            // Separate container Clear() did NOT erase s1's captive dependency
            var diReport = analyzer.AnalyzeDi(semSnap.Graph);
            Assert.Contains(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "C20Sem.SingletonA");

            // Avalonia x:DataType keeps AvaloniaVm live
            var deadTypes = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Type, profile: "app");
            Assert.DoesNotContain(deadTypes.Candidates, c => c.NodeId == "C20Sem.AvaloniaVm");

            // Assembly attribute edge from project node
            Assert.Contains(semSnap.Graph.Edges, e => e.FromId == "project:C20Sem" && e.ToId == "C20Sem.AsmMarkedTarget" && e.Kind == DependencyKind.Attribute);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle21Fixes_GodClassBaseline_DegradedBaselineDiff_AnalyzerRuleIdCollision_SarifUriBase_SingletonChain_IndependentContainers_Conversions_NestedGenerics_RazorEdges()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. GodClassRule metric drift on an already-baselined type produces 0 new/resolved violations (AL-01)
            var godRule = new GodClassRule("GOD-1", "God class", "", RuleSeverity.Error, maxLines: 500, maxComplexity: 50, maxCoupling: 20, minConditions: 1);
            var g1 = new CodeGraph(tempDir, [new CodeNode("App.Big", "Big", "App.Big", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class, LineCount = 525 }], []);
            var g2 = new CodeGraph(tempDir, [new CodeNode("App.Big", "Big", "App.Big", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class, LineCount = 526 }], []);
            var godDiff = analyzer.DiffSnapshots(
                new ArchitectureSnapshot("s1", tempDir, DateTimeOffset.UtcNow, g1),
                new ArchitectureSnapshot("s2", tempDir, DateTimeOffset.UtcNow, g2),
                [godRule]);
            Assert.Empty(godDiff.NewViolations);
            Assert.Empty(godDiff.ResolvedViolations);

            // 2. DiffSnapshots symmetrically excludes degraded baseline projects when excludeDegradedProjects=true (MCP-01)
            var degBaseGraph = new CodeGraph(tempDir, [new CodeNode("Broken.Bad", "Bad", "Broken.Bad", NodeKind.Type, "Broken") { Namespace = "Broken", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("roslyn", 2, 1, 1, true, false, DegradedProjects: ["Broken"])
            });
            var healthyCurrGraph = new CodeGraph(tempDir, [new CodeNode("Broken.Bad", "Bad", "Broken.Bad", NodeKind.Type, "Broken") { Namespace = "Broken", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("roslyn", 2, 2, 0, false, false)
            });
            var namingRule = new NamingConventionRule("NAME-1", "Naming", "", RuleSeverity.Error, "Broken.*", "I*");
            var degDiff = analyzer.DiffSnapshots(
                new ArchitectureSnapshot("b", tempDir, DateTimeOffset.UtcNow, degBaseGraph),
                new ArchitectureSnapshot("c", tempDir, DateTimeOffset.UtcNow, healthyCurrGraph),
                [namingRule],
                excludeDegradedProjects: true);
            Assert.Empty(degDiff.NewViolations);

            // 3. YAML rule colliding with Roslyn analyzer ID gets separate EvaluatedRuleSummary rows (MCP-05)
            var colGraph = new CodeGraph(tempDir, [new CodeNode("App.Bad", "Bad", "App.Bad", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                AnalyzerDiagnostics = [
                    new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Warning, "Mark static", new SourceLocation("Bad.cs", 1), "App"),
                    new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Warning, "Mark static 2", new SourceLocation("Bad.cs", 2), "App")
                ]
            });
            var colReport = analyzer.CheckRules(colGraph, [new NamingConventionRule("CA1822", "Custom naming", "", RuleSeverity.Error, "App.*", "I*")], includeAnalyzerDiagnostics: true);
            Assert.NotNull(colReport.EvaluatedRules);
            Assert.Equal(2, colReport.EvaluatedRules!.Count);
            Assert.Equal(1, colReport.EvaluatedRules.Single(r => r.Name == "Custom naming").ViolationCount);
            Assert.Equal(2, colReport.EvaluatedRules.Single(r => r.Name.Contains("[analyzer]")).ViolationCount);
            Assert.Equal(colReport.TotalViolations, colReport.EvaluatedRules.Sum(r => r.ViolationCount));

            // 4. Default omitted categories in GetAnalyzerDiagnostics consistently returns default 3 categories (MCP-07)
            var anaDefault = analyzer.GetAnalyzerDiagnostics(colGraph, categories: null, minSeverity: RuleSeverity.Warning);
            var anaExplicit = analyzer.GetAnalyzerDiagnostics(colGraph, categories: ["Design", "Maintainability", "Performance"], minSeverity: RuleSeverity.Warning);
            Assert.Equal(anaExplicit.Categories, anaDefault.Categories);

            // 5. SARIF emits originalUriBaseIds and uriBaseId when rootPath is provided (AL-06)
            var sarifWithRoot = SarifExporter.Export(
                violations: [new RuleViolation("R1", "Rule 1", RuleSeverity.Error, "msg", Location: new SourceLocation("src/Foo.cs", 10, 2))],
                rootPath: tempDir);
            using (var doc = System.Text.Json.JsonDocument.Parse(sarifWithRoot))
            {
                var run = doc.RootElement.GetProperty("runs")[0];
                Assert.True(run.TryGetProperty("originalUriBaseIds", out var baseIds));
                Assert.True(baseIds.TryGetProperty("SRCROOT", out _));
                var artLoc = run.GetProperty("results")[0].GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation");
                Assert.Equal("SRCROOT", artLoc.GetProperty("uriBaseId").GetString());
            }

            // 6. Structurally empty baseline does not produce bogus resolved ARCHLENS-CONFIG-001 (AL-12)
            var emptyBaseSnap = new ArchitectureSnapshot("e1", tempDir, DateTimeOffset.UtcNow, new CodeGraph(tempDir, [], []));
            var nonEmptyCurrSnap = new ArchitectureSnapshot("e2", tempDir, DateTimeOffset.UtcNow, healthyCurrGraph);
            var emptyBaseDiff = analyzer.DiffSnapshots(emptyBaseSnap, nonEmptyCurrSnap, [namingRule], rootNamespace: "Broken");
            Assert.DoesNotContain(emptyBaseDiff.ResolvedViolations, v => v.RuleId == "ARCHLENS-CONFIG-001");

            // 7. End-to-end Roslyn: Singleton->Singleton->Scoped chain (DI-01), independent returned ServiceCollections (DI-02),
            //    explicit & implicit conversions (GRAPH-01), nested closed generic outer type arg (GRAPH-04), Razor @code qualified edges (UI-01)
            var semDir = Path.Combine(tempDir, "C21Sem");
            WriteFile(semDir, "C21Sem.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(semDir, "Home.razor", """
                @page "/"
                @inject IRazorSvc Svc
                @code {
                    protected override void OnInitialized()
                    {
                        Svc.Do();
                        RazorHelper.Hit();
                    }
                }
                """);
            WriteFile(semDir, "Program.cs", """
                using C21Sem;

                var services = new ServiceCollection();
                services.AddScoped<IChainScoped, ChainScoped>();
                services.AddSingleton<ChainMiddle>();
                services.AddSingleton<ChainOuter>();

                _ = Containers.BuildAlpha();
                _ = Containers.BuildBeta();
                _ = Converter.Read(Converter.Make(1.5m));
                _ = new OuterHolder();

                namespace C21Sem
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }
                    public static class DiExt
                    {
                        public static IServiceCollection AddScoped<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1>(this IServiceCollection s) => s;
                    }
                    public interface IChainScoped { }
                    public sealed class ChainScoped : IChainScoped { }
                    public sealed class ChainMiddle(IChainScoped dep) { }
                    public sealed class ChainOuter(ChainMiddle mid) { }

                    public interface ICross { }
                    public sealed class CrossImpl : ICross { }
                    public sealed class CrossConsumer(ICross c) { }
                    public static class Containers
                    {
                        public static IServiceCollection BuildAlpha() { var a = new ServiceCollection(); a.AddSingleton<CrossConsumer>(); return a; }
                        public static IServiceCollection BuildBeta() { var b = new ServiceCollection(); b.AddScoped<ICross, CrossImpl>(); return b; }
                    }

                    public readonly record struct Money(decimal Amount)
                    {
                        public static explicit operator Money(decimal d) => new(d);
                        public static implicit operator decimal(Money m) => m.Amount;
                    }
                    public static class Converter
                    {
                        public static Money Make(decimal d) => (Money)d;
                        public static decimal Read(Money m) => m;
                    }

                    public sealed class Person { }
                    public sealed class Target { }
                    public sealed class Outer2<T> { public sealed class Inner<U> { } }
                    public sealed class OuterHolder { public Outer2<Person>.Inner<Target>? Ref; }

                    public interface IRazorSvc { void Do(); }
                    public static class RazorHelper { public static void Hit() { } public static void Do() { } }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(semDir, "C21Sem.csproj"), new ExtractionOptions(IncludeMethods: true));

            // DI-01 & DI-02
            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "C21Sem.ChainOuter" && c.ResolvedImplementationTypeId == "C21Sem.ChainScoped");
            Assert.DoesNotContain(di.CaptiveDependencies, c => c.ConsumerTypeId == "C21Sem.CrossConsumer");

            // GRAPH-01: explicit + implicit conversion call edges
            var expOp = snap.Graph.GetNodes(NodeKind.Method).First(m => m.Name == "op_Explicit" && m.ContainingTypeId == "C21Sem.Money");
            var impOp = snap.Graph.GetNodes(NodeKind.Method).First(m => m.Name == "op_Implicit" && m.ContainingTypeId == "C21Sem.Money");
            Assert.Contains(snap.Graph.Edges, e => e.Kind == DependencyKind.MethodCall && e.ToId == expOp.Id);
            Assert.Contains(snap.Graph.Edges, e => e.Kind == DependencyKind.MethodCall && e.ToId == impOp.Id);

            // GRAPH-04: outer generic argument emits GenericArgument edge
            Assert.Contains(snap.Graph.Edges, e => e.FromId == "C21Sem.OuterHolder" && e.ToId == "C21Sem.Person" && e.Kind == DependencyKind.GenericArgument);

            // UI-01: Razor @code emits real MethodCall edge for RazorHelper.Hit() and does NOT falsely mark RazorHelper.Do() live
            var hitMethod = snap.Graph.GetNodes(NodeKind.Method).First(m => m.FullName == "C21Sem.RazorHelper.Hit()");
            Assert.Contains(snap.Graph.Edges, e => e.Kind == DependencyKind.MethodCall && e.FromId.Contains("Home.OnInitialized") && e.ToId == hitMethod.Id);
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains(deadMethods.Candidates, c => c.FullName == "C21Sem.RazorHelper.Do()");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle22Fixes_WildcardCache_DuplicateProjectNames_AnalyzerCollision_ExpandedCycle_RoslynSemantics_And_IlParity()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. MCP-01: Colliding analyzer diagnostic ID gets namespaced as analyzer:{id}
            var collideGraph = new CodeGraph(tempDir, [new CodeNode("C22.Sample", "Sample", "C22.Sample", NodeKind.Type, "C22") { Namespace = "C22", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("C22", "C22.csproj", "net10.0", [], [], 1, 1)],
                AnalyzerDiagnostics = [
                    new AnalyzerDiagnostic("CA1822", "Mark members as static", "Performance", RuleSeverity.Info, "Member can be static", new SourceLocation("Sample.cs", 5, 1), "C22")
                ]
            });
            var collidingRule = new MaxMetricRule("CA1822", "Custom CA1822 rule", "Custom colliding rule", RuleSeverity.Warning, "lines", 0, scope: NodeKind.Type);
            var collideReport = analyzer.CheckRules(collideGraph, [collidingRule], includeAnalyzerDiagnostics: true);
            Assert.Contains(collideReport.EvaluatedRules!, r => r.Id == "CA1822" && r.Name == "Custom CA1822 rule");
            Assert.Contains(collideReport.EvaluatedRules!, r => r.Id == "analyzer:CA1822");
            Assert.Equal(2, collideReport.EvaluatedRules!.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.Contains(collideReport.Violations, v => v.RuleId == "analyzer:CA1822");

            // 2. MCP-02: Expanding an SCC (X<->Y -> X<->Y<->Z) must NOT report X<->Y as resolved
            var baseCycleGraph = new CodeGraph(tempDir, [
                    new CodeNode("ns:App.X", "App.X", "App.X", NodeKind.Namespace, "App") { Namespace = "App.X" },
                    new CodeNode("ns:App.Y", "App.Y", "App.Y", NodeKind.Namespace, "App") { Namespace = "App.Y" },
                    new CodeNode("App.X.A", "A", "App.X.A", NodeKind.Type, "App") { Namespace = "App.X", TypeKind = TypeKind.Class },
                    new CodeNode("App.Y.B", "B", "App.Y.B", NodeKind.Type, "App") { Namespace = "App.Y", TypeKind = TypeKind.Class }
                ], [
                    new DependencyEdge("App.X.A", "App.Y.B", DependencyKind.FieldOrProperty),
                    new DependencyEdge("App.Y.B", "App.X.A", DependencyKind.FieldOrProperty)
                ], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 2, 2)]
            });
            var grownCycleGraph = new CodeGraph(tempDir, [
                    new CodeNode("ns:App.X", "App.X", "App.X", NodeKind.Namespace, "App") { Namespace = "App.X" },
                    new CodeNode("ns:App.Y", "App.Y", "App.Y", NodeKind.Namespace, "App") { Namespace = "App.Y" },
                    new CodeNode("ns:App.Z", "App.Z", "App.Z", NodeKind.Namespace, "App") { Namespace = "App.Z" },
                    new CodeNode("App.X.A", "A", "App.X.A", NodeKind.Type, "App") { Namespace = "App.X", TypeKind = TypeKind.Class },
                    new CodeNode("App.Y.B", "B", "App.Y.B", NodeKind.Type, "App") { Namespace = "App.Y", TypeKind = TypeKind.Class },
                    new CodeNode("App.Z.C", "C", "App.Z.C", NodeKind.Type, "App") { Namespace = "App.Z", TypeKind = TypeKind.Class }
                ], [
                    new DependencyEdge("App.X.A", "App.Y.B", DependencyKind.FieldOrProperty),
                    new DependencyEdge("App.Y.B", "App.X.A", DependencyKind.FieldOrProperty),
                    new DependencyEdge("App.X.A", "App.Z.C", DependencyKind.FieldOrProperty),
                    new DependencyEdge("App.Z.C", "App.X.A", DependencyKind.FieldOrProperty)
                ], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("App", "App.csproj", "net10.0", [], [], 3, 3)]
            });
            var diffReport = analyzer.DiffSnapshots(
                new ArchitectureSnapshot("b1", tempDir, DateTimeOffset.UtcNow.AddMinutes(-1), baseCycleGraph),
                new ArchitectureSnapshot("c1", tempDir, DateTimeOffset.UtcNow, grownCycleGraph));
            Assert.Empty(diffReport.ResolvedCycles);
            Assert.Single(diffReport.AddedCycles);

            // 3. AL-01: External wildcard <Compile Include="../ext/*.cs" /> invalidates warm cache when dir is created later
            var wildRoot = Path.Combine(tempDir, "WildRepo");
            var wildApp = Path.Combine(wildRoot, "App");
            WriteFile(wildApp, "App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup>
                  <ItemGroup><Compile Include="..\ext\*.cs" /></ItemGroup>
                </Project>
                """);
            WriteFile(wildApp, "Base.cs", "namespace WildApp; public sealed class BaseType { }");
            var wildCacheDb = Path.Combine(tempDir, "wild-cache.db");
            using (var cache = new SqliteGraphCache(wildCacheDb))
            using (var roslynWild = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var mgr = new WorkspaceSessionManager([roslynWild], cache))
            {
                var snap1 = await mgr.GetOrLoadAsync(Path.Combine(wildApp, "App.csproj"));
                Assert.DoesNotContain(snap1.Graph.GetNodes(NodeKind.Type), n => n.FullName == "WildApp.AddedExternal");

                WriteFile(Path.Combine(wildRoot, "ext"), "Added.cs", "namespace WildApp; public sealed class AddedExternal { }");
                var snap2 = await mgr.GetOrLoadAsync(Path.Combine(wildApp, "App.csproj"));
                Assert.Contains(snap2.Graph.GetNodes(NodeKind.Type), n => n.FullName == "WildApp.AddedExternal");
            }

            // 4. AL-02: Duplicate .csproj file stems with distinct AssemblyName load cleanly without colliding
            var dupRoot = Path.Combine(tempDir, "DupProj");
            WriteFile(dupRoot, "Dup.slnx", """
                <Solution>
                  <Project Path="One/Shared.csproj" />
                  <Project Path="Two/Shared.csproj" />
                </Solution>
                """);
            WriteFile(dupRoot, "One/Shared.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>One.Shared</AssemblyName></PropertyGroup>
                </Project>
                """);
            WriteFile(dupRoot, "One/A.cs", "namespace OneNs; public sealed class A { }");
            WriteFile(dupRoot, "Two/Shared.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><AssemblyName>Two.Shared</AssemblyName></PropertyGroup>
                  <ItemGroup><ProjectReference Include="..\One\Shared.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(dupRoot, "Two/B.cs", "namespace TwoNs; public sealed class B { public OneNs.A? Ref { get; set; } }");

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var dupSnap = await roslyn.ExtractAsync(Path.Combine(dupRoot, "Dup.slnx"));
            Assert.Equal(2, dupSnap.Graph.Projects.Count);
            Assert.Contains(dupSnap.Graph.Projects, p => p.Name == "One.Shared");
            Assert.Contains(dupSnap.Graph.Projects, p => p.Name == "Two.Shared");

            // 5. Roslyn semantics: GRAPH-01 (explicit iface impls), GRAPH-02 (1x attr weights), GRAPH-03 (outer generic edge),
            //    GRAPH-05 (C# 14 extension member ID), DI-01 (AddHttpClient TryAdd dedup), DEAD-01 (Razor @code property/nested calls),
            //    DEAD-03 (IMessageHandler entry point)
            var semDir = Path.Combine(tempDir, "C22Sem");
            WriteFile(semDir, "C22Sem.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <OutputType>Exe</OutputType>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(semDir, "Comp.razor", """
                @page "/c22"
                <span>@Message</span>
                <span>@Helper.Describe()</span>
                @code {
                    public string Message => new FirstService().Do();
                    private static class Helper
                    {
                        public static string Describe() => new SecondService().Do();
                    }
                }
                """);
            WriteFile(semDir, "Program.cs", """
                using System;
                using C22Sem;
                using Microsoft.Extensions.DependencyInjection;

                var services = new ServiceCollection();
                services.AddHttpClient<FirstService>();
                services.AddHttpClient<SecondService>();
                _ = new NestedUser();
                _ = "hi".Whisper();
                _ = new Multi();

                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }
                    public static class HttpClientFactoryServiceCollectionExtensions
                    {
                        public static IServiceCollection AddHttpClient<TClient>(this IServiceCollection s) where TClient : class => s;
                    }
                }

                namespace C22Sem
                {
                    public interface IA { void M(); }
                    public interface IB { void M(); }
                    public sealed class Multi : IA, IB
                    {
                        void IA.M() { }
                        void IB.M() { }
                    }

                    [AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
                    public sealed class TagAttribute : Attribute { }

                    [Tag]
                    [Tag]
                    public sealed class AttrTarget
                    {
                        [Tag]
                        public void Run([Tag] int x) { }
                    }

                    public sealed class OuterArg { }
                    public sealed class InnerArg { }
                    public sealed class OuterBox<T>
                    {
                        public sealed class InnerBox<U> { }
                    }
                    public sealed class NestedUser
                    {
                        public OuterBox<OuterArg>.InnerBox<InnerArg>? Field;
                    }

                    public static class StringExt
                    {
                        extension(string text)
                        {
                            public string Whisper() => text.ToLowerInvariant();
                        }
                    }

                    public sealed class FirstService { public string Do() => "a"; }
                    public sealed class SecondService { public string Do() => "b"; }

                    public interface IMessageHandler<T> { void Handle(T msg); }
                    public sealed class OrderMsg { }
                    public sealed class OrderMsgHandler : IMessageHandler<OrderMsg>
                    {
                        public void Handle(OrderMsg msg) { }
                    }
                }
                """);

            var semSnap = await roslyn.ExtractAsync(Path.Combine(semDir, "C22Sem.csproj"), new ExtractionOptions(IncludeMethods: true));

            // GRAPH-01: both IA.M and IB.M exist as distinct Method nodes
            var multiMethods = semSnap.Graph.GetNodes(NodeKind.Method)
                .Where(m => m.ContainingTypeId == "C22Sem.Multi")
                .ToList();
            Assert.Equal(2, multiMethods.Count);
            Assert.Contains(multiMethods, m => m.Id.Contains("IA.M()", StringComparison.Ordinal));
            Assert.Contains(multiMethods, m => m.Id.Contains("IB.M()", StringComparison.Ordinal));

            // GRAPH-02: exact 1x attribute weight (2 on class + 1 on method + 1 on param = 4, NOT 8!)
            var attrEdge = Assert.Single(semSnap.Graph.Edges,
                e => e.FromId == "C22Sem.AttrTarget" && e.ToId == "C22Sem.TagAttribute" && e.Kind == DependencyKind.Attribute);
            Assert.Equal(4, attrEdge.Weight);

            // GRAPH-03: OuterBox<T> receives TypeReference edge and is NOT reported dead
            Assert.Contains(semSnap.Graph.Edges,
                e => e.FromId == "C22Sem.NestedUser" && e.ToId == "C22Sem.OuterBox<T>" && e.Kind == DependencyKind.TypeReference);
            var deadTypes = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Type, profile: "app");
            Assert.DoesNotContain(deadTypes.Candidates, c => c.FullName == "C22Sem.OuterBox<T>");

            // DEAD-03: IMessageHandler implementation is recognized as entry point
            Assert.DoesNotContain(deadTypes.Candidates, c => c.FullName == "C22Sem.OrderMsgHandler");

            // GRAPH-05: C# 14 extension member method ID includes receiver parameter type
            Assert.Contains(semSnap.Graph.GetNodes(NodeKind.Method),
                m => m.FullName == "C22Sem.StringExt.Whisper(string)");

            // DI-01: AddHttpClient emits deduplicated single IHttpClientFactory (TryAdd)
            var di = analyzer.AnalyzeDi(semSnap.Graph);
            Assert.Single(di.Registrations, r => r.ServiceTypeId == "System.Net.Http.IHttpClientFactory");

            // DEAD-01: Razor @code property & nested class calls keep FirstService.Do() and SecondService.Do() alive
            var deadMethods = analyzer.AnalyzeDeadCode(semSnap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName == "C22Sem.FirstService.Do()");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.FullName == "C22Sem.SecondService.Do()");

            // 6. IL-01 (record struct -> Record) & IL-03 (generic parameter names instead of M0/T0) + DEAD-02 warning note
            var ilSrc = """
                namespace IlCheck;
                public readonly record struct Point(int X, int Y);
                public sealed class GenericBox<TItem>
                {
                    public TItem Echo(TItem value) => value;
                    public TResult Map<TResult>(TResult input) => input;
                }
                """;
            var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(ilSrc);
            var refs = new[]
            {
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location)
            };
            var ilComp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                "IlCheck",
                [syntaxTree],
                refs,
                new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
            var ilDll = Path.Combine(tempDir, "IlCheck.dll");
            var emitRes = ilComp.Emit(ilDll);
            Assert.True(emitRes.Success, string.Join("; ", emitRes.Diagnostics));

            var ilExtractor = new MetadataCodeGraphExtractor();
            var ilSnap = await ilExtractor.ExtractAsync(ilDll, new ExtractionOptions(IncludeMethods: true));
            var pointNode = ilSnap.Graph.FindNode("IlCheck.Point");
            Assert.NotNull(pointNode);
            Assert.Equal(TypeKind.Record, pointNode!.TypeKind);
            Assert.Contains(ilSnap.Graph.GetNodes(NodeKind.Method), m => m.FullName == "IlCheck.GenericBox<TItem>.Echo(TItem)");
            Assert.Contains(ilSnap.Graph.GetNodes(NodeKind.Method), m => m.FullName == "IlCheck.GenericBox<TItem>.Map<TResult>(TResult)");

            var ilDeadMethodReport = analyzer.AnalyzeDeadCode(ilSnap.Graph, NodeKind.Method, profile: "app");
            Assert.Contains("IL backend", ilDeadMethodReport.Note ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Feedback_DiffReevaluatesSessionBaselineWhenOnlyTheCyclePolicyChanges()
    {
        var tempDir = CreateTempDir();
        try
        {
            const string configPath = ".archlens.yaml";
            var nodes = new CodeNode[]
            {
                new CodeNode("App.Parent", "Parent", "App.Parent", NodeKind.Type, "App") { Namespace = "App" },
                new CodeNode("App.Child.Component", "Component", "App.Child.Component", NodeKind.Type, "App") { Namespace = "App.Child" }
            };
            var graph = new CodeGraph(tempDir, nodes,
                [
                    new(nodes[0].Id, nodes[1].Id, DependencyKind.MethodCall),
                    new(nodes[1].Id, nodes[0].Id, DependencyKind.MethodCall)
                ]);
            var policy = """
                rules:
                  - id: CYC
                    type: no_cycles
                    scope: namespace
                    severity: warning
                    include_parent_child: true
                """;
            WriteFile(tempDir, configPath, policy);
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(graph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            var check = await tools.CheckRulesAsync(tempDir);
            Assert.NotEqual(true, check.IsError);
            using var checkJson = JsonDocument.Parse(((ModelContextProtocol.Protocol.TextContentBlock)check.Content[0]).Text);
            Assert.Equal(1, checkJson.RootElement.GetProperty("totalViolations").GetInt32());

            WriteFile(tempDir, configPath, policy.Replace("scope: namespace", "scope: project", StringComparison.Ordinal));
            var recheck = await tools.CheckRulesAsync(tempDir);
            Assert.NotEqual(true, recheck.IsError);
            var result = await tools.DiffAgainstBaselineAsync(tempDir, summaryOnly: true);
            Assert.NotEqual(true, result.IsError);
            using var json = JsonDocument.Parse(((ModelContextProtocol.Protocol.TextContentBlock)result.Content[0]).Text);
            Assert.True(json.RootElement.GetProperty("baselineRulesDiffer").GetBoolean());
            Assert.Contains("evaluated with the current rules", json.RootElement.GetProperty("note").GetString());
            var diff = json.RootElement.GetProperty("diff");
            Assert.Equal(0, diff.GetProperty("totalAddedCycles").GetInt32());
            Assert.Equal(0, diff.GetProperty("totalResolvedCycles").GetInt32());
            Assert.Equal(0, diff.GetProperty("totalResolvedViolations").GetInt32());
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void Feedback_DiffReturnsCycleDetailsForTheConfiguredScope()
    {
        var nodes = new CodeNode[]
        {
            new CodeNode("App.First.Node", "Node", "App.First.Node", NodeKind.Type, "First") { Namespace = "App.First" },
            new CodeNode("App.Second.Node", "Node", "App.Second.Node", NodeKind.Type, "Second") { Namespace = "App.Second" }
        };
        var graph = new CodeGraph("C:/repo", nodes,
            [
                new(nodes[0].Id, nodes[1].Id, DependencyKind.TypeReference),
                new(nodes[1].Id, nodes[0].Id, DependencyKind.TypeReference)
            ]);
        var baseline = new ArchitectureSnapshot("base", graph.RootPath, DateTimeOffset.UtcNow, new CodeGraph(graph.RootPath, nodes, []));
        var current = baseline with { SnapshotId = "current", Graph = graph };
        var rules = new[] { new NoCyclesRule("CYC", "Project cycles", "", RuleSeverity.Warning, NodeKind.Project) };

        var diff = new ArchitectureAnalyzerService().DiffSnapshots(baseline, current, rules);

        Assert.Equal(NodeKind.Project, Assert.Single(diff.AddedCycles).Scope);
        Assert.Equal(RuleSeverity.Warning, Assert.Single(diff.NewViolations).Severity);
    }

    [Fact]
    public void Feedback_MetricAcknowledgementsOnlyAcceptDebtUpToTheConfiguredLimits()
    {
        var rules = new YamlRuleSetProvider().ParseYaml("""
            rules:
              - id: LOC
                type: max_metric
                severity: warning
                metric: line_count
                threshold: 10
                acknowledge:
                  - symbol: App.Legacy*
                    reason: Migration in progress
                    max_value: 20
              - id: SIZE
                type: god_class
                severity: warning
                max_lines: 10
                min_conditions: 1
                acknowledge:
                  - symbol: App.Legacy*
                    reason: Reviewed in the debt register
                    max_lines: 20
            """);
        var graph = new CodeGraph("C:/repo",
            [
                new CodeNode("App.Legacy", "Legacy", "App.Legacy", NodeKind.Type, "App") { Namespace = "App", LineCount = 20 },
                new CodeNode("App.LegacyGrew", "LegacyGrew", "App.LegacyGrew", NodeKind.Type, "App") { Namespace = "App", LineCount = 21 },
                new CodeNode("App.New", "New", "App.New", NodeKind.Type, "App") { Namespace = "App", LineCount = 20 }
            ], []);

        var report = new ArchitectureAnalyzerService().CheckRules(graph, rules);

        Assert.Equal(4, report.WarningCount);
        Assert.Equal(2, report.AcknowledgedViolationCount);
        Assert.All(report.AcknowledgedViolations!, ack => Assert.Equal("App.Legacy", ack.Symbol));
        Assert.Contains(report.AcknowledgedViolations!, ack => ack.Reason == "Migration in progress");
        Assert.All(report.Violations, v => Assert.NotEqual("App.Legacy", v.NodeId));
    }

    [Fact]
    public void Feedback_ImpactCountsEachContainingTypeOnceAtTheNearestDistance()
    {
        var target = new CodeNode("A", "A", "A", NodeKind.Type, "App");
        var graph = new CodeGraph("C:/repo",
            [
                target,
                new CodeNode("A.Request", "Request", "A.Request", NodeKind.Type, "App") { ContainingTypeId = "A" },
                new("Agent", "Agent", "Agent", NodeKind.Type, "App"),
                new CodeNode("Agent.Event", "Event", "Agent.Event", NodeKind.Type, "App") { ContainingTypeId = "Agent" },
                new CodeNode("Agent.Event.Payload", "Payload", "Agent.Event.Payload", NodeKind.Type, "App") { ContainingTypeId = "Agent.Event" },
                new("Caller", "Caller", "Caller", NodeKind.Type, "App")
            ],
            [
                new("A.Request", "A", DependencyKind.TypeReference),
                new("Agent.Event.Payload", "A.Request", DependencyKind.MethodCall),
                new("Agent.Event", "Agent", DependencyKind.TypeReference),
                new("Caller", "Agent", DependencyKind.MethodCall)
            ]);

        var impact = ImpactAnalyzer.Analyze(graph, target, maxDepth: 2);

        Assert.Equal(1, impact.DirectDependentsCount);
        Assert.Equal(2, impact.TotalTransitiveDependentsCount);
        Assert.Collection(impact.ImpactedNodes,
            node => { Assert.Equal("Agent", node.NodeId); Assert.Equal(1, node.Distance); },
            node => { Assert.Equal("Caller", node.NodeId); Assert.Equal(2, node.Distance); });
        Assert.Equal("Agent.Event.Payload", Assert.Single(ImpactAnalyzer.Analyze(graph, graph.FindNode("A.Request")!).ImpactedNodes).NodeId);
    }

    [Fact]
    public async Task Cycle23Fixes_GenericResolution_ImpactContracts_DiTryAdd_CustomMethodMetric_YamlValidation_IlStaticAndStateMachines()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();
            var yaml = new YamlRuleSetProvider();

            // 1. Generic type query without <T> resolves to type, NOT unrelated consumer method with Box<int> parameter
            var resNodes = new List<CodeNode>
            {
                new CodeNode("Imp.Box<T>", "Box<T>", "Imp.Box<T>", NodeKind.Type, "App") { Namespace = "Imp", TypeKind = TypeKind.Class },
                new CodeNode("Imp.OnlyCaller", "OnlyCaller", "Imp.OnlyCaller", NodeKind.Type, "App") { Namespace = "Imp", TypeKind = TypeKind.Class },
                new CodeNode("Imp.OnlyCaller.Consume(Imp.Box<int>)", "Consume", "Imp.OnlyCaller.Consume(Imp.Box<int>)", NodeKind.Method, "App")
                {
                    Namespace = "Imp",
                    ContainingTypeId = "Imp.OnlyCaller"
                }
            };
            var resGraph = new CodeGraph(tempDir, resNodes, [], new CodeGraphOptions { MethodsIncluded = true });
            var (resolved, ambiguous) = ArchitectureAnalyzerService.ResolveNodeWithAmbiguity(resGraph, "Imp.Box");
            Assert.Empty(ambiguous);
            Assert.NotNull(resolved);
            Assert.Equal("Imp.Box<T>", resolved!.Id);

            // 2. ImpactAnalyzer balanced generic stripping avoids cross-sibling DI exclusion & matches open generic interface methods,
            //    and skips marker interfaces / data base classes so dead entities report 0 dependents
            var impNodes = new List<CodeNode>
            {
                new CodeNode("App.Container<T>.EntryA<U>", "EntryA<U>", "App.Container<T>.EntryA<U>", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("A.cs", 1, 1),
                    LineCount = 3
                },
                new CodeNode("App.Container<T>.EntryB<U>", "EntryB<U>", "App.Container<T>.EntryB<U>", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("A.cs", 5, 1),
                    LineCount = 3
                },
                new CodeNode("App.ServiceSetup", "ServiceSetup", "App.ServiceSetup", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("S.cs", 1, 1),
                    LineCount = 10
                },
                new CodeNode("App.IAggregateRoot", "IAggregateRoot", "App.IAggregateRoot", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Interface,
                    Location = new SourceLocation("M.cs", 1, 1),
                    LineCount = 1
                },
                new CodeNode("App.BaseEntity", "BaseEntity", "App.BaseEntity", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    IsAbstract = true,
                    Location = new SourceLocation("B.cs", 1, 1),
                    LineCount = 4,
                    MemberCount = 1
                },
                new CodeNode("App.DeadBuyer", "DeadBuyer", "App.DeadBuyer", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("D.cs", 1, 1),
                    LineCount = 4
                },
                new CodeNode("App.CatalogConfig", "CatalogConfig", "App.CatalogConfig", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Location = new SourceLocation("C.cs", 1, 1),
                    LineCount = 10
                },
                new CodeNode("App.Container<T>.IWorker<U>", "IWorker<U>", "App.Container<T>.IWorker<U>", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Interface,
                    MemberCount = 1
                },
                new CodeNode("App.Container<T>.IWorker<U>.Execute(T, U)", "Execute", "App.Container<T>.IWorker<U>.Execute(T, U)", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    ContainingTypeId = "App.Container<T>.IWorker<U>"
                },
                new CodeNode("App.WorkerImpl", "WorkerImpl", "App.WorkerImpl", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.WorkerImpl.Execute(int, string)", "Execute", "App.WorkerImpl.Execute(int, string)", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    ContainingTypeId = "App.WorkerImpl"
                },
                new CodeNode("App.WorkerCaller", "WorkerCaller", "App.WorkerCaller", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.WorkerCaller.Run()", "Run", "App.WorkerCaller.Run()", NodeKind.Method, "App") { Namespace = "App", ContainingTypeId = "App.WorkerCaller" }
            };
            var impEdges = new List<DependencyEdge>
            {
                new("App.ServiceSetup", "App.Container<T>.EntryA<U>", DependencyKind.TypeReference),
                new("App.DeadBuyer", "App.IAggregateRoot", DependencyKind.Implements),
                new("App.DeadBuyer", "App.BaseEntity", DependencyKind.Inherits),
                new("App.CatalogConfig", "App.IAggregateRoot", DependencyKind.TypeReference),
                new("App.CatalogConfig", "App.BaseEntity", DependencyKind.FieldOrProperty),
                new("App.WorkerImpl", "App.Container<T>.IWorker<U>", DependencyKind.Implements),
                new("App.WorkerCaller.Run()", "App.Container<T>.IWorker<U>.Execute(T, U)", DependencyKind.MethodCall)
            };
            var impDi = new List<DiRegistration>
            {
                new("App.Container<int>.EntryB<string>", "App.Container<int>.EntryB<string>", ServiceLifetimeKind.Singleton, RegisteredByTypeId: "App.ServiceSetup")
            };
            var impGraph = new CodeGraph(tempDir, impNodes, impEdges, new CodeGraphOptions { DiRegistrations = impDi, MethodsIncluded = true });

            var entryAImpact = analyzer.AnalyzeImpact(impGraph, "App.Container<T>.EntryA<U>", excludeRegistrations: true)!;
            Assert.Equal(1, entryAImpact.DirectDependentsCount);
            Assert.Contains(entryAImpact.ImpactedNodes, n => n.NodeId == "App.ServiceSetup");

            var deadBuyerImpact = analyzer.AnalyzeImpact(impGraph, "App.DeadBuyer")!;
            Assert.Equal(0, deadBuyerImpact.DirectDependentsCount);

            var workerImpact = analyzer.AnalyzeImpact(impGraph, "App.WorkerImpl.Execute(int, string)")!;
            Assert.Contains(workerImpact.ImpactedNodes, n => n.NodeId == "App.WorkerCaller.Run()");

            // 3. DiGraphAnalyzer: unconditional Add* wins over trailing cross-project TryAdd*
            var diNodes = new List<CodeNode>
            {
                new CodeNode("App.IFoo", "IFoo", "App.IFoo", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Interface },
                new CodeNode("App.IBar", "IBar", "App.IBar", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Interface },
                new CodeNode("App.ScopedFoo", "ScopedFoo", "App.ScopedFoo", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.SingletonFoo", "SingletonFoo", "App.SingletonFoo", NodeKind.Type, "Infra") { Namespace = "Infra", TypeKind = TypeKind.Class },
                new CodeNode("App.SingletonBar", "SingletonBar", "App.SingletonBar", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class },
                new CodeNode("App.ScopedBar", "ScopedBar", "App.ScopedBar", NodeKind.Type, "Infra") { Namespace = "Infra", TypeKind = TypeKind.Class },
                new CodeNode("App.ConsumerFoo", "ConsumerFoo", "App.ConsumerFoo", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Metadata = new Dictionary<string, string> { ["ctorParamTypes"] = "App.IFoo" }
                },
                new CodeNode("App.ConsumerBar", "ConsumerBar", "App.ConsumerBar", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Metadata = new Dictionary<string, string> { ["ctorParamTypes"] = "App.IBar" }
                }
            };
            var diRegs = new List<DiRegistration>
            {
                new("App.IFoo", "App.ScopedFoo", ServiceLifetimeKind.Scoped, ProjectName: "App", IsTryAdd: false),
                new("App.IBar", "App.SingletonBar", ServiceLifetimeKind.Singleton, ProjectName: "App", IsTryAdd: false),
                new("App.IFoo", "App.SingletonFoo", ServiceLifetimeKind.Singleton, ProjectName: "Infra", IsTryAdd: true),
                new("App.IBar", "App.ScopedBar", ServiceLifetimeKind.Scoped, ProjectName: "Infra", IsTryAdd: true),
                new("App.ConsumerFoo", "App.ConsumerFoo", ServiceLifetimeKind.Singleton, ProjectName: "App"),
                new("App.ConsumerBar", "App.ConsumerBar", ServiceLifetimeKind.Singleton, ProjectName: "App")
            };
            var diGraph = new CodeGraph(tempDir, diNodes, [], new CodeGraphOptions { DiRegistrations = diRegs });
            var diReport = analyzer.AnalyzeDi(diGraph);
            Assert.Contains(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "App.ConsumerFoo");
            Assert.DoesNotContain(diReport.CaptiveDependencies, c => c.ConsumerTypeId == "App.ConsumerBar");

            // 4. MaxMetricRule at method scope evaluates custom plugin metrics cleanly
            var customCalc = new FixedMethodCustomMetricCalculator();
            var customRule = new MaxMetricRule("CUST-M", "Custom method metric", "", RuleSeverity.Warning, "custom_score", 10, scope: NodeKind.Method);
            var customCheck = analyzer.CheckRules(resGraph, [customRule], extraMetricCalculators: [customCalc]);
            Assert.False(customCheck.ConfigurationError);
            Assert.Contains(customCheck.Violations, v => v.RuleId == "CUST-M" && v.NodeId == "Imp.OnlyCaller.Consume(Imp.Box<int>)");

            // 5. YAML strict validation & normalized configuration fingerprint
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: R1\n    type: max_metric\n    metric: line_count\n    threshold: .nan\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: R2\n    type: god_class\n    max_lines: -5\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: R3\n    type: forbid_dependency\n    from: A.*\n    to: [B.*]\n    acknowledge:\n      - symbol: A.X\n        reason: nope\n"));
            Assert.Throws<InvalidOperationException>(() => yaml.ParseYaml("version: 1\nrules:\n  - id: R4\n    type: allow_only_dependencies\n    from: A.*\n    allow: [B.*]\n    exclude_from: [A.Skip]\n"));

            var fp1 = YamlRuleSetProvider.GetConfigurationFingerprint("abc", ["clean-architecture", "ddd"], "MyApp");
            var fp2 = YamlRuleSetProvider.GetConfigurationFingerprint("abc", ["ddd", "clean-architecture"], "myapp");
            Assert.Equal(fp1, fp2);

            // 6. IL static class isAbstract=false, double-angle state machines, and overloaded async methods
            var ilProjDir = Path.Combine(tempDir, "IlProbe");
            WriteFile(ilProjDir, "IlProbe.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
                </Project>
                """);
            WriteFile(ilProjDir, "Code.cs", """
                namespace IlProbe;
                public static class UtilHelper { public static int Add(int a, int b) => a + b; }
                public sealed class AsyncWorker
                {
                    public async Task<int> RunAsync(int x)
                    {
                        await Task.Yield();
                        if (x > 1) return 1;
                        if (x > 2) return 2;
                        return 0;
                    }
                    public async Task<int> RunAsync(string s)
                    {
                        await Task.Yield();
                        if (s.Length > 0) return 1;
                        return 0;
                    }
                }
                """);
            var buildProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(ilProjDir, "IlProbe.csproj")}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            var ilExtractor = new MetadataCodeGraphExtractor();
            var ilSnap = await ilExtractor.ExtractAsync(Path.Combine(ilProjDir, "IlProbe.csproj"), new ExtractionOptions(IncludeMethods: true));
            var utilNode = ilSnap.Graph.FindNode("IlProbe.UtilHelper");
            Assert.NotNull(utilNode);
            Assert.True(utilNode!.IsStatic);
            Assert.False(utilNode.IsAbstract);

            var intOverload = ilSnap.Graph.GetNodes(NodeKind.Method).FirstOrDefault(m => m.Id.Contains("RunAsync(int)", StringComparison.Ordinal));
            var strOverload = ilSnap.Graph.GetNodes(NodeKind.Method).FirstOrDefault(m => m.Id.Contains("RunAsync(string)", StringComparison.Ordinal));
            Assert.NotNull(intOverload);
            Assert.NotNull(strOverload);
            Assert.NotEqual(intOverload!.Location?.Line, strOverload!.Location?.Line);
            Assert.True(intOverload.CyclomaticComplexity > strOverload.CyclomaticComplexity);

            // 7. HtmlReportGenerator does not crash on approximate IL snapshots
            var html = HtmlReportGenerator.Generate(ilSnap);
            Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);

            // 8. SarifExporter uses bomdenet/ArchLens informationUri
            var sarif = SarifExporter.Export([]);
            Assert.Contains("https://github.com/bomdenet/ArchLens", sarif, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}

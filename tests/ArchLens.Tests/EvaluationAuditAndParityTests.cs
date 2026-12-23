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

public sealed class EvaluationAuditAndParityTests
{
    [Fact]
    public async Task AuditCycle2Fixes_AnalysisGraphVisualizerImpactDeadCodeCyclesAndMcpGuards()
    {
        var tempDir = CreateTempDir();
        try
        {
            var analyzer = new ArchitectureAnalyzerService();

            // 1. GraphVisualizer sanitizes newlines from filterPattern comments
            var smallGraph = new CodeGraph(tempDir, [
                new CodeNode("Demo.A", "A", "Demo.A", NodeKind.Type, "Demo") { Namespace = "Demo", TypeKind = TypeKind.Class }
            ], []);
            var maliciousFilter = "NoMatch\n  A --> B\r\n%%injected";
            var mermaid = GraphVisualizer.Export(smallGraph, "mermaid", NodeKind.Namespace, maliciousFilter);
            var dot = GraphVisualizer.Export(smallGraph, "dot", NodeKind.Namespace, maliciousFilter);
            var dsl = GraphVisualizer.Export(smallGraph, "structurizr", NodeKind.Namespace, maliciousFilter);
            Assert.DoesNotContain("\n  A --> B", mermaid, StringComparison.Ordinal);
            Assert.DoesNotContain("\n  A --> B", dot, StringComparison.Ordinal);
            Assert.DoesNotContain("\n  A --> B", dsl, StringComparison.Ordinal);

            // 2. ImpactAnalyzer does NOT leak sibling subclasses via shared base class
            var hierNodes = new List<CodeNode>
            {
                new CodeNode("P.BaseStrat", "BaseStrat", "P.BaseStrat", NodeKind.Type, "P") { Namespace = "P", TypeKind = TypeKind.Class, IsAbstract = true },
                new CodeNode("P.RetryStrat", "RetryStrat", "P.RetryStrat", NodeKind.Type, "P") { Namespace = "P", TypeKind = TypeKind.Class },
                new CodeNode("P.TimeoutStrat", "TimeoutStrat", "P.TimeoutStrat", NodeKind.Type, "P") { Namespace = "P", TypeKind = TypeKind.Class },
                new CodeNode("P.Caller", "Caller", "P.Caller", NodeKind.Type, "P") { Namespace = "P", TypeKind = TypeKind.Class }
            };
            var hierEdges = new List<DependencyEdge>
            {
                new("P.RetryStrat", "P.BaseStrat", DependencyKind.Inherits),
                new("P.RetryStrat", "P.BaseStrat", DependencyKind.MethodCall),
                new("P.TimeoutStrat", "P.BaseStrat", DependencyKind.Inherits),
                new("P.TimeoutStrat", "P.BaseStrat", DependencyKind.MethodCall),
                new("P.Caller", "P.BaseStrat", DependencyKind.MethodCall)
            };
            var hierGraph = new CodeGraph(tempDir, hierNodes, hierEdges);
            var impact = analyzer.AnalyzeImpact(hierGraph, "P.RetryStrat");
            Assert.NotNull(impact);
            Assert.Contains(impact!.ImpactedNodes, n => n.NodeId == "P.Caller");
            Assert.DoesNotContain(impact.ImpactedNodes, n => n.NodeId == "P.TimeoutStrat");

            // 3. DeadCodeAnalyzer: --filter preserves reachability from external acknowledge roots,
            //    excludePatterns excluded from TotalEvaluated/EntryPointCount, and paired operators propagate
            var dcNodes = new List<CodeNode>
            {
                new CodeNode("App.Root.Entry", "Entry", "App.Root.Entry", NodeKind.Type, "App") { Namespace = "App.Root", TypeKind = TypeKind.Class },
                new CodeNode("App.Feature.LiveTarget", "LiveTarget", "App.Feature.LiveTarget", NodeKind.Type, "App") { Namespace = "App.Feature", TypeKind = TypeKind.Class },
                new CodeNode("App.Feature.DeadTarget", "DeadTarget", "App.Feature.DeadTarget", NodeKind.Type, "App") { Namespace = "App.Feature", TypeKind = TypeKind.Class },
                new CodeNode("App.Excluded.SkippedEntry", "SkippedEntry", "App.Excluded.SkippedEntry", NodeKind.Type, "App")
                {
                    Namespace = "App.Excluded",
                    TypeKind = TypeKind.Class,
                    Metadata = new Dictionary<string, string> { ["attributes"] = "ApiController" }
                },
                new CodeNode("App.Feature.Val", "Val", "App.Feature.Val", NodeKind.Type, "App") { Namespace = "App.Feature", TypeKind = TypeKind.Struct },
                new CodeNode("App.Feature.Val.op_Equality(Val, Val)", "op_Equality", "App.Feature.Val.op_Equality(Val, Val)", NodeKind.Method, "App")
                {
                    Namespace = "App.Feature",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Public,
                    IsStatic = true,
                    ContainingTypeId = "App.Feature.Val"
                },
                new CodeNode("App.Feature.Val.op_Inequality(Val, Val)", "op_Inequality", "App.Feature.Val.op_Inequality(Val, Val)", NodeKind.Method, "App")
                {
                    Namespace = "App.Feature",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Public,
                    IsStatic = true,
                    ContainingTypeId = "App.Feature.Val"
                },
                new CodeNode("App.Feature.Program.Main()", "Main", "App.Feature.Program.Main()", NodeKind.Method, "App")
                {
                    Namespace = "App.Feature",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Public,
                    IsStatic = true,
                    ContainingTypeId = "App.Feature.LiveTarget"
                }
            };
            var dcEdges = new List<DependencyEdge>
            {
                new("App.Root.Entry", "App.Feature.LiveTarget", DependencyKind.MethodCall),
                new("App.Feature.Program.Main()", "App.Feature.Val.op_Equality(Val, Val)", DependencyKind.MethodCall)
            };
            var dcGraph = new CodeGraph(tempDir, dcNodes, dcEdges, new CodeGraphOptions { MethodsIncluded = true });
            var filteredDc = analyzer.AnalyzeDeadCode(
                dcGraph, NodeKind.Type, profile: "app",
                filterPattern: "App.Feature.*",
                excludePatterns: ["App.Excluded.*"],
                acknowledged: [new DeadCodeAcknowledgement("App.Root.Entry", "test")]);
            Assert.DoesNotContain(filteredDc.Candidates, c => c.NodeId == "App.Feature.LiveTarget");
            Assert.Contains(filteredDc.Candidates, c => c.NodeId == "App.Feature.DeadTarget");

            var excludedDc = analyzer.AnalyzeDeadCode(dcGraph, NodeKind.Type, profile: "app", excludePatterns: ["App.Excluded.*"]);
            Assert.Equal(4, excludedDc.TotalEvaluated);
            Assert.Equal(0, excludedDc.EntryPointCount);

            var methodDc = analyzer.AnalyzeDeadCode(dcGraph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(methodDc.Candidates, c => c.NodeId.Contains("op_Inequality", StringComparison.Ordinal));

            // 4. CycleDetector isolates (global) per project and top-level Program
            var globalNodes = new List<CodeNode>
            {
                new CodeNode("ProjA::Program", "Program", "Program", NodeKind.Type, "ProjA") { Namespace = "(global)", TypeKind = TypeKind.Class },
                new CodeNode("ProjB::Program", "Program", "Program", NodeKind.Type, "ProjB") { Namespace = "(global)", TypeKind = TypeKind.Class },
                new CodeNode("ProjA.Web.Ctrl", "Ctrl", "ProjA.Web.Ctrl", NodeKind.Type, "ProjA") { Namespace = "ProjA.Web", TypeKind = TypeKind.Class }
            };
            var globalEdges = new List<DependencyEdge>
            {
                new("ProjA::Program", "ProjA.Web.Ctrl", DependencyKind.MethodCall),
                new("ProjA.Web.Ctrl", "ProjB::Program", DependencyKind.TypeReference)
            };
            var globalCycles = CycleDetector.FindCycles(new CodeGraph(tempDir, globalNodes, globalEdges), NodeKind.Namespace);
            Assert.Empty(globalCycles);

            // 5. FileChangeTracker watches .cshtml files
            var trackerType = typeof(FileChangeTracker).Assembly.GetType("ArchLens.Runtime.FileChangeTracker");
            Assert.NotNull(trackerType);
            var watchedField = trackerType!.GetField("WatchedExtensions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var watchedExts = Assert.IsAssignableFrom<IEnumerable<string>>(watchedField!.GetValue(null));
            Assert.Contains(".cshtml", watchedExts);

            // 6. MCP diff(resetBaseline: true) ignores disk baseline with methodsIncluded: true;
            //    MCP analyzers blocks degraded workspaces
            var cleanGraph = new CodeGraph(tempDir, smallGraph.Nodes, smallGraph.Edges, new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("roslyn", 1, 1, 0, Degraded: false, Approximate: false)
            });
            var diskBaseline = new ArchitectureSnapshot("disk-base", tempDir, DateTimeOffset.UtcNow,
                new CodeGraph(tempDir, smallGraph.Nodes, smallGraph.Edges, new CodeGraphOptions { MethodsIncluded = true }));
            BaselineStore.Save(Path.Combine(tempDir, ".archlens-baseline.json"), diskBaseline);

            using var cleanSessions = new WorkspaceSessionManager([new StubGraphExtractor(cleanGraph)]);
            var cleanTools = new ArchLensTools(cleanSessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);
            var resetRes = await cleanTools.DiffAgainstBaselineAsync(tempDir, resetBaseline: true);
            Assert.NotEqual(true, resetRes.IsError);
            var resetJson = ((ModelContextProtocol.Protocol.TextContentBlock)resetRes.Content[0]).Text;
            Assert.Contains("\"status\":\"baseline_set\"", resetJson, StringComparison.Ordinal);

            var followUpDiff = await cleanTools.DiffAgainstBaselineAsync(tempDir);
            Assert.NotEqual(true, followUpDiff.IsError);
            var followUpJson = ((ModelContextProtocol.Protocol.TextContentBlock)followUpDiff.Content[0]).Text;
            Assert.DoesNotContain("disk-base", followUpJson, StringComparison.Ordinal);
            Assert.DoesNotContain("includeMethods", followUpJson, StringComparison.OrdinalIgnoreCase);

            var degradedStatus = new GraphLoadStatus("roslyn", 2, 1, 1, Degraded: true, Approximate: false, Note: "failed");
            var degradedGraph = new CodeGraph(tempDir, smallGraph.Nodes, smallGraph.Edges, new CodeGraphOptions { LoadStatus = degradedStatus });
            using var degradedSessions = new WorkspaceSessionManager([new StubGraphExtractor(degradedGraph, "Roslyn")]);
            var degradedTools = new ArchLensTools(degradedSessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);
            var azRes = await degradedTools.GetAnalyzerDiagnosticsAsync(tempDir);
            Assert.True(azRes.IsError);
            var azJson = ((ModelContextProtocol.Protocol.TextContentBlock)azRes.Content[0]).Text;
            Assert.Contains("degraded_workspace", azJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AuditCycle2Fixes_RoslynCSharp14ExtensionPartialRecursionForeachDebuggerDisplayAndArtifactsOutput()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <UseArtifactsOutput>true</UseArtifactsOutput>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Imported.props", "<Project><PropertyGroup><DefineConstants>$(DefineConstants);EXTRA</DefineConstants></PropertyGroup></Project>");
            WriteFile(tempDir, "src/App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="..\..\Imported.props" />
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <LangVersion>14.0</LangVersion>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/App/Program.cs", """
                using System.Diagnostics;
                using App;

                var stack = new CustomStack();
                foreach (var item in stack) { System.Console.WriteLine(item); }
                var extLen = "hello".ExtenLen;
                System.Console.WriteLine("hello".ExtenCall() + extLen);
                var rec = new PartialRec();
                System.Console.WriteLine(rec.CountDown(3));
                var dbg = new DebuggedModel();
                System.Console.WriteLine(dbg);

                namespace App
                {
                    public sealed class ExtTarget { public static int Calc(int n) => n > 0 ? n : 0; }

                    public static class StringExt14
                    {
                        extension(string value)
                        {
                            public int ExtenLen => value.Length > 0 ? ExtTarget.Calc(value.Length) : 0;
                            public int ExtenCall() => value.Length > 1 ? ExtTarget.Calc(value.Length) : 0;
                        }
                    }

                    public interface IContract
                    {
                        void EmptySig();
                    }

                    public partial class PartialRec
                    {
                        public partial int CountDown(int n);
                        partial void BodylessPartial();
                    }

                    public partial class PartialRec
                    {
                        public partial int CountDown(int n) => n <= 0 ? 0 : CountDown(n - 1);
                    }

                    public sealed class CustomStack
                    {
                        public Enumerator GetEnumerator() => new();
                        public struct Enumerator
                        {
                            public int Current => 1;
                            public bool MoveNext() => false;
                        }
                    }

                    [DebuggerDisplay("{FormatDebug()}")]
                    public sealed class DebuggedModel
                    {
                        private string FormatDebug() => "dbg";
                    }

                    file sealed class LocalHelper { public static int One() => 1; }
                    public sealed class LocalUser { public int Use() => LocalHelper.One(); }
                }
                """);

            var buildProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(tempDir, "src", "App", "App.csproj")}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(tempDir, "src", "App", "App.csproj"), new ExtractionOptions(IncludeMethods: true));

            // 1. UseArtifactsOutput + backslash <Import> load cleanly (not degraded)
            Assert.False(snap.Graph.LoadStatus?.Degraded ?? false);

            // 2. C# 14 extension(...) body emits dependency edge to ExtTarget and non-zero complexity
            Assert.Contains(snap.Graph.Edges, e => e.FromId == "App.StringExt14" && e.ToId == "App.ExtTarget");
            var extNode = snap.Graph.FindNode("App.StringExt14");
            Assert.NotNull(extNode);
            Assert.True(extNode!.CyclomaticComplexity > 0);
            Assert.Contains(snap.Graph.Edges, e => e.ToId.Contains("get_ExtenLen", StringComparison.Ordinal));

            // 3. Bodyless interface method has CC = 0
            var contractNode = snap.Graph.FindNode("App.IContract");
            Assert.NotNull(contractNode);
            Assert.Equal(0, contractNode!.CyclomaticComplexity);

            // 4. Partial method direct recursion counted in CognitiveComplexity
            var countDown = snap.Graph.GetNodes(NodeKind.Method).FirstOrDefault(m => m.Id.Contains("PartialRec.CountDown", StringComparison.Ordinal));
            Assert.NotNull(countDown);
            Assert.True(countDown!.CognitiveComplexity >= 2);

            // 5. Duck-typed foreach GetEnumerator() and [DebuggerDisplay] method are not flagged dead
            var analyzer = new ArchitectureAnalyzerService();
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.NodeId.Contains("CustomStack.GetEnumerator", StringComparison.Ordinal));
            Assert.DoesNotContain(deadMethods.Candidates, c => c.NodeId.Contains("DebuggedModel.FormatDebug", StringComparison.Ordinal));

            // 6. Machine-independent file-local type ID matches IL extractor on the same artifacts/bin DLL
            var il = new MetadataCodeGraphExtractor();
            var ilSnap = await il.ExtractAsync(Path.Combine(tempDir, "src", "App", "App.csproj"), new ExtractionOptions(IncludeMethods: true));
            Assert.False(ilSnap.Graph.LoadStatus?.Degraded ?? false);
            var roslynLocal = snap.Graph.GetNodes(NodeKind.Type).Single(n => n.Name == "LocalHelper");
            var ilLocal = ilSnap.Graph.GetNodes(NodeKind.Type).Single(n => n.Name == "LocalHelper");
            Assert.Equal(roslynLocal.Id, ilLocal.Id);
            Assert.Contains(ilSnap.Graph.Edges, e => e.FromId == "App.LocalUser" && e.ToId == ilLocal.Id);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AuditCycle2Fixes_IlParityGenericAttrsUserPartialGeneratedCodeDelegatesGenericArityAndNestedTypes()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "IlEdge/IlEdge.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "IlEdge/Types.cs", """
                using System;
                using System.CodeDom.Compiler;

                namespace IlEdge;

                public sealed class AttrTarget { }
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class MarkerAttribute<T> : Attribute { }

                [Marker<AttrTarget>]
                public sealed class Decorated { }

                public delegate int CalcDelegate(int x);

                public sealed class OuterBox
                {
                    public sealed class InnerItem { }
                }

                public sealed class NestedConsumer
                {
                    public OuterBox.InnerItem Make() => new();
                }

                public sealed class GenericOverloads
                {
                    public int Build() => 1;
                    public int Build<TArgs>() => 2;
                    public int Run() => Build<string>();
                }

                public partial struct UserValueId
                {
                    public int CustomHelper() => 42;
                }
                """);
            WriteFile(tempDir, "IlEdge/Types.g.cs", """
                using System.CodeDom.Compiler;

                namespace IlEdge;

                [GeneratedCode("Vogen", "1.0")]
                public partial struct UserValueId
                {
                    public int Value { get; }
                }
                """);

            var buildProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(tempDir, "IlEdge", "IlEdge.csproj")}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            var il = new MetadataCodeGraphExtractor();
            var ilSnap = await il.ExtractAsync(Path.Combine(tempDir, "IlEdge", "IlEdge.csproj"), new ExtractionOptions(IncludeMethods: true));

            // 1. Generic attribute type argument edge
            Assert.Contains(ilSnap.Graph.Edges, e => e.FromId == "IlEdge.Decorated" && e.ToId == "IlEdge.MarkerAttribute<T>" && e.Kind == DependencyKind.Attribute);
            Assert.Contains(ilSnap.Graph.Edges, e => e.FromId == "IlEdge.Decorated" && e.ToId == "IlEdge.AttrTarget" && e.Kind == DependencyKind.GenericArgument);

            // 2. User partial type carrying [GeneratedCode] on its generated part is preserved
            Assert.NotNull(ilSnap.Graph.FindNode("IlEdge.UserValueId"));

            // 3. Delegate runtime-synthesized methods are excluded
            Assert.DoesNotContain(ilSnap.Graph.GetNodes(NodeKind.Method), m =>
                m.ContainingTypeId == "IlEdge.CalcDelegate" && (m.Name == "BeginInvoke" || m.Name == "EndInvoke" || m.Name == ".ctor"));

            // 4. Nested type reference emits TypeReference edge to enclosing outer type
            Assert.Contains(ilSnap.Graph.Edges, e => e.FromId == "IlEdge.NestedConsumer" && e.ToId == "IlEdge.OuterBox" && e.Kind == DependencyKind.TypeReference);

            // 5. Generic method overload arity disambiguates Build<TArgs>() from Build()
            var runMethod = ilSnap.Graph.GetNodes(NodeKind.Method).Single(m => m.Id.Contains("GenericOverloads.Run", StringComparison.Ordinal));
            var genericBuild = ilSnap.Graph.GetNodes(NodeKind.Method).Single(m => m.Id.Contains("GenericOverloads.Build<", StringComparison.Ordinal));
            var nonGenericBuild = ilSnap.Graph.GetNodes(NodeKind.Method).Single(m => m.Id.EndsWith("GenericOverloads.Build()", StringComparison.Ordinal));
            Assert.Contains(ilSnap.Graph.Edges, e => e.FromId == runMethod.Id && e.ToId == genericBuild.Id);
            Assert.DoesNotContain(ilSnap.Graph.Edges, e => e.FromId == runMethod.Id && e.ToId == nonGenericBuild.Id);

            // 6. MCP inspect_symbol returns null (not 0) for IL cognitive complexity
            var analyzer = new ArchitectureAnalyzerService();
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(ilSnap.Graph)]);
            var tools = new ArchLensTools(sessions, analyzer, new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);
            var inspectRes = await tools.InspectSymbolAsync(Path.Combine(tempDir, "IlEdge", "IlEdge.csproj"), "IlEdge.GenericOverloads");
            Assert.NotEqual(true, inspectRes.IsError);
            var inspectJson = ((ModelContextProtocol.Protocol.TextContentBlock)inspectRes.Content[0]).Text;
            Assert.DoesNotContain("\"totalCognitiveComplexity\":0", inspectJson, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AuditCycle3Fixes_SecurityGlobReDoSSqliteLimitBaselineContainmentCyclesPresetsAndDeadCode()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. GlobMatcher linear-time matching (no ReDoS)
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var matched = GlobMatcher.IsMatch("N." + new string('A', 40), "N.*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b");
            sw.Stop();
            Assert.False(matched);
            Assert.True(sw.ElapsedMilliseconds < 1000, $"GlobMatcher took {sw.ElapsedMilliseconds}ms");
            Assert.True(GlobMatcher.IsMatch("MyApp.Domain.Order", "myapp.*.order"));

            // 2. SQLite read-only sandbox blocks zeroblob/randomblob and enforces SQLITE_LIMIT_LENGTH
            var sqlEngine = new GraphSqlQueryEngine();
            var emptyGraph = new CodeGraph(tempDir, [], []);
            Assert.ThrowsAny<Exception>(() => sqlEngine.Execute(emptyGraph, "SELECT length(zeroblob(200000000))"));
            Assert.ThrowsAny<Exception>(() => sqlEngine.Execute(emptyGraph, "SELECT length(randomblob(200000000))"));
            Assert.ThrowsAny<Exception>(() => sqlEngine.Execute(emptyGraph, "SELECT printf('%.*c', 5000000, 'a')"));

            // 3. BaselineStore rejects 0-byte non-.json overwrite; MCP diff rejects external baselineFile
            var emptyEnv = Path.Combine(tempDir, "secret.env");
            File.WriteAllBytes(emptyEnv, []);
            var snap = new ArchitectureSnapshot("s1", tempDir, DateTimeOffset.UtcNow,
                new CodeGraph(tempDir, [new CodeNode("A.T", "T", "A.T", NodeKind.Type, "A") { Namespace = "A", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
                {
                    LoadStatus = new GraphLoadStatus("roslyn", 1, 1, 0, false, false)
                }));
            Assert.Throws<InvalidOperationException>(() => BaselineStore.Save(emptyEnv, snap));

            var analyzer = new ArchitectureAnalyzerService();
            using var sessions = new WorkspaceSessionManager([new StubGraphExtractor(snap.Graph, "Roslyn")]);
            var tools = new ArchLensTools(sessions, analyzer, sqlEngine, [new YamlRuleSetProvider()]);
            var outsidePath = Path.Combine(Path.GetTempPath(), $"archlens-escape-{Guid.NewGuid():N}.json");
            var escRes = await tools.DiffAgainstBaselineAsync(tempDir, saveBaseline: true, baselineFile: outsidePath);
            Assert.True(escRes.IsError);
            Assert.False(File.Exists(outsidePath));

            // 4. NoCyclesRule(crossProjectOnly: true) suppresses intra-project (global) cycle even when ProjB has (global)
            var gcNodes = new List<CodeNode>
            {
                new CodeNode("GlobalA", "GlobalA", "GlobalA", NodeKind.Type, "ProjA") { Namespace = "(global)", TypeKind = TypeKind.Class },
                new CodeNode("ProjA.Sub.S", "S", "ProjA.Sub.S", NodeKind.Type, "ProjA") { Namespace = "ProjA.Sub", TypeKind = TypeKind.Class },
                new CodeNode("GlobalB", "GlobalB", "GlobalB", NodeKind.Type, "ProjB") { Namespace = "(global)", TypeKind = TypeKind.Class }
            };
            var gcEdges = new List<DependencyEdge>
            {
                new("GlobalA", "ProjA.Sub.S", DependencyKind.MethodCall),
                new("ProjA.Sub.S", "GlobalA", DependencyKind.MethodCall)
            };
            var gcRule = new NoCyclesRule("C1", "No cross-project cycles", "desc", RuleSeverity.Error, NodeKind.Namespace, crossProjectOnly: true);
            var gcReport = analyzer.CheckRules(new CodeGraph(tempDir, gcNodes, gcEdges), [gcRule]);
            Assert.Empty(gcReport.Violations);

            // 5. HTML report DSM and diagram exports exclude suppressed parent-child namespace cycles from red highlights
            var pcNodes = new List<CodeNode>
            {
                new CodeNode("Acme.Core.A", "A", "Acme.Core.A", NodeKind.Type, "Acme") { Namespace = "Acme.Core", TypeKind = TypeKind.Class },
                new CodeNode("Acme.Core.Events.E", "E", "Acme.Core.Events.E", NodeKind.Type, "Acme") { Namespace = "Acme.Core.Events", TypeKind = TypeKind.Class }
            };
            var pcEdges = new List<DependencyEdge>
            {
                new("Acme.Core.A", "Acme.Core.Events.E", DependencyKind.MethodCall),
                new("Acme.Core.Events.E", "Acme.Core.A", DependencyKind.MethodCall)
            };
            var pcGraph = new CodeGraph(tempDir, pcNodes, pcEdges);
            var dot = GraphVisualizer.Export(pcGraph, "dot", NodeKind.Namespace);
            Assert.DoesNotContain("#dc2626", dot, StringComparison.OrdinalIgnoreCase);
            var html = HtmlReportGenerator.Generate(new ArchitectureSnapshot("pc", tempDir, DateTimeOffset.UtcNow, pcGraph));
            Assert.DoesNotContain("(CYCLE)", html, StringComparison.Ordinal);

            // 6. Built-in preset emits advisory note when all boundary rules match 0 types
            var presetRules = ArchitecturePresets.CreateRules("clean-architecture");
            var presetReport = analyzer.CheckRules(pcGraph, presetRules);
            Assert.NotNull(presetReport.Note);
            Assert.Contains("Advisory", presetReport.Note!, StringComparison.OrdinalIgnoreCase);

            // 7. DeadCodeAnalyzer: generic interface contract propagation + .cctor entry point + IL type-scope note
            var dcNodes = new List<CodeNode>
            {
                new CodeNode("App.IProc<T>", "IProc", "App.IProc<T>", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Interface, Accessibility = AccessibilityKind.Public },
                new CodeNode("App.IProc<T>.Measure(T)", "Measure", "App.IProc<T>.Measure(T)", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Public,
                    ContainingTypeId = "App.IProc<T>"
                },
                new CodeNode("App.Impl", "Impl", "App.Impl", NodeKind.Type, "App") { Namespace = "App", TypeKind = TypeKind.Class, Accessibility = AccessibilityKind.Public },
                new CodeNode("App.Impl.Measure(int)", "Measure", "App.Impl.Measure(int)", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Public,
                    Metadata = new Dictionary<string, string> { ["implementsInterface"] = "true" },
                    ContainingTypeId = "App.Impl"
                },
                new CodeNode("App.Impl.cctor()", ".cctor", "App.Impl.cctor()", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Private,
                    IsStatic = true,
                    ContainingTypeId = "App.Impl"
                },
                new CodeNode("App.Program", "Program", "App.Program", NodeKind.Type, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class,
                    Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" }
                },
                new CodeNode("App.Program.Main()", "Main", "App.Program.Main()", NodeKind.Method, "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Unknown,
                    Accessibility = AccessibilityKind.Private,
                    IsStatic = true,
                    Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" },
                    ContainingTypeId = "App.Program"
                }
            };
            var dcEdges = new List<DependencyEdge>
            {
                new("App.Impl", "App.IProc<T>", DependencyKind.Implements),
                new("App.Program", "App.Impl", DependencyKind.MethodCall),
                new("App.Program.Main()", "App.Impl.Measure(int)", DependencyKind.MethodCall)
            };
            var ilDcGraph = new CodeGraph(tempDir, dcNodes, dcEdges, new CodeGraphOptions
            {
                LoadStatus = new GraphLoadStatus("il", 1, 1, 0, false, true),
                MethodsIncluded = true
            });
            var dcMethodReport = analyzer.AnalyzeDeadCode(ilDcGraph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(dcMethodReport.Candidates, c => c.NodeId == "App.IProc<T>.Measure(T)");
            Assert.DoesNotContain(dcMethodReport.Candidates, c => c.NodeId == "App.Impl.cctor()");
            var dcTypeReport = analyzer.AnalyzeDeadCode(ilDcGraph, NodeKind.Type, profile: "app");
            Assert.NotNull(dcTypeReport.Note);
            Assert.Contains("IL backend", dcTypeReport.Note!, StringComparison.OrdinalIgnoreCase);

            // 8. FormatHotspots includes colliding nodeId
            var colGraph = new CodeGraph(tempDir, [
                new CodeNode("ProjA::Shared.Foo", "Foo", "Shared.Foo", NodeKind.Type, "ProjA") { Namespace = "Shared", TypeKind = TypeKind.Class, CyclomaticComplexity = 5 },
                new CodeNode("ProjB::Shared.Foo", "Foo", "Shared.Foo", NodeKind.Type, "ProjB") { Namespace = "Shared", TypeKind = TypeKind.Class, CyclomaticComplexity = 5 }
            ], []);
            var hsReport = analyzer.GetHotspots(colGraph, "complexity", null, NodeKind.Type, 10);
            var hsJson = System.Text.Json.JsonSerializer.Serialize(McpResponseFormatter.FormatHotspots(colGraph, hsReport, 0, 10, null, false));
            Assert.Contains("ProjA::Shared.Foo", hsJson, StringComparison.Ordinal);
            Assert.Contains("ProjB::Shared.Foo", hsJson, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AuditCycle3Fixes_RoslynCSharp14DiPrimaryCtorExtensionIdsTreatWarningsAsErrorsAndConditionalRefs()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Net8Only/Net8Only.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Net8Only/Legacy.cs", "namespace Net8Only; public sealed class Legacy { }");

            WriteFile(tempDir, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFrameworks>net8.0;net10.0</TargetFrameworks>
                    <LangVersion>14.0</LangVersion>
                    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                    <GenerateDocumentationFile>true</GenerateDocumentationFile>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup Condition="'$(TargetFramework)' == 'net8.0'">
                    <ProjectReference Include="../Net8Only/Net8Only.csproj" />
                    <PackageReference Include="Fake.Net8Only.Polyfill" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "App/Program.cs", """
                using System;
                using Demo;

                IServiceCollection services = null!;
                services.AddScoped<IScopedDep, ScopedDep>();
                services.AddCaptiveViaExtension();
                Type dynamicType = typeof(ScopedDep);
                services.AddTransient(dynamicType, _ => new ScopedDep());
                services.AddSingleton(dynamicType, _ => new ScopedDep());

                var pb = new PrimaryBranching("a", null, 1);
                Console.WriteLine(pb.Score);

                namespace Demo
                {
                    public interface IServiceCollection { }
                    public static class DiExtensions
                    {
                        public static IServiceCollection AddScoped<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton<T1, T2>(this IServiceCollection s) => s;
                        public static IServiceCollection AddSingleton(this IServiceCollection s, Type t, Func<object, object> f) => s;
                        public static IServiceCollection AddTransient(this IServiceCollection s, Type t, Func<object, object> f) => s;
                    }

                    public interface IScopedDep { }
                    public sealed class ScopedDep : IScopedDep { }
                    public interface IFoo { }
                    public sealed class CaptiveFoo(IScopedDep dep) : IFoo { public IScopedDep Dep => dep; }

                    public static class DiExt14
                    {
                        extension(IServiceCollection services)
                        {
                            public IServiceCollection AddCaptiveViaExtension()
                            {
                                services.AddSingleton<IFoo, CaptiveFoo>();
                                return services;
                            }
                        }

                        extension(string s)
                        {
                            public int Convert() => s.Length;
                            public T Convert<T>() where T : new() => new();
                        }

                        extension(ref int counter)
                        {
                            public void Bump(int delta) { if (delta > 0) counter += delta; }
                        }
                    }

                    public class PrimaryBase(string seed) { public string Seed { get; } = seed; }
                    public sealed class PrimaryBranching(string? a, string? b, int mode)
                        : PrimaryBase(a ?? b ?? (mode > 0 ? "pos" : "neg"))
                    {
                        private readonly int _score = (a is not null && b is not null) ? 10 : (mode == 1 || mode == 2 ? 5 : 0);
                        public int Score => _score;
                    }
                }
                """);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await roslyn.ExtractAsync(Path.Combine(tempDir, "App", "App.csproj"),
                new ExtractionOptions(IncludeMethods: true, TargetFramework: "net10.0"));

            // 1. TreatWarningsAsErrors + missing XML docs (CS1591) does NOT degrade clean workspace
            Assert.False(snap.Graph.LoadStatus?.Degraded ?? false);

            // 2. Conditional net8.0 ProjectReference and PackageReference excluded under net10.0
            var appProj = snap.Graph.Projects.Single(p => p.Name == "App");
            Assert.DoesNotContain("Net8Only", appProj.ProjectReferences);
            Assert.DoesNotContain("Fake.Net8Only.Polyfill", appProj.PackageReferences);

            // 3. C# 14 extension(IServiceCollection) detects captive dep + clean registeredBy + no System.Type
            var analyzer = new ArchitectureAnalyzerService();
            var di = analyzer.AnalyzeDi(snap.Graph);
            Assert.Contains(di.CaptiveDependencies, c => c.ConsumerTypeId == "Demo.CaptiveFoo" && c.DependencyTypeId == "Demo.IScopedDep");
            Assert.Contains(di.Registrations, r => r.ServiceTypeId == "Demo.IFoo" && r.RegisteredByTypeId == "Demo.DiExt14");
            Assert.DoesNotContain(di.Registrations, r => r.ServiceTypeId == "System.Type");

            // 4. C# 14 extension generic overload & ref receiver preserved in method IDs
            var methods = snap.Graph.GetNodes(NodeKind.Method).Select(m => m.Id).ToList();
            Assert.Contains(methods, id => id.Contains("DiExt14.Convert(string)", StringComparison.Ordinal));
            Assert.Contains(methods, id => id.Contains("DiExt14.Convert<T>(string)", StringComparison.Ordinal));
            Assert.Contains(methods, id => id.Contains("DiExt14.Bump(ref int, int)", StringComparison.Ordinal));

            // 5. Primary constructor complexity included in type-level CC and CognitiveComplexity
            var pbType = snap.Graph.FindNode("Demo.PrimaryBranching");
            Assert.NotNull(pbType);
            Assert.True(pbType!.CyclomaticComplexity >= 7, $"Expected PrimaryBranching CC >= 7, got {pbType.CyclomaticComplexity}");
            Assert.True(pbType.CognitiveComplexity >= 5, $"Expected PrimaryBranching Cognitive >= 5, got {pbType.CognitiveComplexity}");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task AuditCycle3Fixes_IlParityBodylessCcConstraintsNestedGenericCtorPolyfillsCovariantOverrideAndAccessorCalls()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "IlParity/IlParity.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "IlParity/Code.cs", """
                using System;
                using IlParity;

                var h = new PropHolder();
                Console.WriteLine(h.Computed);
                Console.WriteLine(new DogFactory().Create());
                Console.WriteLine(new SpanCalc().Use());

                namespace System.Diagnostics.CodeAnalysis
                {
                    internal sealed class NotNullWhenPolyfillAttribute : Attribute { }
                }

                namespace IlParity
                {
                    public interface IPureContract
                    {
                        void Alpha();
                        int Beta(string s);
                    }

                    public interface IMarker { }
                    public interface IRepo<T> where T : class, IMarker { T? Get(); }

                    public sealed class Outer<T>
                    {
                        public sealed class Inner<U>
                        {
                            public Inner() { }
                        }
                    }

                    public class Animal { }
                    public sealed class Dog : Animal { }
                    public abstract class AnimalFactory { public abstract Animal Create(); }
                    public sealed class DogFactory : AnimalFactory { public override Dog Create() => new(); }

                    public sealed class PropHolder
                    {
                        public int Computed => ComputeSecret();
                        private static int ComputeSecret() => 7;
                    }

                    public sealed class SpanCalc
                    {
                        private int _bias = 1;
                        public int Use() => SumSpan([1, 2]);
                        private int SumSpan(params ReadOnlySpan<int> items) => items.Length + _bias;
                        private int SumSpan(int[] items) => items.Length;
                    }
                }
                """);

            var buildProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(tempDir, "IlParity", "IlParity.csproj")}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            var il = new MetadataCodeGraphExtractor();
            var snap = await il.ExtractAsync(Path.Combine(tempDir, "IlParity", "IlParity.csproj"),
                new ExtractionOptions(IncludeMethods: true));

            // 1. Bodyless interface methods have CC = 0
            var pure = snap.Graph.FindNode("IlParity.IPureContract");
            Assert.NotNull(pure);
            Assert.Equal(0, pure!.CyclomaticComplexity);

            // 2. Generic type constraint emits TypeReference edge
            Assert.Contains(snap.Graph.Edges, e => e.FromId == "IlParity.IRepo<T>" && e.ToId == "IlParity.IMarker");

            // 3. Nested generic constructor ID uses Inner(), not Outer()
            Assert.Contains(snap.Graph.GetNodes(NodeKind.Method), m => m.Id == "IlParity.Outer<T>.Inner<U>.Inner()");
            Assert.DoesNotContain(snap.Graph.GetNodes(NodeKind.Method), m => m.Id == "IlParity.Outer<T>.Inner<U>.Outer()");

            // 4. Internal System.Diagnostics.CodeAnalysis.* polyfill filtered in IL
            Assert.Null(snap.Graph.FindNode("System.Diagnostics.CodeAnalysis.NotNullWhenPolyfillAttribute"));

            // 5. Property getter call marks ComputeSecret live; covariant DogFactory.Create emits Inherits to AnimalFactory.Create
            var analyzer = new ArchitectureAnalyzerService();
            var deadMethods = analyzer.AnalyzeDeadCode(snap.Graph, NodeKind.Method, profile: "app");
            Assert.DoesNotContain(deadMethods.Candidates, c => c.NodeId.Contains("ComputeSecret", StringComparison.Ordinal));
            Assert.Contains(snap.Graph.Edges, e =>
                e.FromId.Contains("DogFactory.Create", StringComparison.Ordinal) &&
                e.ToId.Contains("AnimalFactory.Create", StringComparison.Ordinal) &&
                e.Kind == DependencyKind.Inherits);

            // 6. LCOM4 disambiguates SumSpan(ReadOnlySpan<int>) from uncalled SumSpan(int[]) -> LCOM4 == 2
            var spanCalc = snap.Graph.FindNode("IlParity.SpanCalc");
            Assert.NotNull(spanCalc);
            Assert.Equal(2, spanCalc!.Lcom4);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle15Fixes_SqlBudget_McpSymlinkAndRelativeBaseline_DeadCodeYamlAndAutoProfile_CsprojImportsAndConditions()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. SQLite cumulative result payload byte budget & column cap
            var sqlEngine = new GraphSqlQueryEngine();
            var emptyGraph = new CodeGraph(tempDir, [], []);
            var budgetEx = Assert.Throws<InvalidOperationException>(() =>
                sqlEngine.Execute(
                    emptyGraph,
                    "SELECT printf('%500000c', 'a'), printf('%500000c', 'b'), printf('%500000c', 'c'), printf('%500000c', 'd'), printf('%500000c', 'e') " +
                    "FROM (SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3)"));
            Assert.Contains("maximum allowed payload size", budgetEx.Message, StringComparison.OrdinalIgnoreCase);

            var tooManyColsSql = "SELECT " + string.Join(", ", Enumerable.Range(1, 70).Select(i => $"{i} AS c{i}"));
            Assert.Throws<ArgumentException>(() => sqlEngine.Execute(emptyGraph, tooManyColsSql));

            // 2. MCP diff symlink escape prevention, symmetric relative baselineFile, non-.json rejection, and eager dead_code rulesPath validation
            var workspaceDir = Path.Combine(tempDir, "ws");
            var outsideDir = Path.Combine(tempDir, "outside");
            Directory.CreateDirectory(workspaceDir);
            Directory.CreateDirectory(outsideDir);
            File.WriteAllText(Path.Combine(workspaceDir, "not-json.txt"), "root:x:0:0");

            var stubGraph = new CodeGraph(workspaceDir, [new CodeNode("Ws.Svc", "Svc", "Ws.Svc", NodeKind.Type, "Ws") { Namespace = "Ws", TypeKind = TypeKind.Class }], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("Ws", "Ws.csproj", "net10.0", [], [], 1, 1)]
            });
            var sessions = new WorkspaceSessionManager([new StubGraphExtractor(stubGraph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Eager non-YAML rejection on dead_code(rulesPath) before loading workspace
            var badDeadCode = await tools.AnalyzeDeadCodeAsync(Path.Combine(tempDir, "does-not-exist"), rulesPath: Path.Combine(workspaceDir, "not-json.txt"));
            Assert.True(badDeadCode.IsError);

            // Non-.json baseline read rejected cleanly without parsing
            var nonJsonRead = await tools.DiffAgainstBaselineAsync(workspaceDir, baselineFile: "not-json.txt");
            Assert.True(nonJsonRead.IsError);

            // Symmetric save + relative read
            var saved = await tools.DiffAgainstBaselineAsync(workspaceDir, baselineFile: "sub/base.json", saveBaseline: true);
            Assert.NotEqual(true, saved.IsError);
            Assert.True(File.Exists(Path.Combine(workspaceDir, "sub", "base.json")));
            var relRead = await tools.DiffAgainstBaselineAsync(workspaceDir, baselineFile: "sub/base.json");
            Assert.NotEqual(true, relRead.IsError);

            // Symlink directory & dangling file symlink escape blocked on saveBaseline
            try
            {
                var dirLink = Path.Combine(workspaceDir, "outlink");
                Directory.CreateSymbolicLink(dirLink, outsideDir);
                var dirEscape = await tools.DiffAgainstBaselineAsync(workspaceDir, baselineFile: "outlink/escaped.json", saveBaseline: true);
                Assert.True(dirEscape.IsError);
                Assert.False(File.Exists(Path.Combine(outsideDir, "escaped.json")));

                var fileLink = Path.Combine(workspaceDir, "dangling.json");
                File.CreateSymbolicLink(fileLink, Path.Combine(outsideDir, "dangling-target.json"));
                var fileEscape = await tools.DiffAgainstBaselineAsync(workspaceDir, baselineFile: "dangling.json", saveBaseline: true);
                Assert.True(fileEscape.IsError);
                Assert.False(File.Exists(Path.Combine(outsideDir, "dangling-target.json")));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException && ex.HResult == unchecked((int)0x80070522)))
            {
                // Skip symlink creation assertions on environments without symlink privileges
            }

            // 3. DeadCodeAnalyzer --profile auto classifies Benchmarks and tools/* executables as auxiliary
            var analyzer = new ArchitectureAnalyzerService();
            var libNode = new CodeNode("project:MyLib", "MyLib", "MyLib", NodeKind.Project, "MyLib")
            {
                Location = new SourceLocation("src/MyLib/MyLib.csproj", 1, 1),
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
            };
            var benchNode = new CodeNode("project:Benchmarks", "Benchmarks", "Benchmarks", NodeKind.Project, "Benchmarks")
            {
                Location = new SourceLocation("src/Benchmarks/Benchmarks.csproj", 1, 1),
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }
            };
            var toolNode = new CodeNode("project:MyTool", "MyTool", "MyTool", NodeKind.Project, "MyTool")
            {
                Location = new SourceLocation("tools/MyTool/MyTool.csproj", 1, 1),
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }
            };
            var pubApi = new CodeNode("MyLib.PublicApi", "PublicApi", "MyLib.PublicApi", NodeKind.Type, "MyLib")
            {
                Namespace = "MyLib",
                TypeKind = TypeKind.Class,
                Accessibility = AccessibilityKind.Public,
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
            };
            var autoGraph = new CodeGraph(tempDir, [libNode, benchNode, toolNode, pubApi], []);
            var autoReport = analyzer.AnalyzeDeadCode(autoGraph, NodeKind.Type, profile: "auto");
            Assert.Equal("lib", autoReport.Profile);
            Assert.DoesNotContain(autoReport.Candidates, c => c.NodeId == "MyLib.PublicApi");

            // 4. YAML rule-level no_dead_code excludes and acknowledgements merged by LoadDeadCode*
            var yamlPath = Path.Combine(tempDir, "deadcode-rules.yaml");
            File.WriteAllText(yamlPath, """
                version: 1
                rules:
                  - id: DC-TYPE
                    type: no_dead_code
                    scope: type
                    exclude:
                      - "MyLib.Generated.*"
                    acknowledge:
                      - symbol: "MyLib.ReflectionOnly"
                        reason: "Activated via DI"
                  - id: DC-METHOD
                    type: no_dead_code
                    scope: method
                    exclude:
                      - "MyLib.MethodOnly.*"
                """);
            var yamlProvider = new YamlRuleSetProvider();
            var typeExcludes = yamlProvider.LoadDeadCodeExcludes(yamlPath, NodeKind.Type);
            Assert.Contains("MyLib.Generated.*", typeExcludes);
            Assert.DoesNotContain("MyLib.MethodOnly.*", typeExcludes);
            var typeAcks = yamlProvider.LoadDeadCodeAcknowledgements(yamlPath, NodeKind.Type);
            Assert.Contains(typeAcks, a => a.Symbol == "MyLib.ReflectionOnly");

            // 5. CsprojMetadataReader follows explicit <Import> and evaluates parenthesized Or, Condition="false", and TargetFrameworkIdentifier
            WriteFile(tempDir, "ImportsProj/Shared.props", """
                <Project>
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>CustomImportedAsm</AssemblyName>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="PkgAlways" Version="1.0.0" Condition="'$(TargetFramework)' == 'net10.0'" />
                    <PackageReference Include="PkgDisabled" Version="1.0.0" Condition="false" />
                    <PackageReference Include="PkgLiteralFalse" Version="1.0.0" Condition="'true' == 'false'" />
                    <PackageReference Include="PkgParenOr" Version="1.0.0" Condition="('$(TargetFramework)' == 'net8.0' Or '$(TargetFramework)' == 'net10.0') And '$(TargetFramework)' != 'net9.0'" />
                    <PackageReference Include="PkgNetFxOnly" Version="1.0.0" Condition="$(TargetFrameworkIdentifier) == '.NETFramework'" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "ImportsProj/ImportsProj.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <Import Project="Shared.props" />
                </Project>
                """);
            WriteFile(tempDir, "ImportsProj/Thing.cs", "namespace ImportsProj { public sealed class Thing { } }");
            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var importedSnap = await roslyn.ExtractAsync(Path.Combine(tempDir, "ImportsProj", "ImportsProj.csproj"));
            var importedProj = Assert.Single(importedSnap.Graph.Projects);
            Assert.Equal("net10.0", importedProj.TargetFramework);
            Assert.Contains("PkgAlways", importedProj.PackageReferences);
            Assert.Contains("PkgParenOr", importedProj.PackageReferences);
            Assert.DoesNotContain("PkgDisabled", importedProj.PackageReferences);
            Assert.DoesNotContain("PkgLiteralFalse", importedProj.PackageReferences);
            Assert.DoesNotContain("PkgNetFxOnly", importedProj.PackageReferences);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle15Fixes_WarmIncremental_PreservesCustomAssemblyNameCollisionEdges_AndCaseOnlyFileRename()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "WarmC4.slnx", """
                <Solution>
                  <Project Path="LibA/LibA.csproj" />
                  <Project Path="AppB/AppB.csproj" />
                </Solution>
                """);
            WriteFile(tempDir, "LibA/LibA.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>CustomLibA</AssemblyName>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "LibA/Widget.cs", """
                namespace Shared
                {
                    public sealed class Widget { public int Ping() => 1; }
                }
                """);
            WriteFile(tempDir, "AppB/AppB.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../LibA/LibA.csproj" Aliases="liba" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "AppB/Widget.cs", """
                namespace Shared
                {
                    public sealed class Widget { }
                }
                """);
            WriteFile(tempDir, "AppB/Item.cs", """
                extern alias liba;
                namespace AppB
                {
                    public sealed class Consumer
                    {
                        public int Run() => new liba::Shared.Widget().Ping();
                    }
                    public sealed class Program { public static void Main() => new Consumer().Run(); }
                }
                """);

            var slnxPath = Path.Combine(tempDir, "WarmC4.slnx");
            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: true);
            var initial = await extractor.ExtractAsync(slnxPath);
            Assert.Contains(initial.Graph.Edges, e => e.FromId == "AppB.Consumer" && e.ToId == "LibA::Shared.Widget");

            // 1. Warm incremental edit in AppB must preserve edge to LibA::Shared.Widget despite custom <AssemblyName>CustomLibA</AssemblyName>
            var itemPath = Path.Combine(tempDir, "AppB", "Item.cs");
            File.WriteAllText(itemPath, """
                extern alias liba;
                namespace AppB
                {
                    public sealed class Consumer
                    {
                        public int Run() => new liba::Shared.Widget().Ping() + 1;
                    }
                    public sealed class Program { public static void Main() => new Consumer().Run(); }
                }
                """);
            var edited = await extractor.ExtractIncrementalAsync(slnxPath, initial, new HashSet<string> { itemPath });
            Assert.Contains(edited.Graph.Edges, e => e.FromId == "AppB.Consumer" && e.ToId == "LibA::Shared.Widget");

            // 2. Case-only file rename on case-sensitive Linux filesystem must not drop types
            if (OperatingSystem.IsLinux())
            {
                var lowerItemPath = Path.Combine(tempDir, "AppB", "item.cs");
                File.Move(itemPath, lowerItemPath);
                var renamed = await extractor.ExtractIncrementalAsync(slnxPath, edited, new HashSet<string> { itemPath, lowerItemPath });
                Assert.NotNull(renamed.Graph.FindNode("AppB.Consumer"));
                Assert.Contains(renamed.Graph.Edges, e => e.FromId == "AppB.Consumer" && e.ToId == "LibA::Shared.Widget");
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle15Fixes_IlParity_LocalFunctions_AsyncIterator_StatelessSubclass_ArtifactsSingleTfmAndImports()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <UseArtifactsOutput>true</UseArtifactsOutput>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "IlC4.slnx", """
                <Solution>
                  <Project Path="App/App.csproj" />
                  <Project Path="Imported/Imported.V1.csproj" />
                </Solution>
                """);
            WriteFile(tempDir, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "App/Program.cs", """
                using App;

                var total = ComputeLocal(args.Length);
                Console.WriteLine(total);

                static int ComputeLocal(int n)
                {
                    var sum = 0;
                    for (var i = 0; i < n; i++)
                    {
                        if (i % 2 == 0) sum += i;
                        else if (i % 3 == 0) sum += 1;
                    }
                    return sum;
                }

                namespace App
                {
                    public sealed class StreamProducer
                    {
                        public async IAsyncEnumerable<int> ProduceAsync(int count)
                        {
                            for (var i = 0; i < count; i++)
                            {
                                await Task.Yield();
                                if (i % 2 == 0) yield return i;
                            }
                        }
                    }

                    public abstract class ReaderBase
                    {
                        public abstract int ReadA();
                        public abstract int ReadB();
                        public abstract int ReadC();
                        public abstract int ReadD();
                    }

                    public sealed class DisposedReader : ReaderBase
                    {
                        public override int ReadA() => throw new ObjectDisposedException(nameof(DisposedReader));
                        public override int ReadB() => throw new ObjectDisposedException(nameof(DisposedReader));
                        public override int ReadC() => throw new ObjectDisposedException(nameof(DisposedReader));
                        public override int ReadD() => throw new ObjectDisposedException(nameof(DisposedReader));
                    }
                }
                """);
            WriteFile(tempDir, "Imported/Shared.props", """
                <Project>
                  <PropertyGroup>
                    <AssemblyName>ImportedAsm</AssemblyName>
                    <ArtifactsProjectName>ImportedAsm</ArtifactsProjectName>
                    <TargetFramework>netstandard2.0</TargetFramework>
                    <ArtifactsPivots>$(Configuration.ToLowerInvariant())_v$(Flavor)</ArtifactsPivots>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Imported/Imported.V1.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <Flavor>1</Flavor>
                  </PropertyGroup>
                  <Import Project="Shared.props" />
                </Project>
                """);
            WriteFile(tempDir, "Imported/Marker.cs", "namespace Imported { public sealed class Marker { } }");

            var slnxPath = Path.Combine(tempDir, "IlC4.slnx");
            var buildProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{slnxPath}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            var il = new MetadataCodeGraphExtractor();
            var snap = await il.ExtractAsync(slnxPath, new ExtractionOptions(IncludeMethods: true, TargetFramework: "net10.0"));

            // 1. Both UseArtifactsOutput single-TFM project AND <Import>-configured ArtifactsProjectName/ArtifactsPivots project loaded cleanly
            Assert.False(snap.Graph.LoadStatus?.Degraded ?? false);
            Assert.Equal(2, snap.Graph.Projects.Count);
            Assert.NotNull(snap.Graph.FindNode("Imported.Marker"));

            // 2. Local function branches folded into top-level Program CC (>= 4, not collapsed to 1)
            var programNode = snap.Graph.GetNodes(NodeKind.Type).First(n => n.Name == "Program");
            Assert.True(programNode.CyclomaticComplexity >= 4, $"Expected local function CC folded into Program, got {programNode.CyclomaticComplexity}");

            // 3. Async IAsyncEnumerable<T> CC not inflated by compiler plumbing (should be <= 6, not 30-50)
            var produceMethod = snap.Graph.GetNodes(NodeKind.Method).First(m => m.Name == "ProduceAsync");
            Assert.InRange(produceMethod.CyclomaticComplexity, 3, 6);

            // 4. Stateless subclass inheriting ReaderBase gets LCOM4 == 1 (not 4)
            var disposedReader = snap.Graph.FindNode("App.DisposedReader");
            Assert.NotNull(disposedReader);
            Assert.Equal(1, disposedReader!.Lcom4);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cycle16Fixes_McpDefaultBaselineSymlink_CanonicalJson_RelativeRulesPath_DirBuildProps_ExternalImportCache_IlGeneratedRefs()
    {
        var tempDir = CreateTempDir();
        try
        {
            // 1. MCP default .archlens-baseline.json symlink escape, canonical .json symlink bypass, and workspace-relative rulesPath
            var wsDir = Path.Combine(tempDir, "ws");
            var outsideDir = Path.Combine(tempDir, "outside");
            Directory.CreateDirectory(wsDir);
            Directory.CreateDirectory(outsideDir);
            var outsideBaseline = Path.Combine(outsideDir, "other.json");
            File.WriteAllText(outsideBaseline, "{\"sentinel\":\"keep\"}");
            File.WriteAllText(Path.Combine(wsDir, "local-rules.yaml"), """
                version: 1
                exclude:
                  - "Ws.Excluded*"
                rules: []
                """);

            var stubGraph = new CodeGraph(wsDir, [
                    new CodeNode("Ws.ExcludedType", "ExcludedType", "Ws.ExcludedType", NodeKind.Type, "Ws") { Namespace = "Ws", TypeKind = TypeKind.Class },
                    new CodeNode("Ws.LiveType", "LiveType", "Ws.LiveType", NodeKind.Type, "Ws") { Namespace = "Ws", TypeKind = TypeKind.Class, Accessibility = AccessibilityKind.Public }
                ], [], new CodeGraphOptions
            {
                Projects = [new ArchLens.Model.ProjectInfo("Ws", "Ws.csproj", "net10.0", [], [], 2, 1)]
            });
            var sessions = new WorkspaceSessionManager([new StubGraphExtractor(stubGraph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Relative rulesPath resolves against target workspace root (not CWD)
            var dcRes = await tools.AnalyzeDeadCodeAsync(wsDir, rulesPath: "local-rules.yaml", profile: "app");
            Assert.NotEqual(true, dcRes.IsError);
            var dcText = ((ModelContextProtocol.Protocol.TextContentBlock)dcRes.Content[0]).Text;
            Assert.DoesNotContain("Ws.ExcludedType", dcText, StringComparison.Ordinal);

            try
            {
                // Default .archlens-baseline.json symlink pointing outside workspace must be rejected
                File.CreateSymbolicLink(Path.Combine(wsDir, BaselineStore.DefaultFileName), outsideBaseline);
                var defEscape = await tools.DiffAgainstBaselineAsync(wsDir, saveBaseline: true);
                Assert.True(defEscape.IsError);
                Assert.Equal("{\"sentinel\":\"keep\"}", File.ReadAllText(outsideBaseline));

                // In-workspace .json symlink targeting non-.json file must be rejected
                var injectedCs = Path.Combine(wsDir, "Injected.cs");
                File.CreateSymbolicLink(Path.Combine(wsDir, "evil.json"), injectedCs);
                var extBypass = await tools.DiffAgainstBaselineAsync(wsDir, baselineFile: "evil.json", saveBaseline: true);
                Assert.True(extBypass.IsError);
                Assert.False(File.Exists(injectedCs));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException && ex.HResult == unchecked((int)0x80070522)))
            {
                // Skip symlink assertions on environments without symlink privileges
            }

            // 2. Ancestor Directory.Build.props <PackageReference Include="xunit"> marks project as test project in Roslyn & IL
            WriteFile(tempDir, "DirPropsSln/DirProps.slnx", """
                <Solution>
                  <Project Path="src/Core/Core.csproj" />
                  <Project Path="tests/SpecHelper/SpecHelper.csproj" />
                </Solution>
                """);
            WriteFile(tempDir, "DirPropsSln/src/Core/Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "DirPropsSln/src/Core/CoreType.cs", "namespace Core { public sealed class CoreType { } }");
            WriteFile(tempDir, "DirPropsSln/tests/Directory.Build.props", """
                <Project>
                  <ItemGroup>
                    <PackageReference Include="xunit" Version="2.9.0" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "DirPropsSln/tests/SpecHelper/SpecHelper.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup><ProjectReference Include="../../src/Core/Core.csproj" /></ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "DirPropsSln/tests/SpecHelper/Helper.cs", "namespace SpecHelper { public sealed class Helper { } }");
            using (var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var prodOnly = await roslyn.ExtractAsync(Path.Combine(tempDir, "DirPropsSln", "DirProps.slnx"));
                Assert.Single(prodOnly.Graph.Projects);
                Assert.Equal("Core", prodOnly.Graph.Projects[0].Name);
                Assert.Equal(1, prodOnly.Graph.ExcludedTestProjectCount);
            }

            // 3. Persistent SQLite cache invalidates when an external <Import Project="../shared/ext.props" /> changes
            WriteFile(tempDir, "ExtImport/shared/ext.props", """
                <Project>
                  <PropertyGroup><DefineConstants>$(DefineConstants);EXT_V1</DefineConstants></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "ExtImport/app/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Import Project="../shared/ext.props" />
                </Project>
                """);
            WriteFile(tempDir, "ExtImport/app/Worker.cs", """
                namespace ExtImport
                {
                    public sealed class Worker { }
                #if EXT_V2
                    public sealed class AddedByExtProps { }
                #endif
                }
                """);
            var cacheDb = Path.Combine(tempDir, "ext-import-cache.db");
            var appCsproj = Path.Combine(tempDir, "ExtImport", "app", "App.csproj");
            using (var cache = new SqliteGraphCache(cacheDb))
            using (var ext1 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var sm1 = new WorkspaceSessionManager([ext1], cache))
            {
                var snap1 = await sm1.GetOrLoadAsync(appCsproj);
                Assert.Null(snap1.Graph.FindNode("ExtImport.AddedByExtProps"));
            }

            var extPropsPath = Path.Combine(tempDir, "ExtImport", "shared", "ext.props");
            File.WriteAllText(extPropsPath, """
                <Project>
                  <PropertyGroup><DefineConstants>$(DefineConstants);EXT_V2</DefineConstants></PropertyGroup>
                </Project>
                """);
            File.SetLastWriteTimeUtc(extPropsPath, DateTime.UtcNow.AddSeconds(5));

            using (var cache = new SqliteGraphCache(cacheDb))
            using (var ext2 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            using (var sm2 = new WorkspaceSessionManager([ext2], cache))
            {
                var snap2 = await sm2.GetOrLoadAsync(appCsproj);
                Assert.NotNull(snap2.Graph.FindNode("ExtImport.AddedByExtProps"));
            }

            // 4. IL backend propagates calledByGeneratedCode for internal types referenced by generated .g.cs code
            WriteFile(tempDir, "IlGen/IlGen.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "IlGen/LiveTypes.cs", """
                namespace IlGen
                {
                    public sealed class EntryApi { }
                    internal sealed class GeneratedTarget { public int Value() => 42; }
                    internal sealed class TrulyUnusedInternal { }
                }
                """);
            WriteFile(tempDir, "IlGen/Registry.g.cs", """
                // <auto-generated />
                namespace IlGen
                {
                    internal static class GeneratedRegistry
                    {
                        public static int Run() => new GeneratedTarget().Value();
                    }
                }
                """);
            var buildProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(tempDir, "IlGen", "IlGen.csproj")}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            var ilExtractor = new MetadataCodeGraphExtractor();
            var ilSnap = await ilExtractor.ExtractAsync(Path.Combine(tempDir, "IlGen", "IlGen.csproj"));
            var genTargetNode = ilSnap.Graph.FindNode("IlGen.GeneratedTarget");
            Assert.NotNull(genTargetNode);
            Assert.Equal("true", genTargetNode!.Metadata?["calledByGeneratedCode"]);

            var ilDc = new ArchitectureAnalyzerService().AnalyzeDeadCode(ilSnap.Graph, NodeKind.Type, profile: "lib");
            Assert.DoesNotContain(ilDc.Candidates, c => c.NodeId == "IlGen.GeneratedTarget");
            Assert.Contains(ilDc.Candidates, c => c.NodeId == "IlGen.TrulyUnusedInternal");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}

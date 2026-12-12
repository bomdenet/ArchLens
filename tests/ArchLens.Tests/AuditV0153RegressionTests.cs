using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp.Feedback;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Tests;

public sealed class AuditV0153RegressionTests
{
    [Fact]
    public async Task RoslynExtraction_CrossProjectDiFactoryHelper_FluentChainOrder_AndAddDbContextTwoTypeArgs()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "DiAudit.slnx", """
                <Solution>
                  <Project Path="src/Shared/Shared.csproj" />
                  <Project Path="src/App/App.csproj" />
                </Solution>
                """);

            WriteFile(tempDir, "src/Shared/Shared.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "src/Shared/DiStubs.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { }

                    public static class ServiceCollectionExtensions
                    {
                        public static IServiceCollection AddSingleton<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                        public static IServiceCollection AddSingleton<TService>(this IServiceCollection s, Func<IServiceProvider, TService> factory) => s;
                        public static IServiceCollection AddScoped<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                        public static IServiceCollection AddDbContext<TContextService, TContextImpl>(this IServiceCollection s) where TContextImpl : TContextService => s;
                        public static T GetRequiredService<T>(this IServiceProvider sp) => default!;
                    }
                }

                namespace Microsoft.Extensions.DependencyInjection.Extensions
                {
                    using Microsoft.Extensions.DependencyInjection;

                    public static class ServiceCollectionDescriptorExtensions
                    {
                        public static IServiceCollection TryAddSingleton<TService, TImpl>(this IServiceCollection s) where TImpl : TService => s;
                        public static IServiceCollection RemoveAll<TService>(this IServiceCollection s) => s;
                    }
                }

                namespace Shared
                {
                    using Microsoft.Extensions.DependencyInjection;

                    public interface IScopedDep { }
                    public sealed class ScopedDep : IScopedDep { }
                    public interface IFoo { }
                    public sealed class FooImpl : IFoo { }

                    public static class CrossProjectFactory
                    {
                        public static IFoo CreateFoo(IServiceProvider sp)
                        {
                            // Nested lambda return must not hijack CreateFoo's returned concrete type
                            Func<object> nested = () => new object();
                            _ = nested;
                            _ = sp.GetRequiredService<IScopedDep>();
                            return new FooImpl();
                        }
                    }
                }
                """);

            WriteFile(tempDir, "src/App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Shared\Shared.csproj" />
                  </ItemGroup>
                </Project>
                """);

            WriteFile(tempDir, "src/App/Program.cs", """
                using Microsoft.Extensions.DependencyInjection;
                using Microsoft.Extensions.DependencyInjection.Extensions;
                using Shared;

                namespace App;

                public interface IChainSvc { }
                public sealed class ScopedChainImpl : IChainSvc { }
                public sealed class SingletonChainImpl : IChainSvc { }

                public interface IAppDbContext { }
                public sealed class AppDbContext : IAppDbContext { }

                public static class Program
                {
                    public static void Main()
                    {
                        var services = new ServiceCollection();
                        // Cross-project factory helper must not throw SyntaxTree-not-in-compilation
                        services.AddSingleton<IFoo>(sp => CrossProjectFactory.CreateFoo(sp));

                        // Fluent chain: AddScoped runs BEFORE TryAddSingleton, so TryAddSingleton must be ignored!
                        services
                            .AddScoped<IChainSvc, ScopedChainImpl>()
                            .TryAddSingleton<IChainSvc, SingletonChainImpl>();

                        // Two-type-arg AddDbContext<TService, TImpl>
                        services.AddDbContext<IAppDbContext, AppDbContext>();
                    }
                }
                """);

            var extractor = new RoslynCodeGraphExtractor();
            var snapshot = await extractor.ExtractAsync(Path.Combine(tempDir, "DiAudit.slnx"));

            Assert.Equal(2, snapshot.Graph.Projects.Count);

            // Fluent chain order: AddScoped won, TryAddSingleton was skipped
            var chainRegs = snapshot.Graph.DiRegistrations
                .Where(r => r.ServiceTypeId == "App.IChainSvc")
                .ToList();
            Assert.Single(chainRegs);
            Assert.Equal(ServiceLifetimeKind.Scoped, chainRegs[0].Lifetime);
            Assert.Equal("App.ScopedChainImpl", chainRegs[0].ImplementationTypeId);

            // AddDbContext<IAppDbContext, AppDbContext> maps service -> concrete impl
            var dbReg = snapshot.Graph.DiRegistrations.Single(r => r.ServiceTypeId == "App.IAppDbContext");
            Assert.Equal("App.AppDbContext", dbReg.ImplementationTypeId);
            Assert.Equal(ServiceLifetimeKind.Scoped, dbReg.Lifetime);

            // Cross-project helper registration extracted cleanly without crashing
            Assert.Contains(snapshot.Graph.DiRegistrations, r => r.ServiceTypeId == "Shared.IFoo");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RoslynExtraction_RazorUrlsAndCodeBlockStrings_DoNotBreakParsing_AndTypeParamGenericId()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "RazorSample.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "Program.cs", "namespace RazorSample; public static class Program { public static void Main() {} }");
            WriteFile(tempDir, "Components/MyWidget.razor", "<div>widget</div>");

            WriteFile(tempDir, "Components/GenericList.razor", """
                @typeparam TItem
                @page "/items"
                <a href="https://example.com/docs"><MyWidget /></a>
                @code {
                    private string DocsUrl => "https://example.com/path";
                    private string BracesInString = "} // not a comment";
                    public void Load<TArg>()
                    {
                        var url = "https://api.example.com";
                    }
                }
                """);

            var extractor = new RoslynCodeGraphExtractor();
            var snapshot = await extractor.ExtractAsync(Path.Combine(tempDir, "RazorSample.csproj"), new ExtractionOptions(IncludeMethods: true));

            var genericNode = snapshot.Graph.GetNodes(NodeKind.Type)
                .FirstOrDefault(n => n.Id.Contains("GenericList<TItem>", StringComparison.Ordinal));
            Assert.NotNull(genericNode);

            // <MyWidget /> following https:// URL must still be recognized as a component reference!
            Assert.Contains(snapshot.Graph.Edges,
                e => e.FromId == genericNode!.Id && e.ToId.EndsWith("MyWidget", StringComparison.Ordinal));

            // @code method with type param must still be extracted cleanly after string containing '}' and 'https://'
            Assert.Contains(snapshot.Graph.GetNodes(NodeKind.Method),
                m => m.ContainingTypeId == genericNode!.Id && m.Id.Contains("Load<TArg>", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void RoslynHelpers_Lcom4Decorator_CognitiveExtensionRecursion_AndCsprojTfmCompat()
    {
        // 1. LCOM4: decorator calling _inner.DoA() / _inner.DoB() on a field must NOT falsely merge unrelated methods via interface mapping
        const string code = """
            namespace Demo;
            public interface IService { void DoA(); void DoB(); }
            public sealed class Decorator : IService
            {
                private readonly IService _innerA;
                private readonly IService _innerB;
                public Decorator(IService a, IService b) { _innerA = a; _innerB = b; }
                public void DoA() => _innerA.DoB();
                public void DoB() => _innerB.DoB();
            }

            public static class ExtHelpers
            {
                public static int Recurse(this int value)
                {
                    if (value <= 0) return 0;
                    return (value - 1).Recurse();
                }
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(code);
        var refs = new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) };
        var compilation = CSharpCompilation.Create("Demo", [tree], refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var model = compilation.GetSemanticModel(tree);

        var decoratorSym = compilation.GetTypeByMetadataName("Demo.Decorator")!;
        var lcom4 = Lcom4Calculator.Calculate(decoratorSym, _ => model);
        // DoA accesses _innerA, DoB accesses _innerB; _innerA.DoB() calls IService.DoB on _innerA, NOT this.DoB()
        Assert.Equal(2, lcom4);

        // 2. Cognitive complexity: direct recursion via reduced extension method syntax (value - 1).Recurse() must add +1
        var extSym = compilation.GetTypeByMetadataName("Demo.ExtHelpers")!;
        var recurseSym = extSym.GetMembers("Recurse").OfType<IMethodSymbol>().Single();
        var recurseSyntax = recurseSym.DeclaringSyntaxReferences[0].GetSyntax();
        var cog = CognitiveComplexityWalker.Calculate(recurseSyntax, semanticModel: model, enclosingMethod: recurseSym);
        // +1 for if, +1 for direct recursion = 2
        Assert.Equal(2, cog);

        // 3. TFM compatibility: net48 supports netstandard2.0; netcoreapp2.1 does NOT support netstandard2.1
        var readerType = typeof(RoslynCodeGraphExtractor).Assembly.GetType("ArchLens.Extraction.Roslyn.CsprojMetadataReader", throwOnError: true)!;
        var isCompat = readerType.GetMethod("IsTfmCompatible", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        Assert.True((bool)isCompat.Invoke(null, ["net48", "netstandard2.0"])!);
        Assert.False((bool)isCompat.Invoke(null, ["net45", "netstandard2.0"])!);
        Assert.False((bool)isCompat.Invoke(null, ["netcoreapp2.1", "netstandard2.1"])!);
        Assert.True((bool)isCompat.Invoke(null, ["netcoreapp3.1", "netstandard2.1"])!);
    }

    [Fact]
    public void Analysis_DiClosedGenericSingleton_KeyedVisitedState_CollectionAccumulation_AndNonExhaustiveBranches()
    {
        var nodes = new[]
        {
            new CodeNode("project:App", "App", "App", NodeKind.Project, "App"),
            new CodeNode("App.ScopedDep", "ScopedDep", "App.ScopedDep", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.Wrapper<T>", "Wrapper", "App.Wrapper<T>", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "T" }),
            new CodeNode("App.ISvc", "ISvc", "App.ISvc", NodeKind.Type, "App", "App", TypeKind.Interface, AccessibilityKind.Public),
            new CodeNode("App.SafeImpl", "SafeImpl", "App.SafeImpl", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.BadImpl", "BadImpl", "App.BadImpl", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "App.ScopedDep" }),
            new CodeNode("App.IRepo<T>", "IRepo", "App.IRepo<T>", NodeKind.Type, "App", "App", TypeKind.Interface, AccessibilityKind.Public),
            new CodeNode("App.ClosedRepo", "ClosedRepo", "App.ClosedRepo", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.OpenRepo<T>", "OpenRepo", "App.OpenRepo<T>", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "App.ScopedDep" }),
            new CodeNode("App.Order", "Order", "App.Order", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.MultiConsumer", "MultiConsumer", "App.MultiConsumer", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "many:App.IRepo<App.Order>" }),
            new CodeNode("App.KeyedConsumer", "KeyedConsumer", "App.KeyedConsumer", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "key:\"k1\"|App.ISvc;key:\"k2\"|App.ISvc" }),
            new CodeNode("App.BranchFallback", "BranchFallback", "App.BranchFallback", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "App.ScopedDep" }),
            new CodeNode("App.IBranchSvc", "IBranchSvc", "App.IBranchSvc", NodeKind.Type, "App", "App", TypeKind.Interface, AccessibilityKind.Public),
            new CodeNode("App.BranchConsumer", "BranchConsumer", "App.BranchConsumer", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "App.IBranchSvc" })
        };

        var regs = new[]
        {
            new DiRegistration("App.ScopedDep", "App.ScopedDep", ServiceLifetimeKind.Scoped, "App.Program", ProjectName: "App"),
            // 1. Closed-generic root Singleton Wrapper<ScopedDep> must substitute T -> App.ScopedDep
            new DiRegistration("App.Wrapper<App.ScopedDep>", "App.Wrapper<App.ScopedDep>", ServiceLifetimeKind.Singleton, "App.Program", ProjectName: "App"),
            // 2. Two keyed registrations on same interface; second one captures ScopedDep
            new DiRegistration("App.ISvc", "App.SafeImpl", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App", ServiceKey: "\"k1\""),
            new DiRegistration("App.ISvc", "App.BadImpl", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App", ServiceKey: "\"k2\""),
            new DiRegistration("App.KeyedConsumer", "App.KeyedConsumer", ServiceLifetimeKind.Singleton, "App.Program", ProjectName: "App"),
            // 3. Collection injection IEnumerable<IRepo<Order>> must combine closed + open generic registrations
            new DiRegistration("App.IRepo<App.Order>", "App.ClosedRepo", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App"),
            new DiRegistration("App.IRepo<>", "App.OpenRepo<>", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App"),
            new DiRegistration("App.MultiConsumer", "App.MultiConsumer", ServiceLifetimeKind.Singleton, "App.Program", ProjectName: "App"),
            // 4. Prior unconditional registration + two independent non-exhaustive if-branches (neither is an else)
            new DiRegistration("App.IBranchSvc", "App.BranchFallback", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App"),
            new DiRegistration("App.IBranchSvc", "App.SafeImpl", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App", BranchScope: "if:1"),
            new DiRegistration("App.IBranchSvc", "App.SafeImpl", ServiceLifetimeKind.Transient, "App.Program", ProjectName: "App", BranchScope: "if:2"),
            new DiRegistration("App.BranchConsumer", "App.BranchConsumer", ServiceLifetimeKind.Singleton, "App.Program", ProjectName: "App")
        };

        var graph = new CodeGraph("/repo", nodes, [], diRegistrations: regs);
        var report = DiGraphAnalyzer.Analyze(graph);

        Assert.Contains(report.CaptiveDependencies, c => c.ConsumerTypeId == "App.Wrapper<App.ScopedDep>" && c.DependencyTypeId == "App.ScopedDep");
        Assert.Contains(report.CaptiveDependencies, c => c.ConsumerTypeId == "App.KeyedConsumer" && c.DependencyTypeId == "App.ScopedDep");
        Assert.Contains(report.CaptiveDependencies, c => c.ConsumerTypeId == "App.MultiConsumer" && c.DependencyTypeId == "App.ScopedDep");
        Assert.Contains(report.CaptiveDependencies, c => c.ConsumerTypeId == "App.BranchConsumer" && c.DependencyTypeId == "App.ScopedDep");
    }

    [Fact]
    public void Analysis_CycleDetector_SkipsPhantomGlobalSelfCycle_AndDeadCodeAndImpactFixes()
    {
        // 1. Phantom (global) 1-node namespace cycle skipped
        var globalNodes = new[]
        {
            new CodeNode("project:App", "App", "App", NodeKind.Project, "App"),
            new CodeNode("App::(global)", "(global)", "(global)", NodeKind.Namespace, "App", "(global)"),
            new CodeNode("Program", "Program", "Program", NodeKind.Type, "App", "(global)", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("Helper", "Helper", "Helper", NodeKind.Type, "App", "(global)", TypeKind.Class, AccessibilityKind.Public),
        };
        var globalEdges = new[]
        {
            new DependencyEdge("Program", "Helper", DependencyKind.MethodCall),
            new DependencyEdge("Helper", "Program", DependencyKind.MethodCall)
        };
        var globalGraph = new CodeGraph("/repo", globalNodes, globalEdges);
        var cycles = CycleDetector.FindCycles(globalGraph, NodeKind.Namespace);
        Assert.Empty(cycles);

        // 2. DeadCode: explicit interface impl arity matching, type-level ack in method scope, [ModuleInitializer], [Generator], non-tool on [McpServerToolType]
        var dcNodes = new[]
        {
            new CodeNode("project:App", "App", "App", NodeKind.Project, "App",
                Metadata: new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }),
            new CodeNode("App.Program", "Program", "App.Program", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.Program.Main()", "Main", "App.Program.Main()", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Public, IsStatic: true, ContainingTypeId: "App.Program"),
            new CodeNode("App.IWorker", "IWorker", "App.IWorker", NodeKind.Type, "App", "App", TypeKind.Interface, AccessibilityKind.Public),
            new CodeNode("App.IWorker.Run(int)", "Run", "App.IWorker.Run(int)", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Public, ContainingTypeId: "App.IWorker"),
            new CodeNode("App.Worker", "Worker", "App.Worker", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.Worker.App.IWorker.Run(int)", "App.IWorker.Run", "App.Worker.App.IWorker.Run(int)", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Private, ContainingTypeId: "App.Worker",
                Metadata: new Dictionary<string, string> { ["implementsInterface"] = "true" }),
            new CodeNode("App.Worker.Run(string, int)", "Run", "App.Worker.Run(string, int)", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Public, ContainingTypeId: "App.Worker"),
            new CodeNode("App.AckedType", "AckedType", "App.AckedType", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Internal),
            new CodeNode("App.AckedType.Run(int)", "Run", "App.AckedType.Run(int)", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Public, ContainingTypeId: "App.AckedType",
                Metadata: new Dictionary<string, string> { ["implementsInterface"] = "true" }),
            new CodeNode("App.ModuleBoot", "ModuleBoot", "App.ModuleBoot", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Internal,
                Metadata: new Dictionary<string, string> { ["hasRuntimeEntryMethods"] = "true" }),
            new CodeNode("App.ModuleBoot.Init()", "Init", "App.ModuleBoot.Init()", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Internal, IsStatic: true, ContainingTypeId: "App.ModuleBoot",
                Metadata: new Dictionary<string, string> { ["attributes"] = "System.Runtime.CompilerServices.ModuleInitializerAttribute" }),
            new CodeNode("App.MyGen", "MyGen", "App.MyGen", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["attributes"] = "Microsoft.CodeAnalysis.GeneratorAttribute" }),
            new CodeNode("App.Tools", "Tools", "App.Tools", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public,
                Metadata: new Dictionary<string, string> { ["attributes"] = "ModelContextProtocol.Server.McpServerToolTypeAttribute" }),
            new CodeNode("App.Tools.ActiveTool()", "ActiveTool", "App.Tools.ActiveTool()", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Public, ContainingTypeId: "App.Tools",
                Metadata: new Dictionary<string, string> { ["attributes"] = "ModelContextProtocol.Server.McpServerToolAttribute" }),
            new CodeNode("App.Tools.UnusedHelper()", "UnusedHelper", "App.Tools.UnusedHelper()", NodeKind.Method, "App", "App", Accessibility: AccessibilityKind.Public, ContainingTypeId: "App.Tools")
        };
        var dcEdges = new[]
        {
            new DependencyEdge("App.Worker", "App.IWorker", DependencyKind.Implements),
            new DependencyEdge("App.AckedType", "App.IWorker", DependencyKind.Implements),
            new DependencyEdge("App.Program", "App.Worker", DependencyKind.ObjectCreation),
            new DependencyEdge("App.Program.Main()", "App.IWorker.Run(int)", DependencyKind.MethodCall)
        };
        var dcGraph = new CodeGraph("/repo", dcNodes, dcEdges);

        var analyzer = new ArchitectureAnalyzerService();
        var typeDc = analyzer.AnalyzeDeadCode(dcGraph, NodeKind.Type, profile: "app");
        Assert.DoesNotContain(typeDc.Candidates, c => c.NodeId == "App.ModuleBoot");
        Assert.DoesNotContain(typeDc.Candidates, c => c.NodeId == "App.MyGen");

        var methodDc = analyzer.AnalyzeDeadCode(
            dcGraph,
            NodeKind.Method,
            profile: "app",
            acknowledged: [new DeadCodeAcknowledgement("App.AckedType", "kept for reflection")]);

        // Explicit interface impl with matching arity (1) is live; arity-mismatched Run(string, int) is dead!
        Assert.DoesNotContain(methodDc.Candidates, c => c.NodeId == "App.Worker.App.IWorker.Run(int)");
        Assert.Contains(methodDc.Candidates, c => c.NodeId == "App.Worker.Run(string, int)");
        // ModuleInitializer method is live
        Assert.DoesNotContain(methodDc.Candidates, c => c.NodeId == "App.ModuleBoot.Init()");
        // Type-level ack makes App.AckedType reachable in method scope so its IWorker.Run(int) impl is live!
        Assert.DoesNotContain(methodDc.Candidates, c => c.NodeId == "App.AckedType.Run(int)");
        // [McpServerTool] is live, plain public helper on [McpServerToolType] is flagged dead
        Assert.DoesNotContain(methodDc.Candidates, c => c.NodeId == "App.Tools.ActiveTool()");
        Assert.Contains(methodDc.Candidates, c => c.NodeId == "App.Tools.UnusedHelper()");

        // 3. ImpactAnalyzer: transitive grand-base abstract class with 0 CyclomaticComplexity still propagates blast radius
        var impNodes = new[]
        {
            new CodeNode("project:App", "App", "App", NodeKind.Project, "App"),
            new CodeNode("App.GrandBase", "GrandBase", "App.GrandBase", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public, IsAbstract: true, MemberCount: 1, CyclomaticComplexity: 0),
            new CodeNode("App.MidBase", "MidBase", "App.MidBase", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public, IsAbstract: true),
            new CodeNode("App.LeafImpl", "LeafImpl", "App.LeafImpl", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.Consumer", "Consumer", "App.Consumer", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public)
        };
        var impEdges = new[]
        {
            new DependencyEdge("App.LeafImpl", "App.MidBase", DependencyKind.Inherits),
            new DependencyEdge("App.MidBase", "App.GrandBase", DependencyKind.Inherits),
            new DependencyEdge("App.Consumer", "App.GrandBase", DependencyKind.Parameter)
        };
        var impGraph = new CodeGraph("/repo", impNodes, impEdges);
        var impact = ImpactAnalyzer.Analyze(impGraph, impGraph.FindNode("App.LeafImpl")!, maxDepth: 4);
        Assert.Contains(impact.ImpactedNodes, d => d.NodeId == "App.Consumer");
    }

    [Fact]
    public void Analysis_YamlLayerAliases_ForbidProjectRef_NoCyclesCrossProject_SparseCustomMetric_DiffAndSarif()
    {
        // 1. YAML provider accepts all preset layer aliases (shared, features, modules, building_blocks, persistence, web, api)
        var tempDir = CreateTempDir();
        try
        {
            var yamlPath = Path.Combine(tempDir, ".archlens.yaml");
            File.WriteAllText(yamlPath, """
                preset: vertical-slice
                root_namespace: Acme
                layers:
                  features:
                    - Acme.Slices.*
                  shared:
                    - Acme.Shared.*
                """);
            var provider = new YamlRuleSetProvider();
            var rules = provider.LoadRules(yamlPath);
            Assert.NotEmpty(rules);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }

        // 2. ForbidDependencyRule enforces project-only ProjectReference edges + NoCyclesRule crossProjectOnly on Type scope
        var repoRoot = Path.GetFullPath("/repo");
        var nodes = new[]
        {
            new CodeNode("project:Domain", "Domain", "Domain", NodeKind.Project, "Domain"),
            new CodeNode("project:Infra", "Infra", "Infra", NodeKind.Project, "Infra"),
            new CodeNode("Domain.A", "A", "Domain.A", NodeKind.Type, "Domain", "Domain", TypeKind.Class, AccessibilityKind.Public,
                Location: new SourceLocation(Path.Combine(repoRoot, "src", "Domain", "A.cs"), 10, 1)),
            new CodeNode("Infra.B", "B", "Infra.B", NodeKind.Type, "Infra", "Infra", TypeKind.Class, AccessibilityKind.Public,
                Location: new SourceLocation(Path.Combine(repoRoot, "src", "Infra", "B.cs"), 20, 1)),
            new CodeNode("Domain.C", "C", "Domain.C", NodeKind.Type, "Domain", "Domain", TypeKind.Class, AccessibilityKind.Public)
        };
        var edges = new[]
        {
            new DependencyEdge("project:Domain", "project:Infra", DependencyKind.ProjectReference),
            new DependencyEdge("Domain.A", "Infra.B", DependencyKind.MethodCall),
            new DependencyEdge("Infra.B", "Domain.A", DependencyKind.MethodCall),
            new DependencyEdge("Domain.A", "Domain.C", DependencyKind.MethodCall),
            new DependencyEdge("Domain.C", "Domain.A", DependencyKind.MethodCall)
        };
        var graph = new CodeGraph(repoRoot, nodes, edges);

        var emptyMetrics = new Dictionary<string, NodeMetrics>();
        var forbidProjRule = new ForbidDependencyRule("P1", "No Domain->Infra", "desc", RuleSeverity.Error,
            fromPattern: "*", forbiddenTargets: [], fromProjectPatterns: ["Domain"], toProjectPatterns: ["Infra"]);
        var forbidViolations = forbidProjRule.Evaluate(graph, emptyMetrics).ToList();
        Assert.Contains(forbidViolations, v => v.NodeId == "project:Domain" && v.TargetNodeId == "project:Infra");

        var crossProjCyclesRule = new NoCyclesRule("C1", "No cross-project type cycles", "desc", RuleSeverity.Error,
            scope: NodeKind.Type, crossProjectOnly: true);
        var cycleViolations = crossProjCyclesRule.Evaluate(graph, emptyMetrics).ToList();
        Assert.Single(cycleViolations);
        Assert.Contains("Domain", cycleViolations[0].Details!["projects"]);
        Assert.Contains("Infra", cycleViolations[0].Details!["projects"]);

        // 3. Sparse custom metric with 0 emitted values must NOT produce a false unknown-metric violation
        var sparseCalc = new EmptyCustomMetricCalculator("sparse_metric");
        var maxMetricRule = new MaxMetricRule("M1", "Sparse cap", "desc", RuleSeverity.Error, "sparse_metric", 10);
        var checkReport = new ArchitectureAnalyzerService().CheckRules(graph, [maxMetricRule], extraMetricCalculators: [sparseCalc]);
        Assert.Empty(checkReport.Violations);
        Assert.False(checkReport.ConfigurationError);

        // 4. DiffSnapshots: stable ViolationKey for NoDeadCodeRule when dead node's reason wording changes (0 incoming -> unreachable island)
        var dcBaseNodes = new[]
        {
            new CodeNode("project:App", "App", "App", NodeKind.Project, "App", Metadata: new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }),
            new CodeNode("App.Program", "Program", "App.Program", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Public),
            new CodeNode("App.DeadA", "DeadA", "App.DeadA", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Internal)
        };
        var dcCurNodes = dcBaseNodes.Append(
            new CodeNode("App.DeadB", "DeadB", "App.DeadB", NodeKind.Type, "App", "App", TypeKind.Class, AccessibilityKind.Internal)).ToArray();
        var dcBaseSnap = new ArchitectureSnapshot("b", repoRoot, DateTimeOffset.UtcNow, new CodeGraph(repoRoot, dcBaseNodes, []));
        var dcCurSnap = new ArchitectureSnapshot("c", repoRoot, DateTimeOffset.UtcNow,
            new CodeGraph(repoRoot, dcCurNodes, [new DependencyEdge("App.DeadB", "App.DeadA", DependencyKind.MethodCall)]));
        var noDeadCodeRule = new NoDeadCodeRule("DC-1", "No dead code", "desc", RuleSeverity.Warning, scope: NodeKind.Type, profile: "app");
        var dcDiff = new ArchitectureAnalyzerService().DiffSnapshots(dcBaseSnap, dcCurSnap, [noDeadCodeRule]);
        Assert.DoesNotContain(dcDiff.ResolvedViolations, v => v.NodeId == "App.DeadA");
        Assert.DoesNotContain(dcDiff.NewViolations, v => v.NodeId == "App.DeadA");
        Assert.Contains(dcDiff.NewViolations, v => v.NodeId == "App.DeadB");

        // 5. SARIF: relativizes absolute path under rootPath, omits uriBaseId for '..', namespaces colliding analyzer ID
        var sarifRuleViol = new RuleViolation("CA1000", "Custom rule", RuleSeverity.Error, "Rule msg", "Domain.A",
            Location: new SourceLocation(Path.Combine(repoRoot, "src", "Domain", "A.cs"), 10, 1));
        var analyzerDiag = new AnalyzerDiagnostic("CA1000", "Analyzer title", "Design", RuleSeverity.Warning,
            "Analyzer msg", new SourceLocation("../outside/File.cs", 5, 1), "Domain");
        var sarifJson = SarifExporter.Export([sarifRuleViol], [analyzerDiag], rootPath: repoRoot);
        using var sarifDoc = JsonDocument.Parse(sarifJson);
        var run = sarifDoc.RootElement.GetProperty("runs")[0];
        var sarifRules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
        Assert.Contains("CA1000", sarifRules);
        Assert.Contains("analyzer:CA1000", sarifRules);
        var results = run.GetProperty("results").EnumerateArray().ToList();
        var ruleLoc = results[0].GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation");
        Assert.Equal("src/Domain/A.cs", ruleLoc.GetProperty("uri").GetString());
        Assert.Equal("SRCROOT", ruleLoc.GetProperty("uriBaseId").GetString());
        var outsideLoc = results[1].GetProperty("locations")[0].GetProperty("physicalLocation").GetProperty("artifactLocation");
        Assert.False(outsideLoc.TryGetProperty("uriBaseId", out _));
    }

    [Fact]
    public async Task Feedback_SanitizerJsonEscapedSecretsAndWindowsPaths_HttpSenderAndOutboxHardening()
    {
        // 1. JSON-escaped secrets & Windows path variants
        var dirty = """{"Authorization": "Bearer eyJabc.def.ghi", "token": \"secret_value_123\", "path1": "C:\\Users\\alice\\repo", "path2": "c:/users/bob/src"}""";
        var clean = FeedbackSanitizer.Prepare(dirty, 1000);
        Assert.DoesNotContain("eyJabc", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("secret_value_123", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob", clean, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%", clean, StringComparison.Ordinal);

        // 2. HttpFeedbackSender handles malformed endpoint URL & non-string JSON URL cleanly
        var tempDir = CreateTempDir();
        try
        {
            var sample = new FeedbackReport(
                Id: Guid.NewGuid(),
                Category: "bug",
                Severity: "medium",
                Summary: "s",
                Details: "d",
                Area: "check_rules",
                Tool: "check_rules",
                ArchLensVersion: "0.15.3",
                Runtime: ".NET 10.0",
                CreatedAtUtc: DateTimeOffset.UtcNow,
                Fingerprint: FeedbackReport.ComputeFingerprint("bug", "check_rules", "s"));

            using var unusedHttp = new HttpClient();
            var badOptions = new FeedbackOptions(FeedbackMode.Auto, FeedbackOptions.DefaultRepository, null, "not a valid uri ::::", 5, tempDir);
            var malformedSender = new HttpFeedbackSender(badOptions, unusedHttp);
            var badRes = await malformedSender.SendAsync(sample, CancellationToken.None);
            Assert.False(badRes.Delivered);
            Assert.False(string.IsNullOrWhiteSpace(badRes.Error));

            using var fakeClient = new HttpClient(new StubHttpHandler("""{"issue_url": 12345, "url": "https://example.com/fb/1"}"""));
            var okOptions = new FeedbackOptions(FeedbackMode.Auto, FeedbackOptions.DefaultRepository, null, "https://feedback.example.test/v1/feedback", 5, tempDir);
            var okSender = new HttpFeedbackSender(okOptions, fakeClient);
            var okRes = await okSender.SendAsync(sample, CancellationToken.None);
            Assert.True(okRes.Delivered);
            Assert.Equal("https://example.com/fb/1", okRes.IssueUrl);

            // 3. FeedbackOutbox rejects empty JSON `{}` entry (null Report) & FeedbackService reports Failed when outbox unwritable
            var outbox = new FeedbackOutbox(okOptions);
            File.WriteAllText(Path.Combine(tempDir, "corrupt.json"), "{}");
            Assert.Empty(outbox.ReadAll());

            // Point outbox dir to an existing regular file so directory creation fails
            var fileAsDir = Path.Combine(tempDir, "not-a-dir");
            File.WriteAllText(fileAsDir, "block");
            var blockedOptions = new FeedbackOptions(FeedbackMode.Auto, FeedbackOptions.DefaultRepository, null, "not a valid uri ::::", 5, fileAsDir);
            var blockedOutbox = new FeedbackOutbox(blockedOptions);
            var svc = new FeedbackService(blockedOptions, malformedSender, blockedOutbox);
            var submit = await svc.SubmitAsync(sample, CancellationToken.None);
            Assert.Equal(FeedbackStatus.Failed, submit.Status);
            Assert.Contains("outbox_unwritable", submit.Reason, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task QueryNonFinite_MetadataGenericAttrType_AndCliFlagsAndNestedRoot()
    {
        // 1. SQL SELECT 1e309 produces null instead of throwing on JSON serialization
        var minimalGraph = new CodeGraph("/repo", [new CodeNode("project:P", "P", "P", NodeKind.Project, "P")], []);
        var sqlEngine = new GraphSqlQueryEngine();
        var infResult = sqlEngine.Execute(minimalGraph, "SELECT 1e309 AS pos_inf, -1e309 AS neg_inf");
        Assert.Single(infResult.Rows);
        Assert.Null(infResult.Rows[0]["pos_inf"]);
        Assert.Null(infResult.Rows[0]["neg_inf"]);
        var serialized = JsonSerializer.Serialize(infResult);
        Assert.Contains("\"pos_inf\":null", serialized, StringComparison.Ordinal);

        // 2. IL backend: generic typeof(Wrapper<Order>) custom attribute type name preserved (not truncated at backtick)
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "nested/NestedApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Library</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "nested/Types.cs", """
                namespace NestedApp;
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class UsesTypeAttribute(Type t) : Attribute { public Type Target { get; } = t; }
                public sealed class Order { }
                public sealed class Wrapper<T> { }
                [UsesType(typeof(Wrapper<Order>))]
                public sealed class AnnotatedService { }
                """);

            // Also place .archlens.yaml inside nested/ where the project actually lives
            WriteFile(tempDir, "nested/.archlens.yaml", """
                rules:
                  - id: R-TEST
                    type: no_cycles
                    scope: namespace
                """);

            var buildProc = Process.Start(new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(tempDir, "nested", "NestedApp.csproj")}\" -nologo -v q",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            var ilSnap = await new MetadataCodeGraphExtractor().ExtractAsync(Path.Combine(tempDir, "nested", "NestedApp.csproj"));
            Assert.Contains(ilSnap.Graph.Edges,
                e => e.FromId == "NestedApp.AnnotatedService" &&
                     e.ToId == "NestedApp.Order" &&
                     e.Kind == DependencyKind.GenericArgument);

            // 3. CLI: --format=json syntax, empty --plugins "", and nested-solution .archlens.yaml discovery
            var binDir = new DirectoryInfo(AppContext.BaseDirectory);
            var cliDll = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..",
                "src", "ArchLens.Cli", "bin", binDir.Parent!.Name, binDir.Name, "ArchLens.Cli.dll"));
            if (File.Exists(cliDll))
            {
                var (code1, stdout1, _) = await RunCliAsync(cliDll, $"check \"{tempDir}\" --format=json");
                Assert.Equal(0, code1);
                using var checkDoc = JsonDocument.Parse(stdout1);
                Assert.True(checkDoc.RootElement.TryGetProperty("evaluatedRules", out var evalRules));
                Assert.Contains(evalRules.EnumerateArray(), r => r.GetProperty("id").GetString() == "R-TEST");

                var (code2, _, stderr2) = await RunCliAsync(cliDll, $"overview \"{tempDir}\" --plugins \"\"");
                Assert.Equal(2, code2);
                Assert.Contains("--plugins", stderr2, StringComparison.OrdinalIgnoreCase);

                // IL hotspots text output must omit cognitive complexity (maxCog=)
                var (code3, stdout3, _) = await RunCliAsync(cliDll, $"hotspots \"{tempDir}\" --backend il --top 5");
                Assert.Equal(0, code3);
                Assert.DoesNotContain("maxCog=", stdout3, StringComparison.Ordinal);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private sealed class EmptyCustomMetricCalculator(string name) : ICustomMetricCalculator
    {
        public string MetricName => name;
        public string Description => "Always returns empty";
        public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph) => new Dictionary<string, double>();
    }

    private sealed class StubHttpHandler(string jsonBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            });
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(string cliDll, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{cliDll}\" {args}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var p = Process.Start(psi)!;
        var stdoutTask = p.StandardOutput.ReadToEndAsync();
        var stderrTask = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "archlens-audit0153-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void TryDeleteDir(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}

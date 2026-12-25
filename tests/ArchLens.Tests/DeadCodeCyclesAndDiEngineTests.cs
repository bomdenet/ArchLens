using ArchLens.Analysis;
using ArchLens.Model;

namespace ArchLens.Tests;

public sealed class DeadCodeCyclesAndDiEngineTests
{
    private static CodeNode MakeType(
        string id,
        string ns,
        string project,
        TypeKind typeKind = TypeKind.Class,
        AccessibilityKind accessibility = AccessibilityKind.Public,
        bool isAbstract = false,
        bool isStatic = false,
        string? containingTypeId = null,
        string? fullName = null,
        Dictionary<string, string>? metadata = null,
        int lcom4 = 0,
        int cc = 0,
        int cog = 0)
    {
        var effectiveFullName = fullName ?? id;
        var sep = effectiveFullName.LastIndexOf('.');
        var name = sep >= 0 ? effectiveFullName[(sep + 1)..] : effectiveFullName;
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
            CyclomaticComplexity = cc,
            Metadata = metadata,
            CognitiveComplexity = cog,
            Lcom4 = lcom4,
            ContainingTypeId = containingTypeId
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

    [Fact]
    public void DeadCode_MethodScope_PropagatesInterfaceAndVirtualDispatch_ToReachableAndDiTypes()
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
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }
            },
            MakeType("App.Program", "App", "App", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),
            MakeMethod("App.Program", "Main", "App", "App", isStatic: true, metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true" }),

            // Interface + DI-registered implicit implementation + dead implementation
            MakeType("App.ITeamWorkspace", "App", "App", TypeKind.Interface, isAbstract: true),
            MakeMethod("App.ITeamWorkspace", "WriteTextAsync", "App", "App", "WriteTextAsync(string)"),
            MakeMethod("App.ITeamWorkspace", "UnusedAsync", "App", "App", "UnusedAsync()"),

            MakeType("App.FileTeamWorkspace", "App", "App"),
            MakeMethod("App.FileTeamWorkspace", "WriteTextAsync", "App", "App", "WriteTextAsync(string)",
                metadata: new Dictionary<string, string> { ["implementsInterface"] = "true", ["implementsExternalContract"] = "false" }),
            MakeMethod("App.FileTeamWorkspace", "WriteInternal", "App", "App", "WriteInternal()", AccessibilityKind.Private),
            MakeMethod("App.FileTeamWorkspace", "UnusedAsync", "App", "App", "UnusedAsync()",
                metadata: new Dictionary<string, string> { ["implementsInterface"] = "true", ["implementsExternalContract"] = "false" }),

            // Explicit interface implementation on a reachable type
            MakeType("App.IFeedbackSink", "App", "App", TypeKind.Interface, isAbstract: true),
            MakeMethod("App.IFeedbackSink", "SubmitAsync", "App", "App", "SubmitAsync(string)"),
            MakeType("App.NullFeedbackSink", "App", "App"),
            MakeMethod("App.NullFeedbackSink", "IFeedbackSink.SubmitAsync", "App", "App", "App.IFeedbackSink.SubmitAsync(string)",
                AccessibilityKind.Private,
                metadata: new Dictionary<string, string> { ["implementsInterface"] = "true", ["implementsExternalContract"] = "false" }),

            // Virtual base + reachable override + unreachable override
            MakeType("App.BaseWorker", "App", "App", isAbstract: true),
            MakeMethod("App.BaseWorker", "RunAsync", "App", "App", "RunAsync()"),
            MakeType("App.LiveWorker", "App", "App"),
            MakeMethod("App.LiveWorker", "RunAsync", "App", "App", "RunAsync()",
                metadata: new Dictionary<string, string> { ["isOverride"] = "true", ["implementsExternalContract"] = "false" }),
            MakeType("App.DeadWorker", "App", "App"),
            MakeMethod("App.DeadWorker", "RunAsync", "App", "App", "RunAsync()",
                metadata: new Dictionary<string, string> { ["isOverride"] = "true", ["implementsExternalContract"] = "false" })
        };

        var edges = new List<DependencyEdge>
        {
            new("App.Program", "App.ITeamWorkspace", DependencyKind.MethodCall),
            new("App.Program", "App.IFeedbackSink", DependencyKind.MethodCall),
            new("App.Program", "App.NullFeedbackSink", DependencyKind.ObjectCreation),
            new("App.Program", "App.BaseWorker", DependencyKind.MethodCall),
            new("App.Program", "App.LiveWorker", DependencyKind.ObjectCreation),

            new("App.FileTeamWorkspace", "App.ITeamWorkspace", DependencyKind.Implements),
            new("App.NullFeedbackSink", "App.IFeedbackSink", DependencyKind.Implements),
            new("App.LiveWorker", "App.BaseWorker", DependencyKind.Inherits),
            new("App.DeadWorker", "App.BaseWorker", DependencyKind.Inherits),

            new("App.Program.Main()", "App.ITeamWorkspace.WriteTextAsync(string)", DependencyKind.MethodCall),
            new("App.FileTeamWorkspace.WriteTextAsync(string)", "App.FileTeamWorkspace.WriteInternal()", DependencyKind.MethodCall),
            new("App.Program.Main()", "App.IFeedbackSink.SubmitAsync(string)", DependencyKind.MethodCall),
            new("App.Program.Main()", "App.BaseWorker.RunAsync()", DependencyKind.MethodCall)
        };

        var diRegs = new List<DiRegistration>
        {
            new("App.ITeamWorkspace", "App.FileTeamWorkspace", ServiceLifetimeKind.Singleton)
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            edges,
            new CodeGraphOptions
            {
                DiRegistrations = diRegs,
                MethodsIncluded = true
            }
        );
        var report = new DeadCodeAnalyzer().Analyze(graph, scope: NodeKind.Method, profile: "app");

        var deadIds = report.Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("App.FileTeamWorkspace.WriteTextAsync(string)", deadIds);
        Assert.DoesNotContain("App.FileTeamWorkspace.WriteInternal()", deadIds);
        Assert.DoesNotContain("App.NullFeedbackSink.App.IFeedbackSink.SubmitAsync(string)", deadIds);
        Assert.DoesNotContain("App.LiveWorker.RunAsync()", deadIds);

        // Unused interface method + its impl + override on unreachable type stay dead
        Assert.Contains("App.ITeamWorkspace.UnusedAsync()", deadIds);
        Assert.Contains("App.FileTeamWorkspace.UnusedAsync()", deadIds);
        Assert.Contains("App.DeadWorker.RunAsync()", deadIds);
    }

    [Fact]
    public void DeadCode_TestOnlySplit_SeparatesAndTogglesWithIncludeTestOnly()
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
            MakeType("App.TestOnlyHelper", "App", "App", metadata: new Dictionary<string, string> { ["referencedByTests"] = "true" }),
            MakeType("App.TestOnlyTransitiveHelper", "App", "App"),
            MakeType("App.TrulyDead", "App", "App")
        };

        var edges = new List<DependencyEdge>
        {
            new("App.TestOnlyHelper", "App.TestOnlyTransitiveHelper", DependencyKind.MethodCall)
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            edges,
            new CodeGraphOptions
            {
                ExcludedTestProjectCount = 1
            }
        );
        var analyzer = new DeadCodeAnalyzer();

        var excludedReport = analyzer.Analyze(graph, scope: NodeKind.Type, profile: "app", includeTestOnly: false);
        Assert.True(excludedReport.TestReferencesScanned);
        Assert.Equal(2, excludedReport.TestOnlyCount);
        Assert.NotNull(excludedReport.TestOnlyCandidates);
        Assert.Equal(["App.TestOnlyHelper", "App.TestOnlyTransitiveHelper"],
            excludedReport.TestOnlyCandidates!.Select(c => c.NodeId).OrderBy(x => x, StringComparer.Ordinal).ToArray());
        Assert.Single(excludedReport.Candidates);
        Assert.Equal("App.TrulyDead", excludedReport.Candidates[0].NodeId);

        var includedReport = analyzer.Analyze(graph, scope: NodeKind.Type, profile: "app", includeTestOnly: true);
        Assert.True(includedReport.TestReferencesScanned);
        Assert.Equal(2, includedReport.TestOnlyCount);
        Assert.Null(includedReport.TestOnlyCandidates);
        Assert.Equal(3, includedReport.Candidates.Count);
        var testOnlyCand = includedReport.Candidates.Single(c => c.NodeId == "App.TestOnlyHelper");
        Assert.Contains("test", testOnlyCand.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeadCode_AutoProfile_ExemptsReusableLibraryPublicApi_WhileKeepingExplicitAppStrict()
    {
        var nodes = new List<CodeNode>
        {
            new CodeNode(
                "proj:Host",
                "Host",
                "Host",
                NodeKind.Project,
                "Host")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }
            },
            new CodeNode(
                "proj:Sdk",
                "Sdk",
                "Sdk",
                NodeKind.Project,
                "Sdk")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }
            },
            new CodeNode(
                "proj:Internal",
                "Internal",
                "Internal",
                NodeKind.Project,
                "Internal")
            {
                Metadata = new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" }
            },

            MakeType("Host.Program", "Host", "Host", metadata: new Dictionary<string, string> { ["isEntryPointMain"] = "true", ["outputKind"] = "ConsoleApplication" }),
            MakeType("Sdk.PublicContract", "Sdk", "Sdk", accessibility: AccessibilityKind.Public,
                metadata: new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }),
            MakeType("Sdk.InternalDead", "Sdk", "Sdk", accessibility: AccessibilityKind.Internal,
                metadata: new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary", ["isReusableLibrary"] = "true" }),
            MakeType("Internal.UnusedService", "Internal", "Internal", accessibility: AccessibilityKind.Public,
                metadata: new Dictionary<string, string> { ["outputKind"] = "DynamicallyLinkedLibrary" })
        };

        var graph = new CodeGraph("C:/repo", nodes, []);
        var analyzer = new DeadCodeAnalyzer();

        var autoReport = analyzer.Analyze(graph, scope: NodeKind.Type, profile: "auto");
        Assert.Equal("app", autoReport.Profile);
        Assert.Contains("PublicReusableLibraryApi", autoReport.ActiveDetectors);
        var autoDead = autoReport.Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("Sdk.PublicContract", autoDead);
        Assert.Contains("Sdk.InternalDead", autoDead);
        Assert.Contains("Internal.UnusedService", autoDead);

        var explicitAppReport = analyzer.Analyze(graph, scope: NodeKind.Type, profile: "app");
        var explicitAppDead = explicitAppReport.Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Sdk.PublicContract", explicitAppDead);

        var strictReport = analyzer.Analyze(graph, scope: NodeKind.Type, profile: "strict");
        var strictDead = strictReport.Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Sdk.PublicContract", strictDead);
    }

    [Fact]
    public void EntryPointDetectors_RecognizeAutoMapperTagHelperAuthMiddlewareAndReqnroll()
    {
        var nodes = new List<CodeNode>
        {
            // Private nested AutoMapper.Profile
            MakeType("App.LookupDto", "App", "App"),
            MakeType("App.LookupDto.Mapping", "App", "App", accessibility: AccessibilityKind.Private,
                containingTypeId: "App.LookupDto",
                metadata: new Dictionary<string, string> { ["baseTypes"] = "AutoMapper.Profile" }),
            MakeMethod("App.LookupDto.Mapping", ".ctor", "App", "App", ".ctor()",
                metadata: new Dictionary<string, string> { ["methodKind"] = "Constructor" }),

            // ASP.NET Core TagHelper + [HtmlTargetElement]
            MakeType("App.Web.DisplayLabelTagHelper", "App.Web", "App",
                metadata: new Dictionary<string, string> { ["baseTypes"] = "Microsoft.AspNetCore.Razor.TagHelpers.TagHelper" }),
            MakeMethod("App.Web.DisplayLabelTagHelper", ".ctor", "App", "App.Web", ".ctor()",
                metadata: new Dictionary<string, string> { ["methodKind"] = "Constructor" }),
            MakeMethod("App.Web.DisplayLabelTagHelper", "ProcessAsync", "App", "App.Web", "ProcessAsync(TagHelperContext,TagHelperOutput)"),
            MakeType("App.Web.AttrOnlyTagHelper", "App.Web", "App",
                metadata: new Dictionary<string, string> { ["attributes"] = "HtmlTargetElementAttribute" }),

            // AuthenticationHandler<T>
            MakeType("App.Web.ApiKeyAuthHandler", "App.Web", "App",
                metadata: new Dictionary<string, string> { ["baseTypes"] = "Microsoft.AspNetCore.Authentication.AuthenticationHandler<ApiKeyOptions>" }),
            MakeMethod("App.Web.ApiKeyAuthHandler", "HandleAuthenticateAsync", "App", "App.Web", "HandleAuthenticateAsync()", AccessibilityKind.Protected),

            // Convention-based middleware (takes RequestDelegate)
            MakeType("App.Web.RequestTimingMiddleware", "App.Web", "App",
                metadata: new Dictionary<string, string> { ["ctorParamTypes"] = "Microsoft.AspNetCore.Http.RequestDelegate" }),
            MakeMethod("App.Web.RequestTimingMiddleware", ".ctor", "App", "App.Web", ".ctor(RequestDelegate)",
                metadata: new Dictionary<string, string> { ["methodKind"] = "Constructor" }),
            MakeMethod("App.Web.RequestTimingMiddleware", "InvokeAsync", "App", "App.Web", "InvokeAsync(HttpContext)"),
            MakeMethod("App.Web.RequestTimingMiddleware", "DeadPrivateHelper", "App", "App.Web", "DeadPrivateHelper()", AccessibilityKind.Private),

            // Reqnroll / SpecFlow [Binding] + step/hook attributes
            MakeType("App.Specs.OrderSteps", "App.Specs", "App",
                metadata: new Dictionary<string, string> { ["attributes"] = "Reqnroll.BindingAttribute" }),
            MakeMethod("App.Specs.OrderSteps", ".ctor", "App", "App.Specs", ".ctor()",
                metadata: new Dictionary<string, string> { ["methodKind"] = "Constructor" }),
            MakeMethod("App.Specs.OrderSteps", "GivenAnOrder", "App", "App.Specs", "GivenAnOrder()",
                metadata: new Dictionary<string, string> { ["attributes"] = "GivenAttribute" }),
            MakeMethod("App.Specs.OrderSteps", "BeforeAll", "App", "App.Specs", "BeforeAll()", isStatic: true,
                metadata: new Dictionary<string, string> { ["attributes"] = "BeforeTestRun" })
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            [],
            new CodeGraphOptions
            {
                MethodsIncluded = true
            }
        );
        var analyzer = new DeadCodeAnalyzer();

        var typeDead = analyzer.Analyze(graph, NodeKind.Type, profile: "app").Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("App.LookupDto.Mapping", typeDead);
        Assert.DoesNotContain("App.Web.DisplayLabelTagHelper", typeDead);
        Assert.DoesNotContain("App.Web.AttrOnlyTagHelper", typeDead);
        Assert.DoesNotContain("App.Web.ApiKeyAuthHandler", typeDead);
        Assert.DoesNotContain("App.Web.RequestTimingMiddleware", typeDead);
        Assert.DoesNotContain("App.Specs.OrderSteps", typeDead);

        var methodDead = analyzer.Analyze(graph, NodeKind.Method, profile: "app").Candidates.Select(c => c.NodeId).ToHashSet(StringComparer.Ordinal);
        Assert.DoesNotContain("App.LookupDto.Mapping..ctor()", methodDead);
        Assert.DoesNotContain("App.Web.DisplayLabelTagHelper..ctor()", methodDead);
        Assert.DoesNotContain("App.Web.DisplayLabelTagHelper.ProcessAsync(TagHelperContext,TagHelperOutput)", methodDead);
        Assert.DoesNotContain("App.Web.ApiKeyAuthHandler.HandleAuthenticateAsync()", methodDead);
        Assert.DoesNotContain("App.Web.RequestTimingMiddleware..ctor(RequestDelegate)", methodDead);
        Assert.DoesNotContain("App.Web.RequestTimingMiddleware.InvokeAsync(HttpContext)", methodDead);
        Assert.Contains("App.Web.RequestTimingMiddleware.DeadPrivateHelper()", methodDead);
        Assert.DoesNotContain("App.Specs.OrderSteps..ctor()", methodDead);
        Assert.DoesNotContain("App.Specs.OrderSteps.GivenAnOrder()", methodDead);
        Assert.DoesNotContain("App.Specs.OrderSteps.BeforeAll()", methodDead);
    }

    [Fact]
    public void DeadCode_NoFalseTestExclusionNoteWhenZeroExcluded_AndDisambiguatesDuplicateFqns()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("Dapper::Dapper.SqlMapper", "Dapper", "Dapper", fullName: "Dapper.SqlMapper"),
            MakeType("Dapper.StrongName::Dapper.SqlMapper", "Dapper", "Dapper.StrongName", fullName: "Dapper.SqlMapper")
        };

        var graph = new CodeGraph("C:/repo", nodes, []);
        var report = new DeadCodeAnalyzer().Analyze(graph, NodeKind.Type, profile: "app", testsExcluded: true);

        Assert.True(report.Note is null || !report.Note.Contains("Test projects are excluded by default", StringComparison.Ordinal));
        Assert.Equal(2, report.Candidates.Count);
        Assert.Contains(report.Candidates, c => c.FullName == "Dapper::Dapper.SqlMapper" && c.ProjectName == "Dapper");
        Assert.Contains(report.Candidates, c => c.FullName == "Dapper.StrongName::Dapper.SqlMapper" && c.ProjectName == "Dapper.StrongName");
    }

    [Fact]
    public void CycleDetector_ParentChildDagSuppression_ShortestNonParentChildPath_AndNestedTypeSuppression()
    {
        // 1. Hub-root composition SCC with one-way sibling edge -> DAG minus ancestor-descendant -> suppressed
        var hubNodes = new List<CodeNode>
        {
            MakeType("Server.App", "Server", "Server"),
            MakeType("Server.Hosting.Host", "Server.Hosting", "Server"),
            MakeType("Server.Endpoints.Api", "Server.Endpoints", "Server")
        };
        var hubEdges = new List<DependencyEdge>
        {
            new("Server.App", "Server.Hosting.Host", DependencyKind.MethodCall),
            new("Server.Hosting.Host", "Server.Endpoints.Api", DependencyKind.MethodCall),
            new("Server.Endpoints.Api", "Server.App", DependencyKind.MethodCall)
        };
        var hubGraph = new CodeGraph("C:/repo", hubNodes, hubEdges);
        var (hubKept, hubSuppressed) = CycleDetector.FindCyclesWithSuppression(hubGraph, NodeKind.Namespace);
        Assert.Empty(hubKept);
        Assert.Equal(1, hubSuppressed["parent_child"]);

        // 2. Shell SCC containing BOTH Shell <-> Shell.Commands AND real sibling Shell.Screens <-> Shell.ViewModels
        var shellNodes = new List<CodeNode>
        {
            MakeType("Shell.App", "Shell", "Shell"),
            MakeType("Shell.Commands.Cmd", "Shell.Commands", "Shell"),
            MakeType("Shell.Screens.Main", "Shell.Screens", "Shell"),
            MakeType("Shell.ViewModels.MainVm", "Shell.ViewModels", "Shell")
        };
        var shellEdges = new List<DependencyEdge>
        {
            new("Shell.App", "Shell.Commands.Cmd", DependencyKind.MethodCall),
            new("Shell.Commands.Cmd", "Shell.App", DependencyKind.MethodCall),
            new("Shell.App", "Shell.Screens.Main", DependencyKind.MethodCall),
            new("Shell.Screens.Main", "Shell.ViewModels.MainVm", DependencyKind.FieldOrProperty),
            new("Shell.ViewModels.MainVm", "Shell.Screens.Main", DependencyKind.FieldOrProperty),
            new("Shell.ViewModels.MainVm", "Shell.App", DependencyKind.MethodCall)
        };
        var shellGraph = new CodeGraph("C:/repo", shellNodes, shellEdges);
        var (shellKept, _) = CycleDetector.FindCyclesWithSuppression(shellGraph, NodeKind.Namespace);
        Assert.Single(shellKept);
        Assert.Equal(["Shell.Screens", "Shell.ViewModels", "Shell.Screens"], shellKept[0].CyclePath);

        // 3. Cross-root cycle A -> A.Sub -> B -> B.Sub -> A must NEVER be suppressed
        var crossNodes = new List<CodeNode>
        {
            MakeType("A.T", "A", "P"),
            MakeType("A.Sub.T", "A.Sub", "P"),
            MakeType("B.T", "B", "P"),
            MakeType("B.Sub.T", "B.Sub", "P")
        };
        var crossEdges = new List<DependencyEdge>
        {
            new("A.T", "A.Sub.T", DependencyKind.MethodCall),
            new("A.Sub.T", "B.T", DependencyKind.MethodCall),
            new("B.T", "B.Sub.T", DependencyKind.MethodCall),
            new("B.Sub.T", "A.T", DependencyKind.MethodCall)
        };
        var (crossKept, crossSuppressed) = CycleDetector.FindCyclesWithSuppression(new CodeGraph("C:/repo", crossNodes, crossEdges), NodeKind.Namespace);
        Assert.Single(crossKept);
        Assert.Empty(crossSuppressed);

        // 4. Shortest cycle path across ALL nodes in a 7-ns SCC finds the 2-ns cycle Z1 <-> Z2
        var chainNodes = new List<CodeNode>
        {
            MakeType("A0.T", "A0", "P"),
            MakeType("A1.T", "A1", "P"),
            MakeType("A2.T", "A2", "P"),
            MakeType("A3.T", "A3", "P"),
            MakeType("A4.T", "A4", "P"),
            MakeType("Z1.T", "Z1", "P"),
            MakeType("Z2.T", "Z2", "P")
        };
        var chainEdges = new List<DependencyEdge>
        {
            new("A0.T", "A1.T", DependencyKind.MethodCall),
            new("A1.T", "A2.T", DependencyKind.MethodCall),
            new("A2.T", "A3.T", DependencyKind.MethodCall),
            new("A3.T", "A4.T", DependencyKind.MethodCall),
            new("A4.T", "Z1.T", DependencyKind.MethodCall),
            new("Z1.T", "Z2.T", DependencyKind.MethodCall),
            new("Z2.T", "Z1.T", DependencyKind.MethodCall),
            new("Z2.T", "A0.T", DependencyKind.MethodCall)
        };
        var chainCycles = CycleDetector.FindCycles(new CodeGraph("C:/repo", chainNodes, chainEdges), NodeKind.Namespace);
        Assert.Single(chainCycles);
        Assert.Equal(["Z1", "Z2", "Z1"], chainCycles[0].CyclePath);

        // 5. Type-scope pure enclosing<->nested cycle suppressed by default under "nested_type", opt-in via includeParentChild
        var nestedNodes = new List<CodeNode>
        {
            MakeType("Wpf.NativeMethods", "Wpf", "Wpf"),
            MakeType("Wpf.NativeMethods.MonitorInfo", "Wpf", "Wpf", TypeKind.Struct, containingTypeId: "Wpf.NativeMethods")
        };
        var nestedEdges = new List<DependencyEdge>
        {
            new("Wpf.NativeMethods", "Wpf.NativeMethods.MonitorInfo", DependencyKind.Parameter),
            new("Wpf.NativeMethods.MonitorInfo", "Wpf.NativeMethods", DependencyKind.TypeReference)
        };
        var nestedGraph = new CodeGraph("C:/repo", nestedNodes, nestedEdges);
        Assert.Empty(CycleDetector.FindCycles(nestedGraph, NodeKind.Type));
        Assert.Single(CycleDetector.FindCycles(nestedGraph, NodeKind.Type, includeParentChild: true));

        var (typeKept, typeSuppressed) = CycleDetector.FindCyclesWithSuppression(nestedGraph, NodeKind.Type, includeParentChild: false);
        Assert.Empty(typeKept);
        Assert.Equal(1, typeSuppressed["nested_type"]);
    }

    [Fact]
    public void DiGraphAnalyzer_PopulatesCrossProjectMetadata_AndSupportsSameProjectOnly()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("Core.IOrderStore", "Core", "MyApp.Core", TypeKind.Interface, isAbstract: true),
            MakeType("Infra.SqlOrderStore", "Infra", "MyApp.Infra"),
            MakeType("Core.IClock", "Core", "MyApp.Core", TypeKind.Interface, isAbstract: true),
            MakeType("Core.SystemClock", "Core", "MyApp.Core")
        };
        var edges = new List<DependencyEdge>
        {
            new("Infra.SqlOrderStore", "Core.IOrderStore", DependencyKind.Implements),
            new("Core.SystemClock", "Core.IClock", DependencyKind.Implements)
        };
        var graph = new CodeGraph("C:/repo", nodes, edges);

        var full = DiGraphAnalyzer.Analyze(graph);
        Assert.Equal(2, full.SingleImplementationCount);

        var cross = full.SingleImplementationInterfaces.Single(x => x.InterfaceTypeId == "Core.IOrderStore");
        Assert.True(cross.IsCrossProject);
        Assert.Equal("MyApp.Core", cross.InterfaceProjectName);
        Assert.Equal("MyApp.Infra", cross.ImplementationProjectName);

        var same = full.SingleImplementationInterfaces.Single(x => x.InterfaceTypeId == "Core.IClock");
        Assert.False(same.IsCrossProject);
        Assert.Equal("MyApp.Core", same.InterfaceProjectName);
        Assert.Equal("MyApp.Core", same.ImplementationProjectName);

        var filtered = DiGraphAnalyzer.Analyze(graph, sameProjectOnly: true);
        Assert.Single(filtered.SingleImplementationInterfaces);
        Assert.Equal("Core.IClock", filtered.SingleImplementationInterfaces[0].InterfaceTypeId);
    }

    [Fact]
    public void ImpactAnalyzer_PopulatesTopDirectDependentsAndAdapterNeutralNote()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("App.CoreService", "App", "App"),
            MakeType("App.DiRegistrar", "App", "App", isStatic: true)
        };
        var edges = new List<DependencyEdge>
        {
            new("App.DiRegistrar", "App.CoreService", DependencyKind.GenericArgument)
        };
        for (var i = 1; i <= 8; i++)
        {
            var consumerId = $"App.Consumer{i:D2}";
            nodes.Add(MakeType(consumerId, "App", "App"));
            edges.Add(new(consumerId, "App.CoreService", DependencyKind.MethodCall));
        }

        var regs = new List<DiRegistration>
        {
            new("App.CoreService", "App.CoreService", ServiceLifetimeKind.Singleton, RegisteredByTypeId: "App.DiRegistrar")
        };

        var graph = new CodeGraph(
            "C:/repo",
            nodes,
            edges,
            new CodeGraphOptions
            {
                DiRegistrations = regs
            }
        );
        var result = ImpactAnalyzer.Analyze(graph, nodes[0], maxItems: 3);

        Assert.True(result.Truncated);
        Assert.NotNull(result.TopDirectDependents);
        Assert.Equal(5, result.TopDirectDependents!.Count);
        Assert.Equal(
            ["App.Consumer01", "App.Consumer02", "App.Consumer03", "App.Consumer04", "App.Consumer05"],
            result.TopDirectDependents.Select(d => d.NodeId).ToArray());

        Assert.NotNull(result.Note);
        Assert.Contains("excluded by default", result.Note!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("excludeRegistrations:", result.Note!, StringComparison.Ordinal);
    }

    [Fact]
    public void MetricsEngine_PopulatesPeakMethods_MethodSummaries_AndLcom4Clusters()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("App.GodClass", "App", "App", lcom4: 2, cc: 35, cog: 40,
                metadata: new Dictionary<string, string> { ["maxMethodComplexity"] = "20", ["maxMethodCognitiveComplexity"] = "28" }),
            MakeMethod("App.GodClass", ".ctor", "App", "App", ".ctor()", cc: 1, cog: 0, lines: 3,
                metadata: new Dictionary<string, string> { ["methodKind"] = "Constructor" }),
            MakeMethod("App.GodClass", "ParseOrders", "App", "App", "ParseOrders()", cc: 20, cog: 12, lines: 45,
                metadata: new Dictionary<string, string> { ["accessedFields"] = "_orders" }),
            MakeMethod("App.GodClass", "ValidateOrders", "App", "App", "ValidateOrders()", cc: 5, cog: 4, lines: 15,
                metadata: new Dictionary<string, string> { ["accessedFields"] = "_orders" }),
            MakeMethod("App.GodClass", "RenderReport", "App", "App", "RenderReport()", cc: 10, cog: 28, lines: 60),
            MakeMethod("App.GodClass", "FormatHeader", "App", "App", "FormatHeader()", cc: 2, cog: 1, lines: 8),
            MakeMethod("App.GodClass", "StaticUtility", "App", "App", "StaticUtility()", isStatic: true, cc: 1, cog: 0, lines: 4)
        };
        var edges = new List<DependencyEdge>
        {
            new("App.GodClass.RenderReport()", "App.GodClass.FormatHeader()", DependencyKind.MethodCall)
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

        var metrics = new MetricsEngine().CalculateTypeMetrics(graph)["App.GodClass"];
        Assert.Equal("ParseOrders", metrics.PeakComplexityMethodName);
        Assert.Equal("RenderReport", metrics.PeakCognitiveMethodName);

        var summaries = MetricsEngine.GetTypeMethodSummaries(graph, "App.GodClass", maxMethods: 3);
        Assert.Equal(3, summaries.Count);
        Assert.Equal("RenderReport", summaries[0].Name);
        Assert.Equal("ParseOrders", summaries[1].Name);
        Assert.Equal("ValidateOrders", summaries[2].Name);

        var clusters = MetricsEngine.ComputeLcom4Clusters(graph, "App.GodClass");
        Assert.Equal(2, clusters.Count);
        Assert.Equal(["FormatHeader", "RenderReport"], clusters[0]);
        Assert.Equal(["ParseOrders", "ValidateOrders"], clusters[1]);
    }

    [Fact]
    public void GraphVisualizer_ClustersByProject_OmitsGlobal_AndRanksByTotalDegree()
    {
        var nodes = new List<CodeNode>
        {
            MakeType("(global).Program", "(global)", "App.Host"),
            MakeType("ZCore.Entity", "ZCore", "App.Core"),
            MakeType("A1.C1", "A1", "App.FeatureA"),
            MakeType("A2.C2", "A2", "App.FeatureA"),
            MakeType("A3.C3", "A3", "App.FeatureB"),
            MakeType("A4.C4", "A4", "App.FeatureB")
        };
        var edges = new List<DependencyEdge>
        {
            new("A1.C1", "ZCore.Entity", DependencyKind.MethodCall),
            new("A2.C2", "ZCore.Entity", DependencyKind.MethodCall),
            new("A3.C3", "ZCore.Entity", DependencyKind.MethodCall),
            new("A4.C4", "ZCore.Entity", DependencyKind.MethodCall)
        };
        var graph = new CodeGraph("C:/repo", nodes, edges);

        var mermaid = GraphVisualizer.ExportMermaid(graph, NodeKind.Namespace, maxNodes: 3);
        Assert.DoesNotContain("(global)", mermaid);
        Assert.Contains("ZCore", mermaid); // High in-degree core namespace kept despite Z* name!
        Assert.Contains("subgraph P1[\"App.Core\"]", mermaid);
        Assert.Contains("subgraph P2[\"App.FeatureA\"]", mermaid);

        var dot = GraphVisualizer.ExportDot(graph, NodeKind.Namespace, maxNodes: 3);
        Assert.DoesNotContain("(global)", dot);
        Assert.Contains("subgraph cluster_1", dot);
        Assert.Contains("label=\"App.Core\"", dot);

        var globalIncluded = GraphVisualizer.ExportMermaid(graph, NodeKind.Namespace, filterPattern: "(global)");
        Assert.Contains("(global)", globalIncluded);
    }

    [Fact]
    public void PluginLoader_DiscoverPluginsDirectory_IgnoresEmptyDirectory()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"archlens-plugin-empty-{Guid.NewGuid():N}");
        var pluginsDir = Path.Combine(tempRoot, ".archlens", "plugins");
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(Path.Combine(tempRoot, ".git"));
        try
        {
            // Empty directory -> null
            Assert.Null(PluginLoader.DiscoverPluginsDirectory(tempRoot));

            // Non-DLL file only -> still null
            File.WriteAllText(Path.Combine(pluginsDir, "README.md"), "empty");
            Assert.Null(PluginLoader.DiscoverPluginsDirectory(tempRoot));

            // Actual plugin DLL present -> discovered!
            File.WriteAllText(Path.Combine(pluginsDir, "MyRulePlugin.dll"), "placeholder");
            Assert.Equal(pluginsDir, PluginLoader.DiscoverPluginsDirectory(tempRoot));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

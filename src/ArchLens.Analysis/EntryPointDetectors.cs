using ArchLens.Model;

namespace ArchLens.Analysis;

/// <summary>
/// Built-in entry point detectors used by dead-code reachability analysis.
/// </summary>
public static class EntryPointDetectors
{
    public static IReadOnlyList<IEntryPointDetector> CreateBuiltIn(
        bool treatPublicApiAsEntryPoint = true,
        bool includeDiRegistrations = true,
        bool treatReusableLibraryPublicApiAsEntryPoint = false)
    {
        var detectors = new List<IEntryPointDetector>
        {
            new ProgramMainEntryPointDetector(),
            new UiFrameworkEntryPointDetector(),
            new AspNetEntryPointDetector(),
            new EfCoreAndFrameworkEntryPointDetector(),
            new MessagingHandlerEntryPointDetector(),
            new TestFrameworkEntryPointDetector(),
            new TestSupportProjectEntryPointDetector()
        };

        if (includeDiRegistrations)
        {
            detectors.Add(new DiRegistrationEntryPointDetector());
        }

        if (treatPublicApiAsEntryPoint)
        {
            detectors.Add(new PublicApiEntryPointDetector(reusableLibrariesOnly: false));
        }
        else if (treatReusableLibraryPublicApiAsEntryPoint)
        {
            detectors.Add(new PublicApiEntryPointDetector(reusableLibrariesOnly: true));
        }

        return detectors;
    }

    internal static bool HasMetadataFlag(CodeNode node, string key) =>
        EntryPointDetectorHelpers.HasMetadataFlag(node, key);

    internal static IEnumerable<string> SplitMetadataList(CodeNode node, string key) =>
        EntryPointDetectorHelpers.SplitMetadataList(node, key);

    internal static bool HasAnyAttribute(CodeNode node, IReadOnlySet<string> attributeNames) =>
        EntryPointDetectorHelpers.HasAnyAttribute(node, attributeNames);

    internal static bool HasAnyBaseTypeContaining(CodeNode node, IReadOnlyList<string> patterns) =>
        EntryPointDetectorHelpers.HasAnyBaseTypeContaining(node, patterns);

    internal static bool HasAnyBaseTypeOrEdgeContaining(CodeNode node, CodeGraph graph, IReadOnlyList<string> patterns) =>
        EntryPointDetectorHelpers.HasAnyBaseTypeOrEdgeContaining(node, graph, patterns);
}

internal static class EntryPointDetectorHelpers
{
    internal static bool HasMetadataFlag(CodeNode node, string key) =>
        node.Metadata is not null &&
        node.Metadata.TryGetValue(key, out var val) &&
        val.Equals("true", StringComparison.OrdinalIgnoreCase);

    internal static IEnumerable<string> SplitMetadataList(CodeNode node, string key)
    {
        if (node.Metadata is null || !node.Metadata.TryGetValue(key, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        // Semicolon delimiter is used for type lists (baseTypes, ctorParamTypes) to preserve multi-param generics.
        // Fall back to comma splitting when semicolons are absent and no generic angle brackets are present.
        var delimiter = raw.Contains(';', StringComparison.Ordinal) || raw.Contains('<', StringComparison.Ordinal)
            ? ';'
            : ',';

        return raw.Split(delimiter, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    internal static bool HasAnyAttribute(CodeNode node, IReadOnlySet<string> attributeNames) =>
        SplitMetadataList(node, MetadataKeys.Attributes).Any(a =>
        {
            if (attributeNames.Contains(a) ||
                (a.EndsWith("Attribute", StringComparison.Ordinal) && attributeNames.Contains(a[..^"Attribute".Length])))
            {
                return true;
            }

            var lastDot = a.LastIndexOf('.');
            if (lastDot >= 0 && lastDot + 1 < a.Length)
            {
                var simple = a[(lastDot + 1)..];
                return attributeNames.Contains(simple) ||
                       (simple.EndsWith("Attribute", StringComparison.Ordinal) && attributeNames.Contains(simple[..^"Attribute".Length]));
            }

            return false;
        });

    internal static bool HasAnyBaseTypeContaining(CodeNode node, IReadOnlyList<string> patterns) =>
        SplitMetadataList(node, MetadataKeys.BaseTypes).Any(bt =>
            patterns.Any(p => bt.Contains(p, StringComparison.OrdinalIgnoreCase)));

    internal static bool HasAnyBaseTypeOrEdgeContaining(CodeNode node, CodeGraph graph, IReadOnlyList<string> patterns)
    {
        if (HasAnyBaseTypeContaining(node, patterns))
        {
            return true;
        }

        foreach (var edge in graph.GetOutgoing(node.Id))
        {
            if (edge.Kind is not (DependencyKind.Inherits or DependencyKind.Implements))
            {
                continue;
            }

            if (patterns.Any(p => edge.ToId.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed class ProgramMainEntryPointDetector : IEntryPointDetector
{
    public string Name => "ProgramMain";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsEntryPointMain))
        {
            return true;
        }

        if (node.Kind == NodeKind.Method)
        {
            return IsEntryPointMethod(node, graph);
        }

        if (node.Kind == NodeKind.Type)
        {
            return node.Name is "Program" or "Startup";
        }

        return false;
    }

    private static bool IsEntryPointMethod(CodeNode node, CodeGraph graph)
    {
        if (IsMainMethod(node))
        {
            return true;
        }

        if (node.ContainingTypeId is not null &&
            graph.FindNode(node.ContainingTypeId) is { Name: "Startup" } &&
            (node.Name is "Configure" or "ConfigureServices" ||
             node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor"))
        {
            return true;
        }

        return false;
    }

    private static bool IsMainMethod(CodeNode node)
    {
        var outputKind = node.Metadata?.GetValueOrDefault(MetadataKeys.OutputKind);
        var isLibrary = string.Equals(outputKind, "DynamicallyLinkedLibrary", StringComparison.OrdinalIgnoreCase);
        return !isLibrary &&
               node.IsStatic &&
               (node.Name.Equals("Main", StringComparison.Ordinal) || node.Name.Equals("<Main>$", StringComparison.Ordinal));
    }
}

public sealed class UiFrameworkEntryPointDetector : IEntryPointDetector
{
    private static readonly string[] UiApplicationBaseTypes =
    [
        "System.Windows.Application",
        "Avalonia.Application",
        "Microsoft.Maui.Controls.Application",
        "Microsoft.UI.Xaml.Application",
        "Windows.UI.Xaml.Application",
        "System.Windows.Forms.ApplicationContext",
        "Microsoft.AspNetCore.Components.LayoutComponentBase"
    ];

    private static readonly string[] UiWindowBaseTypes =
    [
        "System.Windows.Window",
        "Avalonia.Controls.Window",
        "Microsoft.UI.Xaml.Window",
        "System.Windows.Forms.Form"
    ];

    private static readonly HashSet<string> UiLifecycleMethods = new(StringComparer.Ordinal)
    {
        "InitializeComponent", "OnStartup", "OnExit", "OnFrameworkInitializationCompleted",
        "CreateWindow", "BuildAvaloniaApp", "OnLaunched"
    };

    public string Name => "UiFrameworks";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsUiEntryPoint))
        {
            return true;
        }

        if (node.Kind == NodeKind.Type)
        {
            if (EntryPointDetectorHelpers.HasAnyBaseTypeContaining(node, UiApplicationBaseTypes))
            {
                return true;
            }

            // Fallback when XAML StartupUri wasn't scanned (e.g. IL backend or synthetic graph):
            // MainWindow / AppShell in a WindowsApplication / UI app is a standard startup entry point.
            if (node.Name is "MainWindow" or "AppShell" &&
                EntryPointDetectorHelpers.HasAnyBaseTypeContaining(node, UiWindowBaseTypes))
            {
                return true;
            }

            return false;
        }

        if (node.Kind == NodeKind.Method &&
            node.ContainingTypeId is not null &&
            graph.FindNode(node.ContainingTypeId) is { } parent &&
            IsEntryPoint(parent, graph))
        {
            return node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor" ||
                   UiLifecycleMethods.Contains(node.Name);
        }

        return false;
    }
}

public sealed class AspNetEntryPointDetector : IEntryPointDetector
{
    private static readonly HashSet<string> ControllerTypeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApiController", "Controller", "Route"
    };

    private static readonly HashSet<string> McpTypeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "McpServerToolType", "McpServerPromptType", "McpServerResourceType"
    };

    private static readonly HashSet<string> EndpointMethodAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "HttpGet", "HttpPost", "HttpPut", "HttpDelete", "HttpPatch", "HttpHead", "HttpOptions",
        "AcceptVerbs", "Route", "McpServerTool", "McpServerPrompt", "McpServerResource"
    };

    private static readonly HashSet<string> TagHelperTypeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "HtmlTargetElement"
    };

    private static readonly string[] WebBaseTypes =
    [
        "ControllerBase", "Microsoft.AspNetCore.Mvc.Controller", "PageModel",
        "Microsoft.AspNetCore.Mvc.ViewComponent", "ViewComponent",
        "Microsoft.AspNetCore.SignalR.Hub",
        "Microsoft.AspNetCore.Razor.TagHelpers.TagHelper", "Microsoft.AspNetCore.Razor.TagHelpers.ITagHelper",
        "ITagHelper", "TagHelper",
        "Microsoft.AspNetCore.Authentication.AuthenticationHandler", "AuthenticationHandler<",
        "SignInAuthenticationHandler<", "RemoteAuthenticationHandler<",
        "Microsoft.AspNetCore.Authentication.IAuthenticationHandler", "IAuthenticationHandler",
        "IMiddleware", "IAsyncActionFilter", "IActionFilter", "IExceptionFilter",
        "IExceptionHandler", "Microsoft.AspNetCore.Diagnostics.IExceptionHandler",
        "FastEndpoints.Endpoint", "FastEndpoints.EndpointWithoutRequest", "FastEndpoints.IEndpoint",
        "FastEndpoints.Validator", "FastEndpoints.Mapper",
        "MinimalApi.Endpoint.IEndpoint", "Ardalis.ApiEndpoints.EndpointBase",
        "FluentValidation.AbstractValidator", "FluentValidation.IValidator",
        "Microsoft.Extensions.Diagnostics.HealthChecks.IHealthCheck", "IHealthCheck"
    ];

    private static readonly HashSet<string> NonActionAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "NonActionAttribute", "NonAction"
    };

    private static readonly HashSet<string> FrameworkLifecycleMethods = new(StringComparer.Ordinal)
    {
        "Invoke", "InvokeAsync", "TryHandleAsync", "ExecuteAsync", "StartAsync", "StopAsync",
        "Configure", "HandleAsync", "CheckHealthAsync", "AddRoute", "FromEntity", "ToEntity",
        "Process", "ProcessAsync", "Init",
        "HandleAuthenticateAsync", "HandleChallengeAsync", "HandleForbiddenAsync", "InitializeAsync"
    };

    public string Name => "AspNetEndpoints";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsMinimalApiHandler))
        {
            return true;
        }

        if (node.Kind == NodeKind.Type)
        {
            return IsWebFrameworkType(node, graph) ||
                   EntryPointDetectorHelpers.HasAnyAttribute(node, McpTypeAttributes) ||
                   IsConventionMiddleware(node, graph);
        }

        if (node.Kind == NodeKind.Method)
        {
            return IsEntryPointMethod(node, graph);
        }

        return false;
    }

    private static bool IsEntryPointMethod(CodeNode node, CodeGraph graph)
    {
        if (EntryPointDetectorHelpers.HasAnyAttribute(node, NonActionAttributes))
        {
            return false;
        }

        if (EntryPointDetectorHelpers.HasAnyAttribute(node, EndpointMethodAttributes))
        {
            return true;
        }

        if (node.ContainingTypeId is null ||
            graph.FindNode(node.ContainingTypeId) is not { } parent)
        {
            return false;
        }

        return IsEntryPointMethodOfType(node, parent, graph);
    }

    private static bool IsEntryPointMethodOfType(CodeNode node, CodeNode parent, CodeGraph graph)
    {
        if (IsWebFrameworkType(parent, graph))
        {
            return node.Accessibility == AccessibilityKind.Public ||
                   IsConstructor(node) ||
                   FrameworkLifecycleMethods.Contains(node.Name);
        }

        if (IsConventionMiddleware(parent, graph))
        {
            return IsConstructor(node) ||
                   node.Name is "Invoke" or "InvokeAsync";
        }

        if (EntryPointDetectorHelpers.HasAnyAttribute(parent, McpTypeAttributes) && IsConstructor(node))
        {
            return true;
        }

        return EntryPointDetectorHelpers.HasMetadataFlag(parent, MetadataKeys.IsMinimalApiHandler) &&
               (IsConstructor(node) || FrameworkLifecycleMethods.Contains(node.Name));
    }

    private static bool IsConstructor(CodeNode node) =>
        node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor";

    private static bool IsWebFrameworkType(CodeNode node, CodeGraph graph) =>
        node.Kind == NodeKind.Type &&
        (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.HasEndpointMethods) ||
         EntryPointDetectorHelpers.HasAnyAttribute(node, ControllerTypeAttributes) ||
         EntryPointDetectorHelpers.HasAnyAttribute(node, TagHelperTypeAttributes) ||
         EntryPointDetectorHelpers.HasAnyBaseTypeOrEdgeContaining(node, graph, WebBaseTypes) ||
         (node.TypeKind == TypeKind.Class && node.Name.EndsWith("Controller", StringComparison.Ordinal) && node.Accessibility == AccessibilityKind.Public));

    private static bool IsConventionMiddleware(CodeNode node, CodeGraph graph)
    {
        if (node.Kind != NodeKind.Type || node.TypeKind != TypeKind.Class || node.IsAbstract)
        {
            return false;
        }

        if (HasRequestDelegateConstructorParameter(node))
        {
            return true;
        }

        foreach (var edge in graph.GetOutgoing(node.Id))
        {
            if (edge.Kind == DependencyKind.Parameter &&
                edge.ToId.EndsWith("RequestDelegate", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return HasMiddlewareInvokeMethod(node, graph);
    }

    private static bool HasRequestDelegateConstructorParameter(CodeNode node)
    {
        if (node.Metadata is null)
        {
            return false;
        }

        if (node.Metadata.TryGetValue(MetadataKeys.CtorParamTypes, out var ctorParams) &&
            ctorParams.Contains("RequestDelegate", StringComparison.Ordinal))
        {
            return true;
        }

        return node.Metadata.TryGetValue(MetadataKeys.CtorParamSets, out var ctorSets) &&
               ctorSets.Contains("RequestDelegate", StringComparison.Ordinal);
    }

    private static bool HasMiddlewareInvokeMethod(CodeNode node, CodeGraph graph) =>
        node.Name.EndsWith("Middleware", StringComparison.Ordinal) &&
        graph.GetNodes(NodeKind.Method).Any(m =>
            string.Equals(m.ContainingTypeId, node.Id, StringComparison.Ordinal) &&
            m.Name is "Invoke" or "InvokeAsync");
}

public sealed class EfCoreAndFrameworkEntryPointDetector : IEntryPointDetector
{
    private static readonly string[] FrameworkBaseTypes =
    [
        "IEntityTypeConfiguration<",
        "IDesignTimeDbContextFactory<",
        "Microsoft.EntityFrameworkCore.Migrations.Migration",
        "Microsoft.EntityFrameworkCore.Infrastructure.ModelSnapshot",
        "JsonSerializerContext",
        "Microsoft.CodeAnalysis.IIncrementalGenerator",
        "Microsoft.CodeAnalysis.ISourceGenerator",
        "Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer",
        "Microsoft.CodeAnalysis.CodeFixes.CodeFixProvider",
        "Microsoft.CodeAnalysis.CodeRefactorings.CodeRefactoringProvider"
    ];

    private static readonly HashSet<string> FrameworkTypeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "EfCoreConverter", "EfCoreConverterAttribute",
        "Generator", "GeneratorAttribute",
        "DiagnosticAnalyzer", "DiagnosticAnalyzerAttribute",
        "ExportCodeFixProvider", "ExportCodeFixProviderAttribute",
        "ExportCodeRefactoringProvider", "ExportCodeRefactoringProviderAttribute"
    };

    private static readonly HashSet<string> RuntimeEntryMethodAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ModuleInitializer", "ModuleInitializerAttribute",
        "UnmanagedCallersOnly", "UnmanagedCallersOnlyAttribute"
    };

    private static readonly HashSet<string> FrameworkMethods = new(StringComparer.Ordinal)
    {
        "Configure", "CreateDbContext", "Up", "Down", "BuildTargetModel",
        "Initialize", "Execute", "RegisterCodeFixesAsync", "ComputeRefactoringsAsync"
    };

    private static readonly HashSet<string> SerializerConstructorAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "JsonConstructor", "ActivatorUtilitiesConstructor", "SerializationConstructor"
    };

    private static readonly HashSet<string> CompilerPolyfillTypes = new(StringComparer.Ordinal)
    {
        // System.Runtime.CompilerServices
        "System.Runtime.CompilerServices.IsExternalInit",
        "System.Runtime.CompilerServices.RequiredMemberAttribute",
        "System.Runtime.CompilerServices.CompilerFeatureRequiredAttribute",
        "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute",
        "System.Runtime.CompilerServices.ModuleInitializerAttribute",
        "System.Runtime.CompilerServices.SkipLocalsInitAttribute",
        "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute",
        "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute",
        "System.Runtime.CompilerServices.CollectionBuilderAttribute",
        "System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute",
        "System.Runtime.CompilerServices.DisableRuntimeMarshallingAttribute",
        "System.Runtime.CompilerServices.UnsafeAccessorAttribute",
        "System.Runtime.CompilerServices.UnsafeAccessorKind",
        "System.Runtime.CompilerServices.ParamCollectionAttribute",
        "System.Runtime.CompilerServices.RefSafetyRulesAttribute",
        "System.Runtime.CompilerServices.ScopedRefAttribute",
        "System.Runtime.CompilerServices.RuntimeFeature",
        "System.Runtime.CompilerServices.TupleElementNamesAttribute",
        "System.Runtime.CompilerServices.NullableAttribute",
        "System.Runtime.CompilerServices.NullableContextAttribute",
        "System.Runtime.CompilerServices.NullablePublicOnlyAttribute",
        // System.Diagnostics.CodeAnalysis
        "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute",
        "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute",
        "System.Diagnostics.CodeAnalysis.DoesNotReturnAttribute",
        "System.Diagnostics.CodeAnalysis.DoesNotReturnIfAttribute",
        "System.Diagnostics.CodeAnalysis.MaybeNullAttribute",
        "System.Diagnostics.CodeAnalysis.MaybeNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute",
        "System.Diagnostics.CodeAnalysis.NotNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.MemberNotNullAttribute",
        "System.Diagnostics.CodeAnalysis.MemberNotNullWhenAttribute",
        "System.Diagnostics.CodeAnalysis.AllowNullAttribute",
        "System.Diagnostics.CodeAnalysis.DisallowNullAttribute",
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute",
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes",
        "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute",
        "System.Diagnostics.CodeAnalysis.RequiresDynamicCodeAttribute",
        "System.Diagnostics.CodeAnalysis.RequiresAssemblyFilesAttribute",
        "System.Diagnostics.CodeAnalysis.StringSyntaxAttribute",
        "System.Diagnostics.CodeAnalysis.ExperimentalAttribute",
        "System.Diagnostics.CodeAnalysis.ConstantExpectedAttribute",
        // System downlevel language polyfills
        "System.Index",
        "System.Range",
        "System.HashCode"
    };

    public string Name => "EfCoreAndFramework";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (node.Kind == NodeKind.Type)
        {
            return IsTypeEntryPoint(node, graph);
        }

        if (node.Kind == NodeKind.Method)
        {
            return IsMethodEntryPoint(node, graph);
        }

        return false;
    }

    private bool IsTypeEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (IsCompilerPolyfillType(node) ||
            EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsMigration) ||
            EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsJsonSerializerContext) ||
            EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.ReferencedByAssemblyAttribute) ||
            EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.ReferencedByRazorView) ||
            EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.CalledByGeneratedCode) ||
            EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.HasRuntimeEntryMethods) ||
            EntryPointDetectorHelpers.HasAnyAttribute(node, FrameworkTypeAttributes) ||
            EntryPointDetectorHelpers.HasAnyBaseTypeOrEdgeContaining(node, graph, FrameworkBaseTypes) ||
            IsAutoMapperProfile(node, graph))
        {
            return true;
        }

        return HasRuntimeEntryMethod(node, graph);
    }

    private static bool HasRuntimeEntryMethod(CodeNode typeNode, CodeGraph graph) =>
        graph.GetNodes(NodeKind.Method)
            .Any(m => string.Equals(m.ContainingTypeId, typeNode.Id, StringComparison.Ordinal) &&
                      EntryPointDetectorHelpers.HasAnyAttribute(m, RuntimeEntryMethodAttributes));

    private bool IsMethodEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (IsDirectRuntimeEntryMethod(node) || IsSerializerConstructor(node))
        {
            return true;
        }

        if (node.ContainingTypeId is null ||
            graph.FindNode(node.ContainingTypeId) is not { } parent ||
            !IsEntryPoint(parent, graph))
        {
            return false;
        }

        if (IsCompilerPolyfillType(parent))
        {
            return true;
        }

        return node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor" ||
               FrameworkMethods.Contains(node.Name);
    }

    private static bool IsDirectRuntimeEntryMethod(CodeNode node) =>
        EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.ReferencedByRazorView) ||
        EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.CalledByGeneratedCode) ||
        EntryPointDetectorHelpers.HasAnyAttribute(node, RuntimeEntryMethodAttributes);

    private static bool IsSerializerConstructor(CodeNode node) =>
        node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor" &&
        EntryPointDetectorHelpers.HasAnyAttribute(node, SerializerConstructorAttributes);

    private static bool IsCompilerPolyfillType(CodeNode node)
    {
        if (CompilerPolyfillTypes.Contains(node.FullName))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(node.Namespace) && !string.IsNullOrEmpty(node.Name))
        {
            return CompilerPolyfillTypes.Contains($"{node.Namespace}.{node.Name}");
        }

        return false;
    }

    private static bool IsAutoMapperProfile(CodeNode node, CodeGraph graph)
    {
        static bool MatchesProfile(string typeName) =>
            typeName.Equals("AutoMapper.Profile", StringComparison.OrdinalIgnoreCase) ||
            typeName.Equals("Profile", StringComparison.Ordinal) ||
            typeName.EndsWith(".AutoMapper.Profile", StringComparison.OrdinalIgnoreCase);

        if (EntryPointDetectorHelpers.SplitMetadataList(node, MetadataKeys.BaseTypes).Any(MatchesProfile))
        {
            return true;
        }

        foreach (var edge in graph.GetOutgoing(node.Id))
        {
            if (edge.Kind == DependencyKind.Inherits && MatchesProfile(edge.ToId))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed class MessagingHandlerEntryPointDetector : IEntryPointDetector
{
    private static readonly string[] HandlerInterfaces =
    [
        "IRequestHandler", "INotificationHandler", "IStreamRequestHandler", "IPipelineBehavior",
        "IRequestPreProcessor", "IRequestPostProcessor", "IRequestExceptionHandler",
        "ICommandHandler", "IQueryHandler", "IStreamCommandHandler", "IStreamQueryHandler",
        "IDomainEventHandler",
        "MassTransit.IConsumer", "IConsumer<", "ISaga", "IStateMachineActivity", "IHandleMessages",
        "IMessageHandler"
    ];

    public string Name => "MessagingHandlers";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (node.Kind == NodeKind.Type)
        {
            return EntryPointDetectorHelpers.HasAnyBaseTypeContaining(node, HandlerInterfaces);
        }

        if (node.Kind == NodeKind.Method &&
            node.ContainingTypeId is not null &&
            graph.FindNode(node.ContainingTypeId) is { } parent &&
            IsEntryPoint(parent, graph))
        {
            return node.Name is "Handle" or "HandleAsync" or "Consume" or "Process" ||
                   node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor";
        }

        return false;
    }
}

public sealed class TestFrameworkEntryPointDetector : IEntryPointDetector
{
    private static readonly HashSet<string> TestMethodAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Fact", "Theory", "Test", "TestCase", "TestCaseSource", "TestMethod", "DataTestMethod",
        "SetUp", "TearDown", "OneTimeSetUp", "OneTimeTearDown", "TestInitialize", "TestCleanup",
        "ClassInitialize", "ClassCleanup", "AssemblyInitialize", "AssemblyCleanup",
        "Benchmark", "GlobalSetup", "GlobalCleanup", "IterationSetup", "IterationCleanup",
        "Arguments", "ArgumentsSource",
        "Given", "When", "Then", "StepDefinition",
        "BeforeScenario", "AfterScenario", "BeforeFeature", "AfterFeature",
        "BeforeTestRun", "AfterTestRun", "BeforeStep", "AfterStep",
        "BeforeScenarioBlock", "AfterScenarioBlock", "StepArgumentTransformation"
    };

    private static readonly HashSet<string> TestTypeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "TestFixture", "TestClass", "CollectionDefinition", "Binding"
    };

    public string Name => "TestFrameworks";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (node.Kind == NodeKind.Method)
        {
            if (EntryPointDetectorHelpers.HasAnyAttribute(node, TestMethodAttributes))
            {
                return true;
            }

            if (node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor" &&
                node.ContainingTypeId is not null &&
                graph.FindNode(node.ContainingTypeId) is { } testClass &&
                IsEntryPoint(testClass, graph))
            {
                return true;
            }

            return false;
        }

        if (node.Kind == NodeKind.Type)
        {
            if (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.HasTestMethods) ||
                EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.HasBenchmarkMethods) ||
                EntryPointDetectorHelpers.HasAnyAttribute(node, TestTypeAttributes))
            {
                return true;
            }

            // Fallback for synthetic graphs that include Method nodes without hasTestMethods metadata
            return graph.GetNodes(NodeKind.Method)
                .Any(m => string.Equals(m.ContainingTypeId, node.Id, StringComparison.Ordinal) &&
                          EntryPointDetectorHelpers.HasAnyAttribute(m, TestMethodAttributes));
        }

        return false;
    }
}

public sealed class DiRegistrationEntryPointDetector : IEntryPointDetector
{
    public string Name => "DiRegistrations";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (graph.DiRegistrations.Count == 0)
        {
            return false;
        }

        if (node.Kind == NodeKind.Type)
        {
            return graph.DiRegistrations.Any(r =>
                string.Equals(r.ImplementationTypeId, node.Id, StringComparison.Ordinal) ||
                string.Equals(r.ServiceTypeId, node.Id, StringComparison.Ordinal));
        }

        if (node.Kind == NodeKind.Method &&
            node.ContainingTypeId is not null &&
            node.Metadata?.GetValueOrDefault(MetadataKeys.MethodKind) == "Constructor")
        {
            return graph.DiRegistrations.Any(r =>
                string.Equals(r.ImplementationTypeId, node.ContainingTypeId, StringComparison.Ordinal));
        }

        return false;
    }
}

public sealed class PublicApiEntryPointDetector(bool reusableLibrariesOnly = false) : IEntryPointDetector
{
    public bool ReusableLibrariesOnly { get; } = reusableLibrariesOnly;

    public string Name => ReusableLibrariesOnly ? "PublicReusableLibraryApi" : "PublicLibraryApi";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (node.Kind is not (NodeKind.Type or NodeKind.Method))
        {
            return false;
        }

        if (!IsExternallyVisible(node.Accessibility))
        {
            return false;
        }

        if (!IsLibraryOutputKind(node, graph))
        {
            return false;
        }

        if (ReusableLibrariesOnly && !IsInReusableLibrary(node, graph))
        {
            return false;
        }

        return AreEnclosingTypesVisible(node, graph);
    }

    private static bool IsLibraryOutputKind(CodeNode node, CodeGraph graph)
    {
        var outputKind = node.Metadata?.GetValueOrDefault(MetadataKeys.OutputKind)
            ?? FindProjectNode(node.ProjectName, graph)?.Metadata?.GetValueOrDefault(MetadataKeys.OutputKind);
        return !string.Equals(outputKind, "ConsoleApplication", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(outputKind, "WindowsApplication", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreEnclosingTypesVisible(CodeNode node, CodeGraph graph)
    {
        // Verify all enclosing types (for methods and nested types) are also externally visible
        var parentId = node.ContainingTypeId;
        var guard = 0;
        while (parentId is not null && guard++ < 16)
        {
            var parent = graph.FindNode(parentId);
            if (parent is null)
            {
                break;
            }

            if (!IsExternallyVisible(parent.Accessibility))
            {
                return false;
            }

            parentId = parent.ContainingTypeId;
        }

        return true;
    }

    private static bool IsInReusableLibrary(CodeNode node, CodeGraph graph)
    {
        if (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsReusableLibrary))
        {
            return true;
        }

        var projNode = FindProjectNode(node.ProjectName, graph);
        if (projNode is not null && EntryPointDetectorHelpers.HasMetadataFlag(projNode, MetadataKeys.IsReusableLibrary))
        {
            return true;
        }

        var parentId = node.ContainingTypeId;
        var guard = 0;
        while (parentId is not null && guard++ < 16)
        {
            var parent = graph.FindNode(parentId);
            if (parent is null)
            {
                break;
            }

            if (EntryPointDetectorHelpers.HasMetadataFlag(parent, MetadataKeys.IsReusableLibrary))
            {
                return true;
            }

            parentId = parent.ContainingTypeId;
        }

        return false;
    }

    private static CodeNode? FindProjectNode(string projectName, CodeGraph graph)
    {
        if (string.IsNullOrWhiteSpace(projectName))
        {
            return null;
        }

        var direct = graph.FindNode($"project:{projectName}") ?? graph.FindNode($"proj:{projectName}");
        if (direct is { Kind: NodeKind.Project })
        {
            return direct;
        }

        foreach (var proj in graph.GetNodes(NodeKind.Project))
        {
            if (string.Equals(proj.ProjectName, projectName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(proj.Name, projectName, StringComparison.OrdinalIgnoreCase))
            {
                return proj;
            }
        }

        return null;
    }

    private static bool IsExternallyVisible(AccessibilityKind accessibility) =>
        accessibility is AccessibilityKind.Public or AccessibilityKind.Protected or AccessibilityKind.ProtectedInternal;
}

public sealed class TestSupportProjectEntryPointDetector : IEntryPointDetector
{
    public string Name => "TestSupportProjects";

    public bool IsEntryPoint(CodeNode node, CodeGraph graph)
    {
        if (EntryPointDetectorHelpers.HasMetadataFlag(node, MetadataKeys.IsTestSupportProject))
        {
            return true;
        }

        var relPath = (node.Location?.FilePath ?? string.Empty).Replace('\\', '/');
        if (relPath.StartsWith("src/", StringComparison.OrdinalIgnoreCase) ||
            relPath.Contains("/src/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var proj = node.ProjectName;
        return proj.Contains(".Tests.", StringComparison.OrdinalIgnoreCase) ||
               proj.Contains(".Test.", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".TestSupport", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".Testing", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".TestHelpers", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".TestUtilities", StringComparison.OrdinalIgnoreCase) ||
               proj.EndsWith(".TestFixtures", StringComparison.OrdinalIgnoreCase);
    }
}

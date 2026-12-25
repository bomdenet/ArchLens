using System.Diagnostics;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Runtime;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ArchLens.Tests;

public sealed class RoslynAndIlExtractionTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-v016-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races on Windows
        }
    }

    [Fact]
    public async Task TopLevelStatements_PartitionsLocalFunctions_FixesNesting_EmitsMethods_AndPrefersFirstStatementLocation()
    {
        // Unit check: GlobalStatementSyntax wrapping a LocalFunctionStatementSyntax has NO +1 nesting penalty
        const string topLevelSnippet = """
            var x = Helper(5);
            int Helper(int n)
            {
                if (n > 0)
                {
                    return n * 2;
                }
                return 0;
            }
            """;
        var parsedTree = CSharpSyntaxTree.ParseText(topLevelSnippet);
        var cu = parsedTree.GetCompilationUnitRoot();
        var lfGlobal = cu.Members.OfType<GlobalStatementSyntax>().First(g => g.Statement is LocalFunctionStatementSyntax);
        var lfSyntax = (LocalFunctionStatementSyntax)lfGlobal.Statement;
        Assert.Equal(1, CognitiveComplexityWalker.Calculate(lfSyntax));
        Assert.Equal(1, CognitiveComplexityWalker.Calculate(lfGlobal));

        var tempDir = CreateTempDir("toplevel");
        try
        {
            WriteFile(tempDir, "TopApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Helper.cs", """
                namespace TopApp;
                public static class Helper
                {
                    public static int Compute(int x) => x + 1;
                }
                """);
            WriteFile(tempDir, "Program.cs", """
                using TopApp;

                var result = ConfigureForwardedHeaders(10);
                Console.WriteLine(result);

                static int ConfigureForwardedHeaders(int x)
                {
                    if (x > 0)
                    {
                        for (var i = 0; i < x; i++)
                        {
                            if (i % 2 == 0)
                            {
                                return Helper.Compute(i);
                            }
                        }
                    }
                    return 0;
                }

                public partial class Program;
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(
                Path.Combine(tempDir, "TopApp.csproj"),
                new ExtractionOptions(IncludeMethods: true));

            var programNode = snap.Graph.FindNode("TopApp.Program");
            Assert.NotNull(programNode);
            // Must point to line 3 (first top-level statement), NOT line 21 (`public partial class Program;`)!
            Assert.Equal(3, programNode!.Location?.Line);

            var mainMethod = snap.Graph.GetNodes(NodeKind.Method)
                .FirstOrDefault(m => m.ContainingTypeId == "TopApp.Program" && m.Name == "<Main>$");
            Assert.NotNull(mainMethod);
            Assert.Equal(0, mainMethod!.CognitiveComplexity);
            Assert.Equal(1, mainMethod.CyclomaticComplexity);

            var localFunc = snap.Graph.GetNodes(NodeKind.Method)
                .FirstOrDefault(m => m.ContainingTypeId == "TopApp.Program" && m.Name == "ConfigureForwardedHeaders");
            Assert.NotNull(localFunc);
            Assert.Equal("LocalFunction", localFunc!.Metadata?.GetValueOrDefault("methodKind"));
            Assert.Equal(6, localFunc.Location?.Line);
            // if (+1) + for (+2) + nested if (+3) = 6 (NOT 9 with the old +1 nesting bug!)
            Assert.Equal(6, localFunc.CognitiveComplexity);

            // <Main>$ -> ConfigureForwardedHeaders edge exists
            Assert.Contains(snap.Graph.Edges, e =>
                e.FromId == mainMethod.Id && e.ToId == localFunc.Id && e.Kind == DependencyKind.MethodCall);

            // ConfigureForwardedHeaders -> Helper.Compute edge exists, while <Main>$ does NOT directly call Helper.Compute
            Assert.Contains(snap.Graph.Edges, e =>
                e.FromId == localFunc.Id && e.ToId == "TopApp.Helper.Compute(int)" && e.Kind == DependencyKind.MethodCall);
            Assert.DoesNotContain(snap.Graph.Edges, e =>
                e.FromId == mainMethod.Id && e.ToId == "TopApp.Helper.Compute(int)");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ParameterAndAttributeLocations_ReportExactLines()
    {
        var tempDir = CreateTempDir("locations");
        try
        {
            WriteFile(tempDir, "LocApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Types.cs", """
                namespace LocApp;

                [AttributeUsage(AttributeTargets.All)]
                public sealed class MarkerAttribute : Attribute;

                public sealed class DepA;
                public sealed class DepB;
                public sealed class DepC;

                [Marker]
                public sealed record MyRecord(
                    string Name,
                    DepA FirstDep,
                    DepB SecondDep);

                public sealed class PrimaryCtorClass(
                    string Title,
                    DepC ThirdDep)
                {
                    public string GetTitle() => Title + ThirdDep.ToString();
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "LocApp.csproj"));

            var markerAttrEdge = snap.Graph.Edges.FirstOrDefault(e =>
                e.FromId == "LocApp.MyRecord" && e.ToId == "LocApp.MarkerAttribute" && e.Kind == DependencyKind.Attribute);
            Assert.NotNull(markerAttrEdge);
            Assert.Equal(10, markerAttrEdge!.Location?.Line);

            var depAEdge = snap.Graph.Edges.FirstOrDefault(e =>
                e.FromId == "LocApp.MyRecord" && e.ToId == "LocApp.DepA" && e.Kind == DependencyKind.Parameter);
            Assert.NotNull(depAEdge);
            Assert.Equal(13, depAEdge!.Location?.Line);

            var depBEdge = snap.Graph.Edges.FirstOrDefault(e =>
                e.FromId == "LocApp.MyRecord" && e.ToId == "LocApp.DepB" && e.Kind == DependencyKind.Parameter);
            Assert.NotNull(depBEdge);
            Assert.Equal(14, depBEdge!.Location?.Line);

            var depCEdge = snap.Graph.Edges.FirstOrDefault(e =>
                e.FromId == "LocApp.PrimaryCtorClass" && e.ToId == "LocApp.DepC" && e.Kind == DependencyKind.Parameter);
            Assert.NotNull(depCEdge);
            Assert.Equal(18, depCEdge!.Location?.Line);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RazorAndCshtmlExtraction_FixesAttributeStaticCalls_LocalVarCodeCalls_BuildRenderTreePeak_AndCshtmlViews()
    {
        var tempDir = CreateTempDir("razor-cshtml");
        try
        {
            WriteFile(tempDir, "WebApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Program.cs", "namespace WebApp; public static class Program { public static void Main() {} }");
            WriteFile(tempDir, "Shared/GameVisuals.cs", """
                namespace WebApp.Shared;
                public static class GameVisuals
                {
                    public static string FigureLabelKey(int sym) => $"fig-{sym}";
                }
                """);
            WriteFile(tempDir, "Sessions/LobbyClient.cs", """
                namespace WebApp.Sessions;
                public sealed class LobbyClient
                {
                    public Task<string> RefreshRoomsAsync() => Task.FromResult("ok");
                }
                public sealed class PlayerSession
                {
                    public LobbyClient Lobby { get; } = new();
                }
                """);
            WriteFile(tempDir, "Pages/HtmlHelperExtensions.cs", """
                namespace WebApp.Pages;
                public static class HtmlHelperExtensions
                {
                    public static string FormBlock(this object html, string name) => name;
                }
                public abstract class TagHelper { }
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class HtmlTargetElementAttribute(string tag) : Attribute { public string Tag { get; } = tag; }

                [HtmlTargetElement("display-label-tag")]
                public sealed class DisplayLabelTagHelper : TagHelper { }

                public sealed class CreateModel { }
                """);
            WriteFile(tempDir, "Components/_Imports.razor", """
                @using WebApp.Shared
                @using WebApp.Sessions
                """);
            WriteFile(tempDir, "Components/PlayersPanel.razor", """
                <div>
                    @foreach (var p in Items)
                    {
                        @if (p > 0)
                        {
                            @if (p > 1)
                            {
                                @if (p > 2)
                                {
                                    <span title="@L10n[GameVisuals.FigureLabelKey(p)]" style="@SeatStyle(p)">ok</span>
                                }
                            }
                        }
                    }
                </div>
                @code {
                    private int[] Items { get; set; } = [];
                    private static string SeatStyle(int n) => $"--c:{n};";
                }
                """);
            WriteFile(tempDir, "Components/RoomsPage.razor", """
                @page "/rooms"
                <div>rooms</div>
                @code {
                    private PlayerSession RequiredSession { get; } = new();
                    private async Task RefreshAsync()
                    {
                        var lobby = RequiredSession.Lobby;
                        await lobby.RefreshRoomsAsync();
                    }
                }
                """);
            WriteFile(tempDir, "Pages/_ViewImports.cshtml", "@using WebApp.Pages");
            WriteFile(tempDir, "Pages/Create.cshtml", """
                @model CreateModel
                @Html.FormBlock("Title")
                <display-label-tag for="Title" />
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);

            // 1. Method-scope extraction: PlayersPanel -> GameVisuals, SeatStyle method node, RoomsPage -> LobbyClient.RefreshRoomsAsync, BuildRenderTree doesn't inflate maxMethodCognitiveComplexity
            var snapMethods = await extractor.ExtractAsync(
                Path.Combine(tempDir, "WebApp.csproj"),
                new ExtractionOptions(IncludeMethods: true));

            Assert.Contains(snapMethods.Graph.Edges, e =>
                e.FromId == "WebApp.Components.PlayersPanel" && e.ToId == "WebApp.Shared.GameVisuals");

            var panelNode = snapMethods.Graph.FindNode("WebApp.Components.PlayersPanel");
            Assert.NotNull(panelNode);
            // Peak @code method cognitive complexity is 0 (SeatStyle has 0 branches), NOT inflated by markup @foreach/@if nesting!
            Assert.Equal("0", panelNode!.Metadata?.GetValueOrDefault("maxMethodCognitiveComplexity"));

            var seatStyleMethod = snapMethods.Graph.GetNodes(NodeKind.Method)
                .FirstOrDefault(m => m.ContainingTypeId == "WebApp.Components.PlayersPanel" && m.Name == "SeatStyle");
            Assert.NotNull(seatStyleMethod);

            Assert.Contains(snapMethods.Graph.Edges, e =>
                e.FromId == "WebApp.Components.RoomsPage.RefreshAsync()" &&
                e.ToId == "WebApp.Sessions.LobbyClient.RefreshRoomsAsync()" &&
                e.Kind == DependencyKind.MethodCall);

            // 2. Type-scope extraction (IncludeMethods: false): .cshtml @Html.FormBlock & <display-label-tag> still resolve!
            var snapTypes = await extractor.ExtractAsync(
                Path.Combine(tempDir, "WebApp.csproj"),
                new ExtractionOptions(IncludeMethods: false));

            var htmlExt = snapTypes.Graph.FindNode("WebApp.Pages.HtmlHelperExtensions");
            var tagHelper = snapTypes.Graph.FindNode("WebApp.Pages.DisplayLabelTagHelper");
            Assert.Equal("true", htmlExt?.Metadata?.GetValueOrDefault("referencedByRazorView"));
            Assert.Equal("true", tagHelper?.Metadata?.GetValueOrDefault("referencedByRazorView"));
            Assert.Contains(snapTypes.Graph.Edges, e =>
                e.FromId == "WebApp.Pages.CreateModel" && e.ToId == "WebApp.Pages.HtmlHelperExtensions");
            Assert.Contains(snapTypes.Graph.Edges, e =>
                e.FromId == "WebApp.Pages.CreateModel" && e.ToId == "WebApp.Pages.DisplayLabelTagHelper");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task XamlResourceDictionaryWithoutXClass_EmitsEdgesFromMergingOwnerAndDataTemplate()
    {
        var tempDir = CreateTempDir("xaml-rd");
        try
        {
            WriteFile(tempDir, "WpfApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "App.xaml.cs", "namespace WpfApp; public partial class App { public static void Main() {} }");
            WriteFile(tempDir, "ViewModels/WheelPageViewModel.cs", "namespace WpfApp.ViewModels; public sealed class WheelPageViewModel {}");
            WriteFile(tempDir, "Views/WheelPageView.cs", "namespace WpfApp.Views; public sealed class WheelPageView {}");
            WriteFile(tempDir, "Views/StandaloneControl.cs", "namespace WpfApp.Views; public sealed class StandaloneControl {}");

            WriteFile(tempDir, "App.xaml", """
                <Application x:Class="WpfApp.App"
                             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <Application.Resources>
                    <ResourceDictionary>
                      <ResourceDictionary.MergedDictionaries>
                        <ResourceDictionary Source="Resources/Templates.xaml" />
                      </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                  </Application.Resources>
                </Application>
                """);
            WriteFile(tempDir, "Resources/Templates.xaml", """
                <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                    xmlns:vm="clr-namespace:WpfApp.ViewModels"
                                    xmlns:views="clr-namespace:WpfApp.Views">
                  <DataTemplate DataType="{x:Type vm:WheelPageViewModel}">
                    <views:WheelPageView />
                  </DataTemplate>
                </ResourceDictionary>
                """);
            WriteFile(tempDir, "Resources/Unmerged.xaml", """
                <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                    xmlns:views="clr-namespace:WpfApp.Views">
                  <views:StandaloneControl />
                </ResourceDictionary>
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(Path.Combine(tempDir, "WpfApp.csproj"));

            Assert.Contains(snap.Graph.Edges, e => e.FromId == "WpfApp.App" && e.ToId == "WpfApp.Views.WheelPageView");
            Assert.Contains(snap.Graph.Edges, e => e.FromId == "WpfApp.App" && e.ToId == "WpfApp.ViewModels.WheelPageViewModel");
            // MVVM-safe View -> ViewModel edge (never reverse ViewModel -> View!)
            Assert.Contains(snap.Graph.Edges, e => e.FromId == "WpfApp.Views.WheelPageView" && e.ToId == "WpfApp.ViewModels.WheelPageViewModel");
            Assert.DoesNotContain(snap.Graph.Edges, e => e.FromId == "WpfApp.ViewModels.WheelPageViewModel" && e.ToId == "WpfApp.Views.WheelPageView");
            // Unmerged ResourceDictionary links from project node
            Assert.Contains(snap.Graph.Edges, e => e.FromId == "project:WpfApp" && e.ToId == "WpfApp.Views.StandaloneControl");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ReusableLibraryAndAuxiliaryClassification_TagsLibrariesAndExcludesSandboxSamplesBenchmarks()
    {
        var tempDir = CreateTempDir("reusable-aux");
        try
        {
            WriteFile(tempDir, "Demo.slnx", """
                <Solution>
                  <Project Path="src/MyLib/MyLib.csproj" />
                  <Project Path="src/MyLib.Abstractions/MyLib.Abstractions.csproj" />
                  <Project Path="vendor/VendorLib/VendorLib.csproj" />
                  <Project Path="sandbox/Playground/Playground.csproj" />
                  <Project Path="samples/SampleApp/SampleApp.csproj" />
                  <Project Path="benchmarks/BenchApp/BenchApp.csproj" />
                  <Project Path="tests/TestPlayground/TestPlayground.csproj" />
                </Solution>
                """);
            WriteFile(tempDir, "src/MyLib/MyLib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsPackable>true</IsPackable>
                    <PackageId>MyLib.Pkg</PackageId>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/MyLib/Api.cs", "namespace MyLib; public sealed class PublicApi { public void Go() {} }");

            WriteFile(tempDir, "src/MyLib.Abstractions/MyLib.Abstractions.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/MyLib.Abstractions/IContract.cs", "namespace MyLib.Abstractions; public interface IContract {}");

            WriteFile(tempDir, "vendor/VendorLib/VendorLib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "vendor/VendorLib/V.cs", "namespace VendorLib; public sealed class VendorClient {}");

            foreach (var (rel, ns) in new[]
            {
                ("sandbox/Playground/Playground.csproj", "Playground"),
                ("samples/SampleApp/SampleApp.csproj", "SampleApp"),
                ("benchmarks/BenchApp/BenchApp.csproj", "BenchApp"),
                ("tests/TestPlayground/TestPlayground.csproj", "TestPlayground")
            })
            {
                WriteFile(tempDir, rel, """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <OutputType>Exe</OutputType>
                        <TargetFramework>net10.0</TargetFramework>
                      </PropertyGroup>
                    </Project>
                    """);
                WriteFile(tempDir, Path.GetDirectoryName(rel) + "/Program.cs", $"namespace {ns}; public static class Program {{ public static void Main() {{}} }}");
            }

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(
                Path.Combine(tempDir, "Demo.slnx"),
                new ExtractionOptions(IncludeTestProjects: false, IncludeMethods: true));

            Assert.Equal(4, snap.Graph.ExcludedTestProjectCount);
            Assert.Equal(3, snap.Graph.Projects.Count);
            Assert.DoesNotContain(snap.Graph.Projects, p => p.Name is "Playground" or "SampleApp" or "BenchApp" or "TestPlayground");

            Assert.Equal("true", snap.Graph.FindNode("project:MyLib")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Equal("true", snap.Graph.FindNode("MyLib.PublicApi")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Equal("true", snap.Graph.FindNode("MyLib.PublicApi.Go()")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Equal("true", snap.Graph.FindNode("MyLib.Abstractions.IContract")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Equal("true", snap.Graph.FindNode("VendorLib.VendorClient")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ScanTestReferences_TagsProductionNodesWithoutGraphPollution()
    {
        var tempDir = CreateTempDir("scan-test-refs");
        try
        {
            WriteFile(tempDir, "TestScan.slnx", """
                <Solution>
                  <Project Path="src/Core/Core.csproj" />
                  <Project Path="tests/Core.Tests/Core.Tests.csproj" />
                </Solution>
                """);
            WriteFile(tempDir, "src/Core/Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/Core/Logic.cs", """
                namespace Core;
                public sealed class TestedOnly
                {
                    public int Compute(int x) => x * 2;
                    public void NeverUsed() {}
                }
                public sealed class CompletelyUnused {}
                """);
            WriteFile(tempDir, "tests/Core.Tests/Core.Tests.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsTestProject>true</IsTestProject>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\..\src\Core\Core.csproj" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "tests/Core.Tests/LogicTests.cs", """
                using Core;
                namespace Core.Tests;
                public sealed class LogicTests
                {
                    public void Verify()
                    {
                        var t = new TestedOnly();
                        _ = t.Compute(21);
                    }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(
                Path.Combine(tempDir, "TestScan.slnx"),
                new ExtractionOptions(IncludeTestProjects: false, IncludeMethods: true, ScanTestReferences: true));

            // ZERO test nodes or edges in graph!
            Assert.Single(snap.Graph.Projects);
            Assert.DoesNotContain(snap.Graph.Nodes, n => n.ProjectName == "Core.Tests");
            Assert.Equal("true", snap.Graph.FindNode("project:Core")?.Metadata?.GetValueOrDefault("testReferencesScanned"));

            Assert.Equal("true", snap.Graph.FindNode("Core.TestedOnly")?.Metadata?.GetValueOrDefault("referencedByTests"));
            Assert.Equal("true", snap.Graph.FindNode("Core.TestedOnly.Compute(int)")?.Metadata?.GetValueOrDefault("referencedByTests"));
            Assert.Null(snap.Graph.FindNode("Core.TestedOnly.NeverUsed()")?.Metadata?.GetValueOrDefault("referencedByTests"));
            Assert.Null(snap.Graph.FindNode("Core.CompletelyUnused")?.Metadata?.GetValueOrDefault("referencedByTests"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void WorkspaceDiagnosticsHygiene_FiltersExcludedProjects_TruncatesStackTraces_AndDeduplicates()
    {
        var stackTraceMsg = string.Join("\n",
            "Nerdbank.GitVersioning.targets(60,5): error : Shallow clone lacks the objects required to compute version height.",
            "System.InvalidOperationException: Shallow clone detected",
            "   at Nerdbank.GitVersioning.GitContext.GetVersionHeight()",
            "   at Nerdbank.GitVersioning.GetBuildVersion.Execute()",
            "   at Microsoft.Build.BackEnd.TaskExecutionHost.Execute()");

        var diags = new List<ExtractionDiagnostic>
        {
            new(ExtractionDiagnosticSeverity.Warning, "NU1903: Package vulnerable [C:/repo/tests/ConsoleAppFramework.NativeAotTests/ConsoleAppFramework.NativeAotTests.csproj]", "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, stackTraceMsg, "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, stackTraceMsg, "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, stackTraceMsg, "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Info, "Normal info", "RoslynCompiler")
        };

        RoslynCodeGraphExtractor.SanitizeWorkspaceDiagnosticList(
            diags,
            selectedCsprojFileNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ConsoleAppFramework.csproj" },
            excludedProjectMarkers: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ConsoleAppFramework.NativeAotTests.csproj" });

        Assert.Equal(2, diags.Count);
        var sanitized = Assert.Single(diags, d => d.Source == "MSBuildWorkspace");
        Assert.DoesNotContain("NativeAotTests", sanitized.Message);
        Assert.DoesNotContain("at Nerdbank.GitVersioning", sanitized.Message);
        Assert.Contains("(x3)", sanitized.Message);
        Assert.Contains("lines truncated", sanitized.Message);
    }

    [Fact]
    public async Task AnalyzerCachingAndArchitecturalProfile_ServesFilterSwitchesFromCacheFast()
    {
        // 1. Unit-verify FilterDiagnostics across default, elevated, all, architectural, and invalid category
        var raw = new List<RawAnalyzerDiagnostic>
        {
            new("CA2000", "Dispose objects", "Reliability", NaturalSeverity: null, ElevatedSeverity: null, ArchitecturalSeverity: RuleSeverity.Warning, "Dispose stream", null, "App"),
            new("CA1068", "CancellationToken last", "Design", NaturalSeverity: RuleSeverity.Info, ElevatedSeverity: RuleSeverity.Warning, ArchitecturalSeverity: RuleSeverity.Info, "Move CT", null, "App"),
            new("CA1001", "Types owning disposable", "Design", NaturalSeverity: RuleSeverity.Info, ElevatedSeverity: RuleSeverity.Warning, ArchitecturalSeverity: RuleSeverity.Warning, "Implement IDisposable", null, "App")
        };
        var availCats = new[] { "Design", "Reliability", "Maintainability", "Performance" };

        var defaultDiags = RoslynAnalyzerRunner.FilterDiagnostics(raw, null, elevateSeverity: false, analyzerProfile: null, availCats);
        Assert.Equal(2, defaultDiags.Count);
        Assert.All(defaultDiags, d => Assert.Equal(RuleSeverity.Info, d.Severity));

        var elevatedDiags = RoslynAnalyzerRunner.FilterDiagnostics(raw, null, elevateSeverity: true, analyzerProfile: null, availCats);
        Assert.Equal(2, elevatedDiags.Count);
        Assert.All(elevatedDiags, d => Assert.Equal(RuleSeverity.Warning, d.Severity));

        var archDiags = RoslynAnalyzerRunner.FilterDiagnostics(raw, null, elevateSeverity: false, analyzerProfile: "architectural", availCats);
        Assert.Contains(archDiags, d => d.Id == "CA2000" && d.Severity == RuleSeverity.Warning);
        Assert.Contains(archDiags, d => d.Id == "CA1001" && d.Severity == RuleSeverity.Warning);

        Assert.Throws<ArgumentException>(() =>
            RoslynAnalyzerRunner.FilterDiagnostics(raw, ["NoSuchCategory"], elevateSeverity: false, analyzerProfile: null, availCats));

        // 2. End-to-end WorkspaceSessionManager cache hit test across filter switches
        var tempDir = CreateTempDir("analyzer-cache");
        try
        {
            WriteFile(tempDir, "AnApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AnalysisLevel>latest</AnalysisLevel>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Sample.cs", """
                using System.IO;
                namespace AnApp;
                public sealed class LeakHolder
                {
                    private readonly MemoryStream _ms = new();
                    public void Use(CancellationToken ct, int x) { _ = _ms.Length + x; }
                }
                """);

            using var inner = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var counting = new CountingExtractor(inner);
            using var sessions = new WorkspaceSessionManager([counting], workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);

            var csproj = Path.Combine(tempDir, "AnApp.csproj");
            var snap1 = await sessions.GetOrLoadAsync(csproj, options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true));
            Assert.Equal(1, counting.ExtractCalls);

            var sw = Stopwatch.StartNew();
            var snap2 = await sessions.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                IncludeAnalyzerDiagnostics: true, ElevateAnalyzerSeverity: true));
            var snap3 = await sessions.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "architectural"));
            var snap4 = await sessions.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                IncludeAnalyzerDiagnostics: true, AnalyzerCategories: ["all"]));
            sw.Stop();

            // Zero re-extractions when switching elevate / profile / categories!
            Assert.Equal(1, counting.ExtractCalls);
            Assert.NotNull(snap2);
            Assert.NotNull(snap3);
            Assert.NotNull(snap4);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"Expected fast cached filtering, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task SqliteGraphCache_PersistentBaselines_AndGitWorktreeBaselineExtractor_WorkSafely()
    {
        // 1. ValidateGitRef security checks
        Assert.Throws<ArgumentException>(() => GitWorktreeBaselineExtractor.ValidateGitRef(""));
        Assert.Throws<ArgumentException>(() => GitWorktreeBaselineExtractor.ValidateGitRef("--upload-pack=calc"));
        Assert.Throws<ArgumentException>(() => GitWorktreeBaselineExtractor.ValidateGitRef("HEAD;whoami"));
        Assert.Throws<ArgumentException>(() => GitWorktreeBaselineExtractor.ValidateGitRef("main..HEAD"));
        Assert.Throws<ArgumentException>(() => GitWorktreeBaselineExtractor.ValidateGitRef("HEAD && dir"));
        GitWorktreeBaselineExtractor.ValidateGitRef("HEAD");
        GitWorktreeBaselineExtractor.ValidateGitRef("HEAD~1");
        GitWorktreeBaselineExtractor.ValidateGitRef("origin/main");
        GitWorktreeBaselineExtractor.ValidateGitRef("v0.16.0");

        // 2. SqliteGraphCache persistent baselines round-trip & delete
        var tempDir = CreateTempDir("sqlite-git");
        try
        {
            var dbPath = Path.Combine(tempDir, "cache.db");
            using var cache = new SqliteGraphCache(dbPath);
            Assert.True(cache.IsAvailable);

            var graph = new CodeGraph(
                tempDir,
                [new CodeNode(
                    "Demo.Foo",
                    "Foo",
                    "Demo.Foo",
                    NodeKind.Type,
                    "Demo")
                {
                    Namespace = "Demo",
                    TypeKind = TypeKind.Class
                }],
                []);
            var snap = new ArchitectureSnapshot("snap-test-1", tempDir, DateTimeOffset.UtcNow, graph)
            {
                RuleConfigurationFingerprint = "fp-abc123"
            };

            cache.SetBaseline("base-key-1", snap, gitHead: "0123456789abcdef0123456789abcdef01234567");
            Assert.True(cache.TryGetBaseline("base-key-1", out var loaded, out var savedAt, out var gitHead));
            Assert.NotNull(loaded);
            Assert.Equal("snap-test-1", loaded!.SnapshotId);
            Assert.Equal("fp-abc123", loaded.RuleConfigurationFingerprint);
            Assert.Equal("0123456789abcdef0123456789abcdef01234567", gitHead);
            Assert.False(string.IsNullOrWhiteSpace(savedAt));
            Assert.NotNull(loaded.Graph.FindNode("Demo.Foo"));

            cache.DeleteBaseline("base-key-1");
            Assert.False(cache.TryGetBaseline("base-key-1", out _, out _, out _));

            // 3. GitWorktreeBaselineExtractor end-to-end on ephemeral 2-commit git repo
            var repoDir = Path.Combine(tempDir, "repo");
            Directory.CreateDirectory(repoDir);
            await RunGitAsync(repoDir, "init");
            await RunGitAsync(repoDir, "config", "user.email", "test@archlens.local");
            await RunGitAsync(repoDir, "config", "user.name", "ArchLens Test");

            WriteFile(repoDir, "Mini.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(repoDir, "Alpha.cs", "namespace Mini; public sealed class Alpha {}");
            await RunGitAsync(repoDir, "add", ".");
            await RunGitAsync(repoDir, "commit", "-m", "v1");

            WriteFile(repoDir, "Beta.cs", "namespace Mini; public sealed class Beta {}");
            await RunGitAsync(repoDir, "add", ".");
            await RunGitAsync(repoDir, "commit", "-m", "v2");

            var (v1Snap, sha1) = await GitWorktreeBaselineExtractor.ExtractAsync(
                Path.Combine(repoDir, "Mini.csproj"),
                "HEAD~1",
                persistentCache: cache,
                restorePackages: false,
                workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);

            Assert.Equal(40, sha1.Length);
            Assert.NotNull(v1Snap.Graph.FindNode("Mini.Alpha"));
            Assert.Null(v1Snap.Graph.FindNode("Mini.Beta"));

            // Verify git worktree list has only the main repo (ephemeral worktree cleaned up cleanly!)
            var wtList = await RunGitAsync(repoDir, "worktree", "list", "--porcelain");
            var worktreeCount = wtList.Split('\n').Count(l => l.StartsWith("worktree ", StringComparison.Ordinal));
            Assert.Equal(1, worktreeCount);

            // Second call for the same commit hits SQLite baseline cache!
            var (v1Cached, sha1Again) = await GitWorktreeBaselineExtractor.ExtractAsync(
                Path.Combine(repoDir, "Mini.csproj"),
                "HEAD~1",
                persistentCache: cache,
                restorePackages: false,
                workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
            Assert.Equal(sha1, sha1Again);
            Assert.Equal(v1Snap.SnapshotId, v1Cached.SnapshotId);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    private static async Task<string> RunGitAsync(string workDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout;
    }

    private sealed class CountingExtractor(ICodeGraphExtractor inner) : ICodeGraphExtractor
    {
        public int ExtractCalls { get; private set; }
        public string Name => inner.Name;
        public bool CanHandle(string targetPath) => inner.CanHandle(targetPath);

        public Task<ArchitectureSnapshot> ExtractAsync(
            string targetPath,
            ExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ExtractCalls++;
            return inner.ExtractAsync(targetPath, options, cancellationToken);
        }
    }
}

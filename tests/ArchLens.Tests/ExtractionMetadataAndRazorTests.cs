using System.Collections.Immutable;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace ArchLens.Tests;

public sealed class ExtractionMetadataAndRazorTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-v0161-{prefix}-{Guid.NewGuid():N}");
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
    public async Task Lcom4Clusters_AndPeakMethodMetadata_PopulatedEvenWhenIncludeMethodsIsFalse()
    {
        var tempDir = CreateTempDir("lcom4-topmethods");
        try
        {
            WriteFile(tempDir, "MetricsDemo.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "SplitCandidate.cs", """
                namespace MetricsDemo;

                public sealed class SplitCandidate
                {
                    private int _alpha;
                    private string _beta = "";

                    public int ReadAlpha(int x)
                    {
                        if (x > 0)
                        {
                            for (var i = 0; i < x; i++)
                            {
                                if (i % 2 == 0) _alpha += i;
                            }
                        }
                        return _alpha;
                    }

                    public void ResetAlpha() => _alpha = 0;

                    public string FormatBeta(int code)
                    {
                        return code switch
                        {
                            1 => _beta + "a",
                            2 => _beta + "b",
                            3 => _beta + "c",
                            4 => _beta + "d",
                            5 => _beta + "e",
                            6 => _beta + "f",
                            _ => AppendSuffix(_beta)
                        };
                    }

                    private string AppendSuffix(string value) => value + "!";
                }

                public sealed class CohesiveType
                {
                    private int _count;
                    public void Inc() => _count++;
                    public int Get() => _count;
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(
                Path.Combine(tempDir, "MetricsDemo.csproj"),
                new ExtractionOptions(IncludeMethods: false));

            Assert.DoesNotContain(snap.Graph.Nodes, n => n.Kind == NodeKind.Method);

            var splitNode = snap.Graph.FindNode("MetricsDemo.SplitCandidate");
            Assert.NotNull(splitNode);
            Assert.Equal(2, splitNode!.Lcom4);
            Assert.NotNull(splitNode.Metadata);

            // 1. Real field/call-backed LCOM4 clusters
            Assert.True(splitNode.Metadata!.TryGetValue("lcom4Clusters", out var rawClusters));
            var clusters = JsonSerializer.Deserialize<List<List<string>>>(rawClusters!);
            Assert.NotNull(clusters);
            Assert.Equal(splitNode.Lcom4, clusters!.Count);
            Assert.Contains(clusters, c => c.SequenceEqual(["ReadAlpha", "ResetAlpha"]));
            Assert.Contains(clusters, c => c.SequenceEqual(["AppendSuffix", "FormatBeta"]));

            // Cohesive type (LCOM4 == 1) must not emit lcom4Clusters
            var cohesiveNode = snap.Graph.FindNode("MetricsDemo.CohesiveType");
            Assert.NotNull(cohesiveNode);
            Assert.Equal(1, cohesiveNode!.Lcom4);
            Assert.False(cohesiveNode.Metadata?.ContainsKey("lcom4Clusters") ?? false);

            // 2. Peak method names & topMethods populated even with IncludeMethods == false
            Assert.Equal("FormatBeta", splitNode.Metadata["peakComplexityMethod"]);
            Assert.Equal("ReadAlpha", splitNode.Metadata["peakCognitiveMethod"]);
            Assert.True(splitNode.Metadata.TryGetValue("topMethods", out var rawTop));
            var topMethods = JsonSerializer.Deserialize<List<MethodSummaryInfo>>(rawTop!);
            Assert.NotNull(topMethods);
            Assert.Equal(4, topMethods!.Count);
            Assert.Equal("ReadAlpha", topMethods[0].Name);
            Assert.True(topMethods[0].CognitiveComplexity >= 6);
            Assert.NotNull(topMethods[0].Location);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ProjectExclusion_ExcludesTestsBenchmarksAndBenchmarkDotNetUnderSrc_AndMatchesIlBackend()
    {
        var tempDir = CreateTempDir("proj-exclusion-parity");
        try
        {
            WriteFile(tempDir, "Parity.slnx", """
                <Solution>
                  <Project Path="src/Core/Core.csproj" />
                  <Project Path="src/Core.Tests.Benchmarks/Core.Tests.Benchmarks.csproj" />
                  <Project Path="src/Core.Tests.Helpers/Core.Tests.Helpers.csproj" />
                  <Project Path="sandbox/PlayApp/PlayApp.csproj" />
                  <Project Path="samples/DemoApp/DemoApp.csproj" />
                  <Project Path="benchmarks/BenchApp/BenchApp.csproj" />
                </Solution>
                """);

            WriteFile(tempDir, "src/Core/Core.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/Core/Engine.cs", "namespace Core; public sealed class Engine { public int Run() => 42; }");

            foreach (var (rel, ns) in new[]
            {
                ("src/Core.Tests.Benchmarks/Core.Tests.Benchmarks.csproj", "Core.Tests.Benchmarks"),
                ("src/Core.Tests.Helpers/Core.Tests.Helpers.csproj", "Core.Tests.Helpers"),
                ("sandbox/PlayApp/PlayApp.csproj", "PlayApp"),
                ("samples/DemoApp/DemoApp.csproj", "DemoApp"),
                ("benchmarks/BenchApp/BenchApp.csproj", "BenchApp")
            })
            {
                WriteFile(tempDir, rel, """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """);
                WriteFile(tempDir, Path.GetDirectoryName(rel) + "/Stub.cs", $"namespace {ns}; public sealed class Stub {{}}");
            }

            // Also unit-verify BenchmarkDotNet PackageReference under src/ with a plain project name
            var bdnPath = Path.Combine(tempDir, "src", "PerfRunner", "PerfRunner.csproj");
            WriteFile(tempDir, "src/PerfRunner/PerfRunner.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="BenchmarkDotNet" Version="0.14.0" />
                  </ItemGroup>
                </Project>
                """);
            var bdnMeta = new Dictionary<string, CsprojMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [bdnPath] = CsprojMetadataReader.Read(bdnPath)
            };
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("PerfRunner", bdnPath, tempDir, bdnMeta));
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("Core.Tests.Benchmarks",
                Path.Combine(tempDir, "src", "Core.Tests.Benchmarks", "Core.Tests.Benchmarks.csproj"), tempDir, bdnMeta));

            // Build the solution so IL backend can extract the exact same .slnx
            var buildProc = Process.Start(new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{Path.Combine(tempDir, "Parity.slnx")}\" --nologo -v quiet",
                WorkingDirectory = tempDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            await buildProc.WaitForExitAsync();
            Assert.Equal(0, buildProc.ExitCode);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var roslynSnap = await roslyn.ExtractAsync(
                Path.Combine(tempDir, "Parity.slnx"),
                new ExtractionOptions(IncludeTestProjects: false));

            var il = new MetadataCodeGraphExtractor();
            var ilSnap = await il.ExtractAsync(
                Path.Combine(tempDir, "Parity.slnx"),
                new ExtractionOptions(IncludeTestProjects: false));

            Assert.Single(roslynSnap.Graph.Projects);
            Assert.Equal("Core", roslynSnap.Graph.Projects[0].Name);
            Assert.Equal(5, roslynSnap.Graph.ExcludedTestProjectCount);

            // 100% project-count parity between Roslyn and IL backends
            Assert.Equal(roslynSnap.Graph.Projects.Count, ilSnap.Graph.Projects.Count);
            Assert.Equal("Core", ilSnap.Graph.Projects[0].Name);
            Assert.Equal(roslynSnap.Graph.ExcludedTestProjectCount, ilSnap.Graph.ExcludedTestProjectCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Analyzers_DeduplicatesAdditionalFiles_FixesProfilesAndElevation_AndSharesPersistentCache()
    {
        // 1. DeduplicateAdditionalFiles removes duplicate normalized paths case-insensitively
        var dupPathA = Path.Combine(Path.GetTempPath(), "PublicAPI.Shipped.txt");
        var dupPathB = Path.Combine(Path.GetTempPath(), ".", "publicapi.shipped.txt");
        var otherPath = Path.Combine(Path.GetTempPath(), "PublicAPI.Unshipped.txt");
        var rawOpts = new AnalyzerOptions(ImmutableArray.Create<AdditionalText>(
            new InMemoryAdditionalText(dupPathA, ""),
            new InMemoryAdditionalText(dupPathB, ""),
            new InMemoryAdditionalText(otherPath, "")));
        var deduped = RoslynAnalyzerRunner.DeduplicateAdditionalFiles(rawOpts);
        Assert.Equal(2, deduped.AdditionalFiles.Length);

        // 2. Profile filtering: architectural excludes PublicApiAnalyzers (RS0016..RS0041);
        //    all + elevate includes ALL categories and never drops Reliability/Maintainability/Usage/Security warnings!
        var raw = new List<RawAnalyzerDiagnostic>
        {
            new("CA2000", "Dispose objects", "Reliability", null, RuleSeverity.Warning, RuleSeverity.Warning, "Dispose", null, "App"),
            new("CA1502", "Avoid excessive complexity", "Maintainability", null, RuleSeverity.Warning, RuleSeverity.Warning, "Complex", null, "App"),
            new("CA2213", "Disposable fields", "Usage", null, RuleSeverity.Warning, RuleSeverity.Warning, "Field", null, "App"),
            new("CA5394", "Insecure randomness", "Security", null, RuleSeverity.Warning, RuleSeverity.Warning, "Random", null, "App"),
            new("CA1001", "Types owning disposable", "Design", RuleSeverity.Info, RuleSeverity.Warning, RuleSeverity.Warning, "IDisposable", null, "App"),
            new("CA1822", "Mark static", "Performance", RuleSeverity.Info, RuleSeverity.Warning, RuleSeverity.Info, "Static", null, "App"),
            new("RS0016", "Add public symbol", "ApiDesign", RuleSeverity.Warning, RuleSeverity.Warning, null, "Shipped", null, "App"),
            new("RS0025", "Duplicate PublicAPI file", "ApiDesign", RuleSeverity.Warning, RuleSeverity.Warning, null, "Dup", null, "App"),
            new("RS0041", "Oblivious nullability", "ApiDesign", RuleSeverity.Warning, RuleSeverity.Warning, null, "Null", null, "App")
        };
        var cats = new[] { "Design", "Maintainability", "Reliability", "Usage", "Security", "Performance", "ApiDesign" };

        var archDiags = RoslynAnalyzerRunner.FilterDiagnostics(raw, null, elevateSeverity: false, analyzerProfile: "architectural", cats);
        Assert.DoesNotContain(archDiags, d => d.Id.StartsWith("RS00", StringComparison.Ordinal));
        Assert.Contains(archDiags, d => d.Id == "CA2000" && d.Severity == RuleSeverity.Warning);
        Assert.Contains(archDiags, d => d.Id == "CA1502" && d.Severity == RuleSeverity.Warning);
        Assert.Contains(archDiags, d => d.Id == "CA2213" && d.Severity == RuleSeverity.Warning);
        Assert.Contains(archDiags, d => d.Id == "CA5394" && d.Severity == RuleSeverity.Warning);

        var allElevated = RoslynAnalyzerRunner.FilterDiagnostics(raw, null, elevateSeverity: true, analyzerProfile: "all", cats);
        foreach (var archWarn in archDiags.Where(d => d.Severity >= RuleSeverity.Warning))
        {
            Assert.Contains(allElevated, d => d.Id == archWarn.Id && d.Severity >= RuleSeverity.Warning);
        }
        Assert.Contains(allElevated, d => d.Id == "CA1822" && d.Severity == RuleSeverity.Warning);
        Assert.Contains(allElevated, d => d.Id == "RS0016" && d.Severity == RuleSeverity.Warning);

        var projectDiags = RoslynAnalyzerRunner.FilterDiagnostics(raw, null, elevateSeverity: false, analyzerProfile: "project", cats);
        Assert.Contains(projectDiags, d => d.Id == "RS0016");
        Assert.Contains(projectDiags, d => d.Id == "CA1001" && d.Severity == RuleSeverity.Info);

        // 3. Persistent SQLite + WorkspaceSessionManager cache serves all profile/category/elevate switches with ZERO re-extraction
        var tempDir = CreateTempDir("analyzer-persistent-cache");
        try
        {
            WriteFile(tempDir, "CacheApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AnalysisLevel>latest</AnalysisLevel>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Leak.cs", """
                using System.IO;
                namespace CacheApp;
                public sealed class Leak
                {
                    private readonly MemoryStream _ms = new();
                    public void Touch() { _ = _ms.Length; }
                }
                """);

            var csproj = Path.Combine(tempDir, "CacheApp.csproj");
            var dbPath = Path.Combine(tempDir, "cache.db");
            using var cache = new SqliteGraphCache(dbPath);
            using var inner = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var counting1 = new CountingExtractor(inner);
            using (var sessions1 = new WorkspaceSessionManager([counting1], cache, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance))
            {
                await sessions1.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                    IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "architectural"));
                Assert.Equal(1, counting1.ExtractCalls);

                await sessions1.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                    IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "all", ElevateAnalyzerSeverity: true));
                await sessions1.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                    IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "project"));
                Assert.Equal(1, counting1.ExtractCalls);
            }

            // Cold session reusing SQLite cache must also serve profile switches with 0 extractions!
            var counting2 = new CountingExtractor(inner);
            using var sessions2 = new WorkspaceSessionManager([counting2], cache, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
            var fromDisk = await sessions2.GetOrLoadAsync(csproj, options: new ExtractionOptions(
                IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "all", ElevateAnalyzerSeverity: true));
            Assert.Equal(0, counting2.ExtractCalls);
            Assert.NotNull(fromDisk);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Razor_TracksGetServiceAndTaskRunLambda_AndRemapsGeneratedRazorEdgeLocations()
    {
        var tempDir = CreateTempDir("razor-getservice-remap");
        try
        {
            WriteFile(tempDir, "BlazorApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Program.cs", "namespace BlazorApp; public static class Program { public static void Main() {} }");
            WriteFile(tempDir, "Services/IReplayService.cs", """
                namespace BlazorApp.Services;
                public interface IReplayService
                {
                    Task LoadAsync(Guid gameId);
                    Task VerifyAsync(Guid gameId);
                }
                public sealed class GameSession
                {
                    public IServiceProvider Services { get; } = null!;
                }
                """);
            WriteFile(tempDir, "Components/PlayersPanel.razor", """
                @namespace BlazorApp.Components
                <div>Players</div>
                """);
            WriteFile(tempDir, "Components/ReplayPane.razor", """
                @namespace BlazorApp.Components
                @using BlazorApp.Services
                @inject GameSession Session

                <PlayersPanel />

                @code {
                    private async Task OpenReplayAsync(Guid gameId)
                    {
                        var service = Session?.Services.GetService<IReplayService>();
                        if (service is not null)
                        {
                            await Task.Run(() => service.LoadAsync(gameId));
                        }
                        var required = Session?.Services.GetRequiredService<IReplayService>();
                        await Task.Run(async () => await required.VerifyAsync(gameId));
                    }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(
                Path.Combine(tempDir, "BlazorApp.csproj"),
                new ExtractionOptions(IncludeMethods: true));

            var loadEdge = snap.Graph.Edges.FirstOrDefault(e =>
                e.FromId.StartsWith("BlazorApp.Components.ReplayPane.OpenReplayAsync", StringComparison.Ordinal) &&
                e.ToId == "BlazorApp.Services.IReplayService.LoadAsync(System.Guid)" &&
                e.Kind == DependencyKind.MethodCall);
            Assert.NotNull(loadEdge);
            Assert.EndsWith("ReplayPane.razor", loadEdge!.Location?.FilePath, StringComparison.OrdinalIgnoreCase);

            var verifyEdge = snap.Graph.Edges.FirstOrDefault(e =>
                e.FromId.StartsWith("BlazorApp.Components.ReplayPane.OpenReplayAsync", StringComparison.Ordinal) &&
                e.ToId == "BlazorApp.Services.IReplayService.VerifyAsync(System.Guid)" &&
                e.Kind == DependencyKind.MethodCall);
            Assert.NotNull(verifyEdge);
            Assert.EndsWith("ReplayPane.razor", verifyEdge!.Location?.FilePath, StringComparison.OrdinalIgnoreCase);

            // Unit-verify remapping of obj/.../*_razor.g.cs edge locations back to real .razor component line
            var comp = new RazorComponentInfo(
                TypeId: "BlazorApp.Components.GamePage",
                SimpleName: "GamePage",
                Namespace: "BlazorApp.Components",
                ProjectName: "BlazorApp",
                OutputKind: "ConsoleApplication",
                RelativePath: "Components/GamePage.razor",
                LineCount: 6,
                IsEntryPoint: true,
                UsingNamespaces: [],
                Content: "@page \"/game\"\n<div>\n    <PlayersPanel Title=\"Live\" />\n</div>\n");

            var agg = new Dictionary<(string From, string To, DependencyKind Kind), (int Weight, SourceLocation? Location)>
            {
                [("BlazorApp.Components.GamePage", "BlazorApp.Components.PlayersPanel", DependencyKind.TypeReference)] =
                    (1, new SourceLocation("obj/Debug/net10.0/generated/Microsoft.NET.Sdk.Razor.SourceGenerators/Components_GamePage_razor.g.cs", 260, 1)),
                [("BlazorApp.Components.GamePage", "BlazorApp.Services.UnknownHelper", DependencyKind.TypeReference)] =
                    (1, new SourceLocation("obj/Debug/net10.0/GamePage_razor.g.cs", 99, 1))
            };

            RazorMetadataScanner.RemapRazorGeneratedEdgeLocations([comp], [], agg);

            var playersLoc = agg[("BlazorApp.Components.GamePage", "BlazorApp.Components.PlayersPanel", DependencyKind.TypeReference)].Location;
            Assert.Equal("Components/GamePage.razor", playersLoc?.FilePath);
            Assert.Equal(3, playersLoc?.Line);

            var fallbackLoc = agg[("BlazorApp.Components.GamePage", "BlazorApp.Services.UnknownHelper", DependencyKind.TypeReference)].Location;
            Assert.Equal("Components/GamePage.razor", fallbackLoc?.FilePath);
            Assert.Equal(1, fallbackLoc?.Line);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task GitWorktreeBaselineExtractor_ComputesExactRuleConfigurationFingerprintParity()
    {
        var tempDir = CreateTempDir("worktree-fingerprint");
        try
        {
            var provider = new YamlRuleSetProvider();

            // 1. Built-in defaults (no .archlens.yaml)
            var expectedDefault = YamlRuleSetProvider.GetConfigurationFingerprint(null, null, null);
            var actualDefault = GitWorktreeBaselineExtractor.ComputeWorktreeRuleFingerprint(tempDir, tempDir);
            Assert.Equal(expectedDefault, actualDefault);

            // 2. Custom YAML with root_namespace + alias preset
            WriteFile(tempDir, ".archlens.yaml", """
                version: 1
                root_namespace: MyApp
                preset: clean
                rules:
                  - id: R-001
                    type: no_cycles
                    scope: namespace
                """);
            var yamlPath = Path.Combine(tempDir, ".archlens.yaml");
            provider.LoadRules(yamlPath, null, null, out var yamlRootNs, out var fileFp, out var effectivePresets);
            var expectedYamlFp = YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, effectivePresets, yamlRootNs);
            var actualYamlFp = GitWorktreeBaselineExtractor.ComputeWorktreeRuleFingerprint(tempDir, tempDir);
            Assert.Equal(expectedYamlFp, actualYamlFp);

            // 3. YAML with presets block list + aliases
            WriteFile(tempDir, ".archlens.yaml", """
                version: 1
                root_namespace: "Sample.Core"
                presets:
                  - vsa
                  - lib
                """);
            provider.LoadRules(yamlPath, null, null, out yamlRootNs, out fileFp, out effectivePresets);
            var expectedListFp = YamlRuleSetProvider.GetConfigurationFingerprint(fileFp, effectivePresets, yamlRootNs);
            var actualListFp = GitWorktreeBaselineExtractor.ComputeWorktreeRuleFingerprint(tempDir, tempDir);
            Assert.Equal(expectedListFp, actualListFp);

            // 4. End-to-end git repo with committed .archlens.yaml
            WriteFile(tempDir, "GitDemo.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Alpha.cs", "namespace Sample.Core; public sealed class Alpha {}");

            static async Task RunGit(string cwd, string args)
            {
                var p = Process.Start(new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = args,
                    WorkingDirectory = cwd,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                })!;
                await p.WaitForExitAsync();
                Assert.Equal(0, p.ExitCode);
            }

            await RunGit(tempDir, "init");
            await RunGit(tempDir, "config user.email test@example.com");
            await RunGit(tempDir, "config user.name Test");
            await RunGit(tempDir, "add .");
            await RunGit(tempDir, "commit -m init");

            var (snapshot, sha) = await GitWorktreeBaselineExtractor.ExtractAsync(
                tempDir, "HEAD", restorePackages: false,
                workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
            Assert.Equal(40, sha.Length);
            Assert.Equal(expectedListFp, snapshot.RuleConfigurationFingerprint);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ReflectionGetMethod_EmitsMethodCallEdgeAndFieldInitializerReachability()
    {
        var tempDir = CreateTempDir("reflection-getmethod");
        try
        {
            WriteFile(tempDir, "ReflectApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "DapperRow.cs", """
                using System.Reflection;

                namespace ReflectApp;

                public sealed class DapperRow
                {
                    public object? SetValue(int index, object? value) => value;
                    public object? SetByNameof(string key, object? value) => value;
                    public object? SetViaFieldInit(int index) => index;
                }

                public sealed class SqlMapper
                {
                    private static readonly MethodInfo s_fieldInitRef =
                        typeof(DapperRow).GetMethod("SetViaFieldInit", BindingFlags.Public | BindingFlags.Instance)!;

                    public MethodInfo? LookupLiteral() =>
                        typeof(DapperRow).GetMethod("SetValue", new[] { typeof(int), typeof(object) });

                    public MethodInfo? LookupNameof() =>
                        typeof(DapperRow).GetTypeInfo().GetMethod(nameof(DapperRow.SetByNameof));
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snap = await extractor.ExtractAsync(
                Path.Combine(tempDir, "ReflectApp.csproj"),
                new ExtractionOptions(IncludeMethods: true));

            Assert.Contains(snap.Graph.Edges, e =>
                e.FromId == "ReflectApp.SqlMapper.LookupLiteral()" &&
                e.ToId == "ReflectApp.DapperRow.SetValue(int, object)" &&
                e.Kind == DependencyKind.MethodCall);

            Assert.Contains(snap.Graph.Edges, e =>
                e.FromId == "ReflectApp.SqlMapper.LookupNameof()" &&
                e.ToId == "ReflectApp.DapperRow.SetByNameof(string, object)" &&
                e.Kind == DependencyKind.MethodCall);

            var fieldInitTarget = snap.Graph.FindNode("ReflectApp.DapperRow.SetViaFieldInit(int)");
            Assert.NotNull(fieldInitTarget);
            Assert.Contains("ReflectApp.SqlMapper", fieldInitTarget!.Metadata?.GetValueOrDefault("calledFromMemberBodyBy") ?? string.Empty);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void SanitizeWorkspaceDiagnosticList_FiltersNuGetAuditWarnings_AndSchemaVersionIs35()
    {
        var diags = new List<ExtractionDiagnostic>
        {
            new(ExtractionDiagnosticSeverity.Warning, "Msbuild failed when processing the file 'RestSharp.csproj' with message: NU1901: Low severity advisory", "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, "Msbuild failed when processing the file 'RestSharp.csproj' with message: NU1902: Moderate severity advisory", "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, "Msbuild failed when processing the file 'RestSharp.csproj' with message: NU1903: High severity advisory", "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, "Msbuild failed when processing the file 'RestSharp.csproj' with message: NU1904: Critical severity advisory", "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning, "MSB4019: Real missing import [RestSharp.csproj]", "MSBuildWorkspace")
        };

        RoslynCodeGraphExtractor.SanitizeWorkspaceDiagnosticList(
            diags,
            selectedCsprojFileNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RestSharp.csproj" },
            excludedProjectMarkers: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var remaining = Assert.Single(diags);
        Assert.Contains("MSB4019", remaining.Message);

        var schemaField = typeof(SqliteGraphCache).GetField("BaseSchemaVersion", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(schemaField);
        Assert.True((int)schemaField!.GetRawConstantValue()! >= 35);
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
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

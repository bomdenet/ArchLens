using System.Diagnostics;
using System.Reflection;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Runtime;

namespace ArchLens.Tests;

public sealed class CacheAndPackagingExtractionTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-v0163-{prefix}-{Guid.NewGuid():N}");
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

    private static async Task RunDotnetBuildAsync(string targetPath, string workingDirectory)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"build \"{targetPath}\" --nologo -v quiet --disable-build-servers",
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try { proc.StandardInput.Close(); } catch { }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await proc.WaitForExitAsync(cts.Token);
        if (proc.ExitCode != 0)
        {
            var stdout = stdoutTask.IsCompleted ? await stdoutTask : string.Empty;
            var stderr = stderrTask.IsCompleted ? await stderrTask : string.Empty;
            Assert.Fail($"dotnet build failed with exit code {proc.ExitCode}: {stdout}\n{stderr}");
        }
    }

    [Fact]
    public async Task Analyzers_CrossProcessSqliteCache_ReprojectsAcrossAllArchitecturalAndProjectProfiles()
    {
        var tempDir = CreateTempDir("analyzer-crossproc-cache");
        try
        {
            WriteFile(tempDir, "LeakApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AnalysisLevel>latest</AnalysisLevel>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Leak.cs", """
                using System.IO;
                namespace LeakApp;

                public sealed class Leak
                {
                    private readonly MemoryStream _stream = new();
                    public long GetLength() => _stream.Length;

                    public int CreateUnowned()
                    {
                        var ms = new MemoryStream();
                        return ms.Capacity;
                    }
                }
                """);

            var csproj = Path.Combine(tempDir, "LeakApp.csproj");
            await RunDotnetBuildAsync(csproj, tempDir);

            // Direction 1: Process 1 populates SQLite with profile="all" (no elevation -> 0 warnings on CA1001/CA2000),
            // then fresh Process 2 asks for profile="architectural" (must re-project warnings > 0 with 0 extractions),
            // then fresh Process 3 asks for profile="project" (must NOT leak architectural warnings).
            var dbForward = Path.Combine(tempDir, "forward.db");
            int baselineAllWarnings;
            int baselineArchWarnings;
            int baselineProjectWarnings;

            using (var cache1 = new SqliteGraphCache(dbForward))
            using (var roslyn1 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var counting1 = new CountingExtractor(roslyn1);
                using var session1 = new WorkspaceSessionManager([counting1], cache1, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var snapAll = await session1.GetOrLoadAsync(
                    csproj,
                    forceRefresh: true,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "all"));
                Assert.Equal(1, counting1.ExtractCalls);
                baselineAllWarnings = snapAll.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning);
            }

            using (var cache2 = new SqliteGraphCache(dbForward))
            using (var roslyn2 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var counting2 = new CountingExtractor(roslyn2);
                using var session2 = new WorkspaceSessionManager([counting2], cache2, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var snapArch = await session2.GetOrLoadAsync(
                    csproj,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "architectural"));
                Assert.Equal(0, counting2.ExtractCalls);
                baselineArchWarnings = snapArch.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning);
                Assert.True(
                    baselineArchWarnings > baselineAllWarnings,
                    $"Expected architectural profile to re-project elevated warnings (> {baselineAllWarnings}), got {baselineArchWarnings}.");
                Assert.Contains(
                    snapArch.Graph.AnalyzerDiagnostics,
                    d => d.Id is "CA1001" or "CA2000" && d.Severity == RuleSeverity.Warning);
            }

            using (var cache3 = new SqliteGraphCache(dbForward))
            using (var roslyn3 = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var counting3 = new CountingExtractor(roslyn3);
                using var session3 = new WorkspaceSessionManager([counting3], cache3, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var snapProject = await session3.GetOrLoadAsync(
                    csproj,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "project"));
                Assert.Equal(0, counting3.ExtractCalls);
                baselineProjectWarnings = snapProject.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning);
                Assert.Equal(baselineAllWarnings, baselineProjectWarnings);
            }

            // Direction 2 (reverse): Process A populates SQLite with profile="architectural" (W > 0),
            // then fresh Process B asks for profile="project" and fresh Process C asks for profile="all"
            // -> neither may leak architectural warnings!
            var dbReverse = Path.Combine(tempDir, "reverse.db");
            using (var cacheA = new SqliteGraphCache(dbReverse))
            using (var roslynA = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var countingA = new CountingExtractor(roslynA);
                using var sessionA = new WorkspaceSessionManager([countingA], cacheA, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var snapArch = await sessionA.GetOrLoadAsync(
                    csproj,
                    forceRefresh: true,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "architectural"));
                Assert.Equal(1, countingA.ExtractCalls);
                Assert.Equal(baselineArchWarnings, snapArch.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning));
            }

            using (var cacheB = new SqliteGraphCache(dbReverse))
            using (var roslynB = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var countingB = new CountingExtractor(roslynB);
                using var sessionB = new WorkspaceSessionManager([countingB], cacheB, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var snapProject = await sessionB.GetOrLoadAsync(
                    csproj,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "project"));
                Assert.Equal(0, countingB.ExtractCalls);
                Assert.Equal(baselineProjectWarnings, snapProject.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning));
            }

            using (var cacheC = new SqliteGraphCache(dbReverse))
            using (var roslynC = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var countingC = new CountingExtractor(roslynC);
                using var sessionC = new WorkspaceSessionManager([countingC], cacheC, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var snapAll = await sessionC.GetOrLoadAsync(
                    csproj,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "all"));
                Assert.Equal(0, countingC.ExtractCalls);
                Assert.Equal(baselineAllWarnings, snapAll.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning));

                var snapAllElevated = await sessionC.GetOrLoadAsync(
                    csproj,
                    options: new ExtractionOptions(
                        IncludeAnalyzerDiagnostics: true,
                        AnalyzerProfile: "all",
                        ElevateAnalyzerSeverity: true));
                Assert.Equal(0, countingC.ExtractCalls);
                Assert.True(
                    snapAllElevated.Graph.AnalyzerDiagnostics.Count(d => d.Severity >= RuleSeverity.Warning) >= baselineArchWarnings);
            }

            // Fallback safety: if a persistent cache returns a snapshot WITHOUT an attached raw bundle,
            // WorkspaceSessionManager must re-extract instead of returning potentially wrong-profile diagnostics.
            using (var roslynFallback = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false))
            {
                var bundlelessSnapshot = new ArchitectureSnapshot(
                    "stale-id",
                    csproj,
                    DateTimeOffset.UtcNow,
                    new CodeGraph(
                        tempDir,
                        [],
                        [],
                        new CodeGraphOptions
                        {
                            AnalyzerDiagnostics = [
                                new AnalyzerDiagnostic("CA9999", "Stale", "Design", RuleSeverity.Warning, "Stale", null, "LeakApp")
                            ]
                        }
                    ));
                var stubCache = new BundlelessPersistentCache(bundlelessSnapshot);
                var countingFallback = new CountingExtractor(roslynFallback);
                using var sessionFallback = new WorkspaceSessionManager([countingFallback], stubCache, workspaceHooks: RoslynRuntimeWorkspaceHooks.Instance);
                var fresh = await sessionFallback.GetOrLoadAsync(
                    csproj,
                    options: new ExtractionOptions(IncludeAnalyzerDiagnostics: true, AnalyzerProfile: "project"));
                Assert.Equal(1, countingFallback.ExtractCalls);
                Assert.DoesNotContain(fresh.Graph.AnalyzerDiagnostics, d => d.Id == "CA9999");
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task SampleAndExampleProjectNamesUnderSrc_ExcludedInRoslynAndIl_WithFullParity()
    {
        // Unit coverage for all prefix/suffix/exact forms and non-matching production names
        foreach (var sampleName in new[]
        {
            "Sample.AspNetCore", "Samples.Web", "Example.Cli", "Examples.Demo",
            "Mapster.Sample", "Mapster.Samples", "Mapster.Example", "Mapster.Examples",
            "Sample", "Samples", "Example", "Examples",
            "sample.lower", "CORE.EXAMPLE"
        })
        {
            Assert.True(CsprojMetadataReader.IsSampleOrExampleProjectName(sampleName), $"Expected '{sampleName}' to match.");
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject(sampleName, $"src/{sampleName}/{sampleName}.csproj", "."));
        }

        foreach (var prodName in new[] { "Core", "BlazorSample", "GenSample", "SampledData", "ExampleEngine", "Mapster.Core" })
        {
            Assert.False(CsprojMetadataReader.IsSampleOrExampleProjectName(prodName), $"Expected '{prodName}' NOT to match.");
        }

        var tempDir = CreateTempDir("sample-src-exclusion");
        try
        {
            var projectEntries = new[]
            {
                ("src/Core/Core.csproj", "Core"),
                ("src/BlazorSample/BlazorSample.csproj", "BlazorSample"),
                ("src/Sample.AspNetCore/Sample.AspNetCore.csproj", "Sample.AspNetCore"),
                ("src/Samples.Web/Samples.Web.csproj", "Samples.Web"),
                ("src/Example.Cli/Example.Cli.csproj", "Example.Cli"),
                ("src/Examples.Demo/Examples.Demo.csproj", "Examples.Demo"),
                ("src/Core.Sample/Core.Sample.csproj", "Core.Sample"),
                ("src/Core.Examples/Core.Examples.csproj", "Core.Examples"),
                ("src/Sample/Sample.csproj", "Sample")
            };

            var slnxLines = string.Join(
                Environment.NewLine,
                projectEntries.Select(p => $"  <Project Path=\"{p.Item1}\" />"));
            WriteFile(tempDir, "SampleExclusion.slnx", $"<Solution>\n{slnxLines}\n</Solution>");

            foreach (var (relPath, ns) in projectEntries)
            {
                WriteFile(tempDir, relPath, """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                    </Project>
                    """);
                WriteFile(tempDir, Path.GetDirectoryName(relPath) + "/Widget.cs", $"namespace {ns}; public sealed class Widget {{}}");
            }

            var slnxPath = Path.Combine(tempDir, "SampleExclusion.slnx");
            await RunDotnetBuildAsync(slnxPath, tempDir);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var roslynSnap = await roslyn.ExtractAsync(slnxPath, new ExtractionOptions(IncludeTestProjects: false));

            var il = new MetadataCodeGraphExtractor();
            var ilSnap = await il.ExtractAsync(slnxPath, new ExtractionOptions(IncludeTestProjects: false));

            var expectedProd = new[] { "BlazorSample", "Core" };
            Assert.Equal(expectedProd, roslynSnap.Graph.Projects.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            Assert.Equal(7, roslynSnap.Graph.ExcludedTestProjectCount);

            // 100% parity between Roslyn and IL backends
            Assert.Equal(expectedProd, ilSnap.Graph.Projects.Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
            Assert.Equal(roslynSnap.Graph.ExcludedTestProjectCount, ilSnap.Graph.ExcludedTestProjectCount);

            // IncludeTestProjects=true retains all 9 projects in both backends
            var roslynAll = await roslyn.ExtractAsync(slnxPath, new ExtractionOptions(IncludeTestProjects: true));
            var ilAll = await il.ExtractAsync(slnxPath, new ExtractionOptions(IncludeTestProjects: true));
            Assert.Equal(9, roslynAll.Graph.Projects.Count);
            Assert.Equal(9, ilAll.Graph.Projects.Count);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task PackAsTool_AndGeneratePackageOnBuildOverridingDirectoryBuildProps_TagProjectTypeAndMethodNodes()
    {
        var tempDir = CreateTempDir("packastool-reusable");
        try
        {
            WriteFile(tempDir, "MapsterShape.slnx", """
                <Solution>
                  <Project Path="src/Mapster.Tool/Mapster.Tool.csproj" />
                  <Project Path="src/ExpressionDebugger/ExpressionDebugger.csproj" />
                  <Project Path="src/InternalAppLib/InternalAppLib.csproj" />
                  <Project Path="src/ExplicitOptOut/ExplicitOptOut.csproj" />
                </Solution>
                """);

            // Mirrors Mapster/src/Directory.Build.props: defaults IsPackable=false & GeneratePackageOnBuild=false with shared PackageTags
            WriteFile(tempDir, "src/Directory.Build.props", """
                <Project>
                  <PropertyGroup>
                    <IsPackable>false</IsPackable>
                    <GeneratePackageOnBuild>false</GeneratePackageOnBuild>
                    <PackageTags>Mapper;Shared</PackageTags>
                  </PropertyGroup>
                </Project>
                """);

            WriteFile(tempDir, "src/Mapster.Tool/Mapster.Tool.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <IsPackable>true</IsPackable>
                    <PackAsTool>True</PackAsTool>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/Mapster.Tool/Program.cs", """
                namespace Mapster.Tool;
                public static class Program { public static void Main() {} }
                """);

            // Sets GeneratePackageOnBuild=True locally without repeating IsPackable=true; 0 in-solution ProjectReference consumers;
            // declares public static extension class in namespace System.Linq.Expressions.
            WriteFile(tempDir, "src/ExpressionDebugger/ExpressionDebugger.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <GeneratePackageOnBuild>True</GeneratePackageOnBuild>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/ExpressionDebugger/ExpressionDebuggerExtensions.cs", """
                namespace System.Linq.Expressions
                {
                    public static class ExpressionDebuggerExtensions
                    {
                        public static T CompileWithDebugInfo<T>(T value) => value;
                    }
                }
                """);

            WriteFile(tempDir, "src/InternalAppLib/InternalAppLib.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/InternalAppLib/Helper.cs", "namespace InternalAppLib; public sealed class Helper { public void Run() {} }");

            WriteFile(tempDir, "src/ExplicitOptOut/ExplicitOptOut.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <GeneratePackageOnBuild>True</GeneratePackageOnBuild>
                    <IsPackable>false</IsPackable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/ExplicitOptOut/OptOut.cs", "namespace ExplicitOptOut; public sealed class OptOut { public void Run() {} }");

            var slnxPath = Path.Combine(tempDir, "MapsterShape.slnx");
            await RunDotnetBuildAsync(slnxPath, tempDir);

            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var roslynSnap = await roslyn.ExtractAsync(slnxPath, new ExtractionOptions(IncludeMethods: true));

            var toolProj = roslynSnap.Graph.FindNode("project:Mapster.Tool");
            Assert.NotNull(toolProj);
            Assert.Equal("true", toolProj!.Metadata?.GetValueOrDefault("isPackAsTool"));
            Assert.Null(toolProj.Metadata?.GetValueOrDefault("isReusableLibrary"));

            var exprProj = roslynSnap.Graph.FindNode("project:ExpressionDebugger");
            Assert.NotNull(exprProj);
            Assert.Equal("true", exprProj!.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Null(exprProj.Metadata?.GetValueOrDefault("isPackAsTool"));

            var exprType = roslynSnap.Graph.FindNode("System.Linq.Expressions.ExpressionDebuggerExtensions");
            Assert.NotNull(exprType);
            Assert.Equal("true", exprType!.Metadata?.GetValueOrDefault("isReusableLibrary"));

            var exprMethod = roslynSnap.Graph.GetNodes(NodeKind.Method)
                .Single(m => m.ProjectName == "ExpressionDebugger" && m.Name == "CompileWithDebugInfo");
            Assert.Equal("true", exprMethod.Metadata?.GetValueOrDefault("isReusableLibrary"));

            var internalProj = roslynSnap.Graph.FindNode("project:InternalAppLib");
            Assert.NotNull(internalProj);
            Assert.Null(internalProj!.Metadata?.GetValueOrDefault("isReusableLibrary"));

            var optOutProj = roslynSnap.Graph.FindNode("project:ExplicitOptOut");
            Assert.NotNull(optOutProj);
            Assert.Null(optOutProj!.Metadata?.GetValueOrDefault("isReusableLibrary"));

            // End-to-end dead-code check: CompileWithDebugInfo<T> must NOT be flagged under profile="auto"
            var deadCode = new DeadCodeAnalyzer().Analyze(roslynSnap.Graph, scope: NodeKind.Method, profile: "auto");
            Assert.DoesNotContain(deadCode.Candidates, c => c.NodeId == exprMethod.Id);

            // IL backend parity for project metadata
            var il = new MetadataCodeGraphExtractor();
            var ilSnap = await il.ExtractAsync(slnxPath, new ExtractionOptions(IncludeMethods: false));
            Assert.Equal("true", ilSnap.Graph.FindNode("project:Mapster.Tool")?.Metadata?.GetValueOrDefault("isPackAsTool"));
            Assert.Equal("true", ilSnap.Graph.FindNode("project:ExpressionDebugger")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Null(ilSnap.Graph.FindNode("project:InternalAppLib")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
            Assert.Null(ilSnap.Graph.FindNode("project:ExplicitOptOut")?.Metadata?.GetValueOrDefault("isReusableLibrary"));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void SqliteGraphCache_BaseSchemaVersion_Is38()
    {
        var schemaField = typeof(SqliteGraphCache).GetField("BaseSchemaVersion", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(schemaField);
        Assert.Equal(38, (int)schemaField!.GetRawConstantValue()!);
    }

    private sealed class CountingExtractor(ICodeGraphExtractor inner) : ICodeGraphExtractor
    {
        public int ExtractCalls { get; private set; }
        public string Name => inner.Name;
        public bool CanHandle(string targetPath) => inner.CanHandle(targetPath);

        public async Task<ArchitectureSnapshot> ExtractAsync(
            string targetPath,
            ExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ExtractCalls++;
            return await inner.ExtractAsync(targetPath, options, cancellationToken);
        }
    }

    private sealed class BundlelessPersistentCache(ArchitectureSnapshot snapshot) : IPersistentGraphCache
    {
        public bool TryGet(string cacheKey, string contentFingerprint, out ArchitectureSnapshot? cached)
        {
            cached = snapshot;
            return true;
        }

        public bool TryGetWithWatchedRoots(
            string cacheKey,
            Func<IReadOnlyList<string>, IReadOnlyList<string>, string> fingerprintEvaluator,
            out ArchitectureSnapshot? cached,
            out IReadOnlyList<string> watchedRoots,
            out IReadOnlyList<string> extraFiles)
        {
            _ = fingerprintEvaluator([], []);
            cached = snapshot;
            watchedRoots = [];
            extraFiles = [];
            return true;
        }

        public void Set(string cacheKey, string contentFingerprint, ArchitectureSnapshot snap) { }
        public void Invalidate(string cacheKey) { }
    }
}

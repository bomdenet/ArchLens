using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ArchLens.Extraction.Metadata;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using ArchLens.Model;

namespace ArchLens.Tests;

public sealed class V0162ExtractionMcpTests
{
    private static string CreateTempDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-v0162-{prefix}-{Guid.NewGuid():N}");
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
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup races on Windows
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        int timeoutSeconds = 30)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)!;
        try { proc.StandardInput.Close(); } catch { }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token);
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<string> ReadLineWithTimeoutAsync(StreamReader reader, TimeSpan timeout, string stepDescription)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            var line = await reader.ReadLineAsync(cts.Token);
            Assert.False(line is null, $"MCP server closed stdout unexpectedly while awaiting response for {stepDescription}.");
            return line!;
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"Timed out after {timeout.TotalSeconds:0.#}s waiting for MCP stdio response ({stepDescription}) — likely Windows stdin pipe inheritance deadlock.");
            throw;
        }
    }

    [Fact]
    public async Task McpStdio_DiffGitRefAndResetBaseline_DoesNotDeadlockOnOpenStdinPipe()
    {
        var gitRepoDir = CreateTempDir("mcp-stdio-git");
        var nonGitDir = CreateTempDir("mcp-stdio-nongit");
        try
        {
            // 1. Create a real minimal C# git repo
            WriteFile(gitRepoDir, "DemoApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(gitRepoDir, "Greeter.cs", """
                namespace DemoApp;

                public sealed class Greeter
                {
                    public string Greet(string name) => $"Hello, {name}!";
                }
                """);
            WriteFile(gitRepoDir, ".gitignore", "bin/\nobj/\n");

            var (initExit, _, initErr) = await RunCommandAsync("git", ["init"], gitRepoDir);
            Assert.True(initExit == 0, $"git init failed: {initErr}");
            Assert.Equal(0, (await RunCommandAsync("git", ["config", "user.email", "test@archlens.local"], gitRepoDir)).ExitCode);
            Assert.Equal(0, (await RunCommandAsync("git", ["config", "user.name", "ArchLens Test"], gitRepoDir)).ExitCode);
            Assert.Equal(0, (await RunCommandAsync("git", ["add", "."], gitRepoDir)).ExitCode);
            var (commitExit, _, commitErr) = await RunCommandAsync("git", ["commit", "-m", "initial"], gitRepoDir);
            Assert.True(commitExit == 0, $"git commit failed: {commitErr}");

            // Build once so MSBuildWorkspace has project.assets.json cleanly restored
            var (buildGitExit, _, buildGitErr) = await RunCommandAsync("dotnet", ["build", "DemoApp.csproj", "--nologo", "-v", "quiet"], gitRepoDir, timeoutSeconds: 60);
            Assert.True(buildGitExit == 0, $"dotnet build git repo failed: {buildGitErr}");

            // 2. Create a real minimal non-git C# directory
            WriteFile(nonGitDir, "PlainApp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(nonGitDir, "Worker.cs", """
                namespace PlainApp;

                public sealed class Worker
                {
                    public int Compute(int x) => x * 2;
                }
                """);
            var (buildNonGitExit, _, buildNonGitErr) = await RunCommandAsync("dotnet", ["build", "PlainApp.csproj", "--nologo", "-v", "quiet"], nonGitDir, timeoutSeconds: 60);
            Assert.True(buildNonGitExit == 0, $"dotnet build non-git dir failed: {buildNonGitErr}");

            // 3. Launch live ArchLens.Mcp.dll over real redirected stdio pipes and keep stdin OPEN
            var mcpDll = typeof(ArchLensTools).Assembly.Location;
            Assert.True(File.Exists(mcpDll), $"Expected MCP assembly at '{mcpDll}'.");

            var psi = new ProcessStartInfo("dotnet", $"\"{mcpDll}\"")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.Environment["ARCHLENS_FEEDBACK_MODE"] = "off";

            using var mcpProc = Process.Start(psi)!;
            var stderrTask = mcpProc.StandardError.ReadToEndAsync();
            try
            {
                // Initialize MCP session (keep StandardInput open throughout!)
                await mcpProc.StandardInput.WriteLineAsync(
                    """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"v0162-test","version":"1.0"}}}""");
                await mcpProc.StandardInput.FlushAsync();
                var initResp = await ReadLineWithTimeoutAsync(mcpProc.StandardOutput, TimeSpan.FromSeconds(15), "initialize");
                Assert.Contains("\"id\":1", initResp, StringComparison.Ordinal);

                await mcpProc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
                await mcpProc.StandardInput.FlushAsync();

                // Call 1: diff(resetBaseline: true) on git repo (invokes TryGetGitHeadSha -> git rev-parse HEAD)
                var reqResetGit = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 2,
                    method = "tools/call",
                    @params = new
                    {
                        name = "diff",
                        arguments = new { path = gitRepoDir, resetBaseline = true }
                    }
                });
                await mcpProc.StandardInput.WriteLineAsync(reqResetGit);
                await mcpProc.StandardInput.FlushAsync();
                var resetGitResp = await ReadLineWithTimeoutAsync(mcpProc.StandardOutput, TimeSpan.FromSeconds(45), "diff(resetBaseline=true, git repo)");
                using (var doc = JsonDocument.Parse(resetGitResp))
                {
                    var result = doc.RootElement.GetProperty("result");
                    Assert.False(result.TryGetProperty("isError", out var errProp) && errProp.GetBoolean(), $"Unexpected error: {resetGitResp}");
                    var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                    using var payload = JsonDocument.Parse(text);
                    Assert.Equal("baseline_set", payload.RootElement.GetProperty("status").GetString());
                }

                // Call 2: diff(gitRef: "HEAD") on git repo (invokes git rev-parse, git worktree add/remove/prune, dotnet restore, git show)
                var reqGitRef = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 3,
                    method = "tools/call",
                    @params = new
                    {
                        name = "diff",
                        arguments = new { path = gitRepoDir, gitRef = "HEAD" }
                    }
                });
                await mcpProc.StandardInput.WriteLineAsync(reqGitRef);
                await mcpProc.StandardInput.FlushAsync();
                var gitRefResp = await ReadLineWithTimeoutAsync(mcpProc.StandardOutput, TimeSpan.FromSeconds(90), "diff(gitRef=HEAD)");
                using (var doc = JsonDocument.Parse(gitRefResp))
                {
                    var result = doc.RootElement.GetProperty("result");
                    Assert.False(result.TryGetProperty("isError", out var errProp) && errProp.GetBoolean(), $"Unexpected error: {gitRefResp}");
                    var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                    using var payload = JsonDocument.Parse(text);
                    Assert.StartsWith("git:HEAD", payload.RootElement.GetProperty("baselineSource").GetString()!, StringComparison.Ordinal);
                }

                // Call 3: diff(resetBaseline: true) on non-git directory (git rev-parse HEAD exits non-zero; must NOT deadlock)
                var reqNonGit = JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = 4,
                    method = "tools/call",
                    @params = new
                    {
                        name = "diff",
                        arguments = new { path = nonGitDir, resetBaseline = true }
                    }
                });
                await mcpProc.StandardInput.WriteLineAsync(reqNonGit);
                await mcpProc.StandardInput.FlushAsync();
                var nonGitResp = await ReadLineWithTimeoutAsync(mcpProc.StandardOutput, TimeSpan.FromSeconds(45), "diff(resetBaseline=true, non-git dir)");
                using (var doc = JsonDocument.Parse(nonGitResp))
                {
                    var result = doc.RootElement.GetProperty("result");
                    Assert.False(result.TryGetProperty("isError", out var errProp) && errProp.GetBoolean(), $"Unexpected error: {nonGitResp}");
                    var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
                    using var payload = JsonDocument.Parse(text);
                    Assert.Equal("baseline_set", payload.RootElement.GetProperty("status").GetString());
                }

                // Clean shutdown
                mcpProc.StandardInput.Close();
                var stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.True(mcpProc.WaitForExit(10_000), "MCP server did not exit cleanly after closing stdin.");
                Assert.Equal(string.Empty, stderr.Trim());

                // Ensure ephemeral worktree was cleaned up
                var (wtExit, wtOut, _) = await RunCommandAsync("git", ["worktree", "list", "--porcelain"], gitRepoDir);
                Assert.Equal(0, wtExit);
                var worktreeLines = wtOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(l => l.StartsWith("worktree ", StringComparison.Ordinal))
                    .ToList();
                Assert.Single(worktreeLines);
            }
            finally
            {
                if (!mcpProc.HasExited)
                {
                    try { mcpProc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        finally
        {
            TryDeleteDir(gitRepoDir);
            TryDeleteDir(nonGitDir);
        }
    }

    [Fact]
    public void SanitizeWorkspaceDiagnosticList_FiltersLocalizedNuGetAuditAndNonCSharpProjects_AndSchemaVersionIs36()
    {
        var diags = new List<ExtractionDiagnostic>
        {
            // Localized Russian NuGet Audit without NU190x code (RestSharp / eShopOnWeb repro)
            new(ExtractionDiagnosticSeverity.Warning,
                "Msbuild failed when processing the file 'C:\\repo\\RestSharp.csproj' with message: У пакета \"Microsoft.Build.Tasks.Git\" 8.0.0 есть известная уязвимость https://github.com/advisories/GHSA-aaaa-bbbb-cccc",
                "MSBuildWorkspace"),
            // English NuGet Audit without NU190x code (MSBuildWorkspace strips code)
            new(ExtractionDiagnosticSeverity.Warning,
                "Msbuild failed when processing the file 'C:\\repo\\Web.csproj' with message: Package 'System.Text.Json' 8.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-1111-2222-3333",
                "MSBuildWorkspace"),
            // English known vulnerability without URL
            new(ExtractionDiagnosticSeverity.Warning,
                "Package 'Azure.Identity' 1.10.0 has a known moderate severity vulnerability",
                "MSBuildWorkspace"),
            // Benign non-C# VS solution companion project warnings (eShopOnWeb docker-compose.dcproj, etc.)
            new(ExtractionDiagnosticSeverity.Warning,
                "Cannot open project 'C:\\repo\\docker-compose.dcproj' because the file extension '.dcproj' is not associated with a language.",
                "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning,
                "Cannot open project 'C:\\repo\\frontend.esproj' because the file extension '.esproj' is not associated with a language.",
                "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning,
                "Не удалось открыть проект 'C:\\repo\\db\\Schema.sqlproj'.",
                "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning,
                "Unsupported project 'C:\\repo\\setup\\Installer.vdproj'",
                "MSBuildWorkspace"),
            new(ExtractionDiagnosticSeverity.Warning,
                "Unsupported project 'C:\\repo\\shared\\Shared.shproj'",
                "MSBuildWorkspace"),
            // Real C# project MSBuild failure MUST be preserved
            new(ExtractionDiagnosticSeverity.Warning,
                "MSB4019: The imported project 'C:\\missing.targets' was not found. [C:\\repo\\Web.csproj]",
                "MSBuildWorkspace")
        };

        RoslynCodeGraphExtractor.SanitizeWorkspaceDiagnosticList(
            diags,
            selectedCsprojFileNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RestSharp.csproj", "Web.csproj" },
            excludedProjectMarkers: new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var remaining = Assert.Single(diags);
        Assert.Contains("MSB4019", remaining.Message, StringComparison.Ordinal);

        var schemaField = typeof(SqliteGraphCache).GetField("BaseSchemaVersion", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(schemaField);
        Assert.True((int)schemaField!.GetRawConstantValue()! >= 36);
    }

    [Fact]
    public async Task BuildAutomationAndExamplesExclusion_AndShallowSourceSolutionDiscovery_WorkInRoslynAndIl()
    {
        var tempDir = CreateTempDir("bogus-shape");
        try
        {
            // Bogus-shaped repo: no root .sln, solution is 1 level deep in Source/BogusDemo.sln,
            // plus Examples/ has its own .sln and .csproj, plus Source/Builder/Builder.csproj is a NUKE build project.
            WriteFile(tempDir, "Source/BogusDemo.sln", """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "BogusDemo", "BogusDemo\BogusDemo.csproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Builder", "Builder\Builder.csproj", "{22222222-2222-2222-2222-222222222222}"
                EndProject
                Global
                	GlobalSection(SolutionConfigurationPlatforms) = preSolution
                		Debug|Any CPU = Debug|Any CPU
                		Release|Any CPU = Release|Any CPU
                	EndGlobalSection
                EndGlobal
                """);

            WriteFile(tempDir, "Source/BogusDemo/BogusDemo.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Source/BogusDemo/Faker.cs", "namespace BogusDemo; public sealed class Faker { public string Next() => \"ok\"; }");

            WriteFile(tempDir, "Source/Builder/Builder.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <NukeRootDirectory>..</NukeRootDirectory>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Nuke.Common" Version="9.0.0" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "Source/Builder/Build.cs", "namespace Builder; public sealed class Build { public static void Main() {} }");

            // Examples directory with its own .sln and .csproj (previously caused nestedSln.Count > 1 fallback)
            WriteFile(tempDir, "Examples/GettingStarted/GettingStarted.sln", """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "GettingStarted", "GettingStarted.csproj", "{33333333-3333-3333-3333-333333333333}"
                EndProject
                """);
            WriteFile(tempDir, "Examples/GettingStarted/GettingStarted.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Examples/GettingStarted/Program.cs", "namespace GettingStarted; public sealed class Demo {}");

            // Additional build-automation & Examples unit assertions
            WriteFile(tempDir, "build/CakeBuild.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Cake.Frosting" Version="4.0.0" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "tools/CakeCoreBuild/CakeCoreBuild.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Cake.Core" Version="4.0.0" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "_build/_build.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "src/MyApp.Builder/MyApp.Builder.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);

            var builderCsproj = Path.Combine(tempDir, "Source", "Builder", "Builder.csproj");
            var cakeFrostingCsproj = Path.Combine(tempDir, "build", "CakeBuild.csproj");
            var cakeCoreCsproj = Path.Combine(tempDir, "tools", "CakeCoreBuild", "CakeCoreBuild.csproj");
            var nukeUnderscoreCsproj = Path.Combine(tempDir, "_build", "_build.csproj");
            var exampleCsproj = Path.Combine(tempDir, "Examples", "GettingStarted", "GettingStarted.csproj");
            var prodBuilderCsproj = Path.Combine(tempDir, "src", "MyApp.Builder", "MyApp.Builder.csproj");
            var bogusCsproj = Path.Combine(tempDir, "Source", "BogusDemo", "BogusDemo.csproj");

            var metaByPath = new Dictionary<string, CsprojMetadata>(StringComparer.OrdinalIgnoreCase)
            {
                [builderCsproj] = CsprojMetadataReader.Read(builderCsproj),
                [cakeFrostingCsproj] = CsprojMetadataReader.Read(cakeFrostingCsproj),
                [cakeCoreCsproj] = CsprojMetadataReader.Read(cakeCoreCsproj),
                [nukeUnderscoreCsproj] = CsprojMetadataReader.Read(nukeUnderscoreCsproj),
                [exampleCsproj] = CsprojMetadataReader.Read(exampleCsproj),
                [prodBuilderCsproj] = CsprojMetadataReader.Read(prodBuilderCsproj),
                [bogusCsproj] = CsprojMetadataReader.Read(bogusCsproj)
            };

            Assert.True(metaByPath[builderCsproj].IsBuildAutomationProject);
            Assert.True(metaByPath[cakeFrostingCsproj].IsBuildAutomationProject);
            Assert.True(metaByPath[cakeCoreCsproj].IsBuildAutomationProject);
            Assert.False(metaByPath[prodBuilderCsproj].IsBuildAutomationProject);

            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("Builder", builderCsproj, tempDir, metaByPath));
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("CakeBuild", cakeFrostingCsproj, tempDir, metaByPath));
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("CakeCoreBuild", cakeCoreCsproj, tempDir, metaByPath));
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("_build", nukeUnderscoreCsproj, tempDir, metaByPath));
            Assert.True(CsprojMetadataReader.IsAuxiliaryProject("GettingStarted", exampleCsproj, tempDir, metaByPath));
            Assert.False(CsprojMetadataReader.IsAuxiliaryProject("MyApp.Builder", prodBuilderCsproj, tempDir, metaByPath));
            Assert.False(CsprojMetadataReader.IsAuxiliaryProject("BogusDemo", bogusCsproj, tempDir, metaByPath));

            // 1. Shallow Source/ solution discovery resolves Source/BogusDemo.sln (ignoring Examples/*.sln)
            var resolved = RoslynCodeGraphExtractor.ResolveTargetFile(tempDir);
            Assert.Equal(Path.GetFullPath(Path.Combine(tempDir, "Source", "BogusDemo.sln")), resolved, ignoreCase: true);

            // 2. Build ONLY the production project (Builder.csproj with Nuke.Common is NOT built/restored, matching Bogus)
            var (buildExit, _, buildErr) = await RunCommandAsync(
                "dotnet", ["build", bogusCsproj, "--nologo", "-v", "quiet"], tempDir, timeoutSeconds: 60);
            Assert.True(buildExit == 0, $"dotnet build BogusDemo failed: {buildErr}");

            // 3. Full Roslyn extraction from repo root loads ONLY BogusDemo (1/1 non-degraded)
            using var roslyn = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var roslynSnap = await roslyn.ExtractAsync(tempDir, new ExtractionOptions(IncludeTestProjects: false));
            var roslynProj = Assert.Single(roslynSnap.Graph.Projects);
            Assert.Equal("BogusDemo", roslynProj.Name);
            Assert.NotNull(roslynSnap.Graph.LoadStatus);
            Assert.False(roslynSnap.Graph.LoadStatus!.Degraded);
            Assert.Equal(1, roslynSnap.Graph.LoadStatus.ProjectsExpected);
            Assert.Equal(1, roslynSnap.Graph.LoadStatus.ProjectsLoaded);

            // 4. Full IL extraction from repo root matches Roslyn 1:1 (1/1 non-degraded, Builder & Examples excluded)
            var il = new MetadataCodeGraphExtractor();
            var ilSnap = await il.ExtractAsync(tempDir, new ExtractionOptions(IncludeTestProjects: false));
            var ilProj = Assert.Single(ilSnap.Graph.Projects);
            Assert.Equal("BogusDemo", ilProj.Name);
            Assert.NotNull(ilSnap.Graph.LoadStatus);
            Assert.False(ilSnap.Graph.LoadStatus!.Degraded);
            Assert.Equal(1, ilSnap.Graph.LoadStatus.ProjectsExpected);
            Assert.Equal(1, ilSnap.Graph.LoadStatus.ProjectsLoaded);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void ResolveTargetFile_ShallowSrcSlnxPreferredAndNestedFallbackPreserved()
    {
        var tempDir = CreateTempDir("shallow-src-slnx");
        var nestedDir = CreateTempDir("nested-fallback");
        try
        {
            // Case 1: src/ has .slnx and .sln -> prefers .slnx over .sln even if Examples/ also has .sln
            WriteFile(tempDir, "src/MyLib.slnx", "<Solution />");
            WriteFile(tempDir, "src/Legacy.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n");
            WriteFile(tempDir, "Examples/Sample/Sample.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n");

            var diags = new List<ExtractionDiagnostic>();
            var resolved = RoslynCodeGraphExtractor.ResolveTargetFile(tempDir, diags);
            Assert.Equal(Path.GetFullPath(Path.Combine(tempDir, "src", "MyLib.slnx")), resolved, ignoreCase: true);
            Assert.Contains(diags, d => d.Message.Contains("Multiple solution files found", StringComparison.OrdinalIgnoreCase));

            // Case 2: No src/ or Source/ solution -> preserves existing recursive single-solution fallback
            WriteFile(nestedDir, "sub/deep/OnlySolution.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n");
            var fallbackResolved = RoslynCodeGraphExtractor.ResolveTargetFile(nestedDir);
            Assert.Equal(Path.GetFullPath(Path.Combine(nestedDir, "sub", "deep", "OnlySolution.sln")), fallbackResolved, ignoreCase: true);
        }
        finally
        {
            TryDeleteDir(tempDir);
            TryDeleteDir(nestedDir);
        }
    }
}

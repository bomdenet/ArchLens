using System.Diagnostics;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;

namespace ArchLens.Tests;

public sealed class AnalyzerLockRegressionTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-analyzer-lock-{Guid.NewGuid():N}");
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
            Arguments = $"build \"{targetPath}\" --nologo -v quiet --disable-build-servers -p:NuGetAudit=false",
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
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            Assert.Fail($"dotnet build failed with exit code {proc.ExitCode}: {stdout}\n{stderr}");
        }
    }

    private static void AssertFileCanBeOverwritten(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        var temp = path + ".replace-probe";
        File.WriteAllBytes(temp, bytes);
        File.Copy(temp, path, overwrite: true);
        File.Delete(temp);
    }

    private static string AnalyzerProject(string extraReferences = "") => $$"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>netstandard2.0</TargetFramework>
            <IsRoslynComponent>true</IsRoslynComponent>
            <AssemblyName>AnalyzerFixture</AssemblyName>
            <EnforceExtendedAnalyzerRules>true</EnforceExtendedAnalyzerRules>
            <IncludeBuildOutput>false</IncludeBuildOutput>
            <LangVersion>latest</LangVersion>
            <NoWarn>$(NoWarn);RS1036;RS2008</NoWarn>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="5.12.0" PrivateAssets="all" />
            {{extraReferences}}
          </ItemGroup>
        </Project>
        """;

    private static string AnalyzerSource(string ruleId, string marker) => $$"""
        using System.Collections.Immutable;
        using Microsoft.CodeAnalysis;
        using Microsoft.CodeAnalysis.Diagnostics;

        [DiagnosticAnalyzer(LanguageNames.CSharp)]
        public sealed class FixtureAnalyzer : DiagnosticAnalyzer
        {
            public const string Marker = "{{marker}}";

            public static readonly DiagnosticDescriptor Rule = new(
                "{{ruleId}}", "Fixture rule", "Type {0} flagged by fixture analyzer", "Design",
                DiagnosticSeverity.Info, isEnabledByDefault: true);

            public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

            public override void Initialize(AnalysisContext context)
            {
                context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
                context.EnableConcurrentExecution();
                context.RegisterSymbolAction(ctx =>
                {
                    var symbol = (INamedTypeSymbol)ctx.Symbol;
                    if (symbol.Name == "FlaggedClass")
                    {
                        ctx.ReportDiagnostic(Diagnostic.Create(Rule, symbol.Locations[0], symbol.Name));
                    }
                }, SymbolKind.NamedType);
            }
        }
        """;

    [Fact]
    public async Task ExtractAsync_AnalyzerFromProjectReference_DoesNotLockDllAndPicksUpRebuiltAnalyzer()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Analyzer/AnalyzerFixture.csproj", AnalyzerProject());
            WriteFile(tempDir, "Analyzer/FixtureAnalyzer.cs", AnalyzerSource("FIX001", "v1"));
            WriteFile(tempDir, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>FixtureApp</AssemblyName>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Analyzer\AnalyzerFixture.csproj"
                                      OutputItemType="Analyzer"
                                      ReferenceOutputAssembly="false"
                                      PrivateAssets="all" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "App/FlaggedClass.cs", "public class FlaggedClass { }");

            var appDir = Path.Combine(tempDir, "App");
            var appCsproj = Path.Combine(appDir, "App.csproj");
            var analyzerDll = Path.Combine(tempDir, "Analyzer", "bin", "Debug", "netstandard2.0", "AnalyzerFixture.dll");

            await RunDotnetBuildAsync(appCsproj, appDir);
            Assert.True(File.Exists(analyzerDll), $"Expected analyzer output at {analyzerDll}");

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: true);
            var options = new ExtractionOptions(
                IncludeAnalyzerDiagnostics: true,
                AnalyzerCategories: ["all"],
                AnalyzerProfile: "all");

            var first = await extractor.ExtractAsync(appCsproj, options);
            var firstRule = Assert.Single(first.Graph.AnalyzerDiagnostics, d => d.Id.StartsWith("FIX", StringComparison.Ordinal));
            Assert.Equal("FIX001", firstRule.Id);
            Assert.Equal("Design", firstRule.Category);
            Assert.Contains("FlaggedClass", firstRule.Message);
            Assert.True(first.Graph.AnalyzersLoadedCount >= 1);

            // A loaded analyzer must not keep its source DLL locked (this is what broke dotnet build/MSB3021 on Windows).
            AssertFileCanBeOverwritten(analyzerDll);

            // Rebuilding the analyzer while the extractor still caches the previous load must succeed
            // and a fresh extraction must observe the rebuilt analyzer rule.
            WriteFile(tempDir, "Analyzer/FixtureAnalyzer.cs", AnalyzerSource("FIX002", "v2-rebuilt-with-a-longer-marker"));
            await RunDotnetBuildAsync(appCsproj, appDir);

            var second = await extractor.ExtractAsync(appCsproj, options);
            Assert.DoesNotContain(second.Graph.AnalyzerDiagnostics, d => d.Id == "FIX001");
            Assert.Contains(second.Graph.AnalyzerDiagnostics, d => d.Id == "FIX002");
            AssertFileCanBeOverwritten(analyzerDll);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task ExtractAsync_AnalyzerDependingOnAnotherAnalyzerFolder_ResolvesDependencyWithoutLocking()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Helper/Helper.csproj", AnalyzerProject().Replace("AnalyzerFixture", "AnalyzerHelper"));
            WriteFile(tempDir, "Helper/FixtureRules.cs", """
                using Microsoft.CodeAnalysis;

                public static class FixtureRules
                {
                    public static readonly DiagnosticDescriptor Rule = new(
                        "FIX010", "Helper rule", "Type {0} flagged by helper rule", "Design",
                        DiagnosticSeverity.Info, isEnabledByDefault: true);
                }
                """);

            // Private="false" keeps AnalyzerHelper.dll out of the analyzer's own output directory so the
            // loader must resolve it from the other analyzer reference directory registered for the project.
            WriteFile(tempDir, "Analyzer/AnalyzerFixture.csproj", AnalyzerProject(
                """<ProjectReference Include="..\Helper\Helper.csproj" Private="false" />"""));
            WriteFile(tempDir, "Analyzer/FixtureAnalyzer.cs", """
                using System.Collections.Immutable;
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.Diagnostics;

                [DiagnosticAnalyzer(LanguageNames.CSharp)]
                public sealed class FixtureAnalyzer : DiagnosticAnalyzer
                {
                    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(FixtureRules.Rule);

                    public override void Initialize(AnalysisContext context)
                    {
                        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
                        context.EnableConcurrentExecution();
                        context.RegisterSymbolAction(ctx =>
                        {
                            var symbol = (INamedTypeSymbol)ctx.Symbol;
                            if (symbol.Name == "FlaggedClass")
                            {
                                ctx.ReportDiagnostic(Diagnostic.Create(FixtureRules.Rule, symbol.Locations[0], symbol.Name));
                            }
                        }, SymbolKind.NamedType);
                    }
                }
                """);
            WriteFile(tempDir, "App/App.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <AssemblyName>FixtureApp</AssemblyName>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\Analyzer\AnalyzerFixture.csproj"
                                      OutputItemType="Analyzer"
                                      ReferenceOutputAssembly="false"
                                      PrivateAssets="all" />
                    <ProjectReference Include="..\Helper\Helper.csproj"
                                      OutputItemType="Analyzer"
                                      ReferenceOutputAssembly="false"
                                      PrivateAssets="all" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "App/FlaggedClass.cs", "public class FlaggedClass { }");

            var appDir = Path.Combine(tempDir, "App");
            var appCsproj = Path.Combine(appDir, "App.csproj");
            var analyzerDll = Path.Combine(tempDir, "Analyzer", "bin", "Debug", "netstandard2.0", "AnalyzerFixture.dll");
            var helperDll = Path.Combine(tempDir, "Helper", "bin", "Debug", "netstandard2.0", "AnalyzerHelper.dll");

            await RunDotnetBuildAsync(appCsproj, appDir);
            Assert.True(File.Exists(analyzerDll), $"Expected analyzer output at {analyzerDll}");
            Assert.True(File.Exists(helperDll), $"Expected helper output at {helperDll}");
            Assert.False(
                File.Exists(Path.Combine(Path.GetDirectoryName(analyzerDll)!, "AnalyzerHelper.dll")),
                "Test setup requires the helper dependency to live outside the analyzer output directory.");

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snapshot = await extractor.ExtractAsync(appCsproj, new ExtractionOptions(
                IncludeAnalyzerDiagnostics: true,
                AnalyzerCategories: ["all"],
                AnalyzerProfile: "all"));

            var rule = Assert.Single(snapshot.Graph.AnalyzerDiagnostics, d => d.Id == "FIX010");
            Assert.Contains("FlaggedClass", rule.Message);
            AssertFileCanBeOverwritten(analyzerDll);
            AssertFileCanBeOverwritten(helperDll);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }
}

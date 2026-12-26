using System.Diagnostics;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Application;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Runtime;
using Xunit;

namespace ArchLens.Tests;

public sealed class HotspotSignalsTests
{
    [Fact]
    public void CoverageReportParser_ParsesCoberturaAndOpenCover_AndMergesDuplicateFiles()
    {
        var tempDir = Directory.CreateTempSubdirectory("archlens-cov-");
        try
        {
            var coberturaPath = Path.Combine(tempDir.FullName, "cobertura.xml");
            var absFile = Path.Combine(tempDir.FullName, "src", "Core", "OrderService.cs");
            File.WriteAllText(coberturaPath, $"""
                <?xml version="1.0" encoding="utf-8"?>
                <coverage line-rate="0.5">
                  <packages>
                    <package name="Core">
                      <classes>
                        <class name="OrderService" filename="{absFile}">
                          <lines>
                            <line number="10" hits="1" />
                            <line number="11" hits="0" />
                          </lines>
                        </class>
                        <class name="OrderService.Nested" filename="src/Core/OrderService.cs">
                          <lines>
                            <line number="11" hits="2" />
                            <line number="12" hits="0" />
                          </lines>
                        </class>
                      </classes>
                    </package>
                  </packages>
                </coverage>
                """);

            var cob = CoverageReportParser.ParseFile(coberturaPath, tempDir.FullName);
            Assert.True(cob.TryGetValue("src/Core/OrderService.cs", out var cobInfo));
            Assert.Equal(2, cobInfo!.CoveredLines);
            Assert.Equal(3, cobInfo.TotalLines);
            Assert.Equal(2.0 / 3.0, cobInfo.LineRate, 3);

            var openCoverPath = Path.Combine(tempDir.FullName, "opencover.xml");
            File.WriteAllText(openCoverPath, $"""
                <?xml version="1.0" encoding="utf-8"?>
                <CoverageSession>
                  <Modules>
                    <Module>
                      <Files>
                        <File uid="1" fullPath="{absFile}" />
                      </Files>
                      <Classes>
                        <Class>
                          <Methods>
                            <Method>
                              <SequencePoints>
                                <SequencePoint vc="3" fileid="1" sl="10" />
                                <SequencePoint vc="0" fileid="1" sl="11" />
                                <SequencePoint vc="0" fileid="1" sl="12" />
                                <SequencePoint vc="1" fileid="1" sl="13" />
                              </SequencePoints>
                            </Method>
                          </Methods>
                        </Class>
                      </Classes>
                    </Module>
                  </Modules>
                </CoverageSession>
                """);

            var oc = CoverageReportParser.ParseFile(openCoverPath, tempDir.FullName);
            Assert.True(oc.TryGetValue("src/Core/OrderService.cs", out var ocInfo));
            Assert.Equal(2, ocInfo!.CoveredLines);
            Assert.Equal(4, ocInfo.TotalLines);
            Assert.Equal(0.5, ocInfo.LineRate, 3);

            var badPath = Path.Combine(tempDir.FullName, "bad.xml");
            File.WriteAllText(badPath, "<UnknownRoot />");
            Assert.Throws<InvalidDataException>(() => CoverageReportParser.ParseFile(badPath, tempDir.FullName));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GitChurnAnalyzer_CountsCommitsAndRenames_AndWarnsOutsideGitRepo()
    {
        var nonGitDir = Directory.CreateTempSubdirectory("archlens-nongit-");
        var gitDir = Directory.CreateTempSubdirectory("archlens-git-");
        try
        {
            var (empty, warn) = await GitChurnAnalyzer.CollectAsync(nonGitDir.FullName, 30);
            Assert.Empty(empty);
            Assert.False(string.IsNullOrWhiteSpace(warn));

            await RunGitAsync(gitDir.FullName, "init");
            await RunGitAsync(gitDir.FullName, "config user.email test@example.com");
            await RunGitAsync(gitDir.FullName, "config user.name Test");

            var srcDir = Path.Combine(gitDir.FullName, "src");
            Directory.CreateDirectory(srcDir);
            File.WriteAllText(Path.Combine(srcDir, "OldName.cs"), "class A {}\n");
            await RunGitAsync(gitDir.FullName, "add .");
            await RunGitAsync(gitDir.FullName, "commit -m init");

            File.Move(Path.Combine(srcDir, "OldName.cs"), Path.Combine(srcDir, "NewName.cs"));
            File.AppendAllText(Path.Combine(srcDir, "NewName.cs"), "// change\n");
            await RunGitAsync(gitDir.FullName, "add -A");
            await RunGitAsync(gitDir.FullName, "commit -m rename");

            var (churn, err) = await GitChurnAnalyzer.CollectAsync(gitDir.FullName, 30);
            Assert.Null(err);
            Assert.True(churn.TryGetValue("src/NewName.cs", out var info));
            Assert.Equal(1, info!.Commits);
            Assert.True(info.LinesAdded >= 1);
        }
        finally
        {
            nonGitDir.Delete(recursive: true);
            gitDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void HotspotsReportBuilder_RanksByRiskChurnAndCoverage_WithNamespaceAggregation()
    {
        var graph = new CodeGraph("/repo",
        [
            new CodeNode("Core.Hot", "Hot", "Core.Hot", NodeKind.Type, "Core")
            {
                Namespace = "Core",
                TypeKind = TypeKind.Class,
                CyclomaticComplexity = 12,
                CognitiveComplexity = 14,
                Lcom4 = 3,
                Location = new SourceLocation("src/Core/Hot.cs", 1)
            },
            new CodeNode("Core.Stable", "Stable", "Core.Stable", NodeKind.Type, "Core")
            {
                Namespace = "Core",
                TypeKind = TypeKind.Class,
                CyclomaticComplexity = 40,
                CognitiveComplexity = 50,
                Lcom4 = 1,
                Location = new SourceLocation("src/Core/Stable.cs", 1)
            },
            new CodeNode("Core.Hot.Run()", "Run", "Core.Hot.Run()", NodeKind.Method, "Core")
            {
                Namespace = "Core",
                ContainingTypeId = "Core.Hot",
                CyclomaticComplexity = 12,
                CognitiveComplexity = 14,
                Location = new SourceLocation("src/Core/Hot.cs", 5)
            },
            new CodeNode("Core.Stable.Run()", "Run", "Core.Stable.Run()", NodeKind.Method, "Core")
            {
                Namespace = "Core",
                ContainingTypeId = "Core.Stable",
                CyclomaticComplexity = 40,
                CognitiveComplexity = 50,
                Location = new SourceLocation("src/Core/Stable.cs", 5)
            }
        ], [], new CodeGraphOptions { MethodsIncluded = true });

        var signals = new HotspotSignalSet(
            FileChurn: new Dictionary<string, GitFileChurn>(StringComparer.OrdinalIgnoreCase)
            {
                ["src/Core/Hot.cs"] = new(Commits: 10, LinesAdded: 200, LinesDeleted: 50)
            },
            FileCoverage: new Dictionary<string, FileCoverageInfo>(StringComparer.OrdinalIgnoreCase)
            {
                ["src/Core/Hot.cs"] = new(LineRate: 0.2, CoveredLines: 2, TotalLines: 10),
                ["src/Core/Stable.cs"] = new(LineRate: 0.9, CoveredLines: 9, TotalLines: 10)
            },
            GitWindowDays: 90);

        var analyzer = new ArchitectureAnalyzerService();
        var byRisk = analyzer.GetHotspots(graph, "risk", scope: NodeKind.Type, signals: signals);
        Assert.Equal("Core.Hot", byRisk.Items[0].Name);
        Assert.Equal(10, byRisk.Items[0].GitCommits);
        Assert.Equal(250, byRisk.Items[0].GitChurnLines);
        Assert.True(byRisk.Items[0].HotspotScore > byRisk.Items[1].HotspotScore);
        Assert.Equal(0, byRisk.Items[1].GitCommits);

        var byCoverage = analyzer.GetHotspots(graph, "low_coverage", scope: NodeKind.Type, signals: signals);
        Assert.Equal("Core.Hot", byCoverage.Items[0].Name);
        Assert.Equal(0.2, byCoverage.Items[0].CoverageRate!.Value, 3);

        var nsRisk = analyzer.GetHotspots(graph, "risk", scope: NodeKind.Namespace, signals: signals);
        Assert.Equal(10, nsRisk.Items[0].GitCommits);
        Assert.Equal(11.0 / 20.0, nsRisk.Items[0].CoverageRate!.Value, 3);

        // Missing required signals fail fast with ArgumentException.
        Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(graph, "risk"));
        Assert.Throws<ArgumentException>(() => analyzer.GetHotspots(graph, "coverage"));

        // Verify MCP formatter exposes requested signal fields cleanly.
        var formatted = JsonSerializer.Serialize(McpHotspotsFormatter.FormatHotspots(
            graph, byRisk, 0, 10, "gitCommits,gitChurnLines,coverageRate,hotspotScore", summaryOnly: false));
        using var doc = JsonDocument.Parse(formatted);
        var first = doc.RootElement.GetProperty("items")[0];
        Assert.Equal(10, first.GetProperty("gitCommits").GetInt32());
        Assert.Equal(250, first.GetProperty("gitChurnLines").GetInt32());
        Assert.Equal(0.2, first.GetProperty("coverageRate").GetDouble(), 3);
        Assert.True(first.GetProperty("hotspotScore").GetDouble() > 0);
    }

    [Fact]
    public async Task HotspotSignalLoader_ValidatesArguments()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            HotspotSignalLoader.LoadAsync(".", "risk", gitDays: 0, coverageFile: null));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            HotspotSignalLoader.LoadAsync(".", "coverage", gitDays: null, coverageFile: null));
        var (none, warn) = await HotspotSignalLoader.LoadAsync(".", "complexity", gitDays: null, coverageFile: null);
        Assert.Null(none);
        Assert.Null(warn);
    }

    private static async Task RunGitAsync(string workingDir, string args)
    {
        var psi = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"git {args} failed: {await proc.StandardError.ReadToEndAsync()}");
    }
}

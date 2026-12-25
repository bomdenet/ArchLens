using System.Diagnostics;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using ModelContextProtocol.Protocol;

namespace ArchLens.Tests;

public sealed class McpAndCliIntegrationTests
{
    [Fact]
    public async Task InspectSymbol_TypeWithIncludeMethodsFalse_ReturnsLcom4ClustersFromTypeMetadata()
    {
        var tempDir = CreateTempDir();
        try
        {
            var graph = new CodeGraph(
                tempDir,
                [
                    new CodeNode(
                        "App.SplitService",
                        "SplitService",
                        "App.SplitService",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class,
                        LineCount = 95,
                        Metadata = new Dictionary<string, string> { ["lcom4Clusters"] = "Alpha;Beta||Gamma" },
                        Lcom4 = 2
                    }
                ],
                []);

            var extractor = new CapturingStubExtractor(graph, "Roslyn");
            using var sessions = new WorkspaceSessionManager([extractor]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            var res = await tools.InspectSymbolAsync(tempDir, "SplitService", includeMethods: false);
            Assert.NotEqual(true, res.IsError);
            Assert.False(extractor.LastOptions?.IncludeMethods);

            using var doc = ParseToolJson(res);
            var clusters = doc.RootElement.GetProperty("lcom4Clusters").EnumerateArray().ToList();
            Assert.Equal(2, clusters.Count);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Analyzers_Mcp_CategoriesWithoutProfile_KeepsArchitecturalProfile_AndPassesExplicitProjectCleanly()
    {
        var tempDir = CreateTempDir();
        try
        {
            var diags = new List<AnalyzerDiagnostic>
            {
                new("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, "Undisposed stream", new SourceLocation("A.cs", 10, 1), "App"),
                new("CA1001", "Types that own disposable fields", "Design", RuleSeverity.Warning, "Disposable field", new SourceLocation("B.cs", 20, 1), "App"),
                new("CA1822", "Mark members as static", "Performance", RuleSeverity.Warning, "Noisy perf rule", new SourceLocation("C.cs", 30, 1), "App")
            };

            var graph = new CodeGraph(
                tempDir,
                [],
                [],
                new CodeGraphOptions
                {
                    Projects = [new ProjectInfo("App", "App.csproj", "net10.0", [], [], 0, 1)],
                    AnalyzerDiagnostics = diags,
                    AnalyzersLoadedCount = 5,
                    AvailableAnalyzerCategories = ["Design", "Maintainability", "Performance", "Reliability", "Security"]
                }
            );

            var extractor = new CapturingStubExtractor(graph, "Roslyn");
            using var sessions = new WorkspaceSessionManager([extractor]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Passing categories WITHOUT explicit profile MUST keep profile="architectural"
            var catRes = await tools.GetAnalyzerDiagnosticsAsync(tempDir, categories: "Design,Performance,Reliability,Security");
            Assert.NotEqual(true, catRes.IsError);
            Assert.Equal("architectural", extractor.LastOptions?.AnalyzerProfile);
            using (var doc = ParseToolJson(catRes))
            {
                var root = doc.RootElement;
                Assert.Equal("architectural", root.GetProperty("profile").GetString());
                Assert.Equal(2, root.GetProperty("totalDiagnostics").GetInt32());
                var ids = root.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToList();
                Assert.Contains("CA2000", ids);
                Assert.Contains("CA1001", ids);
                Assert.DoesNotContain("CA1822", ids);
            }

            // Explicit profile="project" passes "project" cleanly to extraction options (not coerced to null/"all")
            var projRes = await tools.GetAnalyzerDiagnosticsAsync(tempDir, profile: "project");
            Assert.NotEqual(true, projRes.IsError);
            Assert.Equal("project", extractor.LastOptions?.AnalyzerProfile);

            // Explicit profile="all" sets AnalyzerProfile=null and defaults categories to ["all"]
            var allRes = await tools.GetAnalyzerDiagnosticsAsync(tempDir, profile: "all");
            Assert.NotEqual(true, allRes.IsError);
            Assert.Null(extractor.LastOptions?.AnalyzerProfile);
            Assert.Equal(["all"], extractor.LastOptions?.AnalyzerCategories);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void CompactMethodDisplayName_StripsArbitraryNamespacesAndCapsLongParameterLists()
    {
        var verbose = "ArchLens.Analysis.ArchitectureAnalyzerService.DiffSnapshots(" +
                      "ArchLens.Model.ArchitectureSnapshot, " +
                      "ArchLens.Model.ArchitectureSnapshot, " +
                      "System.Collections.Generic.IReadOnlyList<ArchLens.Model.IArchitectureRule>, " +
                      "System.Collections.Generic.IEnumerable<ArchLens.Model.ICustomMetricCalculator>, " +
                      "System.Collections.Generic.IEnumerable<ArchLens.Model.IEntryPointDetector>, " +
                      "System.Collections.Generic.Dictionary<System.String, System.Collections.Generic.List<ArchLens.Model.CodeNode>>, " +
                      "System.Boolean, System.String, System.String, System.Threading.CancellationToken)";

        Assert.True(verbose.Length > 500);
        var compact = McpResponseFormatter.CompactMethodDisplayName(verbose);

        Assert.DoesNotContain("ArchLens.Model.", compact, StringComparison.Ordinal);
        Assert.DoesNotContain("System.Collections.Generic.", compact, StringComparison.Ordinal);
        Assert.StartsWith("ArchLens.Analysis.ArchitectureAnalyzerService.DiffSnapshots(", compact, StringComparison.Ordinal);
        Assert.EndsWith("...)", compact, StringComparison.Ordinal);

        var open = compact.IndexOf('(');
        var close = compact.LastIndexOf(')');
        var innerLen = close - open - 1;
        Assert.True(innerLen <= 100, $"Expected compacted parameter list <= 100 chars, got {innerLen}: {compact}");

        // Short signature with custom namespace strips namespace without truncating
        var shortSig = "MyApp.Svc.Run(MyApp.Domain.Order, System.Collections.Generic.List<MyApp.Domain.Item>)";
        Assert.Equal("MyApp.Svc.Run(Order, List<Item>)", McpResponseFormatter.CompactMethodDisplayName(shortSig));
    }

    [Fact]
    public async Task McpSchema_PromptsLf_AndUnknownToolCallOverStdio()
    {
        // 1. All 4 prompts must emit pure \n (zero \r)
        foreach (var prompt in new[]
        {
            ArchLensPrompts.AuditArchitecture("./MyApp.slnx", "clean-architecture"),
            ArchLensPrompts.AuditArchitecture("./MyApp.dll", "library"),
            ArchLensPrompts.PlanLayerRefactoring("./MyApp.slnx", "MyApp.Domain.*"),
            ArchLensPrompts.ReviewPrArchitecture("./MyApp.slnx", ".archlens-baseline.json"),
            ArchLensPrompts.InvestigateDeadCode("./MyApp.slnx", "MyApp.*")
        })
        {
            Assert.DoesNotContain("\r", prompt, StringComparison.Ordinal);
            Assert.Contains("\n", prompt, StringComparison.Ordinal);
        }

        // 2. Live stdio:
        //    - tools/list exposes 13 tools (no give_feedback) and nullable string enums include null
        //    - direct tools/call to unknown tool returns Unknown tool error with 0 stderr lines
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

        using var proc = Process.Start(psi)!;
        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
        _ = await proc.StandardOutput.ReadLineAsync();

        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        var listResp = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(listResp);

        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"give_feedback","arguments":{"category":"bug","severity":"low","summary":"test"}}}""");
        var fbCallResp = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(fbCallResp);

        proc.StandardInput.Close();
        var stderr = await proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(5000);

        Assert.Equal(string.Empty, stderr.Trim());

        using (var listDoc = JsonDocument.Parse(listResp!))
        {
            var tools = listDoc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
            Assert.DoesNotContain(tools, t => t.GetProperty("name").GetString() == "give_feedback");

            var hotspots = tools.Single(t => t.GetProperty("name").GetString() == "hotspots");
            var props = hotspots.GetProperty("inputSchema").GetProperty("properties");

            var backendEnum = props.GetProperty("backend").GetProperty("enum").EnumerateArray().ToList();
            Assert.Contains(backendEnum, e => e.ValueKind == JsonValueKind.Null);

            var scopeEnum = props.GetProperty("scope").GetProperty("enum").EnumerateArray().ToList();
            Assert.DoesNotContain(scopeEnum, e => e.ValueKind == JsonValueKind.Null);
        }

        using (var callDoc = JsonDocument.Parse(fbCallResp!))
        {
            Assert.True(callDoc.RootElement.TryGetProperty("error", out var errObj), $"Expected JSON-RPC error for unknown tool give_feedback, got: {fbCallResp}");
            Assert.Contains("Unknown tool: 'give_feedback'", errObj.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DeadCode_McpMethodScope_LoadsTypeScopeAcknowledgementsFromYaml()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, ".archlens.yaml", """
                version: 1
                rules:
                  - id: DC-TYPE
                    name: No dead types
                    type: no_dead_code
                    scope: type
                    acknowledge:
                      - symbol: "App.NullSink"
                        reason: "Null-object fallback"
                """);

            var graph = new CodeGraph(
                tempDir,
                [
                    new CodeNode(
                        "App.Program",
                        "Program",
                        "App.Program",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class,
                        Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" }
                    },
                    new CodeNode(
                        "App.Program.Main()",
                        "Main",
                        "App.Program.Main()",
                        NodeKind.Method,
                        "App")
                    {
                        Namespace = "App",
                        Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" },
                        ContainingTypeId = "App.Program"
                    },
                    new CodeNode(
                        "App.ISink",
                        "ISink",
                        "App.ISink",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Interface
                    },
                    new CodeNode(
                        "App.ISink.Send()",
                        "Send",
                        "App.ISink.Send()",
                        NodeKind.Method,
                        "App")
                    {
                        Namespace = "App",
                        ContainingTypeId = "App.ISink"
                    },
                    new CodeNode(
                        "App.NullSink",
                        "NullSink",
                        "App.NullSink",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode(
                        "App.NullSink.Send()",
                        "Send",
                        "App.NullSink.Send()",
                        NodeKind.Method,
                        "App")
                    {
                        Namespace = "App",
                        ContainingTypeId = "App.NullSink"
                    }
                ],
                [
                    new DependencyEdge("App.Program", "App.ISink", DependencyKind.MethodCall),
                    new DependencyEdge("App.Program.Main()", "App.ISink.Send()", DependencyKind.MethodCall),
                    new DependencyEdge("App.NullSink", "App.ISink", DependencyKind.Implements)
                ],
                new CodeGraphOptions
                {
                    MethodsIncluded = true
                }
            );

            using var sessions = new WorkspaceSessionManager([new CapturingStubExtractor(graph, "Roslyn")]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            var res = await tools.AnalyzeDeadCodeAsync(tempDir, scope: "method", profile: "app");
            Assert.NotEqual(true, res.IsError);
            using var doc = ParseToolJson(res);
            var candidateNames = doc.RootElement.GetProperty("candidates").EnumerateArray()
                .Select(c => c.GetProperty("name").GetString())
                .ToList();
            Assert.DoesNotContain("App.NullSink.Send()", candidateNames);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Cli_AnalyzersSummaryOnly_CategoriesProfilePreservation_MultiProjectDisambiguation_HotspotsCompact_AndReportNoDoubleCount()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "MultiDemo.slnx", """
                <Solution>
                  <Project Path="src/ProjA/ProjA.csproj" />
                  <Project Path="src/ProjB/ProjB.csproj" />
                </Solution>
                """);

            WriteFile(tempDir, "src/Shared/SharedLeak.cs", """
                using System.Collections.Generic;
                using System.IO;
                namespace MultiDemo.Domain;

                public sealed class DomainPayload { public int Id { get; set; } }
                public sealed class DomainContext { public string Name { get; set; } = ""; }

                public sealed class SharedLeak
                {
                    private readonly MemoryStream _stream = new();
                    public long GetLength() => _stream.Length;

                    public int HugeMethod(
                        Dictionary<string, List<DomainPayload>> firstParam,
                        Dictionary<string, List<DomainContext>> secondParam,
                        IReadOnlyList<DomainPayload> thirdParam,
                        IReadOnlyList<DomainContext> fourthParam,
                        bool flagA,
                        bool flagB)
                    {
                        var total = 0;
                        if (flagA)
                        {
                            foreach (var kv in firstParam)
                            {
                                if (kv.Value.Count > 0) total += kv.Value.Count;
                            }
                        }
                        if (flagB)
                        {
                            total += thirdParam.Count + fourthParam.Count + secondParam.Count;
                        }
                        return total;
                    }
                }
                """);

            const string linkedCsproj = """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Library</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <AnalysisLevel>latest-recommended</AnalysisLevel>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="..\Shared\SharedLeak.cs" Link="SharedLeak.cs" />
                  </ItemGroup>
                </Project>
                """;
            WriteFile(tempDir, "src/ProjA/ProjA.csproj", linkedCsproj);
            WriteFile(tempDir, "src/ProjB/ProjB.csproj", linkedCsproj);

            // 1. analyzers --categories Design,Reliability without --profile keeps profile="architectural"
            var (catCode, catOut, catErr) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --categories Design,Reliability --json --no-cache");
            Assert.Equal(0, catCode);
            Assert.True(string.IsNullOrWhiteSpace(catErr), catErr);
            using (var doc = JsonDocument.Parse(catOut))
            {
                var report = doc.RootElement.GetProperty("report");
                Assert.Equal("architectural", report.GetProperty("profile").GetString());
                Assert.True(report.GetProperty("totalDiagnostics").GetInt32() >= 2);
            }

            // 2. analyzers text output disambiguates linked-source projects with [ProjA] / [ProjB]
            var (textCode, textOut, _) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --no-cache");
            Assert.Equal(0, textCode);
            Assert.Contains("[ProjA] CA1001", textOut, StringComparison.Ordinal);
            Assert.Contains("[ProjB] CA1001", textOut, StringComparison.Ordinal);

            // 3. analyzers --summary-only (text and JSON) omits individual diagnostic rows while preserving summaries
            var (sumTextCode, sumTextOut, _) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --summary-only --no-cache");
            Assert.Equal(0, sumTextCode);
            Assert.Contains("Rule Summary:", sumTextOut, StringComparison.Ordinal);
            Assert.Contains("By Category:", sumTextOut, StringComparison.Ordinal);
            Assert.Contains("By Project:", sumTextOut, StringComparison.Ordinal);
            Assert.DoesNotContain("\nDiagnostics:", sumTextOut, StringComparison.Ordinal);

            var (sumJsonCode, sumJsonOut, _) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --summary-only --json --no-cache");
            Assert.Equal(0, sumJsonCode);
            using (var doc = JsonDocument.Parse(sumJsonOut))
            {
                var report = doc.RootElement.GetProperty("report");
                Assert.True(report.GetProperty("ruleSummary").GetArrayLength() >= 1);
                Assert.True(report.TryGetProperty("byCategory", out _));
                Assert.True(report.TryGetProperty("byProject", out _));
                Assert.False(report.TryGetProperty("diagnostics", out _));
            }

            // 4. hotspots --scope method compacts custom namespaces and caps long parameter lists in BOTH text & JSON
            var (hmTextCode, hmTextOut, _) = await RunCliAsync(cliDll, $"hotspots \"{tempDir}\" --scope method --top 5 --no-cache");
            Assert.Equal(0, hmTextCode);
            Assert.DoesNotContain("MultiDemo.Domain.DomainPayload", hmTextOut, StringComparison.Ordinal);
            Assert.Contains("HugeMethod(Dictionary<string, List<DomainPayload>>", hmTextOut, StringComparison.Ordinal);
            Assert.Contains("...)", hmTextOut, StringComparison.Ordinal);

            var (hmJsonCode, hmJsonOut, _) = await RunCliAsync(cliDll, $"hotspots \"{tempDir}\" --scope method --top 5 --json --no-cache");
            Assert.Equal(0, hmJsonCode);
            using (var doc = JsonDocument.Parse(hmJsonOut))
            {
                var huge = doc.RootElement.GetProperty("items").EnumerateArray()
                    .First(i => i.GetProperty("name").GetString()!.Contains("HugeMethod(", StringComparison.Ordinal));
                var displayName = huge.GetProperty("name").GetString()!;
                Assert.DoesNotContain("MultiDemo.Domain.DomainPayload", displayName, StringComparison.Ordinal);
                Assert.EndsWith("...)", displayName, StringComparison.Ordinal);
            }

            // 5. report --include-analyzers does NOT double-count CA1001 inside Rule Warnings KPI / Architecture Rule Check
            var htmlPath = Path.Combine(tempDir, "report.html");
            var (repCode, _, repErr) = await RunCliAsync(cliDll, $"report \"{tempDir}\" --include-analyzers --output \"{htmlPath}\" --no-cache");
            Assert.Equal(0, repCode);
            Assert.True(File.Exists(htmlPath), repErr);
            var html = File.ReadAllText(htmlPath);
            Assert.Contains("Roslyn Analyzers", html, StringComparison.Ordinal);
            Assert.Contains("CA1001", html, StringComparison.Ordinal);
            // Rule Warnings KPI must be 0 (not 2 from CA1001), while Analyzers KPI shows >= 2
            Assert.Contains("<div class=\"kpi-val\">0</div><div class=\"kpi-label\">Rule Warnings</div>", html, StringComparison.Ordinal);
            Assert.Contains("0 errors, 0 warnings", html, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task DiffGitRef_ResolvesCommittedRuleFingerprint_WithoutSpuriousUnavailableWarning()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, ".archlens.yaml", """
                version: 1
                rules:
                  - id: R-001
                    name: No namespace cycles
                    type: no_cycles
                    scope: namespace
                    severity: warning
                """);
            WriteFile(tempDir, "GitFp.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Program.cs", """
                namespace GitFp;
                public static class Program { public static void Main() { } }
                """);

            Assert.Equal(0, await RunProcessAsync("git", "init", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "config user.email test@example.com", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "config user.name Test", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "add .", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "commit -m init", tempDir));

            // Code edit only (.archlens.yaml matches HEAD): NO spurious "Baseline rule configuration is unavailable" warning!
            WriteFile(tempDir, "Extra.cs", "namespace GitFp; public sealed class Added { public int X => 1; }");

            var (cliCode, cliOut, cliErr) = await RunCliAsync(cliDll, $"diff \"{tempDir}\" --git-ref HEAD --json --no-cache");
            Assert.Equal(0, cliCode);
            Assert.True(string.IsNullOrWhiteSpace(cliErr), cliErr);
            using (var doc = JsonDocument.Parse(cliOut))
            {
                var diff = doc.RootElement.GetProperty("diff");
                Assert.False(diff.GetProperty("baselineRulesDiffer").GetBoolean());
                var note = diff.TryGetProperty("note", out var n) ? n.GetString() : null;
                Assert.DoesNotContain("Baseline rule configuration is unavailable", note ?? string.Empty, StringComparison.Ordinal);
            }

            // Modify .archlens.yaml in working tree -> baselineRulesDiffer MUST flip to true!
            WriteFile(tempDir, ".archlens.yaml", """
                version: 1
                rules:
                  - id: R-001
                    name: No namespace cycles
                    type: no_cycles
                    scope: namespace
                    severity: error
                """);
            var (changedCode, changedOut, _) = await RunCliAsync(cliDll, $"diff \"{tempDir}\" --git-ref HEAD --json --no-cache");
            Assert.Equal(0, changedCode);
            using (var doc = JsonDocument.Parse(changedOut))
            {
                var diff = doc.RootElement.GetProperty("diff");
                Assert.True(diff.GetProperty("baselineRulesDiffer").GetBoolean());
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void DocsPlugins_HasDynamicLoadingAndPublishWithoutContradiction()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var docsPath = Path.Combine(repoRoot, "docs", "plugins.md");
        var text = File.ReadAllText(docsPath);

        Assert.Contains("<Private>false</Private>", text, StringComparison.Ordinal);
        Assert.Contains("<ExcludeAssets>runtime</ExcludeAssets>", text, StringComparison.Ordinal);
        Assert.Contains("<EnableDynamicLoading>true</EnableDynamicLoading>", text, StringComparison.Ordinal);
        Assert.Contains("dotnet publish MyOrg.ArchLensPlugins.csproj -c Release -o .archlens/plugins", text, StringComparison.Ordinal);
    }

    private static string ResolveCliDll()
    {
        var binDir = new DirectoryInfo(AppContext.BaseDirectory);
        var configDir = binDir.Parent!.Name;
        var tfmDir = binDir.Name;
        var cliDll = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "ArchLens.Cli", "bin", configDir, tfmDir, "ArchLens.Cli.dll"));
        Assert.True(File.Exists(cliDll), $"Expected built CLI binary at '{cliDll}'.");
        return cliDll;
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

    private static async Task<int> RunProcessAsync(string fileName, string args, string workDir)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = args,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var p = Process.Start(psi)!;
        await p.StandardOutput.ReadToEndAsync();
        await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return p.ExitCode;
    }

    private static JsonDocument ParseToolJson(CallToolResult result)
    {
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        return JsonDocument.Parse(text);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-v0161-mcpcli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    private sealed class CapturingStubExtractor(CodeGraph graph, string name = "Stub") : ICodeGraphExtractor
    {
        public string Name => name;
        public ExtractionOptions? LastOptions { get; set; }
        public bool CanHandle(string targetPath) => true;

        public Task<ArchitectureSnapshot> ExtractAsync(
            string targetPath,
            ExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            LastOptions = options;
            return Task.FromResult(new ArchitectureSnapshot(
                $"snap-{Guid.NewGuid():N}",
                targetPath,
                DateTimeOffset.UtcNow,
                graph));
        }
    }
}

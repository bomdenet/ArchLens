using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ArchLens.Tests;

public sealed class McpToolsTests
{
    [Fact]
    public void ReadOnlyAnnotations_AndSchemaEnhancer_EnforceEnums()
    {
        var readOnlyTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "overview", "dependency_graph", "hotspots", "check_rules", "query",
            "export_diagram", "dead_code", "di_analysis", "analyzers",
            "inspect_symbol", "impact", "suggest_config"
        };

        var archMethods = typeof(ArchLensTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a is not null)
            .ToDictionary(a => a!.Name!, a => a!, StringComparer.Ordinal);

        Assert.Equal(13, archMethods.Count);
        foreach (var ro in readOnlyTools)
        {
            Assert.True(archMethods.ContainsKey(ro), $"Missing tool '{ro}'.");
            Assert.True(archMethods[ro].ReadOnly, $"Tool '{ro}' must have ReadOnly = true.");
            Assert.True(archMethods[ro].Idempotent, $"Tool '{ro}' must have Idempotent = true.");
        }

        Assert.False(archMethods["diff"].ReadOnly);

        // Verify McpSchemaEnhancer injects enums and strict additionalProperties
        static Tool MakeTool(string name, string schemaJson) => new()
        {
            Name = name,
            InputSchema = JsonDocument.Parse(schemaJson).RootElement.Clone()
        };

        var list = new ListToolsResult
        {
            Tools =
            [
                MakeTool("hotspots", """{"type":"object","properties":{"sortBy":{"type":"string"},"scope":{"type":"string"},"backend":{"type":["string","null"],"default":null}}}"""),
                MakeTool("check_rules", """{"type":"object","properties":{"preset":{"type":["string","null"],"default":null},"backend":{"type":["string","null"],"default":null}}}"""),
                MakeTool("analyzers", """{"type":"object","properties":{"profile":{"type":["string","null"],"default":null},"minSeverity":{"type":["string","null"],"default":null}}}"""),
                MakeTool("dead_code", """{"type":"object","properties":{"scope":{"type":"string"},"profile":{"type":["string","null"],"default":null}}}"""),
                MakeTool("export_diagram", """{"type":"object","properties":{"format":{"type":"string"},"scope":{"type":"string"}}}"""),
                MakeTool("di_analysis", """{"type":"object","properties":{"lifetime":{"type":["string","null"],"default":null}}}""")
            ]
        };

        McpSchemaEnhancer.ApplyListToolsFilter(list);

        var hotspotsProps = list.Tools.Single(t => t.Name == "hotspots").InputSchema.GetProperty("properties");
        Assert.Equal(new string?[] { "type", "namespace", "method" }, GetEnumStrings(hotspotsProps.GetProperty("scope")));
        Assert.Equal(new string?[] { "roslyn", "il", null }, GetEnumStrings(hotspotsProps.GetProperty("backend")));
        Assert.False(hotspotsProps.GetProperty("backend").TryGetProperty("default", out _));
        Assert.False(hotspotsProps.GetProperty("sortBy").TryGetProperty("enum", out _));
        Assert.False(list.Tools.Single(t => t.Name == "hotspots").InputSchema.GetProperty("additionalProperties").GetBoolean());

        var checkProps = list.Tools.Single(t => t.Name == "check_rules").InputSchema.GetProperty("properties");
        Assert.False(checkProps.GetProperty("preset").TryGetProperty("enum", out _));

        var azProps = list.Tools.Single(t => t.Name == "analyzers").InputSchema.GetProperty("properties");
        Assert.Equal(new string?[] { "architectural", "project", "all", null }, GetEnumStrings(azProps.GetProperty("profile")));
        Assert.Equal(new string?[] { "info", "warning", "error", null }, GetEnumStrings(azProps.GetProperty("minSeverity")));

        var dcProps = list.Tools.Single(t => t.Name == "dead_code").InputSchema.GetProperty("properties");
        Assert.Equal(new string?[] { "type", "method" }, GetEnumStrings(dcProps.GetProperty("scope")));
        Assert.Equal(new string?[] { "auto", "app", "lib", "strict", null }, GetEnumStrings(dcProps.GetProperty("profile")));

        var expProps = list.Tools.Single(t => t.Name == "export_diagram").InputSchema.GetProperty("properties");
        Assert.Equal(new string?[] { "mermaid", "dot", "structurizr" }, GetEnumStrings(expProps.GetProperty("format")));
        Assert.Equal(new string?[] { "project", "namespace", "type", "method" }, GetEnumStrings(expProps.GetProperty("scope")));

        var diProps = list.Tools.Single(t => t.Name == "di_analysis").InputSchema.GetProperty("properties");
        Assert.Equal(new string?[] { "singleton", "scoped", "transient", null }, GetEnumStrings(diProps.GetProperty("lifetime")));
    }

    [Fact]
    public async Task LiveMcpStdio_ToolsList_IsCompact_HasEnums_AndSuppressesExpectedStderrStackTraces()
    {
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
        var initResp = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(initResp);
        using (var initDoc = JsonDocument.Parse(initResp!))
        {
            var instructions = initDoc.RootElement.GetProperty("result").GetProperty("instructions").GetString();
            Assert.False(string.IsNullOrWhiteSpace(instructions));
            Assert.Contains("C#/.NET", instructions, StringComparison.Ordinal);
            Assert.Contains("overview", instructions, StringComparison.Ordinal);
            Assert.Contains("degraded", instructions, StringComparison.OrdinalIgnoreCase);
        }

        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        var listResp = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(listResp);

        // Trigger expected McpProtocolException (ResourceNotFound) and verify zero stderr stack traces
        await proc.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"archlens://nonexistent"}}""");
        var errResp = await proc.StandardOutput.ReadLineAsync();
        Assert.NotNull(errResp);

        proc.StandardInput.Close();
        var stderr = await proc.StandardError.ReadToEndAsync();
        proc.WaitForExit(5000);

        var bytes = Encoding.UTF8.GetByteCount(listResp!);
        Assert.True(bytes <= 19_000, $"Expected compact tools/list payload <= 19KB, got {bytes} bytes.");
        Assert.Equal(string.Empty, stderr.Trim());

        using var doc = JsonDocument.Parse(listResp!);
        var tools = doc.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(13, tools.Count);
        Assert.DoesNotContain(tools, t => t.GetProperty("name").GetString() == "give_feedback");
        Assert.Contains(tools, t => t.GetProperty("name").GetString() == "suggest_config");
        var overview = tools.Single(t => t.GetProperty("name").GetString() == "overview");
        Assert.Contains("Start here", overview.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Contains("C#/.NET", overview.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.True(overview.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.False(tools.Single(t => t.GetProperty("name").GetString() == "diff").GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
    }

    [Fact]
    public void CleanStderrLoggerProvider_SuppressesExpectedProtocolExceptions_AndLogsGenuineErrors()
    {
        using var sw = new StringWriter();
        using var provider = new CleanStderrLoggerProvider(sw, LogLevel.Warning);
        var logger = provider.CreateLogger("ModelContextProtocol.Server.McpServer");

        logger.LogError(new McpProtocolException("bad params", McpErrorCode.InvalidParams), "Invalid params");
        logger.LogError(new McpProtocolException("not found", McpErrorCode.ResourceNotFound), "Missing resource");
        logger.LogWarning("Routine MCP warning");
        Assert.Equal(string.Empty, sw.ToString());

        logger.LogError(new InvalidOperationException("unexpected crash"), "Unhandled failure");
        var output = sw.ToString();
        Assert.Contains("Unhandled failure", output, StringComparison.Ordinal);
        Assert.Contains("unexpected crash", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestConfigTool_ReturnsTailoredConfigPayload()
    {
        var tempDir = CreateTempDir();
        try
        {
            var graph = new CodeGraph(
                tempDir,
                [
                    new CodeNode("proj:Acme.Domain", "Acme.Domain", "Acme.Domain", NodeKind.Project, "Acme.Domain"),
                    new CodeNode(
                        "proj:Acme.Application",
                        "Acme.Application",
                        "Acme.Application",
                        NodeKind.Project,
                        "Acme.Application"),
                    new CodeNode(
                        "proj:Acme.Infrastructure",
                        "Acme.Infrastructure",
                        "Acme.Infrastructure",
                        NodeKind.Project,
                        "Acme.Infrastructure"),
                    new CodeNode(
                        "proj:Acme.Api",
                        "Acme.Api",
                        "Acme.Api",
                        NodeKind.Project,
                        "Acme.Api")
                    {
                        Metadata = new Dictionary<string, string> { ["outputKind"] = "ConsoleApplication" }
                    },
                    new CodeNode(
                        "Acme.Domain.Order",
                        "Order",
                        "Acme.Domain.Order",
                        NodeKind.Type,
                        "Acme.Domain")
                    {
                        Namespace = "Acme.Domain",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode(
                        "Acme.Application.OrderService",
                        "OrderService",
                        "Acme.Application.OrderService",
                        NodeKind.Type,
                        "Acme.Application")
                    {
                        Namespace = "Acme.Application",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode(
                        "Acme.Infrastructure.OrderRepo",
                        "OrderRepo",
                        "Acme.Infrastructure.OrderRepo",
                        NodeKind.Type,
                        "Acme.Infrastructure")
                    {
                        Namespace = "Acme.Infrastructure",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode(
                        "Acme.Api.OrdersController",
                        "OrdersController",
                        "Acme.Api.OrdersController",
                        NodeKind.Type,
                        "Acme.Api")
                    {
                        Namespace = "Acme.Api",
                        TypeKind = TypeKind.Class
                    }
                ],
                [],
                new CodeGraphOptions
                {
                    Projects = [
                        new ProjectInfo("Acme.Domain", "src/Acme.Domain/Acme.Domain.csproj", "net10.0", [], [], 1, 1),
                        new ProjectInfo("Acme.Application", "src/Acme.Application/Acme.Application.csproj", "net10.0", ["Acme.Domain"], [], 1, 1),
                        new ProjectInfo("Acme.Infrastructure", "src/Acme.Infrastructure/Acme.Infrastructure.csproj", "net10.0", ["Acme.Application"], [], 1, 1),
                        new ProjectInfo("Acme.Api", "src/Acme.Api/Acme.Api.csproj", "net10.0", ["Acme.Application", "Acme.Infrastructure"], [], 1, 1)
                    ]
                }
            );

            using var sessions = new WorkspaceSessionManager([new CapturingStubExtractor(graph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            var res = await tools.SuggestConfigAsync(tempDir);
            Assert.NotEqual(true, res.IsError);
            using var doc = ParseToolJson(res);
            var root = doc.RootElement;

            Assert.Equal("Acme", root.GetProperty("rootNamespace").GetString());
            Assert.Equal("clean-architecture", root.GetProperty("recommendedPreset").GetString());
            Assert.True(root.GetProperty("layers").TryGetProperty("domain", out _));
            Assert.True(root.GetProperty("excludePatterns").ValueKind == JsonValueKind.Array);
            var thresholds = root.GetProperty("thresholds");
            Assert.True(thresholds.GetProperty("cognitiveComplexity").GetInt32() >= 30);
            Assert.Equal(3, thresholds.GetProperty("lcom4").GetInt32());
            Assert.Equal(8, thresholds.GetProperty("constructorParams").GetInt32());
            Assert.Contains("preset: clean-architecture", root.GetProperty("yaml").GetString(), StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("rationale").GetString()));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task DeadCode_AndCheckRules_PassScanTestReferences_AndSplitTestOnlyCandidates()
    {
        var tempDir = CreateTempDir();
        try
        {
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
                        Accessibility = AccessibilityKind.Public,
                        Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true", ["testReferencesScanned"] = "true" }
                    },
                    new CodeNode(
                        "App.TestHelper",
                        "TestHelper",
                        "App.TestHelper",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class,
                        Metadata = new Dictionary<string, string> { ["referencedByTests"] = "true" }
                    },
                    new CodeNode(
                        "App.TrulyDead",
                        "TrulyDead",
                        "App.TrulyDead",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class
                    }
                ],
                [],
                new CodeGraphOptions
                {
                    Projects = [new ProjectInfo("App", "App.csproj", "net10.0", [], [], 3, 1)],
                    ExcludedTestProjectCount = 1
                }
            );

            var extractor = new CapturingStubExtractor(graph);
            using var sessions = new WorkspaceSessionManager([extractor]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // 1. Default dead_code: ScanTestReferences = true, separates testOnlyCandidates
            var dcDefault = await tools.AnalyzeDeadCodeAsync(tempDir, profile: "app");
            Assert.NotEqual(true, dcDefault.IsError);
            Assert.True(extractor.LastOptions?.ScanTestReferences);

            using (var doc = ParseToolJson(dcDefault))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("unreferencedCount").GetInt32());
                Assert.Equal(1, root.GetProperty("testOnlyCount").GetInt32());
                Assert.True(root.GetProperty("testReferencesScanned").GetBoolean());
                Assert.Contains("includeTestOnly: true", root.GetProperty("note").GetString(), StringComparison.Ordinal);

                var cands = root.GetProperty("candidates").EnumerateArray().ToList();
                Assert.Single(cands);
                Assert.Equal("App.TrulyDead", cands[0].GetProperty("name").GetString());

                var testOnly = root.GetProperty("testOnlyCandidates").EnumerateArray().ToList();
                Assert.Single(testOnly);
                Assert.Equal("App.TestHelper", testOnly[0].GetProperty("name").GetString());
                Assert.Equal("test_only", testOnly[0].GetProperty("reason").GetString());
            }

            // 2. dead_code with includeTestOnly: true moves test-only symbols into candidates cleanly
            var dcIncluded = await tools.AnalyzeDeadCodeAsync(tempDir, profile: "app", includeTestOnly: true);
            Assert.NotEqual(true, dcIncluded.IsError);
            using (var doc = ParseToolJson(dcIncluded))
            {
                var root = doc.RootElement;
                Assert.Equal(2, root.GetProperty("unreferencedCount").GetInt32());
                Assert.Equal(1, root.GetProperty("testOnlyCount").GetInt32());
                Assert.False(root.TryGetProperty("testOnlyCandidates", out _));
                var names = root.GetProperty("candidates").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
                Assert.Contains("App.TestHelper", names);
                Assert.Contains("App.TrulyDead", names);
            }

            // 3. check_rules with no_dead_code rule sets ScanTestReferences: true when !includeTests
            var rulesYaml = Path.Combine(tempDir, ".archlens.yaml");
            File.WriteAllText(rulesYaml, """
                version: 1
                rules:
                  - id: DC-1
                    name: No dead code
                    type: no_dead_code
                    scope: type
                    profile: app
                """);
            extractor.LastOptions = null;
            var checkRes = await tools.CheckRulesAsync(tempDir, rulesPath: rulesYaml, refresh: true);
            Assert.NotEqual(true, checkRes.IsError);
            Assert.True(extractor.LastOptions?.ScanTestReferences);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task InspectSymbol_IncludesMethodsAndLcom4Clusters_AndRespectsFieldsFilter()
    {
        var tempDir = CreateTempDir();
        try
        {
            var graph = new CodeGraph(
                tempDir,
                [
                    new CodeNode(
                        "App.BigService",
                        "BigService",
                        "App.BigService",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class,
                        LineCount = 120,
                        Metadata = new Dictionary<string, string> { ["lcom4Clusters"] = "Alpha;Beta||Gamma" },
                        Lcom4 = 2
                    },
                    new CodeNode(
                        "App.BigService.Alpha()",
                        "Alpha",
                        "App.BigService.Alpha()",
                        NodeKind.Method,
                        "App")
                    {
                        Namespace = "App",
                        LineCount = 25,
                        CyclomaticComplexity = 4,
                        CognitiveComplexity = 6,
                        ContainingTypeId = "App.BigService"
                    },
                    new CodeNode(
                        "App.BigService.Gamma()",
                        "Gamma",
                        "App.BigService.Gamma()",
                        NodeKind.Method,
                        "App")
                    {
                        Namespace = "App",
                        LineCount = 10,
                        CyclomaticComplexity = 2,
                        CognitiveComplexity = 1,
                        ContainingTypeId = "App.BigService"
                    }
                ],
                [],
                new CodeGraphOptions
                {
                    MethodsIncluded = true
                }
            );

            using var sessions = new WorkspaceSessionManager([new CapturingStubExtractor(graph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Default projection includes methods & lcom4Clusters
            var fullRes = await tools.InspectSymbolAsync(tempDir, "BigService", includeMethods: true);
            Assert.NotEqual(true, fullRes.IsError);
            using (var doc = ParseToolJson(fullRes))
            {
                var root = doc.RootElement;
                var methods = root.GetProperty("methods").EnumerateArray().ToList();
                Assert.Equal(2, methods.Count);
                Assert.Equal("Alpha", methods[0].GetProperty("name").GetString());
                Assert.Equal(6, methods[0].GetProperty("cognitiveComplexity").GetInt32());

                var clusters = root.GetProperty("lcom4Clusters").EnumerateArray().ToList();
                Assert.Equal(2, clusters.Count);
            }

            // Explicit fields excluding methods/lcom4Clusters omits them
            var metricsOnlyRes = await tools.InspectSymbolAsync(tempDir, "BigService", fields: "metrics", includeMethods: true);
            Assert.NotEqual(true, metricsOnlyRes.IsError);
            using (var doc = ParseToolJson(metricsOnlyRes))
            {
                Assert.False(doc.RootElement.TryGetProperty("methods", out _));
                Assert.False(doc.RootElement.TryGetProperty("lcom4Clusters", out _));
                Assert.True(doc.RootElement.TryGetProperty("metrics", out _));
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Hotspots_MethodScopeCompactsSignaturesAndOmitsRedundantFields_TypeScopeEmitsPeakMethodsAndDisambiguates()
    {
        var tempDir = CreateTempDir();
        try
        {
            var graph = new CodeGraph(
                tempDir,
                [
                    new CodeNode(
                        "ProjA::Shared.Worker",
                        "Worker",
                        "Shared.Worker",
                        NodeKind.Type,
                        "ProjA")
                    {
                        Namespace = "Shared",
                        TypeKind = TypeKind.Class,
                        LineCount = 80,
                        CyclomaticComplexity = 15,
                        Metadata = new Dictionary<string, string>
                        {
                            ["maxMethodComplexity"] = "12",
                            ["maxMethodCognitiveComplexity"] = "18",
                            ["peakComplexityMethodName"] = "RunHeavy",
                            ["peakCognitiveMethodName"] = "RunHeavy"
                        },
                        CognitiveComplexity = 20
                    },
                    new CodeNode(
                        "ProjB::Shared.Worker",
                        "Worker",
                        "Shared.Worker",
                        NodeKind.Type,
                        "ProjB")
                    {
                        Namespace = "Shared",
                        TypeKind = TypeKind.Class,
                        LineCount = 50,
                        CyclomaticComplexity = 9,
                        Metadata = new Dictionary<string, string>
                        {
                            ["maxMethodComplexity"] = "9",
                            ["maxMethodCognitiveComplexity"] = "11",
                            ["peakComplexityMethodName"] = "Process"
                        },
                        CognitiveComplexity = 11
                    },
                    new CodeNode(
                        "ProjA::Shared.Worker.RunHeavy(System.Collections.Generic.List<System.String>, System.Threading.Tasks.Task<System.Threading.CancellationToken>)",
                        "RunHeavy",
                        "Shared.Worker.RunHeavy(System.Collections.Generic.List<System.String>, System.Threading.Tasks.Task<System.Threading.CancellationToken>)",
                        NodeKind.Method,
                        "ProjA")
                    {
                        Namespace = "Shared",
                        LineCount = 40,
                        CyclomaticComplexity = 12,
                        CognitiveComplexity = 18,
                        ContainingTypeId = "ProjA::Shared.Worker"
                    }
                ],
                [],
                new CodeGraphOptions
                {
                    MethodsIncluded = true
                }
            );

            using var sessions = new WorkspaceSessionManager([new CapturingStubExtractor(graph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Type scope: disambiguated ProjectName:: prefix + peakComplexityMethod
            var typeRes = await tools.GetHotspotsAsync(tempDir, sortBy: "complexity", scope: "type");
            Assert.NotEqual(true, typeRes.IsError);
            using (var doc = ParseToolJson(typeRes))
            {
                var items = doc.RootElement.GetProperty("items").EnumerateArray().ToList();
                Assert.Equal(2, items.Count);
                Assert.Equal("ProjA::Shared.Worker", items[0].GetProperty("name").GetString());
                Assert.Equal("RunHeavy", items[0].GetProperty("peakComplexityMethod").GetString());
                Assert.Equal("ProjB::Shared.Worker", items[1].GetProperty("name").GetString());
                Assert.Equal("Process", items[1].GetProperty("peakComplexityMethod").GetString());
            }

            // Type scope cognitive: peakCognitiveMethod
            var typeCogRes = await tools.GetHotspotsAsync(tempDir, sortBy: "cognitive", scope: "type");
            using (var doc = ParseToolJson(typeCogRes))
            {
                var first = doc.RootElement.GetProperty("items")[0];
                Assert.Equal("RunHeavy", first.GetProperty("peakCognitiveMethod").GetString());
            }

            // Method scope: omits maxMethodComplexity / maxMethodCognitive and compacts signatures
            var methodRes = await tools.GetHotspotsAsync(tempDir, sortBy: "complexity", scope: "method");
            Assert.NotEqual(true, methodRes.IsError);
            using (var doc = ParseToolJson(methodRes))
            {
                var item = doc.RootElement.GetProperty("items")[0];
                Assert.Equal("Shared.Worker.RunHeavy(List<String>, Task<CancellationToken>)", item.GetProperty("name").GetString());
                Assert.Equal(12, item.GetProperty("cyclomaticComplexity").GetInt32());
                Assert.False(item.TryGetProperty("maxMethodComplexity", out _));
            }

            var methodAllRes = await tools.GetHotspotsAsync(tempDir, sortBy: "cognitive", scope: "method", fields: "all");
            Assert.NotEqual(true, methodAllRes.IsError);
            using (var doc = ParseToolJson(methodAllRes))
            {
                var item = doc.RootElement.GetProperty("items")[0];
                Assert.Equal(18, item.GetProperty("cognitiveComplexity").GetInt32());
                Assert.False(item.TryGetProperty("maxMethodComplexity", out _));
                Assert.False(item.TryGetProperty("maxMethodCognitiveComplexity", out _));
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Impact_AutoSummarized_IncludesTopDirectDependents()
    {
        var tempDir = CreateTempDir();
        try
        {
            var nodes = new List<CodeNode>
            {
                new CodeNode(
                    "Core.Hub",
                    "Hub",
                    "Core.Hub",
                    NodeKind.Type,
                    "Core")
                {
                    Namespace = "Core",
                    TypeKind = TypeKind.Interface
                }
            };
            var edges = new List<DependencyEdge>();
            for (var i = 1; i <= 25; i++)
            {
                var id = $"App.Consumer{i:D2}";
                nodes.Add(new CodeNode(
                    id,
                    $"Consumer{i:D2}",
                    id,
                    NodeKind.Type,
                    "App")
                {
                    Namespace = "App",
                    TypeKind = TypeKind.Class
                });
                edges.Add(new DependencyEdge(id, "Core.Hub", DependencyKind.MethodCall));
            }

            var graph = new CodeGraph(tempDir, nodes, edges);
            using var sessions = new WorkspaceSessionManager([new CapturingStubExtractor(graph)]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            var res = await tools.AnalyzeImpactAsync(tempDir, "Core.Hub");
            Assert.NotEqual(true, res.IsError);
            using var doc = ParseToolJson(res);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("autoSummarized").GetBoolean());
            Assert.False(root.TryGetProperty("impactedNodes", out _));
            var topDirect = root.GetProperty("topDirectDependents").EnumerateArray().ToList();
            Assert.Equal(5, topDirect.Count);
            Assert.Equal("App.Consumer01", topDirect[0].GetProperty("name").GetString());
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task DiAnalysis_SupportsSameProjectOnly_AndEmitsCrossProjectMetadata()
    {
        var tempDir = CreateTempDir();
        try
        {
            var graph = new CodeGraph(
                tempDir,
                [
                    new CodeNode(
                        "Core.IPort",
                        "IPort",
                        "Core.IPort",
                        NodeKind.Type,
                        "Core")
                    {
                        Namespace = "Core",
                        TypeKind = TypeKind.Interface
                    },
                    new CodeNode(
                        "Infra.PortImpl",
                        "PortImpl",
                        "Infra.PortImpl",
                        NodeKind.Type,
                        "Infra")
                    {
                        Namespace = "Infra",
                        TypeKind = TypeKind.Class
                    },
                    new CodeNode(
                        "App.ILocal",
                        "ILocal",
                        "App.ILocal",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Interface
                    },
                    new CodeNode(
                        "App.LocalImpl",
                        "LocalImpl",
                        "App.LocalImpl",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class
                    }
                ],
                [
                    new DependencyEdge("Infra.PortImpl", "Core.IPort", DependencyKind.Implements),
                    new DependencyEdge("App.LocalImpl", "App.ILocal", DependencyKind.Implements)
                ]);

            using var sessions = new WorkspaceSessionManager([new CapturingStubExtractor(graph, "Roslyn")]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // Default: includes both with isCrossProject metadata
            var allRes = await tools.AnalyzeDiAsync(tempDir);
            Assert.NotEqual(true, allRes.IsError);
            using (var doc = ParseToolJson(allRes))
            {
                var singles = doc.RootElement.GetProperty("singleImplementationInterfaces").EnumerateArray().ToList();
                Assert.Equal(2, singles.Count);
                var cross = singles.Single(s => s.GetProperty("interfaceTypeId").GetString() == "Core.IPort");
                Assert.True(cross.GetProperty("isCrossProject").GetBoolean());
                Assert.Equal("Core", cross.GetProperty("interfaceProject").GetString());
                Assert.Equal("Infra", cross.GetProperty("implementationProject").GetString());

                var same = singles.Single(s => s.GetProperty("interfaceTypeId").GetString() == "App.ILocal");
                Assert.False(same.GetProperty("isCrossProject").GetBoolean());
                Assert.False(same.TryGetProperty("interfaceProject", out _));
                Assert.False(same.TryGetProperty("implementationProject", out _));
            }

            // sameProjectOnly: true filters out cross-project DIP port
            var sameOnlyRes = await tools.AnalyzeDiAsync(tempDir, sameProjectOnly: true);
            Assert.NotEqual(true, sameOnlyRes.IsError);
            using (var doc = ParseToolJson(sameOnlyRes))
            {
                var singles = doc.RootElement.GetProperty("singleImplementationInterfaces").EnumerateArray().ToList();
                Assert.Single(singles);
                Assert.Equal("App.ILocal", singles[0].GetProperty("interfaceTypeId").GetString());
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Analyzers_DefaultsToArchitecturalProfile_CapsMaxPerRule_SupportsExcludeRules_AndSummaryOnly()
    {
        var tempDir = CreateTempDir();
        try
        {
            var diags = new List<AnalyzerDiagnostic>();
            for (var i = 1; i <= 8; i++)
            {
                diags.Add(new AnalyzerDiagnostic("CA2000", "Dispose objects", "Reliability", RuleSeverity.Warning, $"Undisposed #{i}", new SourceLocation($"File{i}.cs", i, 1), "App"));
            }
            diags.Add(new AnalyzerDiagnostic("CA1822", "Mark static", "Performance", RuleSeverity.Warning, "Noisy rule", new SourceLocation("Noisy.cs", 1, 1), "App"));
            diags.Add(new AnalyzerDiagnostic("CA1001", "Types that own disposable fields", "Design", RuleSeverity.Warning, "Disposable field", new SourceLocation("Holder.cs", 3, 1), "Core"));

            var graph = new CodeGraph(
                tempDir,
                [],
                [],
                new CodeGraphOptions
                {
                    Projects = [new ProjectInfo("App", "App.csproj", "net10.0", [], [], 0, 1)],
                    AnalyzerDiagnostics = diags,
                    AnalyzersLoadedCount = 5,
                    AvailableAnalyzerCategories = ["Design", "Maintainability", "Performance", "Reliability"]
                }
            );

            var extractor = new CapturingStubExtractor(graph, "Roslyn");
            using var sessions = new WorkspaceSessionManager([extractor]);
            var tools = new ArchLensTools(sessions, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()]);

            // 1. Default call: architectural profile + maxPerRule=5 + ruleSummary/byCategory/byProject
            var defRes = await tools.GetAnalyzerDiagnosticsAsync(tempDir);
            Assert.NotEqual(true, defRes.IsError);
            Assert.Equal("architectural", extractor.LastOptions?.AnalyzerProfile);

            using (var doc = ParseToolJson(defRes))
            {
                var root = doc.RootElement;
                Assert.Equal("architectural", root.GetProperty("profile").GetString());
                // CA1822 filtered out by architectural profile -> 8 CA2000 + 1 CA1001 = 9 total
                Assert.Equal(9, root.GetProperty("totalDiagnostics").GetInt32());
                // Default maxPerRule=5 caps CA2000 to 5 + 1 CA1001 = 6 returned
                Assert.Equal(6, root.GetProperty("returnedCount").GetInt32());
                Assert.True(root.GetProperty("truncated").GetBoolean());

                var ruleSummary = root.GetProperty("ruleSummary").EnumerateArray().ToList();
                Assert.Equal(2, ruleSummary.Count);
                Assert.Equal("CA2000", ruleSummary[0].GetProperty("id").GetString());
                Assert.Equal(8, ruleSummary[0].GetProperty("count").GetInt32());
                Assert.Equal(8, root.GetProperty("byCategory").GetProperty("Reliability").GetInt32());
                Assert.Equal(1, root.GetProperty("byProject").GetProperty("Core").GetInt32());
            }

            // 2. summaryOnly: true still emits ruleSummary, byCategory, byProject, profile
            var sumRes = await tools.GetAnalyzerDiagnosticsAsync(tempDir, summaryOnly: true);
            Assert.NotEqual(true, sumRes.IsError);
            using (var doc = ParseToolJson(sumRes))
            {
                var root = doc.RootElement;
                Assert.Equal("architectural", root.GetProperty("profile").GetString());
                Assert.Equal(2, root.GetProperty("ruleSummary").GetArrayLength());
                Assert.True(root.TryGetProperty("byCategory", out _));
                Assert.True(root.TryGetProperty("byProject", out _));
                Assert.False(root.TryGetProperty("diagnostics", out _));
            }

            // 3. excludeRules + profile: "all" + maxPerRule: 2
            var customRes = await tools.GetAnalyzerDiagnosticsAsync(tempDir, profile: "all", maxPerRule: 2, excludeRules: "CA2000");
            Assert.NotEqual(true, customRes.IsError);
            Assert.Null(extractor.LastOptions?.AnalyzerProfile);
            using (var doc = ParseToolJson(customRes))
            {
                var root = doc.RootElement;
                Assert.Equal("all", root.GetProperty("profile").GetString());
                var ids = root.GetProperty("diagnostics").EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToList();
                Assert.DoesNotContain("CA2000", ids);
                Assert.Contains("CA1822", ids);
                Assert.Contains("CA1001", ids);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Diff_PersistentSqliteBaseline_SafeExternalSavePath_Deltas_AndGitRefValidation()
    {
        var tempDir = CreateTempDir();
        var cacheDb = Path.Combine(tempDir, "cache.db");
        var archLensTempBaseline = Path.Combine(Path.GetTempPath(), "ArchLens", $"v016-test-{Guid.NewGuid():N}.json");
        try
        {
            var graphV1 = new CodeGraph(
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
                        CyclomaticComplexity = 5,
                        Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" },
                        CognitiveComplexity = 4
                    }
                ],
                [],
                new CodeGraphOptions
                {
                    Projects = [new ProjectInfo("App", "App.csproj", "net10.0", [], [], 1, 1)],
                    LoadStatus = new GraphLoadStatus("roslyn", 1, 1, 0, false, false)
                }
            );

            var graphV2 = new CodeGraph(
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
                        CyclomaticComplexity = 9,
                        Metadata = new Dictionary<string, string> { ["isEntryPointMain"] = "true" },
                        CognitiveComplexity = 10
                    },
                    new CodeNode(
                        "App.Orphan",
                        "Orphan",
                        "App.Orphan",
                        NodeKind.Type,
                        "App")
                    {
                        Namespace = "App",
                        TypeKind = TypeKind.Class,
                        CyclomaticComplexity = 3,
                        CognitiveComplexity = 2
                    }
                ],
                [],
                new CodeGraphOptions
                {
                    Projects = [new ProjectInfo("App", "App.csproj", "net10.0", [], [], 2, 1)],
                    LoadStatus = new GraphLoadStatus("roslyn", 1, 1, 0, false, false)
                }
            );

            using var persistentCache = new SqliteGraphCache(cacheDb);

            // Session 1: first diff captures baseline into persistent SQLite cache
            using (var session1 = new WorkspaceSessionManager([new CapturingStubExtractor(graphV1, "Roslyn")], persistentCache))
            {
                var tools1 = new ArchLensTools(session1, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()], persistentCache: persistentCache);
                var setRes = await tools1.DiffAgainstBaselineAsync(tempDir);
                Assert.NotEqual(true, setRes.IsError);
                using var setDoc = ParseToolJson(setRes);
                Assert.Equal("baseline_set", setDoc.RootElement.GetProperty("status").GetString());
                Assert.Equal("local-cache", setDoc.RootElement.GetProperty("baselineSource").GetString());

                // Also verify saveBaseline allows ArchLens dedicated temp folder while rejecting arbitrary temp root
                var safeSaveRes = await tools1.DiffAgainstBaselineAsync(tempDir, saveBaseline: true, baselineFile: archLensTempBaseline);
                Assert.NotEqual(true, safeSaveRes.IsError);
                Assert.True(File.Exists(archLensTempBaseline));
            }

            // Simulate a C# source edit between sessions so snapshot_cache invalidates and session2 extracts graphV2
            File.WriteAllText(Path.Combine(tempDir, "Orphan.cs"), "namespace App; internal class Orphan {}");

            // Session 2 (simulating MCP server restart): loads persisted SQLite baseline automatically & computes new deltas!
            using (var session2 = new WorkspaceSessionManager([new CapturingStubExtractor(graphV2, "Roslyn")], persistentCache))
            {
                var tools2 = new ArchLensTools(session2, new ArchitectureAnalyzerService(), new GraphSqlQueryEngine(), [new YamlRuleSetProvider()], persistentCache: persistentCache);
                var diffRes = await tools2.DiffAgainstBaselineAsync(tempDir);
                Assert.NotEqual(true, diffRes.IsError);
                using var diffDoc = ParseToolJson(diffRes);
                var root = diffDoc.RootElement;
                Assert.StartsWith("local-cache", root.GetProperty("baselineSource").GetString(), StringComparison.Ordinal);

                var diff = root.GetProperty("diff");
                Assert.Equal(1, diff.GetProperty("typeCountDelta").GetInt32());
                Assert.Equal(7, diff.GetProperty("totalComplexityDelta").GetInt32()); // (9+3) - 5
                Assert.Equal(8, diff.GetProperty("totalCognitiveDelta").GetInt32());  // (10+2) - 4
                Assert.Equal(1, diff.GetProperty("deadCodeCountDelta").GetInt32());

                // Invalid / conflicting gitRef errors cleanly
                var badRef = await tools2.DiffAgainstBaselineAsync(tempDir, gitRef: "--upload-pack=evil");
                Assert.True(badRef.IsError);

                var conflictRef = await tools2.DiffAgainstBaselineAsync(tempDir, gitRef: "HEAD", saveBaseline: true);
                Assert.True(conflictRef.IsError);

                // resetBaseline emits note when disk .archlens-baseline.json exists
                BaselineStore.Save(Path.Combine(tempDir, BaselineStore.DefaultFileName),
                    new ArchitectureSnapshot("disk-1", tempDir, DateTimeOffset.UtcNow, graphV1));
                var resetRes = await tools2.DiffAgainstBaselineAsync(tempDir, resetBaseline: true);
                Assert.NotEqual(true, resetRes.IsError);
                using var resetDoc = ParseToolJson(resetRes);
                Assert.Equal("baseline_set", resetDoc.RootElement.GetProperty("status").GetString());
                Assert.Contains(".archlens-baseline.json", resetDoc.RootElement.GetProperty("note").GetString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            if (File.Exists(archLensTempBaseline)) File.Delete(archLensTempBaseline);
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void PromptsAndResources_ReflectV016CapabilitiesAndNormalizedLf()
    {
        var audit = ArchLensPrompts.AuditArchitecture("./MyApp.slnx", "clean-architecture");
        Assert.DoesNotContain("includeAnalyzers: true", audit, StringComparison.Ordinal);
        Assert.Contains("suggest_config", audit, StringComparison.Ordinal);
        Assert.Contains("analyzers(", audit, StringComparison.Ordinal);
        Assert.Contains("profile: \"architectural\"", audit, StringComparison.Ordinal);

        var deadPrompt = ArchLensPrompts.InvestigateDeadCode("./MyApp.slnx", "MyApp.*");
        Assert.Contains("testOnlyCount", deadPrompt, StringComparison.Ordinal);
        Assert.Contains("includeTestOnly", deadPrompt, StringComparison.Ordinal);

        var presets = ArchLensResources.GetPresetsCatalog();
        Assert.DoesNotContain("\r", presets, StringComparison.Ordinal);
        foreach (var id in new[] { "clean-architecture", "vertical-slice", "modular-monolith", "ddd", "library", "minimal" })
        {
            Assert.Contains($"## `{id}`", presets, StringComparison.Ordinal);
        }

        // Neither vertical-slice nor modular-monolith templates should contain Clean Architecture `# layers:`
        var vsaSection = ExtractSection(presets, "## `vertical-slice`", "## `modular-monolith`");
        var modSection = ExtractSection(presets, "## `modular-monolith`", "## `ddd`");
        Assert.DoesNotContain("# layers:", vsaSection, StringComparison.Ordinal);
        Assert.DoesNotContain("# layers:", modSection, StringComparison.Ordinal);

        var rulesRef = ArchLensResources.GetRulesReference();
        Assert.DoesNotContain("\r", rulesRef, StringComparison.Ordinal);
        Assert.Contains("library", rulesRef, StringComparison.Ordinal);
        Assert.Contains("minimal", rulesRef, StringComparison.Ordinal);
        Assert.Contains("suggest_config", rulesRef, StringComparison.Ordinal);
        Assert.Contains("scalar", rulesRef, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("aliases", rulesRef, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractSection(string text, string startMarker, string endMarker)
    {
        var s = text.IndexOf(startMarker, StringComparison.Ordinal);
        var e = text.IndexOf(endMarker, StringComparison.Ordinal);
        Assert.True(s >= 0 && e > s, $"Could not find section '{startMarker}'..'{endMarker}'.");
        return text[s..e];
    }

    private static string?[] GetEnumStrings(JsonElement prop) =>
        prop.GetProperty("enum").EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Null ? null : e.GetString()).ToArray();

    private static JsonDocument ParseToolJson(CallToolResult result)
    {
        var text = Assert.IsType<TextContentBlock>(result.Content[0]).Text;
        return JsonDocument.Parse(text);
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"archlens-v016-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup race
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

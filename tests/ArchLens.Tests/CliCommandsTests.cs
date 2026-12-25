using System.Diagnostics;
using System.Text.Json;

namespace ArchLens.Tests;

public sealed class CliCommandsTests
{
    [Fact]
    public async Task SmartInit_AndSuggestConfig_InfersTopology_SupportsStdoutDryRun_AndTemplateOnlyFallback()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        var emptyDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Demo.slnx", """
                <Solution>
                  <Project Path="src/Demo.Domain/Demo.Domain.csproj" />
                  <Project Path="src/Demo.App/Demo.App.csproj" />
                </Solution>
                """);
            WriteCsproj(tempDir, "src/Demo.Domain/Demo.Domain.csproj", isExe: false);
            WriteFile(tempDir, "src/Demo.Domain/Order.cs", """
                namespace Demo.Domain;
                public sealed class Order { public int Id { get; set; } }
                """);
            WriteCsproj(tempDir, "src/Demo.App/Demo.App.csproj", isExe: true, projectRefs: [@"..\Demo.Domain\Demo.Domain.csproj"]);
            WriteFile(tempDir, "src/Demo.App/Program.cs", """
                using Demo.Domain;
                namespace Demo.App;
                public static class Program { public static void Main() { _ = new Order(); } }
                """);

            // 1. suggest-config --json
            var (scCode, scOut, scErr) = await RunCliAsync(cliDll, $"suggest-config \"{tempDir}\" --json --no-cache");
            Assert.Equal(0, scCode);
            Assert.True(string.IsNullOrWhiteSpace(scErr), scErr);
            using (var doc = JsonDocument.Parse(scOut))
            {
                Assert.Equal("Demo", doc.RootElement.GetProperty("rootNamespace").GetString());
                Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("recommendedPreset").GetString()));
                Assert.Contains("root_namespace: \"Demo\"", doc.RootElement.GetProperty("yaml").GetString(), StringComparison.Ordinal);
            }

            // 2. init --stdout previews inferred YAML without creating .archlens.yaml
            var (stdCode, stdOut, _) = await RunCliAsync(cliDll, $"init \"{tempDir}\" --stdout --no-cache");
            Assert.Equal(0, stdCode);
            Assert.Contains("root_namespace: \"Demo\"", stdOut, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(tempDir, ".archlens.yaml")));

            // 3. init --dry-run --json previews inferred config
            var (dryCode, dryOut, _) = await RunCliAsync(cliDll, $"init \"{tempDir}\" --dry-run --json --no-cache");
            Assert.Equal(0, dryCode);
            using (var doc = JsonDocument.Parse(dryOut))
            {
                Assert.Equal("preview", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("inferred", doc.RootElement.GetProperty("mode").GetString());
                Assert.Equal("Demo", doc.RootElement.GetProperty("rootNamespace").GetString());
            }
            Assert.False(File.Exists(Path.Combine(tempDir, ".archlens.yaml")));

            // 4. smart init writes inferred .archlens.yaml
            var (initCode, initOut, _) = await RunCliAsync(cliDll, $"init \"{tempDir}\" --json --no-cache");
            Assert.Equal(0, initCode);
            using (var doc = JsonDocument.Parse(initOut))
            {
                Assert.Equal("generated", doc.RootElement.GetProperty("status").GetString());
                Assert.Equal("inferred", doc.RootElement.GetProperty("mode").GetString());
            }
            var yamlPath = Path.Combine(tempDir, ".archlens.yaml");
            Assert.True(File.Exists(yamlPath));
            Assert.Contains("root_namespace: \"Demo\"", File.ReadAllText(yamlPath), StringComparison.Ordinal);

            // 5. init --template-only --preset library --force overwrites with static template
            var (tplCode, tplOut, _) = await RunCliAsync(cliDll, $"init \"{tempDir}\" --template-only --preset library --force --json");
            Assert.Equal(0, tplCode);
            using (var doc = JsonDocument.Parse(tplOut))
            {
                Assert.Equal("template", doc.RootElement.GetProperty("mode").GetString());
                Assert.Equal("library", doc.RootElement.GetProperty("preset").GetString());
            }
            Assert.Contains("preset: library", File.ReadAllText(yamlPath), StringComparison.Ordinal);

            // 6. init on empty dir falls back seamlessly to static template
            var (emptyCode, emptyOut, _) = await RunCliAsync(cliDll, $"init \"{emptyDir}\" --json");
            Assert.Equal(0, emptyCode);
            using (var doc = JsonDocument.Parse(emptyOut))
            {
                Assert.Equal("template", doc.RootElement.GetProperty("mode").GetString());
            }
            Assert.True(File.Exists(Path.Combine(emptyDir, ".archlens.yaml")));
        }
        finally
        {
            TryDeleteDir(tempDir);
            TryDeleteDir(emptyDir);
        }
    }

    [Fact]
    public async Task InitAgent_WritesManagedAgentsSection_IsIdempotent_AndPreservesExistingContent()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        var customDir = CreateTempDir();
        var afterDir = CreateTempDir();
        try
        {
            // 1. New repository: config + managed AGENTS.md section.
            var (code, stdout, stderr) = await RunCliAsync(cliDll, $"init \"{tempDir}\" --template-only --agent --json");
            Assert.Equal(0, code);
            Assert.True(string.IsNullOrWhiteSpace(stderr), stderr);
            using (var doc = JsonDocument.Parse(stdout))
            {
                Assert.Equal("generated", doc.RootElement.GetProperty("status").GetString());
                Assert.True(doc.RootElement.GetProperty("configWritten").GetBoolean());
                var reportedAgentsPath = doc.RootElement.GetProperty("agentInstructionsPath").GetString();
                Assert.True(File.Exists(reportedAgentsPath));
            }

            var agentsPath = Path.Combine(tempDir, "AGENTS.md");
            var agentsText = File.ReadAllText(agentsPath);
            Assert.Contains("<!-- archlens:begin -->", agentsText, StringComparison.Ordinal);
            Assert.Contains("<!-- archlens:end -->", agentsText, StringComparison.Ordinal);
            Assert.Contains("Start with `overview`", agentsText, StringComparison.Ordinal);
            Assert.Contains("C#/.NET", agentsText, StringComparison.Ordinal);

            // 2. Existing config: --agent is an agent-only update and stays idempotent.
            var configPath = Path.Combine(tempDir, ".archlens.yaml");
            var configBefore = File.ReadAllText(configPath);
            var (againCode, againOut, _) = await RunCliAsync(cliDll, $"init \"{tempDir}\" --agent --json");
            Assert.Equal(0, againCode);
            using (var doc = JsonDocument.Parse(againOut))
            {
                Assert.Equal("agent-only", doc.RootElement.GetProperty("mode").GetString());
                Assert.False(doc.RootElement.GetProperty("configWritten").GetBoolean());
            }
            Assert.Equal(configBefore, File.ReadAllText(configPath));
            var rewritten = File.ReadAllText(agentsPath);
            Assert.Equal(1, CountOccurrences(rewritten, "<!-- archlens:begin -->"));
            Assert.Equal(1, CountOccurrences(rewritten, "<!-- archlens:end -->"));

            // 3. Existing hand-written AGENTS.md content is preserved; the managed block is appended.
            File.WriteAllText(Path.Combine(customDir, "AGENTS.md"), "# Repo rules\n\nKeep comments minimal.\n");
            var (customCode, _, _) = await RunCliAsync(cliDll, $"init \"{customDir}\" --template-only --agent --json");
            Assert.Equal(0, customCode);
            var customText = File.ReadAllText(Path.Combine(customDir, "AGENTS.md"));
            Assert.Contains("# Repo rules", customText, StringComparison.Ordinal);
            Assert.Contains("Keep comments minimal.", customText, StringComparison.Ordinal);
            Assert.Contains("<!-- archlens:begin -->", customText, StringComparison.Ordinal);
            Assert.DoesNotContain("\r\n", customText, StringComparison.Ordinal);

            // 4. A managed block followed by hand-written text stays byte-identical on rerun.
            var afterPath = Path.Combine(afterDir, "AGENTS.md");
            File.WriteAllText(afterPath, "<!-- archlens:begin -->\n## Old\n<!-- archlens:end -->\n\nBody text.\n");
            var (afterFirstCode, _, _) = await RunCliAsync(cliDll, $"init \"{afterDir}\" --template-only --agent --json");
            Assert.Equal(0, afterFirstCode);
            var afterFirst = File.ReadAllText(afterPath);
            var (afterSecondCode, _, _) = await RunCliAsync(cliDll, $"init \"{afterDir}\" --agent --json");
            Assert.Equal(0, afterSecondCode);
            Assert.Equal(afterFirst, File.ReadAllText(afterPath));
            Assert.Contains("Body text.", afterFirst, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
            TryDeleteDir(customDir);
            TryDeleteDir(afterDir);
        }
    }

    [Fact]
    public async Task InitAgent_PreviewDoesNotWrite_AndMalformedMarkersFailBeforeConfigWrite()
    {
        var cliDll = ResolveCliDll();
        var previewDir = CreateTempDir();
        var malformedDir = CreateTempDir();
        var duplicateDir = CreateTempDir();
        var strayEndDir = CreateTempDir();
        var existingPreviewDir = CreateTempDir();
        try
        {
            var (previewCode, previewOut, _) = await RunCliAsync(cliDll, $"init \"{previewDir}\" --template-only --agent --dry-run --json");
            Assert.Equal(0, previewCode);
            using (var doc = JsonDocument.Parse(previewOut))
            {
                Assert.Equal("preview", doc.RootElement.GetProperty("status").GetString());
                Assert.Contains("<!-- archlens:begin -->", doc.RootElement.GetProperty("agentInstructions").GetString(), StringComparison.Ordinal);
            }
            Assert.False(File.Exists(Path.Combine(previewDir, "AGENTS.md")));
            Assert.False(File.Exists(Path.Combine(previewDir, ".archlens.yaml")));

            var existingConfigPath = Path.Combine(existingPreviewDir, ".archlens.yaml");
            File.WriteAllText(existingConfigPath, "version: 1\npreset: minimal\n");
            var (existingPreviewCode, existingPreviewOut, _) = await RunCliAsync(cliDll, $"init \"{existingPreviewDir}\" --dry-run --agent --json");
            Assert.Equal(0, existingPreviewCode);
            using (var doc = JsonDocument.Parse(existingPreviewOut))
            {
                Assert.Equal("agent-only", doc.RootElement.GetProperty("mode").GetString());
                Assert.False(doc.RootElement.GetProperty("configWritten").GetBoolean());
                Assert.Contains("<!-- archlens:begin -->", doc.RootElement.GetProperty("agentInstructions").GetString(), StringComparison.Ordinal);
            }
            Assert.Equal("version: 1\npreset: minimal\n", File.ReadAllText(existingConfigPath));
            Assert.False(File.Exists(Path.Combine(existingPreviewDir, "AGENTS.md")));

            // A plain preview still works when a config exists; only the write path is gated.
            var (plainPreviewCode, plainPreviewOut, _) = await RunCliAsync(cliDll, $"init \"{existingPreviewDir}\" --dry-run --json");
            Assert.Equal(0, plainPreviewCode);
            using (var doc = JsonDocument.Parse(plainPreviewOut))
            {
                Assert.Equal("preview", doc.RootElement.GetProperty("status").GetString());
            }
            Assert.Equal("version: 1\npreset: minimal\n", File.ReadAllText(existingConfigPath));

            File.WriteAllText(Path.Combine(malformedDir, "AGENTS.md"), "# Rules\n\n<!-- archlens:begin -->\nstale\n");
            var (previewBadCode, previewBadOut, _) = await RunCliAsync(cliDll, $"init \"{malformedDir}\" --dry-run --agent --json");
            Assert.Equal(2, previewBadCode);
            Assert.Contains("agent_instructions_failed", previewBadOut, StringComparison.Ordinal);
            var (badCode, badOut, _) = await RunCliAsync(cliDll, $"init \"{malformedDir}\" --template-only --agent --json");
            Assert.Equal(2, badCode);
            Assert.Contains("agent_instructions_failed", badOut, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(malformedDir, ".archlens.yaml")));

            var block = "<!-- archlens:begin -->\n## Old\n<!-- archlens:end -->\n";
            File.WriteAllText(Path.Combine(duplicateDir, "AGENTS.md"), block + "\n" + block);
            var (dupCode, dupOut, _) = await RunCliAsync(cliDll, $"init \"{duplicateDir}\" --template-only --agent --json");
            Assert.Equal(2, dupCode);
            Assert.Contains("multiple ArchLens marker blocks", dupOut, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(duplicateDir, ".archlens.yaml")));

            File.WriteAllText(Path.Combine(strayEndDir, "AGENTS.md"), block + "Body text.\n<!-- archlens:end -->\n");
            var (strayCode, strayOut, _) = await RunCliAsync(cliDll, $"init \"{strayEndDir}\" --template-only --agent --json");
            Assert.Equal(2, strayCode);
            Assert.Contains("multiple ArchLens end markers", strayOut, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(strayEndDir, ".archlens.yaml")));
        }
        finally
        {
            TryDeleteDir(previewDir);
            TryDeleteDir(malformedDir);
            TryDeleteDir(duplicateDir);
            TryDeleteDir(strayEndDir);
            TryDeleteDir(existingPreviewDir);
        }
    }

    [Fact]
    public async Task DegradedWorkspaceGate_AbortsBeforeMisleadingHeadline_AndConsistentOutputOnError()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteCsproj(tempDir, "Broken.csproj", isExe: true);
            WriteFile(tempDir, "Program.cs", """
                namespace Broken;
                public static class Program
                {
                    private static readonly TotallyMissingType _broken = null!;
                    public static void Main() { _ = _broken; }
                }
                """);

            // Text check: exit 2 and MUST NOT print misleading "0 errors, 0 warnings" to stdout
            var (chkCode, chkOut, chkErr) = await RunCliAsync(cliDll, $"check \"{tempDir}\" --no-cache");
            Assert.Equal(2, chkCode);
            Assert.DoesNotContain("0 errors, 0 warnings", chkOut, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Degraded", chkErr, StringComparison.OrdinalIgnoreCase);

            // Text di: exit 2 and MUST NOT print misleading "0 registrations" to stdout
            var (diCode, diOut, diErr) = await RunCliAsync(cliDll, $"di \"{tempDir}\" --no-cache");
            Assert.Equal(2, diCode);
            Assert.DoesNotContain("DI Analysis:", diOut, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Degraded", diErr, StringComparison.OrdinalIgnoreCase);

            // Text analyzers: exit 2 and MUST NOT print misleading "0 diagnostics" to stdout
            var (anCode, anOut, anErr) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --no-cache");
            Assert.Equal(2, anCode);
            Assert.DoesNotContain("Roslyn Analyzers", anOut, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Degraded", anErr, StringComparison.OrdinalIgnoreCase);

            // Text report: exit 2 and MUST NOT write HTML file
            var reportPath = Path.Combine(tempDir, "should-not-exist.html");
            var (repCode, _, repErr) = await RunCliAsync(cliDll, $"report \"{tempDir}\" --output \"{reportPath}\" --no-cache");
            Assert.Equal(2, repCode);
            Assert.False(File.Exists(reportPath));
            Assert.Contains("Degraded", repErr, StringComparison.OrdinalIgnoreCase);

            // Consistent --output on error for BOTH --json and --sarif
            var jsonErrOut = Path.Combine(tempDir, "check-err.json");
            var (jsonCode, _, _) = await RunCliAsync(cliDll, $"check \"{tempDir}\" --json --output \"{jsonErrOut}\" --no-cache");
            Assert.Equal(2, jsonCode);
            Assert.True(File.Exists(jsonErrOut));
            using (var doc = JsonDocument.Parse(File.ReadAllText(jsonErrOut)))
            {
                Assert.Equal("degraded_workspace", doc.RootElement.GetProperty("error").GetString());
            }

            var sarifErrOut = Path.Combine(tempDir, "check-err.sarif");
            var (sarifCode, _, _) = await RunCliAsync(cliDll, $"check \"{tempDir}\" --sarif --output \"{sarifErrOut}\" --no-cache");
            Assert.Equal(2, sarifCode);
            Assert.True(File.Exists(sarifErrOut));
            using (var doc = JsonDocument.Parse(File.ReadAllText(sarifErrOut)))
            {
                var inv = doc.RootElement.GetProperty("runs")[0].GetProperty("invocations")[0];
                Assert.False(inv.GetProperty("executionSuccessful").GetBoolean());
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task DeadCode_TestOnlySplit_IncludeTestOnly_DuplicateFqnDisambiguation_AndCheckRuleScanTests()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "DeadDemo.slnx", """
                <Solution>
                  <Project Path="src/ProdA/ProdA.csproj" />
                  <Project Path="src/ProdB/ProdB.csproj" />
                  <Project Path="tests/ProdA.Tests/ProdA.Tests.csproj" />
                </Solution>
                """);
            WriteCsproj(tempDir, "src/ProdA/ProdA.csproj", isExe: true);
            WriteFile(tempDir, "src/ProdA/Program.cs", """
                namespace Shared
                {
                    internal sealed class DupDead { public int X() => 1; }
                }
                namespace ProdA
                {
                    public sealed class TestOnlyHelper { public int Value() => 42; }
                    internal sealed class TrulyDeadType { public int Y() => 2; }
                    public static class Program { public static void Main() { } }
                }
                """);

            WriteCsproj(tempDir, "src/ProdB/ProdB.csproj", isExe: true);
            WriteFile(tempDir, "src/ProdB/Program.cs", """
                namespace Shared
                {
                    internal sealed class DupDead { public int Z() => 3; }
                }
                namespace ProdB
                {
                    public static class Program { public static void Main() { } }
                }
                """);

            WriteCsproj(tempDir, "tests/ProdA.Tests/ProdA.Tests.csproj", isExe: false, projectRefs: [@"..\..\src\ProdA\ProdA.csproj"]);
            WriteFile(tempDir, "tests/ProdA.Tests/HelperTests.cs", """
                using ProdA;
                namespace ProdA.Tests;
                public sealed class HelperTests
                {
                    public int Run() => new TestOnlyHelper().Value();
                }
                """);

            // 1. dead-code --json scans test references automatically and separates TestOnlyHelper into testOnlyCandidates
            var (dcJsonCode, dcJsonOut, _) = await RunCliAsync(cliDll, $"dead-code \"{tempDir}\" --profile app --json --no-cache");
            Assert.Equal(0, dcJsonCode);
            using (var doc = JsonDocument.Parse(dcJsonOut))
            {
                Assert.True(doc.RootElement.GetProperty("testReferencesScanned").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("testOnlyCount").GetInt32() >= 1);
                var cands = doc.RootElement.GetProperty("candidates").EnumerateArray()
                    .Select(e => e.GetProperty("fullName").GetString())
                    .ToList();
                Assert.Contains("ProdA.TrulyDeadType", cands);
                Assert.DoesNotContain("ProdA.TestOnlyHelper", cands);
                var testOnlyCands = doc.RootElement.GetProperty("testOnlyCandidates").EnumerateArray()
                    .Select(e => e.GetProperty("fullName").GetString())
                    .ToList();
                Assert.Contains("ProdA.TestOnlyHelper", testOnlyCands);
            }

            // 2. dead-code text disambiguates duplicate FQN with ProjectName:: prefix & prints Test-only references note
            var (dcTextCode, dcTextOut, _) = await RunCliAsync(cliDll, $"dead-code \"{tempDir}\" --profile app --no-cache");
            Assert.Equal(0, dcTextCode);
            Assert.Contains("Test-only references:", dcTextOut, StringComparison.Ordinal);
            Assert.Contains("ProdA::Shared.DupDead", dcTextOut, StringComparison.Ordinal);
            Assert.Contains("ProdB::Shared.DupDead", dcTextOut, StringComparison.Ordinal);

            // 3. dead-code --include-test-only --json merges TestOnlyHelper into candidates
            var (incCode, incOut, _) = await RunCliAsync(cliDll, $"dead-code \"{tempDir}\" --profile app --include-test-only --json --no-cache");
            Assert.Equal(0, incCode);
            using (var doc = JsonDocument.Parse(incOut))
            {
                var candsWithTestOnly = doc.RootElement.GetProperty("candidates").EnumerateArray()
                    .Select(e => e.GetProperty("fullName").GetString())
                    .ToList();
                Assert.Contains("ProdA.TestOnlyHelper", candsWithTestOnly);
            }

            // 4. check with no_dead_code rule also passes ScanTestReferences: true
            var rulesYaml = Path.Combine(tempDir, "dc-rules.yaml");
            File.WriteAllText(rulesYaml, """
                version: 1
                rules:
                  - id: DC-001
                    name: No dead code
                    type: no_dead_code
                    severity: warning
                    profile: app
                """);
            var (chkCode, chkOut, _) = await RunCliAsync(cliDll, $"check \"{tempDir}\" --rules \"{rulesYaml}\" --json --no-cache");
            Assert.Equal(0, chkCode);
            Assert.DoesNotContain("ProdA.TestOnlyHelper", chkOut, StringComparison.Ordinal);
            Assert.Contains("ProdA.TrulyDeadType", chkOut, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Hotspots_Inspect_Impact_AndDi_Wave1BUpgrades()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Wave1B.slnx", """
                <Solution>
                  <Project Path="src/Core/Core.csproj" />
                  <Project Path="src/Infra/Infra.csproj" />
                </Solution>
                """);

            WriteCsproj(tempDir, "src/Core/Core.csproj", isExe: false);
            WriteFile(tempDir, "src/Core/CoreTypes.cs", """
                using System.Collections.Generic;
                namespace DupNs
                {
                    public sealed class Worker
                    {
                        public int Compute(Dictionary<string, List<int>> input, bool flag)
                        {
                            var total = 0;
                            if (flag)
                            {
                                foreach (var kv in input)
                                {
                                    if (kv.Value.Count > 0) total += kv.Value[0];
                                }
                            }
                            return total;
                        }
                    }
                }
                namespace Core
                {
                    public interface ICrossPort { void Send(); }
                    public sealed class CoreEntity { public int Id { get; set; } }
                    public sealed class SplitService
                    {
                        private int _a;
                        private int _b;
                        public int GetA() => _a;
                        public int ComputeA(int v) { _a = v; return GetA() + 1; }
                        public int GetB() => _b;
                        public int ComputeB(int v) { _b = v; return GetB() + 1; }
                    }
                }
                """);

            WriteCsproj(tempDir, "src/Infra/Infra.csproj", isExe: true, projectRefs: [@"..\Core\Core.csproj"]);
            WriteFile(tempDir, "src/Infra/InfraTypes.cs", """
                using Core;
                namespace DupNs
                {
                    public sealed class Worker
                    {
                        public int Run(int x) => x > 0 ? x : -x;
                    }
                }
                namespace Infra
                {
                    public sealed class CrossPortImpl : ICrossPort { public void Send() { } }
                    public interface ILocalWrapper { void Exec(); }
                    public sealed class LocalWrapperImpl : ILocalWrapper { public void Exec() { } }
                    public sealed class ConsumerA { public CoreEntity Create() => new(); }
                    public sealed class ConsumerB { public CoreEntity Create() => new(); }
                    public static class Program
                    {
                        public static void Main()
                        {
                            _ = new ConsumerA().Create();
                            _ = new ConsumerB().Create();
                        }
                    }
                }
                """);

            // 1. hotspots --scope method omits LCOM4=0/ctor=0 and compacts System.Collections.Generic.*
            var (hmCode, hmOut, _) = await RunCliAsync(cliDll, $"hotspots \"{tempDir}\" --scope method --top 10 --no-cache");
            Assert.Equal(0, hmCode);
            Assert.DoesNotContain("LCOM4=0", hmOut, StringComparison.Ordinal);
            Assert.DoesNotContain("ctor=0", hmOut, StringComparison.Ordinal);
            Assert.DoesNotContain("System.Collections.Generic.", hmOut, StringComparison.Ordinal);
            Assert.Contains("Dictionary<string, List<int>>", hmOut, StringComparison.Ordinal);

            // 2. hotspots --scope type disambiguates duplicate FQNs & shows peak method
            var (htCode, htOut, _) = await RunCliAsync(cliDll, $"hotspots \"{tempDir}\" --scope type --include-methods --top 10 --no-cache");
            Assert.Equal(0, htCode);
            Assert.Contains("Core::DupNs.Worker", htOut, StringComparison.Ordinal);
            Assert.Contains("Infra::DupNs.Worker", htOut, StringComparison.Ordinal);
            Assert.Contains("peakCC=Compute", htOut, StringComparison.Ordinal);

            // 3. inspect on Type shows Top Methods and LCOM4 Clusters (text & JSON)
            var (inspTextCode, inspTextOut, _) = await RunCliAsync(cliDll, $"inspect \"{tempDir}\" SplitService --no-cache");
            Assert.Equal(0, inspTextCode);
            Assert.Contains("Top Methods", inspTextOut, StringComparison.Ordinal);
            Assert.Contains("LCOM4 Clusters (2):", inspTextOut, StringComparison.Ordinal);

            var (inspJsonCode, inspJsonOut, _) = await RunCliAsync(cliDll, $"inspect \"{tempDir}\" SplitService --json --no-cache");
            Assert.Equal(0, inspJsonCode);
            using (var doc = JsonDocument.Parse(inspJsonOut))
            {
                Assert.True(doc.RootElement.GetProperty("topMethods").GetArrayLength() >= 4);
                Assert.Equal(2, doc.RootElement.GetProperty("lcom4Clusters").GetArrayLength());
            }

            // 4. impact --summary-only includes TopDirectDependents (text & JSON)
            var (impTextCode, impTextOut, _) = await RunCliAsync(cliDll, $"impact \"{tempDir}\" CoreEntity --summary-only --no-cache");
            Assert.Equal(0, impTextCode);
            Assert.Contains("Top Direct Dependents", impTextOut, StringComparison.Ordinal);

            var (impJsonCode, impJsonOut, _) = await RunCliAsync(cliDll, $"impact \"{tempDir}\" CoreEntity --summary-only --json --no-cache");
            Assert.Equal(0, impJsonCode);
            using (var doc = JsonDocument.Parse(impJsonOut))
            {
                Assert.True(doc.RootElement.GetProperty("topDirectDependents").GetArrayLength() >= 2);
            }

            // 5. di distinguishes cross-project DIP ports vs same-project wrappers & supports --same-project-only
            var (diAllCode, diAllOut, _) = await RunCliAsync(cliDll, $"di \"{tempDir}\" --no-cache");
            Assert.Equal(0, diAllCode);
            Assert.Contains("cross-project DIP port", diAllOut, StringComparison.Ordinal);
            Assert.Contains("same-project", diAllOut, StringComparison.Ordinal);

            var (diSameCode, diSameOut, _) = await RunCliAsync(cliDll, $"di \"{tempDir}\" --same-project-only --json --no-cache");
            Assert.Equal(0, diSameCode);
            using (var doc = JsonDocument.Parse(diSameOut))
            {
                Assert.Equal(0, doc.RootElement.GetProperty("crossProjectSingleImplementationCount").GetInt32());
                Assert.Equal(1, doc.RootElement.GetProperty("sameProjectSingleImplementationCount").GetInt32());
                var singles = doc.RootElement.GetProperty("singleImplementationInterfaces").EnumerateArray().ToList();
                Assert.Single(singles);
                Assert.Equal("Infra.ILocalWrapper", singles[0].GetProperty("interfaceTypeId").GetString());
            }

            // 6. batch dispatches to the same handlers cleanly
            var (batchCode, batchOut, _) = await RunCliAsync(cliDll,
                $"batch \"{tempDir}\" --commands \"overview --summary-only;hotspots --top 5;check;dead-code --include-test-only;di --same-project-only;graph --scope project\" --no-cache");
            Assert.Equal(0, batchCode);
            using (var doc = JsonDocument.Parse(batchOut))
            {
                var results = doc.RootElement.GetProperty("results");
                Assert.True(results.TryGetProperty("overview --summary-only", out _));
                Assert.True(results.TryGetProperty("hotspots --top 5", out _));
                Assert.True(results.TryGetProperty("check", out _));
                Assert.True(results.TryGetProperty("dead-code --include-test-only", out _));
                Assert.True(results.TryGetProperty("di --same-project-only", out var diBatch));
                Assert.Equal(0, diBatch.GetProperty("crossProjectSingleImplementationCount").GetInt32());
                Assert.True(results.TryGetProperty("graph --scope project", out _));
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task Analyzers_CuratedArchitecturalProfile_RuleSummary_MaxPerRule_ExcludeRules_AndHtmlReport()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "AnalyzerDemo.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Library</OutputType>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                    <AnalysisLevel>latest-recommended</AnalysisLevel>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Sample.cs", """
                using System.IO;
                namespace AnalyzerDemo;

                public sealed class LeaksDisposableA
                {
                    private readonly MemoryStream _s = new();
                    public long Len() => _s.Length;
                }

                public sealed class LeaksDisposableB
                {
                    private readonly MemoryStream _s = new();
                    public long Len() => _s.Length;
                }

                public sealed class IgnoresReturn
                {
                    public void Bad(string s)
                    {
                        s.Trim();
                    }
                }
                """);

            // 1. Default analyzers uses architectural profile, returns ruleSummary/byCategory/byProject
            var (anJsonCode, anJsonOut, _) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --json --no-cache");
            Assert.Equal(0, anJsonCode);
            using (var doc = JsonDocument.Parse(anJsonOut))
            {
                var report = doc.RootElement.GetProperty("report");
                Assert.Equal("architectural", report.GetProperty("profile").GetString());
                Assert.True(report.GetProperty("totalDiagnostics").GetInt32() >= 2);
                Assert.True(report.GetProperty("ruleSummary").GetArrayLength() >= 1);
                Assert.True(report.TryGetProperty("byCategory", out _));
                Assert.True(report.TryGetProperty("byProject", out _));
            }

            // 2. Text output renders Rule Summary table
            var (anTextCode, anTextOut, _) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --no-cache");
            Assert.Equal(0, anTextCode);
            Assert.Contains("Rule Summary:", anTextOut, StringComparison.Ordinal);
            Assert.Contains("profile=architectural", anTextOut, StringComparison.Ordinal);

            // 3. --max-per-rule 1 and --exclude-rules CA1001
            var (capCode, capOut, _) = await RunCliAsync(cliDll, $"analyzers \"{tempDir}\" --max-per-rule 1 --exclude-rules CA1806 --json --no-cache");
            Assert.Equal(0, capCode);
            using (var doc = JsonDocument.Parse(capOut))
            {
                var diags = doc.RootElement.GetProperty("report").GetProperty("diagnostics").EnumerateArray().ToList();
                Assert.DoesNotContain(diags, d => d.GetProperty("id").GetString() == "CA1806");
                Assert.True(diags.Count(d => d.GetProperty("id").GetString() == "CA1001") <= 1);
            }

            // 4. HTML report --include-analyzers renders the Analyzers section
            var htmlPath = Path.Combine(tempDir, "report.html");
            var (repCode, _, repErr) = await RunCliAsync(cliDll, $"report \"{tempDir}\" --include-analyzers --output \"{htmlPath}\" --no-cache");
            Assert.Equal(0, repCode);
            Assert.True(File.Exists(htmlPath), repErr);
            var html = File.ReadAllText(htmlPath);
            Assert.Contains("Roslyn Analyzers", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("CA1001", html, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task BaselineAndDiff_AliasBaselineFile_SqliteFallback_GitRef_AndRichDeltas()
    {
        var cliDll = ResolveCliDll();
        var tempDir = CreateTempDir();
        try
        {
            WriteCsproj(tempDir, "GitDemo.csproj", isExe: true);
            WriteFile(tempDir, "Program.cs", """
                namespace GitDemo;
                public static class Program
                {
                    public static void Main() { _ = Calc(1); }
                    public static int Calc(int x) => x > 0 ? x : 0;
                }
                """);

            // Initialize a local git repo with an initial commit
            Assert.Equal(0, await RunProcessAsync("git", "init", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "config user.email test@example.com", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "config user.name Test", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "add .", tempDir));
            Assert.Equal(0, await RunProcessAsync("git", "commit -m init", tempDir));

            // 1. Save baseline (saves .archlens-baseline.json AND local SQLite baseline)
            var (baseCode, baseOut, baseErr) = await RunCliAsync(cliDll, $"baseline \"{tempDir}\" --json");
            Assert.Equal(0, baseCode);
            Assert.True(string.IsNullOrWhiteSpace(baseErr), baseErr);
            var baselineFile = Path.Combine(tempDir, ".archlens-baseline.json");
            Assert.True(File.Exists(baselineFile));
            using (var doc = JsonDocument.Parse(baseOut))
            {
                Assert.True(doc.RootElement.GetProperty("sqliteBaselineSaved").GetBoolean());
            }

            // Modify working tree (add a new class with branching)
            WriteFile(tempDir, "Extra.cs", """
                namespace GitDemo;
                internal sealed class AddedType
                {
                    public int Compute(int a, int b)
                    {
                        if (a > 0 && b > 0) return a + b;
                        if (a < 0) return -a;
                        return b;
                    }
                }
                """);

            // 2. diff --baseline-file alias works and emits rich deltas + baselineSource
            var (aliasCode, aliasOut, _) = await RunCliAsync(cliDll, $"diff \"{tempDir}\" --baseline-file \"{baselineFile}\" --json --no-cache");
            Assert.Equal(0, aliasCode);
            using (var doc = JsonDocument.Parse(aliasOut))
            {
                var diff = doc.RootElement.GetProperty("diff");
                Assert.Equal(1, diff.GetProperty("typeCountDelta").GetInt32());
                Assert.True(diff.GetProperty("totalComplexityDelta").GetInt32() > 0);
                Assert.True(diff.GetProperty("totalCognitiveDelta").GetInt32() > 0);
                Assert.True(diff.TryGetProperty("deadCodeCountDelta", out _));
                Assert.StartsWith("file:", diff.GetProperty("baselineSource").GetString(), StringComparison.Ordinal);
            }

            // 3. Delete .archlens-baseline.json -> diff falls back to persisted SQLite baseline!
            File.Delete(baselineFile);
            var (sqlCode, sqlOut, _) = await RunCliAsync(cliDll, $"diff \"{tempDir}\" --json");
            Assert.Equal(0, sqlCode);
            using (var doc = JsonDocument.Parse(sqlOut))
            {
                var diff = doc.RootElement.GetProperty("diff");
                Assert.Equal(1, diff.GetProperty("typeCountDelta").GetInt32());
                Assert.StartsWith("sqlite-baseline", diff.GetProperty("baselineSource").GetString(), StringComparison.Ordinal);
            }

            // 4. diff --git-ref HEAD uses GitWorktreeBaselineExtractor and renders rich deltas in text
            var (gitCode, gitOut, gitErr) = await RunCliAsync(cliDll, $"diff \"{tempDir}\" --git-ref HEAD");
            Assert.Equal(0, gitCode);
            Assert.True(string.IsNullOrWhiteSpace(gitErr), gitErr);
            Assert.Contains("Baseline source: git:HEAD", gitOut, StringComparison.Ordinal);
            Assert.Contains("Total complexity delta:", gitOut, StringComparison.Ordinal);
            Assert.Contains("Total cognitive delta:", gitOut, StringComparison.Ordinal);
            Assert.Contains("Dead-code delta:", gitOut, StringComparison.Ordinal);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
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

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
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

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), "archlens-v016cli-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteCsproj(string root, string relPath, bool isExe, string[]? projectRefs = null)
    {
        var refsBlock = projectRefs is { Length: > 0 }
            ? "\n  <ItemGroup>\n" + string.Join("\n", projectRefs.Select(r => $"    <ProjectReference Include=\"{r}\" />")) + "\n  </ItemGroup>"
            : string.Empty;
        var outputType = isExe ? "Exe" : "Library";
        WriteFile(root, relPath, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>{outputType}</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
              </PropertyGroup>{refsBlock}
            </Project>
            """);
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
            // Clear read-only git pack attributes on Windows before deleting
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }
}

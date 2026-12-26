using System.Diagnostics;
using System.Text.Json;
using ArchLens.Analysis;
using ArchLens.Extraction.Metadata;
using ArchLens.Mcp;
using ArchLens.Model;
using ArchLens.Runtime;
using Xunit;

namespace ArchLens.Tests;

public sealed class PublicApiDiffAndTimingTests
{
    private static CodeNode TypeNode(
        string id,
        string project = "Core",
        AccessibilityKind accessibility = AccessibilityKind.Public,
        TypeKind typeKind = TypeKind.Class,
        bool isAbstract = false,
        bool isStatic = false,
        Dictionary<string, string>? metadata = null) =>
        new(id, id.Split('.').Last(), id, NodeKind.Type, project)
        {
            Namespace = string.Join('.', id.Split('.').SkipLast(1)),
            Accessibility = accessibility,
            TypeKind = typeKind,
            IsAbstract = isAbstract,
            IsStatic = isStatic,
            Metadata = metadata
        };

    private static CodeNode MethodNode(
        string id,
        string ownerId,
        string name,
        string project = "Core",
        AccessibilityKind accessibility = AccessibilityKind.Public,
        string? returnType = "void",
        bool isAbstract = false,
        bool isStatic = false,
        Dictionary<string, string>? extraMetadata = null)
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetadataKeys.ContainingType] = ownerId,
            [MetadataKeys.MethodKind] = "Ordinary"
        };
        if (returnType is not null)
        {
            meta[MetadataKeys.ReturnType] = returnType;
        }
        if (extraMetadata is not null)
        {
            foreach (var (k, v) in extraMetadata) meta[k] = v;
        }

        return new CodeNode(id, name, id, NodeKind.Method, project)
        {
            Namespace = string.Join('.', ownerId.Split('.').SkipLast(1)),
            Accessibility = accessibility,
            ContainingTypeId = ownerId,
            IsAbstract = isAbstract,
            IsStatic = isStatic,
            Metadata = meta
        };
    }

    [Fact]
    public void PublicApiDiff_DetectsTypeAndMemberBreakingChanges()
    {
        var baseline = new CodeGraph("/repo",
        [
            TypeNode("Core.RemovedService"),
            TypeNode("Core.NarrowedService"),
            TypeNode("Core.KindChangedService", typeKind: TypeKind.Class),
            TypeNode("Core.ModifierService"),
            TypeNode("Core.StaticService", isStatic: true),
            TypeNode("Core.MemberHost"),
            MethodNode("Core.MemberHost.Gone()", "Core.MemberHost", "Gone"),
            MethodNode("Core.MemberHost.RenameParam(int)", "Core.MemberHost", "RenameParam"),
            MethodNode("Core.MemberHost.ChangeReturn()", "Core.MemberHost", "ChangeReturn", returnType: "int"),
            MethodNode("Core.MemberHost.NarrowMethod()", "Core.MemberHost", "NarrowMethod"),
            MethodNode("Core.MemberHost.ProtectedToInternal()", "Core.MemberHost", "ProtectedToInternal", accessibility: AccessibilityKind.Protected),
            MethodNode("Core.MemberHost.SameAlias()", "Core.MemberHost", "SameAlias", returnType: "System.Int32"),
            MethodNode("Core.MemberHost.GenericAlias()", "Core.MemberHost", "GenericAlias", returnType: "System.Threading.Tasks.Task<System.Decimal>"),
            MethodNode("Core.MemberHost.Hidden()", "Core.MemberHost", "Hidden", accessibility: AccessibilityKind.Internal),
            TypeNode("Core.InternalOnly", accessibility: AccessibilityKind.Internal),
            TypeNode("Tests.Ignored", project: "Tests", metadata: new Dictionary<string, string> { [MetadataKeys.IsTestProject] = "true" })
        ], [], new CodeGraphOptions { MethodsIncluded = true });

        var current = new CodeGraph("/repo",
        [
            TypeNode("Core.NarrowedService", accessibility: AccessibilityKind.Internal),
            TypeNode("Core.KindChangedService", typeKind: TypeKind.Struct),
            TypeNode("Core.ModifierService", isAbstract: true, isStatic: false),
            TypeNode("Core.StaticService", isStatic: false),
            TypeNode("Core.MemberHost"),
            MethodNode("Core.MemberHost.RenameParam(string)", "Core.MemberHost", "RenameParam"),
            MethodNode("Core.MemberHost.ChangeReturn()", "Core.MemberHost", "ChangeReturn", returnType: "long"),
            MethodNode("Core.MemberHost.NarrowMethod()", "Core.MemberHost", "NarrowMethod", accessibility: AccessibilityKind.Internal),
            MethodNode("Core.MemberHost.ProtectedToInternal()", "Core.MemberHost", "ProtectedToInternal", accessibility: AccessibilityKind.Internal),
            MethodNode("Core.MemberHost.SameAlias()", "Core.MemberHost", "SameAlias", returnType: "int"),
            MethodNode("Core.MemberHost.GenericAlias()", "Core.MemberHost", "GenericAlias", returnType: "System.Threading.Tasks.Task<decimal>")
        ], [], new CodeGraphOptions { MethodsIncluded = true });

        var changes = PublicApiDiffAnalyzer.Diff(baseline, current);

        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.RemovedType && c.Symbol == "Core.RemovedService");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.AccessibilityNarrowed && c.Symbol == "Core.NarrowedService");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.KindChanged && c.Symbol == "Core.KindChangedService");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.BecameAbstract && c.Symbol == "Core.ModifierService");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.RemovedStatic && c.Symbol == "Core.StaticService");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.RemovedMember && c.Symbol == "Core.MemberHost.Gone()");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.SignatureChanged && c.Symbol == "Core.MemberHost.RenameParam(int)");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.SignatureChanged && c.Symbol == "Core.MemberHost.ChangeReturn()");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.AccessibilityNarrowed && c.Symbol == "Core.MemberHost.NarrowMethod()");
        Assert.Contains(changes, c => c.Kind == ApiBreakingChangeKind.AccessibilityNarrowed && c.Symbol == "Core.MemberHost.ProtectedToInternal()");

        // Alias normalization (System.Int32 == int, nested System.Decimal == decimal), internal/test exclusions, and no redundant member removals for removed types.
        Assert.DoesNotContain(changes, c => c.Symbol == "Core.MemberHost.SameAlias()");
        Assert.DoesNotContain(changes, c => c.Symbol == "Core.MemberHost.GenericAlias()");
        Assert.DoesNotContain(changes, c => c.Symbol == "Core.MemberHost.Hidden()");
        Assert.DoesNotContain(changes, c => c.Symbol == "Core.InternalOnly");
        Assert.DoesNotContain(changes, c => c.Symbol == "Tests.Ignored");
    }

    [Fact]
    public void SnapshotDiffer_SkipsMemberDiffAndAddsNote_WhenMethodsIncludedDiffers()
    {
        var baseGraph = new CodeGraph("/repo",
        [
            TypeNode("Core.Api"),
            MethodNode("Core.Api.Run()", "Core.Api", "Run")
        ], [], new CodeGraphOptions { MethodsIncluded = true });
        var currGraph = new CodeGraph("/repo",
        [
            TypeNode("Core.Api")
        ], [], new CodeGraphOptions { MethodsIncluded = false });

        var analyzer = new ArchitectureAnalyzerService();
        var diff = analyzer.DiffSnapshots(
            new ArchitectureSnapshot("s1", "/repo", DateTimeOffset.UtcNow, baseGraph),
            new ArchitectureSnapshot("s2", "/repo", DateTimeOffset.UtcNow, currGraph),
            includeDeadCodeDelta: false);

        Assert.NotNull(diff.BreakingChanges);
        Assert.Empty(diff.BreakingChanges!);
        Assert.Contains("Member-level public API breaking-change diff was skipped", diff.Note);
    }

    [Fact]
    public void McpFormatDiff_IncludesBreakingChangesAndSupportsSummaryOnly()
    {
        var diff = new SnapshotDiffResult
        {
            BaselineSnapshotId = "b",
            CurrentSnapshotId = "c",
            AddedCycles = [],
            ResolvedCycles = [],
            NewViolations = [],
            ResolvedViolations = [],
            BreakingChanges =
            [
                new PublicApiBreakingChange(
                    ApiBreakingChangeKind.RemovedType,
                    NodeKind.Type,
                    "Core.Gone",
                    "Public type 'Core.Gone' was removed.",
                    PreviousAccessibility: AccessibilityKind.Public,
                    ProjectName: "Core")
            ]
        };

        var fullJson = JsonSerializer.Serialize(McpRulesAndDiffFormatter.FormatDiff(
            "defaults", "session", false, [], diff, summaryOnly: false));
        using (var doc = JsonDocument.Parse(fullJson))
        {
            var inner = doc.RootElement.GetProperty("diff");
            Assert.Equal(1, inner.GetProperty("totalBreakingChanges").GetInt32());
            Assert.Equal(1, inner.GetProperty("breakingChanges").GetArrayLength());
        }

        var summaryJson = JsonSerializer.Serialize(McpRulesAndDiffFormatter.FormatDiff(
            "defaults", "session", false, [], diff, summaryOnly: true));
        using (var doc = JsonDocument.Parse(summaryJson))
        {
            var inner = doc.RootElement.GetProperty("diff");
            Assert.Equal(1, inner.GetProperty("totalBreakingChanges").GetInt32());
            Assert.Equal(JsonValueKind.Null, inner.GetProperty("breakingChanges").ValueKind);
        }
    }

    [Fact]
    public async Task Cli_SupportsVerboseTimingOnStderr_AndRejectsFailOnBreakingOutsideDiff()
    {
        var cliDll = ResolveCliDll();
        var modelDll = typeof(CodeGraph).Assembly.Location;

        var (okCode, okOut, okErr) = await RunCliAsync(cliDll, $"overview \"{modelDll}\" --backend il --json --verbose --no-cache");
        Assert.Equal(0, okCode);
        using (var doc = JsonDocument.Parse(okOut))
        {
            Assert.True(doc.RootElement.GetProperty("typeCount").GetInt32() > 0);
        }
        Assert.Contains("[timing] backend=IL", okErr);
        Assert.Contains("wallTotal=", okErr);

        var (badCode, _, badErr) = await RunCliAsync(cliDll, $"overview \"{modelDll}\" --fail-on-breaking");
        Assert.Equal(2, badCode);
        Assert.Contains("fail-on-breaking", badErr);
    }

    private static string ResolveCliDll()
    {
        var baseDir = AppContext.BaseDirectory;
        var config = baseDir.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        var repoRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
        var candidate = Path.Combine(repoRoot, "src", "ArchLens.Cli", "bin", config, "net11.0", "ArchLens.Cli.dll");
        if (File.Exists(candidate)) return candidate;
        var alt = Path.Combine(repoRoot, "src", "ArchLens.Cli", "bin", config == "Release" ? "Debug" : "Release", "net11.0", "ArchLens.Cli.dll");
        return File.Exists(alt) ? alt : throw new FileNotFoundException($"ArchLens.Cli.dll not found under '{repoRoot}'.");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(string cliDll, string args)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{cliDll}\" {args}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return (proc.ExitCode, await outTask, await errTask);
    }

    [Fact]
    public async Task WorkspaceSessionManager_AndMetadataExtractor_RecordTimingAndReturnType()
    {
        var tempDir = Directory.CreateTempSubdirectory("archlens-timing-");
        try
        {
            var fake = new FakeExtractor(tempDir.FullName);
            using var sessions = new WorkspaceSessionManager([fake]);

            var cold = await sessions.GetOrLoadAsync(tempDir.FullName);
            var lastCold = SessionTimingRecorder.GetLast(sessions);
            Assert.NotNull(lastCold);
            Assert.Equal("cold", lastCold!.CacheStatus);
            Assert.True(ExtractionTimingStore.TryGet(cold.Graph, out var coldTiming));
            Assert.Equal("cold", coldTiming!.CacheStatus);

            var warm = await sessions.GetOrLoadAsync(tempDir.FullName);
            Assert.Equal("memory-hit", SessionTimingRecorder.GetLast(sessions)!.CacheStatus);
            Assert.True(ExtractionTimingStore.TryGet(warm.Graph, out var warmTiming));
            Assert.Equal("memory-hit", warmTiming!.CacheStatus);

            var ilExtractor = new MetadataCodeGraphExtractor();
            var modelDll = typeof(CodeGraph).Assembly.Location;
            var ilSnapshot = await ilExtractor.ExtractAsync(modelDll, new ExtractionOptions(IncludeMethods: true));
            Assert.True(ExtractionTimingStore.TryGet(ilSnapshot.Graph, out var ilTiming));
            Assert.Equal("IL", ilTiming!.Backend);
            Assert.NotNull(ilTiming.TargetResolveMs);
            Assert.NotNull(ilTiming.WorkspaceLoadMs);
            Assert.NotNull(ilTiming.ExtractionMs);
            Assert.NotNull(ilTiming.FinalizeMs);
            Assert.Contains(
                ilSnapshot.Graph.GetNodes(NodeKind.Method),
                m => !string.IsNullOrWhiteSpace(m.GetMetadataValue(MetadataKeys.ReturnType)));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    private sealed class FakeExtractor(string rootDir) : ICodeGraphExtractor
    {
        public string Name => "Fake";
        public bool CanHandle(string targetPath) => true;

        public Task<ArchitectureSnapshot> ExtractAsync(
            string targetPath,
            ExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var graph = new CodeGraph(rootDir, [], []);
            ExtractionTimingStore.Attach(graph, new ExtractionTimingBreakdown
            {
                Backend = Name,
                CacheStatus = "cold",
                TotalMs = 12.5,
                ExtractionMs = 10.0
            });
            return Task.FromResult(new ArchitectureSnapshot("snap-1", targetPath, DateTimeOffset.UtcNow, graph));
        }
    }
}

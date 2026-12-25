using System.Reflection;
using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using ArchLens.Query;
using ArchLens.Rules.Yaml;
using ArchLens.Runtime;
using Microsoft.Data.Sqlite;
using ModelTypeKind = ArchLens.Model.TypeKind;

namespace ArchLens.Tests;

public sealed class CacheEvictionAndExternalDepsTests
{
    [Fact]
    public void FileChangeTracker_ReusesCachedHashesWhenStampsAreUnchanged()
    {
        var tempDir = CreateTempDir();
        try
        {
            var file = Path.Combine(tempDir, "Sample.cs");
            File.WriteAllText(file, "namespace Sample; public class AAA { }");
            using var tracker = new FileChangeTracker([tempDir], enableWatchers: false);
            var initialHashes = tracker.ContentHashComputations;
            Assert.True(initialHashes >= 1);

            var (unchanged, full1) = tracker.ConsumeChangedFiles();
            Assert.Empty(unchanged);
            Assert.False(full1);
            Assert.Equal(initialHashes, tracker.ContentHashComputations);

            // Same length + same mtime => cached hash reused (no file reopen / SHA-256).
            var originalMtime = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "namespace Sample; public class BBB { }");
            File.SetLastWriteTimeUtc(file, originalMtime);
            var (sameStamp, _) = tracker.ConsumeChangedFiles();
            Assert.Empty(sameStamp);
            Assert.Equal(initialHashes, tracker.ContentHashComputations);

            // MarkDirty forces re-hashing even when mtime/length stayed identical.
            tracker.MarkDirty([file]);
            var (dirty, _) = tracker.ConsumeChangedFiles();
            Assert.Contains(Path.GetFullPath(file), dirty);
            Assert.Equal(initialHashes + 1, tracker.ContentHashComputations);

            // Changed length/mtime triggers exactly one new hash.
            File.WriteAllText(file, "namespace Sample; public class CompletelyDifferentTypeName { }");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
            var (modified, _) = tracker.ConsumeChangedFiles();
            Assert.Contains(Path.GetFullPath(file), modified);
            Assert.Equal(initialHashes + 2, tracker.ContentHashComputations);

            // New files are detected and hashed; deleted files are reported without hashing.
            var added = Path.Combine(tempDir, "Added.cs");
            File.WriteAllText(added, "namespace Sample; public class Added { }");
            var (withNew, _) = tracker.ConsumeChangedFiles();
            Assert.Contains(Path.GetFullPath(added), withNew);
            Assert.Equal(initialHashes + 3, tracker.ContentHashComputations);

            File.Delete(added);
            var (withDeleted, _) = tracker.ConsumeChangedFiles();
            Assert.Contains(Path.GetFullPath(added), withDeleted);
            Assert.Equal(initialHashes + 3, tracker.ContentHashComputations);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task WorkspaceSessionManager_EvictsLeastRecentlyUsedSessionsAndIdleEntries()
    {
        var tempDir = CreateTempDir();
        try
        {
            var targets = new[]
            {
                Directory.CreateDirectory(Path.Combine(tempDir, "a")).FullName,
                Directory.CreateDirectory(Path.Combine(tempDir, "b")).FullName,
                Directory.CreateDirectory(Path.Combine(tempDir, "c")).FullName
            };
            var extractor = new CountingStubExtractor();
            var clock = new ManualTimeProvider();
            using var sessions = new WorkspaceSessionManager(
                [extractor],
                maxCachedSessions: 2,
                sessionIdleTimeout: TimeSpan.FromMinutes(10),
                timeProvider: clock);

            await sessions.GetOrLoadAsync(targets[0]);
            await sessions.GetOrLoadAsync(targets[1]);
            Assert.Equal(2, extractor.Calls);
            Assert.Equal(2, sessions.CachedSessionCount);

            // Touch target 0 so target 1 becomes the LRU entry, then load target 2.
            await sessions.GetOrLoadAsync(targets[0]);
            Assert.Equal(2, extractor.Calls); // cache hit
            await sessions.GetOrLoadAsync(targets[2]);
            Assert.Equal(3, extractor.Calls);
            Assert.Equal(2, sessions.CachedSessionCount);

            // Target 0 survived (recently used); target 1 was evicted and reloads.
            await sessions.GetOrLoadAsync(targets[0]);
            Assert.Equal(3, extractor.Calls);
            await sessions.GetOrLoadAsync(targets[1]);
            Assert.Equal(4, extractor.Calls);

            // Idle entries expire after the configured timeout.
            clock.Advance(TimeSpan.FromMinutes(11));
            await sessions.GetOrLoadAsync(targets[1]);
            Assert.Equal(5, extractor.Calls);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task WorkspaceSessionManager_RetainsSessionBaselineAfterEntryEviction()
    {
        var tempDir = CreateTempDir();
        try
        {
            var targets = new[]
            {
                Directory.CreateDirectory(Path.Combine(tempDir, "a")).FullName,
                Directory.CreateDirectory(Path.Combine(tempDir, "b")).FullName,
                Directory.CreateDirectory(Path.Combine(tempDir, "c")).FullName
            };
            var extractor = new CountingStubExtractor();
            var clock = new ManualTimeProvider();
            using var sessions = new WorkspaceSessionManager(
                [extractor],
                maxCachedSessions: 2,
                sessionIdleTimeout: TimeSpan.FromMinutes(10),
                timeProvider: clock);

            var firstA = await sessions.GetOrLoadAsync(targets[0]);
            await sessions.GetOrLoadAsync(targets[1]);
            await sessions.GetOrLoadAsync(targets[0]); // touch a; b becomes LRU
            await sessions.GetOrLoadAsync(targets[2]); // evicts b
            await sessions.GetOrLoadAsync(targets[1]); // touch b; a becomes LRU
            await sessions.GetOrLoadAsync(targets[2]); // evicts a

            Assert.True(sessions.CachedSessionCount <= 2);
            var baselineA = sessions.GetBaseline(targets[0]);
            Assert.NotNull(baselineA);
            Assert.Equal(firstA.SnapshotId, baselineA.SnapshotId);

            // Repopulating a must hit the extractor because a was actually evicted above.
            var callsBeforeReloadA = extractor.Calls;
            await sessions.GetOrLoadAsync(targets[0]);
            Assert.Equal(callsBeforeReloadA + 1, extractor.Calls);

            // Explicit baselines are preserved when that target is actually evicted afterward.
            var explicitSnapshot = BuildSnapshot("explicit-a", DateTimeOffset.UtcNow);
            sessions.SetBaseline(targets[0], explicitSnapshot);
            await sessions.GetOrLoadAsync(targets[2]); // touch c so a becomes LRU

            var callsBeforeReloadB = extractor.Calls;
            await sessions.GetOrLoadAsync(targets[1]); // evicts a, reloads previously evicted b
            Assert.Equal(callsBeforeReloadB + 1, extractor.Calls);
            Assert.Equal(2, sessions.CachedSessionCount);
            Assert.Same(explicitSnapshot, sessions.GetBaseline(targets[0]));
            Assert.True(sessions.HasExplicitBaseline(targets[0]));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void FileChangeTracker_ExpandScopePreservesPreExpandSnapshotAndDirtyHints()
    {
        var tempDir = CreateTempDir();
        try
        {
            var rootA = Directory.CreateDirectory(Path.Combine(tempDir, "a")).FullName;
            var rootB = Directory.CreateDirectory(Path.Combine(tempDir, "b")).FullName;
            var fileA = Path.Combine(rootA, "A.cs");
            var fileB = Path.Combine(rootB, "B.cs");
            File.WriteAllText(fileA, "namespace A; public class First { }");
            File.WriteAllText(fileB, "namespace B; public class Second { }");

            using var tracker = new FileChangeTracker([rootA], enableWatchers: false);
            var (clean, _) = tracker.ConsumeChangedFiles();
            Assert.Empty(clean);

            // Simulate edits/new files appearing during extraction in both old and newly discovered scope.
            var originalMtime = File.GetLastWriteTimeUtc(fileA);
            File.WriteAllText(fileA, "namespace A; public class FirsX { }"); // same length as original
            File.SetLastWriteTimeUtc(fileA, originalMtime);
            var newFileInOldScope = Path.Combine(rootA, "New.cs");
            File.WriteAllText(newFileInOldScope, "namespace A; public class AddedDuringExtraction { }");
            tracker.MarkDirty([fileA]);

            // Pass only the new root: the old root must still be unioned into the expanded scope.
            using var expanded = tracker.ExpandScope([rootB], null, watchBinaries: false);
            Assert.Contains(Path.GetFullPath(rootA), expanded.RootDirectories);
            Assert.Contains(Path.GetFullPath(rootB), expanded.RootDirectories);
            Assert.True(expanded.HasUnbaselinedPaths);
            var (changed, full) = expanded.ConsumeChangedFiles();
            Assert.False(full);
            Assert.Contains(Path.GetFullPath(fileA), changed);
            Assert.Contains(Path.GetFullPath(newFileInOldScope), changed);
            Assert.Contains(Path.GetFullPath(fileB), changed);
            Assert.False(expanded.HasUnbaselinedPaths);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RoslynIncremental_DoesNotInjectFilesExcludedFromCompilation()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Explicit.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <EnableDefaultItems>false</EnableDefaultItems>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Included.cs" />
                    <Compile Remove="Excluded.cs" />
                  </ItemGroup>
                </Project>
                """);
            WriteFile(tempDir, "Included.cs", "namespace Explicit; public sealed class Included { }");
            var excludedPath = Path.Combine(tempDir, "Excluded.cs");

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: true);
            var snapshot = await extractor.ExtractAsync(Path.Combine(tempDir, "Explicit.csproj"));
            Assert.Contains(snapshot.Graph.Nodes, n => n.FullName == "Explicit.Included");

            File.WriteAllText(excludedPath, "namespace Explicit; public sealed class Excluded { }");
            var updated = await extractor.ExtractIncrementalAsync(
                Path.Combine(tempDir, "Explicit.csproj"),
                snapshot,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { excludedPath });

            Assert.DoesNotContain(updated.Graph.Nodes, n => n.FullName == "Explicit.Excluded");
            Assert.Contains(updated.Graph.Nodes, n => n.FullName == "Explicit.Included");
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void SqliteGraphCache_SchemaVersionIsIndependentOfAssemblyVersion_AndPrunesStaleAndOverflowRows()
    {
        var tempDir = CreateTempDir();
        try
        {
            var baseField = typeof(SqliteGraphCache).GetField("BaseSchemaVersion", BindingFlags.NonPublic | BindingFlags.Static);
            var currentField = typeof(SqliteGraphCache).GetField("CurrentSchemaVersion", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(baseField);
            Assert.NotNull(currentField);
            Assert.Equal(38, (int)baseField!.GetRawConstantValue()!);
            Assert.Equal(38, (int)currentField!.GetValue(null)!);

            var dbPath = Path.Combine(tempDir, "cache.db");
            var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using (var cache = new SqliteGraphCache(dbPath, maxSnapshotRows: 2))
            {
                Assert.True(cache.IsAvailable);
                cache.Set("k1", "fp1", BuildSnapshot("s1", start));
                cache.Set("k2", "fp2", BuildSnapshot("s2", start.AddMinutes(1).ToOffset(TimeSpan.FromHours(3))));
                cache.Set("k3", "fp3", BuildSnapshot("s3", start.AddMinutes(2)));
            }

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var count = conn.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM snapshot_cache;";
                Assert.Equal(2L, (long)count.ExecuteScalar()!);

                using var keys = conn.CreateCommand();
                keys.CommandText = "SELECT cache_key FROM snapshot_cache ORDER BY cache_key;";
                var retained = new List<string>();
                using var reader = keys.ExecuteReader();
                while (reader.Read()) retained.Add(reader.GetString(0));
                Assert.Equal(["k2", "k3"], retained);

                using var utc = conn.CreateCommand();
                utc.CommandText = "SELECT captured_at FROM snapshot_cache;";
                var capturedValues = new List<string>();
                using (var utcReader = utc.ExecuteReader())
                {
                    while (utcReader.Read()) capturedValues.Add(utcReader.GetString(0));
                }
                Assert.Equal(2, capturedValues.Count);
                Assert.All(capturedValues, v => Assert.EndsWith("+00:00", v, StringComparison.Ordinal));

                using var stale = conn.CreateCommand();
                stale.CommandText = "UPDATE snapshot_cache SET schema_version = 1;";
                stale.ExecuteNonQuery();

                using var staleBaseline = conn.CreateCommand();
                staleBaseline.CommandText = "INSERT INTO baselines (baseline_key, schema_version, saved_at_utc, git_head, payload_json) VALUES ('old', 1, '2020-01-01T00:00:00Z', NULL, '{}');";
                staleBaseline.ExecuteNonQuery();
            }

            using (var reopened = new SqliteGraphCache(dbPath))
            {
                Assert.True(reopened.IsAvailable);
            }

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var count = conn.CreateCommand();
                count.CommandText = "SELECT COUNT(*) FROM snapshot_cache;";
                Assert.Equal(0L, (long)count.ExecuteScalar()!);

                using var baselineCount = conn.CreateCommand();
                baselineCount.CommandText = "SELECT COUNT(*) FROM baselines;";
                Assert.Equal(0L, (long)baselineCount.ExecuteScalar()!);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void BaselineStore_WithExternalDependencies_CanBeSavedLoadedAndOverwritten()
    {
        var tempDir = CreateTempDir();
        try
        {
            var graph = new CodeGraph(tempDir, [new CodeNode("App.Domain.Order", "Order", "App.Domain.Order", NodeKind.Type, "App.Domain") { Namespace = "App.Domain", TypeKind = ModelTypeKind.Class }], [], new CodeGraphOptions
            {
                Projects = [new ProjectInfo("App.Domain", "App.Domain.csproj", "net10.0", [], [], 1, 1)],
                ExternalDependencies = [new ExternalDependency("App.Domain.Order", "System.Net.Http.HttpClient", DependencyKind.FieldOrProperty, new SourceLocation("Order.cs", 4, 1))]
            });
            var snapshot = new ArchitectureSnapshot("snap-ext", Path.Combine(tempDir, "App.Domain.csproj"), DateTimeOffset.UtcNow, graph);
            var baselinePath = Path.Combine(tempDir, ".archlens-baseline.json");

            BaselineStore.Save(baselinePath, snapshot);
            var loaded = BaselineStore.Load(baselinePath);
            var external = Assert.Single(loaded.Graph.ExternalDependencies);
            Assert.Equal("System.Net.Http.HttpClient", external.TargetFullName);
            Assert.Equal(DependencyKind.FieldOrProperty, external.Kind);
            Assert.NotNull(external.Location);
            Assert.Equal(4, external.Location!.Line);

            // Overwriting a baseline that contains externalDependencies must remain allowed.
            BaselineStore.Save(baselinePath, snapshot);
            Assert.True(File.Exists(baselinePath));

            // Unknown external source node IDs must be rejected on load.
            var rawJson = File.ReadAllText(baselinePath);
            var badBaselinePath = Path.Combine(tempDir, "bad-baseline.json");
            File.WriteAllText(
                badBaselinePath,
                rawJson.Replace("\"fromNodeId\":\"App.Domain.Order\"", "\"fromNodeId\":\"Missing.Source\"", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(badBaselinePath));

            // Missing external dependency 'kind' must be rejected rather than defaulting to ProjectReference (0).
            var missingKindPath = Path.Combine(tempDir, "missing-kind-baseline.json");
            File.WriteAllText(
                missingKindPath,
                rawJson.Replace(",\"kind\":\"fieldOrProperty\"", string.Empty, StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => BaselineStore.Load(missingKindPath));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void GraphSqlQueryEngine_CachesProjectionPerGraphAndMetricFingerprint()
    {
        var graph = new CodeGraph(
            "/repo",
            [
                new CodeNode("project:P", "P", "P", NodeKind.Project, "P"),
                new CodeNode("P.Order", "Order", "P.Order", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }
            ],
            []);
        var calculator = new CountingMetricCalculator("score");
        var calculators = new ICustomMetricCalculator[] { calculator };

        using var engine = new GraphSqlQueryEngine();
        var first = engine.Execute(graph, "SELECT COUNT(*) AS c FROM nodes", extraMetricCalculators: calculators);
        Assert.Equal(2L, Convert.ToInt64(first.Rows[0]["c"]));
        var callsAfterFirst = calculator.Calls;
        Assert.True(callsAfterFirst > 0);
        Assert.Equal(1, engine.CachedProjectionCount);

        var second = engine.Execute(graph, "SELECT COUNT(*) AS c FROM nodes", extraMetricCalculators: calculators);
        Assert.Equal(2L, Convert.ToInt64(second.Rows[0]["c"]));
        Assert.Equal(callsAfterFirst, calculator.Calls);
        Assert.Equal(1, engine.CachedProjectionCount);

        var graph2 = new CodeGraph("/repo", [new CodeNode("P.Invoice", "Invoice", "P.Invoice", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }], []);
        var g2Res = engine.Execute(graph2, "SELECT COUNT(*) AS c FROM nodes", extraMetricCalculators: calculators);
        Assert.Equal(1L, Convert.ToInt64(g2Res.Rows[0]["c"]));
        Assert.Equal(2, engine.CachedProjectionCount);

        var graph3 = new CodeGraph("/repo", [new CodeNode("P.Receipt", "Receipt", "P.Receipt", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }], []);
        var g3Res = engine.Execute(graph3, "SELECT COUNT(*) AS c FROM nodes", extraMetricCalculators: calculators);
        Assert.Equal(1L, Convert.ToInt64(g3Res.Rows[0]["c"]));
        Assert.Equal(2, engine.CachedProjectionCount);

        // Differently configured calculators of the same type must not collide on the cache key.
        var calcA = new ValueMetricCalculator("score", 10.0);
        var calcB = new ValueMetricCalculator("score", 99.0);
        var calcResA = engine.Execute(graph3, "SELECT value FROM custom_metrics", extraMetricCalculators: [calcA]);
        var calcResB = engine.Execute(graph3, "SELECT value FROM custom_metrics", extraMetricCalculators: [calcB]);
        Assert.Equal(10.0, Convert.ToDouble(calcResA.Rows[0]["value"]));
        Assert.Equal(99.0, Convert.ToDouble(calcResB.Rows[0]["value"]));

        // A fresh instance with identical configuration (as after plugin reload) hits the cached projection.
        var freshCalcA = new ValueMetricCalculator("score", 10.0);
        var freshResA = engine.Execute(graph3, "SELECT value FROM custom_metrics", extraMetricCalculators: [freshCalcA]);
        Assert.Equal(10.0, Convert.ToDouble(freshResA.Rows[0]["value"]));

        // Empty/schema-only graphs bypass the projection cache and cannot evict warmed entries.
        var cachedBefore = engine.CachedProjectionCount;
        engine.Execute(new CodeGraph(string.Empty, [], []), "SELECT table_name FROM schema_info LIMIT 1");
        Assert.Equal(cachedBefore, engine.CachedProjectionCount);

        engine.Dispose();
        Assert.Equal(0, engine.CachedProjectionCount);
        Assert.Throws<ObjectDisposedException>(() => engine.Execute(graph, "SELECT COUNT(*) FROM nodes"));
    }

    [Fact]
    public void GraphSqlQueryEngine_LruEvictionAndEmptyGraphBypassAreObservable()
    {
        CodeGraph MakeGraph(string typeName) => new(
            "/repo",
            [new CodeNode($"project:{typeName}", typeName, typeName, NodeKind.Project, typeName)],
            []);

        var graph1 = MakeGraph("G1");
        var graph2 = MakeGraph("G2");
        var graph3 = MakeGraph("G3");
        var calculator = new CountingMetricCalculator("score");
        var calculators = new ICustomMetricCalculator[] { calculator };

        using (var engine = new GraphSqlQueryEngine(maxCachedProjections: 2))
        {
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            var callsAfterG1 = calculator.Calls;
            Assert.True(callsAfterG1 > 0);

            engine.Execute(graph2, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            var callsAfterG2 = calculator.Calls;
            Assert.True(callsAfterG2 > callsAfterG1);

            // Touch graph1 so graph2 becomes the LRU victim.
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            Assert.Equal(callsAfterG2, calculator.Calls);

            // Empty/schema-only graphs must bypass caching and must not evict warmed entries.
            engine.Execute(new CodeGraph(string.Empty, [], []), "SELECT table_name FROM schema_info LIMIT 1");
            engine.Execute(new CodeGraph(string.Empty, [], []), "SELECT table_name FROM schema_info LIMIT 1");
            Assert.Equal(callsAfterG2, calculator.Calls);
            Assert.Equal(2, engine.CachedProjectionCount);
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            Assert.Equal(callsAfterG2, calculator.Calls);

            // Reused projections still enforce read-only SQL validation and authorizer layers.
            Assert.ThrowsAny<Exception>(() => engine.Execute(graph1, "DELETE FROM nodes;", extraMetricCalculators: calculators));
            Assert.ThrowsAny<Exception>(() => engine.Execute(graph1, "SELECT * FROM pragma_table_info('nodes');", extraMetricCalculators: calculators));

            engine.Execute(graph3, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            var callsAfterG3 = calculator.Calls;
            Assert.True(callsAfterG3 > callsAfterG2);
            Assert.Equal(2, engine.CachedProjectionCount);

            // graph1 survived; graph2 was evicted and must rebuild.
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            Assert.Equal(callsAfterG3, calculator.Calls);
            engine.Execute(graph2, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            Assert.True(calculator.Calls > callsAfterG3);
        }

        // A fresh calculator instance with the same initial config keeps hitting the cache.
        using (var engine = new GraphSqlQueryEngine(maxCachedProjections: 2))
        {
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: [new CountingMetricCalculator("score")]);
            var fresh = new CountingMetricCalculator("score");
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: [fresh]);
            Assert.Equal(0, fresh.Calls);
        }

        // Capacity zero disables caching entirely.
        using (var engine = new GraphSqlQueryEngine(maxCachedProjections: 0))
        {
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            var afterFirst = calculator.Calls;
            engine.Execute(graph1, "SELECT COUNT(*) FROM nodes", extraMetricCalculators: calculators);
            Assert.True(calculator.Calls > afterFirst);
            Assert.Equal(0, engine.CachedProjectionCount);
        }
    }

    [Fact]
    public void AnalyzerReprojection_PreservesExternalDependencies()
    {
        var graph = new CodeGraph("/repo", [new CodeNode("P.T", "T", "P.T", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }], [], new CodeGraphOptions
        {
            ExternalDependencies = [
                new ExternalDependency("P.T", "System.Net.Http.HttpClient", DependencyKind.FieldOrProperty, new SourceLocation("T.cs", 3, 1))
            ]
        });
        RoslynAnalyzerRunner.AttachRawBundle(graph, new CachedRawAnalyzerBundle([], 0, ["Design"]));
        var snapshot = new ArchitectureSnapshot("snap", "/repo/P.csproj", DateTimeOffset.UtcNow, graph);
        var options = new ExtractionOptions { IncludeAnalyzerDiagnostics = true, AnalyzerCategories = ["Design"] };

        Assert.True(RoslynAnalyzerRunner.TryReprojectFromCachedBundle(snapshot, options, out var projected));
        var external = Assert.Single(projected.Graph.ExternalDependencies);
        Assert.Equal("System.Net.Http.HttpClient", external.TargetFullName);

        var rule = new ForbidDependencyRule(
            "EXT-REPROJECT", "No HttpClient", "test", RuleSeverity.Error,
            "P.*", ["System.Net.Http.*"]);
        Assert.NotEmpty(rule.Evaluate(projected.Graph, new Dictionary<string, NodeMetrics>()));
    }

    [Fact]
    public void SqliteGraphCache_RoundTripsExternalDependenciesAndRefreshesAccessedEntries()
    {
        var tempDir = CreateTempDir();
        try
        {
            var dbPath = Path.Combine(tempDir, "cache.db");
            var captured = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var snapshot = new ArchitectureSnapshot(
                "snap-ext-cache",
                "/repo/P.csproj",
                captured,
                new CodeGraph("/repo", [new CodeNode("P.T", "T", "P.T", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }], [], new CodeGraphOptions
                {
                    ExternalDependencies = [
                        new ExternalDependency("P.T", "System.Net.Http.HttpClient", DependencyKind.FieldOrProperty, new SourceLocation("T.cs", 7, 2))
                    ]
                }));

            var clock = new ManualTimeProvider();
            using (var cache = new SqliteGraphCache(dbPath, maxSnapshotRows: 2, timeProvider: clock))
            {
                cache.Set("k1", "fp1", BuildSnapshot("s1", captured));
                clock.Advance(TimeSpan.FromMinutes(1));
                cache.Set("k2", "fp2", BuildSnapshot("s2", captured.AddMinutes(1)));
                clock.Advance(TimeSpan.FromMinutes(1));
                // Touch k1 so it is more recently accessed than k2 even though k2 was captured later.
                Assert.True(cache.TryGet("k1", "fp1", out _));
                clock.Advance(TimeSpan.FromMinutes(1));
                cache.SetWithWatchedRoots("k3", "fp3", snapshot, ["/repo"], []);
                Assert.True(cache.TryGet("k3", "fp3", out var loaded));
                var external = Assert.Single(loaded!.Graph.ExternalDependencies);
                Assert.Equal("System.Net.Http.HttpClient", external.TargetFullName);
                Assert.Equal(DependencyKind.FieldOrProperty, external.Kind);
                Assert.Equal("T.cs", external.Location!.FilePath);
            }

            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var keys = conn.CreateCommand();
                keys.CommandText = "SELECT cache_key FROM snapshot_cache ORDER BY cache_key;";
                var retained = new List<string>();
                using var reader = keys.ExecuteReader();
                while (reader.Read()) retained.Add(reader.GetString(0));
                // k1 was touched most recently before k3 was written; k2 is the LRU victim.
                Assert.Equal(["k1", "k3"], retained);
            }
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void ForbidDependencyRule_FlagsExternalPackageAndBclNamespaceDependencies()
    {
        var graph = new CodeGraph("/repo", [
                new CodeNode("App.Domain.Order", "Order", "App.Domain.Order", NodeKind.Type, "App.Domain") { Namespace = "App.Domain", TypeKind = ModelTypeKind.Class },
                new CodeNode("App.Web.Api", "Api", "App.Web.Api", NodeKind.Type, "App.Web") { Namespace = "App.Web", TypeKind = ModelTypeKind.Class }
            ], [], new CodeGraphOptions
        {
            ExternalDependencies = [
                new ExternalDependency("App.Domain.Order", "System.Net.Http.HttpClient", DependencyKind.FieldOrProperty, new SourceLocation("Order.cs", 4, 1)),
                new ExternalDependency("App.Domain.Order", "Microsoft.EntityFrameworkCore.DbContext", DependencyKind.Inherits, new SourceLocation("Order.cs", 2, 1)),
                new ExternalDependency("App.Web.Api", "System.Net.Http.HttpClient", DependencyKind.TypeReference)
            ]
        });

        var yamlPath = Path.Combine(Path.GetTempPath(), $"archlens-ext-{Guid.NewGuid():N}.archlens.yaml");
        try
        {
            File.WriteAllText(yamlPath, """
                version: 1
                rules:
                  - id: EXT-001
                    name: Domain must not use EF Core or HttpClient
                    severity: error
                    type: forbid_dependency
                    from: "App.Domain.*"
                    to:
                      - "Microsoft.EntityFrameworkCore.*"
                      - "System.Net.Http.*"
                    to_projects:
                      - "App.Domain"
                """);
            var provider = new YamlRuleSetProvider();
            var rule = Assert.IsType<ForbidDependencyRule>(Assert.Single(provider.LoadRules(yamlPath)));
            var violations = rule.Evaluate(graph, new Dictionary<string, NodeMetrics>()).ToList();

            Assert.Equal(2, violations.Count);
            Assert.Contains(violations, v => v.Message.Contains("Microsoft.EntityFrameworkCore.DbContext", StringComparison.Ordinal));
            Assert.Contains(violations, v => v.Message.Contains("System.Net.Http.HttpClient", StringComparison.Ordinal));
            Assert.All(violations, v => Assert.Null(v.TargetNodeId));
            Assert.DoesNotContain(violations, v => v.NodeId == "App.Web.Api");
        }
        finally
        {
            try { File.Delete(yamlPath); } catch { }
        }
    }

    [Fact]
    public async Task RoslynExtractor_CapturesExternalNamespaceDependenciesEndToEnd()
    {
        var tempDir = CreateTempDir();
        try
        {
            WriteFile(tempDir, "Domain.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>
                """);
            WriteFile(tempDir, "Order.cs", """
                using System.Net.Http;
                namespace App.Domain;

                [System.Diagnostics.DebuggerTypeProxy(typeof(System.Net.Http.HttpClient))]
                public sealed class Order : IDisposable
                {
                    private readonly HttpClient _client = new();
                    public HttpResponseMessage? Last { get; set; }
                    public void Dispose() { }
                }

                public sealed class Repository<T> where T : System.IO.Stream
                {
                    public void Accept<U>(U value) where U : System.IO.Stream { }
                }
                """);

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: false);
            var snapshot = await extractor.ExtractAsync(Path.Combine(tempDir, "Domain.csproj"));
            Assert.Contains(snapshot.Graph.ExternalDependencies, d =>
                d.FromNodeId == "App.Domain.Order" &&
                d.TargetFullName.StartsWith("System.Net.Http.", StringComparison.Ordinal));
            Assert.Contains(snapshot.Graph.ExternalDependencies, d =>
                d.FromNodeId == "App.Domain.Order" &&
                d.TargetFullName == "System.IDisposable");
            Assert.Contains(snapshot.Graph.ExternalDependencies, d =>
                d.FromNodeId == "App.Domain.Repository<T>" &&
                d.TargetFullName == "System.IO.Stream");
            Assert.Contains(snapshot.Graph.ExternalDependencies, d =>
                d.FromNodeId == "App.Domain.Order" &&
                d.TargetFullName == "System.Net.Http.HttpClient" &&
                d.Kind == DependencyKind.TypeReference);

            var rule = new ForbidDependencyRule(
                "EXT-002", "No HttpClient in domain", "test", RuleSeverity.Error,
                "App.Domain.*", ["System.Net.Http.*"]);
            var violations = rule.Evaluate(snapshot.Graph, new Dictionary<string, NodeMetrics>()).ToList();
            Assert.NotEmpty(violations);
            Assert.Contains(violations, v => v.Message.Contains("System.Net.Http.HttpClient", StringComparison.Ordinal));
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task MetadataExtractor_RecordsExternalDependenciesWithoutProjectSources()
    {
        var assemblyPath = typeof(CacheEvictionAndExternalDepsTests).Assembly.Location;
        var snapshot = await new ArchLens.Extraction.Metadata.MetadataCodeGraphExtractor().ExtractAsync(assemblyPath);
        Assert.NotEmpty(snapshot.Graph.ExternalDependencies);
        Assert.All(snapshot.Graph.ExternalDependencies, d =>
            Assert.False(d.FromNodeId.StartsWith("project:", StringComparison.Ordinal)));
        Assert.Contains(snapshot.Graph.ExternalDependencies, d =>
            d.TargetFullName.Contains("System.", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.Graph.ExternalDependencies, d =>
            d.TargetFullName is "System.String" or "System.Object" or "System.Int32" or "System.Void" or "System.Decimal" or
                "System.Action" or "System.Func`1" or "System.Runtime.CompilerServices.AsyncTaskMethodBuilder");
        Assert.Contains(snapshot.Graph.ExternalDependencies, d =>
            d.TargetFullName == "System.IO.Stream");
    }

    [Fact]
    public async Task RoslynExtractor_EvictsWarmWorkspacesAboveConfiguredCapacity()
    {
        var tempDir = CreateTempDir();
        try
        {
            foreach (var name in new[] { "First", "Second" })
            {
                WriteFile(tempDir, $"{name}/{name}.csproj", """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net10.0</TargetFramework>
                        <ImplicitUsings>enable</ImplicitUsings>
                        <Nullable>enable</Nullable>
                      </PropertyGroup>
                    </Project>
                    """);
                WriteFile(tempDir, $"{name}/Type.cs", $"namespace {name}; public sealed class Sample {{ }}");
            }

            using var extractor = new RoslynCodeGraphExtractor(keepWorkspacesWarm: true, maxWarmSessions: 1);
            await extractor.ExtractAsync(Path.Combine(tempDir, "First", "First.csproj"));
            Assert.Equal(1, extractor.WarmSessionCount);
            await extractor.ExtractAsync(Path.Combine(tempDir, "Second", "Second.csproj"));
            Assert.Equal(1, extractor.WarmSessionCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public async Task RoslynExtractor_TouchKeepsWarmSessionAliveUntilIdleTimeout()
    {
        var tempDir = CreateTempDir();
        try
        {
            foreach (var name in new[] { "First", "Second" })
            {
                WriteFile(tempDir, $"{name}/{name}.csproj", """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net10.0</TargetFramework>
                        <ImplicitUsings>enable</ImplicitUsings>
                        <Nullable>enable</Nullable>
                      </PropertyGroup>
                    </Project>
                    """);
                WriteFile(tempDir, $"{name}/Type.cs", $"namespace {name}; public sealed class Sample {{ }}");
            }

            var clock = new ManualTimeProvider();
            var firstPath = Path.Combine(tempDir, "First", "First.csproj");
            var secondPath = Path.Combine(tempDir, "Second", "Second.csproj");
            using var extractor = new RoslynCodeGraphExtractor(
                keepWorkspacesWarm: true,
                maxWarmSessions: 4,
                warmSessionIdleTimeout: TimeSpan.FromMinutes(10),
                timeProvider: clock);

            await extractor.ExtractAsync(firstPath);
            Assert.Equal(1, extractor.WarmSessionCount);

            clock.Advance(TimeSpan.FromMinutes(6));
            extractor.TouchWarmSession(firstPath);
            clock.Advance(TimeSpan.FromMinutes(6)); // 12m after extraction, 6m after touch
            await extractor.ExtractAsync(secondPath);
            Assert.Equal(2, extractor.WarmSessionCount);

            clock.Advance(TimeSpan.FromMinutes(11)); // First is now idle past the timeout
            await extractor.ExtractAsync(secondPath);
            Assert.Equal(1, extractor.WarmSessionCount);
        }
        finally
        {
            TryDeleteDir(tempDir);
        }
    }

    [Fact]
    public void GraphSqlQueryEngine_DistinguishesNestedCalculatorConfigurationAndComparers()
    {
        var graph = new CodeGraph(
            "/repo",
            [new CodeNode("P.T", "T", "P.T", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }],
            []);

        using var engine = new GraphSqlQueryEngine(maxCachedProjections: 8);
        var nestedA = new NestedConfigCalculator(
            new NestedRuleConfig("A", 5),
            new NestedRuleConfig("B", 7));
        var nestedB = new NestedConfigCalculator(
            new NestedRuleConfig("A", 50),
            new NestedRuleConfig("B", 7));

        var nestedResultA = engine.Execute(graph, "SELECT value FROM custom_metrics", extraMetricCalculators: [nestedA]);
        var nestedResultB = engine.Execute(graph, "SELECT value FROM custom_metrics", extraMetricCalculators: [nestedB]);
        Assert.Equal(12.0, Convert.ToDouble(nestedResultA.Rows[0]["value"]));
        Assert.Equal(57.0, Convert.ToDouble(nestedResultB.Rows[0]["value"]));

        var ordinal = new DictionaryComparerCalculator(ignoreCase: false);
        var ignoreCase = new DictionaryComparerCalculator(ignoreCase: true);
        var ordinalResult = engine.Execute(graph, "SELECT value FROM custom_metrics", extraMetricCalculators: [ordinal]);
        var ignoreCaseResult = engine.Execute(graph, "SELECT value FROM custom_metrics", extraMetricCalculators: [ignoreCase]);
        Assert.Equal(0.0, Convert.ToDouble(ordinalResult.Rows[0]["value"]));
        Assert.Equal(9.0, Convert.ToDouble(ignoreCaseResult.Rows[0]["value"]));
    }

    private static void ConstrainedTestMethod<T>(T value) where T : System.IO.Stream => _ = value;

    private static ArchitectureSnapshot BuildSnapshot(string id, DateTimeOffset capturedAt)
    {
        var graph = new CodeGraph(
            "/repo",
            [new CodeNode("P.T", "T", "P.T", NodeKind.Type, "P") { Namespace = "P", TypeKind = ModelTypeKind.Class }],
            []);
        return new ArchitectureSnapshot(id, "/repo/P.csproj", capturedAt, graph);
    }

    private static string CreateTempDir() =>
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"archlens-backlog-{Guid.NewGuid():N}")).FullName;

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class CountingStubExtractor : ICodeGraphExtractor
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string Name => "Roslyn";
        public bool CanHandle(string targetPath) => true;

        public Task<ArchitectureSnapshot> ExtractAsync(
            string targetPath,
            ExtractionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            var graph = new CodeGraph(
                targetPath,
                [new CodeNode($"project:{call}", $"P{call}", $"P{call}", NodeKind.Project, $"P{call}")],
                []);
            return Task.FromResult(new ArchitectureSnapshot($"stub-{call}", targetPath, DateTimeOffset.UtcNow, graph));
        }
    }

    private sealed class CountingMetricCalculator(string name) : ICustomMetricCalculator
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public string MetricName => name;
        public string Description => "test metric";

        public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph)
        {
            Interlocked.Increment(ref _calls);
            return graph.Nodes.Where(n => n.Kind == NodeKind.Type).ToDictionary(n => n.Id, _ => 1.0, StringComparer.Ordinal);
        }
    }

    private sealed class ValueMetricCalculator(string name, double value) : ICustomMetricCalculator
    {
        public string MetricName => name;
        public string Description => "value metric";

        public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph) =>
            graph.Nodes.Where(n => n.Kind == NodeKind.Type).ToDictionary(n => n.Id, _ => value, StringComparer.Ordinal);
    }

    private sealed class NestedRuleConfig(string pattern, int limit)
    {
        public string Pattern { get; } = pattern;
        public int Limit { get; } = limit;
    }

    private sealed class NestedOptions(IReadOnlyList<NestedRuleConfig> rules)
    {
        public IReadOnlyList<NestedRuleConfig> Rules { get; } = rules;
    }

    private sealed class NestedConfigCalculator : ICustomMetricCalculator
    {
        private readonly NestedOptions _options;

        public NestedConfigCalculator(params NestedRuleConfig[] rules)
        {
            _options = new NestedOptions(rules);
        }

        public string MetricName => "nested";
        public string Description => "nested config metric";

        public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph) =>
            graph.Nodes.Where(n => n.Kind == NodeKind.Type)
                .ToDictionary(n => n.Id, _ => (double)_options.Rules.Sum(r => r.Limit), StringComparer.Ordinal);
    }

    private sealed class DictionaryComparerCalculator : ICustomMetricCalculator
    {
        private readonly Dictionary<string, int> _values;

        public DictionaryComparerCalculator(bool ignoreCase)
        {
            _values = new Dictionary<string, int>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            {
                ["key"] = 9
            };
        }

        public string MetricName => "dictionary-comparer";
        public string Description => "comparer metric";

        public IReadOnlyDictionary<string, double> Calculate(CodeGraph graph) =>
            graph.Nodes.Where(n => n.Kind == NodeKind.Type)
                .ToDictionary(
                    n => n.Id,
                    _ => (double)(_values.TryGetValue("KEY", out var value) ? value : 0),
                    StringComparer.Ordinal);
    }
}

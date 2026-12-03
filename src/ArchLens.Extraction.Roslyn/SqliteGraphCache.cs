using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchLens.Model;
using Microsoft.Data.Sqlite;

namespace ArchLens.Extraction.Roslyn;

/// <summary>
/// Persistent SQLite-backed cache of ArchitectureSnapshots using GZip-compressed JSON payloads.
/// Persists watched root directories alongside each entry so multi-root solutions (sibling ProjectReferences)
/// validate fingerprints accurately across MCP restarts.
/// </summary>
public sealed class SqliteGraphCache : IPersistentGraphCache, IDisposable
{
    private const int BaseSchemaVersion = 35;
    private static readonly int CurrentSchemaVersion = ComputeEffectiveSchemaVersion();

    private static int ComputeEffectiveSchemaVersion()
    {
        var v = typeof(SqliteGraphCache).Assembly.GetName().Version;
        if (v is null) return BaseSchemaVersion;
        return BaseSchemaVersion * 1_000_000 + (v.Major % 100) * 10_000 + (v.Minor % 100) * 100 + (v.Build % 100);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _connectionString;
    private readonly object _syncLock = new();
    private bool _available;
    private int _disposed;

    public SqliteGraphCache(string? databasePath = null)
    {
        DatabasePath = string.IsNullOrWhiteSpace(databasePath)
            ? GetDefaultDatabasePath()
            : Path.GetFullPath(databasePath);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 5
        }.ToString();

        _available = TryInitializeSchema();
    }

    public string DatabasePath { get; }
    public bool IsAvailable => _available && Volatile.Read(ref _disposed) == 0;

    public static string GetDefaultDatabasePath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }
        return Path.Combine(baseDir, "ArchLens", "graph-cache.db");
    }

    public bool TryGet(string cacheKey, string contentFingerprint, out ArchitectureSnapshot? snapshot)
    {
        snapshot = null;
        if (!IsAvailable || string.IsNullOrWhiteSpace(cacheKey) || string.IsNullOrWhiteSpace(contentFingerprint))
        {
            return false;
        }

        lock (_syncLock)
        {
            if (!IsAvailable) return false;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT payload FROM snapshot_cache
                    WHERE cache_key = $key AND schema_version = $ver AND fingerprint = $fp
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$key", cacheKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
                cmd.Parameters.AddWithValue("$fp", contentFingerprint);

                var raw = cmd.ExecuteScalar();
                return raw is byte[] compressed && TryDeserializeSnapshot(compressed, out snapshot);
            }
            catch
            {
                return false;
            }
        }
    }

    public bool TryGetWithWatchedRoots(
        string cacheKey,
        Func<IReadOnlyList<string>, IReadOnlyList<string>, string> fingerprintEvaluator,
        out ArchitectureSnapshot? snapshot,
        out IReadOnlyList<string> watchedRoots,
        out IReadOnlyList<string> extraFiles)
    {
        snapshot = null;
        watchedRoots = [];
        extraFiles = [];

        if (!IsAvailable || string.IsNullOrWhiteSpace(cacheKey))
        {
            return false;
        }

        string storedFingerprint;
        List<string> roots;
        List<string> extras;

        lock (_syncLock)
        {
            if (!IsAvailable) return false;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT fingerprint, watched_roots, extra_files FROM snapshot_cache
                    WHERE cache_key = $key AND schema_version = $ver
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$key", cacheKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return false;
                }

                storedFingerprint = reader.GetString(0);
                roots = JsonSerializer.Deserialize<List<string>>(reader.GetString(1)) ?? [];
                extras = JsonSerializer.Deserialize<List<string>>(reader.GetString(2)) ?? [];
            }
            catch
            {
                return false;
            }
        }

        string currentFingerprint;
        try
        {
            currentFingerprint = fingerprintEvaluator(roots, extras);
        }
        catch
        {
            return false;
        }

        if (!string.Equals(storedFingerprint, currentFingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        byte[]? compressed = null;
        lock (_syncLock)
        {
            if (!IsAvailable) return false;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT payload FROM snapshot_cache
                    WHERE cache_key = $key AND schema_version = $ver AND fingerprint = $fp
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$key", cacheKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
                cmd.Parameters.AddWithValue("$fp", currentFingerprint);
                compressed = cmd.ExecuteScalar() as byte[];
            }
            catch
            {
                return false;
            }
        }

        if (compressed is null || !TryDeserializeSnapshot(compressed, out snapshot))
        {
            return false;
        }

        watchedRoots = roots;
        extraFiles = extras;
        return true;
    }

    public void Set(string cacheKey, string contentFingerprint, ArchitectureSnapshot snapshot) =>
        SetWithWatchedRoots(cacheKey, contentFingerprint, snapshot, [], []);

    public void SetWithWatchedRoots(
        string cacheKey,
        string contentFingerprint,
        ArchitectureSnapshot snapshot,
        IReadOnlyList<string> watchedRoots,
        IReadOnlyList<string> extraFiles)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(cacheKey) || string.IsNullOrWhiteSpace(contentFingerprint))
        {
            return;
        }

        lock (_syncLock)
        {
            if (!IsAvailable) return;
            try
            {
                var dto = new CachedSnapshotDto(
                    SnapshotId: snapshot.SnapshotId,
                    TargetPath: snapshot.TargetPath,
                    CapturedAt: snapshot.CapturedAt,
                    RootPath: snapshot.Graph.RootPath,
                    Nodes: snapshot.Graph.Nodes.ToList(),
                    Edges: snapshot.Graph.Edges.ToList(),
                    Projects: snapshot.Graph.Projects.ToList(),
                    Diagnostics: snapshot.Graph.Diagnostics.ToList(),
                    DiRegistrations: snapshot.Graph.DiRegistrations.ToList(),
                    AnalyzerDiagnostics: snapshot.Graph.AnalyzerDiagnostics.ToList(),
                    LoadStatus: snapshot.Graph.LoadStatus,
                    ExcludedTestProjectCount: snapshot.Graph.ExcludedTestProjectCount,
                    MethodsIncluded: snapshot.Graph.MethodsIncluded,
                    AnalyzersLoadedCount: snapshot.Graph.AnalyzersLoadedCount,
                    AvailableAnalyzerCategories: snapshot.Graph.AvailableAnalyzerCategories?.ToList(),
                    RuleConfigurationFingerprint: snapshot.RuleConfigurationFingerprint);

                var compressed = CompressUtf8(JsonSerializer.Serialize(dto, JsonOptions));
                var rootsJson = JsonSerializer.Serialize(watchedRoots);
                var extrasJson = JsonSerializer.Serialize(extraFiles);

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO snapshot_cache (cache_key, schema_version, fingerprint, watched_roots, extra_files, captured_at, payload)
                    VALUES ($key, $ver, $fp, $roots, $extras, $at, $payload)
                    ON CONFLICT(cache_key) DO UPDATE SET
                        schema_version = excluded.schema_version,
                        fingerprint = excluded.fingerprint,
                        watched_roots = excluded.watched_roots,
                        extra_files = excluded.extra_files,
                        captured_at = excluded.captured_at,
                        payload = excluded.payload;
                    """;
                cmd.Parameters.AddWithValue("$key", cacheKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
                cmd.Parameters.AddWithValue("$fp", contentFingerprint);
                cmd.Parameters.AddWithValue("$roots", rootsJson);
                cmd.Parameters.AddWithValue("$extras", extrasJson);
                cmd.Parameters.AddWithValue("$at", snapshot.CapturedAt.ToString("O"));
                cmd.Parameters.Add("$payload", SqliteType.Blob).Value = compressed;
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Best-effort persistence: never fail analysis due to cache write failure
            }
        }
    }

    public void Invalidate(string cacheKey)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(cacheKey))
        {
            return;
        }

        lock (_syncLock)
        {
            if (!IsAvailable) return;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM snapshot_cache WHERE cache_key = $key;";
                cmd.Parameters.AddWithValue("$key", cacheKey);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore
            }
        }
    }

    public bool TryGetBaseline(
        string baselineKey,
        out ArchitectureSnapshot? snapshot,
        out string? savedAtUtc,
        out string? gitHead)
    {
        snapshot = null;
        savedAtUtc = null;
        gitHead = null;

        if (!IsAvailable || string.IsNullOrWhiteSpace(baselineKey))
        {
            return false;
        }

        lock (_syncLock)
        {
            if (!IsAvailable) return false;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT saved_at_utc, git_head, payload_json FROM baselines
                    WHERE baseline_key = $key AND schema_version = $ver
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$key", baselineKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return false;
                }

                var savedAt = reader.GetString(0);
                var head = reader.IsDBNull(1) ? null : reader.GetString(1);
                var payloadJson = reader.GetString(2);
                if (!TryDeserializeSnapshotJson(payloadJson, out snapshot))
                {
                    return false;
                }

                savedAtUtc = savedAt;
                gitHead = head;
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void SetBaseline(string baselineKey, ArchitectureSnapshot snapshot, string? gitHead = null)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(baselineKey))
        {
            return;
        }

        lock (_syncLock)
        {
            if (!IsAvailable) return;
            try
            {
                var dto = CreateSnapshotDto(snapshot);
                var payloadJson = JsonSerializer.Serialize(dto, JsonOptions);
                var savedAtUtc = DateTimeOffset.UtcNow.ToString("O");

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO baselines (baseline_key, schema_version, saved_at_utc, git_head, payload_json)
                    VALUES ($key, $ver, $at, $git, $payload)
                    ON CONFLICT(baseline_key) DO UPDATE SET
                        schema_version = excluded.schema_version,
                        saved_at_utc = excluded.saved_at_utc,
                        git_head = excluded.git_head,
                        payload_json = excluded.payload_json;
                    """;
                cmd.Parameters.AddWithValue("$key", baselineKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
                cmd.Parameters.AddWithValue("$at", savedAtUtc);
                cmd.Parameters.AddWithValue("$git", (object?)gitHead ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$payload", payloadJson);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Best-effort persistence: never fail analysis due to baseline write failure
            }
        }
    }

    public void DeleteBaseline(string baselineKey)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(baselineKey))
        {
            return;
        }

        lock (_syncLock)
        {
            if (!IsAvailable) return;
            try
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM baselines WHERE baseline_key = $key;";
                cmd.Parameters.AddWithValue("$key", baselineKey);
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Ignore
            }
        }
    }

    private static CachedSnapshotDto CreateSnapshotDto(ArchitectureSnapshot snapshot)
    {
        List<RawAnalyzerDiagnostic>? rawDiagnostics = null;
        if (RoslynAnalyzerRunner.TryGetRawBundle(snapshot.Graph, out var bundle) && bundle is not null)
        {
            rawDiagnostics = bundle.RawDiagnostics.ToList();
        }

        return new CachedSnapshotDto(
            SnapshotId: snapshot.SnapshotId,
            TargetPath: snapshot.TargetPath,
            CapturedAt: snapshot.CapturedAt,
            RootPath: snapshot.Graph.RootPath,
            Nodes: snapshot.Graph.Nodes.ToList(),
            Edges: snapshot.Graph.Edges.ToList(),
            Projects: snapshot.Graph.Projects.ToList(),
            Diagnostics: snapshot.Graph.Diagnostics.ToList(),
            DiRegistrations: snapshot.Graph.DiRegistrations.ToList(),
            AnalyzerDiagnostics: snapshot.Graph.AnalyzerDiagnostics.ToList(),
            LoadStatus: snapshot.Graph.LoadStatus,
            ExcludedTestProjectCount: snapshot.Graph.ExcludedTestProjectCount,
            MethodsIncluded: snapshot.Graph.MethodsIncluded,
            AnalyzersLoadedCount: snapshot.Graph.AnalyzersLoadedCount,
            AvailableAnalyzerCategories: snapshot.Graph.AvailableAnalyzerCategories?.ToList(),
            RuleConfigurationFingerprint: snapshot.RuleConfigurationFingerprint,
            RawAnalyzerDiagnostics: rawDiagnostics);
    }

    private bool TryInitializeSchema()
    {
        lock (_syncLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(DatabasePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE IF NOT EXISTS snapshot_cache (
                        cache_key TEXT PRIMARY KEY,
                        schema_version INTEGER NOT NULL,
                        fingerprint TEXT NOT NULL,
                        watched_roots TEXT NOT NULL DEFAULT '[]',
                        extra_files TEXT NOT NULL DEFAULT '[]',
                        captured_at TEXT NOT NULL,
                        payload BLOB NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS baselines (
                        baseline_key TEXT PRIMARY KEY,
                        schema_version INTEGER NOT NULL,
                        saved_at_utc TEXT NOT NULL,
                        git_head TEXT,
                        payload_json TEXT NOT NULL
                    );
                    """;
                cmd.ExecuteNonQuery();

                // Migrate v1 table if columns are missing
                EnsureColumnExists(conn, "watched_roots", "TEXT NOT NULL DEFAULT '[]'");
                EnsureColumnExists(conn, "extra_files", "TEXT NOT NULL DEFAULT '[]'");
                return true;
            }
            catch
            {
                // Degrade gracefully to in-memory-only operation on read-only/corrupt environments
                return false;
            }
        }
    }

    private static void EnsureColumnExists(SqliteConnection conn, string columnName, string columnDef)
    {
        using var check = conn.CreateCommand();
        check.CommandText = "PRAGMA table_info(snapshot_cache);";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        using var alter = conn.CreateCommand();
        alter.CommandText = $"ALTER TABLE snapshot_cache ADD COLUMN {columnName} {columnDef};";
        alter.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static bool TryDeserializeSnapshot(byte[] compressed, out ArchitectureSnapshot? snapshot)
    {
        snapshot = null;
        if (compressed.Length == 0)
        {
            return false;
        }

        var json = DecompressUtf8(compressed);
        return TryDeserializeSnapshotJson(json, out snapshot);
    }

    private static bool TryDeserializeSnapshotJson(string json, out ArchitectureSnapshot? snapshot)
    {
        snapshot = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        var dto = JsonSerializer.Deserialize<CachedSnapshotDto>(json, JsonOptions);
        if (dto is null || string.IsNullOrWhiteSpace(dto.SnapshotId) || string.IsNullOrWhiteSpace(dto.TargetPath))
        {
            return false;
        }

        var graph = new CodeGraph(
            rootPath: dto.RootPath ?? string.Empty,
            nodes: dto.Nodes ?? [],
            edges: dto.Edges ?? [],
            projects: dto.Projects ?? [],
            diagnostics: dto.Diagnostics ?? [],
            diRegistrations: dto.DiRegistrations ?? [],
            analyzerDiagnostics: dto.AnalyzerDiagnostics ?? [],
            loadStatus: dto.LoadStatus,
            excludedTestProjectCount: dto.ExcludedTestProjectCount,
            methodsIncluded: dto.MethodsIncluded,
            analyzersLoadedCount: dto.AnalyzersLoadedCount,
            availableAnalyzerCategories: dto.AvailableAnalyzerCategories);

        if (dto.RawAnalyzerDiagnostics is not null)
        {
            RoslynAnalyzerRunner.AttachRawBundle(graph, new CachedRawAnalyzerBundle(
                dto.RawAnalyzerDiagnostics,
                dto.AnalyzersLoadedCount ?? 0,
                dto.AvailableAnalyzerCategories ?? []));
        }

        snapshot = new ArchitectureSnapshot(dto.SnapshotId, dto.TargetPath, dto.CapturedAt, graph)
        {
            RuleConfigurationFingerprint = dto.RuleConfigurationFingerprint
        };
        return true;
    }

    private static byte[] CompressUtf8(string text)
    {
        var rawBytes = Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(rawBytes, 0, rawBytes.Length);
        }
        return output.ToArray();
    }

    private static string DecompressUtf8(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_syncLock)
        {
            try
            {
                using var conn = new SqliteConnection(_connectionString);
                SqliteConnection.ClearPool(conn);
            }
            catch
            {
                // Ignore
            }
        }
    }

    private sealed record CachedSnapshotDto(
        string SnapshotId,
        string TargetPath,
        DateTimeOffset CapturedAt,
        string? RootPath,
        List<CodeNode>? Nodes,
        List<DependencyEdge>? Edges,
        List<ProjectInfo>? Projects,
        List<ExtractionDiagnostic>? Diagnostics,
        List<DiRegistration>? DiRegistrations,
        List<AnalyzerDiagnostic>? AnalyzerDiagnostics,
        GraphLoadStatus? LoadStatus = null,
        int ExcludedTestProjectCount = 0,
        bool MethodsIncluded = false,
        int? AnalyzersLoadedCount = null,
        List<string>? AvailableAnalyzerCategories = null,
        string? RuleConfigurationFingerprint = null,
        List<RawAnalyzerDiagnostic>? RawAnalyzerDiagnostics = null);
}

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ArchLens.Model;
using Microsoft.Data.Sqlite;

namespace ArchLens.Runtime;

/// <summary>
/// Persistent SQLite-backed cache of ArchitectureSnapshots using GZip-compressed JSON payloads.
/// Persists watched root directories alongside each entry so multi-root solutions (sibling ProjectReferences)
/// validate fingerprints accurately across MCP restarts.
/// </summary>
public sealed class SqliteGraphCache : IPersistentGraphCache, IDisposable
{
    // Serialization format version. Bump this only when the persisted snapshot DTO or table layout changes;
    // assembly version (including patch bumps) must not invalidate persisted baselines.
    private const int BaseSchemaVersion = 38;
    private static readonly int CurrentSchemaVersion = BaseSchemaVersion;
    public const int DefaultMaxSnapshotRows = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _connectionString;
    private readonly object _syncLock = new();
    private readonly int _maxSnapshotRows;
    private readonly TimeProvider _timeProvider;
    private bool _available;
    private int _disposed;

    public SqliteGraphCache(
        string? databasePath = null,
        int maxSnapshotRows = DefaultMaxSnapshotRows,
        TimeProvider? timeProvider = null)
    {
        if (maxSnapshotRows < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSnapshotRows), "At least one snapshot cache row must be retained.");
        }

        _maxSnapshotRows = maxSnapshotRows;
        _timeProvider = timeProvider ?? TimeProvider.System;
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
    public int MaxSnapshotRows => _maxSnapshotRows;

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
                var success = raw is byte[] compressed && TryDeserializeSnapshot(compressed, out snapshot);
                if (success)
                {
                    TouchSnapshotRow(conn, cacheKey);
                }
                return success;
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("cache", $"Failed to read cached snapshot for key '{cacheKey}'.", ex);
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("cache", $"Failed to read cached snapshot metadata for key '{cacheKey}'.", ex);
                return false;
            }
        }

        string currentFingerprint;
        try
        {
            currentFingerprint = fingerprintEvaluator(roots, extras);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("cache", $"Failed to evaluate cached snapshot fingerprint for key '{cacheKey}'.", ex);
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
                if (compressed is not null)
                {
                    TouchSnapshotRow(conn, cacheKey);
                }
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("cache", $"Failed to load cached snapshot payload for key '{cacheKey}'.", ex);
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
                var dto = CreateSnapshotDto(snapshot);

                var compressed = CompressUtf8(JsonSerializer.Serialize(dto, JsonOptions));
                var rootsJson = JsonSerializer.Serialize(watchedRoots);
                var extrasJson = JsonSerializer.Serialize(extraFiles);

                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO snapshot_cache (cache_key, schema_version, fingerprint, watched_roots, extra_files, captured_at, last_accessed_at, payload)
                    VALUES ($key, $ver, $fp, $roots, $extras, $at, $accessed, $payload)
                    ON CONFLICT(cache_key) DO UPDATE SET
                        schema_version = excluded.schema_version,
                        fingerprint = excluded.fingerprint,
                        watched_roots = excluded.watched_roots,
                        extra_files = excluded.extra_files,
                        captured_at = excluded.captured_at,
                        last_accessed_at = excluded.last_accessed_at,
                        payload = excluded.payload;
                    """;
                cmd.Parameters.AddWithValue("$key", cacheKey);
                cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
                cmd.Parameters.AddWithValue("$fp", contentFingerprint);
                cmd.Parameters.AddWithValue("$roots", rootsJson);
                cmd.Parameters.AddWithValue("$extras", extrasJson);
                cmd.Parameters.AddWithValue("$at", snapshot.CapturedAt.ToUniversalTime().ToString("O"));
                cmd.Parameters.AddWithValue("$accessed", _timeProvider.GetUtcNow().ToString("O"));
                cmd.Parameters.Add("$payload", SqliteType.Blob).Value = compressed;
                cmd.ExecuteNonQuery();
                PruneCacheRows(conn, vacuumIfStale: false);
            }
            catch (Exception ex)
            {
                // Best-effort persistence: never fail analysis due to cache write failure
                ArchLensDiagnostics.Report("cache", $"Failed to persist snapshot cache entry for key '{cacheKey}'.", ex);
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("cache", $"Failed to invalidate snapshot cache entry for key '{cacheKey}'.", ex);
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("cache", $"Failed to read cached baseline for key '{baselineKey}'.", ex);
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
                PruneCacheRows(conn, vacuumIfStale: false);
            }
            catch (Exception ex)
            {
                // Best-effort persistence: never fail analysis due to baseline write failure
                ArchLensDiagnostics.Report("cache", $"Failed to persist baseline for key '{baselineKey}'.", ex);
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
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("cache", $"Failed to delete baseline for key '{baselineKey}'.", ex);
            }
        }
    }

    private static SnapshotSerializationDocument CreateSnapshotDto(ArchitectureSnapshot snapshot)
    {
        List<RawAnalyzerDiagnostic>? rawDiagnostics = null;
        if (RawAnalyzerBundleStore.TryGet(snapshot.Graph, out var bundle) && bundle is not null)
        {
            rawDiagnostics = bundle.RawDiagnostics.ToList();
        }

        return new SnapshotSerializationDocument(
            SnapshotId: snapshot.SnapshotId,
            TargetPath: snapshot.TargetPath,
            CapturedAt: snapshot.CapturedAt,
            RootPath: snapshot.Graph.RootPath,
            Nodes: snapshot.Graph.Nodes.ToList(),
            Edges: snapshot.Graph.Edges.ToList(),
            Projects: snapshot.Graph.Projects.ToList(),
            DiRegistrations: snapshot.Graph.DiRegistrations.ToList(),
            AnalyzerDiagnostics: snapshot.Graph.AnalyzerDiagnostics.ToList(),
            Version: 1,
            Diagnostics: snapshot.Graph.Diagnostics.ToList(),
            LoadStatus: snapshot.Graph.LoadStatus,
            ExcludedTestProjectCount: snapshot.Graph.ExcludedTestProjectCount,
            MethodsIncluded: snapshot.Graph.MethodsIncluded,
            AnalyzersLoadedCount: snapshot.Graph.AnalyzersLoadedCount,
            AvailableAnalyzerCategories: snapshot.Graph.AvailableAnalyzerCategories?.ToList(),
            RuleConfigurationFingerprint: snapshot.RuleConfigurationFingerprint,
            RawAnalyzerDiagnostics: rawDiagnostics,
            ExternalDependencies: snapshot.Graph.ExternalDependencies.Count > 0
                ? snapshot.Graph.ExternalDependencies.ToList()
                : null);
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
                        last_accessed_at TEXT NOT NULL DEFAULT '',
                        payload BLOB NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS baselines (
                        baseline_key TEXT PRIMARY KEY,
                        schema_version INTEGER NOT NULL,
                        saved_at_utc TEXT NOT NULL,
                        git_head TEXT,
                        payload_json TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_snapshot_cache_captured_at ON snapshot_cache(captured_at DESC);
                    """;
                cmd.ExecuteNonQuery();

                // Migrate v1 table if columns are missing
                EnsureColumnExists(conn, "watched_roots", "TEXT NOT NULL DEFAULT '[]'");
                EnsureColumnExists(conn, "extra_files", "TEXT NOT NULL DEFAULT '[]'");
                EnsureColumnExists(conn, "last_accessed_at", "TEXT NOT NULL DEFAULT ''");
                using (var accessIndex = conn.CreateCommand())
                {
                    accessIndex.CommandText = "CREATE INDEX IF NOT EXISTS idx_snapshot_cache_last_accessed ON snapshot_cache(last_accessed_at DESC);";
                    accessIndex.ExecuteNonQuery();
                }

                // Purge rows written by older schema/serialization formats and enforce the snapshot cache cap.
                PruneCacheRows(conn, vacuumIfStale: true);
                return true;
            }
            catch (Exception ex)
            {
                // Degrade gracefully to in-memory-only operation on read-only/corrupt environments
                ArchLensDiagnostics.Report("cache", $"Failed to initialize SQLite cache schema at '{DatabasePath}'; falling back to in-memory operation.", ex);
                return false;
            }
        }
    }

    private void PruneCacheRows(SqliteConnection conn, bool vacuumIfStale)
    {
        var staleDeleted = 0;
        staleDeleted += DeleteRowsWithStaleSchema(conn, "snapshot_cache");
        staleDeleted += DeleteRowsWithStaleSchema(conn, "baselines");

        using (var trim = conn.CreateCommand())
        {
            trim.CommandText = """
                DELETE FROM snapshot_cache
                WHERE cache_key NOT IN (
                    SELECT cache_key FROM snapshot_cache
                    ORDER BY CASE WHEN last_accessed_at = '' THEN captured_at ELSE last_accessed_at END DESC, captured_at DESC, rowid DESC
                    LIMIT $max
                );
                """;
            trim.Parameters.AddWithValue("$max", _maxSnapshotRows);
            trim.ExecuteNonQuery();
        }

        if (vacuumIfStale && staleDeleted > 0)
        {
            try
            {
                using var vacuum = conn.CreateCommand();
                vacuum.CommandText = "VACUUM;";
                vacuum.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                // Reclaiming space is best-effort; stale rows are already deleted.
                ArchLensDiagnostics.Report("cache", "Failed to vacuum SQLite cache database.", ex);
            }
        }
    }

    private void TouchSnapshotRow(SqliteConnection conn, string cacheKey)
    {
        using var touch = conn.CreateCommand();
        touch.CommandText = "UPDATE snapshot_cache SET last_accessed_at = $accessed WHERE cache_key = $key AND schema_version = $ver;";
        touch.Parameters.AddWithValue("$accessed", _timeProvider.GetUtcNow().ToString("O"));
        touch.Parameters.AddWithValue("$key", cacheKey);
        touch.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
        touch.ExecuteNonQuery();
    }

    private static int DeleteRowsWithStaleSchema(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"DELETE FROM {table} WHERE schema_version <> $ver;";
        cmd.Parameters.AddWithValue("$ver", CurrentSchemaVersion);
        return cmd.ExecuteNonQuery();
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

        var dto = JsonSerializer.Deserialize<SnapshotSerializationDocument>(json, JsonOptions);
        if (dto is null || string.IsNullOrWhiteSpace(dto.SnapshotId) || string.IsNullOrWhiteSpace(dto.TargetPath))
        {
            return false;
        }

        var graph = new CodeGraph(
            dto.RootPath ?? string.Empty,
            dto.Nodes ?? [],
            dto.Edges ?? [],
            new CodeGraphOptions
            {
                Projects = dto.Projects ?? [],
                Diagnostics = dto.Diagnostics ?? [],
                DiRegistrations = dto.DiRegistrations ?? [],
                AnalyzerDiagnostics = dto.AnalyzerDiagnostics ?? [],
                LoadStatus = dto.LoadStatus,
                ExcludedTestProjectCount = dto.ExcludedTestProjectCount,
                MethodsIncluded = dto.MethodsIncluded,
                AnalyzersLoadedCount = dto.AnalyzersLoadedCount,
                AvailableAnalyzerCategories = dto.AvailableAnalyzerCategories,
                ExternalDependencies = dto.ExternalDependencies
            });

        if (dto.RawAnalyzerDiagnostics is not null)
        {
            RawAnalyzerBundleStore.Attach(graph, new CachedRawAnalyzerBundle(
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
}

using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using ArchLens.Analysis;
using ArchLens.Model;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ArchLens.Query;

public sealed record SqlQueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    int RowCount,
    bool Truncated);

/// <summary>
/// Projects a CodeGraph and its computed metrics into an in-memory SQLite database
/// and executes strictly read-only ad-hoc SQL queries (mini-CQLinq / SQL over Graph).
/// Enforces multi-layer read-only protection: SQL tokenizer, SQLite engine authorizer,
/// PRAGMA query_only = ON, and progress-handler / interrupt timeout enforcement.
/// </summary>
public sealed class GraphSqlQueryEngine : IDisposable
{
    private static readonly HashSet<string> ForbiddenKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "DROP", "ALTER", "CREATE",
        "ATTACH", "DETACH", "PRAGMA", "VACUUM", "REINDEX"
    };

    private static readonly HashSet<string> WriteOrControlStartKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "DROP", "ALTER", "CREATE", "REPLACE",
        "ATTACH", "DETACH", "PRAGMA", "VACUUM", "REINDEX",
        "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT", "RELEASE", "ANALYZE"
    };

    private static readonly HashSet<string> ForbiddenFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "load_extension",
        "sqlite_load_extension",
        "zeroblob",
        "randomblob"
    };

    public static readonly IReadOnlyDictionary<string, IReadOnlyList<(string Column, string Type)>> SchemaTables =
        new Dictionary<string, IReadOnlyList<(string Column, string Type)>>(StringComparer.OrdinalIgnoreCase)
        {
            ["nodes"] =
            [
                ("id", "TEXT"), ("name", "TEXT"), ("full_name", "TEXT"), ("kind", "TEXT"),
                ("project_name", "TEXT"), ("namespace", "TEXT"), ("type_kind", "TEXT"), ("accessibility", "TEXT"),
                ("is_abstract", "INTEGER"), ("is_static", "INTEGER"), ("file_path", "TEXT"), ("line", "INTEGER"),
                ("line_count", "INTEGER"), ("cyclomatic_complexity", "INTEGER"), ("cognitive_complexity", "INTEGER"),
                ("lcom4", "INTEGER"), ("constructor_params", "INTEGER"), ("member_count", "INTEGER"), ("containing_type_id", "TEXT")
            ],
            ["edges"] =
            [
                ("from_id", "TEXT"), ("to_id", "TEXT"), ("kind", "TEXT"), ("weight", "INTEGER"),
                ("file_path", "TEXT"), ("line", "INTEGER")
            ],
            ["metrics"] =
            [
                ("node_id", "TEXT"), ("name", "TEXT"), ("kind", "TEXT"),
                ("afferent_coupling", "INTEGER"), ("efferent_coupling", "INTEGER"),
                ("instability", "REAL"), ("abstractness", "REAL"), ("distance_from_main_sequence", "REAL"),
                ("cyclomatic_complexity", "INTEGER"), ("max_method_complexity", "INTEGER"),
                ("cognitive_complexity", "INTEGER"), ("max_method_cognitive_complexity", "INTEGER"),
                ("lcom4", "INTEGER"), ("line_count", "INTEGER"), ("constructor_params", "INTEGER")
            ],
            ["projects"] =
            [
                ("name", "TEXT"), ("file_path", "TEXT"), ("target_framework", "TEXT"),
                ("type_count", "INTEGER"), ("document_count", "INTEGER")
            ],
            ["di_registrations"] =
            [
                ("service_type_id", "TEXT"), ("implementation_type_id", "TEXT"), ("lifetime", "TEXT"),
                ("service_key", "TEXT"), ("registered_by_type_id", "TEXT"), ("project_name", "TEXT"), ("file_path", "TEXT"), ("line", "INTEGER")
            ],
            ["analyzer_diagnostics"] =
            [
                ("id", "TEXT"), ("title", "TEXT"), ("category", "TEXT"), ("severity", "TEXT"),
                ("message", "TEXT"), ("project_name", "TEXT"), ("file_path", "TEXT"), ("line", "INTEGER")
            ],
            ["custom_metrics"] =
            [
                ("node_id", "TEXT"), ("metric_name", "TEXT"), ("value", "REAL")
            ],
            ["schema_info"] =
            [
                ("table_name", "TEXT"), ("column_name", "TEXT"), ("column_type", "TEXT")
            ]
        };

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> GetCompactSchema() =>
        SchemaTables.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<string>)kvp.Value.Select(c => c.Column).ToList(),
            StringComparer.Ordinal);

    public static bool IsSchemaInfoOnlyQuery(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        var refsSchemaInfo = false;
        foreach (var rawTok in TokenizeIdentifiers(sql))
        {
            if (rawTok.Equals("schema_info", StringComparison.OrdinalIgnoreCase))
            {
                refsSchemaInfo = true;
            }
            else if (SchemaTables.ContainsKey(rawTok))
            {
                return false;
            }
        }
        return refsSchemaInfo;
    }

    private static IEnumerable<string> TokenizeIdentifiers(string sql)
    {
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (IsLineCommentStart(sql, i))
            {
                i = SkipLineComment(sql, i);
                continue;
            }
            if (IsBlockCommentStart(sql, i))
            {
                i = SkipBlockCommentIdentifiers(sql, i);
                continue;
            }
            if (c == '\'')
            {
                i = SkipSingleQuotedLiteral(sql, i);
                continue;
            }
            if (c is '"' or '`' or '[')
            {
                i = ReadQuotedIdentifier(sql, i, out var ident);
                if (ident.Length > 0) yield return ident;
                continue;
            }
            if (IsIdentifierStart(c))
            {
                var end = ReadIdentifierEnd(sql, i);
                yield return sql[i..end];
                i = end;
                continue;
            }
            i++;
        }
    }

    private static bool IsLineCommentStart(string sql, int i) =>
        i + 1 < sql.Length && sql[i] == '-' && sql[i + 1] == '-';

    private static bool IsBlockCommentStart(string sql, int i) =>
        i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*';

    private static int SkipLineComment(string sql, int i)
    {
        i += 2;
        while (i < sql.Length && sql[i] != '\n') i++;
        return i;
    }

    private static int SkipBlockCommentIdentifiers(string sql, int i)
    {
        i += 2;
        while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
        i += 2;
        return i;
    }

    private static int SkipSingleQuotedLiteral(string sql, int start)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == '\'')
            {
                i++;
                if (i < sql.Length && sql[i] == '\'') { i++; continue; }
                break;
            }
            i++;
        }
        return i;
    }

    private static int ReadQuotedIdentifier(string sql, int i, out string ident)
    {
        var close = sql[i] == '[' ? ']' : sql[i];
        i++;
        var start = i;
        while (i < sql.Length && sql[i] != close) i++;
        ident = sql[start..i].Trim();
        if (i < sql.Length) i++;
        return i;
    }

    private static bool IsIdentifierStart(char c) => char.IsLetter(c) || c == '_';

    private static int ReadIdentifierEnd(string sql, int start)
    {
        var i = start + 1;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
        return i;
    }

    public const string SchemaDocumentation = """
        # ArchLens SQL-over-Graph Schema (Read-Only SQLite)

        > Note: `PRAGMA` statements and `pragma_*` table-valued functions are disabled for read-only security.
        > Use `SELECT * FROM schema_info` (or `WHERE table_name = 'nodes'`) to inspect tables and columns at any time.
        > Enum columns (`kind`, `type_kind`, `accessibility`, `lifetime`, `severity`) store PascalCase values (`'Type'`, `'FieldOrProperty'`, `'Singleton'`, `'Warning'`) and use case-insensitive `COLLATE NOCASE` matching (so `'type'` and `'Type'` both match).
        > Name columns: `nodes.name` is the short symbol name (e.g. `'GameEngine'`), whereas `nodes.full_name` and `metrics.name` are fully qualified (e.g. `'MyApp.Domain.GameEngine'`).

        Tables available in `query`:

        1. `nodes`
           - `id` TEXT PRIMARY KEY
           - `name` TEXT
           - `full_name` TEXT
           - `kind` TEXT ('Project', 'Namespace', 'Type', 'Method')
           - `project_name` TEXT
           - `namespace` TEXT
           - `type_kind` TEXT ('Class', 'Interface', 'Struct', 'Record', 'Enum', 'Delegate', NULL)
           - `accessibility` TEXT ('Public', 'Internal', 'Protected', 'Private', ...)
           - `is_abstract` INTEGER (0/1)
           - `is_static` INTEGER (0/1)
           - `file_path` TEXT
           - `line` INTEGER
           - `line_count` INTEGER
           - `cyclomatic_complexity` INTEGER
           - `cognitive_complexity` INTEGER
           - `lcom4` INTEGER
           - `constructor_params` INTEGER
           - `member_count` INTEGER
           - `containing_type_id` TEXT

        2. `edges`
           - `from_id` TEXT
           - `to_id` TEXT
           - `kind` TEXT ('ProjectReference', 'Inherits', 'Implements', 'FieldOrProperty', 'Parameter', 'ReturnType', 'MethodCall', 'ObjectCreation', 'GenericArgument', 'Attribute', 'TypeReference')
           - `weight` INTEGER
           - `file_path` TEXT
           - `line` INTEGER

        3. `metrics`
           - `node_id` TEXT
           - `name` TEXT
           - `kind` TEXT ('Type', 'Namespace', 'Method')
           - `afferent_coupling` INTEGER
           - `efferent_coupling` INTEGER
           - `instability` REAL
           - `abstractness` REAL (NULL for Type/Method)
           - `distance_from_main_sequence` REAL (NULL for Type/Method)
           - `cyclomatic_complexity` INTEGER
           - `max_method_complexity` INTEGER
           - `cognitive_complexity` INTEGER
           - `max_method_cognitive_complexity` INTEGER
           - `lcom4` INTEGER
           - `line_count` INTEGER
           - `constructor_params` INTEGER

        4. `projects`
           - `name` TEXT, `file_path` TEXT, `target_framework` TEXT, `type_count` INTEGER, `document_count` INTEGER

        5. `di_registrations`
           - `service_type_id` TEXT, `implementation_type_id` TEXT, `lifetime` TEXT, `service_key` TEXT, `registered_by_type_id` TEXT, `project_name` TEXT, `file_path` TEXT, `line` INTEGER

        6. `analyzer_diagnostics`
           - `id` TEXT, `title` TEXT, `category` TEXT, `severity` TEXT, `message` TEXT, `project_name` TEXT, `file_path` TEXT, `line` INTEGER

        7. `custom_metrics`
           - `node_id` TEXT, `metric_name` TEXT, `value` REAL

        8. `schema_info` (read-only schema metadata replacement for PRAGMA)
           - `table_name` TEXT, `column_name` TEXT, `column_type` TEXT

        Example queries:
        - Inspect columns: `SELECT column_name, column_type FROM schema_info WHERE table_name = 'nodes'`
        - Find God classes: `SELECT name, lcom4, efferent_coupling, max_method_cognitive_complexity FROM metrics WHERE kind = 'Type' AND lcom4 >= 2 ORDER BY lcom4 DESC, efferent_coupling DESC LIMIT 20`
        - Find cross-project edges: `SELECT a.project_name AS from_proj, b.project_name AS to_proj, COUNT(*) AS edge_count FROM edges e JOIN nodes a ON e.from_id = a.id JOIN nodes b ON e.to_id = b.id WHERE a.kind = 'Type' AND b.kind = 'Type' AND a.project_name != b.project_name GROUP BY from_proj, to_proj ORDER BY edge_count DESC`
        """;

    public const int DefaultMaxCachedProjections = 2;

    // Capture the initial configuration state of a calculator instance once. Runtime counters mutated
    // by Calculate must not invalidate cached projections for the same instance, while fresh plugin
    // instances with identical configuration share the same initial-state fingerprint.
    private static readonly ConditionalWeakTable<object, StrongBox<string>> CalculatorStateFingerprints = new();

    private readonly MetricsEngine _metricsEngine;
    private readonly int _maxCachedProjections;
    private readonly object _projectionLock = new();
    private readonly List<CachedProjection> _projectionCache = [];
    private long _projectionAccessSequence;
    private int _disposed;

    public GraphSqlQueryEngine(MetricsEngine? metricsEngine = null, int maxCachedProjections = DefaultMaxCachedProjections)
    {
        if (maxCachedProjections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCachedProjections), "Projection cache capacity cannot be negative.");
        }

        _metricsEngine = metricsEngine ?? new MetricsEngine();
        _maxCachedProjections = maxCachedProjections;
    }

    /// <summary>Number of in-memory SQLite projections currently cached.</summary>
    public int CachedProjectionCount
    {
        get
        {
            lock (_projectionLock)
            {
                return _projectionCache.Count;
            }
        }
    }

    public SqlQueryResult Execute(
        CodeGraph graph,
        string sql,
        int maxRows = 100,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ValidateReadOnlySql(sql);
        cancellationToken.ThrowIfCancellationRequested();

        var clampedMaxRows = Math.Clamp(maxRows, 1, 500);
        var effectiveTimeout = timeout is { TotalMilliseconds: > 0 }
            ? timeout.Value
            : TimeSpan.FromSeconds(5);

        var extraList = extraMetricCalculators?.ToList();
        var metricFingerprint = ComputeMetricFingerprint(extraList);
        var projection = AcquireProjection(graph, extraList, metricFingerprint, cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ExecuteOnProjection(projection, sql, clampedMaxRows, effectiveTimeout, cancellationToken);
        }
        finally
        {
            projection.Release();
        }
    }

    private SqlQueryResult ExecuteOnProjection(
        CachedProjection projection,
        string sql,
        int clampedMaxRows,
        TimeSpan effectiveTimeout,
        CancellationToken cancellationToken)
    {
        using var conn = OpenQueryConnection(projection.ConnectionString);
        var deadlineMs = Environment.TickCount64 + (long)Math.Ceiling(effectiveTimeout.TotalMilliseconds);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);

        InstallReadOnlyAuthorizer(conn);
        InstallProgressGuard(conn, timeoutCts, deadlineMs);
        using var cancelReg = RegisterInterruptOnCancellation(conn, timeoutCts);

        try
        {
            return ReadQueryResult(conn, sql, clampedMaxRows, effectiveTimeout, deadlineMs, timeoutCts, cancellationToken);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("SQL query was cancelled.", ex, cancellationToken);
            }

            throw new TimeoutException($"SQL query exceeded the {effectiveTimeout.TotalSeconds:0.#}s execution time limit.", ex);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_AUTH)
        {
            throw new InvalidOperationException(
                $"SQL query rejected by read-only authorizer: {ex.Message}. Note: PRAGMA is disabled; query 'SELECT * FROM schema_info' to inspect tables and columns.", ex);
        }
        catch (SqliteException ex) when (ex.Message.Contains("no such column", StringComparison.OrdinalIgnoreCase) ||
                                         ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(BuildSchemaHintErrorMessage(ex.Message, sql), ex);
        }
        catch (SqliteException ex)
        {
            throw new ArgumentException($"Invalid SQL query: {ex.Message}", nameof(sql), ex);
        }
        finally
        {
            RemoveQueryGuards(conn);
        }
    }

    private static SqliteConnection OpenQueryConnection(string connectionString)
    {
        var conn = new SqliteConnection(connectionString);
        try
        {
            conn.Open();
            using (var lockCmd = conn.CreateCommand())
            {
                // Layer 1: SQLite query_only lock (per connection; the cached keeper database stays read-only for queries)
                lockCmd.CommandText = "PRAGMA query_only = ON; PRAGMA busy_timeout = 5000;";
                lockCmd.ExecuteNonQuery();
            }

            var handle = conn.Handle!;
            // Cap maximum string/blob allocation per SQL value (1 MB) and column count (64) to prevent OOM DoS.
            const int MaxCellBytes = 1 * 1024 * 1024;
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_LENGTH, MaxCellBytes);
            raw.sqlite3_limit(handle, raw.SQLITE_LIMIT_COLUMN, 64);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static void InstallReadOnlyAuthorizer(SqliteConnection conn)
    {
        var handle = conn.Handle!;
        // Layer 2: Engine-level SQLite authorizer allowing ONLY read-only SELECT / READ / safe functions
        raw.sqlite3_set_authorizer(handle, (_, actionCode, param0, param1, _, _) =>
        {
            if (actionCode == raw.SQLITE_SELECT || actionCode == raw.SQLITE_RECURSIVE)
            {
                return raw.SQLITE_OK;
            }

            if (actionCode == raw.SQLITE_READ)
            {
                // Block pragma_* table-valued functions (e.g. pragma_database_list, pragma_compile_options)
                if (!string.IsNullOrEmpty(param0) &&
                    param0.StartsWith("pragma_", StringComparison.OrdinalIgnoreCase))
                {
                    return raw.SQLITE_DENY;
                }
                return raw.SQLITE_OK;
            }

            if (actionCode == raw.SQLITE_FUNCTION)
            {
                var fnName = param1 ?? param0 ?? string.Empty;
                return ForbiddenFunctions.Contains(fnName) ? raw.SQLITE_DENY : raw.SQLITE_OK;
            }

            return raw.SQLITE_DENY;
        }, null);
    }

    private static void InstallProgressGuard(
        SqliteConnection conn,
        CancellationTokenSource timeoutCts,
        long deadlineMs)
    {
        var handle = conn.Handle!;
        // Layer 3: Deterministic CPU/infinite-recursion DoS cutoff via progress handler + sqlite3_interrupt
        raw.sqlite3_progress_handler(handle, 1000, _ =>
            timeoutCts.IsCancellationRequested || Environment.TickCount64 >= deadlineMs ? 1 : 0, null);
    }

    private static CancellationTokenRegistration RegisterInterruptOnCancellation(
        SqliteConnection conn,
        CancellationTokenSource timeoutCts)
    {
        var handle = conn.Handle!;
        return timeoutCts.Token.Register(() =>
        {
            try { raw.sqlite3_interrupt(handle); }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("query", "Failed to interrupt SQLite query.", ex);
            }
        });
    }

    private static void RemoveQueryGuards(SqliteConnection conn)
    {
        var handle = conn.Handle!;
        try { raw.sqlite3_progress_handler(handle, 0, null, null); }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("query", "Failed to remove SQLite progress handler.", ex);
        }
        try { raw.sqlite3_set_authorizer(handle, (strdelegate_authorizer?)null, null); }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("query", "Failed to remove SQLite authorizer.", ex);
        }
    }

    private SqlQueryResult ReadQueryResult(
        SqliteConnection conn,
        string sql,
        int clampedMaxRows,
        TimeSpan effectiveTimeout,
        long deadlineMs,
        CancellationTokenSource timeoutCts,
        CancellationToken cancellationToken)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = Math.Max(1, (int)Math.Ceiling(effectiveTimeout.TotalSeconds));

        using var reader = cmd.ExecuteReader();
        var columns = BuildUniqueColumnNames(reader);
        var rows = ReadRows(
            reader, columns, clampedMaxRows, effectiveTimeout, deadlineMs, timeoutCts, cancellationToken, out var truncated);
        return new SqlQueryResult(columns, rows, rows.Count, truncated);
    }

    private static List<string> BuildUniqueColumnNames(DbDataReader reader)
    {
        // Deduplicate column names upfront so result.Columns and each row's keys match 1:1 without overwrites.
        var columns = new List<string>(reader.FieldCount);
        var usedColumnNames = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var baseName = reader.GetName(i);
            var candidate = baseName;
            var suffix = 1;
            while (!usedColumnNames.Add(candidate))
            {
                candidate = $"{baseName}_{suffix++}";
            }
            columns.Add(candidate);
        }
        return columns;
    }

    private static List<IReadOnlyDictionary<string, object?>> ReadRows(
        DbDataReader reader,
        List<string> columns,
        int clampedMaxRows,
        TimeSpan effectiveTimeout,
        long deadlineMs,
        CancellationTokenSource timeoutCts,
        CancellationToken cancellationToken,
        out bool truncated)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        truncated = false;
        long totalPayloadBytes = 0;

        while (reader.Read())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("SQL query was cancelled.", cancellationToken);
            }
            if (timeoutCts.IsCancellationRequested || Environment.TickCount64 >= deadlineMs)
            {
                throw new TimeoutException($"SQL query exceeded the {effectiveTimeout.TotalSeconds:0.#}s execution time limit.");
            }

            if (rows.Count >= clampedMaxRows)
            {
                truncated = true;
                break;
            }

            rows.Add(ReadCurrentRow(reader, columns, ref totalPayloadBytes));
        }

        return rows;
    }

    private static IReadOnlyDictionary<string, object?> ReadCurrentRow(
        DbDataReader reader,
        List<string> columns,
        ref long totalPayloadBytes)
    {
        const long MaxTotalResultBytes = 4L * 1024 * 1024;
        var row = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (reader.IsDBNull(i))
            {
                row[columns[i]] = null;
                continue;
            }

            var value = reader.GetValue(i);
            if (value is double d && !double.IsFinite(d))
            {
                value = null;
            }
            else if (value is float f && !float.IsFinite(f))
            {
                value = null;
            }
            totalPayloadBytes += value switch
            {
                string s => s.Length,
                byte[] bytes => bytes.Length,
                _ => 16
            };
            if (totalPayloadBytes > MaxTotalResultBytes)
            {
                throw new InvalidOperationException(
                    $"SQL query result exceeded maximum allowed payload size ({MaxTotalResultBytes / (1024 * 1024)} MB). Narrow your SELECT expressions or LIMIT.");
            }

            row[columns[i]] = value;
        }
        return row;
    }

    private CachedProjection AcquireProjection(
        CodeGraph graph,
        List<ICustomMetricCalculator>? extraCalculators,
        string metricFingerprint,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        // Schema-only/empty graphs are cheap to project and must not evict warmed workspace projections.
        if (!IsCacheableGraph(graph) || _maxCachedProjections == 0)
        {
            return BuildProjection(graph, extraCalculators, metricFingerprint, cancellationToken);
        }

        lock (_projectionLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (TryGetCachedProjectionLocked(graph, metricFingerprint) is { } cached)
            {
                return cached;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var created = BuildProjection(graph, extraCalculators, metricFingerprint, cancellationToken);

        lock (_projectionLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                created.Release();
                throw new ObjectDisposedException(nameof(GraphSqlQueryEngine));
            }

            if (TryGetCachedProjectionLocked(graph, metricFingerprint) is { } raced)
            {
                created.Release();
                return raced;
            }

            created.LastAccessSequence = ++_projectionAccessSequence;
            _projectionCache.Add(created);

            while (_projectionCache.Count > _maxCachedProjections)
            {
                var oldestIndex = 0;
                for (var i = 1; i < _projectionCache.Count; i++)
                {
                    if (_projectionCache[i].LastAccessSequence < _projectionCache[oldestIndex].LastAccessSequence)
                    {
                        oldestIndex = i;
                    }
                }
                var oldest = _projectionCache[oldestIndex];
                _projectionCache.RemoveAt(oldestIndex);
                oldest.Release();
            }

            // Hand a query reference to the caller while the cache keeps its own reference.
            created.TryAddRef();
            return created;
        }
    }

    private CachedProjection? TryGetCachedProjectionLocked(CodeGraph graph, string metricFingerprint)
    {
        var existingIndex = _projectionCache.FindIndex(p =>
            ReferenceEquals(p.Graph, graph) &&
            string.Equals(p.MetricFingerprint, metricFingerprint, StringComparison.Ordinal));
        if (existingIndex < 0)
        {
            return null;
        }

        var existing = _projectionCache[existingIndex];
        existing.LastAccessSequence = ++_projectionAccessSequence;
        if (existingIndex != _projectionCache.Count - 1)
        {
            _projectionCache.RemoveAt(existingIndex);
            _projectionCache.Add(existing);
        }

        return existing.TryAddRef() ? existing : null;
    }

    private static bool IsCacheableGraph(CodeGraph graph) =>
        graph.Nodes.Count > 0 ||
        graph.Edges.Count > 0 ||
        graph.Projects.Count > 0 ||
        graph.DiRegistrations.Count > 0 ||
        graph.AnalyzerDiagnostics.Count > 0 ||
        graph.ExternalDependencies.Count > 0;

    private CachedProjection BuildProjection(
        CodeGraph graph,
        List<ICustomMetricCalculator>? extraCalculators,
        string metricFingerprint,
        CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = $"archlens-projection-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ConnectionString;

        var keeper = new SqliteConnection(connectionString);
        try
        {
            keeper.Open();
            CreateSchema(keeper);
            PopulateDatabase(keeper, graph, extraCalculators, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            using var lockCmd = keeper.CreateCommand();
            lockCmd.CommandText = "PRAGMA query_only = ON;";
            lockCmd.ExecuteNonQuery();

            return new CachedProjection(graph, metricFingerprint, connectionString, keeper);
        }
        catch
        {
            keeper.Dispose();
            throw;
        }
    }

    private string ComputeMetricFingerprint(List<ICustomMetricCalculator>? calculators)
    {
        var allCalculators = new List<ICustomMetricCalculator>();
        foreach (var configured in _metricsEngine.CustomCalculators)
        {
            if (configured is not null)
            {
                allCalculators.Add(configured);
            }
        }
        if (calculators is not null)
        {
            foreach (var calculator in calculators)
            {
                if (calculator is not null)
                {
                    allCalculators.Add(calculator);
                }
            }
        }

        if (allCalculators.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(allCalculators.Count);
        foreach (var calculator in allCalculators)
        {
            var stateFingerprint = CalculatorStateFingerprints.GetValue(
                calculator,
                static c => new StrongBox<string>(ComputeCalculatorStateFingerprintSafe((ICustomMetricCalculator)c))).Value;
            parts.Add($"{calculator.GetType().FullName}|{calculator.MetricName}|{calculator.Description}|state={stateFingerprint}");
        }
        return string.Join("\n", parts);
    }

    private static string ComputeCalculatorStateFingerprintSafe(ICustomMetricCalculator calculator)
    {
        try
        {
            return ComputeCalculatorStateFingerprint(calculator);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("query", "Failed to compute custom metric calculator state fingerprint.", ex);
            return $"<unreadable:{calculator.GetType().FullName}>";
        }
    }

    private static string ComputeCalculatorStateFingerprint(ICustomMetricCalculator calculator)
    {
        var type = calculator.GetType();
        var sb = new StringBuilder();
        try
        {
            sb.Append(type.Assembly.GetName().Name)
                .Append('@')
                .Append(type.Assembly.ManifestModule.ModuleVersionId);
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("query", "Failed to read calculator assembly identity.", ex);
            sb.Append(type.Assembly.FullName);
        }

        var fields = new List<FieldInfo>();
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            fields.AddRange(current.GetFields(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        }

        foreach (var field in fields
                     .OrderBy(f => f.DeclaringType?.FullName, StringComparer.Ordinal)
                     .ThenBy(f => f.Name, StringComparer.Ordinal))
        {
            object? value;
            try
            {
                value = field.GetValue(calculator);
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("query", "Failed to read calculator field value.", ex);
                value = "<unreadable>";
            }

            sb.Append('|')
                .Append(field.DeclaringType?.FullName)
                .Append('.')
                .Append(field.Name)
                .Append('=');
            try
            {
                AppendStableValue(sb, value, depth: 0, new HashSet<object>(ReferenceEqualityComparer.Instance));
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("query", "Failed to format calculator field value.", ex);
                sb.Append("<unreadable>");
            }
        }

        return sb.ToString();
    }

    private static void AppendStableValue(
        StringBuilder sb,
        object? value,
        int depth,
        HashSet<object> seen)
    {
        if (value is null)
        {
            sb.Append("null");
            return;
        }

        if (TryAppendSimpleValue(sb, value, depth, seen))
        {
            return;
        }

        if (value is DateTime or DateTimeOffset or TimeSpan or Guid or decimal)
        {
            sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            return;
        }

        AppendComplexValue(sb, value, depth, seen);
    }

    private static bool TryAppendSimpleValue(
        StringBuilder sb,
        object value,
        int depth,
        HashSet<object> seen)
    {
        switch (value)
        {
            case string s:
                AppendQuotedString(sb, s);
                return true;
            case char c:
                sb.Append('\'').Append(c).Append('\'');
                return true;
            case bool b:
                sb.Append(b ? "true" : "false");
                return true;
            case Enum e:
                sb.Append(e.GetType().FullName).Append('.').Append(e);
                return true;
            case Type t:
                sb.Append(t.FullName);
                return true;
            case Delegate d:
                AppendMethodIdentity(sb, d.Method);
                sb.Append("->");
                AppendStableValue(sb, d.Target, depth + 1, seen);
                return true;
            default:
                return false;
        }
    }

    private static void AppendComplexValue(
        StringBuilder sb,
        object value,
        int depth,
        HashSet<object> seen)
    {
        var valueType = value.GetType();
        if (valueType.IsPrimitive || valueType.IsEnum)
        {
            sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            return;
        }

        if (depth >= 32)
        {
            sb.Append(valueType.FullName);
            return;
        }

        if (valueType.IsValueType)
        {
            AppendFields(sb, value, valueType, depth, seen);
            return;
        }

        if (!seen.Add(value))
        {
            sb.Append("<cycle>");
            return;
        }

        try
        {
            if (TryAppendDictionaryValue(sb, value, valueType, depth, seen)) return;
            if (TryAppendEnumerableValue(sb, value, valueType, depth, seen)) return;
            if (TryAppendCustomToString(sb, value, valueType)) return;
            AppendFields(sb, value, valueType, depth, seen);
        }
        finally
        {
            seen.Remove(value);
        }
    }

    private static bool TryAppendDictionaryValue(
        StringBuilder sb,
        object value,
        Type valueType,
        int depth,
        HashSet<object> seen)
    {
        if (value is IDictionary dictionary)
        {
            var dictionaryEntries = new List<(object? Key, object? Value)>();
            var enumerator = dictionary.GetEnumerator();
            while (enumerator.MoveNext())
            {
                dictionaryEntries.Add((enumerator.Key, enumerator.Value));
            }
            AppendDictionary(sb, dictionaryEntries, depth, seen);
            AppendComparerIdentity(sb, value, valueType, depth, seen);
            return true;
        }

        if (!IsReadOnlyDictionary(valueType))
        {
            return false;
        }

        var entries = new List<(object? Key, object? Value)>();
        foreach (var entry in (IEnumerable)value)
        {
            var entryType = entry?.GetType();
            if (entryType is not null &&
                entryType.IsGenericType &&
                entryType.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                entries.Add((
                    entryType.GetProperty("Key")?.GetValue(entry),
                    entryType.GetProperty("Value")?.GetValue(entry)));
            }
        }
        AppendDictionary(sb, entries, depth, seen);
        AppendComparerIdentity(sb, value, valueType, depth, seen);
        return true;
    }

    private static bool TryAppendEnumerableValue(
        StringBuilder sb,
        object value,
        Type valueType,
        int depth,
        HashSet<object> seen)
    {
        if (value is not IEnumerable enumerable)
        {
            return false;
        }

        sb.Append('[');
        var first = true;
        var count = 0;
        foreach (var item in enumerable)
        {
            if (count++ >= 256)
            {
                sb.Append(",<truncated>");
                break;
            }
            if (!first)
            {
                sb.Append(',');
            }
            first = false;
            AppendStableValue(sb, item, depth + 1, seen);
        }
        sb.Append(']');
        AppendComparerIdentity(sb, value, valueType, depth, seen);
        return true;
    }

    private static bool TryAppendCustomToString(StringBuilder sb, object value, Type valueType)
    {
        var toStringMethod = valueType.GetMethod(nameof(ToString), Type.EmptyTypes);
        if (toStringMethod?.DeclaringType is not null &&
            toStringMethod.DeclaringType != typeof(object) &&
            toStringMethod.DeclaringType != typeof(ValueType))
        {
            sb.Append(valueType.FullName)
                .Append(':')
                .Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            return true;
        }
        return false;
    }

    private static void AppendFields(
        StringBuilder sb,
        object value,
        Type valueType,
        int depth,
        HashSet<object> seen)
    {
        sb.Append(valueType.FullName).Append('{');
        var first = true;
        foreach (var field in valueType
                     .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                     .OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            object? fieldValue;
            try
            {
                fieldValue = field.GetValue(value);
            }
            catch (Exception ex)
            {
                ArchLensDiagnostics.Report("query", "Failed to read nested field value.", ex);
                fieldValue = "<unreadable>";
            }
            if (!first)
            {
                sb.Append(',');
            }
            first = false;
            sb.Append(field.Name).Append('=');
            AppendStableValue(sb, fieldValue, depth + 1, seen);
        }
        sb.Append('}');
    }

    private static void AppendMethodIdentity(StringBuilder sb, MethodInfo method)
    {
        sb.Append(method.DeclaringType?.FullName).Append('.').Append(method.Name);
        var genericArguments = method.IsGenericMethod ? method.GetGenericArguments() : [];
        if (genericArguments.Length > 0)
        {
            sb.Append('<');
            for (var i = 0; i < genericArguments.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(genericArguments[i].FullName);
            }
            sb.Append('>');
        }
        sb.Append('(');
        var parameters = method.GetParameters();
        for (var i = 0; i < parameters.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(parameters[i].ParameterType.FullName);
        }
        sb.Append(')');
    }

    private static void AppendComparerIdentity(
        StringBuilder sb,
        object value,
        Type valueType,
        int depth,
        HashSet<object> seen)
    {
        try
        {
            foreach (var propertyName in new[] { "Comparer", "KeyComparer", "ValueComparer" })
            {
                var comparerProperty = valueType.GetProperty(
                    propertyName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (comparerProperty?.GetIndexParameters().Length == 0)
                {
                    sb.Append('|').Append(propertyName).Append('=');
                    AppendStableValue(sb, comparerProperty.GetValue(value), depth + 1, seen);
                }
            }

            foreach (var field in valueType
                         .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .Where(f => f.Name.Contains("comparer", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                sb.Append('|').Append(field.Name).Append('=');
                AppendStableValue(sb, field.GetValue(value), depth + 1, seen);
            }
        }
        catch (Exception ex)
        {
            ArchLensDiagnostics.Report("query", "Failed to read comparer identity.", ex);
            sb.Append("|comparer=<unreadable>");
        }
    }

    private static void AppendQuotedString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append('"');
    }

    private static void AppendDictionary(
        StringBuilder sb,
        IEnumerable<(object? Key, object? Value)> entries,
        int depth,
        HashSet<object> seen)
    {
        var formatted = new List<(string Key, string Value)>();
        foreach (var (key, value) in entries)
        {
            var keySb = new StringBuilder();
            AppendStableValue(keySb, key, depth + 1, seen);
            var valueSb = new StringBuilder();
            AppendStableValue(valueSb, value, depth + 1, seen);
            formatted.Add((keySb.ToString(), valueSb.ToString()));
        }

        formatted.Sort((a, b) =>
        {
            var keyComparison = StringComparer.Ordinal.Compare(a.Key, b.Key);
            return keyComparison != 0 ? keyComparison : StringComparer.Ordinal.Compare(a.Value, b.Value);
        });

        sb.Append('{');
        for (var i = 0; i < formatted.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }
            sb.Append(formatted[i].Key).Append(':').Append(formatted[i].Value);
        }
        sb.Append('}');
    }

    private static bool IsReadOnlyDictionary(Type type) =>
        type.GetInterfaces().Any(i =>
            i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<CachedProjection> toRelease;
        lock (_projectionLock)
        {
            toRelease = new List<CachedProjection>(_projectionCache);
            _projectionCache.Clear();
        }

        foreach (var projection in toRelease)
        {
            projection.Release();
        }
    }

    private sealed class CachedProjection
    {
        private readonly SqliteConnection _keeper;
        private int _refCount = 1;

        public CachedProjection(CodeGraph graph, string metricFingerprint, string connectionString, SqliteConnection keeper)
        {
            Graph = graph;
            MetricFingerprint = metricFingerprint;
            ConnectionString = connectionString;
            _keeper = keeper;
        }

        public CodeGraph Graph { get; }
        public string MetricFingerprint { get; }
        public string ConnectionString { get; }
        public long LastAccessSequence { get; set; }

        public bool TryAddRef()
        {
            while (true)
            {
                var current = Volatile.Read(ref _refCount);
                if (current <= 0)
                {
                    return false;
                }
                if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                try { _keeper.Dispose(); } catch { }
            }
        }
    }

    private static string BuildSchemaHintErrorMessage(string sqliteMessage, string sql)
    {
        var cleanMessage = sqliteMessage.TrimEnd('.');
        var mentionedTables = SchemaTables.Keys
            .Where(t => System.Text.RegularExpressions.Regex.IsMatch(sql, $@"\b{System.Text.RegularExpressions.Regex.Escape(t)}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            .ToList();

        if (cleanMessage.Contains("no such table", StringComparison.OrdinalIgnoreCase) || mentionedTables.Count == 0)
        {
            var tableList = string.Join(", ", SchemaTables.Keys);
            return $"{cleanMessage}. Available tables: {tableList}. Tip: run 'SELECT table_name, column_name, column_type FROM schema_info' (or pass includeSchema: true / --schema).";
        }

        var parts = mentionedTables.Select(t =>
            $"'{t}': [{string.Join(", ", SchemaTables[t].Select(c => c.Column))}]");
        return $"{cleanMessage}. Available columns for {string.Join("; ", parts)}. Tip: query 'SELECT * FROM schema_info' for full schema.";
    }

    public static void ValidateReadOnlySql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            throw new ArgumentException("SQL query cannot be empty.", nameof(sql));
        }

        var tokens = TokenizeSqlOutsideLiterals(sql, out var hasMultipleStatements);
        if (tokens.Count == 0)
        {
            throw new ArgumentException("SQL query contains no executable tokens.", nameof(sql));
        }

        if (hasMultipleStatements)
        {
            throw new InvalidOperationException("Only a single read-only SQL statement is allowed.");
        }

        ValidateFirstSqlToken(tokens[0], sql);
        ValidateForbiddenSqlTokens(tokens);
    }

    private static void ValidateFirstSqlToken(string first, string sql)
    {
        if (!first.Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !first.Equals("WITH", StringComparison.OrdinalIgnoreCase) &&
            !first.Equals("EXPLAIN", StringComparison.OrdinalIgnoreCase))
        {
            if (WriteOrControlStartKeywords.Contains(first))
            {
                throw new InvalidOperationException($"Only read-only SELECT / WITH / EXPLAIN queries are permitted (blocked '{first}').");
            }
            throw new ArgumentException($"Invalid SQL syntax: queries must start with SELECT, WITH, or EXPLAIN (got '{first}'). Did you mean SELECT?", nameof(sql));
        }
    }

    private static void ValidateForbiddenSqlTokens(List<string> tokens)
    {
        for (var idx = 0; idx < tokens.Count; idx++)
        {
            var token = tokens[idx];
            var isAliasAfterAs = idx > 0 && tokens[idx - 1].Equals("AS", StringComparison.OrdinalIgnoreCase);
            if (!isAliasAfterAs && ForbiddenKeywords.Contains(token))
            {
                ThrowForbiddenKeyword(token);
            }

            if (token.StartsWith("pragma_", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"PRAGMA table-valued function '{token}' is forbidden in read-only queries. Query 'SELECT * FROM schema_info' or pass includeSchema: true (CLI: --schema) to inspect tables and columns.");
            }

            if (ForbiddenFunctions.Contains(token))
            {
                throw new InvalidOperationException($"Forbidden SQL function '{token}' in read-only query.");
            }
        }
    }

    private static void ThrowForbiddenKeyword(string token)
    {
        if (token.Equals("PRAGMA", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "PRAGMA is forbidden in read-only queries. Query 'SELECT * FROM schema_info' or pass includeSchema: true (CLI: --schema) to inspect tables and columns.");
        }
        throw new InvalidOperationException($"Forbidden SQL keyword '{token}' in read-only query.");
    }

    private static List<string> TokenizeSqlOutsideLiterals(string sql, out bool hasMultipleStatements)
    {
        var tokens = new List<string>();
        hasMultipleStatements = false;
        var sawSemicolon = false;
        var i = 0;

        while (i < sql.Length)
        {
            var ch = sql[i];

            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (TryConsumeSqlComment(sql, ref i, out var commentError))
            {
                if (commentError is not null)
                {
                    throw new InvalidOperationException(commentError);
                }
                continue;
            }

            if (TryConsumeQuotedSqlToken(sql, ch, ref i))
            {
                if (sawSemicolon) hasMultipleStatements = true;
                continue;
            }

            if (ch == ';')
            {
                sawSemicolon = true;
                i++;
                continue;
            }

            if (sawSemicolon)
            {
                hasMultipleStatements = true;
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                var start = i;
                i = ReadSqlIdentifierEnd(sql, i);
                tokens.Add(sql[start..i]);
                continue;
            }

            i++;
        }

        return tokens;
    }

    private static bool TryConsumeSqlComment(string sql, ref int i, out string? errorMessage)
    {
        errorMessage = null;
        if (IsLineCommentStart(sql, i))
        {
            i = SkipLineComment(sql, i);
            return true;
        }

        if (!IsBlockCommentStart(sql, i))
        {
            return false;
        }

        i += 2;
        var closed = false;
        while (i + 1 < sql.Length)
        {
            if (sql[i] == '*' && sql[i + 1] == '/')
            {
                i += 2;
                closed = true;
                break;
            }
            i++;
        }
        if (!closed)
        {
            errorMessage = "Unterminated block comment in SQL query.";
        }
        return true;
    }

    private static bool TryConsumeQuotedSqlToken(string sql, char ch, ref int i)
    {
        switch (ch)
        {
            case '\'':
            case '"':
            case '`':
                i = ConsumeQuoted(sql, i, ch);
                return true;
            case '[':
                i = ConsumeBracketQuotedIdentifier(sql, i);
                return true;
            default:
                return false;
        }
    }

    private static int ConsumeBracketQuotedIdentifier(string sql, int start)
    {
        var i = start + 1;
        var closed = false;
        while (i < sql.Length)
        {
            if (sql[i] == ']')
            {
                i++;
                closed = true;
                break;
            }
            i++;
        }
        if (!closed)
        {
            throw new InvalidOperationException("Unterminated bracket-quoted identifier in SQL query.");
        }
        return i;
    }

    private static int ReadSqlIdentifierEnd(string sql, int start)
    {
        var i = start + 1;
        while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_'))
        {
            i++;
        }
        return i;
    }

    private static int ConsumeQuoted(string sql, int start, char quote)
    {
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == quote)
            {
                if (i + 1 < sql.Length && sql[i + 1] == quote)
                {
                    i += 2;
                    continue;
                }
                return i + 1;
            }
            i++;
        }

        throw new InvalidOperationException($"Unterminated quoted literal/identifier ({quote}) in SQL query.");
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE nodes (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                full_name TEXT NOT NULL,
                kind TEXT NOT NULL COLLATE NOCASE,
                project_name TEXT NOT NULL,
                namespace TEXT,
                type_kind TEXT COLLATE NOCASE,
                accessibility TEXT NOT NULL COLLATE NOCASE,
                is_abstract INTEGER NOT NULL,
                is_static INTEGER NOT NULL,
                file_path TEXT,
                line INTEGER,
                line_count INTEGER NOT NULL,
                cyclomatic_complexity INTEGER NOT NULL,
                cognitive_complexity INTEGER NOT NULL,
                lcom4 INTEGER NOT NULL,
                constructor_params INTEGER NOT NULL,
                member_count INTEGER NOT NULL,
                containing_type_id TEXT
            );

            CREATE TABLE edges (
                from_id TEXT NOT NULL,
                to_id TEXT NOT NULL,
                kind TEXT NOT NULL COLLATE NOCASE,
                weight INTEGER NOT NULL,
                file_path TEXT,
                line INTEGER
            );

            CREATE TABLE metrics (
                node_id TEXT NOT NULL,
                name TEXT NOT NULL,
                kind TEXT NOT NULL COLLATE NOCASE,
                afferent_coupling INTEGER NOT NULL,
                efferent_coupling INTEGER NOT NULL,
                instability REAL NOT NULL,
                abstractness REAL,
                distance_from_main_sequence REAL,
                cyclomatic_complexity INTEGER NOT NULL,
                max_method_complexity INTEGER NOT NULL,
                cognitive_complexity INTEGER NOT NULL,
                max_method_cognitive_complexity INTEGER NOT NULL,
                lcom4 INTEGER NOT NULL,
                line_count INTEGER NOT NULL,
                constructor_params INTEGER NOT NULL
            );

            CREATE TABLE projects (
                name TEXT NOT NULL,
                file_path TEXT NOT NULL,
                target_framework TEXT,
                type_count INTEGER NOT NULL,
                document_count INTEGER NOT NULL
            );

            CREATE TABLE di_registrations (
                service_type_id TEXT NOT NULL,
                implementation_type_id TEXT NOT NULL,
                lifetime TEXT NOT NULL COLLATE NOCASE,
                service_key TEXT,
                registered_by_type_id TEXT,
                project_name TEXT,
                file_path TEXT,
                line INTEGER
            );

            CREATE TABLE analyzer_diagnostics (
                id TEXT NOT NULL,
                title TEXT NOT NULL,
                category TEXT NOT NULL COLLATE NOCASE,
                severity TEXT NOT NULL COLLATE NOCASE,
                message TEXT NOT NULL,
                project_name TEXT,
                file_path TEXT,
                line INTEGER
            );

            CREATE TABLE custom_metrics (
                node_id TEXT NOT NULL,
                metric_name TEXT NOT NULL,
                value REAL NOT NULL
            );

            CREATE TABLE schema_info (
                table_name TEXT NOT NULL,
                column_name TEXT NOT NULL,
                column_type TEXT NOT NULL
            );

            CREATE INDEX idx_nodes_kind_proj ON nodes(kind, project_name);
            CREATE INDEX idx_nodes_ns ON nodes(namespace);
            CREATE INDEX idx_edges_from ON edges(from_id);
            CREATE INDEX idx_edges_to ON edges(to_id);
            CREATE INDEX idx_edges_kind ON edges(kind);
            CREATE INDEX idx_metrics_kind_node ON metrics(kind, node_id);
            CREATE INDEX idx_custom_metrics_name_node ON custom_metrics(metric_name, node_id);
            """;
        cmd.ExecuteNonQuery();

        using var schemaCmd = conn.CreateCommand();
        schemaCmd.CommandText = "INSERT INTO schema_info VALUES ($tbl, $col, $type);";
        var pTbl = schemaCmd.Parameters.Add("$tbl", SqliteType.Text);
        var pCol = schemaCmd.Parameters.Add("$col", SqliteType.Text);
        var pType = schemaCmd.Parameters.Add("$type", SqliteType.Text);
        foreach (var (tableName, cols) in SchemaTables)
        {
            foreach (var (colName, colType) in cols)
            {
                pTbl.Value = tableName;
                pCol.Value = colName;
                pType.Value = colType;
                schemaCmd.ExecuteNonQuery();
            }
        }
    }

    private void PopulateDatabase(
        SqliteConnection conn,
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators,
        CancellationToken cancellationToken)
    {
        using var tx = conn.BeginTransaction();

        cancellationToken.ThrowIfCancellationRequested();
        InsertNodes(conn, tx, graph);
        cancellationToken.ThrowIfCancellationRequested();
        InsertEdges(conn, tx, graph);
        cancellationToken.ThrowIfCancellationRequested();
        InsertProjects(conn, tx, graph);
        cancellationToken.ThrowIfCancellationRequested();
        InsertMetricsAndCustomMetrics(conn, tx, graph, extraMetricCalculators);
        cancellationToken.ThrowIfCancellationRequested();
        InsertDiRegistrations(conn, tx, graph);
        cancellationToken.ThrowIfCancellationRequested();
        InsertAnalyzerDiagnostics(conn, tx, graph);

        tx.Commit();
    }

    private static void InsertNodes(SqliteConnection conn, SqliteTransaction tx, CodeGraph graph)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO nodes VALUES (
                $id, $name, $full, $kind, $proj, $ns, $tk, $acc,
                $abs, $stat, $fp, $line, $lc, $cc, $cog, $lcom, $ctor, $mem, $ct
            );
            """;

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pFull = cmd.Parameters.Add("$full", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pProj = cmd.Parameters.Add("$proj", SqliteType.Text);
        var pNs = cmd.Parameters.Add("$ns", SqliteType.Text);
        var pTk = cmd.Parameters.Add("$tk", SqliteType.Text);
        var pAcc = cmd.Parameters.Add("$acc", SqliteType.Text);
        var pAbs = cmd.Parameters.Add("$abs", SqliteType.Integer);
        var pStat = cmd.Parameters.Add("$stat", SqliteType.Integer);
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);
        var pLc = cmd.Parameters.Add("$lc", SqliteType.Integer);
        var pCc = cmd.Parameters.Add("$cc", SqliteType.Integer);
        var pCog = cmd.Parameters.Add("$cog", SqliteType.Integer);
        var pLcom = cmd.Parameters.Add("$lcom", SqliteType.Integer);
        var pCtor = cmd.Parameters.Add("$ctor", SqliteType.Integer);
        var pMem = cmd.Parameters.Add("$mem", SqliteType.Integer);
        var pCt = cmd.Parameters.Add("$ct", SqliteType.Text);

        foreach (var n in graph.Nodes)
        {
            pId.Value = n.Id;
            pName.Value = n.Name;
            pFull.Value = n.FullName;
            pKind.Value = n.Kind.ToString();
            pProj.Value = n.ProjectName;
            pNs.Value = (object?)n.Namespace ?? DBNull.Value;
            pTk.Value = (object?)n.TypeKind?.ToString() ?? DBNull.Value;
            pAcc.Value = n.Accessibility.ToString();
            pAbs.Value = n.IsAbstract ? 1 : 0;
            pStat.Value = n.IsStatic ? 1 : 0;
            pFp.Value = (object?)n.Location?.FilePath ?? DBNull.Value;
            pLine.Value = (object?)n.Location?.Line ?? DBNull.Value;
            pLc.Value = n.LineCount;
            pCc.Value = n.CyclomaticComplexity;
            pCog.Value = n.CognitiveComplexity;
            pLcom.Value = n.Lcom4;
            pCtor.Value = n.ConstructorParameterCount;
            pMem.Value = n.MemberCount;
            pCt.Value = (object?)n.ContainingTypeId ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertEdges(SqliteConnection conn, SqliteTransaction tx, CodeGraph graph)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO edges VALUES ($from, $to, $kind, $w, $fp, $line);";

        var pFrom = cmd.Parameters.Add("$from", SqliteType.Text);
        var pTo = cmd.Parameters.Add("$to", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);

        foreach (var e in graph.Edges)
        {
            pFrom.Value = e.FromId;
            pTo.Value = e.ToId;
            pKind.Value = e.Kind.ToString();
            pW.Value = e.Weight;
            pFp.Value = (object?)e.Location?.FilePath ?? DBNull.Value;
            pLine.Value = (object?)e.Location?.Line ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertProjects(SqliteConnection conn, SqliteTransaction tx, CodeGraph graph)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO projects VALUES ($name, $fp, $tfm, $tc, $dc);";

        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
        var pTfm = cmd.Parameters.Add("$tfm", SqliteType.Text);
        var pTc = cmd.Parameters.Add("$tc", SqliteType.Integer);
        var pDc = cmd.Parameters.Add("$dc", SqliteType.Integer);

        foreach (var p in graph.Projects)
        {
            pName.Value = p.Name;
            pFp.Value = p.FilePath;
            pTfm.Value = (object?)p.TargetFramework ?? DBNull.Value;
            pTc.Value = p.TypeCount;
            pDc.Value = p.DocumentCount;
            cmd.ExecuteNonQuery();
        }
    }

    private void InsertMetricsAndCustomMetrics(
        SqliteConnection conn,
        SqliteTransaction tx,
        CodeGraph graph,
        IEnumerable<ICustomMetricCalculator>? extraMetricCalculators)
    {
        var extraList = extraMetricCalculators?.ToList();
        var typeMetrics = _metricsEngine.CalculateTypeMetrics(graph, extraList);
        var nsMetrics = _metricsEngine.CalculateNamespaceMetrics(graph, extraList);
        var methodMetrics = _metricsEngine.CalculateMethodMetrics(graph, extraList);

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO metrics VALUES (
                $id, $name, $kind, $ca, $ce, $inst, $abs, $dist,
                $cc, $maxCc, $cog, $maxCog, $lcom, $loc, $ctor
            );
            """;

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pName = cmd.Parameters.Add("$name", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pCa = cmd.Parameters.Add("$ca", SqliteType.Integer);
        var pCe = cmd.Parameters.Add("$ce", SqliteType.Integer);
        var pInst = cmd.Parameters.Add("$inst", SqliteType.Real);
        var pAbs = cmd.Parameters.Add("$abs", SqliteType.Real);
        var pDist = cmd.Parameters.Add("$dist", SqliteType.Real);
        var pCc = cmd.Parameters.Add("$cc", SqliteType.Integer);
        var pMaxCc = cmd.Parameters.Add("$maxCc", SqliteType.Integer);
        var pCog = cmd.Parameters.Add("$cog", SqliteType.Integer);
        var pMaxCog = cmd.Parameters.Add("$maxCog", SqliteType.Integer);
        var pLcom = cmd.Parameters.Add("$lcom", SqliteType.Integer);
        var pLoc = cmd.Parameters.Add("$loc", SqliteType.Integer);
        var pCtor = cmd.Parameters.Add("$ctor", SqliteType.Integer);

        foreach (var m in typeMetrics.Values.Concat(nsMetrics.Values).Concat(methodMetrics.Values))
        {
            pId.Value = m.NodeId;
            pName.Value = m.Name;
            pKind.Value = m.Kind.ToString();
            pCa.Value = m.AfferentCoupling;
            pCe.Value = m.EfferentCoupling;
            pInst.Value = m.Instability;
            pAbs.Value = (object?)m.Abstractness ?? DBNull.Value;
            pDist.Value = (object?)m.DistanceFromMainSequence ?? DBNull.Value;
            pCc.Value = m.CyclomaticComplexity;
            pMaxCc.Value = m.MaxMethodComplexity;
            pCog.Value = m.CognitiveComplexity;
            pMaxCog.Value = m.MaxMethodCognitiveComplexity;
            pLcom.Value = m.Lcom4;
            pLoc.Value = m.LineCount;
            pCtor.Value = m.ConstructorParameterCount;
            cmd.ExecuteNonQuery();
        }

        // Insert custom metrics across ALL node kinds (Type, Method, Namespace, Project), filtering out NaN
        var allCustom = _metricsEngine.CalculateCustomMetrics(graph, extraList);
        if (allCustom.Count == 0)
        {
            return;
        }

        using var cmCmd = conn.CreateCommand();
        cmCmd.Transaction = tx;
        cmCmd.CommandText = "INSERT INTO custom_metrics VALUES ($nid, $mname, $val);";
        var cmNode = cmCmd.Parameters.Add("$nid", SqliteType.Text);
        var cmName = cmCmd.Parameters.Add("$mname", SqliteType.Text);
        var cmVal = cmCmd.Parameters.Add("$val", SqliteType.Real);

        foreach (var (metricName, values) in allCustom)
        {
            foreach (var (nodeId, val) in values)
            {
                if (double.IsNaN(val))
                {
                    continue;
                }

                cmNode.Value = nodeId;
                cmName.Value = metricName;
                cmVal.Value = val;
                cmCmd.ExecuteNonQuery();
            }
        }
    }

    private static void InsertDiRegistrations(SqliteConnection conn, SqliteTransaction tx, CodeGraph graph)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO di_registrations VALUES ($svc, $impl, $life, $key, $regBy, $proj, $fp, $line);";
        var pSvc = cmd.Parameters.Add("$svc", SqliteType.Text);
        var pImpl = cmd.Parameters.Add("$impl", SqliteType.Text);
        var pLife = cmd.Parameters.Add("$life", SqliteType.Text);
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pRegBy = cmd.Parameters.Add("$regBy", SqliteType.Text);
        var pProj = cmd.Parameters.Add("$proj", SqliteType.Text);
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);

        foreach (var r in graph.DiRegistrations)
        {
            pSvc.Value = r.ServiceTypeId;
            pImpl.Value = r.ImplementationTypeId;
            pLife.Value = r.Lifetime.ToString();
            pKey.Value = (object?)r.ServiceKey ?? DBNull.Value;
            pRegBy.Value = (object?)r.RegisteredByTypeId ?? DBNull.Value;
            pProj.Value = (object?)r.ProjectName ?? DBNull.Value;
            pFp.Value = (object?)r.Location?.FilePath ?? DBNull.Value;
            pLine.Value = (object?)r.Location?.Line ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }

    private static void InsertAnalyzerDiagnostics(SqliteConnection conn, SqliteTransaction tx, CodeGraph graph)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO analyzer_diagnostics VALUES ($id, $title, $cat, $sev, $msg, $proj, $fp, $line);";
        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
        var pCat = cmd.Parameters.Add("$cat", SqliteType.Text);
        var pSev = cmd.Parameters.Add("$sev", SqliteType.Text);
        var pMsg = cmd.Parameters.Add("$msg", SqliteType.Text);
        var pProj = cmd.Parameters.Add("$proj", SqliteType.Text);
        var pFp = cmd.Parameters.Add("$fp", SqliteType.Text);
        var pLine = cmd.Parameters.Add("$line", SqliteType.Integer);

        foreach (var d in graph.AnalyzerDiagnostics)
        {
            pId.Value = d.Id;
            pTitle.Value = d.Title;
            pCat.Value = d.Category;
            pSev.Value = d.Severity.ToString();
            pMsg.Value = d.Message;
            pProj.Value = (object?)d.ProjectName ?? DBNull.Value;
            pFp.Value = (object?)d.Location?.FilePath ?? DBNull.Value;
            pLine.Value = (object?)d.Location?.Line ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
    }
}

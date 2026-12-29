using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Data.Sqlite;

namespace AutoProdScripts.Core.Ai;

public enum AiCallStatus
{
    /// <summary>Вызов начат; если таким и остался — приложение закрылось раньше ответа.</summary>
    Started,
    Ok,
    Denied,
    Error,
    Cancelled
}

/// <summary>Что известно до вызова. Строку поиска и SQL хранилище очищает само.</summary>
/// <param name="ConnectionId">null — подключение не разрешено: чужие имена и текст модели не пишем.</param>
public sealed record AiCallStart(
    string Tool, long PolicyVersion, Guid? ConnectionId = null, string? Database = null, string? Search = null, string? Sql = null);

public sealed record AiCallEnd(AiCallStatus Status, int? Rows, bool Truncated, long DurationMs, int? ErrorNumber);

public sealed record AiCallRecord(
    long Id,
    AiCallSource Source,
    int Number,
    DateTimeOffset StartedAt,
    string Tool,
    Guid? ConnectionId,
    string? Database,
    string? Search,
    string? Sql,
    int? SqlLength,
    AiCallStatus Status,
    int? Rows,
    bool Truncated,
    long? DurationMs,
    int? ErrorNumber,
    long PolicyVersion);

/// <summary>
/// История вызовов в SQLite. Результаты, значения, адреса, логины и пароли сюда не передаются.
/// Соединение одно и держится открытым: пока оно есть, файлы -wal и -shm не пересоздаются и сохраняют свои права.
/// </summary>
public sealed class AiHistoryStore : IDisposable
{
    public const int SchemaVersion = 1;

    // Обновление до версии i+1 — элемент i. Уже выпущенные элементы не менять, только дописывать новые.
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE sessions (
            id TEXT NOT NULL PRIMARY KEY,
            source TEXT NOT NULL,
            started_at INTEGER NOT NULL
        );
        CREATE TABLE calls (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            session_id TEXT NOT NULL REFERENCES sessions(id),
            number INTEGER NOT NULL,
            started_at INTEGER NOT NULL,
            tool TEXT NOT NULL,
            connection_id TEXT,
            database_name TEXT,
            search_text TEXT,
            sql_text TEXT,
            sql_length INTEGER,
            status TEXT NOT NULL,
            row_count INTEGER,
            truncated INTEGER NOT NULL DEFAULT 0,
            duration_ms INTEGER,
            error_number INTEGER,
            policy_version INTEGER NOT NULL,
            UNIQUE (session_id, number)
        );
        """
    ];

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private SqliteConnection? _connection;
    private bool _disposed;

    /// <param name="path">Полный путь к ai-history.db. Файл создаётся при первом вызове.</param>
    public AiHistoryStore(string path, TimeProvider? time = null)
    {
        _path = Path.GetFullPath(path);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Записать начало вызова. Исключение означает, что вызов выполнять нельзя.</summary>
    /// <returns>Номер записи для <see cref="Complete"/>.</returns>
    public long Begin(AiCallContext context, AiCallStart call)
    {
        var sql = call.Sql is null ? null : AiSqlSanitizer.Sanitize(call.Sql);
        var search = call.Search is null ? null : AiPersonalFormats.Replace(call.Search);
        lock (_gate)
        {
            var connection = Open();
            // Сразу с блокировкой записи: два процесса не получат один номер.
            using var transaction = connection.BeginTransaction(deferred: false);
            var session = Key(context.SessionId);
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            Execute(connection, transaction,
                "INSERT OR IGNORE INTO sessions (id, source, started_at) VALUES ($id, $source, $now)",
                ("$id", session), ("$source", context.Source.ToString()), ("$now", now));

            using var command = Command(connection, transaction, """
                INSERT INTO calls (session_id, number, started_at, tool, connection_id, database_name, search_text,
                                   sql_text, sql_length, status, policy_version)
                SELECT s.id, (SELECT COALESCE(MAX(c.number), 0) + 1 FROM calls AS c WHERE c.session_id = s.id),
                       $now, $tool, $connection, $database, $search, $sql, $length, $status, $policy
                FROM sessions AS s WHERE s.id = $id AND s.source = $source
                RETURNING id;
                """,
                ("$id", session), ("$source", context.Source.ToString()), ("$now", now), ("$tool", call.Tool),
                ("$connection", call.ConnectionId is { } id ? Key(id) : null), ("$database", call.Database),
                ("$search", search), ("$sql", sql?.Text), ("$length", sql?.Length),
                ("$status", AiCallStatus.Started.ToString()), ("$policy", call.PolicyVersion));
            var record = command.ExecuteScalar() as long?
                         ?? throw new InvalidOperationException("Сессия уже принадлежит другому источнику.");
            transaction.Commit();
            return record;
        }
    }

    public void Complete(long id, AiCallEnd end)
    {
        lock (_gate)
        {
            Execute(Open(), null, """
                UPDATE calls SET status = $status, row_count = $rows, truncated = $truncated,
                                 duration_ms = $duration, error_number = $error
                WHERE id = $id;
                """,
                ("$id", id), ("$status", end.Status.ToString()), ("$rows", end.Rows), ("$truncated", end.Truncated ? 1 : 0),
                ("$duration", end.DurationMs), ("$error", end.ErrorNumber));
        }
    }

    /// <summary>Вызовы одной сессии по порядку.</summary>
    public IReadOnlyList<AiCallRecord> Calls(Guid sessionId)
    {
        lock (_gate)
        {
            using var command = Command(Open(), null, """
                SELECT c.id, s.source, c.number, c.started_at, c.tool, c.connection_id, c.database_name, c.search_text,
                       c.sql_text, c.sql_length, c.status, c.row_count, c.truncated, c.duration_ms, c.error_number, c.policy_version
                FROM calls AS c JOIN sessions AS s ON s.id = c.session_id
                WHERE c.session_id = $id ORDER BY c.number;
                """, ("$id", Key(sessionId)));
            using var r = command.ExecuteReader();
            var result = new List<AiCallRecord>();
            while (r.Read())
            {
                string? Text(int i) => r.IsDBNull(i) ? null : r.GetString(i);
                int? Number(int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
                result.Add(new AiCallRecord(
                    r.GetInt64(0), Enum.Parse<AiCallSource>(r.GetString(1)), r.GetInt32(2),
                    DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)), r.GetString(4),
                    Text(5) is { } id ? Guid.Parse(id) : null, Text(6), Text(7), Text(8), Number(9),
                    Enum.Parse<AiCallStatus>(r.GetString(10)), Number(11), r.GetInt32(12) != 0,
                    r.IsDBNull(13) ? null : r.GetInt64(13), Number(14), r.GetInt64(15)));
            }

            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _connection?.Dispose();
            _connection = null;
        }
    }

    // После неудачи следующий вызов пробует открыть снова.
    private SqliteConnection Open()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection is not null)
            return _connection;

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (OperatingSystem.IsWindows())
            CreateRestricted(_path);

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ConnectionString);
        try
        {
            connection.Open();
            // До любых изменений: файл более новой версии трогать нельзя.
            CheckVersion(ReadVersion(connection, null));
            using (var wal = Command(connection, null, "PRAGMA journal_mode = WAL;"))
            {
                if (wal.ExecuteScalar() as string != "wal")
                    throw new InvalidOperationException("Не удалось включить журнал WAL для истории ИИ.");
            }

            Migrate(connection);
            if (OperatingSystem.IsWindows())
            {
                foreach (var file in new[] { _path + "-wal", _path + "-shm" }.Where(File.Exists))
                    Restrict(file);
            }

            return _connection = connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Migrate(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: false);
        // Повторно под блокировкой: другой процесс мог обновить схему раньше.
        var version = ReadVersion(connection, transaction);
        CheckVersion(version);
        for (var i = version; i < SchemaVersion; i++)
            Execute(connection, transaction, Migrations[i]);
        if (version < SchemaVersion)
            Execute(connection, transaction, $"PRAGMA user_version = {SchemaVersion};");
        transaction.Commit();
    }

    private static int ReadVersion(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, "PRAGMA user_version;");
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void CheckVersion(int version)
    {
        if (version is < 0 or > SchemaVersion)
            throw new InvalidDataException("История ИИ создана более новой версией приложения.");
    }

    [SupportedOSPlatform("windows")]
    private static void CreateRestricted(string path)
    {
        try
        {
            // Права задаются при создании, а не после: файл ни мгновения не доступен другим.
            new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.ReadWrite | FileShare.Delete,
                4096, FileOptions.None, OwnerOnly()).Dispose();
        }
        catch (IOException) when (File.Exists(path))
        {
            Restrict(path);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Restrict(string path) => new FileInfo(path).SetAccessControl(OwnerOnly());

    [SupportedOSPlatform("windows")]
    private static FileSecurity OwnerOnly()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var identity = WindowsIdentity.GetCurrent();
        foreach (var sid in new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    private static string Key(Guid id) => id.ToString("N");

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}

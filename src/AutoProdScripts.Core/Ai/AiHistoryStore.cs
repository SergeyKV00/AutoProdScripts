using System.Text.Encodings.Web;
using System.Text.Json;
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
    string Tool, long PolicyVersion, Guid? ConnectionId = null, string? Database = null, string? Search = null, string? Sql = null)
{
    public IReadOnlyList<AiCallParameter> Parameters { get; init; } = [];
}

/// <summary>Параметр запроса без значения.</summary>
public sealed record AiCallParameter(string Name, string Type, bool IsNull);

public sealed record AiCallEnd(AiCallStatus Status, int? Rows, bool Truncated, long DurationMs, int? ErrorNumber)
{
    /// <summary>Код отказа.</summary>
    public string? Code { get; init; }

    /// <summary>Сработавший лимит, в том числе обрезавший ответ.</summary>
    public string? Limit { get; init; }

    public int? RemainingQueries { get; init; }

    /// <summary>Итог подтверждения; null — оно не требовалось или до него не дошло.</summary>
    public AiConfirmAnswer? Confirmation { get; init; }

    /// <summary>Защищённые колонки в условиях запроса.</summary>
    public IReadOnlyList<string> ConditionColumns { get; init; } = [];

    public IReadOnlyList<AiMaskedColumn> Columns { get; init; } = [];
}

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
    long PolicyVersion)
{
    public string? Code { get; init; }
    public string? Limit { get; init; }
    public int? RemainingQueries { get; init; }
    public AiConfirmAnswer? Confirmation { get; init; }
    public IReadOnlyList<string> ConditionColumns { get; init; } = [];
    public IReadOnlyList<AiCallParameter> Parameters { get; init; } = [];
    public Guid SessionId { get; init; }

    /// <summary>Программа, которая вызвала инструмент через MCP.</summary>
    public string? Client { get; init; }
}

/// <summary>Что показать в окне истории; null — без отбора.</summary>
/// <param name="Text">Часть SQL, строки поиска, имени инструмента или базы.</param>
public sealed record AiHistoryFilter(
    AiCallSource? Source = null, Guid? ConnectionId = null, AiCallStatus? Status = null, string? Text = null, Guid? SessionId = null);

/// <summary>Колонка, в значениях которой нашлись личные данные.</summary>
public sealed record LearnedColumn(ColumnOrigin Origin, AiColumnCategory Category, PersonalKind Kind, string Rule);

/// <summary>
/// История вызовов в SQLite; диалоги в том же файле ведёт <see cref="ChatStore"/>. Значения, адреса, логины и пароли сюда не передаются.
/// Соединение одно и держится открытым: пока оно есть, файлы -wal и -shm не пересоздаются и сохраняют свои права.
/// </summary>
public sealed class AiHistoryStore : IDisposable
{
    public const int SchemaVersion = 5;

    /// <summary>Сколько дней хранятся вызовы и диалоги, если не выбран другой срок.</summary>
    public const int DefaultKeepDays = 90;
    public const int MaxKeepDays = 365;

    private const int MaxClientText = 100;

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
        """,
        """
        CREATE TABLE learned_columns (
            connection_id TEXT NOT NULL,
            database_name TEXT NOT NULL COLLATE NOCASE,
            schema_name TEXT NOT NULL COLLATE NOCASE,
            table_name TEXT NOT NULL COLLATE NOCASE,
            column_name TEXT NOT NULL COLLATE NOCASE,
            category TEXT NOT NULL,
            kind TEXT NOT NULL,
            rule TEXT NOT NULL,
            learned_at INTEGER NOT NULL,
            PRIMARY KEY (connection_id, database_name, schema_name, table_name, column_name, rule)
        );
        CREATE TABLE settings (
            name TEXT NOT NULL PRIMARY KEY,
            value TEXT NOT NULL
        );
        """,
        """
        ALTER TABLE calls ADD COLUMN remaining_queries INTEGER;
        ALTER TABLE calls ADD COLUMN limit_name TEXT;
        ALTER TABLE calls ADD COLUMN code TEXT;
        ALTER TABLE calls ADD COLUMN condition_columns TEXT;
        ALTER TABLE calls ADD COLUMN confirmation TEXT;
        ALTER TABLE calls ADD COLUMN parameters TEXT;
        CREATE INDEX calls_started ON calls (started_at);
        CREATE TABLE call_columns (
            call_id INTEGER NOT NULL REFERENCES calls(id) ON DELETE CASCADE,
            position INTEGER NOT NULL,
            name TEXT NOT NULL,
            sources TEXT NOT NULL,
            category TEXT NOT NULL,
            rule TEXT NOT NULL,
            confidence TEXT NOT NULL,
            action TEXT NOT NULL,
            exception_applied INTEGER NOT NULL,
            PRIMARY KEY (call_id, position)
        );
        CREATE TABLE rate_events (
            connection_id TEXT NOT NULL,
            at INTEGER NOT NULL
        );
        CREATE INDEX rate_events_connection ON rate_events (connection_id, at);
        CREATE TABLE session_usage (
            session_id TEXT NOT NULL PRIMARY KEY,
            queries INTEGER NOT NULL,
            bytes INTEGER NOT NULL,
            used_at INTEGER NOT NULL
        );
        """,
        """
        ALTER TABLE sessions ADD COLUMN client_name TEXT;
        ALTER TABLE sessions ADD COLUMN client_version TEXT;
        """,
        """
        CREATE TABLE chats (
            id TEXT NOT NULL PRIMARY KEY,
            title TEXT NOT NULL,
            connection_id TEXT,
            database_name TEXT,
            provider_id TEXT,
            model TEXT,
            created_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL,
            messages INTEGER NOT NULL DEFAULT 0,
            input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX chats_updated ON chats (updated_at);
        CREATE TABLE chat_messages (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            chat_id TEXT NOT NULL REFERENCES chats(id) ON DELETE CASCADE,
            number INTEGER NOT NULL,
            author TEXT NOT NULL,
            text TEXT NOT NULL,
            state TEXT NOT NULL,
            provider_id TEXT,
            model TEXT,
            input_tokens INTEGER,
            output_tokens INTEGER,
            replacements INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL,
            UNIQUE (chat_id, number)
        );
        CREATE TABLE chat_results (
            message_id INTEGER NOT NULL REFERENCES chat_messages(id) ON DELETE CASCADE,
            position INTEGER NOT NULL,
            provider_call TEXT NOT NULL,
            tool TEXT NOT NULL,
            arguments TEXT NOT NULL,
            result TEXT,
            call_id INTEGER REFERENCES calls(id) ON DELETE SET NULL,
            PRIMARY KEY (message_id, position)
        );
        CREATE INDEX chat_results_call ON chat_results (call_id);
        """
    ];

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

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
                                   sql_text, sql_length, status, policy_version, parameters)
                SELECT s.id, (SELECT COALESCE(MAX(c.number), 0) + 1 FROM calls AS c WHERE c.session_id = s.id),
                       $now, $tool, $connection, $database, $search, $sql, $length, $status, $policy, $parameters
                FROM sessions AS s WHERE s.id = $id AND s.source = $source
                RETURNING id;
                """,
                ("$id", session), ("$source", context.Source.ToString()), ("$now", now), ("$tool", call.Tool),
                ("$connection", call.ConnectionId is { } id ? Key(id) : null), ("$database", call.Database),
                ("$search", search), ("$sql", sql?.Text), ("$length", sql?.Length),
                ("$status", AiCallStatus.Started.ToString()), ("$policy", call.PolicyVersion),
                ("$parameters", call.Parameters.Count == 0 ? null : JsonSerializer.Serialize(
                    call.Parameters.Select(p => p with { Name = AiPersonalFormats.Replace(p.Name) }), Json)));
            var record = command.ExecuteScalar() as long?
                         ?? throw new InvalidOperationException("Сессия уже принадлежит другому источнику.");
            transaction.Commit();
            return record;
        }
    }

    /// <summary>Записать программу, которая вызывает инструменты. Её имя приходит извне, поэтому проверяется.</summary>
    public void SaveClient(AiCallContext context, string? name, string? version) => Write(db =>
    {
        db.Execute("""
            INSERT INTO sessions (id, source, started_at, client_name, client_version) VALUES ($id, $source, $now, $name, $version)
            ON CONFLICT (id) DO UPDATE SET client_name = $name, client_version = $version WHERE source = $source;
            """,
            ("$id", Key(context.SessionId)), ("$source", context.Source.ToString()),
            ("$now", _time.GetUtcNow().ToUnixTimeMilliseconds()), ("$name", ClientText(name)), ("$version", ClientText(version)));
        return 0;
    });

    private static string? ClientText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (text.Length > MaxClientText || text.Any(char.IsControl) || AiPersonalFormats.IsMatch(text) || PersonalDataPatterns.Find(text).Any())
            return "<скрыто>";
        return text;
    }

    public (string? Name, string? Version) Client(Guid sessionId) => Write(db => db.Read(
        "SELECT client_name, client_version FROM sessions WHERE id = $id;",
        r => (r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)), ("$id", Key(sessionId))).FirstOrDefault());

    public void Complete(long id, AiCallEnd end) => Write(db =>
    {
        db.Execute("""
            UPDATE calls SET status = $status, row_count = $rows, truncated = $truncated,
                             duration_ms = $duration, error_number = $error, code = $code, limit_name = $limit,
                             remaining_queries = $remaining, confirmation = $confirmation, condition_columns = $conditions
            WHERE id = $id;
            """,
            ("$id", id), ("$status", end.Status.ToString()), ("$rows", end.Rows), ("$truncated", end.Truncated ? 1 : 0),
            ("$duration", end.DurationMs), ("$error", end.ErrorNumber), ("$code", end.Code), ("$limit", end.Limit),
            ("$remaining", end.RemainingQueries), ("$confirmation", end.Confirmation?.ToString()),
            ("$conditions", end.ConditionColumns.Count == 0 ? null : JsonSerializer.Serialize(end.ConditionColumns, Json)));
        for (var i = 0; i < end.Columns.Count; i++)
        {
            var column = end.Columns[i];
            db.Execute("""
                INSERT INTO call_columns (call_id, position, name, sources, category, rule, confidence, action, exception_applied)
                VALUES ($id, $position, $name, $sources, $category, $rule, $confidence, $action, $exception);
                """,
                // Имя колонки могла придумать модель.
                ("$id", id), ("$position", i), ("$name", AiPersonalFormats.Replace(column.Name)),
                ("$sources", JsonSerializer.Serialize(column.Sources, Json)), ("$category", column.Category.ToString()),
                ("$rule", column.Rule), ("$confidence", column.Confidence.ToString()), ("$action", column.Action.ToString()),
                ("$exception", column.ExceptionApplied ? 1 : 0));
        }

        return 0;
    });

    /// <summary>Колонки ответа одного вызова.</summary>
    public IReadOnlyList<AiMaskedColumn> CallColumns(long callId) => Write(db => db.Read("""
        SELECT name, sources, category, rule, confidence, action, exception_applied
        FROM call_columns WHERE call_id = $id ORDER BY position;
        """,
        r => new AiMaskedColumn(r.GetString(0), JsonSerializer.Deserialize<List<ColumnOrigin>>(r.GetString(1), Json)!,
            Enum.Parse<AiColumnCategory>(r.GetString(2)), r.GetString(3), Enum.Parse<AiConfidence>(r.GetString(4)),
            Enum.Parse<AiColumnAction>(r.GetString(5)), r.GetInt32(6) != 0), ("$id", callId)));

    /// <summary>Сколько дней хранить вызовы и диалоги, от 1 до <see cref="MaxKeepDays"/>. Более короткий срок сразу удаляет лишнее.</summary>
    public int KeepDays
    {
        get => Write(ReadKeepDays);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, MaxKeepDays);
            Write(db =>
            {
                db.Execute("INSERT INTO settings (name, value) VALUES ('keep_days', $days) ON CONFLICT (name) DO UPDATE SET value = $days;",
                    ("$days", value.ToString()));
                DeleteExpired(db);
                return 0;
            });
        }
    }

    private static int ReadKeepDays(Session db) =>
        int.TryParse(db.Read("SELECT value FROM settings WHERE name = 'keep_days';", r => r.GetString(0)).FirstOrDefault(), out var days)
        && days is >= 1 and <= MaxKeepDays ? days : DefaultKeepDays;

    /// <summary>Удалить вызовы и диалоги старше <see cref="KeepDays"/> дней. Делается и само при первом обращении к истории.</summary>
    public void DeleteExpired() => Write(db =>
    {
        DeleteExpired(db);
        return 0;
    });

    private void DeleteExpired(Session db)
    {
        var old = _time.GetUtcNow().AddDays(-ReadKeepDays(db)).ToUnixTimeMilliseconds();
        db.Execute("""
            DELETE FROM chats WHERE updated_at < $old;
            DELETE FROM calls WHERE started_at < $old;
            DELETE FROM sessions WHERE started_at < $old AND NOT EXISTS (SELECT 1 FROM calls WHERE calls.session_id = sessions.id);
            DELETE FROM session_usage WHERE used_at < $old;
            """, ("$old", old));
    }

    /// <summary>Одна транзакция с блокировкой записи: другой процесс не вмешается между чтением и изменением.</summary>
    internal T Write<T>(Func<Session, T> body)
    {
        lock (_gate)
        {
            var connection = Open();
            using var transaction = connection.BeginTransaction(deferred: false);
            var result = body(new Session(connection, transaction));
            transaction.Commit();
            return result;
        }
    }

    internal sealed class Session(SqliteConnection connection, SqliteTransaction transaction)
    {
        public void Execute(string sql, params (string Name, object? Value)[] parameters) =>
            AiHistoryStore.Execute(connection, transaction, sql, parameters);

        public List<T> Read<T>(string sql, Func<SqliteDataReader, T> row, params (string Name, object? Value)[] parameters)
        {
            using var command = Command(connection, transaction, sql, parameters);
            using var reader = command.ExecuteReader();
            var result = new List<T>();
            while (reader.Read())
                result.Add(row(reader));
            return result;
        }
    }

    internal string Directory => Path.GetDirectoryName(_path)!;

    /// <summary>Вызовы одной сессии по порядку.</summary>
    public IReadOnlyList<AiCallRecord> Calls(Guid sessionId) =>
        ReadCalls("c.session_id = $id ORDER BY c.number", ("$id", Key(sessionId)));

    /// <summary>Последние вызовы чата и MCP, новые — первыми.</summary>
    public IReadOnlyList<AiCallRecord> Recent(AiHistoryFilter filter, int limit = 500) => ReadCalls("""
        ($source IS NULL OR s.source = $source) AND ($connection IS NULL OR c.connection_id = $connection)
        AND ($status IS NULL OR c.status = $status) AND ($session IS NULL OR c.session_id = $session)
        ORDER BY c.id DESC
        """,
        ("$source", filter.Source?.ToString()), ("$connection", filter.ConnectionId is { } id ? Key(id) : null),
        ("$status", filter.Status?.ToString()), ("$session", filter.SessionId is { } session ? Key(session) : null))
        // Не в запросе: LIKE в SQLite различает регистр кириллицы.
        .Where(c => string.IsNullOrWhiteSpace(filter.Text) || new[] { c.Sql, c.Search, c.Tool, c.Database, c.Client }
            .Any(t => t?.Contains(filter.Text.Trim(), StringComparison.CurrentCultureIgnoreCase) == true))
        .Take(limit).ToList();

    /// <summary>Удалить вызовы одной сессии: диалога или запуска сервера MCP.</summary>
    public void DeleteCalls(Guid sessionId) => Write(db =>
    {
        db.Execute("DELETE FROM calls WHERE session_id = $id; DELETE FROM sessions WHERE id = $id;", ("$id", Key(sessionId)));
        return 0;
    });

    private List<AiCallRecord> ReadCalls(string condition, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Command(Open(), null, $"""
                SELECT c.id, s.source, c.number, c.started_at, c.tool, c.connection_id, c.database_name, c.search_text,
                       c.sql_text, c.sql_length, c.status, c.row_count, c.truncated, c.duration_ms, c.error_number, c.policy_version,
                       c.code, c.limit_name, c.remaining_queries, c.confirmation, c.condition_columns, c.parameters,
                       c.session_id, s.client_name
                FROM calls AS c JOIN sessions AS s ON s.id = c.session_id
                WHERE {condition};
                """, parameters);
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
                    r.IsDBNull(13) ? null : r.GetInt64(13), Number(14), r.GetInt64(15))
                {
                    Code = Text(16),
                    Limit = Text(17),
                    RemainingQueries = Number(18),
                    Confirmation = Text(19) is { } answer ? Enum.Parse<AiConfirmAnswer>(answer) : null,
                    ConditionColumns = Text(20) is { } names ? JsonSerializer.Deserialize<List<string>>(names, Json)! : [],
                    Parameters = Text(21) is { } list ? JsonSerializer.Deserialize<List<AiCallParameter>>(list, Json)! : [],
                    SessionId = Guid.Parse(r.GetString(22)),
                    Client = Text(23)
                });
            }

            return result;
        }
    }

    /// <summary>Запомнить, что в колонке встретились личные данные. Самих значений здесь нет.</summary>
    public void Learn(Guid connectionId, LearnedColumn column)
    {
        lock (_gate)
        {
            Execute(Open(), null, """
                INSERT OR IGNORE INTO learned_columns
                    (connection_id, database_name, schema_name, table_name, column_name, category, kind, rule, learned_at)
                VALUES ($connection, $database, $schema, $table, $column, $category, $kind, $rule, $now);
                """,
                ("$connection", Key(connectionId)), ("$database", column.Origin.Database), ("$schema", column.Origin.Schema),
                ("$table", column.Origin.Table), ("$column", column.Origin.Column), ("$category", column.Category.ToString()),
                ("$kind", column.Kind.ToString()), ("$rule", column.Rule), ("$now", _time.GetUtcNow().ToUnixTimeMilliseconds()));
        }
    }

    public IReadOnlyList<LearnedColumn> LearnedColumns(Guid connectionId)
    {
        lock (_gate)
        {
            using var command = Command(Open(), null, """
                SELECT database_name, schema_name, table_name, column_name, category, kind, rule
                FROM learned_columns WHERE connection_id = $connection ORDER BY learned_at, rule;
                """, ("$connection", Key(connectionId)));
            using var r = command.ExecuteReader();
            var result = new List<LearnedColumn>();
            while (r.Read())
            {
                result.Add(new LearnedColumn(new ColumnOrigin(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)),
                    Enum.Parse<AiColumnCategory>(r.GetString(4)), Enum.Parse<PersonalKind>(r.GetString(5)), r.GetString(6)));
            }

            return result;
        }
    }

    /// <summary>Удалить вызовы и сессии. Найденные личные колонки, идентификатор ключа и счётчики лимитов остаются.</summary>
    public void ClearCalls()
    {
        lock (_gate)
            Execute(Open(), null, "BEGIN IMMEDIATE; DELETE FROM calls; DELETE FROM sessions; COMMIT;");
    }

    /// <summary>Идентификатор ключа псевдонимов; null — ключа ещё не было.</summary>
    internal string? PseudonymKeyId()
    {
        lock (_gate)
        {
            using var command = Command(Open(), null, "SELECT value FROM settings WHERE name = 'pseudonym_key_id';");
            return command.ExecuteScalar() as string;
        }
    }

    /// <summary>Записать идентификатор, если его нет.</summary>
    /// <returns>Сохранённый идентификатор: другой процесс мог записать свой раньше.</returns>
    internal string SavePseudonymKeyId(string id)
    {
        lock (_gate)
            Execute(Open(), null, "INSERT OR IGNORE INTO settings (name, value) VALUES ('pseudonym_key_id', $id);", ("$id", id));
        return PseudonymKeyId()!;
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

        System.IO.Directory.CreateDirectory(Directory);
        if (OperatingSystem.IsWindows())
            AiPrivateFile.Create(_path);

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
                    AiPrivateFile.Restrict(file);
            }

            using (var transaction = connection.BeginTransaction(deferred: false))
            {
                DeleteExpired(new Session(connection, transaction));
                transaction.Commit();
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

    internal static string Key(Guid id) => id.ToString("N");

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

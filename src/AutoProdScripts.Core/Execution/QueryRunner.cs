using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using System.Diagnostics;
using AutoProdScripts.Core.Diagnostics;
using AutoProdScripts.Core.Sql;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Execution;

public sealed class QueryRequest
{
    public required string ConnectionString { get; init; }
    public required string Sql { get; init; }
    public IReadOnlyList<SqlParameterValue> Parameters { get; init; } = [];
    public int MaxRows { get; init; } = 10_000;
    /// <summary>0 — без ограничения: долгий запрос останавливается только отменой.</summary>
    public int CommandTimeoutSeconds { get; init; }

    /// <summary>
    /// Режим редактирования: разрешить изменение данных и зафиксировать его, если весь скрипт прошёл без ошибок.
    /// Ставить только после подтверждения пользователя.
    /// </summary>
    public bool AllowDataChanges { get; init; }

    /// <summary>
    /// Сколько знаков показывать в ячейке; остальное читается и отбрасывается. 0 — без предела.
    /// Если задан хоть один из трёх пределов, большие значения читаются частями, а двоичные заменяются их длиной.
    /// С <see cref="AllowDataChanges"/> пределы несовместимы: остановка чтения зафиксировала бы часть скрипта.
    /// </summary>
    public int MaxCellChars { get; init; }

    /// <summary>Предел размера всех возвращаемых строк вместе; 0 — без предела.</summary>
    public long MaxResultBytes { get; init; }

    /// <summary>Предел прочитанного с сервера, включая отброшенное; 0 — без предела.</summary>
    public long MaxReadBytes { get; init; }

    /// <summary>Временные таблицы, которые нужно создать и заполнить перед скриптом.</summary>
    public IReadOnlyList<InputTable> InputTables { get; init; } = [];
}

public sealed record InputTable(
    string Name,
    IReadOnlyList<string> Columns,
    IReadOnlyList<SqlColumnType?> Types,
    IReadOnlyList<object?[]> Rows);

/// <param name="RowGroups">
/// Служебная метка каждой строки (например регион). Не колонка: в таблицу, копирование и CSV не попадает,
/// по ней можно только сгруппировать.
/// </param>
public sealed record QueryResultSet(
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?[]> Rows,
    bool Truncated,
    IReadOnlyList<SqlColumnType?>? Types = null,
    IReadOnlyList<string>? RowGroups = null)
{
    /// <summary>Почему набор неполный. Без пределов чтения бывает только <see cref="ResultTruncation.Rows"/>.</summary>
    public ResultTruncation Truncation { get; init; }

    /// <summary>Ячейки (строка и столбец с 0), значение которых неполное; только с пределами чтения.</summary>
    public IReadOnlySet<(int Row, int Column)> TruncatedCells { get; init; } = new HashSet<(int, int)>();
}

/// <summary>Что стало с изменениями скрипта.</summary>
public enum ChangeOutcome
{
    /// <summary>Скрипт данные не менял (или до транзакции не дошло).</summary>
    None,
    Committed,
    RolledBack,

    /// <summary>Сбой во время COMMIT: зафиксировано или нет, по ответу сервера неизвестно.</summary>
    Unknown
}

public sealed record QueryResult(
    IReadOnlyList<QueryResultSet> ResultSets,
    IReadOnlyList<string> Messages,
    string? Error,
    TimeSpan Elapsed)
{
    public bool Success => Error is null;

    /// <summary>Номер ошибки SQL Server; null — ошибки не было или она не от сервера.</summary>
    public int? ErrorNumber { get; init; }

    /// <summary>Строка пакета, где случилась ошибка SQL Server.</summary>
    public int? ErrorLine { get; init; }

    public ChangeOutcome Outcome { get; init; }

    /// <summary>Строк затронуто по данным сервера; null — неизвестно (например SET NOCOUNT ON).</summary>
    public int? AffectedRows { get; init; }

    /// <summary>Скрипт с BEGIN TRAN: изменения откатываются намеренно.</summary>
    public bool RollbackOnly { get; init; }

    /// <summary>Сколько строк изменила каждая выполненная изменяющая инструкция.</summary>
    public IReadOnlyList<TableChangeCount> TableChanges { get; init; } = [];

    /// <summary>Почему по инструкциям не посчитано; null — посчитано или считать нечего.</summary>
    public string? TableChangesNote { get; init; }

    /// <summary>База, на которую скрипт переключился через USE; null — не переключался.</summary>
    public string? Database { get; init; }
}

/// <param name="Times">Сколько раз инструкция выполнилась (в цикле — больше одного).</param>
public sealed record TableChangeCount(int Line, string Operation, string Table, long Rows, int Times);

public sealed class ReadOnlyViolationException(IReadOnlyList<SqlViolation> violations)
    : Exception("Скрипт не прошёл проверку перед выполнением.")
{
    public IReadOnlyList<SqlViolation> Violations { get; } = violations;
}

/// <summary>
/// Выполняет скрипт в транзакции. Она откатывается всегда, кроме одного случая: разрешено изменение данных
/// (<see cref="QueryRequest.AllowDataChanges"/>), скрипт их меняет, в нём нет BEGIN TRAN и он выполнился
/// целиком без ошибок. Проверку скрипта делает сам, чтобы её нельзя было обойти со стороны вызывающего кода.
/// </summary>
public static partial class QueryRunner
{
    [GeneratedRegex(@"^#[\p{L}_][\p{L}\p{N}_]{0,100}$")]
    private static partial Regex TableNamePattern();

    public static bool IsValidTableName(string name) => TableNamePattern().IsMatch(name);
    public static async Task<QueryResult> RunAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        var analysis = ReadOnlyValidator.Analyze(
            request.Sql, request.AllowDataChanges ? SqlAccess.DataChanges : SqlAccess.ReadOnly);
        if (!analysis.IsAllowed)
            throw new ReadOnlyViolationException(analysis.Violations);

        var values = request.Parameters.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var missing = analysis.Parameters.Where(p => !values.ContainsKey(p)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"Не заданы параметры: {string.Join(", ", missing)}.");

        foreach (var table in request.InputTables)
            CheckInputTable(table);

        var limits = ReadLimits.From(request);
        if (limits is not null && request.AllowDataChanges)
            throw new InvalidOperationException("Пределы чтения несовместимы с изменением данных.");

        // Преобразуем значения до подключения, чтобы ошибка ввода не стоила похода на сервер.
        foreach (var value in values.Values)
            value.ToSqlParameter();

        var resultSets = new List<QueryResultSet>();
        var messages = new List<string>();
        string? error = null;
        int? errorNumber = null;
        int? errorLine = null;
        var watch = Stopwatch.StartNew();

        // Пул выключен: временные таблицы и настройки сессии не должны переживать запуск.
        var builder = new SqlConnectionStringBuilder(request.ConnectionString) { Pooling = false };
        var writes = analysis.ModifiesData;
        // Скрипт со своим BEGIN TRAN: транзакцией управляет он сам, а приложение следит, чтобы ничего не зафиксировалось.
        var rollbackOnly = analysis.RollbackOnly;
        if (rollbackOnly && request.InputTables.Count > 0)
            throw new InvalidOperationException("Скрипт с BEGIN TRAN не принимает временные таблицы от приложения.");
        if (writes && builder.ApplicationIntent == ApplicationIntent.ReadOnly)
        {
            throw new InvalidOperationException(
                "Подключение читает с реплики (ApplicationIntent=ReadOnly) — изменять данные через него нельзя.");
        }

        // Служебные SELECT со счётом строк. Дополненный скрипт проверяется заново: на сервер уходит только проверенное.
        var batches = analysis.Batches;
        var marker = "__aps_rows_" + Guid.NewGuid().ToString("N");
        var counts = new Dictionary<int, (long Rows, int Times)>();
        ProbedScript? probed = null;
        string? countsNote = null;
        if (writes)
        {
            probed = RowCountProbes.Add(request.Sql, analysis.Changes, marker);
            var check = probed is null ? null : ReadOnlyValidator.Analyze(probed.Sql, SqlAccess.DataChanges);
            if (check is { IsAllowed: true } && check.Changes.Count == analysis.Changes.Count
                && check.Batches.Count == analysis.Batches.Count && check.RollbackOnly == rollbackOnly)
            {
                batches = check.Batches;
            }
            else
            {
                probed = null;
                countsNote = "По инструкциям строки не посчитаны: скрипт сам читает @@ROWCOUNT или @@ERROR "
                             + "(или такую инструкцию нельзя дополнить, не изменив скрипт).";
            }
        }

        var connectionString = builder.ConnectionString;
        var outcome = ChangeOutcome.None;
        int? affected = null;
        string? initialDatabase = null;
        string? currentDatabase = null;

        // В журнал — только служебные шаги: ни текста запроса, ни значений, ни сообщений сервера о нём.
        var log = ActivityLog.Shared;
        var target = ActivityLog.Target(connectionString);

        try
        {
            await using var connection = new SqlConnection(connectionString);
            connection.InfoMessage += (_, e) => messages.Add(e.Message);
            await connection.OpenAsync(cancellationToken);
            initialDatabase = connection.Database;
            log.SystemQuery($"Соединение открыто ({target}), {ActivityLog.Duration(watch)}");

            if (writes || rollbackOnly)
            {
                // Ошибка выполнения делает транзакцию незафиксируемой, даже перехваченная TRY/CATCH.
                await using var abort = new SqlCommand("SET XACT_ABORT ON", connection);
                await abort.ExecuteNonQueryAsync(cancellationToken);
                log.SystemQuery($"Режим редактирования ({target})", "SET XACT_ABORT ON");
            }

            if (rollbackOnly)
                await StartImplicitTransactionsAsync(connection, target, cancellationToken);

            // С BEGIN TRAN в скрипте объект транзакции не годится: ROLLBACK скрипта отменил бы и его.
            await using var transaction = rollbackOnly
                ? null
                : (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            if (transaction is not null)
                log.SystemQuery($"Транзакция начата ({target})", "BEGIN TRANSACTION -- READ COMMITTED");
            if (writes)
                outcome = ChangeOutcome.RolledBack;
            try
            {
                foreach (var table in request.InputTables)
                    await LoadTableAsync(connection, transaction!, table, request.CommandTimeoutSeconds, cancellationToken);

                var number = 0;
                foreach (var batch in batches)
                {
                    var batchWatch = Stopwatch.StartNew();
                    var before = resultSets.Count;
                    var (stopped, count) = await RunBatchAsync(
                        connection, transaction, batch, values, request, limits, writes,
                        probed is null ? null : new RowCounter(marker, counts), resultSets, cancellationToken);
                    if (count >= 0)
                        affected = (affected ?? 0) + count;
                    log.SystemQuery($"Пакет {++number} из {batches.Count} ({target}): наборов {resultSets.Count - before}, "
                                    + $"строк {resultSets.Skip(before).Sum(s => s.Rows.Count)}, {ActivityLog.Duration(batchWatch)}");
                    // При изменении данных скрипт выполняется до конца: иначе зафиксировалась бы его часть.
                    if (stopped != ResultTruncation.None && writes)
                    {
                        messages.Add($"Показаны первые {request.MaxRows} строк набора; скрипт выполнен дальше.");
                    }
                    else if (stopped != ResultTruncation.None)
                    {
                        var reason = stopped switch
                        {
                            ResultTruncation.Bytes => $"предел размера результата ({request.MaxResultBytes} байт)",
                            ResultTruncation.Read => $"предел чтения с сервера ({request.MaxReadBytes} байт)",
                            _ => $"лимит {request.MaxRows} строк"
                        };
                        messages.Add($"Достигнут {reason}: выполнение остановлено, остальные результаты не получены.");
                        break;
                    }
                }

                if (writes && transaction is not null)
                {
                    // Сюда доходим, только если все пакеты выполнились; отмена до COMMIT ещё действует.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!await CanCommitAsync(connection, transaction, cancellationToken))
                    {
                        error = "Сервер не позволяет зафиксировать транзакцию после ошибки в скрипте.";
                    }
                    else
                    {
                        try
                        {
                            // Без токена: прерванный COMMIT оставил бы неизвестность.
                            await transaction.CommitAsync(CancellationToken.None);
                            outcome = ChangeOutcome.Committed;
                            log.SystemQuery($"Транзакция зафиксирована ({target}), затронуто строк: "
                                            + (affected?.ToString() ?? "неизвестно"), "COMMIT TRANSACTION");
                        }
                        catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException)
                        {
                            outcome = ChangeOutcome.Unknown;
                            error = "Сбой во время COMMIT: неизвестно, зафиксированы ли изменения. Проверьте данные на сервере.";
                            log.SystemQuery($"Сбой во время COMMIT ({target})", level: ActivityLevel.Error);
                        }
                    }
                }
            }
            finally
            {
                // Сервер сообщает о смене базы по ходу выполнения, поэтому она известна и после ошибки.
                currentDatabase = connection.Database;
                if (outcome is not (ChangeOutcome.Committed or ChangeOutcome.Unknown))
                {
                    if (transaction is not null)
                        await RollbackAsync(transaction);
                    else
                        await RollbackAllAsync(connection);
                    log.SystemQuery($"Транзакция откатана ({target})", "ROLLBACK TRANSACTION");
                }
            }
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested
                                   && outcome is not (ChangeOutcome.Committed or ChangeOutcome.Unknown)
                                   && ex is SqlException or InvalidOperationException or OperationCanceledException)
        {
            log.SystemQuery($"Выполнение отменено ({target})", level: ActivityLevel.Warning);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (SqlException ex)
        {
            errorNumber = ex.Number;
            errorLine = ex.LineNumber;
            // Без своего таймаута «-2» означает, что не дождались самого сервера (например при подключении).
            error = ex.Number == -2 && request.CommandTimeoutSeconds > 0
                ? $"Превышен таймаут ({request.CommandTimeoutSeconds} с)."
                : $"Ошибка SQL {ex.Number}, строка {ex.LineNumber}: {ex.Message}";
            // Текст ошибки может содержать данные из таблиц — в журнал только номер.
            log.SystemQuery($"Ошибка SQL {ex.Number} ({target}), строка {ex.LineNumber}", level: ActivityLevel.Error);
        }

        // USE в пакете с параметрами действует только внутри него, поэтому после успешного выполнения
        // верим тексту скрипта, а где по тексту не понять — соединению.
        var database = error is null && analysis.FinalDatabase is { } used ? used
            : string.Equals(currentDatabase, initialDatabase, StringComparison.OrdinalIgnoreCase) ? null
            : currentDatabase;

        return new QueryResult(resultSets, messages, error, watch.Elapsed)
        {
            ErrorNumber = errorNumber,
            ErrorLine = errorLine,
            Database = database,
            Outcome = outcome,
            AffectedRows = writes ? affected : null,
            RollbackOnly = rollbackOnly,
            TableChanges = probed is null
                ? []
                : counts.OrderBy(c => c.Key)
                    .Select(c => (Change: probed.Statements[c.Key], c.Value))
                    .Select(x => new TableChangeCount(
                        x.Change.Line, x.Change.Operation, x.Change.Table, x.Value.Rows, x.Value.Times))
                    .ToList(),
            TableChangesNote = countsNote
        };
    }

    /// <summary>
    /// Вторая защита поверх проверки скрипта: с IMPLICIT_TRANSACTIONS изменение вне BEGIN TRAN тоже открывает
    /// транзакцию, а COMMIT в скрипте запрещён и приложение его не посылает — зафиксировать нечем.
    /// </summary>
    private static async Task StartImplicitTransactionsAsync(
        SqlConnection connection, string target, CancellationToken cancellationToken)
    {
        await using (var on = new SqlCommand("SET IMPLICIT_TRANSACTIONS ON", connection))
            await on.ExecuteNonQueryAsync(cancellationToken);
        await using var check = new SqlCommand("SELECT @@OPTIONS & 2", connection);
        if (await check.ExecuteScalarAsync(cancellationToken) is not 2)
            throw new InvalidOperationException("Сервер не включил защиту от фиксации — скрипт не выполнен.");
        ActivityLog.Shared.SystemQuery($"Режим отката ({target})", "SET IMPLICIT_TRANSACTIONS ON");
    }

    private static async Task RollbackAllAsync(SqlConnection connection)
    {
        try
        {
            await using var command = new SqlCommand("IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION", connection);
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            // Соединение разорвано: незафиксированное сервер откатит сам.
        }
    }

    private static async Task<bool> CanCommitAsync(
        SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("SELECT CAST(XACT_STATE() AS int)", connection, transaction);
        return await command.ExecuteScalarAsync(cancellationToken) is 1;
    }

    private static void CheckInputTable(InputTable table)
    {
        if (!IsValidTableName(table.Name))
            throw new InvalidOperationException($"Недопустимое имя временной таблицы: {table.Name}.");
        if (table.Columns.Count == 0)
            throw new InvalidOperationException($"{table.Name}: нет колонок.");
        if (table.Columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != table.Columns.Count)
            throw new InvalidOperationException($"{table.Name}: в результате есть колонки с одинаковыми именами.");
        for (var i = 0; i < table.Columns.Count; i++)
        {
            if (i >= table.Types.Count || table.Types[i] is null)
                throw new InvalidOperationException($"{table.Name}: колонку {table.Columns[i]} этого типа передать нельзя.");
        }
    }

    // Пишет только во временную таблицу своей сессии: имя проверено, транзакция потом откатывается.
    private static async Task LoadTableAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        InputTable table,
        int timeout,
        CancellationToken cancellationToken)
    {
        var columns = table.Columns.Select((name, i) => $"[{name.Replace("]", "]]")}] {table.Types[i]!.Declaration} NULL");
        await using (var create = new SqlCommand(
                         $"CREATE TABLE {table.Name} ({string.Join(", ", columns)})", connection, transaction))
        {
            create.CommandTimeout = timeout;
            await create.ExecuteNonQueryAsync(cancellationToken);
        }

        using var data = new DataTable();
        for (var i = 0; i < table.Columns.Count; i++)
        {
            var type = table.Rows.Select(r => r[i]).FirstOrDefault(v => v is not null)?.GetType() ?? typeof(string);
            data.Columns.Add($"c{i}", type);
        }

        foreach (var row in table.Rows)
            data.Rows.Add(row.Select(v => v ?? DBNull.Value).ToArray());

        using var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.Default, transaction)
        {
            DestinationTableName = table.Name,
            BulkCopyTimeout = timeout
        };
        for (var i = 0; i < table.Columns.Count; i++)
            copy.ColumnMappings.Add(i, i);
        await copy.WriteToServerAsync(data, cancellationToken);
        ActivityLog.Shared.SystemQuery($"Временная таблица {table.Name}: колонок {table.Columns.Count}, передано строк {table.Rows.Count}");
    }

    /// <summary>
    /// Пакет читается синхронно в потоке пула. При асинхронном чтении цикл в скрипте шлёт ответы без пауз,
    /// SqlClient не отпускает внутреннюю блокировку, и отмена зависает до таймаута, а сервер продолжает работать.
    /// </summary>
    /// <returns>Какой предел достигнут и сколько строк изменил пакет (-1 — неизвестно).</returns>
    private static async Task<(ResultTruncation Stopped, int Affected)> RunBatchAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        ScriptBatch batch,
        IReadOnlyDictionary<string, SqlParameterValue> values,
        QueryRequest request,
        ReadLimits? limits,
        bool readToEnd,
        RowCounter? counter,
        List<QueryResultSet> resultSets,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(batch.Text, connection, transaction)
        {
            CommandTimeout = request.CommandTimeoutSeconds
        };
        // Только используемые пакетом: с параметрами он идёт через sp_executesql,
        // и созданные в нём #таблицы не видны следующим пакетам.
        foreach (var name in batch.Parameters)
            command.Parameters.Add(values[name].ToSqlParameter());

        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Отмена уходит из пула: вызвавший Cancel() поток (интерфейс) не должен ждать сервер.
        await using var registration = cancellationToken.Register(
            () => _ = Task.Run(() => CancelUntilFinishedAsync(command, finished.Task)));
        try
        {
            return await Task.Run(
                () => ReadBatch(command, request.MaxRows, limits, readToEnd, counter, resultSets, cancellationToken),
                CancellationToken.None);
        }
        finally
        {
            finished.TrySetResult();
        }
    }

    // Cancel, пришедший до начала выполнения, SqlClient пропускает — повторяем, пока пакет не закончится.
    private static async Task CancelUntilFinishedAsync(SqlCommand command, Task finished)
    {
        while (!finished.IsCompleted)
        {
            try
            {
                command.Cancel();
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                // Соединение уже разорвано — выполнять на сервере нечего.
            }

            await Task.WhenAny(finished, Task.Delay(200)).ConfigureAwait(false);
        }
    }

    /// <summary>Наборы служебных SELECT: в результаты не идут, из них берётся только счёт строк.</summary>
    private sealed record RowCounter(string Marker, Dictionary<int, (long Rows, int Times)> Counts)
    {
        public bool Take(SqlDataReader reader)
        {
            if (reader.FieldCount != 2 || reader.GetName(0) != Marker)
                return false;
            while (reader.Read())
            {
                var statement = reader.GetInt32(0);
                var (rows, times) = Counts.GetValueOrDefault(statement);
                Counts[statement] = (rows + reader.GetInt64(1), times + 1);
            }

            return true;
        }
    }

    private static (ResultTruncation Stopped, int Affected) ReadBatch(
        SqlCommand command,
        int maxRows,
        ReadLimits? limits,
        bool readToEnd,
        RowCounter? counter,
        List<QueryResultSet> resultSets,
        CancellationToken cancellationToken)
    {
        // Остановку шлём из читающего потока до выхода: иначе закрытие reader дочитывает бесконечный поток.
        void StopIfCancelled()
        {
            if (!cancellationToken.IsCancellationRequested)
                return;
            command.Cancel();
            throw new OperationCanceledException(cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var reader = command.ExecuteReader(limits is null ? CommandBehavior.Default : CommandBehavior.SequentialAccess);
        var stopped = ResultTruncation.None;
        do
        {
            // Прерванный сервером пакет может закончиться и без исключения.
            StopIfCancelled();
            if (reader.FieldCount == 0 || counter?.Take(reader) == true)
                continue;

            var columns = Enumerable.Range(0, reader.FieldCount)
                .Select(i => string.IsNullOrEmpty(reader.GetName(i)) ? $"(столбец {i + 1})" : reader.GetName(i))
                .ToList();
            var schema = reader.GetColumnSchema();
            var types = schema.Select(SqlColumnType.From).ToList();
            var limited = limits is null ? null : new LimitedRowReader(reader, schema, limits, StopIfCancelled);
            var rows = new List<object?[]>();
            var reached = ResultTruncation.None;

            while (reader.Read())
            {
                StopIfCancelled();
                if (rows.Count >= maxRows)
                {
                    reached = ResultTruncation.Rows;
                    if (!readToEnd)
                        break;
                    // Дочитываем и отбрасываем: ошибки сервера могут прийти после строк.
                    continue;
                }

                try
                {
                    rows.Add(limited is null ? ReadRow(reader) : limited.ReadRow(rows.Count));
                }
                catch (LimitReachedException ex)
                {
                    reached = ex.Reason;
                    break;
                }
            }

            var cells = limited?.TruncatedCells ?? new HashSet<(int, int)>();
            var truncation = cells.Count > 0 ? reached | ResultTruncation.Cell : reached;
            resultSets.Add(new QueryResultSet(columns, rows, truncation != ResultTruncation.None, types)
            {
                Truncation = truncation,
                TruncatedCells = cells
            });
            stopped |= reached;
            if (reached != ResultTruncation.None && !readToEnd)
            {
                // Без отмены закрытие reader дочитало бы всю выборку с сервера.
                command.Cancel();
                return (reached, -1);
            }
        } while (reader.NextResult());

        StopIfCancelled();
        return (stopped, reader.RecordsAffected);
    }

    private static object?[] ReadRow(SqlDataReader reader)
    {
        var row = new object?[reader.FieldCount];
        for (var i = 0; i < row.Length; i++)
        {
            try
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            catch (Exception ex) when (ex is not SqlException and not OperationCanceledException)
            {
                // Например geography/hierarchyid без своих сборок или decimal вне диапазона .NET.
                row[i] = $"<не удалось прочитать {reader.GetDataTypeName(i)}>";
            }
        }

        return row;
    }

    private static async Task RollbackAsync(SqlTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            // Сервер уже откатил транзакцию (XACT_ABORT, обрыв связи); закрытие соединения откатит остаток.
        }
    }
}

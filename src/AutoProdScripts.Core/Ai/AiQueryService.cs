using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoProdScripts.Core.Execution;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

public sealed record AiQueryCall(
    string Connection, string Database, string Sql, IReadOnlyList<SqlParameterValue> Parameters, AiRequestedLimits? Limits = null);

public interface IAiQueryService
{
    /// <summary>Отказы и ошибки возвращаются в ответе; исключение — только отмена.</summary>
    Task<AiToolResult<AiQueryResult>> ExecuteAsync(AiCallContext context, AiQueryCall call, CancellationToken cancellationToken);
}

/// <summary>
/// Единственный путь выполнения SQL для ИИ: учёт, доступ, проверка запроса и колонок, подтверждение, выполнение
/// с пределами, маскирование, запись в историю. Отказ на любом шаге останавливает вызов.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class AiQueryService : IAiQueryService, IDisposable
{
    public const string Tool = "db_execute_readonly";

    private const int MaxSqlChars = 64 * 1024;

    private const int MaxTokens = 3_000;
    private const int MaxNesting = 100;

    private static readonly TimeSpan ConfirmTime = TimeSpan.FromMinutes(2);

    /// <summary>Сколько ждать места после подтверждения: ответ пользователя не должен пропасть зря.</summary>
    private static readonly TimeSpan SlotWait = TimeSpan.FromSeconds(30);

    [GeneratedRegex(@"^@[\p{L}_][\p{L}\p{N}_]{0,126}$")]
    private static partial Regex ParameterName();

    private readonly AiAccess _access;
    private readonly AiHistoryStore _history;
    private readonly AiRateLimitStore _usage;
    private readonly IAiConfirmation _confirmation;
    private readonly PseudonymKeyStore _keys;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private PseudonymKey? _key;

    /// <param name="keyPath">Файл ключа псевдонимов.</param>
    public AiQueryService(AiAccess access, AiHistoryStore history, AiRateLimitStore usage, IAiConfirmation confirmation,
        string keyPath, TimeProvider? time = null)
    {
        _access = access;
        _history = history;
        _usage = usage;
        _confirmation = confirmation;
        _keys = new PseudonymKeyStore(keyPath, history);
        _time = time ?? TimeProvider.System;
    }

    public void Dispose()
    {
        lock (_gate)
            _key?.Dispose();
    }

    private sealed class RefusedException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
        public string? Column { get; init; }
        public int? ErrorNumber { get; init; }
        public int? RetryAfterSeconds { get; init; }
    }

    /// <summary>Что узнали по ходу вызова — для истории.</summary>
    private sealed class Progress
    {
        public AiConfirmAnswer? Confirmation { get; set; }
        public IReadOnlyList<string> ConditionColumns { get; set; } = [];
        public IReadOnlyList<AiMaskedColumn> Columns { get; set; } = [];
        public ResultTruncation Truncation { get; set; }
    }

    // Файлы и SQLite читаются синхронно — вызвавший поток (интерфейс) ждать не должен.
    public Task<AiToolResult<AiQueryResult>> ExecuteAsync(AiCallContext context, AiQueryCall call, CancellationToken cancellationToken) =>
        Task.Run(() => RunAsync(context, call with { Parameters = [.. call.Parameters] }, cancellationToken), CancellationToken.None);

    private async Task<AiToolResult<AiQueryResult>> RunAsync(AiCallContext context, AiQueryCall call, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var access = _access.Load();
        var tooComplex = IsTooComplex(call.Sql);
        AiCharge charge;
        long record;
        try
        {
            var (id, database) = AiToolService.Allowed(access, call.Connection, call.Database);
            charge = _usage.ChargeQuery(context, id, access.Limits);
            record = _history.Begin(context, new AiCallStart(Tool, access.PolicyVersion, id, database,
                Sql: database is null || tooComplex ? null : call.Sql)
            {
                Parameters = database is null ? [] : call.Parameters
                    .Select(p => new AiCallParameter(ParameterName().IsMatch(p.Name) ? p.Name : "?", p.Kind.ToString(), p.Text is null)).ToList()
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AiToolResult<AiQueryResult>(AiCallStatus.Denied, null, Error: "Вызов отклонён: не удалось записать его в историю.")
            {
                Code = "history"
            };
        }

        var progress = new Progress();
        AiToolResult<AiQueryResult> Finish(AiToolResult<AiQueryResult> result)
        {
            try
            {
                var remaining = _usage.RemainingBytes(context, access.Limits);
                _history.Complete(record, new AiCallEnd(
                    result.Status, result.Data?.ReturnedRows, result.Truncated, watch.ElapsedMilliseconds, result.ErrorNumber)
                {
                    Code = result.Code,
                    Limit = result.Code?.StartsWith("limit:", StringComparison.Ordinal) == true ? result.Code
                        : result.Data is { TruncatedBy: { Count: > 0 } reasons } ? string.Join(',', reasons) : null,
                    RemainingQueries = charge.RemainingQueries,
                    Confirmation = progress.Confirmation,
                    ConditionColumns = progress.ConditionColumns,
                    Columns = progress.Columns
                });
                return result with { RemainingQueries = charge.RemainingQueries, RemainingBytes = remaining };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Без записи итога результат не отдаётся.
                return new AiToolResult<AiQueryResult>(AiCallStatus.Denied, null, Error: "Ответ не отдан: не удалось записать итог в историю.")
                {
                    Code = "history",
                    RemainingQueries = charge.RemainingQueries
                };
            }
        }

        AiToolResult<AiQueryResult> Refuse(AiCallStatus status, string code, string message) =>
            new(status, null, Error: message) { Code = code };

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (charge.Limit is not null)
            {
                throw new RefusedException(charge.Limit, charge.Limit == AiRateLimitStore.RateLimit
                    ? $"Слишком много запросов за минуту. Повторите через {charge.RetryAfterSeconds} с."
                    : "Исчерпан лимит запросов за сессию.") { RetryAfterSeconds = charge.RetryAfterSeconds };
            }

            if (tooComplex)
                throw new RefusedException(AiQueryPolicyValidator.TooComplex, AiQueryPolicyValidator.Describe(AiQueryPolicyValidator.TooComplex));
            var data = await ExecuteCoreAsync(context, call, access, progress, cancellationToken).ConfigureAwait(false);
            var answer = new AiToolResult<AiQueryResult>(AiCallStatus.Ok, data, data.TruncatedBy.Count > 0);
            return _usage.TryAddBytes(context, JsonSerializer.SerializeToUtf8Bytes(answer).Length, access.Limits)
                ? Finish(answer)
                : Finish(OutOfBytes());
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            Finish(new AiToolResult<AiQueryResult>(AiCallStatus.Cancelled, null));
            throw new OperationCanceledException(cancellationToken);
        }
        catch (RefusedException ex)
        {
            return Finish(Refuse(ex.ErrorNumber is null ? AiCallStatus.Denied : AiCallStatus.Error, ex.Code, ex.Message) with
            {
                Column = ex.Column, ErrorNumber = ex.ErrorNumber, RetryAfterSeconds = ex.RetryAfterSeconds
            });
        }
        catch (AiDeniedException ex)
        {
            return Finish(Refuse(AiCallStatus.Denied, "access", ex.Message));
        }
        catch (PseudonymKeyUnavailableException)
        {
            return Finish(Refuse(AiCallStatus.Error, PseudonymKeyUnavailableException.Code,
                "Ключ псевдонимов недоступен: личные данные показать нельзя."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Текст исключения может содержать адрес, имя входа или значение.
            return Finish(Refuse(AiCallStatus.Error, "error", "Не удалось выполнить вызов."));
        }
    }

    private static AiToolResult<AiQueryResult> OutOfBytes() =>
        new(AiCallStatus.Denied, null, Error: "Исчерпан объём ответов за сессию.") { Code = AiRateLimitStore.BytesLimit };

    private async Task<AiQueryResult> ExecuteCoreAsync(
        AiCallContext context, AiQueryCall call, AiAccessSnapshot access, Progress progress, CancellationToken cancellationToken)
    {
        var grant = access.Database(call.Connection, call.Database);
        var left = _usage.RemainingBytes(context, access.Limits);
        if (left == 0)
            throw new RefusedException(AiRateLimitStore.BytesLimit, OutOfBytes().Error!);
        var limits = access.Limits.Reduce(call.Limits)
                     ?? throw new RefusedException("limit_value", "Предел должен быть больше нуля.");
        CheckParameters(call.Parameters);

        var reader = new ColumnOriginReader(
            database => access.ConnectionString(grant with { Database = database }, context), grant.Rule.Databases);
        var classifier = new ColumnClassifier(grant.Rule, _history.LearnedColumns(grant.Profile.Id));
        var validator = new AiQueryPolicyValidator(reader, classifier, grant.Database);
        var check = await CheckAsync(validator, call, cancellationToken).ConfigureAwait(false);
        progress.ConditionColumns = check.ConfirmColumn is { } column ? [NameOf(column)] : [];

        var asked = check.NeedsConfirmation || !grant.Rule.AllowAiQueriesWithoutConfirmation;
        if (asked)
        {
            progress.Confirmation = await AskAsync(grant, call, check, cancellationToken).ConfigureAwait(false);
            if (progress.Confirmation != AiConfirmAnswer.Allowed)
            {
                throw new RefusedException("not_confirmed", progress.Confirmation switch
                {
                    AiConfirmAnswer.TimedOut => "Пользователь не ответил за две минуты: запрос не выполнен.",
                    AiConfirmAnswer.Unavailable => "Спросить пользователя не удалось: запрос не выполнен.",
                    _ => "Пользователь отклонил запрос."
                });
            }
        }

        // За время ожидания могли отозвать доступ или изменить таблицы.
        var current = _access.Load();
        if (current.PolicyVersion != access.PolicyVersion)
            throw new RefusedException("policy_changed", "Настройки доступа изменились: повторите запрос.");
        current.Database(call.Connection, call.Database);
        if (asked)
        {
            var again = await CheckAsync(new AiQueryPolicyValidator(new ColumnOriginReader(
                database => access.ConnectionString(grant with { Database = database }, context), grant.Rule.Databases),
                classifier, grant.Database), call, cancellationToken).ConfigureAwait(false);
            if (!Equals(again.ConfirmColumn, check.ConfirmColumn))
                throw new RefusedException("schema_changed", "Структура базы изменилась: повторите запрос.");
            check = again;
        }

        var result = await ReadAsync(context, call, access, grant, limits, asked, cancellationToken).ConfigureAwait(false);
        var masked = new ResultMasker(classifier, Pseudonyms).Mask(result, check.Columns);
        foreach (var learned in masked.Learned)
            _history.Learn(grant.Profile.Id, learned);
        progress.Columns = masked.Columns;

        var budget = new AiJson.Budget(Math.Min(limits.MaxResponseBytes, left));
        var columns = budget.Fit(masked.Columns.Select(c => new AiResultColumn(c.Name, c.Category, c.Action)));
        var rows = budget.Fit(masked.Rows);
        var truncation = result.Truncation | (budget.Truncated ? ResultTruncation.Bytes : ResultTruncation.None);
        var reasons = new[] { ResultTruncation.Rows, ResultTruncation.Bytes, ResultTruncation.Cell, ResultTruncation.Read }
            .Where(r => truncation.HasFlag(r)).Select(r => r.ToString().ToLowerInvariant()).ToList();
        return new AiQueryResult(columns, rows, rows.Count, reasons,
            (truncation & ~ResultTruncation.Cell) != ResultTruncation.None ? "Показаны не все строки; сколько их всего, неизвестно." : null);
    }

    private static void CheckParameters(IReadOnlyList<SqlParameterValue> parameters)
    {
        foreach (var parameter in parameters)
        {
            if (!ParameterName().IsMatch(parameter.Name))
                throw new RefusedException("parameter_name", "Имя параметра задано неверно.");
            try
            {
                parameter.ToSqlParameter();
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new RefusedException("parameter_value", "Значение параметра не подходит под его тип.");
            }
        }
    }

    private static async Task<AiQueryCheck> CheckAsync(AiQueryPolicyValidator validator, AiQueryCall call, CancellationToken cancellationToken)
    {
        var check = await validator.CheckAsync(call.Sql, call.Parameters, cancellationToken).ConfigureAwait(false);
        return check.IsAllowed
            ? check
            : throw new RefusedException(check.Rule!, check.Message!) { Column = check.Column, ErrorNumber = check.ErrorNumber };
    }

    private async Task<AiConfirmAnswer> AskAsync(AiGrant grant, AiQueryCall call, AiQueryCheck check, CancellationToken cancellationToken)
    {
        var request = new AiConfirmRequest(Guid.NewGuid(), grant.Profile.Name, grant.Database, call.Sql,
            call.Parameters.Select(p => new AiConfirmParameter(p.Name, p.Kind.ToString(), p.Text)).ToList(),
            check.Columns.Where(c => c.Decision.IsProtected)
                .SelectMany(c => c.Lineage.Branches.SelectMany(b => b.Columns).Select(s => NameOf(s.Origin ?? s.Declared)).DefaultIfEmpty(c.Lineage.Name))
                .Concat(check.ConfirmColumn is { } column ? [NameOf(column)] : []).Distinct().ToList(),
            check.ConfirmColumn is { } equality ? NameOf(equality) : null, (int)ConfirmTime.TotalSeconds);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var answer = await _confirmation.AskAsync(request, stop.Token).WaitAsync(ConfirmTime, _time, cancellationToken).ConfigureAwait(false);
            return Enum.IsDefined(answer) ? answer : AiConfirmAnswer.Unavailable;
        }
        catch (TimeoutException)
        {
            return AiConfirmAnswer.TimedOut;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            return AiConfirmAnswer.Unavailable;
        }
        finally
        {
            // Окно, на которое больше никто не смотрит, должно закрыться.
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task<QueryResultSet> ReadAsync(AiCallContext context, AiQueryCall call, AiAccessSnapshot access, AiGrant grant,
        AiLimits limits, bool wait, CancellationToken cancellationToken)
    {
        if (!limits.IsValid)
            throw new RefusedException("limit_value", "Предел должен быть больше нуля.");
        using var slot = await EnterAsync(wait ? SlotWait : TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        var result = await QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = access.ConnectionString(grant, context),
            Sql = call.Sql,
            Parameters = call.Parameters,
            MaxRows = limits.MaxRows,
            MaxCellChars = limits.MaxCellChars,
            MaxResultBytes = limits.MaxResponseBytes,
            MaxReadBytes = limits.MaxReadBytes,
            CommandTimeoutSeconds = limits.TimeoutSeconds
        }, cancellationToken).ConfigureAwait(false);
        // Сообщения сервера (PRINT, предупреждения) и текст ошибки дальше не идут.
        if (!result.Success)
        {
            var number = result.ErrorNumber ?? 0;
            throw new RefusedException("server", AiErrorText.Describe(number, result.ErrorLine, AiErrorText.Name(number, result.Error, call.Sql)))
            {
                ErrorNumber = number
            };
        }

        return result.ResultSets is [var set] ? set : throw new RefusedException("error", "Не удалось выполнить вызов.");
    }

    private async Task<IDisposable> EnterAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        for (var watch = Stopwatch.StartNew(); ; await Task.Delay(100, cancellationToken).ConfigureAwait(false))
        {
            if (_usage.TryEnter() is { } slot)
                return slot;
            if (watch.Elapsed >= wait)
                throw new RefusedException(AiRateLimitStore.ConcurrencyLimit, "Уже выполняется другой запрос ИИ. Дождитесь его ответа.");
        }
    }

    private IPseudonymProvider Pseudonyms()
    {
        lock (_gate)
            return new LocalPseudonymProvider(_key ??= _keys.Open());
    }

    private static string NameOf(ColumnOrigin column) => $"{column.Database}.{column.Schema}.{column.Table}.{column.Column}";

    /// <summary>
    /// Разбор рекурсивный: тысячи вложенных скобок или сложений переполнили бы стек и закрыли приложение.
    /// Поэтому до разбора считаются лексемы и глубина — самим лексером, он рекурсии не использует.
    /// </summary>
    private static bool IsTooComplex(string sql)
    {
        if (sql.Length > MaxSqlChars)
            return true;
        int depth = 0, count = 0;
        foreach (var token in new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _))
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment:
                    continue;
                case TSqlTokenType.LeftParenthesis or TSqlTokenType.Case:
                    depth++;
                    break;
                case TSqlTokenType.RightParenthesis or TSqlTokenType.End:
                    depth--;
                    break;
            }

            if (++count > MaxTokens || depth > MaxNesting)
                return true;
        }

        return false;
    }
}

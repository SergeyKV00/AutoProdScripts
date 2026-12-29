namespace AutoProdScripts.Core.Ai;

/// <param name="Limit">Какой лимит исчерпан; null — запрос можно выполнять.</param>
/// <param name="RetryAfterSeconds">Через сколько секунд освободится место в минутном лимите.</param>
public sealed record AiCharge(string? Limit, int RemainingQueries, int? RetryAfterSeconds = null);

/// <summary>
/// Учёт запросов и объёма ответов. Частота общая для всех процессов и лежит в базе истории; счётчики сессии
/// у чата там же (переживают перезапуск), у MCP — в памяти процесса. Один экземпляр на все инструменты.
/// </summary>
public sealed class AiRateLimitStore
{
    public const string SessionLimit = "limit:session";
    public const string RateLimit = "limit:rate";
    public const string BytesLimit = "limit:session_bytes";
    public const string ConcurrencyLimit = "limit:concurrency";

    private const long WindowMs = 60_000;

    private readonly AiHistoryStore _history;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (int Queries, long Bytes)> _memory = [];

    public AiRateLimitStore(AiHistoryStore history, TimeProvider? time = null)
    {
        _history = history;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Списать один запрос. Отказ по частоте тоже уменьшает остаток сессии, но минутное окно не продлевает.</summary>
    /// <param name="connectionId">null — подключение не разрешено: считается только сессия.</param>
    public AiCharge ChargeQuery(AiCallContext context, Guid? connectionId, AiLimits limits)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
            return _history.Write(db =>
            {
                var (queries, bytes) = Usage(db, context);
                if (queries >= limits.MaxSqlQueriesPerSession)
                    return new AiCharge(SessionLimit, 0);
                Save(db, context, queries + 1, bytes, now);
                var left = limits.MaxSqlQueriesPerSession - queries - 1;
                if (connectionId is not { } id)
                    return new AiCharge(null, left);

                var key = AiHistoryStore.Key(id);
                db.Execute("DELETE FROM rate_events WHERE at <= $old;", ("$old", now - WindowMs));
                var events = db.Read("SELECT at FROM rate_events WHERE connection_id = $id ORDER BY at;", r => r.GetInt64(0), ("$id", key));
                if (events.Count >= limits.MaxSqlQueriesPerMinutePerConnection)
                {
                    var free = events[events.Count - limits.MaxSqlQueriesPerMinutePerConnection] + WindowMs - now;
                    return new AiCharge(RateLimit, left, (int)Math.Clamp((free + 999) / 1000, 1, 60));
                }

                db.Execute("INSERT INTO rate_events (connection_id, at) VALUES ($id, $now);", ("$id", key), ("$now", now));
                return new AiCharge(null, left);
            });
        }
    }

    /// <summary>Сколько байт ответов ещё можно отдать в этой сессии.</summary>
    public long RemainingBytes(AiCallContext context, AiLimits limits)
    {
        lock (_gate)
            return Math.Max(0, limits.MaxSessionBytes - _history.Write(db => Usage(db, context).Bytes));
    }

    /// <summary>Сколько запросов SQL осталось в этой сессии.</summary>
    public int RemainingQueries(AiCallContext context, AiLimits limits)
    {
        lock (_gate)
            return Math.Max(0, limits.MaxSqlQueriesPerSession - _history.Write(db => Usage(db, context).Queries));
    }

    /// <returns>false — ответ не помещается в остаток, отдавать его нельзя.</returns>
    public bool TryAddBytes(AiCallContext context, long size, AiLimits limits)
    {
        lock (_gate)
        {
            return _history.Write(db =>
            {
                var (queries, bytes) = Usage(db, context);
                if (size > limits.MaxSessionBytes - bytes)
                    return false;
                Save(db, context, queries, bytes + size, _time.GetUtcNow().ToUnixTimeMilliseconds());
                return true;
            });
        }
    }

    /// <summary>Занять единственное место для выполнения SQL у этого пользователя Windows.</summary>
    /// <returns>null — место занято, в том числе другим процессом.</returns>
    public IDisposable? TryEnter()
    {
        try
        {
            // Без общего доступа: второй открыть не сможет, а после сбоя процесса Windows закроет файл сама.
            return new FileStream(Path.Combine(_history.Directory, "ai-query.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
        {
            return null;
        }
    }

    private (int Queries, long Bytes) Usage(AiHistoryStore.Session db, AiCallContext context) =>
        context.Source == AiCallSource.Mcp
            ? _memory.GetValueOrDefault(context.SessionId)
            : db.Read("SELECT queries, bytes FROM session_usage WHERE session_id = $id;", r => (r.GetInt32(0), r.GetInt64(1)),
                ("$id", AiHistoryStore.Key(context.SessionId))).FirstOrDefault();

    private void Save(AiHistoryStore.Session db, AiCallContext context, int queries, long bytes, long now)
    {
        if (context.Source == AiCallSource.Mcp)
        {
            _memory[context.SessionId] = (queries, bytes);
            return;
        }

        db.Execute("""
            INSERT INTO session_usage (session_id, queries, bytes, used_at) VALUES ($id, $queries, $bytes, $now)
            ON CONFLICT (session_id) DO UPDATE SET queries = $queries, bytes = $bytes, used_at = $now;
            """, ("$id", AiHistoryStore.Key(context.SessionId)), ("$queries", queries), ("$bytes", bytes), ("$now", now));
    }
}

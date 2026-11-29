using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Diagnostics;

public enum ActivityKind
{
    /// <summary>Действие пользователя или программы.</summary>
    Action,

    /// <summary>Служебное обращение к серверу.</summary>
    SystemQuery
}

public enum ActivityLevel
{
    Info,
    Warning,
    Error
}

/// <param name="Id">Растёт от записи к записи — по нему панель дочитывает новое.</param>
/// <param name="Details">Текст служебного запроса или подробности; у обычных действий — null.</param>
public sealed record ActivityEntry(
    long Id,
    DateTime Time,
    ActivityKind Kind,
    ActivityLevel Level,
    string Message,
    string? Details);

/// <summary>
/// Журнал панели логов. Живёт только в памяти, на диск не пишется. Пароли, строки подключения,
/// тексты запросов пользователя, значения его параметров и результаты сюда не передаются.
/// </summary>
public sealed class ActivityLog
{
    public const int Capacity = 1000;

    public static ActivityLog Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Queue<ActivityEntry> _entries = new();
    private long _lastId;

    /// <summary>Может вызываться из фонового потока.</summary>
    public event Action? Changed;

    public void Action(string message, ActivityLevel level = ActivityLevel.Info) =>
        Add(ActivityKind.Action, level, message, null);

    public void SystemQuery(string message, string? details = null, ActivityLevel level = ActivityLevel.Info) =>
        Add(ActivityKind.SystemQuery, level, message, details);

    /// <summary>Записи новее указанной, от старых к новым.</summary>
    public IReadOnlyList<ActivityEntry> After(long id)
    {
        lock (_sync)
            return _entries.Where(e => e.Id > id).ToList();
    }

    public void Clear()
    {
        lock (_sync)
            _entries.Clear();
        Changed?.Invoke();
    }

    private void Add(ActivityKind kind, ActivityLevel level, string message, string? details)
    {
        lock (_sync)
        {
            _entries.Enqueue(new ActivityEntry(++_lastId, DateTime.Now, kind, level, message, details));
            while (_entries.Count > Capacity)
                _entries.Dequeue();
        }

        Changed?.Invoke();
    }

    /// <summary>«сервер · база» — из строки подключения в журнал берётся только это.</summary>
    public static string Target(string connectionString)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString);
            return builder.InitialCatalog.Length > 0 ? $"{builder.DataSource} · {builder.InitialCatalog}" : builder.DataSource;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException)
        {
            return "сервер";
        }
    }

    public static string Duration(Stopwatch watch) => $"{watch.ElapsedMilliseconds} мс";
}

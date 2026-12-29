namespace AutoProdScripts.Core.Ai;

/// <summary>Пределы для ИИ. Хранятся в политике, меняет их только приложение. Выключить предел нулём нельзя.</summary>
public sealed class AiLimits
{
    public int MaxSqlQueriesPerSession { get; set; } = 30;

    /// <summary>Чат и MCP вместе.</summary>
    public int MaxSqlQueriesPerMinutePerConnection { get; set; } = 10;

    /// <summary>Объём ответов всех инструментов за сессию.</summary>
    public long MaxSessionBytes { get; set; } = 4 * 1024 * 1024;

    public int MaxResponseBytes { get; set; } = 256 * 1024;
    public int MaxCellChars { get; set; } = 2_000;
    public int MaxReadBytes { get; set; } = 4 * 1024 * 1024;
    public int MaxRows { get; set; } = 200;
    public int TimeoutSeconds { get; set; } = 30;

    internal bool IsValid =>
        MaxSqlQueriesPerSession >= 1 && MaxSqlQueriesPerMinutePerConnection >= 1 && MaxSessionBytes >= 1
        && MaxResponseBytes is >= 1 and <= 1024 * 1024
        && MaxCellChars is >= 1 and <= 8_000
        && MaxReadBytes is >= 1 and <= 16 * 1024 * 1024
        && MaxRows is >= 1 and <= 2_000
        && TimeoutSeconds is >= 1 and <= 120;

    /// <summary>Пределы одного вызова: просьба модели может только уменьшить настройку.</summary>
    /// <returns>null — в просьбе есть ноль или отрицательное число.</returns>
    internal AiLimits? Reduce(AiRequestedLimits? requested)
    {
        requested ??= new AiRequestedLimits();
        if (new[] { requested.Rows, requested.CellChars, requested.ResponseBytes, requested.TimeoutSeconds }.Any(v => v <= 0))
            return null;
        return new AiLimits
        {
            MaxSqlQueriesPerSession = MaxSqlQueriesPerSession,
            MaxSqlQueriesPerMinutePerConnection = MaxSqlQueriesPerMinutePerConnection,
            MaxSessionBytes = MaxSessionBytes,
            MaxReadBytes = MaxReadBytes,
            MaxRows = Math.Min(MaxRows, requested.Rows ?? MaxRows),
            MaxCellChars = Math.Min(MaxCellChars, requested.CellChars ?? MaxCellChars),
            MaxResponseBytes = Math.Min(MaxResponseBytes, requested.ResponseBytes ?? MaxResponseBytes),
            TimeoutSeconds = Math.Min(TimeoutSeconds, requested.TimeoutSeconds ?? TimeoutSeconds)
        };
    }
}

/// <summary>Желаемые моделью пределы; null — как в настройке.</summary>
public sealed record AiRequestedLimits(int? Rows = null, int? CellChars = null, int? ResponseBytes = null, int? TimeoutSeconds = null);

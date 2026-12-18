using System.Text.Json.Serialization;

namespace AutoProdScripts.Core.Library;

/// <summary>
/// Откуда параметр шага берёт значение. Без записи — из общего параметра с тем же именем.
/// </summary>
public sealed class ChainBinding
{
    public string Parameter { get; set; } = string.Empty;

    /// <summary>Id шага, из результата которого берётся значение. null — общий параметр.</summary>
    public Guid? FromStep { get; set; }

    /// <summary>Имя колонки (для шага) или общего параметра.</summary>
    public string Source { get; set; } = string.Empty;

    public ChainBinding Clone() => (ChainBinding)MemberwiseClone();
}

public enum ChainStepKind
{
    /// <summary>Скрипт «только чтение», который выполняется на сервере.</summary>
    Query,

    /// <summary>Формирование SQL: готовит текст по шаблону. К серверу не обращается и ничего не выполняет.</summary>
    SqlTemplate
}

public sealed class ChainStep
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ChainStepKind Kind { get; set; }

    [JsonIgnore]
    public bool IsTemplate => Kind == ChainStepKind.SqlTemplate;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ScriptId { get; set; }

    /// <summary>
    /// Скрипт, хранящийся только в этой цепочке. Если задан, <see cref="ScriptId"/> не используется.
    /// У шага «Формирование SQL» здесь всегда шаблон — <see cref="Chains.SqlTemplate"/>.
    /// </summary>
    public LibraryScript? Inline { get; set; }

    /// <summary>Пусто — подключение, указанное в самом скрипте.</summary>
    public Guid? ConnectionId { get; set; }

    public string ConnectionName { get; set; } = string.Empty;

    private string _database = string.Empty;

    /// <summary>
    /// База шага на выбранном подключении; пусто — база самого подключения. Подставляется только
    /// при запуске шага, подключение не меняет. Для шага «по региону» не используется.
    /// </summary>
    public string Database
    {
        get => _database;
        set => _database = value?.Trim() ?? string.Empty;
    }

    /// <summary>Шаг выполняется в базе выбранного при запуске региона.</summary>
    public string RegionDatabase { get; set; } = string.Empty;

    /// <summary>
    /// Шаблон базы региона для шага: свой, а если шагу не задано ни его, ни подключения — из скрипта.
    /// Пусто — шаг идёт на обычное подключение.
    /// </summary>
    public string EffectiveRegionDatabase(LibraryScript script) =>
        RegionDatabase.Length > 0 ? RegionDatabase
        : ConnectionName.Length > 0 || ConnectionId is not null ? string.Empty
        : script.RegionDatabase;

    /// <summary>Не выполнять следующие шаги, если этот не вернул ни одной строки.</summary>
    public bool StopWhenEmpty { get; set; } = true;

    public string EmptyMessage { get; set; } = string.Empty;

    /// <summary>Имя вида #employees, под которым результат будет доступен следующим шагам.</summary>
    public string OutputTable { get; set; } = string.Empty;

    /// <summary>Источники параметров, а у шага «Формирование SQL» — плейсхолдеров (имя без скобок).</summary>
    public List<ChainBinding> Bindings { get; set; } = new();

    public ChainStep Clone()
    {
        var copy = (ChainStep)MemberwiseClone();
        copy.Bindings = Bindings.Select(b => b.Clone()).ToList();
        copy.Inline = Inline?.Clone();
        return copy;
    }
}

public sealed class LibraryChain : LibraryItem
{
    /// <summary>Общие параметры цепочки: подписи, типы и значения по умолчанию.</summary>
    public List<ScriptParameter> Parameters { get; set; } = new();

    public List<ChainStep> Steps { get; set; } = new();

    internal override int RequiredVersion => Steps.Any(s => s.IsTemplate) ? 2 : 1;

    internal override bool IsComplete =>
        base.IsComplete && Parameters is not null && Steps is not null
        && Steps.All(s => s is { ConnectionName: not null, RegionDatabase: not null, EmptyMessage: not null, OutputTable: not null, Bindings: not null }
                          && Enum.IsDefined(s.Kind)
                          && (s.Inline is null ? !s.IsTemplate : s.Inline.IsComplete));

    public LibraryChain Clone()
    {
        var copy = (LibraryChain)MemberwiseClone();
        copy.Tags = Tags.ToList();
        copy.Parameters = Parameters.Select(p => p.Clone()).ToList();
        copy.Steps = Steps.Select(s => s.Clone()).ToList();
        copy.Links = Links.Select(l => l.Clone()).ToList();
        return copy;
    }
}

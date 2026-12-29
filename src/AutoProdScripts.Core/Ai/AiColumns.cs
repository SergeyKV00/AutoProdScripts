using System.Text.Json.Serialization;

namespace AutoProdScripts.Core.Ai;

[JsonConverter(typeof(JsonStringEnumConverter<AiColumnCategory>))]
public enum AiColumnCategory
{
    Ordinary,
    Personal,

    /// <summary>Источник или содержание неизвестны — защищается как личные данные.</summary>
    Undetermined,
    Sensitive
}

/// <summary>Вид личных данных. Псевдоним бывает только у первых четырёх.</summary>
public enum PersonalKind
{
    None,
    Iin,
    Phone,
    Email,

    /// <summary>Полное ФИО в одной колонке.</summary>
    Person,

    /// <summary>Часть ФИО, адрес, документ, дата рождения и прочее: только маска.</summary>
    Other
}

[JsonConverter(typeof(JsonStringEnumConverter<AiConfidence>))]
public enum AiConfidence
{
    Low,
    Medium,
    High
}

/// <summary>Что сделать с колонкой; по возрастанию строгости.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AiColumnAction>))]
public enum AiColumnAction
{
    Pass,
    Pseudonym,

    /// <summary>[скрыто] вместо значения; NULL виден.</summary>
    Mask,

    /// <summary>Скрыта вся колонка вместе с NULL.</summary>
    Hide
}

/// <summary>Колонка объекта базы. Имена сравниваются без учёта регистра: лишнее совпадение только усиливает защиту.</summary>
public sealed record ColumnOrigin(string Database, string Schema, string Table, string Column)
{
    public bool Equals(ColumnOrigin? other) =>
        other is not null && Same(Database, other.Database) && Same(Schema, other.Schema)
        && Same(Table, other.Table) && Same(Column, other.Column);

    public override int GetHashCode() => HashCode.Combine(
        Hash(Database), Hash(Schema), Hash(Table), Hash(Column));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static int Hash(string text) => StringComparer.OrdinalIgnoreCase.GetHashCode(text);
}

/// <summary>Колонка таблицы или представления из FROM.</summary>
/// <param name="Type">Тип SQL Server, например nvarchar(50).</param>
/// <param name="Declared">Имя, под которым колонка видна запросу.</param>
/// <param name="Origin">Колонка настоящей таблицы; null — источник неизвестен.</param>
/// <param name="Forbidden">Данные из неразрешённой базы или со связанного сервера.</param>
public sealed record SourceColumn(string Type, ColumnOrigin Declared, ColumnOrigin? Origin, bool Computed = false, bool Forbidden = false);

/// <summary>Одна ветка происхождения: у UNION их несколько.</summary>
/// <param name="Direct">Значение взято из единственной колонки без изменений.</param>
/// <param name="Unknown">Связать имя с колонкой не удалось.</param>
public sealed record LineageBranch(IReadOnlyList<SourceColumn> Columns, bool Direct, bool Unknown = false);

/// <summary>Колонка результата и всё, из чего она получена.</summary>
public sealed record ColumnLineage(string Name, IReadOnlyList<LineageBranch> Branches)
{
    public static ColumnLineage UnknownColumn(string name) => new(name, [new LineageBranch([], false, true)]);
}

/// <summary>Решение по колонке. Значений в нём нет.</summary>
/// <param name="Rule">Код сработавшего правила, например name:last_name или value:iin.</param>
public sealed record ColumnDecision(
    AiColumnCategory Category, PersonalKind Kind, AiColumnAction Action, string Rule, AiConfidence Confidence,
    bool ExceptionApplied = false)
{
    public bool IsProtected => Action != AiColumnAction.Pass;
}

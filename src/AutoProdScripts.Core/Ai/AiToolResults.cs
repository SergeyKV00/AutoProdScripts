using System.Text.Json;
using System.Text.Json.Serialization;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Ai;

/// <summary>Ответ инструмента. При отказе и ошибке <see cref="Data"/> пусто, а в <see cref="Error"/> — безопасное описание.</summary>
/// <param name="ErrorNumber">Номер ошибки SQL Server, если она от сервера.</param>
/// <param name="Truncated">Показано не всё: сработал лимит или предел размера ответа.</param>
public sealed record AiToolResult<T>(AiCallStatus Status, T? Data, bool Truncated = false, string? Error = null, int? ErrorNumber = null)
    where T : class
{
    [JsonConverter(typeof(JsonStringEnumConverter<AiCallStatus>))]
    public AiCallStatus Status { get; init; } = Status;
}

/// <summary>Типы объектов, которые можно искать.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AiObjectType>))]
public enum AiObjectType
{
    Table,
    View,
    Procedure,
    Function,
    Synonym
}

public sealed record AiObject(string Schema, string Name, string Type);

/// <param name="Category">Ожидаемая категория: по имени, типу и источнику; значения не читаются.</param>
public sealed record AiColumn(string Name, string Type, bool Nullable, bool PrimaryKey, AiColumnCategory Category);

/// <param name="Kind">Первичный, уникальный или внешний (с таблицей, на которую ссылается).</param>
public sealed record AiKey(string Name, string Kind);

public sealed record AiTable(string Schema, string Name, string Type, IReadOnlyList<AiColumn> Columns, IReadOnlyList<AiKey> Keys);

/// <summary>Внешний ключ: столбцы From ссылаются на столбцы To по порядку.</summary>
public sealed record AiRelationship(
    string FromSchema, string FromTable, IReadOnlyList<string> FromColumns,
    string ToSchema, string ToTable, IReadOnlyList<string> ToColumns);

public sealed record AiRelationships(string Schema, string Table, IReadOnlyList<AiRelationship> Relationships);

internal static class AiNames
{
    public static string Of(DbObjectKind kind) => kind == DbObjectKind.TableTrigger ? "Trigger" : kind.ToString();

    public static DbObjectKind KindOf(AiObjectType type) => type switch
    {
        AiObjectType.Table => DbObjectKind.Table,
        AiObjectType.View => DbObjectKind.View,
        AiObjectType.Procedure => DbObjectKind.Procedure,
        AiObjectType.Function => DbObjectKind.Function,
        AiObjectType.Synonym => DbObjectKind.Synonym,
        _ => throw new AiDeniedException("Неизвестный тип объекта.")
    };
}

internal static class AiJson
{
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>Остаток места в ответе. Размер считается с экранированием кириллицы — это верхняя граница.</summary>
    public sealed class Budget
    {
        private int _left = MaxResponseBytes - 4 * 1024;

        public bool Truncated { get; private set; }

        /// <summary>Первые элементы, которые помещаются.</summary>
        public IReadOnlyList<T> Fit<T>(IEnumerable<T> items)
        {
            var result = new List<T>();
            foreach (var item in items)
            {
                var size = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
                if (Truncated || size > _left)
                {
                    Truncated = true;
                    break;
                }

                _left -= size;
                result.Add(item);
            }

            return result;
        }
    }
}

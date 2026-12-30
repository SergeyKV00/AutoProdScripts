using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <summary>Инструменты одного ответа. Ошибки возвращаются моделью читаемым ответом; исключение — только отмена.</summary>
internal interface IChatTools
{
    IReadOnlyList<AIFunction> Functions { get; }
    Task<JsonNode?> InvokeAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken);
}

/// <summary>
/// Инструменты базы для диалога: общий каталог, но подключение и базу задаёт диалог.
/// Здесь же метки становятся настоящими значениями — только в параметрах запроса и только на этом компьютере.
/// </summary>
internal sealed class DatabaseChatTools : IChatTools
{
    private readonly string _connection;
    private readonly string _database;
    private readonly PlaceholderMap _map;
    private readonly int _maxResultBytes;

    /// <param name="maxResultBytes">Больше в контекст модели не поместится.</param>
    public DatabaseChatTools(IAiToolService tools, IAiQueryService queries, AiCallContext context, string connection, string database,
        PlaceholderMap map, int maxResultBytes)
    {
        (_connection, _database, _map, _maxResultBytes) = (connection, database, map, maxResultBytes);
        Functions = Catalog(tools, queries, context);
    }

    /// <summary>Описания, которые получает модель в чате. Списки подключений и баз не нужны: выбирать ей не из чего.</summary>
    public static IReadOnlyList<AIFunction> Catalog(IAiToolService tools, IAiQueryService queries, AiCallContext context) =>
        AiToolCatalog.Create(tools, queries, context).Where(f => f.Name is not ("list_connections" or "list_databases")).ToList();

    public IReadOnlyList<AIFunction> Functions { get; }

    public async Task<JsonNode?> InvokeAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        try
        {
            var values = arguments.ToDictionary(a => a.Key, a => ChatJson.ToNode(a.Value));
            CheckNames(function, values);
            if (!Same(values.GetValueOrDefault("connection"), _connection) || !Same(values.GetValueOrDefault("database"), _database))
                return Refuse("scope", $"В этом разговоре доступны только подключение «{_connection}» и база «{_database}».");

            if (function.Name == AiQueryService.Tool)
                Prepare(arguments, values);
            else if (values.Values.Any(v => PlaceholderParameters.Contains(v?.ToString())))
                throw new PlaceholderException("Метка {{…}} допустима только в значении параметра db_execute_readonly.");
            return ChatJson.ToNode(await function.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false));
        }
        catch (PlaceholderException ex)
        {
            return Refuse("placeholder", ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // Сервисы исключений не бросают: сюда приходят только аргументы, которые не подошли под описание.
            return Refuse("arguments", "Неверные аргументы инструмента. Проверьте их имена и типы.");
        }
    }

    internal static JsonNode Refuse(string code, string message, AiCallStatus status = AiCallStatus.Denied) =>
        new JsonObject { ["status"] = status.ToString(), ["error"] = message, ["code"] = code };

    private static bool Same(JsonNode? value, string expected) =>
        value is JsonValue text && text.GetValueKind() == JsonValueKind.String && text.GetValue<string>().Equals(expected, StringComparison.OrdinalIgnoreCase);

    private static void CheckNames(AIFunction function, Dictionary<string, JsonNode?> values)
    {
        var schema = function.JsonSchema;
        var known = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var required = schema.TryGetProperty("required", out var list) ? list.EnumerateArray().Select(r => r.GetString()!) : [];
        if (values.Keys.Any(k => !known.Contains(k)) || required.Any(r => !values.ContainsKey(r)))
            throw new ArgumentException("Имена аргументов.");
    }

    private void Prepare(AIFunctionArguments arguments, Dictionary<string, JsonNode?> values)
    {
        var sql = values["sql"]!.GetValue<string>();
        var parameters = values.GetValueOrDefault("parameters")?.Deserialize<AiQueryParameter[]>(AIJsonUtilities.DefaultOptions) ?? [];
        if (values.Any(v => v.Key is not ("sql" or "parameters") && PlaceholderParameters.Contains(v.Value?.ToString())))
            throw new PlaceholderException("Метка {{…}} допустима только в значении параметра.");
        arguments["parameters"] = PlaceholderParameters.Resolve(sql, parameters, _database, _map).ToArray();
        var asked = values.GetValueOrDefault("maxResponseBytes")?.GetValue<int>();
        arguments["maxResponseBytes"] = asked is { } size ? Math.Min(size, _maxResultBytes) : _maxResultBytes;
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <param name="VisibleFrom">Номер сообщения, с которого модель видит разговор; null — видит весь.</param>
internal sealed record ChatContext(IReadOnlyList<ChatMessage> Messages, int? VisibleFrom);

/// <summary>Собирает историю для модели так, чтобы она помещалась: сначала уходят старые ответы инструментов, затем старые сообщения.</summary>
internal static class ChatContextBuilder
{
    /// <summary>Если размер контекста не указан. Больше брать рискованно: сервер мог бы молча отрезать начало с правилами.</summary>
    private const int DefaultContext = 32_000;

    /// <summary>Нижняя оценка: русский текст занимает больше токенов, чем английский.</summary>
    private const int CharsPerToken = 2;

    /// <summary>Обычное число знаков на токен в русских правилах и JSON: для прикидки расхода, а не для пределов.</summary>
    private const int UsualCharsPerToken = 3;

    private const string Removed = """{"note":"Старый ответ убран, чтобы поместился разговор. Если он нужен, вызовите инструмент снова."}""";

    /// <summary>Сколько знаков остаётся на историю после правил, инструментов и места под ответ.</summary>
    public static int Budget(int? contextSize, string rules, IReadOnlyList<AIFunction> tools)
    {
        var tokens = contextSize ?? DefaultContext;
        var total = (tokens - Math.Min(8_000, tokens / 4)) * CharsPerToken;
        return Math.Max(1_000, total - rules.Length - SizeOf(tools));
    }

    /// <summary>Примерный размер запроса в токенах, без ответа.</summary>
    public static int Tokens(IEnumerable<ChatMessage> messages, string? rules, IEnumerable<AIFunctionDeclaration> tools) =>
        (messages.Sum(Size) + (rules?.Length ?? 0) + SizeOf(tools)) / UsualCharsPerToken;

    private static int SizeOf(IEnumerable<AIFunctionDeclaration> tools) => tools.Sum(t => t.Name.Length + t.Description.Length + t.JsonSchema.GetRawText().Length);

    public static ChatContext Build(IReadOnlyList<ChatMessageRecord> history, PlaceholderMap map, int budget, bool withTools)
    {
        // Вопрос вместе с ответами на него: вызов без ответа или ответ без вызова серверы не принимают.
        var turns = new List<(int Number, List<ChatMessage> Messages)>();
        foreach (var message in history)
        {
            if (message.Author == ChatAuthor.User || turns.Count == 0)
                turns.Add((message.Number, []));
            turns[^1].Messages.AddRange(Convert(message, map, withTools));
        }

        var all = Strip(turns.SelectMany(t => t.Messages).ToList(), budget);
        var skip = 0;
        while (skip < turns.Count - 1 && all.Skip(turns.Take(skip).Sum(t => t.Messages.Count)).Sum(Size) > budget)
            skip++;
        return new ChatContext(all.Skip(turns.Take(skip).Sum(t => t.Messages.Count)).ToList(), skip > 0 ? turns[skip].Number : null);
    }

    /// <summary>Убирает ответы инструментов, начиная со старых, пока не поместится. Последние ответы остаются всегда.</summary>
    public static List<ChatMessage> Strip(IReadOnlyList<ChatMessage> messages, int budget)
    {
        var result = messages.ToList();
        var size = result.Sum(Size);
        var last = result.FindLastIndex(m => m.Role != ChatRole.Tool);
        for (var i = 0; i < last && size > budget; i++)
        {
            if (result[i].Role != ChatRole.Tool)
                continue;
            size -= Size(result[i]);
            result[i] = new ChatMessage(ChatRole.Tool, result[i].Contents.Select(c =>
                c is FunctionResultContent { Result: string { Length: > 200 } } r ? new FunctionResultContent(r.CallId, Removed) : c).ToList());
            size += Size(result[i]);
        }

        return result;
    }

    private static IEnumerable<ChatMessage> Convert(ChatMessageRecord message, PlaceholderMap map, bool withTools)
    {
        // Повторно: с тех пор пользователь мог скрыть новое, а разрешения прежнего запуска больше не действуют.
        var text = MessagePrivacyFilter.Clean(message.Text, map);
        if (message.Author == ChatAuthor.User)
        {
            yield return new ChatMessage(ChatRole.User, text);
            yield break;
        }

        if (message.State != ChatMessageState.Ready && text.Length > 0)
            text += "\n[ответ прерван]";
        var calls = withTools ? message.Results : [];
        var contents = new List<AIContent>();
        if (text.Length > 0)
            contents.Add(new TextContent(text));
        // Свои номера вызовов: у другого сервера они могли повторяться или быть в другом виде.
        string Id(ChatToolResult call) => $"call_{message.Number}_{call.Position}";
        contents.AddRange(calls.Select(c => new FunctionCallContent(Id(c), c.Tool, Arguments(c.Arguments, map))));
        if (contents.Count > 0)
            yield return new ChatMessage(ChatRole.Assistant, contents);
        foreach (var call in calls)
        {
            yield return new ChatMessage(ChatRole.Tool, [new FunctionResultContent(Id(call), call.Result is { } result
                ? ChatJson.ToText(MessagePrivacyFilter.CleanJson(JsonNode.Parse(result), map))
                : ChatJson.ToText(DatabaseChatTools.Refuse("cancelled", "Вызов отменён.", AiCallStatus.Cancelled)))]);
        }
    }

    private static Dictionary<string, object?> Arguments(string json, PlaceholderMap map) =>
        MessagePrivacyFilter.CleanJson(JsonNode.Parse(json), map) is JsonObject item
            ? item.ToDictionary(p => p.Key, object? (p) => p.Value?.DeepClone()) : [];

    private static int Size(ChatMessage message) => message.Contents.Sum(c => c switch
    {
        TextContent text => text.Text.Length,
        FunctionCallContent call => call.Name.Length + JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions).Length,
        FunctionResultContent { Result: string text } => text.Length,
        _ => 0
    }) + 20;
}

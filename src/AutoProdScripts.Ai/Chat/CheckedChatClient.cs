using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <summary>В сеть пытались отправить текст, который не прошёл проверку. Самого текста здесь нет.</summary>
public sealed class UncheckedMessageException()
    : Exception("Сообщение не отправлено: в нём остались данные, которые нельзя показывать модели.");

/// <summary>
/// Единственный выход в сеть. Всё, что пишет не модель, должно быть уже обезличено — иначе запрос не уходит.
/// Текст самой модели в продолжении цикла обезличивается здесь.
/// </summary>
internal sealed class CheckedChatClient(IChatClient inner, PlaceholderMap map) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Check(messages), Check(options), cancellationToken);

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in base.GetStreamingResponseAsync(Check(messages), Check(options), cancellationToken).ConfigureAwait(false))
            yield return update;
    }

    private List<ChatMessage> Check(IEnumerable<ChatMessage> messages) => messages.Select(m => new ChatMessage(m.Role,
        m.Contents.Select(c => m.Role == ChatRole.Assistant ? FromModel(c) : FromApp(c)).OfType<AIContent>().ToList())).ToList();

    // Новые объекты, а не прежние: у прежних внутри остаётся исходный ответ поставщика, и адаптер отправил бы его.
    private AIContent? FromModel(AIContent content) => content switch
    {
        TextReasoningContent reasoning => new TextReasoningContent(MessagePrivacyFilter.Clean(reasoning.Text, map)) { ProtectedData = reasoning.ProtectedData },
        TextContent text => new TextContent(MessagePrivacyFilter.Clean(text.Text, map)),
        FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, call.Arguments?.ToDictionary(
            a => a.Key, object? (a) => MessagePrivacyFilter.CleanJson(ChatJson.ToNode(a.Value), map))),
        UsageContent => null,
        _ => throw new UncheckedMessageException()
    };

    private AIContent FromApp(AIContent content)
    {
        switch (content)
        {
            case TextContent text when MessagePrivacyFilter.IsClean(text.Text, map):
                return new TextContent(text.Text);
            case FunctionResultContent { Result: string text } result when IsCleanJson(text):
                return new FunctionResultContent(result.CallId, text);
            default:
                throw new UncheckedMessageException();
        }
    }

    private ChatOptions? Check(ChatOptions? options)
    {
        if (options is null)
            return null;
        // Только свои инструменты: поиск в интернете и другие встроенные выполнял бы поставщик.
        if (options.Instructions is { } rules && !MessagePrivacyFilter.IsClean(rules, map)
            || options.Tools?.Any(t => t is not AIFunctionDeclaration || !MessagePrivacyFilter.IsClean(t.Description, map)) == true)
            throw new UncheckedMessageException();
        var copy = options.Clone();
        copy.ConversationId = null;
        copy.AdditionalProperties = null;
        return copy;
    }

    private bool IsCleanJson(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            return JsonNode.DeepEquals(node, MessagePrivacyFilter.CleanJson(node, map));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return MessagePrivacyFilter.IsClean(text, map);
        }
    }
}

internal static class ChatJson
{
    // Кириллица без \u: иначе текст занимает в контексте модели в несколько раз больше места.
    private static readonly JsonSerializerOptions Compact = new(AIJsonUtilities.DefaultOptions) { WriteIndented = false };

    public static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        JsonElement element => JsonSerializer.SerializeToNode(element, Compact),
        _ => JsonSerializer.SerializeToNode(value, Compact)
    };

    public static string ToText(JsonNode? node) => node?.ToJsonString(Compact) ?? "null";
}

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace AutoProdScripts.Core.Ai;

public enum ChatAuthor
{
    User,
    Assistant
}

public enum ChatMessageState
{
    Ready,

    /// <summary>Остановлено пользователем: текст неполный.</summary>
    Stopped,
    Error
}

/// <param name="Id">Он же — сессия вызовов инструментов и лимитов.</param>
/// <param name="ProviderId">Последнее подключение к модели.</param>
public sealed record ChatInfo(
    Guid Id, string Title, Guid? ConnectionId, string? Database, Guid? ProviderId, string? Model,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Messages, long InputTokens, long OutputTokens);

/// <param name="Result">null — вызов не закончился.</param>
/// <param name="AiCallId">Запись вызова в истории; null — до сервиса не дошёл или запись уже удалена.</param>
public sealed record ChatToolResult(int Position, string ProviderCall, string Tool, string Arguments, string? Result, long? AiCallId);

public sealed record ChatMessageRecord(
    long Id, int Number, ChatAuthor Author, string Text, ChatMessageState State, Guid? ProviderId, string? Model,
    long? InputTokens, long? OutputTokens, int Replacements, IReadOnlyList<ChatToolResult> Results);

/// <summary>Вызов, который попросила модель. Аргументы — как пришли: очищает их хранилище.</summary>
public sealed record ChatToolRequest(string ProviderCall, string Tool, JsonNode? Arguments);

public sealed record ChatNewMessage(
    ChatAuthor Author, string Text, ChatMessageState State = ChatMessageState.Ready, Guid? ProviderId = null, string? Model = null,
    long? InputTokens = null, long? OutputTokens = null, int Replacements = 0)
{
    public IReadOnlyList<ChatToolRequest> Calls { get; init; } = [];
}

/// <summary>
/// Диалоги в ai-history.db. Любой текст перед записью проходит <see cref="MessagePrivacyFilter"/> здесь же,
/// поэтому настоящих значений в файле нет; соответствие меток не сохраняется.
/// </summary>
public sealed class ChatStore(AiHistoryStore history, TimeProvider? time = null)
{
    private const int MaxTitle = 60;
    private const string Untitled = "Новый диалог";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public ChatInfo Create(Guid? connectionId, string? database, Guid? providerId, string? model)
    {
        var id = Guid.NewGuid();
        history.Write(db =>
        {
            db.Execute("""
                INSERT INTO chats (id, title, connection_id, database_name, provider_id, model, created_at, updated_at)
                VALUES ($id, $title, $connection, $database, $provider, $model, $now, $now);
                """,
                ("$id", AiHistoryStore.Key(id)), ("$title", Untitled), ("$connection", Key(connectionId)), ("$database", database),
                ("$provider", Key(providerId)), ("$model", model), ("$now", Now()));
            return 0;
        });
        return Find(id)!;
    }

    /// <summary>Диалоги, последние — первыми.</summary>
    public IReadOnlyList<ChatInfo> GetAll() => Chats(null);

    public ChatInfo? Find(Guid id) => Chats(id).FirstOrDefault();

    /// <summary>Сменить модель. История, подключение к базе и счётчики остаются.</summary>
    public void SetModel(Guid id, Guid providerId, string model) => history.Write(db =>
    {
        db.Execute("UPDATE chats SET provider_id = $provider, model = $model WHERE id = $id;",
            ("$id", AiHistoryStore.Key(id)), ("$provider", Key(providerId)), ("$model", model));
        return 0;
    });

    /// <summary>Удалить диалог с сообщениями и ответами инструментов. Записи о вызовах остаются.</summary>
    public void Delete(Guid id) => history.Write(db =>
    {
        db.Execute("DELETE FROM chats WHERE id = $id;", ("$id", AiHistoryStore.Key(id)));
        return 0;
    });

    /// <summary>Дописать сообщение. Вызовы записываются сразу, их ответы — по мере готовности.</summary>
    /// <returns>Id сообщения.</returns>
    /// <exception cref="InvalidOperationException">Диалог удалён.</exception>
    public long Add(Guid chatId, ChatNewMessage message, PlaceholderMap map)
    {
        var text = MessagePrivacyFilter.Clean(message.Text, map);
        var calls = message.Calls.Select(c => (c.ProviderCall, Tool: MessagePrivacyFilter.Clean(c.Tool, map), Arguments: ToText(c.Arguments, map))).ToList();
        return history.Write(db =>
        {
            var chat = AiHistoryStore.Key(chatId);
            db.Execute("""
                UPDATE chats SET messages = messages + 1, updated_at = $now, input_tokens = input_tokens + $input, output_tokens = output_tokens + $output
                WHERE id = $id;
                """, ("$id", chat), ("$now", Now()), ("$input", message.InputTokens ?? 0), ("$output", message.OutputTokens ?? 0));
            var id = db.Read("""
                INSERT INTO chat_messages (chat_id, number, author, text, state, provider_id, model, input_tokens, output_tokens, replacements, created_at)
                SELECT c.id, (SELECT COALESCE(MAX(m.number), 0) + 1 FROM chat_messages AS m WHERE m.chat_id = c.id),
                       $author, $text, $state, $provider, $model, $input, $output, $replacements, $now
                FROM chats AS c WHERE c.id = $id
                RETURNING id;
                """, r => r.GetInt64(0),
                ("$id", chat), ("$author", message.Author.ToString()), ("$text", text), ("$state", message.State.ToString()),
                ("$provider", Key(message.ProviderId)), ("$model", message.Model), ("$input", message.InputTokens),
                ("$output", message.OutputTokens), ("$replacements", message.Replacements), ("$now", Now())) is [var added]
                ? added : throw new InvalidOperationException("Диалог удалён.");
            if (message.Author == ChatAuthor.User)
            {
                db.Execute("UPDATE chats SET title = $title WHERE id = $id AND title = $empty;",
                    ("$id", chat), ("$title", Title(text)), ("$empty", Untitled));
            }

            for (var i = 0; i < calls.Count; i++)
            {
                db.Execute("INSERT INTO chat_results (message_id, position, provider_call, tool, arguments) VALUES ($id, $position, $call, $tool, $arguments);",
                    ("$id", id), ("$position", i), ("$call", calls[i].ProviderCall), ("$tool", calls[i].Tool), ("$arguments", calls[i].Arguments));
            }

            return id;
        });
    }

    /// <summary>Записать ответ инструмента.</summary>
    /// <param name="position">Номер вызова в сообщении: свои номера серверы иногда повторяют.</param>
    public void SaveResult(long messageId, int position, JsonNode? result, long? aiCallId, PlaceholderMap map)
    {
        var text = ToText(result, map);
        history.Write(db =>
        {
            db.Execute("UPDATE chat_results SET result = $result, call_id = $ai WHERE message_id = $id AND position = $position;",
                ("$id", messageId), ("$position", position), ("$result", text), ("$ai", aiCallId));
            return 0;
        });
    }

    /// <summary>Последний вызов инструмента в диалоге; null — их ещё не было.</summary>
    public long? LastCallId(Guid chatId) => history.Write(db => db.Read("SELECT MAX(id) FROM calls WHERE session_id = $id;",
        r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0), ("$id", AiHistoryStore.Key(chatId)))[0]);

    public IReadOnlyList<ChatMessageRecord> Messages(Guid chatId) => history.Write(db =>
    {
        var id = ("$id", (object?)AiHistoryStore.Key(chatId));
        var results = db.Read("""
            SELECT r.message_id, r.position, r.provider_call, r.tool, r.arguments, r.result, r.call_id
            FROM chat_results AS r JOIN chat_messages AS m ON m.id = r.message_id WHERE m.chat_id = $id ORDER BY r.message_id, r.position;
            """, r => (Message: r.GetInt64(0), Result: new ChatToolResult(r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), Text(r, 5), Number(r, 6))), id)
            .ToLookup(r => r.Message, r => r.Result);
        return db.Read("""
            SELECT id, number, author, text, state, provider_id, model, input_tokens, output_tokens, replacements
            FROM chat_messages WHERE chat_id = $id ORDER BY number;
            """, r => new ChatMessageRecord(r.GetInt64(0), r.GetInt32(1), Enum.Parse<ChatAuthor>(r.GetString(2)), r.GetString(3),
            Enum.Parse<ChatMessageState>(r.GetString(4)), Id(r, 5), Text(r, 6), Number(r, 7), Number(r, 8), r.GetInt32(9),
            results[r.GetInt64(0)].ToList()), id);
    });

    private List<ChatInfo> Chats(Guid? id) => history.Write(db => db.Read("""
        SELECT id, title, connection_id, database_name, provider_id, model, created_at, updated_at, messages, input_tokens, output_tokens
        FROM chats WHERE $id IS NULL OR id = $id ORDER BY updated_at DESC, rowid DESC;
        """, r => new ChatInfo(Guid.Parse(r.GetString(0)), r.GetString(1), Id(r, 2), Text(r, 3), Id(r, 4), Text(r, 5),
        DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(7)),
        r.GetInt32(8), r.GetInt64(9), r.GetInt64(10)), ("$id", Key(id))));

    private static string ToText(JsonNode? node, PlaceholderMap map) => MessagePrivacyFilter.CleanJson(node, map)?.ToJsonString(Json) ?? "null";

    /// <summary>Начало первого сообщения одной строкой; метка не разрезается.</summary>
    private static string Title(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length <= MaxTitle)
            return line.Length == 0 ? Untitled : line;
        var end = MaxTitle;
        foreach (System.Text.RegularExpressions.Match label in PlaceholderMap.Label().Matches(line))
            if (label.Index < end && label.Index + label.Length > end)
                end = label.Index;
        return line[..end].TrimEnd() + "…";
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();
    private static string? Key(Guid? id) => id is { } value ? AiHistoryStore.Key(value) : null;
    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    private static long? Number(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    private static Guid? Id(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : Guid.Parse(r.GetString(i));
}

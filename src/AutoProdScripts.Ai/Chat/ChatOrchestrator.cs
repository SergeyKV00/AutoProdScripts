using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <summary>Открытый диалог. Значения за метками живут, пока он открыт.</summary>
public sealed class ChatSession
{
    internal ChatSession(Guid id, PlaceholderMap? placeholders = null)
    {
        Id = id;
        Placeholders = placeholders ?? new PlaceholderMap();
    }

    public Guid Id { get; }
    public ChatMode Mode { get; set; }
    public PlaceholderMap Placeholders { get; }

    internal int Busy;
}

/// <summary>
/// Ведёт диалог: проверка сообщения, история, инструменты, ответ. О конкретных поставщиках не знает.
/// SQL из текста ответа никогда не выполняется: к базе ведут только инструменты и подтверждение пользователя.
/// </summary>
public sealed class ChatOrchestrator(
    ChatProviderRegistry registry, ChatProviderStore providers, ChatStore chats, AiAccess access, IAiToolService tools, IAiQueryService queries,
    TimeProvider? time = null)
{
    /// <summary>Новый диалог. Подключение к базе потом не меняется.</summary>
    /// <param name="connection">Имя разрешённого подключения; null — без базы.</param>
    /// <param name="placeholders">Метки, которые пользователь уже видел в <see cref="Preview"/> до создания диалога.</param>
    /// <exception cref="AiDeniedException">База не разрешена.</exception>
    public ChatSession Create(Guid providerId, string? connection = null, string? database = null, PlaceholderMap? placeholders = null)
    {
        var profile = Profile(providerId);
        AiGrant? grant = connection is null || database is null ? null : access.Load().Database(connection, database);
        var chat = chats.Create(grant?.Profile.Id, grant?.Database, profile.Id, profile.Model);
        return new ChatSession(chat.Id, placeholders) { Mode = grant is null ? ChatMode.TextOnly : ChatMode.Database };
    }

    /// <summary>Продолжить сохранённый диалог.</summary>
    public ChatSession Open(Guid chatId)
    {
        var chat = chats.Find(chatId) ?? throw new ChatRefusedException("setup", "Диалог удалён.");
        var session = new ChatSession(chat.Id) { Mode = chat.Database is null ? ChatMode.TextOnly : ChatMode.Database };
        // Прежние метки заняты: новое значение не должно совпасть с забытым.
        foreach (var message in chats.Messages(chatId))
        {
            session.Placeholders.Reserve(message.Text);
            foreach (var result in message.Results)
            {
                session.Placeholders.Reserve(result.Arguments);
                session.Placeholders.Reserve(result.Result ?? string.Empty);
            }
        }

        return session;
    }

    /// <summary>Сменить модель; история и подключение к базе остаются.</summary>
    public void SetModel(ChatSession session, Guid providerId, string model) => chats.SetModel(session.Id, Profile(providerId).Id, model);

    /// <summary>Отправить сообщение. Перебирать до конца; отмена завершает перебор событием <see cref="ChatFinished"/>.</summary>
    /// <exception cref="ChatRefusedException">Ничего не отправлено и не записано.</exception>
    public async IAsyncEnumerable<ChatEvent> SendAsync(
        ChatSession session, ChatDraft draft, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref session.Busy, 1) != 0)
            throw new ChatRefusedException("busy", "Модель ещё отвечает на прошлое сообщение.");
        try
        {
            var chat = chats.Find(session.Id) ?? throw new ChatRefusedException("setup", "Диалог удалён.");
            var profile = Profile(chat.ProviderId ?? throw new ChatRefusedException("setup", "Выберите модель."));
            profile.Model = chat.Model ?? profile.Model;
            var provider = registry.Get(profile.Kind);
            if (!profile.HasConsent)
                throw new ChatRefusedException("consent", "Подтвердите, что сообщения можно отправлять на адрес этого подключения.");
            var withTools = session.Mode == ChatMode.Database;
            if (withTools && !profile.AllowsDatabase(profile.Model, provider.Version))
                throw new ChatRefusedException("not_verified", "Модель ещё не прошла проверку вызова инструментов. Проверьте её или продолжите без доступа к базе.");

            var (rules, chatTools, budget) = Setup(session, chat, profile, withTools);
            var (text, replacements) = Filter(draft, session.Placeholders);
            using var client = CreateClient(provider, profile);

            chats.Add(chat.Id, new ChatNewMessage(ChatAuthor.User, text, Replacements: replacements), session.Placeholders);
            var context = ChatContextBuilder.Build(chats.Messages(chat.Id), session.Placeholders, budget, withTools);
            yield return new ChatSent(text, replacements, context.VisibleFrom);

            var request = new ChatTurnRequest(provider, client, session.Placeholders, rules, context.Messages, budget)
            {
                Tools = chatTools,
                Time = time ?? TimeProvider.System,
                Log = new Log(chats, chat.Id, profile, session.Placeholders)
            };
            await foreach (var item in ChatTurn.RunAsync(request, cancellationToken).ConfigureAwait(false))
            {
                // Модель, которая перестала соблюдать формат, больше не считается проверенной.
                if (item is ChatFinished { ErrorKind: ProviderErrorKind.ToolFormat })
                    providers.ResetCheck(profile.Id, profile.Model);
                yield return item;
            }
        }
        finally
        {
            Volatile.Write(ref session.Busy, 0);
        }
    }

    /// <summary>Один ответ без диалога и истории: им же пользуется проверка возможностей.</summary>
    internal static IAsyncEnumerable<ChatEvent> RunAsync(ChatTurnRequest request, CancellationToken cancellationToken) =>
        ChatTurn.RunAsync(request, cancellationToken);

    private (string Rules, IChatTools? Tools, int Budget) Setup(ChatSession session, ChatInfo chat, ChatProviderProfile profile, bool withTools)
    {
        if (!withTools)
            return (ChatRules.TextOnly, null, ChatContextBuilder.Budget(profile.ContextSize, ChatRules.TextOnly, []));

        // Имя подключения могли изменить, а доступ отозвать.
        var closed = new ChatRefusedException("setup", "Доступ ИИ к базе этого диалога закрыт. Продолжить можно без базы.");
        string name;
        try
        {
            var snapshot = access.Load();
            name = snapshot.ConnectionNames().FirstOrDefault(n => snapshot.Connection(n).Profile.Id == chat.ConnectionId) ?? throw closed;
            snapshot.Database(name, chat.Database ?? throw closed);
        }
        catch (AiDeniedException)
        {
            throw closed;
        }

        var rules = ChatRules.Database(name, chat.Database!);
        if (!MessagePrivacyFilter.IsClean(rules, session.Placeholders))
            throw new ChatRefusedException("setup", "Имя подключения или базы похоже на личные данные. Переименуйте подключение.");
        DatabaseChatTools Tools(int maxResultBytes) =>
            new(tools, queries, new AiCallContext(AiCallSource.Chat, session.Id), name, chat.Database!, session.Placeholders, maxResultBytes);
        var budget = ChatContextBuilder.Budget(profile.ContextSize, rules, Tools(1).Functions);
        return (rules, Tools(Math.Max(2_000, budget / 3)), budget);
    }

    private static (string Text, int Replacements) Filter(ChatDraft draft, PlaceholderMap map)
    {
        if (string.IsNullOrWhiteSpace(draft.Text) && string.IsNullOrWhiteSpace(draft.Sql))
            throw new ChatRefusedException("setup", "Введите сообщение.");
        var preview = Preview(draft, map);
        return preview.Text is { } text ? (text, preview.Replacements.Count) : throw new ChatRefusedException("privacy", preview.Blocked!);
    }

    /// <summary>Обезличить черновик так же, как при отправке. Ничего не отправляет и не записывает.</summary>
    public static ChatPreview Preview(ChatDraft draft, PlaceholderMap map)
    {
        var text = MessagePrivacyFilter.Filter(draft.Text, map);
        var sql = string.IsNullOrWhiteSpace(draft.Sql) ? null : MessagePrivacyFilter.FilterSql(draft.Sql, map);
        if ((text.Blocked ?? sql?.Blocked) is { } reason)
            return new ChatPreview(null, [], reason);
        var whole = sql is null ? text.Text! : $"{text.Text}\n```sql\n{sql.Text}\n```";
        // Соседство текста и SQL не должно давать нового совпадения, которого пользователь не видел.
        var clean = MessagePrivacyFilter.Clean(whole, map);
        static IEnumerable<ChatReplacement> List(string source, FilteredMessage message) =>
            message.Replacements.Select(r => new ChatReplacement(r.Label, source.Substring(r.Start, r.Length), r.CanRestore));
        return new ChatPreview(clean, [.. List(draft.Text, text), .. sql is null ? [] : List(draft.Sql!, sql)], null);
    }

    private IChatClient CreateClient(IChatProvider provider, ChatProviderProfile profile)
    {
        try
        {
            return provider.CreateClient(profile, providers.LoadSecret(profile));
        }
        catch (InvalidOperationException ex)
        {
            throw new ChatRefusedException("setup", ex.Message);
        }
    }

    private ChatProviderProfile Profile(Guid id) =>
        providers.Find(id) ?? throw new ChatRefusedException("setup", "Подключение к модели удалено. Выберите другое.");

    private sealed class Log(ChatStore chats, Guid chatId, ChatProviderProfile profile, PlaceholderMap map) : IChatTurnLog
    {
        private long _message;
        private long? _lastCall;

        public void Message(string text, ChatMessageState state, IReadOnlyList<ChatToolRequest> calls, UsageDetails? usage)
        {
            _message = chats.Add(chatId, new ChatNewMessage(ChatAuthor.Assistant, text, state, profile.Id, profile.Model,
                usage?.InputTokenCount, usage?.OutputTokenCount) { Calls = calls }, map);
            _lastCall = chats.LastCallId(chatId);
        }

        public void Result(int position, JsonNode? result)
        {
            var call = chats.LastCallId(chatId);
            // Отказ до сервиса записи о вызове не оставляет.
            chats.SaveResult(_message, position, result, call == _lastCall ? null : call, map);
            _lastCall = call;
        }
    }
}

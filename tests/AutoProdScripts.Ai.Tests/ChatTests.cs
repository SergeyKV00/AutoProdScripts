using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Tests;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Tests;

[CollectionDefinition(nameof(ChatPeople))]
public sealed class ChatPeople : ICollectionFixture<AiPeopleDatabases>;

/// <summary>Весь путь диалога: подставная модель, настоящие проверки, LocalDB с выдуманными людьми.</summary>
[Collection(nameof(ChatPeople))]
[SupportedOSPlatform("windows")]
public sealed class ChatTests : IAsyncLifetime
{
    private const string Key = "vydumannyi-klyuch-0001";
    private const string ByIin = "SELECT Code, City, FullName FROM dbo.Patient WHERE Iin = @Iin";

    private readonly AiPeopleDatabases _db;
    private readonly AiSandbox _box = new();
    private readonly FakeServer _server = new();
    private readonly MemorySecrets _secrets = new();
    private readonly DbConnectionProfile _connection;
    private readonly Confirmation _confirmation = new();
    private readonly InstantTime _time = new();
    private readonly OpenAiCompatibleProvider _provider = new();
    private readonly Queue<Func<FakeRequest, FakeReply>> _script = new();
    private readonly AiQueryService _queries;
    private ChatProviderStore _providers;
    private ChatStore _chats;
    private ChatOrchestrator _chat;
    private readonly ChatProviderProfile _profile;

    private sealed class Confirmation : IAiConfirmation
    {
        public List<AiConfirmRequest> Asked { get; } = [];
        public AiConfirmAnswer Answer { get; set; } = AiConfirmAnswer.Allowed;

        public Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(Answer);
        }
    }

    public ChatTests(AiPeopleDatabases db)
    {
        _db = db;
        _connection = _box.Add("Учебная", @"(localdb)\MSSQLLocalDB");
        _box.Allow(_connection, false, db.Main, db.Second);
        var usage = new AiRateLimitStore(_box.History);
        _queries = new AiQueryService(_box.Access, _box.History, usage, _confirmation, Path.Combine(_box.Directory, "ai-pseudonym.key"));
        (_providers, _chats, _chat) = Open();
        _profile = Add("Модель", _server.Address);
        _server.Reply = r => _script.Count > 0 ? _script.Dequeue()(r) : FakeAnswers.For(r, "Ответ");
    }

    // xunit 2 не вызывает IAsyncDisposable у классов тестов.
    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _queries.Dispose();
        _box.Dispose();
    }

    /// <summary>Как после перезапуска приложения.</summary>
    private (ChatProviderStore, ChatStore, ChatOrchestrator) Open(ChatProviderRegistry? registry = null)
    {
        var providers = new ChatProviderStore(Path.Combine(_box.Directory, "ai-providers.json"), _secrets);
        var chats = new ChatStore(_box.History);
        var tools = new AiToolService(_box.Access, _box.History);
        return (providers, chats, new ChatOrchestrator(registry ?? ChatProviderRegistry.CreateDefault(_time), providers, chats, _box.Access, tools, _queries, _time));
    }

    private ChatProviderProfile Add(string name, string address, ChatApi api = ChatApi.ChatCompletions, bool verified = true, int? context = null, bool gemini = false)
    {
        var profile = _providers.Save(new ChatProviderProfile { Name = name, Address = address, Model = "m", Api = api, ContextSize = context, Kind = gemini ? GeminiProvider.KindName : OpenAiCompatibleProvider.KindName },
            new ProviderSecret { ApiKey = Key });
        _providers.GiveConsent(profile.Id);
        if (verified)
            Verify(profile);
        return _providers.Find(profile.Id)!;
    }

    private void Verify(ChatProviderProfile profile) => _providers.SaveCheck(profile.Id, new ModelCheck("m", profile.Fingerprint("m", _provider.Version),
        new[] { ChatCapability.ToolChain, ChatCapability.ToolChainStreaming, ChatCapability.ToolChainLongContext }
            .Select(c => new CapabilityCheck(c, CapabilityState.Verified, DateTimeOffset.UtcNow)).ToList()));

    private ChatSession Dialog(ChatProviderProfile? profile = null) => _chat.Create((profile ?? _profile).Id, "Учебная", _db.Main);

    private void Reply(string? text, params FakeCall[] calls) => _script.Enqueue(r => FakeAnswers.For(r, text, calls));

    private FakeCall Tool(string name, object? extra = null, string? connection = null, string? database = null)
    {
        var arguments = new JsonObject { ["connection"] = connection ?? "Учебная", ["database"] = database ?? _db.Main };
        if (extra is not null)
            foreach (var (key, value) in System.Text.Json.JsonSerializer.SerializeToNode(extra)!.AsObject())
                arguments[key] = value?.DeepClone();
        return new FakeCall(name, arguments.ToJsonString());
    }

    private FakeCall Query(string sql, string? iin = null, string? database = null) => Tool(AiQueryService.Tool,
        iin is null ? new { sql } : new { sql, parameters = new[] { new { name = "Iin", type = "VarChar", value = iin } } }, database: database);

    private async Task<(ChatFinished Finished, List<ChatEvent> Events)> SendAsync(ChatSession session, string text, CancellationToken token = default, string? sql = null)
    {
        var events = new List<ChatEvent>();
        await foreach (var item in _chat.SendAsync(session, new ChatDraft(text, sql), token))
            events.Add(item);
        return (Assert.IsType<ChatFinished>(events[^1]), events);
    }

    private static List<string> ToolAnswers(FakeRequest request) => FakeGemini.Is(request) ? FakeGemini.Results(request.Json) : (request.Json["messages"] ?? request.Json["input"])!.AsArray()
        .Where(m => (string?)m!["role"] == "tool" || (string?)m["type"] == "function_call_output")
        .Select(m => (string)(m!["content"] ?? m["output"])!).ToList();

    private void NoLeaks(params string[] texts)
    {
        var known = new[] { AiPeopleDatabases.Iin, AiPeopleDatabases.FullName, "87000001122", AiPeopleDatabases.Phone, AiPeopleDatabases.Email, AiPeopleDatabases.Secret, "Ромашка" };
        var places = new List<string>(texts) { _server.Traffic.Replace(Key, "") };
        foreach (var file in Directory.GetFiles(_box.Directory))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            places.Add(Encoding.UTF8.GetString(copy.ToArray()));
            places.Add(Encoding.Unicode.GetString(copy.ToArray()));
        }

        Assert.All(places, p => Assert.DoesNotContain(Key, p));
        Assert.All(places, p => Assert.All(known, k => Assert.False(p.Contains(k, StringComparison.OrdinalIgnoreCase), "Утечка: " + k)));
    }

    [Theory]
    [InlineData(ChatApi.ChatCompletions, false)]
    [InlineData(ChatApi.Responses, false)]
    [InlineData(ChatApi.ChatCompletions, true)]
    public async Task WholeScenario(ChatApi api, bool gemini)
    {
        var session = Dialog(Add("Протокол", _server.Address, api, gemini: gemini));
        session.Placeholders.Hide("Ромашка");
        Reply("Ищу таблицу.", Tool("search_objects", new { namePart = "Patient" }));
        Reply(null, Tool("describe_table", new { schema = "dbo", name = "Patient" }));
        Reply(null, Tool("get_relationships", new { table = "dbo.Patient" }));
        Reply(null, Query(ByIin, "{{ИИН_1}}"));
        // Модель повторила вид личных данных: в историю и дальше это не идёт.
        Reply($"Код 5. Телефон {AiPeopleDatabases.Phone}");

        var (finished, events) = await SendAsync(session,
            $"Проект Ромашка: что с пациентом {AiPeopleDatabases.FullName}, ИИН {AiPeopleDatabases.Iin}, почта {AiPeopleDatabases.Email}?");

        Assert.Equal((ChatOutcome.Done, "Код 5. Телефон {{ТЕЛЕФОН_1}}", 5), (finished.Reason, finished.Text, finished.Requests));
        Assert.Equal(4, ((ChatSent)events[0]).Replacements);
        Assert.Equal(["search_objects", "describe_table", "get_relationships", "db_execute_readonly"], events.OfType<ChatToolStarted>().Select(e => e.Tool));
        Assert.All(events.OfType<ChatToolFinished>(), e => Assert.Equal("Ok", e.Status));
        Assert.True(events.OfType<ChatTextDelta>().Count() > 2);

        // Настоящее значение видел только пользователь в окне подтверждения.
        Assert.Equal(AiPeopleDatabases.Iin, Assert.Single(Assert.Single(_confirmation.Asked).Parameters).Value);
        var last = ToolAnswers(_server.Requests[^1]);
        Assert.Equal(4, last.Count);
        Assert.Contains("Город", last[3]);
        Assert.Contains("PERSON_", last[3]);

        var messages = _chats.Messages(session.Id);
        Assert.Equal(6, messages.Count);
        Assert.Equal(_box.History.Calls(session.Id).Select(c => (long?)c.Id), messages.SelectMany(m => m.Results).Select(r => r.AiCallId));
        Assert.All(_box.History.Calls(session.Id), c => Assert.Equal((AiCallSource.Chat, AiCallStatus.Ok), (c.Source, c.Status)));
        var info = _chats.Find(session.Id)!;
        Assert.Equal((50, 25), (info.InputTokens, info.OutputTokens));
        Assert.DoesNotContain(session.Id.ToString("N"), _server.Traffic);
        NoLeaks(info.Title);
    }

    [Fact]
    public async Task WrongCallsDoNotReachService()
    {
        var session = Dialog();
        var calls = new (FakeCall Call, string Code)[]
        {
            (Tool("describe_table", new { schema = "dbo", name = "Patient" }, connection: "Чужая"), "scope"),
            (Tool("describe_table", new { schema = "dbo", name = "Person" }, database: _db.Second), "scope"),
            (Query($"SELECT Region FROM {_db.Second}.dbo.Person"), "placeholder"),
            (Tool("describe_table", new { schema = "dbo" }), "arguments"),
            (Tool("describe_table", new { schema = "dbo", name = "Patient", lishnee = 1 }), "arguments"),
            (Tool("search_objects", new { limit = "много" }), "arguments"),
            (Query("SELECT Code FROM dbo.Patient WHERE Iin = '{{ИИН_1}}'"), "placeholder"),
            (Query("SELECT @Iin AS City", "{{ИИН_1}}"), "placeholder"),
            (Query(ByIin, "{{ИИН_7}}"), "placeholder"),
            (Tool("search_objects", new { namePart = "{{ИИН_1}}" }), "placeholder")
        };
        foreach (var (call, _) in calls)
            Reply(null, call);
        Reply(null, new FakeCall("drop_table", "{}"));
        Reply("Не вышло");

        var (finished, _) = await SendAsync(session, "ИИН " + AiPeopleDatabases.Iin);

        Assert.Equal(ChatOutcome.Done, finished.Reason);
        var answers = ToolAnswers(_server.Requests[^1]);
        Assert.Equal(calls.Select(c => c.Code), answers.Take(calls.Length).Select(a => (string?)JsonNode.Parse(a)!["code"]));
        Assert.Contains("not found", answers[^1]);
        Assert.Empty(_box.History.Calls(session.Id));
        Assert.Empty(_confirmation.Asked);
        NoLeaks();
    }

    [Fact]
    public async Task LabelOfAnotherDialogIsUnknown()
    {
        var first = Dialog();
        await SendAsync(first, "ИИН " + AiPeopleDatabases.Iin);
        var second = Dialog();
        Reply(null, Query(ByIin, "{{ИИН_1}}"));
        await SendAsync(second, "Найди {{ИИН_1}}");
        Assert.Equal("placeholder", (string?)JsonNode.Parse(ToolAnswers(_server.Requests[^1])[0])!["code"]);
        Assert.Empty(_confirmation.Asked);
    }

    [Fact]
    public async Task RefusedQueryIsReportedToModel()
    {
        _confirmation.Answer = AiConfirmAnswer.Denied;
        var session = Dialog();
        Reply(null, Query("SELECT City FROM dbo.Patient"));
        var (_, events) = await SendAsync(session, "Города?");
        Assert.Equal("Denied", Assert.Single(events.OfType<ChatToolFinished>()).Status);
        Assert.Contains("not_confirmed", ToolAnswers(_server.Requests[^1])[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Вот что успел.")]
    public async Task NoMoreThanFifteenRequests(string? final)
    {
        var session = Dialog();
        _server.Reply = r => r.Json["tools"] is null ? FakeAnswers.For(r, final) : FakeAnswers.For(r, null, Tool("search_objects"));
        var (finished, _) = await SendAsync(session, "Вопрос");
        Assert.Equal((final is null ? ChatOutcome.Limit : ChatOutcome.Done, final ?? ChatTurn.LimitText, 15),
            (finished.Reason, finished.Text, finished.Requests));
        Assert.Equal(15, _server.Requests.Count);
        Assert.Equal(final ?? ChatTurn.LimitText, _chats.Messages(session.Id)[^1].Text);
    }

    [Fact]
    public async Task CancelDuringAnswerKeepsText()
    {
        var session = Dialog();
        _script.Enqueue(_ => new FakeReply(200, FakeAnswers.ChatChunk(new { role = "assistant", content = "Начало " })
            + FakeAnswers.ChatChunk(new { content = AiPeopleDatabases.Iin }), "text/event-stream") { Hang = true });
        using var stop = new CancellationTokenSource();
        ChatFinished? finished = null;
        var parts = 0;
        await foreach (var item in _chat.SendAsync(session, new ChatDraft("Вопрос"), stop.Token))
        {
            if (item is ChatTextDelta && ++parts == 2)
                await stop.CancelAsync();
            finished = item as ChatFinished;
        }

        Assert.Equal((ChatOutcome.Stopped, "Начало {{ИИН_1}}"), (finished!.Reason, finished.Text));
        Assert.Equal((ChatMessageState.Stopped, "Начало {{ИИН_1}}"), (_chats.Messages(session.Id)[^1].State, _chats.Messages(session.Id)[^1].Text));

        // Разговор продолжается, модель знает, что ответ прерван.
        Assert.Equal(ChatOutcome.Done, (await SendAsync(session, "Дальше")).Finished.Reason);
        Assert.Contains("[ответ прерван]", _server.Traffic);
        NoLeaks();
    }

    [Fact]
    public async Task CancelDuringSqlStopsQuery()
    {
        var session = Dialog();
        var tables = string.Join(", ", Enumerable.Range(0, 32).Select(i => $"dbo.Patient AS p{i}"));
        Reply("Считаю.", Query($"SELECT COUNT_BIG(*) AS N FROM {tables} WHERE p0.Code + p31.Code > 0"));
        using var stop = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _ = Task.Run(async () =>
        {
            while (_confirmation.Asked.Count == 0)
                await Task.Delay(20);
            await Task.Delay(1000);
            await stop.CancelAsync();
        });

        var (finished, _) = await SendAsync(session, "Сколько?", stop.Token);

        Assert.Equal(ChatOutcome.Stopped, finished.Reason);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Equal(AiCallStatus.Cancelled, Assert.Single(_box.History.Calls(session.Id)).Status);
        Assert.Null(Assert.Single(_chats.Messages(session.Id)[1].Results).Result);
        await SendAsync(session, "Дальше");
        Assert.Contains("Cancelled", ToolAnswers(_server.Requests[^1])[0]);
    }

    [Fact]
    public async Task TornStreamKeepsPartAndIsNotRepeated()
    {
        var session = Dialog();
        _script.Enqueue(_ => new FakeReply(200, FakeAnswers.ChatChunk(new { role = "assistant", content = "Нача" }), "text/event-stream", Tear: true));
        var (finished, _) = await SendAsync(session, "Вопрос");
        Assert.Equal((ChatOutcome.Error, ProviderErrorKind.Interrupted, "Нача"), (finished.Reason, finished.ErrorKind!.Value, finished.Text));
        Assert.Single(_server.Requests);
        Assert.Equal(ChatMessageState.Error, _chats.Messages(session.Id)[^1].State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrokenToolFormatStopsAnswerAndResetsCheck(bool byServer)
    {
        var session = Dialog();
        _script.Enqueue(r => byServer ? FakeReply.Error(400, "tool_use_failed") : FakeAnswers.For(r, null, new FakeCall("search_objects", """{"connection":"Уч""")));
        var (finished, _) = await SendAsync(session, "Вопрос");
        Assert.Equal((ChatOutcome.Error, ProviderErrorKind.ToolFormat), (finished.Reason, finished.ErrorKind!.Value));
        Assert.Contains("неверном формате", finished.Error);

        var ex = await Assert.ThrowsAsync<ChatRefusedException>(() => SendAsync(session, "Ещё"));
        Assert.Equal("not_verified", ex.Code);
        // Без базы той же моделью продолжить можно.
        session.Mode = ChatMode.TextOnly;
        Assert.Equal(ChatOutcome.Done, (await SendAsync(session, "Ещё")).Finished.Reason);
        Assert.Null(_server.Requests[^1].Json["tools"]);
    }

    [Theory]
    [InlineData(401, ProviderErrorKind.Access)]
    [InlineData(404, ProviderErrorKind.NotFound)]
    [InlineData(413, ProviderErrorKind.TooLarge)]
    [InlineData(429, ProviderErrorKind.RateLimit)]
    public async Task ServerErrorIsShownWithoutBody(int status, ProviderErrorKind kind)
    {
        var session = Dialog();
        _server.Reply = _ => FakeReply.Error(status, "code_x", "текст сервера, tokens per minute " + AiPeopleDatabases.Iin + Key);
        var (finished, _) = await SendAsync(session, "Вопрос");
        Assert.Equal((ChatOutcome.Error, kind), (finished.Reason, finished.ErrorKind!.Value));
        Assert.DoesNotContain("текст сервера", finished.Error);
        NoLeaks(finished.Error!);
    }

    [Fact]
    public async Task LimitRepeatsOnlyModelRequest()
    {
        FakeReply Refuse(FakeRequest _) => new(429, """{"error":{"code":"rate_limit_exceeded","message":"x"}}""") { Headers = { ["Retry-After"] = "4" } };
        var session = Dialog();
        _script.Enqueue(Refuse);
        Reply(null, Query("SELECT COUNT(*) AS N FROM dbo.Patient"));
        _script.Enqueue(Refuse);
        _script.Enqueue(Refuse);
        Reply("Готово");

        var (finished, events) = await SendAsync(session, "Сколько пациентов?");

        Assert.Equal((ChatOutcome.Done, 2), (finished.Reason, finished.Requests));
        Assert.Equal(TimeSpan.FromSeconds(12), _time.Waited);
        Assert.Equal([4, 3, 2, 1, 0], events.OfType<ChatWaiting>().Take(5).Select(w => w.Seconds));
        // Запрос к базе подтверждён и выполнен один раз, его ответ ушёл во всех повторах.
        Assert.Single(_confirmation.Asked);
        Assert.Single(_box.History.Calls(session.Id));
        Assert.Equal(5, _server.Requests.Count);
        Assert.All(_server.Requests.Skip(2), r => Assert.Single(ToolAnswers(r)));
        Assert.Equal(2, _chats.Messages(session.Id).Count(m => m.Author == ChatAuthor.Assistant));
    }

    [Fact]
    public async Task LongLimitIsShownAtOnce()
    {
        _server.Reply = _ => new FakeReply(429, """{"error":{"message":"on tokens per day (TPD): Limit 200000, Used 199000, Requested 5000"}}""") { Headers = { ["Retry-After"] = "1800" } };
        var (finished, events) = await SendAsync(Dialog(), "Вопрос");
        Assert.Contains("дневной лимит токенов", finished.Error);
        Assert.Contains("30 мин", finished.Error);
        Assert.Empty(events.OfType<ChatWaiting>());
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task AbandonedWaitReleasesDialog()
    {
        _script.Enqueue(_ => new FakeReply(429, "{}") { Headers = { ["Retry-After"] = "60" } });
        var chat = new ChatOrchestrator(new ChatProviderRegistry(_provider), _providers, _chats, _box.Access, new AiToolService(_box.Access, _box.History), _queries);
        var session = Dialog();
        var waited = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await foreach (var item in chat.SendAsync(session, new ChatDraft("Вопрос")))
        {
            if (waited = item is ChatWaiting)
                break;
        }

        Assert.True(waited);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Equal(ChatOutcome.Done, (await SendAsync(session, "Ещё")).Finished.Reason);
    }

    [Fact]
    public async Task ModelChangeAndRestartKeepDialog()
    {
        var session = Dialog();
        Reply(null, Query(ByIin, "{{ИИН_1}}"));
        await SendAsync(session, "ИИН " + AiPeopleDatabases.Iin);
        var remaining = _box.History.Calls(session.Id)[^1].RemainingQueries;

        await using var other = new FakeServer(r => FakeAnswers.For(r, "Другая"));
        var second = Add("Вторая", other.Address, ChatApi.Responses);
        _chat.SetModel(session, second.Id, "m");
        await SendAsync(session, "Продолжай");
        var sent = other.Requests[0].Json["input"]!.AsArray();
        Assert.Contains(sent, i => (string?)i!["type"] == "function_call");
        Assert.Contains("Город", ToolAnswers(other.Requests[0])[0]);

        // Перезапуск: история и модель на месте, значение за меткой забыто.
        (_providers, _chats, _chat) = Open();
        session = _chat.Open(session.Id);
        Assert.Equal(ChatMode.Database, session.Mode);
        var calls = 0;
        other.Reply = r => ++calls switch
        {
            1 => FakeAnswers.For(r, null, Query(ByIin, "{{ИИН_1}}")),
            2 => FakeAnswers.For(r, null, Query(ByIin, "{{ИИН_2}}")),
            _ => FakeAnswers.For(r, "Готово")
        };
        await SendAsync(session, "Тот же, ИИН " + AiPeopleDatabases.Iin);
        var answers = ToolAnswers(other.Requests[^1]);
        Assert.Equal("placeholder", (string?)JsonNode.Parse(answers[^2])!["code"]);
        Assert.Contains("Город", answers[^1]);
        Assert.Equal(remaining - 1, _box.History.Calls(session.Id)[^1].RemainingQueries);
        Assert.Equal(_connection.Id, _chats.Find(session.Id)!.ConnectionId);
        NoLeaks(other.Traffic.Replace(Key, ""));
    }

    [Fact]
    public async Task GeminiContinuesForeignAndRestoredDialog()
    {
        // Начала другая модель: подписи у её вызовов нет.
        var session = Dialog();
        Reply(null, Tool("search_objects", new { namePart = "Patient" }), Tool("get_relationships", new { table = "dbo.Patient" }));
        Reply("Нашёл");
        await SendAsync(session, "Найди");

        await using var google = new FakeServer(r => _script.Count > 0 ? _script.Dequeue()(r) : FakeAnswers.For(r, "Готово"));
        _chat.SetModel(session, Add("Google", google.Address, gemini: true).Id, "m");
        Reply("Смотрю.", Tool("describe_table", new { schema = "dbo", name = "Patient" }));
        _script.Enqueue(_ => FakeGemini.Error(429, "RESOURCE_EXHAUSTED", "x", new { retryDelay = "7s" }));
        Reply(null, Query("SELECT COUNT(*) AS N FROM dbo.Patient"));
        var (finished, events) = await SendAsync(session, "Продолжай");
        Assert.Equal((ChatOutcome.Done, "Готово"), (finished.Reason, finished.Text));
        Assert.Equal(TimeSpan.FromSeconds(7), _time.Waited);
        Assert.Equal(7, events.OfType<ChatWaiting>().First().Seconds);
        Assert.Single(_confirmation.Asked);
        var calls = FakeGemini.Calls(google.Requests[^1].Json);
        Assert.Equal([true, true, false, false], calls.Select(c => (string?)c["thoughtSignature"] == FakeGemini.Foreign));

        // После перезапуска подписей нет и у своих вызовов: на диск они не пишутся.
        (_providers, _chats, _chat) = Open();
        session = _chat.Open(session.Id);
        Assert.Equal(ChatOutcome.Done, (await SendAsync(session, "Ещё")).Finished.Reason);
        calls = FakeGemini.Calls(google.Requests[^1].Json);
        Assert.Equal(4, calls.Count);
        Assert.All(calls, c => Assert.Equal(FakeGemini.Foreign, (string?)c["thoughtSignature"]));
        Assert.All(google.Requests, r => Assert.DoesNotContain(Key, r.Path));
        foreach (var file in Directory.GetFiles(_box.Directory))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Assert.DoesNotContain(FakeGemini.Signature("")[..8], Encoding.UTF8.GetString(copy.ToArray()));
        }

        NoLeaks(google.Traffic.Replace(Key, ""));
    }

    [Fact]
    public async Task RefusedMessageLeavesNoTrace()
    {
        async Task Refused(string code, ChatSession session, string text = "Вопрос", string? sql = null) =>
            Assert.Equal(code, (await Assert.ThrowsAsync<ChatRefusedException>(() => SendAsync(session, text, sql: sql))).Code);

        await Refused("privacy", Dialog(), "пароль: Vydumka77");
        await Refused("privacy", Dialog(), "Проверь", "ALTER LOGIN x WITH PASSWORD = 'Vydumka77'");
        await Refused("setup", Dialog(), " ");
        await Refused("not_verified", Dialog(Add("Непроверенная", _server.Address, verified: false)));
        var stranger = _providers.Save(new ChatProviderProfile { Name = "Новый адрес", Address = _server.Address, Model = "m" }, null);
        Verify(stranger);
        await Refused("consent", Dialog(stranger));
        var closed = Dialog();
        _box.Allow(_connection, false, _db.Second);
        await Refused("setup", closed);
        Assert.Throws<AiDeniedException>(() => Dialog());

        Assert.Empty(_server.Requests);
        Assert.All(_chats.GetAll(), c => Assert.Equal(0, c.Messages));
    }

    [Fact]
    public async Task OnlyOneAnswerAtATime()
    {
        var session = Dialog();
        await using var first = _chat.SendAsync(session, new ChatDraft("Первый")).GetAsyncEnumerator();
        await first.MoveNextAsync();
        Assert.Equal("busy", (await Assert.ThrowsAsync<ChatRefusedException>(() => SendAsync(session, "Второй"))).Code);
        while (await first.MoveNextAsync())
        {
        }

        await SendAsync(session, "Третий");
    }

    [Fact]
    public async Task TextOnlyDialogHasNoToolsAndNothingRuns()
    {
        var session = _chat.Create(_profile.Id);
        Reply("```sql\nDELETE dbo.Patient\n```\n{\"name\":\"db_execute_readonly\"}");
        await SendAsync(session, "Как удалить?", sql: "DELETE dbo.Patient WHERE LastName = N'Выдуманов'");
        var request = Assert.Single(_server.Requests).Json;
        Assert.Null(request["tools"]);
        Assert.Contains("LastName = N'{{ЗНАЧЕНИЕ_1}}'", request.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Empty(_box.History.Calls(session.Id));
    }

    [Fact]
    public async Task LongDialogDropsOldResultsThenOldMessages()
    {
        var session = Dialog(Add("Маленький контекст", _server.Address, context: 8_000));
        Reply(null, Tool("describe_table", new { schema = "dbo", name = "Patient" }));
        await SendAsync(session, "ПЕРВОЕ сообщение");
        int? visible = null;
        var stripped = false;
        for (var i = 0; i < 12 && visible is null; i++)
        {
            var (_, events) = await SendAsync(session, $"Сообщение {i}: " + string.Concat(Enumerable.Repeat("слово ", 200)));
            visible = ((ChatSent)events[0]).VisibleFrom;
            if (visible is null)
                stripped |= ToolAnswers(_server.Requests[^1]) is [var answer] && answer.Contains("Старый ответ убран");
        }

        Assert.True(stripped);
        Assert.True(visible > 1);
        var last = _server.Requests[^1];
        var text = string.Concat(last.Json["messages"]!.AsArray().Select(m => (m!["content"] as JsonValue)?.ToString() ?? m["content"]?.ToJsonString()));
        Assert.DoesNotContain("ПЕРВОЕ", text);
        Assert.Contains("db_execute_readonly", last.Body);
        Assert.Empty(ToolAnswers(last));
        // В истории всё осталось.
        Assert.StartsWith("ПЕРВОЕ", _chats.Messages(session.Id)[0].Text);
    }

    [Fact]
    public async Task NothingUncheckedReachesNetwork()
    {
        var map = new PlaceholderMap();
        using var client = new CheckedChatClient(_provider.CreateClient(_profile, ProviderSecret.None), map);
        var iin = AiPeopleDatabases.Iin;
        async Task Refused(ChatMessage message, ChatOptions? options = null)
        {
            var ex = await Assert.ThrowsAsync<UncheckedMessageException>(() => client.GetResponseAsync([message], options));
            Assert.DoesNotContain(iin, ex.ToString());
            await Assert.ThrowsAsync<UncheckedMessageException>(() => client.GetStreamingResponseAsync([message], options).ToChatResponseAsync());
        }

        var fine = new ChatMessage(ChatRole.User, "вопрос");
        await Refused(new ChatMessage(ChatRole.User, "ИИН " + iin));
        await Refused(new ChatMessage(ChatRole.System, "ИИН " + iin));
        await Refused(new ChatMessage(ChatRole.User, [new DataContent(new byte[] { 1 }, "image/png")]));
        await Refused(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", $$"""{"rows":[[{{long.Parse(iin)}}]]}""")]));
        await Refused(new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c", new { iin })]));
        await Refused(fine, new ChatOptions { Instructions = "пароль: Vydumka77" });
        await Refused(fine, new ChatOptions { Tools = [new HostedWebSearchTool()] });
        Assert.Empty(_server.Requests);

        await client.GetResponseAsync([fine, new ChatMessage(ChatRole.Assistant, "ИИН " + iin)]);
        Assert.Contains("{{ИИН_1}}", Assert.Single(_server.Requests).Json.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        NoLeaks();
    }

    [Fact]
    public void RulesPassOwnCheck()
    {
        Assert.True(MessagePrivacyFilter.IsClean(ChatRules.TextOnly, new PlaceholderMap()));
        Assert.True(MessagePrivacyFilter.IsClean(ChatRules.Database("Учебная", "Main"), new PlaceholderMap()));
    }

    /// <summary>Поставщик со своим протоколом, о котором приложение не знает.</summary>
    private sealed class ForeignProvider(ChatTests test) : IChatProvider
    {
        public string Kind => "foreign";
        public string Version => "7";
        public IChatClient CreateClient(ChatProviderProfile profile, ProviderSecret secret) => new Client(test);
        public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ChatProviderProfile profile, ProviderSecret secret, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>([]);
        public ProviderError Classify(Exception exception) => new(ProviderErrorKind.BadResponse);

        private sealed class Client(ChatTests test) : IChatClient
        {
            public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
                await GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.Yield();
                var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
                yield return results.Count == 0
                    ? new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("1", AiQueryService.Tool, new Dictionary<string, object?>
                        { ["connection"] = "Учебная", ["database"] = test._db.Main, ["sql"] = "SELECT City FROM dbo.Patient" })])
                    : new ChatResponseUpdate(ChatRole.Assistant, results[0].Result!.ToString()!.Contains("Город") ? "Есть Город" : "Нет");
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;
            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public async Task ProviderKnownOnlyToTestsRunsWholeCycle()
    {
        var foreign = new ForeignProvider(this);
        (_providers, _chats, _chat) = Open(new ChatProviderRegistry(_provider, foreign));
        var profile = _providers.Save(new ChatProviderProfile { Name = "Чужой", Kind = foreign.Kind, Address = "https://example.test", Model = "m" }, null);
        _providers.GiveConsent(profile.Id);
        _providers.SaveCheck(profile.Id, new ModelCheck("m", profile.Fingerprint("m", foreign.Version),
            new[] { ChatCapability.ToolChain, ChatCapability.ToolChainStreaming, ChatCapability.ToolChainLongContext }
                .Select(c => new CapabilityCheck(c, CapabilityState.Verified, DateTimeOffset.UtcNow)).ToList()));

        var (finished, _) = await SendAsync(Dialog(profile), "Города?");

        Assert.Equal((ChatOutcome.Done, "Есть Город"), (finished.Reason, finished.Text));
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task PreviewIsExactlyWhatIsSent()
    {
        var map = new PlaceholderMap();
        var draft = new ChatDraft($"ИИН {AiPeopleDatabases.Iin}, пациент {AiPeopleDatabases.FullName}", $"SELECT 1 WHERE Iin = '{AiPeopleDatabases.Iin}'");
        var preview = ChatOrchestrator.Preview(draft, map);
        Assert.Contains(preview.Replacements, r => r.Original == AiPeopleDatabases.Iin && !r.CanRestore);
        Assert.Contains(preview.Replacements, r => r.Original == AiPeopleDatabases.FullName && r.CanRestore);

        var session = _chat.Create(_profile.Id, null, null, map);
        var (_, events) = await SendAsync(session, draft.Text, sql: draft.Sql);

        Assert.Equal(preview.Text, Assert.Single(events.OfType<ChatSent>()).Text);
        NoLeaks(preview.Text!);
        Assert.Null(ChatOrchestrator.Preview(new ChatDraft("Password=Vydumannyi1!;Server=x"), map).Text);
    }

    [Fact]
    public async Task EventsCarryWhatModelGot()
    {
        Reply(null, Query("SELECT FullName, City FROM dbo.Patient WHERE Iin = @Iin", AiPeopleDatabases.Iin));
        Reply("Готово");
        var (_, events) = await SendAsync(Dialog(), "Привет");

        var started = Assert.Single(events.OfType<ChatToolStarted>());
        var finished = Assert.Single(events.OfType<ChatToolFinished>());
        Assert.Contains("FullName", started.Arguments);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Assert.Single(ToolAnswers(_server.Requests[^1]))), JsonNode.Parse(finished.Result!)));
        NoLeaks(started.Arguments, finished.Result!);
    }
}

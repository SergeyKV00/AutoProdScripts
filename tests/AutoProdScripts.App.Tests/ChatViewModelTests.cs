using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Ai.Tests;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Tests;
using AutoProdScripts.Views.Assistant;

namespace AutoProdScripts.AppTests;

[CollectionDefinition(nameof(AppPeople))]
public sealed class AppPeople : ICollectionFixture<AiPeopleDatabases>;

internal sealed class FakeConfirmation : IAiConfirmation
{
    public Func<CancellationToken, Task<AiConfirmAnswer>> Answer { get; set; } = _ => Task.FromResult(AiConfirmAnswer.Allowed);
    public int Asked { get; private set; }

    public Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken)
    {
        Asked++;
        return Answer(cancellationToken);
    }
}

internal sealed class FakeHost : IAssistantHost
{
    public (Guid ConnectionId, string? Database)? TabConnection { get; set; }
    public bool CanInsert { get; set; }
    public List<(PlaceholderScript Script, Guid? Connection, string? Database)> Opened { get; } = [];
    public bool Consent { get; set; } = true;
    public int ConsentAsked { get; private set; }
    public bool Agree { get; set; } = true;
    public List<string> Questions { get; } = [];

    public void OpenSql(PlaceholderScript script, Guid? connectionId, string? database) => Opened.Add((script, connectionId, database));
    public void InsertSql(Func<IReadOnlyDictionary<string, string>, PlaceholderScript> build) => Opened.Add((build(new Dictionary<string, string>()), null, null));

    public bool AskConsent(ChatProviderProfile profile)
    {
        ConsentAsked++;
        return Consent;
    }

    public bool Ask(string question)
    {
        Questions.Add(question);
        return Agree;
    }
}

/// <summary>Своя папка, подставная модель и службы чата.</summary>
internal sealed class ChatBox : IAsyncDisposable
{
    public const string Key = "vydumannyi-klyuch-0001";

    public ChatBox()
    {
        Directory.CreateDirectory(Folder);
        Services = new AssistantServices(Folder, Folder, Secrets, Confirmation);
        Model = new ChatViewModel(Services, Host);
        Server.Reply = r => Script.Count > 0 ? Script.Dequeue()(r) : FakeAnswers.For(r, "Ответ");
    }

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "aps-app-" + Guid.NewGuid().ToString("N"));
    public FakeSecrets Secrets { get; } = new();
    public FakeConfirmation Confirmation { get; } = new();
    public FakeHost Host { get; } = new();
    public FakeServer Server { get; } = new();
    public Queue<Func<FakeRequest, FakeReply>> Script { get; } = new();
    public AssistantServices Services { get; }
    public ChatViewModel Model { get; }

    public ChatProviderProfile AddModel(string name = "Модель", bool consent = true, bool verified = false)
    {
        var store = Services.Models.Providers;
        var profile = store.Save(new ChatProviderProfile { Name = name, Address = Server.Address, Model = "m" }, new ProviderSecret { ApiKey = Key });
        if (consent)
            store.GiveConsent(profile.Id);
        if (verified)
            Verify(Services, profile);
        Model.Refresh();
        return store.Find(profile.Id)!;
    }

    public static void Verify(AssistantServices services, ChatProviderProfile profile) => services.Models.Providers.SaveCheck(profile.Id,
        new ModelCheck(profile.Model, profile.Fingerprint(profile.Model, services.Registry.Get(profile.Kind).Version),
            new[] { ChatCapability.Answer, ChatCapability.ToolChain, ChatCapability.ToolChainStreaming, ChatCapability.ToolChainLongContext }
                .Select(c => new CapabilityCheck(c, CapabilityState.Verified, DateTimeOffset.UtcNow)).ToList()));

    public DbConnectionProfile AddConnection(string name, params string[] databases) =>
        AddConnection(Services, new ConnectionStore(Folder, Secrets), name, databases);

    public static DbConnectionProfile AddConnection(AssistantServices services, ConnectionStore store, string name, params string[] databases)
    {
        var profile = new DbConnectionProfile { Name = name, Server = @"(localdb)\MSSQLLocalDB" };
        store.Save(profile, null);
        if (databases.Length == 0)
            return profile;
        var policy = services.Policies.Load().Policy;
        policy.Connections.Add(new AiConnectionRule { ConnectionId = profile.Id, ServerFingerprint = AiServerFingerprint.Of(profile), Databases = [.. databases] });
        services.Policies.Save(policy);
        return profile;
    }

    public void Reply(string? text, params FakeCall[] calls) => Script.Enqueue(r => FakeAnswers.For(r, text, calls));

    public async Task SendAsync(string text)
    {
        Model.Input = text;
        await Model.SendAsync();
    }

    public List<string> Notices => Model.Items.OfType<ChatNoticeItem>().Select(n => n.Text).ToList();

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        Services.Dispose();
        Directory.Delete(Folder, recursive: true);
    }
}

[Collection(nameof(AppPeople))]
public sealed class ChatViewModelTests(AiPeopleDatabases db)
{
    [Fact]
    public Task WithoutSettingsNothingIsCreatedOrSent() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.Model.Refresh();
        await box.SendAsync("привет");

        Assert.NotNull(box.Model.SetupText);
        Assert.Empty(Directory.GetFileSystemEntries(box.Folder));
        Assert.Empty(box.Server.Requests);
    });

    [Fact]
    public Task AnswerIsStreamedAndSaved() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        box.Reply("Первый ответ модели");
        await box.SendAsync("Привет");

        Assert.Equal([(ChatAuthor.User, "Привет"), (ChatAuthor.Assistant, "Первый ответ модели")],
            box.Model.Items.Cast<ChatMessageItem>().Select(m => (m.Author, m.Text)));
        Assert.Empty(box.Model.Input);
        Assert.False(box.Model.IsBusy);
        var id = Assert.Single(box.Model.Chats).Id;

        box.Model.NewChat();
        Assert.Empty(box.Model.Items);
        box.Model.OpenChat(id);
        Assert.Equal(2, box.Model.Items.Count);

        box.Host.Agree = false;
        box.Model.DeleteChat();
        Assert.Single(box.Model.Chats);
        box.Host.Agree = true;
        box.Model.DeleteChat();
        Assert.Empty(box.Model.Chats);
        Assert.Empty(box.Model.Items);
    });

    [Fact]
    public Task LimitIsCountedDownAndAnswerArrives() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        FakeReply Refuse(string seconds) => new(429, "{}") { Headers = { ["Retry-After"] = seconds } };
        box.Script.Enqueue(_ => Refuse("1"));
        box.Reply("Ответ после паузы");
        var shown = new List<string>();
        box.Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatViewModel.WaitingText))
                shown.Add(box.Model.WaitingText);
        };
        await box.SendAsync("Привет");
        Assert.Equal("Лимит сервиса, продолжу через 1 с", shown[0]);
        Assert.Empty(box.Model.WaitingText);
        Assert.Equal("Ответ после паузы", box.Model.Items.OfType<ChatMessageItem>().Last().Text);
        Assert.Empty(box.Notices);

        box.Script.Enqueue(_ => Refuse("60"));
        var sending = box.SendAsync("Ещё");
        await Ui.Until(() => box.Model.WaitingText.Length > 0, "отсчёт");
        box.Model.Stop();
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Ответ остановлен.", Assert.Single(box.Notices));
        Assert.Empty(box.Model.WaitingText);
    });

    [Fact]
    public Task DatabaseCheckRunsFromChatOnlyOnClick() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddConnection("Учебная", "Учёт");
        box.AddModel(consent: false);
        Assert.Null(box.Model.CheckRequests);
        box.Model.SetWithDatabase(true);
        Assert.Equal(4, box.Model.CheckRequests);
        await box.SendAsync("Привет");
        Assert.Contains("Проверить модель", Assert.Single(box.Notices));
        box.Host.Consent = false;
        await box.Model.CheckModelAsync();
        Assert.Empty(box.Server.Requests);

        // Подставная модель инструменты не вызывает.
        box.Host.Consent = true;
        await box.Model.CheckModelAsync();
        Assert.NotEmpty(box.Server.Requests);
        Assert.Contains("работать не сможет", box.Notices[^1]);
        Assert.Equal(4, box.Model.CheckRequests);

        box.Script.Enqueue(_ => new FakeReply(429, "{}") { Headers = { ["Retry-After"] = "60" } });
        var check = box.Model.CheckModelAsync();
        await Ui.Until(() => box.Model.WaitingText.StartsWith("Лимит сервиса"), "отсчёт");
        box.Model.Stop();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Проверка остановлена.", box.Notices[^1]);
        Assert.False(box.Model.IsBusy);

        box.Script.Enqueue(r => FakeAnswers.For(r, null, new FakeCall("get_ticket", """{"city":"Тест","limit":3}""")));
        string Code(FakeRequest r) => (string)JsonNode.Parse((string)r.Json["messages"]!.AsArray().Last(m => (string?)m!["role"] == "tool")!["content"]!)!["code"]!;
        for (var i = 0; i < 2; i++)
            box.Script.Enqueue(r => FakeAnswers.For(r, null, new FakeCall("exchange_code", $$"""{"code":"{{Code(r)}}"}""")));
        box.Script.Enqueue(r => FakeAnswers.For(r, Code(r) + " " + System.Text.RegularExpressions.Regex.Match(r.Json["messages"]![0]!["content"]!.ToString(), "Q[A-Z]{6}").Value));
        await box.Model.CheckModelAsync();
        Assert.Contains("прошла проверку", box.Notices[^1]);
        Assert.Null(box.Model.CheckRequests);
    });

    [Fact]
    public Task PersonalDataWaitsForApproval() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        await box.SendAsync($"Найди ИИН {AiPeopleDatabases.Iin} в отделении Ромашкино");

        var preview = Assert.IsType<ChatPreview>(box.Model.Preview);
        Assert.Empty(box.Server.Requests);
        Assert.DoesNotContain(AiPeopleDatabases.Iin, preview.Text);
        var iin = Assert.Single(preview.Replacements);
        Assert.False(iin.CanRestore);
        box.Model.Restore(iin.Label);
        Assert.DoesNotContain(AiPeopleDatabases.Iin, box.Model.Preview!.Text);

        box.Model.Hide("Ромашкино");
        Assert.DoesNotContain("Ромашкино", box.Model.Preview!.Text);
        // Правка текста отменяет согласие.
        box.Model.Input += " срочно";
        Assert.Null(box.Model.Preview);
        await box.Model.SendAsync();
        Assert.Empty(box.Server.Requests);

        await box.Model.SendPreviewAsync();
        Assert.Single(box.Server.Requests);
        Assert.Contains("срочно", box.Server.Traffic);
        foreach (var place in new[] { box.Server.Traffic, Ui.Files(box.Folder) })
        {
            Assert.DoesNotContain(AiPeopleDatabases.Iin, place);
            Assert.DoesNotContain("Ромашкино", place);
        }
    });

    [Fact]
    public Task PasswordBlocksSending() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        await box.SendAsync("Server=srv;Database=d;User Id=u;Password=Vydumannyi1!");

        Assert.NotNull(box.Model.Preview!.Blocked);
        await box.Model.SendPreviewAsync();
        Assert.Empty(box.Server.Requests);
        Assert.Empty(box.Model.Chats);
    });

    [Fact]
    public Task FirstSendingNeedsConsent() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel(consent: false);
        box.Host.Consent = false;
        await box.SendAsync("Привет");
        Assert.Empty(box.Server.Requests);
        Assert.Equal("Привет", box.Model.Input);

        box.Host.Consent = true;
        await box.Model.SendAsync();
        await box.SendAsync("Ещё");
        Assert.Equal(2, box.Host.ConsentAsked);
        Assert.Equal(2, box.Server.Requests.Count);
    });

    [Fact]
    public Task ChangingProviderInDialogWarnsAboutHistory() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var first = box.AddModel("Первая");
        var second = box.AddModel("Вторая");
        box.Model.SelectModel(first.Id, "m");
        await box.SendAsync("Привет");
        Assert.Empty(box.Host.Questions);

        box.Host.Agree = false;
        box.Model.SelectModel(second.Id, "m");
        Assert.Contains("историю", Assert.Single(box.Host.Questions));
        Assert.Equal(first.Id, box.Model.Provider!.Id);

        box.Host.Agree = true;
        box.Model.SelectModel(second.Id, "m2");
        Assert.Equal(("Вторая", "m2"), (box.Model.Provider!.Name, box.Model.Model));
        await box.SendAsync("Дальше");
        Assert.Equal("m2", (string?)box.Server.Requests[^1].Json["model"]);
    });

    [Fact]
    public Task StopKeepsPartOfAnswer() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        box.Script.Enqueue(_ => new FakeReply(200, FakeAnswers.ChatChunk(new { role = "assistant", content = "Начало" }), "text/event-stream") { Hang = true });
        box.Model.Input = "Привет";
        var sending = box.Model.SendAsync();
        await Ui.Until(() => box.Model.Items.OfType<ChatMessageItem>().Any(m => m.Text == "Начало"), "часть ответа");
        Assert.True(box.Model.IsBusy);
        box.Model.Stop();
        await sending;

        Assert.False(box.Model.IsBusy);
        Assert.Contains("Ответ остановлен.", box.Notices);
    });

    [Fact]
    public Task ServerErrorIsExplainedWithoutItsText() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        box.Script.Enqueue(_ => FakeReply.Error(401, "invalid_api_key", "секретный текст сервера"));
        await box.SendAsync("Привет");

        Assert.NotEmpty(box.Notices);
        Assert.DoesNotContain(box.Notices, n => n.Contains("секретный"));
    });

    private FakeCall Query(string sql, object? parameters = null) => new(AiQueryService.Tool,
        JsonSerializer.Serialize(new { connection = "Учебная", database = db.Main, sql, parameters = parameters ?? Array.Empty<object>() }));

    [Fact]
    public Task DatabaseDialogShowsWhatModelGot() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var connection = box.AddConnection("Учебная", db.Main);
        box.AddModel();
        box.Model.SetWithDatabase(true);
        Assert.Equal(("Учебная", db.Main), (box.Model.Connection, box.Model.Database));

        // Непроверенная модель к базе не допускается.
        await box.SendAsync("Кто живёт в городе?");
        Assert.Empty(box.Server.Requests);
        Assert.Contains("проверку", Assert.Single(box.Notices));

        ChatBox.Verify(box.Services, box.Model.Provider!);
        box.Model.Refresh();
        box.Reply(null, Query("SELECT FullName, City FROM dbo.Patient WHERE Code = 5"));
        box.Reply("Готово:\n```sql\nSELECT City FROM dbo.Patient\n```");
        await box.Model.SendAsync();

        var tool = Assert.Single(box.Model.Items.OfType<ChatToolItem>());
        Assert.Equal(("Запрос к базе", "строк: 1", false), (tool.Title, tool.Outcome, tool.IsRunning));
        Assert.Contains("Город", tool.Details);
        Assert.DoesNotContain("Выдуманов", tool.Details);
        var got = (string)box.Server.Requests[^1].Json["messages"]!.AsArray().Last(m => (string?)m!["role"] == "tool")!["content"]!;
        foreach (var value in JsonNode.Parse(got)!["data"]!["rows"]![0]!.AsArray())
            Assert.Contains(value!.ToString(), tool.Details);
        Assert.Equal(29, box.Model.RemainingQueries);
        Assert.Equal(1, box.Confirmation.Asked);
        Assert.False(box.Model.CanChooseDatabase);

        box.Model.OpenSql("SELECT City FROM dbo.Patient");
        Assert.Equal((connection.Id, db.Main), (box.Host.Opened[0].Connection!.Value, box.Host.Opened[0].Database));
        // Ни одно действие с SQL запрос не выполнило.
        Assert.Equal(1, box.Confirmation.Asked);
    });

    [Fact]
    public Task StopCancelsWaitingQuery() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddConnection("Учебная", db.Main);
        box.AddModel(verified: true);
        box.Model.SetWithDatabase(true);
        box.Confirmation.Answer = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return AiConfirmAnswer.Allowed;
        };
        box.Reply(null, Query("SELECT City FROM dbo.Patient"));
        box.Model.Input = "Привет";
        var sending = box.Model.SendAsync();
        await Ui.Until(() => box.Confirmation.Asked == 1, "вопрос о запросе");
        box.Model.Stop();
        await sending;

        Assert.False(Assert.Single(box.Model.Items.OfType<ChatToolItem>()).IsRunning);
        Assert.Single(box.Server.Requests);
    });

    [Fact]
    public Task LabelInSqlBecomesParameterWithLocalValue() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        await box.SendAsync("ИИН " + AiPeopleDatabases.Iin);
        var label = Assert.Single(box.Model.Preview!.Replacements).Label;
        await box.Model.SendPreviewAsync();

        box.Model.OpenSql($"SELECT * FROM T WHERE Iin = '{label}'");
        var (script, _, _) = Assert.Single(box.Host.Opened);
        var value = Assert.Single(script.Values);
        Assert.Equal(AiPeopleDatabases.Iin, value.Value);
        Assert.DoesNotContain(AiPeopleDatabases.Iin, script.Sql);
        Assert.Contains("@" + value.Name.TrimStart('@'), script.Sql);

        // После перезапуска значения уже нет: приложение об этом говорит.
        var again = new ChatViewModel(box.Services, box.Host);
        again.Refresh();
        again.OpenChat(box.Model.Chat!.Id);
        again.OpenSql($"SELECT * FROM T WHERE Iin = '{label}'");
        Assert.Null(Assert.Single(box.Host.Opened[^1].Script.Values).Value);
        Assert.Contains(again.Items.OfType<ChatNoticeItem>(), n => n.Text.Contains("Введите сами"));
    });

    [Fact]
    public Task TabConnectionIsTakenOnlyIfAllowed() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var allowed = box.AddConnection("Учебная", db.Main);
        var hidden = box.AddConnection("Закрытая");
        box.AddModel();
        box.Host.TabConnection = (hidden.Id, db.Main);
        box.Model.TakeFromTab();
        Assert.False(box.Model.WithDatabase);
        box.Host.TabConnection = (allowed.Id, "master");
        box.Model.TakeFromTab();
        Assert.False(box.Model.WithDatabase);
        Assert.Equal(["Учебная"], box.Model.Connections);

        box.Host.TabConnection = (allowed.Id, db.Main);
        box.Model.TakeFromTab();
        Assert.Equal((true, "Учебная", db.Main), (box.Model.WithDatabase, box.Model.Connection, box.Model.Database));
    });

    [Fact]
    public Task DamagedAndNewerFilesAreReported() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        File.WriteAllText(Path.Combine(box.Folder, "ai-providers.json"), "сломан");
        box.Model.Refresh();
        Assert.NotNull(box.Model.SetupText);
        Assert.Equal("сломан", File.ReadAllText(Path.Combine(box.Folder, "ai-providers.json")));

        await using var other = new ChatBox();
        using (var file = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(other.Folder, "ai-history.db")};Pooling=False"))
        {
            file.Open();
            using var command = file.CreateCommand();
            command.CommandText = "PRAGMA user_version = 999;";
            command.ExecuteNonQuery();
        }

        other.AddModel();
        Assert.Contains("более новой", other.Model.SetupText);
    });

    [Fact]
    public Task DialogDeletedElsewhereIsClosed() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        await box.SendAsync("Привет");
        box.Services.Chats.Delete(box.Model.Chat!.Id);
        box.Services.Changed += box.Model.Refresh;
        box.Services.NotifyChanged();

        Assert.Null(box.Model.Chat);
        await box.SendAsync("Снова");
        Assert.Equal(2, box.Model.Items.Count);
    });
}

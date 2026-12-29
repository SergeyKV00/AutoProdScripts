using System.Text;
using System.Text.Json.Nodes;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Core.Tests;

public sealed class ChatStoreTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aps-ai-" + Guid.NewGuid().ToString("N"));
    private readonly Clock _clock = new();
    private readonly PlaceholderMap _map = new();
    private AiHistoryStore _history;
    private ChatStore _store;

    public ChatStoreTests() => (_history, _store) = Open();

    private (AiHistoryStore, ChatStore) Open()
    {
        var history = new AiHistoryStore(Path.Combine(_directory, "ai-history.db"), _clock);
        return (history, new ChatStore(history, _clock));
    }

    public void Dispose()
    {
        _history.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private long Call(Guid chat)
    {
        var id = _history.Begin(new AiCallContext(AiCallSource.Chat, chat), new AiCallStart("describe_table", 1));
        _history.Complete(id, new AiCallEnd(AiCallStatus.Ok, 1, false, 1, null));
        return id;
    }

    [Fact]
    public void DialogSurvivesRestartWithoutRealValues()
    {
        var iin = AiPeopleDatabases.Iin;
        var (connection, provider) = (Guid.NewGuid(), Guid.NewGuid());
        var chat = _store.Create(connection, "Main", provider, "m1");
        _store.Add(chat.Id, new ChatNewMessage(ChatAuthor.User, $"Визиты пациента {iin}, пароль: Vydumka77", Replacements: 1), _map);
        var message = _store.Add(chat.Id, new ChatNewMessage(ChatAuthor.Assistant, "Смотрю " + iin, InputTokens: 100, OutputTokens: 20, ProviderId: provider, Model: "m1")
        {
            Calls = [new ChatToolRequest("c1", "db_execute_readonly", JsonNode.Parse($$"""{"sql":"SELECT 1","parameters":[{"Value":"{{iin}}"}]}""")),
                new ChatToolRequest("c2", "describe_table", null)]
        }, _map);
        var call = Call(chat.Id);
        Assert.Equal(call, _store.LastCallId(chat.Id));
        _store.SaveResult(message, "c1", JsonNode.Parse($$"""{"rows":[["{{iin}}",5]]}"""), call, _map);
        _store.SetModel(chat.Id, provider, "m2");

        _history.Dispose();
        (_history, _store) = Open();

        var info = Assert.Single(_store.GetAll());
        Assert.Equal((connection, "Main", provider, "m2", 2, 100, 20),
            (info.ConnectionId!.Value, info.Database, info.ProviderId!.Value, info.Model, info.Messages, info.InputTokens, info.OutputTokens));
        Assert.StartsWith("Визиты пациента {{ИИН_1}}", info.Title);
        var messages = _store.Messages(chat.Id);
        Assert.Equal([(1, ChatAuthor.User, 1), (2, ChatAuthor.Assistant, 0)], messages.Select(m => (m.Number, m.Author, m.Replacements)));
        Assert.Equal("Смотрю {{ИИН_1}}", messages[1].Text);
        Assert.Equal(("c1", """{"rows":[["{{ИИН_1}}",5]]}""", call), (messages[1].Results[0].ProviderCall, messages[1].Results[0].Result, messages[1].Results[0].AiCallId));
        Assert.Contains("{{ИИН_1}}", messages[1].Results[0].Arguments);
        Assert.Null(messages[1].Results[1].Result);

        foreach (var file in Directory.GetFiles(_directory))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
            {
                var text = encoding.GetString(copy.ToArray());
                Assert.DoesNotContain(iin, text);
                Assert.DoesNotContain("Vydumka77", text);
            }
        }
    }

    [Fact]
    public void DeletedDialogKeepsCallRecord()
    {
        var chat = _store.Create(null, null, null, null);
        var other = _store.Create(null, null, null, null);
        var message = _store.Add(chat.Id, new ChatNewMessage(ChatAuthor.Assistant, "x") { Calls = [new ChatToolRequest("c", "t", null)] }, _map);
        _store.SaveResult(message, "c", null, Call(chat.Id), _map);

        _store.Delete(chat.Id);

        Assert.Equal(other.Id, Assert.Single(_store.GetAll()).Id);
        Assert.Empty(_store.Messages(chat.Id));
        Assert.Single(_history.Calls(chat.Id));
        Assert.Throws<InvalidOperationException>(() => _store.Add(chat.Id, new ChatNewMessage(ChatAuthor.User, "x"), _map));
    }

    [Fact]
    public void OldDialogsExpireAndRecentKeepResults()
    {
        var old = _store.Create(null, null, null, null);
        var live = _store.Create(null, null, null, null);
        var message = _store.Add(live.Id, new ChatNewMessage(ChatAuthor.Assistant, "x") { Calls = [new ChatToolRequest("c", "t", null)] }, _map);
        _store.SaveResult(message, "c", JsonValue.Create("ответ"), Call(live.Id), _map);

        _clock.Now = _clock.Now.AddDays(89);
        _store.Add(live.Id, new ChatNewMessage(ChatAuthor.User, "ещё"), _map);
        Assert.Equal(2, _store.GetAll().Count);
        _clock.Now = _clock.Now.AddDays(2);
        _history.DeleteExpired();

        Assert.Equal(live.Id, Assert.Single(_store.GetAll()).Id);
        Assert.Null(_store.Find(old.Id));
        // Запись о вызове истекла, сам ответ в живом диалоге остался.
        var result = Assert.Single(_store.Messages(live.Id)[0].Results);
        Assert.Equal(("\"ответ\"", null), (result.Result, result.AiCallId));
    }

    [Fact]
    public void LongTitleDoesNotCutLabel()
    {
        var chat = _store.Create(null, null, null, null);
        Assert.Equal("Новый диалог", chat.Title);
        _store.Add(chat.Id, new ChatNewMessage(ChatAuthor.User, new string('а', 55) + " " + AiPeopleDatabases.Iin + " дальше"), _map);
        _store.Add(chat.Id, new ChatNewMessage(ChatAuthor.User, "второе"), _map);
        Assert.Equal(new string('а', 55) + "…", _store.Find(chat.Id)!.Title);
    }
}

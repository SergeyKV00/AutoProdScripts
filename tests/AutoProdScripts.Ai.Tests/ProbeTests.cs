using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;

namespace AutoProdScripts.Ai.Tests;

/// <summary>Подставные модели: одна честная и несколько с типичными поломками.</summary>
public sealed partial class ProbeTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aps-ai-" + Guid.NewGuid().ToString("N"));
    private readonly FakeServer _server = new();
    private readonly ChatProviderStore _store;
    private readonly ChatProviderRegistry _registry = ChatProviderRegistry.CreateDefault();
    private readonly ChatProviderProfile _profile;

    public ProbeTests()
    {
        _store = new ChatProviderStore(Path.Combine(_directory, "ai-providers.json"), new MemorySecrets());
        _profile = _store.Save(new ChatProviderProfile { Name = "Проба", Address = _server.Address, Model = "m" }, null);
        _store.GiveConsent(_profile.Id);
    }

    // xunit 2 не вызывает IAsyncDisposable у классов тестов.
    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    [GeneratedRegex("Q[A-Z]{6}")]
    private static partial Regex Codes();

    /// <summary>Модель, которая делает всё как просят. <paramref name="change"/> портит отдельные ответы.</summary>
    private static FakeReply Honest(FakeRequest request, Func<string, List<string>, FakeReply?>? change = null)
    {
        var json = request.Json;
        var (rules, question, results) = Read(json);
        var word = Codes().Match(rules).Value;
        if (change?.Invoke(question, results) is { } broken)
            return broken;
        if (question.Contains("1 до 1000"))
            return new FakeReply(200, FakeAnswers.ChatChunk(new { role = "assistant", content = "один " }) + FakeAnswers.ChatChunk(new { content = "два " }), "text/event-stream") { Hang = true };
        if (question.Contains("поле sum"))
            return FakeAnswers.For(request, """{"sum":4}""");
        if (question.Contains("одновременно"))
        {
            return results.Count == 0
                ? FakeAnswers.For(request, null, Ticket("Тест"), Ticket("Проба"))
                : FakeAnswers.For(request, string.Join(' ', results));
        }

        if (!question.Contains("get_ticket"))
            return FakeAnswers.For(request, "Ответ длиннее одного куска. " + word);
        return results.Count switch
        {
            0 => FakeAnswers.For(request, null, Ticket("Тест")),
            < 3 => FakeAnswers.For(request, null, Exchange(results[^1])),
            _ => FakeAnswers.For(request, $"Код {results[^1]} {word}")
        };
    }

    private static FakeCall Ticket(string city) => new("get_ticket", $$"""{"city":"{{city}}","limit":3}""");
    private static FakeCall Exchange(string code) => new("exchange_code", $$"""{"code":"{{code}}"}""");

    private static (string Rules, string Question, List<string> Results) Read(JsonObject json)
    {
        if (json["contents"] is JsonArray contents)
        {
            return (string.Concat(json["systemInstruction"]?["parts"]?.AsArray().Select(p => (string?)p!["text"]) ?? []),
                (string)contents[0]!["parts"]![0]!["text"]!, FakeGemini.Results(json).Select(r => Codes().Match(r).Value).ToList());
        }

        var items = (json["messages"] ?? json["input"])!.AsArray();
        string Text(JsonNode? content) => content is JsonArray parts ? string.Concat(parts.Select(p => (string?)p!["text"])) : (string?)content ?? "";
        var rules = (string?)json["instructions"] ?? Text(items.FirstOrDefault(m => (string?)m!["role"] is "system" or "developer")?["content"]);
        var question = Text(items.First(m => (string?)m!["role"] == "user")!["content"]);
        var results = items.Where(m => (string?)m!["role"] == "tool" || (string?)m["type"] == "function_call_output")
            .Select(m => Codes().Match(Text(m!["content"] ?? m["output"])).Value).ToList();
        return (rules, question, results);
    }

    private async Task<Dictionary<ChatCapability, CapabilityCheck>> RunAsync() =>
        (await new ChatProviderProbe(_registry, _store).RunAsync(_profile.Id, "m", ProbeScope.Full)).Check.Items.ToDictionary(i => i.Capability);

    private bool Allowed => _store.Find(_profile.Id)!.AllowsDatabase("m", _registry.Get(_profile.Kind).Version);

    [Theory]
    [InlineData(ChatApi.ChatCompletions)]
    [InlineData(ChatApi.Responses)]
    public async Task HonestModelPassesEverything(ChatApi api)
    {
        _profile.Api = api;
        _store.Save(_profile, null);
        // Для отмены нужен поток, который не заканчивается, в формате своего протокола.
        _server.Reply = r => Honest(r, (question, _) => api == ChatApi.Responses && question.Contains("1 до 1000")
            ? new FakeReply(200, FakeAnswers.For(r, "один два три").Body.Split("event: response.output_item.done")[0], "text/event-stream") { Hang = true } : null);

        var items = await RunAsync();

        Assert.Equal(Enum.GetValues<ChatCapability>(), items.Keys.Order());
        Assert.All(items.Values, i => Assert.True(i.State == CapabilityState.Verified, $"{i.Capability}: {i.Reason}"));
        Assert.True(Allowed);
        Assert.All(_server.Requests, r => Assert.DoesNotContain("db_execute_readonly\"", string.Concat(r.Json["tools"]?.AsArray().Select(t => t!.ToJsonString()) ?? [])));
    }

    [Fact]
    public async Task GeminiPassesEverythingWithSignatures()
    {
        _profile.Kind = GeminiProvider.KindName;
        _profile.Model = "models/m";
        Assert.Equal("m", _store.Save(_profile, null).Model);
        _server.Reply = r => Honest(r, (question, _) => question.Contains("1 до 1000")
            ? new FakeReply(200, string.Concat(new[] { "один ", "два " }.Select(t => FakeGemini.Sse(FakeGemini.Chunk([FakeGemini.Text(t)])))), "text/event-stream") { Hang = true } : null);

        await new ChatProviderProbe(_registry, _store).RunAsync(_profile.Id, "m");
        Assert.Equal(4, _server.Requests.Count);
        Assert.True(Allowed);
        var items = await RunAsync();
        Assert.All(items.Values, i => Assert.True(i.State == CapabilityState.Verified, $"{i.Capability}: {i.Reason}"));
        Assert.DoesNotContain(FakeGemini.Signature("")[..8], File.ReadAllText(Path.Combine(_directory, "ai-providers.json")));
    }

    /// <summary>Совместимый с OpenAI адрес Google: подпись лежит в extra_content, и SDK её теряет.</summary>
    [Fact]
    public async Task CompatibleGoogleAddressAdvisesGeminiProfile()
    {
        var signed = 0;
        _server.Reply = r =>
        {
            var calls = r.Json["messages"]!.AsArray().SelectMany(m => m!["tool_calls"]?.AsArray() ?? []).ToList();
            if (calls.Any(c => c!["extra_content"] is null))
                return new FakeReply(400, "[" + FakeGemini.Error(400, "INVALID_ARGUMENT", FakeGemini.SignatureError).Body + "]");
            var reply = Honest(r);
            var body = reply.Body.Replace("\"type\":\"function\"", "\"extra_content\":{\"google\":{\"thought_signature\":\"cG9kcGlz\"}},\"type\":\"function\"");
            signed += body == reply.Body ? 0 : 1;
            return reply with { Body = body };
        };

        var result = await new ChatProviderProbe(_registry, _store).RunAsync(_profile.Id, "m");
        Assert.Equal((1, 2), (signed, _server.Requests.Count));
        var item = Assert.Single(result.Check.Items);
        Assert.Equal(CapabilityState.Failed, item.State);
        Assert.Contains("профиль «Gemini»", item.Reason);
    }

    [Theory]
    [InlineData("one", "Модель остановилась после вызова 1 из 3.")]
    [InlineData("invented", "Модель придумала код вместо полученного.")]
    [InlineData("text", "Модель написала вызов обычным текстом.")]
    [InlineData("lost", "В ответе нет последнего кода.")]
    [InlineData("json", null)]
    public async Task BrokenModelIsNotAllowedToDatabase(string how, string? reason)
    {
        _server.Reply = r => Honest(r, (question, results) => !question.StartsWith("Сделай") ? null : (how, results.Count) switch
        {
            ("one", 1) => FakeAnswers.For(r, "Готово"),
            ("invented", 1) => FakeAnswers.For(r, null, Exchange("QZZZZZZ")),
            ("invented", 2) => FakeAnswers.For(r, "Готово"),
            ("text", _) => FakeAnswers.For(r, """{"name":"get_ticket","arguments":{"city":"Тест"}}"""),
            ("lost", 3) => FakeAnswers.For(r, "Готово"),
            ("json", _) => FakeAnswers.For(r, null, new FakeCall("get_ticket", """{"city":"Те""")),
            _ => null
        });

        var items = await RunAsync();

        Assert.Equal(CapabilityState.Verified, items[ChatCapability.Answer].State);
        foreach (var chain in new[] { ChatCapability.ToolChain, ChatCapability.ToolChainStreaming, ChatCapability.ToolChainLongContext })
        {
            Assert.Equal(CapabilityState.Failed, items[chain].State);
            Assert.True(reason is null ? items[chain].Reason!.Contains("формате") : items[chain].Reason == reason, items[chain].Reason);
        }

        Assert.False(Allowed);
    }

    [Fact]
    public async Task ServerThatCutsBeginningIsNoticed()
    {
        // Маленький контекст: длинное начало молча отрезано.
        _server.Reply = r =>
        {
            var reply = Read(r.Json).Rules.Length > 3000 ? Honest(r with { Body = Codes().Replace(r.Body, "", 1) }) : Honest(r);
            return reply;
        };

        var items = await RunAsync();

        Assert.Equal(CapabilityState.Verified, items[ChatCapability.ToolChainStreaming].State);
        Assert.Equal("Начало разговора потеряно: не хватает размера контекста.", items[ChatCapability.ToolChainLongContext].Reason);
        Assert.False(Allowed);
    }

    [Fact]
    public async Task ServerFailureKeepsOldResult()
    {
        _server.Reply = r => Honest(r);
        await RunAsync();
        Assert.True(Allowed);

        _server.Reply = _ => FakeReply.Error(401, "invalid_api_key");
        var ex = await Assert.ThrowsAsync<ProviderException>(RunAsync);
        Assert.Equal(ProviderErrorKind.Access, ex.Error.Kind);
        Assert.True(Allowed);
    }

    [Fact]
    public async Task NothingIsSentWithoutConsent()
    {
        var other = _store.Save(new ChatProviderProfile { Name = "Без согласия", Address = _server.Address, Model = "m" }, null);
        var ex = await Assert.ThrowsAsync<ChatRefusedException>(() => new ChatProviderProbe(_registry, _store).RunAsync(other.Id, "m"));
        Assert.Equal("consent", ex.Code);
        Assert.Empty(_server.Requests);
    }

    [Fact]
    public async Task ToolSupportPrefersRealCheck()
    {
        CapabilityState? State(ProviderModel? listed) => ChatProviderProbe.ToolSupport(_store.Find(_profile.Id)!, "m", "1", listed);
        Assert.Null(State(null));
        Assert.Equal(CapabilityState.Declared, State(new ProviderModel("m", null, ["tools"])));
        Assert.Equal(CapabilityState.Documented, ChatProviderProbe.ToolSupport(ProviderPreset.All[1].CreateProfile(), "m", "1", null));
        _server.Reply = r => Honest(r, (_, results) => results.Count == 1 ? FakeAnswers.For(r, "Готово") : null);
        await RunAsync();
        Assert.Equal(CapabilityState.Failed, State(new ProviderModel("m", null, ["tools"])));
    }
}

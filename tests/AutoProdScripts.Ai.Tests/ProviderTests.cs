using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Connections;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Tests;

internal sealed class MemorySecrets : ISecretStore
{
    public Dictionary<string, string> Items { get; } = [];
    public bool TrySave(string key, string secret) { Items[key] = secret; return true; }
    public string? Load(string key) => Items.GetValueOrDefault(key);
    public void Delete(string key) => Items.Remove(key);
}

public sealed class ProviderTests : IAsyncLifetime
{
    private const string Key = "vydumannyi-klyuch-0001";
    private const string HeaderValue = "vydumannoe-znachenie-7";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aps-ai-" + Guid.NewGuid().ToString("N"));
    private readonly MemorySecrets _secrets = new();
    private readonly OpenAiCompatibleProvider _provider = new();
    private readonly FakeServer _server = new();
    private readonly ChatProviderStore _store;

    public ProviderTests() => _store = Open();

    private string FilePath => Path.Combine(_directory, "ai-providers.json");
    private ChatProviderStore Open() => new(FilePath, _secrets);

    // xunit 2 не вызывает IAsyncDisposable у классов тестов.
    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private ChatProviderProfile Profile(ChatApi api = ChatApi.ChatCompletions, string name = "Свой") =>
        new() { Name = name, Api = api, Address = _server.Address, Model = "m" };

    private async Task<string> AskAsync(ChatProviderProfile profile, ProviderSecret? secret = null, bool stream = false)
    {
        using var client = _provider.CreateClient(profile, secret ?? ProviderSecret.None);
        return stream
            ? (await client.GetStreamingResponseAsync("вопрос").ToChatResponseAsync()).Text
            : (await client.GetResponseAsync("вопрос")).Text;
    }

    private async Task<ProviderError> FailAsync(ChatProviderProfile profile, bool stream = false, ProviderSecret? secret = null)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => AskAsync(profile, secret, stream));
        Assert.DoesNotContain("текст сервера", ex.ToString());
        return _provider.Classify(ex);
    }

    [Fact]
    public void PresetsAreReadAndValid()
    {
        Assert.Equal(["openai", "groq", "openrouter", "gemini", "ollama", "custom"], ProviderPreset.All.Select(p => p.Id));
        foreach (var preset in ProviderPreset.All.Where(p => p.Id != "custom"))
            Assert.Equal(preset.Address, _store.Save(preset.CreateProfile(), null).Address);
        Assert.Equal(ChatApi.Responses, ProviderPreset.All[0].Api);
        Assert.Equal("""{"require_parameters":true,"data_collection":"deny"}""", ProviderPreset.All[2].Parameters!["provider"]!.ToJsonString());
    }

    [Theory]
    [InlineData(ChatApi.ChatCompletions, false)]
    [InlineData(ChatApi.ChatCompletions, true)]
    [InlineData(ChatApi.Responses, false)]
    [InlineData(ChatApi.Responses, true)]
    public async Task OwnAddressAnswers(ChatApi api, bool stream)
    {
        _server.Reply = r => FakeAnswers.For(r, "Готово, проверка");
        var profile = Profile(api);
        profile.Parameters = new JsonObject { ["provider"] = new JsonObject { ["data_collection"] = "deny" } };

        Assert.Equal("Готово, проверка", await AskAsync(profile, new ProviderSecret { ApiKey = Key, Headers = new Dictionary<string, string> { ["X-Team"] = HeaderValue } }, stream));

        var request = Assert.Single(_server.Requests);
        Assert.Equal(api == ChatApi.Responses ? "/v1/responses" : "/v1/chat/completions", request.Path);
        Assert.Equal("Bearer " + Key, request.Headers["Authorization"]);
        Assert.Equal(HeaderValue, request.Headers["X-Team"]);
        Assert.Equal("deny", (string?)request.Json["provider"]!["data_collection"]);
        Assert.Equal("m", (string?)request.Json["model"]);
        if (api == ChatApi.Responses)
            Assert.False((bool)request.Json["store"]!);
    }

    [Theory]
    [InlineData(ChatApi.ChatCompletions)]
    [InlineData(ChatApi.Responses)]
    public async Task NoKeyMeansNoHeader(ChatApi api)
    {
        _server.Reply = r => FakeAnswers.For(r, "да");
        await AskAsync(Profile(api));
        await _provider.ListModelsAsync(Profile(), ProviderSecret.None, default).ContinueWith(_ => { });
        Assert.All(_server.Requests, r => Assert.False(r.Headers.ContainsKey("Authorization")));
    }

    [Theory]
    [InlineData(ChatApi.ChatCompletions, false)]
    [InlineData(ChatApi.ChatCompletions, true)]
    [InlineData(ChatApi.Responses, false)]
    [InlineData(ChatApi.Responses, true)]
    public async Task ToolLoopSendsWholeHistory(ChatApi api, bool stream)
    {
        var step = 0;
        _server.Reply = r => ++step <= 2 ? FakeAnswers.For(r, "Смотрю.", new FakeCall("next", $$"""{"code":"шаг {{step}}"}""")) : FakeAnswers.For(r, "Итог");
        var seen = new List<string>();
        var tool = AIFunctionFactory.Create((string code) => { seen.Add(code); return "ответ " + code; }, "next");
        using var client = new FunctionInvokingChatClient(_provider.CreateClient(Profile(api), ProviderSecret.None));
        var options = new ChatOptions { Tools = [tool] };

        var answer = stream
            ? await client.GetStreamingResponseAsync("вопрос", options).ToChatResponseAsync()
            : await client.GetResponseAsync("вопрос", options);

        Assert.EndsWith("Итог", answer.Text);
        Assert.Equal(["шаг 1", "шаг 2"], seen);
        var last = _server.Requests[^1].Json;
        Assert.Null(last["previous_response_id"]);
        var items = (api == ChatApi.Responses ? last["input"] : last["messages"])!.AsArray();
        // Вопрос, затем оба вызова и оба ответа по порядку.
        var outputs = items.Where(i => (string?)i!["type"] == "function_call_output" || (string?)i["role"] == "tool")
            .Select(i => (string?)(i!["output"] ?? i["content"])).ToList();
        Assert.Equal(["\"ответ шаг 1\"", "\"ответ шаг 2\""], outputs);
        Assert.Equal(2, items.Count(i => (string?)i!["type"] == "function_call" || i["tool_calls"] is not null));
    }

    [Theory]
    [InlineData(401, "invalid_api_key", ProviderErrorKind.Access)]
    [InlineData(403, "forbidden", ProviderErrorKind.Access)]
    [InlineData(404, "model_not_found", ProviderErrorKind.NotFound)]
    [InlineData(429, "rate_limit_exceeded", ProviderErrorKind.RateLimit)]
    [InlineData(400, "context_length_exceeded", ProviderErrorKind.ContextOverflow)]
    [InlineData(400, "tool_use_failed", ProviderErrorKind.ToolFormat)]
    [InlineData(400, "other", ProviderErrorKind.Rejected)]
    [InlineData(500, "server_error", ProviderErrorKind.ServerFailure)]
    [InlineData(302, null, ProviderErrorKind.Redirect)]
    public async Task ErrorsAreClassifiedWithoutBody(int status, string? code, ProviderErrorKind kind)
    {
        await using var other = new FakeServer(r => FakeAnswers.For(r, "чужой"));
        _server.Reply = _ => FakeReply.Error(status, code!) is var reply && status == 302
            ? new FakeReply(302, "") { Headers = { ["Location"] = other.Address + "/chat/completions" } }
            : new FakeReply(status, reply.Body) { Headers = { ["Retry-After"] = "17" } };

        foreach (var stream in new[] { false, true })
        {
            var error = await FailAsync(Profile(), stream);
            Assert.Equal((kind, status, code), (error.Kind, error.Status, error.Code));
            Assert.Equal(status == 429 ? 17 : null, error.RetryAfterSeconds);
        }

        // Без автоповторов; по переадресации никто не пошёл.
        Assert.Equal(2, _server.Requests.Count);
        Assert.Empty(other.Requests);
    }

    [Theory]
    [InlineData("""{"error":{"code":"unsupported_parameter","message":"текст сервера"}}""", ProviderErrorKind.UnsupportedParameter)]
    [InlineData("""{"error":{"message":"Unrecognized request argument supplied: x текст сервера"}}""", ProviderErrorKind.UnsupportedParameter)]
    [InlineData("""{"error":{"message":"The model `x` does not exist текст сервера"}}""", ProviderErrorKind.NotFound)]
    [InlineData("""{"error":{"message":"Incorrect API key provided текст сервера"}}""", ProviderErrorKind.Access)]
    [InlineData("""[{"error":{"code":400,"message":"Function call is missing a thought_signature текст сервера","status":"INVALID_ARGUMENT"}}]""", ProviderErrorKind.MissingSignature)]
    public async Task ReasonOfRefusalIsRecognised(string body, ProviderErrorKind kind)
    {
        _server.Reply = _ => new FakeReply(400, body);
        var error = await FailAsync(Profile());
        Assert.Equal(kind, error.Kind);
        Assert.DoesNotContain("текст сервера", error.Message);
        Assert.Equal(kind == ProviderErrorKind.MissingSignature, error.Message.Contains("профиль «Gemini»"));
    }

    [Fact]
    public async Task ContextOverflowIsFoundByText()
    {
        _server.Reply = _ => FakeReply.Error(400, "invalid", "This model's maximum context length is 8192 tokens. текст сервера");
        Assert.Equal(ProviderErrorKind.ContextOverflow, (await FailAsync(Profile())).Kind);
    }

    [Fact]
    public async Task KeyEchoedByServerIsNotShown()
    {
        _server.Reply = _ => FakeReply.Error(401, Key, "wrong key " + Key);
        var error = await FailAsync(Profile(), secret: new ProviderSecret { ApiKey = Key });
        Assert.Equal((ProviderErrorKind.Access, "x"), (error.Kind, error.Code));
        Assert.DoesNotContain(Key, error.Message);
    }

    [Fact]
    public async Task OneRetryBeforeAnswerOnly()
    {
        var count = 0;
        _server.Reply = r => ++count == 1 ? new FakeReply(503, "") : FakeAnswers.For(r, "да");
        Assert.Equal("да", await AskAsync(Profile()));
        Assert.Equal(2, count);

        _server.Reply = _ => new FakeReply(503, "");
        Assert.Equal(ProviderErrorKind.ServerFailure, (await FailAsync(Profile())).Kind);
        Assert.Equal(4, _server.Requests.Count);

        // Поток оборван после первых частей: повтора нет.
        _server.Reply = _ => new FakeReply(200, FakeAnswers.ChatChunk(new { role = "assistant", content = "Нач" }), "text/event-stream", Tear: true);
        Assert.Equal(ProviderErrorKind.Interrupted, (await FailAsync(Profile(), stream: true)).Kind);
        Assert.Equal(5, _server.Requests.Count);
    }

    [Fact]
    public async Task UnreachableAddress()
    {
        var profile = Profile();
        await _server.DisposeAsync();
        Assert.Equal(ProviderErrorKind.Unavailable, (await FailAsync(profile)).Kind);
    }

    [Fact]
    public void CertificateErrorIsRecognised() => Assert.Equal(ProviderErrorKind.Certificate,
        _provider.Classify(new InvalidOperationException("x", new HttpRequestException(HttpRequestError.SecureConnectionError))).Kind);

    [Theory]
    [InlineData("http://example.test/v1")]
    [InlineData("http://192.168.0.5:11434/v1")]
    [InlineData("ftp://localhost/v1")]
    [InlineData("https://user:pass@example.test/v1")]
    [InlineData("https://example.test/v1?key=1")]
    [InlineData("example.test/v1")]
    [InlineData("")]
    public void WrongAddressIsRefused(string address)
    {
        var profile = Profile();
        profile.Address = address;
        Assert.Throws<InvalidOperationException>(() => _store.Save(profile, null));
        Assert.Throws<InvalidOperationException>(() => _provider.CreateClient(profile, ProviderSecret.None));
    }

    [Theory]
    [InlineData("model")]
    [InlineData("Messages")]
    [InlineData("input")]
    [InlineData("tools")]
    [InlineData("stream")]
    [InlineData("store")]
    [InlineData("previous_response_id")]
    [InlineData("web_search_options")]
    public void ReservedParametersAreRefused(string name)
    {
        var profile = Profile();
        profile.Parameters = new JsonObject { [name] = "x" };
        Assert.Throws<InvalidOperationException>(() => _store.Save(profile, null));
        Assert.Throws<InvalidOperationException>(() => _provider.CreateClient(profile, ProviderSecret.None));
    }

    [Fact]
    public void SeveralAccountsOfOneServiceKeepOwnKeys()
    {
        var first = _store.Save(Profile(name: "Первый"), new ProviderSecret { ApiKey = Key });
        var second = _store.Save(Profile(name: "Второй"), new ProviderSecret { ApiKey = "drugoi-klyuch", Headers = new Dictionary<string, string> { ["X-Team"] = HeaderValue } });
        Assert.Throws<InvalidOperationException>(() => _store.Save(Profile(name: "первый"), null));

        var again = Open();
        Assert.Equal(Key, again.LoadSecret(first).ApiKey);
        Assert.Equal(("drugoi-klyuch", HeaderValue), (again.LoadSecret(second).ApiKey, again.LoadSecret(second).Headers["X-Team"]));
        var file = File.ReadAllText(FilePath);
        Assert.DoesNotContain(Key, file);
        Assert.DoesNotContain("drugoi-klyuch", file);
        Assert.DoesNotContain(HeaderValue, file);

        again.Delete(second.Id);
        Assert.Equal([ChatProviderStore.SecretKey(first.Id)], _secrets.Items.Keys);
        again.Save(first, ProviderSecret.None);
        Assert.Empty(_secrets.Items);
        Assert.Null(again.LoadSecret(again.Find(first.Id)!).ApiKey);
    }

    [Fact]
    public void NewAddressNeedsNewKeyAndConsent()
    {
        var profile = _store.Save(Profile(), new ProviderSecret { ApiKey = Key });
        Assert.False(profile.HasConsent);
        _store.GiveConsent(profile.Id);
        profile = _store.Find(profile.Id)!;
        Assert.True(profile.HasConsent);
        profile.Name = "Другое имя";
        Assert.True(_store.Save(profile, null).HasConsent);

        // Правка файла в обход приложения не отдаст ключ другому серверу.
        var edited = profile.Clone();
        edited.Address = "https://example.test/v1";
        Assert.Throws<InvalidOperationException>(() => _store.LoadSecret(edited));

        // Согласие нельзя принести в самом профиле.
        edited.ConsentAddress = edited.Address;
        edited = _store.Save(edited, null);
        Assert.False(edited.HasConsent);
        Assert.Null(edited.SecretName);
        Assert.Empty(_secrets.Items);
    }

    [Fact]
    public void AnySettingResetsModelCheck()
    {
        var profile = _store.Save(Profile(), null);
        CapabilityCheck Item(ChatCapability c) => new(c, CapabilityState.Verified, DateTimeOffset.UtcNow);
        _store.SaveCheck(profile.Id, new ModelCheck("m", profile.Fingerprint("m", "1"),
            [Item(ChatCapability.ToolChain), Item(ChatCapability.ToolChainStreaming), Item(ChatCapability.ToolChainLongContext)]));
        profile = Open().Find(profile.Id)!;
        Assert.True(profile.AllowsDatabase("m", "1"));
        Assert.False(profile.AllowsDatabase("m", "2"));
        Assert.False(profile.AllowsDatabase("другая", "1"));
        foreach (var change in new Action<ChatProviderProfile>[]
                 {
                     p => p.Address = "https://example.test/v1", p => p.Api = ChatApi.Responses,
                     p => p.Parameters["temperature"] = 0, p => p.ContextSize = 1000
                 })
        {
            var copy = profile.Clone();
            change(copy);
            Assert.False(copy.AllowsDatabase("m", "1"));
        }

        _store.ResetCheck(profile.Id, "m");
        Assert.False(_store.Find(profile.Id)!.AllowsDatabase("m", "1"));
    }

    [Theory]
    [InlineData("не json")]
    [InlineData("""{"Format":2,"Providers":[]}""")]
    [InlineData("""{"Format":1,"Providers":[{"Name":"a","Address":"http://example.test/v1"}]}""")]
    public void BrokenFileIsNotOverwritten(string text)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(FilePath, text);
        Assert.Throws<InvalidDataException>(Open);
        Assert.Equal(text, File.ReadAllText(FilePath));
    }

    [Fact]
    public async Task ModelListIsReadDirectlyAndCachedInMemory()
    {
        _server.Reply = _ => new FakeReply(200, """
            {"data":[{"id":"b","context_length":8192,"supported_parameters":["tools","temperature"]},
                     {"id":"a","context_window":4096,"supported_parameters":["temperature"]},{"id":"c"},{"name":"без id"}]}
            """);
        var profile = _store.Save(Profile(), new ProviderSecret { ApiKey = Key });
        var models = new ProviderModels(new ChatProviderRegistry(_provider), _store);

        var list = await models.GetAsync(profile.Id, false, default);
        Assert.Equal([("a", 4096, false), ("b", 8192, true), ("c", null, null)], list.Select(m => (m.Id, m.ContextSize, m.DeclaresTools)));
        await models.GetAsync(profile.Id, false, default);
        Assert.Equal("/v1/models", Assert.Single(_server.Requests).Path);
        Assert.DoesNotContain("8192", File.ReadAllText(FilePath));

        _server.Reply = _ => FakeReply.Error(401, "invalid_api_key");
        var ex = await Assert.ThrowsAsync<ProviderException>(() => models.GetAsync(profile.Id, true, default));
        Assert.Equal(ProviderErrorKind.Access, ex.Error.Kind);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void KeyLivesInCredentialManager()
    {
        // Имя записи — по случайному Id, чужие записи не затрагиваются.
        var store = new ChatProviderStore(FilePath, new CredentialSecretStore());
        var profile = Profile();
        try
        {
            profile = store.Save(profile, new ProviderSecret { ApiKey = Key, Headers = new Dictionary<string, string> { ["X-Team"] = HeaderValue } });
            Assert.Equal(Key, store.LoadSecret(profile).ApiKey);
            Assert.True(CredentialManagerStore.TryLoad(profile.SecretName!, out _));
        }
        finally
        {
            store.Delete(profile.Id);
        }

        Assert.False(CredentialManagerStore.TryLoad(ChatProviderStore.SecretKey(profile.Id), out _));
    }
}

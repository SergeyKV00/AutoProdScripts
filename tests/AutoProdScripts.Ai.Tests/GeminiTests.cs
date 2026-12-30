using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Tests;

public sealed class GeminiTests : IAsyncLifetime
{
    private const string Key = "vydumannyi-klyuch-0001";

    private readonly GeminiProvider _provider = new();
    private readonly FakeServer _server = new();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _server.DisposeAsync();

    private ChatProviderProfile Profile(string model = "m") =>
        new() { Name = "Gemini", Kind = GeminiProvider.KindName, Address = _server.Address, Model = model };

    private async Task<ChatResponse> AskAsync(bool stream = true, ChatOptions? options = null, string model = "m", params ChatMessage[] messages)
    {
        using var client = _provider.CreateClient(Profile(model), new ProviderSecret { ApiKey = Key });
        if (messages.Length == 0)
            messages = [new ChatMessage(ChatRole.User, "вопрос")];
        return stream ? await client.GetStreamingResponseAsync(messages, options).ToChatResponseAsync() : await client.GetResponseAsync(messages, options);
    }

    private async Task<ProviderError> FailAsync(bool stream = true)
    {
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => AskAsync(stream));
        Assert.DoesNotContain("текст сервера", ex.ToString());
        return _provider.Classify(ex);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyGoesOnlyInHeaderAndEnvironmentIsIgnored(bool stream)
    {
        var values = new Dictionary<string, string>
        {
            ["GOOGLE_API_KEY"] = "klyuch-okruzheniya", ["GEMINI_API_KEY"] = "klyuch-okruzheniya", ["GOOGLE_GENAI_USE_VERTEXAI"] = "true",
            ["GOOGLE_GENAI_USE_ENTERPRISE"] = "true", ["GOOGLE_CLOUD_PROJECT"] = "chuzhoi-proekt", ["GOOGLE_CLOUD_LOCATION"] = "chuzhoe-mesto",
            ["GOOGLE_GEMINI_BASE_URL"] = "https://example.test", ["GOOGLE_VERTEX_BASE_URL"] = "https://example.test", ["GOOGLE_GENAI_API_VERSION"] = "v9"
        };
        var old = values.Keys.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (name, value) in values)
                Environment.SetEnvironmentVariable(name, value);
            _server.Reply = r => FakeAnswers.For(r, "Готово, проверка");
            Assert.Equal("Готово, проверка", (await AskAsync(stream, model: "models/m")).Text);
            using var keyless = _provider.CreateClient(Profile(), ProviderSecret.None);
            await keyless.GetResponseAsync("вопрос");
        }
        finally
        {
            foreach (var (name, value) in old)
                Environment.SetEnvironmentVariable(name, value);
        }

        var request = _server.Requests[0];
        Assert.Equal(stream ? "/v1/v1beta/models/m:streamGenerateContent?alt=sse" : "/v1/v1beta/models/m:generateContent", request.Path);
        Assert.Equal(Key, request.Headers["x-goog-api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.False(_server.Requests[1].Headers.ContainsKey("x-goog-api-key"));
        Assert.DoesNotContain("okruzheniya", _server.Traffic);
        Assert.DoesNotContain("chuzho", _server.Traffic);
        Assert.Null(request.Json["tools"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParallelCallsWithoutIdsKeepSignatureAndOrder(bool stream)
    {
        _server.Reply = r => FakeGemini.Calls(r.Json).Count == 0
            ? FakeAnswers.For(r, "Смотрю.", new FakeCall("next", """{"code":"а"}""", ""), new FakeCall("next", """{"code":"б"}""", ""))
            : new FakeReply(200, r.Streams ? FakeGemini.Sse(FakeGemini.Chunk([FakeGemini.Text("Итог")], "STOP")) : FakeGemini.Chunk([FakeGemini.Text("Итог")], "STOP"),
                r.Streams ? "text/event-stream" : "application/json");
        using var client = new FunctionInvokingChatClient(_provider.CreateClient(Profile(), ProviderSecret.None));
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string code) => "ответ " + code, "next")] };
        var answer = stream ? await client.GetStreamingResponseAsync("вопрос", options).ToChatResponseAsync() : await client.GetResponseAsync("вопрос", options);

        Assert.EndsWith("Итог", answer.Text);
        var body = _server.Requests[^1].Json;
        var calls = FakeGemini.Calls(body);
        Assert.Equal(FakeGemini.Signature(""), (string?)calls[0]["thoughtSignature"]);
        var ids = calls.Select(c => (string)c["functionCall"]!["id"]!).ToList();
        Assert.Equal(2, ids.Distinct().Count());
        // Оба ответа — одним сообщением сразу после вызовов.
        var results = body["contents"]!.AsArray()[^1]!["parts"]!.AsArray();
        Assert.Equal(ids, results.Select(p => (string)p!["functionResponse"]!["id"]!));
        Assert.Contains("ответ а", results[0]!.ToJsonString(FakeAnswers.Readable));
    }

    [Fact]
    public async Task ForeignCallsGetServiceSignature()
    {
        _server.Reply = r => FakeAnswers.For(r, "да");
        await AskAsync(messages:
        [
            new(ChatRole.User, "раньше"),
            new(ChatRole.Assistant, [new FunctionCallContent("call_1_0", "a", new Dictionary<string, object?>()), new FunctionCallContent("call_1_1", "b", new Dictionary<string, object?>())]),
            // Из истории ответы приходят отдельными сообщениями.
            new(ChatRole.Tool, [new FunctionResultContent("call_1_0", "{}")]),
            new(ChatRole.Tool, [new FunctionResultContent("call_1_1", "{}")]),
            new(ChatRole.User, "теперь")
        ]);
        Assert.All(FakeGemini.Calls(Assert.Single(_server.Requests).Json), c => Assert.Equal(FakeGemini.Foreign, (string?)c["thoughtSignature"]));
    }

    [Fact]
    public void ToolSchemasKeepMeaning()
    {
        foreach (var tool in AiToolCatalog.Create(null!, null!, new AiCallContext(AiCallSource.Chat, Guid.Empty)))
        {
            var source = JsonNode.Parse(tool.JsonSchema.GetRawText())!;
            var result = GeminiProvider.Simplify(source);
            Assert.Equal((string?)source["type"], (string?)result["type"]);
            Assert.True(JsonNode.DeepEquals(source["required"], result["required"]));
            var properties = source["properties"]?.AsObject() ?? [];
            Assert.Equal(properties.Select(p => p.Key), (result["properties"]?.AsObject() ?? []).Select(p => p.Key));
            foreach (var (name, property) in properties)
            {
                var copy = result["properties"]![name]!;
                Assert.StartsWith((string?)property!["description"] ?? "", (string?)copy["description"] ?? "");
                Assert.False(copy.AsObject().ContainsKey("default"));
                Assert.Equal(property["enum"]?.AsArray().Where(v => v is not null).Select(v => (string?)v), copy["enum"]?.AsArray().Select(v => (string?)v));
                if (property["default"] is { } value)
                    Assert.Contains("По умолчанию: " + value.ToJsonString(), (string?)copy["description"]);
                Assert.IsAssignableFrom<JsonValue>(copy["type"] ?? JsonValue.Create("нет"));
                Assert.True(JsonNode.DeepEquals(property["items"]?["required"], copy["items"]?["required"]));
                Assert.Equal(property["items"]?["properties"]?.AsObject().Select(p => p.Key), copy["items"]?["properties"]?.AsObject().Select(p => p.Key));
            }
        }
    }

    [Theory]
    [InlineData("MALFORMED_FUNCTION_CALL", ProviderErrorKind.ToolFormat)]
    [InlineData("UNEXPECTED_TOOL_CALL", ProviderErrorKind.ToolFormat)]
    [InlineData("SAFETY", ProviderErrorKind.Blocked)]
    [InlineData("PROHIBITED_CONTENT", ProviderErrorKind.Blocked)]
    [InlineData("MISSING_THOUGHT_SIGNATURE", ProviderErrorKind.Incomplete)]
    [InlineData("SOMETHING_NEW", ProviderErrorKind.Incomplete)]
    [InlineData(null, ProviderErrorKind.Blocked)]
    public async Task StopReasonIsNotLost(string? reason, ProviderErrorKind kind)
    {
        var body = reason is null ? """{"promptFeedback":{"blockReason":"SAFETY"}}""" : $$"""{"candidates":[{"index":0,"finishReason":"{{reason}}"}]}""";
        _server.Reply = r => r.Streams ? new FakeReply(200, FakeGemini.Sse(body), "text/event-stream") : new FakeReply(200, body);
        Assert.Equal(kind, (await FailAsync()).Kind);
        Assert.Equal(kind, (await FailAsync(stream: false)).Kind);
        Assert.Equal(2, _server.Requests.Count);
    }

    private const string RetryInfo = "type.googleapis.com/google.rpc.RetryInfo";

    private static Dictionary<string, object> Retry(string delay) => new() { ["@type"] = RetryInfo, ["retryDelay"] = delay };

    private static object Quota(string id) => new { violations = new[] { new { quotaId = id } } };

    [Theory]
    [InlineData("GenerateRequestsPerMinutePerProjectPerModel-FreeTier", LimitPeriod.Minute, LimitUnit.Requests, 34)]
    [InlineData("GenerateContentInputTokensPerModelPerMinute-FreeTier", LimitPeriod.Minute, LimitUnit.Tokens, 34)]
    // При дневном лимите Google тоже просит подождать секунды: верить этому нельзя.
    [InlineData("GenerateRequestsPerDayPerProjectPerModel-FreeTier", LimitPeriod.Day, LimitUnit.Requests, null)]
    public async Task LimitIsReadFromBody(string quota, LimitPeriod period, LimitUnit unit, int? wait)
    {
        _server.Reply = _ => FakeGemini.Error(429, "RESOURCE_EXHAUSTED", "текст сервера, limit: 20", Quota(quota), Retry("33.4s"));
        var error = await FailAsync();
        Assert.Equal((ProviderErrorKind.RateLimit, wait, period, unit), (error.Kind, error.RetryAfterSeconds, error.Limit!.Period!.Value, error.Limit.Unit!.Value));
        Assert.Equal(wait is null ? null : TimeSpan.FromSeconds(34), LimitWaiter.PauseAfter(error, 0));
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task ZeroLimitMeansNoQuota()
    {
        _server.Reply = _ => FakeGemini.Error(429, "RESOURCE_EXHAUSTED", "Quota exceeded, limit: 0, model: m", Retry("5s"));
        var error = await FailAsync();
        Assert.True(error.Limit!.NoQuota);
        Assert.Null(LimitWaiter.PauseAfter(error, 0));
    }

    [Theory]
    [InlineData(400, "API key not valid. Please pass a valid API key.", ProviderErrorKind.Access)]
    [InlineData(400, "User location is not supported for the API use.", ProviderErrorKind.Region)]
    [InlineData(400, "Invalid JSON payload received. Unknown name \"x\": Cannot find field.", ProviderErrorKind.UnsupportedParameter)]
    [InlineData(400, "The input token count (9) exceeds the maximum number of tokens allowed (5).", ProviderErrorKind.ContextOverflow)]
    [InlineData(400, FakeGemini.SignatureError, ProviderErrorKind.Rejected)]
    [InlineData(400, "другое", ProviderErrorKind.Rejected)]
    [InlineData(403, "x", ProviderErrorKind.Access)]
    [InlineData(404, "models/m is not found for API version v1beta", ProviderErrorKind.NotFound)]
    [InlineData(500, "x", ProviderErrorKind.ServerFailure)]
    public async Task ErrorsAreRecognised(int status, string message, ProviderErrorKind kind)
    {
        _server.Reply = _ => FakeGemini.Error(status, "INVALID_ARGUMENT", message + " текст сервера");
        foreach (var stream in new[] { false, true })
        {
            var error = await FailAsync(stream);
            Assert.Equal((kind, status), (error.Kind, error.Status));
            Assert.DoesNotContain("Gemini", error.Message);
        }

        Assert.Equal(2, _server.Requests.Count);
    }

    [Fact]
    public async Task ErrorInsideStreamHasNoText()
    {
        _server.Reply = _ => new FakeReply(200, FakeGemini.Sse(FakeGemini.Chunk([FakeGemini.Text("Нач")]))
            + FakeGemini.Sse("""{"error":{"code":503,"message":"текст сервера","status":"UNAVAILABLE"}}"""), "text/event-stream");
        Assert.Equal(ProviderErrorKind.ServerFailure, (await FailAsync()).Kind);
        Assert.Single(_server.Requests);
    }

    [Fact]
    public async Task RedirectIsNotFollowed()
    {
        await using var other = new FakeServer(r => FakeAnswers.For(r, "чужой"));
        _server.Reply = _ => new FakeReply(302, "") { Headers = { ["Location"] = other.Address } };
        Assert.Equal(ProviderErrorKind.Redirect, (await FailAsync()).Kind);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task ModelListHasOnlyChatModels()
    {
        _server.Reply = r => new FakeReply(200, r.Path.Contains("pageToken=a%2Bb")
            ? """{"models":[{"name":"models/a","supportedGenerationMethods":["generateContent"]}]}"""
            : """{"models":[{"name":"models/b","inputTokenLimit":1048576,"supportedGenerationMethods":["countTokens","generateContent"]},{"name":"models/vector","supportedGenerationMethods":["embedContent"]}],"nextPageToken":"a+b"}""");
        var list = await _provider.ListModelsAsync(Profile(), new ProviderSecret { ApiKey = Key }, default);
        Assert.Equal([("a", null, null), ("b", 1048576, null)], list.Select(m => (m.Id, m.ContextSize, m.DeclaresTools)));
        Assert.All(_server.Requests, r => Assert.DoesNotContain(Key, r.Path));
        Assert.All(_server.Requests, r => Assert.Equal(Key, r.Headers["x-goog-api-key"]));
    }

    [Fact]
    public async Task CancelStopsStream()
    {
        _server.Reply = _ => new FakeReply(200, FakeGemini.Sse(FakeGemini.Chunk([FakeGemini.Text("Нач")])), "text/event-stream") { Hang = true };
        using var client = _provider.CreateClient(Profile(), ProviderSecret.None);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync("вопрос", cancellationToken: stop.Token))
                await stop.CancelAsync();
        }).WaitAsync(TimeSpan.FromSeconds(10));
    }
}

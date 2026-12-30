using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.GenAI;
using Google.GenAI.Types;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Providers;

/// <summary>
/// Gemini API от Google. Отдельный адаптер нужен из-за подписи: вместе с вызовом инструмента сервер присылает её
/// и без неё не принимает продолжение, а протокол OpenAI в SDK её теряет.
/// Подпись едет в <see cref="TextReasoningContent.ProtectedData"/> сразу за вызовом; в историю и журнал она не попадает.
/// Вызовам из истории и от других моделей SDK сам ставит служебное значение, которое для этого завёл Google.
/// </summary>
public sealed class GeminiProvider(TimeProvider? time = null) : IChatProvider
{
    public const string KindName = "gemini";

    private const string ApiVersion = "v1beta";
    private const string KeyHeader = "x-goog-api-key";
    private const string ModelPrefix = "models/";
    private const int MaxModelsBody = 16 * 1024 * 1024;
    private const int MaxModelPages = 10;

    /// <summary>Сколько сервер может молчать до ответа и между его частями.</summary>
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromMinutes(5);

    public string Kind => KindName;
    public string Version => "1";

    /// <summary>В списке Google модели называются «models/имя»; это то же самое, что «имя».</summary>
    public static string NormalizeModel(string model) =>
        model.Trim() is var name && name.StartsWith(ModelPrefix, StringComparison.OrdinalIgnoreCase) ? name[ModelPrefix.Length..] : name;

    public IChatClient CreateClient(ChatProviderProfile profile, ProviderSecret secret)
    {
        var model = NormalizeModel(profile.Model);
        if (model.Length == 0)
            throw new InvalidOperationException("Укажите модель.");
        var limits = new ProviderLimits();
        var http = CreateHttp(profile, secret, limits);
        // Всё задано явно: незаданное SDK взял бы из переменных окружения. Настоящий ключ ставит ProviderHttpHandler, SDK его не знает.
        var client = new Google.GenAI.Client(vertexAI: false, apiKey: "-",
            httpOptions: new HttpOptions
            {
                BaseUrl = ChatProviderProfile.NormalizeAddress(profile.Address), ApiVersion = ApiVersion,
                // Единственный повтор делает ProviderHttpHandler.
                RetryOptions = new HttpRetryOptions { Attempts = 1 }
            },
            clientOptions: new ClientOptions { HttpClientFactory = () => http });
        return new Client(client.AsIChatClient(model), http, limits);
    }

    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ChatProviderProfile profile, ProviderSecret secret, CancellationToken cancellationToken)
    {
        using var http = CreateHttp(profile, secret, new ProviderLimits());
        http.MaxResponseContentBufferSize = MaxModelsBody;
        http.Timeout = TimeSpan.FromSeconds(30);
        var address = $"{ChatProviderProfile.NormalizeAddress(profile.Address)}/{ApiVersion}/models?pageSize=1000";
        var models = new List<ProviderModel>();
        string? next = null;
        for (var page = 0; page < MaxModelPages; page++)
        {
            var body = await http.GetByteArrayAsync(next is null ? address : $"{address}&pageToken={Uri.EscapeDataString(next)}", cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("models", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new ProviderException(new ProviderError(ProviderErrorKind.BadResponse));
            models.AddRange(data.EnumerateArray().Select(Model).OfType<ProviderModel>());
            next = json.RootElement.TryGetProperty("nextPageToken", out var token) && token.ValueKind == JsonValueKind.String ? token.GetString() : null;
            if (string.IsNullOrEmpty(next))
                break;
        }

        return models.DistinctBy(m => m.Id).OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static ProviderModel? Model(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            return null;
        // Модели для картинок, векторов и прочего чату не подходят.
        if (!item.TryGetProperty("supportedGenerationMethods", out var methods) || methods.ValueKind != JsonValueKind.Array
            || !methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.ValueEquals("generateContent")))
            return null;
        int? size = item.TryGetProperty("inputTokenLimit", out var limit) && limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out var number) && number > 0
            ? number : null;
        return new ProviderModel(NormalizeModel(name.GetString()!), size, null);
    }

    public ProviderError Classify(Exception exception) => ProviderErrors.Classify(exception, ex => ex is ApiException api
        // Ошибка посреди потока: код ответа тогда 200, а настоящий — внутри.
        ? new ProviderError(api.StatusCode switch
        {
            401 or 403 => ProviderErrorKind.Access,
            404 => ProviderErrorKind.NotFound,
            408 => ProviderErrorKind.Timeout,
            429 => ProviderErrorKind.RateLimit,
            >= 500 => ProviderErrorKind.ServerFailure,
            >= 400 => ProviderErrorKind.Rejected,
            _ => ProviderErrorKind.BadResponse
        }, api.StatusCode > 0 ? api.StatusCode : null) : null);

    private HttpClient CreateHttp(ChatProviderProfile profile, ProviderSecret secret, ProviderLimits limits) =>
        new(new ProviderHttpHandler(profile, secret, limits, time ?? TimeProvider.System, KeyHeader)) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// Схема параметров без того, что Gemini понимает не всегда. Смысл не меняется: необязательный параметр вместо null просто не передают,
    /// а значение по умолчанию переходит в описание.
    /// </summary>
    internal static JsonNode Simplify(JsonNode schema)
    {
        var copy = schema.DeepClone();
        Visit(copy, optional: false);
        return copy;

        static void Visit(JsonNode? node, bool optional)
        {
            if (node is not JsonObject item)
                return;
            item.Remove("$schema");
            if (item["default"] is { } value)
                item["description"] = $"{(string?)item["description"]} По умолчанию: {value.ToJsonString()}.".TrimStart();
            item.Remove("default");
            if (optional && item["type"] is JsonArray types && types.Where(t => (string?)t != "null").ToList() is [{ } single])
            {
                item["type"] = single.DeepClone();
                if (item["enum"] is JsonArray values)
                    item["enum"] = new JsonArray(values.Where(v => v is not null).Select(v => v!.DeepClone()).ToArray());
            }

            Visit(item["items"], optional: false);
            var required = (item["required"] as JsonArray)?.Select(r => (string?)r).ToHashSet() ?? [];
            foreach (var (name, property) in item["properties"] as JsonObject ?? [])
                Visit(property, !required.Contains(name));
        }
    }

    private sealed class Client(IChatClient inner, HttpClient http, ProviderLimits limits) : DelegatingChatClient(inner)
    {
        public override object? GetService(System.Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ProviderLimits) ? limits : base.GetService(serviceType, serviceKey);

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            silence.CancelAfter(SilenceTimeout);
            try
            {
                var response = await base.GetResponseAsync(Prepare(messages), Prepare(options), silence.Token).ConfigureAwait(false);
                response.FinishReason = Check(response.RawRepresentation) ?? response.FinishReason;
                foreach (var message in response.Messages)
                    message.Contents = Fix(message.Contents);
                return response;
            }
            catch (ApiException ex)
            {
                throw WithoutText(ex);
            }
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var updates = base.GetStreamingResponseAsync(Prepare(messages), Prepare(options), silence.Token).GetAsyncEnumerator(silence.Token);
            while (true)
            {
                silence.CancelAfter(SilenceTimeout);
                try
                {
                    if (!await updates.MoveNextAsync().ConfigureAwait(false))
                        yield break;
                }
                catch (ApiException ex)
                {
                    throw WithoutText(ex);
                }

                // Пока ответ разбирают, время сервера не идёт.
                silence.CancelAfter(Timeout.InfiniteTimeSpan);
                var update = updates.Current;
                update.FinishReason = Check(update.RawRepresentation) ?? update.FinishReason;
                update.Contents = Fix(update.Contents);
                yield return update;
            }
        }

        // В тексте исключения SDK — ответ сервера целиком.
        private static ProviderException WithoutText(ApiException ex) => new(new GeminiProvider().Classify(ex));

        /// <summary>Ответы на вызовы одного обращения — одним сообщением: их число сервер сверяет с числом вызовов.</summary>
        private static List<ChatMessage> Prepare(IEnumerable<ChatMessage> messages)
        {
            var result = new List<ChatMessage>();
            foreach (var message in messages)
            {
                if (message.Role == ChatRole.Tool && result.Count > 0 && result[^1].Role == ChatRole.Tool)
                    result[^1] = new ChatMessage(ChatRole.Tool, [.. result[^1].Contents, .. message.Contents]);
                else
                    result.Add(message);
            }

            return result;
        }

        private static ChatOptions Prepare(ChatOptions? options)
        {
            var copy = options?.Clone() ?? new ChatOptions();
            copy.Tools = copy.Tools?.Select(t => t is AIFunctionDeclaration f
                ? AIFunctionFactory.CreateDeclaration(f.Name, f.Description, JsonSerializer.SerializeToElement(Simplify(JsonNode.Parse(f.JsonSchema.GetRawText())!))) : t).ToList();
            // Без скрытых повторных запросов: каждый платный запрос делает и считает приложение.
            copy.RawRepresentationFactory = _ => new GenerateContentConfig { AutomaticContinuation = false };
            return copy;
        }

        private static List<AIContent> Fix(IList<AIContent> contents)
        {
            var result = new List<AIContent>();
            for (var i = 0; i < contents.Count; i++)
            {
                // Пустая часть, которая несёт только подпись к тексту: возвращать её необязательно, а к соседнему вызову она не относится.
                if (contents[i].GetType() == typeof(AIContent))
                {
                    if (i + 1 < contents.Count && contents[i + 1] is TextReasoningContent { Text: "" })
                        i++;
                    continue;
                }

                // Без номера вызовы одного ответа не различить.
                result.Add(contents[i] is FunctionCallContent { CallId: null or "" } call
                    ? new FunctionCallContent("call_" + Guid.NewGuid().ToString("N"), call.Name, call.Arguments) { Exception = call.Exception } : contents[i]);
            }

            return result;
        }

        /// <summary>SDK не сообщает причину остановки, если текста в ответе нет.</summary>
        private static ChatFinishReason? Check(object? raw)
        {
            if (raw is not GenerateContentResponse response)
                return null;
            if (response.PromptFeedback?.BlockReason is not null)
                throw new ProviderException(new ProviderError(ProviderErrorKind.Blocked));
            var reason = response.Candidates?.FirstOrDefault()?.FinishReason?.ToString();
            switch (reason)
            {
                case null or "" or "STOP" or "FINISH_REASON_UNSPECIFIED":
                    return null;
                case "MAX_TOKENS":
                    return ChatFinishReason.Length;
                case "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL":
                    throw new ProviderException(new ProviderError(ProviderErrorKind.ToolFormat, Code: reason));
                case "SAFETY" or "RECITATION" or "LANGUAGE" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" or "MODEL_ARMOR":
                    throw new ProviderException(new ProviderError(ProviderErrorKind.Blocked, Code: reason));
                case "TOO_MANY_TOOL_CALLS" or "MISSING_THOUGHT_SIGNATURE" or "MALFORMED_RESPONSE" or "OTHER" or "CONTINUATION":
                    throw new ProviderException(new ProviderError(ProviderErrorKind.Incomplete, Code: reason));
                default:
                    throw new ProviderException(new ProviderError(ProviderErrorKind.Incomplete));
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                http.Dispose();
        }
    }
}

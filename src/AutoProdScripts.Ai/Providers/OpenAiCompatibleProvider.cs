#pragma warning disable OPENAI001, SCME0001 // Responses API в SDK помечен предварительным.
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace AutoProdScripts.Ai.Providers;

/// <summary>Любой сервер с API OpenAI: Chat Completions или Responses.</summary>
public sealed class OpenAiCompatibleProvider(TimeProvider? time = null) : IChatProvider
{
    public const string KindName = "openai-compatible";

    private const int MaxModelsBody = 16 * 1024 * 1024;

    /// <summary>Местная модель может долго загружаться и молчать.</summary>
    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromMinutes(5);

    public string Kind => KindName;
    public string Version => "1";

    public IChatClient CreateClient(ChatProviderProfile profile, ProviderSecret secret)
    {
        if (string.IsNullOrWhiteSpace(profile.Model))
            throw new InvalidOperationException("Укажите модель.");
        var limits = new ProviderLimits();
        var http = CreateHttp(profile, secret, limits);
        var endpoint = new Uri(ChatProviderProfile.NormalizeAddress(profile.Address));
        return profile.Api switch
        {
            ChatApi.ChatCompletions => new Client(new ChatClient(profile.Model, new NoAuthentication(),
                Configure(new OpenAIClientOptions { Endpoint = endpoint }, http)).AsIChatClient(), http, limits, null),
            // Без хранения у поставщика: вся история каждый раз идёт от приложения.
            ChatApi.Responses => new Client(new ResponsesClient(new NoAuthentication(),
                    Configure(new ResponsesClientOptions { Endpoint = endpoint }, http)).AsIChatClient(profile.Model), http, limits,
                _ => new CreateResponseOptions { StoredOutputEnabled = false, IncludedProperties = { IncludedResponseProperty.ReasoningEncryptedContent } }),
            _ => throw new InvalidOperationException("Неизвестный тип API.")
        };
    }

    // SDK теряет размер контекста и список поддерживаемых параметров, поэтому ответ читается напрямую.
    public async Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ChatProviderProfile profile, ProviderSecret secret, CancellationToken cancellationToken)
    {
        using var http = CreateHttp(profile, secret, new ProviderLimits());
        http.MaxResponseContentBufferSize = MaxModelsBody;
        http.Timeout = TimeSpan.FromSeconds(30);
        var body = await http.GetByteArrayAsync(ChatProviderProfile.NormalizeAddress(profile.Address) + "/models", cancellationToken).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body);
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new ProviderException(new ProviderError(ProviderErrorKind.BadResponse));
        return data.EnumerateArray().Select(Model).OfType<ProviderModel>().OrderBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static ProviderModel? Model(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
            return null;
        int? Number(string name) =>
            item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0 ? number : null;
        var parameters = item.TryGetProperty("supported_parameters", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToList()
            : null;
        return new ProviderModel(id.GetString()!, Number("context_length") ?? Number("context_window"), parameters);
    }

    public ProviderError Classify(Exception exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            switch (ex)
            {
                case ProviderException provider:
                    return provider.Error;
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }:
                    return new(ProviderErrorKind.Certificate);
                case HttpIOException or HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded }:
                    return new(ProviderErrorKind.Interrupted);
                case HttpRequestException:
                    return new(ProviderErrorKind.Unavailable);
                case IOException:
                    return new(ProviderErrorKind.Interrupted);
                case OperationCanceledException or TimeoutException:
                    return new(ProviderErrorKind.Timeout);
                case ClientResultException { Status: > 0 } result:
                    return new(ProviderErrorKind.Rejected, result.Status);
            }
        }

        return new(ProviderErrorKind.BadResponse);
    }

    private HttpClient CreateHttp(ChatProviderProfile profile, ProviderSecret secret, ProviderLimits limits) =>
        new(new ProviderHttpHandler(profile, secret, limits, time ?? TimeProvider.System)) { Timeout = Timeout.InfiniteTimeSpan };

    private static T Configure<T>(T options, HttpClient http) where T : ClientPipelineOptions
    {
        options.Transport = new HttpClientPipelineTransport(http);
        // Единственный повтор делает ProviderHttpHandler.
        options.RetryPolicy = new ClientRetryPolicy(0);
        options.NetworkTimeout = NetworkTimeout;
        options.ClientLoggingOptions = new ClientLoggingOptions { EnableLogging = false };
        return options;
    }

    /// <summary>Ключ ставит <see cref="ProviderHttpHandler"/>; без ключа заголовка Authorization нет совсем.</summary>
    private sealed class NoAuthentication : AuthenticationPolicy
    {
        public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
            ProcessNext(message, pipeline, currentIndex);

        public override ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex) =>
            ProcessNextAsync(message, pipeline, currentIndex);
    }

    private sealed class Client(IChatClient inner, HttpClient http, ProviderLimits limits, Func<IChatClient, object?>? raw) : DelegatingChatClient(inner)
    {
        public override object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceKey is null && serviceType == typeof(ProviderLimits) ? limits : base.GetService(serviceType, serviceKey);

        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetResponseAsync(messages, Prepare(options), cancellationToken);

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            base.GetStreamingResponseAsync(messages, Prepare(options), cancellationToken);

        private ChatOptions Prepare(ChatOptions? options)
        {
            var copy = options?.Clone() ?? new ChatOptions();
            copy.RawRepresentationFactory = raw;
            return copy;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                http.Dispose();
        }
    }
}

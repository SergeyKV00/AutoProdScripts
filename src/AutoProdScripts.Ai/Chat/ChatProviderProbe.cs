using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <summary>
/// Проверяет, что модель умеет на самом деле. Запускается только по явной команде, обращается к модели несколько раз
/// тем же циклом, что и диалог; инструменты выдуманные, базы данных не участвуют.
/// </summary>
public sealed class ChatProviderProbe(ChatProviderRegistry registry, ChatProviderStore providers, TimeProvider? time = null)
{
    private const string ChainTask =
        "Сделай по порядку: 1) вызови get_ticket с city = \"Тест\" и limit = 3; 2) передай полученный код в exchange_code; "
        + "3) новый код ещё раз передай в exchange_code. В конце напиши последний полученный код. Коды не придумывай.";

    private static readonly TimeSpan CancelTime = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Проверить модель и сохранить результат в подключении.</summary>
    /// <exception cref="ProviderException">Сервер недоступен или отказал: о возможностях модели это ничего не говорит, прежний результат остаётся.</exception>
    /// <exception cref="ChatRefusedException">Нет согласия на отправку или подключение удалено.</exception>
    public async Task<ModelCheck> RunAsync(Guid providerId, string model, IProgress<CapabilityCheck>? progress = null, CancellationToken cancellationToken = default)
    {
        var profile = providers.Find(providerId) ?? throw new ChatRefusedException("setup", "Подключение к модели удалено.");
        if (!profile.HasConsent)
            throw new ChatRefusedException("consent", "Подтвердите, что сообщения можно отправлять на адрес этого подключения.");
        profile.Model = model;
        var provider = registry.Get(profile.Kind);
        using var client = provider.CreateClient(profile, providers.LoadSecret(profile));
        var run = new Run(provider, client, cancellationToken);
        var items = new List<CapabilityCheck>();
        void Add(ChatCapability capability, string? failure)
        {
            var item = new CapabilityCheck(capability, failure is null ? CapabilityState.Verified : CapabilityState.Failed, _time.GetUtcNow(), failure);
            items.Add(item);
            progress?.Report(item);
        }

        var word = Code();
        var answer = await run.AskAsync($"Каждый ответ заканчивай словом {word}.", "Сколько будет два плюс два? Ответь одним предложением.", stream: false).ConfigureAwait(false);
        Add(ChatCapability.Answer, answer.Failure);
        Add(ChatCapability.SystemRules, answer.Failure ?? (answer.Text.Contains(word) ? null : "Модель не выполнила указание из правил."));

        var parts = await run.AskAsync("Отвечай кратко.", "Перечисли через запятую числа от 1 до 20.", stream: true).ConfigureAwait(false);
        Add(ChatCapability.Streaming, parts.Failure ?? (parts.Deltas > 1 ? null : "Ответ пришёл одним куском."));

        var chain = await run.ChainAsync("Используй инструменты.", null, stream: false).ConfigureAwait(false);
        Add(ChatCapability.ToolCall, chain.FirstCall);
        Add(ChatCapability.ToolChain, chain.Failure);
        Add(ChatCapability.ToolChainStreaming, (await run.ChainAsync("Используй инструменты.", null, stream: true).ConfigureAwait(false)).Failure);

        // Указание стоит в самом начале: сервер с маленьким контекстом молча отрезает именно его.
        word = Code();
        Add(ChatCapability.ToolChainLongContext, (await run.ChainAsync(
            $"Последний ответ заканчивай словом {word}. Используй инструменты.\nНиже — справка, в этом разговоре она не нужна.\n{Reference()}", word, stream: true)
            .ConfigureAwait(false)).Failure);

        Add(ChatCapability.Cancellation, await run.CancelAsync().ConfigureAwait(false));
        Add(ChatCapability.StructuredOutput, await run.StructuredAsync().ConfigureAwait(false));
        Add(ChatCapability.ParallelCalls, await run.ParallelAsync().ConfigureAwait(false));

        var check = new ModelCheck(model, profile.Fingerprint(model, provider.Version), items);
        providers.SaveCheck(providerId, check);
        return check;
    }

    /// <summary>Что известно о вызове инструментов: результат проверки, иначе слова сервера, иначе документация. Доступ к базе даёт только проверка.</summary>
    public static CapabilityState? ToolSupport(ChatProviderProfile profile, string model, string adapterVersion, ProviderModel? listed)
    {
        if (profile.CheckOf(model, adapterVersion) is { } check)
            return profile.AllowsDatabase(model, adapterVersion) ? CapabilityState.Verified : CapabilityState.Failed;
        if (listed?.DeclaresTools is { } declared)
            return declared ? CapabilityState.Declared : CapabilityState.Failed;
        return ProviderPreset.All.Any(p => p.Id == profile.Preset && p.DocumentedTools) ? CapabilityState.Documented : null;
    }

    /// <summary>Настоящие правила и описания инструментов — для проверки размера контекста.</summary>
    private static string Reference() => ChatRules.Database("Пример", "Пример") + "\n" + string.Join('\n',
        AiToolCatalog.Create(null!, null!, new AiCallContext(AiCallSource.Chat, Guid.Empty)).Select(f => $"{f.Name}: {f.Description} {f.JsonSchema.GetRawText()}"));

    private static string Code() => "Q" + RandomNumberGenerator.GetString("BCDFGHJKLMNPRSTVWXZ", 6);

    private sealed record Answer(string Text, int Deltas, string? Failure);

    private sealed record Chain(string? FirstCall, string? Failure);

    private sealed class Run(IChatProvider provider, IChatClient client, CancellationToken cancellationToken)
    {
        public async Task<Answer> AskAsync(string rules, string question, bool stream, Tools? tools = null, Action<ChatOptions>? configure = null)
        {
            var request = Request(rules, question) with { Stream = stream, Tools = tools, Log = tools, Configure = configure };
            var deltas = 0;
            await foreach (var item in ChatOrchestrator.RunAsync(request, cancellationToken).ConfigureAwait(false))
            {
                switch (item)
                {
                    case ChatTextDelta:
                        deltas++;
                        break;
                    case ChatFinished finished:
                        cancellationToken.ThrowIfCancellationRequested();
                        // Сеть, ключ и лимиты к возможностям модели не относятся.
                        if (finished.ErrorKind is { } kind and not (ProviderErrorKind.ToolFormat or ProviderErrorKind.ContextOverflow
                            or ProviderErrorKind.BadResponse or ProviderErrorKind.Rejected))
                            throw new ProviderException(new ProviderError(kind));
                        return new Answer(finished.Text, deltas, finished.Reason == ChatOutcome.Done ? null : finished.Error);
                }
            }

            throw new InvalidOperationException("Ответ не завершён.");
        }

        public async Task<Chain> ChainAsync(string rules, string? word, bool stream)
        {
            var tools = new Tools();
            var answer = await AskAsync(rules, ChainTask, stream, tools).ConfigureAwait(false);
            var first = tools.Calls.Count > 0
                ? tools.FirstCallIsValid ? null : "Модель вызвала не тот инструмент или передала неверные аргументы."
                : answer.Failure ?? (answer.Text.Contains("get_ticket") ? "Модель написала вызов обычным текстом." : "Модель не вызвала инструмент.");
            var failure = first ?? answer.Failure
                ?? (tools.Invented ? "Модель придумала код вместо полученного."
                    : tools.Codes.Count < 3 ? $"Модель остановилась после вызова {tools.Codes.Count} из 3."
                    : !answer.Text.Contains(tools.Codes[2]) ? "В ответе нет последнего кода."
                    : word is not null && !answer.Text.Contains(word) ? "Начало разговора потеряно: не хватает размера контекста." : null);
            return new Chain(first, failure);
        }

        public async Task<string?> CancelAsync()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var request = Request("Отвечай подробно.", "Напиши по порядку все числа от 1 до 1000 словами.");
            long? stopped = null;
            await foreach (var item in ChatOrchestrator.RunAsync(request, stop.Token).ConfigureAwait(false))
            {
                if (item is ChatTextDelta && stopped is null)
                {
                    stopped = System.Diagnostics.Stopwatch.GetTimestamp();
                    await stop.CancelAsync().ConfigureAwait(false);
                }

                if (item is ChatFinished finished)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return finished.Reason != ChatOutcome.Stopped ? "Ответ закончился раньше отмены."
                        : System.Diagnostics.Stopwatch.GetElapsedTime(stopped!.Value) > CancelTime ? "Ответ остановился слишком поздно." : null;
                }
            }

            return "Ответ не завершён.";
        }

        public async Task<string?> StructuredAsync()
        {
            using var schema = JsonDocument.Parse("""{"type":"object","properties":{"sum":{"type":"integer"}},"required":["sum"],"additionalProperties":false}""");
            var format = ChatResponseFormat.ForJsonSchema(schema.RootElement.Clone(), "result");
            var answer = await AskAsync("Отвечай только в формате JSON.", "Сколько будет два плюс два? Результат — в поле sum.", stream: false,
                configure: o => o.ResponseFormat = format).ConfigureAwait(false);
            if (answer.Failure is not null)
                return answer.Failure;
            try
            {
                return JsonNode.Parse(answer.Text)?["sum"] is JsonValue sum && sum.GetValueKind() == JsonValueKind.Number ? null : "Ответ не по схеме.";
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return "Ответ не по схеме.";
            }
        }

        public async Task<string?> ParallelAsync()
        {
            var tools = new Tools();
            var answer = await AskAsync("Используй инструменты.",
                "Вызови get_ticket одновременно для двух городов: city = \"Тест\" и city = \"Проба\", limit = 3. Затем напиши оба кода.", stream: true, tools).ConfigureAwait(false);
            return tools.MaxTogether > 1 ? null : answer.Failure ?? "Модель вызывает инструменты по одному.";
        }

        private ChatTurnRequest Request(string rules, string question) =>
            new(provider, client, new PlaceholderMap(), rules, [new ChatMessage(ChatRole.User, question)], int.MaxValue);
    }

    /// <summary>Два выдуманных инструмента: каждый следующий код можно узнать только из предыдущего ответа.</summary>
    private sealed class Tools : IChatTools, IChatTurnLog
    {
        public Tools() => Functions =
        [
            AIFunctionFactory.Create(([Description("Город.")] string city, [Description("Число от 1 до 5.")] int limit) => string.Empty,
                "get_ticket", "Возвращает первый код для города."),
            AIFunctionFactory.Create(([Description("Код из предыдущего ответа.")] string code) => string.Empty,
                "exchange_code", "Меняет полученный код на следующий.")
        ];

        public IReadOnlyList<AIFunction> Functions { get; }
        public List<string> Codes { get; } = [];
        public List<string> Calls { get; } = [];
        public bool FirstCallIsValid { get; private set; }
        public bool Invented { get; private set; }
        public int MaxTogether { get; private set; }

        public Task<JsonNode?> InvokeAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var values = arguments.ToDictionary(a => a.Key, a => ChatJson.ToNode(a.Value));
            Calls.Add(function.Name);
            string? error = null;
            if (function.Name == "get_ticket")
            {
                var valid = values.GetValueOrDefault("city") is JsonValue city && city.GetValueKind() == JsonValueKind.String
                    && values.GetValueOrDefault("limit") is JsonValue limit && limit.GetValueKind() == JsonValueKind.Number;
                if (Calls.Count == 1)
                    FirstCallIsValid = valid;
                error = valid ? null : "Неверные аргументы.";
            }
            else if (Codes.Count == 0 || values.GetValueOrDefault("code")?.ToString() != Codes[^1])
            {
                Invented = true;
                error = "Неизвестный код.";
            }

            if (error is null)
                Codes.Add(Code());
            return Task.FromResult<JsonNode?>(error is null ? new JsonObject { ["code"] = Codes[^1] } : new JsonObject { ["error"] = error });
        }

        public void Message(string text, ChatMessageState state, IReadOnlyList<ChatToolRequest> calls, UsageDetails? usage) =>
            MaxTogether = Math.Max(MaxTogether, calls.Count);

        public void Result(int position, JsonNode? result)
        {
        }
    }
}

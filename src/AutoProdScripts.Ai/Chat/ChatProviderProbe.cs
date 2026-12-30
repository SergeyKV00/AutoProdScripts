using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <param name="Stopped">Проверку прервал лимит сервиса: какой и когда продолжить. null — пройдена до конца.</param>
public sealed record ProbeResult(ModelCheck Check, string? Stopped);

public enum ProbeScope
{
    /// <summary>Только то, что открывает базу: <see cref="ChatProviderProfile.DatabaseCheck"/>.</summary>
    Database,
    Full
}

/// <param name="Requests">Столько запросов сделает модель, которая всё выполняет с первого раза.</param>
/// <param name="Tokens">Примерно, без ответов модели.</param>
/// <param name="Resumed">Продолжится прерванная проверка.</param>
public sealed record ProbeEstimate(int Requests, int Tokens, bool Resumed);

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

    /// <summary>Правила, вопрос и описания двух инструментов в коротком запросе.</summary>
    private const int ShortTokens = 200;

    /// <summary>Одна проверка: какие возможности она выясняет, сколько запросов и токенов занимает.</summary>
    private sealed record Step(ChatCapability[] Items, int Requests, Func<int> Tokens, Func<Run, Task<string?[]>> Check);

    // Первой — та, что открывает базу: до остальных лимита может не хватить.
    private static readonly Step[] Steps =
    [
        new([ChatCapability.ToolChainLongContext], 4, () => ShortTokens + LongTokens, async r =>
        {
            // Указание стоит в самом начале: сервер с маленьким контекстом молча отрезает именно его.
            var word = Code();
            return [(await r.ChainAsync(
                $"Последний ответ заканчивай словом {word}. Используй инструменты.\nНиже — справка, в этом разговоре она не нужна.\n{Reference()}", word, stream: true)
                .ConfigureAwait(false)).Failure];
        }),
        new([ChatCapability.Answer, ChatCapability.SystemRules], 1, () => ShortTokens, r => r.AnswerAsync()),
        new([ChatCapability.ToolCall, ChatCapability.ToolChain], 4, () => ShortTokens, async r =>
        {
            var chain = await r.ChainAsync("Используй инструменты.", null, stream: false).ConfigureAwait(false);
            return [chain.FirstCall, chain.Failure];
        }),
        new([ChatCapability.ToolChainStreaming], 4, () => ShortTokens, async r =>
            [(await r.ChainAsync("Используй инструменты.", null, stream: true).ConfigureAwait(false)).Failure]),
        new([ChatCapability.Streaming, ChatCapability.Cancellation], 1, () => ShortTokens, r => r.StreamAsync()),
        new([ChatCapability.StructuredOutput], 1, () => ShortTokens, async r => [await r.StructuredAsync().ConfigureAwait(false)]),
        new([ChatCapability.ParallelCalls], 2, () => ShortTokens, async r => [await r.ParallelAsync().ConfigureAwait(false)])
    ];

    /// <summary>Настоящие правила и описания инструментов: столько токенов занимает каждый запрос с доступом к базе ещё до вопроса.</summary>
    internal static int LongTokens => Long.Value;

    private static readonly Lazy<int> Long = new(() => ChatContextBuilder.Tokens([], Reference(), []));

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Во что обойдётся проверка, если запустить её сейчас. Ничего не отправляет.</summary>
    public ProbeEstimate Estimate(ChatProviderProfile profile, string model, ProbeScope scope = ProbeScope.Database)
    {
        var steps = StepsOf(scope);
        var done = Unfinished(profile.CheckOf(model, registry.Get(profile.Kind).Version), steps);
        var left = steps.Where(s => !IsDone(s, done)).ToList();
        return new ProbeEstimate(left.Sum(s => s.Requests), left.Sum(s => s.Requests * s.Tokens()), done.Count > 0);
    }

    /// <summary>Проверить модель и сохранить результат в подключении. Уже выясненное с теми же настройками не повторяется, пока проверка не закончена.</summary>
    /// <param name="waiting">Ожидание лимита сервиса.</param>
    /// <exception cref="ProviderException">Сервер недоступен или отказал: о возможностях модели это ничего не говорит, пройденное сохраняется.</exception>
    /// <exception cref="ChatRefusedException">Нет согласия на отправку или подключение удалено.</exception>
    public async Task<ProbeResult> RunAsync(Guid providerId, string model, ProbeScope scope = ProbeScope.Database, IProgress<CapabilityCheck>? progress = null, IProgress<ChatWaiting>? waiting = null,
        CancellationToken cancellationToken = default)
    {
        var profile = providers.Find(providerId) ?? throw new ChatRefusedException("setup", "Подключение к модели удалено.");
        if (!profile.HasConsent)
            throw new ChatRefusedException("consent", "Подтвердите, что сообщения можно отправлять на адрес этого подключения.");
        profile.Model = model;
        var provider = registry.Get(profile.Kind);
        using var client = provider.CreateClient(profile, providers.LoadSecret(profile));
        var run = new Run(provider, client, _time, waiting, cancellationToken);
        var previous = profile.CheckOf(model, provider.Version);
        var steps = StepsOf(scope);
        var items = Unfinished(previous, steps);
        foreach (var item in items.Values)
            progress?.Report(item);

        // Чего не успели, берётся из прежней проверки, иначе остаётся непроверенным. О чём не спрашивали, того в результате нет.
        ModelCheck Save(string? reason)
        {
            var check = new ModelCheck(model, profile.Fingerprint(model, provider.Version), Enum.GetValues<ChatCapability>().Select(c =>
            {
                var old = previous?.Items.FirstOrDefault(i => i.Capability == c);
                var asked = steps.Any(s => s.Items.Contains(c));
                return items.GetValueOrDefault(c) ?? (asked && (old is null || old.State == CapabilityState.NotChecked)
                    ? new CapabilityCheck(c, CapabilityState.NotChecked, _time.GetUtcNow(), reason) : old);
            }).OfType<CapabilityCheck>().ToList());
            if (items.Count > 0)
                providers.SaveCheck(providerId, check);
            return check;
        }

        try
        {
            foreach (var step in steps.Where(s => !IsDone(s, items)).ToList())
            {
                var failures = await step.Check(run).ConfigureAwait(false);
                foreach (var (capability, failure) in step.Items.Zip(failures))
                {
                    var item = new CapabilityCheck(capability, failure is null ? CapabilityState.Verified : CapabilityState.Failed, _time.GetUtcNow(), failure);
                    items[capability] = item;
                    progress?.Report(item);
                }
            }
        }
        catch (ProviderException ex) when (ex.Error.Kind == ProviderErrorKind.RateLimit)
        {
            var reason = ex.Error.Message + (ex.Error.RetryAfterSeconds is { } wait
                ? $" Это будет {TimeZoneInfo.ConvertTime(_time.GetUtcNow().AddSeconds(wait), _time.LocalTimeZone):dd.MM в HH:mm}." : string.Empty);
            return new ProbeResult(Save(reason), reason);
        }
        catch (Exception ex) when (ex is ProviderException or OperationCanceledException)
        {
            Save(ex is ProviderException ? ex.Message : "Проверка остановлена.");
            throw;
        }

        return new ProbeResult(Save(null), null);
    }

    private static bool IsDone(Step step, Dictionary<ChatCapability, CapabilityCheck> done) => step.Items.All(done.ContainsKey);

    private static Step[] StepsOf(ProbeScope scope) =>
        scope == ProbeScope.Full ? Steps : Steps.Where(s => s.Items.Contains(ChatProviderProfile.DatabaseCheck)).ToArray();

    /// <summary>Что из этих проверок уже выяснено. Если всё, проверка повторяется целиком.</summary>
    private static Dictionary<ChatCapability, CapabilityCheck> Unfinished(ModelCheck? check, Step[] steps)
    {
        var done = (check?.Items ?? []).Where(i => i.State != CapabilityState.NotChecked && steps.Any(s => s.Items.Contains(i.Capability)))
            .ToDictionary(i => i.Capability);
        return steps.All(s => IsDone(s, done)) ? [] : done;
    }

    /// <summary>Что известно о вызове инструментов: результат проверки, иначе слова сервера, иначе документация. Доступ к базе даёт только проверка.</summary>
    public static CapabilityState? ToolSupport(ChatProviderProfile profile, string model, string adapterVersion, ProviderModel? listed)
    {
        // Прерванная проверка могла до главного не дойти: тогда она ничего не решила.
        if (profile.CheckOf(model, adapterVersion)?.Items.Any(i => i.Capability == ChatProviderProfile.DatabaseCheck && i.State != CapabilityState.NotChecked) == true)
            return profile.AllowsDatabase(model, adapterVersion) ? CapabilityState.Verified : CapabilityState.Failed;
        if (listed?.DeclaresTools is { } declared)
            return declared ? CapabilityState.Declared : CapabilityState.Failed;
        return ProviderPreset.All.Any(p => p.Id == profile.Preset && p.DocumentedTools) ? CapabilityState.Documented : null;
    }

    // Без отступов в схемах: сервер их модели не передаёт, а токены они занимали бы.
    /// <summary>Для проверки размера контекста: в этих запросах настоящих инструментов нет, только их описания.</summary>
    internal static string Reference() => ChatRules.Database("Пример", "Пример") + "\n" + string.Join('\n',
        DatabaseChatTools.Catalog(null!, null!, new AiCallContext(AiCallSource.Chat, Guid.Empty)).Select(f => $"{f.Name}: {f.Description} {ChatJson.ToText(ChatJson.ToNode(f.JsonSchema))}"));

    private static string Code() => "Q" + RandomNumberGenerator.GetString("BCDFGHJKLMNPRSTVWXZ", 6);

    private sealed record Answer(string Text, string? Failure, ProviderErrorKind? Kind);

    private sealed record Chain(string? FirstCall, string? Failure);

    private sealed class Run(IChatProvider provider, IChatClient client, TimeProvider time, IProgress<ChatWaiting>? waiting, CancellationToken cancellationToken)
    {
        public async Task<string?[]> AnswerAsync()
        {
            var word = Code();
            var answer = await AskAsync($"Каждый ответ заканчивай словом {word}.", "Сколько будет два плюс два? Ответь одним предложением.", stream: false).ConfigureAwait(false);
            return [answer.Failure, answer.Failure ?? (answer.Text.Contains(word) ? null : "Модель не выполнила указание из правил.")];
        }

        public async Task<Answer> AskAsync(string rules, string question, bool stream, Tools? tools = null, Action<ChatOptions>? configure = null)
        {
            var request = Request(rules, question) with { Stream = stream, Tools = tools, Log = tools, Configure = configure };
            await foreach (var item in ChatOrchestrator.RunAsync(request, cancellationToken).ConfigureAwait(false))
            {
                switch (item)
                {
                    case ChatWaiting wait:
                        waiting?.Report(wait);
                        break;
                    case ChatFinished finished:
                        ThrowIfServer(finished);
                        return new Answer(finished.Text, finished.Reason == ChatOutcome.Done ? null : finished.Error, finished.ErrorKind);
                }
            }

            throw new InvalidOperationException("Ответ не завершён.");
        }

        /// <summary>Сеть, ключ и лимиты к возможностям модели не относятся.</summary>
        private void ThrowIfServer(ChatFinished finished)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (finished.Details is { Kind: not (ProviderErrorKind.ToolFormat or ProviderErrorKind.ContextOverflow
                or ProviderErrorKind.BadResponse or ProviderErrorKind.Rejected or ProviderErrorKind.TooLarge
                or ProviderErrorKind.MissingSignature or ProviderErrorKind.UnsupportedParameter) } error)
                throw new ProviderException(error);
        }

        public async Task<Chain> ChainAsync(string rules, string? word, bool stream)
        {
            var tools = new Tools();
            var answer = await AskAsync(rules, ChainTask, stream, tools).ConfigureAwait(false);
            // Те же правила идут с каждым вопросом о базе: чат с ней упрётся в тот же отказ.
            if (answer.Kind == ProviderErrorKind.TooLarge)
            {
                var tooLarge = "На этом тарифе режим с доступом к базе работать не будет. " + answer.Failure;
                return new Chain(tooLarge, tooLarge);
            }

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

        /// <summary>Одним запросом: ответ идёт по частям и останавливается по отмене.</summary>
        public async Task<string?[]> StreamAsync()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var request = Request("Отвечай подробно.", "Напиши по порядку все числа от 1 до 1000 словами.");
            var parts = 0;
            long? stopped = null;
            await foreach (var item in ChatOrchestrator.RunAsync(request, stop.Token).ConfigureAwait(false))
            {
                if (item is ChatWaiting wait)
                    waiting?.Report(wait);
                if (item is ChatTextDelta && ++parts == 2)
                {
                    stopped = System.Diagnostics.Stopwatch.GetTimestamp();
                    await stop.CancelAsync().ConfigureAwait(false);
                }

                if (item is ChatFinished finished)
                {
                    ThrowIfServer(finished);
                    var failure = finished.Reason is ChatOutcome.Done or ChatOutcome.Stopped ? null : finished.Error;
                    return
                    [
                        parts > 1 ? null : failure ?? "Ответ пришёл одним куском.",
                        finished.Reason != ChatOutcome.Stopped || stopped is not { } at ? failure ?? "Ответ закончился раньше отмены."
                            : System.Diagnostics.Stopwatch.GetElapsedTime(at) > CancelTime ? "Ответ остановился слишком поздно." : null
                    ];
                }
            }

            throw new InvalidOperationException("Ответ не завершён.");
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
            new(provider, client, new PlaceholderMap(), rules, [new ChatMessage(ChatRole.User, question)], int.MaxValue) { Time = time };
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

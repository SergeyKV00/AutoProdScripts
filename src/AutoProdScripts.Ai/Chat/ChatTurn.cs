using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Chat;

/// <summary>Куда записывается ход ответа. Проверка возможностей ничего не пишет.</summary>
internal interface IChatTurnLog
{
    void Message(string text, ChatMessageState state, IReadOnlyList<ChatToolRequest> calls, UsageDetails? usage);
    void Result(int position, JsonNode? result);
}

/// <param name="Client">Клиент поставщика; закрывает его вызвавший.</param>
internal sealed record ChatTurnRequest(
    IChatProvider Provider, IChatClient Client, PlaceholderMap Map, string Rules, IReadOnlyList<ChatMessage> Messages, int Budget)
{
    public IChatTools? Tools { get; init; }
    public IChatTurnLog? Log { get; init; }
    public bool Stream { get; init; } = true;
    public Action<ChatOptions>? Configure { get; init; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>Один ответ модели со всеми вызовами инструментов.</summary>
internal static class ChatTurn
{
    /// <summary>Обращений с инструментами. Библиотека делает ещё одно, последнее, без них.</summary>
    public const int MaxToolRequests = 14;

    public const string LimitText = "Модель сделала все разрешённые обращения и не закончила ответ. Уточните вопрос или попросите продолжить.";

    /// <summary>Исключений нет: ошибка и отмена приходят в <see cref="ChatFinished"/>.</summary>
    public static async IAsyncEnumerable<ChatEvent> RunAsync(ChatTurnRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var waits = Channel.CreateUnbounded<ChatWaiting>();
        var recorder = new Recorder(request, new LimitWaiter(request.Client.GetService<ProviderLimits>(), request.Time, w => waits.Writer.TryWrite(w)));
        using var loop = new FunctionInvokingChatClient(recorder)
        {
            MaximumIterationsPerRequest = MaxToolRequests,
            AllowConcurrentInvocation = false,
            IncludeDetailedErrors = false,
            FunctionInvoker = recorder.InvokeAsync
        };
        var options = new ChatOptions { Instructions = request.Rules, Tools = request.Tools?.Functions.ToList<AITool>() };
        request.Configure?.Invoke(options);

        ChatFinished? finished = null;
        using var abandoned = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var updates = (request.Stream ? loop.GetStreamingResponseAsync(request.Messages, options, abandoned.Token) : Whole(loop, request, options, abandoned.Token))
            .GetAsyncEnumerator(abandoned.Token);
        Task<bool>? next = null;
        Task<bool>? signal = null;
        try
        {
            while (finished is null)
            {
                ChatResponseUpdate? update = null;
                next = updates.MoveNextAsync().AsTask();
                // Отсчёт ожидания идёт, пока модель молчит: между частями ответа его не показать.
                while (!next.IsCompleted)
                {
                    signal ??= waits.Reader.WaitToReadAsync(CancellationToken.None).AsTask();
                    if (await Task.WhenAny(next, signal).ConfigureAwait(false) == signal)
                        signal = null;
                    while (waits.Reader.TryRead(out var wait))
                        yield return wait;
                }

                while (waits.Reader.TryRead(out var wait))
                    yield return wait;
                try
                {
                    if (await next.ConfigureAwait(false))
                        update = updates.Current;
                    else
                        finished = recorder.Finish();
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    finished = recorder.Interrupt(ChatMessageState.Stopped, null, null);
                }
                catch (UncheckedMessageException ex)
                {
                    finished = recorder.Interrupt(ChatMessageState.Error, ex.Message, null);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    var error = request.Provider.Classify(ex);
                    finished = recorder.Interrupt(ChatMessageState.Error, error.Message, error);
                }

                foreach (var item in update is null ? [] : Events(update, recorder))
                    yield return item;
            }
        }
        finally
        {
            // Перебор бросили во время ожидания: закрыть его можно только после остановки.
            if (next is { IsCompleted: false })
            {
                await abandoned.CancelAsync().ConfigureAwait(false);
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            await updates.DisposeAsync().ConfigureAwait(false);
        }

        yield return finished;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Whole(IChatClient client, ChatTurnRequest request, ChatOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var update in (await client.GetResponseAsync(request.Messages, options, cancellationToken).ConfigureAwait(false)).ToChatResponseUpdates())
            yield return update;
    }

    private static IEnumerable<ChatEvent> Events(ChatResponseUpdate update, Recorder recorder)
    {
        foreach (var content in update.Contents)
        {
            switch (content)
            {
                case TextContent { Text.Length: > 0 } text:
                    yield return new ChatTextDelta(text.Text);
                    break;
                case FunctionCallContent call:
                    yield return recorder.Started(call);
                    break;
                case FunctionResultContent result:
                    yield return recorder.Finished(result);
                    break;
            }
        }
    }

    /// <summary>Стоит между циклом инструментов и выходом в сеть: видит каждое обращение к модели отдельно.</summary>
    private sealed class Recorder(ChatTurnRequest request, LimitWaiter waiter) : DelegatingChatClient(new CheckedChatClient(new Borrowed(request.Client), request.Map))
    {
        private readonly Dictionary<string, (string Tool, string? Status, string Result)> _tools = [];
        private readonly StringBuilder _partial = new();
        private string _last = string.Empty;
        private bool _lastHadCalls;

        public int Requests { get; private set; }

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Start();
            var sent = ChatContextBuilder.Strip(messages.ToList(), request.Budget);
            await waiter.BeforeAsync(Tokens(sent, options), cancellationToken).ConfigureAwait(false);
            for (var attempt = 0; ; attempt++)
            {
                TimeSpan pause;
                try
                {
                    var response = await base.GetResponseAsync(sent, options, cancellationToken).ConfigureAwait(false);
                    Complete(response);
                    return response;
                }
                catch (Exception ex) when (LimitWaiter.PauseAfter(request.Provider.Classify(ex), attempt) is { } wait)
                {
                    pause = wait;
                }

                await waiter.WaitAsync(pause, cancellationToken).ConfigureAwait(false);
            }
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Start();
            var sent = ChatContextBuilder.Strip(messages.ToList(), request.Budget);
            await waiter.BeforeAsync(Tokens(sent, options), cancellationToken).ConfigureAwait(false);
            var updates = new List<ChatResponseUpdate>();
            for (var attempt = 0; ; attempt++)
            {
                TimeSpan pause;
                await using (var parts = base.GetStreamingResponseAsync(sent, options, cancellationToken).GetAsyncEnumerator(cancellationToken))
                {
                    bool any;
                    try
                    {
                        any = await parts.MoveNextAsync().ConfigureAwait(false);
                        pause = TimeSpan.Zero;
                    }
                    // Повторить можно только здесь: дальше ответ уже начал поступать.
                    catch (Exception ex) when (LimitWaiter.PauseAfter(request.Provider.Classify(ex), attempt) is { } wait)
                    {
                        any = false;
                        pause = wait;
                    }

                    if (pause == TimeSpan.Zero)
                    {
                        for (; any; any = await parts.MoveNextAsync().ConfigureAwait(false))
                        {
                            updates.Add(parts.Current);
                            _partial.Append(parts.Current.Text);
                            yield return parts.Current;
                        }

                        Complete(updates.ToChatResponse());
                        yield break;
                    }
                }

                await waiter.WaitAsync(pause, cancellationToken).ConfigureAwait(false);
            }
        }

        private static int Tokens(List<ChatMessage> messages, ChatOptions? options) =>
            ChatContextBuilder.Tokens(messages, options?.Instructions, options?.Tools?.OfType<AIFunctionDeclaration>() ?? []);

        private void Start()
        {
            Requests++;
            _partial.Clear();
        }

        private void Complete(ChatResponse response)
        {
            var contents = response.Messages.SelectMany(m => m.Contents).ToList();
            var calls = contents.OfType<FunctionCallContent>().ToList();
            _partial.Clear().Append(response.Text);
            if (contents.OfType<ErrorContent>().Any())
                throw new ProviderException(new ProviderError(ProviderErrorKind.ServerFailure));
            // Испорченный JSON в аргументах: угадывать, что имела в виду модель, нельзя.
            if (calls.Any(c => c.Exception is not null || string.IsNullOrEmpty(c.Name)))
                throw new ProviderException(new ProviderError(ProviderErrorKind.ToolFormat));
            if (response.FinishReason == ChatFinishReason.Length && calls.Count > 0)
                throw new ProviderException(new ProviderError(ProviderErrorKind.ContextOverflow));

            (_last, _lastHadCalls) = (response.Text, calls.Count > 0);
            if (_last.Length > 0 || calls.Count > 0)
            {
                request.Log?.Message(_last, ChatMessageState.Ready,
                    calls.Select(c => new ChatToolRequest(c.CallId, c.Name, ChatJson.ToNode(c.Arguments))).ToList(), response.Usage);
            }

            _partial.Clear();
        }

        public async ValueTask<object?> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
        {
            var result = MessagePrivacyFilter.CleanJson(
                await request.Tools!.InvokeAsync(context.Function, context.Arguments, cancellationToken).ConfigureAwait(false), request.Map);
            cancellationToken.ThrowIfCancellationRequested();
            request.Log?.Result(context.FunctionCallIndex, result);
            var text = ChatJson.ToText(result);
            _tools[context.CallContent.CallId] = (context.Function.Name,
                result is JsonObject item && item["status"] is JsonValue status ? status.ToString() : null, text);
            return text;
        }

        public ChatToolStarted Started(FunctionCallContent call) =>
            new(Clean(call.Name), ChatJson.ToText(MessagePrivacyFilter.CleanJson(ChatJson.ToNode(call.Arguments), request.Map)));

        public ChatToolFinished Finished(FunctionResultContent result) =>
            _tools.TryGetValue(result.CallId, out var tool) ? new ChatToolFinished(tool.Tool, tool.Status, tool.Result) : new ChatToolFinished("?", nameof(AiCallStatus.Denied));

        public ChatFinished Finish()
        {
            if (_last.Length > 0 && !_lastHadCalls)
                return new ChatFinished(ChatOutcome.Done, Clean(_last), null, null, Requests);
            if (Requests <= MaxToolRequests)
            {
                var error = new ProviderError(ProviderErrorKind.BadResponse);
                return Interrupt(ChatMessageState.Error, error.Message, error);
            }

            request.Log?.Message(LimitText, ChatMessageState.Stopped, [], null);
            return new ChatFinished(ChatOutcome.Limit, LimitText, LimitText, null, Requests);
        }

        /// <summary>То, что успело прийти, остаётся в истории.</summary>
        public ChatFinished Interrupt(ChatMessageState state, string? error, ProviderError? details)
        {
            var text = _partial.ToString();
            if (text.Length > 0)
                request.Log?.Message(text, state, [], null);
            return new ChatFinished(state == ChatMessageState.Stopped ? ChatOutcome.Stopped : ChatOutcome.Error, Clean(text), error, details?.Kind, Requests) { Details = details };
        }

        private string Clean(string text) => MessagePrivacyFilter.Clean(text, request.Map);
    }

    /// <summary>Клиент поставщика живёт дольше одного ответа.</summary>
    private sealed class Borrowed(IChatClient inner) : DelegatingChatClient(inner)
    {
        protected override void Dispose(bool disposing)
        {
        }
    }
}

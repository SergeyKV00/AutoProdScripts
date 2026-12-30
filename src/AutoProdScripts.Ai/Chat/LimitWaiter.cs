using AutoProdScripts.Ai.Providers;

namespace AutoProdScripts.Ai.Chat;

/// <summary>
/// Пережидает лимиты сервиса: заранее, если по остатку видно, что запрос не пройдёт, и после отказа.
/// Повторяется только запрос к модели и только до начала ответа. Самих лимитов в коде нет: их сообщает сервер.
/// </summary>
internal sealed class LimitWaiter(ProviderLimits? limits, TimeProvider time, Action<ChatWaiting> report)
{
    /// <summary>Дольше ждать за пользователя не стоит: это уже дневной лимит.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);

    /// <summary>Паузы, если сервер не сказал, сколько ждать. Их же число — предел повторов одного запроса.</summary>
    private static readonly int[] Pauses = [5, 10, 20, 40, 60];

    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    /// <returns>null — повторять бесполезно или слишком долго.</returns>
    public static TimeSpan? PauseAfter(ProviderError error, int attempt)
    {
        if (error.Kind != ProviderErrorKind.RateLimit || error.Limit is { NoQuota: true }
            // Дневной лимит без срока: частые повторы его не вернут.
            || error is { Limit.Period: LimitPeriod.Day, RetryAfterSeconds: null } || attempt >= Pauses.Length)
            return null;
        var pause = TimeSpan.FromSeconds(error.RetryAfterSeconds ?? Pauses[attempt]);
        return pause <= MaxWait ? pause : null;
    }

    /// <param name="tokens">Примерный размер запроса.</param>
    public Task BeforeAsync(int tokens, CancellationToken cancellationToken)
    {
        if (limits?.State is not { } state)
            return Task.CompletedTask;
        var passed = time.GetUtcNow() - state.At;
        var requests = state.Requests == 0 ? state.RequestsReset : null;
        // Больше полного лимита не накопится: слишком большой запрос рассудит сервер.
        var memory = state.Tokens < Math.Min(tokens, state.AllowedTokens ?? tokens) ? state.TokensReset : null;
        // Долгий срок означает полное восстановление, а место для одного запроса появится раньше: точный срок сервер назовёт в отказе.
        var pause = new[] { requests, memory }.Select(r => (r ?? TimeSpan.Zero) - passed).Where(r => r <= MaxWait).DefaultIfEmpty().Max();
        return pause > TimeSpan.Zero ? WaitAsync(pause, cancellationToken) : Task.CompletedTask;
    }

    public async Task WaitAsync(TimeSpan pause, CancellationToken cancellationToken)
    {
        var until = time.GetUtcNow() + pause;
        while (until - time.GetUtcNow() is var left && left > TimeSpan.Zero)
        {
            report(new ChatWaiting((int)Math.Ceiling(left.TotalSeconds)));
            // Таймер считает целые миллисекунды: меньшая пауза не сдвинула бы время.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(left.TotalMilliseconds), 1, Tick.TotalMilliseconds)), time, cancellationToken).ConfigureAwait(false);
        }

        report(new ChatWaiting(0));
    }
}

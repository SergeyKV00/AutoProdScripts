using System.Globalization;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace AutoProdScripts.Ai.Providers;

public enum LimitPeriod
{
    Minute,
    Day
}

public enum LimitUnit
{
    Requests,
    Tokens
}

/// <summary>Что сервер сообщил об исчерпанном лимите: только признаки и числа, без его текста.</summary>
/// <param name="Allowed">Лимит по словам сервера.</param>
/// <param name="Requested">Сколько нужно этому запросу.</param>
/// <param name="NoQuota">Закончилась оплаченная квота: сама она не восстановится.</param>
public sealed record ProviderLimit(LimitPeriod? Period = null, LimitUnit? Unit = null, int? Allowed = null, int? Requested = null, bool NoQuota = false)
{
    /// <summary>«дневной лимит запросов».</summary>
    public string Name => (Period switch
    {
        LimitPeriod.Minute => "минутный лимит",
        LimitPeriod.Day => "дневной лимит",
        _ => "лимит"
    }) + (Unit switch
    {
        LimitUnit.Requests => " запросов",
        LimitUnit.Tokens => " токенов",
        _ => " обращений"
    });
}

/// <param name="At">Когда получены эти числа.</param>
/// <param name="AllowedTokens">Весь лимит токенов; null — сервер не сообщил.</param>
public sealed record LimitState(
    DateTimeOffset At, int? Requests, TimeSpan? RequestsReset, int? Tokens, TimeSpan? TokensReset, int? AllowedTokens);

/// <summary>
/// Остаток лимитов по последнему ответу сервера (заголовки x-ratelimit-*). За какой срок считается лимит, заголовки не говорят,
/// и у разных сервисов это разное. Клиент модели отдаёт его через GetService.
/// </summary>
public sealed partial class ProviderLimits
{
    private volatile LimitState? _state;

    public LimitState? State => _state;

    // Запись времени как в Go: 2m59.56s, 7.66s, 120ms; число без единицы — секунды.
    [GeneratedRegex(@"^(?:(?<s>\d{1,12}(?:\.\d{1,12})?)|(?:(?<d>\d{1,4})d)?(?:(?<h>\d{1,5})h)?(?:(?<m>\d{1,6})m(?!s))?(?:(?<s>\d{1,8}(?:\.\d{1,12})?)s)?(?:(?<ms>\d{1,8}(?:\.\d{1,12})?)ms)?)$")]
    private static partial Regex Duration();

    internal void Update(HttpResponseHeaders headers, DateTimeOffset now)
    {
        string? Value(string name) => headers.TryGetValues("x-ratelimit-" + name, out var values) ? values.FirstOrDefault() : null;
        int? Number(string name) => int.TryParse(Value(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
        var state = new LimitState(now, Number("remaining-requests"), ParseDuration(Value("reset-requests")),
            Number("remaining-tokens"), ParseDuration(Value("reset-tokens")), Number("limit-tokens"));
        _state = state.Requests is null && state.Tokens is null ? null : state;
    }

    internal static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || Duration().Match(text.Trim()) is not { Success: true } match)
            return null;
        double Part(string name) => match.Groups[name] is { Success: true } group ? double.Parse(group.Value, CultureInfo.InvariantCulture) : 0;
        var time = TimeSpan.FromSeconds(Part("d") * 86_400 + Part("h") * 3_600 + Part("m") * 60 + Part("s") + Part("ms") / 1_000);
        // Больше недели — это уже не срок, а, например, дата числом.
        return time <= TimeSpan.FromDays(7) ? time : null;
    }
}

using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Ai.Providers;

/// <summary>
/// Всё общение с сервером модели по HTTP: только его адрес, без переадресации, ключ и заголовки — из секрета.
/// Ответ с ошибкой дальше не идёт: наружу выходят код состояния и короткий код.
/// </summary>
internal sealed partial class ProviderHttpHandler : DelegatingHandler
{
    private const int MaxErrorBody = 64 * 1024;
    private static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(500);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_.\-]{0,63}$")]
    private static partial Regex ShortCode();

    [GeneratedRegex(@"context.{0,3}(length|window|size)|maximum context|too many tokens|prompt is too long|exceeds?.{0,40}context", RegexOptions.IgnoreCase)]
    private static partial Regex ContextText();

    // По этим словам узнаётся только вид лимита; сам текст дальше не идёт.
    [GeneratedRegex(@"\bper\s+day\b|\b[RT]PD\b", RegexOptions.IgnoreCase)]
    private static partial Regex PerDay();

    [GeneratedRegex(@"\bper\s+min(ute)?\b|\b[RT]PM\b", RegexOptions.IgnoreCase)]
    private static partial Regex PerMinute();

    [GeneratedRegex(@"\btokens?\s+per\b|\bTP[MD]\b", RegexOptions.IgnoreCase)]
    private static partial Regex TokensText();

    [GeneratedRegex(@"\brequests?\s+per\b|\bRP[MD]\b", RegexOptions.IgnoreCase)]
    private static partial Regex RequestsText();

    [GeneratedRegex(@"\brequest (is )?too large\b", RegexOptions.IgnoreCase)]
    private static partial Regex TooLargeText();

    [GeneratedRegex(@"\bLimit:?\s+(\d{1,9})\b", RegexOptions.IgnoreCase)]
    private static partial Regex AllowedText();

    [GeneratedRegex(@"\bRequested:?\s+(\d{1,9})\b", RegexOptions.IgnoreCase)]
    private static partial Regex RequestedText();

    private readonly Uri _address;
    private readonly ProviderSecret _secret;
    private readonly JsonObject _parameters;
    private readonly ProviderLimits _limits;
    private readonly TimeProvider _time;

    public ProviderHttpHandler(ChatProviderProfile profile, ProviderSecret secret, ProviderLimits limits, TimeProvider time)
        : base(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) })
    {
        // Повторно, а не только при сохранении: сюда не должен попасть адрес в обход проверок.
        _address = new Uri(ChatProviderProfile.NormalizeAddress(profile.Address) + "/");
        ChatProviderProfile.CheckParameters(profile.Parameters);
        _parameters = profile.Parameters;
        _secret = secret;
        _limits = limits;
        _time = time;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { } uri || !_address.IsBaseOf(uri))
            throw new InvalidOperationException("Запрос к чужому адресу.");

        request.Headers.Authorization = string.IsNullOrEmpty(_secret.ApiKey) ? null : new AuthenticationHeaderValue("Bearer", _secret.ApiKey);
        foreach (var (name, value) in _secret.Headers)
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }

        if (request.Content is { } content && _parameters.Count > 0)
        {
            var body = JsonNode.Parse(await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false))!.AsObject();
            foreach (var (name, value) in _parameters)
                body[name] = value?.DeepClone();
            request.Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        }

        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError)
        {
            // Соединения не было: запрос до сервера не дошёл, повторить безопасно.
        }

        // Один повтор и только здесь: ни одного фрагмента ответа ещё не отдано.
        if (response is null || (int)response.StatusCode is 502 or 503 or 504)
        {
            response?.Dispose();
            await Task.Delay(RetryPause, cancellationToken).ConfigureAwait(false);
            response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        _limits.Update(response.Headers, _time.GetUtcNow());
        if (response.IsSuccessStatusCode)
            return response;
        using (response)
            throw new ProviderException(await ErrorOf(response, cancellationToken).ConfigureAwait(false));
    }

    private async Task<ProviderError> ErrorOf(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
            return new(ProviderErrorKind.Redirect, status);

        var (code, text) = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        var limit = status is 413 or 429 ? LimitOf(code, text) : null;
        var kind = status switch
        {
            _ when limit is not null && IsTooLarge(status, code, text, limit) => ProviderErrorKind.TooLarge,
            401 or 403 => ProviderErrorKind.Access,
            429 => ProviderErrorKind.RateLimit,
            _ when code is "context_length_exceeded" || status is 400 or 413 or 422 or 500 && ContextText().IsMatch(text) => ProviderErrorKind.ContextOverflow,
            _ when code is "tool_use_failed" or "invalid_function_parameters" or "invalid_tool_call" => ProviderErrorKind.ToolFormat,
            404 => ProviderErrorKind.NotFound,
            408 => ProviderErrorKind.Timeout,
            >= 500 => ProviderErrorKind.ServerFailure,
            _ => ProviderErrorKind.Rejected
        };
        return new(kind, status, code, kind == ProviderErrorKind.RateLimit ? RetryAfter(response) : null,
            kind is ProviderErrorKind.RateLimit or ProviderErrorKind.TooLarge ? limit : null);
    }

    private ProviderLimit LimitOf(string? code, string text)
    {
        static int? Number(Match match) => match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        LimitUnit? unit = TokensText().IsMatch(text) ? LimitUnit.Tokens : RequestsText().IsMatch(text) ? LimitUnit.Requests
            : _limits.State is { Requests: 0 } ? LimitUnit.Requests : _limits.State is { Tokens: 0 } ? LimitUnit.Tokens : null;
        LimitPeriod? period = PerDay().IsMatch(text) ? LimitPeriod.Day : PerMinute().IsMatch(text) ? LimitPeriod.Minute : null;
        return new(period, unit, Number(AllowedText().Match(text)), Number(RequestedText().Match(text)), code is "insufficient_quota");
    }

    /// <summary>Такой запрос не пройдёт и с нетронутым лимитом. 413 бывает и от размера тела: тогда о лимите в ответе ни слова.</summary>
    private static bool IsTooLarge(int status, string? code, string text, ProviderLimit limit) =>
        limit.Requested > limit.Allowed
        || (status == 413 ? code is "rate_limit_exceeded" || TokensText().IsMatch(text) : TooLargeText().IsMatch(text));

    /// <returns>Короткий код и текст: текст нужен только для распознавания и дальше не идёт.</returns>
    private async Task<(string? Code, string Text)> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxErrorBody];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            var error = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var inner) ? inner : json.RootElement;
            if (error.ValueKind == JsonValueKind.String)
                return (null, error.GetString()!);
            if (error.ValueKind != JsonValueKind.Object)
                return (null, string.Empty);
            string? Field(string name) => error.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return (Safe(Field("code")) ?? Safe(Field("type")), Field("message") ?? string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            return (null, string.Empty);
        }
    }

    private string? Safe(string? code) =>
        code is not null && ShortCode().IsMatch(code) && !AiPersonalFormats.IsMatch(code)
        && (string.IsNullOrEmpty(_secret.ApiKey) || !_secret.ApiKey.Contains(code, StringComparison.OrdinalIgnoreCase)) ? code : null;

    private int? RetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter is { } header ? header.Delta ?? header.Date - _time.GetUtcNow() : null;
        if (wait is null && _limits.State is { } state)
        {
            // Ждать нужно тот лимит, который исчерпан. Если ни один не на нуле, запросу не хватило токенов.
            var requests = state.Requests == 0 ? state.RequestsReset : null;
            var tokens = state.Tokens == 0 || requests is null ? state.TokensReset : null;
            wait = requests > tokens ? requests : tokens ?? requests;
        }

        return wait is { } time ? (int)Math.Clamp(Math.Ceiling(time.TotalSeconds), 1, 86_400) : null;
    }
}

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

    [GeneratedRegex(@"context.{0,3}(length|window|size)|maximum context|too many tokens|prompt is too long|input token count.{0,40}exceeds|exceeds?.{0,40}context", RegexOptions.IgnoreCase)]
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

    // Причины отказа 400: разные сервисы пишут их по-разному, а код у многих общий.
    [GeneratedRegex(@"thought_?signature", RegexOptions.IgnoreCase)]
    private static partial Regex SignatureText();

    [GeneratedRegex(@"api.?key (is )?(not valid|invalid|expired|not found)|(invalid|incorrect|expired) api.?key", RegexOptions.IgnoreCase)]
    private static partial Regex KeyText();

    [GeneratedRegex(@"location is not supported|country.{0,40}not supported", RegexOptions.IgnoreCase)]
    private static partial Regex RegionText();

    [GeneratedRegex(@"\bmodels?\b.{0,100}(not found|does not exist|not supported for)|unknown model|invalid model|unexpected model name", RegexOptions.IgnoreCase)]
    private static partial Regex ModelText();

    [GeneratedRegex(@"unknown name\b|(unknown|unsupported|unrecognized|unexpected)( request)? (parameter|field|argument|value)|(parameter|field|argument|keyword)s?\b.{0,60}\bnot (supported|permitted|allowed)", RegexOptions.IgnoreCase)]
    private static partial Regex ParameterText();

    [GeneratedRegex("(?<=[a-z])(?=[A-Z])")]
    private static partial Regex WordStart();

    private readonly Uri _address;
    private readonly ProviderSecret _secret;
    private readonly JsonObject _parameters;
    private readonly ProviderLimits _limits;
    private readonly TimeProvider _time;
    private readonly string? _keyHeader;

    /// <param name="keyHeader">Заголовок для ключа; null — Authorization: Bearer.</param>
    public ProviderHttpHandler(ChatProviderProfile profile, ProviderSecret secret, ProviderLimits limits, TimeProvider time, string? keyHeader = null)
        : base(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) })
    {
        // Повторно, а не только при сохранении: сюда не должен попасть адрес в обход проверок.
        _address = new Uri(ChatProviderProfile.NormalizeAddress(profile.Address) + "/");
        ChatProviderProfile.CheckParameters(profile.Parameters);
        _parameters = profile.Parameters;
        _secret = secret;
        _limits = limits;
        _time = time;
        _keyHeader = keyHeader;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is not { } uri || !_address.IsBaseOf(uri))
            throw new InvalidOperationException("Запрос к чужому адресу.");

        var hasKey = !string.IsNullOrEmpty(_secret.ApiKey);
        request.Headers.Authorization = hasKey && _keyHeader is null ? new AuthenticationHeaderValue("Bearer", _secret.ApiKey) : null;
        if (_keyHeader is not null)
        {
            request.Headers.Remove(_keyHeader);
            if (hasKey)
                request.Headers.TryAddWithoutValidation(_keyHeader, _secret.ApiKey);
        }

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

        var (code, text, pause) = await ReadErrorAsync(response, cancellationToken).ConfigureAwait(false);
        var limit = status is 413 or 429 ? LimitOf(code, text) : null;
        var kind = status switch
        {
            _ when limit is not null && IsTooLarge(status, code, text, limit) => ProviderErrorKind.TooLarge,
            401 or 403 => ProviderErrorKind.Access,
            429 => ProviderErrorKind.RateLimit,
            _ when code is "context_length_exceeded" || status is 400 or 413 or 422 or 500 && ContextText().IsMatch(text) => ProviderErrorKind.ContextOverflow,
            _ when code is "tool_use_failed" or "invalid_function_parameters" or "invalid_tool_call" => ProviderErrorKind.ToolFormat,
            400 when code is "API_KEY_INVALID" or "invalid_api_key" || KeyText().IsMatch(text) => ProviderErrorKind.Access,
            400 when SignatureText().IsMatch(text) => ProviderErrorKind.MissingSignature,
            400 when RegionText().IsMatch(text) => ProviderErrorKind.Region,
            400 when code is "model_not_found" || ModelText().IsMatch(text) => ProviderErrorKind.NotFound,
            400 or 422 when code is "unsupported_parameter" or "unknown_parameter" or "parameter_unknown" or "unsupported_value" || ParameterText().IsMatch(text)
                => ProviderErrorKind.UnsupportedParameter,
            404 => ProviderErrorKind.NotFound,
            408 => ProviderErrorKind.Timeout,
            >= 500 => ProviderErrorKind.ServerFailure,
            _ => ProviderErrorKind.Rejected
        };
        // Адаптер Gemini подпись возвращает: совет перейти на него был бы бессмысленным.
        if (kind == ProviderErrorKind.MissingSignature && _keyHeader is not null)
            (kind, code) = (ProviderErrorKind.Rejected, "missing_signature");
        return new(kind, status, code, kind == ProviderErrorKind.RateLimit ? RetryAfter(response, limit, pause) : null,
            kind is ProviderErrorKind.RateLimit or ProviderErrorKind.TooLarge ? limit : null);
    }

    private ProviderLimit LimitOf(string? code, string text)
    {
        static int? Number(Match match) => match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        LimitUnit? unit = TokensText().IsMatch(text) ? LimitUnit.Tokens : RequestsText().IsMatch(text) ? LimitUnit.Requests
            : _limits.State is { Requests: 0 } ? LimitUnit.Requests : _limits.State is { Tokens: 0 } ? LimitUnit.Tokens : null;
        LimitPeriod? period = PerDay().IsMatch(text) ? LimitPeriod.Day : PerMinute().IsMatch(text) ? LimitPeriod.Minute : null;
        var allowed = Number(AllowedText().Match(text));
        // Нулевой лимит: на этом тарифе модели нет совсем.
        return new(period, unit, allowed, Number(RequestedText().Match(text)), code is "insufficient_quota" || allowed == 0);
    }

    /// <summary>Такой запрос не пройдёт и с нетронутым лимитом. 413 бывает и от размера тела: тогда о лимите в ответе ни слова.</summary>
    private static bool IsTooLarge(int status, string? code, string text, ProviderLimit limit) =>
        limit.Requested > limit.Allowed
        || (status == 413 ? code is "rate_limit_exceeded" || TokensText().IsMatch(text) : TooLargeText().IsMatch(text));

    /// <returns>Короткий код, текст и срок ожидания из тела. Текст нужен только для распознавания и дальше не идёт.</returns>
    private async Task<(string? Code, string Text, TimeSpan? Pause)> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxErrorBody];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            // Совместимый с OpenAI адрес Google заворачивает ошибку в массив.
            var root = json.RootElement.ValueKind == JsonValueKind.Array && json.RootElement.GetArrayLength() > 0 ? json.RootElement[0] : json.RootElement;
            var error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var inner) ? inner : root;
            if (error.ValueKind == JsonValueKind.String)
                return (null, error.GetString()!, null);
            if (error.ValueKind != JsonValueKind.Object)
                return (null, string.Empty, null);
            static string? Field(JsonElement item, string name) =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            static IEnumerable<JsonElement> Items(JsonElement item, string name) =>
                item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];

            // Подробности Google: причина, срок ожидания и имена лимитов вида GenerateRequestsPerDayPerProjectPerModel.
            var details = Items(error, "details").ToList();
            var quotas = details.SelectMany(d => Items(d, "violations")).Select(v => Field(v, "quotaId")).OfType<string>().Select(q => WordStart().Replace(q, " "));
            return (Safe(Field(error, "code")) ?? Safe(Field(error, "type")) ?? details.Select(d => Safe(Field(d, "reason"))).FirstOrDefault(r => r is not null) ?? Safe(Field(error, "status")),
                string.Join('\n', quotas.Prepend(Field(error, "message") ?? string.Empty)),
                details.Select(d => ProviderLimits.ParseDuration(Field(d, "retryDelay"))).Max());
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            return (null, string.Empty, null);
        }
    }

    private string? Safe(string? code) =>
        code is not null && ShortCode().IsMatch(code) && !AiPersonalFormats.IsMatch(code)
        && (string.IsNullOrEmpty(_secret.ApiKey) || !_secret.ApiKey.Contains(code, StringComparison.OrdinalIgnoreCase)) ? code : null;

    private int? RetryAfter(HttpResponseMessage response, ProviderLimit? limit, TimeSpan? pause)
    {
        var wait = response.Headers.RetryAfter is { } header ? header.Delta ?? header.Date - _time.GetUtcNow() : null;
        // Google и при дневном лимите просит подождать секунды: такому сроку верить нельзя.
        if (limit?.Period != LimitPeriod.Day)
            wait ??= pause;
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

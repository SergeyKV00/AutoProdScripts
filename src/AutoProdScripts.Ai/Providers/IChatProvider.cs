using Microsoft.Extensions.AI;

namespace AutoProdScripts.Ai.Providers;

/// <summary>Адаптер поставщика. Всё, что отличает одного поставщика от другого, остаётся внутри него.</summary>
public interface IChatProvider
{
    string Kind { get; }

    /// <summary>Меняется вместе с поведением адаптера: прежние проверки моделей перестают действовать.</summary>
    string Version { get; }

    /// <summary>Клиент модели <see cref="ChatProviderProfile.Model"/>. Сам он ничего не проверяет: отправлять можно только через CheckedChatClient.</summary>
    IChatClient CreateClient(ChatProviderProfile profile, ProviderSecret secret);

    Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ChatProviderProfile profile, ProviderSecret secret, CancellationToken cancellationToken);

    ProviderError Classify(Exception exception);
}

/// <param name="Parameters">Что модель поддерживает по словам сервера; null — сервер не сообщил.</param>
public sealed record ProviderModel(string Id, int? ContextSize, IReadOnlyList<string>? Parameters)
{
    public bool? DeclaresTools => Parameters?.Contains("tools");
}

public enum ProviderErrorKind
{
    Unavailable,
    Certificate,
    Access,
    NotFound,
    RateLimit,
    ContextOverflow,
    ToolFormat,
    Redirect,
    Interrupted,
    Timeout,
    Rejected,
    ServerFailure,
    BadResponse,

    /// <summary>Один запрос больше лимита токенов: ожидание не поможет.</summary>
    TooLarge,

    /// <summary>Сервер требует вернуть подпись вызова, а протокол подключения её не передаёт.</summary>
    MissingSignature,
    UnsupportedParameter,

    /// <summary>Сервис не работает в этой стране.</summary>
    Region,

    /// <summary>Сработал фильтр сервиса.</summary>
    Blocked,

    /// <summary>Модель остановилась, не закончив ответ.</summary>
    Incomplete
}

/// <summary>Ошибка поставщика без текста его ответа: в нём бывают ключи и фрагменты сообщений.</summary>
public sealed record ProviderError(ProviderErrorKind Kind, int? Status = null, string? Code = null, int? RetryAfterSeconds = null, ProviderLimit? Limit = null)
{
    public string Message => Kind switch
    {
        ProviderErrorKind.Unavailable => "Сервер модели недоступен. Проверьте адрес, сеть и запущен ли он.",
        ProviderErrorKind.Certificate => "Не удалось проверить сертификат сервера модели.",
        ProviderErrorKind.Access => "Сервер модели отказал в доступе. Проверьте ключ и права.",
        ProviderErrorKind.NotFound => "Адрес или модель не найдены.",
        ProviderErrorKind.RateLimit when Limit is { NoQuota: true } => "Закончилась квота вашего ключа на сервисе модели.",
        ProviderErrorKind.RateLimit when RetryAfterSeconds is { } wait => $"Исчерпан {LimitName} сервиса модели. Продолжить можно через {Duration(wait)}.",
        ProviderErrorKind.RateLimit => $"Исчерпан {LimitName} сервиса модели, срок ожидания он не сообщил.",
        ProviderErrorKind.TooLarge => $"Запрос больше, чем разрешает {LimitName} сервиса модели{Numbers}. Ожидание не поможет: "
                                      + "нужен запрос короче (новый диалог) либо модель или тариф с большим лимитом.",
        ProviderErrorKind.ContextOverflow => "Разговор не помещается в контекст модели.",
        ProviderErrorKind.ToolFormat => "Модель вернула вызов инструмента в неверном формате. Проверьте её возможности ещё раз.",
        ProviderErrorKind.Redirect => "Сервер модели перенаправляет на другой адрес. Укажите конечный адрес.",
        ProviderErrorKind.Interrupted => "Связь с моделью оборвалась.",
        ProviderErrorKind.Timeout => "Модель не ответила вовремя.",
        ProviderErrorKind.Rejected => "Сервер модели отклонил запрос.",
        ProviderErrorKind.MissingSignature => "Сервер требует вернуть подпись вызова инструмента, а этот протокол её не передаёт. "
                                              + "Для работы с базой добавьте готовый профиль «Gemini».",
        ProviderErrorKind.UnsupportedParameter => "Сервер модели не принимает один из параметров запроса. Проверьте «Параметры запроса» или выберите другую модель.",
        ProviderErrorKind.Region => "Сервис модели не работает в вашей стране.",
        ProviderErrorKind.Blocked => "Сервис модели не дал ответ: сработал его фильтр содержимого.",
        ProviderErrorKind.Incomplete => "Модель остановилась, не закончив ответ. Попробуйте ещё раз.",
        ProviderErrorKind.ServerFailure => "Ошибка на стороне сервера модели.",
        _ => "Ответ сервера модели не удалось разобрать."
    } + (Status, Code) switch
    {
        ({ } status, { } code) => $" (HTTP {status}, {code})",
        ({ } status, null) => $" (HTTP {status})",
        (null, { } code) => $" ({code})",
        _ => string.Empty
    };

    private string LimitName => (Limit ?? new ProviderLimit()).Name;

    private string Numbers => Limit is { Allowed: { } allowed, Requested: { } requested } ? $" (лимит {allowed}, в запросе {requested})" : string.Empty;

    private static string Duration(int seconds) => seconds switch
    {
        < 120 => $"{seconds} с",
        < 7_200 => $"{(seconds + 59) / 60} мин",
        _ => $"{(seconds + 59) / 3_600} ч {(seconds + 59) % 3_600 / 60} мин"
    };
}

public sealed class ProviderException(ProviderError error) : Exception(error.Message)
{
    public ProviderError Error { get; } = error;
}

internal static class ProviderErrors
{
    /// <param name="own">Исключения SDK этого поставщика.</param>
    public static ProviderError Classify(Exception exception, Func<Exception, ProviderError?> own)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is ProviderException provider)
                return provider.Error;
            if (own(ex) is { } error)
                return error;
            switch (ex)
            {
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
            }
        }

        return new(ProviderErrorKind.BadResponse);
    }
}

public sealed class ChatProviderRegistry
{
    private readonly Dictionary<string, IChatProvider> _providers = new(StringComparer.Ordinal);

    public ChatProviderRegistry(params IEnumerable<IChatProvider> providers)
    {
        foreach (var provider in providers)
            _providers.Add(provider.Kind, provider);
    }

    public static ChatProviderRegistry CreateDefault(TimeProvider? time = null) => new(new OpenAiCompatibleProvider(time), new GeminiProvider(time));

    public IChatProvider Get(string kind) => _providers.GetValueOrDefault(kind)
        ?? throw new InvalidOperationException("Этот тип подключения не поддерживается вашей версией приложения.");
}

/// <summary>Списки моделей с серверов. Только в памяти: на диск не пишутся.</summary>
public sealed class ProviderModels(ChatProviderRegistry registry, ChatProviderStore store, TimeProvider? time = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid, string), (IReadOnlyList<ProviderModel> Models, long At)> _cache = new();

    public async Task<IReadOnlyList<ProviderModel>> GetAsync(Guid profileId, bool refresh, CancellationToken cancellationToken)
    {
        var profile = store.Find(profileId) ?? throw new InvalidOperationException("Подключение к модели удалено.");
        var key = (profile.Id, profile.Address);
        if (!refresh && _cache.TryGetValue(key, out var cached) && _time.GetElapsedTime(cached.At) < Lifetime)
            return cached.Models;
        var provider = registry.Get(profile.Kind);
        try
        {
            var models = await provider.ListModelsAsync(profile, store.LoadSecret(profile), cancellationToken).ConfigureAwait(false);
            _cache[key] = (models, _time.GetTimestamp());
            return models;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or InvalidOperationException) && !cancellationToken.IsCancellationRequested)
        {
            throw new ProviderException(provider.Classify(ex));
        }
    }
}

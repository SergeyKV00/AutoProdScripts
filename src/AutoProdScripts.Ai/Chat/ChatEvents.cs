using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Ai.Chat;

public enum ChatMode
{
    /// <summary>Инструменты модели не передаются.</summary>
    TextOnly,
    Database
}

/// <param name="Sql">SQL из редактора, который пользователь приложил к сообщению.</param>
public sealed record ChatDraft(string Text, string? Sql = null);

/// <summary>То, что уйдёт модели, если отправить черновик сейчас.</summary>
/// <param name="Text">null — отправлять нельзя, причина в <paramref name="Blocked"/>.</param>
public sealed record ChatPreview(string? Text, IReadOnlyList<ChatReplacement> Replacements, string? Blocked);

/// <param name="Original">Настоящее значение: только показать пользователю.</param>
/// <param name="CanRestore">Можно отправить как есть.</param>
public sealed record ChatReplacement(string Label, string Original, bool CanRestore);

/// <summary>Сообщение не отправлено, и в истории его нет.</summary>
public sealed class ChatRefusedException(string code, string message) : Exception(message)
{
    /// <summary>consent, not_verified, privacy, busy, setup.</summary>
    public string Code { get; } = code;
}

public abstract record ChatEvent;

/// <param name="Text">Обезличенный текст, который ушёл модели.</param>
public sealed record ChatSent(string Text, int Replacements, int? VisibleFrom) : ChatEvent;

public sealed record ChatTextDelta(string Text) : ChatEvent;

/// <param name="Arguments">Обезличенные аргументы, JSON.</param>
public sealed record ChatToolStarted(string Tool, string Arguments = "{}") : ChatEvent;

/// <param name="Result">Ровно то, что получила модель, JSON.</param>
public sealed record ChatToolFinished(string Tool, string? Status, string? Result = null) : ChatEvent;

/// <summary>Сервис отказал по лимиту: приложение само ждёт и повторит запрос к модели. Приходит каждую секунду.</summary>
/// <param name="Seconds">0 — ожидание закончилось.</param>
public sealed record ChatWaiting(int Seconds) : ChatEvent
{
    public string Text => Seconds > 0 ? $"Лимит сервиса, продолжу через {Seconds} с" : string.Empty;
}

public enum ChatOutcome
{
    Done,
    Stopped,

    /// <summary>Модель потратила все обращения и не ответила.</summary>
    Limit,
    Error
}

/// <param name="Text">Обезличенный текст последнего сообщения модели.</param>
/// <param name="Requests">Сколько раз обращались к модели.</param>
public sealed record ChatFinished(ChatOutcome Reason, string Text, string? Error, ProviderErrorKind? ErrorKind, int Requests) : ChatEvent
{
    public ProviderError? Details { get; init; }
}

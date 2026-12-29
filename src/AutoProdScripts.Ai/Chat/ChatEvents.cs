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

public sealed record ChatToolStarted(string Tool) : ChatEvent;

public sealed record ChatToolFinished(string Tool, string? Status) : ChatEvent;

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
public sealed record ChatFinished(ChatOutcome Reason, string Text, string? Error, ProviderErrorKind? ErrorKind, int Requests) : ChatEvent;

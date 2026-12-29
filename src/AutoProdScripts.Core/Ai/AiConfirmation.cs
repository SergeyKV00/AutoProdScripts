using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AutoProdScripts.Core.Ai;

[JsonConverter(typeof(JsonStringEnumConverter<AiConfirmAnswer>))]
public enum AiConfirmAnswer
{
    /// <summary>Отказ: кнопка или закрытое окно.</summary>
    Denied,
    Allowed,
    TimedOut,

    /// <summary>Спросить не удалось: нет рабочего стола или сбой окна.</summary>
    Unavailable
}

public sealed record AiConfirmParameter(string Name, string Type, string? Value);

/// <summary>Что показать пользователю. Содержит настоящие значения: не логировать и не сохранять.</summary>
/// <param name="ProtectedColumns">Защищённые колонки, которых касается запрос.</param>
/// <param name="EqualityColumn">Личная колонка, по которой ищут точное значение; null — такого поиска нет.</param>
public sealed record AiConfirmRequest(
    Guid Id, string Connection, string Database, string Sql, IReadOnlyList<AiConfirmParameter> Parameters,
    IReadOnlyList<string> ProtectedColumns, string? EqualityColumn, int TimeoutSeconds);

/// <summary>Спрашивает пользователя, выполнять ли запрос ИИ. Ответ действует на один запуск.</summary>
public interface IAiConfirmation
{
    /// <param name="cancellationToken">Вопрос больше не нужен: время вышло или вызов отменён.</param>
    Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Обмен с окном подтверждения в отдельном процессе: одна строка JSON на входе, одна на выходе.
/// Всё непонятное в ответе означает отказ.
/// </summary>
public static class AiConfirmProtocol
{
    /// <summary>Аргумент запуска приложения, открывающий только окно подтверждения.</summary>
    public const string Argument = "--ai-confirm";

    private const int Version = 1;
    private const int MaxChars = 1024 * 1024;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record Envelope(int Version, AiConfirmRequest? Request);

    private sealed record Reply(int Version, Guid Id, AiConfirmAnswer Answer);

    public static void WriteRequest(Stream stream, AiConfirmRequest request) => Write(stream, new Envelope(Version, request));

    /// <returns>null — запрос не прочитан или заполнен не полностью: показывать нечего.</returns>
    public static AiConfirmRequest? ReadRequest(Stream stream)
    {
        var envelope = Read<Envelope>(stream);
        return envelope is { Version: Version, Request: { Connection: not null, Database: not null, Sql: not null, TimeoutSeconds: > 0 and <= 600 } request }
               && request.Parameters?.All(p => p is { Name: not null, Type: not null }) == true
               && request.ProtectedColumns?.All(c => c is not null) == true
            ? request
            : null;
    }

    public static void WriteAnswer(Stream stream, Guid id, AiConfirmAnswer answer) => Write(stream, new Reply(Version, id, answer));

    /// <param name="id">Ответ на другой вопрос не принимается.</param>
    public static AiConfirmAnswer ReadAnswer(Stream stream, Guid id) =>
        Read<Reply>(stream) is { Version: Version } reply && reply.Id == id && Enum.IsDefined(reply.Answer)
            ? reply.Answer
            : AiConfirmAnswer.Unavailable;

    private static void Write<T>(Stream stream, T value)
    {
        stream.Write(Utf8.GetBytes(JsonSerializer.Serialize(value) + "\n"));
        stream.Flush();
    }

    private static T? Read<T>(Stream stream) where T : class
    {
        using var reader = new StreamReader(stream, Utf8, leaveOpen: true);
        var line = new StringBuilder();
        for (int c; (c = reader.Read()) >= 0 && c != '\n';)
        {
            if (line.Length >= MaxChars)
                return null;
            line.Append((char)c);
        }

        try
        {
            return JsonSerializer.Deserialize<T>(line.ToString());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

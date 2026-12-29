using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Views.Assistant;

internal abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>Строка разговора.</summary>
internal abstract class ChatItem : Observable;

/// <summary>Сообщение. Текст обезличен: вместо личных данных — метки.</summary>
internal sealed class ChatMessageItem(ChatAuthor author, string text, bool streaming = false) : ChatItem
{
    private string _text = text;
    private bool _streaming = streaming;
    private bool _firstVisible;

    public ChatAuthor Author { get; } = author;

    public string Text => _text;

    /// <summary>Текст ещё приходит.</summary>
    public bool IsStreaming => _streaming;

    /// <summary>Более ранние сообщения модель уже не видит.</summary>
    public bool IsFirstVisible
    {
        get => _firstVisible;
        set => Set(ref _firstVisible, value);
    }

    /// <summary>Пришла очередная часть ответа.</summary>
    public event Action<string>? Appended;

    public void Append(string part)
    {
        _text += part;
        Appended?.Invoke(part);
    }

    /// <param name="text">Окончательный текст; null — оставить пришедший.</param>
    public void Complete(string? text = null)
    {
        _text = text ?? _text;
        _streaming = false;
        Raise(nameof(IsStreaming));
    }
}

internal enum ChatNoticeKind
{
    Info,
    Warning,
    Error
}

/// <summary>Сообщение приложения: ошибка, лимит, остановка. Модели не отправляется.</summary>
internal sealed class ChatNoticeItem(string text, ChatNoticeKind kind) : ChatItem
{
    public string Text { get; } = text;
    public ChatNoticeKind Kind { get; } = kind;
}

/// <summary>Вызов инструмента: одна строка, которая раскрывается в аргументы и ответ, полученный моделью.</summary>
internal sealed class ChatToolItem : ChatItem
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _arguments;
    private string? _result;

    public ChatToolItem(string tool, string arguments)
    {
        _arguments = arguments;
        Title = TitleOf(tool);
        Target = TargetOf(Parse(arguments));
        Outcome = "выполняется…";
    }

    public static string TitleOf(string tool) => tool switch
    {
        "search_objects" => "Поиск объектов",
        "describe_table" => "Структура таблицы",
        "get_relationships" => "Связи таблицы",
        "get_definition" => "Текст объекта",
        AiQueryService.Tool => "Запрос к базе",
        _ => tool
    };

    public string Title { get; }

    /// <summary>Таблица, часть имени или начало SQL.</summary>
    public string Target { get; }
    public string Outcome { get; private set; }
    public ChatNoticeKind Kind { get; private set; }
    public bool IsRunning { get; private set; } = true;

    public string Details => _result is null
        ? $"Аргументы:\n{Format(_arguments)}"
        : $"Аргументы:\n{Format(_arguments)}\n\nОтвет, который получила модель:\n{Format(_result)}";

    /// <param name="result">null — вызов не закончился.</param>
    public void Finish(string? result)
    {
        _result = result;
        IsRunning = false;
        (Outcome, Kind) = OutcomeOf(result is null ? null : Parse(result));
        Raise(nameof(Outcome));
    }

    private static (string, ChatNoticeKind) OutcomeOf(JsonNode? result)
    {
        var error = Text(result, "error");
        switch (Text(result, "status"))
        {
            case nameof(AiCallStatus.Ok):
                var rows = Text((result as JsonObject)?["data"], "returnedRows");
                var text = rows is null ? "готово" : $"строк: {rows}";
                return ((result as JsonObject)?["truncated"]?.ToString() == "true" ? text + ", показано не всё" : text, ChatNoticeKind.Info);
            case nameof(AiCallStatus.Denied):
                return ($"отказ: {error}", ChatNoticeKind.Warning);
            case nameof(AiCallStatus.Cancelled) or null:
                return ("остановлено", ChatNoticeKind.Warning);
            default:
                return ($"ошибка: {error}", ChatNoticeKind.Error);
        }
    }

    private static string TargetOf(JsonNode? arguments)
    {
        if (Text(arguments, "sql") is { } sql)
        {
            var line = string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length > 80 ? line[..80] + "…" : line;
        }

        if (Text(arguments, "table") is { } table)
            return table;
        var name = Text(arguments, "name") ?? Text(arguments, "namePart") ?? string.Empty;
        return Text(arguments, "schema") is { } schema ? $"{schema}.{name}" : name;
    }

    private static string? Text(JsonNode? node, string name) => (node as JsonObject)?[name] is JsonValue value ? value.ToString() : null;

    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Format(string json) => Parse(json)?.ToJsonString(Pretty) ?? json;
}

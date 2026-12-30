using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AutoProdScripts.Ai.Providers;

public enum ChatApi
{
    ChatCompletions,
    Responses
}

public enum ChatCapability
{
    Answer,
    SystemRules,
    Streaming,
    ToolCall,

    /// <summary>Три вызова подряд, каждый следующий зависит от предыдущего.</summary>
    ToolChain,
    ToolChainStreaming,

    /// <summary>Та же цепочка с правилами и описаниями настоящего размера.</summary>
    ToolChainLongContext,
    Cancellation,
    StructuredOutput,
    ParallelCalls
}

public enum CapabilityState
{
    /// <summary>Так сообщил сам сервер.</summary>
    Declared,
    Documented,
    Verified,
    Failed,

    /// <summary>До этого не дошло: проверку прервали, например из-за лимита. О модели это ничего не говорит.</summary>
    NotChecked
}

public sealed record CapabilityCheck(ChatCapability Capability, CapabilityState State, DateTimeOffset At, string? Reason = null);

/// <param name="Fingerprint">Для каких настроек получен результат; при других он не действует.</param>
public sealed record ModelCheck(string Model, string Fingerprint, IReadOnlyList<CapabilityCheck> Items)
{
    /// <summary>Проверку прервали: её можно продолжить.</summary>
    [JsonIgnore]
    public bool IsUnfinished => Items.Any(i => i.State == CapabilityState.NotChecked);
}

/// <summary>Подключение к модели. Ключ и значения заголовков здесь не хранятся.</summary>
public sealed class ChatProviderProfile
{
    /// <summary>Чего нельзя задать дополнительными параметрами: это решает приложение.</summary>
    private static readonly HashSet<string> ReservedParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "input", "tools", "stream", "store",
        // Другая модель, чужая история, встроенные инструменты и поиск в интернете.
        "models", "instructions", "tool_choice", "functions", "function_call", "previous_response_id", "conversation", "prompt",
        "background", "stream_options", "include", "plugins", "web_search_options",
        // То же у Gemini.
        "contents", "systemInstruction", "system_instruction", "toolConfig", "tool_config", "cachedContent", "cached_content"
    };

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Transfer-Encoding", "Upgrade", "Expect", "Cookie", "Accept", "User-Agent"
    };

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;

    /// <summary>Готовый профиль, из которого создано подключение.</summary>
    public string Preset { get; set; } = "custom";

    /// <summary>Адаптер в <see cref="ChatProviderRegistry"/>.</summary>
    public string Kind { get; set; } = OpenAiCompatibleProvider.KindName;

    [JsonConverter(typeof(JsonStringEnumConverter<ChatApi>))]
    public ChatApi Api { get; set; }

    public string Address { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public List<string> UsedModels { get; set; } = new();

    /// <summary>Размер контекста в токенах; null — неизвестен.</summary>
    public int? ContextSize { get; set; }

    /// <summary>Несекретные дополнительные поля тела запроса.</summary>
    public JsonObject Parameters { get; set; } = new();

    /// <summary>Имя записи Credential Manager; null — ключа и заголовков нет.</summary>
    public string? SecretName { get; set; }

    public List<ModelCheck> Checks { get; set; } = new();

    /// <summary>Адрес, на который пользователь согласился отправлять сообщения.</summary>
    public string? ConsentAddress { get; set; }
    public DateTimeOffset? ConsentAt { get; set; }

    [JsonIgnore]
    public bool HasConsent => ConsentAt is not null && Address.Length > 0 && ConsentAddress == Address;

    public ChatProviderProfile Clone() => JsonSerializer.Deserialize<ChatProviderProfile>(JsonSerializer.Serialize(this))!;

    /// <summary>Отпечаток всего, от чего зависят возможности модели.</summary>
    public string Fingerprint(string model, string adapterVersion) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(new[] { Kind, Address, Api.ToString(), model, Parameters.ToJsonString(), ContextSize?.ToString(), adapterVersion }))));

    /// <summary>Действующий результат проверки модели; null — не проверялась или настройки с тех пор изменились.</summary>
    public ModelCheck? CheckOf(string model, string adapterVersion) =>
        Checks.FirstOrDefault(c => c.Model == model && c.Fingerprint == Fingerprint(model, adapterVersion));

    /// <summary>
    /// Единственная проверка, которая открывает базу: ответ по частям и правила настоящего размера, то есть ровно то, как работает чат.
    /// Остальные возможности только отмечаются.
    /// </summary>
    public const ChatCapability DatabaseCheck = ChatCapability.ToolChainLongContext;

    /// <summary>Можно ли открыть модели базу. Решается только здесь.</summary>
    public bool AllowsDatabase(string model, string adapterVersion) => CheckOf(model, adapterVersion) is { } check
        && check.Items.Any(i => i.Capability == DatabaseCheck && i.State == CapabilityState.Verified);

    /// <exception cref="InvalidOperationException">Текст — для пользователя.</exception>
    public static string NormalizeAddress(string? address)
    {
        if (!Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("Укажите полный адрес, например https://сервер/v1.");
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
            throw new InvalidOperationException("Без шифрования (http) можно обращаться только к этому компьютеру. Укажите https.");
        // Логин в адресе и параметры запроса — частое место для ключей, а файл с адресом не секретный.
        if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("В адресе не должно быть логина, параметров и «#». Ключ укажите отдельно.");
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    internal static void CheckParameters(JsonObject parameters)
    {
        if (parameters.Select(p => p.Key).FirstOrDefault(ReservedParameters.Contains) is { } name)
            throw new InvalidOperationException($"Параметр «{name}» задаёт само приложение.");
    }

    internal static void CheckHeader(string name, string value)
    {
        if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || ReservedHeaders.Contains(name)
            || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Такое имя заголовка использовать нельзя.");
        if (value.Length == 0 || value.Any(c => c is < ' ' or > '~'))
            throw new InvalidOperationException($"Значение заголовка «{name}» пустое или содержит недопустимые знаки.");
    }
}

/// <summary>Готовые настройки известных сервисов.</summary>
public sealed record ProviderPreset(
    string Id, string Name, string Kind, ChatApi Api, string Address, bool NeedsKey, bool DocumentedTools, JsonObject? Parameters = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static IReadOnlyList<ProviderPreset> All { get; } = Load();

    public ChatProviderProfile CreateProfile() => new()
    {
        Name = Name, Preset = Id, Kind = Kind, Api = Api, Address = Address,
        Parameters = (JsonObject?)Parameters?.DeepClone() ?? new JsonObject()
    };

    private static List<ProviderPreset> Load()
    {
        using var stream = typeof(ProviderPreset).Assembly.GetManifestResourceStream("provider-presets.json")!;
        return JsonSerializer.Deserialize<List<ProviderPreset>>(stream, Json)!;
    }
}

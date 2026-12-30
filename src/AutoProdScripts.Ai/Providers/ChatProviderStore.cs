using System.Text.Encodings.Web;
using System.Text.Json;
using AutoProdScripts.Core.Connections;

namespace AutoProdScripts.Ai.Providers;

/// <summary>Ключ и дополнительные заголовки. В текст не выводится.</summary>
public sealed class ProviderSecret
{
    public static readonly ProviderSecret None = new();

    public string? ApiKey { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    internal bool IsEmpty => string.IsNullOrEmpty(ApiKey) && Headers.Count == 0;

    public override string ToString() => nameof(ProviderSecret);
}

/// <summary>Подключения к моделям в ai-providers.json (только этот ПК, в обмен не идут); секреты — в <see cref="ISecretStore"/>.</summary>
public sealed class ChatProviderStore
{
    private const int CurrentFormat = 1;

    private sealed record Content(int Format, List<ChatProviderProfile> Providers);

    /// <summary>Адрес лежит вместе с ключом: правка файла не отправит ключ на другой сервер.</summary>
    private sealed record Stored(string Address, string? Key, Dictionary<string, string> Headers);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly ISecretStore _secrets;
    private readonly TimeProvider _time;
    private List<ChatProviderProfile> _items;

    /// <param name="path">Полный путь к ai-providers.json.</param>
    /// <exception cref="InvalidDataException">Файл повреждён или создан более новой версией; он остаётся на месте.</exception>
    public ChatProviderStore(string path, ISecretStore secrets, TimeProvider? time = null)
    {
        _path = Path.GetFullPath(path);
        _secrets = secrets;
        _time = time ?? TimeProvider.System;
        _items = Load();
    }

    public static string SecretKey(Guid id) => $"AutoProdScripts:Ai:{id:N}";

    public IReadOnlyList<ChatProviderProfile> GetAll()
    {
        lock (_gate)
            return _items.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(p => p.Clone()).ToList();
    }

    public ChatProviderProfile? Find(Guid id)
    {
        lock (_gate)
            return _items.FirstOrDefault(p => p.Id == id)?.Clone();
    }

    /// <param name="secret">null — не менять; <see cref="ProviderSecret.None"/> — удалить. При смене адреса прежний ключ удаляется.</param>
    /// <exception cref="InvalidOperationException">Текст — для пользователя.</exception>
    public ChatProviderProfile Save(ChatProviderProfile profile, ProviderSecret? secret)
    {
        var copy = profile.Clone();
        copy.Name = copy.Name.Trim();
        copy.Model = copy.Kind == GeminiProvider.KindName ? GeminiProvider.NormalizeModel(copy.Model) : copy.Model.Trim();
        copy.Address = ChatProviderProfile.NormalizeAddress(copy.Address);
        if (copy.Name.Length == 0)
            throw new InvalidOperationException("Укажите название подключения.");
        if (copy.ContextSize is <= 0)
            throw new InvalidOperationException("Размер контекста — число больше нуля.");
        ChatProviderProfile.CheckParameters(copy.Parameters);
        foreach (var header in secret?.Headers ?? new Dictionary<string, string>())
            ChatProviderProfile.CheckHeader(header.Key, header.Value);
        if (secret?.ApiKey is { Length: > 0 } key)
            ChatProviderProfile.CheckHeader("Authorization", key);

        lock (_gate)
        {
            if (_items.Any(p => p.Id != copy.Id && string.Equals(p.Name, copy.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Подключение с названием «{copy.Name}» уже есть.");
            var old = _items.FirstOrDefault(p => p.Id == copy.Id);
            // Согласие и ссылку на ключ меняет только хранилище.
            var sameAddress = old?.Address == copy.Address;
            copy.ConsentAddress = sameAddress ? old!.ConsentAddress : null;
            copy.ConsentAt = sameAddress ? old!.ConsentAt : null;
            copy.SecretName = sameAddress ? old!.SecretName : null;
            if (secret is null && !sameAddress)
                secret = ProviderSecret.None;
            if (copy.Model.Length > 0 && !copy.UsedModels.Contains(copy.Model))
                copy.UsedModels.Add(copy.Model);

            if (secret is { IsEmpty: false })
            {
                var stored = JsonSerializer.Serialize(new Stored(copy.Address, secret.ApiKey, new Dictionary<string, string>(secret.Headers)));
                if (!_secrets.TrySave(SecretKey(copy.Id), stored))
                    throw new InvalidOperationException("Не удалось сохранить ключ в Windows Credential Manager. Возможно, ключ с заголовками слишком длинный.");
                copy.SecretName = SecretKey(copy.Id);
            }
            else if (secret is not null)
            {
                _secrets.Delete(SecretKey(copy.Id));
                copy.SecretName = null;
            }

            Persist([.. _items.Where(p => p.Id != copy.Id), copy]);
            return copy.Clone();
        }
    }

    /// <summary>Записать согласие отправлять сообщения на нынешний адрес подключения.</summary>
    public void GiveConsent(Guid id) => Change(id, p =>
    {
        p.ConsentAddress = p.Address;
        p.ConsentAt = _time.GetUtcNow();
    });

    /// <summary>Записать результат проверки модели вместо прежнего.</summary>
    public void SaveCheck(Guid id, ModelCheck check) => Change(id, p =>
    {
        p.Checks.RemoveAll(c => c.Model == check.Model);
        p.Checks.Add(check);
    });

    public void ResetCheck(Guid id, string model) => Change(id, p => p.Checks.RemoveAll(c => c.Model == model));

    public void Delete(Guid id)
    {
        lock (_gate)
        {
            _secrets.Delete(SecretKey(id));
            Persist(_items.Where(p => p.Id != id).ToList());
        }
    }

    /// <exception cref="InvalidOperationException">Ключ был, но его нет или он от другого адреса.</exception>
    public ProviderSecret LoadSecret(ChatProviderProfile profile)
    {
        if (profile.SecretName is null)
            return ProviderSecret.None;
        try
        {
            if (_secrets.Load(SecretKey(profile.Id)) is { } text
                && JsonSerializer.Deserialize<Stored>(text) is { } stored && stored.Address == profile.Address)
                return new ProviderSecret { ApiKey = stored.Key, Headers = stored.Headers };
        }
        catch (JsonException)
        {
            // Без подробностей: в тексте исключения может быть часть ключа.
        }

        throw new InvalidOperationException("Ключ этого подключения не найден. Введите его заново.");
    }

    private void Change(Guid id, Action<ChatProviderProfile> change)
    {
        lock (_gate)
        {
            var items = _items.Select(p => p.Clone()).ToList();
            if (items.FirstOrDefault(p => p.Id == id) is not { } profile)
                return;
            change(profile);
            Persist(items);
        }
    }

    private List<ChatProviderProfile> Load()
    {
        if (!File.Exists(_path))
            return [];
        try
        {
            var content = JsonSerializer.Deserialize<Content>(File.ReadAllText(_path), Json);
            if (content is { Format: CurrentFormat, Providers: { } items } && items.All(IsValid) && items.Select(p => p.Id).Distinct().Count() == items.Count)
                return items;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // Ниже: без текста исключения.
        }

        throw new InvalidDataException("Файл подключений к моделям повреждён или создан более новой версией приложения.");
    }

    // Файл могли править руками: правила те же, что и при сохранении.
    private static bool IsValid(ChatProviderProfile? profile)
    {
        if (profile is not { Name: not null, Model: not null, Kind: not null, UsedModels: not null, Parameters: not null, Checks: not null }
            || profile.Checks.Any(c => c is not { Model: not null, Items: not null }))
            return false;
        try
        {
            ChatProviderProfile.CheckParameters(profile.Parameters);
            return ChatProviderProfile.NormalizeAddress(profile.Address) == profile.Address;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void Persist(List<ChatProviderProfile> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new Content(CurrentFormat, items), Json));
        File.Move(temp, _path, overwrite: true);
        _items = items;
    }
}

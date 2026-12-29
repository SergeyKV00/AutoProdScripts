using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoProdScripts.Core.Connections;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Ai;

/// <summary>Что разрешено ИИ на этом ПК. Чего здесь нет — запрещено. В обмен (*.apsq) не попадает.</summary>
public sealed class AiPolicy
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;

    /// <summary>Растёт при каждом сохранении; пишется в историю вызовов.</summary>
    public long Version { get; set; }

    public AiLimits Limits { get; set; } = new();

    public List<AiConnectionRule> Connections { get; set; } = new();
}

/// <summary>Разрешение на одно подключение.</summary>
public sealed class AiConnectionRule
{
    public Guid ConnectionId { get; set; }

    /// <summary>Отпечаток адреса, для которого дано разрешение (<see cref="AiServerFingerprint"/>).</summary>
    public string ServerFingerprint { get; set; } = string.Empty;

    /// <summary>Разрешённые базы; пусто — ни одной.</summary>
    public List<string> Databases { get; set; } = new();

    /// <summary>Разрешено читать очищенный текст процедур, функций, представлений и таблиц.</summary>
    public bool AllowObjectDefinitions { get; set; }

    /// <summary>Выполнять запросы без вопроса. Точный поиск по личной колонке спрашивает всё равно.</summary>
    public bool AllowAiQueriesWithoutConfirmation { get; set; }

    /// <summary>Колонки, которые пользователь разрешил передавать как есть. Действуют только на прямой вывод.</summary>
    public List<AiColumnRule> Exceptions { get; set; } = new();

    /// <summary>Колонки, которые всегда маскируются; сильнее исключения.</summary>
    public List<AiColumnRule> ForcedMasks { get; set; } = new();
}

/// <summary>Решение пользователя о колонке настоящей таблицы.</summary>
public sealed class AiColumnRule
{
    public string Database { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public string Table { get; set; } = string.Empty;
    public string Column { get; set; } = string.Empty;
    public DateTimeOffset Date { get; set; }

    internal ColumnOrigin Origin => new(Database, Schema, Table, Column);

    internal bool IsValid =>
        !new[] { Database, Schema, Table, Column }.Any(string.IsNullOrWhiteSpace);
}

/// <summary>Отпечаток адреса сервера: после смены адреса прежнее разрешение не действует.</summary>
public static class AiServerFingerprint
{
    public static string Of(DbConnectionProfile profile)
    {
        // Из готовой строки: дополнительные параметры тоже могут направить подключение на другой сервер.
        var builder = new SqlConnectionStringBuilder(ConnectionStringFactory.Build(profile, null));
        var address = string.Join('\n', builder.DataSource, builder.FailoverPartner, builder.AttachDBFilename);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.Trim().ToUpperInvariant())));
    }
}

/// <param name="Error">null — политика прочитана (или её ещё нет); иначе запрещено всё.</param>
public sealed record AiPolicySnapshot(AiPolicy Policy, string? Error);

/// <summary>Политика в ai-policy.json. Нечитаемый файл закрывает доступ целиком.</summary>
public sealed class AiPolicyStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _path;

    public AiPolicyStore(string directory) => _path = Path.Combine(directory, "ai-policy.json");

    public AiPolicySnapshot Load()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var policy = JsonSerializer.Deserialize<AiPolicy>(file, Json);
            return policy is not null && IsValid(policy) ? new(policy, null) : Closed();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(new AiPolicy(), null);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Closed();
        }
    }

    /// <summary>Сохранить с новым номером версии. Нечитаемый прежний файл остаётся рядом копией.</summary>
    /// <returns>Номер сохранённой версии.</returns>
    public long Save(AiPolicy policy)
    {
        var current = Load();
        var copy = new AiPolicy
        {
            Version = Math.Max(current.Policy.Version, policy.Version) + 1,
            Limits = policy.Limits,
            Connections = policy.Connections
        };
        if (!IsValid(copy))
            throw new InvalidOperationException("Политика ИИ заполнена неверно.");

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (current.Error is not null)
            File.Copy(_path, $"{_path}.broken-{DateTime.Now:yyyyMMddHHmmss}", overwrite: true);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(copy, Json));
        File.Move(temp, _path, overwrite: true);
        return copy.Version;
    }

    private static AiPolicySnapshot Closed() => new(new AiPolicy(), "Политика ИИ не читается: доступ закрыт.");

    private static bool IsValid(AiPolicy policy) =>
        policy.Format == AiPolicy.CurrentFormat
        && policy.Version >= 0
        && policy.Limits is { IsValid: true }
        && policy.Connections is not null
        && policy.Connections.All(c => c is { ServerFingerprint.Length: > 0, Databases: not null, Exceptions: not null, ForcedMasks: not null }
                                       && c.ConnectionId != Guid.Empty
                                       && c.Databases.All(d => !string.IsNullOrWhiteSpace(d))
                                       && c.Exceptions.Concat(c.ForcedMasks).All(r => r is { IsValid: true }))
        && policy.Connections.Select(c => c.ConnectionId).Distinct().Count() == policy.Connections.Count;
}

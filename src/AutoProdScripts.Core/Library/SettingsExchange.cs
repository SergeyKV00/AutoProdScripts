using System.Data.Common;
using System.Text.Json;
using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Regions;

namespace AutoProdScripts.Core.Library;

/// <summary>Подключение в файле обмена: без логина, пароля, Id и разрешения на изменение данных.</summary>
public sealed class SharedConnection
{
    public string Name { get; set; } = string.Empty;
    public DbProvider Provider { get; set; } = DbProvider.SqlServer;
    public string Server { get; set; } = string.Empty;
    public int? Port { get; set; }
    public string Database { get; set; } = string.Empty;
    public DbAuthMode AuthMode { get; set; } = DbAuthMode.Windows;
    public bool Encrypt { get; set; }
    public bool TrustServerCertificate { get; set; }
    public bool ReadOnlyIntent { get; set; }
    public int ConnectTimeoutSeconds { get; set; } = 15;

    [System.Text.Json.Serialization.JsonPropertyName("QueryTimeoutSeconds")]
    public int CommandTimeoutSeconds { get; set; }

    /// <summary>Таймаут из файлов старых версий; после проверки файла всегда null.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("CommandTimeoutSeconds")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyCommandTimeoutSeconds { get; set; }

    public string ExtraParameters { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
}

/// <summary>Регион в файле обмена: кластер — по имени подключения.</summary>
public sealed class SharedRegion
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ConnectionName { get; set; } = string.Empty;
}

/// <param name="Names">Имя подключения в файле → подключение на этом ПК.</param>
public sealed record ConnectionImportResult(
    IReadOnlyDictionary<string, MappedConnection> Names,
    int Added,
    int Updated,
    IReadOnlyList<string> Errors);

/// <summary>Обмен настройками: подключения, регионы, алиасы. Файл от другого человека не считается доверенным.</summary>
public static class SettingsExchange
{
    private const int MaxEntries = 5000;

    // Только настройки поведения клиента. Всё, что меняет адрес, вход или читает файлы, не переносится.
    private static readonly HashSet<string> SafeExtra = new(StringComparer.OrdinalIgnoreCase)
    {
        "multisubnetfailover", "multipleactiveresultsets", "packetsize", "pooling", "minpoolsize", "maxpoolsize",
        "connectretrycount", "connectretryinterval", "loadbalancetimeout", "hostnameincertificate"
    };

    public static SharedConnection Share(DbConnectionProfile profile) => new()
    {
        Name = profile.Name,
        Provider = profile.Provider,
        Server = profile.Server,
        Port = profile.Port,
        Database = profile.Database,
        AuthMode = profile.AuthMode,
        Encrypt = profile.Encrypt,
        TrustServerCertificate = profile.TrustServerCertificate,
        ReadOnlyIntent = profile.ReadOnlyIntent,
        ConnectTimeoutSeconds = profile.ConnectTimeoutSeconds,
        CommandTimeoutSeconds = profile.CommandTimeoutSeconds,
        ExtraParameters = CleanExtra(profile.ExtraParameters),
        Group = ConnectionStore.NormalizeGroup(profile.Group)
    };

    public static SharedRegion Share(Region region, IReadOnlyList<DbConnectionProfile> connections) => new()
    {
        Code = region.Code,
        Name = region.Name,
        ConnectionName = connections.FirstOrDefault(p => p.Id == region.ConnectionId)?.Name ?? region.ConnectionName
    };

    public static string CleanExtra(string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
            return string.Empty;

        var source = new DbConnectionStringBuilder();
        try
        {
            source.ConnectionString = extra;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }

        var result = new DbConnectionStringBuilder();
        foreach (string key in source.Keys)
        {
            if (SafeExtra.Contains(key.Replace(" ", string.Empty)))
                result[key] = source[key];
        }

        return result.ConnectionString;
    }

    /// <summary>Проверка и очистка разделов после чтения файла.</summary>
    /// <exception cref="InvalidDataException">Раздел повреждён.</exception>
    public static void Check(LibraryPackage package)
    {
        var broken = package.Connections is { } c
                     && (c.Count > MaxEntries || c.Any(x => x is null || string.IsNullOrWhiteSpace(x.Name) || string.IsNullOrWhiteSpace(x.Server)
                                                            || x.Database is null || !Enum.IsDefined(x.AuthMode) || !Enum.IsDefined(x.Provider))
                         || c.Select(x => x.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != c.Count)
                     || package.Regions is { } r
                     && (r.Count > MaxEntries || r.Any(x => x?.Code is null || x.Name is null || x.ConnectionName is null
                                                            || !RegionDatabase.IsValidCode(x.Code)))
                     || package.Completion is { } a
                     && (a.Tables is null || a.Snippets is null || a.Tables.Count + a.Snippets.Count > MaxEntries
                         || a.Tables.Any(t => t?.Table is null || t.Alias is null)
                         || a.Snippets.Any(s => s?.Shortcut is null || s.Text is null || s.Description is null)
                         || a.Validate() is not null);
        if (broken)
            throw new InvalidDataException("Файл повреждён: в настройках есть неверные записи.");

        foreach (var connection in package.Connections ?? [])
        {
            connection.Name = connection.Name.Trim();
            connection.ExtraParameters = CleanExtra(connection.ExtraParameters);
            connection.Group ??= string.Empty;
            if (connection.LegacyCommandTimeoutSeconds is { } legacy)
                connection.CommandTimeoutSeconds = ConnectionStore.MigrateTimeout(legacy);
            connection.LegacyCommandTimeoutSeconds = null;
            connection.CommandTimeoutSeconds = Math.Max(0, connection.CommandTimeoutSeconds);
        }
    }

    public static ImportState StateOf(SharedConnection incoming, IReadOnlyList<DbConnectionProfile> mine)
    {
        if (Find(mine, incoming.Name) is not { } local)
            return ImportState.New;
        var own = Share(local);
        own.Name = incoming.Name;
        return JsonSerializer.Serialize(own) == JsonSerializer.Serialize(incoming) ? ImportState.Identical : ImportState.Different;
    }

    /// <param name="chosen">Что делать с каждым выбранным подключением; не выбранные не передаются.</param>
    public static ConnectionImportResult ImportConnections(
        IEnumerable<(SharedConnection Connection, ImportAction Action)> chosen,
        ConnectionStore store)
    {
        var names = new Dictionary<string, MappedConnection>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        int added = 0, updated = 0;
        foreach (var (shared, action) in chosen)
        {
            if (action == ImportAction.Skip)
                continue;

            var local = Find(store.GetAll(), shared.Name);
            var update = action == ImportAction.Update && local is not null;
            var profile = update ? local!.Clone() : new DbConnectionProfile();
            // Сервер сменился — прежние логин и пароль не должны уйти на новый адрес.
            var moved = update && (!string.Equals(profile.Server.Trim(), shared.Server.Trim(), StringComparison.OrdinalIgnoreCase)
                                   || profile.Port != shared.Port);
            var retargeted = moved || update && !string.Equals(profile.Database, shared.Database, StringComparison.OrdinalIgnoreCase);

            profile.Name = update ? profile.Name : store.MakeUniqueName(shared.Name);
            profile.Provider = shared.Provider;
            profile.Server = shared.Server;
            profile.Port = shared.Port;
            profile.Database = shared.Database;
            profile.AuthMode = shared.AuthMode;
            profile.Encrypt = shared.Encrypt;
            profile.TrustServerCertificate = shared.TrustServerCertificate;
            profile.ReadOnlyIntent = shared.ReadOnlyIntent;
            profile.ConnectTimeoutSeconds = shared.ConnectTimeoutSeconds;
            profile.CommandTimeoutSeconds = shared.CommandTimeoutSeconds;
            profile.ExtraParameters = CleanExtra(shared.ExtraParameters);
            profile.Group = shared.Group;
            if (moved)
                profile.UserName = string.Empty;
            if (retargeted)
                profile.AllowDataChanges = false;

            try
            {
                store.Save(profile, moved ? string.Empty : null);
                names[shared.Name] = new MappedConnection(profile.Id, profile.Name);
                _ = update ? updated++ : added++;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                errors.Add($"«{shared.Name}»: {ex.Message}");
            }
        }

        return new ConnectionImportResult(names, added, updated, errors);
    }

    /// <summary>Добавляет выбранные регионы; регион с тем же кодом заменяется.</summary>
    /// <param name="names">Под какими именами импортированы подключения из того же файла.</param>
    public static void ImportRegions(
        IReadOnlyList<SharedRegion> chosen,
        RegionStore store,
        IReadOnlyList<DbConnectionProfile> connections,
        IReadOnlyDictionary<string, MappedConnection> names)
    {
        var regions = store.GetAll().ToList();
        foreach (var shared in chosen)
        {
            var connection = names.TryGetValue(shared.ConnectionName, out var mapped)
                ? mapped
                : Find(connections, shared.ConnectionName) is { } local
                    ? new MappedConnection(local.Id, local.Name)
                    : new MappedConnection(null, shared.ConnectionName);
            regions.RemoveAll(r => string.Equals(r.Code, shared.Code, StringComparison.OrdinalIgnoreCase));
            regions.Add(new Region
            {
                Code = shared.Code,
                Name = shared.Name,
                ConnectionId = connection.Id,
                ConnectionName = connection.Name
            });
        }

        store.Save(regions);
    }

    /// <summary>Выбранные алиасы и сокращения поверх своих: совпадающие по таблице или слову заменяются.</summary>
    public static CompletionAliases Merge(CompletionAliases mine, IEnumerable<TableAlias> tables, IEnumerable<SqlSnippet> snippets)
    {
        var result = new CompletionAliases { AutoAlias = mine.AutoAlias, Tables = mine.Tables.ToList(), Snippets = mine.Snippets.ToList() };
        foreach (var alias in tables)
        {
            result.Tables.RemoveAll(t => string.Equals(t.Table, alias.Table, StringComparison.OrdinalIgnoreCase));
            result.Tables.Add(alias);
        }

        foreach (var snippet in snippets)
        {
            result.Snippets.RemoveAll(s => string.Equals(s.Shortcut, snippet.Shortcut, StringComparison.OrdinalIgnoreCase));
            result.Snippets.Add(snippet);
        }

        return result;
    }

    private static DbConnectionProfile? Find(IReadOnlyList<DbConnectionProfile> connections, string name) =>
        connections.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
}

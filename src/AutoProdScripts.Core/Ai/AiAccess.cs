using AutoProdScripts.Core.Connections;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Ai;

/// <summary>Отказ. Текст безопасен: его видит модель, поэтому адресов, логинов и чужих имён в нём нет.</summary>
public sealed class AiDeniedException(string message) : Exception(message);

/// <summary>Проверенное разрешение на базу одного подключения.</summary>
/// <param name="Database">Имя базы в написании из политики.</param>
public sealed record AiGrant(DbConnectionProfile Profile, AiConnectionRule Rule, string Database);

/// <summary>
/// Единственное место, где решается, куда ИИ можно обращаться. Политика и подключения читаются заново
/// при каждом вызове, поэтому отзыв разрешения и смена адреса действуют сразу.
/// </summary>
public sealed class AiAccess
{
    private readonly AiPolicyStore _policies;
    private readonly Func<ConnectionStore> _connections;

    /// <param name="connections">Обычно <see cref="ConnectionStore.OpenReadOnly"/>.</param>
    public AiAccess(AiPolicyStore policies, Func<ConnectionStore> connections)
    {
        _policies = policies;
        _connections = connections;
    }

    public AiAccessSnapshot Load()
    {
        var policy = _policies.Load();
        if (policy.Error is not null)
            return new AiAccessSnapshot(policy.Policy, null, policy.Error);
        try
        {
            return new AiAccessSnapshot(policy.Policy, _connections(), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return new AiAccessSnapshot(policy.Policy, null, "Список подключений не читается: доступ закрыт.");
        }
    }
}

/// <summary>Политика и подключения на момент одного вызова.</summary>
public sealed class AiAccessSnapshot
{
    private readonly AiPolicy _policy;
    private readonly ConnectionStore? _store;
    private readonly string? _error;

    internal AiAccessSnapshot(AiPolicy policy, ConnectionStore? store, string? error)
    {
        _policy = policy;
        _store = store;
        _error = error;
    }

    public long PolicyVersion => _policy.Version;

    public AiLimits Limits => _policy.Limits;

    /// <summary>Имена подключений, к которым сейчас есть доступ.</summary>
    public IReadOnlyList<string> ConnectionNames() =>
        Allowed().Where(a => IsSameServer(a.Profile, a.Rule)).Select(a => a.Profile.Name).ToList();

    public (DbConnectionProfile Profile, AiConnectionRule Rule) Connection(string name)
    {
        // Запрещённое и несуществующее неотличимы: иначе по ответу можно узнать чужие имена.
        var found = Allowed().FirstOrDefault(a => string.Equals(a.Profile.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (found.Rule is null)
            throw new AiDeniedException("Подключение не найдено или не разрешено.");
        if (!IsSameServer(found.Profile, found.Rule))
            throw new AiDeniedException("Адрес подключения изменился: нужно новое разрешение пользователя.");
        return found;
    }

    public AiGrant Database(string connection, string database)
    {
        var (profile, rule) = Connection(connection);
        var allowed = rule.Databases.FirstOrDefault(d => string.Equals(d, database?.Trim(), StringComparison.OrdinalIgnoreCase))
                      ?? throw new AiDeniedException("База не найдена или не разрешена.");
        return new AiGrant(profile, rule, allowed);
    }

    /// <summary>Строка подключения с паролем: только для открытия соединения, наружу не отдавать.</summary>
    public string ConnectionString(AiGrant grant, AiCallContext context)
    {
        var password = grant.Profile.AuthMode == DbAuthMode.SqlLogin ? _store!.LoadPassword(grant.Profile.Id) : null;
        return Build(grant, context, password);
    }

    /// <summary>То же без пароля — чтобы отличать одно подключение от другого в памяти.</summary>
    internal static string Build(AiGrant grant, AiCallContext context, string? password)
    {
        var profile = grant.Profile.Clone();
        profile.Database = grant.Database;
        return new SqlConnectionStringBuilder(ConnectionStringFactory.Build(profile, password))
        {
            ApplicationName = context.ApplicationName
        }.ConnectionString;
    }

    private IEnumerable<(DbConnectionProfile Profile, AiConnectionRule Rule)> Allowed()
    {
        if (_error is not null)
            throw new AiDeniedException(_error);
        return _store!.GetAll().Join(_policy.Connections, p => p.Id, r => r.ConnectionId, (p, r) => (p, r));
    }

    private static bool IsSameServer(DbConnectionProfile profile, AiConnectionRule rule)
    {
        try
        {
            return AiServerFingerprint.Of(profile) == rule.ServerFingerprint;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            // Подключение заполнено неверно: проверить адрес нельзя — доступа нет.
            return false;
        }
    }
}

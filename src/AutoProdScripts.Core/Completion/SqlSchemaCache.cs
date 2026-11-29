using System.Collections.Concurrent;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Completion;

/// <summary>
/// Схема одной базы для подсказок. Объекты загружаются один раз, колонки — по требованию.
/// Запросы — только каталожные SELECT провайдера (<see cref="IDbMetadataProvider"/>).
/// </summary>
public sealed class SqlSchemaCache : ISqlSchema
{
    /// <summary>Колонок за один раз: подсказка не должна ждать десятки запросов.</summary>
    public const int MaxColumnLoads = 8;

    private static readonly DbObjectKind[] Kinds =
    [
        DbObjectKind.Table, DbObjectKind.View, DbObjectKind.Synonym, DbObjectKind.Function, DbObjectKind.Procedure
    ];

    private readonly IDbMetadataProvider _provider;
    private readonly Func<string> _connectionString;
    private readonly ConcurrentDictionary<string, IReadOnlyList<DbColumnInfo>> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private Task? _loading;
    private volatile IReadOnlyList<DbObjectInfo> _objects = [];
    private volatile IReadOnlyList<string> _databases = [];

    /// <param name="connectionString">Вызывается при загрузке: пароль берётся только тогда.</param>
    public SqlSchemaCache(IDbMetadataProvider provider, Func<string> connectionString)
    {
        _provider = provider;
        _connectionString = connectionString;
    }

    public IReadOnlyList<string> Databases => _databases;

    public IReadOnlyList<DbObjectInfo> Objects => _objects;

    private volatile IReadOnlyList<DbForeignKey>? _foreignKeys;

    public IReadOnlyList<DbForeignKey>? ForeignKeys => _foreignKeys;

    /// <summary>Загрузить внешние ключи, если ещё не загружены: нужны только для соединений.</summary>
    public Task LoadForeignKeysAsync() => Task.Run(async () =>
    {
        _foreignKeys ??= await _provider.GetForeignKeysAsync(_connectionString(), default).ConfigureAwait(false);
    });

    /// <summary>Объекты загружены.</summary>
    public bool IsLoaded { get; private set; }

    /// <summary>Последняя ошибка загрузки (без пароля: текст исключения клиента SQL).</summary>
    public string? Error { get; private set; }

    public IReadOnlyList<DbColumnInfo>? ColumnsOf(DbObjectInfo item) =>
        _columns.TryGetValue(Key(item), out var columns) ? columns : null;

    /// <summary>Загрузить объекты, если ещё не загружены. После ошибки следующий вызов пробует снова.</summary>
    public Task EnsureLoadedAsync()
    {
        lock (_gate)
        {
            if (_loading is { IsFaulted: false, IsCanceled: false })
                return _loading;
            return _loading = Task.Run(LoadAsync);
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            var connectionString = _connectionString();
            var objects = new List<DbObjectInfo>();
            foreach (var kind in Kinds)
                objects.AddRange(await _provider.GetObjectsAsync(connectionString, kind, default).ConfigureAwait(false));
            _objects = objects;

            try
            {
                var databases = await _provider.GetDatabasesAsync(connectionString, default).ConfigureAwait(false);
                _databases = databases.Where(d => d.IsAvailable && !d.IsSystem).Select(d => d.Name).ToList();
            }
            catch (Exception)
            {
                // Список баз нужен только после USE — без него подсказки остаются.
            }

            IsLoaded = true;
            Error = null;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            throw;
        }
    }

    /// <summary>Загрузить колонки объектов, которых ещё нет (не больше <see cref="MaxColumnLoads"/>).</summary>
    public Task LoadColumnsAsync(IEnumerable<DbObjectInfo> items) => Task.Run(async () =>
    {
        var connectionString = _connectionString();
        foreach (var item in items.Where(i => ColumnsOf(i) is null).Take(MaxColumnLoads))
        {
            try
            {
                _columns[Key(item)] = await _provider.GetColumnsAsync(connectionString, item, default).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Нет прав или объект удалён: не спрашиваем снова при каждом нажатии.
                _columns[Key(item)] = [];
            }
        }
    });

    private static string Key(DbObjectInfo item) => $"{item.Schema}.{item.Name}";
}

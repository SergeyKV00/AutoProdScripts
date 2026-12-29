using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Explorer;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Ai;

/// <summary>
/// Инструменты ИИ: только структура баз, без данных. Каждый вызов проверяется по политике и пишется в историю.
/// Отказы и ошибки возвращаются в ответе; исключение — только отмена.
/// </summary>
public interface IAiToolService
{
    Task<AiToolResult<IReadOnlyList<string>>> ListConnectionsAsync(AiCallContext context, CancellationToken cancellationToken);

    Task<AiToolResult<IReadOnlyList<string>>> ListDatabasesAsync(
        AiCallContext context, string connection, CancellationToken cancellationToken);

    Task<AiToolResult<IReadOnlyList<AiObject>>> SearchObjectsAsync(
        AiCallContext context, string connection, string database, string? namePart, AiObjectType? type, int limit,
        CancellationToken cancellationToken);

    Task<AiToolResult<AiTable>> DescribeTableAsync(
        AiCallContext context, string connection, string database, string schema, string name, CancellationToken cancellationToken);

    /// <param name="table">Имя таблицы или «схема.таблица».</param>
    Task<AiToolResult<AiRelationships>> GetRelationshipsAsync(
        AiCallContext context, string connection, string database, string table, CancellationToken cancellationToken);

    Task<AiToolResult<AiDefinition>> GetDefinitionAsync(
        AiCallContext context, string connection, string database, string schema, string name, CancellationToken cancellationToken);
}

public sealed class AiToolService : IAiToolService
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 500;

    /// <summary>Предел длины имени в SQL Server.</summary>
    private const int MaxName = 128;

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    private readonly AiAccess _access;
    private readonly AiHistoryStore _history;
    private readonly Func<DbProvider, IDbMetadataProvider> _metadata;
    private readonly AiRateLimitStore _usage;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (SqlSchemaCache Schema, long Created)> _schemas = new();

    /// <param name="usage">Общий с <see cref="AiQueryService"/>: объём ответов считается вместе.</param>
    public AiToolService(AiAccess access, AiHistoryStore history,
        Func<DbProvider, IDbMetadataProvider>? metadata = null, TimeProvider? time = null, AiRateLimitStore? usage = null)
    {
        _access = access;
        _history = history;
        _metadata = metadata ?? DbMetadata.For;
        _time = time ?? TimeProvider.System;
        _usage = usage ?? new AiRateLimitStore(history);
    }

    private sealed record Output<T>(T Data, int Rows, bool Truncated);

    private sealed record Target(AiGrant Grant, AiCallContext Context, AiAccessSnapshot Access, IDbMetadataProvider Metadata)
    {
        public string ConnectionString => Access.ConnectionString(Grant, Context);
    }

    public Task<AiToolResult<IReadOnlyList<string>>> ListConnectionsAsync(AiCallContext context, CancellationToken cancellationToken) =>
        RunAsync(context, "list_connections", null, null, null, (access, _) => Task.FromResult(List(access.ConnectionNames())),
            cancellationToken);

    public Task<AiToolResult<IReadOnlyList<string>>> ListDatabasesAsync(
        AiCallContext context, string connection, CancellationToken cancellationToken) =>
        // Из политики, без обращения к серверу: чужие базы не должны даже считаться.
        RunAsync(context, "list_databases", connection, null, null,
            (access, _) => Task.FromResult(List(access.Connection(connection).Rule.Databases)), cancellationToken);

    public Task<AiToolResult<IReadOnlyList<AiObject>>> SearchObjectsAsync(
        AiCallContext context, string connection, string database, string? namePart, AiObjectType? type, int limit,
        CancellationToken cancellationToken) =>
        RunAsync(context, "search_objects", connection, database, namePart, async (access, token) =>
        {
            var target = TargetOf(access, context, connection, database);
            var part = namePart?.Trim() ?? string.Empty;
            // «схема.часть имени».
            if (part.Length > 2 * MaxName + 1)
                throw new AiDeniedException("Слишком длинное имя.");
            DbObjectKind? kind = type is { } t ? AiNames.KindOf(t) : null;

            var schema = SchemaOf(target);
            await schema.EnsureLoadedAsync().WaitAsync(token).ConfigureAwait(false);
            var found = schema.Objects
                .Where(o => !o.IsSystem && (kind is null || o.Kind == kind)
                                        && o.DisplayName.Contains(part, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var budget = new AiJson.Budget();
            var shown = budget.Fit(found.Take(Math.Clamp(limit, 1, MaxLimit))
                .Select(o => new AiObject(o.Schema ?? string.Empty, o.Name, AiNames.Of(o.Kind))));
            return new Output<IReadOnlyList<AiObject>>(shown, shown.Count, shown.Count < found.Count);
        }, cancellationToken);

    public Task<AiToolResult<AiTable>> DescribeTableAsync(
        AiCallContext context, string connection, string database, string schema, string name, CancellationToken cancellationToken) =>
        RunAsync(context, "describe_table", connection, database, null, async (access, token) =>
        {
            var target = TargetOf(access, context, connection, database);
            var item = await FindAsync(target, schema, name, token).ConfigureAwait(false);
            if (item.Kind is not (DbObjectKind.Table or DbObjectKind.View))
                throw new AiDeniedException("Это не таблица и не представление.");

            var columns = await target.Metadata.GetColumnsAsync(target.ConnectionString, item, token).ConfigureAwait(false);
            var keys = item.Kind == DbObjectKind.Table
                ? await target.Metadata.GetChildrenAsync(target.ConnectionString, item, DbObjectKind.Key, token).ConfigureAwait(false)
                : [];

            var categories = await CategoriesAsync(target, item, columns, token).ConfigureAwait(false);

            var budget = new AiJson.Budget();
            var table = new AiTable(item.Schema ?? string.Empty, item.Name, AiNames.Of(item.Kind),
                budget.Fit(columns.Select((c, i) => new AiColumn(c.Name, c.Type, c.IsNullable, c.IsKey, categories[i]))),
                budget.Fit(keys.Select(k => new AiKey(k.Name, k.Detail ?? string.Empty))));
            return new Output<AiTable>(table, table.Columns.Count, budget.Truncated);
        }, cancellationToken);

    public Task<AiToolResult<AiRelationships>> GetRelationshipsAsync(
        AiCallContext context, string connection, string database, string table, CancellationToken cancellationToken) =>
        RunAsync(context, "get_relationships", connection, database, null, async (access, token) =>
        {
            var target = TargetOf(access, context, connection, database);
            // База задаётся только своим параметром, поэтому частей имени не больше двух.
            var (schemaName, name) = SqlGenerator.ParseName(table ?? string.Empty) switch
            {
                [var single] => ((string?)null, single),
                [var first, var second] => (first, second),
                _ => throw new AiDeniedException("Укажите таблицу как «имя» или «схема.имя».")
            };
            var item = await FindAsync(target, schemaName, name, token).ConfigureAwait(false);

            var schema = SchemaOf(target);
            await schema.LoadForeignKeysAsync().WaitAsync(token).ConfigureAwait(false);
            // Имена взяты из каталога, поэтому сравнение точное: база может различать регистр.
            var related = (schema.ForeignKeys ?? []).Where(k =>
                (k.Schema == item.Schema && k.Table == item.Name)
                || (k.ReferencedSchema == item.Schema && k.ReferencedTable == item.Name));

            var budget = new AiJson.Budget();
            var shown = budget.Fit(related.Select(k => new AiRelationship(
                k.Schema, k.Table, k.Columns, k.ReferencedSchema, k.ReferencedTable, k.ReferencedColumns)));
            return new Output<AiRelationships>(
                new AiRelationships(item.Schema ?? string.Empty, item.Name, shown), shown.Count, budget.Truncated);
        }, cancellationToken);

    public Task<AiToolResult<AiDefinition>> GetDefinitionAsync(
        AiCallContext context, string connection, string database, string schema, string name, CancellationToken cancellationToken) =>
        RunAsync(context, "get_definition", connection, database, null, async (access, token) =>
        {
            var target = TargetOf(access, context, connection, database);
            if (!target.Grant.Rule.AllowObjectDefinitions)
                throw new AiDeniedException("Чтение определений для этого подключения не разрешено.");
            var item = await FindAsync(target, schema, name, token).ConfigureAwait(false);
            var definition = await new AiDefinitionReader(target.Metadata)
                .ReadAsync(target.ConnectionString, item, token).ConfigureAwait(false);
            return new Output<AiDefinition>(definition, 1, definition.Truncated);
        }, cancellationToken);

    private static Output<IReadOnlyList<string>> List(IEnumerable<string> names)
    {
        var budget = new AiJson.Budget();
        var shown = budget.Fit(names);
        return new Output<IReadOnlyList<string>>(shown, shown.Count, budget.Truncated);
    }

    private Target TargetOf(AiAccessSnapshot access, AiCallContext context, string connection, string database)
    {
        var grant = access.Database(connection, database);
        return new Target(grant, context, access, _metadata(grant.Profile.Provider));
    }

    private async Task<IReadOnlyList<AiColumnCategory>> CategoriesAsync(
        Target target, DbObjectInfo item, IReadOnlyList<DbColumnInfo> columns, CancellationToken cancellationToken)
    {
        var database = target.Grant.Database;
        IReadOnlyList<SourceColumn> known = [];
        if (item.Kind == DbObjectKind.View)
        {
            var reader = new ColumnOriginReader(
                name => target.Access.ConnectionString(target.Grant with { Database = name }, target.Context), target.Grant.Rule.Databases);
            try
            {
                known = (await reader.ObjectAsync(database, new ObjectReference(null, null, item.Schema, item.Name), cancellationToken)
                    .ConfigureAwait(false)).Columns;
            }
            catch (AiQueryRejectedException)
            {
                // Источники неизвестны — колонки представления останутся неопределёнными.
            }
        }

        var classifier = new ColumnClassifier(target.Grant.Rule, _history.LearnedColumns(target.Grant.Profile.Id));
        return columns.Select(c =>
        {
            var declared = new ColumnOrigin(database, item.Schema ?? string.Empty, item.Name, c.Name);
            var source = item.Kind == DbObjectKind.Table
                ? new SourceColumn(c.Type, declared, declared, c.IsComputed)
                : known.FirstOrDefault(k => k.Declared.Column == c.Name) ?? new SourceColumn(c.Type, declared, null);
            return classifier.Classify(source).Category;
        }).ToList();
    }

    private static async Task<DbObjectInfo> FindAsync(Target target, string? schema, string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxName || schema is { Length: 0 or > MaxName })
            throw new AiDeniedException("Имя объекта указано неверно.");
        return await target.Metadata.FindObjectAsync(target.ConnectionString, schema, name, cancellationToken).ConfigureAwait(false)
               ?? throw new AiDeniedException("Объект не найден.");
    }

    /// <summary>Список объектов и внешние ключи базы; через 10 минут читаются заново.</summary>
    private SqlSchemaCache SchemaOf(Target target)
    {
        var now = _time.GetTimestamp();
        foreach (var (old, entry) in _schemas)
        {
            if (_time.GetElapsedTime(entry.Created, now) >= CacheLifetime)
                _schemas.TryRemove(new(old, entry));
        }

        // Ключ включает адрес, вход и источник; пароля в нём нет.
        var key = target.Grant.Profile.Id.ToString("N") + AiAccessSnapshot.Build(target.Grant, target.Context, null);
        return _schemas.GetOrAdd(key, _ => (new SqlSchemaCache(target.Metadata, () => target.ConnectionString), now)).Schema;
    }

    private Task<AiToolResult<T>> RunAsync<T>(AiCallContext context, string tool, string? connection, string? database, string? search,
        Func<AiAccessSnapshot, CancellationToken, Task<Output<T>>> body, CancellationToken cancellationToken) where T : class =>
        // Файлы и SQLite читаются синхронно — вызвавший поток (интерфейс) ждать не должен.
        Task.Run(() => RunCoreAsync(context, tool, connection, database, search, body, cancellationToken), cancellationToken);

    private async Task<AiToolResult<T>> RunCoreAsync<T>(
        AiCallContext context, string tool, string? connection, string? database, string? search,
        Func<AiAccessSnapshot, CancellationToken, Task<Output<T>>> body, CancellationToken cancellationToken) where T : class
    {
        var watch = Stopwatch.StartNew();
        var access = _access.Load();
        long record;
        try
        {
            var (id, allowedDatabase) = Allowed(access, connection, database);
            record = _history.Begin(context, new AiCallStart(tool, access.PolicyVersion, id, allowedDatabase, search));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AiToolResult<T>(AiCallStatus.Denied, null, Error: "Вызов отклонён: не удалось записать его в историю.");
        }

        AiToolResult<T> Finish(AiToolResult<T> result, int? rows)
        {
            try
            {
                _history.Complete(record, new AiCallEnd(
                    result.Status, rows, result.Truncated, watch.ElapsedMilliseconds, result.ErrorNumber) { Code = result.Code });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Начало вызова уже записано; без итога он останется в истории незавершённым.
            }

            return result;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_usage.RemainingBytes(context, access.Limits) == 0)
                return Finish(OutOfBytes<T>(), null);
            var output = await body(access, cancellationToken).ConfigureAwait(false);
            var answer = new AiToolResult<T>(AiCallStatus.Ok, output.Data, output.Truncated);
            return _usage.TryAddBytes(context, JsonSerializer.SerializeToUtf8Bytes(answer).Length, access.Limits)
                ? Finish(answer, output.Rows)
                : Finish(OutOfBytes<T>(), null);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            Finish(new AiToolResult<T>(AiCallStatus.Cancelled, null), null);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (AiDeniedException ex)
        {
            return Finish(new AiToolResult<T>(AiCallStatus.Denied, null, Error: ex.Message), null);
        }
        catch (SqlException ex)
        {
            return Finish(new AiToolResult<T>(AiCallStatus.Error, null, Error: AiErrorText.Describe(ex.Number), ErrorNumber: ex.Number), null);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Текст исключения может содержать адрес или имя входа.
            return Finish(new AiToolResult<T>(AiCallStatus.Error, null, Error: "Не удалось выполнить вызов."), null);
        }
    }

    private static AiToolResult<T> OutOfBytes<T>() where T : class =>
        new(AiCallStatus.Denied, null, Error: "Исчерпан объём ответов за сессию.") { Code = AiRateLimitStore.BytesLimit };

    /// <summary>Что из названного моделью можно записать: только то, что есть в политике.</summary>
    internal static (Guid? Connection, string? Database) Allowed(AiAccessSnapshot access, string? connection, string? database)
    {
        if (connection is null)
            return (null, null);
        Guid? id = null;
        try
        {
            id = access.Connection(connection).Profile.Id;
            return (id, database is null ? null : access.Database(connection, database).Database);
        }
        catch (AiDeniedException)
        {
            return (id, null);
        }
    }
}

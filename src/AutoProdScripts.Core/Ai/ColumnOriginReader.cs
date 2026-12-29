using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Explorer;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <summary>Имя таблицы или представления из запроса; null — часть не указана.</summary>
internal sealed record ObjectReference(string? Server, string? Database, string? Schema, string Name)
{
    public static ObjectReference From(SchemaObjectName name)
    {
        // «база..таблица»: схема пропущена.
        static string? Part(Identifier? part) => string.IsNullOrEmpty(part?.Value) ? null : part.Value;
        return new ObjectReference(name.ServerIdentifier?.Value, Part(name.DatabaseIdentifier), Part(name.SchemaIdentifier), name.BaseIdentifier.Value);
    }
}

/// <param name="UnlistedColumns">Скрытые колонки: SELECT * их не показывает, но по имени они доступны.</param>
internal sealed record SourceObject(
    string Database, string Schema, string Name, bool IsView,
    IReadOnlyList<SourceColumn> Columns, IReadOnlyList<string> UnlistedColumns);

/// <summary>Колонка результата по данным SQL Server.</summary>
/// <param name="Source">null — сервер источник не сообщил.</param>
internal sealed record DescribedColumn(string? Name, SourceColumn? Source);

/// <summary>Запрос отклонён. Значений и сообщений сервера здесь нет.</summary>
internal sealed class AiQueryRejectedException(string rule, string? column = null) : Exception(rule)
{
    /// <summary>Номер ошибки SQL Server, если отказал он.</summary>
    public int? ErrorNumber { get; init; }

    /// <summary>Имя из запроса, на которое указал сервер.</summary>
    public string? Name { get; init; }

    public string Rule { get; } = rule;
    public string? Column { get; } = column;
}

/// <summary>
/// Спрашивает у SQL Server, из каких таблиц берутся колонки. Сам запрос не выполняется:
/// его текст уходит параметром в sys.dm_exec_describe_first_result_set.
/// </summary>
/// <param name="connectionString">Строка подключения к одной из разрешённых баз.</param>
internal sealed class ColumnOriginReader(Func<string, string> connectionString, IReadOnlyCollection<string> databases)
{
    private const int TimeoutSeconds = 30;

    private readonly Dictionary<ColumnOrigin, bool> _tables = new();

    private const string DescribeSql = """
        SELECT column_ordinal, name, system_type_name, source_server, source_database, source_schema, source_table,
               source_column, is_computed_column, error_number, error_message
        FROM sys.dm_exec_describe_first_result_set(@tsql, @params, 1)
        WHERE is_hidden = 0 OR error_number IS NOT NULL
        ORDER BY column_ordinal
        """;

    private const string FindSql = """
        SELECT s.name, o.name, RTRIM(o.type), o.is_ms_shipped, COALESCE(t.is_external, 0), sn.base_object_name
        FROM sys.objects AS o
        JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        LEFT JOIN sys.tables AS t ON t.object_id = o.object_id
        LEFT JOIN sys.synonyms AS sn ON sn.object_id = o.object_id
        WHERE o.object_id = OBJECT_ID(@name);
        SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@name) ORDER BY column_id;
        """;

    /// <summary>Найти таблицу или представление, раскрыв синоним, и узнать происхождение колонок.</summary>
    public async Task<SourceObject> ObjectAsync(string currentDatabase, ObjectReference reference, CancellationToken cancellationToken)
    {
        var database = CheckName(currentDatabase, reference);
        var found = await FindAsync(database, reference.Schema, reference.Name, cancellationToken).ConfigureAwait(false);
        if (found.Type == "SN")
        {
            var target = Parse(found.Synonym);
            database = CheckName(database, target);
            found = await FindAsync(database, target.Schema, target.Name, cancellationToken).ConfigureAwait(false);
        }

        if (found.Type is not ("U" or "V") || found.External)
            throw new AiQueryRejectedException("object_type");

        var described = await DescribeAsync(database,
            "SELECT * FROM " + SqlGenerator.FullName(found.Schema, found.Name), [], cancellationToken).ConfigureAwait(false);
        var isView = found.Type == "V";
        var columns = described.Select(c =>
        {
            var declared = new ColumnOrigin(database, found.Schema, found.Name, c.Name ?? string.Empty);
            return c.Source is { } source ? source with { Declared = declared } : new SourceColumn(c.Type, declared, null);
        }).ToList();
        return new SourceObject(database, found.Schema, found.Name, isView, columns,
            found.Columns.Where(n => !columns.Any(c => c.Declared.Column == n)).ToList());
    }

    /// <summary>Колонки результата запроса; источник — только колонка обычной таблицы.</summary>
    public async Task<IReadOnlyList<DescribedColumn>> QueryAsync(
        string database, string sql, IReadOnlyList<SqlParameterValue> parameters, CancellationToken cancellationToken) =>
        (await DescribeAsync(database, sql, parameters, cancellationToken).ConfigureAwait(false))
        .Select(c => new DescribedColumn(c.Name, c.Source)).ToList();

    /// <summary>Имя из синонима вместе с сервером: по нему решается, что данные чужие.</summary>
    private static ObjectReference Parse(string? text)
    {
        var name = new TSql170Parser(initialQuotedIdentifiers: true).ParseSchemaObjectName(new StringReader(text ?? string.Empty), out var errors);
        if (errors.Count > 0 || name?.BaseIdentifier is null)
            throw new AiQueryRejectedException("object");
        return ObjectReference.From(name);
    }

    /// <summary>
    /// Различает ли сервер имена так же, как разбор запроса. Сортировка базы может считать одинаковыми имена
    /// разной ширины или разными — имена в разном регистре: тогда разбор связал бы имя не с той колонкой.
    /// </summary>
    /// <param name="used">Имена из запроса.</param>
    /// <param name="existing">Имена колонок таблиц.</param>
    public async Task CheckNamesAsync(
        string database, IEnumerable<string> used, IEnumerable<string> existing, CancellationToken cancellationToken)
    {
        var own = used.ToHashSet(StringComparer.Ordinal);
        var names = own.Union(existing, StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            return;
        // У SQL Server не больше 2100 параметров.
        if (names.Count > 2000)
            throw new AiQueryRejectedException("too_many_names");
        var sql = "SELECT v.i, DENSE_RANK() OVER (ORDER BY v.name COLLATE DATABASE_DEFAULT) FROM (VALUES "
                  + string.Join(", ", names.Select((_, i) => $"({i}, @n{i})")) + ") AS v (i, name)";
        var sets = await RunAsync(database, sql,
            names.Select((n, i) => new SqlParameterValue("@n" + i, SqlParameterKind.NVarChar, n)).ToList(), cancellationToken)
            .ConfigureAwait(false);
        var ranked = sets[0].Rows.Select(r => (Name: names[(int)r[0]!], Rank: (long)r[1]!)).ToList();
        bool Differs(IEnumerable<IEnumerable<string>> groups, Func<IReadOnlyList<string>, bool> split) =>
            groups.Select(g => g.ToList()).Any(g => g.Any(own.Contains) && split(g));
        var ranks = ranked.ToDictionary(r => r.Name, r => r.Rank, StringComparer.Ordinal);
        if (Differs(ranked.GroupBy(r => r.Rank, r => r.Name), g => g.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            || Differs(names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase), g => g.Select(n => ranks[n]).Distinct().Count() > 1))
            throw new AiQueryRejectedException("similar_names");
    }

    private string CheckName(string currentDatabase, ObjectReference reference)
    {
        if (reference.Server is not null)
            throw new AiQueryRejectedException("linked_server");
        var database = Allowed(reference.Database ?? currentDatabase) ?? throw new AiQueryRejectedException("database");
        if (reference.Name.StartsWith('#'))
            throw new AiQueryRejectedException("temp_table");
        if (reference.Schema is { } schema && (Same(schema, "sys") || Same(schema, "INFORMATION_SCHEMA")))
            throw new AiQueryRejectedException("system_object");
        return database;
    }

    private string? Allowed(string database) => databases.FirstOrDefault(d => Same(d, database));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed record Found(
        string Schema, string Name, string Type, bool External, string? Synonym, IReadOnlyList<string> Columns);

    private async Task<Found> FindAsync(string database, string? schema, string name, CancellationToken cancellationToken)
    {
        var fullName = schema is null ? SqlGenerator.Quote(name) : SqlGenerator.FullName(schema, name);
        var sets = await RunAsync(database, FindSql, [new("@name", SqlParameterKind.NVarChar, fullName)], cancellationToken)
            .ConfigureAwait(false);
        // Системные объекты в sys.objects не видны или помечены.
        if (sets is not [{ Rows: [var row] }, var columns] || row[3] is not false)
            throw new AiQueryRejectedException("object");
        return new Found((string)row[0]!, (string)row[1]!, (string)row[2]!, Convert.ToInt32(row[4]) != 0, row[5] as string,
            columns.Rows.Select(r => (string)r[0]!).ToList());
    }

    private sealed record Described(string? Name, string Type, SourceColumn? Source);

    private async Task<IReadOnlyList<Described>> DescribeAsync(
        string database, string sql, IReadOnlyList<SqlParameterValue> parameters, CancellationToken cancellationToken)
    {
        var declaration = string.Join(", ", parameters.Select(p => p.Name + " " + TypeOf(p.Kind)));
        var sets = await RunAsync(database, DescribeSql,
        [
            new("@tsql", SqlParameterKind.NVarChar, sql),
            new("@params", SqlParameterKind.NVarChar, declaration.Length == 0 ? null : declaration)
        ], cancellationToken).ConfigureAwait(false);
        var rows = sets[0].Rows;
        if (rows.Count == 0 || rows.Any(r => r[9] is not null))
        {
            // Причина — в первой строке; следующие лишь сообщают, что описать запрос не вышло.
            var number = rows.Select(r => r[9] as int?).FirstOrDefault(n => n is not null);
            var message = rows.Select(r => r[10] as string).FirstOrDefault(m => m is not null);
            throw new AiQueryRejectedException("describe")
            {
                ErrorNumber = number,
                Name = number is { } n ? AiErrorText.Name(n, message, sql) : null
            };
        }

        var result = new List<Described>();
        foreach (var row in rows)
        {
            var type = row[2] as string ?? string.Empty;
            result.Add(new Described(row[1] as string, type,
                await SourceAsync(database, row, type, cancellationToken).ConfigureAwait(false)));
        }

        return result;
    }

    private async Task<SourceColumn?> SourceAsync(string database, object?[] row, string type, CancellationToken cancellationToken)
    {
        if (row[6] is not string table || row[7] is not string column)
            return null;
        var origin = new ColumnOrigin(row[4] as string ?? database, row[5] as string ?? string.Empty, table, column);
        if (row[3] is not null || Allowed(origin.Database) is not { } allowed)
            return new SourceColumn(type, origin, null, Forbidden: true);

        // У представления с UNION сервер называет источником само представление: ветки не видны, источник неизвестен.
        var key = origin with { Column = string.Empty };
        if (!_tables.TryGetValue(key, out var isTable))
        {
            try
            {
                var found = await FindAsync(allowed, origin.Schema, table, cancellationToken).ConfigureAwait(false);
                isTable = found is { Type: "U", External: false };
            }
            catch (AiQueryRejectedException ex) when (ex.Rule == "object")
            {
                isTable = false;
            }

            _tables[key] = isTable;
        }

        return new SourceColumn(type, origin, isTable ? origin : null, Computed: row[8] is not false);
    }

    private async Task<IReadOnlyList<QueryResultSet>> RunAsync(
        string database, string sql, IReadOnlyList<SqlParameterValue> parameters, CancellationToken cancellationToken)
    {
        var result = await QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = connectionString(database),
            Sql = sql,
            Parameters = parameters,
            CommandTimeoutSeconds = TimeoutSeconds
        }, cancellationToken).ConfigureAwait(false);
        // Сообщение сервера может повторять текст запроса — наружу только номер.
        return result.Success ? result.ResultSets : throw new AiQueryRejectedException("server") { ErrorNumber = result.ErrorNumber ?? 0 };
    }

    private static string TypeOf(SqlParameterKind kind) => kind switch
    {
        SqlParameterKind.VarChar => "varchar(8000)",
        SqlParameterKind.Int => "int",
        SqlParameterKind.BigInt => "bigint",
        SqlParameterKind.Decimal => "decimal(38, 10)",
        SqlParameterKind.Bit => "bit",
        SqlParameterKind.Date => "date",
        SqlParameterKind.DateTime => "datetime",
        SqlParameterKind.Guid => "uniqueidentifier",
        _ => "nvarchar(4000)"
    };
}

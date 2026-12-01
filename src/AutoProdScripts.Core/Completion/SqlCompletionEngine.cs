using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Completion;

public enum SqlCompletionKind
{
    Keyword,
    Function,
    Schema,
    Table,
    View,
    TableFunction,
    Synonym,
    Procedure,
    Column,
    Alias,
    Database,
    Variable,
    TempTable,
    CommonTable,
    Snippet,
    Join
}

/// <param name="Text">Что показывается в списке и по чему фильтруется.</param>
/// <param name="Insert">Что вставляется вместо набранного слова.</param>
/// <param name="Priority">Больше — выше среди одинаково подходящих.</param>
/// <param name="Alias">Алиас таблицы, уже добавленный в <paramref name="Insert"/>.</param>
public sealed record SqlCompletionItem(
    string Text, string Insert, SqlCompletionKind Kind, string? Detail = null, int Priority = 0, string? Alias = null);

/// <summary>Схема базы для подсказок. Колонки загружаются по требованию.</summary>
public interface ISqlSchema
{
    IReadOnlyList<string> Databases { get; }

    /// <summary>Таблицы, представления, синонимы, функции и процедуры.</summary>
    IReadOnlyList<DbObjectInfo> Objects { get; }

    /// <returns>null — колонки ещё не загружены.</returns>
    IReadOnlyList<DbColumnInfo>? ColumnsOf(DbObjectInfo item);

    /// <summary>Внешние ключи базы; null — ещё не загружены.</summary>
    IReadOnlyList<DbForeignKey>? ForeignKeys => null;
}

/// <param name="MissingColumns">Объекты, колонки которых нужны, но ещё не загружены: загрузить и спросить снова.</param>
public sealed record SqlCompletionResult(IReadOnlyList<SqlCompletionItem> Items, IReadOnlyList<DbObjectInfo> MissingColumns);

/// <summary>Подбор подсказок по разобранному контексту и схеме базы (схемы может не быть).</summary>
public static class SqlCompletionEngine
{
    private const string DefaultSchema = "dbo";

    /// <param name="variables">Параметры, известные снаружи (например, общие параметры цепочки).</param>
    /// <param name="tempTables">#таблицы, известные снаружи (результаты предыдущих шагов цепочки).</param>
    /// <param name="aliases">Свои алиасы таблиц и сокращения пользователя.</param>
    public static SqlCompletionResult Suggest(
        SqlCompletionContext context,
        ISqlSchema? schema,
        IEnumerable<string>? variables = null,
        IEnumerable<string>? tempTables = null,
        CompletionAliases? aliases = null)
    {
        var items = new List<SqlCompletionItem>();
        var missing = new List<DbObjectInfo>();
        var objects = schema?.Objects ?? [];
        var q = context.Qualifier;

        switch (context.Expect)
        {
            case SqlExpect.None:
                break;

            case SqlExpect.Variable:
                items.AddRange(context.Variables.Concat(variables ?? [])
                    .Select(v => new SqlCompletionItem(v, v, SqlCompletionKind.Variable, "параметр")));
                break;

            case SqlExpect.TempTable:
                items.AddRange(TempTables(context, tempTables));
                break;

            case SqlExpect.Database:
                items.AddRange((schema?.Databases ?? []).Select(d =>
                    new SqlCompletionItem(d, SqlKeywords.QuoteIfNeeded(d), SqlCompletionKind.Database, "база")));
                break;

            case SqlExpect.Procedure:
                if (q.Count == 0)
                    items.AddRange(Schemas(objects));
                items.AddRange(objects
                    .Where(o => o.Kind == DbObjectKind.Procedure && InSchema(o, q))
                    .Select(o => ObjectItem(o, qualified: q.Count == 0)));
                break;

            case SqlExpect.Table:
                if (q.Count == 0)
                {
                    items.AddRange(Schemas(objects));
                    items.AddRange(context.CommonTables.Select(c =>
                        new SqlCompletionItem(c, SqlKeywords.QuoteIfNeeded(c), SqlCompletionKind.CommonTable, "CTE", 2)));
                    items.AddRange(TempTables(context, tempTables));
                }

                items.AddRange(objects
                    .Where(o => IsTableLike(o) && InSchema(o, q))
                    .Select(o => WithAlias(ObjectItem(o, qualified: q.Count == 0), o, context, aliases)));
                break;

            case SqlExpect.Expression:
                Expression(context, schema, objects, variables, items, missing);
                if (q.Count == 0 && !context.Prefix.StartsWith('['))
                    items.AddRange(Snippets(aliases));
                break;
        }

        var distinct = items
            .GroupBy(i => (i.Kind, i.Text.ToUpperInvariant()))
            .Select(g => g.First())
            .ToList();
        return new SqlCompletionResult(distinct, missing.Distinct().ToList());
    }

    private static SqlCompletionItem WithAlias(
        SqlCompletionItem item, DbObjectInfo o, SqlCompletionContext context, CompletionAliases? aliases)
    {
        // Табличной функции нужны скобки перед алиасом — ей алиас не дописываем.
        if (!context.CanAlias || o.Kind == DbObjectKind.Function || aliases is null)
            return item;

        // Свой алиас важнее; без него — первые буквы слов имени, если это не выключено.
        var wanted = aliases.AliasFor(o.Schema, o.Name)
                     ?? (aliases.AutoAlias ? SqlNames.Initials(SqlNames.Words(o.Name)) : null);
        if (wanted is null)
            return item;

        var alias = SqlNames.FreeAlias(wanted, context.UsedAliases ?? []);
        return item with { Insert = item.Insert + " " + alias, Detail = $"{item.Detail} → {alias}", Alias = alias };
    }

    private static IEnumerable<SqlCompletionItem> Snippets(CompletionAliases? aliases) =>
        (aliases?.Snippets ?? []).Select(s => new SqlCompletionItem(
            s.Shortcut,
            s.Text,
            SqlCompletionKind.Snippet,
            string.IsNullOrWhiteSpace(s.Description) ? s.Text.Trim().Split('\n')[0].Trim() : s.Description.Trim(),
            2));

    private static void Expression(
        SqlCompletionContext context,
        ISqlSchema? schema,
        IReadOnlyList<DbObjectInfo> objects,
        IEnumerable<string>? variables,
        List<SqlCompletionItem> items,
        List<DbObjectInfo> missing)
    {
        var q = context.Qualifier;
        if (q.Count >= 1)
        {
            // «p.» — алиас или имя таблицы из FROM; «dbo.T.» — таблица по полному имени; «dbo.» — объекты схемы.
            // Один алиас может встречаться в разных запросах текста: берём тот, чья таблица есть в базе,
            // а из таких — ближайший к курсору (последний перед ним в тексте).
            var reference = q.Count == 1
                ? Pick(context.Tables.Where(t => Same(t.Alias, q[0])).ToList(), objects)
                  ?? Pick(context.Tables.Where(t => t.Alias is null && Same(t.Name, q[0])).ToList(), objects)
                : null;
            var target = reference is not null
                ? Resolve(objects, reference.Schema, reference.Name)
                : q.Count >= 2 ? Resolve(objects, q[^2], q[^1]) : Resolve(objects, null, q[0]);

            if (target is not null)
            {
                AddColumns(target, schema, owner: null, items, missing);
                return;
            }

            if (q.Count == 1 && objects.Any(o => Same(o.Schema, q[0])))
            {
                items.AddRange(objects
                    .Where(o => Same(o.Schema, q[0]) && o.Kind != DbObjectKind.Procedure)
                    .Select(o => ObjectItem(o, qualified: false)));
            }

            return;
        }

        foreach (var reference in context.Tables)
        {
            if (Resolve(objects, reference.Schema, reference.Name) is { } table)
                AddColumns(table, schema, reference.Alias ?? reference.Name, items, missing);
            if (reference.Alias is { } alias)
                items.Add(new SqlCompletionItem(alias, SqlKeywords.QuoteIfNeeded(alias), SqlCompletionKind.Alias, reference.Name, 3));
        }

        items.AddRange(context.Variables.Concat(variables ?? [])
            .Select(v => new SqlCompletionItem(v, v, SqlCompletionKind.Variable, "параметр", 1)));
        items.AddRange(SqlKeywords.Suggested.Select(k => new SqlCompletionItem(k, k, SqlCompletionKind.Keyword)));
        items.AddRange(SqlKeywords.Functions.Select(f => new SqlCompletionItem(f, f, SqlCompletionKind.Function, "функция")));
        // Скалярные функции базы предлагаются со схемой: без неё SQL Server их не найдёт.
        items.AddRange(objects
            .Where(o => o.Kind == DbObjectKind.Function && !IsTableFunction(o))
            .Select(o => ObjectItem(o, qualified: true, alwaysSchema: true)));
    }

    private static SqlTableRef? Pick(List<SqlTableRef> candidates, IReadOnlyList<DbObjectInfo> objects) =>
        candidates.LastOrDefault(t => Resolve(objects, t.Schema, t.Name) is not null) ?? candidates.LastOrDefault();

    private static void AddColumns(DbObjectInfo table, ISqlSchema? schema, string? owner, List<SqlCompletionItem> items, List<DbObjectInfo> missing)
    {
        var columns = schema?.ColumnsOf(table);
        if (columns is null)
        {
            missing.Add(table);
            return;
        }

        items.AddRange(columns.Select(c => new SqlCompletionItem(
            c.Name,
            SqlKeywords.QuoteIfNeeded(c.Name),
            SqlCompletionKind.Column,
            owner is null ? c.Type : $"{owner} · {c.Type}",
            4)));
    }

    private static IEnumerable<SqlCompletionItem> TempTables(SqlCompletionContext context, IEnumerable<string>? extra) =>
        context.TempTables.Concat(extra ?? [])
            .Where(t => t.StartsWith('#'))
            .Select(t => new SqlCompletionItem(t, t, SqlCompletionKind.TempTable, "временная таблица", 2));

    private static IEnumerable<SqlCompletionItem> Schemas(IReadOnlyList<DbObjectInfo> objects) =>
        objects.Select(o => o.Schema).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(s => new SqlCompletionItem(s, SqlKeywords.QuoteIfNeeded(s), SqlCompletionKind.Schema, "схема", -1));

    /// <summary>Таблица из FROM по имени: со схемой — точно, без неё — сначала dbo.</summary>
    public static DbObjectInfo? Resolve(IReadOnlyList<DbObjectInfo> objects, string? schemaName, string name)
    {
        var candidates = objects.Where(o => IsTableLike(o) && Same(o.Name, name)
                                            && (schemaName is null || Same(o.Schema, schemaName))).ToList();
        return candidates.FirstOrDefault(o => Same(o.Schema, DefaultSchema)) ?? candidates.FirstOrDefault();
    }

    private static bool IsTableLike(DbObjectInfo o) =>
        o.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.Synonym
        || o.Kind == DbObjectKind.Function && IsTableFunction(o);

    private static bool IsTableFunction(DbObjectInfo o) =>
        o.Detail?.StartsWith("табличная", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Объект подходит к набранной схеме: «dbo.» → только dbo; «Db.dbo.» → тоже по последней части.</summary>
    private static bool InSchema(DbObjectInfo o, IReadOnlyList<string> qualifier) =>
        qualifier.Count == 0 || Same(o.Schema, qualifier[^1]);

    private static SqlCompletionItem ObjectItem(DbObjectInfo o, bool qualified, bool alwaysSchema = false)
    {
        var name = SqlKeywords.QuoteIfNeeded(o.Name);
        // В dbo схему не пишем: так короче, и так пишут скрипты.
        var insert = qualified && o.Schema is { } s && (alwaysSchema || !Same(s, DefaultSchema))
            ? SqlKeywords.QuoteIfNeeded(s) + "." + name
            : name;
        var (kind, title) = o.Kind switch
        {
            DbObjectKind.Table => (SqlCompletionKind.Table, "таблица"),
            DbObjectKind.View => (SqlCompletionKind.View, "представление"),
            DbObjectKind.Synonym => (SqlCompletionKind.Synonym, "синоним"),
            DbObjectKind.Procedure => (SqlCompletionKind.Procedure, "процедура"),
            _ => (IsTableFunction(o) ? SqlCompletionKind.TableFunction : SqlCompletionKind.Function, "функция")
        };
        return new SqlCompletionItem(o.Name, insert, kind, o.Schema is null ? title : $"{o.Schema} · {title}", 1);
    }

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

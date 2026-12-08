using System.Text.RegularExpressions;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Completion;

/// <summary>Набранная команда соединения: «u+di» — JOIN, «u|di» — LEFT JOIN.</summary>
/// <param name="Start">Начало команды (после отступа): отсюда подсказка заменяет текст.</param>
/// <param name="Left">Таблица запроса, к которой присоединяют.</param>
/// <param name="LeftName">Алиас или имя этой таблицы, как набрано в команде.</param>
/// <param name="Wanted">Сокращение присоединяемой таблицы; пусто — показать все таблицы.</param>
/// <param name="UsedAliases">Алиасы и имена таблиц, занятые в запросе.</param>
public sealed record SqlJoinCommand(
    int Start,
    SqlTableRef Left,
    string LeftName,
    bool IsLeftJoin,
    string Wanted,
    IReadOnlyList<string> UsedAliases);

/// <summary>Готовые строки JOIN: по внешним ключам базы и, без условия, для любой другой таблицы.</summary>
public static partial class SqlJoinCompletion
{
    /// <summary>Сколько таблиц без связи показывать: остальные находятся сокращением. Связанные — все.</summary>
    public const int MaxUnlinked = 50;

    // Только отдельной строкой: внутри выражения «+» и «|» — операторы SQL.
    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<left>[\p{L}_][\p{L}\p{Nd}_]*)(?<op>[+|])(?<wanted>[\p{L}\p{Nd}_]*)$")]
    private static partial Regex Command();

    /// <returns>null — перед курсором не команда: нет такой таблицы в запросе, строка занята или это комментарий.</returns>
    public static SqlJoinCommand? Parse(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var lineStart = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
        var match = Command().Match(text[lineStart..caret]);
        if (!match.Success)
            return null;

        var lineEnd = text.IndexOf('\n', caret);
        if (!string.IsNullOrWhiteSpace(text[caret..(lineEnd < 0 ? text.Length : lineEnd)]))
            return null;
        if (SqlCompletionAnalyzer.Analyze(text, caret).Expect == SqlExpect.None)
            return null;

        var start = lineStart + match.Groups["indent"].Length;
        var refs = SqlCompletionAnalyzer.StatementRefs(text, start, caret);
        var name = match.Groups["left"].Value;
        var left = refs.LastOrDefault(t => Same(t.Alias, name))
                   ?? refs.LastOrDefault(t => t.Alias is null && Same(t.Name, name));
        return left is null
            ? null
            : new SqlJoinCommand(start, left, name, match.Groups["op"].Value == "|", match.Groups["wanted"].Value,
                refs.Select(t => t.Alias ?? t.Name).ToList());
    }

    /// <summary>
    /// Варианты в порядке показа: сначала связанные внешним ключом (с готовым ON), затем остальные таблицы и
    /// представления (ON дописывает пользователь). Внутри группы — лучше всего подходящие под сокращение.
    /// Помеченные пользователем таблицы — выше всех, со связью или без.
    /// </summary>
    public static IReadOnlyList<SqlCompletionItem> Suggest(
        SqlJoinCommand command, ISqlSchema schema, CompletionAliases? aliases = null, CompletionPriorities? marked = null)
    {
        var linked = Linked(command, schema, aliases);
        var taken = linked.Select(f => (f.Schema, f.Table)).ToHashSet();
        var others = schema.Objects
            .Where(o => o.Kind is DbObjectKind.Table or DbObjectKind.View or DbObjectKind.Synonym
                        && !taken.Contains((o.Schema ?? "dbo", o.Name)))
            .Select(o => (Object: o, Custom: aliases?.AliasFor(o.Schema ?? "dbo", o.Name)))
            .Select(x => (x.Object, x.Custom, Rank: Rank(x.Object.Name, command.Wanted, x.Custom)))
            .Where(x => x.Rank is not null)
            // Помеченную не должно отрезать ограничение ниже.
            .OrderByDescending(x => marked?.Contains(SqlCompletionKind.Join, x.Object.Name) == true)
            .ThenBy(x => x.Rank)
            .ThenBy(x => x.Object.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Object.Schema, StringComparer.OrdinalIgnoreCase)
            // После сортировки: отрезаются хуже всего подходящие.
            .Take(MaxUnlinked)
            .Select(x =>
            {
                var owner = x.Object.Schema ?? "dbo";
                var insert = $"{Head(command, owner, x.Object.Name, Alias(command, x.Object.Name, x.Custom))} ON ";
                return new SqlCompletionItem(x.Object.Name, insert, SqlCompletionKind.Join, $"{owner} · без связи");
            });

        return linked
            .OrderBy(f => f.Rank)
            .ThenBy(f => f.Table, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Item.Detail, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Item)
            .DistinctBy(i => i.Insert)
            .Concat(others)
            // Сортировка устойчивая: внутри помеченных и остальных порядок прежний.
            .OrderByDescending(i => marked?.Contains(i) == true)
            .ToList();
    }

    private static List<(int Rank, string Schema, string Table, SqlCompletionItem Item)> Linked(
        SqlJoinCommand command, ISqlSchema schema, CompletionAliases? aliases)
    {
        var found = new List<(int Rank, string Schema, string Table, SqlCompletionItem Item)>();
        // Ключи известны только в своей базе: для «База.схема.Таблица» не угадываем.
        if (command.Left.Database is not null
            || schema.ForeignKeys is not { } keys
            || SqlCompletionEngine.Resolve(schema.Objects, command.Left.Schema, command.Left.Name) is not { } left)
            return found;

        foreach (var key in keys)
        {
            if (Is(left, key.Schema, key.Table))
                Add(key.ReferencedSchema, key.ReferencedTable, key.ReferencedColumns, key.Columns);
            // Не else: таблица, ссылающаяся на себя, соединяется в обе стороны.
            if (Is(left, key.ReferencedSchema, key.ReferencedTable))
                Add(key.Schema, key.Table, key.Columns, key.ReferencedColumns);

            void Add(string targetSchema, string target, IReadOnlyList<string> targetColumns, IReadOnlyList<string> leftColumns)
            {
                var custom = aliases?.AliasFor(targetSchema, target);
                if (Rank(target, command.Wanted, custom) is not { } rank)
                    return;

                var alias = Alias(command, target, custom);
                var condition = string.Join(" AND ", targetColumns.Zip(leftColumns, (t, l) =>
                    $"{alias}.{SqlKeywords.QuoteIfNeeded(t)} = {SqlKeywords.QuoteIfNeeded(command.LeftName)}.{SqlKeywords.QuoteIfNeeded(l)}"));
                var insert = $"{Head(command, targetSchema, target, alias)} ON {condition}";
                found.Add((rank, targetSchema, target, new SqlCompletionItem(target, insert, SqlCompletionKind.Join, condition)));
            }
        }

        return found;
    }

    private static string Alias(SqlJoinCommand command, string table, string? custom) => SqlNames.FreeAlias(
        custom ?? (command.Wanted.Length > 0 ? command.Wanted : SqlNames.Initials(SqlNames.Words(table))), command.UsedAliases);

    private static string Head(SqlJoinCommand command, string schema, string table, string alias)
    {
        var name = SqlKeywords.QuoteIfNeeded(table);
        if (!Same(schema, "dbo"))
            name = SqlKeywords.QuoteIfNeeded(schema) + "." + name;
        return $"{(command.IsLeftJoin ? "LEFT JOIN" : "JOIN")} {name} {alias}";
    }

    /// <summary>
    /// Насколько таблица подходит под сокращение (меньше — лучше): свой алиас, заглавные буквы имени,
    /// они же без префикса («hc»), их начало, начало имени, буквы по порядку. null — не подходит.
    /// </summary>
    public static int? Rank(string table, string wanted, string? customAlias = null)
    {
        if (wanted.Length == 0)
            return 0;
        if (Same(customAlias, wanted))
            return 0;

        var words = SqlNames.Words(table);
        var initials = SqlNames.Initials(words);
        var unprefixed = words.Count > 1 && words[0].All(char.IsLower) ? SqlNames.Initials(words.Skip(1).ToList()) : null;
        if (Same(initials, wanted))
            return 1;
        if (Same(unprefixed, wanted))
            return 2;
        if (initials.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)
            || unprefixed?.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) == true)
            return 3;
        if (table.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
            return 4;

        var next = 0;
        foreach (var c in table)
        {
            if (next < wanted.Length && char.ToUpperInvariant(c) == char.ToUpperInvariant(wanted[next]))
                next++;
        }

        return next == wanted.Length ? 5 : null;
    }

    private static bool Is(DbObjectInfo item, string schema, string name) => Same(item.Name, name) && Same(item.Schema, schema);

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

using System.Text.RegularExpressions;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Completion;

/// <summary>Набранная команда соединения: «u+di» — JOIN, «u|di» — LEFT JOIN.</summary>
/// <param name="Start">Начало команды (после отступа): отсюда подсказка заменяет текст.</param>
/// <param name="Left">Таблица запроса, к которой присоединяют.</param>
/// <param name="LeftName">Алиас или имя этой таблицы, как набрано в команде.</param>
/// <param name="Wanted">Сокращение присоединяемой таблицы; пусто — показать все связанные.</param>
/// <param name="UsedAliases">Алиасы и имена таблиц, занятые в запросе.</param>
public sealed record SqlJoinCommand(
    int Start,
    SqlTableRef Left,
    string LeftName,
    bool IsLeftJoin,
    string Wanted,
    IReadOnlyList<string> UsedAliases);

/// <summary>Готовые строки JOIN по внешним ключам базы.</summary>
public static partial class SqlJoinCompletion
{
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

    /// <summary>Варианты в порядке показа: сначала таблицы, лучше всего подходящие под сокращение.</summary>
    public static IReadOnlyList<SqlCompletionItem> Suggest(SqlJoinCommand command, ISqlSchema schema, CompletionAliases? aliases = null)
    {
        // Ключи известны только в своей базе: для «База.схема.Таблица» не угадываем.
        if (command.Left.Database is not null
            || schema.ForeignKeys is not { } keys
            || SqlCompletionEngine.Resolve(schema.Objects, command.Left.Schema, command.Left.Name) is not { } left)
            return [];

        var found = new List<(int Rank, string Table, string Condition, SqlCompletionItem Item)>();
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

                var alias = Free(custom ?? (command.Wanted.Length > 0 ? command.Wanted : Initials(Words(target))), command.UsedAliases);
                var condition = string.Join(" AND ", targetColumns.Zip(leftColumns, (t, l) =>
                    $"{alias}.{SqlKeywords.QuoteIfNeeded(t)} = {SqlKeywords.QuoteIfNeeded(command.LeftName)}.{SqlKeywords.QuoteIfNeeded(l)}"));
                var table = SqlKeywords.QuoteIfNeeded(target);
                if (!Same(targetSchema, "dbo"))
                    table = SqlKeywords.QuoteIfNeeded(targetSchema) + "." + table;
                var insert = $"{(command.IsLeftJoin ? "LEFT JOIN" : "JOIN")} {table} {alias} ON {condition}";
                found.Add((rank, target, condition, new SqlCompletionItem(target, insert, SqlCompletionKind.Join, condition)));
            }
        }

        return found
            .OrderBy(f => f.Rank)
            .ThenBy(f => f.Table, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Condition, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Item)
            .DistinctBy(i => i.Insert)
            .ToList();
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

        var words = Words(table);
        var initials = Initials(words);
        var unprefixed = words.Count > 1 && words[0].All(char.IsLower) ? Initials(words.Skip(1).ToList()) : null;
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

    /// <summary>«hcPersonalHistory», «ADGroup», «dic_items» → слова имени.</summary>
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var start = 0;
        for (var i = 1; i <= name.Length; i++)
        {
            var boundary = i == name.Length || name[i] == '_'
                           || char.IsUpper(name[i]) && (!char.IsUpper(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]));
            if (!boundary)
                continue;
            var word = name[start..i].Trim('_');
            if (word.Length > 0)
                words.Add(word);
            start = i;
        }

        return words;
    }

    private static string Initials(List<string> words)
    {
        var initials = string.Concat(words.Select(w => char.ToLowerInvariant(w[0])));
        return initials.Length > 0 && char.IsLetter(initials[0]) ? initials : "t" + initials;
    }

    private static string Free(string wanted, IReadOnlyList<string> used)
    {
        var alias = wanted;
        for (var n = 2; SqlKeywords.IsReserved(alias) || used.Contains(alias, StringComparer.OrdinalIgnoreCase); n++)
            alias = wanted + n;
        return alias;
    }

    private static bool Is(DbObjectInfo item, string schema, string name) => Same(item.Name, name) && Same(item.Schema, schema);

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}

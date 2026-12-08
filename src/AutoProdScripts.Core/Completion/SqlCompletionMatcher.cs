namespace AutoProdScripts.Core.Completion;

/// <param name="Tier">0 — имя целиком, 1 — начало имени, 2 — начала слов, 3 — середина имени.</param>
/// <param name="SkippedWords">Сколько слов имени пропущено между набранными обрывками.</param>
public readonly record struct SqlMatch(int Tier, int SkippedWords);

/// <summary>
/// Отбор и порядок подсказок по набранному: «StruUnSetVal» и «susv» находят «StructuralUnitSettingValues».
/// </summary>
public static class SqlCompletionMatcher
{
    /// <returns>null — не подходит.</returns>
    public static SqlMatch? Match(string name, string typed)
    {
        if (typed.Length == 0 || name.Equals(typed, StringComparison.OrdinalIgnoreCase))
            return new SqlMatch(0, 0);
        if (name.StartsWith(typed, StringComparison.OrdinalIgnoreCase))
            return new SqlMatch(1, 0);
        if (SkippedWords(name, typed) is { } skipped)
            return new SqlMatch(2, skipped);
        // Одна буква «где-то внутри» есть почти в каждом имени — такие не показываем.
        return typed.Length > 1 && name.Contains(typed, StringComparison.OrdinalIgnoreCase) ? new SqlMatch(3, 0) : null;
    }

    /// <summary>
    /// Подходящие подсказки, лучшие сверху. Пустой <paramref name="typed"/> — все, по приоритету и имени.
    /// Помеченные пользователем идут первыми; выше них только набранное целиком.
    /// </summary>
    public static IReadOnlyList<T> Filter<T>(
        IEnumerable<T> source, Func<T, SqlCompletionItem> item, string typed, CompletionPriorities? marked = null)
    {
        // «[Имя» — скобка в сравнении не участвует.
        typed = typed.TrimStart('[');
        if (typed.Length == 0)
        {
            return source
                .OrderByDescending(s => marked?.Contains(item(s)) == true)
                .ThenByDescending(s => item(s).Priority)
                .ThenBy(s => item(s).Text, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return source
            .Select(s => (Source: s, Item: item(s), Match: Match(item(s).Text, typed)))
            .Where(x => x.Match is not null)
            // Иначе помеченное «IsNullable» перехватило бы Enter у набранного «NULL».
            .OrderBy(x => x.Match!.Value.Tier != 0)
            .ThenByDescending(x => marked?.Contains(x.Item) == true)
            .ThenBy(x => x.Match!.Value.Tier)
            .ThenByDescending(x => x.Item.Priority)
            .ThenBy(x => x.Match!.Value.SkippedWords)
            .ThenBy(x => OtherSchema(x.Item))
            .ThenBy(x => x.Item.Text.Length)
            .ThenBy(x => x.Item.Text, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Source)
            .ToList();
    }

    /// <summary>Объект не из dbo вставляется со схемой — при прочих равных он ниже.</summary>
    private static bool OtherSchema(SqlCompletionItem item) =>
        item.Kind is SqlCompletionKind.Table or SqlCompletionKind.View or SqlCompletionKind.Synonym
            or SqlCompletionKind.TableFunction or SqlCompletionKind.Procedure
        && item.Insert.Contains('.');

    /// <summary>
    /// Набранное разбивается на обрывки, каждый — начало очередного слова имени.
    /// </summary>
    /// <returns>Наименьшее число пропущенных слов или null, если так не разбить.</returns>
    private static int? SkippedWords(string name, string typed)
    {
        // «@df» подходит к «@dateFrom»: знак обязан совпасть, дальше сравниваются слова.
        if (typed[0] is '@' or '#')
        {
            if (name.Length == 0 || name[0] != typed[0])
                return null;
            name = name[1..];
        }

        typed = string.Concat(typed.Where(char.IsLetterOrDigit));
        if (typed.Length == 0)
            return null;

        var words = SqlNames.Words(name);
        var known = new int?[typed.Length, words.Count + 1];
        var best = Solve(0, 0);
        return best == int.MaxValue ? null : best;

        int Solve(int at, int word)
        {
            if (at == typed.Length)
                return 0;
            if (known[at, word] is { } cached)
                return cached;

            var result = int.MaxValue;
            for (var j = word; j < words.Count; j++)
            {
                for (var k = 0;
                     k < words[j].Length && at + k < typed.Length
                     && char.ToUpperInvariant(words[j][k]) == char.ToUpperInvariant(typed[at + k]);
                     k++)
                {
                    var rest = Solve(at + k + 1, j + 1);
                    if (rest != int.MaxValue)
                        result = Math.Min(result, rest + j - word);
                }
            }

            known[at, word] = result;
            return result;
        }
    }
}

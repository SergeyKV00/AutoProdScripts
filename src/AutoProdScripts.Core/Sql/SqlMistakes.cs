using AutoProdScripts.Core.Completion;

namespace AutoProdScripts.Core.Sql;

/// <summary>Где и что подчеркнуть.</summary>
internal readonly record struct SqlMistake(int Start, int Length, string Message);

/// <summary>
/// Частые ошибки, на которые парсер показывает не там: он спотыкается позже причины. Применяется только
/// к запросу, в котором парсер уже нашёл ошибку, поэтому в верном тексте ничего не отмечает.
/// </summary>
internal static class SqlMistakes
{
    // После них запятой быть не может — значит, она лишняя.
    private static readonly string[] AfterTrailingComma = ["FROM", "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "ON"];

    private static readonly string[] Keywords =
    [
        "SELECT", "FROM", "WHERE", "GROUP", "ORDER", "HAVING", "JOIN", "INNER", "LEFT", "RIGHT", "OUTER",
        "UPDATE", "DELETE", "INSERT", "VALUES", "DISTINCT", "UNION"
    ];

    // Предложения запроса в том порядке, в каком они пишутся.
    private static readonly Dictionary<string, int> Clauses = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WHERE"] = 1, ["GROUP"] = 2, ["HAVING"] = 3, ["ORDER"] = 4
    };

    /// <param name="tokens">Токены одного запроса без комментариев.</param>
    /// <param name="error">Позиция, на которую показал парсер.</param>
    /// <returns>null — ничего знакомого.</returns>
    public static SqlMistake? Find(IReadOnlyList<Token> tokens, int error) =>
        Brackets(tokens)
        ?? TrailingComma(tokens)
        ?? Limit(tokens)
        ?? ClauseOrder(tokens)
        ?? Typo(tokens, error)
        ?? MissingOn(tokens);

    private static bool Is(Token token, string word) =>
        token.Kind == TokenKind.Word && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static SqlMistake Mark(Token token, string message) => new(token.Start, token.End - token.Start, message);

    private static SqlMistake? Brackets(IReadOnlyList<Token> tokens)
    {
        var open = new Stack<Token>();
        foreach (var token in tokens)
        {
            if (token.Kind == TokenKind.Open)
                open.Push(token);
            else if (token.Kind == TokenKind.Close && !open.TryPop(out _))
                return Mark(token, "Лишняя закрывающая скобка «)».");
        }

        return open.Count > 0 ? Mark(open.Last(), "Эта скобка «(» не закрыта.") : null;
    }

    private static SqlMistake? TrailingComma(IReadOnlyList<Token> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != TokenKind.Comma)
                continue;
            var next = i + 1 < tokens.Count ? tokens[i + 1] : (Token?)null;
            var before = next switch
            {
                null or { Kind: TokenKind.Semicolon } => "концом запроса",
                { Kind: TokenKind.Close } => "«)»",
                { Kind: TokenKind.Word } word when AfterTrailingComma.Contains(word.Text, StringComparer.OrdinalIgnoreCase) =>
                    $"«{word.Text.ToUpperInvariant()}»",
                _ => null
            };
            if (before is not null)
                return Mark(tokens[i], $"Лишняя запятая перед {before}.");
        }

        return null;
    }

    private static SqlMistake? Limit(IReadOnlyList<Token> tokens)
    {
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (Is(tokens[i], "LIMIT") && (tokens[i + 1].Kind == TokenKind.Number || tokens[i + 1].Text.StartsWith('@')))
                return Mark(tokens[i], "В SQL Server нет LIMIT — используйте SELECT TOP (n) или ORDER BY … OFFSET … FETCH.");
        }

        return null;
    }

    private static SqlMistake? ClauseOrder(IReadOnlyList<Token> tokens)
    {
        var depth = 0;
        var reached = 0;
        var name = string.Empty;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == TokenKind.Open)
                depth++;
            else if (token.Kind == TokenKind.Close)
                depth--;
            if (depth != 0)
                continue;

            if (token.Kind == TokenKind.Semicolon || Is(token, "SELECT") || Is(token, "UPDATE") || Is(token, "DELETE")
                || Is(token, "INSERT"))
            {
                reached = 0;
                continue;
            }

            if (token.Kind != TokenKind.Word || !Clauses.TryGetValue(token.Text, out var rank))
                continue;
            // «WITHIN GROUP (…)» и подобное — не предложение запроса.
            var pair = rank is 2 or 4;
            if (pair && !(i + 1 < tokens.Count && Is(tokens[i + 1], "BY")))
                continue;

            var title = token.Text.ToUpperInvariant() + (pair ? " BY" : string.Empty);
            if (rank < reached)
                return Mark(token, $"{title} должен стоять раньше, чем {name}.");
            reached = rank;
            name = title;
        }

        return null;
    }

    private static SqlMistake? Typo(IReadOnlyList<Token> tokens, int error)
    {
        var at = 0;
        while (at < tokens.Count - 1 && tokens[at].End <= error)
            at++;

        // Причина — рядом с местом, где парсер остановился, обычно чуть раньше.
        for (var i = at; i >= Math.Max(0, at - 3); i--)
        {
            var token = tokens[i];
            if (token.Kind != TokenKind.Word || token.Text.Length < 4
                || Keywords.Contains(token.Text, StringComparer.OrdinalIgnoreCase)
                || i > 0 && tokens[i - 1].Kind == TokenKind.Dot
                || i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.Dot)
            {
                continue;
            }

            var word = token.Text.ToUpperInvariant();
            if (Keywords.FirstOrDefault(k => OneMistakeApart(word, k)) is { } keyword)
                return Mark(token, $"Возможно, опечатка: «{token.Text}» вместо {keyword}.");
        }

        return null;
    }

    /// <summary>Отличаются одним знаком (пропущен, лишний, другой) или переставленной парой соседних.</summary>
    private static bool OneMistakeApart(string word, string keyword)
    {
        if (Math.Abs(word.Length - keyword.Length) > 1)
            return false;

        var start = 0;
        while (start < word.Length && start < keyword.Length && word[start] == keyword[start])
            start++;
        var a = word.AsSpan(start);
        var b = keyword.AsSpan(start);

        if (a.Length == b.Length)
        {
            return a.Length > 0 && (a[1..].SequenceEqual(b[1..])
                                    || a.Length > 1 && a[0] == b[1] && a[1] == b[0] && a[2..].SequenceEqual(b[2..]));
        }

        return a.Length > b.Length ? a[1..].SequenceEqual(b) : b[1..].SequenceEqual(a);
    }

    private static SqlMistake? MissingOn(IReadOnlyList<Token> tokens)
    {
        var joins = Enumerable.Range(0, tokens.Count)
            .Where(i => Is(tokens[i], "JOIN") && !(i > 0 && Is(tokens[i - 1], "CROSS")))
            .ToList();
        if (joins.Count == 0 || tokens.Count(t => Is(t, "ON")) >= joins.Count)
            return null;

        foreach (var join in joins)
        {
            var next = join + 1;
            while (next < tokens.Count && !Is(tokens[next], "ON") && !Is(tokens[next], "JOIN") && !Is(tokens[next], "WHERE"))
                next++;
            if (next < tokens.Count && Is(tokens[next], "ON"))
                continue;

            // Пропускаем имя таблицы («база.схема.Имя») — ON ждали после него и алиаса.
            var after = join + 1;
            while (after + 2 < tokens.Count && tokens[after + 1].Kind == TokenKind.Dot)
                after += 2;
            var mark = after + 1 < tokens.Count ? tokens[after + 1] : tokens[join];
            return Mark(mark, "После JOIN не хватает ON с условием соединения.");
        }

        return null;
    }
}

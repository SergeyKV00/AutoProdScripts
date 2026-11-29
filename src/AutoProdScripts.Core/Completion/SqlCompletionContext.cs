namespace AutoProdScripts.Core.Completion;

/// <summary>Что ожидается в позиции курсора.</summary>
public enum SqlExpect
{
    /// <summary>Подсказки не нужны: курсор в строке или комментарии.</summary>
    None,

    /// <summary>Выражение: колонки, алиасы, ключевые слова, функции.</summary>
    Expression,

    /// <summary>После FROM / JOIN / INTO / UPDATE / APPLY: таблицы, представления, табличные функции.</summary>
    Table,

    /// <summary>После EXEC: процедуры.</summary>
    Procedure,

    /// <summary>После USE: базы.</summary>
    Database,

    /// <summary>Начато «@имя».</summary>
    Variable,

    /// <summary>Начато «#имя».</summary>
    TempTable
}

/// <summary>Таблица из FROM / JOIN текста: части имени и алиас.</summary>
public sealed record SqlTableRef(string? Database, string? Schema, string Name, string? Alias);

/// <param name="WordStart">Начало слова под курсором — с него подсказка заменяет текст.</param>
/// <param name="Prefix">Уже набранная часть слова (без квалификатора).</param>
/// <param name="Qualifier">Части имени перед точкой: «p.» → [p], «dbo.» → [dbo], «Db.dbo.» → [Db, dbo].</param>
/// <param name="UseDatabase">База из последнего «USE имя» выше курсора: подсказки берутся из неё.</param>
/// <param name="CanAlias">После имени таблицы здесь можно дописать алиас (FROM / JOIN / APPLY).</param>
/// <param name="UsedAliases">Алиасы и имена таблиц, уже занятые в текущем запросе.</param>
public sealed record SqlCompletionContext(
    SqlExpect Expect,
    int WordStart,
    string Prefix,
    IReadOnlyList<string> Qualifier,
    IReadOnlyList<SqlTableRef> Tables,
    IReadOnlyList<string> Variables,
    IReadOnlyList<string> TempTables,
    IReadOnlyList<string> CommonTables,
    string? UseDatabase = null,
    bool CanAlias = false,
    IReadOnlyList<string>? UsedAliases = null)
{
    public static SqlCompletionContext Empty(int caret) => new(SqlExpect.None, caret, string.Empty, [], [], [], [], []);
}

/// <summary>
/// Разбор текста вокруг курсора для автодополнения. Свой лёгкий лексер: текст при наборе почти всегда
/// незаконченный, полный разбор T-SQL на нём не работает.
/// </summary>
public static class SqlCompletionAnalyzer
{
    private static readonly HashSet<string> TableWords = new(StringComparer.OrdinalIgnoreCase) { "FROM", "JOIN", "INTO", "UPDATE", "APPLY" };
    private static readonly HashSet<string> ProcedureWords = new(StringComparer.OrdinalIgnoreCase) { "EXEC", "EXECUTE" };

    // После них список FROM закончился.
    private static readonly HashSet<string> FromEnd = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "ORDER", "HAVING", "UNION", "EXCEPT", "INTERSECT", "SELECT", "ON", "SET", "OPTION", "FOR", "WITH"
    };

    // Ключевые слова, после которых список через запятую — это уже не FROM.
    private static readonly HashSet<string> ClauseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "GROUP", "ORDER", "HAVING", "SET", "VALUES", "ON", "BY", "JOIN", "INTO", "UPDATE"
    };

    public static SqlCompletionContext Analyze(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var tokens = SqlLexer.Lex(text);

        foreach (var t in tokens)
        {
            if (t.Kind is TokenKind.String or TokenKind.Comment or TokenKind.Quoted
                && t.Start < caret && (caret < t.End || !t.Closed && caret <= t.End))
                return SqlCompletionContext.Empty(caret);
        }

        // Слово под курсором (набирается сейчас).
        var current = tokens.FindIndex(t => t.Kind is TokenKind.Word or TokenKind.Bracket && t.Start < caret && caret <= t.End);
        var wordStart = current >= 0 ? tokens[current].Start : caret;
        var prefix = text[wordStart..caret];
        var before = tokens.Where(t => t.End <= wordStart).ToList();

        var qualifier = new List<string>();
        var index = before.Count - 1;
        while (index >= 1 && before[index].Kind == TokenKind.Dot && before[index - 1].Kind is TokenKind.Word or TokenKind.Bracket)
        {
            qualifier.Insert(0, Unquote(before[index - 1].Text));
            index -= 2;
        }

        var expect = prefix.StartsWith('@') ? SqlExpect.Variable
            : prefix.StartsWith('#') && qualifier.Count == 0 ? SqlExpect.TempTable
            : ExpectAfter(before, index);

        var others = tokens.Where((_, i) => i != current).ToList();
        return new SqlCompletionContext(
            expect,
            wordStart,
            prefix,
            qualifier,
            TableRefs(tokens),
            Distinct(others.Where(t => t.Kind == TokenKind.Word && t.Text.StartsWith('@') && !t.Text.StartsWith("@@", StringComparison.Ordinal) && t.Text.Length > 1)),
            Distinct(others.Where(t => t.Kind == TokenKind.Word && t.Text.StartsWith('#') && t.Text.Length > 1 && !t.Text.StartsWith("##", StringComparison.Ordinal))),
            CommonTables(tokens),
            UseDatabase(before),
            expect == SqlExpect.Table && AliasAllowed(before, index) && !AliasFollows(text, tokens, caret),
            expect == SqlExpect.Table ? UsedAliases(text, others, wordStart) : []);
    }

    /// <summary>Алиас допустим после FROM, JOIN, APPLY и запятой в FROM; не после INTO, UPDATE и «DELETE FROM».</summary>
    private static bool AliasAllowed(List<Token> before, int index)
    {
        if (index < 0)
            return false;
        var previous = before[index];
        if (previous.Kind == TokenKind.Comma)
            return true;
        if (previous.Kind != TokenKind.Word)
            return false;
        if (previous.Text.Equals("JOIN", StringComparison.OrdinalIgnoreCase) || previous.Text.Equals("APPLY", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!previous.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase))
            return false;

        // «DELETE FROM T t» и «DELETE TOP (10) FROM T t» — синтаксическая ошибка.
        var i = index - 1;
        if (i >= 0 && before[i].Kind == TokenKind.Close)
        {
            while (i >= 0 && before[i].Kind != TokenKind.Open)
                i--;
            i -= 2;
        }

        return !(i >= 0 && before[i].Kind == TokenKind.Word && before[i].Text.Equals("DELETE", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>За курсором в той же строке уже есть алиас, продолжение имени или скобка.</summary>
    private static bool AliasFollows(string text, List<Token> tokens, int caret)
    {
        if (caret < text.Length && SqlLexer.IsWordChar(text[caret]))
            return true;
        var next = tokens.FindIndex(t => t.Start >= caret);
        if (next < 0 || text.AsSpan(caret, tokens[next].Start - caret).Contains('\n'))
            return false;
        var token = tokens[next];
        return token.Kind is TokenKind.Dot or TokenKind.Open or TokenKind.Bracket or TokenKind.Quoted
               || token.Kind == TokenKind.Word
               && (token.Text.Equals("AS", StringComparison.OrdinalIgnoreCase) || !SqlKeywords.IsReserved(token.Text));
    }

    private static List<string> UsedAliases(string text, List<Token> tokens, int caret) =>
        StatementTables(text, tokens, caret).Select(t => t.Alias ?? t.Name).ToList();

    /// <summary>Таблицы запроса вокруг позиции, без учёта текста от <paramref name="from"/> до <paramref name="to"/>.</summary>
    internal static List<SqlTableRef> StatementRefs(string text, int from, int to) =>
        StatementTables(text, SqlLexer.Lex(text).Where(t => t.End <= from || t.Start >= to).ToList(), from);

    /// <summary>Запрос вокруг курсора ограничен «;», «GO» и пустой строкой.</summary>
    private static List<SqlTableRef> StatementTables(string text, List<Token> tokens, int caret)
    {
        var statement = new List<Token>();
        var end = 0;
        foreach (var token in tokens)
        {
            var separator = token.Kind == TokenKind.Semicolon
                            || token.Kind == TokenKind.Word && token.Text.Equals("GO", StringComparison.OrdinalIgnoreCase);
            var blank = token.Start >= end && IsBlankLineBetween(text, end, token.Start);
            // Граница перед курсором начинает запрос заново, после курсора — заканчивает его.
            if (separator || blank)
            {
                if (token.Start >= caret)
                    break;
                statement.Clear();
            }

            if (!separator)
                statement.Add(token);
            end = token.End;
        }

        return TableRefs(statement);
    }

    private static bool IsBlankLineBetween(string text, int from, int to)
    {
        var first = text.IndexOf('\n', from, to - from);
        while (first >= 0)
        {
            var next = text.IndexOf('\n', first + 1, to - first - 1);
            if (next >= 0 && string.IsNullOrWhiteSpace(text[first..next]))
                return true;
            first = next;
        }

        return false;
    }

    private static string? UseDatabase(List<Token> before)
    {
        for (var i = before.Count - 2; i >= 0; i--)
        {
            if (before[i].Kind == TokenKind.Word && before[i].Text.Equals("USE", StringComparison.OrdinalIgnoreCase)
                && before[i + 1].Kind is TokenKind.Word or TokenKind.Bracket)
                return Unquote(before[i + 1].Text);
        }

        return null;
    }

    private static SqlExpect ExpectAfter(List<Token> before, int index)
    {
        if (index < 0)
            return SqlExpect.Expression;
        var previous = before[index];
        if (previous.Kind == TokenKind.Word)
        {
            if (TableWords.Contains(previous.Text))
                return SqlExpect.Table;
            if (ProcedureWords.Contains(previous.Text))
                return SqlExpect.Procedure;
            if (previous.Text.Equals("USE", StringComparison.OrdinalIgnoreCase))
                return SqlExpect.Database;
            return SqlExpect.Expression;
        }

        if (previous.Kind != TokenKind.Comma)
            return SqlExpect.Expression;

        // Запятая: смотрим, в каком предложении она стоит (на том же уровне скобок).
        var depth = 0;
        for (var i = index - 1; i >= 0; i--)
        {
            var t = before[i];
            if (t.Kind == TokenKind.Close)
                depth++;
            else if (t.Kind == TokenKind.Open)
            {
                if (depth == 0)
                    return SqlExpect.Expression;
                depth--;
            }
            else if (depth == 0 && t.Kind == TokenKind.Word && ClauseWords.Contains(t.Text))
                return t.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase) ? SqlExpect.Table : SqlExpect.Expression;
            else if (depth == 0 && t.Kind == TokenKind.Semicolon)
                return SqlExpect.Expression;
        }

        return SqlExpect.Expression;
    }

    /// <summary>Таблицы после FROM / JOIN / UPDATE / INTO / APPLY и через запятую в FROM, с алиасами.</summary>
    private static List<SqlTableRef> TableRefs(List<Token> tokens)
    {
        var result = new List<SqlTableRef>();
        var inFrom = false;
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Kind == TokenKind.Semicolon || t.Kind == TokenKind.Word && FromEnd.Contains(t.Text))
            {
                inFrom = false;
                continue;
            }

            var starts = t.Kind == TokenKind.Word && TableWords.Contains(t.Text) || t.Kind == TokenKind.Comma && inFrom;
            if (!starts)
                continue;
            if (t.Kind == TokenKind.Word && t.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase))
                inFrom = true;

            var parts = new List<string>();
            var j = i + 1;
            while (j < tokens.Count && tokens[j].Kind is TokenKind.Word or TokenKind.Bracket
                   && !(tokens[j].Kind == TokenKind.Word && SqlKeywords.IsReserved(tokens[j].Text)))
            {
                parts.Add(Unquote(tokens[j].Text));
                if (j + 2 < tokens.Count && tokens[j + 1].Kind == TokenKind.Dot)
                {
                    j += 2;
                    continue;
                }

                j++;
                break;
            }

            if (parts.Count == 0 || parts[^1].StartsWith('@'))
                continue;

            string? alias = null;
            if (j < tokens.Count && tokens[j].Kind == TokenKind.Word && tokens[j].Text.Equals("AS", StringComparison.OrdinalIgnoreCase))
                j++;
            if (j < tokens.Count && tokens[j].Kind is TokenKind.Word or TokenKind.Bracket
                && !(tokens[j].Kind == TokenKind.Word && SqlKeywords.IsReserved(tokens[j].Text)))
                alias = Unquote(tokens[j].Text);

            result.Add(new SqlTableRef(
                parts.Count >= 3 ? parts[^3] : null,
                parts.Count >= 2 ? parts[^2] : null,
                parts[^1],
                alias));
        }

        return result;
    }

    /// <summary>Имена CTE: «WITH x AS (» и «, y AS (».</summary>
    private static List<string> CommonTables(List<Token> tokens)
    {
        var result = new List<string>();
        for (var i = 1; i + 2 < tokens.Count; i++)
        {
            var previous = tokens[i - 1];
            if (!(previous.Kind == TokenKind.Comma || previous.Kind == TokenKind.Word && previous.Text.Equals("WITH", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (tokens[i].Kind is not (TokenKind.Word or TokenKind.Bracket))
                continue;
            var k = i + 1;
            // Необязательный список колонок: WITH x (a, b) AS (
            if (tokens[k].Kind == TokenKind.Open)
            {
                while (k < tokens.Count && tokens[k].Kind != TokenKind.Close)
                    k++;
                k++;
            }

            if (k + 1 < tokens.Count && tokens[k].Kind == TokenKind.Word && tokens[k].Text.Equals("AS", StringComparison.OrdinalIgnoreCase)
                && tokens[k + 1].Kind == TokenKind.Open)
            {
                var name = Unquote(tokens[i].Text);
                if (!result.Contains(name, StringComparer.OrdinalIgnoreCase))
                    result.Add(name);
            }
        }

        return result;
    }

    private static List<string> Distinct(IEnumerable<Token> tokens) =>
        tokens.Select(t => t.Text).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    internal static string Unquote(string text)
    {
        if (!text.StartsWith('['))
            return text;
        // «[Us» — имя ещё набирается, закрывающей скобки нет.
        var inner = text.Length > 1 && text.EndsWith(']') ? text[1..^1] : text[1..];
        return inner.Replace("]]", "]");
    }
}

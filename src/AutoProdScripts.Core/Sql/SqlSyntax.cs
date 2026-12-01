using System.Text.RegularExpressions;
using AutoProdScripts.Core.Completion;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Sql;

/// <param name="Line">Строка, с 1.</param>
/// <param name="Column">Колонка начала подчёркивания, с 1.</param>
/// <param name="Length">Сколько знаков подчеркнуть; всё в пределах этой строки.</param>
public sealed record SqlSyntaxError(int Line, int Column, int Length, string Message);

/// <summary>Ошибки синтаксиса и их места в тексте — для подчёркивания в редакторе.</summary>
public static partial class SqlSyntax
{
    private const int MaxErrors = 10;
    private const int MaxMessage = 200;

    // Номера сообщений ScriptDom о незакрытом: строка, [имя] или "имя", комментарий.
    private const int UnclosedString = 46030;
    private const int UnclosedIdentifier = 46031;
    private const int UnclosedComment = 46032;

    // С этих слов после «;» или пустой строки начинается новый запрос. SET нет: он бывает внутри UPDATE.
    private static readonly HashSet<string> Starters = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WITH", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "IF", "WHILE", "CREATE", "DROP", "USE",
        "BEGIN", "EXEC", "EXECUTE"
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Сообщение парсера одной строкой: в нём может оказаться весь остаток скрипта.</summary>
    public static string Shorten(string message)
    {
        var text = Spaces().Replace(message, " ").Trim();
        return text.Length <= MaxMessage ? text : text[..MaxMessage] + "…";
    }

    public static IReadOnlyList<SqlSyntaxError> Check(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return [];

        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0)
            return ByStatements(sql);

        // «SELEC 1» разбирается без ошибок: первое слово пакета без EXEC считается именем процедуры.
        return ((TSqlScript)fragment).Batches
            .Select(b => b.Statements.FirstOrDefault())
            .OfType<ExecuteStatement>()
            .Where(s => s.ScriptTokenStream[s.FirstTokenIndex].TokenType is not (TSqlTokenType.Exec or TSqlTokenType.Execute))
            .Take(MaxErrors)
            .Select(s => At(sql, s.StartOffset, false,
                $"Неизвестная команда «{s.ScriptTokenStream[s.FirstTokenIndex].Text}». Без EXEC это вызов процедуры — "
                + "проверьте, нет ли опечатки."))
            .ToList();
    }

    /// <summary>
    /// Разбирая скрипт целиком, парсер после первых ошибок теряет остальные. Поэтому после ошибки разбор
    /// начинается заново со следующего запроса, и в каждом берётся только первая ошибка.
    /// </summary>
    private static IReadOnlyList<SqlSyntaxError> ByStatements(string sql)
    {
        var tokens = SqlLexer.Lex(sql).Where(t => t.Kind != TokenKind.Comment).ToList();
        var starts = StatementStarts(sql, tokens);
        var result = new List<SqlSyntaxError>();
        var from = 0;
        while (result.Count < MaxErrors)
        {
            var rest = Blank(sql, from);
            new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(rest), out var errors);
            if (errors.Count == 0)
                break;

            var error = errors[0];
            // Незакрытое съедает весь остаток — дальше искать нечего.
            if (error.Number is UnclosedString or UnclosedIdentifier or UnclosedComment)
            {
                var open = error.Number == UnclosedComment ? sql.LastIndexOf("/*", StringComparison.Ordinal) : error.Offset;
                result.Add(At(sql, open, true, Shorten(error.Message)));
                break;
            }

            var start = starts.LastOrDefault(s => s <= error.Offset && s >= from, from);
            var next = starts.FirstOrDefault(s => s > Math.Max(error.Offset, from), sql.Length);
            var statement = tokens.Where(t => t.Start >= start && t.Start < next).ToList();
            result.Add(SqlMistakes.Find(statement, error.Offset) is { } known
                ? Place(sql, known.Start, known.Start + known.Length, known.Message)
                : At(sql, error.Offset, false, Shorten(error.Message)));

            if (next >= sql.Length)
                break;
            from = next;
        }

        return result;
    }

    /// <summary>Всё до <paramref name="from"/> пробелами: позиции и номера строк остаются прежними.</summary>
    private static string Blank(string sql, int from) =>
        string.Create(sql.Length, (sql, from), static (span, state) =>
        {
            state.sql.CopyTo(span);
            for (var i = 0; i < state.from; i++)
            {
                if (span[i] is not ('\r' or '\n'))
                    span[i] = ' ';
            }
        });

    /// <summary>Откуда можно начать разбор заново: после «;», пустой строки или GO, вне BEGIN … END и CASE.</summary>
    private static List<int> StatementStarts(string sql, List<Token> tokens)
    {
        var starts = new List<int>();
        var blocks = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var previous = i > 0 ? tokens[i - 1] : (Token?)null;
            if (previous is { } before && blocks == 0)
            {
                var separated = before.Kind == TokenKind.Semicolon || Word(before, "GO")
                    || token.Kind == TokenKind.Word && Starters.Contains(token.Text)
                    && sql.AsSpan(before.End, token.Start - before.End).Count('\n') > 1
                    && before.Kind is not (TokenKind.Open or TokenKind.Comma)
                    && !Word(before, "UNION") && !Word(before, "ALL") && !Word(before, "EXCEPT") && !Word(before, "INTERSECT");
                if (separated)
                    starts.Add(token.Start);
            }

            var transaction = i + 1 < tokens.Count && (Word(tokens[i + 1], "TRAN") || Word(tokens[i + 1], "TRANSACTION"));
            if (Word(token, "CASE") || Word(token, "BEGIN") && !transaction)
                blocks++;
            else if (Word(token, "END") && blocks > 0)
                blocks--;
        }

        return starts;
    }

    private static bool Word(Token token, string word) =>
        token.Kind == TokenKind.Word && token.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private static SqlSyntaxError At(string sql, int offset, bool wholeLine, string message)
    {
        offset = Math.Clamp(offset, 0, sql.Length);

        // «Неожиданный конец»: подчёркивать нечего, берём последнее набранное.
        if (sql.AsSpan(offset).IsWhiteSpace())
        {
            offset = sql.TrimEnd().Length - 1;
            while (offset > 0 && IsWord(sql[offset]) && IsWord(sql[offset - 1]))
                offset--;
        }

        // Ошибка на переводе строки относится к следующему знаку.
        while (offset < sql.Length - 1 && sql[offset] is '\r' or '\n')
            offset++;

        var lineStart = offset == 0 ? 0 : sql.LastIndexOf('\n', offset - 1) + 1;
        var lineEnd = sql.IndexOf('\n', offset);
        lineEnd = lineEnd < 0 ? sql.Length : lineEnd;
        if (lineEnd > offset && sql[lineEnd - 1] == '\r')
            lineEnd--;

        var end = offset + 1;
        if (wholeLine)
        {
            end = lineEnd;
        }
        else if (IsWord(sql[offset]))
        {
            while (end < lineEnd && IsWord(sql[end]))
                end++;
        }

        return Place(sql, offset, end, message);
    }

    private static SqlSyntaxError Place(string sql, int offset, int end, string message)
    {
        var lineStart = offset == 0 ? 0 : sql.LastIndexOf('\n', offset - 1) + 1;
        var line = 1 + sql.AsSpan(0, lineStart).Count('\n');
        return new SqlSyntaxError(line, offset - lineStart + 1, Math.Max(1, end - offset), message);
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$';
}

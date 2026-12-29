using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

internal static class SqlComplexity
{
    private const int MaxSqlChars = 64 * 1024;

    private const int MaxTokens = 3_000;
    private const int MaxNesting = 100;

    /// <summary>
    /// Разбор рекурсивный: тысячи вложенных скобок или сложений переполнили бы стек и закрыли приложение.
    /// Поэтому до разбора считаются лексемы и глубина — самим лексером, он рекурсии не использует.
    /// </summary>
    internal static bool IsTooComplex(string sql)
    {
        if (sql.Length > MaxSqlChars)
            return true;
        int depth = 0, count = 0;
        foreach (var token in new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _))
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment:
                    continue;
                case TSqlTokenType.LeftParenthesis or TSqlTokenType.Case:
                    depth++;
                    break;
                case TSqlTokenType.RightParenthesis or TSqlTokenType.End:
                    depth--;
                    break;
            }

            if (++count > MaxTokens || depth > MaxNesting)
                return true;
        }

        return false;
    }
}

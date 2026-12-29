using System.Text;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

internal enum SqlLiteralKind
{
    Text,
    Number,
    Binary
}

/// <param name="Literals">Сколько литералов и похожих на личные данные имён заменено.</param>
internal sealed record CleanedSql(string Text, int Comments, int Literals);

/// <summary>Общая очистка SQL по лексемам: комментарии удаляются, литералы и подозрительные имена заменяются.</summary>
internal static class SqlTokenCleaner
{
    /// <param name="replace">Замена литерала; null — оставить как есть.</param>
    /// <returns>null — текст не разобран.</returns>
    public static CleanedSql? Clean(string sql, Func<SqlLiteralKind, string, string?> replace)
    {
        var fragment = new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0 || fragment?.ScriptTokenStream is null)
            return null;

        var result = new StringBuilder(sql.Length);
        var comments = 0;
        var literals = 0;
        foreach (var token in fragment.ScriptTokenStream)
        {
            var text = token.Text;
            if (string.IsNullOrEmpty(text))
                continue;

            switch (token.TokenType)
            {
                case TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment:
                    comments++;
                    // Пробел, чтобы соседние слова не склеились.
                    result.Append(' ');
                    continue;
                // "текст" при QUOTED_IDENTIFIER OFF — строка, а не имя; по тексту не отличить, поэтому скрываем.
                case TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral
                    or TSqlTokenType.AsciiStringOrQuotedIdentifier:
                    Literal(SqlLiteralKind.Text);
                    continue;
                case TSqlTokenType.HexLiteral:
                    Literal(SqlLiteralKind.Binary);
                    continue;
                case TSqlTokenType.Integer or TSqlTokenType.Numeric or TSqlTokenType.Real or TSqlTokenType.Money:
                    Literal(SqlLiteralKind.Number);
                    continue;
                case TSqlTokenType.WhiteSpace:
                    result.Append(text);
                    continue;
            }

            if (!AiPersonalFormats.IsMatch(text))
            {
                result.Append(text);
                continue;
            }

            literals++;
            result.Append(token.TokenType == TSqlTokenType.Variable ? "@скрыто" : $"[{AiPersonalFormats.Mask}]");
            continue;

            void Literal(SqlLiteralKind kind)
            {
                var replacement = replace(kind, text);
                if (replacement is not null)
                    literals++;
                result.Append(replacement ?? text);
            }
        }

        return new CleanedSql(result.ToString(), comments, literals);
    }
}

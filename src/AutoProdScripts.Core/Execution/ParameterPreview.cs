using System.Globalization;
using System.Text;
using AutoProdScripts.Core.Sql;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Execution;

/// <param name="Missing">Параметры, оставленные именами: значение не введено или не подходит под тип.</param>
/// <param name="Parsed">false — текст не разбирается, ничего не подставлено.</param>
public sealed record PreviewText(string Sql, IReadOnlyList<string> Missing, bool Parsed);

/// <summary>
/// Скрипт со значениями вместо параметров — только чтобы посмотреть и скопировать.
/// Выполняется не он: на сервер значения уходят отдельно, параметрами.
/// </summary>
public static class ParameterPreview
{
    public static PreviewText Substitute(string sql, IEnumerable<SqlParameterValue> values)
    {
        var batches = ReadOnlyValidator.Analyze(sql).Batches;
        if (batches.Count == 0)
            return new PreviewText(sql, [], Parsed: string.IsNullOrWhiteSpace(sql));

        var literals = values.ToDictionary(v => v.Name, Literal, StringComparer.OrdinalIgnoreCase);
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        var missing = new List<string>();
        var result = new StringBuilder(sql.Length);
        var copied = 0;
        var from = 0;
        foreach (var batch in batches)
        {
            var start = sql.IndexOf(batch.Text, from, StringComparison.Ordinal);
            var end = from = start + batch.Text.Length;
            // Только внешние для своего пакета: объявленные через DECLARE остаются переменными.
            var external = batch.Parameters.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var token in tokens.Where(t => t.TokenType == TSqlTokenType.Variable
                                                    && t.Offset >= start && t.Offset < end && external.Contains(t.Text)))
            {
                if (literals.GetValueOrDefault(token.Text) is not { } literal)
                {
                    if (!missing.Contains(token.Text, StringComparer.OrdinalIgnoreCase))
                        missing.Add(token.Text);
                    continue;
                }

                result.Append(sql, copied, token.Offset - copied).Append(literal);
                copied = token.Offset + token.Text.Length;
            }
        }

        result.Append(sql, copied, sql.Length - copied);
        return new PreviewText(result.ToString(), missing, Parsed: true);
    }

    /// <returns>Литерал T-SQL; null — значение не подходит под тип.</returns>
    private static string? Literal(SqlParameterValue value)
    {
        object converted;
        try
        {
            converted = value.ToSqlParameter().Value;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            return null;
        }

        var invariant = CultureInfo.InvariantCulture;
        return converted switch
        {
            DBNull => "NULL",
            string text => (value.Kind == SqlParameterKind.VarChar ? "'" : "N'") + text.Replace("'", "''") + "'",
            bool flag => flag ? "1" : "0",
            // Эти записи дат сервер понимает одинаково при любых настройках языка.
            DateTime date when value.Kind == SqlParameterKind.Date => $"'{date.ToString("yyyyMMdd", invariant)}'",
            DateTime date => $"'{date.ToString("yyyy-MM-ddTHH:mm:ss", invariant)}'",
            Guid guid => $"'{guid}'",
            // Скобки у отрицательных: «-@a» не должно превратиться в комментарий «--5».
            IFormattable number => number.ToString(null, invariant) is var digits && digits.StartsWith('-')
                ? $"({digits})"
                : digits,
            _ => null
        };
    }
}

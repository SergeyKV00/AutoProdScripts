using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Ai;

/// <param name="Text">null — SQL не разобран, и хранить можно только его длину.</param>
public sealed record SanitizedSql(string? Text, int Length);

/// <summary>Готовит SQL к записи в историю: без значений и комментариев.</summary>
public static class AiSqlSanitizer
{
    public static SanitizedSql Sanitize(string sql)
    {
        // «Иванов Иван» парсер принимает за вызов процедуры — проверка редактора считает это ошибкой.
        var cleaned = SqlSyntax.Check(sql).Count > 0
            ? null
            : SqlTokenCleaner.Clean(sql, (kind, _) => kind == SqlLiteralKind.Text ? "'?'" : "0");
        return new SanitizedSql(cleaned?.Text, sql.Length);
    }
}

namespace AutoProdScripts.Core.Completion;

/// <summary>Ключевые слова и встроенные функции T-SQL для подсказок.</summary>
public static class SqlKeywords
{
    /// <summary>Предлагаются в выражениях и в начале инструкции.</summary>
    public static readonly IReadOnlyList<string> Suggested =
    [
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "IN", "EXISTS", "BETWEEN", "LIKE", "IS", "NULL",
        "JOIN", "INNER JOIN", "LEFT JOIN", "RIGHT JOIN", "FULL JOIN", "CROSS JOIN", "CROSS APPLY", "OUTER APPLY", "ON",
        "GROUP BY", "ORDER BY", "HAVING", "DISTINCT", "TOP", "AS", "ASC", "DESC", "UNION", "UNION ALL", "EXCEPT", "INTERSECT",
        "CASE", "WHEN", "THEN", "ELSE", "END", "WITH", "NOLOCK", "OVER", "PARTITION BY", "ROWS", "OFFSET", "FETCH NEXT",
        "DECLARE", "SET", "INTO", "INSERT", "VALUES", "UPDATE", "DELETE", "EXEC", "USE", "IF", "BEGIN", "WHILE",
        "CREATE TABLE", "DROP TABLE", "TRUNCATE TABLE", "OPTION", "RECOMPILE"
    ];

    /// <summary>Встроенные функции.</summary>
    public static readonly IReadOnlyList<string> Functions =
    [
        "COUNT", "SUM", "AVG", "MIN", "MAX", "STRING_AGG", "COUNT_BIG",
        "ISNULL", "COALESCE", "NULLIF", "IIF", "CAST", "CONVERT", "TRY_CAST", "TRY_CONVERT", "TRY_PARSE", "FORMAT",
        "LEN", "DATALENGTH", "LEFT", "RIGHT", "SUBSTRING", "CHARINDEX", "PATINDEX", "REPLACE", "STUFF", "UPPER", "LOWER",
        "LTRIM", "RTRIM", "TRIM", "CONCAT", "CONCAT_WS", "REPLICATE", "REVERSE", "STRING_SPLIT", "QUOTENAME",
        "GETDATE", "SYSDATETIME", "GETUTCDATE", "DATEADD", "DATEDIFF", "DATEPART", "DATENAME", "EOMONTH", "DATEFROMPARTS",
        "YEAR", "MONTH", "DAY", "ABS", "ROUND", "CEILING", "FLOOR", "POWER", "SQRT",
        "ROW_NUMBER", "RANK", "DENSE_RANK", "NTILE", "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE",
        "NEWID", "OBJECT_ID", "DB_NAME", "SCHEMA_NAME", "JSON_VALUE", "JSON_QUERY", "OPENJSON", "ISJSON"
    ];

    // Слова, которые не могут быть алиасом или именем таблицы без скобок.
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "BEGIN", "BETWEEN", "BY", "CASE", "CROSS", "DECLARE", "DEFAULT",
        "DELETE", "DESC", "DISTINCT", "DROP", "ELSE", "END", "EXCEPT", "EXEC", "EXECUTE", "EXISTS", "FETCH", "FOR", "FROM",
        "FULL", "GO", "GROUP", "HAVING", "IF", "IN", "INNER", "INSERT", "INTERSECT", "INTO", "IS", "JOIN", "LEFT", "LIKE",
        "NOT", "NULL", "OFFSET", "ON", "OPTION", "OR", "ORDER", "OUTER", "OUTPUT", "OVER", "PIVOT", "RIGHT", "SELECT", "SET",
        "TABLE", "THEN", "TOP", "UNION", "UNPIVOT", "UPDATE", "USE", "VALUES", "WHEN", "WHERE", "WHILE", "WITH", "APPLY",
        "CREATE", "TRUNCATE", "RETURN", "PERCENT", "ROWS", "CROSS"
    };

    public static bool IsReserved(string word) => Reserved.Contains(word);

    /// <summary>Имя в том виде, в каком его можно вставить в текст: в [скобках], если иначе нельзя.</summary>
    public static string QuoteIfNeeded(string name)
    {
        var plain = name.Length > 0
                    && (char.IsLetter(name[0]) || name[0] == '_')
                    && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '$' or '@' or '#')
                    && !IsReserved(name);
        return plain ? name : "[" + name.Replace("]", "]]") + "]";
    }
}

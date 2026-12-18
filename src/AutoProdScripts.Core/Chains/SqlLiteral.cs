using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Chains;

/// <summary>Значение литералом T-SQL: для текста скрипта, который пользователь проверит и выполнит сам.</summary>
public static partial class SqlLiteral
{
    // «\» перед переводом строки внутри литерала сервер считает переносом строки кода и выбрасывает.
    [GeneratedRegex(@"(?<=\\)(?=[\r\n])")]
    private static partial Regex LineContinuation();

    /// <param name="type">Тип колонки или параметра, из которого взято значение.</param>
    /// <exception cref="FormatException">Записать нельзя. Самого значения в сообщении нет.</exception>
    public static string Format(object? value, SqlDbType type)
    {
        var invariant = CultureInfo.InvariantCulture;
        return (type, value) switch
        {
            (_, null or DBNull) => "NULL",
            // Обычный литерал не испортит только ASCII: остальное зависит от collation базы. Зато с ним
            // сервер использует индекс по колонке varchar.
            (SqlDbType.Char or SqlDbType.VarChar, string text) => Text(text, national: !text.All(char.IsAscii)),
            (SqlDbType.NChar or SqlDbType.NVarChar, string text) => Text(text, national: true),
            (SqlDbType.Bit, bool flag) => flag ? "1" : "0",
            (SqlDbType.TinyInt or SqlDbType.SmallInt or SqlDbType.Int or SqlDbType.BigInt,
                byte or short or int or long) => ((IFormattable)value).ToString(null, invariant),
            (SqlDbType.Decimal or SqlDbType.Money or SqlDbType.SmallMoney, decimal number) => number.ToString(invariant),
            (SqlDbType.Float, double number) => Float(number),
            // Через double: 0.1E0 на сервере — не то же число, что real 0.1.
            (SqlDbType.Real, float number) => Float(number),
            // Эти записи сервер понимает одинаково при любом языке и DATEFORMAT.
            (SqlDbType.Date, DateTime date) => $"'{date.ToString("yyyyMMdd", invariant)}'",
            (SqlDbType.SmallDateTime or SqlDbType.DateTime or SqlDbType.DateTime2, DateTime date) =>
                $"'{date.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", invariant)}'",
            (SqlDbType.DateTimeOffset, DateTimeOffset date) =>
                $"'{date.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", invariant)}'",
            (SqlDbType.Time, TimeSpan time) => $"'{new DateTime(time.Ticks).ToString("HH:mm:ss.FFFFFFF", invariant)}'",
            (SqlDbType.UniqueIdentifier, Guid guid) => $"'{guid}'",
            (SqlDbType.Binary or SqlDbType.VarBinary, byte[] bytes) => "0x" + Convert.ToHexString(bytes),
            // Сюда попадает и «<не удалось прочитать …>» вместо числа, не поместившегося в тип .NET.
            _ => throw new FormatException("значение этого типа подставить нельзя")
        };
    }

    private static string Float(double number)
    {
        var text = number.ToString("R", CultureInfo.InvariantCulture);
        // Без экспоненты литерал был бы decimal.
        return text.Contains('E') ? text : text + "E0";
    }

    private static string Text(string text, bool national)
    {
        if (text.Contains('\0'))
            throw new FormatException("в строке есть знак с кодом 0, в текст скрипта его не записать");

        var prefix = national ? "N'" : "'";
        var parts = LineContinuation().Split(text).Select(part => prefix + part.Replace("'", "''") + "'").ToList();
        if (parts.Count == 1)
            return parts[0];

        // Сложение коротких строк обрезало бы результат на 4000 (8000) знаках.
        if (text.Length > 4000)
            parts.Insert(0, $"CAST({prefix}' AS {(national ? "nvarchar" : "varchar")}(max))");
        return $"({string.Join(" + ", parts)})";
    }
}

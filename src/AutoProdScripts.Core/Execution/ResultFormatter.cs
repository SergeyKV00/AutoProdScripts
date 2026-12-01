using System.Globalization;
using System.Text;

namespace AutoProdScripts.Core.Execution;

public static class ResultFormatter
{
    public static string Format(object? value) => value switch
    {
        null or DBNull => "NULL",
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture),
        bool flag => flag ? "1" : "0",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    /// <summary>Сколько знаков значения получает ячейка обычной колонки: на экране помещается меньше.</summary>
    public const int CellPreviewLength = 150;

    private const int MaxCellPreviewLength = 1500;

    /// <summary>Сколько знаков нужно ячейке колонки такой ширины: растянутая мышью показывает больше.</summary>
    public static int PreviewLength(double columnWidth)
    {
        // До 520 точек хватает обычного; дальше — по знаку на каждые 3 точки, шагами.
        if (!(columnWidth > 520))
            return CellPreviewLength;
        var steps = (int)Math.Ceiling(Math.Min(columnWidth, 100_000) / 3 / CellPreviewLength);
        return Math.Min(steps * CellPreviewLength, MaxCellPreviewLength);
    }

    /// <summary>
    /// Значение для показа в ячейке: одной строкой и только начало. Таблица, получив значение целиком
    /// (XML, длинный текст), заново размечает его при каждой прокрутке. Копирование и экспорт берут полное.
    /// </summary>
    public static string ToCell(object? value, int limit = CellPreviewLength)
    {
        // Длинные двоичные данные не переводим в текст целиком ради первых знаков.
        var text = value is byte[] bytes && bytes.Length > limit / 2
            ? "0x" + Convert.ToHexString(bytes, 0, limit / 2)
            : Format(value);

        if (text.Length > limit)
        {
            // Суррогатную пару не разрезаем.
            var length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
            text = text[..length] + "…";
        }

        return text.AsSpan().IndexOfAny('\r', '\n', '\t') < 0
            ? text
            : text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
    }

    /// <summary>CSV для русского Excel: разделитель «;». NULL — пустая ячейка.</summary>
    public static string ToCsv(QueryResultSet result)
    {
        var csv = new StringBuilder();
        csv.AppendJoin(';', result.Columns.Select(c => Escape(Neutralize(c)))).Append("\r\n");
        foreach (var row in result.Rows)
        {
            csv.AppendJoin(';', row.Select(v => v switch
            {
                null => string.Empty,
                string text => Escape(Neutralize(text)),
                _ => Escape(Format(v))
            })).Append("\r\n");
        }

        return csv.ToString();
    }

    /// <summary>
    /// Текст для буфера обмена из выделенных ячеек. Одна ячейка — само значение, как есть: без заголовка,
    /// кавычек и переноса в конце. Несколько — строки через перенос, колонки через табуляцию
    /// (вставляется в Excel по ячейкам); значение с табуляцией, переносом или кавычкой берётся в кавычки.
    /// </summary>
    /// <param name="cells">Выделенные ячейки: индекс строки и колонки в наборе.</param>
    /// <param name="columnOrder">Порядок колонок на экране (индексы набора); null — как в наборе.</param>
    public static string ToClipboard(
        QueryResultSet result,
        IEnumerable<(int Row, int Column)> cells,
        bool includeHeader,
        IReadOnlyList<int>? columnOrder = null)
    {
        var selected = cells.Distinct().ToList();
        if (selected.Count == 0)
            return string.Empty;

        var position = new Dictionary<int, int>();
        var order = columnOrder ?? Enumerable.Range(0, result.Columns.Count).ToList();
        for (var i = 0; i < order.Count; i++)
            position.TryAdd(order[i], i);
        int Position(int column) => position.TryGetValue(column, out var p) ? p : int.MaxValue;

        if (selected.Count == 1 && !includeHeader)
        {
            var (row, column) = selected[0];
            return Format(result.Rows[row][column]);
        }

        // Колонки — все, что выделены хотя бы в одной строке: таблица остаётся прямоугольной.
        var columns = selected.Select(c => c.Column).Distinct().OrderBy(Position).ThenBy(c => c).ToList();
        var byRow = selected.GroupBy(c => c.Row).OrderBy(g => g.Key)
            .Select(g => (Row: g.Key, Columns: g.Select(c => c.Column).ToHashSet()))
            .ToList();

        var lines = new List<string>(byRow.Count + 1);
        if (includeHeader)
            lines.Add(string.Join(Tab, columns.Select(c => Quote(result.Columns[c]))));
        foreach (var (row, used) in byRow)
        {
            lines.Add(string.Join(Tab, columns.Select(c =>
                used.Contains(c) ? Quote(Format(result.Rows[row][c])) : string.Empty)));
        }

        return string.Join(LineBreak, lines);
    }

    private const string LineBreak = "\r\n";
    private const char Tab = '\t';

    private static string Quote(string text) =>
        text.IndexOfAny([Tab, '\r', '\n', '"']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";

    // Excel исполняет ячейки, начинающиеся с = + - @, как формулы.
    private static string Neutralize(string text)
    {
        if (text.Length == 0 || text[0] is not ('=' or '+' or '-' or '@' or '\t' or '\r'))
            return text;
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out _) ? text : "'" + text;
    }

    private static string Escape(string text) =>
        text.IndexOfAny([';', '"', '\r', '\n']) < 0 ? text : $"\"{text.Replace("\"", "\"\"")}\"";
}

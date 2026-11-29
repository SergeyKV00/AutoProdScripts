using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace AutoProdScripts.Core.Execution;

/// <param name="Columns">Номера выгружаемых колонок набора в нужном порядке; null — все как есть.</param>
public sealed record ExcelSheet(string Name, QueryResultSet Result, IReadOnlyList<int>? Columns = null);

/// <summary>
/// Пишет результаты в .xlsx. Типы не угадываются: каждая ячейка — текст (и формат ячейки «Текстовый»),
/// поэтому ведущие нули, длинные номера и даты Excel не переделывает, а «=…» не становится формулой.
/// NULL — текст «NULL», как в таблице результатов, поэтому он отличается от пустой строки.
/// </summary>
public static class ExcelWriter
{
    /// <summary>Предел Excel на длину текста в ячейке.</summary>
    public const int MaxCellLength = 32_767;

    /// <summary>Строк данных на листе: предел Excel минус заголовок.</summary>
    public const int MaxRowsPerSheet = 1_048_575;

    private const int MaxColumns = 16_384;
    private const int MaxSheetName = 31;

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <returns>Сколько значений пришлось обрезать до <see cref="MaxCellLength"/>.</returns>
    /// <param name="rowsPerSheet">Не поместившиеся строки переносятся на следующий лист.</param>
    public static int Write(Stream stream, IReadOnlyList<ExcelSheet> sheets, int rowsPerSheet = MaxRowsPerSheet)
    {
        if (sheets.Count == 0)
            throw new ArgumentException("Нет данных для экспорта.", nameof(sheets));
        var columns = sheets.Select(s => s.Columns ?? Enumerable.Range(0, s.Result.Columns.Count).ToList()).ToList();
        if (columns.Any(c => c.Count > MaxColumns))
            throw new InvalidOperationException($"В Excel помещается не больше {MaxColumns} колонок.");

        var parts = new List<(string Name, QueryResultSet Set, IReadOnlyList<int> Columns, int From, int Count)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sheet, shown) in sheets.Zip(columns))
        {
            var from = 0;
            do
            {
                var count = Math.Min(rowsPerSheet, sheet.Result.Rows.Count - from);
                parts.Add((SheetName(sheet.Name, used), sheet.Result, shown, from, count));
                from += count;
            } while (from < sheet.Result.Rows.Count);
        }

        var cut = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        WriteContentTypes(zip, parts.Count);
        WriteRootRelationships(zip);
        WriteWorkbook(zip, parts.Select(p => p.Name).ToList());
        WriteStyles(zip);
        for (var i = 0; i < parts.Count; i++)
            cut += WriteSheet(zip, i + 1, parts[i].Set, parts[i].Columns, parts[i].From, parts[i].Count);
        return cut;
    }

    /// <summary>Имена листов по умолчанию из названий результатов: допустимые для Excel и без повторов.</summary>
    /// <param name="reserved">Имена, которые уже заняты.</param>
    public static IReadOnlyList<string> DefaultSheetNames(IEnumerable<string> titles, params string[] reserved)
    {
        var used = new HashSet<string>(reserved, StringComparer.OrdinalIgnoreCase);
        return titles.Select(t => SheetName(t, used)).ToList();
    }

    /// <summary>Чем не годится введённое имя листа; null — годится. Повторы проверяет вызывающий.</summary>
    public static string? SheetNameError(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Введите имя листа.";
        if (name.Length > MaxSheetName)
            return $"Имя листа не может быть длиннее {MaxSheetName} знака.";
        if (name.Any(IsForbidden))
            return @"В имени листа нельзя использовать [ ] : * ? / \ и переносы.";
        if (name.StartsWith('\'') || name.EndsWith('\''))
            return "Имя листа не может начинаться или заканчиваться апострофом.";
        return name.Equals("History", StringComparison.OrdinalIgnoreCase)
            ? "Имя «History» занято самим Excel."
            : null;
    }

    private static bool IsForbidden(char c) => c is '[' or ']' or ':' or '*' or '?' or '/' or '\\' || char.IsControl(c);

    /// <summary>Имя листа по правилам Excel: без []:*?/\, не длиннее 31 знака, без повторов.</summary>
    private static string SheetName(string name, HashSet<string> used)
    {
        var clean = new string(name.Select(c => IsForbidden(c) ? ' ' : c).ToArray()).Trim().Trim('\'').Trim();
        if (clean.Length == 0 || clean.Equals("History", StringComparison.OrdinalIgnoreCase))
            clean = "Лист";

        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? string.Empty : $" ({number})";
            var head = Cut(clean, MaxSheetName - suffix.Length).TrimEnd(' ', '\'');
            var candidate = head + suffix;
            if (used.Add(candidate))
                return candidate;
        }
    }

    // Не разрывает суррогатную пару пополам.
    private static string Cut(string text, int length)
    {
        if (text.Length <= length)
            return text;
        return text[..(char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }

    private static string CellText(object? value) => value switch
    {
        string text => text,
        // Обычный формат показывает миллисекунды; у datetime2 знаков больше — не теряем их.
        DateTime date when date.Ticks % TimeSpan.TicksPerMillisecond != 0 =>
            date.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTimeOffset date when date.Ticks % TimeSpan.TicksPerMillisecond != 0 =>
            date.ToString("yyyy-MM-dd HH:mm:ss.fffffff zzz", CultureInfo.InvariantCulture),
        _ => ResultFormatter.Format(value)
    };

    private static int WriteSheet(
        ZipArchive zip, int number, QueryResultSet set, IReadOnlyList<int> columns, int from, int count)
    {
        var cut = 0;
        using var xml = Open(zip, $"xl/worksheets/sheet{number}.xml");
        xml.WriteStartElement("worksheet", Main);

        // Заголовок остаётся на месте при прокрутке.
        xml.WriteStartElement("sheetViews", Main);
        xml.WriteStartElement("sheetView", Main);
        xml.WriteAttributeString("workbookViewId", "0");
        xml.WriteStartElement("pane", Main);
        xml.WriteAttributeString("ySplit", "1");
        xml.WriteAttributeString("topLeftCell", "A2");
        xml.WriteAttributeString("activePane", "bottomLeft");
        xml.WriteAttributeString("state", "frozen");
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();

        if (columns.Count > 0)
        {
            xml.WriteStartElement("cols", Main);
            for (var i = 0; i < columns.Count; i++)
            {
                var column = (i + 1).ToString(CultureInfo.InvariantCulture);
                xml.WriteStartElement("col", Main);
                xml.WriteAttributeString("min", column);
                xml.WriteAttributeString("max", column);
                xml.WriteAttributeString("width", Width(set, columns[i], from, count).ToString(CultureInfo.InvariantCulture));
                // Дописанное в колонку вручную тоже останется текстом.
                xml.WriteAttributeString("style", "1");
                xml.WriteAttributeString("customWidth", "1");
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
        }

        xml.WriteStartElement("sheetData", Main);
        xml.WriteStartElement("row", Main);
        foreach (var i in columns)
            cut += WriteCell(xml, set.Columns[i], style: "2");
        xml.WriteEndElement();

        for (var r = from; r < from + count; r++)
        {
            xml.WriteStartElement("row", Main);
            foreach (var i in columns)
                cut += WriteCell(xml, CellText(set.Rows[r][i]), style: "1");
            xml.WriteEndElement();
        }

        xml.WriteEndElement();

        // Без этого Excel ставит на каждую «числовую» ячейку предупреждение «число сохранено как текст».
        xml.WriteStartElement("ignoredErrors", Main);
        xml.WriteStartElement("ignoredError", Main);
        xml.WriteAttributeString("sqref", "A1:XFD1048576");
        xml.WriteAttributeString("numberStoredAsText", "1");
        xml.WriteEndElement();
        xml.WriteEndElement();

        xml.WriteEndElement();
        return cut;
    }

    // Ячейки идут подряд без адресов, поэтому пишется каждая.
    private static int WriteCell(XmlWriter xml, string text, string style)
    {
        xml.WriteStartElement("c", Main);
        xml.WriteAttributeString("s", style);
        var cut = 0;
        if (text.Length > MaxCellLength)
        {
            text = Cut(text, MaxCellLength);
            cut = 1;
        }

        xml.WriteAttributeString("t", "inlineStr");
        xml.WriteStartElement("is", Main);
        xml.WriteStartElement("t", Main);
        xml.WriteAttributeString("xml", "space", null, "preserve");
        xml.WriteString(Escape(text));
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        return cut;
    }

    // Знаки, которых не может быть в XML (и «\r», который XML заменил бы), Excel хранит как _xHHHH_.
    // Поэтому такой же текст из данных нужно экранировать, иначе Excel примет его за код знака.
    private static string Escape(string text)
    {
        StringBuilder? result = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            var plain = c == '_' ? !LooksLikeCode(text, i) : pair || (c != '\r' && XmlConvert.IsXmlChar(c));
            if (plain)
            {
                result?.Append(c);
                if (pair)
                    result?.Append(text[i + 1]);
            }
            else
            {
                result ??= new StringBuilder(text, 0, i, text.Length + 16);
                result.Append("_x").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
            }

            if (pair)
                i++;
        }

        return result?.ToString() ?? text;
    }

    private static bool LooksLikeCode(string text, int i) =>
        i + 6 < text.Length && text[i + 1] == 'x' && text[i + 6] == '_'
        && char.IsAsciiHexDigit(text[i + 2]) && char.IsAsciiHexDigit(text[i + 3])
        && char.IsAsciiHexDigit(text[i + 4]) && char.IsAsciiHexDigit(text[i + 5]);

    // Ширина по первым строкам: весь набор ради этого не просматриваем.
    private static int Width(QueryResultSet set, int column, int from, int count)
    {
        var length = set.Columns[column].Length;
        for (var r = from; r < from + Math.Min(count, 200); r++)
        {
            // Двоичные значения целиком в строку ради ширины не превращаем.
            length = Math.Max(length, set.Rows[r][column] is byte[] bytes
                ? Math.Min(bytes.Length, 30) * 2 + 2
                : CellText(set.Rows[r][column]).Length);
        }

        return Math.Clamp(length + 2, 8, 60);
    }

    private static void WriteContentTypes(ZipArchive zip, int sheets)
    {
        const string types = "http://schemas.openxmlformats.org/package/2006/content-types";
        const string office = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
        using var xml = Open(zip, "[Content_Types].xml");
        xml.WriteStartElement("Types", types);

        void Add(string element, string key, string value, string type)
        {
            xml.WriteStartElement(element, types);
            xml.WriteAttributeString(key, value);
            xml.WriteAttributeString("ContentType", type);
            xml.WriteEndElement();
        }

        Add("Default", "Extension", "rels", "application/vnd.openxmlformats-package.relationships+xml");
        Add("Default", "Extension", "xml", "application/xml");
        Add("Override", "PartName", "/xl/workbook.xml", office + "sheet.main+xml");
        Add("Override", "PartName", "/xl/styles.xml", office + "styles+xml");
        for (var i = 1; i <= sheets; i++)
            Add("Override", "PartName", $"/xl/worksheets/sheet{i}.xml", office + "worksheet+xml");
        xml.WriteEndElement();
    }

    private static void WriteRootRelationships(ZipArchive zip)
    {
        using var xml = Open(zip, "_rels/.rels");
        xml.WriteStartElement("Relationships", PackageRelationships);
        WriteRelationship(xml, "rId1", Relationships + "/officeDocument", "xl/workbook.xml");
        xml.WriteEndElement();
    }

    private static void WriteWorkbook(ZipArchive zip, IReadOnlyList<string> names)
    {
        using (var xml = Open(zip, "xl/workbook.xml"))
        {
            xml.WriteStartElement("workbook", Main);
            xml.WriteStartElement("sheets", Main);
            for (var i = 0; i < names.Count; i++)
            {
                xml.WriteStartElement("sheet", Main);
                xml.WriteAttributeString("name", names[i]);
                xml.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
                xml.WriteAttributeString("r", "id", Relationships, $"rId{i + 1}");
                xml.WriteEndElement();
            }

            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        using var links = Open(zip, "xl/_rels/workbook.xml.rels");
        links.WriteStartElement("Relationships", PackageRelationships);
        for (var i = 1; i <= names.Count; i++)
            WriteRelationship(links, $"rId{i}", Relationships + "/worksheet", $"worksheets/sheet{i}.xml");
        WriteRelationship(links, $"rId{names.Count + 1}", Relationships + "/styles", "styles.xml");
        links.WriteEndElement();
    }

    private static void WriteRelationship(XmlWriter xml, string id, string type, string target)
    {
        xml.WriteStartElement("Relationship", PackageRelationships);
        xml.WriteAttributeString("Id", id);
        xml.WriteAttributeString("Type", type);
        xml.WriteAttributeString("Target", target);
        xml.WriteEndElement();
    }

    // Стили: 0 — обычный, 1 — текстовый (формат 49 «@»), 2 — текстовый жирный для заголовка.
    private static void WriteStyles(ZipArchive zip)
    {
        using var xml = Open(zip, "xl/styles.xml");
        xml.WriteRaw($"""
            <styleSheet xmlns="{Main}">
            <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
            <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
            <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
            <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
            <cellXfs count="3">
            <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
            <xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
            <xf numFmtId="49" fontId="1" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyFont="1"/>
            </cellXfs>
            <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """);
    }

    private static XmlWriter Open(ZipArchive zip, string path) =>
        XmlWriter.Create(
            zip.CreateEntry(path, CompressionLevel.Fastest).Open(),
            new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = true });
}

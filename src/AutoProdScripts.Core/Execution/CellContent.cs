using System.Text;
using System.Text.Json;
using System.Xml;

namespace AutoProdScripts.Core.Execution;

public enum CellContentKind
{
    Json,
    Xml
}

/// <summary>Текст для просмотра. С ошибкой — исходный, как есть.</summary>
public sealed record CellContentView(string Text, string? Error);

/// <summary>Просмотр значения ячейки как JSON или XML: с отступами, сами значения не меняются.</summary>
public static class CellContent
{
    // Так сервер называет единственную колонку у FOR JSON и FOR XML.
    private const string ForJsonColumn = "JSON_F52E2B61-18A1-11d1-B105-00805F49916B";
    private const string ForXmlColumn = "XML_F52E2B61-18A1-11d1-B105-00805F49916B";

    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 1000 };

    /// <summary>
    /// Текст ячейки; null — в ней не текст. Ответ FOR JSON / FOR XML сервер режет на строки
    /// примерно по 2000 знаков: он собирается целиком, какую бы строку ни выбрали.
    /// </summary>
    public static string? TextOf(QueryResultSet set, int row, int column)
    {
        if (set.Rows[row][column] is not string text)
            return null;
        var split = set.Columns.Count == 1 && set.RowGroups is null && set.Columns[0] is ForJsonColumn or ForXmlColumn;
        return split ? string.Concat(set.Rows.Select(r => r[0] as string)) : text;
    }

    /// <summary>На что похож текст по первому знаку; сам разбор — в <see cref="Format"/>.</summary>
    public static CellContentKind? Guess(string? text)
    {
        foreach (var c in text ?? string.Empty)
        {
            if (char.IsWhiteSpace(c) || c == ByteOrderMark)
                continue;
            return c switch
            {
                '{' or '[' => CellContentKind.Json,
                '<' => CellContentKind.Xml,
                _ => null
            };
        }

        return null;
    }

    public static CellContentView Format(string text, CellContentKind kind)
    {
        var source = text.TrimStart(ByteOrderMark);
        return kind == CellContentKind.Json ? FormatJson(source) : FormatXml(source);
    }

    private const char ByteOrderMark = '\uFEFF';

    private static CellContentView FormatJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            return new(text, "Это не JSON: ошибка " + JsonPlace(text, ex) + ".");
        }
        catch (ArgumentException)
        {
            // Непарный суррогат.
            return new(text, "Это не JSON: в тексте повреждённые символы.");
        }

        return new(IndentJson(text), null);
    }

    // Разбирать и записывать заново нельзя: изменились бы числа и экранирование. Меняем только пробелы между знаками.
    private static string IndentJson(string json)
    {
        var result = new StringBuilder(json.Length + json.Length / 4);
        var depth = 0;
        var inString = false;
        void NewLine() => result.Append("\r\n").Append(' ', depth * 2);

        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                result.Append(c);
                if (c == '\\')
                    result.Append(json[++i]);
                else if (c == '"')
                    inString = false;
                continue;
            }

            switch (c)
            {
                case ' ' or '\t' or '\r' or '\n':
                    break;
                case '{' or '[':
                    result.Append(c);
                    var next = i + 1;
                    while (json[next] is ' ' or '\t' or '\r' or '\n')
                        next++;
                    if (json[next] is '}' or ']')
                    {
                        result.Append(json[next]);
                        i = next;
                    }
                    else
                    {
                        depth++;
                        NewLine();
                    }

                    break;
                case '}' or ']':
                    depth--;
                    NewLine();
                    result.Append(c);
                    break;
                case ',':
                    result.Append(c);
                    NewLine();
                    break;
                case ':':
                    result.Append(": ");
                    break;
                default:
                    inString = c == '"';
                    result.Append(c);
                    break;
            }
        }

        return result.ToString();
    }

    private static string JsonPlace(string text, JsonException error)
    {
        var line = (int)(error.LineNumber ?? 0);
        var start = 0;
        for (var i = 0; i < line; i++)
            start = text.IndexOf('\n', start) + 1;

        // Место сообщается в байтах UTF-8, а нужно — в знаках.
        var bytes = error.BytePositionInLine ?? 0;
        var position = start;
        while (position < text.Length && bytes > 0)
        {
            var length = char.IsHighSurrogate(text[position]) && position + 1 < text.Length ? 2 : 1;
            bytes -= Encoding.UTF8.GetByteCount(text.AsSpan(position, length));
            position += length;
        }

        return Place(line + 1, position - start + 1);
    }

    private static CellContentView FormatXml(string text)
    {
        // Тип xml допускает несколько корневых элементов — поэтому Fragment. Внешние ссылки и DTD не читаются.
        var reading = new XmlReaderSettings
        {
            ConformanceLevel = ConformanceLevel.Fragment,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true
        };
        var writing = new XmlWriterSettings
        {
            ConformanceLevel = ConformanceLevel.Fragment,
            Indent = true,
            IndentChars = "  ",
            OmitXmlDeclaration = true
        };

        try
        {
            var result = new StringBuilder(text.Length + text.Length / 4);
            using (var reader = XmlReader.Create(new StringReader(text), reading))
            using (var writer = XmlWriter.Create(result, writing))
            {
                reader.Read();
                while (!reader.EOF)
                {
                    if (reader.NodeType == XmlNodeType.XmlDeclaration)
                    {
                        // Сам писатель заменил бы кодировку на свою.
                        result.Append("<?xml ").Append(reader.Value).Append("?>\r\n");
                        reader.Read();
                    }
                    else
                    {
                        writer.WriteNode(reader, defattr: false);
                    }
                }
            }

            return new(result.ToString(), null);
        }
        catch (XmlException ex)
        {
            return new(text, "Это не XML: ошибка " + Place(ex.LineNumber, ex.LinePosition) + ".");
        }
        catch (ArgumentException)
        {
            return new(text, "Это не XML: в тексте недопустимые символы.");
        }
    }

    private static string Place(int line, int position) => $"в строке {line}, позиция {position}";
}

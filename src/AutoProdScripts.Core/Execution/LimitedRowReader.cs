using System.Data.Common;
using System.Text;
using System.Xml;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Execution;

/// <summary>Почему набор неполный. Причин может быть несколько.</summary>
[Flags]
public enum ResultTruncation
{
    None = 0,

    /// <summary>Достигнут лимит строк.</summary>
    Rows = 1,

    /// <summary>Достигнут предел размера возвращаемого результата.</summary>
    Bytes = 2,

    /// <summary>Есть ячейки, показанные не целиком (<see cref="QueryResultSet.TruncatedCells"/>).</summary>
    Cell = 4,

    /// <summary>Достигнут предел прочитанного с сервера, включая отброшенное.</summary>
    Read = 8
}

/// <summary>Пределы одного запуска; счётчики общие на все его наборы. 0 — предела нет.</summary>
internal sealed class ReadLimits
{
    private readonly long _maxResultBytes;
    private readonly long _maxReadBytes;
    private long _kept;
    private long _read;

    private ReadLimits(QueryRequest request)
    {
        MaxCellChars = request.MaxCellChars;
        _maxResultBytes = request.MaxResultBytes;
        _maxReadBytes = request.MaxReadBytes;
    }

    public int MaxCellChars { get; }

    /// <returns>null — пределы выключены, чтение обычное.</returns>
    public static ReadLimits? From(QueryRequest request)
    {
        if (request.MaxCellChars < 0 || request.MaxResultBytes < 0 || request.MaxReadBytes < 0)
            throw new InvalidOperationException("Пределы чтения не могут быть отрицательными.");
        return request.MaxCellChars == 0 && request.MaxResultBytes == 0 && request.MaxReadBytes == 0
            ? null
            : new ReadLimits(request);
    }

    public void AddRead(long bytes)
    {
        _read += bytes;
        if (_maxReadBytes > 0 && _read > _maxReadBytes)
            throw new LimitReachedException(ResultTruncation.Read);
    }

    /// <param name="rowBytes">Размер ещё не добавленной строки.</param>
    public void CheckKept(long rowBytes)
    {
        if (_maxResultBytes > 0 && _kept + rowBytes > _maxResultBytes)
            throw new LimitReachedException(ResultTruncation.Bytes);
    }

    public void Keep(long rowBytes) => _kept += rowBytes;
}

/// <summary>Внутренний сигнал остановки чтения; наружу из QueryRunner не выходит.</summary>
internal sealed class LimitReachedException(ResultTruncation reason) : Exception
{
    public ResultTruncation Reason { get; } = reason;
}

/// <summary>
/// Читает строки одного набора по частям (<see cref="System.Data.CommandBehavior.SequentialAccess"/>),
/// не загружая большие значения в память целиком. Столбцы читаются строго по порядку.
/// </summary>
internal sealed class LimitedRowReader
{
    private const int ChunkBytes = 8 * 1024;
    private const int ValueBytes = 16;

    private enum Kind
    {
        Plain,
        Text,
        Xml,
        Binary
    }

    private readonly SqlDataReader _reader;
    private readonly ReadLimits _limits;
    private readonly Action _stopIfCancelled;
    private readonly Kind[] _kinds;
    private readonly HashSet<(int Row, int Column)> _cut = new();

    public LimitedRowReader(SqlDataReader reader, IReadOnlyList<DbColumn> schema, ReadLimits limits, Action stopIfCancelled)
    {
        _reader = reader;
        _limits = limits;
        _stopIfCancelled = stopIfCancelled;
        _kinds = schema.Select(KindOf).ToArray();
    }

    /// <summary>Ячейки, значение которых неполное: обрезанный текст и двоичные данные.</summary>
    public IReadOnlySet<(int Row, int Column)> TruncatedCells => _cut;

    /// <exception cref="LimitReachedException">Предел достигнут: недочитанная строка в результат не идёт.</exception>
    public object?[] ReadRow(int rowIndex)
    {
        var row = new object?[_kinds.Length];
        var cut = new List<int>();
        long size = 0;
        for (var i = 0; i < row.Length; i++)
        {
            _stopIfCancelled();
            if (_reader.IsDBNull(i))
                continue;

            var (value, complete) = _kinds[i] switch
            {
                Kind.Text => ReadText(i, size),
                Kind.Xml => ReadXml(i, size),
                Kind.Binary => (ReadLength(i), false),
                _ => ReadPlain(i)
            };
            row[i] = value;
            if (!complete)
                cut.Add(i);
            size += SizeOf(value);
            _limits.CheckKept(size);
        }

        _limits.Keep(size);
        foreach (var column in cut)
            _cut.Add((rowIndex, column));
        return row;
    }

    private static Kind KindOf(DbColumn column)
    {
        var type = column.DataTypeName?.ToLowerInvariant() ?? string.Empty;
        var isMax = column.IsLong == true || column.ColumnSize is null or -1 or int.MaxValue;
        return type switch
        {
            "xml" => Kind.Xml,
            "text" or "ntext" or "json" => Kind.Text,
            "varchar" or "nvarchar" when isMax => Kind.Text,
            "image" => Kind.Binary,
            "varbinary" when isMax => Kind.Binary,
            // geography, geometry, hierarchyid и свои типы CLR: «база.схема.тип».
            _ when type.Contains('.') || column.UdtAssemblyQualifiedName is not null => Kind.Binary,
            _ => Kind.Plain
        };
    }

    private (object? Value, bool Complete) ReadPlain(int column)
    {
        object value;
        try
        {
            value = _reader.GetValue(column);
        }
        catch (Exception ex) when (ex is not SqlException and not OperationCanceledException)
        {
            // Например decimal вне диапазона .NET.
            return ($"<не удалось прочитать {_reader.GetDataTypeName(column)}>", true);
        }

        _limits.AddRead(SizeOf(value));
        if (value is not string text || _limits.MaxCellChars == 0 || text.Length <= _limits.MaxCellChars)
            return (value, true);
        return (Cut(text), false);
    }

    private (object? Value, bool Complete) ReadText(int column, long rowBytes)
    {
        var sink = new LimitedText(this, rowBytes);
        using var text = _reader.GetTextReader(column);
        var buffer = new char[ChunkBytes / sizeof(char)];
        int count;
        while ((count = text.Read(buffer, 0, buffer.Length)) > 0)
            sink.Write(buffer, 0, count);
        return sink.Result();
    }

    // GetTextReader для xml не поддерживается. Запись узлов идёт теми же частями, что и чтение.
    private (object? Value, bool Complete) ReadXml(int column, long rowBytes)
    {
        using var sink = new LimitedText(this, rowBytes);
        using (var xml = _reader.GetXmlReader(column))
        using (var writer = XmlWriter.Create(sink, new XmlWriterSettings
               {
                   ConformanceLevel = ConformanceLevel.Fragment,
                   OmitXmlDeclaration = true,
                   CheckCharacters = false,
                   NewLineHandling = NewLineHandling.None
               }))
        {
            xml.Read();
            while (!xml.EOF)
                writer.WriteNode(xml, defattr: false);
        }

        return sink.Result();
    }

    /// <summary>Само содержимое не читается: сервер сообщает длину заранее.</summary>
    private string ReadLength(int column)
    {
        var length = _reader.GetBytes(column, 0, null, 0, 0);
        if (length >= 0)
        {
            _limits.AddRead(length);
        }
        else
        {
            // Длина заранее неизвестна — считаем, отбрасывая прочитанное.
            length = 0;
            var buffer = new byte[ChunkBytes];
            long count;
            while ((count = _reader.GetBytes(column, length, buffer, 0, buffer.Length)) > 0)
            {
                _stopIfCancelled();
                length += count;
                _limits.AddRead(count);
            }
        }

        return $"двоичные данные, {length} байт";
    }

    private string Cut(string text) => text[..SafeLength(text, _limits.MaxCellChars)];

    // Не оставлять половину суррогатной пары.
    private static int SafeLength(string text, int length) =>
        length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;

    /// <summary>Приблизительный размер значения в памяти.</summary>
    private static long SizeOf(object? value) => value switch
    {
        null => 0,
        string text => (long)text.Length * sizeof(char),
        byte[] bytes => bytes.Length,
        _ => ValueBytes
    };

    /// <summary>Хранит начало текста, остальное отбрасывает, но учитывает в пределе чтения.</summary>
    private sealed class LimitedText(LimitedRowReader owner, long rowBytes) : TextWriter
    {
        private readonly StringBuilder _text = new();
        private bool _cut;

        public override Encoding Encoding => Encoding.Unicode;

        public override void Write(char value) => Write([value], 0, 1);

        public override void Write(char[] buffer, int index, int count)
        {
            owner._stopIfCancelled();
            owner._limits.AddRead((long)count * sizeof(char));
            var max = owner._limits.MaxCellChars;
            var keep = max == 0 ? count : Math.Min(count, max - _text.Length);
            _cut |= keep < count;
            if (keep <= 0)
                return;
            _text.Append(buffer, index, keep);
            owner._limits.CheckKept(rowBytes + (long)_text.Length * sizeof(char));
        }

        public (object? Value, bool Complete) Result()
        {
            var text = _text.ToString();
            return _cut ? (text[..SafeLength(text, text.Length)], false) : (text, true);
        }
    }
}

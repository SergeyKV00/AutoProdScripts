using System.Windows.Controls;
using AutoProdScripts.Core.Library;
using ICSharpCode.AvalonEdit.Document;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Открытая вкладка раздела «Запросы». Не путать со скриптом библиотеки: вкладка лишь может быть
/// связана с ним (<see cref="Saved"/>), а текст, подключение, параметры и результаты у неё свои.
/// </summary>
internal sealed class QueryDocument
{
    public QueryDocument(ChainView? chain = null)
    {
        Chain = chain;
        Results = new ResultsPanel();
    }

    /// <summary>Редактор цепочки этой вкладки: у каждой открытой цепочки свой.</summary>
    public ChainView? Chain { get; }

    /// <summary>Вкладка цепочки: шаги, параметры, результаты и запуск живут в её <see cref="Chain"/>.</summary>
    public bool IsChain => Chain is not null;

    /// <summary>Скрипт библиотеки в том виде, в каком он сохранён. null — черновик.</summary>
    public LibraryScript? Saved { get; set; }

    /// <summary>Для черновика: текст, с которым сравниваем, и предлагаемое название.</summary>
    public string DraftText { get; set; } = string.Empty;

    public string DraftName { get; set; } = string.Empty;

    /// <summary>
    /// Открыт из шага «Формирование SQL»: в тексте данные из результатов, поэтому на диск вкладка
    /// не пишется, пока скрипт не сохранят в библиотеку.
    /// </summary>
    public bool Formed { get; init; }

    /// <summary>Свой документ — своя история Ctrl+Z.</summary>
    public TextDocument Document { get; } = new();

    public int CaretOffset { get; set; }

    /// <summary>Закреплённая вкладка стоит перед остальными и не закрывается вместе с ними.</summary>
    public bool Pinned { get; set; }

    /// <summary>
    /// Временная вкладка (одиночный щелчок в библиотеке): следующий такой щелчок заменяет её.
    /// Такая вкладка не больше чем одна.
    /// </summary>
    public bool Preview { get; set; }

    /// <summary>Строки параметров переживают временное исчезновение переменной из текста.</summary>
    public Dictionary<string, ParameterRow> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Параметры, показанные при последнем разборе: пока текст не разбирается, остаются они.</summary>
    public IReadOnlyList<string> ShownParameters { get; set; } = [];

    public ResultsPanel Results { get; }

    // Подключение вкладки — независимо от других вкладок.
    public Guid? ConnectionId { get; set; }
    public bool Regional { get; set; }
    public string RegionDatabase { get; set; } = string.Empty;
    public List<string> RegionCodes { get; set; } = new();

    /// <summary>База вкладки для подключения к кластеру. Пусто — база самого подключения.</summary>
    public string Database { get; set; } = string.Empty;

    /// <summary>Неудачный запуск для «Исправить с ИИ»: что выполнялось и безопасное описание ошибки. Только в памяти.</summary>
    public (string Sql, string Text)? Failure { get; set; }

    public CancellationTokenSource? Running { get; set; }

    public bool IsRunning => Running is not null;

    // Элементы вкладки и строки в «Открытых».
    public Border? Tab { get; set; }
    public TextBlock? TabTitle { get; set; }
    public TextBlock? TabDirty { get; set; }
    public TextBlock? TabClose { get; set; }
    public Border? TabPin { get; set; }
    public TextBlock? ExplorerClose { get; set; }
    public Border? ExplorerPin { get; set; }
    public Border? ExplorerRow { get; set; }
    public TextBlock? ExplorerTitle { get; set; }
    public TextBlock? ExplorerDirty { get; set; }
    public TextBlock? ExplorerHint { get; set; }

    public Guid? ScriptId => Saved?.Id;

    public bool IsModified
    {
        get
        {
            var text = Document.Text;
            if (Saved is null)
                return text != DraftText && !string.IsNullOrWhiteSpace(text);

            return text != Saved.Sql
                   || Saved.Parameters.Any(p => Rows.TryGetValue(p.Name, out var row) && row.Kind != p.Kind);
        }
    }
}

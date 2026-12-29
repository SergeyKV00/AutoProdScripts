using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using AutoProdScripts.Themes;
using ICSharpCode.AvalonEdit;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = Markdig.Syntax.Block;
using Inline = Markdig.Syntax.Inlines.Inline;
using MdTable = Markdig.Extensions.Tables.Table;
using WpfBlock = System.Windows.Documents.Block;
using WpfInline = System.Windows.Documents.Inline;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Что можно сделать с блоком SQL. Выполнения среди действий нет.</summary>
internal sealed record SqlActions(Action<string> Open, Action<string> Insert, Action<string> Refine, Func<bool> CanInsert);

/// <summary>
/// Ответ модели в Markdown. HTML показывается обычным текстом, картинки не загружаются,
/// ссылка — только https и открывается после вопроса с полным адресом.
/// </summary>
internal sealed class MarkdownView : StackPanel
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();

    private readonly SqlActions? _actions;
    private readonly TextBlock _tail = new() { TextWrapping = TextWrapping.Wrap };
    private string _pending = string.Empty;

    public MarkdownView(SqlActions? actions)
    {
        _actions = actions;
        Children.Add(_tail);
    }

    /// <summary>Вопрос перед открытием ссылки; в тестах заменяется.</summary>
    internal static Func<string, bool> ConfirmLink { get; set; } = address =>
        MessageBox.Show($"Открыть в браузере?\n\n{address}\n\nСсылку написала модель: проверьте адрес.", "Ссылка из ответа",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    internal static Action<string> OpenLink { get; set; } = address =>
        Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose();

    /// <summary>Часть приходящего ответа: законченные абзацы оформляются сразу, последний пока виден как текст.</summary>
    public void Append(string part)
    {
        _pending += part;
        var end = FinishedLength(_pending);
        if (end > 0)
        {
            foreach (var element in Render(_pending[..end]))
                Children.Insert(Children.Count - 1, element);
            _pending = _pending[end..];
        }

        _tail.Text = _pending;
    }

    /// <summary>Показать окончательный текст целиком.</summary>
    public void Show(string text)
    {
        Children.Clear();
        _pending = string.Empty;
        foreach (var element in Render(text))
            Children.Add(element);
    }

    /// <summary>Докуда текст уже не изменится: последняя пустая строка вне блока кода.</summary>
    private static int FinishedLength(string text)
    {
        var (finished, fence, at) = (0, false, 0);
        while (text.IndexOf('\n', at) is var end and >= 0)
        {
            var line = text.AsSpan(at, end - at).Trim();
            at = end + 1;
            if (line.StartsWith("```") || line.StartsWith("~~~"))
                fence = !fence;
            else if (line.Length == 0 && !fence)
                finished = at;
        }

        return finished;
    }

    private IEnumerable<FrameworkElement> Render(string text)
    {
        FlowDocument? document = null;
        foreach (var block in Markdown.Parse(text, Pipeline))
        {
            if (block is CodeBlock code)
            {
                if (document is not null)
                    yield return Host(document);
                document = null;
                yield return CodeView(code);
                continue;
            }

            document ??= new FlowDocument { PagePadding = new Thickness(0) };
            document.Blocks.AddRange(Convert(block).ToList());
        }

        if (document is { Blocks.Count: > 0 })
            yield return Host(document);
    }

    private static RichTextBox Host(FlowDocument document)
    {
        var last = document.Blocks.LastBlock;
        last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        var box = new RichTextBox(document)
        {
            IsReadOnly = true,
            // Иначе ссылки не нажимаются.
            IsDocumentEnabled = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 6),
            FocusVisualStyle = null
        };
        box.SetResourceReference(Control.ForegroundProperty, "FgBrush");
        box.SetResourceReference(Control.FontFamilyProperty, "AppFontFamily");
        document.SetResourceReference(FlowDocument.ForegroundProperty, "FgBrush");
        document.SetResourceReference(FlowDocument.FontFamilyProperty, "AppFontFamily");
        document.FontSize = 13;
        AutomationProperties.SetName(box, "Текст ответа");
        return box;
    }

    // ---------- блоки ----------

    private static IEnumerable<WpfBlock> Convert(Block block)
    {
        switch (block)
        {
            case HeadingBlock heading:
                yield return Paragraph(heading.Inline, p =>
                {
                    p.FontWeight = FontWeights.SemiBold;
                    p.FontSize = heading.Level switch { 1 => 18, 2 => 16, _ => 14 };
                });
                break;
            case ListBlock list:
                var result = new List
                {
                    MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    StartIndex = int.TryParse(list.OrderedStart, out var start) && start > 0 ? start : 1,
                    Margin = new Thickness(0, 0, 0, 8),
                    Padding = new Thickness(22, 0, 0, 0)
                };
                foreach (var item in list.OfType<ListItemBlock>())
                {
                    var target = new ListItem();
                    target.Blocks.AddRange(item.SelectMany(Convert).ToList());
                    foreach (var paragraph in target.Blocks.OfType<Paragraph>())
                        paragraph.Margin = new Thickness(0, 0, 0, 2);
                    result.ListItems.Add(target);
                }

                yield return result;
                break;
            case QuoteBlock quote:
                var section = new Section { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 0, 0, 0), Margin = new Thickness(0, 0, 0, 8) };
                section.SetResourceReference(WpfBlock.BorderBrushProperty, "BorderBrush");
                section.Blocks.AddRange(quote.SelectMany(Convert).ToList());
                yield return section;
                break;
            case MdTable table:
                yield return Table(table);
                break;
            case ThematicBreakBlock:
                var line = new Paragraph { BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 4, Margin = new Thickness(0, 0, 0, 8) };
                line.SetResourceReference(WpfBlock.BorderBrushProperty, "BorderBrush");
                yield return line;
                break;
            // Код внутри списка или цитаты: без кнопок, обычным моноширинным текстом.
            case CodeBlock code:
                yield return Mono(new Paragraph(new Run(code.Lines.ToString())) { Margin = new Thickness(0, 0, 0, 8) });
                break;
            case LeafBlock { Inline: { } inline }:
                yield return Paragraph(inline);
                break;
            case ContainerBlock container when container is not LinkReferenceDefinitionGroup:
                foreach (var child in container.SelectMany(Convert))
                    yield return child;
                break;
        }
    }

    private static Paragraph Paragraph(ContainerInline? inline, Action<Paragraph>? style = null)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
        paragraph.Inlines.AddRange(Convert(inline).ToList());
        style?.Invoke(paragraph);
        return paragraph;
    }

    private static System.Windows.Documents.Table Table(MdTable table)
    {
        var group = new TableRowGroup();
        foreach (var row in table.OfType<Markdig.Extensions.Tables.TableRow>())
        {
            var target = new System.Windows.Documents.TableRow { FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal };
            foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
            {
                var place = new System.Windows.Documents.TableCell { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(4, 2, 8, 2) };
                place.SetResourceReference(System.Windows.Documents.TableCell.BorderBrushProperty, "BorderBrush");
                place.Blocks.AddRange(cell.SelectMany(Convert).ToList());
                foreach (var block in place.Blocks)
                    block.Margin = new Thickness(0);
                target.Cells.Add(place);
            }

            group.Rows.Add(target);
        }

        return new System.Windows.Documents.Table { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 8), RowGroups = { group } };
    }

    // ---------- текст ----------

    private static IEnumerable<WpfInline> Convert(ContainerInline? container) => container?.SelectMany(Convert) ?? [];

    private static IEnumerable<WpfInline> Convert(Inline inline)
    {
        switch (inline)
        {
            case LiteralInline literal:
                yield return new Run(literal.Content.ToString());
                break;
            case CodeInline code:
                yield return Mono(new Run(code.Content));
                break;
            case LineBreakInline line:
                yield return line.IsHard ? new LineBreak() : new Run(" ");
                break;
            case EmphasisInline emphasis:
                var span = new Span();
                span.Inlines.AddRange(emphasis.SelectMany(Convert).ToList());
                if (emphasis.DelimiterCount >= 2)
                    span.FontWeight = FontWeights.SemiBold;
                else
                    span.FontStyle = FontStyles.Italic;
                yield return span;
                break;
            case LinkInline { IsImage: true } image:
                yield return new Run($"[картинка не загружена: {string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content.ToString()))}]");
                break;
            case LinkInline link:
                yield return Link(link.Url, link.SelectMany(Convert).ToList());
                break;
            case AutolinkInline auto:
                yield return Link(auto.Url, [new Run(auto.Url)]);
                break;
            case HtmlEntityInline entity:
                yield return new Run(entity.Transcoded.ToString());
                break;
            case HtmlInline html:
                yield return new Run(html.Tag);
                break;
            case ContainerInline container:
                foreach (var child in container.SelectMany(Convert))
                    yield return child;
                break;
        }
    }

    private static WpfInline Link(string? url, List<WpfInline> content)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            var plain = new Span();
            plain.Inlines.AddRange(content);
            return plain;
        }

        // IdnHost: похожие буквы в имени сайта видны как xn--….
        var address = new UriBuilder(uri) { Host = uri.IdnHost }.Uri.AbsoluteUri;
        var link = new Hyperlink { ToolTip = address };
        link.Inlines.AddRange(content);
        link.SetResourceReference(TextElement.ForegroundProperty, "FgInfoBrush");
        link.Click += (_, _) =>
        {
            if (ConfirmLink(address))
                OpenLink(address);
        };
        return link;
    }

    private static T Mono<T>(T element) where T : TextElement
    {
        element.FontFamily = new FontFamily("Consolas");
        element.SetResourceReference(TextElement.BackgroundProperty, "PanelAltBrush");
        return element;
    }

    // ---------- код ----------

    private Border CodeView(CodeBlock block)
    {
        var text = block.Lines.ToString();
        var language = (block as FencedCodeBlock)?.Info?.Trim().ToLowerInvariant();
        var isSql = language is "sql" or "tsql" or "t-sql" or "mssql";
        var editor = new TextEditor
        {
            Text = text,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            Padding = new Thickness(8, 6, 8, 6),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            // Высота — по тексту: прокручивается весь разговор.
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        if (isSql)
        {
            void Highlight() => editor.SyntaxHighlighting = SqlHighlightingLoader.GetDefinition();
            Highlight();
            // Подписка — только пока блок на экране: иначе закрытые диалоги остались бы в памяти.
            editor.Loaded += (_, _) =>
            {
                ThemeService.ThemeChanged -= Highlight;
                ThemeService.ThemeChanged += Highlight;
                Highlight();
            };
            editor.Unloaded += (_, _) => ThemeService.ThemeChanged -= Highlight;
        }

        editor.SetResourceReference(Control.BackgroundProperty, "InputBrush");
        editor.SetResourceReference(Control.ForegroundProperty, "FgBrush");
        AutomationProperties.SetName(editor, isSql ? "SQL из ответа" : "Код из ответа");

        var buttons = new WrapPanel { Margin = new Thickness(4, 2, 4, 2) };
        if (isSql && _actions is { } actions)
        {
            buttons.Children.Add(CommandButton("Открыть в новой вкладке", "Новая вкладка с подключением и базой этого диалога. Скрипт не выполняется", () => actions.Open(text)));
            buttons.Children.Add(CommandButton("Вставить в редактор", "В место курсора или вместо выделенного в активной вкладке", () => actions.Insert(text), actions.CanInsert));
            buttons.Children.Add(CommandButton("Доработать", "Приложить этот SQL к следующему сообщению", () => actions.Refine(text)));
        }

        buttons.Children.Add(CommandButton("Копировать", null, () => Copy(text)));

        var panel = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Top);
        panel.Children.Add(buttons);
        panel.Children.Add(editor);
        var border = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 8), Child = panel };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        border.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
        return border;
    }

    private static Button CommandButton(string text, string? tip, Action run, Func<bool>? can = null)
    {
        var button = new Button { Content = text, ToolTip = tip, Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(0), FontSize = 12 };
        button.SetResourceReference(StyleProperty, "ToolbarButton");
        ToolTipService.SetShowOnDisabled(button, true);
        button.Command = new Command(run, can ?? (() => true));
        return button;
    }

    private static void Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (ExternalException)
        {
            // Буфер занят другой программой: повторное нажатие обычно помогает.
        }
    }

    private sealed class Command(Action run, Func<bool> can) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add => System.Windows.Input.CommandManager.RequerySuggested += value;
            remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
        }

        public bool CanExecute(object? parameter) => can();

        public void Execute(object? parameter)
        {
            if (can())
                run();
        }
    }
}

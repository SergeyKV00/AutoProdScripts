using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AutoProdScripts.Core.Sql;
using AutoProdScripts.Views;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;
using TextSearch = AutoProdScripts.Core.Sql.TextSearch;

namespace AutoProdScripts.Editors;

/// <summary>
/// Поиск и замена в правом верхнем углу редактора, как в Visual Studio. Ctrl+F — найти, Ctrl+H — заменить,
/// F3 и Shift+F3 — дальше и назад, Esc — закрыть. Лежит в одной ячейке с редактором и подключается <see cref="Attach"/>.
/// </summary>
public sealed class FindReplacePanel : UserControl
{
    private readonly TextBox _find = new() { MinWidth = 220 };
    private readonly TextBox _replace = new() { MinWidth = 220 };
    private readonly Button _expand;
    private readonly ToggleButton _matchCase;
    private readonly ToggleButton _wholeWord;
    private readonly ToggleButton _regex;
    private readonly ComboBox _scope = new() { MinWidth = 150, Padding = new Thickness(6, 1, 6, 1) };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
    private readonly DockPanel _replaceRow = new() { Margin = new Thickness(0, 4, 0, 0) };

    private TextEditor _editor = null!;
    private IReadOnlyList<Match> _matches = [];
    private TextSearch? _search;
    // Участок для «Выделенное»: якоря двигаются вместе с правками.
    private (TextAnchor Start, TextAnchor End)? _range;
    private bool _changingScope;
    private bool _replacing;

    public FindReplacePanel()
    {
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        // Справа остаётся полоса прокрутки редактора.
        Margin = new Thickness(0, 0, 18, 0);

        Placeholder.Apply(_find, "Найти");
        Placeholder.Apply(_replace, "Заменить на");
        _expand = Command("›", "Замена (Ctrl+H)", () => Expand(_replaceRow.Visibility != Visibility.Visible));
        _expand.Width = 20;
        _expand.Padding = new Thickness(0);
        _expand.Margin = new Thickness(0, 0, 4, 0);
        _expand.VerticalAlignment = VerticalAlignment.Top;
        _expand.Height = 28;

        _matchCase = Option("Aa", "Учитывать регистр");
        _wholeWord = Option("«ab»", "Только слово целиком");
        _regex = Option(".*", "Регулярное выражение");

        _scope.Items.Add("Весь текст");
        _scope.Items.Add("Выделенное");
        _scope.SelectedIndex = 0;
        _scope.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            if (!_changingScope)
                ChooseScope(_scope.SelectedIndex == 1);
        };

        var findRow = new DockPanel();
        DockRight(findRow, Command("✕", "Закрыть (Esc)", Close));
        DockRight(findRow, Command("↓", "Дальше (Enter, F3)", () => Find(back: false)));
        DockRight(findRow, Command("↑", "Назад (Shift+Enter, Shift+F3)", () => Find(back: true)));
        findRow.Children.Add(_find);

        DockRight(_replaceRow, Command("Все", "Заменить все (одна отмена по Ctrl+Z)", ReplaceAll));
        DockRight(_replaceRow, Command("Заменить", "Заменить и перейти дальше (Enter)", ReplaceNext));
        _replaceRow.Children.Add(_replace);

        var options = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        _matchCase.Margin = new Thickness(0);
        options.Children.Add(_matchCase);
        options.Children.Add(_wholeWord);
        options.Children.Add(_regex);
        _scope.Margin = new Thickness(8, 0, 0, 0);
        options.Children.Add(_scope);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        options.Children.Add(_status);

        var rows = new StackPanel();
        rows.Children.Add(findRow);
        rows.Children.Add(_replaceRow);
        rows.Children.Add(options);

        var root = new DockPanel();
        DockPanel.SetDock(_expand, Dock.Left);
        root.Children.Add(_expand);
        root.Children.Add(rows);

        var border = new Border { Child = root, Padding = new Thickness(6), BorderThickness = new Thickness(1, 0, 1, 1), Width = 470 };
        border.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        // Над редактором курсор — «I»; на панели нужен обычный.
        border.Cursor = Cursors.Arrow;
        Content = border;

        _find.TextChanged += (_, _) => Refresh();
        PreviewKeyDown += Panel_KeyDown;
        Expand(false);
    }

    public void Attach(TextEditor editor)
    {
        _editor = editor;
        editor.TextArea.TextView.BackgroundRenderers.Add(new Highlight(this));
        editor.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.F or Key.H)
            {
                e.Handled = true;
                Open(replace: e.Key == Key.H);
            }
            else if (e.Key == Key.F3 && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
            {
                e.Handled = true;
                var back = Keyboard.Modifiers == ModifierKeys.Shift;
                if (Visibility != Visibility.Visible)
                    Show();
                Find(back);
            }
        };
        // Не Preview: сначала Esc получает список подсказок, и только потом панель.
        editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Visibility == Visibility.Visible)
            {
                e.Handled = true;
                Close();
            }
        };
        editor.TextChanged += (_, _) =>
        {
            if (!_replacing)
                Refresh();
        };
        editor.DocumentChanged += (_, _) =>
        {
            // Другая вкладка — другой текст: участок из прежнего не годится.
            SetScope(selection: false);
            _range = null;
            Refresh();
        };
        editor.TextArea.SelectionChanged += (_, _) => UpdateStatus();
    }

    public IEnumerable<MenuItem> MenuItems()
    {
        var find = new MenuItem { Header = "Найти…", InputGestureText = "Ctrl+F" };
        find.Click += (_, _) => Open(replace: false);
        var replace = new MenuItem { Header = "Заменить…", InputGestureText = "Ctrl+H" };
        replace.Click += (_, _) => Open(replace: true);
        return [find, replace];
    }

    public void Open(bool replace)
    {
        var selected = _editor.SelectedText;
        Show();
        Expand(replace && !_editor.IsReadOnly);

        if (selected.Contains('\n'))
        {
            // Выделено несколько строк — искать внутри них.
            SetScope(selection: true);
            ChooseScope(selection: true);
        }
        else
        {
            SetScope(selection: false);
            _range = null;
            var word = selected.Length > 0 ? selected : WordAtCaret();
            if (word.Length > 0)
                _find.Text = word;
            Refresh();
        }

        Focus(_find);
    }

    public void Close()
    {
        Visibility = Visibility.Collapsed;
        _matches = [];
        _range = null;
        SetScope(selection: false);
        Redraw();
        _editor.TextArea.Focus();
    }

    private void Show()
    {
        Visibility = Visibility.Visible;
        _expand.IsEnabled = !_editor.IsReadOnly;
        Refresh();
    }

    private static void Focus(TextBox box) => box.Dispatcher.BeginInvoke(() =>
    {
        box.Focus();
        box.SelectAll();
    }, System.Windows.Threading.DispatcherPriority.Input);

    private string WordAtCaret()
    {
        var text = _editor.Document.Text;
        static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#';
        var start = Math.Min(_editor.CaretOffset, text.Length);
        var end = start;
        while (start > 0 && Part(text[start - 1]))
            start--;
        while (end < text.Length && Part(text[end]))
            end++;
        return text[start..end];
    }

    private void SetScope(bool selection)
    {
        _changingScope = true;
        _scope.SelectedIndex = selection ? 1 : 0;
        _changingScope = false;
    }

    private void ChooseScope(bool selection)
    {
        _range = null;
        if (selection)
        {
            if (_editor.SelectionLength == 0)
            {
                SetScope(selection: false);
                Refresh();
                _status.Text = "Сначала выделите текст";
                return;
            }

            var start = _editor.Document.CreateAnchor(_editor.SelectionStart);
            var end = _editor.Document.CreateAnchor(_editor.SelectionStart + _editor.SelectionLength);
            // Замена на самом краю участка остаётся внутри него.
            start.MovementType = AnchorMovementType.BeforeInsertion;
            end.MovementType = AnchorMovementType.AfterInsertion;
            start.SurviveDeletion = end.SurviveDeletion = true;
            _range = (start, end);
        }

        Refresh();
    }

    private TextSearchQuery Query => new(_find.Text, _matchCase.IsChecked == true, _wholeWord.IsChecked == true, _regex.IsChecked == true);

    private void Refresh()
    {
        if (_editor is null || Visibility != Visibility.Visible)
            return;

        _search = TextSearch.Create(Query, out var error);
        // Участок стёрт целиком (сменили шаг цепочки) — снова ищем везде.
        if (_range is { } gone && gone.End.Offset <= gone.Start.Offset)
        {
            _range = null;
            SetScope(selection: false);
        }

        _matches = _search is null
            ? []
            : _range is { } range
                ? _search.FindAll(_editor.Document.Text, range.Start.Offset, range.End.Offset - range.Start.Offset)
                : _search.FindAll(_editor.Document.Text);
        Redraw();
        if (error is not null)
            _status.Text = error;
        else
            UpdateStatus();
    }

    private void UpdateStatus()
    {
        if (_editor is null || Visibility != Visibility.Visible)
            return;
        if (_search is null)
        {
            if (_find.Text.Length == 0)
                _status.Text = string.Empty;
            return;
        }

        var current = Current();
        _status.Text = _matches.Count == 0 ? "Нет совпадений"
            : current >= 0 ? $"{current + 1} из {_matches.Count}"
            : $"Найдено: {_matches.Count}";
    }

    /// <summary>Совпадение, которое сейчас выделено в редакторе.</summary>
    private int Current()
    {
        for (var i = 0; i < _matches.Count; i++)
        {
            if (_matches[i].Index == _editor.SelectionStart && _matches[i].Length == _editor.SelectionLength)
                return i;
        }

        return -1;
    }

    private void Find(bool back)
    {
        if (_matches.Count == 0)
            return;
        var selected = _editor.SelectionLength > 0;
        var index = back
            ? TextSearch.Previous(_matches, selected ? _editor.SelectionStart : _editor.CaretOffset)
            : TextSearch.Next(_matches, selected ? _editor.SelectionStart + _editor.SelectionLength : _editor.CaretOffset);
        Go(_matches[index]);
    }

    private void Go(Match match)
    {
        _editor.Select(match.Index, match.Length);
        _editor.CaretOffset = match.Index + match.Length;
        var location = _editor.Document.GetLocation(match.Index);
        _editor.ScrollTo(location.Line, location.Column);
        UpdateStatus();
    }

    private void ReplaceNext()
    {
        if (_editor.IsReadOnly || _search is null)
            return;
        var current = Current();
        if (current < 0)
        {
            // Сначала показываем, что будет заменено.
            Find(back: false);
            return;
        }

        var match = _matches[current];
        var text = _search.Replacement(match, _replace.Text);
        _editor.Document.Replace(match.Index, match.Length, text);
        _editor.Select(match.Index + text.Length, 0);
        _editor.CaretOffset = match.Index + text.Length;
        Find(back: false);
    }

    private void ReplaceAll()
    {
        if (_editor.IsReadOnly || _search is null || _matches.Count == 0)
            return;

        var matches = _matches;
        var search = _search;
        var document = _editor.Document;
        _replacing = true;
        // Одна правка — один шаг Ctrl+Z. С конца, чтобы позиции не съезжали.
        document.BeginUpdate();
        try
        {
            for (var i = matches.Count - 1; i >= 0; i--)
                document.Replace(matches[i].Index, matches[i].Length, search.Replacement(matches[i], _replace.Text));
        }
        finally
        {
            document.EndUpdate();
            _replacing = false;
        }

        Refresh();
        _status.Text = $"Заменено: {matches.Count}";
    }

    private void Panel_KeyDown(object sender, KeyEventArgs e)
    {
        var shift = Keyboard.Modifiers == ModifierKeys.Shift;
        if (e.Key == Key.Escape && !_scope.IsDropDownOpen)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter && _find.IsKeyboardFocused)
        {
            e.Handled = true;
            Find(back: shift);
        }
        else if (e.Key == Key.Enter && _replace.IsKeyboardFocused)
        {
            e.Handled = true;
            ReplaceNext();
        }
        else if (e.Key == Key.F3)
        {
            e.Handled = true;
            Find(back: shift);
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.F or Key.H)
        {
            e.Handled = true;
            Expand(e.Key == Key.H && !_editor.IsReadOnly);
            Focus(_find);
        }
    }

    private void Expand(bool expanded)
    {
        _expand.Content = expanded ? "⌄" : "›";
        _replaceRow.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Redraw() => _editor?.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);

    private ToggleButton Option(string content, string tip)
    {
        var button = new ToggleButton { Content = content, ToolTip = tip, MinWidth = 30, Focusable = false };
        button.SetResourceReference(StyleProperty, "ChipToggle");
        button.Margin = new Thickness(4, 0, 0, 0);
        button.Checked += (_, _) => Refresh();
        button.Unchecked += (_, _) => Refresh();
        return button;
    }

    private static Button Command(string content, string tip, Action action)
    {
        var button = new Button { Content = content, ToolTip = tip, Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(2, 0, 0, 0), Focusable = false };
        button.SetResourceReference(StyleProperty, "ToolbarButton");
        button.Padding = new Thickness(7, 2, 7, 2);
        button.Margin = new Thickness(2, 0, 0, 0);
        button.Click += (_, _) => action();
        return button;
    }

    private static void DockRight(DockPanel panel, UIElement element)
    {
        DockPanel.SetDock(element, Dock.Right);
        panel.Children.Add(element);
    }

    /// <summary>Подсветка всех совпадений под текстом.</summary>
    private sealed class Highlight(FindReplacePanel panel) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Selection;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (panel.Visibility != Visibility.Visible || panel._matches.Count == 0 || !textView.VisualLinesValid
                || textView.VisualLines.Count == 0 || panel.TryFindResource("SearchMatchBrush") is not Brush brush)
                return;

            var from = textView.VisualLines[0].FirstDocumentLine.Offset;
            var to = textView.VisualLines[^1].LastDocumentLine.EndOffset;
            var length = textView.Document.TextLength;
            foreach (var match in panel._matches)
            {
                if (match.Index > to || match.Index + match.Length > length)
                    break;
                if (match.Index + match.Length < from)
                    continue;
                var builder = new BackgroundGeometryBuilder { CornerRadius = 2 };
                builder.AddSegment(textView, new TextSegment { StartOffset = match.Index, Length = match.Length });
                if (builder.CreateGeometry() is { } geometry)
                    drawingContext.DrawGeometry(brush, null, geometry);
            }
        }
    }
}

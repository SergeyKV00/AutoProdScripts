using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Explorer;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;

namespace AutoProdScripts.Editors;

/// <summary>
/// Откуда редактор берёт схему для подсказок.
/// </summary>
/// <param name="CacheKey">Одна база — один кэш: «подключение:база» или «регион:база».</param>
/// <param name="ConnectionString">Вызывается только при загрузке схемы; null — подсказки без базы.</param>
/// <param name="Variables">Параметры, известные снаружи текста.</param>
/// <param name="TempTables">#таблицы, известные снаружи текста (результаты предыдущих шагов цепочки).</param>
/// <param name="OnDatabase">Та же цель, но другая база — для «USE база» в тексте; null — USE не учитывается (регионы).</param>
public sealed record SqlCompletionTarget(
    string? CacheKey,
    Func<string>? ConnectionString,
    DbProvider Provider,
    IReadOnlyList<string> Variables,
    IReadOnlyList<string> TempTables,
    Func<string, SqlCompletionTarget>? OnDatabase = null);

/// <summary>Кэши схем баз для подсказок, общие для всех редакторов.</summary>
public static class SqlSchemas
{
    private static readonly Dictionary<string, SqlSchemaCache> Caches = new(StringComparer.OrdinalIgnoreCase);

    public static SqlSchemaCache? For(SqlCompletionTarget target)
    {
        if (target.CacheKey is null || target.ConnectionString is null)
            return null;
        if (!Caches.TryGetValue(target.CacheKey, out var cache))
            Caches[target.CacheKey] = cache = new SqlSchemaCache(DbMetadata.For(target.Provider), target.ConnectionString);
        return cache;
    }

    /// <summary>Забыть загруженные схемы: подключения изменились или дерево обновили.</summary>
    public static void Clear() => Caches.Clear();
}

/// <summary>
/// Автодополнение SQL в редакторе AvalonEdit: само при наборе слова, после «.», «@», «#»; Ctrl+Пробел — вручную.
/// Логика подбора — в <see cref="SqlCompletionEngine"/>. Правая кнопка по строке списка делает подсказку
/// приоритетной (★) и снимает пометку.
/// </summary>
public sealed class SqlCompletion
{
    private readonly TextEditor _editor;
    private readonly Func<SqlCompletionTarget?> _target;
    private CompletionWindow? _window;
    // Список соединений упорядочен нами и не фильтруется на ходу: при каждом изменении строится заново.
    private bool _joinWindow;
    private int _request;

    private SqlCompletion(TextEditor editor, Func<SqlCompletionTarget?> target)
    {
        _editor = editor;
        _target = target;
        editor.TextArea.TextEntering += TextEntering;
        editor.TextArea.TextEntered += TextEntered;
        // Слово уже набрано целиком («NULL») — Enter переводит строку, а не подтверждает то же слово.
        // На редакторе, а не на TextArea: окно подсказок перехватывает Enter у TextArea раньше нас.
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || _window is not { } window
                || window.CompletionList.SelectedItem is not Data { IsSnippet: false } selected
                || window.EndOffset < window.StartOffset)
                return;
            var typed = editor.Document.GetText(window.StartOffset, window.EndOffset - window.StartOffset);
            if (string.Equals(typed, selected.Text, StringComparison.OrdinalIgnoreCase))
                window.Close();
        };
        editor.PreviewKeyDown += (_, e) =>
        {
            if (_window is null || !_joinWindow || e.Key is not (Key.Back or Key.Delete or Key.Left or Key.Right))
                return;
            _window.Close();
            if (e.Key == Key.Back)
                editor.Dispatcher.BeginInvoke(() => _ = ShowJoinAsync());
        };
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                _ = ShowAsync(explicitly: true);
            }
        };
    }

    public static void Attach(TextEditor editor, Func<SqlCompletionTarget?> target) => _ = new SqlCompletion(editor, target);

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$';

    private void TextEntering(object? sender, TextCompositionEventArgs e)
    {
        // Пробел, скобка, запятая — закрывают список, ничего не вставляя: вставка только по Enter, Tab или щелчку.
        if (_window is not null && e.Text.Length > 0 && (_joinWindow || !IsWordChar(e.Text[0]) && e.Text[0] != '['))
            _window.Close();
    }

    private void TextEntered(object? sender, TextCompositionEventArgs e)
    {
        if (e.Text.Length == 0)
            return;
        if (SqlJoinCompletion.Parse(_editor.Text, _editor.CaretOffset) is not null)
        {
            _window?.Close();
            _ = ShowJoinAsync();
            return;
        }

        if (_window is not null)
        {
            // Ничего не подходит — список не нужен (и Enter не должен ничего вставить).
            _editor.Dispatcher.BeginInvoke(() =>
            {
                if (_window is { } window && window.CompletionList.ListBox.Items.Count == 0)
                    window.Close();
            });
            return;
        }

        var c = e.Text[0];
        if (c is '.' or '@' or '#')
        {
            _ = ShowAsync(explicitly: false);
            return;
        }

        // Само — только в начале слова, чтобы не открываться на каждой букве.
        var caret = _editor.CaretOffset;
        if ((char.IsLetter(c) || c == '_') && (caret < 2 || !IsWordChar(_editor.Document.GetCharAt(caret - 2))))
            _ = ShowAsync(explicitly: false);
    }

    /// <summary>Готовые JOIN для команды «u+di» / «u|di» перед курсором.</summary>
    private async Task ShowJoinAsync()
    {
        var request = ++_request;
        var command = SqlJoinCompletion.Parse(_editor.Text, _editor.CaretOffset);
        if (command is null)
            return;

        var target = _target();
        if (SqlCompletionAnalyzer.Analyze(_editor.Text, _editor.CaretOffset).UseDatabase is { } used && target?.OnDatabase is { } other)
            target = other(used);
        var schema = target is null ? null : SqlSchemas.For(target);
        if (schema is null)
            return;

        try
        {
            await schema.EnsureLoadedAsync();
        }
        catch (Exception)
        {
            // Сервер недоступен или нет прав — соединять не с чем.
            return;
        }

        try
        {
            await schema.LoadForeignKeysAsync();
        }
        catch (Exception)
        {
            // Без связей таблицы всё равно предлагаются, только без условия ON.
        }

        if (request != _request || !_editor.TextArea.IsKeyboardFocusWithin || _window is not null)
            return;
        command = SqlJoinCompletion.Parse(_editor.Text, _editor.CaretOffset);
        if (command is null)
            return;
        var items = SqlJoinCompletion.Suggest(command, schema, App.CompletionAliases.Current, App.CompletionPriorities);
        if (items.Count == 0)
            return;

        var window = Open(command.Start, 620, items.Select(i => new Data(i, bracket: false)));
        _joinWindow = true;
        window.Show();
        window.CompletionList.ListBox.SelectedIndex = 0;
    }

    private CompletionWindow Open(int start, double width, IEnumerable<Data> data)
    {
        var window = new CompletionWindow(_editor.TextArea)
        {
            StartOffset = start,
            Width = width,
            MaxHeight = 320
        };
        foreach (var item in data)
            window.CompletionList.CompletionData.Add(item);
        Theme(window);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
        };
        // Нажатие гасим, а действуем по отпусканию: иначе отпускание откроет меню редактора под списком.
        window.PreviewMouseRightButtonDown += (_, e) => e.Handled = true;
        window.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            ToggleMark(window, e.OriginalSource as DependencyObject);
        };
        _window = window;
        return window;
    }

    /// <summary>Помечает подсказку под курсором мыши и открывает список заново — уже в новом порядке.</summary>
    private void ToggleMark(CompletionWindow window, DependencyObject? source)
    {
        var list = window.CompletionList.ListBox;
        if (source is null || ItemsControl.ContainerFromElement(list, source) is not { } container
            || list.ItemContainerGenerator.ItemFromContainer(container) is not Data data)
            return;

        try
        {
            App.CompletionPriorities.Toggle(data.Item);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            // Не записалось — пометка действует до закрытия приложения.
        }

        window.Close();
        // Щелчок по списку мог забрать фокус у редактора.
        Window.GetWindow(_editor)?.Activate();
        _editor.TextArea.Focus();
        _editor.Dispatcher.BeginInvoke(() => _ = ShowAsync(explicitly: true), System.Windows.Threading.DispatcherPriority.Input);
    }

    private async Task ShowAsync(bool explicitly)
    {
        if (SqlJoinCompletion.Parse(_editor.Text, _editor.CaretOffset) is not null)
        {
            await ShowJoinAsync();
            return;
        }

        var request = ++_request;
        var context = SqlCompletionAnalyzer.Analyze(_editor.Text, _editor.CaretOffset);
        if (context.Expect == SqlExpect.None)
            return;

        var target = _target();
        if (context.UseDatabase is { } used && target?.OnDatabase is { } other)
            target = other(used);
        var schema = target is null ? null : SqlSchemas.For(target);
        if (schema is not null && context.Expect is not (SqlExpect.Variable or SqlExpect.TempTable))
        {
            try
            {
                await schema.EnsureLoadedAsync();
                var first = SqlCompletionEngine.Suggest(context, schema);
                if (first.MissingColumns.Count > 0)
                    await schema.LoadColumnsAsync(first.MissingColumns);
            }
            catch (Exception)
            {
                // Сервер недоступен или нет пароля — подсказываем то, что известно без базы.
            }

            // Пока грузили, пользователь мог набрать ещё: разбираем заново, по текущему тексту.
            if (request != _request || !_editor.TextArea.IsKeyboardFocusWithin)
                return;
            context = SqlCompletionAnalyzer.Analyze(_editor.Text, _editor.CaretOffset);
            if (context.Expect == SqlExpect.None)
                return;
        }

        var result = SqlCompletionEngine.Suggest(
            context, schema is { IsLoaded: true } ? schema : null, target?.Variables, target?.TempTables,
            App.CompletionAliases.Current);
        if (result.Items.Count == 0 || _window is not null)
            return;

        var bracket = context.Prefix.StartsWith('[');
        var all = result.Items.Select(i => new Data(i, bracket)).ToList();
        // Список окна оставляем пустым: отбор AvalonEdit не знает про обрывки слов, поэтому отбираем сами.
        var window = Open(context.WordStart, 380, []);
        window.CloseWhenCaretAtBeginning = !explicitly;
        _joinWindow = false;
        window.Show();
        window.CompletionList.ApplyTemplate();
        Filter(window, all, context.Prefix);
        if (window.CompletionList.ListBox.Items.Count == 0)
        {
            window.Close();
            return;
        }

        // Подписка позже, чем у самого окна: наш отбор идёт после его обработки.
        var caret = _editor.TextArea.Caret;
        EventHandler refilter = (_, _) =>
        {
            if (ReferenceEquals(_window, window) && caret.Offset >= window.StartOffset && caret.Offset <= window.EndOffset)
                Filter(window, all, _editor.Document.GetText(window.StartOffset, caret.Offset - window.StartOffset));
        };
        caret.PositionChanged += refilter;
        window.Closed += (_, _) => caret.PositionChanged -= refilter;
    }

    private static void Filter(CompletionWindow window, IReadOnlyList<Data> all, string typed)
    {
        var list = window.CompletionList.ListBox;
        list.ItemsSource = SqlCompletionMatcher.Filter(all, d => d.Item, typed, App.CompletionPriorities);
        // Пока ничего не набрано (после «.»), строка не выбрана: Tab ничего не вставит случайно.
        list.SelectedIndex = typed.Length > 0 && list.Items.Count > 0 ? 0 : -1;
        if (list.Items.Count > 0)
            list.ScrollIntoView(list.Items[0]);
    }

    private static void Theme(CompletionWindow window)
    {
        window.SetResourceReference(Control.BackgroundProperty, "MenuPopupBrush");
        window.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        window.SetResourceReference(Control.ForegroundProperty, "FgBrush");
        window.BorderThickness = new Thickness(1);
        var list = window.CompletionList.ListBox;
        if (list is null)
        {
            // Список создаётся вместе с шаблоном — оформляем после загрузки.
            window.Loaded += (_, _) => Theme(window);
            return;
        }

        list.Background = Brushes.Transparent;
        list.BorderThickness = new Thickness(0);
        list.SetResourceReference(Control.ForegroundProperty, "FgBrush");
        list.ItemContainerStyle = ItemStyle;
    }

    // Свой шаблон строки: у стандартного выделение системного цвета, не по теме.
    private static readonly Style ItemStyle = CreateItemStyle();

    private static Style CreateItemStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.PaddingProperty, new Thickness(6, 2, 6, 2));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background")
        {
            RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent
        });
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));

        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("FgBrush")));
        style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border }));
        var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        selected.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("SelectionBrush")));
        selected.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("OnSelectionBrush")));
        style.Triggers.Add(selected);
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension("HoverBrush")));
        style.Triggers.Add(hover);
        return style;
    }

    private sealed class Data : ICompletionData
    {
        private readonly string _insert;

        public bool IsSnippet { get; }

        /// <summary>Подсказка как есть (без скобки) — по ней идёт отбор.</summary>
        public SqlCompletionItem Item { get; }

        public Data(SqlCompletionItem item, bool bracket)
        {
            Item = item;
            // Начато «[Имя» — фильтруем и вставляем в скобках.
            Text = bracket ? "[" + item.Text : item.Text;
            _insert = bracket
                ? "[" + item.Text.Replace("]", "]]") + "]" + (item.Alias is null ? string.Empty : " " + item.Alias)
                : item.Insert;
            IsSnippet = item.Kind == SqlCompletionKind.Snippet;
            Priority = item.Priority;
            // Подпись уже в строке списка; отдельная всплывающая подсказка не нужна.
            Description = null;
            Content = Row(item);
        }

        public ImageSource? Image => null;
        public string Text { get; }
        public object Content { get; }
        public object? Description { get; }
        public double Priority { get; }

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs)
        {
            var document = textArea.Document;
            if (!IsSnippet)
            {
                document.Replace(completionSegment, _insert);
                return;
            }

            var start = completionSegment.Offset;
            var line = document.GetLineByOffset(start);
            var indent = new string(document.GetText(line.Offset, start - line.Offset).TakeWhile(c => c is ' ' or '\t').ToArray());
            var newLine = TextUtilities.GetNewLineFromDocument(document, line.LineNumber);
            var (text, caret) = SnippetExpander.Expand(_insert, indent, newLine);
            document.Replace(completionSegment, text);
            textArea.Caret.Offset = start + caret;
        }

        private static FrameworkElement Row(SqlCompletionItem item)
        {
            var glyph = new TextBlock { Text = Glyph(item.Kind), Width = 18, TextAlignment = TextAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, item.Kind == SqlCompletionKind.Keyword ? "FgMutedBrush" : "FgInfoBrush");
            var marked = App.CompletionPriorities.Contains(item);
            var star = new TextBlock { Text = marked ? "★" : string.Empty, Margin = new Thickness(8, 0, 0, 0) };
            star.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
            DockPanel.SetDock(star, Dock.Right);
            var detail = new TextBlock { Text = item.Detail ?? string.Empty, Margin = new Thickness(12, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            detail.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
            DockPanel.SetDock(detail, Dock.Right);
            var name = new TextBlock { Text = item.Text, TextTrimming = TextTrimming.CharacterEllipsis };
            // Прозрачный фон — чтобы щелчок попадал по всей строке.
            var row = new DockPanel
            {
                LastChildFill = true,
                Background = Brushes.Transparent,
                ToolTip = marked ? "Правая кнопка — убрать из приоритетных" : "Правая кнопка — сделать приоритетной"
            };
            DockPanel.SetDock(glyph, Dock.Left);
            row.Children.Add(glyph);
            row.Children.Add(star);
            row.Children.Add(detail);
            row.Children.Add(name);
            return row;
        }

        private static string Glyph(SqlCompletionKind kind) => kind switch
        {
            SqlCompletionKind.Table => "▦",
            SqlCompletionKind.View => "◫",
            SqlCompletionKind.TableFunction or SqlCompletionKind.Function => "ƒ",
            SqlCompletionKind.Synonym => "↪",
            SqlCompletionKind.Procedure => "▷",
            SqlCompletionKind.Column => "▪",
            SqlCompletionKind.Alias => "≡",
            SqlCompletionKind.Schema => "◇",
            SqlCompletionKind.Database => "◉",
            SqlCompletionKind.Variable => "@",
            SqlCompletionKind.TempTable => "#",
            SqlCompletionKind.CommonTable => "◌",
            SqlCompletionKind.Snippet => "✂",
            SqlCompletionKind.Join => "⋈",
            _ => "·"
        };
    }
}

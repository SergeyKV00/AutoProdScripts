using System.Globalization;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Themes;
using Microsoft.Win32;

namespace AutoProdScripts.Views.Queries;

/// <summary>Наборы результатов, сообщения, копирование, Excel и CSV — общее для скриптов и цепочек.</summary>
public partial class ResultsPanel : UserControl
{
    // Выбор группировки сохраняется между запусками до закрытия приложения.
    private static bool _grouped;

    // Счётчик времени, пока идёт запрос.
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Stopwatch _progressWatch = new();
    private string _progressText = string.Empty;

    // Таблицы наборов по порядку: одни и те же в обоих видах, чтобы порядок колонок и выделение не терялись.
    private readonly List<DataGrid> _grids = new();
    private readonly List<Border> _stackTitles = new();
    // Высоты, выставленные мышью; живут, пока показаны эти результаты.
    private readonly Dictionary<DataGrid, double> _heights = new();
    private const double DefaultHeight = 300;
    private const double MinTableHeight = 60;
    private TabItem? _stackTab;
    // В виде «друг под другом» — таблица, к которой относятся «Копировать» и CSV.
    private DataGrid? _activeGrid;

    public ResultsPanel()
    {
        InitializeComponent();
        _progressTimer.Tick += (_, _) => ShowProgress();
        // Вид могли переключить в другой вкладке запросов.
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _grids.Count > 1 && (_stackTab is not null) != Stacked)
                ArrangeResults();
        };
    }

    private static bool Stacked => App.Settings.Current.StackedResults;

    /// <summary>Идёт выполнение: в итоге — текст и растущее время. Кончается с <see cref="Clear"/>.</summary>
    public void StartProgress(string text)
    {
        _progressText = text;
        _progressWatch.Restart();
        _progressTimer.Start();
        ShowProgress();
    }

    /// <summary>Новый текст того же выполнения; после его окончания ничего не делает.</summary>
    public void Progress(string text)
    {
        if (!_progressTimer.IsEnabled)
            return;
        _progressText = text;
        ShowProgress();
    }

    private void ShowProgress()
    {
        var elapsed = _progressWatch.Elapsed;
        SummaryText.Text = $"{_progressText} {elapsed.ToString(elapsed.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss")}";
    }

    public string Summary
    {
        get => SummaryText.Text;
        set => SummaryText.Text = value;
    }

    public string Messages => MessagesBox.Text;

    /// <summary>Выделяет итог, когда данным нельзя доверять полностью.</summary>
    public void Warn(bool warn)
    {
        _warned = warn;
        SummaryText.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarnBrush" : "FgMutedBrush");
    }

    public static string Seconds(TimeSpan elapsed) => elapsed.TotalSeconds.ToString("0.00", CultureInfo.CurrentCulture) + " с";

    public void Clear()
    {
        _progressTimer.Stop();
        RemoveResultTabs();
        _grids.Clear();
        _heights.Clear();
        _activeGrid = null;
        MessagesBox.Clear();
        _results = [];
        _shownSummary = string.Empty;
        SummaryText.Text = string.Empty;
        Warn(false);
        ResultTabs.SelectedItem = MessagesTab;
        UpdateButtons();
    }

    public void ShowFailure(string message)
    {
        Clear();
        SummaryText.Text = "Не выполнено — подробности в «Сообщениях».";
        MessagesBox.Text = message;
    }

    public void Show(
        IReadOnlyList<(string Title, QueryResultSet Set)> sets,
        IReadOnlyList<string> messages,
        string summary,
        bool openMessages)
    {
        Clear();
        _results = sets;
        _grids.AddRange(sets.Select(s => CreateGrid(s.Set)));
        _activeGrid = _grids.FirstOrDefault();
        foreach (var grid in _grids)
        {
            grid.GotKeyboardFocus += (_, _) => Activate(grid);
            grid.PreviewMouseDown += (_, _) => Activate(grid);
            grid.PreviewMouseWheel += PassWheel;
        }

        MessagesBox.Text = messages.Count == 0 ? "Выполнено без сообщений." : string.Join(Environment.NewLine, messages);
        SummaryText.Text = summary;
        _shownSummary = summary;
        ArrangeResults();
        ResultTabs.SelectedIndex = !openMessages && sets.Count > 0 ? 0 : ResultTabs.Items.Count - 1;
        UpdateButtons();
    }

    private static string ResultTitle(string title, QueryResultSet set) =>
        $"{title} ({set.Rows.Count}{(set.Truncated ? "+" : "")})";

    private void RemoveResultTabs()
    {
        // Таблицу надо отцепить от прежнего места, иначе её не поставить в новое.
        foreach (var grid in _grids)
        {
            if (grid.Parent is Panel panel)
                panel.Children.Remove(grid);
            else if (grid.Parent is TabItem owner)
                owner.Content = null;
        }

        while (ResultTabs.Items.Count > 1)
            ResultTabs.Items.RemoveAt(0);
        _stackTab = null;
        _stackTitles.Clear();
    }

    /// <summary>Расставляет таблицы по выбранному виду: каждая на своей вкладке или все на одной.</summary>
    private void ArrangeResults()
    {
        var messages = ReferenceEquals(ResultTabs.SelectedItem, MessagesTab);
        RemoveResultTabs();

        // С одним набором оба вида одинаковы.
        if (Stacked && _grids.Count > 1)
        {
            var list = new StackPanel();
            for (var i = 0; i < _grids.Count; i++)
            {
                var (title, set) = _results[i];
                var grid = _grids[i];
                var caption = Caption(ResultTitle(title, set));
                caption.MouseLeftButtonDown += (_, _) => Activate(grid);
                _stackTitles.Add(caption);

                ApplyHeight(grid);
                list.Children.Add(caption);
                list.Children.Add(grid);
                list.Children.Add(Grip(grid));
            }

            _stackTab = new TabItem
            {
                Header = new TextBlock { Text = $"Результаты ({_grids.Count})" },
                Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list }
            };
            ResultTabs.Items.Insert(0, _stackTab);
            MarkActive();
        }
        else
        {
            for (var i = 0; i < _grids.Count; i++)
            {
                var (title, set) = _results[i];
                _grids[i].ClearValue(HeightProperty);
                _grids[i].ClearValue(MaxHeightProperty);
                ResultTabs.Items.Insert(i, new TabItem
                {
                    // Через TextBlock, чтобы «_» в названии не стал горячей клавишей.
                    Header = new TextBlock { Text = ResultTitle(title, set) },
                    Content = _grids[i],
                    Tag = set
                });
            }
        }

        var active = _activeGrid is null ? 0 : Math.Max(0, _grids.IndexOf(_activeGrid));
        ResultTabs.SelectedIndex = messages || _grids.Count == 0 ? ResultTabs.Items.Count - 1
            : _stackTab is null ? active : 0;
        UpdateButtons();
    }

    /// <summary>Цветная полоса с названием набора: по ней видно, где начинается следующая таблица.</summary>
    private static Border Caption(string title)
    {
        var text = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold };
        text.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        var caption = new Border { Child = text, Padding = new Thickness(8, 1, 8, 2), BorderThickness = new Thickness(4, 0, 0, 0) };
        caption.SetResourceReference(Border.BackgroundProperty, "GroupRowBrush");
        return caption;
    }

    // Без ограничения высоты таблица построила бы все строки сразу.
    private void ApplyHeight(DataGrid grid)
    {
        if (_heights.TryGetValue(grid, out var height))
        {
            grid.ClearValue(MaxHeightProperty);
            grid.Height = height;
        }
        else
        {
            grid.ClearValue(HeightProperty);
            grid.MaxHeight = DefaultHeight;
        }
    }

    private Thumb Grip(DataGrid grid)
    {
        var grip = new Thumb
        {
            Style = (Style)FindResource("TableGrip"),
            Margin = new Thickness(0, 0, 0, 4),
            ToolTip = "Потяните, чтобы изменить высоту таблицы. Двойной щелчок — как было"
        };
        grip.DragDelta += (_, e) =>
        {
            var current = _heights.TryGetValue(grid, out var chosen) ? chosen : grid.ActualHeight;
            _heights[grid] = Math.Max(MinTableHeight, current + e.VerticalChange);
            ApplyHeight(grid);
        };
        grip.MouseDoubleClick += (_, _) =>
        {
            _heights.Remove(grid);
            ApplyHeight(grid);
        };
        return grip;
    }

    private void Stacked_Click(object sender, RoutedEventArgs e)
    {
        var settings = App.Settings.Current;
        settings.StackedResults = StackedBox.IsChecked == true;
        try
        {
            App.Settings.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            QueryLog.Warn("Не удалось запомнить вид результатов.");
        }

        ArrangeResults();
    }

    private void Activate(DataGrid grid)
    {
        _activeGrid = grid;
        MarkActive();
    }

    private void MarkActive()
    {
        for (var i = 0; i < _stackTitles.Count; i++)
        {
            // Выбранная таблица (её берут «Копировать» и CSV) — с полосой другого цвета слева.
            _stackTitles[i].SetResourceReference(Border.BorderBrushProperty,
                ReferenceEquals(_grids[i], _activeGrid) ? "QuickAddBrush" : "AccentBrush");
        }
    }

    /// <summary>Таблица, дошедшая до края (или вся видимая), отдаёт колесо общему списку.</summary>
    private void PassWheel(object sender, MouseWheelEventArgs e)
    {
        var grid = (DataGrid)sender;
        if (_stackTab is null || Keyboard.Modifiers != ModifierKeys.None || grid.Parent is not UIElement list)
            return;
        if (FindScroll(grid) is { } scroll
            && (e.Delta > 0 ? scroll.VerticalOffset > 0 : scroll.VerticalOffset < scroll.ScrollableHeight))
            return;

        e.Handled = true;
        list.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent, Source = grid });
    }

    private static ScrollViewer? FindScroll(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as ScrollViewer ?? FindScroll(child)) is { } found)
                return found;
        }

        return null;
    }

    internal static DataGrid CreateGrid(QueryResultSet set)
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false,
            IsReadOnly = true,
            // Иначе при группировке сама подсвечивается первая ячейка.
            IsSynchronizedWithCurrentItem = false,
            CanUserSortColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            EnableColumnVirtualization = true,
            SelectionUnit = DataGridSelectionUnit.CellOrRowHeader,
            ClipboardCopyMode = DataGridClipboardCopyMode.ExcludeHeader,
            Tag = set
        };
        // Через шаблон, иначе «_» в имени колонки съедается как горячая клавиша.
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding());
        var header = new DataTemplate { VisualTree = text };
        var widths = ColumnWidths(set);

        for (var i = 0; i < set.Columns.Count; i++)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = set.Columns[i],
                HeaderTemplate = header,
                Binding = CellBinding(i, ResultFormatter.CellPreviewLength),
                // Постоянная ширина: с «Auto» таблица при каждой прокрутке заново меряет колонки и тормозит.
                Width = new DataGridLength(widths[i]),
                MaxWidth = MaxColumnWidth
            });
        }

        AddRowNumbers(grid, set);

        // Своё копирование: у одной ячейки — только значение, без заголовка и переноса в конце.
        grid.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
            (_, e) =>
            {
                e.Handled = true;
                CopyCells(grid, includeHeader: false);
            },
            (_, e) =>
            {
                e.CanExecute = grid.SelectedCells.Count > 0;
                e.Handled = true;
            }));

        var copy = new MenuItem { Header = "Копировать", InputGestureText = "Ctrl+C" };
        copy.Click += (_, _) => CopyCells(grid, includeHeader: false);
        var copyWithHeader = new MenuItem { Header = "Копировать с заголовками" };
        copyWithHeader.Click += (_, _) => CopyCells(grid, includeHeader: true);
        var menu = new ContextMenu();
        menu.Items.Add(copy);
        menu.Items.Add(copyWithHeader);
        AddContentItems(grid, set, menu);
        menu.Opened += (_, _) => copy.IsEnabled = copyWithHeader.IsEnabled = grid.SelectedCells.Count > 0;
        grid.ContextMenu = menu;

        // Растянутая мышью колонка показывает больше значения. Захваты в заголовках — это Thumb.
        grid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => FitCells(grid)), handledEventsToo: true);
        // Двойной щелчок по захвату подбирает ширину по содержимому.
        grid.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && e.OriginalSource is DependencyObject source && IsInside<Thumb>(source))
                grid.Dispatcher.BeginInvoke(() => FitCells(grid), DispatcherPriority.Background);
        };

        grid.ItemsSource = set.Rows;
        return grid;
    }

    /// <summary>«Посмотреть как JSON / XML» для ячейки, на которой открыли меню.</summary>
    private static void AddContentItems(DataGrid grid, QueryResultSet set, ContextMenu menu)
    {
        string? text = null;
        var json = new MenuItem { Header = "Посмотреть как JSON" };
        json.Click += (_, _) => ShowContent(CellContentKind.Json);
        var xml = new MenuItem { Header = "Посмотреть как XML" };
        xml.Click += (_, _) => ShowContent(CellContentKind.Xml);
        menu.Items.Add(new Separator());
        menu.Items.Add(json);
        menu.Items.Add(xml);

        // С клавиатуры источник — ячейка с фокусом, мышью — то, что под курсором.
        grid.ContextMenuOpening += (_, e) =>
        {
            text = null;
            if (e.OriginalSource is DependencyObject source && FindParent<DataGridCell>(source) is { Column: not null } cell)
            {
                // Правая кнопка сама ячейку не выделяет, и меню относилось бы к другой.
                if (!cell.IsSelected && grid.SelectionUnit != DataGridSelectionUnit.FullRow)
                {
                    grid.UnselectAllCells();
                    cell.IsSelected = true;
                }

                // Строки — разные массивы: ищем по самой ссылке.
                var row = -1;
                for (var i = 0; i < set.Rows.Count && row < 0; i++)
                {
                    if (ReferenceEquals(set.Rows[i], cell.DataContext))
                        row = i;
                }

                if (row >= 0)
                    text = CellContent.TextOf(set, row, grid.Columns.IndexOf(cell.Column));
            }

            var kind = CellContent.Guess(text);
            json.IsEnabled = kind == CellContentKind.Json;
            xml.IsEnabled = kind == CellContentKind.Xml;
        };

        void ShowContent(CellContentKind kind)
        {
            if (text is null)
                return;
            var view = CellContent.Format(text, kind);
            var name = kind == CellContentKind.Json ? "JSON" : "XML";
            new TextPreviewWindow("Значение ячейки — " + name, view.Text,
                view.Error is null ? $"{name} с отступами. Исходное значение копируется из таблицы."
                    : view.Error + " Показано как есть.",
                kind == CellContentKind.Json ? SqlHighlightingLoader.Json() : SqlHighlightingLoader.Xml())
            {
                Owner = Window.GetWindow(grid)
            }.ShowDialog();
        }
    }

    private static Binding CellBinding(int column, int limit) => new($"[{column}]")
    {
        Mode = BindingMode.OneWay,
        Converter = CellConverter.Instance,
        ConverterParameter = limit
    };

    /// <summary>Под новую ширину колонок: сколько знаков отдавать ячейкам.</summary>
    private static void FitCells(DataGrid grid)
    {
        for (var i = 0; i < grid.Columns.Count; i++)
        {
            if (grid.Columns[i] is not DataGridTextColumn { Binding: Binding binding } column)
                continue;
            // Подобранную по содержимому ширину фиксируем: «Auto» тормозит прокрутку.
            if (column.Width.IsAuto && column.ActualWidth > 0)
                column.Width = new DataGridLength(column.ActualWidth);
            var width = column.Width.IsAbsolute ? column.Width.Value : column.ActualWidth;
            var limit = ResultFormatter.PreviewLength(width);
            if (!Equals(binding.ConverterParameter, limit))
                column.Binding = CellBinding(i, limit);
        }
    }

    private static bool IsInside<T>(DependencyObject element) where T : DependencyObject => FindParent<T>(element) is not null;

    private static T? FindParent<T>(DependencyObject element) where T : DependencyObject
    {
        for (var current = element; current is Visual; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T found)
                return found;
        }

        return null;
    }

    // Сама подбирается не шире этого…
    private const double InitialColumnWidth = 500;

    // …а мышью колонку можно растянуть во много раз.
    private const double MaxColumnWidth = 4000;

    // По стольким первым строкам подбирается ширина колонок.
    private const int WidthSampleRows = 200;

    /// <summary>Ширина колонок по заголовку и самым длинным значениям из первых строк.</summary>
    private static double[] ColumnWidths(QueryResultSet set)
    {
        var family = Application.Current.TryFindResource("AppFontFamily") as FontFamily ?? SystemFonts.MessageFontFamily;
        var normal = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var bold = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        double Measure(string value, Typeface face) =>
            new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face,
                SystemFonts.MessageFontSize, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace;

        var rows = Math.Min(set.Rows.Count, WidthSampleRows);
        var widths = new double[set.Columns.Count];
        for (var column = 0; column < widths.Length; column++)
        {
            // Меряем только несколько самых длинных: мерить все значения долго.
            var longest = Enumerable.Range(0, rows)
                .Select(row => ResultFormatter.ToCell(set.Rows[row][column]))
                .OrderByDescending(v => v.Length)
                .Take(3);
            var cells = longest.Select(v => Measure(v, normal)).DefaultIfEmpty(0).Max();
            // Запас на отступы ячейки и заголовка.
            var width = Math.Max(cells + 14, Measure(set.Columns[column], bold) + 20);
            widths[column] = Math.Ceiling(Math.Clamp(width, 40, InitialColumnWidth));
        }

        return widths;
    }

    /// <summary>Номер строки в заголовке строки. Номер — позиция в наборе, поэтому при группировке он сквозной.</summary>
    private static void AddRowNumbers(DataGrid grid, QueryResultSet set)
    {
        var index = RowIndex(set);
        var digits = Math.Max(2, set.Rows.Count.ToString(CultureInfo.InvariantCulture).Length);

        // Ширина по самому длинному номеру, иначе при прокрутке колонки «прыгают».
        var style = new Style(typeof(DataGridRowHeader), Application.Current.TryFindResource(typeof(DataGridRowHeader)) as Style);
        style.Setters.Add(new Setter(WidthProperty, 16.0 + digits * 7.5));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 0, 6, 0)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Right));
        style.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension("FgMutedBrush")));
        grid.RowHeaderStyle = style;

        grid.LoadingRow += (_, e) =>
            e.Row.Header = index.TryGetValue(e.Row.Item, out var i) ? (i + 1).ToString(CultureInfo.CurrentCulture) : null;
    }

    // Строки — разные массивы, поэтому номер находим по самой ссылке на строку.
    private static Dictionary<object, int> RowIndex(QueryResultSet set)
    {
        var index = new Dictionary<object, int>(set.Rows.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < set.Rows.Count; i++)
            index.TryAdd(set.Rows[i], i);
        return index;
    }

    /// <summary>Выделенные ячейки в буфер; без выделения — ничего.</summary>
    private static bool CopyCells(DataGrid grid, bool includeHeader)
    {
        if (grid.Tag is not QueryResultSet set || grid.SelectedCells.Count == 0)
            return true;

        var index = RowIndex(set);
        var cells = grid.SelectedCells
            .Where(c => c.Item is not null && index.ContainsKey(c.Item) && c.Column is not null)
            .Select(c => (Row: index[c.Item], Column: grid.Columns.IndexOf(c.Column)))
            .Where(c => c.Column >= 0)
            .ToList();
        var order = grid.Columns.OrderBy(c => c.DisplayIndex).Select(c => grid.Columns.IndexOf(c)).ToList();
        var text = ResultFormatter.ToClipboard(set, cells, includeHeader, order);
        if (text.Length == 0)
            return true;

        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private (QueryResultSet Set, DataGrid Grid)? CurrentResult()
    {
        var grid = _stackTab is not null && ReferenceEquals(ResultTabs.SelectedItem, _stackTab)
            ? _activeGrid
            : (ResultTabs.SelectedItem as TabItem)?.Content as DataGrid;
        return grid is { Tag: QueryResultSet set } ? (set, grid) : null;
    }

    /// <summary>Таблицы, видные на выбранной вкладке.</summary>
    private IReadOnlyList<(QueryResultSet Set, DataGrid Grid)> ShownGrids()
    {
        if (_stackTab is not null && ReferenceEquals(ResultTabs.SelectedItem, _stackTab))
            return _grids.Select(g => ((QueryResultSet)g.Tag, g)).ToList();
        return CurrentResult() is { } current ? [current] : [];
    }

    private void ResultTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true;
        if (ReferenceEquals(e.OriginalSource, ResultTabs))
            UpdateButtons();
    }

    private void UpdateButtons()
    {
        var hasResult = CurrentResult() is not null;
        CopyButton.IsEnabled = hasResult;
        ExportButton.IsEnabled = hasResult;
        // Excel выбирает наборы сам, поэтому доступен и на вкладке «Сообщения».
        ExcelButton.IsEnabled = _results.Count > 0;

        var shown = ShownGrids();
        GroupBox.Visibility = shown.Any(g => g.Set.RowGroups is not null) ? Visibility.Visible : Visibility.Collapsed;
        GroupBox.IsChecked = _grouped;
        foreach (var (set, grid) in shown)
            ApplyGrouping(set, grid);
        StackedBox.Visibility = _grids.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        StackedBox.IsChecked = Stacked;
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        _grouped = GroupBox.IsChecked == true;
        foreach (var (set, grid) in ShownGrids())
            ApplyGrouping(set, grid);
    }

    private void ApplyGrouping(QueryResultSet set, DataGrid grid)
    {
        if (set.RowGroups is not { } groups)
            return;

        var grouped = grid.ItemsSource is ListCollectionView;
        if (grouped == _grouped)
            return;

        grid.UnselectAllCells();
        if (!_grouped)
        {
            grid.GroupStyle.Clear();
            grid.ItemsSource = set.Rows;
            return;
        }

        // Строки — разные массивы, поэтому метку находим по самой ссылке на строку.
        var byRow = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < set.Rows.Count; i++)
            byRow[set.Rows[i]] = groups[i];

        var view = new ListCollectionView(set.Rows.ToList());
        view.GroupDescriptions.Add(new RowGroupDescription(byRow));

        grid.GroupStyle.Clear();
        grid.GroupStyle.Add(new GroupStyle { ContainerStyle = (Style)FindResource("RegionGroup") });

        // Без этого группировка отключает виртуализацию, и большая выгрузка подвешивает окно.
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(grid, true);
        grid.ItemsSource = view;
    }

    private sealed class RowGroupDescription(IReadOnlyDictionary<object, string> groups) : GroupDescription
    {
        public override object GroupNameFromItem(object item, int level, CultureInfo culture) => groups[item];
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentResult() is not { } current)
            return;

        // Кнопка — весь набор (или выделенное) вместе с заголовками.
        var all = current.Grid.SelectedCells.Count <= 1;
        if (all)
            current.Grid.SelectAllCells();
        if (!CopyCells(current.Grid, includeHeader: true))
            SummaryText.Text = "Буфер обмена занят другой программой, попробуйте ещё раз.";
        if (all)
            current.Grid.UnselectAllCells();
    }

    /// <summary>Сохранить текущий результат в CSV (с выбором файла). Без результата — ничего.</summary>
    public void ExportCsv()
    {
        if (ExportButton.IsEnabled)
            Export_Click(this, new RoutedEventArgs());
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentResult() is not { } current)
            return;

        var dialog = new SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = $"result_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, ResultFormatter.ToCsv(current.Set), new UTF8Encoding(true));
            QueryLog.Action($"Экспорт в CSV: строк {current.Set.Rows.Count}.");
            SummaryText.Text = current.Set.Truncated
                ? "Сохранено. В файле только строки в пределах лимита."
                : "Сохранено в CSV.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SummaryText.Text = "Не удалось сохранить файл: " + ex.Message;
        }
    }

    private sealed class CellConverter : IValueConverter
    {
        public static readonly CellConverter Instance = new();

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            ResultFormatter.ToCell(value, parameter as int? ?? ResultFormatter.CellPreviewLength);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

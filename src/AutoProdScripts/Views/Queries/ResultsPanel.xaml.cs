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
using System.Windows.Threading;
using AutoProdScripts.Core.Execution;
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

    public ResultsPanel()
    {
        InitializeComponent();
        _progressTimer.Tick += (_, _) => ShowProgress();
    }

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
        while (ResultTabs.Items.Count > 1)
            ResultTabs.Items.RemoveAt(0);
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
        for (var i = 0; i < sets.Count; i++)
        {
            var (title, set) = sets[i];
            ResultTabs.Items.Insert(i, new TabItem
            {
                // Через TextBlock, чтобы «_» в названии не стал горячей клавишей.
                Header = new TextBlock { Text = $"{title} ({set.Rows.Count}{(set.Truncated ? "+" : "")})" },
                Content = CreateGrid(set),
                Tag = set
            });
        }

        MessagesBox.Text = messages.Count == 0 ? "Выполнено без сообщений." : string.Join(Environment.NewLine, messages);
        SummaryText.Text = summary;
        _results = sets;
        _shownSummary = summary;
        ResultTabs.SelectedIndex = !openMessages && sets.Count > 0 ? 0 : ResultTabs.Items.Count - 1;
        UpdateButtons();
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

        for (var i = 0; i < set.Columns.Count; i++)
        {
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = set.Columns[i],
                HeaderTemplate = header,
                Binding = new Binding($"[{i}]") { Mode = BindingMode.OneWay, Converter = CellConverter.Instance },
                MaxWidth = 500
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
        menu.Opened += (_, _) => copy.IsEnabled = copyWithHeader.IsEnabled = grid.SelectedCells.Count > 0;
        grid.ContextMenu = menu;

        grid.ItemsSource = set.Rows;
        return grid;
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

    private (QueryResultSet Set, DataGrid Grid)? CurrentResult() =>
        ResultTabs.SelectedItem is TabItem { Tag: QueryResultSet set, Content: DataGrid grid } ? (set, grid) : null;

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

        var current = CurrentResult();
        GroupBox.Visibility = current?.Set.RowGroups is not null ? Visibility.Visible : Visibility.Collapsed;
        GroupBox.IsChecked = _grouped;
        if (current is { } result)
            ApplyGrouping(result.Set, result.Grid);
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        _grouped = GroupBox.IsChecked == true;
        if (CurrentResult() is { } current)
            ApplyGrouping(current.Set, current.Grid);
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
            ResultFormatter.Format(value);

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}

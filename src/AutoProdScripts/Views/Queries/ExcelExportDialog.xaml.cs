using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AutoProdScripts.Core.Execution;
using Microsoft.Win32;

namespace AutoProdScripts.Views.Queries;

/// <summary>Что и как выгружать в Excel: результаты, имена листов, колонки и их порядок.</summary>
public partial class ExcelExportDialog : Window
{
    private readonly List<SheetChoice> _sheets;
    private readonly string[] _reserved;
    private Point _dragStart;
    private ColumnChoice? _dragged;

    /// <param name="results">Результаты: название, набор и порядок колонок на экране.</param>
    /// <param name="reserved">Имена листов, занятые самой программой.</param>
    internal ExcelExportDialog(
        IReadOnlyList<(string Title, QueryResultSet Set, IReadOnlyList<int> Order)> results,
        params string[] reserved)
    {
        InitializeComponent();
        _reserved = reserved;
        var names = ExcelWriter.DefaultSheetNames(results.Select(r => r.Title), reserved);
        _sheets = results.Select((r, i) => new SheetChoice(r.Title, r.Set, r.Order, names[i])).ToList();
        foreach (var sheet in _sheets)
        {
            sheet.PropertyChanged += (_, _) => Validate();
            foreach (var column in sheet.Columns)
                column.PropertyChanged += (_, _) => Validate();
        }

        // Один результат выбирать не из чего.
        if (_sheets.Count == 1)
            SheetsPane.Visibility = Visibility.Collapsed;
        SheetList.ItemsSource = _sheets;
        SheetList.SelectedIndex = 0;
    }

    /// <summary>Выбранный файл — после «Экспортировать».</summary>
    public string FileName { get; private set; } = string.Empty;

    /// <summary>Листы в том виде, как их настроил пользователь.</summary>
    internal IReadOnlyList<(string Title, ExcelSheet Sheet)> Chosen =>
        _sheets.Where(s => s.Include)
            .Select(s => (s.Title, new ExcelSheet(
                s.Name, s.Set, s.Columns.Where(c => c.Include).Select(c => c.Index).ToList())))
            .ToList();

    private SheetChoice? Current => SheetList.SelectedItem as SheetChoice;

    private void SheetList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Current is not { } sheet)
            return;
        NameBox.Text = sheet.Name;
        ColumnList.ItemsSource = sheet.Columns;
        ColumnList.SelectedIndex = sheet.Columns.Count > 0 ? 0 : -1;
        Validate();
    }

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (Current is not { } sheet)
            return;
        sheet.Name = NameBox.Text;
        Validate();
    }

    private void Validate()
    {
        var error = Error();
        ErrorText.Text = error ?? string.Empty;
        ExportButton.IsEnabled = error is null;
        if (Current is { } sheet)
            ColumnsText.Text = $"Колонки: {sheet.Columns.Count(c => c.Include)} из {sheet.Columns.Count}";
        UpdateMoveButtons();
    }

    private string? Error()
    {
        var chosen = _sheets.Where(s => s.Include).ToList();
        if (chosen.Count == 0)
            return "Отметьте хотя бы один результат.";

        var used = new HashSet<string>(_reserved, StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in chosen)
        {
            var where = _sheets.Count > 1 ? $"«{sheet.Title}»: " : string.Empty;
            if (ExcelWriter.SheetNameError(sheet.Name) is { } bad)
                return where + bad;
            if (!used.Add(sheet.Name))
                return where + $"имя листа «{sheet.Name}» уже занято.";
            if (!sheet.Columns.Any(c => c.Include))
                return where + "отметьте хотя бы одну колонку.";
        }

        return null;
    }

    private void AllColumns_Click(object sender, RoutedEventArgs e) => SetColumns(true);

    private void NoColumns_Click(object sender, RoutedEventArgs e) => SetColumns(false);

    private void SetColumns(bool include)
    {
        foreach (var column in Current?.Columns ?? [])
            column.Include = include;
    }

    private void ColumnList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateMoveButtons();

    private void UpdateMoveButtons()
    {
        var index = ColumnList.SelectedIndex;
        UpButton.IsEnabled = index > 0;
        DownButton.IsEnabled = index >= 0 && index < ColumnList.Items.Count - 1;
    }

    private void Up_Click(object sender, RoutedEventArgs e) => Move(ColumnList.SelectedIndex, ColumnList.SelectedIndex - 1);

    private void Down_Click(object sender, RoutedEventArgs e) => Move(ColumnList.SelectedIndex, ColumnList.SelectedIndex + 1);

    private void Move(int from, int to)
    {
        if (Current is not { } sheet || from < 0 || to < 0 || from >= sheet.Columns.Count || to >= sheet.Columns.Count)
            return;
        sheet.Columns.Move(from, to);
        ColumnList.SelectedIndex = to;
        ColumnList.ScrollIntoView(ColumnList.SelectedItem);
        UpdateMoveButtons();
    }

    private void ColumnList_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down)
            Move(ColumnList.SelectedIndex, ColumnList.SelectedIndex + (key == Key.Up ? -1 : 1));
        else if (key == Key.Space && ColumnList.SelectedItem is ColumnChoice column)
            column.Include = !column.Include;
        else
            return;

        e.Handled = true;
        // Фокус остаётся на строке, чтобы клавиши можно было нажимать подряд.
        (ColumnList.ItemContainerGenerator.ContainerFromIndex(ColumnList.SelectedIndex) as ListBoxItem)?.Focus();
    }

    private void ColumnList_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(ColumnList);
        // Щелчок по флажку или полосе прокрутки — не начало перетаскивания.
        _dragged = IsInside<CheckBox>(e.OriginalSource) ? null : ColumnAt(e.OriginalSource);
    }

    private void ColumnList_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragged is not { } column || e.LeftButton != MouseButtonState.Pressed)
            return;
        var moved = e.GetPosition(ColumnList) - _dragStart;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _dragged = null;
        DragDrop.DoDragDrop(ColumnList, new DataObject(typeof(ColumnChoice), column), DragDropEffects.Move);
    }

    private void ColumnList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(ColumnChoice)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void ColumnList_Drop(object sender, DragEventArgs e)
    {
        if (Current is not { } sheet || e.Data.GetData(typeof(ColumnChoice)) is not ColumnChoice column)
            return;
        // Мимо строк — в конец списка.
        var to = ColumnAt(e.OriginalSource) is { } target ? sheet.Columns.IndexOf(target) : sheet.Columns.Count - 1;
        Move(sheet.Columns.IndexOf(column), to);
    }

    private ColumnChoice? ColumnAt(object source) =>
        source is DependencyObject element
        && ItemsControl.ContainerFromElement(ColumnList, element) is ListBoxItem { DataContext: ColumnChoice column }
            ? column
            : null;

    private static bool IsInside<T>(object source) where T : DependencyObject
    {
        for (var element = source as DependencyObject; element is Visual; element = VisualTreeHelper.GetParent(element))
        {
            if (element is T)
                return true;
        }

        return false;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        // Файл спрашиваем здесь: при отмене настройки листов и колонок не теряются.
        var dialog = new SaveFileDialog
        {
            Filter = "Книга Excel (*.xlsx)|*.xlsx",
            FileName = $"result_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        FileName = dialog.FileName;
        DialogResult = true;
    }

    private abstract class Choice : INotifyPropertyChanged
    {
        private bool _include = true;

        public bool Include
        {
            get => _include;
            set
            {
                if (_include == value)
                    return;
                _include = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Include)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class SheetChoice(string title, QueryResultSet set, IReadOnlyList<int> order, string name) : Choice
    {
        public string Title { get; } = title;
        public QueryResultSet Set { get; } = set;
        public string Name { get; set; } = name;
        public string Caption => $"{Title} — строк: {Set.Rows.Count}{(Set.Truncated ? "+" : "")}";

        public ObservableCollection<ColumnChoice> Columns { get; } =
            new(order.Select(i => new ColumnChoice(i, set.Columns[i])));
    }

    private sealed class ColumnChoice(int index, string name) : Choice
    {
        public int Index { get; } = index;
        public string Name { get; } = name;
    }
}

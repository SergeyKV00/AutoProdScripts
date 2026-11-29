using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AutoProdScripts.Core.Diagnostics;

namespace AutoProdScripts.Views.Queries;

/// <summary>Панель логов внизу «Запросов»: действия и служебные обращения к серверам.</summary>
public partial class LogPanel : UserControl
{
    private sealed record Row(ActivityEntry Entry)
    {
        public string Line => $"{Entry.Time:HH:mm:ss}  {(Entry.Kind == ActivityKind.SystemQuery ? "⚙" : "•")} {Entry.Message}";
        public ActivityLevel Level => Entry.Level;
    }

    private readonly ObservableCollection<Row> _rows = new();
    private long _lastId;
    private int _refreshQueued;

    public LogPanel()
    {
        InitializeComponent();
        EntriesList.ItemsSource = _rows;
        ActivityLog.Shared.Changed += QueueRefresh;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                Reload();
        };
    }

    public event Action? CloseRequested;

    // Записи приходят и из фоновых потоков, пачками: достаточно одного обновления на пачку.
    private void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
            Dispatcher.BeginInvoke(AppendNew, DispatcherPriority.Background);
    }

    private void AppendNew()
    {
        Interlocked.Exchange(ref _refreshQueued, 0);
        // Скрытую панель не обновляем — при показе она перечитает журнал.
        if (!IsVisible)
            return;

        var entries = ActivityLog.Shared.After(0);
        if (entries.Count == 0)
        {
            _rows.Clear();
            return;
        }

        while (_rows.Count > 0 && _rows[0].Entry.Id < entries[0].Id)
            _rows.RemoveAt(0);

        var added = false;
        foreach (var entry in entries.Where(e => e.Id > _lastId))
        {
            _lastId = entry.Id;
            if (!Shown(entry))
                continue;
            _rows.Add(new Row(entry));
            added = true;
        }

        // Пока пользователь читает выбранную запись, список не прокручиваем.
        if (added && EntriesList.SelectedItem is null)
            EntriesList.ScrollIntoView(_rows[^1]);
    }

    private void Reload()
    {
        _rows.Clear();
        _lastId = 0;
        AppendNew();
    }

    private bool Shown(ActivityEntry entry) =>
        entry.Kind == ActivityKind.SystemQuery ? SystemBox.IsChecked == true : ActionsBox.IsChecked == true;

    private void Filter_Click(object sender, RoutedEventArgs e) => Reload();

    private static string FullText(ActivityEntry entry) =>
        $"{entry.Time:HH:mm:ss}  {entry.Message}" + (entry.Details is null ? string.Empty : Environment.NewLine + entry.Details);

    private void Entries_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true;
        DetailsBox.Text = EntriesList.SelectedItem is Row row ? FullText(row.Entry) : string.Empty;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        var selected = EntriesList.SelectedItems.OfType<Row>().OrderBy(r => r.Entry.Id).ToList();
        var rows = selected.Count > 0 ? selected : _rows.ToList();
        if (rows.Count == 0)
            return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(r => FullText(r.Entry))));
        }
        catch (COMException)
        {
            ActivityLog.Shared.Action("Буфер обмена занят другой программой.", ActivityLevel.Warning);
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        ActivityLog.Shared.Clear();
        _rows.Clear();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}

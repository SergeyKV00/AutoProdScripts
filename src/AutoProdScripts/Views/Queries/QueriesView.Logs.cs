using System.Windows;
using System.Windows.Controls.Primitives;

namespace AutoProdScripts.Views.Queries;

/// <summary>Панель логов в самом низу раздела: показ, высота и их сохранение.</summary>
public partial class QueriesView
{
    public bool LogsVisible => _explorerState.LogsVisible;

    private void InitializeLogs()
    {
        Logs.CloseRequested += ToggleLogs;
        LayoutLogs();
    }

    /// <summary>Показать или скрыть панель логов (Ctrl+J, Вид → Панель логов).</summary>
    public void ToggleLogs()
    {
        if (!_initialized)
            return;
        _explorerState.LogsVisible = !_explorerState.LogsVisible;
        LayoutLogs();
        ScheduleExplorerSave();
    }

    private void LayoutLogs()
    {
        var visible = _explorerState.LogsVisible;
        var rows = WorkArea.RowDefinitions;
        rows[1].Height = new GridLength(visible ? 6 : 0);
        rows[2].MinHeight = visible ? 80 : 0;
        rows[2].Height = new GridLength(visible ? _explorerState.LogsHeight : 0);
        LogsSplitter.Visibility = Logs.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LogsSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _explorerState.LogsHeight = WorkArea.RowDefinitions[2].ActualHeight;
        ScheduleExplorerSave();
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Views.Queries;

/// <summary>Экспорт в Excel: настройка в <see cref="ExcelExportDialog"/>, затем запись файла.</summary>
public partial class ResultsPanel
{
    private IReadOnlyList<(string Title, QueryResultSet Set)> _results = [];
    private string _shownSummary = string.Empty;
    private bool _warned;

    private const string NotesSheet = "Внимание";

    private void Excel_Click(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0)
            return;

        // Снимок: пока окно открыто, мог закончиться новый запуск.
        var results = _results;
        var summary = _warned ? _shownSummary : null;

        var dialog = ExportDialog(results, summary);
        dialog.Owner = Window.GetWindow(this);
        if (dialog.ShowDialog() == true)
            SaveExcel(dialog.FileName, dialog.Chosen, summary);
    }

    internal ExcelExportDialog ExportDialog(IReadOnlyList<(string Title, QueryResultSet Set)> results, string? summary)
    {
        // Колонки предлагаются в том порядке, в каком стоят в таблице на экране.
        var choices = results.Select((r, i) => (r.Title, r.Set, ScreenOrder(r.Set, i))).ToList();
        var mayHaveNotes = summary is not null || results.Any(r => r.Set.Truncated);
        return new ExcelExportDialog(choices, mayHaveNotes ? [NotesSheet] : []);
    }

    private IReadOnlyList<int> ScreenOrder(QueryResultSet set, int tab) =>
        ResultTabs.Items[tab] is TabItem { Content: DataGrid grid } && ReferenceEquals(grid.Tag, set)
            ? grid.Columns.OrderBy(c => c.DisplayIndex).Select(c => grid.Columns.IndexOf(c)).ToList()
            : Enumerable.Range(0, set.Columns.Count).ToList();

    private void SaveExcel(string path, IReadOnlyList<(string Title, ExcelSheet Sheet)> chosen, string? summary)
    {
        // Неполные данные помечаются и в самом файле: его будут читать без этого окна.
        var notes = new List<string>();
        if (summary is not null)
            notes.Add(summary);
        notes.AddRange(chosen.Where(c => c.Sheet.Result.Truncated)
            .Select(c => $"«{c.Title}» (лист «{c.Sheet.Name}»): сохранены не все строки — достигнут лимит."));

        var sheets = chosen.Select(c => c.Sheet).ToList();
        if (notes.Count > 0)
        {
            sheets.Insert(0, new ExcelSheet(NotesSheet, new QueryResultSet(
                ["Данные неполные"], notes.Select(n => new object?[] { n }).ToList(), false)));
        }

        // Через временный файл: при сбое не остаётся недописанная книга и не портится прежняя.
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            int cut;
            using (var stream = File.Create(temp))
                cut = ExcelWriter.Write(stream, sheets);
            File.Move(temp, path, overwrite: true);

            QueryLog.Action($"Экспорт в Excel: наборов {chosen.Count}, строк {chosen.Sum(c => c.Sheet.Result.Rows.Count)}.");
            SummaryText.Text = "Сохранено в Excel."
                               + (cut > 0 ? $" Обрезано значений длиннее {ExcelWriter.MaxCellLength} знаков: {cut}." : "")
                               + (notes.Count > 0 ? $" ⚠ Данные в файле неполные — см. лист «{NotesSheet}»." : "");
            if (cut > 0)
                SummaryText.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SummaryText.Text = "Не удалось сохранить файл: " + ex.Message;
        }
        finally
        {
            DeleteIfLeft(temp);
        }
    }

    private static void DeleteIfLeft(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            QueryLog.Warn("Не удалось удалить временный файл экспорта.");
        }
    }
}

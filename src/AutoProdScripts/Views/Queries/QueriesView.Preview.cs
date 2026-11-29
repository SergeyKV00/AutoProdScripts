using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Итоговый скрипт справа от редактора: с учётом выключенных условных частей и выделения, со значениями
/// вместо параметров. Только посмотреть и скопировать.
/// </summary>
public partial class QueriesView
{
    private bool _previewShown;

    private void InitializePreview() => Editor.TextArea.SelectionChanged += (_, _) => SchedulePreview();

    /// <summary>Не разбираем текст на каждое движение мыши и каждый набранный знак значения.</summary>
    private void SchedulePreview()
    {
        if (!_previewShown || _switching)
            return;
        _checkTimer.Stop();
        _checkTimer.Start();
    }

    private void TogglePreview_Click(object sender, RoutedEventArgs e) => ShowPreview(!_previewShown);

    private void ShowPreview(bool show)
    {
        _previewShown = show;
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        PreviewPane.Visibility = visibility;
        PreviewSplitter.Visibility = visibility;
        // Ширины задаём заново: перетаскивание разделителя их меняет.
        EditorColumn.Width = new GridLength(1, GridUnitType.Star);
        PreviewSplitterColumn.Width = new GridLength(show ? 6 : 0);
        PreviewColumn.Width = show ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        PreviewColumn.MinWidth = show ? 160 : 0;
        PreviewButton.Content = show ? "Скрыть итоговый скрипт" : "Показать итоговый скрипт";
        // Строки параметров должны соответствовать тексту, даже если проверка по таймеру ещё не прошла.
        if (show)
            CheckScript();
    }

    /// <summary>Вызывается после каждой проверки скрипта, когда строки параметров уже построены.</summary>
    private void UpdatePreview()
    {
        if (!_previewShown || _active is not { IsChain: false } doc)
            return;

        var (sql, note, brushKey) = BuildPreview(doc);
        SetPreview(sql ?? string.Empty, note, brushKey);
    }

    /// <returns>Sql = null — итоговый скрипт собрать нельзя, причина в Note.</returns>
    private (string? Sql, string Note, string BrushKey) BuildPreview(QueryDocument doc)
    {
        // Как при запуске: выделенное берётся отдельно.
        var selection = Editor.SelectionLength > 0;
        var sql = selection ? Editor.SelectedText : Editor.Text;
        var layout = ConditionalFragments.Find(sql);
        if (!layout.IsValid)
        {
            return (null, "Ошибка в пометках условных параметров." + Environment.NewLine
                          + string.Join(Environment.NewLine, layout.Errors.Take(3)), "DangerBrush");
        }

        var off = Disabled(doc, layout);
        var preview = ParameterPreview.Substitute(layout.Preview(sql, off),
            doc.Rows.Values.Where(r => !ConditionalFragments.IsSwitch(r.Name)).Select(r => r.Value()));
        var note = SqlPreviewWindow.Describe(off, layout.Parts.Count > 0)
                   + (selection ? " Показан выделенный фрагмент." : string.Empty)
                   + (!preview.Parsed ? " Скрипт пока не разбирается — значения не подставлены."
                       : preview.Missing.Count > 0 ? $" Нет подходящего значения: {string.Join(", ", preview.Missing)}."
                       : string.Empty);
        return (preview.Sql, note, preview.Parsed && preview.Missing.Count == 0 ? "FgMutedBrush" : "WarnBrush");
    }

    private void SetPreview(string sql, string note, string brushKey)
    {
        // Тот же текст не переписываем — иначе прокрутка прыгает в начало.
        if (PreviewEditor.Text != sql)
            PreviewEditor.Text = sql;
        PreviewNote.Text = note;
        PreviewNote.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void CopyPreview_Click(object sender, RoutedEventArgs e) =>
        PreviewNote.Text = TryCopy(PreviewEditor.Text) ?? "Скопировано в буфер обмена.";

    private void CopyPreviewClean_Click(object sender, RoutedEventArgs e) =>
        PreviewNote.Text = TryCopy(ConditionalFragments.StripMarkers(PreviewEditor.Text))
                           ?? "Скопировано без пометок «--?».";

    /// <summary>Из меню редактора: тот же итоговый скрипт без пометок, даже если справа он не открыт.</summary>
    private void CopyWithoutMarkers()
    {
        if (_active is not { IsChain: false } doc)
            return;

        // Строки параметров должны соответствовать тексту, даже если проверка по таймеру ещё не прошла.
        CheckScript();
        var (sql, note, brushKey) = BuildPreview(doc);
        var problem = sql is null ? note : TryCopy(ConditionalFragments.StripMarkers(sql));
        // Скопированное с неподставленными параметрами выглядит готовым — об этом говорим явно.
        if (problem is null && brushKey == "WarnBrush")
            problem = "Скопировано, но не всё подставлено." + Environment.NewLine + note;
        if (problem is not null)
        {
            MessageBox.Show(Window.GetWindow(this)!, problem, "Копировать без --?",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        QueryLog.Action($"«{TitleOf(doc)}»: скрипт скопирован без пометок «--?».");
    }

    /// <returns>null — скопировано, иначе почему нет.</returns>
    private static string? TryCopy(string text)
    {
        // Пустую строку буфер обмена не принимает.
        if (text.Length == 0)
            return "Копировать нечего.";
        try
        {
            Clipboard.SetText(text);
            return null;
        }
        catch (ExternalException)
        {
            return "Буфер обмена занят другой программой, попробуйте ещё раз.";
        }
    }
}

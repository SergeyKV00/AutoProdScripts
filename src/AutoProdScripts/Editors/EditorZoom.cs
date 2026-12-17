using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using AutoProdScripts.Views.Queries;
using ICSharpCode.AvalonEdit;

namespace AutoProdScripts.Editors;

/// <summary>
/// Размер шрифта SQL-редакторов: Ctrl + колесо мыши. Он один на все вкладки, поэтому хранится в ресурсе
/// приложения — редакторы берут его через DynamicResource и ни на что не подписываются.
/// </summary>
public static class EditorZoom
{
    public const string ResourceKey = "SqlEditorFontSize";
    /// <summary>Масштаб текстом («110 %») — для строки под редактором.</summary>
    public const string TextResourceKey = "SqlEditorZoomText";
    // Размер шрифта при 100 %.
    private const double Normal = 13;
    private const int Step = 10;
    private const int Min = 60;
    private const int Max = 300;

    private static int _percent = 100;

    private static DispatcherTimer? _save;
    // Тачпад присылает колесо мелкими долями: копим до целого щелчка.
    private static int _wheel;

    /// <summary>Размер из настроек; вызывается при запуске, после их загрузки.</summary>
    public static void Load()
    {
        var size = App.Settings.Current.SqlEditorFontSize;
        Apply(size > 0 ? (int)Math.Round(Math.Clamp(size / Normal * 100, Min, Max) / Step) * Step : 100);
    }

    /// <summary>Вернуть 100 %.</summary>
    public static void Reset(TextEditor editor) => Change(editor, 100);

    private static void Apply(int percent)
    {
        _percent = percent;
        Application.Current.Resources[ResourceKey] = Normal * percent / 100;
        Application.Current.Resources[TextResourceKey] = $"{percent} %";
    }

    public static void Attach(TextEditor editor)
    {
        editor.SetResourceReference(System.Windows.Controls.Control.FontSizeProperty, ResourceKey);
        editor.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control)
                return;
            e.Handled = true;

            if (Math.Sign(_wheel) != Math.Sign(e.Delta))
                _wheel = 0;
            _wheel += e.Delta;
            var steps = _wheel / Mouse.MouseWheelDeltaForOneLine;
            _wheel %= Mouse.MouseWheelDeltaForOneLine;
            if (steps != 0)
                Change(editor, _percent + steps * Step);
        };
    }

    private static void Change(TextEditor editor, int percent)
    {
        percent = Math.Clamp(percent, Min, Max);
        if (percent == _percent)
            return;

        // Верхняя строка остаётся на месте: иначе текст уезжает из-под мыши.
        var view = editor.TextArea.TextView;
        var top = view.Document is null ? null : view.GetDocumentLineByVisualTop(view.ScrollOffset.Y + view.DefaultLineHeight / 2);
        Apply(percent);
        if (top is not null)
        {
            editor.UpdateLayout();
            editor.ScrollToVerticalOffset(view.GetVisualTopByDocumentLine(top.LineNumber));
            // Прокрутка откладывается до разметки, а следующий щелчок колеса может прийти раньше неё.
            editor.UpdateLayout();
        }

        App.Settings.Current.SqlEditorFontSize = Normal * percent / 100;
        SaveLater();
    }

    // Колесо крутят сериями: файл настроек пишется один раз, в конце.
    private static void SaveLater()
    {
        if (_save is null)
        {
            _save = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _save.Tick += (_, _) => SaveNow();
        }

        _save.Stop();
        _save.Start();
    }

    /// <summary>Записать ещё не сохранённый размер; вызывается и при выходе из приложения.</summary>
    public static void SaveNow()
    {
        if (_save is not { IsEnabled: true })
            return;
        _save.Stop();
        try
        {
            App.Settings.Save(App.Settings.Current);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            QueryLog.Warn("Не удалось запомнить размер шрифта редактора.");
        }
    }
}

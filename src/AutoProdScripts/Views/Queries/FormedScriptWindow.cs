using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Themes;
using ICSharpCode.AvalonEdit.Highlighting;

namespace AutoProdScripts.Views.Queries;

/// <summary>Готовый скрипт шага «Формирование SQL»: посмотреть, скопировать, открыть в редакторе. Выполнить отсюда нельзя.</summary>
internal sealed class FormedScriptWindow : TextPreviewWindow
{
    public FormedScriptWindow(FormedScript script, Action open)
        : base("Готовый скрипт", script.Sql,
            "Скрипт сформирован из данных цепочки и не выполнялся. Чтобы изменить или выполнить его, откройте в редакторе.",
            SqlHighlightingLoader.GetDefinition() ?? HighlightingManager.Instance.GetDefinition("TSQL"))
    {
        var edit = new Button { Content = "Открыть в редакторе", Width = 170, Margin = new Thickness(0, 0, 8, 0) };
        edit.Click += (_, _) =>
        {
            Close();
            open();
        };
        Buttons.Children.Insert(0, edit);
    }
}

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoProdScripts.Themes;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;

namespace AutoProdScripts.Views.Queries;

/// <summary>Итоговый скрипт после отключения условных частей: только посмотреть и скопировать.</summary>
internal sealed class SqlPreviewWindow : Window
{
    public SqlPreviewWindow(string sql, string note)
    {
        Title = "Итоговый скрипт";
        Width = 820;
        Height = 560;
        MinWidth = 460;
        MinHeight = 300;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "FgBrush");

        var hint = new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };

        Editor = new TextEditor
        {
            Text = sql,
            IsReadOnly = true,
            ShowLineNumbers = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            SyntaxHighlighting = SqlHighlightingLoader.GetDefinition()
                                 ?? HighlightingManager.Instance.GetDefinition("TSQL")
        };
        Editor.SetResourceReference(BackgroundProperty, "GlassBgBrush");
        Editor.SetResourceReference(ForegroundProperty, "FgBrush");
        Editor.SetResourceReference(TextEditor.LineNumbersForegroundProperty, "LineNumbersBrush");

        var copy = new Button { Content = "Копировать", Width = 120 };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(Editor.Text);
                hint.Text = "Скопировано в буфер обмена.";
            }
            catch (ExternalException)
            {
                hint.Text = "Буфер обмена занят другой программой, попробуйте ещё раз.";
            }
        };
        var close = new Button { Content = "Закрыть", IsCancel = true, Width = 100, Margin = new Thickness(8, 0, 0, 0) };
        close.SetResourceReference(StyleProperty, "SecondaryButton");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        buttons.Children.Add(copy);
        buttons.Children.Add(close);

        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(hint);
        panel.Children.Add(buttons);
        panel.Children.Add(Editor);
        Content = panel;
    }

    internal TextEditor Editor { get; }

    /// <summary>Пояснение над текстом: что именно убрано.</summary>
    public static string Describe(IReadOnlyList<string> disabled, bool conditional) =>
        disabled.Count > 0 ? $"Выключены: {string.Join(", ", disabled)}. Строки с ними убраны."
        : conditional ? "Все условные части включены."
        : "Условных частей в скрипте нет.";
}

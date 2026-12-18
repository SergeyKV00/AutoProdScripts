using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AutoProdScripts.Editors;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Highlighting;

namespace AutoProdScripts.Views.Queries;

/// <summary>Окно с текстом: только посмотреть, найти и скопировать.</summary>
internal class TextPreviewWindow : Window
{
    public TextPreviewWindow(string title, string text, string note, IHighlightingDefinition? highlighting)
    {
        Title = title;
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
            Text = text,
            IsReadOnly = true,
            ShowLineNumbers = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            SyntaxHighlighting = highlighting
        };
        Editor.TextArea.TextView.ElementGenerators.Add(new LongLineCutter());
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
        Buttons = buttons;

        // Поиск (Ctrl+F) лежит поверх редактора, в той же ячейке.
        var search = new FindReplacePanel();
        search.Attach(Editor);
        var body = new Grid();
        body.Children.Add(Editor);
        body.Children.Add(search);

        var panel = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(hint);
        panel.Children.Add(buttons);
        panel.Children.Add(body);
        Content = panel;
    }

    internal TextEditor Editor { get; }

    protected StackPanel Buttons { get; }
}

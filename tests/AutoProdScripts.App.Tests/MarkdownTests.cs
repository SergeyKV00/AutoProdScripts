using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using AutoProdScripts.Views.Assistant;
using ICSharpCode.AvalonEdit;

namespace AutoProdScripts.AppTests;

public sealed class MarkdownTests
{
    private static MarkdownView Show(string text, SqlActions? actions = null)
    {
        var view = new MarkdownView(actions);
        view.Show(text);
        return view;
    }

    private static string TextOf(MarkdownView view) => string.Concat(view.Children.OfType<RichTextBox>().Select(Ui.Text));

    private static List<Hyperlink> Links(DependencyObject root) => LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
        .SelectMany(c => (c is Hyperlink link ? [link] : Array.Empty<Hyperlink>()).Concat(Links(c))).ToList();

    private static List<Hyperlink> Links(MarkdownView view) => view.Children.OfType<RichTextBox>().SelectMany(b => Links(b.Document)).ToList();

    [Fact]
    public Task HtmlAndImagesAreOnlyText() => Ui.Run(() =>
    {
        var view = Show("<script>alert(1)</script>\n\nтекст <img src=\"https://example.com/a.png\"> ![схема](https://example.com/b.png)\n\n<div>блок</div>");

        var text = TextOf(view);
        Assert.Contains("<script>alert(1)</script>", text);
        Assert.Contains("<img src=", text);
        Assert.Contains("[картинка не загружена: схема]", text);
        Assert.DoesNotContain("b.png", text);
        Assert.Empty(view.Children.OfType<Image>());
        Assert.All(view.Children.OfType<RichTextBox>(), b => Assert.Empty(LogicalTreeHelper.GetChildren(b.Document).OfType<BlockUIContainer>()));
        Assert.Empty(Links(view));
    });

    [Fact]
    public Task OnlyHttpsLinksOpenAndOnlyAfterQuestion() => Ui.Run(() =>
    {
        var view = Show("[a](http://example.com) [b](javascript:alert(1)) [c](file:///c:/windows/win.ini) [d](search-ms:x) [хорошая](https://example.com/x?q=1) <https://пример.рф/>");
        var links = Links(view);
        Assert.Equal(2, links.Count);

        var (ask, open) = (MarkdownView.ConfirmLink, MarkdownView.OpenLink);
        try
        {
            var asked = new List<string>();
            var opened = new List<string>();
            MarkdownView.OpenLink = opened.Add;
            MarkdownView.ConfirmLink = address => { asked.Add(address); return false; };
            links.ForEach(l => l.DoClick());
            Assert.Empty(opened);
            // Имя сайта показывается без похожих букв.
            Assert.Equal(["https://example.com/x?q=1", "https://xn--e1afmkfd.xn--p1ai/"], asked);

            MarkdownView.ConfirmLink = _ => true;
            links[0].DoClick();
            Assert.Equal(["https://example.com/x?q=1"], opened);
        }
        finally
        {
            (MarkdownView.ConfirmLink, MarkdownView.OpenLink) = (ask, open);
        }
    });

    [Fact]
    public Task SqlBlockHasActionsButNoRun() => Ui.Run(async () =>
    {
        var done = new List<string>();
        var canInsert = false;
        var view = Show("Вот:\n\n```sql\nSELECT 1\nFROM T\n```\n\n```json\n{}\n```",
            new SqlActions(s => done.Add("open " + s), s => done.Add("insert " + s), s => done.Add("refine " + s), () => canInsert));
        var window = await Ui.Show(view, 500, 400);
        try
        {
            var buttons = Ui.All<Button>(view).Where(b => b.Content is string).ToDictionary(b => (view.Children.IndexOf((UIElement)Parent(b, view)), (string)b.Content));
            Assert.Equal(["Открыть в новой вкладке", "Вставить в редактор", "Доработать", "Копировать", "Копировать"], buttons.Keys.Select(k => k.Item2));
            Assert.False(buttons[(1, "Вставить в редактор")].IsEnabled);

            foreach (var name in new[] { "Открыть в новой вкладке", "Вставить в редактор", "Доработать" })
                buttons[(1, name)].Command.Execute(null);
            Assert.Equal(["open SELECT 1\nFROM T", "refine SELECT 1\nFROM T"], done);

            canInsert = true;
            buttons[(1, "Вставить в редактор")].Command.Execute(null);
            Assert.Equal("insert SELECT 1\nFROM T", done[^1]);
            Assert.All(Ui.All<TextEditor>(view), e => Assert.True(e.IsReadOnly));
        }
        finally
        {
            window.Close();
        }
    });

    private static DependencyObject Parent(DependencyObject at, DependencyObject root)
    {
        while (System.Windows.Media.VisualTreeHelper.GetParent(at) is { } parent && parent != root)
            at = parent;
        return at;
    }

    [Fact]
    public Task AnswerInPartsEndsAsWhole() => Ui.Run(() =>
    {
        const string text = "# Заголовок\n\nАбзац **важно** и `код`\n\n1. раз\n2. два\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n```sql\nSELECT 1\n\nFROM T\n```\n\nконец";
        var view = new MarkdownView(null);
        foreach (var part in text.Chunk(5))
            view.Append(new string(part));

        // Блок кода не разрезан по пустой строке внутри него.
        Assert.Equal("SELECT 1\n\nFROM T", Assert.Single(Editors(view)).Text);
        var streamed = TextOf(view);
        view.Show(text);
        Assert.Equal("SELECT 1\n\nFROM T", Assert.Single(Editors(view)).Text);
        Assert.StartsWith(streamed.Trim()[..20], TextOf(view).Trim());
        Assert.Contains("конец", TextOf(view));
    });

    private static IEnumerable<TextEditor> Editors(MarkdownView view) =>
        view.Children.OfType<Border>().Select(b => ((DockPanel)b.Child).Children.OfType<TextEditor>().Single());

    [Theory]
    [InlineData("```sql\nSELECT")]
    [InlineData("- - - - - -\n> > > x\n\n[]()\n![]()")]
    [InlineData("|a|\n|-|\n\n***\n\n&amp; &lt; \\* [x][y]\n\n[y]: https://example.com")]
    [InlineData("")]
    public Task StrangeMarkdownIsShown(string text) => Ui.Run(async () =>
    {
        var window = await Ui.Show(Show(text), 300, 200);
        window.Close();
    });
}

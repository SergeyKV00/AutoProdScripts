using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Completion;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Вкладка настроек «Автодополнение»: алиасы таблиц и сокращения.
/// Работает с копией: сохраняет окно настроек.
/// </summary>
public sealed class CompletionAliasesEditor : UserControl
{
    private readonly StackPanel _tables = new();
    private readonly StackPanel _snippets = new();
    private readonly List<(TextBox Table, TextBox Alias)> _tableRows = new();
    private readonly List<(TextBox Shortcut, TextBox Description, TextBox Text)> _snippetRows = new();
    private readonly CheckBox _autoAlias = new()
    {
        Content = "Добавлять сокращённый алиас таблицам без своего",
        Margin = new Thickness(0, 0, 0, 8)
    };

    public CompletionAliasesEditor()
    {
        var root = new StackPanel();
        root.Children.Add(Header("Алиасы таблиц"));
        root.Children.Add(Hint("Дописываются после имени таблицы, выбранной из подсказок после FROM, JOIN и APPLY: «hcPersonal hp». "
                               + "Таблицу можно указать со схемой (dbo.hcPersonal). Занятый в запросе алиас получает номер."));
        _autoAlias.SetResourceReference(ForegroundProperty, "FgBrush");
        root.Children.Add(_autoAlias);
        root.Children.Add(Hint("Алиас составляется из первых букв слов имени: StructuralUnitSettingValues → susv. "
                               + "Свои алиасы из списка ниже важнее и действуют, даже если флажок снят."));
        root.Children.Add(_tables);
        root.Children.Add(AddButton("Добавить алиас", () => AddTable(new TableAlias()).Focus()));

        root.Children.Add(Header("Сокращения"));
        root.Children.Add(Hint($"Наберите сокращение и нажмите Enter или Tab — вставится текст. «{SnippetExpander.CursorMark}» отмечает, "
                               + "где окажется курсор. Например: ssf → SELECT TOP 100 * FROM "));
        root.Children.Add(_snippets);
        root.Children.Add(AddButton("Добавить сокращение", () => AddSnippet(new SqlSnippet()).Focus()));

        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
    }

    public void Load(CompletionAliases aliases)
    {
        _tables.Children.Clear();
        _snippets.Children.Clear();
        _tableRows.Clear();
        _snippetRows.Clear();
        _autoAlias.IsChecked = aliases.AutoAlias;
        foreach (var alias in aliases.Tables)
            AddTable(alias);
        foreach (var snippet in aliases.Snippets)
            AddSnippet(snippet);
    }

    /// <summary>Набранное в полях; совсем пустые строки пропускаются. Проверяет вызывающий.</summary>
    public CompletionAliases Collect() => new()
    {
        AutoAlias = _autoAlias.IsChecked == true,
        Tables = _tableRows
            .Select(r => new TableAlias { Table = r.Table.Text.Trim(), Alias = r.Alias.Text.Trim() })
            .Where(t => t.Table.Length > 0 || t.Alias.Length > 0)
            .ToList(),
        Snippets = _snippetRows
            .Select(r => new SqlSnippet { Shortcut = r.Shortcut.Text.Trim(), Description = r.Description.Text.Trim(), Text = r.Text.Text })
            .Where(s => s.Shortcut.Length > 0 || s.Text.Length > 0)
            .ToList()
    };

    private TextBox AddTable(TableAlias alias)
    {
        var table = new TextBox { Text = alias.Table, ToolTip = "Таблица: hcPersonal или dbo.hcPersonal" };
        var name = new TextBox { Text = alias.Alias, ToolTip = "Алиас: hp", Width = 140, Margin = new Thickness(8, 0, 0, 0) };
        Placeholder.Apply(table, "Таблица, например dbo.hcPersonal");
        Placeholder.Apply(name, "Алиас: hp");
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var entry = (table, name);
        var remove = RemoveButton(() =>
        {
            _tables.Children.Remove(row);
            _tableRows.Remove(entry);
        });
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(name, Dock.Right);
        row.Children.Add(remove);
        row.Children.Add(name);
        row.Children.Add(table);
        _tables.Children.Add(row);
        _tableRows.Add(entry);
        return table;
    }

    private TextBox AddSnippet(SqlSnippet snippet)
    {
        var shortcut = new TextBox { Text = snippet.Shortcut, Width = 140, ToolTip = "Сокращение: ssf" };
        var description = new TextBox { Text = snippet.Description, ToolTip = "Описание (необязательно)", Margin = new Thickness(8, 0, 0, 0) };
        var text = new TextBox
        {
            Text = snippet.Text,
            AcceptsReturn = true,
            AcceptsTab = true,
            MinHeight = 54,
            MaxHeight = 160,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 0, 0),
            ToolTip = "Вставляемый текст"
        };
        Placeholder.Apply(shortcut, "Сокращение: ssf");
        Placeholder.Apply(description, "Описание (необязательно)");
        Placeholder.Apply(text, "SELECT TOP 100 * FROM $cursor$");
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var entry = (shortcut, description, text);
        var remove = RemoveButton(() =>
        {
            _snippets.Children.Remove(panel);
            _snippetRows.Remove(entry);
        });
        var head = new DockPanel();
        DockPanel.SetDock(shortcut, Dock.Left);
        DockPanel.SetDock(remove, Dock.Right);
        head.Children.Add(shortcut);
        head.Children.Add(remove);
        head.Children.Add(description);
        panel.Children.Add(head);
        panel.Children.Add(text);
        _snippets.Children.Add(panel);
        _snippetRows.Add(entry);
        return shortcut;
    }

    private static TextBlock Header(string text)
    {
        var block = new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        return block;
    }

    private static TextBlock Hint(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        block.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        return block;
    }

    private static Button AddButton(string title, Action action)
    {
        var button = new Button { Content = title, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 12) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += (_, _) => action();
        return button;
    }

    private static Button RemoveButton(Action action)
    {
        var button = new Button { Content = "Удалить", Margin = new Thickness(8, 0, 0, 0) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += (_, _) => action();
        return button;
    }
}

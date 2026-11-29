using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Library;

namespace AutoProdScripts.Views.Queries;

/// <summary>Названия типов связи на экране.</summary>
internal static class LinkTypes
{
    public static readonly IReadOnlyList<(ScriptLinkType Type, string Title)> All =
    [
        (ScriptLinkType.Preparation, "Подготовка"),
        (ScriptLinkType.NextStep, "Следующий шаг"),
        (ScriptLinkType.Fix, "Исправление"),
        (ScriptLinkType.Rollback, "Откат"),
        (ScriptLinkType.Related, "Связанный")
    ];

    public static string Title(ScriptLinkType type) => All.First(t => t.Type == type).Title;
}

/// <summary>Скрипт, который можно выбрать для связи.</summary>
internal sealed record LinkCandidate(LibraryEntry Entry, string Connection)
{
    public Guid Id => Entry.Item.Id;
}

/// <summary>
/// Выбор скриптов из библиотеки поиском и параметры связи. Без списка кандидатов — изменение
/// одной уже имеющейся связи.
/// </summary>
internal sealed class LinkScriptsDialog : Window
{
    private readonly IReadOnlyList<LinkCandidate> _candidates;
    private readonly HashSet<Guid> _checked = new();
    private readonly TextBox _search = new();
    private readonly StackPanel _list = new();
    private readonly ComboBox _type = new();
    private readonly TextBox _comment = new()
    {
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        Height = 64,
        MaxLength = ScriptLink.MaxCommentLength,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly Button _accept = new() { MinWidth = 120, IsDefault = true };

    /// <summary>Добавление связей.</summary>
    public LinkScriptsDialog(IReadOnlyList<LinkCandidate> candidates) : this("Добавить связанные скрипты", candidates, null)
    {
    }

    /// <summary>Изменение связи со скриптом <paramref name="name"/>.</summary>
    public LinkScriptsDialog(string name, ScriptLink link) : this("Связь со скриптом", [], link)
    {
        ((DockPanel)Content).Children.Insert(0, Docked(new TextBlock
        {
            Text = name,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        }, Dock.Top));
    }

    private LinkScriptsDialog(string title, IReadOnlyList<LinkCandidate> candidates, ScriptLink? edited)
    {
        _candidates = candidates;
        var adding = edited is null;
        Title = title;
        Width = 520;
        if (adding)
        {
            Height = 600;
            MinHeight = 420;
            MinWidth = 420;
        }
        else
        {
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
        }

        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "BgBrush");
        SetResourceReference(ForegroundProperty, "FgBrush");

        foreach (var (type, text) in LinkTypes.All)
            _type.Items.Add(new ComboBoxItem { Content = text, Tag = type });
        _type.SelectedIndex = LinkTypes.All.ToList().FindIndex(t => t.Type == (edited?.Type ?? ScriptLinkType.Related));
        _comment.Text = edited?.Comment ?? string.Empty;

        var fields = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        fields.Children.Add(new Label { Content = "Тип связи" });
        fields.Children.Add(_type);
        fields.Children.Add(new Label { Content = "Комментарий (необязательно)" });
        fields.Children.Add(_comment);

        _accept.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Отмена", IsCancel = true, Width = 100, Margin = new Thickness(8, 0, 0, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        buttons.Children.Add(_accept);
        buttons.Children.Add(cancel);

        var panel = new DockPanel { Margin = new Thickness(16) };
        panel.Children.Add(Docked(buttons, Dock.Bottom));
        panel.Children.Add(Docked(fields, Dock.Bottom));
        if (adding)
        {
            var hint = new TextBlock { Text = "Поиск по названию, описанию, тегам и тексту SQL" };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
            panel.Children.Add(Docked(hint, Dock.Top));
            _search.Margin = new Thickness(0, 4, 0, 8);
            _search.TextChanged += (_, _) => ShowCandidates();
            panel.Children.Add(Docked(_search, Dock.Top));
            var scroll = new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var frame = new Border { BorderThickness = new Thickness(1), Padding = new Thickness(8, 4, 8, 4), Child = scroll };
            frame.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            panel.Children.Add(frame);
            ShowCandidates();
            Loaded += (_, _) => _search.Focus();
        }

        Content = panel;
        UpdateAccept(adding);
    }

    public ScriptLinkType Type => (ScriptLinkType)((ComboBoxItem)_type.SelectedItem).Tag;

    public string Comment => _comment.Text.Trim();

    /// <summary>Отмеченные скрипты — в том числе те, что сейчас скрыты поиском.</summary>
    public IReadOnlyList<Guid> Selected => _candidates.Select(c => c.Id).Where(_checked.Contains).ToList();

    private static T Docked<T>(T element, Dock dock) where T : UIElement
    {
        DockPanel.SetDock(element, dock);
        return element;
    }

    private void UpdateAccept(bool adding)
    {
        _accept.Content = !adding ? "Сохранить" : _checked.Count > 0 ? $"Добавить ({_checked.Count})" : "Добавить";
        _accept.IsEnabled = !adding || _checked.Count > 0;
    }

    private void ShowCandidates()
    {
        _list.Children.Clear();
        var found = LibrarySearch.Find(_candidates.Select(c => c.Entry), _search.Text);
        foreach (var entry in found)
        {
            var candidate = _candidates.First(c => c.Id == entry.Item.Id);
            var text = new StackPanel();
            // TextBlock, а не строка: «_» в названии не должен стать клавишей доступа.
            text.Children.Add(new TextBlock { Text = entry.Item.Name, TextWrapping = TextWrapping.Wrap });
            var details = new TextBlock
            {
                Text = entry.Item.Group.Length > 0 ? $"{candidate.Connection} · {entry.Item.Group}" : candidate.Connection,
                TextWrapping = TextWrapping.Wrap
            };
            details.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
            text.Children.Add(details);

            var box = new CheckBox { Content = text, IsChecked = _checked.Contains(candidate.Id), Margin = new Thickness(0, 4, 0, 4) };
            box.Click += (_, _) =>
            {
                if (box.IsChecked == true)
                    _checked.Add(candidate.Id);
                else
                    _checked.Remove(candidate.Id);
                UpdateAccept(adding: true);
            };
            _list.Children.Add(box);
        }

        if (found.Count == 0)
        {
            _list.Children.Add(new TextBlock
            {
                Text = _candidates.Count == 0 ? "В библиотеке нет других скриптов для связи." : "Ничего не найдено.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 4)
            });
        }
    }
}

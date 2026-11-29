using System.IO;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Library;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Вкладка «Связанные скрипты» — общая для скрипта и цепочки. Связи принадлежат записи библиотеки
/// и сохраняются сразу; несохранённые правки вкладки они не затрагивают и ничего не запускают.
/// </summary>
public sealed class LinksPanel : DockPanel
{
    private const string Caption = "Связанные скрипты";

    private readonly Button _add = new()
    {
        Content = "＋ Добавить",
        Margin = new Thickness(8),
        HorizontalAlignment = HorizontalAlignment.Left,
        ToolTip = "Связать с другими скриптами библиотеки"
    };
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _cards = new();
    private Guid? _ownerId;

    public LinksPanel()
    {
        SetResourceReference(BackgroundProperty, "PanelBrush");
        _add.Click += (_, _) => Add();
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
        SetDock(_add, Dock.Top);
        var body = new StackPanel { Margin = new Thickness(8, 0, 8, 8) };
        body.Children.Add(_hint);
        body.Children.Add(_cards);
        Children.Add(_add);
        Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
    }

    /// <summary>Открыть связанный скрипт.</summary>
    public event Action<Guid>? OpenRequested;

    /// <summary>Заголовок вкладки: с числом связей, если они есть.</summary>
    public event Action<string>? TitleChanged;

    /// <summary>Чьи связи показывать; null — ещё не сохранено в библиотеку.</summary>
    public void Show(Guid? ownerId)
    {
        _ownerId = ownerId;
        Refresh();
    }

    /// <summary>Перечитать из библиотеки.</summary>
    public void Refresh()
    {
        var links = _ownerId is { } id ? App.Library.LinksOf(id) : null;
        _cards.Children.Clear();
        _add.IsEnabled = links is not null;
        TitleChanged?.Invoke(links is { Count: > 0 } ? $"{Caption} ({links.Count})" : Caption);
        _hint.Text = links is null ? "Сохраните в библиотеку, чтобы связать с другими скриптами."
            : links.Count == 0 ? "Связанных скриптов нет. Добавьте те, что пригодятся при решении той же задачи."
            : string.Empty;
        _hint.Visibility = _hint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (links is null)
            return;

        var connections = App.Connections.GetAll();
        var ordered = links
            .Select(link => (Link: link, Target: App.Library.Find(link.ScriptId)))
            .OrderBy(x => x.Link.Type)
            .ThenBy(x => x.Target?.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var (link, target) in ordered)
            _cards.Children.Add(Card(_ownerId!.Value, link, target, connections));
    }

    private static string ConnectionText(LibraryScript script, IReadOnlyList<DbConnectionProfile> connections)
    {
        if (script.RegionDatabase.Length > 0)
            return $"По регионам: {script.RegionDatabase}";
        if (ScriptConnection.Resolve(script, connections) is { } profile)
            return profile.Name;
        return script.ConnectionName.Length > 0 ? $"{script.ConnectionName} (нет на этом ПК)" : "Без подключения";
    }

    private FrameworkElement Card(
        Guid ownerId, ScriptLink link, LibraryScript? target, IReadOnlyList<DbConnectionProfile> connections)
    {
        var panel = new StackPanel();
        panel.Children.Add(Line(target?.Name ?? "Скрипт не найден в библиотеке", "FgBrush", bold: true));
        if (target is not null)
            panel.Children.Add(Line(ConnectionText(target, connections), "FgMutedBrush"));
        panel.Children.Add(Line(LinkTypes.Title(link.Type), "FgInfoBrush"));
        if (link.Comment.Length > 0)
            panel.Children.Add(Line(link.Comment, "FgBrush"));

        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var name = target?.Name ?? "ненайденный скрипт";
        if (target is not null)
        {
            buttons.Children.Add(CardButton("Открыть", () => OpenRequested?.Invoke(target.Id)));
            buttons.Children.Add(CardButton("Изменить", () => Edit(ownerId, link, name)));
        }

        buttons.Children.Add(CardButton("Удалить связь", () => Remove(ownerId, link.ScriptId, name)));
        panel.Children.Add(buttons);

        var card = new Border
        {
            Child = panel,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            ToolTip = target?.Description is { Length: > 0 } description ? description : null
        };
        card.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return card;
    }

    private static TextBlock Line(string text, string brushKey, bool bold = false)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 2),
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return block;
    }

    private static Button CardButton(string text, Action click)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 2, 4, 0), Padding = new Thickness(8, 2, 8, 2) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += (_, _) => click();
        return button;
    }

    private void Add()
    {
        if (_ownerId is not { } id || App.Library.LinksOf(id) is not { } links)
            return;

        var connections = App.Connections.GetAll();
        var linked = links.Select(l => l.ScriptId).Append(id).ToHashSet();
        var candidates = App.Library.GetAll()
            .Where(s => !linked.Contains(s.Id))
            .Select(s =>
            {
                var connection = ConnectionText(s, connections);
                return new LinkCandidate(new LibraryEntry(s, [connection], [], s.Sql,
                    string.Join('\n', s.Parameters.Select(p => p.Label))), connection);
            })
            .ToList();

        var dialog = new LinkScriptsDialog(candidates) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true)
            return;

        var owner = App.Library.Find(id)?.Name ?? App.Library.FindChain(id)?.Name;
        Change(() =>
        {
            foreach (var target in dialog.Selected)
                App.Library.SetLink(id, new ScriptLink { ScriptId = target, Type = dialog.Type, Comment = dialog.Comment });
            QueryLog.Action($"«{owner}»: добавлено связей — {dialog.Selected.Count}.");
        });
    }

    private void Edit(Guid ownerId, ScriptLink link, string name)
    {
        var dialog = new LinkScriptsDialog(name, link) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true)
            return;

        Change(() =>
        {
            App.Library.SetLink(ownerId,
                new ScriptLink { ScriptId = link.ScriptId, Type = dialog.Type, Comment = dialog.Comment });
            QueryLog.Action($"Изменена связь с «{name}».");
        });
    }

    private void Remove(Guid ownerId, Guid linkedId, string name)
    {
        var answer = MessageBox.Show(Window.GetWindow(this)!,
            $"Удалить связь с «{name}»? Сам скрипт останется в библиотеке.", Caption,
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
            return;

        Change(() =>
        {
            App.Library.RemoveLink(ownerId, linkedId);
            QueryLog.Action($"Удалена связь с «{name}».");
        });
    }

    private void Change(Action change)
    {
        try
        {
            change();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Window.GetWindow(this)!, "Не удалось сохранить связь: " + ex.Message, Caption,
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Библиотека сама сообщает об изменениях, но после ошибки список тоже должен быть верным.
        Refresh();
    }
}

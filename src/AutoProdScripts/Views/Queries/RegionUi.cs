using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Regions;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Выбор регионов для запуска: кнопка и выпадающий список, по коду, с поиском по коду и названию.
/// Для запуска по регионам — галочки, для цепочки (<see cref="Single"/>) — один регион.
/// </summary>
public sealed class RegionPicker : UserControl
{
    private readonly ToggleButton _button = new() { Width = 190 };
    private readonly Popup _popup = new() { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Bottom };
    private readonly StackPanel _list = new();
    private readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBlock _caption = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBox _search = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly StackPanel _tools = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
    private readonly TextBlock _nothing = new() { Text = "Ничего не найдено", Visibility = Visibility.Collapsed };
    private IReadOnlyList<Region> _regions = [];
    private bool _single;

    public RegionPicker()
    {
        _caption.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        _button.Content = _caption;
        _button.SetResourceReference(StyleProperty, "BranchPickerButton");
        _button.Checked += (_, _) => _popup.IsOpen = true;
        _button.Unchecked += (_, _) => _popup.IsOpen = false;
        _popup.Closed += (_, _) =>
        {
            _button.IsChecked = false;
            _search.Clear();
        };
        // Сразу можно набирать, не щёлкая в поле.
        _popup.Opened += (_, _) => Dispatcher.BeginInvoke(() => _search.Focus(), DispatcherPriority.Input);
        _popup.PlacementTarget = _button;
        _popup.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _popup.IsOpen = false;
                _button.Focus();
            }
        };

        Placeholder.Apply(_search, "Поиск по коду или названию");
        _search.TextChanged += (_, _) => Filter();
        _nothing.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");

        // «Все» и «Снять все» действуют на найденное.
        _tools.Children.Add(Tool("Все", () => SetAll(true)));
        _tools.Children.Add(Tool("Снять все", () => SetAll(false)));

        var body = new DockPanel();
        foreach (var top in new FrameworkElement[] { _search, _tools, _nothing })
        {
            DockPanel.SetDock(top, Dock.Top);
            body.Children.Add(top);
        }

        body.Children.Add(new ScrollViewer { MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _list });
        var border = new Border { Child = body, Padding = new Thickness(10), BorderThickness = new Thickness(1), MinWidth = 220 };
        border.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        _popup.Child = border;

        var root = new Grid();
        root.Children.Add(_button);
        root.Children.Add(_popup);
        Content = root;
        UpdateCaption();
    }

    public event Action? SelectionChanged;

    /// <summary>Выбирается ровно один регион; задаётся до <see cref="Reload"/>.</summary>
    public bool Single
    {
        get => _single;
        set
        {
            _single = value;
            // Одному региону в кнопке пишется его название.
            _button.Width = value ? 260 : 190;
            _tools.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            UpdateCaption();
        }
    }

    private IEnumerable<ToggleButton> Boxes => _list.Children.OfType<ToggleButton>();

    /// <summary>Отмеченные коды по порядку кодов, в том числе скрытые поиском.</summary>
    public IReadOnlyList<string> Selected => Boxes.Where(c => c.IsChecked == true).Select(c => (string)c.Tag).ToList();

    /// <summary>Отметить ровно эти регионы (у каждой вкладки свой выбор). Событие не вызывается.</summary>
    public void SetSelected(IEnumerable<string> codes)
    {
        _selected.Clear();
        _selected.UnionWith(codes);
        foreach (var box in Boxes)
            box.IsChecked = _selected.Contains((string)box.Tag);
        UpdateCaption();
    }

    public void Reload()
    {
        _list.Children.Clear();
        _regions = RegionList.ByCode(App.Regions.GetAll());
        foreach (var region in _regions)
        {
            ToggleButton box = Single ? new RadioButton() : new CheckBox();
            box.Content = new TextBlock { Text = region.Title };
            box.Tag = region.Code;
            box.IsChecked = _selected.Contains(region.Code);
            box.Margin = new Thickness(0, 0, 0, 6);
            box.SetResourceReference(Control.ForegroundProperty, "FgBrush");
            box.Click += (_, _) =>
            {
                Changed();
                if (Single)
                    _popup.IsOpen = false;
            };
            _list.Children.Add(box);
        }

        _search.Visibility = _regions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _tools.Visibility = Single || _regions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Filter();

        if (_list.Children.Count == 0)
        {
            var empty = new TextBlock { Text = "Регионы не настроены: «Подключения…» → «Регионы».", TextWrapping = TextWrapping.Wrap, MaxWidth = 240 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");
            _list.Children.Add(empty);
        }

        UpdateCaption();
    }

    private void Filter()
    {
        var found = 0;
        foreach (var box in Boxes)
        {
            var region = _regions.FirstOrDefault(r => r.Code == (string)box.Tag);
            var visible = region is not null && RegionList.Matches(region, _search.Text);
            box.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (visible)
                found++;
        }

        _nothing.Visibility = found == 0 && _regions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetAll(bool value)
    {
        foreach (var box in Boxes.Where(b => b.Visibility == Visibility.Visible))
            box.IsChecked = value;
        Changed();
    }

    private void Changed()
    {
        _selected.Clear();
        _selected.UnionWith(Selected);
        UpdateCaption();
        SelectionChanged?.Invoke();
    }

    private void UpdateCaption()
    {
        var chosen = Selected;
        if (Single)
        {
            var region = _regions.FirstOrDefault(r => chosen.Contains(r.Code));
            _caption.Text = region is null ? "Выберите регион ▾" : region.Title + " ▾";
            return;
        }

        _caption.Text = chosen.Count == 0 ? "Выберите регионы ▾" : $"Регионы: {chosen.Count} из {Boxes.Count()} ▾";
    }

    private static Button Tool(string text, Action click)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 6, 0) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += (_, _) => click();
        return button;
    }
}

internal static class RegionTargets
{
    public const string Title = "По регионам";

    /// <summary>Подключение к базе региона на его кластере.</summary>
    public static (RegionTarget Target, DbConnectionProfile? Profile) Build(string code, string template)
    {
        RegionTarget Failed(string message) => new(code, string.Empty, string.Empty, 30, message);

        var region = App.Regions.GetAll().FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
        if (region is null)
            return (Failed("Нет такого региона в справочнике."), null);
        var cluster = ScriptConnection.Resolve(region.ConnectionId, region.ConnectionName, App.Connections.GetAll());
        if (cluster is null)
            return (Failed($"Нет подключения «{region.ConnectionName}»."), null);
        var password = cluster.AuthMode == DbAuthMode.SqlLogin ? App.Connections.LoadPassword(cluster.Id) : null;
        if (cluster.AuthMode == DbAuthMode.SqlLogin && password is null)
            return (Failed($"Для подключения «{cluster.Name}» не сохранён пароль."), cluster);

        try
        {
            var profile = cluster.Clone();
            profile.Database = RegionDatabase.Resolve(template, region.Code);
            return (new RegionTarget(region.Code, ConnectionStringFactory.Build(profile, password), profile.Server,
                profile.CommandTimeoutSeconds), profile);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException)
        {
            return (Failed(ex.Message), cluster);
        }
    }
}

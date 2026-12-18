using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Core.Chains;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Explorer;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Regions;
using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Views.Queries;

/// <summary>Настройка и запуск одной цепочки.</summary>
public partial class ChainView : UserControl
{
    private readonly Dictionary<string, ParameterRow> _runRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ScriptParameter> _described = new(StringComparer.OrdinalIgnoreCase);
    private LibraryChain _chain = new();
    private string _baseline = string.Empty;
    private CancellationTokenSource? _running;
    private bool _loading;

    public ChainView()
    {
        InitializeComponent();
        // Строки кнопок живут в общих строках раздела: здесь их только создаём.
        Bars.Children.Clear();
        InitializeStepEditor();
        RegionBox.SelectionChanged += () => _regionCode = RegionBox.Selected.FirstOrDefault();
        Links.OpenRequested += id => LinkOpenRequested?.Invoke(id);
        Links.TitleChanged += title => LinksTab.Header = title;
    }

    /// <summary>Открыть связанный с цепочкой скрипт.</summary>
    public event Action<Guid>? LinkOpenRequested;

    /// <summary>Связи есть только у сохранённой цепочки.</summary>
    public void RefreshLinks() => Links.Show(IsSaved ? _chain.Id : null);

    /// <summary>Сохранить и «Новый скрипт» — для строки файла над вкладками.</summary>
    public FrameworkElement FileBar => FileBarPanel;

    /// <summary>Запуск и лимит строк — для строки запуска над вкладками.</summary>
    public FrameworkElement RunBar => RunBarPanel;

    /// <summary>Запрошен переход к редактору скриптов.</summary>
    public event Action? NewScriptRequested;

    public event Action<bool>? BusyChanged;

    /// <summary>Изменилось название или признак несохранённых правок — для вкладки.</summary>
    public event Action? TitleChanged;

    public string DisplayName => NameBox.Text.Trim().Length > 0 ? NameBox.Text.Trim() : "Новая цепочка";

    public Guid ChainId => _chain.Id;

    public bool IsBusy => _running is not null;

    /// <summary>Окно для диалогов: цепочка может выполняться и в неактивной вкладке, вне дерева окна.</summary>
    private Window? OwnerWindow => Window.GetWindow(this) ?? Application.Current.MainWindow;

    private bool IsSaved => App.Library.FindChain(_chain.Id) is not null;

    public bool IsModified => _drafts.Count > 0 || Snapshot() != _baseline;

    public void Open(LibraryChain chain)
    {
        _loading = true;
        _chain = chain.Clone();
        _runRows.Clear();
        _described.Clear();
        // Регион выбирается заново для каждой цепочки.
        _regionCode = null;
        foreach (var parameter in _chain.Parameters)
            _described[parameter.Name] = parameter.Clone();

        NameBox.Text = _chain.Name;
        GroupBox.ItemsSource = App.Library.Groups();
        GroupBox.Text = _chain.Group;
        TagsBox.Text = string.Join(", ", _chain.Tags);
        DescriptionBox.Text = _chain.Description;
        _drafts.Clear();
        _selectedStep = _chain.Steps.FirstOrDefault()?.Id;
        Results.Clear();
        StepStatuses.Children.Clear();
        _loading = false;

        RebuildSteps();
        LoadStepEditor();
        _baseline = Snapshot();
        UpdateTitle();
        RefreshLinks();
        Tabs.SelectedItem = IsSaved ? RunTab : EditTab;
    }

    /// <summary>Перечитать скрипты и подключения, не теряя несохранённых правок.</summary>
    public void Reload()
    {
        RebuildSteps();
        LoadStepEditor();
    }

    private LibraryChain Collect()
    {
        var chain = _chain.Clone();
        chain.Name = NameBox.Text.Trim();
        chain.Group = ScriptLibrary.NormalizeGroup(GroupBox.Text ?? string.Empty);
        chain.Tags = ScriptLibrary.ParseTags(TagsBox.Text);
        chain.Description = DescriptionBox.Text.Trim();
        chain.Parameters = Plan().CommonParameters
            .Select(p => (_described.GetValueOrDefault(p.Name) ?? p).Clone())
            .ToList();
        return chain;
    }

    private string Snapshot()
    {
        var chain = Collect();
        chain.UpdatedUtc = default;
        return JsonSerializer.Serialize(chain);
    }

    private ChainPlan Plan(IReadOnlySet<string>? disabled = null) => ChainPlan.Build(_chain, FindScript, disabled);

    /// <summary>Выключенные при запуске условные общие параметры.</summary>
    private HashSet<string> DisabledParameters() =>
        _runRows.Values.Where(r => r.IsOptional && !r.IsIncluded).Select(r => r.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void UpdateTitle()
    {
        // Название и признак изменений видны во вкладке и в «Открытых редакторах».
        TitleChanged?.Invoke();
    }

    private void Property_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_loading)
            UpdateTitle();
    }

    private void Property_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_loading)
            UpdateTitle();
    }

    // ───── Настройка шагов ─────

    private void RebuildSteps()
    {
        _loading = true;
        StepsHost.Children.Clear();
        _autoFields.Clear();
        var scripts = App.Library.GetAll()
            .OrderBy(s => s.Group, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var connections = App.Connections.GetAll();
        if (_chain.Steps.All(s => s.Id != _selectedStep))
            _selectedStep = _chain.Steps.FirstOrDefault()?.Id;
        for (var i = 0; i < _chain.Steps.Count; i++)
            StepsHost.Children.Add(StepCard(i, scripts, connections));
        _loading = false;
        MarkSelected();
        RefreshParameters();
    }

    private FrameworkElement StepCard(int index, IReadOnlyList<LibraryScript> scripts, IReadOnlyList<DbConnectionProfile> connections)
    {
        var step = _chain.Steps[index];
        var panel = new StackPanel();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.Children.Add(SmallButton("▲", "Выше", index > 0, () => Move(index, -1)));
        buttons.Children.Add(SmallButton("▼", "Ниже", index < _chain.Steps.Count - 1, () => Move(index, 1)));
        buttons.Children.Add(SmallButton("✕", "Убрать шаг", true, () => RemoveStep(index)));
        var head = new DockPanel();
        head.Children.Add(buttons);
        head.Children.Add(Text($"Шаг {index + 1}" + (step.IsTemplate ? " · Формирование SQL" : string.Empty), "FgBrush", bold: true));
        panel.Children.Add(head);
        if (step.IsTemplate)
        {
            AddTemplateFields(panel, index);
            return Card(step, panel);
        }

        panel.Children.Add(Caption("Скрипт"));
        var script = new ComboBox();
        var own = new ComboBoxItem { Content = "✎ Свой скрипт, хранится в цепочке", Tag = "own" };
        script.Items.Add(own);
        if (step.Inline is not null)
            script.SelectedItem = own;
        foreach (var item in scripts)
        {
            var title = item.Group.Length > 0 ? $"{item.Group} / {item.Name}" : item.Name;
            var option = new ComboBoxItem { Content = title, Tag = item.Id };
            script.Items.Add(option);
            if (step.Inline is null && item.Id == step.ScriptId)
                script.SelectedItem = option;
        }

        script.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            if (!_loading)
                ChangeScript(step, (script.SelectedItem as ComboBoxItem)?.Tag);
        };
        panel.Children.Add(script);

        var selected = step.Inline ?? FindScript(step.ScriptId);
        panel.Children.Add(Caption("Подключение"));
        panel.Children.Add(ConnectionChoice(step, selected, connections));
        if (selected is not null && StepProfile(step, selected, connections) is { } stepProfile)
        {
            panel.Children.Add(Caption(stepProfile.IsClusterLevel
                ? "База (на кластере нужна, если в скрипте нет USE)"
                : $"База (пусто — {stepProfile.Database})"));
            panel.Children.Add(DatabaseChoice(step, stepProfile));
        }
        if (step.RegionDatabase.Length > 0)
        {
            panel.Children.Add(Caption("База (KMIS → KMIS_ast)"));
            // «?» — поле очищено: шаг остаётся региональным, а запуск объяснит, что имя неверное.
            panel.Children.Add(Input(step.RegionDatabase == "?" ? string.Empty : step.RegionDatabase,
                value => step.RegionDatabase = value.Trim().Length > 0 ? value.Trim() : "?", RefreshParameters));
        }

        var stop = new CheckBox
        {
            Content = "Остановить, если строк нет",
            IsChecked = step.StopWhenEmpty,
            Margin = new Thickness(0, 10, 0, 0)
        };
        stop.Click += (_, _) =>
        {
            step.StopWhenEmpty = stop.IsChecked == true;
            UpdateTitle();
        };
        panel.Children.Add(stop);

        panel.Children.Add(Caption("Сообщение, если строк нет"));
        panel.Children.Add(Input(step.EmptyMessage, value => step.EmptyMessage = value));
        panel.Children.Add(Caption("Передать результат дальше как #таблицу"));
        panel.Children.Add(Input(step.OutputTable, value => step.OutputTable = value.Trim(), RefreshParameters));

        if (selected is not null && !string.IsNullOrWhiteSpace(selected.Sql))
            AddBindings(panel, index, selected);
        return Card(step, panel);
    }

    private Border Card(ChainStep step, StackPanel panel)
    {
        var card = new Border
        {
            Child = panel,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 10)
        };
        card.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
        card.Tag = step.Id;
        // Щелчок или переход в любое поле шага показывает его SQL справа.
        card.PreviewMouseDown += (_, _) => SelectStep(step.Id);
        card.GotKeyboardFocus += (_, _) => SelectStep(step.Id);
        return card;
    }

    private ComboBox ConnectionChoice(ChainStep step, LibraryScript? script, IReadOnlyList<DbConnectionProfile> connections)
    {
        var box = new ComboBox();
        var own = script is null ? null : ScriptConnection.Resolve(script, connections)?.Name ?? script.ConnectionName;
        // У своего скрипта шага отдельного подключения нет — оно выбирается здесь.
        if (script is { RegionDatabase.Length: > 0 })
            own = $"по регионам {script.RegionDatabase}";
        var none = step.Inline is not null
            ? "Выберите подключение"
            : $"Как в скрипте: {(string.IsNullOrEmpty(own) ? "не задано" : own)}";
        box.Items.Add(new ComboBoxItem { Content = none });
        box.SelectedIndex = 0;
        var byRegion = new ComboBoxItem { Content = "🌍 По региону цепочки", Tag = "regions" };
        box.Items.Add(byRegion);

        if (step.RegionDatabase.Length > 0)
            box.SelectedItem = byRegion;
        var current = ScriptConnection.Resolve(step.ConnectionId, step.ConnectionName, connections);
        foreach (var profile in connections)
        {
            var item = new ComboBoxItem { Content = ConnectionUi.Option(profile), Tag = profile };
            box.Items.Add(item);
            if (profile.Id == current?.Id)
                box.SelectedItem = item;
        }

        if (current is null && step.ConnectionName.Length > 0)
        {
            var missing = new ComboBoxItem { Content = $"{step.ConnectionName} (нет на этом ПК)", Tag = step.ConnectionName };
            box.Items.Add(missing);
            box.SelectedItem = missing;
        }

        box.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            var tag = (box.SelectedItem as ComboBoxItem)?.Tag;
            if (tag is string name && name != "regions")
                return;
            var profile = tag as DbConnectionProfile;
            // База другого подключения здесь не подходит.
            step.Database = string.Empty;
            step.ConnectionId = profile?.Id;
            step.ConnectionName = profile?.Name ?? string.Empty;
            var wasRegional = step.RegionDatabase.Length > 0;
            step.RegionDatabase = tag is "regions" ? "KMIS" : string.Empty;
            // Поля шаблона и базы появляются, исчезают и меняются вместе с выбором.
            Dispatcher.BeginInvoke(RebuildSteps);
        };
        return box;
    }

    /// <summary>Базы подключений для выбора в шаге: загружаются при первом раскрытии списка.</summary>
    private static readonly Dictionary<Guid, IReadOnlyList<string>> DatabaseLists = new();

    private ComboBox DatabaseChoice(ChainStep step, DbConnectionProfile profile)
    {
        var box = new ComboBox
        {
            IsEditable = true,
            Text = step.Database,
            ToolTip = "База, в которой выполняется шаг. Пусто — база подключения."
        };
        if (DatabaseLists.TryGetValue(profile.Id, out var known))
            box.ItemsSource = known;
        box.Text = step.Database;

        void Commit()
        {
            var value = (box.Text ?? string.Empty).Trim();
            if (value == "Загрузка…" || value == step.Database)
                return;
            step.Database = value;
            RefreshParameters();
        }

        box.DropDownOpened += async (_, _) =>
        {
            if (DatabaseLists.ContainsKey(profile.Id))
                return;
            var text = box.Text;
            box.ItemsSource = new[] { "Загрузка…" };
            try
            {
                var connectionString = DbExplorerPanel.ConnectionString(profile.Id, null);
                var databases = await Task.Run(() => DbMetadata.For(profile.Provider).GetDatabasesAsync(connectionString, default));
                DatabaseLists[profile.Id] = databases.Where(d => d.IsAvailable && !d.IsSystem).Select(d => d.Name).ToList();
                box.ItemsSource = DatabaseLists[profile.Id];
            }
            catch (Exception ex)
            {
                box.ItemsSource = null;
                box.ToolTip = "Не удалось получить список баз: " + ex.Message;
            }

            box.Text = text;
        };
        box.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            if (box.SelectedItem is string name && name != "Загрузка…")
            {
                box.Text = name;
                Commit();
            }
        };
        box.LostKeyboardFocus += (_, _) =>
        {
            if (!box.IsKeyboardFocusWithin)
                Commit();
        };
        return box;
    }

    private void AddBindings(StackPanel panel, int index, LibraryScript script)
    {
        var step = _chain.Steps[index];
        var parameters = ReadOnlyValidator.Analyze(script.Sql).Parameters;
        if (parameters.Count == 0)
        {
            panel.Children.Add(Caption("Параметров нет."));
            return;
        }

        panel.Children.Add(Caption("Параметры: откуда брать"));
        foreach (var name in parameters)
        {
            var binding = step.Bindings.FirstOrDefault(b => string.Equals(b.Parameter, name, StringComparison.OrdinalIgnoreCase));
            var source = new ComboBox();
            source.Items.Add(new ComboBoxItem { Content = "Общий параметр" });
            source.SelectedIndex = 0;
            foreach (var (previous, number) in QueryStepsBefore(index))
            {
                var item = new ComboBoxItem { Content = $"Колонка шага {number}", Tag = previous.Id };
                source.Items.Add(item);
                if (binding?.FromStep == previous.Id)
                    source.SelectedItem = item;
            }

            var value = new TextBox
            {
                Text = !string.IsNullOrEmpty(binding?.Source) ? binding.Source : name,
                Margin = new Thickness(6, 0, 0, 0)
            };
            Placeholder.Apply(value, "Параметр или колонка");

            void Apply()
            {
                var from = (source.SelectedItem as ComboBoxItem)?.Tag as Guid?;
                var text = value.Text.Trim();
                step.Bindings.RemoveAll(b => string.Equals(b.Parameter, name, StringComparison.OrdinalIgnoreCase));
                // Общий параметр с тем же именем — это поведение по умолчанию, записывать нечего.
                if (from is not null || text.Length > 0 && !string.Equals(text, name, StringComparison.OrdinalIgnoreCase))
                    step.Bindings.Add(new ChainBinding { Parameter = name, FromStep = from, Source = text });
                UpdateTitle();
            }

            source.SelectionChanged += (_, e) =>
            {
                e.Handled = true;
                // Колонка обычно называется как параметр, только без «@».
                value.Text = (source.SelectedItem as ComboBoxItem)?.Tag is Guid ? name.TrimStart('@') : name;
                Apply();
                RefreshParameters();
            };
            value.TextChanged += (_, _) => Apply();
            value.LostFocus += (_, _) => RefreshParameters();

            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            var label = Text(name, "FgBrush");
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(source, 1);
            Grid.SetColumn(value, 2);
            row.Children.Add(label);
            row.Children.Add(source);
            row.Children.Add(value);
            panel.Children.Add(row);
        }
    }

    private void Move(int index, int offset)
    {
        var step = _chain.Steps[index];
        _chain.Steps.RemoveAt(index);
        _chain.Steps.Insert(index + offset, step);
        Structural();
    }

    // Изменился состав шагов: прежние результаты и статусы к нему уже не относятся.
    private void Structural()
    {
        Results.Clear();
        StepStatuses.Children.Clear();
        RebuildSteps();
        LoadStepEditor();
        UpdateTitle();
    }

    private void AddStep_Click(object sender, RoutedEventArgs e) => AppendStep(new ChainStep { Inline = new LibraryScript() });

    private void AppendStep(ChainStep step)
    {
        _chain.Steps.Add(step);
        _selectedStep = step.Id;
        Structural();
        StepEditor.Focus();
    }

    /// <summary>Общие параметры и замечания пересчитываются после любого изменения шагов.</summary>
    private void RefreshParameters()
    {
        var plan = Plan();

        RunParameters.Children.Clear();
        CommonHost.Children.Clear();
        FillRegionChoice(plan);
        foreach (var parameter in plan.CommonParameters)
        {
            if (!_described.TryGetValue(parameter.Name, out var described))
                _described[parameter.Name] = described = parameter.Clone();

            var optional = plan.OptionalParameters.Contains(parameter.Name);
            if (!_runRows.TryGetValue(parameter.Name, out var row))
            {
                _runRows[parameter.Name] = row = new ParameterRow(parameter.Name, null, async () => await RunAsync());
                row.SetValue(described.DefaultValue ?? string.Empty);
                row.IsIncluded = !described.OffByDefault;
            }

            row.Describe(described);
            row.IsOptional = optional;
            RunParameters.Children.Add(row.Element);
            CommonHost.Children.Add(CommonEditor(described, optional));
        }

        if (plan.CommonParameters.Count == 0)
        {
            RunParameters.Children.Add(Caption("Общих параметров нет."));
            CommonHost.Children.Add(Caption("Пока нет."));
        }

        ShowAutoFields(plan);
        var connections = App.Connections.GetAll();
        var noDatabase = plan.Steps
            .Where(s => s.Template is null
                        && s.Step.Database.Length == 0
                        && StepProfile(s.Step, s.Script, connections) is { IsClusterLevel: true }
                        && AutoProdScripts.Core.Sql.DatabaseChoice.IsMissing(s.Script.Sql))
            .Select(s => _chain.Steps.FindIndex(x => x.Id == s.Step.Id) + 1)
            .ToList();
        ProblemsText.Text = !plan.IsValid
            ? "✖ " + string.Join(Environment.NewLine, plan.Problems.Take(3))
            : noDatabase.Count > 0
                ? $"⚠ Шаги {string.Join(", ", noDatabase)}: {ConnectionUi.ClusterWarning}"
                : "✔ Цепочка готова к запуску.";
        ProblemsText.SetResourceReference(TextBlock.ForegroundProperty,
            !plan.IsValid ? "DangerBrush" : noDatabase.Count > 0 ? "WarnBrush" : "SuccessBrush");
        UpdateTitle();
    }

    private void ClearParameters_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _runRows.Values)
            row.Clear();
    }

    // Подключение шага: своё, а если не задано — указанное в скрипте.
    private static DbConnectionProfile? StepProfile(
        ChainStep step, LibraryScript script, IReadOnlyList<DbConnectionProfile> connections) =>
        step.EffectiveRegionDatabase(script).Length > 0 ? null
        : step.ConnectionName.Length > 0 || step.ConnectionId is not null
            ? ScriptConnection.Resolve(step.ConnectionId, step.ConnectionName, connections)
            : ScriptConnection.Resolve(script, connections);

    private string? _regionCode;

    // Цепочка выполняется для одного региона: он нужен, только если есть такие шаги.
    private void FillRegionChoice(ChainPlan plan)
    {
        var needed = plan.Steps.Any(s => s.Step.EffectiveRegionDatabase(s.Script).Length > 0);
        RegionPanel.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        // Reload и SetSelected событие выбора не вызывают.
        RegionBox.SetSelected(_regionCode is null ? [] : [_regionCode]);
        RegionBox.Reload();
    }

    private FrameworkElement CommonEditor(ScriptParameter parameter, bool optional)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        double[] widths = [0.9, 1.2, 1.8, 1, 0];
        var label = new TextBox { Text = parameter.Label, ToolTip = "Подпись" };
        var kind = ParameterKinds.Combo(parameter.Kind);
        var fallback = new TextBox { Text = parameter.DefaultValue ?? string.Empty, ToolTip = "Значение по умолчанию" };
        Placeholder.Apply(label, "Подпись");
        Placeholder.Apply(fallback, "Значение по умолчанию");
        label.TextChanged += (_, _) =>
        {
            parameter.Label = label.Text.Trim();
            _runRows[parameter.Name].Describe(parameter);
            UpdateTitle();
        };
        kind.SelectionChanged += (_, e) =>
        {
            e.Handled = true;
            parameter.Kind = ParameterKinds.At(kind.SelectedIndex);
            UpdateTitle();
        };
        fallback.TextChanged += (_, _) =>
        {
            parameter.DefaultValue = fallback.Text.Length == 0 ? null : fallback.Text;
            _runRows[parameter.Name].SetDefault(parameter.DefaultValue);
            UpdateTitle();
        };

        if (ConditionalFragments.IsSwitch(parameter.Name))
        {
            kind.IsEnabled = fallback.IsEnabled = false;
            kind.ToolTip = fallback.ToolTip = "Переключатель: значения нет, он только включает и выключает строки";
        }

        var off = new CheckBox
        {
            Content = "Выкл.",
            IsChecked = parameter.OffByDefault,
            IsEnabled = optional,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = optional
                ? "Условный параметр: при открытии цепочки он выключен, его строки не попадают в запрос"
                : "Выключить можно только параметр, который во всех шагах стоит в строках с пометкой «--?»"
        };
        off.Click += (_, _) =>
        {
            parameter.OffByDefault = off.IsChecked == true;
            UpdateTitle();
        };

        var name = Text(parameter.Name, "FgBrush");
        name.VerticalAlignment = VerticalAlignment.Center;
        FrameworkElement[] cells = [name, label, kind, fallback, off];
        for (var i = 0; i < cells.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = widths[i] > 0 ? new GridLength(widths[i], GridUnitType.Star) : GridLength.Auto
            });
            cells[i].Margin = new Thickness(0, 0, 6, 0);
            Grid.SetColumn(cells[i], i);
            grid.Children.Add(cells[i]);
        }

        return grid;
    }

    private static TextBlock Text(string text, string brush, bool bold = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (bold)
            block.FontWeight = FontWeights.SemiBold;
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    private static TextBlock Caption(string text)
    {
        var block = Text(text, "FgMutedBrush");
        block.Margin = new Thickness(0, 8, 0, 4);
        return block;
    }

    private TextBox Input(string value, Action<string> changed, Action? finished = null)
    {
        var box = new TextBox { Text = value };
        box.TextChanged += (_, _) =>
        {
            changed(box.Text);
            UpdateTitle();
        };
        if (finished is not null)
            box.LostFocus += (_, _) => finished();
        return box;
    }

    private static Button SmallButton(string text, string tooltip, bool enabled, Action click)
    {
        var button = new Button { Content = text, ToolTip = tooltip, IsEnabled = enabled, Margin = new Thickness(4, 0, 0, 0) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += (_, _) => click();
        return button;
    }

    // ───── Сохранение ─────

    /// <returns>false — цепочка не сохранена.</returns>
    public bool Save()
    {
        if (IsBusy || !ResolveDrafts())
            return false;

        try
        {
            var chain = Collect();
            // Связи меняются прямо в библиотеке — копия во вкладке не должна вернуть прежние.
            chain.Links = App.Library.FindChain(chain.Id)?.Links.ToList() ?? chain.Links;
            foreach (var parameter in chain.Parameters.Where(p => p.DefaultValue is not null))
                new SqlParameterValue(parameter.Name, parameter.Kind, parameter.DefaultValue).ToSqlParameter();
            _chain = App.Library.SaveChain(chain);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or IOException
                                       or UnauthorizedAccessException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Цепочка не сохранена", MessageBoxButton.OK,
                MessageBoxImage.Warning);
            Tabs.SelectedItem = EditTab;
            return false;
        }

        RebuildSteps();
        LoadStepEditor();
        _baseline = Snapshot();
        UpdateTitle();
        RefreshLinks();
        Results.Summary = "Цепочка сохранена.";
        return true;
    }

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private void NewScript_Click(object sender, RoutedEventArgs e) => NewScriptRequested?.Invoke();

    private DateTime _propertiesClosed;

    private void Properties_Click(object sender, RoutedEventArgs e)
    {
        // Щелчок по кнопке при открытом попапе сначала закрывает его — повторно не открываем.
        if (DateTime.UtcNow - _propertiesClosed < TimeSpan.FromMilliseconds(250))
            return;
        PropertiesPopup.IsOpen = true;
        NameBox.Focus();
    }

    private void PropertiesPopup_Closed(object? sender, EventArgs e) => _propertiesClosed = DateTime.UtcNow;

    private void PropertiesDone_Click(object sender, RoutedEventArgs e)
    {
        // Группа применяется при потере фокуса — закрытие попапа её не всегда вызывает.
        Property_LostFocus(GroupBox, e);
        PropertiesPopup.IsOpen = false;
    }

    // ───── Запуск ─────

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunAsync();

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        RefreshParameters();
        var disabled = DisabledParameters();
        var plan = Plan(disabled);
        if (!plan.IsValid)
        {
            MessageBox.Show(OwnerWindow!, string.Join(Environment.NewLine, plan.Problems),
                "Итоговый скрипт", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var text = string.Join(Environment.NewLine + Environment.NewLine, plan.Steps.Select((step, i) =>
            // Название — в одну строку, чтобы не выйти из комментария.
            $"-- ===== Шаг {i + 1}: {step.Script.Name.ReplaceLineEndings(" ")}"
            + $"{(step.Template is null ? string.Empty : " (шаблон, не выполняется)")} ====={Environment.NewLine}"
            + step.Preview.TrimEnd()));
        var hasParts = plan.Steps.Any(s => s.Template is null && ConditionalFragments.Find(s.Preview).Parts.Count > 0);
        var note = SqlPreviewWindow.Describe(disabled.ToList(), hasParts || disabled.Count > 0);
        new SqlPreviewWindow(text, note) { Owner = OwnerWindow }.ShowDialog();
    }

    public async Task RunAsync()
    {
        if (IsBusy)
            return;

        Tabs.SelectedItem = RunTab;
        StepStatuses.Children.Clear();
        Results.Clear();
        RefreshParameters();

        var disabled = DisabledParameters();
        var plan = Plan(disabled);
        if (!plan.IsValid)
        {
            Results.ShowFailure(string.Join(Environment.NewLine, plan.Problems));
            return;
        }

        if (!int.TryParse(MaxRowsBox.Text.Trim(), out var maxRows) || maxRows <= 0)
        {
            Results.ShowFailure("Лимит строк должен быть положительным числом.");
            return;
        }

        var connections = App.Connections.GetAll();
        // По номеру шага; у «Формирования SQL» подключения нет.
        var profiles = new DbConnectionProfile?[plan.Steps.Count];
        var request = new ChainRunRequest
        {
            Chain = Collect(),
            // Выполняется то, что на экране, включая ещё не сохранённые правки скриптов.
            FindScript = FindScript,
            Connect = (step, script) =>
            {
                var number = plan.Steps.ToList().FindIndex(s => s.Step.Id == step.Id) + 1;
                var template = step.EffectiveRegionDatabase(script).Trim();
                if (template.Length > 0)
                {
                    if (RegionDatabase.Validate(template) is { } problem)
                        throw new InvalidOperationException($"Шаг {number}: {problem}");
                    var code = _regionCode
                               ?? throw new InvalidOperationException("Выберите регион цепочки над общими параметрами.");
                    var (target, regional) = RegionTargets.Build(code, template);
                    if (target.Error is not null || regional is null)
                        throw new InvalidOperationException($"Шаг {number}, регион {code}: {target.Error}");
                    profiles[number - 1] = regional;
                    return new StepConnection($"{code}: {regional.Name}", target.ConnectionString, target.CommandTimeoutSeconds);
                }

                var profile = StepProfile(step, script, connections)?.Clone()
                              ?? throw new InvalidOperationException($"Шаг {number}: нет подключения. Выберите его в настройке шага.");
                // База шага заменяет базу подключения только для этого шага.
                if (step.Database.Length > 0)
                    profile.Database = step.Database;
                var password = profile.AuthMode == DbAuthMode.SqlLogin ? App.Connections.LoadPassword(profile.Id) : null;
                if (profile.AuthMode == DbAuthMode.SqlLogin && password is null)
                    throw new InvalidOperationException($"Для подключения «{profile.Name}» не сохранён пароль.");
                profiles[number - 1] = profile;
                return new StepConnection(profile.Name, ConnectionStringFactory.Build(profile, password), profile.CommandTimeoutSeconds);
            },
            Values = plan.CommonParameters.ToDictionary(p => p.Name, p => _runRows[p.Name].Text, StringComparer.OrdinalIgnoreCase),
            Disabled = disabled,
            MaxRows = maxRows,
            Choose = choice => Dispatcher.InvokeAsync(() =>
            {
                var dialog = new ChoiceDialog(choice) { Owner = OwnerWindow };
                return dialog.ShowDialog() == true ? dialog.Selected : null;
            }).Task
        };

        var source = _running = new CancellationTokenSource();
        SetBusy(true);
        Results.StartProgress("Выполняется…");
        var watch = Stopwatch.StartNew();
        var done = new List<ChainStepResult>();
        try
        {
            // Названия параметров, значения и тексты запросов в лог не пишем.
            QueryLog.Info($"Цепочка: запуск, шагов {plan.Steps.Count}.");
            var progress = new Progress<ChainStepResult>(result => Results.Progress($"Выполнен шаг {result.Index + 1}…"));
            done.AddRange(await Task.Run(() => ChainRunner.RunAsync(request, progress, source.Token)));
            ShowResults(plan, done, profiles, watch.Elapsed);
            QueryLog.Info($"Цепочка завершена за {ResultsPanel.Seconds(watch.Elapsed)}.");
            MarkRun();
        }
        catch (OperationCanceledException)
        {
            Results.ShowFailure("Выполнение отменено.");
            QueryLog.Info("Цепочка отменена.");
        }
        catch (Exception ex)
        {
            // Любой сбой запуска показываем в «Сообщениях», а не роняем приложение.
            Results.ShowFailure(ex.Message);
            QueryLog.Warn("Цепочка не выполнена.");
        }
        finally
        {
            _running = null;
            source.Dispose();
            SetBusy(false);
        }
    }

    private void ShowResults(ChainPlan plan, IReadOnlyList<ChainStepResult> results, DbConnectionProfile?[] profiles, TimeSpan elapsed)
    {
        var targets = profiles.Select(p => p is null ? null : new ChainRunTarget(p.Id, p.Database)).ToArray();
        StepStatuses.Children.Clear();
        var sets = new List<(string, QueryResultSet)>();
        var messages = new List<string>();
        foreach (var result in results)
        {
            var (mark, brush) = result.Status switch
            {
                ChainStepStatus.Succeeded => ("✔", "SuccessBrush"),
                ChainStepStatus.Empty => ("○", "WarnBrush"),
                ChainStepStatus.Failed => ("✖", "DangerBrush"),
                _ => ("—", "FgMutedBrush")
            };
            var place = profiles[result.Index] is { } profile
                ? $"{result.ConnectionName} · {ConnectionUi.Target(profile)}"
                : plan.Steps[result.Index].Template is null ? result.ConnectionName : "формирование SQL";
            var title = $"{result.Index + 1}. {result.Title}  [{place}]";
            var line = Text($"{mark} {title} — {result.Message}", brush);
            line.Margin = new Thickness(0, 2, 0, 2);
            StepStatuses.Children.Add(line);
            // Сам текст — только в окне просмотра и новой вкладке: в сообщения и лог его не выводим.
            if (result.Script is not null)
                StepStatuses.Children.Add(ScriptActions(Formed(plan, result, results, targets)));
            messages.Add($"{title}: {result.Message}");
            if (result.Result is null)
                continue;

            messages.AddRange(result.Result.Messages.Select(m => "    " + m));
            for (var i = 0; i < result.Result.ResultSets.Count; i++)
            {
                var number = result.Result.ResultSets.Count > 1 ? $".{i + 1}" : string.Empty;
                sets.Add(($"{result.Index + 1}{number}. {result.Title}", result.Result.ResultSets[i]));
            }
        }

        var failed = results.Any(r => r.Status == ChainStepStatus.Failed);
        Results.Show(sets, messages,
            (failed ? "Ошибка в одном из шагов" : "Цепочка выполнена") + $" · {ResultsPanel.Seconds(elapsed)}"
            + (results.Any(r => r.Script is not null) ? " · SQL сформирован, не выполнялся" : string.Empty),
            openMessages: failed);
    }

    private void MarkRun()
    {
        try
        {
            App.Library.MarkRun(_chain.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            QueryLog.Warn("Не удалось записать дату запуска цепочки.");
        }
    }

    private void SetBusy(bool busy)
    {
        RunButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = !busy;
        NewScriptButton.IsEnabled = !busy;
        PropertiesButton.IsEnabled = !busy;
        EditRoot.IsEnabled = !busy;
        RunParameters.IsEnabled = !busy;
        RegionPanel.IsEnabled = !busy;
        BusyChanged?.Invoke(busy);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _running?.Cancel();
}

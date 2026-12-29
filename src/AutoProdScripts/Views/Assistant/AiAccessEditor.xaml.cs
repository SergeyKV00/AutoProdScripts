using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Explorer;
using AutoProdScripts.Views.Queries;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Что разрешено ИИ: подключения, базы, тексты объектов, подтверждение и пределы. Всё не отмеченное запрещено.</summary>
public partial class AiAccessEditor : UserControl
{
    /// <summary>Правка одного подключения до сохранения.</summary>
    private sealed class Draft(DbConnectionProfile profile)
    {
        public DbConnectionProfile Profile { get; } = profile;
        public bool Allowed;
        public bool Moved;
        public bool Definitions;
        public bool Silent;

        /// <summary>null — не проверялось.</summary>
        public bool? CanWrite;
        public Dictionary<string, bool> Databases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public AiConnectionRule? Source;
    }

    private static readonly (string Title, long Min, long Max, long Scale, Func<AiLimits, long> Get, Action<AiLimits, long> Set)[] Limits =
    [
        ("Запросов за один диалог или запуск MCP", 1, 10_000, 1, l => l.MaxSqlQueriesPerSession, (l, v) => l.MaxSqlQueriesPerSession = (int)v),
        ("Запросов в минуту на подключение", 1, 1_000, 1, l => l.MaxSqlQueriesPerMinutePerConnection, (l, v) => l.MaxSqlQueriesPerMinutePerConnection = (int)v),
        ("Строк в одном ответе", 1, 2_000, 1, l => l.MaxRows, (l, v) => l.MaxRows = (int)v),
        ("Секунд на один запрос", 1, 120, 1, l => l.TimeoutSeconds, (l, v) => l.TimeoutSeconds = (int)v),
        ("Знаков в одной ячейке", 1, 8_000, 1, l => l.MaxCellChars, (l, v) => l.MaxCellChars = (int)v),
        ("Размер одного ответа, КБ", 1, 1_024, 1024, l => l.MaxResponseBytes, (l, v) => l.MaxResponseBytes = (int)v),
        ("Читать с сервера за один запрос, КБ", 1, 16 * 1024, 1024, l => l.MaxReadBytes, (l, v) => l.MaxReadBytes = (int)v),
        ("Всего ответов за диалог или запуск MCP, КБ", 1, 1024 * 1024, 1024, l => l.MaxSessionBytes, (l, v) => l.MaxSessionBytes = v)
    ];

    private readonly List<TextBox> _limitBoxes = [];
    private readonly List<Draft> _drafts = [];
    private AssistantServices? _services;
    private Draft? _current;
    private bool _dirty;
    private bool _loading;

    public AiAccessEditor() => InitializeComponent();

    /// <summary>Вопрос «да/нет»; в тестах заменяется.</summary>
    internal Func<string, bool> Ask { get; set; } = question =>
        MessageBox.Show(question, "Доступ ИИ к базам", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Имена баз и есть ли у логина право записи; в тестах заменяется.</summary>
    internal Func<DbConnectionProfile, Task<(IReadOnlyList<string> Databases, bool CanWrite)>> ReadServer { get; set; } = async profile =>
    {
        var connection = DbExplorerPanel.ConnectionString(profile.Id, null);
        return await Task.Run(async () =>
        {
            var databases = await DbMetadata.For(profile.Provider).GetDatabasesAsync(connection, default);
            var test = await ConnectionTester.TestAsync(connection, default);
            return ((IReadOnlyList<string>)databases.Select(d => d.Name).ToList(), test.CanWrite);
        });
    };

    internal void Load(AssistantServices services, IReadOnlyList<DbConnectionProfile> connections)
    {
        _services = services;
        var policy = services.Policies.Load();
        BrokenPanel.Visibility = policy.Error is null ? Visibility.Collapsed : Visibility.Visible;
        _drafts.Clear();
        foreach (var profile in connections)
        {
            var draft = new Draft(profile) { Source = policy.Policy.Connections.FirstOrDefault(r => r.ConnectionId == profile.Id) };
            if (draft.Source is { } rule)
            {
                draft.Moved = Fingerprint(profile) != rule.ServerFingerprint;
                draft.Allowed = !draft.Moved;
                draft.Definitions = rule.AllowObjectDefinitions;
                draft.Silent = rule.AllowAiQueriesWithoutConfirmation;
                foreach (var database in rule.Databases)
                    draft.Databases[database] = true;
            }

            if (!profile.IsClusterLevel)
                draft.Databases.TryAdd(profile.Database.Trim(), false);
            _drafts.Add(draft);
        }

        ShowLimits(policy.Policy.Limits);
        _loading = true;
        List.Items.Clear();
        foreach (var draft in _drafts)
            List.Items.Add(new ListBoxItem { Tag = draft });
        List.SelectedIndex = _drafts.Count > 0 ? 0 : -1;
        _loading = false;
        RefreshList();
        Show(_drafts.FirstOrDefault());
        _dirty = false;
        StatusText.Text = string.Empty;
    }

    private static string? Fingerprint(DbConnectionProfile profile)
    {
        try
        {
            return AiServerFingerprint.Of(profile);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return null;
        }
    }

    public bool ConfirmDiscard() => !_dirty || Ask("Изменения доступа ИИ не сохранены. Отбросить их?");

    private void RefreshList()
    {
        foreach (var item in List.Items.OfType<ListBoxItem>())
        {
            var draft = (Draft)item.Tag;
            var count = draft.Databases.Count(d => d.Value);
            item.Content = (draft.Allowed ? "✓ " : draft.Moved ? "⚠ " : "   ") + draft.Profile.Name + (draft.Allowed ? $" — баз: {count}" : string.Empty);
        }
    }

    // ---------- одно подключение ----------

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
            Show((List.SelectedItem as ListBoxItem)?.Tag as Draft);
    }

    private void Show(Draft? draft)
    {
        _current = draft;
        RulePanel.Visibility = draft is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = _drafts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (draft is null)
            return;
        RuleTitle.Text = draft.Profile.Name;
        AllowBox.IsChecked = draft.Allowed;
        DefinitionsBox.IsChecked = draft.Definitions;
        SilentBox.IsChecked = draft.Silent;
        MovedText.Visibility = draft is { Moved: true, Allowed: false } ? Visibility.Visible : Visibility.Collapsed;
        RightsPanel.Visibility = draft.CanWrite == true ? Visibility.Visible : Visibility.Collapsed;
        OptionsPanel.IsEnabled = draft.Allowed;
        OptionsPanel.Opacity = draft.Allowed ? 1 : 0.5;
        DatabasesPanel.Children.Clear();
        foreach (var (name, allowed) in draft.Databases.OrderByDescending(d => d.Value).ThenBy(d => d.Key, StringComparer.CurrentCultureIgnoreCase))
        {
            var box = new CheckBox { Content = new TextBlock { Text = name }, IsChecked = allowed, Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetName(box, name);
            box.SetResourceReference(ForegroundProperty, "FgBrush");
            box.Click += (_, _) =>
            {
                draft.Databases[name] = box.IsChecked == true;
                Changed();
            };
            DatabasesPanel.Children.Add(box);
        }
    }

    private void Rule_Changed(object sender, RoutedEventArgs e)
    {
        if (_current is not { } draft)
            return;
        draft.Allowed = AllowBox.IsChecked == true;
        draft.Definitions = DefinitionsBox.IsChecked == true;
        Changed();
        Show(draft);
    }

    private void Silent_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { } draft)
            return;
        draft.Silent = SilentBox.IsChecked == true
                       && Ask($"Запросы ИИ к «{draft.Profile.Name}» будут выполняться сразу, без показа текста. Включить?");
        SilentBox.IsChecked = draft.Silent;
        Changed();
    }

    private void AddDatabase_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { } draft || DatabaseBox.Text.Trim() is not { Length: > 0 } name)
            return;
        draft.Databases[name] = true;
        DatabaseBox.Clear();
        Changed();
        Show(draft);
    }

    private async void Databases_Click(object sender, RoutedEventArgs e) => await ReadDatabasesAsync();

    internal async Task ReadDatabasesAsync()
    {
        if (_current is not { } draft)
            return;
        DatabasesButton.IsEnabled = false;
        StatusText.Text = "Подключаюсь к серверу…";
        try
        {
            var (databases, canWrite) = await ReadServer(draft.Profile);
            foreach (var name in databases)
                draft.Databases.TryAdd(name, false);
            draft.CanWrite = canWrite;
            StatusText.Text = $"Баз на сервере: {databases.Count}. " + (canWrite
                ? "Логин может изменять данные."
                : "Права записи по ролям не найдены; отдельные разрешения на таблицы эта проверка не видит.");
            if (_current == draft)
                Show(draft);
        }
        catch (Exception ex)
        {
            StatusText.Text = "Список баз не получен: " + ex.Message;
        }
        finally
        {
            DatabasesButton.IsEnabled = true;
        }
    }

    private void Changed()
    {
        if (_loading)
            return;
        _dirty = true;
        StatusText.Text = "Есть несохранённые изменения.";
        RefreshList();
    }

    // ---------- пределы ----------

    private void ShowLimits(AiLimits limits)
    {
        _loading = true;
        _limitBoxes.Clear();
        LimitsGrid.Children.Clear();
        LimitsGrid.RowDefinitions.Clear();
        LimitsGrid.ColumnDefinitions.Clear();
        LimitsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        LimitsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        LimitsGrid.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var limit in Limits)
        {
            var row = LimitsGrid.RowDefinitions.Count;
            LimitsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var title = Cell(limit.Title, "FgBrush", 0);
            var box = new TextBox { Text = (limit.Get(limits) / limit.Scale).ToString(), Margin = new Thickness(12, 3, 12, 3) };
            AutomationProperties.SetName(box, limit.Title);
            box.TextChanged += (_, _) => Changed();
            _limitBoxes.Add(box);
            var range = Cell($"от {limit.Min} до {limit.Max:N0}", "FgMutedBrush", 2);
            foreach (var (element, column) in new (UIElement, int)[] { (title, 0), (box, 1), (range, 2) })
            {
                Grid.SetRow(element, row);
                Grid.SetColumn(element, column);
                LimitsGrid.Children.Add(element);
            }
        }

        _loading = false;
    }

    private static TextBlock Cell(string text, string brush, int column)
    {
        var cell = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        cell.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return cell;
    }

    private AiLimits CollectLimits()
    {
        var limits = new AiLimits();
        for (var i = 0; i < Limits.Length; i++)
        {
            var limit = Limits[i];
            if (!long.TryParse(_limitBoxes[i].Text.Trim(), out var value) || value < limit.Min || value > limit.Max)
                throw new InvalidOperationException($"«{limit.Title}»: число от {limit.Min} до {limit.Max:N0}.");
            limit.Set(limits, value * limit.Scale);
        }

        return limits;
    }

    // ---------- сохранение ----------

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    internal bool Save()
    {
        try
        {
            var old = _services!.Policies.Load();
            if (old.Error is not null && !Ask("Файл с разрешениями не читается. Записать новый? Прежний останется рядом копией с пометкой broken."))
                return false;
            var policy = new AiPolicy { Version = old.Policy.Version, Limits = CollectLimits() };
            // Подключения, которых сейчас нет в списке, не трогаем.
            policy.Connections.AddRange(old.Policy.Connections.Where(r => _drafts.All(d => d.Profile.Id != r.ConnectionId)));
            foreach (var draft in _drafts.Where(d => d.Allowed))
            {
                var databases = draft.Databases.Where(d => d.Value).Select(d => d.Key).ToList();
                if (databases.Count == 0)
                    throw new InvalidOperationException($"«{draft.Profile.Name}»: отметьте хотя бы одну базу или снимите «Разрешить ИИ».");
                policy.Connections.Add(new AiConnectionRule
                {
                    ConnectionId = draft.Profile.Id,
                    ServerFingerprint = Fingerprint(draft.Profile) ?? throw new InvalidOperationException($"«{draft.Profile.Name}»: подключение заполнено неверно."),
                    Databases = databases,
                    AllowObjectDefinitions = draft.Definitions,
                    AllowAiQueriesWithoutConfirmation = draft.Silent,
                    Exceptions = draft.Source?.Exceptions ?? [],
                    ForcedMasks = draft.Source?.ForcedMasks ?? []
                });
            }

            _services.Policies.Save(policy);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            StatusText.Text = ex is InvalidOperationException ? ex.Message : "Файл с разрешениями записать не удалось.";
            return false;
        }

        Load(_services, _drafts.Select(d => d.Profile).ToList());
        StatusText.Text = "Доступ сохранён. Для открытых диалогов он действует сразу.";
        QueryLog.Action("Доступ ИИ к базам изменён.");
        _services.NotifyChanged();
        return true;
    }
}

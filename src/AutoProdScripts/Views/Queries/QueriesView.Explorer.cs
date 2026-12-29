using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Explorer;
using AutoProdScripts.Core.Regions;
using AutoProdScripts.Core.Workspace;
using AutoProdScripts.Editors;

namespace AutoProdScripts.Views.Queries;

/// <summary>Левая панель: секции «Открытые редакторы», «Подключения», «Библиотека»; база вкладки.</summary>
public partial class QueriesView
{
    private readonly DispatcherTimer _explorerTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<Guid, IReadOnlyList<string>> _databaseLists = new();
    private ExplorerState _explorerState = new();

    private void InitializeExplorer()
    {
        _explorerState = App.ExplorerStates.Load();
        _explorerTimer.Tick += (_, _) => SaveExplorerState();
        Explorer.StateChanged += () =>
        {
            _explorerTimer.Stop();
            _explorerTimer.Start();
        };
        Explorer.OpenEditorRequested += OpenEditorWith;
        Explorer.OpenSqlRequested += request => _ = OpenSqlAsync(request);
        Explorer.Initialize(_explorerState);

        LayoutExplorer();
        InitializeLogs();
        InitializeAssistant();

        App.Connections.Changed += () => _databaseLists.Clear();
        Editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F12 && Keyboard.Modifiers == ModifierKeys.None)
            {
                e.Handled = true;
                _ = ShowInExplorerAsync();
            }
        };
        SqlEditorCommands.Attach(Editor);
        EditorZoom.Attach(Editor);
        EditorZoom.Attach(PreviewEditor);
        SqlCompletion.Attach(Editor, CompletionTarget);
        EditorSearch.Attach(Editor);
        _editorErrors = new SqlErrorHighlighter(Editor);
        // Схемы для подсказок перечитываются, когда меняются подключения.
        App.Connections.Changed += SqlSchemas.Clear;
        Editor.ContextMenu = EditorMenu();
    }

    private void ResetZoom_Click(object sender, RoutedEventArgs e) => EditorZoom.Reset(Editor);

    internal void SaveExplorerState()
    {
        _explorerTimer.Stop();
        if (!_initialized)
            return;
        Explorer.ExportState(_explorerState);
        try
        {
            App.ExplorerStates.Save(_explorerState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            QueryLog.Warn("Не удалось сохранить состояние Explorer.");
        }
    }

    private void ScheduleExplorerSave()
    {
        _explorerTimer.Stop();
        _explorerTimer.Start();
    }

    // ---------- секции ----------

    private bool IsSectionVisible(ExplorerSection section) => !_explorerState.HiddenSections.Contains(section);

    /// <summary>
    /// Раскладка секций: развёрнутые «Подключения» и «Библиотека» делят высоту (между ними — сплиттер),
    /// свёрнутая секция занимает только заголовок.
    /// </summary>
    private void LayoutExplorer()
    {
        static Visibility Show(bool value) => value ? Visibility.Visible : Visibility.Collapsed;
        var state = _explorerState;

        OpenEditorsSection.Visibility = Show(IsSectionVisible(ExplorerSection.OpenEditors));
        OpenEditorsList.Visibility = Show(!state.OpenEditorsCollapsed);
        ConnectionsSection.Visibility = Show(IsSectionVisible(ExplorerSection.Connections));
        Explorer.Visibility = Show(!state.ConnectionsCollapsed);
        LibrarySection.Visibility = Show(IsSectionVisible(ExplorerSection.Library));
        Library.Visibility = Show(!state.LibraryCollapsed);

        var connections = IsSectionVisible(ExplorerSection.Connections) && !state.ConnectionsCollapsed;
        var library = IsSectionVisible(ExplorerSection.Library) && !state.LibraryCollapsed;
        var both = connections && library;
        var rows = ExplorerRoot.RowDefinitions;
        rows[2].Height = connections ? new GridLength(both ? 1 - state.LibraryShare : 1, GridUnitType.Star) : GridLength.Auto;
        rows[4].Height = library ? new GridLength(both ? state.LibraryShare : 1, GridUnitType.Star) : GridLength.Auto;
        rows[2].MinHeight = connections ? 80 : 0;
        rows[4].MinHeight = library ? 80 : 0;
        ExplorerSplitter.Visibility = Show(both);

        ConnectionsTitle.Text = Arrow(state.ConnectionsCollapsed) + "ПОДКЛЮЧЕНИЯ";
        LibraryTitle.Text = Arrow(state.LibraryCollapsed) + "БИБЛИОТЕКА";
        UpdateOpenEditorsTitle();
    }

    private static string Arrow(bool collapsed) => collapsed ? "▸ " : "▾ ";

    private void UpdateOpenEditorsTitle() =>
        OpenEditorsTitle.Text = Arrow(_explorerState.OpenEditorsCollapsed) + $"ОТКРЫТЫЕ РЕДАКТОРЫ ({_documents.Count})";

    private void OpenEditorsToggle_Click(object sender, RoutedEventArgs e) =>
        ChangeExplorer(s => s.OpenEditorsCollapsed = !s.OpenEditorsCollapsed);

    private void ConnectionsToggle_Click(object sender, RoutedEventArgs e) =>
        ChangeExplorer(s => s.ConnectionsCollapsed = !s.ConnectionsCollapsed);

    private void LibraryToggle_Click(object sender, RoutedEventArgs e) =>
        ChangeExplorer(s => s.LibraryCollapsed = !s.LibraryCollapsed);

    private void ChangeExplorer(Action<ExplorerState> change)
    {
        change(_explorerState);
        LayoutExplorer();
        ScheduleExplorerSave();
    }

    private void ExplorerSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        var rows = ExplorerRoot.RowDefinitions;
        var total = rows[2].ActualHeight + rows[4].ActualHeight;
        if (total <= 0)
            return;
        ChangeExplorer(s => s.LibraryShare = Math.Clamp(rows[4].ActualHeight / total, 0.1, 0.9));
    }

    /// <summary>Показать и развернуть секцию — например, перед переходом к объекту в дереве.</summary>
    private void RevealSection(ExplorerSection section) => ChangeExplorer(s =>
    {
        s.HiddenSections.Remove(section);
        if (section == ExplorerSection.Connections)
            s.ConnectionsCollapsed = false;
        else if (section == ExplorerSection.Library)
            s.LibraryCollapsed = false;
        else
            s.OpenEditorsCollapsed = false;
    });

    /// <summary>
    /// Пункты «Вид → Explorer» и меню «⋯» панели: какие секции показывать и настройки дерева подключений.
    /// </summary>
    public IEnumerable<Control> ExplorerMenuItems()
    {
        var sections = new (ExplorerSection Section, string Title)[]
        {
            (ExplorerSection.OpenEditors, "Открытые редакторы"),
            (ExplorerSection.Connections, "Подключения"),
            (ExplorerSection.Library, "Библиотека")
        };
        yield return new MenuItem { Header = "Секции", IsEnabled = false };
        foreach (var (section, title) in sections)
        {
            var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = IsSectionVisible(section), StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                if (!item.IsChecked && sections.Count(x => IsSectionVisible(x.Section)) <= 1)
                {
                    // Последнюю секцию не скрываем: пустая панель бесполезна.
                    item.IsChecked = true;
                    return;
                }

                ChangeExplorer(s =>
                {
                    if (item.IsChecked)
                        s.HiddenSections.Remove(section);
                    else if (!s.HiddenSections.Contains(section))
                        s.HiddenSections.Add(section);
                });
            };
            yield return item;
        }

        yield return new Separator();
        foreach (var item in ConnectionSettingsItems())
            yield return item;
    }

    private void ExplorerMenu_Click(object sender, RoutedEventArgs e) => ShowMenu(ExplorerMenuButton, ExplorerMenuItems());

    private static void ShowMenu(FrameworkElement target, IEnumerable<Control> items)
    {
        var menu = new ContextMenu { PlacementTarget = target };
        foreach (var item in items)
            menu.Items.Add(item);
        menu.IsOpen = true;
    }

    // ---------- секция «Подключения» ----------

    private void NewConnection_Click(object sender, RoutedEventArgs e) => Explorer.NewConnection(null);

    private void RefreshConnections_Click(object sender, RoutedEventArgs e)
    {
        Explorer.RefreshAll();
        // Обновили дерево — значит, ждут и свежих подсказок.
        SqlSchemas.Clear();
    }

    /// <summary>
    /// База активной вкладки для подсказок: её подключение и база, у «По регионам» — первый выбранный регион.
    /// </summary>
    private SqlCompletionTarget? CompletionTarget()
    {
        if (_active is not { IsChain: false } doc)
            return null;
        if (doc.Regional)
        {
            var template = doc.RegionDatabase.Trim();
            var code = Regions.Selected.FirstOrDefault();
            if (code is null || RegionDatabase.Validate(template) is not null)
                return new SqlCompletionTarget(null, null, DbProvider.SqlServer, [], []);
            return new SqlCompletionTarget(
                $"region:{code}:{RegionDatabase.Resolve(template, code)}",
                () => RegionTargets.Build(code, template) is { Target.Error: null } built
                    ? built.Target.ConnectionString
                    : throw new InvalidOperationException("Регион недоступен."),
                DbProvider.SqlServer, [], []);
        }

        if (App.Connections.GetAll().FirstOrDefault(p => p.Id == doc.ConnectionId) is not { } profile)
            return new SqlCompletionTarget(null, null, DbProvider.SqlServer, [], []);
        return ProfileTarget(profile, EffectiveDatabase(doc), []);
    }

    /// <summary>Подсказки по базе подключения; «USE база» в тексте переключает на неё.</summary>
    internal static SqlCompletionTarget ProfileTarget(DbConnectionProfile profile, string? database, IReadOnlyList<string> tempTables)
    {
        var effective = database ?? (profile.IsClusterLevel ? null : profile.Database);
        return new SqlCompletionTarget(
            $"{profile.Id:N}:{effective}",
            () => DbExplorerPanel.ConnectionString(profile.Id, database),
            profile.Provider, [], tempTables,
            used => ProfileTarget(profile, used, tempTables));
    }

    private void CollapseConnections_Click(object sender, RoutedEventArgs e) => Explorer.CollapseAll();

    private void ExplorerSettings_Click(object sender, RoutedEventArgs e) =>
        ShowMenu(ExplorerSettingsButton, ConnectionSettingsItems());

    private IEnumerable<Control> ConnectionSettingsItems()
    {
        var system = new MenuItem { Header = "Скрывать системные объекты", IsCheckable = true, IsChecked = Explorer.HideSystemObjects };
        system.Click += (_, _) => Explorer.HideSystemObjects = system.IsChecked;
        yield return system;
        var databaseConnections = new MenuItem
        {
            Header = "Скрывать подключения к базе",
            IsCheckable = true,
            IsChecked = Explorer.HideDatabaseConnections,
            ToolTip = "Показывать в дереве только подключения к кластерам"
        };
        databaseConnections.Click += (_, _) => Explorer.HideDatabaseConnections = databaseConnections.IsChecked;
        yield return databaseConnections;
        var unavailable = new MenuItem { Header = "Скрывать базы без доступа", IsCheckable = true, IsChecked = Explorer.HideUnavailableDatabases };
        unavailable.Click += (_, _) => Explorer.HideUnavailableDatabases = unavailable.IsChecked;
        yield return unavailable;

        var kinds = new MenuItem { Header = "Показывать объекты" };
        foreach (var folder in SqlServerMetadata.Instance.DatabaseFolders)
        {
            var item = new MenuItem { Header = folder.Title, IsCheckable = true, IsChecked = !Explorer.IsKindHidden(folder.Kind), StaysOpenOnClick = true };
            var kind = folder.Kind;
            item.Click += (_, _) => Explorer.SetKindHidden(kind, !item.IsChecked);
            kinds.Items.Add(item);
        }

        yield return kinds;
        yield return new Separator();
        var connections = new MenuItem { Header = "Подключения и регионы…" };
        connections.Click += (_, _) => ShowConnections();
        yield return connections;
    }

    // ---------- секция «Библиотека» ----------

    private void LibraryMenu_Click(object sender, RoutedEventArgs e)
    {
        MenuItem Item(string header, Action action, string? tip = null)
        {
            var item = new MenuItem { Header = header, ToolTip = tip };
            item.Click += (_, _) => action();
            return item;
        }

        ShowMenu(LibraryMenuButton,
        [
            Item("Новый скрипт", NewTab),
            Item("Новая цепочка", Library.NewChain, "Новая цепочка скриптов"),
            new Separator(),
            Item("Импорт…", Library.Import, "Загрузить скрипты и цепочки из файла"),
            Item("Экспорт всего…", Library.ExportAll, "Вся библиотека в один файл"),
            new Separator(),
            Item("Обновить", Library.Reload),
            Item("Свернуть все группы", Library.CollapseAll)
        ]);
    }

    // ---------- открытие из дерева ----------

    /// <summary>Новая вкладка с подключением из дерева. Другие вкладки не меняются.</summary>
    private void OpenEditorWith(Guid connectionId, string? database)
    {
        var doc = CreateDraft(string.Empty, string.Empty);
        SetConnection(doc, connectionId, database);
        ActivateDocument(doc);
    }

    private static void SetConnection(QueryDocument doc, Guid connectionId, string? database)
    {
        doc.Regional = false;
        doc.ConnectionId = connectionId;
        var profile = App.Connections.GetAll().FirstOrDefault(p => p.Id == connectionId);
        // База подключения задаётся им самим; во вкладке запоминаем только другую.
        doc.Database = database is null || string.Equals(database, profile?.Database, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : database;
    }

    private async Task OpenSqlAsync(OpenSqlRequest request)
    {
        var doc = CreateDraft(request.Sql, request.Title);
        SetConnection(doc, request.ConnectionId, request.Database);
        ActivateDocument(doc);
        if (!request.Run)
            return;

        await RunAsync();
        if (request.ExportAfterRun && _documents.Contains(doc))
            doc.Results.ExportCsv();
    }

    // ---------- база вкладки ----------

    /// <summary>База, в которой выполняется вкладка: выбранная во вкладке или база подключения.</summary>
    private static string? EffectiveDatabase(QueryDocument doc)
    {
        if (doc.Regional)
            return null;
        if (doc.Database.Length > 0)
            return doc.Database;
        var profile = App.Connections.GetAll().FirstOrDefault(p => p.Id == doc.ConnectionId);
        return profile is { IsClusterLevel: false } ? profile.Database : null;
    }

    private void UpdateDatabaseControls(QueryDocument doc)
    {
        // Выбор базы — для подключения к кластеру (или если база вкладки уже задана из дерева).
        var show = !doc.Regional && SelectedConnection is { } profile && (profile.IsClusterLevel || doc.Database.Length > 0);
        DatabaseControls.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _switching = true;
        try
        {
            DatabaseBox.Text = doc.Database;
        }
        finally
        {
            _switching = false;
        }
    }

    private async void DatabaseBox_DropDownOpened(object? sender, EventArgs e)
    {
        if (SelectedConnection is not { } profile)
            return;
        if (!_databaseLists.TryGetValue(profile.Id, out var names))
        {
            DatabaseBox.ItemsSource = new[] { "Загрузка…" };
            try
            {
                var connectionString = DbExplorerPanel.ConnectionString(profile.Id, null);
                var databases = await Task.Run(() =>
                    DbMetadata.For(profile.Provider).GetDatabasesAsync(connectionString, default));
                names = databases.Where(d => d.IsAvailable && !d.IsSystem).Select(d => d.Name).ToList();
                _databaseLists[profile.Id] = names;
            }
            catch (Exception ex)
            {
                DatabaseBox.ItemsSource = null;
                if (_active is { IsChain: false } doc)
                    doc.Results.Summary = "Не удалось получить список баз: " + ex.Message;
                return;
            }
        }

        var text = DatabaseBox.Text;
        _switching = true;
        DatabaseBox.ItemsSource = names;
        DatabaseBox.Text = text;
        _switching = false;
    }

    private void DatabaseBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true;
        if (!_switching && DatabaseBox.SelectedItem is string name && name != "Загрузка…")
            CommitDatabase(name);
    }

    private void DatabaseBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_switching && !DatabaseBox.IsKeyboardFocusWithin)
            CommitDatabase(DatabaseBox.Text);
    }

    private void CommitDatabase(string name)
    {
        if (_active is not { IsChain: false } doc)
            return;
        name = name.Trim();
        if (name == doc.Database)
            return;
        Keep(doc);
        doc.Database = name;
        QueryLog.Action($"«{TitleOf(doc)}»: база вкладки — {(name.Length > 0 ? name : "из подключения")}.");
        UpdateBadge();
        CheckScript();
        RefreshChrome(doc);
        Explorer.SetActiveConnection(doc.ConnectionId, EffectiveDatabase(doc));
        ScheduleSessionSave();
    }

    /// <summary>Скрипт переключил базу через USE: она становится базой вкладки, как в SSMS.</summary>
    private void FollowUse(QueryDocument doc, Guid connectionId, string database)
    {
        // Пока шёл запрос, вкладку могли закрыть; подключение во время запуска не меняется.
        if (!_documents.Contains(doc) || doc.ConnectionId != connectionId)
            return;
        var before = doc.Database;
        SetConnection(doc, connectionId, database);
        if (string.Equals(before, doc.Database, StringComparison.OrdinalIgnoreCase))
            return;

        QueryLog.Action($"«{TitleOf(doc)}»: база вкладки — {database} (USE в скрипте).");
        if (doc == _active)
        {
            UpdateDatabaseControls(doc);
            UpdateBadge();
            CheckScript();
            Explorer.SetActiveConnection(doc.ConnectionId, EffectiveDatabase(doc));
        }

        RefreshChrome(doc);
        ScheduleSessionSave();
    }

    // ---------- переход к объекту в дереве ----------

    private ContextMenu EditorMenu()
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = "Вырезать", Command = ApplicationCommands.Cut });
        menu.Items.Add(new MenuItem { Header = "Копировать", Command = ApplicationCommands.Copy });
        var clean = new MenuItem
        {
            Header = "Копировать без --?",
            ToolTip = "Итоговый скрипт (или выделенное): без выключенных частей и пометок, со значениями параметров"
        };
        clean.Click += (_, _) => CopyWithoutMarkers();
        menu.Items.Add(clean);
        menu.Items.Add(new MenuItem { Header = "Вставить", Command = ApplicationCommands.Paste });
        menu.Items.Add(new Separator());
        foreach (var item in EditorSearch.MenuItems())
            menu.Items.Add(item);
        menu.Items.Add(new Separator());
        foreach (var item in SqlEditorCommands.MenuItems(Editor))
            menu.Items.Add(item);
        menu.Items.Add(new Separator());
        var reveal = new MenuItem { Header = "Показать в Explorer", InputGestureText = "F12" };
        reveal.Click += (_, _) => _ = ShowInExplorerAsync();
        menu.Items.Add(reveal);
        AddAssistantItems(menu);
        return menu;
    }

    /// <summary>Имя объекта под курсором (или выделение): «dbo.Users», «[Db].[dbo].[Users]».</summary>
    private string NameAtCaret()
    {
        if (Editor.SelectionLength > 0)
            return Editor.SelectedText.Trim();
        var document = Editor.Document;
        var line = document.GetLineByOffset(Editor.CaretOffset);
        var text = document.GetText(line.Offset, line.Length);
        var caret = Editor.CaretOffset - line.Offset;
        static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$' or '.' or '[' or ']' or '"' or ' ';

        // Пробел допустим только внутри [...]: сначала берём грубо, потом обрезаем по скобкам.
        var start = caret;
        while (start > 0 && Part(text[start - 1]))
            start--;
        var end = caret;
        while (end < text.Length && Part(text[end]))
            end++;
        var candidate = text[start..end];
        var relative = caret - start;

        // Разбиваем по пробелам вне скобок и берём кусок, в котором курсор.
        var pieces = new List<(int Start, string Text)>();
        var depth = 0;
        var pieceStart = 0;
        for (var i = 0; i <= candidate.Length; i++)
        {
            if (i == candidate.Length || candidate[i] == ' ' && depth == 0)
            {
                pieces.Add((pieceStart, candidate[pieceStart..i]));
                pieceStart = i + 1;
                continue;
            }

            if (candidate[i] == '[')
                depth++;
            else if (candidate[i] == ']' && depth > 0)
                depth--;
        }

        return pieces.LastOrDefault(p => p.Start <= relative).Text?.Trim() ?? string.Empty;
    }

    private async Task ShowInExplorerAsync()
    {
        if (_active is not { IsChain: false } doc)
            return;
        var results = doc.Results;
        if (doc.Regional)
        {
            results.Summary = "У вкладки «По регионам» нет одного подключения для перехода в дерево.";
            return;
        }

        if (App.Connections.GetAll().FirstOrDefault(p => p.Id == doc.ConnectionId) is not { } profile)
        {
            results.Summary = "Выберите подключение вкладки.";
            return;
        }

        var parts = SqlGenerator.ParseName(NameAtCaret());
        if (parts is null)
        {
            results.Summary = "Поставьте курсор на имя таблицы, представления или процедуры.";
            return;
        }

        var name = parts[^1];
        var schema = parts.Count >= 2 && parts[^2].Length > 0 ? parts[^2] : null;
        var database = parts.Count == 3 && parts[0].Length > 0 ? parts[0] : EffectiveDatabase(doc);
        if (string.IsNullOrEmpty(database))
        {
            results.Summary = "Выберите базу вкладки или укажите её в имени: База.dbo.Таблица.";
            return;
        }

        try
        {
            var connectionString = DbExplorerPanel.ConnectionString(profile.Id, database);
            var found = await Task.Run(() =>
                DbMetadata.For(profile.Provider).FindObjectAsync(connectionString, schema, name, default));
            if (found is null)
            {
                results.Summary = $"Объект «{string.Join('.', parts)}» не найден в базе {database}.";
                return;
            }

            RevealSection(ExplorerSection.Connections);
            if (!await Explorer.RevealAsync(profile.Id, database, found))
                results.Summary = $"«{found.DisplayName}» есть в базе, но скрыт в дереве (фильтр, системные объекты или вложенный объект).";
        }
        catch (Exception ex)
        {
            results.Summary = "Не удалось найти объект: " + ex.Message;
        }
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AutoProdScripts.Editors;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Sql;
using AutoProdScripts.Themes;
using ICSharpCode.AvalonEdit.Highlighting;
using Microsoft.Win32;

namespace AutoProdScripts.Views.Queries;

public partial class QueriesView : UserControl
{
    private readonly DispatcherTimer _checkTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _initialized;
    private SqlErrorHighlighter? _editorErrors;

    public QueriesView()
    {
        InitializeComponent();
        Library.PreviewRequested += PreviewItem;
        Library.OpenRequested += OpenItem;
        Library.PropertiesRequested += ShowItemProperties;
        Library.DeleteRequested += DeleteItem;
        Library.NewChainRequested += NewChain;
        Library.ImportRequested += ImportFile;
        Library.BeforeExport = ConfirmSaveActive;
        _checkTimer.Tick += (_, _) => CheckScript();
        InitializeSession();
        InitializePreview();
        InitializeLinks();
        Editor.TextChanged += (_, _) =>
        {
            if (_switching || _active is null)
                return;
            // Начали править — вкладка больше не временная.
            if (_active.IsModified)
                Keep(_active);
            // Текст изменился — ошибка прошлого запуска уже не о нём.
            _active.Failure = null;
            UpdateHeader();
            RefreshChrome(_active);
            ScheduleSessionSave();
            _checkTimer.Stop();
            _checkTimer.Start();
        };
    }

    /// <summary>Вызывается при первом показе раздела, когда ресурсы приложения уже готовы.</summary>
    public void Activate()
    {
        if (!_initialized)
        {
            _initialized = true;
            ApplyHighlighting();
            ThemeService.ThemeChanged += ApplyHighlighting;
            App.Connections.Changed += ReloadConnections;
            // Названия подключений в связанных скриптах.
            App.Connections.Changed += RefreshLinks;
            App.Connections.Changed += () => QueryLog.Action("Список подключений изменён.");
            App.Connections.Changed += () =>
            {
                foreach (var chain in OpenChains)
                    chain.Reload();
                RefreshChrome();
            };
            App.Library.Changed += SyncWithLibrary;
            InitializeRegions();
            ReloadConnections();
            Library.Initialize();
            InitializeExplorer();
            RestoreSession();
            if (App.Connections.LoadError is { } error && _active is { IsChain: false } doc)
                doc.Results.Summary = error;
        }

        if (_active is { IsChain: false })
            Editor.Focus();
    }

    /// <summary>Отменяет все выполняющиеся запросы.</summary>
    public void CancelRunning()
    {
        foreach (var doc in _documents)
            doc.Running?.Cancel();
    }

    private void ApplyHighlighting() =>
        Editor.SyntaxHighlighting = PreviewEditor.SyntaxHighlighting = SqlHighlightingLoader.GetDefinition()
                                                                       ?? HighlightingManager.Instance.GetDefinition("TSQL");

    /// <summary>Результаты активной вкладки скрипта.</summary>
    private ResultsPanel Results => _active!.Results;

    private DbConnectionProfile? SelectedConnection => (ConnectionBox.SelectedItem as ComboBoxItem)?.Tag as DbConnectionProfile;

    private void ReloadConnections()
    {
        _switching = true;
        try
        {
            ConnectionBox.Items.Clear();
            ConnectionBox.Items.Add(new ComboBoxItem { Content = "🌍 " + RegionTargets.Title, Tag = RegionalTag });
            foreach (var profile in App.Connections.GetAll())
                // Выбранный пункт ComboBox показывает Content как есть, поэтому нужна строка, а не элемент.
                ConnectionBox.Items.Add(new ComboBoxItem { Content = profile.Name, Tag = profile });
        }
        finally
        {
            _switching = false;
        }

        if (_active is { IsChain: false } doc)
            ShowConnection(doc);
    }

    /// <summary>Показывает в панели подключение вкладки, не меняя его.</summary>
    private void ShowConnection(QueryDocument doc)
    {
        _switching = true;
        try
        {
            ConnectionBox.SelectedItem = doc.Regional
                ? ConnectionBox.Items.OfType<ComboBoxItem>().First(i => i.Tag is RegionalTag)
                : ConnectionBox.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(i => i.Tag is DbConnectionProfile p && p.Id == doc.ConnectionId);
            RegionTemplateBox.Text = doc.RegionDatabase;
            Regions.SetSelected(doc.RegionCodes);
        }
        finally
        {
            _switching = false;
        }

        UpdateDatabaseControls(doc);
        UpdateBadge();
    }

    private void Connection_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true;
        if (!_switching && _active is { IsChain: false } doc)
        {
            // Меняется подключение только этой вкладки.
            Keep(doc);
            doc.Regional = IsRegional;
            doc.ConnectionId = SelectedConnection?.Id;
            // База другого сервера здесь не имеет смысла.
            doc.Database = string.Empty;
            QueryLog.Action($"«{TitleOf(doc)}»: подключение — {(doc.Regional ? RegionTargets.Title : SelectedConnection?.Name ?? "не выбрано")}.");
            UpdateDatabaseControls(doc);
            Explorer.SetActiveConnection(doc.Regional ? null : doc.ConnectionId, EffectiveDatabase(doc));
            RefreshChrome(doc);
            ScheduleSessionSave();
        }

        UpdateBadge();
        // Предупреждение о базе зависит от выбранного подключения.
        if (_initialized && !_switching)
            CheckScript();
    }

    private static bool CanEditData(DbConnectionProfile? profile) =>
        DataEditingPolicy.Allows(App.Settings.Current.SqlDataEditingEnabled, profile);

    private static SqlAccess AccessFor(DbConnectionProfile? profile) =>
        CanEditData(profile) ? SqlAccess.DataChanges : SqlAccess.ReadOnly;

    /// <summary>После изменения настроек SQL.</summary>
    public void RefreshDataEditing()
    {
        if (!_initialized)
            return;
        CheckScript();
    }

    private void UpdateBadge()
    {
        RegionControls.Visibility = IsRegional ? Visibility.Visible : Visibility.Collapsed;
        if (IsRegional)
        {
            UpdateRegionBadge();
            return;
        }

        TargetText.Visibility = Visibility.Collapsed;
        if (SelectedConnection is not { } profile)
        {
            DatabaseControls.Visibility = Visibility.Collapsed;
            ConnectionBox.ToolTip = "Подключение этой вкладки. У других вкладок — свои.";
            return;
        }

        // База и группа текстом не выводятся — только в подсказке подключения.
        var group = ConnectionUi.GroupOf(profile);
        ConnectionBox.ToolTip = $"{ConnectionStringFactory.DataSource(profile)} · {ConnectionUi.Target(profile)}"
                                + (group.Length > 0 ? $"{Environment.NewLine}Группа: {group}" : string.Empty);
    }

    private void CheckScript()
    {
        CheckParameters();
        UpdateHeader();
    }

    private void CheckParameters()
    {
        AnalyzeParameters();
        UpdatePreview();
    }

    private void AnalyzeParameters()
    {
        _checkTimer.Stop();
        if (_active is not { IsChain: false } doc)
            return;

        if (string.IsNullOrWhiteSpace(Editor.Text))
        {
            SetCheck("Напишите или откройте SQL.", "FgMutedBrush");
            _editorErrors?.Show(string.Empty);
            ShowParameters(doc, []);
            return;
        }

        var text = Editor.Text;
        var layout = ConditionalFragments.Find(text);
        var analysis = ReadOnlyValidator.Analyze(text);
        // Строки параметров — по полному тексту: выключенный параметр остаётся в списке, чтобы его можно было включить.
        if (analysis.Batches.Count > 0)
            ShowParameters(doc, ConditionalFragments.WithSwitches(analysis.Parameters, layout), layout);
        else
            // Текст не разбирается: панель всё равно должна показывать параметры этой вкладки, а не прежней.
            ShowParameters(doc, doc.ShownParameters);
        if (!layout.IsValid)
        {
            _editorErrors?.Show(text);
            SetCheck("✖ " + string.Join(Environment.NewLine, layout.Errors.Take(3)), "DangerBrush");
            return;
        }

        // Проверяем то, что уйдёт на сервер: без частей выключенных параметров.
        var off = Disabled(doc, layout);
        var profile = IsRegional ? null : SelectedConnection;
        var checkedText = off.Count == 0 ? text : layout.Apply(text, off);
        // Подчёркиваем то же, что проверяем: без частей выключенных параметров.
        _editorErrors?.Show(checkedText);
        var run = ReadOnlyValidator.Analyze(checkedText, AccessFor(profile));
        // Выключенные части из проверяемого текста уже убраны — запрет смотрим по исходному.
        if (run.IsAllowed && (run.ModifiesData || run.RollbackOnly)
            && DataEditingRules.Conflict(text, 0, text.Length) is { } conflict)
        {
            SetCheck("✖ " + conflict, "DangerBrush");
        }
        else if (run.IsAllowed)
        {
            var notCounted = off.Count > 0 ? $" Не учитываются: {string.Join(", ", off)}." : string.Empty;
            if (profile is { IsClusterLevel: true } && doc.Database.Length == 0 && DatabaseChoice.IsMissing(text))
                SetCheck("⚠ " + ConnectionUi.ClusterWarning, "WarnBrush");
            else if (run.RollbackOnly)
                SetCheck($"↺ Скрипт с BEGIN TRAN: всё будет откатано (изменяющих инструкций: {run.Changes.Count}). "
                         + "Перед запуском будет подтверждение." + notCounted, "WarnBrush");
            else if (run.ModifiesData)
                SetCheck($"⚠ Скрипт изменит данные (инструкций: {run.Changes.Count}). Перед запуском будет подтверждение."
                         + notCounted, "WarnBrush");
            else
                SetCheck("✔ Проверка «только чтение» пройдена." + notCounted, "SuccessBrush");
        }
        else
        {
            SetCheck("✖ " + (off.Count > 0 ? $"Без {string.Join(", ", off)}: " : string.Empty)
                     + string.Join(Environment.NewLine, run.Violations.Take(3)), "DangerBrush");
        }
    }

    /// <summary>Выключенные пользователем условные параметры вкладки.</summary>
    private static List<string> Disabled(QueryDocument doc, ConditionalLayout layout) =>
        doc.Rows.Values.Where(r => layout.IsOptional(r.Name) && !r.IsIncluded).Select(r => r.Name).ToList();

    private void SetCheck(string text, string brushKey)
    {
        CheckText.Text = text;
        CheckText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void ShowParameters(QueryDocument doc, IReadOnlyList<string> names, ConditionalLayout? layout = null)
    {
        doc.ShownParameters = names;
        foreach (var name in names)
        {
            // Без разметки (текст не разбирается) прежние отметки строк не трогаем.
            if (layout is not null && doc.Rows.TryGetValue(name, out var existing))
                existing.IsOptional = layout.IsOptional(name);
        }

        var shown = ParametersHost.Children.OfType<FrameworkElement>().ToList();
        var same = shown.Count == names.Count
                   && shown.Zip(names).All(x => doc.Rows.TryGetValue(x.Second, out var row) && ReferenceEquals(row.Element, x.First));
        if (!same)
        {
            ParametersHost.Children.Clear();
            foreach (var name in names)
            {
                if (!doc.Rows.TryGetValue(name, out var row))
                {
                    doc.Rows[name] = row = CreateRow(doc, name);
                    row.IsOptional = layout?.IsOptional(name) == true;
                }

                ParametersHost.Children.Add(row.Element);
            }
        }

        NoParametersText.Visibility = names.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Run_Click(object sender, RoutedEventArgs e) => await RunAsync();

    public async Task RunAsync()
    {
        if (_active is not { } doc)
            return;
        if (doc.IsChain)
        {
            await doc.Chain!.RunAsync();
            return;
        }

        if (doc.IsRunning)
            return;

        // Запуск оставляет вкладку: результаты не должны пропасть от щелчка по другому скрипту.
        Keep(doc);
        CheckScript();
        var selection = Editor.SelectionLength > 0;
        var sql = selection ? Editor.SelectedText : Editor.Text;
        var results = doc.Results;
        var regional = doc.Regional;
        var profile = regional ? null : App.Connections.GetAll().FirstOrDefault(p => p.Id == doc.ConnectionId);
        // База, выбранная во вкладке, заменяет базу подключения только для этого запуска.
        if (profile is not null && doc.Database.Length > 0)
            profile.Database = doc.Database;
        if (profile is null && !regional)
        {
            results.ShowFailure(App.Connections.GetAll().Count == 0
                ? "Сначала добавьте подключение (кнопка «Подключения…»)."
                : "Выберите подключение для этой вкладки.");
            return;
        }

        var original = sql;
        // Условные части выключенных параметров вырезаем до проверки: проверяется ровно то, что уйдёт на сервер.
        var layout = ConditionalFragments.Find(sql);
        if (!layout.IsValid)
        {
            results.ShowFailure("Скрипт не выполнен: ошибка в пометках условных параметров."
                                + Environment.NewLine + string.Join(Environment.NewLine, layout.Errors));
            return;
        }

        sql = layout.Apply(sql, Disabled(doc, layout));
        var analysis = ReadOnlyValidator.Analyze(sql, AccessFor(profile));
        if (!analysis.IsAllowed)
        {
            var check = CanEditData(profile) ? "проверку режима редактирования" : "проверку «только чтение»";
            QueryLog.Action($"«{TitleOf(doc)}»: запуск отклонён проверкой скрипта.");
            results.ShowFailure($"Скрипт не выполнен: он не прошёл {check}."
                        + Environment.NewLine + string.Join(Environment.NewLine, analysis.Violations)
                        + EditingHint(profile, sql));
            return;
        }

        // По исходному тексту и месту выделения: условность не должна теряться вместе с выключенной частью.
        if ((analysis.ModifiesData || analysis.RollbackOnly)
            && DataEditingRules.Conflict(Editor.Text, selection ? Editor.SelectionStart : 0, original.Length) is { } conflict)
        {
            QueryLog.Action($"«{TitleOf(doc)}»: изменение данных с параметрами отклонено.");
            results.ShowFailure("Скрипт не выполнен: " + conflict + ".");
            return;
        }

        if (!int.TryParse(MaxRowsBox.Text.Trim(), out var maxRows) || maxRows <= 0)
        {
            results.ShowFailure("Лимит строк должен быть положительным числом.");
            return;
        }

        if (profile is null)
        {
            await RunRegionsAsync(doc, sql, analysis, maxRows, selection);
            return;
        }

        var password = profile.AuthMode == DbAuthMode.SqlLogin ? App.Connections.LoadPassword(profile.Id) : null;
        if (profile.AuthMode == DbAuthMode.SqlLogin && password is null)
        {
            results.ShowFailure("Для этого подключения не сохранён пароль.");
            return;
        }

        var writes = analysis.ModifiesData;
        // Скрипт с BEGIN TRAN тоже подтверждается: пока он идёт, строки заблокированы.
        var editing = writes || analysis.RollbackOnly;
        if (editing && !ConfirmDataChanges(profile, analysis, selection))
        {
            QueryLog.Action($"«{TitleOf(doc)}»: изменение данных не подтверждено.");
            return;
        }

        var source = new CancellationTokenSource();
        var scriptId = doc.ScriptId;
        SetBusy(doc, source);
        results.Clear();
        results.StartProgress(selection ? "Выполняется выделенный фрагмент…" : "Выполняется…");
        doc.Failure = null;
        try
        {
            var request = new QueryRequest
            {
                ConnectionString = ConnectionStringFactory.Build(profile, password),
                Sql = sql,
                Parameters = analysis.Parameters
                    .Where(doc.Rows.ContainsKey)
                    .Select(name => doc.Rows[name].Value())
                    .ToList(),
                MaxRows = maxRows,
                CommandTimeoutSeconds = profile.CommandTimeoutSeconds,
                // Только после подтверждения выше.
                AllowDataChanges = editing
            };

            // Ни текст запроса, ни значения параметров в лог не пишем.
            QueryLog.Info($"Запрос: подключение «{profile.Name}».");
            var result = await Task.Run(() => QueryRunner.RunAsync(request, source.Token));
            ShowResult(results, result, selection);
            if (result.Error is not null)
                doc.Failure = (sql, AiErrorText.Safe(result.ErrorNumber, result.ErrorLine, result.Error, sql));
            if (result.Database is { } database)
                FollowUse(doc, profile.Id, database);
            if (scriptId is { } id)
                MarkRun(id);
            QueryLog.Info(result.Success
                ? $"Запрос выполнен за {ResultsPanel.Seconds(result.Elapsed)}."
                : $"Запрос завершился ошибкой за {ResultsPanel.Seconds(result.Elapsed)}.");
        }
        catch (OperationCanceledException)
        {
            results.ShowFailure("Выполнение отменено." + (writes ? " Изменения не зафиксированы." : string.Empty));
            QueryLog.Info("Запрос отменён.");
        }
        catch (Exception ex)
        {
            // Любой сбой запуска показываем в «Сообщениях», а не роняем приложение.
            results.ShowFailure(ex.Message + (writes ? Environment.NewLine + "Изменения не зафиксированы." : string.Empty));
            QueryLog.Warn("Запрос не выполнен.");
        }
        finally
        {
            SetBusy(doc, null);
            source.Dispose();
        }
    }

    /// <summary>Почему изменяющий скрипт не прошёл: режим выключен здесь или в настройках.</summary>
    private string EditingHint(DbConnectionProfile? profile, string sql)
    {
        if (CanEditData(profile))
            return string.Empty;
        var editing = ReadOnlyValidator.Analyze(sql, SqlAccess.DataChanges);
        if (!editing.IsAllowed || !editing.ModifiesData && !editing.RollbackOnly)
            return string.Empty;

        var reason = profile is null ? "Запуск по регионам — только чтение."
            : !App.Settings.Current.SqlDataEditingEnabled ? "Чтобы изменять данные, включите «Режим редактирования» (Настройки → SQL)."
            : profile.ReadOnlyIntent ? "Подключение читает с реплики — изменять данные через него нельзя."
            : "Чтобы изменять данные, отметьте у подключения «Разрешить изменения данных».";
        return Environment.NewLine + reason;
    }

    private bool ConfirmDataChanges(DbConnectionProfile profile, SqlAnalysis analysis, bool selection)
    {
        var dialog = new DataChangeDialog(profile, analysis.Changes, selection, analysis.RollbackOnly)
        {
            Owner = Window.GetWindow(this)
        };
        return dialog.ShowDialog() == true;
    }

    /// <summary>У каждой вкладки свой запуск: другие вкладки в это время можно править и запускать.</summary>
    private void SetBusy(QueryDocument doc, CancellationTokenSource? running)
    {
        doc.Running = running;
        if (doc == _active)
            ShowBusy(doc.IsRunning);
        RefreshChrome(doc);
    }

    private void ShowBusy(bool busy)
    {
        // «Отмена» стоит на месте «Выполнить» только на время запроса.
        RunButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        // Пока идёт запрос, подключение вкладки не меняем: иначе непонятно, откуда результаты.
        ConnectionBox.IsEnabled = !busy;
        RegionControls.IsEnabled = !busy;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        QueryLog.Action("Нажата «Отмена».");
        _active?.Running?.Cancel();
    }

    private static void ShowResult(ResultsPanel results, QueryResult result, bool selection)
    {
        var messages = new List<string>();
        if (result.Error is not null)
            messages.Add(result.Error);
        messages.AddRange(result.Messages);

        var changes = result.Outcome switch
        {
            ChangeOutcome.Committed => "Изменения зафиксированы, затронуто строк: "
                                       + (result.AffectedRows?.ToString() ?? "неизвестно"),
            // Откат по BEGIN TRAN — ожидаемый исход, поэтому число строк тоже показываем.
            ChangeOutcome.RolledBack when result is { RollbackOnly: true, Success: true } =>
                "Изменения откатаны (BEGIN TRAN), затрагивалось строк: " + (result.AffectedRows?.ToString() ?? "неизвестно"),
            ChangeOutcome.RolledBack => "Изменения откатаны",
            ChangeOutcome.Unknown => "⚠ НЕИЗВЕСТНО, зафиксированы ли изменения",
            _ => null
        };
        var tables = result.TableChanges
            .Select(c => $"Строка {c.Line}: {c.Operation} {c.Table} — строк: {c.Rows}"
                         + (c.Times > 1 ? $" (выполнений: {c.Times})" : string.Empty))
            .ToList();
        if (result.TableChangesNote is { } note)
            tables.Add(note);
        if (changes is not null)
            messages.InsertRange(0, tables.Prepend(changes + "."));

        var rows = result.ResultSets.Sum(s => s.Rows.Count);
        var summary = (result.Success ? "Выполнено" : "Ошибка — подробности в «Сообщениях»")
                      + (selection ? " (выделенный фрагмент)" : "")
                      + (changes is null ? "" : " · " + changes)
                      + TableSummary(result)
                      + $" · строк: {rows} · {ResultsPanel.Seconds(result.Elapsed)}"
                      + (result.ResultSets.Any(s => s.Truncated) ? " · показаны не все строки" : "");
        results.Show(
            result.ResultSets.Select((set, i) => ($"Результат {i + 1}", set)).ToList(),
            messages, summary,
            openMessages: !result.Success || changes is not null && result.ResultSets.Count == 0);
        if (result.Outcome == ChangeOutcome.Unknown)
            results.Warn(true);
    }

    /// <summary>Коротко в строке итога; когда инструкций много — только в «Сообщениях».</summary>
    private static string TableSummary(QueryResult result) => result.TableChanges.Count switch
    {
        0 => string.Empty,
        <= 3 => " (" + string.Join(", ", result.TableChanges.Select(c => $"{c.Operation} {c.Table}: {c.Rows}")) + ")",
        _ => " (по таблицам — в «Сообщениях»)"
    };

    private void Open_Click(object sender, RoutedEventArgs e) => OpenFile();

    /// <summary>Файл .sql открывается в новой вкладке как черновик.</summary>
    public void OpenFile()
    {
        var dialog = new OpenFileDialog { Filter = "SQL (*.sql)|*.sql|Все файлы (*.*)|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        try
        {
            var doc = CreateDraft(File.ReadAllText(dialog.FileName), Path.GetFileNameWithoutExtension(dialog.FileName));
            ActivateDocument(doc);
            QueryLog.Action($"Открыт файл {Path.GetFileName(dialog.FileName)}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Window.GetWindow(this), "Не удалось открыть файл: " + ex.Message, "Запросы",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Connections_Click(object sender, RoutedEventArgs e) => ShowConnections();

    public void ShowConnections() =>
        new ConnectionsWindow { Owner = Window.GetWindow(this) }.ShowDialog();
}

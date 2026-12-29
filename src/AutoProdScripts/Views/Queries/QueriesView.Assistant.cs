using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Sql;
using AutoProdScripts.Views.Assistant;

namespace AutoProdScripts.Views.Queries;

/// <summary>Панель чата с ИИ справа и то, что ей нужно от вкладок. Ни одно действие здесь запрос не запускает.</summary>
public partial class QueriesView : IAssistantHost
{
    private ChatViewModel? _chat;

    /// <summary>null — панель ещё не открывали.</summary>
    internal ChatViewModel? Chat => _chat;

    /// <summary>Открыть настройки на вкладке «ИИ».</summary>
    public event Action? AssistantSettingsRequested;

    public bool AssistantVisible => _explorerState.ChatVisible;

    private void InitializeAssistant()
    {
        Assistant.CloseRequested += ToggleAssistant;
        Assistant.SettingsRequested += () => AssistantSettingsRequested?.Invoke();
        Assistant.HistoryRequested += () => new AiHistoryWindow(App.Assistant) { Owner = Window.GetWindow(this) }.ShowDialog();
        LayoutAssistant();
        if (AssistantVisible)
            ShowAssistant();
    }

    /// <summary>Показать или скрыть чат (Ctrl+Shift+J, Вид → Панель ИИ).</summary>
    public void ToggleAssistant()
    {
        if (!_initialized)
            return;
        _explorerState.ChatVisible = !_explorerState.ChatVisible;
        LayoutAssistant();
        ScheduleExplorerSave();
        if (AssistantVisible)
        {
            ShowAssistant();
            Assistant.FocusInput();
        }
        else if (_active is { IsChain: false })
        {
            Editor.Focus();
        }
    }

    // Модель создаётся при первом показе: без панели ИИ не читает ни одного файла.
    private ChatViewModel ShowAssistant()
    {
        if (_chat is null)
        {
            _chat = new ChatViewModel(App.Assistant, this);
            Assistant.Attach(_chat);
            App.Assistant.Changed += _chat.Refresh;
            App.Connections.Changed += _chat.Refresh;
        }

        _chat.Refresh();
        return _chat;
    }

    private void LayoutAssistant()
    {
        var visible = AssistantVisible;
        var columns = RootGrid.ColumnDefinitions;
        columns[3].Width = new GridLength(visible ? 6 : 0);
        columns[4].MinWidth = visible ? 320 : 0;
        columns[4].Width = new GridLength(visible ? _explorerState.ChatWidth : 0);
        AssistantSplitter.Visibility = Assistant.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AssistantSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _explorerState.ChatWidth = RootGrid.ColumnDefinitions[4].ActualWidth;
        ScheduleExplorerSave();
    }

    // ---------- команды редактора ----------

    /// <summary>Пункты видны, только когда ИИ настроен.</summary>
    private void AddAssistantItems(ContextMenu menu)
    {
        var separator = new Separator();
        var ask = new MenuItem { Header = "Спросить ИИ", ToolTip = "Приложить выделенное или весь скрипт к сообщению. Само ничего не отправляется" };
        ask.Click += (_, _) => AskAssistant();
        var fix = new MenuItem { Header = "Исправить с ИИ", ToolTip = "Приложить скрипт и описание ошибки. Само ничего не отправляется" };
        fix.Click += (_, _) => FixWithAssistant();
        foreach (var item in new Control[] { separator, ask, fix })
            menu.Items.Add(item);
        menu.Opened += (_, _) =>
        {
            var visible = App.Assistant.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
            separator.Visibility = ask.Visibility = fix.Visibility = visible;
            if (visible == Visibility.Visible)
            {
                ask.IsEnabled = !string.IsNullOrWhiteSpace(Editor.Text);
                fix.IsEnabled = FindError() is not null;
            }
        };
    }

    internal void AskAssistant()
    {
        if (_active is { IsChain: false })
            OpenDraft(Editor.SelectionLength > 0 ? Editor.SelectedText : Editor.Text, null);
    }

    internal void FixWithAssistant()
    {
        if (FindError() is { } error)
            OpenDraft(error.Sql, $"Исправь ошибку в этом запросе: {error.Text}");
    }

    private void OpenDraft(string sql, string? text)
    {
        if (!AssistantVisible)
            ToggleAssistant();
        ShowAssistant().Attach(sql, text);
    }

    /// <summary>Ошибка последнего запуска или разбора. Текст — свой: сообщение сервера может содержать данные.</summary>
    private (string Sql, string Text)? FindError()
    {
        if (_active is not { IsChain: false } doc)
            return null;
        if (doc.Failure is { } failure)
            return failure;
        var sql = Editor.Text;
        return SqlSyntax.Check(sql).FirstOrDefault() is { } error ? (sql, AiErrorText.Safe(102, error.Line, error.Message, sql)) : null;
    }

    // ---------- для чата ----------

    (Guid ConnectionId, string? Database)? IAssistantHost.TabConnection =>
        _active is { IsChain: false, Regional: false, ConnectionId: { } id } doc ? (id, EffectiveDatabase(doc)) : null;

    bool IAssistantHost.CanInsert => _active is { IsChain: false };

    void IAssistantHost.OpenSql(PlaceholderScript script, Guid? connectionId, string? database)
    {
        var doc = CreateDraft(script.Sql, string.Empty);
        // Подключение — диалога; если его нет — без него, а не «как у соседней вкладки».
        (doc.Regional, doc.ConnectionId, doc.Database) = (false, null, string.Empty);
        if (connectionId is { } id && App.Connections.GetAll().Any(p => p.Id == id))
            SetConnection(doc, id, database);
        SetValues(doc, script.Values);
        ActivateDocument(doc);
        doc.Results.Summary = (doc.ConnectionId is null ? "Выберите подключение. " : string.Empty) + "Скрипт из чата не выполнялся: проверьте его.";
        QueryLog.Action("Скрипт из чата открыт в новой вкладке.");
    }

    void IAssistantHost.InsertSql(Func<IReadOnlyDictionary<string, string>, PlaceholderScript> build)
    {
        if (_active is not { IsChain: false } doc)
            return;
        var script = build(doc.Rows.Values.Where(r => !string.IsNullOrEmpty(r.Text))
            .ToDictionary(r => r.Name, r => r.Text!, StringComparer.OrdinalIgnoreCase));
        SetValues(doc, script.Values);
        // Одна замена — один шаг Ctrl+Z.
        var start = Editor.SelectionStart;
        Editor.Document.Replace(start, Editor.SelectionLength, script.Sql);
        Editor.Select(start + script.Sql.Length, 0);
        CheckScript();
        Editor.Focus();
        QueryLog.Action("Скрипт из чата вставлен в редактор.");
    }

    /// <summary>Настоящие значения меток — только в поля параметров: они не сохраняются ни с вкладкой, ни со скриптом.</summary>
    private void SetValues(QueryDocument doc, IReadOnlyList<PlaceholderValue> values)
    {
        foreach (var value in values)
        {
            if (!doc.Rows.TryGetValue(value.Name, out var row))
                doc.Rows[value.Name] = row = CreateRow(doc, value.Name);
            row.Describe(new ScriptParameter { Name = value.Name, Kind = value.Kind });
            if (value.Value is { } text)
                row.SetValue(text);
        }
    }

    bool IAssistantHost.AskConsent(ChatProviderProfile profile) =>
        new AiConsentWindow(profile) { Owner = Window.GetWindow(this) }.ShowDialog() == true;

    bool IAssistantHost.Ask(string question) =>
        MessageBox.Show(Window.GetWindow(this)!, question, "Чат с ИИ", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
}

using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading.Channels;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using Microsoft.Data.Sqlite;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Что чату нужно от остального приложения.</summary>
internal interface IAssistantHost
{
    /// <summary>Подключение и база активной вкладки; null — их нет.</summary>
    (Guid ConnectionId, string? Database)? TabConnection { get; }

    /// <summary>Есть вкладка скрипта, в которую можно вставить текст.</summary>
    bool CanInsert { get; }

    /// <summary>Новая вкладка. Значения — только в поля параметров.</summary>
    void OpenSql(PlaceholderScript script, Guid? connectionId, string? database);

    /// <param name="build">Получает занятые параметры вкладки с их значениями.</param>
    void InsertSql(Func<IReadOnlyDictionary<string, string>, PlaceholderScript> build);

    /// <summary>Первая отправка на адрес: показать, что уйдёт и что нет.</summary>
    bool AskConsent(ChatProviderProfile profile);

    bool Ask(string question);
}

/// <summary>
/// Состояние панели чата. Живёт в потоке окна; модель, база и история работают в фоне.
/// SQL из ответов само не выполняется: отсюда его можно только открыть, вставить или скопировать.
/// </summary>
internal sealed class ChatViewModel(AssistantServices services, IAssistantHost host) : Observable
{
    /// <summary>Ответ показывается порциями: перерисовка на каждое слово заняла бы окно целиком.</summary>
    private static readonly TimeSpan Batch = TimeSpan.FromMilliseconds(60);

    private ChatSession? _session;
    private ChatInfo? _chat;
    private PlaceholderMap _map = new();
    private CancellationTokenSource? _stop;
    private Guid? _provider;
    private string _model = string.Empty;
    private bool _withDatabase;
    private string? _connection;
    private string? _database;
    private string _input = string.Empty;
    private string? _sql;
    private bool _busy;
    private string? _approved;

    // ---------- что показывать ----------

    public ObservableCollection<ChatItem> Items { get; } = [];

    /// <summary>Сохранённые диалоги, последние — первыми.</summary>
    public IReadOnlyList<ChatInfo> Chats { get; private set; } = [];

    /// <summary>null — новый диалог, которого ещё нет в истории.</summary>
    public ChatInfo? Chat => _chat;

    public IReadOnlyList<ChatProviderProfile> Providers { get; private set; } = [];
    public ChatProviderProfile? Provider => Providers.FirstOrDefault(p => p.Id == _provider);
    public string Model => _model;
    public IReadOnlyList<string> Models => Provider is { } p ? p.UsedModels.Append(_model).Where(m => m.Length > 0).Distinct().ToList() : [];

    /// <summary>Почему чат ещё не работает; null — можно писать.</summary>
    public string? SetupText { get; private set; }

    /// <summary>Подключения и базы, разрешённые ИИ.</summary>
    public IReadOnlyList<string> Connections { get; private set; } = [];
    public IReadOnlyList<string> Databases { get; private set; } = [];
    public string? Connection => _connection;
    public string? Database => _database;
    public bool WithDatabase => _withDatabase;

    /// <summary>Подключение к базе выбирают до первого сообщения.</summary>
    public bool CanChooseDatabase => _session is null && !_busy;

    /// <summary>Диалог без базы переключить на базу нельзя.</summary>
    public bool CanSwitchMode => !_busy && (_session is null || _chat?.Database is not null);

    public string Input
    {
        get => _input;
        set
        {
            if (!Set(ref _input, value))
                return;
            // Правка отменяет согласие с прежними заменами.
            ClosePreview();
        }
    }

    /// <summary>SQL, приложенный из редактора или из ответа.</summary>
    public string? AttachedSql => _sql;

    public bool IsBusy => _busy;

    /// <summary>Сколько запросов займёт проверка, без которой этой модели нельзя открыть базу; null — проверка не нужна.</summary>
    public int? CheckRequests => _withDatabase && !_busy && Provider is { } provider && _model.Length > 0 && !IsAllowed(provider)
        ? services.Models.Probe.Estimate(provider, _model).Requests : null;

    /// <summary>Отсчёт до повтора, если сервис отказал по лимиту; пусто — ждать нечего.</summary>
    public string WaitingText { get; private set; } = string.Empty;

    /// <summary>Текст с заменами, который ждёт решения пользователя.</summary>
    public ChatPreview? Preview { get; private set; }

    public int? RemainingQueries { get; private set; }

    /// <summary>Куда и что уйдёт.</summary>
    public string Destination
    {
        get
        {
            if (Provider is not { } provider)
                return string.Empty;
            var what = _withDatabase ? "сообщение, история диалога, правила, структура базы и обезличенные ответы на запросы" : "сообщение, история диалога и правила";
            return $"Уйдёт на {HostOf(provider)}: {what}.";
        }
    }

    public static string HostOf(ChatProviderProfile provider) =>
        Uri.TryCreate(provider.Address, UriKind.Absolute, out var uri) ? uri.Authority : provider.Address;

    /// <summary>Поставить курсор в поле ввода.</summary>
    public event Action? InputRequested;

    // ---------- загрузка и выбор ----------

    /// <summary>Перечитать подключения, доступ и список диалогов.</summary>
    public void Refresh()
    {
        try
        {
            Providers = services.IsConfigured ? services.Models.Providers.GetAll() : [];
            SetupText = Providers.Count == 0
                ? "Чтобы начать, добавьте подключение к модели: облачный сервис с вашим ключом или Ollama на этом компьютере. Доступ к базам включается отдельно."
                : null;
            // Без моделей историю не открываем: файл не должен появляться сам.
            if (Providers.Count > 0)
            {
                Chats = services.Chats.GetAll();
                // Открытый диалог удалили в окне истории.
                if (!_busy && _chat is { } open && Chats.All(c => c.Id != open.Id))
                    Reset();
                if (_session is null && Provider is null)
                    SelectDefault();
                if (_model.Length == 0)
                    _model = Provider?.Model ?? string.Empty;
            }
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Providers = [];
            SetupText = ex is InvalidDataException ? ex.Message : "Файлы чата недоступны: возможно, их держит другая программа.";
        }

        LoadConnections();
        ShowRemaining();
        RaiseAll();
    }

    private void SelectDefault()
    {
        var last = Chats.FirstOrDefault(c => Providers.Any(p => p.Id == c.ProviderId));
        var provider = Providers.FirstOrDefault(p => p.Id == last?.ProviderId) ?? Providers[0];
        _provider = provider.Id;
        _model = last?.Model ?? provider.Model;
    }

    private void LoadConnections()
    {
        try
        {
            var access = services.Access.Load();
            Connections = access.ConnectionNames();
            Databases = _connection is not null && Connections.Contains(_connection) ? access.Connection(_connection).Rule.Databases : [];
        }
        catch (AiDeniedException)
        {
            (Connections, Databases) = ([], []);
        }

        // У открытого диалога выбор показывается, даже если доступ отозвали: отправка объяснит причину.
        if (_session is not null)
            return;
        if (_connection is not null && !Connections.Contains(_connection))
            (_connection, _database) = (null, null);
        if (_database is not null && !Databases.Contains(_database))
            _database = null;
        if (_connection is null)
            _withDatabase = false;
    }

    public void NewChat()
    {
        if (_busy)
            return;
        Reset();
        LoadConnections();
        RaiseAll();
        InputRequested?.Invoke();
    }

    private void Reset()
    {
        (_session, _chat, _map) = (null, null, new PlaceholderMap());
        Items.Clear();
        ClosePreview();
        RemainingQueries = null;
    }

    public void OpenChat(Guid id)
    {
        if (_busy || _chat?.Id == id)
            return;
        try
        {
            var session = services.Models.Chat.Open(id);
            var messages = services.Chats.Messages(id);
            _session = session;
            _map = session.Placeholders;
            _chat = services.Chats.Find(id);
            _provider = Providers.Any(p => p.Id == _chat?.ProviderId) ? _chat?.ProviderId : null;
            _model = _chat?.Model ?? string.Empty;
            _withDatabase = session.Mode == ChatMode.Database;
            _database = _chat?.Database;
            _connection = _chat?.ConnectionId is { } connection ? NameOf(connection) ?? "(недоступно)" : null;
            Items.Clear();
            foreach (var message in messages)
                Show(message);
        }
        catch (Exception ex) when (ex is ChatRefusedException || IsStorageError(ex))
        {
            Notice(ex is ChatRefusedException ? ex.Message : "Диалог не удалось открыть.", ChatNoticeKind.Error);
        }

        ClosePreview();
        LoadConnections();
        ShowRemaining();
        RaiseAll();
    }

    private string? NameOf(Guid connectionId)
    {
        try
        {
            var access = services.Access.Load();
            return access.ConnectionNames().FirstOrDefault(n => access.Connection(n).Profile.Id == connectionId);
        }
        catch (AiDeniedException)
        {
            return null;
        }
    }

    private void Show(ChatMessageRecord message)
    {
        if (message.Text.Length > 0)
            Items.Add(new ChatMessageItem(message.Author, message.Text));
        foreach (var call in message.Results)
        {
            var item = new ChatToolItem(call.Tool, call.Arguments);
            item.Finish(call.Result);
            Items.Add(item);
        }

        if (message.State == ChatMessageState.Stopped)
            Notice("Ответ остановлен.", ChatNoticeKind.Info);
        else if (message.State == ChatMessageState.Error)
            Notice("Ответ прерван ошибкой.", ChatNoticeKind.Warning);
    }

    public void DeleteChat()
    {
        if (_busy || _chat is not { } chat
            || !host.Ask($"Удалить диалог «{chat.Title}» вместе с сообщениями? Вернуть его нельзя. Записи о запросах к базе останутся в истории ИИ."))
            return;
        try
        {
            services.Chats.Delete(chat.Id);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Notice("Диалог не удалось удалить.", ChatNoticeKind.Error);
            return;
        }

        Chats = Chats.Where(c => c.Id != chat.Id).ToList();
        NewChat();
    }

    /// <summary>Выбрать подключение к модели и модель. В начатом диалоге новый сервис получит всю историю — об этом спрашиваем.</summary>
    public void SelectModel(Guid providerId, string model)
    {
        if (_busy || Providers.FirstOrDefault(p => p.Id == providerId) is not { } provider)
            return;
        model = model.Trim();
        if (model.Length == 0)
            model = provider.Model;
        if (_provider == providerId && _model == model)
        {
            RaiseModel();
            return;
        }

        if (_session is not null)
        {
            if (_provider != providerId && Items.Count > 0
                && !host.Ask($"Со следующим сообщением «{provider.Name}» ({HostOf(provider)}) получит всю историю этого диалога. Сменить модель?"))
            {
                RaiseModel();
                return;
            }

            try
            {
                services.Models.Chat.SetModel(_session, providerId, model);
            }
            catch (Exception ex) when (ex is ChatRefusedException || IsStorageError(ex))
            {
                Notice("Модель не удалось сменить.", ChatNoticeKind.Error);
                return;
            }
        }

        (_provider, _model) = (providerId, model);
        RaiseModel();
    }

    /// <summary>Список моделей с сервера; токены на это не тратятся.</summary>
    public async Task LoadModelsAsync()
    {
        if (Provider is not { } provider)
            return;
        try
        {
            var listed = await services.Models.Lists.GetAsync(provider.Id, refresh: false, CancellationToken.None);
            ListedModels = listed.Select(m => m.Id).ToList();
            Raise(nameof(ListedModels));
        }
        catch (Exception ex) when (ex is ProviderException or InvalidOperationException)
        {
            Notice(ex.Message, ChatNoticeKind.Warning);
        }
    }

    public IReadOnlyList<string> ListedModels { get; private set; } = [];

    public void SetWithDatabase(bool value)
    {
        if (CanSwitchMode)
        {
            _withDatabase = value && (_session is not null || Connections.Count > 0);
            if (_withDatabase && _connection is null)
                SelectConnection(Connections[0]);
            if (_session is not null)
                _session.Mode = _withDatabase ? ChatMode.Database : ChatMode.TextOnly;
            if (value && !_withDatabase)
                Notice("ИИ пока не разрешена ни одна база. Разрешите её в настройках: ИИ → Доступ к базам.", ChatNoticeKind.Warning);
        }

        RaiseAll();
    }

    public void SelectConnection(string? name)
    {
        if (!CanChooseDatabase || name is null || name == _connection)
            return;
        _connection = name;
        LoadConnections();
        _database = Databases.FirstOrDefault();
        RaiseAll();
    }

    public void SelectDatabase(string? name)
    {
        if (CanChooseDatabase && name is not null)
            _database = name;
        RaiseAll();
    }

    /// <summary>Взять подключение и базу активной вкладки — если ИИ разрешены обе.</summary>
    public void TakeFromTab()
    {
        if (!CanChooseDatabase)
            return;
        if (host.TabConnection is not { } tab)
        {
            Notice("У активной вкладки нет подключения.", ChatNoticeKind.Warning);
            return;
        }

        try
        {
            var access = services.Access.Load();
            var name = NameOf(tab.ConnectionId) ?? throw new AiDeniedException("Подключение этой вкладки не разрешено ИИ.");
            var database = access.Database(name, tab.Database ?? string.Empty).Database;
            (_connection, _withDatabase) = (name, true);
            LoadConnections();
            _database = database;
        }
        catch (AiDeniedException ex)
        {
            Notice(ex.Message + " Изменить это можно в настройках: ИИ → Доступ к базам.", ChatNoticeKind.Warning);
        }

        RaiseAll();
    }

    // ---------- черновик ----------

    /// <summary>Приложить SQL к следующему сообщению. Ничего не отправляет.</summary>
    /// <param name="text">Начало сообщения; набранное пользователем не затирается.</param>
    public void Attach(string sql, string? text = null)
    {
        _sql = string.IsNullOrWhiteSpace(sql) ? null : sql;
        if (text is not null)
            _input = string.IsNullOrWhiteSpace(_input) ? text : $"{_input.TrimEnd()}\n{text}";
        ClosePreview();
        Raise(nameof(Input));
        Raise(nameof(AttachedSql));
        InputRequested?.Invoke();
    }

    public void Detach()
    {
        _sql = null;
        ClosePreview();
        Raise(nameof(AttachedSql));
    }

    /// <summary>Показать, что уйдёт, ничего не отправляя.</summary>
    public void ShowPreview()
    {
        if (_busy || IsEmpty)
            return;
        Preview = ChatOrchestrator.Preview(Draft, _map);
        Raise(nameof(Preview));
    }

    public void ClosePreview()
    {
        _approved = null;
        if (Preview is null)
            return;
        Preview = null;
        Raise(nameof(Preview));
    }

    /// <summary>Отправить значение как есть. Обязательные виды (ИИН, телефон, почта, карта) вернуть нельзя.</summary>
    public void Restore(string label)
    {
        _map.Allow(label);
        ShowPreview();
    }

    /// <summary>Скрыть выделенный фрагмент во всём диалоге.</summary>
    public void Hide(string fragment)
    {
        try
        {
            _map.Hide(fragment.Trim());
        }
        catch (InvalidOperationException ex)
        {
            Notice(ex.Message, ChatNoticeKind.Warning);
            return;
        }

        ShowPreview();
    }

    private ChatDraft Draft => new(_input.Trim(), _sql);
    private bool IsEmpty => string.IsNullOrWhiteSpace(_input) && _sql is null;

    // ---------- отправка ----------

    /// <summary>Пользователь посмотрел замены и согласен.</summary>
    public Task SendPreviewAsync()
    {
        if (Preview?.Text is not { } text)
            return Task.CompletedTask;
        _approved = text;
        return SendAsync();
    }

    public async Task SendAsync()
    {
        if (_busy || IsEmpty || SetupText is not null)
            return;
        if (Provider is not { } provider || _model.Length == 0)
        {
            Notice("Выберите подключение и модель вверху панели.", ChatNoticeKind.Warning);
            return;
        }

        var draft = Draft;
        var preview = ChatOrchestrator.Preview(draft, _map);
        var raw = draft.Sql is null ? draft.Text : $"{draft.Text}\n```sql\n{draft.Sql}\n```";
        // Замены нужно увидеть до отправки; изменившийся с тех пор текст — увидеть снова.
        if (preview.Text is null || preview.Text != raw && preview.Text != _approved)
        {
            Preview = preview;
            Raise(nameof(Preview));
            return;
        }

        if (_withDatabase && !IsAllowed(provider))
        {
            Notice("С базой может работать только модель, прошедшая проверку. Нажмите «Проверить модель» внизу панели или переключитесь на «Только текст».",
                ChatNoticeKind.Warning);
            return;
        }

        if (!provider.HasConsent)
        {
            if (!host.AskConsent(provider))
                return;
            services.Models.Providers.GiveConsent(provider.Id);
            Providers = services.Models.Providers.GetAll();
        }

        await RunAsync(provider, draft);
    }

    private bool IsAllowed(ChatProviderProfile provider) => provider.AllowsDatabase(_model, services.Registry.Get(provider.Kind).Version);

    /// <summary>Короткая проверка выбранной модели. Только по нажатию: она расходует квоту ключа.</summary>
    public async Task CheckModelAsync()
    {
        if (CheckRequests is null || Provider is not { } provider)
            return;
        if (!provider.HasConsent)
        {
            if (!host.AskConsent(provider))
                return;
            services.Models.Providers.GiveConsent(provider.Id);
        }

        const string checking = "Проверяю модель…";
        _stop = new CancellationTokenSource();
        SetBusy(true);
        ShowWaiting(checking);
        try
        {
            var (probe, model, stop) = (services.Models.Probe, _model, _stop.Token);
            // Отсчёт приходит через очередь окна: после конца проверки он уже не нужен.
            var waiting = new Progress<ChatWaiting>(w =>
            {
                if (_busy)
                    ShowWaiting(w.Seconds > 0 ? w.Text : checking);
            });
            var result = await Task.Run(() => probe.RunAsync(provider.Id, model, waiting: waiting, cancellationToken: stop), stop);
            var item = result.Check.Items.First(i => i.Capability == ChatProviderProfile.DatabaseCheck);
            if (result.Stopped is { } reason)
                Notice("Проверка приостановлена, о самой модели это ничего не говорит. " + reason, ChatNoticeKind.Warning);
            else if (item.State == CapabilityState.Verified)
                Notice("Модель прошла проверку: можно работать с базой.", ChatNoticeKind.Info);
            else
                Notice("С базой эта модель работать не сможет. " + item.Reason, ChatNoticeKind.Error);
        }
        catch (OperationCanceledException)
        {
            Notice("Проверка остановлена.", ChatNoticeKind.Info);
        }
        catch (Exception ex) when (ex is ProviderException or ChatRefusedException or InvalidOperationException)
        {
            Notice(ex.Message, ChatNoticeKind.Error);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Notice("Результат проверки не удалось записать.", ChatNoticeKind.Error);
        }
        finally
        {
            _stop.Dispose();
            _stop = null;
            Providers = services.Models.Providers.GetAll();
            ShowWaiting(string.Empty);
            SetBusy(false);
        }
    }

    /// <summary>Остановить ответ и выполняющийся запрос к базе.</summary>
    public void Stop() => _stop?.Cancel();

    private async Task RunAsync(ChatProviderProfile provider, ChatDraft draft)
    {
        _stop = new CancellationTokenSource();
        SetBusy(true);
        var created = _session is null;
        var sent = false;
        ChatMessageItem? answer = null;
        try
        {
            if (_session is null)
            {
                var chat = services.Models.Chat;
                var (connection, database, model, map) = (_withDatabase ? _connection : null, _withDatabase ? _database : null, _model, _map);
                _session = await Task.Run(() =>
                {
                    var session = chat.Create(provider.Id, connection, database, map);
                    chat.SetModel(session, provider.Id, model);
                    return session;
                });
            }

            var tools = new Queue<ChatToolItem>();
            var events = Start(_session, draft, _stop.Token);
            while (await events.WaitToReadAsync())
            {
                var text = new StringBuilder();
                void Flush()
                {
                    if (text.Length == 0)
                        return;
                    if (answer is null)
                        Items.Add(answer = new ChatMessageItem(ChatAuthor.Assistant, string.Empty, streaming: true));
                    answer.Append(text.ToString());
                    text.Clear();
                }

                while (events.TryRead(out var item))
                {
                    if (item is ChatTextDelta delta)
                    {
                        text.Append(delta.Text);
                        continue;
                    }

                    Flush();
                    switch (item)
                    {
                        case ChatSent message:
                            sent = true;
                            Items.Add(new ChatMessageItem(ChatAuthor.User, message.Text));
                            MarkVisible(message.VisibleFrom);
                            ClearDraft();
                            break;
                        case ChatWaiting waiting:
                            ShowWaiting(waiting.Text);
                            break;
                        case ChatToolStarted started:
                            answer?.Complete();
                            answer = null;
                            var tool = new ChatToolItem(started.Tool, started.Arguments);
                            tools.Enqueue(tool);
                            Items.Add(tool);
                            break;
                        case ChatToolFinished finished:
                            if (tools.TryDequeue(out var done))
                                done.Finish(finished.Result);
                            ShowRemaining();
                            break;
                        case ChatFinished finished:
                            answer?.Complete(finished.Text.Length > 0 && finished.Reason != ChatOutcome.Limit ? finished.Text : null);
                            answer = null;
                            foreach (var left in tools)
                                left.Finish(null);
                            ShowOutcome(finished);
                            break;
                    }
                }

                Flush();
                await Task.Delay(Batch);
            }
        }
        catch (Exception ex) when (ex is ChatRefusedException or AiDeniedException)
        {
            Notice(ex.Message, ChatNoticeKind.Warning);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            Notice("История чата недоступна, поэтому сообщение не отправлено или ответ не сохранён.", ChatNoticeKind.Error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Без текста исключения: в нём могли бы оказаться данные.
            Notice("Непредвиденная ошибка чата.", ChatNoticeKind.Error);
            QueryLogError(ex);
        }
        finally
        {
            answer?.Complete();
            _stop.Dispose();
            _stop = null;
            ShowWaiting(string.Empty);
            Finish(created && !sent);
            SetBusy(false);
        }
    }

    private static void QueryLogError(Exception ex) => Queries.QueryLog.Warn($"Ошибка чата с ИИ: {ex.GetType().Name}.");

    private ChannelReader<ChatEvent> Start(ChatSession session, ChatDraft draft, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<ChatEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var chat = services.Models.Chat;
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in chat.SendAsync(session, draft, cancellationToken).ConfigureAwait(false))
                    channel.Writer.TryWrite(item);
                channel.Writer.Complete();
            }
            catch (Exception ex)
            {
                channel.Writer.Complete(ex);
            }
        }, CancellationToken.None);
        return channel.Reader;
    }

    private void ShowWaiting(string text)
    {
        WaitingText = text;
        Raise(nameof(WaitingText));
    }

    private void ShowOutcome(ChatFinished finished)
    {
        if (finished.Reason == ChatOutcome.Stopped)
            Notice("Ответ остановлен.", ChatNoticeKind.Info);
        else if (finished.Error is { } error)
            Notice(error, finished.Reason == ChatOutcome.Limit ? ChatNoticeKind.Warning : ChatNoticeKind.Error);
        // Сбросившуюся проверку модели панель должна увидеть.
        if (finished.ErrorKind == ProviderErrorKind.ToolFormat)
            Providers = services.Models.Providers.GetAll();
    }

    /// <param name="discard">Диалог создан, но сообщение не ушло: пустой не оставляем.</param>
    private void Finish(bool discard)
    {
        try
        {
            if (_session is { } session)
            {
                if (discard)
                {
                    services.Chats.Delete(session.Id);
                    _session = null;
                }

                _chat = _session is null ? null : services.Chats.Find(session.Id);
            }

            Chats = services.Chats.GetAll();
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            // Список обновится при следующем обращении; разговор на экране остаётся.
        }

        ShowRemaining();
    }

    private void ClearDraft()
    {
        _input = string.Empty;
        _sql = null;
        ClosePreview();
        Raise(nameof(Input));
        Raise(nameof(AttachedSql));
    }

    private void MarkVisible(int? from)
    {
        var questions = Items.OfType<ChatMessageItem>().Where(i => i.Author == ChatAuthor.User).ToList();
        foreach (var item in questions)
            item.IsFirstVisible = false;
        if (from is not { } number || _session is null)
            return;
        // Считаем с конца: на экране могут быть не все вопросы.
        var left = services.Chats.Messages(_session.Id).Count(m => m.Author == ChatAuthor.User && m.Number >= number);
        if (left > 0 && left <= questions.Count)
            questions[^left].IsFirstVisible = true;
    }

    private void ShowRemaining()
    {
        RemainingQueries = null;
        if (_withDatabase && _session is { } session)
        {
            try
            {
                RemainingQueries = services.Usage.RemainingQueries(new AiCallContext(AiCallSource.Chat, session.Id), services.Access.Load().Limits);
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                // Остаток — справка; отказ при исчерпании даёт сам сервис.
            }
        }

        Raise(nameof(RemainingQueries));
    }

    /// <summary>Сообщение приложения в разговоре; одинаковые подряд не повторяются.</summary>
    public void Notice(string text, ChatNoticeKind kind)
    {
        if (Items.LastOrDefault() is not ChatNoticeItem last || last.Text != text)
            Items.Add(new ChatNoticeItem(text, kind));
    }

    // ---------- действия с SQL из ответа ----------

    public bool CanInsert => host.CanInsert;

    public void OpenSql(string sql)
    {
        var script = PlaceholderSql.ToParameters(sql, _map);
        host.OpenSql(script, _chat?.ConnectionId, _chat?.Database);
        WarnUnknown(script);
    }

    public void InsertSql(string sql)
    {
        if (!host.CanInsert)
            return;
        PlaceholderScript? script = null;
        host.InsertSql(current => script = PlaceholderSql.ToParameters(sql, _map, current));
        if (script is not null)
            WarnUnknown(script);
    }

    private void WarnUnknown(PlaceholderScript script)
    {
        var unknown = script.Values.Where(v => v.Value is null).Select(v => v.Name).ToList();
        if (unknown.Count > 0)
            Notice($"Значения меток не сохраняются между запусками. Введите сами: {string.Join(", ", unknown)}.", ChatNoticeKind.Info);
    }

    // ---------- служебное ----------

    private void SetBusy(bool busy)
    {
        _busy = busy;
        RaiseAll();
    }

    private void RaiseModel()
    {
        ListedModels = [];
        foreach (var name in new[] { nameof(Provider), nameof(Model), nameof(Models), nameof(Destination) })
            Raise(name);
    }

    private void RaiseAll() => Raise(string.Empty);

    private static bool IsStorageError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or SqliteException or InvalidOperationException;
}

using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Подключения к моделям. Сохранённые ключ и значения заголовков не показываются — их можно только заменить или удалить.</summary>
public partial class AiProvidersEditor : UserControl
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly (ChatCapability Capability, string Title)[] Capabilities =
    [
        (ChatCapability.Answer, "Отвечает"),
        (ChatCapability.SystemRules, "Соблюдает правила"),
        (ChatCapability.Streaming, "Присылает ответ по частям"),
        (ChatCapability.ToolCall, "Вызывает инструмент"),
        (ChatCapability.ToolChain, "Цепочка из трёх вызовов"),
        (ChatCapability.ToolChainStreaming, "Цепочка с ответом по частям"),
        (ChatCapability.ToolChainLongContext, "Работа с базой: цепочка с длинными правилами"),
        (ChatCapability.Cancellation, "Останавливается"),
        (ChatCapability.StructuredOutput, "Ответ по схеме"),
        (ChatCapability.ParallelCalls, "Несколько вызовов сразу")
    ];

    private AssistantServices? _services;
    private ChatProviderProfile? _current;
    private string _baseline = string.Empty;
    private bool _loading;
    private CancellationTokenSource? _work;

    public AiProvidersEditor()
    {
        InitializeComponent();
        ApiBox.ItemsSource = new[] { "Chat Completions", "Responses" };
        Unloaded += (_, _) => _work?.Cancel();
    }

    /// <summary>Вопрос «да/нет»; в тестах заменяется.</summary>
    internal Func<string, bool> Ask { get; set; } = question =>
        MessageBox.Show(question, "Подключение к модели", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    /// <summary>Согласие на отправку сообщений: проверка возможностей тоже обращается к модели.</summary>
    internal Func<ChatProviderProfile, bool> AskConsent { get; set; }
        = profile => new AiConsentWindow(profile) { Owner = Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault() }.ShowDialog() == true;

    internal void Load(AssistantServices services)
    {
        _services = services;
        ReloadList(null);
    }

    private ChatProviderStore Store => _services!.Models.Providers;

    private void ReloadList(Guid? select)
    {
        try
        {
            var items = _services!.IsConfigured ? Store.GetAll() : [];
            BrokenPanel.Visibility = Visibility.Collapsed;
            Body.IsEnabled = true;
            _loading = true;
            List.Items.Clear();
            foreach (var item in items)
                List.Items.Add(new ListBoxItem { Content = item.Name, Tag = item.Id, ToolTip = item.Address });
            List.SelectedItem = List.Items.OfType<ListBoxItem>().FirstOrDefault(i => Equals(i.Tag, select)) ?? List.Items.OfType<ListBoxItem>().FirstOrDefault();
            _loading = false;
            Show((List.SelectedItem as ListBoxItem)?.Tag is Guid id ? Store.Find(id) : null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // Нечитаемый файл сам не перезаписывается: сначала решение пользователя.
            BrokenText.Text = ex is InvalidDataException ? ex.Message : "Файл подключений к моделям сейчас недоступен.";
            BrokenPanel.Visibility = Visibility.Visible;
            Body.IsEnabled = false;
            Show(null);
        }
    }

    private void SetAside_Click(object sender, RoutedEventArgs e)
    {
        if (!Ask("Список моделей начнётся заново, а прежний файл останется рядом с пометкой broken. Продолжить?"))
            return;
        try
        {
            _services!.SetAsideProviders();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            BrokenText.Text = "Файл не удалось переименовать: возможно, его держит другая программа.";
            return;
        }

        ReloadList(null);
    }

    // ---------- форма ----------

    private void Show(ChatProviderProfile? profile)
    {
        _current = profile;
        Form.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = profile is null ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = string.Empty;
        if (profile is null)
        {
            _baseline = Snapshot();
            return;
        }

        NameBox.Text = profile.Name;
        AddressBox.Text = profile.Address;
        // Протокол выбирают только у адресов с API OpenAI.
        ApiLabel.Visibility = ApiBox.Visibility = profile.Kind == OpenAiCompatibleProvider.KindName ? Visibility.Visible : Visibility.Collapsed;
        ApiBox.SelectedIndex = profile.Api == ChatApi.Responses ? 1 : 0;
        KeyBox.Clear();
        HeadersBox.Clear();
        ModelBox.ItemsSource = profile.UsedModels.ToList();
        ModelBox.Text = profile.Model;
        ContextBox.Text = profile.ContextSize?.ToString() ?? string.Empty;
        ParametersBox.Text = profile.Parameters.Count == 0 ? string.Empty : profile.Parameters.ToJsonString(Json);
        ShowSecret(profile);
        ShowChecks(profile);
        ShowBusy(false);
        _baseline = Snapshot();
    }

    private void ShowSecret(ChatProviderProfile profile)
    {
        IReadOnlyList<string> headers = [];
        var hasKey = false;
        var broken = false;
        try
        {
            var secret = Store.LoadSecret(profile);
            hasKey = !string.IsNullOrEmpty(secret.ApiKey);
            headers = secret.Headers.Keys.ToList();
        }
        catch (InvalidOperationException)
        {
            broken = true;
        }

        KeyHint.Text = broken ? "Сохранённый ключ не найден. Введите его заново."
            : hasKey ? "Ключ сохранён в Windows Credential Manager и здесь не показывается. Введите новый, чтобы заменить."
            : "Ключа нет. Введённый сохранится в Windows Credential Manager.";
        HeadersHint.Text = "По одному в строке: «Имя: значение». Хранятся вместе с ключом. "
                           + (headers.Count > 0 ? $"Сохранены: {string.Join(", ", headers)}; значения не показываются, введённые здесь заменят все." : "Обычно не нужны.");
        DeleteKeyButton.IsEnabled = broken || hasKey || headers.Count > 0;
    }

    private string Snapshot() => _current is null ? string.Empty
        : string.Join('\n', _current.Id, NameBox.Text, AddressBox.Text, ApiBox.SelectedIndex, KeyBox.Password, HeadersBox.Text, ModelBox.Text, ContextBox.Text, ParametersBox.Text);

    public bool ConfirmDiscard() => Snapshot() == _baseline || Ask("Изменения подключения к модели не сохранены. Отбросить их?");

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || (List.SelectedItem as ListBoxItem)?.Tag is not Guid id || id == _current?.Id)
            return;
        if (_work is not null || !ConfirmDiscard())
        {
            _loading = true;
            List.SelectedItem = List.Items.OfType<ListBoxItem>().FirstOrDefault(i => Equals(i.Tag, _current?.Id));
            _loading = false;
            return;
        }

        Show(Store.Find(id));
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = AddButton };
        foreach (var preset in ProviderPreset.All)
        {
            var item = new MenuItem { Header = preset.Id == "custom" ? "Свой адрес (совместимый с OpenAI)" : preset.Name };
            item.Click += (_, _) => AddFrom(preset);
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    internal void AddFrom(ProviderPreset preset)
    {
        if (_work is not null || !ConfirmDiscard())
            return;
        var profile = preset.CreateProfile();
        var names = Store.GetAll().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; names.Contains(profile.Name); i++)
            profile.Name = $"{preset.Name} {i}";
        _loading = true;
        List.SelectedItem = null;
        _loading = false;
        Show(profile);
        if (preset.NeedsKey)
            KeyHint.Text = "Этому сервису нужен ключ. Он сохранится в Windows Credential Manager.";
        StatusText.Text = "Новое подключение: заполните и сохраните.";
        // Ещё не сохранено, даже если ничего не меняли.
        _baseline = string.Empty;
    }

    // ---------- сохранение ----------

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    internal bool Save()
    {
        if (_current is null)
            return false;
        try
        {
            var profile = Collect(_current);
            var saved = Store.Save(profile, Secret(profile));
            QueryLog("Подключение к модели сохранено.");
            _services!.NotifyChanged();
            ReloadList(saved.Id);
            StatusText.Text = "Сохранено.";
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            StatusText.Text = ex is InvalidOperationException ? ex.Message : "Файл подключений к моделям записать не удалось.";
            return false;
        }
    }

    private ChatProviderProfile Collect(ChatProviderProfile source)
    {
        var profile = source.Clone();
        profile.Name = NameBox.Text;
        profile.Address = AddressBox.Text;
        profile.Api = ApiBox.SelectedIndex == 1 ? ChatApi.Responses : ChatApi.ChatCompletions;
        profile.Model = ModelBox.Text;
        profile.ContextSize = ContextBox.Text.Trim() is { Length: > 0 } size
            ? int.TryParse(size.Replace(" ", string.Empty), out var number) ? number : throw new InvalidOperationException("Размер контекста — целое число.")
            : null;
        try
        {
            profile.Parameters = ParametersBox.Text.Trim() is { Length: > 0 } text
                ? JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException("Параметры запроса — объект JSON в фигурных скобках.")
                : new JsonObject();
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Параметры запроса — неверный JSON.");
        }

        return profile;
    }

    /// <returns>null — секрет не меняется.</returns>
    private ProviderSecret? Secret(ChatProviderProfile profile)
    {
        var headers = new Dictionary<string, string>();
        foreach (var line in HeadersBox.Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new InvalidOperationException("Заголовок записывается так: «Имя: значение».");
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        var key = KeyBox.Password.Trim();
        if (key.Length == 0 && headers.Count == 0)
            return null;
        // Прежний секрет действует только для прежнего адреса: на новый сервер он не переносится.
        var old = ProviderSecret.None;
        if (Store.Find(profile.Id) is { } saved && saved.Address == ChatProviderProfile.NormalizeAddress(profile.Address))
        {
            try
            {
                old = Store.LoadSecret(saved);
            }
            catch (InvalidOperationException)
            {
                // Прежний потерян: останется только введённое.
            }
        }

        return new ProviderSecret { ApiKey = key.Length > 0 ? key : old.ApiKey, Headers = headers.Count > 0 ? headers : old.Headers };
    }

    private void DeleteKey_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || Store.Find(_current.Id) is not { } saved || !Ask($"Удалить сохранённые ключ и заголовки подключения «{saved.Name}»?"))
            return;
        Store.Save(saved, ProviderSecret.None);
        _services!.NotifyChanged();
        ReloadList(saved.Id);
        StatusText.Text = "Ключ и заголовки удалены.";
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null || !Ask($"Удалить подключение «{_current.Name}» вместе с ключом? Диалоги останутся."))
            return;
        Store.Delete(_current.Id);
        _baseline = string.Empty;
        _current = null;
        _services!.NotifyChanged();
        ReloadList(null);
    }

    // ---------- проверки ----------

    private async void Models_Click(object sender, RoutedEventArgs e) => await ListModelsAsync();

    private async void Test_Click(object sender, RoutedEventArgs e) => await ListModelsAsync();

    /// <summary>Проверка соединения — это список моделей: сервер отвечает на него бесплатно.</summary>
    internal async Task ListModelsAsync()
    {
        if (!SaveBefore())
            return;
        var profile = _current!;
        await WorkAsync("Обращаюсь к серверу…", async stop =>
        {
            var models = await _services!.Models.Lists.GetAsync(profile.Id, refresh: true, stop);
            var model = ModelBox.Text;
            ModelBox.ItemsSource = models.Select(m => m.Id).Union(profile.UsedModels).Order(StringComparer.OrdinalIgnoreCase).ToList();
            ModelBox.Text = model;
            var listed = models.FirstOrDefault(m => m.Id == model);
            return $"Соединение работает. Моделей: {models.Count}."
                   + (model.Length > 0 && listed is null ? $" Модели «{model}» в списке нет." : string.Empty)
                   + (listed?.ContextSize is { } size ? $" Контекст «{model}»: {size:N0}." : string.Empty);
        });
    }

    private async void Probe_Click(object sender, RoutedEventArgs e) => await ProbeAsync();

    private async void FullProbe_Click(object sender, RoutedEventArgs e) => await ProbeAsync(ProbeScope.Full);

    internal async Task ProbeAsync(ProbeScope scope = ProbeScope.Database)
    {
        if (!SaveBefore())
            return;
        var profile = _current!;
        if (profile.Model.Length == 0)
        {
            StatusText.Text = "Укажите модель.";
            return;
        }

        var estimate = _services!.Models.Probe.Estimate(profile, profile.Model, scope);
        if (!Ask($"{(estimate.Resumed ? "Часть уже проверена. Модели" : "Проверка отправит модели")} «{profile.Model}» "
                 + $"{(estimate.Resumed ? "уйдёт ещё" : "примерно")} {estimate.Requests} запросов, около {Math.Max(1, estimate.Tokens / 1_000)} тыс. токенов без ответов "
                 + "(больше, если модель будет ошибаться). Они расходуют токены или квоту вашего ключа. "
                 + "Если сервис ограничивает число запросов в минуту, проверка сама подождёт и может занять несколько минут. "
                 + "Базы данных в проверке не участвуют. Начать?"))
            return;
        if (!profile.HasConsent)
        {
            if (!AskConsent(profile))
                return;
            Store.GiveConsent(profile.Id);
        }

        ShowRows($"Проверка модели «{profile.Model}»", []);
        var items = new List<CapabilityCheck>();
        const string checking = "Проверяю возможности…";
        await WorkAsync(checking, async stop =>
        {
            var progress = new Progress<CapabilityCheck>(item =>
            {
                items.Add(item);
                ShowRows($"Проверка модели «{profile.Model}»", items);
            });
            var waiting = new Progress<ChatWaiting>(w => StatusText.Text = w.Seconds > 0 ? w.Text + "." : checking);
            var result = await Task.Run(() => _services!.Models.Probe.RunAsync(profile.Id, profile.Model, scope, progress, waiting, stop), stop);
            if (result.Stopped is { } reason)
            {
                return "Проверка приостановлена, о самой модели это ничего не говорит. " + reason
                       + (scope == ProbeScope.Full ? " Пройденное сохранено: нажмите «Полная проверка» ещё раз, и она продолжится с этого места."
                           : " Нажмите «Проверить возможности модели» ещё раз позже.");
            }

            var saved = Store.Find(profile.Id)!;
            return saved.AllowsDatabase(saved.Model, Version(saved))
                ? "Готово: модель можно использовать с доступом к базе."
                : "Готово. С доступом к базе эта модель работать не сможет: не пройдена цепочка вызовов. Режим «Только текст» доступен. "
                  + result.Check.Items.FirstOrDefault(i => i.Capability == ChatProviderProfile.DatabaseCheck)?.Reason;
        }, scope == ProbeScope.Full ? "Остановлено. Пройденные проверки сохранены." : "Остановлено.");
        _services!.NotifyChanged();
        if (_current?.Id == profile.Id && Store.Find(profile.Id) is { } current)
        {
            _current = current;
            ShowChecks(current);
        }
    }

    /// <summary>Проверяется то, что сохранено: иначе результат относился бы к другим настройкам.</summary>
    private bool SaveBefore() => _work is null && _current is not null && (Snapshot() == _baseline || Save());

    private async Task WorkAsync(string status, Func<CancellationToken, Task<string>> work, string stopped = "Остановлено.")
    {
        _work = new CancellationTokenSource();
        ShowBusy(true);
        StatusText.Text = status;
        try
        {
            StatusText.Text = await work(_work.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = stopped;
        }
        catch (Exception ex) when (ex is ProviderException or ChatRefusedException or InvalidOperationException)
        {
            StatusText.Text = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = "Результат не удалось записать.";
        }
        finally
        {
            _work.Dispose();
            _work = null;
            ShowBusy(false);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => _work?.Cancel();

    private void ShowBusy(bool busy)
    {
        SaveButton.IsEnabled = TestButton.IsEnabled = ProbeButton.IsEnabled = FullProbeButton.IsEnabled = ModelsButton.IsEnabled = DeleteButton.IsEnabled = AddButton.IsEnabled = !busy;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private string Version(ChatProviderProfile profile) => _services!.Registry.Get(profile.Kind).Version;

    private void ShowChecks(ChatProviderProfile profile)
    {
        if (profile.Model.Length == 0)
        {
            ShowRows(string.Empty, []);
            return;
        }

        if (profile.CheckOf(profile.Model, Version(profile)) is { } check)
        {
            ShowRows($"Возможности модели «{profile.Model}»" + (check.IsUnfinished ? ": полная проверка не закончена, её можно продолжить" : string.Empty), check.Items);
            return;
        }

        var stale = profile.Checks.Any(c => c.Model == profile.Model);
        ShowRows($"Возможности модели «{profile.Model}» не проверены" + (stale ? ": настройки с прошлой проверки изменились" : string.Empty)
                 + ". Без проверки доступен только режим «Только текст»."
                 + (ChatProviderProbe.ToolSupport(profile, profile.Model, Version(profile), null) == CapabilityState.Documented
                     ? " По документации сервис умеет вызывать инструменты, но это зависит от модели." : string.Empty), []);
    }

    private void ShowRows(string title, IReadOnlyList<CapabilityCheck> items)
    {
        ChecksTitle.Text = title;
        ChecksGrid.Children.Clear();
        ChecksGrid.RowDefinitions.Clear();
        ChecksGrid.ColumnDefinitions.Clear();
        if (items.Count == 0)
            return;
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) })
            ChecksGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });

        void Row(params (string Text, string Brush)[] cells)
        {
            ChecksGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var i = 0; i < cells.Length; i++)
            {
                var cell = new TextBlock { Text = cells[i].Text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 16, 3) };
                cell.SetResourceReference(TextBlock.ForegroundProperty, cells[i].Brush);
                Grid.SetRow(cell, ChecksGrid.RowDefinitions.Count - 1);
                Grid.SetColumn(cell, i);
                ChecksGrid.Children.Add(cell);
            }
        }

        Row(("Возможность", "FgMutedBrush"), ("Итог", "FgMutedBrush"), ("Откуда известно", "FgMutedBrush"), ("Когда", "FgMutedBrush"), ("Причина", "FgMutedBrush"));
        foreach (var item in items)
        {
            var failed = item.State == CapabilityState.Failed;
            Row((Capabilities.First(c => c.Capability == item.Capability).Title, "FgBrush"),
                item.State == CapabilityState.NotChecked ? ("не проверено", "FgMutedBrush") : (failed ? "нет" : "да", failed ? "DangerBrush" : "SuccessBrush"),
                (item.State switch
                {
                    CapabilityState.Declared => "сообщил сервер",
                    CapabilityState.Documented => "документация",
                    CapabilityState.NotChecked => string.Empty,
                    _ => "проверено здесь"
                }, "FgMutedBrush"),
                (item.At.LocalDateTime.ToString("dd.MM.yyyy HH:mm"), "FgMutedBrush"),
                (item.Reason ?? string.Empty, "FgMutedBrush"));
        }
    }

    private static void QueryLog(string text) => Queries.QueryLog.Action(text);
}

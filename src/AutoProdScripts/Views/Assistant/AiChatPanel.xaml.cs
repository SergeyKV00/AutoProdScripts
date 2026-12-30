using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Views.Assistant;

/// <summary>Панель чата. Только показывает <see cref="ChatViewModel"/>.</summary>
public partial class AiChatPanel : UserControl
{
    /// <summary>Сколько последних строк разговора рисуется сразу; остальные — по кнопке.</summary>
    internal const int Page = 60;

    private ChatViewModel? _model;
    private SqlActions? _actions;
    private int _first;
    private bool _showing;
    private bool _atEnd = true;

    public AiChatPanel() => InitializeComponent();

    public event Action? CloseRequested;
    public event Action? SettingsRequested;
    public event Action? HistoryRequested;

    internal void Attach(ChatViewModel model)
    {
        _model = model;
        _actions = new SqlActions(model.OpenSql, model.InsertSql, sql => model.Attach(sql, "Доработай этот запрос: "), () => model.CanInsert);
        model.PropertyChanged += (_, _) => ShowState();
        model.Items.CollectionChanged += Items_Changed;
        model.InputRequested += FocusInput;
        Rebuild();
        ShowState();
    }

    public void FocusInput()
    {
        InputBox.CaretIndex = InputBox.Text.Length;
        InputBox.Focus();
    }

    // ---------- состояние ----------

    private void ShowState()
    {
        if (_model is not { } model || _showing)
            return;
        _showing = true;
        try
        {
            var ready = model.SetupText is null;
            SetupPanel.Visibility = Shown(!ready);
            HeaderPanel.Visibility = InputPanel.Visibility = Scroll.Visibility = Shown(ready);
            SetupText.Text = model.SetupText;

            Fill(ChatBox, [("Новый диалог", null), .. model.Chats.Select(c => ($"{c.Title}  ·  {c.UpdatedAt.LocalDateTime:dd.MM HH:mm}", (object?)c.Id))], model.Chat?.Id);
            Fill(ProviderBox, model.Providers.Select(p => (p.Name, (object?)p.Id)), model.Provider?.Id);
            Fill(ModelBox, model.Models.Concat(model.ListedModels).Distinct().Select(m => (m, (object?)m)), model.Model);
            if (ModelBox.Text != model.Model && !ModelBox.IsKeyboardFocusWithin)
                ModelBox.Text = model.Model;
            Fill(ConnectionBox, Choices(model.Connections, model.Connection), model.Connection);
            Fill(DatabaseBox, Choices(model.Databases, model.Database), model.Database);

            var idle = !model.IsBusy;
            ChatBox.IsEnabled = NewButton.IsEnabled = ProviderBox.IsEnabled = ModelBox.IsEnabled = idle;
            DeleteButton.IsEnabled = idle && model.Chat is not null;
            TextOnlyButton.IsChecked = !model.WithDatabase;
            DatabaseButton.IsChecked = model.WithDatabase;
            TextOnlyButton.IsEnabled = DatabaseButton.IsEnabled = model.CanSwitchMode;
            DatabasePanel.Visibility = Shown(model.WithDatabase);
            ConnectionBox.IsEnabled = DatabaseBox.IsEnabled = model.CanChooseDatabase;
            TakeButton.Visibility = Shown(model.CanChooseDatabase);

            if (InputBox.Text != model.Input)
            {
                InputBox.Text = model.Input;
                InputBox.CaretIndex = InputBox.Text.Length;
            }

            SqlPanel.Visibility = Shown(model.AttachedSql is not null);
            if (model.AttachedSql is { } sql)
            {
                SqlText.Text = $"Приложен SQL, строк: {sql.Count(c => c == '\n') + 1}";
                SqlText.ToolTip = sql.Length > 2000 ? sql[..2000] + "…" : sql;
            }

            CheckPanel.Visibility = Shown(model.CheckRequests is not null);
            CheckText.Text = $"Чтобы работать с базой, модель должна пройти короткую проверку: около {model.CheckRequests} запросов за счёт вашего ключа. База в ней не участвует.";
            SendButton.Visibility = Shown(idle);
            StopButton.Visibility = Shown(!idle);
            PreviewButton.IsEnabled = idle;
            WaitingText.Visibility = Shown(model.WaitingText.Length > 0);
            WaitingText.Text = model.WaitingText;
            DestinationText.Text = model.Destination;
            RemainingText.Visibility = Shown(model.RemainingQueries is not null);
            RemainingText.Text = $"Осталось запросов к базе в этом диалоге: {model.RemainingQueries}";
            ShowPreview(model);
        }
        finally
        {
            _showing = false;
        }
    }

    private void ShowPreview(ChatViewModel model)
    {
        PreviewPanel.Visibility = Shown(model.Preview is not null);
        if (model.Preview is not { } preview)
            return;
        var blocked = preview.Text is null;
        PreviewTitle.Text = blocked ? preview.Blocked
            : preview.Replacements.Count > 0 ? "Личные данные заменены метками. Модель получит этот текст:"
            : "Модель получит этот текст без изменений:";
        PreviewBox.Text = preview.Text ?? string.Empty;
        PreviewBox.Visibility = PreviewSendButton.Visibility = HideButton.Visibility = Shown(!blocked);
        ReplacementsPanel.Children.Clear();
        foreach (var item in preview.Replacements.DistinctBy(r => r.Label))
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var button = new Button { Content = "Вернуть", Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(6, 0, 0, 0), IsEnabled = item.CanRestore };
            button.SetResourceReference(StyleProperty, "ToolbarButton");
            button.ToolTip = item.CanRestore ? "Отправить это значение как есть" : "ИИН, телефон, почта и номер карты скрываются всегда";
            ToolTipService.SetShowOnDisabled(button, true);
            AutomationProperties.SetName(button, $"Вернуть {item.Label}");
            button.Click += (_, _) => model.Restore(item.Label);
            DockPanel.SetDock(button, Dock.Right);
            row.Children.Add(button);
            row.Children.Add(Text($"{item.Label} — {item.Original}", "FgBrush"));
            ReplacementsPanel.Children.Add(row);
        }
    }

    private static Visibility Shown(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Выбранное показывается, даже если доступ к нему уже отозвали.</summary>
    private static IEnumerable<(string, object?)> Choices(IReadOnlyList<string> items, string? selected) =>
        (selected is null || items.Contains(selected) ? items : items.Append(selected)).Select(i => (i, (object?)i));

    private static void Fill(ComboBox box, IEnumerable<(string Text, object? Tag)> items, object? selected)
    {
        var list = items.ToList();
        var old = box.Items.OfType<ComboBoxItem>().ToList();
        // Открытый список не пересобираем без нужды: он бы закрылся.
        if (!old.Select(i => ((string)i.Content, (object?)i.Tag)).SequenceEqual(list.Select(i => (i.Text, i.Tag))))
        {
            box.Items.Clear();
            foreach (var (text, tag) in list)
                box.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
        }

        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, selected));
    }

    // ---------- разговор ----------

    private void Items_Changed(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add)
        {
            Rebuild();
            return;
        }

        foreach (ChatItem item in e.NewItems!)
            ItemsPanel.Children.Add(View(item));
        if (_atEnd)
            Scroll.ScrollToEnd();
    }

    private void Rebuild()
    {
        ItemsPanel.Children.Clear();
        _first = Math.Max(0, _model!.Items.Count - Page);
        foreach (var item in _model.Items.Skip(_first))
            ItemsPanel.Children.Add(View(item));
        EarlierButton.Visibility = Shown(_first > 0);
        _atEnd = true;
        Scroll.ScrollToEnd();
    }

    private void Earlier_Click(object sender, RoutedEventArgs e)
    {
        var from = Math.Max(0, _first - Page);
        var added = _model!.Items.Skip(from).Take(_first - from).Select(View).ToList();
        var height = Scroll.ExtentHeight;
        for (var i = 0; i < added.Count; i++)
            ItemsPanel.Children.Insert(i, added[i]);
        _first = from;
        EarlierButton.Visibility = Shown(_first > 0);
        // Место, где читали, остаётся на экране.
        Scroll.UpdateLayout();
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset + Scroll.ExtentHeight - height);
    }

    private FrameworkElement View(ChatItem item) => item switch
    {
        ChatMessageItem message => MessageView(message),
        ChatToolItem tool => ToolView(tool),
        ChatNoticeItem notice => NoticeView(notice),
        _ => throw new InvalidOperationException(item.GetType().Name)
    };

    private StackPanel MessageView(ChatMessageItem item)
    {
        var isUser = item.Author == ChatAuthor.User;
        var markdown = new MarkdownView(isUser ? null : _actions);
        TextElement(markdown);
        if (item.IsStreaming)
            markdown.Append(item.Text);
        else
            markdown.Show(item.Text);
        item.Appended += part =>
        {
            markdown.Append(part);
            if (_atEnd)
                Scroll.ScrollToEnd();
        };

        var body = new Border { Padding = new Thickness(10, 8, 10, 4), CornerRadius = new CornerRadius(6), Child = markdown };
        if (isUser)
            body.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        else
            body.Padding = new Thickness(2, 2, 2, 0);

        var mark = Text("Модель видит разговор с этого места: более ранние сообщения не поместились.", "WarnBrush");
        mark.FontSize = 11;
        mark.Margin = new Thickness(0, 0, 0, 6);
        mark.Visibility = Shown(item.IsFirstVisible);
        item.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ChatMessageItem.IsFirstVisible))
                mark.Visibility = Shown(item.IsFirstVisible);
            else if (e.PropertyName == nameof(ChatMessageItem.IsStreaming))
                markdown.Show(item.Text);
        };

        var title = Text(isUser ? "Вы" : "Модель", "FgMutedBrush");
        title.FontSize = 11;
        title.Margin = new Thickness(2, 0, 0, 3);
        return new StackPanel { Margin = new Thickness(0, 0, 0, 10), Children = { mark, title, body } };
    }

    private static void TextElement(MarkdownView view) =>
        view.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "FgBrush");

    private static Expander ToolView(ChatToolItem item)
    {
        var header = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        var outcome = new System.Windows.Documents.Run();
        var target = new System.Windows.Documents.Run(item.Target.Length > 0 ? $" {item.Target}" : string.Empty) { FontFamily = new FontFamily("Consolas") };
        header.Inlines.Add(new System.Windows.Documents.Run(item.Title));
        header.Inlines.Add(target);
        header.Inlines.Add(new System.Windows.Documents.Run(" — "));
        header.Inlines.Add(outcome);
        header.SetResourceReference(TextBlock.ForegroundProperty, "FgMutedBrush");

        var details = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 4, 0, 0)
        };
        AutomationProperties.SetName(details, "Аргументы и ответ инструмента");
        var view = new Expander { Header = header, Content = details, Margin = new Thickness(0, 0, 0, 8) };
        view.SetResourceReference(ForegroundProperty, "FgMutedBrush");

        void Update()
        {
            outcome.Text = item.Outcome;
            outcome.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, item.IsRunning ? "FgInfoBrush" : BrushOf(item.Kind));
            header.ToolTip = $"{item.Title} {item.Target} — {item.Outcome}";
            AutomationProperties.SetName(view, (string)header.ToolTip);
            if (view.IsExpanded)
                details.Text = item.Details;
        }

        // Ответы бывают большими: текст готовится, только когда его раскрыли.
        view.Expanded += (_, _) => details.Text = item.Details;
        item.PropertyChanged += (_, _) => Update();
        Update();
        return view;
    }

    private static Border NoticeView(ChatNoticeItem item)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 0, 10),
            Child = Text(item.Text, item.Kind == ChatNoticeKind.Info ? "FgMutedBrush" : "FgBrush")
        };
        border.SetResourceReference(Border.BorderBrushProperty, BrushOf(item.Kind));
        border.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
        return border;
    }

    private static string BrushOf(ChatNoticeKind kind) => kind switch
    {
        ChatNoticeKind.Error => "DangerBrush",
        ChatNoticeKind.Warning => "WarnBrush",
        _ => "FgMutedBrush"
    };

    private static TextBlock Text(string text, string brush)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return block;
    }

    private void Scroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Прокрутили вверх — новый текст место не сдвигает.
        if (e.ExtentHeightChange == 0)
            _atEnd = Scroll.VerticalOffset >= Scroll.ScrollableHeight - 8;
        else if (_atEnd)
            Scroll.ScrollToEnd();
    }

    private void Scroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Поля внутри сообщений забирают колесо себе. Своя прокрутка есть только у раскрытого ответа инструмента.
        for (var at = e.OriginalSource as DependencyObject; at is Visual && at != Scroll; at = VisualTreeHelper.GetParent(at))
        {
            if (at is TextBox { ExtentHeight: var extent, ViewportHeight: var viewport } && extent > viewport + 1)
                return;
        }

        e.Handled = true;
        Scroll.ScrollToVerticalOffset(Scroll.VerticalOffset - e.Delta);
    }

    // ---------- действия ----------

    private async void Send_Click(object sender, RoutedEventArgs e) => await _model!.SendAsync();

    private async void PreviewSend_Click(object sender, RoutedEventArgs e) => await _model!.SendPreviewAsync();

    private void Preview_Click(object sender, RoutedEventArgs e) => _model!.ShowPreview();

    private void PreviewClose_Click(object sender, RoutedEventArgs e)
    {
        _model!.ClosePreview();
        FocusInput();
    }

    private void Hide_Click(object sender, RoutedEventArgs e) => _model!.Hide(PreviewBox.SelectedText);

    private async void Check_Click(object sender, RoutedEventArgs e) => await _model!.CheckModelAsync();

    private void Stop_Click(object sender, RoutedEventArgs e) => _model!.Stop();

    private void Detach_Click(object sender, RoutedEventArgs e) => _model!.Detach();

    private void New_Click(object sender, RoutedEventArgs e) => _model!.NewChat();

    private void Delete_Click(object sender, RoutedEventArgs e) => _model!.DeleteChat();

    private void Take_Click(object sender, RoutedEventArgs e) => _model!.TakeFromTab();

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    private void Settings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MenuButton };
        var settings = new MenuItem { Header = "Настройки ИИ…" };
        settings.Click += (_, _) => SettingsRequested?.Invoke();
        var history = new MenuItem { Header = "История запросов ИИ…" };
        history.Click += (_, _) => HistoryRequested?.Invoke();
        menu.Items.Add(settings);
        menu.Items.Add(history);
        menu.IsOpen = true;
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_showing && _model is not null)
            _model.Input = InputBox.Text;
    }

    private async void Input_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await _model!.SendAsync();
        }
        else if (e.Key == Key.Escape && _model is { IsBusy: true })
        {
            e.Handled = true;
            _model.Stop();
        }
    }

    // ---------- выбор вверху ----------

    private static object? Chosen(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag;

    private void Chat_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || ChatBox.SelectedItem is null)
            return;
        if (Chosen(ChatBox) is Guid id)
            _model!.OpenChat(id);
        else
            _model!.NewChat();
    }

    private void Provider_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing && Chosen(ProviderBox) is Guid id)
            _model!.SelectModel(id, string.Empty);
    }

    private async void Model_DropDownOpened(object? sender, EventArgs e) => await _model!.LoadModelsAsync();

    private void Model_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing && Chosen(ModelBox) is string model)
            ApplyModel(model);
    }

    private void Model_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplyModel(ModelBox.Text);

    private void Model_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            ApplyModel(ModelBox.Text);
    }

    private void ApplyModel(string model)
    {
        if (!_showing && _model is { Provider: { } provider } && model.Trim().Length > 0 && model.Trim() != _model.Model)
        {
            _model.SelectModel(provider.Id, model);
            // Отказались менять — в поле снова прежняя.
            ModelBox.Text = _model.Model;
        }
    }

    private void Mode_Click(object sender, RoutedEventArgs e) => _model!.SetWithDatabase(ReferenceEquals(sender, DatabaseButton));

    private void Connection_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing)
            _model!.SelectConnection(Chosen(ConnectionBox) as string);
    }

    private void Database_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_showing)
            _model!.SelectDatabase(Chosen(DatabaseBox) as string);
    }
}

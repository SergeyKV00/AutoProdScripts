using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Ai.Tests;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Diagnostics;
using AutoProdScripts.Core.Tests;
using AutoProdScripts.Views;
using AutoProdScripts.Views.Assistant;
using AutoProdScripts.Views.Queries;
using ICSharpCode.AvalonEdit;
using App = AutoProdScripts.App;

namespace AutoProdScripts.AppTests;

/// <summary>Раздел «Запросы» и главное окно с подменёнными папками. Тесты класса идут по одному: службы приложения общие.</summary>
[Collection(nameof(AppPeople))]
public sealed class QueriesAssistantTests(AiPeopleDatabases db)
{
    private static string ProvidersPath => Path.Combine(Ui.Data, "Roaming", "ai-providers.json");

    private static async Task<(Window Window, QueriesView View)> OpenAsync(double width = 1500, double height = 900)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProvidersPath)!);
        File.Delete(ProvidersPath);
        File.Delete(Path.Combine(Ui.Data, "Roaming", "explorer.json"));
        var view = new QueriesView();
        var window = await Ui.Show(view, width, height);
        view.Activate();
        await Ui.Idle();
        return (window, view);
    }

    private static T Part<T>(FrameworkElement view, string name) => (T)view.FindName(name);
    private static TextEditor Editor(QueriesView view) => Part<TextEditor>(view, "Editor");
    private static QueryDocument Active(QueriesView view) =>
        (QueryDocument)typeof(QueriesView).GetField("_active", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;

    private static ChatProviderProfile AddModel(FakeServer server)
    {
        var store = App.Assistant.Models.Providers;
        var profile = store.Save(new ChatProviderProfile { Name = "Модель " + Guid.NewGuid().ToString("N")[..4], Address = server.Address, Model = "m" },
            new ProviderSecret { ApiKey = ChatBox.Key });
        store.GiveConsent(profile.Id);
        ChatBox.Verify(App.Assistant, profile);
        App.Assistant.NotifyChanged();
        return store.Find(profile.Id)!;
    }

    private static List<MenuItem> AssistantItems(QueriesView view)
    {
        var menu = Editor(view).ContextMenu!;
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        return menu.Items.OfType<MenuItem>().Where(i => i.Header is "Спросить ИИ" or "Исправить с ИИ").ToList();
    }

    [Fact]
    public Task WithoutAiNothingChanges() => Ui.Run(async () =>
    {
        var (window, view) = await OpenAsync();
        try
        {
            Assert.False(view.AssistantVisible);
            Assert.Null(view.Chat);
            Assert.Equal(0, Part<Grid>(view, "RootGrid").ColumnDefinitions[4].ActualWidth);
            Assert.Equal(2, AssistantItems(view).Count);
            Assert.All(AssistantItems(view), i => Assert.Equal(Visibility.Collapsed, i.Visibility));
            Assert.False(File.Exists(ProvidersPath));

            // Пустая панель ведёт в настройки.
            var asked = 0;
            view.AssistantSettingsRequested += () => asked++;
            view.ToggleAssistant();
            await Ui.Idle();
            var button = Ui.All<Button>(view).Single(b => b.Content is "Открыть настройки ИИ");
            Assert.True(button.IsVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, asked);
            Assert.False(File.Exists(ProvidersPath));
            view.SaveExplorerState();
            Assert.Contains("\"ChatVisible\": true", File.ReadAllText(Path.Combine(Ui.Data, "Roaming", "explorer.json")));
            view.ToggleAssistant();
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task LabelValueStaysOnlyInParameterField() => Ui.Run(async () =>
    {
        await using var server = new FakeServer(r => FakeAnswers.For(r, "Ответ"));
        var (window, view) = await OpenAsync();
        try
        {
            AddModel(server);
            view.ToggleAssistant();
            var chat = view.Chat!;
            chat.Input = $"Найди {AiPeopleDatabases.Iin}, это ИИН пациента";
            await chat.SendAsync();
            var label = Assert.Single(chat.Preview!.Replacements).Label;
            await chat.SendPreviewAsync();

            chat.OpenSql($"SELECT City FROM dbo.Patient WHERE Iin = '{label}'");
            await Ui.Idle();
            var doc = Active(view);
            var row = Assert.Single(doc.Rows.Values);
            Assert.Equal(AiPeopleDatabases.Iin, row.Text);
            Assert.DoesNotContain(AiPeopleDatabases.Iin, Editor(view).Text);
            Assert.False(doc.IsRunning);
            Assert.Null(doc.ConnectionId);

            view.SaveSession();
            view.SaveExplorerState();
            Assert.Contains("SELECT City FROM dbo.Patient", File.ReadAllText(Path.Combine(Ui.Data, "Roaming", "open-tabs.json")));
            var log = string.Join('\n', ActivityLogText());
            foreach (var place in new[] { Ui.Files(Ui.Data), log, server.Traffic, string.Join('\n', Ui.Secrets.Items.Values) })
                Assert.DoesNotContain(AiPeopleDatabases.Iin, place);
        }
        finally
        {
            window.Close();
        }
    });

    private static IEnumerable<string> ActivityLogText() => ActivityLog.Shared.After(0).Select(e => e.ToString());

    [Fact]
    public Task InsertIsOneUndoStepAndNothingRuns() => Ui.Run(async () =>
    {
        var (window, view) = await OpenAsync();
        try
        {
            IAssistantHost host = view;
            host.OpenSql(new PlaceholderScript("SELECT 1;\nSELECT 2;", []), null, null);
            var editor = Editor(view);
            editor.Select(0, 9);
            Assert.True(host.CanInsert);
            host.InsertSql(_ => new PlaceholderScript("SELECT @p", [new PlaceholderValue("p", Core.Execution.SqlParameterKind.NVarChar, "значение")]));
            await Ui.Idle();

            Assert.Equal("SELECT @p\nSELECT 2;", editor.Text.ReplaceLineEndings("\n"));
            Assert.Equal("значение", Active(view).Rows["p"].Text);
            Assert.False(Active(view).IsRunning);
            Assert.False(Part<Button>(Active(view).Results, "ExportButton").IsEnabled);
            editor.Undo();
            Assert.Equal("SELECT 1;\nSELECT 2;", editor.Text.ReplaceLineEndings("\n"));
            Assert.False(editor.CanUndo);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task EditorCommandsOnlyFillDraft() => Ui.Run(async () =>
    {
        await using var server = new FakeServer(r => FakeAnswers.For(r, "Ответ"));
        var (window, view) = await OpenAsync();
        try
        {
            AddModel(server);
            IAssistantHost host = view;
            host.OpenSql(new PlaceholderScript("SELECT 1 FROM", []), null, null);
            Assert.All(AssistantItems(view), i => Assert.True(i is { Visibility: Visibility.Visible, IsEnabled: true }));

            view.FixWithAssistant();
            await Ui.Idle();
            Assert.True(view.AssistantVisible);
            Assert.Equal("SELECT 1 FROM", view.Chat!.AttachedSql);
            Assert.StartsWith("Исправь ошибку", view.Chat.Input);

            view.Chat.Input = "Моё";
            Editor(view).Select(0, 8);
            view.AskAssistant();
            Assert.Equal(("SELECT 1", "Моё"), (view.Chat.AttachedSql, view.Chat.Input));
            Assert.Empty(server.Requests);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task FailedRunIsDescribedWithoutServerText() => Ui.Run(async () =>
    {
        await using var server = new FakeServer(r => FakeAnswers.For(r, "Ответ"));
        var (window, view) = await OpenAsync();
        try
        {
            AddModel(server);
            var connection = ChatBox.AddConnection(App.Assistant, App.Connections, "Ошибки " + Guid.NewGuid().ToString("N")[..4]);
            IAssistantHost host = view;
            // Сервер вставляет значение ячейки в текст ошибки.
            host.OpenSql(new PlaceholderScript("SELECT CAST(FullName AS int) FROM dbo.Patient WHERE Id = 1", []), connection.Id, db.Main);
            await view.RunAsync();
            Assert.Contains("Выдуманов", Part<TextBox>(Active(view).Results, "MessagesBox").Text);
            view.FixWithAssistant();

            Assert.StartsWith("Исправь ошибку", view.Chat!.Input);
            Assert.DoesNotContain("Выдуманов", view.Chat.Input);
            Assert.Contains("Значение", view.Chat.Input);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task LongDialogShowsOnlyLastMessages() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        for (var i = 0; i < 400; i++)
            box.Model.Items.Add(new ChatMessageItem(i % 2 == 0 ? ChatAuthor.User : ChatAuthor.Assistant, $"Сообщение {i}\n\n```sql\nSELECT {i}\n```"));
        var panel = new AiChatPanel();
        panel.Attach(box.Model);
        var window = await Ui.Show(panel, 440, 800);
        try
        {
            var items = Part<StackPanel>(panel, "ItemsPanel");
            Assert.Equal(AiChatPanel.Page, items.Children.Count);
            var scroll = Part<ScrollViewer>(panel, "Scroll");
            Assert.True(scroll.VerticalOffset > scroll.ScrollableHeight - 10);
            Part<Button>(panel, "EarlierButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2 * AiChatPanel.Page, items.Children.Count);
            Assert.True(scroll.VerticalOffset > 100);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task PanelLooksRightInEveryTheme() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddConnection("Учебная", db.Main);
        box.AddModel(verified: true);
        box.Model.SetWithDatabase(true);
        box.Reply(null, new FakeCall("search_objects", $$"""{"connection":"Учебная","database":"{{db.Main}}","namePart":"patient"}"""));
        box.Reply(null, new FakeCall(AiQueryService.Tool,
            $$"""{"connection":"Учебная","database":"{{db.Main}}","sql":"SELECT FullName, City FROM dbo.Patient","parameters":[]}"""));
        box.Reply("""
            ## Пациенты по городам

            Нашёл таблицу `dbo.Patient`. Имена **скрыты псевдонимами**:

            1. город берётся из `City`
            2. записи без города не считаются

            | Город | Пациентов |
            |---|---|
            | Город | 1 |
            | Посёлок | 1 |

            ```sql
            SELECT City, COUNT(*) AS Total
            FROM dbo.Patient
            WHERE City IS NOT NULL
            GROUP BY City
            ORDER BY Total DESC;
            ```

            Подробнее — в [документации](https://learn.microsoft.com/sql/).
            """);
        await box.SendAsync("Сколько пациентов в каждом городе?");
        box.Model.Notice("Модель не ответила: слишком много запросов. Повторить можно через 20 с.", ChatNoticeKind.Error);

        var panel = new AiChatPanel();
        panel.Attach(box.Model);
        var window = await Ui.Show(panel, 460, 1000);
        try
        {
            await Ui.Snapshots(window, "chat");
            Ui.All<Expander>(panel).Last().IsExpanded = true;
            box.Model.Input = $"А что с пациентом Выдуманов Тест Примерович, ИИН {AiPeopleDatabases.Iin}?";
            box.Model.Attach("SELECT 1");
            box.Model.ShowPreview();
            await Ui.Snapshots(window, "chat-preview");
            Assert.All(new[] { "SendButton", "PreviewButton", "NewButton", "DeleteButton" }, n => Assert.True(Part<Button>(panel, n).IsVisible));
        }
        finally
        {
            window.Close();
        }

        var consent = new AiConsentWindow(new ChatProviderProfile { Name = "Groq", Address = "https://api.groq.com/openai/v1" });
        await Ui.Show(consent, 600, double.NaN);
        await Ui.Snapshots(consent, "consent");
        consent.Close();
    });

    [Fact]
    public Task MainWindowWithRedirectedDataLooksRight() => Ui.Run(async () =>
    {
        await using var server = new FakeServer(r => FakeAnswers.For(r, "Город хранится в колонке `City`.\n\n```sql\nSELECT City\nFROM dbo.Patient;\n```"));
        File.Delete(ProvidersPath);
        var profile = AddModel(server);
        var main = new MainWindow();
        await Ui.Show(main, 1500, 900);
        try
        {
            var view = Part<QueriesView>(main, "Queries");
            Assert.True(view.IsVisible);
            if (!view.AssistantVisible)
                view.ToggleAssistant();
            view.Chat!.NewChat();
            view.Chat.SelectModel(profile.Id, "m");
            view.Chat.Input = "Где хранится город?";
            await view.Chat.SendAsync();
            view.Chat.OpenSql("SELECT City\nFROM dbo.Patient;");
            await Ui.Snapshots(main, "main");
        }
        finally
        {
            main.Close();
        }
    });
}

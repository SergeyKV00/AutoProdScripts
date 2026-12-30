using System.Windows;
using System.Windows.Controls;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Ai.Tests;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Tests;
using AutoProdScripts.Views;
using AutoProdScripts.Views.Assistant;
using App = AutoProdScripts.App;

namespace AutoProdScripts.AppTests;

[Collection(nameof(AppPeople))]
public sealed class AssistantSettingsTests(AiPeopleDatabases db)
{
    private static T Part<T>(FrameworkElement view, string name) => (T)view.FindName(name);
    private static string Status(FrameworkElement view) => Part<TextBlock>(view, "StatusText").Text;
    private static void Click(FrameworkElement view, string name) => Part<Button>(view, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static AiProvidersEditor Providers(ChatBox box)
    {
        var editor = new AiProvidersEditor { Ask = _ => true, AskConsent = _ => true };
        editor.Load(box.Services);
        return editor;
    }

    [Fact]
    public Task ProviderIsAddedCheckedAndDeletedWithKey() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.Server.Reply = r => r.Path.EndsWith("/models", StringComparison.Ordinal)
            ? new FakeReply(200, """{"object":"list","data":[{"id":"m1","object":"model"},{"id":"m2","object":"model"}]}""")
            : FakeAnswers.For(r, "Ответ");
        var editor = Providers(box);
        var window = await Ui.Show(editor, 900, 700);
        try
        {
            Assert.Empty(Directory.GetFileSystemEntries(box.Folder));
            editor.AddFrom(ProviderPreset.All.Single(p => p.Id == "custom"));
            Assert.False(File.Exists(Path.Combine(box.Folder, "ai-providers.json")));
            Part<TextBox>(editor, "NameBox").Text = "Свой";
            Part<TextBox>(editor, "AddressBox").Text = box.Server.Address;
            Part<ComboBox>(editor, "ModelBox").Text = "m1";
            Part<PasswordBox>(editor, "KeyBox").Password = ChatBox.Key;
            Part<TextBox>(editor, "HeadersBox").Text = "X-Team: znachenie-zagolovka";
            Part<TextBox>(editor, "ParametersBox").Text = "{ \"temperature\": 0.2 }";
            Assert.True(editor.Save(), Status(editor));

            // Секрет не показывается и в файл не попадает.
            Assert.Empty(Part<PasswordBox>(editor, "KeyBox").Password);
            Assert.Empty(Part<TextBox>(editor, "HeadersBox").Text);
            Assert.Contains("X-Team", Part<TextBlock>(editor, "HeadersHint").Text);
            Assert.DoesNotContain("znachenie", Part<TextBlock>(editor, "HeadersHint").Text);
            var files = Ui.Files(box.Folder);
            Assert.DoesNotContain(ChatBox.Key, files);
            Assert.DoesNotContain("znachenie", files);
            Assert.True(editor.ConfirmDiscard());

            await editor.ListModelsAsync();
            Assert.Contains("Моделей: 2", Status(editor));
            Assert.All(box.Server.Requests, r => Assert.EndsWith("/models", r.Path));
            Assert.Equal("m1", Part<ComboBox>(editor, "ModelBox").Text);

            // Смена только ключа сохраняет заголовок; смена адреса — ни того ни другого.
            var profile = Assert.Single(box.Services.Models.Providers.GetAll());
            Part<PasswordBox>(editor, "KeyBox").Password = "vydumannyi-klyuch-0002";
            Assert.True(editor.Save());
            var secret = box.Services.Models.Providers.LoadSecret(profile);
            Assert.Equal(("vydumannyi-klyuch-0002", "znachenie-zagolovka"), (secret.ApiKey, secret.Headers["X-Team"]));

            Click(editor, "DeleteButton");
            Assert.Empty(box.Services.Models.Providers.GetAll());
            Assert.Empty(box.Secrets.Items);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task GeminiPresetHasNoProtocolChoice() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.Server.Reply = _ => new FakeReply(200, """{"models":[{"name":"models/m1","inputTokenLimit":1000000,"supportedGenerationMethods":["generateContent"]}]}""");
        var editor = Providers(box);
        editor.AddFrom(ProviderPreset.All.Single(p => p.Id == "gemini"));
        Assert.Equal("https://generativelanguage.googleapis.com", Part<TextBox>(editor, "AddressBox").Text);
        Assert.Equal(Visibility.Collapsed, Part<ComboBox>(editor, "ApiBox").Visibility);
        Part<TextBox>(editor, "AddressBox").Text = box.Server.Address;
        Part<ComboBox>(editor, "ModelBox").Text = "models/m1";
        Assert.True(editor.Save(), Status(editor));
        await editor.ListModelsAsync();
        Assert.Equal("m1", Part<ComboBox>(editor, "ModelBox").Text);
        Assert.Contains("Моделей: 1", Status(editor));
        Assert.DoesNotContain("в списке нет", Status(editor));
        Assert.Equal(GeminiProvider.KindName, Assert.Single(box.Services.Models.Providers.GetAll()).Kind);

        editor.AddFrom(ProviderPreset.All.Single(p => p.Id == "groq"));
        Assert.Equal(Visibility.Visible, Part<ComboBox>(editor, "ApiBox").Visibility);
    });

    [Theory]
    [InlineData("AddressBox", "http://example.com/v1")]
    [InlineData("ContextBox", "много")]
    [InlineData("ParametersBox", "{ не json")]
    [InlineData("ParametersBox", "[1]")]
    [InlineData("HeadersBox", "без двоеточия")]
    public Task WrongProviderIsNotSaved(string field, string value) => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var editor = Providers(box);
        editor.AddFrom(ProviderPreset.All.Single(p => p.Id == "custom"));
        Part<TextBox>(editor, "AddressBox").Text = box.Server.Address;
        Part<TextBox>(editor, field).Text = value;

        Assert.False(editor.Save());
        Assert.NotEmpty(Status(editor));
        Assert.False(File.Exists(Path.Combine(box.Folder, "ai-providers.json")));
    });

    [Fact]
    public Task ProbeRunsOnlyAfterWarning() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel(consent: false);
        var questions = new List<string>();
        var editor = Providers(box);
        var agree = false;
        editor.Ask = q => { questions.Add(q); return agree; };
        await editor.ProbeAsync();
        Assert.Contains("расходуют", Assert.Single(questions));
        Assert.Empty(box.Server.Requests);

        agree = true;
        editor.AskConsent = _ => false;
        await editor.ProbeAsync();
        Assert.Empty(box.Server.Requests);

        editor.AskConsent = _ => true;
        await editor.ProbeAsync();
        Assert.NotEmpty(box.Server.Requests);
        // Подставная модель инструменты не вызывает — к базе её не пустят.
        Assert.Contains("не сможет", Status(editor));
        Assert.True(Part<Grid>(editor, "ChecksGrid").RowDefinitions.Count == 2);
        await editor.ProbeAsync(ProbeScope.Full);
        Assert.Contains("13 запросов", questions[^1]);
        Assert.True(Part<Grid>(editor, "ChecksGrid").RowDefinitions.Count > 3);
    });

    [Fact]
    public Task ProbeShowsWaitingAndContinues() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel();
        var questions = new List<string>();
        var editor = Providers(box);
        editor.Ask = q => { questions.Add(q); return true; };
        FakeReply Refuse(string seconds) => new(429, """{"error":{"message":"on requests per day (RPD)"}}""") { Headers = { ["Retry-After"] = seconds } };

        // Короткий лимит: отсчёт, остановка сразу.
        box.Reply("Ответ");
        box.Script.Enqueue(_ => Refuse("60"));
        var probe = editor.ProbeAsync(ProbeScope.Full);
        await Ui.Until(() => Status(editor).StartsWith("Лимит сервиса, продолжу через "), "отсчёт");
        Click(editor, "CancelButton");
        await probe.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Остановлено", Status(editor));
        Assert.Contains("не закончена", Part<TextBlock>(editor, "ChecksTitle").Text);

        // Дневной: останавливается сама; следующий запуск — продолжение.
        box.Script.Enqueue(_ => Refuse("900"));
        await editor.ProbeAsync(ProbeScope.Full);
        Assert.Contains("Часть уже проверена", questions[1]);
        Assert.Contains("дневной лимит запросов", Status(editor));
        Assert.Contains("продолжится", Status(editor));
        var cells = Part<Grid>(editor, "ChecksGrid").Children.OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Equal(9, cells.Count(t => t == "не проверено"));
        Assert.Contains("нет", cells);
    });

    [Fact]
    public Task DamagedProvidersFileIsKept() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var path = Path.Combine(box.Folder, "ai-providers.json");
        File.WriteAllText(path, "сломан");
        var agree = false;
        var editor = new AiProvidersEditor { Ask = _ => agree };
        editor.Load(box.Services);
        Assert.Equal(Visibility.Visible, Part<Border>(editor, "BrokenPanel").Visibility);
        var button = ((StackPanel)Part<Border>(editor, "BrokenPanel").Child).Children.OfType<Button>().Single();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("сломан", File.ReadAllText(path));

        agree = true;
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Collapsed, Part<Border>(editor, "BrokenPanel").Visibility);
        Assert.Equal("сломан", File.ReadAllText(Assert.Single(Directory.GetFiles(box.Folder, "*.broken-*"))));
    });

    private static AiAccessEditor Access(ChatBox box, bool agree = true)
    {
        var editor = new AiAccessEditor { Ask = _ => agree };
        editor.Load(box.Services, ConnectionStore.OpenReadOnly(box.Folder, box.Secrets).GetAll());
        return editor;
    }

    private static void Toggle(FrameworkElement editor, string name, bool value)
    {
        var box = Part<CheckBox>(editor, name);
        box.IsChecked = value;
        box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    [Fact]
    public Task AccessIsClosedUntilAllowed() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var profile = box.AddConnection("Учебная");
        var editor = Access(box);
        Assert.False(Part<CheckBox>(editor, "AllowBox").IsChecked);
        Assert.False(Part<CheckBox>(editor, "DefinitionsBox").IsChecked);
        Assert.False(Part<CheckBox>(editor, "SilentBox").IsChecked);
        Assert.False(File.Exists(Path.Combine(box.Folder, "ai-policy.json")));

        Toggle(editor, "AllowBox", true);
        Assert.False(editor.Save());
        Assert.Contains("отметьте хотя бы одну базу", Status(editor));

        editor.ReadServer = _ => Task.FromResult<(IReadOnlyList<string>, bool)>((["Учёт", "master"], true));
        await editor.ReadDatabasesAsync();
        Assert.Equal(Visibility.Visible, Part<Border>(editor, "RightsPanel").Visibility);
        // Прочитанные базы сами не разрешаются.
        Assert.All(Part<StackPanel>(editor, "DatabasesPanel").Children.OfType<CheckBox>(), b => Assert.False(b.IsChecked));

        Part<TextBox>(editor, "DatabaseBox").Text = "Учёт";
        ((DockPanel)Part<TextBox>(editor, "DatabaseBox").Parent).Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(editor.Save(), Status(editor));
        var rule = Assert.Single(box.Services.Policies.Load().Policy.Connections);
        Assert.Equal((profile.Id, "Учёт", false, false), (rule.ConnectionId, Assert.Single(rule.Databases), rule.AllowObjectDefinitions, rule.AllowAiQueriesWithoutConfirmation));
        Assert.Equal(["Учебная"], box.Services.Access.Load().ConnectionNames());

        Toggle(editor, "AllowBox", false);
        Assert.True(editor.Save());
        Assert.Empty(box.Services.Policies.Load().Policy.Connections);
    });

    [Fact]
    public Task SilentQueriesNeedAnswerAndLimitsAreChecked() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddConnection("Учебная", "Учёт");
        var policy = box.Services.Policies.Load().Policy;
        policy.Connections[0].Exceptions.Add(new AiColumnRule { Database = "Учёт", Schema = "dbo", Table = "T", Column = "C" });
        policy.Connections.Add(new AiConnectionRule { ConnectionId = Guid.NewGuid(), ServerFingerprint = "x", Databases = ["d"] });
        box.Services.Policies.Save(policy);

        var refused = Access(box, agree: false);
        Toggle(refused, "SilentBox", true);
        Assert.False(Part<CheckBox>(refused, "SilentBox").IsChecked);

        var editor = Access(box);
        Toggle(editor, "SilentBox", true);
        var limit = Part<Grid>(editor, "LimitsGrid").Children.OfType<TextBox>().First();
        limit.Text = "0";
        Assert.False(editor.Save());
        limit.Text = "7";
        Assert.True(editor.Save(), Status(editor));

        var saved = box.Services.Policies.Load().Policy;
        Assert.Equal(7, saved.Limits.MaxSqlQueriesPerSession);
        Assert.Equal(new AiLimits().MaxSessionBytes, saved.Limits.MaxSessionBytes);
        Assert.Equal(2, saved.Connections.Count);
        var rule = saved.Connections.Single(c => c.ServerFingerprint != "x");
        Assert.True(rule.AllowAiQueriesWithoutConfirmation);
        Assert.Single(rule.Exceptions);
    });

    [Fact]
    public Task DamagedPolicyIsReplacedOnlyAfterQuestion() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddConnection("Учебная", "Учёт");
        var path = Path.Combine(box.Folder, "ai-policy.json");
        File.WriteAllText(path, "сломан");
        var editor = Access(box, agree: false);
        Assert.Equal(Visibility.Visible, Part<Border>(editor, "BrokenPanel").Visibility);
        Assert.False(editor.Save());
        Assert.Equal("сломан", File.ReadAllText(path));

        Assert.True(Access(box).Save());
        Assert.Equal("сломан", File.ReadAllText(Assert.Single(Directory.GetFiles(box.Folder, "ai-policy.json.broken-*"))));
        Assert.Empty(box.Services.Policies.Load().Policy.Connections);
    });

    [Fact]
    public Task RealServerGivesDatabasesAndRights() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var profile = ChatBox.AddConnection(App.Assistant, App.Connections, "Права " + Guid.NewGuid().ToString("N")[..4]);
        var editor = new AiAccessEditor();
        editor.Load(box.Services, [profile]);
        await editor.ReadDatabasesAsync();

        Assert.Contains(Part<StackPanel>(editor, "DatabasesPanel").Children.OfType<CheckBox>(), b => ((TextBlock)b.Content).Text == db.Main);
        Assert.Contains("может изменять", Status(editor));
    });

    [Fact]
    public Task HistoryAndPseudonyms() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddConnection("Учебная", db.Main);
        box.AddModel(verified: true);
        box.Model.SetWithDatabase(true);
        box.Reply(null, new FakeCall(AiQueryService.Tool,
            $$"""{"connection":"Учебная","database":"{{db.Main}}","sql":"SELECT FullName, City FROM dbo.Patient WHERE Iin = @Iin","parameters":[{"name":"Iin","type":"VarChar","value":"{{AiPeopleDatabases.Iin}}"}]}"""));
        await box.SendAsync("Привет");

        var agree = false;
        var history = new AiHistoryWindow(box.Services) { Ask = _ => agree };
        await Ui.Show(history, 1040, 680);
        var list = Part<ListBox>(history, "List");
        try
        {
            Assert.Single(list.Items);
            list.SelectedIndex = 0;
            var details = Part<TextBox>(history, "Details").Text;
            Assert.Contains("FROM dbo.Patient", details);
            Assert.DoesNotContain(AiPeopleDatabases.Iin, details);
            await Ui.Snapshots(history, "history");
            Part<ComboBox>(history, "SourceBox").SelectedIndex = 2;
            Assert.Empty(list.Items);
            Part<ComboBox>(history, "SourceBox").SelectedIndex = 0;
            Part<TextBox>(history, "SearchBox").Text = "patient";
            Assert.Single(list.Items);

            list.SelectedIndex = 0;
            Click(history, "DeleteButton");
            Assert.Single(list.Items);
            agree = true;
            Click(history, "DeleteButton");
            Assert.Empty(list.Items);
            Assert.Empty(box.Services.Chats.GetAll());
        }
        finally
        {
            history.Close();
        }

        var privacy = new AiPrivacyEditor { Ask = _ => agree };
        privacy.Load(box.Services, historyExists: true);
        var shown = await Ui.Show(privacy, 800, 600);
        Assert.Equal("90", Part<TextBox>(privacy, "DaysBox").Text);
        privacy.SaveDays("9000");
        Assert.Equal(90, box.Services.History.KeepDays);
        privacy.SaveDays("30");
        Assert.Equal(30, box.Services.History.KeepDays);

        var key = Path.Combine(box.Folder, "ai-pseudonym.key");
        var before = File.ReadAllBytes(key);
        agree = false;
        privacy.ResetKey();
        Assert.Equal(before, File.ReadAllBytes(key));
        agree = true;
        privacy.ResetKey();
        Assert.Contains("сменён", Status(privacy));
        Assert.False(File.Exists(key) && File.ReadAllBytes(key).SequenceEqual(before));
        shown.Close();
    });

    [Fact]
    public Task OpeningSettingsDoesNotTouchHistory() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        var path = Path.Combine(box.Folder, "ai-history.db");
        File.WriteAllText(path, "прежний файл");
        var privacy = new AiPrivacyEditor { Visibility = Visibility.Collapsed };
        privacy.Load(box.Services, historyExists: true);
        var window = await Ui.Show(privacy, 800, 600);
        Assert.Equal("прежний файл", File.ReadAllText(path));

        privacy.Visibility = Visibility.Visible;
        await Ui.Idle();
        Assert.NotEmpty(Status(privacy));
        window.Close();
    });

    [Fact]
    public Task SettingsLookRightInEveryTheme() => Ui.Run(async () =>
    {
        await using var box = new ChatBox();
        box.AddModel("Groq", verified: true);
        box.AddConnection("Учебная", "Учёт", "Справочники");
        box.AddConnection("Рабочая");

        var settings = new SettingsWindow(openAssistant: true);
        Part<AiProvidersEditor>(settings, "AiProviders").Load(box.Services);
        Part<AiAccessEditor>(settings, "AiAccess").Load(box.Services, ConnectionStore.OpenReadOnly(box.Folder, box.Secrets).GetAll());
        await Ui.Show(settings, 1080, 820);
        try
        {
            var tab = Part<TabItem>(settings, "AssistantMainTab");
            Assert.True(tab.IsSelected);
            await Ui.Snapshots(settings, "settings-models");
            var inner = (TabControl)tab.Content;
            inner.SelectedIndex = 1;
            Part<Expander>(Part<AiAccessEditor>(settings, "AiAccess"), "LimitsExpander").IsExpanded = true;
            await Ui.Snapshots(settings, "settings-access");
            inner.SelectedIndex = 2;
            await Ui.Snapshots(settings, "settings-privacy");
        }
        finally
        {
            settings.Close();
        }
    });
}

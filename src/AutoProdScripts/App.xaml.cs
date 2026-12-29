using System.Windows;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Workspace;
using AutoProdScripts.Core.Regions;
using AutoProdScripts.Editors;
using AutoProdScripts.Services;
using AutoProdScripts.Services.Logging;
using AutoProdScripts.Services.Settings;
using AutoProdScripts.Themes;
using AutoProdScripts.Views;
using AutoProdScripts.Views.Assistant;

namespace AutoProdScripts;

public partial class App : Application
{
    public static AppSettingsService Settings { get; } = new();
    private static readonly Lazy<AppLogService> LazyLog = new(() => new AppLogService());

    // Создаётся при первом обращении: окну подтверждения лог не нужен.
    public static AppLogService Log => LazyLog.Value;

    private static ConnectionStore? _connections;
    private static ScriptLibrary? _library;
    private static RegionStore? _regions;
    private static OpenTabsStore? _openTabs;

    /// <summary>Открытые вкладки раздела «Запросы» — восстанавливаются после перезапуска.</summary>
    public static OpenTabsStore OpenTabs => _openTabs ??= new OpenTabsStore(Settings.SettingsDirectory);

    private static CompletionAliasStore? _completionAliases;

    /// <summary>Свои алиасы таблиц и сокращения автодополнения.</summary>
    public static CompletionAliasStore CompletionAliases => _completionAliases ??= new CompletionAliasStore(Settings.SettingsDirectory);
    private static CompletionPriorities? _completionPriorities;
    public static CompletionPriorities CompletionPriorities => _completionPriorities ??= new CompletionPriorities(Settings.SettingsDirectory);

    private static ExplorerStateStore? _explorerStates;

    /// <summary>Состояние левой панели «Запросов»: раскрытые узлы, фильтры, вид.</summary>
    public static ExplorerStateStore ExplorerStates => _explorerStates ??= new ExplorerStateStore(Settings.SettingsDirectory);

    /// <summary>Справочник «регион → кластер».</summary>
    public static RegionStore Regions => _regions ??= new RegionStore(Settings.SettingsDirectory);

    /// <summary>Локальная библиотека скриптов раздела «Запросы».</summary>
    public static ScriptLibrary Library =>
        _library ??= new ScriptLibrary(System.IO.Path.Combine(Settings.SettingsDirectory, "library"));

    /// <summary>Подключения раздела «Запросы»; читаются при первом обращении.</summary>
    public static ConnectionStore Connections =>
        _connections ??= new ConnectionStore(Settings.SettingsDirectory, AppPaths.Secrets);

    private static AssistantServices? _assistant;

    /// <summary>Всё для чата с ИИ. До первого обращения ни файлов, ни сети.</summary>
    internal static AssistantServices Assistant =>
        _assistant ??= new AssistantServices(AppPaths.Data, AppPaths.Local, AppPaths.Secrets, new WindowConfirmation());

    protected override void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded));
        base.OnStartup(e);
        if (AppPaths.IsRedirected)
            return;
        if (e.Args.Contains(AiConfirmProtocol.Argument))
        {
            Confirm();
            return;
        }

        StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
        Settings.Load();
        ThemeService.Apply(ThemeService.Parse(Settings.Current.Theme));
        EditorZoom.Load();
        _ = SqlHighlightingLoader.GetDefinition();
        Log.Info("Приложение запущено.");
    }

    /// <summary>
    /// Только вопрос о запросе ИИ: данные приходят через стандартный ввод, ответ уходит через стандартный вывод.
    /// Из настроек читается одна тема; ничего не записывается, в том числе в лог.
    /// </summary>
    private void Confirm()
    {
        _confirmOnly = true;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        using var input = Console.OpenStandardInput();
        if (AiConfirmProtocol.ReadRequest(input) is not { } request)
        {
            Shutdown(2);
            return;
        }

        var answer = AiConfirmAnswer.Unavailable;
        if (Environment.UserInteractive)
        {
            ThemeService.Apply(ThemeService.Parse(Settings.ReadTheme()));
            var window = new AiConfirmWindow(request);
            window.ShowDialog();
            answer = window.Answer;
        }

        using var output = Console.OpenStandardOutput();
        AiConfirmProtocol.WriteAnswer(output, request.Id, answer);
        Shutdown();
    }

    private bool _confirmOnly;

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_confirmOnly)
            EditorZoom.SaveNow();
        _assistant?.Dispose();
        base.OnExit(e);
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window && ReferenceEquals(e.OriginalSource, window))
            WindowTheme.Apply(window);
    }
}

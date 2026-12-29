using System.IO;
using System.Windows;
using System.Windows.Threading;
using AutoProdScripts.Ai.Chat;
using AutoProdScripts.Ai.Providers;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;

namespace AutoProdScripts.Views.Assistant;

/// <summary>То, для чего нужен читаемый файл подключений к моделям.</summary>
internal sealed record ModelServices(ChatProviderStore Providers, ProviderModels Lists, ChatOrchestrator Chat, ChatProviderProbe Probe);

/// <summary>Собирает службы чата. Файлы открываются при первой надобности: пока ИИ не настроен, ничего не создаётся.</summary>
internal sealed class AssistantServices : IDisposable
{
    private readonly string _providersPath;
    private readonly ISecretStore _secrets;
    private readonly AiQueryService _queries;
    private ModelServices? _models;

    public AssistantServices(string data, string local, ISecretStore secrets, IAiConfirmation confirmation, ChatProviderRegistry? registry = null)
    {
        _providersPath = Path.Combine(data, "ai-providers.json");
        _secrets = secrets;
        Registry = registry ?? ChatProviderRegistry.CreateDefault();
        Policies = new AiPolicyStore(data);
        Access = new AiAccess(Policies, () => ConnectionStore.OpenReadOnly(data, secrets));
        History = new AiHistoryStore(Path.Combine(local, "ai-history.db"));
        Chats = new ChatStore(History);
        Usage = new AiRateLimitStore(History);
        _queries = new AiQueryService(Access, History, Usage, confirmation, Path.Combine(local, "ai-pseudonym.key"));
    }

    public ChatProviderRegistry Registry { get; }
    public AiPolicyStore Policies { get; }
    public AiAccess Access { get; }
    public AiHistoryStore History { get; }
    public ChatStore Chats { get; }
    public AiRateLimitStore Usage { get; }

    /// <summary>Настройки ИИ изменились: панель перечитывает списки.</summary>
    public event Action? Changed;

    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Есть ли хоть что-то от настройки ИИ. Файл не читается.</summary>
    public bool IsConfigured => File.Exists(_providersPath);

    /// <exception cref="InvalidDataException">Файл подключений к моделям не читается; он остаётся на месте.</exception>
    public ModelServices Models
    {
        get
        {
            if (_models is not null)
                return _models;
            var providers = new ChatProviderStore(_providersPath, _secrets);
            return _models = new ModelServices(providers, new ProviderModels(Registry, providers),
                new ChatOrchestrator(Registry, providers, Chats, Access, new AiToolService(Access, History, usage: Usage), _queries),
                new ChatProviderProbe(Registry, providers));
        }
    }

    /// <summary>Начать список моделей заново: нечитаемый файл остаётся рядом под другим именем.</summary>
    public void SetAsideProviders()
    {
        File.Move(_providersPath, $"{_providersPath}.broken-{DateTime.Now:yyyyMMddHHmmss}");
        _models = null;
        NotifyChanged();
    }

    public void ResetPseudonyms() => _queries.ResetPseudonyms();

    public void Dispose()
    {
        _queries.Dispose();
        History.Dispose();
    }
}

/// <summary>Спрашивает о запросе тем же окном, что и сервер MCP, но в этом процессе.</summary>
internal sealed class WindowConfirmation : IAiConfirmation
{
    public async Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken)
    {
        if (Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher)
            return AiConfirmAnswer.Unavailable;
        var answer = new TaskCompletionSource<AiConfirmAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        AiConfirmWindow? window = null;
        await dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                answer.TrySetResult(AiConfirmAnswer.Denied);
                return;
            }

            try
            {
                // Не модальное: пока окно открыто, можно посмотреть редактор или остановить ответ.
                window = new AiConfirmWindow(request);
                if (Application.Current.MainWindow is { IsLoaded: true } main)
                    window.Owner = main;
                window.Closed += (_, _) => answer.TrySetResult(window.Answer);
                window.Show();
                window.Activate();
            }
            catch (InvalidOperationException)
            {
                answer.TrySetResult(AiConfirmAnswer.Unavailable);
            }
        });
        await using var stop = cancellationToken.Register(() => dispatcher.BeginInvoke(DispatcherPriority.Send, () => window?.Close()));
        return await answer.Task.ConfigureAwait(false);
    }
}

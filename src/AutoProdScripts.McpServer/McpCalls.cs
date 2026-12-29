using System.Diagnostics;
using AutoProdScripts.Core.Ai;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AutoProdScripts.McpServer;

/// <summary>Общее для всех вызовов: имя клиента в истории, уведомления о ходе работы и остановка вместе с сервером.</summary>
internal sealed class McpCalls(AiHistoryStore history, AiCallContext context) : IAsyncDisposable
{
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopTime = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _stop = new();
    private int _active;

    public McpServerTool Wrap(AIFunction function) => new Tool(McpServerTool.Create(function), this);

    /// <summary>Клиент отключился: ответы больше некому отдавать.</summary>
    public void Stop() => _stop.Cancel();

    /// <summary>Остановить незаконченные вызовы и дождаться их: они ещё пишут историю и пользуются ключом.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        for (var watch = Stopwatch.StartNew(); Volatile.Read(ref _active) > 0 && watch.Elapsed < StopTime;)
            await Task.Delay(20).ConfigureAwait(false);
    }

    private sealed class Tool(McpServerTool inner, McpCalls calls) : DelegatingMcpServerTool(inner)
    {
        public override async ValueTask<CallToolResult> InvokeAsync(
            RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
        {
            var watch = Stopwatch.StartNew();
            Interlocked.Increment(ref calls._active);
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, calls._stop.Token);
                calls.SaveClient(request.Server.ClientInfo);
                await using var progress = new Progress(request, stop.Token);
                return await base.InvokeAsync(request, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref calls._active);
                McpLog.Write($"{ProtocolTool.Name}: {watch.ElapsedMilliseconds} мс.");
            }
        }
    }

    private void SaveClient(Implementation? client)
    {
        try
        {
            history.SaveClient(context, client?.Name, client?.Version);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Если история недоступна, вызов откажет сам.
            McpLog.Write($"Имя клиента не записано: {ex.GetType().Name}.");
        }
    }

    /// <summary>Пока вызов идёт (в том числе ждёт пользователя), клиент знает, что сервер жив, и не обрывает его.</summary>
    private sealed class Progress : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Task _task;

        public Progress(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _task = request.Params?.ProgressToken is { } token ? SendAsync(request.Server, token, _stop.Token) : Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            // Дождаться: уведомление после ответа нарушило бы протокол.
            await _stop.CancelAsync().ConfigureAwait(false);
            await _task.ConfigureAwait(false);
            _stop.Dispose();
        }

        private static async Task SendAsync(ModelContextProtocol.Server.McpServer server, ProgressToken token, CancellationToken cancellationToken)
        {
            try
            {
                for (var step = 1; ; step++)
                {
                    await Task.Delay(ProgressInterval, cancellationToken).ConfigureAwait(false);
                    await server.NotifyProgressAsync(token,
                        new ProgressNotificationValue { Progress = step, Message = "Выполняется или ждёт ответа пользователя." },
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Вызов закончился или клиент отключился: сам вызов от уведомлений не зависит.
            }
        }
    }
}

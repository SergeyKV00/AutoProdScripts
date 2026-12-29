using System.Reflection;
using System.Text;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace AutoProdScripts.McpServer;

/// <summary>Сервер MCP через STDIO. Только протокол: инструменты, доступ и выполнение — в Core.</summary>
internal static class McpApp
{
    /// <returns>Код завершения процесса.</returns>
    public static async Task<int> RunAsync(Func<McpSettings> settings)
    {
        // STDOUT принадлежит протоколу: случайная запись в консоль испортила бы обмен.
        var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        Console.SetError(error);
        Console.SetOut(error);
        try
        {
            await RunAsync(settings()).ConfigureAwait(false);
            McpLog.Write("Сервер остановлен.");
            return 0;
        }
        catch (Exception ex)
        {
            McpLog.Write($"Сервер остановлен из-за ошибки: {ex.GetType().Name}.");
            return 1;
        }
    }

    private static async Task RunAsync(McpSettings settings)
    {
        using var history = new AiHistoryStore(Path.Combine(settings.LocalDirectory, "ai-history.db"));
        var access = new AiAccess(new AiPolicyStore(settings.DataDirectory),
            () => ConnectionStore.OpenReadOnly(settings.DataDirectory, settings.Secrets));
        var usage = new AiRateLimitStore(history);
        using var queries = new AiQueryService(access, history, usage, new ProcessConfirmation(settings.ConfirmExe),
            Path.Combine(settings.LocalDirectory, "ai-pseudonym.key"));
        // Сессия — один запуск сервера; клиент её не видит и не задаёт.
        var context = new AiCallContext(AiCallSource.Mcp, Guid.NewGuid());
        await using var calls = new McpCalls(history, context);

        // Пустой построитель: ни файлов настроек, ни переменных окружения, ни аргументов.
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.AddProvider(new McpLog());
        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "AutoProdScripts",
                    Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0"
                };
                options.ServerInstructions = AiToolCatalog.Instructions;
            })
            .WithStreamServerTransport(new ClientInput(Console.OpenStandardInput(), calls.Stop), Console.OpenStandardOutput())
            .WithTools(AiToolCatalog.Create(new AiToolService(access, history, usage: usage), queries, context).Select(calls.Wrap));
        using var host = builder.Build();
        McpLog.Write("Сервер запущен.");
        await host.RunAsync().ConfigureAwait(false);
    }
}

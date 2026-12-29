using Microsoft.Extensions.Logging;

namespace AutoProdScripts.McpServer;

/// <summary>
/// Журнал в STDERR: его читает клиент. Тексты сообщений и исключений библиотек не пишутся —
/// в них бывают аргументы вызова, значения и адреса; остаются источник, событие и тип исключения.
/// </summary>
internal sealed class McpLog : ILoggerProvider
{
    public static void Write(string text) => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Write($"{logLevel}: {category} {eventId.Name ?? eventId.Id.ToString()} {exception?.GetType().Name}".TrimEnd());
        }
    }
}

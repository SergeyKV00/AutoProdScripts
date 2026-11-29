using AutoProdScripts.Core.Diagnostics;

namespace AutoProdScripts.Views.Queries;

/// <summary>
/// Логи раздела «Запросы». <see cref="Action"/> видно только в панели; остальное ещё и пишется в файл лога.
/// Тексты запросов, значения параметров, результаты и пароли сюда не передавать.
/// </summary>
internal static class QueryLog
{
    public static void Action(string message) => ActivityLog.Shared.Action(message);

    public static void Info(string message)
    {
        App.Log.Info(message);
        ActivityLog.Shared.Action(message);
    }

    public static void Warn(string message)
    {
        App.Log.Warn(message);
        ActivityLog.Shared.Action(message, ActivityLevel.Warning);
    }
}

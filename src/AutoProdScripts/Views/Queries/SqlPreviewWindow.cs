using AutoProdScripts.Themes;
using ICSharpCode.AvalonEdit.Highlighting;

namespace AutoProdScripts.Views.Queries;

/// <summary>Итоговый скрипт после отключения условных частей: только посмотреть и скопировать.</summary>
internal sealed class SqlPreviewWindow(string sql, string note) : TextPreviewWindow("Итоговый скрипт", sql, note,
    SqlHighlightingLoader.GetDefinition() ?? HighlightingManager.Instance.GetDefinition("TSQL"))
{
    /// <summary>Пояснение над текстом: что именно убрано.</summary>
    public static string Describe(IReadOnlyList<string> disabled, bool conditional) =>
        disabled.Count > 0 ? $"Выключены: {string.Join(", ", disabled)}. Строки с ними убраны."
        : conditional ? "Все условные части включены."
        : "Условных частей в скрипте нет.";
}

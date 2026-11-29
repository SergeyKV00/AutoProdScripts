namespace AutoProdScripts.Core.Workspace;

/// <summary>Порядок вкладок: закреплённые всегда идут перед остальными.</summary>
public static class TabOrder
{
    /// <summary>Куда можно поставить вкладку: закреплённая остаётся среди закреплённых, обычная — после них.</summary>
    /// <param name="others">Признаки закрепления остальных вкладок по порядку (без переносимой).</param>
    /// <param name="wanted">Желаемая позиция среди остальных.</param>
    public static int Clamp(IReadOnlyList<bool> others, bool pinned, int wanted)
    {
        var pinnedCount = others.Count(p => p);
        return pinned ? Math.Clamp(wanted, 0, pinnedCount) : Math.Clamp(wanted, pinnedCount, others.Count);
    }
}

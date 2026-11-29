namespace AutoProdScripts.Core.Library;

/// <summary>Кем связанный скрипт приходится тому, в котором он указан.</summary>
public enum ScriptLinkType
{
    /// <summary>Подготовка.</summary>
    Preparation,

    /// <summary>Следующий шаг.</summary>
    NextStep,

    /// <summary>Исправление.</summary>
    Fix,

    /// <summary>Откат.</summary>
    Rollback,

    /// <summary>Связанный.</summary>
    Related
}

/// <summary>
/// Ссылка на другой скрипт библиотеки — только для навигации, ничего не запускает. SQL не копируется:
/// хранится Id скрипта. Направленная: у второго скрипта свой список.
/// </summary>
public sealed class ScriptLink
{
    public const int MaxCommentLength = 500;

    public Guid ScriptId { get; set; }
    public ScriptLinkType Type { get; set; } = ScriptLinkType.Related;
    public string Comment { get; set; } = string.Empty;

    public ScriptLink Clone() => (ScriptLink)MemberwiseClone();
}

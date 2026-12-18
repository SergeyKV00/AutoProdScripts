namespace AutoProdScripts.Core.Library;

/// <summary>Общее для скриптов и цепочек: то, по чему их ищут и группируют.</summary>
public abstract class LibraryItem
{
    /// <summary>Самая новая версия формата, которую приложение понимает.</summary>
    public const int CurrentVersion = 2;

    public int Version { get; set; } = 1;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    /// <summary>Путь через «/», например «Заявки/Больничные». Пусто — без группы.</summary>
    public string Group { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = new();
    public DateTime UpdatedUtc { get; set; }

    /// <summary>Связанные скрипты (и у скрипта, и у цепочки), по одной связи на скрипт.</summary>
    public List<ScriptLink> Links { get; set; } = new();

    /// <summary>
    /// Версия формата для этой записи. Больше 1 — только если в ней есть то, что прежние версии приложения
    /// молча потеряли бы: такой файл они откажутся читать, а остальные прочтут.
    /// </summary>
    internal virtual int RequiredVersion => 1;

    /// <summary>false — в файле не хватает обязательных частей.</summary>
    internal virtual bool IsComplete => Id != Guid.Empty && Name is not null && Description is not null
                                        && Group is not null && Tags is not null
                                        && Links is not null
                                        && Links.All(l => l?.Comment is not null && Enum.IsDefined(l.Type));
}

namespace AutoProdScripts.Core.Library;

public enum LibraryFilterKind
{
    Favorites,
    Recent,
    Connection,
    Tag
}

/// <summary>Один активный фильтр — показывается тегом под поиском библиотеки.</summary>
public sealed record LibraryFilterChip(LibraryFilterKind Kind, string? Value = null)
{
    public string Title => Kind switch
    {
        LibraryFilterKind.Favorites => "Избранное",
        LibraryFilterKind.Recent => "Недавно запущенные",
        LibraryFilterKind.Connection => "Подключение: " + Value,
        _ => "Тег: " + Value
    };
}

/// <summary>
/// Фильтры библиотеки. Внутри одного вида — «или» (любое из выбранных подключений, любой из тегов),
/// между видами — «и».
/// </summary>
public sealed class LibraryFilter
{
    public const int RecentLimit = 20;

    public bool Favorites { get; set; }

    /// <summary>Только запускавшиеся, новые сверху, не больше <see cref="RecentLimit"/>.</summary>
    public bool Recent { get; set; }

    public HashSet<string> Connections { get; } = new(StringComparer.CurrentCultureIgnoreCase);
    public HashSet<string> Tags { get; } = new(StringComparer.CurrentCultureIgnoreCase);

    public bool IsEmpty => !Favorites && !Recent && Connections.Count == 0 && Tags.Count == 0;

    /// <summary>Активные фильтры в постоянном порядке.</summary>
    public IReadOnlyList<LibraryFilterChip> Chips()
    {
        var chips = new List<LibraryFilterChip>();
        if (Favorites)
            chips.Add(new LibraryFilterChip(LibraryFilterKind.Favorites));
        if (Recent)
            chips.Add(new LibraryFilterChip(LibraryFilterKind.Recent));
        chips.AddRange(Connections.Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new LibraryFilterChip(LibraryFilterKind.Connection, c)));
        chips.AddRange(Tags.Order(StringComparer.CurrentCultureIgnoreCase)
            .Select(t => new LibraryFilterChip(LibraryFilterKind.Tag, t)));
        return chips;
    }

    public void Remove(LibraryFilterChip chip)
    {
        switch (chip.Kind)
        {
            case LibraryFilterKind.Favorites:
                Favorites = false;
                break;
            case LibraryFilterKind.Recent:
                Recent = false;
                break;
            case LibraryFilterKind.Connection:
                Connections.Remove(chip.Value ?? string.Empty);
                break;
            default:
                Tags.Remove(chip.Value ?? string.Empty);
                break;
        }
    }

    public void Clear()
    {
        Favorites = Recent = false;
        Connections.Clear();
        Tags.Clear();
    }

    /// <summary>Убрать выбранные подключения и теги, которых больше нет ни у одной записи.</summary>
    public void Prune(IEnumerable<LibraryEntry> entries)
    {
        var list = entries.ToList();
        Connections.RemoveWhere(c => !list.Any(e => e.Connections.Contains(c, StringComparer.CurrentCultureIgnoreCase)));
        Tags.RemoveWhere(t => !list.Any(e => e.Item.Tags.Contains(t, StringComparer.CurrentCultureIgnoreCase)));
    }

    /// <param name="entries">Уже найденные поиском записи, в порядке релевантности.</param>
    public IReadOnlyList<LibraryEntry> Apply(
        IEnumerable<LibraryEntry> entries,
        Func<Guid, bool> isFavorite,
        Func<Guid, DateTime?> lastRun)
    {
        var result = entries
            .Where(e => Connections.Count == 0 || e.Connections.Any(Connections.Contains))
            .Where(e => Tags.Count == 0 || e.Item.Tags.Any(Tags.Contains))
            .Where(e => !Favorites || isFavorite(e.Item.Id));
        if (Recent)
        {
            result = result.Where(e => lastRun(e.Item.Id) is not null)
                .OrderByDescending(e => lastRun(e.Item.Id))
                .Take(RecentLimit);
        }

        return result.ToList();
    }
}

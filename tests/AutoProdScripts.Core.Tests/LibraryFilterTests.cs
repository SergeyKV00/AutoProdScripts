using AutoProdScripts.Core.Library;

namespace AutoProdScripts.Core.Tests;

public sealed class LibraryFilterTests
{
    private static LibraryEntry Entry(string name, string connection, params string[] tags) =>
        new(new LibraryScript { Name = name, Tags = tags.ToList() }, [connection], [], "SELECT 1");

    private static readonly LibraryEntry[] Entries =
    [
        Entry("Пациенты", "Kmis", "отчёт", "ежедневно"),
        Entry("Больничные", "Kmis", "отчёт"),
        Entry("Справочник", "Dict")
    ];

    private static string[] Names(IEnumerable<LibraryEntry> entries) => entries.Select(e => e.Item.Name).ToArray();

    private static IReadOnlyList<LibraryEntry> Apply(LibraryFilter filter, Func<Guid, bool>? favorite = null, Func<Guid, DateTime?>? lastRun = null) =>
        filter.Apply(Entries, favorite ?? (_ => false), lastRun ?? (_ => null));

    [Fact]
    public void EmptyFilterKeepsEverythingInOrder()
    {
        var filter = new LibraryFilter();
        Assert.True(filter.IsEmpty);
        Assert.Empty(filter.Chips());
        Assert.Equal(["Пациенты", "Больничные", "Справочник"], Names(Apply(filter)));
    }

    [Fact]
    public void SameKindIsOrDifferentKindsAreAnd()
    {
        var filter = new LibraryFilter();
        filter.Connections.Add("kmis");
        filter.Connections.Add("Dict");
        Assert.Equal(3, Apply(filter).Count);

        filter.Tags.Add("ОТЧЁТ");
        Assert.Equal(["Пациенты", "Больничные"], Names(Apply(filter)));

        filter.Tags.Add("ежедневно");
        Assert.Equal(["Пациенты", "Больничные"], Names(Apply(filter)));
    }

    [Fact]
    public void FavoritesAndRecent()
    {
        var favorite = Entries[2].Item.Id;
        var filter = new LibraryFilter { Favorites = true };
        Assert.Equal(["Справочник"], Names(Apply(filter, id => id == favorite)));

        var runs = new Dictionary<Guid, DateTime>
        {
            [Entries[0].Item.Id] = new DateTime(2026, 1, 1),
            [Entries[1].Item.Id] = new DateTime(2026, 2, 1)
        };
        filter = new LibraryFilter { Recent = true };
        Assert.Equal(["Больничные", "Пациенты"], Names(Apply(filter, lastRun: id => runs.TryGetValue(id, out var d) ? d : null)));
    }

    [Fact]
    public void ChipsRemoveAndPrune()
    {
        var filter = new LibraryFilter { Recent = true };
        filter.Tags.Add("отчёт");
        filter.Connections.Add("Удалённое");
        Assert.Equal(["Недавно запущенные", "Подключение: Удалённое", "Тег: отчёт"], filter.Chips().Select(c => c.Title));

        filter.Prune(Entries);
        Assert.Empty(filter.Connections);

        filter.Remove(new LibraryFilterChip(LibraryFilterKind.Tag, "ОТЧЁТ"));
        filter.Remove(new LibraryFilterChip(LibraryFilterKind.Recent));
        Assert.True(filter.IsEmpty);
    }
}

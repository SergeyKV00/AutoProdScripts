using AutoProdScripts.Core.Library;

namespace AutoProdScripts.Core.Tests;

public sealed class ScriptLinkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aps-links-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ScriptLibrary Library(string name = "a") => new(Path.Combine(_root, name));

    private static LibraryScript Script(ScriptLibrary library, string name) =>
        library.Save(new LibraryScript { Name = name, Sql = $"SELECT '{name}'" });

    private static ScriptLink To(LibraryScript script, ScriptLinkType type = ScriptLinkType.Related, string comment = "") =>
        new() { ScriptId = script.Id, Type = type, Comment = comment };

    [Fact]
    public void LinksAreOneWayAndSurviveRestart()
    {
        var library = Library();
        var (main, other) = (Script(library, "Основной"), Script(library, "Откат"));

        library.SetLink(main.Id, To(other, ScriptLinkType.Rollback, "  если ошиблись  "));

        var reloaded = Library();
        var link = Assert.Single(reloaded.Find(main.Id)!.Links);
        Assert.Equal((other.Id, ScriptLinkType.Rollback, "если ошиблись"), (link.ScriptId, link.Type, link.Comment));
        Assert.Empty(reloaded.Find(other.Id)!.Links);
    }

    [Fact]
    public void SecondLinkToSameScriptReplacesTheFirst()
    {
        var library = Library();
        var (main, other) = (Script(library, "Основной"), Script(library, "Другой"));

        library.SetLink(main.Id, To(other));
        library.SetLink(main.Id, To(other, ScriptLinkType.Fix, "новый"));

        Assert.Equal(ScriptLinkType.Fix, Assert.Single(library.Find(main.Id)!.Links).Type);
    }

    [Fact]
    public void RefusesSelfAndMissingScript()
    {
        var library = Library();
        var main = Script(library, "Основной");

        Assert.Throws<InvalidOperationException>(() => library.SetLink(main.Id, To(main)));
        Assert.Throws<InvalidOperationException>(() => library.SetLink(main.Id, new ScriptLink { ScriptId = Guid.NewGuid() }));
    }

    [Fact]
    public void RemovingLinkKeepsBothScripts()
    {
        var library = Library();
        var (main, other) = (Script(library, "Основной"), Script(library, "Другой"));
        library.SetLink(main.Id, To(other));

        library.RemoveLink(main.Id, other.Id);

        Assert.Empty(library.Find(main.Id)!.Links);
        Assert.Equal(other.Sql, library.Find(other.Id)!.Sql);
    }

    [Fact]
    public void DeletingScriptRemovesLinksToIt()
    {
        var library = Library();
        var (main, other) = (Script(library, "Основной"), Script(library, "Другой"));
        library.SetLink(main.Id, To(other));
        Assert.Equal(main.Id, Assert.Single(library.LinkingTo(other.Id)).Id);

        library.Delete(other.Id);

        Assert.Empty(library.Find(main.Id)!.Links);
        Assert.Empty(Library().Find(main.Id)!.Links);
    }

    [Fact]
    public void CopiedImportPointsToCopies()
    {
        var library = Library();
        var (main, other) = (Script(library, "Основной"), Script(library, "Другой"));
        library.SetLink(main.Id, To(other, ScriptLinkType.NextStep));
        var json = LibraryExchange.Serialize(LibraryExchange.Export(library, [main.Id, other.Id]).Package);
        var package = LibraryExchange.Parse(json);

        LibraryExchange.Import(package, library, package.Items.ToDictionary(i => i.Id, _ => ImportAction.Copy),
            name => new MappedConnection(null, name));

        var copies = library.GetAll().Where(s => s.Id != main.Id && s.Id != other.Id).ToList();
        var copiedMain = copies.Single(s => s.Name.StartsWith("Основной"));
        var copiedOther = copies.Single(s => s.Name.StartsWith("Другой"));
        Assert.Equal(copiedOther.Id, Assert.Single(copiedMain.Links).ScriptId);
        Assert.Equal(other.Id, Assert.Single(library.Find(main.Id)!.Links).ScriptId);
    }

    [Fact]
    public void ExportWarnsAboutLeftOutScriptsAndUpdateKeepsOwnLinks()
    {
        var sender = Library();
        var (main, sent) = (Script(sender, "Основной"), Script(sender, "Присланный"));
        sender.SetLink(main.Id, To(sent));
        var export = LibraryExchange.Export(sender, [main.Id]);

        Assert.Contains(export.Warnings, w => w.Contains("«Присланный»"));
        Assert.Single(export.Package.Scripts);

        var receiver = Library("b");
        receiver.Save(new LibraryScript { Id = main.Id, Name = "Основной", Sql = "SELECT 0" });
        var own = Script(receiver, "Мой");
        receiver.SetLink(main.Id, To(own));

        LibraryExchange.Import(export.Package, receiver, new Dictionary<Guid, ImportAction> { [main.Id] = ImportAction.Update },
            name => new MappedConnection(null, name));

        Assert.Equal(new[] { sent.Id, own.Id }, receiver.Find(main.Id)!.Links.Select(l => l.ScriptId));
    }

    private static LibraryChain Chain(ScriptLibrary library, LibraryScript step) =>
        library.SaveChain(new LibraryChain { Name = "Цепочка", Steps = [new ChainStep { ScriptId = step.Id }] });

    [Fact]
    public void ChainHasOwnLinks()
    {
        var library = Library();
        var (step, other) = (Script(library, "Шаг"), Script(library, "Откат"));
        var chain = Chain(library, step);

        library.SetLink(chain.Id, To(other, ScriptLinkType.Rollback));

        Assert.Equal(other.Id, Assert.Single(Library().LinksOf(chain.Id)!).ScriptId);
        Assert.Equal(chain.Id, Assert.Single(library.LinkingTo(other.Id)).Id);
        Assert.Empty(library.LinksOf(step.Id)!);

        library.Delete(other.Id);

        Assert.Empty(Library().LinksOf(chain.Id)!);
    }

    [Fact]
    public void RemovingChainLinkKeepsScript()
    {
        var library = Library();
        var (step, other) = (Script(library, "Шаг"), Script(library, "Другой"));
        var chain = Chain(library, step);
        library.SetLink(chain.Id, To(other));

        library.RemoveLink(chain.Id, other.Id);

        Assert.Empty(library.LinksOf(chain.Id)!);
        Assert.NotNull(library.Find(other.Id));
    }

    [Fact]
    public void ChainLinksTravelWithExchange()
    {
        var library = Library();
        var (step, other) = (Script(library, "Шаг"), Script(library, "Другой"));
        var chain = Chain(library, step);
        library.SetLink(chain.Id, To(other, ScriptLinkType.Fix, "ИИН 000000000000"));

        var alone = LibraryExchange.Export(library, [chain.Id]);
        Assert.Contains(alone.Warnings, w => w.Contains("«Другой»"));
        Assert.Contains(alone.Warnings, w => w.Contains("ИИН"));

        var package = LibraryExchange.Parse(LibraryExchange.Serialize(
            LibraryExchange.Export(library, [chain.Id, other.Id]).Package));
        LibraryExchange.Import(package, library, package.Items.ToDictionary(i => i.Id, _ => ImportAction.Copy),
            name => new MappedConnection(null, name));

        var copiedChain = library.GetChains().Single(c => c.Id != chain.Id);
        var copiedOther = library.GetAll().Single(s => s.Id != other.Id && s.Name.StartsWith("Другой"));
        Assert.Equal(copiedOther.Id, Assert.Single(copiedChain.Links).ScriptId);
    }

    [Fact]
    public void DamagedLinksInFileAreRejected()
    {
        var library = Library();
        var (main, other) = (Script(library, "Основной"), Script(library, "Другой"));
        library.SetLink(main.Id, To(other, ScriptLinkType.Fix));
        var json = LibraryExchange.Serialize(LibraryExchange.Export(library, [main.Id]).Package);

        Assert.Throws<InvalidDataException>(() => LibraryExchange.Parse(json.Replace("\"Fix\"", "99")));
    }
}

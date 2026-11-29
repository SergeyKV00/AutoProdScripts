using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Regions;

namespace AutoProdScripts.Core.Tests;

public sealed class SettingsExchangeTests : IDisposable
{
    private sealed class MemorySecrets : ISecretStore
    {
        public readonly Dictionary<string, string> Items = new();
        public bool TrySave(string key, string secret) { Items[key] = secret; return true; }
        public string? Load(string key) => Items.GetValueOrDefault(key);
        public void Delete(string key) => Items.Remove(key);
    }

    private readonly string _directory = Directory.CreateTempSubdirectory("apsq-settings-").FullName;
    private readonly MemorySecrets _secrets = new();

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private ConnectionStore Store(string name = "mine") => new(Path.Combine(_directory, name), _secrets);

    private static DbConnectionProfile Profile() => new()
    {
        Name = "Кластер A",
        Server = "server-a",
        AuthMode = DbAuthMode.SqlLogin,
        UserName = "ivan_login",
        AllowDataChanges = true,
        Group = "PROD",
        ExtraParameters = "Multi Subnet Failover=True;User ID=hidden_user;Password=hidden_pass;AttachDbFilename=c:\\x.mdf"
    };

    private static string Pack(params SharedConnection[] connections) =>
        LibraryExchange.Serialize(new LibraryPackage { Connections = connections.ToList() });

    [Fact]
    public void FileHasNoLoginPasswordOrUnsafeParameters()
    {
        var store = Store();
        store.Save(Profile(), "secret_password");
        var json = Pack(SettingsExchange.Share(store.GetAll()[0]));

        Assert.DoesNotContain("ivan_login", json);
        Assert.DoesNotContain("secret_password", json);
        Assert.DoesNotContain("hidden_", json);
        Assert.DoesNotContain("mdf", json);
        Assert.DoesNotContain("AllowDataChanges", json);
        Assert.Contains("server-a", json);
        Assert.Contains("multi subnet failover", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ForeignFileIsCleanedAndBrokenEntriesAreRejected()
    {
        var dirty = new SharedConnection { Name = "x", Server = "s", ExtraParameters = "Password=p;Packet Size=4096" };
        var parsed = LibraryExchange.Parse(Pack(dirty));
        Assert.DoesNotContain("password", parsed.Connections![0].ExtraParameters, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<InvalidDataException>(() => LibraryExchange.Parse(Pack(new SharedConnection { Name = "x" })));
        Assert.Throws<InvalidDataException>(() => LibraryExchange.Parse(LibraryExchange.Serialize(
            new LibraryPackage { Regions = [new SharedRegion { Code = "a b" }] })));
    }

    [Fact]
    public void ImportAddsCopiesAndMapsRegions()
    {
        var store = Store();
        store.Save(Profile(), "secret_password");
        var incoming = SettingsExchange.Share(store.GetAll()[0]);
        Assert.Equal(ImportState.Identical, SettingsExchange.StateOf(incoming, store.GetAll()));

        var result = SettingsExchange.ImportConnections([(incoming, ImportAction.Copy)], store);
        var copy = store.GetAll().Single(p => p.Name != "Кластер A");
        Assert.Equal(1, result.Added);
        Assert.Equal(string.Empty, copy.UserName);
        Assert.False(copy.AllowDataChanges);
        Assert.Null(store.LoadPassword(copy.Id));

        var regions = new RegionStore(_directory);
        SettingsExchange.ImportRegions([new() { Code = "ast", ConnectionName = "Кластер A" }], regions, store.GetAll(), result.Names);
        Assert.Equal(copy.Id, Assert.Single(regions.GetAll()).ConnectionId);
    }

    [Fact]
    public void ChangedServerDropsSavedLoginAndWritePermission()
    {
        var store = Store();
        store.Save(Profile(), "secret_password");
        var id = store.GetAll()[0].Id;
        var incoming = SettingsExchange.Share(store.GetAll()[0]);
        incoming.CommandTimeoutSeconds = 5;
        SettingsExchange.ImportConnections([(incoming, ImportAction.Update)], store);
        Assert.Equal("ivan_login", store.GetAll()[0].UserName);
        Assert.Equal("secret_password", store.LoadPassword(id));
        Assert.True(store.GetAll()[0].AllowDataChanges);

        incoming.Server = "other-server";
        Assert.Equal(ImportState.Different, SettingsExchange.StateOf(incoming, store.GetAll()));
        SettingsExchange.ImportConnections([(incoming, ImportAction.Update)], store);
        var moved = Assert.Single(store.GetAll());
        Assert.Equal(id, moved.Id);
        Assert.Equal(string.Empty, moved.UserName);
        Assert.False(moved.AllowDataChanges);
        Assert.Null(store.LoadPassword(id));
    }

    [Fact]
    public void MergeReplacesOnlyChosenAliases()
    {
        var mine = new CompletionAliases { Tables = [new() { Table = "T", Alias = "a" }, new() { Table = "U", Alias = "u" }] };
        var merged = SettingsExchange.Merge(mine, [new() { Table = "t", Alias = "b" }], [new() { Shortcut = "s", Text = "SELECT" }]);

        Assert.Equal("b", merged.AliasFor(null, "T"));
        Assert.Equal("u", merged.AliasFor(null, "U"));
        Assert.Single(merged.Snippets);
        Assert.Equal("a", mine.AliasFor(null, "T"));
    }
}

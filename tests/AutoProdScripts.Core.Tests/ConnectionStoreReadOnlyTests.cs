using AutoProdScripts.Core.Connections;

namespace AutoProdScripts.Core.Tests;

public sealed class ConnectionStoreReadOnlyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aps-readonly-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_directory, "connections.json");

    private sealed class Secrets : ISecretStore
    {
        public int Changes { get; private set; }
        public bool TrySave(string key, string secret) => ++Changes > 0;
        public string? Load(string key) => null;
        public void Delete(string key) => Changes++;
    }

    public ConnectionStoreReadOnlyTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void OldFileIsMigratedOnlyInMemory()
    {
        const string text = """[ { "Name": "a", "Server": "s1", "Environment": "Test", "CommandTimeoutSeconds": 60 } ]""";
        File.WriteAllText(FilePath, text);
        var time = File.GetLastWriteTimeUtc(FilePath);

        var profile = Assert.Single(ConnectionStore.OpenReadOnly(_directory, new Secrets()).GetAll());

        Assert.Equal("TEST", profile.Group);
        Assert.Equal(0, profile.CommandTimeoutSeconds);
        Assert.Equal(text, File.ReadAllText(FilePath));
        Assert.Equal(time, File.GetLastWriteTimeUtc(FilePath));
        Assert.Equal([FilePath], Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData("[ { \"Name\": \"секрет-в-файле\", ")]
    [InlineData("[ null ]")]
    public void BrokenFileStaysAndGivesError(string text)
    {
        File.WriteAllText(FilePath, text);

        var error = Assert.Throws<InvalidDataException>(() => ConnectionStore.OpenReadOnly(_directory, new Secrets()));

        Assert.Contains("повреждён", error.Message);
        Assert.DoesNotContain("секрет", error.Message);
        Assert.Equal(text, File.ReadAllText(FilePath));
        Assert.Equal([FilePath], Directory.GetFiles(_directory));
    }

    [Fact]
    public void MissingFileGivesEmptyListAndIsNotCreated()
    {
        Assert.Empty(ConnectionStore.OpenReadOnly(_directory, new Secrets()).GetAll());
        Assert.Empty(ConnectionStore.OpenReadOnly(Path.Combine(_directory, "нет"), new Secrets()).GetAll());
        Assert.Empty(Directory.GetFileSystemEntries(_directory));
    }

    [Fact]
    public void ChangesAreRefusedBeforeTouchingSecrets()
    {
        new ConnectionStore(_directory, new Secrets()).Save(new DbConnectionProfile { Name = "a", Server = "s", Group = "G" }, null);
        var before = File.ReadAllText(FilePath);
        var secrets = new Secrets();
        var store = ConnectionStore.OpenReadOnly(_directory, secrets);
        var id = store.GetAll().Single().Id;

        Assert.Throws<InvalidOperationException>(() => store.Save(new DbConnectionProfile { Name = "b", Server = "s" }, "p"));
        Assert.Throws<InvalidOperationException>(() => store.Delete(id));
        Assert.Throws<InvalidOperationException>(() => store.Duplicate(id));
        Assert.Throws<InvalidOperationException>(() => store.Rename(id, "b"));
        Assert.Throws<InvalidOperationException>(() => store.RenameGroup("G", "H"));
        Assert.Equal(0, secrets.Changes);
        Assert.Equal(before, File.ReadAllText(FilePath));
    }

    [Fact]
    public void FileOpenedByAnotherProcessIsStillRead()
    {
        File.WriteAllText(FilePath, """[ { "Name": "a", "Server": "s1" } ]""");
        using var other = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

        Assert.Single(ConnectionStore.OpenReadOnly(_directory, new Secrets()).GetAll());
    }
}

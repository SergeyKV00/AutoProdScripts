using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;

namespace AutoProdScripts.Core.Tests;

/// <summary>Временная папка с подключениями, политикой и историей. Настоящие настройки не трогаются.</summary>
internal sealed class AiSandbox : IDisposable
{
    public const string Password = "Выдуманный-Pa55";

    public sealed class Secrets : ISecretStore
    {
        public bool TrySave(string key, string secret) => true;
        public string? Load(string key) => Password;
        public void Delete(string key) { }
    }

    public AiSandbox()
    {
        System.IO.Directory.CreateDirectory(Directory);
        Policies = new AiPolicyStore(Directory);
        History = new AiHistoryStore(HistoryPath);
        Access = new AiAccess(Policies, () => ConnectionStore.OpenReadOnly(Directory, new Secrets()));
    }

    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "aps-ai-" + Guid.NewGuid().ToString("N"));
    public string HistoryPath => Path.Combine(Directory, "ai-history.db");
    public string PolicyPath => Path.Combine(Directory, "ai-policy.json");
    public string ConnectionsPath => Path.Combine(Directory, "connections.json");
    public AiPolicyStore Policies { get; }
    public AiHistoryStore History { get; }
    public AiAccess Access { get; }

    public DbConnectionProfile Add(string name, string server, Action<DbConnectionProfile>? change = null)
    {
        var profile = new DbConnectionProfile { Name = name, Server = server };
        change?.Invoke(profile);
        new ConnectionStore(Directory, new Secrets()).Save(profile, null);
        return profile;
    }

    public void Allow(DbConnectionProfile profile, bool definitions = false, params string[] databases)
    {
        var policy = Policies.Load().Policy;
        policy.Connections.RemoveAll(c => c.ConnectionId == profile.Id);
        policy.Connections.Add(new AiConnectionRule
        {
            ConnectionId = profile.Id,
            ServerFingerprint = AiServerFingerprint.Of(profile),
            Databases = [.. databases],
            AllowObjectDefinitions = definitions
        });
        Policies.Save(policy);
    }

    public void Dispose()
    {
        History.Dispose();
        System.IO.Directory.Delete(Directory, recursive: true);
    }
}

public sealed class AiPolicyTests : IDisposable
{
    private readonly AiSandbox _box = new();

    public void Dispose() => _box.Dispose();

    [Fact]
    public void NothingIsAllowedByDefault()
    {
        _box.Add("a", "srv");

        var access = _box.Access.Load();

        Assert.Empty(access.ConnectionNames());
        Assert.Throws<AiDeniedException>(() => access.Connection("a"));
        Assert.False(File.Exists(_box.PolicyPath));
        Assert.False(new AiConnectionRule().AllowObjectDefinitions);
    }

    [Fact]
    public void OnlyListedDatabaseIsAllowed()
    {
        _box.Allow(_box.Add("a", "srv"), databases: "Sales");
        _box.Add("b", "srv");

        var access = _box.Access.Load();

        Assert.Equal(["a"], access.ConnectionNames());
        Assert.Equal("Sales", access.Database(" A ", "sales").Database);
        Assert.Throws<AiDeniedException>(() => access.Database("a", "master"));
        // Запрещённое подключение не отличить от несуществующего.
        Assert.Equal(
            Assert.Throws<AiDeniedException>(() => access.Database("нет", "Sales")).Message,
            Assert.Throws<AiDeniedException>(() => access.Database("b", "Sales")).Message);
    }

    [Fact]
    public void ColumnRulesAreSavedAndChecked()
    {
        var profile = _box.Add("a", "srv");
        _box.Allow(profile, databases: "Sales");
        var policy = _box.Policies.Load().Policy;
        var column = new AiColumnRule { Database = "Sales", Schema = "dbo", Table = "T", Column = "Iin", Date = DateTimeOffset.UnixEpoch };
        policy.Connections[0].Exceptions.Add(column);
        policy.Connections[0].ForcedMasks.Add(new AiColumnRule { Database = "Sales", Schema = "dbo", Table = "T", Column = "Code" });
        _box.Policies.Save(policy);

        var rule = _box.Access.Load().Connection("a").Rule;
        Assert.Equal(("Iin", DateTimeOffset.UnixEpoch), (Assert.Single(rule.Exceptions).Column, rule.Exceptions[0].Date));
        Assert.Equal("Code", Assert.Single(rule.ForcedMasks).Column);

        // Правило без имени колонки закрывает доступ, а не пропускается.
        File.WriteAllText(_box.PolicyPath, File.ReadAllText(_box.PolicyPath).Replace("\"Code\"", "\"\""));
        Assert.NotNull(_box.Policies.Load().Error);
    }

    [Fact]
    public void ChangedAddressClosesAccessUntilAllowedAgain()
    {
        var profile = _box.Add("a", "srv");
        _box.Allow(profile, databases: "Sales");

        foreach (var change in new Action<DbConnectionProfile>[]
                 {
                     p => p.Server = "other", p => p.Port = 1500, p => p.ExtraParameters = "Failover Partner=other"
                 })
        {
            var changed = profile.Clone();
            change(changed);
            new ConnectionStore(_box.Directory, new AiSandbox.Secrets()).Save(changed, null);

            Assert.Empty(_box.Access.Load().ConnectionNames());
            var error = Assert.Throws<AiDeniedException>(() => _box.Access.Load().Database("a", "Sales"));
            Assert.DoesNotContain("other", error.Message);
        }

        var last = Assert.Single(ConnectionStore.OpenReadOnly(_box.Directory, new AiSandbox.Secrets()).GetAll());
        _box.Allow(last, databases: "Sales");
        Assert.Equal(["a"], _box.Access.Load().ConnectionNames());
    }

    [Fact]
    public void RenamingKeepsAccessAndCopyHasNone()
    {
        var profile = _box.Add("a", "srv");
        _box.Allow(profile, databases: "Sales");
        var store = new ConnectionStore(_box.Directory, new AiSandbox.Secrets());
        store.Rename(profile.Id, "новое имя");
        store.Duplicate(profile.Id);

        Assert.Equal(["новое имя"], _box.Access.Load().ConnectionNames());
    }

    [Theory]
    [InlineData("не json")]
    [InlineData("null")]
    [InlineData("""{ "Format": 2, "Version": 5, "Connections": [] }""")]
    [InlineData("""{ "Format": 1, "Version": 5, "Connections": null }""")]
    [InlineData("""{ "Format": 1, "Version": 5, "Connections": [ null ] }""")]
    [InlineData("""{ "Format": 1, "Version": 5, "Connections": [ { "ConnectionId": "00000000-0000-0000-0000-000000000000" } ] }""")]
    public void UnreadablePolicyClosesEverything(string text)
    {
        _box.Allow(_box.Add("a", "srv"), databases: "Sales");
        File.WriteAllText(_box.PolicyPath, text);

        Assert.NotNull(_box.Policies.Load().Error);
        Assert.Throws<AiDeniedException>(() => _box.Access.Load().ConnectionNames());
        Assert.Throws<AiDeniedException>(() => _box.Access.Load().Database("a", "Sales"));
        Assert.Equal(text, File.ReadAllText(_box.PolicyPath));

        // Новая политика не затирает нечитаемую.
        _box.Policies.Save(new AiPolicy());
        Assert.Equal(text, File.ReadAllText(Assert.Single(Directory.GetFiles(_box.Directory, "ai-policy.json.broken-*"))));
    }

    [Fact]
    public void EachSaveRaisesVersion()
    {
        Assert.Equal(1, _box.Policies.Save(new AiPolicy()));
        Assert.Equal(2, _box.Policies.Save(new AiPolicy()));
        Assert.Equal(2, _box.Access.Load().PolicyVersion);
        Assert.False(File.Exists(_box.PolicyPath + ".tmp"));
    }

    [Fact]
    public void AccessDoesNotChangeConnectionsFile()
    {
        const string text = """[ { "Id": "11111111-1111-1111-1111-111111111111", "Name": "a", "Server": "s", "Environment": "Test" } ]""";
        File.WriteAllText(_box.ConnectionsPath, text);
        _box.Allow(new DbConnectionProfile { Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), Name = "a", Server = "s" }, databases: "d");

        Assert.Equal(["a"], _box.Access.Load().ConnectionNames());
        Assert.Equal(text, File.ReadAllText(_box.ConnectionsPath));

        File.WriteAllText(_box.ConnectionsPath, "сломан");
        Assert.Throws<AiDeniedException>(() => _box.Access.Load().ConnectionNames());
        Assert.Equal("сломан", File.ReadAllText(_box.ConnectionsPath));
    }

    [Theory]
    [InlineData(AiCallSource.Chat, "AutoProdScripts AI Chat")]
    [InlineData(AiCallSource.Mcp, "AutoProdScripts MCP")]
    public void ConnectionStringTakesDatabaseAndSource(AiCallSource source, string application)
    {
        _box.Allow(_box.Add("a", "srv", p =>
        {
            p.AuthMode = DbAuthMode.SqlLogin;
            p.UserName = "u";
            p.Database = "Other";
            p.ExtraParameters = "Application Name=Чужое";
        }), databases: "Sales");
        var access = _box.Access.Load();

        var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
            access.ConnectionString(access.Database("a", "Sales"), new AiCallContext(source, Guid.NewGuid())));

        Assert.Equal(application, builder.ApplicationName);
        Assert.Equal("Sales", builder.InitialCatalog);
        Assert.Equal(AiSandbox.Password, builder.Password);
    }
}

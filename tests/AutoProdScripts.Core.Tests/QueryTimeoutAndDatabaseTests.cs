using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Tests;

public sealed class QueryTimeoutTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "aps-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void NewConnectionAndRequestHaveNoLimit()
    {
        Assert.Equal(0, new DbConnectionProfile().CommandTimeoutSeconds);
        Assert.Equal(0, new QueryRequest { ConnectionString = "x", Sql = "SELECT 1" }.CommandTimeoutSeconds);
    }

    [Theory]
    [InlineData(60, 0)]
    [InlineData(300, 300)]
    public void OldDefaultIsRemovedOnce(int stored, int expected)
    {
        Directory.CreateDirectory(_directory);
        var file = Path.Combine(_directory, "connections.json");
        File.WriteAllText(file, $$"""[{"Name":"A","Server":"srv","CommandTimeoutSeconds":{{stored}}}]""");

        var store = new ConnectionStore(_directory, new NoSecrets());
        Assert.Equal(expected, Assert.Single(store.GetAll()).CommandTimeoutSeconds);
        Assert.DoesNotContain("\"CommandTimeoutSeconds\"", File.ReadAllText(file));

        // 60, заданные уже после переноса, остаются.
        var profile = store.GetAll()[0];
        profile.CommandTimeoutSeconds = 60;
        store.Save(profile, null);
        Assert.Equal(60, new ConnectionStore(_directory, new NoSecrets()).GetAll()[0].CommandTimeoutSeconds);
    }

    [Fact]
    public void OldDefaultInExchangeFileIsRemoved()
    {
        var shared = new SharedConnection { Name = "A", Server = "srv", LegacyCommandTimeoutSeconds = 60 };

        SettingsExchange.Check(new LibraryPackage { Connections = [shared] });

        Assert.Equal(0, shared.CommandTimeoutSeconds);
        Assert.Null(shared.LegacyCommandTimeoutSeconds);
    }

    private sealed class NoSecrets : ISecretStore
    {
        public bool TrySave(string key, string secret) => true;
        public string? Load(string key) => null;
        public void Delete(string key) { }
    }
}

public class UseDatabaseTests
{
    [Theory]
    [InlineData("SELECT 1", null)]
    [InlineData("USE a\r\nSELECT 1", "a")]
    [InlineData("USE a\r\nGO\r\nUSE [My Base];\r\nSELECT 1", "My Base")]
    [InlineData("IF 1 = 0 BEGIN USE a END", null)]
    [InlineData("USE a; IF 1 = 0 BEGIN USE b END", null)]
    public void KnowsFinalDatabaseOnlyForPlainUse(string sql, string? expected) =>
        Assert.Equal(expected, ReadOnlyValidator.Analyze(sql).FinalDatabase);

    private static Task<QueryResult> Run(string sql, params SqlParameterValue[] parameters) =>
        QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = LocalDbFactAttribute.ConnectionString,
            Sql = sql,
            Parameters = parameters
        }, default);

    [LocalDbTheory]
    [InlineData("SELECT 1", null)]
    [InlineData("USE master", "master")]
    [InlineData("IF 1 = 1 BEGIN USE master END", "master")]
    [InlineData("IF 1 = 0 BEGIN USE master END", null)]
    [InlineData("USE master; SELECT 1/0", "master")]
    public async Task ReportsDatabaseSwitch(string sql, string? expected) =>
        Assert.Equal(expected, (await Run(sql)).Database);

    // Пакет с параметрами идёт через sp_executesql, и сервер возвращает базу назад.
    [LocalDbFact]
    public async Task ReportsUseInBatchWithParameters() =>
        Assert.Equal("master", (await Run("USE master; SELECT @a", new SqlParameterValue("@a", SqlParameterKind.Int, "1"))).Database);
}

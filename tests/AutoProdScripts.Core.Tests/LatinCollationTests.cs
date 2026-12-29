using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Explorer;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Tests;

/// <summary>Русские подписи каталога в базе с латинской сортировкой: без N'…' вместо них приходят знаки вопроса.</summary>
public sealed class LatinCollationTests : IAsyncLifetime
{
    private readonly string _database = "aps_latin_" + Guid.NewGuid().ToString("N");
    private readonly string _connectionString;

    public LatinCollationTests() =>
        _connectionString = new SqlConnectionStringBuilder(LocalDbFactAttribute.ConnectionString)
        {
            InitialCatalog = _database, Pooling = false
        }.ConnectionString;

    public async Task InitializeAsync()
    {
        if (new LocalDbFactAttribute().Skip is not null)
            return;
        await RunAsync(LocalDbFactAttribute.ConnectionString, $"CREATE DATABASE {_database} COLLATE Latin1_General_CI_AS");
        foreach (var sql in new[]
                 {
                     "CREATE TABLE dbo.T (Id int NOT NULL CONSTRAINT PK_T PRIMARY KEY, Code int NOT NULL CONSTRAINT UQ_T UNIQUE, "
                     + "Parent int NULL CONSTRAINT FK_T REFERENCES dbo.T (Id))",
                     "CREATE INDEX IX_T ON dbo.T (Parent)",
                     "ALTER INDEX IX_T ON dbo.T DISABLE",
                     "CREATE TRIGGER dbo.TR_T ON dbo.T AFTER INSERT AS RETURN",
                     "DISABLE TRIGGER dbo.TR_T ON dbo.T",
                     "CREATE TRIGGER TR_Db ON DATABASE FOR CREATE_VIEW AS RETURN",
                     "DISABLE TRIGGER TR_Db ON DATABASE",
                     "CREATE FUNCTION dbo.Scalar() RETURNS int AS BEGIN RETURN 1 END",
                     "CREATE FUNCTION dbo.Inline1() RETURNS TABLE AS RETURN SELECT 1 AS a",
                     "CREATE FUNCTION dbo.Multi() RETURNS @r TABLE (a int) AS BEGIN RETURN END",
                     "CREATE APPLICATION ROLE AppRole WITH PASSWORD = 'Выдуманный-Pa55-1'"
                 })
            await RunAsync(_connectionString, sql);
    }

    public async Task DisposeAsync()
    {
        if (new LocalDbFactAttribute().Skip is null)
            await RunAsync(LocalDbFactAttribute.ConnectionString, $"""
                IF DB_ID('{_database}') IS NOT NULL
                BEGIN
                    ALTER DATABASE {_database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE {_database};
                END
                """);
    }

    private static async Task RunAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    [LocalDbFact]
    public async Task CatalogCaptionsAreReadable()
    {
        var table = new DbObjectInfo(DbObjectKind.Table, "T", "dbo");
        async Task<Dictionary<string, string?>> Children(DbObjectKind kind) =>
            (await SqlServerMetadata.Instance.GetChildrenAsync(_connectionString, table, kind, default)).ToDictionary(o => o.Name, o => o.Detail);
        async Task<Dictionary<string, string?>> Objects(DbObjectKind kind) =>
            (await SqlServerMetadata.Instance.GetObjectsAsync(_connectionString, kind, default)).ToDictionary(o => o.Name, o => o.Detail);

        var keys = await Children(DbObjectKind.Key);
        Assert.Equal(("первичный", "уникальный", "внешний → dbo.T"), (keys["PK_T"], keys["UQ_T"], keys["FK_T"]));

        var indexes = await Children(DbObjectKind.Index);
        Assert.Equal(("clustered, уникальный", "nonclustered, отключён"), (indexes["PK_T"], indexes["IX_T"]));
        Assert.Equal("отключён", (await Children(DbObjectKind.TableTrigger))["TR_T"]);
        Assert.Equal("отключён", (await Objects(DbObjectKind.Trigger))["TR_Db"]);
        Assert.Equal("роль приложения", (await Objects(DbObjectKind.Role))["AppRole"]);

        var functions = await Objects(DbObjectKind.Function);
        Assert.Equal(("скалярная", "табличная", "табличная"), (functions["Scalar"], functions["Inline1"], functions["Multi"]));
    }

    [LocalDbFact]
    public async Task AiToolTellsKeysApart()
    {
        using var box = new AiSandbox();
        box.Allow(box.Add("Учебная", @"(localdb)\MSSQLLocalDB"), databases: _database);

        var result = await new AiToolService(box.Access, box.History).DescribeTableAsync(
            new AiCallContext(AiCallSource.Mcp, Guid.NewGuid()), "Учебная", _database, "dbo", "T", default);

        Assert.True(result.Status == AiCallStatus.Ok, result.Error);
        Assert.Equal([new("FK_T", "внешний → dbo.T"), new("PK_T", "первичный"), new("UQ_T", "уникальный")],
            result.Data!.Keys.OrderBy(k => k.Name));
    }
}

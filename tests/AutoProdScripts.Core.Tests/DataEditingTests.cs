using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Sql;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Tests;

public class DataEditingValidatorTests
{
    private static SqlAnalysis Edit(string sql) => ReadOnlyValidator.Analyze(sql, SqlAccess.DataChanges);

    [Theory]
    [InlineData("INSERT INTO dbo.T (a) VALUES (1)", "INSERT")]
    [InlineData("UPDATE dbo.T SET a = 1 WHERE id = 1", "UPDATE")]
    [InlineData("DELETE FROM dbo.T WHERE id = 1", "DELETE")]
    [InlineData("MERGE dbo.T AS t USING dbo.S AS s ON t.id = s.id WHEN MATCHED THEN UPDATE SET a = s.a;", "MERGE")]
    [InlineData("IF 1 = 1 BEGIN DELETE dbo.T WHERE id = 1 END", "DELETE")]
    public void AllowsDataChangesOnlyInEditingMode(string sql, string operation)
    {
        var analysis = Edit(sql);

        Assert.True(analysis.IsAllowed, string.Join("; ", analysis.Violations));
        Assert.Equal(operation, Assert.Single(analysis.Changes).Operation);
        Assert.False(ReadOnlyValidator.Analyze(sql).IsAllowed);
    }

    [Theory]
    [InlineData("DROP TABLE dbo.T")]
    [InlineData("TRUNCATE TABLE dbo.T")]
    [InlineData("CREATE TABLE dbo.T (a int)")]
    [InlineData("ALTER TABLE dbo.T ADD b int")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.T")]
    [InlineData("EXEC dbo.Procedure1")]
    [InlineData("INSERT INTO dbo.T EXEC dbo.Procedure1")]
    [InlineData("EXEC ('DELETE dbo.T')")]
    [InlineData("COMMIT")]
    [InlineData("BEGIN TRAN; DELETE dbo.T; COMMIT")]
    [InlineData("UPDATE srv.db.dbo.T SET a = 1")]
    [InlineData("UPDATE x SET a = 1 FROM srv.db.dbo.T AS x")]
    [InlineData("WITH c AS (SELECT * FROM srv.db.dbo.T) DELETE FROM c")]
    [InlineData("DELETE dbo.T OUTPUT deleted.a INTO srv.db.dbo.Log")]
    [InlineData("DELETE OPENQUERY(srv, 'SELECT * FROM T')")]
    [InlineData("INSERT dbo.T SELECT * FROM (DELETE dbo.S OUTPUT deleted.a) AS d")]
    [InlineData("SET XACT_ABORT OFF; DELETE dbo.T")]
    [InlineData("DELETE dbo.T WITH (TABLOCKX)")]
    public void KeepsDangerousThingsForbidden(string sql) => Assert.False(Edit(sql).IsAllowed);

    [Theory]
    [InlineData("SELECT * FROM dbo.T")]
    [InlineData("CREATE TABLE #t (a int); INSERT #t VALUES (1); UPDATE x SET a = 2 FROM #t AS x; DELETE #t")]
    [InlineData("DECLARE @t TABLE (a int); INSERT @t VALUES (1); DELETE FROM @t")]
    public void TemporaryDataIsNotAChange(string sql)
    {
        var analysis = Edit(sql);

        Assert.True(analysis.IsAllowed);
        Assert.False(analysis.ModifiesData);
    }

    [Theory]
    [InlineData("UPDATE dbo.T SET a = 1", "без WHERE")]
    [InlineData("DELETE FROM dbo.T", "без WHERE")]
    [InlineData("MERGE dbo.T AS t USING dbo.S AS s ON t.id = s.id WHEN NOT MATCHED BY SOURCE THEN DELETE;",
        "затрагивает все строки, которых нет в источнике")]
    public void WarnsAboutWholeTableChanges(string sql, string warning) =>
        Assert.Equal(warning, Assert.Single(Edit(sql).Changes).Warning);

    [Fact]
    public void ResolvesAliasAndDatabase()
    {
        var change = Assert.Single(Edit("USE Sales\r\nUPDATE o SET a = 1 FROM dbo.Orders AS o WHERE o.id = 1").Changes);

        Assert.Equal("dbo.Orders", change.Table);
        Assert.Equal("Sales", change.Database);
        Assert.Equal(2, change.Line);
        Assert.Null(change.Warning);
    }

    [Fact]
    public void ReportsOutputIntoPermanentTable()
    {
        var changes = Edit("DELETE #t OUTPUT deleted.a INTO dbo.Log").Changes;

        Assert.Equal(("OUTPUT INTO", "dbo.Log"), (changes[0].Operation, changes[0].Table));
    }

    [Theory]
    [InlineData("UPDATE dbo.T SET a = 1 WHERE id = @id")]
    [InlineData("DECLARE @a int = 1\r\nUPDATE dbo.T SET a = @a WHERE id = @id")]
    [InlineData("DECLARE @id int = 1\r\nGO\r\nDELETE dbo.T WHERE id = @id")]
    [InlineData("SELECT @x\r\nGO\r\nDELETE dbo.T WHERE id = 1")]
    [InlineData("DELETE dbo.T\r\nWHERE id = 1 --? #One#")]
    [InlineData("--?{ #Run#\r\nDELETE dbo.T WHERE id = 1\r\n--?}")]
    public void RefusesChangesWithParametersOrConditions(string sql) => Assert.False(Edit(sql).IsAllowed);

    [Fact]
    public void AllowsDeclaredVariables() =>
        Assert.True(Edit("DECLARE @id int = 1\r\nDELETE dbo.T WHERE id = @id").IsAllowed);

    [Fact]
    public void ParametersDoNotMatterWithoutChanges() =>
        Assert.True(Edit("CREATE TABLE #t (a int); INSERT #t VALUES (@a) --?").IsAllowed);

    [Theory]
    [InlineData("DELETE dbo.T WHERE id = 1", true)]
    [InlineData("DELETE dbo.T WHERE id = 2", false)]
    [InlineData("WHERE id = 3", false)]
    public void ChecksSelectionAgainstWholeScript(string selected, bool allowed)
    {
        const string script = "SELECT @p\r\nDELETE dbo.T WHERE id = 1\r\n--?{ #Two#\r\nDELETE dbo.T WHERE id = 2\r\n--?}\r\n"
                              + "DELETE dbo.T\r\nWHERE id = 3 --? #Three#";

        var conflict = DataEditingRules.Conflict(script, script.IndexOf(selected, StringComparison.Ordinal), selected.Length);

        Assert.Equal(allowed, conflict is null);
    }

    [Fact]
    public void SelectionWithoutItsDeclareHasParameter()
    {
        const string script = "DECLARE @id int = 1\r\nDELETE dbo.T WHERE id = @id";
        var start = script.IndexOf("DELETE", StringComparison.Ordinal);

        Assert.NotNull(DataEditingRules.Conflict(script, start, script.Length - start));
        Assert.Null(DataEditingRules.Conflict(script, 0, script.Length));
    }

    [Fact]
    public void PolicyNeedsBothSwitches()
    {
        var allowed = new DbConnectionProfile { AllowDataChanges = true };

        Assert.True(DataEditingPolicy.Allows(true, allowed));
        Assert.False(DataEditingPolicy.Allows(false, allowed));
        Assert.False(DataEditingPolicy.Allows(true, new DbConnectionProfile()));
        Assert.False(DataEditingPolicy.Allows(true, new DbConnectionProfile { AllowDataChanges = true, ReadOnlyIntent = true }));
        Assert.False(DataEditingPolicy.Allows(true, null));
    }
}

public sealed class DataEditingRunnerTests : IDisposable
{
    private readonly string _table = "dbo.EditTest_" + Guid.NewGuid().ToString("N");
    private bool _created;

    private static void Execute(string sql)
    {
        using var connection = new SqlConnection(LocalDbFactAttribute.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private void Create()
    {
        Execute($"CREATE TABLE {_table} (id int PRIMARY KEY, a int); INSERT {_table} VALUES (1, 0), (2, 0), (3, 0)");
        _created = true;
    }

    public void Dispose()
    {
        if (_created)
            Execute($"DROP TABLE {_table}");
    }

    private Task<QueryResult> Run(string sql, bool allow = true, int maxRows = 100, CancellationToken token = default) =>
        QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = LocalDbFactAttribute.ConnectionString,
            Sql = sql.Replace("{T}", _table),
            MaxRows = maxRows,
            CommandTimeoutSeconds = 30,
            AllowDataChanges = allow
        }, token);

    private async Task<int> Sum()
    {
        var result = await Run("SELECT SUM(a) FROM {T}", allow: false);
        return (int)result.ResultSets[0].Rows[0][0]!;
    }

    [LocalDbFact]
    public async Task CommitsSuccessfulChanges()
    {
        Create();

        var result = await Run("UPDATE {T} SET a = 1 WHERE id < 3");

        Assert.Null(result.Error);
        Assert.Equal(ChangeOutcome.Committed, result.Outcome);
        Assert.Equal(2, result.AffectedRows);
        Assert.Equal(2, await Sum());
    }

    [LocalDbFact]
    public async Task RollsBackWholeScriptOnError()
    {
        Create();

        var result = await Run("UPDATE {T} SET a = 1\r\nGO\r\nSELECT id FROM {T}; INSERT {T} VALUES (1, 1)");

        Assert.NotNull(result.Error);
        Assert.Equal(ChangeOutcome.RolledBack, result.Outcome);
        Assert.Equal(0, await Sum());
    }

    [LocalDbFact]
    public async Task DoesNotCommitErrorSwallowedByCatch()
    {
        Create();

        var result = await Run(
            "UPDATE {T} SET a = 1; BEGIN TRY INSERT {T} VALUES (1, 1) END TRY BEGIN CATCH PRINT 'x' END CATCH");

        Assert.NotNull(result.Error);
        Assert.Equal(ChangeOutcome.RolledBack, result.Outcome);
        Assert.Equal(0, await Sum());
    }

    [LocalDbFact]
    public async Task RowLimitDoesNotCutTheScript()
    {
        Create();

        var result = await Run(
            "SELECT id FROM {T}; UPDATE {T} SET a = 1 WHERE id = 1\r\nGO\r\nUPDATE {T} SET a = 1 WHERE id = 2", maxRows: 1);

        Assert.Null(result.Error);
        Assert.Equal(ChangeOutcome.Committed, result.Outcome);
        Assert.True(result.ResultSets[0].Truncated);
        Assert.Single(result.ResultSets[0].Rows);
        Assert.Equal(2, await Sum());
    }

    /// <summary>Сколько запросов с этой пометкой в тексте ещё выполняется на сервере.</summary>
    private static int Running(string marker)
    {
        using var connection = new SqlConnection(LocalDbFactAttribute.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(
            "SELECT COUNT(*) FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t "
            + "WHERE r.session_id <> @@SPID AND CHARINDEX(@marker, t.text) > 0", connection);
        command.Parameters.AddWithValue("@marker", marker);
        return (int)command.ExecuteScalar();
    }

    [LocalDbTheory]
    [InlineData("SET NOCOUNT ON; DECLARE @i int = 0; WHILE 1 = 1 SET @i = 1 - @i")]
    [InlineData("DECLARE @i int = 0; WHILE 1 = 1 SET @i = 1 - @i")]
    [InlineData("WHILE 1 = 1 PRINT 'x'")]
    [InlineData("WHILE 1 = 1 SELECT 1 WHERE 1 = 0")]
    [InlineData("SELECT 1; DECLARE @i int = 0; WHILE 1 = 1 SET @i = 1 - @i")]
    public async Task CancellationStopsTheServerAndRollsBack(string endless)
    {
        Create();
        var marker = "cancel-" + Guid.NewGuid().ToString("N");
        using var source = new CancellationTokenSource();
        var run = Run($"/* {marker} */ UPDATE {{T}} SET a = 1; {endless}", token: source.Token);
        await Task.Delay(1500);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        source.Cancel();
        // Cancel() вызывает поток интерфейса — он не должен ждать сервер.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"Cancel() занял {watch.Elapsed}");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"отмена заняла {watch.Elapsed}");
        Assert.Equal(0, Running(marker));
        Assert.Equal(0, await Sum());
    }

    [LocalDbTheory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(30)]
    [InlineData(100)]
    public async Task EarlyCancellationIsNotLost(int milliseconds)
    {
        Create();
        var marker = "early-" + Guid.NewGuid().ToString("N");
        using var source = new CancellationTokenSource(milliseconds);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(
            $"/* {marker} */ UPDATE {{T}} SET a = 1; DECLARE @i int = 0; WHILE 1 = 1 SET @i = 1 - @i",
            token: source.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(0, Running(marker));
        Assert.Equal(0, await Sum());
    }

    [LocalDbFact]
    public async Task EndlessLoopStillTimesOut()
    {
        var result = await QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = LocalDbFactAttribute.ConnectionString,
            Sql = "DECLARE @i int = 0; WHILE 1 = 1 SET @i = 1 - @i",
            CommandTimeoutSeconds = 2
        }, default);

        Assert.Contains("таймаут", result.Error);
    }

    [LocalDbFact]
    public async Task WithoutPermissionNothingIsWritten()
    {
        Create();

        await Assert.ThrowsAsync<ReadOnlyViolationException>(() => Run("UPDATE {T} SET a = 1", allow: false));

        Assert.Equal(0, await Sum());
    }

    [Fact]
    public async Task RefusesReplicaConnectionBeforeConnecting() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueryRunner.RunAsync(
            new QueryRequest
            {
                ConnectionString = "Data Source=nowhere.invalid;ApplicationIntent=ReadOnly",
                Sql = "DELETE dbo.T",
                AllowDataChanges = true
            },
            default));
}

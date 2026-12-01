using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Sql;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Tests;

/// <summary>Скрипты с BEGIN TRAN … ROLLBACK: что пропускает проверка.</summary>
public class RollbackScriptValidatorTests
{
    private static SqlAnalysis Edit(string sql) => ReadOnlyValidator.Analyze(sql, SqlAccess.DataChanges);

    [Theory]
    [InlineData("BEGIN TRAN\r\nUPDATE dbo.T SET a = 1 WHERE id = 1\r\nSELECT * FROM dbo.T\r\nROLLBACK")]
    [InlineData("BEGIN TRANSACTION t1; INSERT dbo.T VALUES (1); ROLLBACK TRANSACTION")]
    [InlineData("BEGIN TRAN; DELETE dbo.T")]
    [InlineData("BEGIN TRAN\r\nGO\r\nDELETE dbo.T\r\nGO\r\nROLLBACK")]
    [InlineData("BEGIN TRAN; BEGIN TRAN; DELETE dbo.T; ROLLBACK; BEGIN TRAN; DELETE dbo.T; ROLLBACK")]
    [InlineData("BEGIN TRAN; IF 1 = 1 BEGIN DELETE dbo.T END; BEGIN TRY DELETE dbo.T END TRY BEGIN CATCH PRINT 'x' END CATCH; ROLLBACK")]
    [InlineData("CREATE TABLE #t (a int); INSERT #t VALUES (1); BEGIN TRAN; SELECT * FROM #t; ROLLBACK")]
    [InlineData("DECLARE @id int = 1; BEGIN TRAN; DELETE dbo.T WHERE id = @id; ROLLBACK")]
    public void AllowsInEditingModeOnly(string sql)
    {
        var analysis = Edit(sql);

        Assert.True(analysis.IsAllowed, string.Join("; ", analysis.Violations));
        Assert.True(analysis.RollbackOnly);
        Assert.False(ReadOnlyValidator.Analyze(sql).IsAllowed);
        Assert.False(ReadOnlyValidator.Analyze(sql).RollbackOnly);
    }

    [Theory]
    // Фиксация в любом виде.
    [InlineData("BEGIN TRAN; DELETE dbo.T; COMMIT")]
    [InlineData("BEGIN TRAN; DELETE dbo.T; COMMIT TRANSACTION")]
    [InlineData("BEGIN TRAN; DELETE dbo.T; COMMIT WORK")]
    [InlineData("BEGIN TRAN; DELETE dbo.T\r\nGO\r\nCOMMIT")]
    [InlineData("BEGIN TRAN; IF @@TRANCOUNT > 0 COMMIT")]
    [InlineData("BEGIN TRAN; EXEC ('COMMIT')")]
    [InlineData("BEGIN TRAN; EXEC sp_executesql N'COMMIT'")]
    // Другие виды транзакций.
    [InlineData("BEGIN DISTRIBUTED TRAN; DELETE dbo.T; ROLLBACK")]
    [InlineData("BEGIN TRAN t WITH MARK 'x'; DELETE dbo.T; ROLLBACK")]
    [InlineData("BEGIN TRAN; SAVE TRAN s; ROLLBACK")]
    [InlineData("BEGIN TRAN t1; DELETE dbo.T; ROLLBACK TRAN t1")]
    // Не на верхнем уровне.
    [InlineData("IF 1 = 0 BEGIN TRAN; DELETE dbo.T")]
    [InlineData("BEGIN BEGIN TRAN END; DELETE dbo.T")]
    [InlineData("BEGIN TRY BEGIN TRAN; DELETE dbo.T END TRY BEGIN CATCH END CATCH")]
    [InlineData("WHILE 1 = 0 BEGIN TRAN; DELETE dbo.T")]
    [InlineData("BEGIN TRAN; IF 1 = 1 ROLLBACK; DELETE dbo.T")]
    // Изменение вне транзакции.
    [InlineData("DELETE dbo.T; BEGIN TRAN; ROLLBACK")]
    [InlineData("BEGIN TRAN; ROLLBACK; DELETE dbo.T")]
    [InlineData("BEGIN TRAN; BEGIN TRAN; ROLLBACK; DELETE dbo.T")]
    [InlineData("BEGIN TRAN; ROLLBACK\r\nGO\r\nDELETE dbo.T")]
    [InlineData("IF 1 = 1 DELETE dbo.T; BEGIN TRAN; ROLLBACK")]
    [InlineData("ROLLBACK")]
    [InlineData("ROLLBACK; BEGIN TRAN; DELETE dbo.T")]
    [InlineData("DELETE dbo.T; ROLLBACK")]
    // Обход порядка и снятие защиты.
    [InlineData("GOTO skip; BEGIN TRAN; skip: DELETE dbo.T")]
    [InlineData("BEGIN TRAN; SET IMPLICIT_TRANSACTIONS OFF; DELETE dbo.T")]
    [InlineData("BEGIN TRAN; SET ANSI_DEFAULTS OFF; DELETE dbo.T")]
    [InlineData("SET ANSI_NULLS, IMPLICIT_TRANSACTIONS OFF; BEGIN TRAN; DELETE dbo.T")]
    [InlineData("BEGIN TRAN; SET XACT_ABORT OFF; DELETE dbo.T")]
    // Остальные запреты режима редактирования действуют и внутри транзакции.
    [InlineData("BEGIN TRAN; TRUNCATE TABLE dbo.T; ROLLBACK")]
    [InlineData("BEGIN TRAN; DROP TABLE dbo.T; ROLLBACK")]
    [InlineData("BEGIN TRAN; UPDATE srv.db.dbo.T SET a = 1; ROLLBACK")]
    [InlineData("BEGIN TRAN; DELETE dbo.T WHERE id = @id; ROLLBACK")]
    [InlineData("BEGIN TRAN; SELECT @x; ROLLBACK")]
    [InlineData("BEGIN TRAN; DELETE dbo.T; ROLLBACK --?")]
    public void Refuses(string sql) => Assert.False(Edit(sql).IsAllowed);

    [Theory]
    [InlineData("DELETE dbo.T WHERE id = 1", false)]
    [InlineData("BEGIN TRAN\r\nDELETE dbo.T WHERE id = 1", true)]
    public void SelectionWithoutBeginWouldCommitSoItIsRefused(string selected, bool allowed)
    {
        const string script = "BEGIN TRAN\r\nDELETE dbo.T WHERE id = 1\r\nROLLBACK";
        var start = script.IndexOf(selected, StringComparison.Ordinal);

        Assert.Equal(allowed, DataEditingRules.Conflict(script, start, selected.Length) is null);
    }

    [Fact]
    public void BeginInCommentOrStringIsNotATransaction()
    {
        const string script = "-- BEGIN TRAN\r\nSELECT 'begin transaction'\r\nDELETE dbo.T WHERE id = 1";
        var start = script.IndexOf("DELETE", StringComparison.Ordinal);

        Assert.Null(DataEditingRules.Conflict(script, start, script.Length - start));
        Assert.False(Edit(script).RollbackOnly);
    }

    [Theory]
    [InlineData("DELETE dbo.T; SELECT @@ROWCOUNT")]
    [InlineData("DELETE dbo.T\r\nGO\r\nif @@rowcount > 0 PRINT 'x'")]
    [InlineData("DELETE dbo.T; IF @@ERROR <> 0 PRINT 'x'")]
    [InlineData("DELETE dbo.T; SELECT ROWCOUNT_BIG()")]
    public void ScriptReadingRowCountIsNotProbed(string sql) =>
        Assert.Null(RowCountProbes.Add(sql, Edit(sql).Changes, "m"));

    [Fact]
    public void ProbesKeepLinesAndWrapSingleStatements()
    {
        const string sql = "IF 1 = 1\r\n    DELETE dbo.T\r\nELSE UPDATE dbo.T SET a = 1;\r\nINSERT dbo.T VALUES (1) -- конец";
        var probed = RowCountProbes.Add(sql, Edit(sql).Changes, "m")!;

        Assert.Equal(sql.Split('\n').Length, probed.Sql.Split('\n').Length);
        Assert.Equal(["DELETE", "UPDATE", "INSERT"], probed.Statements.Select(s => s.Operation));
        Assert.Contains("BEGIN DELETE dbo.T;SELECT 0 AS [m]", probed.Sql);
        Assert.EndsWith("-- конец", probed.Sql);
        Assert.True(Edit(probed.Sql).IsAllowed);
    }
}

/// <summary>То же на настоящем сервере: после выполнения в таблице ничего не должно измениться.</summary>
public sealed class RollbackScriptRunnerTests : IDisposable
{
    private readonly string _table = "dbo.RollbackTest_" + Guid.NewGuid().ToString("N");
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

    /// <summary>Строк в таблице и сумма a — «3/0», пока ничего не зафиксировано.</summary>
    private async Task<string> State()
    {
        var result = await Run("SELECT COUNT(*), SUM(a) FROM {T}", allow: false);
        return $"{result.ResultSets[0].Rows[0][0]}/{result.ResultSets[0].Rows[0][1]}";
    }

    private static string[] Counts(QueryResult result) =>
        result.TableChanges.Select(c => $"{c.Line}:{c.Operation}:{c.Rows}x{c.Times}").ToArray();

    [LocalDbFact]
    public async Task ShowsChangedDataAndRollsBack()
    {
        Create();

        var result = await Run(
            "BEGIN TRAN\r\nUPDATE {T} SET a = 5 WHERE id < 3\r\nINSERT {T} VALUES (4, 1)\r\nSELECT SUM(a) FROM {T}\r\nROLLBACK\r\nSELECT SUM(a) FROM {T}");

        Assert.Null(result.Error);
        Assert.True(result.RollbackOnly);
        Assert.Equal(ChangeOutcome.RolledBack, result.Outcome);
        Assert.Equal(11, result.ResultSets[0].Rows[0][0]);
        Assert.Equal(0, result.ResultSets[1].Rows[0][0]);
        Assert.Equal(2, result.ResultSets.Count);
        Assert.Equal(3, result.AffectedRows);
        Assert.Equal(["2:UPDATE:2x1", "3:INSERT:1x1"], Counts(result));
        Assert.Equal("3/0", await State());
    }

    [LocalDbFact]
    public async Task ForgottenRollbackCommitsNothing()
    {
        Create();

        var result = await Run("BEGIN TRAN\r\nDELETE {T}\r\nGO\r\nSELECT COUNT(*) FROM {T}");

        Assert.Null(result.Error);
        Assert.Equal(ChangeOutcome.RolledBack, result.Outcome);
        Assert.Equal(0, result.ResultSets[0].Rows[0][0]);
        Assert.Equal("3/0", await State());
    }

    [LocalDbFact]
    public async Task ImplicitTransactionsGuardIsOn()
    {
        Create();

        var result = await Run("BEGIN TRAN; ROLLBACK; SELECT @@OPTIONS & 2");

        Assert.Equal(2, result.ResultSets[0].Rows[0][0]);
    }

    [LocalDbFact]
    public async Task ErrorInsideTransactionStopsAndRollsBack()
    {
        Create();

        var result = await Run(
            "BEGIN TRAN\r\nUPDATE {T} SET a = 1\r\nINSERT {T} VALUES (1, 1)\r\nGO\r\nBEGIN TRAN\r\nDELETE {T}\r\nROLLBACK");

        Assert.Contains("строка 3", result.Error);
        Assert.Equal(["2:UPDATE:3x1"], Counts(result));
        Assert.Equal("3/0", await State());
    }

    [LocalDbFact]
    public async Task ErrorSwallowedByCatchStillRollsBack()
    {
        Create();

        var result = await Run(
            "BEGIN TRAN; UPDATE {T} SET a = 1; BEGIN TRY INSERT {T} VALUES (1, 1) END TRY BEGIN CATCH PRINT 'x' END CATCH; ROLLBACK");

        Assert.Equal(ChangeOutcome.RolledBack, result.Outcome);
        Assert.Equal("3/0", await State());
    }

    [LocalDbFact]
    public async Task NamedAndNestedTransactions()
    {
        Create();

        var result = await Run(
            "BEGIN TRAN outerOne; BEGIN TRAN; UPDATE {T} SET a = 1; ROLLBACK; BEGIN TRAN; DELETE {T} WHERE id = 1; ROLLBACK WORK");

        Assert.Null(result.Error);
        Assert.Equal("3/0", await State());
    }

    [LocalDbFact]
    public async Task CancellationRollsBack()
    {
        Create();
        using var source = new CancellationTokenSource();
        var run = Run("BEGIN TRAN; UPDATE {T} SET a = 1; DECLARE @i int = 0; WHILE 1 = 1 SET @i = 1 - @i; ROLLBACK",
            token: source.Token);
        await Task.Delay(1500);

        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("3/0", await State());
    }

    [LocalDbFact]
    public async Task WithoutPermissionTransactionIsRefused()
    {
        Create();

        await Assert.ThrowsAsync<ReadOnlyViolationException>(() => Run("BEGIN TRAN; DELETE {T}; ROLLBACK", allow: false));
    }

    [LocalDbFact]
    public async Task CountsStatementsInBranchesAndLoops()
    {
        Create();

        var result = await Run(
            "DECLARE @i int = 0\r\n"
            + "WHILE @i < 3\r\n"
            + "BEGIN\r\n"
            + "    UPDATE {T} SET a = a + 1 WHERE id = 1\r\n"
            + "    SET @i += 1\r\n"
            + "END\r\n"
            + "IF @i = 3 UPDATE {T} SET a = 10 WHERE id > 1 ELSE DELETE {T}\r\n"
            + "IF @i = 0 DELETE {T};\r\n"
            + "WHILE @i < 5 UPDATE {T} SET @i += 1 WHERE id = 2\r\n"
            + "UPDATE {T} SET a = a WHERE id = 999\r\n"
            + ";WITH c AS (SELECT * FROM {T} WHERE id = 3) DELETE FROM c;\r\n"
            + "MERGE {T} AS t USING (SELECT 9 AS id) AS s ON t.id = s.id WHEN NOT MATCHED THEN INSERT VALUES (s.id, 1);\r\n"
            + "DELETE {T} OUTPUT deleted.id WHERE id = 9 -- с комментарием\r\n"
            + "SELECT 1 AS done");

        Assert.Null(result.Error);
        Assert.Null(result.TableChangesNote);
        Assert.Equal(ChangeOutcome.Committed, result.Outcome);
        Assert.Equal(
            ["4:UPDATE:3x3", "7:UPDATE:2x1", "9:UPDATE:2x2", "10:UPDATE:0x1", "11:DELETE:1x1", "12:MERGE:1x1", "13:DELETE:1x1"],
            Counts(result));
        // Служебные наборы в результаты не попадают, свои — на месте.
        Assert.Equal(["id", "done"], result.ResultSets.Select(s => s.Columns[0]));
        Assert.Equal("2/13", await State());
    }

    [LocalDbFact]
    public async Task ScriptReadingRowCountBehavesAsBefore()
    {
        Create();

        var result = await Run("UPDATE {T} SET a = 1 WHERE id < 3\r\nSELECT @@ROWCOUNT");

        Assert.Equal(2, result.ResultSets[0].Rows[0][0]);
        Assert.Empty(result.TableChanges);
        Assert.NotNull(result.TableChangesNote);
        Assert.Equal(2, result.AffectedRows);
    }

    [LocalDbFact]
    public async Task CountsWorkWithNoCountAndRowLimit()
    {
        Create();

        var result = await Run("SET NOCOUNT ON; SELECT id FROM {T}; UPDATE {T} SET a = 1", maxRows: 1);

        Assert.Equal(["1:UPDATE:3x1"], Counts(result));
        Assert.Single(result.ResultSets);
        Assert.Equal("3/3", await State());
    }
}

using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public sealed class ReadLimitTests
{
    private static Task<QueryResult> Run(string sql, int cell = 0, long result = 0, long read = 0, int maxRows = 100,
        CancellationToken token = default) =>
        QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = LocalDbFactAttribute.ConnectionString,
            Sql = sql,
            MaxRows = maxRows,
            CommandTimeoutSeconds = 60,
            MaxCellChars = cell,
            MaxResultBytes = result,
            MaxReadBytes = read
        }, token);

    private static string Repeat(string text, int count, string type = "nvarchar(max)") =>
        $"REPLICATE(CAST(N'{text}' AS {type}), {count})";

    [LocalDbFact]
    public async Task WithoutLimitsValuesAreWhole()
    {
        var result = await Run($"""
            SELECT {Repeat("я", 20000)} AS n, CAST(REPLICATE(CAST('a' AS varchar(max)), 9000) AS varbinary(max)) AS b,
                   CAST('<a><b>1</b></a>' AS xml) AS x
            """);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        Assert.False(set.Truncated);
        Assert.Equal(ResultTruncation.None, set.Truncation);
        Assert.Empty(set.TruncatedCells);
        var row = Assert.Single(set.Rows);
        Assert.Equal(new string('я', 20000), row[0]);
        Assert.Equal(9000, Assert.IsType<byte[]>(row[1]).Length);
        Assert.Equal("<a><b>1</b></a>", row[2]);
        Assert.Null(result.ErrorNumber);
    }

    [LocalDbFact]
    public async Task LongTextIsCutAndNextColumnsAreRead()
    {
        var result = await Run($"""
            SELECT 1 AS id, {Repeat("я", 30000)} AS n, {Repeat("b", 30000, "varchar(max)")} AS v,
                   CAST(NULL AS nvarchar(max)) AS e, N'короткий' AS s, CAST({Repeat("t", 9000, "varchar(max)")} AS text) AS t, 7 AS last
            UNION ALL SELECT 2, N'мало', 'x', N'', N's', 't', 8
            """, cell: 1000);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        Assert.Equal(ResultTruncation.Cell, set.Truncation);
        Assert.True(set.Truncated);
        Assert.Equal([1, new string('я', 1000), new string('b', 1000), null, "короткий", new string('t', 1000), 7], set.Rows[0]);
        Assert.Equal([2, "мало", "x", "", "s", "t", 8], set.Rows[1]);
        Assert.Equal([(0, 1), (0, 2), (0, 5)], set.TruncatedCells.Order());
    }

    [LocalDbFact]
    public async Task SurrogatePairIsNotSplit()
    {
        var result = await Run("SELECT CAST(N'ab😀' AS nvarchar(max)) AS a, N'ab😀' AS b", cell: 3);

        Assert.Equal(["ab", "ab"], Assert.Single(Assert.Single(result.ResultSets).Rows));
    }

    [LocalDbFact]
    public async Task BinaryAndClrTypesGiveOnlyLength()
    {
        var result = await Run("""
            SELECT CAST(REPLICATE(CAST('a' AS varchar(max)), 30000) AS varbinary(max)) AS b, CAST(NULL AS varbinary(max)) AS n,
                   CAST(CAST('abc' AS varbinary(10)) AS image) AS i, geography::Point(1, 2, 4326) AS g,
                   hierarchyid::Parse('/1/') AS h, CAST('ab' AS varbinary(10)) AS small, 5 AS last
            """, cell: 100);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        var row = Assert.Single(set.Rows);
        Assert.Equal("двоичные данные, 30000 байт", row[0]);
        Assert.Null(row[1]);
        Assert.Equal("двоичные данные, 3 байт", row[2]);
        Assert.Equal("двоичные данные, 22 байт", row[3]);
        Assert.StartsWith("двоичные данные, ", Assert.IsType<string>(row[4]));
        Assert.Equal("ab"u8.ToArray(), row[5]);
        Assert.Equal(5, row[6]);
        Assert.Contains((0, 0), set.TruncatedCells);
        Assert.DoesNotContain((0, 1), set.TruncatedCells);
    }

    [LocalDbFact]
    public async Task XmlIsReadWithinLimit()
    {
        var result = await Run($"""
            SELECT CAST(N'<a k="1"><b>текст</b></a>' AS xml) AS small, CAST(N'<r>' + {Repeat("<i>1</i>", 5000)} + N'</r>' AS xml) AS big,
                   CAST(NULL AS xml) AS n, CAST(N'<a>1</a><b>2</b>' AS xml) AS fragment, CAST(N'' AS xml) AS empty, 5 AS last
            """, cell: 500);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        var row = Assert.Single(set.Rows);
        Assert.Equal("<a k=\"1\"><b>текст</b></a>", row[0]);
        Assert.Equal(500, Assert.IsType<string>(row[1]).Length);
        Assert.StartsWith("<r><i>1</i>", (string)row[1]!);
        Assert.Null(row[2]);
        Assert.Equal("<a>1</a><b>2</b>", row[3]);
        Assert.Equal("", row[4]);
        Assert.Equal(5, row[5]);
        Assert.Equal([(0, 1)], set.TruncatedCells);
    }

    private const string TenRows =
        "SELECT TOP (10) CAST(REPLICATE(N'x', 1000) AS nvarchar(1000)) AS a FROM sys.all_columns; SELECT 1 AS second";

    [LocalDbFact]
    public async Task ResultSizeLimitKeepsWholeRows()
    {
        // Строка — 2000 байт: пять помещаются ровно, шестая уже нет.
        var result = await Run(TenRows, result: 10_000);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        Assert.Equal(5, set.Rows.Count);
        Assert.Equal(ResultTruncation.Bytes, set.Truncation);
        Assert.Contains(result.Messages, m => m.Contains("предел размера результата"));
    }

    [LocalDbFact]
    public async Task ReadLimitCountsDiscardedText()
    {
        var result = await Run($"SELECT 1 AS a, N'x' AS b UNION ALL SELECT 2, {Repeat("x", 100_000)}", cell: 10, read: 50_000);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        Assert.Equal(ResultTruncation.Read, set.Truncation);
        Assert.Equal([1, "x"], Assert.Single(set.Rows));
        Assert.Empty(set.TruncatedCells);
    }

    [LocalDbTheory]
    [InlineData("CAST(REPLICATE(CAST('a' AS varchar(max)), 100000) AS varbinary(max))")]
    [InlineData("CAST(N'<r>' + REPLICATE(CAST(N'<i>1</i>' AS nvarchar(max)), 20000) + N'</r>' AS xml)")]
    public async Task ReadLimitStopsBinaryAndXml(string value)
    {
        var result = await Run($"SELECT 1 AS a, {value} AS b", cell: 10, read: 50_000);

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        Assert.Equal(ResultTruncation.Read, set.Truncation);
        Assert.Empty(set.Rows);
    }

    [LocalDbTheory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task RowLimitIsReportedAsRows(int cell)
    {
        var result = await Run(TenRows, cell: cell, maxRows: 3);

        var set = Assert.Single(result.ResultSets);
        Assert.Equal(3, set.Rows.Count);
        Assert.True(set.Truncation.HasFlag(ResultTruncation.Rows));
        Assert.Contains("Достигнут лимит 3 строк: выполнение остановлено, остальные результаты не получены.", result.Messages);
    }

    [LocalDbTheory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task ServerErrorNumberIsReturned(int cell)
    {
        var result = await Run("SELECT 1 / 0 AS a", cell: cell);

        Assert.Equal(8134, result.ErrorNumber);
        Assert.False(result.Success);
    }

    [LocalDbFact]
    public async Task ReadingWithLimitsCanBeCancelled()
    {
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(
            $"SELECT {Repeat("x", 100_000)} AS a FROM sys.all_columns a CROSS JOIN sys.all_columns b",
            cell: 10, maxRows: int.MaxValue, token: source.Token));
    }

    [Fact]
    public async Task ChecksRequestBeforeConnecting()
    {
        static QueryRequest Request(int cell, bool write) => new()
        {
            ConnectionString = "Data Source=nowhere.invalid", Sql = "SELECT 1", MaxCellChars = cell, AllowDataChanges = write
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => QueryRunner.RunAsync(Request(-1, false), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueryRunner.RunAsync(Request(10, true), default));
    }

    [Fact]
    public async Task LimitsDoNotSkipReadOnlyCheck() =>
        await Assert.ThrowsAsync<ReadOnlyViolationException>(() => QueryRunner.RunAsync(
            new QueryRequest { ConnectionString = "Data Source=nowhere.invalid", Sql = "DELETE FROM dbo.X", MaxCellChars = 10 },
            default));
}

/// <summary>Измеряет память процесса, поэтому не идёт одновременно с другими тестами.</summary>
[CollectionDefinition(nameof(MemoryCollection), DisableParallelization = true)]
public sealed class MemoryCollection;

[Collection(nameof(MemoryCollection))]
public sealed class LargeValueMemoryTests
{
    [LocalDbFact]
    public async Task HundredMegabytesAreNotLoadedIntoMemory()
    {
        const int chars = 50 * 1024 * 1024;
        var before = GC.GetTotalMemory(forceFullCollection: true);
        long peak = 0;
        using var done = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
            {
                peak = Math.Max(peak, GC.GetTotalMemory(false));
                await Task.Delay(5);
            }
        });

        var result = await QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = LocalDbFactAttribute.ConnectionString,
            Sql = $"SELECT REPLICATE(CAST(N'x' AS nvarchar(max)), {chars}) AS a, 1 AS last",
            CommandTimeoutSeconds = 120,
            MaxCellChars = 1000
        }, default);
        done.Cancel();
        await sampler;

        Assert.True(result.Success, result.Error);
        var set = Assert.Single(result.ResultSets);
        Assert.Equal([new string('x', 1000), 1], Assert.Single(set.Rows));
        Assert.Equal(ResultTruncation.Cell, set.Truncation);
        Assert.InRange(peak - before, long.MinValue, 40L * 1024 * 1024);
    }
}

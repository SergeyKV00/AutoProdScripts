using System.Security.AccessControl;
using System.Security.Principal;
using AutoProdScripts.Core.Ai;
using Microsoft.Data.Sqlite;

namespace AutoProdScripts.Core.Tests;

public sealed class AiHistoryTests : IDisposable
{
    private readonly AiSandbox _box = new();
    private readonly AiCallContext _chat = new(AiCallSource.Chat, Guid.NewGuid());

    public void Dispose() => _box.Dispose();

    private void Raw(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_box.HistoryPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void CallSurvivesReopening()
    {
        var connection = Guid.NewGuid();
        var id = _box.History.Begin(_chat, new AiCallStart("search_objects", 3, connection, "Sales", "Пользователи 870101300123",
            "SELECT 'Иванов' AS a"));
        _box.History.Complete(id, new AiCallEnd(AiCallStatus.Ok, 5, true, 12, null));
        _box.History.Begin(_chat, new AiCallStart("list_connections", 3));
        _box.History.Dispose();

        using var again = new AiHistoryStore(_box.HistoryPath);
        var calls = again.Calls(_chat.SessionId);

        Assert.Equal([1, 2], calls.Select(c => c.Number));
        var first = calls[0];
        Assert.Equal((AiCallSource.Chat, "search_objects", connection, "Sales"), (first.Source, first.Tool, first.ConnectionId!.Value, first.Database));
        Assert.Equal((AiCallStatus.Ok, 5, true, 12L, 3L), (first.Status, first.Rows!.Value, first.Truncated, first.DurationMs!.Value, first.PolicyVersion));
        Assert.Equal("Пользователи <скрыто>", first.Search);
        Assert.Equal("SELECT '?' AS a", first.Sql);
        Assert.Equal(AiCallStatus.Started, calls[1].Status);
        Assert.InRange(first.StartedAt, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    [Fact]
    public async Task TwoStoresWriteTogether()
    {
        using var other = new AiHistoryStore(_box.HistoryPath);
        const int count = 40;

        // Одна сессия из двух соединений — самый жёсткий случай для нумерации.
        await Task.WhenAll(new[] { _box.History, other }.Select(store => Task.Run(() =>
        {
            for (var i = 0; i < count; i++)
                store.Complete(store.Begin(_chat, new AiCallStart("t", 1)), new AiCallEnd(AiCallStatus.Ok, i, false, 1, null));
        })));

        var calls = other.Calls(_chat.SessionId);
        Assert.Equal(Enumerable.Range(1, 2 * count), calls.Select(c => c.Number));
        Assert.All(calls, c => Assert.Equal(AiCallStatus.Ok, c.Status));
    }

    [Fact]
    public void SessionBelongsToOneSource()
    {
        _box.History.Begin(_chat, new AiCallStart("t", 1));

        Assert.Throws<InvalidOperationException>(() =>
            _box.History.Begin(_chat with { Source = AiCallSource.Mcp }, new AiCallStart("t", 1)));
    }

    [Fact]
    public void NewerSchemaIsRefusedAndLeftAlone()
    {
        Raw("CREATE TABLE future (a); PRAGMA user_version = 99;");
        var before = File.ReadAllBytes(_box.HistoryPath);

        Assert.Throws<InvalidDataException>(() => _box.History.Begin(_chat, new AiCallStart("t", 1)));

        Assert.Equal(before, File.ReadAllBytes(_box.HistoryPath));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void OldSchemaIsUpgradedWithoutLosingCalls(int version)
    {
        _box.History.Begin(_chat, new AiCallStart("t", 1));
        _box.History.Dispose();
        // Файл в том виде, в каком его оставила прежняя версия схемы.
        Raw("DROP TABLE chat_results; DROP TABLE chat_messages; DROP TABLE chats;"
            + (version == 4 ? "" : "ALTER TABLE sessions DROP COLUMN client_name; ALTER TABLE sessions DROP COLUMN client_version;")
            + (version >= 3 ? "" : "DROP INDEX calls_started; DROP TABLE call_columns; DROP TABLE rate_events; DROP TABLE session_usage;" + string.Concat(new[] { "remaining_queries", "limit_name", "code", "condition_columns", "confirmation", "parameters" }
                .Select(c => $"ALTER TABLE calls DROP COLUMN {c};")))
            + (version == 1 ? "DROP TABLE learned_columns; DROP TABLE settings;" : "") + $"PRAGMA user_version = {version};");

        using var history = new AiHistoryStore(_box.HistoryPath);
        var connection = Guid.NewGuid();
        var column = new LearnedColumn(new ColumnOrigin("db", "dbo", "T", "C"), AiColumnCategory.Personal, PersonalKind.Iin, "value:iin");
        history.Learn(connection, column);
        history.Learn(connection, column);
        Assert.Empty(new ChatStore(history).GetAll());

        Assert.Empty(Assert.Single(history.Calls(_chat.SessionId)).Parameters);
        Assert.Equal(column, Assert.Single(history.LearnedColumns(connection)));
        history.ClearCalls();
        Assert.Empty(history.Calls(_chat.SessionId));
        Assert.Single(history.LearnedColumns(connection));
    }

    [Fact]
    public void CallsLiveNinetyDays()
    {
        var old = _box.History.Begin(_chat, new AiCallStart("old", 1));
        _box.History.Complete(old, new AiCallEnd(AiCallStatus.Ok, 1, false, 1, null)
        {
            Columns = [new AiMaskedColumn("C", [], AiColumnCategory.Ordinary, "none", AiConfidence.Low, AiColumnAction.Pass, false)]
        });
        _box.History.Begin(_chat, new AiCallStart("new", 1));
        Raw($"UPDATE calls SET started_at = {DateTimeOffset.UtcNow.AddDays(-91).ToUnixTimeMilliseconds()} WHERE id = {old};");

        Assert.Single(_box.History.CallColumns(old));
        _box.History.DeleteExpired();

        Assert.Equal("new", Assert.Single(_box.History.Calls(_chat.SessionId)).Tool);
        Assert.Empty(_box.History.CallColumns(old));
    }

    [Fact]
    public void FailedOpenIsRetried()
    {
        Raw("PRAGMA user_version = 99;");
        Assert.Throws<InvalidDataException>(() => _box.History.Begin(_chat, new AiCallStart("t", 1)));
        Raw("PRAGMA user_version = 0;");

        _box.History.Begin(_chat, new AiCallStart("t", 1));
        Assert.Single(_box.History.Calls(_chat.SessionId));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string RuleSid(FileSystemAccessRule rule) => rule.IdentityReference.Value;

    [Fact]
    public void FilesAreOnlyForCurrentUserAndSystem()
    {
        if (!OperatingSystem.IsWindows())
            return;
        _box.History.Begin(_chat, new AiCallStart("t", 1));
        CheckRights();
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void CheckRights()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string[] expected = [identity.User!.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value];
        foreach (var path in new[] { _box.HistoryPath, _box.HistoryPath + "-wal", _box.HistoryPath + "-shm" })
        {
            var security = new FileInfo(path).GetAccessControl();
            Assert.True(security.AreAccessRulesProtected, path);
            Assert.Equal(expected.Order(), security.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>().Select(RuleSid).Order());
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void ShorterKeepingDeletesOldAtOnceAndIsRemembered()
    {
        var clock = new Clock();
        var path = Path.Combine(_box.Directory, "keep.db");
        using (var history = new AiHistoryStore(path, clock))
        {
            Assert.Equal(AiHistoryStore.DefaultKeepDays, history.KeepDays);
            history.Begin(_chat, new AiCallStart("search_objects", 1));
            var chats = new ChatStore(history, clock);
            chats.Create(null, null, null, null);
            clock.Now += TimeSpan.FromDays(10);
            history.Begin(_chat, new AiCallStart("list_databases", 1));

            history.KeepDays = 30;
            Assert.Equal(2, history.Calls(_chat.SessionId).Count);
            history.KeepDays = 5;
            Assert.Equal("list_databases", Assert.Single(history.Calls(_chat.SessionId)).Tool);
            Assert.Empty(chats.GetAll());
            Assert.Throws<ArgumentOutOfRangeException>(() => history.KeepDays = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => history.KeepDays = AiHistoryStore.MaxKeepDays + 1);
        }

        using var again = new AiHistoryStore(path, clock);
        Assert.Equal(5, again.KeepDays);
    }

    [Fact]
    public void RecentCallsAreFilteredAndDeletedBySession()
    {
        var mcp = new AiCallContext(AiCallSource.Mcp, Guid.NewGuid());
        var connection = Guid.NewGuid();
        var first = _box.History.Begin(_chat, new AiCallStart("db_execute_readonly", 1, connection, "Sales", null, "SELECT Total FROM dbo.Orders"));
        _box.History.Complete(first, new AiCallEnd(AiCallStatus.Ok, 1, false, 1, null));
        _box.History.Begin(mcp, new AiCallStart("search_objects", 1, connection, "Stock", "price"));

        string[] Tools(AiHistoryFilter filter) => _box.History.Recent(filter).Select(c => c.Tool).ToArray();
        Assert.Equal(["search_objects", "db_execute_readonly"], Tools(new AiHistoryFilter()));
        Assert.Equal(["search_objects"], Tools(new AiHistoryFilter(Source: AiCallSource.Mcp)));
        Assert.Equal(["db_execute_readonly"], Tools(new AiHistoryFilter(Status: AiCallStatus.Ok)));
        Assert.Equal(["db_execute_readonly"], Tools(new AiHistoryFilter(Text: "orders")));
        Assert.Equal(["search_objects"], Tools(new AiHistoryFilter(Text: "stock")));
        // «%» ищется как знак, а не как «что угодно».
        Assert.Empty(Tools(new AiHistoryFilter(Text: "Sal%es")));
        Assert.Empty(Tools(new AiHistoryFilter(ConnectionId: Guid.NewGuid())));
        Assert.Single(_box.History.Recent(new AiHistoryFilter(), limit: 1));

        _box.History.DeleteCalls(mcp.SessionId);
        Assert.Equal(_chat.SessionId, Assert.Single(_box.History.Recent(new AiHistoryFilter())).SessionId);
    }

    [Fact]
    public void RemainingQueriesAreCounted()
    {
        var usage = new AiRateLimitStore(_box.History);
        var limits = new AiLimits { MaxSqlQueriesPerSession = 2 };
        Assert.Equal(2, usage.RemainingQueries(_chat, limits));
        Assert.Null(usage.ChargeQuery(_chat, Guid.NewGuid(), limits).Limit);
        Assert.Equal(1, usage.RemainingQueries(_chat, limits));
        // Предел уменьшили ниже уже израсходованного.
        Assert.Equal(0, usage.RemainingQueries(_chat, new AiLimits { MaxSqlQueriesPerSession = 1 }));
    }
}

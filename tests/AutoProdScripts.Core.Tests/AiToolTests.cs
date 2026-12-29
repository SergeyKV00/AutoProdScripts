using System.Text;
using System.Text.Json;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Explorer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Core.Tests;

/// <summary>Своя схема с выдуманными таблицами в tempdb LocalDB; после тестов удаляется.</summary>
public sealed class AiDatabase : IDisposable
{
    public string Schema { get; } = "ai" + Guid.NewGuid().ToString("N")[..10];

    public AiDatabase()
    {
        if (new LocalDbFactAttribute().Skip is not null)
            return;
        Run($"CREATE SCHEMA {Schema}");
        Run($"CREATE TABLE {Schema}.Customers (Id int NOT NULL CONSTRAINT PK_{Schema} PRIMARY KEY, Name nvarchar(50) NULL, "
            + $"Code int NOT NULL CONSTRAINT UQ_{Schema} UNIQUE)");
        Run($"CREATE TABLE {Schema}.Orders (Id int NOT NULL PRIMARY KEY, CustomerId int NOT NULL "
            + $"CONSTRAINT FK_{Schema} REFERENCES {Schema}.Customers (Id), Note nvarchar(max) DEFAULT N'секрет-по-умолчанию')");
        Run($"CREATE VIEW {Schema}.CustomerNames AS SELECT Name, 'секрет' AS s FROM {Schema}.Customers -- комментарий");
        Run($"CREATE PROCEDURE {Schema}.Hidden WITH ENCRYPTION AS SELECT 1 AS a");
    }

    public void Dispose()
    {
        if (new LocalDbFactAttribute().Skip is not null)
            return;
        foreach (var sql in new[] { "PROCEDURE {0}.Hidden", "VIEW {0}.CustomerNames", "TABLE {0}.Orders", "TABLE {0}.Customers", "SCHEMA {0}" })
            Run("DROP " + string.Format(sql, Schema));
    }

    private static void Run(string sql)
    {
        using var connection = new SqlConnection(LocalDbFactAttribute.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection);
        command.ExecuteNonQuery();
    }
}

public sealed class AiToolTests : IClassFixture<AiDatabase>, IDisposable
{
    private const string Server = @"(localdb)\MSSQLLocalDB";

    private readonly AiDatabase _db;
    private readonly AiSandbox _box = new();
    private readonly AiToolService _service;
    private readonly AiCallContext _context = new(AiCallSource.Mcp, Guid.NewGuid());

    public AiToolTests(AiDatabase db)
    {
        _db = db;
        _service = new AiToolService(_box.Access, _box.History);
    }

    public void Dispose() => _box.Dispose();

    private DbConnectionProfile AllowLocal(bool definitions = false)
    {
        var profile = _box.Add("Учебная", Server);
        _box.Allow(profile, definitions, "tempdb");
        return profile;
    }

    private AiCallRecord LastCall() => _box.History.Calls(_context.SessionId)[^1];

    private static T Ok<T>(AiToolResult<T> result) where T : class
    {
        Assert.True(result.Status == AiCallStatus.Ok, result.Error);
        return Assert.IsAssignableFrom<T>(result.Data);
    }

    [Fact]
    public async Task ListsOnlyAllowed()
    {
        AllowLocal();
        _box.Add("Чужая", "srv");

        Assert.Equal(["Учебная"], Ok(await _service.ListConnectionsAsync(_context, default)));
        Assert.Equal(["tempdb"], Ok(await _service.ListDatabasesAsync(_context, "учебная", default)));
        Assert.Equal(AiCallStatus.Denied, (await _service.ListDatabasesAsync(_context, "Чужая", default)).Status);
        Assert.Equal([1, 2, 3], _box.History.Calls(_context.SessionId).Select(c => c.Number));
    }

    [LocalDbFact]
    public async Task SearchesByPartOfNameAndType()
    {
        var profile = AllowLocal();

        var all = Ok(await _service.SearchObjectsAsync(_context, "Учебная", "tempdb", _db.Schema + ".", null, 50, default));
        Assert.Equal(["CustomerNames", "Customers", "Hidden", "Orders"], all.Select(o => o.Name).Order());
        var views = Ok(await _service.SearchObjectsAsync(_context, "Учебная", "tempdb", _db.Schema + ".customer", AiObjectType.View, 50, default));
        Assert.Equal(new AiObject(_db.Schema, "CustomerNames", "View"), Assert.Single(views));

        var cut = await _service.SearchObjectsAsync(_context, "Учебная", "TEMPDB", _db.Schema + ".", null, 2, default);
        Assert.Equal(2, Ok(cut).Count);
        Assert.True(cut.Truncated);

        var call = LastCall();
        Assert.Equal(("search_objects", profile.Id, "tempdb", 2, true), (call.Tool, call.ConnectionId!.Value, call.Database, call.Rows!.Value, call.Truncated));
        Assert.Equal(_db.Schema + ".", call.Search);
        Assert.Null(call.Sql);
    }

    [LocalDbFact]
    public async Task DescribesTableAndView()
    {
        AllowLocal();

        var table = Ok(await _service.DescribeTableAsync(_context, "Учебная", "tempdb", _db.Schema, "Orders", default));
        Assert.Equal([
            new("Id", "int", false, true, AiColumnCategory.Ordinary), new("CustomerId", "int", false, false, AiColumnCategory.Ordinary),
            new("Note", "nvarchar(max)", true, false, AiColumnCategory.Undetermined)
        ], table.Columns);
        Assert.Contains(table.Keys, k => k.Name == "FK_" + _db.Schema && k.Kind.EndsWith(_db.Schema + ".Customers"));
        var customers = Ok(await _service.DescribeTableAsync(_context, "Учебная", "tempdb", _db.Schema, "Customers", default));
        Assert.Equal([new("PK_" + _db.Schema, "первичный"), new("UQ_" + _db.Schema, "уникальный")], customers.Keys.OrderBy(k => k.Name));

        var view = Ok(await _service.DescribeTableAsync(_context, "Учебная", "tempdb", _db.Schema, "CustomerNames", default));
        Assert.Equal("View", view.Type);
        Assert.Empty(view.Keys);
        // Name из таблицы клиентов — ФИО; у константы источника нет.
        Assert.Equal([AiColumnCategory.Personal, AiColumnCategory.Undetermined], view.Columns.Select(c => c.Category));

        foreach (var name in new[] { "Hidden", "Нет", "", new string('x', 200) })
            Assert.Equal(AiCallStatus.Denied, (await _service.DescribeTableAsync(_context, "Учебная", "tempdb", _db.Schema, name, default)).Status);
    }

    [LocalDbFact]
    public async Task ShowsRelationshipsBothWays()
    {
        AllowLocal();
        var expected = new AiRelationship(_db.Schema, "Orders", ["CustomerId"], _db.Schema, "Customers", ["Id"]);

        foreach (var table in new[] { "Orders", "Customers" })
        {
            var result = Ok(await _service.GetRelationshipsAsync(_context, "Учебная", "tempdb", $"[{_db.Schema}].{table}", default));
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(Assert.Single(result.Relationships)));
        }

        Assert.Equal(AiCallStatus.Denied,
            (await _service.GetRelationshipsAsync(_context, "Учебная", "tempdb", "master.dbo.spt_values", default)).Status);
    }

    [LocalDbFact]
    public async Task DefinitionNeedsOwnPermissionAndIsCleaned()
    {
        var profile = AllowLocal();
        Task<AiToolResult<AiDefinition>> Get(string name) =>
            _service.GetDefinitionAsync(_context, "Учебная", "tempdb", _db.Schema, name, default);

        Assert.Equal(AiCallStatus.Denied, (await Get("CustomerNames")).Status);
        _box.Allow(profile, true, "tempdb");

        var view = Ok(await Get("CustomerNames"));
        Assert.Contains("SELECT Name, '<строка: 6>' AS s", view.UntrustedText);
        Assert.Equal((1, 1), (view.RemovedComments, view.ReplacedLiterals));
        var table = Ok(await Get("Orders"));
        Assert.Contains("CREATE TABLE", table.UntrustedText);
        Assert.DoesNotContain("секрет", table.UntrustedText);

        var hidden = await Get("Hidden");
        Assert.Equal(AiCallStatus.Denied, hidden.Status);
        Assert.Contains("зашифрован", hidden.Error);
    }

    [LocalDbFact]
    public async Task ForbiddenDatabaseIsNotOpened()
    {
        AllowLocal(definitions: true);

        var results = new[]
        {
            (await _service.SearchObjectsAsync(_context, "Учебная", "master", "", null, 5, default)).Status,
            (await _service.DescribeTableAsync(_context, "Учебная", "master", "dbo", "spt_values", default)).Status,
            (await _service.GetRelationshipsAsync(_context, "Учебная", "master", "spt_values", default)).Status,
            (await _service.GetDefinitionAsync(_context, "Учебная", "master", "dbo", "spt_values", default)).Status
        };

        Assert.All(results, status => Assert.Equal(AiCallStatus.Denied, status));
        Assert.All(_box.History.Calls(_context.SessionId), c => Assert.Null(c.Database));
    }

    [Fact]
    public async Task SecretsDoNotLeak()
    {
        // Порт 1 закрыт: соединение не открывается, и клиент SQL сообщает адрес в тексте ошибки.
        _box.Allow(_box.Add("Недоступная", "127.0.0.1", p =>
        {
            p.Port = 1;
            p.AuthMode = DbAuthMode.SqlLogin;
            p.UserName = "выдуманный_логин";
            p.ConnectTimeoutSeconds = 1;
        }), true, "Sales");

        var answers = new StringBuilder();
        void Add<T>(AiToolResult<T> result) where T : class => answers.AppendLine(JsonSerializer.Serialize(result,
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Add(await _service.ListConnectionsAsync(_context, default));
        Add(await _service.ListDatabasesAsync(_context, "Недоступная", default));
        var failed = await _service.SearchObjectsAsync(_context, "Недоступная", "Sales", "870101300123", null, 5, default);
        Add(failed);
        Add(await _service.DescribeTableAsync(_context, "Недоступная", "Sales", "dbo", "T", default));
        Add(await _service.GetDefinitionAsync(_context, "Недоступная", "Sales", "dbo", "T", default));
        Add(await _service.ListDatabasesAsync(_context, "Чужая 870101300123", default));

        Assert.Equal(AiCallStatus.Error, failed.Status);
        Assert.NotNull(failed.ErrorNumber);
        Assert.Equal(failed.ErrorNumber, _box.History.Calls(_context.SessionId)[2].ErrorNumber);

        // Файлы читаются, пока история открыта: свежие записи ещё в -wal.
        var files = new[] { "", "-wal", "-shm" }.Select(suffix => _box.HistoryPath + suffix).ToList();
        Assert.All(files, f => Assert.True(File.Exists(f), f));
        var stored = string.Concat(files.Select(ReadShared));
        Assert.Contains("search_objects", stored);
        foreach (var secret in new[] { "127.0.0.1", AiSandbox.Password, "выдуманный_логин", "870101300123" })
        {
            Assert.DoesNotContain(secret, answers.ToString());
            Assert.DoesNotContain(secret, stored);
        }
    }

    private static string ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task CallWithoutHistoryIsRefused()
    {
        AllowLocal();
        File.WriteAllText(_box.HistoryPath, new string('x', 5000));

        var result = await _service.ListConnectionsAsync(_context, default);

        Assert.Equal(AiCallStatus.Denied, result.Status);
        Assert.Null(result.Data);
        Assert.Contains("историю", result.Error);
    }

    [Fact]
    public async Task BrokenPolicyIsRefusedAndRecorded()
    {
        AllowLocal();
        File.WriteAllText(_box.PolicyPath, "{");

        Assert.Equal(AiCallStatus.Denied, (await _service.ListConnectionsAsync(_context, default)).Status);
        Assert.Equal(AiCallStatus.Denied, LastCall().Status);
    }

    /// <summary>Каталог без сервера: много объектов, счёт загрузок и ожидание до отмены.</summary>
    private sealed class FakeMetadata : IDbMetadataProvider
    {
        public IReadOnlyList<DbObjectInfo> Objects { get; init; } = [];
        public bool Hang { get; init; }
        public int Loads { get; private set; }

        public IReadOnlyList<DbFolder> DatabaseFolders => [];
        public IReadOnlyList<DbFolder> ChildFolders(DbObjectKind parent) => [];

        public async Task<IReadOnlyList<DbObjectInfo>> GetObjectsAsync(string connectionString, DbObjectKind kind, CancellationToken cancellationToken)
        {
            if (Hang)
                await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
            if (kind == DbObjectKind.Table)
                Loads++;
            return Objects.Where(o => o.Kind == kind).ToList();
        }

        public async Task<DbObjectInfo?> FindObjectAsync(string connectionString, string? schema, string name, CancellationToken cancellationToken)
        {
            if (Hang)
                await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
            return new DbObjectInfo(DbObjectKind.Table, name, schema);
        }

        public Task<IReadOnlyList<DbObjectInfo>> GetDatabasesAsync(string connectionString, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DbObjectInfo>>([]);
        public Task<IReadOnlyList<DbObjectInfo>> GetChildrenAsync(string c, DbObjectInfo p, DbObjectKind k, CancellationToken t) =>
            Task.FromResult<IReadOnlyList<DbObjectInfo>>([]);
        public Task<IReadOnlyList<DbColumnInfo>> GetColumnsAsync(string c, DbObjectInfo i, CancellationToken t) =>
            Task.FromResult<IReadOnlyList<DbColumnInfo>>(
                Enumerable.Range(0, 5000).Select(n => new DbColumnInfo($"Длинное_имя_столбца_{n}", "int")).ToList());
        public Task<string> GetDefinitionAsync(string c, DbObjectInfo i, CancellationToken t) => throw new NotSupportedException("адрес srv");
        public Task<DbObjectPermissions> GetPermissionsAsync(string c, DbObjectInfo i, CancellationToken t) => throw new NotSupportedException();
        public Task<IReadOnlyList<DbForeignKey>> GetForeignKeysAsync(string c, CancellationToken t) =>
            Task.FromResult<IReadOnlyList<DbForeignKey>>([]);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    [Fact]
    public async Task LargeAnswerIsCutAndMarked()
    {
        AllowLocal();
        var fake = new FakeMetadata
        {
            Objects = Enumerable.Range(0, 2000).Select(n => new DbObjectInfo(DbObjectKind.Table, new string('я', 120) + n, "dbo")).ToList()
        };
        var service = new AiToolService(_box.Access, _box.History, _ => fake);

        var found = await service.SearchObjectsAsync(_context, "Учебная", "tempdb", null, null, 100_000, default);
        var table = await service.DescribeTableAsync(_context, "Учебная", "tempdb", "dbo", "T", default);

        Assert.True(found.Truncated);
        Assert.InRange(Ok(found).Count, 100, AiToolService.MaxLimit);
        Assert.True(table.Truncated);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(found).Length, 1, 256 * 1024);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(table).Length, 200 * 1024, 256 * 1024);
    }

    [Fact]
    public async Task ObjectListIsReloadedAfterTenMinutes()
    {
        AllowLocal();
        var clock = new Clock();
        var fake = new FakeMetadata();
        var service = new AiToolService(_box.Access, _box.History, _ => fake, clock);
        async Task<int> Loads(double minutes)
        {
            clock.Now = TimeSpan.FromMinutes(minutes);
            Ok(await service.SearchObjectsAsync(_context, "Учебная", "tempdb", "", null, 5, default));
            return fake.Loads;
        }

        Assert.Equal(1, await Loads(0));
        Assert.Equal(1, await Loads(9.9));
        Assert.Equal(2, await Loads(10));
    }

    [Fact]
    public async Task CancellationIsRecorded()
    {
        AllowLocal();
        var service = new AiToolService(_box.Access, _box.History, _ => new FakeMetadata { Hang = true });

        foreach (var call in new Func<CancellationToken, Task>[]
                 {
                     t => service.SearchObjectsAsync(_context, "Учебная", "tempdb", "", null, 5, t),
                     t => service.DescribeTableAsync(_context, "Учебная", "tempdb", "dbo", "T", t)
                 })
        {
            using var source = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call(source.Token));
            Assert.Equal(AiCallStatus.Cancelled, LastCall().Status);
        }
    }

    [Fact]
    public async Task UnexpectedErrorTextIsHidden()
    {
        AllowLocal(definitions: true);
        var service = new AiToolService(_box.Access, _box.History, _ => new FakeMetadata());

        var result = await service.GetDefinitionAsync(_context, "Учебная", "tempdb", "dbo", "T", default);

        Assert.Equal(AiCallStatus.Error, result.Status);
        Assert.DoesNotContain("srv", result.Error);
    }

    private sealed class NoQueries : IAiQueryService
    {
        public Task<AiToolResult<AiQueryResult>> ExecuteAsync(AiCallContext context, AiQueryCall call, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task CatalogHasSevenToolsWithoutContext()
    {
        AllowLocal();
        var tools = AiToolCatalog.Create(_service, new NoQueries(), _context);

        Assert.Equal(["list_connections", "list_databases", "search_objects", "describe_table", "get_relationships", "get_definition", "db_execute_readonly"],
            tools.Select(t => t.Name));
        Dictionary<string, string[]> expected = new()
        {
            ["list_connections"] = [],
            ["list_databases"] = ["connection"],
            ["search_objects"] = ["connection", "database", "namePart", "type", "limit"],
            ["describe_table"] = ["connection", "database", "schema", "name"],
            ["get_relationships"] = ["connection", "database", "table"],
            ["get_definition"] = ["connection", "database", "schema", "name"],
            ["db_execute_readonly"] =
                ["connection", "database", "sql", "parameters", "maxRows", "maxCellChars", "maxResponseBytes", "timeoutSeconds"]
        };
        Assert.All(tools, t => Assert.Equal(expected[t.Name],
            t.JsonSchema.TryGetProperty("properties", out var p) ? p.EnumerateObject().Select(x => x.Name) : []));
        Assert.Contains("Procedure", tools[2].JsonSchema.GetRawText());

        var answer = Assert.IsType<JsonElement>(await tools[1].InvokeAsync(new AIFunctionArguments { ["connection"] = "Учебная" }));
        Assert.Contains("tempdb", answer.GetRawText());
        Assert.Contains("\"Ok\"", answer.GetRawText());
        Assert.Equal(AiCallSource.Mcp, LastCall().Source);
    }
}

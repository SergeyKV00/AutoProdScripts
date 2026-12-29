using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.Core.Execution;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;

namespace AutoProdScripts.Core.Tests;

/// <summary>Весь путь db_execute_readonly на LocalDB с выдуманными людьми.</summary>
[Collection(nameof(AiPeople))]
[SupportedOSPlatform("windows")]
public sealed class AiQueryServiceTests : IDisposable
{
    private const string Ordinary = "SELECT Code, City FROM dbo.Patient ORDER BY Id";
    private const string Equality = "SELECT Code, Iin FROM dbo.Patient WHERE Iin = @iin";

    private readonly AiPeopleDatabases _db;
    private readonly AiSandbox _box = new();
    private readonly DbConnectionProfile _profile;
    private readonly Clock _clock = new();
    private readonly Confirmation _confirmation = new();
    private readonly AiRateLimitStore _usage;
    private readonly AiQueryService _service;
    private readonly AiCallContext _context = new(AiCallSource.Mcp, Guid.NewGuid());

    public AiQueryServiceTests(AiPeopleDatabases db)
    {
        _db = db;
        _profile = _box.Add("Учебная", @"(localdb)\MSSQLLocalDB");
        _box.Allow(_profile, false, db.Main, db.Second);
        _usage = new AiRateLimitStore(_box.History, _clock);
        _service = Service(_usage);
    }

    public void Dispose()
    {
        _service.Dispose();
        _box.Dispose();
    }

    private AiQueryService Service(AiRateLimitStore usage) =>
        new(_box.Access, _box.History, usage, _confirmation, Path.Combine(_box.Directory, "ai-pseudonym.key"), _clock);

    /// <summary>Часы лимитов двигаются вручную; две минуты ожидания ответа проходят сразу.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime > TimeSpan.FromMinutes(1) ? TimeSpan.FromMilliseconds(300) : dueTime, period);
    }

    private sealed class Confirmation : IAiConfirmation
    {
        public List<AiConfirmRequest> Asked { get; } = [];
        public CancellationToken Token { get; private set; }
        public Func<CancellationToken, Task<AiConfirmAnswer>> Answer { get; set; } = _ => Task.FromResult(AiConfirmAnswer.Allowed);

        public Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            Token = cancellationToken;
            return Answer(cancellationToken);
        }
    }

    private void Change(Action<AiPolicy, AiConnectionRule> change)
    {
        var policy = _box.Policies.Load().Policy;
        change(policy, policy.Connections[0]);
        _box.Policies.Save(policy);
    }

    private void DoNotAsk() => Change((_, rule) => rule.AllowAiQueriesWithoutConfirmation = true);

    private Task<AiToolResult<AiQueryResult>> RunAsync(
        string sql, AiRequestedLimits? limits = null, AiCallContext? context = null, CancellationToken token = default,
        string? database = null, params SqlParameterValue[] parameters) =>
        _service.ExecuteAsync(context ?? _context, new AiQueryCall("Учебная", database ?? _db.Main, sql, parameters, limits), token);

    private static SqlParameterValue Iin => new("@iin", SqlParameterKind.VarChar, AiPeopleDatabases.Iin);

    private AiCallRecord LastCall(AiCallContext? context = null) => _box.History.Calls((context ?? _context).SessionId)[^1];

    private static AiQueryResult Ok(AiToolResult<AiQueryResult> result)
    {
        Assert.True(result.Status == AiCallStatus.Ok, $"{result.Code}: {result.Error}");
        return result.Data!;
    }

    private void Refused(AiToolResult<AiQueryResult> result, string code, AiCallStatus status = AiCallStatus.Denied)
    {
        Assert.Equal((status, code), (result.Status, result.Code));
        Assert.Null(result.Data);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        var call = LastCall();
        Assert.Equal((status, code), (call.Status, call.Code));
    }

    private void Raw(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_box.HistoryPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task ChatAndMcpGetSameAnswer()
    {
        const string sql = "SELECT Code, City, FullName, Iin, Diagnosis, Extra FROM dbo.Patient ORDER BY Id";
        var chat = new AiCallContext(AiCallSource.Chat, Guid.NewGuid());

        var mcp = await RunAsync(sql);
        var other = await RunAsync(sql, context: chat);

        Assert.Equal(JsonSerializer.Serialize(mcp), JsonSerializer.Serialize(other));
        var data = Ok(mcp);
        Assert.Equal((2, false, 29), (data.ReturnedRows, mcp.Truncated, mcp.RemainingQueries));
        Assert.InRange(mcp.RemainingBytes!.Value, 1, 4 * 1024 * 1024 - 100);
        Assert.Null(data.Note);
        Assert.Equal([5, "Город"], data.Rows[0][..2]);
        Assert.StartsWith("PERSON_", (string)data.Rows[0][2]!);
        Assert.StartsWith("IIN_", (string)data.Rows[0][3]!);
        Assert.Equal(["[скрыто]", "[скрыто]"], data.Rows[0][4..]);
        Assert.Equal([AiColumnCategory.Ordinary, AiColumnCategory.Ordinary, AiColumnCategory.Personal, AiColumnCategory.Personal,
            AiColumnCategory.Sensitive, AiColumnCategory.Personal], data.Columns.Select(c => c.Category));

        var call = LastCall();
        Assert.Equal((AiCallStatus.Ok, 2, 29, AiConfirmAnswer.Allowed), (call.Status, call.Rows!.Value, call.RemainingQueries!.Value, call.Confirmation!.Value));
        var columns = _box.History.CallColumns(call.Id);
        Assert.Equal(["Code", "City", "FullName", "Iin", "Diagnosis", "Extra"], columns.Select(c => c.Name));
        Assert.Equal("value:iin", columns[5].Rule);
        Assert.Equal(new ColumnOrigin(_db.Main, "dbo", "Patient", "Iin"), Assert.Single(columns[3].Sources));
        // Найденное по значениям действует уже в следующем запросе.
        Refused(await RunAsync("SELECT Code FROM dbo.Patient ORDER BY Extra"), "protected:order_by");
    }

    [Fact]
    public async Task EachStepRefuses()
    {
        DoNotAsk();
        Refused(await _service.ExecuteAsync(_context, new AiQueryCall("Чужая", _db.Main, Ordinary, []), default), "access");
        Assert.Null(LastCall().Sql);
        Refused(await RunAsync(Ordinary, database: _db.Foreign), "access");
        Refused(await RunAsync(Ordinary, new AiRequestedLimits(Rows: 0)), "limit_value");
        Refused(await RunAsync(Ordinary, new AiRequestedLimits(TimeoutSeconds: -1)), "limit_value");
        Refused(await RunAsync("SELECT @a", parameters: new SqlParameterValue("@a", SqlParameterKind.Int, "не число")), "parameter_value");
        Refused(await RunAsync("SELECT 1", parameters: new SqlParameterValue("a b", SqlParameterKind.Int, "1")), "parameter_name");
        Refused(await RunAsync("DELETE dbo.Patient"), "read_only");
        Refused(await RunAsync("PRINT 'a'"), "select_only");
        Refused(await RunAsync("SELECT Нет FROM dbo.Patient"), "describe", AiCallStatus.Error);
        _clock.Now = _clock.Now.AddMinutes(2);
        Refused(await RunAsync("SELECT Code FROM dbo.Patient WHERE Iin LIKE '9%'"), "protected:where");
        Assert.Equal("Iin", (await RunAsync("SELECT MAX(Iin) FROM dbo.Patient")).Column);
    }

    [Fact]
    public async Task HistoryFailureClosesAnswer()
    {
        // Итог записать нельзя: таблица пропала, пока пользователь думал.
        _confirmation.Answer = _ =>
        {
            Raw("DROP TABLE call_columns;");
            return Task.FromResult(AiConfirmAnswer.Allowed);
        };
        var late = await RunAsync(Ordinary);
        Assert.Equal((AiCallStatus.Denied, "history"), (late.Status, late.Code));
        Assert.Null(late.Data);

        // Начало записать нельзя: до сервера и вопроса дело не доходит.
        Raw("DROP TABLE rate_events;");
        var early = await RunAsync(Ordinary);
        Assert.Equal((AiCallStatus.Denied, "history"), (early.Status, early.Code));
        Assert.Single(_confirmation.Asked);
    }

    [Fact]
    public async Task ThirtyFirstCallIsRefused()
    {
        // Считается каждый вызов, в том числе отклонённый.
        for (var i = 1; i <= 30; i++)
        {
            _clock.Now = _clock.Now.AddSeconds(10);
            var result = await RunAsync("SELECT");
            Assert.Equal(("syntax", 30 - i), (result.Code, result.RemainingQueries));
        }

        var last = await RunAsync(Ordinary);
        Refused(last, "limit:session");
        Assert.Equal(("limit:session", 0), (LastCall().Limit, last.RemainingQueries));
        // У другой сессии свой счёт.
        _clock.Now = _clock.Now.AddMinutes(2);
        Ok(await RunAsync(Ordinary, context: new AiCallContext(AiCallSource.Mcp, Guid.NewGuid())));
    }

    [Fact]
    public async Task EleventhCallInMinuteIsRefused()
    {
        var chat = new AiCallContext(AiCallSource.Chat, Guid.NewGuid());
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal("syntax", (await RunAsync("SELECT", context: i % 2 == 0 ? chat : _context)).Code);
            _clock.Now = _clock.Now.AddSeconds(1);
        }

        var refused = await RunAsync(Ordinary);
        Refused(refused, "limit:rate");
        Assert.Equal((50, 24), (refused.RetryAfterSeconds, refused.RemainingQueries));
        Assert.Equal("limit:rate", (await RunAsync(Ordinary)).Code);

        // Отказы окно не продлили: ровно через названное время место есть.
        _clock.Now = _clock.Now.AddSeconds(50);
        Assert.Equal("syntax", (await RunAsync("SELECT")).Code);
    }

    [Fact]
    public async Task RestartKeepsChatAndRateCounters()
    {
        var chat = new AiCallContext(AiCallSource.Chat, Guid.NewGuid());
        for (var i = 0; i < 9; i++)
            await RunAsync("SELECT", context: chat);
        _box.History.ClearCalls();

        using var restarted = Service(new AiRateLimitStore(_box.History, _clock));
        var call = new AiQueryCall("Учебная", _db.Main, "SELECT", []);
        Assert.Equal(("syntax", 20), ((await restarted.ExecuteAsync(chat, call, default)) is var r ? (r.Code, r.RemainingQueries) : default));
        Assert.Equal("limit:rate", (await restarted.ExecuteAsync(chat, call, default)).Code);
    }

    /// <summary>Выполняется в дочернем процессе; в обычном запуске проверять нечего.</summary>
    [Fact]
    public void ChildProcessUsesLimits()
    {
        if (ChildProcesses.WaitForStart() is not { } directory)
            return;
        using var history = new AiHistoryStore(Path.Combine(directory, "ai-history.db"));
        var usage = new AiRateLimitStore(history);
        var context = new AiCallContext(AiCallSource.Mcp, Guid.NewGuid());
        using var slot = usage.TryEnter();
        var allowed = Enumerable.Range(0, 8).Count(_ => usage.ChargeQuery(context, Guid.Empty, new AiLimits()).Limit is null);
        // Место держим, пока его не попробуют занять все.
        Thread.Sleep(3000);
        ChildProcesses.Report(directory, $"{allowed} {(slot is null ? 0 : 1)}");
    }

    [Fact]
    public async Task ProcessesShareLimits()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_box.Directory, "shared")).FullName;

        var results = await ChildProcesses.RunAsync(directory, $"{typeof(AiQueryServiceTests).FullName}.{nameof(ChildProcessUsesLimits)}", 3);

        var numbers = results.Select(r => r.Split(' ').Select(int.Parse).ToArray()).ToList();
        Assert.Equal((10, 1), (numbers.Sum(n => n[0]), numbers.Sum(n => n[1])));
    }

    [Fact]
    public async Task SecondQueryDoesNotRunAtTheSameTime()
    {
        DoNotAsk();
        using (_usage.TryEnter())
        {
            Refused(await RunAsync(Ordinary), "limit:concurrency");
            // Ожидание ответа место не занимает, и занятое место ему не мешает.
            Change((_, rule) => rule.AllowAiQueriesWithoutConfirmation = false);
            _confirmation.Answer = _ => Task.FromResult(AiConfirmAnswer.Denied);
            Refused(await RunAsync(Ordinary), "not_confirmed");
        }

        IDisposable? taken = null;
        _confirmation.Answer = _ =>
        {
            taken = _usage.TryEnter();
            Task.Delay(500).ContinueWith(_ => taken!.Dispose());
            return Task.FromResult(AiConfirmAnswer.Allowed);
        };
        Ok(await RunAsync(Ordinary));
        Assert.NotNull(taken);
    }

    [Fact]
    public async Task PermissionIsForOneRun()
    {
        var parameters = new List<SqlParameterValue> { Iin };
        _confirmation.Answer = _ =>
        {
            // Подмена после вопроса ничего не меняет: выполняется то, что показали.
            parameters[0] = Iin with { Text = "другое" };
            return Task.FromResult(AiConfirmAnswer.Allowed);
        };
        var first = await _service.ExecuteAsync(_context, new AiQueryCall("Учебная", _db.Main, Equality, parameters), default);
        Assert.Equal(1, Ok(first).ReturnedRows);
        Ok(await RunAsync(Equality, parameters: Iin));

        Assert.Equal(2, _confirmation.Asked.Count);
        var asked = _confirmation.Asked[0];
        Assert.Equal(("Учебная", _db.Main, Equality, $"{_db.Main}.dbo.Patient.Iin"), (asked.Connection, asked.Database, asked.Sql, asked.EqualityColumn));
        Assert.Equal(new AiConfirmParameter("@iin", "VarChar", AiPeopleDatabases.Iin), Assert.Single(asked.Parameters));
        Assert.Equal([$"{_db.Main}.dbo.Patient.Iin"], asked.ProtectedColumns);
        Assert.Equal([$"{_db.Main}.dbo.Patient.Iin"], LastCall().ConditionColumns);
        Assert.Equal(new AiCallParameter("@iin", "VarChar", false), Assert.Single(LastCall().Parameters));
    }

    [Fact]
    public async Task EqualityIsAlwaysAsked()
    {
        DoNotAsk();
        Ok(await RunAsync(Ordinary));
        Assert.Empty(_confirmation.Asked);
        Assert.Null(LastCall().Confirmation);

        _confirmation.Answer = _ => Task.FromResult(AiConfirmAnswer.Denied);
        Refused(await RunAsync(Equality, parameters: Iin), "not_confirmed");
        Assert.Single(_confirmation.Asked);
    }

    [Theory]
    [InlineData(AiConfirmAnswer.Denied)]
    [InlineData(AiConfirmAnswer.TimedOut)]
    [InlineData(AiConfirmAnswer.Unavailable)]
    public async Task NoAnswerMeansNo(AiConfirmAnswer expected)
    {
        _confirmation.Answer = expected switch
        {
            AiConfirmAnswer.Denied => _ => Task.FromResult(AiConfirmAnswer.Denied),
            AiConfirmAnswer.TimedOut => _ => new TaskCompletionSource<AiConfirmAnswer>().Task,
            _ => _ => throw new InvalidOperationException("нет рабочего стола")
        };

        Refused(await RunAsync(Ordinary), "not_confirmed");

        Assert.Equal(expected, LastCall().Confirmation);
        // Окну сообщили, что ответа больше не ждут.
        Assert.True(_confirmation.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task CancelledQuestionIsRecorded()
    {
        using var source = new CancellationTokenSource();
        _confirmation.Answer = _ =>
        {
            source.Cancel();
            return new TaskCompletionSource<AiConfirmAnswer>().Task;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(Ordinary, token: source.Token));

        Assert.Equal(AiCallStatus.Cancelled, LastCall().Status);
    }

    [Fact]
    public async Task PolicyChangeWhileWaitingStopsQuery()
    {
        _confirmation.Answer = _ =>
        {
            Change((_, rule) => rule.Databases.Remove(_db.Main));
            return Task.FromResult(AiConfirmAnswer.Allowed);
        };

        Refused(await RunAsync(Ordinary), "policy_changed");
        Assert.Equal(AiConfirmAnswer.Allowed, LastCall().Confirmation);
    }

    // 2 в 40-й степени строк: сама не закончится.
    private static string Endless() =>
        "SELECT COUNT_BIG(*) AS n FROM dbo.Patient a0" + string.Concat(Enumerable.Range(1, 39).Select(i => $" CROSS JOIN dbo.Patient a{i}"));

    [Fact]
    public async Task RunningQueryStopsOnCancelAndTimeout()
    {
        DoNotAsk();
        using (var source = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(Endless(), token: source.Token));
        Assert.Equal(AiCallStatus.Cancelled, LastCall().Status);

        var late = await RunAsync(Endless(), new AiRequestedLimits(TimeoutSeconds: 1));
        Refused(late, "server", AiCallStatus.Error);
        Assert.Equal(-2, late.ErrorNumber);
        // Место освободилось.
        Ok(await RunAsync(Ordinary));
    }

    [Fact]
    public async Task ServerErrorHidesValue()
    {
        DoNotAsk();

        var failed = await RunAsync("SELECT\n CAST(City AS int) AS n FROM dbo.Patient");

        Refused(failed, "server", AiCallStatus.Error);
        Assert.Equal((245, 245), (failed.ErrorNumber, LastCall().ErrorNumber));
        Assert.StartsWith("Значение не преобразуется в нужный тип.", failed.Error);
        Assert.DoesNotContain("Город", JsonSerializer.Serialize(failed, Readable));

        // Предупреждение сервера о NULL в агрегате приходит сообщением, а не строкой.
        var warned = await RunAsync("SELECT MAX(NULLIF(Code, 6)) AS n FROM dbo.Patient");
        Assert.Equal(5, Ok(warned).Rows[0][0]);
        Assert.DoesNotContain("NULL", JsonSerializer.Serialize(warned, Readable));
    }

    [Fact]
    public void ErrorNamesOnlyWhatQueryNames()
    {
        const string sql = "SELECT Возраст, [Две части], 'Секрет' FROM dbo.Нет";

        Assert.Equal("Возраст", AiErrorText.Name(207, "Invalid column name 'Возраст'.", sql));
        Assert.Equal("dbo.Нет", AiErrorText.Name(208, "Недопустимое имя объекта \"dbo.Нет\".", sql));
        Assert.Equal("Две части", AiErrorText.Name(207, "Invalid column name 'Две части'.", sql));
        Assert.Null(AiErrorText.Name(102, "Incorrect syntax near 'Секрет'.", sql));
        Assert.Null(AiErrorText.Name(245, "Conversion failed when converting 'Возраст'.", sql));
        Assert.Null(AiErrorText.Name(207, $"Invalid column name '{AiPeopleDatabases.Iin}'.", $"SELECT [{AiPeopleDatabases.Iin}]"));
        Assert.Null(AiErrorText.Name(207, "Invalid column name 'Выдуманов Тест Примерович'.", "SELECT [Выдуманов Тест Примерович]"));
        Assert.Equal("Нет такой колонки: Возраст. Строка 3.", AiErrorText.Describe(207, 3, "Возраст"));
    }

    [Fact]
    public async Task ReasonOfTruncationIsNamed()
    {
        DoNotAsk();
        async Task<AiToolResult<AiQueryResult>> Cut(AiRequestedLimits? limits, string sql = Ordinary)
        {
            var result = await RunAsync(sql, limits);
            Ok(result);
            Assert.True(result.Truncated);
            Assert.Equal(string.Join(',', result.Data!.TruncatedBy), LastCall().Limit);
            return result;
        }

        var rows = (await Cut(new AiRequestedLimits(Rows: 1))).Data!;
        Assert.Equal((1, "rows"), (rows.ReturnedRows, Assert.Single(rows.TruncatedBy)));
        Assert.Contains("неизвестно", rows.Note);
        var cell = (await Cut(new AiRequestedLimits(CellChars: 5))).Data!;
        Assert.Equal(("cell", "[скрыто]"), (Assert.Single(cell.TruncatedBy), cell.Rows[1][1]));
        Assert.Null(cell.Note);
        var many = "SELECT a.City, b.City AS c FROM dbo.Patient a" + string.Concat("bcdefgh".Select(x => $" CROSS JOIN dbo.Patient {x}"));
        var bytes = await Cut(new AiRequestedLimits(ResponseBytes: 3000), many);
        Assert.Contains("bytes", bytes.Data!.TruncatedBy);
        Assert.InRange(JsonSerializer.SerializeToUtf8Bytes(bytes).Length, 1000, 3000);
        Change((policy, _) => policy.Limits.MaxReadBytes = 40);
        Assert.Contains("read", (await Cut(null, many)).Data!.TruncatedBy);
        // Просьба больше настройки ничего не увеличивает.
        Change((policy, _) => (policy.Limits.MaxReadBytes, policy.Limits.MaxRows) = (1_000_000, 1));
        Assert.Equal(1, (await Cut(new AiRequestedLimits(Rows: 2000))).Data!.ReturnedRows);
    }

    [Fact]
    public async Task SessionVolumeIsSharedByAllTools()
    {
        DoNotAsk();
        Change((policy, _) => policy.Limits.MaxSessionBytes = 1500);
        var tools = new AiToolService(_box.Access, _box.History, usage: _usage);
        Ok(await RunAsync(Ordinary));

        AiToolResult<IReadOnlyList<string>> list;
        var count = 0;
        do
            list = await tools.ListDatabasesAsync(_context, "Учебная", default);
        while (list.Status == AiCallStatus.Ok && ++count < 50);

        Assert.InRange(count, 1, 20);
        Assert.Equal((AiCallStatus.Denied, "limit:session_bytes"), (list.Status, list.Code));
        Refused(await RunAsync("SELECT * FROM dbo.Patient"), "limit:session_bytes");
    }

    [Fact]
    public void ZeroLimitClosesAccess()
    {
        foreach (var limits in new[]
                 {
                     new AiLimits { MaxRows = 0 }, new AiLimits { MaxRows = 2001 }, new AiLimits { TimeoutSeconds = 0 }, new AiLimits { TimeoutSeconds = 121 },
                     new AiLimits { MaxCellChars = 8001 }, new AiLimits { MaxReadBytes = 0 }, new AiLimits { MaxResponseBytes = 2_000_000 },
                     new AiLimits { MaxSqlQueriesPerSession = 0 }, new AiLimits { MaxSqlQueriesPerMinutePerConnection = 0 }, new AiLimits { MaxSessionBytes = 0 }
                 })
            Assert.Throws<InvalidOperationException>(() => Change((policy, _) => policy.Limits = limits));

        File.WriteAllText(_box.PolicyPath, File.ReadAllText(_box.PolicyPath).Replace("\"MaxRows\": 200", "\"MaxRows\": 0"));
        Assert.NotNull(_box.Policies.Load().Error);
    }

    [Fact]
    public async Task DeepQueryDoesNotOverflowStack()
    {
        DoNotAsk();
        foreach (var sql in new[]
                 {
                     "SELECT " + new string('(', 20_000) + "1" + new string(')', 20_000), "SELECT 1" + string.Concat(Enumerable.Repeat("+1", 20_000)),
                     "SELECT " + string.Concat(Enumerable.Repeat("CASE WHEN 1=1 THEN ", 2_000)) + "1", "SELECT '" + new string('a', 70_000) + "'"
                 })
            Refused(await RunAsync(sql), "sql_too_complex");

        // Самое сложное из допустимого до разбора: ответ или отказ, но не закрытие приложения.
        foreach (var sql in new[]
                 {
                     "SELECT 1" + string.Concat(Enumerable.Repeat("+1", 1_490)), "SELECT " + string.Concat(Enumerable.Repeat("- ", 2_900)) + "1",
                     "SELECT 1 WHERE " + string.Concat(Enumerable.Repeat("NOT ", 2_900)) + "1=1",
                     "SELECT " + new string('(', 99) + "1" + new string(')', 99)
                 })
            Assert.NotEqual("history", (await RunAsync(sql)).Code);
        Ok(await RunAsync("SELECT 1" + string.Concat(Enumerable.Repeat("+1", 200))));
    }

    [Fact]
    public async Task CatalogRunsQuery()
    {
        var tool = AiToolCatalog.Create(new AiToolService(_box.Access, _box.History), _service, _context)[^1];
        using var parameters = JsonDocument.Parse($$"""[{ "name": "iin", "type": "VarChar", "value": "{{AiPeopleDatabases.Iin}}" }]""");

        var answer = Assert.IsType<JsonElement>(await tool.InvokeAsync(new AIFunctionArguments
        {
            ["connection"] = "Учебная", ["database"] = _db.Main, ["sql"] = Equality, ["parameters"] = parameters.RootElement, ["maxRows"] = 5
        })).GetRawText();

        Assert.Contains("IIN_", answer);
        Assert.Contains("\"Pseudonym\"", answer);
        Assert.DoesNotContain(AiPeopleDatabases.Iin, answer);
    }

    private static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [Fact]
    public async Task ValuesStayOutOfAnswersAndHistory()
    {
        var iin = AiPeopleDatabases.Iin;
        var answers = new StringBuilder();
        foreach (var (sql, parameters) in new (string, SqlParameterValue[])[]
                 {
                     ("SELECT * FROM dbo.Patient", []), (Equality, [Iin]), ("SELECT * FROM dbo.VUnion", []),
                     ($"SELECT Code FROM dbo.Patient WHERE City = N'{iin}' -- Выдуманов", []), ($"SELECT Code FROM dbo.Patient WHERE Iin = '{iin}'", []),
                     ($"SELECT [{iin}] FROM dbo.Patient", []), ("SELECT CAST(Extra AS int) FROM dbo.Patient", []),
                     ("SELECT @p", [new($"@p{iin}", SqlParameterKind.Date, "Выдуманов")]), ($"SELECT '{iin}' FROM", [])
                 })
            answers.AppendLine(JsonSerializer.Serialize(await RunAsync(sql, parameters: parameters), Readable));

        var stored = string.Concat(new[] { "", "-wal" }.Select(suffix =>
        {
            using var file = new FileStream(_box.HistoryPath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file, Encoding.UTF8);
            return reader.ReadToEnd();
        }));
        Assert.Contains("db_execute_readonly", stored);
        Assert.Contains("PERSON_", answers.ToString());
        Assert.DoesNotContain("PERSON_", stored);
        foreach (var value in new[]
                 {
                     iin, AiPeopleDatabases.ZeroIin[1..], "Выдуманов", "Примерович", AiPeopleDatabases.Phone, "Test.Person", "1990-01-01",
                     AiPeopleDatabases.Secret, "заметка"
                 })
        {
            Assert.DoesNotContain(value, answers.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, stored, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void OnlyTwoClassesRunSql()
    {
        var directory = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "AutoProdScripts.Core", "Ai");
        var sources = Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories).ToDictionary(f => Path.GetFileName(f), File.ReadAllText);

        Assert.Equal(["AiQueryService.cs", "ColumnOriginReader.cs"], sources.Where(s => s.Value.Contains("QueryRunner.")).Select(s => s.Key).Order());
        Assert.DoesNotContain(sources, s => s.Value.Contains("new SqlConnection(") || s.Value.Contains("new SqlCommand(") || s.Value.Contains("AllowDataChanges"));
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}

public class AiConfirmProtocolTests
{
    private static AiConfirmRequest Request() => new(Guid.NewGuid(), "Учебная", "db", "SELECT 1\n-- «ё» 😀",
        [new("@a", "NVarChar", "строка\nдве"), new("@b", "Int", null)], ["db.dbo.T.C"], "db.dbo.T.C", 120);

    [Fact]
    public void RequestAndAnswerSurviveExchange()
    {
        var request = Request();
        using var input = new MemoryStream();
        AiConfirmProtocol.WriteRequest(input, request);
        Assert.Equal(1, input.ToArray().Count(b => b == '\n'));
        input.Position = 0;
        Assert.Equal(JsonSerializer.Serialize(request), JsonSerializer.Serialize(AiConfirmProtocol.ReadRequest(input)));

        foreach (var answer in Enum.GetValues<AiConfirmAnswer>())
        {
            using var output = new MemoryStream();
            AiConfirmProtocol.WriteAnswer(output, request.Id, answer);
            output.Position = 0;
            Assert.Equal(answer, AiConfirmProtocol.ReadAnswer(output, request.Id));
            // Ответ на чужой вопрос разрешением не станет.
            output.Position = 0;
            Assert.Equal(AiConfirmAnswer.Unavailable, AiConfirmProtocol.ReadAnswer(output, Guid.NewGuid()));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("не json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Version":2,"Id":"00000000-0000-0000-0000-000000000000","Answer":"Allowed"}""")]
    [InlineData("""{"Version":1,"Id":"00000000-0000-0000-0000-000000000000","Answer":77}""")]
    [InlineData("""{"Version":1,"Request":{"Connection":"a"}}""")]
    public void BrokenExchangeMeansNo(string line)
    {
        MemoryStream Stream() => new(Encoding.UTF8.GetBytes(line));
        Assert.Null(AiConfirmProtocol.ReadRequest(Stream()));
        Assert.NotEqual(AiConfirmAnswer.Allowed, AiConfirmProtocol.ReadAnswer(Stream(), Guid.Empty));
    }
}

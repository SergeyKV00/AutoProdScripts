using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.McpServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.AI;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AutoProdScripts.Core.Tests;

/// <summary>Сервер MCP настоящим процессом, клиент — из SDK. Данные выдуманные, папка временная.</summary>
[Collection(nameof(AiPeople))]
[SupportedOSPlatform("windows")]
public sealed class McpServerTests : IDisposable
{
    private const string Ordinary = "SELECT Code, City FROM dbo.Patient ORDER BY Id";

    private static readonly string Host = Path.Combine(AppContext.BaseDirectory, "AutoProdScripts.McpTestHost.exe");
    private static readonly string RealServer = Path.Combine(AppContext.BaseDirectory, "AutoProdScripts.McpServer.exe");

    private readonly AiPeopleDatabases _db;
    private readonly AiSandbox _box = new();
    private readonly DbConnectionProfile _profile;
    private readonly StringBuilder _errors = new();

    public McpServerTests(AiPeopleDatabases db)
    {
        _db = db;
        _profile = _box.Add("Учебная", @"(localdb)\MSSQLLocalDB");
        _box.Allow(_profile, true, db.Main, db.Second);
    }

    public void Dispose() => _box.Dispose();

    private void DoNotAsk()
    {
        var policy = _box.Policies.Load().Policy;
        policy.Connections[0].AllowAiQueriesWithoutConfirmation = true;
        _box.Policies.Save(policy);
    }

    private Dictionary<string, string?> Environment() => new()
    {
        ["APS_TEST_FAKE_WINDOW"] = _box.Directory,
        ["DOTNET_TEST_SETTING"] = "1"
    };

    private Task<McpClient> StartAsync(string? confirmExe = null, string clientName = "Проверка") =>
        McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Host,
            Arguments = [_box.Directory, confirmExe ?? Host],
            EnvironmentVariables = Environment(),
            StandardErrorLines = line =>
            {
                lock (_errors)
                    _errors.AppendLine(line);
            }
        }), new McpClientOptions { ClientInfo = new Implementation { Name = clientName, Version = "1.2" } });

    private Dictionary<string, object?> Query(string sql, params object[] parameters) => new()
    {
        ["connection"] = "Учебная", ["database"] = _db.Main, ["sql"] = sql, ["parameters"] = parameters
    };

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var text = Text(await client.CallToolAsync(tool, arguments));
        // Отступы сделали бы ответ больше, чем посчитали лимиты.
        Assert.DoesNotContain('\n', text);
        return JsonDocument.Parse(text).RootElement;
    }

    private Task<JsonElement> RunAsync(McpClient client, string sql) => CallAsync(client, "db_execute_readonly", Query(sql));

    private static string? Code(JsonElement answer) => answer.TryGetProperty("code", out var code) ? code.GetString() : answer.GetProperty("status").GetString();

    private IReadOnlyList<AiCallRecord> Calls()
    {
        using var history = new AiHistoryStore(_box.HistoryPath);
        return history.Write(db => db.Read("SELECT DISTINCT session_id FROM calls;", r => Guid.Parse(r.GetString(0))))
            .SelectMany(history.Calls).OrderBy(c => c.Id).ToList();
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int seconds = 20)
    {
        for (var watch = Stopwatch.StartNew(); watch.Elapsed < TimeSpan.FromSeconds(seconds); await Task.Delay(50))
        {
            if (condition())
                return true;
        }

        return false;
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private async Task<int> WindowAsync()
    {
        Assert.True(await UntilAsync(() => Directory.GetFiles(_box.Directory, "*.window").Length > 0));
        return int.Parse(Path.GetFileNameWithoutExtension(Directory.GetFiles(_box.Directory, "*.window")[0]));
    }

    private sealed class Yes : IAiConfirmation
    {
        public Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken) => Task.FromResult(AiConfirmAnswer.Allowed);
    }

    /// <summary>Рабочий сервер, а не тестовый. Инструменты не вызываются: настоящие данные пользователя не читаются.</summary>
    [Fact]
    public async Task RealServerListsSevenToolsOfCatalog()
    {
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(
            new StdioClientTransportOptions { Command = RealServer, Arguments = [_box.Directory, "--anything"] }));

        var tools = await client.ListToolsAsync();

        var usage = new AiRateLimitStore(_box.History);
        using var queries = new AiQueryService(_box.Access, _box.History, usage, new Yes(), Path.Combine(_box.Directory, "ai-pseudonym.key"));
        var catalog = AiToolCatalog.Create(new AiToolService(_box.Access, _box.History), queries, new AiCallContext(AiCallSource.Mcp, Guid.NewGuid()));
        Assert.Equal(7, tools.Count);
        foreach (var function in catalog)
        {
            var tool = Assert.Single(tools, t => t.Name == function.Name);
            Assert.Equal(function.Description, tool.Description);
            Assert.True(JsonElement.DeepEquals(function.JsonSchema, tool.JsonSchema), function.Name);
        }

        Assert.Equal(AiToolCatalog.Instructions, client.ServerInstructions);
        Assert.Equal("AutoProdScripts", client.ServerInfo?.Name);
    }

    [Fact]
    public async Task EnvironmentCannotRedirectData()
    {
        async Task<string> FoldersAsync(bool forged)
        {
            var start = new ProcessStartInfo(Host, "--folders") { RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var name in forged ? new[] { "APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOMEPATH", "HOME" } : [])
                start.Environment[name] = _box.Directory;
            using var process = Process.Start(start)!;
            var output = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
            return output;
        }

        var expected = await FoldersAsync(forged: false);
        Assert.Equal(expected, await FoldersAsync(forged: true));
        Assert.Equal(new[] { System.Environment.SpecialFolder.ApplicationData, System.Environment.SpecialFolder.LocalApplicationData }
                .Select(f => Path.Combine(System.Environment.GetFolderPath(f), "AutoProdScripts"))
                .Append(Path.Combine(Directory.GetParent(AppContext.BaseDirectory.TrimEnd('\\'))!.FullName, "AutoProdScripts.exe")),
            JsonSerializer.Deserialize<string[]>(expected)!);
    }

    [Fact]
    public async Task TestPolicyScriptAllowsOneDatabase()
    {
        File.Delete(_box.PolicyPath);
        var other = _box.Add("С портом", "srv", p => p.Port = 1444);
        var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "packaging", "ai-test-policy.ps1"));
        async Task<int> AllowAsync(string connection)
        {
            using var process = Process.Start(new ProcessStartInfo("powershell",
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Connection", connection, "-Database", _db.Main, "-Directory", _box.Directory])
            {
                CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
            })!;
            await Task.WhenAll(process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            await process.WaitForExitAsync();
            return process.ExitCode;
        }

        Assert.NotEqual(0, await AllowAsync("Нет такого"));
        Assert.Equal(0, await AllowAsync("С портом"));
        Assert.Equal(["С портом"], _box.Access.Load().ConnectionNames());
        // Готовый файл скрипт не трогает.
        Assert.NotEqual(0, await AllowAsync("Учебная"));
        File.Delete(_box.PolicyPath);
        Assert.Equal(0, await AllowAsync("Учебная"));
        Assert.Equal(_db.Main, _box.Access.Load().Database("Учебная", _db.Main).Database);
        Assert.NotEqual(other.Id, _box.Policies.Load().Policy.Connections.Single().ConnectionId);
    }

    [Fact]
    public async Task AnswersAreTheSameAsFromCatalog()
    {
        var table = new Dictionary<string, object?> { ["connection"] = "Учебная", ["database"] = _db.Main, ["schema"] = "dbo", ["name"] = "Patient" };
        var calls = new (string Tool, Dictionary<string, object?> Arguments)[]
        {
            ("list_connections", []), ("list_databases", new() { ["connection"] = "Учебная" }), ("list_databases", new() { ["connection"] = "Чужая" }),
            ("search_objects", new() { ["connection"] = "Учебная", ["database"] = _db.Main, ["namePart"] = "Patient", ["type"] = "Table" }),
            ("search_objects", new() { ["connection"] = "Учебная", ["database"] = _db.Foreign }),
            ("describe_table", table), ("get_relationships", new() { ["connection"] = "Учебная", ["database"] = _db.Main, ["table"] = "dbo.Patient" }),
            ("get_definition", new(table) { ["name"] = "VPatient" }),
            ("db_execute_readonly", Query("SELECT Code, City, FullName, Iin, Diagnosis FROM dbo.Patient ORDER BY Id")),
            ("db_execute_readonly", Query("SELECT Code FROM dbo.Patient WHERE Iin LIKE '9%'")),
            ("db_execute_readonly", Query("DELETE dbo.Patient")),
            ("db_execute_readonly", Query("SELECT Code, Iin FROM dbo.Patient WHERE Iin = @iin",
                new { name = "iin", type = "VarChar", value = AiPeopleDatabases.Iin }))
        };
        var usage = new AiRateLimitStore(_box.History);
        using var queries = new AiQueryService(_box.Access, _box.History, usage, new Yes(), Path.Combine(_box.Directory, "ai-pseudonym.key"));
        var catalog = AiToolCatalog.Create(new AiToolService(_box.Access, _box.History, usage: usage), queries, new AiCallContext(AiCallSource.Mcp, Guid.NewGuid()));
        await using var client = await StartAsync();

        var statuses = new List<string?>();
        foreach (var (tool, arguments) in calls)
        {
            // Аргументы приходят в каталог так же, как от модели, — разобранным JSON.
            var direct = await catalog.Single(f => f.Name == tool).InvokeAsync(new AIFunctionArguments(
                JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value)));
            var answer = await CallAsync(client, tool, arguments);
            Assert.True(JsonElement.DeepEquals(Assert.IsType<JsonElement>(direct), answer), $"{tool}: {direct} / {answer}");
            statuses.Add(Code(answer));
        }

        Assert.Equal(["Ok", "Ok", "Denied", "Ok", "Denied", "Ok", "Ok", "Ok", "Ok", "protected:where", "read_only", "Ok"], statuses);
        using var history = new AiHistoryStore(_box.HistoryPath);
        var names = history.Write(db => db.Read("SELECT client_name || ' ' || client_version FROM sessions WHERE client_name IS NOT NULL;", r => r.GetString(0)));
        Assert.Equal("Проверка 1.2", Assert.Single(names));
        Assert.Equal(calls.Length * 2, Calls().Count);
    }

    [Theory]
    [InlineData("deny", AiConfirmAnswer.Denied)]
    [InlineData("garbage", AiConfirmAnswer.Unavailable)]
    [InlineData("flood", AiConfirmAnswer.Unavailable)]
    [InlineData("silent", AiConfirmAnswer.Unavailable)]
    [InlineData("code", AiConfirmAnswer.Unavailable)]
    [InlineData("other", AiConfirmAnswer.Unavailable)]
    public async Task OnlyClearYesRunsQuery(string mark, AiConfirmAnswer expected)
    {
        await using var client = await StartAsync();

        Assert.Equal("not_confirmed", Code(await RunAsync(client, $"/*{mark}*/ {Ordinary}")));

        Assert.Equal(expected, Calls()[^1].Confirmation);
    }

    [Fact]
    public async Task WindowGetsValuesOnlyThroughInput()
    {
        await using (var client = await StartAsync())
        {
            var answer = await CallAsync(client, "db_execute_readonly", Query("SELECT Code FROM dbo.Patient WHERE Iin = @iin",
                new { name = "iin", type = "VarChar", value = AiPeopleDatabases.Iin }));
            Assert.Equal("Ok", Code(answer));
        }

        await using (var client = await StartAsync(confirmExe: Path.Combine(_box.Directory, "нет.exe")))
            Assert.Equal("not_confirmed", Code(await RunAsync(client, Ordinary)));

        using var window = JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(_box.Directory, "*.window"))));
        Assert.EndsWith(" " + AiConfirmProtocol.Argument, window.RootElement.GetProperty("Command").GetString()!.TrimEnd());
        Assert.Equal(JsonValueKind.Null, window.RootElement.GetProperty("Runtime").ValueKind);
        Assert.Equal(AiPeopleDatabases.Iin, window.RootElement.GetProperty("Values")[0].GetString());
    }

    [Theory]
    [InlineData("Выполнить один раз", "Ok")]
    [InlineData("Отклонить", "not_confirmed")]
    public async Task RealWindowAnswers(string button, string expected)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "AutoProdScripts", "bin", configuration, "net10.0-windows", "AutoProdScripts.exe"));
        await using var client = await StartAsync(exe);
        var before = Process.GetProcessesByName("AutoProdScripts").Select(p => p.Id).ToHashSet();

        var answer = RunAsync(client, Ordinary);
        Process? window = null;
        Assert.True(await UntilAsync(() => (window = Process.GetProcessesByName("AutoProdScripts").FirstOrDefault(p => !before.Contains(p.Id))) is not null));
        var script = $$"""
            Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
            $A = [Windows.Automation.AutomationElement]
            for ($i = 0; $i -lt 100; $i++) {
              $w = $A::RootElement.FindFirst('Children', (New-Object Windows.Automation.PropertyCondition($A::ProcessIdProperty, {{window!.Id}})))
              if ($w) { $b = $w.FindFirst('Descendants', (New-Object Windows.Automation.PropertyCondition($A::NameProperty, '{{button}}')))
                if ($b) { $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); exit 0 } }
              Start-Sleep -Milliseconds 100 }
            exit 1
            """;
        using var click = Process.Start(new ProcessStartInfo("powershell",
            ["-NoProfile", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))]) { CreateNoWindow = true })!;

        Assert.Equal(expected, Code(await answer.WaitAsync(TimeSpan.FromSeconds(60))));
        await click.WaitForExitAsync();
        Assert.False(IsRunning(window.Id));
    }

    [Fact]
    public async Task CancelWhileWaitingClosesWindow()
    {
        await using var client = await StartAsync();
        using var cancel = new CancellationTokenSource();
        var progress = new TaskCompletionSource();

        var call = client.CallToolAsync("db_execute_readonly", Query($"/*hang*/ {Ordinary}"),
            new Waiting(progress), cancellationToken: cancel.Token).AsTask();
        var window = await WindowAsync();
        // Пока пользователь думает, клиент получает уведомления.
        await progress.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(IsRunning(window));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(await UntilAsync(() => !IsRunning(window)));
        Assert.True(await UntilAsync(() => Calls()[^1].Status == AiCallStatus.Cancelled));
    }

    private sealed class Waiting(TaskCompletionSource source) : IProgress<ProgressNotificationValue>
    {
        public void Report(ProgressNotificationValue value) => source.TrySetResult();
    }

    private static string Endless() =>
        "SELECT COUNT_BIG(*) AS n FROM dbo.Patient a0" + string.Concat(Enumerable.Range(1, 39).Select(i => $" CROSS JOIN dbo.Patient a{i}"));

    private bool IsServerBusy()
    {
        using var connection = new SqlConnection(AiPeopleDatabases.ConnectionString(_db.Main));
        connection.Open();
        using var command = new SqlCommand("SELECT COUNT(*) FROM sys.dm_exec_requests r JOIN sys.dm_exec_sessions s ON s.session_id = r.session_id "
            + "WHERE s.program_name = 'AutoProdScripts MCP' AND r.database_id = DB_ID()", connection);
        return (int)command.ExecuteScalar() > 0;
    }

    [Fact]
    public async Task CancelReachesSqlServer()
    {
        DoNotAsk();
        await using var client = await StartAsync();
        using var cancel = new CancellationTokenSource();

        var call = client.CallToolAsync("db_execute_readonly", Query(Endless()), cancellationToken: cancel.Token).AsTask();
        Assert.True(await UntilAsync(IsServerBusy));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.True(await UntilAsync(() => !IsServerBusy(), 10));
        Assert.True(await UntilAsync(() => Calls()[^1].Status == AiCallStatus.Cancelled));
        Assert.Equal("Ok", Code(await RunAsync(client, Ordinary)));
    }

    [Fact]
    public async Task AccessIsReadOnEveryCall()
    {
        DoNotAsk();
        await using var client = await StartAsync();
        Assert.Equal("Ok", Code(await RunAsync(client, Ordinary)));
        var policy = File.ReadAllText(_box.PolicyPath);
        var connections = File.ReadAllText(_box.ConnectionsPath);
        async Task ClosedAsync()
        {
            Assert.Equal("access", Code(await RunAsync(client, Ordinary)));
            Assert.Equal("Denied", Code(await CallAsync(client, "list_databases", new() { ["connection"] = "Учебная" })));
        }

        var revoked = _box.Policies.Load().Policy;
        revoked.Connections.Clear();
        _box.Policies.Save(revoked);
        await ClosedAsync();
        File.WriteAllText(_box.PolicyPath, policy[..^20]);
        await ClosedAsync();
        Assert.Equal("Denied", Code(await CallAsync(client, "list_connections", [])));
        File.WriteAllText(_box.PolicyPath, policy);
        File.WriteAllText(_box.ConnectionsPath, connections[..^20]);
        await ClosedAsync();
        // Сервер ничего не исправляет и не переименовывает.
        Assert.Equal(connections[..^20], File.ReadAllText(_box.ConnectionsPath));
        File.WriteAllText(_box.ConnectionsPath, connections.Replace("MSSQLLocalDB", "other"));
        await ClosedAsync();
        File.WriteAllText(_box.ConnectionsPath, connections);
        Assert.Equal("Ok", Code(await RunAsync(client, Ordinary)));
        Assert.Equal(policy, File.ReadAllText(_box.PolicyPath));
    }

    [Fact]
    public async Task TwoServersShareRateLimit()
    {
        await using var first = await StartAsync();
        await using var second = await StartAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => RunAsync(i % 2 == 0 ? first : second, "SELECT")));

        Assert.Equal((10, 6), (answers.Count(a => Code(a) == "syntax"), answers.Count(a => Code(a) == "limit:rate")));
    }

    /// <summary>Обмен без SDK: видно каждую строку STDOUT.</summary>
    private sealed class RawServer : IDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _errors;

        public RawServer(string directory, Dictionary<string, string?> environment)
        {
            var start = new ProcessStartInfo(Host, [directory, Host])
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var (name, value) in environment)
                start.Environment[name] = value;
            _process = Process.Start(start)!;
            _errors = _process.StandardError.ReadToEndAsync();
        }

        public List<string> Lines { get; } = [];

        public void Send(string line)
        {
            _process.StandardInput.WriteLine(line);
            _process.StandardInput.Flush();
        }

        public void Send(int id, string method, object parameters) =>
            Send(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }));

        public async Task ReadAnswerAsync(int id)
        {
            while (await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)) is { } line)
            {
                Lines.Add(line);
                if (JsonDocument.Parse(line).RootElement.TryGetProperty("id", out var found) && found.ValueKind == JsonValueKind.Number && found.GetInt32() == id)
                    return;
            }

            Assert.Fail("Сервер закрыл STDOUT без ответа.");
        }

        public async Task StartAsync(string client)
        {
            Send(1, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = client, version = "1" } });
            await ReadAnswerAsync(1);
            Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        /// <returns>Код завершения и всё, что было в STDERR.</returns>
        public async Task<(int Code, string Errors)> CloseAsync()
        {
            _process.StandardInput.Close();
            while (await _process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)) is { } line)
                Lines.Add(line);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _process.WaitForExitAsync(timeout.Token);
            return (_process.ExitCode, await _errors);
        }

        public void Dispose()
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
            _process.Dispose();
        }
    }

    private string Stored() => string.Concat(new[] { "", "-wal" }.Where(s => File.Exists(_box.HistoryPath + s)).Select(suffix =>
    {
        using var file = new FileStream(_box.HistoryPath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file, Encoding.UTF8);
        return reader.ReadToEnd();
    }));

    [Fact]
    public async Task ValuesStayInsideAndOutputIsProtocolOnly()
    {
        var iin = AiPeopleDatabases.Iin;
        using var server = new RawServer(_box.Directory, Environment());
        await server.StartAsync($"Клиент {iin}");
        var id = 1;
        async Task Call(string tool, object arguments)
        {
            server.Send(++id, "tools/call", new { name = tool, arguments });
            await server.ReadAnswerAsync(id);
        }

        await Call("db_execute_readonly", Query("SELECT * FROM dbo.Patient"));
        await Call("db_execute_readonly", Query("SELECT Code, Iin FROM dbo.Patient WHERE Iin = @iin", new { name = "iin", type = "VarChar", value = iin }));
        await Call("db_execute_readonly", Query($"SELECT Code FROM dbo.Patient WHERE City = N'{iin}' -- Выдуманов"));
        await Call("db_execute_readonly", Query("SELECT CAST(Extra AS int) AS n FROM dbo.Patient"));
        // Неверные аргументы: текст исключения в журнал и в ответ не попадает.
        await Call("db_execute_readonly", new { connection = "Учебная", database = _db.Main, sql = new[] { iin } });
        await Call("db_execute_readonly", new { connection = "Учебная", database = _db.Main, sql = "SELECT 1", maxRows = iin + "Выдуманов" });
        await Call("db_execute_readonly", Query("SELECT @a", new { name = "a", type = "Выдуманов", value = iin }));
        await Call("list_databases", new { connection = $"Выдуманов {iin}" });
        await Call("get_definition", new { connection = "Учебная", database = _db.Main, schema = "dbo", name = iin });
        await Call("search_objects", new { connection = "Учебная", database = _db.Main, namePart = iin });
        server.Send("{ это не JSON Выдуманов " + iin);
        await Call("list_connections", new { });
        var stored = Stored();
        var (code, errors) = await server.CloseAsync();
        stored += Stored();

        Assert.Equal(0, code);
        Assert.Contains("Сервер остановлен.", errors);
        Assert.Contains("db_execute_readonly", stored);
        Assert.All(server.Lines, line => Assert.Equal("2.0", JsonDocument.Parse(line).RootElement.GetProperty("jsonrpc").GetString()));
        // В JSON кириллица может быть записана кодами: сравниваем и разобранный текст.
        var output = string.Join('\n', server.Lines) + string.Join('\n', server.Lines.Select(l => System.Text.RegularExpressions.Regex.Unescape(l.Replace("\\\\", "\\"))));
        Assert.Contains("PERSON_", output);
        foreach (var value in new[]
                 {
                     iin, AiPeopleDatabases.ZeroIin[1..], "Выдуманов", "Примерович", AiPeopleDatabases.Phone, "Test.Person", "1990-01-01",
                     AiPeopleDatabases.Secret, "заметка", "MSSQLLocalDB"
                 })
        {
            Assert.DoesNotContain(value, output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, errors, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, stored, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosedInputStopsServer(bool waitingForUser)
    {
        if (!waitingForUser)
            DoNotAsk();
        using var server = new RawServer(_box.Directory, Environment());
        await server.StartAsync("клиент");
        server.Send(2, "tools/call", new { name = "db_execute_readonly", arguments = Query(waitingForUser ? $"/*hang*/ {Ordinary}" : Endless()) });
        var window = waitingForUser ? await WindowAsync() : 0;
        Assert.True(waitingForUser || await UntilAsync(IsServerBusy));

        var watch = Stopwatch.StartNew();
        var (code, errors) = await server.CloseAsync();

        Assert.Equal(0, code);
        Assert.Contains("Сервер остановлен.", errors);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 10);
        Assert.False(waitingForUser && IsRunning(window));
        Assert.True(await UntilAsync(() => !IsServerBusy(), 5));
        Assert.Equal(AiCallStatus.Cancelled, Calls()[^1].Status);
    }

    [Fact]
    public async Task StoppedServiceForgetsKey()
    {
        var usage = new AiRateLimitStore(_box.History);
        var service = new AiQueryService(_box.Access, _box.History, usage, new Yes(), Path.Combine(_box.Directory, "ai-pseudonym.key"));
        var call = new AiQueryCall("Учебная", _db.Main, "SELECT Iin FROM dbo.Patient", []);
        Assert.Equal(AiCallStatus.Ok, (await service.ExecuteAsync(new AiCallContext(AiCallSource.Mcp, Guid.NewGuid()), call, default)).Status);
        var key = (PseudonymKey)typeof(AiQueryService).GetField("_key", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(service)!;
        var secret = (byte[])typeof(PseudonymKey).GetField("_secret", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(key)!;
        Assert.Contains(secret, b => b != 0);

        service.Dispose();

        Assert.All(secret, b => Assert.Equal(0, b));
    }
}

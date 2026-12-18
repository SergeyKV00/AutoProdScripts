using System.Data;
using AutoProdScripts.Core.Chains;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Library;
using AutoProdScripts.Core.Sql;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Tests;

/// <summary>Шаг цепочки «Формирование SQL». Все данные выдуманные.</summary>
public class ChainTemplateTests
{
    private static ChainStep Query(string sql, bool stopWhenEmpty = true) =>
        new() { Inline = new LibraryScript { Sql = sql }, StopWhenEmpty = stopWhenEmpty };

    private static ChainStep Template(string sql, params ChainBinding[] bindings) => new()
    {
        Kind = ChainStepKind.SqlTemplate,
        Inline = new LibraryScript { Name = "Скрипт", Sql = sql },
        Bindings = bindings.ToList()
    };

    private static ChainBinding From(string name, ChainStep? step, string source) =>
        new() { Parameter = name, FromStep = step?.Id, Source = source };

    private static LibraryChain Chain(params ChainStep[] steps) => new() { Name = "c", Steps = steps.ToList() };

    private static ChainPlan Plan(params ChainStep[] steps) => ChainPlan.Build(Chain(steps), _ => null);

    private static IReadOnlyList<TemplateField> Fields(ChainPlan plan, int step)
    {
        Assert.True(plan.IsValid, string.Join("; ", plan.Problems));
        return plan.Steps[step].Template!.Fields;
    }

    private static Task<IReadOnlyList<ChainStepResult>> Run(
        LibraryChain chain,
        Dictionary<string, string?>? values = null,
        int maxRows = 100,
        Func<ChoiceRequest, Task<int?>>? choose = null,
        Action<ChainStep>? connected = null) =>
        ChainRunner.RunAsync(new ChainRunRequest
        {
            Chain = chain,
            FindScript = _ => null,
            Connect = (step, _) =>
            {
                connected?.Invoke(step);
                return new StepConnection("local", LocalDbFactAttribute.ConnectionString, 30);
            },
            Values = values ?? new(),
            MaxRows = maxRows,
            Choose = choose
        }, null, default);

    private static string Lines(string text) => text.ReplaceLineEndings("\n").TrimEnd();

    // ---------- шаблон ----------

    [Fact]
    public void FindsPlaceholdersOnlyInCode()
    {
        var template = SqlTemplate.Parse("-- {{Comment}}\nUPDATE t SET a = {{ New Phone }} /* {{x}} */\nWHERE b = {{@id}} OR c={{NEW PHONE}}");

        Assert.Empty(template.Errors);
        Assert.Equal(["New Phone", "@id"], template.Names);
        Assert.Empty(template.Check(repeated: true));
        Assert.Equal("-- {{Comment}}\nUPDATE t SET a = 1 /* {{x}} */\nWHERE b = 2 OR c=1", template.Fill(n => n == "@id" ? "2" : "1"));
    }

    [Theory]
    [InlineData("SELECT '{{Name}}'", "внутри строки")]
    [InlineData("SELECT * FROM [{{Name}}]", "внутри имени")]
    [InlineData("SELECT {{Name", "не закрыт")]
    [InlineData("SELECT {{Name\n}}", "не закрыт")]
    [InlineData("SELECT {{}}", "пустой")]
    [InlineData("SELECT {{User's}}, {{b}}", "недопустимое имя")]
    [InlineData("SELECT {{a}}{{b}}", "отделить пробелом")]
    [InlineData("SELECT N{{a}}", "отделить пробелом")]
    [InlineData("SELECT 1.{{a}}", "отделить пробелом")]
    [InlineData("/* /* */ {{a}} */ SELECT {{a}}", "вложенные комментарии")]
    [InlineData("SELECT 1", "нет ни одного")]
    [InlineData("SELECT * FROM {{Table}}", "")]
    [InlineData("SELEC {{a}}", "")]
    [InlineData("UPDATE t SET a = {{a}} WHERE id = {id}", "")]
    public void RejectsBadTemplates(string sql, string message)
    {
        var errors = SqlTemplate.Parse(sql).Check(repeated: false);

        Assert.NotEmpty(errors);
        Assert.Contains(message, errors[0].Message);
    }

    [Theory]
    [InlineData("WAITFOR DELAY {{a}}")]
    [InlineData("SELECT TOP ({{a}}) 1 AS x FROM t ORDER BY 1 OFFSET {{b}} ROWS")]
    [InlineData("EXEC dbo.P @a = {{a}}, @b = {{b}}")]
    public void AcceptsValuePositions(string sql) => Assert.Empty(SqlTemplate.Parse(sql).Check(repeated: false));

    [Fact]
    public void RepeatedCommandsMustBeSeparable()
    {
        const string cte = "WITH x AS (SELECT {{a}} AS a) SELECT * FROM x";
        Assert.Empty(SqlTemplate.Parse(cte).Check(repeated: false));
        Assert.Contains("«;»", SqlTemplate.Parse(cte).Check(repeated: true)[0].Message);
        Assert.Empty(SqlTemplate.Parse(cte + ";").Check(repeated: true));
    }

    [Fact]
    public void NegativeNumberDoesNotBecomeComment() =>
        Assert.Equal("SELECT a - -5", SqlTemplate.Parse("SELECT a -{{n}}").Fill(_ => "-5"));

    // ---------- литералы ----------

    [Fact]
    public void FormatsLiterals()
    {
        var date = new DateTime(2026, 1, 31, 10, 20, 30);

        Assert.Equal("NULL", SqlLiteral.Format(null, SqlDbType.Int));
        Assert.Equal("NULL", SqlLiteral.Format(DBNull.Value, SqlDbType.NVarChar));
        Assert.Equal("N'O''Нил'';--'", SqlLiteral.Format("O'Нил';--", SqlDbType.NVarChar));
        Assert.Equal("'+7 700'", SqlLiteral.Format("+7 700", SqlDbType.VarChar));
        Assert.Equal("N'Иванов'", SqlLiteral.Format("Иванов", SqlDbType.VarChar));
        Assert.Equal("''", SqlLiteral.Format("", SqlDbType.VarChar));
        Assert.Equal("-12.50", SqlLiteral.Format(-12.50m, SqlDbType.Decimal));
        Assert.Equal("1", SqlLiteral.Format(true, SqlDbType.Bit));
        Assert.Equal("1.5E0", SqlLiteral.Format(1.5, SqlDbType.Float));
        Assert.Equal("'20260131'", SqlLiteral.Format(date, SqlDbType.Date));
        Assert.Equal("'2026-01-31T10:20:30'", SqlLiteral.Format(date, SqlDbType.DateTime));
        Assert.Equal("0x0A0B", SqlLiteral.Format(new byte[] { 10, 11 }, SqlDbType.VarBinary));
        Assert.Equal("0x", SqlLiteral.Format(Array.Empty<byte>(), SqlDbType.VarBinary));
    }

    [Theory]
    [InlineData("<не удалось прочитать decimal>", SqlDbType.Decimal)]
    [InlineData("a\0b", SqlDbType.NVarChar)]
    [InlineData("secret", SqlDbType.Variant)]
    public void RefusesValuesItCannotWrite(string value, SqlDbType type)
    {
        var error = Assert.Throws<FormatException>(() => SqlLiteral.Format(value, type));
        Assert.DoesNotContain(value, error.Message);
    }

    [LocalDbFact]
    public async Task LiteralsGiveTheSameValuesOnServer()
    {
        const string source = """
            SELECT CAST(-5 AS int) AS c1, CAST(-9223372036854775808 AS bigint) AS c2, CAST(255 AS tinyint) AS c3, CAST(1 AS bit) AS c4,
                   CAST(-12.5000 AS decimal(28,4)) AS c5, CAST(12.3456 AS money) AS c6, CAST(0.1 AS float) AS c7, CAST(0.1 AS real) AS c8,
                   CAST(1e300 AS float) AS c9, CAST('20260203' AS date) AS c10, CAST('2026-02-03T10:20:30.997' AS datetime) AS c11,
                   CAST('2026-02-03T10:20:00' AS smalldatetime) AS c12, CAST('2026-02-03T10:20:30.1234567' AS datetime2(7)) AS c13,
                   CAST('2026-02-03T10:20:30.1234567+05:00' AS datetimeoffset) AS c14, CAST('10:20:30.1234567' AS time) AS c15,
                   NEWID() AS c16, CAST(0x00FF AS varbinary(8)) AS c17, CAST('O''k' AS char(5)) AS c18, CAST(N'Әлем 😀 '']' AS nvarchar(20)) AS c19,
                   CAST(N'a\' + NCHAR(13) + NCHAR(10) + N'b\' + NCHAR(10) + N'GO' + NCHAR(10) + N'c' AS nvarchar(40)) AS c20,
                   REPLICATE(CAST(N'я' AS nvarchar(max)), 9000) + N'\' + NCHAR(10) AS c21, CAST(NULL AS int) AS c22
            """;
        var names = Enumerable.Range(1, 22).Select(i => "c" + i).ToList();
        // SET действует на сессию шага: литералы не должны от неё зависеть.
        var query = Query(source);
        var template = Template("SET DATEFORMAT dmy;\nSELECT " + string.Join(", ", names.Select(n => $"{{{{{n}}}}} AS {n}")));
        var results = await Run(Chain(query, template));
        Assert.True(results[1].Script is not null, results[1].Message);

        var types = results[0].Result!.ResultSets[0].Types!;
        var check = "SET DATEFORMAT dmy;\nSELECT " + string.Join(", ", names.Select((n, i) =>
            $"CAST({{{{{n}}}}} AS {types[i]!.Declaration.Replace(" COLLATE DATABASE_DEFAULT", "")}) AS {n}"));
        var script = (await Run(Chain(query, Template(check))))[1].Script!;
        // Сравниваем вторым запуском: NEWID у каждого запуска свой, поэтому его пропускаем.
        var back = await QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = LocalDbFactAttribute.ConnectionString, Sql = script.Replace("SET DATEFORMAT dmy;", "")
        }, default);

        Assert.True(back.Success, back.Error);
        var expected = results[0].Result!.ResultSets[0].Rows[0];
        var actual = back.ResultSets[0].Rows[0];
        for (var i = 0; i < names.Count; i++)
        {
            if (i != 15)
                Assert.Equal(expected[i], actual[i]);
        }
    }

    // ---------- проверка до запуска ----------

    [Fact]
    public void FindsSourcesAutomatically()
    {
        var plan = Plan(
            Query("SELECT u.UserID, Phone AS OldPhone FROM dbo.Users u WHERE UserID = @UserID AND x = @mo"),
            Template("UPDATE Users SET Phone = {{@NewPhone}}, Mo = {{Mo}}, Old = {{oldphone}} WHERE UserID = {{UserID}} AND x <> {{@UserID}}"));

        var fields = Fields(plan, 1);
        Assert.Equal(["@NewPhone", "Mo", "oldphone", "UserID", "@UserID"], fields.Select(f => f.Name));
        // «{{Имя}}» — сначала колонка, затем параметр; «{{@Имя}}» — всегда параметр.
        Assert.Equal([null, null, 0, 0, null], fields.Select(f => f.FromStep));
        Assert.Equal("@mo", fields[1].Source);
        Assert.Equal(["@UserID", "@mo", "@NewPhone"], plan.CommonParameters.Select(p => p.Name));
    }

    [Fact]
    public void BindingOverridesAutomaticSource()
    {
        var query = Query("SELECT 1 AS UserID, 2 AS Other");
        var plan = Plan(query, Template("SELECT {{UserID}}, {{Phone}}", From("userid", query, "Other"), From("Phone", null, "NewPhone")));

        Assert.Equal([(0, "Other"), (null, "@NewPhone")], Fields(plan, 1).Select(f => (f.FromStep, f.Source)));
        Assert.Equal(["@NewPhone"], plan.CommonParameters.Select(p => p.Name));
    }

    [Fact]
    public void UnknownColumnsAreLeftForRun()
    {
        var plan = Plan(Query("SELECT * FROM dbo.Users WHERE Id = @Id"), Template("SELECT {{Phone}}, {{Id}}"));

        var fields = Fields(plan, 1);
        Assert.Equal((0, "Phone"), (fields[0].FromStep, fields[0].Source));
        Assert.Equal((null, "@Id"), (fields[1].FromStep, fields[1].Source));
        Assert.Equal([0], fields[1].Unchecked);
    }

    [Fact]
    public void ReportsUnknownSourcesBeforeRun()
    {
        var query = Query("SELECT 1 AS Id, 2 AS Same, 3 AS Same");
        var second = Query("SELECT 1 AS Id");
        var late = Query("SELECT 1 AS Late");
        var ready = Template("SELECT {{Same2}}", From("Same2", query, "Id"));

        void Problem(string expected, ChainPlan plan)
        {
            Assert.False(plan.IsValid);
            Assert.Contains(plan.Problems, p => p.Contains(expected));
        }

        Problem("{{Phone}} — нет ни такой колонки", Plan(query, Template("SELECT {{Phone}}")));
        Problem("в шагах 1, 2", Plan(query, second, Template("SELECT {{Id}}")));
        Problem("несколько таких колонок", Plan(query, Template("SELECT {{Same}}")));
        Problem("нет колонки «Phone»", Plan(query, Template("SELECT {{a}}", From("a", query, "Phone"))));
        Problem("не указана колонка", Plan(query, Template("SELECT {{a}}", From("a", query, " "))));
        Problem("не выполняется раньше", Plan(Template("SELECT {{a}}", From("a", late, "Late")), late));
        Problem("не выполняется раньше", Plan(Template("SELECT {{a}}", From("a", query, "Id"))));
        Problem("только формирует SQL", Plan(query, ready, Template("SELECT {{a}}", From("a", ready, "Id"))));
        Problem("переключатель", Plan(Template("SELECT {{a}}", From("a", null, "#Only#"))));
        Problem("недопустимое имя параметра", Plan(Template("SELECT {{@a b}}")));
        Problem("внутри строки", Plan(Template("SELECT '{{@a}}'")));
        Problem("колонки шагов 1, 2 заранее неизвестны", Plan(Query("SELECT * FROM a"), Query("SELECT * FROM b"), Template("SELECT {{x}}")));
    }

    [Fact]
    public void QueryStepCannotReadFromTemplate()
    {
        var template = Template("SELECT {{@a}}");
        var query = Query("SELECT @x");
        query.Bindings = [From("@x", template, "a")];

        Assert.Contains("данных не возвращает", Assert.Single(Plan(template, query).Problems));
    }

    [Fact]
    public void TemplateParameterCannotBeSwitchedOff()
    {
        var query = Query("SELECT 1 AS a\nWHERE 1 = 1\n  AND @iin = 'x' --?");
        Assert.Equal(["@iin"], Plan(query).OptionalParameters);
        Assert.Empty(Plan(query, Template("SELECT {{@iin}}")).OptionalParameters);
    }

    [Theory]
    [InlineData("DECLARE @x int = 1; SET NOCOUNT ON; SELECT @x = 2; SELECT a, t.b, 1 AS c, [d e] = 2 FROM t", "a,b,c,d e", true)]
    [InlineData("SELECT a INTO #t FROM x; SELECT b FROM #t; SELECT c FROM #t", "b", true)]
    [InlineData("(SELECT a FROM t) UNION ALL SELECT b FROM t", "a", true)]
    [InlineData("WITH q AS (SELECT 1 AS z) SELECT z AS y FROM q", "y", true)]
    [InlineData("SELECT a, t.* FROM t", "a", false)]
    [InlineData("IF 1 = 1 SELECT a FROM t ELSE SELECT b FROM t", "", false)]
    [InlineData("SELECT a FROM t FOR JSON PATH", "", false)]
    [InlineData("INSERT #t OUTPUT inserted.a VALUES (1); SELECT b FROM t", "", false)]
    public void ReadsColumnsFromText(string sql, string names, bool complete)
    {
        var columns = StepColumns.Of(sql);
        Assert.Equal(names, string.Join(',', columns.Names));
        Assert.Equal(complete, columns.IsComplete);
    }

    // ---------- формирование ----------

    [Fact]
    public async Task ParametersAreFilledWithoutServer()
    {
        var chain = Chain(Template("UPDATE Users\nSET Phone = {{@NewPhone}}, Note = {{@Note}}\nWHERE UserID = {{@UserID}};"));
        chain.Parameters = [new ScriptParameter { Name = "@UserID", Kind = SqlParameterKind.Int }];
        var values = new Dictionary<string, string?> { ["@NewPhone"] = "8'; DROP TABLE x --", ["@Note"] = null, ["@userid"] = "42" };

        var result = Assert.Single(await Run(chain, values, connected: _ => Assert.Fail("подключение не нужно")));

        Assert.Equal(ChainStepStatus.Succeeded, result.Status);
        Assert.Null(result.Result);
        Assert.Equal("UPDATE Users\nSET Phone = N'8''; DROP TABLE x --', Note = NULL\nWHERE UserID = 42;", Lines(result.Script!));
        Assert.Contains("{{@Note}}", result.Message);
        Assert.DoesNotContain("DROP", result.Message);
    }

    [Fact]
    public async Task BadParameterValueStopsBeforeConnecting()
    {
        var chain = Chain(Query("SELECT 1 AS a"), Template("SELECT {{a}}, {{@n}}"));
        chain.Parameters = [new ScriptParameter { Name = "@n", Kind = SqlParameterKind.Int }];

        await Assert.ThrowsAsync<FormatException>(() => Run(chain, new() { ["@n"] = "секрет" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(chain));
    }

    [LocalDbFact]
    public async Task OneBlockPerRow()
    {
        var chain = Chain(
            Query("SELECT * FROM (VALUES (1, N'Ә''', CAST(1.50 AS decimal(9,2))), (2, NULL, 2), (2, NULL, 2)) t(Id, Name, Sum) ORDER BY Id"),
            Template("\nUPDATE t SET Name = {{Name}}, Sum = {{Sum}}, Author = {{@by}} WHERE Id = {{Id}};\n\n"));

        var result = (await Run(chain, new() { ["@by"] = "я" }))[1];

        Assert.Equal("""
            UPDATE t SET Name = N'Ә''', Sum = 1.50, Author = N'я' WHERE Id = 1;

            UPDATE t SET Name = NULL, Sum = 2.00, Author = N'я' WHERE Id = 2;

            UPDATE t SET Name = NULL, Sum = 2.00, Author = N'я' WHERE Id = 2;
            """.ReplaceLineEndings("\n"), Lines(result.Script!));
        Assert.Contains("наборов команд: 3", result.Message);
        Assert.Contains("{{Name}}", result.Message);
    }

    [LocalDbFact]
    public async Task BlocksWithDeclareAreSeparatedAndPassEditorCheck()
    {
        var chain = Chain(Query("SELECT v AS Id FROM (VALUES (1), (2)) t(v) ORDER BY v"),
            Template("DECLARE @id int = {{Id}};\nUPDATE dbo.T SET a = 1 WHERE Id = @id;"));

        var script = (await Run(chain))[1].Script!;

        Assert.Equal("DECLARE @id int = 1;\nUPDATE dbo.T SET a = 1 WHERE Id = @id;\nGO\nDECLARE @id int = 2;\nUPDATE dbo.T SET a = 1 WHERE Id = @id;",
            Lines(script));
        // В обычном редакторе скрипт подчиняется прежним правилам: без режима редактирования он не пройдёт.
        Assert.False(ReadOnlyValidator.Analyze(script).IsAllowed);
        var editing = ReadOnlyValidator.Analyze(script, SqlAccess.DataChanges);
        Assert.True(editing.IsAllowed, string.Join("; ", editing.Violations));
        Assert.Equal(2, editing.Changes.Count);
    }

    [LocalDbFact]
    public async Task NothingIsFormedFromMissingOrTruncatedData()
    {
        var template = Template("SELECT {{Id}}");

        var empty = await Run(Chain(Query("SELECT 1 AS Id WHERE 1 = 0"), template));
        var allowed = await Run(Chain(Query("SELECT 1 AS Id WHERE 1 = 0", stopWhenEmpty: false), template));
        var truncated = await Run(Chain(Query("SELECT object_id AS Id FROM sys.all_objects"), template), maxRows: 3);
        var missing = await Run(Chain(Query("SELECT * FROM (VALUES (1)) t(Other)"), template));
        var failed = await Run(Chain(Query("SELECT 1/0 AS Id"), template));

        Assert.Equal(ChainStepStatus.Skipped, empty[1].Status);
        Assert.Equal(ChainStepStatus.Failed, allowed[1].Status);
        Assert.Contains("не вернул строк", allowed[1].Message);
        Assert.Contains("обрезан", truncated[1].Message);
        Assert.Contains("нет единственной колонки", missing[1].Message);
        Assert.Equal(ChainStepStatus.Skipped, failed[1].Status);
        Assert.All(new[] { empty, allowed, truncated, missing, failed }, r => Assert.Null(r[1].Script));
    }

    [LocalDbFact]
    public async Task HiddenColumnWithParameterNameIsNotGuessed()
    {
        var result = (await Run(Chain(Query("SELECT * FROM (VALUES (1)) t(Id) WHERE Id = @id"), Template("SELECT {{Id}}")),
            new() { ["@id"] = "1" }))[1];

        Assert.Equal(ChainStepStatus.Failed, result.Status);
        Assert.Contains("выберите источник", result.Message);
    }

    [LocalDbFact]
    public async Task RowsOfSeveralStepsAreNotMixed()
    {
        var one = Query("SELECT 7 AS One");
        var many = Query("SELECT v AS Id FROM (VALUES (1), (2)) t(v) ORDER BY v");
        var same = Query("SELECT 5 AS Five FROM (VALUES (1), (2)) t(v)");
        var other = Query("SELECT v AS Code FROM (VALUES (3), (4)) t(v)");

        var single = await Run(Chain(one, many, same, Template("SELECT {{One}}, {{Id}}, {{Five}};")));
        var mixed = await Run(Chain(many, other, Template("SELECT {{Id}}, {{Code}};")));

        Assert.Equal("SELECT 7, 1, 5;\n\nSELECT 7, 2, 5;", Lines(single[3].Script!));
        Assert.Contains("Несколько строк сразу в шагах 1 и 2", mixed[2].Message);
        Assert.Null(mixed[2].Script);
    }

    [LocalDbFact]
    public async Task UsesOnlyRowsChosenForOtherSteps()
    {
        var first = Query("SELECT * FROM (VALUES (1, 10), (2, 20), (2, 21)) t(Client, OrderId) ORDER BY OrderId");
        var second = Query("SELECT @client AS Found");
        second.Bindings = [From("@client", first, "Client")];
        var chain = Chain(first, second, Template("SELECT {{OrderId}}, {{Found}};", From("OrderId", first, "OrderId")));

        var results = await Run(chain, choose: _ => Task.FromResult<int?>(1));

        Assert.Equal("SELECT 20, 2;\n\nSELECT 21, 2;", Lines(results[2].Script!));
    }

    [LocalDbFact]
    public async Task FormedSqlIsNeverExecuted()
    {
        var table = "aps_template_" + Guid.NewGuid().ToString("N");
        await using var connection = new SqlConnection(LocalDbFactAttribute.ConnectionString);
        await connection.OpenAsync();
        async Task<object?> Execute(string sql)
        {
            await using var command = new SqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }

        await Execute($"CREATE TABLE dbo.{table} (Id int, Phone varchar(20)); INSERT dbo.{table} VALUES (1, 'old');");
        try
        {
            var connected = new List<ChainStep>();
            var chain = Chain(Query($"SELECT Id, Phone FROM dbo.{table}"),
                Template($"UPDATE dbo.{table} SET Phone = {{{{@phone}}}} WHERE Id = {{{{Id}}}};\nDROP TABLE dbo.{table};"),
                Query($"SELECT Phone FROM dbo.{table}"));

            var results = await Run(chain, new() { ["@phone"] = "new" }, connected: connected.Add);

            Assert.Contains("SET Phone = N'new' WHERE Id = 1;", results[1].Script);
            Assert.Null(results[1].Result);
            Assert.Equal("", results[1].ConnectionName);
            // Подключения просят только шаги с запросами, и таблица после цепочки прежняя.
            Assert.Equal([chain.Steps[0], chain.Steps[2]], connected, (a, b) => a.Id == b.Id);
            Assert.Equal("old", results[2].Result!.ResultSets[0].Rows[0][0]);
            Assert.Equal("old", await Execute($"SELECT Phone FROM dbo.{table}"));
        }
        finally
        {
            await Execute($"DROP TABLE dbo.{table}");
        }
    }
}

public sealed class ChainTemplateStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aps-template-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private ScriptLibrary Library(string name) => new(Path.Combine(_root, name));

    private static LibraryChain Sample()
    {
        var query = new ChainStep { Inline = new LibraryScript { Sql = "SELECT 1 AS Id" } };
        return new LibraryChain
        {
            Name = "Телефоны",
            Parameters = [new ScriptParameter { Name = "@Phone", DefaultValue = "secret-default" }],
            Steps =
            [
                query,
                new ChainStep
                {
                    Kind = ChainStepKind.SqlTemplate,
                    Inline = new LibraryScript { Name = "Обновление", Sql = "UPDATE t SET p = {{@Phone}} WHERE Id = {{Key}};" },
                    Bindings = [new ChainBinding { Parameter = "Key", FromStep = query.Id, Source = "Id" }]
                }
            ]
        };
    }

    private static void Check(LibraryChain chain)
    {
        Assert.Equal([ChainStepKind.Query, ChainStepKind.SqlTemplate], chain.Steps.Select(s => s.Kind));
        Assert.Equal("Обновление", chain.Steps[1].Inline!.Name);
        var plan = ChainPlan.Build(chain, _ => null);
        Assert.True(plan.IsValid, string.Join("; ", plan.Problems));
        Assert.Equal(["@Phone", "Id"], plan.Steps[1].Template!.Fields.Select(f => f.Source));
    }

    [Fact]
    public void IsSavedWithChain()
    {
        var saved = Library("a").SaveChain(Sample());
        var plain = Library("a").SaveChain(new LibraryChain { Name = "Обычная", Steps = [new ChainStep { Inline = new LibraryScript() }] });

        Check(Library("a").FindChain(saved.Id)!);
        Check(Library("a").DuplicateChain(saved.Id));
        // Прежняя версия приложения потеряла бы шаг — такой файл она читать не станет, а обычный прочтёт.
        Assert.Equal((2, 1), (saved.Version, plain.Version));
    }

    [Fact]
    public void SurvivesExchange()
    {
        var mine = Library("a");
        var chain = mine.SaveChain(Sample());

        var export = LibraryExchange.Export(mine, [chain.Id]);
        var json = LibraryExchange.Serialize(export.Package);
        var package = LibraryExchange.Parse(json);
        var theirs = Library("b");
        var candidate = Assert.Single(LibraryExchange.Preview(package, theirs));
        var result = LibraryExchange.Import(package, theirs, new Dictionary<Guid, ImportAction> { [chain.Id] = ImportAction.Add },
            name => new MappedConnection(null, name));

        Assert.Empty(export.Warnings);
        Assert.DoesNotContain("secret", json);
        // Шаблон с UPDATE — не нарушение «только чтения»: он не выполняется.
        Assert.Null(candidate.Problem);
        Assert.Equal(1, result.Added);
        Check(theirs.FindChain(chain.Id)!);
        Assert.Equal(ImportState.Identical, Assert.Single(LibraryExchange.Preview(package, theirs)).State);
    }

    /// <summary>Примеры из samples/chains должны читаться и быть готовы к запуску.</summary>
    [Fact]
    public void SampleChainsAreReady()
    {
        var package = LibraryExchange.Parse(File.ReadAllText(SamplePath()));

        Assert.All(LibraryExchange.Preview(package, Library("a")), c => Assert.Null(c.Problem));
        Assert.All(package.Chains, chain =>
        {
            var plan = ChainPlan.Build(chain, _ => null);
            Assert.True(plan.IsValid, chain.Name + ": " + string.Join("; ", plan.Problems));
            Assert.Contains(plan.Steps, s => s.Template is not null);
        });
    }

    private static string SamplePath([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "samples", "chains", "formirovanie-sql.apsq");

    [Fact]
    public void BrokenTemplateFromFileIsReported()
    {
        var chain = Sample();
        chain.Steps[1].Inline!.Sql = "UPDATE t SET p = '{{@Phone}}'";
        var package = new LibraryPackage { Chains = [chain] };
        Assert.Contains("шаблоне", Assert.Single(LibraryExchange.Preview(package, Library("a"))).Problem);

        var json = LibraryExchange.Serialize(package);
        Assert.Throws<InvalidDataException>(() => LibraryExchange.Parse(json.Replace("\"SqlTemplate\"", "77")));
        chain.Steps[1].Inline = null;
        Assert.Throws<InvalidDataException>(() => LibraryExchange.Parse(LibraryExchange.Serialize(package)));
    }
}

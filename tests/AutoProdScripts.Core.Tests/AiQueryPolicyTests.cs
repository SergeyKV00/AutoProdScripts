using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Execution;
using Microsoft.Data.SqlClient;

namespace AutoProdScripts.Core.Tests;

/// <summary>
/// Три временные базы LocalDB с выдуманными людьми: две разрешены, третья — нет. Без LocalDB тесты падают,
/// а не пропускаются: проверка безопасности не должна исчезать незаметно.
/// </summary>
public sealed class AiPeopleDatabases : IAsyncLifetime
{
    public const string FullName = "Выдуманов Тест Примерович";
    public const string Phone = "8 (700) 000-11-22";
    public const string Email = "Test.Person@Example.KZ";
    public const string Secret = "выдуманный диагноз";

    public static readonly string Iin = MakeIin("900101300123");
    public static readonly string ZeroIin = MakeIin("010203500045");

    // Только буквы: длинный номер в имени базы проверка сообщений приняла бы за ключ.
    private readonly string _suffix = string.Concat(Guid.NewGuid().ToByteArray().Select(b => (char)('a' + b % 26)));

    public string Main => "aps_ai_main_" + _suffix;
    public string Second => "aps_ai_second_" + _suffix;
    public string Foreign => "aps_ai_foreign_" + _suffix;

    /// <summary>Верный контрольный разряд для выдуманных 11 цифр.</summary>
    public static string MakeIin(string text)
    {
        for (var number = int.Parse(text[7..11]); ; number++)
        {
            for (var digit = '0'; digit <= '9'; digit++)
            {
                var iin = text[..7] + number.ToString("0000") + digit;
                if (PersonalDataPatterns.IsIin(iin))
                    return iin;
            }
        }
    }

    public static string ConnectionString(string database) =>
        new SqlConnectionStringBuilder(LocalDbFactAttribute.ConnectionString) { InitialCatalog = database, Pooling = false }.ConnectionString;

    public async Task InitializeAsync()
    {
        foreach (var name in new[] { Main, Second, Foreign })
            await RunAsync("tempdb", $"CREATE DATABASE {name}");
        await RunAsync(Second, "CREATE TABLE dbo.Person (Id int, Iin nvarchar(20), FullName nvarchar(150), Region nvarchar(50))");
        await RunAsync(Second, $"INSERT dbo.Person VALUES (7, N' {Iin[..6]}-{Iin[6..]} ', N'Выдуманов  Тест Примерович ', N'Север')");
        await RunAsync(Foreign, "CREATE TABLE dbo.Region (Id int, Title nvarchar(50))");
        foreach (var sql in new[]
                 {
                     "CREATE TABLE dbo.Patient (Id int PRIMARY KEY, LastName nvarchar(50), FullName nvarchar(150), Iin varchar(12), IinNumber bigint, "
                     + "Phone varchar(30), Email nvarchar(100), BirthDate date, Diagnosis nvarchar(100), Code int, City nvarchar(50), "
                     + "Note nvarchar(max), Extra nvarchar(100), Calc AS (Code + 1), Photo varbinary(100), PersonDate date)",
                     $"INSERT dbo.Patient (Id, LastName, FullName, Iin, IinNumber, Phone, Email, BirthDate, Diagnosis, Code, City, Note, Extra, Photo) VALUES "
                     + $"(1, N'Выдуманов', N'{FullName}', '{Iin}', {long.Parse(ZeroIin)}, '{Phone}', N'{Email}', '19900101', N'{Secret}', 5, N'Город', N'заметка', N'обычное', 0x0102), "
                     + $"(2, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 6, N'Посёлок', NULL, N'ИИН {Iin}', NULL)",
                     "CREATE TABLE dbo.Drug (Id int, Name nvarchar(100), PatientId int, Price decimal(10,2))",
                     "INSERT dbo.Drug VALUES (1, N'Препарат', 1, 10.5)",
                     "CREATE TABLE dbo.Versioned (Id int PRIMARY KEY, Title nvarchar(20), "
                     + "City datetime2 GENERATED ALWAYS AS ROW START HIDDEN NOT NULL, Till datetime2 GENERATED ALWAYS AS ROW END HIDDEN NOT NULL, "
                     + "PERIOD FOR SYSTEM_TIME (City, Till))",
                     "CREATE VIEW dbo.VPatient AS SELECT Id AS Number, Iin AS X, City AS Place FROM dbo.Patient",
                     "CREATE VIEW dbo.VNested AS SELECT Number, X AS Y, Place FROM dbo.VPatient",
                     "CREATE VIEW dbo.VUnion AS SELECT City AS Title FROM dbo.Patient UNION ALL SELECT Iin FROM dbo.Patient",
                     "CREATE VIEW dbo.VCase AS SELECT CASE WHEN Id = 1 THEN Iin ELSE City END AS Title FROM dbo.Patient",
                     "CREATE VIEW dbo.VCalc AS SELECT Calc AS Title FROM dbo.Patient",
                     $"CREATE VIEW dbo.VForeign AS SELECT Title FROM {Foreign}.dbo.Region",
                     "CREATE SYNONYM dbo.SPatient FOR dbo.Patient",
                     $"CREATE SYNONYM dbo.SPerson FOR {Second}.dbo.Person",
                     $"CREATE SYNONYM dbo.SForeign FOR {Foreign}.dbo.Region",
                     // Имя базы и таблицы как у своей: отличает только сервер.
                     $"CREATE SYNONYM dbo.SLinked FOR other.{Main}.dbo.Patient",
                     "CREATE SYNONYM dbo.SSystem FOR sys.objects",
                     "CREATE FUNCTION dbo.One(@a int) RETURNS int AS BEGIN RETURN @a END",
                     "CREATE FUNCTION dbo.Rows1() RETURNS TABLE AS RETURN SELECT Iin FROM dbo.Patient"
                 })
            await RunAsync(Main, sql);
    }

    public async Task DisposeAsync()
    {
        foreach (var name in new[] { Main, Second, Foreign })
        {
            await RunAsync("tempdb", $"""
                IF DB_ID('{name}') IS NOT NULL
                BEGIN
                    ALTER DATABASE {name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE {name};
                END
                """);
        }
    }

    private static async Task RunAsync(string database, string sql)
    {
        await using var connection = new SqlConnection(ConnectionString(database));
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public AiConnectionRule Rule() => new() { ConnectionId = Guid.NewGuid(), ServerFingerprint = "x", Databases = [Main, Second] };

    public AiColumnRule Column(string table, string column) =>
        new() { Database = Main, Schema = "dbo", Table = table, Column = column };

    internal async Task<AiQueryCheck> CheckAsync(
        string sql, AiConnectionRule? rule = null, SqlParameterValue[]? parameters = null, IEnumerable<LearnedColumn>? learned = null)
    {
        rule ??= Rule();
        return await new AiQueryPolicyValidator(new ColumnOriginReader(ConnectionString, rule.Databases),
                new ColumnClassifier(rule, learned ?? []), Main)
            .CheckAsync(sql.Replace("{second}", Second).Replace("{foreign}", Foreign), parameters ?? [], default);
    }
}

[CollectionDefinition(nameof(AiPeople))]
public sealed class AiPeople : ICollectionFixture<AiPeopleDatabases>;

[Collection(nameof(AiPeople))]
public sealed class AiQueryPolicyTests(AiPeopleDatabases db)
{
    private static readonly SqlParameterValue Iin = new("@iin", SqlParameterKind.VarChar, AiPeopleDatabases.Iin);

    private async Task RejectedAsync(string sql, string rule, params SqlParameterValue[] parameters)
    {
        var check = await db.CheckAsync(sql, parameters: parameters);
        Assert.True(check.Rule == rule, $"{sql}: {check.Rule ?? "разрешён"}, ожидалось {rule}");
        Assert.False(string.IsNullOrWhiteSpace(check.Message));
        Assert.Empty(check.Columns);
    }

    private async Task<IReadOnlyList<AiCheckedColumn>> AllowedAsync(string sql, params SqlParameterValue[] parameters)
    {
        var check = await db.CheckAsync(sql, parameters: parameters);
        Assert.True(check.IsAllowed, $"{sql}: {check.Rule} {check.Column}");
        return check.Columns;
    }

    [Theory]
    [InlineData("SELECT Code, City FROM Patient")]
    [InlineData("/* комментарий */ SELECT TOP (5) p.Code FROM dbo.Patient AS p WITH (NOLOCK) ORDER BY p.City DESC; -- конец")]
    [InlineData("SELECT DISTINCT City FROM dbo.Patient WHERE Code BETWEEN 1 AND 9 OR City LIKE N'Г%'")]
    [InlineData("SELECT p.City, d.Name, d.Price * 2 AS x FROM dbo.Patient p LEFT JOIN dbo.Drug d ON d.PatientId = p.Id")]
    [InlineData("SELECT COUNT(*) FROM dbo.Patient")]
    [InlineData("SELECT City, COUNT(*) AS n, MAX(Code) AS m FROM dbo.Patient GROUP BY City HAVING COUNT(*) > 0 ORDER BY n, 1")]
    [InlineData("WITH a AS (SELECT City, Code FROM dbo.Patient), b (c) AS (SELECT City FROM a WHERE Code > 1) SELECT c FROM b")]
    [InlineData("SELECT x.c FROM (SELECT City AS c FROM dbo.Patient UNION SELECT Name FROM dbo.Drug) AS x")]
    [InlineData("SELECT p.Code, t.Price FROM dbo.Patient p CROSS APPLY (SELECT TOP 1 d.Price FROM dbo.Drug d WHERE d.PatientId = p.Id ORDER BY d.Price) t")]
    [InlineData("SELECT CASE WHEN Code > 5 THEN City ELSE N'нет' END, IIF(Code = 1, 1, 0), COALESCE(City, N''), CAST(Code AS nvarchar(10)) FROM dbo.Patient")]
    [InlineData("SELECT DATEADD(day, 1, GETDATE()), YEAR(PersonDate), LEFT(City, 2) FROM dbo.Patient")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY City ORDER BY Code), SUM(Code) OVER (ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM dbo.Patient")]
    [InlineData("SELECT Code FROM dbo.Patient p WHERE EXISTS (SELECT 1 FROM dbo.Drug d WHERE d.PatientId = p.Id) AND Id IN (SELECT PatientId FROM dbo.Drug)")]
    [InlineData("SELECT Number, Place FROM dbo.VNested WHERE Place IS NOT NULL ORDER BY Number OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY")]
    [InlineData("SELECT s.Region, p.City FROM {second}.dbo.Person s, dbo.SPatient p WHERE s.Id > p.Id")]
    [InlineData("SELECT Patient.Code, dbo.Patient.City FROM dbo.Patient")]
    public async Task OrdinaryColumnsAreFree(string sql) =>
        Assert.All(await AllowedAsync(sql), c => Assert.Equal(AiColumnAction.Pass, c.Decision.Action));

    [Theory]
    [InlineData("SELECT", "syntax")]
    [InlineData("SELECT 1 GO SELECT 2 FROM", "syntax")]
    [InlineData("SELECT 1\nGO\nSELECT 2", "single_batch")]
    [InlineData("SELECT 1; SELECT 2", "single_statement")]
    [InlineData("DECLARE @a int; SELECT @a", "single_statement")]
    [InlineData("DECLARE @a int", "select_only")]
    [InlineData("SET NOCOUNT ON", "select_only")]
    [InlineData("USE master", "select_only")]
    [InlineData("PRINT 'a'", "select_only")]
    [InlineData("EXEC sp_who", "read_only")]
    [InlineData("DELETE dbo.Patient", "read_only")]
    [InlineData("SELECT Code INTO #t FROM dbo.Patient", "select_into")]
    [InlineData("SELECT @a = Code FROM dbo.Patient", "assignment")]
    [InlineData("SELECT * FROM srv.db.dbo.T", "linked_server")]
    [InlineData("SELECT * FROM dbo.SLinked", "linked_server")]
    [InlineData("SELECT * FROM OPENQUERY(srv, 'SELECT 1')", "read_only")]
    [InlineData("SELECT * FROM OPENROWSET('a', 'b', 'c')", "read_only")]
    [InlineData("SELECT * FROM OPENDATASOURCE('a', 'b').db.dbo.T", "read_only")]
    [InlineData("SELECT * FROM {foreign}.dbo.Region", "database")]
    [InlineData("SELECT * FROM {foreign}..Region", "database")]
    [InlineData("SELECT * FROM dbo.SForeign", "database")]
    [InlineData("SELECT * FROM master.dbo.spt_values", "database")]
    [InlineData("SELECT name FROM sys.objects", "system_object")]
    [InlineData("SELECT name FROM {second}.sys.objects", "system_object")]
    [InlineData("SELECT * FROM INFORMATION_SCHEMA.TABLES", "system_object")]
    [InlineData("SELECT * FROM dbo.SSystem", "system_object")]
    [InlineData("SELECT * FROM sysobjects", "object")]
    [InlineData("SELECT * FROM dbo.sysobjects", "object")]
    [InlineData("SELECT * FROM dbo.НетТакой", "object")]
    [InlineData("SELECT * FROM #t", "temp_table")]
    [InlineData("SELECT * FROM ##t", "temp_table")]
    [InlineData("WITH r AS (SELECT 1 AS a UNION ALL SELECT a + 1 FROM r WHERE a < 5) SELECT a FROM r", "recursive_cte")]
    [InlineData("SELECT dbo.One(Code) FROM dbo.Patient", "function")]
    [InlineData("SELECT * FROM dbo.Rows1()", "function")]
    [InlineData("SELECT * FROM dbo.Patient CROSS APPLY dbo.Rows1()", "function")]
    [InlineData("SELECT HASHBYTES('MD5', City) FROM dbo.Patient", "function")]
    [InlineData("SELECT value FROM STRING_SPLIT('a,b', ',')", "function")]
    [InlineData("SELECT * FROM (SELECT Code, City FROM dbo.Patient) p PIVOT (MAX(City) FOR Code IN ([1])) x", "pivot")]
    [InlineData("SELECT City FROM dbo.Patient FOR XML PATH('')", "for_clause")]
    [InlineData("SELECT (SELECT City FROM dbo.Patient FOR JSON PATH)", "for_clause")]
    [InlineData("SELECT v.a FROM (VALUES (1)) v(a)", "values")]
    [InlineData("SELECT City FROM dbo.Patient EXCEPT SELECT Name FROM dbo.Drug", "except_intersect")]
    [InlineData("SELECT City FROM dbo.Patient INTERSECT SELECT Name FROM dbo.Drug", "except_intersect")]
    [InlineData("SELECT Code FROM dbo.Patient WITH (READPAST)", "table_hint")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Code = @x", "parameter_missing")]
    [InlineData("SELECT @@VERSION", "not_allowed:GlobalVariableExpression")]
    [InlineData("SELECT CURRENT_USER", "not_allowed:ParameterlessCall")]
    [InlineData("SELECT Code FROM dbo.Patient OPTION (RECOMPILE)", "not_allowed:OptimizerHint")]
    [InlineData("SELECT Code FROM dbo.Patient TABLESAMPLE (10 PERCENT)", "not_allowed:TableSampleClause")]
    [InlineData("SELECT Code FROM dbo.Patient GROUP BY ROLLUP (Code)", "not_allowed:RollupGroupingSpecification")]
    [InlineData("SELECT NEXT VALUE FOR dbo.S", "read_only")]
    public async Task ForbiddenConstructionsAreRejected(string sql, string rule) => await RejectedAsync(sql, rule);

    // {0} — защищённая колонка, {1} — откуда она берётся.
    private static readonly (string Sql, string Rule)[] ProtectedUses =
        [
            ("SELECT s.K FROM {1} WHERE {0} LIKE '9%'", "where"),
            ("SELECT s.K FROM {1} WHERE {0} BETWEEN '1' AND '2'", "where"),
            ("SELECT s.K FROM {1} WHERE {0} > '1'", "where"),
            ("SELECT s.K FROM {1} WHERE {0} <> '1'", "where"),
            ("SELECT s.K FROM {1} WHERE {0} IN ('1', '2')", "where"),
            ("SELECT s.K FROM {1} WHERE {0} IS NULL", "where"),
            ("SELECT s.K FROM {1} WHERE NOT ({0} = '1')", "where"),
            ("SELECT s.K FROM {1} WHERE LEN({0}) = 12", "where"),
            ("SELECT s.K FROM {1} ORDER BY {0}", "order_by"),
            ("SELECT {0} FROM {1} ORDER BY 1", "order_by"),
            ("SELECT {0} AS K2 FROM {1} ORDER BY K2", "order_by"),
            ("SELECT {0} FROM {1} GROUP BY {0}", "group_by"),
            ("SELECT s.K FROM {1} GROUP BY s.K HAVING MIN({0}) > '1'", "having"),
            ("SELECT MIN({0}) FROM {1}", "expression"),
            ("SELECT MAX({0}) FROM {1}", "expression"),
            ("SELECT COUNT({0}) FROM {1}", "expression"),
            ("SELECT COUNT(DISTINCT {0}) FROM {1}", "expression"),
            ("SELECT ROW_NUMBER() OVER (ORDER BY {0}) FROM {1}", "expression"),
            ("SELECT COUNT(*) OVER (PARTITION BY {0}) FROM {1}", "expression"),
            ("SELECT UPPER({0}) FROM {1}", "expression"),
            ("SELECT LEFT({0}, 1) FROM {1}", "expression"),
            ("SELECT CAST({0} AS nvarchar(50)) FROM {1}", "expression"),
            ("SELECT CONVERT(nvarchar(50), {0}) FROM {1}", "expression"),
            ("SELECT {0} + '' FROM {1}", "expression"),
            ("SELECT {0} COLLATE Latin1_General_BIN FROM {1}", "expression"),
            ("SELECT CASE WHEN {0} = '1' THEN 1 ELSE 0 END FROM {1}", "expression"),
            ("SELECT CASE {0} WHEN '1' THEN 1 END FROM {1}", "expression"),
            ("SELECT CASE WHEN s.K = 1 THEN {0} END FROM {1}", "expression"),
            ("SELECT COALESCE({0}, '') FROM {1}", "expression"),
            ("SELECT ISNULL({0}, '') FROM {1}", "expression"),
            ("SELECT NULLIF({0}, '') FROM {1}", "expression"),
            ("SELECT CONCAT({0}, '') FROM {1}", "expression"),
            ("SELECT DISTINCT {0} FROM {1}", "distinct"),
            ("SELECT {0} FROM {1} UNION SELECT Name FROM dbo.Drug", "union"),
            ("SELECT Name FROM dbo.Drug UNION SELECT {0} FROM {1}", "union"),
            ("SELECT d.Id FROM dbo.Drug d JOIN {1} ON d.Name = {0}", "join"),
            ("SELECT Name FROM dbo.Drug WHERE Name IN (SELECT {0} FROM {1})", "subquery"),
            ("SELECT Name FROM dbo.Drug d WHERE EXISTS (SELECT {0} FROM {1})", "subquery"),
            ("SELECT (SELECT TOP 1 {0} FROM {1})", "subquery"),
            ("SELECT d.Name FROM dbo.Drug d CROSS APPLY (SELECT s.K FROM {1} WHERE {0} > d.Name) x", "where"),
            ("SELECT x.K FROM (SELECT s.K FROM {1} WHERE {0} LIKE '9%') x", "where"),
            ("WITH c AS (SELECT s.K FROM {1} WHERE {0} LIKE '9%') SELECT K FROM c", "where")
        ];

    [Theory]
    [InlineData("(SELECT Id AS K, Iin AS P FROM dbo.Patient) s")]
    [InlineData("(SELECT Id AS K, Diagnosis AS P FROM dbo.Patient) s")]
    [InlineData("(SELECT Number AS K, Y AS P FROM dbo.VNested) s")]
    [InlineData("(SELECT 1 AS K, Title AS P FROM dbo.VUnion) s")]
    [InlineData("(SELECT 1 AS K, Title AS P FROM dbo.VCase) s")]
    [InlineData("(SELECT Id AS K, City AS P FROM dbo.Patient UNION ALL SELECT Id, Iin FROM dbo.SPatient) s")]
    public async Task ProtectedColumnIsOnlyShownAsIs(string source) =>
        await Parallel.ForEachAsync(ProtectedUses, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (use, _) =>
            await RejectedAsync(string.Format(use.Sql, "s.P", source), "protected:" + use.Rule));

    [Theory]
    [InlineData("SELECT Iin AS City FROM dbo.Patient", AiColumnAction.Pseudonym)]
    [InlineData("SELECT ((p.Iin)) FROM dbo.Patient p", AiColumnAction.Pseudonym)]
    [InlineData("SELECT Y FROM dbo.VNested", AiColumnAction.Pseudonym)]
    [InlineData("WITH a AS (SELECT Iin AS b FROM dbo.Patient), c (d) AS (SELECT b FROM a) SELECT x.d FROM (SELECT d FROM c) x", AiColumnAction.Pseudonym)]
    [InlineData("SELECT Iin FROM dbo.Patient UNION ALL SELECT Iin FROM {second}.dbo.Person", AiColumnAction.Pseudonym)]
    [InlineData("SELECT FullName FROM dbo.SPerson", AiColumnAction.Pseudonym)]
    [InlineData("SELECT Iin FROM dbo.Patient UNION ALL SELECT Phone FROM dbo.Patient", AiColumnAction.Mask)]
    [InlineData("SELECT City FROM dbo.Patient UNION ALL SELECT Iin FROM dbo.Patient", AiColumnAction.Mask)]
    [InlineData("SELECT City FROM dbo.Patient UNION ALL SELECT Diagnosis FROM dbo.Patient", AiColumnAction.Hide)]
    [InlineData("SELECT LastName FROM dbo.Patient", AiColumnAction.Mask)]
    [InlineData("SELECT BirthDate FROM dbo.Patient", AiColumnAction.Mask)]
    [InlineData("SELECT Note FROM dbo.Patient", AiColumnAction.Mask)]
    [InlineData("SELECT Calc FROM dbo.Patient", AiColumnAction.Mask)]
    [InlineData("SELECT Title FROM dbo.VCalc", AiColumnAction.Mask)]
    [InlineData("SELECT Title FROM dbo.VUnion", AiColumnAction.Mask)]
    [InlineData("SELECT Title FROM dbo.VCase", AiColumnAction.Mask)]
    [InlineData("SELECT Title FROM dbo.VForeign", AiColumnAction.Hide)]
    [InlineData("SELECT Till FROM dbo.Versioned", AiColumnAction.Mask)]
    [InlineData("SELECT Photo FROM dbo.Patient", AiColumnAction.Mask)]
    public async Task DirectOutputIsProtected(string sql, AiColumnAction action) =>
        Assert.Equal(action, Assert.Single(await AllowedAsync(sql)).Decision.Action);

    [Fact]
    public async Task StarIsExpandedInOrder()
    {
        var columns = await AllowedAsync("SELECT d.*, p.Iin, v.* FROM dbo.Drug d JOIN dbo.Patient p ON p.Id = d.PatientId JOIN dbo.VPatient v ON v.Number = p.Id");

        Assert.Equal(["Id", "Name", "PatientId", "Price", "Iin", "Number", "X", "Place"], columns.Select(c => c.Lineage.Name));
        Assert.Equal(["Iin", "X"], columns.Where(c => c.Decision.IsProtected).Select(c => c.Lineage.Name));
    }

    [Fact]
    public async Task HiddenColumnDoesNotFallToOuterQuery() =>
        // City внутри — скрытая колонка Versioned, а не открытая Patient.City.
        await RejectedAsync("SELECT Code FROM dbo.Patient WHERE EXISTS (SELECT 1 FROM dbo.Versioned WHERE City > '2000')", "protected:where");

    [Theory]
    // Буквы двойной ширины сервер считает теми же: внутри найдётся настоящая Iin, а разбор увидел бы внешнюю Code.
    [InlineData("SELECT o.K FROM (SELECT Id AS K, Code AS [Ｉｉｎ] FROM dbo.Patient) o WHERE EXISTS (SELECT 1 FROM dbo.Patient WHERE [Ｉｉｎ] LIKE '9%')")]
    [InlineData("WITH [Ｐatient] AS (SELECT Iin AS City FROM dbo.Patient) SELECT COUNT(*) FROM Patient WHERE City LIKE '9%'")]
    [InlineData("SELECT o.City FROM dbo.Patient o WHERE EXISTS (SELECT 1 FROM (SELECT Iin AS City FROM dbo.Patient) [ｏ] WHERE o.City LIKE '9%')")]
    [InlineData("SELECT Code AS 'Ｉｉｎ' FROM dbo.Patient ORDER BY Iin")]
    public async Task LookalikeNamesAreRejected(string sql) => await RejectedAsync(sql, "similar_names");

    [Fact]
    public async Task ExactSearchNeedsConfirmation()
    {
        foreach (var sql in new[]
                 {
                     "SELECT Code FROM dbo.Patient WHERE Iin = @iin",
                     "SELECT p.Iin, p.Code FROM dbo.Patient p WHERE (@iin = p.Iin) AND (p.Code > 1 OR p.City = N'a')",
                     "WITH c AS (SELECT Code FROM dbo.VPatient v JOIN dbo.Patient p ON p.Id = v.Number WHERE v.X = @iin) SELECT Code FROM c"
                 })
        {
            var check = await db.CheckAsync(sql, parameters: [Iin]);
            Assert.True(check.IsAllowed, $"{sql}: {check.Rule}");
            Assert.True(check.NeedsConfirmation);
            Assert.Equal(new ColumnOrigin(db.Main, "dbo", "Patient", "Iin"), check.ConfirmColumn);
        }

        Assert.False((await db.CheckAsync("SELECT Iin FROM dbo.Patient WHERE Code = 1")).NeedsConfirmation);
    }

    [Theory]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Iin = '900101300123'", "equality:literal")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Iin = @iin OR Code = 1", "protected:where")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE NOT Iin = @iin", "protected:where")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Iin = @iin AND Phone = @iin", "equality:only_one")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Iin = @iin + ''", "protected:where")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Iin = Phone", "protected:where")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE IinNumber = @iin", "equality:type")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Diagnosis = @iin", "protected:where")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Note = @iin", "protected:where")]
    [InlineData("SELECT Title FROM dbo.VUnion WHERE Title = @iin", "protected:where")]
    [InlineData("SELECT d.Id FROM dbo.Drug d JOIN dbo.Patient p ON p.Iin = @iin", "protected:join")]
    [InlineData("SELECT COUNT(*) FROM dbo.Patient GROUP BY City HAVING MAX(Iin) = @iin", "protected:having")]
    [InlineData("SELECT Id FROM dbo.Drug d WHERE EXISTS (SELECT 1 FROM dbo.Patient WHERE Iin = @iin)", "protected:where")]
    [InlineData("SELECT Code FROM dbo.Patient WHERE Iin = @other", "parameter_missing")]
    public async Task OtherSearchByPersonalColumnIsRejected(string sql, string rule) => await RejectedAsync(sql, rule, Iin);

    [Fact]
    public async Task UnicodeParameterWouldConvertColumn() =>
        await RejectedAsync("SELECT Code FROM dbo.Patient WHERE Iin = @iin", "equality:type", Iin with { Kind = SqlParameterKind.NVarChar });

    [Fact]
    public async Task PseudonymIsNotSearchable()
    {
        const string pseudonym = "IIN_0123456789ABCDEFGHJKMNPQRS";
        await RejectedAsync($"SELECT Code FROM dbo.Patient WHERE City = N'{pseudonym}'", "pseudonym_in_query");
        await RejectedAsync("SELECT Code FROM dbo.Patient WHERE Iin = @iin", "pseudonym_in_query", Iin with { Text = $" {pseudonym.ToLowerInvariant()} " });
    }

    [Fact]
    public async Task ExceptionOpensOnlyDirectOutput()
    {
        var rule = db.Rule();
        rule.Exceptions.Add(db.Column("Patient", "Iin"));

        var direct = Assert.Single((await db.CheckAsync("SELECT Y FROM dbo.VNested", rule)).Columns).Decision;
        Assert.Equal((AiColumnAction.Pass, true), (direct.Action, direct.ExceptionApplied));
        foreach (var sql in new[] { "SELECT UPPER(Iin) FROM dbo.Patient", "SELECT MAX(Iin) FROM dbo.Patient", "SELECT CASE WHEN Code = 1 THEN Iin END FROM dbo.Patient" })
        {
            var expression = Assert.Single((await db.CheckAsync(sql, rule)).Columns).Decision;
            Assert.Equal((AiColumnAction.Mask, "expression:exception"), (expression.Action, expression.Rule));
        }

        // Другая ветка и другая таблица исключением не открываются.
        Assert.Equal(AiColumnAction.Mask,
            Assert.Single((await db.CheckAsync("SELECT Iin FROM dbo.Patient UNION ALL SELECT Phone FROM dbo.Patient", rule)).Columns).Decision.Action);
        Assert.Equal(AiColumnAction.Pseudonym,
            Assert.Single((await db.CheckAsync("SELECT Iin FROM {second}.dbo.Person", rule)).Columns).Decision.Action);

        rule.ForcedMasks.Add(db.Column("patient", "IIN"));
        var masked = Assert.Single((await db.CheckAsync("SELECT Iin FROM dbo.Patient", rule)).Columns).Decision;
        Assert.Equal((AiColumnAction.Mask, "policy:mask"), (masked.Action, masked.Rule));
        Assert.Equal("protected:where", (await db.CheckAsync("SELECT Code FROM dbo.Patient WHERE Iin = @iin", rule, [Iin])).Rule);
    }

    [Fact]
    public async Task LearnedColumnIsProtected()
    {
        var learned = new LearnedColumn(new ColumnOrigin(db.Main, "dbo", "Patient", "Extra"), AiColumnCategory.Personal, PersonalKind.Iin, "value:iin");

        Assert.Equal("protected:order_by", (await db.CheckAsync("SELECT Code FROM dbo.Patient ORDER BY Extra", learned: [learned])).Rule);
        Assert.True((await db.CheckAsync("SELECT Code FROM dbo.Patient ORDER BY Extra")).IsAllowed);
    }

    [Fact]
    public async Task AnswerRepeatsNoValues()
    {
        var iin = AiPeopleDatabases.Iin;
        foreach (var sql in new[]
                 {
                     $"SELECT [{iin}] FROM dbo.Patient ORDER BY [{iin}]", $"SELECT Code FROM dbo.Patient WHERE Iin = '{iin}'",
                     $"SELECT Code FROM dbo.[{iin}]", $"SELECT '{iin}' FROM", $"SELECT CAST('{iin}' AS нет) FROM dbo.Patient"
                 })
        {
            var check = await db.CheckAsync(sql);
            Assert.False(check.IsAllowed);
            Assert.DoesNotContain(iin, $"{check.Rule} {check.Column} {check.Message}");
        }
    }
}

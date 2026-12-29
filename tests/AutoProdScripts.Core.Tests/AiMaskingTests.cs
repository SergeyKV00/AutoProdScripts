using System.Data;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

/// <summary>Весь путь: проверка запроса, выполнение на LocalDB, маскирование. Люди выдуманы.</summary>
[Collection(nameof(AiPeople))]
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class AiMaskingTests(AiPeopleDatabases db) : IDisposable
{
    private readonly PseudonymKey _key = new(1, Guid.Empty, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    public void Dispose() => _key.Dispose();

    private async Task<AiMaskedResult> RunAsync(
        string sql, AiConnectionRule? rule = null, int maxCellChars = 1000, params SqlParameterValue[] parameters)
    {
        rule ??= db.Rule();
        var check = await db.CheckAsync(sql, rule, parameters);
        Assert.True(check.IsAllowed, $"{sql}: {check.Rule}");
        var result = await QueryRunner.RunAsync(new QueryRequest
        {
            ConnectionString = AiPeopleDatabases.ConnectionString(db.Main),
            Sql = sql.Replace("{second}", db.Second),
            Parameters = parameters,
            MaxRows = 100,
            MaxCellChars = maxCellChars
        }, default);
        Assert.True(result.Success, result.Error);
        return new ResultMasker(new ColumnClassifier(rule, []), () => new LocalPseudonymProvider(_key))
            .Mask(Assert.Single(result.ResultSets), check.Columns);
    }

    private async Task<object?> CellAsync(string sql, params SqlParameterValue[] parameters) =>
        (await RunAsync(sql, parameters: parameters)).Rows[0][0];

    [Fact]
    public async Task RowIsMaskedByCategory()
    {
        var result = await RunAsync(
            "SELECT Code, City, LastName, FullName, Iin, IinNumber, Phone, Email, BirthDate, Diagnosis, Note, Extra, Calc, Photo FROM dbo.Patient ORDER BY Id");

        var first = result.Rows[0];
        Assert.Equal([5, "Город", "[скрыто]"], first[..3]);
        Assert.StartsWith("PERSON_", (string)first[3]!);
        Assert.StartsWith("IIN_", (string)first[4]!);
        Assert.StartsWith("IIN_", (string)first[5]!);
        Assert.StartsWith("PHONE_", (string)first[6]!);
        Assert.StartsWith("EMAIL_", (string)first[7]!);
        // Extra — обычная по имени, но во второй строке в ней нашёлся ИИН: защищена вся колонка.
        Assert.All(first[8..], value => Assert.Equal("[скрыто]", value));

        var second = result.Rows[1];
        Assert.Equal([6, "Посёлок", null, null, null, null, null, null, null], second[..9]);
        Assert.Equal("[скрыто]", second[9]);
        Assert.Null(second[10]);
        Assert.Equal("[скрыто]", second[11]);

        var extra = result.Columns[11];
        Assert.Equal((AiColumnCategory.Personal, "value:iin"), (extra.Category, extra.Rule));
        Assert.Contains(result.Learned, l => l.Origin == new ColumnOrigin(db.Main, "dbo", "Patient", "Extra") && l.Rule == "value:iin");
        Assert.Equal((1, 1), (result.AlgorithmVersion, result.KeyVersion));
    }

    [Fact]
    public async Task SamePersonHasOnePseudonymInTwoDatabases()
    {
        foreach (var column in new[] { "Iin", "FullName" })
        {
            var main = await CellAsync($"SELECT {column} FROM dbo.Patient WHERE Id = 1");
            Assert.Equal(main, await CellAsync($"SELECT {column} FROM {{second}}.dbo.Person"));
            Assert.Matches("^(IIN|PERSON)_[0-9A-HJKMNP-TV-Z]{26}$", (string)main!);
        }
    }

    [Fact]
    public async Task PseudonymOfChosenValueIsNotGiven()
    {
        var iin = AiPeopleDatabases.Iin;
        var parameter = new SqlParameterValue("@v", SqlParameterKind.VarChar, iin);
        foreach (var sql in new[]
                 {
                     $"SELECT '{iin}' AS Iin", "SELECT @v AS Iin", $"SELECT x.Iin FROM (SELECT '{iin}' AS Iin) x",
                     $"SELECT CONCAT('{iin}', '') AS Iin", $"SELECT CASE WHEN 1 = 1 THEN @v END AS Iin", $"SELECT CAST({iin} AS bigint) AS Iin",
                     "SELECT @v AS Iin UNION ALL SELECT Iin FROM dbo.Patient", "SELECT Iin FROM dbo.Patient UNION ALL SELECT @v"
                 })
        {
            var result = await RunAsync(sql, parameters: parameter);
            Assert.All(result.Rows, row => Assert.True(row[0] is null or "[скрыто]", sql));
            Assert.Empty(result.Learned.Where(l => l.Origin.Column != "Iin"));
        }

        Assert.Equal("values", (await db.CheckAsync($"SELECT Iin FROM (VALUES ('{iin}')) v(Iin)")).Rule);
    }

    [Fact]
    public async Task ExceptionShowsValueAndForcedMaskWins()
    {
        var rule = db.Rule();
        rule.Exceptions.AddRange([db.Column("Patient", "Iin"), db.Column("Patient", "Photo")]);

        var shown = await RunAsync("SELECT Iin, Photo FROM dbo.Patient ORDER BY Id", rule);
        Assert.Equal([AiPeopleDatabases.Iin, "[скрыто]"], shown.Rows[0]);
        Assert.Equal([true, false], shown.Columns.Select(c => c.ExceptionApplied));

        var expression = await RunAsync("SELECT UPPER(Iin) FROM dbo.Patient ORDER BY Id", rule);
        Assert.Equal("[скрыто]", expression.Rows[0][0]);

        rule.ForcedMasks.Add(db.Column("Patient", "Iin"));
        Assert.Equal("[скрыто]", (await RunAsync("SELECT Iin FROM dbo.Patient ORDER BY Id", rule)).Rows[0][0]);
    }

    [Fact]
    public async Task CutCellIsMasked()
    {
        var result = await RunAsync("SELECT City FROM dbo.Patient ORDER BY Id", maxCellChars: 5);
        Assert.Equal(["Город", "[скрыто]"], result.Rows.Select(r => r[0]));

        var rule = db.Rule();
        rule.Exceptions.Add(db.Column("Patient", "City"));
        Assert.StartsWith("Посёл", (string)(await RunAsync("SELECT City FROM dbo.Patient ORDER BY Id", rule, 5)).Rows[1][0]!);
    }

    [Fact]
    public async Task MismatchHidesEverything()
    {
        var check = await db.CheckAsync("SELECT Code, City FROM dbo.Patient");
        var masker = new ResultMasker(new ColumnClassifier(db.Rule(), []), () => throw new InvalidOperationException());
        SqlColumnType[] types = [new(SqlDbType.Int), new(SqlDbType.NVarChar, 50), new(SqlDbType.Int)];
        foreach (var names in new[] { new[] { "City", "Code" }, ["Code"], ["Code", "City", "More"] })
        {
            var set = new QueryResultSet(names, [names.Select(object? (_) => 1).ToArray()], false, types[..names.Length]);
            var result = masker.Mask(set, check.Columns);
            Assert.All(result.Rows[0], value => Assert.Equal("[скрыто]", value));
            Assert.All(result.Columns, c => Assert.Equal(AiColumnCategory.Undetermined, c.Category));
        }
    }

    [Fact]
    public async Task MissingKeyStopsAnswer()
    {
        using var box = new AiSandbox();
        var path = Path.Combine(box.Directory, "ai-pseudonym.key");
        var store = new PseudonymKeyStore(path, box.History);
        store.Open().Dispose();
        File.Delete(path);

        var check = await db.CheckAsync("SELECT Iin FROM dbo.Patient");
        var set = new QueryResultSet(["Iin"], [[AiPeopleDatabases.Iin]], false, [new(SqlDbType.VarChar, 12)]);
        var masker = new ResultMasker(new ColumnClassifier(db.Rule(), []), () => new LocalPseudonymProvider(store.Open()));

        Assert.Equal(PseudonymKeyUnavailableException.Code,
            Assert.Throws<PseudonymKeyUnavailableException>(() => masker.Mask(set, check.Columns)).Message);
    }

    [Fact]
    public async Task ValuesDoNotLeakToAnswerOrHistory()
    {
        using var box = new AiSandbox();
        var connection = Guid.NewGuid();
        var answers = new StringBuilder();
        foreach (var sql in new[]
                 {
                     "SELECT * FROM dbo.Patient", "SELECT * FROM dbo.VPatient", "SELECT * FROM dbo.VUnion", "SELECT * FROM dbo.VCase",
                     "SELECT p.Extra, s.* FROM dbo.Patient p CROSS JOIN {second}.dbo.Person s"
                 })
        {
            var result = await RunAsync(sql);
            foreach (var learned in result.Learned)
                box.History.Learn(connection, learned);
            answers.AppendLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }

        Assert.Contains(box.History.LearnedColumns(connection), l => l.Origin.Column == "Extra");
        Assert.Empty(box.History.LearnedColumns(Guid.NewGuid()));
        var stored = string.Concat(new[] { "", "-wal" }.Select(suffix =>
        {
            using var file = new FileStream(box.HistoryPath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file, Encoding.UTF8);
            return reader.ReadToEnd();
        }));
        Assert.Contains("learned_columns", stored);

        var iin = AiPeopleDatabases.Iin;
        foreach (var value in new[]
                 {
                     iin, iin[..6], AiPeopleDatabases.ZeroIin[1..], "Выдуманов", "Примерович", AiPeopleDatabases.Phone, "Test.Person",
                     "1990-01-01", AiPeopleDatabases.Secret, "заметка"
                 })
        {
            Assert.DoesNotContain(value, answers.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, stored, StringComparison.OrdinalIgnoreCase);
        }
    }
}

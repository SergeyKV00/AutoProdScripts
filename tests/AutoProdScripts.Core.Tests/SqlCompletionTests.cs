using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Tests;

public sealed class SqlCompletionTests
{
    private sealed class FakeSchema : ISqlSchema
    {
        public readonly Dictionary<string, IReadOnlyList<DbColumnInfo>> Columns = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Databases { get; init; } = ["Kmis_ast", "Kmis_ala"];

        public IReadOnlyList<DbObjectInfo> Objects { get; init; } =
        [
            new(DbObjectKind.Table, "Patient", "dbo"),
            new(DbObjectKind.Table, "SickList", "dbo"),
            new(DbObjectKind.View, "Report", "rep"),
            new(DbObjectKind.Procedure, "GetPatient", "dbo"),
            new(DbObjectKind.Function, "Age", "dbo", "скалярная"),
            new(DbObjectKind.Function, "Visits", "dbo", "табличная")
        ];

        public IReadOnlyList<DbColumnInfo>? ColumnsOf(DbObjectInfo item) =>
            Columns.TryGetValue(item.Name, out var columns) ? columns : null;
    }

    private static FakeSchema Loaded()
    {
        var schema = new FakeSchema();
        schema.Columns["Patient"] = [new("Id", "int"), new("Iin", "nvarchar(12)"), new("Order", "int")];
        schema.Columns["SickList"] = [new("Id", "int"), new("PatientId", "int")];
        return schema;
    }

    /// <summary>Курсор — там, где «|».</summary>
    private static SqlCompletionContext At(string textWithCaret)
    {
        var caret = textWithCaret.IndexOf('|');
        return SqlCompletionAnalyzer.Analyze(textWithCaret.Remove(caret, 1), caret);
    }

    private static string[] Texts(SqlCompletionResult result, SqlCompletionKind kind) =>
        result.Items.Where(i => i.Kind == kind).Select(i => i.Text).ToArray();

    [Fact]
    public void TableAfterFromWithSchemaQualifier()
    {
        var context = At("SELECT * FROM dbo.Pat|");
        Assert.Equal(SqlExpect.Table, context.Expect);
        Assert.Equal(["dbo"], context.Qualifier);
        Assert.Equal("Pat", context.Prefix);
        Assert.Equal(18, context.WordStart);

        var result = SqlCompletionEngine.Suggest(context, Loaded());
        Assert.Equal(["Patient", "SickList"], Texts(result, SqlCompletionKind.Table));
        Assert.Equal(["Visits"], Texts(result, SqlCompletionKind.TableFunction));
        Assert.Empty(Texts(result, SqlCompletionKind.View));
    }

    [Fact]
    public void TableWithoutSchemaInsertsSchemaOnlyOutsideDbo()
    {
        var result = SqlCompletionEngine.Suggest(At("SELECT * FROM |"), Loaded());
        Assert.Equal("Patient", result.Items.Single(i => i.Text == "Patient").Insert);
        Assert.Equal("rep.Report", result.Items.Single(i => i.Text == "Report").Insert);
        Assert.Contains("rep", Texts(result, SqlCompletionKind.Schema));
    }

    [Fact]
    public void AliasGivesColumnsAndAsksToLoadThemFirst()
    {
        const string sql = "SELECT p.| FROM dbo.Patient AS p JOIN SickList s ON s.PatientId = p.Id";
        var context = At(sql);
        Assert.Equal(SqlExpect.Expression, context.Expect);
        Assert.Equal(["p"], context.Qualifier);
        Assert.Contains(new SqlTableRef(null, "dbo", "Patient", "p"), context.Tables);
        Assert.Contains(new SqlTableRef(null, null, "SickList", "s"), context.Tables);

        var empty = new FakeSchema();
        var first = SqlCompletionEngine.Suggest(context, empty);
        Assert.Empty(first.Items);
        Assert.Equal("Patient", Assert.Single(first.MissingColumns).Name);

        var result = SqlCompletionEngine.Suggest(context, Loaded());
        Assert.Empty(result.MissingColumns);
        Assert.Equal(["Id", "Iin", "Order"], Texts(result, SqlCompletionKind.Column));
        Assert.Equal("[Order]", result.Items.Single(i => i.Text == "Order").Insert);
    }

    [Fact]
    public void RepeatedAliasPrefersExistingTableNearestToCaret()
    {
        var schema = Loaded();
        var stale = SqlCompletionEngine.Suggest(At("SELECT * FROM Missing d;\nSELECT d.| FROM SickList d"), schema);
        Assert.Equal(["Id", "PatientId"], Texts(stale, SqlCompletionKind.Column));

        var both = SqlCompletionEngine.Suggest(At("SELECT * FROM Patient d;\nSELECT d.| FROM SickList d"), schema);
        Assert.Equal(["Id", "PatientId"], Texts(both, SqlCompletionKind.Column));
    }

    [Fact]
    public void ColumnsOfEveryTableInStatementWithoutQualifier()
    {
        var result = SqlCompletionEngine.Suggest(At("SELECT | FROM Patient p, SickList"), Loaded());
        Assert.Contains(result.Items, i => i is { Text: "Iin", Kind: SqlCompletionKind.Column, Detail: "p · nvarchar(12)" });
        Assert.Contains(result.Items, i => i is { Text: "PatientId", Detail: "SickList · int" });
        Assert.Contains("p", Texts(result, SqlCompletionKind.Alias));
        Assert.Contains("SELECT", Texts(result, SqlCompletionKind.Keyword));
        Assert.Contains("ISNULL", Texts(result, SqlCompletionKind.Function));
        // Скалярная функция базы — со схемой, иначе SQL Server её не найдёт.
        Assert.Equal("dbo.Age", result.Items.Single(i => i.Text == "Age").Insert);
    }

    [Fact]
    public void CommaDecidesByClause()
    {
        Assert.Equal(SqlExpect.Table, At("SELECT * FROM Patient p, |").Expect);
        Assert.Equal(SqlExpect.Expression, At("SELECT a, |").Expect);
        Assert.Equal(SqlExpect.Expression, At("SELECT * FROM T WHERE x IN (1, |").Expect);
        Assert.Equal(SqlExpect.Expression, At("SELECT * FROM Patient ORDER BY Id, |").Expect);
    }

    [Fact]
    public void ProceduresDatabasesVariablesAndTempTables()
    {
        var schema = Loaded();
        Assert.Equal(["GetPatient"], Texts(SqlCompletionEngine.Suggest(At("EXEC dbo.Get|"), schema), SqlCompletionKind.Procedure));
        Assert.Equal(["Kmis_ast", "Kmis_ala"], Texts(SqlCompletionEngine.Suggest(At("USE |"), schema), SqlCompletionKind.Database));

        var variables = SqlCompletionEngine.Suggest(At("DECLARE @from date; SELECT 1 WHERE x = @|"), schema, ["@iin"]);
        Assert.Equal(["@from", "@iin"], Texts(variables, SqlCompletionKind.Variable));

        var temps = SqlCompletionEngine.Suggest(At("SELECT * INTO #mine FROM T; SELECT * FROM #|"), schema, tempTables: ["#employees"]);
        Assert.Equal(["#mine", "#employees"], Texts(temps, SqlCompletionKind.TempTable));
    }

    [Fact]
    public void NothingInsideStringsAndComments()
    {
        Assert.Equal(SqlExpect.None, At("SELECT 'FROM |'").Expect);
        Assert.Equal(SqlExpect.None, At("SELECT 'не закрыта |").Expect);
        Assert.Equal(SqlExpect.None, At("SELECT 1 -- FROM |").Expect);
        Assert.Equal(SqlExpect.None, At("SELECT 1 /* FROM | */").Expect);
        Assert.Equal(SqlExpect.Expression, At("SELECT 1 /* x */ |").Expect);
        Assert.Equal(SqlExpect.Expression, At("SELECT 'a' |").Expect);
        Assert.Equal(SqlExpect.Expression, At("SELECT 1 -- x\n|").Expect);
    }

    [Fact]
    public void CommonTablesAndBracketedNames()
    {
        var context = At("WITH last (id) AS (SELECT 1), [My cte] AS (SELECT 2) SELECT * FROM |");
        Assert.Equal(["last", "My cte"], context.CommonTables);
        var result = SqlCompletionEngine.Suggest(context, null);
        Assert.Equal("[My cte]", result.Items.Single(i => i.Text == "My cte").Insert);

        var bracket = At("SELECT * FROM [dbo].[Pat|");
        Assert.Equal(SqlExpect.Table, bracket.Expect);
        Assert.Equal(["dbo"], bracket.Qualifier);
        Assert.Equal("[Pat", bracket.Prefix);
    }

    [Fact]
    public void KeywordsWithoutSchemaAndEmptyContext()
    {
        var result = SqlCompletionEngine.Suggest(At("SEL|"), null);
        Assert.Contains("SELECT", Texts(result, SqlCompletionKind.Keyword));
        Assert.Equal("SEL", At("SEL|").Prefix);
        Assert.Empty(SqlCompletionEngine.Suggest(At("SELECT '|'"), Loaded()).Items);
    }

    [Fact]
    public void UseAboveCaretPicksDatabase()
    {
        Assert.Equal("Kmis_ast", At("USE [Kmis_ast];\nGO\nSELECT | FROM T").UseDatabase);
        Assert.Equal("Kmis_ala", At("USE Kmis_ast;\nUSE [Kmis_ala]\nSELECT * FROM |").UseDatabase);
        // USE только что набран, без имени — базы ещё нет.
        Assert.Null(At("USE |").UseDatabase);
        Assert.Null(At("SELECT * FROM | ; USE Kmis_ast").UseDatabase);
    }

    [Fact]
    public void QuoteOnlyWhenNeeded()
    {
        Assert.Equal("Patient", SqlKeywords.QuoteIfNeeded("Patient"));
        Assert.Equal("[Order]", SqlKeywords.QuoteIfNeeded("Order"));
        Assert.Equal("[Мой отчёт]", SqlKeywords.QuoteIfNeeded("Мой отчёт"));
        Assert.Equal("[a]]b]", SqlKeywords.QuoteIfNeeded("a]b"));
        Assert.Equal("[1st]", SqlKeywords.QuoteIfNeeded("1st"));
    }
}

using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Tests;

public sealed class CompletionAliasTests
{
    private sealed class FakeSchema : ISqlSchema
    {
        public IReadOnlyList<string> Databases => [];

        public IReadOnlyList<DbObjectInfo> Objects { get; } =
        [
            new(DbObjectKind.Table, "hcPersonal", "dbo"),
            new(DbObjectKind.Table, "Log", "audit"),
            new(DbObjectKind.Function, "Visits", "dbo", "табличная")
        ];

        public IReadOnlyList<DbColumnInfo>? ColumnsOf(DbObjectInfo item) => [];
    }

    private static CompletionAliases Aliases() => new()
    {
        Tables =
        [
            new() { Table = "hcPersonal", Alias = "hp" },
            new() { Table = "[audit].[Log]", Alias = "al" },
            new() { Table = "Visits", Alias = "v" }
        ],
        Snippets = [new() { Shortcut = "ssf", Text = "SELECT TOP 100 * FROM " }]
    };

    /// <summary>Курсор — там, где «|».</summary>
    private static SqlCompletionResult Suggest(string textWithCaret)
    {
        var caret = textWithCaret.IndexOf('|');
        var context = SqlCompletionAnalyzer.Analyze(textWithCaret.Remove(caret, 1), caret);
        return SqlCompletionEngine.Suggest(context, new FakeSchema(), aliases: Aliases());
    }

    private static string Insert(string textWithCaret, string table) =>
        Suggest(textWithCaret).Items.Single(i => i.Text == table).Insert;

    [Theory]
    [InlineData("SELECT * FROM hcPer|")]
    [InlineData("SELECT * FROM hcPer|\nWHERE 1 = 1")]
    [InlineData("SELECT * FROM x JOIN hcPer| ON 1 = 1")]
    [InlineData("SELECT * FROM x, hcPer|")]
    [InlineData("SELECT * FROM x CROSS APPLY hcPer|")]
    [InlineData("DELETE x FROM hcPer|")]
    [InlineData("SELECT * FROM x hp;\nSELECT * FROM hcPer|")]
    [InlineData("SELECT * FROM x hp\n\nSELECT * FROM hcPer|")]
    [InlineData("SELECT * FROM hcPer|;\nSELECT * FROM x hp")]
    [InlineData("SELECT * FROM hcPer|\r\n\r\nSELECT * FROM x hp")]
    public void AliasFollowsTableName(string text) => Assert.Equal("hcPersonal hp", Insert(text, "hcPersonal"));

    [Theory]
    [InlineData("INSERT INTO hcPer|")]
    [InlineData("UPDATE hcPer|")]
    [InlineData("DELETE FROM hcPer|")]
    [InlineData("DELETE TOP (10) FROM hcPer|")]
    [InlineData("SELECT * FROM hcPer| p")]
    [InlineData("SELECT * FROM hcPer| AS p")]
    [InlineData("SELECT * FROM hcPer|sonal")]
    public void NoAliasWhereItWouldBreakOrAlreadyExists(string text) => Assert.Equal("hcPersonal", Insert(text, "hcPersonal"));

    [Fact]
    public void TakenAliasGetsNumber()
    {
        Assert.Equal("hcPersonal hp2", Insert("SELECT * FROM hcPersonal hp JOIN hcPer|", "hcPersonal"));
        Assert.Equal("hcPersonal hp3", Insert("SELECT * FROM x hp JOIN y AS HP2 ON 1 = 1\nJOIN hcPer|", "hcPersonal"));
    }

    [Fact]
    public void SchemaRuleAndSchemaQualifier()
    {
        Assert.Equal("audit.Log al", Insert("SELECT * FROM Lo|", "Log"));
        Assert.Equal("Log al", Insert("SELECT * FROM audit.Lo|", "Log"));
        Assert.Equal("Visits", Insert("SELECT * FROM Vis|", "Visits"));
    }

    private sealed class AutoSchema : ISqlSchema
    {
        public IReadOnlyList<string> Databases => [];

        public IReadOnlyList<DbObjectInfo> Objects { get; } =
        [
            new(DbObjectKind.Table, "StructuralUnitSettingValues", "dbo"),
            new(DbObjectKind.View, "hcPersonal", "dbo"),
            new(DbObjectKind.Table, "OrderNotes", "dbo"),
            new(DbObjectKind.Function, "VisitList", "dbo", "табличная")
        ];

        public IReadOnlyList<DbColumnInfo>? ColumnsOf(DbObjectInfo item) => [];
    }

    private static string AutoInsert(string textWithCaret, string table, CompletionAliases? aliases = null)
    {
        var caret = textWithCaret.IndexOf('|');
        var context = SqlCompletionAnalyzer.Analyze(textWithCaret.Remove(caret, 1), caret);
        return SqlCompletionEngine.Suggest(context, new AutoSchema(), aliases: aliases ?? new CompletionAliases())
            .Items.Single(i => i.Text == table).Insert;
    }

    [Theory]
    [InlineData("SELECT * FROM |", "StructuralUnitSettingValues", "StructuralUnitSettingValues susv")]
    [InlineData("SELECT * FROM x JOIN |", "hcPersonal", "hcPersonal hp")]
    [InlineData("SELECT * FROM hcPersonal hp JOIN |", "hcPersonal", "hcPersonal hp2")]
    // «on» — служебное слово.
    [InlineData("SELECT * FROM |", "OrderNotes", "OrderNotes on2")]
    [InlineData("SELECT * FROM |", "VisitList", "VisitList")]
    [InlineData("UPDATE |", "hcPersonal", "hcPersonal")]
    [InlineData("INSERT INTO |", "hcPersonal", "hcPersonal")]
    [InlineData("DELETE FROM |", "hcPersonal", "hcPersonal")]
    public void AutoAliasFromInitials(string text, string table, string expected) =>
        Assert.Equal(expected, AutoInsert(text, table));

    [Fact]
    public void OwnAliasWinsAndAutoAliasCanBeTurnedOff()
    {
        var aliases = new CompletionAliases { Tables = [new() { Table = "hcPersonal", Alias = "p" }] };
        Assert.Equal("hcPersonal p", AutoInsert("SELECT * FROM |", "hcPersonal", aliases));

        aliases.AutoAlias = false;
        Assert.Equal("hcPersonal p", AutoInsert("SELECT * FROM |", "hcPersonal", aliases));
        Assert.Equal("StructuralUnitSettingValues", AutoInsert("SELECT * FROM |", "StructuralUnitSettingValues", aliases));
    }

    [Fact]
    public void AutoAliasSettingSurvivesSaveAndImport()
    {
        var directory = Directory.CreateTempSubdirectory("apsq-alias-").FullName;
        try
        {
            // В файле прежней версии настройки нет — значит, включено.
            File.WriteAllText(Path.Combine(directory, "completion-aliases.json"), "{ \"Tables\": [] }");
            var store = new CompletionAliasStore(directory);
            Assert.True(store.Current.AutoAlias);

            var off = store.Copy();
            off.AutoAlias = false;
            store.Save(off);
            Assert.False(new CompletionAliasStore(directory).Current.AutoAlias);
            Assert.False(AutoProdScripts.Core.Library.SettingsExchange.Merge(off, [], []).AutoAlias);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SnippetsOnlyWhereStatementTextIsExpected()
    {
        Assert.Contains(Suggest("ss|").Items, i => i.Kind == SqlCompletionKind.Snippet && i.Text == "ssf");
        Assert.DoesNotContain(Suggest("SELECT * FROM ss|").Items, i => i.Kind == SqlCompletionKind.Snippet);
        Assert.DoesNotContain(Suggest("SELECT p.ss|").Items, i => i.Kind == SqlCompletionKind.Snippet);
        Assert.Empty(Suggest("SELECT 'ss|'").Items);
    }

    [Fact]
    public void SnippetKeepsIndentAndPlacesCursor()
    {
        var (text, caret) = SnippetExpander.Expand("IF 1 = 1\nBEGIN\n    $cursor$\nEND", "  ", "\r\n");
        Assert.Equal("IF 1 = 1\r\n  BEGIN\r\n      \r\n  END", text);
        Assert.Equal(text.IndexOf("\r\n  END", StringComparison.Ordinal), caret);
        Assert.Equal(("abc", 3), SnippetExpander.Expand("abc", "", "\n"));
    }

    [Fact]
    public void SetAliasReplacesAndRemoves()
    {
        var aliases = Aliases();
        aliases.SetAlias("dbo", "hcPersonal", "p");
        Assert.Equal("p", aliases.AliasFor("dbo", "hcPersonal"));
        Assert.Equal("hp", aliases.AliasFor("other", "hcPersonal"));

        aliases.SetAlias("dbo", "hcPersonal", "");
        Assert.Equal("hp", aliases.AliasFor("dbo", "hcPersonal"));
        aliases.SetAlias("dbo", "hcPersonal", "");
        Assert.Null(aliases.AliasFor("dbo", "hcPersonal"));
    }

    [Fact]
    public void ValidationRejectsBadAndDuplicateEntries()
    {
        Assert.Null(Aliases().Validate());
        Assert.NotNull(new CompletionAliases { Tables = [new() { Table = "T", Alias = "on" }] }.Validate());
        Assert.NotNull(new CompletionAliases { Tables = [new() { Table = "T", Alias = "a b" }] }.Validate());
        Assert.NotNull(new CompletionAliases { Tables = [new() { Table = "", Alias = "a" }] }.Validate());
        Assert.NotNull(new CompletionAliases { Tables = [new() { Table = "T", Alias = "a" }, new() { Table = "[t]", Alias = "b" }] }.Validate());
        Assert.NotNull(new CompletionAliases { Snippets = [new() { Shortcut = "1a", Text = "x" }] }.Validate());
        Assert.NotNull(new CompletionAliases { Snippets = [new() { Shortcut = "a", Text = " " }] }.Validate());
    }

    [Fact]
    public void StoreRoundTripAndBrokenFile()
    {
        var directory = Directory.CreateTempSubdirectory("apsq-alias-").FullName;
        try
        {
            new CompletionAliasStore(directory).Save(Aliases());
            var loaded = new CompletionAliasStore(directory).Current;
            Assert.Equal("hp", loaded.AliasFor("dbo", "hcPersonal"));
            Assert.Equal("ssf", Assert.Single(loaded.Snippets).Shortcut);

            var path = Path.Combine(directory, "completion-aliases.json");
            File.WriteAllText(path, "{ broken");
            Assert.Empty(new CompletionAliasStore(directory).Current.Tables);
            Assert.Equal("{ broken", File.ReadAllText(path + ".broken"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

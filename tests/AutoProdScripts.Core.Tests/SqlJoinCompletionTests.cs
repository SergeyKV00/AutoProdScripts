using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Explorer;

namespace AutoProdScripts.Core.Tests;

public sealed class SqlJoinCompletionTests
{
    private sealed class FakeSchema : ISqlSchema
    {
        public IReadOnlyList<string> Databases => [];

        public IReadOnlyList<DbObjectInfo> Objects { get; } =
        [
            new(DbObjectKind.Table, "UserDictionaries", "dbo"),
            new(DbObjectKind.Table, "DictionaryItems", "dbo"),
            new(DbObjectKind.Table, "DocumentImports", "audit"),
            new(DbObjectKind.Table, "Users", "dbo")
        ];

        public IReadOnlyList<DbColumnInfo>? ColumnsOf(DbObjectInfo item) => [];

        public IReadOnlyList<DbForeignKey>? ForeignKeys { get; } =
        [
            new("dbo", "DictionaryItems", ["DictionaryId"], "dbo", "UserDictionaries", ["Id"]),
            new("audit", "DocumentImports", ["Dict", "Region"], "dbo", "UserDictionaries", ["Id", "Region"]),
            new("dbo", "UserDictionaries", ["CreatedBy"], "dbo", "Users", ["Id"]),
            new("dbo", "UserDictionaries", ["ModifiedBy"], "dbo", "Users", ["Id"])
        ];
    }

    private const string Query = "SELECT * FROM UserDictionaries u\n";

    /// <summary>Курсор — там, где «^» (знак «|» занят командой).</summary>
    private static SqlJoinCommand? Parse(string textWithCaret)
    {
        var caret = textWithCaret.IndexOf('^');
        return SqlJoinCompletion.Parse(textWithCaret.Remove(caret, 1), caret);
    }

    private static string[] Inserts(string textWithCaret, CompletionAliases? aliases = null) =>
        SqlJoinCompletion.Suggest(Parse(textWithCaret)!, new FakeSchema(), aliases).Select(i => i.Insert).ToArray();

    [Fact]
    public void PlusIsJoinAndBarIsLeftJoin()
    {
        Assert.Equal("JOIN DictionaryItems di ON di.DictionaryId = u.Id", Inserts(Query + "u+di^")[0]);
        Assert.Equal("LEFT JOIN DictionaryItems di ON di.DictionaryId = u.Id", Inserts(Query + "  u|di^")[0]);
    }

    [Fact]
    public void BestAbbreviationFirstAndCompositeKey() => Assert.Equal(
        [
            "JOIN DictionaryItems di ON di.DictionaryId = u.Id",
            "JOIN audit.DocumentImports di ON di.Dict = u.Id AND di.Region = u.Region"
        ],
        Inserts(Query + "u+di^"));

    [Fact]
    public void EveryKeyToTheSameTableIsOffered() => Assert.Equal(
        ["JOIN Users us ON us.Id = u.CreatedBy", "JOIN Users us ON us.Id = u.ModifiedBy"],
        Inserts(Query + "u+us^").Take(2));

    [Fact]
    public void EmptyAbbreviationOffersAllLinkedWithInitials()
    {
        var all = Inserts(Query + "u+^");
        Assert.Equal(4, all.Length);
        Assert.Contains("JOIN Users u2 ON u2.Id = u.CreatedBy", all);
    }

    [Fact]
    public void CustomAliasWinsAndTakenAliasGetsNumber()
    {
        var aliases = new CompletionAliases { Tables = [new() { Table = "DictionaryItems", Alias = "items" }] };
        Assert.Equal("JOIN DictionaryItems items ON items.DictionaryId = u.Id", Inserts(Query + "u+items^", aliases)[0]);
        Assert.Equal("JOIN DictionaryItems di2 ON di2.DictionaryId = u.Id",
            Inserts("SELECT * FROM UserDictionaries u JOIN x di ON 1 = 1\nu+di^")[0]);
    }

    [Fact]
    public void WorksFromChildSideAndWithoutAlias()
    {
        Assert.Equal("JOIN UserDictionaries ud ON ud.Id = di.DictionaryId",
            Inserts("SELECT * FROM DictionaryItems di\ndi+ud^\nWHERE 1 = 1")[0]);
        Assert.Equal("JOIN DictionaryItems di ON di.DictionaryId = UserDictionaries.Id",
            Inserts("SELECT * FROM UserDictionaries\nUserDictionaries+di^")[0]);
    }

    [Theory]
    [InlineData("x+di^")]
    [InlineData("SELECT u+di^")]
    [InlineData("u+di^ + 1")]
    [InlineData("u + di^")]
    [InlineData("/*\nu+di^\n*/")]
    [InlineData(";\nu+di^")]
    public void NotACommand(string tail) => Assert.Null(Parse(Query + tail));

    [Fact]
    public void DatabaseQualifiedLeftIsSkipped() =>
        Assert.Empty(Inserts("SELECT * FROM Other.dbo.UserDictionaries u\nu+di^"));

    [Theory]
    [InlineData("DictionaryItems", "di", 1)]
    [InlineData("hcPersonal", "hp", 1)]
    [InlineData("hcPersonal", "p", 2)]
    [InlineData("hcPersonalHistory", "hp", 3)]
    [InlineData("Dictionary", "dic", 4)]
    [InlineData("UserDictionaries", "ur", 5)]
    [InlineData("Users", "di", null)]
    public void Ranking(string table, string wanted, int? rank) => Assert.Equal(rank, SqlJoinCompletion.Rank(table, wanted));
}

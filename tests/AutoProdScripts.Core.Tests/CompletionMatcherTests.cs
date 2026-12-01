using AutoProdScripts.Core.Completion;

namespace AutoProdScripts.Core.Tests;

public sealed class CompletionMatcherTests
{
    private const string Long = "StructuralUnitSettingValues";

    [Theory]
    [InlineData("StruUnSetVal")]
    [InlineData("strunset")]
    [InlineData("Struct")]
    [InlineData("UnitSett")]
    [InlineData("SUSV")]
    [InlineData("susv")]
    [InlineData("StruSetVal")]
    [InlineData("SetVal")]
    [InlineData("ructural")]
    [InlineData(Long)]
    public void FindsByFragments(string typed) => Assert.NotNull(SqlCompletionMatcher.Match(Long, typed));

    [Theory]
    [InlineData("ValSet")]
    [InlineData("StruX")]
    [InlineData("SUSVV")]
    [InlineData("z")]
    [InlineData("@stru")]
    public void RejectsOtherText(string typed) => Assert.Null(SqlCompletionMatcher.Match(Long, typed));

    [Theory]
    [InlineData("dic_items", "dicit")]
    [InlineData("dic_items", "di_it")]
    [InlineData("SICK_LIST", "sili")]
    [InlineData("ADGroupUsers", "adgrus")]
    [InlineData("hcPersonalHistory", "perhis")]
    [InlineData("@dateFrom", "@df")]
    [InlineData("#empList", "#el")]
    public void SplitsNamesIntoWords(string name, string typed) =>
        Assert.Equal(2, SqlCompletionMatcher.Match(name, typed)!.Value.Tier);

    [Fact]
    public void BacktracksWhenGreedyChunkFails()
    {
        // «se» подошло бы к «Set», но тогда «tv» некуда: обрывки «s», «e…» подбираются перебором.
        Assert.NotNull(SqlCompletionMatcher.Match("SetValueTable", "svt"));
        Assert.NotNull(SqlCompletionMatcher.Match("AbAbcCd", "abcd"));
    }

    private static string[] Order(string typed, params SqlCompletionItem[] items) =>
        SqlCompletionMatcher.Filter(items, i => i, typed).Select(i => i.Insert).ToArray();

    private static SqlCompletionItem Table(string name, string? insert = null) => new(name, insert ?? name, SqlCompletionKind.Table, null, 1);

    [Fact]
    public void ExactThenStartThenWordsThenMiddle() =>
        Assert.Equal(["Unit", "UnitType", "StructuralUnit", "Community"],
            Order("unit", Table("Community"), Table("StructuralUnit"), Table("UnitType"), Table("Unit")));

    [Fact]
    public void FewerSkippedWordsThenDboThenShorter()
    {
        Assert.Equal(["OrgUnitValues", "OrgUnitSettingValues"],
            Order("ouv", Table("OrgUnitSettingValues"), Table("OrgUnitValues")));
        Assert.Equal(["PersonalLogs", "PersonLogArchive", "audit.PersonLog"],
            Order("pelo", Table("PersonLogArchive"), Table("PersonLog", "audit.PersonLog"), Table("PersonalLogs")));
    }

    [Fact]
    public void PriorityBeatsLengthInsideOneTier()
    {
        var column = new SqlCompletionItem("SettingName", "SettingName", SqlCompletionKind.Column, null, 4);
        var keyword = new SqlCompletionItem("SET", "SET", SqlCompletionKind.Keyword);
        Assert.Equal(["SettingName", "SET"], Order("se", keyword, column));
        // Набранное целиком слово всё равно первое.
        Assert.Equal(["SET", "SettingName"], Order("set", column, keyword));
    }

    [Fact]
    public void EmptyTextKeepsEverythingByPriorityAndName() =>
        Assert.Equal(["Id", "Name", "SELECT"], Order("[",
            new SqlCompletionItem("SELECT", "SELECT", SqlCompletionKind.Keyword),
            new SqlCompletionItem("Name", "Name", SqlCompletionKind.Column, null, 4),
            new SqlCompletionItem("Id", "Id", SqlCompletionKind.Column, null, 4)));
}

using AutoProdScripts.Core.Regions;

namespace AutoProdScripts.Core.Tests;

public sealed class RegionListTests
{
    [Fact]
    public void SortedByCodeWithNumbers() =>
        Assert.Equal(["Ala", "ast", "r2", "r10"],
            RegionList.ByCode(new[] { "r10", "ast", "r2", "Ala" }.Select(c => new Region { Code = c })).Select(r => r.Code));

    [Theory]
    [InlineData("", true)]
    [InlineData("AST", true)]
    [InlineData(" стол ", true)]
    [InlineData("юг", false)]
    public void SearchByCodeAndName(string search, bool expected) =>
        Assert.Equal(expected, RegionList.Matches(new Region { Code = "ast", Name = "Столица" }, search));
}

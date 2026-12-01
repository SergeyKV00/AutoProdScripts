using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public sealed class CellPreviewTests
{
    private const int Limit = ResultFormatter.CellPreviewLength;

    [Fact]
    public void ShortValuesStayAsTheyAre()
    {
        Assert.Equal("abc", ResultFormatter.ToCell("abc"));
        Assert.Equal("NULL", ResultFormatter.ToCell(null));
        Assert.Equal("1", ResultFormatter.ToCell(true));
        Assert.Equal("0x0A0B", ResultFormatter.ToCell(new byte[] { 10, 11 }));
        Assert.Equal(new string('x', Limit), ResultFormatter.ToCell(new string('x', Limit)));
    }

    [Fact]
    public void LongValuesAreCut()
    {
        Assert.Equal(new string('x', Limit) + "…", ResultFormatter.ToCell(new string('x', 1_000_000)));
        // Вместе с «0x» тоже не длиннее предела.
        Assert.Equal("0x" + new string('0', Limit - 2) + "…", ResultFormatter.ToCell(new byte[100_000]));
    }

    [Fact]
    public void LineBreaksAndTabsBecomeSpaces() =>
        Assert.Equal("a b c d e", ResultFormatter.ToCell("a\r\nb\nc\rd\te"));

    [Fact]
    public void DoesNotSplitSurrogatePair()
    {
        var cell = ResultFormatter.ToCell(new string('x', Limit - 1) + "😀😀");

        Assert.Equal(new string('x', Limit - 1) + "…", cell);
    }

    [Theory]
    [InlineData(double.NaN, 150)]
    [InlineData(80, 150)]
    [InlineData(500, 150)]
    [InlineData(800, 300)]
    [InlineData(2000, 750)]
    [InlineData(4000, 1350)]
    [InlineData(100_000, 1500)]
    public void WiderColumnGetsMoreText(double width, int expected)
    {
        Assert.Equal(expected, ResultFormatter.PreviewLength(width));
        Assert.Equal(expected + 1, ResultFormatter.ToCell(new string('x', 5000), expected).Length);
    }

    [Fact]
    public void CopyAndCsvKeepTheWholeValue()
    {
        var value = new string('x', 1000) + "\r\nконец";
        var set = new QueryResultSet(["a"], [[value]], false);

        Assert.Equal(value, ResultFormatter.ToClipboard(set, [(0, 0)], includeHeader: false));
        Assert.Contains(value, ResultFormatter.ToCsv(set));
    }
}

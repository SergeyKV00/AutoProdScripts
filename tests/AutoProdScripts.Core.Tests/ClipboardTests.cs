using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public sealed class ClipboardTests
{
    private static readonly QueryResultSet Set = new(
        ["Id", "Name", "Note"],
        [
            new object?[] { 1, "Иванов", null },
            new object?[] { 2, "Пётр\tПетров", "строка 1\r\nстрока 2" },
            new object?[] { 3, "Сидоров", "с \"кавычками\"" }
        ],
        false);

    [Fact]
    public void SingleCellIsBareValue()
    {
        Assert.Equal("Иванов", ResultFormatter.ToClipboard(Set, [(0, 1)], includeHeader: false));
        Assert.Equal("NULL", ResultFormatter.ToClipboard(Set, [(0, 2)], includeHeader: false));
    }

    [Fact]
    public void SingleCellKeepsInnerLineBreaksWithoutQuotes()
    {
        Assert.Equal("строка 1\r\nстрока 2", ResultFormatter.ToClipboard(Set, [(1, 2)], includeHeader: false));
    }

    [Fact]
    public void SeveralCellsWithoutHeaderOrTrailingBreak()
    {
        var text = ResultFormatter.ToClipboard(Set, [(2, 0), (0, 0), (0, 1), (2, 1)], includeHeader: false);
        Assert.Equal("1\tИванов\r\n3\tСидоров", text);
    }

    [Fact]
    public void HeaderOnRequest()
    {
        var text = ResultFormatter.ToClipboard(Set, [(0, 0), (0, 1)], includeHeader: true);
        Assert.Equal("Id\tName\r\n1\tИванов", text);
    }

    [Fact]
    public void RaggedSelectionStaysRectangular()
    {
        var text = ResultFormatter.ToClipboard(Set, [(0, 0), (2, 1)], includeHeader: false);
        Assert.Equal("1\t\r\n\tСидоров", text);
    }

    [Fact]
    public void SpecialValuesAreQuotedInTable()
    {
        var text = ResultFormatter.ToClipboard(Set, [(1, 1), (1, 2), (2, 2)], includeHeader: false);
        Assert.Equal("\"Пётр\tПетров\"\t\"строка 1\r\nстрока 2\"\r\n\t\"с \"\"кавычками\"\"\"", text);
    }

    [Fact]
    public void FollowsScreenColumnOrder()
    {
        var text = ResultFormatter.ToClipboard(Set, [(0, 0), (0, 1)], includeHeader: true, columnOrder: [1, 0, 2]);
        Assert.Equal("Name\tId\r\nИванов\t1", text);
    }

    [Fact]
    public void NothingSelected() =>
        Assert.Equal(string.Empty, ResultFormatter.ToClipboard(Set, [], includeHeader: false));
}

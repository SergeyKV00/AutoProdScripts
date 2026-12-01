using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Tests;

public class LineMoverTests
{
    // «|» — границы выделения; одна черта — курсор.
    private static string? Move(string marked, bool up)
    {
        var start = marked.IndexOf('|');
        var second = marked.IndexOf('|', start + 1);
        var text = marked.Replace("|", string.Empty);
        var length = second < 0 ? 0 : second - 1 - start;

        if (LineMover.Move(text, start, length, up) is not { } move)
            return null;

        var result = text.Remove(move.Start, move.Length).Insert(move.Start, move.Text);
        if (move.SelectionLength > 0)
            result = result.Insert(move.SelectionStart + move.SelectionLength, "|");
        return result.Insert(move.SelectionStart, "|");
    }

    [Theory]
    [InlineData("a\r\nb|b\r\nc", true, "b|b\r\na\r\nc")]
    [InlineData("a\r\nb|b\r\nc", false, "a\r\nc\r\nb|b")]
    [InlineData("a\nb|\nc", true, "b|\na\nc")]
    // Последняя строка без перевода и пустая строка в конце.
    [InlineData("a\r\nb|", true, "b|\r\na")]
    [InlineData("a|\r\n", false, "\r\na|")]
    [InlineData("a\r\n|", true, "|\r\na")]
    // Несколько строк одним блоком.
    [InlineData("a\r\nb|b\r\nc|c\r\nd", true, "b|b\r\nc|c\r\na\r\nd")]
    [InlineData("a\r\nb|b\r\nc|c\r\nd", false, "a\r\nd\r\nb|b\r\nc|c")]
    // Выделение до начала следующей строки её не захватывает.
    [InlineData("a\r\n|b\r\n|c", true, "|b\r\n|a\r\nc")]
    [InlineData("|a\r\n|b", false, "b\r\n|a|")]
    public void MovesLines(string source, bool up, string expected) => Assert.Equal(expected, Move(source, up));

    [Theory]
    [InlineData("|a\r\nb", true)]
    [InlineData("a\r\n|b", false)]
    [InlineData("|", true)]
    [InlineData("|", false)]
    public void StaysAtTheEdge(string source, bool up) => Assert.Null(Move(source, up));
}

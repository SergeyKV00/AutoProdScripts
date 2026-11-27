using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Tests;

public sealed class SqlCommenterTests
{
    [Fact]
    public void CommentsAtCommonIndent()
    {
        var result = SqlCommenter.Comment(["  SELECT 1", "", "    FROM t"]);
        Assert.Equal(["  -- SELECT 1", "", "  --   FROM t"], result);
    }

    [Fact]
    public void UncommentRemovesMarkerAndOneSpace()
    {
        var result = SqlCommenter.Uncomment(["  -- SELECT 1", "--FROM t", "WHERE 1 = 1", "  --   x"]);
        Assert.Equal(["  SELECT 1", "FROM t", "WHERE 1 = 1", "    x"], result);
    }

    [Fact]
    public void RoundTrip()
    {
        string[] lines = ["SELECT a,", "\tb", "", "FROM t -- хвост"];
        Assert.Equal(lines, SqlCommenter.Uncomment(SqlCommenter.Comment(lines)));
    }

    [Fact]
    public void ToggleDependsOnAllLines()
    {
        Assert.Equal(["SELECT 1", "FROM t"], SqlCommenter.Toggle(["-- SELECT 1", "  -- FROM t"]).Select(l => l.Trim()));
        Assert.Equal(["-- -- SELECT 1", "-- FROM t"], SqlCommenter.Toggle(["-- SELECT 1", "FROM t"]));
    }

    [Fact]
    public void BlankLinesOnly() =>
        Assert.Equal(["", "  "], SqlCommenter.Toggle(["", "  "]));
}

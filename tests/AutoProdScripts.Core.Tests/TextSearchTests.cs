using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Tests;

public sealed class TextSearchTests
{
    private const string Text = "SELECT Id, id2, @Id\r\nFROM dbo.Users -- пользователи\r\nWHERE ID = 1";

    private static int[] At(TextSearchQuery query, string text = Text) =>
        TextSearch.Create(query, out _)!.FindAll(text).Select(m => m.Index).ToArray();

    [Fact]
    public void IgnoresCaseByDefault()
    {
        Assert.Equal(4, At(new("id")).Length);
        Assert.Single(At(new("id", MatchCase: true)));
        Assert.Single(At(new("ПОЛЬЗОВАТЕЛИ")));
    }

    [Fact]
    public void WholeWordSkipsLongerNames()
    {
        Assert.Equal(3, At(new("id", WholeWord: true)).Length);
        Assert.Single(At(new("dbo.Users", WholeWord: true)));
    }

    [Fact]
    public void PlainTextIsNotARegex()
    {
        Assert.Single(At(new("dbo.U")));
        Assert.Empty(At(new("d.o")));
        Assert.Single(At(new("d.o", UseRegex: true)));
    }

    [Fact]
    public void RegexWorksByLinesWithWindowsLineEnds()
    {
        Assert.Single(At(new("@Id$", UseRegex: true)));
        Assert.Equal(3, At(new(@"^\w+", UseRegex: true)).Length);
        // «$» внутри скобок и после «\» — обычный знак.
        Assert.Equal([1], At(new(@"[$]", UseRegex: true), "a$b"));
        Assert.Equal([1], At(new(@"\$", UseRegex: true), "a$b"));
        Assert.Empty(At(new("^", UseRegex: true)));
    }

    [Fact]
    public void BadExpressionAndEmptyText()
    {
        Assert.Null(TextSearch.Create(new("(", UseRegex: true), out var error));
        Assert.NotNull(error);
        Assert.Null(TextSearch.Create(new(""), out error));
        Assert.Null(error);
    }

    [Fact]
    public void LimitedToRange()
    {
        var search = TextSearch.Create(new("ab"), out _)!;
        // Участок 1..6: первое совпадение начинается раньше, третье — позже.
        Assert.Equal([3], search.FindAll("ab ab ab", 1, 5).Select(m => m.Index).ToArray());
        Assert.Empty(search.FindAll("ab ab ab", 1, 3));
    }

    [Fact]
    public void ReplacementUsesGroupsOnlyForRegex()
    {
        var regex = TextSearch.Create(new(@"(\w+)\.Users", UseRegex: true), out _)!;
        Assert.Equal("audit.dbo", regex.Replacement(regex.FindAll(Text)[0], "audit.$1"));
        var plain = TextSearch.Create(new("Users"), out _)!;
        Assert.Equal("$1", plain.Replacement(plain.FindAll(Text)[0], "$1"));
    }

    [Fact]
    public void NextAndPreviousWrapAround()
    {
        var matches = TextSearch.Create(new("a"), out _)!.FindAll("a.a.a");
        Assert.Equal(1, TextSearch.Next(matches, 1));
        Assert.Equal(0, TextSearch.Next(matches, 5));
        Assert.Equal(0, TextSearch.Previous(matches, 2));
        Assert.Equal(2, TextSearch.Previous(matches, 0));
        Assert.Equal(-1, TextSearch.Next([], 0));
        Assert.Equal(-1, TextSearch.Previous([], 0));
    }
}

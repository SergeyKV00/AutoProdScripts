using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public sealed class CellContentTests
{
    private static string Json(string text)
    {
        var view = CellContent.Format(text, CellContentKind.Json);
        Assert.Null(view.Error);
        return view.Text.Replace("\r\n", "\n");
    }

    private static string Xml(string text)
    {
        var view = CellContent.Format(text, CellContentKind.Xml);
        Assert.Null(view.Error);
        return view.Text.Replace("\r\n", "\n");
    }

    [Theory]
    [InlineData("{\"a\":1}", CellContentKind.Json)]
    [InlineData(" \r\n[1]", CellContentKind.Json)]
    [InlineData("\uFEFF<a/>", CellContentKind.Xml)]
    [InlineData("текст", null)]
    [InlineData("123", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void GuessesByFirstCharacter(string? text, CellContentKind? expected) =>
        Assert.Equal(expected, CellContent.Guess(text));

    [Fact]
    public void JsonIsIndented() =>
        Assert.Equal("{\n  \"a\": 1,\n  \"b\": [\n    true,\n    null\n  ],\n  \"c\": {},\n  \"d\": []\n}",
            Json("{\"a\":1,\"b\":[true , null],\"c\":{ },\"d\":[\n]}"));

    [Fact]
    public void IndentedJsonStaysTheSame()
    {
        var once = Json("{\"a\":[{\"b\":1}]}");
        Assert.Equal(once, Json(once));
    }

    [Theory]
    [InlineData("1.10")]
    [InlineData("12345678901234567890123")]
    [InlineData("1E400")]
    [InlineData("\"Иван 😀 {[,:]} \\\" \\\\\"")]
    [InlineData("\"\\u0410 <b>&\"")]
    public void JsonValuesAreNotChanged(string value) =>
        Assert.Equal($"[\n  {value}\n]", Json($"[{value}]"));

    [Fact]
    public void RepeatedJsonNamesAreKept() =>
        Assert.Equal("{\n  \"a\": 1,\n  \"a\": 2\n}", Json("{\"a\":1,\"a\":2}"));

    [Fact]
    public void DeepJsonIsFormatted() =>
        Assert.Contains("1", Json(new string('[', 500) + "1" + new string(']', 500)));

    [Theory]
    [InlineData("{\"a\":x}", "строке 1, позиция 6")]
    [InlineData("{\"имя\":x}", "строке 1, позиция 8")]
    [InlineData("{\n\"a\":1,\n\"b\":x}", "строке 3, позиция 5")]
    [InlineData("{\"a\":", "строке 1, позиция 6")]
    public void BrokenJsonIsShownAsIsWithPlace(string text, string place)
    {
        var view = CellContent.Format(text, CellContentKind.Json);

        Assert.Equal(text, view.Text);
        Assert.Contains(place, view.Error);
    }

    [Fact]
    public void DamagedCharactersDoNotThrow()
    {
        Assert.NotNull(CellContent.Format("[\"\uD83D\"]", CellContentKind.Json).Error);
        Assert.NotNull(CellContent.Format("<a>\uD83D</a>", CellContentKind.Xml).Error);
    }

    [Fact]
    public void XmlIsIndented() =>
        Assert.Equal("<a x=\"1\">\n  <b>Иван &lt; Пётр</b>\n  <c />\n</a>",
            Xml("<a x=\"1\"><b>Иван &lt; Пётр</b>  <c/></a>"));

    [Fact]
    public void XmlFragmentWithSeveralRoots() =>
        Assert.Equal("<row id=\"1\" />\n<row id=\"2\" />", Xml("<row id=\"1\"/><row id=\"2\"/>"));

    [Fact]
    public void XmlDeclarationIsKept() =>
        Assert.Equal("<?xml version=\"1.0\" encoding=\"windows-1251\"?>\n<a>\n  <b />\n</a>",
            Xml("<?xml version=\"1.0\" encoding=\"windows-1251\"?><a><b/></a>"));

    [Fact]
    public void XmlCommentsCDataAndMixedTextAreKept() =>
        Assert.Equal("<a>\n  <!--x-->\n  <b><![CDATA[1 < 2]]></b>\n  <p>до <i>тут</i> после</p>\n</a>",
            Xml("<a><!--x--><b><![CDATA[1 < 2]]></b><p>до <i>тут</i> после</p></a>"));

    [Theory]
    [InlineData("<a><b></a>")]
    [InlineData("<a>")]
    [InlineData("<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><a>&x;</a>")]
    public void BrokenXmlAndDtdAreShownAsIs(string text)
    {
        var view = CellContent.Format(text, CellContentKind.Xml);

        Assert.Equal(text, view.Text);
        Assert.Contains("строке 1", view.Error);
    }

    [Fact]
    public void OnlyTextCellsHaveContent()
    {
        var set = new QueryResultSet(["a", "b", "c"], [new object?[] { "{}", 1, null }], false);

        Assert.Equal("{}", CellContent.TextOf(set, 0, 0));
        Assert.Null(CellContent.TextOf(set, 0, 1));
        Assert.Null(CellContent.TextOf(set, 0, 2));
    }

    [Theory]
    [InlineData("JSON_F52E2B61-18A1-11d1-B105-00805F49916B")]
    [InlineData("XML_F52E2B61-18A1-11d1-B105-00805F49916B")]
    public void ForJsonAndForXmlAreJoined(string column)
    {
        var rows = new[] { new object?[] { "[1," }, new object?[] { "2]" } };

        Assert.Equal("[1,2]", CellContent.TextOf(new QueryResultSet([column], rows, false), 1, 0));
        Assert.Equal("2]", CellContent.TextOf(new QueryResultSet(["обычная"], rows, false), 1, 0));
        // По регионам в одной таблице лежат ответы разных баз: склеивать нельзя.
        Assert.Equal("2]", CellContent.TextOf(new QueryResultSet([column], rows, false, RowGroups: ["А", "Б"]), 1, 0));
    }
}

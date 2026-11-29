using System.IO.Compression;
using System.Xml.Linq;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public sealed class ExcelWriterTests
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static QueryResultSet Set(string[] columns, params object?[][] rows) => new(columns, rows, false);

    private static (Dictionary<string, XDocument> Parts, int Cut) Write(
        IReadOnlyList<ExcelSheet> sheets, int rowsPerSheet = ExcelWriter.MaxRowsPerSheet)
    {
        var stream = new MemoryStream();
        var cut = ExcelWriter.Write(stream, sheets, rowsPerSheet);
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        return (zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var part = e.Open();
            return XDocument.Load(part, LoadOptions.PreserveWhitespace);
        }), cut);
    }

    private static List<List<string?>> Cells(XDocument sheet) =>
        sheet.Descendants(Main + "row")
            .Select(r => r.Elements(Main + "c").Select(c => c.Element(Main + "is")?.Value).ToList())
            .ToList();

    private static List<string> Names(Dictionary<string, XDocument> parts) =>
        parts["xl/workbook.xml"].Descendants(Main + "sheet").Select(s => s.Attribute("name")!.Value).ToList();

    [Fact]
    public void EveryValueIsTextExactlyAsInData()
    {
        var set = Set(["a", "b", "c", "d", "e", "f", "g"],
            ["00123", "=1+1", "12345678901234567890", 1.50m, true, new byte[] { 0, 255 }, "  с пробелами  "]);

        var sheet = Write([new ExcelSheet("Результат 1", set)]).Parts["xl/worksheets/sheet1.xml"];

        Assert.Equal(
            ["00123", "=1+1", "12345678901234567890", "1.50", "1", "0x00FF", "  с пробелами  "],
            Cells(sheet)[1]);
        Assert.All(sheet.Descendants(Main + "c"), c => Assert.Equal("inlineStr", c.Attribute("t")!.Value));
        Assert.Empty(sheet.Descendants(Main + "f"));
        Assert.Empty(sheet.Descendants(Main + "v"));
    }

    [Fact]
    public void NullIsTextAndDiffersFromEmptyString()
    {
        var sheet = Write([new ExcelSheet("x", Set(["a", "b", "c"], [null, "", DBNull.Value]))]).Parts["xl/worksheets/sheet1.xml"];

        Assert.Equal(["NULL", "", "NULL"], Cells(sheet)[1]);
    }

    [Fact]
    public void DatesKeepPrecision()
    {
        var date = new DateTime(2026, 1, 2, 3, 4, 5, 6);
        var sheet = Write([new ExcelSheet("x", Set(["a", "b"], [date, date.AddTicks(7)]))]).Parts["xl/worksheets/sheet1.xml"];

        Assert.Equal(["2026-01-02 03:04:05.006", "2026-01-02 03:04:05.0060007"], Cells(sheet)[1]);
    }

    [Fact]
    public void CharactersForbiddenInXmlAreEncoded()
    {
        var sheet = Write([new ExcelSheet("x", Set(["a", "b", "c", "d"], ["a\u0001b", "1\r\n2", "_x0041_", "ok 😀"]))])
            .Parts["xl/worksheets/sheet1.xml"];

        Assert.Equal(["a_x0001_b", "1_x000D_\n2", "_x005F_x0041_", "ok 😀"], Cells(sheet)[1]);
    }

    [Fact]
    public void TooLongValueIsCutAndCounted()
    {
        var (parts, cut) = Write([new ExcelSheet("x", Set(["a"], [new string('я', ExcelWriter.MaxCellLength + 1)]))]);

        Assert.Equal(1, cut);
        Assert.Equal(ExcelWriter.MaxCellLength, Cells(parts["xl/worksheets/sheet1.xml"])[1][0]!.Length);
    }

    [Fact]
    public void SheetNamesAreValidAndUnique()
    {
        var set = Set(["a"]);
        var longName = new string('д', 40);

        var names = Names(Write([
            new ExcelSheet("Набор 1: KZ/AST [x]", set),
            new ExcelSheet(longName, set),
            new ExcelSheet(longName, set),
            new ExcelSheet("''", set)
        ]).Parts);

        Assert.Equal("Набор 1  KZ AST  x", names[0]);
        Assert.Equal(new string('д', 31), names[1]);
        Assert.Equal(new string('д', 27) + " (2)", names[2]);
        Assert.Equal("Лист", names[3]);
    }

    [Fact]
    public void OnlyChosenColumnsAreWrittenInChosenOrder()
    {
        var sheet = Write([new ExcelSheet("x", Set(["a", "b", "c"], [1, 2, 3]), [2, 0])])
            .Parts["xl/worksheets/sheet1.xml"];

        Assert.Equal([["c", "a"], ["3", "1"]], Cells(sheet));
    }

    [Fact]
    public void DefaultSheetNamesAreValidUniqueAndAvoidReserved()
    {
        var names = ExcelWriter.DefaultSheetNames(["Внимание", "a/b", "a:b"], "Внимание");

        Assert.Equal(["Внимание (2)", "a b", "a b (2)"], names);
        Assert.All(names, n => Assert.Null(ExcelWriter.SheetNameError(n)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("[a]")]
    [InlineData("'a")]
    [InlineData("history")]
    [InlineData("12345678901234567890123456789012")]
    public void BadSheetNameIsExplained(string name) => Assert.NotNull(ExcelWriter.SheetNameError(name));

    [Fact]
    public void RowsBeyondSheetLimitGoToNextSheetWithHeader()
    {
        var parts = Write([new ExcelSheet("x", Set(["a"], [1], [2], [3]))], rowsPerSheet: 2).Parts;

        Assert.Equal(["x", "x (2)"], Names(parts));
        Assert.Equal(["a", "3"], Cells(parts["xl/worksheets/sheet2.xml"]).Select(r => r[0]));
    }
}

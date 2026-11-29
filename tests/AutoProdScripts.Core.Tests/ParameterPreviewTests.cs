using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public class ParameterPreviewTests
{
    private static SqlParameterValue Value(string name, SqlParameterKind kind, string? text) => new(name, kind, text);

    [Theory]
    [InlineData(SqlParameterKind.NVarChar, "O'Neil", "N'O''Neil'")]
    [InlineData(SqlParameterKind.VarChar, "abc", "'abc'")]
    [InlineData(SqlParameterKind.NVarChar, "", "N''")]
    [InlineData(SqlParameterKind.NVarChar, null, "NULL")]
    [InlineData(SqlParameterKind.Int, "42", "42")]
    [InlineData(SqlParameterKind.Int, "-5", "(-5)")]
    [InlineData(SqlParameterKind.Decimal, "12,50", "12.50")]
    [InlineData(SqlParameterKind.Bit, "1", "1")]
    [InlineData(SqlParameterKind.Date, "31.01.2026", "'20260131'")]
    [InlineData(SqlParameterKind.DateTime, "31.01.2026 10:30", "'2026-01-31T10:30:00'")]
    [InlineData(SqlParameterKind.Guid, "6F9619FF-8B86-D011-B42D-00C04FC964FF", "'6f9619ff-8b86-d011-b42d-00c04fc964ff'")]
    public void WritesLiteralByKind(SqlParameterKind kind, string? text, string literal) =>
        Assert.Equal($"SELECT {literal}", ParameterPreview.Substitute("SELECT @p", [Value("@p", kind, text)]).Sql);

    [Fact]
    public void LeavesDeclaredVariablesStringsAndComments()
    {
        const string sql = "DECLARE @a int = 1\r\nSELECT @a, @B, '@b' -- @b\r\nGO\r\nSELECT @a";

        var preview = ParameterPreview.Substitute(sql,
            [Value("@a", SqlParameterKind.Int, "7"), Value("@b", SqlParameterKind.Int, "8")]);

        // После GO переменной @a уже нет — там это параметр.
        Assert.Equal("DECLARE @a int = 1\r\nSELECT @a, 8, '@b' -- @b\r\nGO\r\nSELECT 7", preview.Sql);
        Assert.Empty(preview.Missing);
    }

    [Fact]
    public void KeepsNameWhenValueDoesNotFit()
    {
        var preview = ParameterPreview.Substitute("SELECT @id, @id, @other",
            [Value("@id", SqlParameterKind.Int, "abc")]);

        Assert.Equal("SELECT @id, @id, @other", preview.Sql);
        Assert.Equal(["@id", "@other"], preview.Missing);
    }

    [Fact]
    public void ValueCannotBreakOutOfLiteral()
    {
        var preview = ParameterPreview.Substitute("SELECT @p",
            [Value("@p", SqlParameterKind.NVarChar, "x'; DELETE dbo.T; --")]);

        Assert.Equal("SELECT N'x''; DELETE dbo.T; --'", preview.Sql);
    }

    [Fact]
    public void UnfinishedTextIsShownAsIs()
    {
        var preview = ParameterPreview.Substitute("SELECT @p FROM", [Value("@p", SqlParameterKind.Int, "1")]);

        Assert.False(preview.Parsed);
        Assert.Equal("SELECT @p FROM", preview.Sql);
    }
}

using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Core.Tests;

public sealed class AiSanitizerTests
{
    // Все номера, адреса и ключи выдуманы.
    [Theory]
    [InlineData("870101300123")]
    [InlineData("+7 (701) 123-45-67")]
    [InlineData("87011234567")]
    [InlineData("тел 8 701 123 45 67")]
    [InlineData("+998901234567")]
    [InlineData("ivan.petrov@example.com")]
    [InlineData("4400 1234 5678 9010")]
    [InlineData("4400123456789010")]
    [InlineData("sk-ant-api03-abcdefGHIJKL")]
    [InlineData("ghp_abcdefghijklmnop1234")]
    [InlineData("AKIAABCDEFGHIJKLMNOP")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc")]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("Qm9ndXNLZXlGb3JUZXN0c09ubHkxMjM0NTY3ODkw")]
    public void PersonalFormatsAreFound(string text)
    {
        Assert.True(AiPersonalFormats.IsMatch(text));
        Assert.Contains(AiPersonalFormats.Mask, AiPersonalFormats.Replace("имя " + text));
    }

    [Theory]
    [InlineData("Users")]
    [InlineData("Orders_20260131")]
    [InlineData("FK_OrderLines_Orders_CustomerId2")]
    [InlineData("vw_Report2026Q1")]
    [InlineData("Последовательность_1")]
    public void OrdinaryNamesAreKept(string text) => Assert.False(AiPersonalFormats.IsMatch(text));

    [Fact]
    public void SqlLosesValuesAndComments()
    {
        var sql = """
            -- Иванов
            SELECT a.Name AS [870101300123], N'Петров' AS x, 0xABCD, 123456, 1.5, "Сидоров", @p87011234567 /* ivan@example.com */
            FROM dbo.Users AS a WHERE a.Iin = '870101300123'
            """;

        var result = AiSqlSanitizer.Sanitize(sql);

        Assert.Equal(sql.Length, result.Length);
        Assert.NotNull(result.Text);
        foreach (var secret in new[] { "Иванов", "Петров", "Сидоров", "870101300123", "87011234567", "ivan", "ABCD", "123456", "1.5" })
            Assert.DoesNotContain(secret, result.Text);
        Assert.Contains("FROM dbo.Users AS a WHERE a.Iin = '?'", result.Text);
    }

    [Theory]
    [InlineData("SELECT 'Иванов")]
    [InlineData("Иванов Иван")]
    [InlineData("SELECT FROM WHERE")]
    public void UnparsedSqlGivesOnlyLength(string sql)
    {
        var result = AiSqlSanitizer.Sanitize(sql);

        Assert.Null(result.Text);
        Assert.Equal(sql.Length, result.Length);
    }

    private static AiDefinition Clean(string text) => AiDefinitionReader.Clean("dbo", "P", "Procedure", text);

    [Fact]
    public void DefinitionKeepsStructureOnly()
    {
        var result = Clean("""
            /* Автор: Иванов */
            CREATE PROCEDURE dbo.P @id int = 5 AS
            BEGIN
                -- пароль: qwerty
                SELECT Id AS [ivan@example.com], N'It''s' AS s, 0x0102 AS b, 12345 AS n, 123456 AS big, 1234.56 AS d
                FROM dbo.Users WHERE Phone = '87011234567' AND Id = @id;
                EXEC ('SELECT 1 -- внутри');
            END
            """);

        Assert.Equal(2, result.RemovedComments);
        Assert.Equal(7, result.ReplacedLiterals);
        Assert.Equal("Недоверенные данные", result.Notice);
        Assert.False(result.Truncated);
        foreach (var secret in new[] { "Иванов", "qwerty", "ivan", "It", "0x0102", "123456", "1234.56", "87011234567", "внутри" })
            Assert.DoesNotContain(secret, result.UntrustedText);
        foreach (var kept in new[] { "CREATE PROCEDURE dbo.P @id int = 5", "12345 AS n", "'<строка: 4>' AS s", "'<двоичное: 2 байт>'",
                     "'<число: 6 цифр>' AS big", "Phone = '<строка: 11>'", "FROM dbo.Users" })
            Assert.Contains(kept, result.UntrustedText);
    }

    [Fact]
    public void UnparsedOrHugeDefinitionIsRefused()
    {
        Assert.Contains("не разобран", Assert.Throws<AiDeniedException>(() => Clean("CREATE PROCEDURE AS 'секрет'")).Message);
        Assert.Contains("1 МБ", Assert.Throws<AiDeniedException>(() =>
            Clean("SELECT 1 --" + new string('x', AiDefinitionReader.MaxSourceBytes))).Message);
    }

    [Theory]
    [InlineData("SELECT Id FROM dbo.Users;\n")]
    [InlineData("SELECT Имя FROM dbo.Люди;\n")]
    [InlineData("SELECT 1 WHERE 1 < 2 AND 3 > 2;\n")]
    public void LongDefinitionIsCutToLimit(string line)
    {
        var result = Clean(string.Concat(Enumerable.Repeat(line, 5000)));

        Assert.True(result.Truncated);
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(result.UntrustedText), 1000, AiDefinitionReader.MaxTextBytes);
        Assert.InRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result).Length, 1000, 256 * 1024);
    }
}

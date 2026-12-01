using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Tests;

public sealed class SqlSyntaxTests
{
    /// <summary>Подчёркнутый текст первой ошибки.</summary>
    private static string Marked(string sql)
    {
        var error = SqlSyntax.Check(sql)[0];
        var line = sql.Split('\n')[error.Line - 1].TrimEnd('\r');
        return line.Substring(error.Column - 1, error.Length);
    }

    [Theory]
    [InlineData("SELECT * FORM t", "FORM")]
    // Частые ошибки отмечаются там, где причина, а не там, где споткнулся парсер.
    [InlineData("SELECT Id, Name\r\nFORM dbo.Users\r\nWHERE Id = 1", "FORM")]
    [InlineData("SELECT a FROM t GROUP BY a\r\nWHERE b = 1", "WHERE")]
    [InlineData("SELECT a FROM t ORDER BY a GROUP BY a", "GROUP")]
    [InlineData("SELECT a FROM t\r\nLIMIT 10", "LIMIT")]
    [InlineData("SELECT * FROM A a\r\nJOIN UserDictionaries ud.ID = a.Id", "ud")]
    [InlineData("SELECT ISNULL(a, 'x')) AS a\r\nFROM t", ")")]
    [InlineData("SELECT * FROM t WHERE a IN (1, 2,)", ",")]
    [InlineData("SELECT a FROM t WHERE (a = 1", "(")]
    [InlineData("SELCET a FROM t", "SELCET")]
    [InlineData("SELECT a,\r\nFROM t", ",")]
    [InlineData("SELECT 1)", ")")]
    [InlineData("UPDATE t a = 1", "a")]
    [InlineData("SELECT * FROM t WHERE select = 1", "select")]
    [InlineData("SELECT * FROM t\r\nWHERE a IN ()", "(")]
    // Неожиданный конец — подчёркивается последнее набранное.
    [InlineData("SELECT * FROM", "FROM")]
    [InlineData("SELECT * FROM t WHERE a = \r\n\r\n", "=")]
    // Незакрытое — от начала до конца строки.
    [InlineData("SELECT 'abc\r\nFROM t", "'abc")]
    [InlineData("SELECT [a FROM t", "[a FROM t")]
    [InlineData("SELECT 1 /* x\r\ny", "/* x")]
    // Опечатка в первом слове пакета.
    [InlineData("SELEC 1", "SELEC")]
    [InlineData("SELECT 1\r\nGO\r\n  SELEC 2", "SELEC")]
    public void MarksTheMistake(string sql, string expected) => Assert.Equal(expected, Marked(sql));

    [Theory]
    [InlineData("")]
    [InlineData("  \r\n")]
    [InlineData("SELECT * FROM t WHERE a = @a")]
    [InlineData("EXEC dbo.Proc1")]
    [InlineData("EXECUTE dbo.Proc1")]
    [InlineData("DELETE dbo.T --? #Один#")]
    public void ValidTextHasNoMarks(string sql) => Assert.Empty(SqlSyntax.Check(sql));

    [Fact]
    public void EveryBrokenQueryIsMarkedOnce()
    {
        const string script =
            "SELECT\r\n    Id,\r\n    LastName, -- лишняя запятая\r\nFROM Employees\r\nWHERE DepartmentID = 5;\r\n\r\n"
            + "SELECT DepartmentID, COUNT(*) AS EmpCount\r\nFROM Employees\r\nGROUP BY DepartmentID\r\nWHERE IsActive = 1;\r\n\r\n"
            + "SELECT FirstName\r\nFROM Employees\r\nLIMIT 10;\r\n\r\n"
            + "SELECT * FROM DictionaryItems di\r\nJOIN UserDictionaries ud.ID = di.DictionaryId\r\n\r\n"
            + "SELECT\r\n    Id,\r\n    ISNULL(MiddleName, 'Нет')) AS MiddleName\r\nFROM Employees;\r\n\r\n"
            + "SELECT Id FROM Employees";

        var errors = SqlSyntax.Check(script);

        Assert.Equal([3, 10, 14, 17, 21], errors.Select(e => e.Line));
        Assert.Contains("запятая", errors[0].Message);
        Assert.Contains("раньше", errors[1].Message);
        Assert.Contains("LIMIT", errors[2].Message);
        Assert.Contains("ON", errors[3].Message);
        Assert.Contains("скобка", errors[4].Message);
    }

    [Theory]
    // Пустые строки внутри верного кода после ошибки не должны давать новых ошибок.
    [InlineData("SELECT )\r\n\r\nBEGIN\r\n\r\n    SELECT 1\r\n\r\n    SELECT 2\r\nEND")]
    [InlineData("SELECT )\r\n\r\nSELECT 1\r\nUNION ALL\r\n\r\nSELECT 2")]
    [InlineData("SELECT )\r\n\r\nUPDATE t\r\n\r\nSET a = CASE\r\n\r\nWHEN 1 = 1 THEN 2 END")]
    [InlineData("SELECT )\r\nGO\r\nSELECT 1")]
    public void CorrectCodeAfterAMistakeStaysClean(string sql) => Assert.Single(SqlSyntax.Check(sql));

    [Fact]
    public void LineNumbersSurviveBatches()
    {
        var error = SqlSyntax.Check("SELECT 1\r\nGO\r\nSELECT 2\r\nGO\r\nSELECT )")[0];

        // Лишняя скобка отмечена там, где стоит.
        Assert.Equal((5, 8), (error.Line, error.Column));
    }

    /// <summary>Редактор проверяет текст на каждой паузе в наборе: любой обрывок не должен ронять разбор.</summary>
    [Fact]
    public void AnyUnfinishedTextIsSafe()
    {
        const string script =
            "USE db;\r\nGO\r\nSELECT a, (SELECT 1) AS [x y], 'стр' -- к\r\nFROM dbo.T t JOIN U u ON u.id = t.id\r\n\r\n"
            + "BEGIN\r\n  UPDATE T SET a = CASE WHEN 1 = 1 THEN @b END WHERE id IN (1, 2) /* к */\r\nEND;\r\n"
            + "SELECT \"q\" FROM T GROUP BY a HAVING COUNT(*) > 1 ORDER BY a LIMIT 1,)";

        for (var i = 0; i <= script.Length; i++)
        {
            foreach (var text in new[] { script[..i], script[i..], script.Remove(Math.Min(i, script.Length - 1), 1) })
            {
                var lines = text.Split('\n').Length;
                Assert.All(SqlSyntax.Check(text), e => Assert.True(e.Line >= 1 && e.Line <= lines && e.Column >= 1 && e.Length >= 1));
                _ = ReadOnlyValidator.Analyze(text);
            }
        }
    }

    [Fact]
    public void MessageIsOneShortLine()
    {
        var message = SqlSyntax.Check("SELECT '" + string.Concat(Enumerable.Repeat("abc\r\n", 200)))[0].Message;

        Assert.DoesNotContain('\n', message);
        Assert.True(message.Length <= 201);
    }
}

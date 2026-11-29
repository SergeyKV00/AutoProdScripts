using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Tests;

public sealed class ConditionalFragmentsTests
{
    private const string Filters = """
        SELECT p.Id
        FROM dbo.Patient AS p
        WHERE 1 = 1
          AND p.Iin = @iin            --?
          AND p.BirthDate >= @from    --? с даты
          AND p.MoId = @mo
        """;

    [Fact]
    public void LineMarkerMakesParameterOptional()
    {
        var layout = ConditionalFragments.Find(Filters);
        Assert.True(layout.IsValid);
        Assert.True(layout.IsOptional("@iin"));
        Assert.True(layout.IsOptional("@FROM"));
        Assert.False(layout.IsOptional("@mo"));
    }

    [Fact]
    public void DisabledLineIsBlankedAndLineCountKept()
    {
        var sql = ConditionalFragments.Apply(Filters, ["@iin"]);
        var lines = sql.Split('\n');
        Assert.Equal(Filters.Split('\n').Length, lines.Length);
        Assert.Equal(string.Empty, lines[3].TrimEnd('\r'));
        Assert.DoesNotContain("@iin", sql);
        Assert.Contains("@from", sql);

        var analysis = ReadOnlyValidator.Analyze(sql);
        Assert.True(analysis.IsAllowed);
        Assert.Equal(["@from", "@mo"], analysis.Parameters);
    }

    [Fact]
    public void NothingDisabledKeepsText()
    {
        Assert.Same(Filters, ConditionalFragments.Find(Filters).Apply(Filters, []));
        // Обязательный параметр выключить нельзя: просьба игнорируется.
        Assert.Equal(Filters, ConditionalFragments.Apply(Filters, ["@mo"]));
    }

    [Fact]
    public void KeepsCrLf()
    {
        var sql = "SELECT 1\r\nWHERE @a = 1 --?\r\nAND 2 = 2";
        Assert.Equal("SELECT 1\r\n\r\nAND 2 = 2", ConditionalFragments.Apply(sql, ["@a"]));
    }

    [Fact]
    public void BlockRemovesAllItsLines()
    {
        const string sql = """
            SELECT 1
            --?{ период
            WHERE d >= @from
              AND d < @to
            --?}
            """;
        var layout = ConditionalFragments.Find(sql);
        Assert.True(layout.IsValid);
        var part = Assert.Single(layout.Parts);
        Assert.Equal((2, 5), (part.FirstLine, part.LastLine));
        Assert.Equal("SELECT 1\n\n\n\n", ConditionalFragments.Apply(sql, ["@to"]).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void LineInsideBlockBelongsToItself()
    {
        const string sql = """
            SELECT 1
            WHERE 1 = 1
            --?{
              AND d >= @from
              AND kind = @kind --?
            --?}
            """;
        var layout = ConditionalFragments.Find(sql);
        Assert.True(layout.IsValid);

        // Выключили @kind — пропадает только его строка, блок с @from остаётся.
        var withoutKind = ConditionalFragments.Apply(sql, ["@kind"]);
        Assert.Contains("@from", withoutKind);
        Assert.DoesNotContain("@kind", withoutKind);

        var withoutFrom = ConditionalFragments.Apply(sql, ["@from"]);
        Assert.DoesNotContain("@from", withoutFrom);
        Assert.DoesNotContain("@kind", withoutFrom);
    }

    [Fact]
    public void ParameterUsedOutsideIsRequired()
    {
        const string sql = """
            SELECT @a AS a
            WHERE x = @a --?
            """;
        var layout = ConditionalFragments.Find(sql);
        Assert.False(layout.IsOptional("@a"));
        Assert.Equal(sql, layout.Apply(sql, ["@a"]));
    }

    [Fact]
    public void MarkersInLiteralsAndBlockCommentsDoNotCount()
    {
        const string sql = """
            SELECT '--?' AS a, @a AS b
            /* WHERE x = @b --? */
            """;
        var layout = ConditionalFragments.Find(sql);
        Assert.True(layout.IsValid);
        Assert.Empty(layout.Parts);
        Assert.Empty(layout.Optional);
    }

    [Fact]
    public void OrdinaryCommentIsNotMarker()
    {
        var layout = ConditionalFragments.Find("SELECT @a -- ? обычный комментарий");
        Assert.Empty(layout.Parts);
    }

    [Theory]
    [InlineData("SELECT 1\n--?{\nWHERE x = @a", "не закрыта")]
    [InlineData("SELECT 1\nWHERE x = @a\n--?}", "без открывающей")]
    [InlineData("SELECT 1 --?", "нет параметра")]
    [InlineData("SELECT @a\n--?", "строке без кода")]
    [InlineData("SELECT 1\n--?{\nWHERE 1 = 1\n--?}", "нет своих параметров")]
    public void BadMarkupIsReported(string sql, string message)
    {
        var layout = ConditionalFragments.Find(sql);
        Assert.False(layout.IsValid);
        Assert.Contains(layout.Errors, e => e.Message.Contains(message));
        Assert.Throws<InvalidOperationException>(() => layout.Apply(sql, ["@a"]));
    }

    [Fact]
    public void RemovalCanBreakScriptAndValidatorCatchesIt()
    {
        const string sql = """
            SELECT * FROM dbo.T WHERE
              x = @a --?
            """;
        Assert.True(ReadOnlyValidator.Analyze(sql).IsAllowed);
        Assert.False(ReadOnlyValidator.Analyze(ConditionalFragments.Apply(sql, ["@a"])).IsAllowed);
    }

    [Fact]
    public void RemovalNeverAddsText()
    {
        // Что бы ни вырезали, в результате нет ничего, чего не было в исходном тексте построчно.
        const string sql = """
            SELECT 'x' AS a --?{ @a
            , @a AS b
            --?}
            ; SELECT @b AS c --?
            """;
        var original = sql.ReplaceLineEndings("\n").Split('\n');
        foreach (var off in new[] { new[] { "@a" }, ["@b"], ["@a", "@b"] })
        {
            var lines = ConditionalFragments.Apply(sql, off).ReplaceLineEndings("\n").Split('\n');
            Assert.Equal(original.Length, lines.Length);
            Assert.All(lines.Zip(original), x => Assert.True(x.First.Length == 0 || x.First == x.Second));
        }
    }
    private const string WithSwitch = """
        SELECT * FROM dbo.DictionaryItems
        WHERE 1 = 1
            AND Deleted IS NOT NULL --? #IsDelete#
            AND Weight > @Weight --?
        """;

    [Fact]
    public void SwitchWithoutValueControlsItsLine()
    {
        var layout = ConditionalFragments.Find(WithSwitch);
        Assert.True(layout.IsValid, string.Join("; ", layout.Errors));
        Assert.Equal(["#IsDelete#"], layout.Switches);
        Assert.True(layout.IsOptional("#isdelete#"));
        Assert.True(layout.IsOptional("@Weight"));
        Assert.Equal(["@Weight", "#IsDelete#"], ConditionalFragments.WithSwitches(ReadOnlyValidator.Analyze(WithSwitch).Parameters, layout));

        var off = layout.Apply(WithSwitch, ["#IsDelete#"]);
        Assert.DoesNotContain("Deleted", off);
        Assert.Contains("@Weight", off);
        Assert.Equal(WithSwitch.Split('\n').Length, off.Split('\n').Length);
        Assert.True(ReadOnlyValidator.Analyze(off).IsAllowed);

        // Включённый переключатель текст не меняет.
        Assert.Equal(WithSwitch, layout.Apply(WithSwitch, []));
    }

    [Fact]
    public void SwitchOnBlockAndOnLineWithParameter()
    {
        const string sql = """
            SELECT 1
            WHERE 1 = 1
            --?{ #Extra#
              AND a = 1
              AND b = 2
            --?}
              AND c = @c --? #Strict#
            """;
        var layout = ConditionalFragments.Find(sql);
        Assert.True(layout.IsValid, string.Join("; ", layout.Errors));
        Assert.Equal(["#Extra#", "#Strict#"], layout.Switches);

        var noExtra = layout.Apply(sql, ["#Extra#"]);
        Assert.DoesNotContain("a = 1", noExtra);
        Assert.DoesNotContain("b = 2", noExtra);
        Assert.Contains("@c", noExtra);

        // Строка зависит и от параметра, и от переключателя: выключен любой — строки нет.
        Assert.DoesNotContain("@c", layout.Apply(sql, ["#Strict#"]));
        Assert.DoesNotContain("@c", layout.Apply(sql, ["@c"]));
    }

    [Fact]
    public void SwitchInsideLiteralOrPlainCommentIsIgnored()
    {
        var layout = ConditionalFragments.Find("SELECT '--? #A#' AS x\n-- ? #B#\nSELECT 2");
        Assert.True(layout.IsValid);
        Assert.Empty(layout.Switches);
    }

    [Fact]
    public void BrokenSwitchNameIsAnError()
    {
        var layout = ConditionalFragments.Find("SELECT 1\nWHERE x = 1 --? #Is Delete#");
        Assert.False(layout.IsValid);
        Assert.Contains("#Имя#", layout.Errors[0].ToString());
    }

    [Fact]
    public void PreviewRemovesDisabledLinesCompletely()
    {
        const string sql = "SELECT * FROM t\r\nWHERE 1 = 1\r\n\r\n  --?{\r\n  AND a = @a\r\n  --?}\r\n  AND b = @b --?\r\nORDER BY 1";
        var layout = ConditionalFragments.Find(sql);

        Assert.Equal("SELECT * FROM t\r\nWHERE 1 = 1\r\n\r\n  AND b = @b --?\r\nORDER BY 1", layout.Preview(sql, ["@a"]));
        Assert.Equal("SELECT * FROM t\r\nWHERE 1 = 1\r\n\r\nORDER BY 1", layout.Preview(sql, ["@a", "@b"]));
        Assert.Equal(sql, layout.Preview(sql, []));
    }

    [Theory]
    [InlineData("SELECT 1 WHERE a = @a --?", "SELECT 1 WHERE a = @a")]
    [InlineData("WHERE 1 = 1\r\n  --?{ #Del#\r\n  AND d = 1\r\n  --?}\r\nORDER BY 1", "WHERE 1 = 1\r\n  AND d = 1\r\nORDER BY 1")]
    [InlineData("AND x = 1 --? #X# пояснение\r\nAND y = 2", "AND x = 1\r\nAND y = 2")]
    [InlineData("SELECT 1\n--?}", "SELECT 1\n")]
    [InlineData("SELECT '--?' -- ?обычный\r\n/* --? */", "SELECT '--?' -- ?обычный\r\n/* --? */")]
    public void StripsOnlyMarkers(string sql, string expected) =>
        Assert.Equal(expected, ConditionalFragments.StripMarkers(sql));
}

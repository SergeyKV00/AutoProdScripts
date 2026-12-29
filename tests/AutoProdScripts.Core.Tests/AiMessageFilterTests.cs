using System.Text.Json.Nodes;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

/// <summary>Все люди, номера и пароли выдуманы.</summary>
public sealed class AiMessageFilterTests
{
    private static readonly string Iin = AiPeopleDatabases.Iin;
    private const string Card = "4111 1111 1111 1111";

    private readonly PlaceholderMap _map = new();

    private string Filter(string text) => MessagePrivacyFilter.Filter(text, _map).Text!;
    private string Sql(string text) => MessagePrivacyFilter.FilterSql(text, _map).Text!;

    [Fact]
    public void MandatoryKindsAreReplacedAndCannotBeRestored()
    {
        var result = MessagePrivacyFilter.Filter($"ИИН {Iin}, почта Test.Person@Example.KZ, тел. 8 (700) 000-11-22, карта {Card}", _map);

        Assert.Equal("ИИН {{ИИН_1}}, почта {{ПОЧТА_1}}, тел. {{ТЕЛЕФОН_1}}, карта {{КАРТА_1}}", result.Text);
        Assert.All(result.Replacements, r => Assert.False(r.CanRestore));
        Assert.All(result.Replacements, r => Assert.False(_map.Allow(r.Label)));
    }

    [Theory]
    [InlineData("Найди Выдуманов Тест Примерович", "Найди {{ФИО_1}}")]
    [InlineData("пациент Выдуманов Тест не найден", "пациент {{ФИО_1}} не найден")]
    [InlineData("Врач: Примеров А. Б. принял", "Врач: {{ФИО_1}} принял")]
    [InlineData("подписал Примеров А.Б.", "подписал {{ФИО_1}}")]
    [InlineData("дата рождения 01.02.1990", "дата рождения {{ДАТА_РОЖДЕНИЯ_1}}")]
    [InlineData("01.02.1990 г.р.", "{{ДАТА_РОЖДЕНИЯ_1}} г.р.")]
    [InlineData("удостоверение № 012345678", "удостоверение № {{ДОКУМЕНТ_1}}")]
    [InlineData("номер 1234567890 в журнале", "номер {{ЧИСЛО_1}} в журнале")]
    public void ReversibleKindsAreReplacedUntilUserAllows(string text, string expected)
    {
        var result = MessagePrivacyFilter.Filter(text, _map);
        Assert.Equal(expected, result.Text);
        var replacement = Assert.Single(result.Replacements);
        Assert.True(replacement.CanRestore);

        Assert.True(_map.Allow(replacement.Label));
        Assert.Equal(text, Filter(text));
    }

    [Theory]
    [InlineData("Покажи визиты за 01.02.2026 по городам, не больше 1000 строк")]
    [InlineData("Пациенты в таблице Patient, врачи в Doctor: сколько их?")]
    [InlineData("SELECT TOP (100) Id, City FROM dbo.Patient WHERE Code = 12345 AND City = N'Город'")]
    [InlineData("Почему колонка Password пустая? UPDATE u SET u.Password = s.Password FROM Users u JOIN Src s ON s.Id = u.Id")]
    [InlineData("ORDER BY VisitDate DESC -- последние")]
    public void OrdinaryTextIsUntouched(string text)
    {
        Assert.Equal(text, Filter(text));
        Assert.True(MessagePrivacyFilter.IsClean(text, _map));
    }

    [Theory]
    [InlineData("пароль: Vydumka77")]
    [InlineData("password is qwerty")]
    [InlineData("Password='abc'")]
    [InlineData("Server=srv;Database=db;User Id=u;Password=qwerty;")]
    [InlineData("Data Source=srv;Initial Catalog=db;Integrated Security=true")]
    [InlineData("https://user:vydumka@example.test/x")]
    [InlineData("api key: abcd-1234")]
    [InlineData("вот sk-abcdefghij1234567890")]
    [InlineData("CREATE LOGIN x WITH PASSWORD = 'Vydumka77'")]
    public void SecretsBlockMessage(string text)
    {
        var result = MessagePrivacyFilter.Filter(text, _map);
        Assert.Null(result.Text);
        Assert.Equal(MessagePrivacyFilter.SecretBlocked, result.Blocked);
        Assert.Null(MessagePrivacyFilter.FilterSql(text, _map).Text);
        Assert.False(MessagePrivacyFilter.IsClean(text, _map));

        // Ответ модели не блокируется, но секрета в нём не остаётся.
        var clean = MessagePrivacyFilter.Clean("Итог. " + text, _map);
        Assert.False(MessagePrivacyFilter.HasSecret(clean));
        Assert.Contains("[скрыто]", clean);
    }

    [Fact]
    public void SameValueKeepsOneLabelInDialog()
    {
        Assert.Equal("{{ИИН_1}} и {{ИИН_1}}", Filter($"{Iin} и {Iin[..6]} {Iin[6..]}"));
        Assert.Equal("{{ТЕЛЕФОН_1}} {{ТЕЛЕФОН_1}}", Filter("+7 700 000 11 22 8(700)0001122"));
        Assert.Equal("{{ИИН_2}} {{ИИН_1}}", Filter($"{AiPeopleDatabases.ZeroIin} {Iin}"));
        // ФИО, скрытое один раз, находится и без контекста.
        Assert.Equal("пациент {{ФИО_1}}", Filter("пациент Выдуманов Тест"));
        Assert.Equal("{{ФИО_1}} приходил", Filter("выдуманов тест приходил"));
        Assert.Equal(Iin, _map.Find("{{ИИН_1}}"));
    }

    [Fact]
    public void UserHidesSelectedText()
    {
        Assert.Equal("проект Ромашка", Filter("проект Ромашка"));
        Assert.Equal("{{СКРЫТО_1}}", _map.Hide("Ромашка"));
        Assert.Equal("проект {{СКРЫТО_1}}, Ромашкам", Filter("проект ромашка, Ромашкам"));
        Assert.Throws<InvalidOperationException>(() => _map.Hide(" "));
    }

    [Fact]
    public void UnknownLabelNumbersAreNotReused()
    {
        // После перезапуска в истории есть {{ИИН_3}}, а значения за ней уже нет.
        Assert.Equal("было {{ИИН_3}}", Filter("было {{ИИН_3}}"));
        Assert.Equal("{{ИИН_4}}", Filter(Iin));
        Assert.Null(_map.Find("{{ИИН_3}}"));
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Patient WHERE LastName = N'Ли'", "SELECT * FROM dbo.Patient WHERE LastName = N'{{ЗНАЧЕНИЕ_1}}'")]
    [InlineData("SELECT 1 FROM t WHERE N'Ли' = LastName", "SELECT 1 FROM t WHERE N'{{ЗНАЧЕНИЕ_1}}' = LastName")]
    [InlineData("SELECT 1 FROM t WHERE UPPER(p.LastName) LIKE 'ЛИ%' AND City = N'Ли'", "SELECT 1 FROM t WHERE UPPER(p.LastName) LIKE '{{ЗНАЧЕНИЕ_1}}' AND City = N'Ли'")]
    [InlineData("SELECT 1 FROM t WHERE Iin IN ('1', '2')", "SELECT 1 FROM t WHERE Iin IN ('{{ЗНАЧЕНИЕ_1}}', '{{ЗНАЧЕНИЕ_2}}')")]
    [InlineData("SELECT 1 FROM t WHERE BirthDate BETWEEN '19900101' AND '19901231'", "SELECT 1 FROM t WHERE BirthDate BETWEEN '{{ЗНАЧЕНИЕ_1}}' AND '{{ЗНАЧЕНИЕ_2}}'")]
    [InlineData("UPDATE t SET FirstName = N'Тест', City = N'Город' WHERE Id = 5", "UPDATE t SET FirstName = N'{{ЗНАЧЕНИЕ_1}}', City = N'Город' WHERE Id = 5")]
    [InlineData("INSERT t (City, FullName) VALUES (N'Город', N'Ли')", "INSERT t (City, FullName) VALUES (N'Город', N'{{ФИО_1}}')")]
    [InlineData("INSERT t VALUES (5, N'Ли')", "INSERT t VALUES (5, N'{{ЗНАЧЕНИЕ_1}}')")]
    [InlineData("DECLARE @LastName nvarchar(50) = N'Ли'", "DECLARE @LastName nvarchar(50) = N'{{ЗНАЧЕНИЕ_1}}'")]
    [InlineData("SELECT 1 FROM t WHERE Diagnosis = 'J00'", "SELECT 1 FROM t WHERE Diagnosis = '{{ЗНАЧЕНИЕ_1}}'")]
    [InlineData("SELEC broken FROM (t WHERE x = N'Ли'", "SELEC broken FROM (t WHERE x = N'{{ЗНАЧЕНИЕ_1}}'")]
    public void LiteralNearPersonalColumnIsReplaced(string sql, string expected) => Assert.Equal(expected, Sql(sql));

    [Fact]
    public void SqlInsideMessageIsCheckedToo()
    {
        Assert.Equal("Почему пусто?\n```sql\nINSERT t (LastName) VALUES (N'{{ЗНАЧЕНИЕ_1}}')\n```",
            Filter("Почему пусто?\n```sql\nINSERT t (LastName) VALUES (N'Ли')\n```"));
        Assert.Equal("условие LastName = N'{{ЗНАЧЕНИЕ_1}}' не работает", Filter("условие LastName = N'Ли' не работает"));
    }

    [Fact]
    public void DeeplyNestedSqlDoesNotCrash()
    {
        var sql = "SELECT " + new string('(', 20_000) + "N'Ли'" + new string(')', 20_000);
        Assert.DoesNotContain("Ли", Sql(sql));
    }

    /// <summary>Ответ инструмента бывает до 256 КБ одной строкой: проверка не должна зависать.</summary>
    [Theory]
    [InlineData("server=a;")]
    [InlineData("server=")]
    [InlineData("Пациент ")]
    [InlineData("Иванов ")]
    [InlineData("Аб")]
    [InlineData("документ ")]
    [InlineData("пароль ")]
    [InlineData("1 ")]
    [InlineData("12-")]
    [InlineData("a.b")]
    [InlineData("x://")]
    [InlineData("дата рождения ")]
    [InlineData("LastName = '")]
    [InlineData("```sql\n")]
    [InlineData("1234567890 ")]
    public void LongTextIsCheckedQuickly(string part)
    {
        var text = string.Concat(Enumerable.Repeat(part, 200_000 / part.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        MessagePrivacyFilter.Clean(text, new PlaceholderMap());
        // Запас — на занятый компьютер: без ограничений в шаблонах это были бы минуты.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{part}: {watch.Elapsed}");
    }

    [Fact]
    public void ToolAnswerKeepsShape()
    {
        _map.Hide("77001");
        var json = JsonNode.Parse($$"""{"rows":[[1234567890123,"PERSON_AB12CD34EF56",{{long.Parse(Iin)}},"тел 87000001122",77001,null,true,10.5]]}""");
        Assert.Equal("""{"rows":[[1234567890123,"PERSON_AB12CD34EF56","{{ИИН_1}}","тел {{ТЕЛЕФОН_1}}","{{СКРЫТО_1}}",null,true,10.5]]}""",
            System.Text.RegularExpressions.Regex.Unescape(MessagePrivacyFilter.CleanJson(json, _map)!.ToJsonString()));
    }

    private IReadOnlyList<AiQueryParameter> Resolve(string sql, string value, string name = "Iin") =>
        PlaceholderParameters.Resolve(sql, [new AiQueryParameter(name, SqlParameterKind.VarChar, value)], "Main", _map);

    [Fact]
    public void LabelBecomesValueOnlyInParameter()
    {
        Filter(Iin);
        Assert.Equal(Iin, Assert.Single(Resolve("SELECT Id FROM dbo.Patient WHERE Iin = @Iin", "{{ИИН_1}}")).Value);
        Assert.Equal("обычное", Assert.Single(Resolve("SELECT @Iin", "обычное")).Value);

        Assert.Throws<PlaceholderException>(() => Resolve("SELECT Id FROM dbo.Patient WHERE Iin = '{{ИИН_1}}'", "x"));
        Assert.Throws<PlaceholderException>(() => Resolve("SELECT Id FROM dbo.Patient WHERE Iin = @Iin", "{{ИИН_1}}", "{{ИИН_1}}"));
        // Чужая или забытая метка.
        Assert.Throws<PlaceholderException>(() => Resolve("SELECT Id FROM dbo.Patient WHERE Iin = @Iin", "{{ИИН_2}}"));
        Assert.Throws<PlaceholderException>(() => PlaceholderParameters.Resolve("SELECT Id FROM dbo.Patient WHERE Iin = @Iin",
            [new AiQueryParameter("Iin", SqlParameterKind.VarChar, "{{ИИН_1}}")], "Main", new PlaceholderMap()));
    }

    [Theory]
    [InlineData("SELECT @Iin AS City")]
    [InlineData("SELECT SUBSTRING(@Iin, 1, 3) AS City FROM dbo.Patient WHERE Iin = @Iin")]
    [InlineData("SELECT Id FROM dbo.Patient WHERE Iin LIKE @Iin")]
    [InlineData("SELECT Id FROM dbo.Patient WHERE Iin > @Iin")]
    [InlineData("SELECT Id FROM dbo.Patient WHERE LEFT(Iin, 1) = LEFT(@Iin, 1)")]
    [InlineData("SELECT Id FROM dbo.Patient WHERE @Iin = '9'")]
    [InlineData("SELECT Id FROM (dbo.Patient WHERE Iin = @Iin")]
    public void LabelValueCannotLeakThroughQuery(string sql)
    {
        Filter(Iin);
        Assert.Throws<PlaceholderException>(() => Resolve(sql, "{{ИИН_1}}"));
    }

    [Theory]
    [InlineData("SELECT Id FROM Other.dbo.Patient", false)]
    [InlineData("SELECT Id FROM Srv.Main.dbo.Patient", false)]
    [InlineData("SELECT Id FROM main.dbo.Patient", true)]
    public void OnlyDialogDatabase(string sql, bool allowed)
    {
        var error = Record.Exception(() => Resolve(sql, "x"));
        Assert.Equal(allowed, error is null);
    }
}

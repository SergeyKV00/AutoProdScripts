using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Core.Tests;

public class AiClassifierTests
{
    private static ColumnDecision Classify(string table, string column, string type = "nvarchar(50)")
    {
        var origin = new ColumnOrigin("db", "dbo", table, column);
        return new ColumnClassifier(new AiConnectionRule(), []).Classify(new SourceColumn(type, origin, origin));
    }

    [Theory]
    [InlineData("T", "PatientLastName", "name:last_name")]
    [InlineData("T", "patient_last_name", "name:last_name")]
    [InlineData("T", "LASTNAME", "name:last_name")]
    [InlineData("T", "Фамилия", "name:last_name")]
    [InlineData("T", "familiya", "name:last_name")]
    [InlineData("T", "Тегі", "name:last_name")]
    [InlineData("T", "ИИНПациента", "name:iin")]
    [InlineData("T", "PatientIIN", "name:iin")]
    [InlineData("T", "ЖСН", "name:iin")]
    [InlineData("T", "MobilePhone", "name:phone")]
    [InlineData("T", "EmailAddress", "name:email")]
    [InlineData("T", "ДатаРождения", "name:birth_date")]
    [InlineData("T", "birthdate", "name:birth_date")]
    [InlineData("T", "Мекенжайы", "name:address")]
    [InlineData("T", "НомерДокумента", "name:document")]
    [InlineData("T", "fio", "name:full_name")]
    [InlineData("Patients", "Name", "context:person_name")]
    [InlineData("Пациенты", "Имя", "context:person_name")]
    public void PersonalNames(string table, string column, string rule)
    {
        var decision = Classify(table, column);
        Assert.Equal((AiColumnCategory.Personal, rule), (decision.Category, decision.Rule));
    }

    [Theory]
    [InlineData("T", "Диагноз", "name:diagnosis")]
    [InlineData("PatientDiagnoses", "Code", "table:diagnosis")]
    [InlineData("T", "UserPassword", "name:password")]
    [InlineData("T", "ApiKey", "name:token")]
    [InlineData("T", "Зарплата", "name:finance")]
    [InlineData("T", "card_number", "name:finance")]
    public void SensitiveNames(string table, string column, string rule)
    {
        var decision = Classify(table, column);
        Assert.Equal((AiColumnCategory.Sensitive, AiColumnAction.Hide, rule), (decision.Category, decision.Action, decision.Rule));
    }

    [Theory]
    [InlineData("Drugs", "Name")]
    [InlineData("PatientStatus", "Name")]
    [InlineData("T", "Quantity")]
    [InlineData("T", "Hotel")]
    [InlineData("T", "Beginning")]
    [InlineData("T", "Количество")]
    [InlineData("T", "Filename")]
    public void OrdinaryNames(string table, string column) => Assert.Equal(AiColumnCategory.Ordinary, Classify(table, column).Category);

    [Theory]
    [InlineData("nvarchar(max)", "type:long_text")]
    [InlineData("varchar(4000)", "type:long_text")]
    [InlineData("xml", "type:xml")]
    [InlineData("json", "type:json")]
    [InlineData("varbinary(16)", "type:binary")]
    [InlineData("geography", "type:unknown")]
    public void UndeterminedTypes(string type, string rule) =>
        Assert.Equal((AiColumnCategory.Undetermined, rule), (Classify("T", "Value1", type).Category, Classify("T", "Value1", type).Rule));

    [Fact]
    public void ValuesAreRecognized()
    {
        static string[] Rules(object? value) => PersonalDataPatterns.Find(value).Select(f => f.Rule).ToArray();
        var iin = AiPeopleDatabases.Iin;
        var zero = AiPeopleDatabases.ZeroIin;

        Assert.Equal(["value:iin"], Rules("номер " + iin));
        Assert.Equal(["value:iin"], Rules(long.Parse(zero)));
        Assert.Equal(["value:iin"], Rules(decimal.Parse(zero)));
        Assert.Empty(Rules(iin[..11] + (char)('0' + (iin[11] - '0' + 1) % 10)));
        Assert.Empty(Rules("991399300123"));
        Assert.Equal(["value:card"], Rules("4111 1111 1111 1111"));
        Assert.Empty(Rules("4111 1111 1111 1112"));
        Assert.Equal(["value:email"], Rules("пишите a.b@example.kz"));
        Assert.Equal(["value:phone"], Rules("+7 700 000 11 22"));
        Assert.Equal(["value:phone"], Rules(87000001122L));
        Assert.Equal(["value:full_name"], Rules("Выдуманов Тест Примерович"));
        Assert.Equal(["value:full_name"], Rules("Выдуманов Тест Пример ұлы"));
        Assert.Equal(["value:secret"], Rules("sk-abcdefghijklmnop"));
        foreach (var plain in new object?[] { null, "", "Город", "Общий Анализ Крови", 5, 12.5m, -870101300123L, DateTime.Now })
            Assert.Empty(Rules(plain));
    }
}

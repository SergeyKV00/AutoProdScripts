using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Tests;

public sealed class AiPlaceholderSqlTests
{
    private const string Name = "Выдуманов";
    private readonly PlaceholderMap _map = new();
    private readonly string _label;

    public AiPlaceholderSqlTests() => _label = _map.Hide(Name);

    private string Parameter => "@" + _label.Trim('{', '}');

    private PlaceholderScript Run(string sql, Dictionary<string, string>? current = null) =>
        PlaceholderSql.ToParameters(sql.Replace("{L}", _label), _map, current);

    [Theory]
    [InlineData("SELECT 1 WHERE a = '{L}'", "SELECT 1 WHERE a = {P}")]
    [InlineData("SELECT 1 WHERE a = N'{L}'", "SELECT 1 WHERE a = {P}")]
    [InlineData("SELECT 1 WHERE a = {L} OR b = {L}", "SELECT 1 WHERE a = {P} OR b = {P}")]
    [InlineData("SELECT 1 WHERE a LIKE N'%{L}%'", "SELECT 1 WHERE a LIKE (N'%' + {P} + N'%')")]
    [InlineData("SELECT 1 WHERE a = '{L}' -- {L}", "SELECT 1 WHERE a = {P} -- {L}")]
    [InlineData("SELECT 1 /* {L} */", "SELECT 1 /* {L} */")]
    public void LabelsBecomeParameters(string sql, string expected)
    {
        var script = Run(sql);
        Assert.Equal(expected.Replace("{P}", Parameter).Replace("{L}", _label), script.Sql);
        Assert.DoesNotContain(Name, script.Sql + string.Concat(script.Values));
        Assert.All(script.Values, v => Assert.Equal((Name, SqlParameterKind.NVarChar), (v.Value, v.Kind)));
    }

    [Fact]
    public void TextWithoutLabelsIsUntouched()
    {
        const string sql = "SELECT 'a' + N'б' -- {{не метка}}\r\nFROM T";
        Assert.Equal(sql, Run(sql).Sql);
    }

    [Fact]
    public void OtherValueOfSameNameIsNotReplaced()
    {
        Assert.Equal(Parameter, Assert.Single(Run("SELECT {L}", new() { [Parameter] = Name }).Values).Name);
        Assert.Equal(Parameter + "_2", Assert.Single(Run("SELECT {L}", new() { [Parameter] = "другое" }).Values).Name);
        // Имя уже занято в самом скрипте.
        var script = Run("DECLARE " + Parameter + " int; SELECT {L}");
        Assert.Equal($"DECLARE {Parameter} int; SELECT {Parameter}_2", script.Sql);
    }

    [Fact]
    public void LabelOfOtherDialogHasNoValue() =>
        Assert.Null(Assert.Single(PlaceholderSql.ToParameters("SELECT '" + _label + "'", new PlaceholderMap()).Values).Value);

    [Theory]
    [InlineData(8134, "Деление на ноль.", "Деление на ноль. Строка 3.")]
    [InlineData(245, "Conversion failed when converting the nvarchar value 'Выдуманов' to data type int.", "Значение не преобразуется в нужный тип. Строка 3.")]
    [InlineData(208, "Invalid object name 'T'.", "Нет такого объекта: T. Строка 3.")]
    [InlineData(208, "Invalid object name 'Выдуманов'.", "Нет такого объекта. Строка 3.")]
    [InlineData(null, "Network path \\\\srv", "Запрос не выполнен.")]
    public void ErrorTextHasNoServerData(int? number, string message, string expected) =>
        Assert.Equal(expected, AiErrorText.Safe(number, 3, message, "SELECT a FROM T WHERE b = 'Выдуманов'"));
}

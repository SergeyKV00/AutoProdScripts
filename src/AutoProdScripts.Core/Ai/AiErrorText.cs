using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <summary>Свой текст по номеру ошибки: сообщение сервера может содержать адрес, имя входа и данные.</summary>
public static partial class AiErrorText
{
    [GeneratedRegex("""['"«](?<name>[^'"«»]+)['"»]""")]
    private static partial Regex Quoted();

    /// <summary>Описание ошибки запроса, которое можно передать модели: ни адреса, ни данных из сообщения сервера.</summary>
    /// <param name="number">null — ошибка не от SQL Server.</param>
    public static string Safe(int? number, int? line, string? message, string sql) =>
        number is { } value ? Describe(value, line, Name(value, message, sql)) : "Запрос не выполнен.";

    internal static string Describe(int number, int? line = null, string? name = null)
    {
        var text = number switch
        {
            -2 => "Превышено время ожидания ответа сервера.",
            18452 or 18456 or 18486 or 18487 or 18488 => "Сервер не принял вход.",
            4060 or 911 or 916 => "База недоступна для этого входа.",
            229 or 230 or 297 or 300 => "Недостаточно прав.",
            1205 => "Запрос прерван из-за взаимной блокировки.",
            1222 => "Превышено время ожидания блокировки.",
            -1 or 2 or 20 or 53 or 64 or 121 or 233 or 258 or 1225 or 10053 or 10054 or 10060 or 10061 or 11001
                => "Не удалось связаться с сервером.",
            102 or 156 => "Синтаксическая ошибка",
            207 => "Нет такой колонки",
            208 => "Нет такого объекта",
            209 => "Имя колонки неоднозначно",
            4104 => "Имя не удалось связать с таблицей",
            8120 => "Колонка должна быть в GROUP BY или внутри агрегата",
            1033 => "ORDER BY во вложенном запросе допустим только с TOP или OFFSET.",
            205 => "В частях UNION разное число колонок.",
            206 or 402 or 529 => "Несовместимые типы данных.",
            245 or 241 or 242 or 248 or 8114 or 8115 or 8169 or 220 or 295 => "Значение не преобразуется в нужный тип.",
            8134 => "Деление на ноль.",
            512 => "Вложенный запрос вернул больше одного значения.",
            468 => "Разные правила сортировки (COLLATE) у сравниваемых строк.",
            _ => "Ошибка SQL Server."
        };
        if (!text.EndsWith('.'))
            text += name is null ? "." : $": {name}.";
        return line > 0 ? $"{text} Строка {line}." : text;
    }

    /// <summary>
    /// Имя из сообщения об ошибке — только для ошибок об именах, и только если оно есть в самом запросе как имя,
    /// а не как значение, и не похоже на личные данные.
    /// </summary>
    internal static string? Name(int number, string? message, string sql)
    {
        if (number is not (102 or 156 or 207 or 208 or 209 or 4104 or 8120) || message is null)
            return null;
        var names = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _)
            .Where(t => t.TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier)
            .Select(t => t.TokenType == TSqlTokenType.QuotedIdentifier ? t.Text[1..^1] : t.Text)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // «dbo.Таблица» приходит одной строкой: каждая часть должна быть из запроса.
        return Quoted().Matches(message).Select(m => m.Groups["name"].Value)
            .FirstOrDefault(n => (names.Contains(n) || n.Split('.').All(names.Contains))
                                 && !AiPersonalFormats.IsMatch(n) && !PersonalDataPatterns.Find(n).Any());
    }
}

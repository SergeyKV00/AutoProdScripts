using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Ai;

/// <summary>
/// Узнаёт в тексте ИИН, телефон, почту, номер карты и ключи доступа по их виду. Имена людей и свободный
/// текст так не распознаются. Лишнее срабатывание лишь скрывает имя, пропуск — раскрывает данные.
/// </summary>
public static partial class AiPersonalFormats
{
    public const string Mask = "<скрыто>";

    private const RegexOptions Options = RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant;

    // Длина ограничена: иначе проверка длинного текста без пробелов занимала бы минуты.
    private const string Email = """[\p{L}\p{N}._%+\-]{1,64}@[\p{L}\p{N}\-]{1,63}(\.[\p{L}\p{N}\-]{1,63}){1,8}""";

    private const string Secret = """
        eyJ[A-Za-z0-9_\-]{8,}(\.[A-Za-z0-9_\-]+)*
        | (?<![\p{L}\p{N}])(sk|pk|rk|ghp|gho|ghs|ghu|github_pat|glpat|xox[abprs])[\-_][A-Za-z0-9_\-]{12,}
        | (?<![\p{L}\p{N}])(AKIA|ASIA)[A-Z0-9]{16}(?![\p{L}\p{N}])
        | (?<![\p{L}\p{N}])AIza[A-Za-z0-9_\-]{30,}
        | (?<![\p{L}\p{N}])[0-9A-Fa-f]{32,}(?![\p{L}\p{N}])
        | (?<![A-Za-z0-9+/])(?=[A-Za-z0-9+/]*[0-9])(?=[A-Za-z0-9+/]*[a-z])(?=[A-Za-z0-9+/]*[A-Z])[A-Za-z0-9+/]{32,}={0,2}
        """;

    private const string LongNumber = """(?<!\d)\d(?:[ \-]?\d){12,18}(?!\d) | (?<!\d)\d{12}(?!\d)""";

    private const string Phone = """
        (?<!\d)(?:\+?7|8)[\s\-_.()]*\d{3}[\s\-_.()]*\d{3}[\s\-_.()]*\d{2}[\s\-_.()]*\d{2}(?!\d)
        | \+\d(?:[\s\-_.()]*\d){9,14}(?!\d)
        """;

    // Почта — раньше номеров: в ней бывает телефон.
    [GeneratedRegex(Email + "|" + Secret + "|" + LongNumber + "|" + Phone, Options)]
    private static partial Regex Pattern();

    [GeneratedRegex(Email, Options)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(Secret, Options)]
    private static partial Regex SecretPattern();

    [GeneratedRegex(LongNumber, Options)]
    private static partial Regex LongNumberPattern();

    [GeneratedRegex(Phone, Options)]
    private static partial Regex PhonePattern();

    public static bool IsMatch(string text) => Pattern().IsMatch(text);

    public static string Replace(string text) => Pattern().Replace(text, Mask);

    internal static bool HasEmail(string text) => EmailPattern().IsMatch(text);

    internal static bool HasSecret(string text) => SecretPattern().IsMatch(text);

    internal static string ReplaceSecrets(string text, string mask) => SecretPattern().Replace(text, mask);

    internal static bool HasPhone(string text) => PhonePattern().IsMatch(text);

    /// <summary>Номера из 12–19 цифр без пробелов и дефисов: ИИН или карта — решает контрольный разряд.</summary>
    internal static IEnumerable<string> LongNumbers(string text) =>
        LongNumberPattern().Matches(text).Select(m => string.Concat(m.Value.Where(char.IsAsciiDigit)));

    internal static IEnumerable<Match> Emails(string text) => EmailPattern().Matches(text);

    internal static IEnumerable<Match> Phones(string text) => PhonePattern().Matches(text);

    internal static IEnumerable<Match> LongNumberMatches(string text) => LongNumberPattern().Matches(text);
}

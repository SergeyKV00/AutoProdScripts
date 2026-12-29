using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Ai;

/// <summary>
/// Узнаёт в тексте ИИН, телефон, почту, номер карты и ключи доступа по их виду. Имена людей и свободный
/// текст так не распознаются. Лишнее срабатывание лишь скрывает имя, пропуск — раскрывает данные.
/// </summary>
public static partial class AiPersonalFormats
{
    public const string Mask = "<скрыто>";

    // Почта — раньше номеров: в ней бывает телефон.
    [GeneratedRegex("""
        [\p{L}\p{N}._%+\-]+@[\p{L}\p{N}\-]+(\.[\p{L}\p{N}\-]+)+
        | eyJ[A-Za-z0-9_\-]{8,}(\.[A-Za-z0-9_\-]+)*
        | (?<![\p{L}\p{N}])(sk|pk|rk|ghp|gho|ghs|ghu|github_pat|glpat|xox[abprs])[\-_][A-Za-z0-9_\-]{12,}
        | (?<![\p{L}\p{N}])(AKIA|ASIA)[A-Z0-9]{16}(?![\p{L}\p{N}])
        | (?<![\p{L}\p{N}])AIza[A-Za-z0-9_\-]{30,}
        | (?<![\p{L}\p{N}])[0-9A-Fa-f]{32,}(?![\p{L}\p{N}])
        | (?<![A-Za-z0-9+/])(?=[A-Za-z0-9+/]*[0-9])(?=[A-Za-z0-9+/]*[a-z])(?=[A-Za-z0-9+/]*[A-Z])[A-Za-z0-9+/]{32,}={0,2}
        | (?<!\d)\d(?:[ \-]?\d){12,18}(?!\d)
        | (?<!\d)\d{12}(?!\d)
        | (?<!\d)(?:\+?7|8)[\s\-_.()]*\d{3}[\s\-_.()]*\d{3}[\s\-_.()]*\d{2}[\s\-_.()]*\d{2}(?!\d)
        | \+\d(?:[\s\-_.()]*\d){9,14}(?!\d)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsMatch(string text) => Pattern().IsMatch(text);

    public static string Replace(string text) => Pattern().Replace(text, Mask);
}

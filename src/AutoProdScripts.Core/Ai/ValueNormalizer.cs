using System.Text;
using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Ai;

/// <summary>Приводит значение к одному виду, чтобы у одинаковых людей были одинаковые псевдонимы. Сомнительное — null, то есть маска.</summary>
internal static partial class ValueNormalizer
{
    [GeneratedRegex(@"^[\d\s\-().]+$")]
    private static partial Regex PhoneBody();

    [GeneratedRegex(@"^[^@\s,;<>""]+@[^@\s,;<>""]+\.[^@\s,;<>""]+$")]
    private static partial Regex SingleEmail();

    // Три слова с заглавной буквы; четвёртое — только ұлы, қызы и подобные.
    [GeneratedRegex(@"^\p{Lu}[\p{L}'’\-]*( \p{Lu}[\p{L}'’\-]*){2}$|^\p{Lu}[\p{L}'’\-]*( \p{Lu}[\p{L}'’\-]*){2} (ұлы|қызы|улы|кызы|уулу|оглы|оғлы|uly|kyzy|ogly)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex Person();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static string? Normalize(PersonalKind kind, object value)
    {
        if (value is not string text)
        {
            var digits = PersonalDataPatterns.Digits(value);
            return kind switch
            {
                // В числовой колонке ведущих нулей нет.
                PersonalKind.Iin when digits is { Length: <= 12 } && digits.PadLeft(12, '0') is var iin => PersonalDataPatterns.IsIin(iin) ? iin : null,
                PersonalKind.Phone when digits is not null => PhoneDigits(digits),
                _ => null
            };
        }

        switch (kind)
        {
            case PersonalKind.Iin:
                var compact = Spaces().Replace(text, string.Empty).Replace("-", string.Empty);
                return PersonalDataPatterns.IsIin(compact) ? compact : null;

            case PersonalKind.Phone:
                var phone = text.Trim();
                var hasPlus = phone.StartsWith('+');
                var body = hasPlus ? phone[1..] : phone;
                if (!PhoneBody().IsMatch(body))
                    return null;
                var number = string.Concat(body.Where(char.IsAsciiDigit));
                return hasPlus && !number.StartsWith('7') ? null : PhoneDigits(number);

            case PersonalKind.Email:
                var email = text.Trim();
                if (!SingleEmail().IsMatch(email))
                    return null;
                var at = email.IndexOf('@');
                return email[..at] + email[at..].ToLowerInvariant();

            case PersonalKind.Person:
                string name;
                try
                {
                    name = Spaces().Replace(text.Normalize(NormalizationForm.FormC).Trim(), " ");
                }
                catch (ArgumentException)
                {
                    // Повреждённая строка UTF-16.
                    return null;
                }

                return Person().IsMatch(name) ? name : null;

            default:
                return null;
        }
    }

    private static string? PhoneDigits(string digits) =>
        digits.Length == 11 && (digits[0] is '7' or '8') ? "+7" + digits[1..] : null;
}

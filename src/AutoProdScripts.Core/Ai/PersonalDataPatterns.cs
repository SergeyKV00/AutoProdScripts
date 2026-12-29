using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Ai;

/// <param name="Rule">Код правила: value:iin, value:card и т.п.</param>
internal sealed record ValueFinding(string Rule, AiColumnCategory Category, PersonalKind Kind, AiConfidence Confidence);

/// <summary>Признаки личных данных: в именах колонок и таблиц и в самих значениях.</summary>
internal static partial class PersonalDataPatterns
{
    // ИИНNumber → ИИН, Number; patient_last_name → patient, last, name.
    [GeneratedRegex(@"\p{Lu}+(?!\p{Ll})|\p{Lu}?\p{Ll}+|\p{Lo}+|\d+")]
    private static partial Regex Words();

    // Фамилия, имя и отчество с характерным окончанием отчества.
    [GeneratedRegex(@"(?<!\p{L})\p{Lu}[\p{L}\-]+\s+\p{Lu}[\p{L}\-]+\s+(\p{Lu}\p{L}*(вич|вна|ич|чна|ұлы|қызы|улы|кызы|уулу|vich|vna|uly|kyzy)|\p{Lu}[\p{L}\-]+\s+(ұлы|қызы|улы|кызы|оглы|оғлы|uly|kyzy))(?!\p{L})")]
    private static partial Regex FullName();

    public static IEnumerable<Match> FullNames(string text) => FullName().Matches(text);

    /// <summary>Личное или чувствительное ли имя колонки или переменной; значения и таблица не известны.</summary>
    public static PersonalKind? ProtectedName(string name)
    {
        var words = Split(name);
        if (ColumnNameDictionary.Personal.FirstOrDefault(e => Contains(words, e.Phrases)) is { } personal)
            return personal.Kind;
        return ColumnNameDictionary.Sensitive.Any(e => Contains(words, e.Phrases)) ? PersonalKind.None : null;
    }

    public static IReadOnlyList<string> Split(string name) =>
        Words().Matches(name).Select(m => m.Value.ToLowerInvariant().Replace('ё', 'е')).ToList();

    /// <summary>Есть ли в имени хотя бы одна из записей словаря.</summary>
    public static bool Contains(IReadOnlyList<string> words, IEnumerable<string> phrases) => phrases.Any(p => Contains(words, p));

    private static bool Contains(IReadOnlyList<string> words, string phrase)
    {
        var parts = phrase.Split(' ');
        for (var start = 0; start + parts.Length <= words.Count; start++)
        {
            if (parts.Select((part, i) => Matches(words[start + i], part)).All(m => m))
                return true;
        }

        // Слитно и без заглавных: lastname, PATIENTLASTNAME. Короткие слова внутри чужих искать нельзя.
        var compact = string.Concat(parts).TrimEnd('*');
        return words.Any(w => parts.Length > 1 && w == compact || compact.Length >= 7 && w.Contains(compact, StringComparison.Ordinal));
    }

    private static bool Matches(string word, string part) =>
        part.EndsWith('*') ? word.StartsWith(part[..^1], StringComparison.Ordinal) : word == part;

    /// <summary>Что похоже на личные или секретные данные в одном значении.</summary>
    public static IEnumerable<ValueFinding> Find(object? value)
    {
        switch (value)
        {
            case string text when text.Length > 0:
                return FindInText(text);
            case long or int or decimal or double:
                return Digits(value) is { } digits ? FindInNumber(digits) : [];
            default:
                return [];
        }
    }

    /// <summary>Цифры целого неотрицательного числа; null — число дробное, отрицательное или слишком большое.</summary>
    public static string? Digits(object value)
    {
        switch (value)
        {
            case long l:
                return l < 0 ? null : l.ToString();
            case int i:
                return i < 0 ? null : i.ToString();
            case decimal d:
                return d < 0 || d != decimal.Truncate(d) ? null : decimal.Truncate(d).ToString("0");
            case double f:
                return f is < 0 or > 1e15 || f != Math.Truncate(f) ? null : ((long)f).ToString();
            default:
                return null;
        }
    }

    private static IEnumerable<ValueFinding> FindInNumber(string digits)
    {
        // У ИИН в числовой колонке пропали ведущие нули.
        if (digits.Length <= 12 && IsIin(digits.PadLeft(12, '0')))
            yield return Iin;
        if (digits.Length == 11 && (digits[0] is '7' or '8'))
            yield return Phone;
        if (IsCard(digits))
            yield return Card;
    }

    private static IEnumerable<ValueFinding> FindInText(string text)
    {
        if (AiPersonalFormats.HasSecret(text))
            yield return new("value:secret", AiColumnCategory.Sensitive, PersonalKind.None, AiConfidence.High);
        if (AiPersonalFormats.LongNumbers(text).Any(IsCard))
            yield return Card;
        if (AiPersonalFormats.LongNumbers(text).Any(IsIin))
            yield return Iin;
        if (AiPersonalFormats.HasEmail(text))
            yield return new("value:email", AiColumnCategory.Personal, PersonalKind.Email, AiConfidence.High);
        if (AiPersonalFormats.HasPhone(text))
            yield return Phone;
        if (FullName().IsMatch(text))
            yield return new("value:full_name", AiColumnCategory.Personal, PersonalKind.Person, AiConfidence.Medium);
    }

    private static readonly ValueFinding Iin = new("value:iin", AiColumnCategory.Personal, PersonalKind.Iin, AiConfidence.High);
    private static readonly ValueFinding Phone = new("value:phone", AiColumnCategory.Personal, PersonalKind.Phone, AiConfidence.Medium);
    private static readonly ValueFinding Card = new("value:card", AiColumnCategory.Sensitive, PersonalKind.None, AiConfidence.High);

    /// <summary>12 цифр, настоящая дата рождения и верный контрольный разряд.</summary>
    public static bool IsIin(string text)
    {
        if (text.Length != 12 || !text.All(char.IsAsciiDigit))
            return false;
        int Digit(int i) => text[i] - '0';
        var year = Digit(0) * 10 + Digit(1);
        var month = Digit(2) * 10 + Digit(3);
        var day = Digit(4) * 10 + Digit(5);
        // Седьмая цифра — век и пол; 0 бывает у иностранцев, век тогда неизвестен.
        int[] centuries = Digit(6) switch { 0 => [1900, 2000], 1 or 2 => [1800], 3 or 4 => [1900], 5 or 6 => [2000], _ => [] };
        if (month is < 1 or > 12 || !centuries.Any(c => day >= 1 && day <= DateTime.DaysInMonth(c + year, month)))
            return false;

        var control = Enumerable.Range(0, 11).Sum(i => Digit(i) * (i + 1)) % 11;
        if (control == 10)
            control = Enumerable.Range(0, 11).Sum(i => Digit(i) * ((i + 2) % 11 + 1)) % 11;
        return control == Digit(11);
    }

    /// <summary>13–19 цифр с верной суммой по алгоритму Луна.</summary>
    public static bool IsCard(string digits)
    {
        if (digits.Length is < 13 or > 19 || !digits.All(char.IsAsciiDigit) || digits.All(c => c == '0'))
            return false;
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var digit = digits[^(i + 1)] - '0';
            if (i % 2 == 1)
                digit = digit > 4 ? digit * 2 - 9 : digit * 2;
            sum += digit;
        }

        return sum % 10 == 0;
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Sql;

/// <summary>Что и как искать в тексте редактора.</summary>
public sealed record TextSearchQuery(string Text, bool MatchCase = false, bool WholeWord = false, bool UseRegex = false);

/// <summary>Поиск и замена в тексте. Пустые совпадения (например, «^») пропускаются.</summary>
public sealed class TextSearch
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private readonly Regex _regex;
    private readonly bool _useRegex;

    private TextSearch(Regex regex, bool useRegex)
    {
        _regex = regex;
        _useRegex = useRegex;
    }

    /// <returns>null — искать нечего (пустая строка) или выражение с ошибкой, тогда <paramref name="error"/> не null.</returns>
    public static TextSearch? Create(TextSearchQuery query, out string? error)
    {
        error = null;
        if (query.Text.Length == 0)
            return null;

        var pattern = query.UseRegex ? LineEnds(query.Text) : Regex.Escape(query.Text);
        if (query.WholeWord)
            pattern = $@"(?<!\w)(?:{pattern})(?!\w)";
        var options = RegexOptions.Multiline | RegexOptions.CultureInvariant;
        if (!query.MatchCase)
            options |= RegexOptions.IgnoreCase;

        try
        {
            return new TextSearch(new Regex(pattern, options, Timeout), query.UseRegex);
        }
        catch (ArgumentException)
        {
            error = "Ошибка в регулярном выражении";
            return null;
        }
    }

    /// <summary>Совпадения, целиком лежащие в участке. Слишком долгое выражение обрывается на найденном.</summary>
    public IReadOnlyList<Match> FindAll(string text, int start = 0, int? length = null)
    {
        start = Math.Clamp(start, 0, text.Length);
        var end = Math.Clamp(start + (length ?? text.Length - start), start, text.Length);
        var found = new List<Match>();
        try
        {
            // Ищем по всему тексту: «^» и границы слова на краях участка работают как в самом тексте.
            for (var match = _regex.Match(text, start); match.Success && match.Index < end; match = match.NextMatch())
            {
                if (match.Length > 0 && match.Index + match.Length <= end)
                    found.Add(match);
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return found;
    }

    /// <summary>Чем заменить совпадение; в регулярном выражении работают «$1» и «${имя}».</summary>
    public string Replacement(Match match, string replacement) => _useRegex ? match.Result(replacement) : replacement;

    /// <returns>Номер первого совпадения с позиции <paramref name="offset"/>, по кругу; -1 — совпадений нет.</returns>
    public static int Next(IReadOnlyList<Match> matches, int offset)
    {
        for (var i = 0; i < matches.Count; i++)
        {
            if (matches[i].Index >= offset)
                return i;
        }

        return matches.Count > 0 ? 0 : -1;
    }

    /// <returns>Номер последнего совпадения до позиции <paramref name="offset"/>, по кругу.</returns>
    public static int Previous(IReadOnlyList<Match> matches, int offset)
    {
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            if (matches[i].Index + matches[i].Length <= offset)
                return i;
        }

        return matches.Count - 1;
    }

    // «$» в .NET видит только «\n»: в тексте с «\r\n» конец строки не нашёлся бы.
    private static string LineEnds(string pattern)
    {
        var result = new StringBuilder(pattern.Length);
        var inClass = false;
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                result.Append(c).Append(pattern[++i]);
                continue;
            }

            if (c == '[')
                inClass = true;
            else if (c == ']')
                inClass = false;
            if (c == '$' && !inClass)
                result.Append(@"(?=\r?$)");
            else
                result.Append(c);
        }

        return result.ToString();
    }
}

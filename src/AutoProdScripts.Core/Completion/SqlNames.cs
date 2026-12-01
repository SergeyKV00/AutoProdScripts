namespace AutoProdScripts.Core.Completion;

/// <summary>Разбор имени объекта на слова — для алиасов и поиска по обрывкам.</summary>
internal static class SqlNames
{
    /// <summary>«hcPersonalHistory», «ADGroup», «dic_items» → слова имени.</summary>
    public static List<string> Words(string name)
    {
        var words = new List<string>();
        var start = 0;
        for (var i = 0; i <= name.Length; i++)
        {
            var separator = i == name.Length || !char.IsLetterOrDigit(name[i]);
            var capital = !separator && i > 0 && char.IsUpper(name[i])
                          && (!char.IsUpper(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]));
            if (!separator && !capital)
                continue;
            if (i > start)
                words.Add(name[start..i]);
            // Разделитель в слово не входит, заглавная буква начинает следующее.
            start = separator ? i + 1 : i;
        }

        return words;
    }

    /// <summary>Первые буквы слов: «StructuralUnitSettingValues» → «susv».</summary>
    public static string Initials(IReadOnlyList<string> words)
    {
        var initials = string.Concat(words.Select(w => char.ToLowerInvariant(w[0])));
        return initials.Length > 0 && char.IsLetter(initials[0]) ? initials : "t" + initials;
    }

    /// <summary>Занятому в запросе или служебному слову дописывается номер.</summary>
    public static string FreeAlias(string wanted, IReadOnlyList<string> used)
    {
        var alias = wanted;
        for (var n = 2; SqlKeywords.IsReserved(alias) || used.Contains(alias, StringComparer.OrdinalIgnoreCase); n++)
            alias = wanted + n;
        return alias;
    }
}

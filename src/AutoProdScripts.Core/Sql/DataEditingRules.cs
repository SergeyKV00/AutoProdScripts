using AutoProdScripts.Core.Completion;

namespace AutoProdScripts.Core.Sql;

/// <summary>
/// Изменяющий данные запуск не берёт ничего снаружи: ни параметров из панели, ни условных частей.
/// Значения объявляются в самом тексте через DECLARE — что написано, то и выполнится.
/// </summary>
public static class DataEditingRules
{
    /// <summary>
    /// Проверять по тексту до выключения условных частей: выключенные параметры тоже считаются.
    /// </summary>
    /// <param name="script">Весь текст вкладки.</param>
    /// <param name="start">Начало выполняемого фрагмента (весь скрипт — 0).</param>
    /// <param name="length">Длина выполняемого фрагмента.</param>
    /// <returns>Почему фрагмент с изменением данных выполнять нельзя; null — можно.</returns>
    public static string? Conflict(string script, int start, int length)
    {
        var fragment = script.Substring(start, length);

        // Выделено без BEGIN TRAN из скрипта, где он есть: такой запуск зафиксировал бы изменения.
        if (HasBeginTransaction(script) && !HasBeginTransaction(fragment))
        {
            return "в скрипте есть BEGIN TRAN, а в выделенном фрагменте его нет — изменения зафиксировались бы; "
                   + "выделите вместе с BEGIN TRAN или запустите весь скрипт";
        }

        // Переменная без DECLARE в своём пакете (в том числе объявленная до GO или вне выделения) — параметр.
        var parameters = ReadOnlyValidator.Analyze(fragment).Parameters;
        if (parameters.Count > 0)
        {
            return $"изменять данные с параметрами нельзя ({string.Join(", ", parameters)}) — "
                   + "объявите их через DECLARE в выполняемом тексте";
        }

        var own = ConditionalFragments.Find(fragment);
        return own.Parts.Count > 0 || !own.IsValid || InsideConditionalPart(script, start, fragment)
            ? "изменять данные в тексте с условными частями («--?») нельзя — уберите пометки"
            : null;
    }

    // По словам, а не разбором: весь текст вкладки может и не разбираться. Комментарии не считаются.
    private static bool HasBeginTransaction(string text)
    {
        var words = SqlLexer.Lex(text).Where(t => t.Kind != TokenKind.Comment).ToList();
        return words.Zip(words.Skip(1)).Any(p =>
            p.First.Kind == TokenKind.Word && p.First.Text.Equals("BEGIN", StringComparison.OrdinalIgnoreCase)
            && p.Second.Kind == TokenKind.Word
            && (p.Second.Text.Equals("TRAN", StringComparison.OrdinalIgnoreCase)
                || p.Second.Text.Equals("TRANSACTION", StringComparison.OrdinalIgnoreCase)));
    }

    // Выделение внутри блока «--?{ … --?}» или без пометки в конце своей строки — всё равно условное.
    private static bool InsideConditionalPart(string script, int start, string fragment)
    {
        var code = fragment.Trim();
        if (code.Length == 0)
            return false;

        var begin = start + fragment.Length - fragment.TrimStart().Length;
        var first = 1 + script.AsSpan(0, begin).Count('\n');
        var last = first + code.AsSpan().Count('\n');
        return ConditionalFragments.Find(script).Parts.Any(p => p.FirstLine <= last && p.LastLine >= first);
    }
}

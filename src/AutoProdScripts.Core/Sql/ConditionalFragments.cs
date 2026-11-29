using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Sql;

/// <summary>
/// Часть скрипта, которая выпадает из запроса, если выключить её параметр.
/// Строки — с единицы, включительно.
/// </summary>
/// <param name="Parameters">
/// Параметры и переключатели («#Имя#»), от которых зависит часть: выключен любой — части нет.
/// </param>
public sealed record ConditionalPart(int FirstLine, int LastLine, IReadOnlyList<string> Parameters);

/// <summary>Разметка условных частей одного текста.</summary>
public sealed class ConditionalLayout
{
    internal ConditionalLayout(
        IReadOnlyList<ConditionalPart> parts,
        IReadOnlyList<SqlViolation> errors,
        IReadOnlySet<string> optional,
        IReadOnlyList<string> switches)
    {
        Parts = parts;
        Errors = errors;
        Optional = optional;
        Switches = switches;
    }

    /// <summary>
    /// Переключатели без значения («--? #Имя#») в порядке появления, вместе с решётками.
    /// В запрос они не передаются — только включают и выключают свои части.
    /// </summary>
    public IReadOnlyList<string> Switches { get; }

    public IReadOnlyList<ConditionalPart> Parts { get; }

    /// <summary>Ошибки разметки. Пока они есть, текст не выполняется.</summary>
    public IReadOnlyList<SqlViolation> Errors { get; }

    public bool IsValid => Errors.Count == 0;

    /// <summary>Параметры, которые встречаются только внутри условных частей, и все переключатели — их можно выключить.</summary>
    public IReadOnlySet<string> Optional { get; }

    public bool IsOptional(string name) => Optional.Contains(name);

    /// <summary>
    /// Текст без частей выключенных параметров. Строки частей становятся пустыми, поэтому номера
    /// строк в ошибках сервера совпадают с редактором. Результат всё равно проверяется как обычный
    /// скрипт: вырезание ничего не разрешает.
    /// </summary>
    /// <param name="sql">Тот же текст, по которому построена разметка.</param>
    /// <exception cref="InvalidOperationException">В разметке есть ошибки.</exception>
    public string Apply(string sql, IEnumerable<string> disabled) => Cut(sql, disabled, keepLines: true);

    /// <summary>
    /// То же, что <see cref="Apply"/>, но для показа человеку: убранные строки не оставляют пустых.
    /// Выполняется не этот текст, а результат <see cref="Apply"/>.
    /// </summary>
    public string Preview(string sql, IEnumerable<string> disabled) => Cut(sql, disabled, keepLines: false);

    private string Cut(string sql, IEnumerable<string> disabled, bool keepLines)
    {
        if (!IsValid)
            throw new InvalidOperationException("Ошибка разметки условных параметров: " + Errors[0]);

        var off = disabled.Where(IsOptional).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (off.Count == 0)
            return sql;

        var removed = new HashSet<int>();
        foreach (var part in Parts.Where(p => p.Parameters.Any(off.Contains)))
        {
            for (var line = part.FirstLine; line <= part.LastLine; line++)
                removed.Add(line);
        }

        if (removed.Count == 0)
            return sql;

        var result = new System.Text.StringBuilder(sql.Length);
        var number = 1;
        var start = 0;
        while (start <= sql.Length)
        {
            var end = sql.IndexOf('\n', start);
            var next = end < 0 ? sql.Length + 1 : end + 1;
            var contentEnd = end < 0 ? sql.Length : end > start && sql[end - 1] == '\r' ? end - 1 : end;
            if (!removed.Contains(number))
                result.Append(sql, start, contentEnd - start);
            if (end >= 0 && (keepLines || !removed.Contains(number)))
                result.Append(sql, contentEnd, end + 1 - contentEnd);
            start = next;
            number++;
        }

        return result.ToString();
    }
}

/// <summary>
/// Условные параметры. Пометка «--?» в конце строки — строка зависит от своих параметров;
/// «--?{» … «--?}» — блок строк (пометки включаются в блок). После пометки можно указать
/// переключатель без значения: «--? #IsDeleted#», «--?{ #IsDeleted#». Пометки внутри строковых литералов
/// и блочных комментариев не считаются: текст разбирается токенизатором T-SQL.
/// </summary>
public static partial class ConditionalFragments
{
    /// <summary>Имя переключателя вместе с решётками: «#IsDeleted#».</summary>
    public static bool IsSwitch(string name) => name.Length > 2 && name[0] == '#' && name[^1] == '#';

    /// <summary>Параметры текста и следом его переключатели — всё, что показывается перед запуском.</summary>
    public static IReadOnlyList<string> WithSwitches(IEnumerable<string> parameters, ConditionalLayout layout) =>
        parameters.Concat(layout.Switches).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    [GeneratedRegex(@"#([\p{L}_][\p{L}\p{Nd}_]*)#")]
    private static partial Regex SwitchPattern();

    private enum Marker
    {
        None,
        Line,
        Open,
        Close
    }

    public static ConditionalLayout Find(string sql)
    {
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        var errors = new List<SqlViolation>();
        var parts = new List<(int First, int Last, bool IsLine)>();
        var partSwitches = new List<List<string>>();
        var open = new Stack<(int Line, List<string> Switches)>();
        var switches = new List<string>();
        var codeLines = new HashSet<int>();
        var variables = new List<(string Name, int Line)>();

        foreach (var token in tokens)
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.WhiteSpace or TSqlTokenType.EndOfFile or TSqlTokenType.MultilineComment:
                    continue;
                case TSqlTokenType.SingleLineComment:
                    var marker = Kind(token.Text, out var rest);
                    var named = marker is Marker.Line or Marker.Open ? Switches(rest, token.Line, errors) : [];
                    foreach (var name in named.Where(n => !switches.Contains(n, StringComparer.OrdinalIgnoreCase)))
                        switches.Add(name);
                    switch (marker)
                    {
                        case Marker.Line:
                            if (!codeLines.Contains(token.Line))
                            {
                                errors.Add(new SqlViolation(token.Line, "пометка «--?» стоит на строке без кода; для нескольких строк используйте «--?{» … «--?}»"));
                            }
                            else
                            {
                                parts.Add((token.Line, token.Line, true));
                                partSwitches.Add(named);
                            }

                            break;
                        case Marker.Open:
                            open.Push((token.Line, named));
                            break;
                        case Marker.Close:
                            if (open.Count == 0)
                            {
                                errors.Add(new SqlViolation(token.Line, "«--?}» без открывающей «--?{»"));
                            }
                            else
                            {
                                var (first, own) = open.Pop();
                                parts.Add((first, token.Line, false));
                                partSwitches.Add(own);
                            }

                            break;
                    }

                    continue;
                case TSqlTokenType.Variable when !token.Text.StartsWith("@@", StringComparison.Ordinal):
                    variables.Add((token.Text, token.Line));
                    break;
            }

            codeLines.Add(token.Line);
        }

        foreach (var (line, _) in open)
            errors.Add(new SqlViolation(line, "«--?{» не закрыта пометкой «--?}»"));

        // Параметр принадлежит самой внутренней части: строка с «--?» внутри блока — своя часть.
        int? Owner(int line)
        {
            int? best = null;
            for (var i = 0; i < parts.Count; i++)
            {
                var part = parts[i];
                if (line < part.First || line > part.Last)
                    continue;
                if (best is not { } b || Inner(part, parts[b]))
                    best = i;
            }

            return best;
        }

        // Переключатель принадлежит той части, у пометки которой он написан.
        var owned = partSwitches.Select(own => new List<string>(own)).ToList();
        var outside = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, line) in variables)
        {
            if (Owner(line) is { } owner)
            {
                if (!owned[owner].Contains(name, StringComparer.OrdinalIgnoreCase))
                    owned[owner].Add(name);
            }
            else
            {
                outside.Add(name);
            }
        }

        var result = new List<ConditionalPart>();
        for (var i = 0; i < parts.Count; i++)
        {
            if (owned[i].Count == 0)
                errors.Add(new SqlViolation(parts[i].First, parts[i].IsLine
                    ? "в строке с «--?» нет параметра; без параметра укажите переключатель: «--? #Имя#»"
                    : "в блоке «--?{» … «--?}» нет своих параметров; без параметра укажите переключатель: «--?{ #Имя#»"));
            result.Add(new ConditionalPart(parts[i].First, parts[i].Last, owned[i]));
        }

        var optional = owned.SelectMany(o => o).Where(n => !outside.Contains(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new ConditionalLayout(
            result.OrderBy(p => p.FirstLine).ToList(),
            errors.Distinct().OrderBy(e => e.Line).ToList(),
            optional,
            switches);
    }

    /// <summary>Текст без частей выключенных параметров (см. <see cref="ConditionalLayout.Apply"/>).</summary>
    public static string Apply(string sql, IEnumerable<string> disabled) => Find(sql).Apply(sql, disabled);

    /// <summary>
    /// Текст без пометок «--?» (вместе с переключателями и всем, что после них в строке). Строка из одной
    /// пометки убирается целиком. Сами условные части остаются — убирает их <see cref="ConditionalLayout.Preview"/>.
    /// </summary>
    public static string StripMarkers(string sql)
    {
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        var result = new System.Text.StringBuilder(sql.Length);
        var copied = 0;
        foreach (var token in tokens.Where(t => t.TokenType == TSqlTokenType.SingleLineComment
                                                && Kind(t.Text, out _) != Marker.None))
        {
            var start = token.Offset;
            var end = start + token.Text.TrimEnd('\r', '\n').Length;
            while (start > copied && sql[start - 1] is ' ' or '\t')
                start--;

            // Кроме пометки в строке ничего нет — убираем строку вместе с переводом строки.
            if (start == 0 || sql[start - 1] == '\n')
            {
                if (end < sql.Length && sql[end] == '\r')
                    end++;
                if (end < sql.Length && sql[end] == '\n')
                    end++;
            }

            result.Append(sql, copied, start - copied);
            copied = end;
        }

        return result.Append(sql, copied, sql.Length - copied).ToString();
    }

    private static bool Inner((int First, int Last, bool IsLine) part, (int First, int Last, bool IsLine) than) =>
        part.Last - part.First < than.Last - than.First
        || part.Last - part.First == than.Last - than.First && part.IsLine && !than.IsLine;

    private static Marker Kind(string comment, out string rest)
    {
        rest = string.Empty;
        // Только «--?» вплотную: обычный комментарий «-- ?» пометкой не считается.
        if (comment.Length < 3 || comment[2] != '?')
            return Marker.None;
        rest = comment[3..].TrimStart();
        if (rest.StartsWith('{') || rest.StartsWith('}'))
        {
            var kind = rest[0] == '{' ? Marker.Open : Marker.Close;
            rest = rest[1..];
            return kind;
        }

        return Marker.Line;
    }

    /// <summary>Переключатели «#Имя#» после пометки; прочий текст — просто комментарий.</summary>
    private static List<string> Switches(string text, int line, List<SqlViolation> errors)
    {
        var names = new List<string>();
        foreach (Match match in SwitchPattern().Matches(text))
        {
            if (!names.Contains(match.Value, StringComparer.OrdinalIgnoreCase))
                names.Add(match.Value);
        }

        if (SwitchPattern().Replace(text, string.Empty).Contains('#'))
            errors.Add(new SqlViolation(line, "имя переключателя пишется как #Имя# (буквы, цифры, «_»)"));
        return names;
    }
}

using System.Text;
using System.Text.RegularExpressions;
using AutoProdScripts.Core.Completion;
using AutoProdScripts.Core.Sql;

namespace AutoProdScripts.Core.Chains;

/// <param name="Name">Имя без скобок: «UserID» или «@NewPhone».</param>
/// <param name="Length">Вместе со скобками.</param>
public sealed record TemplatePlaceholder(string Name, int Start, int Length);

/// <summary>
/// SQL-шаблон шага «Формирование SQL»: обычный текст с плейсхолдерами «{{Имя}}». На место каждого встаёт
/// готовый литерал вместе с кавычками. В комментариях плейсхолдеры не ищутся: там они остаются текстом.
/// </summary>
public sealed partial class SqlTemplate
{
    private const int MaxNameLength = 128;

    [GeneratedRegex(@"^@?[\p{L}\p{Nd}_#$][\p{L}\p{Nd}_@#$ ]*$")]
    private static partial Regex NamePattern();

    private readonly bool _declares;

    private SqlTemplate(string text, IReadOnlyList<TemplatePlaceholder> placeholders, IReadOnlyList<SqlViolation> errors, bool declares)
    {
        Text = text;
        Placeholders = placeholders;
        Errors = errors;
        _declares = declares;
    }

    public string Text { get; }

    public IReadOnlyList<TemplatePlaceholder> Placeholders { get; }

    /// <summary>Ошибки в самих плейсхолдерах. Пока они есть, скрипт не формируется.</summary>
    public IReadOnlyList<SqlViolation> Errors { get; }

    /// <summary>Разные имена в порядке появления; регистр не различается.</summary>
    public IReadOnlyList<string> Names =>
        Placeholders.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static SqlTemplate Parse(string text)
    {
        var placeholders = new List<TemplatePlaceholder>();
        var errors = new List<SqlViolation>();
        var tokens = SqlLexer.Lex(text);
        var position = 0;

        void Error(int offset, string message) => errors.Add(new SqlViolation(1 + text.AsSpan(0, offset).Count('\n'), message));

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            // Имя плейсхолдера лексер тоже разбил на токены — они уже учтены.
            if (token.Start < position)
                continue;

            if (token.Kind == TokenKind.Comment)
            {
                // Сервер считает вложенные комментарии, лексер — нет: значение оказалось бы внутри комментария.
                if (token.Text.StartsWith("/*") && token.Text.IndexOf("/*", 2, StringComparison.Ordinal) >= 0)
                    Error(token.Start, "вложенные комментарии /* /* в шаблоне не поддерживаются");
                continue;
            }

            if (token.Kind is TokenKind.String or TokenKind.Bracket or TokenKind.Quoted)
            {
                if (token.Text.IndexOf("{{", StringComparison.Ordinal) is >= 0 and var inner)
                {
                    Error(token.Start + inner, token.Kind == TokenKind.String
                        ? "плейсхолдер стоит внутри строки в кавычках. Уберите кавычки: они подставятся сами"
                        : "плейсхолдер стоит внутри имени. Подставить можно только значение, а не имя таблицы или колонки");
                }

                continue;
            }

            if (token.Text != "{" || i + 1 >= tokens.Count || tokens[i + 1].Text != "{" || tokens[i + 1].Start != token.End)
                continue;

            var open = token.Start;
            var line = text.IndexOf('\n', open);
            var close = text.IndexOf("}}", open + 2, (line < 0 ? text.Length : line) - open - 2, StringComparison.Ordinal);
            if (close < 0)
            {
                Error(open, "плейсхолдер не закрыт: нужно {{Имя}} в одной строке");
                break;
            }

            var name = text[(open + 2)..close].Trim();
            position = close + 2;
            if (name.Length > MaxNameLength || !NamePattern().IsMatch(name))
            {
                Error(open, name.Length == 0
                    ? "пустой плейсхолдер: нужно {{Имя}}"
                    : "недопустимое имя плейсхолдера: годятся буквы, цифры, пробел и «_». Колонку с другим именем выберите в настройке шага");
                // Кавычка в имени сбила бы разбор всего остального.
                break;
            }

            if (open > 0 && Sticks(text[open - 1]) || position < text.Length && Sticks(text[position]))
                Error(open, $"{{{{{name}}}}} нужно отделить пробелом: значение склеилось бы с соседним текстом");
            placeholders.Add(new TemplatePlaceholder(name, open, position - open));
        }

        var declares = tokens.Any(t => t.Kind == TokenKind.Word && t.Text.Equals("DECLARE", StringComparison.OrdinalIgnoreCase));
        return new SqlTemplate(text, placeholders, errors, declares);
    }

    private static bool Sticks(char c) => SqlLexer.IsWordChar(c) || c is '\'' or '"' or '[' or ']' or '{' or '}' or '.';

    /// <summary>
    /// Шаблон с числами на месте плейсхолдеров: длина та же, поэтому строки и колонки ошибок совпадают с редактором.
    /// </summary>
    public string Sample() => Replace((_, p) => "0".PadRight(p.Length));

    /// <summary>Всё, что не так с шаблоном самим по себе: плейсхолдеры, затем синтаксис SQL.</summary>
    /// <param name="repeated">Набор команд будет повторяться — по одному на строку данных.</param>
    public IReadOnlyList<SqlViolation> Check(bool repeated)
    {
        if (Errors.Count > 0)
            return Errors;
        if (Placeholders.Count == 0)
            return [new SqlViolation(1, "в шаблоне нет ни одного плейсхолдера {{Имя}}")];

        // Кое-где годится только строка, кое-где — только число; шаблон плох, если не подходит ничего.
        string[] samples = [Sample(), Replace((_, p) => "N'" + new string('x', p.Length - 3) + "'")];
        var errors = samples.Select(SqlSyntax.Check).ToList();
        var good = errors.FindIndex(e => e.Count == 0);
        if (good < 0)
            return errors[0].Select(e => new SqlViolation(e.Line, e.Message)).ToList();

        return repeated && SqlSyntax.Check(Join([samples[good], samples[good]])).Count > 0
            ? [new SqlViolation(1 + Text.TrimEnd().AsSpan().Count('\n'),
                "поставьте «;» в конце шаблона: для нескольких строк данных команды идут одна за другой")]
            : [];
    }

    /// <param name="literal">Готовый литерал по имени плейсхолдера.</param>
    public string Fill(Func<string, string> literal) => Replace((previous, p) =>
    {
        var value = literal(p.Name);
        // «x -{{N}}» при отрицательном N превратилось бы в комментарий «--».
        return previous == '-' && value.StartsWith('-') ? " " + value : value;
    });

    /// <summary>Наборы команд одним скриптом. С DECLARE — через GO: иначе переменная объявлена дважды.</summary>
    public string Join(IEnumerable<string> blocks)
    {
        var line = Environment.NewLine;
        return string.Join(_declares ? $"{line}GO{line}" : line + line, blocks.Select(b => b.TrimEnd().TrimStart('\r', '\n')));
    }

    private string Replace(Func<char, TemplatePlaceholder, string> value)
    {
        var result = new StringBuilder(Text.Length);
        var position = 0;
        foreach (var placeholder in Placeholders)
        {
            result.Append(Text, position, placeholder.Start - position);
            result.Append(value(placeholder.Start > 0 ? Text[placeholder.Start - 1] : ' ', placeholder));
            position = placeholder.Start + placeholder.Length;
        }

        return result.Append(Text, position, Text.Length - position).ToString();
    }
}

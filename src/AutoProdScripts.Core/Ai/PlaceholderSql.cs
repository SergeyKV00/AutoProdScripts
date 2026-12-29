using System.Text;
using System.Text.RegularExpressions;
using AutoProdScripts.Core.Execution;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <param name="Value">Настоящее значение: только в поле параметра на этом компьютере. null — метка не из этого диалога.</param>
public sealed record PlaceholderValue(string Name, SqlParameterKind Kind, string? Value)
{
    // Случайный вывод записи в лог не должен раскрыть значение.
    public override string ToString() => Name;
}

/// <param name="Sql">Вместо меток — параметры; настоящих значений в тексте нет.</param>
public sealed record PlaceholderScript(string Sql, IReadOnlyList<PlaceholderValue> Values);

/// <summary>Готовит SQL из ответа модели для вкладки: метки становятся параметрами, а значения передаются отдельно от текста.</summary>
public static class PlaceholderSql
{
    /// <param name="current">Параметры вкладки и их значения: одинаковое имя с другим значением занимать нельзя.</param>
    public static PlaceholderScript ToParameters(string sql, PlaceholderMap map, IReadOnlyDictionary<string, string>? current = null)
    {
        var labels = PlaceholderMap.Label().Matches(sql);
        if (labels.Count == 0)
            return new PlaceholderScript(sql, []);

        // Фигурные скобки вне строк сбивают лексер: на их месте — имя той же длины.
        var readable = PlaceholderMap.Label().Replace(sql, m => new string('_', m.Length));
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(readable), out _)
            .Where(t => !string.IsNullOrEmpty(t.Text)).ToList();
        var taken = tokens.Where(t => t.TokenType == TSqlTokenType.Variable).Select(t => t.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, PlaceholderValue>(StringComparer.Ordinal);

        string Parameter(string label, bool unicode)
        {
            if (values.TryGetValue(label, out var known))
                return known.Name;
            var value = map.Find(label);
            var name = "@" + label.Trim('{', '}');
            for (var i = 2; taken.Contains(name) || current is not null && current.TryGetValue(name, out var old) && old != value; i++)
                name = $"@{label.Trim('{', '}')}_{i}";
            taken.Add(name);
            var kind = unicode || value?.All(char.IsAscii) != true ? SqlParameterKind.NVarChar : SqlParameterKind.VarChar;
            values[label] = new PlaceholderValue(name, kind, value);
            return name;
        }

        var result = new StringBuilder();
        var at = 0;
        foreach (var token in tokens)
        {
            var inside = labels.Where(l => l.Index >= token.Offset && l.Index + l.Length <= token.Offset + token.Text.Length).ToList();
            // В комментариях и именах метка остаётся: выполнению она не мешает или ошибка видна сразу.
            if (inside.Count == 0 || token.TokenType is TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment or TSqlTokenType.QuotedIdentifier)
                continue;
            result.Append(sql, at, token.Offset - at);
            var text = sql.Substring(token.Offset, token.Text.Length);
            at = token.Offset + token.Text.Length;
            var quote = text.IndexOf('\'');
            if (token.TokenType is not (TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral or TSqlTokenType.AsciiStringOrQuotedIdentifier) || quote < 0)
            {
                result.Append(PlaceholderMap.Label().Replace(text, m => Parameter(m.Value, unicode: false)));
                continue;
            }

            // 'до {{ФИО_1}} после' → ('до ' + @ФИО_1 + ' после')
            var prefix = text[..quote];
            var body = text[(quote + 1)..^1];
            var parts = new List<string>();
            var from = 0;
            foreach (Match label in PlaceholderMap.Label().Matches(body))
            {
                if (label.Index > from)
                    parts.Add($"{prefix}'{body[from..label.Index]}'");
                parts.Add(Parameter(label.Value, prefix.Length > 0));
                from = label.Index + label.Length;
            }

            if (from < body.Length)
                parts.Add($"{prefix}'{body[from..]}'");
            result.Append(parts.Count == 1 ? parts[0] : $"({string.Join(" + ", parts)})");
        }

        return new PlaceholderScript(result.Append(sql, at, sql.Length - at).ToString(), values.Values.ToList());
    }
}

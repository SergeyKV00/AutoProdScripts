using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <param name="Start">Место в исходном тексте.</param>
/// <param name="CanRestore">Пользователь может отправить значение как есть (<see cref="PlaceholderMap.Allow"/>).</param>
public sealed record MessageReplacement(int Start, int Length, PlaceholderKind Kind, string Label, bool CanRestore);

/// <param name="Text">Обезличенный текст; null — отправлять нельзя, причина в <paramref name="Blocked"/>.</param>
public sealed record FilteredMessage(string? Text, IReadOnlyList<MessageReplacement> Replacements, string? Blocked = null);

/// <summary>
/// Обезличивает всё, что уходит модели или пишется в историю диалога. Не зависит от того, местная модель или облачная.
/// Узнаёт данные по виду и по словам рядом; фамилию без контекста не узнаёт — для неё есть <see cref="PlaceholderMap.Hide"/>.
/// </summary>
public static partial class MessagePrivacyFilter
{
    public const string SecretBlocked = "В тексте похоже на пароль, ключ доступа или строку подключения. Уберите их: такое сообщение не отправляется.";

    private const string Hidden = "[скрыто]";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string PasswordWord = @"(?<![\p{L}\p{N}])(парол\w*|password|passwd|pwd|passphrase|api[\s_\-]?key|access[\s_\-]?key|client[\s_\-]?secret|secret|секрет\w*|token|токен|ключ\s+(доступа|api)|құпиясөз\w*)";
    private const string Date = @"(\d{1,2}[./\-]\d{1,2}[./\-]\d{2,4}|\d{4}[./\-]\d{1,2}[./\-]\d{1,2}|\d{1,2}\s+\p{L}{3,9}\s+\d{4})";

    // «Пароль: значение»; параметр @p, метка и пустое значение — не пароль.
    [GeneratedRegex(PasswordWord + @"\s*(:|-|это|is)\s*(?!@|\{\{|<|\[)[""'«]?[^\s""'»]{4,200}", Options)]
    private static partial Regex PasswordInText();

    // Password = 'значение' или Password=qwerty1; сравнение с другой колонкой пропускается.
    [GeneratedRegex(PasswordWord + @"\]?\s*=\s*(N?'(?!\{\{)[^']{1,200}'|""[^""]{1,200}""|(?=[^\s;,)]{0,200}[\d!#$%^&*])(?![@\[{])[^\s;,)]{4,200}|[^\s;'""@\[{(]{3,200}(?=\s{0,5};))", Options)]
    private static partial Regex PasswordAssigned();

    [GeneratedRegex(@"(?<!\w)(server|data\s+source|address|addr|network\s+address|host)\s{0,5}=[^;\r\n]{1,200};[^\r\n]{0,300}?(database|initial\s+catalog|user\s*id|uid|username|integrated\s+security|trusted_connection|password|pwd)\s*=", Options)]
    private static partial Regex ConnectionString();

    [GeneratedRegex(@"(?<!\w)\w{1,20}://[^\s/:@]{1,100}:[^\s/@]{1,200}@", Options)]
    private static partial Regex UrlPassword();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PrivateKey();

    [GeneratedRegex(@"(?<!\p{L})(дата\s+рожд\w*|д\.?\s?р\.?|родил\w*|рожден\w*|рождён\w*|туған\s+күн\w*|birth\s*\w*|dob|born)[^\d\r\n]{0,20}(?<value>" + Date + @")|(?<value>" + Date + @")\s*(г\.?\s?р\.?|года?\s+рожд\w*)", Options)]
    private static partial Regex BirthDate();

    [GeneratedRegex(@"(?<!\p{L})(паспорт\w*|удостоверен\w*|уд\.?\s*(личности|л\.)|документ\w*|полис\w*|снилс|куәлік\w*|passport|id\s+card)[^\d\r\n]{0,25}?(?<value>(?<!\p{L})(\p{Lu}{1,2}\s?)?\d[\d \-]{4,14}\d)", Options)]
    private static partial Regex Document();

    // Регистр важен: имя начинается с заглавной.
    [GeneratedRegex(@"(?<!\p{L})([Пп]ациент\p{L}*|[Вв]рач\p{L}*|[Дд]октор\p{L}*|[Сс]отрудник\p{L}*|[Кк]лиент\p{L}*|[Гг]раждан\p{L}*|[Фф]амили\p{L}*|ФИО|[Зз]овут|[Нн]ауқас\p{L}*|[Рр]одственник\p{L}*|FIO|fio)[\s:\-—]+(?<value>[А-ЯЁӘҒҚҢӨҰҮҺІ]\p{Ll}+(\s+[А-ЯЁӘҒҚҢӨҰҮҺІ](\p{Ll}+|\.)){0,2}(\s?[А-ЯЁӘҒҚҢӨҰҮҺІ]\.)?)|(?<value>(?<!\p{L})\p{Lu}\p{Ll}+\s+\p{Lu}\.\s?\p{Lu}\.)")]
    private static partial Regex NameByContext();

    [GeneratedRegex(@"(?<![\p{L}\p{N}_.])\d{9,}(?![\p{L}\p{N}_])")]
    private static partial Regex LongNumber();

    // ИИН, записанный с пробелами или дефисами: верный контрольный разряд отсекает случайные числа.
    [GeneratedRegex(@"(?<!\d)\d(?:[ \-]?\d){11}(?!\d)")]
    private static partial Regex SpacedIin();

    // Фрагмент SQL внутри обычного текста: Iin = '…', LastName LIKE N'…'.
    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(?<name>[\p{L}_@#][\p{L}\p{N}_]{0,127})\]?\s*(=|<>|!=|>=?|<=?|\blike\b|\bin\s*\()\s*(?<value>N?'(?:[^']|'')*'|\d+)", Options)]
    private static partial Regex Comparison();

    [GeneratedRegex(@"```(?:sql|tsql|t-sql)?[ \t]*\r?\n(?<sql>.*?)```", RegexOptions.Singleline | Options)]
    private static partial Regex SqlBlock();

    /// <summary>Сообщение пользователя: обычный текст, в котором может быть SQL.</summary>
    public static FilteredMessage Filter(string text, PlaceholderMap map)
    {
        map.Reserve(text);
        return Check(text, map);
    }

    private static FilteredMessage Check(string text, PlaceholderMap map) =>
        HasSecret(text) ? new FilteredMessage(null, [], SecretBlocked) : Replace(text, map);

    /// <summary>Замены в тексте, где секретов уже нет.</summary>
    private static FilteredMessage Replace(string text, PlaceholderMap map)
    {
        var found = Find(text, map);
        foreach (Match block in SqlBlock().Matches(text))
        {
            var sql = block.Groups["sql"];
            if (string.IsNullOrWhiteSpace(sql.Value))
                continue;
            found.AddRange(FindInSql(sql.Value).Select(f => f with { Start = f.Start + sql.Index }));
        }

        return Apply(text, found, map);
    }

    /// <summary>SQL из редактора: дополнительно скрываются значения рядом с личными колонками.</summary>
    public static FilteredMessage FilterSql(string sql, PlaceholderMap map)
    {
        if (HasSecret(sql))
            return new FilteredMessage(null, [], SecretBlocked);
        map.Reserve(sql);
        return Apply(sql, [.. Find(sql, map), .. FindInSql(sql)], map);
    }

    /// <summary>Текст модели или инструмента: не блокируется, секреты заменяются на «[скрыто]».</summary>
    public static string Clean(string text, PlaceholderMap map)
    {
        if (HasSecret(text))
        {
            text = AiPersonalFormats.HasSecret(text) ? AiPersonalFormats.ReplaceSecrets(text, Hidden) : text;
            foreach (var pattern in new[] { PasswordInText(), PasswordAssigned(), ConnectionString(), UrlPassword(), PrivateKey() })
                text = pattern.Replace(text, Hidden);
            // Осталось неузнанное сочетание — лучше потерять текст целиком.
            if (HasSecret(text))
                return Hidden;
        }

        map.Reserve(text);
        return Replace(text, map).Text!;
    }

    /// <summary>Ответ инструмента или аргументы вызова: проверяется каждое значение, числа и строки остаются на местах.</summary>
    public static JsonNode? CleanJson(JsonNode? node, PlaceholderMap map)
    {
        switch (node)
        {
            case JsonObject item:
                return new JsonObject(item.Select(p => KeyValuePair.Create(Clean(p.Key, map), CleanJson(p.Value, map))).DistinctBy(p => p.Key));
            case JsonArray list:
                return new JsonArray(list.Select(i => CleanJson(i, map)).ToArray());
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                // Числа в строках ответа — обычные идентификаторы: личные колонки уже обезличены.
                return Clean(text, map) is var clean && clean == text ? value.DeepClone() : JsonValue.Create(clean);
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
                var number = value.ToJsonString();
                if (PersonalNumber(number) is { } kind)
                    return JsonValue.Create(map.Get(kind, number));
                return map.Known().FirstOrDefault(k => k.Value == number).Label is { } label ? JsonValue.Create(label) : value.DeepClone();
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Можно ли отправить текст как есть. Последняя проверка перед сетью; номера меток из примеров в правилах не занимает.</summary>
    internal static bool IsClean(string text, PlaceholderMap map) => Check(text, map) is { Text: not null, Replacements.Count: 0 };

    public static bool HasSecret(string text) =>
        AiPersonalFormats.HasSecret(text) || PasswordInText().IsMatch(text) || PasswordAssigned().IsMatch(text)
        || ConnectionString().IsMatch(text) || UrlPassword().IsMatch(text) || PrivateKey().IsMatch(text);

    private static PlaceholderKind? PersonalNumber(string digits) =>
        PersonalDataPatterns.IsIin(digits) ? PlaceholderKind.ИИН : PersonalDataPatterns.IsCard(digits) ? PlaceholderKind.КАРТА : null;

    private sealed record Found(int Start, int Length, PlaceholderKind Kind)
    {
        public int End => Start + Length;
    }

    private static List<Found> Find(string text, PlaceholderMap map)
    {
        var found = new List<Found>();
        void Add(Capture match, PlaceholderKind kind) => found.Add(new Found(match.Index, match.Length, kind));
        void Values(Regex pattern, PlaceholderKind kind)
        {
            foreach (Match match in pattern.Matches(text))
                if (match.Groups["value"].Length > 0)
                    Add(match.Groups["value"], kind);
        }

        foreach (var match in AiPersonalFormats.LongNumberMatches(text))
            if (PersonalNumber(string.Concat(match.Value.Where(char.IsAsciiDigit))) is { } kind)
                Add(match, kind);
        foreach (Match match in SpacedIin().Matches(text))
            if (PersonalDataPatterns.IsIin(string.Concat(match.Value.Where(char.IsAsciiDigit))))
                Add(match, PlaceholderKind.ИИН);
        foreach (var match in AiPersonalFormats.Emails(text))
            Add(match, PlaceholderKind.ПОЧТА);
        foreach (var match in AiPersonalFormats.Phones(text))
            Add(match, PlaceholderKind.ТЕЛЕФОН);
        foreach (var match in PersonalDataPatterns.FullNames(text))
            Add(match, PlaceholderKind.ФИО);
        Values(NameByContext(), PlaceholderKind.ФИО);
        Values(BirthDate(), PlaceholderKind.ДАТА_РОЖДЕНИЯ);
        Values(Document(), PlaceholderKind.ДОКУМЕНТ);
        foreach (Match match in Comparison().Matches(text))
            if (PersonalDataPatterns.ProtectedName(match.Groups["name"].Value.TrimStart('@', '#')) is { } personal)
                AddLiteral(found, match.Groups["value"].Index, match.Groups["value"].Value, personal);
        foreach (Match match in LongNumber().Matches(text))
            Add(match, PlaceholderKind.ЧИСЛО);
        // То, что уже скрыто в этом диалоге, не должно вернуться в другом месте.
        foreach (var (value, _) in map.Known())
            for (var at = 0; (at = text.IndexOf(value, at, StringComparison.OrdinalIgnoreCase)) >= 0; at += value.Length)
                if (!IsInsideWord(text, at, value.Length))
                    found.Add(new Found(at, value.Length, PlaceholderKind.СКРЫТО));
        return found;
    }

    private static bool IsInsideWord(string text, int start, int length) =>
        start > 0 && char.IsLetterOrDigit(text[start - 1]) && char.IsLetterOrDigit(text[start])
        || start + length < text.Length && char.IsLetterOrDigit(text[start + length]) && char.IsLetterOrDigit(text[start + length - 1]);

    private static FilteredMessage Apply(string text, List<Found> found, PlaceholderMap map)
    {
        // Занятые места: метки, а затем уже выбранные совпадения.
        var taken = new bool[text.Length];
        foreach (Match label in PlaceholderMap.Label().Matches(text))
            Array.Fill(taken, true, label.Index, label.Length);
        var known = map.Known().ToDictionary(k => k.Value, k => k.Label, StringComparer.OrdinalIgnoreCase);
        var result = new StringBuilder();
        var replacements = new List<MessageReplacement>();
        var at = 0;
        // Обязательные виды и более длинные совпадения — первыми; пересекающиеся с ними пропускаются.
        var chosen = new List<Found>();
        foreach (var item in found.OrderByDescending(f => PlaceholderMap.IsMandatory(f.Kind)).ThenByDescending(f => f.Length).ThenBy(f => f.Kind))
        {
            if (item.Length == 0 || taken.AsSpan(item.Start, item.Length).Contains(true)
                || !PlaceholderMap.IsMandatory(item.Kind) && map.IsAllowed(text.Substring(item.Start, item.Length)))
                continue;
            chosen.Add(item);
            Array.Fill(taken, true, item.Start, item.Length);
        }

        foreach (var item in chosen.OrderBy(c => c.Start))
        {
            var value = text.Substring(item.Start, item.Length);
            var label = !PlaceholderMap.IsMandatory(item.Kind) && known.TryGetValue(value.Trim(), out var old) ? old : map.Get(item.Kind, value);
            replacements.Add(new MessageReplacement(item.Start, item.Length, item.Kind, label, !PlaceholderMap.IsMandatory(item.Kind)));
            result.Append(text, at, item.Start - at).Append(label);
            at = item.End;
        }

        return new FilteredMessage(result.Append(text, at, text.Length - at).ToString(), replacements);
    }

    // Кавычки остаются: SQL с меткой внутри должен читаться как SQL.
    private static void AddLiteral(List<Found> found, int start, string literal, PersonalKind personal)
    {
        var quote = literal.IndexOf('\'');
        var (from, length) = quote < 0 ? (start, literal.Length) : (start + quote + 1, literal.Length - quote - 2);
        if (length <= 0)
            return;
        // Вид — по колонке, но пользователь может вернуть значение: настоящие ИИН и телефоны найдены раньше по их виду.
        found.Add(new Found(from, length, personal == PersonalKind.Person ? PlaceholderKind.ФИО : PlaceholderKind.ЗНАЧЕНИЕ));
    }

    private static List<Found> FindInSql(string sql)
    {
        var found = new List<Found>();
        TSqlFragment? script = null;
        IList<ParseError> errors = [];
        if (!SqlComplexity.IsTooComplex(sql))
            script = new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out errors);
        if (script is null || errors.Count > 0)
        {
            // Не разобрано — неизвестно, что рядом с чем: скрываются все строки.
            foreach (var token in new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _))
                if (token.TokenType is TSqlTokenType.AsciiStringLiteral or TSqlTokenType.UnicodeStringLiteral or TSqlTokenType.AsciiStringOrQuotedIdentifier)
                    if (token.Text.Contains('\''))
                        AddLiteral(found, token.Offset, token.Text, PersonalKind.None);
            return found;
        }

        script.Accept(new LiteralVisitor(found, sql));
        return found;
    }

    /// <summary>Значения, которые сравниваются с личной колонкой, присваиваются ей или вставляются в неё.</summary>
    private sealed class LiteralVisitor(List<Found> found, string sql) : TSqlFragmentVisitor
    {
        public override void Visit(BooleanComparisonExpression node) => Pair(node.FirstExpression, node.SecondExpression);
        public override void Visit(LikePredicate node) => Pair(node.FirstExpression, node.SecondExpression);
        public override void Visit(BooleanTernaryExpression node) => Pair(node.FirstExpression, node.SecondExpression, node.ThirdExpression);
        public override void Visit(InPredicate node) => Pair([node.Expression, .. node.Values]);
        public override void Visit(AssignmentSetClause node) => Assign(node.Column?.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value ?? node.Variable?.Name, node.NewValue);
        public override void Visit(DeclareVariableElement node) => Assign(node.VariableName.Value, node.Value);
        public override void Visit(SetVariableStatement node) => Assign(node.Variable.Name, node.Expression);
        public override void Visit(SelectSetVariable node) => Assign(node.Variable.Name, node.Expression);

        // CASE Iin WHEN '…'
        public override void Visit(SimpleCaseExpression node) => Pair([node.InputExpression, .. node.WhenClauses.Select(w => w.WhenExpression)]);

        public override void Visit(InsertSpecification node)
        {
            var columns = node.Columns.Select(c => c.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value).ToList();
            switch (node.InsertSource)
            {
                case ValuesInsertSource values:
                    foreach (var row in values.RowValues)
                        Row(columns, row.ColumnValues);
                    break;
                case SelectInsertSource { Select: QuerySpecification query }:
                    Row(columns, query.SelectElements.Select(e => (e as SelectScalarExpression)?.Expression).ToList());
                    break;
            }
        }

        // Без списка колонок неизвестно, что куда вставляется: скрываются все строки.
        private void Row(List<string?> columns, IEnumerable<ScalarExpression?> values)
        {
            foreach (var (value, i) in values.Select((v, i) => (v, i)))
            {
                if (columns.Count == 0)
                    Literals(value, PersonalKind.None, textOnly: true);
                else
                    Assign(i < columns.Count ? columns[i] : null, value);
            }
        }

        private void Assign(string? name, TSqlFragment? value)
        {
            if (name is not null && PersonalDataPatterns.ProtectedName(name.TrimStart('@')) is { } personal)
                Literals(value, personal);
        }

        private void Pair(params TSqlFragment?[] parts)
        {
            var names = new NameVisitor();
            foreach (var part in parts)
                part?.Accept(names);
            if (names.Kind is not { } personal)
                return;
            foreach (var part in parts)
                Literals(part, personal);
        }

        private void Literals(TSqlFragment? part, PersonalKind personal, bool textOnly = false)
        {
            if (part is null)
                return;
            var visitor = new LiteralCollector();
            part.Accept(visitor);
            foreach (var literal in visitor.Items.Where(l => !textOnly || l is StringLiteral))
                AddLiteral(found, literal.StartOffset, sql.Substring(literal.StartOffset, literal.FragmentLength), personal);
        }
    }

    private sealed class NameVisitor : TSqlFragmentVisitor
    {
        public PersonalKind? Kind { get; private set; }
        public override void Visit(ColumnReferenceExpression node) => Check(node.MultiPartIdentifier?.Identifiers.LastOrDefault()?.Value);
        public override void Visit(VariableReference node) => Check(node.Name.TrimStart('@'));

        private void Check(string? name)
        {
            if (name is not null)
                Kind ??= PersonalDataPatterns.ProtectedName(name);
        }
    }

    private sealed class LiteralCollector : TSqlFragmentVisitor
    {
        public List<Literal> Items { get; } = [];

        public override void Visit(Literal node)
        {
            if (node is StringLiteral or IntegerLiteral or NumericLiteral or BinaryLiteral or MoneyLiteral or RealLiteral)
                Items.Add(node);
        }
    }
}

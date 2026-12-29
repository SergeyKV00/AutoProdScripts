using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Ai;

/// <summary>Чем было скрытое значение. Имя вида входит в метку: {{ИИН_1}}.</summary>
public enum PlaceholderKind
{
    ИИН,
    ПОЧТА,
    ТЕЛЕФОН,
    КАРТА,
    ФИО,
    ДАТА_РОЖДЕНИЯ,
    ДОКУМЕНТ,
    ЧИСЛО,

    /// <summary>Значение рядом с личной колонкой в SQL.</summary>
    ЗНАЧЕНИЕ,

    /// <summary>Скрыл сам пользователь.</summary>
    СКРЫТО
}

/// <summary>
/// Метки одного диалога и настоящие значения за ними. Живёт только в памяти: не пишется и не передаётся никуда.
/// Одинаковые значения получают одну метку. Метка без значения (из прошлого запуска или чужая) остаётся неизвестной навсегда.
/// </summary>
public sealed partial class PlaceholderMap
{
    /// <summary>Короче искать в любом тексте нельзя: «Ли» нашлось бы внутри других слов.</summary>
    private const int MinKnownLength = 4;

    [GeneratedRegex(@"\{\{(?<kind>ИИН|ПОЧТА|ТЕЛЕФОН|КАРТА|ФИО|ДАТА_РОЖДЕНИЯ|ДОКУМЕНТ|ЧИСЛО|ЗНАЧЕНИЕ|СКРЫТО)_(?<number>\d{1,6})\}\}")]
    internal static partial Regex Label();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private readonly object _gate = new();
    private readonly Dictionary<(PlaceholderKind, string), string> _labels = [];
    private readonly Dictionary<string, (PlaceholderKind Kind, string Value)> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<PlaceholderKind, int> _last = [];
    private readonly HashSet<string> _allowed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Эти виды скрываются всегда: пользователь не может отправить их как есть.</summary>
    public static bool IsMandatory(PlaceholderKind kind) =>
        kind is PlaceholderKind.ИИН or PlaceholderKind.ПОЧТА or PlaceholderKind.ТЕЛЕФОН or PlaceholderKind.КАРТА;

    /// <summary>Скрыть выбранное пользователем значение везде в этом диалоге.</summary>
    /// <returns>Метка.</returns>
    public string Hide(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || Label().IsMatch(value))
            throw new InvalidOperationException("Выделите текст, который нужно скрыть.");
        lock (_gate)
        {
            _allowed.Remove(Normalize(PlaceholderKind.СКРЫТО, value));
            return Get(PlaceholderKind.СКРЫТО, value);
        }
    }

    /// <summary>Пользователь решил отправить значение за меткой как есть.</summary>
    /// <returns>false — такое значение скрывается всегда или метка неизвестна.</returns>
    public bool Allow(string label)
    {
        lock (_gate)
        {
            if (!_values.TryGetValue(label, out var known) || IsMandatory(known.Kind))
                return false;
            _allowed.Add(Normalize(PlaceholderKind.СКРЫТО, known.Value));
            return true;
        }
    }

    internal bool IsAllowed(string value)
    {
        lock (_gate)
            return _allowed.Contains(Normalize(PlaceholderKind.СКРЫТО, value));
    }

    /// <summary>Метка значения: прежняя или новая.</summary>
    internal string Get(PlaceholderKind kind, string value)
    {
        lock (_gate)
        {
            var key = (kind, Normalize(kind, value));
            if (_labels.TryGetValue(key, out var label))
                return label;
            var number = _last[kind] = _last.GetValueOrDefault(kind) + 1;
            label = $"{{{{{kind}_{number}}}}}";
            _values[label] = (kind, kind is PlaceholderKind.ИИН or PlaceholderKind.КАРТА ? key.Item2 : value.Trim());
            return _labels[key] = label;
        }
    }

    /// <summary>Занять номера меток, которые встретились в тексте: новое значение не должно получить чужую метку.</summary>
    internal void Reserve(string text)
    {
        foreach (Match match in Label().Matches(text))
        {
            var kind = Enum.Parse<PlaceholderKind>(match.Groups["kind"].Value);
            lock (_gate)
                _last[kind] = Math.Max(_last.GetValueOrDefault(kind), int.Parse(match.Groups["number"].Value));
        }
    }

    /// <summary>Настоящее значение; null — метка не из этого диалога.</summary>
    internal string? Find(string label)
    {
        lock (_gate)
            return _values.TryGetValue(label, out var known) ? known.Value : null;
    }

    /// <summary>Скрытые значения, которые надо искать в любом тексте; разрешённые пользователем пропускаются.</summary>
    internal IReadOnlyList<(string Value, string Label)> Known()
    {
        lock (_gate)
        {
            return _values.Where(v => (v.Value.Kind == PlaceholderKind.СКРЫТО || v.Value.Value.Length >= MinKnownLength)
                                      && !_allowed.Contains(Normalize(PlaceholderKind.СКРЫТО, v.Value.Value)))
                .Select(v => (v.Value.Value, v.Key)).OrderByDescending(v => v.Value.Length).ToList();
        }
    }

    private static string Normalize(PlaceholderKind kind, string value)
    {
        switch (kind)
        {
            case PlaceholderKind.ИИН or PlaceholderKind.КАРТА:
                return string.Concat(value.Where(char.IsAsciiDigit));
            case PlaceholderKind.ТЕЛЕФОН:
                var digits = string.Concat(value.Where(char.IsAsciiDigit));
                return digits.Length == 11 && digits[0] == '8' ? "7" + digits[1..] : digits;
            default:
                return Spaces().Replace(value.Trim(), " ").ToUpperInvariant();
        }
    }
}

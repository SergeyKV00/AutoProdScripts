using System.Text.RegularExpressions;

namespace AutoProdScripts.Core.Ai;

/// <summary>Решает, что можно показать ИИ из колонки. Алиас на решение не влияет.</summary>
public sealed partial class ColumnClassifier
{
    /// <summary>Текст длиннее — свободный: в нём может оказаться что угодно.</summary>
    private const int LongText = 255;

    [GeneratedRegex(@"^\s*\[?(?<type>\w+)\]?\s*(\(\s*(?<size>\w+))?", RegexOptions.CultureInvariant)]
    private static partial Regex TypePattern();

    private readonly HashSet<ColumnOrigin> _exceptions;
    private readonly HashSet<ColumnOrigin> _masks;
    private readonly ILookup<ColumnOrigin, LearnedColumn> _learned;

    public ColumnClassifier(AiConnectionRule rule, IEnumerable<LearnedColumn> learned)
    {
        _exceptions = rule.Exceptions.Select(r => r.Origin).ToHashSet();
        _masks = rule.ForcedMasks.Select(r => r.Origin).ToHashSet();
        _learned = learned.ToLookup(c => c.Origin);
    }

    /// <summary>Колонка таблицы или представления сама по себе.</summary>
    public ColumnDecision Classify(SourceColumn column)
    {
        if (column.Forbidden)
            return new(AiColumnCategory.Undetermined, PersonalKind.None, AiColumnAction.Hide, "source:forbidden", AiConfidence.High);

        // У представления проверяются оба имени: своё и исходное.
        var names = new[] { column.Origin, column.Declared }.OfType<ColumnOrigin>().Distinct().ToList();
        var sensitive = names.SelectMany(SensitiveByName).FirstOrDefault();
        if (names.Any(_masks.Contains))
        {
            // Маска не должна ослаблять скрытие чувствительной колонки.
            return new(AiColumnCategory.Undetermined, PersonalKind.None,
                sensitive is null ? AiColumnAction.Mask : AiColumnAction.Hide, "policy:mask", AiConfidence.High);
        }

        if (column.Origin is not null && _exceptions.Contains(column.Origin))
            return new(AiColumnCategory.Ordinary, PersonalKind.None, AiColumnAction.Pass, "policy:exception", AiConfidence.High, true);

        if (sensitive is not null)
            return sensitive;

        var personal = names.SelectMany(PersonalByName).ToList();
        if (personal.Count > 0)
        {
            var kinds = personal.Select(p => p.Kind).Distinct().ToList();
            var first = personal[0];
            // Псевдоним — только при одной категории и известной настоящей колонке.
            return kinds.Count == 1 && kinds[0] != PersonalKind.Other && column is { Origin: not null, Computed: false }
                ? first with { Action = AiColumnAction.Pseudonym }
                : first with { Kind = kinds.Count == 1 ? kinds[0] : PersonalKind.Other, Action = AiColumnAction.Mask };
        }

        if (column.Origin is null)
            return Undetermined("source:unknown");
        if (column.Computed)
            return Undetermined("source:computed");
        return UndeterminedType(column.Type) is { } rule
            ? Undetermined(rule)
            : new(AiColumnCategory.Ordinary, PersonalKind.None, AiColumnAction.Pass, "none", AiConfidence.Low);
    }

    /// <summary>Колонка результата: из всех веток берётся самая строгая.</summary>
    public ColumnDecision Classify(ColumnLineage lineage)
    {
        var branches = lineage.Branches.Select(Classify).ToList();
        if (branches.Count == 0)
            return Undetermined("source:unknown");
        var strictest = branches.MaxBy(b => b.Action)!;
        if (strictest.Action == AiColumnAction.Pass)
            return strictest with { ExceptionApplied = branches.Any(b => b.ExceptionApplied) };
        if (strictest.Action == AiColumnAction.Pseudonym
            && branches.Any(b => b.Action != AiColumnAction.Pseudonym || b.Kind != strictest.Kind))
            return strictest with { Kind = PersonalKind.Other, Action = AiColumnAction.Mask, Rule = "union:mixed" };
        return strictest;
    }

    private ColumnDecision Classify(LineageBranch branch)
    {
        if (branch.Unknown)
            return Undetermined("source:unknown");
        var columns = branch.Columns.Select(Classify).ToList();
        if (branch.Direct)
            return columns.Count == 1 ? columns[0] : Undetermined("source:unknown");
        if (columns.All(c => c is { Action: AiColumnAction.Pass, ExceptionApplied: false }))
        {
            return new(AiColumnCategory.Ordinary, PersonalKind.None, AiColumnAction.Pass,
                columns.Count == 0 ? "expression:constant" : "expression:ordinary", AiConfidence.Low);
        }

        return columns.Any(c => c.Action == AiColumnAction.Hide)
            ? columns.First(c => c.Action == AiColumnAction.Hide)
            : Undetermined(columns.Any(c => c.ExceptionApplied) ? "expression:exception" : "expression:protected");
    }

    /// <summary>Уточнить решение по полученным значениям. Совпадение только усиливает защиту.</summary>
    /// <param name="lineage">Нужна, чтобы не выдать псевдоним выражению или константе.</param>
    internal ColumnDecision WithValues(ColumnDecision decision, ColumnLineage lineage, IReadOnlyList<ValueFinding> found)
    {
        if (decision.ExceptionApplied || decision.Action == AiColumnAction.Hide)
            return decision;

        if (found.FirstOrDefault(f => f.Category == AiColumnCategory.Sensitive) is { } secret)
            return new(secret.Category, secret.Kind, AiColumnAction.Hide, secret.Rule, secret.Confidence);
        if (found.Count == 0 || decision.Action != AiColumnAction.Pass)
            return decision;

        var kinds = found.Select(f => f.Kind).Distinct().ToList();
        var direct = lineage.Branches.Count > 0 && lineage.Branches.All(b =>
            b is { Direct: true, Unknown: false, Columns: [{ Origin: not null, Computed: false }] });
        return new(AiColumnCategory.Personal, kinds.Count == 1 ? kinds[0] : PersonalKind.Other,
            direct && kinds.Count == 1 ? AiColumnAction.Pseudonym : AiColumnAction.Mask, found[0].Rule, found[0].Confidence);
    }

    private IEnumerable<ColumnDecision> SensitiveByName(ColumnOrigin name)
    {
        var column = PersonalDataPatterns.Split(name.Column);
        var table = PersonalDataPatterns.Split(name.Table);
        foreach (var entry in ColumnNameDictionary.Sensitive)
        {
            if (PersonalDataPatterns.Contains(column, entry.Phrases))
                yield return Sensitive("name:" + entry.Rule, AiConfidence.High);
            else if (PersonalDataPatterns.Contains(table, entry.Phrases))
                yield return Sensitive("table:" + entry.Rule, AiConfidence.Medium);
        }

        foreach (var learned in _learned[name].Where(l => l.Category == AiColumnCategory.Sensitive))
            yield return Sensitive("learned:" + learned.Rule, AiConfidence.High);
    }

    private IEnumerable<ColumnDecision> PersonalByName(ColumnOrigin name)
    {
        var column = PersonalDataPatterns.Split(name.Column);
        var table = PersonalDataPatterns.Split(name.Table);
        var isReference = PersonalDataPatterns.Contains(table, ColumnNameDictionary.ReferenceTables);
        var isPerson = !isReference && PersonalDataPatterns.Contains(table, ColumnNameDictionary.PersonTables);

        // Просто Name: в таблице людей — ФИО, в справочнике — название.
        if (column.Count > 0 && column.All(ColumnNameDictionary.GenericNames.Contains) && (isPerson || isReference))
        {
            if (isPerson)
                yield return Personal(PersonalKind.Person, "context:person_name", AiConfidence.Medium);
        }
        else
        {
            var entries = ColumnNameDictionary.Personal.Where(e => PersonalDataPatterns.Contains(column, e.Phrases)).ToList();
            // EmailAddress — почта, а не адрес.
            if (entries.Any(e => e.Kind == PersonalKind.Email))
                entries.RemoveAll(e => e.Rule == "address");
            foreach (var entry in entries)
                yield return Personal(entry.Kind, "name:" + entry.Rule, AiConfidence.High);
        }

        foreach (var learned in _learned[name].Where(l => l.Category == AiColumnCategory.Personal))
            yield return Personal(learned.Kind, "learned:" + learned.Rule, AiConfidence.High);
    }

    private static string? UndeterminedType(string type)
    {
        var match = TypePattern().Match(type);
        var size = match.Groups["size"].Value;
        switch (match.Groups["type"].Value.ToLowerInvariant())
        {
            case "char" or "nchar" or "varchar" or "nvarchar":
                return size == "max" || !int.TryParse(size, out var length) || length > LongText ? "type:long_text" : null;
            case "bit" or "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney"
                or "real" or "float" or "date" or "time" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset"
                or "uniqueidentifier" or "sysname":
                return null;
            case "text" or "ntext":
                return "type:long_text";
            case "xml":
                return "type:xml";
            case "json":
                return "type:json";
            case "binary" or "varbinary" or "image" or "timestamp" or "rowversion":
                return "type:binary";
            default:
                return "type:unknown";
        }
    }

    private static ColumnDecision Undetermined(string rule) =>
        new(AiColumnCategory.Undetermined, PersonalKind.None, AiColumnAction.Mask, rule, AiConfidence.Low);

    private static ColumnDecision Sensitive(string rule, AiConfidence confidence) =>
        new(AiColumnCategory.Sensitive, PersonalKind.None, AiColumnAction.Hide, rule, confidence);

    private static ColumnDecision Personal(PersonalKind kind, string rule, AiConfidence confidence) =>
        new(AiColumnCategory.Personal, kind, AiColumnAction.Mask, rule, confidence);
}

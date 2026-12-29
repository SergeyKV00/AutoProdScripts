using System.Data;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Ai;

/// <summary>Как показана колонка. Значений здесь нет.</summary>
/// <param name="Sources">Исходные колонки; пусто — источник неизвестен или это выражение без колонок.</param>
public sealed record AiMaskedColumn(
    string Name, IReadOnlyList<ColumnOrigin> Sources, AiColumnCategory Category, string Rule, AiConfidence Confidence,
    AiColumnAction Action, bool ExceptionApplied);

/// <param name="Learned">Личные данные, найденные по значениям: колонки надо запомнить (<see cref="AiHistoryStore.Learn"/>).</param>
/// <param name="AlgorithmVersion">Версии псевдонимов; null — псевдонимов в ответе нет.</param>
public sealed record AiMaskedResult(
    IReadOnlyList<AiMaskedColumn> Columns, IReadOnlyList<object?[]> Rows, IReadOnlyList<LearnedColumn> Learned,
    int? AlgorithmVersion, int? KeyVersion);

/// <summary>Последний шаг перед ответом: заменяет защищённые значения. Непонятное скрывает.</summary>
/// <param name="pseudonyms">Вызывается, только если псевдонимы нужны.</param>
internal sealed class ResultMasker(ColumnClassifier classifier, Func<IPseudonymProvider> pseudonyms)
{
    public const string Hidden = "[скрыто]";

    public AiMaskedResult Mask(QueryResultSet result, IReadOnlyList<AiCheckedColumn> columns)
    {
        // Описание от другого результата применять нельзя: защита легла бы не на те колонки.
        var matches = result.Columns.Count == columns.Count
                      && result.Columns.Select((name, i) => IsSameName(name, columns[i].Lineage.Name, i)).All(same => same);
        var rows = result.Rows.Select(_ => new object?[result.Columns.Count]).ToList();
        var described = new List<AiMaskedColumn>();
        var learned = new List<LearnedColumn>();
        IPseudonymProvider? provider = null;

        for (var i = 0; i < result.Columns.Count; i++)
        {
            var lineage = matches ? columns[i].Lineage : ColumnLineage.UnknownColumn(result.Columns[i]);
            var findings = result.Rows.SelectMany(r => PersonalDataPatterns.Find(r[i])).Distinct().ToList();
            var decision = classifier.WithValues(matches ? columns[i].Decision : classifier.Classify(lineage), lineage, findings);
            if (!decision.ExceptionApplied && SingleSource(lineage) is { } source)
                learned.AddRange(findings.Select(f => new LearnedColumn(source, f.Category, f.Kind, f.Rule)));

            // Двоичное не передаётся и с исключением: вместо него пришла бы длина.
            if (decision.Action != AiColumnAction.Hide && IsBinary(result, i))
                decision = decision with { Action = AiColumnAction.Mask, Rule = "type:binary", ExceptionApplied = false };
            if (decision.Action == AiColumnAction.Pseudonym)
                provider ??= pseudonyms();

            for (var row = 0; row < rows.Count; row++)
            {
                var value = result.Rows[row][i];
                var isCut = result.TruncatedCells.Contains((row, i)) && !decision.ExceptionApplied;
                rows[row][i] = decision.Action switch
                {
                    AiColumnAction.Hide => Hidden,
                    _ when value is null => null,
                    AiColumnAction.Pass when !isCut => value,
                    AiColumnAction.Pseudonym when !isCut && ValueNormalizer.Normalize(decision.Kind, value) is { } normalized
                        => provider!.Create(decision.Kind, normalized),
                    _ => Hidden
                };
            }

            described.Add(new AiMaskedColumn(result.Columns[i],
                lineage.Branches.SelectMany(b => b.Columns).Select(c => c.Origin).OfType<ColumnOrigin>().Distinct().ToList(),
                decision.Category, decision.Rule, decision.Confidence, decision.Action, decision.ExceptionApplied));
        }

        return new AiMaskedResult(described, rows, learned, provider?.AlgorithmVersion, provider?.KeyVersion);
    }

    private static bool IsSameName(string actual, string expected, int index) =>
        expected.Length == 0 ? actual == $"(столбец {index + 1})" : string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static ColumnOrigin? SingleSource(ColumnLineage lineage) =>
        lineage.Branches is [{ Direct: true, Unknown: false, Columns: [{ Origin: { } origin }] }] ? origin : null;

    private static bool IsBinary(QueryResultSet result, int column) =>
        result.Rows.Any(r => r[column] is byte[])
        || result.Types is { } types && (column >= types.Count || types[column] is null
            or { DbType: SqlDbType.Binary or SqlDbType.VarBinary or SqlDbType.Image or SqlDbType.Timestamp });
}

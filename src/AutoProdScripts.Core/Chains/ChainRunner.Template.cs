using System.Data;
using AutoProdScripts.Core.Execution;

namespace AutoProdScripts.Core.Chains;

// Шаг «Формирование SQL»: только текст из уже полученных данных. QueryRunner и подключения здесь не нужны.
public static partial class ChainRunner
{
    /// <summary>Больше не формируем: такой скрипт уже не прочитать и не проверить.</summary>
    private const int MaxScriptLength = 10_000_000;

    private sealed record Literal(object? Value, SqlDbType Type);

    /// <exception cref="StopStep">Данных нет, они неполны или их нельзя записать в скрипт.</exception>
    private static (string Script, string Message) BuildScript(
        ChainPlan plan,
        PlannedStep step,
        IReadOnlyList<ChainStepResult> results,
        IReadOnlyDictionary<int, object?[]> chosenRows,
        IReadOnlyDictionary<string, string?> values,
        CancellationToken cancellationToken)
    {
        var (template, fields) = step.Template!;

        foreach (var field in fields)
        {
            var twin = field.Unchecked.FirstOrDefault(
                s => results[s].Result is { ResultSets: [var set, ..] } && set.Columns.Contains(field.Name, StringComparer.OrdinalIgnoreCase), -1);
            if (twin >= 0)
                throw new StopStep($"Колонка «{field.Name}» есть и в результате шага {twin + 1}: выберите источник для {{{{{field.Name}}}}}.");
        }

        var constants = fields.Where(f => f.FromStep is null)
            .ToDictionary(f => f.Name, f => CommonLiteral(plan, f, values), StringComparer.OrdinalIgnoreCase);

        // Строки каждого источника — только с колонками, которые нужны шаблону.
        var sources = fields.Where(f => f.FromStep is not null)
            .GroupBy(f => f.FromStep!.Value)
            .Select(group =>
            {
                var set = Output(results, group.Key);
                var columns = group.Select(f => (f.Name, Index: TemplateColumn(set, f), Type: set.Types![TemplateColumn(set, f)]!.DbType)).ToList();
                return (Step: group.Key, Columns: columns, Rows: ChosenRows(plan, set, group.Key, chosenRows));
            })
            .ToList();

        // Строки разных шагов между собой не связаны: повторять набор команд можно только по одному из них.
        var many = sources.Where(s => s.Rows.Count > 1).ToList();
        if (many.Count > 1)
        {
            many = many.Where(s => s.Rows.DistinctBy(r => RowKey(r, s.Columns.Select(c => c.Index).ToList())).Skip(1).Any()).ToList();
            if (many.Count > 1)
            {
                throw new StopStep($"Несколько строк сразу в шагах {string.Join(" и ", many.Select(s => s.Step + 1))}: "
                                   + "непонятно, какая с какой связана. Соберите эти колонки в одном шаге.");
            }
        }

        var driver = many.Count == 1 ? many[0].Step : -1;
        var count = many.Count == 1 ? many[0].Rows.Count : 1;
        var blocks = new List<string>(count);
        var nulls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var length = 0L;
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = new Dictionary<string, Literal>(constants, StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources)
            {
                var cells = source.Rows[source.Step == driver ? i : 0];
                foreach (var column in source.Columns)
                    row[column.Name] = new Literal(cells[column.Index], column.Type);
            }

            var block = template.Fill(name =>
            {
                var (value, type) = row[name];
                if (value is null or DBNull)
                    nulls.Add(name);
                try
                {
                    return SqlLiteral.Format(value, type);
                }
                catch (FormatException ex)
                {
                    throw new StopStep($"{{{{{name}}}}}{(count > 1 ? $", строка {i + 1}" : string.Empty)}: {ex.Message}.");
                }
            });
            length += block.Length;
            if (length > MaxScriptLength)
                throw new StopStep("Скрипт получается слишком большим. Уменьшите число строк в шаге с данными.");
            blocks.Add(block);
        }

        var message = $"Скрипт сформирован, наборов команд: {count}. Он не выполнялся.";
        if (nulls.Count > 0)
            message += $" Есть NULL: {string.Join(", ", nulls.Select(n => $"{{{{{n}}}}}"))} — «= NULL» в условии ничего не найдёт.";
        return (template.Join(blocks) + Environment.NewLine, message);
    }

    private static Literal CommonLiteral(ChainPlan plan, TemplateField field, IReadOnlyDictionary<string, string?> values)
    {
        if (!values.TryGetValue(field.Source, out var text))
            throw new InvalidOperationException($"Не задан общий параметр {field.Source}.");
        var kind = plan.CommonParameters.First(p => Same(p.Name, field.Source)).Kind;
        var parameter = new SqlParameterValue(field.Source, kind, text).ToSqlParameter();
        return new Literal(parameter.Value, parameter.SqlDbType);
    }

    private static int TemplateColumn(QueryResultSet set, TemplateField field)
    {
        var column = ColumnIndex(set, field.Source);
        if (column < 0)
            throw new StopStep($"В результате шага {field.FromStep + 1} нет единственной колонки «{field.Source}».");
        return set.Types?[column] is not null
            ? column
            : throw new StopStep($"Значение колонки «{field.Source}» этого типа подставить нельзя.");
    }

    /// <summary>
    /// Если из нескольких строк шага для следующих запросов уже выбрана одна, остальные к ним не относятся:
    /// остаются строки с теми же значениями, что и у выбранной.
    /// </summary>
    private static IReadOnlyList<object?[]> ChosenRows(
        ChainPlan plan, QueryResultSet set, int source, IReadOnlyDictionary<int, object?[]> chosenRows)
    {
        if (!chosenRows.TryGetValue(source, out var chosen))
            return set.Rows;
        var used = UsedColumns(plan, set, source);
        var key = RowKey(chosen, used);
        return set.Rows.Where(row => RowKey(row, used) == key).ToList();
    }

    private static List<int> UsedColumns(ChainPlan plan, QueryResultSet set, int source) => plan.Steps
        .SelectMany(s => s.Inputs)
        .Where(i => i.FromStep == source)
        .Select(i => ColumnIndex(set, i.Source))
        .Where(i => i >= 0)
        .Distinct()
        .ToList();
}

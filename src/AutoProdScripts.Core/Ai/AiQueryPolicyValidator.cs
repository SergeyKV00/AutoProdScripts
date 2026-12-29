using System.Text.RegularExpressions;
using AutoProdScripts.Core.Execution;
using AutoProdScripts.Core.Sql;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <summary>Колонка результата: откуда она и что с ней делать.</summary>
public sealed record AiCheckedColumn(ColumnLineage Lineage, ColumnDecision Decision);

/// <param name="Rule">Код нарушенного правила; null — запрос разрешён.</param>
/// <param name="Column">Колонка, из-за которой запрос отклонён.</param>
/// <param name="ConfirmColumn">Точный поиск по личной колонке: перед выполнением нужно подтверждение пользователя.</param>
public sealed record AiQueryCheck(
    string? Rule, string? Column, string? Message, IReadOnlyList<AiCheckedColumn> Columns, ColumnOrigin? ConfirmColumn)
{
    /// <summary>Номер ошибки SQL Server, если запрос отклонил он.</summary>
    public int? ErrorNumber { get; init; }

    public bool IsAllowed => Rule is null;

    public bool NeedsConfirmation => ConfirmColumn is not null;
}

/// <summary>
/// Можно ли выполнить запрос ИИ. Работает после <see cref="ReadOnlyValidator"/> и строже его: один SELECT,
/// только перечисленные конструкции, защищённые колонки — только в прямом выводе. Сам запрос не выполняет.
/// </summary>
internal sealed partial class AiQueryPolicyValidator(ColumnOriginReader reader, ColumnClassifier classifier, string database)
{
    public const string TooComplex = "sql_too_complex";

    [GeneratedRegex(@"(?<![\p{L}\p{N}_])(IIN|PHONE|EMAIL|PERSON)_[0-9A-Z]{26}(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PseudonymPattern();

    public async Task<AiQueryCheck> CheckAsync(
        string sql, IReadOnlyList<SqlParameterValue> parameters, CancellationToken cancellationToken)
    {
        try
        {
            var statement = Shape(sql);
            CheckPseudonyms(statement, parameters);
            var kinds = new Dictionary<string, SqlParameterKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var parameter in parameters)
            {
                if (!kinds.TryAdd(parameter.Name, parameter.Kind))
                    throw new AiQueryRejectedException("parameter_duplicate");
            }

            var objects = await ObjectsAsync(statement, cancellationToken).ConfigureAwait(false);
            var names = new NameFinder();
            statement.Accept(names);
            await reader.CheckNamesAsync(database, names.Values,
                objects.Values.SelectMany(o => o.Columns.Select(c => c.Declared.Column).Concat(o.UnlistedColumns)), cancellationToken)
                .ConfigureAwait(false);

            var binder = new AiColumnBinder(objects, classifier, kinds);
            var lineage = binder.Bind(statement);
            var described = await reader.QueryAsync(database, sql, parameters, cancellationToken).ConfigureAwait(false);
            if (described.Count != lineage.Count)
                throw new AiQueryRejectedException("columns_mismatch");
            var columns = lineage.Select((c, i) => Stricter(c, described[i]))
                .Select(c => new AiCheckedColumn(c, classifier.Classify(c))).ToList();
            return new AiQueryCheck(null, null, null, columns, binder.EqualityColumn);
        }
        catch (InsufficientExecutionStackException)
        {
            return new AiQueryCheck(TooComplex, null, Describe(TooComplex), [], null);
        }
        catch (AiQueryRejectedException ex)
        {
            // Имя колонки могла придумать модель: похожее на личные данные не повторяем.
            var column = ex.Column is null ? null : AiPersonalFormats.Replace(ex.Column);
            var message = ex.ErrorNumber is { } number ? AiErrorText.Describe(number, name: ex.Name) : Describe(ex.Rule);
            if (ex.Rule == "syntax" && SqlSyntax.Check(sql).FirstOrDefault() is { } error)
                message += $" Строка {error.Line}.";
            return new AiQueryCheck(ex.Rule, column, message, [], null) { ErrorNumber = ex.ErrorNumber };
        }
    }

    /// <summary>Один пакет, одна инструкция SELECT без INTO.</summary>
    private static SelectStatement Shape(string sql)
    {
        var readOnly = ReadOnlyValidator.Analyze(sql);
        var script = (TSqlScript?)new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0 || script is null)
            throw new AiQueryRejectedException("syntax");
        if (!readOnly.IsAllowed)
            throw new AiQueryRejectedException("read_only");
        if (script.Batches is not [var batch])
            throw new AiQueryRejectedException("single_batch");
        if (batch.Statements is not [var statement])
            throw new AiQueryRejectedException("single_statement");
        if (statement is not SelectStatement select)
            throw new AiQueryRejectedException("select_only");
        return select.Into is null ? select : throw new AiQueryRejectedException("select_into");
    }

    private static void CheckPseudonyms(SelectStatement statement, IReadOnlyList<SqlParameterValue> parameters)
    {
        var strings = new StringFinder();
        statement.Accept(strings);
        if (strings.Values.Concat(parameters.Select(p => p.Text)).Any(t => t is not null && PseudonymPattern().IsMatch(t)))
            throw new AiQueryRejectedException("pseudonym_in_query");
    }

    private sealed class StringFinder : TSqlFragmentVisitor
    {
        public List<string> Values { get; } = [];

        public override void Visit(StringLiteral node) => Values.Add(node.Value);
    }

    private sealed class NameFinder : TSqlFragmentVisitor
    {
        public List<string> Values { get; } = [];

        public override void Visit(Identifier node) => Values.Add(node.Value ?? string.Empty);

        // Псевдоним колонки может быть записан строкой.
        public override void Visit(IdentifierOrValueExpression node) => Values.Add(node.Value ?? string.Empty);
    }

    private sealed class TableFinder : TSqlFragmentVisitor
    {
        public List<SchemaObjectName> Names { get; } = [];
        public HashSet<string> Ctes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(NamedTableReference node) => Names.Add(node.SchemaObject);
        public override void Visit(CommonTableExpression node) => Ctes.Add(node.ExpressionName.Value);
    }

    private async Task<IReadOnlyDictionary<string, SourceObject>> ObjectsAsync(SelectStatement statement, CancellationToken cancellationToken)
    {
        var finder = new TableFinder();
        statement.Accept(finder);
        var result = new Dictionary<string, SourceObject>();
        foreach (var name in finder.Names.Where(n => n.Identifiers.Count > 1 || !finder.Ctes.Contains(n.BaseIdentifier.Value)))
        {
            var key = AiColumnBinder.Key(name);
            if (result.ContainsKey(key))
                continue;
            result[key] = await reader.ObjectAsync(database, ObjectReference.From(name), cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Сервер и разбор могут разойтись — тогда источник считается неизвестным.</summary>
    private static ColumnLineage Stricter(ColumnLineage column, DescribedColumn described)
    {
        var isDirect = column.Branches is [{ Direct: true }];
        var agrees = isDirect
            ? column.Branches[0].Columns is [var source] && Equals(source.Origin, described.Source?.Origin)
                                                         && source.Forbidden == (described.Source?.Forbidden ?? false)
            : described.Source is null;
        if (agrees)
            return column;
        var extra = described.Source is { } reported ? new LineageBranch([reported], true) : new LineageBranch([], false, true);
        return column with { Branches = isDirect ? [.. column.Branches, extra, new LineageBranch([], false, true)] : [.. column.Branches, extra] };
    }

    internal static string Describe(string rule) => rule.Split(':')[0] switch
    {
        TooComplex => "Запрос слишком длинный или слишком глубоко вложен.",
        "syntax" => "Не удалось разобрать SQL.",
        "read_only" => "Разрешено только чтение.",
        "single_batch" or "single_statement" or "select_only" => "Нужен ровно один запрос SELECT, без GO и других инструкций.",
        "select_into" => "SELECT INTO запрещён.",
        "assignment" => "Присваивать значения переменным нельзя.",
        "linked_server" or "external_source" => "Обращение к другим серверам и внешним источникам запрещено.",
        "database" => "База не найдена или не разрешена.",
        "system_object" => "Системные объекты недоступны.",
        "temp_table" => "Временные таблицы недоступны.",
        "object" => "Таблица или представление не найдены.",
        "object_type" => "Читать можно только обычные таблицы и представления.",
        "function" => "Функция не входит в список разрешённых.",
        "recursive_cte" => "Рекурсивные CTE запрещены.",
        "except_intersect" => "EXCEPT и INTERSECT запрещены.",
        "for_clause" => "FOR XML и FOR JSON запрещены.",
        "values" => "Таблица VALUES запрещена.",
        "pivot" => "PIVOT и UNPIVOT запрещены.",
        "pseudonym_in_query" => "Псевдоним — не настоящее значение: искать по нему нельзя.",
        "protected" => "Колонка защищена: её можно только вывести как есть, без условий, сортировки и вычислений.",
        "equality" when rule == "equality:literal" => "Значение для поиска по личной колонке передаётся только параметром.",
        "equality" when rule == "equality:type" => "Тип параметра не совпадает с типом колонки.",
        "equality" => "Точный поиск по личной колонке может быть только один на запрос.",
        "similar_names" => "Имена в запросе отличаются только видом букв: сервер может понять их иначе.",
        "too_many_names" => "В запросе и его таблицах слишком много колонок.",
        "parameter_missing" => "Не задан параметр запроса.",
        "parameter_duplicate" => "Параметр задан дважды.",
        "server" => "Сервер вернул ошибку.",
        "describe" => "SQL Server не смог описать результат запроса.",
        _ => "Конструкция не входит в список разрешённых."
    };
}

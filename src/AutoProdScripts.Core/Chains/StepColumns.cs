using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Chains;

/// <summary>Колонки первого набора результатов скрипта — по тексту, без обращения к серверу.</summary>
/// <param name="IsComplete">false — по тексту видно не всё (SELECT *, ветвления): колонка может найтись при запуске.</param>
public sealed record StepColumns(IReadOnlyList<string> Names, bool IsComplete)
{
    public static readonly StepColumns Unknown = new([], false);

    public static StepColumns Of(string sql)
    {
        if (new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors) is not TSqlScript script
            || errors.Count > 0)
            return Unknown;

        foreach (var statement in script.Batches.SelectMany(b => b.Statements))
        {
            var finder = new ResultFinder();
            statement.Accept(finder);
            if (finder.First is null && !finder.HasOther)
                continue;
            // SELECT внутри IF, WHILE или TRY может и не выполниться.
            return !finder.HasOther && statement == finder.First && finder.First!.QueryExpression.ForClause is null
                ? Read(finder.First.QueryExpression)
                : Unknown;
        }

        return new StepColumns([], true);
    }

    private static StepColumns Read(QueryExpression query)
    {
        while (query is not QuerySpecification)
        {
            switch (query)
            {
                case BinaryQueryExpression binary:
                    query = binary.FirstQueryExpression;
                    break;
                case QueryParenthesisExpression parenthesis:
                    query = parenthesis.QueryExpression;
                    break;
                default:
                    return Unknown;
            }
        }

        var elements = ((QuerySpecification)query).SelectElements;
        var names = elements.OfType<SelectScalarExpression>()
            .Select(e => e.ColumnName?.Value
                         ?? (e.Expression as ColumnReferenceExpression)?.MultiPartIdentifier?.Identifiers[^1].Value)
            .OfType<string>()
            .ToList();
        return new StepColumns(names, elements.All(e => e is SelectScalarExpression));
    }

    /// <summary>Первый SELECT, который что-то возвращает: без INTO и присваивания переменных.</summary>
    private sealed class ResultFinder : TSqlFragmentVisitor
    {
        public SelectStatement? First { get; private set; }

        /// <summary>Есть и другое, что может вернуть строки: EXEC, OUTPUT.</summary>
        public bool HasOther { get; private set; }

        public override void Visit(ExecuteStatement node) => HasOther = true;

        public override void Visit(OutputClause node) => HasOther = true;

        public override void Visit(SelectStatement node)
        {
            if (node.Into is null && node.QueryExpression is not QuerySpecification { SelectElements: [SelectSetVariable, ..] })
                First ??= node;
        }
    }
}

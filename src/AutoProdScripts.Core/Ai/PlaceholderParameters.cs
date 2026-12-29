using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <summary>Отказ до выполнения: текст безопасен, его видит модель.</summary>
public sealed class PlaceholderException(string message) : Exception(message);

/// <summary>Подстановка настоящих значений вместо меток — на этом компьютере, прямо перед <see cref="IAiQueryService"/>.</summary>
public static class PlaceholderParameters
{
    public static bool Contains(string? text) => text is not null && PlaceholderMap.Label().IsMatch(text);

    /// <param name="database">База диалога: обращаться по полному имени к другой нельзя.</param>
    /// <exception cref="PlaceholderException">Метка не из этого диалога или стоит не там.</exception>
    public static IReadOnlyList<AiQueryParameter> Resolve(string sql, IReadOnlyList<AiQueryParameter> parameters, string database, PlaceholderMap map)
    {
        if (Contains(sql))
            throw new PlaceholderException("Метка {{…}} допустима только в значении параметра: напишите условие вида «Колонка = @Имя».");
        if (parameters.Any(p => Contains(p.Name)))
            throw new PlaceholderException("Метка {{…}} допустима только в значении параметра, а не в его имени.");

        var used = parameters.Where(p => Contains(p.Value)).ToList();
        if (!SqlComplexity.IsTooComplex(sql)
            && new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors) is { } script && errors.Count == 0)
        {
            var visitor = new Visitor(database);
            script.Accept(visitor);
            if (visitor.OtherDatabase)
                throw new PlaceholderException("В этом диалоге доступна только его база.");
            // Иначе значение можно было бы вывести в результат целиком или по частям.
            if (used.Any(p => visitor.Misused.Contains(p.Name.TrimStart('@'))))
                throw new PlaceholderException("Параметр со значением метки можно использовать только в условии «Колонка = @Имя».");
        }
        else if (used.Count > 0)
        {
            throw new PlaceholderException("Запрос с меткой не разобран: упростите его.");
        }

        return parameters.Select(p => !Contains(p.Value) ? p : p with
        {
            Value = map.Find(p.Value!.Trim())
                    ?? throw new PlaceholderException("Значение этой метки неизвестно. Попросите пользователя ввести его заново.")
        }).ToList();
    }

    private sealed class Visitor(string database) : TSqlFragmentVisitor
    {
        private readonly HashSet<VariableReference> _equal = [];

        /// <summary>Параметры, которые встретились не в сравнении с колонкой на равенство.</summary>
        public HashSet<string> Misused { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool OtherDatabase { get; private set; }

        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            if (node.ComparisonType == BooleanComparisonType.Equals)
            {
                if (node is { FirstExpression: ColumnReferenceExpression, SecondExpression: VariableReference right })
                    _equal.Add(right);
                if (node is { FirstExpression: VariableReference left, SecondExpression: ColumnReferenceExpression })
                    _equal.Add(left);
            }

            base.ExplicitVisit(node);
        }

        public override void Visit(VariableReference node)
        {
            if (!_equal.Contains(node))
                Misused.Add(node.Name.TrimStart('@'));
        }

        public override void Visit(SchemaObjectName node)
        {
            if (node.ServerIdentifier is not null
                || node.DatabaseIdentifier is { } other && !other.Value.Equals(database, StringComparison.OrdinalIgnoreCase))
                OtherDatabase = true;
        }
    }
}

using System.Runtime.CompilerServices;
using AutoProdScripts.Core.Execution;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Ai;

/// <summary>
/// Идёт по дереву запроса, связывает каждое имя с исходной колонкой и сразу проверяет, как она используется.
/// Разрешено только то, что здесь явно обработано: любой другой узел дерева отклоняет запрос.
/// </summary>
internal sealed class AiColumnBinder(
    IReadOnlyDictionary<string, SourceObject> objects,
    ColumnClassifier classifier,
    IReadOnlyDictionary<string, SqlParameterKind> parameters)
{
    private static readonly HashSet<string> Functions = new(StringComparer.OrdinalIgnoreCase)
    {
        "COUNT", "COUNT_BIG", "SUM", "AVG", "MIN", "MAX", "STDEV", "STDEVP", "VAR", "VARP",
        "LEN", "DATALENGTH", "SUBSTRING", "UPPER", "LOWER", "LTRIM", "RTRIM", "TRIM", "REPLACE", "CHARINDEX", "CONCAT", "CONCAT_WS",
        "ABS", "ROUND", "FLOOR", "CEILING", "POWER", "SQRT", "SIGN", "ISNULL",
        "YEAR", "MONTH", "DAY", "EOMONTH", "DATEFROMPARTS", "GETDATE", "GETUTCDATE", "SYSDATETIME", "SYSUTCDATETIME",
        "ROW_NUMBER", "RANK", "DENSE_RANK", "NTILE", "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE"
    };

    /// <summary>Первый аргумент — часть даты (day, month), а не колонка.</summary>
    private static readonly HashSet<string> DateFunctions = new(StringComparer.OrdinalIgnoreCase)
        { "DATEADD", "DATEDIFF", "DATEPART", "DATENAME" };

    /// <param name="Name">Псевдоним или имя таблицы; null — обратиться по имени нельзя.</param>
    /// <param name="Table">Полное имя, если псевдонима нет.</param>
    private sealed record Relation(string? Name, SourceObject? Table, IReadOnlyList<ColumnLineage> Columns, IReadOnlyList<string> Unlisted);

    private sealed record Scope(IReadOnlyList<Relation> Relations, Scope? Outer);

    private sealed record Cte(string Name, IReadOnlyList<ColumnLineage>? Columns);

    private readonly HashSet<TSqlFragment> _known = new(ReferenceEqualityComparer.Instance);
    private readonly List<Cte> _ctes = [];

    /// <summary>Колонка точного равенства: такой запрос выполняется только после подтверждения.</summary>
    public ColumnOrigin? EqualityColumn { get; private set; }

    public static string Key(SchemaObjectName name) => string.Join('\n', name.Identifiers.Select(i => i.Value.ToUpperInvariant()));

    public IReadOnlyList<ColumnLineage> Bind(SelectStatement statement)
    {
        _known.Add(statement);
        if (statement.WithCtesAndXmlNamespaces is { } with)
        {
            _known.Add(with);
            foreach (var cte in with.CommonTableExpressions)
            {
                _known.Add(cte);
                var name = cte.ExpressionName.Value;
                // Пока колонки неизвестны, обращение к себе означает рекурсию.
                _ctes.Add(new Cte(name, null));
                var columns = Rename(Query(cte.QueryExpression, null, true), cte.Columns);
                _ctes[^1] = new Cte(name, columns);
            }
        }

        var result = Query(statement.QueryExpression, null, true);
        statement.Accept(new UnknownNodeFinder(_known));
        return result;
    }

    /// <summary>Последняя защита: узел, который никто не обработал, — это незнакомая конструкция.</summary>
    private sealed class UnknownNodeFinder(HashSet<TSqlFragment> known) : TSqlFragmentVisitor
    {
        public override void Visit(TSqlFragment fragment)
        {
            if (!known.Contains(fragment) && fragment is not (Identifier or MultiPartIdentifier))
                throw new AiQueryRejectedException("not_allowed:" + fragment.GetType().Name);
        }
    }

    private static AiQueryRejectedException NotAllowed(TSqlFragment node) => new("not_allowed:" + node.GetType().Name);

    /// <param name="plain">Запрос не внутри условия или выражения: в его WHERE допустимо точное равенство.</param>
    private IReadOnlyList<ColumnLineage> Query(QueryExpression query, Scope? outer, bool plain)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _known.Add(query);
        if (query.ForClause is not null)
            throw new AiQueryRejectedException("for_clause");

        switch (query)
        {
            case QueryParenthesisExpression parenthesis:
                var inner = Query(parenthesis.QueryExpression, outer, plain);
                Order(query, null, inner, outer);
                return inner;

            case BinaryQueryExpression { BinaryQueryExpressionType: BinaryQueryExpressionType.Union } union:
                var first = Query(union.FirstQueryExpression, outer, plain);
                var second = Query(union.SecondQueryExpression, outer, plain);
                if (first.Count != second.Count)
                    throw new AiQueryRejectedException("union_columns");
                if (!union.All)
                {
                    foreach (var column in first.Concat(second))
                        Use(column, "union");
                }

                var both = first.Select((c, i) => new ColumnLineage(c.Name, [.. c.Branches, .. second[i].Branches])).ToList();
                Order(query, null, both, outer);
                return both;

            case BinaryQueryExpression:
                throw new AiQueryRejectedException("except_intersect");

            case QuerySpecification select:
                return Select(select, outer, plain);

            default:
                throw NotAllowed(query);
        }
    }

    private IReadOnlyList<ColumnLineage> Select(QuerySpecification select, Scope? outer, bool plain)
    {
        var relations = new List<Relation>();
        if (select.FromClause is { } from)
        {
            _known.Add(from);
            // Видны ли соседи через запятую внутри APPLY — неочевидно; угадывать нельзя.
            if (from.TableReferences.Count > 1 && from.TableReferences.Any(t => t is not (NamedTableReference or QueryDerivedTable)))
                throw new AiQueryRejectedException("from_list");
            foreach (var table in from.TableReferences)
                relations.AddRange(Table(table, outer, plain));
        }

        var scope = new Scope(relations, outer);
        if (select.TopRowFilter is { } top)
        {
            _known.Add(top);
            Expression(top.Expression, new Scope([], null), "top");
        }

        if (select.WhereClause is { } where)
        {
            _known.Add(where);
            Where(where.SearchCondition ?? throw NotAllowed(where), scope, plain);
        }

        if (select.GroupByClause is { } group)
        {
            _known.Add(group);
            if (group.All || group.GroupByOption != GroupByOption.None)
                throw NotAllowed(group);
            foreach (var item in group.GroupingSpecifications)
            {
                _known.Add(item);
                Expression(item is ExpressionGroupingSpecification { DistributedAggregation: false } e ? e.Expression : throw NotAllowed(item), scope, "group_by");
            }
        }

        if (select.HavingClause is { } having)
        {
            _known.Add(having);
            Condition(having.SearchCondition, scope, "having");
        }

        var output = select.SelectElements.SelectMany(e => Element(e, scope)).ToList();
        if (select.UniqueRowFilter == UniqueRowFilter.Distinct)
        {
            foreach (var column in output)
                Use(column, "distinct");
        }

        Order(select, scope, output, outer);
        return output;
    }

    private IEnumerable<ColumnLineage> Element(SelectElement element, Scope scope)
    {
        _known.Add(element);
        switch (element)
        {
            case SelectStarExpression star:
                var parts = star.Qualifier?.Identifiers.Select(i => i.Value).ToList() ?? [];
                var relations = parts.Count == 0 ? scope.Relations : scope.Relations.Where(r => IsNamed(r, parts)).ToList();
                if (relations.Count == 0 || parts.Count > 0 && relations.Count != 1)
                    throw new AiQueryRejectedException("star");
                return relations.SelectMany(r => r.Columns).ToList();

            case SelectScalarExpression scalar:
                if (scalar.ColumnName is { } alias)
                {
                    _known.Add(alias);
                    if (alias.ValueExpression is { } text)
                        _known.Add(text);
                }

                if (PlainColumn(scalar.Expression) is { } column)
                {
                    var source = Column(column, scope);
                    return [source with { Name = scalar.ColumnName?.Value ?? source.Name }];
                }

                return [new ColumnLineage(scalar.ColumnName?.Value ?? string.Empty,
                    [new LineageBranch(Expression(scalar.Expression, scope, "expression"), false)])];

            case SelectSetVariable:
                throw new AiQueryRejectedException("assignment");
            default:
                throw NotAllowed(element);
        }
    }

    private void Order(QueryExpression query, Scope? source, IReadOnlyList<ColumnLineage> output, Scope? outer)
    {
        if (query.OffsetClause is { } offset)
        {
            _known.Add(offset);
            foreach (var expression in new[] { offset.OffsetExpression, offset.FetchExpression }.OfType<ScalarExpression>())
                Expression(expression, new Scope([], null), "offset");
        }

        if (query.OrderByClause is not { } order)
            return;
        _known.Add(order);
        foreach (var element in order.OrderByElements)
        {
            _known.Add(element);
            if (element.Expression is IntegerLiteral literal)
            {
                _known.Add(literal);
                if (!int.TryParse(literal.Value, out var number) || number < 1 || number > output.Count)
                    throw new AiQueryRejectedException("order_by_number");
                Use(output[number - 1], "order_by");
                continue;
            }

            // Имя может означать и колонку результата, и колонку таблицы: проверяются обе.
            if (PlainColumn(element.Expression) is { MultiPartIdentifier.Identifiers: [var single] } name)
            {
                var named = output.Where(c => Same(c.Name, single.Value)).ToList();
                foreach (var column in named)
                    Use(column, "order_by");
                if (named.Count > 0 && (source is null || !source.Relations.Any(r => Find(r, single.Value).Count > 0)))
                    continue;
                Use(Column(name, source ?? new Scope([], outer)), "order_by");
                continue;
            }

            Expression(element.Expression, source ?? new Scope([], outer), "order_by");
        }
    }

    private IReadOnlyList<Relation> Table(TableReference table, Scope? outer, bool plain)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _known.Add(table);
        switch (table)
        {
            case NamedTableReference named:
                if (named.ForPath)
                    throw NotAllowed(named);
                foreach (var hint in named.TableHints)
                {
                    if (hint.GetType() != typeof(TableHint) || hint.HintKind != TableHintKind.NoLock)
                        throw new AiQueryRejectedException("table_hint");
                    _known.Add(hint);
                }

                if (named.SchemaObject.Identifiers is [var single]
                    && _ctes.LastOrDefault(c => Same(c.Name, single.Value)) is { } cte)
                {
                    return [new Relation(named.Alias?.Value ?? cte.Name, null,
                        cte.Columns ?? throw new AiQueryRejectedException("recursive_cte"), [])];
                }

                if (!objects.TryGetValue(Key(named.SchemaObject), out var found))
                    throw new AiQueryRejectedException("object");
                return
                [
                    new Relation(named.Alias?.Value ?? named.SchemaObject.BaseIdentifier.Value,
                        named.Alias is null ? found : null,
                        found.Columns.Select(c => new ColumnLineage(c.Declared.Column, [new LineageBranch([c], true)])).ToList(),
                        found.UnlistedColumns)
                ];

            case QueryDerivedTable derived:
                return [new Relation(derived.Alias?.Value, null, Rename(Query(derived.QueryExpression, outer, plain), derived.Columns), [])];

            case JoinParenthesisTableReference parenthesis:
                return Table(parenthesis.Join, outer, plain);

            case QualifiedJoin join:
                if (join.JoinHint != JoinHint.None)
                    throw new AiQueryRejectedException("join_hint");
                List<Relation> joined = [.. Table(join.FirstTableReference, outer, plain), .. Table(join.SecondTableReference, outer, plain)];
                Condition(join.SearchCondition, new Scope(joined, outer), "join");
                return joined;

            case UnqualifiedJoin apply:
                var left = Table(apply.FirstTableReference, outer, plain);
                var isApply = apply.UnqualifiedJoinType is UnqualifiedJoinType.CrossApply or UnqualifiedJoinType.OuterApply;
                return [.. left, .. Table(apply.SecondTableReference, isApply ? new Scope(left, outer) : outer, plain)];

            case OpenQueryTableReference or OpenRowsetTableReference or AdHocTableReference or BulkOpenRowset or InternalOpenRowset:
                throw new AiQueryRejectedException("external_source");
            case SchemaObjectFunctionTableReference or VariableMethodCallTableReference or GlobalFunctionTableReference
                or BuiltInFunctionTableReference:
                throw new AiQueryRejectedException("function");
            case InlineDerivedTable:
                throw new AiQueryRejectedException("values");
            case PivotedTableReference or UnpivotedTableReference:
                throw new AiQueryRejectedException("pivot");
            default:
                throw NotAllowed(table);
        }
    }

    private static IReadOnlyList<ColumnLineage> Rename(IReadOnlyList<ColumnLineage> columns, IList<Identifier> names)
    {
        if (names.Count == 0)
            return columns;
        if (names.Count != columns.Count)
            throw new AiQueryRejectedException("column_list");
        return columns.Select((c, i) => c with { Name = names[i].Value }).ToList();
    }

    /// <summary>WHERE: точное равенство допустимо, пока условия связаны только AND.</summary>
    private void Where(BooleanExpression condition, Scope scope, bool equality)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (condition)
        {
            case BooleanParenthesisExpression parenthesis when equality:
                _known.Add(parenthesis);
                Where(parenthesis.Expression, scope, true);
                break;
            case BooleanBinaryExpression { BinaryExpressionType: BooleanBinaryExpressionType.And } both when equality:
                _known.Add(both);
                Where(both.FirstExpression, scope, true);
                Where(both.SecondExpression, scope, true);
                break;
            case BooleanComparisonExpression { ComparisonType: BooleanComparisonType.Equals } comparison when equality
                && Equality(comparison, scope):
                break;
            default:
                Condition(condition, scope, "where");
                break;
        }
    }

    /// <returns>false — защищённой колонки в сравнении нет, это обычное условие.</returns>
    private bool Equality(BooleanComparisonExpression comparison, Scope scope)
    {
        var (column, value) = (PlainColumn(comparison.FirstExpression), comparison.SecondExpression);
        if (column is null || !classifier.Classify(Column(column, scope)).IsProtected)
            (column, value) = (PlainColumn(comparison.SecondExpression), comparison.FirstExpression);
        if (column is null)
            return false;
        var lineage = Column(column, scope);
        var decision = classifier.Classify(lineage);
        if (!decision.IsProtected)
            return false;

        if (decision.Category != AiColumnCategory.Personal
            || lineage.Branches is not [{ Direct: true, Unknown: false, Columns: [{ Origin: { } origin, Computed: false } source] }])
            throw new AiQueryRejectedException("protected:where", lineage.Name);
        while (value is ParenthesisExpression parenthesis)
        {
            _known.Add(parenthesis);
            value = parenthesis.Expression;
        }

        if (value is Literal)
            throw new AiQueryRejectedException("equality:literal", lineage.Name);
        if (value is not VariableReference { Collation: null } variable)
            throw new AiQueryRejectedException("protected:where", lineage.Name);
        if (!parameters.TryGetValue(variable.Name, out var kind))
            throw new AiQueryRejectedException("parameter_missing");
        if (!IsCompatible(source.Type, kind))
            throw new AiQueryRejectedException("equality:type", lineage.Name);
        if (EqualityColumn is not null)
            throw new AiQueryRejectedException("equality:only_one", lineage.Name);

        EqualityColumn = origin;
        _known.Add(comparison);
        _known.Add(variable);
        return true;
    }

    /// <summary>Параметр не заставит сервер преобразовывать саму колонку.</summary>
    private static bool IsCompatible(string type, SqlParameterKind kind) => type.Split('(')[0].Trim().ToLowerInvariant() switch
    {
        "varchar" or "char" => kind == SqlParameterKind.VarChar,
        "nvarchar" or "nchar" => kind is SqlParameterKind.NVarChar or SqlParameterKind.VarChar,
        "int" => kind == SqlParameterKind.Int,
        "bigint" or "money" => kind is SqlParameterKind.Int or SqlParameterKind.BigInt,
        "decimal" or "numeric" or "float" => kind is SqlParameterKind.Int or SqlParameterKind.BigInt or SqlParameterKind.Decimal,
        "date" or "smalldatetime" => kind == SqlParameterKind.Date,
        "datetime" or "datetime2" or "datetimeoffset" => kind is SqlParameterKind.Date or SqlParameterKind.DateTime,
        "uniqueidentifier" => kind == SqlParameterKind.Guid,
        "bit" => kind == SqlParameterKind.Bit,
        _ => false
    };

    private IReadOnlyList<SourceColumn> Condition(BooleanExpression condition, Scope scope, string place)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _known.Add(condition);
        IReadOnlyList<SourceColumn> All(params ScalarExpression?[] items) =>
            items.OfType<ScalarExpression>().SelectMany(e => Expression(e, scope, place)).ToList();

        switch (condition)
        {
            case BooleanParenthesisExpression parenthesis:
                return Condition(parenthesis.Expression, scope, place);
            case BooleanNotExpression not:
                return Condition(not.Expression, scope, place);
            case BooleanBinaryExpression binary:
                return [.. Condition(binary.FirstExpression, scope, place), .. Condition(binary.SecondExpression, scope, place)];
            case BooleanComparisonExpression comparison:
                return All(comparison.FirstExpression, comparison.SecondExpression);
            case BooleanTernaryExpression between:
                return All(between.FirstExpression, between.SecondExpression, between.ThirdExpression);
            case BooleanIsNullExpression isNull:
                return All(isNull.Expression);
            case LikePredicate { OdbcEscape: false } like:
                return All(like.FirstExpression, like.SecondExpression, like.EscapeExpression);
            case InPredicate @in:
                return [.. All([@in.Expression, .. @in.Values]), .. @in.Subquery is null ? [] : Expression(@in.Subquery, scope, place)];
            case ExistsPredicate exists:
                return Expression(exists.Subquery, scope, place);
            default:
                throw NotAllowed(condition);
        }
    }

    /// <summary>Выражение: все его колонки должны быть обычными.</summary>
    private IReadOnlyList<SourceColumn> Expression(ScalarExpression expression, Scope scope, string place)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        _known.Add(expression);
        IReadOnlyList<SourceColumn> All(IEnumerable<ScalarExpression?> items) =>
            items.OfType<ScalarExpression>().SelectMany(e => Expression(e, scope, place)).ToList();

        switch (expression)
        {
            case IntegerLiteral or NumericLiteral or RealLiteral or MoneyLiteral or StringLiteral or NullLiteral or BinaryLiteral:
                return [];
            case VariableReference variable:
                return parameters.ContainsKey(variable.Name) ? [] : throw new AiQueryRejectedException("parameter_missing");
            case ColumnReferenceExpression column:
                var lineage = Column(column, scope);
                Use(lineage, place);
                return lineage.Branches.SelectMany(b => b.Columns).ToList();
            case ParenthesisExpression parenthesis:
                return Expression(parenthesis.Expression, scope, place);
            case UnaryExpression unary:
                return Expression(unary.Expression, scope, place);
            case BinaryExpression binary:
                return All([binary.FirstExpression, binary.SecondExpression]);
            case CoalesceExpression coalesce:
                return All(coalesce.Expressions);
            case NullIfExpression nullIf:
                return All([nullIf.FirstExpression, nullIf.SecondExpression]);
            case IIfCall iif:
                return [.. Condition(iif.Predicate, scope, place), .. All([iif.ThenExpression, iif.ElseExpression])];
            case SimpleCaseExpression simple:
                foreach (var when in simple.WhenClauses)
                    _known.Add(when);
                return All([simple.InputExpression, .. simple.WhenClauses.SelectMany(w => new[] { w.WhenExpression, w.ThenExpression }), simple.ElseExpression]);
            case SearchedCaseExpression searched:
                foreach (var when in searched.WhenClauses)
                    _known.Add(when);
                return
                [
                    .. searched.WhenClauses.SelectMany(w => Condition(w.WhenExpression, scope, place)),
                    .. All([.. searched.WhenClauses.Select(w => w.ThenExpression), searched.ElseExpression])
                ];
            case CastCall cast:
                Type(cast.DataType);
                return Expression(cast.Parameter, scope, place);
            case TryCastCall cast:
                Type(cast.DataType);
                return Expression(cast.Parameter, scope, place);
            case ConvertCall convert:
                Type(convert.DataType);
                return All([convert.Parameter, convert.Style]);
            case TryConvertCall convert:
                Type(convert.DataType);
                return All([convert.Parameter, convert.Style]);
            case LeftFunctionCall left:
                return All(left.Parameters);
            case RightFunctionCall right:
                return All(right.Parameters);
            case FunctionCall call:
                return Function(call, scope, place);
            case ScalarSubquery subquery:
                var output = Query(subquery.QueryExpression, scope, false);
                foreach (var column in output)
                    Use(column, "subquery");
                return output.SelectMany(c => c.Branches).SelectMany(b => b.Columns).ToList();
            default:
                throw NotAllowed(expression);
        }
    }

    private IReadOnlyList<SourceColumn> Function(FunctionCall call, Scope scope, string place)
    {
        var name = call.FunctionName.Value;
        var isDate = DateFunctions.Contains(name);
        if (call.CallTarget is not null || !isDate && !Functions.Contains(name))
            throw new AiQueryRejectedException("function");
        var arguments = call.Parameters.ToList();
        if (isDate)
        {
            if (arguments is not [IdentifierLiteral first, ..])
                throw new AiQueryRejectedException("function");
            _known.Add(first);
            arguments.RemoveAt(0);
        }

        var isCount = Same(name, "COUNT") || Same(name, "COUNT_BIG");
        if (isCount && arguments is [ColumnReferenceExpression { ColumnType: ColumnType.Wildcard } all])
        {
            _known.Add(all);
            arguments.Clear();
        }

        var result = arguments.SelectMany(a => Expression(a, scope, place)).ToList();
        if (call.OverClause is { } over)
        {
            _known.Add(over);
            foreach (var partition in over.Partitions)
                result.AddRange(Expression(partition, scope, place));
            if (over.OrderByClause is { } order)
            {
                _known.Add(order);
                foreach (var element in order.OrderByElements)
                {
                    _known.Add(element);
                    result.AddRange(Expression(element.Expression, scope, place));
                }
            }

            if (over.WindowFrameClause is { } frame)
            {
                _known.Add(frame);
                foreach (var limit in new[] { frame.Top, frame.Bottom }.OfType<WindowDelimiter>())
                {
                    _known.Add(limit);
                    if (limit.OffsetValue is { } value)
                        Expression(value, scope, place);
                }
            }
        }

        return result;
    }

    private void Type(DataTypeReference type)
    {
        if (type is not SqlDataTypeReference sql)
            throw NotAllowed(type);
        _known.Add(sql);
        foreach (var parameter in sql.Parameters)
            _known.Add(parameter);
    }

    /// <summary>Колонка сама по себе, без COLLATE и вычислений; скобки значения не меняют.</summary>
    private ColumnReferenceExpression? PlainColumn(ScalarExpression expression)
    {
        while (expression is ParenthesisExpression { Collation: null } parenthesis)
        {
            _known.Add(parenthesis);
            expression = parenthesis.Expression;
        }

        if (expression is not ColumnReferenceExpression { ColumnType: ColumnType.Regular, Collation: null } column)
            return null;
        _known.Add(column);
        return column;
    }

    private ColumnLineage Column(ColumnReferenceExpression column, Scope scope)
    {
        if (column.ColumnType != ColumnType.Regular || column.MultiPartIdentifier is null)
            throw NotAllowed(column);
        var parts = column.MultiPartIdentifier.Identifiers.Select(i => i.Value).ToList();
        var name = parts[^1];
        var qualifier = parts[..^1];
        for (var current = scope; current is not null; current = current.Outer)
        {
            var relations = qualifier.Count == 0 ? current.Relations : current.Relations.Where(r => IsNamed(r, qualifier)).ToList();
            var found = relations.SelectMany(r => Find(r, name)).ToList();
            if (found.Count == 1)
                return found[0];
            // Несколько подходящих или таблица найдена, а колонки в ней нет: не угадываем.
            if (found.Count > 1 || qualifier.Count > 0 && relations.Count > 0)
                break;
        }

        return ColumnLineage.UnknownColumn(name);
    }

    private static List<ColumnLineage> Find(Relation relation, string name) =>
    [
        .. relation.Columns.Where(c => Same(c.Name, name)),
        .. relation.Unlisted.Where(c => Same(c, name)).Select(ColumnLineage.UnknownColumn)
    ];

    private static bool IsNamed(Relation relation, IReadOnlyList<string> qualifier) => qualifier switch
    {
        [var name] => relation.Name is not null && Same(relation.Name, name),
        [var schema, var name] => relation.Table is { } t && Same(t.Name, name) && Same(t.Schema, schema),
        [var database, var schema, var name] => relation.Table is { } t && Same(t.Name, name) && Same(t.Schema, schema) && Same(t.Database, database),
        _ => false
    };

    private void Use(ColumnLineage column, string place)
    {
        if (classifier.Classify(column).IsProtected)
            throw new AiQueryRejectedException("protected:" + place, column.Name);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

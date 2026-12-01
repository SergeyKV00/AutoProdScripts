using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Sql;

public sealed record SqlViolation(int Line, string Message)
{
    public override string ToString() => $"Строка {Line}: {Message}";
}

/// <summary>Один пакет (часть скрипта между GO) и переменные, которые он берёт извне.</summary>
public sealed record ScriptBatch(string Text, int StartLine, IReadOnlyList<string> Parameters);

/// <summary>Что разрешено скрипту.</summary>
public enum SqlAccess
{
    ReadOnly,

    /// <summary>Режим редактирования: ещё INSERT, UPDATE, DELETE и MERGE по обычным таблицам.</summary>
    DataChanges
}

/// <summary>Инструкция, которая изменит данные в базе (временные таблицы и табличные переменные не в счёт).</summary>
/// <param name="Table">Таблица, как она названа в скрипте; псевдоним раскрыт.</param>
/// <param name="Database">База из имени таблицы или из USE выше; null — база подключения.</param>
/// <param name="Warning">Чем инструкция особенно опасна; null — ничем.</param>
public sealed record DataChange(int Line, string Operation, string Table, string? Database, string? Warning)
{
    /// <summary>Где в тексте начинается инструкция.</summary>
    public int Offset { get; init; }
}

public sealed record SqlAnalysis(IReadOnlyList<SqlViolation> Violations, IReadOnlyList<ScriptBatch> Batches)
{
    public bool IsAllowed => Violations.Count == 0;

    /// <summary>Заполняется только для <see cref="SqlAccess.DataChanges"/>.</summary>
    public IReadOnlyList<DataChange> Changes { get; init; } = [];

    public bool ModifiesData => Changes.Count > 0;

    /// <summary>
    /// Скрипт с BEGIN TRAN (только режим редактирования): он ничего не фиксирует, всё откатывается,
    /// даже если ROLLBACK забыт.
    /// </summary>
    public bool RollbackOnly { get; init; }

    /// <summary>
    /// База, в которой скрипт окажется после выполнения без ошибок. Заполняется, только когда все USE стоят
    /// на верхнем уровне: внутри IF и других блоков заранее неизвестно, выполнится ли USE.
    /// </summary>
    public string? FinalDatabase { get; init; }

    public IReadOnlyList<string> Parameters =>
        Batches.SelectMany(b => b.Parameters).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>
/// Проверка по синтаксическому дереву: «только чтение» или режим редактирования данных.
/// Разрешено только явно перечисленное: всё незнакомое отклоняется.
/// </summary>
public static class ReadOnlyValidator
{
    public static SqlAnalysis Analyze(string sql, SqlAccess access = SqlAccess.ReadOnly)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql), out var errors);

        if (errors.Count > 0)
        {
            // Те же места и сообщения, что подчёркнуты в редакторе; запрет от них не зависит.
            var places = SqlSyntax.Check(sql).Select(e => (e.Line, e.Message)).ToList();
            if (places.Count == 0)
                places = errors.Select(e => (e.Line, Message: SqlSyntax.Shorten(e.Message))).ToList();
            var parseErrors = places
                .Take(5)
                .Select(e => new SqlViolation(e.Line, $"не удалось разобрать SQL ({e.Message})"))
                .ToList();
            return new SqlAnalysis(parseErrors, []);
        }

        var violations = new List<SqlViolation>();
        var batches = new List<ScriptBatch>();
        var changes = new List<DataChange>();
        // База последнего USE выше — для списка изменений.
        string? database = null;
        var uses = 0;
        var topLevel = new List<UseStatement>();

        var found = new TransactionFinder();
        fragment.Accept(found);
        // В «только чтении» управление транзакциями запрещено целиком — особых правил там нет.
        var editing = access == SqlAccess.DataChanges;
        var transactional = editing && found.Begin is not null;

        foreach (var batch in ((TSqlScript)fragment).Batches)
        {
            topLevel.AddRange(batch.Statements.OfType<UseStatement>());
            var variables = new VariableCollector();
            batch.Accept(variables);

            var guard = new GuardVisitor(violations, access, database, transactional);
            batch.Accept(guard);
            changes.AddRange(guard.Changes);

            database = guard.Database;
            uses += guard.Uses;

            var text = sql.Substring(batch.StartOffset, batch.FragmentLength);
            batches.Add(new ScriptBatch(text, batch.StartLine, variables.External()));
        }

        if (batches.Count == 0)
            violations.Add(new SqlViolation(1, "скрипт пуст"));

        if (editing && (found.Begin is not null || found.Rollback is not null))
            CheckTransactions((TSqlScript)fragment, changes, violations, transactional);

        if ((changes.Count > 0 || transactional) && DataEditingRules.Conflict(sql, 0, sql.Length) is { } conflict)
            violations.Add(new SqlViolation(changes.Count > 0 ? changes.Min(c => c.Line) : found.Begin!.StartLine, conflict));

        return new SqlAnalysis(violations.Distinct().OrderBy(v => v.Line).ToList(), batches)
        {
            Changes = changes.OrderBy(c => c.Line).ToList(),
            RollbackOnly = transactional,
            FinalDatabase = uses == topLevel.Count ? topLevel.LastOrDefault()?.DatabaseName.Value : null
        };
    }

    /// <summary>
    /// BEGIN TRAN и ROLLBACK — только на верхнем уровне, а при BEGIN TRAN все изменения — между ними:
    /// тогда порядок строк в тексте совпадает с порядком выполнения.
    /// </summary>
    private static void CheckTransactions(
        TSqlScript script, List<DataChange> changes, List<SqlViolation> violations, bool transactional)
    {
        var depth = 0;
        // Транзакция переживает GO, поэтому пакеты идут подряд.
        foreach (var statement in script.Batches.SelectMany(b => b.Statements))
        {
            switch (statement)
            {
                case BeginTransactionStatement:
                    depth++;
                    break;
                case RollbackTransactionStatement:
                    if (depth == 0)
                        violations.Add(new SqlViolation(statement.StartLine, "ROLLBACK без BEGIN TRAN выше"));
                    // ROLLBACK откатывает всё, сколько бы раз ни было BEGIN TRAN.
                    depth = 0;
                    break;
                default:
                    var nested = new TransactionFinder();
                    statement.Accept(nested);
                    if ((nested.Begin ?? nested.Rollback) is { } inner)
                    {
                        violations.Add(new SqlViolation(inner.StartLine,
                            "BEGIN TRAN и ROLLBACK пишутся только на верхнем уровне — не внутри IF, WHILE, TRY и BEGIN … END"));
                    }

                    if (!transactional || depth > 0)
                        break;
                    var end = statement.StartOffset + statement.FragmentLength;
                    foreach (var change in changes.Where(c => c.Offset >= statement.StartOffset && c.Offset < end))
                    {
                        violations.Add(new SqlViolation(change.Line,
                            "в скрипте с BEGIN TRAN все изменения данных должны быть между BEGIN TRAN и ROLLBACK"));
                    }

                    break;
            }
        }
    }

    private sealed class TransactionFinder : TSqlFragmentVisitor
    {
        public TSqlStatement? Begin { get; private set; }
        public TSqlStatement? Rollback { get; private set; }

        public override void Visit(BeginTransactionStatement node) => Begin ??= node;

        public override void Visit(RollbackTransactionStatement node) => Rollback ??= node;
    }

    private sealed class LinkedServerFinder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }

        public override void Visit(SchemaObjectName node) => Found |= node.ServerIdentifier is not null;
    }

    private sealed class VariableCollector : TSqlFragmentVisitor
    {
        private readonly HashSet<string> _declared = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _used = new();

        public IReadOnlyList<string> External() =>
            _used.Where(v => !_declared.Contains(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        public override void Visit(DeclareVariableElement node) => _declared.Add(node.VariableName.Value);

        public override void Visit(DeclareTableVariableBody node)
        {
            if (node.VariableName is not null)
                _declared.Add(node.VariableName.Value);
        }

        public override void Visit(VariableReference node) => _used.Add(node.Name);
    }

    private sealed class AliasCollector : TSqlFragmentVisitor
    {
        public List<TableReferenceWithAlias> Items { get; } = new();

        public override void Visit(TableReference node)
        {
            if (node is TableReferenceWithAlias aliased)
                Items.Add(aliased);
        }
    }

    private sealed class GuardVisitor(List<SqlViolation> violations, SqlAccess access, string? database, bool transactional)
        : TSqlFragmentVisitor
    {
        public List<DataChange> Changes { get; } = new();

        /// <summary>База последнего USE: из этого пакета или из предыдущих.</summary>
        public string? Database { get; private set; } = database;

        /// <summary>Сколько USE в пакете на любом уровне вложенности.</summary>
        public int Uses { get; private set; }

        private void Deny(TSqlFragment node, string message) => violations.Add(new SqlViolation(node.StartLine, message));

        // Вызывается для каждой инструкции, включая вложенные в IF/WHILE/TRY.
        public override void Visit(TSqlStatement node)
        {
            switch (node)
            {
                case SelectStatement select:
                    if (select.Into is not null && !IsTempTable(select.Into))
                        Deny(node, "SELECT INTO разрешён только во временную таблицу #…");
                    break;

                case InsertStatement insert:
                    CheckTarget(node, insert.InsertSpecification, null, insert.WithCtesAndXmlNamespaces, "INSERT", null);
                    break;
                case UpdateStatement update:
                    CheckTarget(node, update.UpdateSpecification, update.UpdateSpecification.FromClause,
                        update.WithCtesAndXmlNamespaces, "UPDATE",
                        update.UpdateSpecification.WhereClause is null ? "без WHERE" : null);
                    break;
                case DeleteStatement delete:
                    CheckTarget(node, delete.DeleteSpecification, delete.DeleteSpecification.FromClause,
                        delete.WithCtesAndXmlNamespaces, "DELETE",
                        delete.DeleteSpecification.WhereClause is null ? "без WHERE" : null);
                    break;
                case MergeStatement merge:
                    CheckTarget(node, merge.MergeSpecification, null, merge.WithCtesAndXmlNamespaces, "MERGE",
                        merge.MergeSpecification.ActionClauses.Any(a =>
                            a.Condition == MergeCondition.NotMatchedBySource && a.SearchCondition is null)
                            ? "затрагивает все строки, которых нет в источнике"
                            : null);
                    break;

                case CreateTableStatement create:
                    RequireTemp(node, create.SchemaObjectName, "CREATE TABLE");
                    break;
                case DropTableStatement drop:
                    foreach (var name in drop.Objects)
                        RequireTemp(node, name, "DROP TABLE");
                    break;
                case TruncateTableStatement truncate:
                    RequireTemp(node, truncate.TableName, "TRUNCATE TABLE");
                    break;
                case CreateIndexStatement index:
                    RequireTemp(node, index.OnName, "CREATE INDEX");
                    break;
                case AlterTableAddTableElementStatement add:
                    RequireTemp(node, add.SchemaObjectName, "ALTER TABLE");
                    break;
                case AlterTableAlterColumnStatement alter:
                    RequireTemp(node, alter.SchemaObjectName, "ALTER TABLE");
                    break;
                case AlterTableDropTableElementStatement dropElement:
                    RequireTemp(node, dropElement.SchemaObjectName, "ALTER TABLE");
                    break;

                case SetVariableStatement set:
                    if (set.CursorDefinition is not null)
                        Deny(node, "курсоры запрещены");
                    break;
                case SetTransactionIsolationLevelStatement isolation:
                    if (isolation.Level is not (IsolationLevel.ReadCommitted or IsolationLevel.ReadUncommitted or IsolationLevel.Snapshot))
                        Deny(node, "уровни изоляции REPEATABLE READ и SERIALIZABLE удерживают блокировки и запрещены");
                    break;
                case RaiseErrorStatement raise:
                    if (raise.RaiseErrorOptions.HasFlag(RaiseErrorOptions.Log))
                        Deny(node, "RAISERROR WITH LOG пишет в журнал сервера и запрещён");
                    break;

                case PredicateSetStatement predicate:
                    // С XACT_ABORT ON ошибка не даст зафиксировать половину изменений.
                    if (access == SqlAccess.DataChanges && !predicate.IsOn && predicate.Options.HasFlag(SetOptions.XactAbort))
                        Deny(node, "SET XACT_ABORT OFF в режиме редактирования запрещён");
                    // Эти настройки сняли бы защиту, с которой после ROLLBACK ничего не фиксируется само.
                    if (transactional && (predicate.Options & (SetOptions.ImplicitTransactions | SetOptions.AnsiDefaults)) != 0)
                        Deny(node, "SET IMPLICIT_TRANSACTIONS и SET ANSI_DEFAULTS в скрипте с BEGIN TRAN запрещены");
                    break;
                case UseStatement use:
                    Database = use.DatabaseName.Value;
                    Uses++;
                    break;

                case DeclareVariableStatement:
                case DeclareTableVariableStatement:
                case SetRowCountStatement:
                case SetCommandStatement:
                case SetStatisticsStatement:
                case SetTextSizeStatement:
                case IfStatement:
                case WhileStatement:
                case BreakStatement:
                case ContinueStatement:
                case TryCatchStatement:
                case ReturnStatement:
                case PrintStatement:
                case ThrowStatement:
                    break;

                case GoToStatement:
                case LabelStatement:
                    // Переход мог бы перепрыгнуть BEGIN TRAN.
                    if (transactional)
                        Deny(node, "GOTO и метки в скрипте с BEGIN TRAN запрещены");
                    break;

                case BeginEndBlockStatement block when block is not BeginEndAtomicBlockStatement:
                    break;

                case ExecuteStatement:
                case ExecuteAsStatement:
                    Deny(node, "EXEC (процедуры и динамический SQL) запрещён: по вызову не видно, что он меняет");
                    break;
                case BeginTransactionStatement begin when access == SqlAccess.DataChanges:
                    if (begin.Distributed || begin.MarkDefined)
                        Deny(node, "разрешён только простой BEGIN TRAN — без DISTRIBUTED и WITH MARK");
                    break;
                case RollbackTransactionStatement rollback when access == SqlAccess.DataChanges:
                    // Под защитой от фиксации транзакция скрипта не самая внешняя: по имени сервер её не найдёт.
                    if (rollback.Name is not null)
                        Deny(node, "ROLLBACK пишется без имени транзакции");
                    break;
                case CommitTransactionStatement when access == SqlAccess.DataChanges:
                    Deny(node, "COMMIT запрещён: изменения внутри BEGIN TRAN всегда откатываются");
                    break;
                case SaveTransactionStatement when access == SqlAccess.DataChanges:
                    Deny(node, "SAVE TRAN запрещён");
                    break;
                case BeginTransactionStatement:
                case CommitTransactionStatement:
                case RollbackTransactionStatement:
                case SaveTransactionStatement:
                    Deny(node, "управление транзакциями запрещено: приложение само откатывает транзакцию");
                    break;

                default:
                    Deny(node, $"инструкция {Describe(node)} не разрешена"
                               + (access == SqlAccess.ReadOnly ? " в режиме «только чтение»" : " даже в режиме редактирования"));
                    break;
            }
        }

        public override void Visit(ExecuteSpecification node) =>
            Deny(node, "EXEC (процедуры и динамический SQL) запрещён: по вызову не видно, что он меняет");

        public override void Visit(DataModificationTableReference node) =>
            Deny(node, "изменение данных внутри FROM запрещено");

        public override void Visit(OpenQueryTableReference node) => Deny(node, "OPENQUERY запрещён");

        public override void Visit(OpenRowsetTableReference node) => Deny(node, "OPENROWSET запрещён");

        public override void Visit(AdHocTableReference node) => Deny(node, "OPENDATASOURCE запрещён");

        public override void Visit(BulkOpenRowset node) => Deny(node, "OPENROWSET(BULK) запрещён");

        public override void Visit(InternalOpenRowset node) => Deny(node, "OPENROWSET запрещён");

        public override void Visit(NextValueForExpression node) => Deny(node, "NEXT VALUE FOR изменяет последовательность и запрещён");

        public override void Visit(NamedTableReference node)
        {
            if (IsTempTable(node.SchemaObject))
                return;

            foreach (var hint in node.TableHints)
            {
                if (hint.HintKind is TableHintKind.XLock or TableHintKind.UpdLock or TableHintKind.TabLockX
                    or TableHintKind.TabLock or TableHintKind.HoldLock or TableHintKind.Serializable
                    or TableHintKind.RepeatableRead or TableHintKind.PagLock)
                {
                    Deny(node, $"блокирующая подсказка {hint.HintKind} запрещена");
                }
            }
        }

        private void CheckTarget(
            TSqlStatement statement,
            DataModificationSpecification specification,
            FromClause? from,
            WithCtesAndXmlNamespaces? with,
            string operation,
            string? warning)
        {
            var into = specification.OutputIntoClause?.IntoTable;
            var writesInto = into is not null && !IsLocalTarget(into, null, null);
            var writesTarget = !IsLocalTarget(specification.Target, from, with);
            if (access == SqlAccess.ReadOnly)
            {
                if (writesInto)
                    Deny(statement, "OUTPUT INTO разрешён только во временную таблицу или табличную переменную");
                if (writesTarget)
                    Deny(statement, "изменять данные можно только во временных таблицах #… и табличных переменных");
                return;
            }

            if (!writesInto && !writesTarget)
                return;

            // Любое имя из четырёх частей в изменяющей инструкции: цель может прятаться за псевдонимом или CTE.
            var linked = new LinkedServerFinder();
            statement.Accept(linked);
            if (linked.Found)
            {
                Deny(statement, "изменение данных с участием связанного сервера (linked server) запрещено");
                return;
            }

            if (writesTarget)
                AddChange(statement, operation, specification.Target, from, warning);
            if (writesInto)
                AddChange(statement, "OUTPUT INTO", into!, null, null);
        }

        private void AddChange(
            TSqlStatement statement, string operation, TableReference target, FromClause? from, string? warning)
        {
            if (target is not (NamedTableReference or VariableTableReference))
            {
                Deny(statement, "такую цель изменения данных приложение не поддерживает");
                return;
            }

            var name = (target as NamedTableReference)?.SchemaObject;
            var exposed = name is { Identifiers.Count: 1 }
                ? name.BaseIdentifier.Value
                : (target as VariableTableReference)?.Variable.Name;
            if (exposed is not null && from is not null)
            {
                var references = new AliasCollector();
                from.Accept(references);
                name = references.Items
                    .OfType<NamedTableReference>()
                    .FirstOrDefault(r => string.Equals(r.Alias?.Value, exposed, StringComparison.OrdinalIgnoreCase))
                    ?.SchemaObject ?? name;
            }

            var table = name is null ? exposed ?? "?" : string.Join('.', name.Identifiers.Select(i => i.Value));
            Changes.Add(new DataChange(
                statement.StartLine, operation, table, name?.DatabaseIdentifier?.Value ?? Database, warning)
            {
                Offset = statement.StartOffset
            });
        }

        private static bool IsLocalTarget(TableReference? target, FromClause? from, WithCtesAndXmlNamespaces? with)
        {
            if (target is VariableTableReference variable && from is null)
                return variable.Variable is not null;

            var name = target switch
            {
                NamedTableReference named => named.SchemaObject,
                _ => null
            };

            // UPDATE x … FROM … AS x: решает не само имя, а то, что стоит за псевдонимом.
            var single = name is { Identifiers.Count: 1 } ? name.BaseIdentifier.Value : null;
            var variableName = (target as VariableTableReference)?.Variable.Name;
            var exposed = single ?? variableName;

            if (exposed is not null && from is not null)
            {
                var references = new AliasCollector();
                from.Accept(references);
                var aliased = references.Items
                    .Where(r => string.Equals(r.Alias?.Value, exposed, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (aliased.Count > 0)
                    return aliased.All(r => r is VariableTableReference
                                            || r is NamedTableReference n && IsTempTable(n.SchemaObject) && !IsCte(n.SchemaObject, with));
            }

            if (variableName is not null)
                return true;

            return name is not null && IsTempTable(name) && !IsCte(name, with);
        }

        private static bool IsCte(SchemaObjectName name, WithCtesAndXmlNamespaces? with) =>
            name.Identifiers.Count == 1 && with is not null && with.CommonTableExpressions.Any(c =>
                string.Equals(c.ExpressionName.Value, name.BaseIdentifier.Value, StringComparison.OrdinalIgnoreCase));

        private void RequireTemp(TSqlStatement statement, SchemaObjectName name, string operation)
        {
            if (!IsTempTable(name))
                Deny(statement, $"{operation} разрешён только для временных таблиц #…");
        }

        private static bool IsTempTable(SchemaObjectName? name)
        {
            if (name?.BaseIdentifier?.Value is not { } table)
                return false;
            if (!table.StartsWith('#') || table.StartsWith("##", StringComparison.Ordinal))
                return false;
            if (name.ServerIdentifier is not null)
                return false;
            return name.DatabaseIdentifier is null
                   || string.Equals(name.DatabaseIdentifier.Value, "tempdb", StringComparison.OrdinalIgnoreCase);
        }

        private static string Describe(TSqlStatement node) =>
            node.GetType().Name.Replace("Statement", string.Empty);
    }
}

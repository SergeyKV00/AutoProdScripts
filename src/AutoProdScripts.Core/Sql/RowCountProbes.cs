using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace AutoProdScripts.Core.Sql;

/// <param name="Sql">Скрипт со служебными SELECT после изменяющих инструкций; номера строк прежние.</param>
/// <param name="Statements">Изменяющие инструкции: номер в служебном SELECT — место в этом списке.</param>
public sealed record ProbedScript(string Sql, IReadOnlyList<DataChange> Statements);

/// <summary>
/// Чтобы показать, сколько строк изменила каждая инструкция, после неё добавляется служебный
/// «SELECT номер, ROWCOUNT_BIG()». Выполняется он вместе с самой инструкцией — и в IF, и в цикле.
/// </summary>
public static class RowCountProbes
{
    /// <summary>Служебный SELECT поменял бы эти значения, поэтому скрипт, который их читает, не дополняется.</summary>
    private static readonly string[] Sensitive = ["@@ROWCOUNT", "@@ERROR", "ROWCOUNT_BIG"];

    /// <param name="marker">Имя первой колонки служебного SELECT — по нему приложение узнаёт свой набор.</param>
    /// <returns>null — дополнить нельзя, не изменив поведения скрипта.</returns>
    public static ProbedScript? Add(string sql, IReadOnlyList<DataChange> changes, string marker)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        var fragment = parser.Parse(new StringReader(sql), out var errors);
        if (errors.Count > 0 || fragment.ScriptTokenStream.Any(t =>
                t.Text is { } text && Sensitive.Contains(text, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        // У одной инструкции может быть два изменения (OUTPUT INTO) — считается она один раз, по основной цели.
        var wanted = changes
            .GroupBy(c => c.Offset)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(c => c.Operation != "OUTPUT INTO") ?? g.First());
        var collector = new Collector(wanted.Keys.ToHashSet());
        fragment.Accept(collector);
        if (collector.Found.Count != wanted.Count)
            return null;

        var ordered = collector.Found.OrderBy(s => s.StartOffset).ToList();
        var result = sql;
        // С конца, чтобы позиции предыдущих инструкций не съезжали.
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            var statement = ordered[i];
            var end = statement.StartOffset + statement.FragmentLength;
            var separator = sql[end - 1] == ';' ? string.Empty : ";";
            var probe = $"{separator}SELECT {i} AS [{marker}], ROWCOUNT_BIG() AS [rows];";
            // Единственная инструкция IF или WHILE без BEGIN … END: иначе SELECT оказался бы снаружи.
            var wrap = !collector.Listed.Contains(statement.StartOffset);
            result = result.Insert(end, wrap ? probe + " END" : probe);
            if (wrap)
                result = result.Insert(statement.StartOffset, "BEGIN ");
        }

        return new ProbedScript(result, ordered.Select(s => wanted[s.StartOffset]).ToList());
    }

    private sealed class Collector(HashSet<int> wanted) : TSqlFragmentVisitor
    {
        public List<TSqlStatement> Found { get; } = new();

        /// <summary>Начала инструкций, стоящих в списке инструкций: после них можно дописать ещё одну.</summary>
        public HashSet<int> Listed { get; } = new();

        public override void Visit(TSqlBatch node) => Listed.UnionWith(node.Statements.Select(s => s.StartOffset));

        public override void Visit(StatementList node) => Listed.UnionWith(node.Statements.Select(s => s.StartOffset));

        public override void Visit(TSqlStatement node)
        {
            if (node is DataModificationStatement && wanted.Contains(node.StartOffset))
                Found.Add(node);
        }
    }
}

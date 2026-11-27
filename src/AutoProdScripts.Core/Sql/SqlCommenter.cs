namespace AutoProdScripts.Core.Sql;

/// <summary>Закомментировать / раскомментировать строки строчным комментарием «--».</summary>
public static class SqlCommenter
{
    private const string Marker = "--";

    /// <summary>«-- » на общем отступе непустых строк; пустые строки не трогаем.</summary>
    public static IReadOnlyList<string> Comment(IReadOnlyList<string> lines)
    {
        var indent = lines.Where(l => l.Trim().Length > 0).Select(Indent).DefaultIfEmpty(0).Min();
        return lines.Select(l => l.Trim().Length == 0 ? l : l[..indent] + Marker + " " + l[indent..]).ToList();
    }

    /// <summary>Снимает «--» в начале строки (и один пробел за ним). Строки без комментария не меняются.</summary>
    public static IReadOnlyList<string> Uncomment(IReadOnlyList<string> lines) =>
        lines.Select(line =>
        {
            var indent = Indent(line);
            if (string.CompareOrdinal(line, indent, Marker, 0, Marker.Length) != 0)
                return line;
            var rest = indent + Marker.Length;
            if (rest < line.Length && line[rest] == ' ')
                rest++;
            return line[..indent] + line[rest..];
        }).ToList();

    /// <summary>Все непустые строки закомментированы — снять, иначе закомментировать.</summary>
    public static IReadOnlyList<string> Toggle(IReadOnlyList<string> lines) =>
        IsCommented(lines) ? Uncomment(lines) : Comment(lines);

    public static bool IsCommented(IReadOnlyList<string> lines)
    {
        var filled = lines.Where(l => l.Trim().Length > 0).ToList();
        return filled.Count > 0 && filled.All(l => l.TrimStart().StartsWith(Marker, StringComparison.Ordinal));
    }

    private static int Indent(string line)
    {
        var i = 0;
        while (i < line.Length && line[i] is ' ' or '\t')
            i++;
        return i;
    }
}

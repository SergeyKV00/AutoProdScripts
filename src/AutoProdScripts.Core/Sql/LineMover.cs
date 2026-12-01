namespace AutoProdScripts.Core.Sql;

/// <param name="Start">Начало заменяемого участка.</param>
/// <param name="Length">Длина заменяемого участка.</param>
/// <param name="Text">Новый текст участка: те же строки в другом порядке.</param>
/// <param name="SelectionStart">Где окажется выделение (или курсор) после замены.</param>
public sealed record LineMove(int Start, int Length, string Text, int SelectionStart, int SelectionLength);

/// <summary>Перемещение текущей или выделенных строк на одну вверх или вниз (Alt+↑ / Alt+↓).</summary>
public static class LineMover
{
    /// <returns>null — двигать некуда.</returns>
    public static LineMove? Move(string text, int selectionStart, int selectionLength, bool up)
    {
        var end = selectionStart + selectionLength;
        // Выделение до начала следующей строки эту строку не захватывает.
        var lastPosition = selectionLength > 0 && text[end - 1] == '\n' ? end - 1 : end;

        var blockStart = LineStart(text, selectionStart);
        var blockEnd = LineEnd(text, lastPosition);

        int start, stop, shift;
        string replacement;
        if (up)
        {
            if (blockStart == 0)
                return null;
            start = LineStart(text, blockStart - 1);
            stop = blockEnd;
            var otherEnd = LineEnd(text, start);
            var other = text[start..otherEnd];
            var delimiter = text[otherEnd..blockStart];
            replacement = text[blockStart..blockEnd] + delimiter + other;
            shift = -(blockStart - start);
        }
        else
        {
            var otherStart = text.IndexOf('\n', blockEnd) + 1;
            if (otherStart == 0)
                return null;
            start = blockStart;
            stop = LineEnd(text, otherStart);
            var other = text[otherStart..stop];
            var delimiter = text[blockEnd..otherStart];
            replacement = other + delimiter + text[blockStart..blockEnd];
            shift = other.Length + delimiter.Length;
        }

        var moved = selectionStart + shift;
        // Блок мог встать последним, и перевода строки в конце выделения у него больше нет.
        var length = Math.Min(selectionLength, text.Length - moved);
        return new LineMove(start, stop - start, replacement, moved, length);
    }

    private static int LineStart(string text, int position) =>
        position == 0 ? 0 : text.LastIndexOf('\n', position - 1) + 1;

    /// <summary>Конец строки без перевода («\r\n» или «\n»).</summary>
    private static int LineEnd(string text, int position)
    {
        var newline = text.IndexOf('\n', position);
        if (newline < 0)
            return text.Length;
        return newline > 0 && text[newline - 1] == '\r' ? newline - 1 : newline;
    }
}

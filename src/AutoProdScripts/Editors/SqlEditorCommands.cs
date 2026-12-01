using System.Windows.Controls;
using System.Windows.Input;
using AutoProdScripts.Core.Sql;
using ICSharpCode.AvalonEdit;

namespace AutoProdScripts.Editors;

/// <summary>
/// Общие команды SQL-редактора: закомментировать / раскомментировать и переместить строки.
/// Ctrl+K, Ctrl+C и Ctrl+K, Ctrl+U — как в SSMS; Ctrl+/ — переключить; Alt+↑ и Alt+↓ — переместить.
/// </summary>
public static class SqlEditorCommands
{
    private enum Action
    {
        Comment,
        Uncomment,
        Toggle
    }

    public static void Attach(TextEditor editor)
    {
        // Ждём второй клавиши аккорда после Ctrl+K.
        var chord = false;
        editor.PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift)
                return;

            var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
            if (chord)
            {
                chord = false;
                if (ctrl && key is Key.C or Key.U)
                {
                    e.Handled = true;
                    Apply(editor, key == Key.C ? Action.Comment : Action.Uncomment);
                }

                return;
            }

            // С Alt клавиша приходит как системная, поэтому смотрим на key, а не e.Key.
            if (Keyboard.Modifiers == ModifierKeys.Alt && key is Key.Up or Key.Down)
            {
                e.Handled = true;
                MoveLines(editor, up: key == Key.Up);
            }
            else if (ctrl && key == Key.K)
            {
                e.Handled = true;
                chord = true;
            }
            else if (ctrl && key is Key.OemQuestion or Key.Divide)
            {
                e.Handled = true;
                Apply(editor, Action.Toggle);
            }
        };
        editor.LostKeyboardFocus += (_, _) => chord = false;
    }

    /// <summary>Пункты для контекстного меню редактора.</summary>
    public static IEnumerable<MenuItem> MenuItems(TextEditor editor)
    {
        var comment = new MenuItem { Header = "Закомментировать", InputGestureText = "Ctrl+K, Ctrl+C" };
        comment.Click += (_, _) => Apply(editor, Action.Comment);
        var uncomment = new MenuItem { Header = "Раскомментировать", InputGestureText = "Ctrl+K, Ctrl+U" };
        uncomment.Click += (_, _) => Apply(editor, Action.Uncomment);
        return [comment, uncomment];
    }

    private static void MoveLines(TextEditor editor, bool up)
    {
        if (editor.IsReadOnly || !editor.IsEnabled)
            return;

        var area = editor.TextArea;
        var selected = !area.Selection.IsEmpty;
        var start = selected ? editor.SelectionStart : editor.CaretOffset;
        if (LineMover.Move(editor.Text, start, selected ? editor.SelectionLength : 0, up) is not { } move)
            return;

        // Одна правка — один шаг Ctrl+Z.
        editor.Document.Replace(move.Start, move.Length, move.Text);
        if (selected)
        {
            editor.Select(move.SelectionStart, move.SelectionLength);
        }
        else
        {
            area.ClearSelection();
            editor.CaretOffset = move.SelectionStart;
        }

        area.Caret.BringCaretToView();
    }

    private static void Apply(TextEditor editor, Action action)
    {
        if (editor.IsReadOnly || !editor.IsEnabled)
            return;

        var document = editor.Document;
        var area = editor.TextArea;
        int startOffset, endOffset;
        if (area.Selection.IsEmpty)
        {
            startOffset = endOffset = editor.CaretOffset;
        }
        else
        {
            startOffset = editor.SelectionStart;
            endOffset = editor.SelectionStart + editor.SelectionLength;
        }

        var first = document.GetLineByOffset(startOffset);
        var last = document.GetLineByOffset(endOffset);
        // Выделение до начала следующей строки эту строку не захватывает.
        if (last.LineNumber > first.LineNumber && endOffset == last.Offset)
            last = last.PreviousLine;

        var lines = new List<string>();
        for (var line = first; line is not null; line = line.NextLine)
        {
            lines.Add(document.GetText(line.Offset, line.Length));
            if (line == last)
                break;
        }

        var changed = action switch
        {
            Action.Comment => SqlCommenter.Comment(lines),
            Action.Uncomment => SqlCommenter.Uncomment(lines),
            _ => SqlCommenter.Toggle(lines)
        };
        if (changed.SequenceEqual(lines))
            return;

        var newline = first.DelimiterLength > 0 && first != last
            ? document.GetText(first.EndOffset, first.DelimiterLength)
            : Environment.NewLine;
        var text = string.Join(newline, changed);
        var start = first.Offset;
        var length = last.EndOffset - start;

        // Одна правка — один шаг Ctrl+Z.
        document.BeginUpdate();
        try
        {
            document.Replace(start, length, text);
        }
        finally
        {
            document.EndUpdate();
        }

        if (first == last && area.Selection.IsEmpty)
            return;
        editor.Select(start, text.Length);
    }
}
